using System.Reflection;
using FluentAssertions;
using Xrmd.Cli.Plugins;
using Xrmd.Pipeline.Tests.Native;

namespace Xrmd.Cli.Tests;

public sealed class AssemblyInspectorTests
{
    private static string TestPluginsPath => Path.Combine(AppContext.BaseDirectory, "Xrmd.TestPlugins.dll");

    [Fact]
    public void Inspect_finds_IPlugin_types_without_loading()
    {
        var before = AppDomain.CurrentDomain.GetAssemblies().Count(a => a.GetName().Name == "Xrmd.TestPlugins");

        var info = AssemblyInspector.Inspect(TestPluginsPath);

        info.Name.Should().Be("Xrmd.TestPlugins");
        info.Version.Should().Be(new Version(1, 0, 0, 0));
        info.Culture.Should().Be("neutral");
        info.PublicKeyToken.Should().MatchRegex("^[0-9a-f]{16}$");
        info.PluginTypes.Should().Contain(["Xrmd.TestPlugins.SetAttributePlugin", "Xrmd.TestPlugins.ThrowPlugin"]);
        info.PluginTypes.Should().NotContain("Xrmd.TestPlugins.NotAPlugin");
        AppDomain.CurrentDomain.GetAssemblies().Count(a => a.GetName().Name == "Xrmd.TestPlugins").Should().Be(before, "the inspector must not load into the default context");
    }

    [Fact]
    public void Inspect_of_a_file_that_is_not_an_assembly_is_a_usage_error()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        File.WriteAllText(path, "not an assembly");
        try
        {
            var act = () => AssemblyInspector.Inspect(path);
            act.Should().Throw<CliException>().Which.ExitCode.Should().Be(ExitCodes.Usage);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Inspect_finds_a_plugin_derived_from_an_abstract_IPlugin_base_and_skips_the_abstract_base(bool withSdk)
    {
        var info = AssemblyInspector.Inspect(TestPluginsPath, withSdk);

        info.PluginTypes.Should().Contain("Xrmd.TestPlugins.DerivedPlugin");
        info.PluginTypes.Should().Contain("Xrmd.TestPlugins.SetAttributePlugin");
        info.PluginTypes.Should().NotContain("Xrmd.TestPlugins.PluginBase");
        info.PluginTypes.Should().NotContain("Xrmd.TestPlugins.NotAPlugin");
    }

    /// <summary>The native plug-in types of <c>Xrmd.TestPlugins.Native.dll</c>, as the server's kind reader lists them (S.4a, Decision 12).</summary>
    private static readonly string[] NativeTypes =
    [
        "StampDescription", "Refuses", "Crashes", "LogsContext", "CreatesContact", "CreatesInParallel", "TouchesItself",
        "WaitsPastTheTimeout", "UpdatesAfterCommit", "EchoApi", "WhoAmI", "ThrowsInConstructor", "PassesAForeignValue", "Derived",
        "SwallowsAFailedCall", "ReturnsNoTask", "CancelsItsOwnCall", "WaitsOnItsToken",
    ];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Native_types_are_listed(bool withSdk)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Xrmd.TestPlugins.Native.dll");

        var info = AssemblyInspector.Inspect(path, withSdk);

        info.Name.Should().Be("Xrmd.TestPlugins.Native");
        info.Version.Should().Be(new Version(1, 0, 0, 0));
        info.Culture.Should().Be("neutral");
        info.PublicKeyToken.Should().BeEmpty();
        info.IsNative.Should().BeTrue();
        info.PluginTypes.Should().BeEquivalentTo(NativeTypes.Select(t => "Xrmd.TestPlugins.Native." + t));
        info.PluginTypes.Should().BeInAscendingOrder(StringComparer.Ordinal);
        AssemblyInspector.InspectByMetadata(path).Should().BeEquivalentTo(info);
    }

    [Fact]
    public void Sdk_assembly_is_not_native()
    {
        AssemblyInspector.Inspect(TestPluginsPath).IsNative.Should().BeFalse();
        AssemblyInspector.InspectByMetadata(TestPluginsPath).IsNative.Should().BeFalse();
    }

