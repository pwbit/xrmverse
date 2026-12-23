using Xrmd.Abstractions;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Webhooks;

namespace Xrmd.Pipeline.Sandbox;

/// <summary>
/// What the engine does on the SDK side of its chain, through the chain's handle and the entry's handle: its twins, held levels, the
/// core call, the answers and the response (S.2i3b2a, Decision 2), the crossing and the parent's view (S.2i3b2b2, Decision 3); and, by
/// value, the SDK fallbacks of the job data and the two helpers of the workflow arguments and the delta page (S.2i3b3b, Decision 2).
/// Implemented by the SDK edge, or the model edge of an organization on the xrmverse SDK (S.2i3c2, Decision 3).
/// </summary>
public interface IChainEdge
{
    /// <summary>True when <paramref name="model"/> has a twin in <paramref name="chain"/>.</summary>
    bool HasTwin(IChainMirror chain, object model);

    /// <summary>Writes <paramref name="model"/> out into its twin in <paramref name="chain"/>.</summary>
    void WriteOut(IChainMirror chain, object model);

    /// <summary>True when the twin of <paramref name="model"/> in <paramref name="chain"/> is a plain one (no subclass of its own).</summary>
    bool IsPlainTwin(IChainMirror chain, object model);

    /// <summary>The type name a refusal text gives <paramref name="value"/>: the name of its twin in <paramref name="chain"/>, else of its type.</summary>
    string TypeName(IChainMirror chain, object value);

    /// <summary>
    /// Before <paramref name="context"/> is serialized whole: each level of its chain whose request the core holds is first read from
    /// that request.
    /// </summary>
    void SyncHeld(IChainMirror chain, StepContext context);

    /// <summary>
    /// The record <paramref name="record"/> as an image, read by <paramref name="core"/> and converted once into
    /// <paramref name="chain"/>; null when it does not exist.
    /// </summary>
    Task<Record?> ImageAsync(IChainMirror chain, IPipelineCore core, RecordReference record, string[]? attributes, DataSession session,
        CancellationToken ct);

    /// <summary>
    /// The image of <paramref name="attributes"/> (null: all of them) projected from the twin of <paramref name="image"/> in
    /// <paramref name="chain"/>, read in as a model record.
    /// </summary>
    /// <exception cref="InvalidOperationException"><paramref name="image"/> has no twin in <paramref name="chain"/>.</exception>
    Record ProjectImage(IChainMirror chain, Record image, string[]? attributes);

    /// <summary>
    /// Posts the remote context of the view <paramref name="chain"/> lends for <paramref name="context"/> to
    /// <paramref name="endpoint"/>: the webhook's fallback for a context the model set does not carry.
    /// </summary>
    Task SendWebhookAsync(IChainMirror chain, WebhookEndpoint endpoint, StepContext context, string organizationName, CancellationToken ct);

    /// <summary>
    /// Registers the level of <paramref name="request"/> as one whose twin the core holds (S.2i3b2b1, Decision 2): a lend or a
    /// serialization of it reads the twin first. False when the level is already registered (a nested request on its caller's own
    /// collection shares the caller's level), else true: the caller then owns the registration.
    /// </summary>
    /// <exception cref="InvalidOperationException"><paramref name="request"/> has no twin in <paramref name="chain"/>.</exception>
    bool HoldLevel(IChainMirror chain, Request request);

    /// <summary>
    /// The end of a held level (S.2i3b2b1, Decision 2): removes its registration when <paramref name="owned"/>, then reads the twin of
    /// <paramref name="request"/> back into it once.
    /// </summary>
    /// <exception cref="InvalidOperationException"><paramref name="request"/> has no twin in <paramref name="chain"/>.</exception>
    void ReleaseLevel(IChainMirror chain, Request request, bool owned);

    /// <summary>
    /// The core's answer to <paramref name="request"/> (S.2i3b2b1, Decision 2), paired in <paramref name="chain"/> with today's typed
    /// twin; an answer the core built of its own is written out once. Returns the model answer.
    /// </summary>
    Task<Response> CoreAsync(IChainMirror chain, IPipelineCore core, Request request, CoreCall call, CancellationToken ct);

    /// <summary>
    /// The answer of a custom action's stage 30 (S.2i3b2b1, Decision 3): a response named <paramref name="message"/> with no
    /// results, held in <paramref name="chain"/> as an unread shell of today's typed twin.
    /// </summary>
    Response CustomActionResponse(IChainMirror chain, string message);

