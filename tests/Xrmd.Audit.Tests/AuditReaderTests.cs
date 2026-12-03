using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions.Sdk;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;

namespace Xrmd.Audit.Tests;

/// <summary>
/// The <c>AttributeAuditDetail</c> built from stored change data (plan 13, ruling A7): values typed by the current metadata (a
/// big integer as <see cref="long"/> even when it fits an <see cref="int"/>), formatted values, a cleared value left out, a
/// deleted column in <c>DeletedAttributes</c>, a deleted table without values. Since S.2f2 the reader answers on the model; each
/// assertion reads the entry as the SDK detail the organization service's edge writes out.
/// </summary>
public sealed class AuditReaderTests
{
    private static LabelSet English(string text) =>
        new() { LocalizedLabels = [new LocalizedText { Label = text, LanguageCode = 1033 }], UserLocalizedLabel = new LocalizedText { Label = text, LanguageCode = 1033 } };

    private static TableDefinition Table() => new()
    {
        LogicalName = "new_thing", SchemaName = "new_Thing",
        Attributes =
        [
            new TextColumn { LogicalName = "new_name", SchemaName = "new_Name" },
            new BigIntColumn { LogicalName = "new_big", SchemaName = "new_Big" },
            new IntegerColumn { LogicalName = "new_count", SchemaName = "new_Count" },
            new ChoiceColumn
            {
                LogicalName = "new_size", SchemaName = "new_Size",
                OptionSet = new ChoiceSet { Options = [new ChoiceOption { Label = English("Small"), Value = 1 }, new ChoiceOption { Label = English("Large"), Value = 2 }] },
            },
            new LookupColumn { LogicalName = "new_userid", SchemaName = "new_UserId", Targets = ["systemuser"] },
        ],
    };

    /// <summary>The entry as the SDK detail the edge writes out.</summary>
    private static AttributeAuditDetail Sdk(AttributeAuditEntry detail) => (AttributeAuditDetail)SdkRecords.ValueToSdk(detail)!;

    private static AttributeChange Change(Dictionary<string, object?> old, Dictionary<string, object?> @new) =>
        // Through the codec, as the reader gets it.
        (AttributeChange)ChangeData.Deserialize(ChangeData.Serialize(new AttributeChange(old, @new)));

    [Fact]
    public void Big_integer_columns_read_back_as_long()
    {
        var change = Change(new() { ["new_big"] = 5L, ["new_count"] = 4 }, new() { ["new_big"] = 6_000_000_000L, ["new_count"] = 5 });
        change.Old["new_big"].Should().BeOfType<int>("the format does not tell a small big integer from an integer");

        var detail = Sdk(AuditReader.AttributeDetail(Table(), "new_thing", change));

        detail.OldValue["new_big"].Should().BeOfType<long>().Which.Should().Be(5L);
        detail.NewValue["new_big"].Should().BeOfType<long>().Which.Should().Be(6_000_000_000L);
        detail.OldValue["new_count"].Should().BeOfType<int>().Which.Should().Be(4);
        detail.OldValue.FormattedValues["new_big"].Should().Be("5");
    }

    [Fact]
    public void Values_carry_formatted_values_and_a_cleared_value_is_left_out()
    {
        var user = new RecordReference { LogicalName = "systemuser", Id = Guid.NewGuid(), Name = "Ada" };
        var detail = Sdk(AuditReader.AttributeDetail(Table(), "new_thing",
            Change(new() { ["new_size"] = new ChoiceValue(1), ["new_userid"] = null }, new() { ["new_size"] = new ChoiceValue(2), ["new_userid"] = user })));

        detail.OldValue.LogicalName.Should().Be("new_thing");
        detail.OldValue.Attributes.Keys.Should().BeEquivalentTo(["new_size"], "a null value is not listed");
        detail.OldValue.FormattedValues["new_size"].Should().Be("Small");
        detail.NewValue.FormattedValues["new_size"].Should().Be("Large");
        detail.NewValue["new_userid"].Should().BeOfType<EntityReference>().Which.Name.Should().Be("Ada");
        detail.NewValue.FormattedValues["new_userid"].Should().Be("Ada");
        detail.DeletedAttributes.Should().BeEmpty();
        detail.InvalidNewValueAttributes.Should().BeEmpty();
    }

    [Fact]
    public void A_deleted_column_goes_to_deleted_attributes()
    {
        var detail = Sdk(AuditReader.AttributeDetail(Table(), "new_thing",
            Change(new() { ["new_gone"] = "a", ["new_name"] = "x" }, new() { ["new_gone"] = "b", ["new_name"] = "y" })));

        // Keyed by position: xrmverse keeps no column number for a deleted column.
        detail.DeletedAttributes.Should().Equal(new Dictionary<int, string> { [0] = "new_gone" });
        detail.OldValue.Attributes.Keys.Should().BeEquivalentTo(["new_name"]);
        detail.NewValue.Attributes.Keys.Should().BeEquivalentTo(["new_name"]);
    }

    [Fact]
    public void A_deleted_table_gives_entities_without_values()
    {
        var detail = Sdk(AuditReader.AttributeDetail(null, "new_gonetable", Change(new() { ["new_name"] = "x" }, new() { ["new_name"] = "y" })));

        detail.OldValue.LogicalName.Should().Be("new_gonetable");
        detail.OldValue.Attributes.Should().BeEmpty();
        detail.NewValue.Attributes.Should().BeEmpty();
        detail.DeletedAttributes.Values.Should().BeEquivalentTo(["new_name"]);
    }

    [Fact]
    public void Attribute_history_keeps_only_that_column()
    {
        var detail = Sdk(AuditReader.AttributeDetail(Table(), "new_thing",
            Change(new() { ["new_name"] = "x", ["new_count"] = 1 }, new() { ["new_name"] = "y", ["new_count"] = 2 }), "new_count"));

        detail.OldValue.Attributes.Keys.Should().BeEquivalentTo(["new_count"]);
        detail.NewValue.Attributes.Keys.Should().BeEquivalentTo(["new_count"]);
    }
}
