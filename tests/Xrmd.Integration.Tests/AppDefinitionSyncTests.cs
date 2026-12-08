using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Cli;
using Xrmd.Core;
using Xrmd.Integration.Tests.Postgres;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Schema.Apps;
using Xrmd.Solution;
using Xrmd.Solution.SourceLayout;
using Xrmd.TestSupport;
using static Xrmd.Integration.Tests.SecurityTestHelper;

namespace Xrmd.Integration.Tests;

/// <summary>X.15c task 4: <c>xrmd solution describe</c> of an app changed in the web admin, then build + import (SQL Server).</summary>
[Collection("app-definition")]
public sealed class AppDefinitionSyncTests(XrmdFixture fx) : AppDefinitionSyncTestsBase(fx);

/// <summary>The same tests on a PostgreSQL host of their own (on both providers' runs).</summary>
[Trait("Category", "Postgres")]
public sealed class AppDefinitionSyncPostgresTests(PostgresFixture fx) : AppDefinitionSyncTestsBase(fx), IClassFixture<PostgresFixture>;

/// <summary>
/// X.15c task 4 (spec §8, "Existing organizations"): an app taken over with <c>describe</c> keeps its ids through build + import (no copies), a
/// part the definition cannot hold stays as it is, and a change to a form of a managed solution lands as an unmanaged layer.
/// </summary>
public abstract class AppDefinitionSyncTestsBase(XrmdFixture fx) : IAsyncLifetime
{
    private const string Publisher = "{ uniqueName: acmeweb, displayName: Acme Web, prefix: aw, optionValuePrefix: 12345 }";

    /// <summary>The app as an agent first built it (case 2), before a person changes it in the web admin.</summary>
    private const string WebYaml = $$"""
        solution: { name: AcmeWeb, displayName: Acme Web, version: 1.0.0.0, publisher: {{Publisher}} }
        tables:
          - name: aw_job
            label: Job
            pluralLabel: Jobs
            ownership: user
            primaryName: { name: aw_name, label: Name, maxLength: 200 }
            columns:
              - { name: aw_due, type: datetime, label: Due }
              - { name: aw_contactid, type: lookup, target: contact, label: Contact }
            forms:
              main: { tabs: [{ label: General, sections: [{ label: Details, columns: 2, fields: [aw_name, aw_due, aw_contactid, ownerid] }] }] }
              quickCreate: { fields: [aw_name, aw_due] }
            views:
              - { name: Open Jobs, columns: [aw_name, aw_due], filter: { statecode: active }, sort: [{ column: aw_due }] }
        roles:
          - name: Job Planner
            privileges: { aw_job: { all: organization } }
        app:
          name: aw_Jobs
          displayName: Jobs
          roles: [Job Planner]
          navigation: [{ area: Work, groups: [{ group: Jobs, items: [aw_job] }] }]
        """;

    private static readonly string[] RoleNames = ["Job Planner", "Job Viewer"];

    private string _dir = "";
    private bool _loggedIn;
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    private IMetadataStore Store => fx.App.Services.GetRequiredService<IMetadataStore>();

