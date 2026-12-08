using System.Text;
using FluentAssertions;
using Xrmd.Schema.Apps;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Schema.Tests.Apps;

/// <summary>X.15b: a definition checked against an organization snapshot (<see cref="AppResolver"/>).</summary>
public class AppResolverTests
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

    private static OrgColumn Col(string name, string type, params string[] targets) => new(name, name, type, targets);

    private static OrgTable Table(string name, string ownership = "UserOwned", IEnumerable<OrgColumn>? columns = null, IEnumerable<OrgRelationship>? oneToMany = null, IEnumerable<string>? views = null) =>
        new(name, char.ToUpperInvariant(name[0]) + name[1..], name, name + "s", null, ownership, name + "id", "name", name + "s", false,
            (columns ?? []).ToDictionary(c => c.LogicalName, StringComparer.OrdinalIgnoreCase), oneToMany?.ToList() ?? [], views?.Select(v => new OrgView(v, ViewId(v))).ToList() ?? []);

    private static Guid ViewId(string name) => new(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes(name)));

    private static OrgTable Account(string ownership = "UserOwned") => Table("account", ownership,
    [
        Col("name", "String"), Col("telephone1", "String"), Col("parentaccountid", "Lookup", "account"), Col("ownerid", "Owner", "systemuser", "team"),
        Col("customerid", "Customer", "account", "contact"), Col("donotemail", "Boolean"), Col("createdon", "DateTime"),
        Col("numberofemployees", "Integer"), Col("revenue", "Money"),
    ], [new OrgRelationship("contact_customer_accounts", "account", "contact", "parentcustomerid")]);

    private static OrgSnapshot Org(OrgTable? account = null, IEnumerable<OrgTable>? more = null, OrgSolution? solution = null, IEnumerable<OrgRole>? roles = null)
    {
        var tables = new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in new[] { account ?? Account(), Table("ot_thing"), Table("contact", views: ["Active Contacts"]) }.Concat(more ?? [])) tables[t.LogicalName] = t;
        return new OrgSnapshot(tables, roles?.ToList() ?? [new OrgRole(Guid.Parse("11111111-2222-3333-4444-555555555555"), "Salesperson")], solution);
    }

    private static OrgSolution Solution(string rootComponents, params (string Table, string[] Columns)[] entities)
    {
        var files = new SourceFiles();
        files.Add("Other/Solution.xml", Encoding.UTF8.GetBytes(
            $"<ImportExportXml><SolutionManifest><UniqueName>AccountVisits</UniqueName><RootComponents>{rootComponents}</RootComponents></SolutionManifest></ImportExportXml>"));
        foreach (var (table, columns) in entities)
            files.Add($"Entities/{table}/Entity.xml", Encoding.UTF8.GetBytes(
                $"<Entity><Name>{table}</Name><EntityInfo><entity Name=\"{table}\"><attributes>{string.Concat(columns.Select(c => $"<attribute PhysicalName=\"{c}\"><Name>{c}</Name></attribute>"))}</attributes></entity></EntityInfo></Entity>"));
        return new OrgSolution("AccountVisits", false, files);
    }

    private static AppDefinitionException Refused(string yaml, OrgSnapshot org, string at, string messagePart)
    {
        var (line, column) = Position(yaml, at);
        var ex = FluentActions.Invoking(() => AppResolver.Resolve(AppYaml.Read(yaml), org)).Should().Throw<AppDefinitionException>().Which;
        ex.Line.Should().Be(line, ex.Message);
        ex.Column.Should().Be(column, ex.Message);
        ex.Message.Should().Contain(messagePart);
        return ex;
    }

    [Fact]
    public void The_fixture_resolves_against_an_organization_that_has_what_it_names()
    {
        var resolved = AppResolver.Resolve(AppYaml.Read(Extension), Org());

        resolved.ExistingTables.Keys.Should().Equal("account");
        resolved.ExistingTables["account"].SchemaName.Should().Be("Account");
    }

    [Fact]
    public void An_export_with_a_byte_order_mark_is_read()
    {
        var export = Solution("""<RootComponent type="1" schemaName="ac_visit" behavior="0" />""", ("ac_visit", ["ac_name", "ac_accountid", "ac_thingid", "ac_visitdate"]));
        var bom = new UTF8Encoding(true).GetPreamble();
        var withBom = new SourceFiles();
        foreach (var (path, bytes) in export.Export!) withBom.Add(path, [.. bom, .. bytes]);

        AppResolver.Resolve(AppYaml.Read(Extension), Org(more: [Table("ac_visit", columns: [Col("ac_name", "String")])], solution: export with { Export = withBom })).Should().NotBeNull();
    }

    [Fact]
    public void Existing_table_missing_in_the_organization_is_an_error_at_the_table()
    {
        var org = new OrgSnapshot(new Dictionary<string, OrgTable> { ["ot_thing"] = Table("ot_thing") }, [new OrgRole(Guid.NewGuid(), "Salesperson")], null);

        Refused(Extension, org, "account\n    existing", "does not exist in the organization");
    }

    [Fact]
    public void Table_that_exists_but_is_not_marked_existing_is_an_error()
    {
        var org = Org(more: [Table("ac_visit")], solution: Solution("""<RootComponent type="1" schemaName="account" behavior="2" />""", ("account", ["ac_segment"])));

        Refused(Extension, org, "ac_visit\n    label", "mark the table 'existing: true'");
    }

    [Fact]
    public void Table_that_exists_and_is_of_this_solution_is_ok()
    {
        var org = Org(more: [Table("ac_visit", columns: [Col("ac_name", "String")])],
            solution: Solution("""<RootComponent type="1" schemaName="account" behavior="2" /><RootComponent type="1" schemaName="ac_visit" behavior="0" />""",
                ("ac_visit", ["ac_name", "ac_accountid", "ac_thingid", "ac_visitdate"])));

        AppResolver.Resolve(AppYaml.Read(Extension), org).Should().NotBeNull();
    }

    [Fact]
    public void A_table_the_solution_holds_as_a_shell_is_not_created_by_it()
    {
        // behavior 2 on ac_visit: the solution extends it, it did not create it.
        var org = Org(more: [Table("ac_visit")], solution: Solution("""<RootComponent type="1" schemaName="ac_visit" behavior="2" />"""));

        Refused(Extension, org, "ac_visit\n    label", "mark the table 'existing: true'");
    }

    [Fact]
    public void New_column_that_exists_in_the_organization_and_is_not_ours_is_an_error()
    {
        var account = Account() with { Columns = Account().Columns.Append(new("ac_segment", Col("ac_segment", "Picklist"))).ToDictionary(StringComparer.OrdinalIgnoreCase) };

        Refused(Extension, Org(account), "ac_segment, type", "exists in the organization: remove it or use another name");
    }

    [Fact]
    public void New_column_of_this_solution_is_not_already_existing()
    {
        var account = Account() with { Columns = Account().Columns.Append(new("ac_segment", Col("ac_segment", "Picklist"))).ToDictionary(StringComparer.OrdinalIgnoreCase) };
        var org = Org(account, solution: Solution("""<RootComponent type="1" schemaName="account" behavior="2" />""", ("account", ["ac_segment"])));

        AppResolver.Resolve(AppYaml.Read(Extension), org).Should().NotBeNull();
    }

    [Fact]
    public void Reference_column_missing_in_the_organization_is_an_error_at_its_first_use()
    {
        var account = Account() with { Columns = Account().Columns.Where(c => c.Key != "telephone1").ToDictionary(StringComparer.OrdinalIgnoreCase) };

        Refused(Extension, Org(account), "telephone1", "'account.telephone1' does not exist in the organization");
    }

    [Fact]
    public void Lookup_target_missing_in_the_organization_is_an_error()
    {
        var tables = Org().Tables.Where(t => t.Key != "ot_thing").ToDictionary(t => t.Key, t => t.Value, StringComparer.OrdinalIgnoreCase);
        var org = new OrgSnapshot(tables, [new OrgRole(Guid.NewGuid(), "Salesperson")], null);

        Refused(Extension, org, "ot_thing, label", "'ot_thing'");
    }

    private static string WithAccountSubgrid(string relationship, string view = "Active Contacts") => Changed(
        "                fields: [name, telephone1, ac_segment]\n",
        "                fields: [name, telephone1, ac_segment]\n" +
        $"              - label: Contacts\n                subgrid: {{ table: contact, relationship: {relationship}, view: {view} }}\n");

    [Fact]
    public void Subgrid_relationship_of_the_organization_resolves()
    {
        AppResolver.Resolve(AppYaml.Read(WithAccountSubgrid("contact_customer_accounts")), Org()).Should().NotBeNull();
    }

    [Fact]
    public void Subgrid_relationship_missing_in_the_organization_is_an_error()
    {
        Refused(WithAccountSubgrid("contact_nothing"), Org(), "contact_nothing", "'contact_nothing' does not exist in the organization");
    }

    [Fact]
    public void Subgrid_relationship_that_relates_other_tables_is_an_error()
    {
        var account = Account() with { OneToMany = [new OrgRelationship("contact_customer_accounts", "account", "ot_thing", "x")] };

        Refused(WithAccountSubgrid("contact_customer_accounts"), Org(account), "contact_customer_accounts", "does not relate 'contact' to 'account'");
    }

    [Fact]
    public void Subgrid_views_resolve_against_the_organization()
    {
        AppResolver.Resolve(AppYaml.Read(WithAccountSubgrid("contact_customer_accounts", "active contacts")), Org()).Should().NotBeNull();
        Refused(WithAccountSubgrid("contact_customer_accounts", "Lapsed Contacts"), Org(), "Lapsed Contacts", "not a public view of the table 'contact'");
    }

    [Fact]
    public void Subgrid_organization_views_are_carried_with_their_ids()
    {
        var resolved = AppResolver.Resolve(AppYaml.Read(WithAccountSubgrid("contact_customer_accounts", "active contacts")), Org());

        resolved.OrganizationViews.Should().HaveCount(1);
        resolved.OrganizationViews[("CONTACT", "Active Contacts")].Should().Be(new OrgViewUse(ViewId("Active Contacts"), "contacts"));
    }

    [Fact]
    public void An_ownership_the_writers_cannot_express_is_an_error_at_the_table()
    {
        Refused(Extension, Org(Account("None")), "account\n", "ownership 'None'");
    }

    [Fact]
    public void App_role_missing_in_the_organization_is_an_error_at_the_role()
    {
        Refused(Extension, Org(roles: []), "Salesperson]", "'Salesperson'");
    }

    [Fact]
    public void App_roles_resolve_defined_then_organization_roles()
    {
        var id = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var yaml = Changed("roles: [Visit Planner, Salesperson]", "roles: [visit PLANNER, SALESPERSON]");
        var org = Org(roles: [new OrgRole(Guid.NewGuid(), "Visit Planner"), new OrgRole(id, "Salesperson")]);

        var resolved = AppResolver.Resolve(AppYaml.Read(yaml), org);

        resolved.OrganizationRoles.Should().HaveCount(1);
        resolved.OrganizationRoles["salesperson"].Should().Be(id);
        resolved.OrganizationRoles.Should().NotContainKey("Visit Planner");
    }

    [Fact]
    public void A_managed_solution_is_refused()
    {
        var org = Org(solution: new OrgSolution("AccountVisits", true, null));

        var ex = FluentActions.Invoking(() => AppResolver.Resolve(AppYaml.Read(Extension), org)).Should().Throw<AppDefinitionException>().Which;
        ex.Message.Should().Contain("'AccountVisits' is managed in the organization; build into an unmanaged solution");
        var (line, column) = Position(Extension, "AccountVisits");
        ex.Line.Should().Be(line);
        ex.Column.Should().Be(column);
    }

    [Fact]
    public void Schema_names_come_from_the_organization_for_existing_tables()
    {
        var org = Org(Account() with { SchemaName = "Account_Custom" });

        var resolved = AppResolver.Resolve(AppYaml.Read(Extension), org);

        resolved.SchemaNames["account"].Should().Be("Account_Custom");
        resolved.SchemaNames["ACCOUNT"].Should().Be("Account_Custom");
        resolved.ExistingTables["account"].SchemaName.Should().Be("Account_Custom");
    }

    private static string WithAccountRole(string privileges) => Changed("account: { read: organization }", $"account: {privileges}");

    [Fact]
    public void Privilege_rights_and_depths_follow_the_organization_ownership_of_an_existing_table()
    {
        var orgOwned = Org(Account("OrganizationOwned"));
        Refused(WithAccountRole("{ read: organization, assign: organization }"), orgOwned, "account: { read", "no 'assign' and no 'share'");
        Refused(WithAccountRole("{ read: businessUnit }"), orgOwned, "account: { read", "depth organization");
        var resolved = AppResolver.Resolve(AppYaml.Read(WithAccountRole("{ all: organization }")), orgOwned);
        var privilege = resolved.Definition.Roles.Single(r => r.Name == "Visit Planner").Privileges["account"];
        privilege.Read.Should().Be("organization");
        privilege.Assign.Should().BeNull();
        privilege.Share.Should().BeNull();

        var businessOwned = Org(Account("BusinessOwned"));
        Refused(WithAccountRole("{ read: user }"), businessOwned, "account: { read", "not 'user'");
        Refused(WithAccountRole("{ share: organization }"), businessOwned, "account: { share", "no 'assign' and no 'share'");
        AppResolver.Resolve(AppYaml.Read(WithAccountRole("{ read: businessUnit, write: organization }")), businessOwned).Should().NotBeNull();

        var userOwned = AppResolver.Resolve(AppYaml.Read(WithAccountRole("{ all: user }")), Org());
        userOwned.Definition.Roles.Single(r => r.Name == "Visit Planner").Privileges["account"].Assign.Should().Be("user");
    }

    private static string WithFilter(string filter) => Changed("        sort: [{ column: name }]", $"        filter: {filter}\n        sort: [{{ column: name }}]");

    [Theory]
    [InlineData("{ parentaccountid: not-a-guid }", "parentaccountid", "compares with an id")]
    [InlineData("{ customerid: { in: [not-a-guid] } }", "customerid", "compares with an id")]
    [InlineData("{ parentaccountid: { eq-userid: true } }", "parentaccountid", "eq-userid applies to a lookup to systemuser")]
    [InlineData("{ customerid: { eq-userid: true } }", "customerid", "eq-userid applies to a lookup to systemuser")]
    [InlineData("{ donotemail: maybe }", "donotemail", "true or false")]
    [InlineData("{ createdon: yesterday }", "createdon", "ISO date")]
    [InlineData("{ numberofemployees: many }", "numberofemployees", "compares with a number")]
    [InlineData("{ revenue: lots }", "revenue", "compares with a number")]
    public void Filters_on_existing_columns_are_type_checked(string filter, string column, string message)
    {
        var yaml = WithFilter(filter);

        var ex = FluentActions.Invoking(() => AppResolver.Resolve(AppYaml.Read(yaml), Org())).Should().Throw<AppDefinitionException>().Which;
        var (line, col) = Position(yaml, $"filter: {filter}");
        ex.Line.Should().Be(line);
        ex.Column.Should().BeGreaterThan(col);
        ex.Message.Should().Contain(message).And.Contain($"'{column}'");
    }

    [Theory]
    [InlineData("{ parentaccountid: 11111111-2222-3333-4444-555555555555 }")]
    [InlineData("{ customerid: 11111111-2222-3333-4444-555555555555 }")]
    [InlineData("{ ownerid: { eq-userid: true } }")]
    [InlineData("{ donotemail: true, createdon: 2026-12-31, numberofemployees: { ne: 5 }, revenue: 10.50 }")]
    [InlineData("{ telephone1: { not-null: true } }")]
    public void Valid_filters_on_existing_columns_resolve(string filter)
    {
        AppResolver.Resolve(AppYaml.Read(WithFilter(filter)), Org()).Should().NotBeNull();
    }

    [Fact]
    public void The_first_problem_by_position_is_reported()
    {
        var account = Account() with { Columns = Account().Columns.Where(c => c.Key is not ("telephone1" or "name")).ToDictionary(StringComparer.OrdinalIgnoreCase) };

        // 'name' comes first in the form, before 'telephone1' and the app role.
        Refused(Extension, Org(account, roles: []), "name, telephone1", "'account.name'");
    }

    [Fact]
    public void Offline_resolves_a_definition_without_references()
    {
        var d = AppYaml.Read(Fixture("project-tracker.yaml"));

        var resolved = AppResolver.Offline(d);

        resolved.Definition.Should().BeSameAs(d);
        resolved.ExistingTables.Should().BeEmpty();
        resolved.OrganizationRoles.Should().BeEmpty();
    }

    [Fact]
    public void Offline_refuses_a_definition_with_references_at_the_first_one()
    {
        var d = AppYaml.Read(Extension);
        var first = d.References.OrderBy(r => r.Line).ThenBy(r => r.Column).First();

        var ex = FluentActions.Invoking(() => AppResolver.Offline(d)).Should().Throw<AppDefinitionException>().Which;

        ex.Line.Should().Be(first.Line);
        ex.Column.Should().Be(first.Column);
        ex.Message.Should().Contain($"'{first.Name}' is not in the definition; build with --profile <org> to check it against the organization");
    }

    [Fact]
    public void New_column_on_an_existing_table_needs_the_prefix()
    {
        var yaml = Changed("name: ac_segment, type", "name: segment, type").Replace(", ac_segment]", ", segment]", StringComparison.Ordinal);

        Refused(yaml, Org(), "segment, type", "does not start with the publisher prefix 'ac_'");
    }

    [Fact]
    public void Rebuild_of_an_extension_resolves_clean()
    {
        var account = Account() with { Columns = Account().Columns.Append(new("ac_segment", Col("ac_segment", "Picklist"))).ToDictionary(StringComparer.OrdinalIgnoreCase) };
        var visit = Table("ac_visit", columns: [Col("ac_name", "String"), Col("ac_accountid", "Lookup", "account"), Col("ac_thingid", "Lookup", "ot_thing"), Col("ac_visitdate", "DateTime")]);
        var org = Org(account, [visit], Solution(
            """<RootComponent type="1" schemaName="account" behavior="2" /><RootComponent type="1" schemaName="ac_visit" behavior="0" />""",
            ("account", ["ac_segment"]), ("ac_visit", ["ac_name", "ac_accountid", "ac_thingid", "ac_visitdate"])));

        var resolved = AppResolver.Resolve(AppYaml.Read(Extension), org);

        resolved.ExistingTables.Keys.Should().Equal("account");
    }

    [Fact]
    public void Problems_without_a_position_sort_after_positioned_ones()
    {
        var d = AppYaml.Read(Extension) with { Positions = null };
        var tables = Org().Tables.Where(t => t.Key is not ("ot_thing" or "account")).ToDictionary(t => t.Key, t => t.Value, StringComparer.OrdinalIgnoreCase);
        var org = new OrgSnapshot(tables, [new OrgRole(Guid.NewGuid(), "Salesperson")], null);
        var reference = d.References.Where(r => r.Kind == AppReferenceKind.LookupTarget && r.Name == "ot_thing").Single();

        // The table 'account' is missing (no position now) and so is the lookup target (positioned by the reference): the latter is first.
        var ex = FluentActions.Invoking(() => AppResolver.Resolve(d, org)).Should().Throw<AppDefinitionException>().Which;

        ex.Line.Should().Be(reference.Line);
        ex.Column.Should().Be(reference.Column);
        ex.Message.Should().Contain("'ot_thing'");

        // Alone, a positionless problem is reported at 1:1.
        var alone = FluentActions.Invoking(() => AppResolver.Resolve(d, Org(more: [Table("ac_visit")]))).Should().Throw<AppDefinitionException>().Which;
        alone.Line.Should().Be(1);
        alone.Column.Should().Be(1);
    }

    [Fact]
    public void Explicit_assign_or_share_on_an_organization_owned_table_is_an_error_even_with_equal_depths()
    {
        var orgOwned = Org(Account("OrganizationOwned"));
        var all = "{ create: organization, read: organization, write: organization, delete: organization, append: organization, appendTo: organization, assign: organization, share: organization }";

        Refused(WithAccountRole(all), orgOwned, "account: { create", "no 'assign' and no 'share'");
    }

    [Fact]
    public void A_table_this_solution_holds_whole_can_be_existing_and_keeps_its_behavior()
    {
        // X.15c: the export says this solution holds the whole account table (behavior 0) and the definition marks it existing (a table
        // that does not round trip as a full table): resolved, and the build keeps behavior 0 instead of turning it into a shell (2).
        var org = Org(solution: Solution("""<RootComponent type="1" schemaName="account" behavior="0" />"""));

        var resolved = AppResolver.Resolve(AppYaml.Read(Extension), org);

        resolved.ExistingBehaviors.Should().Equal(new Dictionary<string, int> { ["account"] = 0 });
        RootBehavior(resolved, "account").Should().Be("0");
        // Its forms are the solution's own: named after the table, not after the solution as on a table another solution holds.
        MainFormName(resolved, "Account").Should().Be("account");
    }

    [Fact]
    public void An_existing_table_keeps_the_behavior_it_has_in_the_solution_and_one_it_does_not_hold_is_a_shell()
    {
        var shell = AppResolver.Resolve(AppYaml.Read(Extension), Org(solution: Solution("""<RootComponent type="1" schemaName="account" behavior="2" />""")));
        shell.ExistingBehaviors.Should().Equal(new Dictionary<string, int> { ["account"] = 2 });
        RootBehavior(shell, "account").Should().Be("2");
        MainFormName(shell, "Account").Should().Be("account (Account Visits)");

        var notHeld = AppResolver.Resolve(AppYaml.Read(Extension), Org(solution: Solution("")));
        notHeld.ExistingBehaviors.Should().BeEmpty();
        RootBehavior(notHeld, "account").Should().Be("2");
        RootBehavior(AppResolver.Resolve(AppYaml.Read(Extension), Org()), "account").Should().Be("2");
    }

    [Fact]
    public void Only_behavior_0_is_kept_any_other_behavior_of_an_existing_table_is_written_as_a_shell()
    {
        // Behavior 1 (the table without its subcomponents) is not kept: the build writes the existing table as a shell (2), as before X.15c.
        var one = AppResolver.Resolve(AppYaml.Read(Extension), Org(solution: Solution("""<RootComponent type="1" schemaName="account" behavior="1" />""")));

        one.ExistingBehavior("account").Should().Be(2);
        RootBehavior(one, "account").Should().Be("2");
        MainFormName(one, "Account").Should().Be("account (Account Visits)");
    }

    private static string? MainFormName(ResolvedApp resolved, string folder)
    {
        var files = AppSolutionBuilder.Folder(resolved);
        var path = files.Keys.Single(p => p.StartsWith($"Entities/{folder}/FormXml/main/", StringComparison.Ordinal));
        return (string?)System.Xml.Linq.XDocument.Parse(Encoding.UTF8.GetString(files[path]).TrimStart('\uFEFF'))
            .Descendants("LocalizedName").Last().Attribute("description");
    }

    private static string? RootBehavior(ResolvedApp resolved, string table) =>
        (string?)System.Xml.Linq.XDocument.Parse(Encoding.UTF8.GetString(AppSolutionBuilder.Folder(resolved)["Other/Solution.xml"]).TrimStart('\uFEFF'))
            .Descendants("RootComponent").Single(r => (string?)r.Attribute("type") == "1" && (string?)r.Attribute("schemaName") == table).Attribute("behavior");

    [Fact]
    public void Numeric_filter_values_follow_the_column_type()
    {
        var org = Org(Account() with { Columns = Account().Columns
            .Append(new("big", Col("big", "BigInt"))).Append(new("ratio", Col("ratio", "Double"))).ToDictionary(StringComparer.OrdinalIgnoreCase) });

        AppResolver.Resolve(AppYaml.Read(WithFilter("{ big: 9000000000, ratio: 1.5e3, revenue: 1E2 }")), org).Should().NotBeNull();
        FluentActions.Invoking(() => AppResolver.Resolve(AppYaml.Read(WithFilter("{ numberofemployees: 9000000000 }")), org)).Should().Throw<AppDefinitionException>();
        FluentActions.Invoking(() => AppResolver.Resolve(AppYaml.Read(WithFilter("{ ratio: abc }")), org)).Should().Throw<AppDefinitionException>().Which.Message.Should().Contain("compares with a number");
        FluentActions.Invoking(() => AppResolver.Resolve(AppYaml.Read(WithFilter("{ big: 1.5 }")), org)).Should().Throw<AppDefinitionException>();
    }
}
