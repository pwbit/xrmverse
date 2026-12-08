using System.IO.Compression;
using System.Xml.Linq;
using FluentAssertions;
using Xrmd.Schema.Apps;

namespace Xrmd.Schema.Tests.Apps;

/// <summary>X.15b: the writers for a definition resolved against an organization (an existing table is a shell with the new columns only).</summary>
public class AppSolutionBuilderExistingTests
{
    private static readonly Guid SalespersonId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private const string Definition = """
        solution:
          name: AcmeAccountExt
          displayName: Acme Account Extension
          version: 1.0.0.0
          publisher: { uniqueName: acme, displayName: Acme, prefix: ac, optionValuePrefix: 12000 }
        tables:
          - name: account
            existing: true
            columns:
              - name: ac_segment
                type: choice
                label: Segment
                options: [{ value: 12000000, label: Enterprise }, { value: 12000001, label: Small business }]
          - name: ot_thing
            existing: true
          - name: ac_visit
            label: Visit
            pluralLabel: Visits
            primaryName: { name: ac_name, label: Name }
            columns:
              - { name: ac_accountid, type: lookup, target: account, label: Account }
              - { name: ac_thingid, type: lookup, target: ot_thing, label: Thing }
        roles:
          - name: Acme Account Reader
            privileges:
              account: { read: organization }
              ot_thing: { read: organization }
        app:
          name: ac_AccountExt
          displayName: Account Extension
          roles: [Acme Account Reader, SALESPERSON]
          navigation:
            - area: Accounts
              groups:
                - group: Customers
                  items: [account, ac_visit]
        """;

    private static OrgColumn Col(string name, string type, params string[] targets) => new(name, name, type, targets);

    private static OrgTable Table(string name, string schemaName, string ownership = "UserOwned", params OrgColumn[] columns) =>
        new(name, schemaName, schemaName, schemaName + "s", null, ownership, name + "id", "name", name + "s", false,
            columns.ToDictionary(c => c.LogicalName, StringComparer.OrdinalIgnoreCase), [], [])
        { Views = [new OrgView("Active Contacts", ContactViewId)] };

    private static readonly Guid ContactViewId = Guid.Parse("0f0f0f0f-1111-2222-3333-444444444444");

