using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using Xrmd.Abstractions;
using Xrmd.Audit;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Model.Serialization;
using Xrmd.Pipeline.Bulk;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Merge;
using Xrmd.Pipeline.Webhooks;
using Xrmd.Security;

namespace Xrmd.Pipeline.Sandbox;

/// <summary>
/// The chain edge of an organization on the xrmverse SDK (S.2i3c2, Decision 3): the model reading of what the SDK edge gives today,
/// with no twin, no held level and no view. Each member answers as the SDK edge's result reads into the model: the answers of stage
/// 30 are model responses with their results (never unread), the crossing gives the model request itself, a custom API's outputs are
/// completed by today's rule on model values, and an image the chain read is projected by today's rule. The SDK fallbacks (a webhook
/// or a job's data the model set does not carry) throw <see cref="SerializationException"/>, which their callers turn into their
/// existing faults. A chain handle or an entry of another kind is an <see cref="InvalidCastException"/> (explicit cast), as on the
/// SDK edge.
/// </summary>
public sealed class ModelChainEdge : IChainEdge
{
    private const string Target = "Target";

    /// <summary>The text of a context the model set does not carry (the webhook's and the step job's fallback).</summary>
    private const string ContextOutside = "The context holds a value outside the model set.";

    /// <summary>
    /// The chain each model request is registered with (<see cref="ModelEntry"/>, <see cref="Bind"/>); weak, and locked on itself.
    /// </summary>
    private static readonly ConditionalWeakTable<Request, ModelChain> Registry = new();

    /// <inheritdoc/>
    /// <remarks>A model value has no twin, except a record the chain read as an image (<see cref="ImageAsync"/>), which stands for
    /// the image the SDK edge writes out into its mirror: a step gets the images the chain read, as on the SDK edge.</remarks>
    public bool HasTwin(IChainMirror chain, object model) => ((ModelChain)chain).IsImage(model);

    /// <inheritdoc/>
    public void WriteOut(IChainMirror chain, object model) => _ = (ModelChain)chain;

    /// <inheritdoc/>
    public bool IsPlainTwin(IChainMirror chain, object model)
    {
        _ = (ModelChain)chain;
        return true;
    }

    /// <inheritdoc/>
    public string TypeName(IChainMirror chain, object value)
    {
        _ = (ModelChain)chain;
        return SdkTypeNames.Of(value.GetType());
    }

    /// <inheritdoc/>
    public void SyncHeld(IChainMirror chain, StepContext context) => _ = (ModelChain)chain;

    /// <inheritdoc/>
    public async Task<Record?> ImageAsync(IChainMirror chain, IPipelineCore core, RecordReference record, string[]? attributes,
        DataSession session, CancellationToken ct)
    {
        var model = (ModelChain)chain;
        ArgumentNullException.ThrowIfNull(core);
        var image = await core.RetrieveImageAsync(record, attributes, session, ct);
        if (image is not null) model.AddImage(image);
        return image;
    }

    /// <inheritdoc/>
    /// <remarks>Today's projection: a new record with the image's logical name and id, the attributes named (all of them for null) in
    /// the image's order, the same instances, and the formatted values of the attributes kept.</remarks>
    /// <exception cref="InvalidOperationException"><paramref name="image"/> was not read through <see cref="ImageAsync"/> of
    /// <paramref name="chain"/>, as the SDK edge refuses an image it has no twin for (S.2i3c2, Decision 3).</exception>
    public Record ProjectImage(IChainMirror chain, Record image, string[]? attributes)
    {
        var model = (ModelChain)chain;
        ArgumentNullException.ThrowIfNull(image);
        if (!model.IsImage(image)) throw new InvalidOperationException("The image was not read through the chain's edge (a server bug).");
        var copy = new Record(image.LogicalName, image.Id);
        foreach (var (name, value) in image.Attributes)
            if (attributes is null || attributes.Contains(name, StringComparer.Ordinal)) copy.Attributes[name] = value;
        foreach (var (name, value) in image.FormattedValues)
            if (copy.Attributes.ContainsKey(name)) copy.FormattedValues[name] = value;
        return copy;
    }

    /// <inheritdoc/>
    /// <exception cref="SerializationException">Always: the context holds a value outside the model set (the executor answers its
    /// final 500).</exception>
    public Task SendWebhookAsync(IChainMirror chain, WebhookEndpoint endpoint, StepContext context, string organizationName,
        CancellationToken ct)
    {
        _ = (ModelChain)chain;
        throw new SerializationException(ContextOutside);
    }

    /// <inheritdoc/>
    public bool HoldLevel(IChainMirror chain, Request request)
    {
        _ = (ModelChain)chain;
        return true;
    }

    /// <inheritdoc/>
    public void ReleaseLevel(IChainMirror chain, Request request, bool owned) => _ = (ModelChain)chain;

