using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Xrmd.Abstractions.Sdk;
using Xrmd.Pipeline.Registration;

namespace Xrmd.Pipeline.Native;

/// <summary>What <see cref="NativeAssemblyReader.Read"/> reads from an assembly's metadata (S.4a, Decision 7).</summary>
/// <param name="Name">The assembly's simple name.</param>
/// <param name="IsNative">Whether the assembly references <c>Xrmd.Plugins</c>: a native plug-in assembly.</param>
/// <param name="PluginsVersion">The version of the <c>Xrmd.Plugins</c> reference; null when there is none.</param>
/// <param name="MicrosoftSdkReferences">The names of the Microsoft SDK assemblies the assembly references, in metadata order.</param>
/// <param name="PluginTypes">
/// Full names (nested types <c>Outer+Inner</c>) of the public, non-abstract, non-generic classes that implement
/// <c>Xrmd.Plugins.IXrmPlugin</c> and have a public parameterless constructor.
/// </param>
/// <param name="TypesWithoutConstructor">The classes that qualify as <paramref name="PluginTypes"/> but for the constructor.</param>
public sealed record NativeAssemblyInfo(
    string Name,
    bool IsNative,
    Version? PluginsVersion,
    IReadOnlyList<string> MicrosoftSdkReferences,
    IReadOnlyList<string> PluginTypes,
    IReadOnlyList<string> TypesWithoutConstructor);

/// <summary>
/// Tells a native plug-in assembly (built on <c>Xrmd.Plugins</c>) from any other one and lists its plug-in types (S.4a, Decision 7).
/// Reads the metadata tables only: nothing is loaded and none of the assembly's code runs. Its walks from one type, through its
/// enclosing types or through its base classes defined in the assembly, pass at most <see cref="AssemblyTypeWalk.MaxTypes"/> types;
/// an assembly with a longer walk, or a cyclic one, from any of its types (<see cref="AssemblyTypeWalk.IsBounded"/>), is read as
/// no assembly. Names are read through <see cref="AssemblyTypeWalk.TypeNames"/> (S.4b, Decision 9): each name once, within a
/// budget proportional to the size of the metadata; an assembly whose names take more than the budget is read as no assembly.
/// </summary>
public static class NativeAssemblyReader
{
    /// <summary>The simple name of the native plug-in API's assembly.</summary>
    public const string PluginsAssemblyName = "Xrmd.Plugins";

    private const string PluginInterfaceNamespace = "Xrmd.Plugins";
    private const string PluginInterfaceName = "IXrmPlugin";

    /// <summary>The Microsoft SDK assemblies a native plug-in assembly may not reference: the host's one list of them.</summary>
    internal static IReadOnlyList<string> MicrosoftSdkAssemblies => SdkModes.AssemblyNames;

