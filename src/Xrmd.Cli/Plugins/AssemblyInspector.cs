using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Xrmd.Abstractions.Sdk;

namespace Xrmd.Cli.Plugins;

/// <summary>What <see cref="AssemblyInspector.Inspect"/> reads from a plug-in assembly.</summary>
/// <param name="Name">Simple assembly name.</param>
/// <param name="Version">Assembly version.</param>
/// <param name="Culture"><c>neutral</c> or the culture name.</param>
/// <param name="PublicKeyToken">Lower-case hex public key token; empty for an unsigned assembly.</param>
/// <param name="PluginTypes">
/// Full names of the public, concrete classes that implement <c>Microsoft.Xrm.Sdk.IPlugin</c> or derive from
/// <c>System.Activities.CodeActivity</c> (custom workflow activities); of a native assembly, those that implement
/// <c>Xrmd.Plugins.IXrmPlugin</c> and have a public parameterless constructor (S.4a, Decision 12).
/// </param>
/// <param name="IsNative">Whether the assembly references <c>Xrmd.Plugins</c>: a native plug-in assembly (S.4a, Decision 12).</param>
public sealed record InspectedAssembly(string Name, Version Version, string Culture, string PublicKeyToken, IReadOnlyList<string> PluginTypes,
    bool IsNative = false);

/// <summary>
/// Reads the identity and the <c>IPlugin</c> types of an assembly with a <see cref="MetadataLoadContext"/>: nothing of it is
/// loaded into the default context and none of its code runs. References are resolved from the assembly's directory and the
/// runtime directory; <c>IPlugin</c> and <c>System.Activities.CodeActivity</c> are recognised by their full names, so the exact
/// version of the SDK assembly does not matter. When a reference cannot be resolved (the <c>System.Activities</c> of a custom
/// workflow activity, for example), the assembly is read from its metadata alone, as the server's check reads it.
/// A native plug-in assembly (one that references <c>Xrmd.Plugins</c>; S.4a, Decision 12) is read from its metadata alone, with
/// the server's rule: the classes that implement <c>Xrmd.Plugins.IXrmPlugin</c>, directly or through base classes of the same
/// assembly, and have a public parameterless constructor.
/// </summary>
public static class AssemblyInspector
{
    private const string PluginInterface = "Microsoft.Xrm.Sdk.IPlugin";
    private const string PluginInterfaceNamespace = "Microsoft.Xrm.Sdk";
    private const string PluginInterfaceName = "IPlugin";
    private const string CodeActivity = "System.Activities.CodeActivity";
    private const string PluginsAssembly = "Xrmd.Plugins";
    private const string NativeInterfaceNamespace = "Xrmd.Plugins";
    private const string NativeInterfaceName = "IXrmPlugin";

    /// <summary>
    /// The most types one walk of the metadata visits: through enclosing types, or through base classes defined in the assembly.
    /// A longer walk, or a cyclic one, makes the file unreadable, as on the server; every file is first checked with the server's
    /// walk (<see cref="AssemblyTypeWalk.IsBounded"/>; S.4b, Decision 9).
    /// </summary>
    internal const int MaxTypeDepth = AssemblyTypeWalk.MaxTypes;

    public static InspectedAssembly Inspect(string path) => Inspect(path, withSdk: true);

    /// <param name="path">The plug-in assembly.</param>
    /// <param name="withSdk">False leaves every <c>Microsoft.Xrm.Sdk.dll</c> out of the resolver paths (forces the metadata fallback; used by tests).</param>
    internal static InspectedAssembly Inspect(string path, bool withSdk) =>
        Inspect(path, withSdk, AppContext.BaseDirectory, SdkAssemblyResolver.Folder ?? SdkFolder.Resolve(null));

    /// <summary>The copies of <c>Microsoft.Xrm.Sdk.dll</c> the resolver may use: the CLI's own folder (tests), then the SDK folder.</summary>
    internal static IReadOnlyList<string> SdkCandidates(string appDirectory, string sdkFolder) =>
        new[] { appDirectory, sdkFolder }
            .Select(folder => Path.Combine(folder, "Microsoft.Xrm.Sdk.dll"))
            .Where(File.Exists)
            .ToList();

