using Xrmd.Abstractions;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Webhooks;

namespace Xrmd.Pipeline.Sandbox;

/// <summary>
/// The SDK side of an execution chain for the pipeline (S.2i3b2a, Decision 2): what the engine does with the SDK side of its chain,
/// through the chain's handle.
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
}
