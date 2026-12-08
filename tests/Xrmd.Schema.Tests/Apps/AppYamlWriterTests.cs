using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Xrmd.Schema.Apps;

namespace Xrmd.Schema.Tests.Apps;

/// <summary>X.15c: the canonical app.yaml writer; <see cref="AppYaml.Read"/> of its output is an equal definition.</summary>
public class AppYamlWriterTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "app-definitions", name)).ReplaceLineEndings("\n");

    private static OrgColumn Col(string name, string type, params string[] targets) => new(name, name, type, targets);

    private static OrgTable Table(string name, IEnumerable<OrgColumn>? columns = null) =>
        new(name, char.ToUpperInvariant(name[0]) + name[1..], name, name + "s", null, "UserOwned", name + "id", "name", name + "s", false,
            (columns ?? []).ToDictionary(c => c.LogicalName, StringComparer.OrdinalIgnoreCase), [], []);

    /// <summary>The organization account-extension.yaml is built against.</summary>
    private static OrgSnapshot AccountExtensionOrg()
    {
        var tables = new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in new[] { Table("account", [Col("name", "String"), Col("telephone1", "String")]), Table("ot_thing") })
            tables[t.LogicalName] = t;
        return new OrgSnapshot(tables, [new OrgRole(Guid.Parse("11111111-2222-3333-4444-555555555555"), "Salesperson")], null);
    }

    private static byte[] Zip(AppDefinition d) =>
        d.References.Count == 0 ? AppSolutionBuilder.Zip(d) : AppSolutionBuilder.Zip(AppResolver.Resolve(d, AccountExtensionOrg()));

    /// <summary>The definition without its positions (line numbers); references only as a set of what they name.</summary>
    private static string Shape(AppDefinition d) => JsonSerializer.Serialize(new
    {
        d.Solution, d.Schema, d.Ui, d.Roles, d.App,
        Existing = d.ExistingTables.Order(StringComparer.Ordinal),
        References = d.References.Select(r => $"{r.Kind}|{r.Table}|{r.Name}").Order(StringComparer.Ordinal),
    });

    private static void AssertRoundTrip(AppDefinition original)
    {
        var text = AppYamlWriter.Write(original);
        var back = AppYaml.Read(text);
        Shape(back).Should().Be(Shape(original), text);
        AppYamlWriter.Write(back).Should().Be(text);
        Zip(back).Should().Equal(Zip(original));
    }

    /// <summary>project-tracker with every component given an id.</summary>
    private static AppDefinition WithEveryId()
    {
        var d = AppYaml.Read(Fixture("project-tracker.yaml"));
        var n = 0;
        Guid Next() => new($"{++n:x8}-0000-4000-8000-000000000000");
        var ui = d.Ui.ToDictionary(p => p.Key, p => p.Value with
        {
            Main = p.Value.Main! with { Id = Next() },
            QuickCreate = p.Value.QuickCreate! with { Id = Next() },
            Views = p.Value.Views.Select(v => v with { Id = Next() }).ToList(),
            GeneratedViewIds = new AppGeneratedViewIds(Next(), Next(), Next()),
        });
        return d with { Ui = ui, Roles = d.Roles.Select(r => r with { Id = Next() }).ToList() };
    }

    [Fact]
    public void Read_of_written_definition_equals_the_original_project_tracker() => AssertRoundTrip(AppYaml.Read(Fixture("project-tracker.yaml")));

    [Fact]
    public void Read_of_written_definition_equals_the_original_account_extension() => AssertRoundTrip(AppYaml.Read(Fixture("account-extension.yaml")));

    [Fact]
    public void Read_of_written_definition_equals_the_original_with_every_id()
    {
        var d = WithEveryId();
        AssertRoundTrip(d);
        var text = AppYamlWriter.Write(d);
        text.Should().Contain("id: 00000001-0000-4000-8000-000000000000");
        text.Should().Contain("ids: { quickFind: ");
    }

    [Fact]
    public void Written_fixture_builds_the_same_zip()
    {
        foreach (var name in new[] { "project-tracker.yaml", "account-extension.yaml" })
        {
            var d = AppYaml.Read(Fixture(name));
            Zip(AppYaml.Read(AppYamlWriter.Write(d))).Should().Equal(Zip(d), name);
        }
        var ids = WithEveryId();
        Zip(AppYaml.Read(AppYamlWriter.Write(ids))).Should().Equal(Zip(ids));
    }

    [Fact]
    public void Writing_is_deterministic()
    {
        var d = WithEveryId();
        AppYamlWriter.Write(d).Should().Be(AppYamlWriter.Write(d));
        AppYamlWriter.Write(AppYaml.Read(Fixture("account-extension.yaml"))).Should().Be(AppYamlWriter.Write(AppYaml.Read(Fixture("account-extension.yaml"))));
    }

    [Fact]
    public void Labels_with_colons_and_hashes_are_quoted()
    {
        var d = AppYaml.Read(Fixture("project-tracker.yaml"));
        var tab = d.Ui["ac_project"].Main!.Tabs[0] with { Label = "Plan: phase #1" };
        var ui = new Dictionary<string, AppTableUi>(d.Ui)
        {
            ["ac_project"] = d.Ui["ac_project"] with { Main = d.Ui["ac_project"].Main! with { Tabs = [tab, .. d.Ui["ac_project"].Main!.Tabs.Skip(1)] } },
        };
        var changed = d with { Ui = ui, App = d.App with { DisplayName = "Tracker: v2 # beta" } };

        var text = AppYamlWriter.Write(changed);

        text.Should().Contain("label: 'Plan: phase #1'").And.Contain("displayName: 'Tracker: v2 # beta'");
        AppYaml.Read(text).Ui["ac_project"].Main!.Tabs[0].Label.Should().Be("Plan: phase #1");
        AppYaml.Read(text).App.DisplayName.Should().Be("Tracker: v2 # beta");
    }

    [Fact]
    public void Output_follows_the_reference_style()
    {
        var text = AppYamlWriter.Write(AppYaml.Read(Fixture("project-tracker.yaml")));

        text.Should().StartWith("solution:\n  name: ProjectTracker\n  displayName: Project Tracker\n  version: 1.0.0.0\n  publisher: { uniqueName: acme, displayName: Acme, prefix: ac, optionValuePrefix: 12000 }\nchoices:\n");
        text.Should().Contain("      quickCreate: { fields: [ac_name, ac_startdate] }\n");
        text.Should().Contain("        filter: { statecode: active }\n");
        text.Should().Contain("        sort: [{ column: ac_startdate, descending: true }]\n");
        text.Should().Contain("        filter: { statecode: active, ac_duedate: { not-null: true } }\n");
        text.Should().Contain("      ac_project: { all: organization }\n");
        text.Should().Contain("      ac_task: { create: user, read: user, write: user, append: user, appendTo: organization }\n");
        text.Should().NotMatchRegex(@"(^|[ {])ids?:").And.NotContain("ids:").And.NotContain("descending: false");
    }

    /// <summary>The writer keeps the style of the reference files; only the key order inside a column (the schema writer's: label before choice and target) differs.</summary>
    [Theory]
    [InlineData("project-tracker.yaml")]
    [InlineData("account-extension.yaml")]
    public void Written_fixture_is_the_fixture_without_its_comments(string name)
    {
        static string Strip(string text) =>
            string.Join("\n", text.Split('\n').Where(l => !l.StartsWith('#') && !(l.TrimStart().StartsWith("- { name:", StringComparison.Ordinal) && l.Contains("type: "))));

        Strip(AppYamlWriter.Write(AppYaml.Read(Fixture(name)))).Should().Be(Strip(Fixture(name)));
    }

    /// <summary>Labels a person can type: whatever the writer quotes or leaves plain, the reader gives the same string back.</summary>
    [Theory]
    [InlineData("yes")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("123")]
    [InlineData("1e3")]
    [InlineData(" leading space")]
    [InlineData("trailing space ")]
    [InlineData("two\nlines")]
    [InlineData("tab\there")]
    [InlineData("line\u2028separator")]
    [InlineData("# not a comment")]
    [InlineData("key: value")]
    [InlineData("it's \"quoted\"")]
    [InlineData("back\\slash")]
    [InlineData("rocket \U0001F680")]
    public void Hostile_labels_round_trip_through_write_and_read(string label)
    {
        var d = AppYaml.Read(Fixture("project-tracker.yaml"));
        var tab = d.Ui["ac_project"].Main!.Tabs[0] with { Label = label };
        var main = d.Ui["ac_project"].Main! with { Tabs = [tab, .. d.Ui["ac_project"].Main!.Tabs.Skip(1)] };
        var ui = d.Ui.ToDictionary(p => p.Key, p => p.Key == "ac_project" ? p.Value with { Main = main } : p.Value);

        AssertRoundTrip(d with { Ui = ui, App = d.App with { DisplayName = label } });
    }
}
