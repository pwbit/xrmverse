using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Xrmd.Abstractions.Sdk;
using Xrmd.Pipeline.Registration;

namespace Xrmd.Pipeline.Native;

/// <summary>
/// The inspector of both kinds of organization (S.4a, Decision 8): it answers for a native plug-in assembly from its metadata and
/// passes every other content, unchanged, to the inspector of the organization's kind (<see cref="SdkSide"/>).
/// </summary>
public sealed class NativeAwareInspector(IPluginAssemblyInspector sdkSide) : IPluginAssemblyInspector
{
    /// <summary>The inspector of the organization's kind, which answers for every content that is not native.</summary>
    public IPluginAssemblyInspector SdkSide { get; } = sdkSide ?? throw new ArgumentNullException(nameof(sdkSide));

    /// <inheritdoc />
    public bool IsPluginType(byte[] content, string typeName) =>
        Native(content) is { } info ? info.PluginTypes.Contains(typeName, StringComparer.Ordinal) : SdkSide.IsPluginType(content, typeName);

    /// <inheritdoc />
    public bool IsWorkflowActivityType(byte[] content, string typeName) =>
        Native(content) is null && SdkSide.IsWorkflowActivityType(content, typeName);

    /// <inheritdoc />
    /// <remarks>
    /// For a native assembly: the references other than <c>Xrmd.Plugins</c> that the host does not have (the server binds
    /// <c>Xrmd.Plugins</c> to its own copy; a name of the Microsoft SDK is always missing). The names are read from the metadata;
    /// neither the assembly nor its references are loaded.
    /// </remarks>
    public IReadOnlyList<string> MissingReferences(byte[] content) =>
        Native(content) is null ? SdkSide.MissingReferences(content) : NativeMissingReferences(content);

    private static NativeAssemblyInfo? Native(byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return NativeAssemblyReader.Read(content) is { IsNative: true } info ? info : null;
    }

    /// <summary>
    /// The references of a native assembly, other than <c>Xrmd.Plugins</c>, that the host does not have, in metadata order (S.4b,
    /// Decision 3a). Nothing is loaded: a name is present when it is one of the host's trusted platform assemblies or a file
    /// <c>&lt;name&gt;.dll</c> beside the host; a name of the Microsoft SDK is always missing. Each name is decoded and looked
    /// up once, whatever the number of rows that share it, within the budget of <see cref="AssemblyTypeWalk.TypeNames"/>.
    /// </summary>
    /// <exception cref="BadImageFormatException">The names take more than the budget.</exception>
    private static List<string> NativeMissingReferences(byte[] content)
    {
        using var pe = new PEReader(new MemoryStream(content, writable: false));
        var reader = pe.GetMetadataReader();
        return NativeMissingReferences(reader, new AssemblyTypeWalk.TypeNames(reader));
    }

    /// <summary><see cref="NativeMissingReferences(byte[])"/> with the names read through <paramref name="names"/>.</summary>
    internal static List<string> NativeMissingReferences(MetadataReader reader, AssemblyTypeWalk.TypeNames names)
    {
        var rows = new List<int>();
        foreach (var handle in reader.AssemblyReferences) rows.Add(names.Number(reader.GetAssemblyReference(handle).Name));

        var platform = PlatformAssemblies();
        var answers = new Dictionary<int, bool>();
        var missing = new List<string>();
        foreach (var number in rows)
        {
            if (!answers.TryGetValue(number, out var isMissing))
            {
                var name = names.Text(number);
                isMissing = !string.Equals(name, NativeAssemblyReader.PluginsAssemblyName, StringComparison.OrdinalIgnoreCase)
                            && (SdkModes.AssemblyNames.Contains(name, StringComparer.OrdinalIgnoreCase)
                                || !(platform.Contains(name) || BesideTheHost(name)));
                answers[number] = isMissing;
            }

            if (isMissing) missing.Add(names.Text(number));
        }

        return missing;
    }

    /// <summary>The simple names of the host's trusted platform assemblies (their file names without <c>.dll</c>).</summary>
    private static HashSet<string> PlatformAssemblies()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string list)
            foreach (var path in list.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) names.Add(Path.GetFileNameWithoutExtension(path));
        return names;
    }

    /// <summary>Whether a file <c>&lt;name&gt;.dll</c> is in the host's folder; false for a name that is not a plain file name.</summary>
    private static bool BesideTheHost(string name) =>
        name.Length > 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && name is not "." and not ".."
        && File.Exists(Path.Combine(AppContext.BaseDirectory, name + ".dll"));
}
