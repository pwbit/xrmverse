using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using Xrmd.Workflows;
using S = Xrmd.Metadata.WorkflowSchema;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pins (S.2i3b1, Decision 8) of three paths of the pipeline engine, written on the code before they move: the primary entity
/// a plug-in sees at stage 10 of each kind of message, the refusals of the request checks of a custom API and of a XAML action, and the
/// answers, trace rows and log lines of the runs of a plug-in step, into <c>tests/fixtures/pipeline-engine-twin/</c>. Each case runs
/// through the SDK entry
/// (<see cref="OrganizationServiceSdk.ExecuteAsync(OrganizationService, OrganizationRequest, CancellationToken)"/>) and the model entry
/// (<see cref="OrganizationService.ExecuteAsync(Xrmd.Model.Messages.Request, CancellationToken)"/>, with the model twin of a fresh copy
/// of the same request), printed as the lines <c>sdk:</c> and <c>model:</c>. Every value is printed with its kind; every list is
/// ordered by an ordinal key; ids are masked by role (<c>{target}</c>, <c>{queue}</c>, <c>{queueitem}</c>, <c>{user}</c>,
/// <c>{email}</c>, <c>{currency}</c>, <c>{empty}</c>, else <c>{idN}</c> in first-seen order); times and durations are masked. A missing
/// file is written once and the test fails; an existing file is never rewritten. These are twin pins of our own members, not goldens of
/// a stored or wire format.
/// </summary>
[Collection("xrmd")]
public sealed class PipelineEngineTwinTests(XrmdFixture fx) : IAsyncLifetime
{
    private const string TwinDirectory = "pipeline-engine-twin";
    private const string Pipe = TestEntities.Pipe;
    private const string DumpLog = TestEntities.PipeLog2;
    private const string Plugins = "Xrmd.TestPlugins.";
    private const string Account = "account";
    private const string Contact = "contact";
    private const string Stop = "pe stop at stage 10";
    private const int PreValidation = 10;
    private const int PreOperation = 20;

    // The names of the custom APIs, actions and the custom message (the default publisher's prefix: an action's message carries it).
    private const string TypesApi = "new_peTypesApi", BoundApi = "new_peBoundApi", ManyApi = "new_peManyApi", GlobalApi = "new_peGlobalApi";
    private const string TypesAction = "new_peTypesAction", BoundAction = "new_peBoundAction", GlobalAction = "new_peGlobalAction";
    private const string CustomMessage = "new_peCustomMessage";
    private const string Required = "pe_required";

    private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");

