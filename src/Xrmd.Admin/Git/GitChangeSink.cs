using System.Data;
using System.Data.Common;
using System.Text.Json;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Metadata;
using Xrmd.Solution;

namespace Xrmd.Admin.Git;

/// <summary>
/// Tells the commit worker that a session has something to commit (plan X.17b). The sink calls it after it queued a row, still inside the
/// transaction of the change: it is a hint, the worker also looks at the queue on its own schedule. The default does nothing.
/// </summary>
public interface IGitCommitSignal
{
    void Notify();
}

/// <summary>The default <see cref="IGitCommitSignal"/>: nobody listens.</summary>
public sealed class NoGitCommitSignal : IGitCommitSignal
{
    public void Notify() { }
}

/// <summary>
/// The <see cref="IGitChangeSink"/> of the server: the edit session lock and the commit queue. A change of a component of a solution that has an
/// open edit session (<c>active</c>, <c>finishing</c> or <c>cancelling</c>) is refused (409 "the solution {name} is in an edit session of
/// {owner}", event <c>lockRefused</c>) unless its caller (<see cref="GitCallerScope"/>) is the owner of the session, the commit worker or the cancel
/// of that very session (plan X.17c; the cancel of another session is checked as its caller); a System Administrator is refused too (they can break the lock). While the session is <c>cancelling</c>, its owner is refused as well:
/// only the cancel changes the solution then. An accepted change of a component of a solution that has an
/// <c>active</c> session inserts one <c>pending</c> row into the commit queue of that session (none when one is pending already: the snapshot the
/// worker takes covers every change made until then), in the transaction of the change. A component of two solutions with a session is checked
/// against both and queues a row for each. A change while no session is open costs one read of the session table.
/// </summary>
/// <remarks>
/// A subcomponent of a table (a column, a relationship, a view, a form, a chart) travels with its table when the solution holds the table
/// with its subcomponents, without a <c>solutioncomponent</c> row of its own (a form saved in a designer, a column updated without
/// <c>SolutionUniqueName</c>). Its table is therefore resolved too (both tables of a relationship), and a solution with an open session that
/// holds that table, whatever its root component behavior, locks it and queues a row as well. Other component types match only their own rows;
/// the final snapshot of a finish covers what they miss. The refusal is thrown in the caller's transaction, which then rolls back: nothing of
/// the change is written. Its event is written on a connection of its own, so that it stays.
/// </remarks>
public sealed class GitChangeSink(GitCommitQueueStore queue, IGitCommitSignal signal, IDbConnectionFactory factory, GitEventLog events,
    Microsoft.Extensions.Logging.ILogger<GitChangeSink>? logger = null) : IGitChangeSink
{
    /// <summary>An open session that holds a changed component: the lock it is checked against, and the queue it feeds when <c>active</c>.</summary>
    private sealed record Holder(Guid SessionId, Guid UserId, string State, string Solution);

    /// <summary>The open sessions joined with their binding, for the holder queries (alias <c>g</c>, binding <c>b</c>).</summary>
    private const string OpenSessions =
        "JOIN meta.git_session g ON g.solutionid = c.solutionid AND g.state IN " + GitSessionStates.OpenSql + " JOIN meta.git_binding b ON b.solutionid = g.solutionid";

    private const string HolderColumns = "g.sessionid, g.userid, g.state, b.solution";

    public async Task ComponentChangedAsync(DataSession session, int componentType, Guid objectId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!await AnyOpenAsync(session, ct)) return;
        var found = await HoldersOfAsync(session, componentType, objectId, ct);
        await DemandAllowedAsync(session, found.Values, $"componentType: {componentType}; objectId: {objectId:D}", ct);
        await EnqueueAsync(session, found.Values, ct);
    }

    /// <summary>The open sessions whose solution holds the component: by its own row, or through its table (a subcomponent).</summary>
    private static async Task<Dictionary<Guid, Holder>> HoldersOfAsync(DataSession session, int componentType, Guid objectId, CancellationToken ct)
    {
        var found = new Dictionary<Guid, Holder>();
        await using (var cmd = session.Command($"""
            SELECT DISTINCT {HolderColumns} FROM {session.DataTable("solutioncomponent")} c
            {OpenSessions}
            WHERE c.componenttype = @type AND c.objectid = @object
            """))
        {
            cmd.AddParameter("@type", DbType.Int32, componentType);
            cmd.AddParameter("@object", DbType.Guid, objectId);
            await ReadHoldersAsync(cmd, found, ct);
        }
        await AddHoldersOfTablesAsync(session, await ParentTablesAsync(session, componentType, objectId, ct), found, ct);
        return found;
    }

    public async Task ComponentsDeletedAsync(DataSession session, IReadOnlyCollection<Guid> objectIds, CancellationToken ct,
        IReadOnlyCollection<string>? parentTables = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(objectIds);
        if (objectIds.Count == 0) return;
        if (!await AnyOpenAsync(session, ct)) return;
        var found = new Dictionary<Guid, Holder>();
        int? type = null;
        await using (var cmd = session.Command($"""
            SELECT DISTINCT {HolderColumns}, c.componenttype FROM {session.DataTable("solutioncomponent")} c
            {OpenSessions}
            WHERE c.objectid IN ({IdsSql(session)})
            """))
        {
            cmd.AddParameter("@ids", DbType.String, JsonSerializer.Serialize(objectIds), -1);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                AddHolder(rd, found);
                type ??= rd.GetInt32(4);
            }
        }
        await AddHoldersOfTablesAsync(session, parentTables ?? [], found, ct);
        await DemandAllowedAsync(session, found.Values,
            $"componentType: {(type is { } t ? t.ToString(System.Globalization.CultureInfo.InvariantCulture) : "subcomponent")}; deleted: {objectIds.Count}", ct);
        await EnqueueAsync(session, found.Values, ct);
    }

    public async Task DemandImportAllowedAsync(DataSession session, string solutionUniqueName, IReadOnlyCollection<Guid> objectIds,
        IReadOnlyCollection<string> tables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(objectIds);
        ArgumentNullException.ThrowIfNull(tables);
        if (!await AnyOpenAsync(session, ct)) return;
        var found = new Dictionary<Guid, Holder>();
        // The imported solution itself, when it is the locked one.
        await using (var cmd = session.Command($"""
            SELECT {HolderColumns} FROM meta.git_session g
            JOIN meta.git_binding b ON b.solutionid = g.solutionid
            JOIN {session.DataTable("solution")} s ON s.solutionid = g.solutionid
            WHERE g.state IN {GitSessionStates.OpenSql} AND {session.Dialect.TextKey("s.uniquename")} = {session.Dialect.TextKey("@name")}
            """))
        {
            cmd.AddParameter("@name", DbType.String, solutionUniqueName ?? "", 65);
            await ReadHoldersAsync(cmd, found, ct);
        }
        if (objectIds.Count > 0)
        {
            await using var cmd = session.Command($"""
                SELECT DISTINCT {HolderColumns} FROM {session.DataTable("solutioncomponent")} c
                {OpenSessions}
                WHERE c.objectid IN ({IdsSql(session)})
                """);
            cmd.AddParameter("@ids", DbType.String, JsonSerializer.Serialize(objectIds), -1);
            await ReadHoldersAsync(cmd, found, ct);
        }
        await AddHoldersOfTablesAsync(session, tables, found, ct);
        await DemandAllowedAsync(session, found.Values, $"componentType: solution import; solution: {solutionUniqueName}", ct);
    }

    /// <summary>
    /// The owners, solutions and states of the open sessions that lock the component (directly, or through its table), as the change hook decides,
    /// by solution name; empty when none does. The lock query of plan X.17c.
    /// </summary>
    internal static async Task<IReadOnlyList<(Guid UserId, string Solution, string State)>> LocksOfAsync(DataSession session, int componentType, Guid objectId,
        CancellationToken ct)
    {
        if (!await AnyOpenAsync(session, ct)) return [];
        var found = await HoldersOfAsync(session, ComponentType.Normalize(componentType), objectId, ct);
        return found.Values.OrderBy(h => h.Solution, StringComparer.Ordinal).Select(h => (h.UserId, h.Solution, h.State)).ToList();
    }

    /// <summary>One cheap read of the (tiny) session table: without an open session nothing else runs, so the join with the component table is never paid.</summary>
    private static async Task<bool> AnyOpenAsync(DataSession session, CancellationToken ct)
    {
        await using var cmd = session.Command($"SELECT 1 WHERE EXISTS (SELECT 1 FROM meta.git_session WHERE state IN {GitSessionStates.OpenSql})");
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static string IdsSql(DataSession session) =>
        $"SELECT j.id FROM {session.Dialect.JsonRecords("@ids", [new JsonColumn("id", SqlColumnKind.Guid, Path: "$")])} AS j";

    /// <summary>
    /// Refuses the change when one of <paramref name="holders"/> is a session of someone else than the caller of the flow; the worker passes, and
    /// the cancel passes the session it cancels. The refusal names the first such solution (by name) and its owner, and logs a <c>lockRefused</c> event with
    /// <paramref name="what"/> (never any content of the component).
    /// </summary>
    private async Task DemandAllowedAsync(DataSession session, IEnumerable<Holder> holders, string what, CancellationToken ct)
    {
        var scope = GitCallerScope.Caller;
        if (scope?.Kind is GitCallerKind.Worker) return;
        var caller = scope?.CallerId;
        // The cancel of a session passes that session's lock only: every other session holding the component is checked as for its caller, so a
        // cancel never overwrites the components of another user's session (final review I1).
        var cancelled = GitCallerScope.CancelledSessionId;
        // A cancelling session is changed by its cancel only: its owner is refused too, so the cancel applies the plan it was confirmed with.
        var blocking = holders.Where(h => h.SessionId != cancelled && (h.UserId != caller || h.State == GitSessionStates.Cancelling))
            .OrderBy(h => h.Solution, StringComparer.Ordinal).FirstOrDefault();
        if (blocking is null) return;
        var owner = await GitSessionService.UserAsync(session, blocking.UserId, ct);
        await LogRefusalAsync(caller, blocking.Solution, what);
        throw GitEndpoints.Conflict($"the solution {blocking.Solution} is in an edit session of {owner?.Name ?? blocking.UserId.ToString("D")}");
    }

    /// <summary>
    /// The <c>lockRefused</c> event, on a connection of its own: the caller's transaction rolls back with the refusal, the event stays. A failure to
    /// write it does not hide the refusal.
    /// </summary>
    private async Task LogRefusalAsync(Guid? caller, string solution, string what)
    {
        try
        {
            await using var conn = await factory.OpenAsync(CancellationToken.None);
            await events.WriteAsync(new DataSession(conn, null), caller ?? Guid.Empty, GitEventKinds.LockRefused, solution,
                $"caller: {(caller is { } id ? id.ToString("D") : "none")}; {what}", System.Diagnostics.Activity.Current?.TraceId.ToString() ?? "", CancellationToken.None);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException or ThreadAbortException))
        {
            // The refusal is what matters: it is thrown whatever goes wrong writing its event (a database error, a timeout, a value too long).
            if (logger is not null) Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger, ex, "The lockRefused event of the solution {Solution} could not be written.", solution);
        }
    }

    /// <summary>
    /// The logical names of the tables a subcomponent belongs to, read in the caller's transaction (so a component just written is found): the
    /// table of a column (<c>meta.attribute</c>), view (<c>savedquery.returnedtypecode</c>), form (<c>systemform.objecttypecode</c>; a dashboard has
    /// none) or chart (<c>savedqueryvisualization.primaryentitytypecode</c>), both tables of a relationship; none for any other type.
    /// </summary>
    internal static async Task<IReadOnlyCollection<string>> ParentTablesAsync(DataSession session, int componentType, Guid objectId, CancellationToken ct)
    {
        string? sql = componentType switch
        {
            ComponentType.Attribute => "SELECT entity_logical_name FROM meta.attribute WHERE metadata_id = @id",
            ComponentType.SavedQuery => $"SELECT returnedtypecode FROM {session.DataTable("savedquery")} WHERE savedqueryid = @id",
            ComponentType.SystemForm => $"SELECT objecttypecode FROM {session.DataTable("systemform")} WHERE systemformid = @id",
            ComponentType.SavedQueryVisualization =>
                $"SELECT {ChartSchema.PrimaryEntityTypeCode} FROM {session.DataTable(ChartSchema.Table)} WHERE {ChartSchema.Id} = @id",
            ComponentType.EntityRelationship => "SELECT definition FROM meta.relationship WHERE metadata_id = @id",
            _ => null,
        };
        if (sql is null) return [];
        await using var cmd = session.Command(sql);
        cmd.AddParameter("@id", DbType.Guid, objectId);
        if (await cmd.ExecuteScalarAsync(ct) is not string value || value.Length == 0) return [];
        if (componentType != ComponentType.EntityRelationship)
            return value == ComponentType.DashboardObjectTypeCode ? [] : [value];
        // A relationship belongs to both of its tables, read on the model (S.2i2a, Decision 5).
        return RelationshipTables.Of(value);
    }

    /// <summary>Adds the open sessions whose solution holds one of these tables as a component (any root component behavior).</summary>
    private static async Task AddHoldersOfTablesAsync(DataSession session, IReadOnlyCollection<string> tables, Dictionary<Guid, Holder> found, CancellationToken ct)
    {
        if (tables.Count == 0) return;
        await using var cmd = session.Command($"""
            SELECT DISTINCT {HolderColumns} FROM {session.DataTable("solutioncomponent")} c
            {OpenSessions}
            JOIN meta.entity e ON e.metadata_id = c.objectid
            WHERE c.componenttype = @type
              AND e.logical_name IN (SELECT j.name FROM {session.Dialect.JsonRecords("@names", [new JsonColumn("name", SqlColumnKind.String, 64, "$")])} AS j)
            """);
        cmd.AddParameter("@type", DbType.Int32, ComponentType.Entity);
        cmd.AddParameter("@names", DbType.String, JsonSerializer.Serialize(tables), -1);
        await ReadHoldersAsync(cmd, found, ct);
    }

    private static async Task ReadHoldersAsync(DbCommand find, Dictionary<Guid, Holder> found, CancellationToken ct)
    {
        await using var rd = await find.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct)) AddHolder(rd, found);
    }

    private static void AddHolder(DbDataReader rd, Dictionary<Guid, Holder> found) =>
        found.TryAdd(rd.GetGuid(0), new Holder(rd.GetGuid(0), rd.GetGuid(1), rd.GetString(2), rd.GetString(3)));

    /// <summary>Queues a row for each <c>active</c> holder: a <c>finishing</c> session has its final snapshot queued, a <c>cancelling</c> one commits nothing more.</summary>
    private async Task EnqueueAsync(DataSession session, IEnumerable<Holder> holders, CancellationToken ct)
    {
        var active = holders.Where(h => h.State == GitSessionStates.Active).Select(h => h.SessionId).Order().ToList();
        foreach (var id in active) await queue.EnqueueWithinTransactionAsync(session, id, ct);
        if (active.Count > 0) signal.Notify();
    }
}
