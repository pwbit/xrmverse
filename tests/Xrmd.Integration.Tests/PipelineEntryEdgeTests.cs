using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Pipeline;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Pipeline.Webhooks;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The run of the pipeline reaches the SDK side of its chain through the chain's edge (S.2i3b2b2, Decision 3): its preamble reads the
/// entry's name only, before the edge is called; the edge then makes the chain, crosses the entry in and binds it.
/// </summary>
[Collection("xrmd")]
public sealed class PipelineEntryEdgeTests(XrmdFixture fx)
{
    [Fact]
    public async Task The_preamble_runs_before_the_edge_is_called()
    {
        var edge = new RecordingEdge(new SdkChainEdge(fx.App.Services.GetRequiredService<WebhookSender>()));
        var executor = TestServices.NewCore(fx.App.Services, edge: edge).Executor;
        var caller = await TestServices.CallerAsync(fx.App.Services, fx.AdminObjectId);

        var tooDeep = await ((Func<Task>)(() => executor.ExecuteAsync(new WhoAmIRequest(),
                new InvocationContext(caller, caller.UserId, PipelineExecutor.MaxDepth + 1, null, null, Guid.NewGuid()), default)))
            .Should().ThrowExactlyAsync<XrmdFaultException>();
        tooDeep.Which.HttpStatus.Should().Be(400);
        tooDeep.Which.ErrorCode.Should().Be(unchecked((int)0x80044182));
        edge.Calls.Should().BeEmpty();

        var setState = await ((Func<Task>)(() => executor.ExecuteAsync(
                new SetStateRequest { State = new OptionSetValue(0), Status = new OptionSetValue(1) },
                new InvocationContext(caller, caller.UserId, 1, null, null, Guid.NewGuid()), default)))
            .Should().ThrowExactlyAsync<XrmdFaultException>();
        setState.Which.HttpStatus.Should().Be(400);
        edge.Calls.Should().Equal(nameof(IChainEdge.SetStateUpdate));

        edge.Calls.Clear();
        // WhoAmI is answered by the organization service, not the pipeline: a Retrieve of the caller is the first-level run here.
        var answer = await executor.ExecuteAsync(
            new RetrieveRequest { Target = new EntityReference("systemuser", caller.UserId), ColumnSet = new ColumnSet("fullname") },
            new InvocationContext(caller, caller.UserId, 1, null, null, Guid.NewGuid()), default);
        answer.Should().BeOfType<RetrieveResponse>();
        edge.Calls.Take(3).Should().Equal(nameof(IChainEdge.NewChain), nameof(IChainEdge.CrossIn), nameof(IChainEdge.Bind));
    }

    /// <summary>An edge that records the name of each member called, then calls the SDK edge.</summary>
    private sealed class RecordingEdge(IChainEdge inner) : IChainEdge
    {
        public List<string> Calls { get; } = [];

        private T Log<T>(string name, Func<T> call)
        {
            Calls.Add(name);
            return call();
        }

        private void Log(string name, Action call)
        {
            Calls.Add(name);
            call();
        }

        public bool HasTwin(IChainMirror chain, object model) => Log(nameof(HasTwin), () => inner.HasTwin(chain, model));

        public void WriteOut(IChainMirror chain, object model) => Log(nameof(WriteOut), () => inner.WriteOut(chain, model));

        public bool IsPlainTwin(IChainMirror chain, object model) => Log(nameof(IsPlainTwin), () => inner.IsPlainTwin(chain, model));

        public string TypeName(IChainMirror chain, object value) => Log(nameof(TypeName), () => inner.TypeName(chain, value));

        public void SyncHeld(IChainMirror chain, StepContext context) => Log(nameof(SyncHeld), () => inner.SyncHeld(chain, context));

        public Task<Record?> ImageAsync(IChainMirror chain, IPipelineCore core, RecordReference record, string[]? attributes,
            DataSession session, CancellationToken ct) =>
            Log(nameof(ImageAsync), () => inner.ImageAsync(chain, core, record, attributes, session, ct));

        public Record ProjectImage(IChainMirror chain, Record image, string[]? attributes) =>
            Log(nameof(ProjectImage), () => inner.ProjectImage(chain, image, attributes));

        public Task SendWebhookAsync(IChainMirror chain, WebhookEndpoint endpoint, StepContext context, string organizationName,
            CancellationToken ct) =>
            Log(nameof(SendWebhookAsync), () => inner.SendWebhookAsync(chain, endpoint, context, organizationName, ct));

        public bool HoldLevel(IChainMirror chain, Request request) => Log(nameof(HoldLevel), () => inner.HoldLevel(chain, request));

        public void ReleaseLevel(IChainMirror chain, Request request, bool owned) =>
            Log(nameof(ReleaseLevel), () => inner.ReleaseLevel(chain, request, owned));

