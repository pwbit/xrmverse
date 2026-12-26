using System.Reflection;
using System.Runtime.Loader;
using Xrmd.Core.Errors;
using Xrmd.Plugins;

namespace Xrmd.Pipeline.Native;

/// <summary>
/// Reads and loads native plug-in assemblies (S.4a, Decision 9), a singleton. The kind of each assembly version is read once from its
/// metadata (<see cref="NativeAssemblyReader"/>) and kept; a native assembly runs in a collectible load context of its own per
/// assembly id, loaded from its bytes, that shares the server's <c>Xrmd.Plugins</c> and gives every other reference to the default
/// context. A version that differs from the loaded one replaces it and unloads the older context (with no wait: a run that still
/// uses it keeps it alive). An assembly that is not native, or that the registration rules refuse (it references the Microsoft SDK,
/// or another major version of <c>Xrmd.Plugins</c>), is never loaded. Nothing slow runs under the loader's lock.
/// </summary>
public sealed class NativePluginLoader
{
    private readonly object _gate = new();
    private readonly Dictionary<(Guid Id, long Version), NativeAssemblyInfo?> _infos = new();
    private readonly Dictionary<Guid, Loaded> _loaded = new();

    private sealed record Loaded(long Version, NativePluginLoadContext Context, Assembly Assembly);

    /// <summary>
    /// What the metadata of assembly <paramref name="assemblyId"/> at <paramref name="version"/> says (null: the content is not a .NET
    /// assembly); <paramref name="content"/> is read only when this version was not read yet. A native assembly the rules accept is
    /// also loaded then, so its content is read once (when <see cref="ReadInfoAsync"/> read this version first, nothing is loaded here
    /// and <see cref="ResolveAsync"/> loads it). A load that fails does not fail this call: <see cref="ResolveAsync"/> tries the load
    /// again and throws, on every run.
    /// </summary>
    public Task<NativeAssemblyInfo?> InfoAsync(Guid assemblyId, long version, Func<CancellationToken, Task<byte[]>> content,
        CancellationToken ct) =>
        InfoAsync(assemblyId, version, content, load: true, ct);

    /// <summary>
    /// What the metadata of assembly <paramref name="assemblyId"/> at <paramref name="version"/> says (null: the content is not a .NET
    /// assembly), from the same per-version cache as <see cref="InfoAsync"/>, but never loaded: only the metadata is read
    /// (<see cref="NativeAssemblyReader"/>, within its budget). <paramref name="content"/> is read only when this version was not read
    /// yet; a later <see cref="ResolveAsync"/> reads it again to load the assembly.
    /// </summary>
    public Task<NativeAssemblyInfo?> ReadInfoAsync(Guid assemblyId, long version, Func<CancellationToken, Task<byte[]>> content,
        CancellationToken ct) =>
        InfoAsync(assemblyId, version, content, load: false, ct);

    private async Task<NativeAssemblyInfo?> InfoAsync(Guid assemblyId, long version, Func<CancellationToken, Task<byte[]>> content,
        bool load, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        lock (_gate)
            if (_infos.TryGetValue((assemblyId, version), out var known)) return known;
        var bytes = await content(ct);
        var info = Remember(assemblyId, version, bytes);
        if (load && Problem(info) is null)
        {
            try
            {
                Load(assemblyId, version, bytes);
            }
            catch (Exception)
            {
                // The metadata reads but the runtime refuses the image (a reference assembly, for one): the kind is still native.
            }
        }

        return info;
    }

    /// <summary>
    /// The plug-in type <paramref name="typeName"/> of native assembly <paramref name="assemblyId"/> at <paramref name="version"/>, loaded
    /// from <paramref name="content"/> (read only when this version is not loaded yet).
    /// </summary>
    /// <exception cref="XrmdFaultException">400: the assembly is not native or the registration rules refuse it.</exception>
    /// <exception cref="InvalidOperationException">The assembly has no such plug-in type.</exception>
    public async Task<Type> ResolveAsync(Guid assemblyId, long version, string typeName, Func<CancellationToken, Task<byte[]>> content,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(typeName);
        ArgumentNullException.ThrowIfNull(content);
        Assembly? assembly;
        lock (_gate)
            assembly = _loaded.TryGetValue(assemblyId, out var loaded) && loaded.Version == version ? loaded.Assembly : null;
        if (assembly is null)
        {
            var bytes = await content(ct);
            var info = Remember(assemblyId, version, bytes);
            if (Problem(info) is { } problem) throw new XrmdFaultException(ErrorCodes.InvalidArgument, problem, 400);
            assembly = Load(assemblyId, version, bytes);
        }

        var type = assembly.GetType(typeName, throwOnError: false);
        if (type is null || type.IsAbstract || !type.IsClass || !typeof(IXrmPlugin).IsAssignableFrom(type))
            throw new InvalidOperationException(
                $"Plug-in type '{typeName}' was not found in assembly '{assembly.GetName().Name}' or does not implement Xrmd.Plugins.IXrmPlugin.");
        return type;
    }

    /// <summary>Why <paramref name="info"/> may not be loaded, or null when it may.</summary>
    private static string? Problem(NativeAssemblyInfo? info) =>
        info is not { IsNative: true }
            ? "The assembly content is not a native plug-in assembly."
            : NativePluginRules.AssemblyProblem(info, NativePluginRules.HostVersion);

    private NativeAssemblyInfo? Remember(Guid assemblyId, long version, byte[] bytes)
    {
        var info = NativeAssemblyReader.Read(bytes);
        lock (_gate)
        {
            foreach (var key in _infos.Keys.Where(k => k.Id == assemblyId && k.Version != version).ToList()) _infos.Remove(key);
            _infos[(assemblyId, version)] = info;
        }

        return info;
    }

    private Assembly Load(Guid assemblyId, long version, byte[] bytes)
    {
        lock (_gate)
            if (_loaded.TryGetValue(assemblyId, out var current) && current.Version == version) return current.Assembly;

        // Loaded outside the lock; a load of the same version that won the race is kept and this one is unloaded.
        var context = new NativePluginLoadContext($"xrmd-native-{assemblyId:N}-{version}");
        Assembly assembly;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            assembly = context.LoadFromStream(stream);
        }
        catch
        {
            context.Unload();
            throw;
        }

        NativePluginLoadContext? unload;
        lock (_gate)
        {
            if (_loaded.TryGetValue(assemblyId, out var current) && current.Version == version)
            {
                unload = context;
                assembly = current.Assembly;
            }
            else
            {
                unload = current?.Context;
                _loaded[assemblyId] = new Loaded(version, context, assembly);
            }
        }

        unload?.Unload();
        return assembly;
    }
}

/// <summary>
/// The collectible load context of one native plug-in assembly version (S.4a, Decision 9): <c>Xrmd.Plugins</c> is the server's own,
/// a Microsoft SDK assembly is never loaded, and every other reference resolves in the default context (the framework).
/// </summary>
internal sealed class NativePluginLoadContext(string name) : AssemblyLoadContext(name, isCollectible: true)
{
    /// <inheritdoc />
    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (string.Equals(assemblyName.Name, NativeAssemblyReader.PluginsAssemblyName, StringComparison.OrdinalIgnoreCase))
            return typeof(IXrmPlugin).Assembly;
        if (NativeAssemblyReader.MicrosoftSdkAssemblies.Contains(assemblyName.Name, StringComparer.OrdinalIgnoreCase))
            throw new FileNotFoundException($"A native plug-in cannot load '{assemblyName.Name}'.", assemblyName.Name);
        return null;
    }
}
