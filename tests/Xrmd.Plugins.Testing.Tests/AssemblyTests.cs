using FluentAssertions;
using Xrmd.Plugins.Testing;

namespace Xrmd.Plugins.Testing.Tests;

public sealed class AssemblyTests
{
    private static readonly System.Reflection.Assembly Kit = typeof(PluginRunner).Assembly;

    [Fact]
    public void References_only_Xrmd_Plugins_and_the_base_library()
    {
        var names = Kit.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        names.Should().Contain("Xrmd.Plugins");
        names.Should().OnlyContain(n => n == "Xrmd.Plugins" || n.StartsWith("System.", StringComparison.Ordinal) || n == "System"
            || n == "netstandard" || n == "mscorlib");
    }

    [Fact]
    public void Type_list_is_the_kits()
    {
        var types = Kit.GetExportedTypes();

        types.Select(t => t.FullName).Should().BeEquivalentTo(
            "Xrmd.Plugins.Testing.PluginContextBuilder", "Xrmd.Plugins.Testing.InMemoryRecordService", "Xrmd.Plugins.Testing.TestPluginLog",
            "Xrmd.Plugins.Testing.RecordCall", "Xrmd.Plugins.Testing.PluginValues", "Xrmd.Plugins.Testing.PluginRunner");
        types.Should().OnlyContain(t => t.IsSealed, "every class is sealed, the static ones included");
        types.Where(t => t.IsAbstract).Select(t => t.Name).Should().BeEquivalentTo("PluginValues", "PluginRunner");
    }

    [Fact]
    public void Version_is_1_0_0_0()
    {
        Kit.GetName().Version.Should().Be(new Version(1, 0, 0, 0));
    }
}