    /// <summary>
    /// The answer of <c>ExecuteWorkflow</c> (S.2i3b2b1, Decision 3): its <c>Id</c> result <paramref name="id"/>, held in
    /// <paramref name="chain"/> as an unread shell of today's typed twin.
    /// </summary>
    Response ExecuteWorkflowResponse(IChainMirror chain, Guid id);

    /// <summary>
    /// The answer of an Upsert on a standard table (S.2i3b2b1, Decision 3): whether it created the record and the record
    /// (<paramref name="table"/>, <paramref name="id"/>), held in <paramref name="chain"/> as an unread shell of today's typed twin.
    /// </summary>
    Response UpsertResponse(IChainMirror chain, bool created, string table, Guid id);

    /// <summary>
    /// The answer of a bulk message on a standard table (S.2i3b2b1, Decision 3), built from the twins of the answers
    /// <paramref name="singles"/> of its inner executions, in target order, and held in <paramref name="chain"/> as an unread shell
    /// of today's typed twin.
    /// </summary>
    /// <exception cref="InvalidOperationException">A single answer has no twin in <paramref name="chain"/>.</exception>
    Response BulkResponse(IChainMirror chain, string message, IReadOnlyList<Response?> singles);

    /// <summary>True while <paramref name="response"/> is an unread shell in <paramref name="chain"/> (S.2i3b2b1, Decision 4).</summary>
    bool IsUnread(IChainMirror chain, Response response);

    /// <summary>
    /// Reads the twin of <paramref name="response"/> in <paramref name="chain"/> into it (S.2i3b2b1, Decision 4): an unread shell is
    /// filled. Returns the model response.
    /// </summary>
    /// <exception cref="InvalidOperationException"><paramref name="response"/> has no twin in <paramref name="chain"/>.</exception>
    Response ReadIn(IChainMirror chain, Response response);

    /// <summary>
    /// Brings the outputs <paramref name="outputs"/> of a custom API to the declared response properties of <paramref name="api"/>
    /// (S.2i3b2b1, Decision 4), through their twin in <paramref name="chain"/>; the keys it removes are added to
    /// <paramref name="dropped"/>.
    /// </summary>
    void CompleteCustomApi(IChainMirror chain, CustomApiDefinition api, ParameterBag outputs, ISet<string> dropped);

    /// <summary>
    /// Before the results of <paramref name="response"/> are refilled from <paramref name="outputs"/> (S.2i3b2b1, Decision 4): each
    /// output whose value is the model twin of the value the steps' view holds for the same key gives that instance to the result
    /// slot <paramref name="resultKey"/> of the key in the twin of the response, so the write that follows keeps it.
    /// </summary>
    /// <exception cref="InvalidOperationException"><paramref name="response"/> has no twin in <paramref name="chain"/>.</exception>
    void KeepResultInstances(IChainMirror chain, Response response, ParameterBag outputs, Func<string, string> resultKey);

    /// <summary>The id a Create answered with, read on the twin of <paramref name="response"/> (S.2i3b2b1, Decision 4); null when none.</summary>
    /// <exception cref="InvalidOperationException"><paramref name="response"/> has no twin in <paramref name="chain"/>.</exception>
    Guid? CreatedId(IChainMirror chain, Response response);

    /// <summary>
    /// The id of the record an Upsert answered with, read on the twin of <paramref name="response"/> (S.2i3b2b1, Decision 4); null when
    /// none.
    /// </summary>
    /// <exception cref="InvalidOperationException"><paramref name="response"/> has no twin in <paramref name="chain"/>.</exception>
    Guid? UpsertedId(IChainMirror chain, Response response);

    /// <summary>
    /// The ids a CreateMultiple answered with, read on the twin of <paramref name="response"/> (S.2i3b2b1, Decision 4); null for a null
    /// response or any other answer.
    /// </summary>
    /// <exception cref="InvalidOperationException"><paramref name="response"/> has no twin in <paramref name="chain"/>.</exception>
    Guid[]? CreatedIds(IChainMirror chain, Response? response);

    /// <summary>A new chain handle (S.2i3b2b2, Decision 3): the mirror of a chain that starts at this entry.</summary>
    IChainMirror NewChain();

