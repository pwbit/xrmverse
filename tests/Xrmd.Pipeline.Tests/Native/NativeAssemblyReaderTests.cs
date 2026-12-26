using System.Reflection;
using FluentAssertions;
using Xrmd.Pipeline.Native;
using Xrmd.Pipeline.Registration;

namespace Xrmd.Pipeline.Tests.Native;

/// <summary>The kind of an assembly and its native plug-in types, read from its metadata (S.4a, Decision 7).</summary>
public sealed class NativeAssemblyReaderTests
{
    internal static byte[] NativeBytes { get; } = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Xrmd.TestPlugins.Native.dll"));

    private const string Ns = "Xrmd.TestPlugins.Native.";

    [Fact]
    public void Reads_the_native_test_assembly()
    {
        var info = NativeAssemblyReader.Read(NativeBytes);

        info.Should().NotBeNull();
        info!.Name.Should().Be("Xrmd.TestPlugins.Native");
        info.IsNative.Should().BeTrue();
        info.PluginsVersion.Should().Be(new Version(1, 0, 0, 0));
        info.MicrosoftSdkReferences.Should().BeEmpty();
        info.PluginTypes.Should().BeEquivalentTo(new[]
        {
            "StampDescription", "Refuses", "Crashes", "LogsContext", "CreatesContact", "CreatesInParallel", "TouchesItself",
            "WaitsPastTheTimeout", "UpdatesAfterCommit", "EchoApi", "WhoAmI", "ThrowsInConstructor", "PassesAForeignValue", "Derived",
            "SwallowsAFailedCall", "ReturnsNoTask", "CancelsItsOwnCall", "WaitsOnItsToken", "CreatesContactBoth", "CopiesColumn", "SharedValues", "ChangesApiInput",
            "QueriesTyped", "AnswersRecordCalls",
        }.Select(t => Ns + t));
        info.TypesWithoutConstructor.Should().Equal(Ns + "NoConstructor");
    }

    [Fact]
    public void Sdk_test_assembly_is_not_native()
    {
        var info = NativeAssemblyReader.Read(TestPluginAssembly.Bytes);

        info.Should().NotBeNull();
        info!.Name.Should().Be("Xrmd.TestPlugins");
        info.IsNative.Should().BeFalse();
        info.PluginsVersion.Should().BeNull();
        info.MicrosoftSdkReferences.Should().Contain("Microsoft.Xrm.Sdk");
        info.PluginTypes.Should().BeEmpty();
        info.TypesWithoutConstructor.Should().BeEmpty();
    }

