using Xrmd.Abstractions.Sdk;

namespace Xrmd.Pipeline;

/// <summary>The SDK side of <see cref="ModelRequestChain"/>: its one mirror, made on first use.</summary>
public sealed partial class ModelRequestChain
{
    private SdkMirror? _mirror;

    /// <summary>The mirror the requests of this chain share at the SDK edge.</summary>
    internal SdkMirror Mirror => LazyInitializer.EnsureInitialized(ref _mirror);

    /// <summary>
    /// The chain of an edge that read its caller's SDK request into the model with <paramref name="mirror"/>: the model requests it
    /// derives from that request run on the caller's own objects (S.2f5b).
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="mirror"/> is null.</exception>
    public static ModelRequestChain Over(SdkMirror mirror)
    {
        ArgumentNullException.ThrowIfNull(mirror);
        return new ModelRequestChain { _mirror = mirror };
    }
}
