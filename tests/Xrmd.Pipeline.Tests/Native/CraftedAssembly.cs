using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Xrmd.Pipeline.Tests.Native;

/// <summary>
/// Writes a small assembly that references <c>Xrmd.Plugins</c> (or, built with <c>sdk: true</c>, the Microsoft SDK instead), with
/// the type definitions, nesting and base classes a test asks for, straight into the metadata tables: shapes a compiler never
/// emits, to read with the kind reader and the SDK-side check.
/// </summary>
internal sealed class CraftedAssembly
{
    private readonly MetadataBuilder metadata = new();
    private readonly EntityHandle objectType;
    private readonly EntityHandle pluginInterface;
    private readonly EntityHandle runtime;
    private readonly List<(TypeAttributes Attributes, string Name, int? BaseRow, bool Implements, bool Constructor, bool Generic,
        BaseForm Form)> types = [];
    private readonly List<(int Nested, int Enclosing)> nesting = [];
    private bool referenceAssembly;
    private AssemblyReferenceHandle? self;
    private ModuleReferenceHandle? moduleReference;

    /// <summary>The namespace of every class, in place of <c>Crafted</c>, when set.</summary>
    private StringHandle? writtenNamespace;

    /// <summary>Base classes written straight into the metadata, by row of the class, in place of <see cref="BaseForm"/>.</summary>
    private readonly Dictionary<int, EntityHandle> writtenBases = [];

    /// <summary>Names already added to the string heap, by row of the class, so that a long name shared by many rows is added once.</summary>
    private readonly Dictionary<int, StringHandle> writtenNames = [];

    /// <summary>Interfaces listed as a type specification <c>CMOD_OPT System.Object CLASS &lt;interface&gt;</c>, by row of the class.</summary>
    private readonly List<(int Row, int Interface)> modifiedInterfaces = [];

    /// <summary>Interfaces listed by their type definition or a type reference, by row of the type, after the plug-in interface.</summary>
    private readonly List<(int Row, EntityHandle Interface)> listedInterfaces = [];

    /// <summary>The assembly reference of the plug-in interface (<c>Microsoft.Xrm.Sdk</c> or <c>Xrmd.Plugins</c>).</summary>
    private readonly AssemblyReferenceHandle pluginAssembly;

    /// <summary>The row of the first type a test adds: row 1 is <c>&lt;Module&gt;</c>.</summary>
    private const int FirstRow = 2;

    /// <param name="sdk">
    /// False: the plug-in interface of the classes that implement one is <c>Xrmd.Plugins.IXrmPlugin</c> of an <c>Xrmd.Plugins</c>
    /// reference. True: it is <c>Microsoft.Xrm.Sdk.IPlugin</c> of a <c>Microsoft.Xrm.Sdk</c> reference, and the assembly has no
    /// <c>Xrmd.Plugins</c> reference.
    /// </param>
    public CraftedAssembly(bool sdk = false) : this(sdk, leadingReferences: null)
    {
    }

