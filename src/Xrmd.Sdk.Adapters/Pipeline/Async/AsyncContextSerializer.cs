using System.Runtime.Serialization;
using System.Text;
using System.Xml;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions.Sdk;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Serialization;
using Xrmd.Pipeline.Serialization;

namespace Xrmd.Pipeline.Async;

/// <summary>
/// The <c>asyncoperation.data</c> payload: the execution context as a <see cref="RemoteExecutionContext"/> written with a
/// <see cref="DataContractSerializer"/> and the SDK's <see cref="KnownTypesResolver"/> (as Dataverse does), restricted to
/// the <see cref="SdkTypeAllowlist"/> on write and on read. A value the own model set carries (see
/// <see cref="SdkRemoteContext.ModelCanCarry(RemoteExecutionContext)"/>) is written and read by the own serializers
/// (<see cref="ContextXml"/>, <see cref="QueryXml"/>, byte-identical to the SDK output); anything else, and a payload whose
/// content the own reader does not know, goes through the SDK serializers below. The model paths of a step job's and a query job's
/// data are <see cref="AsyncJobData"/>'s; the members here it reaches through the chain's edge are its SDK fallbacks (S.2i3b3b,
/// Decision 3).
/// </summary>
public static class AsyncContextSerializer
{
    private static readonly DataContractSerializer Serializer = new(typeof(RemoteExecutionContext),
        new DataContractSerializerSettings { DataContractResolver = new SdkTypeAllowlistResolver() });

    private static readonly DataContractSerializer QuerySerializer = new(typeof(QueryBase),
        new DataContractSerializerSettings { DataContractResolver = new SdkTypeAllowlistResolver() });

    /// <summary>
    /// A deep copy of <paramref name="context"/> (and its parent chain) as a <see cref="RemoteExecutionContext"/>; the
    /// parameter collections and images are copied entry by entry, so later changes to the source do not show.
    /// </summary>
    public static RemoteExecutionContext ToRemote(IPluginExecutionContext context)
    {
        var remote = new RemoteExecutionContext
        {
            Stage = context.Stage,
            Mode = context.Mode,
            MessageName = context.MessageName,
            PrimaryEntityName = context.PrimaryEntityName,
            PrimaryEntityId = context.PrimaryEntityId,
            SecondaryEntityName = context.SecondaryEntityName,
            RequestId = context.RequestId,
            UserId = context.UserId,
            InitiatingUserId = context.InitiatingUserId,
            BusinessUnitId = context.BusinessUnitId,
            OrganizationId = context.OrganizationId,
            OrganizationName = context.OrganizationName,
            CorrelationId = context.CorrelationId,
            Depth = context.Depth,
            IsExecutingOffline = context.IsExecutingOffline,
            IsOfflinePlayback = context.IsOfflinePlayback,
            IsolationMode = context.IsolationMode,
            IsInTransaction = context.IsInTransaction,
            OperationId = context.OperationId,
            OperationCreatedOn = context.OperationCreatedOn,
            OwningExtension = context.OwningExtension,
            ParentContext = context.ParentContext is null ? null : ToRemote(context.ParentContext),
        };
        if (context is IPluginExecutionContext2 c2)
        {
            remote.UserAzureActiveDirectoryObjectId = c2.UserAzureActiveDirectoryObjectId;
            remote.InitiatingUserAzureActiveDirectoryObjectId = c2.InitiatingUserAzureActiveDirectoryObjectId;
        }
        if (context is XrmdPluginExecutionContext x) remote.InitiatingUserAgent = x.InitiatingUserAgent;

        foreach (var (key, value) in context.InputParameters) remote.InputParameters[key] = value;
        foreach (var (key, value) in context.OutputParameters) remote.OutputParameters[key] = value;
        foreach (var (key, value) in context.SharedVariables) remote.SharedVariables[key] = value;
        foreach (var (key, value) in context.PreEntityImages) remote.PreEntityImages[key] = value;
        foreach (var (key, value) in context.PostEntityImages) remote.PostEntityImages[key] = value;
        return remote;
    }

