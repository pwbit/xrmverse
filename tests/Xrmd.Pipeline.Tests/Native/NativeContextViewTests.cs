using FluentAssertions;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Pipeline.Native;
using Xrmd.Pipeline.Registration;
using Xrmd.Plugins;
using ApiBag = Xrmd.Plugins.ParameterBag;
using ApiRecord = Xrmd.Plugins.Record;
using ParameterBag = Xrmd.Model.Messages.ParameterBag;
using ModelRecord = Xrmd.Model.Records.Record;

namespace Xrmd.Pipeline.Tests.Native;

/// <summary>The view a native plug-in is lent of a step's context, and its read-back (S.4a, Decision 10).</summary>
public sealed class NativeContextViewTests
{
    private static readonly Guid RecordId = new("11111111-2222-3333-4444-555555555555");
    private static readonly Guid User = new("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Initiating = new("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid Unit = new("aaaaaaaa-0000-0000-0000-000000000003");
    private static readonly Guid Organization = new("aaaaaaaa-0000-0000-0000-000000000004");
    private static readonly Guid Correlation = new("aaaaaaaa-0000-0000-0000-000000000005");

    private static readonly PluginStep Step = new(Guid.NewGuid(), "Update:account:20:1", "Update", "account", 20, 0, 1, null, "unsecure",
        "secure", null, Guid.NewGuid(), "Xrmd.TestPlugins.Native.StampDescription", Guid.NewGuid(), 1, []);

    [Fact]
    public void Lend_maps_the_context()
    {
        var context = Context();
        var log = new NativePluginLog();

        var view = Lend(context, log);

        view.Message.Should().Be("Update");
        view.Stage.Should().Be(PipelineStage.PreOperation);
        view.IsAsynchronous.Should().BeFalse();
        view.TableName.Should().Be("account");
        view.RecordId.Should().Be(RecordId);
        ((object?)view.Target).Should().NotBeNull().And.BeSameAs(view.Input["Target"]);
        view.Target!.TableName.Should().Be("account");
        view.Target.Id.Should().Be(RecordId);
        view.Target["name"].Should().Be("Contoso");
        view.TargetRef.Should().BeNull();
        view.PreImages.Keys.Should().Equal("pre");
        view.PreImages["pre"]["name"].Should().Be("old");
        view.PostImages.Keys.Should().Equal("post");
        view.PostImages["post"]["name"].Should().Be("new");
        view.Output.Should().ContainKey("out").WhoseValue.Should().Be(1);
        view.Shared.Should().ContainKey("shared").WhoseValue.Should().Be("value");
        view.Caller.Should().Be(new CallerInfo(User, Initiating, Unit, Organization, "org"));
        view.Depth.Should().Be(2);
        view.CorrelationId.Should().Be(Correlation);
        view.Configuration.Should().Be("unsecure");
        view.SecureConfiguration.Should().Be("secure");
        view.Records.Should().BeSameAs(UnavailableRecordService.Instance);
        view.RecordsAsSystem.Should().BeSameAs(UnavailableRecordService.Instance);
        view.Log.Should().BeSameAs(log);
    }

    [Fact]
    public void Lend_maps_an_asynchronous_step_with_no_table_and_a_reference_target()
    {
        var context = new StepContext
        {
            MessageName = "Delete", Stage = 40, Mode = 1, PrimaryEntityName = "none",
            InputParameters = { ["Target"] = new RecordReference { LogicalName = "account", Id = RecordId } },
        };

        var view = Lend(context, new NativePluginLog());

        view.Stage.Should().Be(PipelineStage.PostOperation);
        view.IsAsynchronous.Should().BeTrue();
        view.TableName.Should().BeNull();
        view.RecordId.Should().BeNull();
        view.Target.Should().BeNull();
        view.TargetRef.Should().BeSameAs(view.Input["Target"]).And.Be(new RecordRef("account", RecordId));
    }

    [Fact]
    public void Images_are_copies_that_are_not_read_back()
    {
        var context = Context();
        var view = Lend(context, new NativePluginLog());

        view.PreImages["pre"]["name"] = "changed";
        NativeContextView.Return(view, context);

        context.PreEntityImages["pre"]["name"].Should().Be("old");
    }

    [Fact]
    public void Unmapped_values_are_hidden_and_kept()
    {
        var context = Context();
        var columns = new ColumnSelection { AllColumns = true };
        var hidden = new ColumnSelection();
        var target = (ModelRecord)context.InputParameters["Target"]!;
        context.InputParameters["ColumnSet"] = columns;
        target["hidden"] = hidden;

        var view = Lend(context, new NativePluginLog());

        view.Input.Should().NotContainKey("ColumnSet");
        view.Target!.Contains("hidden").Should().BeFalse();
        view.Target["name"] = "changed";
        NativeContextView.Return(view, context);

        context.InputParameters["ColumnSet"].Should().BeSameAs(columns);
        context.InputParameters["Target"].Should().BeSameAs(target);
        target["hidden"].Should().BeSameAs(hidden);
        target["name"].Should().Be("changed");
    }

    [Fact]
    public void An_untouched_record_collection_keeps_its_null_records()
    {
        var context = Context();
        var first = new ModelRecord("account", RecordId) { ["name"] = "first" };
        var collection = new RecordCollection { EntityName = "account", Records = new List<ModelRecord> { first, null!, new("account") } };
        context.OutputParameters["Records"] = collection;

        var view = Lend(context, new NativePluginLog());
        NativeContextView.Return(view, context);

        context.OutputParameters["Records"].Should().BeSameAs(collection);
        collection.Records.Should().HaveCount(3);
        collection.Records[0].Should().BeSameAs(first);
        collection.Records[1].Should().BeNull();
    }

    [Fact]
    public void A_hidden_key_the_plugin_sets_is_written()
    {
        var context = Context();
        context.InputParameters["ColumnSet"] = new ColumnSelection();
        var view = Lend(context, new NativePluginLog());

        view.Input["ColumnSet"] = "plain";
        NativeContextView.Return(view, context);

        context.InputParameters["ColumnSet"].Should().Be("plain");
    }

    [Fact]
    public void Return_reads_removed_and_replaced_columns()
    {
        var context = Context();
        var target = (ModelRecord)context.InputParameters["Target"]!;
        var hidden = new ColumnSelection();
        target["hidden"] = hidden;
        target.RowVersion = "77";
        target.FormattedValues["name"] = "Contoso (formatted)";
        var view = Lend(context, new NativePluginLog());

        view.Target!.Remove("name").Should().BeTrue();
        view.Target["description"] = "set by the plug-in";
        NativeContextView.Return(view, context);

        context.InputParameters["Target"].Should().BeSameAs(target);
        target.Contains("name").Should().BeFalse();
        target["description"].Should().Be("set by the plug-in");
        target["hidden"].Should().BeSameAs(hidden);
        target.RowVersion.Should().Be("77");
        target.FormattedValues.Should().ContainKey("name");
    }

    [Fact]
    public void Return_writes_a_replaced_target_into_the_model_target()
    {
        var context = Context();
        var target = (ModelRecord)context.InputParameters["Target"]!;
        var hidden = new ColumnSelection();
        target["hidden"] = hidden;
        target.RowVersion = "77";
        var view = Lend(context, new NativePluginLog());

        view.Input["Target"] = new ApiRecord("account", RecordId) { ["description"] = "replaced", ["revenue"] = new Money(5m) };
        NativeContextView.Return(view, context);

        context.InputParameters["Target"].Should().BeSameAs(target);
        target.Attributes.Keys.Should().BeEquivalentTo("hidden", "description", "revenue");
        target["description"].Should().Be("replaced");
        target["revenue"].Should().Be(new MoneyValue(5m));
        target["hidden"].Should().BeSameAs(hidden);
        target.RowVersion.Should().Be("77");
    }

    [Fact]
    public void Return_writes_removed_and_added_bag_keys_and_keeps_unchanged_values()
    {
        var context = Context();
        var money = new MoneyValue(3m);
        context.OutputParameters["money"] = money;
        var view = Lend(context, new NativePluginLog());

        view.Output.Remove("out");
        view.Output["added"] = new Choice(4);
        view.Shared["shared"] = "changed";
        NativeContextView.Return(view, context);

        context.OutputParameters.Should().NotContainKey("out");
        context.OutputParameters["added"].Should().Be(new ChoiceValue(4));
        context.OutputParameters["money"].Should().BeSameAs(money);
        context.SharedVariables["shared"].Should().Be("changed");
    }

    [Fact]
    public void Return_refuses_a_foreign_value_naming_its_key()
    {
        var context = Context();
        var view = Lend(context, new NativePluginLog());

        view.Shared["custom"] = new Uri("https://example.invalid/");
        var act = () => NativeContextView.Return(view, context);

        act.Should().Throw<PluginException>().WithMessage("The value of 'custom' has type System.Uri*");
    }

    [Fact]
    public void Refresh_writes_the_model_into_the_same_view_objects()
    {
        var context = Context();
        var view = Lend(context, new NativePluginLog());
        var viewTarget = view.Target!;
        var target = (ModelRecord)context.InputParameters["Target"]!;

        target["name"] = "from a nested call";
        target["columns"] = new ColumnSelection();
        context.SharedVariables["more"] = 5;
        context.OutputParameters.Remove("out");
        NativeContextView.Refresh(view, context);

        view.Input["Target"].Should().BeSameAs(viewTarget);
        viewTarget["name"].Should().Be("from a nested call");
        viewTarget.Contains("columns").Should().BeFalse();
        view.Shared["more"].Should().Be(5);
        view.Output.Should().NotContainKey("out");
    }

    [Theory]
    [InlineData("Input")]
    [InlineData("Output")]
    [InlineData("Shared")]
    public void A_record_the_plugin_puts_in_a_bag_stays_its_object_across_a_call(string bag)
    {
        var context = Context();
        var view = Lend(context, new NativePluginLog());
        var mine = new ApiRecord("contact", Guid.NewGuid()) { ["lastname"] = "first" };
        Bag(view, bag)["mine"] = mine;

        // Before and after a call of the record service.
        NativeContextView.Return(view, context);
        NativeContextView.Refresh(view, context);
        mine["lastname"] = "after the call";
        NativeContextView.Return(view, context);

        Bag(view, bag)["mine"].Should().BeSameAs(mine);
        ((ModelRecord)Bag(context, bag)["mine"]!)["lastname"].Should().Be("after the call");
    }

    [Fact]
    public void A_record_list_the_plugin_puts_in_a_bag_stays_its_object_across_a_call()
    {
        var context = Context();
        var view = Lend(context, new NativePluginLog());
        var record = new ApiRecord("contact", Guid.NewGuid()) { ["lastname"] = "first" };
        var mine = new RecordList { TableName = "contact" };
        mine.Add(record);
        view.Output["list"] = mine;

        NativeContextView.Return(view, context);
        NativeContextView.Refresh(view, context);
        record["lastname"] = "after the call";
        mine.Add(new ApiRecord("contact", Guid.NewGuid()));
        NativeContextView.Return(view, context);

        view.Output["list"].Should().BeSameAs(mine);
        mine[0].Should().BeSameAs(record);
        var model = (RecordCollection)context.OutputParameters["list"]!;
        model.Records.Should().HaveCount(2);
        model.Records[0]!["lastname"].Should().Be("after the call");
    }

    [Fact]
    public void A_reference_list_stays_the_plugins_object_across_a_call()
    {
        var context = Context();
        context.SharedVariables["lent"] = new RecordReferenceCollection { new() { LogicalName = "account", Id = RecordId } };
        var view = Lend(context, new NativePluginLog());
        var lent = (RecordRefList)view.Shared["lent"]!;
        var mine = new RecordRefList { new RecordRef("contact", Guid.NewGuid()) };
        view.Shared["mine"] = mine;

        NativeContextView.Return(view, context);
        NativeContextView.Refresh(view, context);
        var added = Guid.NewGuid();
        mine.Add(new RecordRef("contact", added));
        lent.Clear();
        NativeContextView.Return(view, context);

        view.Shared["mine"].Should().BeSameAs(mine);
        view.Shared["lent"].Should().BeSameAs(lent);
        ((RecordReferenceCollection)context.SharedVariables["mine"]!).Select(r => r.Id).Should().HaveCount(2).And.Contain(added);
        ((RecordReferenceCollection)context.SharedVariables["lent"]!).Should().BeEmpty();
    }

    [Fact]
    public void A_choice_list_stays_the_plugins_object_across_a_call()
    {
        var context = Context();
        var view = Lend(context, new NativePluginLog());
        var mine = new ChoiceList { new Choice(1) };
        view.Output["choices"] = mine;

        NativeContextView.Return(view, context);
        NativeContextView.Refresh(view, context);
        mine.Add(new Choice(2));
        NativeContextView.Return(view, context);

        view.Output["choices"].Should().BeSameAs(mine);
        ((ChoiceValues)context.OutputParameters["choices"]!).Select(c => c.Value).Should().Equal(1, 2);
    }

    [Fact]
    public void A_replaced_target_stays_the_plugins_object_across_a_call()
    {
        var context = Context();
        var view = Lend(context, new NativePluginLog());
        var target = (ModelRecord)context.InputParameters["Target"]!;
        var mine = new ApiRecord("account", RecordId) { ["name"] = "replaced" };
        view.Input["Target"] = mine;

        NativeContextView.Return(view, context);
        NativeContextView.Refresh(view, context);
        mine["name"] = "after the call";
        NativeContextView.Return(view, context);

        view.Input["Target"].Should().BeSameAs(mine);
        context.InputParameters["Target"].Should().BeSameAs(target);
        target["name"].Should().Be("after the call");
    }

    [Fact]
    public void Own_record_linked_elsewhere_then_set_as_Target_is_written_in_place()
    {
        var context = Context();
        var target = (ModelRecord)context.InputParameters["Target"]!;
        var hidden = new ColumnSelection();
        target["hidden"] = hidden;
        target.RowVersion = "77";
        var view = Lend(context, new NativePluginLog());
        var mine = new ApiRecord("account", RecordId) { ["name"] = "mine" };
        view.Output["made"] = mine;

        // A call: the record the plug-in made is linked to the model record of Output.
        NativeContextView.Return(view, context);
        NativeContextView.Refresh(view, context);
        view.Input["Target"] = mine;
        mine["description"] = "set";
        NativeContextView.Return(view, context);

        context.InputParameters["Target"].Should().BeSameAs(target);
        target.Attributes.Keys.Should().BeEquivalentTo("hidden", "name", "description");
        target["name"].Should().Be("mine");
        target["description"].Should().Be("set");
        target["hidden"].Should().BeSameAs(hidden);
        target.RowVersion.Should().Be("77");
        context.OutputParameters["made"].Should().BeSameAs(target, "the plug-in holds one record in both bags");
    }

    private static ApiBag Bag(PluginContext view, string bag) => bag switch
    {
        "Input" => view.Input,
        "Output" => view.Output,
        _ => view.Shared,
    };

    private static ParameterBag Bag(StepContext context, string bag) => bag switch
    {
        "Input" => context.InputParameters,
        "Output" => context.OutputParameters,
        _ => context.SharedVariables,
    };

    private static PluginContext Lend(StepContext context, NativePluginLog log) =>
        NativeContextView.Lend(context, Step, UnavailableRecordService.Instance, UnavailableRecordService.Instance, log);

    private static StepContext Context()
    {
        var context = new StepContext
        {
            MessageName = "Update", Stage = 20, Mode = 0, Depth = 2, PrimaryEntityName = "account", PrimaryEntityId = RecordId,
            UserId = User, InitiatingUserId = Initiating, BusinessUnitId = Unit, OrganizationId = Organization,
            OrganizationName = "org", CorrelationId = Correlation,
        };
        context.InputParameters["Target"] = new ModelRecord("account", RecordId) { ["name"] = "Contoso" };
        context.OutputParameters["out"] = 1;
        context.SharedVariables["shared"] = "value";
        context.PreEntityImages["pre"] = new ModelRecord("account", RecordId) { ["name"] = "old" };
        context.PostEntityImages["post"] = new ModelRecord("account", RecordId) { ["name"] = "new" };
        return context;
    }
}