    /// <inheritdoc/>
    public Task<Response> CoreAsync(IChainMirror chain, IPipelineCore core, Request request, CoreCall call, CancellationToken ct)
    {
        _ = (ModelChain)chain;
        ArgumentNullException.ThrowIfNull(core);
        return core.ExecuteCoreAsync(request, call, ct);
    }

    /// <inheritdoc/>
    public Response CustomActionResponse(IChainMirror chain, string message)
    {
        _ = (ModelChain)chain;
        return new Response { Name = message };
    }

    /// <inheritdoc/>
    public Response ExecuteWorkflowResponse(IChainMirror chain, Guid id)
    {
        _ = (ModelChain)chain;
        return new Response { Name = PipelineExecutor.ExecuteWorkflowMessage, Results = { ["Id"] = id } };
    }

    /// <inheritdoc/>
    public Response UpsertResponse(IChainMirror chain, bool created, string table, Guid id)
    {
        _ = (ModelChain)chain;
        return new Response
        {
            Name = StandardUpsert.MessageName,
            Results = { ["RecordCreated"] = created, [Target] = new RecordReference { LogicalName = table, Id = id } },
        };
    }

    /// <inheritdoc/>
    /// <remarks>The model bulk response (<see cref="BulkTargets.Response(string, IReadOnlyList{Response})"/>): an UpsertMultiple's
    /// <c>Results</c> is a <see cref="Response"/> array, one <c>Upsert</c> response per target.</remarks>
    public Response BulkResponse(IChainMirror chain, string message, IReadOnlyList<Response?> singles)
    {
        _ = (ModelChain)chain;
        return BulkTargets.Response(message, singles);
    }

    /// <inheritdoc/>
    public bool IsUnread(IChainMirror chain, Response response)
    {
        _ = (ModelChain)chain;
        return false;
    }

