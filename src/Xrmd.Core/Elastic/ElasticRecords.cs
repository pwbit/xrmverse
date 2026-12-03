using System.Data;
using System.Globalization;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;

namespace Xrmd.Core.Elastic;

/// <summary>
/// The data steps of the single-record messages on an elastic table (plan 3.4) that <see cref="CoreOperations"/> calls: the row
/// checked in its partition under an update lock before an Update or a Delete, the partition column of a lookup to an elastic row and
/// the session token of a write. Nothing happens on a standard table, except that key attributes are refused. On the model (S.2e4d1,
/// Decision 4); the members the SDK callers still use are in <c>Sdk/Elastic.Sdk.cs</c>.
/// </summary>
public static partial class ElasticRecords
{
    /// <summary>The result (SDK) and header (Web API) that carry the session token of a write on an elastic table.</summary>
    public const string SessionToken = "x-ms-session-token";

    private const string IdParameter = "@_id";
    private const string PartitionParameter = "@_partition";

    /// <summary>
    /// Before the Update of <paramref name="target"/> (stage 30): on an elastic table the row must exist in the partition the
    /// request names (the key attribute, the <c>partitionId</c> parameter, else the target's <c>partitionid</c> value; 404
    /// otherwise, Review Focus 1), locked until the end of the transaction, and its <c>partitionid</c> is not changed
    /// (<see cref="ElasticWriteRules.DemandUpdate"/>: a value differing from the stored one is refused, never moved). On a
    /// standard table only key attributes are refused.
    /// </summary>
    /// <exception cref="XrmdFaultException">404 ObjectDoesNotExist; 400 as
    /// <see cref="ElasticRecordKey.From(TableDefinition, Guid, IDictionary{string, object?}?, Request?, Record?)"/> and
    /// <see cref="ElasticWriteRules.DemandUpdate"/>.</exception>
    public static async Task BeforeUpdateAsync(DataSession s, TableDefinition table, Record target, Request request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(target);
        if (!ElasticTables.IsElastic(table))
        {
            ElasticRecordKey.Of(table, new RecordReference
            {
                LogicalName = table.LogicalName ?? "", Id = IdOf(table, target), KeyAttributes = target.KeyAttributes,
            }, request);
            return;
        }
        ElasticTables.DemandOneRowId(table, target); // final review I4: the row the guard checked
        var key = ElasticRecordKey.From(table, IdOf(table, target), target.KeyAttributes, request, target);
        if (key.Id == Guid.Empty) return; // no id: the Update refuses it
        var stored = await LockInPartitionAsync(s, table, key, ct);
        ElasticWriteRules.DemandUpdate(table, target, stored);
    }

    /// <summary>
    /// Before the Delete of <paramref name="target"/> (stage 30): on an elastic table the row must exist in the partition the
    /// request names (404 otherwise), locked until the end of the transaction. Returns the id to delete.
    /// </summary>
    /// <exception cref="XrmdFaultException">404 ObjectDoesNotExist; 400 as
    /// <see cref="ElasticRecordKey.From(TableDefinition, Guid, IDictionary{string, object?}?, Request?, Record?)"/>.</exception>
    public static async Task<Guid> BeforeDeleteAsync(DataSession s, TableDefinition table, RecordReference target, Request request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (ElasticRecordKey.Of(table, target, request) is not { } key) return target.Id;
        await LockInPartitionAsync(s, table, key, ct);
        return key.Id;
    }

    /// <summary>
    /// The row of <paramref name="key"/>, update-locked until the end of the transaction: its stored <c>partitionid</c>.
    /// </summary>
    /// <exception cref="XrmdFaultException">404 ObjectDoesNotExist when no row has this id in this partition.</exception>
    public static async Task<string?> LockInPartitionAsync(DataSession s, TableDefinition table, ElasticRecordKey key, CancellationToken ct) =>
        await FindAsync(s, table, key, lockRow: true, ct) is (true, var stored)
            ? stored
            : throw XrmdFaultException.ObjectDoesNotExist(table.LogicalName!, key.Id);