    /// <param name="sdk">See <see cref="CraftedAssembly(bool)"/>.</param>
    /// <param name="leadingReferences">Adds assembly references before the references to the core and plug-in assemblies.</param>
    private CraftedAssembly(bool sdk, Action<MetadataBuilder>? leadingReferences)
    {
        metadata.AddModule(0, metadata.GetOrAddString("Crafted.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("Crafted"), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);
        leadingReferences?.Invoke(metadata);
        runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(10, 0, 0, 0), default, default, 0, default);
        objectType = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
        if (sdk)
        {
            var sdkReference = metadata.AddAssemblyReference(metadata.GetOrAddString("Microsoft.Xrm.Sdk"), new Version(9, 0, 0, 0), default,
                metadata.GetOrAddBlob(Convert.FromHexString("31bf3856ad364e35")), 0, default);
            pluginInterface = metadata.AddTypeReference(sdkReference, metadata.GetOrAddString("Microsoft.Xrm.Sdk"), metadata.GetOrAddString("IPlugin"));
            pluginAssembly = sdkReference;
        }
        else
        {
            var plugins = metadata.AddAssemblyReference(metadata.GetOrAddString("Xrmd.Plugins"), new Version(1, 0, 0, 0), default, default, 0, default);
            pluginInterface = metadata.AddTypeReference(plugins, metadata.GetOrAddString("Xrmd.Plugins"), metadata.GetOrAddString("IXrmPlugin"));
            pluginAssembly = plugins;
        }
    }

    /// <summary>How a class names the class of <c>baseRow</c> as its base class.</summary>
    public enum BaseForm
    {
        /// <summary>The type definition itself, as a compiler writes it.</summary>
        Definition,

        /// <summary>
        /// A type specification instantiating the (generic) definition with one argument: the class's own type parameter when the
        /// class is generic, <c>System.Object</c> otherwise.
        /// </summary>
        GenericInstance,

        /// <summary>A type reference, by namespace and name, to an assembly reference that names this assembly itself.</summary>
        SelfReference,

        /// <summary><see cref="GenericInstance"/> of a <see cref="SelfReference"/>.</summary>
        SelfReferenceGenericInstance,

        // The forms below are the ones a compiler never writes for a base class; the type walk does not accept them.

        /// <summary>A type specification <c>CLASS &lt;definition&gt;</c>, with no instantiation.</summary>
        ClassSpecification,

        /// <summary>A type specification <c>VALUETYPE &lt;definition&gt;</c>, with no instantiation.</summary>
        ValueTypeSpecification,

        /// <summary>A type specification <c>SZARRAY CLASS &lt;definition&gt;</c>.</summary>
        ArraySpecification,

        /// <summary>A type specification <c>CMOD_OPT System.Object CLASS &lt;definition&gt;</c>.</summary>
        ModifiedSpecification,

        /// <summary><see cref="GenericInstance"/> preceded by a required modifier (<c>CMOD_REQD System.Object GENERICINST …</c>).</summary>
        ModifiedGenericInstance,

        /// <summary><see cref="GenericInstance"/> whose argument carries an optional modifier (<c>CMOD_OPT System.Object</c>).</summary>
        ModifiedArgument,

        /// <summary>A type reference, by namespace and name, to a module reference that names the module of this assembly.</summary>
        ModuleReference,

        /// <summary><see cref="GenericInstance"/> of a <see cref="ModuleReference"/>.</summary>
        ModuleReferenceGenericInstance,

        /// <summary>A type reference, by namespace and name, whose scope is the module of this assembly.</summary>
        ModuleScope,

        /// <summary>A type reference, by namespace and name, with no scope.</summary>
        NilScope,
    }

    /// <summary>The forms of <see cref="BaseForm"/> a compiler writes for a base class, which the type walk accepts.</summary>
    public static IReadOnlyList<BaseForm> AcceptedForms { get; } =
        [BaseForm.Definition, BaseForm.GenericInstance, BaseForm.SelfReference, BaseForm.SelfReferenceGenericInstance];

    /// <summary>The other forms of <see cref="BaseForm"/>: an assembly with a base class in one of them is not bounded.</summary>
    public static IReadOnlyList<BaseForm> RefusedForms { get; } = [.. Enum.GetValues<BaseForm>().Except(AcceptedForms)];

    /// <summary>
    /// Adds a class; returns its row. <paramref name="baseRow"/> null derives it from <c>System.Object</c>; <paramref name="constructor"/>
    /// gives it a public parameterless instance constructor (a definition only, with no body); <paramref name="generic"/> gives it
    /// one type parameter (name it with its arity, <c>Name`1</c>); <paramref name="form"/> is how it names its base class.
    /// </summary>
    public int AddClass(string name, TypeAttributes visibility = TypeAttributes.Public, int? baseRow = null, bool implements = false,
        bool isAbstract = false, bool constructor = false, bool generic = false, BaseForm form = BaseForm.Definition)
    {
        var attributes = visibility | TypeAttributes.Class | (isAbstract ? TypeAttributes.Abstract : 0);
        types.Add((attributes, name, baseRow, implements, constructor, generic, form));
        return FirstRow + types.Count - 1;
    }

    /// <summary>
    /// Marks the assembly with <c>System.Runtime.CompilerServices.ReferenceAssemblyAttribute</c>, as a compiler marks a reference
    /// assembly: its metadata reads like any other, but the runtime refuses to load it for execution.
    /// </summary>
    public void MarkAsReferenceAssembly() => referenceAssembly = true;

    /// <summary>
    /// Adds a reference to the assembly <paramref name="name"/> (version 1.0.0.0), after the references the assembly already has;
    /// nothing of it is used.
    /// </summary>
    public void AddReference(string name) =>
        metadata.AddAssemblyReference(metadata.GetOrAddString(name), new Version(1, 0, 0, 0), default, default, 0, default);

    /// <summary>
    /// Adds a public interface, with no base type and no member; returns its row. <paramref name="implements"/> lists the plug-in
    /// interface among its interfaces, as an interface that extends it compiles.
    /// </summary>
    public int AddInterface(string name, bool implements = false)
    {
        types.Add((TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract, name, null, implements, false, false, BaseForm.Definition));
        return FirstRow + types.Count - 1;
    }

    /// <summary>Lists the interface of <paramref name="interfaceRow"/>, by its type definition, among the interfaces of the type of <paramref name="row"/>.</summary>
    public void Implement(int row, int interfaceRow) => listedInterfaces.Add((row, MetadataTokens.TypeDefinitionHandle(interfaceRow)));

    /// <summary>
    /// Lists the interface <c>&lt;ns&gt;.&lt;name&gt;</c> among the interfaces of the type of <paramref name="row"/>, as a type
    /// reference scoped to a new reference to the assembly <paramref name="assemblyName"/> (version 1.0.0.0), or to the reference
    /// of the plug-in interface when it is null.
    /// </summary>
    public void ImplementReference(int row, string? assemblyName, string ns, string name)
    {
        var scope = assemblyName is null ? pluginAssembly
            : metadata.AddAssemblyReference(metadata.GetOrAddString(assemblyName), new Version(1, 0, 0, 0), default, default, 0, default);
        listedInterfaces.Add((row, metadata.AddTypeReference(scope, metadata.GetOrAddString(ns), metadata.GetOrAddString(name))));
    }

    /// <summary>
    /// Lists the interface of <paramref name="interfaceRow"/> among the interfaces of the class of <paramref name="row"/>, written as a
    /// type specification with an optional modifier (<c>CMOD_OPT System.Object CLASS &lt;interface&gt;</c>), a form compilers do
    /// not emit.
    /// </summary>
    public void ImplementWithModifier(int row, int interfaceRow) => modifiedInterfaces.Add((row, interfaceRow));

    /// <summary>The row the next <see cref="AddClass"/> returns.</summary>
    public int NextRow => FirstRow + types.Count;

    /// <summary>Declares <paramref name="nested"/> nested in <paramref name="enclosing"/>.</summary>
    public void Nest(int nested, int enclosing) => nesting.Add((nested, enclosing));

    public byte[] ToBytes()
    {
        var firstField = MetadataTokens.FieldDefinitionHandle(1);
        var voidSignature = new BlobBuilder();
        new BlobEncoder(voidSignature).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Void(), _ => { });
        var voidSignatureHandle = metadata.GetOrAddBlob(voidSignature);
        if (referenceAssembly)
        {
            var attribute = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System.Runtime.CompilerServices"),
                metadata.GetOrAddString("ReferenceAssemblyAttribute"));
            var attributeConstructor = metadata.AddMemberReference(attribute, metadata.GetOrAddString(".ctor"), voidSignatureHandle);
            var noArguments = new BlobBuilder();
            noArguments.WriteUInt16(1);
            noArguments.WriteUInt16(0);
            metadata.AddCustomAttribute(EntityHandle.AssemblyDefinition, attributeConstructor, metadata.GetOrAddBlob(noArguments));
        }

