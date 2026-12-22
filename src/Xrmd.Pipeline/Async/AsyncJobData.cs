using Xrmd.Abstractions;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Serialization;
using Xrmd.Pipeline.Sandbox;

namespace Xrmd.Pipeline.Async;

/// <summary>
/// The <c>asyncoperation.data</c> of a step job and of a query job (S.2i3b3b, Decision 3), written and read by the own serializers
/// (<see cref="ContextXml"/>, <see cref="QueryXml"/>); the SDK fallbacks, for what the model does not carry or read, are the chain
/// edge's (<see cref="IChainEdge.SerializeStep"/>, <see cref="IChainEdge.DeserializeStep"/>, <see cref="IChainEdge.DeserializeJobQuery"/>).
/// </summary>
internal static class AsyncJobData
{
    /// <summary>
    /// The <c>asyncoperation.data</c> of a step context and its parent chain, as the plug-in view of today writes it. The model context
    /// (<see cref="StepContext.ToRemote"/>) is written by <see cref="ContextXml"/> when the model set carries it and no value of it has
    /// an SDK twin in <paramref name="chain"/> that is not plain (<see cref="IChainEdge.IsPlainTwin"/>: an early-bound entity, a value
    /// read with extension data). Otherwise <see cref="IChainEdge.SerializeStep"/> writes the view of the chain: every value is then the
    /// SDK instance the steps of the chain see, never a rebuilt plain one.
    /// </summary>
    /// <remarks>The caller makes sure no level of the chain is held by the core (<see cref="IChainEdge.SyncHeld"/>), so the model is
    /// current on both paths.</remarks>
    /// <exception cref="System.Runtime.Serialization.SerializationException">A value is not a known data contract, or its type is outside
    /// the allowed types.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="edge"/>, <paramref name="context"/> or <paramref name="chain"/> is null.</exception>
    internal static string WriteStep(IChainEdge edge, IChainMirror chain, StepContext context)
    {
        ArgumentNullException.ThrowIfNull(edge);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(chain);
        var remote = context.ToRemote();
        return ModelSet.CanCarry(remote, value => edge.IsPlainTwin(chain, value))
            ? ContextXml.Write(remote)
            : edge.SerializeStep(chain, context);
    }

    /// <summary>
    /// Reads a step job's <paramref name="data"/> for the job about to run, with the new chain it runs on (made on both paths):
    /// <see cref="ContextXml.TryRead"/>, else <see cref="IChainEdge.DeserializeStep"/>, whose values are the twins in that chain of the
    /// deserialized SDK instances, so the plug-in's view holds those very instances.
    /// </summary>
    /// <exception cref="System.Runtime.Serialization.SerializationException">The payload is not a valid context, names a type outside the
    /// allowed types, or is not well-formed XML.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="edge"/> or <paramref name="data"/> is null.</exception>
    internal static (RemoteContext Context, IChainMirror Chain) ReadStep(IChainEdge edge, string data)
    {
        ArgumentNullException.ThrowIfNull(edge);
        ArgumentNullException.ThrowIfNull(data);
        var chain = edge.NewChain();
        return (ContextXml.TryRead(data, out var model) ? model! : edge.DeserializeStep(chain, data), chain);
    }

    /// <summary>
    /// Reads a query job's <paramref name="data"/> into the model: <see cref="QueryXml.TryRead"/>, else
    /// <see cref="IChainEdge.DeserializeJobQuery"/>.
    /// </summary>
    /// <exception cref="System.Runtime.Serialization.SerializationException">The payload is not a query, names a type outside the allowed
    /// types, or is not well-formed XML.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="edge"/> or <paramref name="data"/> is null.</exception>
    internal static QueryDefinition ReadJobQuery(IChainEdge edge, string data)
    {
        ArgumentNullException.ThrowIfNull(edge);
        ArgumentNullException.ThrowIfNull(data);
        return QueryXml.TryRead(data, out var model) ? model! : edge.DeserializeJobQuery(data);
    }
}
