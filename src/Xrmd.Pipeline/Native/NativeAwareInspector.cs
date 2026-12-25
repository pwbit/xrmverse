using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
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
    /// For a native assembly: the references other than <c>Xrmd.Plugins</c> that the default load context cannot resolve by name
    /// (the server binds <c>Xrmd.Plugins</c> to its own copy). The names are read from the metadata; the assembly is not loaded.
    /// </remarks>
    public IReadOnlyList<string> MissingReferences(byte[] content) =>
        Native(content) is null ? SdkSide.MissingReferences(content) : NativeMissingReferences(content);

    private static NativeAssemblyInfo? Native(byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return NativeAssemblyReader.Read(content) is { IsNative: true } info ? info : null;
    }

    private static List<string> NativeMissingReferences(byte[] content)
    {
        var names = new List<string>();
        using (var pe = new PEReader(new MemoryStream(content, writable: false)))
        {
            var reader = pe.GetMetadataReader();
            foreach (var handle in reader.AssemblyReferences)
            {
                var name = reader.GetString(reader.GetAssemblyReference(handle).Name);
                if (!string.Equals(name, NativeAssemblyReader.PluginsAssemblyName, StringComparison.OrdinalIgnoreCase)) names.Add(name);
            }
        }

        var missing = new List<string>();
        foreach (var name in names)
        {
            try
            {
                AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(name));
            }
            catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException or ArgumentException)
            {
                missing.Add(name);
            }
        }

        return missing;
    }
}
