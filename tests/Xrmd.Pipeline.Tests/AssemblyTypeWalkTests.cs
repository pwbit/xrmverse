using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using FluentAssertions;
using Xrmd.Pipeline.Registration;
using Xrmd.Pipeline.Tests.Native;

namespace Xrmd.Pipeline.Tests;

/// <summary>The bound on the type walks of the plug-in assembly checks (S.4b, Decision 9).</summary>
public sealed class AssemblyTypeWalkTests
{
    [Fact]
    public async Task Self_nested_type_is_not_bounded()
    {
        var crafted = new CraftedAssembly(sdk: true);
        var type = crafted.AddClass("Self", TypeAttributes.NestedPublic, implements: true);
        crafted.Nest(type, type);

        (await IsBoundedPromptlyAsync(crafted.ToBytes())).Should().BeFalse();
    }

    [Fact]
    public async Task Mutually_nested_types_are_not_bounded()
    {
        var crafted = new CraftedAssembly(sdk: true);
        var first = crafted.AddClass("First", TypeAttributes.NestedPublic, implements: true);
        var second = crafted.AddClass("Second", TypeAttributes.NestedPublic);
        crafted.Nest(first, second);
        crafted.Nest(second, first);

        (await IsBoundedPromptlyAsync(crafted.ToBytes())).Should().BeFalse();
    }

    [Fact]
    public async Task Cyclic_base_chain_is_not_bounded()
    {
        var crafted = new CraftedAssembly(sdk: true);
        var first = crafted.NextRow;
        crafted.AddClass("First", baseRow: first + 1, implements: true);
        crafted.AddClass("Second", baseRow: first);

        (await IsBoundedPromptlyAsync(crafted.ToBytes())).Should().BeFalse();
    }

    [Fact]
    public async Task Chain_of_65_is_not_bounded()
    {
        (await IsBoundedPromptlyAsync(BaseChain(AssemblyTypeWalk.MaxTypes + 1))).Should().BeFalse();
        (await IsBoundedPromptlyAsync(BaseChain(150_000))).Should().BeFalse();
    }

    [Fact]
    public async Task Chain_of_64_is_bounded()
    {
        AssemblyTypeWalk.MaxTypes.Should().Be(64);
        (await IsBoundedPromptlyAsync(BaseChain(AssemblyTypeWalk.MaxTypes))).Should().BeTrue();
    }

    /// <summary>Every way a compiler names a class defined in the same assembly as a base class (<see cref="CraftedAssembly.AcceptedForms"/>).</summary>
    public static TheoryData<string> BaseForms() => [.. CraftedAssembly.AcceptedForms.Select(f => f.ToString())];

    /// <summary>The other ways metadata can write a base class (<see cref="CraftedAssembly.RefusedForms"/>).</summary>
    public static TheoryData<string> OtherBaseForms() => [.. CraftedAssembly.RefusedForms.Select(f => f.ToString())];

    [Fact]
    public void Every_base_form_is_accepted_or_refused()
    {
        CraftedAssembly.AcceptedForms.Concat(CraftedAssembly.RefusedForms).Should().BeEquivalentTo(Enum.GetValues<CraftedAssembly.BaseForm>());
        CraftedAssembly.RefusedForms.Should().NotIntersectWith(CraftedAssembly.AcceptedForms);
    }

    [Theory]
    [MemberData(nameof(OtherBaseForms))]
    public async Task Base_class_in_a_form_compilers_do_not_emit_is_not_bounded(string formName)
    {
        var form = Enum.Parse<CraftedAssembly.BaseForm>(formName);
        (await IsBoundedPromptlyAsync(CraftedAssembly.LeafChain(2, form, sdk: true))).Should().BeFalse();
        (await IsBoundedPromptlyAsync(CraftedAssembly.LeafChain(2, form))).Should().BeFalse();
        (await IsBoundedPromptlyAsync(CraftedAssembly.CyclicChain(form, sdk: true))).Should().BeFalse();
        (await IsBoundedPromptlyAsync(BaseChain(10_000, form))).Should().BeFalse();
    }

    [Fact]
    public async Task Argument_of_a_generic_base_class_nested_past_the_limit_is_not_bounded()
    {
        (await IsBoundedPromptlyAsync(CraftedAssembly.GenericInstanceOfNestedArrays(AssemblyTypeWalk.MaxTypes - 1, sdk: true))).Should().BeTrue();
        (await IsBoundedPromptlyAsync(CraftedAssembly.GenericInstanceOfNestedArrays(AssemblyTypeWalk.MaxTypes, sdk: true))).Should().BeFalse();
        (await IsBoundedPromptlyAsync(CraftedAssembly.GenericInstanceOfNestedArrays(500_000, sdk: true))).Should().BeFalse();
    }

