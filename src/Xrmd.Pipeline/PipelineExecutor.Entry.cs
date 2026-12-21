using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Pipeline.Bulk;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.EnvironmentVariables;
using Xrmd.Pipeline.Mail;
using Xrmd.Pipeline.Merge;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Pipeline.Workflows;

namespace Xrmd.Pipeline;

/// <summary>
/// The entries of the <see cref="PipelineExecutor"/> on the model (S.2i3b2b2, Decision 7): the model entry, the door of the SDK entry
/// and the run of one message from an entry (<see cref="IChainEntry"/>): its preamble, <c>SetState</c>, the chain and the parent's
/// view, the crossing and the stages. They reach the SDK side of the chain through <see cref="IChainEdge"/>; the SDK entry itself is
/// the extension <c>PipelineExecutorSdk.ExecuteAsync</c>.
/// </summary>
public sealed partial class PipelineExecutor
{
    /// <summary>
    /// The model entry of the pipeline (S.2e3c3b2a, Decision 3): runs the model request <paramref name="request"/> the organization
    /// service built, through the same stages as <c>PipelineExecutorSdk.ExecuteAsync</c>,
    /// without reading it in a second time: the request that reaches stage 30 is the caller's own instance, with the marks on it
    /// (create-only, query hint). Its SDK twin is the one the mirror holds, else a typed request of its name written out once.
    /// Precondition: a paired request's SDK twin must be current (as right after <c>mirror.In</c>); the model entry does not write it out.
    /// </summary>
    /// <remarks>
    /// A call made by a running plug-in or workflow (S.2h1d, Decision 4) gives its model context as <see cref="InvocationContext.Parent"/>
    /// and the chain's <see cref="InvocationContext.Mirror"/>: the request crosses with that mirror, and the SDK entry reads the parent's
    /// running view back before the call and writes it again after, as for an SDK call from a plug-in (a parent with no running view is
    /// neither read nor written). The answer of such a call is read: an unread shell is read in once from its twin, so its results hold
    /// what the call answered (a custom or XAML action's outputs). A call without a parent keeps the shell unread until read.
    /// </remarks>
    /// <returns>The model twin of the SDK response: read when the call has a parent context; without one, an unread shell when nothing
    /// converted it.</returns>
    /// <exception cref="XrmdFaultException">The faults of the SDK entry
    /// (<c>PipelineExecutorSdk.ExecuteAsync</c>).</exception>
    /// <exception cref="NotSupportedException">The message is neither a core message nor a custom <c>sdkmessage</c>, or a refused
    /// activity or note message, as for the SDK entry.</exception>
    /// <exception cref="InvalidOperationException"><see cref="InvocationContext.Parent"/> is set without
    /// <see cref="InvocationContext.Mirror"/> (the SDK entry's text), <see cref="InvocationContext.Mirror"/> is
    /// given and the request is already registered with a different mirror (<c>SdkMirror.Register</c>), the invocation's
    /// <see cref="InvocationContext.Chain"/> is given and the request is already registered with a mirror other than the chain's, or any of the conditions of the SDK entry.</exception>
    public async Task<Response> ExecuteModelAsync(Request request, InvocationContext invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(invocation);
        // (S.2h1d, Decision 4): a nested call crosses with its chain's mirror, refused without it as at the SDK entry (before the
        // request is registered with any mirror).
        if (invocation.Parent is not null && invocation.Mirror is null) throw new InvalidOperationException(ParentWithoutMirror);
        // The chain and the entry of the request, on the chain's edge (S.2i3b2b2, Decision 6).
        var (crossChain, entry) = edge.ModelEntry(request, invocation);
        invocation = invocation with { Mirror = crossChain };
        // The model answer is the twin of the SDK response the run answered with (S.2i3b2b2, Decision 5).
        var (answer, chain) = await ExecuteAsync(entry, invocation, null, ct);
        // (S.2h1d, Decision 4): the caller of a nested call reads every answer it gets, and an unread shell reads as empty.
        if (invocation.Parent is not null && edge.IsUnread(chain, answer)) edge.ReadIn(chain, answer);
        return answer;
    }