    private OrganizationService Admin => ServiceFor(fx, fx.AdminObjectId);

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), "xas", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        await CleanAsync();
        await fx.App.Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
    }

    public async Task DisposeAsync()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (DirectoryNotFoundException) { }
        await CleanAsync();
    }

    private async Task CleanAsync()
    {
        await TestEntities.EnsurePipeAsync(Store);
        await SolutionImportTests.ClearImportAsync(fx);
        await TestEntities.InSessionAsync(fx.ConnectionString, async s =>
        {
            foreach (var table in new[] { "aw_job", "aw_item" })
                if (Store.GetEntity(table) is not null) await Store.DeleteEntityAsync(s, table, default);
        });
        var names = string.Join(", ", RoleNames.Select(n => $"'{n}'"));
        await ExecAsync($"DELETE FROM data.systemuserroles WHERE roleid IN (SELECT roleid FROM data.role WHERE name IN ({names}))");
        await ExecAsync($"DELETE FROM data.roleprivileges WHERE roleid IN (SELECT roleid FROM data.role WHERE name IN ({names}))");
        await ExecAsync($"DELETE FROM data.role WHERE name IN ({names})");
        await ExecAsync("DELETE FROM data.appmoduleroles");
        await ExecAsync("DELETE FROM data.appmodulecomponent");
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    private async Task ExecAsync(string sql)
    {
        await using var conn = await TestProvider.OpenAsync(fx.ConnectionString);
        await using var cmd = TestSql.Command(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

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

    private async Task<List<string>> ColumnAsync(string sql) => (await RowsAsync(sql)).Select(r => Convert.ToString(r[0])!.ToLowerInvariant()).Order(StringComparer.Ordinal).ToList();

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
        var env = new CliEnvironment(_out, _err, new StringReader(""), false, fx.App.Server.CreateHandler(), Path.Combine(_dir, "config"), new NoProcess(), TimeProvider.System)
        {
            GetEnvironmentVariable = name => name == "XRMD_DEV_SIGNING_KEY" ? DevTokenFactory.SigningKey : null,
        };
        return await CliApp.RunAsync(args, env);
    }

    /// <summary>A Web API call as the web admin makes it, in <paramref name="solution"/> (<c>MSCRM.SolutionUniqueName</c>) when given.</summary>
    private async Task<string> WebApiAsync(HttpMethod method, string path, object? body = null, string? solution = null)
    {
        var req = new HttpRequestMessage(method, "/api/data/v9.2/" + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
        if (solution is not null) req.Headers.Add("MSCRM.SolutionUniqueName", solution);
        if (body is not null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var res = await fx.Client.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        res.IsSuccessStatusCode.Should().BeTrue($"{method} {path}: {text}");
        return text;
    }

    private async Task ImportAsync(byte[] zip)
    {
        var job = Guid.NewGuid();
        await Admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = zip, ImportJobId = job });
        var log = (await RowsAsync($"SELECT data FROM data.importjob WHERE importjobid = '{job}'")).Single()[0] as string;
        XElement.Parse(log!).Descendants("result").Where(r => (string?)r.Attribute("result") is "failure")
            .Select(r => r.ToString()).Should().BeEmpty("the import has no failure");
    }

    private async Task<SourceFiles> ExportAsync(string solution) => SolutionUnpacker.Unpack(
        ((ExportSolutionResponse)await Admin.ExecuteAsync(new ExportSolutionRequest { SolutionName = solution })).ExportSolutionFile);

    /// <summary>The depth Global of <c>RolePrivilege</c> (Basic 0, Local 1, Deep 2, Global 3).</summary>
    private const int Global = 3;

    private async Task<Guid> PrivilegeAsync(string name) =>
        Guid.Parse(JsonDocument.Parse(await WebApiAsync(HttpMethod.Get, $"privileges?$select=privilegeid&$filter=name eq '{name}'"))
            .RootElement.GetProperty("value")[0].GetProperty("privilegeid").GetString()!);

    /// <summary>The ids of the solution's forms, views, roles and app modules, and the count of its components, as rows "kind id".</summary>
    private async Task<List<string>> IdsAsync(string solution)
    {
        var solutionId = (await RowsAsync($"SELECT solutionid FROM data.solution WHERE uniquename = '{solution}'")).Single()[0];
        var ids = new List<string>();
        foreach (var (kind, sql) in new[]
        {
            ("form", "SELECT systemformid FROM data.systemform WHERE objecttypecode IN ('aw_job', 'aw_item')"),
            ("view", "SELECT savedqueryid FROM data.savedquery WHERE returnedtypecode IN ('aw_job', 'aw_item')"),
            ("role", "SELECT roleid FROM data.role WHERE name IN ('Job Planner', 'Job Viewer')"),
            ("app", "SELECT appmoduleid FROM data.appmodule"),
            ("sitemap", "SELECT sitemapid FROM data.sitemap"),
            ("component", $"SELECT objectid FROM data.solutioncomponent WHERE solutionid = '{solutionId}'"),
        })
            ids.AddRange((await ColumnAsync(sql)).Select(id => $"{kind} {id}"));
        return ids;
    }

    // ---- describe, build, import: no copies --------------------------------------------------------------------------

    [Fact]
    public async Task Describe_then_import_changes_no_ids_and_makes_no_copies()
    {
        var built = AppYaml.Read(WebYaml);
        await ImportAsync(AppSolutionBuilder.Zip(built));

        // A person changes the app in the web admin: an event handler on the main form, a new view, a new role.
        var mainId = AppIds.Of("aw", "form", "aw_job|main");
        var formxml = JsonDocument.Parse(await WebApiAsync(HttpMethod.Get, $"systemforms({mainId})?$select=formxml")).RootElement.GetProperty("formxml").GetString()!;
        var withHandler = formxml.Replace("<tabs>", """<events><event name="onload" application="false" active="false"><Handlers><Handler functionName="acme.onLoad" libraryName="aw_/job.js" handlerUniqueId="{0c3d5e0a-1111-4a2b-9c3d-000000000001}" enabled="true" parameters="" passExecutionContext="true" /></Handlers></event></events><tabs>""");
        withHandler.Should().NotBe(formxml);
        await WebApiAsync(HttpMethod.Patch, $"systemforms({mainId})", new Dictionary<string, object?> { ["formxml"] = withHandler });
        var lateJobs = Guid.NewGuid();
        await WebApiAsync(HttpMethod.Post, "savedqueries", new Dictionary<string, object?>
        {
            ["savedqueryid"] = lateJobs.ToString(), ["name"] = "Late Jobs", ["returnedtypecode"] = "aw_job", ["querytype"] = 0,
            ["fetchxml"] = """<fetch version="1.0" mapping="logical"><entity name="aw_job"><attribute name="aw_jobid" /><attribute name="aw_name" /><attribute name="aw_due" /><order attribute="aw_due" descending="false" /></entity></fetch>""",
            ["layoutxml"] = """<grid name="resultset" jump="aw_name" select="1" icon="1" preview="1"><row name="result" id="aw_jobid"><cell name="aw_name" width="300" /><cell name="aw_due" width="100" /></row></grid>""",
        }, "AcmeWeb");
        var viewer = Guid.NewGuid();
        var root = await RootBusinessUnitAsync(fx);
        await WebApiAsync(HttpMethod.Post, "roles", new Dictionary<string, object?>
        {
            ["roleid"] = viewer.ToString(), ["name"] = "Job Viewer", ["businessunitid@odata.bind"] = $"/businessunits({root})",
        }, "AcmeWeb");
        await Admin.ExecuteAsync(new AddPrivilegesRoleRequest
        {
            RoleId = viewer,
            Privileges =
            [
                new RolePrivilege(Global, await PrivilegeAsync("prvReadaw_job")),
                new RolePrivilege(Global, await PrivilegeAsync("prvReadSystemUser")),
                new RolePrivilege(Global, await PrivilegeAsync("prvReadAppModule")),
            ],
        });

        var before = await IdsAsync("AcmeWeb");
        var exportBefore = await ExportAsync("AcmeWeb");
        var keptForm = exportBefore.Keys.Single(k => k.StartsWith("Entities/aw_job/FormXml/main/", StringComparison.Ordinal));

        var file = Path.Combine(_dir, "app.yaml");
        (await CliAsync("-o", "json", "--profile", "org", "solution", "describe", "AcmeWeb", "--out", file)).Should().Be(0, _err.ToString());
        var result = JsonDocument.Parse(_out.ToString()).RootElement;
        var kept = result.GetProperty("kept").EnumerateArray().ToDictionary(k => k.GetProperty("component").GetString()!, k => k.GetProperty("reason").GetString()!);
        kept.Keys.Should().Contain(["form:aw_job|main", "view:aw_job|late jobs"]);
        result.GetProperty("rewritten").GetArrayLength().Should().Be(0);
        var described = AppYaml.Read(File.ReadAllText(file));
        described.Ui["aw_job"].Main.Should().BeNull();
        described.Ui["aw_job"].QuickCreate!.Id.Should().Be(AppIds.Of("aw", "form", "aw_job|quick"));
        described.Ui["aw_job"].Views.Select(v => (v.Name, v.Id)).Should().Equal(("Open Jobs", AppIds.Of("aw", "view", "aw_job|open jobs")));
        described.Roles.Select(r => (r.Name, r.Id)).Should().BeEquivalentTo([("Job Planner", (Guid?)AppIds.Of("aw", "role", "Job Planner")), ("Job Viewer", (Guid?)viewer)]);

        var zip = Path.Combine(_dir, "app.zip");
        (await CliAsync("--profile", "org", "solution", "build", file, "--out", zip)).Should().Be(0, _err.ToString());
        await ImportAsync(File.ReadAllBytes(zip));

        (await IdsAsync("AcmeWeb")).Should().Equal(before, "the import updated every component in place: same ids, no copies");
        var exportAfter = await ExportAsync("AcmeWeb");
        Encoding.UTF8.GetString(exportAfter[keptForm]).Should().Be(Encoding.UTF8.GetString(exportBefore[keptForm]), "the kept form is left as it is");
        JsonDocument.Parse(await WebApiAsync(HttpMethod.Get, $"systemforms({mainId})?$select=formxml")).RootElement.GetProperty("formxml").GetString().Should().Be(withHandler);
        // Building the described definition again against the organization shows no difference: what it holds is what the organization has.
        (await CliAsync("--profile", "org", "solution", "build", file, "--diff")).Should().Be(ExitCodes.Differences, "the kept form and view are listed as not defined");
        _out.ToString().Split('\n').Where(l => l.StartsWith('+') || l.StartsWith('~')).Should().BeEmpty(_out.ToString());
    }

    // ---- an app made through the web admin ---------------------------------------------------------------------------------

    /// <summary>The table as the web admin's table designer makes it (the <c>EntityDefinitions</c> path, <c>xrmd apply</c>), in the solution.</summary>
    private const string TakeSchema = """
        publisher: aw
        solution: AcmeTake
        tables:
          - name: aw_job
            label: Job
            pluralLabel: Jobs
            ownership: user
            primaryName: { name: aw_name, label: Name, maxLength: 200 }
            columns:
              - { name: aw_due, type: datetime, label: Due }
              - { name: aw_count, type: int, label: Count }
              - { name: aw_contactid, type: lookup, target: contact, label: Contact }
        """;

    /// <summary>
    /// The shape the web admin's designers write a form and a view of <c>aw_job</c> in: what the build writes for them (the probe of the
    /// ledger, "Task 4 probe"); built here from a definition only to read the form and view XML off it, never imported.
    /// </summary>
    private const string ShapeYaml = $$"""
        solution: { name: AcmeShape, displayName: Acme Shape, version: 1.0.0.0, publisher: {{Publisher}} }
        tables:
          - name: aw_job
            existing: true
            forms:
              main: { tabs: [{ label: General, sections: [{ label: Details, columns: 2, fields: [aw_name, aw_due, ownerid] }] }] }
            views:
              - { name: Late Jobs, columns: [aw_name, aw_due], sort: [{ column: aw_due }] }
        app:
          name: aw_Shape
          displayName: Shape
          navigation: [{ area: Work, groups: [{ group: Jobs, items: [aw_job] }] }]
        """;

    /// <summary>An app of <c>aw_job</c> only: app modules are made by a solution import in xrmverse (<c>AppModuleSchema.ImportOnly</c>), never by a request.</summary>
    private const string TakeAppYaml = $$"""
        solution: { name: AcmeTakeApp, displayName: Acme Take App, version: 1.0.0.0, publisher: {{Publisher}} }
        tables:
          - { name: aw_job, existing: true }
        app:
          name: aw_Take
          displayName: Jobs
          navigation: [{ area: Work, groups: [{ group: Jobs, items: [aw_job] }] }]
        """;

    private async Task<string> RootBehaviorAsync(string solution) => Convert.ToString((await RowsAsync(
        $"SELECT sc.rootcomponentbehavior FROM data.solutioncomponent sc JOIN data.solution s ON s.solutionid = sc.solutionid " +
        $"WHERE s.uniquename = '{solution}' AND sc.componenttype = 1 AND sc.objectid = '{Store.GetEntity("aw_job")!.MetadataId}'")).Single()[0])!;

    [Fact]
    public async Task Describe_takes_over_an_app_made_entirely_through_the_web_api()
    {
        // A publisher and a solution, then the table with the table designer's path, into the solution (root component behavior 0).
        if ((await RowsAsync("SELECT 1 FROM data.publisher WHERE uniquename = 'acmeweb'")).Count == 0)
            (await CliAsync("--profile", "org", "publisher", "create", "--unique-name", "acmeweb", "--friendly-name", "Acme Web", "--prefix", "aw",
                "--option-value-prefix", "12345")).Should().Be(0, _err.ToString());
        (await CliAsync("--profile", "org", "solution", "create", "AcmeTake", "--publisher", "acmeweb", "--display-name", "Acme Take", "--version", "1.0.0.0"))
            .Should().Be(0, _err.ToString());
        var schema = Path.Combine(_dir, "schema.yaml");
        File.WriteAllText(schema, TakeSchema);
        (await CliAsync("--profile", "org", "apply", schema)).Should().Be(0, _err.ToString());
        (await RootBehaviorAsync("AcmeTake")).Should().Be("0");

        // The app: imported in a solution of its own (the only way xrmverse makes an app module), then added to AcmeTake as the web admin does.
        var appFile = Path.Combine(_dir, "take-app.yaml");
        File.WriteAllText(appFile, TakeAppYaml);
        var appZip = Path.Combine(_dir, "take-app.zip");
        (await CliAsync("--profile", "org", "solution", "build", appFile, "--out", appZip)).Should().Be(0, _err.ToString());
        await ImportAsync(File.ReadAllBytes(appZip));
        var appModule = Guid.Parse(Convert.ToString((await RowsAsync("SELECT appmoduleid FROM data.appmodule WHERE uniquename = 'aw_Take'")).Single()[0])!);
        var siteMap = Guid.Parse(Convert.ToString((await RowsAsync("SELECT sitemapid FROM data.sitemap WHERE sitemapnameunique = 'aw_Take'")).Single()[0])!);
        await Admin.ExecuteAsync(new AddSolutionComponentRequest { ComponentId = appModule, ComponentType = 80, SolutionUniqueName = "AcmeTake", AddRequiredComponents = false });
        await Admin.ExecuteAsync(new AddSolutionComponentRequest { ComponentId = siteMap, ComponentType = 62, SolutionUniqueName = "AcmeTake", AddRequiredComponents = false });

        // A main form, a public view and a role through the Web API, in the solution, in the shape the designers write.
        var shapeFile = Path.Combine(_dir, "shape.yaml");
        File.WriteAllText(shapeFile, ShapeYaml);
        var shapeZip = Path.Combine(_dir, "shape.zip");
        (await CliAsync("--profile", "org", "solution", "build", shapeFile, "--out", shapeZip)).Should().Be(0, _err.ToString());
        var shape = Entry(File.ReadAllBytes(shapeZip), "customizations.xml").Root!.Element("Entities")!.Element("Entity")!;
        var form = shape.Element("FormXml")!.Element("forms")!.Element("systemform")!.Element("form")!;
        var view = shape.Element("SavedQueries")!.Descendants("savedquery").Single();
        // The form shows the columns made by apply with their real labels, as the form designer writes them (not their logical names).
        string? CellLabel(string column) => form.Descendants("cell").SingleOrDefault(c => (string?)c.Element("control")?.Attribute("datafieldname") == column)
            ?.Element("labels")?.Element("label")?.Attribute("description")?.Value;
        CellLabel("aw_name").Should().Be("Name");
        CellLabel("aw_due").Should().Be("Due");
        var formId = Guid.NewGuid();
        await WebApiAsync(HttpMethod.Post, "systemforms", new Dictionary<string, object?>
        {
            ["systemformid"] = formId.ToString(), ["name"] = "Job", ["objecttypecode"] = "aw_job", ["type"] = 2,
            ["formxml"] = form.ToString(SaveOptions.DisableFormatting),
        }, "AcmeTake");
        var viewId = Guid.NewGuid();
        await WebApiAsync(HttpMethod.Post, "savedqueries", new Dictionary<string, object?>
        {
            // isdefault as the view designer sends it; isquickfindquery cannot be sent (the Web API has no such property).
            ["savedqueryid"] = viewId.ToString(), ["name"] = "Late Jobs", ["returnedtypecode"] = "aw_job", ["querytype"] = 0, ["isdefault"] = false,
            ["fetchxml"] = view.Element("fetchxml")!.Elements().Single().ToString(SaveOptions.DisableFormatting),
            ["layoutxml"] = view.Element("layoutxml")!.Elements().Single().ToString(SaveOptions.DisableFormatting),
        }, "AcmeTake");
        var viewer = Guid.NewGuid();
        await WebApiAsync(HttpMethod.Post, "roles", new Dictionary<string, object?>
        {
            ["roleid"] = viewer.ToString(), ["name"] = "Job Viewer", ["businessunitid@odata.bind"] = $"/businessunits({await RootBusinessUnitAsync(fx)})",
        }, "AcmeTake");
        await Admin.ExecuteAsync(new AddPrivilegesRoleRequest
        {
            RoleId = viewer,
            Privileges =
            [
                new RolePrivilege(Global, await PrivilegeAsync("prvReadaw_job")),
                new RolePrivilege(Global, await PrivilegeAsync("prvReadSystemUser")),
                new RolePrivilege(Global, await PrivilegeAsync("prvReadAppModule")),
            ],
        });

        var before = await IdsAsync("AcmeTake");
        var exportBefore = await ExportAsync("AcmeTake");
        var tableBefore = Encoding.UTF8.GetString(exportBefore["Entities/aw_job/Entity.xml"]);

        // Describe: the table as existing (its settings and columns never come back whole), the form, the view, the role and the app with their ids.
        var file = Path.Combine(_dir, "app.yaml");
        (await CliAsync("-o", "json", "--profile", "org", "solution", "describe", "AcmeTake", "--out", file)).Should().Be(0, _err.ToString());
        var result = JsonDocument.Parse(_out.ToString()).RootElement;
        var kept = result.GetProperty("kept").EnumerateArray().ToDictionary(k => k.GetProperty("component").GetString()!, k => k.GetProperty("reason").GetString()!);
        kept.Should().ContainKey("table:aw_job").WhoseValue.Should().StartWith("described as `existing: true`");
        // The columns made with the table designer do not come back either: left out, the organization's (the import never touches them).
        kept.Keys.Should().Contain(["column:aw_job.aw_due", "column:aw_job.aw_count", "column:aw_job.aw_contactid", "column:aw_job.aw_name"]);
        kept["column:aw_job.aw_due"].Should().Contain("the import leaves it as it is");
        kept.Keys.Should().NotContain(k => k.StartsWith("form:", StringComparison.Ordinal) || k.StartsWith("view:", StringComparison.Ordinal)
            || k.StartsWith("role:", StringComparison.Ordinal) || k.StartsWith("app:", StringComparison.Ordinal) || k.StartsWith("sitemap:", StringComparison.Ordinal),
            string.Join("\n", kept.Select(k => $"{k.Key}: {k.Value}")));
        var yaml = File.ReadAllText(file);
        var described = AppYaml.Read(yaml);
        described.ExistingTables.Should().Equal("aw_job");
        described.Ui["aw_job"].Main!.Id.Should().Be(formId);
        described.Ui["aw_job"].Views.Select(v => (v.Name, v.Id)).Should().Equal(("Late Jobs", (Guid?)viewId));
        described.Roles.Select(r => (r.Name, r.Id)).Should().Equal(("Job Viewer", (Guid?)viewer));
        described.App.Name.Should().Be("aw_Take");

        // Build + import: no copies, the table's labels and columns untouched, the solution still holds it whole.
        var zip = Path.Combine(_dir, "app.zip");
        (await CliAsync("--profile", "org", "solution", "build", file, "--out", zip)).Should().Be(0, _err.ToString());
        XDocument.Load(new ZipArchive(new MemoryStream(File.ReadAllBytes(zip))).GetEntry("solution.xml")!.Open()).Descendants("RootComponent")
            .Single(r => (string?)r.Attribute("schemaName") == "aw_job").Attribute("behavior")!.Value.Should().Be("0");
        await ImportAsync(File.ReadAllBytes(zip));

        (await IdsAsync("AcmeTake")).Should().Equal(before, "the import updated every component in place: same ids, no copies");
        (await RootBehaviorAsync("AcmeTake")).Should().Be("0", "the solution still holds the whole table");
        var exportAfter = await ExportAsync("AcmeTake");
        Encoding.UTF8.GetString(exportAfter["Entities/aw_job/Entity.xml"]).Should().Be(tableBefore, "the import leaves the table's labels, settings and columns as they are");
        XDocument.Parse(Encoding.UTF8.GetString(exportAfter["Other/Solution.xml"]).TrimStart('\uFEFF')).Descendants("RootComponent")
            .Single(r => (string?)r.Attribute("type") == "1" && (string?)r.Attribute("schemaName") == "aw_job").Attribute("behavior")?.Value.Should().BeOneOf(new string?[] { null, "0" }!);

        // Describe again: the same definition.
        (await CliAsync("--profile", "org", "solution", "describe", "AcmeTake")).Should().Be(0, _err.ToString());
        _out.ToString().Should().Be(yaml);
    }

    // ---- a form of a managed solution ----------------------------------------------------------------------------------

    private const string BaseYaml = $$"""
        solution: { name: AcmeBase, displayName: Acme Base, version: 1.0.0.0, publisher: {{Publisher}} }
        tables:
          - name: aw_item
            label: Item
            pluralLabel: Items
            ownership: user
            primaryName: { name: aw_name, label: Name }
            columns:
              - { name: aw_code, type: string, label: Code }
        app:
          name: aw_Base
          displayName: Base
          navigation: [{ area: Work, groups: [{ group: Items, items: [aw_item] }] }]
        """;

    private const string LayerYaml = $$"""
        solution: { name: AcmeLayer, displayName: Acme Layer, version: 1.0.0.0, publisher: {{Publisher}} }
        tables:
          - name: aw_item
            existing: true
            forms:
              main: { tabs: [{ label: General, sections: [{ label: Details, fields: [aw_name, aw_code] }] }] }
        app:
          name: aw_Layer
          displayName: Layer
          navigation: [{ area: Work, groups: [{ group: Items, items: [aw_item] }] }]
        """;

    /// <summary>
    /// The managed base: the build of <see cref="BaseYaml"/> holding, as its main form of <c>aw_item</c>, the form an unmanaged solution
    /// that extends the table writes (the shape a definition with <c>existing: true</c> holds), marked managed.
    /// </summary>
    private static byte[] ManagedBase()
    {
        var item = new OrgTable("aw_item", "aw_item", "Item", "Items", null, "UserOwned", "aw_itemid", "aw_name", "aw_items", false,
            new Dictionary<string, OrgColumn>(StringComparer.OrdinalIgnoreCase)
            {
                // The display names the import of the base gives the columns: the build labels the form's cells with them.
                ["aw_name"] = new("aw_name", "aw_name", "String", [], "Name"), ["aw_code"] = new("aw_code", "aw_code", "String", [], "Code"),
            }, [], []);
        var layer = AppSolutionBuilder.Zip(AppResolver.Resolve(AppYaml.Read(LayerYaml),
            new OrgSnapshot(new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase) { ["aw_item"] = item }, [], null)));
        var form = Entry(layer, "customizations.xml").Root!.Element("Entities")!.Element("Entity")!.Element("FormXml")!;
        var base_ = AppSolutionBuilder.Zip(AppYaml.Read(BaseYaml));
        var customizations = Entry(base_, "customizations.xml");
        customizations.Root!.Element("Entities")!.Element("Entity")!.Element("EntityInfo")!.AddAfterSelf(form);
        var solution = Entry(base_, "solution.xml");
        solution.Root!.Element("SolutionManifest")!.Element("Managed")!.Value = "1";
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, document) in new[] { ("[Content_Types].xml", Entry(base_, "[Content_Types].xml")), ("solution.xml", solution), ("customizations.xml", customizations) })
            {
                using var stream = zip.CreateEntry(name).Open();
                document.Save(stream);
            }
        }
        return output.ToArray();
    }

    private static XDocument Entry(byte[] zip, string name)
    {
        using var archive = new ZipArchive(new MemoryStream(zip));
        using var stream = archive.GetEntry(name)!.Open();
        return XDocument.Load(stream);
    }

    [Fact]
    public async Task Change_to_a_managed_form_lands_as_an_unmanaged_layer()
    {
        await ImportAsync(ManagedBase());
        var formId = AppIds.Of("aw", "form", "aw_item|main");
        // The unmanaged solution that layers on the managed app: its own app, and the managed form added to it.
        var layerFile = Path.Combine(_dir, "layer-start.yaml");
        File.WriteAllText(layerFile, Regex.Replace(LayerYaml, @"\n    forms:\n.*\n", "\n"));
        var layerZip = Path.Combine(_dir, "layer-start.zip");
        (await CliAsync("--profile", "org", "solution", "build", layerFile, "--out", layerZip)).Should().Be(0, _err.ToString());
        await ImportAsync(File.ReadAllBytes(layerZip));
        await Admin.ExecuteAsync(new AddSolutionComponentRequest { ComponentId = formId, ComponentType = 60, SolutionUniqueName = "AcmeLayer", AddRequiredComponents = false });
        var baseId = (await RowsAsync("SELECT solutionid FROM data.solution WHERE uniquename = 'AcmeBase'")).Single()[0];
        const string ManagedLayer = "SELECT payload FROM meta.component_layer WHERE component_type = 60 AND object_id = '{0}' AND solution_id = '{1}'";
        var managedBefore = (await RowsAsync(string.Format(ManagedLayer, formId, baseId))).Single()[0];

        var file = Path.Combine(_dir, "app.yaml");
        (await CliAsync("--profile", "org", "solution", "describe", "AcmeBase")).Should().Be(ExitCodes.Usage, "a managed solution is not described");
        _err.ToString().Should().Contain("'AcmeBase' is managed: describe the unmanaged solution that layers on it");
        (await CliAsync("--profile", "org", "solution", "describe", "AcmeLayer", "--out", file)).Should().Be(0, _err.ToString());
        var described = AppYaml.Read(File.ReadAllText(file));
        described.ExistingTables.Should().Equal("aw_item");
        described.Ui["aw_item"].Main!.Id.Should().Be(formId, _err.ToString());

        File.WriteAllText(file, File.ReadAllText(file).Replace("label: General", "label: Overview"));
        var zip = Path.Combine(_dir, "layer.zip");
        (await CliAsync("--profile", "org", "solution", "build", file, "--out", zip)).Should().Be(0, _err.ToString());
        await ImportAsync(File.ReadAllBytes(zip));

        (await CliAsync("-o", "json", "--profile", "org", "solution", "layers", "--type", "systemform", "--id", formId.ToString())).Should().Be(0, _err.ToString());
        var layers = JsonDocument.Parse(_out.ToString()).RootElement.EnumerateArray().Select(l => (l.GetProperty("solution").GetString(), l.GetProperty("kind").GetString())).ToList();
        layers.Should().HaveCount(2, _out.ToString());
        // The unmanaged layer is the Active layer, as in Dataverse, on top of the managed one.
        layers[0].Should().Be(("Active", "active"), _out.ToString());
        layers[1].Should().Be(("AcmeBase", "managed"), _out.ToString());
        (await RowsAsync(string.Format(ManagedLayer, formId, baseId))).Single()[0].Should().Be(managedBefore, "the managed solution's form is unchanged");
        ((string)(await RowsAsync($"SELECT formxml FROM data.systemform WHERE systemformid = '{formId}'")).Single()[0]!).Should().Contain("Overview");
    }

    // ---- build --import, app.lock and drift -----------------------------------------------------------------------------

    [Fact]
    public async Task Import_refuses_a_view_changed_in_the_web_admin_unless_overwrite()
    {
        var file = Path.Combine(_dir, "app.yaml");
        File.WriteAllText(file, WebYaml);
        (await CliAsync("--profile", "org", "solution", "build", file, "--import")).Should().Be(0, _err.ToString());
        var lockPath = Path.Combine(_dir, "app.lock");
        var lockFile = AppLock.Read(File.ReadAllText(lockPath));
        lockFile.Solution.Should().Be("AcmeWeb");
        lockFile.OrganizationId.Should().NotBe(Guid.Empty, "the lock records WhoAmI's OrganizationId");
        lockFile.Components.Keys.Should().Contain("view:aw_job|open jobs");
        (await CliAsync("--profile", "org", "solution", "build", file, "--diff")).Should().Be(0, "right after the import nothing differs: " + _out + _err);
        var before = await IdsAsync("AcmeWeb");

        // The view designer saves a change to the view.
        var viewId = AppIds.Of("aw", "view", "aw_job|open jobs");
        await WebApiAsync(HttpMethod.Patch, $"savedqueries({viewId})", new Dictionary<string, object?>
        {
            ["fetchxml"] = """<fetch version="1.0" mapping="logical"><entity name="aw_job"><attribute name="aw_jobid" /><attribute name="aw_name" /><attribute name="aw_due" /><order attribute="aw_due" descending="true" /><filter type="and"><condition attribute="statecode" operator="eq" value="0" /></filter></entity></fetch>""",
        });

        (await CliAsync("--profile", "org", "solution", "build", file, "--diff")).Should().Be(ExitCodes.Differences);
        _out.ToString().Split('\n').Should().Contain(l => l.StartsWith("!  ", StringComparison.Ordinal) && l.Contains("view") && l.Contains("aw_job|open jobs"), _out.ToString());

        var lockText = File.ReadAllText(lockPath);
        (await CliAsync("--profile", "org", "solution", "build", file, "--import")).Should().Be(ExitCodes.Differences, _err.ToString());
        _err.ToString().Should().Contain("view aw_job|open jobs").And.Contain("--overwrite");
        File.ReadAllText(lockPath).Should().Be(lockText);

        (await CliAsync("--profile", "org", "solution", "build", file, "--import", "--overwrite")).Should().Be(0, _err.ToString());
        (await CliAsync("--profile", "org", "solution", "build", file, "--diff")).Should().Be(0, _out.ToString() + _err);
        (await IdsAsync("AcmeWeb")).Should().Equal(before, "no copies");
    }

    // ---- describe --sync ----------------------------------------------------------------------------------------------------

    /// <summary>The app imported with <c>build --import</c> (app.yaml and app.lock in the test folder); the path of app.yaml.</summary>
    private async Task<string> ImportedAsync()
    {
        var file = Path.Combine(_dir, "app.yaml");
        File.WriteAllText(file, WebYaml);
        (await CliAsync("--profile", "org", "solution", "build", file, "--import")).Should().Be(0, _err.ToString());
        return file;
    }

    /// <summary>A person adds "Created On" to the job's main form in the form designer, which saves the form XML.</summary>
    private async Task AddCreatedOnToTheMainFormAsync()
    {
        var edited = AppYaml.Read(WebYaml.Replace("fields: [aw_name, aw_due, aw_contactid, ownerid]", "fields: [aw_name, aw_due, aw_contactid, ownerid, createdon]"));
        var folder = AppSolutionBuilder.Folder(edited);
        var path = folder.Keys.Single(k => k.StartsWith("Entities/aw_job/FormXml/main/", StringComparison.Ordinal));
        var formxml = XDocument.Parse(Encoding.UTF8.GetString(folder[path]).TrimStart('\uFEFF')).Root!.Element("systemform")!.Element("form")!.ToString(SaveOptions.DisableFormatting);
        await WebApiAsync(HttpMethod.Patch, $"systemforms({AppIds.Of("aw", "form", "aw_job|main")})", new Dictionary<string, object?> { ["formxml"] = formxml });
    }

    [Fact]
    public async Task Form_edited_in_the_web_admin_is_pulled()
    {
        var file = await ImportedAsync();
        var lockPath = Path.Combine(_dir, "app.lock");
        var lockBefore = AppLock.Read(File.ReadAllText(lockPath));
        await AddCreatedOnToTheMainFormAsync();

        (await CliAsync("--profile", "org", "solution", "describe", "AcmeWeb", "--sync", file)).Should().Be(0, _out.ToString() + _err);

        _out.ToString().Should().Contain("pulled form:aw_job|main").And.Contain("comments are not kept");
        _out.ToString().Should().NotContain("conflict").And.NotContain("pushed");
        var synced = AppYaml.Read(File.ReadAllText(file));
        synced.Ui["aw_job"].Main!.Tabs[0].Sections[0].Fields.Should().Equal("aw_name", "aw_due", "aw_contactid", "ownerid", "createdon");
        synced.Ui["aw_job"].Main!.Id.Should().Be(AppIds.Of("aw", "form", "aw_job|main"));
        var lockAfter = AppLock.Read(File.ReadAllText(lockPath));
        lockAfter.Components["form:aw_job|main"].Should().NotBe(lockBefore.Components["form:aw_job|main"]);
        lockAfter.Components.Keys.Should().BeEquivalentTo(lockBefore.Components.Keys);

        // In step on every side: the build shows no difference, and a second sync has nothing to do.
        (await CliAsync("--profile", "org", "solution", "build", file, "--diff")).Should().Be(0, _out.ToString() + _err);
        var yaml = File.ReadAllText(file);
        (await CliAsync("--profile", "org", "solution", "describe", "AcmeWeb", "--sync", file)).Should().Be(0, _out.ToString() + _err);
        _out.ToString().Should().NotContain("pulled").And.Contain("Nothing to write");
        File.ReadAllText(file).Should().Be(yaml);
    }

    [Fact]
    public async Task View_changed_on_both_sides_is_a_conflict_and_nothing_is_written()
    {
        var file = await ImportedAsync();
        var lockPath = Path.Combine(_dir, "app.lock");
        // The view designer saves a change to the view, and the agent changes the same view in app.yaml.
        await WebApiAsync(HttpMethod.Patch, $"savedqueries({AppIds.Of("aw", "view", "aw_job|open jobs")})", new Dictionary<string, object?>
        {
            ["fetchxml"] = """<fetch version="1.0" mapping="logical"><entity name="aw_job"><attribute name="aw_jobid" /><attribute name="aw_name" /><attribute name="aw_due" /><order attribute="aw_due" descending="true" /><filter type="and"><condition attribute="statecode" operator="eq" value="0" /></filter></entity></fetch>""",
        });
        File.WriteAllText(file, "# the agent's change\n" + WebYaml.Replace("columns: [aw_name, aw_due], filter", "columns: [aw_name, aw_due, aw_contactid], filter"));
        var yaml = File.ReadAllBytes(file);
        var lockText = File.ReadAllBytes(lockPath);
        var exportBefore = await ExportAsync("AcmeWeb");

        (await CliAsync("-o", "json", "--profile", "org", "solution", "describe", "AcmeWeb", "--sync", file)).Should().Be(ExitCodes.Differences, _out.ToString() + _err);

        var result = JsonDocument.Parse(_out.ToString()).RootElement;
        result.GetProperty("written").GetBoolean().Should().BeFalse();
        var changes = result.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("action").GetString() != "inStep")
            .Select(i => (i.GetProperty("component").GetString(), i.GetProperty("action").GetString())).ToList();
        changes.Should().Equal(("view:aw_job|open jobs", "conflict"));
        File.ReadAllBytes(file).Should().Equal(yaml, "app.yaml is byte-identical");
        File.ReadAllBytes(lockPath).Should().Equal(lockText, "app.lock is byte-identical");
        var exportAfter = await ExportAsync("AcmeWeb");
        exportAfter.Keys.Should().BeEquivalentTo(exportBefore.Keys);
        foreach (var path in exportBefore.Keys)
            Encoding.UTF8.GetString(exportAfter[path]).Should().Be(Encoding.UTF8.GetString(exportBefore[path]), $"{path} is unchanged in the organization");
    }

    [Fact]
    public async Task View_deleted_only_in_app_yaml_stays_a_push_after_the_import()
    {
        var file = await ImportedAsync();
        const string OpenJobs = "    views:\n      - { name: Open Jobs, columns: [aw_name, aw_due], filter: { statecode: active }, sort: [{ column: aw_due }] }\n";
        WebYaml.Should().Contain(OpenJobs);
        File.WriteAllText(file, WebYaml.Replace(OpenJobs, ""));
        (await CliAsync("--profile", "org", "solution", "build", file, "--import")).Should().Be(0, _err.ToString());
        AppLock.Read(File.ReadAllText(Path.Combine(_dir, "app.lock"))).Components.Keys.Should().Contain("view:aw_job|open jobs", "an import never deletes the view, so the lock keeps it");
        (await RowsAsync("SELECT savedqueryid FROM data.savedquery WHERE returnedtypecode = 'aw_job' AND name = 'Open Jobs'")).Should().ContainSingle();
        var yaml = File.ReadAllBytes(file);

        (await CliAsync("--profile", "org", "solution", "describe", "AcmeWeb", "--sync", file)).Should().Be(0, _out.ToString() + _err);

        _out.ToString().Should().Contain("pushed view:aw_job|open jobs").And.NotContain("pulled");
        File.ReadAllBytes(file).Should().Equal(yaml, "the view is not pulled back into app.yaml");
    }

    [Fact]
    public async Task Dry_run_writes_nothing()
    {
        var file = await ImportedAsync();
        var lockPath = Path.Combine(_dir, "app.lock");
        var yaml = File.ReadAllBytes(file);
        var lockText = File.ReadAllBytes(lockPath);
        await AddCreatedOnToTheMainFormAsync();

        (await CliAsync("--profile", "org", "solution", "describe", "AcmeWeb", "--sync", file, "--dry-run")).Should().Be(0, _out.ToString() + _err);

        _out.ToString().Should().Contain("pulled form:aw_job|main").And.Contain("dry run");
        File.ReadAllBytes(file).Should().Equal(yaml);
        File.ReadAllBytes(lockPath).Should().Equal(lockText);
    }
}
