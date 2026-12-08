using FluentAssertions;
using Xrmd.Schema.Apps;

namespace Xrmd.Schema.Tests.Apps;

/// <summary>X.15b: <c>existing: true</c> tables and what the reader cannot resolve offline (<see cref="AppReference"/>).</summary>
public class AppYamlExistingTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "app-definitions", name)).ReplaceLineEndings("\n");

    private static readonly string Extension = Fixture("account-extension.yaml");

    private static string Changed(string from, string to)
    {
        Extension.Should().Contain(from);
        return Extension.Replace(from, to, StringComparison.Ordinal);
    }

    private static (int Line, int Column) Position(string yaml, string at)
    {
        var index = yaml.IndexOf(at, StringComparison.Ordinal);
        index.Should().BeGreaterThanOrEqualTo(0, $"'{at}' must be in the text");
        return (yaml[..index].Count(c => c == '\n') + 1, index - (yaml[..index].LastIndexOf('\n') + 1) + 1);
    }

    private static AppDefinitionException Refused(string yaml, string at, string messagePart)
    {
        var (line, column) = Position(yaml, at);
        var ex = FluentActions.Invoking(() => AppYaml.Read(yaml)).Should().Throw<AppDefinitionException>().Which;
        ex.Line.Should().Be(line, ex.Message);
        ex.Column.Should().Be(column, ex.Message);
        ex.Message.Should().Contain(messagePart);
        return ex;
    }

    [Fact]
    public void Existing_table_records_its_unknown_columns_as_references()
    {
        var d = AppYaml.Read(Extension);

        d.ExistingTables.Should().BeEquivalentTo(["account"]);
        d.Schema.Tables.Single(t => t.Name == "account").Columns.Select(c => c.Name).Should().Equal("ac_segment");
        var (line, column) = Position(Extension, "telephone1");
        d.References.Should().Contain(new AppReference(AppReferenceKind.Column, "account", "telephone1", line, column));
        d.References.Should().Contain(r => r.Kind == AppReferenceKind.Column && r.Table == "account" && r.Name == "name");
        d.References.Should().NotContain(r => r.Kind == AppReferenceKind.Column && r.Name == "ac_segment");
        var (tableLine, tableColumn) = Position(Extension, "account\n    existing");
        d.References.Should().Contain(new AppReference(AppReferenceKind.Table, "account", "account", tableLine, tableColumn));
        d.Ui["account"].Main!.Tabs.Single().Sections.Single().Fields.Should().Equal("name", "telephone1", "ac_segment");
        d.Ui["account"].Views.Single().Name.Should().Be("Acme Accounts");
    }

    [Theory]
    [InlineData("label: Account")]
    [InlineData("pluralLabel: Accounts")]
    [InlineData("description: An account")]
    [InlineData("primaryName: { name: name, label: Name }")]
    [InlineData("ownership: user")]
    [InlineData("tableType: Standard")]
    [InlineData("schemaName: Account")]
    [InlineData("hasNotes: true")]
    [InlineData("hasActivities: true")]
    [InlineData("isActivity: false")]
    [InlineData("isValidForQueue: true")]
    public void Existing_table_cannot_redefine_label_or_primary_name(string line)
    {
        var yaml = Changed("    existing: true\n", $"    existing: true\n    {line}\n");
        var key = line.Split(':')[0];
        var (existingLine, _) = Position(yaml, "existing: true\n");
        var ex = FluentActions.Invoking(() => AppYaml.Read(yaml)).Should().Throw<AppDefinitionException>().Which;
        ex.Line.Should().Be(existingLine + 1, ex.Message);
        ex.Column.Should().Be(5, ex.Message);
        ex.Message.Should().Contain($"cannot redefine '{key}'");
    }

    [Fact]
    public void New_column_on_existing_table_needs_the_prefix()
    {
        var yaml = Changed("{ name: ac_segment, type: choice,", "{ name: segment, type: choice,");
        Refused(yaml, "segment, type", "publisher prefix 'ac_'");
    }

    [Fact]
    public void Lookup_to_a_table_outside_the_definition_is_a_reference()
    {
        var d = AppYaml.Read(Extension);

        var (line, column) = Position(Extension, "ot_thing");
        d.References.Should().Contain(new AppReference(AppReferenceKind.LookupTarget, "ac_visit", "ot_thing", line, column));
        d.References.Should().NotContain(r => r.Name == "account" && r.Kind == AppReferenceKind.LookupTarget);
    }

    [Fact]
    public void Subgrid_relationship_outside_the_definition_is_a_reference()
    {
        // A subgrid of the visits on the existing account form: the definition's lookup makes ac_visit_ac_accountid_account (offline);
        // any other relationship name is the organization's.
        var subgrid = "              - label: Visits\n                subgrid: { table: ac_visit, relationship: ac_visit_ac_accountid_account, view: Upcoming Visits }\n";
        var withSubgrid = Changed("                fields: [name, telephone1, ac_segment]\n", "                fields: [name, telephone1, ac_segment]\n" + subgrid);
        AppYaml.Read(withSubgrid).References.Should().NotContain(r => r.Kind == AppReferenceKind.Relationship);

        var foreign = withSubgrid.Replace("ac_visit_ac_accountid_account", "ot_thing_account", StringComparison.Ordinal);
        var (line, column) = Position(foreign, "ot_thing_account");
        AppYaml.Read(foreign).References.Should().Contain(new AppReference(AppReferenceKind.Relationship, "account", "ot_thing_account", line, column));
    }

    [Fact]
    public void Relationship_typo_between_new_tables_is_still_an_error()
    {
        var yaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "app-definitions", "project-tracker.yaml"))
            .ReplaceLineEndings("\n").Replace("ac_task_ac_projectid_ac_project", "ac_task_project", StringComparison.Ordinal);
        Refused(yaml, "ac_task_project", "does not relate");
    }

    [Fact]
    public void App_role_not_defined_is_a_reference()
    {
        var d = AppYaml.Read(Extension);

        var (line, column) = Position(Extension, "Salesperson");
        d.References.Should().Contain(new AppReference(AppReferenceKind.Role, "", "Salesperson", line, column));
        d.References.Should().NotContain(r => r.Name == "Visit Planner");
        d.App.Roles.Should().Equal("Visit Planner", "Salesperson");
    }

    [Fact]
    public void Offline_definitions_have_no_references()
    {
        var d = AppYaml.Read(Fixture("project-tracker.yaml"));

        d.References.Should().BeEmpty();
        d.ExistingTables.Should().BeEmpty();
    }

    [Fact]
    public void Typo_in_a_definition_table_is_still_an_error()
    {
        var yaml = Changed("fields: [ac_name, ac_accountid, ac_thingid, ac_visitdate, ownerid]", "fields: [ac_name, ac_accountid, ac_thingid, ac_visitdat, ownerid]");
        Refused(yaml, "ac_visitdat, ownerid", "'ac_visitdat' is not a column of table 'ac_visit'");
    }

    [Fact]
    public void Role_on_a_table_outside_the_definition_is_still_an_error()
    {
        Refused(Changed("      account: { read: organization }", "      ot_thing: { read: organization }"), "ot_thing:", "neither a table of this definition");
    }

    [Fact]
    public void A_definition_with_references_is_not_built_offline()
    {
        FluentActions.Invoking(() => AppSolutionBuilder.Zip(AppYaml.Read(Extension))).Should().Throw<AppDefinitionException>()
            .Which.Message.Should().Contain("--profile");
    }

    private static string WithVisitSubgrid(string table, string view) => Changed(
        "                fields: [ac_name, ac_accountid, ac_thingid, ac_visitdate, ownerid]\n",
        "                fields: [ac_name, ac_accountid, ac_thingid, ac_visitdate, ownerid]\n" +
        $"              - label: Related\n                subgrid: {{ table: {table}, relationship: some_relationship, view: {view} }}\n");

    [Fact]
    public void Subgrid_view_of_an_existing_table_resolves_against_the_definition_first()
    {
        var d = AppYaml.Read(WithVisitSubgrid("account", "acme accounts"));

        d.References.Should().NotContain(r => r.Kind == AppReferenceKind.View);
    }

    [Fact]
    public void Subgrid_view_of_an_existing_table_not_in_the_definition_is_a_reference()
    {
        var yaml = WithVisitSubgrid("account", "Active Accounts");
        var (line, column) = Position(yaml, "Active Accounts");

        AppYaml.Read(yaml).References.Should().Contain(new AppReference(AppReferenceKind.View, "account", "Active Accounts", line, column));
    }

    [Fact]
    public void Subgrid_view_of_a_table_outside_the_definition_is_a_reference()
    {
        var yaml = WithVisitSubgrid("contact", "Active Contacts");
        var (line, column) = Position(yaml, "Active Contacts");

        AppYaml.Read(yaml).References.Should().Contain(new AppReference(AppReferenceKind.View, "contact", "Active Contacts", line, column));
    }

    [Fact]
    public void Needs_profile_error_reports_the_first_reference_by_position()
    {
        // A subgrid reference is recorded after the whole definition is read, so it is last in discovery order but first by position.
        var yaml = Changed("                fields: [name, telephone1, ac_segment]\n", "                fields: [ac_segment]\n              - label: Related\n                subgrid: { table: contact, relationship: contact_account, view: Active Contacts }\n")
            .Replace("sort: [{ column: name }]", "sort: [{ column: ac_segment }]", StringComparison.Ordinal);
        var d = AppYaml.Read(yaml);
        var first = d.References.OrderBy(r => r.Line).ThenBy(r => r.Column).First();

        var ex = FluentActions.Invoking(() => AppSolutionBuilder.Zip(d)).Should().Throw<AppDefinitionException>().Which;
        ex.Line.Should().Be(first.Line);
        ex.Column.Should().Be(first.Column);
        ex.Message.Should().Contain($"'{first.Name}'");
    }
}
