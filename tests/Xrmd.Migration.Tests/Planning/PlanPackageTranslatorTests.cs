using FluentAssertions;
using Xrmd.Migration.Planning;
using Xrmd.Migration.Records;

namespace Xrmd.Migration.Tests.Planning;

/// <summary>What the real run of a data-only package leaves out of the rows (migration scenarios spec §5.4). Invented names.</summary>
public sealed class PlanPackageTranslatorTests
{
    private static MigrationPlan Plan(params PlanComponent[] components) => new(
        new PlanPackage("https://contoso.example.com", DateTimeOffset.UnixEpoch, "00"), new PlanTarget("contoso", DateTimeOffset.UnixEpoch), [], [], components, []);

    private static MigrationRecord Row(params (string Column, MigrationValue Value)[] values) =>
        new(Guid.NewGuid(), values.ToDictionary(v => v.Column, v => v.Value, StringComparer.Ordinal));

    [Fact]
    public void Declined_value_leaves_a_multi_select_column_and_keeps_the_others()
    {
        var translator = new PlanPackageTranslator(null, Plan(new PlanComponent(PlanKind.OptionValue, "new_tags", Table: "account", Column: "new_tags", Value: 5, Create: false)));

        var some = translator.Translate("data/account/00001.jsonl.gz", Row(("new_tags", new OptionsValue([1, 5]))));
        var only = translator.Translate("data/account/00001.jsonl.gz", Row(("new_tags", new OptionsValue([5]))));

        some.Values["new_tags"].Should().BeEquivalentTo(new OptionsValue([1]));
        only.Values.Should().NotContainKey("new_tags", "a list of only declined values is left out");
    }

    [Fact]
    public void Declined_value_leaves_a_choice_column()
    {
        var translator = new PlanPackageTranslator(null, Plan(new PlanComponent(PlanKind.OptionValue, "new_tier", Table: "account", Column: "new_tier", Value: 3, Create: false)));
        translator.Translate("data/account/00001.jsonl.gz", Row(("new_tier", new OptionValue(3)), ("name", new StringValue("A")))).Values.Keys.Should().Equal("name");
    }
}