    [Fact]
    public async Task Register_of_an_assembly_without_plugin_types_names_both_interfaces()
    {
        using var cli = new TestCli();
        // The CLI's own assembly: a .NET assembly with no plug-in type of either kind.
        var path = typeof(CliApp).Assembly.Location;

        var code = await cli.RunAsync("plugin", "register", path);

        code.Should().Be(ExitCodes.Usage, cli.Err.ToString());
        cli.Err.ToString().Should().Contain(
            $"'{Path.GetFileName(path)}' contains no public, non-abstract class that implements Microsoft.Xrm.Sdk.IPlugin or Xrmd.Plugins.IXrmPlugin.");
        cli.Handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public void InspectByMetadata_matches_Inspect()
    {
        var expected = AssemblyInspector.Inspect(TestPluginsPath);

        var info = AssemblyInspector.InspectByMetadata(TestPluginsPath);

        info.Should().BeEquivalentTo(expected);
    }

    // Assemblies whose metadata a compiler never emits: the inspector bounds nesting and base chains as the server does, and
    // refuses them as files it cannot read (S.4a, Decision 12).

    [Fact]
    public async Task A_type_nested_in_itself_is_a_usage_error()
    {
        var crafted = new CraftedAssembly();
        var type = crafted.AddClass("Self", TypeAttributes.NestedPublic, implements: true, constructor: true);
        crafted.Nest(type, type);

        await InspectRefusedAsync(crafted.ToBytes());
    }

    [Fact]
    public async Task Two_types_nested_in_each_other_are_a_usage_error()
    {
        var crafted = new CraftedAssembly();
        var first = crafted.AddClass("First", TypeAttributes.NestedPublic, implements: true, constructor: true);
        var second = crafted.AddClass("Second", TypeAttributes.NestedPublic);
        crafted.Nest(first, second);
        crafted.Nest(second, first);

        await InspectRefusedAsync(crafted.ToBytes());
    }

    [Fact]
    public async Task Two_classes_derived_from_each_other_are_a_usage_error()
    {
        var crafted = new CraftedAssembly();
        var first = crafted.NextRow;
        crafted.AddClass("First", baseRow: first + 1, constructor: true);
        crafted.AddClass("Second", baseRow: first, constructor: true);

        await InspectRefusedAsync(crafted.ToBytes());
    }

    [Fact]
    public async Task A_base_chain_over_the_limit_is_a_usage_error()
    {
        await InspectRefusedAsync(BaseChain(AssemblyInspector.MaxTypeDepth + 1));
        await InspectRefusedAsync(BaseChain(150_000));
    }

    [Fact]
    public async Task A_base_chain_at_the_limit_is_read()
    {
        var info = await InspectPromptlyAsync(BaseChain(AssemblyInspector.MaxTypeDepth));

        info.IsNative.Should().BeTrue();
        info.PluginTypes.Should().HaveCount(AssemblyInspector.MaxTypeDepth - 1)
            .And.Contain("Crafted.Level1").And.Contain("Crafted.Level" + (AssemblyInspector.MaxTypeDepth - 1));
    }

    [Fact]
    public async Task Nesting_over_the_limit_is_a_usage_error()
    {
        await InspectRefusedAsync(Nesting(AssemblyInspector.MaxTypeDepth + 1));
    }

    [Fact]
    public async Task Nesting_at_the_limit_is_read()
    {
        var info = await InspectPromptlyAsync(Nesting(AssemblyInspector.MaxTypeDepth));

        info.PluginTypes.Should().ContainSingle().Which.Should().Be(
            "Crafted.Level0" + string.Concat(Enumerable.Range(1, AssemblyInspector.MaxTypeDepth - 1).Select(i => "+Level" + i)));
    }

    /// <summary>An abstract public class that implements the plug-in interface and <paramref name="length"/> - 1 public classes each derived from the one before.</summary>
    private static byte[] BaseChain(int length)
    {
        var crafted = new CraftedAssembly();
        var previous = crafted.AddClass("Level0", implements: true, isAbstract: true);
        for (var i = 1; i < length; i++) previous = crafted.AddClass("Level" + i, baseRow: previous, constructor: true);
        return crafted.ToBytes();
    }

    /// <summary><paramref name="depth"/> public classes, each nested in the one before; the innermost implements the plug-in interface.</summary>
    private static byte[] Nesting(int depth)
    {
        var crafted = new CraftedAssembly();
        var previous = crafted.AddClass("Level0");
        for (var i = 1; i < depth; i++)
        {
            var last = i == depth - 1;
            var type = crafted.AddClass("Level" + i, TypeAttributes.NestedPublic, implements: last, constructor: last);
            crafted.Nest(type, previous);
            previous = type;
        }

        return crafted.ToBytes();
    }

    /// <summary>Inspects <paramref name="content"/> from a file, both ways, within 10 seconds; the metadata read is the one asserted.</summary>
    private static async Task<InspectedAssembly> InspectPromptlyAsync(byte[] content)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        await File.WriteAllBytesAsync(path, content);
        try
        {
            var inspected = await Task.Run(() => AssemblyInspector.Inspect(path, withSdk: true)).WaitAsync(TimeSpan.FromSeconds(10));
            var byMetadata = await Task.Run(() => AssemblyInspector.InspectByMetadata(path)).WaitAsync(TimeSpan.FromSeconds(10));
            byMetadata.Should().BeEquivalentTo(inspected);
            return byMetadata;
        }
        finally { File.Delete(path); }
    }

    private static async Task InspectRefusedAsync(byte[] content)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        await File.WriteAllBytesAsync(path, content);
        try
        {
            foreach (var inspect in new Func<InspectedAssembly>[] { () => AssemblyInspector.Inspect(path, withSdk: true), () => AssemblyInspector.InspectByMetadata(path) })
            {
                var act = () => Task.Run(inspect).WaitAsync(TimeSpan.FromSeconds(10));
                (await act.Should().ThrowAsync<CliException>()).Which.ExitCode.Should().Be(ExitCodes.Usage);
            }
        }
        finally { File.Delete(path); }
    }
}
