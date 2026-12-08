using System.Text;
using FluentAssertions;
using Xrmd.Schema.Apps;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Schema.Tests.Apps;

public class AppComponentsTests
{
    private static SourceFiles Plain() => AppSolutionBuilder.Folder(
        AppYaml.Read(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "app-definitions", "project-tracker.yaml")).ReplaceLineEndings("\n")));

    private static SourceFiles Tracker() => AppExportNormalizer.Built(Plain());

    private static SourceFiles With(SourceFiles files, string path, string xml)
    {
        var result = new SourceFiles();
        foreach (var (p, bytes) in files) result.Add(p, bytes);
        result.Add(path, Encoding.UTF8.GetBytes(xml));
        return result;
    }

    private static string Text(SourceFiles files, string path) => Encoding.UTF8.GetString(files[path]).TrimStart('\uFEFF');

    private static SourceFiles Edit(SourceFiles files, Func<string, bool> pick, Func<string, string> change)
    {
        var result = new SourceFiles();
        foreach (var (path, bytes) in files) result.Add(path, pick(path) ? Encoding.UTF8.GetBytes(change(Encoding.UTF8.GetString(bytes))) : bytes);
        return result;
    }

    [Fact]
    public void Built_project_tracker_has_the_expected_component_keys()
    {
        var keys = AppComponents.Digests(Tracker()).Keys.ToList();
        keys.Should().BeInAscendingOrder(StringComparer.Ordinal);
        keys.Where(k => k.StartsWith("choice:") || k.StartsWith("role:") || k.StartsWith("app:") || k.StartsWith("sitemap:") || k.StartsWith("form:") || k.StartsWith("table:"))
            .Should().Equal("app:ac_projecttracker", "choice:ac_projectstatus", "form:ac_project|main", "form:ac_project|quickcreate", "form:ac_task|main", "form:ac_task|quickcreate",
                "role:project manager", "role:project member", "sitemap:ac_projecttracker", "table:ac_project", "table:ac_task");
        keys.Where(k => k.StartsWith("view:ac_project|") || k.StartsWith("generated-view:ac_project|")).Should().Equal("generated-view:ac_project|associated",
            "generated-view:ac_project|lookup", "generated-view:ac_project|quickfind", "view:ac_project|active projects", "view:ac_project|all projects");
        keys.Where(k => k.StartsWith("column:ac_project.")).Should().Contain(["column:ac_project.ac_name", "column:ac_project.ac_status", "column:ac_project.ac_projectid"]);
        AppComponents.Elements(Tracker()).Keys.Should().Equal(keys);
        AppComponents.Digests(Tracker()).Values.Should().OnlyContain(d => d.StartsWith("sha256:") && d.Length == 71);
    }

    [Fact]
    public void An_empty_element_written_with_an_end_tag_does_not_change_the_digest()
    {
        // The export writes <AutoNumberFormat></AutoNumberFormat> where the build writes <AutoNumberFormat />: the same XML.
        var before = AppComponents.Digests(Tracker());
        var after = AppComponents.Digests(Edit(Tracker(), p => p.EndsWith("Entity.xml", StringComparison.Ordinal) || p.StartsWith("Roles/", StringComparison.Ordinal),
            xml => System.Text.RegularExpressions.Regex.Replace(xml, "<([A-Za-z]+)( [^<>]*)? />", "<$1$2></$1>")));
        after.Should().Equal(before);
    }

    [Fact]
    public void The_forms_and_views_placeholders_of_a_table_do_not_change_its_digest()
    {
        // An export writes <FormXml /> in Entity.xml when the solution holds a form of the table, <SavedQueries /> when it holds a view.
        var before = AppComponents.Digests(Tracker());
        var after = AppComponents.Digests(Edit(Tracker(), p => p.EndsWith("Entity.xml", StringComparison.Ordinal),
            xml => xml.Replace("<SavedQueries />", "").Replace("<FormXml />", "").Replace("</EntityInfo>", "</EntityInfo><FormXml></FormXml>")));
        after.Should().Equal(before);
    }

    private static string Views(string xml, Action<System.Xml.Linq.XElement> change)
    {
        var doc = System.Xml.Linq.XDocument.Parse(xml.TrimStart('\uFEFF'));
        change(doc.Descendants("savedquery").Single());
        return doc.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
    }

    [Fact]
    public void The_order_of_the_elements_of_a_view_does_not_change_its_digest()
    {
        // A view made through the Web API is exported with isdefault after LocalizedNames: the same view.
        var before = AppComponents.Digests(Tracker());
        var after = AppComponents.Digests(Edit(Tracker(), p => p.Contains("/SavedQueries/"), xml => Views(xml, view =>
        {
            var reversed = view.Elements().Reverse().ToList();
            view.ReplaceNodes(reversed);
        })));
        after.Should().Equal(before);
    }

    [Fact]
    public void A_view_without_isquickfindquery_digests_as_one_with_0()
    {
        // The Web API has no isquickfindquery: the export of a view made through it has none, which means 0.
        var before = AppComponents.Digests(Tracker());
        var views = before.Keys.Where(k => k.StartsWith("view:", StringComparison.Ordinal)).ToList();
        views.Should().NotBeEmpty();
        var after = AppComponents.Digests(Edit(Tracker(), p => p.Contains("/SavedQueries/"), xml => Views(xml, view =>
        {
            if ((string?)view.Element("isquickfindquery") == "0") view.Element("isquickfindquery")!.Remove();
        })));
        after.Should().Equal(before);

        // A 1 is not a missing value, and the order inside a view's own elements still counts.
        var one = AppComponents.Digests(Edit(Tracker(), p => p.Contains("/SavedQueries/"), xml => Views(xml, view =>
        {
            if ((string?)view.Element("isquickfindquery") == "0") view.Element("isquickfindquery")!.Value = "1";
        })));
        views.Should().OnlyContain(k => one[k] != before[k]);
        var inner = AppComponents.Digests(Edit(Tracker(), p => p.Contains("/SavedQueries/"), xml => Views(xml, view =>
        {
            var cells = view.Descendants("cell").ToList();
            if (cells.Count < 2) return;
            var parent = cells[0].Parent!;
            parent.ReplaceNodes(parent.Elements().Reverse().ToList());
        })));
        inner.Where(p => p.Key.StartsWith("view:", StringComparison.Ordinal)).Should().Contain(p => p.Value != before[p.Key]);
    }

    [Fact]
    public void Layout_ids_do_not_change_the_digest()
    {
        var before = AppComponents.Digests(Tracker());
        var after = AppComponents.Digests(Edit(Tracker(), p => p.Contains("/FormXml/"),
            xml => System.Text.RegularExpressions.Regex.Replace(xml, "(<(?:tab|section|cell) id=\"\\{)[0-9a-f]{8}", "${1}deadbeef")));
        after.Should().Equal(before);
        foreach (var element in new[] { "tab", "section", "cell" })
        {
            var one = AppComponents.Digests(Edit(Tracker(), p => p.Contains("/FormXml/"),
                xml => System.Text.RegularExpressions.Regex.Replace(xml, $"(<{element} id=\"\\{{)[0-9a-f]{{8}}", "${1}deadbeef")));
            one.Should().Equal(before, $"the id of a {element} is a layout id");
        }
    }

    [Fact]
    public void Privilege_order_does_not_change_the_digest()
    {
        var plain = Plain();
        var reversed = Edit(plain, p => p.StartsWith("Roles/"), xml =>
        {
            var doc = System.Xml.Linq.XDocument.Parse(xml.TrimStart('\uFEFF'));
            var privileges = doc.Descendants("RolePrivileges").Single();
            var items = privileges.Elements().Reverse().ToList();
            privileges.RemoveNodes();
            privileges.Add(items);
            return doc.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
        });
        AppComponents.Digests(AppExportNormalizer.Built(reversed)).Should().Equal(AppComponents.Digests(AppExportNormalizer.Built(plain)));
    }

    [Fact]
    public void A_label_change_changes_only_that_component()
    {
        var before = AppComponents.Digests(Tracker());
        var after = AppComponents.Digests(Edit(Tracker(), p => p.StartsWith("Entities/ac_project/SavedQueries/"), xml => xml.Replace("description=\"All Projects\"", "description=\"Every Project\"")));
        var changed = after.Keys.Union(before.Keys).Where(k => !before.TryGetValue(k, out var b) || !after.TryGetValue(k, out var a) || a != b).ToList();
        changed.Should().BeEquivalentTo("view:ac_project|all projects", "view:ac_project|every project");
    }

    [Fact]
    public void Column_change_does_not_change_the_table_digest()
    {
        var before = AppComponents.Digests(Tracker());
        var after = AppComponents.Digests(Edit(Tracker(), p => p == "Entities/ac_project/Entity.xml",
            xml => xml.Replace("<LogicalName>ac_name</LogicalName>", "<LogicalName>ac_name</LogicalName><Changed>1</Changed>")));
        after["table:ac_project"].Should().Be(before["table:ac_project"]);
        after["column:ac_project.ac_name"].Should().NotBe(before["column:ac_project.ac_name"]);
    }

    [Fact]
    public void Generated_views_are_recognised_by_querytype()
    {
        var keys = AppComponents.Digests(Tracker()).Keys;
        keys.Where(k => k.StartsWith("generated-view:ac_project|")).Should().Equal("generated-view:ac_project|associated", "generated-view:ac_project|lookup", "generated-view:ac_project|quickfind");
        keys.Where(k => k.StartsWith("view:ac_project|")).Should().Equal("view:ac_project|active projects", "view:ac_project|all projects");
    }

    [Fact]
    public void Other_files_are_not_components()
    {
        var files = With(Edit(Tracker(), p => p.EndsWith("/RibbonDiff.xml"), _ => "<RibbonDiffXml><Changed/></RibbonDiffXml>"), "Other/Extra.xml", "<ImportExportXml/>");
        AppComponents.Digests(files).Should().Equal(AppComponents.Digests(Tracker()));
    }

    [Fact]
    public void Second_main_form_gets_an_id_suffixed_key()
    {
        var tracker = Tracker();
        var path = tracker.Keys.Single(p => p.StartsWith("Entities/ac_project/FormXml/main/"));
        var original = Text(tracker, path);
        var id = System.Text.RegularExpressions.Regex.Match(original, "<formid>\\{([0-9a-fA-F-]{36})\\}</formid>").Groups[1].Value.ToLowerInvariant();
        var other = "ffffffff-0000-0000-0000-000000000001";
        var copy = original.Replace(id, other, StringComparison.OrdinalIgnoreCase);
        var files = With(tracker, "Entities/ac_project/FormXml/main/other.xml", copy);
        var keys = AppComponents.Digests(files).Keys.Where(k => k.StartsWith("form:ac_project|main")).ToList();
        keys.Should().HaveCount(2).And.Contain("form:ac_project|main");
        var lower = string.CompareOrdinal(id, other) < 0;
        keys.Should().Contain("form:ac_project|main#" + (lower ? other : id));
        AppComponents.Elements(files).Keys.Should().Equal(AppComponents.Digests(files).Keys);
    }

    [Fact]
    public void Views_differing_only_by_case_both_have_keys()
    {
        var tracker = Tracker();
        var path = tracker.Keys.Single(p => p.StartsWith("Entities/ac_project/SavedQueries/") && Text(tracker, p).Contains("description=\"All Projects\""));
        var original = Text(tracker, path);
        var id = System.Text.RegularExpressions.Regex.Match(original, "<savedqueryid>\\{([0-9a-fA-F-]{36})\\}</savedqueryid>").Groups[1].Value.ToLowerInvariant();
        var other = "ffffffff-0000-0000-0000-000000000002";
        var copy = original.Replace(id, other, StringComparison.OrdinalIgnoreCase).Replace("description=\"All Projects\"", "description=\"ALL PROJECTS\"");
        var keys = AppComponents.Digests(With(tracker, "Entities/ac_project/SavedQueries/other.xml", copy)).Keys.Where(k => k.StartsWith("view:ac_project|all projects")).ToList();
        keys.Should().HaveCount(2).And.Contain("view:ac_project|all projects");
        keys.Should().Contain("view:ac_project|all projects#" + (string.CompareOrdinal(id, other) < 0 ? other : id));
    }

    [Fact]
    public void User_view_named_quickfind_does_not_clash_with_the_generated_one()
    {
        var tracker = Tracker();
        var path = tracker.Keys.Single(p => p.StartsWith("Entities/ac_project/SavedQueries/") && Text(tracker, p).Contains("description=\"All Projects\""));
        var copy = Text(tracker, path).Replace("description=\"All Projects\"", "description=\"QuickFind\"")
            .Replace(System.Text.RegularExpressions.Regex.Match(Text(tracker, path), "<savedqueryid>\\{([0-9a-fA-F-]{36})\\}").Groups[1].Value, "ffffffff-0000-0000-0000-000000000003", StringComparison.OrdinalIgnoreCase);
        var keys = AppComponents.Digests(With(tracker, "Entities/ac_project/SavedQueries/qf.xml", copy)).Keys;
        keys.Should().Contain(["view:ac_project|quickfind", "generated-view:ac_project|quickfind"]);
        keys.Should().NotContain(k => k.Contains('#'));
    }
}