    /// <summary>
    /// About 1 MB of metadata: 20 000 classes derived from one generic class instantiated with 500 000 arguments, through one
    /// type specification row or one row each that names the same signature. The walk reads the signature once.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Classes_sharing_one_long_generic_base_are_read_promptly(bool rowPerType)
    {
        var content = CraftedAssembly.TypesSharingOneGenericBase(20_000, 500_000, rowPerType);
        content.Length.Should().BeGreaterThan(900_000);

        (await IsBoundedPromptlyAsync(content)).Should().BeTrue();
    }

    /// <summary>
    /// 20 000 classes derived from the last of 10 000 types nested in one class, through one pair of references or one pair
    /// each. The walk looks each nested type up once.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Classes_sharing_one_reference_to_a_nested_type_are_read_promptly(bool rowPerType)
    {
        var content = CraftedAssembly.TypesSharingOneNestedReference(20_000, 10_000, rowPerType);

        (await IsBoundedPromptlyAsync(content)).Should().BeTrue();
    }

    /// <summary>
    /// About 1 MB of metadata: 40 000 classes that share one name of 400 000 characters, nested in one class or at the top
    /// level, and a class derived from that name through a reference in this assembly. Names are compared without decoding them
    /// for each row: the shared name is decoded once.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Classes_sharing_one_long_name_are_read_promptly(bool nested)
    {
        var (content, derived, first) = CraftedAssembly.TypesSharingOneLongName(40_000, 400_000, nested);
        content.Length.Should().BeGreaterThan(900_000);

        var walk = await WalkPromptlyAsync(content, MetadataTokens.TypeDefinitionHandle(derived));

        walk.Bounded.Should().BeTrue();
        walk.BaseClass.Should().Be(MetadataTokens.TypeDefinitionHandle(first));
        walk.Allocated.Should().BeLessThan(MaxAllocated);
    }

    /// <summary>
    /// About 1 MB of metadata: 20 000 classes, each derived through a type reference of its own, in this assembly with a
    /// namespace and a name of 400 000 characters each, or of an assembly whose name has 1 000 000 characters. Each name is
    /// decoded once, whatever the number of references that use it.
    /// </summary>
    [Theory]
    [InlineData(true, 400_000)]
    [InlineData(false, 1_000_000)]
    public async Task Classes_derived_through_references_with_long_names_are_read_promptly(bool ownAssembly, int length)
    {
        var content = CraftedAssembly.TypesWithLongReferenceNames(20_000, length, ownAssembly);
        content.Length.Should().BeGreaterThan(750_000);

        var walk = await WalkPromptlyAsync(content, null);

        walk.Bounded.Should().BeTrue();
        walk.Allocated.Should().BeLessThan(MaxAllocated);
    }

    /// <summary>
    /// Each name the walk decodes costs its length, once per name in the string heap: names that overlap in the heap cost the
    /// length of each, and one name shared by many rows costs its length once.
    /// </summary>
    [Fact]
    public void Names_the_walk_decodes_are_charged_to_its_budget()
    {
        var overlapping = CraftedAssembly.NestedTypesWithOverlappingNames(100, 10_000);
        // The writer stores the 100 names, of about 1 MB in all, in about 10 000 bytes.
        overlapping.Length.Should().BeLessThan(50_000);
        using (var pe = new PEReader(new MemoryStream(overlapping, writable: false)))
        {
            var reader = pe.GetMetadataReader();
            AssemblyTypeWalk.IsBounded(reader).Should().BeFalse();
            AssemblyTypeWalk.IsBounded(reader, budget: 2_000_000).Should().BeTrue();
        }

        var (shared, _, _) = CraftedAssembly.TypesSharingOneLongName(1_000, 10_000, nested: true);
        using (var pe = new PEReader(new MemoryStream(shared, writable: false)))
        {
            var reader = pe.GetMetadataReader();
            AssemblyTypeWalk.IsBounded(reader).Should().BeTrue();
            // The shared name alone is longer than 10 000 bytes; the 1 000 classes and their names take about 1 000 units more.
            AssemblyTypeWalk.IsBounded(reader, budget: 10_000).Should().BeFalse();
            AssemblyTypeWalk.IsBounded(reader, budget: 15_000).Should().BeTrue();
        }
    }

