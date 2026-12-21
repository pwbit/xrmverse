using System.Runtime.CompilerServices;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Audit;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Pipeline.Async;
using Xrmd.Pipeline.Bulk;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.EnvironmentVariables;
using Xrmd.Pipeline.Mail;
using Xrmd.Pipeline.Merge;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Pipeline.Webhooks;
using Xrmd.Pipeline.Workflows;
using Xrmd.Security;
using TableDefinition = Xrmd.Model.Metadata.TableDefinition;

namespace Xrmd.Pipeline;

/// <summary>
/// The SDK side of the <see cref="PipelineExecutor"/> (S.2e2c, Decision 4): the public entry on an <see cref="OrganizationRequest"/>,
/// which crosses the request into the model through the chain's <see cref="SdkMirror"/> and back; the checks that work on SDK values
/// (the custom API and action validation, the primary entity); the boundary of stages 20 and 30, where the internal checks run on the
/// model request (S.2e3c2b) and, for a message the core does not answer on the model and that is no merge run (<see cref="Run.MergeOnModel"/>:
/// a standard-table Upsert or bulk message, S.2e3c3a), the core and the hooks work on the SDK request (<see cref="HoldAtCoreAsync"/>
/// writes the model into it once, <see cref="ReleaseCore"/> reads it back once); the inner executions; the post images; the response.
/// What reads neither the SDK request nor the SDK response (the internal checks of stage 20, the image reads, the real-time workflow
/// triggers, the webhook's model branch) is in the model files of the class, and reaches the chain's twins through
/// <see cref="IChainEdge"/>, whose one implementation, <see cref="SdkChainEdge"/>, is at the end of this file (S.2i3b2a, Decision 6).
/// </summary>
public sealed partial class PipelineExecutor
{
    /// <summary>One execution of a message: its SDK request and model twin, who runs it, what it runs on, and its model context.</summary>
    private sealed class Run
    {
        public required OrganizationRequest Sdk { get; init; }
        public required Request Request { get; init; }
        public required InvocationContext Invocation { get; init; }
        public required DataSession Session { get; init; }
        public required IChainMirror Mirror { get; init; }

        /// <summary>The chain's <see cref="SdkMirror"/>, for the SDK half (S.2i3b2a, Decision 6); S.2i3b2b removes it.</summary>
        public SdkMirror Twins => (SdkMirror)Mirror;

        public required StepContext Context { get; init; }
        public required string Message { get; init; }
        public required string? EntityName { get; init; }
        public required Guid EntityId { get; set; }
        public required bool CustomAction { get; init; }
        public CustomApiDefinition? Api { get; init; }
        public ActionDefinition? Action { get; init; }

        /// <summary>The table of an Upsert on a standard table (#76, ruling B10): no event, its stage 30 runs an inner Create or Update.</summary>
        public TableDefinition? UpsertTable { get; init; }

        /// <summary>The table of a bulk message on a standard table (#76, rulings B1 and B4).</summary>
        public TableDefinition? BulkTable { get; init; }

        public bool StandardTable { get; init; }
        public bool BulkInner { get; init; }
        public bool MapsOutput { get; init; }
        public bool IsEvent => UpsertTable is null;

        /// <summary>True when something reads the response after stage 30 (Decision 3).</summary>
        public bool Observed { get; set; }

        public OrganizationResponse? Response { get; set; }

        /// <summary>The model twin of <see cref="Response"/>; null on the fast path (the response is never converted).</summary>
        public Response? ModelResponse { get; set; }

        /// <summary>
        /// S.2e3b (Decision 8), S.2e3c2b (Decision 8): true when stage 30 is the core's dispatch of a message it answers on the model
        /// request (<see cref="IPipelineCore.IsCoreMessage"/>: every core message since S.2f4, when the file messages left the bridge):
        /// no window is held at the core for it. Not for a custom action or API, an Upsert or bulk message on a standard table, or
        /// <c>ExecuteWorkflow</c>, whose stage 30 is not the core's dispatch (pre-flight ruling P3); of these, the custom actions and
        /// APIs still hold the window (until S.2i); the XAML actions and <c>ExecuteWorkflow</c> do not (<see cref="HooksOnModel"/>).
        /// </summary>
        public required bool CoreOnModel { get; init; }

        /// <summary>
        /// (S.2h1d, Decision 6): true when stage 30 is a hook of the workflows on the model request (a XAML action or
        /// <c>ExecuteWorkflow</c>): no window is held at the core for it, as for <see cref="CoreOnModel"/>.
        /// </summary>
        public bool HooksOnModel => Action is not null || string.Equals(Message, ExecuteWorkflowMessage, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// S.2e3c3a (Decision 7): true when stage 30 merges inner executions on the model request (a standard-table Upsert or bulk
        /// message): no window is held at the core for it, but its bag is still registered in <see cref="SdkChainEdge.AtCore"/> and
        /// the SDK request is still read back once after stage 30 (<see cref="ReleaseCore"/>).
        /// </summary>
        public required bool MergeOnModel { get; init; }

        /// <summary>The model response the core answered with (<see cref="CoreOperationAsync"/>); null for any other stage 30.</summary>
        public Response? CoreResponse { get; set; }

        /// <summary>
        /// True from <see cref="HoldAtCoreAsync"/> to <see cref="ReleaseCore"/> for an execution whose SDK request the core holds, or that
        /// is registered for a merge run (<see cref="Run.MergeOnModel"/>, S.2e3c3a: no window is held, but <see cref="ReleaseCore"/> still
        /// reads the SDK request back once).
        /// </summary>
        public bool HeldAtCore { get; set; }

        /// <summary>
        /// True when this execution registered its bag in <see cref="SdkChainEdge.AtCore"/> (not one sharing its caller's held bag).
        /// </summary>
        public bool OwnsAtCore { get; set; }

        public Guid? ApiMessage { get; set; }
        public Guid? WebhookSecret { get; set; }
    }

