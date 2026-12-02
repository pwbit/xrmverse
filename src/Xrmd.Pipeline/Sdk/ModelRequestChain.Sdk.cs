using Xrmd.Abstractions.Sdk;

namespace Xrmd.Pipeline;

/// <summary>The SDK side of <see cref="ModelRequestChain"/>: its one mirror, made on first use.</summary>
public sealed partial class ModelRequestChain
{
    private SdkMirror? _mirror;

    /// <summary>The mirror the requests of this chain share at the SDK edge.</summary>
    internal SdkMirror Mirror => LazyInitializer.EnsureInitialized(ref _mirror);
}
