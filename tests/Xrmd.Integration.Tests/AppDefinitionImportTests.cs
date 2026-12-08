using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Integration.Tests.Postgres;
using Xrmd.Schema.Apps;
using Xrmd.Solution;
using Xrmd.Solution.SourceLayout;
using Xrmd.TestSupport;
using static Xrmd.Integration.Tests.SecurityTestHelper;

namespace Xrmd.Integration.Tests;

[CollectionDefinition("app-definition")]
public class AppDefinitionCollection : ICollectionFixture<XrmdFixture>;

/// <summary>
/// Plan X.15a, task 1: the minimal <c>solution.xml</c> and <c>customizations.xml</c> the importer accepts for a new table with
/// columns, a main form, a public and a quick find view, a security role and an app module with a site map and a role map
/// (<c>tests/fixtures/app-definitions/shapes</c>). The writers of X.15a emit exactly this shape.
/// </summary>
[Collection("app-definition")]
public sealed class AppDefinitionImportTests(XrmdFixture fx) : AppDefinitionImportTestsBase(fx);

/// <summary>The same tests on a PostgreSQL host of their own (on both providers' runs).</summary>
[Trait("Category", "Postgres")]
public sealed class AppDefinitionImportPostgresTests(PostgresFixture fx) : AppDefinitionImportTestsBase(fx), IClassFixture<PostgresFixture>;

/// <summary>
/// Plan X.15a, tasks 1 and 8: the minimal <c>solution.xml</c> and <c>customizations.xml</c> the importer accepts for a new table with
/// columns, a main form, a public and a quick find view, a security role and an app module with a site map and a role map
/// (<c>tests/fixtures/app-definitions/shapes</c>), then the solution <see cref="AppSolutionBuilder"/> builds from the reference
/// example (<c>project-tracker.yaml</c>) and from a definition with every column type, imported end to end.
/// </summary>
public abstract class AppDefinitionImportTestsBase(XrmdFixture fx) : IAsyncLifetime
{
    // "System." is needed: Microsoft.Crm.Sdk.Messages also declares an AppContext type.
    private static readonly string ShapesPath = Path.Combine(System.AppContext.BaseDirectory, "fixtures", "app-definitions", "shapes");

    private async Task<List<object?[]>> RowsAsync(string sql)
    {
        await using var conn = await TestProvider.OpenAsync(fx.ConnectionString);
        await using var cmd = TestSql.Command(sql, conn);
        await using var rd = await cmd.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        while (await rd.ReadAsync())
        {
            var values = new object[rd.FieldCount];
            rd.GetValues(values);
            rows.Add(values.Select(v => v is DBNull ? null : v).ToArray());
        }
        return rows;
    }

    private async Task<object?> ScalarAsync(string sql) => (await RowsAsync(sql)).SingleOrDefault()?[0];

    private async Task<int> CountAsync(string sql) => Convert.ToInt32(await ScalarAsync(sql));

    /// <summary>The literal <c>true</c> of a Boolean column on the fixture's engine.</summary>
    private string True => SqlDialects.For(fx.Provider).BooleanLiteral(true);

    private static readonly string[] Tables = ["ac_task", "ac_project", "ac_widget", "ac_setting"];
    private static readonly string[] Choices = ["ac_projectstatus", "ac_level"];
    private static readonly string[] RoleNames = ["Project Manager", "Project Member", "Acme Project User", "Widget Admin"];

    public Task InitializeAsync() => CleanAsync();

    public Task DisposeAsync() => CleanAsync();

    /// <summary>Removes what these tests import: tables and choices through the store, the rows (and the roles and their links) with SQL.</summary>
    private async Task CleanAsync()
    {
        var store = fx.App.Services.GetRequiredService<IMetadataStore>();
        await TestEntities.EnsurePipeAsync(store);
        await TestEntities.InSessionAsync(fx.ConnectionString, async s =>
        {
            foreach (var table in Tables)
                if (store.GetEntity(table) is not null) await store.DeleteEntityAsync(s, table, default);
            foreach (var choice in Choices)
                if (store.GetOptionSet(choice) is not null) await store.DeleteOptionSetAsync(s, choice, default);
        });
        var names = string.Join(", ", RoleNames.Select(n => $"'{n}'"));
        await ExecAsync($"DELETE FROM data.systemuserroles WHERE roleid IN (SELECT roleid FROM data.role WHERE name IN ({names}))");
        await ExecAsync($"DELETE FROM data.roleprivileges WHERE roleid IN (SELECT roleid FROM data.role WHERE name IN ({names}))");
        await ExecAsync($"DELETE FROM data.role WHERE name IN ({names})");
        await ExecAsync("DELETE FROM data.appmoduleroles");
        await ExecAsync("DELETE FROM data.appmodulecomponent");
        await SolutionImportTests.ClearImportAsync(fx);
    }

