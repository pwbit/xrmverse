using Xrmd.Abstractions;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Pipeline.Webhooks;

namespace Xrmd.Pipeline.Sandbox;

/// <summary>
/// The SDK side of an execution chain for the pipeline (S.2i3b2a, Decision 2): what the engine does with the twins of its chain, other
/// than its request and response, through the chain's handle.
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
}