    /// <inheritdoc/>
    public Response ReadIn(IChainMirror chain, Response response)
    {
        _ = (ModelChain)chain;
        return response;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Today's rule on model values: a declared value not of <see cref="CustomApiTypes.ModelType"/> is 500
    /// <c>CustomApiResponseTypeMismatch</c> naming the type the SDK edge names (<see cref="SdkTypeNames.Of"/>, or <c>null</c>); an
    /// undeclared key is removed and added to <paramref name="dropped"/>; a missing declared one is set to
    /// <see cref="CustomApiTypes.DefaultValue"/>. The bag keeps the order the SDK edge's crossing gives it: its keys in order, the
    /// removed ones taken out and the defaults added in their freed slots.
    /// </remarks>
    public void CompleteCustomApi(IChainMirror chain, CustomApiDefinition api, ParameterBag outputs, ISet<string> dropped)
    {
        _ = (ModelChain)chain;
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(outputs);
        ArgumentNullException.ThrowIfNull(dropped);
        foreach (var field in api.ResponseProperties)
        {
            if (!outputs.TryGetValue(field.UniqueName, out var value)) continue;
            var expected = CustomApiTypes.ModelType(field.Type);
            var fits = value is null ? !expected.IsValueType : expected.IsInstanceOfType(value);
            if (!fits)
                throw XrmdFaultException.CustomApiResponseTypeMismatch(api.UniqueName, field.UniqueName, CustomApiTexts.Describe(field.Type),
                    value is null ? "null" : SdkTypeNames.Of(value.GetType()));
        }

        // The crossing's copy: a fresh collection in the bag's order, changed in place, read back whole.
        var completed = new ParameterBag();
        foreach (var (key, value) in outputs) completed[key] = value;
        var removed = completed.Keys
            .Where(key => !api.ResponseProperties.Any(f => string.Equals(f.UniqueName, key, StringComparison.Ordinal)))
            .ToList();
        foreach (var key in removed) completed.Remove(key);
        foreach (var field in api.ResponseProperties)
            if (!completed.ContainsKey(field.UniqueName))
                completed[field.UniqueName] = CustomApiTypes.DefaultValue(field.Type);
        outputs.Clear();
        foreach (var (key, value) in completed) outputs[key] = value;
        dropped.UnionWith(removed);
    }

    /// <inheritdoc/>
    public void KeepResultInstances(IChainMirror chain, Response response, ParameterBag outputs, Func<string, string> resultKey) =>
        _ = (ModelChain)chain;

    /// <inheritdoc/>
    public Guid? CreatedId(IChainMirror chain, Response response)
    {
        _ = (ModelChain)chain;
        return response.Results.TryGetValue("id", out var id) && id is Guid created ? created : null;
    }

    /// <inheritdoc/>
    public Guid? UpsertedId(IChainMirror chain, Response response)
    {
        _ = (ModelChain)chain;
        return response.Results.TryGetValue(Target, out var upserted) && upserted is RecordReference reference ? reference.Id : null;
    }

    /// <inheritdoc/>
    public Guid[]? CreatedIds(IChainMirror chain, Response? response)
    {
        _ = (ModelChain)chain;
        return response is not null && response.Results.TryGetValue("Ids", out var ids) ? ids as Guid[] : null;
    }

    /// <inheritdoc/>
    public IChainMirror NewChain() => new ModelChain();

    /// <inheritdoc/>
    /// <remarks>No view is ever lent: false, and nothing is read.</remarks>
    public bool EnterParent(IChainMirror chain, StepContext parent)
    {
        _ = (ModelChain)chain;
        return false;
    }

    /// <inheritdoc/>
    public void LeaveParent(IChainMirror chain, StepContext parent) => _ = (ModelChain)chain;

    /// <inheritdoc/>
    /// <remarks>The entry's request is the model request; its audit action is marked on it already.</remarks>
    public Request CrossIn(IChainMirror chain, IChainEntry entry)
    {
        _ = (ModelChain)chain;
        return ((ModelChainEntry)entry).Request;
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException"><paramref name="model"/> is registered with another chain.</exception>
    public void Bind(IChainMirror chain, IChainEntry entry, Request model)
    {
        var handle = (ModelChain)chain;
        _ = (ModelChainEntry)entry;
        Register(model, handle);
    }

    /// <inheritdoc/>
    /// <remarks>Today's Update on the model: a <c>Target</c> record of the <c>EntityMoniker</c> with <c>statecode</c> = <c>State</c>
    /// and <c>statuscode</c> = <c>Status</c> (none for a <c>Status</c> of -1), the same instances, the <c>RequestId</c> kept, audited
    /// as Set State.</remarks>
    public IChainEntry SetStateUpdate(IChainEntry entry)
    {
        var request = ((ModelChainEntry)entry).Request;
        T Parameter<T>(string name, string typeName) where T : class =>
            request.Parameters.TryGetValue(name, out var value) && value is T typed
                ? typed
                : throw XrmdFaultException.InvalidArgument(
                    $"Required parameter '{name}' of request '{request.Name}' is missing or not a {typeName}.");

        var moniker = Parameter<RecordReference>("EntityMoniker", "EntityReference");
        var target = new Record(moniker.LogicalName, moniker.Id) { ["statecode"] = Parameter<ChoiceValue>("State", "OptionSetValue") };
        var status = Parameter<ChoiceValue>("Status", "OptionSetValue");
        // Status -1 means "the state's default status": leaving statuscode out lets the Update apply that default.
        if (status.Value != -1) target["statuscode"] = status;
        var update = new Request { Name = "Update", RequestId = request.RequestId, Parameters = { [Target] = target } };
        AuditActionHint.Mark(update, AuditActions.SetState);
        return new ModelChainEntry(update);
    }

    /// <inheritdoc/>
    public Response SetStateResponse(IChainMirror chain)
    {
        _ = (ModelChain)chain;
        return new Response { Name = "SetState" };
    }

    /// <inheritdoc/>
    public IChainEntry NestedEntry(IChainMirror chain, Request nested)
    {
        _ = (ModelChain)chain;
        ArgumentNullException.ThrowIfNull(nested);
        return new ModelChainEntry(nested);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The SDK edge's inner crossing gives a new request of the message and a new parameter bag, whose values are the instances the
    /// inner request holds (a record, a reference or a collection reads in as its own twin; an equal immutable value may be a new
    /// one). So here: a new <see cref="Request"/> of <paramref name="inner"/>'s message and <c>RequestId</c>, its parameters in order
    /// in a new bag, the same values. <paramref name="upsertTarget"/> changes nothing else: an Upsert's copy of its Target already
    /// holds the Target's instances.
    /// </remarks>
    public IChainEntry InnerEntry(IChainMirror chain, Request inner, Record? upsertTarget)
    {
        _ = (ModelChain)chain;
        ArgumentNullException.ThrowIfNull(inner);
        var name = inner.Name switch
        {
            "Create" or "Update" or StandardUpsert.MessageName => inner.Name,
            _ => throw new InvalidOperationException($"'{inner.Name}' is not the message of an inner execution."),
        };
        var request = new Request { Name = name, RequestId = inner.RequestId };
        foreach (var (key, value) in inner.Parameters) request.Parameters[key] = value;
        return new ModelChainEntry(request);
    }

    /// <inheritdoc/>
    public (IChainMirror Chain, IChainEntry Entry) ModelEntry(Request request, InvocationContext invocation)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(invocation);
        var chain = (ModelChain?)invocation.Mirror
            ?? (invocation.Chain is { } c ? (ModelChain)LazyInitializer.EnsureInitialized(ref c.Handle, () => new ModelChain()) : null)
            ?? RegisteredChain(request) ?? new ModelChain();
        Register(request, chain);
        return (chain, new ModelChainEntry(request));
    }

    /// <inheritdoc/>
    public IBulkTwins BulkTwins(IReadOnlyList<object?> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        return new ModelBulkTwins();
    }

    /// <inheritdoc/>
    public Response ReadAnswer(Request request, Response response) => response;

    /// <inheritdoc/>
    /// <exception cref="SerializationException">Always: the context holds a value outside the model set.</exception>
    public string SerializeStep(IChainMirror chain, StepContext context)
    {
        _ = (ModelChain)chain;
        throw new SerializationException(ContextOutside);
    }

    /// <inheritdoc/>
    /// <exception cref="SerializationException">Always: the data is not a context the own reader reads.</exception>
    public RemoteContext DeserializeStep(IChainMirror chain, string data)
    {
        _ = (ModelChain)chain;
        throw new SerializationException("The asyncoperation data is not a context the own reader reads.");
    }

    /// <inheritdoc/>
    /// <remarks>The own writer's bytes (<see cref="QueryXml.Write"/>), which the SDK edge writes for a model caller's query the model
    /// set carries.</remarks>
    /// <exception cref="SerializationException">The query holds a value outside the model set.</exception>
    public string SerializeJobQuery(Request request, QueryDefinition query)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(query);
        return ModelSet.CanCarry(query)
            ? QueryXml.Write(query)
            : throw new SerializationException("The query holds a value outside the model set.");
    }

    /// <inheritdoc/>
    /// <exception cref="SerializationException">Always: the data is not a query the own reader reads.</exception>
    public QueryDefinition DeserializeJobQuery(string data)
    {
        ArgumentNullException.ThrowIfNull(data);
        throw new SerializationException("The asyncoperation data is not a query the own reader reads.");
    }

    /// <inheritdoc/>
    /// <remarks>Null: no value is an SDK argument collection; the caller reads the value itself.</remarks>
    public bool? EmptyArguments(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return null;
    }

    /// <inheritdoc/>
    /// <remarks>Null: no value is an SDK page.</remarks>
    public RecordChanges? CopyChanges(object value) => null;

    /// <summary>The chain <paramref name="request"/> is registered with, or null.</summary>
    private static ModelChain? RegisteredChain(Request request)
    {
        lock (Registry) return Registry.TryGetValue(request, out var chain) ? chain : null;
    }

    /// <summary>Registers <paramref name="request"/> with <paramref name="chain"/>; again with the same chain changes nothing.</summary>
    /// <exception cref="InvalidOperationException">The request is registered with another chain (today's text).</exception>
    private static void Register(Request request, ModelChain chain)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (Registry)
        {
            if (Registry.TryGetValue(request, out var existing))
            {
                if (!ReferenceEquals(existing, chain))
                    throw new InvalidOperationException($"The request '{request.Name}' is already registered with another mirror.");
                return;
            }
            Registry.Add(request, chain);
        }
    }
}

