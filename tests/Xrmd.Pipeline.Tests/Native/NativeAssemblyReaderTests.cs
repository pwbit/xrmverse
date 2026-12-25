using System.Reflection;
using FluentAssertions;
using Xrmd.Pipeline.Native;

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
            "SwallowsAFailedCall", "ReturnsNoTask", "CancelsItsOwnCall", "WaitsOnItsToken",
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
        (await ReadPromptlyAsync(BaseChain(NativeAssemblyReader.MaxTypeDepth + 1))).Should().BeNull();
        (await ReadPromptlyAsync(BaseChain(150_000))).Should().BeNull();
    }

    [Fact]
    public async Task A_base_chain_at_the_limit_is_read()
    {
        var info = await ReadPromptlyAsync(BaseChain(NativeAssemblyReader.MaxTypeDepth));

        info.Should().NotBeNull();
        info!.PluginTypes.Should().BeEmpty();
        info.TypesWithoutConstructor.Should().HaveCount(NativeAssemblyReader.MaxTypeDepth - 1)
            .And.StartWith("Crafted.Level1").And.EndWith("Crafted.Level" + (NativeAssemblyReader.MaxTypeDepth - 1));
    }

    [Fact]
    public async Task Nesting_over_the_limit_reads_null()
    {
        (await ReadPromptlyAsync(Nesting(NativeAssemblyReader.MaxTypeDepth + 1))).Should().BeNull();
    }

    [Fact]
    public async Task Nesting_at_the_limit_is_read()
    {
        var info = await ReadPromptlyAsync(Nesting(NativeAssemblyReader.MaxTypeDepth));

        info.Should().NotBeNull();
        info!.TypesWithoutConstructor.Should().ContainSingle()
            .Which.Should().Be("Crafted.Level0" + string.Concat(Enumerable.Range(1, NativeAssemblyReader.MaxTypeDepth - 1).Select(i => "+Level" + i)));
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

    private static async Task<NativeAssemblyInfo?> ReadPromptlyAsync(byte[] content) =>
        await Task.Run(() => NativeAssemblyReader.Read(content)).WaitAsync(TimeSpan.FromSeconds(10));
}
