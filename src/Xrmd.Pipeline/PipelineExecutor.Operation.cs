using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Pipeline.Merge;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Security;
using TableDefinition = Xrmd.Model.Metadata.TableDefinition;

namespace Xrmd.Pipeline;

/// <summary>
/// The boundary of stages 20 and 30 of the <see cref="PipelineExecutor"/> and its stage 30, on the model request, reaching the
/// chain's twins through <see cref="IChainEdge"/> (S.2i3b2b1, Decision 6).
/// </summary>
public sealed partial class PipelineExecutor
{
    /// <summary>
    /// The start of the boundary (Decision 4), after the pre-operation steps: the internal checks of stage 20 run on the model request
    /// (custom API authoring, registration, process writes, service endpoints, then the mail secrets and, X.18, a secret
    /// environment variable value leave it), then the window of a
    /// message the core does not answer on the model opens: the model request is written into the SDK request once, which the core holds
    /// from here.
    /// </summary>
    /// <remarks>
    /// S.2e3c2b (Decisions 2 and 4): the model request is current here (every view's <c>InputParameters</c> is read back after each
    /// step), so the checks run on it as it is, in today's order, the first fault winning. When a check changed it (the custom API
    /// defaults and <c>sdkmessageid</c>, the registration fills, a workflow's <c>type</c>, an endpoint's id and <c>isauthvalueset</c>
    /// without <c>authvalue</c>, a Target without its mail secrets), the model is written out once, so the caller's request holds
    /// what it holds today, its attributes in today's order (the write-out removes and sets by key: <c>SdkRecords.Refill</c>); on a refusal it is written out for a table a check writes (<see cref="StageCheckTables"/>: a refusal after a
    /// partial change leaves the caller's Target as today), and for no other table. A check that changed nothing crosses nothing; the
    /// stored rows the checks read are read by the core with no mirror (<see cref="StoredImageAsync"/>).
    /// S.2e3b and S.2e3c2b (Decision 8): a message the core answers on the model (<see cref="Run.CoreOnModel"/>: every core message
    /// since S.2f4) runs on the model request, so no window is held for it. S.2f4 (Decision 4): the window opens only for a stage 30
    /// that is not the core's dispatch and runs no hook of the workflows (a custom action or API, an SDK plug-in type or no stage 30 at
    /// all; a XAML action and <c>ExecuteWorkflow</c> hold none (S.2h1d, Decision 6), see <see cref="Run.HooksOnModel"/>), after the checks,
    /// with the one <c>Out</c> that also carries what they changed, so the SDK request its hooks work on carries no secret; the
    /// <see cref="CoreHandOff.Held"/> seam sees its model request.
    /// S.2e3c3a (Decision 7): a merge run (<see cref="Run.MergeOnModel"/>) holds no window either: the SDK request is current here (every
    /// view's bags are its own collections and were read back; the guard and the checks wrote out what they changed), so nothing is
    /// written out and <see cref="CoreHandOff.Held"/> is not called. Its level is still held (<see cref="IChainEdge.HoldLevel"/>),
    /// so a lend or a serialization of this level during stage 30 reads the SDK request first, and <see cref="ReleaseCore"/> still
    /// reads it back once: an inner step that changes in place an SDK instance the caller shares changes the caller's objects as today.
    /// The window's writes and reads of the SDK request go through the chain's edge (S.2i3b2b1, Decision 2).
    /// </remarks>
    private async Task HoldAtCoreAsync(Run run, CancellationToken ct)
    {
        if (!run.CustomAction) await StageChecksAsync(run, ct);
        if (run.CoreOnModel || run.HooksOnModel) return;
        if (!run.MergeOnModel) edge.WriteOut(run.Mirror, run.Request);
        // A nested request on the caller's own collection shares the caller's bag: only the execution that registered it removes it.
        run.HeldAtCore = true;
        run.OwnsAtCore = edge.HoldLevel(run.Mirror, run.Request);
        if (!run.MergeOnModel) CoreHandOff.Held.Value?.Invoke(run.Request);
    }

