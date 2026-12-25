using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Xrmd.Pipeline.Tests.Native;

/// <summary>
/// Writes a small assembly that references <c>Xrmd.Plugins</c>, with the type definitions, nesting and base classes a test asks
/// for, straight into the metadata tables: shapes a compiler never emits, to read with the kind reader.
/// </summary>
internal sealed class CraftedAssembly
{
    private readonly MetadataBuilder metadata = new();
    private readonly EntityHandle objectType;
    private readonly EntityHandle pluginInterface;
    private readonly EntityHandle runtime;
    private readonly List<(TypeAttributes Attributes, string Name, int? BaseRow, bool Implements, bool Constructor)> types = [];
    private readonly List<(int Nested, int Enclosing)> nesting = [];
    private bool referenceAssembly;

    /// <summary>The row of the first type a test adds: row 1 is <c>&lt;Module&gt;</c>.</summary>
    private const int FirstRow = 2;

    public CraftedAssembly()
    {
        metadata.AddModule(0, metadata.GetOrAddString("Crafted.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("Crafted"), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);
        runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(10, 0, 0, 0), default, default, 0, default);
        var plugins = metadata.AddAssemblyReference(metadata.GetOrAddString("Xrmd.Plugins"), new Version(1, 0, 0, 0), default, default, 0, default);
        objectType = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
        pluginInterface = metadata.AddTypeReference(plugins, metadata.GetOrAddString("Xrmd.Plugins"), metadata.GetOrAddString("IXrmPlugin"));
    }

    /// <summary>
    /// Adds a class; returns its row. <paramref name="baseRow"/> null derives it from <c>System.Object</c>; <paramref name="constructor"/>
    /// gives it a public parameterless instance constructor (a definition only, with no body).
    /// </summary>
    public int AddClass(string name, TypeAttributes visibility = TypeAttributes.Public, int? baseRow = null, bool implements = false,
        bool isAbstract = false, bool constructor = false)
    {
        var attributes = visibility | TypeAttributes.Class | (isAbstract ? TypeAttributes.Abstract : 0);
        types.Add((attributes, name, baseRow, implements, constructor));
        return FirstRow + types.Count - 1;
    }

    /// <summary>
    /// Marks the assembly with <c>System.Runtime.CompilerServices.ReferenceAssemblyAttribute</c>, as a compiler marks a reference
    /// assembly: its metadata reads like any other, but the runtime refuses to load it for execution.
    /// </summary>
    public void MarkAsReferenceAssembly() => referenceAssembly = true;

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
        foreach (var (attributes, name, baseRow, _, constructor) in types)
        {
            EntityHandle baseType = baseRow is { } row ? MetadataTokens.TypeDefinitionHandle(row) : objectType;
            rows.Add(metadata.AddTypeDefinition(attributes, metadata.GetOrAddString("Crafted"), metadata.GetOrAddString(name), baseType,
                firstField, MetadataTokens.MethodDefinitionHandle(nextMethod)));
            if (!constructor) continue;
            metadata.AddMethodDefinition(
                MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                MethodImplAttributes.IL, metadata.GetOrAddString(".ctor"), voidSignatureHandle, -1, MetadataTokens.ParameterHandle(1));
            nextMethod++;
        }

        for (var i = 0; i < types.Count; i++)
            if (types[i].Implements) metadata.AddInterfaceImplementation(rows[i], pluginInterface);
        foreach (var (nested, enclosing) in nesting.OrderBy(n => n.Nested))
            metadata.AddNestedType(MetadataTokens.TypeDefinitionHandle(nested), MetadataTokens.TypeDefinitionHandle(enclosing));

        var image = new BlobBuilder();
        new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll), new MetadataRootBuilder(metadata),
            new BlobBuilder()).Serialize(image);
        return image.ToArray();
    }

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
}
