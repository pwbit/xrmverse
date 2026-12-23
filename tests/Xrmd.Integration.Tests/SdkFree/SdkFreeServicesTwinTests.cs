using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Async;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Pipeline.Webhooks;

namespace Xrmd.Integration.Tests.SdkFree;

/// <summary>
/// The twin pins (S.2i3c2, Decision 10) of what an organization on the xrmverse SDK answers, stores and delivers in-process, written on
/// the code before the host gives such an organization services of its own, into <c>tests/fixtures/sdk-free-services-twin/</c>:
/// <c>answers.txt</c>, the Web API's answers and job data of an in-process host with <c>Sdk:Mode</c> <c>none</c>, and
/// <c>webhook.txt</c>, the webhook deliveries of an in-process host of each mode. Ids, times, versions and database names are masked;
/// the same files pass on SQL Server and PostgreSQL. A missing file is written once and the test fails; an existing file is never
/// rewritten. A host with <c>Sdk:Mode</c> <c>none</c> runs on the model services of an organization on the xrmverse SDK (S.2i3c2,
/// Decision 2).
/// </summary>
[Collection("xrmd")]
public sealed class SdkFreeServicesTwinTests(XrmdFixture fx)
{
    private const string TwinDirectory = "sdk-free-services-twin";
    private const string Api = "api/data/v9.2/";
    private const string Secret = "tw1n-k3y";

    /// <summary>The size over which a webhook body is sent without its parameters and images.</summary>
    private const int SizeLimit = 262144;

