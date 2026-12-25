using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using FluentAssertions;
using Xrmd.Metadata;
using Xunit.Abstractions;
using Receiver = Xrmd.Integration.Tests.WebhookDeliveryTests.Receiver;

namespace Xrmd.Integration.Tests.SdkFree;

/// <summary>
/// S.3, Decision 3: webhooks (service endpoints of contract 8) in an organization on the xrmverse SDK, in the process of a published
/// host with an empty SDK folder (<see cref="SdkFreeExtensionHost"/>). They register over the Web API and the CLI, run synchronously
/// and through the async worker with the three auth types and an image, and fail as documented: a failed synchronous delivery fails
/// the request and rolls it back, a failed asynchronous one ends its job failed. Every other contract and a solution that carries a
/// webhook are refused explicitly and write nothing.
/// </summary>
[Collection("xrmd")]
public sealed class SdkFreeExtensionTests(XrmdFixture fx, SdkFreeExtensionHost hosts, ITestOutputHelper output)
    : IClassFixture<SdkFreeExtensionHost>, IAsyncLifetime
{
    private const string Api = TourContext.Api;
    private const int Sync = 0;
    private const int Async = 1;
    private static readonly TimeSpan JobDeadline = TimeSpan.FromSeconds(60);

    private readonly List<Receiver> _receivers = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        foreach (var receiver in _receivers) receiver.Dispose();
        _receivers.SelectMany(r => r.Errors).Should().BeEmpty("the receivers handled every request");
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Webhook_key_step_delivers_the_remote_execution_context()
    {
        var ctx = await hosts.StartedAsync(fx, output);
        var run = Suffix(ctx);
        var receiver = NewReceiver();
        var endpoint = await EndpointAsync(ctx, "key hook " + run, receiver, authtype: 4, authvalue: "k-" + run);
        Guid? step = null;
        try
        {
            step = await StepAsync(ctx, "key hook step " + run, endpoint, "Create", "account", Sync);

            var account = await ctx.CreateAsync("accounts", new JsonObject { ["name"] = "Key hook " + run });

            var request = receiver.Requests.Should().ContainSingle("one Create was delivered").Which;
            request.Query.Should().Contain("code=k-" + run);
            request.Headers["x-ms-dynamics-entity-name"].Should().Be("account");
            request.Headers["x-ms-dynamics-request-name"].Should().Be("Create");
            request.Headers["x-ms-dynamics-organization"].Should().Be(XrmdFixture.OrgName);
            var body = request.Body;
            body.GetProperty("MessageName").GetString().Should().Be("Create");
            body.GetProperty("PrimaryEntityName").GetString().Should().Be("account");
            body.GetProperty("PrimaryEntityId").GetGuid().Should().Be(account);
            body.GetProperty("Stage").GetInt32().Should().Be(40);
            body.GetProperty("Mode").GetInt32().Should().Be(0);
            var target = body.GetProperty("InputParameters")[0];
            target.GetProperty("key").GetString().Should().Be("Target");
            target.GetProperty("value").GetProperty("__type").GetString().Should().Be("Entity:http://schemas.microsoft.com/xrm/2011/Contracts");
            body.EnumerateObject().Select(p => p.Name).Should().Equal(PinnedBodyProperties(),
                "the body has the properties, in the order, of the pinned delivery of an organization on the xrmverse SDK");
        }
        finally
        {
            await DeleteAsync(ctx, step, endpoint);
        }
        AssertHostClean(ctx);
    }

    [Fact]
    public async Task Query_string_async_step_with_a_post_image_delivers_after_commit()
    {
        var ctx = await hosts.StartedAsync(fx, output);
        var run = Suffix(ctx);
        var receiver = NewReceiver();
        // The receiver holds each request until the update has answered: a delivery the update waited for would end in the
        // webhook timeout instead of a 204.
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.OnRequest = () => answered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var account = await ctx.CreateAsync("accounts", new JsonObject { ["name"] = "Query hook " + run });
        var endpoint = await EndpointAsync(ctx, "query hook " + run, receiver, authtype: 6,
            authvalue: $"<settings><setting name=\"token\" value=\"{run}\" /></settings>");
        Guid? step = null;
        try
        {
            step = await StepAsync(ctx, "query hook step " + run, endpoint, "Update", "account", Async, filteringAttributes: "name");
            await ctx.CreateAsync("sdkmessageprocessingstepimages", new JsonObject
            {
                ["name"] = "post", ["entityalias"] = "post", ["imagetype"] = 1, ["messagepropertyname"] = "Target", ["attributes"] = "name",
                ["sdkmessageprocessingstepid@odata.bind"] = $"/sdkmessageprocessingsteps({step})",
            });
            var renamed = "Query hook renamed " + run;

            var (status, text, _) = await ctx.SendAsync(HttpMethod.Patch, Api + $"accounts({account})", new JsonObject { ["name"] = renamed }.ToJsonString());

            status.Should().Be(HttpStatusCode.NoContent, text);
            var queued = await RowsAsync(ctx, $"asyncoperations?$filter=_owningextensionid_value eq {step}&$select=statecode");
            queued.Should().ContainSingle("the update queued one job").Which!["statecode"]!.GetValue<int>()
                .Should().NotBe(3, "the delivery runs after the update has answered");
            answered.SetResult();
            var job = await FinishedJobAsync(ctx, step.Value);
            ((int)job["statecode"]!).Should().Be(3, job.ToJsonString());
            ((int)job["statuscode"]!).Should().Be(30, job.ToJsonString());
            var request = receiver.Requests.Should().ContainSingle("one Update was delivered").Which;
            request.Query.Should().Contain("token=" + run);
            request.Body.GetProperty("Mode").GetInt32().Should().Be(1);
            request.Body.GetProperty("MessageName").GetString().Should().Be("Update");
            var image = request.Body.GetProperty("PostEntityImages")[0];
            image.GetProperty("key").GetString().Should().Be("post");
            image.GetProperty("value").GetRawText().Should().Contain(renamed);
        }
        finally
        {
            answered.TrySetResult();
            await DeleteAsync(ctx, step, endpoint);
        }
        AssertHostClean(ctx);
    }

    [Fact]
    public async Task Failed_sync_delivery_fails_the_request_and_rolls_back()
    {
        var ctx = await hosts.StartedAsync(fx, output);
        var run = Suffix(ctx);
        var receiver = NewReceiver();
        receiver.Status = 409;
        var name = "header hook " + run;
        var endpoint = await EndpointAsync(ctx, name, receiver, authtype: 5,
            authvalue: $"<settings><setting name=\"x-hook-token\" value=\"{run}\" /></settings>");
        Guid? step = null;
        try
        {
            step = await StepAsync(ctx, "header hook step " + run, endpoint, "Create", "account", Sync);
            var account = "Header hook " + run;

            var (status, text, _) = await ctx.SendAsync(HttpMethod.Post, Api + "accounts", new JsonObject { ["name"] = account }.ToJsonString());

            status.Should().Be(HttpStatusCode.InternalServerError, text);
            var error = JsonNode.Parse(text)!["error"]!;
            error["code"]!.GetValue<string>().Should().Be("0x80050201");
            error["message"]!.GetValue<string>().Should().Be($"Endpoint unavailable: webhook '{name}' returned 409 Conflict.");
            receiver.Requests.Should().NotBeEmpty("the step posted to the receiver");
            (await RowsAsync(ctx, $"accounts?$select=name&$filter=name eq '{account}'")).Should().BeEmpty("the create was rolled back");
        }
        finally
        {
            await DeleteAsync(ctx, step, endpoint);
        }
        AssertHostClean(ctx);
    }

    [Fact]
    public async Task Failed_async_delivery_ends_the_job_failed()
    {
        var ctx = await hosts.StartedAsync(fx, output);
        var run = Suffix(ctx);
        var receiver = NewReceiver();
        receiver.Status = 500;
        var endpoint = await EndpointAsync(ctx, "failing hook " + run, receiver, authtype: 4, authvalue: "k-" + run);
        Guid? step = null;
        try
        {
            step = await StepAsync(ctx, "failing hook step " + run, endpoint, "Create", "account", Async);
            var account = await ctx.CreateAsync("accounts", new JsonObject { ["name"] = "Failing hook " + run });

            var job = await FinishedJobAsync(ctx, step.Value);

            ((int)job["statecode"]!).Should().Be(3, job.ToJsonString());
            ((int)job["statuscode"]!).Should().Be(31, job.ToJsonString());
            (job["message"]?.GetValue<string>()).Should().NotBeNull(job.ToJsonString())
                .And.Contain("returned 500 Internal Server Error", job.ToJsonString());
            receiver.Requests.Should().NotBeEmpty("the job posted to the receiver");
            (await RowsAsync(ctx, $"accounts?$select=accountid&$filter=accountid eq {account}")).Should().ContainSingle("the account was committed");
        }
        finally
        {
            await DeleteAsync(ctx, step, endpoint);
        }
        AssertHostClean(ctx);
    }

    [Theory]
    [InlineData(1, "OneWay")]
    [InlineData(2, "Queue")]
    [InlineData(3, "Rest")]
    [InlineData(4, "TwoWay")]
    [InlineData(5, "Topic")]
    [InlineData(6, "Queue (Persistent)")]
    [InlineData(7, "Event Hub")]
    [InlineData(9, "Event Grid")]
    [InlineData(10, "Managed Data Lake")]
    [InlineData(11, "Container Storage")]
    public async Task Other_service_endpoint_contracts_are_refused(int contract, string label)
    {
        var ctx = await hosts.StartedAsync(fx, output);
        var name = $"contract {contract} endpoint {Suffix(ctx)}";

        var (status, text, _) = await ctx.SendAsync(HttpMethod.Post, Api + "serviceendpoints", new JsonObject
        {
            ["name"] = name, ["contract"] = contract, ["authtype"] = 2, ["url"] = "https://hooks.example.invalid/contract" + contract,
        }.ToJsonString());

        status.Should().Be(HttpStatusCode.BadRequest, text);
        var error = JsonNode.Parse(text)!["error"]!;
        error["code"]!.GetValue<string>().Should().Be("0x80040203");
        error["message"]!.GetValue<string>().Should()
            .Be($"Service endpoint '{name}': contract {contract} ({label}) is not supported; xrmverse delivers webhooks (contract 8) only.");
        (await RowsAsync(ctx, $"serviceendpoints?$select=name&$filter=name eq '{name}'")).Should().BeEmpty("a refused endpoint is not stored");
        AssertHostClean(ctx);
    }

    [Fact]
    public async Task Solution_with_a_webhook_is_refused()
    {
        var ctx = await hosts.StartedAsync(fx, output);
        var file = WithServiceEndpoint(ManagedTestSolution.Build(ManagedTestSolution.Other), "solution hook " + Suffix(ctx));

        var (status, text, _) = await ctx.SendAsync(HttpMethod.Post, Api + "ImportSolution",
            $$"""{ "CustomizationFile": "{{Convert.ToBase64String(file)}}", "ImportJobId": "{{Guid.NewGuid()}}", "OverwriteUnmanagedCustomizations": true, "PublishWorkflows": false }""");

        status.Should().Be(HttpStatusCode.BadRequest, text);
        JsonNode.Parse(text)!["error"]!["message"]!.GetValue<string>().Should().Be(ServiceEndpointSchema.NotInSolution);
        (await RowsAsync(ctx, $"solutions?$select=uniquename&$filter=uniquename eq '{ManagedTestSolution.Other.Name}'"))
            .Should().BeEmpty("a refused solution is not stored");
        AssertHostClean(ctx);
    }

    [Fact]
    public async Task Cli_registers_a_webhook_and_its_step()
    {
        var ctx = await hosts.StartedAsync(fx, output);
        var run = Suffix(ctx);
        var receiver = NewReceiver();
        var name = "cli hook " + run;
        var deleted = false;
        try
        {
            var login = await ctx.RunCliAsync("auth", "login", "--url", ctx.BaseUrl, "--mode", "dev", "--object-id", ctx.AdminObjectId.ToString());
            login.Code.Should().Be(0, login.Output + login.Error);
            var create = await ctx.RunCliAsync("webhook", "create", "--name", name, "--url", receiver.Url, "--auth", "key", "--value", "k-" + run);
            create.Code.Should().Be(0, create.Output + create.Error);
            var add = await ctx.RunCliAsync("plugin", "step", "add", "--webhook", name, "--message", "Create", "--entity", "contact", "--stage", "40");
            add.Code.Should().Be(0, add.Output + add.Error);

            await ctx.CreateAsync("contacts", new JsonObject { ["lastname"] = "Cli hook " + run });

            var request = receiver.Requests.Should().ContainSingle("one Create of a contact was delivered").Which;
            request.Query.Should().Contain("code=k-" + run);
            request.Headers["x-ms-dynamics-entity-name"].Should().Be("contact");

            var delete = await ctx.RunCliAsync("webhook", "delete", name, "--yes");
            delete.Code.Should().Be(0, delete.Output + delete.Error);
            deleted = true;
            (await RowsAsync(ctx, $"serviceendpoints?$select=name&$filter=name eq '{name}'")).Should().BeEmpty("the webhook was deleted");
        }
        finally
        {
            if (!deleted)
            {
                // The webhook, its steps and their images go with the endpoint.
                foreach (var row in await RowsAsync(ctx, $"serviceendpoints?$select=serviceendpointid&$filter=name eq '{name}'"))
                    await ctx.SendAsync(HttpMethod.Delete, Api + $"serviceendpoints({row!["serviceendpointid"]!.GetValue<Guid>()})");
            }
        }
        AssertHostClean(ctx);
    }

    [Fact]
    public async Task Cli_registers_a_native_plugin_that_runs_in_process()
    {
        var ctx = await hosts.StartedAsync(fx, output);
        var run = Suffix(ctx);
        try
        {
            var register = await RegisterNativeAsync(ctx);
            register.Output.Should().Contain(NativeNs + "StampDescription", register.Output + register.Error);
            var add = await ctx.RunCliAsync("plugin", "step", "add", "--type", NativeNs + "StampDescription", "--message", "Create",
                "--entity", "account", "--stage", "20", "--config", "cli");
            add.Code.Should().Be(0, add.Output + add.Error);

            var account = await ctx.CreateAsync("accounts", new JsonObject { ["name"] = "Native cli " + run });

            (await ctx.ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, Api + $"accounts({account})?$select=accountnumber"))!["accountnumber"]!
                .GetValue<string>().Should().Be("native cli");
        }
        finally
        {
            await DeleteNativeAsync(ctx);
        }
        AssertHostClean(ctx);
    }

    [Fact]
    public async Task Native_async_step_runs_on_the_worker()
    {
        var ctx = await hosts.StartedAsync(fx, output);
        var run = Suffix(ctx);
        try
        {
            await RegisterNativeAsync(ctx);
            var add = await ctx.RunCliAsync("plugin", "step", "add", "--type", NativeNs + "UpdatesAfterCommit", "--message", "Create",
                "--entity", "account", "--stage", "40", "--mode", "async");
            add.Code.Should().Be(0, add.Output + add.Error);
            var step = (await RowsAsync(ctx, $"sdkmessageprocessingsteps?$select=sdkmessageprocessingstepid&$filter=_plugintypeid_value eq {await NativeTypeAsync(ctx, "UpdatesAfterCommit")}"))
                .Should().ContainSingle().Which!["sdkmessageprocessingstepid"]!.GetValue<Guid>();

            var account = await ctx.CreateAsync("accounts", new JsonObject { ["name"] = "Native async " + run });

            var job = await FinishedJobAsync(ctx, step);
            ((int)job["statecode"]!).Should().Be(3, job.ToJsonString());
            ((int)job["statuscode"]!).Should().Be(30, job.ToJsonString());
            (await ctx.ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, Api + $"accounts({account})?$select=accountnumber"))!["accountnumber"]!
                .GetValue<string>().Should().Be("async native");
        }
        finally
        {
            await DeleteNativeAsync(ctx);
        }
        AssertHostClean(ctx);
    }

    [Fact]
    public async Task Native_plugin_exception_is_the_documented_fault()
    {
        var ctx = await hosts.StartedAsync(fx, output);
        var run = Suffix(ctx);
        try
        {
            await RegisterNativeAsync(ctx);
            var add = await ctx.RunCliAsync("plugin", "step", "add", "--type", NativeNs + "Refuses", "--message", "Create",
                "--entity", "account", "--stage", "20", "--config", run);
            add.Code.Should().Be(0, add.Output + add.Error);
            var name = "Native refused " + run;

            var (status, text, _) = await ctx.SendAsync(HttpMethod.Post, Api + "accounts", new JsonObject { ["name"] = name }.ToJsonString());

            status.Should().Be(HttpStatusCode.BadRequest, text);
            var error = JsonNode.Parse(text)!["error"]!;
            error["code"]!.GetValue<string>().Should().Be("0x80040265");
            error["message"]!.GetValue<string>().Should().Be("refused: " + run);
            (await RowsAsync(ctx, $"accounts?$select=accountid&$filter=name eq '{name}'")).Should().BeEmpty("the create was rolled back");
        }
        finally
        {
            await DeleteNativeAsync(ctx);
        }
        AssertHostClean(ctx);
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------------

    private static string Suffix(TourContext ctx) => ctx.Run + Guid.NewGuid().ToString("N")[..6];

    private const string NativeNs = "Xrmd.TestPlugins.Native.";
    private const string NativeAssembly = "Xrmd.TestPlugins.Native";

    /// <summary>Logs the CLI in and registers <c>Xrmd.TestPlugins.Native.dll</c> of the test folder with <c>xrmd plugin register</c>.</summary>
    private static async Task<(int Code, string Output, string Error)> RegisterNativeAsync(TourContext ctx)
    {
        var login = await ctx.RunCliAsync("auth", "login", "--url", ctx.BaseUrl, "--mode", "dev", "--object-id", ctx.AdminObjectId.ToString());
        login.Code.Should().Be(0, login.Output + login.Error);
        var register = await ctx.RunCliAsync("plugin", "register", Path.Combine(AppContext.BaseDirectory, NativeAssembly + ".dll"),
            "--output", "json");
        register.Code.Should().Be(0, register.Output + register.Error);
        return (register.Code, register.Output, register.Error);
    }

    /// <summary>The id of the registered native type <paramref name="type"/> (its name without the namespace).</summary>
    private static async Task<Guid> NativeTypeAsync(TourContext ctx, string type) =>
        (await RowsAsync(ctx, $"plugintypes?$select=plugintypeid&$filter=typename eq '{NativeNs + type}'"))
        .Should().ContainSingle().Which!["plugintypeid"]!.GetValue<Guid>();

    /// <summary>Deletes the steps, the types and the assembly <c>Xrmd.TestPlugins.Native</c> (when registered).</summary>
    private static async Task DeleteNativeAsync(TourContext ctx)
    {
        foreach (var assembly in await RowsAsync(ctx, $"pluginassemblies?$select=pluginassemblyid&$filter=name eq '{NativeAssembly}'"))
        {
            var assemblyId = assembly!["pluginassemblyid"]!.GetValue<Guid>();
            foreach (var type in await RowsAsync(ctx, $"plugintypes?$select=plugintypeid&$filter=_pluginassemblyid_value eq {assemblyId}"))
            {
                var typeId = type!["plugintypeid"]!.GetValue<Guid>();
                foreach (var step in await RowsAsync(ctx, $"sdkmessageprocessingsteps?$select=sdkmessageprocessingstepid&$filter=_plugintypeid_value eq {typeId}"))
                    await ctx.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Delete,
                        Api + $"sdkmessageprocessingsteps({step!["sdkmessageprocessingstepid"]!.GetValue<Guid>()})");
                await ctx.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Delete, Api + $"plugintypes({typeId})");
            }
            await ctx.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Delete, Api + $"pluginassemblies({assemblyId})");
        }
    }

    private Receiver NewReceiver()
    {
        var receiver = new Receiver();
        _receivers.Add(receiver);
        return receiver;
    }

    private static Task<Guid> EndpointAsync(TourContext ctx, string name, Receiver receiver, int authtype, string authvalue) =>
        ctx.CreateAsync("serviceendpoints", new JsonObject
        {
            ["name"] = name, ["contract"] = 8, ["authtype"] = authtype, ["url"] = receiver.Url, ["authvalue"] = authvalue,
        });

    private static Task<Guid> StepAsync(TourContext ctx, string name, Guid endpoint, string message, string entity, int mode,
        string? filteringAttributes = null)
    {
        var step = new JsonObject
        {
            ["name"] = name, ["stage"] = 40, ["mode"] = mode, ["rank"] = 1,
            ["eventhandler_serviceendpoint@odata.bind"] = $"/serviceendpoints({endpoint})",
            ["sdkmessageid@odata.bind"] = $"/sdkmessages({SdkMessageCatalog.MessageId(message)})",
            ["sdkmessagefilterid@odata.bind"] = $"/sdkmessagefilters({SdkMessageCatalog.FilterId(message, entity)})",
        };
        if (filteringAttributes is not null) step["filteringattributes"] = filteringAttributes;
        return ctx.CreateAsync("sdkmessageprocessingsteps", step);
    }

    /// <summary>Deletes the step (when created) and the endpoint, so later operations do not call a receiver that is gone.</summary>
    private static async Task DeleteAsync(TourContext ctx, Guid? step, Guid endpoint)
    {
        if (step is { } id) await ctx.SendAsync(HttpMethod.Delete, Api + $"sdkmessageprocessingsteps({id})");
        await ctx.SendAsync(HttpMethod.Delete, Api + $"serviceendpoints({endpoint})");
    }

    private static async Task<JsonArray> RowsAsync(TourContext ctx, string query) =>
        (await ctx.ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, Api + query))!["value"]!.AsArray();

    /// <summary>The job of <paramref name="step"/> once it is completed (statecode 3), polled for at most a minute.</summary>
    private static async Task<JsonNode> FinishedJobAsync(TourContext ctx, Guid step)
    {
        var deadline = DateTime.UtcNow + JobDeadline;
        var query = $"asyncoperations?$select=statecode,statuscode,message&$filter=_owningextensionid_value eq {step}";
        while (true)
        {
            var jobs = await RowsAsync(ctx, query);
            if (jobs.Count > 0 && (int)jobs[0]!["statecode"]! == 3)
            {
                jobs.Should().ContainSingle("the step queued one job");
                return jobs[0]!;
            }
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"The job of step {step} did not complete within {JobDeadline.TotalSeconds} s: {jobs.ToJsonString()}");
            await Task.Delay(250);
        }
    }

    /// <summary>The top-level property names of the first delivered body of an organization on the xrmverse SDK in the services twin's pin.</summary>
    private static IReadOnlyList<string> PinnedBodyProperties()
    {
        var lines = File.ReadAllLines(Path.Combine(PublishedApps.RepositoryRoot, "tests", "fixtures", "sdk-free-services-twin", "webhook.txt"));
        var none = Array.IndexOf(lines, "## none");
        none.Should().BeGreaterThan(0, "the pin has the half of an organization on the xrmverse SDK");
        var delivery = Array.IndexOf(lines, "### delivery", none);
        delivery.Should().BeGreaterThan(none, "that half has a delivery");
        var body = lines.Skip(delivery).First(l => l.StartsWith("body ", StringComparison.Ordinal));
        using var document = JsonDocument.Parse(body["body ".Length..]);
        return document.RootElement.EnumerateObject().Select(p => p.Name).ToList();
    }

    /// <summary>The solution file <paramref name="solution"/> with a <c>ServiceEndpoints</c> element at the root of its customizations.</summary>
    private static byte[] WithServiceEndpoint(byte[] solution, string name)
    {
        using var stream = new MemoryStream();
        stream.Write(solution);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = zip.GetEntry("customizations.xml")!;
            XDocument document;
            using (var read = entry.Open()) document = XDocument.Load(read);
            document.Root!.Add(new XElement("ServiceEndpoints", new XElement("ServiceEndpoint",
                new XAttribute("ServiceEndpointId", Guid.NewGuid().ToString("B")), new XAttribute("Name", name))));
            entry.Delete();
            using var write = zip.CreateEntry("customizations.xml", CompressionLevel.Optimal).Open();
            document.Save(write);
        }
        return stream.ToArray();
    }

    private static void AssertHostClean(TourContext ctx) =>
        ctx.Host.Output.Should().NotContain("sdk-free:").And.NotContain("Unable to resolve service");
}