    /// <param name="path">The plug-in assembly.</param>
    /// <param name="withSdk">See <see cref="Inspect(string, bool)"/>.</param>
    /// <param name="appDirectory">The CLI's folder (<see cref="AppContext.BaseDirectory"/>).</param>
    /// <param name="sdkFolder">The SDK folder (<c>XRMD_SDK_DIR</c>, else <c>~/.xrmd/sdk</c>).</param>
    internal static InspectedAssembly Inspect(string path, bool withSdk, string appDirectory, string sdkFolder)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new CliException(ExitCodes.Usage, $"File '{full}' not found.");

        // In a single-file app the runtime assemblies are inside the bundle, so a MetadataLoadContext has no core assembly
        // to resolve: the assembly is then read from its metadata alone.
#pragma warning disable IL3000 // Location is empty in single-file apps; that is what is tested here.
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
#pragma warning restore IL3000
        if (string.IsNullOrEmpty(runtimeDir) || IsNativeFile(full)) return InspectByMetadata(full);
        if (HasUnboundedTypes(full))
            throw new CliException(ExitCodes.Usage, $"'{full}' is not a .NET assembly: {UnreadableTypes().Message}");

        var paths = new List<string>(Directory.GetFiles(Path.GetDirectoryName(full)!, "*.dll"));
        paths.AddRange(Directory.GetFiles(runtimeDir, "*.dll"));
        // The SDK assembly is usually not next to a plug-in: use the one installed in the SDK folder (or, in tests, the copy
        // next to the CLI). Without any copy, the metadata fallback below decides.
        paths.AddRange(SdkCandidates(appDirectory, sdkFolder));
        if (!paths.Contains(full, StringComparer.OrdinalIgnoreCase)) paths.Add(full);
        if (!withSdk) paths.RemoveAll(p => string.Equals(Path.GetFileName(p), "Microsoft.Xrm.Sdk.dll", StringComparison.OrdinalIgnoreCase));

        try
        {
            // (S.4b, Decision 9) The names of the file are read from its metadata once for all its types, within a budget.
            using var metadata = new FileMetadata(full);
            using var context = new MetadataLoadContext(new PathAssemblyResolver(paths.DistinctBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)),
                coreAssemblyName: CoreAssembly(metadata));
            var assembly = context.LoadFromAssemblyPath(full);
            var name = assembly.GetName();
            var token = name.GetPublicKeyToken();
            var types = new List<string>();
            foreach (var type in SafeTypes(assembly))
            {
                if (!type.IsClass || type.IsAbstract || type.IsGenericTypeDefinition || !type.IsVisible) continue;
                // A type of another module of the assembly has its row in that module: reflection names it (S.4b, Decision 9).
                if (ImplementsPlugin(type, metadata) || DerivesFromCodeActivity(type))
                    types.Add(metadata.Names is { } names && FileMetadata.IsOfManifest(type) ? names.ReflectionFullName(FileMetadata.Definition(type)) : type.FullName!);
            }