    /// <summary>
    /// <c>answers.txt</c>: one line <c>&lt;case&gt; | &lt;status&gt; | &lt;body&gt;</c> per request of an in-process host with
    /// <c>Sdk:Mode</c> <c>none</c> on a database of its own, in the order below; a job row's <c>data</c> as read through the Web API.
    /// </summary>
    [Fact]
    public async Task Answers_of_an_organization_on_the_xrmverse_sdk_are_todays()
    {
        await using var app = fx.WithOwnDatabase(b =>
        {
            b.UseSetting("Sdk:Mode", "none");
            b.UseSetting("Pipeline:WebhookAllowAnyPort", "true");
        });
        AssertModelServices(app);
        var api = new ApiClient(app, fx.AdminObjectId);
        var text = new Pin();

        // Records: create, retrieve, queries, update, upserts.
        var created = await api.SendAsync(HttpMethod.Post, "accounts?$select=name,telephone1",
            new JsonObject { ["name"] = "Twin Alder", ["telephone1"] = "555-0112" }, ("Prefer", "return=representation"));
        text.Answer("create", created);
        created.Status.Should().Be(HttpStatusCode.Created, created.Body);
        var alder = Guid.Parse(JsonNode.Parse(created.Body)!["accountid"]!.GetValue<string>());
        await api.CreateAsync("accounts", new JsonObject { ["name"] = "Twin Birch", ["telephone1"] = "555-0130" });
        text.Answer("retrieve", await api.SendAsync(HttpMethod.Get, $"accounts({alder})?$select=name,telephone1"));
        text.Answer("query odata", await api.SendAsync(HttpMethod.Get,
            "accounts?$select=name,telephone1&$filter=startswith(name,'Twin ')&$orderby=name"));
        var fetch = Uri.EscapeDataString(
            "<fetch><entity name='account'><attribute name='name'/><attribute name='telephone1'/>"
            + "<filter><condition attribute='name' operator='like' value='Twin %'/></filter><order attribute='name' descending='true'/></entity></fetch>");
        text.Answer("query fetchxml", await api.SendAsync(HttpMethod.Get, "accounts?fetchXml=" + fetch));
        text.Answer("update", await api.SendAsync(HttpMethod.Patch, $"accounts({alder})", new JsonObject { ["telephone1"] = "555-0113" }));
        text.Answer("update read", await api.SendAsync(HttpMethod.Get, $"accounts({alder})?$select=name,telephone1"));
        var cedar = Guid.Parse("c2c2c2c2-0000-4000-8000-000000000001");
        text.Answer("upsert creating", await api.SendAsync(HttpMethod.Patch, $"accounts({cedar})?$select=name",
            new JsonObject { ["name"] = "Twin Cedar" }, ("Prefer", "return=representation")));
        text.Answer("upsert updating", await api.SendAsync(HttpMethod.Patch, $"accounts({cedar})?$select=name",
            new JsonObject { ["name"] = "Twin Cedar upserted" }, ("Prefer", "return=representation")));

        // A cascading delete: the account's contact (contact_customer_accounts) and the task regarding it go with it.
        var doomed = await api.CreateAsync("accounts", new JsonObject { ["name"] = "Twin Doomed" });
        var contact = await api.CreateAsync("contacts", new JsonObject
        {
            ["lastname"] = "Twin child", ["parentcustomerid_account@odata.bind"] = $"/accounts({doomed})",
        });
        var task = await api.CreateAsync("tasks", new JsonObject
        {
            ["subject"] = "Twin task", ["regardingobjectid_account_task@odata.bind"] = $"/accounts({doomed})",
        });
        text.Answer("cascading delete", await api.SendAsync(HttpMethod.Delete, $"accounts({doomed})"));
        text.Answer("cascading delete contact", await api.SendAsync(HttpMethod.Get, $"contacts({contact})?$select=lastname"));
        text.Answer("cascading delete task", await api.SendAsync(HttpMethod.Get, $"tasks({task})?$select=subject"));

        // The bulk messages of a standard table (DeleteMultiple is refused on one).
        var first = Guid.Parse("c2c2c2c2-0000-4000-8000-000000000011");
        var second = Guid.Parse("c2c2c2c2-0000-4000-8000-000000000012");
        text.Answer("CreateMultiple", await api.SendAsync(HttpMethod.Post, "accounts/Microsoft.Dynamics.CRM.CreateMultiple",
            Targets(Target(first, "Twin multiple 1"), Target(second, "Twin multiple 2"))));
        text.Answer("UpdateMultiple", await api.SendAsync(HttpMethod.Post, "accounts/Microsoft.Dynamics.CRM.UpdateMultiple",
            Targets(Target(first, "Twin multiple 1 updated"), Target(second, "Twin multiple 2 updated"))));
        var third = Guid.Parse("c2c2c2c2-0000-4000-8000-000000000013");
        text.Answer("UpsertMultiple", await api.SendAsync(HttpMethod.Post, "accounts/Microsoft.Dynamics.CRM.UpsertMultiple",
            Targets(Target(third, "Twin multiple 3"), Target(first, "Twin multiple 1 upserted"))));
        text.Answer("bulk read", await api.SendAsync(HttpMethod.Get,
            "accounts?$select=name&$filter=startswith(name,'Twin multiple')&$orderby=name"));

        // A custom API without a plug-in type: called right, then with a parameter of the wrong type.
        var customApi = await api.CreateAsync("customapis", new JsonObject
        {
            ["uniquename"] = "new_TwinPing", ["name"] = "new_TwinPing", ["displayname"] = "new_TwinPing", ["bindingtype"] = 0,
            ["isfunction"] = false, ["allowedcustomprocessingsteptype"] = 0,
        });
        await api.CreateAsync("customapirequestparameters", new JsonObject
        {
            ["uniquename"] = "Count", ["name"] = "Count", ["displayname"] = "Count", ["type"] = 7, ["isoptional"] = false,
            ["CustomAPIId@odata.bind"] = $"/customapis({customApi})",
        });
        foreach (var (name, type) in new[] { ("Echo", 10), ("Total", 7), ("Flag", 0) })
            await api.CreateAsync("customapiresponseproperties", new JsonObject
            {
                ["uniquename"] = name, ["name"] = name, ["displayname"] = name, ["type"] = type,
                ["CustomAPIId@odata.bind"] = $"/customapis({customApi})",
            });
        text.Answer("custom api", await api.SendAsync(HttpMethod.Post, "new_TwinPing", new JsonObject { ["Count"] = 3 }));
        text.Answer("custom api wrong type", await api.SendAsync(HttpMethod.Post, "new_TwinPing", new JsonObject { ["Count"] = "three" }));

        // ExecuteWorkflow of an on-demand real-time workflow, then a real-time workflow whose step sets a state.
        var onDemand = await api.ApplyWorkflowAsync("""
            kind: workflow
            name: Twin on demand
            entity: account
            mode: realtime
            onDemand: true
            steps:
              - create: { entity: task, set: { subject: Twin on demand task, regardingobjectid: { record: primary } } }

            """);
        text.Answer("ExecuteWorkflow", await api.SendAsync(HttpMethod.Post, $"workflows({onDemand})/Microsoft.Dynamics.CRM.ExecuteWorkflow",
            new JsonObject { ["EntityId"] = alder }));
        text.Answer("ExecuteWorkflow task", await api.SendAsync(HttpMethod.Get,
            $"tasks?$select=subject&$filter=_regardingobjectid_value eq {alder}"));
        await api.ApplyWorkflowAsync("""
            kind: workflow
            name: Twin set state
            entity: account
            mode: realtime
            trigger:
              create: true
            steps:
              - setState: { record: primary, state: 1, status: 2 }

            """);
        var stated = await api.SendAsync(HttpMethod.Post, "accounts?$select=name,statecode,statuscode",
            new JsonObject { ["name"] = "Twin stated" }, ("Prefer", "return=representation"));
        text.Answer("set state workflow", stated);
        stated.Status.Should().Be(HttpStatusCode.Created, stated.Body);
        var statedId = Guid.Parse(JsonNode.Parse(stated.Body)!["accountid"]!.GetValue<string>());
        text.Answer("set state read", await api.SendAsync(HttpMethod.Get, $"accounts({statedId})?$select=name,statecode,statuscode"));
        await api.SendAsync(HttpMethod.Post, $"authoring/workflows/{Uri.EscapeDataString("Twin set state")}/deactivate", root: true);

        // A change page of contact, then the page of its delta link after an update and a delete.
        await api.EnableAsync("contact", definition => definition["ChangeTrackingEnabled"] = true);
        var tracked = new[] { Guid.Parse("c2c2c2c2-0000-4000-8000-0000000000a1"), Guid.Parse("c2c2c2c2-0000-4000-8000-0000000000a2") };
        foreach (var (id, i) in tracked.Select((id, i) => (id, i)))
            await api.CreateAsync("contacts", new JsonObject { ["contactid"] = id.ToString("D"), ["lastname"] = "Twin tracked " + (i + 1) });
        var page = await api.SendAsync(HttpMethod.Get, "contacts?$select=lastname", null, ("Prefer", "odata.track-changes"));
        text.Answer("change page", page);
        page.Status.Should().Be(HttpStatusCode.OK, page.Body);
        await api.SendAsync(HttpMethod.Patch, $"contacts({tracked[0]})", new JsonObject { ["lastname"] = "Twin tracked 1 changed" });
        await api.SendAsync(HttpMethod.Delete, $"contacts({tracked[1]})");
        var deltaLink = JsonNode.Parse(page.Body)!["@odata.deltaLink"]!.GetValue<string>();
        text.Answer("change page delta", await api.SendAsync(HttpMethod.Get, deltaLink));

        // Duplicates: a published rule on the account name, BulkDetectDuplicates and its job's data, RetrieveDuplicates.
        await api.EnableAsync("account", definition =>
            definition["IsDuplicateDetectionEnabled"] = new JsonObject { ["Value"] = true, ["CanBeChanged"] = true });
        var organization = JsonNode.Parse((await api.SendAsync(HttpMethod.Get, "organizations?$select=organizationid")).Body)!["value"]![0]!
            ["organizationid"]!.GetValue<string>();
        await api.SendAsync(HttpMethod.Patch, $"organizations({organization})", new JsonObject { ["isduplicatedetectionenabled"] = true });
        await api.CreateAsync("accounts", new JsonObject { ["name"] = "Twin Alder" });
        var rule = await api.CreateAsync("duplicaterules", new JsonObject
        {
            ["name"] = "Twin rule", ["baseentityname"] = "account", ["matchingentityname"] = "account",
            ["excludeinactiverecords"] = false, ["iscasesensitive"] = false,
        });
        await api.CreateAsync("duplicateruleconditions", new JsonObject
        {
            ["regardingobjectid@odata.bind"] = $"/duplicaterules({rule})", ["baseattributename"] = "name",
            ["matchingattributename"] = "name", ["operatorcode"] = 0,
        });
        var publish = await api.SendAsync(HttpMethod.Post, $"duplicaterules({rule})/Microsoft.Dynamics.CRM.PublishDuplicateRule");
        text.Answer("PublishDuplicateRule", publish);
        publish.Status.Should().Be(HttpStatusCode.OK, publish.Body);
        await RunJobAsync(app, api, Guid.Parse(JsonNode.Parse(publish.Body)!["asyncoperationid"]!.GetValue<string>()));
        var bulk = await api.SendAsync(HttpMethod.Post, "BulkDetectDuplicates", new JsonObject
        {
            ["Query"] = new JsonObject { ["@odata.type"] = "#Microsoft.Dynamics.CRM.QueryExpression", ["EntityName"] = "account" },
            ["JobName"] = "Twin job", ["SendEmailNotification"] = false, ["TemplateId"] = Guid.Empty.ToString(),
            ["ToRecipients"] = new JsonArray(), ["CCRecipients"] = new JsonArray(), ["RecurrencePattern"] = "",
            ["RecurrenceStartTime"] = "2015-07-15T05:30:00Z",
        });
        text.Answer("BulkDetectDuplicates", bulk);
        var bulkJob = JsonNode.Parse(bulk.Body)!["JobId"]!.GetValue<string>();
        text.Answer("BulkDetectDuplicates job", await api.SendAsync(HttpMethod.Get,
            $"asyncoperations({bulkJob})?$select=name,operationtype,statecode,statuscode,data"));
        var business = Uri.EscapeDataString($"{{'@odata.type':'Microsoft.Dynamics.CRM.account','accountid':'{alder}'}}");
        var paging = Uri.EscapeDataString("{'PageNumber':1,'Count':50}");
        text.Answer("RetrieveDuplicates", await api.SendAsync(HttpMethod.Get,
            $"RetrieveDuplicates(BusinessEntity=@b,MatchingEntityName='account',PagingInfo=@p)?@b={business}&@p={paging}&$select=name"));

        // An asynchronous webhook step's job row (the host's worker is off: the job stays queued).
        using (var receiver = new WebhookDeliveryTests.Receiver())
        {
            var endpoint = await api.CreateAsync("serviceendpoints", new JsonObject
            {
                ["name"] = "twin async hook", ["contract"] = ServiceEndpointSchema.WebhookContract,
                ["authtype"] = ServiceEndpointSchema.WebhookKey, ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = Secret,
            });
            var step = await api.CreateAsync("sdkmessageprocessingsteps", new JsonObject
            {
                ["name"] = "twin async hook step", ["stage"] = 40, ["mode"] = 1, ["rank"] = 1,
                ["eventhandler_serviceendpoint@odata.bind"] = $"/serviceendpoints({endpoint})",
                ["sdkmessageid@odata.bind"] = $"/sdkmessages({SdkMessageCatalog.MessageId("Update")})",
                ["sdkmessagefilterid@odata.bind"] = $"/sdkmessagefilters({SdkMessageCatalog.FilterId("Update", "account")})",
            });
            text.Answer("async webhook update", await api.SendAsync(HttpMethod.Patch, $"accounts({alder})",
                new JsonObject { ["telephone1"] = "555-0114" }));
            text.Answer("async webhook job", await api.SendAsync(HttpMethod.Get,
                $"asyncoperations?$select=operationtype,statecode,statuscode,data&$filter=_owningextensionid_value eq {step}"));
            receiver.Requests.Should().BeEmpty("the host's worker is off");
            await api.SendAsync(HttpMethod.Delete, $"sdkmessageprocessingsteps({step})");
        }

        // The plug-in assembly refusal.
        text.Answer("plug-in assembly", await api.SendAsync(HttpMethod.Post, "pluginassemblies", new JsonObject
        {
            ["name"] = "TwinAssembly", ["content"] = Convert.ToBase64String(PluginTestHelper.TestPluginBytes), ["sourcetype"] = 0,
            ["isolationmode"] = 2,
        }));

        CoreDump.AssertGolden("answers.txt", text.ToString(), TwinDirectory);
    }

