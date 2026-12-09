using System.Xml.Linq;
using FluentAssertions;
using Xrmd.Schema.Apps;

namespace Xrmd.Schema.Tests.Apps;

public class AppFormXmlTests
{
    private static SchemaTable Project() => new()
    {
        Name = "ac_project",
        Label = "Project",
        PluralLabel = "Projects",
        PrimaryName = new SchemaPrimaryName { Name = "ac_name", Label = "Name" },
        Columns =
        [
            new SchemaColumn { Name = "ac_budget", Type = SchemaColumnTypes.Money, Label = "Budget" },
            new SchemaColumn { Name = "ac_status", Type = SchemaColumnTypes.Choice, Label = "Status", Options = [new SchemaOption { Value = 12000000, Label = "Open" }] },
            new SchemaColumn { Name = "ac_contactid", Type = SchemaColumnTypes.Lookup, Label = "Contact", Target = "contact" },
        ],
    };

    private static SchemaTable Task() => new()
    {
        Name = "ac_task",
        Label = "Task",
        PluralLabel = "Tasks",
        PrimaryName = new SchemaPrimaryName { Name = "ac_name", Label = "Title" },
        Columns = [new SchemaColumn { Name = "ac_projectid", Type = SchemaColumnTypes.Lookup, Label = "Project", Target = "ac_project" }],
    };

    private static AppView View(string name, string[] columns, AppViewFilter[]? filter = null, AppSort[]? sort = null) =>
        new(name, columns, filter ?? [], sort ?? []);

    private static AppDefinition Definition(AppTableUi projectUi, AppTableUi? taskUi = null) => new(
        new AppSolution("AcmeShapes", "Acme Shapes", "1.0.0.0", new AppPublisher("acme", "Acme", "ac", 12000)),
        new SchemaDocument { Publisher = "ac", Solution = "AcmeShapes", Tables = [Project(), Task()] },
        new Dictionary<string, AppTableUi>
        {
            ["ac_project"] = projectUi,
            ["ac_task"] = taskUi ?? new AppTableUi(null, null, [View("Open Tasks", ["ac_name"])]),
        },
        [],
        new AppModule("ac_AcmeShapes", "Acme Shapes", [], []));

    private static string Id(string kind, string key) => AppIds.Of("ac", kind, key).ToString("B");

    private static AppForm Form(params AppTab[] tabs) => new(tabs);

    private static AppTab Tab(string label, params AppSection[] sections) => new(label, sections);

    private static AppSection Section(string label, int columns, params string[] fields) => new(label, columns, fields, null);

    private static AppDefinition WithMain(AppForm main) => Definition(new AppTableUi(main, null, [View("Active Projects", ["ac_name"])]));

    private static XElement Forms(AppDefinition d) => AppFormXml.Forms(d, d.Schema.Tables.Single(t => t.Name == "ac_project"));

    private static XElement Views(AppDefinition d, string table = "ac_project") => AppFormXml.Views(d, d.Schema.Tables.Single(t => t.Name == table));

    private static XElement Query(XElement views, string name) =>
        views.Descendants("savedquery").Single(q => (string?)q.Element("LocalizedNames")!.Element("LocalizedName")!.Attribute("description") == name);

    [Fact]
    public void Main_form_has_tabs_sections_and_cells_in_order()
    {
        var d = WithMain(Form(
            Tab("General", Section("General", 1, "ac_name", "ac_status", "ac_contactid")),
            Tab("Money", Section("Amounts", 1, "ac_budget"))));

        var forms = Forms(d);
        forms.Name.LocalName.Should().Be("FormXml");
        var main = forms.Elements("forms").Single(f => (string?)f.Attribute("type") == "main");
        var form = main.Element("systemform")!;
        ((string?)form.Element("formid")).Should().Be(Id("form", "ac_project|main"));
        ((string?)form.Element("LocalizedNames")!.Element("LocalizedName")!.Attribute("description")).Should().Be("Project");

        var tabs = form.Element("form")!.Element("tabs")!.Elements("tab").ToList();
        tabs.Select(t => (string?)t.Attribute("id")).Should().Equal(Id("form", "ac_project|main|tab1"), Id("form", "ac_project|main|tab2"));
        tabs[0].Element("labels")!.Element("label")!.Attribute("description")!.Value.Should().Be("General");
        var section = tabs[0].Descendants("section").Single();
        ((string?)section.Attribute("id")).Should().Be(Id("form", "ac_project|main|tab1|section1"));
        var cells = section.Descendants("cell").ToList();
        cells.Select(c => (string?)c.Attribute("id")).Should().Equal(
            Id("form", "ac_project|main|tab1|section1|ac_name"),
            Id("form", "ac_project|main|tab1|section1|ac_status"),
            Id("form", "ac_project|main|tab1|section1|ac_contactid"));
        cells.Select(c => c.Element("control")!.Attribute("datafieldname")!.Value).Should().Equal("ac_name", "ac_status", "ac_contactid");
        cells.Select(c => c.Element("control")!.Attribute("classid")!.Value).Should().Equal(
            "{4273EDBD-AC1D-40d3-9FB2-095C621B552D}", "{3EF39988-22BB-4f0b-BBBE-64B5A3748AEE}", "{270BD3DB-D9AF-4782-9025-509E298DEC0A}");
        cells.Select(c => c.Element("labels")!.Element("label")!.Attribute("description")!.Value).Should().Equal("Name", "Status", "Contact");
        tabs[1].Descendants("section").Single().Attribute("id")!.Value.Should().Be(Id("form", "ac_project|main|tab2|section1"));
    }

