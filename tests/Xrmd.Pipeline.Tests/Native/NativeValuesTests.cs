using FluentAssertions;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Pipeline.Native;
using Xrmd.Plugins;
using ModelRecord = Xrmd.Model.Records.Record;

namespace Xrmd.Pipeline.Tests.Native;

/// <summary>The values a native plug-in reads and writes, converted from and to the model's (S.4a, Decision 10).</summary>
public sealed class NativeValuesTests
{
    private static readonly Guid Id = new("6f1b0c2e-0d8a-4b1e-9f0e-0a1b2c3d4e5f");

    public static TheoryData<string, object?> ModelValues() => new()
    {
        { "null", null },
        { "string", "text" },
        { "bool", true },
        { "int", 42 },
        { "long", 42L },
        { "double", 4.2 },
        { "decimal", 4.2m },
        { "Guid", Id },
        { "DateTime", new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc) },
        { "byte[]", new byte[] { 1, 2, 3 } },
        { "MoneyValue", new MoneyValue(12.5m) },
        { "ChoiceValue", new ChoiceValue(3) },
        { "ChoiceValues", new ChoiceValues { new(1), new(2) } },
        { "RecordReference", new RecordReference { LogicalName = "account", Id = Id, Name = "Contoso" } },
        { "RecordReferenceCollection", new RecordReferenceCollection { new() { LogicalName = "contact", Id = Id } } },
        { "Record", new ModelRecord("account", Id) { ["name"] = "Fabrikam", ["revenue"] = new MoneyValue(1m) } },
        {
            "RecordCollection", new RecordCollection
            {
                EntityName = "account", MoreRecords = true, PagingCookie = "cookie",
                Records = new List<ModelRecord> { new("account", Id) { ["name"] = "Adventure Works" } },
            }
        },
        { "AliasedColumnValue", new AliasedColumnValue("account", "name", "Litware") },
    };

    [Theory]
    [MemberData(nameof(ModelValues))]
    public void Every_api_value_round_trips(string type, object? model)
    {
        NativeValues.TryToApi(model, out var api).Should().BeTrue(type);

        var back = NativeValues.ToModel(api);

        back.Should().BeEquivalentTo(model, o => o.RespectingRuntimeTypes(), type);
        if (model is not null) back!.GetType().Should().Be(model.GetType());
    }

    [Fact]
    public void Api_values_have_the_api_types()
    {
        Api(new MoneyValue(2m)).Should().Be(new Money(2m));
        Api(new ChoiceValue(7)).Should().Be(new Choice(7));
        Api(new RecordReference { LogicalName = "account", Id = Id, Name = "n" }).Should().Be(new RecordRef("account", Id) { Name = "n" });
        Api(new AliasedColumnValue("a", "b", new MoneyValue(1m))).Should().Be(new AliasedValue("a", "b", new Money(1m)));
        var record = (Xrmd.Plugins.Record)Api(new ModelRecord("account", Id) { ["owner"] = new RecordReference { LogicalName = "systemuser", Id = Id } })!;
        record.TableName.Should().Be("account");
        record.Id.Should().Be(Id);
        record["owner"].Should().Be(new RecordRef("systemuser", Id));
        var list = (RecordList)Api(new RecordCollection { EntityName = "account", MoreRecords = true, PagingCookie = "c" })!;
        (list.TableName, list.MoreRecords, list.PagingCookie).Should().Be(("account", true, "c"));
    }

    [Fact]
    public void Unknown_model_value_has_no_api_value()
    {
        NativeValues.TryToApi(new ColumnSelection { AllColumns = true }, out _).Should().BeFalse();
        NativeValues.TryToApi(new FetchQuery { Text = "<fetch/>" }, out _).Should().BeFalse();
        NativeValues.TryToApi(new RelationshipName("account_contact", null), out _).Should().BeFalse();
        NativeValues.TryToApi((short)1, out _).Should().BeFalse();
    }

    [Fact]
    public void A_record_leaves_out_the_columns_with_no_api_value()
    {
        var record = (Xrmd.Plugins.Record)Api(new ModelRecord("account", Id) { ["name"] = "n", ["columns"] = new ColumnSelection() })!;

        record.Columns.Should().Equal("name");
    }

    [Fact]
    public void ToModel_refuses_a_foreign_value()
    {
        var act = () => NativeValues.ToModel(new object(), "custom");

        act.Should().Throw<PluginException>().WithMessage(
            "The value of 'custom' has type System.Object, which a native plug-in cannot pass; use one of the types of Xrmd.Plugins.");
    }

    [Fact]
    public void ToModel_refuses_a_foreign_column_value_naming_the_column()
    {
        var record = new Xrmd.Plugins.Record("account") { ["when"] = DateTimeOffset.UnixEpoch };

        var act = () => NativeValues.ToModel(record, "Target");

        act.Should().Throw<PluginException>().WithMessage("The value of 'when' has type System.DateTimeOffset*");
    }

    [Fact]
    public void ToModel_refuses_a_record_that_holds_itself()
    {
        var record = new Xrmd.Plugins.Record("account");
        record["self"] = record;

        var act = () => NativeValues.ToModel(record, "Target");

        act.Should().Throw<PluginException>().WithMessage("The value of 'self' contains itself, which a native plug-in cannot pass.");
    }

    private static object? Api(object? model)
    {
        NativeValues.TryToApi(model, out var api).Should().BeTrue();
        return api;
    }
}