    /// <summary>
    /// <c>webhook.txt</c>: for an in-process host of each mode (<c>## standard</c>, then <c>## none</c>) on a database of its own, a
    /// synchronous webhook step on Create of <c>email</c> delivering to a local receiver: the <c>x-ms-*</c> headers and the body as
    /// received; a body over the size limit (its headers and body, trimmed); a receiver answering 503 to both attempts: the Web API's
    /// fault and every log line naming the endpoint, with its level and category.
    /// </summary>
    [Fact]
    public async Task Webhook_deliveries_are_todays()
    {
        var text = new Pin();
        foreach (var mode in new[] { "standard", "none" })
        {
            text.Line("## " + mode);
            var logs = new TwinHarness.LogProvider();
            await using var app = fx.WithOwnDatabase(b =>
            {
                if (mode == "none") b.UseSetting("Sdk:Mode", "none");
                b.UseSetting("Pipeline:WebhookAllowAnyPort", "true");
                b.ConfigureLogging(l => l.AddProvider(logs));
            });
            if (mode == "none") AssertModelServices(app);
            var api = new ApiClient(app, fx.AdminObjectId);
            using var receiver = new WebhookDeliveryTests.Receiver();
            var endpoint = await api.CreateAsync("serviceendpoints", new JsonObject
            {
                ["name"] = "twin hook", ["contract"] = ServiceEndpointSchema.WebhookContract,
                ["authtype"] = ServiceEndpointSchema.WebhookKey, ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = Secret,
            });
            await api.CreateAsync("sdkmessageprocessingsteps", new JsonObject
            {
                ["name"] = "twin hook step", ["stage"] = 40, ["mode"] = 0, ["rank"] = 1,
                ["eventhandler_serviceendpoint@odata.bind"] = $"/serviceendpoints({endpoint})",
                ["sdkmessageid@odata.bind"] = $"/sdkmessages({SdkMessageCatalog.MessageId("Create")})",
                ["sdkmessagefilterid@odata.bind"] = $"/sdkmessagefilters({SdkMessageCatalog.FilterId("Create", "email")})",
            });

            foreach (var (label, description, status) in new[]
                     {
                         ("delivery", "Twin hooked", 200),
                         ("trimmed", new string('x', SizeLimit), 200),
                         ("503 twice", "Twin refused", 503),
                     })
            {
                receiver.Status = status;
                lock (logs.Entries) logs.Entries.Clear();
                while (receiver.Requests.TryDequeue(out _)) { }
                var answer = await api.SendAsync(HttpMethod.Post, "emails",
                    new JsonObject { ["subject"] = "Twin " + label, ["description"] = description });
                text.Line("### " + label);
                text.Answer("answer", answer);
                foreach (var request in receiver.Requests)
                {
                    text.Line("request " + request.Path + " " + Regex.Replace(request.Query, "code=[^&]*", "code={secret}"));
                    foreach (var (name, value) in request.Headers.Where(h => h.Key.StartsWith("x-ms-", StringComparison.OrdinalIgnoreCase))
                                 .OrderBy(h => h.Key, StringComparer.Ordinal))
                        text.Line("header " + name.ToLowerInvariant() + ": " + value);
                    text.Line("body " + request.Text);
                }
                List<(string Category, LogLevel Level, string Text)> lines;
                lock (logs.Entries) lines = [.. logs.Entries];
                foreach (var (category, level, line) in lines.Where(e => e.Text.Contains("twin hook", StringComparison.Ordinal)))
                    text.Line($"log {level} {category}: {line}");
            }
        }

        CoreDump.AssertGolden("webhook.txt", text.ToString(), TwinDirectory);
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    /// <summary>The edge and the webhook sender of <paramref name="app"/> are the model ones (S.2i3c2, Decision 2).</summary>
    private static void AssertModelServices(WebApplicationFactory<Program> app)
    {
        app.Services.GetRequiredService<IChainEdge>().Should().BeOfType<ModelChainEdge>();
        app.Services.GetRequiredService<IWebhookSender>().Should().BeOfType<ModelWebhookSender>();
    }

    private static JsonObject Target(Guid id, string name) => new()
    {
        ["@odata.type"] = "Microsoft.Dynamics.CRM.account", ["accountid"] = id.ToString("D"), ["name"] = name,
    };

    private static JsonObject Targets(params JsonObject[] targets) => new() { ["Targets"] = new JsonArray(targets) };

    /// <summary>Runs the queued job <paramref name="job"/> with a worker of the host's services, until it ends.</summary>
    private static async Task RunJobAsync(WebApplicationFactory<Program> app, ApiClient api, Guid job)
    {
        var worker = new AsyncOperationWorker(app.Services, app.Services.GetRequiredService<AsyncOperationQueue>(),
            Options.Create(new PipelineOptions { AsyncPollInterval = TimeSpan.FromMilliseconds(100) }));
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            var row = JsonNode.Parse((await api.SendAsync(HttpMethod.Get, $"asyncoperations({job})?$select=statecode,statuscode")).Body)!;
            if (row["statecode"]!.GetValue<int>() == 3)
            {
                row["statuscode"]!.GetValue<int>().Should().Be(30, "the job succeeds");
                return;
            }
            DateTime.UtcNow.Should().BeBefore(deadline, "the job should end");
            if (!await worker.RunOnceAsync(default)) await Task.Delay(50);
        }
    }

