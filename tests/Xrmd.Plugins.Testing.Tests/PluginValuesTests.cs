using FluentAssertions;
using Xrmd.Plugins;
using Xrmd.Plugins.Testing;

namespace Xrmd.Plugins.Testing.Tests;

public sealed class PluginValuesTests
{
    public static TheoryData<string, object?> Accepted()
    {
        var record = new Record("contact", Guid.NewGuid()) { ["lastname"] = "Rowe", ["parentcustomerid"] = new RecordRef("account", Guid.NewGuid()) };
        var list = new RecordList { TableName = "contact" };
        list.Add(record);
        list.Add(record);
        return new()
        {
            { "null", null },
            { "string", "text" },
            { "bool", true },
            { "int", 1 },
            { "long", 2L },
            { "double", 3.5 },
            { "decimal", 4.25m },
            { "Guid", Guid.NewGuid() },
            { "DateTime", new DateTime(2026, 12, 26, 10, 0, 0, DateTimeKind.Utc) },
            { "byte[]", new byte[] { 1, 2 } },
            { "Money", new Money(10m) },
            { "Choice", new Choice(3) },
            { "ChoiceList", new ChoiceList { new Choice(1), new Choice(2) } },
            { "RecordRef", new RecordRef("account", Guid.NewGuid()) { Name = "Alder Works" } },
            { "RecordRefList", new RecordRefList { new RecordRef("account", Guid.NewGuid()) } },
            { "Record", record },
            { "RecordList (the same record twice)", list },
            { "AliasedValue", new AliasedValue("account", "name", "Alder Works") },
        };
    }

    [Theory]
    [MemberData(nameof(Accepted))]
    public void Accepted_values_pass(string kind, object? value)
    {
        var act = () => PluginValues.Check("k", value);

        act.Should().NotThrow(kind);
    }

    [Fact]
    public void Self_holding_record_is_refused()
    {
        var record = new Record("contact", Guid.NewGuid());
        record["self"] = record;

        var act = () => PluginValues.Check("k", record);

        act.Should().Throw<PluginException>().WithMessage("The value of 'self' contains itself, which a native plug-in cannot pass.");
    }

    [Fact]
    public void Refused_value_names_the_column_that_holds_it()
    {
        var inner = new Record("contact") { ["numbers"] = new[] { 1 } };
        var list = new RecordList();
        list.Add(inner);
        var builder = new PluginContextBuilder("Create", PipelineStage.PreOperation).Shared("rows", list);

        var act = () => PluginValues.Check(builder.Build());

        act.Should().Throw<PluginException>().WithMessage(
            "The value of 'numbers' has type System.Int32[], which a native plug-in cannot pass; use one of the types of Xrmd.Plugins.");
    }
}
