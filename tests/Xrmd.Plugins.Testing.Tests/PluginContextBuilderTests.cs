using FluentAssertions;
using Xrmd.Plugins;
using Xrmd.Plugins.Testing;

namespace Xrmd.Plugins.Testing.Tests;

public sealed class PluginContextBuilderTests
{
    private static readonly Guid AccountId = new("6a1f0c55-1d2e-4a43-9d8e-1a3c47e2b001");

    [Fact]
    public void Target_is_the_input_target_and_fills_table_and_id()
    {
        var target = new Record("account", AccountId) { ["name"] = "Alder Works" };

        var context = new PluginContextBuilder("Create", PipelineStage.PreOperation).Target(target).Build();

        ReferenceEquals(context.Target, context.Input["Target"]).Should().BeTrue();
        ReferenceEquals(context.Target, target).Should().BeTrue();
        context.TargetRef.Should().BeNull();
        context.TableName.Should().Be("account");
        context.RecordId.Should().Be(AccountId);

        var created = new PluginContextBuilder("Create", PipelineStage.PreValidation).Target(new Record("account")).Build();
        created.TableName.Should().Be("account");
        created.RecordId.Should().BeNull("an empty id is no record id, as the server lends it");

        var reference = new RecordRef("contact", AccountId);
        var deleted = new PluginContextBuilder("Delete", PipelineStage.PreOperation).TargetRef(reference).Build();
        ReferenceEquals(deleted.TargetRef, deleted.Input["Target"]).Should().BeTrue();
        deleted.Target.Should().BeNull();
        deleted.TableName.Should().Be("contact");
        deleted.RecordId.Should().Be(AccountId);
    }

    [Fact]
    public void Defaults_are_fixed()
    {
        var builder = new PluginContextBuilder("xm_Echo", PipelineStage.MainOperation);

        var context = builder.Build();

        context.Message.Should().Be("xm_Echo");
        context.Stage.Should().Be(PipelineStage.MainOperation);
        context.Depth.Should().Be(1);
        context.IsAsynchronous.Should().BeFalse();
        context.CorrelationId.Should().Be(new Guid("00000000-0000-0000-0000-000000000004"));
        context.Caller.Should().Be(PluginContextBuilder.DefaultCaller);
        PluginContextBuilder.DefaultCaller.Should().Be(new CallerInfo(
            new Guid("00000000-0000-0000-0000-000000000001"), new Guid("00000000-0000-0000-0000-000000000001"),
            new Guid("00000000-0000-0000-0000-000000000002"), new Guid("00000000-0000-0000-0000-000000000003"), "test"));
        context.TableName.Should().BeNull();
        context.RecordId.Should().BeNull();
        context.Target.Should().BeNull();
        context.TargetRef.Should().BeNull();
        context.Configuration.Should().BeNull();
        context.SecureConfiguration.Should().BeNull();
        context.Records.Should().BeSameAs(builder.Records);
        context.RecordsAsSystem.Should().BeSameAs(builder.Records);
        context.Log.Should().BeSameAs(builder.Log);
        context.PreImages.Should().BeEmpty();
        context.PostImages.Should().BeEmpty();
        context.Input.Should().BeEmpty();
        context.Output.Should().BeEmpty();
        context.Shared.Should().BeEmpty();
        new PluginContextBuilder("Create", PipelineStage.PreOperation).Records
            .Should().NotBeSameAs(builder.Records, "each builder has its own record service");
    }

    [Fact]
    public void Images_and_bags_are_what_was_given()
    {
        var pre = new Record("account", AccountId) { ["name"] = "Before" };
        var post = new Record("account", AccountId) { ["name"] = "After" };
        var asCaller = new InMemoryRecordService();
        var asSystem = new InMemoryRecordService();
        var caller = new CallerInfo(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "alder");
        var builder = new PluginContextBuilder("Update", PipelineStage.PostOperation)
            .Table("account", AccountId)
            .PreImage("pre", pre)
            .PostImage("post", post)
            .Input("count", 3)
            .Output("echo", "hi")
            .Shared("seen", true)
            .Asynchronous()
            .Caller(caller)
            .Depth(2)
            .Configuration("{\"mode\":\"strict\"}")
            .RecordsAsCaller(asCaller)
            .RecordsAsSystem(asSystem);

        var context = builder.Build();

        context.TableName.Should().Be("account");
        context.RecordId.Should().Be(AccountId);
        context.PreImages.Should().ContainSingle().Which.Value.Should().BeSameAs(pre);
        context.PreImages.Should().ContainKey("pre");
        context.PostImages.Should().ContainSingle().Which.Value.Should().BeSameAs(post);
        context.PostImages.Should().ContainKey("post");
        context.Input.Should().Equal(new Dictionary<string, object?> { ["count"] = 3 });
        context.Output.Should().Equal(new Dictionary<string, object?> { ["echo"] = "hi" });
        context.Shared.Should().Equal(new Dictionary<string, object?> { ["seen"] = true });
        context.IsAsynchronous.Should().BeTrue();
        context.Caller.Should().Be(caller);
        context.Depth.Should().Be(2);
        context.Configuration.Should().Be("{\"mode\":\"strict\"}");
        context.SecureConfiguration.Should().BeNull();
        context.Records.Should().BeSameAs(asCaller);
        context.RecordsAsSystem.Should().BeSameAs(asSystem);

        var again = builder.Build();
        again.Should().NotBeSameAs(context);
        again.Input.Should().BeSameAs(context.Input, "a new context over the same bags");
        again.Output.Should().BeSameAs(context.Output);
        again.Shared.Should().BeSameAs(context.Shared);
    }
}
