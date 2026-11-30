using FluentAssertions;
using Xrmd.Migration.Planning;

namespace Xrmd.Migration.Tests.Planning;

/// <summary>The plan file of a data migration (scenarios spec §5.2): reader, writer and decision rules. Invented names.</summary>
public sealed class PlanFileTests
{
    private const string Example = """
        version: 1
        package: { source: https://contoso.example.com, createdOn: 2026-11-28T09:00:00Z, sha256: 3f1c }
        target: { organization: contoso, checkedOn: 2026-11-28T09:12:00Z }
        maps: [sales.yaml]
        publishers:
          - { uniqueName: contoso, prefix: new, optionValuePrefix: 10000, exists: false }
        components:
          - { kind: table, name: new_project, rows: 1745, create: null }
          - { kind: column, table: account, name: new_segment, type: picklist, rows: 319, create: yes }
          - { kind: optionvalue, table: account, column: new_segment, value: 100000003, label: Partner, rows: 12, create: no }
          - { kind: relationship, name: new_project_account, type: OneToMany, from: new_project, to: account, create: null }
          - { kind: statusreason, table: new_project, state: 1, value: 100000002, label: Merged, rows: 4, create: null }
          - { kind: archive, source: quote, target: xrmva_quote, rows: 5120, create: null }
        blocking:
          - { kind: column-type, table: account, name: new_code, source: string(100), target: integer, rows: 319 }
        """;

    [Fact]
    public void Round_trip_keeps_every_field()
    {
        var plan = PlanReader.Read(Example);

        plan.Package.Should().Be(new PlanPackage("https://contoso.example.com", new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.Zero), "3f1c"));
        plan.Target.Should().Be(new PlanTarget("contoso", new DateTimeOffset(2026, 11, 28, 9, 12, 0, TimeSpan.Zero)));
        plan.Maps.Should().Equal("sales.yaml");
        plan.Publishers.Should().Equal(new PlanPublisher("contoso", "new", 10000, false));
        plan.Components.Select(c => c.Create).Should().Equal(null, true, false, null, null, null);
        plan.Components[2].Should().Be(new PlanComponent(PlanKind.OptionValue, "new_segment", Table: "account", Column: "new_segment", Value: 100000003,
            Label: "Partner", Rows: 12, Create: false));
        plan.Components[3].Should().Be(new PlanComponent(PlanKind.Relationship, "new_project_account", Type: "OneToMany", From: "new_project", To: "account"));
        plan.Components[4].Should().Be(new PlanComponent(PlanKind.StatusReason, "new_project", Table: "new_project", Value: 100000002, State: 1, Label: "Merged", Rows: 4));
        plan.Components[5].Should().Be(new PlanComponent(PlanKind.Archive, "quote", Source: "quote", Target: "xrmva_quote", Rows: 5120));
        plan.Blocking.Should().Equal(new PlanBlocking("column-type", "account", "new_code", "string(100)", "integer", 319));

        var again = PlanReader.Read(PlanWriter.Write(plan));
        again.Should().BeEquivalentTo(plan, o => o.WithStrictOrdering());
    }

    private const string ColumnEntry = "{ kind: column, table: account, name: new_segment, type: picklist, rows: 319, create: yes }";

    [Theory]
    [InlineData("{ kind: column, table: account, name: new_segment, type: picklist, rows: 319, creat: yes }", "creat")]
    [InlineData("{ kind: column, table: account, name: new_segment, type: picklist, rows: 319, create: maybe }", "maybe")]
    public void Plan_with_unknown_key_or_bad_decision_is_refused_with_its_line(string entry, string word)
    {
        var act = () => PlanReader.Read(Example.Replace(ColumnEntry, entry));
        act.Should().Throw<PlanFileException>().Which.Message.Should().Contain("line 9").And.Contain(word);
    }

    [Fact]
    public void Duplicated_entry_is_refused()
    {
        var yaml = Example.Replace("  - { kind: archive,", "  - { kind: table, name: new_project, rows: 1, create: yes }\n  - { kind: archive,");
        var act = () => PlanReader.Read(yaml);
        act.Should().Throw<PlanFileException>().Which.Message.Should().Contain("duplicated").And.Contain("new_project");
    }

    [Fact]
    public void Declined_table_declines_its_columns_and_relationships()
    {
        var plan = Plan(
            new PlanComponent(PlanKind.Table, "new_project", Create: false),
            new PlanComponent(PlanKind.Column, "new_code", Table: "new_project", Type: "string", Create: true),
            new PlanComponent(PlanKind.Relationship, "new_project_account", Type: "OneToMany", From: "new_project", To: "account"),
            new PlanComponent(PlanKind.StatusReason, "new_project", Table: "new_project", Value: 100000002, State: 1));

        var effective = plan.Effective();

        effective.Components.Select(c => c.Create).Should().Equal(false, false, false, false);
        effective.Undecided.Should().BeEmpty();
        plan.Undecided.Should().BeEmpty("Undecided looks at the effective decisions");
    }

    [Fact]
    public void Declined_table_declines_the_lookups_that_point_to_it()
    {
        var plan = Plan(
            new PlanComponent(PlanKind.Table, "new_project", Create: false),
            new PlanComponent(PlanKind.Column, "new_projectid", Table: "contact", Type: "Lookup", To: "new_project", Create: true),
            new PlanComponent(PlanKind.Column, "new_accountid", Table: "contact", Type: "Lookup", To: "account", Create: true));

        plan.Effective().Components.Select(c => c.Create).Should().Equal(false, false, true);
    }

    [Fact]
    public void Decisions_survive_a_refresh()
    {
        var previous = Plan(new PlanComponent(PlanKind.Table, "new_a", Create: true), new PlanComponent(PlanKind.Table, "new_b", Create: false));
        var fresh = Plan(new PlanComponent(PlanKind.Table, "new_a", Rows: 7), new PlanComponent(PlanKind.Table, "new_c"));

        var merged = fresh.WithDecisionsOf(previous);

        merged.Components.Select(c => (c.Name, c.Create, c.Rows)).Should().Equal(("new_a", (bool?)true, 7L), ("new_c", (bool?)null, 0L));
    }

    private static MigrationPlan Plan(params PlanComponent[] components) => new(
        new PlanPackage("https://contoso.example.com", DateTimeOffset.UnixEpoch, "00"), new PlanTarget("contoso", DateTimeOffset.UnixEpoch),
        [], [], components, []);
}
