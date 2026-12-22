using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Model.Messages;
using Xrmd.Model.Serialization;
using Xrmd.Pipeline.Async;
using Xrmd.Pipeline.Tests.Sdk;
using Xrmd.Pipeline.Webhooks;
using MR = Xrmd.Model.Records;

namespace Xrmd.Pipeline.Tests;

/// <summary>
/// S.2i3b3b (Decision 3): <see cref="AsyncJobData"/> writes and reads the <c>asyncoperation.data</c> of a step job and of a query job
/// with the own serializers, and reaches the SDK serializers only through the chain's edge, for what the model does not carry or read.
/// </summary>
public sealed class AsyncJobDataTests : IDisposable
{
    private static readonly Guid G1 = new("dddddddd-0000-0000-0000-0000b3b00001");
    private static readonly Guid G2 = new("dddddddd-0000-0000-0000-0000b3b00002");

    private readonly WebhookSender _sender = new(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
        NullLogger<WebhookSender>.Instance);

    private readonly SdkChainEdge _edge;

    public AsyncJobDataTests() => _edge = new SdkChainEdge(_sender);

    public void Dispose() => _sender.Dispose();

    private static Entity EarlyBound()
    {
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "Xrmd.TestPlugins.EarlyBound.dll"));
        var entity = (Entity)Activator.CreateInstance(assembly.GetType("Xrmd.TestPlugins.EarlyBound.PipeLog")!)!;
        entity.Id = G1;
        entity["pb_name"] = "n";
        return entity;
    }

    /// <summary>The context of an asynchronous Create step on <c>pb_pipe</c>, its target <paramref name="target"/>.</summary>
    private static StepContext CreateStep(MR.Record target)
    {
        var context = new StepContext
        {
            MessageName = "Create", PrimaryEntityName = "pb_pipe", PrimaryEntityId = G1, Stage = 40, Mode = 1, Depth = 1,
            UserId = G2, InitiatingUserId = G2, CorrelationId = G2, RequestId = G1, OperationId = G2,
        };
        context.InputParameters["Target"] = target;
        context.SharedVariables["counter"] = 1;
        return context;
    }

    [Fact]
    public void WriteStep_writes_the_model_when_every_twin_is_plain()
    {
        var chain = _edge.NewChain();
        var context = CreateStep(new MR.Record("pb_pipe", G1) { ["pb_name"] = "n", ["pb_choice"] = new MR.ChoiceValue(1) });
        var expected = ContextXml.Write(context.ToRemote());

        var before = AsyncContextSerializer.SdkFallbackCount;
        var actual = AsyncJobData.WriteStep(_edge, chain, context);

        AsyncContextSerializer.SdkFallbackCount.Should().Be(before);
        actual.Should().Be(expected);
    }

    [Fact]
    public void WriteStep_writes_the_view_when_a_twin_is_not_plain()
    {
        var chain = _edge.NewChain();
        var context = CreateStep((MR.Record)((SdkMirror)chain).In(EarlyBound())!);
        var reference = _edge.NewChain();
        var expected = AsyncContextSerializer.SerializeView(CreateStep((MR.Record)((SdkMirror)reference).In(EarlyBound())!),
            (SdkMirror)reference);
        expected.Should().Contain("PipeLog");

        var before = AsyncContextSerializer.SdkFallbackCount;
        var actual = AsyncJobData.WriteStep(_edge, chain, context);

        AsyncContextSerializer.SdkFallbackCount.Should().Be(before + 1);
        actual.Should().Be(expected);
        actual.Should().NotBe(ContextXml.Write(context.ToRemote()));
    }

    [Fact]
    public void ReadStep_reads_into_the_chain_it_returns()
    {
        var remote = new RemoteExecutionContext { MessageName = "Create", PrimaryEntityName = "pb_pipe", Stage = 40, Mode = 1 };
        remote.SharedVariables["flag"] = new BooleanManagedProperty(true);
        remote.InputParameters["Target"] = new Entity("pb_pipe", G1) { ["pb_name"] = "n" };
        var sdkOnly = AsyncContextSerializer.Serialize(remote);
        ContextXml.TryRead(sdkOnly, out _).Should().BeFalse("only the SDK reader reads it");

        var before = AsyncContextSerializer.SdkFallbackCount;
        var (context, chain) = AsyncJobData.ReadStep(_edge, sdkOnly);

        AsyncContextSerializer.SdkFallbackCount.Should().Be(before + 1);
        // A value of a type the model does not know is carried as the deserialized instance itself; a record is paired with its twin.
        context.SharedVariables["flag"].Should().BeOfType<BooleanManagedProperty>();
        var target = context.InputParameters["Target"].Should().BeOfType<MR.Record>().Subject;
        _edge.HasTwin(chain, target).Should().BeTrue();
        ((SdkMirror)chain).TryGetSdk(target, out var twin).Should().BeTrue();
        twin.Should().BeOfType<Entity>().Which.Id.Should().Be(G1);

        var model = ContextXml.Write(CreateStep(new MR.Record("pb_pipe", G1) { ["pb_name"] = "n" }).ToRemote());
        before = AsyncContextSerializer.SdkFallbackCount;
        var (read, fresh) = AsyncJobData.ReadStep(_edge, model);

        AsyncContextSerializer.SdkFallbackCount.Should().Be(before);
        fresh.Should().NotBeNull().And.NotBeSameAs(chain);
        _edge.HasTwin(fresh, read.InputParameters["Target"]!).Should().BeFalse();
        _edge.HasTwin(fresh, read.SharedVariables["counter"]!).Should().BeFalse();
    }

    [Fact]
    public void ReadJobQuery_falls_back_to_the_edge_only_for_a_payload_the_model_does_not_read()
    {
        var expression = new QueryExpression("contact") { ColumnSet = new ColumnSet("lastname") };
        expression.Criteria.AddCondition("lastname", ConditionOperator.Equal, "a");
        var model = QueryXml.Write(expression.ToModel());

        var before = AsyncContextSerializer.SdkFallbackCount;
        var read = AsyncJobData.ReadJobQuery(_edge, model);
        AsyncContextSerializer.SdkFallbackCount.Should().Be(before);
        SdkReferenceSerializers.SerializeQuery(read.ToSdk()).Should().Be(SdkReferenceSerializers.SerializeQuery(expression));

        var managed = new QueryExpression("contact");
        managed.Criteria.AddCondition("lastname", ConditionOperator.Equal, new BooleanManagedProperty(true));
        var sdkOnly = AsyncContextSerializer.SerializeQuery(managed);
        QueryXml.TryRead(sdkOnly, out _).Should().BeFalse("only the SDK reader reads it");
        var todays = SdkReferenceSerializers.SerializeQuery(AsyncContextSerializer.DeserializeQuery(sdkOnly));

        before = AsyncContextSerializer.SdkFallbackCount;
        read = AsyncJobData.ReadJobQuery(_edge, sdkOnly);
        AsyncContextSerializer.SdkFallbackCount.Should().Be(before + 1);
        SdkReferenceSerializers.SerializeQuery(read.ToSdk()).Should().Be(todays);

        var expected = Record.Exception(() => AsyncContextSerializer.DeserializeQuery("<x"));
        expected.Should().NotBeNull();
        var actual = Record.Exception(() => AsyncJobData.ReadJobQuery(_edge, "<x"));
        actual.Should().NotBeNull();
        actual!.GetType().Should().Be(expected!.GetType());
        actual.Message.Should().Be(expected.Message);
    }

    /// <summary>Every member refuses a null edge by name, before it reads its payload or the chain.</summary>
    [Fact]
    public void Every_member_refuses_a_null_edge()
    {
        var context = CreateStep(new MR.Record("pb_pipe", G1) { ["pb_name"] = "n" });
        var data = ContextXml.Write(context.ToRemote());
        var calls = new Action[]
        {
            () => AsyncJobData.WriteStep(null!, _edge.NewChain(), context),
            () => AsyncJobData.ReadStep(null!, data),
            () => AsyncJobData.ReadJobQuery(null!, "<x"),
        };

        foreach (var call in calls)
            call.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("edge");
    }
}