    /// <summary>A fixed id of this class: <c>00000000-0000-4000-8000-00000e2b{n:D4}</c>.</summary>
    private static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"00000000-0000-4000-8000-00000e2b{n:D4}"));

    // The fixed rows: the Target record (pb_pipe), an account, a contact, the queue, the email, the actions.
    private static readonly Guid TargetId = Fixed(1), AccountId = Fixed(2), ContactId = Fixed(3), QueueId = Fixed(4), EmailId = Fixed(5);
    private static readonly Guid TypesActionId = Fixed(6), BoundActionId = Fixed(7), GlobalActionId = Fixed(8);
    private static readonly Guid[] ActionIds = [TypesActionId, BoundActionId, GlobalActionId];

    private OrganizationService Admin => SecurityTestHelper.ServiceFor(fx, fx.AdminObjectId);

    private Guid _assemblyId;
    private readonly Dictionary<string, Guid> _types = new(StringComparer.Ordinal);

    public async Task InitializeAsync()
    {
        await TestEntities.EnsurePipeAsync(fx.App.Services.GetRequiredService<IMetadataStore>());
        await fx.App.Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
        await CleanAsync();
        _assemblyId = await PluginTestHelper.EnsureAssemblyAsync(Admin, PluginTestHelper.TestPluginBytes);
    }

    public Task DisposeAsync() => CleanAsync();

    /// <summary>Removes what this class registers and writes: steps, types, APIs and custom messages, its actions and its rows.</summary>
    private async Task CleanAsync()
    {
        await WorkflowTestHelper.ClearAsync(fx);
        foreach (var id in ActionIds)
            await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{S.Table} WHERE {S.WorkflowId} = @id", ("@id", id));
        fx.App.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
        await PluginTestHelper.ClearAsync(fx);
        await TestSql.ExecAsync(fx.ConnectionString, $"""
            DELETE FROM data.{Pipe} WHERE pb_name LIKE 'pe %'; DELETE FROM data.{DumpLog}; DELETE FROM data.plugintracelog;
            DELETE FROM data.queueitem WHERE queueid = @queue; DELETE FROM data.queuemembership WHERE queueid = @queue;
            DELETE FROM data.queue WHERE queueid = @queue; DELETE FROM data.email WHERE activityid = @email;
            DELETE FROM data.account WHERE accountid = @account; DELETE FROM data.contact WHERE contactid = @contact;
            """, ("@queue", QueueId), ("@email", EmailId), ("@account", AccountId), ("@contact", ContactId));
        _types.Clear();
    }

    private static void AssertTwin(string name, string text) => CoreDump.AssertGolden(name, text, TwinDirectory);

    private static string Text(string? value) => value is null ? "null" : "String " + CoreDump.Quote(value);

    /// <summary>The outcome of a call: <c>ok</c>, a fault (status, code, message) or another exception (type, message).</summary>
    private static string Outcome(Exception? ex) => ex switch
    {
        null => "ok",
        XrmdFaultException fault => string.Create(CultureInfo.InvariantCulture,
            $"fault {fault.HttpStatus} 0x{fault.ErrorCode:X8} {Text(fault.Message)}"),
        _ => $"exception {ex.GetType().FullName} {Text(ex.Message)}",
    };

    /// <summary>Runs <paramref name="call"/> and returns its outcome.</summary>
    private static async Task<string> RunAsync(Func<Task> call)
    {
        try
        {
            await call();
            return Outcome(null);
        }
        catch (Exception ex)
        {
            return Outcome(ex);
        }
    }

    /// <summary>The ids of one pin, by role; any other id is numbered in first-seen order.</summary>
    private sealed class Ids
    {
        private readonly Dictionary<Guid, string> _roles = new();
        private int _next;

        public void Name(Guid id, string role) => _roles[id] = role;

        public string Mask(string text) => GuidPattern.Replace(text, m =>
        {
            var id = Guid.Parse(m.Value);
            if (id == Guid.Empty) return "{empty}";
            if (!_roles.TryGetValue(id, out var role)) _roles[id] = role = "{id" + (++_next).ToString(CultureInfo.InvariantCulture) + "}";
            return role;
        });
    }

    private async Task<Guid> TypeAsync(string plugin)
    {
        if (!_types.TryGetValue(plugin, out var id))
            _types[plugin] = id = await PluginTestHelper.RegisterTypeAsync(Admin, _assemblyId, Plugins + plugin);
        return id;
    }

    private async Task<Guid> AdminUserAsync() =>
        (Guid)(await TestSql.ScalarAsync(fx.ConnectionString, "SELECT systemuserid FROM data.systemuser WHERE azureactivedirectoryobjectid = @oid",
            ("@oid", fx.AdminObjectId)))!;

    /// <summary>
    /// Removes the steps <paramref name="steps"/> with SQL (a Delete through the pipeline would run a step of the Delete message) and
    /// drops the cached registrations.
    /// </summary>
    private async Task UnregisterAsync(IEnumerable<Guid> steps)
    {
        foreach (var step in steps)
            await TestSql.ExecAsync(fx.ConnectionString, "DELETE FROM data.sdkmessageprocessingstep WHERE sdkmessageprocessingstepid = @id",
                ("@id", step));
        fx.App.Services.GetRequiredService<StepRegistry>().Invalidate();
    }

    /// <summary>
    /// Runs <paramref name="call"/> on the host's organization service of a request scope whose caller is the administrator (the HTTP
    /// context of the scope carries its <c>oid</c> claim), so that the model entry has the host's custom API catalog.
    /// </summary>
    private async Task<string> AsAdminAsync(Func<OrganizationService, Task> call)
    {
        var accessor = fx.App.Services.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", fx.AdminObjectId.ToString())], "test")),
        };
        try
        {
            await using var scope = fx.App.Services.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<OrganizationService>();
            return await RunAsync(() => call(service));
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    // ==== (a) the primary entity =====================================================================================================

    /// <summary>
    /// Registers a <c>ContextDumpPlugin</c> step at stage 10 of <paramref name="message"/> (filtered on <paramref name="filter"/>, none
    /// when null) and a <c>ThrowPlugin</c> step after it, which stops the message there; runs <paramref name="request"/> through both
    /// entries and prints the <c>PrimaryEntityName</c> and <c>PrimaryEntityId</c> of the stage-10 dump at depth 1, or that stage 10 was
    /// not reached, with the answer.
    /// </summary>
    private async Task PrimaryAsync(StringBuilder text, Ids ids, string label, string message, string? filter, Func<OrganizationRequest> request)
    {
        var dump = await PluginTestHelper.RegisterStepAsync(Admin, await TypeAsync("ContextDumpPlugin"), message, filter, PreValidation,
            rank: 1, config: DumpLog);
        var stop = await PluginTestHelper.RegisterStepAsync(Admin, await TypeAsync("ThrowPlugin"), message, filter, PreValidation,
            rank: 2, config: "invalid:" + Stop);
        fx.App.Services.GetRequiredService<StepRegistry>().Invalidate();
        text.Append(label).Append(" (").Append(message).Append(", step filter ").Append(Text(filter)).Append(")\n");
        try
        {
            foreach (var model in new[] { false, true })
            {
                await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{DumpLog}");
                var answer = await AsAdminAsync(service => model ? service.ExecuteAsync(request().ToModel()) : service.ExecuteAsync(request()));
                var dumps = (await TestSql.RowsAsync(fx.ConnectionString, $"SELECT pb_name, pb_data FROM data.{DumpLog}"))
                    .Where(r => ((string)r[0]!).EndsWith("|10|0|1", StringComparison.Ordinal))
                    .Select(r => (string)r[1]!)
                    .Select(data => string.Join(", ", data.Split('\n')
                        .Where(l => l.StartsWith("  PrimaryEntityName: ", StringComparison.Ordinal) || l.StartsWith("  PrimaryEntityId: ", StringComparison.Ordinal))
                        .Select(l => l.Trim())))
                    .Order(StringComparer.Ordinal)
                    .ToList();
                var seen = dumps.Count == 0 ? "stage 10 not reached" : string.Join(" ; ", dumps);
                text.Append("  ").Append(model ? "model" : "sdk").Append(": ").Append(ids.Mask(seen)).Append(" | ").Append(ids.Mask(answer)).Append('\n');
            }
        }
        finally
        {
            await UnregisterAsync([dump, stop]);
        }
    }

    [Fact]
    public async Task Primary_entities_are_todays()
    {
        var ids = new Ids();
        var text = new StringBuilder();
        var admin = Admin;
        var user = await AdminUserAsync();
        var currency = (Guid)(await TestSql.ScalarAsync(fx.ConnectionString, "SELECT basecurrencyid FROM data.organization"))!;
        ids.Name(TargetId, "{target}");
        ids.Name(QueueId, "{queue}");
        ids.Name(EmailId, "{email}");
        ids.Name(user, "{user}");
        ids.Name(currency, "{currency}");

        await admin.CreateAsync(new Entity(Pipe, TargetId) { ["pb_name"] = "pe target" });
        await admin.CreateAsync(new Entity(Account, AccountId) { ["name"] = "pe account" });
        await admin.CreateAsync(new Entity("queue", QueueId)
            { ["name"] = "pe queue", ["queueviewtype"] = new OptionSetValue(0), ["queuetypecode"] = new OptionSetValue(1) });
        await admin.CreateAsync(new Entity("email", EmailId) { ["subject"] = "pe email" });
        var item = (Guid)(await admin.ExecuteAsync(new AddToQueueRequest { Target = new EntityReference("email", EmailId), DestinationQueueId = QueueId }))
            .Results["QueueItemId"];
        ids.Name(item, "{queueitem}");

        // The custom APIs (no request parameter, no main operation) and the two actions (no argument but the bound Target).
        await CustomApiTestSolution.CreateAsync(admin,
            new TestApi(BoundApi, BindingType: 1, BoundEntity: Account, AllowedStepType: 2),
            new TestApi(ManyApi, BindingType: 2, BoundEntity: Account, AllowedStepType: 2),
            new TestApi(GlobalApi, AllowedStepType: 2));
        fx.App.Services.GetRequiredService<CustomApiRegistry>().Invalidate();
        var bound = await ActivateActionAsync(BoundActionId, "pe bound action", BoundAction, Account, "");
        var global = await ActivateActionAsync(GlobalActionId, "pe global action", GlobalAction, S.NoPrimaryEntity, "");
        // A custom message with plug-in steps only.
        await TestSql.ExecAsync(fx.ConnectionString, """
            INSERT INTO data.sdkmessage (sdkmessageid, name, categoryname, isprivate, createdon, modifiedon, statecode, statuscode)
            VALUES (@message, @name, N'CustomAction', 0, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)
            """, ("@message", SdkMessageCatalog.MessageId(CustomMessage)), ("@name", CustomMessage));
        fx.App.Services.GetRequiredService<StepRegistry>().Invalidate();

        var created = Fixed(10);
        var keyed = Fixed(11);
        await PrimaryAsync(text, ids, "Create, a Target with an id", "Create", Pipe,
            () => new CreateRequest { Target = new Entity(Pipe, created) { ["pb_name"] = "pe created" } });
        await PrimaryAsync(text, ids, "Create, a Target without an id, its pb_pipeid a Guid", "Create", Pipe,
            () => new CreateRequest { Target = new Entity(Pipe) { ["pb_name"] = "pe keyed", ["pb_pipeid"] = keyed } });
        await PrimaryAsync(text, ids, "Create, a Target without an id, its pb_pipeid a String", "Create", Pipe,
            () => new CreateRequest { Target = new Entity(Pipe) { ["pb_name"] = "pe text key", ["pb_pipeid"] = keyed.ToString("D") } });
        await PrimaryAsync(text, ids, "Create, a Target with neither", "Create", Pipe,
            () => new CreateRequest { Target = new Entity(Pipe) { ["pb_name"] = "pe neither" } });
        await PrimaryAsync(text, ids, "Update", "Update", null,
            () => new UpdateRequest { Target = new Entity(Pipe, TargetId) { ["pb_name"] = "pe updated" } });
        await PrimaryAsync(text, ids, "Delete", "Delete", null, () => new DeleteRequest { Target = new EntityReference(Pipe, TargetId) });
        await PrimaryAsync(text, ids, "Retrieve", "Retrieve", null,
            () => new RetrieveRequest { Target = new EntityReference(Pipe, TargetId), ColumnSet = new ColumnSet("pb_name") });
        await PrimaryAsync(text, ids, "RetrieveMultiple, a QueryExpression", "RetrieveMultiple", null,
            () => new RetrieveMultipleRequest { Query = new QueryExpression(Pipe) { ColumnSet = new ColumnSet("pb_name") } });
        await PrimaryAsync(text, ids, "RetrieveMultiple, a QueryByAttribute", "RetrieveMultiple", null, () =>
        {
            var query = new QueryByAttribute(Pipe) { ColumnSet = new ColumnSet("pb_name") };
            query.AddAttributeValue("pb_name", "pe target");
            return new RetrieveMultipleRequest { Query = query };
        });
        await PrimaryAsync(text, ids, "RetrieveMultiple, a FetchExpression", "RetrieveMultiple", null,
            () => new RetrieveMultipleRequest { Query = new FetchExpression($"<fetch><entity name='{Pipe}'><attribute name='pb_name'/></entity></fetch>") });
        await PrimaryAsync(text, ids, "RetrieveMultiple, a malformed FetchExpression", "RetrieveMultiple", null,
            () => new RetrieveMultipleRequest { Query = new FetchExpression($"<fetch><entity name='{Pipe}'>") });
        await PrimaryAsync(text, ids, "CreateMultiple, Targets with EntityName", "CreateMultiple", Pipe,
            () => new CreateMultipleRequest { Targets = new EntityCollection([new Entity(Pipe) { ["pb_name"] = "pe bulk" }]) { EntityName = Pipe } });
        await PrimaryAsync(text, ids, "CreateMultiple, Targets without EntityName", "CreateMultiple", Pipe,
            () => new CreateMultipleRequest { Targets = new EntityCollection([new Entity(Pipe) { ["pb_name"] = "pe bulk" }]) });
        await PrimaryAsync(text, ids, "RouteTo", "RouteTo", null,
            () => new RouteToRequest { Target = new EntityReference("queue", QueueId), QueueItemId = item });
        await PrimaryAsync(text, ids, "RemoveFromQueue", "RemoveFromQueue", null, () => new RemoveFromQueueRequest { QueueItemId = item });
        await PrimaryAsync(text, ids, "PickFromQueue", "PickFromQueue", null, () => new PickFromQueueRequest { QueueItemId = item, WorkerId = user });
        await PrimaryAsync(text, ids, "ReleaseToQueue", "ReleaseToQueue", null, () => new ReleaseToQueueRequest { QueueItemId = item });
        await PrimaryAsync(text, ids, "AddPrincipalToQueue", "AddPrincipalToQueue", null,
            () => new AddPrincipalToQueueRequest { QueueId = QueueId, Principal = new Entity("systemuser", user) });
        await PrimaryAsync(text, ids, "RetrieveUserQueues", "RetrieveUserQueues", null,
            () => new RetrieveUserQueuesRequest { UserId = user, IncludePublic = true });
        await PrimaryAsync(text, ids, "RetrieveEntityChanges", "RetrieveEntityChanges", null,
            () => new RetrieveEntityChangesRequest { EntityName = Pipe, Columns = new ColumnSet("pb_name"), PageInfo = new PagingInfo { Count = 10, PageNumber = 1 } });
        await PrimaryAsync(text, ids, "ExecuteCosmosSqlQuery, its table in mixed case", "ExecuteCosmosSqlQuery", null,
            () => new OrganizationRequest("ExecuteCosmosSqlQuery") { ["EntityLogicalName"] = "Pb_Pipe", ["QueryText"] = "select * from c" });
        await PrimaryAsync(text, ids, "SendEmail", "SendEmail", null,
            () => new SendEmailRequest { EmailId = EmailId, IssueSend = false, TrackingToken = "" });
        await PrimaryAsync(text, ids, "RetrieveExchangeRate", "RetrieveExchangeRate", null,
            () => new RetrieveExchangeRateRequest { TransactionCurrencyId = currency });
        await PrimaryAsync(text, ids, "a custom API bound to a table (binding 1)", BoundApi, null,
            () => new OrganizationRequest(BoundApi) { ["Target"] = new EntityReference(Account, AccountId) });
        await PrimaryAsync(text, ids, "a custom API bound to a collection (binding 2)", ManyApi, null, () => new OrganizationRequest(ManyApi));
        await PrimaryAsync(text, ids, "an unbound custom API (binding 0)", GlobalApi, null, () => new OrganizationRequest(GlobalApi));
        await PrimaryAsync(text, ids, "a bound XAML action", bound, null,
            () => new OrganizationRequest(bound) { ["Target"] = new EntityReference(Account, AccountId) });
        await PrimaryAsync(text, ids, "an unbound XAML action", global, null, () => new OrganizationRequest(global));
        await PrimaryAsync(text, ids, "a custom message with no Target", CustomMessage, null, () => new OrganizationRequest(CustomMessage));
        // A custom message checks no parameter before stage 10: the loose reads of the Target and the Query reach the plug-in.
        await PrimaryAsync(text, ids, "a custom message, a Target reference", CustomMessage, null,
            () => new OrganizationRequest(CustomMessage) { ["Target"] = new EntityReference(Pipe, TargetId) });
        await PrimaryAsync(text, ids, "a custom message, a Target record with an id", CustomMessage, null,
            () => new OrganizationRequest(CustomMessage) { ["Target"] = new Entity(Pipe, TargetId) });
        await PrimaryAsync(text, ids, "a custom message, a Target record without an id, its pb_pipeid a Guid", CustomMessage, null,
            () => new OrganizationRequest(CustomMessage) { ["Target"] = new Entity(Pipe) { ["pb_pipeid"] = keyed } });
        await PrimaryAsync(text, ids, "a custom message, a Target record without an id, its pb_pipeid a String", CustomMessage, null,
            () => new OrganizationRequest(CustomMessage) { ["Target"] = new Entity(Pipe) { ["pb_pipeid"] = keyed.ToString("D") } });
        await PrimaryAsync(text, ids, "a custom message, a Target record with neither", CustomMessage, null,
            () => new OrganizationRequest(CustomMessage) { ["Target"] = new Entity(Pipe) });
        await PrimaryAsync(text, ids, "a custom message, a QueryExpression", CustomMessage, null,
            () => new OrganizationRequest(CustomMessage) { ["Query"] = new QueryExpression(Pipe) });
        await PrimaryAsync(text, ids, "a custom message, a QueryByAttribute", CustomMessage, null,
            () => new OrganizationRequest(CustomMessage) { ["Query"] = new QueryByAttribute(Pipe) });
        await PrimaryAsync(text, ids, "a custom message, a FetchExpression", CustomMessage, null,
            () => new OrganizationRequest(CustomMessage) { ["Query"] = new FetchExpression($"<fetch><entity name='{Pipe}'/></fetch>") });
        await PrimaryAsync(text, ids, "a custom message, a malformed FetchExpression", CustomMessage, null,
            () => new OrganizationRequest(CustomMessage) { ["Query"] = new FetchExpression($"<fetch><entity name='{Pipe}'>") });
        await PrimaryAsync(text, ids, "a custom message, a FetchExpression without an entity", CustomMessage, null,
            () => new OrganizationRequest(CustomMessage) { ["Query"] = new FetchExpression("<fetch/>") });

        AssertTwin("primary-entities.txt", text.ToString());
    }

    /// <summary>
    /// Saves and activates a XAML action (category 3) with the input <paramref name="members"/> (and a required <c>Target</c> when it
    /// is bound to <paramref name="primaryEntity"/>) and no step; returns its message.
    /// </summary>
    private async Task<string> ActivateActionAsync(Guid id, string name, string uniqueName, string primaryEntity, string members)
    {
        var target = primaryEntity == S.NoPrimaryEntity ? "" : Member("Target", "mxs:EntityReference", required: true, entity: primaryEntity, target: true);
        var xaml = $"""
            <Activity x:Class="XrmWorkflow{id:N}"
                      xmlns="http://schemas.microsoft.com/netfx/2009/xaml/activities"
                      xmlns:mxs="clr-namespace:Microsoft.Xrm.Sdk;assembly=Microsoft.Xrm.Sdk, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35"
                      xmlns:mxsw="clr-namespace:Microsoft.Xrm.Sdk.Workflow;assembly=Microsoft.Xrm.Sdk.Workflow, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35"
                      xmlns:mxswa="clr-namespace:Microsoft.Xrm.Sdk.Workflow.Activities;assembly=Microsoft.Xrm.Sdk.Workflow, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35"
                      xmlns:s="clr-namespace:System;assembly=mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089"
                      xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <x:Members>
                <x:Property Name="InputEntities" Type="InArgument(scg:IDictionary(x:String, mxs:Entity))" xmlns:scg="clr-namespace:System.Collections.Generic;assembly=mscorlib" />
                <x:Property Name="CreatedEntities" Type="InArgument(scg:IDictionary(x:String, mxs:Entity))" xmlns:scg="clr-namespace:System.Collections.Generic;assembly=mscorlib" />
            {members}{target}  </x:Members>
              <mxswa:Workflow />
            </Activity>
            """;
        var row = ActionWebApiTests.Action(name, uniqueName, xaml, primaryEntity) with { Id = id };
        await WorkflowTestHelper.ActivateAsync(fx, Admin, row);
        fx.App.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
        return (string)(await TestSql.ScalarAsync(fx.ConnectionString,
            $"SELECT m.name FROM data.{S.Table} w JOIN data.sdkmessage m ON m.sdkmessageid = w.sdkmessageid WHERE w.{S.WorkflowId} = @id",
            ("@id", id)))!;
    }

    /// <summary>An input argument of a XAML action.</summary>
    private static string Member(string name, string type, bool required, string? entity = null, bool target = false) => $"""
            <x:Property Name="{name}" Type="InArgument({type})">
              <x:Property.Attributes>
                <mxsw:ArgumentRequiredAttribute Value="{(required ? "True" : "False")}" />
                <mxsw:ArgumentTargetAttribute Value="{(target ? "True" : "False")}" />
                <mxsw:ArgumentDirectionAttribute Value="Input" />
                <mxsw:ArgumentEntityAttribute Value="{entity}" />
              </x:Property.Attributes>
            </x:Property>

        """;

    // ==== (b) the custom API and action request checks ===============================================================================

    /// <summary>The SDK samples of pin (b), each a fresh value per call.</summary>
    private static readonly (string Label, Func<object> Value)[] Samples =
    [
        ("bool", () => true),
        ("DateTime", () => new DateTime(2026, 12, 20, 8, 30, 0, DateTimeKind.Utc)),
        ("decimal", () => 12.5m),
        ("Entity account", () => new Entity(Account, AccountId)),
        ("Entity contact", () => new Entity(Contact, ContactId)),
        ("EntityCollection of accounts", () => new EntityCollection([new Entity(Account, AccountId)]) { EntityName = Account }),
        ("EntityCollection of an account and a contact", () => new EntityCollection([new Entity(Account, AccountId), new Entity(Contact, ContactId)])),
        ("EntityReference account", () => new EntityReference(Account, AccountId)),
        ("EntityReference contact", () => new EntityReference(Contact, ContactId)),
        ("double", () => 2.25d),
        ("int", () => 7),
        ("long", () => 8L),
        ("Money", () => new Money(9.5m)),
        ("OptionSetValue", () => new OptionSetValue(3)),
        ("OptionSetValueCollection", () => new OptionSetValueCollection { new OptionSetValue(1), new OptionSetValue(2) }),
        ("EntityReferenceCollection", () => new EntityReferenceCollection { new EntityReference(Account, AccountId) }),
        ("string", () => "pe text"),
        ("string[]", () => new[] { "pe a", "pe b" }),
        ("Guid", () => Fixed(30)),
    ];

    /// <summary>The XAML type of each custom API type an action argument may have (no StringArray, no BigInt: none is accepted).</summary>
    private static readonly (int Type, string Xaml)[] ActionTypes =
    [
        (0, "x:Boolean"), (1, "s:DateTime"), (2, "x:Decimal"), (3, "mxs:Entity"), (4, "mxs:EntityCollection"), (5, "mxs:EntityReference"),
        (6, "x:Double"), (7, "x:Int32"), (8, "mxs:Money"), (9, "mxs:OptionSetValue"), (10, "x:String"), (12, "s:Guid"),
    ];

    private static bool IsRecordType(int type) => type is 3 or 4 or 5;

    private static string Parameter(int type) => "pe_p" + type.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Runs the request <paramref name="request"/> builds through both entries, printing under <paramref name="label"/> the kind of
    /// <paramref name="probe"/> (when given) as each entry sends it and the outcome.
    /// </summary>
    private async Task RequestAsync(StringBuilder text, Ids ids, string label, Func<OrganizationRequest> request, string? probe)
    {
        text.Append("  ").Append(label).Append('\n');
        foreach (var model in new[] { false, true })
        {
            string answer, kind = "";
            if (model)
            {
                var twin = request().ToModel();
                if (probe is not null) kind = (twin.Parameters.TryGetValue(probe, out var v) && v is not null ? v.GetType().Name : "null") + " | ";
                answer = await AsAdminAsync(service => service.ExecuteAsync(twin));
            }
            else
            {
                var sdk = request();
                if (probe is not null) kind = (sdk.Parameters.TryGetValue(probe, out var v) && v is not null ? v.GetType().Name : "null") + " | ";
                answer = await AsAdminAsync(service => service.ExecuteAsync(sdk));
            }
            text.Append("    ").Append(model ? "model" : "sdk").Append(": ").Append(kind).Append(ids.Mask(answer)).Append('\n');
        }
    }

    /// <summary>Pin (b) for one message: every parameter with every sample, then the request-level cases.</summary>
    private async Task ChecksAsync(StringBuilder text, Ids ids, string message, IEnumerable<int> types)
    {
        OrganizationRequest Base(bool target = true, bool required = true)
        {
            var request = new OrganizationRequest(message);
            if (target) request["Target"] = new EntityReference(Account, AccountId);
            if (required) request[Required] = "pe required";
            return request;
        }

        text.Append("# ").Append(message).Append('\n');
        foreach (var type in types)
        {
            var name = Parameter(type);
            text.Append(name).Append(" (CustomApiType ").Append(((CustomApiType)type).ToString())
                .Append(IsRecordType(type) ? ", of account" : "").Append(")\n");
            foreach (var (label, value) in Samples)
                await RequestAsync(text, ids, label, () =>
                {
                    var request = Base();
                    request[name] = value();
                    return request;
                }, name);
        }

        text.Append("the request\n");
        await RequestAsync(text, ids, "only the required parameter and the Target", () => Base(), null);
        await RequestAsync(text, ids, "no Target", () => Base(target: false), null);
        await RequestAsync(text, ids, "a Target of contact", () =>
        {
            var request = Base();
            request["Target"] = new EntityReference(Contact, ContactId);
            return request;
        }, null);
        await RequestAsync(text, ids, "a Target that is a record", () =>
        {
            var request = Base();
            request["Target"] = new Entity(Account, AccountId);
            return request;
        }, null);
        await RequestAsync(text, ids, "no pe_required", () => Base(required: false), null);
        await RequestAsync(text, ids, "two unknown parameters, pe_zz then pe_aa", () =>
        {
            var request = Base();
            request["pe_zz"] = "pe z";
            request["pe_aa"] = "pe a";
            return request;
        }, null);
        await RequestAsync(text, ids, "a tag", () =>
        {
            var request = Base();
            request["tag"] = "pe tag";
            return request;
        }, null);
    }

    [Fact]
    public async Task Custom_api_and_action_requests_are_todays()
    {
        var ids = new Ids();
        ids.Name(AccountId, "{target}");
        var admin = Admin;
        await admin.CreateAsync(new Entity(Account, AccountId) { ["name"] = "pe account" });

        var requests = Enumerable.Range(0, 13)
            .Select(t => (Parameter(t), t, true, IsRecordType(t) ? Account : null))
            .Append((Required, 10, false, (string?)null))
            .ToArray();
        await CustomApiTestSolution.CreateAsync(admin, new TestApi(TypesApi, BindingType: 1, BoundEntity: Account, Requests: requests));
        fx.App.Services.GetRequiredService<CustomApiRegistry>().Invalidate();
        var members = string.Concat(ActionTypes.Select(a => Member(Parameter(a.Type), a.Xaml, required: false, entity: IsRecordType(a.Type) ? Account : null)))
            + Member(Required, "x:String", required: true);
        var action = await ActivateActionAsync(TypesActionId, "pe types action", TypesAction, Account, members);

        var text = new StringBuilder();
        await ChecksAsync(text, ids, TypesApi, Enumerable.Range(0, 13));
        text.Append('\n');
        await ChecksAsync(text, ids, action, ActionTypes.Select(a => a.Type));
        AssertTwin("custom-api-requests.txt", text.ToString());
    }

    // ==== (c) the plug-in step runs ==================================================================================================

    /// <summary>The executor's log lines (its category is <see cref="PipelineExecutor"/>).</summary>
    private sealed class ListLogger : ILogger<PipelineExecutor>
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    /// <summary>
    /// The administrator's organization service as <see cref="TestServices.NewOrganizationService"/> builds it, its executor logging into
    /// <paramref name="logger"/>.
    /// </summary>
    private OrganizationService LoggedService(ILogger<PipelineExecutor> logger)
    {
        var sp = fx.App.Services;
        GitCallerScope.BeginRequest();
        var (ops, executor) = TestServices.NewCore(sp, logger: logger);
        var factory = sp.GetRequiredService<IDbConnectionFactory>();
        var importer = TestServices.NewImporter(sp, ops, executor);
        return new OrganizationService(factory,
            new CallerResolver(factory, new TestServices.StubUser(fx.AdminObjectId), sp.GetRequiredService<SecurityCache>()), ops, executor,
            sp.GetRequiredService<MetadataOperations>(), importer, TestServices.NewExporter(sp),
            sp.GetRequiredService<AuditMessages>(), sp.GetRequiredService<FieldSecurity>(), sp.GetRequiredService<AutoNumberMessages>(),
            TestServices.NewUninstaller(sp, ops, importer), TestServices.NewPromoter(sp, ops, importer), sp.GetRequiredService<AccessMessages>());
    }

    [Fact]
    public async Task Plugin_step_runs_are_todays()
    {
        var ids = new Ids();
        var user = await AdminUserAsync();
        ids.Name(user, "{user}");
        var runAs = await SecurityTestHelper.CreateUserAsync(fx, await SecurityTestHelper.RootBusinessUnitAsync(fx), Guid.NewGuid());
        ids.Name(runAs, "{runas}");
        var setting = Convert.ToInt32(await TestSql.ScalarAsync(fx.ConnectionString, "SELECT plugintracelogsetting FROM data.organization"),
            CultureInfo.InvariantCulture);

        // A type the assembly lacks, added with SQL (registration refuses it).
        var missing = Guid.NewGuid();
        await TestSql.ExecAsync(fx.ConnectionString,
            "INSERT INTO data.plugintype (plugintypeid, typename, name, pluginassemblyid) VALUES (@id, @type, @type, @assembly)",
            ("@id", missing), ("@type", Plugins + "PeMissingPlugin"), ("@assembly", _assemblyId));
        var steps = new (string Label, Func<Task<Guid>> Type, string? Config, Guid? RunAs)[]
        {
            ("a plug-in that traces and succeeds", () => TypeAsync("ThrowPlugin"), "sleep:0", null),
            ("a plug-in that throws InvalidPluginExecutionException", () => TypeAsync("ThrowPlugin"), "invalid:pe invalid", null),
            ("a plug-in that throws another exception", () => TypeAsync("ThrowPlugin"), "crash:pe crash", null),
            ("a type the assembly lacks", () => Task.FromResult(missing), null, null),
            ("a plug-in whose dependency is not deployed", () => TypeAsync("MissingDependencyPlugin"), null, null),
            ("an impersonating step", () => TypeAsync("ThrowPlugin"), "sleep:0", runAs),
        };

        var text = new StringBuilder();
        try
        {
            foreach (var (traceSetting, settingName) in new[] { (2, "All"), (1, "Exception") })
            {
                await TestSql.ExecAsync(fx.ConnectionString, $"UPDATE data.organization SET plugintracelogsetting = {traceSetting}");
                text.Append("# plug-in trace setting ").Append(settingName).Append(" (Int32 ").Append(traceSetting.ToString(CultureInfo.InvariantCulture)).Append(")\n");
                foreach (var (label, type, config, impersonating) in steps)
                {
                    var step = await PluginTestHelper.RegisterStepAsync(Admin, await type(), "Create", Pipe, PreOperation, config: config,
                        impersonatingUserId: impersonating);
                    ids.Name(step, "{step}");
                    fx.App.Services.GetRequiredService<StepRegistry>().Invalidate();
                    text.Append(label).Append(" (config ").Append(Text(config)).Append(")\n");
                    try
                    {
                        foreach (var model in new[] { false, true })
                        {
                            await TestSql.ExecAsync(fx.ConnectionString, "DELETE FROM data.plugintracelog");
                            var logger = new ListLogger();
                            var service = LoggedService(logger);
                            var request = new CreateRequest { Target = new Entity(Pipe) { ["pb_name"] = "pe step run" } };
                            var answer = await RunAsync(() => model ? service.ExecuteAsync(request.ToModel()) : service.ExecuteAsync(request));
                            text.Append("  ").Append(model ? "model" : "sdk").Append(": ").Append(ids.Mask(answer)).Append('\n');
                            await TracesAsync(text, ids);
                            List<(LogLevel Level, string Text)> entries;
                            lock (logger.Entries) entries = [.. logger.Entries];
                            if (entries.Count == 0) text.Append("    log: none\n");
                            foreach (var (level, line) in entries)
                                text.Append("    log: ").Append(typeof(PipelineExecutor).FullName).Append(' ').Append(level.ToString())
                                    .Append(' ').Append(ids.Mask(Text(line))).Append('\n');
                            await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{Pipe} WHERE pb_name = 'pe step run'");
                        }
                    }
                    finally
                    {
                        await UnregisterAsync([step]);
                    }
                }
            }
        }
        finally
        {
            await TestSql.ExecAsync(fx.ConnectionString, $"UPDATE data.organization SET plugintracelogsetting = {setting.ToString(CultureInfo.InvariantCulture)}");
            await TestSql.ExecAsync(fx.ConnectionString, "DELETE FROM data.systemuser WHERE systemuserid = @id", ("@id", runAs));
        }

        AssertTwin("plugin-step-runs.txt", text.ToString());
    }

    /// <summary>Every <c>plugintracelog</c> row, ordered by its type name, trace text and details; times and durations masked.</summary>
    private async Task TracesAsync(StringBuilder text, Ids ids)
    {
        var rows = await TestSql.RowsAsync(fx.ConnectionString, """
            SELECT typename, messagename, primaryentity, mode, depth, operationtype, messageblock, exceptiondetails, createdby, pluginstepid,
                performanceexecutionstarttime, performanceexecutionduration
            FROM data.plugintracelog
            """);
        if (rows.Count == 0) text.Append("    trace: none\n");
        static string? Str(object? v) => v is null or DBNull ? null : Convert.ToString(v, CultureInfo.InvariantCulture);
        static string I(object? v) => v is null or DBNull ? "null" : "Int32 " + Convert.ToInt32(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        static string G(object? v) => v is null or DBNull ? "null" : "Guid " + ((Guid)v).ToString("D");
        foreach (var row in rows.OrderBy(r => Str(r[0]), StringComparer.Ordinal).ThenBy(r => Str(r[6]), StringComparer.Ordinal)
                     .ThenBy(r => Str(r[7]), StringComparer.Ordinal))
        {
            var details = Str(row[7]);
            var firstLine = details?.Split('\n')[0].TrimEnd('\r');
            text.Append("    trace: typename ").Append(Text(Str(row[0]))).Append(", messagename ").Append(Text(Str(row[1])))
                .Append(", primaryentity ").Append(Text(Str(row[2]))).Append(", mode ").Append(I(row[3])).Append(", depth ").Append(I(row[4]))
                .Append(", operationtype ").Append(I(row[5])).Append(", createdby ").Append(ids.Mask(G(row[8])))
                .Append(", pluginstepid ").Append(ids.Mask(G(row[9])))
                .Append(", performanceexecutionstarttime ").Append(row[10] is null or DBNull ? "null" : "DateTime {time}")
                .Append(", performanceexecutionduration ").Append(row[11] is null or DBNull ? "null" : "Int32 {duration}")
                .Append('\n');
            text.Append("      messageblock ").Append(ids.Mask(Text(Str(row[6])))).Append('\n');
            text.Append("      exceptiondetails, first line ").Append(ids.Mask(Text(firstLine))).Append('\n');
        }
    }
}