    /// <summary>
    /// The end of the boundary, after stage 30 and its follow-ups (also when they failed): the model reads the SDK request back once,
    /// through the chain's edge (<see cref="IChainEdge.ReleaseLevel"/>, S.2i3b2b1, Decision 2).
    /// </summary>
    private void ReleaseCore(Run run)
    {
        if (!run.HeldAtCore) return;
        run.HeldAtCore = false;
        edge.ReleaseLevel(run.Mirror, run.Request, run.OwnsAtCore);
    }

    /// <summary>
    /// Stage 30: the custom API's plug-in type, the XAML action, <c>ExecuteWorkflow</c>, the bulk inner executions or the Upsert's inner
    /// execution (on the model request, S.2e3c3a: <see cref="BulkAsync"/>, <see cref="StandardUpsertAsync"/>) or the core operation;
    /// then the follow-ups of the same transaction.
    /// </summary>
    private async Task MainOperationAsync(Run run, ExecutionState execution, CancellationToken ct)
    {
        var invocation = run.Invocation;
        var session = run.Session;
        var context = run.Context;
        var message = run.Message;
        if (run.Api is { } api) await RunMainOperationAsync(api, run, execution, ct);
        // (S.2h1d, Decisions 5 and 6): the XAML action and ExecuteWorkflow run their hooks on a copy of the model context and on the model
        // request, current at stage 30 (no window is held for them).
        if (run.Action is { } action)
            await _workflows.RunActionAsync(this, action, context.Clone(context.Stage), WithoutServerValues(invocation), session, ct);
        // (S.2i3b2b1, Decision 3): each answer is the model handle of today's typed SDK response, built by the chain's edge.
        run.Response = run.CustomAction
            ? edge.CustomActionResponse(run.Mirror, message) // a custom action has no core operation
            : string.Equals(message, ExecuteWorkflowMessage, StringComparison.OrdinalIgnoreCase)
            ? edge.ExecuteWorkflowResponse(run.Mirror,
                await _workflows.ExecuteWorkflowAsync(this, run.Request, context.Clone(context.Stage), WithoutServerValues(invocation),
                    session, ct))
            : run.BulkTable is { } bulkTable
            ? await BulkAsync(run, bulkTable, ct)
            : run.UpsertTable is { } upsertTable
            ? await StandardUpsertAsync(run, upsertTable, ct)
            : await CoreOperationAsync(run, ct);
        // Plan 2.14: the activation of an assigned definition follows its owner, in the same transaction;
        // so does it after an Update of ownerid, which plan 2.21 (A16) accepts on an Activated definition.
        if (!run.CustomAction && run.EntityName == WorkflowSchema.Table && run.EntityId != Guid.Empty
            && (string.Equals(message, "Assign", StringComparison.OrdinalIgnoreCase)
                || (string.Equals(message, "Update", StringComparison.OrdinalIgnoreCase)
                    && run.Request.Parameters.TryGetValue(Target, out var written) && written is Record ownerWrite
                    && ownerWrite.Attributes.ContainsKey("ownerid"))))
            await _workflows.OnAssignedAsync(session, run.EntityId, ct);
        if (run.ApiMessage is { } deletedApiMessage) await customApiAuthoring.AfterDeleteAsync(deletedApiMessage, session, ct);
        if (run.WebhookSecret is { } endpoint) await webhookSecrets.MarkSetAsync(endpoint, session, ct);
    }