    /// <summary>
    /// Runs <paramref name="request"/> through the pipeline and returns the response, whose results are the final
    /// <c>OutputParameters</c> (a post-operation plug-in may change them; Retrieve/RetrieveMultiple results appear to plug-ins
    /// as <c>BusinessEntity</c>/<c>BusinessEntityCollection</c> and are mapped back to <c>Entity</c>/<c>EntityCollection</c>). The first level (no
    /// <see cref="InvocationContext.Session"/>) opens a connection; a nested call reuses the session and its transaction.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>SetState</c> becomes an <see cref="UpdateRequest"/> of <c>statecode</c>/<c>statuscode</c> run as the message
    /// <c>Update</c> (its steps fire), answered with a <see cref="SetStateResponse"/>. A message the core does not implement
    /// runs as a custom action when it is a custom <c>sdkmessage</c> row: its steps fire around a no-op stage 30 and the
    /// response is an <see cref="OrganizationResponse"/> named after the message whose results are the
    /// <c>OutputParameters</c>. A custom API is looked up first: its request must match its definition (400 <c>0x80040203</c>),
    /// the caller must hold its <c>executeprivilegename</c> (403 <c>0x80040220</c>), its plug-in type runs at stage 30, and its
    /// response holds exactly its declared properties (unset ones at their type's default; an undeclared key is dropped and
    /// logged; a value of the wrong type is 500 <c>0x80040224</c>).
    /// </para>
    /// <para>
    /// The request crosses into the model through the chain's <see cref="InvocationContext.Mirror"/> (created here at the first SDK
    /// entry): its <c>Parameters</c> are the <c>InputParameters</c> every step's view lends, and the request object itself is what the
    /// core runs. A call made by a running plug-in or workflow first reads its view back into the model, and writes the model into it
    /// again when it ends. The response is the core's own object; when nothing reads it after stage 30 it is returned unconverted.
    /// </para>
    /// </remarks>
    /// <exception cref="XrmdFaultException">The plug-in's fault (400 abort, 500 unexpected), the core operation's fault, the
    /// <see cref="SecurityGuard"/>'s 403/404, 400 <c>0x80044182</c> when <see cref="InvocationContext.Depth"/> exceeds
    /// <see cref="MaxDepth"/>, or 400 <c>0x80040203</c> for a bulk message issued from a plug-in (#76, ruling B12).</exception>
    /// <exception cref="NotSupportedException">The message is neither a core message nor a custom <c>sdkmessage</c>, or it is an
    /// activity or note message xrmverse refuses (plan 2.11, A18), whatever <c>sdkmessage</c> rows the organization holds.</exception>
    /// <exception cref="InvalidOperationException"><see cref="InvocationContext.Parent"/> is set without
    /// <see cref="InvocationContext.Mirror"/> (a server bug), server values on a message other than Create, or a migration scope is
    /// active.</exception>
    public Task<OrganizationResponse> ExecuteAsync(OrganizationRequest request, InvocationContext invocation, CancellationToken ct) =>
        ExecuteAsync(request, invocation, null, null, ct);

    /// <summary>
    /// The model entry of the pipeline (S.2e3c3b2a, Decision 3): runs the model request <paramref name="request"/> the organization
    /// service built, through the same stages as <see cref="ExecuteAsync(OrganizationRequest, InvocationContext, CancellationToken)"/>,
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
    /// (<see cref="ExecuteAsync(OrganizationRequest, InvocationContext, CancellationToken)"/>).</exception>
    /// <exception cref="NotSupportedException">The message is neither a core message nor a custom <c>sdkmessage</c>, or a refused
    /// activity or note message, as for the SDK entry.</exception>
    /// <exception cref="InvalidOperationException"><see cref="InvocationContext.Parent"/> is set without
    /// <see cref="InvocationContext.Mirror"/> (the SDK entry's text), <see cref="InvocationContext.Mirror"/> is
    /// given and the request is already registered with a different mirror (<see cref="SdkMirror.Register"/>), the invocation's
    /// <see cref="InvocationContext.Chain"/> is given and the request is already registered with a mirror other than the chain's, or any of the conditions of the SDK entry.</exception>
    public async Task<Response> ExecuteModelAsync(Request request, InvocationContext invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(invocation);
        // (S.2h1d, Decision 4): a nested call crosses with its chain's mirror, refused without it as at the SDK entry (before the
        // request is registered with any mirror).
        if (invocation.Parent is not null && invocation.Mirror is null) throw new InvalidOperationException(ParentWithoutMirror);
        var (mirror, sdk) = CrossOut(request, invocation);
        invocation = invocation with { Mirror = mirror };
        var response = await ExecuteAsync(sdk, invocation, null, request, ct);
        var answer = mirror.TryGetModel(response, out var model) && model is Response paired ? paired : mirror.Shell(response);
        // (S.2h1d, Decision 4): the caller of a nested call reads every answer it gets, and an unread shell reads as empty.
        if (invocation.Parent is not null && mirror.IsUnread(answer)) mirror.In(response);
        return answer;
    }

    /// <summary>The refusal of a call with a parent context but without the mirror of its execution chain (both entries).</summary>
    private const string ParentWithoutMirror =
        "A call with a parent context needs the mirror of its execution chain (InvocationContext.Mirror).";

    /// <summary>
    /// The mirror and the SDK twin of the model request <paramref name="request"/> at the model entry: the mirror is
    /// <see cref="InvocationContext.Mirror"/>, else the mirror of <see cref="InvocationContext.Chain"/> (created once per chain), else the
    /// one <paramref name="request"/> is registered with, else a new one; the request is registered with it, and its twin is the one the
    /// mirror holds, else a typed request of its name (<see cref="CoreResponses.TypedRequest"/>) written out once.
    /// </summary>
    /// <exception cref="InvalidOperationException">The request is already registered with a different mirror.</exception>
    internal static (SdkMirror Mirror, OrganizationRequest Sdk) CrossOut(Request request, InvocationContext invocation)
    {
        var mirror = (SdkMirror?)invocation.Mirror ?? invocation.Chain?.Mirror ?? SdkMirror.For(request) ?? new SdkMirror();
        SdkMirror.Register(request, mirror);
        if (!mirror.TryGetSdk(request, out var twin) || twin is not OrganizationRequest sdk)
        {
            mirror.Pair(request, CoreResponses.TypedRequest(request.Name));
            sdk = mirror.Out(request)!;
        }
        return (mirror, sdk);
    }

