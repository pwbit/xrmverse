using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xrmd.Abstractions;
using Xrmd.Model.Messages;
using MR = Xrmd.Model.Records;
using Xrmd.Pipeline.Webhooks;

namespace Xrmd.Pipeline.Tests.Sdk;

public class SdkChainEdgeTests
{
    /// <summary>A chain handle that is not the SDK mirror.</summary>
    private sealed class OtherMirror : IChainMirror;

    [Fact]
    public void The_chain_edge_refuses_a_chain_mirror_of_another_kind()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);
        var context = new StepContext { MessageName = "Update", PrimaryEntityName = "account", Stage = 40 };
        context.InputParameters["Target"] = new MR.Record("account", Guid.NewGuid()) { ["name"] = "n" };

        ((Action)(() => edge.HasTwin(new OtherMirror(), new MR.Record("account")))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.WriteOut(new OtherMirror(), new MR.Record("account")))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.TypeName(new OtherMirror(), 1))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.SyncHeld(new OtherMirror(), context))).Should().ThrowExactly<InvalidCastException>();
    }
}
