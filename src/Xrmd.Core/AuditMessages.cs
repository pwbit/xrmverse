using System.Data.Common;
using Xrmd.Abstractions;
using Xrmd.Audit;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Security;

namespace Xrmd.Core;

/// <summary>
/// The audit messages (plan 13, rulings A4, A7, A8), answered outside the plug-in pipeline by the <see cref="AuditReader"/>:
/// <list type="bullet">
/// <item>RetrieveAuditDetails (<c>AuditId</c>) → <c>AuditDetail</c>; requires <c>prvReadAuditSummary</c>; 404 for an unknown id.</item>
/// <item>RetrieveRecordChangeHistory (<c>Target</c>, <c>PagingInfo</c>) and RetrieveAttributeChangeHistory (<c>Target</c>,
/// <c>AttributeLogicalName</c>, <c>PagingInfo</c>) → <c>AuditDetailCollection</c>; require <c>prvReadRecordAuditHistory</c> and
/// <c>prvReadAuditSummary</c>.</item>
/// <item>DeleteRecordChangeHistory (<c>Target</c>) → <c>DeletedEntriesCount</c>; requires <c>prvDeleteRecordChangeHistory</c>.</item>
/// <item>DeleteAuditData (<c>EndDate</c>, UTC when unspecified) → <c>PartitionsDeleted</c>, the closed calendar quarters deleted;
/// requires <c>prvDeleteAuditPartitions</c>. It deletes in batches but in a single transaction, which holds the locks of the
/// deleted rows until it commits.</item>
/// </list>
/// Field security (plan 14, ruling F11): the secured columns the caller cannot read (through its profiles or a field share on the
/// audited record) are left out of <c>OldValue</c>, <c>NewValue</c>, <c>DeletedAttributes</c> and the <c>changedata</c> of the
/// <c>AuditRecord</c>; RetrieveAttributeChangeHistory of such a column is refused (403 FieldReadDenied). The rows stay stored in full.
/// Access to the target record is not checked: the record may have been deleted, its history stays. A missing or mistyped
/// parameter is 400. Without a session (the organization service's callers) a read runs on a connection of its own and a delete
/// in a transaction of its own; a plug-in's call runs in the plug-in's session.
/// <para>
/// S.2f2 (Decision 5): on the model request and the model entries (<see cref="AuditEntry"/>, <see cref="AuditEntryCollection"/>); the
/// core's SDK boundary and the organization service's edge write the answer out as today's typed response. The texts name the
/// request as the caller named it and the paging type by its SDK name.
/// </para>
/// </summary>
public sealed class AuditMessages(AuditReader reader, SecurityGuard guard, IDbConnectionFactory factory, TimeProvider time, FieldSecurity fields)
{
    private const string RetrieveAuditDetails = "RetrieveAuditDetails";
    private const string RetrieveRecordChangeHistory = "RetrieveRecordChangeHistory";
    private const string RetrieveAttributeChangeHistory = "RetrieveAttributeChangeHistory";
    private const string DeleteRecordChangeHistory = "DeleteRecordChangeHistory";
    private const string DeleteAuditData = "DeleteAuditData";

    /// <summary>The five messages.</summary>
    public static IReadOnlyList<string> Messages { get; } =
        [RetrieveAuditDetails, RetrieveRecordChangeHistory, RetrieveAttributeChangeHistory, DeleteRecordChangeHistory, DeleteAuditData];

