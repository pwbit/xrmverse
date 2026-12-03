using Xrmd.Abstractions;
using Xrmd.Core.Elastic;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;
using Xrmd.Pipeline;

namespace Xrmd.Core;

/// <summary>
/// S.2e4a (Decision 6): <c>CalculateRollupField</c> on the model request. The core reads its parameters as model values and answers a
/// model <see cref="Response"/>; the SDK boundary (<c>CoreSdkBoundary</c>) pairs it with today's typed SDK response and keeps the
/// caller's <c>Target</c> by key in step with the id filled here.
/// </summary>
public sealed partial class CoreOperations
{
    /// <summary>
    /// CalculateRollupField's stage 30 (plan 2.12b, ruling R10): calculates <c>FieldName</c> of the row <c>Target</c> only, as the
    /// system (R12: no row or field security on the sources), in the call's transaction, and returns the row with the rollup's value,
    /// <c>_date</c>, <c>_state</c> (and <c>_base</c> for Currency), each column the caller cannot read (field security of the rollup,
    /// which its companions follow) set to null in place. The guard has demanded Write on the row before (0x8004E027). The checks run
    /// in the SDK handler's order: server values, <c>Target</c>, <c>FieldName</c>, the table and its key attributes, the calculator.
    /// </summary>
    /// <exception cref="InvalidOperationException">Server values (written on a Create only).</exception>
    /// <exception cref="XrmdFaultException">400 for a missing parameter, an unknown table or a refused key; 500 without a rollup
    /// calculator; 400 0x80060554 for a column that is not a rollup; 404 for a row that does not exist; 400 0x80060547 / 0x8004E025
    /// above the online limits (R6).</exception>
    private async Task<Response> CalculateRollupFieldAsync(Request request, CoreCall call, CancellationToken ct)
    {
        if (call.ServerSetValues is not null)
            throw new InvalidOperationException($"Server values are written on a Create only, not on '{request.Name}'.");
        var target = Parameter<RecordReference>(request, "Target", "EntityReference");
        var field = StringParameter(request, "FieldName");
        var table = NormalizeRollupTarget(target);
        // Never a silent no-op: a host without the calculator cannot answer the message.
        if (rollups is null)
            throw new XrmdFaultException(ErrorCodes.Unexpected, $"{CalculateRollupFieldMessage} is not available: the rollup calculator is not configured.", 500);
        var record = await rollups.CalculateOneAsync(call.Session, target, field, ct);
        if (call.Caller != Caller.Internal)
        {
            var hidden = (await AuditFieldSecurity.HiddenAsync(queryExecutor.Fields, call.Caller, [(table.LogicalName!, target.Id)], call.Session, ct))(
                table.LogicalName!, target.Id);
            foreach (var column in record.Attributes.Keys.Where(hidden.Contains).ToList()) record[column] = null;
        }
        return new Response { Name = CalculateRollupFieldMessage, Results = { ["Entity"] = record } };
    }

    /// <summary>
    /// The model row a <c>CalculateRollupField</c> names, normalised by the core (the organization service normalises the caller's
    /// reference with this member on its model twin before the security check, S.2f5b, so both read the same id): key attributes are
    /// refused on a standard table (400, xrmverse has no alternate keys there); on an elastic table a primary-id key fills an empty
    /// <see cref="RecordReference.Id"/> in place (400 when it differs from the id given), on the model
    /// (<see cref="ElasticRecordKey.Of(TableDefinition, RecordReference, Request?)"/> then
    /// <see cref="ElasticRecordKey.Normalize(TableDefinition, RecordReference)"/>, S.2e4d1). Returns the table.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 for an unknown table or a refused key.</exception>
    internal TableDefinition NormalizeRollupTarget(RecordReference target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var table = TableOf(target.LogicalName);
        ElasticRecordKey.Of(table, target, null);
        ElasticRecordKey.Normalize(table, target);
        return table;
    }
}
