using FluentAssertions;
using Xrmd.Pipeline.Native;

namespace Xrmd.Pipeline.Tests.Native;

/// <summary>The registration rules of a native plug-in assembly and its types (S.4a, Decision 7).</summary>
public sealed class NativePluginRulesTests
{
    private static readonly Version Host = new(1, 0, 0, 0);

    private static NativeAssemblyInfo Info(Version? version = null, IReadOnlyList<string>? sdk = null) =>
        new("Acme.Plugins", true, version ?? Host, sdk ?? [], ["Acme.Plugins.Stamp"], ["Acme.Plugins.NeedsValue"]);

    [Fact]
    public void Sdk_reference_is_refused_with_the_names()
    {
        NativePluginRules.AssemblyProblem(Info(sdk: ["Microsoft.Xrm.Sdk", "Microsoft.Crm.Sdk.Proxy"]), Host).Should().Be(
            "The assembly 'Acme.Plugins' references Xrmd.Plugins and the Microsoft SDK (Microsoft.Xrm.Sdk, Microsoft.Crm.Sdk.Proxy): " +
            "a plug-in assembly is built on one of them only.");
    }

    [Fact]
    public void Other_major_is_refused()
    {
        NativePluginRules.AssemblyProblem(Info(new Version(2, 0, 0, 0)), Host).Should().Be(
            "The assembly 'Acme.Plugins' is built against Xrmd.Plugins 2.0.0.0; this server accepts plug-ins built against Xrmd.Plugins 1.x.");
        NativePluginRules.AssemblyProblem(Info(new Version(0, 9, 0, 0)), Host).Should().Be(
            "The assembly 'Acme.Plugins' is built against Xrmd.Plugins 0.9.0.0; this server accepts plug-ins built against Xrmd.Plugins 1.x.");
    }

    [Fact]
    public void Same_major_passes()
    {
        NativePluginRules.AssemblyProblem(Info(new Version(1, 4, 0, 0)), Host).Should().BeNull();
        NativePluginRules.AssemblyProblem(Info(), Host).Should().BeNull();
    }

    [Fact]
    public void Type_problems_name_the_type_and_the_assembly()
    {
        NativePluginRules.TypeProblem(Info(), "Acme.Plugins.Stamp").Should().BeNull();
        NativePluginRules.TypeProblem(Info(), "Acme.Plugins.Missing").Should().Be(
            "Plug-in type 'Acme.Plugins.Missing' was not found in assembly 'Acme.Plugins' or does not implement Xrmd.Plugins.IXrmPlugin.");
        NativePluginRules.TypeProblem(Info(), "Acme.Plugins.NeedsValue").Should().Be(
            "Plug-in type 'Acme.Plugins.NeedsValue' in assembly 'Acme.Plugins' has no public parameterless constructor: " +
            "a native plug-in reads its configuration from PluginContext.Configuration.");
    }

    [Fact]
    public void Workflow_activity_text_and_host_version()
    {
        NativePluginRules.NoWorkflowActivity.Should().Be("A native plug-in assembly has no custom workflow activities.");
        NativePluginRules.HostVersion.Should().Be(new Version(1, 0, 0, 0));
    }
}