    /// <summary>An answer: its status and body text.</summary>
    private sealed record Answer(HttpStatusCode Status, string Body);

    /// <summary>The Web API of an in-process host, as the fixture's administrator.</summary>
    private sealed class ApiClient(WebApplicationFactory<Program> app, Guid adminObjectId)
    {
        private readonly HttpClient _client = app.CreateClient();

        public async Task<Answer> SendAsync(HttpMethod method, string path, JsonNode? body = null, params (string Name, string Value)[] headers) =>
            await SendAsync(method, path, body, false, headers);

        public Task<Answer> SendAsync(HttpMethod method, string path, bool root) => SendAsync(method, path, null, root);

        private async Task<Answer> SendAsync(HttpMethod method, string path, JsonNode? body, bool root, params (string Name, string Value)[] headers)
        {
            var uri = path.StartsWith("http", StringComparison.Ordinal) ? path : root ? path : Api + path;
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
                DevTokenFactory.Create(adminObjectId, _client.BaseAddress!.ToString()));
            foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await _client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            if (response.Headers.TryGetValues("OData-EntityId", out var location) && text.Length == 0) text = "OData-EntityId " + location.Single();
            return new Answer(response.StatusCode, text);
        }

        /// <summary>Creates a row of <paramref name="set"/>; its id.</summary>
        public async Task<Guid> CreateAsync(string set, JsonObject body)
        {
            var answer = await SendAsync(HttpMethod.Post, set, body);
            answer.Status.Should().Be(HttpStatusCode.NoContent, $"POST {set}: {answer.Body}");
            var url = answer.Body["OData-EntityId ".Length..];
            return Guid.Parse(url[(url.LastIndexOf('(') + 1)..^1]);
        }