    [Fact]
    public void Walk_that_reads_more_than_its_budget_is_not_bounded()
    {
        var generic = CraftedAssembly.TypesSharingOneGenericBase(2, 1_000);
        using (var pe = new PEReader(new MemoryStream(generic, writable: false)))
        {
            var reader = pe.GetMetadataReader();
            AssemblyTypeWalk.IsBounded(reader).Should().BeTrue();
            // The signature alone is longer than 1 000 bytes.
            AssemblyTypeWalk.IsBounded(reader, budget: 1_000).Should().BeFalse();
            AssemblyTypeWalk.IsBounded(reader, budget: 2_000).Should().BeTrue();
        }

        var nested = CraftedAssembly.TypesSharingOneNestedReference(1_000, 2, rowPerType: true);
        using (var pe = new PEReader(new MemoryStream(nested, writable: false)))
        {
            var reader = pe.GetMetadataReader();
            AssemblyTypeWalk.IsBounded(reader).Should().BeTrue();
            // Each class costs at least one unit; 2 000 references more, and the names of the 1 000 top-level classes, which the
            // lookup of Outer decodes, about 8 000 units.
            AssemblyTypeWalk.IsBounded(reader, budget: 1_000).Should().BeFalse();
            AssemblyTypeWalk.IsBounded(reader, budget: 20_000).Should().BeTrue();
        }
    }

    /// <summary>The default budget of the walk is twice the metadata size: compiled assemblies stay far within it.</summary>
    [Fact]
    public void Budget_of_the_walk_is_proportional_to_the_metadata()
    {
        using var pe = new PEReader(new MemoryStream(File.ReadAllBytes(typeof(object).Assembly.Location), writable: false));
        var reader = pe.GetMetadataReader();
        AssemblyTypeWalk.DefaultBudget(reader).Should().Be(2L * reader.MetadataLength);
        AssemblyTypeWalk.IsBounded(reader, budget: reader.MetadataLength / 2).Should().BeTrue();
    }

    /// <summary>Assemblies of the runtime and the Microsoft SDK, compiled by the usual compilers, with every kind of base class.</summary>
    public static TheoryData<string> CompiledAssemblies() =>
    [
        typeof(object).Assembly.Location,
        typeof(System.Collections.Generic.Queue<>).Assembly.Location,
        typeof(System.Linq.Enumerable).Assembly.Location,
        typeof(System.Collections.Concurrent.ConcurrentDictionary<,>).Assembly.Location,
        typeof(System.Text.Json.JsonSerializer).Assembly.Location,
        typeof(System.Reflection.Metadata.MetadataReader).Assembly.Location,
        Path.Combine(AppContext.BaseDirectory, "Microsoft.Xrm.Sdk.dll"),
        Path.Combine(AppContext.BaseDirectory, "FluentAssertions.dll"),
    ];

