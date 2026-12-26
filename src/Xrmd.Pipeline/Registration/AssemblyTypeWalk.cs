using System.Reflection.Metadata;
using System.Text;

#if XRMD_CLI
namespace Xrmd.Cli.Plugins;
#else
namespace Xrmd.Pipeline.Registration;
#endif

/// <summary>
/// The bound on the type walks the plug-in assembly checks make through an assembly's metadata (S.4b, Decision 9): from one type,
/// through its enclosing types, or through its base classes defined in the same assembly.
/// </summary>
/// <remarks>The command line compiles this file too, as an internal class of its own (<c>XRMD_CLI</c>), to bound its reads the same way.</remarks>
#if XRMD_CLI
internal
#else
public
#endif
static class AssemblyTypeWalk
{
    /// <summary>The most types one walk passes, the type it starts from included.</summary>
    public const int MaxTypes = 64;

    /// <summary>
    /// True when every base class of <paramref name="reader"/> is written in a form compilers emit (see
    /// <see cref="BaseClasses"/>) and, for every type definition, the walk through its enclosing types and the walk through its
    /// base classes defined in the same assembly each pass at most <see cref="MaxTypes"/> types and never come back to a type
    /// they passed. Reads the metadata tables only.
    /// </summary>
    /// <remarks>
    /// Each walk is iterative and its results are kept per type (the number of types the walk from it passes), and the base
    /// classes are read once per signature, per type reference and per name, within a budget proportional to the metadata size
    /// (see <see cref="DefaultBudget"/>), so the work does not grow with the number of rows that share a signature, a reference
    /// or a name. A base class of another assembly ends the walk through base classes. Metadata that cannot be read, or whose
    /// base classes take more than the budget to read, is not bounded.
    /// </remarks>
    public static bool IsBounded(MetadataReader reader) => IsBounded(reader, DefaultBudget(reader));