    /// <summary>
    /// Before a call made by a running plug-in or workflow (S.2i3b2b2, Decision 3): when the view of <paramref name="parent"/> in
    /// <paramref name="chain"/> is running, reads it back into the model and returns true; else false, and nothing is read.
    /// </summary>
    /// <exception cref="InvalidCastException"><paramref name="chain"/> is not a chain of this edge.</exception>
    bool EnterParent(IChainMirror chain, StepContext parent);

    /// <summary>
    /// After that call, also when it fails (S.2i3b2b2, Decision 3): writes the model of <paramref name="parent"/> into its view in
    /// <paramref name="chain"/> again, a level the core holds first read from its request.
    /// </summary>
    /// <exception cref="InvalidCastException"><paramref name="chain"/> is not a chain of this edge.</exception>
    void LeaveParent(IChainMirror chain, StepContext parent);

    /// <summary>
    /// The model request of <paramref name="entry"/> in <paramref name="chain"/> (S.2i3b2b2, Decision 3): the request that crossed
    /// already, else the entry's request read in; the audit action marked on the entry's request is marked on the model request.
    /// </summary>
    /// <exception cref="InvalidCastException"><paramref name="entry"/> is not an entry of this edge.</exception>
    Request CrossIn(IChainMirror chain, IChainEntry entry);

    /// <summary>
    /// Binds <paramref name="model"/>, the model request of <paramref name="entry"/>, to <paramref name="chain"/> (S.2i3b2b2, Decision 3):
    /// it is registered with the chain, and its parameters are paired with those of the entry's request, or share the bag already
    /// paired with them.
    /// </summary>
    /// <exception cref="InvalidCastException"><paramref name="entry"/> is not an entry of this edge.</exception>
    void Bind(IChainMirror chain, IChainEntry entry, Request model);

    /// <summary>
    /// The entry of the Update a <c>SetState</c> <paramref name="entry"/> runs as (S.2i3b2b2, Decision 4): <c>statecode</c> and
    /// <c>statuscode</c> of its <c>EntityMoniker</c> (no <c>statuscode</c> for a <c>Status</c> of -1), audited as Set State.
    /// </summary>
    /// <exception cref="Xrmd.Core.Errors.XrmdFaultException">400 when a parameter is missing or of another type.</exception>
    /// <exception cref="InvalidCastException"><paramref name="entry"/> is not an entry of this edge.</exception>
    IChainEntry SetStateUpdate(IChainEntry entry);

    /// <summary>
    /// The answer of a <c>SetState</c> (S.2i3b2b2, Decision 4), held in <paramref name="chain"/> as an unread shell of today's typed
    /// twin.
    /// </summary>
    /// <exception cref="InvalidCastException"><paramref name="chain"/> is not a chain of this edge.</exception>
    Response SetStateResponse(IChainMirror chain);

    /// <summary>
    /// The entry of the request <paramref name="nested"/> the core issues (S.2i3b2b2, Decision 6): its twin in <paramref name="chain"/>,
    /// else <paramref name="nested"/> written out; the crossing reads it in again.
    /// </summary>
    /// <exception cref="InvalidCastException"><paramref name="chain"/> is not a chain of this edge.</exception>
    IChainEntry NestedEntry(IChainMirror chain, Request nested);

    /// <summary>
    /// The entry of the inner execution <paramref name="inner"/> of a merge run (S.2i3b2b2, Decision 6): today's typed request of its
    /// message with its <c>RequestId</c>, each parameter the value's twin in <paramref name="chain"/>, else the value written out. An
    /// Upsert's copy of its Target without a twin (<paramref name="upsertTarget"/> set) first gets the twin of a copy of that Target's
    /// twin. Neither <paramref name="inner"/> nor its bag is paired: the crossing reads the request in.
    /// </summary>
    /// <exception cref="InvalidOperationException">A message other than Create, Update or Upsert, or an Upsert Target whose twin is
    /// missing or lacks a key of the copy (a server bug).</exception>
    /// <exception cref="InvalidCastException"><paramref name="chain"/> is not a chain of this edge.</exception>
    IChainEntry InnerEntry(IChainMirror chain, Request inner, Record? upsertTarget);

    /// <summary>
    /// The chain and the entry of the model request <paramref name="request"/> at the model entry (S.2i3b2b2, Decision 6): the chain is
    /// the invocation's, else that of its request chain, else the one the request is registered with, else a new one; the request is
    /// registered with it, and the entry's crossing gives the request itself.
    /// </summary>
    /// <exception cref="InvalidOperationException">The request is already registered with a different chain.</exception>
    /// <exception cref="InvalidCastException">The invocation's chain is not a chain of this edge.</exception>
    (IChainMirror Chain, IChainEntry Entry) ModelEntry(Request request, InvocationContext invocation);