        // Each type's methods start at the next method row: a constructor is the only method a crafted type can have.
        var nextMethod = 1;
        metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"), default, firstField,
            MetadataTokens.MethodDefinitionHandle(nextMethod));
        var rows = new List<TypeDefinitionHandle>();
        foreach (var (attributes, name, baseRow, _, constructor, generic, form) in types)
        {
            var baseType = writtenBases.TryGetValue(FirstRow + rows.Count, out var written) ? written
                : (attributes & TypeAttributes.Interface) != 0 ? default
                : baseRow is { } row ? BaseType(row, form, generic, FirstRow + rows.Count) : objectType;
            var nameHandle = writtenNames.TryGetValue(FirstRow + rows.Count, out var writtenName) ? writtenName : metadata.GetOrAddString(name);
            rows.Add(metadata.AddTypeDefinition(attributes, writtenNamespace ?? metadata.GetOrAddString("Crafted"), nameHandle, baseType,
                firstField, MetadataTokens.MethodDefinitionHandle(nextMethod)));
            if (!constructor) continue;
            metadata.AddMethodDefinition(
                MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                MethodImplAttributes.IL, metadata.GetOrAddString(".ctor"), voidSignatureHandle, -1, MetadataTokens.ParameterHandle(1));
            nextMethod++;
        }

        for (var i = 0; i < types.Count; i++)
            if (types[i].Implements) metadata.AddInterfaceImplementation(rows[i], pluginInterface);
        foreach (var (row, @interface) in listedInterfaces)
            metadata.AddInterfaceImplementation(MetadataTokens.TypeDefinitionHandle(row), @interface);
        foreach (var (row, @interface) in modifiedInterfaces)
        {
            var signature = new BlobBuilder();
            var encoder = new BlobEncoder(signature).TypeSpecificationSignature();
            encoder.CustomModifiers().AddModifier(objectType, isOptional: true);
            encoder.Type(MetadataTokens.TypeDefinitionHandle(@interface), isValueType: false);
            metadata.AddInterfaceImplementation(MetadataTokens.TypeDefinitionHandle(row), metadata.AddTypeSpecification(metadata.GetOrAddBlob(signature)));
        }
        for (var i = 0; i < types.Count; i++)
            if (types[i].Generic) metadata.AddGenericParameter(rows[i], GenericParameterAttributes.None, metadata.GetOrAddString("T"), 0);
        foreach (var (nested, enclosing) in nesting.OrderBy(n => n.Nested))
            metadata.AddNestedType(MetadataTokens.TypeDefinitionHandle(nested), MetadataTokens.TypeDefinitionHandle(enclosing));

        var image = new BlobBuilder();
        new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll), new MetadataRootBuilder(metadata),
            new BlobBuilder()).Serialize(image);
        return image.ToArray();
    }

    /// <summary>Whether classes that derive in <paramref name="form"/> are generic (<c>Name`1</c>) in the chains of this class.</summary>
    public static bool IsGenericForm(BaseForm form) => form is BaseForm.GenericInstance or BaseForm.SelfReferenceGenericInstance
        or BaseForm.ModifiedGenericInstance or BaseForm.ModifiedArgument or BaseForm.ModuleReferenceGenericInstance;

    /// <summary>
    /// <paramref name="length"/> public classes: <c>Level0</c> … each derived from the one before in <paramref name="form"/>
    /// (generic, <c>Level{i}`1</c>, in the generic forms), then <c>Plugin</c>, not generic, with a constructor, that implements the
    /// plug-in interface and derives from the last of them in <paramref name="form"/>: the walk from <c>Plugin</c> passes
    /// <paramref name="length"/> types.
    /// </summary>
    public static byte[] LeafChain(int length, BaseForm form, bool sdk = false)
    {
        var crafted = new CraftedAssembly(sdk);
        var generic = IsGenericForm(form);
        var suffix = generic ? "`1" : "";
        var previous = crafted.AddClass("Level0" + suffix, generic: generic);
        for (var i = 1; i < length - 1; i++)
            previous = crafted.AddClass("Level" + i + suffix, baseRow: previous, generic: generic, form: form);
        crafted.AddClass("Plugin", baseRow: previous, implements: true, constructor: true, form: form);
        return crafted.ToBytes();
    }

    /// <summary>
    /// <c>First</c> and <c>Second</c> (<c>First`1</c>, <c>Second`1</c> in the generic forms), each derived from the other in
    /// <paramref name="form"/>, both with a constructor and the plug-in interface, and <c>Plugin</c> as in
    /// <see cref="LeafChain"/>, derived from <c>First</c>.
    /// </summary>
    public static byte[] CyclicChain(BaseForm form, bool sdk = false)
    {
        var crafted = new CraftedAssembly(sdk);
        var generic = IsGenericForm(form);
        var suffix = generic ? "`1" : "";
        var first = crafted.NextRow;
        crafted.AddClass("First" + suffix, baseRow: first + 1, implements: true, constructor: true, generic: generic, form: form);
        crafted.AddClass("Second" + suffix, baseRow: first, implements: true, constructor: true, generic: generic, form: form);
        crafted.AddClass("Plugin", baseRow: first, implements: true, constructor: true, form: form);
        return crafted.ToBytes();
    }

    /// <summary>
    /// <c>Generic`1</c> and <c>Plugin</c>, with a constructor and the plug-in interface, derived from <c>Generic`1</c> instantiated
    /// with <c>System.Object</c> in <paramref name="arrays"/> nested single-dimensional arrays (<c>object[][]…</c>).
    /// </summary>
    public static byte[] GenericInstanceOfNestedArrays(int arrays, bool sdk = false)
    {
        var crafted = new CraftedAssembly(sdk);
        var generic = crafted.AddClass("Generic`1", generic: true);
        crafted.arrayBase = (crafted.NextRow, arrays);
        crafted.AddClass("Plugin", baseRow: generic, implements: true, constructor: true, form: BaseForm.GenericInstance);
        return crafted.ToBytes();
    }

    /// <summary>
    /// <c>Generic`1</c> and <paramref name="types"/> classes <c>Type0</c> … each derived from <c>Generic`1</c> instantiated with
    /// <paramref name="arguments"/> arguments <c>System.Object</c>, all through one signature: one type specification row for all
    /// of them, or with <paramref name="rowPerType"/> one row each, every row naming the same signature.
    /// </summary>
    public static byte[] TypesSharingOneGenericBase(int types, int arguments, bool rowPerType = false)
    {
        var crafted = new CraftedAssembly(sdk: true);
        var generic = crafted.AddClass("Generic`1", generic: true);
        // Written by hand: the signature encoder takes at most 65 535 arguments.
        var signature = new BlobBuilder();
        signature.WriteByte((byte)SignatureTypeCode.GenericTypeInstance);
        signature.WriteByte((byte)SignatureTypeKind.Class);
        signature.WriteCompressedInteger(CodedIndex.TypeDefOrRefOrSpec(MetadataTokens.TypeDefinitionHandle(generic)));
        signature.WriteCompressedInteger(arguments);
        for (var i = 0; i < arguments; i++) signature.WriteByte((byte)SignatureTypeCode.Object);
        var blob = crafted.metadata.GetOrAddBlob(signature);
        var shared = crafted.metadata.AddTypeSpecification(blob);
        for (var i = 0; i < types; i++)
            crafted.writtenBases[crafted.AddClass("Type" + i)] = rowPerType && i > 0 ? crafted.metadata.AddTypeSpecification(blob) : shared;
        return crafted.ToBytes();
    }

    /// <summary>
    /// <c>Outer</c> with <paramref name="nestedTypes"/> public nested classes <c>Nested0</c> …, and <paramref name="types"/> classes
    /// <c>Type0</c> … each derived from the last nested class through a reference to it in this assembly (by way of a reference
    /// to <c>Outer</c>): one pair of type reference rows for all of them, or with <paramref name="rowPerType"/> a pair each.
    /// </summary>
    public static byte[] TypesSharingOneNestedReference(int types, int nestedTypes, bool rowPerType = false)
    {
        var crafted = new CraftedAssembly(sdk: true);
        var outer = crafted.AddClass("Outer");
        for (var i = 0; i < nestedTypes; i++) crafted.Nest(crafted.AddClass("Nested" + i, TypeAttributes.NestedPublic), outer);
        crafted.self = crafted.metadata.AddAssemblyReference(crafted.metadata.GetOrAddString("Crafted"), new Version(1, 0, 0, 0), default,
            default, 0, default);
        var outerName = crafted.metadata.GetOrAddString("Outer");
        var lastName = crafted.metadata.GetOrAddString("Nested" + (nestedTypes - 1));
        TypeReferenceHandle Reference() => crafted.metadata.AddTypeReference(
            crafted.metadata.AddTypeReference(crafted.self.Value, crafted.metadata.GetOrAddString("Crafted"), outerName), default, lastName);
        var shared = Reference();
        for (var i = 0; i < types; i++) crafted.writtenBases[crafted.AddClass("Type" + i)] = rowPerType && i > 0 ? Reference() : shared;
        return crafted.ToBytes();
    }

    /// <summary>
    /// <paramref name="types"/> classes that share one name of <paramref name="length"/> characters, nested in <c>Outer</c> or,
    /// without <paramref name="nested"/>, at the top level, and <c>Derived</c>, derived from that name through a reference in
    /// this assembly (by way of a reference to <c>Outer</c> for the nested classes): its base class is the first of them.
    /// </summary>
    /// <returns>The assembly, and the rows of <c>Derived</c> and of the first class of that name.</returns>
    public static (byte[] Content, int Derived, int First) TypesSharingOneLongName(int types, int length, bool nested)
    {
        var crafted = new CraftedAssembly(sdk: true);
        var name = crafted.metadata.GetOrAddString(new string('n', length));
        var outer = nested ? crafted.AddClass("Outer") : 0;
        var first = crafted.NextRow;
        for (var i = 0; i < types; i++)
        {
            var row = crafted.AddClass("", nested ? TypeAttributes.NestedPublic : TypeAttributes.Public);
            crafted.writtenNames[row] = name;
            if (nested) crafted.Nest(row, outer);
        }

        var self = crafted.SelfAssemblyReference();
        var ns = crafted.metadata.GetOrAddString("Crafted");
        var reference = nested
            ? crafted.metadata.AddTypeReference(crafted.metadata.AddTypeReference(self, ns, crafted.metadata.GetOrAddString("Outer")), default, name)
            : crafted.metadata.AddTypeReference(self, ns, name);
        var derived = crafted.AddClass("Derived");
        crafted.writtenBases[derived] = reference;
        return (crafted.ToBytes(), derived, first);
    }

    /// <summary>
    /// <paramref name="types"/> plug-in classes, each with a constructor, that share one name of <paramref name="length"/>
    /// characters, nested in the public class <c>Outer</c> or, without <paramref name="nested"/>, at the top level; of the
    /// Microsoft SDK kind with <paramref name="sdk"/>.
    /// </summary>
    public static byte[] PluginTypesSharingOneLongName(int types, int length, bool nested, bool sdk = false)
    {
        var crafted = new CraftedAssembly(sdk);
        var name = crafted.metadata.GetOrAddString(new string('n', length));
        var outer = nested ? crafted.AddClass("Outer") : 0;
        for (var i = 0; i < types; i++)
        {
            var row = crafted.AddClass("", nested ? TypeAttributes.NestedPublic : TypeAttributes.Public, implements: true, constructor: true);
            crafted.writtenNames[row] = name;
            if (nested) crafted.Nest(row, outer);
        }

        return crafted.ToBytes();
    }

    /// <summary>
    /// <paramref name="types"/> plug-in classes <c>Type0</c> …, each with a constructor, in one namespace of
    /// <paramref name="length"/> characters <c>s</c>.
    /// </summary>
    public static byte[] PluginTypesInOneLongNamespace(int types, int length)
    {
        var crafted = new CraftedAssembly();
        crafted.writtenNamespace = crafted.metadata.GetOrAddString(new string('s', length));
        for (var i = 0; i < types; i++) crafted.AddClass("Type" + i, implements: true, constructor: true);
        return crafted.ToBytes();
    }

    /// <summary>
    /// <paramref name="references"/> assembly references that share one name of <paramref name="length"/> characters, and one
    /// plug-in class, <c>Plugin</c>, with a constructor; with <paramref name="first"/>, these references come before the ones to
    /// the core and plug-in assemblies.
    /// </summary>
    public static byte[] ReferencesSharingOneLongName(int references, int length, bool sdk = false, bool first = false)
    {
        void AddReferences(MetadataBuilder metadata)
        {
            var name = metadata.GetOrAddString(new string('r', length));
            for (var i = 0; i < references; i++)
                metadata.AddAssemblyReference(name, new Version(1, 0, 0, 0), default, default, 0, default);
        }

        var crafted = new CraftedAssembly(sdk, first ? AddReferences : null);
        if (!first) AddReferences(crafted.metadata);
        crafted.AddClass("Plugin", implements: true, constructor: true);
        return crafted.ToBytes();
    }

    /// <summary>
    /// <paramref name="types"/> classes <c>Type0</c> …, each derived from a type named through a type reference of its own: with
    /// <paramref name="ownAssembly"/>, a reference in this assembly whose namespace and name are two strings of
    /// <paramref name="length"/> characters, which no type has; otherwise <c>Crafted.Base</c> of an assembly whose name is a
    /// string of <paramref name="length"/> characters.
    /// </summary>
    public static byte[] TypesWithLongReferenceNames(int types, int length, bool ownAssembly)
    {
        var crafted = new CraftedAssembly(sdk: true);
        AssemblyReferenceHandle scope;
        StringHandle ns, name;
        if (ownAssembly)
        {
            scope = crafted.SelfAssemblyReference();
            ns = crafted.metadata.GetOrAddString(new string('a', length));
            name = crafted.metadata.GetOrAddString(new string('b', length));
        }
        else
        {
            scope = crafted.metadata.AddAssemblyReference(crafted.metadata.GetOrAddString(new string('o', length)), new Version(1, 0, 0, 0),
                default, default, 0, default);
            ns = crafted.metadata.GetOrAddString("Crafted");
            name = crafted.metadata.GetOrAddString("Base");
        }

        for (var i = 0; i < types; i++) crafted.writtenBases[crafted.AddClass("Type" + i)] = crafted.metadata.AddTypeReference(scope, ns, name);
        return crafted.ToBytes();
    }

    /// <summary>
    /// <c>Outer</c> with <paramref name="types"/> public nested classes named with <paramref name="length"/>,
    /// <paramref name="length"/> − 1, … characters <c>n</c>: the metadata writer stores each of these names as the end of the
    /// longest one, so they take about <paramref name="length"/> bytes in all. <c>Derived</c> is derived from <c>Outer.x</c>
    /// through a reference in this assembly; no type has that name.
    /// </summary>
    public static byte[] NestedTypesWithOverlappingNames(int types, int length)
    {
        var crafted = new CraftedAssembly(sdk: true);
        var outer = crafted.AddClass("Outer");
        for (var i = 0; i < types; i++) crafted.Nest(crafted.AddClass(new string('n', length - i), TypeAttributes.NestedPublic), outer);
        var self = crafted.SelfAssemblyReference();
        var reference = crafted.metadata.AddTypeReference(
            crafted.metadata.AddTypeReference(self, crafted.metadata.GetOrAddString("Crafted"), crafted.metadata.GetOrAddString("Outer")),
            default, crafted.metadata.GetOrAddString("x"));
        crafted.writtenBases[crafted.AddClass("Derived")] = reference;
        return crafted.ToBytes();
    }

    /// <summary>
    /// <paramref name="references"/> assembly references ahead of the core and plug-in references, named with
    /// <paramref name="length"/>, <paramref name="length"/> − 1, … characters <c>r</c> (the metadata writer stores each of these
    /// names as the end of the longest one, so they take about <paramref name="length"/> bytes in all), and one plug-in class,
    /// <c>Plugin</c>, with a constructor: names that read differently, each of them long, in a small string heap.
    /// </summary>
    public static byte[] ReferencesNamedBySuffixes(int references, int length, bool sdk = false)
    {
        void AddReferences(MetadataBuilder metadata)
        {
            for (var i = 0; i < references; i++)
                metadata.AddAssemblyReference(metadata.GetOrAddString(new string('r', length - i)), new Version(1, 0, 0, 0), default, default, 0, default);
        }

        var crafted = new CraftedAssembly(sdk, AddReferences);
        crafted.AddClass("Plugin", implements: true, constructor: true);
        return crafted.ToBytes();
    }

    /// <summary>
    /// A Microsoft SDK assembly whose plug-in class and custom workflow activity reach their root only through base classes of
    /// the assembly written in <paramref name="form"/>: the abstract classes <c>PluginLevel0</c> … <c>PluginLevel{levels-1}</c>,
    /// the first of which lists <c>Microsoft.Xrm.Sdk.IPlugin</c>, then <c>GenericPlugin</c>, which lists no interface; and the
    /// abstract classes <c>ActivityLevel0</c> …, the first of which derives from <c>System.Activities.CodeActivity</c> of
    /// <paramref name="activitiesAssembly"/>, then <c>GenericActivity</c>. Each class derives from the one before in
    /// <paramref name="form"/>; in the generic forms the abstract classes are generic (<c>PluginLevel0`1</c> …) and the last
    /// class derives from an instantiation with <c>System.Object</c>, as <c>class GenericPlugin : PluginBase&lt;object&gt;</c>
    /// compiles. Either chain is left out with <paramref name="plugin"/> or <paramref name="activity"/> false.
    /// </summary>
    public static byte[] GenericBaseChains(int levels, BaseForm form = BaseForm.GenericInstance, bool plugin = true, bool activity = true,
        string activitiesAssembly = "System.Activities")
    {
        var crafted = new CraftedAssembly(sdk: true);
        var generic = IsGenericForm(form);
        var suffix = generic ? "`1" : "";
        if (plugin)
        {
            var previous = crafted.AddClass("PluginLevel0" + suffix, implements: true, isAbstract: true, generic: generic);
            for (var i = 1; i < levels; i++)
                previous = crafted.AddClass("PluginLevel" + i + suffix, baseRow: previous, isAbstract: true, generic: generic, form: form);
            crafted.AddClass("GenericPlugin", baseRow: previous, constructor: true, form: form);
        }

        if (activity)
        {
            var previous = crafted.AddClass("ActivityLevel0" + suffix, isAbstract: true, generic: generic);
            crafted.DeriveFromReference(previous, activitiesAssembly, "System.Activities", "CodeActivity");
            for (var i = 1; i < levels; i++)
                previous = crafted.AddClass("ActivityLevel" + i + suffix, baseRow: previous, isAbstract: true, generic: generic, form: form);
            crafted.AddClass("GenericActivity", baseRow: previous, constructor: true, form: form);
        }

        return crafted.ToBytes();
    }

    /// <summary>
    /// Derives the class of <paramref name="row"/> from <c>&lt;ns&gt;.&lt;name&gt;</c> of a new reference to the assembly
    /// <paramref name="assemblyName"/> (version 1.0.0.0), in place of its base class.
    /// </summary>
    public void DeriveFromReference(int row, string assemblyName, string ns, string name)
    {
        var scope = metadata.AddAssemblyReference(metadata.GetOrAddString(assemblyName), new Version(1, 0, 0, 0), default, default, 0, default);
        writtenBases[row] = metadata.AddTypeReference(scope, metadata.GetOrAddString(ns), metadata.GetOrAddString(name));
    }

    /// <summary>
    /// An assembly of two modules that references the Microsoft SDK: the manifest module <c>Crafted.dll</c>, with the plug-in
    /// class <c>Crafted.First</c>, and the module <paramref name="moduleFileName"/>, listed in its file table, with the plug-in
    /// class <c>Crafted.Second</c>; both classes have a constructor and are the first type of their module after
    /// <c>&lt;Module&gt;</c>. <paramref name="firstOfMissingBase"/> derives <c>Crafted.First</c> from <c>Missing.Base</c> of
    /// <c>Xrmd.TestMissingDependency</c>, an assembly that is nowhere, in place of <c>System.Object</c>.
    /// </summary>
    public static (byte[] Manifest, byte[] Module) TwoModules(string moduleFileName, bool firstOfMissingBase = false)
    {
        var module = new MetadataBuilder();
        module.AddModule(0, module.GetOrAddString(moduleFileName), module.GetOrAddGuid(Guid.NewGuid()), default, default);
        AddPluginClass(module, "Second");
        var moduleBytes = Serialize(module);

        var crafted = new CraftedAssembly(sdk: true);
        var first = crafted.AddClass("First", implements: true, constructor: true);
        if (firstOfMissingBase) crafted.DeriveFromReference(first, "Xrmd.TestMissingDependency", "Missing", "Base");
        crafted.metadata.AddAssemblyFile(crafted.metadata.GetOrAddString(moduleFileName),
            crafted.metadata.GetOrAddBlob(System.Security.Cryptography.SHA1.HashData(moduleBytes)), containsMetadata: true);
        return (crafted.ToBytes(), moduleBytes);
    }

    /// <summary>
    /// Adds <c>&lt;Module&gt;</c> and the public class <c>Crafted.&lt;name&gt;</c>, derived from <c>System.Object</c>, that
    /// implements <c>Microsoft.Xrm.Sdk.IPlugin</c>, with a public parameterless constructor (a definition only), to a module
    /// that has no type yet.
    /// </summary>
    private static void AddPluginClass(MetadataBuilder metadata, string name)
    {
        var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(10, 0, 0, 0), default, default, 0, default);
        var objectType = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
        var sdkReference = metadata.AddAssemblyReference(metadata.GetOrAddString("Microsoft.Xrm.Sdk"), new Version(9, 0, 0, 0), default,
            metadata.GetOrAddBlob(Convert.FromHexString("31bf3856ad364e35")), 0, default);
        var plugin = metadata.AddTypeReference(sdkReference, metadata.GetOrAddString("Microsoft.Xrm.Sdk"), metadata.GetOrAddString("IPlugin"));
        var voidSignature = new BlobBuilder();
        new BlobEncoder(voidSignature).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Void(), _ => { });
        var firstField = MetadataTokens.FieldDefinitionHandle(1);
        metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"), default, firstField, MetadataTokens.MethodDefinitionHandle(1));
        var type = metadata.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Class, metadata.GetOrAddString("Crafted"),
            metadata.GetOrAddString(name), objectType, firstField, MetadataTokens.MethodDefinitionHandle(1));
        metadata.AddMethodDefinition(
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            MethodImplAttributes.IL, metadata.GetOrAddString(".ctor"), metadata.GetOrAddBlob(voidSignature), -1, MetadataTokens.ParameterHandle(1));
        metadata.AddInterfaceImplementation(type, plugin);
    }

    private static byte[] Serialize(MetadataBuilder metadata)
    {
        var image = new BlobBuilder();
        new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll), new MetadataRootBuilder(metadata),
            new BlobBuilder()).Serialize(image);
        return image.ToArray();
    }

    /// <summary>
    /// <c>IMarker</c>, a public interface, and <c>Plugin</c>, with a constructor, that lists <c>IMarker</c> as a type
    /// specification with an optional modifier (<see cref="ImplementWithModifier"/>); its base class is <c>System.Object</c>.
    /// </summary>
    public static byte[] InterfaceWithModifier(bool sdk = false)
    {
        var crafted = new CraftedAssembly(sdk);
        var marker = crafted.AddInterface("IMarker");
        crafted.ImplementWithModifier(crafted.AddClass("Plugin", constructor: true), marker);
        return crafted.ToBytes();
    }

    /// <summary>The class whose base argument <see cref="GenericInstanceOfNestedArrays"/> writes, and its number of arrays.</summary>
    private (int Row, int Arrays)? arrayBase;

    /// <summary>The base class handle of a class that derives from the class of <paramref name="row"/> in <paramref name="form"/>.</summary>
    private EntityHandle BaseType(int row, BaseForm form, bool generic, int derivedRow)
    {
        if (arrayBase is { } nested && nested.Row == derivedRow)
        {
            var arrays = new BlobBuilder();
            var argument = new BlobEncoder(arrays).TypeSpecificationSignature()
                .GenericInstantiation(MetadataTokens.TypeDefinitionHandle(row), 1, isValueType: false).AddArgument();
            for (var i = 0; i < nested.Arrays; i++) argument = argument.SZArray();
            argument.Type(objectType, isValueType: false);
            return metadata.AddTypeSpecification(metadata.GetOrAddBlob(arrays));
        }

        EntityHandle definition = MetadataTokens.TypeDefinitionHandle(row);
        var signature = new BlobBuilder();
        var encoder = new BlobEncoder(signature).TypeSpecificationSignature();
        switch (form)
        {
            case BaseForm.Definition:
                return definition;
            case BaseForm.SelfReference:
                return SelfReference(row);
            case BaseForm.ModuleReference:
                return ScopedReference(row, ModuleReferenceScope());
            case BaseForm.ModuleScope:
                return ScopedReference(row, EntityHandle.ModuleDefinition);
            case BaseForm.NilScope:
                return ScopedReference(row, default);
            case BaseForm.ClassSpecification:
                encoder.Type(definition, isValueType: false);
                break;
            case BaseForm.ValueTypeSpecification:
                encoder.Type(definition, isValueType: true);
                break;
            case BaseForm.ArraySpecification:
                encoder.SZArray().Type(definition, isValueType: false);
                break;
            case BaseForm.ModifiedSpecification:
                encoder.CustomModifiers().AddModifier(objectType, isOptional: true);
                encoder.Type(definition, isValueType: false);
                break;
            case BaseForm.ModifiedGenericInstance:
                encoder.CustomModifiers().AddModifier(objectType, isOptional: false);
                Instantiate(encoder, definition, generic, modified: false);
                break;
            case BaseForm.ModifiedArgument:
                Instantiate(encoder, definition, generic, modified: true);
                break;
            case BaseForm.ModuleReferenceGenericInstance:
                Instantiate(encoder, ScopedReference(row, ModuleReferenceScope()), generic, modified: false);
                break;
            default:
                Instantiate(encoder, form == BaseForm.GenericInstance ? definition : SelfReference(row), generic, modified: false);
                break;
        }

        return metadata.AddTypeSpecification(metadata.GetOrAddBlob(signature));
    }

    /// <summary>
    /// Writes <c>GENERICINST CLASS &lt;genericType&gt;</c> with one argument: the class's own type parameter when the class is
    /// <paramref name="generic"/>, <c>System.Object</c> otherwise; with <paramref name="modified"/>, preceded by an optional
    /// modifier.
    /// </summary>
    private void Instantiate(SignatureTypeEncoder encoder, EntityHandle genericType, bool generic, bool modified)
    {
        var arguments = encoder.GenericInstantiation(genericType, 1, isValueType: false);
        var argument = arguments.AddArgument();
        if (modified)
        {
            argument.CustomModifiers().AddModifier(objectType, isOptional: true);
        }

        if (generic) argument.GenericTypeParameter(0);
        else argument.Type(objectType, isValueType: false);
    }

    /// <summary>
    /// A type reference to the class of <paramref name="row"/> through an assembly reference to this assembly; a nested class is
    /// referenced through a reference to its enclosing class.
    /// </summary>
    private TypeReferenceHandle SelfReference(int row) => ScopedReference(row, SelfAssemblyReference());

    /// <summary>The assembly reference to this assembly (<c>Crafted</c>), added the first time it is asked for.</summary>
    private AssemblyReferenceHandle SelfAssemblyReference() =>
        self ??= metadata.AddAssemblyReference(metadata.GetOrAddString("Crafted"), new Version(1, 0, 0, 0), default, default, 0, default);

    /// <summary>
    /// A type reference to the class of <paramref name="row"/> in <paramref name="scope"/>; a nested class is referenced through
    /// a reference to its enclosing class.
    /// </summary>
    private TypeReferenceHandle ScopedReference(int row, EntityHandle scope)
    {
        var name = metadata.GetOrAddString(types[row - FirstRow].Name);
        if (nesting.FirstOrDefault(n => n.Nested == row) is { Enclosing: > 0 } nested)
            return metadata.AddTypeReference(ScopedReference(nested.Enclosing, scope), default, name);
        return metadata.AddTypeReference(scope, metadata.GetOrAddString("Crafted"), name);
    }

    /// <summary>A module reference that names the module of this assembly (<c>Crafted.dll</c>).</summary>
    private ModuleReferenceHandle ModuleReferenceScope() =>
        moduleReference ??= metadata.AddModuleReference(metadata.GetOrAddString("Crafted.dll"));

    /// <summary>
    /// A copy of the built assembly <paramref name="content"/> whose <c>Xrmd.Plugins</c> reference carries
    /// <paramref name="version"/>: the four version numbers of that AssemblyRef row are rewritten in place, nothing else changes.
    /// </summary>
    public static byte[] WithPluginsVersion(byte[] content, Version version)
    {
        var patched = (byte[])content.Clone();
        using var pe = new PEReader(new MemoryStream(content, writable: false));
        var reader = pe.GetMetadataReader();
        var table = pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(TableIndex.AssemblyRef);
        var rowSize = reader.GetTableRowSize(TableIndex.AssemblyRef);
        foreach (var handle in reader.AssemblyReferences)
        {
            if (reader.GetString(reader.GetAssemblyReference(handle).Name) != "Xrmd.Plugins") continue;
            var row = table + (MetadataTokens.GetRowNumber(handle) - 1) * rowSize;
            ushort[] numbers = [(ushort)version.Major, (ushort)version.Minor, (ushort)version.Build, (ushort)version.Revision];
            for (var i = 0; i < numbers.Length; i++)
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(patched.AsSpan(row + 2 * i), numbers[i]);
            return patched;
        }

        throw new InvalidOperationException("The assembly does not reference Xrmd.Plugins.");
    }

    /// <summary>
    /// A copy of the built assembly <paramref name="content"/> whose culture name is <c>&lt;Module&gt;</c>, a name
    /// <see cref="AssemblyName"/> refuses: the culture column of the Assembly row is pointed, in place, at the string heap entry
    /// that already holds the name of the <c>&lt;Module&gt;</c> type; nothing else changes.
    /// </summary>
    public static byte[] WithUnreadableCulture(byte[] content)
    {
        var patched = (byte[])content.Clone();
        using var pe = new PEReader(new MemoryStream(content, writable: false));
        var reader = pe.GetMetadataReader();
        var module = reader.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(1));
        if (reader.GetString(module.Name) != "<Module>") throw new InvalidOperationException("The first type is not <Module>.");
        var stringIndex = reader.GetHeapSize(HeapIndex.String) < 0x10000 ? 2 : 4;
        var blobIndex = reader.GetHeapSize(HeapIndex.Blob) < 0x10000 ? 2 : 4;
        // Assembly row: HashAlgId (4), four version numbers (8), Flags (4), PublicKey (blob), Name (string), Culture (string).
        if (reader.GetTableRowSize(TableIndex.Assembly) != 16 + blobIndex + 2 * stringIndex)
            throw new InvalidOperationException("Unexpected Assembly row size.");
        var culture = pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(TableIndex.Assembly) + 16 + blobIndex + stringIndex;
        var offset = MetadataTokens.GetHeapOffset(module.Name);
        if (stringIndex == 2) System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(patched.AsSpan(culture), (ushort)offset);
        else System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(patched.AsSpan(culture), offset);
        return patched;
    }
}
