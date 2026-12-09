using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Solution;
using Xrmd.Security;
using Xrmd.Solution.Layers;
using Xrmd.WebApi.Tests;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using Label = Microsoft.Xrm.Sdk.Label;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6d2: the probes of the Web API routes of <see cref="Xrmd.WebApi.MetadataController"/> (<c>EntityDefinitions</c>,
/// <c>GlobalOptionSetDefinitions</c>, <c>RelationshipDefinitions</c>, <c>CreateCustomerRelationships</c> and their writes), written on the
/// code before the controller moves onto the model; the later work keeps them green with the goldens unchanged. Each probe writes, per
/// case, the request (method, path, the headers that matter, the body) once, then the answer of each caller (status, the headers the route
/// sets, the body), to its own file under <c>tests/fixtures/metadata-route-golden/</c> (<see cref="CoreDump.AssertGolden"/>: written once,
/// never rewritten). <c>reads.txt</c>: the reads; <c>bodies.txt</c>: the bodies of the write routes and their URL keys; <c>creates.txt</c>:
/// the checks of the two creates and the rows they leave. Every test runs on an organization database of its own (metadata writes reload
/// the metadata cache of the organization they run on), with fixed names and fixed ids.
/// </summary>
[Collection("xrmd")]
public sealed class WebApiMetadataRouteProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "metadata-route-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Ns = "Microsoft.Dynamics.CRM.";
    private const string Json = "application/json";

    /// <summary>The kept table (user-owned, primary column <c>new_name</c>), the table the creates make and the other side of the lookup.</summary>
    internal const string Base = MetadataRoutesAsBefore.Base, Made = "new_f6d2made", Other = MetadataRoutesAsBefore.Other, Elastic = "new_f6d2elastic";

    /// <summary>The columns of <see cref="Base"/>.</summary>
    internal const string Text = MetadataRoutesAsBefore.Text, Memo = "new_f6d2memo", Pick = "new_f6d2pick", Multi = "new_f6d2multi",
        Flag = "new_f6d2flag", GlobalPick = "new_f6d2gpick", Image = "new_f6d2image", LookupId = MetadataRoutesAsBefore.LookupId;

    /// <summary>A column a case makes and removes.</summary>
    internal const string Gone = "new_f6d2gone";

    /// <summary>The one-to-many of <see cref="LookupId"/> and the global choice of <see cref="GlobalPick"/>.</summary>
    internal const string OneToMany = MetadataRoutesAsBefore.OneToMany, Choice = MetadataRoutesAsBefore.Choice;

    /// <summary>The probe's unmanaged solution, made per test with a fixed id.</summary>
    internal const string Solution = "f6d2solution";

    /// <summary>A solution name no solution has.</summary>
    internal const string NoSolution = "f6d2nosuch";

    // ==== ids =======================================================================================================================

    /// <summary>A fixed id: <c>d0d0d0d0-0000-4000-8000-0000f6d2{n:D4}</c> (reads 0 to 999, bodies 1000 to 1999, creates 2000 to 2999).</summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-0000f6d2{n:D4}"));

    // ==== the SDK definitions of the arrangement ====================================================================================

    private static Label Lbl(string text) => new(text, 1033);

    private static AttributeRequiredLevelManagedProperty Level() => new(AttributeRequiredLevel.None);

    private static StringAttributeMetadata Primary() =>
        new() { LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = Lbl("Name"), RequiredLevel = Level() };

    private static EntityMetadata Table(string logicalName, string schemaName, string label) => new()
    {
        LogicalName = logicalName, SchemaName = schemaName, DisplayName = Lbl(label), DisplayCollectionName = Lbl(label + "s"),
        OwnershipType = OwnershipTypes.UserOwned,
    };

    private static OptionSetMetadata LocalOptions() =>
        new(new OptionMetadataCollection([new(Lbl("One"), 1), new(Lbl("Two"), 2)])) { IsGlobal = false, OptionSetType = OptionSetType.Picklist };

    private static OptionSetMetadata ChoiceSet() => new(new OptionMetadataCollection([new(Lbl("One"), 100000000), new(Lbl("Two"), 100000001)]))
    {
        Name = Choice, DisplayName = Lbl("F6d2 choice"), IsGlobal = true, OptionSetType = OptionSetType.Picklist,
    };

    /// <summary>The columns of <see cref="Base"/> the arrangement makes, in order.</summary>
    private static AttributeMetadata[] BaseColumns() =>
    [
        new StringAttributeMetadata { LogicalName = Text, SchemaName = "new_F6d2Text", MaxLength = 100, DisplayName = Lbl("Text"), RequiredLevel = Level() },
        new MemoAttributeMetadata { LogicalName = Memo, SchemaName = "new_F6d2Memo", MaxLength = 2000, DisplayName = Lbl("Memo"), RequiredLevel = Level() },
        new PicklistAttributeMetadata { LogicalName = Pick, SchemaName = "new_F6d2Pick", DisplayName = Lbl("Pick"), RequiredLevel = Level(), OptionSet = LocalOptions() },
        new MultiSelectPicklistAttributeMetadata { LogicalName = Multi, SchemaName = "new_F6d2Multi", DisplayName = Lbl("Multi"), RequiredLevel = Level(), OptionSet = LocalOptions() },
        new BooleanAttributeMetadata
        {
            LogicalName = Flag, SchemaName = "new_F6d2Flag", DisplayName = Lbl("Flag"), RequiredLevel = Level(),
            OptionSet = new BooleanOptionSetMetadata(new OptionMetadata(Lbl("Yes"), 1), new OptionMetadata(Lbl("No"), 0)),
        },
        new PicklistAttributeMetadata
        {
            LogicalName = GlobalPick, SchemaName = "new_F6d2GPick", DisplayName = Lbl("Global pick"), RequiredLevel = Level(),
            OptionSet = new OptionSetMetadata { IsGlobal = true, Name = Choice },
        },
        new ImageAttributeMetadata { LogicalName = Image, SchemaName = "new_F6d2Image", DisplayName = Lbl("Image"), RequiredLevel = Level() },
    ];

    private static CreateOneToManyRequest LookupRequest() => new()
    {
        OneToManyRelationship = new OneToManyRelationshipMetadata
            { SchemaName = OneToMany, ReferencedEntity = Other, ReferencingEntity = Base, ReferencedAttribute = Other + "id" },
        Lookup = new LookupAttributeMetadata { LogicalName = LookupId, SchemaName = "new_F6d2LookupId", DisplayName = Lbl("Lookup"), RequiredLevel = Level() },
    };

    // ==== the world of a test =======================================================================================================

    /// <summary>The kit on an organization database of its own, with the test publishers, <see cref="Base"/> made and the kit's ids named.</summary>
    private static async Task<CoreScenarioKit> StartAsync(XrmdFixture fx)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await TestPublishers.EnsureAsync(kit.ConnectionString);
        kit.Name(NonMember, "non-member object id");
        var tenant = kit.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Auth:TenantId"];
        if (Guid.TryParse(tenant, out var tenantId)) kit.Name(tenantId, "tenant");
        kit.Name(Xrmd.Metadata.SystemSeed.DefaultSolutionId, "Default");
        kit.Name(Xrmd.Metadata.SystemSeed.ActiveSolutionId, "Active");
        foreach (var (uniqueName, _, _) in TestPublishers.All)
            if (await kit.ScalarAsync($"SELECT publisherid FROM data.publisher WHERE uniquename = '{uniqueName}'") is Guid id) kit.Name(id, uniqueName);
        if (kit.Store.GetTable(Base) is null)
            await kit.Admin.ExecuteAsync(new CreateEntityRequest { Entity = Table(Base, "new_F6d2Base", "F6d2 base"), PrimaryAttribute = Primary() });
        return kit;
    }

    /// <summary>
    /// The fixed ids of one test, from <paramref name="first"/> to <paramref name="last"/> (a test that runs past the end of its range
    /// fails), each named by role when it is taken; the probe's solution, the owner of its managed layers, its users and roles; the
    /// standard components.
    /// </summary>
    private sealed class World(CoreScenarioKit kit, int first, int last)
    {
        private int _next = first;
        private readonly Dictionary<string, string> _written = new(StringComparer.Ordinal);

        public CoreScenarioKit Kit => kit;
        public Guid SolutionId { get; private set; }
        public Guid LayerOwnerId { get; private set; }

        public Guid Take(string role)
        {
            if (_next > last)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Fixed id {_next} is past the end of the test's range ({last})."));
            var id = Fixed(_next++);
            kit.Name(id, role);
            return id;
        }

        /// <summary>The solution <see cref="Solution"/>, the id of the owner of a laid managed layer, then <see cref="StandardAsync"/>.</summary>
        public async Task ArrangeAsync()
        {
            var publisher = (Guid)(await kit.ScalarAsync($"SELECT publisherid FROM data.publisher WHERE uniquename = '{TestPublishers.All[0].UniqueName}'"))!;
            SolutionId = Take(Solution);
            await kit.Admin.CreateAsync(new Entity("solution", SolutionId)
            {
                ["uniquename"] = Solution, ["friendlyname"] = Solution, ["version"] = "1.0.0.0", ["publisherid"] = new EntityReference("publisher", publisher),
            });
            LayerOwnerId = Take("managed layer owner");
            await StandardAsync();
        }

        public bool HasColumn(string table, string column) => kit.Store.GetTable(table)?.Attributes?.Any(a => a.LogicalName == column) == true;

        /// <summary>The standard components, made when missing: <see cref="Other"/>, the global choice, the columns of <see cref="Base"/> and its lookup.</summary>
        public async Task StandardAsync()
        {
            var admin = kit.Admin;
            if (kit.Store.GetTable(Other) is null)
                await admin.ExecuteAsync(new CreateEntityRequest { Entity = Table(Other, "new_F6d2Other", "F6d2 other"), PrimaryAttribute = Primary() });
            if (kit.Store.GetChoiceSet(Choice) is null) await admin.ExecuteAsync(new CreateOptionSetRequest { OptionSet = ChoiceSet() });
            foreach (var column in BaseColumns())
                if (!HasColumn(Base, column.LogicalName)) await admin.ExecuteAsync(new CreateAttributeRequest { EntityName = Base, Attribute = column });
            if (kit.Store.GetRelationshipDefinition(OneToMany) is null) await admin.ExecuteAsync(LookupRequest());
            kit.Name(kit.Store.GetTable(Base)!.MetadataId!.Value, "table " + Base);
            kit.Name(kit.Store.GetTable(Other)!.MetadataId!.Value, "table " + Other);
        }

        /// <summary>The world put back as <see cref="StandardAsync"/> leaves it: the managed layers removed, then the per-test components removed by name.</summary>
        public async Task ResetAsync()
        {
            await UnlayAsync();
            var admin = kit.Admin;
            foreach (var table in new[] { Base, Other })
                foreach (var column in new[] { Gone, "new_f6d2made", "new_f6d2col" })
                    if (HasColumn(table, column)) await admin.ExecuteAsync(new DeleteAttributeRequest { EntityLogicalName = table, LogicalName = column });
            foreach (var table in new[] { Made, "new_f6d2madetwo" })
                if (kit.Store.GetTable(table) is not null) await admin.ExecuteAsync(new DeleteEntityRequest { LogicalName = table });
            await StandardAsync();
        }

        /// <summary>A user with a role of its own holding <paramref name="privileges"/>; returns its object id.</summary>
        private async Task<Guid> UserAsync(string name, params (string, DepthMask)[] privileges)
        {
            var id = Take(name);
            var oid = Take(name + " object id");
            await WebApiRelationProbeTests.UserAsync(kit, id, oid, name);
            var roleId = Take(name + " role");
            await WebApiRelationProbeTests.RoleAsync(kit, roleId, name + " role", privileges);
            await SecurityTestHelper.AssignRoleAsync(kit.ConnectionString, kit.Cache, id, roleId, false);
            return oid;
        }

        /// <summary>The callers of a test: the administrator, <c>f6d2 customizer</c>, <c>f6d2 reader</c> and the non-member.</summary>
        public async Task<(string Who, Guid ObjectId)[]> CallersAsync(XrmdFixture fx) =>
        [
            ("the administrator", fx.AdminObjectId),
            ("f6d2 customizer", await UserAsync("f6d2 customizer", WebApiMetadataWriteProbeTests.CustomizerPrivileges)),
            ("f6d2 reader", await UserAsync("f6d2 reader", WebApiMetadataWriteProbeTests.ReaderPrivileges)),
            ("the non-member", NonMember),
        ];

        /// <summary>
        /// A Managed layer of the probe's own (no import) on the table <see cref="Other"/>, owned by <see cref="LayerOwnerId"/>, whose
        /// element sets each of <paramref name="falseFlags"/> to 0 (none: a layer that allows everything).
        /// </summary>
        public async Task LayAsync(params string[] falseFlags)
        {
            var payload = JsonSerializer.Serialize(new
            {
                xml = $"<ImportExportXml><entity>{string.Concat(falseFlags.Select(f => $"<{f}>0</{f}>"))}</entity></ImportExportXml>",
                files = new Dictionary<string, string>(),
            });
            var id = kit.Store.GetTable(Other)!.MetadataId!.Value;
            await TestEntities.InSessionAsync(kit.ConnectionString, s => kit.Services.GetRequiredService<ComponentLayerStore>().UpsertAsync(s,
                new ComponentLayer(ComponentType.Entity, id, LayerOwnerId, ComponentLayerStore.Order(9, 0), LayerKind.Managed, payload), default));
        }

        /// <summary>Removes the managed layers of the probe and every Active marker of the probe's components.</summary>
        public async Task UnlayAsync()
        {
            var ids = (await KeysAsync()).Keys.ToList();
            await kit.ExecAsync($"DELETE FROM meta.component_layer WHERE solution_id = '{LayerOwnerId:D}'"
                                + (ids.Count == 0 ? "" : $" OR (solution_id = '{Xrmd.Metadata.SystemSeed.ActiveSolutionId:D}' AND object_id IN ({InList(ids)}))"));
        }

        /// <summary>The <c>meta.*</c> rows of the probe's components by id: key (<c>meta.entity new_f6d2made</c>, …) and stored definition.</summary>
        private async Task<Dictionary<Guid, (string Key, string Definition)>> KeysAsync()
        {
            var keys = new Dictionary<Guid, (string, string)>();
            const string Like = "'new_f6d2%'";
            foreach (var r in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT metadata_id, logical_name, definition FROM meta.entity WHERE logical_name LIKE {Like}"))
                keys[(Guid)r[0]!] = ("meta.entity " + r[1], (string)r[2]!);
            foreach (var r in await TestSql.RowsAsync(kit.ConnectionString,
                         $"SELECT metadata_id, entity_logical_name, logical_name, definition FROM meta.attribute WHERE entity_logical_name LIKE {Like}"))
                keys[(Guid)r[0]!] = ($"meta.attribute {r[1]}.{r[2]}", (string)r[3]!);
            foreach (var r in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT metadata_id, schema_name, definition FROM meta.relationship WHERE schema_name LIKE {Like}"))
                keys[(Guid)r[0]!] = ("meta.relationship " + r[1], (string)r[2]!);
            foreach (var r in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT metadata_id, name, definition FROM meta.optionset WHERE name LIKE {Like}"))
                keys[(Guid)r[0]!] = ("meta.optionset " + r[1], (string)r[2]!);
            return keys;
        }

        /// <summary>
        /// What the probe's components leave: each <c>meta.*</c> row (by key; with <paramref name="definitions"/>, its definition as stored
        /// when new or changed since the last dump, else <c>unchanged</c>; a row gone since the last dump is <c>removed</c>), the
        /// <c>solutioncomponent</c> rows of the probe's components (in <c>Default</c>, <see cref="Solution"/> or another solution) and of
        /// <see cref="Solution"/>, and the layers of the probe's components and of the managed layer owner.
        /// </summary>
        public async Task<string> RowsAsync(bool definitions)
        {
            var keys = await KeysAsync();
            string Of(object? id) => id is Guid g ? keys.TryGetValue(g, out var k) ? k.Key : g.ToString("D") : "null";
            string SolutionOf(object? id) => id is Guid g
                ? g == SolutionId ? Solution : g == Xrmd.Metadata.SystemSeed.DefaultSolutionId ? "Default" : g == Xrmd.Metadata.SystemSeed.ActiveSolutionId
                    ? "Active" : g == LayerOwnerId ? "managed layer owner" : g.ToString("D")
                : "null";
            var text = new StringBuilder("  rows:\n");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, definition) in keys.Values.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                seen.Add(key);
                text.Append("    ").Append(key);
                if (definitions)
                {
                    if (_written.TryGetValue(key, out var lastText) && lastText == definition) text.Append(": unchanged");
                    else text.Append(": ").Append(definition);
                    _written[key] = definition;
                }
                text.Append('\n');
            }
            if (definitions)
                foreach (var gone in _written.Keys.Where(k => !seen.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList())
                {
                    text.Append("    ").Append(gone).Append(": removed\n");
                    _written.Remove(gone);
                }
            var ids = keys.Keys.ToList();
            var lines = new List<string>();
            foreach (var r in await TestSql.RowsAsync(kit.ConnectionString,
                         $"SELECT solutionid, objectid, componenttype, rootcomponentbehavior FROM data.solutioncomponent WHERE solutionid = '{SolutionId:D}'"
                         + (ids.Count == 0 ? "" : $" OR objectid IN ({InList(ids)})")))
                lines.Add($"    solutioncomponent {Of(r[1])}: {SolutionOf(r[0])}, componenttype {Cell(r[2])}, rootcomponentbehavior {Cell(r[3])}");
            foreach (var r in await TestSql.RowsAsync(kit.ConnectionString,
                         $"SELECT object_id, solution_id, component_type, payload FROM meta.component_layer WHERE solution_id = '{LayerOwnerId:D}'"
                         + (ids.Count == 0 ? "" : $" OR object_id IN ({InList(ids)})")))
                lines.Add($"    layer {Of(r[0])}: {SolutionOf(r[1])}, component_type {Cell(r[2])}, {(r[3] is null or DBNull ? "no payload" : "a payload")}");
            lines.Sort(StringComparer.Ordinal);
            foreach (var line in lines) text.Append(line).Append('\n');
            return text.ToString();
        }
    }

    private static string InList(IEnumerable<Guid> ids) => string.Join(", ", ids.Select(i => "'" + i.ToString("D") + "'"));

    private static string Cell(object? value) => value switch
    {
        null or DBNull => "null",
        string s => CoreDump.Quote(s),
        Guid g => g.ToString("D"),
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    // ==== the cases =================================================================================================================

    private static readonly string[] AnswerHeaders = ["OData-Version", "Content-Type", "Location", "OData-EntityId", "Preference-Applied"];

    /// <summary>
    /// The answer of one request as text: <c>&lt; status</c>, the headers of <see cref="AnswerHeaders"/> the route sets, then the body
    /// (or, with <paramref name="list"/>, the summary <see cref="ListText"/> of it).
    /// </summary>
    private async Task<(HttpStatusCode Status, string Text)> SendAsync(CoreScenarioKit kit, HttpClient client, HttpMethod method, string path, string? body,
        Guid objectId, (string Name, string Value)[] headers, bool list)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(objectId, fx.BaseUrl));
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8);
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(Json);
        }
        var text = new StringBuilder();
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        }
        catch (Exception ex)
        {
            return (0, "< (no answer: " + Unwrap(ex).GetType().Name + ")\n");
        }
        using (response)
        {
            text.Append("< ").Append(((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)).Append(' ').Append(response.StatusCode).Append('\n');
            foreach (var name in AnswerHeaders)
                if (response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values))
                    text.Append("< ").Append(name).Append(": ").Append(string.Join(", ", values)).Append('\n');
            var content = await response.Content.ReadAsStringAsync();
            if (list && response.StatusCode == HttpStatusCode.OK) text.Append(ListText(kit, content));
            else if (content.Length > 0) text.Append("< ").Append(content.Replace("\r\n", "\n", StringComparison.Ordinal)).Append('\n');
            return (response.StatusCode, text.ToString());
        }
    }

    /// <summary>
    /// An unfiltered list: its <c>@odata.context</c>, its length, the SHA-256 of the list normalised alone (upper-case hexadecimal) and
    /// the entries of the probe's own components (a name starting with <c>new_f6d2</c>), each on a line, normalised.
    /// </summary>
    private string ListText(CoreScenarioKit kit, string content)
    {
        var normalized = Normalize(kit, content);
        var json = JsonNode.Parse(content)!.AsObject();
        var value = json["value"]!.AsArray();
        var text = new StringBuilder();
        text.Append("< @odata.context: ").Append(json["@odata.context"]!.GetValue<string>()).Append('\n');
        text.Append("< ").Append(value.Count.ToString(CultureInfo.InvariantCulture)).Append(" entries, SHA-256 ")
            .Append(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))).Append('\n');
        foreach (var entry in value.OfType<JsonObject>())
            if ((entry["LogicalName"] ?? entry["SchemaName"] ?? entry["Name"]) is JsonValue name && name.TryGetValue<string>(out var n)
                && n.StartsWith("new_f6d2", StringComparison.Ordinal))
                text.Append("< entry ").Append(Normalize(kit, entry.ToJsonString(MetadataSerializer.Options))).Append('\n');
        return text.ToString();
    }

    /// <summary>
    /// One request, sent as each of <paramref name="callers"/>: written once (<c>--- label</c>, <c>&gt; METHOD path</c>, the headers, the
    /// content type and the body), then the answer of each caller (<c>&lt;&lt; as …</c>); an answer equal to an earlier caller's is written
    /// <c>&lt;&lt; as …: the answer of …</c>. <paramref name="after"/> runs after each caller's answer. Returns the statuses by caller.
    /// </summary>
    private async Task<Dictionary<string, HttpStatusCode>> CaseAsync(CoreScenarioKit kit, StringBuilder dump, HttpClient client, string label,
        HttpMethod method, string path, string? body, (string Who, Guid ObjectId)[] callers, (string, string)[]? headers = null, bool list = false,
        Func<string, HttpStatusCode?, Task>? after = null)
    {
        headers ??= [];
        dump.Append("--- ").Append(label).Append('\n');
        dump.Append("> ").Append(method.Method).Append(' ').Append(path).Append('\n');
        foreach (var (name, value) in headers) dump.Append("> ").Append(name).Append(": ").Append(value).Append('\n');
        if (body is not null) dump.Append("> Content-Type: ").Append(Json).Append('\n').Append("> ").Append(body).Append('\n');
        var answers = new List<(string Who, string Text)>();
        var statuses = new Dictionary<string, HttpStatusCode>(StringComparer.Ordinal);
        foreach (var (who, objectId) in callers)
        {
            var (status, text) = await SendAsync(kit, client, method, path, body, objectId, headers, list);
            statuses[who] = status;
            var same = answers.FirstOrDefault(a => a.Text == text);
            if (same.Who is not null) dump.Append("<< as ").Append(who).Append(": the answer of ").Append(same.Who).Append('\n');
            else dump.Append("<< as ").Append(who).Append('\n').Append(text);
            answers.Add((who, text));
            if (after is not null) await after(who, status);
        }
        return statuses;
    }

    // ==== shared pieces =============================================================================================================

    /// <summary>The golden text: the normalisation of <see cref="WebApiFileProbeTests.Normalize"/>, then the object type codes of custom tables.</summary>
    private string Normalize(CoreScenarioKit kit, string text) => ObjectTypeCodes(new WebApiFileProbeTests(fx, output).Normalize(kit, text));

    /// <summary>The object type codes the organization gives custom tables (10000 and above), numbered <c>{otcN}</c> in first-seen order.</summary>
    private static string ObjectTypeCodes(string text)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        return System.Text.RegularExpressions.Regex.Replace(text, "(\"ObjectTypeCode\"\\s*:\\s*)(\\d{5,})", m =>
        {
            if (!seen.TryGetValue(m.Groups[2].Value, out var n)) seen[m.Groups[2].Value] = n = seen.Count + 1;
            return m.Groups[1].Value + "{otc" + n.ToString(CultureInfo.InvariantCulture) + "}";
        });
    }

    private void Timed(Stopwatch clock, string test) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{test}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));

    private static string EntityPath(string key) => $"{Api}EntityDefinitions({key})";

    private static string ByName(string name) => $"LogicalName='{name}'";

    private static string ColumnPath(string table, string column) => $"{EntityPath(ByName(table))}/Attributes({ByName(column)})";

    private static string Q(string text) => Uri.EscapeDataString(text);

    // ==== Reads_are_todays ==========================================================================================================

    /// <summary>
    /// <c>reads.txt</c>, as the administrator and as <c>f6d2 reader</c>: <c>EntityDefinitions</c> with <c>$select</c> of every name the route
    /// accepts, an unknown name and a name in another casing, <c>$filter</c> (quotes doubled) and <c>$expand=Attributes</c> with and without
    /// <c>$select</c>; a table by name and by <c>MetadataId</c>; one column of each SDK class of <see cref="Base"/> and of <c>account</c> (and
    /// every column of the probe) by name and by <c>MetadataId</c>, cast to its own class, <c>AttributeMetadata</c>,
    /// <c>EnumAttributeMetadata</c>, a sibling, an unknown name, its own name in lower case and without its namespace;
    /// <c>$expand=OptionSet,GlobalOptionSet</c> on the choice, Boolean, state, status and text columns; <c>Keys</c> of a standard and an
    /// elastic table; the global choices and relationships; the columns of <see cref="Base"/> after kept empty settings.
    /// </summary>
    [Fact]
    public async Task Reads_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 0, 999);
        await world.ArrangeAsync();
        if (kit.Store.GetTable(Elastic) is null)
        {
            var elastic = Table(Elastic, "new_F6d2Elastic", "F6d2 elastic");
            elastic.TableType = ElasticTables.TableTypeElastic;
            await kit.Admin.ExecuteAsync(new CreateEntityRequest { Entity = elastic, PrimaryAttribute = Primary() });
        }
        kit.Name(kit.Store.GetTable(Elastic)!.MetadataId!.Value, "table " + Elastic);
        var callers = (await world.CallersAsync(fx)).Where(c => c.Who is "the administrator" or "f6d2 reader").ToArray();
        using var client = kit.CreateClient();
        var dump = new StringBuilder();
        Task Get(string label, string path, bool list = false) => CaseAsync(kit, dump, client, label, HttpMethod.Get, path, null, callers, list: list);

        dump.Append("==== EntityDefinitions ====\n");
        await Get("EntityDefinitions", Api + "EntityDefinitions", list: true);
        var every = string.Join(",", MetadataRoutesAsBefore.EntityProperties.Order(StringComparer.Ordinal));
        await Get("$select of every name the route accepts", Api + "EntityDefinitions?$select=" + every, list: true);
        await Get("$select with an unknown name", Api + "EntityDefinitions?$select=LogicalName,NoSuchProperty");
        await Get("$select with a name in another casing", Api + "EntityDefinitions?$select=logicalname");
        await Get("$select=Attributes", Api + "EntityDefinitions?$select=Attributes", list: true);
        await Get("$filter", Api + $"EntityDefinitions?$filter={Q($"LogicalName eq '{Base}'")}&$select=LogicalName,SchemaName,EntitySetName");
        await Get("$filter with a quote doubled", Api + $"EntityDefinitions?$filter={Q("LogicalName eq 'new_f6d2''base'")}");
        await Get("$filter with spaces around", Api + $"EntityDefinitions?$filter={Q($"  LogicalName   eq   '{Base}'  ")}&$select=LogicalName");
        await Get("$filter on another property", Api + $"EntityDefinitions?$filter={Q($"SchemaName eq '{Base}'")}");
        await Get("$filter and $expand=Attributes($select=LogicalName)",
            Api + $"EntityDefinitions?$filter={Q($"LogicalName eq '{Base}'")}&$select=LogicalName&$expand={Q("Attributes($select=LogicalName,AttributeType)")}");
        await Get("$filter and $expand=Attributes", Api + $"EntityDefinitions?$filter={Q($"LogicalName eq '{Base}'")}&$select=LogicalName&$expand=Attributes");
        await Get("$expand=Attributes and $select of every name", Api + $"EntityDefinitions?$filter={Q($"LogicalName eq '{Other}'")}&$select={every}&$expand=Attributes");
        await Get("$expand of something else", Api + "EntityDefinitions?$expand=Keys");
        await Get("a table by name", EntityPath(ByName(Base)));
        await Get("a table by name, $expand=Attributes", EntityPath(ByName(Base)) + "?$expand=Attributes");
        await Get("a table by MetadataId, $select", EntityPath(kit.Store.GetTable(Base)!.MetadataId!.Value.ToString("D")) + "?$select=LogicalName,SchemaName,ObjectTypeCode");
        await Get("a table by MetadataId in braces", EntityPath("{" + kit.Store.GetTable(Base)!.MetadataId!.Value.ToString("D") + "}") + "?$select=LogicalName");
        await Get("a table, $select of every name", EntityPath(ByName(Base)) + "?$select=" + every);
        await Get("account by name, $select", EntityPath(ByName("account")) + "?$select=LogicalName,DisplayName,ObjectTypeCode,IsAuditEnabled");
        await Get("an elastic table by name", EntityPath(ByName(Elastic)));
        await Get("a table by name in another casing", EntityPath(ByName("NEW_F6D2BASE")));

        dump.Append("==== Keys ====\n");
        await Get("Keys of a standard table", EntityPath(ByName(Base)) + "/Keys");
        await Get("Keys of an elastic table, $select", EntityPath(ByName(Elastic)) + "/Keys?$select=LogicalName,KeyAttributes");
        await Get("Keys of an unknown table", EntityPath(ByName("new_f6d2nosuch")) + "/Keys");

        dump.Append("==== Attributes ====\n");
        await Get("the columns of the table, $select", EntityPath(ByName(Base)) + "/Attributes?$select=LogicalName,AttributeType");
        await Get("the columns of the table, $select with an unknown name", EntityPath(ByName(Base)) + "/Attributes?$select=LogicalName,NoSuchProperty");
        foreach (var table in new[] { Base, "account" })
        {
            var entity = kit.Store.GetEntity(table)!;
            var named = table == Base ? new[] { "new_name", Text, Memo, Pick, Multi, Flag, GlobalPick, Image, LookupId } : [];
            var columns = entity.Attributes.OrderBy(a => a.LogicalName, StringComparer.Ordinal)
                .GroupBy(a => a.GetType().Name).Select(g => g.First().LogicalName)
                .Concat(named).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            foreach (var column in columns)
            {
                var attribute = entity.Attributes.Single(a => a.LogicalName == column);
                var type = attribute.GetType().Name;
                kit.Name(attribute.MetadataId!.Value, $"column {table}.{column}");
                var path = ColumnPath(table, column);
                dump.Append("=== ").Append(table).Append('.').Append(column).Append(" (").Append(type).Append(") ===\n");
                if (table == "account" && column == "name") dump.Append("(by name: pinned by metadata-read-golden/webapi-account-name.json)\n");
                else await Get($"{table}.{column} by name", path);
                await Get($"{table}.{column} by MetadataId, $select",
                    $"{EntityPath(ByName(table))}/Attributes({attribute.MetadataId!.Value:D})?$select=LogicalName,AttributeType");
                const string Select = "?$select=LogicalName,AttributeType";
                var sibling = type == "StringAttributeMetadata" ? "MemoAttributeMetadata" : "StringAttributeMetadata";
                foreach (var (label, cast) in new[]
                         {
                             ("its own class", Ns + type), ("AttributeMetadata", Ns + "AttributeMetadata"), ("EnumAttributeMetadata", Ns + "EnumAttributeMetadata"),
                             ("a sibling", Ns + sibling), ("an unknown class", Ns + "NoSuchAttributeMetadata"),
                             ("its own class in lower case", (Ns + type).ToLowerInvariant()), ("its own class without the namespace", type),
                         })
                    await Get($"{table}.{column} cast to {label}", path + "/" + cast + Select);
            }
        }

        dump.Append("==== $expand=OptionSet,GlobalOptionSet ====\n");
        foreach (var column in new[] { Pick, GlobalPick, Flag, Multi, "statecode", "statuscode", Text })
            foreach (var expand in new[] { "OptionSet", "GlobalOptionSet", "OptionSet,GlobalOptionSet" })
                await Get($"{column}, $expand={expand}", ColumnPath(Base, column) + "?$select=LogicalName&$expand=" + expand);
        await Get($"{Pick}, its cast and $expand=OptionSet", ColumnPath(Base, Pick) + "/" + Ns + "PicklistAttributeMetadata?$select=LogicalName&$expand=OptionSet");
        await Get($"{Pick}, $expand=Attributes", ColumnPath(Base, Pick) + "?$select=LogicalName&$expand=Attributes");

        dump.Append("==== GlobalOptionSetDefinitions ====\n");
        await Get("GlobalOptionSetDefinitions", Api + "GlobalOptionSetDefinitions", list: true);
        await Get("GlobalOptionSetDefinitions, $select", Api + "GlobalOptionSetDefinitions?$select=Name,IsGlobal", list: true);
        await Get("a global choice by name", $"{Api}GlobalOptionSetDefinitions(Name='{Choice}')");
        await Get("a global choice by MetadataId, $select", $"{Api}GlobalOptionSetDefinitions({kit.Store.GetChoiceSet(Choice)!.MetadataId!.Value:D})?$select=Name,Options");
        kit.Name(kit.Store.GetChoiceSet(Choice)!.MetadataId!.Value, "choice " + Choice);
        await Get("a global choice, a name with a quote doubled", $"{Api}GlobalOptionSetDefinitions(Name='new_f6d2''choice')");

        dump.Append("==== RelationshipDefinitions ====\n");
        await Get("RelationshipDefinitions", Api + "RelationshipDefinitions", list: true);
        await Get("RelationshipDefinitions, $select", Api + "RelationshipDefinitions?$select=SchemaName,RelationshipType", list: true);
        var relationship = kit.Store.GetRelationshipDefinition(OneToMany)!.MetadataId!.Value;
        kit.Name(relationship, "relationship " + OneToMany);
        await Get("a relationship by SchemaName", $"{Api}RelationshipDefinitions(SchemaName='{OneToMany}')");
        await Get("a relationship by MetadataId, $select", $"{Api}RelationshipDefinitions({relationship:D})?$select=SchemaName,ReferencedEntity");
        await Get("a relationship, a name with a quote doubled", $"{Api}RelationshipDefinitions(SchemaName='new_f6d2other''_new_f6d2base')");

        dump.Append("==== kept empty settings ====\n");
        await TestEntities.InSessionAsync(kit.ConnectionString, s => kit.Store.SetUnmodelledXmlAsync(s, ComponentType.Attribute,
            $"{Base}.{Text}", "<attribute><AttributeType /><AttributeTypeName /></attribute>", default));
        await TestEntities.InSessionAsync(kit.ConnectionString, s => kit.Store.SetUnmodelledXmlAsync(s, ComponentType.Attribute,
            $"{Base}.{Image}", "<attribute><IsValidForCreate /><IsValidForUpdate /></attribute>", default));
        kit.Cache.Invalidate();
        dump.Append("(kept empty AttributeType and AttributeTypeName on ").Append(Text).Append(", IsValidForCreate and IsValidForUpdate on ").Append(Image).Append(")\n");
        await Get("the table whole, $expand=Attributes", EntityPath(ByName(Base)) + "?$expand=Attributes");
        await Get("the table, $select and $expand=Attributes($select=…)", EntityPath(ByName(Base)) + "?$select=LogicalName&$expand="
                                                                          + Q("Attributes($select=LogicalName,AttributeType,AttributeTypeName,IsValidForCreate,IsValidForUpdate)"));
        await Get("the list, $filter, $select and $expand=Attributes", Api + $"EntityDefinitions?$filter={Q($"LogicalName eq '{Base}'")}&$select=LogicalName&$expand=Attributes");
        foreach (var column in new[] { Text, Image })
        {
            await Get($"{column} by name", ColumnPath(Base, column));
            await Get($"{column}, $select", ColumnPath(Base, column) + "?$select=AttributeType,AttributeTypeName,IsValidForCreate,IsValidForUpdate");
        }
        await Get("the columns of the table, $select", EntityPath(ByName(Base)) + "/Attributes?$select=LogicalName,AttributeType,IsValidForCreate");

        CoreDump.AssertGolden("reads.txt", Normalize(kit, dump.ToString()), Golden);
        Timed(clock, nameof(Reads_are_todays));
    }

    // ==== Bodies_are_todays =========================================================================================================

    /// <summary>
    /// <c>bodies.txt</c>, each case as the administrator, <c>f6d2 customizer</c>, <c>f6d2 reader</c> and the non-member: every body of
    /// <see cref="MetadataRoutesAsBefore.FocusBodies"/> on each write route that reads it (a table: <c>POST EntityDefinitions</c> and
    /// <c>PUT EntityDefinitions(…)</c> of <see cref="Other"/>; a column: <c>POST …(new_f6d2base)/Attributes</c> and
    /// <c>PUT …/Attributes(new_f6d2memo)</c>; a lookup: in a one-to-many and in <c>CreateCustomerRelationships</c>; a relationship; a global
    /// choice; a <c>CreateCustomerRelationships</c> body, with and without the header), named after kept components so that a body read in
    /// meets an existing component; the URL keys of each write route; updates by <c>MetadataId</c> that change the stored label, updates of
    /// <see cref="Other"/> with a server-owned setting, and deletes by
    /// <c>MetadataId</c> of components made for the case; then the rows of the probe's components.
    /// </summary>
    [Fact]
    public async Task Bodies_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 1000, 1999);
        await world.ArrangeAsync();
        var callers = await world.CallersAsync(fx);
        using var client = kit.CreateClient();
        var dump = new StringBuilder();
        dump.Append("==== before the cases ====\n").Append(await world.RowsAsync(definitions: true));
        Task Case(string label, HttpMethod method, string path, string? body, params (string, string)[] headers) =>
            CaseAsync(kit, dump, client, label, method, path, body, callers, headers);

        dump.Append("==== EntityMetadata ====\n");
        foreach (var (label, body) in MetadataRoutesAsBefore.FocusBodies(typeof(EntityMetadata)))
        {
            if (label == "a literal that is no JSON")
                dump.Append("--- POST EntityDefinitions, ").Append(label).Append(": pinned by metadata-write-golden (faults.txt, a body that is not JSON)\n");
            else await Case("POST EntityDefinitions, " + label, HttpMethod.Post, Api + "EntityDefinitions", body);
            await Case("PUT EntityDefinitions(" + Other + "), " + label, HttpMethod.Put, EntityPath(ByName(Other)), body);
        }

        dump.Append("==== AttributeMetadata ====\n");
        foreach (var (label, body) in MetadataRoutesAsBefore.FocusBodies(typeof(AttributeMetadata)))
        {
            await Case("POST EntityDefinitions(" + Base + ")/Attributes, " + label, HttpMethod.Post, EntityPath(ByName(Base)) + "/Attributes", body);
            await Case("PUT …/Attributes(" + Memo + "), " + label, HttpMethod.Put, ColumnPath(Base, Memo), body);
        }

        dump.Append("==== LookupAttributeMetadata ====\n");
        foreach (var (label, body) in MetadataRoutesAsBefore.FocusBodies(typeof(LookupAttributeMetadata)))
        {
            var oneToMany = new JsonObject
            {
                ["@odata.type"] = "#" + Ns + "OneToManyRelationshipMetadata", ["SchemaName"] = OneToMany, ["ReferencedEntity"] = Other,
                ["ReferencingEntity"] = Base, ["ReferencedAttribute"] = Other + "id",
            }.ToJsonString();
            await Case("POST RelationshipDefinitions, a one-to-many, its Lookup: " + label, HttpMethod.Post, Api + "RelationshipDefinitions",
                oneToMany[..^1] + ",\"Lookup\":" + body + "}");
            var relationships = "[" + string.Join(",", new[] { "account", "contact" }.Select(t => new JsonObject
            {
                ["SchemaName"] = "new_f6d2base_customer_" + t, ["ReferencedEntity"] = t, ["ReferencingEntity"] = Base,
            }.ToJsonString())) + "]";
            await Case("POST CreateCustomerRelationships, its Lookup: " + label, HttpMethod.Post, Api + "CreateCustomerRelationships",
                "{\"Lookup\":" + body + ",\"OneToManyRelationships\":" + relationships + "}");
        }

        dump.Append("==== RelationshipMetadataBase ====\n");
        foreach (var (label, body) in MetadataRoutesAsBefore.FocusBodies(typeof(RelationshipMetadataBase)))
            await Case("POST RelationshipDefinitions, " + label, HttpMethod.Post, Api + "RelationshipDefinitions", body);

        dump.Append("==== OptionSetMetadataBase ====\n");
        foreach (var (label, body) in MetadataRoutesAsBefore.FocusBodies(typeof(OptionSetMetadataBase)))
            await Case("POST GlobalOptionSetDefinitions, " + label, HttpMethod.Post, Api + "GlobalOptionSetDefinitions", body);

        dump.Append("==== CreateCustomerRelationships ====\n");
        foreach (var (label, body) in MetadataRoutesAsBefore.FocusBodies(typeof(CreateCustomerRelationshipsRequest)))
            await Case("POST CreateCustomerRelationships, " + label, HttpMethod.Post, Api + "CreateCustomerRelationships", body);
        foreach (var solution in new[] { Solution, NoSolution })
        {
            await Case("POST CreateCustomerRelationships, MSCRM.SolutionUniqueName " + solution, HttpMethod.Post, Api + "CreateCustomerRelationships",
                MetadataRoutesAsBefore.FocusBodies(typeof(CreateCustomerRelationshipsRequest)).First().Body, ("MSCRM.SolutionUniqueName", solution));
            await Case("POST CreateCustomerRelationships, SolutionUniqueName in the body and MSCRM.SolutionUniqueName " + solution, HttpMethod.Post,
                Api + "CreateCustomerRelationships", MetadataRoutesAsBefore.FocusBodies(typeof(CreateCustomerRelationshipsRequest)).Skip(1).First().Body,
                ("MSCRM.SolutionUniqueName", solution));
        }

        dump.Append("==== URL keys ====\n");
        var baseId = kit.Store.GetTable(Base)!.MetadataId!.Value;
        var memoId = kit.Store.GetTable(Base)!.Attributes!.Single(a => a.LogicalName == Memo).MetadataId!.Value;
        kit.Name(memoId, "column " + Base + "." + Memo);
        var choiceId = kit.Store.GetChoiceSet(Choice)!.MetadataId!.Value;
        kit.Name(choiceId, "choice " + Choice);
        var unknown = Fixed(1990);
        kit.Name(unknown, "an id no component has");
        var column = MetadataRoutesAsBefore.FocusBodies(typeof(AttributeMetadata)).First(b => b.Label == "@odata.type #MemoAttributeMetadata first").Body;
        var table = JsonSerializer.Serialize(new { LogicalName = Other });
        foreach (var (what, key) in new[]
                 {
                     ("a name with a quote doubled", "LogicalName='new_f6d2''base'"), ("an unknown MetadataId", unknown.ToString("D")),
                     ("a MetadataId in braces", "{" + unknown.ToString("D") + "}"), ("a name without quotes", "LogicalName=" + Base),
                     ("a bare name", Base), ("another key name", $"Name='{Base}'"), ("an empty key", ""), ("a name with spaces around the =", $"LogicalName = '{Base}'"),
                 })
        {
            await Case("PUT EntityDefinitions(…), " + what, HttpMethod.Put, EntityPath(key), table);
            await Case("POST EntityDefinitions(…)/Attributes, " + what, HttpMethod.Post, EntityPath(key) + "/Attributes", column);
            await Case("PUT EntityDefinitions(…)/Attributes(…), the table: " + what, HttpMethod.Put, EntityPath(key) + $"/Attributes({ByName(Memo)})", column);
            await Case("PUT EntityDefinitions(…)/Attributes(…), the column: " + what, HttpMethod.Put, $"{EntityPath(ByName(Base))}/Attributes({key.Replace(Base, Memo, StringComparison.Ordinal)})", column);
            await Case("DELETE EntityDefinitions(…), " + what, HttpMethod.Delete, EntityPath(key), null);
            await Case("DELETE EntityDefinitions(…)/Attributes(…), the table: " + what, HttpMethod.Delete, EntityPath(key) + $"/Attributes({ByName(Gone)})", null);
            await Case("DELETE EntityDefinitions(…)/Attributes(…), the column: " + what, HttpMethod.Delete,
                $"{EntityPath(ByName(Base))}/Attributes({key.Replace(Base, Gone, StringComparison.Ordinal)})", null);
            var relationshipKey = key.Replace("LogicalName", "SchemaName", StringComparison.Ordinal).Replace(Base, OneToMany, StringComparison.Ordinal)
                .Replace("'new_f6d2''base'", "'new_f6d2other''_new_f6d2base'", StringComparison.Ordinal);
            await Case("DELETE RelationshipDefinitions(…), " + what, HttpMethod.Delete, $"{Api}RelationshipDefinitions({relationshipKey})", null);
            // The choice route's own key name is Name: "another key name" sends LogicalName.
            var choiceKey = what == "another key name" ? $"LogicalName='{Choice}'"
                : key.Replace("LogicalName", "Name", StringComparison.Ordinal).Replace(Base, Choice, StringComparison.Ordinal)
                    .Replace("'new_f6d2''base'", "'new_f6d2''choice'", StringComparison.Ordinal);
            await Case("DELETE GlobalOptionSetDefinitions(…), " + what, HttpMethod.Delete, $"{Api}GlobalOptionSetDefinitions({choiceKey})", null);
        }
        await Case("POST EntityDefinitions(…)/Attributes, the table by MetadataId, the column exists", HttpMethod.Post,
            EntityPath(baseId.ToString("D")) + "/Attributes", column.Replace(Text, Memo, StringComparison.Ordinal));
        await Case("DELETE GlobalOptionSetDefinitions(…), by MetadataId, a choice a column uses", HttpMethod.Delete, $"{Api}GlobalOptionSetDefinitions({choiceId:D})", null);

        dump.Append("==== updates by MetadataId ====\n");
        foreach (var (who, objectId) in callers)
        {
            var current = kit.Store.GetEntity(Base)!.DisplayName.LocalizedLabels.Single(l => l.LanguageCode == 1033).Label;
            var label = current == "F6d2 base, by MetadataId" ? "F6d2 base, by MetadataId (changed)" : "F6d2 base, by MetadataId";
            await CaseAsync(kit, dump, client, $"PUT EntityDefinitions({{MetadataId}}), DisplayName '{label}' (the stored one is '{current}')", HttpMethod.Put,
                EntityPath(baseId.ToString("D")), JsonSerializer.Serialize(new { DisplayName = new { LocalizedLabels = new[] { new { Label = label, LanguageCode = 1033 } } } }),
                [(who, objectId)]);
            var currentMemo = kit.Store.GetEntity(Base)!.Attributes.Single(a => a.LogicalName == Memo).DisplayName.LocalizedLabels.Single(l => l.LanguageCode == 1033).Label;
            var memoLabel = currentMemo == "Memo, by MetadataId" ? "Memo, by MetadataId (changed)" : "Memo, by MetadataId";
            await CaseAsync(kit, dump, client, $"PUT …/Attributes({{MetadataId}}), DisplayName '{memoLabel}' (the stored one is '{currentMemo}')", HttpMethod.Put,
                $"{EntityPath(baseId.ToString("D"))}/Attributes({memoId:D})",
                "{\"@odata.type\":\"#" + Ns + "MemoAttributeMetadata\",\"DisplayName\":{\"LocalizedLabels\":[{\"Label\":\"" + memoLabel + "\",\"LanguageCode\":1033}]}}",
                [(who, objectId)]);
            dump.Append(await world.RowsAsync(definitions: true));
        }

        dump.Append("==== updates with a server-owned setting ====\n");
        foreach (var (setting, value) in new (string, JsonNode)[] { ("IsIntersect", JsonValue.Create(true)), ("ObjectTypeCode", JsonValue.Create(10999)) })
            foreach (var (who, objectId) in callers)
            {
                var current = kit.Store.GetEntity(Other)!.DisplayName.LocalizedLabels.Single(l => l.LanguageCode == 1033).Label;
                var label = current == "F6d2 other, updated" ? "F6d2 other, updated (changed)" : "F6d2 other, updated";
                var body = new JsonObject
                {
                    ["@odata.type"] = "#" + Ns + "EntityMetadata", ["LogicalName"] = Other, ["DisplayName"] = LabelJson(label), [setting] = value.DeepClone(),
                };
                await CaseAsync(kit, dump, client, $"PUT EntityDefinitions({Other}), DisplayName '{label}' (the stored one is '{current}') and {setting}",
                    HttpMethod.Put, EntityPath(ByName(Other)), body.ToJsonString(), [(who, objectId)]);
                dump.Append(await world.RowsAsync(definitions: true));
            }

        dump.Append("==== deletes by MetadataId ====\n");
        foreach (var (who, objectId) in callers)
        {
            if (kit.Store.GetTable(Made) is null)
                await kit.Admin.ExecuteAsync(new CreateEntityRequest { Entity = Table(Made, "new_F6d2Made", "F6d2 made"), PrimaryAttribute = Primary() });
            if (!world.HasColumn(Base, Gone))
                await kit.Admin.ExecuteAsync(new CreateAttributeRequest
                    { EntityName = Base, Attribute = new StringAttributeMetadata { LogicalName = Gone, SchemaName = "new_F6d2Gone", MaxLength = 100, DisplayName = Lbl("Gone") } });
            var madeId = kit.Store.GetTable(Made)!.MetadataId!.Value;
            kit.Name(madeId, $"table {Made} made for {who}");
            var goneId = kit.Store.GetTable(Base)!.Attributes!.Single(a => a.LogicalName == Gone).MetadataId!.Value;
            kit.Name(goneId, $"column {Base}.{Gone} made for {who}");
            if (kit.Store.GetRelationshipDefinition(OneToMany) is null) await kit.Admin.ExecuteAsync(LookupRequest());
            var relationshipId = kit.Store.GetRelationshipDefinition(OneToMany)!.MetadataId!.Value;
            kit.Name(relationshipId, $"relationship {OneToMany} made for {who}");
            await CaseAsync(kit, dump, client, "DELETE EntityDefinitions({MetadataId}) of " + Made, HttpMethod.Delete, EntityPath(madeId.ToString("D")), null, [(who, objectId)]);
            await CaseAsync(kit, dump, client, "DELETE …/Attributes({MetadataId}) of " + Gone, HttpMethod.Delete,
                $"{EntityPath(baseId.ToString("D"))}/Attributes({goneId:D})", null, [(who, objectId)]);
            await CaseAsync(kit, dump, client, "DELETE RelationshipDefinitions({MetadataId}) of " + OneToMany, HttpMethod.Delete,
                $"{Api}RelationshipDefinitions({relationshipId:D})", null, [(who, objectId)]);
            dump.Append(await world.RowsAsync(definitions: true));
        }

        await world.ResetAsync();
        dump.Append("==== after the cases ====\n").Append(await world.RowsAsync(definitions: true));
        CoreDump.AssertGolden("bodies.txt", Normalize(kit, dump.ToString()), Golden);
        Timed(clock, nameof(Bodies_are_todays));
    }

    // ==== Creates_are_todays ========================================================================================================

    /// <summary>A body of <c>POST EntityDefinitions</c>: the table <paramref name="table"/> with <paramref name="attributes"/> (JSON objects).</summary>
    private static JsonObject TableBody(string table, string schemaName, params JsonObject[] attributes) => new()
    {
        ["@odata.type"] = "#" + Ns + "EntityMetadata", ["LogicalName"] = table, ["SchemaName"] = schemaName,
        ["DisplayName"] = LabelJson("F6d2 made"), ["DisplayCollectionName"] = LabelJson("F6d2 mades"), ["OwnershipType"] = "UserOwned",
        ["Attributes"] = new JsonArray([.. attributes]),
    };

    private static JsonObject LabelJson(string text) => new() { ["LocalizedLabels"] = new JsonArray(new JsonObject { ["Label"] = text, ["LanguageCode"] = 1033 }) };

    private static JsonObject ColumnBody(string type, string? logicalName, string schemaName, bool primary = false)
    {
        var column = new JsonObject { ["@odata.type"] = "#" + Ns + type };
        if (logicalName is not null) column["LogicalName"] = logicalName;
        column["SchemaName"] = schemaName;
        if (type is "StringAttributeMetadata" or "MemoAttributeMetadata") column["MaxLength"] = 100;
        column["DisplayName"] = LabelJson("Name");
        column["RequiredLevel"] = new JsonObject { ["Value"] = "None" };
        if (primary) column["IsPrimaryName"] = true;
        return column;
    }

    /// <summary>
    /// <c>creates.txt</c>: the checks of <c>POST EntityDefinitions</c> (the primary name column missing, twice, a Memo or not marked; an
    /// explicit <c>EntitySetName</c>, one in upper case, a reserved and an invalid one; a <c>LogicalName</c>, an <c>EntitySetName</c> and a
    /// <c>SchemaName</c> already used, the last in another casing; a column given twice or without a publisher prefix; an ownership xrmverse
    /// does not support and <c>OrganizationOwned</c>) and of <c>POST …/Attributes</c> (no name, an invalid name, a name without a publisher prefix, an existing column, a setting
    /// xrmverse does not model, a table with a managed layer of the probe's own, with no flag false and with <c>CanCreateAttributes</c> 0),
    /// each without <c>MSCRM.SolutionUniqueName</c>, with <see cref="Solution"/> and with an unknown solution (a case <c>metadata-write-golden</c>
    /// pins without the header only with the header), as each caller; after each success the rows of the probe's components, then the
    /// component is removed.
    /// </summary>
    [Fact]
    public async Task Creates_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 2000, 2999);
        await world.ArrangeAsync();
        var callers = await world.CallersAsync(fx);
        using var client = kit.CreateClient();
        var dump = new StringBuilder();
        dump.Append("==== before the cases ====\n").Append(await world.RowsAsync(definitions: true));

        JsonObject PrimaryJson(string type = "StringAttributeMetadata", string name = "new_name") => ColumnBody(type, name, "new_Name", primary: true);
        var tableCases = new (string Label, JsonObject Body, bool Pinned)[]
        {
            ("no primary name column", TableBody(Made, "new_F6d2Made"), true),
            ("two primary name columns", TableBody(Made, "new_F6d2Made", PrimaryJson(), PrimaryJson(name: "new_other")), false),
            ("a Memo primary name column", TableBody(Made, "new_F6d2Made", PrimaryJson("MemoAttributeMetadata")), false),
            ("the primary name column without IsPrimaryName", TableBody(Made, "new_F6d2Made", ColumnBody("StringAttributeMetadata", "new_name", "new_Name")), false),
            ("an explicit EntitySetName", With(TableBody(Made, "new_F6d2Made", PrimaryJson()), "EntitySetName", "new_f6d2madeset"), false),
            ("an EntitySetName in upper case", With(TableBody(Made, "new_F6d2Made", PrimaryJson()), "EntitySetName", "NEW_F6D2MADES"), false),
            ("a reserved EntitySetName (EntityDefinitions in lower case)", With(TableBody(Made, "new_F6d2Made", PrimaryJson()), "EntitySetName", "entitydefinitions"), false),
            ("a reserved EntitySetName (WhoAmI in lower case)", With(TableBody(Made, "new_F6d2Made", PrimaryJson()), "EntitySetName", "whoami"), false),
            ("an invalid EntitySetName", With(TableBody(Made, "new_F6d2Made", PrimaryJson()), "EntitySetName", "new f6d2"), false),
            ("an existing LogicalName", TableBody(Base, "new_F6d2BaseTwo", PrimaryJson()), true),
            ("the EntitySetName of another table", With(TableBody(Made, "new_F6d2Made", PrimaryJson()), "EntitySetName", "new_f6d2bases"), false),
            ("a SchemaName of another table in another casing", TableBody(Made, "NEW_F6D2BASE", PrimaryJson()), false),
            ("a column given twice", TableBody(Made, "new_F6d2Made", PrimaryJson(), ColumnBody("StringAttributeMetadata", "new_name", "new_Name")), false),
            ("a column without a publisher prefix", TableBody(Made, "new_F6d2Made", PrimaryJson(), ColumnBody("StringAttributeMetadata", "f6d2col", "F6d2Col")), false),
            ("a primary name column without a publisher prefix", TableBody(Made, "new_F6d2Made", PrimaryJson(name: "f6d2name")), false),
            ("OwnershipType BusinessOwned", With(TableBody(Made, "new_F6d2Made", PrimaryJson()), "OwnershipType", "BusinessOwned"), false),
            ("OwnershipType OrganizationOwned", With(TableBody("new_f6d2madetwo", "new_F6d2MadeTwo", PrimaryJson()), "OwnershipType", "OrganizationOwned"), false),
        };
        var columnCases = new (string Label, string Table, JsonObject Body, bool Pinned)[]
        {
            ("no LogicalName", Base, ColumnBody("StringAttributeMetadata", null, "new_F6d2Col"), false),
            ("an invalid LogicalName", Base, ColumnBody("StringAttributeMetadata", "new_f6d2 col", "new_F6d2Col"), false),
            ("a LogicalName without a publisher prefix", Base, ColumnBody("StringAttributeMetadata", "f6d2col", "F6d2Col"), false),
            ("an existing column", Base, ColumnBody("StringAttributeMetadata", Text, "new_F6d2Text"), true),
            ("a setting xrmverse does not model (IsValidForAdvancedFind false)", Base,
                With(ColumnBody("StringAttributeMetadata", "new_f6d2col", "new_F6d2Col"), "IsValidForAdvancedFind", new JsonObject { ["Value"] = false, ["CanBeChanged"] = true }), false),
        };

        foreach (var solution in new string?[] { null, Solution, NoSolution })
        {
            (string, string)[] headers = solution is null ? [] : [("MSCRM.SolutionUniqueName", solution)];
            dump.Append("==== ").Append(solution is null ? "without MSCRM.SolutionUniqueName" : "MSCRM.SolutionUniqueName " + solution).Append(" ====\n");
            async Task Created(string who, HttpStatusCode? status)
            {
                if (status != HttpStatusCode.NoContent) return;
                dump.Append("  (after the answer to ").Append(who).Append(")\n").Append(await world.RowsAsync(definitions: true));
                await world.ResetAsync();
            }
            foreach (var (label, body, pinned) in tableCases)
            {
                if (pinned && solution is null)
                {
                    dump.Append("--- POST EntityDefinitions, ").Append(label).Append(": pinned without the header by metadata-write-golden\n");
                    continue;
                }
                await CaseAsync(kit, dump, client, "POST EntityDefinitions, " + label, HttpMethod.Post, Api + "EntityDefinitions", body.ToJsonString(), callers,
                    headers, after: Created);
            }
            foreach (var (label, target, body, pinned) in columnCases)
            {
                if (pinned && solution is null)
                {
                    dump.Append("--- POST …/Attributes, ").Append(label).Append(": pinned without the header by metadata-write-golden\n");
                    continue;
                }
                await CaseAsync(kit, dump, client, "POST …/Attributes, " + label, HttpMethod.Post, EntityPath(ByName(target)) + "/Attributes", body.ToJsonString(),
                    callers, headers, after: Created);
            }
            foreach (var flags in new string[][] { [], ["CanCreateAttributes"] })
            {
                await world.LayAsync(flags);
                var layer = flags.Length == 0 ? "a managed layer with no flag false" : "a managed layer with CanCreateAttributes 0";
                dump.Append(await world.RowsAsync(definitions: true));
                await CaseAsync(kit, dump, client, $"POST …/Attributes, the table {Other} under {layer}", HttpMethod.Post, EntityPath(ByName(Other)) + "/Attributes",
                    ColumnBody("StringAttributeMetadata", "new_f6d2col", "new_F6d2Col").ToJsonString(), callers, headers, after: async (who, status) =>
                    {
                        await Created(who, status);
                        await world.LayAsync(flags);
                    });
                await world.UnlayAsync();
            }
        }

        await world.ResetAsync();
        dump.Append("==== after the cases ====\n").Append(await world.RowsAsync(definitions: true));
        CoreDump.AssertGolden("creates.txt", Normalize(kit, dump.ToString()), Golden);
        Timed(clock, nameof(Creates_are_todays));
    }

    private static JsonObject With(JsonObject body, string name, JsonNode? value)
    {
        body[name] = value;
        return body;
    }
}