    [Theory]
    [MemberData(nameof(CompiledAssemblies))]
    public async Task Compiled_runtime_and_library_assemblies_are_bounded(string path)
    {
        File.Exists(path).Should().BeTrue(path);
        (await IsBoundedPromptlyAsync(File.ReadAllBytes(path))).Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(BaseForms))]
    public async Task Cyclic_base_chain_is_not_bounded_in_each_base_form(string formName)
    {
        var form = Enum.Parse<CraftedAssembly.BaseForm>(formName);
        (await IsBoundedPromptlyAsync(CraftedAssembly.CyclicChain(form, sdk: true))).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(BaseForms))]
    public async Task Chain_of_65_is_not_bounded_in_each_base_form(string formName)
    {
        var form = Enum.Parse<CraftedAssembly.BaseForm>(formName);
        (await IsBoundedPromptlyAsync(BaseChain(AssemblyTypeWalk.MaxTypes + 1, form))).Should().BeFalse();
        (await IsBoundedPromptlyAsync(BaseChain(100_000, form))).Should().BeFalse();
        (await IsBoundedPromptlyAsync(CraftedAssembly.LeafChain(AssemblyTypeWalk.MaxTypes + 1, form, sdk: true))).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(BaseForms))]
    public async Task Chain_of_64_is_bounded_in_each_base_form(string formName)
    {
        var form = Enum.Parse<CraftedAssembly.BaseForm>(formName);
        (await IsBoundedPromptlyAsync(BaseChain(AssemblyTypeWalk.MaxTypes, form))).Should().BeTrue();
        (await IsBoundedPromptlyAsync(CraftedAssembly.LeafChain(AssemblyTypeWalk.MaxTypes, form, sdk: true))).Should().BeTrue();
    }

    [Fact]
    public async Task Chain_through_references_to_nested_types_of_the_assembly_is_bounded_too()
    {
        (await IsBoundedPromptlyAsync(NestedSelfReferenceChain(AssemblyTypeWalk.MaxTypes + 1))).Should().BeFalse();
        (await IsBoundedPromptlyAsync(NestedSelfReferenceChain(AssemblyTypeWalk.MaxTypes))).Should().BeTrue();
    }

    [Fact]
    public async Task Nesting_of_65_is_not_bounded()
    {
        (await IsBoundedPromptlyAsync(Nesting(AssemblyTypeWalk.MaxTypes + 1))).Should().BeFalse();
    }

    [Fact]
    public async Task Nesting_of_64_is_bounded()
    {
        (await IsBoundedPromptlyAsync(Nesting(AssemblyTypeWalk.MaxTypes))).Should().BeTrue();
    }

    [Theory]
    [InlineData("Xrmd.TestPlugins")]
    [InlineData("Xrmd.TestPlugins.EarlyBound")]
    [InlineData("Xrmd.TestWorkflowActivities")]
    [InlineData("Xrmd.TestPlugins.Native")]
    [InlineData("Xrmd.TestPlugins.NativeSdk")]
    public async Task Compiled_test_assemblies_are_bounded(string assembly)
    {
        (await IsBoundedPromptlyAsync(SdkInspectorAnswersTests.BytesOf(assembly))).Should().BeTrue();
    }

    /// <summary><paramref name="length"/> classes each derived from the one before; the first implements the SDK plug-in interface.</summary>
    internal static byte[] BaseChain(int length) => BaseChain(length, CraftedAssembly.BaseForm.Definition);

    /// <summary>
    /// <paramref name="length"/> classes each derived from the one before, named in <paramref name="form"/> (the classes are
    /// generic, <c>Level{i}`1</c>, in the generic forms); the first implements the plug-in interface, and with
    /// <paramref name="lastImplements"/> the last one too.
    /// </summary>
    internal static byte[] BaseChain(int length, CraftedAssembly.BaseForm form, bool sdk = true, bool lastImplements = false)
    {
        var crafted = new CraftedAssembly(sdk);
        var generic = CraftedAssembly.IsGenericForm(form);
        var previous = crafted.AddClass(LevelName(0, form), implements: true, generic: generic);
        for (var i = 1; i < length; i++)
            previous = crafted.AddClass(LevelName(i, form), baseRow: previous, implements: lastImplements && i == length - 1,
                generic: generic, form: form);
        return crafted.ToBytes();
    }

    /// <summary>The name of the class <paramref name="level"/> of <see cref="BaseChain(int, CraftedAssembly.BaseForm, bool, bool)"/>.</summary>
    internal static string LevelName(int level, CraftedAssembly.BaseForm form) => "Level" + level + (CraftedAssembly.IsGenericForm(form) ? "`1" : "");

    /// <summary>
    /// <paramref name="length"/> classes nested in a public <c>Outer</c>, each derived from the one before through a reference to
    /// the nested type of this assembly.
    /// </summary>
    private static byte[] NestedSelfReferenceChain(int length)
    {
        var crafted = new CraftedAssembly(sdk: true);
        var outer = crafted.AddClass("Outer");
        var previous = crafted.AddClass("Level0", TypeAttributes.NestedPublic, implements: true);
        crafted.Nest(previous, outer);
        for (var i = 1; i < length; i++)
        {
            var type = crafted.AddClass("Level" + i, TypeAttributes.NestedPublic, baseRow: previous, form: CraftedAssembly.BaseForm.SelfReference);
            crafted.Nest(type, outer);
            previous = type;
        }

        return crafted.ToBytes();
    }

    [Fact]
    public void A_type_is_found_by_its_reflection_name_only()
    {
        var crafted = new CraftedAssembly(sdk: true);
        var plain = crafted.AddClass("Plain");
        var special = crafted.AddClass("a+b");
        var outer = crafted.AddClass("Outer");
        var inner = crafted.AddClass("In+ner", TypeAttributes.NestedPublic);
        crafted.Nest(inner, outer);
        using var pe = new PEReader(new MemoryStream(crafted.ToBytes(), writable: false));
        var names = new AssemblyTypeWalk.TypeNames(pe.GetMetadataReader());
        bool Has(int row, string name) => names.HasReflectionFullName(MetadataTokens.TypeDefinitionHandle(row), name);

        Has(plain, "Crafted.Plain").Should().BeTrue();
        Has(special, @"Crafted.a\+b").Should().BeTrue();
        Has(special, "Crafted.a+b").Should().BeFalse("reflection reads a nested type b of a");
        Has(inner, @"Crafted.Outer+In\+ner").Should().BeTrue();
        Has(inner, "Crafted.Outer+In+ner").Should().BeFalse();
        Has(outer, "Crafted.Outer").Should().BeTrue();
        Has(outer, @"Crafted.Outer\").Should().BeFalse();
    }

    [Fact]
    public void Reflection_full_names_escape_what_reflection_escapes()
    {
        var crafted = new CraftedAssembly(sdk: true);
        var plain = crafted.AddClass("Plain");
        var special = crafted.AddClass(@"a+b,c[d]e\f&g*h");
        var outer = crafted.AddClass("Outer");
        var inner = crafted.AddClass("In+ner", TypeAttributes.NestedPublic);
        crafted.Nest(inner, outer);
        using var pe = new PEReader(new MemoryStream(crafted.ToBytes(), writable: false));
        var names = new AssemblyTypeWalk.TypeNames(pe.GetMetadataReader());

        names.ReflectionFullName(MetadataTokens.TypeDefinitionHandle(special)).Should().Be(@"Crafted.a\+b\,c\[d\]e\\f\&g\*h");
        names.FullName(MetadataTokens.TypeDefinitionHandle(special)).Should().Be(@"Crafted.a+b,c[d]e\f&g*h");
        names.ReflectionFullName(MetadataTokens.TypeDefinitionHandle(inner)).Should().Be(@"Crafted.Outer+In\+ner");
        names.ReflectionFullName(MetadataTokens.TypeDefinitionHandle(plain))
            .Should().BeSameAs(names.FullName(MetadataTokens.TypeDefinitionHandle(plain)), "nothing is escaped, so the text is shared");
    }

    /// <summary><paramref name="depth"/> public classes, each nested in the one before.</summary>
    private static byte[] Nesting(int depth)
    {
        var crafted = new CraftedAssembly(sdk: true);
        var previous = crafted.AddClass("Level0");
        for (var i = 1; i < depth; i++)
        {
            var type = crafted.AddClass("Level" + i, TypeAttributes.NestedPublic, implements: i == depth - 1);
            crafted.Nest(type, previous);
            previous = type;
        }

        return crafted.ToBytes();
    }

    private static Task<bool> IsBoundedPromptlyAsync(byte[] content) => IsBoundedWithinAsync(content, Promptly);

    /// <summary>The time a walk of a crafted assembly of about 1 MB may take, reader creation included.</summary>
    internal static readonly TimeSpan Promptly = TimeSpan.FromSeconds(5);

    /// <summary>The memory a walk of a crafted assembly of about 1 MB may allocate.</summary>
    internal const long MaxAllocated = 64L << 20;

    /// <summary>
    /// <see cref="AssemblyTypeWalk.IsBounded(MetadataReader)"/>, then the base class of <paramref name="type"/>, if any, within
    /// <see cref="Promptly"/>, with the bytes these calls allocate.
    /// </summary>
    private static async Task<(bool Bounded, TypeDefinitionHandle? BaseClass, long Allocated)> WalkPromptlyAsync(byte[] content,
        TypeDefinitionHandle? type) =>
        await Task.Run(() =>
        {
            using var pe = new PEReader(new MemoryStream(content, writable: false));
            var reader = pe.GetMetadataReader();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var bounded = AssemblyTypeWalk.IsBounded(reader);
            var baseClass = type is { } handle ? AssemblyTypeWalk.BaseClasses(reader)(handle) : null;
            return (bounded, baseClass, GC.GetAllocatedBytesForCurrentThread() - before);
        }).WaitAsync(Promptly);

    private static async Task<bool> IsBoundedWithinAsync(byte[] content, TimeSpan limit) =>
        await Task.Run(() =>
        {
            using var pe = new PEReader(new MemoryStream(content, writable: false));
            return AssemblyTypeWalk.IsBounded(pe.GetMetadataReader());
        }).WaitAsync(limit);
}