    /// <summary>
    /// The twins of the targets of the model door's elastic bulk fan-out (S.2i3b3a, Decision 2): SDK twins of
    /// <paramref name="targets"/> in a mirror of their own, made once, in which one model value held by several targets is one SDK
    /// object in every slot that holds it, and the request chain over that mirror the singles run on.
    /// </summary>
    IBulkTwins BulkTwins(IReadOnlyList<object?> targets);

    /// <summary>
    /// The model door's answer (S.2i3b3a, Decision 2): <paramref name="response"/>, the model entry's answer to
    /// <paramref name="request"/>, read in when it is an unread shell, with the chain the model entry registered the request with; any
    /// other response is returned as it is.
    /// </summary>
    Response ReadAnswer(Request request, Response response);

    /// <summary>
    /// The <c>asyncoperation.data</c> of the step context <paramref name="context"/> and its parent chain when the model set cannot
    /// carry it whole (S.2i3b3b, Decision 2): the plug-in view <paramref name="chain"/> lends for it, serialized, so every value is the SDK
    /// instance the steps of the chain see (an early-bound entity keeps its type).
    /// </summary>
    /// <exception cref="System.Runtime.Serialization.SerializationException">A value is not a known data contract, or its type is outside
    /// the allowed types.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> or <paramref name="chain"/> is null.</exception>
    /// <exception cref="InvalidCastException"><paramref name="chain"/> is not a chain of this edge.</exception>
    string SerializeStep(IChainMirror chain, StepContext context);

    /// <summary>
    /// A step job's <c>asyncoperation.data</c> <paramref name="data"/> the own reader does not read, read into the model (S.2i3b3b,
    /// Decision 2): the values of the result are the twins in <paramref name="chain"/> of the deserialized SDK instances, so the plug-in's
    /// view holds those very instances.
    /// </summary>
    /// <exception cref="System.Runtime.Serialization.SerializationException">The payload is not a valid context, names a type outside the
    /// allowed types, or is not well-formed XML.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="data"/> or <paramref name="chain"/> is null.</exception>
    /// <exception cref="InvalidCastException"><paramref name="chain"/> is not a chain of this edge.</exception>
    RemoteContext DeserializeStep(IChainMirror chain, string data);

    /// <summary>
    /// The <c>asyncoperation.data</c> of a BulkDetectDuplicates job (S.2i3b3b, Decision 2): the query <paramref name="query"/> of
    /// <paramref name="request"/>, written from the caller's own query when the request's chain holds it, else from the model query, by
    /// the own writer or the SDK serializer fallback.
    /// </summary>
    /// <exception cref="System.Runtime.Serialization.SerializationException">A value of the query is outside the allowed types.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> or <paramref name="query"/> is null.</exception>
    string SerializeJobQuery(Request request, QueryDefinition query);

    /// <summary>
    /// A query job's <c>asyncoperation.data</c> <paramref name="data"/> the own reader does not read, read into the model (S.2i3b3b,
    /// Decision 2).
    /// </summary>
    /// <exception cref="System.Runtime.Serialization.SerializationException">The payload is not a query, names a type outside the allowed
    /// types, or is not well-formed XML.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="data"/> is null.</exception>
    QueryDefinition DeserializeJobQuery(string data);

    /// <summary>
    /// Whether <paramref name="value"/>, a request parameter the model request carries as it is, is an argument collection of the SDK
    /// without an argument (S.2i3b3b, Decision 2): true or false for an SDK argument collection, which is no enumerable; null for any
    /// other value, which the caller then reads itself.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    bool? EmptyArguments(object value);

    /// <summary>
    /// The page of a RetrieveEntityChanges answer that a step left as an SDK page with no model twin, copied into a new
    /// <see cref="RecordChanges"/> item by item with the members the Web API's delta writes (S.2i3b3b, Decision 2); null for any value
    /// that is not an SDK page.
    /// </summary>
    /// <exception cref="InvalidOperationException">An SDK page whose <c>Changes</c> is null, which is not read as an empty page.</exception>
    RecordChanges? CopyChanges(object value);
}
