using Xrmd.Abstractions.Storage;
using System.Data.Common;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Solution;
using Xrmd.TestSupport;
using Xrmd.Workflows;
using S = Xrmd.Metadata.WorkflowSchema;

namespace Xrmd.Integration.Tests;

/// <summary>
/// Activated processes for the tests of the "xrmd" collection (plan 2.14, Task 5). From Task 5 on, an activated real-time process
/// runs on every matching write: every test class that activates one must call <see cref="ClearAsync"/> at start and in
/// DisposeAsync, so that none fires in a later class.
/// </summary>
public static class WorkflowTestHelper
{
    /// <summary>
    /// Deactivates every activated definition through the real path (a public SetState as the administrator, so the activation
    /// deletes its activation row and clears <c>activeworkflowid</c>, ruling W4), then invalidates the registry.
    /// </summary>
    public static async Task ClearAsync(XrmdFixture fx)
    {
        var activated = new List<Guid>();
        await using (var conn = await TestProvider.OpenAsync(fx.ConnectionString))
        {
            await using var cmd = TestSql.Command(conn, $"SELECT [{S.WorkflowId}] FROM data.[{S.Table}] WHERE [{S.TypeColumn}] = {(int)S.Type.Definition} AND statecode = {S.ActivatedState}");
            await using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync()) activated.Add(rd.GetGuid(0));
        }
        var admin = SecurityTestHelper.ServiceFor(fx, fx.AdminObjectId);
        foreach (var id in activated) await DeactivateAsync(admin, id);
        fx.App.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
    }

    /// <summary>Saves <paramref name="row"/> (and its triggers) through the <see cref="WorkflowStore"/>, as the solution import does.</summary>
    public static async Task<WorkflowRow> SaveAsync(XrmdFixture fx, WorkflowRow row, params Entity[] triggers)
    {
        await using var scope = fx.App.Services.CreateAsyncScope();
        await using var conn = await TestProvider.OpenAsync(fx.ConnectionString);
        await scope.ServiceProvider.GetRequiredService<WorkflowStore>().SaveAsync(new DataSession(conn, null), row, [.. triggers.Select(t => t.ToModel())], default);
        return row;
    }

    /// <summary>Saves <paramref name="row"/> and activates it with a public SetState as <paramref name="service"/>.</summary>
    public static async Task<WorkflowRow> ActivateAsync(XrmdFixture fx, OrganizationService service, WorkflowRow row, params Entity[] triggers)
    {
        await SaveAsync(fx, row, triggers);
        await SetStateAsync(service, row.Id, S.ActivatedState, S.ActivatedStatus);
        return row;
    }

    /// <summary>Deactivates the definition with a public SetState.</summary>
    public static Task DeactivateAsync(OrganizationService service, Guid id) => SetStateAsync(service, id, S.DraftState, S.DraftStatus);

    public static Task SetStateAsync(OrganizationService service, Guid id, int state, int status) =>
        service.ExecuteAsync(new SetStateRequest
        {
            EntityMoniker = new EntityReference(S.Table, id), State = new OptionSetValue(state), Status = new OptionSetValue(status),
        });

    /// <summary>A Draft definition of <paramref name="xaml"/>: category 0, real-time, organization scope, with an unique name.</summary>
    public static WorkflowRow Realtime(string name, string xaml, string primaryEntity, int category = 0) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Category = category,
        Mode = 1,
        Type = 1,
        Scope = 4,
        PrimaryEntity = primaryEntity,
        Xaml = xaml,
    };

    /// <summary>The XAML of the parity export file <c>real/{file}.xaml</c> (byte for byte).</summary>
    public static string Real(string file) => WorkflowFixtures.Xaml("real/" + file);

    /// <summary>
    /// <paramref name="xaml"/> without the top-level step (a child of <c>mxswa:Workflow</c>) whose <c>DisplayName</c> starts with
    /// <paramref name="displayName"/>: a real file with one of its steps taken out (the others are unchanged).
    /// </summary>
    public static string Without(string xaml, string displayName)
    {
        var doc = XDocument.Parse(xaml, LoadOptions.PreserveWhitespace);
        var workflow = doc.Descendants().First(e => e.Name.LocalName == "Workflow");
        var step = workflow.Elements().Single(e => ((string?)e.Attribute("DisplayName"))?.StartsWith(displayName, StringComparison.Ordinal) == true);
        step.Remove();
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary><paramref name="xaml"/> with <paramref name="original"/>, which must occur, replaced.</summary>
    public static string Replace(string xaml, string original, string replacement) =>
        xaml.Contains(original, StringComparison.Ordinal)
            ? xaml.Replace(original, replacement, StringComparison.Ordinal)
            : throw new ArgumentException($"The XAML does not contain '{original}'.", nameof(original));

    /// <summary><paramref name="xaml"/> with every match of <paramref name="pattern"/> removed (the pattern must match).</summary>
    public static string Remove(string xaml, string pattern) =>
        Regex.IsMatch(xaml, pattern) ? Regex.Replace(xaml, pattern, "") : throw new ArgumentException($"No match for '{pattern}'.", nameof(pattern));
}

