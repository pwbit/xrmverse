using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Async;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using Xrmd.WebApi;
using Xrmd.WebApi.Connector;
using static Xrmd.Integration.Tests.TestHelpers;
using ColumnNode = Xrmd.Query.Model.ColumnNode;
using EntityNode = Xrmd.Query.Model.EntityNode;
using ModelRequest = Xrmd.Model.Messages.Request;
using OneToManyRelationship = Xrmd.Model.Metadata.OneToManyRelationship;
using QueryModel = Xrmd.Query.Model.QueryModel;
using TableDefinition = Xrmd.Model.Metadata.TableDefinition;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6b1, Task 1: the probes of the Web API's record messages (POST, PATCH, GET, DELETE of an entity set, <c>$batch</c>) and of the
/// record JSON (<see cref="ODataJson"/>, <see cref="EntityCollectionJson"/>), written on the code before the entity-set routes move onto
/// the organization service's model door and the JSON onto the model records; the later tasks keep them green with the goldens
/// unchanged. Each probe writes, per case, the request and the answer as received (status, the headers that matter, the body), then
/// what the case reads behind it (the context dumps of a step, the webhook bodies, the queued contexts, the stored row), to its own
/// file under <c>tests/fixtures/webapi-record-golden/</c> (<see cref="CoreDump.AssertGolden"/>: written once, never rewritten). Every
/// test runs on the shared organization with the probe table <c>new_f6bplain</c> (made once and kept); every row a probe makes has a
/// fixed id or is removed by its id, and every step, plug-in type and service endpoint it registers is removed by its id.
/// </summary>
[Collection("xrmd")]
public sealed class WebApiRecordProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "webapi-record-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Plain = "new_f6bplain", PlainId = "new_f6bplainid", PlainSet = "new_f6bplains";
    private const string Kinds = "new_f6akinds", KindsId = "new_f6akindsid";
    private const string Cosmos = "new_ed2cosmos", CosmosId = "new_ed2cosmosid";
    private const string Pid = "partitionid";
    private const string DumpType = "Xrmd.TestPlugins.ContextDumpPlugin";
    private const string SetAttributeType = "Xrmd.TestPlugins.SetAttributePlugin";
    private const string OutputEditorType = "Xrmd.TestPlugins.OutputEditorPlugin";
    private const string Annotations = "odata.include-annotations=\"*\"";

    private static readonly SemaphoreSlim PlainLock = new(1, 1);

    /// <summary>
    /// A fixed id: <c>d0d0d0d0-0000-4000-8000-000000f6b{n:D3}</c> (contexts 1xx, steps 2xx, faults 3xx, values 4xx, Tasks 2 to 4 5xx,
    /// internal rows 6xx, queries 7xx, the probe table's duplicate rule 990 and 991, the non-member's Entra object id 999).
    /// </summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-000000f6b{n:D3}"));

    /// <summary>The Entra object id of the non-member: no <c>systemuser</c> has it.</summary>
    internal static Guid NonMember => Fixed(999);

    /// <summary>The duplicate detection rule of <c>new_f6bplain</c> on <c>new_name</c>, and its condition.</summary>
    internal static Guid DuplicateRule => Fixed(990);

    private static Guid DuplicateCondition => Fixed(991);

    private static string InList(IEnumerable<Guid> ids) => string.Join(", ", ids.Select(i => "'" + i.ToString("D") + "'"));

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    // ==== the probe table ==========================================================================================================

    /// <summary>
    /// <c>new_f6bplain</c>, made once if absent (name fixed, never deleted): user-owned, primary column <c>new_name</c>, the text column
    /// <c>new_text</c>, the whole number <c>new_count</c>, the lookup <c>new_accountid</c> to <c>account</c> (relationship
    /// <c>new_account_new_f6bplain</c>), duplicate detection on for the table, and the duplicate rule <see cref="DuplicateRule"/> on
    /// <c>new_name</c> (Unpublished until a test publishes it: switching the organization's detection off unpublishes every rule).
    /// </summary>
    internal static async Task EnsurePlainTableAsync(CoreScenarioKit kit)
    {
        await PlainLock.WaitAsync();
        try
        {
            var admin = kit.Admin;
            if (kit.Store.GetTable(Plain) is null)
            {
                var entity = Entity(Plain, Plain, "F6b plain");
                entity.OwnershipType = OwnershipTypes.UserOwned;
                await admin.ExecuteAsync(new CreateEntityRequest
                {
                    Entity = entity,
                    PrimaryAttribute = new StringAttributeMetadata
                    {
                        LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = Label("Name"),
                        RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                    },
                });
            }
            bool Has(string column) => kit.Store.GetTable(Plain)?.Attributes?.Any(a => a.LogicalName == column) == true;
            if (!Has("new_text"))
                await admin.ExecuteAsync(new CreateAttributeRequest
                {
                    EntityName = Plain, Attribute = new StringAttributeMetadata { LogicalName = "new_text", SchemaName = "new_Text", MaxLength = 100, DisplayName = Label("Text") },
                });
            if (!Has("new_count"))
                await admin.ExecuteAsync(new CreateAttributeRequest
                {
                    EntityName = Plain, Attribute = new IntegerAttributeMetadata { LogicalName = "new_count", SchemaName = "new_Count", DisplayName = Label("Count") },
                });
            if (!Has("new_accountid"))
                await admin.ExecuteAsync(new CreateOneToManyRequest
                {
                    OneToManyRelationship = new OneToManyRelationshipMetadata
                    {
                        SchemaName = "new_account_new_f6bplain", ReferencedEntity = "account", ReferencingEntity = Plain,
                        CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                    },
                    Lookup = new LookupAttributeMetadata { LogicalName = "new_accountid", SchemaName = "new_accountid", DisplayName = Label("Account") },
                });
            if (kit.Store.GetTable(Plain)!.IsDuplicateDetectionEnabled?.Value != true)
                await admin.ExecuteAsync(new UpdateEntityRequest
                {
                    Entity = new EntityMetadata { LogicalName = Plain, IsDuplicateDetectionEnabled = new BooleanManagedProperty(true) },
                });
            if (await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.duplicaterule WHERE duplicateruleid = @id", ("@id", DuplicateRule)) == 0)
            {
                await admin.CreateAsync(new Entity(DuplicateDetectionSchema.Rule, DuplicateRule)
                {
                    ["name"] = "f6b plain name", ["baseentityname"] = Plain, ["matchingentityname"] = Plain,
                    ["excludeinactiverecords"] = false, ["iscasesensitive"] = false,
                });
                await admin.CreateAsync(new Entity(DuplicateDetectionSchema.Condition, DuplicateCondition)
                {
                    ["regardingobjectid"] = new EntityReference(DuplicateDetectionSchema.Rule, DuplicateRule),
                    ["baseattributename"] = "new_name", ["matchingattributename"] = "new_name",
                    ["operatorcode"] = new OptionSetValue((int)DuplicateDetectionSchema.DuplicateOperator.ExactMatch),
                });
            }
        }
        finally
        {
            PlainLock.Release();
        }
    }

    // ==== the arrangement ==========================================================================================================

    /// <summary>The kit on the shared organization with <c>new_f6bplain</c>, <c>new_ed2cosmos</c> and <c>pb_pipe2log</c> made.</summary>
    private static async Task<CoreScenarioKit> StartAsync(XrmdFixture fx)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsurePlainTableAsync(kit);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await ElasticMessageProbeTests.EnsureCosmosTableAsync(kit);
        await WebApiMetadataProbeTests.EnsureKindsTableAsync(kit);
        await kit.EnsurePipeAsync();
        if (await kit.ScalarAsync("SELECT basecurrencyid FROM data.organization") is Guid currency) kit.Name(currency, "base currency");
        return kit;
    }

    /// <summary>
    /// Runs every step, each in a <c>try</c>/<c>finally</c> of its own (a failing step does not stop the next one); the first failure
    /// is thrown at the end.
    /// </summary>
    internal static async Task StepsAsync(params Func<Task>[] steps)
    {
        Exception? first = null;
        foreach (var step in steps)
        {
            try
            {
                await step();
            }
            catch (Exception ex)
            {
                first ??= ex;
            }
        }
        if (first is not null) throw first;
    }

    /// <summary>
    /// Removes the rows of <paramref name="ids"/>, by id, each table in a step of its own: <c>new_f6bplain</c>, <c>new_ed2cosmos</c>,
    /// <c>new_f6akinds</c>, then <c>account</c>.
    /// </summary>
    private static Task ForgetRowsAsync(CoreScenarioKit kit, IReadOnlyCollection<Guid> ids) => StepsAsync(
        () => kit.ExecAsync($"DELETE FROM data.{Plain} WHERE {PlainId} IN ({InList(ids)})"),
        () => kit.ExecAsync($"DELETE FROM data.{Cosmos} WHERE {CosmosId} IN ({InList(ids)})"),
        () => kit.ExecAsync($"DELETE FROM data.{Kinds} WHERE {KindsId} IN ({InList(ids)})"),
        () => kit.ExecAsync($"DELETE FROM data.account WHERE accountid IN ({InList(ids)})"));

    /// <summary>Deletes the steps and plug-in types of <paramref name="steps"/> and <paramref name="types"/> by id, then invalidates the step registry.</summary>
    internal static Task ForgetRegistrationsAsync(CoreScenarioKit kit, IEnumerable<Guid> steps, IEnumerable<Guid> types) => StepsAsync(
    [
        .. steps.ToList().Select<Guid, Func<Task>>(step => () =>
            TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.sdkmessageprocessingstep WHERE sdkmessageprocessingstepid = @id", ("@id", step))),
        .. types.ToList().Select<Guid, Func<Task>>(type => () =>
            TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.plugintype WHERE plugintypeid = @id", ("@id", type))),
        () =>
        {
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            return Task.CompletedTask;
        },
    ]);

    /// <summary>Deletes the service endpoint <paramref name="endpoint"/>, its steps and its secret, by id.</summary>
    internal static Task ForgetEndpointAsync(CoreScenarioKit kit, Guid endpoint) => StepsAsync(
        () => TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.sdkmessageprocessingstep WHERE eventhandler = @id", ("@id", endpoint)),
        async () =>
        {
            if (await TestSql.CountAsync(kit.ConnectionString, $"SELECT COUNT(*) FROM data.{ServiceEndpointSchema.Table} WHERE serviceendpointid = @id",
                    ("@id", endpoint)) > 0)
                await kit.Admin.DeleteAsync(ServiceEndpointSchema.Table, endpoint);
        },
        () => TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM meta.serviceendpoint_secret WHERE serviceendpointid = @id", ("@id", endpoint)),
        () =>
        {
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            return Task.CompletedTask;
        });

    /// <summary>The ids of the <c>pb_pipe2log</c> rows (the context dump's log).</summary>
    internal static async Task<HashSet<Guid>> DumpIdsAsync(CoreScenarioKit kit) =>
        [.. (await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {TestEntities.PipeLog2}id FROM data.{TestEntities.PipeLog2}")).Select(r => (Guid)r[0]!)];

    /// <summary>Deletes, by id, the <c>pb_pipe2log</c> rows not in <paramref name="before"/> (the rows a case's steps wrote).</summary>
    internal static async Task ForgetDumpsAsync(CoreScenarioKit kit, HashSet<Guid> before)
    {
        foreach (var id in await DumpIdsAsync(kit))
            if (!before.Contains(id))
                await TestSql.ExecAsync(kit.ConnectionString, $"DELETE FROM data.{TestEntities.PipeLog2} WHERE {TestEntities.PipeLog2}id = @id", ("@id", id));
    }

    private static readonly Regex PluginToken = new("@obj[0-9a-f]{8}-[0-9]+");

    /// <summary>
    /// The dumps the case's steps wrote (the <c>pb_pipe2log</c> rows not in <paramref name="before"/>), in their sequence order, each
    /// whole (without its <c>Seq:</c> line), the plug-in's identity tokens numbered <c>@1</c>, <c>@2</c>... in first-seen order.
    /// </summary>
    internal static async Task<string> DumpsAsync(CoreScenarioKit kit, HashSet<Guid> before)
    {
        var dumps = new List<(int Seq, string Name, string Data)>();
        foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {TestEntities.PipeLog2}id, pb_name, pb_data FROM data.{TestEntities.PipeLog2}"))
        {
            if (before.Contains((Guid)row[0]!)) continue;
            var data = ((string?)row[2] ?? "").Replace("\r\n", "\n", StringComparison.Ordinal);
            var eol = data.IndexOf('\n', StringComparison.Ordinal);
            dumps.Add((int.Parse(data[..eol].Replace("Seq: ", "", StringComparison.Ordinal), CultureInfo.InvariantCulture), (string)row[1]!, data[(eol + 1)..]));
        }
        var text = new StringBuilder("  dumps: ").Append(I(dumps.Count)).Append('\n');
        foreach (var (_, name, data) in dumps.OrderBy(d => d.Seq))
            text.Append("  --- dump ").Append(name).Append(" ---\n").Append(Indent(data, 2));
        var tokens = new Dictionary<string, string>();
        return PluginToken.Replace(text.ToString(), m =>
        {
            if (!tokens.TryGetValue(m.Value, out var n)) tokens[m.Value] = n = "@" + I(tokens.Count + 1);
            return n;
        });
    }

    /// <summary>The ids of the <c>asyncoperation</c> rows.</summary>
    internal static async Task<HashSet<Guid>> JobIdsAsync(CoreScenarioKit kit) =>
        [.. (await TestSql.RowsAsync(kit.ConnectionString, "SELECT asyncoperationid FROM data.asyncoperation")).Select(r => (Guid)r[0]!)];

    /// <summary>
    /// Deletes, one id at a time, the <c>asyncoperation</c> rows not in the whole-table snapshot <paramref name="before"/>: the jobs the
    /// case queued (the <c>xrmd</c> collection runs one test at a time and the fixture's async worker is off).
    /// </summary>
    internal static async Task ForgetJobsAsync(CoreScenarioKit kit, HashSet<Guid> before)
    {
        foreach (var id in await JobIdsAsync(kit))
            if (!before.Contains(id))
                await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.asyncoperation WHERE asyncoperationid = @id", ("@id", id));
    }

    private static readonly Regex PayloadDate =
        new(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?|\\?/Date\(-?\d+([+-]\d{4})?\)\\?/");
    private static readonly Regex XmlRowVersion = new(@"(<(\w+:)?RowVersion>)[^<]+");

    /// <summary>The jobs the case queued (the <c>asyncoperation</c> rows not in <paramref name="before"/>): name, message, state and the stored context.</summary>
    internal static async Task<string> JobsAsync(CoreScenarioKit kit, HashSet<Guid> before)
    {
        var jobs = (await TestSql.RowsAsync(kit.ConnectionString, "SELECT asyncoperationid, messagename, operationtype, statecode, data FROM data.asyncoperation"))
            .Where(r => !before.Contains((Guid)r[0]!)).ToList();
        var text = new StringBuilder("  queued jobs: ").Append(I(jobs.Count)).Append('\n');
        foreach (var job in jobs)
        {
            text.Append("    messagename=").Append(job[1] is string m ? CoreDump.Quote(m) : "null").Append(", operationtype=")
                .Append(Convert.ToString(job[2], CultureInfo.InvariantCulture)).Append(", statecode=").Append(Convert.ToString(job[3], CultureInfo.InvariantCulture)).Append('\n');
            var data = job[4] as string ?? "";
            string pretty;
            try
            {
                pretty = System.Xml.Linq.XDocument.Parse(data).ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
            }
            catch (System.Xml.XmlException)
            {
                pretty = data;
            }
            pretty = PayloadDate.Replace(pretty, "{date}");
            pretty = XmlRowVersion.Replace(pretty, m => m.Groups[1].Value + "{rowversion}");
            text.Append(Indent(pretty, 6));
        }
        return text.ToString();
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly Regex PayloadRowVersion = new(@"(""RowVersion"": "")[^""]*");

    /// <summary>
    /// A webhook body, indented with its members in the order received; dates and row versions by role (ids by the kit). With
    /// <paramref name="sortKeyValues"/>, every array of <c>{"key", "value"}</c> pairs is written sorted by key.
    /// </summary>
    internal static string Payload(string body, bool sortKeyValues)
    {
        var node = JsonNode.Parse(body)!;
        if (sortKeyValues) SortKeyValues(node);
        var text = node.ToJsonString(Indented).Replace("\r\n", "\n", StringComparison.Ordinal);
        text = PayloadDate.Replace(text, "{date}");
        return PayloadRowVersion.Replace(text, m => m.Groups[1].Value + "{rowversion}");
    }

    private static void SortKeyValues(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (_, child) in o.ToList()) SortKeyValues(child);
                break;
            case JsonArray a:
                foreach (var child in a) SortKeyValues(child);
                if (a.Count > 1 && a.All(i => i is JsonObject item && item.ContainsKey("key")))
                {
                    var sorted = a.Select(i => i!.DeepClone()).OrderBy(i => i!["key"]!.ToJsonString(), StringComparer.Ordinal).ToList();
                    a.Clear();
                    foreach (var item in sorted) a.Add(item);
                }
                break;
        }
    }

    internal static string Indent(string text, int spaces)
    {
        var pad = new string(' ', spaces);
        return string.Concat(text.TrimEnd('\n').Split('\n').Select(l => pad + l + "\n"));
    }

    internal static Exception Unwrap(Exception ex) => ex is AggregateException { InnerException: { } inner } ? inner : ex;

    private static string OneLine(string text) => text.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

    /// <summary><c>{type}|0x{code:X8}|{status}|{message}</c> of a fault.</summary>
    internal static string FaultText(Exception fault) => fault switch
    {
        XrmdFaultException x => string.Create(CultureInfo.InvariantCulture, $"{x.GetType().Name}|0x{x.ErrorCode:X8}|{x.HttpStatus}|{OneLine(x.Message)}"),
        _ => fault.GetType().Name + "|-|-|" + OneLine(fault.Message),
    };

    /// <summary>The columns of a stored row read back, by name.</summary>
    private static string StoredText(string label, Entity entity) =>
        CoreDump.ValueText(label, entity.Attributes.OrderBy(a => a.Key, StringComparer.Ordinal).ToDictionary(a => a.Key, a => a.Value), fixedDates: true);

    /// <summary>
    /// The row <paramref name="id"/> of <paramref name="table"/> read back through the organization service as the administrator (an
    /// elastic row by its key and <paramref name="partition"/>), the columns <paramref name="columns"/> by name; or the fault.
    /// </summary>
    private static async Task<string> StoredAsync(CoreScenarioKit kit, string table, Guid id, string? partition, params string[] columns)
    {
        try
        {
            if (table == Cosmos)
            {
                var keys = new KeyAttributeCollection { { CosmosId, id } };
                if (partition is not null) keys.Add(Pid, partition);
                var response = await kit.Admin.ExecuteAsync(new RetrieveRequest { Target = new EntityReference(Cosmos, keys), ColumnSet = new ColumnSet(columns) });
                return StoredText("stored " + table, (Entity)response.Results["Entity"]);
            }
            return StoredText("stored " + table, await kit.Admin.RetrieveAsync(table, id, new ColumnSet(columns)));
        }
        catch (Exception ex)
        {
            return "stored " + table + ": " + FaultText(Unwrap(ex)) + "\n";
        }
    }

    // ==== the Web API dump ===========================================================================================================

    /// <summary>
    /// The Web API cases of one golden file: each request as sent (method, path, the headers that matter, body) and the answer as
    /// received (status, <c>OData-EntityId</c>, <c>Location</c>, <c>Preference-Applied</c> and <c>x-ms-session-token</c> when set, the
    /// body). A line break of a multipart body (<c>\r\n</c>) is written <c>\n</c>.
    /// </summary>
    private sealed class Dump(XrmdFixture fx, HttpClient client)
    {
        private static readonly string[] AnswerHeaders = ["OData-EntityId", "Location", "Preference-Applied", "x-ms-session-token"];

        public StringBuilder Text { get; } = new();

        public void Section(string name) => Text.Append("==== ").Append(name).Append(" ====\n");

        /// <summary>One case; returns the status and the body text. <paramref name="sortMembers"/> writes a JSON object's members by name.</summary>
        public async Task<(HttpStatusCode Status, string Body)> CaseAsync(string label, HttpMethod method, string path, string? body = null,
            (string Name, string Value)[]? headers = null, bool sortMembers = false, Func<string, string>? shape = null, string? contentType = null,
            Guid? objectId = null, string? caller = null)
        {
            using var request = new HttpRequestMessage(method, Api + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(objectId ?? fx.AdminObjectId, fx.BaseUrl));
            Text.Append("--- ").Append(label).Append('\n');
            if (caller is not null) Text.Append("> (as ").Append(caller).Append(")\n");
            Text.Append("> ").Append(method.Method).Append(' ').Append(Api).Append(path).Append('\n');
            foreach (var (name, value) in headers ?? [])
            {
                request.Headers.TryAddWithoutValidation(name, value);
                Text.Append("> ").Append(name).Append(": ").Append(value).Append('\n');
            }
            if (body is not null)
            {
                request.Content = new StringContent(body, Encoding.UTF8);
                request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType ?? "application/json");
                if (contentType is not null) Text.Append("> Content-Type: ").Append(contentType).Append('\n');
                Text.Append("> ").Append(body.Replace("\r\n", "\n", StringComparison.Ordinal)).Append('\n');
            }
            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Text.Append("< ").Append(I((int)response.StatusCode)).Append(' ').Append(response.StatusCode).Append('\n');
            foreach (var name in AnswerHeaders)
                if (response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values))
                    Text.Append("< ").Append(name).Append(": ").Append(string.Join(", ", values)).Append('\n');
            var written = shape is not null ? shape(text) : sortMembers ? SortMembers(text) : text;
            if (written.Length > 0) Text.Append("< ").Append(written.Replace("\r\n", "\n", StringComparison.Ordinal)).Append('\n');
            return (response.StatusCode, text);
        }
    }

    /// <summary>A JSON object with its members written by name (ordinal); any other text as it is.</summary>
    internal static string SortMembers(string text)
    {
        if (JsonNode.Parse(text) is not JsonObject json) return text;
        var sorted = new JsonObject();
        foreach (var (key, value) in json.OrderBy(p => p.Key, StringComparer.Ordinal)) sorted[key] = value?.DeepClone();
        return sorted.ToJsonString();
    }

    /// <summary>A JSON collection answer with the members of each record written by name; any other text as it is.</summary>
    internal static string SortRecordMembers(string text)
    {
        if (JsonNode.Parse(text) is not JsonObject json || json["value"] is not JsonArray records) return SortMembers(text);
        var sorted = new JsonArray();
        foreach (var record in records) sorted.Add(JsonNode.Parse(SortMembers(record!.ToJsonString())));
        json["value"] = sorted;
        return json.ToJsonString();
    }

    private static readonly Regex IsoDate = new(@"\b(\d{4})-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?Z");
    private static readonly Regex ETag = new(@"W/(\\u0022|\\""|"")\d+(\\u0022|\\""|"")");
    private static readonly Regex VersionNumber = new(@"""versionnumber"":\d+");
    private static readonly Regex DumpVersion = new(@"(versionnumber: Int64:)\d+");
    private static readonly Regex DumpRowVersion = new(@"(RowVersion: String:"")\d+");
    private static readonly Regex PayloadVersion = new(@"(""key"": ""versionnumber"",\s*""value"": )\d+");
    private static readonly Regex SessionToken = new(@"(?<![\w.])0:\d+\b");

    /// <summary>
    /// The golden text: the base URL as <c>{base}</c>, ids by role (<see cref="CoreScenarioKit.Normalize"/>, dates before
    /// <see cref="CoreDump.FixedDateYear"/> kept), a later ISO date <c>{date}</c>, an etag <c>W/"{etag}"</c>, a <c>versionnumber</c>
    /// <c>{version}</c>, a row version <c>{rowversion}</c>, an elastic session token <c>0:{version}</c>.
    /// </summary>
    private string Normalize(CoreScenarioKit kit, string text)
    {
        text = text.Replace(fx.BaseUrl.TrimEnd('/'), "{base}", StringComparison.Ordinal);
        text = IsoDate.Replace(text, m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) < CoreDump.FixedDateYear ? m.Value : "{date}");
        text = ETag.Replace(text, "W/$1{etag}$2");
        text = VersionNumber.Replace(text, "\"versionnumber\":\"{version}\"");
        text = DumpVersion.Replace(text, "$1{version}");
        text = DumpRowVersion.Replace(text, "$1{rowversion}");
        text = PayloadVersion.Replace(text, "$1\"{version}\"");
        text = SessionToken.Replace(text, "0:{version}");
        return kit.Normalize(text, keepFixedDates: true);
    }

    private void Timed(Stopwatch clock, string test) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{test}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));

    // ==== Contexts_are_todays ======================================================================================================

    /// <summary>A synchronous webhook step of <paramref name="endpoint"/> at stage 40 on <paramref name="message"/> of <paramref name="table"/>.</summary>
    private static Task<Guid> WebhookStepAsync(CoreScenarioKit kit, Guid endpoint, string message, string table) =>
        kit.Admin.CreateAsync(new Entity("sdkmessageprocessingstep")
        {
            ["name"] = $"f6b hook {message} {table}",
            ["sdkmessageid"] = new EntityReference("sdkmessage", SdkMessageCatalog.MessageId(message)),
            ["sdkmessagefilterid"] = new EntityReference("sdkmessagefilter", SdkMessageCatalog.FilterId(message, table)),
            ["eventhandler"] = new EntityReference(ServiceEndpointSchema.Table, endpoint),
            ["stage"] = new OptionSetValue(40),
            ["mode"] = new OptionSetValue(0),
            ["rank"] = 2,
        });

    /// <summary>
    /// Review Focus 2 (<c>contexts.txt</c>): <c>ContextDumpPlugin</c> at stages 10, 20 and 40 (rank 1) and a webhook step at 40 (rank 2)
    /// on Create, Update, Retrieve, RetrieveMultiple and Delete of <c>new_f6bplain</c> and <c>new_ed2cosmos</c>, and an asynchronous step
    /// on Create of <c>new_f6bplain</c>. Per Web API case: the request and answer, the dumps in sequence order, each webhook body, the
    /// queued jobs and the stored row read back.
    /// </summary>
    [Fact]
    public async Task Contexts_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var (account, posted, represented, upserted, createOnly, cosmosRow, endpoint) = (Fixed(101), Fixed(110), Fixed(111), Fixed(112), Fixed(113), Fixed(120), Fixed(190));
        var all = new List<Guid> { account, posted, represented, upserted, createOnly, cosmosRow };
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        Task CleanAsync() => StepsAsync(() => ForgetRegistrationsAsync(kit, steps, types), () => ForgetEndpointAsync(kit, endpoint), () => ForgetRowsAsync(kit, all));
        await CleanAsync();
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        try
        {
            kit.Name(account, "account");
            kit.Name(posted, "posted row");
            kit.Name(represented, "represented row");
            kit.Name(upserted, "upserted row");
            kit.Name(createOnly, "create-only row");
            kit.Name(cosmosRow, "cosmos row");
            kit.Name(endpoint, "endpoint");
            await kit.Admin.CreateAsync(new Entity("account", account) { ["name"] = "f6b ctx account" });
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, DumpType);
            types.Add(dumpType);
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, endpoint)
            {
                ["name"] = "f6b contexts hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6b-k3y",
            });
            foreach (var table in new[] { Plain, Cosmos })
                foreach (var message in new[] { "Create", "Update", "Retrieve", "RetrieveMultiple", "Delete" })
                {
                    foreach (var stage in new[] { 10, 20, 40 })
                        steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, table, stage, config: TestEntities.PipeLog2));
                    steps.Add(await WebhookStepAsync(kit, endpoint, message, table));
                }
            steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, "Create", Plain, 40, mode: 1, rank: 3, config: TestEntities.PipeLog2));
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();

            async Task CaseAsync(string label, HttpMethod method, string path, string? body, (string, string)[] headers, Guid? stored,
                bool allColumns = false)
            {
                var dumpsBefore = await DumpIdsAsync(kit);
                var jobsBefore = await JobIdsAsync(kit);
                while (receiver.Requests.TryDequeue(out _)) { }
                try
                {
                    await dump.CaseAsync(label, method, path, body, headers, sortMembers: allColumns);
                    dump.Text.Append(await DumpsAsync(kit, dumpsBefore));
                    var bodies = receiver.Requests.ToList();
                    dump.Text.Append("  webhook bodies: ").Append(I(bodies.Count)).Append(allColumns ? " (key-value pairs by key)" : "").Append('\n');
                    foreach (var received in bodies) dump.Text.Append(Indent(Payload(received.Text, allColumns), 4));
                    receiver.Errors.Should().BeEmpty();
                    dump.Text.Append(await JobsAsync(kit, jobsBefore));
                    if (stored is { } id)
                        dump.Text.Append(path.StartsWith(PlainSet, StringComparison.Ordinal)
                            ? await StoredAsync(kit, Plain, id, null, "new_name", "new_text", "new_count", "new_accountid")
                            : await StoredAsync(kit, Cosmos, id, "f6b-p", "pb_name", "new_whole", Pid));
                }
                finally
                {
                    try { await ForgetDumpsAsync(kit, dumpsBefore); }
                    finally { await ForgetJobsAsync(kit, jobsBefore); }
                }
            }

            dump.Section(Plain);
            await CaseAsync("POST with MSCRM.SolutionUniqueName and MSCRM.SuppressDuplicateDetection", HttpMethod.Post, PlainSet,
                $$"""{"{{PlainId}}":"{{posted}}","new_name":"f6b ctx posted","new_text":"t0","new_count":1,"new_accountid@odata.bind":"/accounts({{account}})"}""",
                [("MSCRM.SolutionUniqueName", "f6bsolution"), ("MSCRM.SuppressDuplicateDetection", "true")], posted);
            await CaseAsync("POST with Prefer: return=representation (members by name)", HttpMethod.Post, PlainSet,
                $$"""{"{{PlainId}}":"{{represented}}","new_name":"f6b ctx represented","new_count":2}""", [("Prefer", "return=representation")], represented,
                allColumns: true);
            await CaseAsync("PATCH as upsert, creating", HttpMethod.Patch, $"{PlainSet}({upserted})",
                """{"new_name":"f6b ctx upserted","new_count":3}""", [], upserted);
            await CaseAsync("PATCH as upsert, updating", HttpMethod.Patch, $"{PlainSet}({upserted})", """{"new_text":"t1"}""", [], upserted);
            await CaseAsync("PATCH with If-Match: *", HttpMethod.Patch, $"{PlainSet}({upserted})", """{"new_count":4}""", [("If-Match", "*")], upserted);
            await CaseAsync("PATCH with If-None-Match: *", HttpMethod.Patch, $"{PlainSet}({createOnly})",
                """{"new_name":"f6b ctx create-only"}""", [("If-None-Match", "*")], createOnly);
            await CaseAsync("GET by id, all columns (members by name)", HttpMethod.Get, $"{PlainSet}({posted})", null, [], null, allColumns: true);
            await CaseAsync("GET by id with $select", HttpMethod.Get, $"{PlainSet}({posted})?$select=new_name,new_count", null, [], null);
            await CaseAsync("GET of the collection", HttpMethod.Get,
                $"{PlainSet}?$select=new_name,new_count&$filter=startswith(new_name,'f6b ctx')&$orderby=new_name", null, [], null);
            var fetch = $"<fetch><entity name='{Plain}'><attribute name='new_name'/><attribute name='new_count'/><filter><condition attribute='new_name' operator='like' value='f6b ctx%'/></filter><order attribute='new_name'/></entity></fetch>";
            await CaseAsync("GET with fetchXml", HttpMethod.Get, $"{PlainSet}?fetchXml={Uri.EscapeDataString(fetch)}", null, [], null);
            await CaseAsync("DELETE", HttpMethod.Delete, $"{PlainSet}({posted})", null, [], posted);

            dump.Section(Cosmos);
            var cosmosSet = kit.Store.GetTable(Cosmos)!.EntitySetName!;
            var key = $"({CosmosId}={cosmosRow},{Pid}='f6b-p')";
            await CaseAsync("POST", HttpMethod.Post, cosmosSet, $$"""{"{{CosmosId}}":"{{cosmosRow}}","pb_name":"f6b ctx cosmos","{{Pid}}":"f6b-p","new_whole":1}""", [], cosmosRow);
            await CaseAsync("PATCH by key and partition", HttpMethod.Patch, cosmosSet + key, """{"new_whole":2}""", [], cosmosRow);
            await CaseAsync("GET by key and partition", HttpMethod.Get, cosmosSet + key + $"?$select=pb_name,new_whole,{Pid}", null, [], null);
            await CaseAsync("DELETE by key and partition", HttpMethod.Delete, cosmosSet + key, null, [], cosmosRow);
        }
        finally
        {
            options.WebhookAllowAnyPort = allowAnyPort;
            await CleanAsync();
        }
        CoreDump.AssertGolden("contexts.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Contexts_are_todays));
    }

    // ==== Steps_are_todays =========================================================================================================

    /// <summary>
    /// Review Focus 1 (<c>steps.txt</c>). Section <c>pre-operation</c>: <c>SetAttributePlugin</c> at 20 on Create and Update of
    /// <c>new_f6bplain</c> setting <c>new_text</c> (and its registration on Upsert), then POST and PATCH (upsert create, upsert update,
    /// <c>If-Match: *</c>, <c>If-None-Match: *</c>) with <c>Prefer: return=representation</c>, each with the stored row. Section
    /// <c>post-operation</c>: <c>OutputEditorPlugin</c> at 40 on Retrieve and RetrieveMultiple setting <c>new_text</c>, a column the rows
    /// do not hold, then GET by id with <c>$select</c> and with <c>$expand</c>, GET of the collection with <c>$select</c> and with
    /// <c>$expand</c>, and FetchXML; then <c>replace:marker</c> on Retrieve and a GET by id.
    /// </summary>
    [Fact]
    public async Task Steps_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var (account, posted, upserted, createOnly, out1, out2) = (Fixed(201), Fixed(210), Fixed(211), Fixed(212), Fixed(220), Fixed(221));
        var all = new List<Guid> { account, posted, upserted, createOnly, out1, out2 };
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        Task CleanAsync() => StepsAsync(() => ForgetRegistrationsAsync(kit, steps, types), () => ForgetRowsAsync(kit, all));
        await CleanAsync();
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        try
        {
            kit.Name(account, "account");
            kit.Name(posted, "posted row");
            kit.Name(upserted, "upserted row");
            kit.Name(createOnly, "create-only row");
            kit.Name(out1, "row 1");
            kit.Name(out2, "row 2");
            await kit.Admin.CreateAsync(new Entity("account", account) { ["name"] = "f6b step account" });
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var setType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, SetAttributeType);
            types.Add(setType);
            var editorType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, OutputEditorType);
            types.Add(editorType);
            var representation = new[] { ("Prefer", "return=representation") };
            async Task<string> StoredPlainAsync(Guid id) => await StoredAsync(kit, Plain, id, null, "new_name", "new_text", "new_count", "new_accountid");

            dump.Section("pre-operation");
            var pre = new List<Guid>();
            pre.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, setType, "Create", Plain, 20, config: "new_text=f6b set at 20 on Create"));
            pre.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, setType, "Update", Plain, 20, config: "new_text=f6b set at 20 on Update"));
            steps.AddRange(pre);
            try
            {
                var upsertStep = await PluginTestHelper.RegisterStepAsync(kit.Admin, setType, "Upsert", Plain, 20, config: "new_text=f6b set at 20 on Upsert");
                steps.Add(upsertStep);
                pre.Add(upsertStep);
                dump.Text.Append("registration at 20 on Upsert of new_f6bplain: registered\n");
            }
            catch (Exception ex)
            {
                dump.Text.Append("registration at 20 on Upsert of new_f6bplain: ").Append(FaultText(Unwrap(ex))).Append('\n');
            }
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            await dump.CaseAsync("POST (members by name)", HttpMethod.Post, PlainSet,
                $$"""{"{{PlainId}}":"{{posted}}","new_name":"f6b step posted","new_count":1,"new_accountid@odata.bind":"/accounts({{account}})"}""", representation,
                sortMembers: true);
            dump.Text.Append(await StoredPlainAsync(posted));
            await dump.CaseAsync("PATCH as upsert, creating (members by name)", HttpMethod.Patch, $"{PlainSet}({upserted})", """{"new_name":"f6b step upserted","new_count":2}""",
                representation, sortMembers: true);
            dump.Text.Append(await StoredPlainAsync(upserted));
            await dump.CaseAsync("PATCH as upsert, updating (members by name)", HttpMethod.Patch, $"{PlainSet}({upserted})", """{"new_count":3}""", representation,
                sortMembers: true);
            dump.Text.Append(await StoredPlainAsync(upserted));
            await dump.CaseAsync("PATCH with If-Match: * (members by name)", HttpMethod.Patch, $"{PlainSet}({upserted})", """{"new_count":4}""",
                [.. representation, ("If-Match", "*")], sortMembers: true);
            dump.Text.Append(await StoredPlainAsync(upserted));
            await dump.CaseAsync("PATCH with If-None-Match: * (members by name)", HttpMethod.Patch, $"{PlainSet}({createOnly})", """{"new_name":"f6b step create-only"}""",
                [.. representation, ("If-None-Match", "*")], sortMembers: true);
            dump.Text.Append(await StoredPlainAsync(createOnly));
            await ForgetRegistrationsAsync(kit, pre, []);

            dump.Section("post-operation");
            await kit.Admin.CreateAsync(new Entity(Plain, out1) { ["new_name"] = "f6b out 1", ["new_count"] = 1, ["new_accountid"] = new EntityReference("account", account) });
            await kit.Admin.CreateAsync(new Entity(Plain, out2) { ["new_name"] = "f6b out 2", ["new_count"] = 2, ["new_accountid"] = new EntityReference("account", account) });
            var post = new List<Guid>
            {
                await PluginTestHelper.RegisterStepAsync(kit.Admin, editorType, "Retrieve", Plain, 40, config: "new_text=f6b set at 40"),
                await PluginTestHelper.RegisterStepAsync(kit.Admin, editorType, "RetrieveMultiple", Plain, 40, config: "new_text=f6b set at 40"),
            };
            steps.AddRange(post);
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            const string Mine = "$filter=startswith(new_name,'f6b out')&$orderby=new_name";
            await dump.CaseAsync("GET by id with $select", HttpMethod.Get, $"{PlainSet}({out1})?$select=new_name,new_count");
            await dump.CaseAsync("GET by id with $select and $expand", HttpMethod.Get, $"{PlainSet}({out1})?$select=new_name,new_count&$expand=new_accountid($select=name)");
            await dump.CaseAsync("GET of the collection with $select", HttpMethod.Get, $"{PlainSet}?$select=new_name,new_count&{Mine}");
            await dump.CaseAsync("GET of the collection with $select and $expand", HttpMethod.Get,
                $"{PlainSet}?$select=new_name,new_count&{Mine}&$expand=new_accountid($select=name)");
            var fetch = $"<fetch><entity name='{Plain}'><attribute name='new_name'/><attribute name='new_count'/><filter><condition attribute='new_name' operator='like' value='f6b out%'/></filter><order attribute='new_name'/>"
                        + "<link-entity name='account' from='accountid' to='new_accountid' alias='acc' link-type='outer'><attribute name='name'/></link-entity></entity></fetch>";
            await dump.CaseAsync("GET with fetchXml", HttpMethod.Get, $"{PlainSet}?fetchXml={Uri.EscapeDataString(fetch)}");
            await ForgetRegistrationsAsync(kit, post, []);
            steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, editorType, "Retrieve", Plain, 40, config: "replace:marker"));
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            await dump.CaseAsync("GET by id with $select, the step replaces the record (replace:marker)", HttpMethod.Get, $"{PlainSet}({out1})?$select=new_name,new_count");
        }
        finally
        {
            await CleanAsync();
        }
        CoreDump.AssertGolden("steps.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Steps_are_todays));
    }

    // ==== Faults_are_todays ========================================================================================================

    /// <summary>
    /// Review Focus 3 (<c>faults.txt</c>). Section <c>http</c>: each pair of cases separates which check comes first (a malformed body on
    /// an unknown and a known entity set; an invalid and a valid value with <c>If-Match</c> and <c>If-None-Match</c>; a create-only PATCH
    /// on the elastic table with a valid and an invalid value; <c>partitionId</c> on a standard table, of a stored and a missing row; a
    /// duplicate with the header false, true and absent; a missing row on GET, PATCH with <c>If-Match: *</c> and DELETE; <c>UnMaskedData</c>
    /// on a GET of a stored and a missing row, of the collection and of an unknown entity set; a body key that differs from the URL and
    /// one that is the same). Section <c>batch</c>: a change set with a valid POST, then the elastic write; the first row afterwards.
    /// Section <c>organization service</c>: the same inputs through the organization service's SDK members, as a member and as a
    /// caller who is no member.
    /// </summary>
    [Fact]
    public async Task Faults_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var all = Enumerable.Range(300, 100).Select(Fixed).ToList();
        var (stored, other, dupOriginal, missing, batchRow, batchCosmos) = (Fixed(301), Fixed(302), Fixed(303), Fixed(398), Fixed(308), Fixed(309));
        await ForgetRowsAsync(kit, all);
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        try
        {
            kit.Name(stored, "stored row");
            kit.Name(other, "other id");
            kit.Name(dupOriginal, "duplicated row");
            kit.Name(missing, "missing row");
            kit.Name(NonMember, "non-member object id");
            for (var i = 304; i <= 309; i++) kit.Name(Fixed(i), "row " + I(i));
            for (var i = 389; i <= 397; i++) kit.Name(Fixed(i), "service row " + I(i));
            await kit.Admin.CreateAsync(new Entity(Plain, stored) { ["new_name"] = "f6b fault stored", ["new_count"] = 1 });
            await kit.Admin.CreateAsync(new Entity(Plain, dupOriginal) { ["new_name"] = "f6b fault duplicate", ["new_count"] = 1 });
            var cosmosSet = kit.Store.GetTable(Cosmos)!.EntitySetName!;

            dump.Section("http");
            await dump.CaseAsync("malformed body, unknown entity set", HttpMethod.Post, "nosuchsets", """{"new_name":""");
            await dump.CaseAsync("malformed body, known entity set", HttpMethod.Post, PlainSet, """{"new_name":""");
            await dump.CaseAsync("invalid value with If-Match and If-None-Match", HttpMethod.Patch, $"{PlainSet}({stored})", """{"new_count":"x"}""",
                [("If-Match", "*"), ("If-None-Match", "*")]);
            await dump.CaseAsync("valid value with If-Match and If-None-Match", HttpMethod.Patch, $"{PlainSet}({stored})", """{"new_count":2}""",
                [("If-Match", "*"), ("If-None-Match", "*")]);
            var cosmosKey = $"({CosmosId}={Fixed(307)},{Pid}='f6b-p')";
            await dump.CaseAsync("create-only PATCH on the elastic table, valid value", HttpMethod.Patch, cosmosSet + cosmosKey, """{"pb_name":"f6b fault"}""",
                [("If-None-Match", "*")]);
            await dump.CaseAsync("create-only PATCH on the elastic table, invalid value", HttpMethod.Patch, cosmosSet + cosmosKey, """{"new_whole":"x"}""",
                [("If-None-Match", "*")]);
            await dump.CaseAsync("partitionId on a standard table, GET of a stored row", HttpMethod.Get, $"{PlainSet}({stored})?partitionId=p&$select=new_name");
            await dump.CaseAsync("partitionId on a standard table, GET of a missing row", HttpMethod.Get, $"{PlainSet}({missing})?partitionId=p&$select=new_name");
            await dump.CaseAsync("partitionId on a standard table, DELETE of a missing row", HttpMethod.Delete, $"{PlainSet}({missing})?partitionId=p");

            var duplicates = await kit.DuplicatesAsync();
            await duplicates.SetOrganizationAsync(true, true);
            try
            {
                if (await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.duplicaterule WHERE duplicateruleid = @id AND statuscode = @published",
                        ("@id", DuplicateRule), ("@published", DuplicateDetectionSchema.RuleStatus.Published)) == 0)
                    await duplicates.PublishAndRunAsync(DuplicateRule);
                string Body(Guid id) => $$"""{"{{PlainId}}":"{{id}}","new_name":"f6b fault duplicate"}""";
                await dump.CaseAsync("duplicate, MSCRM.SuppressDuplicateDetection: false", HttpMethod.Post, PlainSet, Body(Fixed(304)),
                    [("MSCRM.SuppressDuplicateDetection", "false")]);
                await dump.CaseAsync("duplicate, MSCRM.SuppressDuplicateDetection: true", HttpMethod.Post, PlainSet, Body(Fixed(305)),
                    [("MSCRM.SuppressDuplicateDetection", "true")]);
                await dump.CaseAsync("duplicate, no header", HttpMethod.Post, PlainSet, Body(Fixed(306)));
                await dump.CaseAsync("duplicate, PATCH as upsert, MSCRM.SuppressDuplicateDetection: false", HttpMethod.Patch, $"{PlainSet}({Fixed(304)})",
                    """{"new_name":"f6b fault duplicate"}""", [("MSCRM.SuppressDuplicateDetection", "false")]);
                foreach (var id in new[] { 304, 305, 306 }) dump.Text.Append(await StoredAsync(kit, Plain, Fixed(id), null, "new_name"));
            }
            finally
            {
                await duplicates.SetOrganizationAsync(true, false);
            }

            await dump.CaseAsync("missing row, GET", HttpMethod.Get, $"{PlainSet}({missing})?$select=new_name");
            await dump.CaseAsync("missing row, PATCH with If-Match: *", HttpMethod.Patch, $"{PlainSet}({missing})", """{"new_name":"f6b fault"}""", [("If-Match", "*")]);
            await dump.CaseAsync("missing row, DELETE", HttpMethod.Delete, $"{PlainSet}({missing})");
            await dump.CaseAsync("UnMaskedData on a GET of a stored row", HttpMethod.Get, $"{PlainSet}({stored})?$select=new_name&UnMaskedData=true");
            await dump.CaseAsync("UnMaskedData on a GET of a missing row", HttpMethod.Get, $"{PlainSet}({missing})?$select=new_name&UnMaskedData=true");
            await dump.CaseAsync("UnMaskedData on a GET of the collection", HttpMethod.Get, $"{PlainSet}?$select=new_name&UnMaskedData=true");
            await dump.CaseAsync("UnMaskedData on a GET of an unknown entity set", HttpMethod.Get, $"nosuchsets({missing})?UnMaskedData=true");
            await dump.CaseAsync("a body key that differs from the URL", HttpMethod.Patch, $"{PlainSet}({stored})",
                $$"""{"{{PlainId}}":"{{other}}","new_name":"f6b fault other"}""");
            await dump.CaseAsync("a body key that is the URL's", HttpMethod.Patch, $"{PlainSet}({stored})",
                $$"""{"{{PlainId}}":"{{stored}}","new_name":"f6b fault same"}""");
            dump.Text.Append(await StoredAsync(kit, Plain, stored, null, "new_name", "new_count"));

            dump.Section("batch");
            const string Batch = "batch_f6b", ChangeSet = "changeset_f6b";
            static string Part(string method, string url, string json, string contentId) =>
                "Content-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n" + $"Content-ID: {contentId}\r\n\r\n" +
                $"{method} {url} HTTP/1.1\r\nContent-Type: application/json; type=entry\r\n\r\n{json}\r\n";
            var changeSet = $"Content-Type: multipart/mixed; boundary={ChangeSet}\r\n\r\n"
                            + $"--{ChangeSet}\r\n" + Part("POST", Api + PlainSet, $$"""{"{{PlainId}}":"{{batchRow}}","new_name":"f6b fault batch"}""", "1")
                            + $"--{ChangeSet}\r\n" + Part("POST", Api + cosmosSet, $$"""{"{{CosmosId}}":"{{batchCosmos}}","pb_name":"f6b fault batch","{{Pid}}":"f6b-p"}""", "2")
                            + $"--{ChangeSet}--\r\n";
            await dump.CaseAsync("a change set: a valid POST, then a POST to the elastic table", HttpMethod.Post, "$batch",
                $"--{Batch}\r\n{changeSet}--{Batch}--\r\n", contentType: $"multipart/mixed; boundary=\"{Batch}\"");
            await dump.CaseAsync("the first row afterwards", HttpMethod.Get, $"{PlainSet}({batchRow})?$select=new_name");
            dump.Text.Append("stored new_ed2cosmos rows of the batch: ")
                .Append(I(await TestSql.CountAsync(kit.ConnectionString, $"SELECT COUNT(*) FROM data.{Cosmos} WHERE {CosmosId} = @id", ("@id", batchCosmos)))).Append('\n');

            dump.Section("organization service");
            ColumnSet Columns() => new("new_name");
            var cases = new (string Name, Func<OrganizationService, Task<object?>> Call)[]
            {
                ("Create of an unknown table", s => Execute(s, new CreateRequest { Target = new Entity("new_f6bnosuch", Fixed(390)) { ["new_name"] = "f6b" } })),
                ("Create with an invalid value", s => Execute(s, new CreateRequest { Target = new Entity(Plain, Fixed(391)) { ["new_name"] = "f6b svc", ["new_count"] = "x" } })),
                ("Create", s => Execute(s, new CreateRequest { Target = new Entity(Plain, Fixed(392)) { ["new_name"] = "f6b svc created" } })),
                ("Create with SuppressDuplicateDetection and SolutionUniqueName", s => Execute(s, new CreateRequest
                {
                    Target = new Entity(Plain, Fixed(397)) { ["new_name"] = "f6b svc parameters" }, ["SuppressDuplicateDetection"] = true,
                    ["SolutionUniqueName"] = "f6bsolution",
                })),
                ("Create with partitionId on a standard table", s => Execute(s, new CreateRequest
                {
                    Target = new Entity(Plain, Fixed(389)) { ["new_name"] = "f6b svc partition" }, ["partitionId"] = "p",
                })),
                ("Retrieve of a missing row", s => Execute(s, new RetrieveRequest { Target = new EntityReference(Plain, missing), ColumnSet = Columns() })),
                ("Retrieve with UnMaskedData", s => Execute(s, new RetrieveRequest { Target = new EntityReference(Plain, stored), ColumnSet = Columns(), [UnmaskedData.Parameter] = true })),
                ("Retrieve with partitionId on a standard table", s => Execute(s, new RetrieveRequest { Target = new EntityReference(Plain, stored), ColumnSet = Columns(), ["partitionId"] = "p" })),
                ("Retrieve of an unknown table", s => Execute(s, new RetrieveRequest { Target = new EntityReference("new_f6bnosuch", missing), ColumnSet = Columns() })),
                ("Update of a missing row", s => Execute(s, new UpdateRequest { Target = new Entity(Plain, missing) { ["new_name"] = "f6b svc" } })),
                ("Update with an invalid value", s => Execute(s, new UpdateRequest { Target = new Entity(Plain, stored) { ["new_count"] = "x" } })),
                ("Update of a stored row", s => Execute(s, new UpdateRequest { Target = new Entity(Plain, stored) { ["new_count"] = 5 } })),
                ("create-only Upsert on the elastic table", async s => await s.UpsertAsync(new Entity(Cosmos, Fixed(393)) { ["pb_name"] = "f6b svc", [Pid] = "f6b-p" }, true, null)),
                ("create-only Upsert of a stored row", async s => await s.UpsertAsync(new Entity(Plain, stored) { ["new_name"] = "f6b svc" }, true, null)),
                ("Upsert creating", async s => await s.UpsertAsync(new Entity(Plain, Fixed(394)) { ["new_name"] = "f6b svc upserted" }, false, null)),
                ("Delete of a missing row", s => Execute(s, new DeleteRequest { Target = new EntityReference(Plain, missing) })),
                ("Delete of a stored row", s => Execute(s, new DeleteRequest { Target = new EntityReference(Plain, Fixed(396)) })),
                ("Delete of an unknown table", s => Execute(s, new DeleteRequest { Target = new EntityReference("new_f6bnosuch", missing) })),
                ("Delete of a missing elastic row by key", s => Execute(s, new DeleteRequest
                {
                    Target = new EntityReference(Cosmos, new KeyAttributeCollection { { CosmosId, Fixed(395) }, { Pid, "f6b-p" } }),
                })),
                ("query of an unknown table", async s => await s.RetrieveMultipleAsync(new QueryModel { Root = new EntityNode { EntityName = "new_f6bnosuch", AllColumns = true } })),
                ("query", async s =>
                {
                    var root = new EntityNode { EntityName = Plain };
                    root.Columns.Add(new ColumnNode("new_name"));
                    root.Filter.Conditions.Add(new Xrmd.Query.Model.ConditionNode(null, PlainId, Xrmd.Model.Query.FilterOperator.Equal, [stored]));
                    return await s.RetrieveMultipleAsync(new QueryModel { Root = root });
                }),
            };
            foreach (var (who, objectId) in new[] { ("member", fx.AdminObjectId), ("non-member", NonMember) })
            {
                dump.Text.Append("=== ").Append(who).Append(" ===\n");
                await kit.Admin.CreateAsync(new Entity(Plain, Fixed(396)) { ["new_name"] = "f6b svc to delete" });
                foreach (var (name, call) in cases)
                {
                    string outcome;
                    try
                    {
                        outcome = "OK " + Short(await call(TestServices.NewOrganizationService(kit.Services, objectId)));
                    }
                    catch (Exception ex)
                    {
                        outcome = FaultText(Unwrap(ex));
                    }
                    dump.Text.Append(name).Append(": ").Append(outcome).Append('\n');
                }
                dump.Text.Append("stored new_f6bplain rows of the service cases: ")
                    .Append(I(await TestSql.CountAsync(kit.ConnectionString, $"SELECT COUNT(*) FROM data.{Plain} WHERE {PlainId} IN ({InList([Fixed(389), Fixed(391), Fixed(392), Fixed(394), Fixed(397)])})")))
                    .Append('\n');
                dump.Text.Append(await StoredAsync(kit, Plain, Fixed(396), null, "new_name"));
                dump.Text.Append(await StoredAsync(kit, Plain, stored, null, "new_count"));
                await ForgetRowsAsync(kit, [.. Enumerable.Range(389, 9).Select(Fixed)]);
            }
        }
        finally
        {
            await ForgetRowsAsync(kit, all);
        }
        CoreDump.AssertGolden("faults.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Faults_are_todays));
    }

    private static async Task<object?> Execute(OrganizationService service, OrganizationRequest request) => await service.ExecuteAsync(request);

    /// <summary>The answer of a call in one line: the response's name and results by name (records by table and id, collections by count).</summary>
    private static string Short(object? value) => value switch
    {
        null => "null",
        OrganizationResponse r => r.GetType().Name + "|" + r.ResponseName + string.Concat(r.Results.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => " " + p.Key + "=" + Short(p.Value))),
        Entity e => "Entity(" + e.LogicalName + " " + e.Id.ToString("D") + ": " + string.Join(",", e.Attributes.Keys.Order(StringComparer.Ordinal)) + ")",
        EntityCollection c => "EntityCollection(" + I(c.Entities.Count) + " " + string.Join(" ", c.Entities.Select(Short)) + ")",
        Guid g => g.ToString("D"),
        bool b => b ? "true" : "false",
        string s => CoreDump.Quote(s),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.GetType().Name,
    };

    // ==== Values_are_todays ========================================================================================================

    private static readonly MethodInfo ToRecordJsonMethod = typeof(ODataJson).GetMethod("ToRecordJson", BindingFlags.NonPublic | BindingFlags.Static, null,
        [typeof(Xrmd.Model.Records.Record), typeof(TableDefinition), typeof(bool), typeof(IReadOnlyDictionary<string, ODataExpand>), typeof(IReadOnlyList<OneToManyRelationship>),
            typeof(IReadOnlyDictionary<string, IReadOnlySet<string>>)], null)!;

    /// <summary>
    /// The SDK value writer <c>ODataJson.ToJsonValue</c> as it was when it went with its last caller (S.2f6c4b, Decision 7), written out
    /// so section <c>ToJsonValue</c> of <c>values.txt</c> keeps its text.
    /// </summary>
    private static JsonNode? ToJsonValue(object? value) => value switch
    {
        null => null,
        Money money => JsonValue.Create(money.Value / 1.0000000000000000000000000000m),
        decimal d => JsonValue.Create(d / 1.0000000000000000000000000000m),
        OptionSetValueCollection options => string.Join(",", options.Select(o => o.Value.ToString(CultureInfo.InvariantCulture))),
        OptionSetValue option => option.Value,
        DateTime dt => (dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : dt).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        Guid g => g.ToString(),
        byte[] bytes => Convert.ToBase64String(bytes),
        string s => s,
        bool b => b,
        int i => i,
        long l => l,
        double f => f,
        _ => value.ToString(),
    };

    /// <summary>
    /// Review Focus 4 (<c>values.txt</c>), on today's public and internal members of the record JSON, no row read or written: section
    /// <c>ToJsonValue</c>, every arm of the writer's value switch (the last one with values no other arm takes); section <c>ToJson</c>,
    /// records of <c>new_f6akinds</c> and <c>new_f6bplain</c> with those values, aliased values (a lookup, a plain value, a null secured
    /// value, with and without the unreadable columns), an <c>EntityCollection</c> attribute, references with key attributes; section
    /// <c>ToRecordJson</c> and <c>EntityCollectionJson</c>; section <c>FromJson</c>, a body of each kind and an elastic bind, as the
    /// returned <c>Entity</c>. Each JSON as <c>ToJsonString()</c>.
    /// </summary>
    [Fact]
    public async Task Values_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var store = kit.Store;
        var kinds = store.GetTable(Kinds)!;
        var plain = store.GetTable(Plain)!;
        var cosmos = store.GetTable(Cosmos)!;
        var relationships = store.GetOneToManyDefinitions();
        const string Base = "https://f6b.example/org/";
        var (row, account, sensor) = (Fixed(401), Fixed(402), Fixed(403));
        kit.Name(row, "row");
        kit.Name(account, "account");
        kit.Name(sensor, "sensor");
        var text = new StringBuilder();
        static string Json(JsonNode? node) => node is null ? "null" : node.ToJsonString();

        text.Append("==== ToJsonValue ====\n");
        var values = new (string Label, object? Value)[]
        {
            ("null", null),
            ("Money 12.5000", new Money(12.5000m)),
            ("Money 0.0100", new Money(0.0100m)),
            ("decimal 12.3400", 12.3400m),
            ("decimal -0.000", -0.000m),
            ("OptionSetValueCollection 1,2", new OptionSetValueCollection([new OptionSetValue(1), new OptionSetValue(2)])),
            ("OptionSetValueCollection empty", new OptionSetValueCollection()),
            ("OptionSetValue 2", new OptionSetValue(2)),
            ("DateTime Utc", new DateTime(2001, 2, 3, 4, 5, 6, 789, DateTimeKind.Utc)),
            ("DateTime Unspecified", new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Unspecified)),
            ("DateTime Local (the UTC instant 2001-02-03T04:05:06Z)", new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc).ToLocalTime()),
            ("Guid", row),
            ("byte[]", new byte[] { 0, 1, 2, 250 }),
            ("string", "f6b \"text\""),
            ("bool", true),
            ("int", 42),
            ("long", 9007199254740993L),
            ("double 1.25", 1.25),
            ("double 1E+300", 1e300),
            ("float 1.5 (the last arm)", 1.5f),
            ("short 7 (the last arm)", (short)7),
            ("DateTimeOffset (the last arm)", new DateTimeOffset(2001, 2, 3, 4, 5, 6, TimeSpan.FromHours(2))),
            ("EntityReference (the last arm)", new EntityReference("account", account)),
            ("AliasedValue (the last arm)", new AliasedValue("account", "name", "f6b")),
            ("BooleanManagedProperty (the last arm)", new BooleanManagedProperty(true)),
            ("EntityCollection (the last arm)", new EntityCollection()),
        };
        // The last arm writes value.ToString() in the current culture: the probe pins it in the invariant culture, whatever the
        // machine's culture is.
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            foreach (var (label, value) in values)
                text.Append(label).Append(": ").Append(Json(ToJsonValue(value))).Append('\n');
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }

        text.Append("==== ToJson ====\n");
        var full = new Entity(Kinds, row)
        {
            ["new_name"] = "f6b values", ["new_memo"] = "f6b memo", ["new_int"] = 42, ["new_bigint"] = 9007199254740993L, ["new_decimal"] = 12.3400m,
            ["new_double"] = 1.25, ["new_money"] = new Money(12.5000m), ["new_bool"] = true,
            ["new_date"] = new DateTime(2001, 2, 3, 0, 0, 0, DateTimeKind.Utc), ["new_when"] = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Unspecified),
            ["new_choice"] = new OptionSetValue(2), ["new_choices"] = new OptionSetValueCollection([new OptionSetValue(1), new OptionSetValue(2)]),
            ["new_image"] = new byte[] { 137, 80, 78, 71 }, ["new_accountid"] = new EntityReference("account", account),
            ["new_customerid"] = new EntityReference("contact", account), ["new_parentid"] = new EntityReference(Kinds, row),
            ["versionnumber"] = 1234L, [KindsId] = row,
        };
        full.FormattedValues["new_choice"] = "Two";
        full.FormattedValues["new_money"] = "$12.50";
        text.Append("every kind of new_f6akinds: ").Append(Json(ODataJson.ToJson(full.ToModel(), kinds, Base))).Append('\n');
        text.Append("every kind of new_f6akinds, $select and formatted values: ")
            .Append(Json(ODataJson.ToJson(full.ToModel(), kinds, Base, ["new_name", "new_choice"], includeFormattedValues: true, relationships: relationships))).Append('\n');
        var row2 = new Entity(Kinds, row) { ["new_name"] = "f6b", ["new_when"] = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc).ToLocalTime() };
        row2.RowVersion = "77";
        text.Append("a local DateTime and a RowVersion: ").Append(Json(ODataJson.ToJson(row2.ToModel(), kinds, Base))).Append('\n');
        var unlisted = new Entity(Plain, row) { ["new_name"] = "f6b", ["new_count"] = 1.5f, ["new_text"] = new BooleanManagedProperty(false), ["new_nosuch"] = (short)3 };
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            text.Append("values no other arm takes, in new_f6bplain columns and an unknown column: ").Append(Json(ODataJson.ToJson(unlisted.ToModel(), plain, Base))).Append('\n');
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
        var aliased = new Entity(Plain, row)
        {
            ["new_name"] = "f6b",
            ["acc.accountid"] = new AliasedValue("account", "accountid", account),
            ["acc.primarycontactid"] = new AliasedValue("account", "primarycontactid", new EntityReference("contact", account)),
            ["acc.name"] = new AliasedValue("account", "name", "f6b account"),
            ["acc.telephone1"] = new AliasedValue("account", "telephone1", null),
            ["acc.revenue"] = new AliasedValue("account", "revenue", new Money(1.5000m)),
            ["total"] = new AliasedValue(Plain, "new_count", 3),
            ["new_text"] = null,
        };
        aliased.FormattedValues["acc.name"] = "f6b account";
        aliased.FormattedValues["acc.revenue"] = "$1.50";
        var unreadable = new Dictionary<string, IReadOnlySet<string>>
        {
            ["account"] = new HashSet<string>(["telephone1"]), [Plain] = new HashSet<string>(["new_text"]),
        };
        text.Append("aliased values, no unreadable columns: ").Append(Json(ODataJson.ToJson(aliased.ToModel(), plain, Base, includeFormattedValues: true))).Append('\n');
        text.Append("aliased values, telephone1 and new_text unreadable: ")
            .Append(Json(ODataJson.ToJson(aliased.ToModel(), plain, Base, includeFormattedValues: true, unreadable: unreadable))).Append('\n');
        var collectionAttribute = new Entity(Plain, row)
        {
            ["new_name"] = "f6b", ["new_parties"] = new EntityCollection([new Entity("activityparty") { ["addressused"] = "f6b@example.com" }]),
        };
        text.Append("an EntityCollection attribute: ").Append(Json(ODataJson.ToJson(collectionAttribute.ToModel(), plain, Base))).Append('\n');
        var keyed = new Entity(Cosmos, row)
        {
            ["pb_name"] = "f6b",
            ["new_sensorid"] = new EntityReference("new_ed1sensor", new KeyAttributeCollection { { "new_ed1sensorid", sensor }, { Pid, "f6b-p" } }) { Id = sensor },
            ["new_accountid"] = new EntityReference("account", new KeyAttributeCollection { { "accountnumber", "f6b-1" } }),
        };
        text.Append("references with key attributes: ").Append(Json(ODataJson.ToJson(keyed.ToModel(), cosmos, Base, relationships: relationships))).Append('\n');

        text.Append("==== ToRecordJson ====\n");
        text.Append("every kind of new_f6akinds, formatted values: ")
            .Append(Json((JsonNode?)ToRecordJsonMethod.Invoke(null, [full.ToModel(), kinds, true, null, relationships, null]))).Append('\n');
        text.Append("aliased values, unreadable columns: ")
            .Append(Json((JsonNode?)ToRecordJsonMethod.Invoke(null, [aliased.ToModel(), plain, false, null, null, unreadable]))).Append('\n');

        text.Append("==== EntityCollectionJson ====\n");
        var collection = new EntityCollection([full, row2]) { EntityName = Kinds, TotalRecordCount = 2, TotalRecordCountLimitExceeded = false };
        text.Append("two records, count and annotations: ")
            .Append(Json(EntityCollectionJson.ToJson(collection.ToModel(), kinds, Base, ["new_name"], true, Base + "api/data/v9.2/new_f6akindss?$skiptoken=x", relationships: relationships,
                totalCountAnnotations: true))).Append('\n');
        var uncounted = new EntityCollection([aliased]) { EntityName = Plain, TotalRecordCount = -1 };
        text.Append("no count, unreadable columns: ")
            .Append(Json(EntityCollectionJson.ToJson(uncounted.ToModel(), plain, Base, [], false, null, unreadable: unreadable))).Append('\n');
        text.Append("empty: ").Append(Json(EntityCollectionJson.ToJson(new EntityCollection().ToModel(), plain, Base, [], false, null))).Append('\n');

        text.Append("==== FromJson ====\n");
        var sensorSet = store.GetTable("new_ed1sensor")!.EntitySetName!;
        var bodies = new (string Label, TableDefinition Table, string Body, bool Replace)[]
        {
            ("new_f6akinds, every kind", kinds, $$"""
                {"{{KindsId}}":"{{row}}","new_name":"f6b","new_memo":"m","new_int":42,"new_bigint":9007199254740993,"new_decimal":12.3400,"new_double":1.25,"new_money":12.5000,"new_bool":true,"new_date":"2001-02-03","new_when":"2001-02-03T04:05:06+02:00","new_choice":2,"new_choices":"1, 2","new_image":"iVBORw==","new_accountid@odata.bind":"/accounts({{account}})","new_customerid_contact@odata.bind":"contacts({{account}})","new_ParentId@odata.bind":"{{Base}}api/data/v9.2/new_f6akindss({{row}})","@odata.type":"#Microsoft.Dynamics.CRM.new_f6akinds","new_name@OData.Community.Display.V1.FormattedValue":"x"}
                """.Trim(), false),
            ("new_f6akinds, nulls", kinds, """{"new_name":null,"new_money":null,"new_choices":null,"new_accountid@odata.bind":null}""", false),
            ("new_f6akinds, dates without a zone and with fractions", kinds, """{"new_when":"2001-02-03T04:05","new_date":"2001-02-03T04:05:06.1234567Z"}""", false),
            ("new_f6bplain", plain, $$"""{"{{PlainId}}":"{{row}}","new_name":"f6b","new_text":"t","new_count":-1,"new_accountid@odata.bind":"/accounts({{account}})"}""", false),
            ("new_f6bplain, as a PATCH", plain, """{"new_count":0}""", true),
            ("new_ed2cosmos, an elastic bind by key and partition", cosmos,
                $$"""{"{{CosmosId}}":"{{row}}","pb_name":"f6b","{{Pid}}":"f6b-p","new_sensorid@odata.bind":"/{{sensorSet}}(new_ed1sensorid={{sensor}},partitionid='f6b-p')"}""", false),
            ("new_ed2cosmos, an elastic bind by key alone", cosmos, $$"""{"new_sensorid@odata.bind":"/{{sensorSet}}(new_ed1sensorid={{sensor}})"}""", false),
            ("new_ed2cosmos, an elastic bind by id", cosmos, $$"""{"new_sensorid@odata.bind":"/{{sensorSet}}({{sensor}})"}""", false),
            ("new_f6bplain, a wrong type", plain, """{"new_count":"1"}""", false),
            ("new_f6akinds, a money of the wrong type", kinds, """{"new_money":"1"}""", false),
        };
        foreach (var (label, table, body, replace) in bodies)
        {
            text.Append("--- ").Append(label).Append('\n').Append("> ").Append(body).Append('\n');
            try
            {
                var entity = ODataJson.ReadRecord(JsonNode.Parse(body)!.AsObject(), table, store, replace).ToSdk();
                text.Append(CoreDump.ValueText("Entity", entity, fixedDates: true));
            }
            catch (Exception ex)
            {
                text.Append("< ").Append(FaultText(Unwrap(ex))).Append('\n');
            }
        }
        CoreDump.AssertGolden("values.txt", Normalize(kit, text.ToString()), Golden);
        Timed(clock, nameof(Values_are_todays));
    }

    // ==== Queries_are_todays =======================================================================================================

    /// <summary>
    /// Review Focus 4 (<c>queries.txt</c>): FetchXML with a link-entity column and formatted values, a FetchXML aggregate, <c>$apply</c>
    /// groupby with a sum, <c>$expand</c> of <c>new_accountid</c> with the secured column <c>telephone1</c> of <c>account</c> (secured
    /// in memory for the case) as the administrator and as a caller without a field permission on it, <c>Prefer: odata.maxpagesize=1</c>
    /// with the next page, and <c>$count=true</c> with and without the count annotations.
    /// </summary>
    [Fact]
    public async Task Queries_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var (account1, account2) = (Fixed(701), Fixed(702));
        var rows = new[] { Fixed(710), Fixed(711), Fixed(712), Fixed(713) };
        var all = new List<Guid> { account1, account2 };
        all.AddRange(rows);
        var users = new List<Guid>();
        await ForgetRowsAsync(kit, all);
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        try
        {
            kit.Name(account1, "account 1");
            kit.Name(account2, "account 2");
            for (var i = 0; i < rows.Length; i++) kit.Name(rows[i], "row q" + I(i + 1));
            await kit.Admin.CreateAsync(new Entity("account", account1) { ["name"] = "f6b query account 1", ["telephone1"] = "555-0701" });
            await kit.Admin.CreateAsync(new Entity("account", account2) { ["name"] = "f6b query account 2", ["telephone1"] = "555-0702" });
            for (var i = 0; i < rows.Length; i++)
                await kit.Admin.CreateAsync(new Entity(Plain, rows[i])
                {
                    ["new_name"] = "f6b q" + I(i + 1), ["new_count"] = (i + 1) * 10, ["new_text"] = i % 2 == 0 ? "even" : "odd",
                    ["new_accountid"] = new EntityReference("account", i < 3 ? account1 : account2),
                });
            const string Mine = "$filter=startswith(new_name,'f6b q')&$orderby=new_name";

            dump.Section("fetchXml");
            var link = $"<fetch><entity name='{Plain}'><attribute name='new_name'/><attribute name='new_count'/><attribute name='new_accountid'/>"
                       + "<filter><condition attribute='new_name' operator='like' value='f6b q%'/></filter><order attribute='new_name'/>"
                       + "<link-entity name='account' from='accountid' to='new_accountid' alias='acc' link-type='outer'><attribute name='name'/><attribute name='telephone1'/></link-entity></entity></fetch>";
            await dump.CaseAsync("a link-entity column, formatted values", HttpMethod.Get, $"{PlainSet}?fetchXml={Uri.EscapeDataString(link)}", headers: [("Prefer", Annotations)]);
            var aggregate = $"<fetch aggregate='true'><entity name='{Plain}'><attribute name='new_accountid' alias='account' groupby='true'/>"
                            + "<attribute name='new_count' alias='total' aggregate='sum'/><attribute name='new_count' alias='average' aggregate='avg'/>"
                            + "<attribute name='new_name' alias='rows' aggregate='count'/><attribute name='new_count' alias='highest' aggregate='max'/>"
                            + "<filter><condition attribute='new_name' operator='like' value='f6b q%'/></filter><order alias='account'/></entity></fetch>";
            await dump.CaseAsync("an aggregate, formatted values", HttpMethod.Get, $"{PlainSet}?fetchXml={Uri.EscapeDataString(aggregate)}", headers: [("Prefer", Annotations)]);

            dump.Section("$apply");
            await dump.CaseAsync("groupby new_text, sum of new_count, ordered by new_text", HttpMethod.Get,
                $"{PlainSet}?$apply=filter(startswith(new_name,'f6b q'))/groupby((new_text),aggregate(new_count with sum as total))&$orderby=new_text");

            dump.Section("$expand with a secured column");
            var reader = await kit.UserAsync(("prvRead" + Plain, Xrmd.Security.DepthMask.Global), ("prvReadAccount", Xrmd.Security.DepthMask.Global));
            users.Add(reader);
            kit.Name(reader, "reader");
            var readerObjectId = (Guid)(await kit.ScalarAsync($"SELECT azureactivedirectoryobjectid FROM data.systemuser WHERE systemuserid = '{reader}'"))!;
            kit.Name(readerObjectId, "reader object id");
            var telephoneSecured = SecuredOf(kit, "account", "telephone1");
            InMemoryMetadata.ChangeColumn(kit.Store, "account", "telephone1", c => c.IsSecured = true);
            kit.Cache.Invalidate();
            try
            {
                var expand = $"{PlainSet}?$select=new_name&{Mine}&$expand=new_accountid($select=name,telephone1)";
                var byId = $"{PlainSet}({rows[0]})?$select=new_name&$expand=new_accountid($select=name,telephone1)";
                await dump.CaseAsync("the collection", HttpMethod.Get, expand, caller: "the administrator");
                await dump.CaseAsync("the collection", HttpMethod.Get, expand, objectId: readerObjectId, caller: "a caller without a field permission on telephone1");
                await dump.CaseAsync("by id", HttpMethod.Get, byId, caller: "the administrator");
                await dump.CaseAsync("by id", HttpMethod.Get, byId, objectId: readerObjectId, caller: "a caller without a field permission on telephone1");
            }
            finally
            {
                InMemoryMetadata.ChangeColumn(kit.Store, "account", "telephone1", c => c.IsSecured = telephoneSecured);
                kit.Cache.Invalidate();
            }

            dump.Section("paging");
            var (_, page) = await dump.CaseAsync("odata.maxpagesize=1", HttpMethod.Get, $"{PlainSet}?$select=new_name&{Mine}", headers: [("Prefer", "odata.maxpagesize=1")]);
            if (JsonNode.Parse(page)?["@odata.nextLink"]?.GetValue<string>() is { } next)
                await dump.CaseAsync("the next link", HttpMethod.Get, next[(next.IndexOf(Api, StringComparison.Ordinal) + Api.Length)..], headers: [("Prefer", "odata.maxpagesize=1")]);
            else dump.Text.Append("(no next link)\n");

            dump.Section("count");
            await dump.CaseAsync("$count=true with the count annotations", HttpMethod.Get, $"{PlainSet}?$select=new_name&{Mine}&$count=true",
                headers: [("Prefer", "odata.include-annotations=\"Microsoft.Dynamics.CRM.totalrecordcount,Microsoft.Dynamics.CRM.totalrecordcountlimitexceeded\"")]);
            await dump.CaseAsync("$count=true without annotations", HttpMethod.Get, $"{PlainSet}?$select=new_name&{Mine}&$count=true");
            await dump.CaseAsync("the count annotations without $count", HttpMethod.Get, $"{PlainSet}?$select=new_name&{Mine}",
                headers: [("Prefer", "odata.include-annotations=\"Microsoft.Dynamics.CRM.*\"")]);
        }
        finally
        {
            await StepsAsync(() => ForgetUsersAsync(kit, users), () => ForgetRowsAsync(kit, all));
        }
        CoreDump.AssertGolden("queries.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Queries_are_todays));
    }

    /// <summary>The <c>IsSecured</c> value of a column as the store holds it now, to restore after an in-memory change.</summary>
    private static bool? SecuredOf(CoreScenarioKit kit, string table, string column) =>
        kit.Store.GetTable(table)!.Attributes!.Single(a => a.LogicalName == column).IsSecured;

    /// <summary>Removes, by id, the users <paramref name="users"/> made with <see cref="CoreScenarioKit.UserAsync"/>, their role assignments and their roles.</summary>
    internal static async Task ForgetUsersAsync(CoreScenarioKit kit, IReadOnlyCollection<Guid> users)
    {
        if (users.Count == 0) return;
        var roles = (await TestSql.RowsAsync(kit.ConnectionString, $"SELECT roleid FROM data.systemuserroles WHERE systemuserid IN ({InList(users)})"))
            .Select(r => (Guid)r[0]!).Distinct().ToList();
        await StepsAsync(
            () => kit.ExecAsync($"DELETE FROM data.systemuserroles WHERE systemuserid IN ({InList(users)})"),
            () => roles.Count > 0 ? kit.ExecAsync($"DELETE FROM data.roleprivileges WHERE roleid IN ({InList(roles)})") : Task.CompletedTask,
            () => roles.Count > 0 ? kit.ExecAsync($"DELETE FROM data.role WHERE roleid IN ({InList(roles)})") : Task.CompletedTask,
            () => kit.ExecAsync($"DELETE FROM data.systemuser WHERE systemuserid IN ({InList(users)})"),
            () =>
            {
                kit.Cache.Invalidate();
                return Task.CompletedTask;
            });
    }

    // ==== Internal_rows_are_todays =================================================================================================

    private static readonly MethodInfo SnapshotMethod = typeof(EntitySetController).GetMethod("SnapshotAsync", BindingFlags.NonPublic | BindingFlags.Static, null,
        [typeof(IServiceProvider), typeof(Caller), typeof(string), typeof(Guid), typeof(DataSession), typeof(CancellationToken)], null)!;

    /// <summary>
    /// Review Focus 5 (<c>internal.txt</c>). Section <c>subscription</c>: a flow subscription on <c>new_f6akinds</c> created and ended
    /// through <see cref="FlowSubscriptions"/>, with <c>ContextDumpPlugin</c> at 10, 20 and 40 on Create and Delete of
    /// <c>xrmverse_flowsubscription</c>: the dumps of each, the row after the create and after the end. Section <c>notification</c>: the
    /// queued notification of a create and an update of a <c>new_f6akinds</c> row with every column kind, of a row whose <c>new_memo</c>
    /// is secured (in memory) for an owner without a field permission on it, and of a row an owner with user-level read did not create
    /// (none queued). Section <c>snapshot</c>: <c>EntitySetController.SnapshotAsync</c> called directly, of a stored row, of a missing
    /// row and of a row the owner cannot read. Section <c>solution</c>: the DELETE of an unmanaged <c>solution</c> row through the Web API.
    /// </summary>
    [Fact]
    public async Task Internal_rows_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var (account, full, secret, other, missing, publisher, solution) = (Fixed(601), Fixed(610), Fixed(611), Fixed(612), Fixed(698), Fixed(620), Fixed(621));
        var all = new List<Guid> { account, full, secret, other };
        var users = new List<Guid>();
        var subscriptions = new List<Guid>();
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var connector = kit.Services.GetRequiredService<IOptions<ConnectorOptions>>().Value;
        var (hosts, privateCallbacks) = (connector.CallbackHosts, connector.AllowPrivateCallbacks);
        using var receiver = new WebhookDeliveryTests.Receiver();
        var jobsBefore = await JobIdsAsync(kit);
        var dumpsBefore = await DumpIdsAsync(kit);
        async Task EndAsync()
        {
            using var scope = kit.Services.CreateScope();
            foreach (var id in subscriptions) await scope.ServiceProvider.GetRequiredService<FlowSubscriptions>().EndAsync(id, default);
        }
        Task CleanAsync() => StepsAsync(EndAsync, () => ForgetRegistrationsAsync(kit, steps, types), () => ForgetUsersAsync(kit, users),
            () => ForgetRowsAsync(kit, all), () => ForgetJobsAsync(kit, jobsBefore), () => ForgetDumpsAsync(kit, dumpsBefore),
            () => kit.ExecAsync($"DELETE FROM data.solution WHERE solutionid = '{solution}'"),
            () => kit.ExecAsync($"DELETE FROM data.publisher WHERE publisherid = '{publisher}'"));
        await CleanAsync();
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        try
        {
            kit.Name(account, "account");
            kit.Name(full, "row of every kind");
            kit.Name(secret, "row with a secured value");
            kit.Name(other, "row of another owner");
            kit.Name(missing, "missing row");
            kit.Name(publisher, "publisher");
            kit.Name(solution, "solution");
            connector.CallbackHosts = ["127.0.0.1"];
            connector.AllowPrivateCallbacks = true;
            var root = (Guid)(await kit.ScalarAsync("SELECT businessunitid FROM data.businessunit WHERE parentbusinessunitid IS NULL"))!;
            (string, Xrmd.Security.DepthMask) Privilege(string name, Xrmd.Security.DepthMask depth) => (name, depth);
            var subscriber = await kit.UserAsync(Privilege("prvCreatexrmverse_FlowSubscription", Xrmd.Security.DepthMask.Basic),
                Privilege("prvReadxrmverse_FlowSubscription", Xrmd.Security.DepthMask.Basic), Privilege("prvRead" + Kinds, Xrmd.Security.DepthMask.Global));
            users.Add(subscriber);
            kit.Name(subscriber, "subscriber");
            var basic = await kit.UserAsync(Privilege("prvCreatexrmverse_FlowSubscription", Xrmd.Security.DepthMask.Basic),
                Privilege("prvReadxrmverse_FlowSubscription", Xrmd.Security.DepthMask.Basic), Privilege("prvRead" + Kinds, Xrmd.Security.DepthMask.Basic));
            users.Add(basic);
            kit.Name(basic, "user-level reader");
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, DumpType);
            types.Add(dumpType);

            dump.Section("subscription");
            foreach (var message in new[] { "Create", "Delete" })
                foreach (var stage in new[] { 10, 20, 40 })
                {
                    try
                    {
                        steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, FlowSubscriptionSchema.Table, stage, config: TestEntities.PipeLog2));
                    }
                    catch (Exception ex)
                    {
                        dump.Text.Append("registration at ").Append(I(stage)).Append(" on ").Append(message).Append(": ").Append(FaultText(Unwrap(ex))).Append('\n');
                    }
                }
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            async Task<Guid> SubscribeAsync(Guid user, string label)
            {
                var before = await DumpIdsAsync(kit);
                try
                {
                    using var scope = kit.Services.CreateScope();
                    var id = await scope.ServiceProvider.GetRequiredService<FlowSubscriptions>().SubscribeAsync(new Caller(user, root),
                        new SubscribeBody(Kinds, "create,update", null, receiver.Url), default);
                    subscriptions.Add(id);
                    kit.Name(id, label);
                    dump.Text.Append("--- subscribe (").Append(label).Append(")\n").Append(await DumpsAsync(kit, before)).Append(await SubscriptionRowAsync(kit, id));
                    return id;
                }
                finally
                {
                    await ForgetDumpsAsync(kit, before);
                }
            }
            var subscription = await SubscribeAsync(subscriber, "subscription");
            var basicSubscription = await SubscribeAsync(basic, "user-level reader's subscription");
            await ForgetRegistrationsAsync(kit, steps, []);
            steps.Clear();

            dump.Section("notification");
            async Task NotifiedAsync(string label, Func<Task> write)
            {
                var before = await JobIdsAsync(kit);
                await write();
                foreach (var (who, id) in new[] { ("subscription", subscription), ("user-level reader's subscription", basicSubscription) })
                {
                    var jobs = await TestSql.RowsAsync(kit.ConnectionString,
                        $"SELECT asyncoperationid, ownerid, name, regardingobjectid, primaryentitytype, statecode, data FROM data.asyncoperation WHERE operationtype = {AsyncOperationQueue.FlowNotification} AND data LIKE @sub",
                        ("@sub", $"%{id}%"));
                    var mine = jobs.Where(j => !before.Contains((Guid)j[0]!)).ToList();
                    dump.Text.Append("--- ").Append(label).Append(": ").Append(who).Append(", ").Append(I(mine.Count)).Append(" job(s)\n");
                    foreach (var job in mine)
                    {
                        dump.Text.Append("  ownerid=").Append(job[1]?.ToString()).Append(", name=").Append(CoreDump.Quote((string)job[2]!))
                            .Append(", regardingobjectid=").Append(job[3]?.ToString() ?? "null").Append(", primaryentitytype=")
                            .Append(job[4] is string t ? CoreDump.Quote(t) : "null").Append(", statecode=").Append(Convert.ToString(job[5], CultureInfo.InvariantCulture)).Append('\n');
                        var data = JsonNode.Parse((string)job[6]!)!.AsObject();
                        if (data["body"]?["row"] is JsonObject row) data["body"]!["row"] = JsonNode.Parse(SortMembers(row.ToJsonString()));
                        dump.Text.Append("  data (the row's members by name): ").Append(data.ToJsonString()).Append('\n');
                    }
                }
            }
            await kit.Admin.CreateAsync(new Entity("account", account) { ["name"] = "f6b internal account" });
            await NotifiedAsync("create of a row of every kind", () => kit.Admin.CreateAsync(new Entity(Kinds, full)
            {
                ["new_name"] = "f6b internal", ["new_memo"] = "f6b memo", ["new_int"] = 42, ["new_bigint"] = 9007199254740993L, ["new_decimal"] = 12.34m,
                ["new_double"] = 1.25, ["new_money"] = new Money(12.5m), ["new_bool"] = true,
                ["new_date"] = new DateTime(2001, 2, 3, 0, 0, 0, DateTimeKind.Utc), ["new_when"] = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc),
                ["new_choice"] = new OptionSetValue(2), ["new_choices"] = new OptionSetValueCollection([new OptionSetValue(1), new OptionSetValue(2)]),
                ["new_accountid"] = new EntityReference("account", account), ["new_customerid"] = new EntityReference("account", account),
            }));
            await NotifiedAsync("update of that row", () => kit.Admin.UpdateAsync(new Entity(Kinds, full) { ["new_int"] = 43, ["new_choices"] = null }));
            var memoSecured = SecuredOf(kit, Kinds, "new_memo");
            InMemoryMetadata.ChangeColumn(kit.Store, Kinds, "new_memo", c => c.IsSecured = true);
            kit.Cache.Invalidate();
            try
            {
                await NotifiedAsync("create of a row whose new_memo is secured", () => kit.Admin.CreateAsync(new Entity(Kinds, secret)
                {
                    ["new_name"] = "f6b internal secret", ["new_memo"] = "f6b secret memo", ["new_int"] = 1,
                }));
            }
            finally
            {
                InMemoryMetadata.ChangeColumn(kit.Store, Kinds, "new_memo", c => c.IsSecured = memoSecured);
                kit.Cache.Invalidate();
            }

            dump.Section("snapshot");
            await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
            {
                var session = new DataSession(conn, null);
                foreach (var (label, user, id) in new[]
                         {
                             ("the subscriber, a stored row (members by name)", subscriber, full), ("the subscriber, a missing row", subscriber, missing),
                             ("the user-level reader, a row of another owner", basic, full), ("the administrator, a stored row (members by name)", kit.Caller.UserId, full),
                         })
                {
                    using var scope = kit.Services.CreateScope();
                    var task = (Task<JsonObject?>)SnapshotMethod.Invoke(null, [scope.ServiceProvider, new Caller(user, root), Kinds, id, session, CancellationToken.None])!;
                    var json = await task;
                    dump.Text.Append(label).Append(": ").Append(json is null ? "null" : SortMembers(json.ToJsonString())).Append('\n');
                }
            }

            dump.Section("end of the subscriptions");
            steps.Clear();
            foreach (var message in new[] { "Create", "Delete" })
                foreach (var stage in new[] { 10, 20, 40 })
                {
                    try
                    {
                        steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, FlowSubscriptionSchema.Table, stage, config: TestEntities.PipeLog2));
                    }
                    catch (Exception ex)
                    {
                        dump.Text.Append("registration at ").Append(I(stage)).Append(" on ").Append(message).Append(": ").Append(FaultText(Unwrap(ex))).Append('\n');
                    }
                }
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            foreach (var (label, id) in new[] { ("subscription", subscription), ("user-level reader's subscription", basicSubscription) })
            {
                var before = await DumpIdsAsync(kit);
                try
                {
                    using var scope = kit.Services.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<FlowSubscriptions>().EndAsync(id, default);
                    dump.Text.Append("--- end (").Append(label).Append(")\n").Append(await DumpsAsync(kit, before)).Append(await SubscriptionRowAsync(kit, id));
                }
                finally
                {
                    await ForgetDumpsAsync(kit, before);
                }
            }
            await ForgetRegistrationsAsync(kit, steps, []);

            dump.Section("solution");
            await kit.Admin.CreateAsync(new Entity("publisher", publisher)
            {
                ["uniquename"] = "f6bpublisher", ["friendlyname"] = "f6b publisher", ["customizationprefix"] = "fsb", ["customizationoptionvalueprefix"] = 61611,
            });
            await kit.Admin.CreateAsync(new Entity("solution", solution)
            {
                ["uniquename"] = "f6binternal", ["friendlyname"] = "f6b internal", ["version"] = "1.0.0.0", ["publisherid"] = new EntityReference("publisher", publisher),
            });
            await dump.CaseAsync("DELETE of an unmanaged solution", HttpMethod.Delete, $"solutions({solution})");
            dump.Text.Append("stored solution rows: ")
                .Append(I(await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.solution WHERE solutionid = @id", ("@id", solution)))).Append('\n');
        }
        finally
        {
            connector.CallbackHosts = hosts;
            connector.AllowPrivateCallbacks = privateCallbacks;
            await CleanAsync();
        }
        CoreDump.AssertGolden("internal.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Internal_rows_are_todays));
    }

    /// <summary>
    /// Task 4: no member of <see cref="EntitySetController"/>, public or not, nor of its nested types (compiler-made ones included: the
    /// closures and the state machines of its async members, whose fields hold their locals), names a type of an SDK namespace
    /// (<c>Microsoft.Xrm.Sdk*</c>, <c>Microsoft.Crm.Sdk*</c>) as a parameter, return, field, property or local variable type, tuple
    /// and generic arguments, arrays and by-ref types included.
    /// </summary>
    [Fact]
    public void Entity_set_routes_name_no_sdk_type()
    {
        const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        static IEnumerable<Type> Nested(Type type) =>
            new[] { type }.Concat(type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).SelectMany(Nested));
        static IEnumerable<Type> Named(Type type) =>
            new[] { type }.Concat(type.IsGenericType ? type.GetGenericArguments().SelectMany(Named) : [])
                .Concat(type.HasElementType ? Named(type.GetElementType()!) : []);
        static bool IsSdk(Type type) => type.Namespace is { } ns
            && (ns == "Microsoft.Xrm.Sdk" || ns.StartsWith("Microsoft.Xrm.Sdk.", StringComparison.Ordinal)
                || ns == "Microsoft.Crm.Sdk" || ns.StartsWith("Microsoft.Crm.Sdk.", StringComparison.Ordinal));

        var types = Nested(typeof(EntitySetController)).ToList();
        types.Should().Contain(t => t.Name.Contains("d__", StringComparison.Ordinal), "the async members' state machines are walked too");
        var found = new List<string>();
        var members = 0;
        foreach (var type in types)
            foreach (var member in type.GetMembers(Declared))
            {
                members++;
                IEnumerable<Type> named = member switch
                {
                    MethodBase method => method.GetParameters().Select(p => p.ParameterType)
                        .Concat(method is MethodInfo info ? [info.ReturnType] : [])
                        .Concat(method.GetMethodBody()?.LocalVariables.Select(l => l.LocalType) ?? []),
                    FieldInfo field => [field.FieldType],
                    PropertyInfo property => [property.PropertyType],
                    EventInfo e => [e.EventHandlerType!],
                    _ => [],
                };
                found.AddRange(named.SelectMany(Named).Where(IsSdk).Select(t => $"{type.FullName}.{member.Name}: {t.FullName}"));
            }
        members.Should().BeGreaterThan(50, "every member of the routes is walked");
        found.Distinct().Should().BeEmpty("the entity-set routes run on the model door and the model records");
    }

    /// <summary>
    /// Task 4: the names of <c>EntitySetController.DoorMessage</c>, the only names its <c>DoorRequest</c> gives a model request (see
    /// <c>WebApiRecordModelTests.Entity_set_routes_build_only_door_requests</c>), are names the organization service's model door
    /// takes: each request is taken past the door's name filter and stops at its first parameter check (the missing <c>Target</c>,
    /// a 400), so no entity-set route can be answered with the door's <see cref="NotSupportedException"/>.
    /// </summary>
    [Fact]
    public async Task Entity_set_routes_send_only_door_messages()
    {
        var enumType = typeof(EntitySetController).GetNestedType("DoorMessage", BindingFlags.NonPublic);
        enumType.Should().NotBeNull("the routes name their door messages in one enum");
        enumType!.IsEnum.Should().BeTrue();
        var names = Enum.GetNames(enumType);
        names.Should().BeEquivalentTo(["Create", "Retrieve", "Update", "Delete"], "the routes send these through ExecuteAsync(Request)");

        var service = TestServices.NewOrganizationService(fx.App.Services, fx.AdminObjectId);
        foreach (var name in names)
        {
            var call = () => service.ExecuteAsync(new ModelRequest { Name = name });
            (await call.Should().ThrowExactlyAsync<XrmdFaultException>(name)).Which.Message.Should()
                .StartWith($"Required parameter 'Target' of request '{name}' is missing", "the door took '{0}'", name);
        }
    }

    /// <summary>The <c>xrmverse_flowsubscription</c> row <paramref name="id"/> as stored, read in SQL; <c>no row</c> when there is none.</summary>
    private static async Task<string> SubscriptionRowAsync(CoreScenarioKit kit, Guid id)
    {
        const string Columns = "xrmverse_name, xrmverse_table, xrmverse_changes, xrmverse_filteringcolumns, xrmverse_callbackhost, ownerid, owninguser, "
                               + "owningbusinessunit, createdby, modifiedby, statecode, statuscode";
        var rows = await TestSql.RowsAsync(kit.ConnectionString,
            $"SELECT {Columns} FROM data.{FlowSubscriptionSchema.Table} WHERE {FlowSubscriptionSchema.Id} = @id", ("@id", id));
        if (rows.Count == 0) return "  row: no row\n";
        var names = Columns.Split(',', StringSplitOptions.TrimEntries);
        return "  row: " + string.Join(", ", rows[0].Select((v, i) => names[i] + "=" + v switch
        {
            null => "null",
            string s => CoreDump.Quote(s),
            Guid g => g.ToString("D"),
            bool b => b ? "1" : "0",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => v.ToString(),
        })) + "\n";
    }
}
