using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Model.Messages;
using MR = Xrmd.Model.Records;
using Xrmd.Core.Errors;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Sandbox;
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
        var entry = new SdkEntry(new WhoAmIRequest(), null);
        ((Action)(() => edge.EnterParent(new OtherMirror(), context))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.LeaveParent(new OtherMirror(), context))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.CrossIn(new OtherMirror(), entry))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.Bind(new OtherMirror(), entry, new Request { Name = "WhoAmI" }))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.SetStateResponse(new OtherMirror()))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.NestedEntry(new OtherMirror(), new Request { Name = "Update" }))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.InnerEntry(new OtherMirror(), new Request { Name = "Create" }, null))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.ModelEntry(new Request { Name = "Create" }, Invocation() with { Mirror = new OtherMirror() })))
            .Should().ThrowExactly<InvalidCastException>();
    }

    private static InvocationContext Invocation() =>
        new(new Caller(Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(), 1, null, null, Guid.NewGuid());

    /// <summary>An entry handle that is not the SDK entry.</summary>
    private sealed class OtherEntry : IChainEntry
    {
        public string Name => "WhoAmI";
    }

    [Fact]
    public void The_chain_edge_refuses_an_entry_of_another_kind()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);
        var mirror = new SdkMirror();

        ((Action)(() => edge.CrossIn(mirror, new OtherEntry()))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.Bind(mirror, new OtherEntry(), new Request { Name = "WhoAmI" }))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => edge.SetStateUpdate(new OtherEntry()))).Should().ThrowExactly<InvalidCastException>();
    }

    [Fact]
    public void SetState_becomes_todays_update()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);
        var id = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var state = new OptionSetValue(1);
        var status = new OptionSetValue(2);
        var request = new SetStateRequest
        {
            EntityMoniker = new EntityReference("account", id), State = state, Status = status, RequestId = requestId,
        };

        var entry = edge.SetStateUpdate(new SdkEntry(request, null));

        entry.Name.Should().Be("Update");
        var update = ((SdkEntry)entry).Request.Should().BeOfType<UpdateRequest>().Subject;
        update.RequestId.Should().Be(requestId);
        update.Target.LogicalName.Should().Be("account");
        update.Target.Id.Should().Be(id);
        update.Target["statecode"].Should().BeSameAs(state);
        update.Target["statuscode"].Should().BeSameAs(status);
        AuditActionHintSdk.Of(update).Should().Be(Xrmd.Audit.AuditActions.SetState);

        request.Status = new OptionSetValue(-1);
        var byDefault = (UpdateRequest)((SdkEntry)edge.SetStateUpdate(new SdkEntry(request, null))).Request;
        byDefault.Target.Attributes.ContainsKey("statuscode").Should().BeFalse();
        byDefault.Target["statecode"].Should().BeSameAs(state);

        var missing = new SetStateRequest { State = state, Status = status };
        var fault = ((Action)(() => edge.SetStateUpdate(new SdkEntry(missing, null)))).Should().ThrowExactly<XrmdFaultException>().Which;
        fault.HttpStatus.Should().Be(400);
        fault.Message.Should().Be("Required parameter 'EntityMoniker' of request 'SetState' is missing or not a EntityReference.");

        var mirror = new SdkMirror();
        var answer = edge.SetStateResponse(mirror);
        mirror.IsUnread(answer).Should().BeTrue();
        mirror.TryGetSdk(answer, out var twin).Should().BeTrue();
        twin.Should().BeOfType<SetStateResponse>().Which.ResponseName.Should().Be("SetState");
    }

    [Fact]
    public void SetState_with_a_parameter_of_another_type_is_a_400()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);
        var request = new SetStateRequest { EntityMoniker = new EntityReference("account", Guid.NewGuid()), Status = new OptionSetValue(2) };
        request.Parameters["State"] = 1;

        var fault = ((Action)(() => edge.SetStateUpdate(new SdkEntry(request, null)))).Should().ThrowExactly<XrmdFaultException>().Which;

        fault.HttpStatus.Should().Be(400);
        fault.Message.Should().Be("Required parameter 'State' of request 'SetState' is missing or not a OptionSetValue.");
    }

    [Fact]
    public void LeaveParent_leaves_a_context_never_lent_untouched()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);
        var mirror = new SdkMirror();
        var idle = new StepContext { MessageName = "Update", PrimaryEntityName = "account", Stage = 20 };
        var target = new MR.Record("account", Guid.NewGuid()) { ["name"] = "n" };
        idle.InputParameters["Target"] = target;

        edge.LeaveParent(mirror, idle);

        idle.InputParameters["Target"].Should().BeSameAs(target);
        target["name"].Should().Be("n");
        mirror.TryGetSdk(idle, out _).Should().BeFalse();
        mirror.TryGetSdk(target, out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_parent_is_synced_and_refreshed_only_when_running()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);
        var mirror = new SdkMirror();
        var idle = new StepContext { MessageName = "Update", PrimaryEntityName = "account", Stage = 20 };
        var idleTarget = new MR.Record("account", Guid.NewGuid()) { ["name"] = "n" };
        idle.InputParameters["Target"] = idleTarget;

        edge.EnterParent(mirror, idle).Should().BeFalse();
        idle.InputParameters["Target"].Should().BeSameAs(idleTarget);
        idleTarget["name"].Should().Be("n");

        var parent = new StepContext { MessageName = "Update", PrimaryEntityName = "account", Stage = 20 };
        parent.InputParameters["Target"] = new MR.Record("account", Guid.NewGuid()) { ["name"] = "n" };
        await SdkChainEdge.LendViewAsync(parent, mirror, view =>
        {
            ((Entity)view.InputParameters["Target"])["name"] = "view";

            edge.EnterParent(mirror, parent).Should().BeTrue();
            ((MR.Record)parent.InputParameters["Target"]!)["name"].Should().Be("view");

            ((MR.Record)parent.InputParameters["Target"]!)["name"] = "model";
            edge.LeaveParent(mirror, parent);
            ((Entity)view.InputParameters["Target"])["name"].Should().Be("model");
            return Task.FromResult(0);
        });
    }

    [Fact]
    public void The_crossing_reads_in_once_and_binds_the_bag()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);
        var mirror = new SdkMirror();

        var crossed = new Request { Name = "WhoAmI" };
        var sdkCrossed = new WhoAmIRequest();
        edge.CrossIn(mirror, new SdkEntry(sdkCrossed, crossed)).Should().BeSameAs(crossed);
        mirror.TryGetModel(sdkCrossed, out _).Should().BeFalse();

        var request = new UpdateRequest { Target = new Entity("account", Guid.NewGuid()) { ["name"] = "n" } };
        AuditActionHintSdk.Mark(request, Xrmd.Audit.AuditActions.SetState);
        var entry = new SdkEntry(request, null);
        var model = edge.CrossIn(mirror, entry);
        mirror.TryGetModel(request, out var twin).Should().BeTrue();
        twin.Should().BeSameAs(model);
        AuditActionHint.Of(model).Should().Be(Xrmd.Audit.AuditActions.SetState);

        edge.Bind(mirror, entry, model);
        SdkMirror.For(model).Should().BeSameAs(mirror);
        mirror.TryGetModel(request.Parameters, out var bag).Should().BeTrue();
        bag.Should().BeSameAs(model.Parameters);

        var second = new OrganizationRequest("Update") { Parameters = request.Parameters };
        var secondEntry = new SdkEntry(second, null);
        var secondModel = edge.CrossIn(mirror, secondEntry);
        edge.Bind(mirror, secondEntry, secondModel);
        secondModel.Parameters.Should().BeSameAs(model.Parameters);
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

    [Fact]
    public void A_level_not_owned_is_read_back_and_stays_held()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);
        var mirror = new SdkMirror();
        var sdk = new UpdateRequest { Target = new Entity("account", Guid.NewGuid()) { ["name"] = "a" } };
        var model = mirror.In(sdk)!;
        edge.HoldLevel(mirror, model).Should().BeTrue();

        sdk.Target["name"] = "inner";
        edge.ReleaseLevel(mirror, model, owned: false);
        ((MR.Record)model.Parameters["Target"]!)["name"].Should().Be("inner");
        edge.HoldLevel(mirror, model).Should().BeFalse("a release that does not own the level leaves it held");

        sdk.Target["name"] = "still held";
        edge.SyncHeld(mirror, new StepContext { InputParameters = model.Parameters });
        ((MR.Record)model.Parameters["Target"]!)["name"].Should().Be("still held");
        edge.ReleaseLevel(mirror, model, owned: true);
        edge.HoldLevel(mirror, model).Should().BeTrue();
        edge.ReleaseLevel(mirror, model, owned: true);
    }

    /// <summary>A core that knows no message and answers with a model response of its own.</summary>
    private sealed class OwnAnswerCore(Response answer) : IPipelineCore
    {
        public Task<Response> ExecuteCoreAsync(Request request, CoreCall call, CancellationToken ct) => Task.FromResult(answer);

        public bool IsCoreMessage(string messageName) => false;

        public IReadOnlyCollection<string> WrittenEntities(Request request) => [];

        public bool IsNonPipelineMessage(string messageName) => false;

        public Task<Response> ExecuteNonPipelineAsync(Request request, Caller caller, DataSession session, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> LockExistsAsync(MR.RecordReference target, DataSession session, CancellationToken ct) => throw new NotSupportedException();

        public Task<MR.Record?> RetrieveImageAsync(MR.RecordReference target, string[]? attributes, DataSession session, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Caller> ResolveUserAsync(Guid systemUserId, DataSession session, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Guid> SystemUserIdAsync(DataSession session, CancellationToken ct) => throw new NotSupportedException();

        public Task<(Guid Id, string Name)> OrganizationAsync(DataSession session, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> PluginTraceLogSettingAsync(DataSession session, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_core_answer_without_a_twin_is_written_out()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);
        var mirror = new SdkMirror();
        var own = new Response { Name = "new_prOwn" };
        own.Results["Text"] = "answered";

        var answer = await edge.CoreAsync(mirror, new OwnAnswerCore(own), new Request { Name = "new_prOwn" }, new CoreCall(null!, null!),
            CancellationToken.None);

        answer.Should().BeSameAs(own);
        mirror.TryGetSdk(answer, out var twin).Should().BeTrue();
        var sdk = twin.Should().BeAssignableTo<OrganizationResponse>().Subject;
        sdk.ResponseName.Should().Be("new_prOwn");
        sdk.Results["Text"].Should().Be("answered");
        edge.IsUnread(mirror, answer).Should().BeFalse();
    }

    [Fact]
    public void A_kept_output_instance_stays_the_result_and_a_changed_one_does_not()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);
        var mirror = new SdkMirror();
        var response = new Response { Name = "new_prApi" };
        var sdkResponse = new OrganizationResponse { ResponseName = "new_prApi" };
        mirror.Pair(response, sdkResponse);
        var kept = new Entity("account", Guid.NewGuid()) { ["name"] = "kept" };
        var stepOutput = new ParameterCollection { ["Kept"] = kept, ["Changed"] = new Entity("account", Guid.NewGuid()) };
        var outputs = mirror.In(stepOutput)!;
        outputs["Changed"] = new MR.Record("account", Guid.NewGuid());

        edge.KeepResultInstances(mirror, response, outputs, key => "result:" + key);

        sdkResponse.Results.Keys.Should().Equal("result:Kept");
        sdkResponse.Results["result:Kept"].Should().BeSameAs(kept);
    }

    [Fact]
    public void A_custom_api_answer_is_completed_to_its_declared_properties()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);
        var mirror = new SdkMirror();
        var api = new CustomApiDefinition(Guid.NewGuid(), "new_prApi", 0, null, false, false, 0, null, null, [],
            [new CustomApiField("Text", Xrmd.Metadata.CustomApiType.String, null, false),
                new CustomApiField("Count", Xrmd.Metadata.CustomApiType.Integer, null, false)]);
        var outputs = new ParameterBag { ["Text"] = "set", ["Extra"] = "undeclared" };
        var dropped = new SortedSet<string>(StringComparer.Ordinal);

        edge.CompleteCustomApi(mirror, api, outputs, dropped);

        dropped.Should().Equal("Extra");
        outputs.Keys.Should().BeEquivalentTo("Text", "Count");
        outputs["Text"].Should().Be("set");
        outputs["Count"].Should().Be(0);
    }

    [Fact]
    public void The_created_id_is_read_from_the_twin_of_the_answer()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);
        var mirror = new SdkMirror();
        var id = Guid.NewGuid();
        var created = new Response { Name = "Create" };
        mirror.Pair(created, new CreateResponse { ResponseName = "Create", Results = { ["id"] = id } });
        var other = new Response { Name = "Update" };
        mirror.Pair(other, new UpdateResponse { ResponseName = "Update" });

        edge.CreatedId(mirror, created).Should().Be(id);
        edge.CreatedId(mirror, other).Should().BeNull();
    }

    [Fact]
    public void The_inner_and_nested_entries_are_todays_requests()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);
        var mirror = new SdkMirror();

        // A nested request the core paired: its SDK twin; one without a twin: the request written out (a plain request of its name).
        var pairedSdk = new UpdateRequest { Target = new Entity("account", Guid.NewGuid()) { ["name"] = "n" } };
        var paired = mirror.In(pairedSdk)!;
        ((SdkEntry)edge.NestedEntry(mirror, paired)).Request.Should().BeSameAs(pairedSdk);
        var unpaired = new Request
        {
            Name = "Delete", Parameters = { ["Target"] = new MR.RecordReference { LogicalName = "account", Id = Guid.NewGuid() } },
        };
        var nested = (SdkEntry)edge.NestedEntry(mirror, unpaired);
        nested.Request.RequestName.Should().Be("Delete");
        nested.Request.Parameters["Target"].Should().BeOfType<EntityReference>().Which.LogicalName.Should().Be("account");
        nested.Crossed.Should().BeNull();
        mirror.TryGetSdk(unpaired, out var unpairedTwin).Should().BeTrue();
        unpairedTwin.Should().BeSameAs(nested.Request);

        // An inner Create: today's typed request, its RequestId, each parameter's SDK twin, seen once by the seam.
        var heldReference = new EntityReference("account", Guid.NewGuid());
        var reference = (MR.RecordReference)mirror.In(heldReference)!;
        var requestId = Guid.NewGuid();
        var create = new Request
        {
            Name = "Create", RequestId = requestId,
            Parameters = { ["Target"] = new MR.Record("contact") { ["parentcustomerid"] = reference }, ["Ref"] = reference, ["Flag"] = true },
        };
        var seen = new List<OrganizationRequest>();
        SdkChainEdge.InnerRequest.Value = seen.Add;
        SdkEntry inner;
        try
        {
            inner = (SdkEntry)edge.InnerEntry(mirror, create, null);
        }
        finally
        {
            SdkChainEdge.InnerRequest.Value = null;
        }
        seen.Should().ContainSingle().Which.Should().BeSameAs(inner.Request);
        inner.Crossed.Should().BeNull();
        var createSdk = inner.Request.Should().BeOfType<CreateRequest>().Subject;
        createSdk.RequestId.Should().Be(requestId);
        createSdk.Parameters["Ref"].Should().BeSameAs(heldReference);
        createSdk.Parameters["Flag"].Should().Be(true);
        createSdk.Target.LogicalName.Should().Be("contact");
        createSdk.Target["parentcustomerid"].Should().BeSameAs(heldReference);

        // An Upsert's copy of its Target: the copy's twin holds the instances of the outer Target's twin.
        var outerSdk = new Entity("account", Guid.NewGuid()) { ["name"] = "outer", ["primarycontactid"] = new EntityReference("contact", Guid.NewGuid()) };
        var outer = (MR.Record)mirror.In(outerSdk)!;
        var copy = new MR.Record("account", outer.Id) { ["name"] = "outer", ["primarycontactid"] = outer["primarycontactid"] };
        var upsert = new Request { Name = "Upsert", Parameters = { ["Target"] = copy } };
        var upsertSdk = ((SdkEntry)edge.InnerEntry(mirror, upsert, outer)).Request.Should().BeOfType<UpsertRequest>().Subject;
        mirror.TryGetSdk(copy, out var copyTwin).Should().BeTrue();
        upsertSdk.Target.Should().BeSameAs(copyTwin);
        upsertSdk.Target.Should().NotBeSameAs(outerSdk);
        upsertSdk.Target["primarycontactid"].Should().BeSameAs(outerSdk["primarycontactid"]);
        upsertSdk.Target["name"].Should().BeSameAs(outerSdk["name"]);

        // An inner Update: today's typed request, its Target the twin the chain holds.
        var heldTarget = new Entity("account", Guid.NewGuid()) { ["name"] = "held" };
        var updateTarget = (MR.Record)mirror.In(heldTarget)!;
        var update = new Request { Name = "Update", RequestId = requestId, Parameters = { ["Target"] = updateTarget } };
        var updateSdk = ((SdkEntry)edge.InnerEntry(mirror, update, null)).Request.Should().BeOfType<UpdateRequest>().Subject;
        updateSdk.RequestId.Should().Be(requestId);
        updateSdk.Target.Should().BeSameAs(heldTarget);

        // An Upsert's copy that already has a twin: that twin, not paired again.
        var twinnedSdk = new Entity("account", outer.Id) { ["name"] = "twinned" };
        var twinned = (MR.Record)mirror.In(twinnedSdk)!;
        var again = new Request { Name = "Upsert", Parameters = { ["Target"] = twinned } };
        var againSdk = ((SdkEntry)edge.InnerEntry(mirror, again, outer)).Request.Should().BeOfType<UpsertRequest>().Subject;
        againSdk.Target.Should().BeSameAs(twinnedSdk);
        mirror.TryGetSdk(twinned, out var twinnedTwin).Should().BeTrue();
        twinnedTwin.Should().BeSameAs(twinnedSdk);
        againSdk.Target["name"].Should().Be("twinned");

        ((Action)(() => edge.InnerEntry(mirror, new Request { Name = "Delete" }, null))).Should().ThrowExactly<InvalidOperationException>()
            .WithMessage("'Delete' is not the message of an inner execution.");

        // The model entry: the request is registered with the chain's mirror, and the crossing gives the request itself.
        var model = new Request { Name = "Create", Parameters = { ["Target"] = new MR.Record("account") { ["name"] = "m" } } };
        var (chain, entry) = edge.ModelEntry(model, Invocation() with { Mirror = mirror });
        chain.Should().BeSameAs(mirror);
        SdkMirror.For(model).Should().BeSameAs(mirror);
        mirror.TryGetSdk(model, out var modelTwin).Should().BeTrue();
        ((SdkEntry)entry).Request.Should().BeSameAs(modelTwin);
        ((SdkEntry)entry).Request.Should().BeOfType<CreateRequest>();
        edge.CrossIn(chain, entry).Should().BeSameAs(model);
    }

    /// <summary>
    /// S.2i3b3a (Decision 2): the twins of a bulk fan-out's targets hold one SDK object for a model value several targets share, and
    /// each target is read in and written out by its index; a target that is not a record has no twin.
    /// </summary>
    [Fact]
    public void The_bulk_twins_share_one_sdk_value_per_model_value()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);
        var c = new MR.ChoiceValue(1);
        var r1 = new MR.Record("account", Guid.NewGuid()) { ["x"] = c };
        var r2 = new MR.Record("account", Guid.NewGuid()) { ["x"] = c };
        var r3 = new MR.Record("account", Guid.NewGuid()) { ["x"] = new MR.ChoiceValue(1) };
        var reference = new MR.RecordReference { LogicalName = "account", Id = Guid.NewGuid() };

        var twins = edge.BulkTwins([r1, r2, r3, reference]);
        var m = ModelRequestChainSdk.MirrorOf(twins.Chain);

        m.TryGetSdk(r1, out var t1).Should().BeTrue();
        m.TryGetSdk(r2, out var t2).Should().BeTrue();
        m.TryGetSdk(r3, out var t3).Should().BeTrue();
        var twin1 = t1.Should().BeOfType<Entity>().Subject;
        var twin2 = t2.Should().BeOfType<Entity>().Subject;
        var twin3 = t3.Should().BeOfType<Entity>().Subject;
        twin1["x"].Should().BeOfType<OptionSetValue>().Which.Value.Should().Be(1);
        twin2["x"].Should().BeSameAs(twin1["x"]);
        twin3["x"].Should().BeOfType<OptionSetValue>().Which.Value.Should().Be(1);
        twin3["x"].Should().NotBeSameAs(twin1["x"]);
        m.TryGetSdk(reference, out _).Should().BeFalse();

        r1["name"] = "a";
        twins.WriteOut(0);
        twin1["name"].Should().Be("a");

        twin2["name"] = "b";
        twins.ReadIn(1);
        r2["name"].Should().Be("b");

        twin3["name"] = "b";
        r3.Attributes.ContainsKey("name").Should().BeFalse();
        twins.ReadAllIn();
        r3["name"].Should().Be("b");

        twins.ReadIn(3);
        twins.WriteOut(3);
        m.TryGetSdk(reference, out _).Should().BeFalse();
        reference.LogicalName.Should().Be("account");
    }

    /// <summary>
    /// S.2i3b3a (Decision 2): the door's answer is read in when it is an unread shell of the mirror its request is registered with,
    /// once; an answer already read, or the answer of a request with no mirror, is returned as it is.
    /// </summary>
    [Fact]
    public void ReadAnswer_reads_an_unread_shell_and_leaves_the_rest()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);
        var mirror = new SdkMirror();
        var upsertedId = Guid.NewGuid();
        var request = new Request { Name = "Upsert" };
        SdkMirror.Register(request, mirror);
        var sdk = new UpsertResponse { ResponseName = "Upsert" };
        sdk.Results["RecordCreated"] = true;
        sdk.Results["Target"] = new EntityReference("pb_pipe", upsertedId);
        var answer = mirror.Shell(sdk);
        mirror.IsUnread(answer).Should().BeTrue();
        answer.Results.Should().BeEmpty();

        edge.ReadAnswer(request, answer).Should().BeSameAs(answer);

        mirror.IsUnread(answer).Should().BeFalse();
        answer.Results["RecordCreated"].Should().Be(true);
        var target = answer.Results["Target"].Should().BeOfType<MR.RecordReference>().Subject;
        target.LogicalName.Should().Be("pb_pipe");
        target.Id.Should().Be(upsertedId);

        // A second call: the answer is read already, so nothing changes.
        var results = answer.Results;
        var held = answer.Results["Target"];
        var count = mirror.SyncCount;
        edge.ReadAnswer(request, answer).Should().BeSameAs(answer);
        answer.Results.Should().BeSameAs(results);
        answer.Results["Target"].Should().BeSameAs(held);
        mirror.SyncCount.Should().Be(count);

        // A request with no mirror: its answer as it is, still unread.
        var other = new SdkMirror();
        var unregistered = new Request { Name = "Upsert" };
        var shell = other.Shell(new UpsertResponse { ResponseName = "Upsert", Results = { ["RecordCreated"] = false } });
        edge.ReadAnswer(unregistered, shell).Should().BeSameAs(shell);
        other.IsUnread(shell).Should().BeTrue();
        shell.Results.Should().BeEmpty();
    }

    [Fact]
    public void EmptyArguments_reads_the_sdk_collection_only()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);

        edge.EmptyArguments(new InputArgumentCollection()).Should().BeTrue();
        edge.EmptyArguments(new InputArgumentCollection { ["Text"] = "x" }).Should().BeFalse();
        edge.EmptyArguments(new List<object>()).Should().BeNull();
        ((Action)(() => edge.EmptyArguments(null!))).Should().ThrowExactly<ArgumentNullException>();
    }

    [Fact]
    public void CopyChanges_copies_an_sdk_page_only()
    {
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var edge = new SdkChainEdge(sender);
        var id = Guid.Parse("00000000-0000-4000-8000-0000b3b03001");
        var sdk = new BusinessEntityChanges
        {
            Changes = [new NewOrUpdatedItem(ChangeType.NewOrUpdated, new Entity("account", id) { ["name"] = "a" }), null!],
            DataToken = "t",
            MoreRecords = true,
            PagingCookie = "c",
            GlobalMetadataVersion = "g",
        };

        var page = edge.CopyChanges(sdk);

        page.Should().NotBeNull();
        page!.DataToken.Should().Be("t");
        page.MoreRecords.Should().BeTrue();
        page.PagingCookie.Should().Be("c");
        page.GlobalMetadataVersion.Should().Be("g");
        page.Changes.Should().HaveCount(2);
        var changed = page.Changes[0].Should().BeOfType<MR.ChangedRecord>().Subject.NewOrUpdatedEntity;
        changed!.LogicalName.Should().Be("account");
        changed.Id.Should().Be(id);
        changed.Attributes.Should().Equal(new Dictionary<string, object?> { ["name"] = "a" });
        page.Changes[1].Should().BeNull();
        edge.CopyChanges(new MR.RecordChanges()).Should().BeNull();
        ((Action)(() => edge.CopyChanges(new BusinessEntityChanges { DataToken = "replaced" })))
            .Should().ThrowExactly<InvalidOperationException>().WithMessage("RetrieveEntityChanges returned a page with no Changes.");
    }
}