    /// <summary>True for one of <see cref="Messages"/> (ignoring case).</summary>
    public static bool IsAuditMessage(string? name) => name is not null && Messages.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Runs <paramref name="request"/> for <paramref name="caller"/>, in <paramref name="session"/> when given. The answer is named with
    /// the canonical name and holds model values: an <see cref="AuditEntry"/> (<c>AuditDetail</c>), an <see cref="AuditEntryCollection"/>
    /// (<c>AuditDetailCollection</c>), or an <see cref="int"/> (<c>DeletedEntriesCount</c>, <c>PartitionsDeleted</c>).
    /// </summary>
    /// <exception cref="XrmdFaultException">403 PrivilegeDenied; 400 for a missing or invalid parameter; 404 for an unknown audit id.</exception>
    /// <exception cref="NotSupportedException">Not an audit message.</exception>
    public async Task<Response> ExecuteAsync(Request request, Caller caller, DataSession? session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(caller);
        var name = Messages.FirstOrDefault(m => string.Equals(m, request.Name, StringComparison.OrdinalIgnoreCase))
                   ?? throw new NotSupportedException($"Request '{request.Name}' is not an audit message.");
        switch (name)
        {
            case RetrieveAuditDetails:
            {
                var auditId = Required<Guid>(request, "AuditId");
                await DemandAsync(caller, ct, PrivilegeNames.ReadAuditSummary);
                var detail = await ReadAsync(session, async (s, token) =>
                {
                    var read = await reader.DetailAsync(s, auditId, token);
                    await HideUnreadableAsync(caller, [read], s, token);
                    return read;
                }, ct);
                return new Response { Name = name, Results = { ["AuditDetail"] = detail } };
            }
            case RetrieveRecordChangeHistory or RetrieveAttributeChangeHistory:
            {
                var target = Target(request);
                var attribute = name == RetrieveAttributeChangeHistory ? AttributeName(request) : null;
                var paging = Paging(request);
                await DemandAsync(caller, ct, PrivilegeNames.ReadRecordAuditHistory, PrivilegeNames.ReadAuditSummary);
                var collection = await ReadAsync(session, async (s, token) =>
                {
                    if (attribute is not null) await DemandFieldReadAsync(caller, target, attribute, s, token);
                    var read = await reader.HistoryAsync(s, target, attribute, paging, token);
                    await HideUnreadableAsync(caller, read.AuditDetails, s, token);
                    return read;
                }, ct);
                return new Response { Name = name, Results = { ["AuditDetailCollection"] = collection } };
            }
            case DeleteRecordChangeHistory:
            {
                var target = Target(request);
                await DemandAsync(caller, ct, PrivilegeNames.DeleteRecordChangeHistory);
                var count = await WriteAsync(session, (s, token) => reader.DeleteRecordAsync(s, target, token), ct);
                return new Response { Name = name, Results = { ["DeletedEntriesCount"] = count } };
            }
            default: // DeleteAuditData
            {
                var endDate = Required<DateTime>(request, "EndDate");
                var endUtc = endDate.Kind == DateTimeKind.Local ? endDate.ToUniversalTime() : DateTime.SpecifyKind(endDate, DateTimeKind.Utc);
                await DemandAsync(caller, ct, PrivilegeNames.DeleteAuditPartitions);
                var now = time.GetUtcNow().UtcDateTime;
                var partitions = await WriteAsync(session, (s, token) => reader.DeleteUntilAsync(s, endUtc, now, token), ct);
                return new Response { Name = name, Results = { ["PartitionsDeleted"] = partitions } };
            }
        }
    }

    // ---- field security (ruling F11) ---------------------------------------------------------------------------------

    /// <summary>The attribute history of a secured column needs read on it: through the caller's profiles or a field share on the record.</summary>
    /// <exception cref="XrmdFaultException">403 FieldReadDenied.</exception>
    private async Task DemandFieldReadAsync(Caller caller, RecordReference target, string attribute, DataSession s, CancellationToken ct)
    {
        var table = target.LogicalName!;
        var set = await fields.ForAsync(caller, table, ct);
        if (set.CanRead(attribute)) return;
        var shares = await fields.SharesAsync(caller, table, [target.Id], [attribute], s, ct);
        if (shares.TryGetValue(target.Id, out var grant) && grant.Read.Contains(attribute)) return;
        throw XrmdFaultException.FieldReadDenied(table, attribute, caller.UserId);
    }

