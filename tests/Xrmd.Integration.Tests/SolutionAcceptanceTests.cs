using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xrmd.Abstractions;
using Xrmd.Metadata;
using Xrmd.Solution;
using Xrmd.TestSupport;
using Xunit.Abstractions;

namespace Xrmd.Integration.Tests;

/// <summary>
/// Plan 5 acceptance (criterion B): the hand-written fixture solution imported through the Web API of a real Kestrel host (the
/// <c>ImportSolution</c> message), its plug-ins firing on records created and updated through the Web API, its N:N queried, the
/// asynchronous import polled to completion and the export round-tripped; and solution files over Kestrel's default request body
/// limit (S.2r1, Decision 4: the Web API is the client).
/// </summary>
/// <remarks>Binds Kestrel to 127.0.0.1:80; skip with <c>dotnet test --filter Category!=Acceptance</c>.</remarks>
[Collection("kestrel-host")]
[Trait("Category", "Acceptance")]
public sealed class SolutionAcceptanceTests(KestrelHostFixture fx, ITestOutputHelper output) : IAsyncLifetime
{
    private const string Fixture = SolutionFixtureZip.FixtureName;
    private const string AssemblyEntry = "PluginAssemblies/XrmdTestPlugins-6B1C3F4E-1A2B-4C3D-8E9F-0A1B2C3D4E10/XrmdTestPlugins.dll";

    public async Task InitializeAsync()
    {
        fx.DrainRequestLog();
        // The fixture's post-operation Update step writes pb_pipelog records; its steps resolve against the message catalog.
        await TestEntities.EnsurePipeAsync(fx.App.Services.GetRequiredService<IMetadataStore>());
        await fx.App.Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
        await ClearAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (var line in fx.DrainRequestLog()) output.WriteLine(line);
        await ClearAsync();
    }

    private async Task ClearAsync()
    {
        await SolutionImportTests.ClearImportAsync(fx.App.Services, fx.ConnectionString);
        await using var conn = await TestProvider.OpenAsync(fx.ConnectionString);
        await using var cmd = TestSql.Command("DELETE FROM data.asyncoperation WHERE operationtype = 203", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static Dictionary<string, byte[]> Entries(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        return archive.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var stream = e.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        });
    }

    private static string Normalized(byte[] xml) => XmlNormalizer.Normalize(XDocument.Load(new MemoryStream(xml)));

    /// <summary>Sends one request to the Web API with every annotation; an answer that is not 2xx fails the test with its body.</summary>
    private static async Task<JsonObject?> SendAsync(HttpClient http, HttpMethod method, string path, JsonNode? body = null,
        string? solution = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        request.Headers.Add("Prefer", "odata.include-annotations=\"*\"");
        if (solution is not null) request.Headers.Add("MSCRM.SolutionUniqueName", solution);
        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue("{0} {1} answers {2}: {3}", method, path, (int)response.StatusCode, text);
        if (response.Headers.TryGetValues("OData-EntityId", out var location) && text.Length == 0)
        {
            var id = location.Single();
            return new JsonObject { ["id"] = id[(id.LastIndexOf('(') + 1)..^1] };
        }
        return text.Length == 0 ? null : JsonNode.Parse(text)!.AsObject();
    }

    private static async Task<Guid> CreateAsync(HttpClient http, string set, JsonObject body) =>
        Guid.Parse((await SendAsync(http, HttpMethod.Post, set, body))!["id"]!.GetValue<string>());

    private static async Task<JsonObject> GetAsync(HttpClient http, string path) => (await SendAsync(http, HttpMethod.Get, path))!;

    private static async Task<List<JsonObject>> RowsAsync(HttpClient http, string path) =>
        (await GetAsync(http, path))["value"]!.AsArray().Select(r => r!.AsObject()).ToList();

    /// <summary>The entity set name of <paramref name="logicalName"/>, from its definition.</summary>
    private static async Task<string> SetAsync(HttpClient http, string logicalName) =>
        (await GetAsync(http, $"EntityDefinitions(LogicalName='{logicalName}')?$select=EntitySetName"))["EntitySetName"]!.GetValue<string>();