    /// <summary>
    /// The core operation on the model (S.2e3a): the core gets the model request (no window is held for it since S.2f4, when the last
    /// bridged messages moved to the model). S.2e3c3b1 (Decision 6): the call goes through the SDK boundary with the chain's mirror,
    /// which pairs the core's model answer with today's typed response; since S.2i3b2b1 (Decision 2) through the chain's edge
    /// (<see cref="IChainEdge.CoreAsync"/>). The answer is that model response (S.2i3b2b1, Decision 3), whose typed twin
    /// <see cref="ResponseToContext"/> reads in only when it is observed and is still unread.
    /// </summary>
    private async Task<Response> CoreOperationAsync(Run run, CancellationToken ct)
    {
        var invocation = run.Invocation;
        var paired = await edge.CoreAsync(run.Mirror, core, run.Request,
            new CoreCall(invocation.Caller, run.Session, (nested, c) => CoreNestedAsync(nested, run, c), invocation.ServerSetValues), ct);
        run.CoreResponse = paired;
        return paired;
    }

    /// <summary>
    /// Stage 30 of an Upsert on a standard table (S.2e3c3a, Decisions 5 and 8), on the model request: its model Target (400 when it is
    /// missing or not a record, with today's text), the create-only guard (<see cref="CreateOnlyGuardedAsync"/>), then
    /// <see cref="StandardUpsert.ExecuteAsync"/>, whose inner Create or Update carries the Upsert's other parameters and runs as an inner
    /// execution (<see cref="RunInnerAsync"/>); its answer is read in only when it is an unread shell, before the id of a Create is read.
    /// The answer is an unread shell of today's typed <c>UpsertResponse</c>, built by the chain's edge
    /// (<see cref="IChainEdge.UpsertResponse"/>, S.2i3b2b1, Decision 3) and never converted unless something observes it.
    /// </summary>
    private async Task<Response> StandardUpsertAsync(Run run, TableDefinition table, CancellationToken ct)
    {
        var target = run.Request.Parameters.TryGetValue(Target, out var t) && t is Record upsertTarget
            ? upsertTarget
            : throw XrmdFaultException.InvalidArgument(
                $"Required parameter '{Target}' of request '{run.Message}' is missing or not a {SdkTypeNames.Of(typeof(Record))}.");
        await CreateOnlyGuardedAsync(run, ct);
        var (created, id) = await StandardUpsert.ExecuteAsync(target, table, core, run.Session, async inner =>
        {
            var answer = await RunInnerAsync(StandardUpsert.CarryParameters(run.Request, inner), InnerKind.Upsert, run, ct);
            if (edge.IsUnread(run.Mirror, answer) && edge.HasTwin(run.Mirror, answer)) edge.ReadIn(run.Mirror, answer);
            return answer;
        }, StandardUpsert.IsCreateOnly(run.Request), ct);
        return edge.UpsertResponse(run.Mirror, created, table.LogicalName!, id);
    }

    /// <summary>
    /// Stage 30 of a bulk message on a standard table (S.2e3c3a, Decisions 3 and 5), on the model request: <see cref="BulkStage.ExecuteAsync"/>
    /// runs each target as an inner execution (<see cref="RunInnerAsync"/>), in order. The answer is an unread shell of today's typed
    /// bulk response, built by the chain's edge from the twins of the inner answers (<see cref="IChainEdge.BulkResponse"/>, S.2i3b2b1,
    /// Decision 3: an <c>UpsertMultipleResponse</c> holds the inner runs' own <c>UpsertResponse</c> instances), and never converted
    /// unless something observes it.
    /// </summary>
    private async Task<Response> BulkAsync(Run run, TableDefinition table, CancellationToken ct)
    {
        var singles = await BulkStage.ExecuteAsync(run.Request, table, inner => RunInnerAsync(inner, InnerKind.Bulk, run, ct), ct);
        return edge.BulkResponse(run.Mirror, run.Message, singles);
    }

