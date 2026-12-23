using System.Runtime.CompilerServices;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Audit;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Pipeline.Async;
using Xrmd.Pipeline.Bulk;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Mail;
using Xrmd.Pipeline.Merge;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Pipeline.Webhooks;
using Xrmd.Security;

namespace Xrmd.Pipeline;

/// <summary>
/// The SDK side of the <see cref="PipelineExecutor"/> (S.2i3b2b2, Decision 7): its public entry on an <see cref="OrganizationRequest"/>,
/// an extension that starts the model run from the entry of the request (<see cref="SdkEntry"/>) and answers with the SDK twin of the
/// model answer, and the crossing of the model entry (<see cref="CrossOut"/>). The executor itself is model code; it reaches the SDK
/// side of its chain through <see cref="IChainEdge"/>, whose SDK implementation, <see cref="SdkChainEdge"/>, follows in this file
/// (S.2i3b2a, Decision 6; an organization on the xrmverse SDK has the model edge, S.2i3c2, Decision 3).
/// </summary>
public static class PipelineExecutorSdk
{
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
    /// <see cref="PipelineExecutor.MaxDepth"/>, or 400 <c>0x80040203</c> for a bulk message issued from a plug-in (#76, ruling
    /// B12).</exception>
    /// <exception cref="NotSupportedException">The message is neither a core message nor a custom <c>sdkmessage</c>, or it is an
    /// activity or note message xrmverse refuses (plan 2.11, A18), whatever <c>sdkmessage</c> rows the organization holds.</exception>
    /// <exception cref="InvalidOperationException"><see cref="InvocationContext.Parent"/> is set without
    /// <see cref="InvocationContext.Mirror"/> (a server bug), server values on a message other than Create, or a migration scope is
    /// active.</exception>
    public static async Task<OrganizationResponse> ExecuteAsync(this PipelineExecutor executor, OrganizationRequest request,
        InvocationContext invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(invocation);
        // The run starts from the entry of the SDK request; its caller gets the SDK twin of the model answer (S.2i3b2b2, Decisions 3
        // and 5).
        var (answer, chain) = await executor.ExecuteEntryAsync(new SdkEntry(request, null), invocation, ct);
        return SdkChainEdge.ResponseTwin((SdkMirror)chain, answer);
    }

    /// <summary>
    /// The mirror and the SDK twin of the model request <paramref name="request"/> at the model entry: the mirror is
    /// <see cref="InvocationContext.Mirror"/>, else the mirror of <see cref="InvocationContext.Chain"/> (created once per chain), else the
    /// one <paramref name="request"/> is registered with, else a new one; the request is registered with it, and its twin is the one the
    /// mirror holds, else a typed request of its name (<see cref="CoreResponses.TypedRequest"/>) written out once.
    /// </summary>
    /// <exception cref="InvalidOperationException">The request is already registered with a different mirror.</exception>
    internal static (SdkMirror Mirror, OrganizationRequest Sdk) CrossOut(Request request, InvocationContext invocation)
    {
        var mirror = (SdkMirror?)invocation.Mirror ?? (invocation.Chain is { } c ? ModelRequestChainSdk.MirrorOf(c) : null)
            ?? SdkMirror.For(request) ?? new SdkMirror();
        SdkMirror.Register(request, mirror);
        if (!mirror.TryGetSdk(request, out var twin) || twin is not OrganizationRequest sdk)
        {
            mirror.Pair(request, CoreResponses.TypedRequest(request.Name));
            sdk = mirror.Out(request)!;
        }
        return (mirror, sdk);
    }
}

/// <summary>
/// The SDK edge of an execution chain (S.2i3b2a, Decision 2): the SDK's <see cref="IChainEdge"/>, over the chain's
/// <see cref="SdkMirror"/>, read from the handle with an explicit cast (a handle of another kind is an
/// <see cref="InvalidCastException"/>). It also holds the registry of the levels the core holds and their readers, and the lending
/// of a view (S.2i3b2a, Decision 3), and the SDK lines of the run's entries (S.2i3b2b2, Decisions 3, 4 and 6): the chain's mirror, the
/// parent's view, the crossing, <c>SetState</c>'s Update and answer, the nested, inner and model entries and the test seam of the
/// inner requests; the SDK fallbacks of the job data, each one call of the serializer, and the two helpers of the workflow
/// arguments and the delta page, each one call of the SDK helper (S.2i3b3b, Decision 2).
/// </summary>
public sealed class SdkChainEdge(WebhookSender webhooks) : IChainEdge
{
    private const string Target = "Target";