    private static async Task ImportAsync(HttpClient http, byte[] zip, Guid? importJobId = null) =>
        await SendAsync(http, HttpMethod.Post, "ImportSolution", new JsonObject
        {
            ["CustomizationFile"] = Convert.ToBase64String(zip), ["ImportJobId"] = (importJobId ?? Guid.NewGuid()).ToString(),
        });

    private static async Task<byte[]> ExportAsync(HttpClient http, string solution) =>
        Convert.FromBase64String((await SendAsync(http, HttpMethod.Post, "ExportSolution",
            new JsonObject { ["SolutionName"] = solution, ["Managed"] = false }))!["ExportSolutionFile"]!.GetValue<string>());

    [Fact]
    public async Task Criterion_B_import_then_plugins_fire_through_the_Web_API()
    {
        using var http = WebApi();
        var fixtureZip = SolutionFixtureZip.Build();

        // 1. ImportSolution: the fixture's tables, N:N, option set, role, plug-in assembly and steps.
        var importJobId = Guid.NewGuid();
        await ImportAsync(http, fixtureZip, importJobId);
        var job = await GetAsync(http, $"importjobs({importJobId})?$select=solutionname,progress,completedon");
        job["solutionname"]!.GetValue<string>().Should().Be(Fixture);
        job["progress"]!.GetValue<double>().Should().Be(100);
        job["completedon"].Should().NotBeNull();
        var projects = await SetAsync(http, "xv_project");
        var tags = await SetAsync(http, "xv_tag");

        // 2. Create: the imported pre-operation Create step sets xv_description.
        var projectId = await CreateAsync(http, projects, new JsonObject { ["xv_name"] = "Apollo" });
        (await GetAsync(http, $"{projects}({projectId})?$select=xv_description"))["xv_description"]!.GetValue<string>()
            .Should().Be("set by the fixture pre-operation create step");

        // 3. Update: the imported post-operation Update step records its context, with the pre-image the solution registers.
        await SendAsync(http, HttpMethod.Patch, $"{projects}({projectId})", new JsonObject { ["xv_name"] = "Apollo 2" });
        var log = (await RowsAsync(http, $"{await SetAsync(http, TestEntities.PipeLog)}?$select=pb_name,pb_data")).Should().ContainSingle().Subject;
        log["pb_name"]!.GetValue<string>().Should().Be("Update|40|0|1");
        log["pb_data"]!.GetValue<string>().Split('\n').Should().Contain(l => l.StartsWith("pre=PreImage:", StringComparison.Ordinal)
            && l.Contains("xv_name", StringComparison.Ordinal));
        (await GetAsync(http, $"{projects}({projectId})?$select=xv_name"))["xv_name"]!.GetValue<string>().Should().Be("Apollo 2");

        // 4. The imported N:N: associate, then a query on the intersect entity and one through a link-entity.
        var tagId = await CreateAsync(http, tags, new JsonObject { ["xv_name"] = "urgent" });
        await SendAsync(http, HttpMethod.Post, $"{projects}({projectId})/xv_project_xv_tag/$ref", new JsonObject { ["@odata.id"] = $"{tags}({tagId})" });
        var intersect = await RowsAsync(http, $"{await SetAsync(http, "xv_project_xv_tag")}?$select=xv_projectid,xv_tagid");
        var pair = intersect.Should().ContainSingle().Subject;
        Guid.Parse(pair["xv_projectid"]!.GetValue<string>()).Should().Be(projectId);
        Guid.Parse(pair["xv_tagid"]!.GetValue<string>()).Should().Be(tagId);
        var tagsOfProject = $"{tags}?fetchXml=" + Uri.EscapeDataString($"""
            <fetch><entity name="xv_tag"><attribute name="xv_name" />
              <link-entity name="xv_project_xv_tag" from="xv_tagid" to="xv_tagid">
                <filter><condition attribute="xv_projectid" operator="eq" value="{projectId}" /></filter>
              </link-entity>
            </entity></fetch>
            """);
        (await RowsAsync(http, tagsOfProject)).Select(e => e["xv_name"]!.GetValue<string>()).Should().Equal("urgent");

        // 5. ImportSolutionAsync (an upgrade of the same solution): the host's worker runs it; poll asyncoperation to 30.
        var asyncImportJobId = Guid.NewGuid();
        var queued = (await SendAsync(http, HttpMethod.Post, "ImportSolutionAsync", new JsonObject
        {
            ["CustomizationFile"] = Convert.ToBase64String(fixtureZip), ["ImportJobId"] = asyncImportJobId.ToString(),
        }))!;
        queued["ImportJobKey"]!.GetValue<string>().Should().Be(asyncImportJobId.ToString());
        var operationId = Guid.Parse(queued["AsyncOperationId"]!.GetValue<string>());
        var deadline = DateTime.UtcNow.AddMinutes(2);
        JsonObject operation;
        while (true)
        {
            operation = await GetAsync(http, $"asyncoperations({operationId})?$select=statecode,statuscode,operationtype,message");
            if (operation["statecode"]!.GetValue<int>() == 3 || DateTime.UtcNow > deadline) break;
            await Task.Delay(500);
        }
        operation["statuscode"]!.GetValue<int>().Should().Be(30, operation["message"]?.GetValue<string>());
        operation["operationtype"]!.GetValue<int>().Should().Be(203);
        (await GetAsync(http, $"importjobs({asyncImportJobId})?$select=progress"))["progress"]!.GetValue<double>().Should().Be(100);
        // The upgrade kept the records and the association.
        (await RowsAsync(http, tagsOfProject)).Should().ContainSingle();

        // 6. ExportSolution round trip: the plug-in assembly byte for byte, solution.xml equal to the fixture's, and the
        // exported file imported again through the Web API exports the same customizations.
        var exported = await ExportAsync(http, Fixture);
        var entries = Entries(exported);
        entries[AssemblyEntry].Should().Equal(SolutionFixtureZip.TestPluginBytes);
        Normalized(entries["solution.xml"]).Should().Be(Normalized(SolutionFixtureZip.ReadFixtureFile("solution.xml")));

        await ImportAsync(http, exported);
        var again = Entries(await ExportAsync(http, Fixture));
        Normalized(again["customizations.xml"]).Should().Be(Normalized(entries["customizations.xml"]));
        Normalized(again["solution.xml"]).Should().Be(Normalized(entries["solution.xml"]));
        again[AssemblyEntry].Should().Equal(SolutionFixtureZip.TestPluginBytes);

        // The imported steps still fire after the round trip.
        var second = await CreateAsync(http, projects, new JsonObject { ["xv_name"] = "Gemini" });
        (await GetAsync(http, $"{projects}({second})?$select=xv_description"))["xv_description"]!.GetValue<string>()
            .Should().Be("set by the fixture pre-operation create step");
    }