    /// <summary>The refusal of a call with a parent context but without the mirror of its execution chain (both entries).</summary>
    private const string ParentWithoutMirror =
        "A call with a parent context needs the mirror of its execution chain (InvocationContext.Mirror).";

    /// <summary>
    /// What makes a run an inner execution (#76, ruling B4; S.2e3c2b, Decision 7): its <see cref="InnerKind"/>, marked on the model request
    /// right after the crossing (<see cref="InnerExecution.Mark"/>), and the model Target whose pending mail secrets the inner Target gets
    /// (an Upsert's; null for any other run).
    /// </summary>
    private sealed record InnerRun(InnerKind Kind, Record? SecretsFrom);

    /// <summary>
    /// The door of the SDK entry (S.2i3b2b2, Decision 3): runs <paramref name="entry"/> as an ordinary execution and returns the model
    /// answer with its chain.
    /// </summary>
    internal Task<(Response Answer, IChainMirror Chain)> ExecuteEntryAsync(IChainEntry entry, InvocationContext invocation,
        CancellationToken ct) =>
        ExecuteAsync(entry, invocation, null, ct);

    /// <summary>
    /// <c>PipelineExecutorSdk.ExecuteAsync</c> on the model (S.2i3b2b2, Decision 3): runs
    /// <paramref name="entry"/>, as the inner execution <paramref name="inner"/> (<see cref="RunInnerAsync"/>) or as an ordinary one
    /// (null), and returns the model answer with its chain. The preamble reads the entry's name only; the chain's edge creates the
    /// chain, reads the parent's view back and writes it again, and crosses the entry in.
    /// </summary>
    private async Task<(Response Answer, IChainMirror Chain)> ExecuteAsync(IChainEntry entry, InvocationContext invocation,
        InnerRun? inner, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(invocation);
        // Plan 4.1c: server values are written by a Create only (a server bug otherwise, never a caller's fault).
        if (invocation.ServerSetValues is not null && !string.Equals(entry.Name, "Create", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Server values are written on a Create only, not on '{entry.Name}'.");
        // Migration spec §7.5: the writes of a migration call the core directly; no step, workflow or webhook may run inside one.
        if (MigrationScope.IsActive) throw new InvalidOperationException("The pipeline cannot run inside a migration scope.");
        // A nested call shares its chain's mirror: with a new one the caller's view would be neither read back nor refreshed.
        if (invocation.Parent is not null && invocation.Mirror is null)
            throw new InvalidOperationException(ParentWithoutMirror);
        if (invocation.Depth > MaxDepth)
            throw new XrmdFaultException(ErrorCodes.InfiniteLoopDetected,
                "This workflow job was canceled because the workflow that started it included an infinite loop. Correct the workflow logic and try again.",
                400);

        // #76, ruling B12: no bulk message from a plug-in, whatever the table type.
        if (invocation.Parent is not null && BulkTargets.MessageOf(entry.Name) is { } bulkMessage)
            throw XrmdFaultException.InvalidArgument(BulkStage.FromPluginMessage(bulkMessage));

        if (string.Equals(entry.Name, "SetState", StringComparison.OrdinalIgnoreCase))
        {
            // S.2i3b2b2 (Decision 4): the Update the edge builds runs with this invocation (it makes its own chain when there is
            // none); the answer is held in this chain, a fresh one at a first-level entry.
            await ExecuteAsync(edge.SetStateUpdate(entry), invocation, null, ct);
            var setStateChain = invocation.Mirror ?? edge.NewChain();
            return (edge.SetStateResponse(setStateChain), setStateChain);
        }

        // Plan 2.11 (A18): the activity and note messages xrmverse refuses, with their reason, before any custom message.
        if (ActivitySchema.IsRefusedMessage(entry.Name))
            throw new NotSupportedException(ActivitySchema.RefusedMessageText(entry.Name));

        // A bulk message on a standard table (#76) has no core operation but is no custom action: BulkStage runs its stage 30.
        var customAction = !core.IsCoreMessage(entry.Name) && !BulkStage.Handles(entry.Name);
        // A custom API first (plan 15): its message is also an sdkmessage row, but it runs with its definition.
        var api = customAction ? await customApis.FindAsync(entry.Name, ct) : null;
        // Then a XAML action (plan 2.14, W14): its message is an sdkmessage row too, but its process runs at stage 30.
        var action = customAction && api is null ? await _workflows.FindActionAsync(entry.Name, ct) : null;
        if (customAction && api is null && action is null && !await registry.IsCustomMessageAsync(entry.Name, ct))
            throw new NotSupportedException($"Request '{entry.Name}' is not supported yet.");

        var chain = invocation.Mirror;
        if (chain is null)
        {
            chain = edge.NewChain();
            invocation = invocation with { Mirror = chain };
        }
        // The calling plug-in's (or workflow's) view holds what it did since it was lent: the model takes it before anything runs.
        var parent = invocation.Parent is { } p && edge.EnterParent(chain, p) ? p : null;
        try
        {
            if (invocation.Session is { } session) return await RunAsync(entry, invocation, session, customAction, api, action, inner, ct);
            await using var conn = await factory.OpenAsync(ct);
            return await RunAsync(entry, invocation, new DataSession(conn, null), customAction, api, action, inner, ct);
        }
        finally
        {
            if (parent is not null)
            {
                edge.LeaveParent(chain, parent);
            }
        }
    }

    /// <summary>
    /// Runs the stages of one message. For a custom API (<paramref name="api"/> set), the request is validated against the definition
    /// (<see cref="CustomApiRequests.Validate"/>, a refused value named by the chain's edge, <see cref="IChainEdge.TypeName"/>: the
    /// type the caller sent, S.2i3b2a Decision 5), stage 30 runs its plug-in type (<see cref="RunMainOperationAsync"/>), and the outputs
    /// are brought to the declared response properties after stage 30 and again after the synchronous PostOperation steps.
    /// </summary>
    /// <remarks>
    /// For a XAML action (<paramref name="action"/> set, plan 2.14, W14) the request is validated against its arguments with the same
    /// rules (400 <c>0x80040203</c>), and stage 30 runs its process (<see cref="IWorkflowPipelineHook.RunActionAsync"/>),
    /// whose output arguments are the response. <c>ExecuteWorkflow</c>'s stage 30 is <see cref="IWorkflowPipelineHook.ExecuteWorkflowAsync"/> (W21).
    /// </remarks>
    private async Task<(Response Answer, IChainMirror Chain)> RunAsync(IChainEntry entry, InvocationContext invocation,
        DataSession session, bool customAction, CustomApiDefinition? api, ActionDefinition? action, InnerRun? inner, CancellationToken ct)
    {
        // Plan 4.1c: a plug-in or workflow that changed a reserved shared variable makes no request with it changed (its own step fails
        // after it returns; a request it makes before that, outside a transaction at stage 10, would otherwise be written).
        if (invocation.Parent is { } parent)
            ReservedSharedVariables.DemandKept(parent, $"The plug-in or workflow that issued this '{entry.Name}' request");
        // S.2e3c2a (Decision 5): the request crosses into the model before the guard, which runs on the model request the core gets
        // (a record team mark it leaves there is found by the core; a cascade mark the core left on a request it issues is read there).
        // From here to the boundary, only the guard (written out below), the views of the steps and hooks (each read back) and the
        // process-write check (read back after it) change the SDK request.
        var chain = invocation.Mirror!;
        // S.2e3c3b2a (Decision 3): a request that crossed already (the model entry) is the model request, not read in again; S.2e3b
        // (Decision 6): the audit action marked on the SDK request is marked on the model request. Both on the edge (S.2i3b2b2,
        // Decision 3).
        var model = edge.CrossIn(chain, entry);
        // S.2e3c2b (Decision 7): so is the inner kind. The create-only mark of an Upsert is on the model request only (S.2e3c3b2a,
        // Decision 5): the organization service marks the request it crosses and hands to the model entry (the entry's crossed request).
        if (inner is not null) InnerExecution.Mark(model, inner.Kind);
        // Decision 6: the mail secrets an Upsert's stage 20 took out of its model Target belong to its inner Create or Update.
        if (inner?.SecretsFrom is { } secretsFrom && model.Parameters.TryGetValue(Target, out var innerTarget) && innerTarget is Record carried)
        {
            PendingMailSecrets.Carry(secretsFrom, carried);
            PendingEnvironmentVariableSecrets.Carry(secretsFrom, carried); // X.18: likewise a secret environment variable value
        }
        // S.2e3a: the model request carries its chain mirror, so the core converts with it (twins and typed responses keep their
        // identity); its parameters are the SDK request's collection, or the bag already paired with it (S.2i3b2b2, Decision 3).
        edge.Bind(chain, entry, model);

        // What this call writes on the model request is written out into the SDK request the steps and the caller see.
        if (!customAction) await AuthorizeCrossedAsync(guard, model, chain, invocation.Caller, session, ct);
        // The rules read the model request; a refused value is named by the chain's edge, the type the caller sent (S.2i3b2a,
        // Decision 5).
        Func<object, string> typeName = value => edge.TypeName(chain, value);
        if (api is not null)
        {
            CustomApiRequests.Validate(api, model, typeName);
            if (api.ExecutePrivilegeName is { } privilege)
                await guard.DemandPrivilegeAsync(invocation.Caller, privilege, api.BoundEntity ?? NoEntity, ct);
        }
        if (action is not null)
            CustomApiRequests.ValidateRequest(action.BoundEntity, action.Inputs, model,
                problem => XrmdFaultException.InvalidArgument($"Request to action '{action.Message}' is invalid: {problem}"), typeName);

        var message = entry.Name;
        // The primary entity is read on the model request (S.2i3b1, Decision 4).
        var (entityName, entityId) = api is not null ? MessagePrimaryEntity.OfCustomApi(api, model)
            : action is not null ? MessagePrimaryEntity.OfAction(action, model)
            : MessagePrimaryEntity.Of(model);
        var context = await NewContextAsync(model, invocation, session, entityName, entityId, ct);
        // #76, ruling B10: Upsert is not an event on a standard table; its stage 30 runs an inner Create or Update.
        // The model table, not its SDK view (S.2i1, Decision 4).
        var messageTable = !customAction && entityName is not null ? metadata.GetTable(session, entityName) : null;
        var upsertTable = messageTable is not null && string.Equals(message, StandardUpsert.MessageName, StringComparison.OrdinalIgnoreCase)
            ? metadata.GetTable(session, entityName!)
            : null;
        if (!StandardUpsert.Applies(message, upsertTable)) upsertTable = null;
        // #76, rulings B1 and B4: a bulk message on a standard table; its stage 30 runs each target as an inner execution.
        var bulkTable = messageTable is not null && BulkStage.Handles(message) ? metadata.GetTable(session, entityName!) : null;
        if (!BulkStage.Applies(message, bulkTable)) bulkTable = null;
        if (bulkTable is null && BulkStage.Handles(message))
            throw new InvalidOperationException($"{message} on '{entityName}' is not a standard-table bulk request: the organization service routes it.");

        var run = new Run
        {
            Request = model,
            Invocation = invocation,
            Session = session,
            Mirror = chain,
            Context = context,
            Message = message,
            EntityName = entityName,
            EntityId = entityId,
            CustomAction = customAction,
            Api = api,
            Action = action,
            UpsertTable = upsertTable,
            BulkTable = bulkTable,
            // #76, ruling B5: a Create/Update on a standard table also runs the steps of its bulk message (MergedSteps).
            StandardTable = messageTable is not null && !ElasticTables.IsElastic(messageTable),
            BulkInner = InnerExecution.KindOf(model) == InnerKind.Bulk,
            MapsOutput = ReadMessages.Contains(message),
            CoreOnModel = !customAction && upsertTable is null && bulkTable is null
                          && !string.Equals(message, ExecuteWorkflowMessage, StringComparison.OrdinalIgnoreCase) && core.IsCoreMessage(message),
            MergeOnModel = upsertTable is not null || bulkTable is not null,
        };
        await RunStagesAsync(run, ct);
        // The SDK caller gets the SDK twin of FinishResponse's answer (S.2i3b2b1, Decision 4), read at the SDK entry (S.2i3b2b2,
        // Decision 5).
        return (FinishResponse(run), chain);
    }
}
