using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;
using Xrmd.Abstractions;

namespace Xrmd.Host;

/// <summary>
/// Loads the Microsoft SDK adapters by path (S.2i3c1, Decision 5): the host does not reference their assembly, which ships next to
/// <c>Xrmd.Host.dll</c>. One entry per folder: every host of a process that runs from the same folder shares it.
/// </summary>
internal static class SdkAdaptersLoader
{
    /// <summary>The file name of the adapters' assembly.</summary>
    public const string FileName = "Xrmd.Sdk.Adapters.dll";

    private static readonly ConcurrentDictionary<string, ISdkAdapters> Loaded = new(StringComparer.Ordinal);

    /// <summary>The refusal of a host whose adapters at <paramref name="path"/> are missing or cannot be loaded.</summary>
    public static string MissingMessage(string path) =>
        $"This host cannot start: its SDK adapters ({path}) are missing or cannot be loaded. Reinstall xrmverse: the server image ships them next to Xrmd.Host.dll.";

    /// <summary>
    /// The adapters' entry of <paramref name="folder"/>. A missing or unreadable assembly throws
    /// <see cref="SdkAdaptersMissingException"/>: a missing file, or a <see cref="BadImageFormatException"/>,
    /// <see cref="FileLoadException"/> or <see cref="FileNotFoundException"/> (a file removed after the existence check) of the load.
    /// </summary>
    /// <remarks>
    /// An assembly that names no entry throws <see cref="InvalidOperationException"/>: a build fault, not a refusal: it escapes the host
    /// with its stack trace.
    /// </remarks>
    public static ISdkAdapters Load(string folder)
    {
        var path = Path.GetFullPath(Path.Combine(folder, FileName));
        if (Loaded.TryGetValue(path, out var cached)) return cached;
        if (!File.Exists(path)) throw new SdkAdaptersMissingException(MissingMessage(path));
        Assembly assembly;
        try
        {
            assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
        }
        catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or FileNotFoundException)
        {
            throw new SdkAdaptersMissingException(MissingMessage(path), ex);
        }
        // Loading by path needs these two reflection calls: the entry the assembly names, and its instance.
        var entry = assembly.GetCustomAttribute<SdkAdaptersEntryAttribute>()?.Entry;
        if (entry is null || !typeof(ISdkAdapters).IsAssignableFrom(entry))
            throw new InvalidOperationException($"{path} names no SDK adapters entry.");
        return Loaded.GetOrAdd(path, _ => (ISdkAdapters)Activator.CreateInstance(entry)!);
    }
}

/// <summary>The host's SDK adapters are missing or cannot be loaded (S.2i3c1, Decision 5).</summary>
internal sealed class SdkAdaptersMissingException(string message, Exception? inner = null) : Exception(message, inner);