/// <summary>
/// The effects of the 2.14 parity scenario through the Web API of a real host (plan 2.14, Task 9; plan 2.21, Task 8, A20; S.2r1, Decision 4),
/// for both ways its five processes get into the organization: the export <c>xrmdWfTest_1_0_0_2.zip</c> imported unmodified, or the
/// YAML twins (<c>tests/fixtures/workflows/yaml</c>) applied with <c>xrmd workflow apply</c>. Each assertion runs <c>setup</c>, which
/// must leave the processes it shows activated, then the scenario, and deactivates those processes at the end. The twins keep the
/// export's process ids, so both paths are checked against the same rows. <c>api</c> is an <see cref="HttpClient"/> whose base address
/// is the host and which sends the administrator's bearer token. The expected effects are read from the exported XAML and written as
/// literals; they were not recorded on Dataverse (2.14 checklist step 2 stays open).
/// </summary>
public static class WorkflowParityAssertions
{
    public static readonly Guid Child = Guid.Parse("0fe1b782-e5de-f111-84e8-002248872b66");
    public static readonly Guid OnCreate = Guid.Parse("3e1f0307-d8de-f111-84e8-002248872b66");
    public static readonly Guid OnUpdate = Guid.Parse("bc9a625b-e4de-f111-84e8-002248872b66");
    public static readonly Guid Rule = Guid.Parse("216fa344-e5de-f111-84e8-002248872b66");
    public static readonly Guid Recalculate = Guid.Parse("9df696a1-e6de-f111-84e8-002248872b66");

    /// <summary>The five processes of the export, in the order they can be created (Child before OnCreate, which starts it).</summary>
    public static readonly Guid[] All = [Child, OnCreate, OnUpdate, Rule, Recalculate];

    /// <summary>The currency of the exporting organization that OnUpdate's email names (lookup literal "Euro").</summary>
    public static readonly Guid Currency = Guid.Parse("692363f0-a3da-f111-84e8-3833c5c48caf");

    private const string Orders = "xrmv_orders";
    private const string LookupLogicalName = "@Microsoft.Dynamics.CRM.lookuplogicalname";

    /// <summary>The parity export's bytes.</summary>
    public static byte[] Zip() =>
        File.ReadAllBytes(Path.Combine(System.AppContext.BaseDirectory, "fixtures", "solutions", "RealExports", "xrmdWfTest_1_0_0_2.zip"));

