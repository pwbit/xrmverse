using System.Text;
using FluentAssertions;
using Xrmd.Schema.Apps;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Schema.Tests.Apps;

/// <summary>
/// X.15c task 6: the three-way plan of <c>describe --sync</c> (organization O, build of app.yaml Y, app.lock L), one test per row of the
/// decision table, and the merge of the components pulled from the organization into the definition.
/// </summary>
public class AppSyncTests
{
    private const string AllProjects = "view:ac_project|all projects";

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "app-definitions", name)).ReplaceLineEndings("\n");

    private static AppDefinition Tracker() => AppYaml.Read(Fixture("project-tracker.yaml"));

    /// <summary>The tracker with one more table that nothing else refers to, its columns given as YAML flow mappings.</summary>
    private static AppDefinition WithNotes(params string[] columns) => AppYaml.Read(Fixture("project-tracker.yaml").Replace("tables:\n", $$"""
        tables:
          - name: ac_note
            label: Note
            pluralLabel: Notes
            ownership: user
            primaryName: { name: ac_name, label: Name }
            columns:
        {{string.Concat(columns.Select(c => $"      - {c}\n"))}}
        """, StringComparison.Ordinal));

    private const string NoteText = "{ name: ac_text, type: string, label: Text }";

    private static OrgSnapshot Org(SourceFiles export) =>
        new(new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase), [], new OrgSolution("ProjectTracker", false, export));

    /// <summary>What the organization holds after the import of <paramref name="d"/> (the built folder stands for its export).</summary>
    private static SourceFiles Imported(AppDefinition d) => AppSolutionBuilder.Folder(d);

    private static (IReadOnlyDictionary<string, string> O, IReadOnlyDictionary<string, string> Y) Sides(SourceFiles export, AppDefinition yaml) =>
        AppSync.Sides(export, AppResolver.Resolve(yaml, Org(export)));

    private static AppLock LockOf(AppDefinition imported) =>
        new("ProjectTracker", "org.example.com", Guid.Parse("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0"), Sides(Imported(imported), imported).Y);

    private static AppSyncPlan Plan(SourceFiles export, AppDefinition yaml, AppLock? lockFile)
    {
        var (o, y) = Sides(export, yaml);
        return AppSync.Plan(o, y, lockFile, AppDescriber.Describe(export, Org(export)));
    }

    private static AppDefinition WithView(AppDefinition d, string table, string name, Func<AppView, AppView?> change)
    {
        var ui = d.Ui.ToDictionary(p => p.Key, p => p.Key != table ? p.Value : p.Value with
        {
            Views = p.Value.Views.Select(v => v.Name == name ? change(v) : v).OfType<AppView>().ToList(),
        });
        return d with { Ui = ui };
    }

    /// <summary>"All Projects" as a person changes it in the web admin: one more column.</summary>
    private static AppDefinition AllProjectsWithBudgetFirst(AppDefinition d) =>
        WithView(d, "ac_project", "All Projects", v => v with { Columns = ["ac_budget", .. v.Columns.Where(c => c != "ac_budget")] });

    private static AppDefinition AllProjectsWithStartDate(AppDefinition d) =>
        WithView(d, "ac_project", "All Projects", v => v with { Columns = [.. v.Columns, "ac_startdate"] });

    private static List<(string, AppSyncAction)> Changes(AppSyncPlan plan) =>
        plan.Items.Where(i => i.Action != AppSyncAction.InStep).Select(i => (i.Component, i.Action)).ToList();

    private static SourceFiles Edit(SourceFiles files, string path, Func<string, string> change)
    {
        var result = new SourceFiles();
        foreach (var (p, bytes) in files) result.Add(p, p == path ? new UTF8Encoding(false).GetBytes(change(Encoding.UTF8.GetString(bytes).TrimStart('﻿'))) : bytes);
        return result;
    }

    [Fact]
    public void In_step_when_the_organization_and_the_build_are_equal()
    {
        var d = Tracker();

        var plan = Plan(Imported(d), d, LockOf(d));

        plan.Items.Should().NotBeEmpty().And.OnlyContain(i => i.Action == AppSyncAction.InStep);
        plan.Items.Should().Contain(i => i.Component == AllProjects);
    }

    [Fact]
    public void Changed_only_in_the_organization_is_pulled()
    {
        var d = Tracker();
        var export = Imported(AllProjectsWithBudgetFirst(d));

        var plan = Plan(export, d, LockOf(d));

        Changes(plan).Should().Equal((AllProjects, AppSyncAction.Pull));
        var merged = AppSync.Merge(d, AppDescriber.Describe(export, Org(export)), plan);
        merged.Ui["ac_project"].Views.Single(v => v.Name == "All Projects").Columns.Should().Equal("ac_budget", "ac_name", "ac_status");
        // The merged definition builds to what the organization has: every component is in step.
        var (o, y) = Sides(export, AppYaml.Read(AppYamlWriter.Write(merged)));
        y.Should().Equal(o);
    }

    [Fact]
    public void Deleted_only_in_the_organization_is_removed_from_the_definition()
    {
        var d = Tracker();
        var export = Imported(WithView(d, "ac_task", "My Tasks", _ => null));

        var plan = Plan(export, d, LockOf(d));

        Changes(plan).Should().Equal(("view:ac_task|my tasks", AppSyncAction.Pull));
        var merged = AppSync.Merge(d, AppDescriber.Describe(export, Org(export)), plan);
        merged.Ui["ac_task"].Views.Select(v => v.Name).Should().Equal("Open Tasks");
    }

    [Fact]
    public void Changed_only_in_app_yaml_is_pushed()
    {
        var d = Tracker();

        var plan = Plan(Imported(d), AllProjectsWithStartDate(d), LockOf(d));

        Changes(plan).Should().Equal((AllProjects, AppSyncAction.Push));
        plan.Items.Single(i => i.Component == AllProjects).Detail.Should().Contain("build --import");
    }

    [Fact]
    public void Changed_on_both_sides_is_a_conflict()
    {
        var d = Tracker();

        var plan = Plan(Imported(AllProjectsWithBudgetFirst(d)), AllProjectsWithStartDate(d), LockOf(d));

        Changes(plan).Should().Equal((AllProjects, AppSyncAction.Conflict));
        plan.Items.Single(i => i.Component == AllProjects).Detail.Should().Contain("organization").And.Contain("app.yaml");
    }

    [Fact]
    public void Without_a_lock_every_difference_is_a_conflict()
    {
        var d = Tracker();

        var plan = Plan(Imported(AllProjectsWithBudgetFirst(d)), d, null);

        Changes(plan).Should().Equal((AllProjects, AppSyncAction.Conflict));
        plan.Items.Single(i => i.Component == AllProjects).Detail.Should().Contain("app.lock");
        plan.Items.Where(i => i.Action == AppSyncAction.InStep).Should().NotBeEmpty();
    }

    [Fact]
    public void Merge_without_pulls_returns_an_equal_definition()
    {
        var d = Tracker();
        var export = Imported(d);
        var plan = Plan(export, AllProjectsWithStartDate(d), LockOf(d));

        var merged = AppSync.Merge(AllProjectsWithStartDate(d), AppDescriber.Describe(export, Org(export)), plan);

        AppYamlWriter.Write(merged).Should().Be(AppYamlWriter.Write(AllProjectsWithStartDate(d)), "a push is left in app.yaml");
    }

    [Fact]
    public void Pull_of_a_component_the_describer_keeps_is_a_conflict()
    {
        var d = Tracker();
        var built = Imported(d);
        var path = built.Keys.Single(p => p.StartsWith("Entities/ac_project/FormXml/main/", StringComparison.Ordinal));
        var export = Edit(built, path, xml => xml.Replace("<form>", """
            <form><events><event name="onload" application="false" active="false"><Handlers><Handler functionName="acme.onLoad" libraryName="ac_/main.js" handlerUniqueId="{0c3d5e0a-1111-4a2b-9c3d-000000000001}" enabled="true" parameters="" passExecutionContext="true" /></Handlers></event></events>
            """.Trim()));

        var plan = Plan(export, d, LockOf(d));

        Changes(plan).Should().Equal(("form:ac_project|main", AppSyncAction.Conflict));
        plan.Items.Single(i => i.Component == "form:ac_project|main").Detail.Should().StartWith("changed in the organization in a way the definition cannot hold");
        var merged = AppSync.Merge(d, AppDescriber.Describe(export, Org(export)), plan);
        AppYamlWriter.Write(merged).Should().Be(AppYamlWriter.Write(d), "a conflict leaves app.yaml as it is");
    }

    [Fact]
    public void Renamed_view_is_pulled_with_its_id()
    {
        var d = Tracker();
        var id = AppIds.Of("ac", "view", "ac_task|My Tasks");
        var export = Imported(WithView(d, "ac_task", "My Tasks", v => v with { Name = "My Open Tasks", Id = id }));

        var plan = Plan(export, d, LockOf(d));

        Changes(plan).Should().BeEquivalentTo([("view:ac_task|my open tasks", AppSyncAction.Pull), ("view:ac_task|my tasks", AppSyncAction.Pull)]);
        var merged = AppSync.Merge(d, AppDescriber.Describe(export, Org(export)), plan);
        merged.Ui["ac_task"].Views.Select(v => (v.Name, v.Id)).Should().Equal(("Open Tasks", null), ("My Open Tasks", id));
        // The next import updates the view in place: same id, no copy, and nothing else differs.
        var (o, y) = Sides(export, AppYaml.Read(AppYamlWriter.Write(merged)));
        y.Should().Equal(o);
    }

    [Fact]
    public void Merge_keeps_every_other_component_byte_identical_in_the_written_yaml()
    {
        var d = Tracker();
        var export = Imported(AllProjectsWithBudgetFirst(d));
        var described = AppDescriber.Describe(export, Org(export));
        var plan = Plan(export, d, LockOf(d));

        var merged = AppSync.Merge(d, described, plan);

        var pulled = described.Definition.Ui["ac_project"].Views.Single(v => v.Name == "All Projects");
        pulled.Id.Should().Be(AppIds.Of("ac", "view", "ac_project|All Projects"));
        var expected = WithView(d, "ac_project", "All Projects", _ => pulled);
        AppYamlWriter.Write(merged).Should().Be(AppYamlWriter.Write(expected));
        var before = AppYamlWriter.Write(d).Split('\n');
        var after = AppYamlWriter.Write(merged).Split('\n');
        after.Except(before).Should().OnlyContain(l => l.Contains("All Projects") || l.Contains("ac_budget") || l.Contains(pulled.Id!.Value.ToString("D")),
            "only the pulled view's lines change (its columns and its id)");
    }

    [Fact]
    public void Pulled_table_deletion_is_held_by_a_conflicting_column()
    {
        var d = WithNotes(NoteText);
        // The organization deleted the table; app.yaml changed one of its columns since the import.
        var yaml = WithNotes("{ name: ac_text, type: string, label: Note text }");
        var export = Imported(Tracker());

        var plan = Plan(export, yaml, LockOf(d));

        var column = plan.Items.Single(i => i.Component == "column:ac_note.ac_text");
        column.Action.Should().Be(AppSyncAction.Conflict);
        var table = plan.Items.Single(i => i.Component == "table:ac_note");
        table.Action.Should().Be(AppSyncAction.Conflict);
        table.Detail.Should().Be("depends on column:ac_note.ac_text, which is a conflict");
        // Every other part of the table depends on the table, which is now a conflict: nothing of it is pulled.
        plan.Items.Where(i => i.Component.Contains("ac_note", StringComparison.Ordinal)).Should().OnlyContain(i => i.Action == AppSyncAction.Conflict);
        plan.Items.Should().NotContain(i => i.Action == AppSyncAction.Pull);
        var merged = AppSync.Merge(yaml, AppDescriber.Describe(export, Org(export)), plan);
        AppYamlWriter.Write(merged).Should().Be(AppYamlWriter.Write(yaml), "the conflicting column stays in app.yaml with its table");
    }

    [Fact]
    public void Pulled_column_is_held_by_its_table_deleted_in_app_yaml()
    {
        var d = WithNotes(NoteText);
        // The organization added a column to the table; app.yaml deleted the table since the import.
        var export = Imported(WithNotes(NoteText, "{ name: ac_extra, type: int, label: Extra }"));
        var yaml = Tracker();

        var plan = Plan(export, yaml, LockOf(d));

        plan.Items.Single(i => i.Component == "table:ac_note").Action.Should().Be(AppSyncAction.Push);
        var column = plan.Items.Single(i => i.Component == "column:ac_note.ac_extra");
        column.Action.Should().Be(AppSyncAction.Conflict);
        column.Detail.Should().Be("depends on table:ac_note, which is a push");
        var merged = AppSync.Merge(yaml, AppDescriber.Describe(export, Org(export)), plan);
        merged.Schema.Tables.Select(t => t.Name).Should().NotContain("ac_note", "a pull never adds back a table deleted in app.yaml");
        AppYamlWriter.Write(merged).Should().Be(AppYamlWriter.Write(yaml));
    }

    [Fact]
    public void Pulled_app_rename_is_held_by_the_conflicting_old_app()
    {
        var d = Tracker();
        var export = Imported(d with { App = d.App with { Name = "ac_ProjectBoard" } });

        var plan = Plan(export, d, LockOf(d));

        plan.Items.Single(i => i.Component == "app:ac_projecttracker").Detail.Should().StartWith(AppSync.CannotHold);
        var renamed = plan.Items.Single(i => i.Component == "app:ac_projectboard");
        renamed.Action.Should().Be(AppSyncAction.Conflict);
        renamed.Detail.Should().StartWith("depends on ").And.EndWith("which is a conflict");
        plan.Items.Where(i => i.Component.StartsWith("app:", StringComparison.Ordinal) || i.Component.StartsWith("sitemap:", StringComparison.Ordinal))
            .Should().OnlyContain(i => i.Action == AppSyncAction.Conflict);
        var merged = AppSync.Merge(d, AppDescriber.Describe(export, Org(export)), plan);
        merged.App.Name.Should().Be("ac_ProjectTracker");
        AppYamlWriter.Write(merged).Should().Be(AppYamlWriter.Write(d));
    }
}
