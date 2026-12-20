using System.Data.Common;
using System.Globalization;
using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;
using Xrmd.Security;

namespace Xrmd.Core;

/// <summary>
/// The seed messages of the autonumber columns (autonumber plan, ruling N6), outside the plug-in pipeline like the other
/// metadata messages: <c>SetAutoNumberSeed</c> (<c>EntityName</c>, <c>AttributeName</c>, <c>Value</c>) restarts the column's sequence at
/// <c>Value</c>; <c>GetAutoNumberSeed</c> answers <c>AutoNumberSeedValue</c> (the last seed set, 1000 by default) and
/// <c>GetNextAutoNumberValue</c> answers <c>NextAutoNumberValue</c> (what the next Create takes).
/// <para>
/// S.2f6c5a (Decision 3): the body is on the model request (<see cref="ExecuteAsync(Request, Caller, DataSession?, CancellationToken)"/>).
/// Its SDK twin went with S.2i2b: the organization service's SDK edge reads the SDK request in and answers today's typed response
/// (S.2i2b, Decision 5).
/// </para>
/// </summary>
public sealed class AutoNumberMessages(IMetadataStore store, SecurityGuard guard, IDbConnectionFactory factory)
{
    private const string SetAutoNumberSeed = "SetAutoNumberSeed";
    private const string GetAutoNumberSeed = "GetAutoNumberSeed";
    private const string GetNextAutoNumberValue = "GetNextAutoNumberValue";

    /// <summary>The three messages.</summary>
    public static IReadOnlyList<string> Messages { get; } = [SetAutoNumberSeed, GetAutoNumberSeed, GetNextAutoNumberValue];

    /// <summary>True for one of <see cref="Messages"/> (ignoring case).</summary>
    public static bool IsAutoNumberMessage(string? name) => name is not null && Messages.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Runs <paramref name="request"/> for <paramref name="caller"/>, in <paramref name="session"/> when given, on the model (S.2f6c5a,
    /// Decision 3): the name matched ignoring case, the table and the column read from the store's model ignoring case. The response
    /// carries no name, as the typed SDK responses of today's body carry none, and its one result for a read (<c>AutoNumberSeedValue</c>
    /// or <c>NextAutoNumberValue</c>, a <see cref="long"/>); none for SetAutoNumberSeed.
    /// </summary>
    /// <exception cref="XrmdFaultException">403 PrivilegeDenied; 400 for a missing or invalid parameter, an unknown table or
    /// column, or a column without an AutoNumberFormat.</exception>
    /// <exception cref="NotSupportedException">Not an autonumber message.</exception>
    public async Task<Response> ExecuteAsync(Request request, Caller caller, DataSession? session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(caller);
        var name = Messages.FirstOrDefault(m => string.Equals(m, request.Name, StringComparison.OrdinalIgnoreCase))
                   ?? throw new NotSupportedException($"Request '{request.Name}' is not an autonumber message.");
        var attribute = Column(request);
        if (name == SetAutoNumberSeed)
        {
            var value = Value(request);
            await guard.DemandPrivilegeAsync(caller, PrivilegeNames.WriteAttribute, "Attributes", ct);
            await InSessionAsync(session, transaction: true, async s =>
            {
                await using var cmd = s.Command(AutoNumberSequences.ResetSql(attribute, value, s.Dialect));
                await cmd.ExecuteNonQueryAsync(ct);
            }, ct);
            return new Response();
        }

        long seed = 0, next = 0;
        await InSessionAsync(session, transaction: false, async s =>
        {
            await using var cmd = s.Command(AutoNumberSequences.ReadSql(attribute, s.Dialect));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct)) (seed, next) = (reader.GetInt64(0), reader.GetInt64(1));
            else (seed, next) = (AutoNumberFormat.DefaultSeed, AutoNumberFormat.DefaultSeed); // not created yet (an older store)
        }, ct);
        return name == GetAutoNumberSeed
            ? new Response { Results = { [AutoNumberSeedValue] = seed } }
            : new Response { Results = { [NextAutoNumberValue] = next } };
    }

    /// <summary>
    /// The result of a GetAutoNumberSeed, named here for the organization service's SDK edge and its test copy (S.2i2b, Decision 5).
    /// </summary>
    internal const string AutoNumberSeedValue = "AutoNumberSeedValue";

    /// <summary>
    /// The result of a GetNextAutoNumberValue, named here for the organization service's SDK edge and its test copy (S.2i2b,
    /// Decision 5).
    /// </summary>
    internal const string NextAutoNumberValue = "NextAutoNumberValue";

    /// <summary>
    /// The autonumber column the request names: a text column with an <c>AutoNumberFormat</c> (the model of the SDK view's
    /// <c>StringAttributeMetadata</c>).
    /// </summary>
    private TextColumn Column(Request request)
    {
        var entityName = Text(request, "EntityName");
        var attributeName = Text(request, "AttributeName");
        var table = store.GetTable(entityName.ToLowerInvariant())
                    ?? throw XrmdFaultException.InvalidArgument($"Entity '{entityName}' does not exist.");
        var attribute = (table.Attributes ?? []).FirstOrDefault(a => string.Equals(a.LogicalName, attributeName, StringComparison.OrdinalIgnoreCase))
                        ?? throw XrmdFaultException.InvalidArgument($"Attribute '{attributeName}' does not exist on entity '{table.LogicalName}'.");
        if (attribute is not TextColumn { AutoNumberFormat: { Length: > 0 } } column)
            throw XrmdFaultException.InvalidArgument(
                $"Attribute '{table.LogicalName}.{attribute.LogicalName}' is not an autonumber column: it has no AutoNumberFormat.");
        return column;
    }

    private static string Text(Request request, string name) =>
        request.Parameters.TryGetValue(name, out var value) && value is string { Length: > 0 } text ? text : throw Missing(request, name);

    private static long Value(Request request)
    {
        if (!request.Parameters.TryGetValue("Value", out var raw) || raw is not (long or int)) throw Missing(request, "Value");
        var value = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
        if (value < 0) throw XrmdFaultException.InvalidArgument($"The parameter 'Value' of request '{request.Name}' cannot be negative ({value}).");
        return value;
    }

    private static XrmdFaultException Missing(Request request, string name) =>
        XrmdFaultException.InvalidArgument($"Required parameter '{name}' of request '{request.Name}' is missing or of the wrong type.");

    private async Task InSessionAsync(DataSession? session, bool transaction, Func<DataSession, Task> work, CancellationToken ct)
    {
        if (session is not null)
        {
            await work(session);
            return;
        }
        await using var conn = await factory.OpenAsync(ct);
        if (!transaction)
        {
            await work(new DataSession(conn, null));
            return;
        }
        await using var tx = await conn.BeginTransactionAsync(ct);
        var own = new DataSession(conn, tx);
        try
        {
            await work(own);
            await tx.CommitAsync(CancellationToken.None);
            own.Committed();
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
}
