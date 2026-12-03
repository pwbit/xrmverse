using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;

namespace Xrmd.Core.Elastic;

/// <summary>
/// Stage 30 of <c>Upsert</c> on an elastic table (plan 3.4, ruling E6): the row of the target's id and partition is created when
/// it is not found, else replaced: every column the caller can write and the target does not carry becomes null. The core
/// Create or Update runs directly (as the <c>Upsert</c> message, so no Create or Update step fires), with its audit and change
/// tracking. A standard table's Upsert never reaches it: the pipeline runs it as an inner Create or Update (#76, ruling B10).
/// S.2e4d2 (Decision 3): on the model request; the SDK boundary keeps the caller's own Target record in step with what it changes
/// in the Target (<c>CoreSdkBoundary.KeepCallerTarget</c>).
/// </summary>
public sealed class ElasticUpsert(CoreOperations core)
{
    /// <summary>The message name.</summary>
    public const string MessageName = "Upsert";

    /// <summary>
    /// Creates or replaces the row of <paramref name="target"/> (its id: <see cref="Record.Id"/>, its primary key attribute or its
    /// key attributes; its partition, as for an Update: the key attribute <c>partitionid</c>, else the <c>partitionId</c> parameter
    /// of <paramref name="request"/> when not null, else the <c>partitionid</c> value). A target without id is created with a new one.
    /// <paramref name="target"/> is validated in place, as the Create's validation changes its record (the id and <c>partitionid</c>
    /// of its key attributes filled in, the values of calculated columns removed), also when a later check refuses it.
    /// </summary>
    /// <returns><c>RecordCreated</c>, <c>Target</c> (a reference to the row) and the session token.</returns>
    /// <exception cref="NotSupportedException">The table is a standard one (the pipeline handles that Upsert itself).</exception>
    /// <exception cref="XrmdFaultException">400 for invalid input; 412 DuplicateRecord when the id is stored in another
    /// partition (ruling E1); 400 when the <c>partitionid</c> value differs from the partition the request names; the faults of
    /// the Create or Update.</exception>
    public async Task<Response> ExecuteAsync(DataSession s, Caller caller, Record target, Request request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(target);
        var table = core.TableOf(target.LogicalName);
        if (!ElasticTables.IsElastic(table)) throw new NotSupportedException($"Request '{MessageName}' is not supported yet.");
        core.ValidateRecord(target, isCreate: true); // the id and partition from the key attributes, the create rules
        var pk = SystemAttributes.PrimaryIdName(table);
        var id = target.Id != Guid.Empty ? target.Id : target.GetValue<Guid?>(pk) ?? Guid.Empty;
        var partition = ElasticRecordKey.From(table, id, target.KeyAttributes, request, target).PartitionId;
        // A value naming another partition than the key or the parameter is refused, never moved or dropped (as an Update).
        if (target.Attributes.TryGetValue(ElasticTables.PartitionId, out var given) && !Equals(given, partition))
            throw XrmdFaultException.InvalidArgument(
                $"The partitionid value of the '{table.LogicalName}' record differs from the partition the request names.");

        bool created;
        if (id == Guid.Empty || !(await ElasticRecords.FindAsync(s, table, new ElasticRecordKey(id, partition), lockRow: true, ct)).Found)
        {
            // Not found in this partition: created (an id stored in another partition is the Create's DuplicateRecord, ruling E1).
            var row = new Record(table.LogicalName!, id);
            foreach (var (name, value) in target.Attributes) row[name] = value;
            if (partition is not null) row[ElasticTables.PartitionId] = partition;
            id = await core.CreateRecordAsync(s, caller, row, ct);
            created = true;
        }
        else
        {
            await core.UpdateRecordAsync(s, caller, Replacement(table, target, id), ct);
            created = false;
        }
        var response = new Response
        {
            Name = MessageName,
            Results = { ["RecordCreated"] = created, ["Target"] = new RecordReference { LogicalName = table.LogicalName!, Id = id } },
        };
        return await CoreOperations.WithSessionTokenAsync(s, table, id, response, ct);
    }

    /// <summary>
    /// The Update that replaces the row <paramref name="id"/> by <paramref name="target"/>: its values, and null for each column
    /// of the table the caller can write that it does not carry (custom columns and <c>ttlinseconds</c>; the id, the partition,
    /// the owner, files and images are kept).
    /// </summary>
    private static Record Replacement(TableDefinition table, Record target, Guid id)
    {
        var pk = SystemAttributes.PrimaryIdName(table);
        var update = new Record(table.LogicalName!, id);
        foreach (var name in ElasticTables.UpsertClearedColumns(table, target.Contains)) update[name] = null;
        foreach (var (name, value) in target.Attributes)
            if (name != pk && name != ElasticTables.PartitionId) update[name] = value;
        return update;
    }
}