    /// <summary><see cref="IsBounded(MetadataReader)"/> with a budget of <paramref name="budget"/> (see <see cref="BaseClasses(MetadataReader, long)"/>).</summary>
    internal static bool IsBounded(MetadataReader reader, long budget)
    {
        ArgumentNullException.ThrowIfNull(reader);
        try
        {
            var enclosing = new Dictionary<TypeDefinitionHandle, int>();
            var bases = new Dictionary<TypeDefinitionHandle, int>();
            var baseClass = BaseClasses(reader, budget);
            foreach (var handle in reader.TypeDefinitions)
            {
                if (!Walk(handle, enclosing, h => EnclosingType(reader, h))) return false;
                if (!Walk(handle, bases, baseClass)) return false;
            }

            return true;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// The work the base classes of <paramref name="reader"/> may take to read, and the names of its types (see
    /// <see cref="TypeNames"/>): twice the size of its metadata. Reading a base class costs one unit, each type reference read for
    /// it one more, each signature read for it its length in bytes, and each name decoded (of a type, a namespace or an assembly)
    /// the length of its decoded text in UTF-8 plus one; each full name built costs its length in characters plus one. Each
    /// signature, each type reference and each name is read once, and each full name built once, so compiled assemblies take a
    /// fraction of the budget.
    /// </summary>
    internal static long DefaultBudget(MetadataReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return 2L * reader.MetadataLength;
    }

    /// <summary>
    /// The base class of a type definition of <paramref name="reader"/> when that base class is defined in the same assembly;
    /// null when the type has no base class or its base class is of another assembly. The forms of a base class accepted are
    /// the ones compilers emit: none; a type definition; a type reference whose scope is an assembly reference (a nested type
    /// through the reference to its enclosing type), which names a type of this assembly when the assembly reference has the
    /// assembly's own name; and a generic instantiation (<c>GENERICINST</c> of <c>CLASS</c> or <c>VALUETYPE</c>) of a type
    /// definition or of such a type reference, whose arguments are written with the usual elements of a type signature, without
    /// custom modifiers.
    /// </summary>
    /// <remarks>
    /// The function keeps what it read: each signature (by its blob), each type reference and each name (by its place in the
    /// string heap) is read once, whatever the number of rows that name it; names are compared by number, without decoding them
    /// again, and the work all its calls take is bounded by <see cref="DefaultBudget"/>.
    /// </remarks>
    /// <exception cref="BadImageFormatException">
    /// The metadata cannot be read; a base class is written in another form; a chain of nested type references, or the
    /// nesting of the arguments of an instantiation, passes more than <see cref="MaxTypes"/> levels; or the calls take more than
    /// the budget.
    /// </exception>
    public static Func<TypeDefinitionHandle, TypeDefinitionHandle?> BaseClasses(MetadataReader reader) =>
        BaseClasses(reader, DefaultBudget(reader));

    /// <summary><see cref="BaseClasses(MetadataReader)"/> with a budget of <paramref name="budget"/> units of work.</summary>
    internal static Func<TypeDefinitionHandle, TypeDefinitionHandle?> BaseClasses(MetadataReader reader, long budget)
    {
        ArgumentNullException.ThrowIfNull(reader);
        Dictionary<(int Namespace, int Name), TypeDefinitionHandle>? topLevel = null;
        Dictionary<(TypeDefinitionHandle Enclosing, int Name), TypeDefinitionHandle>? nestedTypes = null;
        // Names are read through one memo (a number per name, the same for names that read the same) charged to the budget; per
        // number, whether the name is the assembly's own name (ignoring case).
        var names = new TypeNames(reader, budget);
        var ownName = new Dictionary<int, bool>();
        // Per type reference: the type of this assembly it names (null: none, or a type of another assembly), the number of
        // references from it out to the outermost one, and whether its outermost scope is refused.
        var references = new Dictionary<TypeReferenceHandle, (TypeDefinitionHandle? Type, int Depth, bool Refused)>();
        // Per signature: the generic type it instantiates; nil when the signature is refused.
        var signatures = new Dictionary<BlobHandle, EntityHandle>();

        void Spend(long units) => names.Spend(units);

        int Number(StringHandle handle) => names.Number(handle);

        var self = reader.IsAssembly ? names.Decode(reader.GetAssemblyDefinition().Name) : null;

        bool IsSelf(StringHandle handle)
        {
            if (self is null) return false;
            var number = Number(handle);
            if (!ownName.TryGetValue(number, out var own))
            {
                own = string.Equals(names.Text(number), self, StringComparison.OrdinalIgnoreCase);
                ownName[number] = own;
            }

            return own;
        }

        Dictionary<(int Namespace, int Name), TypeDefinitionHandle> TopLevelTypes()
        {
            // The types of the assembly that no type encloses, by namespace and name (the first of a repeated name).
            var types = new Dictionary<(int Namespace, int Name), TypeDefinitionHandle>();
            foreach (var type in reader.TypeDefinitions)
            {
                var definition = reader.GetTypeDefinition(type);
                if (!definition.GetDeclaringType().IsNil) continue;
                types.TryAdd((Number(definition.Namespace), Number(definition.Name)), type);
            }

            return types;
        }

        Dictionary<(TypeDefinitionHandle Enclosing, int Name), TypeDefinitionHandle> NestedTypes()
        {
            // The types nested in each type of the assembly, by enclosing type and name (the first of a repeated name).
            var types = new Dictionary<(TypeDefinitionHandle Enclosing, int Name), TypeDefinitionHandle>();
            foreach (var enclosing in reader.TypeDefinitions)
                foreach (var nested in reader.GetTypeDefinition(enclosing).GetNestedTypes())
                    types.TryAdd((enclosing, Number(reader.GetTypeDefinition(nested).Name)), nested);

            return types;
        }

        (TypeDefinitionHandle? Type, int Depth, bool Refused) Outermost(TypeReference reference)
        {
            if (reference.ResolutionScope.IsNil || reference.ResolutionScope.Kind != HandleKind.AssemblyReference) return (null, 1, true);
            var scope = reader.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope);
            if (!IsSelf(scope.Name)) return (null, 1, false);
            topLevel ??= TopLevelTypes();
            return topLevel.TryGetValue((Number(reference.Namespace), Number(reference.Name)), out var type)
                ? (type, 1, false)
                : (null, 1, false);
        }

        TypeDefinitionHandle? Named(TypeReferenceHandle handle)
        {
            // The references from the base class out to the first one already read, or to the outermost one, which names the scope.
            var path = new List<(TypeReferenceHandle Handle, StringHandle Name)>();
            var current = handle;
            (TypeDefinitionHandle? Type, int Depth, bool Refused) tail;
            while (true)
            {
                if (references.TryGetValue(current, out tail)) break;
                if (path.Count == MaxTypes) throw Unreadable();
                Spend(1);
                var reference = reader.GetTypeReference(current);
                if (reference.ResolutionScope.Kind != HandleKind.TypeReference)
                {
                    tail = Outermost(reference);
                    references[current] = tail;
                    break;
                }

                path.Add((current, reference.Name));
                current = (TypeReferenceHandle)reference.ResolutionScope;
            }

            if (path.Count + tail.Depth > MaxTypes) throw Unreadable();
            var type = tail.Type;
            for (var i = path.Count - 1; i >= 0; i--)
            {
                if (type is { } enclosing && !tail.Refused)
                {
                    nestedTypes ??= NestedTypes();
                    type = nestedTypes.TryGetValue((enclosing, Number(path[i].Name)), out var nested) ? nested : null;
                }

                references[path[i].Handle] = (type, path.Count - i + tail.Depth, tail.Refused);
            }

            if (tail.Refused) throw Unreadable();
            return type;
        }

        EntityHandle Generic(TypeSpecificationHandle handle)
        {
            var signature = reader.GetTypeSpecification(handle).Signature;
            if (!signatures.TryGetValue(signature, out var generic))
            {
                signatures[signature] = default;
                var blob = reader.GetBlobReader(signature);
                Spend(blob.Length);
                generic = InstantiatedType(ref blob);
                if (blob.RemainingBytes != 0) throw Unreadable();
                signatures[signature] = generic;
            }

            return generic.IsNil ? throw Unreadable() : generic;
        }

        TypeDefinitionHandle? Resolve(EntityHandle handle)
        {
            if (handle.IsNil) return null;
            Spend(1);
            return handle.Kind switch
            {
                HandleKind.TypeDefinition => (TypeDefinitionHandle)handle,
                HandleKind.TypeReference => Named((TypeReferenceHandle)handle),
                HandleKind.TypeSpecification => Instantiated(Generic((TypeSpecificationHandle)handle)),
                _ => throw Unreadable(),
            };
        }

        TypeDefinitionHandle? Instantiated(EntityHandle generic) =>
            generic.Kind == HandleKind.TypeDefinition ? (TypeDefinitionHandle)generic : Named((TypeReferenceHandle)generic);

        return handle => Resolve(reader.GetTypeDefinition(handle).BaseType);
    }

    /// <summary>
    /// The names of the types of one assembly, read within a budget of work (S.4b, Decision 9): each name in the string heap is
    /// decoded once, whatever the number of rows that name it, and costs the length of its decoded text in UTF-8 plus one; each
    /// full name (<see cref="FullName(TypeDefinitionHandle)"/>) is built once, whatever the number of types that have it, only
    /// when it is asked for, and costs its length in characters plus one. The work all the calls take is bounded by the budget
    /// (<see cref="DefaultBudget"/> by default), so the names read and built stay proportional to the size of the metadata.
    /// </summary>
    /// <remarks>A call that would take more than the budget throws <see cref="BadImageFormatException"/>, and so does every later call.</remarks>
    public sealed class TypeNames
    {
        private readonly MetadataReader reader;
        private readonly Dictionary<StringHandle, int> names = [];
        private readonly Dictionary<string, int> numbers = new(StringComparer.Ordinal);
        private readonly List<string> values = [];
        // Full names, by number: the enclosing full name (or the complement of the namespace's number for a type no type
        // encloses), the name's number and the length; the text once it is built. Per type already named, the number of its
        // full name; per (enclosing, name), the number of the full name made of them.
        private readonly List<(int Parent, int Name, long Length)> fullNames = [];
        private readonly List<string?> fullTexts = [];
        private readonly Dictionary<TypeDefinitionHandle, int> fullOf = [];
        private readonly Dictionary<(int Parent, int Name), int> fullNumbers = [];
        // The names and full names as reflection writes them, by number (see ReflectionFullName).
        private readonly Dictionary<int, string> escapedNames = [];
        private readonly Dictionary<int, string> reflectionTexts = [];
        private static readonly System.Buffers.SearchValues<char> ReflectionEscaped = System.Buffers.SearchValues.Create("\\+,[]&*");
        private long remaining;

        /// <summary>The names of <paramref name="reader"/>, within <see cref="DefaultBudget"/>.</summary>
        public TypeNames(MetadataReader reader) : this(reader, DefaultBudget(reader))
        {
        }

        /// <summary>The names of <paramref name="reader"/>, within <paramref name="budget"/> units of work.</summary>
        internal TypeNames(MetadataReader reader, long budget)
        {
            ArgumentNullException.ThrowIfNull(reader);
            this.reader = reader;
            remaining = budget;
        }

        /// <summary>Charges <paramref name="units"/> to the budget; throws when the budget is spent.</summary>
        internal void Spend(long units)
        {
            remaining -= units;
            if (remaining < 0) throw Unreadable();
        }

        /// <summary>Decodes a name, charging its length to the budget once it is decoded: a single name is no longer than the string heap.</summary>
        internal string Decode(StringHandle handle)
        {
            var value = reader.GetString(handle);
            Spend(Encoding.UTF8.GetByteCount(value) + 1L);
            return value;
        }

        /// <summary>The number of a name: the same for names that read the same (ordinal); the name is decoded the first time only.</summary>
        internal int Number(StringHandle handle)
        {
            if (names.TryGetValue(handle, out var number)) return number;
            var value = Decode(handle);
            if (!numbers.TryGetValue(value, out number))
            {
                number = values.Count;
                numbers[value] = number;
                values.Add(value);
            }

            names[handle] = number;
            return number;
        }

        /// <summary>The text of the name of <paramref name="number"/>.</summary>
        internal string Text(int number) => values[number];

        /// <summary>The text of a name, decoded the first time only.</summary>
        public string Name(StringHandle handle) => values[Number(handle)];

        /// <summary>
        /// The full name of a type definition, a nested type as <c>Outer+Inner</c>, with the namespace of its outermost type, as
        /// <see cref="AssemblyTypeWalk.FullName(MetadataReader, TypeDefinition)"/> writes it; types with the same full name share
        /// one string.
        /// </summary>
        /// <exception cref="BadImageFormatException">
        /// The walk through its enclosing types passes more than <see cref="MaxTypes"/> types, or the budget is spent.
        /// </exception>
        public string FullName(TypeDefinitionHandle handle) => FullText(FullNumber(handle));

        /// <summary>
        /// Whether the full name of a type definition (<see cref="FullName(TypeDefinitionHandle)"/>) is <paramref name="fullName"/>;
        /// the full name is built only when its length is the length of <paramref name="fullName"/>.
        /// </summary>
        /// <exception cref="BadImageFormatException">
        /// The walk through its enclosing types passes more than <see cref="MaxTypes"/> types, or the budget is spent.
        /// </exception>
        public bool HasFullName(TypeDefinitionHandle handle, string fullName)
        {
            ArgumentNullException.ThrowIfNull(fullName);
            var number = FullNumber(handle);
            return fullNames[number].Length == fullName.Length && string.Equals(FullText(number), fullName, StringComparison.Ordinal);
        }

        /// <summary>
        /// The full name of a type definition as reflection writes it (<see cref="Type.FullName"/>): the one of
        /// <see cref="FullName(TypeDefinitionHandle)"/> with each <c>\ + , [ ] &amp; *</c> of a name or of the namespace preceded by
        /// a backslash. Each name is scanned (and escaped) once and each full name built once, whatever the number of types that
        /// have it, each charged its length plus one; a full name with nothing to escape is the text of
        /// <see cref="FullName(TypeDefinitionHandle)"/>, built and charged once for both.
        /// </summary>
        /// <exception cref="BadImageFormatException">
        /// The walk through its enclosing types passes more than <see cref="MaxTypes"/> types, or the budget is spent.
        /// </exception>
        internal string ReflectionFullName(TypeDefinitionHandle handle)
        {
            var number = FullNumber(handle);
            if (reflectionTexts.TryGetValue(number, out var built)) return built;
            // The names from the innermost type out, then the namespace of the outermost one.
            var parts = new List<string>();
            var current = number;
            var length = 0L;
            var same = true;
            while (current >= 0)
            {
                var name = fullNames[current].Name;
                var part = Escaped(name);
                same &= ReferenceEquals(part, values[name]);
                parts.Add(part);
                length += part.Length + 1L;
                current = fullNames[current].Parent;
            }

            var ns = Escaped(~current);
            // Nothing to escape: the text of FullName, built once for both.
            if (same && ReferenceEquals(ns, values[~current])) return reflectionTexts[number] = FullText(number);
            length += ns.Length;
            Spend(length + 1);
            if (length > int.MaxValue) throw Unreadable();
            var text = new StringBuilder((int)length);
            if (ns.Length > 0) text.Append(ns).Append('.');
            for (var i = parts.Count - 1; i >= 0; i--)
            {
                text.Append(parts[i]);
                if (i > 0) text.Append('+');
            }

            return reflectionTexts[number] = text.ToString();
        }

        /// <summary>
        /// Whether the full name of a type definition as reflection writes it (<see cref="ReflectionFullName"/>) is
        /// <paramref name="reflectionName"/>, as <c>MetadataLoadContext</c> finds a type by name (S.4c, Decision 3b). A name with no
        /// backslash is compared through <see cref="HasFullName"/> first, so only a full name of its length is built; escaping only
        /// adds characters, so a full name longer than the name is never built.
        /// </summary>
        /// <exception cref="BadImageFormatException">
        /// The walk through its enclosing types passes more than <see cref="MaxTypes"/> types, or the budget is spent.
        /// </exception>
        internal bool HasReflectionFullName(TypeDefinitionHandle handle, string reflectionName)
        {
            ArgumentNullException.ThrowIfNull(reflectionName);
            if (reflectionName.Contains('\\'))
                return fullNames[FullNumber(handle)].Length <= reflectionName.Length
                       && string.Equals(ReflectionFullName(handle), reflectionName, StringComparison.Ordinal);
            // Nothing is escaped in the name: it is the full name, of a type none of whose names reflection escapes.
            return HasFullName(handle, reflectionName) && string.Equals(ReflectionFullName(handle), reflectionName, StringComparison.Ordinal);
        }

        /// <summary>The name of <paramref name="number"/> with a backslash before each character reflection escapes; scanned once.</summary>
        private string Escaped(int number)
        {
            if (escapedNames.TryGetValue(number, out var escaped)) return escaped;
            var value = values[number];
            Spend(value.Length + 1L);
            if (value.AsSpan().IndexOfAny(ReflectionEscaped) < 0) return escapedNames[number] = value;
            var text = new StringBuilder(value.Length + 8);
            foreach (var c in value)
            {
                if (ReflectionEscaped.Contains(c)) text.Append('\\');
                text.Append(c);
            }

            Spend(text.Length - value.Length);
            return escapedNames[number] = text.ToString();
        }

        /// <summary>
        /// The number of the full name of a type definition: the same for types whose enclosing types and namespace are named the
        /// same way; its text is not built.
        /// </summary>
        internal int FullNumber(TypeDefinitionHandle handle)
        {
            // The types from this one out to the first one already named, or to the outermost one.
            var path = new List<TypeDefinitionHandle>();
            var current = handle;
            int parent;
            while (true)
            {
                if (fullOf.TryGetValue(current, out parent)) break;
                if (path.Count == MaxTypes) throw Unreadable();
                path.Add(current);
                var definition = reader.GetTypeDefinition(current);
                var declaring = definition.GetDeclaringType();
                if (declaring.IsNil)
                {
                    parent = ~Number(definition.Namespace);
                    break;
                }

                current = declaring;
            }

            for (var i = path.Count - 1; i >= 0; i--)
            {
                var name = Number(reader.GetTypeDefinition(path[i]).Name);
                if (!fullNumbers.TryGetValue((parent, name), out var full))
                {
                    var length = parent >= 0 ? fullNames[parent].Length + 1 + values[name].Length
                        : values[~parent] is { Length: > 0 } ns ? ns.Length + 1L + values[name].Length
                        : values[name].Length;
                    full = fullNames.Count;
                    fullNames.Add((parent, name, length));
                    fullTexts.Add(null);
                    fullNumbers[(parent, name)] = full;
                }

                fullOf[path[i]] = full;
                parent = full;
            }

            return parent;
        }

        /// <summary>The text of the full name of <paramref name="number"/>, built (and charged) the first time only.</summary>
        internal string FullText(int number)
        {
            if (fullTexts[number] is { } built) return built;
            var length = fullNames[number].Length;
            Spend(length + 1);
            if (length > int.MaxValue) throw Unreadable();
            // The names from the innermost type out, then the namespace of the outermost one.
            var parts = new List<string>();
            var current = number;
            while (current >= 0)
            {
                parts.Add(values[fullNames[current].Name]);
                current = fullNames[current].Parent;
            }

            var text = new StringBuilder((int)length);
            if (values[~current] is { Length: > 0 } ns) text.Append(ns).Append('.');
            for (var i = parts.Count - 1; i >= 0; i--)
            {
                text.Append(parts[i]);
                if (i > 0) text.Append('+');
            }

            return fullTexts[number] = text.ToString();
        }
    }

    /// <summary>
    /// The full name of a type definition of <paramref name="reader"/>, a nested type as <c>Outer+Inner</c>, with the namespace
    /// of its outermost type.
    /// </summary>
    /// <exception cref="BadImageFormatException">The walk through its enclosing types passes more than <see cref="MaxTypes"/> types.</exception>
    public static string FullName(MetadataReader reader, TypeDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var names = new List<string>();
        while (true)
        {
            if (names.Count == MaxTypes) throw Unreadable();
            names.Add(reader.GetString(definition.Name));
            var declaring = definition.GetDeclaringType();
            if (declaring.IsNil) break;
            definition = reader.GetTypeDefinition(declaring);
        }

        names.Reverse();
        var name = string.Join("+", names);
        return reader.GetString(definition.Namespace) is { Length: > 0 } ns ? ns + "." + name : name;
    }

    /// <summary>
    /// Reads <c>GENERICINST</c> (<c>CLASS</c> or <c>VALUETYPE</c>) <c>&lt;TypeDefOrRef&gt;</c> <c>&lt;count&gt;</c> and the
    /// arguments, after the <c>GENERICINST</c> code is checked; the generic type.
    /// </summary>
    private static EntityHandle InstantiatedType(ref BlobReader blob, int depth = 0)
    {
        if (blob.ReadByte() != 0x15) throw Unreadable(); // GENERICINST
        var kind = blob.ReadCompressedInteger();
        // CLASS (0x12) or VALUETYPE (0x11), then the generic type as a TypeDefOrRefOrSpec coded index.
        if (kind is not (0x11 or 0x12)) throw Unreadable();
        var generic = blob.ReadTypeHandle();
        if (generic.IsNil || generic.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference)) throw Unreadable();
        var count = blob.ReadCompressedInteger();
        if (count == 0) throw Unreadable();
        for (var i = 0; i < count; i++) SkipArgument(ref blob, depth + 1);
        return generic;
    }

