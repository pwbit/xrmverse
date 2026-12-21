using Xrmd.Abstractions.Sdk;

namespace Xrmd.Pipeline;

/// <summary>
/// The SDK side of <see cref="ModelRequestChain"/> (S.2i3b3a, Decision 3): its one mirror, made on first use in the chain's opaque
/// handle, and the chain over a mirror an edge already holds.
/// </summary>
public static class ModelRequestChainSdk
{
    /// <summary>The mirror the requests of <paramref name="chain"/> share at the SDK edge, made on first use.</summary>
    /// <exception cref="InvalidCastException">The chain's handle is not a mirror of this edge.</exception>
    internal static SdkMirror MirrorOf(ModelRequestChain chain) =>
        (SdkMirror)LazyInitializer.EnsureInitialized(ref chain.Handle, () => new SdkMirror());

    /// <summary>
    /// The chain of an edge that read its caller's SDK request into the model with <paramref name="mirror"/>: the model requests it
    /// derives from that request run on the caller's own objects (S.2f5b).
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="mirror"/> is null.</exception>
    public static ModelRequestChain Over(SdkMirror mirror)
    {
        ArgumentNullException.ThrowIfNull(mirror);
        return new ModelRequestChain { Handle = mirror };
    }
}