    /// <summary>
    /// The <c>InputParameters</c> of the executions whose SDK request the core holds, or that are registered for a merge run
    /// (<c>Run.MergeOnModel</c>, S.2e3c3a: no window, but the two reads stay), between the executor's <c>HoldAtCoreAsync</c> and
    /// <c>ReleaseCore</c>, with that request's parameters: a level of a nested chain lent meanwhile is first read from it
    /// (<see cref="HeldLevels"/>, <see cref="SyncBoundaries"/>), so the view never writes stale model values over what the core did.
    /// Written by <see cref="HoldLevel"/> and <see cref="ReleaseLevel"/> (S.2i3b2b1, Decision 2).
    /// </summary>
    private static readonly ConditionalWeakTable<ParameterBag, ParameterCollection> AtCore = new();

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

    /// <inheritdoc/>
    public bool HoldLevel(IChainMirror chain, Request request)
    {
        var mirror = (SdkMirror)chain;
        var sdk = RequestTwin(mirror, request);
        if (AtCore.TryGetValue(request.Parameters, out _)) return false;
        AtCore.Add(request.Parameters, sdk.Parameters);
        return true;
    }

    /// <inheritdoc/>
    public void ReleaseLevel(IChainMirror chain, Request request, bool owned)
    {
        var mirror = (SdkMirror)chain;
        if (owned) AtCore.Remove(request.Parameters);
        mirror.In(RequestTwin(mirror, request));
    }

    /// <inheritdoc/>
    public async Task<Response> CoreAsync(IChainMirror chain, IPipelineCore core, Request request, CoreCall call, CancellationToken ct)
    {
        var mirror = (SdkMirror)chain;
        var answer = await CoreSdkBoundary.CoreAsync(core, request, mirror, call, ct);
        if (!(mirror.TryGetSdk(answer, out var twin) && twin is OrganizationResponse))
            mirror.Out(answer); // a core that answers with a model response of its own
        return answer;
    }

    /// <inheritdoc/>
    public Response CustomActionResponse(IChainMirror chain, string message) =>
        ((SdkMirror)chain).Shell(new OrganizationResponse { ResponseName = message }); // a custom action has no core operation

    /// <inheritdoc/>
    public Response ExecuteWorkflowResponse(IChainMirror chain, Guid id) =>
        ((SdkMirror)chain).Shell(new ExecuteWorkflowResponse
        {
            ResponseName = PipelineExecutor.ExecuteWorkflowMessage,
            Results = { ["Id"] = id },
        });

    /// <inheritdoc/>
    public Response UpsertResponse(IChainMirror chain, bool created, string table, Guid id) =>
        ((SdkMirror)chain).Shell(new UpsertResponse
        {
            ResponseName = StandardUpsert.MessageName,
            Results = { ["RecordCreated"] = created, ["Target"] = new EntityReference(table, id) },
        });

    /// <inheritdoc/>
    public Response BulkResponse(IChainMirror chain, string message, IReadOnlyList<Response?> singles)
    {
        var mirror = (SdkMirror)chain;
        // Each inner run answers with its own response (RunInnerAsync: the paired model response or a shell, which pairs), so the bulk
        // response holds the inner runs' own instances; a response without its SDK twin is a server bug, never a silent copy.
        return mirror.Shell(BulkTargetsSdk.Response(message, [.. singles.Select(single => single is null ? null
            : mirror.TryGetSdk(single, out var twin) && twin is OrganizationResponse response ? response
            : throw new InvalidOperationException(
                "A bulk inner execution has no SDK response of its own: each inner run must answer with its own response (a server bug)."))]));
    }

    /// <inheritdoc/>
    public bool IsUnread(IChainMirror chain, Response response) => ((SdkMirror)chain).IsUnread(response);

    /// <inheritdoc/>
    public Response ReadIn(IChainMirror chain, Response response)
    {
        var mirror = (SdkMirror)chain;
        return mirror.In(ResponseTwin(mirror, response))!;
    }

    /// <inheritdoc/>
    public void CompleteCustomApi(IChainMirror chain, CustomApiDefinition api, ParameterBag outputs, ISet<string> dropped)
    {
        var mirror = (SdkMirror)chain;
        var output = mirror.Out(outputs)!;
        dropped.UnionWith(CustomApiValidator.Complete(api, output));
        mirror.In(output);
    }

