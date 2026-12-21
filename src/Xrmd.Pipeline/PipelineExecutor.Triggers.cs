using Xrmd.Abstractions;
using Xrmd.Audit;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;
using Xrmd.Pipeline.Workflows;
using Xrmd.Security;

namespace Xrmd.Pipeline;

/// <summary>What a write of the <see cref="PipelineExecutor"/> is matched against the real-time workflows on (S.2i3b2a, Decision 6).</summary>
public sealed partial class PipelineExecutor
{
    /// <summary>What a write is matched against the real-time workflows on (plan 2.14, ruling W5).</summary>
    /// <param name="Message">Create, Update, Assign, SetState or Delete.</param>
    /// <param name="Columns">The columns of the <c>Target</c> as the request sent them.</param>
    /// <param name="Owner">The record's owner before the operation; null for a table without owner.</param>
    private sealed record WorkflowTrigger(string Message, IReadOnlyCollection<string> Columns, RecordOwner? Owner);

    /// <summary>
    /// The messages real-time workflows run on; SetState arrives as an Update (<see cref="Sandbox.IChainEdge.SetStateUpdate"/>).
    /// </summary>
    private static readonly HashSet<string> WorkflowMessages = new(StringComparer.OrdinalIgnoreCase) { "Create", "Update", "Assign", "Delete" };

    /// <summary>
    /// The <see cref="WorkflowTrigger"/> of a write, or null when no activated real-time workflow, server-side business rule or
    /// background workflow has the table as its primary entity: then nothing is read (<see cref="IWorkflowPipelineHook.HasRealtimeAsync"/>
    /// and <see cref="IWorkflowPipelineHook.HasBackgroundAsync"/> answer from memory). Read on the model request (S.2e3c2b), which the
    /// views of stage 10 left current.
    /// </summary>
    private async Task<WorkflowTrigger?> WorkflowTriggerAsync(Run run, CancellationToken ct)
    {
        var request = run.Request;
        var entityName = run.EntityName;
        if (entityName is null || !WorkflowMessages.TryGetValue(request.Name!, out var message)
            || !(await _workflows.HasRealtimeAsync(entityName, ct) || await _workflows.HasBackgroundAsync(entityName, ct))) return null;
        var target = request.Parameters.TryGetValue(Target, out var t) ? t as Record : null;
        // W5: a SetState triggers as SetState (its columns are statecode and statuscode), not as an Update of any column.
        if (message == "Update" && AuditActionHint.Of(request) == AuditActions.SetState) message = "SetState";
        IReadOnlyCollection<string> columns = target is null ? [] : target.Attributes.Keys.ToList();
        return new WorkflowTrigger(message, columns,
            await RecordOwnerAsync(message, entityName, run.EntityId, target, run.Invocation.Caller, run.Session, ct));
    }

    /// <summary>
    /// The owner of the record and its business unit, as the scope of a workflow compares them (W5): on a Create the <c>ownerid</c>
    /// the model Target sets (else the caller), otherwise the stored owner, read by the core with no mirror. Null for a table without
    /// owner or a missing record (the core operation reports it). A wrong-typed <c>ownerid</c> or <c>owningbusinessunit</c> fails with
    /// the SDK's cast text (<c>SdkValue</c>, S.2e3c2a Decision 2).
    /// </summary>
    private async Task<RecordOwner?> RecordOwnerAsync(string message, string entityName, Guid entityId, Record? target, Caller caller,
        DataSession session, CancellationToken ct)
    {
        // The model table's ownership, not its SDK view's (S.2i3b2a, Decision 6).
        var table = metadata.GetTable(session, entityName);
        if (table?.OwnershipType is not { } ownership || (ownership & (TableOwnership.UserOwned | TableOwnership.TeamOwned)) == 0) return null;
        if (message == "Create")
        {
            var owner = target?.SdkValue<RecordReference>("ownerid") ?? new RecordReference { LogicalName = "systemuser", Id = caller.UserId };
            if (target?.SdkValue<RecordReference>("owningbusinessunit") is { } unit) return new RecordOwner(owner.Id, unit.Id);
            if (owner.Id == caller.UserId) return new RecordOwner(owner.Id, caller.BusinessUnitId);
            var principal = await StoredImageAsync(owner.LogicalName, owner.Id, ["businessunitid"], session, ct);
            return new RecordOwner(owner.Id, principal?.SdkValue<RecordReference>("businessunitid")?.Id ?? Guid.Empty);
        }
        // No owner can be read (no id, or the record does not exist): the matcher then applies no scope. That is safe: a write of a
        // missing record fails in the core operation (404) and rolls back what a stage 20 workflow did before it; a Create has no id
        // here but takes the branch above.
        if (entityId == Guid.Empty
            || await StoredImageAsync(entityName, entityId, ["ownerid", "owningbusinessunit"], session, ct) is not { } stored
            || stored.SdkValue<RecordReference>("ownerid") is not { } storedOwner) return null;
        return new RecordOwner(storedOwner.Id, stored.SdkValue<RecordReference>("owningbusinessunit")?.Id ?? Guid.Empty);
    }
}