        public Task<Response> CoreAsync(IChainMirror chain, IPipelineCore core, Request request, CoreCall call, CancellationToken ct) =>
            Log(nameof(CoreAsync), () => inner.CoreAsync(chain, core, request, call, ct));

        public Response CustomActionResponse(IChainMirror chain, string message) =>
            Log(nameof(CustomActionResponse), () => inner.CustomActionResponse(chain, message));

        public Response ExecuteWorkflowResponse(IChainMirror chain, Guid id) =>
            Log(nameof(ExecuteWorkflowResponse), () => inner.ExecuteWorkflowResponse(chain, id));

        public Response UpsertResponse(IChainMirror chain, bool created, string table, Guid id) =>
            Log(nameof(UpsertResponse), () => inner.UpsertResponse(chain, created, table, id));

        public Response BulkResponse(IChainMirror chain, string message, IReadOnlyList<Response?> singles) =>
            Log(nameof(BulkResponse), () => inner.BulkResponse(chain, message, singles));

        public bool IsUnread(IChainMirror chain, Response response) => Log(nameof(IsUnread), () => inner.IsUnread(chain, response));

        public Response ReadIn(IChainMirror chain, Response response) => Log(nameof(ReadIn), () => inner.ReadIn(chain, response));

        public void CompleteCustomApi(IChainMirror chain, CustomApiDefinition api, ParameterBag outputs, ISet<string> dropped) =>
            Log(nameof(CompleteCustomApi), () => inner.CompleteCustomApi(chain, api, outputs, dropped));

        public void KeepResultInstances(IChainMirror chain, Response response, ParameterBag outputs, Func<string, string> resultKey) =>
            Log(nameof(KeepResultInstances), () => inner.KeepResultInstances(chain, response, outputs, resultKey));

        public Guid? CreatedId(IChainMirror chain, Response response) => Log(nameof(CreatedId), () => inner.CreatedId(chain, response));

        public Guid? UpsertedId(IChainMirror chain, Response response) => Log(nameof(UpsertedId), () => inner.UpsertedId(chain, response));

        public Guid[]? CreatedIds(IChainMirror chain, Response? response) =>
            Log(nameof(CreatedIds), () => inner.CreatedIds(chain, response));

        public IChainMirror NewChain() => Log(nameof(NewChain), inner.NewChain);

        public bool EnterParent(IChainMirror chain, StepContext parent) => Log(nameof(EnterParent), () => inner.EnterParent(chain, parent));

        public void LeaveParent(IChainMirror chain, StepContext parent) => Log(nameof(LeaveParent), () => inner.LeaveParent(chain, parent));

        public Request CrossIn(IChainMirror chain, IChainEntry entry) => Log(nameof(CrossIn), () => inner.CrossIn(chain, entry));

        public void Bind(IChainMirror chain, IChainEntry entry, Request model) => Log(nameof(Bind), () => inner.Bind(chain, entry, model));

        public IChainEntry SetStateUpdate(IChainEntry entry) => Log(nameof(SetStateUpdate), () => inner.SetStateUpdate(entry));

        public Response SetStateResponse(IChainMirror chain) => Log(nameof(SetStateResponse), () => inner.SetStateResponse(chain));

        public IChainEntry NestedEntry(IChainMirror chain, Request nested) =>
            Log(nameof(NestedEntry), () => inner.NestedEntry(chain, nested));

        public IChainEntry InnerEntry(IChainMirror chain, Request innerRequest, Record? upsertTarget) =>
            Log(nameof(InnerEntry), () => inner.InnerEntry(chain, innerRequest, upsertTarget));

        public (IChainMirror Chain, IChainEntry Entry) ModelEntry(Request request, InvocationContext invocation) =>
            Log(nameof(ModelEntry), () => inner.ModelEntry(request, invocation));

        public IBulkTwins BulkTwins(IReadOnlyList<object?> targets) => Log(nameof(BulkTwins), () => inner.BulkTwins(targets));

        public Response ReadAnswer(Request request, Response response) =>
            Log(nameof(ReadAnswer), () => inner.ReadAnswer(request, response));

        public string SerializeStep(IChainMirror chain, StepContext context) =>
            Log(nameof(SerializeStep), () => inner.SerializeStep(chain, context));

        public RemoteContext DeserializeStep(IChainMirror chain, string data) =>
            Log(nameof(DeserializeStep), () => inner.DeserializeStep(chain, data));

        public string SerializeJobQuery(Request request, Xrmd.Model.Query.QueryDefinition query) =>
            Log(nameof(SerializeJobQuery), () => inner.SerializeJobQuery(request, query));

        public Xrmd.Model.Query.QueryDefinition DeserializeJobQuery(string data) =>
            Log(nameof(DeserializeJobQuery), () => inner.DeserializeJobQuery(data));

        public bool? EmptyArguments(object value) => Log(nameof(EmptyArguments), () => inner.EmptyArguments(value));

        public RecordChanges? CopyChanges(object value) => Log(nameof(CopyChanges), () => inner.CopyChanges(value));
    }
}