    /// <summary>
    /// A request the core issues (the record Update of CommitFileBlocksUpload, a delete cascade) runs as a plug-in-issued request would:
    /// one level deeper, with (a copy of) this message's context as its ParentContext. Plan 4.1c: it keeps the server shared variables
    /// (the queueitem Create of a delivery's AddToQueue carries the delivery's), not the server values. The boundary's nested delegate
    /// has just paired the request (S.2f4: the file messages' Update too, built on the model), so its twin in the chain is the typed
    /// request of its name (<see cref="IChainEdge.NestedEntry"/>, S.2i3b2b2, Decision 6). The guard reads the core's marks, such as
    /// <see cref="CascadeHint"/>, on <paramref name="nested"/> itself, the model twin of that request (S.2e3c2a, Decision 5). The answer
    /// goes back as the model twin of the nested execution's response (an unread shell when nothing converted it), so the core gets
    /// that response unchanged and filled.
    /// </summary>
    private async Task<Response> CoreNestedAsync(Request nested, Run run, CancellationToken ct)
    {
        var (answer, _) = await ExecuteAsync(edge.NestedEntry(run.Mirror, nested),
            run.Invocation with
            {
                // A copy of this context (same stage and values, shared bags) per call, as for the inner executions: the view
                // of a copy lent once is never lent again with values of a later stage.
                Session = run.Session, Parent = run.Context.Clone(run.Context.Stage), Depth = run.Invocation.Depth + 1,
                IsCoreCascade = CascadeHint.IsMarked(nested),
                ServerSetValues = null,
            }, null, ct);
        // The nested execution answered with its core's typed response (paired with an unread shell in this chain's mirror when nothing
        // observed it) or with the response it wrote out of its model (FinishResponse): the model answer is that pair's (S.2i3b2b2,
        // Decision 5).
        return answer;
    }

    /// <summary>
    /// Runs the model request <paramref name="inner"/> as an inner execution of <paramref name="run"/> (#76, ruling B4): marked with
    /// <paramref name="kind"/> (<see cref="InnerExecution"/>), in its session and transaction (which it never commits or rolls back:
    /// the outer execution owns it), at the <b>same</b> depth (unlike a plug-in's call), with the outer context as its
    /// <c>ParentContext</c> (a copy that reports the outer's current stage, <see cref="MainOperation"/>: inner runs only happen
    /// there). Its failure propagates to the outer execution, which rolls the whole transaction back. An Upsert's inner run gets the
    /// outer model Target, whose mail secrets its own Target takes when it crosses in (Decision 6).
    /// </summary>
    /// <remarks>
    /// The entry is built by the chain's edge (<see cref="IChainEdge.InnerEntry"/>, S.2i3b2b2, Decision 6), whose implementation says
    /// how the inner crossing reads it in. The answer is the model twin of the inner response (an unread shell when nothing converted
    /// it).
    /// </remarks>
    private async Task<Response> RunInnerAsync(Request inner, InnerKind kind, Run run, CancellationToken ct)
    {
        var outerTarget = kind == InnerKind.Upsert && run.Request.Parameters.TryGetValue(Target, out var t) ? t as Record : null;
        var (answer, _) = await ExecuteAsync(edge.InnerEntry(run.Mirror, inner, outerTarget),
            run.Invocation with { Session = run.Session, Parent = run.Context.Clone(MainOperation), ServerSetValues = null },
            new InnerRun(kind, outerTarget), ct);
        return answer;
    }
}

/// <summary>
/// S.2e3a: the hand-off of a request at the core. Since S.2f4 (Decision 4) no core message is held: every one runs on the model request
/// (the bridge that read the held SDK request, and the held map it read, are gone; the seam of the SDK handler it ran went with
/// S.2f5a). What stays is the test seam <see cref="Held"/>, for the window the pipeline still opens around a stage 30 that is not the
/// core's dispatch (custom actions and APIs; the XAML actions and <c>ExecuteWorkflow</c> hold none (S.2h1d, Decision 6)).
/// </summary>
internal static class CoreHandOff
{
    /// <summary>
    /// Test seam: called by <c>HoldAtCoreAsync</c> with the model request of each run that opens a window at the core (S.2e3c2b,
    /// Decision 8; S.2f4: only a stage 30 that is not the core's dispatch).
    /// </summary>
    internal static readonly AsyncLocal<Action<Request>?> Held = new();
}