    /// <summary>
    /// Whether a row has the id and partition of <paramref name="key"/> (with <paramref name="lockRow"/>, update-locked until the
    /// end of the transaction, and its key range held when it does not exist), and its stored <c>partitionid</c>.
    /// </summary>
    public static async Task<(bool Found, string? Partition)> FindAsync(DataSession s, TableDefinition table, ElasticRecordKey key, bool lockRow,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(table);
        var d = s.Dialect;
        var column = d.Quote(ElasticTables.PartitionId);
        // Exact (ruling E1): a binary collation, whatever the column's; '=' still ignores trailing spaces on SQL Server, the byte
        // length does not.
        var partition = key.PartitionId is null
            ? $"{column} IS NULL"
            : $"{d.BinaryCollate(column)} = {PartitionParameter} AND {d.DataLength(column)} = {d.DataLength(PartitionParameter)}";
        // Plan 2.7b, Task 5: on PostgreSQL the key lock stands for the key range a missing row holds on SQL Server (an Upsert
        // then creates the row), taken first as every writer of the row does (CoreOperations' row lock).
        if (lockRow) await s.KeyLockAsync(table.LogicalName!, key.Id, ct);
        var lockMode = RowLock.UpdateRowRange;
        await using var cmd = s.Command(
            $"SELECT {column} FROM {s.DataTable(table.LogicalName!)}{(lockRow ? d.LockHint(lockMode) : "")} " +
            $"WHERE {d.Quote(SystemAttributes.PrimaryIdName(table))} = {IdParameter} AND {partition}{(lockRow ? d.LockClause(lockMode) : "")}");
        cmd.AddParameter(IdParameter, DbType.Guid, key.Id);
        if (key.PartitionId is not null)
            cmd.AddParameter(PartitionParameter, DbType.String, key.PartitionId, ElasticTables.PartitionIdMaxLength);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return (false, null);
        return (true, rd.IsDBNull(0) ? null : rd.GetString(0));
    }

    /// <summary>
    /// The partition column (<c>{lookup}pid</c>) of each lookup to an elastic table that <paramref name="row"/> writes: the
    /// partition of the key the reference was given with, none when the key has no <c>partitionid</c> (the row must exist in it, 404
    /// otherwise), else the stored partition of the referenced row; null when the lookup is cleared. A lookup without such a column is
    /// left alone. The referenced table is read with <see cref="IMetadataStore.GetTable(string)"/>.
    /// </summary>
    /// <param name="columns">The columns of <paramref name="row"/>'s table by logical name.</param>
    /// <exception cref="XrmdFaultException">404 when the row a key names is not in its partition; 400 for an invalid key.</exception>
    public static async Task ApplyLookupPartitionsAsync(DataSession s, IMetadataStore store, IReadOnlyDictionary<string, ColumnDefinition> columns,
        Record row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(row);
        foreach (var (name, value) in row.Attributes.ToList())
        {
            if (columns.GetValueOrDefault(name) is not LookupColumn || !columns.ContainsKey(ElasticTables.PartitionColumnOf(name)))
                continue;
            var pid = ElasticTables.PartitionColumnOf(name);
            if (value is not RecordReference reference)
            {
                row[pid] = null;
                continue;
            }
            if (store.GetTable(reference.LogicalName ?? "") is not { } target || !ElasticTables.IsElastic(target)) continue;
            if (reference.KeyAttributes is { Count: > 0 } keys)
            {
                // By key, as everywhere (ruling E1): a key without partitionid names a row stored without one.
                var key = ElasticRecordKey.From(target, reference.Id, keys, null);
                if (!(await FindAsync(s, target, key, lockRow: false, ct)).Found)
                    throw XrmdFaultException.ObjectDoesNotExist(target.LogicalName!, key.Id);
                row[pid] = key.PartitionId;
                continue;
            }
            // By id alone: the partition the row is stored in (a missing row is the reference check's 404).
            if (await StoredPartitionAsync(s, target, reference.Id, ct) is (true, var stored)) row[pid] = stored;
        }
    }