    [Fact]
    public void Native_assembly_that_also_references_the_sdk_is_read_with_its_sdk_references()
    {
        var info = NativeAssemblyReader.Read(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Xrmd.TestPlugins.NativeSdk.dll")));

        info.Should().NotBeNull();
        info!.Name.Should().Be("Xrmd.TestPlugins.NativeSdk");
        info.IsNative.Should().BeTrue();
        info.PluginsVersion.Should().Be(new Version(1, 0, 0, 0));
        info.MicrosoftSdkReferences.Should().Equal("Microsoft.Xrm.Sdk");
        info.PluginTypes.Should().Equal("Xrmd.TestPlugins.NativeSdk.NamesAnSdkType");
    }

    [Fact]
    public void Native_assembly_built_against_another_major_is_read_with_that_version()
    {
        var info = NativeAssemblyReader.Read(CraftedAssembly.WithPluginsVersion(NativeBytes, new Version(2, 0, 0, 0)));

        info.Should().NotBeNull();
        info!.IsNative.Should().BeTrue();
        info.PluginsVersion.Should().Be(new Version(2, 0, 0, 0));
        info.PluginTypes.Should().Equal(NativeAssemblyReader.Read(NativeBytes)!.PluginTypes);
    }

    [Fact]
    public void Bytes_that_are_not_an_assembly_read_null()
    {
        NativeAssemblyReader.Read([1, 2, 3]).Should().BeNull();
        NativeAssemblyReader.Read(NativeBytes[..512]).Should().BeNull();
        NativeAssemblyReader.Read([]).Should().BeNull();
    }

    // Assemblies whose metadata a compiler never emits: the reader bounds nesting and base chains and reads them as no assembly.

    [Fact]
    public async Task A_type_nested_in_itself_reads_null()
    {
        var crafted = new CraftedAssembly();
        var type = crafted.AddClass("Self", TypeAttributes.NestedPublic, implements: true);
        crafted.Nest(type, type);

        (await ReadPromptlyAsync(crafted.ToBytes())).Should().BeNull();
    }

    [Fact]
    public async Task Two_types_nested_in_each_other_read_null()
    {
        var crafted = new CraftedAssembly();
        var first = crafted.AddClass("First", TypeAttributes.NestedPublic, implements: true);
        var second = crafted.AddClass("Second", TypeAttributes.NestedPublic);
        crafted.Nest(first, second);
        crafted.Nest(second, first);

        (await ReadPromptlyAsync(crafted.ToBytes())).Should().BeNull();
    }

    [Fact]
    public async Task Two_classes_derived_from_each_other_read_null()
    {
        var crafted = new CraftedAssembly();
        var first = crafted.NextRow;
        crafted.AddClass("First", baseRow: first + 1);
        crafted.AddClass("Second", baseRow: first);

        (await ReadPromptlyAsync(crafted.ToBytes())).Should().BeNull();
    }

    [Fact]
    public async Task A_base_chain_over_the_limit_reads_null()
    {
        (await ReadPromptlyAsync(BaseChain(AssemblyTypeWalk.MaxTypes + 1))).Should().BeNull();
        (await ReadPromptlyAsync(BaseChain(150_000))).Should().BeNull();
    }

    [Fact]
    public async Task A_base_chain_at_the_limit_is_read()
    {
        var info = await ReadPromptlyAsync(BaseChain(AssemblyTypeWalk.MaxTypes));

        info.Should().NotBeNull();
        info!.PluginTypes.Should().BeEmpty();
        info.TypesWithoutConstructor.Should().HaveCount(AssemblyTypeWalk.MaxTypes - 1)
            .And.StartWith("Crafted.Level1").And.EndWith("Crafted.Level" + (AssemblyTypeWalk.MaxTypes - 1));
    }

    [Theory]
    [MemberData(nameof(AssemblyTypeWalkTests.BaseForms), MemberType = typeof(AssemblyTypeWalkTests))]
    public async Task A_cyclic_base_chain_reads_null_in_each_base_form(string formName)
    {
        var form = Enum.Parse<CraftedAssembly.BaseForm>(formName);
        (await ReadPromptlyAsync(CraftedAssembly.CyclicChain(form))).Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(AssemblyTypeWalkTests.BaseForms), MemberType = typeof(AssemblyTypeWalkTests))]
    public async Task A_base_chain_over_the_limit_reads_null_in_each_base_form(string formName)
    {
        var form = Enum.Parse<CraftedAssembly.BaseForm>(formName);
        (await ReadPromptlyAsync(CraftedAssembly.LeafChain(AssemblyTypeWalk.MaxTypes + 1, form))).Should().BeNull();
        (await ReadPromptlyAsync(CraftedAssembly.LeafChain(100_000, form))).Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(AssemblyTypeWalkTests.BaseForms), MemberType = typeof(AssemblyTypeWalkTests))]
    public async Task A_base_chain_at_the_limit_is_read_in_each_base_form(string formName)
    {
        var form = Enum.Parse<CraftedAssembly.BaseForm>(formName);
        var info = await ReadPromptlyAsync(CraftedAssembly.LeafChain(AssemblyTypeWalk.MaxTypes, form));

        info.Should().NotBeNull();
        info!.PluginTypes.Should().Equal("Crafted.Plugin");
    }

    [Theory]
    [MemberData(nameof(AssemblyTypeWalkTests.OtherBaseForms), MemberType = typeof(AssemblyTypeWalkTests))]
    public async Task A_base_class_in_a_form_compilers_do_not_emit_reads_null(string formName)
    {
        var form = Enum.Parse<CraftedAssembly.BaseForm>(formName);
        (await ReadPromptlyAsync(CraftedAssembly.LeafChain(2, form))).Should().BeNull();
        (await ReadPromptlyAsync(CraftedAssembly.CyclicChain(form))).Should().BeNull();
        (await ReadPromptlyAsync(CraftedAssembly.LeafChain(10_000, form))).Should().BeNull();
    }

    [Fact]
    public async Task Nesting_over_the_limit_reads_null()
    {
        (await ReadPromptlyAsync(Nesting(AssemblyTypeWalk.MaxTypes + 1))).Should().BeNull();
    }

    [Fact]
    public async Task Nesting_at_the_limit_is_read()
    {
        var info = await ReadPromptlyAsync(Nesting(AssemblyTypeWalk.MaxTypes));

        info.Should().NotBeNull();
        info!.TypesWithoutConstructor.Should().ContainSingle()
            .Which.Should().Be("Crafted.Level0" + string.Concat(Enumerable.Range(1, AssemblyTypeWalk.MaxTypes - 1).Select(i => "+Level" + i)));
    }

    // Names shared by many rows: each name in the string heap is decoded once, and the names the reader builds are bounded by
    // the size of the metadata.

    /// <summary>
    /// About 1 MB of metadata: 20 000 plug-in classes that share one name of 150 000 characters, nested in one class or at the
    /// top level. The assembly is read, with each of them, and the shared name is decoded once.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Plugin_types_sharing_one_long_name_are_read_promptly(bool nested)
    {
        var content = CraftedAssembly.PluginTypesSharingOneLongName(20_000, 150_000, nested);
        content.Length.Should().BeGreaterThan(500_000);
        var expected = "Crafted." + (nested ? "Outer+" : "") + new string('n', 150_000);

        var (info, allocated) = await ReadMeasuredAsync(content);

        info.Should().NotBeNull();
        info!.PluginTypes.Should().HaveCount(20_000);
        info.PluginTypes[0].Should().Be(expected);
        info.PluginTypes.Should().OnlyContain(t => t.Length == expected.Length);
        allocated.Should().BeLessThan(AssemblyTypeWalkTests.MaxAllocated);
    }

    /// <summary>
    /// About 1 MB of metadata: 20 000 plug-in classes in one namespace of 150 000 characters. Their full names would take far
    /// more than the metadata: the assembly reads null, promptly.
    /// </summary>
    [Fact]
    public async Task Plugin_types_in_one_long_namespace_read_null_promptly()
    {
        var content = CraftedAssembly.PluginTypesInOneLongNamespace(20_000, 150_000);
        content.Length.Should().BeGreaterThan(500_000);

        var (info, allocated) = await ReadMeasuredAsync(content);

        info.Should().BeNull();
        allocated.Should().BeLessThan(AssemblyTypeWalkTests.MaxAllocated);
    }

    /// <summary>
    /// About 1 MB of metadata: 30 000 assembly references that share one name of 400 000 characters, and one plug-in class. The
    /// assembly is read and the shared name is decoded once.
    /// </summary>
    [Fact]
    public async Task References_sharing_one_long_name_are_read_promptly()
    {
        var content = CraftedAssembly.ReferencesSharingOneLongName(30_000, 400_000);
        content.Length.Should().BeGreaterThan(500_000);

        var (info, allocated) = await ReadMeasuredAsync(content);

        info.Should().NotBeNull();
        info!.IsNative.Should().BeTrue();
        info.MicrosoftSdkReferences.Should().BeEmpty();
        info.PluginTypes.Should().Equal("Crafted.Plugin");
        allocated.Should().BeLessThan(AssemblyTypeWalkTests.MaxAllocated);
    }

    /// <summary>An abstract public class that implements the plug-in interface and <paramref name="length"/> - 1 public classes each derived from the one before.</summary>
    private static byte[] BaseChain(int length)
    {
        var crafted = new CraftedAssembly();
        var previous = crafted.AddClass("Level0", implements: true, isAbstract: true);
        for (var i = 1; i < length; i++) previous = crafted.AddClass("Level" + i, baseRow: previous);
        return crafted.ToBytes();
    }

    /// <summary><paramref name="depth"/> public classes, each nested in the one before; the innermost implements the plug-in interface.</summary>
    private static byte[] Nesting(int depth)
    {
        var crafted = new CraftedAssembly();
        var previous = crafted.AddClass("Level0");
        for (var i = 1; i < depth; i++)
        {
            var type = crafted.AddClass("Level" + i, TypeAttributes.NestedPublic, implements: i == depth - 1);
            crafted.Nest(type, previous);
            previous = type;
        }

        return crafted.ToBytes();
    }

    /// <summary><see cref="NativeAssemblyReader.Read(byte[])"/> within <see cref="AssemblyTypeWalkTests.Promptly"/>, with the bytes it allocates.</summary>
    private static async Task<(NativeAssemblyInfo? Info, long Allocated)> ReadMeasuredAsync(byte[] content) =>
        await Task.Run(() =>
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var info = NativeAssemblyReader.Read(content);
            return (info, GC.GetAllocatedBytesForCurrentThread() - before);
        }).WaitAsync(AssemblyTypeWalkTests.Promptly);

    private static async Task<NativeAssemblyInfo?> ReadPromptlyAsync(byte[] content) =>
        await Task.Run(() => NativeAssemblyReader.Read(content)).WaitAsync(TimeSpan.FromSeconds(10));
}
