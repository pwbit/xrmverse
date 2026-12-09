using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The probe of the solution export, written on the code before the export reads the model (S.2g2a, Decision 1): what <c>ExportSolution</c> writes
/// for <c>s2g2unmanaged</c> as imported, for <c>s2g2built</c> (an unmanaged solution built through the Web API, so the export reads the
/// store, not a kept file), for <c>XrmverseFixture</c> and for the real exports after their import; each exported file imported into a
/// second organization and exported again, the two compared entry by entry; the export refusals, each built in SQL. It writes
/// <c>export.txt</c> under <c>tests/fixtures/solution-transfer-golden/</c> (<see cref="CoreDump.AssertGolden"/>: written once, never
/// rewritten). The test runs on organization databases of its own, dropped when it ends.
/// </summary>
[Collection("xrmd")]
public sealed class SolutionExportProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "solution-transfer-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Ns = "Microsoft.Dynamics.CRM";

    /// <summary>The solution the probe builds through the Web API, and its tables.</summary>
    private const string Built = "s2g2built", Item = "new_s2g2bitem", Other = "new_s2g2bother", Choice = "new_s2g2bchoice";

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// An entry by its length and SHA-256; an assembly built with the tests, whose bytes change from one build to the next, by its
    /// name.
    /// </summary>
    private static string Digest(byte[] bytes) => SolutionImportProbeTests.BuiltAssemblyName(bytes)
        ?? string.Create(CultureInfo.InvariantCulture, $"{bytes.Length} bytes, sha256 {Convert.ToHexString(SHA256.HashData(bytes))[..16]}");

    private static byte[] RealExport(string file) => File.ReadAllBytes(Path.Combine(System.AppContext.BaseDirectory, "fixtures", "solutions", "RealExports", file));

    private static string ProbeFile(string path) =>
        File.ReadAllText(Path.Combine(System.AppContext.BaseDirectory, "fixtures", "solutions", "S2g2Probe", "s2g2unmanaged", path));

    /// <summary><paramref name="text"/> naming the built tables in place of the probe's (<c>new_s2g2item</c>, <c>new_s2g2other</c>).</summary>
    private static string Renamed(string text) =>
        text.Replace("new_s2g2item", Item, StringComparison.Ordinal).Replace("new_s2g2other", Other, StringComparison.Ordinal);

    // ==== the zip ===================================================================================================================

    /// <summary>The entries of <paramref name="file"/> by name (ordinal order).</summary>
    private static SortedDictionary<string, byte[]> Entries(byte[] file)
    {
        var entries = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        using var zip = new ZipArchive(new MemoryStream(file), ZipArchiveMode.Read);
        foreach (var entry in zip.Entries)
        {
            using var stream = entry.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            entries[entry.FullName] = copy.ToArray();
        }
        return entries;
    }

    /// <summary>The entries written as text: the manifest, the customizations and the content types.</summary>
    private static bool IsText(string entry) => entry is "solution.xml" or "customizations.xml" or "[Content_Types].xml";

    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes).TrimStart('﻿').ReplaceLineEndings("\n");

    /// <summary>
    /// An exported file as the golden writes it: each entry in ordinal order, <c>solution.xml</c>, <c>customizations.xml</c> and
    /// <c>[Content_Types].xml</c> as their text (the golden's normalisation applies), every other entry by path, length and SHA-256.
    /// </summary>
    private static string FileText(byte[] file)
    {
        var text = new StringBuilder();
        try
        {
            foreach (var (name, bytes) in Entries(file))
            {
                text.Append("    entry ").Append(name).Append(": ");
                if (IsText(name)) text.Append(I(bytes.Length)).Append(" bytes\n      ").Append(Text(bytes).Replace("\n", "\n      ", StringComparison.Ordinal)).Append('\n');
                else text.Append(Digest(bytes)).Append('\n');
            }
        }
        catch (InvalidDataException)
        {
            text.Append("    not a zip: ").Append(Digest(file)).Append('\n');
        }
        return text.ToString();
    }

    /// <summary>
    /// The two exports of one solution compared entry by entry: a text entry after the normalisation of the golden (each export with
    /// its own numbering of ids), any other by its bytes; <c>same</c>, or the digests of the two normalised texts and the second export's
    /// lines between the lines the two have in common at the start and at the end (the first export's text is in the golden above).
    /// </summary>
    private string Compare(byte[] first, byte[] second)
    {
        var a = Entries(first);
        var b = Entries(second);
        var text = new StringBuilder();
        foreach (var name in a.Keys.Union(b.Keys).Order(StringComparer.Ordinal))
        {
            text.Append("    entry ").Append(name).Append(": ");
            if (!a.TryGetValue(name, out var x)) text.Append("only in the second export: ").Append(Digest(b[name])).Append('\n');
            else if (!b.TryGetValue(name, out var y)) text.Append("only in the first export: ").Append(Digest(x)).Append('\n');
            else if (x.AsSpan().SequenceEqual(y)) text.Append("same bytes\n");
            else if (!IsText(name)) text.Append("differs: ").Append(Digest(x)).Append(" then ").Append(Digest(y)).Append('\n');
            else
            {
                var left = new SolutionImportProbeTests.Names(fx).Normalize(Text(x)).Split('\n');
                var right = new SolutionImportProbeTests.Names(fx).Normalize(Text(y)).Split('\n');
                if (left.SequenceEqual(right, StringComparer.Ordinal))
                {
                    text.Append("same after the normalisation\n");
                    continue;
                }
                var start = 0;
                while (start < left.Length && start < right.Length && left[start] == right[start]) start++;
                var end = 0;
                while (end < left.Length - start && end < right.Length - start && left[^(end + 1)] == right[^(end + 1)]) end++;
                var reordered = Without(left, right).Count == 0 && Without(right, left).Count == 0;
                text.Append(reordered ? "the same lines in another order" : "differs").Append("; normalised, sha256 ").Append(Hash(left))
                    .Append(" then ").Append(Hash(right)).Append("; lines ").Append(I(start + 1)).Append(" to ").Append(I(left.Length - end))
                    .Append(" of the first (above, ").Append(I(left.Length)).Append(" lines) are, in the second (").Append(I(right.Length))
                    .Append(" lines), lines ").Append(I(start + 1)).Append(" to ").Append(I(right.Length - end)).Append(":\n");
                foreach (var line in right[start..^end]) text.Append("      + ").Append(Compact(line)).Append('\n');
            }
        }
        return text.ToString();
    }

    private static string Hash(string[] lines) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))))[..16];

    /// <summary>A line longer than 400 characters as its first 200, its length and its digest.</summary>
    private static string Compact(string line) => line.Length <= 400 ? line
        : line[..200] + " ... {" + I(line.Length) + " chars, sha256 " + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(line)))[..16] + "}";

    /// <summary>The lines of <paramref name="lines"/> that <paramref name="other"/> lacks, counted as a multiset, in their order.</summary>
    private static List<string> Without(string[] lines, string[] other)
    {
        var counts = other.GroupBy(l => l, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var line in lines)
            if (counts.TryGetValue(line, out var count) && count > 0) counts[line] = count - 1;
            else result.Add(line);
        return result;
    }

    /// <summary>The unique name in the manifest of <paramref name="file"/>.</summary>
    private static string UniqueName(byte[] file) =>
        XDocument.Parse(Text(Entries(file)["solution.xml"])).Root!.Element("SolutionManifest")!.Element("UniqueName")!.Value;

    // ==== the cases =================================================================================================================

    /// <summary>The files the test imports or exports, each with the name the golden gives it in place of its base64; an export's without its digest.</summary>
    private readonly List<(string Name, byte[] File, bool Exported)> _files = [];

    /// <summary><paramref name="text"/> with each known file in base64 written by its name (also JSON-escaped).</summary>
    private string Files(string text)
    {
        foreach (var (name, file, exported) in _files)
        {
            var base64 = Convert.ToBase64String(file);
            // An exported zip carries the time of the export in its entries: it is named without its digest.
            var label = exported ? "{file " + name + "}" : SolutionImportProbeTests.FileText(name, file);
            text = text.Replace(base64, label, StringComparison.Ordinal)
                .Replace(base64.Replace("+", "\\u002B", StringComparison.Ordinal), label, StringComparison.Ordinal);
        }
        return SolutionImportProbeTests.WithoutBuiltContent(text);
    }

    /// <summary>One import over the Web API as the administrator: the file by name in the final text, the options, the answer.</summary>
    private async Task ImportAsync(SolutionImportProbeTests.Org org, WebApiComputeProbeTests.Dump dump, string name, byte[] file, Guid jobId,
        bool publishWorkflows = false)
    {
        if (!_files.Any(f => f.File == file)) _files.Add((name, file, false));
        var body = new JsonObject { ["CustomizationFile"] = Convert.ToBase64String(file), ["ImportJobId"] = jobId.ToString("D") };
        if (publishWorkflows) body["PublishWorkflows"] = true;
        await dump.CaseAsync("ImportSolution " + name + (publishWorkflows ? " with PublishWorkflows" : ""), HttpMethod.Post, Api + "ImportSolution",
            body.ToJsonString(), "application/json");
        org.Cache.Invalidate();
    }

    /// <summary>
    /// One export over the Web API as the administrator: the answer (its file by name), then the file's entries; returns the file, or
    /// null when the export is refused.
    /// </summary>
    private async Task<byte[]?> ExportAsync(WebApiComputeProbeTests.Dump dump, string solution, string fileName)
    {
        var (status, body) = await dump.CaseAsync("ExportSolution " + solution, HttpMethod.Post, Api + "ExportSolution",
            new JsonObject { ["SolutionName"] = solution, ["Managed"] = false }.ToJsonString(), "application/json");
        if (status != HttpStatusCode.OK) return null;
        var file = Convert.FromBase64String(JsonNode.Parse(body)!["ExportSolutionFile"]!.GetValue<string>());
        _files.Add((fileName, file, true));
        dump.Text.Append(FileText(file));
        return file;
    }

    private static string Label(string text) =>
        new JsonObject { ["LocalizedLabels"] = new JsonArray(new JsonObject { ["Label"] = text, ["LanguageCode"] = 1033 }) }.ToJsonString();

    private static JsonNode L(string text) => JsonNode.Parse(Label(text))!;

    private static JsonObject None() => new() { ["Value"] = "None" };

    private static JsonObject Column(string type, string name, string label, params (string Name, JsonNode? Value)[] extra)
    {
        var column = new JsonObject
        {
            ["@odata.type"] = $"{Ns}.{type}", ["LogicalName"] = name, ["SchemaName"] = name, ["DisplayName"] = L(label), ["RequiredLevel"] = None(),
        };
        foreach (var (key, value) in extra) column[key] = value;
        return column;
    }

    private static JsonObject Table(string name, string label) => new()
    {
        ["@odata.type"] = $"{Ns}.EntityMetadata", ["LogicalName"] = name, ["SchemaName"] = name, ["DisplayName"] = L(label),
        ["DisplayCollectionName"] = L(label + "s"), ["OwnershipType"] = "UserOwned", ["HasNotes"] = false, ["HasActivities"] = false,
        ["Attributes"] = new JsonArray(Column("StringAttributeMetadata", "new_name", "Name", ("IsPrimaryName", true), ("MaxLength", 100))),
    };

    private static JsonObject OneToMany(string schemaName, string referenced, string referencing, string lookup, string label) => new()
    {
        ["@odata.type"] = $"{Ns}.OneToManyRelationshipMetadata", ["SchemaName"] = schemaName, ["ReferencedEntity"] = referenced,
        ["ReferencedAttribute"] = referenced + "id", ["ReferencingEntity"] = referencing,
        ["Lookup"] = Column("LookupAttributeMetadata", lookup, label),
    };

    /// <summary>
    /// <c>s2g2built</c>, made through the Web API as the administrator with <c>MSCRM.SolutionUniqueName</c>: every component kind of
    /// <c>s2g2unmanaged</c>, each request and its answer; the app module components, the entity map and the custom control are refused (import
    /// only).
    /// </summary>
    /// <returns>The ids of the view, the chart, the web resource and the app module.</returns>
    private static async Task<(Guid View, Guid Chart, Guid Resource, Guid App)> BuildAsync(SolutionImportProbeTests.Org org, WebApiComputeProbeTests.Dump dump)
    {
        (string, string)[] inBuilt = [("MSCRM.SolutionUniqueName", Built)];
        var publisher = (Guid)(await TestSql.ScalarAsync(org.ConnectionString, "SELECT publisherid FROM data.publisher WHERE uniquename = N'testpublisherpb'"))!;
        var businessUnit = await SecurityTestHelper.RootBusinessUnitAsync(org.ConnectionString);
        Task Post(string label, string path, JsonNode body, bool inSolution = true) =>
            dump.CaseAsync(label, HttpMethod.Post, Api + path, body.ToJsonString(), "application/json", null, null, inSolution ? inBuilt : []);
        string Entity(string table) => $"EntityDefinitions(LogicalName='{table}')/Attributes";

        dump.Section("s2g2built: made through the Web API");
        await Post("POST solutions", "solutions", new JsonObject
        {
            ["solutionid"] = org.Take("solution s2g2built").ToString("D"), ["uniquename"] = Built, ["friendlyname"] = "S2g2 built", ["version"] = "1.0.0.0",
            ["publisherid@odata.bind"] = $"/publishers({publisher:D})",
        }, inSolution: false);
        await Post("POST GlobalOptionSetDefinitions", "GlobalOptionSetDefinitions", new JsonObject
        {
            ["@odata.type"] = $"{Ns}.OptionSetMetadata", ["Name"] = Choice, ["DisplayName"] = L("S2g2 built choice"), ["IsGlobal"] = true,
            ["OptionSetType"] = "Picklist",
            ["Options"] = new JsonArray(new JsonObject { ["Value"] = 100010000, ["Label"] = L("One") }, new JsonObject { ["Value"] = 100010001, ["Label"] = L("Two") }),
        });
        await Post("POST EntityDefinitions " + Item, "EntityDefinitions", Table(Item, "S2g2 built item"));
        await Post("POST EntityDefinitions " + Other, "EntityDefinitions", Table(Other, "S2g2 built other"));
        await Post("POST Attributes, money", Entity(Other), Column("MoneyAttributeMetadata", "new_s2g2amount", "Amount", ("Precision", 2)));
        await Post("POST RelationshipDefinitions, 1:N item to other", "RelationshipDefinitions",
            OneToMany("new_s2g2bitem_new_s2g2bother", Item, Other, "new_s2g2bitemid", "Item"));
        await Post("POST Attributes, money, secured", Entity(Item), Column("MoneyAttributeMetadata", "new_s2g2price", "Price", ("Precision", 2), ("IsSecured", true)));
        await Post("POST Attributes, rollup", Entity(Item), Column("MoneyAttributeMetadata", "new_s2g2total", "Total", ("Precision", 2), ("SourceType", 2),
            ("FormulaDefinition", Renamed(ProbeFile("Formulas/new_s2g2item-new_s2g2total.xaml")))));
        await Post("POST Attributes, calculated", Entity(Item), Column("DecimalAttributeMetadata", "new_s2g2calc", "Calc", ("Precision", 2), ("SourceType", 1),
            ("FormulaDefinition", Renamed(ProbeFile("Formulas/new_s2g2item-new_s2g2calc.xaml")))));
        await Post("POST Attributes, formula", Entity(Item), Column("StringAttributeMetadata", "new_s2g2formula", "Formula", ("MaxLength", 100), ("SourceType", 3),
            ("FormulaDefinition", "Upper(new_name)")));
        await Post("POST Attributes, primary image", Entity(Item), Column("ImageAttributeMetadata", "new_s2g2image", "Image", ("IsPrimaryImage", true)));
        await Post("POST Attributes, multi-select bound to the global choice", Entity(Item), Column("MultiSelectPicklistAttributeMetadata", "new_s2g2multi", "Multi",
            ("GlobalOptionSet@odata.bind", $"/GlobalOptionSetDefinitions(Name='{Choice}')")));
        await Post("POST RelationshipDefinitions, 1:N other to item", "RelationshipDefinitions",
            OneToMany("new_s2g2bother_new_s2g2bitem", Other, Item, "new_s2g2lookupid", "Lookup"));
        await Post("POST RelationshipDefinitions, N:N item and account", "RelationshipDefinitions", new JsonObject
        {
            ["@odata.type"] = $"{Ns}.ManyToManyRelationshipMetadata", ["SchemaName"] = "new_s2g2bitem_account", ["Entity1LogicalName"] = Item,
            ["Entity2LogicalName"] = "account", ["IntersectEntityName"] = "new_s2g2bitem_account",
        });
        await Post("POST Attributes, a column of account", Entity("account"), Column("StringAttributeMetadata", "new_s2g2bnote", "Built note", ("MaxLength", 100)));
        org.Cache.Invalidate();

        var role = org.Take("role s2g2 built role");
        await Post("POST roles", "roles", new JsonObject
        {
            ["roleid"] = role.ToString("D"), ["name"] = "s2g2 built role", ["businessunitid@odata.bind"] = $"/businessunits({businessUnit:D})",
        });
        var privileges = new JsonArray();
        foreach (var (verb, depth) in new[] { ("Read", "Global"), ("Write", "Local") })
        {
            var id = await TestSql.ScalarAsync(org.ConnectionString, "SELECT privilegeid FROM data.privilege WHERE LOWER(name) = @n", ("@n", $"prv{verb.ToLowerInvariant()}{Item}"));
            privileges.Add(new JsonObject { ["Depth"] = depth, ["PrivilegeId"] = id is Guid g ? g.ToString("D") : null, ["BusinessUnitId"] = businessUnit.ToString("D") });
        }
        await Post("POST roles(…)/AddPrivilegesRole", $"roles({role:D})/{Ns}.AddPrivilegesRole", new JsonObject { ["Privileges"] = privileges }, inSolution: false);
        var profile = org.Take("profile s2g2 built profile");
        await Post("POST fieldsecurityprofiles", "fieldsecurityprofiles", new JsonObject { ["fieldsecurityprofileid"] = profile.ToString("D"), ["name"] = "s2g2 built profile" });
        await Post("POST fieldpermissions", "fieldpermissions", new JsonObject
        {
            ["fieldpermissionid"] = org.Take("field permission (built)").ToString("D"), ["fieldsecurityprofileid@odata.bind"] = $"/fieldsecurityprofiles({profile:D})",
            ["entityname"] = Item, ["attributelogicalname"] = "new_s2g2price", ["canread"] = 4, ["canupdate"] = 4, ["cancreate"] = 0,
        });
        var resource = org.Take("web resource new_/s2g2built.js");
        await Post("POST webresourceset", "webresourceset", new JsonObject
        {
            ["webresourceid"] = resource.ToString("D"), ["name"] = "new_/s2g2built.js", ["displayname"] = "s2g2built.js", ["webresourcetype"] = 3,
            ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("// s2g2 built\nfunction s2g2Icon() { return null; }\n")),
        });
        var view = org.Take("view s2g2 built view");
        await Post("POST savedqueries", "savedqueries", new JsonObject
        {
            ["savedqueryid"] = view.ToString("D"), ["name"] = "s2g2 built view", ["returnedtypecode"] = Item, ["querytype"] = 0,
            ["fetchxml"] = $"<fetch version=\"1.0\" mapping=\"logical\"><entity name=\"{Item}\"><attribute name=\"{Item}id\" /><attribute name=\"new_name\" /><order attribute=\"new_name\" descending=\"false\" /></entity></fetch>",
            ["layoutxml"] = $"<grid name=\"resultset\" jump=\"new_name\" select=\"1\" icon=\"1\" preview=\"1\"><row name=\"result\" id=\"{Item}id\"><cell name=\"new_name\" width=\"150\" imageproviderwebresource=\"$webresource:new_/s2g2built.js\" imageproviderfunctionname=\"s2g2Icon\" /></row></grid>",
        });
        var chart = org.Take("chart s2g2 built chart");
        await Post("POST savedqueryvisualizations", "savedqueryvisualizations", new JsonObject
        {
            ["savedqueryvisualizationid"] = chart.ToString("D"), ["name"] = "s2g2 built chart", ["primaryentitytypecode"] = Item,
            ["webresourceid@odata.bind"] = $"/webresourceset({resource:D})",
        });
        await Post("POST sitemaps", "sitemaps", new JsonObject
        {
            ["sitemapid"] = org.Take("site map new_s2g2bapp").ToString("D"), ["sitemapname"] = "S2g2 built app", ["sitemapnameunique"] = "new_s2g2bapp",
            ["sitemapxml"] = $"<SiteMap IntroducedVersion=\"7.0.0.0\"><Area Id=\"new_s2g2barea\" ShowGroups=\"true\"><Titles><Title LCID=\"1033\" Title=\"S2g2 built\" /></Titles><Group Id=\"new_s2g2bgroup\" IsProfile=\"false\"><Titles><Title LCID=\"1033\" Title=\"Items\" /></Titles><SubArea Id=\"new_s2g2bsubarea\" Entity=\"{Item}\" Client=\"All\" AvailableOffline=\"true\" PassParams=\"false\" Sku=\"All,OnPremise,Live,SPLA\" /></Group></Area></SiteMap>",
        });
        var app = org.Take("app module new_s2g2bapp");
        await Post("POST appmodules", "appmodules", new JsonObject
        {
            ["appmoduleid"] = app.ToString("D"), ["name"] = "S2g2 built app", ["uniquename"] = "new_s2g2bapp",
            ["clienttype"] = 4, ["formfactor"] = 1, ["navigationtype"] = 0, ["description"] = "The app of s2g2built.", ["webresourceid"] = resource.ToString("D"),
        });
        await Post("POST appmodulecomponents (import only)", "appmodulecomponents", new JsonObject { ["componenttype"] = 1 });
        await Post("POST workflows, a classic workflow", "workflows", new JsonObject
        {
            ["workflowid"] = org.Take("workflow s2g2 built process").ToString("D"), ["name"] = "s2g2 built process", ["type"] = 1, ["category"] = 0, ["mode"] = 1,
            ["scope"] = 1, ["primaryentity"] = Item, ["triggeroncreate"] = true,
            ["xaml"] = Renamed(ProbeFile("Workflows/s2g2process-D0D0D0D0-0000-4000-8000-000052C20919.xaml")),
        });
        await Post("POST workflows, an action", "workflows", new JsonObject
        {
            ["workflowid"] = org.Take("workflow s2g2 built action").ToString("D"), ["name"] = "s2g2 built action", ["uniquename"] = "s2g2baction", ["type"] = 1,
            ["category"] = 3, ["mode"] = 0, ["scope"] = 4, ["primaryentity"] = Item,
            ["xaml"] = Renamed(ProbeFile("Workflows/s2g2action-D0D0D0D0-0000-4000-8000-000052C20920.xaml")),
        });
        var api = org.Take("custom api new_s2g2bapi");
        await Post("POST customapis", "customapis", new JsonObject
        {
            ["customapiid"] = api.ToString("D"), ["uniquename"] = "new_s2g2bapi", ["name"] = "new_s2g2bapi", ["displayname"] = "new_s2g2bapi",
            ["bindingtype"] = 0, ["isfunction"] = false, ["allowedcustomprocessingsteptype"] = 0,
        });
        await Post("POST customapirequestparameters", "customapirequestparameters", new JsonObject
        {
            ["customapirequestparameterid"] = org.Take("parameter Text (built)").ToString("D"), ["uniquename"] = "Text", ["name"] = "Text",
            ["displayname"] = "The text", ["type"] = 10, ["isoptional"] = false, ["CustomAPIId@odata.bind"] = $"/customapis({api:D})",
        });
        await Post("POST customapiresponseproperties", "customapiresponseproperties", new JsonObject
        {
            ["customapiresponsepropertyid"] = org.Take("property TextOut (built)").ToString("D"), ["uniquename"] = "TextOut", ["name"] = "TextOut",
            ["displayname"] = "The text out", ["type"] = 10, ["CustomAPIId@odata.bind"] = $"/customapis({api:D})",
        });
        var setting = org.Take("environment variable new_s2g2bsetting");
        await Post("POST environmentvariabledefinitions", "environmentvariabledefinitions", new JsonObject
        {
            ["environmentvariabledefinitionid"] = setting.ToString("D"), ["schemaname"] = "new_s2g2bsetting", ["displayname"] = "S2g2 built setting",
            ["description"] = "The s2g2 built setting", ["type"] = 100000000, ["defaultvalue"] = "default",
        });
        await Post("POST environmentvariablevalues", "environmentvariablevalues", new JsonObject
        {
            ["environmentvariablevalueid"] = org.Take("environment variable value (built)").ToString("D"), ["schemaname"] = "new_s2g2bsetting_value",
            ["value"] = "s2g2 built value", ["EnvironmentVariableDefinitionId@odata.bind"] = $"/environmentvariabledefinitions({setting:D})",
        });
        await Post("POST entitymaps (import only)", "entitymaps", new JsonObject { ["sourceentityname"] = Other, ["targetentityname"] = Item });
        await Post("POST customcontrols (import only)", "customcontrols", new JsonObject { ["name"] = "new_s2g2b.Control", ["compatibledatatypes"] = "SingleLine.Text" });
        org.Cache.Invalidate();
        return (view, chart, resource, app);
    }

    /// <summary>One refusal: a solution holding one component, broken in SQL before the export and mended after it.</summary>
    private sealed record Refusal(string Label, int ComponentType, Guid Id, string Table, string Column, object? Broken);

    /// <summary>
    /// The export refusals not already in <c>webapi-solution-golden</c>, each on a solution of its own (<c>s2g2refusal{n}</c>) holding
    /// the one component, broken in SQL: the answer, then the component mended.
    /// </summary>
    private static async Task RefusalsAsync(SolutionImportProbeTests.Org org, WebApiComputeProbeTests.Dump dump, Guid view, Guid chart, Guid resource)
    {
        dump.Section("the export refusals, each built in SQL");
        var publisher = (Guid)(await TestSql.ScalarAsync(org.ConnectionString, "SELECT publisherid FROM data.publisher WHERE uniquename = N'testpublisherpb'"))!;
        // XrmverseFixture's form of xv_project, its assembly Xrmd.TestPlugins and its step on Create.
        var form = new Guid("6b1c3f4e-1a2b-4c3d-8e9f-0a1b2c3d4e32");
        var assembly = new Guid("6b1c3f4e-1a2b-4c3d-8e9f-0a1b2c3d4e10");
        var step = new Guid("6b1c3f4e-1a2b-4c3d-8e9f-0a1b2c3d4e21");
        org.Names.Name(form, "form of XrmverseFixture");
        org.Names.Name(assembly, "assembly of XrmverseFixture");
        org.Names.Name(step, "step of XrmverseFixture");
        Refusal[] refusals =
        [
            new("a view with no entity", 26, view, "savedquery", "returnedtypecode", null),
            new("a form with no entity", 60, form, "systemform", "objecttypecode", null),
            new("a chart with no entity", 59, chart, "savedqueryvisualization", "primaryentitytypecode", null),
            new("a web resource with no type", 61, resource, "webresource", "webresourcetype", null),
            new("a web resource whose content is not base64", 61, resource, "webresource", "content", "not base64!"),
            new("a plug-in assembly not stored in the database", 91, assembly, "pluginassembly", "sourcetype", 1),
            new("a step with no message", 92, step, "sdkmessageprocessingstep", "sdkmessageid", null),
            new("a step with no plug-in type", 92, step, "sdkmessageprocessingstep", "plugintypeid", null),
            new("a process with no XAML", 29, SolutionImportProbeTests.Fixed(919), "workflow", "xaml", null),
        ];
        var n = 0;
        foreach (var refusal in refusals)
        {
            var solution = "s2g2refusal" + I(++n);
            dump.Line($"--- {refusal.Label}: {solution} holds it; data.{refusal.Table}.{refusal.Column} set to {SolutionImportProbeTests.Cell(refusal.Broken)} in SQL");
            await dump.CaseAsync("POST solutions " + solution, HttpMethod.Post, Api + "solutions", new JsonObject
            {
                ["solutionid"] = org.Take("solution " + solution).ToString("D"), ["uniquename"] = solution, ["friendlyname"] = solution, ["version"] = "1.0.0.0",
                ["publisherid@odata.bind"] = $"/publishers({publisher:D})",
            }.ToJsonString(), "application/json");
            await dump.CaseAsync("AddSolutionComponent", HttpMethod.Post, Api + "AddSolutionComponent", new JsonObject
            {
                ["ComponentId"] = refusal.Id.ToString("D"), ["ComponentType"] = refusal.ComponentType, ["SolutionUniqueName"] = solution,
                ["AddRequiredComponents"] = false,
            }.ToJsonString(), "application/json");
            var key = refusal.Table + "id";
            var before = await TestSql.ScalarAsync(org.ConnectionString, $"SELECT {refusal.Column} FROM data.{refusal.Table} WHERE {key} = @id", ("@id", refusal.Id));
            await TestSql.ExecAsync(org.ConnectionString, $"UPDATE data.{refusal.Table} SET {refusal.Column} = @v WHERE {key} = @id", ("@v", refusal.Broken), ("@id", refusal.Id));
            try
            {
                await dump.CaseAsync("ExportSolution " + solution, HttpMethod.Post, Api + "ExportSolution",
                    new JsonObject { ["SolutionName"] = solution, ["Managed"] = false }.ToJsonString(), "application/json");
            }
            finally
            {
                await TestSql.ExecAsync(org.ConnectionString, $"UPDATE data.{refusal.Table} SET {refusal.Column} = @v WHERE {key} = @id", ("@v", before), ("@id", refusal.Id));
            }
        }
    }

    // ==== Exports_are_todays ========================================================================================================

    /// <summary>
    /// <c>export.txt</c>, an organization on the Microsoft SDK: <c>s2g2unmanaged</c> imported, then exported; <c>s2g2built</c> made through
    /// the Web API, then exported; <c>XrmverseFixture</c>, its <c>RealExportShapes</c> overlay, <c>xrmCalcTest</c> and <c>xrmdWfTest</c> (with <c>PublishWorkflows</c>) each
    /// imported, then exported. Each export's entries (<see cref="FileText"/>). Then each exported file imported into a second
    /// organization and exported again, the two exports compared (<see cref="Compare"/>). Last, in the first organization, the export
    /// refusals (<see cref="RefusalsAsync"/>).
    /// </summary>
    [Fact]
    public async Task Exports_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        using var client = kit.CreateClient();
        var org = new SolutionImportProbeTests.Org(fx, kit.Services, kit.ConnectionString, client, 2000, 2499);
        await org.StartAsync();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        var n = 0;
        Guid Job(SolutionImportProbeTests.Org o) => o.Take("import job " + I(++n));

        var exports = new List<(string Solution, string Name, string FileName, byte[] File, bool PublishWorkflows)>();
        async Task ImportThenExport(string name, byte[] file, bool publishWorkflows)
        {
            var solution = UniqueName(file);
            dump.Section(name);
            await ImportAsync(org, dump, name, file, Job(org), publishWorkflows);
            // The overlay's solution has the fixture's name: its export is named after the file imported last.
            var fileName = exports.Any(e => e.Solution == solution) ? $"the export of {solution} after {name}" : "the export of " + solution;
            if (await ExportAsync(dump, solution, fileName) is { } exported) exports.Add((solution, name, fileName, exported, publishWorkflows));
        }

        await ImportThenExport("s2g2unmanaged 1.0.0.0", SolutionImportProbeTests.UnmanagedFile(), false);
        var (view, chart, resource, app) = await BuildAsync(org, dump);
        var built = await ExportAsync(dump, Built, "the export of " + Built);
        if (built is null)
        {
            // An app module made through the Web API has no descriptor: without it, the rest of the solution is exported.
            await dump.CaseAsync("RemoveSolutionComponent, the app module", HttpMethod.Post, Api + "RemoveSolutionComponent", new JsonObject
            {
                ["SolutionComponent"] = new JsonObject { ["@odata.type"] = $"{Ns}.solutioncomponent", ["solutioncomponentid"] = app.ToString("D") },
                ["ComponentType"] = 80, ["SolutionUniqueName"] = Built,
            }.ToJsonString(), "application/json");
            built = await ExportAsync(dump, Built, "the export of " + Built);
        }
        if (built is not null) exports.Add((Built, Built, "the export of " + Built, built, false));
        await ImportThenExport("XrmverseFixture", SolutionImportProbeTests.Rezip(SolutionFixtureZip.Build()), false);
        await ImportThenExport("XrmverseFixture with the RealExportShapes overlay", SolutionImportProbeTests.Rezip(SolutionFixtureZip.BuildWithRealShapes()), false);
        await ImportThenExport("xrmCalcTest_1_0_0_4.zip", RealExport("xrmCalcTest_1_0_0_4.zip"), false);
        await ImportThenExport("xrmdWfTest_1_0_0_2.zip", RealExport("xrmdWfTest_1_0_0_2.zip"), true);

        await using var second = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        using var secondClient = second.CreateClient();
        var again = new SolutionImportProbeTests.Org(fx, second.Services, second.ConnectionString, secondClient, 2500, 2999);
        await again.StartAsync();
        var roundTrip = new WebApiComputeProbeTests.Dump(fx, secondClient);
        foreach (var (solution, name, fileName, file, publishWorkflows) in exports)
        {
            roundTrip.Section($"the round trip of {name}: its export imported into a second organization, then exported again");
            await ImportAsync(again, roundTrip, fileName, file, Job(again), publishWorkflows);
            var (status, body) = await roundTrip.CaseAsync("ExportSolution " + solution, HttpMethod.Post, Api + "ExportSolution",
                new JsonObject { ["SolutionName"] = solution, ["Managed"] = false }.ToJsonString(), "application/json");
            if (status != HttpStatusCode.OK) continue;
            var exported = Convert.FromBase64String(JsonNode.Parse(body)!["ExportSolutionFile"]!.GetValue<string>());
            _files.Add(("the second " + fileName["the ".Length..], exported, true));
            roundTrip.Line("  the two exports, entry by entry:");
            roundTrip.Text.Append(Compare(file, exported));
        }

        await RefusalsAsync(org, dump, view, chart, resource);

        CoreDump.AssertGolden("export.txt", org.Names.Normalize(Files(dump.Text.ToString())) + again.Names.Normalize(Files(roundTrip.Text.ToString())), Golden);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{nameof(Exports_are_todays)}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));
    }

    // ==== Exports_of_openproject365_are_todays ======================================================================================

    /// <summary>
    /// <c>export-openproject365.txt</c>, for an export that is not public (skipped where it is missing): <c>OpenProject365_1_0_1_1.zip</c>
    /// imported into an organization on the Microsoft SDK, then exported (its entries, <see cref="FileText"/>); the exported file
    /// imported into a second organization and exported again, the two exports compared (<see cref="Compare"/>).
    /// </summary>
    [OpenProject365Fact]
    public async Task Exports_of_openproject365_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        using var client = kit.CreateClient();
        var org = new SolutionImportProbeTests.Org(fx, kit.Services, kit.ConnectionString, client, 3000, 3249);
        await org.StartAsync();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        var file = RealExport("OpenProject365_1_0_1_1.zip");
        var solution = UniqueName(file);
        dump.Section("OpenProject365_1_0_1_1.zip");
        await ImportAsync(org, dump, "OpenProject365_1_0_1_1.zip", file, org.Take("import job 1"));
        var exported = await ExportAsync(dump, solution, "the export of " + solution);

        await using var second = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        using var secondClient = second.CreateClient();
        var again = new SolutionImportProbeTests.Org(fx, second.Services, second.ConnectionString, secondClient, 3250, 3499);
        await again.StartAsync();
        var roundTrip = new WebApiComputeProbeTests.Dump(fx, secondClient);
        if (exported is not null)
        {
            roundTrip.Section("the round trip of OpenProject365_1_0_1_1.zip: its export imported into a second organization, then exported again");
            await ImportAsync(again, roundTrip, "the export of " + solution, exported, again.Take("import job 1"));
            var (status, body) = await roundTrip.CaseAsync("ExportSolution " + solution, HttpMethod.Post, Api + "ExportSolution",
                new JsonObject { ["SolutionName"] = solution, ["Managed"] = false }.ToJsonString(), "application/json");
            if (status == HttpStatusCode.OK)
            {
                var secondExport = Convert.FromBase64String(JsonNode.Parse(body)!["ExportSolutionFile"]!.GetValue<string>());
                _files.Add(("the second export of " + solution, secondExport, true));
                roundTrip.Line("  the two exports, entry by entry:");
                roundTrip.Text.Append(Compare(exported, secondExport));
            }
        }
        CoreDump.AssertGolden("export-openproject365.txt",
            org.Names.Normalize(Files(dump.Text.ToString())) + again.Names.Normalize(Files(roundTrip.Text.ToString())), Golden);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{nameof(Exports_of_openproject365_are_todays)}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));
    }
}