    /// <summary>
    /// The partition the row <paramref name="id"/> of the elastic table <paramref name="table"/> is stored in, found by id alone (the
    /// id is unique, ruling E1); not found for a missing row.
    /// </summary>
    public static async Task<(bool Found, string? Partition)> StoredPartitionAsync(DataSession s, TableDefinition table, Guid id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(table);
        await using var cmd = s.Command(
            $"SELECT {s.Quote(ElasticTables.PartitionId)} FROM {s.DataTable(table.LogicalName!)} WHERE {s.Quote(SystemAttributes.PrimaryIdName(table))} = {IdParameter}");
        cmd.AddParameter(IdParameter, DbType.Guid, id);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return (false, null);
        return (true, rd.IsDBNull(0) ? null : rd.GetString(0));
    }

    /// <summary>
    /// The Update a file message (CommitFileBlocksUpload, DeleteFile) runs on the record of <paramref name="target"/>, which it
    /// names by id alone: on an elastic table it carries the partition the row is stored in as the <c>partitionId</c> parameter,
    /// so that a row stored with a partition is found (plan 3.4, final review I2). A plain Update by id elsewhere. On the model since
    /// S.2f4 (Decision 3): the pipeline's boundary pairs it with today's typed Update request, which a step of the inner Update sees.
    /// </summary>
    public static async Task<Request> FileUpdateAsync(DataSession s, TableDefinition table, Record target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(target);
        var update = new Request { Name = "Update", Parameters = { ["Target"] = target } };
        if (ElasticTables.IsElastic(table) && await StoredPartitionAsync(s, table, target.Id, ct) is (true, { } partition))
            update.Parameters[ElasticRecordKey.PartitionIdParameter] = partition;
        return update;
    }

    /// <summary>
    /// The session token of a write of the row <paramref name="id"/> of an elastic table (<see cref="SessionToken"/>): <c>0:</c> and the
    /// row's <c>versionnumber</c>, read in the write's transaction. Null for a standard table or when no row has the id.
    /// </summary>
    public static async Task<string?> SessionTokenAsync(DataSession s, TableDefinition table, Guid id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (!ElasticTables.IsElastic(table)) return null;
        ArgumentNullException.ThrowIfNull(s);
        await using var cmd = s.Command(
            $"SELECT CAST({s.Quote("versionnumber")} AS bigint) FROM {s.DataTable(table.LogicalName!)} WHERE {s.Quote(SystemAttributes.PrimaryIdName(table))} = {IdParameter}");
        cmd.AddParameter(IdParameter, DbType.Guid, id);
        return await cmd.ExecuteScalarAsync(ct) is long version ? "0:" + version.ToString(CultureInfo.InvariantCulture) : null;
    }

    /// <summary>
    /// <paramref name="to"/> with the parameters of <paramref name="from"/> that name the row's partition (<c>partitionId</c>, in any
    /// case, in order, values as they are), so a single-record request a bulk request fans out to keeps them (S.2e4d2 Decision 4).
    /// </summary>
    public static Request CarryParameters(Request from, Request to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        foreach (var (name, value) in from.Parameters)
            if (string.Equals(name, ElasticRecordKey.PartitionIdParameter, StringComparison.OrdinalIgnoreCase))
                to.Parameters[name] = value;
        return to;
    }

    /// <summary>The id of <paramref name="target"/>: <see cref="Record.Id"/>, else its primary key attribute.</summary>
    private static Guid IdOf(TableDefinition table, Record target) =>
        target.Id != Guid.Empty ? target.Id
        : target.Attributes.TryGetValue(SystemAttributes.PrimaryIdName(table), out var value) && value is Guid id ? id
        : Guid.Empty;
}