    /// <summary>
    /// Leaves out of each attribute entry the secured columns of its table the caller cannot read on its record
    /// (<see cref="AuditFieldSecurity"/>). An attribute entry always has its audit record (the reader sets it): one without it throws
    /// (fails closed).
    /// </summary>
    private async Task HideUnreadableAsync(Caller caller, IEnumerable<AuditEntry> details, DataSession s, CancellationToken ct)
    {
        var attributes = details.OfType<AttributeAuditEntry>().ToList();
        if (attributes.Count == 0) return;
        var hidden = await AuditFieldSecurity.HiddenAsync(fields, caller, attributes.Select(d => (TableOf(d), RecordOf(d))), s, ct);
        foreach (var detail in attributes) AuditFieldSecurity.Hide(detail, hidden(TableOf(detail), RecordOf(detail)));

        // AuditRecord!: an entry without its record throws (a NullReferenceException, as before S.2f2).
        static string TableOf(AttributeAuditEntry d) => d.AuditRecord!.GetValue<string>(AuditTable.ObjectTypeCodeColumn) ?? "";
        static Guid RecordOf(AttributeAuditEntry d) => d.AuditRecord!.GetValue<RecordReference>(AuditTable.ObjectId)?.Id ?? Guid.Empty;
    }

    private async Task DemandAsync(Caller caller, CancellationToken ct, params string[] privileges)
    {
        foreach (var privilege in privileges) await guard.DemandPrivilegeAsync(caller, privilege, AuditTable.Name, ct);
    }

    private async Task<T> ReadAsync<T>(DataSession? session, Func<DataSession, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        if (session is not null) return await read(session, ct);
        await using var conn = await factory.OpenAsync(ct);
        return await read(new DataSession(conn, null), ct);
    }

    private async Task<T> WriteAsync<T>(DataSession? session, Func<DataSession, CancellationToken, Task<T>> write, CancellationToken ct)
    {
        if (session is not null) return await write(session, ct);
        await using var conn = await factory.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var own = new DataSession(conn, tx);
        try
        {
            var result = await write(own, ct);
            // CancellationToken.None: once everything is deleted, a cancelled caller must not leave the commit half done.
            await tx.CommitAsync(CancellationToken.None);
            own.Committed();
            return result;
        }
        catch
        {
            try
            {
                await tx.RollbackAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is DbException or InvalidOperationException)
            {
                // Already rolled back by the server: nothing is committed.
            }
            own.RolledBack();
            throw;
        }
    }

    // ---- parameters -------------------------------------------------------------------------------------------------

    private static RecordReference Target(Request request)
    {
        var target = Required<RecordReference>(request, "Target");
        if (string.IsNullOrEmpty(target.LogicalName) || target.Id == Guid.Empty)
            throw XrmdFaultException.InvalidArgument(
                $"The parameter 'Target' of request '{request.Name}' must name a table and a record id.");
        return target;
    }

    private static string AttributeName(Request request)
    {
        var name = Required<string>(request, "AttributeLogicalName");
        return name.Length > 0 ? name : throw Missing(request, "AttributeLogicalName");
    }

    private static T Required<T>(Request request, string name) =>
        request.Parameters.TryGetValue(name, out var value) && value is T typed ? typed : throw Missing(request, name);

    /// <summary>
    /// The optional <c>PagingInfo</c>: a model caller's <see cref="QueryPaging"/>, or an SDK caller's paging, which crosses the mirror as
    /// its own twin and is read through the paging bridge (<see cref="CoreSdkBridges.Paging"/>, as RetrieveDuplicates reads it); any
    /// other value is refused with today's text.
    /// </summary>
    private static QueryPaging? Paging(Request request)
    {
        const string name = "PagingInfo";
        if (!request.Parameters.TryGetValue(name, out var value) || value is null) return null;
        return value as QueryPaging ?? CoreSdkBridges.Paging(value) ?? throw XrmdFaultException.InvalidArgument(
            $"The parameter '{name}' of request '{request.Name}' must be a {SdkName(typeof(QueryPaging))}.");
    }

    /// <summary>The name a fault text gives <paramref name="type"/>: the SDK's for the paging type (as before S.2f2), else its own.</summary>
    private static string SdkName(Type type) => type == typeof(QueryPaging) ? "PagingInfo" : type.Name;

    private static XrmdFaultException Missing(Request request, string name) =>
        XrmdFaultException.InvalidArgument($"Required parameter '{name}' of request '{request.Name}' is missing or of the wrong type.");
}
