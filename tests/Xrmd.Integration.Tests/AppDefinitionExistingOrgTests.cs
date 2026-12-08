using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Cli;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Integration.Tests.Postgres;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Schema.Apps;
using Xrmd.Solution;
using Xrmd.TestSupport;
using static Xrmd.Integration.Tests.SecurityTestHelper;

namespace Xrmd.Integration.Tests;

/// <summary>
/// Plan X.15b, task 1: the minimal <c>solution.xml</c> and <c>customizations.xml</c> the importer accepts for a table the organization
/// already has (<c>account</c>, or a table of another solution): a new column, a new form and view, a role privilege and an app with
/// a role map to a role of the organization (<c>tests/fixtures/app-definitions/shapes-existing</c>). The writers of X.15b emit this
/// shape; the probes pin the importer's behavior for the choices the writers make (ledger: <c>x15a-shapes.md</c>, "Existing tables").
/// </summary>
[Collection("app-definition")]
public sealed class AppDefinitionExistingOrgTests(XrmdFixture fx) : AppDefinitionExistingOrgTestsBase(fx);

/// <summary>The same tests on a PostgreSQL host of their own.</summary>
[Trait("Category", "Postgres")]
public sealed class AppDefinitionExistingOrgPostgresTests(PostgresFixture fx) : AppDefinitionExistingOrgTestsBase(fx), IClassFixture<PostgresFixture>;

public abstract class AppDefinitionExistingOrgTestsBase(XrmdFixture fx) : IAsyncLifetime
{
    private static readonly string ShapesPath = Path.Combine(System.AppContext.BaseDirectory, "fixtures", "app-definitions", "shapes-existing");

    /// <summary>The id of the organization's own role in the fixture's app role map (the test creates it before the import).</summary>
    private static readonly Guid OrgRoleId = new("5c1e7b32-3b4d-5f60-8a71-92b3c4d5e601");

    private const string Solution = "AcmeAccountExt";
    private const string OtherSolution = "OtherSolution";
    private const string OtherYaml = """
        solution:
          name: OtherSolution
          displayName: Other Solution
          version: 1.0.0.0
          publisher: { uniqueName: other, displayName: Other, prefix: ot, optionValuePrefix: 13000 }
        tables:
          - name: ot_thing
            label: Thing
            pluralLabel: Things
            description: A thing of another solution
            ownership: user
            primaryName: { name: ot_name, label: Name }
            columns: []
        app:
          name: ot_Things
          displayName: Things
          navigation:
            - area: Work
              groups:
                - group: Things
                  items: [ot_thing]
        """;

    private IMetadataStore Store => fx.App.Services.GetRequiredService<IMetadataStore>();
    private OrganizationService Admin => ServiceFor(fx, fx.AdminObjectId);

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

    private async Task ExecAsync(string sql)
    {
        await using var conn = await TestProvider.OpenAsync(fx.ConnectionString);
        await using var cmd = TestSql.Command(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private const string AccountDescription = "Business that represents a customer or potential customer.";

    /// <summary>The labels the test organization's seed gave <c>account</c> (none), restored when a test ends.</summary>
    private (Label? Name, Label? Collection, Label? Description) _seedLabels;

    private string _dir = "";
    private bool _loggedIn;
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    /// <summary>Every request the CLI sends to the host (the runner's handler wraps the in-memory server's).</summary>
    private readonly RecordingHandler _requests = new();

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), "xrmd-app-existing", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        await CleanAsync();
        var seed = Store.GetEntity("account")!;
        _seedLabels = (seed.DisplayName, seed.DisplayCollectionName, seed.Description);
        // A real organization labels its standard tables; the test organization's seed leaves them without a label.
        await Admin.ExecuteAsync(new UpdateEntityRequest
        {
            Entity = new EntityMetadata
            {
                LogicalName = "account", DisplayName = new Label("Account", 1033), DisplayCollectionName = new Label("Accounts", 1033),
                Description = new Label(AccountDescription, 1033),
            },
        });
        // The organization's own role, as the role "Salesperson" of a real organization.
        await Admin.CreateAsync(new Entity("role", OrgRoleId)
        {
            ["name"] = "Org Salesperson", ["businessunitid"] = new EntityReference("businessunit", await RootBusinessUnitAsync(fx)),
        });
    }

