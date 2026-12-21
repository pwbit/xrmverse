using System.Data;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin;
using Xrmd.Admin.Git;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Security;
using Xrmd.Solution;
using static Xrmd.Integration.Tests.SecurityTestHelper;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pins (S.2i2a, Decision 10) of the host's UI endpoints, of the solution request readers on the organization service's SDK
/// edge, of the tables of a stored relationship and of the SDK assembly the health report names, written on the code before those paths
/// leave the Microsoft SDK types, into <c>tests/fixtures/solution-admin-host-twin/</c>. Pins (a) to (c) run on an organization on a
/// database of its own, so every row is a seeded one or one the test writes (prefix <c>sy</c>). Every answer is printed with its kind or
/// as the exception's type and text; every list is ordered by an ordinal key; ids, dates and versions are masked. A missing file is
/// written once and the test fails; an existing file is never rewritten. These are twin pins of our own members, not goldens of a stored
/// or wire format.
/// </summary>
[Collection("xrmd")]
public sealed class SolutionAdminHostTwinTests(XrmdFixture fx)
{
    private const string TwinDirectory = "solution-admin-host-twin";
    private const string Publisher = "sypublisher";

    private static string I(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string ConnectionString(WebApplicationFactory<Program> app) =>
        app.Services.GetRequiredService<IConfiguration>().GetConnectionString("Org")!;

    private static OrganizationService Admin(WebApplicationFactory<Program> app, XrmdFixture fx) =>
        TestServices.NewOrganizationService(app.Services, fx.AdminObjectId);

    /// <summary>The publisher <see cref="Publisher"/> (prefix <c>sy</c>) of the organization of <paramref name="app"/>.</summary>
    private static Task<Guid> PublisherAsync(WebApplicationFactory<Program> app, XrmdFixture fx) =>
        Admin(app, fx).CreateAsync(new Entity("publisher")
        {
            ["uniquename"] = Publisher, ["friendlyname"] = Publisher, ["customizationprefix"] = "sy", ["customizationoptionvalueprefix"] = 10077,
        });

    /// <summary>An unmanaged solution row <paramref name="uniqueName"/>, written by the internal caller, with <paramref name="keptXml"/>.</summary>
    private static async Task SolutionRowAsync(WebApplicationFactory<Program> app, Guid publisher, string uniqueName, string? keptXml)
    {
        using var scope = app.Services.CreateScope();
        var core = scope.ServiceProvider.GetRequiredService<CoreOperations>();
        var row = new Entity("solution")
        {
            ["uniquename"] = uniqueName, ["friendlyname"] = uniqueName, ["version"] = "1.0.0.0",
            ["publisherid"] = new EntityReference("publisher", publisher), ["ismanaged"] = false,
        };
        if (keptXml is not null) row[SystemTableRules.UnsupportedXml] = keptXml;
        await TestEntities.InSessionAsync(ConnectionString(app), s => core.ExecuteCoreAsync(
            new Microsoft.Xrm.Sdk.Messages.CreateRequest { Target = row }, Caller.Internal, s, default));
    }

    // ==== (a) the UI endpoints ======================================================================================================

    // The web resources of the pin: name, type, content (null: none given).
    private static readonly (string Name, int Type, byte[]? Content)[] WebResources =
    [
        ("sy_/page.html", 1, "<!DOCTYPE html><html><body>sy page</body></html>"u8.ToArray()),
        ("sy_/style.css", 2, "body { color: black; }"u8.ToArray()),
        ("sy_/script.js", 3, "function syLoad() { return 1; }"u8.ToArray()),
        ("sy_/data.xml", 4, "<sy><item/></sy>"u8.ToArray()),
        ("sy_/Img/Logo.PNG", 5, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3]),
        ("sy_/photo.jpg", 6, [0xFF, 0xD8, 0xFF, 0xE0, 4, 5, 6]),
        ("sy_/anim.gif", 7, [0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 7, 8]),
        ("sy_/a.xap", 8, [0x50, 0x4B, 3, 4]),
        ("sy_/sheet.xsl", 9, "<xsl:stylesheet xmlns:xsl=\"http://www.w3.org/1999/XSL/Transform\" version=\"1.0\"/>"u8.ToArray()),
        ("sy_/icon.ico", 10, [0, 0, 1, 0, 9]),
        ("sy_/vector.svg", 11, "<svg xmlns=\"http://www.w3.org/2000/svg\"/>"u8.ToArray()),
        ("sy_/strings.resx", 12, "<root><data name=\"sy\"><value>sy</value></data></root>"u8.ToArray()),
        ("sy_/empty.js", 3, null),
        ("sy_/blank.html", 1, []),
    ];

    private const string Control = "sy_Ctl";

    private static readonly Guid CaseFirst = new("5a2a0000-0000-4000-8000-0000000c0001"), CaseSecond = new("5a2a0000-0000-4000-8000-0000000c0002");