    /// <summary>
    /// Reads one type argument of an instantiation: a primitive type, <c>STRING</c>, <c>OBJECT</c>, <c>CLASS</c> or
    /// <c>VALUETYPE</c> of a type definition or reference, <c>VAR</c>, <c>SZARRAY</c>, <c>ARRAY</c>, <c>PTR</c> or a nested
    /// <c>GENERICINST</c>; any other element (a custom modifier among them) cannot be read here, nor arguments nested more than
    /// <see cref="MaxTypes"/> levels deep.
    /// </summary>
    private static void SkipArgument(ref BlobReader blob, int depth)
    {
        if (depth > MaxTypes) throw Unreadable();
        var code = blob.ReadByte();
        switch (code)
        {
            case >= 0x02 and <= 0x0E: // BOOLEAN … STRING
            case 0x18 or 0x19 or 0x1C: // I, U, OBJECT
                return;
            case 0x11 or 0x12: // VALUETYPE, CLASS
                var type = blob.ReadTypeHandle();
                if (type.IsNil || type.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference)) throw Unreadable();
                return;
            case 0x13: // VAR
                blob.ReadCompressedInteger();
                return;
            case 0x1D: // SZARRAY
                SkipArgument(ref blob, depth + 1);
                return;
            case 0x0F: // PTR (void* included)
                if (blob.ReadByte() == 0x01) return; // VOID
                blob.Offset--;
                SkipArgument(ref blob, depth + 1);
                return;
            case 0x14: // ARRAY: element type, rank, sizes, lower bounds
                SkipArgument(ref blob, depth + 1);
                blob.ReadCompressedInteger();
                for (var sizes = blob.ReadCompressedInteger(); sizes > 0; sizes--) blob.ReadCompressedInteger();
                for (var bounds = blob.ReadCompressedInteger(); bounds > 0; bounds--) blob.ReadCompressedSignedInteger();
                return;
            case 0x15: // GENERICINST
                blob.Offset--;
                InstantiatedType(ref blob, depth);
                return;
            default:
                throw Unreadable();
        }
    }

    private static BadImageFormatException Unreadable() => new("The type tables of the assembly cannot be read.");

    private static TypeDefinitionHandle? EnclosingType(MetadataReader reader, TypeDefinitionHandle handle) =>
        reader.GetTypeDefinition(handle).GetDeclaringType() is { IsNil: false } declaring ? declaring : null;

    /// <summary>
    /// The walk from <paramref name="start"/> through <paramref name="next"/>: false when it passes more than
    /// <see cref="MaxTypes"/> types or comes back to one it passed; <paramref name="known"/> holds, for each type already walked,
    /// the number of types its walk passes.
    /// </summary>
    private static bool Walk(TypeDefinitionHandle start, Dictionary<TypeDefinitionHandle, int> known,
        Func<TypeDefinitionHandle, TypeDefinitionHandle?> next)
    {
        var path = new List<TypeDefinitionHandle>();
        var passed = new HashSet<TypeDefinitionHandle>();
        var tail = 0;
        for (TypeDefinitionHandle? current = start; current is { } handle; current = next(handle))
        {
            if (known.TryGetValue(handle, out tail)) break;
            if (path.Count == MaxTypes || !passed.Add(handle)) return false;
            path.Add(handle);
        }

        if (path.Count + tail > MaxTypes) return false;
        for (var i = 0; i < path.Count; i++) known[path[i]] = path.Count - i + tail;
        return true;
    }
}