    /// <inheritdoc/>
    public void KeepResultInstances(IChainMirror chain, Response response, ParameterBag outputs, Func<string, string> resultKey)
    {
        var mirror = (SdkMirror)chain;
        var sdk = ResponseTwin(mirror, response);
        var stepOutput = mirror.TryGetSdk(outputs, out var lent) ? lent as ParameterCollection : null;
        if (stepOutput is null) return;
        foreach (var (key, value) in outputs)
        {
            if (value is not null && stepOutput.TryGetValue(key, out var sdkValue) && sdkValue is not null
                && mirror.TryGetModel(sdkValue, out var twin) && ReferenceEquals(twin, value))
                sdk.Results[resultKey(key)] = sdkValue;
        }
    }

    /// <inheritdoc/>
    public Guid? CreatedId(IChainMirror chain, Response response) =>
        ResponseTwin((SdkMirror)chain, response).Results.TryGetValue("id", out var id) && id is Guid created ? created : null;

    /// <inheritdoc/>
    public Guid? UpsertedId(IChainMirror chain, Response response) =>
        ResponseTwin((SdkMirror)chain, response).Results.TryGetValue("Target", out var upserted)
        && upserted is EntityReference upsertedRef
            ? upsertedRef.Id
            : null;

    /// <inheritdoc/>
    public Guid[]? CreatedIds(IChainMirror chain, Response? response)
    {
        var mirror = (SdkMirror)chain;
        return response is not null && ResponseTwin(mirror, response).Results.TryGetValue("Ids", out var ids) ? ids as Guid[] : null;
    }

    /// <inheritdoc/>
    public IChainMirror NewChain() => new SdkMirror();

    /// <inheritdoc/>
    public bool EnterParent(IChainMirror chain, StepContext parent)
    {
        var mirror = (SdkMirror)chain;
        if (!PluginContextAdapter.IsRunning(parent, mirror)) return false;
        PluginContextAdapter.Sync(parent, mirror);
        return true;
    }

    /// <inheritdoc/>
    public void LeaveParent(IChainMirror chain, StepContext parent)
    {
        var mirror = (SdkMirror)chain;
        PluginContextAdapter.Refresh(parent, mirror, HeldLevels(mirror));
    }

    /// <inheritdoc/>
    public Request CrossIn(IChainMirror chain, IChainEntry entry)
    {
        var mirror = (SdkMirror)chain;
        var sdk = (SdkEntry)entry;
        // S.2e3c3b2a (Decision 3): a request that crossed already (the model entry) is the model request, not read in again.
        var model = sdk.Crossed ?? mirror.In(sdk.Request)!;
        // S.2e3b (Decision 6): the audit action is a mark on the SDK request; the core on the model reads it on the model request.
        if (AuditActionHintSdk.Of(sdk.Request) is { } auditAction) AuditActionHint.Mark(model, auditAction);
        return model;
    }

    /// <inheritdoc/>
    public void Bind(IChainMirror chain, IChainEntry entry, Request model)
    {
        var mirror = (SdkMirror)chain;
        var request = ((SdkEntry)entry).Request;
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
    }

    /// <inheritdoc/>
    public IChainEntry SetStateUpdate(IChainEntry entry) => new SdkEntry(SetStateAsUpdate(((SdkEntry)entry).Request), null);

    /// <inheritdoc/>
    public Response SetStateResponse(IChainMirror chain) =>
        ((SdkMirror)chain).Shell(new SetStateResponse { ResponseName = "SetState" });