    private async Task ExecAsync(string sql)
    {
        await using var conn = await TestProvider.OpenAsync(fx.ConnectionString);
        await using var cmd = TestSql.Command(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task EnsureCatalogAsync() =>
        await fx.App.Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);

    private static readonly string ReferencePath = Path.Combine(System.AppContext.BaseDirectory, "fixtures", "app-definitions", "project-tracker.yaml");

    private async Task<Guid> ImportAsync(AppDefinition definition, OrganizationService? service = null)
    {
        await EnsureCatalogAsync();
        var jobId = Guid.NewGuid();
        await (service ?? ServiceFor(fx, fx.AdminObjectId)).ExecuteAsync(new ImportSolutionRequest
        {
            CustomizationFile = AppSolutionBuilder.Zip(definition), ImportJobId = jobId,
        });
        await AssertNoWarningsAsync(jobId);
        return jobId;
    }

    private async Task AssertNoWarningsAsync(Guid jobId)
    {
        var log = await ScalarAsync($"SELECT data FROM data.importjob WHERE importjobid = '{jobId}'");
        log.Should().NotBeNull("the import job holds its log");
        XElement.Parse((string)log!).Descendants("result").Where(r => (string?)r.Attribute("result") is "warning" or "failure")
            .Select(r => r.ToString()).Should().BeEmpty("the import log has no warnings");
    }

    private AppDefinition Reference(Func<string, string>? change = null) =>
        AppYaml.Read(change is null ? File.ReadAllText(ReferencePath) : change(File.ReadAllText(ReferencePath)));

    /// <summary>The two fixture files and <c>[Content_Types].xml</c> as an unmanaged solution zip.</summary>
    private static byte[] Zip()
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "[Content_Types].xml",
                """<?xml version="1.0" encoding="utf-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="xml" ContentType="application/octet-stream" /></Types>""");
            foreach (var name in new[] { "solution.xml", "customizations.xml" }) Add(zip, name, File.ReadAllText(Path.Combine(ShapesPath, name)));
        }
        return output.ToArray();
    }

    private static void Add(ZipArchive zip, string name, string text)
    {
        using var stream = zip.CreateEntry(name).Open();
        stream.Write(new UTF8Encoding(false).GetBytes(text));
    }

    [Fact]
    public async Task Minimal_shapes_import_into_an_empty_organization()
    {
        await fx.App.Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
        var jobId = Guid.NewGuid();

        await ServiceFor(fx, fx.AdminObjectId).ExecuteAsync(new ImportSolutionRequest { CustomizationFile = Zip(), ImportJobId = jobId });

        var columns = (await RowsAsync("SELECT column_name FROM information_schema.columns WHERE table_schema = 'data' AND table_name = 'ac_project'"))
            .Select(r => (string)r[0]!).ToList();
        columns.Should().Contain(["ac_name", "ac_budget", "ac_status", "ac_contactid"]);
        (await ScalarAsync("SELECT COUNT(*) FROM data.systemform WHERE objecttypecode = 'ac_project' AND type = 2")).Should().Be(1);
        (await ScalarAsync("SELECT COUNT(*) FROM data.savedquery WHERE returnedtypecode = 'ac_project' AND querytype = 0")).Should().Be(1);
        (await ScalarAsync("SELECT COUNT(*) FROM data.savedquery WHERE returnedtypecode = 'ac_project' AND querytype = 4")).Should().Be(1);
        (await ScalarAsync("SELECT rp.privilegedepthmask FROM data.roleprivileges rp JOIN data.role r ON r.roleid = rp.roleid JOIN data.privilege p ON p.privilegeid = rp.privilegeid WHERE r.name = 'Acme Project User' AND p.name = 'prvCreateac_project'"))
            .Should().Be(8, "Global depth");
        (await ScalarAsync("SELECT COUNT(*) FROM data.appmoduleroles r JOIN data.appmodule a ON a.appmoduleid = r.appmoduleid WHERE a.uniquename = 'ac_AcmeShapes'")).Should().Be(1);

        // The columns are what the file says, and the create, update and read of a record work (ValidFor* default to true).
        var store = fx.App.Services.GetRequiredService<IMetadataStore>();
        var table = store.GetEntity("ac_project")!;
        table.OwnershipType.Should().Be(OwnershipTypes.UserOwned);
        table.PrimaryNameAttribute.Should().Be("ac_name");
        table.PrimaryIdAttribute.Should().Be("ac_projectid");
        var name = table.Attributes!.OfType<StringAttributeMetadata>().Single(a => a.LogicalName == "ac_name");
        (name.MaxLength, name.RequiredLevel!.Value, name.IsValidForCreate, name.IsValidForUpdate)
            .Should().Be((200, AttributeRequiredLevel.ApplicationRequired, true, true));
        table.Attributes!.Single(a => a.LogicalName == "ac_budget").Should().BeOfType<MoneyAttributeMetadata>().Which.Precision.Should().Be(2);
        var status = table.Attributes!.OfType<PicklistAttributeMetadata>().Single(a => a.LogicalName == "ac_status");
        status.OptionSet!.Options.Select(o => o.Value).Should().Equal(12000000, 12000001);
        status.OptionSet.Options.Select(o => o.Label!.UserLocalizedLabel!.Label).Should().Equal("Open", "Closed");
        table.Attributes!.OfType<LookupAttributeMetadata>().Single(a => a.LogicalName == "ac_contactid").Targets.Should().Equal("contact");
        store.GetRelationship("ac_contact_ac_project").Should().BeOfType<OneToManyRelationshipMetadata>()
            .Which.ReferencedEntity.Should().Be("contact");
        (await ScalarAsync("SELECT COUNT(*) FROM data.roleprivileges rp JOIN data.role r ON r.roleid = rp.roleid WHERE r.name = 'Acme Project User'")).Should().Be(4);

        // What the solution tracks, what the app holds, and the parts of the views, the form and the site map the importer keeps.
        (await RowsAsync("SELECT sc.componenttype FROM data.solutioncomponent sc JOIN data.solution s ON s.solutionid = sc.solutionid WHERE s.uniquename = 'AcmeShapes'"))
            .Select(r => Convert.ToInt32(r[0])).Distinct().Should().Contain([1, 20, 80]);
        (await RowsAsync("SELECT c.componenttype FROM data.appmodulecomponent c JOIN data.appmodule a ON a.appmoduleid = c.appmoduleidunique WHERE a.uniquename = 'ac_AcmeShapes'"))
            .Select(r => Convert.ToInt32(r[0])).Should().BeEquivalentTo([1, 62]);
        (await ScalarAsync("SELECT COUNT(*) FROM data.savedquery WHERE returnedtypecode = 'ac_project' AND layoutxml LIKE '%ac_name%'")).Should().Be(2);
        (await ScalarAsync("SELECT COUNT(*) FROM data.savedquery WHERE returnedtypecode = 'ac_project' AND fetchxml LIKE '%ac_projectid%'")).Should().Be(2);
        (await ScalarAsync("SELECT COUNT(*) FROM data.systemform WHERE objecttypecode = 'ac_project' AND formxml LIKE '%ac_contactid%' AND formxml LIKE '%ac_status%' AND formxml LIKE '%ac_name%'")).Should().Be(1);
        (await ScalarAsync("SELECT COUNT(*) FROM data.sitemap WHERE sitemapnameunique = 'ac_AcmeShapes' AND sitemapxml LIKE '%<Group %' AND sitemapxml LIKE '%Entity=\"ac_project\"%' AND sitemapxml LIKE '%Title=\"Work\"%'")).Should().Be(1);
        table.DisplayName!.UserLocalizedLabel!.Label.Should().Be("Project");
        table.DisplayCollectionName!.UserLocalizedLabel!.Label.Should().Be("Projects");
        name.DisplayName!.UserLocalizedLabel!.Label.Should().Be("Name");
        (await ScalarAsync("SELECT COUNT(*) FROM data.systemform WHERE objecttypecode = 'ac_project' AND name = 'Project'")).Should().Be(1);
        (await ScalarAsync("SELECT COUNT(*) FROM data.savedquery WHERE returnedtypecode = 'ac_project' AND name IN ('Active Projects', 'Quick Find Active Projects')")).Should().Be(2);
        (await ScalarAsync($"SELECT COUNT(*) FROM data.savedquery WHERE returnedtypecode = 'ac_project' AND isdefault = {True}")).Should().Be(2);

        // Every value the importer takes from the files and defaults when the element is absent (see x15a-shapes.md, "test-asserted").
        (await ScalarAsync("SELECT friendlyname FROM data.solution WHERE uniquename = 'AcmeShapes'")).Should().Be("Acme Shapes");
        (await ScalarAsync("SELECT friendlyname FROM data.publisher WHERE uniquename = 'acme'")).Should().Be("Acme");
        name.Format.Should().Be(StringFormat.Text);
        var budget = table.Attributes!.OfType<MoneyAttributeMetadata>().Single(a => a.LogicalName == "ac_budget");
        (budget.MinValue, budget.MaxValue, budget.PrecisionSource).Should().Be((-922337203685477d, 922337203685477d, 2));
        budget.IsValidForCreate.Should().BeTrue();
        budget.IsValidForUpdate.Should().BeTrue();
        budget.DisplayName!.UserLocalizedLabel!.Label.Should().Be("Budget");
        status.DisplayName!.UserLocalizedLabel!.Label.Should().Be("Status");
        status.OptionSet.DisplayName!.UserLocalizedLabel!.Label.Should().Be("Status");
        status.OptionSet.IsGlobal.Should().BeFalse();
        var contact = table.Attributes!.OfType<LookupAttributeMetadata>().Single(a => a.LogicalName == "ac_contactid");
        contact.DisplayName!.UserLocalizedLabel!.Label.Should().Be("Contact");
        contact.IsValidForCreate.Should().BeTrue();
        ((OneToManyRelationshipMetadata)store.GetRelationship("ac_contact_ac_project")!).CascadeConfiguration!.Delete.Should().Be(CascadeType.RemoveLink);
        (await RowsAsync("SELECT name, clienttype, formfactor, navigationtype FROM data.appmodule WHERE uniquename = 'ac_AcmeShapes'")).Single()
            .Select(v => v is string text ? text : (object)Convert.ToInt32(v)).Should().Equal("Acme Shapes", 4, 1, 0);
        (await ScalarAsync("SELECT COUNT(*) FROM data.sitemap WHERE sitemapnameunique = 'ac_AcmeShapes' AND sitemapxml LIKE '%<Area %' AND sitemapxml LIKE '%<SubArea %'")).Should().Be(1);
        (await ScalarAsync("SELECT COUNT(*) FROM data.systemform WHERE objecttypecode = 'ac_project' AND formxml LIKE '%<tab %' AND formxml LIKE '%<section %' AND formxml LIKE '%<cell %'")).Should().Be(1);

        var logValue = await ScalarAsync($"SELECT data FROM data.importjob WHERE importjobid = '{jobId}'");
        logValue.Should().NotBeNull("the import job holds its log");
        XElement.Parse((string)logValue!).Descendants("result").Where(r => (string?)r.Attribute("result") == "warning").Should().BeEmpty();
    }

    // ---- X.15a, task 8: the solution the builder writes from an app definition ----------------------------------------------------

    private IMetadataStore Store => fx.App.Services.GetRequiredService<IMetadataStore>();

    private Task<int> RoleCountAsync(string where) => CountAsync($"SELECT COUNT(*) FROM data.role WHERE {where}");

    [Fact]
    public async Task Reference_example_imports_into_an_empty_organization()
    {
        await ImportAsync(Reference());

        Store.GetEntity("ac_project").Should().NotBeNull();
        Store.GetEntity("ac_task").Should().NotBeNull();
        ((OptionSetMetadata)Store.GetOptionSet("ac_projectstatus")!).Options.Select(o => o.Value).Should().Equal(120000000, 120000001, 120000002);
        Store.GetRelationship("ac_task_ac_projectid_ac_project").Should().BeOfType<OneToManyRelationshipMetadata>()
            .Which.ReferencedEntity.Should().Be("ac_project");
        Store.GetRelationship("ac_project_ac_contactid_contact").Should().BeOfType<OneToManyRelationshipMetadata>()
            .Which.ReferencedEntity.Should().Be("contact");

        // Forms: a main and a quick create form of each table.
        (await CountAsync("SELECT COUNT(*) FROM data.systemform WHERE objecttypecode IN ('ac_project', 'ac_task') AND type = 2")).Should().Be(2);
        (await CountAsync("SELECT COUNT(*) FROM data.systemform WHERE objecttypecode IN ('ac_project', 'ac_task') AND type = 7")).Should().Be(2);

        // Views: the four public views and the generated ones of each table (quick find, lookup, associated), no user views.
        (await CountAsync("SELECT COUNT(*) FROM data.savedquery WHERE returnedtypecode IN ('ac_project', 'ac_task') AND querytype = 0")).Should().Be(4);
        (await CountAsync("SELECT COUNT(*) FROM data.savedquery WHERE returnedtypecode IN ('ac_project', 'ac_task') AND querytype = 4")).Should().Be(2);
        (await CountAsync("SELECT COUNT(*) FROM data.savedquery WHERE returnedtypecode IN ('ac_project', 'ac_task') AND querytype = 64")).Should().Be(2);
        (await CountAsync("SELECT COUNT(*) FROM data.savedquery WHERE returnedtypecode IN ('ac_project', 'ac_task') AND querytype = 2")).Should().Be(2);
        (await CountAsync("SELECT COUNT(*) FROM data.userquery WHERE returnedtypecode IN ('ac_project', 'ac_task')")).Should().Be(0);

        // Roles and their privileges (depths: 1 user, 8 organization).
        (await RoleCountAsync("name IN ('Project Manager', 'Project Member')")).Should().Be(2);
        async Task<object?> Depth(string role, string privilege) => await ScalarAsync(
            $"SELECT rp.privilegedepthmask FROM data.roleprivileges rp JOIN data.role r ON r.roleid = rp.roleid JOIN data.privilege p ON p.privilegeid = rp.privilegeid WHERE r.name = '{role}' AND p.name = '{privilege}'");
        Convert.ToInt32(await Depth("Project Manager", "prvDeleteac_project")).Should().Be(8);
        Convert.ToInt32(await Depth("Project Manager", "prvCreateac_task")).Should().Be(8);
        Convert.ToInt32(await Depth("Project Member", "prvReadac_project")).Should().Be(8);
        (await Depth("Project Member", "prvCreateac_project")).Should().BeNull();
        Convert.ToInt32(await Depth("Project Member", "prvCreateac_task")).Should().Be(1);
        Convert.ToInt32(await Depth("Project Member", "prvAppendToac_task")).Should().Be(8);

        // The app: its module, site map, components and the two roles of the picker.
        (await CountAsync("SELECT COUNT(*) FROM data.appmodule WHERE uniquename = 'ac_ProjectTracker'")).Should().Be(1);
        (await CountAsync("SELECT COUNT(*) FROM data.sitemap WHERE sitemapnameunique = 'ac_ProjectTracker' AND sitemapxml LIKE '%ac_task%'")).Should().Be(1);
        (await CountAsync("SELECT COUNT(*) FROM data.appmoduleroles r JOIN data.appmodule a ON a.appmoduleid = r.appmoduleid WHERE a.uniquename = 'ac_ProjectTracker'")).Should().Be(2);

        // The subgrid of the Tasks tab and the two-column section reached the form.
        var project = (string)(await ScalarAsync("SELECT formxml FROM data.systemform WHERE objecttypecode = 'ac_project' AND type = 2"))!;
        var subgrid = XElement.Parse(project).Descendants("control").Single(c => c.Descendants("RelationshipName").Any());
        (subgrid.Descendants("TargetEntityType").Single().Value, subgrid.Descendants("RelationshipName").Single().Value)
            .Should().Be(("ac_task", "ac_task_ac_projectid_ac_project"));
        XElement.Parse(project).Descendants("section").Should().Contain(x => (string?)x.Attribute("columns") == "11");
    }

    [Fact]
    public async Task App_is_visible_to_a_role_member_only()
    {
        await ImportAsync(Reference());
        var bu = await RootBusinessUnitAsync(fx);
        var member = await CreateUserAsync(fx, bu);
        var manager = await CreateUserAsync(fx, bu);
        var other = await CreateUserAsync(fx, bu);
        await AssignRoleAsync(fx, member, (Guid)(await ScalarAsync("SELECT roleid FROM data.role WHERE name = 'Project Member'"))!);
        await AssignRoleAsync(fx, manager, (Guid)(await ScalarAsync("SELECT roleid FROM data.role WHERE name = 'Project Manager'"))!);

        // What the app picker joins: the app, its roles (appmoduleroles), the roles of the user (systemuserroles). The UI reads the same
        // two sets through the Web API (appmodulerolescollection, systemuserroles in ui/src/apps/loadApps.ts, ruling R1') and joins them by roleid.
        Task<int> AppsOf(Guid user) => CountAsync($"""
            SELECT COUNT(DISTINCT a.appmoduleid) FROM data.appmodule a
            JOIN data.appmoduleroles ar ON ar.appmoduleid = a.appmoduleid
            JOIN data.systemuserroles ur ON ur.roleid = ar.roleid
            WHERE a.uniquename = 'ac_ProjectTracker' AND ur.systemuserid = '{user}'
            """);
        (await AppsOf(member)).Should().Be(1);
        (await AppsOf(manager)).Should().Be(1);
        (await AppsOf(other)).Should().Be(0);
    }

    [Fact]
    public async Task Role_member_can_create_a_task_and_read_projects()
    {
        await ImportAsync(Reference());
        var bu = await RootBusinessUnitAsync(fx);
        var oid = Guid.NewGuid();
        var user = await CreateUserAsync(fx, bu, oid);
        await AssignRoleAsync(fx, user, (Guid)(await ScalarAsync("SELECT roleid FROM data.role WHERE name = 'Project Member'"))!);
        var admin = ServiceFor(fx, fx.AdminObjectId);
        var project = await admin.CreateAsync(new Entity("ac_project") { ["ac_name"] = "Apollo" });

        // A member sets the project of the task: Append on the task and AppendTo on the project (the role of the reference example has both).
        var member = ServiceFor(fx, oid);
        var task = await member.CreateAsync(new Entity("ac_task") { ["ac_name"] = "Plan the launch", ["ac_projectid"] = new EntityReference("ac_project", project) });
        (await member.RetrieveAsync("ac_task", task, new ColumnSet("ac_projectid"))).GetAttributeValue<EntityReference>("ac_projectid").Id.Should().Be(project);
        (await member.RetrieveAsync("ac_task", task, new ColumnSet("ac_name"))).GetAttributeValue<string>("ac_name").Should().Be("Plan the launch");
        (await member.RetrieveMultipleAsync(new QueryExpression("ac_project") { ColumnSet = new ColumnSet("ac_name") })).Entities
            .Select(e => e.GetAttributeValue<string>("ac_name")).Should().Contain("Apollo");

        // Read only on projects: no create.
        var create = () => member.CreateAsync(new Entity("ac_project") { ["ac_name"] = "Not allowed" });
        var fault = (await create.Should().ThrowAsync<XrmdFaultException>()).Which;
        (fault.ErrorCode, fault.HttpStatus).Should().Be((ErrorCodes.PrivilegeDenied, 403), fault.Message);
    }

    /// <summary>Plan X.15b task 6: what <see cref="AppSolutionBuilder"/> builds is what the organization exports after the import.</summary>
    private async Task AssertExportEqualsBuildAsync(AppDefinition definition)
    {
        var built = SolutionUnpacker.Unpack(AppSolutionBuilder.Zip(definition));
        await ImportAsync(definition);
        var zip = ((ExportSolutionResponse)await ServiceFor(fx, fx.AdminObjectId).ExecuteAsync(
            new ExportSolutionRequest { SolutionName = definition.Solution.Name })).ExportSolutionFile;
        var exported = SolutionUnpacker.Unpack(zip);
        // As `xrmd solution build --diff` compares: the export is ordered by the database's collation (the privileges of a role), which differs by provider.
        var differences = SourceComparer.Compare(AppExportNormalizer.Export(exported, built, AppResolver.Offline(definition)), AppExportNormalizer.Built(built));
        differences.Items.Select(i => $"{i.Status} {i.Type} {i.Name} {i.Path}").Should().BeEmpty("the export of the imported solution equals what was built");
    }

    [Fact]
    public async Task Reference_example_export_equals_the_build()
    {
        await AssertExportEqualsBuildAsync(Reference());
    }

    [Fact]
    public async Task All_column_types_export_equals_the_build()
    {
        await AssertExportEqualsBuildAsync(AppYaml.Read(AllTypesYaml));
    }

    [Fact]
    public async Task Rebuild_and_reimport_updates_in_place()
    {
        await ImportAsync(Reference());
        async Task<int[]> Counts() =>
        [
            await CountAsync("SELECT COUNT(*) FROM data.savedquery"), await CountAsync("SELECT COUNT(*) FROM data.systemform"),
            await CountAsync("SELECT COUNT(*) FROM data.role"), await CountAsync("SELECT COUNT(*) FROM data.roleprivileges"),
            await CountAsync("SELECT COUNT(*) FROM data.appmodule"), await CountAsync("SELECT COUNT(*) FROM data.appmoduleroles"),
            await CountAsync("SELECT COUNT(*) FROM data.sitemap"), await CountAsync("SELECT COUNT(*) FROM data.solutioncomponent"),
            await CountAsync("SELECT COUNT(*) FROM data.solution WHERE uniquename = 'ProjectTracker'"),
        ];
        var before = await Counts();
        const string ViewLayout = "SELECT layoutxml FROM data.savedquery WHERE returnedtypecode = 'ac_project' AND name = 'All Projects' AND querytype = 0";
        ((string)(await ScalarAsync(ViewLayout))!).Should().Contain("ac_status");
        Store.GetEntity("ac_project")!.Attributes!.Single(a => a.LogicalName == "ac_contactid").DisplayName!.UserLocalizedLabel!.Label
            .Should().Be("Customer contact");

        await ImportAsync(Reference(y => y
            .Replace("columns: [ac_name, ac_status, ac_budget]", "columns: [ac_name, ac_budget]")
            .Replace("label: Customer contact", "label: Client contact")));

        (await Counts()).Should().Equal(before);
        ((string)(await ScalarAsync(ViewLayout))!).Should().NotContain("ac_status").And.Contain("ac_budget");
        Store.GetEntity("ac_project")!.Attributes!.Single(a => a.LogicalName == "ac_contactid").DisplayName!.UserLocalizedLabel!.Label
            .Should().Be("Client contact");
    }

    [Fact]
    public async Task Lookup_to_contact_imports()
    {
        await ImportAsync(Reference());

        var lookup = Store.GetEntity("ac_project")!.Attributes!.OfType<LookupAttributeMetadata>().Single(a => a.LogicalName == "ac_contactid");
        lookup.Targets.Should().Equal("contact");
        var admin = ServiceFor(fx, fx.AdminObjectId);
        var contact = await admin.CreateAsync(new Entity("contact") { ["lastname"] = "Jones" });
        var project = await admin.CreateAsync(new Entity("ac_project") { ["ac_name"] = "With customer", ["ac_contactid"] = new EntityReference("contact", contact) });
        (await admin.RetrieveAsync("ac_project", project, new ColumnSet("ac_contactid"))).GetAttributeValue<EntityReference>("ac_contactid").Id.Should().Be(contact);
    }

    private const string AllTypesYaml = """
        solution:
          name: AllTypes
          displayName: All Types
          version: 1.0.0.0
          publisher: { uniqueName: acme, displayName: Acme, prefix: ac, optionValuePrefix: 12000 }
        choices:
          - name: ac_level
            label: 'Level <"è"> & more'
            description: 'Tom & Jerry <"è"> level'
            options: [{ value: 120000000, label: Low }, { value: 120000001, label: High }]
        tables:
          - name: ac_widget
            schemaName: ac_Widget
            label: 'Tom & Jerry <"è">'
            pluralLabel: 'Toms & Jerrys <"è">'
            description: 'A widget & <"è"> table'
            hasNotes: true
            hasActivities: true
            isValidForQueue: true
            ownership: user
            primaryName: { name: ac_name, schemaName: ac_Name, label: 'Name & <"è">', description: 'The name & <"è">', maxLength: 150 }
            columns:
              - { name: ac_notes, type: memo, label: 'Notes & <"è">', maxLength: 2000 }
              - { name: ac_count, type: int, label: 'Count & <"è">' }
              - { name: ac_ratio, type: decimal, label: 'Ratio & <"è">', precision: 3 }
              - { name: ac_price, schemaName: ac_Price, type: money, label: 'Price & <"è">', description: 'The price' }
              - { name: ac_flag, type: bool, label: 'Flag & <"è">' }
              - { name: ac_when, type: datetime, label: 'When & <"è">' }
              - name: ac_size
                type: choice
                label: 'Size & <"è">'
                options: [{ value: 120000010, label: 'Small & <"è">' }, { value: 120000011, label: Large }]
              - { name: ac_level, type: choice, choice: ac_level, label: 'Level & <"è">' }
              - { name: ac_contactid, type: lookup, target: contact, label: 'Contact & <"è">' }
            forms:
              main:
                tabs:
                  - label: 'Tab & <"è">'
                    sections:
                      - label: 'Section & <"è">'
                        columns: 2
                        fields: [ac_name, ac_notes, ac_count, ac_ratio, ac_price, ac_flag, ac_when, ac_size, ac_level, ac_contactid, ownerid]
              quickCreate: { fields: [ac_name, ac_count] }
            views:
              - name: 'All & <"è">'
                columns: [ac_name, ac_count, ac_size, ac_level]
                sort: [{ column: ac_name }]
          - name: ac_setting
            label: Setting
            ownership: organization
            primaryName: { name: ac_name, label: Name }
            columns: []
        roles:
          - name: Widget Admin
            privileges:
              ac_widget: { all: organization }
              ac_setting: { all: organization }
              businessunit: { all: businessUnit }
              team: { read: parentChildBusinessUnit }
        app:
          name: ac_Widgets
          displayName: Widgets
          roles: [Widget Admin]
          navigation:
            - area: Work
              groups:
                - group: Widgets
                  items: [ac_widget]
        """;

    [Fact]
    public async Task All_column_types_and_global_choice_import()
    {
        await ImportAsync(AppYaml.Read(AllTypesYaml));

        const string Special = "Tom & Jerry <\"è\">";
        static string Label(Label? l) => l!.UserLocalizedLabel!.Label;
        var table = Store.GetEntity("ac_widget")!;
        Label(table.DisplayName).Should().Be(Special);
        Label(table.DisplayCollectionName).Should().Be("Toms & Jerrys <\"è\">");
        T Column<T>(string name) where T : AttributeMetadata => table.Attributes!.OfType<T>().Single(a => a.LogicalName == name);
        Label(Column<StringAttributeMetadata>("ac_name").DisplayName).Should().Be("Name & <\"è\">");
        Column<StringAttributeMetadata>("ac_name").MaxLength.Should().Be(150);
        Column<MemoAttributeMetadata>("ac_notes").MaxLength.Should().Be(2000);
        Column<IntegerAttributeMetadata>("ac_count");
        Column<DecimalAttributeMetadata>("ac_ratio").Precision.Should().Be(3);
        Column<MoneyAttributeMetadata>("ac_price");
        Column<BooleanAttributeMetadata>("ac_flag");
        Column<DateTimeAttributeMetadata>("ac_when");
        Column<LookupAttributeMetadata>("ac_contactid").Targets.Should().Equal("contact");
        foreach (var (name, label) in new[]
        {
            ("ac_notes", "Notes"), ("ac_count", "Count"), ("ac_ratio", "Ratio"), ("ac_price", "Price"), ("ac_flag", "Flag"),
            ("ac_when", "When"), ("ac_size", "Size"), ("ac_level", "Level"), ("ac_contactid", "Contact"),
        })
            Label(table.Attributes!.Single(a => a.LogicalName == name).DisplayName).Should().Be(label + " & <\"è\">");

        var size = Column<PicklistAttributeMetadata>("ac_size");
        size.OptionSet!.IsGlobal.Should().BeFalse();
        size.OptionSet.Options.Select(o => Label(o.Label)).Should().Equal("Small & <\"è\">", "Large");

        var level = Column<PicklistAttributeMetadata>("ac_level");
        level.OptionSet!.IsGlobal.Should().BeTrue();
        level.OptionSet.Name.Should().Be("ac_level");
        var global = (OptionSetMetadata)Store.GetOptionSet("ac_level")!;
        Label(global.DisplayName).Should().Be("Level <\"è\"> & more");
        Label(global.Description).Should().Be("Tom & Jerry <\"è\"> level");
        global.Options.Select(o => o.Value).Should().Equal(120000000, 120000001);

        // The form and the view carry the special labels as written.
        (await CountAsync("SELECT COUNT(*) FROM data.savedquery WHERE returnedtypecode = 'ac_widget' AND querytype = 0 AND name = 'All & <\"è\">'")).Should().Be(1);
        var form = XElement.Parse((string)(await ScalarAsync("SELECT formxml FROM data.systemform WHERE objecttypecode = 'ac_widget' AND type = 2"))!);
        form.Descendants("tab").Single().Descendants("label").First().Attribute("description")!.Value.Should().Be("Tab & <\"è\">");

        // The quick create form (type 7) of the table.
        (await CountAsync("SELECT COUNT(*) FROM data.systemform WHERE objecttypecode = 'ac_widget' AND type = 7")).Should().Be(1);

        // The keys of the table and of its columns are not dropped: schema name casing, description, notes, activities and queues.
        table.SchemaName.Should().Be("ac_Widget");
        Label(table.Description).Should().Be("A widget & <\"è\"> table");
        table.HasNotes.Should().BeTrue();
        table.HasActivities.Should().BeTrue();
        table.IsValidForQueue!.Value.Should().BeTrue();
        Column<StringAttributeMetadata>("ac_name").SchemaName.Should().Be("ac_Name");
        Label(Column<StringAttributeMetadata>("ac_name").Description).Should().Be("The name & <\"è\">");
        Column<MoneyAttributeMetadata>("ac_price").SchemaName.Should().Be("ac_Price");
        Label(Column<MoneyAttributeMetadata>("ac_price").Description).Should().Be("The price");
        Column<MoneyAttributeMetadata>("ac_price").MinValue.Should().Be(-922337203685477d);
        // The privileges carry the schema name of the imported table (case-insensitive id, so match ignoring case) ...
        (await CountAsync("""
            SELECT COUNT(*) FROM data.roleprivileges rp JOIN data.role r ON r.roleid = rp.roleid JOIN data.privilege p ON p.privilegeid = rp.privilegeid
            WHERE r.name = 'Widget Admin' AND p.name IN ('prvCreateac_Widget', 'prvShareac_Widget')
            """)).Should().Be(2);
        // ... and an organization-owned table gets its six privileges, without Assign and Share (the import log has no warning: ImportAsync).
        (await CountAsync("""
            SELECT COUNT(*) FROM data.roleprivileges rp JOIN data.role r ON r.roleid = rp.roleid JOIN data.privilege p ON p.privilegeid = rp.privilegeid
            WHERE r.name = 'Widget Admin' AND LOWER(p.name) LIKE 'prv%ac_setting'
            """)).Should().Be(6);
        (await CountAsync("""
            SELECT COUNT(*) FROM data.roleprivileges rp JOIN data.role r ON r.roleid = rp.roleid JOIN data.privilege p ON p.privilegeid = rp.privilegeid
            WHERE r.name = 'Widget Admin' AND LOWER(p.name) IN ('prvassignac_setting', 'prvshareac_setting', 'prvcreatebusinessunit', 'prvassignbusinessunit')
            """)).Should().Be(1, "only prvCreateBusinessUnit: the business-owned standard tables have no Assign");
        // A negative amount saves (Money MinValue is the server default).
        var admin = ServiceFor(fx, fx.AdminObjectId);
        var widget = await admin.CreateAsync(new Entity("ac_widget") { ["ac_name"] = "Refund", ["ac_price"] = new Money(-12.5m) });
        (await admin.RetrieveAsync("ac_widget", widget, new ColumnSet("ac_price"))).GetAttributeValue<Money>("ac_price").Value.Should().Be(-12.5m);

        // A role with privileges on a standard table: the privilege is granted, at Local depth (mask 2: Basic 1, Local 2, Deep 4, Global 8; Xrmd.Security.DepthMask).
        Convert.ToInt32(await ScalarAsync("""
            SELECT rp.privilegedepthmask FROM data.roleprivileges rp JOIN data.role r ON r.roleid = rp.roleid JOIN data.privilege p ON p.privilegeid = rp.privilegeid
            WHERE r.name = 'Widget Admin' AND LOWER(p.name) = 'prvreadbusinessunit'
            """)).Should().Be(2);
        (await CountAsync("""
            SELECT COUNT(*) FROM data.roleprivileges rp JOIN data.role r ON r.roleid = rp.roleid JOIN data.privilege p ON p.privilegeid = rp.privilegeid
            WHERE r.name = 'Widget Admin' AND LOWER(p.name) = 'prvreadbusinessunit'
            """)).Should().Be(1);
    }
}