    [Fact]
    public void System_columns_on_a_form_carry_their_display_names()
    {
        var d = WithMain(Form(Tab("General", Section("General", 1, "ac_name", "ownerid", "statuscode", "createdon", "modifiedby"))));

        var cells = Forms(d).Descendants("cell").ToList();

        cells.Select(c => c.Element("labels")!.Element("label")!.Attribute("description")!.Value).Should().Equal(
            "Name", "Owner", "Status Reason", "Created On", "Modified By");
    }

    [Fact]
    public void Main_form_matches_the_pinned_shape_except_ids()
    {
        var d = WithMain(Form(Tab("General", Section("General", 1, "ac_name", "ac_status", "ac_contactid"))));
        var fixture = XDocument.Load(Path.Combine(FixtureDir(), "customizations.xml")).Descendants("FormXml").Single();
        var actual = Forms(d);
        foreach (var e in fixture.DescendantsAndSelf().Concat(actual.DescendantsAndSelf()))
            foreach (var a in e.Attributes().Where(a => a.Name == "id" && a.Value.StartsWith('{') && e.Name != "control").ToList()) a.Value = "{id}";
        foreach (var e in fixture.Descendants("formid").Concat(actual.Descendants("formid"))) e.Value = "{id}";
        XNode.DeepEquals(actual, fixture).Should().BeTrue(actual.ToString());
    }

