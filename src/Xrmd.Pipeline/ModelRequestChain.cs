using Xrmd.Abstractions;

namespace Xrmd.Pipeline;

/// <summary>
/// S.2e4c2 (plan amendment of Task 2): an opaque handle for several model requests a server caller runs one after another through
/// <see cref="PipelineExecutor.ExecuteModelAsync"/> (<see cref="InvocationContext.Chain"/>), such as the Creates and the AddToQueue of an
/// incoming email's import. Requests run on the same chain share one SDK mirror at the edge, so the steps see one instance for a reference
/// shared across those requests, as they did when the caller built one SDK object for them. A chain holds nothing else; it lives as long
/// as its caller keeps it and must not be shared between concurrent requests. It is needed as long as the pipeline adapts SDK plug-ins
/// and steps at its edge.
/// </summary>
public sealed class ModelRequestChain
{
    /// <summary>
    /// The chain's handle, opaque, made on first use by the chain's edge (S.2i3b3a, Decision 3): the SDK edge, or the model edge of an
    /// organization on the xrmverse SDK (S.2i3c2, Decision 3). A field, so the edge initialises it once.
    /// </summary>
    internal IChainMirror? Handle;
}