/// <summary>
/// The chain handle of the model edge (S.2i3c2, Decision 3): it holds no twin, only the records the chain read as images
/// (<see cref="ModelChainEdge.ImageAsync"/>), weak.
/// </summary>
internal sealed class ModelChain : IChainMirror
{
    private readonly ConditionalWeakTable<Record, object> _images = new();

    /// <summary>Notes <paramref name="image"/> as a record this chain read as an image.</summary>
    public void AddImage(Record image) => _images.AddOrUpdate(image, image);

    /// <summary>True when <paramref name="value"/> is a record this chain read as an image.</summary>
    public bool IsImage(object value) => value is Record record && _images.TryGetValue(record, out _);
}

/// <summary>The entry of a run on the model edge (S.2i3c2, Decision 3): the model request itself.</summary>
internal sealed class ModelChainEntry(Request request) : IChainEntry
{
    /// <summary>The model request the run starts from.</summary>
    public Request Request { get; } = request;

    /// <inheritdoc/>
    public string Name => Request.Name!;
}

/// <summary>
/// The bulk twins of the model edge (S.2i3c2, Decision 3): the targets are the model values themselves, so a value several targets
/// share is one instance already; the singles run on a request chain of their own, and the reads and writes do nothing.
/// </summary>
internal sealed class ModelBulkTwins : IBulkTwins
{
    /// <inheritdoc/>
    public ModelRequestChain Chain { get; } = new() { Handle = new ModelChain() };

    /// <inheritdoc/>
    public void ReadIn(int index)
    {
    }

    /// <inheritdoc/>
    public void WriteOut(int index)
    {
    }

    /// <inheritdoc/>
    public void ReadAllIn()
    {
    }
}
