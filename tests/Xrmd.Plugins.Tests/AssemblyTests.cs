using FluentAssertions;
using Xrmd.Plugins;

namespace Xrmd.Plugins.Tests;

public sealed class AssemblyTests
{
    [Fact]
    public void Assembly_version_is_major_only()
    {
        typeof(IXrmPlugin).Assembly.GetName().Version.Should().Be(new Version(1, 0, 0, 0));
    }

    [Fact]
    public void References_only_the_base_library()
    {
        var names = typeof(IXrmPlugin).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        names.Should().NotBeEmpty();
        names.Should().OnlyContain(n => n.StartsWith("System.", StringComparison.Ordinal) || n == "System"
            || n == "netstandard" || n == "mscorlib");
    }

    [Fact]
    public void Every_type_is_public_and_classes_are_sealed_but_the_plugin_exception()
    {
        var types = typeof(IXrmPlugin).Assembly.GetTypes()
            .Where(t => t.Namespace == "Xrmd.Plugins" && !t.Name.StartsWith('<'))
            .ToList();

        types.Should().OnlyContain(t => t.IsPublic, "the package has no internal types");
        types.Where(t => t.IsClass && t != typeof(PluginException)).Should().OnlyContain(t => t.IsSealed);
        types.Select(t => t.Name).Should().BeEquivalentTo(new[]
        {
            "IXrmPlugin", "PipelineStage", "PluginContext", "CallerInfo", "ParameterBag", "Record", "RecordRef", "Money", "Choice",
            "ChoiceList", "RecordRefList", "RecordList", "AliasedValue", "IRecordService", "IPluginLog", "PluginException",
            "RecordServiceException", "Query", "FilterMode", "Filter", "Condition", "Comparison", "Sort", "JoinMode", "Join",
        });
    }

    [Fact]
    public void Stages_carry_the_pipeline_numbers()
    {
        ((int)PipelineStage.PreValidation).Should().Be(10);
        ((int)PipelineStage.PreOperation).Should().Be(20);
        ((int)PipelineStage.MainOperation).Should().Be(30);
        ((int)PipelineStage.PostOperation).Should().Be(40);
    }
}
