using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Xrmd.Schema.Apps;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Schema.Tests.Apps;

/// <summary>X.15c task 4: an organization's export of a solution described back into an app definition, with a round trip per component.</summary>
public class AppDescriberTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "app-definitions", name)).ReplaceLineEndings("\n");

    private static AppDefinition Tracker() => AppYaml.Read(Fixture("project-tracker.yaml"));

    private static SourceFiles Built() => AppSolutionBuilder.Folder(Tracker());

    /// <summary>The organization the built tracker was imported into: it holds the solution, unmanaged, with its export.</summary>
    private static OrgSnapshot Org(SourceFiles export, bool managed = false) =>
        new(new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase), [], new OrgSolution("ProjectTracker", managed, managed ? null : export));

    private static AppDescription Describe(SourceFiles export) => AppDescriber.Describe(export, Org(export));

    private static string Text(SourceFiles files, string path) => Encoding.UTF8.GetString(files[path]).TrimStart('﻿');

    private static string PathOf(SourceFiles files, string prefix) => files.Keys.Single(p => p.StartsWith(prefix, StringComparison.Ordinal));

    private static SourceFiles Edit(SourceFiles files, string path, Func<string, string> change)
    {
        var result = new SourceFiles();
        foreach (var (p, bytes) in files) result.Add(p, p == path ? new UTF8Encoding(false).GetBytes(change(Text(files, p))) : bytes);
        return result;
    }

    private static SourceFiles Add(SourceFiles files, string path, string text)
    {
        var result = new SourceFiles();
        foreach (var (p, bytes) in files) result.Add(p, bytes);
        result.Add(path, new UTF8Encoding(false).GetBytes(text));
        return result;
    }

    /// <summary>The tracker with every id the build gives it written out, the views of each table in the describer's order (the default first, then by name).</summary>
    private static AppDefinition TrackerWithIds()
    {
        var d = Tracker();
        const string Prefix = "ac";
        var ui = d.Ui.ToDictionary(p => p.Key, p =>
        {
            var table = p.Key;
            var views = p.Value.Views.Select(v => v with { Id = AppIds.Of(Prefix, "view", $"{table}|{v.Name}") }).ToList();
            var ordered = views.Take(1).Concat(views.Skip(1).OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase)).ToList();
            return p.Value with
            {
                Main = p.Value.Main! with { Id = AppIds.Of(Prefix, "form", $"{table}|main") },
                QuickCreate = p.Value.QuickCreate! with { Id = AppIds.Of(Prefix, "form", $"{table}|quick") },
                Views = ordered,
                GeneratedViewIds = new AppGeneratedViewIds(AppIds.Of(Prefix, "view-generated", $"{table}|quickfind"),
                    AppIds.Of(Prefix, "view-generated", $"{table}|lookup"), AppIds.Of(Prefix, "view-generated", $"{table}|associated")),
            };
        });
        var roles = d.Roles.Select(r => r with { Id = AppIds.Of(Prefix, "role", r.Name) }).ToList();
        return d with { Ui = ui, Roles = roles };
    }

    [Fact]
    public void Describes_a_built_project_tracker_back_to_an_equal_definition()
    {
        var built = Built();
        var description = Describe(built);

        description.Kept.Should().BeEmpty();
        description.Rewritten.Should().BeEmpty();
        AppYamlWriter.Write(description.Definition).Should().Be(AppYamlWriter.Write(TrackerWithIds()));
        // Building what was described gives the organization's components back.
        AppComponents.Digests(AppExportNormalizer.Built(AppSolutionBuilder.Folder(description.Definition)))
            .Should().Equal(AppComponents.Digests(AppExportNormalizer.Built(built)));
    }

    private static OrgTable OrgTableOf(string name, string ownership, params OrgColumn[] columns) =>
        new(name, name, char.ToUpperInvariant(name[0]) + name[1..], char.ToUpperInvariant(name[0]) + name[1..] + "s", null, ownership, name + "id", "name", name + "s", false,
            columns.ToDictionary(c => c.LogicalName, StringComparer.OrdinalIgnoreCase), [], []);

    [Fact]
    public void Describes_a_built_extension_of_existing_tables_back_to_an_equal_definition()
    {
        var original = AppYaml.Read(Fixture("account-extension.yaml"));
        var salesperson = new OrgRole(Guid.Parse("11111111-2222-3333-4444-555555555555"), "Salesperson");
        var tables = new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase)
        {
            ["account"] = OrgTableOf("account", "UserOwned", new OrgColumn("name", "Name", "String", []), new OrgColumn("telephone1", "Telephone1", "String", [])),
            ["ot_thing"] = OrgTableOf("ot_thing", "UserOwned"),
        };
        var built = AppSolutionBuilder.Folder(AppResolver.Resolve(original, new OrgSnapshot(tables, [salesperson], null)));
        // After the import the organization has the new column, and the solution.
        var after = new Dictionary<string, OrgTable>(tables, StringComparer.OrdinalIgnoreCase);
        after["account"] = OrgTableOf("account", "UserOwned", [.. tables["account"].Columns.Values, new OrgColumn("ac_segment", "ac_segment", "Picklist", [])]);
        var org = new OrgSnapshot(after, [salesperson], new OrgSolution("AccountVisits", false, built));

        var description = AppDescriber.Describe(built, org);

        description.Kept.Should().BeEmpty();
        description.Rewritten.Should().BeEmpty();
        description.Definition.ExistingTables.Should().Equal("account");
        description.Definition.Ui["account"].Main!.Id.Should().Be(AppIds.Of("ac", "form", "account|main"));
        description.Definition.App.Roles.Should().Equal("Visit Planner", "Salesperson");
        AppComponents.Digests(AppExportNormalizer.Built(AppSolutionBuilder.Folder(AppResolver.Resolve(description.Definition, org))))
            .Should().Equal(AppComponents.Digests(AppExportNormalizer.Built(built)));
    }

    [Fact]
    public void Form_with_an_event_handler_is_kept()
    {
        var built = Built();
        var path = PathOf(built, "Entities/ac_project/FormXml/main/");
        var export = Edit(built, path, xml => xml.Replace("<form>", """
            <form><events><event name="onload" application="false" active="false"><Handlers><Handler functionName="acme.onLoad" libraryName="ac_/main.js" handlerUniqueId="{0c3d5e0a-1111-4a2b-9c3d-000000000001}" enabled="true" parameters="" passExecutionContext="true" /></Handlers></event></events>
            """.Trim()));

        var description = Describe(export);

        description.Kept.Should().ContainSingle().Which.Component.Should().Be("form:ac_project|main");
        description.Kept[0].Reason.Should().Contain("build");
        description.Definition.Ui["ac_project"].Main.Should().BeNull();
        description.Definition.Ui["ac_project"].QuickCreate.Should().NotBeNull();
        description.Definition.Ui["ac_task"].Main.Should().NotBeNull();
        description.Definition.Schema.Tables.Should().HaveCount(2);
        description.Definition.App.Navigation.Should().NotBeEmpty();
    }

    [Fact]
    public void Hidden_field_form_is_kept()
    {
        var built = Built();
        var path = PathOf(built, "Entities/ac_task/FormXml/main/");
        var export = Edit(built, path, xml => new Regex("<cell ").Replace(xml, "<cell visible=\"false\" ", 1));

        var description = Describe(export);

        description.Kept.Select(k => k.Component).Should().Equal("form:ac_task|main");
        description.Definition.Ui["ac_task"].Main.Should().BeNull();
        description.Definition.Ui["ac_project"].Main.Should().NotBeNull();
    }

    private const string ScoreColumn = """
        <attribute PhysicalName="ac_score"><Type>float</Type><Name>ac_score</Name><LogicalName>ac_score</LogicalName><RequiredLevel>none</RequiredLevel><DisplayMask>ValidForAdvancedFind|ValidForForm|ValidForGrid</DisplayMask><ValidForUpdateApi>1</ValidForUpdateApi><ValidForReadApi>1</ValidForReadApi><ValidForCreateApi>1</ValidForCreateApi><IsCustomField>1</IsCustomField><displaynames><displayname description="Score" languagecode="1033" /></displaynames><Descriptions /></attribute>
        """;

    [Fact]
    public void Column_of_an_unsupported_type_is_kept_and_its_forms_still_described_when_they_do_not_use_it()
    {
        var built = Built();
        var export = Edit(built, "Entities/ac_task/Entity.xml", xml => xml.Replace("</attributes>", ScoreColumn + "</attributes>"));
        // The task's main form shows the column: that form is kept with it; its quick create form and the project's forms are described.
        var main = PathOf(export, "Entities/ac_task/FormXml/main/");
        export = Edit(export, main, xml => xml.Replace("datafieldname=\"ac_duedate\"", "datafieldname=\"ac_score\""));

        var description = Describe(export);

        description.Kept.Select(k => k.Component).Should().BeEquivalentTo("column:ac_task.ac_score", "form:ac_task|main");
        description.Kept.Single(k => k.Component == "column:ac_task.ac_score").Reason.Should().Contain("float");
        description.Kept.Single(k => k.Component == "form:ac_task|main").Reason.Should().Contain("ac_score");
        description.Definition.Schema.Tables.Single(t => t.Name == "ac_task").Columns.Select(c => c.Name).Should().Equal("ac_projectid", "ac_duedate");
        description.Definition.Ui["ac_task"].Main.Should().BeNull();
        description.Definition.Ui["ac_task"].QuickCreate.Should().NotBeNull();
        description.Definition.Ui["ac_project"].Main.Should().NotBeNull();
        description.Definition.Ui["ac_project"].QuickCreate.Should().NotBeNull();
    }

    [Fact]
    public void Kept_quick_create_form_keeps_its_table_whose_quick_create_setting_the_definition_cannot_hold_otherwise()
    {
        var built = Built();
        var quick = PathOf(built, "Entities/ac_task/FormXml/quickCreate/");
        var export = Edit(built, quick, xml => new Regex("<cell ").Replace(xml, "<cell visible=\"false\" ", 1));

        var act = () => Describe(export);

        // The task table is kept with the form (its IsQuickCreateEnabled says it has one), so the app, which shows it, cannot be described.
        act.Should().Throw<AppDescribeException>().WithMessage("*navigation shows the table 'ac_task', which is kept*");
    }

    /// <summary>The organization after the import of the built tracker, with the task table as the organization has it (for an existing-table description).</summary>
    private static OrgSnapshot OrgWithTask(SourceFiles export, string? nameLabel = null)
    {
        var openTasks = AppIds.Of("ac", "view", "ac_task|Open Tasks");
        var task = new OrgTable("ac_task", "ac_task", "Task", "Tasks", null, "UserOwned", "ac_taskid", "ac_name", "ac_tasks", false,
            new OrgColumn[]
            {
                new("ac_name", "ac_name", "String", [], nameLabel), new("ac_projectid", "ac_projectid", "Lookup", ["ac_project"]), new("ac_duedate", "ac_duedate", "DateTime", []),
                new("ownerid", "OwnerId", "Owner", ["systemuser", "team"]), new("statecode", "statecode", "State", []), new("statuscode", "statuscode", "Status", []),
            }.ToDictionary(c => c.LogicalName, StringComparer.OrdinalIgnoreCase), [], [new OrgView("Open Tasks", openTasks)]);
        var project = new OrgTable("ac_project", "ac_project", "Project", "Projects", null, "UserOwned", "ac_projectid", "ac_name", "ac_projects", false,
            new Dictionary<string, OrgColumn>(StringComparer.OrdinalIgnoreCase),
            [new OrgRelationship("ac_task_ac_projectid_ac_project", "ac_project", "ac_task", "ac_projectid")], []);
        var tables = new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase) { ["ac_task"] = task, ["ac_project"] = project };
        return new OrgSnapshot(tables, [], new OrgSolution("ProjectTracker", false, export));
    }

    /// <summary>
    /// The tracker built with the task's primary name labelled as its logical name: the forms of an existing table label the organization's
    /// columns with their logical names (the snapshot has no labels), so only then do the task's forms come back as an existing table's.
    /// </summary>
    private static SourceFiles BuiltWithPlainTaskName()
    {
        var yaml = Fixture("project-tracker.yaml");
        yaml.Should().Contain("primaryName: { name: ac_name, label: Name }\n    columns:\n      - { name: ac_projectid");
        return AppSolutionBuilder.Folder(AppYaml.Read(yaml.Replace("primaryName: { name: ac_name, label: Name }\n    columns:\n      - { name: ac_projectid",
            "primaryName: { name: ac_name, label: ac_name }\n    columns:\n      - { name: ac_projectid", StringComparison.Ordinal)));
    }

    [Fact]
    public void Table_of_the_solution_that_does_not_round_trip_is_described_as_existing_and_keeps_its_behavior()
    {
        // A table made with the web admin: its export has settings the build does not write (X.15c probe), so it never comes back whole.
        var built = BuiltWithPlainTaskName();
        var export = Edit(built, "Entities/ac_task/Entity.xml", xml => xml.Replace("<OwnershipTypeMask>", "<IsMapiGridEnabled>1</IsMapiGridEnabled><OwnershipTypeMask>"));
        var org = OrgWithTask(export);

        var description = AppDescriber.Describe(export, org);

        var d = description.Definition;
        d.ExistingTables.Should().Equal("ac_task");
        d.Schema.Tables.Single(t => t.Name == "ac_task").Columns.Select(c => c.Name).Should().Equal("ac_projectid", "ac_duedate");
        d.Ui["ac_task"].Main!.Id.Should().Be(AppIds.Of("ac", "form", "ac_task|main"));
        d.Ui["ac_task"].QuickCreate!.Id.Should().Be(AppIds.Of("ac", "form", "ac_task|quick"));
        d.Ui["ac_task"].GeneratedViewIds.Should().BeNull();
        d.Ui["ac_task"].Views.Select(v => v.Name).Should().Equal("My Tasks");
        d.App.Navigation.SelectMany(a => a.Groups).SelectMany(g => g.Tables).Should().Contain("ac_task");
        var kept = description.Kept.ToDictionary(k => k.Component, k => k.Reason);
        kept["table:ac_task"].Should().StartWith("described as `existing: true` (").And.Contain("keeps the table's root component behavior");
        kept["column:ac_task.ac_name"].Should().Contain("described as `existing: true`");
        kept.Keys.Should().Contain(["generated-view:ac_task|quickfind", "generated-view:ac_task|lookup", "generated-view:ac_task|associated"]);
        kept["generated-view:ac_task|quickfind"].Should().Contain("the build does not write it");
        // The default view: the build of an existing table makes no view the default, so it does not come back and stays the organization's.
        kept.Keys.Should().Contain("view:ac_task|open tasks");
        kept.Keys.Where(k => k.StartsWith("form:", StringComparison.Ordinal) || k.StartsWith("role:", StringComparison.Ordinal) || k.StartsWith("app:", StringComparison.Ordinal)).Should().BeEmpty();

        // The build keeps the table's behavior 0 in the solution and gives every described component back.
        var rebuilt = AppSolutionBuilder.Folder(AppResolver.Resolve(d, org));
        XDocument.Parse(Text(rebuilt, "Other/Solution.xml")).Descendants("RootComponent")
            .Single(r => (string?)r.Attribute("schemaName") == "ac_task").Attribute("behavior")!.Value.Should().Be("0");
        var theirs = AppComponents.Digests(AppExportNormalizer.Export(export, rebuilt, AppResolver.Resolve(d, org)));
        foreach (var (key, digest) in AppComponents.Digests(AppExportNormalizer.Built(rebuilt)))
            theirs.Should().Contain(key, digest);
    }

    [Fact]
    public void Table_whose_settings_and_primary_name_both_differ_is_described_as_existing_with_its_forms()
    {
        // The web admin case: the table settings and its columns differ. The primary name's column: key sorts before the table: key and
        // converts the table; the table: key of the same pass must not then drop the converted table (the app would fail to be described).
        var built = Built();
        var export = Edit(built, "Entities/ac_task/Entity.xml", xml => new Regex("<LogicalName>ac_name</LogicalName>")
            .Replace(xml.Replace("<OwnershipTypeMask>", "<IsMapiGridEnabled>1</IsMapiGridEnabled><OwnershipTypeMask>", StringComparison.Ordinal),
                "<LogicalName>ac_name</LogicalName><ImeMode>auto</ImeMode>", 1));
        export.Should().NotEqual(built);
        // The organization's display name of the primary name ("Name") labels the form cells as the definition's label did.
        var org = OrgWithTask(export, nameLabel: "Name");

        var description = AppDescriber.Describe(export, org);

        var d = description.Definition;
        d.ExistingTables.Should().Equal("ac_task");
        d.Schema.Tables.Single(t => t.Name == "ac_task").Columns.Select(c => c.Name).Should().Equal("ac_projectid", "ac_duedate");
        d.App.Navigation.SelectMany(a => a.Groups).SelectMany(g => g.Tables).Should().Contain("ac_task");
        d.Ui["ac_task"].Main!.Id.Should().Be(AppIds.Of("ac", "form", "ac_task|main"));
        d.Ui["ac_task"].QuickCreate!.Id.Should().Be(AppIds.Of("ac", "form", "ac_task|quick"));
        var kept = description.Kept.ToDictionary(k => k.Component, k => k.Reason);
        kept["table:ac_task"].Should().StartWith("described as `existing: true` (");
        kept["column:ac_task.ac_name"].Should().Contain("described as `existing: true`");
        kept.Keys.Where(k => k.StartsWith("form:", StringComparison.Ordinal) || k.StartsWith("role:", StringComparison.Ordinal)).Should().BeEmpty();
    }

    [Fact]
    public void Form_of_an_existing_table_is_kept_when_the_organization_labels_its_column_otherwise()
    {
        // The organization's display name of the primary name is not the label the export's form shows: the form does not come back.
        var built = Built();
        var export = Edit(built, "Entities/ac_task/Entity.xml", xml => xml.Replace("<OwnershipTypeMask>", "<IsMapiGridEnabled>1</IsMapiGridEnabled><OwnershipTypeMask>", StringComparison.Ordinal));

        var description = AppDescriber.Describe(export, OrgWithTask(export, nameLabel: "Task name"));

        description.Definition.ExistingTables.Should().Equal("ac_task");
        description.Definition.Ui["ac_task"].Main.Should().BeNull();
        description.Kept.Select(k => k.Component).Should().Contain("form:ac_task|main");
    }

    [Fact]
    public void A_kept_quick_create_form_no_longer_keeps_its_table_when_the_organization_has_it()
    {
        var built = BuiltWithPlainTaskName();
        var quick = PathOf(built, "Entities/ac_task/FormXml/quickCreate/");
        var export = Edit(built, quick, xml => new Regex("<cell ").Replace(xml, "<cell visible=\"false\" ", 1));

        var description = AppDescriber.Describe(export, OrgWithTask(export));

        description.Definition.ExistingTables.Should().Equal("ac_task");
        description.Definition.Ui["ac_task"].QuickCreate.Should().BeNull();
        description.Definition.Ui["ac_task"].Main.Should().NotBeNull();
        description.Kept.Select(k => k.Component).Should().Contain(["form:ac_task|quickcreate", "table:ac_task"]);
    }

    [Fact]
    public void Second_main_form_is_kept()
    {
        var built = Built();
        var path = PathOf(built, "Entities/ac_project/FormXml/main/");
        const string Second = "ffffffff-0000-4000-8000-000000000001";
        var export = Add(built, $"Entities/ac_project/FormXml/main/{{{Second}}}.xml",
            Regex.Replace(Text(built, path), "<formid>[^<]*</formid>", $"<formid>{{{Second}}}</formid>"));

        var description = Describe(export);

        description.Kept.Should().ContainSingle().Which.Should().Be(new AppKept($"form:ac_project|main#{Second}", "a second main form: the definition holds one main form per table"));
        description.Definition.Ui["ac_project"].Main!.Id.Should().Be(AppIds.Of("ac", "form", "ac_project|main"));
    }

    [Fact]
    public void Generated_view_with_other_columns_is_listed_as_rewritten()
    {
        var built = Built();
        var quickFindId = AppIds.Of("ac", "view-generated", "ac_task|quickfind");
        var path = $"Entities/ac_task/SavedQueries/{{{quickFindId:D}}}.xml";
        var export = Edit(built, path, xml => xml.Replace("<cell name=\"ac_name\" width=\"300\" />", "<cell name=\"ac_name\" width=\"300\" /><cell name=\"ac_duedate\" width=\"100\" />"));

        var description = Describe(export);

        description.Rewritten.Should().Equal("generated-view:ac_task|quickfind");
        description.Kept.Should().BeEmpty();
        description.Definition.Ui["ac_task"].GeneratedViewIds!.QuickFind.Should().Be(quickFindId);
    }

    [Fact]
    public void Managed_solution_is_refused()
    {
        var built = Built();
        var act = () => AppDescriber.Describe(built, Org(built, managed: true));
        act.Should().Throw<AppDescribeException>().WithMessage("'ProjectTracker' is managed: describe the unmanaged solution that layers on it");

        var flagged = Edit(built, "Other/Solution.xml", xml => xml.Replace("<Managed>0</Managed>", "<Managed>1</Managed>"));
        var fromFile = () => AppDescriber.Describe(flagged, Org(flagged));
        fromFile.Should().Throw<AppDescribeException>().WithMessage("'ProjectTracker' is managed*");
    }

    [Fact]
    public void Role_with_a_privilege_the_definition_cannot_hold_is_kept_and_the_app_refers_to_it_by_name()
    {
        var built = Built();
        var path = built.Keys.Single(p => p == "Roles/Project Member.xml");
        var export = Edit(built, path, xml => xml.Replace("<RolePrivileges>", "<RolePrivileges><RolePrivilege name=\"prvExportToExcel\" level=\"Global\" />"));
        var member = AppIds.Of("ac", "role", "Project Member");
        var org = new OrgSnapshot(new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase), [new OrgRole(member, "Project Member")],
            new OrgSolution("ProjectTracker", false, export));

        var description = AppDescriber.Describe(export, org);

        description.Kept.Select(k => k.Component).Should().Equal("role:project member");
        description.Kept[0].Reason.Should().Contain("prvExportToExcel");
        description.Definition.Roles.Select(r => r.Name).Should().Equal("Project Manager");
        description.Definition.App.Roles.Should().Equal("Project Manager", "Project Member");
    }

    [Fact]
    public void Files_that_are_not_components_are_listed_as_kept()
    {
        var export = Add(Built(), "WebResources/ac_/main.js", "function onLoad() {}");

        var description = Describe(export);

        description.Kept.Should().ContainSingle().Which.Should().Be(new AppKept("WebResources/ac_/main.js", "not a component an app definition holds"));
    }
}