    private static string FixtureDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "tests", "fixtures", "app-definitions"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "tests", "fixtures", "app-definitions", "shapes");
    }

    [Fact]
    public void Section_columns_set_the_layout()
    {
        var d = WithMain(Form(Tab("General", Section("General", 2, "ac_name", "ac_status", "ac_budget"))));
        var section = Forms(d).Descendants("section").Single();
        section.Attribute("columns")!.Value.Should().Be("11");
        var rows = section.Element("rows")!.Elements("row").ToList();
        rows.Select(r => r.Elements("cell").Count()).Should().Equal(2, 1);
        rows[0].Elements("cell").Select(c => c.Element("control")!.Attribute("datafieldname")!.Value).Should().Equal("ac_name", "ac_status");

        var one = Forms(WithMain(Form(Tab("G", Section("G", 1, "ac_name"))))).Descendants("section").Single();
        one.Attribute("columns").Should().BeNull();
    }

    [Fact]
    public void Subgrid_names_table_relationship_and_view_id()
    {
        var d = Definition(new AppTableUi(
            Form(Tab("Tasks", new AppSection("Tasks", 1, [], new AppSubgrid("ac_task", "ac_task_ac_projectid_ac_project", "open tasks")))),
            null, [View("Active Projects", ["ac_name"])]));
        var cell = Forms(d).Descendants("cell").Single();
        ((string?)cell.Attribute("id")).Should().Be(Id("form", "ac_project|main|tab1|section1|subgrid"));
        var control = cell.Element("control")!;
        control.Attribute("classid")!.Value.Should().Be("{E7A81278-8635-4d9e-8D4D-59480B391C5B}");
        var parameters = control.Element("parameters")!;
        ((string?)parameters.Element("TargetEntityType")).Should().Be("ac_task");
        ((string?)parameters.Element("RelationshipName")).Should().Be("ac_task_ac_projectid_ac_project");
        var viewId = Id("view", "ac_task|Open Tasks");
        ((string?)parameters.Element("ViewId")).Should().Be(viewId);
        ((string?)parameters.Element("ViewIds")).Should().Be(viewId);
    }

    [Fact]
    public void Two_subgrids_of_one_table_have_distinct_control_ids()
    {
        var d = Definition(new AppTableUi(
            Form(Tab("Tasks",
                new AppSection("Tasks", 1, [], new AppSubgrid("ac_task", "ac_task_ac_projectid_ac_project", "open tasks")),
                new AppSection("Related", 1, [], new AppSubgrid("ac_task", "ac_task_ac_relatedid_ac_project", "open tasks")))),
            null, [View("Active Projects", ["ac_name"])]));
        var ids = Forms(d).Descendants("control").Select(c => (string?)c.Attribute("id")).ToList();
        ids.Should().Equal("subgrid_ac_task_ac_projectid_ac_project", "subgrid_ac_task_ac_relatedid_ac_project");
    }

    [Fact]
    public void Quick_create_form_has_one_section()
    {
        var d = Definition(new AppTableUi(null, new AppQuickCreate(["ac_name", "ac_contactid"]), [View("Active Projects", ["ac_name"])]));
        var forms = Forms(d);
        // "quick" would be a quick view (type 6) to the importer; a quick create form is "quickCreate" (type 7).
        forms.Elements("forms").Select(f => (string?)f.Attribute("type")).Should().Equal("quickCreate");
        var form = forms.Descendants("systemform").Single();
        ((string?)form.Element("formid")).Should().Be(Id("form", "ac_project|quick"));
        form.Descendants("tab").Should().HaveCount(1);
        var section = form.Descendants("section").Single();
        ((string?)section.Attribute("id")).Should().Be(Id("form", "ac_project|quick|tab1|section1"));
        section.Descendants("cell").Select(c => c.Element("control")!.Attribute("datafieldname")!.Value).Should().Equal("ac_name", "ac_contactid");
    }

    [Fact]
    public void Table_without_forms_has_an_empty_FormXml()
    {
        Forms(Definition(new AppTableUi(null, null, []))).Elements().Should().BeEmpty();
    }

    [Fact]
    public void First_view_is_the_default()
    {
        var d = Definition(new AppTableUi(null, null, [View("Active Projects", ["ac_name"]), View("All Projects", ["ac_name", "ac_status"])]));
        var views = Views(d);
        views.Name.LocalName.Should().Be("SavedQueries");
        var first = Query(views, "Active Projects");
        var second = Query(views, "All Projects");
        ((string?)first.Element("isdefault")).Should().Be("1");
        ((string?)second.Element("isdefault")).Should().Be("0");
        ((string?)first.Element("savedqueryid")).Should().Be(Id("view", "ac_project|Active Projects"));
        ((string?)first.Element("querytype")).Should().Be("0");
        ((string?)first.Element("isquickfindquery")).Should().Be("0");
        views.Elements("savedqueries").Elements("savedquery").Select(q => (string?)q.Element("querytype")).Should().Equal("0", "0", "4", "64", "2");
    }

    [Fact]
    public void Generated_quick_find_view_searches_the_primary_name()
    {
        var q = Query(Views(Definition(new AppTableUi(null, null, [View("Active Projects", ["ac_name"])])), "ac_project"), "Quick Find Active Projects");
        ((string?)q.Element("querytype")).Should().Be("4");
        ((string?)q.Element("isquickfindquery")).Should().Be("1");
        ((string?)q.Element("isdefault")).Should().Be("1");
        ((string?)q.Element("savedqueryid")).Should().Be(AppIds.Of("ac", "view-generated", "ac_project|quickfind").ToString("B"));
        var condition = q.Descendants("fetch").Single().Descendants("condition").Single();
        ((string?)condition.Attribute("attribute")).Should().Be("ac_name");
        ((string?)condition.Attribute("operator")).Should().Be("like");
        ((string?)condition.Attribute("value")).Should().Be("{0}");
        q.Descendants("filter").Select(f => (string?)f.Attribute("type")).Should().Equal("and", "or");
    }

    [Fact]
    public void Generated_lookup_and_associated_views()
    {
        var views = Views(Definition(new AppTableUi(null, null, [View("Active Projects", ["ac_name"])])));
        var lookup = Query(views, "Projects Lookup View");
        var associated = Query(views, "Projects Associated View");
        ((string?)lookup.Element("querytype")).Should().Be("64");
        ((string?)associated.Element("querytype")).Should().Be("2");
        ((string?)lookup.Element("savedqueryid")).Should().Be(AppIds.Of("ac", "view-generated", "ac_project|lookup").ToString("B"));
        ((string?)associated.Element("savedqueryid")).Should().Be(AppIds.Of("ac", "view-generated", "ac_project|associated").ToString("B"));
        foreach (var q in new[] { lookup, associated })
        {
            ((string?)q.Element("isdefault")).Should().Be("1");
            q.Descendants("grid").Single().Descendants("cell").Select(c => (string?)c.Attribute("name")).Should().Equal("ac_name");
            q.Descendants("fetch").Single().Descendants("attribute").Select(a => (string?)a.Attribute("name")).Should().Equal("ac_projectid", "ac_name");
        }
    }

    private static XElement FetchOf(AppViewFilter[] filter, AppSort[]? sort = null)
    {
        var d = Definition(new AppTableUi(null, null, [View("V", ["ac_name"], filter, sort)]));
        return Query(Views(d), "V").Descendants("fetch").Single().Element("entity")!;
    }

    [Fact]
    public void Filter_operators_write_fetchxml_conditions()
    {
        var entity = FetchOf([
            new AppViewFilter("ac_status", "eq", ["12000000"]),
            new AppViewFilter("ac_status", "ne", ["12000001"]),
            new AppViewFilter("ac_status", "in", ["12000000", "12000001"]),
            new AppViewFilter("ac_budget", "null", []),
            new AppViewFilter("ac_contactid", "not-null", []),
            new AppViewFilter("ownerid", "eq-userid", []),
            new AppViewFilter("statecode", "eq", ["0"]),
        ]);
        var filter = entity.Element("filter")!;
        ((string?)filter.Attribute("type")).Should().Be("and");
        var c = filter.Elements("condition").ToList();
        c.Should().HaveCount(7);
        c[0].ToString(SaveOptions.DisableFormatting).Should().Be("<condition attribute=\"ac_status\" operator=\"eq\" value=\"12000000\" />");
        c[1].ToString(SaveOptions.DisableFormatting).Should().Be("<condition attribute=\"ac_status\" operator=\"ne\" value=\"12000001\" />");
        c[2].ToString(SaveOptions.DisableFormatting).Should().Be("<condition attribute=\"ac_status\" operator=\"in\"><value>12000000</value><value>12000001</value></condition>");
        c[3].ToString(SaveOptions.DisableFormatting).Should().Be("<condition attribute=\"ac_budget\" operator=\"null\" />");
        c[4].ToString(SaveOptions.DisableFormatting).Should().Be("<condition attribute=\"ac_contactid\" operator=\"not-null\" />");
        c[5].ToString(SaveOptions.DisableFormatting).Should().Be("<condition attribute=\"ownerid\" operator=\"eq-userid\" />");
        c[6].ToString(SaveOptions.DisableFormatting).Should().Be("<condition attribute=\"statecode\" operator=\"eq\" value=\"0\" />");
    }

    [Fact]
    public void No_filter_writes_no_filter_element()
    {
        FetchOf([]).Element("filter").Should().BeNull();
    }

    [Fact]
    public void Sort_writes_order_elements()
    {
        var entity = FetchOf([], [new AppSort("ac_name", false), new AppSort("ac_budget", true)]);
        entity.Elements("order").Select(o => $"{o.Attribute("attribute")!.Value}:{o.Attribute("descending")!.Value}")
            .Should().Equal("ac_name:false", "ac_budget:true");
    }

    [Fact]
    public void Layout_cells_match_view_columns()
    {
        var d = Definition(new AppTableUi(null, null, [View("V", ["ac_name", "ac_status", "ac_budget"])]));
        var q = Query(Views(d), "V");
        var grid = q.Element("layoutxml")!.Element("grid")!;
        ((string?)grid.Attribute("jump")).Should().Be("ac_name");
        ((string?)grid.Element("row")!.Attribute("id")).Should().Be("ac_projectid");
        grid.Element("row")!.Elements("cell").Select(c => $"{c.Attribute("name")!.Value}:{c.Attribute("width")!.Value}")
            .Should().Equal("ac_name:300", "ac_status:100", "ac_budget:100");
        q.Descendants("fetch").Single().Descendants("attribute").Select(a => (string?)a.Attribute("name"))
            .Should().Equal("ac_projectid", "ac_name", "ac_status", "ac_budget");
    }

    [Fact]
    public void Views_match_the_pinned_shape_except_ids()
    {
        var d = Definition(new AppTableUi(null, null, [View("Active Projects", ["ac_name", "ac_status"], sort: [new AppSort("ac_name", false)])]));
        var fixture = XDocument.Load(Path.Combine(FixtureDir(), "customizations.xml")).Descendants("SavedQueries").Single();
        var actual = Views(d);
        actual.Descendants("savedquery").Where(q => (string?)q.Element("querytype") is "64" or "2").ToList().ForEach(q => q.Remove());
        foreach (var e in fixture.Descendants("savedqueryid").Concat(actual.Descendants("savedqueryid"))) e.Value = "{id}";
        XNode.DeepEquals(actual, fixture).Should().BeTrue(actual.ToString());
    }
}