    /// <summary>
    /// The parity export without its processes: no <c>Workflow</c> element, no XAML file and no root component of type 29. Importing it
    /// gives the organization the export's <c>xrmv_order</c> table, its publisher <c>xrmv</c> and the solution <c>xrmdWfTest</c>.
    /// </summary>
    public static byte[] ZipWithoutProcesses()
    {
        var (solution, customizations, files) = SolutionZip.Read(Zip());
        customizations.Root!.Element("Workflows")!.RemoveNodes();
        solution.Descendants("RootComponent").Where(c => (string?)c.Attribute("type") == "29").ToList().ForEach(c => c.Remove());
        var kept = files.Where(f => !f.Key.StartsWith("Workflows/", StringComparison.OrdinalIgnoreCase)
                                    && !f.Key.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(f => f.Key, f => f.Value);
        return SolutionZip.Write(solution, customizations, kept);
    }

    /// <summary>
    /// Deletes every process of the export left in the organization (deactivated first): the imported processes and the authored
    /// twins share their ids, so each setup starts without them and the order of the tests does not matter.
    /// </summary>
    public static async Task DeleteProcessesAsync(HttpClient api)
    {
        foreach (var id in Enumerable.Reverse(All))
        {
            var row = (await RowsAsync(api, $"workflows?$select=statecode&$filter=workflowid eq {id}")).SingleOrDefault();
            if (row is null) continue;
            if (row["statecode"]!.GetValue<int>() == S.ActivatedState) await SetStateAsync(api, id, S.DraftState, S.DraftStatus);
            (await SendAsync(api, HttpMethod.Delete, $"workflows({id})")).Dispose();
        }
    }

    /// <summary>
    /// Deletes the export's processes (<see cref="DeleteProcessesAsync"/>), imports the parity export through the Web API's
    /// <c>ImportSolution</c>, then activates <paramref name="processes"/> in order.
    /// </summary>
    public static Func<Task> Imported(HttpClient api, params Guid[] processes) => async () =>
    {
        await DeleteProcessesAsync(api);
        await ImportSolutionAsync(api, Zip());
        foreach (var id in processes) await SetStateAsync(api, id, S.ActivatedState, S.ActivatedStatus);
    };

    /// <summary><c>ImportSolution</c> of <paramref name="zip"/> through the Web API.</summary>
    public static async Task ImportSolutionAsync(HttpClient api, byte[] zip) =>
        (await SendAsync(api, HttpMethod.Post, "ImportSolution", new JsonObject
        {
            ["CustomizationFile"] = Convert.ToBase64String(zip), ["ImportJobId"] = Guid.NewGuid().ToString(),
        })).Dispose();

    /// <summary>Sets the state and status of the process <paramref name="id"/> with a PATCH of <c>statecode</c> and <c>statuscode</c>.</summary>
    public static async Task SetStateAsync(HttpClient api, Guid id, int state, int status) =>
        (await SendAsync(api, HttpMethod.Patch, $"workflows({id})", new JsonObject { ["statecode"] = state, ["statuscode"] = status })).Dispose();

    /// <summary>Runs <paramref name="setup"/> and <paramref name="body"/>, then deactivates those of <paramref name="processes"/> left activated (in reverse order).</summary>
    private static async Task WithAsync(HttpClient api, Func<Task> setup, Guid[] processes, Func<Task> body)
    {
        try
        {
            await setup();
            foreach (var id in processes)
                (await GetAsync(api, $"workflows({id})?$select=statecode"))["statecode"]!.GetValue<int>()
                    .Should().Be(S.ActivatedState, "the setup activates process {0}", id);
            await body();
        }
        finally
        {
            foreach (var id in Enumerable.Reverse(processes))
                if ((await RowsAsync(api, $"workflows?$select=statecode&$filter=workflowid eq {id} and statecode eq {S.ActivatedState}")).Count != 0)
                    await SetStateAsync(api, id, S.DraftState, S.DraftStatus);
        }
    }

    /// <summary>Polls through the Web API (30 s at most) until <paramref name="read"/> returns a value.</summary>
    private static async Task<T> EventuallyAsync<T>(Func<Task<T?>> read, string what) where T : class
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            if (await read() is { } value) return value;
            DateTime.UtcNow.Should().BeBefore(deadline, what);
            await Task.Delay(200);
        }
    }

    /// <summary>OnCreate (real-time) creates its task in the Create and starts Child, whose only step stops it as Canceled.</summary>
    public static Task RealtimeCreatesTaskAsync(HttpClient api, Func<Task> setup)
    {
        var run = Guid.NewGuid().ToString("N")[..8];
        // Child first: OnCreate's child workflow step needs it activated (W12).
        return WithAsync(api, setup, [Child, OnCreate], async () =>
        {
            var order = await CreateAsync(api, Orders, new JsonObject { ["xrmv_name"] = "Parity order " + run });

            // OnCreate's CreateStep1 ran in the Create (real-time, stage 40): subject "TEST", regarding the order, priority 1.
            var task = (await RowsAsync(api,
                    $"tasks?$select=subject,_regardingobjectid_value,prioritycode,isworkflowcreated&$filter=_regardingobjectid_value eq {order}"))
                .Should().ContainSingle("the real-time workflow created the task in the request").Subject;
            task["subject"]!.GetValue<string>().Should().Be("TEST");
            Reference(task, "regardingobjectid").Should().Be(new EntityReference(TestEntities.Order, order));
            task["prioritycode"]!.GetValue<int>().Should().Be(1);
            task["isworkflowcreated"]!.GetValue<bool>().Should().BeTrue();

            // ChildWorkflowStep2 queued Child (children run in the background, W12), whose only step stops it as Canceled: 3/32.
            // The job's regardingobjectid is an id column of the Web API here, not a lookup (no _regardingobjectid_value).
            var job = await EventuallyAsync(async () => (await RowsAsync(api,
                    $"asyncoperations?$select=operationtype,statecode,statuscode,_workflowactivationid_value&$filter=regardingobjectid eq {order}"))
                .SingleOrDefault(j => j["statecode"]!.GetValue<int>() == 3), "the child workflow's job should end");
            (job["operationtype"]!.GetValue<int>(), job["statuscode"]!.GetValue<int>()).Should().Be((10, 32));
        });
    }

    /// <summary>
    /// OnUpdate (background) waits until the amount is above 100, then sends its email. The email names a currency of the exporting
    /// organization: a currency of that id is made to exist before <paramref name="setup"/> runs, as an administrator would
    /// (WorkflowParityTests shows the explicit failure without it); it and the emails naming it are deleted at the end (M3).
    /// </summary>
    public static async Task BackgroundWaitsThenSendsEmailAsync(HttpClient api, Func<Task> setup)
    {
        var run = Guid.NewGuid().ToString("N")[..8];
        await DeleteCurrencyAsync(api); // left by an interrupted earlier run
        await CreateAsync(api, "transactioncurrencies", new JsonObject
        {
            ["transactioncurrencyid"] = Currency.ToString(), ["currencyname"] = "Euro of the exporting org", ["isocurrencycode"] = "XTS",
            ["currencysymbol"] = "X", ["currencyprecision"] = 2, ["exchangerate"] = 1m, ["currencytype"] = 1,
        });

        try
        {
            await WithAsync(api, setup, [OnUpdate], async () =>
            {
                var contact = await CreateAsync(api, "contacts", new JsonObject { ["lastname"] = "Parity " + run, ["emailaddress1"] = $"parity.{run}@example.com" });
                var account = await CreateAsync(api, "accounts", new JsonObject
                {
                    ["name"] = "Parity " + run, ["primarycontactid@odata.bind"] = $"/contacts({contact})",
                });
                var order = await CreateAsync(api, Orders, new JsonObject
                {
                    ["xrmv_name"] = "Parity order " + run, ["xrmv_amount"] = 50m, ["xrmv_accountid@odata.bind"] = $"/accounts({account})",
                });

                // OnUpdate triggers on xrmv_status; WaitStep1 waits until xrmv_amount > 100 (no timeout): 1/10.
                (await SendAsync(api, HttpMethod.Patch, $"{Orders}({order})", new JsonObject { ["xrmv_status"] = 128830001 })).Dispose();
                var waiting = await EventuallyAsync(async () => (await RowsAsync(api,
                        $"asyncoperations?$select=statecode,statuscode&$filter=regardingobjectid eq {order}"))
                    .SingleOrDefault(j => j["statecode"]!.GetValue<int>() == 1), "the job should wait");
                waiting["statuscode"]!.GetValue<int>().Should().Be(10);
                var emails = "emails?$select=_regardingobjectid_value,correlatedsubjectchanged,deliveryprioritycode,directioncode," +
                             "followemailuserpreference,isduplicatesenderunresolved,notifications,prioritycode,_transactioncurrencyid_value,statecode,statuscode" +
                             $"&$filter=_regardingobjectid_value eq {order}&$expand=email_activity_parties($select=participationtypemask,_partyid_value)";
                (await RowsAsync(api, emails)).Should().BeEmpty("the job waits");

                (await SendAsync(api, HttpMethod.Patch, $"{Orders}({order})", new JsonObject { ["xrmv_amount"] = 150m })).Dispose();

                // SendEmailStep3, with the values its XAML sets. A background step commits each request on its own, so the email
                // can be read as a Draft between its Create and its SendEmail: wait until it has left Draft (status 1). The EmailSend
                // job SendEmail queues (plan 4.1b) may already have run and failed it (the sender's mailbox is not approved): 0/8.
                var email = await EventuallyAsync(async () => (await RowsAsync(api, emails))
                    .SingleOrDefault(e => e["statuscode"]!.GetValue<int>() != 1), "the email should be sent");
                var to = email["email_activity_parties"]!.AsArray().Select(p => p!.AsObject()).Where(p => p["participationtypemask"]!.GetValue<int>() == 2);
                Reference(to.Should().ContainSingle().Which, "partyid").Should().Be(new EntityReference("contact", contact));
                Reference(email, "regardingobjectid").Id.Should().Be(order);
                email["correlatedsubjectchanged"]!.GetValue<bool>().Should().BeFalse();
                email["deliveryprioritycode"]!.GetValue<int>().Should().Be(1);
                email["directioncode"]!.GetValue<bool>().Should().BeTrue();
                email["followemailuserpreference"]!.GetValue<bool>().Should().BeFalse();
                email["isduplicatesenderunresolved"]!.GetValue<bool>().Should().BeFalse();
                email["notifications"]!.GetValue<int>().Should().Be(0);
                email["prioritycode"]!.GetValue<int>().Should().Be(1);
                Reference(email, "transactioncurrencyid").Id.Should().Be(Currency);
                (email["statecode"]!.GetValue<int>(), email["statuscode"]!.GetValue<int>())
                    .Should().BeOneOf([(1, 6), (0, 8)], "sent with IssueSend: Pending Send, then Failed once the EmailSend job ran (plan 4.1b)");
            });
        }
        finally
        {
            await DeleteCurrencyAsync(api);
        }
        (await RowsAsync(api, "transactioncurrencies?$select=transactioncurrencyid&$filter=isocurrencycode eq 'XTS'"))
            .Should().BeEmpty("the test leaves no currency behind");
    }

    /// <summary>Deletes the emails naming the exporting organization's currency, then that currency, if it exists.</summary>
    private static async Task DeleteCurrencyAsync(HttpClient api)
    {
        foreach (var email in await RowsAsync(api, $"emails?$select=activityid&$filter=_transactioncurrencyid_value eq {Currency}"))
            (await SendAsync(api, HttpMethod.Delete, $"emails({email["activityid"]!.GetValue<string>()})")).Dispose();
        if ((await RowsAsync(api, $"transactioncurrencies?$select=transactioncurrencyid&$filter=transactioncurrencyid eq {Currency}")).Count != 0)
            (await SendAsync(api, HttpMethod.Delete, $"transactioncurrencies({Currency})")).Dispose();
    }

    /// <summary>The business rule sets the status of an order without amount and refuses one with an amount, on Create and on Update.</summary>
    public static Task BusinessRuleSetsAndRefusesAsync(HttpClient api, Func<Task> setup)
    {
        var run = Guid.NewGuid().ToString("N")[..8];
        return WithAsync(api, setup, [Rule], async () =>
        {
            // ConditionStep1: xrmv_amount is empty → SetAttributeValue xrmv_status = 128830001.
            var order = await CreateAsync(api, Orders, new JsonObject { ["xrmv_name"] = "Parity rule " + run });
            (await GetAsync(api, $"{Orders}({order})?$select=xrmv_status"))["xrmv_status"]!.GetValue<int>().Should().Be(128830001);

            // Otherwise (ConditionBranchStep3, condition True): SetMessage "fdsfds" on xrmv_status, on Create and on Update.
            var create = () => CreateAsync(api, Orders, new JsonObject { ["xrmv_name"] = "Parity refused " + run, ["xrmv_amount"] = 5m });
            var created = (await create.Should().ThrowAsync<WebApiFaultException>()).Which;
            (created.Code, created.Message).Should().Be((ErrorCodes.ISVAborted, "fdsfds"));
            var update = () => SendAsync(api, HttpMethod.Patch, $"{Orders}({order})", new JsonObject { ["xrmv_amount"] = 5m });
            var updated = (await update.Should().ThrowAsync<WebApiFaultException>()).Which;
            (updated.Code, updated.Message).Should().Be((ErrorCodes.ISVAborted, "fdsfds"));
            (await GetAsync(api, $"{Orders}({order})?$select=xrmv_amount"))["xrmv_amount"].Should().BeNull("the refused update was rolled back");
        });
    }

    /// <summary>The action <c>xrmv_Recalculate</c> adds its input to the amount and returns the total; a negative input cancels it.</summary>
    public static Task ActionReturnsTotalAsync(HttpClient api, Func<Task> setup)
    {
        var run = Guid.NewGuid().ToString("N")[..8];
        return WithAsync(api, setup, [Recalculate], async () =>
        {
            var order = await CreateAsync(api, Orders, new JsonObject { ["xrmv_name"] = "Parity action " + run, ["xrmv_amount"] = 10m });
            // The action is bound to xrmv_order: the record of the URL is its Target.
            var action = $"{Orders}({order})/Microsoft.Dynamics.CRM.xrmv_Recalculate";
            async Task<decimal> AmountAsync() => (await GetAsync(api, $"{Orders}({order})?$select=xrmv_amount"))["xrmv_amount"]!.GetValue<decimal>();

            // UpdateStep1: xrmv_amount = xrmv_amount + Increment; AssignOutputArgumentStep2: Total = xrmv_amount (after the update).
            using (var response = await SendAsync(api, HttpMethod.Post, action, new JsonObject { ["Increment"] = 2.5m }))
                JsonNode.Parse(await response.Content.ReadAsStringAsync())!["Total"]!.GetValue<decimal>().Should().Be(12.5m);
            (await AmountAsync()).Should().Be(12.5m);

            // ConditionStep3: Increment < 0 → StopWorkflowStep5, Canceled: the call fails and its update is rolled back (W11, W19).
            var negative = () => SendAsync(api, HttpMethod.Post, action, new JsonObject { ["Increment"] = -1m });
            (await negative.Should().ThrowAsync<WebApiFaultException>()).Which.Code.Should().Be(ErrorCodes.ISVAborted);
            (await AmountAsync()).Should().Be(12.5m);

            // Increment is a required input of type Decimal: missing or of another type → 0x80040203 (W14).
            var missing = () => SendAsync(api, HttpMethod.Post, action, new JsonObject());
            (await missing.Should().ThrowAsync<WebApiFaultException>()).Which.Code.Should().Be(ErrorCodes.InvalidArgument);
        });
    }

    /// <summary>The lookup <paramref name="lookup"/> of <paramref name="row"/> (<c>_{lookup}_value</c> and its logical name annotation).</summary>
    private static EntityReference Reference(JsonObject row, string lookup) =>
        new(row[$"_{lookup}_value{LookupLogicalName}"]!.GetValue<string>(), Guid.Parse(row[$"_{lookup}_value"]!.GetValue<string>()));

    /// <summary>POSTs <paramref name="body"/> to the entity set <paramref name="set"/>; the id of the created record.</summary>
    private static async Task<Guid> CreateAsync(HttpClient api, string set, JsonObject body)
    {
        using var response = await SendAsync(api, HttpMethod.Post, set, body);
        var location = response.Headers.GetValues("OData-EntityId").Single();
        return Guid.Parse(location[(location.LastIndexOf('(') + 1)..^1]);
    }

    private static async Task<JsonObject> GetAsync(HttpClient api, string path)
    {
        using var response = await SendAsync(api, HttpMethod.Get, path);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
    }

    private static async Task<List<JsonObject>> RowsAsync(HttpClient api, string path) =>
        (await GetAsync(api, path))["value"]!.AsArray().Select(r => r!.AsObject()).ToList();

    /// <summary>
    /// Sends one request to <c>api/data/v9.2/{path}</c> with every annotation; an answer that is not 2xx throws
    /// <see cref="WebApiFaultException"/> (an error with a <c>0x…</c> code) or <see cref="InvalidOperationException"/>.
    /// </summary>
    private static async Task<HttpResponseMessage> SendAsync(HttpClient api, HttpMethod method, string path, JsonObject? body = null)
    {
        using var message = new HttpRequestMessage(method, "api/data/v9.2/" + path);
        if (body is not null) message.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        message.Headers.Add("Prefer", "odata.include-annotations=\"*\"");
        var response = await api.SendAsync(message);
        if (response.IsSuccessStatusCode) return response;
        using (response) throw await WebApiFaultException.FromAsync(response, method, path);
    }
}