            types.Sort(StringComparer.Ordinal);
            return new InspectedAssembly(name.Name ?? Path.GetFileNameWithoutExtension(full), name.Version ?? new Version(0, 0, 0, 0),
                string.IsNullOrEmpty(name.CultureName) ? "neutral" : name.CultureName,
                token is { Length: > 0 } ? Convert.ToHexString(token).ToLowerInvariant() : "", types);
        }
        catch (FileNotFoundException ex)
        {
            // A type derives from a type of an assembly that is neither beside the file nor in the runtime or SDK folders (the
            // System.Activities of a custom workflow activity, for example): the metadata answers, as on the server. It reads the
            // manifest module only, so the file of a module, or an assembly of several modules, cannot be answered that way.
            var modules = ModuleFiles(full);
            if (modules.FirstOrDefault(m => !File.Exists(Path.Combine(Path.GetDirectoryName(full)!, m))) is { } missing)
                throw new CliException(ExitCodes.Usage, $"'{full}' cannot be read: its module '{missing}' is not beside it. Copy it next to the assembly.", ex);
            if (modules.Count > 0)
                throw new CliException(ExitCodes.Usage,
                    $"'{full}' cannot be read: an assembly its modules depend on is not beside it. Copy its dependencies next to it. {ex.Message}", ex);
            return InspectByMetadata(full);
        }
        catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or TypeLoadException or NotSupportedException
                                       or InvalidOperationException or ArgumentException)
        {
            throw new CliException(ExitCodes.Usage, $"'{full}' is not a .NET assembly: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// The same result as <see cref="Inspect(string, bool)"/> from the PE metadata only (no type loading): used where there
    /// is no runtime directory to resolve a core assembly from (single-file executables).
    /// </summary>
    internal static InspectedAssembly InspectByMetadata(string full)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(full));
            if (!pe.HasMetadata) throw new BadImageFormatException("no .NET metadata.");
            var reader = pe.GetMetadataReader();
            if (!AssemblyTypeWalk.IsBounded(reader)) throw UnreadableTypes();
            var definition = reader.GetAssemblyDefinition();
            var name = definition.GetAssemblyName();
            var token = name.GetPublicKeyToken();
            // (S.4b, Decision 9) Each name is decoded once and each full name built once, within a budget.
            var names = new AssemblyTypeWalk.TypeNames(reader);
            var plugins = PluginsReference(reader, names);
            // The base classes of the assembly, generic instantiations included, as the server's metadata check follows them.
            var baseClass = BaseClassesOnce(reader);
            var types = new List<string>();
            foreach (var handle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(handle);
                var attributes = type.Attributes;
                if ((attributes & TypeAttributes.Interface) != 0 || (attributes & TypeAttributes.Abstract) != 0) continue;
                if (type.GetGenericParameters().Count > 0 || !IsVisible(reader, type)) continue;
                var plugin = plugins is { } scope
                    ? ImplementsNative(reader, handle, scope) && HasPublicParameterlessConstructor(reader, type)
                    : Implements(reader, names, baseClass, handle, new HashSet<TypeDefinitionHandle>(), 1)
                      || DerivesFromCodeActivity(reader, names, baseClass, handle);
                if (plugin) types.Add(names.FullName(handle));
            }

            types.Sort(StringComparer.Ordinal);
            return new InspectedAssembly(name.Name ?? Path.GetFileNameWithoutExtension(full), name.Version ?? new Version(0, 0, 0, 0),
                string.IsNullOrEmpty(name.CultureName) ? "neutral" : name.CultureName,
                token is { Length: > 0 } ? Convert.ToHexString(token).ToLowerInvariant() : "", types, plugins is not null);
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentException)
        {
            throw new CliException(ExitCodes.Usage, $"'{full}' is not a .NET assembly: {ex.Message}", ex);
        }
    }

    /// <summary>The names of the module files the assembly's file table lists; empty for a single-module assembly or any other file.</summary>
    private static IReadOnlyList<string> ModuleFiles(string path)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(path));
            if (!pe.HasMetadata) return [];
            var reader = pe.GetMetadataReader();
            return [.. reader.AssemblyFiles.Select(reader.GetAssemblyFile).Where(f => f.ContainsMetadata).Select(f => reader.GetString(f.Name))];
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentException)
        {
            return [];
        }
    }

    /// <summary>Whether the file is a .NET assembly that references <c>Xrmd.Plugins</c>; false for any other file.</summary>
    private static bool IsNativeFile(string path)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(path));
            if (!pe.HasMetadata) return false;
            var reader = pe.GetMetadataReader();
            return reader.IsAssembly && PluginsReference(reader, new AssemblyTypeWalk.TypeNames(reader)) is not null;
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentException)
        {
            return false; // reported by the caller with the load error
        }
    }

    /// <summary>
    /// Whether the file is a .NET assembly one of whose type walks is not bounded (<see cref="AssemblyTypeWalk.IsBounded"/>); false
    /// for any other file, which the caller reads and reports.
    /// </summary>
    private static bool HasUnboundedTypes(string path)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(path));
            if (!pe.HasMetadata) return false;
            var reader = pe.GetMetadataReader();
            return reader.IsAssembly && !AssemblyTypeWalk.IsBounded(reader);
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentException)
        {
            return false; // reported by the caller with the load error
        }
    }

    /// <summary>The reference to <c>Xrmd.Plugins</c> (simple name, ignoring case); null when there is none.</summary>
    private static AssemblyReferenceHandle? PluginsReference(MetadataReader reader, AssemblyTypeWalk.TypeNames names)
    {
        foreach (var handle in reader.AssemblyReferences)
            if (string.Equals(names.Name(reader.GetAssemblyReference(handle).Name), PluginsAssembly, StringComparison.OrdinalIgnoreCase))
                return handle;
        return null;
    }

    /// <summary>
    /// Whether the type, or a base class defined in this assembly, implements <c>Xrmd.Plugins.IXrmPlugin</c> of the
    /// <c>Xrmd.Plugins</c> reference <paramref name="scope"/>; a base class of another assembly ends the walk. The walk is
    /// iterative; one over <see cref="MaxTypeDepth"/> types, or one that comes back to a type it passed, throws.
    /// </summary>
    private static bool ImplementsNative(MetadataReader reader, TypeDefinitionHandle handle, AssemblyReferenceHandle scope)
    {
        var path = new HashSet<TypeDefinitionHandle>();
        var current = handle;
        while (true)
        {
            if (!path.Add(current) || path.Count > MaxTypeDepth) throw UnreadableTypes();
            var definition = reader.GetTypeDefinition(current);
            foreach (var implementation in definition.GetInterfaceImplementations())
            {
                var @interface = reader.GetInterfaceImplementation(implementation).Interface;
                if (@interface.Kind != HandleKind.TypeReference) continue;
                var reference = reader.GetTypeReference((TypeReferenceHandle)@interface);
                if (reference.ResolutionScope.Kind == HandleKind.AssemblyReference
                    && (AssemblyReferenceHandle)reference.ResolutionScope == scope
                    && reader.StringComparer.Equals(reference.Namespace, NativeInterfaceNamespace)
                    && reader.StringComparer.Equals(reference.Name, NativeInterfaceName))
                    return true;
            }

            if (definition.BaseType.Kind != HandleKind.TypeDefinition) return false;
            current = (TypeDefinitionHandle)definition.BaseType;
        }
    }

    /// <summary>
    /// <see cref="AssemblyTypeWalk.BaseClasses(MetadataReader)"/> with each type's base class read once: the inspector walks from
    /// every type of the assembly, so the walks share their steps and the work stays within the budget of the reader.
    /// </summary>
    private static Func<TypeDefinitionHandle, TypeDefinitionHandle?> BaseClassesOnce(MetadataReader reader)
    {
        var read = AssemblyTypeWalk.BaseClasses(reader);
        var known = new Dictionary<TypeDefinitionHandle, TypeDefinitionHandle?>();
        return handle =>
        {
            if (known.TryGetValue(handle, out var baseClass)) return baseClass;
            baseClass = read(handle);
            known[handle] = baseClass;
            return baseClass;
        };
    }

    /// <summary>The refusal of a walk longer than <see cref="MaxTypeDepth"/> or that comes back to a type it passed.</summary>
    private static BadImageFormatException UnreadableTypes() => new("The type tables of the assembly cannot be read.");

    private static bool HasPublicParameterlessConstructor(MetadataReader reader, TypeDefinition type)
    {
        foreach (var handle in type.GetMethods())
        {
            var method = reader.GetMethodDefinition(handle);
            var attributes = method.Attributes;
            if ((attributes & MethodAttributes.Static) != 0 || (attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public) continue;
            if (!reader.StringComparer.Equals(method.Name, ".ctor")) continue;
            var signature = reader.GetBlobReader(method.Signature);
            if (signature.ReadSignatureHeader().IsGeneric) signature.ReadCompressedInteger();
            if (signature.ReadCompressedInteger() == 0) return true;
        }

        return false;
    }

    /// <summary>Whether the type and every type that encloses it are public; throws on a nesting over <see cref="MaxTypeDepth"/> types.</summary>
    private static bool IsVisible(MetadataReader reader, TypeDefinition type)
    {
        for (var depth = 1; ; depth++)
        {
            if (depth > MaxTypeDepth) throw UnreadableTypes();
            var visibility = type.Attributes & TypeAttributes.VisibilityMask;
            if (visibility == TypeAttributes.Public) return true;
            if (visibility != TypeAttributes.NestedPublic) return false;
            var declaring = type.GetDeclaringType();
            if (declaring.IsNil) return false;
            type = reader.GetTypeDefinition(declaring);
        }
    }

    /// <summary>
    /// The core assembly a plug-in references (<c>mscorlib</c> for .NET Framework builds, else <c>System.Private.CoreLib</c>);
    /// each reference name is decoded once (S.4b, Decision 9).
    /// </summary>
    /// <exception cref="BadImageFormatException">The names take more than the budget of <see cref="AssemblyTypeWalk.TypeNames"/>.</exception>
    private static string CoreAssembly(FileMetadata metadata)
    {
        if (metadata.Reader is not { } reader) return "System.Private.CoreLib"; // reported by the caller with the load error
        foreach (var handle in reader.AssemblyReferences)
        {
            var name = metadata.Names!.Name(reader.GetAssemblyReference(handle).Name);
            if (name is "mscorlib" or "System.Runtime" or "netstandard" or "System.Private.CoreLib") return name;
        }

        return "System.Private.CoreLib";
    }

    /// <summary>
    /// The metadata of the inspected file, read once for all its types (S.4b, Decision 9): its names through one
    /// <see cref="AssemblyTypeWalk.TypeNames"/>, and the type definitions by full name for <see cref="ImplementsPluginByMetadata"/>.
    /// <see cref="Reader"/> is null when the file has no metadata the reader can open (reported by the caller with the load error).
    /// </summary>
    private sealed class FileMetadata : IDisposable
    {
        private readonly PEReader? pe;
        // The last type definition of each full name (AssemblyTypeWalk.FullName), and, per number of a full name as reflection
        // writes it, the definition of that name.
        private Dictionary<string, TypeDefinitionHandle>? byFullName;
        private readonly Dictionary<int, TypeDefinitionHandle?> byReflectionName = [];
        private Func<TypeDefinitionHandle, TypeDefinitionHandle?>? baseClass;

        public FileMetadata(string path)
        {
            try
            {
                pe = new PEReader(File.OpenRead(path));
                if (!pe.HasMetadata) return;
                Reader = pe.GetMetadataReader();
                Names = new AssemblyTypeWalk.TypeNames(Reader);
            }
            catch (BadImageFormatException)
            {
                Reader = null;
                Names = null;
            }
        }

        public MetadataReader? Reader { get; }

        public AssemblyTypeWalk.TypeNames? Names { get; }

        /// <summary>The base classes of the file's types defined in the file (<see cref="AssemblyTypeWalk.BaseClasses"/>), read once.</summary>
        public Func<TypeDefinitionHandle, TypeDefinitionHandle?> BaseClass => baseClass ??= BaseClassesOnce(Reader!);

        /// <summary>The type definition of a type of the manifest module of the file's <see cref="MetadataLoadContext"/> assembly.</summary>
        public static TypeDefinitionHandle Definition(Type type) => MetadataTokens.TypeDefinitionHandle(type.MetadataToken & 0x00FFFFFF);

        /// <summary>
        /// Whether <paramref name="type"/> is defined in the manifest module, the one <see cref="Reader"/> reads; a type of another
        /// module of a multi-module assembly has its row in that module.
        /// </summary>
        public static bool IsOfManifest(Type type) => type.Module.Equals(type.Assembly.ManifestModule);

        /// <summary>
        /// The last type definition whose full name (<see cref="AssemblyTypeWalk.FullName(MetadataReader, TypeDefinition)"/>) is
        /// the full name of <paramref name="type"/> as reflection writes it; null when none is.
        /// </summary>
        public TypeDefinitionHandle? DefinitionNamedAs(Type type)
        {
            var names = Names!;
            // A type of another module is looked up by the name reflection gives it, as before (S.4b, Decision 9).
            if (!IsOfManifest(type)) return FullNames().TryGetValue(type.FullName!, out var named) ? named : null;
            var handle = Definition(type);
            var number = names.FullNumber(handle);
            if (byReflectionName.TryGetValue(number, out var known)) return known;
            TypeDefinitionHandle? found = FullNames().TryGetValue(names.ReflectionFullName(handle), out var start) ? start : null;
            byReflectionName[number] = found;
            return found;
        }

        /// <summary>The last type definition of each full name of the manifest module, built once.</summary>
        private Dictionary<string, TypeDefinitionHandle> FullNames()
        {
            var names = Names!;
            if (byFullName is null)
            {
                // Per full name, the last type that has it; each full name is built and hashed once.
                var last = new Dictionary<int, TypeDefinitionHandle>();
                foreach (var definition in Reader!.TypeDefinitions) last[names.FullNumber(definition)] = definition;
                byFullName = new Dictionary<string, TypeDefinitionHandle>(StringComparer.Ordinal);
                foreach (var (full, definition) in last)
                {
                    var text = names.FullText(full);
                    if (!byFullName.TryGetValue(text, out var other) || MetadataTokens.GetRowNumber(other) < MetadataTokens.GetRowNumber(definition))
                        byFullName[text] = definition;
                }
            }

            return byFullName;
        }

        public void Dispose() => pe?.Dispose();
    }

    private static IEnumerable<Type> SafeTypes(Assembly assembly)
    {
        try { return assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.OfType<Type>(); }
    }

    private static bool ImplementsPlugin(Type type, FileMetadata metadata)
    {
        try
        {
            return type.GetInterfaces().Any(i => i.FullName == PluginInterface);
        }
        catch (FileNotFoundException)
        {
            // A reference (typically Microsoft.Xrm.Sdk) cannot be resolved: decide from the names recorded in the metadata.
            return ImplementsPluginByMetadata(type, metadata);
        }
    }

    /// <summary>
    /// Reads the type definitions of the assembly directly, with the server's rule (S.4c, Decision 3c): a type implements
    /// <c>IPlugin</c> when it, or a base class that is defined in this assembly, lists an interface reference named
    /// <c>Microsoft.Xrm.Sdk.IPlugin</c> whose scope is an assembly reference named <c>Microsoft.Xrm.Sdk</c>. The base classes are
    /// the ones <see cref="AssemblyTypeWalk.BaseClasses"/> finds in the assembly, generic instantiations included, as the server's
    /// metadata check follows them; a base class in another assembly cannot be followed without resolving it.
    /// </summary>
    /// <remarks>
    /// <paramref name="metadata"/> is the metadata of the file <paramref name="type"/> was loaded from, read once for all its
    /// types (S.4b, Decision 9).
    /// </remarks>
    private static bool ImplementsPluginByMetadata(Type type, FileMetadata metadata) =>
        metadata.DefinitionNamedAs(type) is { } start
        && Implements(metadata.Reader!, metadata.Names!, metadata.BaseClass, start, new HashSet<TypeDefinitionHandle>(), 1);

    /// <summary>
    /// Whether the type implements <c>Microsoft.Xrm.Sdk.IPlugin</c> (see <see cref="ImplementsPluginByMetadata"/>);
    /// <paramref name="depth"/> counts the types of the walk, which throws past <see cref="MaxTypeDepth"/>.
    /// </summary>
    private static bool Implements(MetadataReader reader, AssemblyTypeWalk.TypeNames names,
        Func<TypeDefinitionHandle, TypeDefinitionHandle?> baseClass, TypeDefinitionHandle handle, HashSet<TypeDefinitionHandle> seen, int depth)
    {
        if (depth > MaxTypeDepth) throw UnreadableTypes();
        if (!seen.Add(handle)) return false;
        var definition = reader.GetTypeDefinition(handle);
        foreach (var implementation in definition.GetInterfaceImplementations())
        {
            var @interface = reader.GetInterfaceImplementation(implementation).Interface;
            if (@interface.Kind != HandleKind.TypeReference) continue;
            var reference = reader.GetTypeReference((TypeReferenceHandle)@interface);
            if (reference.ResolutionScope.Kind != HandleKind.AssemblyReference) continue;
            var scope = reader.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope);
            if (string.Equals(names.Name(scope.Name), SdkAssembly, StringComparison.Ordinal)
                && IsPluginInterface(names.Name(reference.Namespace), names.Name(reference.Name)))
                return true;
        }

        return baseClass(handle) is { } next && Implements(reader, names, baseClass, next, seen, depth + 1);
    }

    /// <summary>
    /// Whether the namespace is <c>Microsoft.Xrm.Sdk</c> and the name <c>IPlugin</c>, each compared on its own as the server's
    /// metadata check compares them: a namespace and a name that only join into that full name do not count.
    /// </summary>
    private static bool IsPluginInterface(string ns, string name) =>
        string.Equals(ns, PluginInterfaceNamespace, StringComparison.Ordinal)
        && string.Equals(name, PluginInterfaceName, StringComparison.Ordinal);

    /// <summary>The simple name of the Microsoft SDK assembly that defines <c>IPlugin</c>, as the server's metadata check reads it.</summary>
    private const string SdkAssembly = "Microsoft.Xrm.Sdk";

    /// <summary>Whether <c>&lt;ns&gt;.&lt;name&gt;</c> is <paramref name="full"/>, without joining the two names.</summary>
    private static bool IsFullName(string ns, string name, string full) =>
        ns.Length + 1 + name.Length == full.Length
        && full.AsSpan(0, ns.Length).SequenceEqual(ns) && full[ns.Length] == '.'
        && full.AsSpan(ns.Length + 1).SequenceEqual(name);

    /// <summary>
    /// Whether one of the base classes of <paramref name="type"/> is <c>System.Activities.CodeActivity</c> (a custom workflow
    /// activity, as the server's check decides); a base class that cannot be resolved throws <see cref="FileNotFoundException"/>,
    /// and the caller reads the assembly from its metadata.
    /// </summary>
    private static bool DerivesFromCodeActivity(Type type)
    {
        var steps = 0;
        for (var t = type.BaseType; t is not null && steps < MaxTypeDepth; t = t.BaseType, steps++)
            if (t.FullName == CodeActivity) return true;
        return false;
    }

    /// <summary>
    /// The metadata form of <see cref="DerivesFromCodeActivity(Type)"/>, as the server's metadata check reads it: the base classes
    /// <see cref="AssemblyTypeWalk.BaseClasses"/> finds in the assembly (generic instantiations included) are followed to the last
    /// one, whose base class must be a type reference named <c>System.Activities.CodeActivity</c>; an instantiation of a generic
    /// class of another assembly (<c>CodeActivity&lt;T&gt;</c>) is not <c>CodeActivity</c>. The walk throws past
    /// <see cref="MaxTypeDepth"/> types.
    /// </summary>
    private static bool DerivesFromCodeActivity(MetadataReader reader, AssemblyTypeWalk.TypeNames names,
        Func<TypeDefinitionHandle, TypeDefinitionHandle?> baseClass, TypeDefinitionHandle handle)
    {
        var current = handle;
        for (var depth = 1; ; depth++)
        {
            if (depth > MaxTypeDepth) throw UnreadableTypes();
            if (baseClass(current) is { } next)
            {
                current = next;
                continue;
            }

            var baseType = reader.GetTypeDefinition(current).BaseType;
            if (baseType.Kind != HandleKind.TypeReference) return false;
            var reference = reader.GetTypeReference((TypeReferenceHandle)baseType);
            return IsFullName(names.Name(reference.Namespace), names.Name(reference.Name), CodeActivity);
        }
    }
}
