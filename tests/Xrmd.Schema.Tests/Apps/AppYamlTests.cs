using FluentAssertions;
using Xrmd.Schema.Apps;

namespace Xrmd.Schema.Tests.Apps;

public class AppYamlTests
{
    private static readonly string Reference =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "app-definitions", "project-tracker.yaml")).ReplaceLineEndings("\n");

    /// <summary>The reference example with the first <paramref name="from"/> replaced by <paramref name="to"/>.</summary>
    private static string Changed(string from, string to)
    {
        Reference.Should().Contain(from);
        var at = Reference.IndexOf(from, StringComparison.Ordinal);
        return Reference[..at] + to + Reference[(at + from.Length)..];
    }

    /// <summary>Reads <paramref name="yaml"/>, expects a refusal at the first <paramref name="at"/> of the text (line and column, 1-based).</summary>
    private static AppDefinitionException Refused(string yaml, string at, string? messagePart = null)
    {
        var index = yaml.IndexOf(at, StringComparison.Ordinal);
        index.Should().BeGreaterThanOrEqualTo(0, $"'{at}' must be in the text");
        var line = yaml[..index].Count(c => c == '\n') + 1;
        var column = index - (yaml[..index].LastIndexOf('\n') + 1) + 1;
        var ex = FluentActions.Invoking(() => AppYaml.Read(yaml)).Should().Throw<AppDefinitionException>().Which;
        ex.Line.Should().Be(line, ex.Message);
        ex.Column.Should().Be(column, ex.Message);
        if (messagePart is not null) ex.Message.Should().Contain(messagePart);
        return ex;
    }

    [Fact]
    public void Reads_the_reference_example()
    {
        var d = AppYaml.Read(Reference);

        d.Solution.Should().BeEquivalentTo(new AppSolution("ProjectTracker", "Project Tracker", "1.0.0.0", new AppPublisher("acme", "Acme", "ac", 12000)));
        d.Schema.Publisher.Should().Be("ac");
        d.Schema.Tables.Should().HaveCount(2);
        d.Schema.Choices.Should().ContainSingle();
        d.Ui.Values.Count(u => u.Main is not null).Should().Be(2);
        d.Ui.Values.Sum(u => u.Views.Count).Should().Be(4);
        d.Roles.Should().HaveCount(2);
        d.App.Navigation.Should().HaveCount(1);
        d.App.Navigation[0].Groups[0].Tables.Should().Equal("ac_project", "ac_task");
        d.App.Roles.Should().Equal("Project Manager", "Project Member");

        var subgrid = d.Ui["ac_project"].Main!.Tabs[1].Sections[0].Subgrid!;
        subgrid.Table.Should().Be("ac_task");
        subgrid.Relationship.Should().Be("ac_task_ac_projectid_ac_project");
        subgrid.View.Should().Be("Open Tasks");
        d.Ui["ac_project"].Main!.Tabs[0].Sections[0].Columns.Should().Be(2);
        d.Ui["ac_task"].Main!.Tabs[0].Sections[0].Columns.Should().Be(1);
        d.Ui["ac_project"].QuickCreate!.Fields.Should().Equal("ac_name", "ac_startdate");

        var active = d.Ui["ac_project"].Views[0];
        active.Name.Should().Be("Active Projects");
        active.Filter.Should().BeEquivalentTo([new AppViewFilter("statecode", "eq", ["0"])]);
        active.Sort.Should().BeEquivalentTo([new AppSort("ac_startdate", true)]);
        d.Ui["ac_project"].Views[1].Sort.Should().BeEquivalentTo([new AppSort("ac_name", false)]);
        d.Ui["ac_task"].Views[0].Filter.Should().BeEquivalentTo([new AppViewFilter("statecode", "eq", ["0"]), new AppViewFilter("ac_duedate", "not-null", [])], o => o.WithStrictOrdering());
        d.Ui["ac_task"].Views[1].Filter.Should().BeEquivalentTo([new AppViewFilter("ownerid", "eq-userid", [])]);

        d.Roles[0].Privileges["ac_project"].Should().BeEquivalentTo(new AppPrivilege
        {
            Create = "organization", Read = "organization", Write = "organization", Delete = "organization",
            Append = "organization", AppendTo = "organization", Assign = "organization", Share = "organization",
        }, o => o.Excluding(x => x.All));
        d.Roles[1].Privileges["ac_project"].Should().BeEquivalentTo(new AppPrivilege { Read = "organization", AppendTo = "organization" });
        d.Roles[1].Privileges["ac_task"].Should().BeEquivalentTo(new AppPrivilege { Create = "user", Read = "user", Write = "user", Append = "user", AppendTo = "organization" });
    }

    [Fact]
    public void Unknown_key_is_refused_with_its_line()
    {
        var yaml = Changed("  displayName: Project Tracker\n  roles:", "  displayName: Project Tracker\n  colour: red\n  roles:");
        Refused(yaml, "colour", "Unknown key 'colour'");
        Refused(Changed("tables:\n", "colour: red\ntables:\n"), "colour: red", "Unknown key 'colour'");
    }

    [Fact]
    public void Form_field_must_be_a_column_of_its_table()
    {
        // ac_budget is a column of ac_project, not of ac_task.
        Refused(Changed("fields: [ac_name, ac_projectid, ac_duedate, ownerid]", "fields: [ac_name, ac_budget, ac_duedate, ownerid]"), "ac_budget, ac_duedate, ownerid", "ac_budget");
        Refused(Changed("quickCreate: { fields: [ac_name, ac_startdate] }", "quickCreate: { fields: [ac_name, ac_task.ac_budget] }"), "ac_task.ac_budget", "not a column of table 'ac_project'");
        Refused(Changed("columns: [ac_name, ac_status, ac_budget]", "columns: [ac_name, ac_nope, ac_budget]"), "ac_nope", "ac_nope");
        Refused(Changed("sort: [{ column: ac_name }]", "sort: [{ column: ac_nope }]"), "ac_nope");
        Refused(Changed("filter: { statecode: active, ac_duedate:", "filter: { statecode: active, ac_nope:"), "ac_nope", "ac_nope");
    }

    [Fact]
    public void Owner_is_a_column_of_user_owned_tables_only()
    {
        var org = Changed("    label: Task\n    pluralLabel: Tasks\n    ownership: user", "    label: Task\n    pluralLabel: Tasks\n    ownership: organization");
        Refused(org, "ownerid]\n      quickCreate: { fields: [ac_name, ac_projectid] }", "ownerid");
    }

    [Fact]
    public void Duplicate_names_are_refused()
    {
        Refused(Changed("name: All Projects", "name: Active Projects"), "name: Active Projects\n        columns: [ac_name, ac_status, ac_budget]", "defined more than once");
        Refused(Changed("name: Project Member", "name: Project Manager"), "name: Project Manager\n    privileges:\n      ac_project: { read: organization, appendTo: organization }", "defined more than once");
    }

    [Fact]
    public void Lookup_targets_are_definition_tables_or_standard_ones()
    {
        AppYaml.Read(Changed("target: contact", "target: account")).Schema.Tables[0].Columns.Should().Contain(c => c.Target == "account");
        foreach (var standard in new[] { "contact", "account", "systemuser", "team", "businessunit", "ac_task" })
            AppYaml.Read(Changed("target: contact", $"target: {standard}")).Should().NotBeNull();
        // X.15b: a target outside the definition is a table of the organization, resolved with --profile.
        AppYaml.Read(Changed("target: contact", "target: ac_missing")).References.Should().ContainSingle(r => r.Kind == AppReferenceKind.LookupTarget && r.Name == "ac_missing");
        AppYaml.Read(Changed("target: contact", "target: opportunity")).References.Should().ContainSingle(r => r.Kind == AppReferenceKind.LookupTarget && r.Name == "opportunity");
    }

    [Fact]
    public void Choice_column_must_use_a_defined_choice()
    {
        Refused(Changed("choice: ac_projectstatus", "choice: ac_other"), "ac_other", "'ac_other'");
    }

    [Fact]
    public void Choice_column_needs_exactly_one_of_choice_and_options()
    {
        Refused(Changed("choice: ac_projectstatus, ", ""), "{ name: ac_status", "either choice");
        Refused(Changed("choice: ac_projectstatus,", "choice: ac_projectstatus, options: [{ value: 12000000, label: A }],"), "{ name: ac_status", "not both");
    }

    [Fact]
    public void Unsupported_column_type_is_refused()
    {
        Refused(Changed("type: money", "type: file"), "file", "not supported in app definitions yet");
        foreach (var type in new[] { "image", "customer", "choices" })
            Refused(Changed("type: money", $"type: {type}"), $"{type}, label: Budget", "not supported in app definitions yet");
        Refused(Changed("type: money", "type: money, calculated: x"), "calculated", "not supported in app definitions yet");
        Refused(Changed("type: money", "type: money, rollup: x"), "rollup", "not supported in app definitions yet");
        Refused(Changed("type: money", "type: money, formula: x"), "formula", "not supported in app definitions yet");
        Refused(Changed("type: money", "type: nonsense"), "{ name: ac_budget", "nonsense");
    }

    [Fact]
    public void Unsupported_table_features_are_refused()
    {
        Refused(Changed("    ownership: user\n    primaryName: { name: ac_name, label: Name, maxLength: 200 }", "    ownership: user\n    isActivity: true\n    primaryName: { name: ac_name, label: Name, maxLength: 200 }"), "isActivity", "not supported in app definitions yet");
        Refused(Changed("    ownership: user\n    primaryName: { name: ac_name, label: Name, maxLength: 200 }", "    ownership: user\n    tableType: Elastic\n    primaryName: { name: ac_name, label: Name, maxLength: 200 }"), "Elastic", "not supported in app definitions yet");
        Refused(Changed("    ownership: user\n    primaryName: { name: ac_name, label: Name, maxLength: 200 }", "    ownership: user\n    manyToMany: []\n    primaryName: { name: ac_name, label: Name, maxLength: 200 }"), "manyToMany", "not supported in app definitions yet");
        Refused(Reference + "existing: true\n", "existing", "not supported in app definitions yet");
        // X.15c: describe and lock are a command and a file, not keys of the definition.
        Refused(Reference + "describe: true\n", "describe", "Unknown key 'describe'");
        Refused(Reference + "lock: true\n", "lock", "Unknown key 'lock'");
    }

    [Fact]
    public void Microsoft_prefix_is_refused()
    {
        Refused(Changed("prefix: ac", "prefix: msdyn"), "msdyn", "Microsoft");
        Refused(Changed("uniqueName: acme", "uniqueName: MicrosoftThing"), "MicrosoftThing", "Microsoft");
        Refused(Changed("prefix: ac", "prefix: ADX"), "ADX", "Microsoft");
    }

    [Fact]
    public void Solution_values_are_checked()
    {
        Refused(Changed("version: 1.0.0.0", "version: one"), "one", "version");
        Refused(Changed("optionValuePrefix: 12000", "optionValuePrefix: 5"), "5 }", "optionValuePrefix");
        Refused(Changed("name: ProjectTracker", "name: Project Tracker"), "Project Tracker\n  displayName", "name");
    }

    [Fact]
    public void App_roles_must_be_defined_roles()
    {
        // X.15b: a role the definition does not define is a role of the organization, resolved with --profile.
        AppYaml.Read(Changed("roles: [Project Manager, Project Member]", "roles: [Project Manager, Project Boss]")).References.Should()
            .ContainSingle(r => r.Kind == AppReferenceKind.Role && r.Name == "Project Boss");
    }

    [Fact]
    public void Role_privileges_name_known_tables_and_depths()
    {
        Refused(Changed("ac_project: { all: organization }", "ac_other: { all: organization }"), "ac_other", "'ac_other'");
        Refused(Changed("ac_project: { read: organization, appendTo: organization }", "ac_project: { read: everyone }"), "everyone", "everyone");
        Refused(Changed("ac_project: { read: organization, appendTo: organization }", "ac_project: { reed: organization }"), "reed", "Unknown key 'reed'");
        Refused(Changed("ac_project: { read: organization, appendTo: organization }", "ac_project: { all: user, read: organization }"), "all: user", "all");
        AppYaml.Read(Changed("ac_project: { read: organization, appendTo: organization }", "ac_project: { read: organization }\n      contact: { read: organization }")).Roles[1].Privileges.Should().ContainKey("contact");
    }

    [Fact]
    public void Navigation_tables_must_be_defined_tables_or_standard_ones()
    {
        AppYaml.Read(Changed("items: [ac_project, ac_task]", "items: [ac_project, account, contact]")).App.Navigation[0].Groups[0].Tables.Should().Contain("account");
        Refused(Changed("items: [ac_project, ac_task]", "items: [ac_project, ac_missing]"), "ac_missing", "'ac_missing'");
        Refused(Changed("items: [ac_project, ac_task]", "items: [ac_project, { dashboard: x }]"), "{ dashboard: x }", "not supported in app definitions yet");
    }

    [Fact]
    public void Subgrid_must_name_a_related_table_relationship_and_view()
    {
        // X.15b: a table outside the definition is the organization's (with its relationship), resolved with --profile.
        AppYaml.Read(Changed("table: ac_task, relationship", "table: ac_nope, relationship")).References.Should()
            .Contain(r => r.Kind == AppReferenceKind.Table && r.Name == "ac_nope").And.Contain(r => r.Kind == AppReferenceKind.Relationship);
        Refused(Changed("relationship: ac_task_ac_projectid_ac_project", "relationship: ac_wrong"), "ac_wrong", "ac_task_ac_projectid_ac_project");
        Refused(Changed("view: Open Tasks", "view: Nope"), "Nope", "'Nope'");
    }

    [Fact]
    public void Section_has_fields_or_a_subgrid()
    {
        Refused(Changed("                fields: [ac_name, ac_status, ac_startdate, ac_budget, ac_contactid, ownerid]", "                fields: [ac_name]\n                subgrid: { table: ac_task, relationship: ac_task_ac_projectid_ac_project, view: Open Tasks }"), "subgrid:", "not both");
        Refused(Changed("                columns: 2\n", "                columns: 5\n"), "5\n", "columns");
    }

    [Fact]
    public void A_field_is_on_a_form_once()
    {
        Refused(Changed("fields: [ac_name, ac_status, ac_startdate, ac_budget, ac_contactid, ownerid]", "fields: [ac_name, ac_status, ac_name]"), "ac_name]", "more than once");
    }

    [Fact]
    public void Filter_values_are_checked()
    {
        var read = AppYaml.Read(Changed("filter: { statecode: active, ac_duedate: { not-null: true } }", "filter: { statecode: inactive, statuscode: { in: [1, 2] }, ac_name: { ne: x }, ac_projectid: { null: true } }"));
        read.Ui["ac_task"].Views[0].Filter.Should().BeEquivalentTo(
            [new AppViewFilter("statecode", "eq", ["1"]), new AppViewFilter("statuscode", "in", ["1", "2"]),
             new AppViewFilter("ac_name", "ne", ["x"]), new AppViewFilter("ac_projectid", "null", [])], o => o.WithStrictOrdering());
        Refused(Changed("statecode: active, ac_duedate", "statecode: maybe, ac_duedate"), "maybe", "active or inactive");
        Refused(Changed("{ not-null: true }", "{ like: x }"), "like", "like");
        Refused(Changed("{ not-null: true }", "{ not-null: false }"), "false", "true");
        Refused(Changed("ownerid: { eq-userid: true }", "ac_name: { eq-userid: true }"), "eq-userid", "eq-userid");
    }

    private const string Guid1 = "5c1e7a00-3b4d-5f60-8a71-92b3c4d5e601";

    [Fact]
    public void Lookup_filter_values_are_ids()
    {
        var yaml = Changed("filter: { statecode: active, ac_duedate: { not-null: true } }", "filter: { statecode: active, ac_projectid: { eq: not-an-id } }");
        Refused(yaml, "not-an-id", "GUID");
        Refused(yaml.Replace("{ eq: not-an-id }", "{ in: [" + Guid1 + ", nope] }"), "nope", "GUID");
        Refused(yaml.Replace("{ eq: not-an-id }", "{ ne: x }"), "x }", "GUID");
        AppYaml.Read(yaml.Replace("{ eq: not-an-id }", "{ in: [" + Guid1 + "] }")).Ui["ac_task"].Views[0].Filter[1].Values.Should().Equal(Guid1);
    }

    [Fact]
    public void Bool_and_datetime_filter_values_are_typed()
    {
        var withColumns = Changed("      - { name: ac_projectid, type: lookup, target: ac_project, label: Project }",
            "      - { name: ac_projectid, type: lookup, target: ac_project, label: Project }\n      - { name: ac_done, type: bool, label: Done }");
        string With(string filter) => withColumns.Replace("filter: { statecode: active, ac_duedate: { not-null: true } }", "filter: { statecode: active, " + filter + " }");
        AppYaml.Read(With("ac_done: true")).Ui["ac_task"].Views[0].Filter[1].Values.Should().Equal("true");
        AppYaml.Read(With("ac_done: { ne: false }")).Should().NotBeNull();
        Refused(With("ac_done: yes"), "yes }", "true or false");
        Refused(With("ac_done: 1"), "1 }", "true or false");
        AppYaml.Read(With("ac_duedate: { eq: 2026-12-31 }")).Should().NotBeNull();
        AppYaml.Read(With("ac_duedate: { in: [2026-12-31, '2026-12-31T08:00:00Z'] }")).Should().NotBeNull();
        Refused(With("ac_duedate: { eq: tomorrow }"), "tomorrow", "ISO date");
        Refused(With("ac_duedate: { eq: 31/12/2026 }"), "31/12/2026", "ISO date");
        Refused(With("ac_duedate: { eq: 2026-13-45 }"), "2026-13-45", "ISO date");
        Refused(With("createdon: { eq: soon }"), "soon", "ISO date");
    }

    [Fact]
    public void Relationship_name_over_100_characters_is_refused()
    {
        string Yaml(string table, string column) => $$"""
            solution: { name: Long, displayName: Long, version: 1.0.0.0, publisher: { uniqueName: acme, displayName: Acme, prefix: ac, optionValuePrefix: 12000 } }
            tables:
              - name: {{table}}
                label: Thing
                primaryName: { name: ac_name, label: Name }
                columns:
                  - { name: {{column}}, type: lookup, target: {{table}}, label: Parent }
            roles: []
            app: { name: ac_Long, displayName: Long, navigation: [{ area: A, groups: [{ group: G, items: [{{table}}] }] }] }
            """;
        var table = "ac_" + new string('t', 40);
        var column = "ac_" + new string('c', 40);
        var ex = Refused(Yaml(table, column), table + ", label: Parent", "longer than 100 characters");
        ex.Message.Should().Contain($"{table}_{column}_{table}");
        AppYaml.Read(Yaml("ac_thing", column)).Should().NotBeNull();
    }

    [Fact]
    public void Assign_and_share_are_refused_on_tables_without_them()
    {
        const string Org = "ac_project: { read: organization, appendTo: organization }";
        string Role(string privileges) => Changed(Org, Org + "\n      " + privileges);
        // An organization-owned table of the definition: no Assign and Share privilege; 'all' expands without them.
        var owned = Changed("ownership: user", "ownership: organization").Replace("ac_contactid, ownerid]", "ac_contactid]").Replace("ac_startdate, ownerid]", "ac_startdate]");
        owned.Should().NotBe(Reference);
        Refused(owned.Replace("ac_project: { all: organization }", "ac_project: { assign: organization }"), "assign", "'assign'");
        Refused(owned.Replace("ac_project: { all: organization }", "ac_project: { read: organization, share: organization }"), "share", "'share'");
        var all = AppYaml.Read(owned).Roles[0].Privileges["ac_project"];
        (all.Create, all.Assign, all.Share).Should().Be(("organization", null, null));
        // The standard tables the business owns: no Assign, Share or user depth; account and contact have every right and depth.
        foreach (var table in new[] { "systemuser", "team", "businessunit" })
        {
            Refused(Role(table + ": { assign: organization }"), "assign", "'assign'");
            Refused(Role(table + ": { read: user }"), "user }", "not 'user'");
            Refused(Role(table + ": { all: user }"), "user }", "not 'user'");
            var privilege = AppYaml.Read(Role(table + ": { all: businessUnit }")).Roles[1].Privileges[table];
            (privilege.Read, privilege.Assign, privilege.Share).Should().Be(("businessUnit", null, null));
        }
        foreach (var table in new[] { "account", "contact" })
        {
            var privilege = AppYaml.Read(Role(table + ": { all: user }")).Roles[1].Privileges[table];
            (privilege.Read, privilege.Assign, privilege.Share).Should().Be(("user", "user", "user"));
        }
    }

    [Fact]
    public void Column_keys_that_are_not_built_are_refused()
    {
        var yaml = Changed("      - { name: ac_projectid, type: lookup, target: ac_project, label: Project }",
            "      - { name: ac_projectid, type: lookup, target: ac_project, label: Project }\n      - { name: ac_note, type: string, label: Note, maxSizeInKB: 10 }");
        Refused(yaml, "maxSizeInKB", "not supported in app definitions yet");
    }

    [Fact]
    public void Empty_and_malformed_files_are_refused()
    {
        Refused("", "", "empty");
        FluentActions.Invoking(() => AppYaml.Read("solution: [")).Should().Throw<AppDefinitionException>();
        Refused("- a\n- b\n", "- a", "mapping");
    }

    [Fact]
    public void Two_lookups_to_one_target_make_two_relationships_and_a_subgrid_names_either()
    {
        var two = Changed("      - { name: ac_projectid, type: lookup, target: ac_project, label: Project }",
            "      - { name: ac_projectid, type: lookup, target: ac_project, label: Project }\n      - { name: ac_relatedid, type: lookup, target: ac_project, label: Related project }");
        two = two.Replace("relationship: ac_task_ac_projectid_ac_project", "relationship: ac_task_ac_relatedid_ac_project");
        AppYaml.Read(two).Ui["ac_project"].Main!.Tabs[1].Sections[0].Subgrid!.Relationship.Should().Be("ac_task_ac_relatedid_ac_project");
        var ex = Refused(two.Replace("relationship: ac_task_ac_relatedid_ac_project", "relationship: ac_project_ac_task"), "ac_project_ac_task", "ac_task_ac_projectid_ac_project");
        ex.Message.Should().Contain("ac_task_ac_relatedid_ac_project");
    }

    [Theory]
    [InlineData("fields: [ac_name, ac_status, ac_startdate, ac_budget, ac_contactid, ownerid]", "fields: [ac_name, ~]")]
    [InlineData("quickCreate: { fields: [ac_name, ac_startdate] }", "quickCreate: { fields: [ac_name, null] }")]
    [InlineData("columns: [ac_name, ac_status, ac_startdate, ownerid]", "columns: [ac_name, ~]")]
    [InlineData("sort: [{ column: ac_startdate, descending: true }]", "sort: [{ column: ~ }]")]
    [InlineData("roles: [Project Manager, Project Member]", "roles: [Project Manager, ~]")]
    [InlineData("items: [ac_project, ac_task]", "items: [ac_project, ~]")]
    [InlineData("- area: Work", "- area: ~")]
    [InlineData("- group: Projects", "- group: ~")]
    public void A_null_list_item_is_refused_at_the_node(string from, string to)
    {
        FluentActions.Invoking(() => AppYaml.Read(Changed(from, to))).Should().Throw<AppDefinitionException>().Which.Message.Should().Contain("needs");
    }

    [Fact]
    public void An_empty_list_item_is_refused()
    {
        FluentActions.Invoking(() => AppYaml.Read(Changed("items: [ac_project, ac_task]", "items:\n            - ac_project\n            -")))
            .Should().Throw<AppDefinitionException>().Which.Message.Should().Contain("needs");
    }

    [Fact]
    public void Names_are_compared_ignoring_case()
    {
        Refused(Changed("name: All Projects", "name: active projects"), "name: active projects", "more than once");
        AppYaml.Read(Changed("roles: [Project Manager, Project Member]", "roles: [project manager, Project Member]")).App.Roles.Should().Contain("project manager");
        Refused(Changed("roles: [Project Manager, Project Member]", "roles: [Project Manager, project manager]"), "project manager]", "more than once");
    }
}
