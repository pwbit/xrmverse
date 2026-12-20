namespace Xrmd.Abstractions;

/// <summary>
/// The SDK twins of an execution chain, opaque to the model (S.2i3b1, Decision 2): the model carries it from one invocation to the
/// next and never reads it; only the SDK edge does, through its one implementation.
/// </summary>
public interface IChainMirror;