    /// <summary>The kind and the plug-in types of the assembly in <paramref name="content"/>; null when it is not a .NET assembly.</summary>
    public static NativeAssemblyInfo? Read(byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        try
        {
            using var pe = new PEReader(new MemoryStream(content, writable: false));
            if (!pe.HasMetadata) return null;
            return Read(pe.GetMetadataReader());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// <see cref="Read(byte[])"/> over the metadata of an image already open; null when it is not an assembly or its type tables
    /// cannot be read, including when one of its type walks is not bounded (<see cref="AssemblyTypeWalk.IsBounded"/>; S.4b,
    /// Decision 9: the walk bounds every type and every form of a base class defined in the assembly) and when its names take
    /// more than the budget of <see cref="AssemblyTypeWalk.TypeNames"/>.
    /// </summary>
    internal static NativeAssemblyInfo? Read(MetadataReader reader)
    {
        try
        {
            return reader.IsAssembly && AssemblyTypeWalk.IsBounded(reader) ? ReadAssembly(reader) : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static NativeAssemblyInfo ReadAssembly(MetadataReader reader) => ReadAssembly(reader, new AssemblyTypeWalk.TypeNames(reader));

    /// <summary>The kind and the plug-in types of an assembly whose type walks are bounded, with the names read through <paramref name="names"/>.</summary>
    internal static NativeAssemblyInfo ReadAssembly(MetadataReader reader, AssemblyTypeWalk.TypeNames names)
    {
        // (S.4b, Decision 9) Each name is decoded once and every name read or built is charged to one budget.
        AssemblyReferenceHandle? plugins = null;
        Version? pluginsVersion = null;
        var sdk = new List<string>();
        foreach (var handle in reader.AssemblyReferences)
        {
            var reference = reader.GetAssemblyReference(handle);
            var name = names.Name(reference.Name);
            if (plugins is null && string.Equals(name, PluginsAssemblyName, StringComparison.OrdinalIgnoreCase))
            {
                plugins = handle;
                pluginsVersion = reference.Version;
            }
            else if (MicrosoftSdkAssemblies.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                sdk.Add(name);
            }
        }

        var types = new List<string>();
        var withoutConstructor = new List<string>();
        if (plugins is { } scope)
        {
            var implements = new Dictionary<TypeDefinitionHandle, (bool Implements, int Depth)>();
            foreach (var handle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(handle);
                var attributes = type.Attributes;
                if ((attributes & TypeAttributes.Interface) != 0 || (attributes & TypeAttributes.Abstract) != 0) continue;
                if (type.GetGenericParameters().Count > 0 || !IsVisible(reader, type)) continue;
                if (!Implements(reader, handle, scope, implements)) continue;
                (HasPublicParameterlessConstructor(reader, type) ? types : withoutConstructor).Add(names.FullName(handle));
            }
        }

        var definition = reader.GetAssemblyDefinition();
        return new NativeAssemblyInfo(names.Name(definition.Name), plugins is not null, pluginsVersion, sdk, types,
            withoutConstructor);
    }

    /// <summary>The refusal of a walk longer than <see cref="AssemblyTypeWalk.MaxTypes"/> or that comes back to a type it passed.</summary>
    private static BadImageFormatException UnreadableTypes() => new("The type tables of the assembly cannot be read.");

    /// <summary>
    /// Whether the type, or a base class defined in this assembly, implements <c>Xrmd.Plugins.IXrmPlugin</c> of the
    /// <c>Xrmd.Plugins</c> reference. A base class of another assembly ends the walk. The walk is iterative and its results are
    /// kept in <paramref name="known"/> (with the number of types each one walked), so each type is walked once, and each
    /// interface is compared with the plug-in interface's short names without decoding its own; a walk over
    /// <see cref="AssemblyTypeWalk.MaxTypes"/> types, or a cyclic one, throws.
    /// </summary>
    private static bool Implements(MetadataReader reader, TypeDefinitionHandle handle, AssemblyReferenceHandle scope,
        Dictionary<TypeDefinitionHandle, (bool Implements, int Depth)> known)
    {
        var path = new List<TypeDefinitionHandle>();
        var current = handle;
        (bool Implements, int Depth) end;
        while (true)
        {
            if (known.TryGetValue(current, out end)) break;
            if (path.Contains(current) || path.Count == AssemblyTypeWalk.MaxTypes) throw UnreadableTypes();
            path.Add(current);
            var definition = reader.GetTypeDefinition(current);
            if (ImplementsDirectly(reader, definition, scope))
            {
                end = (true, 0);
                break;
            }

            if (definition.BaseType.Kind != HandleKind.TypeDefinition)
            {
                end = (false, 0);
                break;
            }

            current = (TypeDefinitionHandle)definition.BaseType;
        }

        if (path.Count + end.Depth > AssemblyTypeWalk.MaxTypes) throw UnreadableTypes();
        for (var i = 0; i < path.Count; i++) known[path[i]] = (end.Implements, path.Count - i + end.Depth);
        return end.Implements;
    }

    private static bool ImplementsDirectly(MetadataReader reader, TypeDefinition definition, AssemblyReferenceHandle scope)
    {
        foreach (var implementation in definition.GetInterfaceImplementations())
        {
            var @interface = reader.GetInterfaceImplementation(implementation).Interface;
            if (@interface.Kind != HandleKind.TypeReference) continue;
            var reference = reader.GetTypeReference((TypeReferenceHandle)@interface);
            if (reference.ResolutionScope.Kind == HandleKind.AssemblyReference
                && (AssemblyReferenceHandle)reference.ResolutionScope == scope
                && reader.StringComparer.Equals(reference.Namespace, PluginInterfaceNamespace)
                && reader.StringComparer.Equals(reference.Name, PluginInterfaceName))
                return true;
        }

        return false;
    }

    private static bool HasPublicParameterlessConstructor(MetadataReader reader, TypeDefinition type)
    {
        foreach (var handle in type.GetMethods())
        {
            var method = reader.GetMethodDefinition(handle);
            var attributes = method.Attributes;
            if ((attributes & MethodAttributes.Static) != 0 || (attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public) continue;
            if (!reader.StringComparer.Equals(method.Name, ".ctor")) continue;
            var signature = reader.GetBlobReader(method.Signature);
            var header = signature.ReadSignatureHeader();
            if (header.IsGeneric) signature.ReadCompressedInteger();
            if (signature.ReadCompressedInteger() == 0) return true;
        }

        return false;
    }

    /// <summary>Whether the type and every type that encloses it are public; throws on a nesting over <see cref="AssemblyTypeWalk.MaxTypes"/> types.</summary>
    private static bool IsVisible(MetadataReader reader, TypeDefinition type)
    {
        for (var depth = 1; ; depth++)
        {
            if (depth > AssemblyTypeWalk.MaxTypes) throw UnreadableTypes();
            var visibility = type.Attributes & TypeAttributes.VisibilityMask;
            if (visibility == TypeAttributes.Public) return true;
            if (visibility != TypeAttributes.NestedPublic) return false;
            var declaring = type.GetDeclaringType();
            if (declaring.IsNil) return false;
            type = reader.GetTypeDefinition(declaring);
        }
    }
}
