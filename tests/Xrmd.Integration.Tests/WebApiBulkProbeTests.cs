using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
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
using Xrmd.Abstractions;
using Xrmd.Admin.Migration;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6b2b, Task 1: the probes of the Web API's bulk actions bound to an entity set (<see cref="Xrmd.WebApi.ElasticEndpoints"/>:
/// CreateMultiple, UpdateMultiple, UpsertMultiple and DeleteMultiple, on a standard and on an elastic table), written on the code
/// before those actions move onto the organization service's model door; the later tasks keep them green with the goldens unchanged.
/// Each probe writes, per case, the request and the answer as received (status, <c>OData-Version</c>, <c>Preference-Applied</c>,
/// <c>x-ms-session-token</c> by role, the content type, the body), then what the case reads behind it (the context dumps of a step,
/// the webhook bodies, the queued contexts, the stored rows read back in SQL), to its own file under
/// <c>tests/fixtures/webapi-bulk-golden/</c> (<see cref="CoreDump.AssertGolden"/>: written once, never rewritten). Every test runs on
/// the shared organization with the probe tables <c>new_f6bplain</c>, <c>new_ed1sensor</c> and <c>new_ed2cosmos</c> (made once and
/// kept); every row a probe makes has a fixed id, or an id read from the answer, and is removed by its id, and every step, plug-in
/// type, service endpoint, user and role by its id.
/// </summary>
[Collection("xrmd")]
public sealed class WebApiBulkProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "webapi-bulk-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Ns = "Microsoft.Dynamics.CRM";
    private const string Plain = "new_f6bplain", PlainId = "new_f6bplainid";
    private const string Sensor = "new_ed1sensor", SensorId = "new_ed1sensorid";
    private const string Cosmos = "new_ed2cosmos", CosmosId = "new_ed2cosmosid";
    private const string Pid = "partitionid", P = "f6b2b-p", TokenHeader = "x-ms-session-token";
    private const string DumpType = "Xrmd.TestPlugins.ContextDumpPlugin", TargetsEditType = "Xrmd.TestPlugins.TargetsEditPlugin";
    private const string InPlaceType = "Xrmd.TestPlugins.InPlaceOptionPlugin", SetAttributeType = "Xrmd.TestPlugins.SetAttributePlugin";
    private const string Annotations = "odata.include-annotations=\"*\"";
    private const int ChoiceA = 100000000, ChoiceB = 100000001;

    /// <summary>A name <c>new_name</c> (100 characters) refuses: 101 characters.</summary>
    private static readonly string TooLong = "f6b2b-" + new string('x', 95);

    /// <summary>
    /// A fixed id: <c>d0d0d0d0-0000-4000-8000-0000f6b2b{n:D3}</c> (contexts 1xx, steps 2xx, faults 3xx, answers 4xx, Tasks 3 and 4
    /// 5xx).
    /// </summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-0000f6b2b{n:D3}"));

    private static string InList(IEnumerable<Guid> ids) => string.Join(", ", ids.Select(i => "'" + i.ToString("D") + "'"));

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    // ==== the arrangement ==========================================================================================================

    /// <summary>The kit on the shared organization with the probe tables and <c>pb_pipe2log</c> made.</summary>
    private static async Task<CoreScenarioKit> StartAsync(XrmdFixture fx)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsurePlainTableAsync(kit);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await ElasticMessageProbeTests.EnsureCosmosTableAsync(kit);
        await kit.EnsurePipeAsync();
        return kit;
    }

    private static string SetOf(CoreScenarioKit kit, string table) => kit.Store.GetTable(table)!.EntitySetName!;

    private static string PkOf(string table) => table + "id";

    /// <summary>
    /// Removes the rows of <paramref name="ids"/>, by id, each table in a step of its own: <c>new_f6bplain</c>, <c>new_ed1sensor</c>
    /// and <c>new_ed2cosmos</c> (an elastic row in every partition), then <c>account</c>.
    /// </summary>
    internal static Task ForgetRowsAsync(CoreScenarioKit kit, IEnumerable<Guid> ids)
    {
        var list = ids.Distinct().ToList();
        if (list.Count == 0) return Task.CompletedTask;
        return StepsAsync(
            () => kit.ExecAsync($"DELETE FROM data.{Plain} WHERE {PlainId} IN ({InList(list)})"),
            () => kit.ExecAsync($"DELETE FROM data.{Sensor} WHERE {SensorId} IN ({InList(list)})"),
            () => kit.ExecAsync($"DELETE FROM data.{Cosmos} WHERE {CosmosId} IN ({InList(list)})"),
            () => kit.ExecAsync($"DELETE FROM data.account WHERE accountid IN ({InList(list)})"));
    }

    /// <summary>The ids of an answer's <c>Ids</c> (a CreateMultiple answer), none for any other text.</summary>
    private static IEnumerable<Guid> IdsOf(string answer)
    {
        try
        {
            return JsonNode.Parse(answer) is JsonObject { } json && json["Ids"] is JsonArray ids
                ? [.. ids.Select(i => Guid.Parse(i!.GetValue<string>()))]
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string Value(object? value) => value switch
    {
        null => "null",
        string s => CoreDump.Quote(s),
        Guid g => g.ToString("D"),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    /// <summary>
    /// The stored rows of <paramref name="ids"/> in <paramref name="table"/>, read back in SQL, by <c>new_name</c> (<c>pb_name</c>)
    /// then partition: <c>new_f6bplain</c> with <c>new_name</c>, <c>new_text</c>, <c>new_count</c>; <c>new_ed1sensor</c> with
    /// <c>partitionid</c>, <c>new_name</c>, <c>new_value</c>; <c>new_ed2cosmos</c> with <c>partitionid</c>, <c>pb_name</c>,
    /// <c>new_text</c>, <c>new_choice</c>, <c>new_accountid</c>.
    /// </summary>
    internal static async Task<string> StoredAsync(CoreScenarioKit kit, string table, IEnumerable<Guid> ids)
    {
        var list = ids.Distinct().ToList();
        string[] columns = table switch
        {
            Plain => ["new_name", "new_text", "new_count"],
            Sensor => [Pid, "new_name", "new_value"],
            _ => [Pid, "pb_name", "new_text", "new_choice", "new_accountid"],
        };
        List<object?[]> rows = list.Count == 0 ? [] : await TestSql.RowsAsync(kit.ConnectionString,
            $"SELECT {PkOf(table)}, {string.Join(", ", columns)} FROM data.{table} WHERE {PkOf(table)} IN ({InList(list)})");
        var nameAt = table == Plain ? 1 : 2;
        var text = new StringBuilder("  stored ").Append(table).Append(" rows: ").Append(I(rows.Count)).Append('\n');
        foreach (var row in rows.OrderBy(r => r[nameAt] as string ?? "", StringComparer.Ordinal)
                     .ThenBy(r => table == Plain ? "" : r[1] as string ?? "", StringComparer.Ordinal))
        {
            text.Append("    ").Append(((Guid)row[0]!).ToString("D"));
            for (var c = 0; c < columns.Length; c++) text.Append(' ').Append(columns[c]).Append('=').Append(Value(row[c + 1]));
            text.Append('\n');
        }
        return text.ToString();
    }

    /// <summary>The <c>versionnumber</c> of the elastic rows of <paramref name="ids"/> (both elastic probe tables), by version.</summary>
    internal static async Task<IReadOnlyDictionary<long, Guid>> VersionsAsync(CoreScenarioKit kit, IEnumerable<Guid> ids)
    {
        var list = ids.Distinct().ToList();
        var versions = new Dictionary<long, Guid>();
        if (list.Count == 0) return versions;
        foreach (var table in new[] { Sensor, Cosmos })
            foreach (var row in await TestSql.RowsAsync(kit.ConnectionString,
                         $"SELECT {PkOf(table)}, CAST(versionnumber AS bigint) FROM data.{table} WHERE {PkOf(table)} IN ({InList(list)})"))
                versions[Convert.ToInt64(row[1], CultureInfo.InvariantCulture)] = (Guid)row[0]!;
        return versions;
    }

    private static readonly Regex SessionTokenPattern = new("^0:[0-9]+$");
    /// <summary>A session token as a value: between quotes or as the text of an XML element.</summary>
    private static readonly Regex QuotedToken = new(@"(?<=[""'>])0:(\d+)(?=[""'<])");
    private static readonly Regex InnerToken = new(@"(?im)^(x-ms-session-token:\s*)(\S+?)\r?$");
    private static readonly Regex PayloadDate =
        new(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?|\\?/Date\(-?\d+([+-]\d{4})?\)\\?/");
    private static readonly Regex XmlRowVersion = new(@"(<(\w+:)?RowVersion>)[^<]+");

    /// <summary>The <c>PrimaryEntityId</c> of a stored context (a child of its root, not of its parent context), or empty.</summary>
    private static string PrimaryEntityIdOf(string? data)
    {
        try
        {
            return System.Xml.Linq.XDocument.Parse(data ?? "").Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "PrimaryEntityId")?.Value ?? "";
        }
        catch (System.Xml.XmlException)
        {
            return "";
        }
    }

    /// <summary>
    /// The jobs the case queued (the <c>asyncoperation</c> rows not in <paramref name="before"/>), as <see cref="JobsAsync"/> writes
    /// them, ordered by message name, then by the primary entity id of the stored context (the rows' own order is not fixed).
    /// </summary>
    internal static async Task<string> OrderedJobsAsync(CoreScenarioKit kit, HashSet<Guid> before)
    {
        var jobs = (await TestSql.RowsAsync(kit.ConnectionString, "SELECT asyncoperationid, messagename, operationtype, statecode, data FROM data.asyncoperation"))
            .Where(r => !before.Contains((Guid)r[0]!))
            .OrderBy(r => r[1] as string ?? "", StringComparer.Ordinal)
            .ThenBy(r => PrimaryEntityIdOf(r[4] as string), StringComparer.Ordinal)
            .ToList();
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

    /// <summary>A session token by role: <c>0:{version} = version of row {id}</c> (or <c>= no stored row's version</c>).</summary>
    private static string TokenRole(string? token, IReadOnlyDictionary<long, Guid> versions) => token switch
    {
        null => "none",
        _ when SessionTokenPattern.IsMatch(token) => versions.TryGetValue(long.Parse(token[2..], CultureInfo.InvariantCulture), out var row)
            ? "0:{version} = version of row " + row.ToString("D")
            : "0:{version} = no stored row's version",
        _ => "UNEXPECTED " + token,
    };

    /// <summary>A target of the body: <c>@odata.type</c> naming <paramref name="table"/>, then the members in order.</summary>
    private static JsonObject Target(string table, params (string Name, object? Value)[] members)
    {
        var target = new JsonObject { ["@odata.type"] = $"{Ns}.{table}" };
        foreach (var (name, value) in members)
            target[name] = value switch
            {
                null => null,
                Guid g => g.ToString("D"),
                JsonNode node => node,
                string s => s,
                int n => n,
                _ => throw new ArgumentException("Not a body value: " + value),
            };
        return target;
    }

    /// <summary>The body <c>{"Targets": [...]}</c>.</summary>
    private static string Targets(params JsonObject[] targets) => new JsonObject { ["Targets"] = new JsonArray([.. targets]) }.ToJsonString();

    private static string Bound(string set, string action) => $"{set}/{Ns}.{action}";

    /// <summary>A synchronous webhook step of <paramref name="endpoint"/> at stage 40 on <paramref name="message"/> of <paramref name="table"/>, rank <paramref name="rank"/>.</summary>
    internal static Task<Guid> WebhookStepAsync(CoreScenarioKit kit, Guid endpoint, string message, string table, int rank) =>
        kit.Admin.CreateAsync(new Entity("sdkmessageprocessingstep")
        {
            ["name"] = $"f6b2b hook {message} {table}",
            ["sdkmessageid"] = new EntityReference("sdkmessage", SdkMessageCatalog.MessageId(message)),
            ["sdkmessagefilterid"] = new EntityReference("sdkmessagefilter", SdkMessageCatalog.FilterId(message, table)),
            ["eventhandler"] = new EntityReference(ServiceEndpointSchema.Table, endpoint),
            ["stage"] = new OptionSetValue(40),
            ["mode"] = new OptionSetValue(0),
            ["rank"] = rank,
        });

    // ==== the Web API dump ===========================================================================================================

    /// <summary>
    /// The Web API cases of one golden file: each request as sent (method, path, the headers that matter, body) and the answer as
    /// received (status, <c>OData-Version</c>, <c>Preference-Applied</c>, <c>x-ms-session-token</c> by role and the content type when
    /// set, the body). A line break of a multipart body (<c>\r\n</c>) is written <c>\n</c>.
    /// </summary>
    private sealed class Dump(XrmdFixture fx, HttpClient client, CoreScenarioKit kit)
    {
        public StringBuilder Text { get; } = new();

        public void Section(string name) => Text.Append("==== ").Append(name).Append(" ====\n");

        /// <summary>
        /// Writes each session token in the text from <paramref name="from"/> on (a value of a dump, a webhook body or a queued context)
        /// by role: <c>0:{version of row {id}}</c> for the version an elastic row of <paramref name="rows"/> holds now, else
        /// <c>0:{version}</c>.
        /// </summary>
        public async Task TokensByRoleAsync(int from, IEnumerable<Guid> rows)
        {
            var versions = await VersionsAsync(kit, rows);
            var segment = Text.ToString(from, Text.Length - from);
            Text.Length = from;
            Text.Append(QuotedToken.Replace(segment, m => versions.TryGetValue(long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), out var row)
                ? "0:{version of row " + row.ToString("D") + "}"
                : "0:{version}"));
        }

        /// <summary>
        /// One case; returns the status and the body text. A session token is written by role against the elastic rows of
        /// <paramref name="tokenRows"/> and of the answer's <c>Ids</c>, read right after the answer.
        /// </summary>
        public async Task<(HttpStatusCode Status, string Body)> CaseAsync(string label, HttpMethod method, string path, string? body = null,
            (string Name, string Value)[]? headers = null, string? contentType = null, Guid? objectId = null, string? caller = null,
            IEnumerable<Guid>? tokenRows = null)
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
            foreach (var name in new[] { "OData-Version", "Preference-Applied" })
                if (response.Headers.TryGetValues(name, out var values))
                    Text.Append("< ").Append(name).Append(": ").Append(string.Join(", ", values)).Append('\n');
            var versions = await VersionsAsync(kit, (tokenRows ?? []).Concat(IdsOf(text)));
            if (response.Headers.TryGetValues(TokenHeader, out var tokens))
                Text.Append("< ").Append(TokenHeader).Append(": ").Append(TokenRole(string.Join(", ", tokens), versions)).Append('\n');
            if (response.Content.Headers.ContentType is { } type) Text.Append("< Content-Type: ").Append(type).Append('\n');
            // The session token of a response inside a $batch answer, by role as well.
            var written = InnerToken.Replace(text, m => m.Groups[1].Value + TokenRole(m.Groups[2].Value, versions));
            if (written.Length > 0) Text.Append("< ").Append(written.Replace("\r\n", "\n", StringComparison.Ordinal)).Append('\n');
            return (response.StatusCode, text);
        }
    }

    private static readonly Regex IsoDate = new(@"\b(\d{4})-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?Z");
    private static readonly Regex ETag = new(@"W/(\\u0022|\\""|"")\d+(\\u0022|\\""|"")");
    private static readonly Regex VersionNumber = new(@"""versionnumber"":\d+");
    private static readonly Regex DumpVersion = new(@"(versionnumber: Int64:)\d+");
    private static readonly Regex DumpRowVersion = new(@"(RowVersion: String:"")\d+");
    private static readonly Regex PayloadVersion = new(@"(""key"": ""versionnumber"",\s*""value"": )\d+");
    private static readonly Regex XmlVersion = new(@"(<(\w+:)?key>versionnumber</(\w+:)?key>\s*<(\w+:)?value[^>]*>)\d+");

    /// <summary>A custom table's object type code in a fault text (five digits or more).</summary>
    private static readonly Regex CustomObjectTypeCode = new(@"OTC=\d{5,}");

    /// <summary>
    /// The golden text: a custom table's object type code in a fault text <c>OTC={otc}</c> (it depends on the order the shared
    /// organization's tables were created in, <see cref="GuardKit.Normalize"/>), the base URL as <c>{base}</c>, a later ISO
    /// date <c>{date}</c>, an etag <c>W/"{etag}"</c>, a <c>versionnumber</c> <c>{version}</c> (in JSON, a dump, a webhook body and a
    /// queued context), a row version <c>{rowversion}</c>, ids by role (<see cref="CoreScenarioKit.Normalize"/>, dates before
    /// <see cref="CoreDump.FixedDateYear"/> kept).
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
        text = XmlVersion.Replace(text, "$1{version}");
        text = CustomObjectTypeCode.Replace(text, "OTC={otc}");
        return GuardKit.Normalize(kit, text);
    }

    private void Timed(Stopwatch clock, string test) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{test}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// The outcome of a call through the organization service's SDK member in one line: <c>OK</c> and the response's type, name and
    /// results by name (a session token by role), or the fault (<see cref="FaultText"/>) and its error details as JSON.
    /// </summary>
    private static string OutcomeText(OrganizationResponse? response, Exception? fault, IReadOnlyDictionary<long, Guid> versions)
    {
        if (fault is not null)
        {
            var unwrapped = Unwrap(fault);
            var text = FaultText(unwrapped);
            if (unwrapped is XrmdFaultException { ErrorDetails.Count: > 0 } x)
                text += " details=" + string.Join(" ", x.ErrorDetails.OrderBy(d => d.Key, StringComparer.Ordinal)
                    .Select(d => d.Key + ":" + JsonSerializer.Serialize(d.Value, Relaxed)));
            return text;
        }
        return "OK " + Short(response, versions);
    }

    private static string Short(object? value, IReadOnlyDictionary<long, Guid> versions) => value switch
    {
        null => "null",
        OrganizationResponse r => r.GetType().Name + "|" + r.ResponseName + string.Concat(r.Results.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => " " + p.Key + "=" + (p.Key == TokenHeader ? TokenRole(p.Value as string, versions) : Short(p.Value, versions)))),
        Guid[] ids => "[" + string.Join(" ", ids.Select(i => i.ToString("D"))) + "]",
        System.Collections.IEnumerable list and not string => "[" + string.Join(" ", list.Cast<object?>().Select(i => Short(i, versions))) + "]",
        Entity e => "Entity(" + e.LogicalName + "," + e.Id.ToString("D") + ")",
        EntityReference r => "EntityReference(" + r.LogicalName + "," + r.Id.ToString("D") + ")",
        _ => Value(value),
    };

    /// <summary>
    /// The caller's <c>Targets</c> after a call through the SDK member: per target its table, <c>Id</c>, <c>KeyAttributes</c> and
    /// attributes in their own order, a value that is the instance target 0 holds for the same column marked so.
    /// </summary>
    private static string TargetsText(OrganizationRequest request)
    {
        static string Of(object? v) => v switch
        {
            OptionSetValue o => "OptionSetValue(" + I(o.Value) + ")",
            EntityReference r => "EntityReference(" + r.LogicalName + "," + r.Id.ToString("D") + ")",
            _ => Value(v),
        };
        var text = new StringBuilder();
        if (request.Parameters.TryGetValue("Targets", out var value) && value is EntityCollection targets)
        {
            text.Append("  caller's Targets after: ").Append(I(targets.Entities.Count)).Append(" EntityName=").Append(Value(targets.EntityName)).Append('\n');
            for (var i = 0; i < targets.Entities.Count; i++)
            {
                var e = targets.Entities[i];
                text.Append("    [").Append(I(i)).Append("] ").Append(e.LogicalName).Append(" Id=").Append(e.Id.ToString("D")).Append('\n');
                foreach (var key in e.KeyAttributes) text.Append("      key ").Append(key.Key).Append('=').Append(Of(key.Value)).Append('\n');
                foreach (var a in e.Attributes)
                {
                    text.Append("      ").Append(a.Key).Append('=').Append(Of(a.Value));
                    if (i > 0 && a.Value is not (null or string or ValueType) && targets.Entities[0].Attributes.TryGetValue(a.Key, out var first)
                        && ReferenceEquals(first, a.Value))
                        text.Append(" (the instance of target 0)");
                    text.Append('\n');
                }
            }
        }
        return text.ToString();
    }

    /// <summary>Runs <paramref name="request"/> through <paramref name="service"/>'s SDK member; the response or the fault.</summary>
    private static async Task<(OrganizationResponse? Response, Exception? Fault)> CallAsync(OrganizationService service, OrganizationRequest request)
    {
        try
        {
            return (await service.ExecuteAsync(request), null);
        }
        catch (Exception ex)
        {
            return (null, ex);
        }
    }

    /// <summary>
    /// An organization service of the administrator on the host's services, as <see cref="TestServices.NewOrganizationService"/> makes
    /// one, holding <paramref name="migrationLock"/> (the lock <c>MigrationLockTests</c> loads into a host, set here on an instance of
    /// its own, so the shared organization is never locked).
    /// </summary>
    private OrganizationService LockedService(CoreScenarioKit kit, MigrationLock migrationLock)
    {
        var sp = kit.Services;
        var (ops, executor) = TestServices.NewCore(sp);
        var factory = sp.GetRequiredService<IDbConnectionFactory>();
        var importer = TestServices.NewImporter(sp, ops, executor);
        return new OrganizationService(factory,
            new CallerResolver(factory, new TestServices.StubUser(fx.AdminObjectId), sp.GetRequiredService<SecurityCache>()), ops, executor,
            sp.GetRequiredService<MetadataOperations>(), importer, TestServices.NewExporter(sp),
            sp.GetRequiredService<AuditMessages>(), sp.GetRequiredService<FieldSecurity>(), sp.GetRequiredService<AutoNumberMessages>(),
            TestServices.NewUninstaller(sp, ops, importer), TestServices.NewPromoter(sp, ops, importer), sp.GetRequiredService<AccessMessages>(),
            migrationLock: migrationLock);
    }

    // ==== Contexts_are_todays ======================================================================================================

    /// <summary>
    /// Review Focus 2 (<c>contexts.txt</c>): <c>ContextDumpPlugin</c> at stages 10, 20 and 40 (rank 1), a webhook step at 40 (rank 3)
    /// and an asynchronous <c>ContextDumpPlugin</c> step at 40 (rank 5), each one rank later on a single-record message, on
    /// CreateMultiple, UpdateMultiple, Create and Update of
    /// <c>new_f6bplain</c> and on Create, Update, Upsert and Delete of <c>new_ed1sensor</c>. Section <c>registrations</c>: a
    /// <c>ContextDumpPlugin</c> step at 20 (rank 7) on UpsertMultiple and Upsert of <c>new_f6bplain</c> and on the four bulk messages of
    /// <c>new_ed1sensor</c>, each line "registered" or the registration's fault. Section <c>standard</c>: CreateMultiple,
    /// UpdateMultiple and UpsertMultiple (a new row, then a stored one) of <c>new_f6bplain</c>. Section <c>elastic</c>: the four
    /// actions on <c>new_ed1sensor</c>, a target with and one without <c>partitionid</c> each (an UpdateMultiple target with its
    /// <c>partitionid</c> names its row by key). Per case: the request and answer, the dumps in sequence order, each webhook body, the
    /// queued jobs, then the stored rows.
    /// </summary>
    [Fact]
    public async Task Contexts_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var endpoint = Fixed(190);
        var rows = Enumerable.Range(100, 40).Select(Fixed).ToList();
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        Task CleanAsync() => StepsAsync(
            () => ForgetRegistrationsAsync(kit, steps, types),
            () => ForgetEndpointAsync(kit, endpoint),
            () => ForgetRowsAsync(kit, rows));
        await CleanAsync();
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client, kit);
        try
        {
            kit.Name(endpoint, "endpoint");
            for (var n = 100; n < 140; n++) kit.Name(Fixed(n), "row " + I(n));
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, DumpType);
            types.Add(dumpType);
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, endpoint)
            {
                ["name"] = "f6b2b contexts hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6b2b-k3y",
            });
            foreach (var (table, messages) in new[]
                     {
                         (Plain, new[] { "CreateMultiple", "UpdateMultiple", "Create", "Update" }),
                         (Sensor, new[] { "Create", "Update", "Upsert", "Delete" }),
                     })
                foreach (var message in messages)
                {
                    // Steps of one stage run in rank order: a bulk message's step and a single message's step never share a rank.
                    var single = message.EndsWith("Multiple", StringComparison.Ordinal) ? 0 : 1;
                    foreach (var stage in new[] { 10, 20, 40 })
                        steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, table, stage, rank: 1 + single, config: TestEntities.PipeLog2));
                    steps.Add(await WebhookStepAsync(kit, endpoint, message, table, 3 + single));
                    steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, table, 40, mode: 1, rank: 5 + single, config: TestEntities.PipeLog2));
                }
            // A ContextDumpPlugin step at 20 (rank 7) on the other messages of each table: registered, or the registration's fault.
            dump.Section("registrations");
            foreach (var (table, message) in new[]
                     {
                         (Plain, "UpsertMultiple"), (Plain, "Upsert"), (Sensor, "CreateMultiple"), (Sensor, "UpdateMultiple"),
                         (Sensor, "UpsertMultiple"), (Sensor, "DeleteMultiple"),
                     })
            {
                dump.Text.Append("ContextDumpPlugin at 20 on ").Append(message).Append(" of ").Append(table).Append(": ");
                try
                {
                    steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, table, 20, rank: 7, config: TestEntities.PipeLog2));
                    dump.Text.Append("registered\n");
                }
                catch (Exception ex)
                {
                    dump.Text.Append(FaultText(Unwrap(ex))).Append('\n');
                }
            }
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();

            async Task CaseAsync(string label, string table, string action, Func<Task> arrange, string body, Guid[] ids)
            {
                var arranged = await DumpIdsAsync(kit);
                var jobsArranged = await JobIdsAsync(kit);
                var mark = dump.Text.Length;
                try
                {
                    await ForgetRowsAsync(kit, ids);
                    await arrange();
                    var dumpsBefore = await DumpIdsAsync(kit);
                    var jobsBefore = await JobIdsAsync(kit);
                    while (receiver.Requests.TryDequeue(out _)) { }
                    await dump.CaseAsync(label, HttpMethod.Post, Bound(SetOf(kit, table), action), body, tokenRows: ids);
                    dump.Text.Append(await DumpsAsync(kit, dumpsBefore));
                    var bodies = receiver.Requests.ToList();
                    dump.Text.Append("  webhook bodies: ").Append(I(bodies.Count)).Append('\n');
                    foreach (var received in bodies) dump.Text.Append(Indent(Payload(received.Text, sortKeyValues: false), 4));
                    receiver.Errors.Should().BeEmpty();
                    dump.Text.Append(await OrderedJobsAsync(kit, jobsBefore));
                    dump.Text.Append(await StoredAsync(kit, table, ids));
                    await dump.TokensByRoleAsync(mark, ids);
                }
                finally
                {
                    await StepsAsync(() => ForgetDumpsAsync(kit, arranged), () => ForgetJobsAsync(kit, jobsArranged), () => ForgetRowsAsync(kit, ids));
                }
            }
            static Task Nothing() => Task.CompletedTask;
            Task Create(string table, Guid id, string name, string? partition = null)
            {
                var row = new Entity(table, id) { [table == Cosmos ? "pb_name" : "new_name"] = name };
                if (partition is not null) row[Pid] = partition;
                return kit.Admin.CreateAsync(row);
            }

            dump.Section("standard");
            var (c1, c2) = (Fixed(100), Fixed(101));
            await CaseAsync("CreateMultiple", Plain, "CreateMultiple", Nothing,
                Targets(Target(Plain, (PlainId, c1), ("new_name", "f6b2b ctx 1"), ("new_count", 1)), Target(Plain, (PlainId, c2), ("new_name", "f6b2b ctx 2"), ("new_count", 2))),
                [c1, c2]);
            var (u1, u2) = (Fixed(102), Fixed(103));
            await CaseAsync("UpdateMultiple", Plain, "UpdateMultiple", async () =>
                {
                    await Create(Plain, u1, "f6b2b ctx 3");
                    await Create(Plain, u2, "f6b2b ctx 4");
                },
                Targets(Target(Plain, (PlainId, u1), ("new_text", "t1")), Target(Plain, (PlainId, u2), ("new_text", "t2"), ("new_count", 4))),
                [u1, u2]);
            var (s1, s2) = (Fixed(104), Fixed(105));
            await CaseAsync("UpsertMultiple: a new row, then a stored one", Plain, "UpsertMultiple", () => Create(Plain, s2, "f6b2b ctx 6"),
                Targets(Target(Plain, (PlainId, s1), ("new_name", "f6b2b ctx 5")), Target(Plain, (PlainId, s2), ("new_text", "t6"))),
                [s1, s2]);

            dump.Section("elastic");
            var (e1, e2) = (Fixed(110), Fixed(111));
            await CaseAsync("CreateMultiple: a target with partitionid, one without", Sensor, "CreateMultiple", Nothing,
                Targets(Target(Sensor, (SensorId, e1), ("new_name", "f6b2b ctx 11"), (Pid, P), ("new_value", 11)),
                    Target(Sensor, (SensorId, e2), ("new_name", "f6b2b ctx 12"), ("new_value", 12))),
                [e1, e2]);
            var (e3, e4) = (Fixed(112), Fixed(113));
            await CaseAsync("UpdateMultiple: a target by key (with partitionid), one without", Sensor, "UpdateMultiple", async () =>
                {
                    await Create(Sensor, e3, "f6b2b ctx 13", P);
                    await Create(Sensor, e4, "f6b2b ctx 14");
                },
                Targets(Target(Sensor, (SensorId, e3), (Pid, P), ("new_value", 13)), Target(Sensor, (SensorId, e4), ("new_value", 14))),
                [e3, e4]);
            var (e5, e6) = (Fixed(114), Fixed(115));
            await CaseAsync("UpsertMultiple: a new row, then a stored one, with partitionid", Sensor, "UpsertMultiple", () => Create(Sensor, e6, "f6b2b ctx 16", P),
                Targets(Target(Sensor, (SensorId, e5), ("new_name", "f6b2b ctx 15"), (Pid, P)), Target(Sensor, (SensorId, e6), ("new_name", "f6b2b ctx 16 upserted"), (Pid, P), ("new_value", 16))),
                [e5, e6]);
            var (e7, e8) = (Fixed(116), Fixed(117));
            await CaseAsync("UpsertMultiple: without partitionid", Sensor, "UpsertMultiple", () => Create(Sensor, e8, "f6b2b ctx 18"),
                Targets(Target(Sensor, (SensorId, e7), ("new_name", "f6b2b ctx 17")), Target(Sensor, (SensorId, e8), ("new_name", "f6b2b ctx 18 upserted"))),
                [e7, e8]);
            var (e9, e10) = (Fixed(118), Fixed(119));
            await CaseAsync("DeleteMultiple: a target with partitionid, one without", Sensor, "DeleteMultiple", async () =>
                {
                    await Create(Sensor, e9, "f6b2b ctx 19", P);
                    await Create(Sensor, e10, "f6b2b ctx 20");
                },
                Targets(Target(Sensor, (SensorId, e9), (Pid, P)), Target(Sensor, (SensorId, e10))),
                [e9, e10]);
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
    /// Review Focus 1 (<c>steps.txt</c>). Section <c>TargetsEditPlugin at 20</c>: each edit (<c>empty</c>, <c>add</c>, <c>repeat</c>,
    /// <c>removesecond</c>, <c>setid</c>) on CreateMultiple and on UpdateMultiple of <c>new_f6bplain</c>, with <c>ContextDumpPlugin</c>
    /// at 40 on Create and Update of the table; per case the request and answer, the dumps written during the case and the stored rows.
    /// Section <c>new_ed2cosmos</c>: <c>InPlaceOptionPlugin</c> at 40 and <c>SetAttributePlugin</c> at 20 registered on Create of
    /// <c>new_ed2cosmos</c>; the CreateMultiple answer and the stored rows. Section <c>organization service</c>: the same registrations,
    /// calls through the organization service's SDK member, two targets sharing one <c>OptionSetValue</c> and one <c>EntityReference</c>, then the caller's targets
    /// after the call; <c>SetAttributePlugin</c> at 20 on CreateMultiple of <c>new_f6bplain</c>; an UpdateMultiple of
    /// <c>new_ed2cosmos</c> whose second target fails.
    /// </summary>
    [Fact]
    public async Task Steps_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var rows = Enumerable.Range(200, 90).Select(Fixed).ToList();
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var made = new List<Guid>();
        Task CleanAsync() => StepsAsync(
            () => ForgetRegistrationsAsync(kit, steps, types),
            () => ForgetRowsAsync(kit, made),
            () => ForgetRowsAsync(kit, rows));
        await CleanAsync();
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client, kit);
        try
        {
            for (var n = 200; n < 290; n++) kit.Name(Fixed(n), "row " + I(n));
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, DumpType);
            var editType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, TargetsEditType);
            var inPlaceType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, InPlaceType);
            var setType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, SetAttributeType);
            types.AddRange([dumpType, editType, inPlaceType, setType]);

            async Task<Guid> StepAsync(Guid type, string message, string table, int stage, string config)
            {
                var step = await PluginTestHelper.RegisterStepAsync(kit.Admin, type, message, table, stage, config: config);
                steps.Add(step);
                kit.Services.GetRequiredService<StepRegistry>().Invalidate();
                return step;
            }

            dump.Section("TargetsEditPlugin at 20");
            var dumpSteps = new List<Guid>
            {
                await StepAsync(dumpType, "Create", Plain, 40, TestEntities.PipeLog2),
                await StepAsync(dumpType, "Update", Plain, 40, TestEntities.PipeLog2),
            };
            var modes = new[]
            {
                "empty", $"add:{Plain}:new_name=f6b2b step added", "repeat:new_name=f6b2b step repeated", "removesecond", "setid:1:{0}",
            };
            var index = 200;
            foreach (var action in new[] { "CreateMultiple", "UpdateMultiple" })
                foreach (var mode in modes)
                {
                    var (a, b, other) = (Fixed(index), Fixed(index + 1), Fixed(index + 2));
                    var n = I(index);
                    index += 3;
                    var config = string.Format(CultureInfo.InvariantCulture, mode, other);
                    var ids = new List<Guid> { a, b, other };
                    await ForgetRowsAsync(kit, ids);
                    var step = await StepAsync(editType, action, Plain, 20, config);
                    var arranged = await DumpIdsAsync(kit);
                    try
                    {
                        if (action == "UpdateMultiple")
                        {
                            await kit.Admin.CreateAsync(new Entity(Plain, a) { ["new_name"] = $"f6b2b step {n} a" });
                            await kit.Admin.CreateAsync(new Entity(Plain, b) { ["new_name"] = $"f6b2b step {n} b" });
                        }
                        var dumpsBefore = await DumpIdsAsync(kit);
                        dump.Text.Append("step at 20 on ").Append(action).Append(": ").Append(config).Append('\n');
                        var body = action == "CreateMultiple"
                            ? Targets(Target(Plain, (PlainId, a), ("new_name", $"f6b2b step {n} a")), Target(Plain, (PlainId, b), ("new_name", $"f6b2b step {n} b")))
                            : Targets(Target(Plain, (PlainId, a), ("new_text", "updated a")), Target(Plain, (PlainId, b), ("new_text", "updated b")));
                        var (_, answer) = await dump.CaseAsync($"{action}, {config}", HttpMethod.Post, Bound(SetOf(kit, Plain), action), body);
                        made.AddRange(IdsOf(answer));
                        ids.AddRange(IdsOf(answer));
                        dump.Text.Append(await DumpsAsync(kit, dumpsBefore));
                        dump.Text.Append(await StoredAsync(kit, Plain, ids));
                    }
                    finally
                    {
                        await StepsAsync(() => ForgetDumpsAsync(kit, arranged), () => ForgetRegistrationsAsync(kit, [step], []), () => ForgetRowsAsync(kit, ids));
                    }
                }
            await ForgetRegistrationsAsync(kit, dumpSteps, []);

            dump.Section("new_ed2cosmos");
            var account = Fixed(280);
            kit.Name(account, "account");
            await kit.Admin.CreateAsync(new Entity("account", account) { ["name"] = "f6b2b step account" });
            var cosmosSet = SetOf(kit, Cosmos);
            {
                var (r1, r2) = (Fixed(240), Fixed(241));
                var step = await StepAsync(inPlaceType, "Create", Cosmos, 40, $"new_choice={I(ChoiceB)}|pb_name=f6b2b step row1");
                try
                {
                    dump.Text.Append("step at 40 on Create: new_choice=").Append(I(ChoiceB)).Append("|pb_name=f6b2b step row1\n");
                    await dump.CaseAsync("CreateMultiple, both targets new_choice Alpha", HttpMethod.Post, Bound(cosmosSet, "CreateMultiple"),
                        Targets(Target(Cosmos, (CosmosId, r1), ("pb_name", "f6b2b step row1"), (Pid, P), ("new_choice", ChoiceA), ("new_accountid@odata.bind", $"/accounts({account})")),
                            Target(Cosmos, (CosmosId, r2), ("pb_name", "f6b2b step row2"), (Pid, P), ("new_choice", ChoiceA), ("new_accountid@odata.bind", $"/accounts({account})"))),
                        tokenRows: [r1, r2]);
                    dump.Text.Append(await StoredAsync(kit, Cosmos, [r1, r2]));
                }
                finally
                {
                    await StepsAsync(() => ForgetRegistrationsAsync(kit, [step], []), () => ForgetRowsAsync(kit, [r1, r2]));
                }
            }
            {
                var (r1, r2) = (Fixed(242), Fixed(243));
                var step = await StepAsync(setType, "Create", Cosmos, 20, "new_text=f6b2b set at 20");
                try
                {
                    dump.Text.Append("step at 20 on Create: new_text=f6b2b set at 20\n");
                    await dump.CaseAsync("CreateMultiple", HttpMethod.Post, Bound(cosmosSet, "CreateMultiple"),
                        Targets(Target(Cosmos, (CosmosId, r1), ("pb_name", "f6b2b step row3"), (Pid, P)), Target(Cosmos, (CosmosId, r2), ("pb_name", "f6b2b step row4"), (Pid, P), ("new_text", "given"))),
                        tokenRows: [r1, r2]);
                    dump.Text.Append(await StoredAsync(kit, Cosmos, [r1, r2]));
                }
                finally
                {
                    await StepsAsync(() => ForgetRegistrationsAsync(kit, [step], []), () => ForgetRowsAsync(kit, [r1, r2]));
                }
            }

            dump.Section("organization service");
            var service = TestServices.NewOrganizationService(kit.Services, fx.AdminObjectId);
            async Task SdkCaseAsync(string label, string table, OrganizationRequest request, Guid[] ids)
            {
                var (response, fault) = await CallAsync(service, request);
                dump.Text.Append("--- ").Append(label).Append('\n')
                    .Append("  ").Append(OutcomeText(response, fault, await VersionsAsync(kit, ids))).Append('\n')
                    .Append(TargetsText(request))
                    .Append(await StoredAsync(kit, table, ids));
            }
            {
                var (r1, r2) = (Fixed(250), Fixed(251));
                var step = await StepAsync(inPlaceType, "Create", Cosmos, 40, $"new_choice={I(ChoiceB)}|pb_name=f6b2b step row1");
                try
                {
                    dump.Text.Append("step at 40 on Create: new_choice=").Append(I(ChoiceB)).Append("|pb_name=f6b2b step row1\n");
                    var choice = new OptionSetValue(ChoiceA);
                    var reference = new EntityReference("account", account);
                    await SdkCaseAsync("CreateMultiple of new_ed2cosmos, two targets sharing one OptionSetValue and one EntityReference", Cosmos,
                        new CreateMultipleRequest
                        {
                            Targets = new EntityCollection(
                            [
                                new Entity(Cosmos, r1) { ["pb_name"] = "f6b2b step row1", [Pid] = P, ["new_choice"] = choice, ["new_accountid"] = reference },
                                new Entity(Cosmos, r2) { ["pb_name"] = "f6b2b step row2", [Pid] = P, ["new_choice"] = choice, ["new_accountid"] = reference },
                            ]) { EntityName = Cosmos },
                        }, [r1, r2]);
                }
                finally
                {
                    await StepsAsync(() => ForgetRegistrationsAsync(kit, [step], []), () => ForgetRowsAsync(kit, [r1, r2]));
                }
            }
            {
                var (r1, r2) = (Fixed(252), Fixed(253));
                var step = await StepAsync(setType, "Create", Cosmos, 20, "new_text=f6b2b set at 20");
                try
                {
                    dump.Text.Append("step at 20 on Create: new_text=f6b2b set at 20\n");
                    await SdkCaseAsync("CreateMultiple of new_ed2cosmos", Cosmos, new CreateMultipleRequest
                    {
                        Targets = new EntityCollection(
                        [
                            new Entity(Cosmos, r1) { ["pb_name"] = "f6b2b step row3", [Pid] = P },
                            new Entity(Cosmos, r2) { ["pb_name"] = "f6b2b step row4", [Pid] = P, ["new_text"] = "given" },
                        ]) { EntityName = Cosmos },
                    }, [r1, r2]);
                }
                finally
                {
                    await StepsAsync(() => ForgetRegistrationsAsync(kit, [step], []), () => ForgetRowsAsync(kit, [r1, r2]));
                }
            }
            {
                var (r1, r2) = (Fixed(254), Fixed(255));
                var step = await StepAsync(setType, "CreateMultiple", Plain, 20, "new_text=f6b2b set at 20");
                try
                {
                    dump.Text.Append("step at 20 on CreateMultiple: new_text=f6b2b set at 20\n");
                    await SdkCaseAsync("CreateMultiple of new_f6bplain", Plain, new CreateMultipleRequest
                    {
                        Targets = new EntityCollection(
                        [
                            new Entity(Plain, r1) { ["new_name"] = "f6b2b step plain 1" },
                            new Entity(Plain, r2) { ["new_name"] = "f6b2b step plain 2", ["new_text"] = "given" },
                        ]) { EntityName = Plain },
                    }, [r1, r2]);
                }
                finally
                {
                    await StepsAsync(() => ForgetRegistrationsAsync(kit, [step], []), () => ForgetRowsAsync(kit, [r1, r2]));
                }
            }
            {
                var (r1, r2, r3) = (Fixed(256), Fixed(257), Fixed(258));
                try
                {
                    foreach (var (id, name) in new[] { (r1, "f6b2b step row5"), (r2, "f6b2b step row6"), (r3, "f6b2b step row7") })
                        await kit.Admin.CreateAsync(new Entity(Cosmos, id) { ["pb_name"] = name, [Pid] = P, ["new_choice"] = new OptionSetValue(ChoiceA) });
                    var choice = new OptionSetValue(ChoiceB);
                    await SdkCaseAsync("UpdateMultiple of new_ed2cosmos, the second target refused, the targets sharing one OptionSetValue", Cosmos,
                        new UpdateMultipleRequest
                        {
                            Targets = new EntityCollection(
                            [
                                new Entity(Cosmos, r1) { [Pid] = P, ["new_text"] = "u5", ["new_choice"] = choice },
                                new Entity(Cosmos, r2) { [Pid] = P, ["pb_name"] = TooLong, ["new_choice"] = choice },
                                new Entity(Cosmos, r3) { [Pid] = P, ["new_text"] = "u7", ["new_choice"] = choice },
                            ]) { EntityName = Cosmos },
                        }, [r1, r2, r3]);
                }
                finally
                {
                    await ForgetRowsAsync(kit, [r1, r2, r3]);
                }
            }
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
    /// Review Focus 3 (<c>faults.txt</c>). Section <c>http</c>: pairs of inputs that differ by one (a key on the bound route with a
    /// malformed or a valid body, and no key with a malformed body; an unknown parameter with <c>Targets</c> missing, and <c>Targets</c>
    /// missing alone; <c>Targets</c> not an array; a target not an object, without <c>@odata.type</c>, of another table, with an
    /// unknown column; an unknown property holding an object or a value on an elastic table, and holding an object on a standard
    /// table; a DeleteMultiple target with an extra property, without its key, or both; an empty <c>Targets</c>; an UpsertMultiple
    /// repeating an id, with and without a value the validation refuses, and the refused value alone; an UpdateMultiple repeating an
    /// id; a target the validation refuses on each path, the elastic one with and without <c>Prefer: odata.include-annotations</c>;
    /// DeleteMultiple on a standard table), each as the administrator, a member with the privileges, a member without them and the
    /// non-member. Section <c>batch</c>: each action on each table in a change set followed by a POST that fails, and alone in a change
    /// set, then CreateMultiple on
    /// each table as a batch request outside a change set. Section <c>organization service</c>: each action on each table, two targets
    /// each, then an empty <c>Targets</c>, an UpsertMultiple repeating an id and targets of two tables, through the organization
    /// service's SDK member: the last three alone on an ordinary service, then all under the migration lock and in a change set (not
    /// committed).
    /// </summary>
    [Fact]
    public async Task Faults_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var (member, memberOid, memberRole, other, otherOid, otherRole, run) =
            (Fixed(380), Fixed(381), Fixed(382), Fixed(383), Fixed(384), Fixed(385), Fixed(390));
        var rows = Enumerable.Range(300, 60).Select(Fixed).ToList();
        Task CleanAsync() => StepsAsync(
            () => WebApiRelationProbeTests.ForgetPrincipalsAsync(kit, [member, other], [memberRole, otherRole], []),
            () => ForgetRowsAsync(kit, rows));
        await CleanAsync();
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client, kit);
        try
        {
            for (var n = 300; n < 360; n++) kit.Name(Fixed(n), "row " + I(n));
            kit.Name(member, "member");
            kit.Name(memberOid, "member object id");
            kit.Name(memberRole, "member role");
            kit.Name(other, "member without the privileges");
            kit.Name(otherOid, "member without the privileges object id");
            kit.Name(otherRole, "member without the privileges role");
            kit.Name(NonMember, "non-member object id");
            kit.Name(run, "migration run");
            await WebApiRelationProbeTests.UserAsync(kit, member, memberOid, "f6b2b fault member");
            var privileges = new[] { "Create", "Read", "Write", "Delete", "Append", "AppendTo" }
                .SelectMany(verb => new[] { ("prv" + verb + Plain, DepthMask.Global), ("prv" + verb + Sensor, DepthMask.Global) }).ToArray();
            await WebApiRelationProbeTests.RoleAsync(kit, memberRole, "f6b2b fault member role", privileges);
            await TestSql.ExecAsync(kit.ConnectionString,
                "INSERT INTO data.systemuserroles (systemuserrolesid, systemuserid, roleid, createdon, modifiedon, statecode, statuscode) VALUES (NEWID(), @u, @r, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)",
                ("@u", member), ("@r", memberRole));
            await WebApiRelationProbeTests.UserAsync(kit, other, otherOid, "f6b2b fault other member");
            await WebApiRelationProbeTests.RoleAsync(kit, otherRole, "f6b2b fault other member role", ("prvReadAccount", DepthMask.Basic));
            await TestSql.ExecAsync(kit.ConnectionString,
                "INSERT INTO data.systemuserroles (systemuserrolesid, systemuserid, roleid, createdon, modifiedon, statecode, statuscode) VALUES (NEWID(), @u, @r, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)",
                ("@u", other), ("@r", otherRole));
            kit.Cache.Invalidate();
            var (plainSet, sensorSet) = (SetOf(kit, Plain), SetOf(kit, Sensor));
            var (r1, s1, r2, s2) = (Fixed(300), Fixed(301), Fixed(302), Fixed(303));
            async Task ArrangeAsync()
            {
                await ForgetRowsAsync(kit, rows);
                await kit.Admin.CreateAsync(new Entity(Plain, r1) { ["new_name"] = "f6b2b fault plain" });
                await kit.Admin.CreateAsync(new Entity(Sensor, s1) { ["new_name"] = "f6b2b fault sensor", [Pid] = P });
                await kit.Admin.CreateAsync(new Entity(Plain, r2) { ["new_name"] = "f6b2b fault plain 2" });
                await kit.Admin.CreateAsync(new Entity(Sensor, s2) { ["new_name"] = "f6b2b fault sensor 2", [Pid] = P });
            }
            JsonObject PlainRow(Guid id, string name) => Target(Plain, (PlainId, id), ("new_name", name));
            JsonObject SensorRow(Guid id, string name) => Target(Sensor, (SensorId, id), ("new_name", name), (Pid, P));

            dump.Section("http");
            foreach (var (who, objectId) in new[]
                     {
                         ("the administrator", fx.AdminObjectId), ("a member with the privileges", memberOid),
                         ("a member without the privileges", otherOid), ("the non-member", NonMember),
                     })
            {
                await ArrangeAsync();
                dump.Text.Append("=== as ").Append(who).Append(" ===\n");
                Task Case(string label, string path, string body, (string, string)[]? headers = null, Guid[]? tokenRows = null) =>
                    dump.CaseAsync(label, HttpMethod.Post, path, body, headers, objectId: objectId, caller: who, tokenRows: tokenRows);
                async Task Stored(string table, params Guid[] ids) => dump.Text.Append(await StoredAsync(kit, table, ids));
                var plainCreate = Bound(plainSet, "CreateMultiple");
                const string Malformed = """{"Targets":""";

                await Case("a key on the bound route, a malformed body", $"{plainSet}({r1})/{Ns}.CreateMultiple", Malformed);
                await Case("no key, a malformed body", plainCreate, Malformed);
                await Case("a key on the bound route, a valid body", $"{plainSet}({r1})/{Ns}.CreateMultiple", Targets(PlainRow(Fixed(310), "f6b2b fault 310")));
                await Stored(Plain, Fixed(310));
                await Case("an unknown parameter, Targets missing", plainCreate, """{"Other":1}""");
                await Case("Targets missing", plainCreate, "{}");
                await Case("an unknown parameter with Targets", plainCreate, new JsonObject { ["Other"] = 1, ["Targets"] = new JsonArray(PlainRow(Fixed(311), "f6b2b fault 311")) }.ToJsonString());
                await Case("Targets not an array", plainCreate, """{"Targets":{}}""");
                await Case("a target not an object", plainCreate, """{"Targets":[1]}""");
                await Case("a target without @odata.type", plainCreate, new JsonObject { ["Targets"] = new JsonArray(new JsonObject { [PlainId] = Fixed(312).ToString("D"), ["new_name"] = "x" }) }.ToJsonString());
                await Case("a target of another table", plainCreate, Targets(Target("account", ("accountid", Fixed(313)), ("name", "f6b2b fault 313"))));
                await Case("a target with an unknown column", plainCreate, Targets(Target(Plain, (PlainId, Fixed(314)), ("new_f6b2bnosuch", "x"))));
                await Case("elastic: a target with an unknown property holding an object", Bound(sensorSet, "CreateMultiple"),
                    Targets(Target(Sensor, (SensorId, Fixed(315)), (Pid, P), ("new_f6b2bnosuch", new JsonObject { ["name"] = "x" }))));
                await Case("elastic: a target with an unknown property holding a value", Bound(sensorSet, "CreateMultiple"),
                    Targets(Target(Sensor, (SensorId, Fixed(315)), (Pid, P), ("new_f6b2bnosuch", "x"))));
                await Case("standard: a target with an unknown property holding an object", plainCreate,
                    Targets(Target(Plain, (PlainId, Fixed(316)), ("new_f6b2bnosuch", new JsonObject { ["name"] = "x" }))));
                var sensorDelete = Bound(sensorSet, "DeleteMultiple");
                await Case("DeleteMultiple: a target with an extra property and without its key", sensorDelete, Targets(Target(Sensor, (Pid, P), ("new_name", "x"))));
                await Case("DeleteMultiple: a target without its key", sensorDelete, Targets(Target(Sensor, (Pid, P))));
                await Case("DeleteMultiple: a target with an extra property", sensorDelete, Targets(Target(Sensor, (SensorId, s1), (Pid, P), ("new_name", "x"))));
                await Stored(Sensor, s1);
                await Case("an empty Targets, CreateMultiple on a standard table", plainCreate, """{"Targets":[]}""");
                await Case("an empty Targets, CreateMultiple on an elastic table", Bound(sensorSet, "CreateMultiple"), """{"Targets":[]}""");
                await Case("an empty Targets, DeleteMultiple on an elastic table", sensorDelete, """{"Targets":[]}""");
                await Case("standard: UpsertMultiple repeating an id, the second a value too long", Bound(plainSet, "UpsertMultiple"),
                    Targets(PlainRow(Fixed(320), "f6b2b fault 320"), PlainRow(Fixed(320), TooLong)));
                await Case("standard: UpsertMultiple repeating an id", Bound(plainSet, "UpsertMultiple"),
                    Targets(PlainRow(Fixed(320), "f6b2b fault 320"), PlainRow(Fixed(320), "f6b2b fault 320 again")));
                await Case("standard: UpsertMultiple, a value too long", Bound(plainSet, "UpsertMultiple"),
                    Targets(PlainRow(Fixed(320), "f6b2b fault 320"), PlainRow(Fixed(321), TooLong)));
                await Stored(Plain, Fixed(320), Fixed(321));
                await Case("elastic: UpsertMultiple repeating an id, the second a value too long", Bound(sensorSet, "UpsertMultiple"),
                    Targets(SensorRow(Fixed(322), "f6b2b fault 322"), SensorRow(Fixed(322), TooLong)), tokenRows: [Fixed(322)]);
                await Case("elastic: UpsertMultiple repeating an id", Bound(sensorSet, "UpsertMultiple"),
                    Targets(SensorRow(Fixed(322), "f6b2b fault 322"), SensorRow(Fixed(322), "f6b2b fault 322 again")), tokenRows: [Fixed(322)]);
                await Case("elastic: UpsertMultiple, a value too long", Bound(sensorSet, "UpsertMultiple"),
                    Targets(SensorRow(Fixed(322), "f6b2b fault 322"), SensorRow(Fixed(323), TooLong)), tokenRows: [Fixed(322), Fixed(323)]);
                await Stored(Sensor, Fixed(322), Fixed(323));
                await Case("standard: UpdateMultiple repeating an id", Bound(plainSet, "UpdateMultiple"),
                    Targets(Target(Plain, (PlainId, r1), ("new_text", "first")), Target(Plain, (PlainId, r1), ("new_text", "second"))));
                await Stored(Plain, r1);
                await Case("elastic: UpdateMultiple repeating an id", Bound(sensorSet, "UpdateMultiple"),
                    Targets(Target(Sensor, (SensorId, s1), (Pid, P), ("new_value", 1)), Target(Sensor, (SensorId, s1), (Pid, P), ("new_value", 2))), tokenRows: [s1]);
                await Stored(Sensor, s1);
                await Case("standard: CreateMultiple, the second target refused by the validation", plainCreate,
                    Targets(PlainRow(Fixed(330), "f6b2b fault 330"), PlainRow(Fixed(331), TooLong), PlainRow(Fixed(332), "f6b2b fault 332")));
                await Stored(Plain, Fixed(330), Fixed(331), Fixed(332));
                await Case("elastic: CreateMultiple, the second target refused by the validation", Bound(sensorSet, "CreateMultiple"),
                    Targets(SensorRow(Fixed(333), "f6b2b fault 333"), SensorRow(Fixed(334), TooLong), SensorRow(Fixed(335), "f6b2b fault 335")),
                    tokenRows: [Fixed(333), Fixed(334), Fixed(335)]);
                await Stored(Sensor, Fixed(333), Fixed(334), Fixed(335));
                await Case("elastic: CreateMultiple, the second target refused by the validation, with annotations", Bound(sensorSet, "CreateMultiple"),
                    Targets(SensorRow(Fixed(336), "f6b2b fault 336"), SensorRow(Fixed(337), TooLong), SensorRow(Fixed(338), "f6b2b fault 338")),
                    [("Prefer", Annotations)], tokenRows: [Fixed(336), Fixed(337), Fixed(338)]);
                await Stored(Sensor, Fixed(336), Fixed(337), Fixed(338));
                await Case("DeleteMultiple on a standard table", Bound(plainSet, "DeleteMultiple"), Targets(Target(Plain, (PlainId, r1))));
                await Stored(Plain, r1);
            }

            dump.Section("batch");
            const string Batch = "batch_f6b2b", ChangeSet = "changeset_f6b2b";
            static string Part(string method, string url, string json, string contentId) =>
                "Content-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n" + $"Content-ID: {contentId}\r\n\r\n" +
                $"{method} {url} HTTP/1.1\r\nContent-Type: application/json; type=entry\r\n\r\n{json}\r\n";
            string BatchOf(params string[] parts) =>
                $"--{Batch}\r\nContent-Type: multipart/mixed; boundary={ChangeSet}\r\n\r\n"
                + string.Concat(parts.Select(p => $"--{ChangeSet}\r\n" + p)) + $"--{ChangeSet}--\r\n--{Batch}--\r\n";
            var batchType = $"multipart/mixed; boundary=\"{Batch}\"";
            var failing = Part("POST", Api + plainSet, new JsonObject { [PlainId] = Fixed(349).ToString("D"), ["new_count"] = "x" }.ToJsonString(), "2");
            foreach (var table in new[] { Plain, Sensor })
                foreach (var action in ElasticBulkActions)
                {
                    await ArrangeAsync();
                    var (stored, created) = table == Plain ? (r1, Fixed(340)) : (s1, Fixed(341));
                    JsonObject Row(Guid id, string name) => table == Plain ? PlainRow(id, name) : SensorRow(id, name);
                    var body = action switch
                    {
                        "CreateMultiple" => Targets(Row(created, "f6b2b batch created")),
                        "UpdateMultiple" => Targets(Row(stored, "f6b2b batch updated")),
                        "UpsertMultiple" => Targets(Row(created, "f6b2b batch upserted"), Row(stored, "f6b2b batch upserted stored")),
                        _ => Targets(table == Plain ? Target(Plain, (PlainId, stored)) : Target(Sensor, (SensorId, stored), (Pid, P))),
                    };
                    await dump.CaseAsync($"a change set: {action} on {table}, then a POST with an invalid value", HttpMethod.Post, "$batch",
                        BatchOf(Part("POST", Api + Bound(SetOf(kit, table), action), body, "1"), failing), contentType: batchType, tokenRows: [stored, created]);
                    dump.Text.Append(await StoredAsync(kit, table, [stored, created])).Append(await StoredAsync(kit, Plain, [Fixed(349)]));
                    await ArrangeAsync();
                    await dump.CaseAsync($"a change set: {action} on {table} alone", HttpMethod.Post, "$batch",
                        BatchOf(Part("POST", Api + Bound(SetOf(kit, table), action), body, "1")), contentType: batchType, tokenRows: [stored, created]);
                    dump.Text.Append(await StoredAsync(kit, table, [stored, created]));
                }

            foreach (var table in new[] { Plain, Sensor })
            {
                await ArrangeAsync();
                var created = table == Plain ? Fixed(346) : Fixed(347);
                var row = table == Plain ? PlainRow(created, "f6b2b batch alone") : SensorRow(created, "f6b2b batch alone");
                await dump.CaseAsync($"a batch request outside a change set: CreateMultiple on {table}", HttpMethod.Post, "$batch",
                    $"--{Batch}\r\n" + Part("POST", Api + Bound(SetOf(kit, table), "CreateMultiple"), Targets(row), "1") + $"--{Batch}--\r\n",
                    contentType: batchType, tokenRows: [created]);
                dump.Text.Append(await StoredAsync(kit, table, [created]));
            }

            dump.Section("organization service");
            OrganizationRequest Request(string table, string action)
            {
                var (stored, stored2, created, created2) = table == Plain ? (r1, r2, Fixed(342), Fixed(344)) : (s1, s2, Fixed(343), Fixed(345));
                EntityReference Reference(Guid id) => table == Plain ? new EntityReference(Plain, id)
                    : new EntityReference(Sensor, new KeyAttributeCollection { { SensorId, id }, { Pid, P } }) { Id = id };
                Entity Row(Guid id, string name)
                {
                    var row = new Entity(table, id) { ["new_name"] = name };
                    if (table == Sensor) row[Pid] = P;
                    return row;
                }
                EntityCollection Of(params Entity[] rows) => new(rows.ToList()) { EntityName = table };
                return action switch
                {
                    "CreateMultiple" => new CreateMultipleRequest { Targets = Of(Row(created, "f6b2b org created"), Row(created2, "f6b2b org created 2")) },
                    "UpdateMultiple" => new UpdateMultipleRequest { Targets = Of(Row(stored, "f6b2b org updated"), Row(stored2, "f6b2b org updated 2")) },
                    "UpsertMultiple" => new UpsertMultipleRequest { Targets = Of(Row(created, "f6b2b org upserted"), Row(stored, "f6b2b org upserted stored")) },
                    _ => new OrganizationRequest("DeleteMultiple") { ["Targets"] = new EntityReferenceCollection { Reference(stored), Reference(stored2) } },
                };
            }
            // Each valid request, then inputs the bulk preparation refuses: an empty Targets, an UpsertMultiple repeating an id and
            // targets of two tables.
            IEnumerable<(string Label, Func<OrganizationRequest> Make)> Requests(string table)
            {
                foreach (var action in ElasticBulkActions)
                    yield return ($"{action} on {table}", () => Request(table, action));
                var (other, otherId) = table == Plain ? (Sensor, Fixed(345)) : (Plain, Fixed(344));
                var created = table == Plain ? Fixed(342) : Fixed(343);
                Entity Of(string t, Guid id)
                {
                    var row = new Entity(t, id) { ["new_name"] = "f6b2b org refused" };
                    if (t == Sensor) row[Pid] = P;
                    return row;
                }
                yield return ($"CreateMultiple on {table}, an empty Targets",
                    () => new CreateMultipleRequest { Targets = new EntityCollection { EntityName = table } });
                yield return ($"UpsertMultiple on {table}, repeating an id",
                    () => new UpsertMultipleRequest { Targets = new EntityCollection([Of(table, created), Of(table, created)]) { EntityName = table } });
                yield return ($"CreateMultiple on {table}, the second target of {other}",
                    () => new CreateMultipleRequest { Targets = new EntityCollection([Of(table, created), Of(other, otherId)]) { EntityName = table } });
            }
            async Task OutcomeAsync(OrganizationService service, string label, OrganizationRequest request)
            {
                var (response, fault) = await CallAsync(service, request);
                dump.Text.Append(label).Append(": ")
                    .Append(OutcomeText(response, fault, await VersionsAsync(kit, [s1, s2, Fixed(343), Fixed(345)]))).Append('\n');
            }
            await ArrangeAsync();
            dump.Text.Append("=== neither locked nor in a change set, the refused inputs only ===\n");
            var plainService = TestServices.NewOrganizationService(kit.Services, fx.AdminObjectId);
            foreach (var table in new[] { Plain, Sensor })
                foreach (var (label, make) in Requests(table).Skip(ElasticBulkActions.Count))
                    await OutcomeAsync(plainService, label, make());
            dump.Text.Append(await StoredAsync(kit, Plain, [r1, r2, Fixed(342), Fixed(344)])).Append(await StoredAsync(kit, Sensor, [s1, s2, Fixed(343), Fixed(345)]));
            dump.Text.Append("=== under the migration lock ===\n");
            var migrationLock = new MigrationLock();
            migrationLock.Set(run);
            var locked = LockedService(kit, migrationLock);
            foreach (var table in new[] { Plain, Sensor })
                foreach (var (label, make) in Requests(table))
                    await OutcomeAsync(locked, label, make());
            dump.Text.Append(await StoredAsync(kit, Plain, [r1, r2, Fixed(342), Fixed(344)])).Append(await StoredAsync(kit, Sensor, [s1, s2, Fixed(343), Fixed(345)]));
            dump.Text.Append("=== in a change set ===\n");
            var (inSet, changeSet) = TestServices.NewOrganizationServiceInChangeSet(kit.Services, fx.AdminObjectId);
            try
            {
                await changeSet.BeginAsync(CancellationToken.None);
                foreach (var table in new[] { Plain, Sensor })
                    foreach (var (label, make) in Requests(table))
                        await OutcomeAsync(inSet, label, make());
            }
            finally
            {
                await changeSet.DisposeAsync();
            }
            dump.Text.Append("after the change set, not committed:\n");
            dump.Text.Append(await StoredAsync(kit, Plain, [r1, r2, Fixed(342), Fixed(344)])).Append(await StoredAsync(kit, Sensor, [s1, s2, Fixed(343), Fixed(345)]));
        }
        finally
        {
            await CleanAsync();
        }
        CoreDump.AssertGolden("faults.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Faults_are_todays));
    }

    private static IReadOnlyList<string> ElasticBulkActions => Xrmd.WebApi.ElasticEndpoints.BulkActions;

    // ==== Answers_are_todays =======================================================================================================

    /// <summary>
    /// Review Focus 4 (<c>answers.txt</c>): CreateMultiple's <c>Ids</c> in target order on each path, with a target without its key,
    /// and with a <c>TargetsEditPlugin</c> step at 20 that adds or removes a target (standard); the <c>x-ms-session-token</c> of the
    /// elastic writes by role (an UpdateMultiple whose last target repeats an id, an UpsertMultiple creating then updating and
    /// updating then creating, a DeleteMultiple); the 204 of UpdateMultiple, UpsertMultiple and DeleteMultiple with
    /// <c>OData-Version</c>; the stored rows after each case.
    /// </summary>
    [Fact]
    public async Task Answers_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var rows = Enumerable.Range(400, 60).Select(Fixed).ToList();
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var made = new List<Guid>();
        Task CleanAsync() => StepsAsync(
            () => ForgetRegistrationsAsync(kit, steps, types),
            () => ForgetRowsAsync(kit, made),
            () => ForgetRowsAsync(kit, rows));
        await CleanAsync();
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client, kit);
        try
        {
            for (var n = 400; n < 460; n++) kit.Name(Fixed(n), "row " + I(n));
            var (plainSet, sensorSet) = (SetOf(kit, Plain), SetOf(kit, Sensor));
            async Task CaseAsync(string label, string table, string action, string body, Guid[] ids)
            {
                var (_, answer) = await dump.CaseAsync(label, HttpMethod.Post, Bound(table == Plain ? plainSet : sensorSet, action), body, tokenRows: ids);
                var all = ids.Concat(IdsOf(answer)).ToList();
                made.AddRange(IdsOf(answer));
                dump.Text.Append(await StoredAsync(kit, table, all));
            }
            JsonObject PlainRow(Guid id, string name) => Target(Plain, (PlainId, id), ("new_name", name));
            JsonObject SensorRow(Guid id, string name, string? partition = P) =>
                partition is null ? Target(Sensor, (SensorId, id), ("new_name", name)) : Target(Sensor, (SensorId, id), ("new_name", name), (Pid, partition));
            // Each case first removes the rows it names, by id, so no row of an earlier run or case shapes its answer.
            Task Fresh(params Guid[] ids) => ForgetRowsAsync(kit, ids);
            Task Create(string table, Guid id, string name, string? partition = null)
            {
                var row = new Entity(table, id) { ["new_name"] = name };
                if (partition is not null) row[Pid] = partition;
                return kit.Admin.CreateAsync(row);
            }

            dump.Section("CreateMultiple");
            await Fresh(Fixed(400), Fixed(401), Fixed(402));
            await CaseAsync("standard: Ids in target order", Plain, "CreateMultiple",
                Targets(PlainRow(Fixed(402), "f6b2b answer 402"), PlainRow(Fixed(400), "f6b2b answer 400"), PlainRow(Fixed(401), "f6b2b answer 401")),
                [Fixed(400), Fixed(401), Fixed(402)]);
            await Fresh(Fixed(403), Fixed(404), Fixed(405));
            await CaseAsync("elastic: Ids in target order", Sensor, "CreateMultiple",
                Targets(SensorRow(Fixed(405), "f6b2b answer 405"), SensorRow(Fixed(403), "f6b2b answer 403", null), SensorRow(Fixed(404), "f6b2b answer 404")),
                [Fixed(403), Fixed(404), Fixed(405)]);
            await Fresh(Fixed(406));
            await CaseAsync("standard: a target without its key", Plain, "CreateMultiple",
                Targets(PlainRow(Fixed(406), "f6b2b answer 406"), Target(Plain, ("new_name", "f6b2b answer made by the server"))), [Fixed(406)]);
            await Fresh(Fixed(407));
            await CaseAsync("elastic: a target without its key", Sensor, "CreateMultiple",
                Targets(SensorRow(Fixed(407), "f6b2b answer 407"), Target(Sensor, ("new_name", "f6b2b answer made by the server"), (Pid, P))), [Fixed(407)]);
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var editType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, TargetsEditType);
            types.Add(editType);
            foreach (var (config, label, ids) in new[]
                     {
                         ($"add:{Plain}:new_name=f6b2b answer added", "standard: a step at 20 added a target", new[] { Fixed(408), Fixed(409) }),
                         ("removesecond", "standard: a step at 20 removed the second target", new[] { Fixed(410), Fixed(411), Fixed(412) }),
                     })
            {
                await Fresh(ids);
                var step = await PluginTestHelper.RegisterStepAsync(kit.Admin, editType, "CreateMultiple", Plain, 20, config: config);
                steps.Add(step);
                kit.Services.GetRequiredService<StepRegistry>().Invalidate();
                try
                {
                    dump.Text.Append("step at 20 on CreateMultiple: ").Append(config).Append('\n');
                    await CaseAsync(label, Plain, "CreateMultiple", Targets([.. ids.Select(id => PlainRow(id, "f6b2b answer " + id.ToString("D")[^3..]))]), ids);
                }
                finally
                {
                    await ForgetRegistrationsAsync(kit, [step], []);
                }
            }

            dump.Section("UpdateMultiple");
            var (u1, u2, u3, u4) = (Fixed(420), Fixed(421), Fixed(422), Fixed(423));
            await Fresh(u1, u2);
            await Create(Plain, u1, "f6b2b answer 420");
            await Create(Plain, u2, "f6b2b answer 421");
            await CaseAsync("standard", Plain, "UpdateMultiple",
                Targets(Target(Plain, (PlainId, u1), ("new_text", "u1")), Target(Plain, (PlainId, u2), ("new_text", "u2"))), [u1, u2]);
            await Fresh(u3, u4);
            await Create(Sensor, u3, "f6b2b answer 422", P);
            await Create(Sensor, u4, "f6b2b answer 423", P);
            await CaseAsync("elastic", Sensor, "UpdateMultiple",
                Targets(Target(Sensor, (SensorId, u3), (Pid, P), ("new_value", 1)), Target(Sensor, (SensorId, u4), (Pid, P), ("new_value", 2))), [u3, u4]);
            await Fresh(u3, u4);
            await Create(Sensor, u3, "f6b2b answer 422", P);
            await Create(Sensor, u4, "f6b2b answer 423", P);
            await CaseAsync("elastic: the last target repeats the first's id", Sensor, "UpdateMultiple",
                Targets(Target(Sensor, (SensorId, u3), (Pid, P), ("new_value", 3)), Target(Sensor, (SensorId, u4), (Pid, P), ("new_value", 4)),
                    Target(Sensor, (SensorId, u3), (Pid, P), ("new_value", 5))), [u3, u4]);

            dump.Section("UpsertMultiple");
            var (p1, p2, p3, p4, p5, p6) = (Fixed(430), Fixed(431), Fixed(432), Fixed(433), Fixed(434), Fixed(435));
            await Fresh(p1, p2);
            await Create(Plain, p2, "f6b2b answer 431");
            await CaseAsync("standard: creating, then updating", Plain, "UpsertMultiple",
                Targets(PlainRow(p1, "f6b2b answer 430"), PlainRow(p2, "f6b2b answer 431 upserted")), [p1, p2]);
            await Fresh(p3, p4);
            await Create(Sensor, p4, "f6b2b answer 433", P);
            await CaseAsync("elastic: creating, then updating", Sensor, "UpsertMultiple",
                Targets(SensorRow(p3, "f6b2b answer 432"), SensorRow(p4, "f6b2b answer 433 upserted")), [p3, p4]);
            await Fresh(p5, p6);
            await Create(Sensor, p5, "f6b2b answer 434", P);
            await CaseAsync("elastic: updating, then creating", Sensor, "UpsertMultiple",
                Targets(SensorRow(p5, "f6b2b answer 434 upserted"), SensorRow(p6, "f6b2b answer 435")), [p5, p6]);

            dump.Section("DeleteMultiple");
            var (d1, d2) = (Fixed(440), Fixed(441));
            await Fresh(d1, d2);
            await Create(Sensor, d1, "f6b2b answer 440", P);
            await Create(Sensor, d2, "f6b2b answer 441");
            await CaseAsync("elastic", Sensor, "DeleteMultiple",
                Targets(Target(Sensor, (SensorId, d1), (Pid, P)), Target(Sensor, (SensorId, d2))), [d1, d2]);
        }
        finally
        {
            await CleanAsync();
        }
        CoreDump.AssertGolden("answers.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Answers_are_todays));
    }

    // ==== Task 4: the bulk actions on the door =====================================================================================

    /// <summary>
    /// Task 4: no member of <see cref="Xrmd.WebApi.ElasticEndpoints"/>, public or not, nor of its nested types (compiler-made ones
    /// included: the closures and the state machines of its async members, whose fields hold their locals), names a type of an SDK
    /// namespace (<c>Microsoft.Xrm.Sdk*</c>, <c>Microsoft.Crm.Sdk*</c>) as a parameter, return, field, property or local variable type,
    /// tuple and generic arguments, arrays and by-ref types included.
    /// </summary>
    [Fact]
    public void Bulk_routes_name_no_sdk_type()
    {
        const System.Reflection.BindingFlags Declared = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly;
        static IEnumerable<Type> Nested(Type type) =>
            new[] { type }.Concat(type.GetNestedTypes(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).SelectMany(Nested));
        static IEnumerable<Type> Named(Type type) =>
            new[] { type }.Concat(type.IsGenericType ? type.GetGenericArguments().SelectMany(Named) : [])
                .Concat(type.HasElementType ? Named(type.GetElementType()!) : []);
        static bool IsSdk(Type type) => type.Namespace is { } ns
            && (ns == "Microsoft.Xrm.Sdk" || ns.StartsWith("Microsoft.Xrm.Sdk.", StringComparison.Ordinal)
                || ns == "Microsoft.Crm.Sdk" || ns.StartsWith("Microsoft.Crm.Sdk.", StringComparison.Ordinal));

        var route = typeof(Xrmd.WebApi.ElasticEndpoints);
        var types = Nested(route).ToList();
        types.Should().Contain(t => t.Name.Contains("d__", StringComparison.Ordinal), "the async members' state machines of {0} are walked too", route.Name);
        var found = new List<string>();
        var members = 0;
        foreach (var type in types)
            foreach (var member in type.GetMembers(Declared))
            {
                members++;
                IEnumerable<Type> named = member switch
                {
                    System.Reflection.MethodBase method => method.GetParameters().Select(p => p.ParameterType)
                        .Concat(method is System.Reflection.MethodInfo info ? [info.ReturnType] : [])
                        .Concat(method.GetMethodBody()?.LocalVariables.Select(l => l.LocalType) ?? []),
                    System.Reflection.FieldInfo field => [field.FieldType],
                    System.Reflection.PropertyInfo property => [property.PropertyType],
                    System.Reflection.EventInfo e => [e.EventHandlerType!],
                    _ => [],
                };
                found.AddRange(named.SelectMany(Named).Where(IsSdk).Select(t => $"{type.FullName}.{member.Name}: {t.FullName}"));
            }
        members.Should().BeGreaterThanOrEqualTo(MembersFloor, "every member of {0} is walked", route.Name);
        found.Distinct().Should().BeEmpty("the bulk routes of {0} run on the model door and the model records", route.Name);
    }

    /// <summary>The number of members <see cref="Bulk_routes_name_no_sdk_type"/> walks, as measured when the routes moved to the door.</summary>
    private const int MembersFloor = 60;

    /// <summary>
    /// Task 4: the names of <c>ElasticEndpoints.DoorMessage</c>, the only names its <c>DoorRequest</c> gives a model request (see
    /// <c>WebApiBulkModelTests.Bulk_routes_build_only_door_requests</c>), are the four bulk names, each one a name the organization
    /// service's model door takes: each request is taken past the door's name filter and stops at its first parameter check (a 400
    /// naming the missing parameter), so no bulk action can be answered with the door's <see cref="NotSupportedException"/>.
    /// </summary>
    [Fact]
    public async Task Bulk_routes_send_only_door_messages()
    {
        var route = typeof(Xrmd.WebApi.ElasticEndpoints);
        var enumType = route.GetNestedType("DoorMessage", System.Reflection.BindingFlags.NonPublic);
        enumType.Should().NotBeNull("the bulk routes name their door messages in one enum");
        enumType!.IsEnum.Should().BeTrue();
        var names = Enum.GetNames(enumType);
        names.Should().BeEquivalentTo(["CreateMultiple", "UpdateMultiple", "UpsertMultiple", "DeleteMultiple"],
            "the bulk routes send these through ExecuteAsync(Request)");

        var service = TestServices.NewOrganizationService(fx.App.Services, fx.AdminObjectId);
        foreach (var name in names)
        {
            var call = () => service.ExecuteAsync(new Xrmd.Model.Messages.Request { Name = name });
            var fault = (await call.Should().ThrowExactlyAsync<XrmdFaultException>(name)).Which;
            fault.HttpStatus.Should().Be(400, "the door took '{0}' and stopped at its first parameter check", name);
            fault.Message.Should().StartWith($"Required parameter 'Targets' of request '{name}' is missing", "the door took '{0}'", name);
        }
    }
}