    public async Task DisposeAsync()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (DirectoryNotFoundException) { }
        await CleanAsync();
        await Admin.ExecuteAsync(new UpdateEntityRequest
        {
            Entity = new EntityMetadata
            {
                LogicalName = "account", DisplayName = _seedLabels.Name ?? new Label("", 1033),
                DisplayCollectionName = _seedLabels.Collection ?? new Label("", 1033), Description = _seedLabels.Description ?? new Label("", 1033),
            },
        });
    }

    private async Task CleanAsync()
    {
        await TestEntities.EnsurePipeAsync(Store);
        await TestEntities.InSessionAsync(fx.ConnectionString, async s =>
        {
            foreach (var column in new[] { "ac_segment", "ac_region", "ot_flag" })
                if (Store.GetEntity("account")?.Attributes?.Any(a => a.LogicalName == column) == true)
                    await Store.DeleteAttributeAsync(s, "account", column, default);
            if (Store.GetEntity("ac_thing") is not null) await Store.DeleteEntityAsync(s, "ac_thing", default);
            if (Store.GetEntity("ac_visit") is not null) await Store.DeleteEntityAsync(s, "ac_visit", default);
            if (Store.GetEntity("ot_thing") is not null) await Store.DeleteEntityAsync(s, "ot_thing", default);
            if (Store.GetOptionSet("ac_segment") is not null) await Store.DeleteOptionSetAsync(s, "ac_segment", default);
            // What an import keeps of the file's EntityInfo on the table (a later import of a different one warns): the standard table is reset.
            await Store.SetUnmodelledXmlAsync(s, ComponentType.Entity, "account", null, default);
        });
        const string names = "'Acme Account Reader', 'Org Salesperson', 'Salesperson', 'Visit Planner'";
        await ExecAsync($"DELETE FROM data.systemuserroles WHERE roleid IN (SELECT roleid FROM data.role WHERE name IN ({names}))");
        await ExecAsync($"DELETE FROM data.roleprivileges WHERE roleid IN (SELECT roleid FROM data.role WHERE name IN ({names}))");
        await ExecAsync($"DELETE FROM data.role WHERE name IN ({names})");
        await ExecAsync("DELETE FROM data.appmoduleroles");
        await ExecAsync("DELETE FROM data.appmodulecomponent");
        await SolutionImportTests.ClearImportAsync(fx);
    }

    private async Task EnsureCatalogAsync() => await fx.App.Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(ShapesPath, name));

    private static byte[] Zip(string solutionXml, string customizationsXml)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "[Content_Types].xml",
                """<?xml version="1.0" encoding="utf-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="xml" ContentType="application/octet-stream" /></Types>""");
            Add(zip, "solution.xml", solutionXml);
            Add(zip, "customizations.xml", customizationsXml);
        }
        return output.ToArray();
    }

    private static void Add(ZipArchive zip, string name, string text)
    {
        using var stream = zip.CreateEntry(name).Open();
        stream.Write(new UTF8Encoding(false).GetBytes(text));
    }

    /// <summary>The fixture, with <paramref name="change"/> applied to its two files.</summary>
    private static byte[] FixtureZip(Func<string, string>? solution = null, Func<string, string>? customizations = null) =>
        Zip((solution ?? (x => x))(Fixture("solution.xml")), (customizations ?? (x => x))(Fixture("customizations.xml")));

    private async Task<Guid> ImportRawAsync(byte[] zip)
    {
        await EnsureCatalogAsync();
        var jobId = Guid.NewGuid();
        await Admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = zip, ImportJobId = jobId });
        return jobId;
    }

    private async Task<List<string>> WarningsAsync(Guid jobId)
    {
        var log = await ScalarAsync($"SELECT data FROM data.importjob WHERE importjobid = '{jobId}'");
        log.Should().NotBeNull("the import job holds its log");
        return XElement.Parse((string)log!).Descendants("result").Where(r => (string?)r.Attribute("result") is "warning" or "failure")
            .Select(r => r.ToString()).ToList();
    }

    /// <summary>
    /// Imports the shell of the other solution's table <c>ot_thing</c>. The other solution was built by <see cref="AppSolutionBuilder"/> with every
    /// setting the export writes (X.15b task 6), the shell of this fixture has none: the import keeps what the other solution gave the table and
    /// logs that the file's differs (a shell only: behavior 2). That is the only warning allowed.
    /// </summary>
    private async Task ImportThingAsync(byte[] zip)
    {
        var jobId = await ImportRawAsync(zip);
        (await WarningsAsync(jobId)).Where(w => !(w.Contains("the file has the entity as a shell, and what another solution gave it is kept") && w.Contains("ot_thing")))
            .Should().BeEmpty("no other warning");
    }

    private async Task ImportCleanAsync(byte[] zip)
    {
        var jobId = await ImportRawAsync(zip);
        (await WarningsAsync(jobId)).Should().BeEmpty("the import log has no warnings");
    }

    /// <summary>The solution of another vendor, with the table <c>ot_thing</c>, imported before the fixture.</summary>
    private Task ImportOtherAsync() => ImportCleanAsync(AppSolutionBuilder.Zip(AppYaml.Read(OtherYaml)));

    private HttpRequestMessage Authorized(HttpMethod method, string path)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
        return req;
    }

    /// <summary><c>DELETE /admin/solutions/{name}?cascade=true</c>: what it deleted and kept, as "Type name" and "Type name (reason)".</summary>
    private async Task<(List<string> Deleted, List<string> Kept)> CascadeAsync(string solution)
    {
        var res = await fx.Client.SendAsync(Authorized(HttpMethod.Delete, $"/admin/solutions/{solution}?cascade=true"));
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, text);
        var body = JsonNode.Parse(text)!.AsObject();
        return (body["deleted"]!.AsArray().Select(d => $"{d!["type"]} {d["name"]}").ToList(),
            body["kept"]!.AsArray().Select(k => $"{k!["type"]} {k["name"]} ({k["reason"]})").ToList());
    }

    private static string Label(Label? l) => l?.UserLocalizedLabel?.Label ?? "";

    // ---- the shape ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Existing_table_shape_imports_additively()
    {
        await ImportOtherAsync();
        var account = Store.GetEntity("account")!;
        var before = (Label(account.DisplayName), Label(account.DisplayCollectionName), Label(account.Description), account.Attributes!.Length,
            account.OwnershipType, account.PrimaryNameAttribute, account.EntitySetName);
        var otherBefore = Store.GetEntity("ot_thing")!.Attributes!.Length;

        await ImportCleanAsync(FixtureZip());

        // The new column, and the table as it was: labels, every other column, ownership, names.
        account = Store.GetEntity("account")!;
        var segment = account.Attributes!.OfType<PicklistAttributeMetadata>().Single(a => a.LogicalName == "ac_segment");
        segment.OptionSet!.Options.Select(o => o.Value).Should().Equal(12000000, 12000001);
        segment.OptionSet.Options.Select(o => Label(o.Label)).Should().Equal("Enterprise", "Small business");
        Label(segment.DisplayName).Should().Be("Segment");
        (Label(account.DisplayName), Label(account.DisplayCollectionName), Label(account.Description))
            .Should().Be(("Account", "Accounts", AccountDescription), "the file carries empty label elements: the organization's labels are never changed");
        (Label(account.DisplayName), Label(account.DisplayCollectionName), Label(account.Description), account.Attributes.Length - 1,
            account.OwnershipType, account.PrimaryNameAttribute, account.EntitySetName).Should().Be(before);
        Store.GetEntity("ot_thing")!.Attributes!.Length.Should().Be(otherBefore, "the other solution's table is not touched");

        // The new form and view of the existing table, the role privilege and the app with both roles.
        (await CountAsync("SELECT COUNT(*) FROM data.systemform WHERE objecttypecode = 'account' AND type = 2 AND name = 'Acme Account' AND formxml LIKE '%ac_segment%'")).Should().Be(1);
        (await CountAsync("SELECT COUNT(*) FROM data.savedquery WHERE returnedtypecode = 'account' AND querytype = 0 AND name = 'Acme Accounts' AND layoutxml LIKE '%ac_segment%'")).Should().Be(1);
        Convert.ToInt32(await ScalarAsync("SELECT rp.privilegedepthmask FROM data.roleprivileges rp JOIN data.role r ON r.roleid = rp.roleid JOIN data.privilege p ON p.privilegeid = rp.privilegeid WHERE r.name = 'Acme Account Reader' AND p.name = 'prvReadAccount'"))
            .Should().Be(8, "Global depth");
        (await CountAsync("SELECT COUNT(*) FROM data.roleprivileges rp JOIN data.role r ON r.roleid = rp.roleid WHERE r.name = 'Acme Account Reader'")).Should().Be(1);
        (await CountAsync("SELECT COUNT(*) FROM data.roleprivileges rp JOIN data.role r ON r.roleid = rp.roleid WHERE r.name = 'Org Salesperson'")).Should().Be(0, "the organization's role is not changed");
        (await RowsAsync("SELECT r.name FROM data.appmoduleroles ar JOIN data.appmodule a ON a.appmoduleid = ar.appmoduleid JOIN data.role r ON r.roleid = ar.roleid WHERE a.uniquename = 'ac_AccountExt'"))
            .Select(r => (string)r[0]!).Should().BeEquivalentTo("Acme Account Reader", "Org Salesperson");
        (await CountAsync("SELECT COUNT(*) FROM data.sitemap WHERE sitemapnameunique = 'ac_AccountExt' AND sitemapxml LIKE '%Entity=\"account\"%'")).Should().Be(1);
        (await CountAsync("SELECT COUNT(*) FROM data.appmodulecomponent c JOIN data.appmodule a ON a.appmoduleid = c.appmoduleidunique WHERE a.uniquename = 'ac_AccountExt'")).Should().Be(2);

        // What the solution holds: the column, the form, the view, the role, the app; the table as a shell.
        (await RowsAsync("SELECT sc.componenttype, sc.rootcomponentbehavior FROM data.solutioncomponent sc JOIN data.solution s ON s.solutionid = sc.solutionid WHERE s.uniquename = 'AcmeAccountExt'"))
            .Select(r => (Convert.ToInt32(r[0]), Convert.ToInt32(r[1]))).Should().Contain([(1, 2), (2, 0), (20, 0), (80, 0)]);
    }

    /// <summary>Probe: what the import keeps on a standard table of the file's EntityInfo (the export writes it again) and what a different one does.</summary>
    [Fact]
    public async Task Probe_the_first_import_keeps_the_element_set_of_the_entity_info_and_a_different_one_warns()
    {
        await ImportCleanAsync(FixtureZip());
        string? kept = null;
        await TestEntities.InSessionAsync(fx.ConnectionString, s => { kept = Store.GetUnmodelledXml(s, ComponentType.Entity, "account"); return Task.CompletedTask; });
        // The element names the file carried, each marked: what the first import keeps (the export writes the table's other settings from it).
        XElement.Parse(kept!).Elements().Select(e => e.Name.LocalName).Should().Equal("LocalizedNames", "LocalizedCollectionNames", "Descriptions", "attributes", "OwnershipTypeMask");
        // The same shell again, and the same shell with one more setting of its table: the second differs from what is kept.
        await ImportCleanAsync(FixtureZip());
        var jobId = await ImportRawAsync(FixtureZip(customizations: x => x.Replace("<OwnershipTypeMask>", "<IsBusinessProcessEnabled>1</IsBusinessProcessEnabled><OwnershipTypeMask>")));
        (await WarningsAsync(jobId)).Should().ContainSingle().Which.Should().Contain("does not model is not applied");
    }

    [Fact]
    public async Task The_new_column_is_used_through_the_existing_table()
    {
        await ImportCleanAsync(FixtureZip());
        var id = await Admin.CreateAsync(new Entity("account") { ["name"] = "Contoso", ["ac_segment"] = new OptionSetValue(12000001) });
        (await Admin.RetrieveAsync("account", id, new ColumnSet("name", "ac_segment"))).GetAttributeValue<OptionSetValue>("ac_segment").Value.Should().Be(12000001);
    }

    /// <summary>The fixture with a second new column <c>ac_region</c> on <c>account</c>, as the next version of the same solution.</summary>
    private static byte[] UpgradeZip() => FixtureZip(x => x.Replace("<Version>1.0.0.0</Version>", "<Version>1.0.0.1</Version>"), x => x.Replace("<attributes>", """
        <attributes>
        <attribute PhysicalName="ac_region"><Type>nvarchar</Type><Name>ac_region</Name><LogicalName>ac_region</LogicalName><RequiredLevel>none</RequiredLevel>
          <DisplayMask>ValidForAdvancedFind|ValidForForm|ValidForGrid</DisplayMask><ValidForUpdateApi>1</ValidForUpdateApi><ValidForReadApi>1</ValidForReadApi><ValidForCreateApi>1</ValidForCreateApi>
          <IsCustomField>1</IsCustomField><Format>text</Format><MaxLength>100</MaxLength><displaynames><displayname description="Region" languagecode="1033" /></displaynames></attribute>
        """));

    /// <summary>The next version of the solution adds one more column to the existing table: imported without warning, the column is added, the labels stay.</summary>
    [Fact]
    public async Task A_next_version_with_one_more_column_imports_additively()
    {
        await ImportCleanAsync(FixtureZip());
        var jobId = await ImportRawAsync(UpgradeZip());
        (await WarningsAsync(jobId)).Should().BeEmpty("the upgrade import has no warning");
        var account = Store.GetEntity("account")!;
        account.Attributes!.Select(a => a.LogicalName).Should().Contain(["ac_segment", "ac_region"]);
        (Label(account.DisplayName), Label(account.DisplayCollectionName), Label(account.Description)).Should().Be(("Account", "Accounts", AccountDescription));
    }

    // ---- probes -------------------------------------------------------------------------------------------------------------------

    /// <summary>Probe, labels: a non-empty label in the file replaces the organization's; an empty or absent element never blanks it.</summary>
    [Theory]
    [InlineData("empty-elements", "Account|Accounts|" + AccountDescription)]
    [InlineData("non-empty", "Konto|Konten|" + AccountDescription)]
    [InlineData("absent", "Account|Accounts|" + AccountDescription)]
    [InlineData("empty-description", "Account|Accounts|" + AccountDescription)]
    public async Task Probe_labels(string variant, string expected)
    {
        const string names = "<LocalizedNames><LocalizedName description=\"Konto\" languagecode=\"1033\" /></LocalizedNames><LocalizedCollectionNames><LocalizedCollectionName description=\"Konten\" languagecode=\"1033\" /></LocalizedCollectionNames><Descriptions />";
        Func<string, string> change = variant switch
        {
            "empty-elements" => x => x,
            "non-empty" => x => Regex.Replace(x, "<LocalizedNames />\\s*<LocalizedCollectionNames />\\s*<Descriptions />", names),
            "absent" => x => Regex.Replace(x, "<LocalizedNames />\\s*<LocalizedCollectionNames />\\s*<Descriptions />", ""),
            "empty-description" => x => x.Replace("<Descriptions />", "<Descriptions><Description description=\"\" languagecode=\"1033\" /></Descriptions>"),
            _ => throw new ArgumentException(variant),
        };
        var jobId = await ImportRawAsync(FixtureZip(customizations: change));
        var account = Store.GetEntity("account")!;
        $"{Label(account.DisplayName)}|{Label(account.DisplayCollectionName)}|{Label(account.Description)}".Should().Be(expected, string.Join("; ", await WarningsAsync(jobId)));
    }

    // ---- probes: the file's shape ---------------------------------------------------------------------------------------------------

    /// <summary>The fixture's <c>account</c> as the table <c>ot_thing</c> of <see cref="OtherYaml"/> (same pieces, its own names).</summary>
    private static string Thing(string customizations) => Regex.Replace(customizations
            .Replace("<Name>Account</Name>", "<Name>ot_thing</Name>").Replace("<entity Name=\"Account\">", "<entity Name=\"ot_thing\">")
            .Replace("accountid", "ot_thingid").Replace("name=\"account\"", "name=\"ot_thing\"").Replace("schemaName=\"account\"", "schemaName=\"ot_thing\"")
            .Replace("Entity=\"account\"", "Entity=\"ot_thing\"").Replace("prvReadAccount", "prvReadot_thing").Replace("\"name\"", "\"ot_name\"")
            .Replace("description=\"Account\" languagecode", "description=\"Thing\" languagecode").Replace("description=\"Accounts\" languagecode", "description=\"Things\" languagecode"),
        "<Descriptions>.*?</Descriptions>", "<Descriptions><Description description=\"A thing of another solution\" languagecode=\"1033\" /></Descriptions>", RegexOptions.Singleline);

    private static string Behavior(string solutionXml, string schemaName, int behavior) =>
        solutionXml.Replace("schemaName=\"account\" behavior=\"2\"", $"schemaName=\"{schemaName}\" behavior=\"{behavior}\"");

    private static byte[] ThingZip(int behavior) => FixtureZip(x => Behavior(x, "ot_thing", behavior), Thing);

    private async Task<string> ImportFailureAsync(byte[] zip)
    {
        await EnsureCatalogAsync();
        var thrown = await FluentActions.Awaiting(() => Admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = zip, ImportJobId = Guid.NewGuid() }))
            .Should().ThrowAsync<Exception>();
        return thrown.Which.Message;
    }

    [Fact]
    public async Task Probe_ownership_that_differs_is_refused()
    {
        var message = await ImportFailureAsync(FixtureZip(customizations: x => x.Replace("<OwnershipTypeMask>UserOwned", "<OwnershipTypeMask>OrgOwned")));
        message.Should().Contain("cannot be changed by a solution import").And.Contain("OwnershipType");
        Store.GetEntity("account")!.Attributes!.Any(a => a.LogicalName == "ac_segment").Should().BeFalse("nothing is written before the refusal");
    }

    [Fact]
    public async Task Probe_primary_name_that_differs_is_refused()
    {
        var message = await ImportFailureAsync(FixtureZip(customizations: x => x.Replace("<attributes>", """
            <attributes>
            <attribute PhysicalName="ac_title"><Type>nvarchar</Type><Name>ac_title</Name><LogicalName>ac_title</LogicalName><RequiredLevel>required</RequiredLevel>
              <DisplayMask>PrimaryName|ValidForAdvancedFind|ValidForForm|ValidForGrid|RequiredForForm</DisplayMask><ValidForUpdateApi>1</ValidForUpdateApi><ValidForReadApi>1</ValidForReadApi><ValidForCreateApi>1</ValidForCreateApi>
              <IsCustomField>1</IsCustomField><Format>text</Format><MaxLength>100</MaxLength><displaynames><displayname description="Title" languagecode="1033" /></displaynames></attribute>
            """)));
        message.Should().Contain("cannot be changed by a solution import").And.Contain("PrimaryNameAttribute");
    }

    [Fact]
    public async Task Probe_a_table_without_entity_info_is_refused()
    {
        var message = await ImportFailureAsync(FixtureZip(customizations: x => Regex.Replace(x, "<EntityInfo>.*?</EntityInfo>", "", RegexOptions.Singleline)));
        message.Should().Contain("has no EntityInfo");
    }

    /// <summary>Probe, the least EntityInfo: the name alone (no labels, ownership or columns) imports and changes nothing of the table.</summary>
    [Fact]
    public async Task Probe_entity_info_with_the_name_only()
    {
        var jobId = await ImportRawAsync(FixtureZip(customizations: x => Regex.Replace(x, "<EntityInfo>.*?</EntityInfo>", "<EntityInfo><entity Name=\"Account\" /></EntityInfo>", RegexOptions.Singleline)));
        var account = Store.GetEntity("account")!;
        Label(account.DisplayName).Should().Be("Account");
        account.Attributes!.Any(a => a.LogicalName == "ac_segment").Should().BeFalse("the column is not in the file");
        (await WarningsAsync(jobId)).Should().BeEmpty("nothing is kept yet on the table to differ from");
    }

    /// <summary>Probe: the table's name is also accepted from <c>entity/@Name</c> alone (no <c>Entity/Name</c>), and its case is free.</summary>
    [Fact]
    public async Task Probe_entity_name_from_one_place_and_case()
    {
        await ImportCleanAsync(FixtureZip(customizations: x => x.Replace("<Name>Account</Name>", "").Replace("<entity Name=\"Account\">", "<entity Name=\"account\">")));
        Store.GetEntity("account")!.Attributes!.Any(a => a.LogicalName == "ac_segment").Should().BeTrue();
    }

    /// <summary>Probe: a file that asks for flags the table has (HasRelatedNotes 0 on a table with notes) does not switch them off.</summary>
    [Theory]
    [InlineData(2, 0)]
    [InlineData(0, 2)]
    public async Task Probe_one_way_flags_are_kept_and_say_so(int behavior, int warnings)
    {
        var jobId = await ImportRawAsync(FixtureZip(x => Behavior(x, "account", behavior),
            x => x.Replace("<OwnershipTypeMask>", "<HasRelatedNotes>0</HasRelatedNotes><HasRelatedActivities>0</HasRelatedActivities><OwnershipTypeMask>")));
        var account = Store.GetEntity("account")!;
        (account.HasNotes, account.HasActivities).Should().Be((true, true));
        // A shell (2) ignores the flags; behavior 0 treats the file as the owner of the table and warns that the 0 is not applied.
        (await WarningsAsync(jobId)).Count.Should().Be(warnings);
    }

    // ---- probes: which behavior --------------------------------------------------------------------------------------------------

    private async Task CreateOtherColumnOnAccountAsync() =>
        await Admin.ExecuteAsync(new CreateAttributeRequest
        {
            EntityName = "account", SolutionUniqueName = OtherSolution,
            Attribute = new StringAttributeMetadata { LogicalName = "ot_flag", SchemaName = "ot_flag", DisplayName = new Label("Flag", 1033), MaxLength = 50 },
        });

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Probe_behavior_account_cascade_of_the_solution(int behavior)
    {
        await ImportOtherAsync();
        await ImportCleanAsync(FixtureZip(x => Behavior(x, "account", behavior)));
        var (deleted, kept) = await CascadeAsync(Solution);
        deleted.Should().Contain("2 account.ac_segment").And.NotContain(d => d.StartsWith("1 "));
        kept.Should().Equal("1 account (system table)");
        Store.GetEntity("account").Should().NotBeNull();
        Store.GetEntity("account")!.Attributes!.Any(a => a.LogicalName == "ac_segment").Should().BeFalse("the column the solution created goes with it");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Probe_behavior_account_cascade_of_another_solution(int behavior)
    {
        await ImportOtherAsync();
        await ImportCleanAsync(FixtureZip(x => Behavior(x, "account", behavior)));
        await CreateOtherColumnOnAccountAsync();
        var (deleted, kept) = await CascadeAsync(OtherSolution);
        if (behavior == 0) kept.Should().Equal("2 account.ot_flag (in solution AcmeAccountExt)");
        else deleted.Should().Contain("2 account.ot_flag");
        Store.GetEntity("account")!.Attributes!.Any(a => a.LogicalName == "ot_flag").Should().Be(behavior == 0,
            "behavior 0 makes the solution hold every column of the table: another solution's cleanup keeps its own column");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Probe_behavior_table_of_another_solution_cascade(int behavior)
    {
        await ImportOtherAsync();
        await ImportThingAsync(ThingZip(behavior));
        Store.GetEntity("ot_thing")!.Attributes!.Any(a => a.LogicalName == "ac_segment").Should().BeTrue();
        var (deleted, kept) = await CascadeAsync(Solution);
        deleted.Should().NotContain(d => d.Contains("ot_thing"));
        kept.Should().BeEquivalentTo("2 ot_thing.ac_segment (in solution OtherSolution)", "1 ot_thing (in solution OtherSolution)");
        Store.GetEntity("ot_thing").Should().NotBeNull("another solution holds the table");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Probe_behavior_table_of_no_solution_cascade(int behavior)
    {
        await ImportOtherAsync();
        // The container of the other solution goes (Delete of a solution removes the container only): the table is in Default only.
        var otherId = (Guid)(await ScalarAsync($"SELECT solutionid FROM data.solution WHERE uniquename = '{OtherSolution}'"))!;
        await Admin.DeleteAsync("solution", otherId);
        await ImportThingAsync(ThingZip(behavior));
        var (deleted, kept) = await CascadeAsync(Solution);
        // HAZARD, whatever the behavior: the import tracks the table in the solution, so the cascade deletes a table (and its data)
        // that no other solution holds, although the solution did not create it. The writers cannot prevent it with the file.
        deleted.Should().Contain(["1 ot_thing", "2 ot_thing.ac_segment"]);
        Store.GetEntity("ot_thing").Should().BeNull();
    }

    // ---- online: xrmd solution build --profile, then solution import ------------------------------------------------------------------

    private sealed class RecordingHandler : DelegatingHandler
    {
        public ConcurrentQueue<(HttpMethod Method, string Path)> Seen { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Enqueue((request.Method, request.RequestUri!.AbsolutePath));
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class NoProcess : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No process may run.");
    }

    private async Task<int> CliAsync(params string[] args)
    {
        if (!_loggedIn)
        {
            _loggedIn = true;
            (await CliAsync("auth", "login", "--profile", "org", "--url", fx.BaseUrl, "--mode", "dev", "--object-id", fx.AdminObjectId.ToString())).Should().Be(0, _err.ToString());
        }
        _out.GetStringBuilder().Clear();
        _err.GetStringBuilder().Clear();
        _requests.InnerHandler ??= fx.App.Server.CreateHandler();
        var env = new CliEnvironment(_out, _err, new StringReader(""), false, _requests, Path.Combine(_dir, "config"), new NoProcess(), TimeProvider.System)
        {
            GetEnvironmentVariable = name => name == "XRMD_DEV_SIGNING_KEY" ? DevTokenFactory.SigningKey : null,
        };
        return await CliApp.RunAsync(args, env);
    }

    private static string AccountExtension => File.ReadAllText(Path.Combine(System.AppContext.BaseDirectory, "fixtures", "app-definitions", "account-extension.yaml"));

    private string WriteDefinition(string yaml, string name = "app.yaml")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, yaml);
        return path;
    }

    /// <summary>The organization's role "Salesperson" the fixture's app names (its role map points at it).</summary>
    private async Task<Guid> CreateSalespersonAsync() =>
        await Admin.CreateAsync(new Entity("role") { ["name"] = "Salesperson", ["businessunitid"] = new EntityReference("businessunit", await RootBusinessUnitAsync(fx)) });

    /// <summary>The state the fixture needs: the other solution's table <c>ot_thing</c> and the role <c>Salesperson</c>.</summary>
    private async Task<Guid> PrepareOrganizationAsync()
    {
        await ImportOtherAsync();
        return await CreateSalespersonAsync();
    }

    /// <summary>Builds with <c>--profile</c>, imports the zip and asserts the import job's log has no warnings but <paramref name="allowed"/>.</summary>
    private async Task<Guid> BuildAndImportAsync(string definition, Func<string, bool>? allowed = null)
    {
        await EnsureCatalogAsync();
        var zip = Path.Combine(_dir, "built.zip");
        (await CliAsync("solution", "build", definition, "--out", zip, "--profile", "org")).Should().Be(0, _err.ToString());
        (await CliAsync("solution", "import", zip, "--profile", "org")).Should().Be(0, _err.ToString());
        var match = Regex.Match(_out.ToString(), "import job ([0-9a-fA-F-]{36})");
        match.Success.Should().BeTrue("the import prints its job id: " + _out);
        var jobId = Guid.Parse(match.Groups[1].Value);
        (await WarningsAsync(jobId)).Where(w => allowed?.Invoke(w) != true).Should().BeEmpty("the import log has no warnings");
        return jobId;
    }

    [Fact]
    public async Task Account_extension_imports()
    {
        var salesperson = await PrepareOrganizationAsync();
        var definition = WriteDefinition(AccountExtension);
        (await CliAsync("solution", "build", definition, "--check", "--profile", "org")).Should().Be(0, _err.ToString());

        await BuildAndImportAsync(definition);

        // The new column on account (and its form and view), the new table with both lookups, the role, the app with both roles.
        Store.GetEntity("account")!.Attributes!.OfType<PicklistAttributeMetadata>().Single(a => a.LogicalName == "ac_segment")
            .OptionSet!.Options.Select(o => Label(o.Label)).Should().Equal("Small", "Medium", "Large");
        var visit = Store.GetEntity("ac_visit")!;
        visit.Attributes!.OfType<LookupAttributeMetadata>().Where(a => a.LogicalName is "ac_accountid" or "ac_thingid")
            .ToDictionary(a => a.LogicalName, a => a.Targets.Single()).Should().Equal(new Dictionary<string, string> { ["ac_accountid"] = "account", ["ac_thingid"] = "ot_thing" });
        (await CountAsync("SELECT COUNT(*) FROM data.systemform WHERE objecttypecode = 'account' AND type = 2 AND formxml LIKE '%ac_segment%'")).Should().Be(1);
        (await CountAsync("SELECT COUNT(*) FROM data.savedquery WHERE returnedtypecode = 'account' AND querytype = 0 AND name = 'Acme Accounts'")).Should().Be(1);
        (await CountAsync("SELECT COUNT(*) FROM data.role WHERE name = 'Visit Planner'")).Should().Be(1);
        (await RowsAsync("SELECT r.roleid FROM data.appmoduleroles ar JOIN data.appmodule a ON a.appmoduleid = ar.appmoduleid JOIN data.role r ON r.roleid = ar.roleid WHERE a.uniquename = 'ac_Visits' AND r.name = 'Salesperson'"))
            .Select(r => (Guid)r[0]!).Should().Equal([salesperson], "the app maps the organization's own role, which is not copied");
        (await CountAsync("SELECT COUNT(*) FROM data.role WHERE name = 'Salesperson'")).Should().Be(1);
        (await CountAsync("SELECT COUNT(*) FROM data.appmoduleroles ar JOIN data.appmodule a ON a.appmoduleid = ar.appmoduleid WHERE a.uniquename = 'ac_Visits'")).Should().Be(2);
    }

    private const string ExtendThing = """
        solution:
          name: ThingExtension
          displayName: Thing Extension
          version: 1.0.0.0
          publisher: { uniqueName: acme, displayName: Acme, prefix: ac, optionValuePrefix: 12000 }
        tables:
          - name: ot_thing
            existing: true
            columns:
              - { name: ac_note, type: string, label: Note, maxLength: 100 }
        app:
          name: ac_ThingNotes
          displayName: Thing Notes
          navigation:
            - area: Work
              groups:
                - group: Things
                  items: [ot_thing]
        """;

    /// <summary>The one warning an import of a shell of another solution's table logs (known limitation, see the report of X.15b task 6).</summary>
    private static bool KeptFromOtherSolution(string warning) =>
        warning.Contains("the file has the entity as a shell, and what another solution gave it is kept") && warning.Contains("'ot_thing'");

    /// <summary>
    /// Extends a table of ANOTHER solution (a column on <c>ot_thing</c>): the column is added, the table stays the other solution's.
    /// Each import warns once that what the other solution gave the table beyond xrmverse's model (its unmodelled settings) is kept: the
    /// shell cannot carry them (they are not readable through the Web API), so the stored ones differ from the shell's. Nothing else may warn.
    /// </summary>
    [Fact]
    public async Task Table_of_another_solution_is_extended()
    {
        await ImportOtherAsync();
        var definition = WriteDefinition(ExtendThing);
        (await CliAsync("solution", "build", definition, "--check", "--profile", "org")).Should().Be(0, _err.ToString());
        var first = await BuildAndImportAsync(definition, KeptFromOtherSolution);
        (await WarningsAsync(first)).Should().ContainSingle().Which.Should().Contain("what another solution gave it is kept");
        Store.GetEntity("ot_thing")!.Attributes!.Any(a => a.LogicalName == "ac_note").Should().BeTrue();
        await BuildAndImportAsync(definition, KeptFromOtherSolution);
        (await CountAsync("SELECT COUNT(*) FROM data.solutioncomponent sc JOIN data.solution s ON s.solutionid = sc.solutionid WHERE s.uniquename = 'OtherSolution' AND sc.componenttype = 1")).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Existing_table_keeps_its_labels_and_ownership()
    {
        await PrepareOrganizationAsync();
        var account = Store.GetEntity("account")!;
        var before = (Label(account.DisplayName), Label(account.DisplayCollectionName), Label(account.Description), account.Attributes!.Length,
            account.OwnershipType, account.PrimaryNameAttribute, account.EntitySetName, account.HasNotes, account.HasActivities);
        var thing = Store.GetEntity("ot_thing")!;
        var thingBefore = (Label(thing.DisplayName), thing.OwnershipType, thing.Attributes!.Length);

        await BuildAndImportAsync(WriteDefinition(AccountExtension));

        account = Store.GetEntity("account")!;
        (Label(account.DisplayName), Label(account.DisplayCollectionName), Label(account.Description), account.Attributes!.Length - 1,
            account.OwnershipType, account.PrimaryNameAttribute, account.EntitySetName, account.HasNotes, account.HasActivities).Should().Be(before);
        account.Attributes.Select(a => a.LogicalName).Should().Contain("ac_segment");
        thing = Store.GetEntity("ot_thing")!;
        (Label(thing.DisplayName), thing.OwnershipType, thing.Attributes!.Length).Should().Be(thingBefore, "the other solution's table is only referenced");
        (await CountAsync("SELECT COUNT(*) FROM data.solutioncomponent sc JOIN data.solution s ON s.solutionid = sc.solutionid WHERE s.uniquename = 'AccountVisits' AND sc.componenttype = 1")).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Rebuild_of_an_imported_definition_checks_clean()
    {
        await PrepareOrganizationAsync();
        var definition = WriteDefinition(AccountExtension);
        (await CliAsync("solution", "build", definition, "--diff", "--profile", "org")).Should().Be(9, "nothing is imported yet: everything is new");
        await BuildAndImportAsync(definition);

        // The solution and its components are now the organization's: the same definition is valid, also after a reimport.
        (await CliAsync("solution", "build", definition, "--check", "--profile", "org")).Should().Be(0, _err.ToString());
        await BuildAndImportAsync(definition);
        (await CliAsync("solution", "build", definition, "--check", "--profile", "org")).Should().Be(0, _err.ToString());
    }

    /// <summary>
    /// After the import and a reimport, <c>--diff</c> finds nothing: the writers emit what the organization exports (X.15b task 6), and
    /// <see cref="AppExportNormalizer"/> removes only what the organization decides (the missing dependencies, the parts of the existing
    /// table <c>account</c> the shell does not write) and the order the database gives a role's privileges.
    /// </summary>
    [Fact]
    public async Task Rebuild_diff_is_equal_after_reimport()
    {
        await PrepareOrganizationAsync();
        var definition = WriteDefinition(AccountExtension);
        await BuildAndImportAsync(definition);
        await BuildAndImportAsync(definition);
        (await CliAsync("solution", "build", definition, "--diff", "--profile", "org")).Should().Be(0, _out.ToString() + _err);
        _out.ToString().Should().Contain("No differences");
    }

    /// <summary>A money column on the existing table <c>account</c> is written with its <c>_base</c> column, so the diff after the import is empty.</summary>
    [Fact]
    public async Task Money_column_on_an_existing_table_rebuilds_equal()
    {
        await PrepareOrganizationAsync();
        var yaml = AccountExtension.Replace("      - { name: ac_segment, type: choice, choice: ac_segment, label: Segment }\n",
            "      - { name: ac_segment, type: choice, choice: ac_segment, label: Segment }\n      - { name: ac_budget, type: money, label: Budget }\n");
        yaml.Should().Contain("ac_budget");
        var definition = WriteDefinition(yaml, "money.yaml");
        await BuildAndImportAsync(definition);
        (await CliAsync("solution", "build", definition, "--diff", "--profile", "org")).Should().Be(0, _out.ToString() + _err);
        _out.ToString().Should().Contain("No differences");
    }

    [Fact]
    public async Task Removed_view_shows_in_the_diff_and_stays()
    {
        await PrepareOrganizationAsync();
        await BuildAndImportAsync(WriteDefinition(AccountExtension));
        (await CountAsync("SELECT COUNT(*) FROM data.savedquery WHERE returnedtypecode = 'ac_visit' AND name = 'Upcoming Visits'")).Should().Be(1);

        // Remove the view "Upcoming Visits" of ac_visit (the last views block before the roles).
        var yaml = Regex.Replace(AccountExtension, @"    views:\r?\n      - name: Upcoming Visits.*?(?=roles:)", "", RegexOptions.Singleline);
        yaml.Should().NotBe(AccountExtension).And.NotContain("Upcoming Visits");
        var changed = WriteDefinition(yaml, "removed.yaml");

        (await CliAsync("solution", "build", changed, "--diff", "--profile", "org", "-o", "json")).Should().Be(9, _err.ToString());
        var items = JsonNode.Parse(_out.ToString())!.AsArray();
        items.Select(i => ((string)i!["status"]!, (string)i["name"]!)).Should().Contain(("notDefined", "Upcoming Visits"));

        await BuildAndImportAsync(changed);
        (await CountAsync("SELECT COUNT(*) FROM data.savedquery WHERE returnedtypecode = 'ac_visit' AND name = 'Upcoming Visits'")).Should().Be(1, "an import never deletes");
    }

    [Fact]
    public async Task Removed_column_of_an_existing_table_shows_in_the_diff_and_stays()
    {
        await PrepareOrganizationAsync();
        await BuildAndImportAsync(WriteDefinition(AccountExtension));

        // Remove ac_segment (column, form field, view column) from the account extension; the choice stays defined.
        var yaml = AccountExtension.Replace("      - { name: ac_segment, type: choice, choice: ac_segment, label: Segment }\n", "")
            .Replace("fields: [name, telephone1, ac_segment]", "fields: [name, telephone1]").Replace("columns: [name, telephone1, ac_segment]", "columns: [name, telephone1]")
            .Replace("    columns:\n    forms:", "    forms:");
        yaml.Should().NotContain("ac_segment, type");
        var changed = WriteDefinition(yaml, "removed-column.yaml");

        (await CliAsync("solution", "build", changed, "--diff", "--profile", "org", "-o", "json")).Should().Be(9, _out.ToString() + _err);
        JsonNode.Parse(_out.ToString())!.AsArray().Select(i => ((string)i!["status"]!, (string)i["name"]!)).Should().Contain(("changed", "Account"), "the table's export still holds ac_segment, which the definition no longer has (the comparer reports a file, not a column)");

        await BuildAndImportAsync(changed);
        Store.GetEntity("account")!.Attributes!.Any(a => a.LogicalName == "ac_segment").Should().BeTrue("an import never deletes");
    }

    [Fact]
    public async Task Table_existing_but_not_marked_is_refused()
    {
        await PrepareOrganizationAsync();
        // The organization holds ac_thing from another solution; the definition creates a table of that name without marking it existing.
        await ImportCleanAsync(AppSolutionBuilder.Zip(AppYaml.Read(OtherYaml.Replace("OtherSolution", "AcmeOther").Replace("ot_Things", "ac_Things")
            .Replace("uniqueName: other, displayName: Other", "uniqueName: acme, displayName: Acme").Replace("prefix: ot, optionValuePrefix: 13000", "prefix: ac, optionValuePrefix: 12000").Replace("ot_", "ac_"))));
        var yaml = AccountExtension.Replace("tables:\n", """
            tables:
              - name: ac_thing
                label: Thing
                pluralLabel: Things
                ownership: user
                primaryName: { name: ac_name, label: Name }
                columns: []

            """.Replace("\r", ""));
        yaml.Should().NotBe(AccountExtension);
        var definition = WriteDefinition(yaml);

        (await CliAsync("solution", "build", definition, "--check", "--profile", "org")).Should().Be(2, _out.ToString());
        _err.ToString().Should().Contain("line").And.Contain("ac_thing").And.Contain("exists in the organization");
        (await CliAsync("solution", "build", definition, "--out", Path.Combine(_dir, "no.zip"), "--profile", "org")).Should().Be(2);
        File.Exists(Path.Combine(_dir, "no.zip")).Should().BeFalse();
    }

    /// <summary>
    /// How the test observes requests: the CLI runner takes the HTTP handler of its environment (<c>CliEnvironment.Handler</c>), so the
    /// test wraps the in-memory server's handler in a <see cref="DelegatingHandler"/> that records every method and path. That sees exactly what
    /// the CLI sends, with no change to the product and no dependence on what the server chooses to audit (a GET is not audited at all).
    /// </summary>
    [Fact]
    public async Task Build_makes_no_write_call()
    {
        await PrepareOrganizationAsync();
        var definition = WriteDefinition(AccountExtension);
        await EnsureCatalogAsync();
        (await CliAsync("auth", "status", "--profile", "org")).Should().Be(0, _err.ToString()); // logs in; the token request is not part of the build

        foreach (var args in new[] { new[] { "--check" }, ["--diff"], ["--out", Path.Combine(_dir, "built.zip")], ["--folder", Path.Combine(_dir, "src")] })
        {
            _requests.Seen.Clear();
            var exit = await CliAsync(["solution", "build", definition, .. args, "--profile", "org"]);
            (exit is 0 or 9).Should().BeTrue($"{string.Join(' ', args)}: exit {exit}: {_err}");
            var seen = _requests.Seen.ToList();
            seen.Should().NotBeEmpty("the organization is read");
            seen.Where(r => r.Method != HttpMethod.Get && !r.Path.Contains("ExportSolution", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty($"build {string.Join(' ', args)} only reads (GET) and exports (ExportSolution)");
        }
        Store.GetEntity("ac_visit").Should().BeNull("nothing was imported");
        Store.GetEntity("account")!.Attributes!.Any(a => a.LogicalName == "ac_segment").Should().BeFalse();
    }
}
