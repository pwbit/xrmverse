namespace Xrmd.Pipeline.Sandbox;

/// <summary>
/// The SDK twins of the targets of a bulk fan-out on one request chain (S.2i3b3a, Decision 2), made by
/// <see cref="IChainEdge.BulkTwins"/>: a model value several targets share is one SDK value, so a step's in-place change to it reaches
/// every target that holds it. A target that is not a record has no twin, and the members do nothing for it.
/// </summary>
public interface IBulkTwins
{
    /// <summary>The request chain the singles run on.</summary>
    ModelRequestChain Chain { get; }

    /// <summary>
    /// Target <paramref name="index"/> read in again from its twin (a step of an earlier single may have changed a value it shares).
    /// </summary>
    void ReadIn(int index);

    /// <summary>Target <paramref name="index"/> written out into its twin (the checks change it in place).</summary>
    void WriteOut(int index);

    /// <summary>Every target read in from its twin, so each holds what its twin holds after the last single.</summary>
    void ReadAllIn();
}
