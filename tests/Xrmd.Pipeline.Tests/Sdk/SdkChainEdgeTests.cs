using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Model.Messages;
using MR = Xrmd.Model.Records;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Webhooks;

namespace Xrmd.Pipeline.Tests.Sdk;

public class SdkChainEdgeTests
{
    /// <summary>A chain handle that is not the SDK mirror.</summary>
    private sealed class OtherMirror : IChainMirror;

    [Fact]
    public async Task The_chain_edge_refuses_a_chain_mirror_of_another_kind()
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
        ((Action)(() => edge.IsPlainTwin(new OtherMirror(), new MR.Record("account")))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.ProjectImage(new OtherMirror(), new MR.Record("account"), null))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.ImageAsync(new OtherMirror(), null!, new MR.RecordReference { LogicalName = "account", Id = Guid.NewGuid() },
            null, null!, CancellationToken.None))).Should().ThrowExactly<InvalidCastException>();
        await ((Func<Task>)(() => edge.SendWebhookAsync(new OtherMirror(),
                new WebhookEndpoint(Guid.NewGuid(), "hook", new Uri("https://localhost/hook"), 0, null), context, "org",
                CancellationToken.None)))
            .Should().ThrowExactlyAsync<InvalidCastException>();
        var request = new Request { Name = "Update" };
        ((Action)(() => edge.HoldLevel(new OtherMirror(), request))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.ReleaseLevel(new OtherMirror(), request, owned: true))).Should().ThrowExactly<InvalidCastException>();
        await ((Func<Task>)(() => edge.CoreAsync(new OtherMirror(), null!, request, null!, CancellationToken.None)))
            .Should().ThrowExactlyAsync<InvalidCastException>();
        var response = new Response { Name = "Create" };
        var api = new CustomApiDefinition(Guid.NewGuid(), "new_prApi", 0, null, false, false, 0, null, null, [], []);
        ((Action)(() => edge.CustomActionResponse(new OtherMirror(), "new_prAction"))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.ExecuteWorkflowResponse(new OtherMirror(), Guid.NewGuid()))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.UpsertResponse(new OtherMirror(), true, "pb_pipe", Guid.NewGuid()))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.BulkResponse(new OtherMirror(), "CreateMultiple", [response]))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.IsUnread(new OtherMirror(), response))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.ReadIn(new OtherMirror(), response))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.CompleteCustomApi(new OtherMirror(), api, new ParameterBag(), new SortedSet<string>())))
            .Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.KeepResultInstances(new OtherMirror(), response, new ParameterBag(), key => key)))
            .Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.CreatedId(new OtherMirror(), response))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.UpsertedId(new OtherMirror(), response))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.CreatedIds(new OtherMirror(), response))).Should().ThrowExactly<InvalidCastException>();
    }

    [Fact]
    public void The_answers_of_stage_30_are_unread_shells_of_todays_typed_responses()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);
        var mirror = new SdkMirror();
        var workflowId = Guid.NewGuid();
        var upsertedId = Guid.NewGuid();
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();

        var action = edge.CustomActionResponse(mirror, "new_prAction");
        var workflow = edge.ExecuteWorkflowResponse(mirror, workflowId);
        var upsert = edge.UpsertResponse(mirror, true, "pb_pipe", upsertedId);
        var first = new Response { Name = "Create" };
        var second = new Response { Name = "Create" };
        mirror.Pair(first, new CreateResponse { ResponseName = "Create", Results = { ["id"] = firstId } });
        mirror.Pair(second, new CreateResponse { ResponseName = "Create", Results = { ["id"] = secondId } });
        var bulk = edge.BulkResponse(mirror, "CreateMultiple", [first, second]);

        foreach (var answer in new[] { action, workflow, upsert, bulk }) edge.IsUnread(mirror, answer).Should().BeTrue();
        mirror.TryGetSdk(action, out var actionTwin).Should().BeTrue();
        actionTwin.Should().BeOfType<OrganizationResponse>().Which.ResponseName.Should().Be("new_prAction");
        mirror.TryGetSdk(workflow, out var workflowTwin).Should().BeTrue();
        workflowTwin.Should().BeOfType<ExecuteWorkflowResponse>().Which.Results["Id"].Should().Be(workflowId);
        mirror.TryGetSdk(upsert, out var upsertTwin).Should().BeTrue();
        var typedUpsert = upsertTwin.Should().BeOfType<UpsertResponse>().Subject;
        typedUpsert.Results["RecordCreated"].Should().Be(true);
        typedUpsert.Results["Target"].Should().BeOfType<EntityReference>()
            .Which.Should().Match<EntityReference>(r => r.LogicalName == "pb_pipe" && r.Id == upsertedId);
        mirror.TryGetSdk(bulk, out var bulkTwin).Should().BeTrue();
        bulkTwin.Should().BeOfType<CreateMultipleResponse>().Which.Results["Ids"].Should().BeEquivalentTo(new[] { firstId, secondId },
            o => o.WithStrictOrdering());
        mirror.SyncCount.Should().Be(0);

        edge.CreatedIds(mirror, bulk).Should().Equal(firstId, secondId);
        edge.IsUnread(mirror, bulk).Should().BeTrue();
        edge.CreatedIds(mirror, null).Should().BeNull();

        edge.ReadIn(mirror, upsert).Should().BeSameAs(upsert);
        edge.IsUnread(mirror, upsert).Should().BeFalse();
        upsert.Results["RecordCreated"].Should().Be(true);
        edge.UpsertedId(mirror, upsert).Should().Be(upsertedId);

        ((Action)(() => edge.ReadIn(mirror, new Response { Name = "x" }))).Should().ThrowExactly<InvalidOperationException>();
    }

    [Fact]
    public void A_level_is_held_once_and_read_back_on_release()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);
        var mirror = new SdkMirror();
        var sdk = new UpdateRequest { Target = new Entity("account", Guid.NewGuid()) { ["name"] = "a" } };
        var model = mirror.In(sdk)!;

        edge.HoldLevel(mirror, model).Should().BeTrue();
        edge.HoldLevel(mirror, model).Should().BeFalse();

        sdk.Target["name"] = "core";
        edge.SyncHeld(mirror, new StepContext { InputParameters = model.Parameters });
        ((MR.Record)model.Parameters["Target"]!)["name"].Should().Be("core");

        sdk.Target["name"] = "back";
        edge.ReleaseLevel(mirror, model, owned: true);
        ((MR.Record)model.Parameters["Target"]!)["name"].Should().Be("back");
        edge.HoldLevel(mirror, model).Should().BeTrue();
        edge.ReleaseLevel(mirror, model, owned: true);

        ((Action)(() => edge.HoldLevel(mirror, new Request { Name = "Update" }))).Should().ThrowExactly<InvalidOperationException>();
    }
}