    private static readonly Dictionary<string, byte[]> ControlFiles = new(StringComparer.Ordinal)
    {
        ["ControlManifest.xml"] = "<manifest><control namespace=\"sy\" constructor=\"Ctl\" version=\"1.0.0\"/></manifest>"u8.ToArray(),
        ["bundle.js"] = "var sy = 1;"u8.ToArray(),
        ["strings/Name.1033.resx"] = "<root><data name=\"Name\"><value>Name</value></data></root>"u8.ToArray(),
    };

    private static XElement Ribbon(string entity) =>
        new("RibbonDiffXml",
            new XElement("CustomActions",
                new XElement("CustomAction", new XAttribute("Id", $"sy.{entity}.Button.CustomAction"),
                    new XAttribute("Location", $"Mscrm.Form.{entity}.MainTab.Actions.Controls._children"), new XAttribute("Sequence", "10"),
                    new XElement("CommandUIDefinition",
                        new XElement("Button", new XAttribute("Id", $"sy.{entity}.Button"), new XAttribute("Command", $"sy.{entity}.Command"),
                            new XAttribute("LabelText", "sy"), new XAttribute("Sequence", "10"))))),
            new XElement("Templates", new XElement("RibbonTemplates", new XAttribute("Id", "Mscrm.Templates"))),
            new XElement("CommandDefinitions",
                new XElement("CommandDefinition", new XAttribute("Id", $"sy.{entity}.Command"),
                    new XElement("EnableRules"), new XElement("DisplayRules"),
                    new XElement("Actions", new XElement("JavaScriptFunction", new XAttribute("FunctionName", "syRun"), new XAttribute("Library", "$webresource:sy_/script.js"))))),
            new XElement("RuleDefinitions", new XElement("TabDisplayRules"), new XElement("DisplayRules"), new XElement("EnableRules")),
            new XElement("LocLabels"));

