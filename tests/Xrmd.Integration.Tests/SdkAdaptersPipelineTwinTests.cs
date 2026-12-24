using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xrmd.Metadata;
using Xrmd.Integration.Tests.SdkFree;
using Xunit.Abstractions;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pin (S.2i3c4, Decision 8) of plug-in, webhook, asynchronous and custom API runs in a published host on the Microsoft
/// SDK, written on the code before the plug-in sandbox, the SDK chain edge, the SDK webhook sender, the custom API checks and the
/// asynchronous context serializer move into the SDK adapters, into <c>tests/fixtures/sdk-adapters-pipeline-twin/</c>. The host is
/// the one of <see cref="CustomWorkflowActivityTests"/> (<see cref="CustomActivityHosts.WithSdkAsync"/>: the workflow SDK
/// installed, so the adapters load by path; the asynchronous worker on, a plug-in timeout of
/// <see cref="CustomActivityHost.PluginTimeout"/>). Everything is registered through its Web API, run through it and read back through
/// it. Every value is printed with its kind and its invariant text; ids are masked <c>{id:n}</c> in order of first appearance,
/// times <c>{time}</c>, database names <c>{database}</c>, the host's address <c>{host}</c>, the load token of a context dump
/// <c>{load}</c>, and each run of stack frame lines is one <c>{frames}</c> line. A missing file is written once and the test fails;
/// an existing file is never rewritten.
/// </summary>
[Collection("xrmd")]
public sealed class SdkAdaptersPipelineTwinTests(XrmdFixture fx, CustomActivityHosts hosts, ITestOutputHelper output)
    : IClassFixture<CustomActivityHosts>, IDisposable
{
    private const string TwinDirectory = "sdk-adapters-pipeline-twin";
    private const string Log = "pb_pipelinetwin";
    private const string Variable = "pb_PipelineTwinSetting";
    private const string Header = "x-pipeline-twin";

    /// <summary>
    /// The host output categories a case keeps: the plug-in sandbox's, the plug-in trace writer's, the webhook delivery's, the
    /// pipeline executor's (the category of the plug-in step host and of the plug-in's logger) and the Web API's error log (the fault
    /// a run ends with).
    /// </summary>
    private static readonly string[] Categories =
    [
        "Xrmd.Pipeline.Sandbox.", "Xrmd.Pipeline.Tracing.", "Xrmd.Pipeline.Webhooks.", "Xrmd.Pipeline.PipelineExecutor",
        "Xrmd.WebApi.ODataErrorMiddleware",
    ];

    /// <summary>The tables whose new rows a case reads back: entity set, primary key, columns.</summary>
    private static readonly (string Set, string Key, string Columns)[] Read =
    [
        ("accounts", "accountid", "name,_createdby_value"),
        ("pb_pipelinetwins", "pb_pipelinetwinid", "pb_name,pb_data,_createdby_value"),
        ("plugintracelogs", "plugintracelogid", "typename,messagename,primaryentity,operationtype,mode,depth,messageblock,exceptiondetails"),
    ];

    private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
    private static readonly Regex TimePattern = new("[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(\\.[0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})?");
    private static readonly Regex JsonDatePattern = new("\\\\/Date\\([0-9]+([+-][0-9]{4})?\\)\\\\/");
    private static readonly Regex DatabasePattern = new("wfact_[0-9a-f]{10}");
    private static readonly Regex LoadPattern = new("@obj[0-9a-f]{8}-");
    private static readonly Regex FramePattern = new("^(?<lead>.*?)(at \\S.*|--- End of .* ---)$");
    private static readonly Regex LogHeader = new("^(?<level>trce|dbug|info|warn|fail|crit): (?<category>[^\\[\\s]+)\\[(?<event>\\d+)\\]$");

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(3) };
    private readonly Dictionary<string, Guid> _types = new(StringComparer.Ordinal);

    [Fact]
    public async Task Plugin_runs_are_todays()
    {
        var host = await hosts.WithSdkAsync(fx, output, webhooksOnAnyPort: true);
        var file = new StringBuilder();
        await SetUpAsync(host, file);

        await StepCaseAsync(host, file, "SetAttributePlugin, stage 20, Create of an account", "SetAttributePlugin", "Create", "account", 20,
            "name=Named by the plug-in");
        await StepCaseAsync(host, file,
            "CreateRecordPlugin, stage 40, configuration pb_pipelinetwin|system: its service from CreateOrganizationService(null)",
            "CreateRecordPlugin", "Create", "account", 40, Log + "|system");
        await ContextDumpCaseAsync(host, file);
        await EnvironmentVariableCaseAsync(host, file);
        await StepCaseAsync(host, file, "ThrowPlugin invalid, stage 20", "ThrowPlugin", "Create", "account", 20, "invalid:Refused by the plug-in");
        await StepCaseAsync(host, file, "ThrowPlugin crash, stage 20", "ThrowPlugin", "Create", "account", 20, "crash:Broken in the plug-in");
        await StepCaseAsync(host, file, "CreateRecordPlugin, an asynchronous step (mode 1), stage 40", "CreateRecordPlugin", "Create", "account",
            40, Log, mode: 1);
        await WebhookCaseAsync(host, file);
        await CustomApiCaseAsync(host, file, "a custom API bound to CustomApiEchoPlugin, one input and one output", "new_PipeTwinEcho",
            "CustomApiEchoPlugin", ("Text", 10), ("TextOut", 10), """{ "Text": "pipeline twin" }""");
        await CustomApiCaseAsync(host, file, "a custom API bound to CustomApiWrongTypePlugin, its Integer output set to a text",
            "new_PipeTwinWrong", "CustomApiWrongTypePlugin", null, ("Count", 7), "{}");
        // Last: the plug-in's thread sleeps on after the timeout, so no later case runs beside it.
        await StepCaseAsync(host, file, "ThrowPlugin sleep 60 s, stage 20: the plug-in timeout", "ThrowPlugin", "Create", "account", 20,
            "sleep:60000");

        CoreDump.AssertGolden("plugin-runs.txt", Normalized(file.ToString(), host.Url), TwinDirectory);
    }

    public void Dispose() => _http.Dispose();

    /// <summary>
    /// The table <c>pb_pipelinetwin</c> (<c>pb_name</c>, <c>pb_data</c>), plug-in tracing for every run, the environment variable
    /// <see cref="Variable"/> with a value, the test plug-in assembly and its types; the block holds the log lines it added.
    /// </summary>
    private async Task SetUpAsync(CustomActivityHost host, StringBuilder file)
    {
        var mark = host.Output.Length;
        await CheckedAsync(host, HttpMethod.Post, "EntityDefinitions", $$"""
            {
              "@odata.type": "Microsoft.Dynamics.CRM.EntityMetadata", "LogicalName": "{{Log}}", "SchemaName": "pb_PipelineTwin",
              "DisplayName": {{Label("Pipeline twins")}}, "DisplayCollectionName": {{Label("Pipeline twins")}}, "OwnershipType": "UserOwned",
              "Attributes": [
                { "@odata.type": "Microsoft.Dynamics.CRM.StringAttributeMetadata", "LogicalName": "pb_name", "SchemaName": "pb_Name",
                  "DisplayName": {{Label("Name")}}, "MaxLength": 200, "IsPrimaryName": true },
                { "@odata.type": "Microsoft.Dynamics.CRM.MemoAttributeMetadata", "LogicalName": "pb_data", "SchemaName": "pb_Data",
                  "DisplayName": {{Label("Data")}}, "MaxLength": 100000 }
              ]
            }
            """);
        var organization = JsonNode.Parse((await SendAsync(host, HttpMethod.Get, "WhoAmI", null)).Body)!["OrganizationId"]!.GetValue<string>();
        await CheckedAsync(host, HttpMethod.Patch, $"organizations({organization})", """{ "plugintracelogsetting": 2 }""");
        var definition = await CreateAsync(host, "environmentvariabledefinitions", new JsonObject
        {
            ["schemaname"] = Variable, ["displayname"] = Variable, ["type"] = 100000000,
        });
        await CreateAsync(host, "environmentvariablevalues", new JsonObject
        {
            ["value"] = "the value of the setting",
            ["EnvironmentVariableDefinitionId@odata.bind"] = $"/environmentvariabledefinitions({definition})",
        });
        var assembly = await CreateAsync(host, "pluginassemblies", new JsonObject
        {
            ["name"] = "Xrmd.TestPlugins", ["content"] = Convert.ToBase64String(PluginTestHelper.TestPluginBytes), ["sourcetype"] = 0,
            ["isolationmode"] = 2,
        });
        foreach (var name in new[]
                 {
                     "SetAttributePlugin", "CreateRecordPlugin", "ContextDumpPlugin", "EnvironmentVariablePlugin", "ThrowPlugin",
                     "CustomApiEchoPlugin", "CustomApiWrongTypePlugin",
                 })
            _types[name] = await CreateAsync(host, "plugintypes", new JsonObject
            {
                ["typename"] = "Xrmd.TestPlugins." + name, ["name"] = "Xrmd.TestPlugins." + name,
                ["pluginassemblyid@odata.bind"] = $"/pluginassemblies({assembly})",
            });
        await QuietAsync(host);
        file.Append("=== set-up: a table, plug-in tracing for every run, an environment variable, the test plug-in assembly and seven types ===\n");
        foreach (var line in LogLines(host.Output[mark..])) file.Append(line).Append('\n');
    }

    /// <summary>A step of <paramref name="plugin"/>, then the create of an account (with an id given by the test).</summary>
    private async Task StepCaseAsync(CustomActivityHost host, StringBuilder file, string title, string plugin, string message, string entity,
        int stage, string configuration, int mode = 0)
    {
        var accountId = Guid.NewGuid();
        await CaseAsync(host, file, title, async () =>
        {
            var step = await StepAsync(host, plugin, message, entity, stage, configuration, mode);
            return new Arranged([step], [], async () =>
            {
                var answer = await SendAsync(host, HttpMethod.Post, "accounts",
                    new JsonObject { ["accountid"] = accountId.ToString(), ["name"] = "Pipeline twin " + title }.ToJsonString());
                return (answer, mode == 1 ? accountId : null);
            });
        });
    }

    /// <summary>A step of <c>ContextDumpPlugin</c> on Update of an account with a pre and a post image, then an update of an account.</summary>
    private async Task ContextDumpCaseAsync(CustomActivityHost host, StringBuilder file)
    {
        var accountId = await CreateAsync(host, "accounts", new JsonObject { ["name"] = "Pipeline twin dumped" });
        await CaseAsync(host, file, "ContextDumpPlugin, stage 40, Update of an account with a pre and a post image", async () =>
        {
            var step = await StepAsync(host, "ContextDumpPlugin", "Update", "account", 40, Log, 0);
            var images = new List<Guid>();
            foreach (var (type, alias) in new[] { (0, "pre"), (1, "post") })
                images.Add(await CreateAsync(host, "sdkmessageprocessingstepimages", new JsonObject
                {
                    ["name"] = alias, ["entityalias"] = alias, ["imagetype"] = type, ["messagepropertyname"] = "Target",
                    ["attributes"] = "name",
                    ["sdkmessageprocessingstepid@odata.bind"] = $"/sdkmessageprocessingsteps({step})",
                }));
            return new Arranged([step], images, async () => (await SendAsync(host, HttpMethod.Patch, $"accounts({accountId})",
                """{ "name": "Pipeline twin dumped, renamed" }"""), null));
        });
    }

    /// <summary>A step of <c>EnvironmentVariablePlugin</c> at stage 20 on Create of <c>pb_pipelinetwin</c>, then such a create.</summary>
    private async Task EnvironmentVariableCaseAsync(CustomActivityHost host, StringBuilder file) =>
        await CaseAsync(host, file, "EnvironmentVariablePlugin, stage 20, Create of a pb_pipelinetwin, reading a variable", async () =>
        {
            var step = await StepAsync(host, "EnvironmentVariablePlugin", "Create", Log, 20, Variable, 0);
            return new Arranged([step], [], async () => (await SendAsync(host, HttpMethod.Post, "pb_pipelinetwins", """{ "pb_name": "variable read" }"""),
                null));
        });

    /// <summary>
    /// A webhook (an HTTP header carries a fixed value) on Create of an account at stage 40, delivered to a receiver of the test's
    /// own: the block adds each request's method, its <c>x-ms-dynamics-*</c> headers, the header of the endpoint and its body.
    /// </summary>
    private async Task WebhookCaseAsync(CustomActivityHost host, StringBuilder file)
    {
        using var receiver = new Receiver();
        var endpoint = await CreateAsync(host, "serviceendpoints", new JsonObject
        {
            ["name"] = "pipeline twin hook", ["contract"] = 8, ["authtype"] = 5, ["url"] = receiver.Url,
            ["authvalue"] = $"<settings><setting name=\"{Header}\" value=\"pipeline twin\" /></settings>",
        });
        var accountId = Guid.NewGuid();
        await CaseAsync(host, file, "a webhook, stage 40, Create of an account", async () =>
        {
            var step = await CreateAsync(host, "sdkmessageprocessingsteps", new JsonObject
            {
                ["name"] = "pipeline twin hook step", ["stage"] = 40, ["mode"] = 0, ["rank"] = 1,
                ["eventhandler_serviceendpoint@odata.bind"] = $"/serviceendpoints({endpoint})",
                ["sdkmessageid@odata.bind"] = $"/sdkmessages({SdkMessageCatalog.MessageId("Create")})",
                ["sdkmessagefilterid@odata.bind"] = $"/sdkmessagefilters({SdkMessageCatalog.FilterId("Create", "account")})",
            });
            return new Arranged([step], [], async () => (await SendAsync(host, HttpMethod.Post, "accounts",
                new JsonObject { ["accountid"] = accountId.ToString(), ["name"] = "Pipeline twin webhook" }.ToJsonString()), null));
        }, extra: text =>
        {
            foreach (var request in receiver.Requests)
            {
                text.Append("webhook request: ").Append(request.Method).Append('\n');
                foreach (var (name, value) in request.Headers.OrderBy(h => h.Key, StringComparer.Ordinal))
                    if (name.StartsWith("x-ms-dynamics-", StringComparison.Ordinal) || name == Header || name == "content-type")
                        text.Append("  header ").Append(name).Append(": ").Append(value).Append('\n');
                text.Append("  body: ").Append(request.Body).Append('\n');
            }
        });
        await CheckedAsync(host, HttpMethod.Delete, $"serviceendpoints({endpoint})", null);
    }

    /// <summary>A custom API bound to <paramref name="plugin"/>, with its input and its output, then a call of it through the Web API.</summary>
    private async Task CustomApiCaseAsync(CustomActivityHost host, StringBuilder file, string title, string name, string plugin,
        (string Name, int Type)? input, (string Name, int Type) result, string body) =>
        await CaseAsync(host, file, title, async () =>
        {
            var api = await CreateAsync(host, "customapis", new JsonObject
            {
                ["uniquename"] = name, ["name"] = name, ["displayname"] = name, ["bindingtype"] = 0, ["isfunction"] = false,
                ["allowedcustomprocessingsteptype"] = 0, ["plugintypeid@odata.bind"] = $"/plugintypes({_types[plugin]})",
            });
            if (input is { } parameter)
                await CreateAsync(host, "customapirequestparameters", new JsonObject
                {
                    ["uniquename"] = parameter.Name, ["name"] = parameter.Name, ["displayname"] = parameter.Name, ["type"] = parameter.Type,
                    ["isoptional"] = false, ["CustomAPIId@odata.bind"] = $"/customapis({api})",
                });
            await CreateAsync(host, "customapiresponseproperties", new JsonObject
            {
                ["uniquename"] = result.Name, ["name"] = result.Name, ["displayname"] = result.Name, ["type"] = result.Type,
                ["CustomAPIId@odata.bind"] = $"/customapis({api})",
            });
            return new Arranged([], [], async () => (await SendAsync(host, HttpMethod.Post, name, body), null));
        }, showBody: true);

    /// <summary>
    /// One case: <paramref name="arrange"/> registers what the case needs (its steps and images, removed at the end) and gives the
    /// run; the block holds the run's answer (and its body when <paramref name="showBody"/>), the job's end of an asynchronous step,
    /// what <paramref name="extra"/> adds, the new rows of <see cref="Read"/> (ordered by their masked text) and the host output
    /// lines of <see cref="Categories"/> the case added.
    /// </summary>
    private async Task CaseAsync(CustomActivityHost host, StringBuilder file, string title,
        Func<Task<Arranged>> arrange,
        Action<StringBuilder>? extra = null, bool showBody = false)
    {
        var before = await IdsAsync(host);
        var mark = host.Output.Length;
        var (steps, images, run) = await arrange();
        var (answer, regarding) = await run();
        var job = regarding is { } id ? await host.WaitForAsync(() => EndedJobAsync(host, id)) : null;
        await QuietAsync(host);

        file.Append("=== ").Append(title).Append(" ===\n");
        file.Append("answer: ").Append(Answer(answer)).Append('\n');
        if (showBody) file.Append("body: ").Append(Value(JsonValue.Create(answer.Body))).Append('\n');
        if (job is { } ended) file.Append(ended);
        extra?.Invoke(file);
        var after = await IdsAsync(host);
        foreach (var (set, _, columns) in Read)
        {
            var rows = new List<string>();
            foreach (var row in after[set].Where(r => !before[set].Contains(r))) rows.Add(await RowTextAsync(host, set, columns, row));
            foreach (var row in rows.OrderBy(r => TimePattern.Replace(GuidPattern.Replace(r, "?"), "?"), StringComparer.Ordinal)) file.Append(row);
        }
        foreach (var line in LogLines(host.Output[mark..])) file.Append(line).Append('\n');

        foreach (var image in images) await CheckedAsync(host, HttpMethod.Delete, $"sdkmessageprocessingstepimages({image})", null);
        foreach (var step in steps) await CheckedAsync(host, HttpMethod.Delete, $"sdkmessageprocessingsteps({step})", null);
    }

    /// <summary>
    /// What a case registered (removed at its end) and its run: the run's answer and, for an asynchronous step, the record its job
    /// regards.
    /// </summary>
    private sealed record Arranged(Guid[] Steps, List<Guid> Images, Func<Task<((HttpStatusCode Status, string Body) Answer, Guid? Regarding)>> Run);

    /// <summary>A step of the test plug-in type <paramref name="plugin"/> with its configuration.</summary>
    private Task<Guid> StepAsync(CustomActivityHost host, string plugin, string message, string entity, int stage, string configuration,
        int mode) =>
        CreateAsync(host, "sdkmessageprocessingsteps", new JsonObject
        {
            ["name"] = $"pipeline twin {plugin} {message} {entity} {stage}", ["stage"] = stage, ["mode"] = mode, ["rank"] = 1,
            ["configuration"] = configuration,
            ["sdkmessageid@odata.bind"] = $"/sdkmessages({SdkMessageCatalog.MessageId(message)})",
            ["sdkmessagefilterid@odata.bind"] = $"/sdkmessagefilters({SdkMessageCatalog.FilterId(message, entity)})",
            ["plugintypeid@odata.bind"] = $"/plugintypes({_types[plugin]})",
            ["eventhandler_plugintype@odata.bind"] = $"/plugintypes({_types[plugin]})",
        });

    /// <summary>
    /// The ended system job (statecode 3) of an asynchronous step regarding <paramref name="regarding"/>, read through the Web API.
    /// </summary>
    private async Task<string?> EndedJobAsync(CustomActivityHost host, Guid regarding)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Get,
            $"asyncoperations?$select=name,operationtype,statecode,statuscode,message,messagename,primaryentitytype"
            + $"&$filter=regardingobjectid eq {regarding} and operationtype eq 1 and statecode eq 3", null);
        status.Should().Be(HttpStatusCode.OK, body);
        var rows = JsonNode.Parse(body)!["value"]!.AsArray();
        if (rows.Count == 0) return null;
        var text = new StringBuilder();
        foreach (var row in rows)
        {
            text.Append("job:\n");
            foreach (var column in new[] { "name", "operationtype", "statecode", "statuscode", "message", "messagename", "primaryentitytype" })
                text.Append("  ").Append(column).Append(": ").Append(Value(row![column])).Append('\n');
        }
        return text.ToString();
    }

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

    /// <summary>
    /// An <see cref="HttpListener"/> on 127.0.0.1 and a free port that answers 200 and keeps each request's method, headers and body.
    /// </summary>
    private sealed class Receiver : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;

        public Receiver()
        {
            Url = $"http://127.0.0.1:{SdkFreeTour.FreePort()}/hook/";
            _listener.Prefixes.Add(Url);
            _listener.Start();
            _loop = Task.Run(LoopAsync);
        }

        public string Url { get; }

        public ConcurrentQueue<(string Method, IReadOnlyDictionary<string, string> Headers, string Body)> Requests { get; } = new();

        private async Task LoopAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
                string body;
                using (var reader = new StreamReader(context.Request.InputStream)) body = await reader.ReadToEndAsync();
                Requests.Enqueue((context.Request.HttpMethod, context.Request.Headers.AllKeys.Where(k => k is not null)
                    .ToDictionary(k => k!.ToLowerInvariant(), k => context.Request.Headers[k]!, StringComparer.Ordinal), body));
                context.Response.StatusCode = 200;
                context.Response.Close();
            }
        }

        public void Dispose()
        {
            _listener.Stop();
            _listener.Close();
            try { _loop.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        }
    }
}