    /// <inheritdoc/>
    public IChainEntry NestedEntry(IChainMirror chain, Request nested)
    {
        var mirror = (SdkMirror)chain;
        var request = mirror.TryGetSdk(nested, out var twin) && twin is OrganizationRequest held ? held : mirror.Out(nested)!;
        return new SdkEntry(request, null);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// S.2e3c3a (Decision 6): the SDK request is today's typed one (<see cref="InnerSdkRequest"/>), its <c>Parameters</c> filled by
    /// assignment, never by writing a record out: each model value takes its SDK twin in the chain mirror, and a value without one is
    /// written out (a primitive is its own twin). The one record without a twin is an Upsert's copy of its Target, which gets the SDK
    /// twin the SDK <c>Copy</c> built (<see cref="PairUpsertCopy"/>). Neither <paramref name="inner"/> nor its bag is paired with the
    /// SDK request: the inner crossing makes fresh twins of them, as today, and reads the Target in once.
    /// </remarks>
    public IChainEntry InnerEntry(IChainMirror chain, Request inner, Record? upsertTarget)
    {
        var mirror = (SdkMirror)chain;
        if (upsertTarget is not null && inner.Parameters.TryGetValue(Target, out var it) && it is Record copy
            && !mirror.TryGetSdk(copy, out _))
            PairUpsertCopy(copy, upsertTarget, mirror);
        var request = InnerSdkRequest(inner.Name);
        request.RequestId = inner.RequestId;
        foreach (var (name, value) in inner.Parameters) request.Parameters[name] = SdkTwin(value, mirror);
        InnerRequest.Value?.Invoke(request);
        return new SdkEntry(request, null);
    }

    /// <inheritdoc/>
    public (IChainMirror Chain, IChainEntry Entry) ModelEntry(Request request, InvocationContext invocation)
    {
        var (mirror, sdk) = PipelineExecutorSdk.CrossOut(request, invocation);
        return (mirror, new SdkEntry(sdk, request));
    }

    /// <inheritdoc/>
    public IBulkTwins BulkTwins(IReadOnlyList<object?> targets) => new SdkBulkTwins(targets);

    /// <inheritdoc/>
    public Response ReadAnswer(Request request, Response response)
    {
        if (SdkMirror.For(request) is { } mirror && mirror.IsUnread(response) && mirror.TryGetSdk(response, out var sdk))
            mirror.In((OrganizationResponse)sdk!);
        return response;
    }

    /// <inheritdoc/>
    public string SerializeStep(IChainMirror chain, StepContext context) => AsyncContextSerializer.SerializeView(context, (SdkMirror)chain);

    /// <inheritdoc/>
    public RemoteContext DeserializeStep(IChainMirror chain, string data) =>
        AsyncContextSerializer.DeserializeModelWithSdk(data, (SdkMirror)chain);

    /// <inheritdoc/>
    public string SerializeJobQuery(Request request, QueryDefinition query) => AsyncContextSerializer.SerializeJobQuery(request, query);

    /// <inheritdoc/>
    public QueryDefinition DeserializeJobQuery(string data) => AsyncContextSerializer.DeserializeQueryDefinitionWithSdk(data);

    /// <inheritdoc/>
    public bool? EmptyArguments(object value) => SdkMessages.EmptyArguments(value);

    /// <inheritdoc/>
    public RecordChanges? CopyChanges(object value) => SdkRecords.CopyChanges(value);

    /// <summary>
    /// Test seam: called by <see cref="InnerEntry"/> with each SDK request it assembled for an inner execution (S.2e3c3a, Decision 6),
    /// before that execution runs.
    /// </summary>
    internal static readonly AsyncLocal<Action<OrganizationRequest>?> InnerRequest = new();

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
    /// change out (<see cref="PipelineExecutor.StageChecksAsync"/>, <see cref="PipelineExecutor.CreateOnlyGuardedAsync"/>, the read-back
    /// of each lent view), so its twin holds every key the copy takes from it.</exception>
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

    /// <summary>The SDK twin of <paramref name="response"/> in <paramref name="mirror"/> (S.2i3b2b1, Decision 4).</summary>
    internal static OrganizationResponse ResponseTwin(SdkMirror mirror, Response response) =>
        mirror.TryGetSdk(response, out var twin) && twin is OrganizationResponse sdk
            ? sdk
            : throw new InvalidOperationException("The response has no SDK twin in its chain (a server bug).");

    /// <summary>The SDK twin of <paramref name="request"/> in <paramref name="mirror"/>, which it got crossing in through an entry.</summary>
    private static OrganizationRequest RequestTwin(SdkMirror mirror, Request request) =>
        mirror.TryGetSdk(request, out var twin) && twin is OrganizationRequest sdk
            ? sdk
            : throw new InvalidOperationException(
                "The request has no SDK twin in its chain: it must cross in through an entry of the pipeline (a server bug).");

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

/// <summary>
/// The entry of a run on an SDK request (S.2i3b2b2, Decision 2): the <see cref="IChainEntry"/> of the SDK edge, read by it with an explicit
/// cast (an entry of another kind is an <see cref="InvalidCastException"/>). <see cref="Crossed"/> is the model request when the
/// request crossed already (the model entry), else null: the crossing reads <see cref="Request"/> in.
/// </summary>
internal sealed class SdkEntry(OrganizationRequest request, Request? crossed) : IChainEntry
{
    /// <summary>The SDK request the run starts from.</summary>
    public OrganizationRequest Request { get; } = request;

    /// <summary>The model request when <see cref="Request"/> crossed already, else null.</summary>
    public Request? Crossed { get; } = crossed;

    /// <inheritdoc/>
    public string Name => Request.RequestName;
}

/// <summary>
/// The SDK side of the door's elastic bulk fan-out (S.2f6b2b, Decision 3; on the chain's edge since S.2i3b3a, Decision 2): the
/// caller's model targets get SDK twins in a mirror of their own, made once, in which one model value held by several targets (a
/// choice, an amount, a reference) is one SDK object in every slot that holds it, as an SDK caller's targets hold one shared SDK
/// value. The singles run on a request chain over that mirror (<see cref="Chain"/>), so a step's in-place change to a shared value
/// reaches every target, as at the SDK edge (<c>ElasticBulkAsync</c>): each target is read in again from its twin before its single
/// (<see cref="ReadIn"/>), written out after its checks (<see cref="WriteOut"/>), and every target is read in at the end
/// (<see cref="ReadAllIn"/>). A target that is not a record (a DeleteMultiple reference) has no twin here.
/// </summary>
internal sealed class SdkBulkTwins : IBulkTwins
{
    private readonly SdkMirror _mirror = new();
    private readonly Record?[] _targets;
    private readonly Entity?[] _twins;

    public SdkBulkTwins(IReadOnlyList<object?> targets)
    {
        Chain = ModelRequestChainSdk.Over(_mirror);
        _targets = [.. targets.Select(t => t as Record)];
        _twins = new Entity?[_targets.Length];
        // The SDK object of each shared model value instance: the one its first slot was given.
        var shared = new Dictionary<object, object?>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < _targets.Length; i++)
        {
            if (_targets[i] is not { } record) continue;
            var twin = (Entity)_mirror.Out(record)!;
            _twins[i] = twin;
            foreach (var (name, value) in record.Attributes)
            {
                if (value is null or string or ValueType) continue;
                if (shared.TryGetValue(value, out var sdk)) twin[name] = sdk;
                else shared[value] = twin.Attributes.TryGetValue(name, out var own) ? own : null;
            }
        }
    }

    /// <summary>The request chain the singles run on.</summary>
    public ModelRequestChain Chain { get; }

    /// <summary>
    /// Target <paramref name="index"/> read in again from its twin (a step of an earlier single may have changed a value it shares).
    /// </summary>
    public void ReadIn(int index)
    {
        if (_twins[index] is { } twin) _mirror.In(twin);
    }

    /// <summary>Target <paramref name="index"/> written out into its twin (the checks change it in place).</summary>
    public void WriteOut(int index)
    {
        if (_targets[index] is { } record) _mirror.Out(record);
    }

    /// <summary>Every target read in from its twin, so each holds what its twin holds after the last single.</summary>
    public void ReadAllIn()
    {
        foreach (var twin in _twins)
            if (twin is not null) _mirror.In(twin);
    }
}

/// <summary>
/// The SDK side of <see cref="ModelRequestChain"/> (S.2i3b3a, Decision 3): its one mirror, made on first use in the chain's opaque
/// handle, and the chain over a mirror an edge already holds.
/// </summary>
public static class ModelRequestChainSdk
{
    /// <summary>The mirror the requests of <paramref name="chain"/> share at the SDK edge, made on first use.</summary>
    /// <exception cref="InvalidCastException">The chain's handle is not a mirror of this edge.</exception>
    internal static SdkMirror MirrorOf(ModelRequestChain chain) =>
        (SdkMirror)LazyInitializer.EnsureInitialized(ref chain.Handle, () => new SdkMirror());

    /// <summary>
    /// The chain of an edge that read its caller's SDK request into the model with <paramref name="mirror"/>: the model requests it
    /// derives from that request run on the caller's own objects (S.2f5b).
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="mirror"/> is null.</exception>
    public static ModelRequestChain Over(SdkMirror mirror)
    {
        ArgumentNullException.ThrowIfNull(mirror);
        return new ModelRequestChain { Handle = mirror };
    }
}
