namespace Xrmd.Pipeline.Sandbox;

/// <summary>
/// The request a run starts from before it crosses into the model (S.2i3b2b2, Decision 2), read by the model only for its message
/// name, which the run's preamble reads. The chain's edge (<see cref="IChainEdge"/>) reads the request and crosses it in.
/// </summary>
public interface IChainEntry
{
    /// <summary>The name of the message the run starts from.</summary>
    string Name { get; }
}
