using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xrmd.Abstractions;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.Pipeline.Tests.Sdk;

/// <summary>
/// S.2e4c2 (plan amendment of Task 2): the model entry's crossing (<c>PipelineExecutorSdk.CrossOut</c>). Two model requests run on one
/// <see cref="ModelRequestChain"/> that share a <see cref="RecordReference"/> reach the SDK side with one instance for it; without a
/// chain each request has a mirror of its own and gets its own copy (today's behaviour).
/// </summary>
public class ModelRequestChainTests
{
    private static InvocationContext Invocation(ModelRequestChain? chain) =>
        new(new Caller(Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(), 1, null, null, Guid.NewGuid()) { Chain = chain };

    private static (Request Create, Request Add, RecordReference Shared) Requests()
    {
        var shared = new RecordReference { LogicalName = "email", Id = Guid.NewGuid() };
        var create = new Request
        {
            Name = "Create",
            Parameters = { ["Target"] = new Record("activitymimeattachment") { ["objectid"] = shared, ["filename"] = "a.txt" } },
        };
        var add = new Request { Name = "AddToQueue", Parameters = { ["Target"] = shared, ["DestinationQueueId"] = Guid.NewGuid() } };
        return (create, add, shared);
    }

    [Fact]
    public void Requests_on_one_chain_share_the_SDK_instance_of_a_shared_reference()
    {
        var chain = new ModelRequestChain();
        var (create, add, shared) = Requests();

        var (createMirror, createSdk) = PipelineExecutorSdk.CrossOut(create, Invocation(chain));
        var (addMirror, addSdk) = PipelineExecutorSdk.CrossOut(add, Invocation(chain));

        addMirror.Should().BeSameAs(createMirror);
        var objectId = ((CreateRequest)createSdk).Target.GetAttributeValue<EntityReference>("objectid");
        var target = addSdk.Should().BeOfType<AddToQueueRequest>().Subject.Target;
        target.Should().BeSameAs(objectId);
        target.Id.Should().Be(shared.Id);
        target.LogicalName.Should().Be("email");
    }

    [Fact]
    public void Requests_without_a_chain_get_their_own_SDK_copies()
    {
        var (create, add, shared) = Requests();

        var (createMirror, createSdk) = PipelineExecutorSdk.CrossOut(create, Invocation(null));
        var (addMirror, addSdk) = PipelineExecutorSdk.CrossOut(add, Invocation(null));

        addMirror.Should().NotBeSameAs(createMirror);
        var objectId = ((CreateRequest)createSdk).Target.GetAttributeValue<EntityReference>("objectid");
        var target = ((AddToQueueRequest)addSdk).Target;
        target.Should().NotBeSameAs(objectId);
        target.Id.Should().Be(shared.Id);
        objectId.Id.Should().Be(shared.Id);
    }

    [Fact]
    public void A_given_mirror_comes_before_the_chain()
    {
        var chain = new ModelRequestChain();
        var (create, add, _) = Requests();
        var (chainMirror, _) = PipelineExecutorSdk.CrossOut(create, Invocation(chain));
        var own = new Xrmd.Abstractions.Sdk.SdkMirror();

        var (mirror, _) = PipelineExecutorSdk.CrossOut(add, Invocation(chain) with { Mirror = own });

        mirror.Should().BeSameAs(own).And.NotBeSameAs(chainMirror);
    }

    /// <summary>
    /// S.2f5b: a chain over the mirror that read a caller's SDK bulk request crosses a model single built from it out with that mirror,
    /// and its SDK twin holds the caller's own <see cref="Entity"/>.
    /// </summary>
    [Fact]
    public void A_chain_over_a_mirror_crosses_out_with_it()
    {
        var m = new Xrmd.Abstractions.Sdk.SdkMirror();
        var e = new Entity("account", Guid.NewGuid()) { ["name"] = "f5b" };
        var bulk = m.In(new CreateMultipleRequest { Targets = new EntityCollection([e]) { EntityName = "account" } })!;
        var twin = ((RecordCollection)bulk.Parameters["Targets"]!).Records[0];
        var single = new Request { Name = "Create", Parameters = { ["Target"] = twin } };

        var (mirror, sdk) = PipelineExecutorSdk.CrossOut(single, Invocation(ModelRequestChainSdk.Over(m)));

        mirror.Should().BeSameAs(m);
        sdk.Should().BeOfType<CreateRequest>().Subject.Target.Should().BeSameAs(e);
        FluentActions.Invoking(() => ModelRequestChainSdk.Over(null!)).Should().Throw<ArgumentNullException>();
    }

    /// <summary>
    /// S.2i3b1 (Decision 2): the chain's mirror is an opaque handle the SDK edge reads by explicit cast, so a handle of another kind
    /// fails there and never stands for a fresh mirror.
    /// </summary>
    [Fact]
    public void CrossOut_refuses_a_chain_mirror_of_another_kind()
    {
        FluentActions.Invoking(() => PipelineExecutorSdk.CrossOut(new Request { Name = "WhoAmI" }, Invocation(null) with { Mirror = new OtherMirror() }))
            .Should().ThrowExactly<InvalidCastException>();
    }

    /// <summary>S.2i3b3a (Decision 3): a chain makes its mirror once, and a chain over a mirror holds that mirror.</summary>
    [Fact]
    public void A_chain_makes_its_mirror_once()
    {
        var chain = new ModelRequestChain();
        ModelRequestChainSdk.MirrorOf(chain).Should().BeSameAs(ModelRequestChainSdk.MirrorOf(chain));
        var m = new Xrmd.Abstractions.Sdk.SdkMirror();
        ModelRequestChainSdk.MirrorOf(ModelRequestChainSdk.Over(m)).Should().BeSameAs(m);
    }

    /// <summary>S.2i3b3a (Decision 3): the chain's handle is read by explicit cast, so a handle of another kind is refused.</summary>
    [Fact]
    public void A_chain_with_a_handle_of_another_kind_is_refused()
    {
        var chain = new ModelRequestChain { Handle = new OtherMirror() };
        FluentActions.Invoking(() => ModelRequestChainSdk.MirrorOf(chain)).Should().ThrowExactly<InvalidCastException>();
    }

    private sealed class OtherMirror : IChainMirror;
}