    /// <summary>
    /// What makes a run an inner execution (#76, ruling B4; S.2e3c2b, Decision 7): its <see cref="InnerKind"/>, marked on the model request
    /// right after the crossing (<see cref="InnerExecution.Mark"/>), and the model Target whose pending mail secrets the inner Target gets
    /// (an Upsert's; null for any other run).
    /// </summary>
    private sealed record InnerRun(InnerKind Kind, Record? SecretsFrom);

    /// <summary>
    /// <see cref="ExecuteAsync(OrganizationRequest, InvocationContext, CancellationToken)"/>, as the inner execution <paramref name="inner"/>
    /// (<see cref="RunInnerAsync"/>) or as an ordinary one (null).
    /// </summary>
    private async Task<OrganizationResponse> ExecuteAsync(OrganizationRequest request, InvocationContext invocation, InnerRun? inner,
        Request? crossed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(invocation);
        // Plan 4.1c: server values are written by a Create only (a server bug otherwise, never a caller's fault).
        if (invocation.ServerSetValues is not null && !string.Equals(request.RequestName, "Create", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Server values are written on a Create only, not on '{request.RequestName}'.");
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
        if (invocation.Parent is not null && BulkTargets.MessageOf(request.RequestName) is { } bulkMessage)
            throw XrmdFaultException.InvalidArgument(BulkStage.FromPluginMessage(bulkMessage));

        if (string.Equals(request.RequestName, "SetState", StringComparison.OrdinalIgnoreCase))
        {
            await ExecuteAsync(SetStateAsUpdate(request), invocation, ct);
            return new SetStateResponse { ResponseName = "SetState" };
        }

        // Plan 2.11 (A18): the activity and note messages xrmverse refuses, with their reason, before any custom message.
        if (ActivitySchema.IsRefusedMessage(request.RequestName))
            throw new NotSupportedException(ActivitySchema.RefusedMessageText(request.RequestName));

        // A bulk message on a standard table (#76) has no core operation but is no custom action: BulkStage runs its stage 30.
        var customAction = !core.IsCoreMessage(request.RequestName) && !BulkStage.Handles(request.RequestName);
        // A custom API first (plan 15): its message is also an sdkmessage row, but it runs with its definition.
        var api = customAction ? await customApis.FindAsync(request.RequestName, ct) : null;
        // Then a XAML action (plan 2.14, W14): its message is an sdkmessage row too, but its process runs at stage 30.
        var action = customAction && api is null ? await _workflows.FindActionAsync(request.RequestName, ct) : null;
        if (customAction && api is null && action is null && !await registry.IsCustomMessageAsync(request.RequestName, ct))
            throw new NotSupportedException($"Request '{request.RequestName}' is not supported yet.");

        var mirror = (SdkMirror?)invocation.Mirror;
        if (mirror is null)
        {
            mirror = new SdkMirror();
            invocation = invocation with { Mirror = mirror };
        }
        // The calling plug-in's (or workflow's) view holds what it did since it was lent: the model takes it before anything runs.
        var parent = invocation.Parent is { } p && PluginContextAdapter.IsRunning(p, mirror) ? p : null;
        if (parent is not null) PluginContextAdapter.Sync(parent, mirror);
        try
        {
            if (invocation.Session is { } session) return await RunAsync(request, invocation, session, customAction, api, action, inner, crossed, ct);
            await using var conn = await factory.OpenAsync(ct);
            return await RunAsync(request, invocation, new DataSession(conn, null), customAction, api, action, inner, crossed, ct);
        }
        finally
        {
            if (parent is not null)
            {
                PluginContextAdapter.Refresh(parent, mirror, SdkChainEdge.HeldLevels(mirror));
            }
        }
    }

    /// <summary>
    /// The <see cref="UpdateRequest"/> of <c>EntityMoniker</c> setting <c>statecode = State</c> and <c>statuscode = Status</c>
    /// (no statuscode when <c>Status</c> is -1: the state's default status).
    /// </summary>
    /// <exception cref="XrmdFaultException">400 when a parameter is missing.</exception>
    private static UpdateRequest SetStateAsUpdate(OrganizationRequest request)
    {
        T Parameter<T>(string name) where T : class =>
            request.Parameters.TryGetValue(name, out var value) && value is T typed
                ? typed
                : throw XrmdFaultException.InvalidArgument(
                    $"Required parameter '{name}' of request '{request.RequestName}' is missing or not a {typeof(T).Name}.");

        var moniker = Parameter<EntityReference>("EntityMoniker");
        var target = new Entity(moniker.LogicalName, moniker.Id) { ["statecode"] = Parameter<OptionSetValue>("State") };
        var status = Parameter<OptionSetValue>("Status");
        // Status -1 means "the state's default status": leaving statuscode out lets the Update apply that default.
        if (status.Value != -1) target["statuscode"] = status;
        var update = new UpdateRequest { RequestId = request.RequestId, Target = target };
        // Audited as Set State, not Update; the mark lives beside the request, so plug-ins see the same InputParameters (ruling A6).
        AuditActionHintSdk.Mark(update, AuditActions.SetState);
        return update;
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
    private async Task<OrganizationResponse> RunAsync(OrganizationRequest request, InvocationContext invocation,
        DataSession session, bool customAction, CustomApiDefinition? api, ActionDefinition? action, InnerRun? inner, Request? crossed,
        CancellationToken ct)
    {
        // Plan 4.1c: a plug-in or workflow that changed a reserved shared variable makes no request with it changed (its own step fails
        // after it returns; a request it makes before that, outside a transaction at stage 10, would otherwise be written).
        if (invocation.Parent is { } parent)
            ReservedSharedVariables.DemandKept(parent, $"The plug-in or workflow that issued this '{request.RequestName}' request");
        // S.2e3c2a (Decision 5): the request crosses into the model before the guard, which runs on the model request the core gets
        // (a record team mark it leaves there is found by the core; a cascade mark the core left on a request it issues is read there).
        // From here to the boundary, only the guard (written out below), the views of the steps and hooks (each read back) and the
        // process-write check (read back after it) change the SDK request.
        var mirror = (SdkMirror)invocation.Mirror!;
        // S.2e3c3b2a (Decision 3): a request that crossed already (the model entry) is the model request, not read in again.
        var model = crossed ?? mirror.In(request)!;
        // S.2e3b (Decision 6): the audit action is a mark on the SDK request; the core on the model reads it on the model request.
        if (AuditActionHintSdk.Of(request) is { } auditAction) AuditActionHint.Mark(model, auditAction);
        // S.2e3c2b (Decision 7): so is the inner kind. The create-only mark of an Upsert is on the model request only (S.2e3c3b2a,
        // Decision 5): the organization service marks the request it crosses and hands to the model entry (`crossed`).
        if (inner is not null) InnerExecution.Mark(model, inner.Kind);
        // Decision 6: the mail secrets an Upsert's stage 20 took out of its model Target belong to its inner Create or Update.
        if (inner?.SecretsFrom is { } secretsFrom && model.Parameters.TryGetValue(Target, out var innerTarget) && innerTarget is Record carried)
        {
            PendingMailSecrets.Carry(secretsFrom, carried);
            PendingEnvironmentVariableSecrets.Carry(secretsFrom, carried); // X.18: likewise a secret environment variable value
        }
        // S.2e3a: the model request carries its chain mirror, so the core converts with it (twins and typed responses keep their identity).
        SdkMirror.Register(model, mirror);
        // The request's own collection is the SDK side of its parameters: every view's InputParameters is that collection. A request
        // built on a collection that already has a twin (a plug-in executing a request on its own InputParameters) shares that bag, as
        // the SDK pipeline shares the collection: pairing it again would take the collection from the caller's level.
        if (mirror.TryGetModel(request.Parameters, out var twin) && twin is ParameterBag shared)
        {
            if (!ReferenceEquals(model.Parameters, shared))
            {
                model.Parameters = shared;
                mirror.In(request.Parameters);
            }
        }
        else if (!mirror.TryGetSdk(model.Parameters, out _)) mirror.Pair(model.Parameters, request.Parameters);

        // What this call writes on the model request is written out into the SDK request the steps and the caller see.
        if (!customAction) await AuthorizeCrossedAsync(guard, model, mirror, invocation.Caller, session, ct);
        // The rules read the model request; a refused value is named by the chain's edge, the type the caller sent (S.2i3b2a,
        // Decision 5).
        Func<object, string> typeName = value => edge.TypeName(mirror, value);
        if (api is not null)
        {
            CustomApiRequests.Validate(api, model, typeName);
            if (api.ExecutePrivilegeName is { } privilege)
                await guard.DemandPrivilegeAsync(invocation.Caller, privilege, api.BoundEntity ?? NoEntity, ct);
        }
        if (action is not null)
            CustomApiRequests.ValidateRequest(action.BoundEntity, action.Inputs, model,
                problem => XrmdFaultException.InvalidArgument($"Request to action '{action.Message}' is invalid: {problem}"), typeName);

        var message = request.RequestName;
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
            Sdk = request,
            Request = model,
            Invocation = invocation,
            Session = session,
            Mirror = (SdkMirror)invocation.Mirror!,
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
        return FinishResponse(run);
    }

    // ---- the stage-20/30 boundary -----------------------------------------------------------------------------------------------

    /// <summary>
    /// Test seam: called by <see cref="RunInnerAsync"/> with each SDK request it assembled for an inner execution (S.2e3c3a, Decision 6),
    /// before that execution runs.
    /// </summary>
    internal static readonly AsyncLocal<Action<OrganizationRequest>?> InnerRequest = new();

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
    /// written out and <see cref="CoreHandOff.Held"/> is not called. Its bag is still registered in <see cref="SdkChainEdge.AtCore"/>,
    /// so a lend or a serialization of this level during stage 30 reads the SDK request first, and <see cref="ReleaseCore"/> still
    /// reads it back once: an inner step that changes in place an SDK instance the caller shares changes the caller's objects as today.
    /// </remarks>
    private async Task HoldAtCoreAsync(Run run, CancellationToken ct)
    {
        if (!run.CustomAction) await StageChecksAsync(run, ct);
        if (run.CoreOnModel || run.HooksOnModel) return;
        if (!run.MergeOnModel) run.Twins.Out(run.Request);
        // A nested request on the caller's own collection shares the caller's bag: only the execution that registered it removes it.
        run.HeldAtCore = true;
        run.OwnsAtCore = !SdkChainEdge.AtCore.TryGetValue(run.Request.Parameters, out _);
        if (run.OwnsAtCore) SdkChainEdge.AtCore.Add(run.Request.Parameters, run.Sdk.Parameters);
        if (!run.MergeOnModel) CoreHandOff.Held.Value?.Invoke(run.Request);
    }

    /// <summary>
    /// The end of the boundary, after stage 30 and its follow-ups (also when they failed): the model reads the SDK request back once.
    /// </summary>
    private void ReleaseCore(Run run)
    {
        if (!run.HeldAtCore) return;
        run.HeldAtCore = false;
        if (run.OwnsAtCore) SdkChainEdge.AtCore.Remove(run.Request.Parameters);
        run.Twins.In(run.Sdk);
    }

    /// <summary>
    /// Stage 30: the custom API's plug-in type, the XAML action, <c>ExecuteWorkflow</c>, the bulk inner executions or the Upsert's inner
    /// execution (on the model request, S.2e3c3a: <see cref="BulkAsync"/>, <see cref="StandardUpsertAsync"/>) or the core operation;
    /// then the follow-ups of the same transaction.
    /// </summary>
    private async Task MainOperationAsync(Run run, ExecutionState execution, CancellationToken ct)
    {
        var request = run.Sdk;
        var invocation = run.Invocation;
        var session = run.Session;
        var context = run.Context;
        var message = run.Message;
        if (run.Api is { } api) await RunMainOperationAsync(api, run, execution, ct);
        // (S.2h1d, Decisions 5 and 6): the XAML action and ExecuteWorkflow run their hooks on a copy of the model context and on the model
        // request, current at stage 30 (no window is held for them).
        if (run.Action is { } action)
            await _workflows.RunActionAsync(this, action, context.Clone(context.Stage), WithoutServerValues(invocation), session, ct);
        run.Response = run.CustomAction
            ? new OrganizationResponse { ResponseName = message } // a custom action has no core operation
            : string.Equals(message, ExecuteWorkflowMessage, StringComparison.OrdinalIgnoreCase)
            ? new ExecuteWorkflowResponse
            {
                ResponseName = ExecuteWorkflowMessage,
                Results =
                {
                    ["Id"] = await _workflows.ExecuteWorkflowAsync(this, run.Request, context.Clone(context.Stage), WithoutServerValues(invocation),
                        session, ct),
                },
            }
            : run.BulkTable is { } bulkTable
            ? await BulkAsync(run, bulkTable, ct)
            : run.UpsertTable is { } upsertTable
            ? await StandardUpsertAsync(run, upsertTable, ct)
            : await CoreOperationAsync(run, ct);
        // Plan 2.14 (final review I2): the activation of an assigned definition follows its owner, in the same transaction;
        // so does it after an Update of ownerid, which plan 2.21 (A16) accepts on an Activated definition.
        if (!run.CustomAction && run.EntityName == WorkflowSchema.Table && run.EntityId != Guid.Empty
            && (string.Equals(message, "Assign", StringComparison.OrdinalIgnoreCase)
                || (string.Equals(message, "Update", StringComparison.OrdinalIgnoreCase)
                    && request.Parameters.TryGetValue(Target, out var written) && written is Entity ownerWrite && ownerWrite.Contains("ownerid"))))
            await _workflows.OnAssignedAsync(session, run.EntityId, ct);
        if (run.ApiMessage is { } deletedApiMessage) await customApiAuthoring.AfterDeleteAsync(deletedApiMessage, session, ct);
        if (run.WebhookSecret is { } endpoint) await webhookSecrets.MarkSetAsync(endpoint, session, ct);
    }

    /// <summary>
    /// The core operation on the model (S.2e3a): the core gets the model request (no window is held for it since S.2f4, when the last
    /// bridged messages moved to the model). S.2e3c3b1 (Decision 6): the call goes through the SDK boundary
    /// (<see cref="CoreSdkBoundary.CoreAsync"/>) with the chain's mirror, which pairs the core's model answer with today's typed
    /// response. The response is that typed SDK twin, which <see cref="ResponseToContext"/> reads in only when it is observed.
    /// </summary>
    private async Task<OrganizationResponse> CoreOperationAsync(Run run, CancellationToken ct)
    {
        var invocation = run.Invocation;
        var paired = await CoreSdkBoundary.CoreAsync(core, run.Request, run.Twins,
            new CoreCall(invocation.Caller, run.Session, (nested, c) => CoreNestedAsync(nested, run, c), invocation.ServerSetValues), ct);
        run.CoreResponse = paired;
        return run.Twins.TryGetSdk(paired, out var twin) && twin is OrganizationResponse response
            ? response
            : run.Twins.Out(paired)!; // a core that answers with a model response of its own
    }

    /// <summary>
    /// A request the core issues (the record Update of CommitFileBlocksUpload, a delete cascade) runs as a plug-in-issued request would:
    /// one level deeper, with (a copy of) this message's context as its ParentContext. Plan 4.1c: it keeps the server shared variables
    /// (the queueitem Create of a delivery's AddToQueue carries the delivery's), not the server values. The boundary's nested delegate
    /// has just paired the request (S.2f4: the file messages' Update too, built on the model), so its SDK twin is the typed request of
    /// its name. The guard reads the core's marks, such as
    /// <see cref="CascadeHint"/>, on <paramref name="nested"/> itself, the model twin of that request (S.2e3c2a, Decision 5). The answer
    /// goes back as the model twin of the nested execution's response (an unread shell when nothing converted it), so the core gets
    /// that SDK response unchanged and filled.
    /// </summary>
    private async Task<Response> CoreNestedAsync(Request nested, Run run, CancellationToken ct)
    {
        var mirror = run.Twins;
        var request = mirror.TryGetSdk(nested, out var twin) && twin is OrganizationRequest held ? held : mirror.Out(nested)!;
        var response = await ExecuteAsync(request,
            run.Invocation with
            {
                // A copy of this context (same stage and values, shared bags) per call, as for the inner executions: the view
                // of a copy lent once is never lent again with values of a later stage.
                Session = run.Session, Parent = run.Context.Clone(run.Context.Stage), Depth = run.Invocation.Depth + 1,
                IsCoreCascade = CascadeHint.IsMarked(nested),
                ServerSetValues = null,
            }, ct);
        // The nested execution answered with its core's typed response (paired with an unread shell in this chain's mirror when nothing
        // observed it) or with the response it wrote out of its model (FinishResponse), so the pair is current either way.
        return mirror.TryGetModel(response, out var model) && model is Response paired ? paired : mirror.Shell(response);
    }

    /// <summary>
    /// Stage 30 of an Upsert on a standard table (S.2e3c3a, Decisions 5 and 8), on the model request: its model Target (400 when it is
    /// missing or not a record, with today's text), the create-only guard (<see cref="CreateOnlyGuardedAsync"/>), then
    /// <see cref="StandardUpsert.ExecuteAsync"/>, whose inner Create or Update carries the Upsert's other parameters and runs as an inner
    /// execution (<see cref="RunInnerAsync"/>); its answer is read in only when it is an unread shell, before the id of a Create is read.
    /// The response is today's typed <see cref="UpsertResponse"/>, built here and never converted unless something observes it.
    /// </summary>
    private async Task<OrganizationResponse> StandardUpsertAsync(Run run, TableDefinition table, CancellationToken ct)
    {
        var target = run.Request.Parameters.TryGetValue(Target, out var t) && t is Record upsertTarget
            ? upsertTarget
            : throw XrmdFaultException.InvalidArgument(
                $"Required parameter '{Target}' of request '{run.Message}' is missing or not a {SdkTypeNames.Of(typeof(Record))}.");
        await CreateOnlyGuardedAsync(run, ct);
        var (created, id) = await StandardUpsert.ExecuteAsync(target, table, core, run.Session, async inner =>
        {
            var answer = await RunInnerAsync(StandardUpsert.CarryParameters(run.Request, inner), InnerKind.Upsert, run, ct);
            if (run.Twins.IsUnread(answer) && run.Twins.TryGetSdk(answer, out var sdk)) run.Twins.In((OrganizationResponse)sdk!);
            return answer;
        }, StandardUpsert.IsCreateOnly(run.Request), ct);
        return new UpsertResponse
        {
            ResponseName = StandardUpsert.MessageName,
            Results = { ["RecordCreated"] = created, ["Target"] = new EntityReference(table.LogicalName, id) },
        };
    }

    /// <summary>
    /// Stage 30 of a bulk message on a standard table (S.2e3c3a, Decisions 3 and 5), on the model request: <see cref="BulkStage.ExecuteAsync"/>
    /// runs each target as an inner execution (<see cref="RunInnerAsync"/>), in order. The response is today's typed bulk response
    /// (<see cref="BulkTargetsSdk.Response"/>), built from the SDK twins of the inner responses (an <c>UpsertMultipleResponse</c> holds the
    /// inner runs' own <see cref="UpsertResponse"/> instances), and never converted unless something observes it.
    /// </summary>
    private async Task<OrganizationResponse> BulkAsync(Run run, TableDefinition table, CancellationToken ct)
    {
        var singles = await BulkStage.ExecuteAsync(run.Request, table, inner => RunInnerAsync(inner, InnerKind.Bulk, run, ct), ct);
        var mirror = run.Twins;
        // Each inner run answers with its own response (RunInnerAsync: the paired model response or a shell, which pairs), so the bulk
        // response holds the inner runs' own instances; a response without its SDK twin is a server bug, never a silent copy.
        return BulkTargetsSdk.Response(run.Message, [.. singles.Select(single => single is null ? null
            : mirror.TryGetSdk(single, out var twin) && twin is OrganizationResponse response ? response
            : throw new InvalidOperationException(
                "A bulk inner execution has no SDK response of its own: each inner run must answer with its own response (a server bug)."))]);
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
    /// S.2e3c3a (Decision 6): the SDK request is today's typed one (<see cref="InnerSdkRequest"/>), its <c>Parameters</c> filled by
    /// assignment, never by writing a record out: each model value takes its SDK twin in the chain mirror, and a value without one is
    /// written out (a primitive is its own twin). The one record without a twin is an Upsert's copy of its Target, which gets the SDK
    /// twin the SDK <c>Copy</c> built (<see cref="PairUpsertCopy"/>). Neither <paramref name="inner"/> nor its bag is paired with the
    /// SDK request (pre-flight ruling F13): the inner crossing makes fresh twins of them, as today, and reads the Target in once. The
    /// answer is the model twin of the inner response (an unread shell when nothing converted it).
    /// </remarks>
    private async Task<Response> RunInnerAsync(Request inner, InnerKind kind, Run run, CancellationToken ct)
    {
        var mirror = run.Twins;
        var outerTarget = kind == InnerKind.Upsert && run.Request.Parameters.TryGetValue(Target, out var t) ? t as Record : null;
        if (outerTarget is not null && inner.Parameters.TryGetValue(Target, out var it) && it is Record copy && !mirror.TryGetSdk(copy, out _))
            PairUpsertCopy(copy, outerTarget, mirror);
        var request = InnerSdkRequest(inner.Name);
        request.RequestId = inner.RequestId;
        foreach (var (name, value) in inner.Parameters) request.Parameters[name] = SdkTwin(value, mirror);
        InnerRequest.Value?.Invoke(request);
        var response = await ExecuteAsync(request,
            run.Invocation with { Session = run.Session, Parent = run.Context.Clone(MainOperation), ServerSetValues = null },
            new InnerRun(kind, outerTarget), null, ct);
        return mirror.TryGetModel(response, out var model) && model is Response paired ? paired : mirror.Shell(response);
    }

    /// <summary>
    /// The typed SDK request of an inner execution, as the SDK stages built it (the precedent is the core's nested CRUD requests):
    /// <see cref="CreateRequest"/>, <see cref="UpdateRequest"/> or <see cref="UpsertRequest"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">Any other message (a server bug).</exception>
    private static OrganizationRequest InnerSdkRequest(string? name) => name switch
    {
        "Create" => new CreateRequest(),
        "Update" => new UpdateRequest(),
        StandardUpsert.MessageName => new UpsertRequest(),
        _ => throw new InvalidOperationException($"'{name}' is not the message of an inner execution."),
    };

    /// <summary>The SDK value of the model value <paramref name="value"/>: its twin in <paramref name="mirror"/>, else written out.</summary>
    private static object? SdkTwin(object? value, SdkMirror mirror) =>
        value is null ? null : mirror.TryGetSdk(value, out var twin) ? twin : mirror.Out(value);

    /// <summary>
    /// Pairs an Upsert's <paramref name="copy"/> of its Target <paramref name="source"/> with the SDK twin the SDK <c>Copy</c> built
    /// (S.2e3c3a, Decision 6): a new <see cref="Entity"/> with the copy's logical name, id and row version whose attributes and key
    /// attributes are, key by key in the copy's order, the instances the SDK twin of <paramref name="source"/> holds. Nothing is
    /// converted: the inner crossing reads the copy in from it once.
    /// </summary>
    /// <exception cref="InvalidOperationException">The Target has no SDK twin, or its twin lacks a key of the copy (a server bug): the
    /// Target crossed in from the caller's SDK request (the only entry), and every writer that changes it before stage 30 writes the
    /// change out (<see cref="StageChecksAsync"/>, <see cref="CreateOnlyGuardedAsync"/>, the read-back of each lent view), so its twin
    /// holds every key the copy takes from it.</exception>
    private static void PairUpsertCopy(Record copy, Record source, SdkMirror mirror)
    {
        var held = mirror.TryGetSdk(source, out var twin) && twin is Entity sourceTwin ? sourceTwin
            : throw new InvalidOperationException("The Upsert Target has no SDK twin: it must cross in from the caller's request (a server bug).");
        var entity = new Entity(copy.LogicalName, copy.Id) { RowVersion = copy.RowVersion };
        foreach (var name in copy.Attributes.Keys) entity[name] = HeldValue(held.Attributes, name);
        foreach (var name in copy.KeyAttributes.Keys) entity.KeyAttributes[name] = HeldValue(held.KeyAttributes, name);
        mirror.Pair(copy, entity);
    }

    /// <summary>The instance <paramref name="held"/> holds for <paramref name="name"/>, the Upsert Target's twin being current.</summary>
    /// <exception cref="InvalidOperationException">The twin lacks the key (a server bug, <see cref="PairUpsertCopy"/>).</exception>
    private static object? HeldValue(DataCollection<string, object> held, string name) =>
        held.TryGetValue(name, out var sdk) ? sdk
        : throw new InvalidOperationException(
            $"The SDK twin of the Upsert Target lacks '{name}': every change of the Target before stage 30 must be written out (a server bug).");

    // ---- the response ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// After stage 30: the response's results become the <c>OutputParameters</c> (Retrieve/RetrieveMultiple keys mapped), unless
    /// nobody reads them (Decision 3: no step at 40, no workflow, no custom API, and nothing in <c>OutputParameters</c> yet), then the
    /// response stays unconverted. A custom API's outputs are brought to its declaration; the id of a Create or Upsert becomes the
    /// primary entity id.
    /// </summary>
    private void ResponseToContext(Run run, SortedSet<string> dropped)
    {
        var response = run.Response!;
        var context = run.Context;
        if (run.Observed || context.OutputParameters.Count > 0)
        {
            // S.2e3b (Decision 7): a CRUD response is the core's model response, already written into its typed twin (an ordinary twin,
            // current): it is not read back. Any other core response is an unread shell, read in here.
            run.ModelResponse = run.CoreResponse is { } answered && !run.Twins.IsUnread(answered)
                                && run.Twins.TryGetSdk(answered, out var answeredTwin) && ReferenceEquals(answeredTwin, response)
                ? answered
                : run.Twins.In(response)!;
            foreach (var (key, value) in run.ModelResponse.Results)
                context.OutputParameters[run.MapsOutput ? PluginOutputKeys.GetValueOrDefault(key, key) : key] = value;
            if (run.Api is not null) CompleteCustomApi(run, dropped);
        }
        if (string.Equals(run.Message, "Create", StringComparison.OrdinalIgnoreCase) && response.Results.TryGetValue("id", out var id)
            && id is Guid created)
            context.PrimaryEntityId = run.EntityId = created;
        if (run.UpsertTable is not null && response.Results.TryGetValue(Target, out var upserted) && upserted is EntityReference upsertedRef)
            context.PrimaryEntityId = run.EntityId = upsertedRef.Id;
    }

    /// <summary>The custom API's outputs brought to its declared response properties (<see cref="CustomApiValidator.Complete"/>).</summary>
    private static void CompleteCustomApi(Run run, SortedSet<string> dropped)
    {
        var output = run.Twins.Out(run.Context.OutputParameters)!;
        dropped.UnionWith(CustomApiValidator.Complete(run.Api!, output));
        run.Twins.In(output);
    }

    /// <summary>
    /// The response: the core's own object, its results refilled from the final <c>OutputParameters</c>; untouched when nothing read
    /// it after stage 30.
    /// </summary>
    /// <remarks>
    /// As with the SDK pipeline, each result is the instance the steps' <c>OutputParameters</c> hold: before the write, a result slot
    /// gets the SDK value of the same key in the steps' collection when it is the twin of the model value, so the write keeps it (an
    /// immutable value written into a slot that did not hold its twin would be a new instance). One lookup per key.
    /// </remarks>
    private OrganizationResponse FinishResponse(Run run)
    {
        if (run.ModelResponse is not { } model) return run.Response!;
        var mirror = run.Twins;
        var response = run.Response!;
        var stepOutput = mirror.TryGetSdk(run.Context.OutputParameters, out var lent) ? lent as ParameterCollection : null;
        model.Results.Clear();
        foreach (var (key, value) in run.Context.OutputParameters)
        {
            var resultKey = run.MapsOutput ? ResponseKeys.GetValueOrDefault(key, key) : key;
            model.Results[resultKey] = value;
            if (value is not null && stepOutput is not null && stepOutput.TryGetValue(key, out var sdkValue) && sdkValue is not null
                && mirror.TryGetModel(sdkValue, out var twin) && ReferenceEquals(twin, value))
                response.Results[resultKey] = sdkValue;
        }
        return mirror.Out(model)!;
    }

    // ---- images --------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <paramref name="images"/> with the post images, read after stage 30: the record's, and for a bulk execution one per target (a
    /// CreateMultiple's records by the Ids of its response), whose ids are read on the model request, which <see cref="ReleaseCore"/> read
    /// back after stage 30 (S.2e3c3a, Decision 8).
    /// </summary>
    private async Task<StepImages> PostImagesAsync(Run run, StepImages images, IReadOnlyList<StageStep>[] stages, CancellationToken ct)
    {
        Record? post = null;
        if (PostImageMessages.Contains(run.Message) && run.EntityName is not null)
            post = await ReadImageAsync(run.EntityName, run.EntityId, stages, pre: false, run, ct);
        var postList = run.BulkTable is { } bulkTable
            ? await ReadImagesAsync(bulkTable.LogicalName!, BulkTargets.TargetIds(run.Request, bulkTable, CreatedIds(run.Response)), stages,
                pre: false, run, ct)
            : null;
        return images with { Post = post, PostList = postList };
    }

    /// <summary>The <c>Ids</c> of a CreateMultiple's response; null for any other response.</summary>
    private static Guid[]? CreatedIds(OrganizationResponse? response) =>
        response is not null && response.Results.TryGetValue("Ids", out var ids) ? ids as Guid[] : null;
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

/// <summary>
/// The SDK edge of an execution chain (S.2i3b2a, Decision 2): the one <see cref="IChainEdge"/>, over the chain's
/// <see cref="SdkMirror"/>, read from the handle with an explicit cast (a handle of another kind is an
/// <see cref="InvalidCastException"/>). It also holds the registry of the levels the core holds and their readers, and the lending
/// of a view (S.2i3b2a, Decision 3).
/// </summary>
public sealed class SdkChainEdge(WebhookSender webhooks) : IChainEdge
{
    /// <summary>
    /// The <c>InputParameters</c> of the executions whose SDK request the core holds, or that are registered for a merge run
    /// (<c>Run.MergeOnModel</c>, S.2e3c3a: no window, but the two reads stay), between the executor's <c>HoldAtCoreAsync</c> and
    /// <c>ReleaseCore</c>, with that request's parameters: a level of a nested chain lent meanwhile is first read from it
    /// (<see cref="HeldLevels"/>, <see cref="SyncBoundaries"/>), so the view never writes stale model values over what the core did.
    /// Internal for those two, which stay in the SDK half of the executor (S.2i3b2a, Decision 3).
    /// </summary>
    internal static readonly ConditionalWeakTable<ParameterBag, ParameterCollection> AtCore = new();

    /// <inheritdoc/>
    public bool HasTwin(IChainMirror chain, object model) => ((SdkMirror)chain).TryGetSdk(model, out _);

    /// <inheritdoc/>
    public void WriteOut(IChainMirror chain, object model) => ((SdkMirror)chain).Out(model);

    /// <inheritdoc/>
    public bool IsPlainTwin(IChainMirror chain, object model) => ((SdkMirror)chain).IsPlainTwin(model);

    /// <inheritdoc/>
    public string TypeName(IChainMirror chain, object value) => TwinTypeName((SdkMirror)chain, value);

    /// <inheritdoc/>
    public void SyncHeld(IChainMirror chain, StepContext context) => SyncBoundaries(context, (SdkMirror)chain);

    /// <inheritdoc/>
    public Task<Record?> ImageAsync(IChainMirror chain, IPipelineCore core, RecordReference record, string[]? attributes,
        DataSession session, CancellationToken ct) =>
        CoreSdkBoundary.ImageAsync(core, record, attributes, session, (SdkMirror)chain, ct);

    /// <inheritdoc/>
    public Record ProjectImage(IChainMirror chain, Record image, string[]? attributes)
    {
        var mirror = (SdkMirror)chain;
        if (!mirror.TryGetSdk(image, out var sdk))
            throw new InvalidOperationException("The image has no SDK twin: it must be read through the chain's edge (a server bug).");
        return (Record)mirror.In(Project((Entity)sdk!, attributes))!;
    }

    /// <inheritdoc/>
    public async Task SendWebhookAsync(IChainMirror chain, WebhookEndpoint endpoint, StepContext context, string organizationName,
        CancellationToken ct)
    {
        var mirror = (SdkMirror)chain;
        RemoteExecutionContext remote;
        var view = PluginContextAdapter.Lend(context, mirror, HeldLevels(mirror));
        try
        {
            remote = AsyncContextSerializer.ToRemote(view);
        }
        finally
        {
            PluginContextAdapter.Return(view, mirror);
        }
        await webhooks.SendAsync(endpoint, remote, organizationName, ct);
    }

    /// <summary>
    /// The name a refusal text gives <paramref name="value"/> (S.2i3b2a, Decision 5): the type of its SDK twin in
    /// <paramref name="mirror"/>, the value the caller sent (an early-bound subclass keeps its own name, as on the SDK request); a
    /// value with no twin by <see cref="SdkTypeNames.Of"/>.
    /// </summary>
    internal static string TwinTypeName(SdkMirror mirror, object value) =>
        mirror.TryGetSdk(value, out var sdk) && sdk is not null ? sdk.GetType().Name : SdkTypeNames.Of(value.GetType());

    /// <summary>
    /// The <c>beforeLevel</c> of a lend (<see cref="PluginContextAdapter.Lend"/>, <see cref="PluginContextAdapter.Refresh"/>): a level
    /// whose SDK request the core holds is read from it right before the level is written into its view. The adapter lends a parent
    /// level only when the plug-in reads it, so a step that never reads its parent converts nothing of the held request (a bulk
    /// message's inner steps stay linear in the targets). Internal for the plug-in step host (S.2i3b1, Decision 3).
    /// </summary>
    internal static Action<StepContext> HeldLevels(SdkMirror mirror) => level =>
    {
        if (AtCore.TryGetValue(level.InputParameters, out var held)) mirror.In(held);
    };

    /// <summary>
    /// Before a context is serialized whole (the asynchronous queue and a webhook write every level, from the model or from the view the
    /// mirror lends): each level of its chain whose request the core holds is first read from the SDK request, so the model, and the write
    /// of the view (an <c>Out</c>), carry what the core did.
    /// </summary>
    private static void SyncBoundaries(StepContext context, SdkMirror mirror)
    {
        for (var level = context; level is not null; level = level.ParentContext)
            if (AtCore.TryGetValue(level.InputParameters, out var held)) mirror.In(held);
    }

    /// <summary>
    /// Runs <paramref name="action"/> with the plug-in view of <paramref name="context"/>, then reads the view back into the model, also
    /// when it fails. A level the core holds is read into the model before it is lent (<see cref="HeldLevels"/>). Public (S.2h1d,
    /// Decision 5) for the custom workflow activity host, which lends the view of its run's parent context while the activity runs; on
    /// the chain's edge since S.2i3b2a (Decision 3).
    /// </summary>
    public static async Task<T> LendViewAsync<T>(StepContext context, SdkMirror mirror, Func<XrmdPluginExecutionContext, Task<T>> action)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(mirror);
        ArgumentNullException.ThrowIfNull(action);
        var view = PluginContextAdapter.Lend(context, mirror, HeldLevels(mirror));
        try
        {
            return await action(view);
        }
        finally
        {
            PluginContextAdapter.Return(view, mirror);
        }
    }

    /// <summary>A copy of <paramref name="source"/> with only <paramref name="attributes"/> (null: all of them).</summary>
    private static Entity Project(Entity source, string[]? attributes)
    {
        var copy = new Entity(source.LogicalName, source.Id);
        foreach (var (name, value) in source.Attributes)
            if (attributes is null || attributes.Contains(name, StringComparer.Ordinal)) copy[name] = value;
        foreach (var (name, value) in source.FormattedValues)
            if (copy.Attributes.ContainsKey(name)) copy.FormattedValues[name] = value;
        return copy;
    }
}