        /// <summary>Applies and activates a YAML workflow through the authoring API; its id.</summary>
        public async Task<Guid> ApplyWorkflowAsync(string yaml)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "authoring/workflows/apply?dryRun=false&activate=true")
            {
                Content = new StringContent(yaml, Encoding.UTF8, "text/yaml"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
                DevTokenFactory.Create(adminObjectId, _client.BaseAddress!.ToString()));
            using var response = await _client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, text);
            var name = Regex.Match(yaml, "^name: (.*)$", RegexOptions.Multiline).Groups[1].Value.Trim();
            var rows = JsonNode.Parse((await SendAsync(HttpMethod.Get,
                $"workflows?$select=workflowid&$filter=name eq '{name}' and type eq 1")).Body)!["value"]!.AsArray();
            return Guid.Parse(rows.Single()!["workflowid"]!.GetValue<string>());
        }

        /// <summary>Changes the definition of <paramref name="table"/> with <paramref name="edit"/> and puts it back.</summary>
        public async Task EnableAsync(string table, Action<JsonObject> edit)
        {
            var path = $"EntityDefinitions(LogicalName='{table}')";
            var definition = JsonNode.Parse((await SendAsync(HttpMethod.Get, path)).Body)!.AsObject();
            edit(definition);
            var put = await SendAsync(HttpMethod.Put, path, definition);
            put.Status.Should().Be(HttpStatusCode.NoContent, put.Body);
        }
    }

    /// <summary>
    /// The text of a pin: ids but the empty one masked <c>{id:n}</c> in order of first appearance (case ignored), times <c>{time}</c>, row versions
    /// <c>{version}</c>, the in-process host's base address <c>{base}</c>, a local receiver's port <c>{port}</c>.
    /// </summary>
    private sealed class Pin
    {
        private static readonly Regex Guids = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        private static readonly Regex Times = new(@"\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?");
        private static readonly Regex ETags = new(@"W/(\\u0022|\\?"")\d+(\\u0022|\\?"")");
        private static readonly Regex JsonDates = new(@"\\?/Date\(-?\d+\)\\?/");
        private static readonly Regex Ports = new(@"127\.0\.0\.1:\d+");
        private static readonly Regex VersionNumbers = new(@"""versionnumber"":\d+");
        private static readonly Regex DeltaTokens = new(@"\$deltatoken=[^""&\\]+");
        private readonly StringBuilder _text = new();
        private readonly Dictionary<string, int> _ids = new(StringComparer.OrdinalIgnoreCase);

        public void Line(string line) => _text.Append(Mask(line)).Append('\n');

        public void Answer(string label, Answer answer) =>
            Line($"{label} | {((int)answer.Status).ToString(CultureInfo.InvariantCulture)} | {answer.Body}");

        private string Mask(string line)
        {
            line = line.Replace("http://localhost/", "{base}/", StringComparison.Ordinal);
            line = Times.Replace(line, "{time}");
            line = JsonDates.Replace(line, "{time}");
            line = Ports.Replace(line, "127.0.0.1:{port}");
            line = DeltaTokens.Replace(line, "$deltatoken={version}");
            line = VersionNumbers.Replace(line, "\"versionnumber\":{version}");
            line = ETags.Replace(line, m => "W/" + m.Groups[1].Value + "{version}" + m.Groups[2].Value);
            return Guids.Replace(line, m =>
            {
                if (m.Value == Guid.Empty.ToString("D")) return m.Value;
                if (!_ids.TryGetValue(m.Value, out var n)) _ids[m.Value] = n = _ids.Count + 1;
                return "{id:" + n.ToString(CultureInfo.InvariantCulture) + "}";
            });
        }

        public override string ToString() => _text.ToString();
    }
}