    private static ResolvedApp Resolved(string ownership = "UserOwned")
    {
        var tables = new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase)
        {
            ["account"] = Table("account", "Account", ownership, Col("name", "String"), Col("telephone1", "String")),
            ["ot_thing"] = Table("ot_thing", "ot_Thing"),
        };
        return AppResolver.Resolve(AppYaml.Read(Definition), new OrgSnapshot(tables, [new OrgRole(SalespersonId, "Salesperson")], null));
    }

    private static XDocument Xml(byte[] zip, string entry)
    {
        using var archive = new ZipArchive(new MemoryStream(zip));
        using var stream = archive.GetEntry(entry)!.Open();
        return XDocument.Load(stream);
    }

    private static XElement Customizations(ResolvedApp r) => Xml(AppSolutionBuilder.Zip(r), "customizations.xml").Root!;

    private static XElement Entity(XElement customizations, string name) =>
        customizations.Element("Entities")!.Elements("Entity").Single(e => (string?)e.Element("Name") == name);

    [Fact]
    public void Existing_table_is_written_with_the_organization_entity_info()
    {
        var fixture = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "fixtures", "app-definitions", "shapes-existing", "customizations.xml"));
        var pinned = fixture.Root!.Element("Entities")!.Element("Entity")!;

        var written = Entity(Customizations(Resolved()), "Account");

        ShapeContains.Holds(written.Element("EntityInfo")!, pinned.Element("EntityInfo")!).Should().BeTrue(written.Element("EntityInfo")!.ToString());
        written.Element("Name")!.Value.Should().Be(pinned.Element("Name")!.Value);
        var info = written.Element("EntityInfo")!.Element("entity")!;
        info.Elements().Select(e => e.Name.LocalName).Should().Equal("LocalizedNames", "LocalizedCollectionNames", "Descriptions", "attributes", "OwnershipTypeMask");
        info.Element("LocalizedNames")!.IsEmpty.Should().BeTrue();
        info.Element("LocalizedCollectionNames")!.IsEmpty.Should().BeTrue();
        info.Element("Descriptions")!.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void A_subgrid_of_an_organization_view_uses_its_id()
    {
        var yaml = Definition.Replace("    columns:\n      - name: ac_segment",
            "    forms:\n      main:\n        tabs:\n          - label: General\n            sections:\n" +
            "              - label: Contacts\n                subgrid: { table: contact, relationship: contact_customer_accounts, view: active contacts }\n" +
            "    columns:\n      - name: ac_segment");
        yaml.Should().Contain("subgrid:");
        var tables = new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase)
        {
            ["account"] = Table("account", "Account", "UserOwned", Col("name", "String"), Col("telephone1", "String")) with
            {
                OneToMany = [new OrgRelationship("contact_customer_accounts", "account", "contact", "parentcustomerid")],
            },
            ["ot_thing"] = Table("ot_thing", "ot_Thing"),
            ["contact"] = Table("contact", "Contact"),
        };
        var resolved = AppResolver.Resolve(AppYaml.Read(yaml), new OrgSnapshot(tables, [new OrgRole(SalespersonId, "Salesperson")], null));

        var parameters = Customizations(resolved).Descendants("control").Single(c => (string?)c.Attribute("id") == "subgrid_contact_customer_accounts").Element("parameters")!;

        parameters.Element("ViewId")!.Value.Should().Be("{0f0f0f0f-1111-2222-3333-444444444444}");
        parameters.Element("ViewIds")!.Value.Should().Be("{0f0f0f0f-1111-2222-3333-444444444444}");
        parameters.Element("TargetEntityType")!.Value.Should().Be("contact");
    }

    [Fact]
    public void An_unsupported_ownership_is_still_refused_by_the_writer()
    {
        var resolved = Resolved() with { ExistingTables = new Dictionary<string, OrgTable> { ["account"] = Table("account", "Account", "None") } };

        FluentActions.Invoking(() => AppSolutionBuilder.Zip(resolved)).Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void Ownership_comes_from_the_organization()
    {
        var info = Entity(Customizations(Resolved("OrganizationOwned")), "Account").Element("EntityInfo")!.Element("entity")!;

        info.Element("OwnershipTypeMask")!.Value.Should().Be("OrgOwned");
    }

    [Fact]
    public void Existing_table_carries_only_new_attributes()
    {
        var attributes = Entity(Customizations(Resolved()), "Account").Descendants("attributes").Single().Elements("attribute");

        attributes.Select(a => (string?)a.Attribute("PhysicalName")).Should().Equal("ac_segment");
        // The new table is written as in X.15a, with its primary name.
        Entity(Customizations(Resolved()), "ac_visit").Descendants("attributes").Single().Elements("attribute")
            .Select(a => (string?)a.Attribute("PhysicalName")).Should().Contain(["ac_name", "ac_accountid", "ac_thingid"]);
    }

    [Fact]
    public void Existing_table_root_component_behavior()
    {
        var roots = Xml(AppSolutionBuilder.Zip(Resolved()), "solution.xml").Descendants("RootComponent").ToList();

        var account = roots.Single(r => (string?)r.Attribute("schemaName") == "account");
        account.Attribute("type")!.Value.Should().Be("1");
        account.Attribute("behavior")!.Value.Should().Be("2");
        roots.Single(r => (string?)r.Attribute("schemaName") == "ac_visit").Attribute("behavior")!.Value.Should().Be("0");
    }

    [Fact]
    public void Existing_table_has_only_the_definitions_views_and_none_of_the_generated_ones()
    {
        var queries = Entity(Customizations(Resolved()), "Account").Element("SavedQueries")!.Element("savedqueries")!.Elements("savedquery");

        queries.Should().BeEmpty("the definition has no view of account, and the organization keeps its own default, quick find, lookup and associated views");
    }

    [Fact]
    public void Privileges_use_the_organization_schema_name()
    {
        var names = Customizations(Resolved()).Element("Roles")!.Descendants("RolePrivilege").Select(p => (string?)p.Attribute("name")).ToList();

        names.Should().Contain(["prvReadAccount", "prvReadot_Thing"]);
        names.Should().NotContain("prvReadaccount").And.NotContain("prvReadot_thing");
    }

    [Fact]
    public void App_role_map_uses_organization_role_ids()
    {
        var customizations = Customizations(Resolved());
        var defined = AppSecurityXml.RoleId(Resolved().Definition, "Acme Account Reader").ToString("B");

        customizations.Descendants("AppModuleRoleMaps").Single().Elements("Role").Select(r => (string?)r.Attribute("id"))
            .Should().Equal(defined, SalespersonId.ToString("B"));
        customizations.Element("Roles")!.Elements("Role").Select(r => (string?)r.Attribute("name")).Should().Equal("Acme Account Reader");
        customizations.Descendants("SubArea").Select(s => (string?)s.Element("Titles")!.Element("Title")!.Attribute("Title")).Should().Contain("Accounts");
    }

    [Fact]
    public void Lookup_to_an_organization_table_uses_its_schema_name()
    {
        var relationships = Customizations(Resolved()).Element("EntityRelationships")!.Elements("EntityRelationship").ToList();

        var thing = relationships.Single(r => (string?)r.Attribute("Name") == "ac_visit_ac_thingid_ot_thing");
        thing.Element("ReferencedEntityName")!.Value.Should().Be("ot_thing");
        thing.Element("ReferencingEntityName")!.Value.Should().Be("ac_visit");
        relationships.Select(r => (string?)r.Attribute("Name")).Should().Contain("ac_visit_ac_accountid_account");
        // The privilege on the organization's table is the one of its schema name, so the importer finds the table the relationship points at.
        Customizations(Resolved()).Element("Roles")!.Descendants("RolePrivilege").Select(p => (string?)p.Attribute("name")).Should().Contain("prvReadot_Thing");
    }

    [Fact]
    public void Offline_overloads_are_unchanged_and_refuse_a_definition_that_needs_the_organization()
    {
        FluentActions.Invoking(() => AppSolutionBuilder.Zip(AppYaml.Read(Definition))).Should().Throw<AppDefinitionException>()
            .Which.Message.Should().Contain("--profile");
        FluentActions.Invoking(() => AppSolutionBuilder.Folder(AppYaml.Read(Definition))).Should().Throw<AppDefinitionException>();
        AppSolutionBuilder.Folder(Resolved()).Keys.Should().Contain("Other/Solution.xml");
    }

    [Fact]
    public void A_money_column_of_an_existing_table_has_its_base_column()
    {
        var yaml = Definition.Replace("    columns:\n      - name: ac_segment", "    columns:\n      - { name: ac_budget, type: money, label: Budget }\n      - name: ac_segment");
        var tables = new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase)
        {
            ["account"] = Table("account", "Account", "UserOwned", Col("name", "String")),
            ["ot_thing"] = Table("ot_thing", "ot_Thing"),
        };
        var resolved = AppResolver.Resolve(AppYaml.Read(yaml), new OrgSnapshot(tables, [new OrgRole(SalespersonId, "Salesperson")], null));

        var attributes = Entity(Customizations(resolved), "Account").Descendants("attributes").Single().Elements("attribute");

        attributes.Select(a => (string?)a.Attribute("PhysicalName")).Should().Equal("ac_budget", "ac_budget_Base", "ac_segment");
    }

    [Fact]
    public void The_main_form_of_an_existing_table_is_named_after_the_solution_too()
    {
        var yaml = Definition.Replace("    columns:\n      - name: ac_segment",
            "    forms:\n      main:\n        tabs:\n          - label: General\n            sections:\n" +
            "              - { label: Account, columns: 1, fields: [name, ac_segment] }\n" +
            "    columns:\n      - name: ac_segment");
        var tables = new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase)
        {
            ["account"] = Table("account", "Account", "UserOwned", Col("name", "String")),
            ["ot_thing"] = Table("ot_thing", "ot_Thing"),
        };
        var resolved = AppResolver.Resolve(AppYaml.Read(yaml), new OrgSnapshot(tables, [new OrgRole(SalespersonId, "Salesperson")], null));

        var form = Entity(Customizations(resolved), "Account").Descendants("systemform").Single();

        form.Element("LocalizedNames")!.Element("LocalizedName")!.Attribute("description")!.Value.Should().Be("Account (Acme Account Extension)");
    }

    [Theory]
    [InlineData("Double", "decimal")]
    [InlineData("BigInt", "int")]
    [InlineData("Integer", "int")]
    [InlineData("Money", "money")]
    [InlineData("State", null)]
    [InlineData("Virtual", null)]
    public void One_attribute_type_map_serves_the_resolver_and_the_builder(string attributeType, string? control)
    {
        AppAttributeTypes.Control(attributeType).Should().Be(control);
        (AppAttributeTypes.Schema(attributeType) is null).Should().Be(attributeType == "Virtual");
    }
}
