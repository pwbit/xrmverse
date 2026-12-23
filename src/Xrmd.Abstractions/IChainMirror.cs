namespace Xrmd.Abstractions;

/// <summary>
/// The SDK twins of an execution chain, opaque to the model (S.2i3b1, Decision 2): the model carries it from one invocation to the
/// next and never reads it; only the chain's edge does: the SDK edge, or the model edge of an organization on the xrmverse SDK
/// (S.2i3c2, Decision 3).
/// </summary>
public interface IChainMirror;
