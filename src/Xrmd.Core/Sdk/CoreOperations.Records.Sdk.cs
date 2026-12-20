using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Audit;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;

namespace Xrmd.Core;

/// <summary>
/// The SDK half of <see cref="CoreOperations"/>, an extension class (S.2i3a, Decision 2): the SDK twins of its public Create and Update
/// members, whose bodies moved to the model (S.2e3b). Each keeps the old name and signature, so its call sites are unchanged, and writes
/// the model answer out once.
/// </summary>
/// <remarks>
/// Their bodies call members of the model half (<c>CreateValidatedAsync</c>, <c>NoMailSecrets</c>, the <c>UpdateRecordAsync</c>
/// overload that takes the twin's validation), internal for them (S.2i3a, Decision 3): a copy through the public model members would
/// move where the caller's entity is written back (S.2i2b, Decision 4). The other twins moved into the organization service's SDK edge
/// or to the tests, or went with their last caller (S.2i2b, Decisions 2 and 5). The class moves to the adapters in S.2i3c.
/// </remarks>
public static class CoreOperationsSdk
{
    /// <summary>
    /// The SDK twin of <see cref="CoreOperations.CreateRecordAsync(DataSession, Caller, Record, CancellationToken, bool, IReadOnlyDictionary{string, object?}?)"/>:
    /// the caller's entity read in as a copy (<see cref="WriteTwin"/>, which leaves the entity as before: only the validation changes it
    /// in place), the server values converted, and the model body run. S.2e3c2b (Decision 6): no mail secret is claimed here, as only
    /// the pipeline strips, from its model Target (a secret still in the entity is taken out of the copy by the body).
    /// </summary>
    /// <exception cref="Errors.XrmdFaultException">As the model member.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="serverSetValues"/> names a column the table does not have.</exception>
    public static async Task<Guid> CreateAsync(this CoreOperations ops, DataSession s, Caller caller, Entity entity, CancellationToken ct,
        bool detectDuplicates = false, IReadOnlyDictionary<string, object?>? serverSetValues = null)
    {
        var (record, validate) = WriteTwin(ops, entity, isCreate: true);
        var (m, attrs) = validate(record);
        return await ops.CreateValidatedAsync(s, caller, m, attrs, record, CoreOperations.NoMailSecrets, ct, detectDuplicates,
            ModelValues(serverSetValues));
    }

    /// <summary>
    /// The SDK twin of <see cref="CoreOperations.UpdateRecordAsync(DataSession, Caller, Record, CancellationToken, bool)"/>: the caller's entity read in
    /// as a copy (<see cref="WriteTwin"/>) and the model body run (no mail secret claimed, as for the Create twin).
    /// </summary>
    /// <exception cref="Errors.XrmdFaultException">As the model member.</exception>
    public static Task UpdateAsync(this CoreOperations ops, DataSession s, Caller caller, Entity entity, CancellationToken ct,
        bool detectDuplicates = false) =>
        UpdateAsync(ops, s, caller, entity, AuditActions.Update, null, ct, detectDuplicates);

    private static Task UpdateAsync(CoreOperations ops, DataSession s, Caller caller, Entity entity, int auditAction,
        CoreOperations.ServerValues? server, CancellationToken ct, bool detectDuplicates = false)
    {
        var (record, validate) = WriteTwin(ops, entity, isCreate: false);
        return ops.UpdateRecordAsync(s, caller, record, auditAction, server, CoreOperations.NoMailSecrets, validate, ct, detectDuplicates);
    }

    /// <summary>
    /// The record an SDK write works on: a copy of <paramref name="entity"/> (one <c>ToModel</c>), so the body never writes the caller's
    /// entity; and the validation to run on it (<see cref="CoreOperations.ValidateRecord"/>), which changes the entity in place as the SDK body did
    /// before S.2e3b (pinned on <c>main</c>): the values of calculated columns are removed from it, and a write by key gets its id and
    /// <c>partitionid</c> in it. When the body validates another record (a copy that dropped a committed file or an unchanged full name),
    /// the entity is left as it is, as before.
    /// </summary>
    /// <remarks>
    /// A write by key goes through a mirror of the call instead, so every in-place change of the key normalization lands in the entity
    /// (its id, its <c>partitionid</c>, the ids of the references by key). Guard (when
    /// <see cref="Elastic.ElasticRecordKey.Normalize(TableDefinition, Record, bool, Func{string, TableDefinition?})"/> can change it): an
    /// elastic table, or key attributes on the entity or on a reference value. Otherwise the validation only removes values, which are
    /// removed from the entity in turn, also when it throws (as the SDK body changed the entity up to a fault).
    /// </remarks>
    private static (Record Record, Func<Record, (TableDefinition, Dictionary<string, ColumnDefinition>)> Validate) WriteTwin(CoreOperations ops,
        Entity entity, bool isCreate)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if ((ops.Store.GetTable(entity.LogicalName ?? "") is { } table && ElasticTables.IsElastic(table)) || entity.KeyAttributes is { Count: > 0 }
            || entity.Attributes.Values.Any(v => v is EntityReference { KeyAttributes.Count: > 0 }))
        {
            var mirror = new SdkMirror();
            var twin = (Record)mirror.In(entity)!;
            return (twin, record =>
            {
                if (!ReferenceEquals(record, twin)) return ops.ValidateRecord(record, isCreate);
                try
                {
                    return ops.ValidateRecord(record, isCreate);
                }
                finally
                {
                    mirror.Out(record);
                }
            });
        }
        var copy = entity.ToModel();
        return (copy, record =>
        {
            if (!ReferenceEquals(record, copy)) return ops.ValidateRecord(record, isCreate);
            try
            {
                return ops.ValidateRecord(record, isCreate);
            }
            finally
            {
                foreach (var name in entity.Attributes.Keys.Where(name => !record.Contains(name)).ToList()) entity.Attributes.Remove(name);
            }
        });
    }

    /// <summary>The server values of an SDK caller as model values (<see cref="SdkRecords.ValueToModel"/>).</summary>
    private static Dictionary<string, object?>? ModelValues(IReadOnlyDictionary<string, object?>? values) =>
        values?.ToDictionary(kv => kv.Key, kv => SdkRecords.ValueToModel(kv.Value), StringComparer.Ordinal);
}