    /// <summary>
    /// The fixture with an extra stored (uncompressed) entry of <paramref name="size"/> random bytes: a solution file larger
    /// than Kestrel's default 30,000,000-byte body once base64 encoded (the importer ignores entries it does not read).
    /// </summary>
    private static byte[] LargeFixture(int size)
    {
        var padding = new byte[size];
        Random.Shared.NextBytes(padding);
        using var stream = new MemoryStream();
        stream.Write(SolutionFixtureZip.Build());
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            using var entry = zip.CreateEntry("Padding/blob.bin", CompressionLevel.NoCompression).Open();
            entry.Write(padding);
        }
        return stream.ToArray();
    }

    private HttpClient WebApi()
    {
        var http = new HttpClient { BaseAddress = new Uri(KestrelHostFixture.BaseUrl + "api/data/v9.2/"), Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, KestrelHostFixture.BaseUrl));
        return http;
    }

    [Fact]
    public async Task Solution_file_over_the_default_body_limit_imports_through_the_Web_API()
    {
        var zip = LargeFixture(40 * 1024 * 1024);
        Convert.ToBase64String(zip).Length.Should().BeGreaterThan(30_000_000, "the file must not fit Kestrel's default body limit");

        // Web API ImportSolution: the import routes take up to 128 MB, the CustomizationFile included.
        using var http = WebApi();
        var body = new JsonObject { ["CustomizationFile"] = Convert.ToBase64String(zip), ["ImportJobId"] = Guid.NewGuid().ToString() };
        using (var response = await http.PostAsync("ImportSolution", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")))
            response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());

        // Any other route keeps Kestrel's default: an oversized body is 413, never silently truncated.
        // Expect: 100-continue, so that the client reads the 413 instead of failing on the body the server never reads.
        var other = new JsonObject { ["ParameterXml"] = new string('x', 31_000_000) };
        using var oversized = new HttpRequestMessage(HttpMethod.Post, "PublishXml")
        {
            Content = new StringContent(other.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        oversized.Headers.ExpectContinue = true;
        using (var response = await http.SendAsync(oversized))
            response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task Solution_file_over_95_MB_is_ImportFileTooLargeToUpload_through_the_Web_API()
    {
        // 95 MB + 1 byte: once base64 encoded it still fits the 128 MB request limit, so the import path itself refuses it.
        var file = new byte[Xrmd.Solution.SolutionImporter.MaxCustomizationFileBytes + 1];

        using var http = WebApi();
        var body = new JsonObject { ["CustomizationFile"] = Convert.ToBase64String(file) };
        using var response = await http.PostAsync("ImportSolutionAsync", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        var error = JsonNode.Parse(text)!["error"]!;
        error["code"]!.GetValue<string>().Should().Be("0x80040375");
        error["message"]!.GetValue<string>().Should().Be("The import file is too large to upload.");
    }

    [Fact]
    public async Task Solution_adding_a_prefixed_column_to_account_exports_as_a_system_entity()
    {
        using var http = WebApi();
        const string solution = "AccountExtension";
        var publisherId = (await RowsAsync(http, "publishers?$select=publisherid&$filter=customizationprefix eq 'xv'"))
            .Should().ContainSingle().Subject["publisherid"]!.GetValue<string>();
        var solutionId = await CreateAsync(http, "solutions", new JsonObject
        {
            ["uniquename"] = solution, ["friendlyname"] = solution, ["version"] = "1.0.0.0",
            ["publisherid@odata.bind"] = $"/publishers({publisherId})",
        });
        var created = false;
        try
        {
            await SendAsync(http, HttpMethod.Post, "EntityDefinitions(LogicalName='account')/Attributes", new JsonObject
            {
                ["@odata.type"] = "Microsoft.Dynamics.CRM.StringAttributeMetadata",
                ["LogicalName"] = "xv_note", ["SchemaName"] = "xv_Note", ["MaxLength"] = 200,
            }, solution);
            created = true;

            var exported = await ExportAsync(http, solution);
            var customizations = XDocument.Parse(Encoding.UTF8.GetString(Entries(exported)["customizations.xml"]).TrimStart('\uFEFF'));
            var account = customizations.Root!.Element("Entities")!.Elements("Entity").Should().ContainSingle().Subject;
            account.Element("Name")!.Value.Should().BeEquivalentTo("account");
            // A system entity: the solution carries the account's key, primary name and the added column, but is not custom.
            var attributes = account.Descendants("attribute").ToDictionary(a => a.Element("Name")!.Value, a => a.Element("IsCustomField")!.Value);
            attributes.Should().BeEquivalentTo(new Dictionary<string, string> { ["accountid"] = "0", ["name"] = "0", ["xv_note"] = "1" });
            var root = XDocument.Parse(Encoding.UTF8.GetString(Entries(exported)["solution.xml"]).TrimStart('\uFEFF'))
                .Descendants("RootComponent").Should().ContainSingle().Subject;
            (root.Attribute("type")!.Value, root.Attribute("behavior")!.Value).Should().Be(("2", "0"), "the column is the root component, not the table");

            // The exported file imports again into the same organization without errors.
            await ImportAsync(http, exported);
        }
        finally
        {
            if (created) await SendAsync(http, HttpMethod.Delete, "EntityDefinitions(LogicalName='account')/Attributes(LogicalName='xv_note')");
            await SendAsync(http, HttpMethod.Delete, $"solutions({solutionId})");
        }
    }
}