    /// <summary>The XML of <paramref name="context"/>.</summary>
    /// <exception cref="SerializationException">A value (e.g. a shared variable) is not a known data contract, or its type is
    /// outside the <see cref="SdkTypeAllowlist"/>.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    public static string Serialize(RemoteExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return SdkRemoteContext.ModelCanCarry(context) ? ContextXml.Write(context.ToModel()) : SerializeWithSdk(context);
    }

    /// <summary>
    /// The XML of a model context: <see cref="ContextXml"/> when <see cref="ModelSet.CanCarry(RemoteContext)"/>, else the SDK
    /// serializer on <c>ToSdk()</c> (which rebuilds plain SDK types; a caller holding the plug-in view of the context uses
    /// <see cref="AsyncJobData.WriteStep"/>).
    /// </summary>
    /// <exception cref="SerializationException">A value is not a known data contract, or its type is outside the
    /// <see cref="SdkTypeAllowlist"/>.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    internal static string Serialize(RemoteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ModelSet.CanCarry(context) ? ContextXml.Write(context) : SerializeWithSdk(context.ToSdk());
    }

    /// <summary>
    /// The SDK fallback of <see cref="AsyncJobData.WriteStep"/> (S.2i3b3b, Decision 3): the <c>asyncoperation.data</c> of a step context
    /// and its parent chain the model set does not carry whole (a value of a type the model does not know, or a value whose SDK twin in
    /// <paramref name="mirror"/> is not plain: an early-bound entity, a value read with extension data), as the plug-in view of today
    /// writes it. The view <paramref name="mirror"/> lends is serialized as before (<see cref="ToRemote"/>,
    /// <see cref="Serialize(RemoteExecutionContext)"/>): every value is then the SDK instance the steps of the chain see, never a
    /// rebuilt plain one.
    /// </summary>
    /// <remarks>The caller makes sure no level of the chain is held by the core (<see cref="Sandbox.IChainEdge.SyncHeld"/>), so the model is
    /// current.</remarks>
    /// <exception cref="SerializationException">A value is not a known data contract, or its type is outside the
    /// <see cref="SdkTypeAllowlist"/>.</exception>
    internal static string SerializeView(StepContext context, SdkMirror mirror)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(mirror);
        var view = PluginContextAdapter.Lend(context, mirror);
        try
        {
            return Serialize(ToRemote(view));
        }
        finally
        {
            PluginContextAdapter.Return(view, mirror);
        }
    }

    [ThreadStatic]
    private static long _sdkFallbacks;

    /// <summary>
    /// How many times a serializer of the SDK (the fallback of this class; the webhook JSON fallback is not counted) has run on the calling thread; lets tests prove a warm-up reaches it.
    /// Per thread, so tests running in parallel cannot disturb each other's reading.
    /// </summary>
    internal static long SdkFallbackCount => _sdkFallbacks;

    /// <summary>
    /// A round trip through the SDK serializers (the fallback path) of a value outside the own model set. It completes the SDK's
    /// lazy known-types initialization, which the own serializers never trigger.
    /// </summary>
    internal static void WarmUpSdk()
    {
        var context = new RemoteExecutionContext { MessageName = "Create" };
        context.SharedVariables["warmup"] = new BooleanManagedProperty(true);
        context.InputParameters["Target"] = new Entity("none") { ["value"] = new OptionSetValue(0) };
        DeserializeWithSdk(SerializeWithSdk(context));
    }

    private static string SerializeWithSdk(RemoteExecutionContext context)
    {
        _sdkFallbacks++;
        var text = new StringBuilder();
        using (var writer = XmlWriter.Create(text, new XmlWriterSettings { OmitXmlDeclaration = true }))
            Serializer.WriteObject(writer, context);
        return text.ToString();
    }

    /// <summary>Reads a payload written by <see cref="Serialize"/>.</summary>
    /// <exception cref="SerializationException">The payload is not a valid context, or names a type outside the
    /// <see cref="SdkTypeAllowlist"/>, or is not well-formed XML (a <see cref="SerializationException"/> with the
    /// <see cref="XmlException"/> as inner exception).</exception>
    public static RemoteExecutionContext Deserialize(string xml)
    {
        ArgumentNullException.ThrowIfNull(xml);
        return ContextXml.TryRead(xml, out var model) ? model!.ToSdk() : DeserializeWithSdk(xml);
    }

    /// <summary>
    /// Reads a payload written by <see cref="Serialize(RemoteExecutionContext)"/> into the model: <see cref="ContextXml.TryRead"/>, else
    /// the SDK reader and <c>ToModel()</c>.
    /// </summary>
    /// <exception cref="SerializationException">As <see cref="Deserialize"/>.</exception>
    internal static RemoteContext DeserializeModel(string xml)
    {
        ArgumentNullException.ThrowIfNull(xml);
        return ContextXml.TryRead(xml, out var model) ? model! : DeserializeWithSdk(xml).ToModel();
    }

    /// <summary>
    /// The SDK fallback of <see cref="AsyncJobData.ReadStep"/> (S.2i3b3b, Decision 3), for a job about to run whose payload the own
    /// reader does not read: the SDK reader, and the values of the result are the twins in <paramref name="mirror"/> of the deserialized
    /// SDK instances, so the plug-in's view holds those very instances (with any extension data they were read with), as when it was
    /// given the deserialized context.
    /// </summary>
    /// <exception cref="SerializationException">As <see cref="Deserialize"/>.</exception>
    internal static RemoteContext DeserializeModelWithSdk(string xml, SdkMirror mirror)
    {
        ArgumentNullException.ThrowIfNull(xml);
        ArgumentNullException.ThrowIfNull(mirror);
        return DeserializeWithSdk(xml).ToModel(mirror);
    }

    private static RemoteExecutionContext DeserializeWithSdk(string xml)
    {
        _sdkFallbacks++;
        using var reader = XmlReader.Create(new StringReader(xml),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return Serializer.ReadObject(reader) as RemoteExecutionContext
               ?? throw new SerializationException("The asyncoperation data is not an execution context.");
    }

    /// <summary>
    /// The XML of the query of a system job (the <c>asyncoperation.data</c> of a bulk duplicate detection, plan 2.15 ruling D15):
    /// a <see cref="QueryExpression"/>, <see cref="QueryByAttribute"/> or <see cref="FetchExpression"/>, written like a context.
    /// </summary>
    /// <exception cref="SerializationException">A value of the query is outside the <see cref="SdkTypeAllowlist"/>.</exception>
    public static string SerializeQuery(QueryBase query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return SdkRemoteContext.ModelCanCarry(query) ? QueryXml.Write(query.ToModel()) : SerializeQueryWithSdk(query);
    }

    /// <summary>
    /// The model form of <see cref="SerializeQuery(QueryBase)"/> (S.2e4b, Decision 5): the query of a model caller, written as its SDK
    /// form (<c>ToSdk()</c>) is, so the model writer or the SDK serializer fallback decide as for an SDK caller's query.
    /// </summary>
    /// <exception cref="SerializationException">As <see cref="SerializeQuery(QueryBase)"/>.</exception>
    public static string SerializeQuery(QueryDefinition query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return SerializeQuery(query.ToSdk());
    }

    /// <summary>
    /// The <c>asyncoperation.data</c> of a BulkDetectDuplicates job (S.2i2b, Decision 3; the body of the core's former bridge, S.2e4b):
    /// when the request's chain mirror holds the SDK twin of <paramref name="query"/> (an SDK caller's own <see cref="QueryBase"/>), that
    /// twin written by <see cref="SerializeQuery(QueryBase)"/>, exactly today's call on the caller's object, so a query the model writer
    /// cannot carry is still written by the SDK serializer fallback, byte for byte; otherwise (a model caller) the model query through
    /// <see cref="SerializeQuery(QueryDefinition)"/>.
    /// </summary>
    /// <exception cref="SerializationException">As the serializer.</exception>
    internal static string SerializeJobQuery(Request request, QueryDefinition query)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(query);
        return SdkMirror.For(request) is { } mirror && mirror.TryGetSdk(query, out var twin) && twin is QueryBase sdk
            ? SerializeQuery(sdk)
            : SerializeQuery(query);
    }

    private static string SerializeQueryWithSdk(QueryBase query)
    {
        _sdkFallbacks++;
        var text = new StringBuilder();
        using (var writer = XmlWriter.Create(text, new XmlWriterSettings { OmitXmlDeclaration = true }))
            QuerySerializer.WriteObject(writer, query);
        return text.ToString();
    }

    /// <summary>Reads a query written by <see cref="SerializeQuery(QueryBase)"/>.</summary>
    /// <exception cref="SerializationException">The payload is not a query, or names a type outside the <see cref="SdkTypeAllowlist"/>,
    /// or is not well-formed XML (the <see cref="XmlException"/> is the inner exception).</exception>
    public static QueryBase DeserializeQuery(string xml)
    {
        ArgumentNullException.ThrowIfNull(xml);
        return QueryXml.TryRead(xml, out var model) ? model!.ToSdk() : DeserializeQueryWithSdk(xml);
    }

    /// <summary>
    /// The SDK fallback of <see cref="AsyncJobData.ReadJobQuery"/> (S.2i3b3b, Decision 3): a query written by
    /// <see cref="SerializeQuery(QueryBase)"/> that the own reader does not read, read by the SDK reader into the model
    /// (<c>ToModel()</c>), with the fallback count of <see cref="DeserializeQuery"/>.
    /// </summary>
    /// <exception cref="SerializationException">As <see cref="DeserializeQuery"/>.</exception>
    internal static QueryDefinition DeserializeQueryDefinitionWithSdk(string xml)
    {
        ArgumentNullException.ThrowIfNull(xml);
        return DeserializeQueryWithSdk(xml).ToModel();
    }

    private static QueryBase DeserializeQueryWithSdk(string xml)
    {
        _sdkFallbacks++;
        using var reader = XmlReader.Create(new StringReader(xml),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return QuerySerializer.ReadObject(reader) as QueryBase
               ?? throw new SerializationException("The asyncoperation data is not a query.");
    }
}
