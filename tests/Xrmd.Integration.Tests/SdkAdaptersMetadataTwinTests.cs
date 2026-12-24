using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xrmd.Metadata;
using Xunit.Abstractions;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pin (S.2i3c5, Decision 12) of plug-in calls in a published host on the Microsoft SDK that go through the SDK records,
/// queries and messages, the mirror's metadata converter, the SDK metadata view and the SDK half of the <c>QueryExpression</c>
/// reader, written on the code before those move into the SDK adapters, into <c>tests/fixtures/sdk-adapters-metadata-twin/</c>.
/// The host is the one of <see cref="CustomWorkflowActivityTests"/> (<see cref="CustomActivityHosts.WithSdkAsync"/>: the workflow
/// SDK installed, so the adapters load by path). Everything is registered through its Web API, run through it and read back through
/// it. Every value is printed with its kind and its invariant text; ids are masked <c>{id:n}</c> in order of first appearance,
/// times <c>{time}</c>, database names <c>{database}</c>, the host's address <c>{host}</c>, the load token of a context dump
/// <c>{load}</c>, and each run of stack frame lines is one <c>{frames}</c> line. A missing file is written once and the test fails;
/// an existing file is never rewritten.
/// </summary>
[Collection("xrmd")]
public sealed class SdkAdaptersMetadataTwinTests(XrmdFixture fx, CustomActivityHosts hosts, ITestOutputHelper output)
    : IClassFixture<CustomActivityHosts>, IDisposable
{
    private const string TwinDirectory = "sdk-adapters-metadata-twin";
    private const string Table = "pb_metadatatwin";
    private const string Set = "pb_metadatatwins";

    /// <summary>
    /// The host output categories a case keeps: the plug-in sandbox's, the pipeline executor's (the category of the plug-in step host
    /// and of the plug-in's logger) and the Web API's error log (the fault a run ends with).
    /// </summary>
    private static readonly string[] Categories =
    [
        "Xrmd.Pipeline.Sandbox.", "Xrmd.Pipeline.PipelineExecutor", "Xrmd.WebApi.ODataErrorMiddleware",
    ];

    /// <summary>The tables whose new rows a case reads back: entity set, primary key, columns.</summary>
    private static readonly (string Set, string Key, string Columns)[] Read =
    [
        ("accounts", "accountid", "name,_createdby_value"),
        (Set, "pb_metadatatwinid", "pb_name,pb_data,_createdby_value"),
    ];

    private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
    private static readonly Regex TimePattern = new("[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(\\.[0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})?");
    private static readonly Regex JsonDatePattern = new("\\\\/Date\\([0-9]+([+-][0-9]{4})?\\)\\\\/");
    private static readonly Regex DatabasePattern = new("wfact_[0-9a-f]{10}");
    private static readonly Regex LoadPattern = new("@obj[0-9a-f]{8}-");
    private static readonly Regex FramePattern = new("^(?<lead>.*?)(at [\\w.<>`]+\\(.*|--- End of .* ---)$");
    private static readonly Regex LogHeader = new("^(?<level>trce|dbug|info|warn|fail|crit): (?<category>[^\\[\\s]+)\\[(?<event>\\d+)\\]$");

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(3) };
    private readonly Dictionary<string, Guid> _types = new(StringComparer.Ordinal);

    [Fact]
    public async Task Plugin_calls_are_todays()
    {
        var host = await hosts.WithSdkAsync(fx, output);
        var file = new StringBuilder();
        await SetUpAsync(host, file);

        // The query cases first, while the table holds the set-up's one row only, so that every result has one order.
        await QueryCaseAsync(host, file, "QueryPlugin, stage 20, RetrieveMultiple of a pb_metadatatwin, configuration edit|pb_name",
            "QueryPlugin", 20, "edit|pb_name");
        await QueryCaseAsync(host, file, "QueryPlugin, stage 20, RetrieveMultiple of a pb_metadatatwin, configuration replace|<fetch>",
            "QueryPlugin", 20, $"replace|<fetch><entity name=\"{Table}\"><attribute name=\"pb_name\"/></entity></fetch>");
        await QueryCaseAsync(host, file, "ContextDumpPlugin, stage 40, RetrieveMultiple of a pb_metadatatwin, configuration pb_metadatatwin",
            "ContextDumpPlugin", 40, Table);
        await CreateCaseAsync(host, file, "NonPipelineCallsPlugin, stage 20, Create of a pb_metadatatwin, empty configuration",
            "NonPipelineCallsPlugin", Table, 20, "");
        await CreateCaseAsync(host, file, "NonPipelineCallsPlugin, stage 20, Create of a pb_metadatatwin, configuration system",
            "NonPipelineCallsPlugin", Table, 20, "system");
        await CreateCaseAsync(host, file, "TypedResponsesPlugin, stage 40, Create of an account, configuration pb_metadatatwin",
            "TypedResponsesPlugin", "account", 40, Table);
        await CreateCaseAsync(host, file, "TryExecutePlugin, stage 20, Create of a pb_metadatatwin, configuration RetrieveEntity",
            "TryExecutePlugin", Table, 20, "RetrieveEntity");

        CoreDump.AssertGolden("plugin-calls.txt", Normalized(file.ToString(), host.Url), TwinDirectory);
    }

    public void Dispose() => _http.Dispose();

    /// <summary>
    /// The table <c>pb_metadatatwin</c> (<c>pb_name</c>, <c>pb_data</c>) with one row, the test plug-in assembly and its types; the
    /// block holds the log lines it added.
    /// </summary>
    private async Task SetUpAsync(CustomActivityHost host, StringBuilder file)
    {
        var mark = host.Output.Length;
        await CheckedAsync(host, HttpMethod.Post, "EntityDefinitions", $$"""
            {
              "@odata.type": "Microsoft.Dynamics.CRM.EntityMetadata", "LogicalName": "{{Table}}", "SchemaName": "pb_MetadataTwin",
              "DisplayName": {{Label("Metadata twins")}}, "DisplayCollectionName": {{Label("Metadata twins")}}, "OwnershipType": "UserOwned",
              "Attributes": [
                { "@odata.type": "Microsoft.Dynamics.CRM.StringAttributeMetadata", "LogicalName": "pb_name", "SchemaName": "pb_Name",
                  "DisplayName": {{Label("Name")}}, "MaxLength": 200, "IsPrimaryName": true },
                { "@odata.type": "Microsoft.Dynamics.CRM.MemoAttributeMetadata", "LogicalName": "pb_data", "SchemaName": "pb_Data",
                  "DisplayName": {{Label("Data")}}, "MaxLength": 100000 }
              ]
            }
            """);
        await CreateAsync(host, Set, new JsonObject { ["pb_name"] = "set-up row" });
        var assembly = await CreateAsync(host, "pluginassemblies", new JsonObject
        {
            ["name"] = "Xrmd.TestPlugins", ["content"] = Convert.ToBase64String(PluginTestHelper.TestPluginBytes), ["sourcetype"] = 0,
            ["isolationmode"] = 2,
        });
        foreach (var name in new[] { "NonPipelineCallsPlugin", "TypedResponsesPlugin", "QueryPlugin", "ContextDumpPlugin", "TryExecutePlugin" })
            _types[name] = await CreateAsync(host, "plugintypes", new JsonObject
            {
                ["typename"] = "Xrmd.TestPlugins." + name, ["name"] = "Xrmd.TestPlugins." + name,
                ["pluginassemblyid@odata.bind"] = $"/pluginassemblies({assembly})",
            });
        await QuietAsync(host);
        file.Append("=== set-up: a table with one row, the test plug-in assembly and five types ===\n");
        foreach (var line in LogLines(host.Output[mark..])) file.Append(line).Append('\n');
    }

    /// <summary>A step of <paramref name="plugin"/> on Create of <paramref name="entity"/>, then such a create (with an id given by the test).</summary>
    private Task CreateCaseAsync(CustomActivityHost host, StringBuilder file, string title, string plugin, string entity, int stage,
        string configuration)
    {
        var (set, key) = entity == "account" ? ("accounts", "accountid") : (Set, "pb_metadatatwinid");
        var column = entity == "account" ? "name" : "pb_name";
        return CaseAsync(host, file, title, plugin, "Create", entity, stage, configuration, () => SendAsync(host, HttpMethod.Post, set,
            new JsonObject { [key] = Guid.NewGuid().ToString(), [column] = "Metadata twin " + title }.ToJsonString()), showRows: false);
    }

    /// <summary>
    /// A step of <paramref name="plugin"/> on RetrieveMultiple of <c>pb_metadatatwin</c>, then <c>GET pb_metadatatwins?$select=pb_name</c>;
    /// the block adds the rows of the answer.
    /// </summary>
    private Task QueryCaseAsync(CustomActivityHost host, StringBuilder file, string title, string plugin, int stage, string configuration) =>
        CaseAsync(host, file, title, plugin, "RetrieveMultiple", Table, stage, configuration,
            () => SendAsync(host, HttpMethod.Get, Set + "?$select=pb_name", null), showRows: true);

    /// <summary>
    /// One case: a step of <paramref name="plugin"/> with its configuration, the run, then the step removed; the block holds the
    /// run's answer (and, when <paramref name="showRows"/>, each row of its body, ordered by its text with ids masked), the new rows of
    /// <see cref="Read"/> (ordered by their masked text) and the host output lines of <see cref="Categories"/> the case added.
    /// </summary>
    private async Task CaseAsync(CustomActivityHost host, StringBuilder file, string title, string plugin, string message, string entity,
        int stage, string configuration, Func<Task<(HttpStatusCode Status, string Body)>> run, bool showRows)
    {
        var before = await IdsAsync(host);
        var mark = host.Output.Length;
        var step = await StepAsync(host, plugin, message, entity, stage, configuration);
        var answer = await run();
        await QuietAsync(host);
        // The step goes before the rows are read back: a RetrieveMultiple step would run on the reads.
        await CheckedAsync(host, HttpMethod.Delete, $"sdkmessageprocessingsteps({step})", null);

        file.Append("=== ").Append(title).Append(" ===\n");
        file.Append("answer: ").Append(Answer(answer)).Append('\n');
        if (showRows && (int)answer.Status is >= 200 and < 300)
        {
            var rows = JsonNode.Parse(answer.Body)!["value"]!.AsArray().Select(row => ResultRow(row!.AsObject()));
            foreach (var row in rows.OrderBy(r => GuidPattern.Replace(r, "?"), StringComparer.Ordinal)) file.Append(row);
        }
        var after = await IdsAsync(host);
        foreach (var (set, _, columns) in Read)
        {
            var rows = new List<string>();
            foreach (var row in after[set].Where(r => !before[set].Contains(r))) rows.Add(await RowTextAsync(host, set, columns, row));
            foreach (var row in rows.OrderBy(r => TimePattern.Replace(GuidPattern.Replace(r, "?"), "?"), StringComparer.Ordinal)) file.Append(row);
        }
        foreach (var line in LogLines(host.Output[mark..])) file.Append(line).Append('\n');
    }

    /// <summary>A step of the test plug-in type <paramref name="plugin"/> with its configuration.</summary>
    private Task<Guid> StepAsync(CustomActivityHost host, string plugin, string message, string entity, int stage, string configuration) =>
        CreateAsync(host, "sdkmessageprocessingsteps", new JsonObject
        {
            ["name"] = $"metadata twin {plugin} {message} {entity} {stage}", ["stage"] = stage, ["mode"] = 0, ["rank"] = 1,
            ["configuration"] = configuration,
            ["sdkmessageid@odata.bind"] = $"/sdkmessages({SdkMessageCatalog.MessageId(message)})",
            ["sdkmessagefilterid@odata.bind"] = $"/sdkmessagefilters({SdkMessageCatalog.FilterId(message, entity)})",
            ["plugintypeid@odata.bind"] = $"/plugintypes({_types[plugin]})",
            ["eventhandler_plugintype@odata.bind"] = $"/plugintypes({_types[plugin]})",
        });

    /// <summary>A Web API request to the host as the administrator: the status and the body.</summary>
    private async Task<(HttpStatusCode Status, string Body)> SendAsync(CustomActivityHost host, HttpMethod method, string path, string? body)
    {
        var (status, text, _) = await SendWithIdAsync(host, method, path, body);
        return (status, text);
    }

    private async Task<(HttpStatusCode Status, string Body, string? EntityId)> SendWithIdAsync(CustomActivityHost host, HttpMethod method,
        string path, string? body)
    {
        using var message = new HttpRequestMessage(method, host.Url + "api/data/v9.2/" + path);
        if (body is not null) message.Content = new StringContent(body, Encoding.UTF8, "application/json");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
        message.Headers.Add("Prefer", "odata.include-annotations=\"*\"");
        using var response = await _http.SendAsync(message);
        var entityId = response.Headers.TryGetValues("OData-EntityId", out var values) ? values.Single() : null;
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), entityId);
    }

    /// <summary>A request that must succeed.</summary>
    private async Task CheckedAsync(CustomActivityHost host, HttpMethod method, string path, string? body)
    {
        var (status, text) = await SendAsync(host, method, path, body);
        ((int)status).Should().BeInRange(200, 299, $"{method} {path}: {text}");
    }

    /// <summary>A create that must succeed: the id of the new row.</summary>
    private async Task<Guid> CreateAsync(CustomActivityHost host, string set, JsonObject body)
    {
        var (status, text, entityId) = await SendWithIdAsync(host, HttpMethod.Post, set, body.ToJsonString());
        status.Should().Be(HttpStatusCode.NoContent, $"POST {set}: {text}");
        entityId.Should().NotBeNull();
        return Guid.Parse(entityId![(entityId!.LastIndexOf('(') + 1)..^1]);
    }

    private static string Label(string text) => $$"""{ "LocalizedLabels": [ { "Label": "{{text}}", "LanguageCode": 1033 } ] }""";

    /// <summary>An answer as <c>&lt;status&gt; | &lt;code&gt; | &lt;message&gt;</c> (<c>-</c> for a success's code and message).</summary>
    private static string Answer((HttpStatusCode Status, string Body) answer)
    {
        var status = ((int)answer.Status).ToString(CultureInfo.InvariantCulture);
        if ((int)answer.Status is >= 200 and < 300) return status + " | - | -";
        var error = JsonNode.Parse(answer.Body)?["error"];
        return status + " | " + (error?["code"]?.GetValue<string>() ?? "-") + " | " + Value(error?["message"] ?? JsonValue.Create(answer.Body));
    }

    /// <summary>The ids of the rows of each table of <see cref="Read"/>, every page read.</summary>
    private async Task<Dictionary<string, HashSet<Guid>>> IdsAsync(CustomActivityHost host)
    {
        var ids = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
        foreach (var (set, key, _) in Read)
        {
            var found = new HashSet<Guid>();
            var path = $"{set}?$select={key}";
            while (path is not null)
            {
                var (status, body) = await SendAsync(host, HttpMethod.Get, path, null);
                status.Should().Be(HttpStatusCode.OK, body);
                var page = JsonNode.Parse(body)!;
                foreach (var row in page["value"]!.AsArray()) found.Add(Guid.Parse(row![key]!.GetValue<string>()));
                path = page["@odata.nextLink"]?.GetValue<string>() is { } next ? next[(next.IndexOf("/api/data/v9.2/", StringComparison.Ordinal) + "/api/data/v9.2/".Length)..] : null;
            }
            ids[set] = found;
        }
        return ids;
    }

    /// <summary>
    /// A row of a query's answer: each of its properties in ordinal order with its kind; the row version of <c>@odata.etag</c> is not
    /// written (its numbering differs between the engines).
    /// </summary>
    private static string ResultRow(JsonObject row)
    {
        var text = new StringBuilder("result row:\n");
        foreach (var (name, node) in row.OrderBy(p => p.Key, StringComparer.Ordinal))
            text.Append("  ").Append(name).Append(": ").Append(name == "@odata.etag" ? "{etag}" : Value(node)).Append('\n');
        return text.ToString();
    }

    /// <summary>A row read back through the Web API: its columns in the order of <paramref name="columns"/>, each with its kind.</summary>
    private async Task<string> RowTextAsync(CustomActivityHost host, string set, string columns, Guid id)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Get, $"{set}({id})?$select={columns}", null);
        status.Should().Be(HttpStatusCode.OK, body);
        var json = JsonNode.Parse(body)!.AsObject();
        var text = new StringBuilder(set).Append(' ').Append(id.ToString("D")).Append(":\n");
        foreach (var column in columns.Split(','))
        {
            var node = json[column];
            if (column.StartsWith('_') && column.EndsWith("_value", StringComparison.Ordinal))
            {
                text.Append("  ").Append(column[1..^"_value".Length]).Append(": ")
                    .Append(node is null ? "null" : "EntityReference " + json[column + "@Microsoft.Dynamics.CRM.lookuplogicalname"]?.GetValue<string>() + " " + node.GetValue<string>())
                    .Append('\n');
                continue;
            }
            text.Append("  ").Append(column).Append(": ").Append(Value(node)).Append('\n');
        }
        return text.ToString();
    }

    /// <summary>
    /// A JSON value with its kind: <c>null</c>, <c>Int32 n</c>, <c>Number n</c> (another number, its JSON text), <c>Boolean True</c>,
    /// <c>Json …</c> (an object or an array, its JSON text), <c>String "…"</c> on one line, or, for a text of several lines,
    /// <c>String (lines)</c> and each line after <c>    | </c>.
    /// </summary>
    private static string Value(JsonNode? node)
    {
        if (node is null) return "null";
        if (node is JsonObject or JsonArray) return "Json " + node.ToJsonString();
        var value = node.AsValue();
        if (value.TryGetValue<int>(out var number)) return "Int32 " + number.ToString(CultureInfo.InvariantCulture);
        if (value.GetValueKind() == System.Text.Json.JsonValueKind.Number) return "Number " + value.ToJsonString();
        if (value.TryGetValue<bool>(out var flag)) return "Boolean " + (flag ? "True" : "False");
        var text = value.GetValue<string>().Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!text.Contains('\n', StringComparison.Ordinal)) return $"String \"{text}\"";
        var lines = text.Split('\n');
        return "String (lines)" + string.Concat(lines.Select(l => "\n    | " + l));
    }

    /// <summary>
    /// The log entries of <paramref name="added"/> (the console format: a <c>level: category[event]</c> line, then the message lines
    /// indented by six spaces) whose category starts with one of <see cref="Categories"/>: the header line, then each message line.
    /// </summary>
    private static IEnumerable<string> LogLines(string added)
    {
        var keep = false;
        foreach (var raw in added.Split('\n', StringSplitOptions.None).SkipLast(added.EndsWith('\n') ? 1 : 0))
        {
            var line = raw.TrimEnd('\r');
            if (LogHeader.Match(line) is { Success: true } header)
            {
                var category = header.Groups["category"].Value;
                keep = Categories.Any(c => category.StartsWith(c, StringComparison.Ordinal));
                if (keep) yield return $"log: {header.Groups["level"].Value} {category}[{header.Groups["event"].Value}]";
                continue;
            }
            if (!line.StartsWith("      ", StringComparison.Ordinal) && line.Length > 0) keep = false;
            if (keep) yield return "  |" + line.TrimEnd();
        }
    }

    /// <summary>Waits until the host's output has not grown for one second (15 s at most), so that a case's log lines are all in.</summary>
    private static async Task QuietAsync(CustomActivityHost host)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        var length = host.Output.Length;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(1000);
            var now = host.Output.Length;
            if (now == length) return;
            length = now;
        }
    }

    /// <summary>
    /// The file with the host's address, ids, times and database names masked and each run of stack frame lines written as one
    /// <c>{frames}</c> line.
    /// </summary>
    private static string Normalized(string file, string hostUrl)
    {
        file = file.Replace(hostUrl, "{host}/", StringComparison.Ordinal);
        var ids = new Dictionary<Guid, string>();
        var text = GuidPattern.Replace(file, m =>
        {
            var id = Guid.Parse(m.Value);
            if (!ids.TryGetValue(id, out var n)) ids[id] = n = "{id:" + (ids.Count + 1).ToString(CultureInfo.InvariantCulture) + "}";
            return n;
        });
        text = DatabasePattern.Replace(JsonDatePattern.Replace(TimePattern.Replace(text, "{time}"), "{time}"), "{database}");
        text = LoadPattern.Replace(text, "@obj{load}-");
        var lines = new List<string>();
        var inFrames = false;
        foreach (var line in text.Split('\n'))
        {
            if (FramePattern.Match(line) is { Success: true } frame && frame.Groups["lead"].Value.Trim().TrimEnd('|').Trim().Length == 0)
            {
                if (!inFrames) lines.Add(frame.Groups["lead"].Value + "{frames}");
                inFrames = true;
                continue;
            }
            inFrames = false;
            lines.Add(line);
        }
        return string.Join('\n', lines);
    }
}
