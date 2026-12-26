using Xrmd.Pipeline.Registration;

namespace Xrmd.Pipeline.Native;

/// <summary>The kind of a plug-in assembly (S.4c, Decision 5).</summary>
public enum PluginAssemblyKind
{
    /// <summary>The content is not a .NET assembly, or cannot be read.</summary>
    Unknown = 0,

    /// <summary>A native plug-in assembly: it references <c>Xrmd.Plugins</c>.</summary>
    Native = 1,

    /// <summary>A .NET assembly that is not native: built on the Microsoft SDK.</summary>
    MicrosoftSdk = 2,
}

/// <summary>
/// The kind of each plug-in assembly (S.4c, Decision 5), from the loader's per-version cache, so the answer is the one the pipeline
/// routes steps by. Only the metadata is read (<see cref="NativePluginLoader.ReadInfoAsync"/>): a kind read never loads the assembly.
/// A singleton. Names no SDK type.
/// </summary>
public sealed class PluginAssemblyKinds(NativePluginLoader loader, StepRegistry registry)
{
    /// <summary>The kind of assembly <paramref name="assemblyId"/> at <paramref name="version"/>, its content read once per version.</summary>
    public Task<PluginAssemblyKind> KindAsync(Guid assemblyId, long version, CancellationToken ct) =>
        KindAsync(loader, assemblyId, version, c => registry.GetAssemblyContentAsync(assemblyId, c), ct);

    /// <summary>
    /// The kind of assembly <paramref name="assemblyId"/> at <paramref name="version"/> whose bytes <paramref name="content"/> reads:
    /// <see cref="PluginAssemblyKind.Native"/> or <see cref="PluginAssemblyKind.MicrosoftSdk"/>, and
    /// <see cref="PluginAssemblyKind.Unknown"/> when the content is not an assembly or reading it fails.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    internal static async Task<PluginAssemblyKind> KindAsync(NativePluginLoader loader, Guid assemblyId, long version,
        Func<CancellationToken, Task<byte[]>> content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(loader);
        ArgumentNullException.ThrowIfNull(content);
        NativeAssemblyInfo? info;
        try
        {
            info = await loader.ReadInfoAsync(assemblyId, version, content, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return PluginAssemblyKind.Unknown;
        }

        return info switch
        {
            null => PluginAssemblyKind.Unknown,
            { IsNative: true } => PluginAssemblyKind.Native,
            _ => PluginAssemblyKind.MicrosoftSdk,
        };
    }
}