    /// <summary>
    /// S.2i2a, Decision 10(a): on an organization of its own, the web resources of <see cref="WebResources"/> (and a second one whose name
    /// differs from another's in case only, if the store takes it), the custom control <c>sy_Ctl</c> with <see cref="ControlFiles"/> and a
    /// solution that kept a <c>RibbonDiffXml</c> for <c>account</c> and one for <c>sy_none</c>, then every request of the pin for the
    /// administrator, two other users and no token: status, <c>Content-Type</c>, <c>Cache-Control</c>, <c>X-Content-Type-Options</c>,
    /// whether the <c>ETag</c> is the expected one, and the body (text as is, binary as its length and SHA-256).
    /// </summary>
    [Fact]
    public async Task Ui_endpoints_are_todays()
    {
        await using var app = fx.WithOwnDatabase(_ => { });
        using var client = app.CreateClient();
        var connectionString = ConnectionString(app);
        var admin = Admin(app, fx);
        var publisher = await PublisherAsync(app, fx);
        var text = new StringBuilder();

        text.Append("=== setup ===\n");
        foreach (var (name, type, content) in WebResources)
        {
            var row = new Entity("webresource") { ["name"] = name, ["displayname"] = name, ["webresourcetype"] = new OptionSetValue(type) };
            if (content is not null) row["content"] = Convert.ToBase64String(content);
            await admin.CreateAsync(row);
        }
        // Two names that differ in case only: whether the store takes the second.
        // Their ids differ in the last byte only, so that both engines keep them in the same order (the first written first).
        await admin.CreateAsync(new Entity("webresource", CaseFirst)
        {
            ["name"] = "sy_/Case.js", ["displayname"] = "sy_/Case.js", ["webresourcetype"] = new OptionSetValue(3),
            ["content"] = Convert.ToBase64String("var first = 1;"u8.ToArray()),
        });
        string second;
        try
        {
            await admin.CreateAsync(new Entity("webresource", CaseSecond)
            {
                ["name"] = "sy_/CASE.js", ["displayname"] = "sy_/CASE.js", ["webresourcetype"] = new OptionSetValue(3),
                ["content"] = Convert.ToBase64String("var second = 2;"u8.ToArray()),
            });
            second = "created";
        }
        catch (Exception ex)
        {
            second = ex.GetType().Name;
        }
        text.Append("web resource sy_/CASE.js next to sy_/Case.js: ").Append(second).Append('\n');

        using (var scope = app.Services.CreateScope())
        {
            var core = scope.ServiceProvider.GetRequiredService<CoreOperations>();
            var files = app.Services.GetRequiredService<ICustomControlFiles>();
            await TestEntities.InSessionAsync(connectionString, async s =>
            {
                var id = Guid.NewGuid();
                await core.ExecuteCoreAsync(new Microsoft.Xrm.Sdk.Messages.CreateRequest
                {
                    Target = new Entity(CustomControlSchema.Table, id)
                    {
                        [CustomControlSchema.Name] = Control,
                        [CustomControlSchema.Manifest] = Encoding.UTF8.GetString(ControlFiles["ControlManifest.xml"]),
                        [CustomControlSchema.Version] = "1.0.0",
                    },
                }, Caller.Internal, s, default);
                await files.ReplaceAsync(s, id, ControlFiles, default);
            });
        }
        var kept = new XElement(KeptXml.Root,
            new XElement("Entity", new XAttribute("Name", "account"), Ribbon("account")),
            new XElement("Entity", new XAttribute("Name", "sy_none"), Ribbon("sy_none"))).ToString(SaveOptions.DisableFormatting);
        await SolutionRowAsync(app, publisher, "syribbon", kept);

        var cache = app.Services.GetRequiredService<SecurityCache>();
        var root = await RootBusinessUnitAsync(connectionString);
        var basic = Guid.NewGuid();
        await AssignRoleAsync(connectionString, cache, await CreateUserAsync(connectionString, cache, root, basic, userName: "sy_basic"), StandardRoles.BasicUser);
        var plain = Guid.NewGuid();
        await CreateUserAsync(connectionString, cache, root, plain, userName: "sy_plain");

        // The ETag a web resource answers: the ticks of its modifiedon, read with SQL (the two names that differ in case by id).
        async Task<string?> WebResourceEtagAsync(string name)
        {
            var modifiedOn = name == "sy_/Case.js"
                ? await TestSql.ScalarAsync(connectionString, "SELECT modifiedon FROM data.webresource WHERE webresourceid = @id", ("@id", CaseFirst))
                : await TestSql.ScalarAsync(connectionString, "SELECT modifiedon FROM data.webresource WHERE name = @name", ("@name", name));
            return modifiedOn is DateTime at ? "W/\"" + I(at.Ticks) + "\"" : null;
        }

        var users = new (string Label, Guid? ObjectId)[] { (XrmdFixture.AdminName, fx.AdminObjectId), ("sy_basic", basic), ("sy_plain", plain), ("no token", null) };
        var webResourcePaths = new List<(string Path, string Name)>();
        foreach (var (name, _, _) in WebResources) webResourcePaths.Add(("/WebResources/" + name, name));
        webResourcePaths.AddRange(
        [
            ("/WebResources/SY_/PAGE.HTML", "sy_/page.html"), ("/WebResources/sy_/img/logo.png", "sy_/Img/Logo.PNG"),
            ("/WebResources/sy_/case.js", "sy_/Case.js"), ("/WebResources/sy_/Case.js", "sy_/Case.js"), ("/WebResources/sy_/CASE.js", "sy_/Case.js"),
            ("/%7b123%7d/WebResources/sy_/page.html", "sy_/page.html"), ("/{x}/WebResources/sy_/page.html", "sy_/page.html"),
            ("/x/WebResources/sy_/page.html", "sy_/page.html"), ("/WebResources/sy_/nosuch.html", "sy_/nosuch.html"),
        ]);
        string[] ribbonPaths = ["/Ribbon/account", "/Ribbon/ACCOUNT", "/Ribbon/sy_none", "/Ribbon/nosuchtable"];
        string[] controlPaths =
        [
            $"/Controls/{Control}/bundle.js", $"/Controls/{Control}/strings/Name.1033.resx", $"/Controls/{Control}/ControlManifest.xml",
            $"/Controls/{Control}/../x", $"/Controls/{Control}/strings/..%2Fbundle.js", $"/Controls/{Control}/a%2Fb", "/Controls/SY_CTL/bundle.js", "/Controls/nosuch/bundle.js",
        ];

        foreach (var (label, objectId) in users)
        {
            text.Append("=== ").Append(label).Append(" ===\n");
            foreach (var (path, name) in webResourcePaths)
            {
                var etag = await WebResourceEtagAsync(name);
                var first = await GetAsync(client, path, objectId);
                await AppendAsync(text, path, null, first, etag);
                if (first.Headers.ETag is { } returned && path == "/WebResources/sy_/page.html")
                {
                    await AppendAsync(text, path, "the returned ETag", await GetAsync(client, path, objectId, returned.ToString()), etag);
                    await AppendAsync(text, path, "another ETag", await GetAsync(client, path, objectId, "W/\"1\""), etag);
                }
            }
            foreach (var path in ribbonPaths)
            {
                var first = await GetAsync(client, path, objectId);
                var body = await first.Content.ReadAsByteArrayAsync();
                var etag = first.IsSuccessStatusCode ? "\"" + Sha(body) + "\"" : null;
                await AppendAsync(text, path, null, first, etag);
                if (first.Headers.ETag is { } returned && path == "/Ribbon/account")
                {
                    await AppendAsync(text, path, "the returned ETag", await GetAsync(client, path, objectId, returned.ToString()), etag);
                    await AppendAsync(text, path, "the returned ETag, weak", await GetAsync(client, path, objectId, "W/" + returned), etag);
                    await AppendAsync(text, path, "another ETag", await GetAsync(client, path, objectId, "\"other\""), etag);
                }
            }
            foreach (var path in controlPaths)
            {
                var file = path.Split('/', 4) is [_, _, var control, var rest]
                           && string.Equals(control, Control, StringComparison.OrdinalIgnoreCase) && ControlFiles.TryGetValue(rest, out var bytes)
                    ? bytes
                    : null;
                var etag = file is null ? null : "\"" + Sha(file) + "\"";
                var first = await GetAsync(client, path, objectId);
                await AppendAsync(text, path, null, first, etag);
                if (first.Headers.ETag is { } returned && path == $"/Controls/{Control}/bundle.js")
                {
                    await AppendAsync(text, path, "the returned ETag", await GetAsync(client, path, objectId, returned.ToString()), etag);
                    await AppendAsync(text, path, "another ETag", await GetAsync(client, path, objectId, "\"other\""), etag);
                }
            }
        }
        AssertTwin("ui-endpoints.txt", text.ToString());
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string path, Guid? objectId, string? ifNoneMatch = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (objectId is { } id) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(id, client.BaseAddress!.ToString()));
        if (ifNoneMatch is not null) request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        return await client.SendAsync(request);
    }

    private static readonly Regex TraceId = new("\"traceId\":\"[^\"]*\"", RegexOptions.CultureInvariant);

    // An id in a text body (a user's id in a fault text): the test's users get new ids on every run.
    private static readonly Regex Id = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.CultureInvariant);

    /// <summary>One case of pin (a): the request, then the answer's status, headers, ETag and body.</summary>
    private static async Task AppendAsync(StringBuilder text, string path, string? ifNoneMatch, HttpResponseMessage response, string? expectedEtag)
    {
        text.Append("--- GET ").Append(path);
        if (ifNoneMatch is not null) text.Append(", If-None-Match ").Append(ifNoneMatch);
        text.Append('\n');
        text.Append("  status ").Append(I((int)response.StatusCode)).Append('\n');
        string Header(string name) =>
            (response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values))
                ? CoreDump.Quote(string.Join(", ", values))
                : "none";
        text.Append("  Content-Type ").Append(Header("Content-Type")).Append('\n');
        text.Append("  Cache-Control ").Append(Header("Cache-Control")).Append('\n');
        text.Append("  X-Content-Type-Options ").Append(Header("X-Content-Type-Options")).Append('\n');
        var etag = response.Headers.ETag?.ToString();
        text.Append("  ETag ").Append(etag is null ? "none" : etag == expectedEtag ? "the expected one" : "another").Append('\n');
        var body = await response.Content.ReadAsByteArrayAsync();
        var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
        var isText = mediaType.StartsWith("text/", StringComparison.Ordinal) || mediaType.EndsWith("json", StringComparison.Ordinal)
            || mediaType.EndsWith("xml", StringComparison.Ordinal) || mediaType == "application/javascript";
        text.Append("  body ");
        if (body.Length == 0) text.Append("empty");
        else if (isText) text.Append(CoreDump.Quote(Id.Replace(TraceId.Replace(Encoding.UTF8.GetString(body), "\"traceId\":\"{trace}\""), "{id}")));
        else text.Append(I(body.Length)).Append(" bytes, sha256 ").Append(Sha(body));
        text.Append('\n');
    }

    // ==== (b) the solution request readers on the SDK edge ==========================================================================

    private static Guid Fixed(int n) => new($"5a2a0000-0000-4000-8000-{n:D12}");

    private static readonly string[] ExportSettings =
    [
        "ExportAutoNumberingSettings", "ExportCalendarSettings", "ExportCustomizationSettings", "ExportEmailTrackingSettings", "ExportGeneralSettings",
        "ExportMarketingSettings", "ExportOutlookSynchronizationSettings", "ExportRelationshipRoles", "ExportIsvConfig", "ExportSales",
        "ExportExternalApplications",
    ];

    /// <summary>
    /// S.2i2a, Decision 10(b): on an organization of its own with the empty unmanaged solution <c>syexport</c>, the outcome of every
    /// request of the pin through
    /// <see cref="OrganizationServiceSdk.ExecuteAsync(OrganizationService, OrganizationRequest, CancellationToken)"/> as the
    /// administrator: the six import forms with each parameter value of the pin, then <c>ExportSolution</c> with each of its parameters.
    /// An import file is <c>syexport</c> as the first export wrote it, unless the case says otherwise. After an accepted import, whether the
    /// <c>importjob</c> row of the given id exists and its <c>solutionname</c>, and how many <c>importjob</c> rows the case added.
    /// </summary>
    [Fact]
    public async Task Solution_request_readers_are_todays()
    {
        await using var app = fx.WithOwnDatabase(_ => { });
        var connectionString = ConnectionString(app);
        var admin = Admin(app, fx);
        var publisher = await PublisherAsync(app, fx);
        await SolutionRowAsync(app, publisher, "syexport", null);
        var file = (byte[])(await admin.ExecuteAsync(new ExportSolutionRequest { SolutionName = "syexport" })).Results["ExportSolutionFile"];
        var notASolution = "not a solution"u8.ToArray();
        var over = new byte[SolutionImporter.MaxCustomizationFileBytes + 1];
        var text = new StringBuilder();
        var job = 0;

        async Task<long> JobCountAsync() =>
            Convert.ToInt64(await TestSql.ScalarAsync(connectionString, "SELECT COUNT(*) FROM data.importjob"), CultureInfo.InvariantCulture);

        async Task CaseAsync(string kind, string label, Func<Guid?, OrganizationRequest> build, bool withJobId = true)
        {
            Guid? jobId = withJobId ? Fixed(++job) : null;
            var request = build(jobId);
            var before = await JobCountAsync();
            text.Append("--- ").Append(kind).Append(", ").Append(label).Append('\n');
            text.Append("  ").Append(await OutcomeAsync(admin, request, jobId)).Append('\n');
            if (jobId is { } id)
            {
                var name = await TestSql.ScalarAsync(connectionString, "SELECT solutionname FROM data.importjob WHERE importjobid = @id", ("@id", id));
                text.Append("  importjob of the given id: ").Append(name switch
                {
                    null => "none",
                    DBNull => "exists, solutionname null",
                    string s => "exists, solutionname " + CoreDump.Quote(s),
                    var other => "exists, solutionname " + other.GetType().Name,
                }).Append('\n');
            }
            text.Append("  importjob rows added: ").Append(I(await JobCountAsync() - before)).Append('\n');
        }

        string[] kinds = ["ImportSolution", "ImportSolutionAsync", "StageAndUpgrade", "StageAndUpgradeAsync", "ExecuteAsync of ImportSolution", "ExecuteAsync of StageAndUpgrade"];
        foreach (var kind in kinds)
        {
            text.Append("=== ").Append(kind).Append(" ===\n");
            OrganizationRequest Build(Guid? jobId, params (string Name, object? Value)[] parameters)
            {
                var inner = new OrganizationRequest(kind.StartsWith("ExecuteAsync of ", StringComparison.Ordinal) ? kind["ExecuteAsync of ".Length..] : kind);
                if (jobId is { } id) inner["ImportJobId"] = id;
                foreach (var (name, value) in parameters) inner[name] = value;
                return kind.StartsWith("ExecuteAsync of ", StringComparison.Ordinal)
                    ? new OrganizationRequest("ExecuteAsync") { ["Request"] = inner }
                    : inner;
            }

            await CaseAsync(kind, "the file", id => Build(id, ("CustomizationFile", file)));
            await CaseAsync(kind, "no CustomizationFile", id => Build(id));
            await CaseAsync(kind, "CustomizationFile empty", id => Build(id, ("CustomizationFile", Array.Empty<byte>())));
            await CaseAsync(kind, "CustomizationFile a string", id => Build(id, ("CustomizationFile", Convert.ToBase64String(file))));
            await CaseAsync(kind, "CustomizationFile of MaxCustomizationFileBytes + 1 bytes", id => Build(id, ("CustomizationFile", over)));
            foreach (var flag in new[] { true, false })
                await CaseAsync(kind, "ConvertToManaged " + (flag ? "true" : "false"), id => Build(id, ("CustomizationFile", file), ("ConvertToManaged", flag)));
            foreach (var (label, value) in new (string, object?)[]
                     {
                         ("an empty EntityCollection", new EntityCollection()),
                         ("an EntityCollection of one entity", new EntityCollection([new Entity("connectionreference")])),
                         ("an entity, not a collection", new Entity("connectionreference")),
                     })
                await CaseAsync(kind, "ComponentParameters " + label, id => Build(id, ("CustomizationFile", file), ("ComponentParameters", value)));
            foreach (var (label, value) in new (string, object?)[]
                     {
                         ("null", null), ("an empty SolutionParameters", new SolutionParameters()),
                         ("a SolutionParameters with an upload id", new SolutionParameters { StageSolutionUploadId = Fixed(900) }),
                         ("a SolutionParameters with an option", new SolutionParameters { SolutionComponentOptions = [new SolutionComponentOption()] }),
                     })
                await CaseAsync(kind, "SolutionParameters " + label, id => Build(id, ("CustomizationFile", file), ("SolutionParameters", value)));
            await CaseAsync(kind, "IsTemplateMode true", id => Build(id, ("CustomizationFile", file), ("IsTemplateMode", true)));
            foreach (var option in new[] { "TemplateSuffix", "TemplateDisplayNamePrefix" })
                foreach (var value in new[] { "", "sy" })
                    await CaseAsync(kind, $"{option} {CoreDump.Quote(value)}", id => Build(id, ("CustomizationFile", file), (option, value)));
            await CaseAsync(kind, "LayerDesiredOrder set", id => Build(id, ("CustomizationFile", file), ("LayerDesiredOrder", new LayerDesiredOrder())));
            await CaseAsync(kind, "no ImportJobId", _ => Build(null, ("CustomizationFile", file)), withJobId: false);
            await CaseAsync(kind, "ImportJobId empty", _ => Build(null, ("CustomizationFile", file), ("ImportJobId", Guid.Empty)), withJobId: false);
            await CaseAsync(kind, "ImportJobId a string", _ => Build(null, ("CustomizationFile", file), ("ImportJobId", Fixed(901).ToString("D"))), withJobId: false);
            foreach (var flag in new[] { "OverwriteUnmanagedCustomizations", "PublishWorkflows" })
                await CaseAsync(kind, flag + " true", id => Build(id, ("CustomizationFile", file), (flag, true)));
            await CaseAsync(kind, "HoldingSolution true with a file that is not a solution",
                id => Build(id, ("CustomizationFile", notASolution), ("HoldingSolution", true)));
        }

        text.Append("=== ExportSolution ===\n");
        void Export(string label, params (string Name, object? Value)[] parameters)
        {
            var request = new OrganizationRequest("ExportSolution");
            foreach (var (name, value) in parameters) request[name] = value;
            text.Append("--- ExportSolution, ").Append(label).Append('\n');
            text.Append("  ").Append(OutcomeAsync(admin, request, null).GetAwaiter().GetResult()).Append('\n');
        }
        Export("syexport", ("SolutionName", "syexport"));
        Export("no SolutionName");
        Export("SolutionName empty", ("SolutionName", ""));
        Export("SolutionName unknown", ("SolutionName", "synosuch"));
        foreach (var flag in new[] { true, false })
        {
            Export("Managed " + (flag ? "true" : "false"), ("SolutionName", "syexport"), ("Managed", flag));
            foreach (var setting in ExportSettings) Export(setting + " " + (flag ? "true" : "false"), ("SolutionName", "syexport"), (setting, flag));
        }
        foreach (var (label, value) in new (string, object?)[]
                 {
                     ("an EntityCollection", new EntityCollection()), ("an Entity", new Entity("account")), ("an EntityReference", new EntityReference("account", Fixed(902))),
                     ("an OptionSetValue", new OptionSetValue(1)), ("a Money", new Money(1m)), ("an AttributeAuditDetail", new AttributeAuditDetail()),
                     ("a string", "true"), ("an Int32", 1),
                 })
        {
            Export("Managed " + label, ("SolutionName", "syexport"), ("Managed", value));
            Export("ExportCalendarSettings " + label, ("SolutionName", "syexport"), ("ExportCalendarSettings", value));
        }
        Export("TargetVersion empty", ("SolutionName", "syexport"), ("TargetVersion", ""));
        Export("TargetVersion set", ("SolutionName", "syexport"), ("TargetVersion", "9.2.0.0"));
        Export("ExportComponentsParams set", ("SolutionName", "syexport"), ("ExportComponentsParams", new ExportComponentsParams()));
        Export("an unknown parameter", ("SolutionName", "syexport"), ("SyUnknown", 1));
        AssertTwin("solution-requests.txt", text.ToString());
    }

    /// <summary>
    /// The outcome of <paramref name="request"/>: the exception's type, error code, HTTP status and text; or the response's type, then
    /// each result by key (a GUID as <c>{the given import job id}</c> or <c>{id}</c>, a file as its entry names and their lengths).
    /// </summary>
    private static async Task<string> OutcomeAsync(OrganizationService admin, OrganizationRequest request, Guid? jobId)
    {
        try
        {
            var response = await admin.ExecuteAsync(request);
            var result = new StringBuilder(response.GetType().Name);
            foreach (var (key, value) in response.Results.OrderBy(r => r.Key, StringComparer.Ordinal))
            {
                result.Append("; ").Append(key).Append(' ');
                switch (value)
                {
                    case Guid id: result.Append(id == jobId ? "{the given import job id}" : "{id}"); break;
                    case string s when Guid.TryParse(s, out var id): result.Append("String ").Append(id == jobId ? "{the given import job id}" : "{id}"); break;
                    case byte[] bytes: result.Append(FileText(bytes)); break;
                    case null: result.Append("null"); break;
                    default: result.Append(value.GetType().Name).Append(' ').Append(CoreDump.Quote(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "")); break;
                }
            }
            return result.ToString();
        }
        catch (Exception ex)
        {
            return FaultText(ex);
        }
    }

    private static string FileText(byte[] bytes)
    {
        // Each entry with its uncompressed length: the compressed length depends on the runtime's deflate, not on our code.
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        return "byte[], a zip of entries " + string.Join(", ", zip.Entries.OrderBy(e => e.FullName, StringComparer.Ordinal)
            .Select(e => e.FullName + " (" + I(e.Length) + " bytes)"));
    }

    private static string FaultText(Exception ex) =>
        ex.GetType().Name + (ex is XrmdFaultException fault
            ? string.Create(CultureInfo.InvariantCulture, $" 0x{fault.ErrorCode:X8} {fault.HttpStatus}")
            : "") + " " + CoreDump.Quote(ex.Message);

    // ==== (c) the tables of a stored relationship ===================================================================================

    /// <summary>
    /// S.2i2a, Decision 10(c): on an organization of its own, <see cref="GitChangeSink.ParentTablesAsync"/> of an entity relationship for
    /// every row of <c>meta.relationship</c> (by schema name), for an id with no row, and for rows written by the test in a transaction
    /// rolled back: a seeded one-to-many and many-to-many with each table name emptied or removed, and definitions that are not a
    /// relationship. Each with the list, or the exception's type and text.
    /// </summary>
    [Fact]
    public async Task Relationship_tables_are_todays()
    {
        await using var app = fx.WithOwnDatabase(_ => { });
        var factory = app.Services.GetRequiredService<IDbConnectionFactory>();
        await using var conn = await factory.OpenAsync(default);
        var rows = new List<(string SchemaName, Guid Id, string Definition)>();
        await using (var cmd = conn.Command("SELECT schema_name, metadata_id, definition FROM meta.relationship"))
        await using (var rd = await cmd.ExecuteReaderAsync())
            while (await rd.ReadAsync()) rows.Add((rd.GetString(0), rd.GetGuid(1), rd.GetString(2)));
        rows.Sort((a, b) => string.CompareOrdinal(a.SchemaName, b.SchemaName));

        var text = new StringBuilder();
        async Task AppendAsync(DataSession session, string label, Guid id)
        {
            string outcome;
            try
            {
                var tables = await GitChangeSink.ParentTablesAsync(session, ComponentType.EntityRelationship, id, default);
                outcome = "[" + string.Join(", ", tables) + "]";
            }
            catch (Exception ex)
            {
                outcome = RelationshipType.Replace(FaultText(ex), "{the relationship type}");
            }
            text.Append(label).Append(": ").Append(outcome).Append('\n');
        }

        text.Append("=== stored relationships ===\n");
        var plain = new DataSession(conn, null);
        foreach (var (schemaName, id, _) in rows) await AppendAsync(plain, schemaName, id);
        await AppendAsync(plain, "{an id with no row}", Fixed(950));

        text.Append("=== written by the test ===\n");
        JsonObject? FirstOf(string kind) => rows.Select(r => JsonNode.Parse(r.Definition) as JsonObject)
            .FirstOrDefault(j => j is not null && j.ContainsKey(kind == "1:N" ? "ReferencingEntity" : "Entity1LogicalName"));
        var oneToMany = FirstOf("1:N") ?? throw new InvalidOperationException("No stored one-to-many relationship.");
        var manyToMany = FirstOf("N:N") ?? throw new InvalidOperationException("No stored many-to-many relationship.");
        var crafted = new List<(string Label, string Definition)>();
        string With(JsonObject source, string property, JsonNode? value, bool remove)
        {
            var copy = (JsonObject)source.DeepClone();
            if (remove) copy.Remove(property);
            else copy[property] = value;
            return copy.ToJsonString();
        }
        foreach (var property in new[] { "ReferencedEntity", "ReferencingEntity" })
        {
            crafted.Add(($"a one-to-many, {property} empty", With(oneToMany, property, "", false)));
            crafted.Add(($"a one-to-many, {property} null", With(oneToMany, property, null, false)));
            crafted.Add(($"a one-to-many, {property} removed", With(oneToMany, property, null, true)));
        }
        crafted.Add(("a one-to-many, both tables the same", With(JsonNode.Parse(With(oneToMany, "ReferencedEntity", "sy_same", false))!.AsObject(), "ReferencingEntity", "sy_same", false)));
        crafted.Add(("a one-to-many, the tables in other cases", With(JsonNode.Parse(With(oneToMany, "ReferencedEntity", "SY_One", false))!.AsObject(), "ReferencingEntity", "sy_one", false)));
        foreach (var property in new[] { "Entity1LogicalName", "Entity2LogicalName" })
        {
            crafted.Add(($"a many-to-many, {property} empty", With(manyToMany, property, "", false)));
            crafted.Add(($"a many-to-many, {property} null", With(manyToMany, property, null, false)));
            crafted.Add(($"a many-to-many, {property} removed", With(manyToMany, property, null, true)));
        }
        crafted.Add(("a many-to-many, both tables the same", With(JsonNode.Parse(With(manyToMany, "Entity1LogicalName", "sy_same", false))!.AsObject(), "Entity2LogicalName", "sy_same", false)));
        crafted.Add(("an empty object", "{}"));
        crafted.Add(("a JSON array", "[]"));
        crafted.Add(("JSON null", "null"));
        crafted.Add(("not JSON", "not json"));
        crafted.Add(("an empty definition", ""));
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var session = new DataSession(conn, tx);
            var n = 0;
            foreach (var (label, definition) in crafted)
            {
                var id = Fixed(960 + ++n);
                await using (var insert = session.Command(
                                 "INSERT INTO meta.relationship (metadata_id, schema_name, definition, version_stamp) VALUES (@id, @name, @definition, 0)"))
                {
                    insert.AddParameter("@id", DbType.Guid, id);
                    insert.AddParameter("@name", DbType.String, "sy_crafted_" + I(n));
                    insert.AddParameter("@definition", DbType.String, definition, -1);
                    await insert.ExecuteNonQueryAsync();
                }
                await AppendAsync(session, label, id);
            }
            await tx.RollbackAsync();
        }
        AssertTwin("relationship-tables.txt", text.ToString());
    }

    /// <summary>
    /// The name of the type a stored definition is read as, which the reader's exception texts print: the SDK's or the model's base
    /// relationship type, written <c>{the relationship type}</c> (S.2i2a, Decision 5).
    /// </summary>
    private static readonly Regex RelationshipType =
        new(@"(?:Microsoft\.Xrm\.Sdk\.Metadata\.)?RelationshipMetadataBase|(?:Xrmd\.Model\.Metadata\.)?RelationshipDefinition", RegexOptions.CultureInvariant);

    // ==== (d) the SDK assembly the health report names ==============================================================================

    /// <summary>
    /// S.2i2a, Decision 10(d): <see cref="HealthReport.SdkAssembly"/> and <see cref="HealthReport.SdkVersion"/>, where the assembly was
    /// loaded from and whether it is the one <c>typeof</c> gives; then <c>sdkMode</c> and <c>sdkVersion</c> of <c>GET /admin/health</c>
    /// and the <c>sdk</c> check of the doctor report, in mode <c>standard</c> (the fixture's host) and in mode <c>none</c> (a host of its
    /// own). The SDK's file version and package are written as the names of their constants when they equal them; the folder as
    /// <c>{folder}</c>.
    /// </summary>
    [Fact]
    public async Task Sdk_assembly_is_todays()
    {
        var text = new StringBuilder();
        string Masked(string? value)
        {
            if (value is null) return "null";
            var masked = value;
#pragma warning disable IL3000 // the tests are never a single-file app
            if (Path.GetDirectoryName(HealthReport.SdkAssembly.Location) is { Length: > 0 } folder) masked = masked.Replace(folder, "{folder}", StringComparison.Ordinal);
#pragma warning restore IL3000
            masked = masked.Replace(SdkPackage.XrmSdkFileVersion, "{SdkPackage.XrmSdkFileVersion}", StringComparison.Ordinal)
                .Replace(SdkPackage.Id + " " + SdkPackage.Version, "{SdkPackage.Id} {SdkPackage.Version}", StringComparison.Ordinal);
            return CoreDump.Quote(masked);
        }

        text.Append("=== HealthReport ===\n");
        var assembly = HealthReport.SdkAssembly;
        text.Append("SdkAssembly name ").Append(CoreDump.Quote(assembly.GetName().Name ?? "")).Append('\n');
        text.Append("SdkVersion ").Append(Masked(HealthReport.SdkVersion)).Append('\n');
#pragma warning disable IL3000 // the tests are never a single-file app
        var location = assembly.Location;
#pragma warning restore IL3000
        text.Append("SdkAssembly under AppContext.BaseDirectory ")
            .Append(location.StartsWith(System.AppContext.BaseDirectory, StringComparison.Ordinal) ? "true" : "false").Append('\n');
        text.Append("SdkAssembly is typeof(Microsoft.Xrm.Sdk.Entity).Assembly ")
            .Append(ReferenceEquals(assembly, typeof(Entity).Assembly) ? "true" : "false").Append('\n');

        async Task HostAsync(string mode, WebApplicationFactory<Program> app, HttpClient client)
        {
            text.Append("=== mode ").Append(mode).Append(" ===\n");
            var request = new HttpRequestMessage(HttpMethod.Get, "/admin/health");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, client.BaseAddress!.ToString()));
            var response = await client.SendAsync(request);
            text.Append("GET /admin/health status ").Append(I((int)response.StatusCode)).Append('\n');
            var health = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            foreach (var key in new[] { "sdkMode", "sdkVersion" })
                text.Append(key).Append(' ').Append(health[key] is { } node ? node.GetValueKind() + " " + Masked(node.ToString()) : "null").Append('\n');
            var checks = await app.Services.GetRequiredService<DoctorReport>().GetAsync(default);
            var sdk = checks.Where(c => c.Name == "sdk").ToList();
            text.Append("doctor sdk checks ").Append(I(sdk.Count)).Append('\n');
            foreach (var check in sdk) text.Append("doctor sdk ").Append(check.Status).Append(' ').Append(Masked(check.Detail)).Append('\n');
        }

        await HostAsync("standard", fx.App, fx.Client);
        await using (var none = fx.WithOwnDatabase(b => b.UseSetting("Sdk:Mode", "none")))
        {
            using var client = none.CreateClient();
            await HostAsync("none", none, client);
        }
        AssertTwin("sdk-assembly.txt", text.ToString());
    }

    private static void AssertTwin(string name, string text) => CoreDump.AssertGolden(name, text, TwinDirectory);
}
