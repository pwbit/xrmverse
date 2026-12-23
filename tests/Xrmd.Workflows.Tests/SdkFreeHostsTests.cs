using FluentAssertions;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Model.Records;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Workflows.Engine;
using Xrmd.Workflows.Xaml;

namespace Xrmd.Workflows.Tests;

/// <summary>
/// The plug-in step host and the custom activity host of an organization on the xrmverse SDK (S.2i3c2, Decision 5) refuse with an
/// existing text.
/// </summary>
public class SdkFreeHostsTests
{
    [Fact]
    public async Task The_step_host_refuses()
    {
        var host = new SdkFreePluginStepHost();

        host.RunAsync(null!, null!, null!, null!, null!, CancellationToken.None).IsFaulted.Should().BeTrue();
        var act = () => host.RunAsync(null!, null!, null!, null!, null!, CancellationToken.None);

        var fault = (await act.Should().ThrowAsync<XrmdFaultException>()).Which;
        fault.HttpStatus.Should().Be(400);
        fault.ErrorCode.Should().Be(ErrorCodes.FeatureNotAvailable);
        fault.Message.Should().Be(SdkFreeMessages.PluginAssembly);
    }

    [Fact]
    public async Task The_custom_activity_host_refuses()
    {
        var host = new SdkFreeCustomActivityHost();
        var run = new WorkflowRun
        {
            Workflow = new WorkflowRow { Id = Guid.NewGuid(), Name = "Flow", Category = 0 },
            Primary = new RecordReference { LogicalName = "account", Id = Guid.NewGuid() },
            Caller = new Caller(Guid.NewGuid(), Guid.NewGuid()),
            Invocation = new InvocationContext(new Caller(Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(), 1, null, null, Guid.NewGuid()),
        };
        var step = new CustomActivityStep("0", "Custom", "Contoso.Activities.Stamp", "Contoso.Activities",
            new Dictionary<string, ValueExpr>(), new Dictionary<string, string>());

        host.RunAsync(step, new Dictionary<string, object?>(), run, null!, CancellationToken.None).IsFaulted.Should().BeTrue();
        var act = () => host.RunAsync(step, new Dictionary<string, object?>(), run, null!, CancellationToken.None);

        var fault = (await act.Should().ThrowAsync<XrmdFaultException>()).Which;
        fault.HttpStatus.Should().Be(400);
        fault.ErrorCode.Should().Be(ErrorCodes.InvalidArgument);
        fault.Message.Should().Be(
            "Workflow 'Flow': the step '0 (Custom)': custom workflow activities need the Microsoft workflow SDK: run xrmd sdk install");
        (await host.ArgumentsAsync(Guid.NewGuid(), 1, "Contoso.Activities.Stamp", CancellationToken.None)).Should().BeNull();
    }
}
