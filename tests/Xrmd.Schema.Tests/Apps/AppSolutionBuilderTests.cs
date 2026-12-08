using System.IO.Compression;
using System.Xml.Linq;
using FluentAssertions;
using Xrmd.Schema.Apps;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Schema.Tests.Apps;

public class AppSolutionBuilderTests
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
        Columns = [],
    };

    private static AppDefinition Definition(IReadOnlyList<AppRole>? roles = null, IReadOnlyList<string>? appRoles = null, IReadOnlyList<AppArea>? navigation = null) => new(
        new AppSolution("AcmeShapes", "Acme Shapes", "1.0.0.0", new AppPublisher("acme", "Acme", "ac", 12000)),
        new SchemaDocument { Publisher = "ac", Solution = "AcmeShapes", Tables = [Project(), Task()] },
        new Dictionary<string, AppTableUi>
        {
            ["ac_project"] = new(null, null, [new AppView("Active Projects", ["ac_name"], [], [])]),
            ["ac_task"] = new(null, null, [new AppView("Open Tasks", ["ac_name"], [], [])]),
        },
        roles ??
        [
            new AppRole("Acme Project User", new Dictionary<string, AppPrivilege>
            {
                ["ac_project"] = new() { Create = "organization", Read = "organization", Write = "businessUnit", Delete = "user", Append = "parentChildBusinessUnit" },
                ["contact"] = new() { Read = "organization" },
            }),
        ],
        new AppModule("ac_AcmeShapes", "Acme Shapes", appRoles ?? ["Acme Project User"],
            navigation ?? [new AppArea("Projects", [new AppGroup("Work", ["ac_project", "ac_task"]), new AppGroup("More", ["ac_project"])])]));

    private static string Id(string kind, string key) => AppIds.Of("ac", kind, key).ToString("B");

    private static XElement Customizations(AppDefinition d) => Xml(AppSolutionBuilder.Zip(d), "customizations.xml").Root!;

    private static XDocument Xml(byte[] zip, string entry)
    {
        using var archive = new ZipArchive(new MemoryStream(zip));
        using var stream = archive.GetEntry(entry)!.Open();
        return XDocument.Load(stream);
    }

    private static Dictionary<string, string> Privileges(XElement c, string role) =>
        c.Element("Roles")!.Elements("Role").Single(r => (string)r.Attribute("name")! == role)
            .Element("RolePrivileges")!.Elements("RolePrivilege")
            .ToDictionary(p => (string)p.Attribute("name")!, p => (string)p.Attribute("level")!);

    [Fact]
    public void Role_privileges_and_depths()
    {
        var c = Customizations(Definition());
        var role = c.Element("Roles")!.Element("Role")!;
        ((string)role.Attribute("id")!).Should().Be(Id("role", "Acme Project User"));
        var p = Privileges(c, "Acme Project User");
        p["prvCreateac_project"].Should().Be("Global");
        p["prvReadac_project"].Should().Be("Global");
        p["prvWriteac_project"].Should().Be("Local");
        p["prvDeleteac_project"].Should().Be("Basic");
        p["prvAppendac_project"].Should().Be("Deep");
        p.Should().NotContainKey("prvShareac_project");
        p["prvReadContact"].Should().Be("Global");
    }

    [Fact]
    public void Role_gets_the_basic_privileges_of_a_model_driven_user_at_depths_the_catalog_allows()
    {
        var p = Privileges(Customizations(Definition()), "Acme Project User");
        p["prvReadSystemUser"].Should().Be("Global");
        p["prvReadAppModule"].Should().Be("Global");
    }

    [Fact]
    public void Basic_privileges_keep_a_deeper_depth_the_definition_grants()
    {
        var d = Definition([new AppRole("R", new Dictionary<string, AppPrivilege>
        {
            ["systemuser"] = new() { Read = "organization" },
            ["appmodule"] = new() { Read = "user" },
        })], []);
        var p = Privileges(Customizations(d), "R");
        p["prvReadSystemUser"].Should().Be("Global");
        p["prvReadAppModule"].Should().Be("Global");
        p.Keys.Count(k => k.Equals("prvReadSystemUser", StringComparison.OrdinalIgnoreCase)).Should().Be(1);
    }

    [Fact]
    public void Standard_tables_use_the_schema_names_of_the_catalog_and_tables_use_their_schema_name()
    {
        var d = Definition([new AppRole("R", new Dictionary<string, AppPrivilege>
        {
            ["businessunit"] = new() { Read = "organization" },
            ["team"] = new() { Read = "businessUnit" },
            ["account"] = new() { Create = "user" },
            ["ac_project"] = new() { Read = "organization" },
        })], []);
        d.Schema.Tables[0].SchemaName = "ac_Project";
        var c = Customizations(d);
        var p = Privileges(c, "R");
        p["prvReadBusinessUnit"].Should().Be("Global");
        p["prvReadTeam"].Should().Be("Local");
        p["prvCreateAccount"].Should().Be("Basic");
        p["prvReadac_Project"].Should().Be("Global", "the privilege name carries the schema name the imported table gets");
        c.Descendants("entity").First().Attribute("Name")!.Value.Should().Be("ac_Project");
        p.Keys.Should().NotContain(k => k.EndsWith("businessunit") || k.EndsWith("Businessunit"));
    }

    [Fact]
    public void Global_choice_is_a_type_9_root_component_and_an_optionset()
    {
        var d = Definition();
        d.Schema.Choices.Add(new SchemaChoice
        {
            Name = "ac_Level", Label = "Level", Description = "How high",
            Options = [new SchemaOption { Value = 12000000, Label = "Low" }, new SchemaOption { Value = 12000001, Label = "High" }],
        });
        d.Schema.Tables[0].Columns.Add(new SchemaColumn { Name = "ac_level", Type = SchemaColumnTypes.Choice, Label = "Level", Choice = "ac_Level" });
        var zip = AppSolutionBuilder.Zip(d);

        var roots = Xml(zip, "solution.xml").Descendants("RootComponent").Where(r => (string)r.Attribute("type")! == "9").ToList();
        roots.Should().ContainSingle().Which.Attribute("schemaName")!.Value.Should().Be("ac_level", "the importer lower-cases the choice name");
        var set = Xml(zip, "customizations.xml").Root!.Element("optionsets")!.Elements("optionset").Single();
        set.Attribute("Name")!.Value.Should().Be("ac_level");
        set.Element("IsGlobal")!.Value.Should().Be("1");
        set.Elements("options").Elements("option").Select(o => (string)o.Attribute("value")!).Should().Equal("12000000", "12000001");
        var column = Customizations(d).Descendants("attribute").Single(a => (string?)a.Element("LogicalName") == "ac_level");
        column.Element("OptionSetName")!.Value.Should().Be("ac_level");
    }

    [Fact]
    public void App_module_lists_tables_sitemap_and_roles()
    {
        // The module names the role with another casing than the definition.
        var c = Customizations(Definition(appRoles: ["acme project user"]));
        var app = c.Element("AppModules")!.Element("AppModule")!;
        app.Element("UniqueName")!.Value.Should().Be("ac_AcmeShapes");
        app.Element("LocalizedNames")!.Element("LocalizedName")!.Attribute("description")!.Value.Should().Be("Acme Shapes");
        app.Element("AppModuleComponents")!.Elements("AppModuleComponent").Select(e => ((string)e.Attribute("type")!, (string)e.Attribute("schemaName")!))
            .Should().Equal(("1", "ac_project"), ("1", "ac_task"), ("62", "ac_AcmeShapes"));
        app.Element("AppModuleRoleMaps")!.Elements("Role").Select(e => (string)e.Attribute("id")!)
            .Should().Equal(Id("role", "Acme Project User"));
        c.Element("AppModuleSiteMaps")!.Element("AppModuleSiteMap")!.Element("SiteMapUniqueName")!.Value.Should().Be("ac_AcmeShapes");
    }

    [Fact]
    public void Site_map_has_areas_groups_and_subareas_in_order()
    {
        var area = Customizations(Definition()).Element("AppModuleSiteMaps")!.Element("AppModuleSiteMap")!.Element("SiteMap")!.Element("Area")!;
        area.Element("Titles")!.Element("Title")!.Attribute("Title")!.Value.Should().Be("Projects");
        var groups = area.Elements("Group").ToList();
        groups.Select(g => g.Element("Titles")!.Element("Title")!.Attribute("Title")!.Value).Should().Equal("Work", "More");
        groups[0].Elements("SubArea").Select(s => ((string)s.Attribute("Entity")!, s.Element("Titles")!.Element("Title")!.Attribute("Title")!.Value))
            .Should().Equal(("ac_project", "Projects"), ("ac_task", "Tasks"));
        var ids = area.DescendantsAndSelf().Select(e => (string?)e.Attribute("Id")).Where(i => i != null).ToList();
        ids.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Solution_manifest_has_publisher_version_and_root_components()
    {
        var manifest = Xml(AppSolutionBuilder.Zip(Definition()), "solution.xml").Root!.Element("SolutionManifest")!;
        manifest.Element("UniqueName")!.Value.Should().Be("AcmeShapes");
        manifest.Element("Version")!.Value.Should().Be("1.0.0.0");
        manifest.Element("Managed")!.Value.Should().Be("0");
        manifest.Element("Publisher")!.Element("CustomizationPrefix")!.Value.Should().Be("ac");
        manifest.Element("Publisher")!.Element("CustomizationOptionValuePrefix")!.Value.Should().Be("12000");
        manifest.Element("Publisher")!.Element("UniqueName")!.Value.Should().Be("acme");
        manifest.Element("RootComponents")!.Elements("RootComponent").Select(e => ((string)e.Attribute("type")!, (string?)e.Attribute("schemaName") ?? (string?)e.Attribute("id")))
            .Should().Equal(("1", "ac_project"), ("1", "ac_task"), ("20", Id("role", "Acme Project User")), ("62", "ac_AcmeShapes"), ("80", "ac_AcmeShapes"));
        manifest.Elements().Select(e => e.Name.LocalName).Should().Equal("UniqueName", "LocalizedNames", "Descriptions", "Version", "Managed", "Publisher", "RootComponents", "MissingDependencies");
    }

    [Fact]
    public void Entities_carry_forms_and_views_after_the_entity_info()
    {
        var entity = Customizations(Definition()).Element("Entities")!.Elements("Entity").First();
        // This definition has no form: a table without forms has no FormXml node. The ribbon is the export's empty one.
        entity.Elements().Select(e => e.Name.LocalName).Should().Equal("Name", "EntityInfo", "SavedQueries", "RibbonDiffXml");
        Customizations(Definition()).Elements().Select(e => e.Name.LocalName).Should().Equal("Entities", "Roles", "Workflows", "FieldSecurityProfiles",
            "Templates", "EntityMaps", "EntityRelationships", "OrganizationSettings", "optionsets", "CustomControls", "SolutionPluginAssemblies",
            "SdkMessageProcessingSteps", "WebResources", "AppModuleSiteMaps", "AppModules", "Languages");
    }

    [Fact]
    public void Zip_has_its_entries_in_order_and_is_deterministic()
    {
        var first = AppSolutionBuilder.Zip(Definition());
        AppSolutionBuilder.Zip(Definition()).Should().Equal(first);
        using var archive = new ZipArchive(new MemoryStream(first));
        archive.Entries.Select(e => e.FullName).Should().Equal("[Content_Types].xml", "solution.xml", "customizations.xml");
        archive.Entries.Should().OnlyContain(e => e.LastWriteTime == new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using var stream = archive.GetEntry("solution.xml")!.Open();
        var head = new byte[3];
        stream.ReadExactly(head);
        head.Should().NotEqual(new byte[] { 0xEF, 0xBB, 0xBF });
    }

    [Fact]
    public void Folder_equals_unpack_of_zip()
    {
        var d = Definition();
        var expected = SolutionUnpacker.Unpack(AppSolutionBuilder.Zip(d));
        var folder = AppSolutionBuilder.Folder(d);
        folder.Keys.Order().Should().Equal(expected.Keys.Order());
        foreach (var key in folder.Keys) folder[key].Should().Equal(expected[key], key);
        folder.Keys.Should().Contain("Other/Solution.xml");
    }

    [Fact]
    public void Folder_packs_back_to_an_equivalent_zip()
    {
        var folder = AppSolutionBuilder.Folder(Definition());
        var again = SolutionUnpacker.Unpack(SolutionPacker.Pack(folder));
        again.Keys.Order().Should().Equal(folder.Keys.Order());
        foreach (var key in folder.Keys) again[key].Should().Equal(folder[key], key);
    }
}
