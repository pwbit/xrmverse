using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Audit;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;

namespace Xrmd.Core;

/// <summary>
/// S.2e3b: the SDK twins of the public Create and Update members of <see cref="CoreOperations"/> whose bodies moved to the model. Each
/// keeps the old name and signature, so the callers still on the SDK (tests) are not edited, and writes the model answer out once. They
/// stay in the SDK half until S.2i3, as their bodies call private members of the model half (<c>CreateValidatedAsync</c>,
/// <c>NoMailSecrets</c>, the <c>UpdateRecordAsync</c> overload that takes the twin's validation): a copy through the public model
/// members would move where the caller's entity is written back (S.2i2b, Decision 4). The other twins moved into the organization
/// service's SDK edge or to the tests, or went with their last caller (S.2i2b, Decisions 2 and 5).
/// </summary>
public sealed partial class CoreOperations
{
    /// <summary>
    /// The SDK twin of <see cref="CreateRecordAsync(DataSession, Caller, Record, CancellationToken, bool, IReadOnlyDictionary{string, object?}?)"/>:
    /// the caller's entity read in as a copy (<see cref="WriteTwin"/>, which leaves the entity as before: only the validation changes it
    /// in place), the server values converted, and the model body run. S.2e3c2b (Decision 6): no mail secret is claimed here, as only
    /// the pipeline strips, from its model Target (a secret still in the entity is taken out of the copy by the body).
    /// </summary>
    /// <exception cref="Errors.XrmdFaultException">As the model member.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="serverSetValues"/> names a column the table does not have.</exception>
    public async Task<Guid> CreateAsync(DataSession s, Caller caller, Entity entity, CancellationToken ct, bool detectDuplicates = false,
        IReadOnlyDictionary<string, object?>? serverSetValues = null)
    {
        var (record, validate) = WriteTwin(entity, isCreate: true);
        var (m, attrs) = validate(record);
        return await CreateValidatedAsync(s, caller, m, attrs, record, NoMailSecrets, ct, detectDuplicates, ModelValues(serverSetValues));
    }

    /// <summary>
    /// The SDK twin of <see cref="UpdateRecordAsync(DataSession, Caller, Record, CancellationToken, bool)"/>: the caller's entity read in
    /// as a copy (<see cref="WriteTwin"/>) and the model body run (no mail secret claimed, as for the Create twin).
    /// </summary>
    /// <exception cref="Errors.XrmdFaultException">As the model member.</exception>
    public Task UpdateAsync(DataSession s, Caller caller, Entity entity, CancellationToken ct, bool detectDuplicates = false) =>
        UpdateAsync(s, caller, entity, AuditActions.Update, null, ct, detectDuplicates);

    private Task UpdateAsync(DataSession s, Caller caller, Entity entity, int auditAction, ServerValues? server, CancellationToken ct,
        bool detectDuplicates = false)
    {
        var (record, validate) = WriteTwin(entity, isCreate: false);
        return UpdateRecordAsync(s, caller, record, auditAction, server, NoMailSecrets, validate, ct, detectDuplicates);
    }

    /// <summary>
    /// The record an SDK write works on: a copy of <paramref name="entity"/> (one <c>ToModel</c>), so the body never writes the caller's
    /// entity; and the validation to run on it (<see cref="ValidateRecord"/>), which changes the entity in place as the SDK body did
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
    private (Record Record, Func<Record, (TableDefinition, Dictionary<string, ColumnDefinition>)> Validate) WriteTwin(Entity entity, bool isCreate)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if ((store.GetTable(entity.LogicalName ?? "") is { } table && ElasticTables.IsElastic(table)) || entity.KeyAttributes is { Count: > 0 }
            || entity.Attributes.Values.Any(v => v is EntityReference { KeyAttributes.Count: > 0 }))
        {
            var mirror = new SdkMirror();
            var twin = (Record)mirror.In(entity)!;
            return (twin, record =>
            {
                if (!ReferenceEquals(record, twin)) return ValidateRecord(record, isCreate);
                try
                {
                    return ValidateRecord(record, isCreate);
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
            if (!ReferenceEquals(record, copy)) return ValidateRecord(record, isCreate);
            try
            {
                return ValidateRecord(record, isCreate);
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
