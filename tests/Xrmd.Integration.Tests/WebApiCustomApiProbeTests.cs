using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using Xrmd.Workflows;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using S = Xrmd.Metadata.WorkflowSchema;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c3b: the probes of the Web API's custom API operations (<see cref="Xrmd.WebApi.CustomApiEndpoints"/> and
/// <see cref="Xrmd.WebApi.CustomApiJson"/>: a global action or function <c>POST {name}</c>, <c>GET {name}(…)</c>, an entity-bound or
/// collection-bound one <c>POST</c> or <c>GET {set}({id})/Microsoft.Dynamics.CRM.{name}</c> and <c>{set}/Microsoft.Dynamics.CRM.{name}</c>,
/// and an activated XAML action called the same way), written on the code before those routes send their requests through the
/// organization service's model door; the later tasks keep them green with the goldens unchanged. Each probe writes, per case, the
/// request (method, path, the headers that matter, the body) and the answer (status, the headers the route sets, the body), then what
/// the case reads behind it (the context dumps of a step, the webhook bodies, the queued jobs, the rows), to its own file under
/// <c>tests/fixtures/webapi-customapi-golden/</c> (<see cref="CoreDump.AssertGolden"/>: written once, never rewritten). Every test runs on
/// the shared organization with APIs of its own (<c>xt_f6c3b_{role}</c>, created through the SDK as the administrator with
/// <see cref="CustomApiTestSolution.CreateAsync"/>) and activated actions of its own (<c>new_f6c3b…</c>); every API, action, row, job,
/// step, plug-in type, service endpoint, user and role a probe makes has a fixed id (or is read back by the id the server gave it) and is
/// removed by its id.
/// </summary>
[Collection("xrmd")]
public sealed class WebApiCustomApiProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "webapi-customapi-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Ns = "Microsoft.Dynamics.CRM";
    private const string Echo = "Xrmd.TestPlugins.CustomApiEchoPlugin";
    internal const string DumpType = "Xrmd.TestPlugins.ContextDumpPlugin", BridgeType = "Xrmd.TestPlugins.BridgeProbePlugin";
    internal const string Elastic = "new_crgelastic", ElasticId = Elastic + "id";
    internal const string Order = TestEntities.Order, OrderId = Order + "id";

    /// <summary>The execute privilege of <see cref="Privileged"/>.</summary>
    internal const string ApiPrivilege = "prvReadContact";

    // ==== the APIs ==================================================================================================================

    /// <summary>One request parameter of each of the thirteen types, by name and type (as <c>CustomApiWebApiTests</c> declares them).</summary>
    internal static readonly (string Name, int Type)[] AllTypes =
    [
        ("Bool", 0), ("Date", 1), ("Dec", 2), ("Ent", 3), ("Ents", 4), ("Ref", 5), ("Flt", 6), ("Int", 7), ("Cash", 8), ("Pick", 9),
        ("Text", 10), ("Texts", 11), ("Id", 12),
    ];

    private static readonly (string, int, bool, string?)[] TextIn = [("Text", 10, false, null)];
    private static readonly (string, int)[] TextOut = [("TextOut", 10), ("Context", 10)];

    /// <summary>A global action: <c>Text</c> (String, required) in, <c>TextOut</c> and <c>Context</c> out.</summary>
    internal static readonly TestApi Global = new("xt_f6c3b_global", AllowedStepType: 2, PluginTypeName: Echo, Requests: TextIn, Responses: TextOut);

    internal static readonly TestApi GlobalGet = Global with { UniqueName = "xt_f6c3b_globalget", IsFunction = true };

    /// <summary>An action bound to one <c>account</c>.</summary>
    internal static readonly TestApi Bound = Global with { UniqueName = "xt_f6c3b_bound", BindingType = 1, BoundEntity = "account" };

    internal static readonly TestApi BoundGet = Bound with { UniqueName = "xt_f6c3b_boundget", IsFunction = true };

    /// <summary>An action bound to one <c>new_crgelastic</c> row.</summary>
    internal static readonly TestApi ElasticBound = Global with { UniqueName = "xt_f6c3b_elastic", BindingType = 1, BoundEntity = Elastic };

    internal static readonly TestApi ElasticGet = ElasticBound with { UniqueName = "xt_f6c3b_elasticget", IsFunction = true };

    /// <summary>An action bound to the <c>account</c> collection.</summary>
    internal static readonly TestApi Many = Global with { UniqueName = "xt_f6c3b_many", BindingType = 2, BoundEntity = "account" };

    internal static readonly TestApi ManyGet = Many with { UniqueName = "xt_f6c3b_manyget", IsFunction = true };

    /// <summary>One request parameter of each type (<c>Text</c> required, the others optional) and one response property of each.</summary>
    internal static readonly TestApi All = new("xt_f6c3b_all", AllowedStepType: 2, PluginTypeName: Echo,
        Requests: [.. AllTypes.Select(t => (t.Name, t.Type, t.Name != "Text", (string?)null))],
        Responses: [.. AllTypes.Select(t => (t.Name + "Out", t.Type)), ("Context", 10)]);

    internal static readonly TestApi AllGet = All with { UniqueName = "xt_f6c3b_allget", IsFunction = true };

    /// <summary>A single Entity response property, typed (no <c>logicalentityname</c>).</summary>
    internal static readonly TestApi EntityOne = new("xt_f6c3b_entity", AllowedStepType: 2, PluginTypeName: Echo,
        Requests: [("Ent", 3, true, null)], Responses: [("EntOut", 3)]);

    /// <summary>A single Entity response property of <c>account</c> (its <c>logicalentityname</c>, added by <see cref="World.PropertyAsync"/>).</summary>
    internal static readonly TestApi EntityUntyped = new("xt_f6c3b_entityuntyped", AllowedStepType: 2, PluginTypeName: Echo,
        Requests: [("Ent", 3, true, "account")]);

    /// <summary>A single EntityCollection response property.</summary>
    internal static readonly TestApi Entities = new("xt_f6c3b_entities", AllowedStepType: 2, PluginTypeName: Echo,
        Requests: [("Ents", 4, true, null)], Responses: [("EntsOut", 4)]);

    /// <summary>
    /// Two EntityReference request parameters, <c>Ref</c> typed and <c>RefAcc</c> of <c>account</c>, and the response property <c>RefOut</c>
    /// (the tests that need <c>RefAccOut</c> of <c>account</c> add it with <see cref="World.PropertyAsync"/>).
    /// </summary>
    internal static readonly TestApi Refs = new("xt_f6c3b_refs", AllowedStepType: 2, PluginTypeName: Echo,
        Requests: [("Ref", 5, true, null), ("RefAcc", 5, true, "account")], Responses: [("RefOut", 5)]);

    /// <summary>An action without response properties and without a main operation.</summary>
    internal static readonly TestApi None = new("xt_f6c3b_none", Requests: [("Text", 10, true, null)]);

    /// <summary>A function without response properties.</summary>
    internal static readonly TestApi NoneGet = None with { UniqueName = "xt_f6c3b_noneget", IsFunction = true };

    /// <summary>An action declaring a parameter named <c>tag</c>.</summary>
    internal static readonly TestApi Tagged = new("xt_f6c3b_tag", AllowedStepType: 2, PluginTypeName: Echo,
        Requests: [("tag", 10, true, null), ("Text", 10, true, null)], Responses: [("tagOut", 10), ("TextOut", 10)]);

    /// <summary>An action with an execute privilege (<see cref="ApiPrivilege"/>).</summary>
    internal static readonly TestApi Privileged = Global with { UniqueName = "xt_f6c3b_priv", PrivilegeName = ApiPrivilege };

    /// <summary>An action removed after its first call.</summary>
    internal static readonly TestApi Deleted = Global with { UniqueName = "xt_f6c3b_deleted" };

    /// <summary>The unique names of the activated actions (their messages).</summary>
    internal const string EchoAction = "new_f6c3bEcho", RecalcAction = "new_f6c3bRecalc";

    /// <summary>The custom API name with a publisher prefix that <c>Faults_are_todays</c> creates in section <c>names</c>, outside <c>xt_f6c3b…</c>.</summary>
    private const string OutsideName = "xt_CloneAsPatch";

    // ==== ids =======================================================================================================================

    /// <summary>The value of the GUID parameters: not a record id, so outside the ranges of <see cref="Fixed"/>.</summary>
    private static readonly Guid GuidValue = new("d0d0d0d0-0000-4000-8000-0000f6c3b0b0");

    /// <summary>
    /// A fixed id: <c>d0d0d0d0-0000-4000-8000-0000f6c3{n:D4}</c> (contexts 5000 to 5299, steps 5300 to 5499, faults 5500 to 5999, answers
    /// 6000 to 6199, the routes' door names 6200 to 6249; the door tests 7000 to 8999; the door filter tests of S.2f6c4a 9000 to 9049
    /// and of S.2f6c4b 9050 to 9099).
    /// </summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-0000f6c3{n:D4}"));

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    private static string InList(IEnumerable<Guid> ids)
    {
        var list = ids.Select(i => "'" + i.ToString("D") + "'").ToList();
        return list.Count == 0 ? "NULL" : string.Join(", ", list);
    }

    /// <summary>The kit on the shared organization with <c>pb_pipe2log</c>, <c>new_crgelastic</c> and <c>xrmv_order</c> made.</summary>
    internal static async Task<CoreScenarioKit> StartAsync(XrmdFixture fx)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await kit.EnsurePipeAsync();
        await kit.EnsureElasticTableAsync();
        await TestEntities.EnsureOrderAsync(kit.Store);
        await kit.Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
        kit.Name(NonMember, "non-member object id");
        kit.Name(GuidValue, "a Guid value");
        return kit;
    }

    internal static string Set(CoreScenarioKit kit, string table) => kit.Store.GetTable(table)!.EntitySetName!;

    // ==== the world of a test =======================================================================================================

    /// <summary>
    /// The fixed ids of one test, from <paramref name="first"/> to <paramref name="last"/> (a test that runs past the end of its range
    /// fails), each named by role when it is taken, with the rows, APIs, actions and principals the test's cleanup removes.
    /// </summary>
    internal sealed class World(XrmdFixture fx, CoreScenarioKit kit, int first, int last)
    {
        private int _next = first;
        private readonly int _first = first, _last = last;

        public List<Guid> Accounts { get; } = [];
        public List<Guid> Elastics { get; } = [];
        public List<Guid> Orders { get; } = [];
        public List<Guid> Users { get; } = [];
        public List<Guid> Roles { get; } = [];
        public List<Guid> Apis { get; } = [];
        public List<Guid> Actions { get; } = [];
        public List<string> ActionMessages { get; } = [];
        public List<Guid> Created { get; } = [];
        private bool? _hadEchoType, _hadPublisher;

        public Guid Take(string role)
        {
            if (_next > _last)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Fixed id {_next} is past the end of the test's range ({_last})."));
            var id = Fixed(_next++);
            kit.Name(id, role);
            return id;
        }

        /// <summary>An <c>account</c> row.</summary>
        public async Task<Guid> AccountAsync(string role)
        {
            var id = Take(role);
            Accounts.Add(id);
            await kit.Admin.CreateAsync(new Entity("account", id) { ["name"] = "f6c3b " + role });
            return id;
        }

        /// <summary>A row of <c>new_crgelastic</c>.</summary>
        public async Task<Guid> ElasticRowAsync(string role)
        {
            var id = Take(role);
            Elastics.Add(id);
            await kit.Admin.CreateAsync(new Entity(Elastic, id) { ["new_name"] = "f6c3b " + role });
            return id;
        }

        /// <summary>A row of <c>xrmv_order</c> of <paramref name="amount"/>.</summary>
        public async Task<Guid> OrderAsync(string role, decimal amount)
        {
            var id = Take(role);
            Orders.Add(id);
            await kit.Admin.CreateAsync(new Entity(Order, id) { ["xrmv_name"] = "f6c3b " + role, ["xrmv_amount"] = amount });
            return id;
        }

        /// <summary>
        /// Creates <paramref name="apis"/> through the SDK as the administrator (<see cref="CustomApiTestSolution.CreateAsync"/>), each named
        /// by role with its message, then drops the cached catalog.
        /// </summary>
        public async Task ApisAsync(params TestApi[] apis)
        {
            _hadEchoType ??= await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.plugintype WHERE plugintypeid = @id",
                ("@id", CustomApiTestSolution.PluginTypeId(Echo))) > 0;
            _hadPublisher ??= await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.publisher WHERE uniquename = @n",
                ("@n", CustomApiTestSolution.PublisherName)) > 0;
            var ids = await CustomApiTestSolution.CreateAsync(kit.Admin, apis);
            for (var i = 0; i < apis.Length; i++)
            {
                Apis.Add(ids[i]);
                kit.Name(ids[i], "customapi " + apis[i].UniqueName);
                kit.Name(SdkMessageCatalog.MessageId(apis[i].UniqueName), "sdkmessage " + apis[i].UniqueName);
            }
            kit.Services.GetRequiredService<CustomApiRegistry>().Invalidate();
        }

        /// <summary>Adds the response property <paramref name="name"/> of <paramref name="type"/> and <paramref name="table"/> to the API <paramref name="api"/>.</summary>
        public async Task PropertyAsync(string api, string name, int type, string table)
        {
            var id = (await TestSql.RowsAsync(kit.ConnectionString, "SELECT customapiid FROM data.customapi WHERE uniquename = @n", ("@n", api))).Single()[0]!;
            await kit.Admin.CreateAsync(new Entity("customapiresponseproperty")
            {
                ["uniquename"] = name, ["name"] = name, ["displayname"] = name, ["description"] = $"The test field {name}",
                ["type"] = new OptionSetValue(type), ["logicalentityname"] = table, ["customapiid"] = new EntityReference("customapi", (Guid)id),
            });
            kit.Services.GetRequiredService<CustomApiRegistry>().Invalidate();
        }

        /// <summary>
        /// The action-echo of the workflow fixtures (global: <c>InText</c> required, <c>Customer</c> optional, <c>OutText</c> out; its
        /// step creates a <c>task</c> whose subject is <c>InText</c>), activated as <see cref="EchoAction"/>.
        /// </summary>
        public Task<WorkflowRow> EchoActionAsync() => ActivateAsync(ActionWebApiTests.Action("f6c3b echo", EchoAction,
            WorkflowTestHelper.Without(WorkflowFixtures.Xaml("action-echo"), "ActionStep2"), S.NoPrimaryEntity) with { Id = Take("action " + EchoAction) });

        /// <summary>The export's Recalculate (bound to <c>xrmv_order</c>: <c>Increment</c> Decimal in, <c>Total</c> Decimal out), activated as <see cref="RecalcAction"/>.</summary>
        public Task<WorkflowRow> RecalcActionAsync() => ActivateAsync(ActionWebApiTests.Action("f6c3b recalculate", RecalcAction,
            WorkflowTestHelper.Real(ActionWebApiTests.Recalculate), Order) with { Id = Take("action " + RecalcAction) });

        private async Task<WorkflowRow> ActivateAsync(WorkflowRow row)
        {
            Actions.Add(row.Id);
            ActionMessages.Add(row.UniqueName!);
            kit.Name(SdkMessageCatalog.MessageId(row.UniqueName!), "sdkmessage " + row.UniqueName);
            var activated = await WorkflowTestHelper.ActivateAsync(fx, kit.Admin, row);
            kit.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
            return activated;
        }

        /// <summary>A user with the object id <paramref name="oid"/> and a role of its own with <paramref name="privileges"/>.</summary>
        public async Task UserAsync(Guid user, Guid oid, Guid role, string name, params (string, DepthMask)[] privileges)
        {
            Users.Add(user);
            Roles.Add(role);
            await WebApiRelationProbeTests.UserAsync(kit, user, oid, name);
            await WebApiRelationProbeTests.RoleAsync(kit, role, name + " role", privileges);
            await TestSql.ExecAsync(kit.ConnectionString,
                "INSERT INTO data.systemuserroles (systemuserrolesid, systemuserid, roleid, createdon, modifiedon, statecode, statuscode) VALUES (NEWID(), @u, @r, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)",
                ("@u", user), ("@r", role));
            kit.Cache.Invalidate();
        }

        /// <summary>The <c>task</c> rows the action-echo created (subject starting with <c>f6c3b</c>), by id.</summary>
        public async Task<List<Guid>> TasksAsync() =>
            [.. (await TestSql.RowsAsync(kit.ConnectionString, "SELECT activityid FROM data.task WHERE subject LIKE 'f6c3b%'")).Select(r => (Guid)r[0]!)];

        /// <summary>The subjects of the <c>task</c> rows the action-echo created, sorted.</summary>
        public async Task<string> TaskSubjectsAsync() =>
            "  tasks: " + string.Join(", ", (await TestSql.RowsAsync(kit.ConnectionString, "SELECT subject FROM data.task WHERE subject LIKE 'f6c3b%'"))
                .Select(r => CoreDump.Quote((string)r[0]!)).Order(StringComparer.Ordinal)) + "\n";

        /// <summary>The <c>xrmv_amount</c> of the orders <paramref name="ids"/>, read back in SQL.</summary>
        public async Task<string> OrdersAsync(params Guid[] ids)
        {
            var text = new StringBuilder();
            foreach (var id in ids)
            {
                var rows = await TestSql.RowsAsync(kit.ConnectionString, $"SELECT xrmv_amount FROM data.{Order} WHERE {OrderId} = @id", ("@id", id));
                text.Append("  stored order ").Append(id.ToString("D")).Append(": ")
                    .Append(rows.Count == 0 ? "no row" : rows[0][0] is decimal d ? "xrmv_amount=" + (d / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture) : "xrmv_amount=null")
                    .Append('\n');
            }
            return text.ToString();
        }

        /// <summary>Deletes the <c>task</c> rows the action-echo created, by id.</summary>
        public async Task ForgetTasksAsync()
        {
            foreach (var task in await TasksAsync()) await kit.Admin.DeleteAsync("task", task);
        }

        /// <summary>
        /// Removes what a run that was stopped may have left in the test's fixed-id range (rows, actions, principals) and the probe's APIs
        /// (named <c>xt_f6c3b_…</c>, and <see cref="OutsideName"/>) and tasks, by id, each kind in a step of its own; run before the test arranges anything.
        /// </summary>
        public async Task ForgetRangeAsync()
        {
            var all = Enumerable.Range(_first, _last - _first + 1).Select(Fixed).ToList();
            var apis = (await TestSql.RowsAsync(kit.ConnectionString, "SELECT customapiid FROM data.customapi WHERE uniquename LIKE 'xt!_f6c3b%' ESCAPE '!'")).Select(r => (Guid)r[0]!);
            var outside = (await TestSql.RowsAsync(kit.ConnectionString, "SELECT customapiid FROM data.customapi WHERE uniquename = @name",
                ("@name", OutsideName))).Select(r => (Guid)r[0]!);
            var actions = (await TestSql.RowsAsync(kit.ConnectionString, $"SELECT workflowid FROM data.workflow WHERE workflowid IN ({InList(all)})")).Select(r => (Guid)r[0]!);
            await StepsAsync(
                ForgetTasksAsync,
                () => ForgetApisAsync(kit, apis),
                () => ForgetApisAsync(kit, outside),
                () => ForgetActionsAsync(kit, actions, [EchoAction, RecalcAction]),
                () => kit.ExecAsync($"DELETE FROM data.{Order} WHERE {OrderId} IN ({InList(all)})"),
                () => kit.ExecAsync($"DELETE FROM data.{Elastic} WHERE {ElasticId} IN ({InList(all)})"),
                () => kit.ExecAsync($"DELETE FROM data.account WHERE accountid IN ({InList(all)})"),
                () => WebApiRelationProbeTests.ForgetPrincipalsAsync(kit, all, all, []));
        }

        /// <summary>Removes the world's tasks, APIs, actions, rows and principals by id, each in a step of its own.</summary>
        public Task ForgetAsync() => StepsAsync(
            ForgetTasksAsync,
            () => ForgetApisAsync(kit, Apis),
            () => ForgetActionsAsync(kit, Actions, ActionMessages),
            async () =>
            {
                if (_hadEchoType == false)
                    await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.plugintype WHERE plugintypeid = @id", ("@id", CustomApiTestSolution.PluginTypeId(Echo)));
            },
            async () =>
            {
                if (_hadPublisher == false)
                    await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.publisher WHERE uniquename = @n", ("@n", CustomApiTestSolution.PublisherName));
            },
            () => kit.ExecAsync($"DELETE FROM data.{Order} WHERE {OrderId} IN ({InList(Orders)})"),
            () => kit.ExecAsync($"DELETE FROM data.{Elastic} WHERE {ElasticId} IN ({InList(Elastics)})"),
            () => kit.ExecAsync($"DELETE FROM data.account WHERE accountid IN ({InList(Accounts)})"),
            () => ForgetApisAsync(kit, Created),
            () => WebApiRelationProbeTests.ForgetPrincipalsAsync(kit, Users, Roles, []));
    }

    /// <summary>Deletes each API of <paramref name="apis"/> that exists, its request parameters and response properties first, each by id.</summary>
    internal static Task ForgetApisAsync(CoreScenarioKit kit, IEnumerable<Guid> apis) => StepsAsync([
        .. apis.ToList().Select<Guid, Func<Task>>(api => async () =>
        {
            var steps = new List<Func<Task>>();
            foreach (var table in new[] { "customapirequestparameter", "customapiresponseproperty" })
                foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {table}id FROM data.{table} WHERE customapiid = @id", ("@id", api)))
                    steps.Add(() => kit.Admin.DeleteAsync(table, (Guid)row[0]!));
            steps.Add(async () =>
            {
                if (await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.customapi WHERE customapiid = @id", ("@id", api)) > 0)
                    await kit.Admin.DeleteAsync("customapi", api);
            });
            try
            {
                await StepsAsync([.. steps]);
            }
            finally
            {
                kit.Services.GetRequiredService<CustomApiRegistry>().Invalidate();
            }
        }),
    ]);

    /// <summary>
    /// Deactivates and deletes each action of <paramref name="actions"/> that exists, by id, then removes what is left of their messages
    /// (<paramref name="messages"/>, by the id the catalog derives from the name).
    /// </summary>
    internal static Task ForgetActionsAsync(CoreScenarioKit kit, IEnumerable<Guid> actions, IEnumerable<string> messages) => StepsAsync([
        .. actions.ToList().Select<Guid, Func<Task>>(action => async () =>
        {
            var rows = await TestSql.RowsAsync(kit.ConnectionString, "SELECT statecode FROM data.workflow WHERE workflowid = @id", ("@id", action));
            if (rows.Count == 0) return;
            await StepsAsync(
                async () =>
                {
                    if (Convert.ToInt32(rows[0][0], CultureInfo.InvariantCulture) == S.ActivatedState)
                        await WorkflowTestHelper.DeactivateAsync(kit.Admin, action);
                },
                () => kit.Admin.DeleteAsync(S.Table, action));
        }),
        .. messages.ToList().Select<string, Func<Task>>(message => () => StepsAsync(
            () => TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.sdkmessagefilter WHERE sdkmessageid = @id", ("@id", SdkMessageCatalog.MessageId(message))),
            () => TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.sdkmessage WHERE sdkmessageid = @id", ("@id", SdkMessageCatalog.MessageId(message))))),
        () =>
        {
            kit.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
            return Task.CompletedTask;
        },
    ]);

    /// <summary>The members of a test: one with the privileges the calls take (Global) and the API's execute privilege, one without them.</summary>
    internal sealed class Members(World world)
    {
        public Guid Member { get; } = world.Take("member");
        public Guid MemberOid { get; } = world.Take("member object id");
        public Guid MemberRole { get; } = world.Take("member role");
        public Guid Other { get; } = world.Take("member without the privileges");
        public Guid OtherOid { get; } = world.Take("member without the privileges object id");
        public Guid OtherRole { get; } = world.Take("member without the privileges role");

        /// <summary>The privileges of the member with the privileges.</summary>
        internal static readonly string[] Privileges =
        [
            .. new[] { "Account", Elastic, Order }.SelectMany(t => new[] { "Create", "Read", "Write", "Append", "AppendTo" }.Select(p => "prv" + p + t)),
            "prvCreateActivity", "prvReadActivity", "prvReadAsyncOperation", ApiPrivilege,
        ];

        public async Task ArrangeAsync()
        {
            await world.UserAsync(Member, MemberOid, MemberRole, "f6c3b member", [.. Privileges.Select(p => (p, DepthMask.Global))]);
            await world.UserAsync(Other, OtherOid, OtherRole, "f6c3b other", ("prvReadAccount", DepthMask.Basic));
        }

        public (string Who, Guid ObjectId, string Tag)[] Callers(XrmdFixture fx) =>
        [
            ("the administrator", fx.AdminObjectId, "administrator"),
            ("a member with the privileges", MemberOid, "member"),
            ("a member without the privileges", OtherOid, "member without the privileges"),
            ("the non-member", NonMember, "non-member"),
        ];
    }

    // ==== shared pieces =============================================================================================================

    /// <summary>
    /// The text of <see cref="WebApiComputeProbeTests"/>, with the list of the publisher prefixes (the shared organization's, which
    /// other tests change) as <c>{prefixes}</c>.
    /// </summary>
    internal string Normalize(CoreScenarioKit kit, string text) =>
        Prefixes.Replace(new WebApiComputeProbeTests(fx, output).Normalize(kit, text), "$1{prefixes}.");

    private static readonly Regex Prefixes = new(@"(The existing prefixes are )'[^.]*\.", RegexOptions.CultureInvariant);

    private void Timed(Stopwatch clock, string test) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{test}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));

    private static string Q(string text) => Uri.EscapeDataString(text);

    /// <summary>A bound operation's path: <c>{segment}/Microsoft.Dynamics.CRM.{name}</c>.</summary>
    private static string BoundPath(string segment, string name) => $"{Api}{segment}/{Ns}.{name}";

    /// <summary>A record of <c>account</c> for a body: <c>@odata.type</c>, the key and a name.</summary>
    private static string AccountJson(Guid id, string name) => $$"""{"@odata.type":"#{{Ns}}.account","accountid":"{{id:D}}","name":"{{name}}"}""";

    /// <summary>The body of <see cref="All"/> with a value of each type, <paramref name="extra"/> appended inside the object.</summary>
    private static string AllBody(Guid account, string extra = "") =>
        $$"""{"Bool":true,"Date":"2015-07-15T07:30:00+02:00","Dec":1.50,"Ent":{{AccountJson(account, "f6c3b ent")}},"Ents":[{{AccountJson(account, "f6c3b ents")}},{"@odata.type":"#{{Ns}}.contact","firstname":"f6c3b"}],"Ref":{"@odata.id":"accounts({{account:D}})"},"Flt":2.5,"Int":42,"Cash":3.50,"Pick":2,"Text":"f6c3b all","Texts":["a","b"],"Id":"{{GuidValue:D}}"{{extra}}}""";

    /// <summary>
    /// <see cref="AllGet"/> called with a value of each type: inline (quoted strings, bare numbers, a bare GUID and a bare date) and the
    /// records and arrays as aliases.
    /// </summary>
    private static string AllGetPath(Guid account) =>
        $"{Api}{AllGet.UniqueName}(Bool=true,Date=2015-07-15T05:30:00Z,Dec=1.50,Flt=2.5,Int=42,Cash=3.50,Pick=2,Text='f6c3b all',Id={GuidValue:D},"
        + $"Texts=@ts,Ref=@r,Ent=@e,Ents=@es)?@ts={Q("[\"a\",\"b\"]")}&@r={Q($"{{'@odata.id':'accounts({account:D})'}}")}"
        + $"&@e={Q(AccountJson(account, "f6c3b ent"))}&@es={Q("[" + AccountJson(account, "f6c3b ents") + "]")}";

    /// <summary>A step of <paramref name="type"/> on <paramref name="message"/> (of <paramref name="table"/> when given), or the fault of its registration.</summary>
    private static async Task RegisterAsync(CoreScenarioKit kit, StringBuilder text, List<Guid> steps, string label, Func<Task<Guid>> register)
    {
        text.Append(label).Append(": ");
        try
        {
            steps.Add(await register());
            text.Append("registered\n");
        }
        catch (Exception ex)
        {
            text.Append(FaultText(Unwrap(ex))).Append('\n');
        }
        kit.Services.GetRequiredService<StepRegistry>().Invalidate();
    }

    /// <summary>A webhook step at 40 on <paramref name="message"/> of <paramref name="table"/> (no table when null).</summary>
    private static Task<Guid> WebhookAsync(CoreScenarioKit kit, Guid endpoint, string message, string? table, int rank) =>
        table is null ? WebApiActionProbeTests.WebhookStepAsync(kit, endpoint, message, rank) : WebApiBulkProbeTests.WebhookStepAsync(kit, endpoint, message, table, rank);

    // ==== Contexts_are_todays =======================================================================================================

    /// <summary>
    /// <c>contexts.txt</c>: <c>ContextDumpPlugin</c> at stages 10, 20 and 40 (rank 1), a webhook step at 40 (rank 3) and an asynchronous
    /// <c>ContextDumpPlugin</c> step at 40 (rank 5) on each API and activated action of the test, then a dump step (rank 2) and a webhook
    /// step (rank 4) of each bound one with its table (section <c>registrations</c>: each registration's outcome). Then each route as the
    /// administrator: per case the request and the answer, the dumps in sequence order, each webhook body, the queued jobs, then the rows
    /// the case changes read back.
    /// </summary>
    [Fact]
    public async Task Contexts_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(fx, kit, 5000, 5299);
        var endpoint = world.Take("endpoint");
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await StepsAsync(world.ForgetRangeAsync, () => ForgetEndpointAsync(kit, endpoint));
        var dumpsAtStart = await DumpIdsAsync(kit);
        var jobsAtStart = await JobIdsAsync(kit);
        try
        {
            TestApi[] apis = [Global, GlobalGet, Bound, BoundGet, Many, ManyGet, ElasticBound, ElasticGet, All, AllGet];
            await world.ApisAsync(apis);
            await world.EchoActionAsync();
            await world.RecalcActionAsync();
            var account = await world.AccountAsync("account");
            var elastic = await world.ElasticRowAsync("elastic row");
            var order = await world.OrderAsync("order", 10m);

            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, DumpType);
            types.Add(dumpType);
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, endpoint)
            {
                ["name"] = "f6c3b contexts hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6c3b-k3y",
            });
            dump.Section("registrations");
            List<(string Name, string? Table)> messages = [.. apis.Select(a => (a.UniqueName, a.BoundEntity)), (EchoAction, null), (RecalcAction, Order)];
            foreach (var (message, _) in messages)
            {
                foreach (var stage in new[] { 10, 20, 40 })
                    await RegisterAsync(kit, dump.Text, steps, $"ContextDumpPlugin at {I(stage)} on {message}",
                        () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, stage, rank: 1, config: TestEntities.PipeLog2));
                await RegisterAsync(kit, dump.Text, steps, $"webhook at 40 on {message}", () => WebhookAsync(kit, endpoint, message, null, 3));
                await RegisterAsync(kit, dump.Text, steps, $"asynchronous ContextDumpPlugin at 40 on {message}",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, 40, mode: 1, rank: 5, config: TestEntities.PipeLog2));
            }
            foreach (var (message, table) in messages.Where(m => m.Table is not null))
            {
                kit.Name(SdkMessageCatalog.FilterId(message, table!), $"sdkmessagefilter {message} of {table}");
                await RegisterAsync(kit, dump.Text, steps, $"ContextDumpPlugin at 40 on {message} of {table}",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, table, 40, rank: 2, config: TestEntities.PipeLog2));
                await RegisterAsync(kit, dump.Text, steps, $"webhook at 40 on {message} of {table}", () => WebhookAsync(kit, endpoint, message, table, 4));
            }

            async Task CaseAsync(string label, Func<Task> act, Func<Task<string>>? read = null)
            {
                var arranged = await DumpIdsAsync(kit);
                var jobsBefore = await JobIdsAsync(kit);
                while (receiver.Requests.TryDequeue(out _)) { }
                dump.Text.Append("=== ").Append(label).Append('\n');
                await act();
                dump.Text.Append(await DumpsAsync(kit, arranged));
                var bodies = receiver.Requests.ToList();
                dump.Text.Append("  webhook bodies: ").Append(I(bodies.Count)).Append('\n');
                foreach (var received in bodies) dump.Text.Append(Indent(Payload(received.Text, sortKeyValues: false), 4));
                receiver.Errors.Should().BeEmpty();
                dump.Text.Append(await WebApiFileProbeTests.JobsAsync(kit, jobsBefore));
                if (read is not null) dump.Text.Append(await read());
                await StepsAsync(() => ForgetDumpsAsync(kit, arranged), () => ForgetJobsAsync(kit, jobsBefore));
            }
            Task Get(string label, string path) => dump.CaseAsync(label, HttpMethod.Get, path);
            Task Post(string label, string path, string body) => dump.CaseAsync(label, HttpMethod.Post, path, body);
            var accountSet = Set(kit, "account");
            var elasticSet = Set(kit, Elastic);

            dump.Section("global");
            await CaseAsync("global action", () => Post(Global.UniqueName, Api + Global.UniqueName, """{"Text":"f6c3b global"}"""));
            await CaseAsync("global action with the namespace", () => Post(Global.UniqueName, $"{Api}{Ns}.{Global.UniqueName}", """{"Text":"f6c3b global"}"""));
            await CaseAsync("global function, inline", () => Get(GlobalGet.UniqueName, $"{Api}{GlobalGet.UniqueName}(Text='f6c3b inline')"));
            await CaseAsync("global function, an alias", () => Get(GlobalGet.UniqueName, $"{Api}{GlobalGet.UniqueName}(Text=@t)?@t={Q("'f6c3b alias'")}"));
            await CaseAsync("global function with the namespace", () => Get(GlobalGet.UniqueName, $"{Api}{Ns}.{GlobalGet.UniqueName}(Text='f6c3b')"));

            dump.Section("entity-bound");
            await CaseAsync("bound action on account", () => Post(Bound.UniqueName, BoundPath($"{accountSet}({account:D})", Bound.UniqueName), """{"Text":"f6c3b bound"}"""));
            await CaseAsync("bound function on account", () => Get(BoundGet.UniqueName, BoundPath($"{accountSet}({account:D})", BoundGet.UniqueName + "(Text='f6c3b bound')")));
            await CaseAsync("bound action on new_crgelastic", () => Post(ElasticBound.UniqueName, BoundPath($"{elasticSet}({elastic:D})", ElasticBound.UniqueName),
                """{"Text":"f6c3b elastic"}"""));
            await CaseAsync("bound function on new_crgelastic", () => Get(ElasticGet.UniqueName,
                BoundPath($"{elasticSet}({elastic:D})", ElasticGet.UniqueName + "(Text='f6c3b elastic')")));

            dump.Section("collection-bound");
            await CaseAsync("collection action", () => Post(Many.UniqueName, BoundPath(accountSet, Many.UniqueName), """{"Text":"f6c3b many"}"""));
            await CaseAsync("collection function", () => Get(ManyGet.UniqueName, BoundPath(accountSet, ManyGet.UniqueName + "(Text='f6c3b many')")));

            dump.Section("every type");
            await CaseAsync("each type given, and ?tag=", () => Post(All.UniqueName, $"{Api}{All.UniqueName}?tag=f6c3b-tag", AllBody(account)));
            await CaseAsync("each optional parameter left out", () => Post(All.UniqueName, Api + All.UniqueName, """{"Text":"f6c3b required only"}"""));
            await CaseAsync("the required parameter given null", () => Post(All.UniqueName, Api + All.UniqueName, """{"Text":null}"""));
            await CaseAsync("undeclared parameters (a string and an object)", () => Post(All.UniqueName, Api + All.UniqueName,
                """{"Text":"f6c3b","Extra":"f6c3b extra","Other":{"a":1}}"""));
            await CaseAsync("the function: inline, aliases, quoted and bare", () => Get(AllGet.UniqueName, AllGetPath(account)));

            dump.Section("activated actions");
            await CaseAsync("the action-echo", () => Post(EchoAction, Api + EchoAction, """{"InText":"f6c3b echo"}"""), world.TaskSubjectsAsync);
            await CaseAsync("the action-echo with Customer", () => Post(EchoAction, Api + EchoAction,
                $$$"""{"InText":"f6c3b echo customer","Customer":{"@odata.type":"#{{{Ns}}}.account","accountid":"{{{account:D}}}"}}"""), world.TaskSubjectsAsync);
            await CaseAsync("Recalculate bound to an order", () => Post(RecalcAction, BoundPath($"{Set(kit, Order)}({order:D})", RecalcAction), """{"Increment":2.5}"""),
                () => world.OrdersAsync(order));
        }
        finally
        {
            options.WebhookAllowAnyPort = allowAnyPort;
            await StepsAsync(
                () => ForgetRegistrationsAsync(kit, steps, types),
                () => ForgetEndpointAsync(kit, endpoint),
                world.ForgetAsync,
                () => ForgetDumpsAsync(kit, dumpsAtStart),
                () => ForgetJobsAsync(kit, jobsAtStart));
        }
        CoreDump.AssertGolden("contexts.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Contexts_are_todays));
    }

    // ==== Steps_are_todays ==========================================================================================================

    /// <summary>
    /// <c>steps.txt</c>: a <c>BridgeProbePlugin</c> step at 20 that replaces an input (a String, an EntityReference and an Entity parameter
    /// of an API, an input of each activated action) or at 40 that replaces an output (the single Entity property with a row of a known
    /// table and a row of an unknown table holding a lookup, an option set collection, an aliased value and typed arrays, a string and
    /// null; the single EntityCollection property; each property of the multi-property answer and a value of the wrong type; the output of
    /// each activated action); per case the step's registration (or its fault), the request and the answer, the queued jobs and the rows
    /// read back. Section <c>the caller's request after the call</c>: the same input steps under a call through the organization service's
    /// SDK member, and the caller's request read back after it.
    /// </summary>
    [Fact]
    public async Task Steps_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(fx, kit, 5300, 5499);
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await world.ForgetRangeAsync();
        var jobsAtStart = await JobIdsAsync(kit);
        try
        {
            await world.ApisAsync(Global, All, EntityOne, Entities);
            await world.EchoActionAsync();
            await world.RecalcActionAsync();
            var account = await world.AccountAsync("account");
            var other = await world.AccountAsync("other account");
            var unknown = world.Take("row of an unknown table");
            var order = await world.OrderAsync("order", 10m);
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var bridgeType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, BridgeType);
            types.Add(bridgeType);

            async Task CaseAsync(string message, int stage, string config, Func<Task> act, Func<Task<string>>? read = null)
            {
                var registered = new List<Guid>();
                await RegisterAsync(kit, dump.Text, registered, $"step at {I(stage)} on {message}, BridgeProbePlugin {config}",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, bridgeType, message, null, stage, config: config));
                var jobsBefore = await JobIdsAsync(kit);
                try
                {
                    await act();
                    dump.Text.Append(await WebApiFileProbeTests.JobsAsync(kit, jobsBefore));
                    if (read is not null) dump.Text.Append(await read());
                }
                finally
                {
                    await StepsAsync(() => ForgetRegistrationsAsync(kit, registered, []), () => ForgetJobsAsync(kit, jobsBefore), world.ForgetTasksAsync);
                }
            }
            Task Post(string label, string path, string body) => dump.CaseAsync(label, HttpMethod.Post, path, body);
            static string GlobalBody() => """{"Text":"f6c3b global"}""";

            dump.Section("inputs at 20");
            await CaseAsync(WebApiCustomApiProbeTests.Global.UniqueName, 20, "input|Text=string:f6c3b replaced", () => Post(WebApiCustomApiProbeTests.Global.UniqueName,
                Api + WebApiCustomApiProbeTests.Global.UniqueName, GlobalBody()));
            await CaseAsync(All.UniqueName, 20, $"input|Ref=reference:account,{other:D}", () => Post(All.UniqueName, Api + All.UniqueName, AllBody(account)));
            await CaseAsync(All.UniqueName, 20, $"input|Ent=record:account,{other:D}", () => Post(All.UniqueName, Api + All.UniqueName, AllBody(account)));
            await CaseAsync(EchoAction, 20, "input|InText=string:f6c3b replaced echo", () => Post(EchoAction, Api + EchoAction, """{"InText":"f6c3b echo"}"""),
                world.TaskSubjectsAsync);
            await CaseAsync(RecalcAction, 20, "input|Increment=decimal:5", () => Post(RecalcAction, BoundPath($"{Set(kit, Order)}({order:D})", RecalcAction),
                """{"Increment":2.5}"""), () => world.OrdersAsync(order));

            dump.Section("outputs at 40");
            string EntityBody() => $$"""{"Ent":{{AccountJson(account, "f6c3b ent")}}}""";
            foreach (var config in new[]
                     {
                         $"output|EntOut=record:account,{other:D}", $"output|EntOut=record:account,{other:D},text",
                         $"output|EntOut=record:new_f6c3bnosuch,{unknown:D},lookup,choices,aliased,referencearray,optionarray,moneyarray,objectarray",
                         "output|EntOut=string:not a record", "output|EntOut=null:",
                     })
                await CaseAsync(EntityOne.UniqueName, 40, config, () => Post(EntityOne.UniqueName, Api + EntityOne.UniqueName, EntityBody()));
            string EntitiesBody() => $$"""{"Ents":[{{AccountJson(account, "f6c3b ents")}}]}""";
            foreach (var config in new[]
                     {
                         $"output|EntsOut=records:account,{other:D}", $"output|EntsOut=records:new_f6c3bnosuch,{unknown:D},lookup,choices,aliased,referencearray",
                         $"output|EntsOut=record:account,{other:D}", "output|EntsOut=null:",
                     })
                await CaseAsync(Entities.UniqueName, 40, config, () => Post(Entities.UniqueName, Api + Entities.UniqueName, EntitiesBody()));
            foreach (var config in new[]
                     {
                         "output|BoolOut=bool:false", "output|DateOut=datetime:2016-02-03T04:05:06Z", "output|DecOut=decimal:7.10",
                         $"output|EntOut=record:account,{other:D}", $"output|EntsOut=records:account,{other:D}", $"output|RefOut=reference:account,{other:D}",
                         "output|FltOut=double:0.25", "output|IntOut=int:7", "output|CashOut=money:9.90", "output|PickOut=option:3",
                         "output|TextOut=string:f6c3b replaced", "output|TextsOut=strings:x,y", $"output|IdOut=guid:{other:D}",
                         $"output|RefOut=reference:new_f6c3bnosuch,{unknown:D}", $"output|EntOut=record:new_f6c3bnosuch,{unknown:D},lookup,choices,aliased",
                         "output|IntOut=string:seven", "output|IntOut=long:7",
                     })
                await CaseAsync(All.UniqueName, 40, config, () => Post(All.UniqueName, Api + All.UniqueName, AllBody(account)));
            await CaseAsync(EchoAction, 40, "output|OutText=string:f6c3b replaced out", () => Post(EchoAction, Api + EchoAction, """{"InText":"f6c3b echo out"}"""),
                world.TaskSubjectsAsync);
            await CaseAsync(RecalcAction, 40, "output|Total=decimal:99.50", () => Post(RecalcAction, BoundPath($"{Set(kit, Order)}({order:D})", RecalcAction),
                """{"Increment":1}"""), () => world.OrdersAsync(order));

            dump.Section("the caller's request after the call");
            async Task AfterAsync(string message, string config, OrganizationRequest request)
            {
                await CaseAsync(message, 20, config, async () =>
                {
                    dump.Text.Append("--- through the organization service's SDK member\n").Append(CoreDump.RequestText(request));
                    dump.Text.Append("< ").Append(await WebApiFileProbeTests.OutcomeAsync(async () => await kit.Admin.ExecuteAsync(request))).Append('\n');
                    dump.Text.Append("after the call:\n").Append(CoreDump.RequestText(request));
                });
            }
            await AfterAsync(WebApiCustomApiProbeTests.Global.UniqueName, "input|Text=string:f6c3b replaced",
                new OrganizationRequest(WebApiCustomApiProbeTests.Global.UniqueName) { ["Text"] = "f6c3b global" });
            await AfterAsync(All.UniqueName, $"input|Ref=reference:account,{other:D}",
                new OrganizationRequest(All.UniqueName) { ["Text"] = "f6c3b all", ["Ref"] = new EntityReference("account", account) });
            await AfterAsync(All.UniqueName, $"input|Ent=record:account,{other:D}",
                new OrganizationRequest(All.UniqueName) { ["Text"] = "f6c3b all", ["Ent"] = new Entity("account", account) { ["name"] = "f6c3b ent" } });
            await AfterAsync(RecalcAction, "input|Increment=decimal:5",
                new OrganizationRequest(RecalcAction) { ["Target"] = new EntityReference(Order, order), ["Increment"] = 2.5m });
            dump.Text.Append(await world.OrdersAsync(order));
        }
        finally
        {
            await StepsAsync(
                () => ForgetRegistrationsAsync(kit, steps, types),
                world.ForgetAsync,
                () => ForgetJobsAsync(kit, jobsAtStart));
        }
        CoreDump.AssertGolden("steps.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Steps_are_todays));
    }

    // ==== Faults_are_todays =========================================================================================================

    /// <summary>
    /// <c>faults.txt</c>. Section <c>http</c>: for each route the valid request and the requests that differ from it by one input, as the
    /// administrator, a member with the privileges, a member without them and the non-member (the rows arranged again for each caller;
    /// after each caller the queued jobs and the rows read back). Section <c>batch</c>: each route form in a <c>$batch</c> change set and
    /// as a batch request outside a change set, and the action-echo followed by a POST that fails in the same change set. Section
    /// <c>organization service</c>: each API and action through the SDK member under the migration lock and in an open change set (with the
    /// API bound to <c>new_crgelastic</c>), each outcome on one line. Section <c>names</c>: the custom API names the catalog cannot hold,
    /// another casing, a name of no entry and an API deleted after one call, through the SDK member, the model door and the Web API.
    /// </summary>
    [Fact]
    public async Task Faults_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(fx, kit, 5500, 5999);
        var members = new Members(world);
        var missing = world.Take("missing row");
        var run = world.Take("migration run");
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await world.ForgetRangeAsync();
        var jobsAtStart = await JobIdsAsync(kit);
        try
        {
            await members.ArrangeAsync();
            await world.ApisAsync(Global, GlobalGet, Bound, BoundGet, Many, ManyGet, ElasticBound, All, AllGet, EntityUntyped, None, NoneGet, Tagged, Privileged);
            await world.PropertyAsync(EntityUntyped.UniqueName, "EntOut", 3, "account");
            await world.EchoActionAsync();
            await world.RecalcActionAsync();
            var accountSet = Set(kit, "account");
            var orderSet = Set(kit, Order);

            dump.Section("http");
            foreach (var (who, objectId, tag) in members.Callers(fx))
            {
                var account = await world.AccountAsync("account, " + tag);
                var order = await world.OrderAsync("order, " + tag, 10m);
                var contact = world.Take("missing contact, " + tag);
                var jobsBefore = await JobIdsAsync(kit);
                dump.Text.Append("=== as ").Append(who).Append(" ===\n");
                Task<(HttpStatusCode, string)> Get(string label, string path) => dump.CaseAsync(label, HttpMethod.Get, path, null, null, objectId, who);
                Task<(HttpStatusCode, string)> Post(string label, string path, string? body, string contentType = "application/json") =>
                    dump.CaseAsync(label, HttpMethod.Post, path, body, contentType, objectId, who);
                var bound = $"{accountSet}({account:D})";

                // ---- the valid calls
                await Post("global action", Api + Global.UniqueName, """{"Text":"f6c3b"}""");
                await Get("global function", $"{Api}{GlobalGet.UniqueName}(Text='f6c3b')");
                await Post("bound action", BoundPath(bound, Bound.UniqueName), """{"Text":"f6c3b"}""");
                await Get("bound function", BoundPath(bound, BoundGet.UniqueName + "(Text='f6c3b')"));
                await Post("collection action", BoundPath(accountSet, Many.UniqueName), """{"Text":"f6c3b"}""");
                await Get("collection function", BoundPath(accountSet, ManyGet.UniqueName + "(Text='f6c3b')"));
                await Post("an API with an execute privilege", Api + Privileged.UniqueName, """{"Text":"f6c3b"}""");
                await Post("the action-echo", Api + EchoAction, """{"InText":"f6c3b echo, """ + tag + "\"}");
                await Post("Recalculate", BoundPath($"{orderSet}({order:D})", RecalcAction), """{"Increment":1}""");
                await Post("Recalculate without Increment", BoundPath($"{orderSet}({order:D})", RecalcAction), "{}");
                await Post("the action-echo, an undeclared parameter", Api + EchoAction, """{"InText":"f6c3b","Extra":1}""");

                // ---- a value that does not fit its type
                foreach (var (label, member) in new[]
                         {
                             ("a string for an Integer", "\"Int\":\"42\""), ("a fraction for an Integer", "\"Int\":4.5"), ("a fraction for a Picklist", "\"Pick\":1.5"),
                             ("a string for a Boolean", "\"Bool\":\"true\""), ("a number for a String", "\"Text\":1"), ("a GUID in braces", $"\"Id\":\"{{{GuidValue:D}}}\""),
                             ("a GUID without hyphens", $"\"Id\":\"{GuidValue:N}\""), ("a date without a zone", "\"Date\":\"2015-07-15T05:30:00\""),
                             ("a date only", "\"Date\":\"2015-07-15\""), ("a date that is not one", "\"Date\":\"f6c3b\""),
                             ("an array with a number for a StringArray", "\"Texts\":[\"a\",1]"), ("a string for a StringArray", "\"Texts\":\"a\""),
                             ("a string for a Float", "\"Flt\":\"2.5\""), ("an IEEE754 string for a Decimal", "\"Dec\":\"1.5\""),
                             ("an IEEE754 string for Money", "\"Cash\":\"3.5\""), ("a number for a Guid", "\"Id\":1"),
                             ("an Entity of an unknown table", $"\"Ent\":{{\"@odata.type\":\"#{Ns}.new_f6c3bnosuch\"}}"),
                             ("an Entity without @odata.type", "\"Ent\":{\"name\":\"f6c3b\"}"),
                             ("an Entity with an unknown column", $"\"Ent\":{{\"@odata.type\":\"#{Ns}.account\",\"new_f6c3bnosuch\":1}}"),
                             ("an EntityCollection that is an object", $"\"Ents\":{AccountJson(account, "f6c3b")}"),
                             ("an EntityCollection with null", "\"Ents\":[null]"),
                             ("a reference with another property", $"\"Ref\":{{\"@odata.id\":\"{accountSet}({account:D})\",\"name\":\"f6c3b\"}}"),
                             ("a reference as a full URL", $"\"Ref\":{{\"@odata.id\":\"{fx.BaseUrl.TrimEnd('/')}{Api}{accountSet}({account:D})\"}}"),
                             ("a reference of an unknown set", $"\"Ref\":{{\"@odata.id\":\"new_f6c3bnosuches({account:D})\"}}"),
                             ("a reference with a malformed key", $"\"Ref\":{{\"@odata.id\":\"{accountSet}(f6c3b)\"}}"),
                             ("a reference in the entity form", $"\"Ref\":{{\"@odata.type\":\"#{Ns}.account\",\"accountid\":\"{account:D}\"}}"),
                             ("a reference in the entity form with another property", $"\"Ref\":{{\"@odata.type\":\"#{Ns}.account\",\"accountid\":\"{account:D}\",\"name\":\"x\"}}"),
                             ("a reference that is a string", "\"Ref\":\"f6c3b\""),
                             ("a reference to a row that does not exist", $"\"Ref\":{{\"@odata.id\":\"contacts({contact:D})\"}}"),
                         })
                    await Post("every type, " + label, Api + All.UniqueName, "{\"Text\":\"f6c3b\"," + member + "}");
                await Post("every type, an IEEE754 string for a Decimal and Money with IEEE754Compatible=true", Api + All.UniqueName,
                    """{"Text":"f6c3b","Dec":"1.50","Cash":"3.50"}""", "application/json; IEEE754Compatible=true");
                await Post("an Entity of another table than the parameter's", Api + EntityUntyped.UniqueName,
                    $$$"""{"Ent":{"@odata.type":"#{{{Ns}}}.contact","firstname":"f6c3b"}}""");
                await Post("an Entity without @odata.type of the parameter's table", Api + EntityUntyped.UniqueName, """{"Ent":{"name":"f6c3b"}}""");
                await Post("the required parameter given null", Api + All.UniqueName, """{"Text":null}""");
                await Post("the required parameter left out", Api + All.UniqueName, """{"Int":1}""");
                await Post("an undeclared parameter", Api + All.UniqueName, """{"Text":"f6c3b","Extra":"x"}""");
                await Post("two parameters that differ in case", Api + All.UniqueName, """{"Text":"f6c3b","text":"x"}""");
                await Post("a body that is not JSON", Api + All.UniqueName, "f6c3b");
                await Post("an empty body", Api + All.UniqueName, null);

                // ---- the function's parameter list
                await Get("function, a parameter given twice", $"{Api}{AllGet.UniqueName}(Text='a',Text='b')");
                await Get("function, two parameters that differ in case", $"{Api}{AllGet.UniqueName}(Text='a',text='b')");
                await Get("function, a pair without a value", $"{Api}{AllGet.UniqueName}(Text)");
                await Get("function, an alias the query lacks", $"{Api}{AllGet.UniqueName}(Text=@t)");
                await Get("function, an alias given twice in the query", $"{Api}{AllGet.UniqueName}(Text=@t)?@t={Q("'a'")}&@t={Q("'b'")}");
                await Get("function, an unquoted string", $"{Api}{AllGet.UniqueName}(Text=f6c3b)");
                await Get("function, a bare GUID", $"{Api}{AllGet.UniqueName}(Text='a',Id={GuidValue:D})");
                await Get("function, a quoted GUID", $"{Api}{AllGet.UniqueName}(Text='a',Id='{GuidValue:D}')");
                await Get("function, a bare date without a zone", $"{Api}{AllGet.UniqueName}(Text='a',Date=2015-07-15T05:30:00)");
                await Get("function, null for an optional parameter", $"{Api}{AllGet.UniqueName}(Text='a',Int=null)");
                await Get("function, null for the required parameter", $"{Api}{AllGet.UniqueName}(Text=null)");
                await Get("function, no parameter list", Api + GlobalGet.UniqueName);
                await Get("function, an empty parameter list", $"{Api}{GlobalGet.UniqueName}()");
                await Get("function, a Target in the list of an entity-bound function", BoundPath(bound, BoundGet.UniqueName + $"(Text='a',Target=@t)?@t={Q($"{{'@odata.id':'{bound}'}}")}"));

                // ---- Target and tag
                await Post("a Target in the body of an entity-bound call", BoundPath(bound, Bound.UniqueName),
                    $$$"""{"Text":"f6c3b","Target":{"@odata.id":"{{{bound}}}"}}""");
                await Post("a Target in the body of a global call", Api + Global.UniqueName, $$$"""{"Text":"f6c3b","Target":{"@odata.id":"{{{bound}}}"}}""");
                await Post("tag in the body", Api + Global.UniqueName, """{"Text":"f6c3b","tag":"x"}""");
                await Post("tag twice in the query", $"{Api}{Global.UniqueName}?tag=a&tag=b", """{"Text":"f6c3b"}""");
                await Post("tag in the query", $"{Api}{Global.UniqueName}?tag=f6c3b-tag", """{"Text":"f6c3b"}""");
                await Post("an API declaring tag, tag in the query", $"{Api}{Tagged.UniqueName}?tag=x", """{"Text":"f6c3b"}""");
                await Post("an API declaring tag, tag in the body", Api + Tagged.UniqueName, """{"Text":"f6c3b","tag":"x"}""");

                // ---- the routes
                await Get("an action called with GET", Api + Global.UniqueName);
                await Get("an action called with GET and a parameter list", $"{Api}{Global.UniqueName}(Text='f6c3b')");
                await Post("a function called with POST", Api + GlobalGet.UniqueName, """{"Text":"f6c3b"}""");
                await Post("an action with a parameter list", $"{Api}{Global.UniqueName}(Text='f6c3b')", """{"Text":"f6c3b"}""");
                await Post("an action without response properties", Api + None.UniqueName, """{"Text":"f6c3b"}""");
                await Get("a function without response properties", $"{Api}{NoneGet.UniqueName}(Text='f6c3b')");
                await Post("an unknown name", Api + "xt_f6c3b_nosuch", """{"Text":"f6c3b"}""");
                await Post("an unknown name with the namespace", $"{Api}{Ns}.xt_f6c3b_nosuch", """{"Text":"f6c3b"}""");
                await Post("the name in another casing", Api + Global.UniqueName.ToUpperInvariant(), """{"Text":"f6c3b"}""");
                await Post("the name in another casing with the namespace", $"{Api}{Ns}.{Global.UniqueName.ToUpperInvariant()}", """{"Text":"f6c3b"}""");
                await Post("an action's message in another casing", Api + EchoAction.ToLowerInvariant(), """{"InText":"f6c3b"}""");
                await Post("the namespace in another casing", $"{Api}microsoft.dynamics.crm.{Global.UniqueName}", """{"Text":"f6c3b"}""");
                await Post("a global API bound", BoundPath(bound, Global.UniqueName), """{"Text":"f6c3b"}""");
                await Post("an entity-bound API called globally", Api + Bound.UniqueName, """{"Text":"f6c3b"}""");
                await Post("an entity-bound API on another set", BoundPath($"contacts({contact:D})", Bound.UniqueName), """{"Text":"f6c3b"}""");
                await Post("an entity-bound API without the namespace", $"{Api}{bound}/{Bound.UniqueName}", """{"Text":"f6c3b"}""");
                await Post("an entity-bound API on the key-less set", BoundPath(accountSet, Bound.UniqueName), """{"Text":"f6c3b"}""");
                await Post("a collection-bound API on a record", BoundPath(bound, Many.UniqueName), """{"Text":"f6c3b"}""");
                await Post("an entity-bound API on a row that does not exist", BoundPath($"{accountSet}({contact:D})", Bound.UniqueName), """{"Text":"f6c3b"}""");
                await Post("an entity-bound API with a malformed key", BoundPath($"{accountSet}(f6c3b)", Bound.UniqueName), """{"Text":"f6c3b"}""");
                await Post("an entity-bound API on an unknown set", BoundPath($"new_f6c3bnosuches({account:D})", Bound.UniqueName), """{"Text":"f6c3b"}""");
                await Get("a navigation property in place of the operation", $"{Api}{bound}/primarycontactid({contact:D})");
                await Post("the bound action called globally", Api + RecalcAction, """{"Increment":1}""");
                await Post("the bound action on another set", BoundPath(bound, RecalcAction), """{"Increment":1}""");

                dump.Text.Append(await WebApiFileProbeTests.JobsAsync(kit, jobsBefore));
                dump.Text.Append(await world.OrdersAsync(order)).Append(await world.TaskSubjectsAsync());
                await StepsAsync(() => ForgetJobsAsync(kit, jobsBefore), world.ForgetTasksAsync);
            }

            dump.Section("batch");
            const string Batch = "batch_f6c3b", ChangeSet = "changeset_f6c3b";
            static string Part(string method, string url, string? body, string contentId) =>
                "Content-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n" + $"Content-ID: {contentId}\r\n\r\n"
                + $"{method} {url} HTTP/1.1\r\n" + (body is null ? "\r\n" : $"Content-Type: application/json\r\n\r\n{body}\r\n");
            static string InChangeSet(params string[] parts) =>
                $"--{Batch}\r\nContent-Type: multipart/mixed; boundary={ChangeSet}\r\n\r\n"
                + string.Concat(parts.Select(p => $"--{ChangeSet}\r\n" + p)) + $"--{ChangeSet}--\r\n--{Batch}--\r\n";
            static string Outside(string part) => $"--{Batch}\r\n" + part + $"--{Batch}--\r\n";
            var batchType = $"multipart/mixed; boundary=\"{Batch}\"";
            var batchAccount = await world.AccountAsync("batch account");
            var batchOrder = await world.OrderAsync("batch order", 10m);
            var batchJobsBefore = await JobIdsAsync(kit);
            var failing = Part("POST", Api + accountSet, $"{{\"accountid\":\"{missing:D}\",\"numberofemployees\":\"x\"}}", "2");
            (string Label, string Method, string Url, string? Body)[] forms =
            [
                ("global action", "POST", Api + Global.UniqueName, """{"Text":"f6c3b"}"""),
                ("global action with the namespace", "POST", $"{Api}{Ns}.{Global.UniqueName}", """{"Text":"f6c3b"}"""),
                ("global function", "GET", $"{Api}{GlobalGet.UniqueName}(Text='f6c3b')", null),
                ("bound action", "POST", BoundPath($"{accountSet}({batchAccount:D})", Bound.UniqueName), """{"Text":"f6c3b"}"""),
                ("bound function", "GET", BoundPath($"{accountSet}({batchAccount:D})", BoundGet.UniqueName + "(Text='f6c3b')"), null),
                ("collection action", "POST", BoundPath(accountSet, Many.UniqueName), """{"Text":"f6c3b"}"""),
                ("collection function", "GET", BoundPath(accountSet, ManyGet.UniqueName + "(Text='f6c3b')"), null),
                ("the action-echo", "POST", Api + EchoAction, """{"InText":"f6c3b batch echo"}"""),
                ("Recalculate", "POST", BoundPath($"{orderSet}({batchOrder:D})", RecalcAction), """{"Increment":1}"""),
                ("an unknown name", "POST", Api + "xt_f6c3b_nosuch", """{"Text":"f6c3b"}"""),
            ];
            async Task BatchAsync(string label, string body)
            {
                await dump.CaseAsync(label, HttpMethod.Post, Api + "$batch", body, batchType);
                dump.Text.Append(await world.OrdersAsync(batchOrder)).Append(await world.TaskSubjectsAsync());
                await world.ForgetTasksAsync();
            }
            foreach (var (label, method, url, body) in forms)
            {
                await BatchAsync($"a change set: {label} alone", InChangeSet(Part(method, url, body, "1")));
                await BatchAsync($"a batch request outside a change set: {label}", Outside(Part(method, url, body, "1")));
            }
            await BatchAsync("a change set: the action-echo, then a POST with an invalid value",
                InChangeSet(Part("POST", Api + EchoAction, """{"InText":"f6c3b batch echo rolled back"}""", "1"), failing));
            await BatchAsync("a change set: Recalculate, then a POST with an invalid value",
                InChangeSet(Part("POST", BoundPath($"{orderSet}({batchOrder:D})", RecalcAction), """{"Increment":1}""", "1"), failing));
            dump.Text.Append(await WebApiFileProbeTests.JobsAsync(kit, batchJobsBefore));
            await ForgetJobsAsync(kit, batchJobsBefore);

            dump.Section("organization service");
            var serviceAccount = await world.AccountAsync("service account");
            var serviceElastic = await world.ElasticRowAsync("service elastic row");
            var serviceOrder = await world.OrderAsync("service order", 10m);
            var serviceJobsBefore = await JobIdsAsync(kit);
            OrganizationRequest Text(string name, EntityReference? target = null)
            {
                var request = new OrganizationRequest(name) { ["Text"] = "f6c3b service" };
                if (target is not null) request["Target"] = target;
                return request;
            }
            IEnumerable<(string Label, Func<OrganizationService, Task<object>> Call)> Calls() =>
            [
                (Global.UniqueName, async s => await s.ExecuteAsync(Text(Global.UniqueName))),
                (GlobalGet.UniqueName, async s => await s.ExecuteAsync(Text(GlobalGet.UniqueName))),
                (Bound.UniqueName, async s => await s.ExecuteAsync(Text(Bound.UniqueName, new EntityReference("account", serviceAccount)))),
                (BoundGet.UniqueName, async s => await s.ExecuteAsync(Text(BoundGet.UniqueName, new EntityReference("account", serviceAccount)))),
                (Many.UniqueName, async s => await s.ExecuteAsync(Text(Many.UniqueName))),
                (ManyGet.UniqueName, async s => await s.ExecuteAsync(Text(ManyGet.UniqueName))),
                (All.UniqueName, async s => await s.ExecuteAsync(Text(All.UniqueName))),
                (None.UniqueName, async s => await s.ExecuteAsync(Text(None.UniqueName))),
                (Privileged.UniqueName, async s => await s.ExecuteAsync(Text(Privileged.UniqueName))),
                (EchoAction, async s => await s.ExecuteAsync(new OrganizationRequest(EchoAction) { ["InText"] = "f6c3b service echo" })),
                (RecalcAction, async s => await s.ExecuteAsync(new OrganizationRequest(RecalcAction)
                    { ["Target"] = new EntityReference(Order, serviceOrder), ["Increment"] = 1m })),
            ];
            dump.Text.Append("=== under the migration lock ===\n");
            var migrationLock = new Xrmd.Admin.Migration.MigrationLock();
            migrationLock.Set(run);
            var locked = new WebApiFileProbeTests(fx, output).LockedService(kit, migrationLock);
            foreach (var (label, call) in Calls())
                dump.Text.Append(label).Append(": ").Append(await WebApiFileProbeTests.OutcomeAsync(() => call(locked))).Append('\n');
            dump.Text.Append(await world.OrdersAsync(serviceOrder)).Append(await world.TaskSubjectsAsync());
            dump.Text.Append("=== in a change set ===\n");
            var (inSet, changeSet) = TestServices.NewOrganizationServiceInChangeSet(kit.Services, fx.AdminObjectId);
            try
            {
                await changeSet.BeginAsync(CancellationToken.None);
                foreach (var (label, call) in Calls())
                    dump.Text.Append(label).Append(": ").Append(await WebApiFileProbeTests.OutcomeAsync(() => call(inSet))).Append('\n');
                dump.Text.Append(ElasticBound.UniqueName).Append(" of a new_crgelastic row: ").Append(await WebApiFileProbeTests.OutcomeAsync(async () =>
                    await inSet.ExecuteAsync(Text(ElasticBound.UniqueName, new EntityReference(Elastic, serviceElastic))))).Append('\n');
            }
            finally
            {
                await changeSet.DisposeAsync();
            }
            dump.Text.Append("after the change set, not committed:\n").Append(await world.OrdersAsync(serviceOrder)).Append(await world.TaskSubjectsAsync());
            dump.Text.Append(await WebApiFileProbeTests.JobsAsync(kit, serviceJobsBefore));
            await StepsAsync(() => ForgetJobsAsync(kit, serviceJobsBefore), world.ForgetTasksAsync);

            dump.Section("names");
            var door = TestServices.NewOrganizationService(kit.Services, fx.AdminObjectId);
            async Task NameAsync(string name, bool http = true)
            {
                dump.Text.Append("--- ").Append(name).Append('\n');
                dump.Text.Append("SDK member: ").Append(await WebApiFileProbeTests.OutcomeAsync(async () => await kit.Admin.ExecuteAsync(Text(name)))).Append('\n');
                dump.Text.Append("model door: ").Append(await WebApiFileProbeTests.OutcomeAsync(async () => await door.ExecuteAsync(
                    new Xrmd.Model.Messages.Request { Name = name, Parameters = { ["Text"] = "f6c3b door" } }))).Append('\n');
                if (http) await dump.CaseAsync("Web API", HttpMethod.Post, Api + name, """{"Text":"f6c3b"}""");
            }
            await NameAsync(Global.UniqueName.ToUpperInvariant());
            await NameAsync(EchoAction.ToLowerInvariant());
            await NameAsync("xt_f6c3b_nosuch");
            await NameAsync("WhoAmI");
            try
            {
                foreach (var name in new[] { "CloneAsPatch", "CloneAsSolution", "LocalTimeFromUtcTime", "UtcTimeFromLocalTime", OutsideName })
                {
                    dump.Text.Append("--- a custom API named ").Append(name).Append(": ").Append(await WebApiFileProbeTests.OutcomeAsync(async () =>
                    {
                        var id = await kit.Admin.CreateAsync(new Entity("customapi")
                        {
                            ["uniquename"] = name, ["name"] = name, ["displayname"] = name, ["bindingtype"] = new OptionSetValue(0), ["isfunction"] = false,
                        });
                        world.Created.Add(id);
                        kit.Name(id, "customapi " + name);
                        return id;
                    })).Append('\n');
                    await NameAsync(name, http: false);
                }
            }
            finally
            {
                await ForgetApisAsync(kit, world.Created);
                world.Created.Clear();
            }

            dump.Text.Append("=== an API deleted after one call ===\n");
            await world.ApisAsync(Deleted);
            await dump.CaseAsync("the first call", HttpMethod.Post, Api + Deleted.UniqueName, """{"Text":"f6c3b"}""");
            var deleted = world.Apis[^1];
            await ForgetApisAsync(kit, [deleted]);
            world.Apis.Remove(deleted);
            kit.Services.GetRequiredService<CustomApiRegistry>().Invalidate();
            await NameAsync(Deleted.UniqueName);
        }
        finally
        {
            await StepsAsync(world.ForgetAsync, () => ForgetJobsAsync(kit, jobsAtStart));
        }
        CoreDump.AssertGolden("faults.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Faults_are_todays));
    }

    // ==== Answers_are_todays ========================================================================================================

    /// <summary>
    /// <c>answers.txt</c>: what each route answers, as the administrator and as a member with the privileges: the 204 of an API without
    /// response properties; the single Entity property (typed, untyped by <c>logicalentityname</c>, unset); the single EntityCollection
    /// property (set, unset); the <c>{name}Response</c> with a value of each type and with each property unset, through the action and the
    /// function; references with and without <c>@odata.type</c>; the outputs of the activated actions, with the rows read back.
    /// </summary>
    [Fact]
    public async Task Answers_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(fx, kit, 6000, 6199);
        var members = new Members(world);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await world.ForgetRangeAsync();
        var jobsAtStart = await JobIdsAsync(kit);
        try
        {
            await members.ArrangeAsync();
            await world.ApisAsync(None, EntityOne, EntityUntyped, Entities, All, AllGet, Refs);
            await world.PropertyAsync(EntityUntyped.UniqueName, "EntOut", 3, "account");
            await world.PropertyAsync(Refs.UniqueName, "RefAccOut", 5, "account");
            await world.EchoActionAsync();
            await world.RecalcActionAsync();
            var account = await world.AccountAsync("account");
            var accountSet = Set(kit, "account");
            foreach (var (who, objectId, tag) in members.Callers(fx).Take(2))
            {
                dump.Section(who);
                var order = await world.OrderAsync("order, " + tag, 10m);
                Task Post(string label, string path, string? body) => dump.CaseAsync(label, HttpMethod.Post, path, body, null, objectId, who);
                Task Get(string label, string path) => dump.CaseAsync(label, HttpMethod.Get, path, null, null, objectId, who);
                await Post("no response property", Api + None.UniqueName, """{"Text":"f6c3b"}""");
                await Post("a single Entity property, typed", Api + EntityOne.UniqueName, $$"""{"Ent":{{AccountJson(account, "f6c3b ent")}}}""");
                await Post("a single Entity property, typed, a record without its key", Api + EntityOne.UniqueName,
                    $$$"""{"Ent":{"@odata.type":"#{{{Ns}}}.contact","firstname":"f6c3b","lastname":"ent"}}""");
                await Post("a single Entity property of account", Api + EntityUntyped.UniqueName, $$"""{"Ent":{{AccountJson(account, "f6c3b ent")}}}""");
                await Post("a single Entity property of account, the record without @odata.type", Api + EntityUntyped.UniqueName,
                    $$$"""{"Ent":{"accountid":"{{{account:D}}}","name":"f6c3b"}}""");
                await Post("a single Entity property, unset", Api + EntityOne.UniqueName, "{}");
                await Post("a single EntityCollection property", Api + Entities.UniqueName,
                    $$"""{"Ents":[{{AccountJson(account, "f6c3b ents")}},{"@odata.type":"#{{Ns}}.contact","firstname":"f6c3b"}]}""");
                await Post("a single EntityCollection property, empty", Api + Entities.UniqueName, """{"Ents":[]}""");
                await Post("a single EntityCollection property, unset", Api + Entities.UniqueName, "{}");
                await Post("a value of each type", Api + All.UniqueName, AllBody(account));
                await Post("each property unset", Api + All.UniqueName, """{"Text":"f6c3b"}""");
                await Post("Decimal and Money as IEEE754 strings", Api + All.UniqueName, """{"Text":"f6c3b","Dec":"1.50","Cash":"3.50"}""");
                await dump.CaseAsync("Decimal and Money as IEEE754 strings with IEEE754Compatible=true", HttpMethod.Post, Api + All.UniqueName,
                    """{"Text":"f6c3b","Dec":"1.50","Cash":"3.50"}""", "application/json; IEEE754Compatible=true", objectId, who);
                await Get("the function, a value of each type", AllGetPath(account));
                await Get("the function, each property unset", $"{Api}{AllGet.UniqueName}(Text='f6c3b')");
                await Post("references with and without @odata.type", Api + Refs.UniqueName,
                    $$$"""{"Ref":{"@odata.id":"{{{accountSet}}}({{{account:D}}})"},"RefAcc":{"@odata.id":"{{{accountSet}}}({{{account:D}}})"}}""");
                await Post("the action-echo", Api + EchoAction, $$"""{"InText":"f6c3b echo, {{tag}}"}""");
                await Post("Recalculate", BoundPath($"{Set(kit, Order)}({order:D})", RecalcAction), """{"Increment":2.25}""");
                dump.Text.Append(await world.OrdersAsync(order)).Append(await world.TaskSubjectsAsync());
                await world.ForgetTasksAsync();
            }
        }
        finally
        {
            await StepsAsync(world.ForgetAsync, () => ForgetJobsAsync(kit, jobsAtStart));
        }
        CoreDump.AssertGolden("answers.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Answers_are_todays));
    }

    // ==== the routes on the model door ==============================================================================================

    /// <summary>The route classes of the custom API operations.</summary>
    private static readonly Type[] CustomApiRoutes = [typeof(Xrmd.WebApi.CustomApiEndpoints), typeof(Xrmd.WebApi.CustomApiJson)];

    /// <summary>
    /// The custom API route classes (<see cref="Xrmd.WebApi.CustomApiEndpoints"/>, <see cref="Xrmd.WebApi.CustomApiJson"/>), their nested
    /// types and the types the compiler made for them (the async members' state machines, the lambdas' closures) name no SDK type in any
    /// member's signature, field, property, event or local variable, by the walk of <c>WebApiComputeProbeTests.Compute_routes_name_no_sdk_type</c>.
    /// </summary>
    [Fact]
    public void Custom_api_routes_name_no_sdk_type()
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

        var found = new List<string>();
        var members = 0;
        // CustomApiJson has no async member (ODataResult.ExecuteAsync returns its Task directly), so only CustomApiEndpoints has state machines (S.2f6c3b, Decision 4).
        Nested(typeof(Xrmd.WebApi.CustomApiEndpoints)).Should().Contain(t => t.Name.Contains("d__", StringComparison.Ordinal),
            "the async members' state machines of CustomApiEndpoints are walked too");
        foreach (var route in CustomApiRoutes)
        {
            foreach (var type in Nested(route))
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
        }
        output.WriteLine($"members walked: {members}");
        members.Should().BeGreaterThanOrEqualTo(CustomApiMembersFloor, "every member of the custom API routes is walked");
        found.Distinct().Should().BeEmpty("the custom API routes run on the model door and the model values");
    }

    /// <summary>The number of members <see cref="Custom_api_routes_name_no_sdk_type"/> walks, as measured when the routes moved to the door.</summary>
    private const int CustomApiMembersFloor = 117;

    /// <summary>
    /// Every request <c>CustomApiEndpoints</c> can send for the arrangement (its private <c>DoorRequest</c> of each API, and of each
    /// activated action as <see cref="Xrmd.WebApi.CustomApiEndpoints.AsCustomApi"/> makes it, with no parameter) is named by the definition
    /// and taken past the name filter of the organization service's model door (the host's, from a request scope of the administrator): it
    /// is never answered with the door's <see cref="NotSupportedException"/>. Ids 6200 to 6249.
    /// </summary>
    [Fact]
    public async Task Custom_api_routes_send_only_door_names()
    {
        await using var kit = await StartAsync(fx);
        var world = new World(fx, kit, 6200, 6249);
        await world.ForgetRangeAsync();
        var jobsAtStart = await JobIdsAsync(kit);
        try
        {
            TestApi[] apis = [Global, GlobalGet, Bound, BoundGet, Many, ManyGet, ElasticBound, ElasticGet, All, AllGet, EntityOne, EntityUntyped, Entities,
                Refs, None, NoneGet, Tagged, Privileged];
            await world.ApisAsync(apis);
            await world.EchoActionAsync();
            await world.RecalcActionAsync();
            var registry = kit.Services.GetRequiredService<CustomApiRegistry>();
            var actions = await kit.Services.GetRequiredService<Xrmd.Pipeline.Workflows.IActivatedActions>().GetAsync(default);
            var definitions = new List<CustomApiDefinition>();
            foreach (var api in apis) definitions.Add(await registry.FindAsync(api.UniqueName, default) ?? throw new InvalidOperationException(api.UniqueName));
            foreach (var message in new[] { EchoAction, RecalcAction })
                definitions.Add(Xrmd.WebApi.CustomApiEndpoints.AsCustomApi(actions.Single(a => string.Equals(a.Message, message, StringComparison.Ordinal))));

            var doorRequest = typeof(Xrmd.WebApi.CustomApiEndpoints).GetMethod("DoorRequest", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static,
                null, [typeof(CustomApiDefinition), typeof(Xrmd.Model.Messages.ParameterBag)], null);
            doorRequest.Should().NotBeNull("CustomApiEndpoints builds its requests in DoorRequest");
            foreach (var definition in definitions)
            {
                var request = (Xrmd.Model.Messages.Request)doorRequest!.Invoke(null, [definition, new Xrmd.Model.Messages.ParameterBag()])!;
                request.Name.Should().Be(definition.UniqueName);
                var fault = await OrganizationCustomApiDoorTests.AsCallerAsync<Exception?>(kit, fx.AdminObjectId, async (service, _) =>
                {
                    try
                    {
                        await service.ExecuteAsync(request);
                        return null;
                    }
                    catch (Exception ex)
                    {
                        return ex;
                    }
                });
                (fault is NotSupportedException).Should().BeFalse("the door takes '{0}' (answered {1})", definition.UniqueName, fault?.GetType().Name ?? "no fault");
            }
        }
        finally
        {
            await StepsAsync(world.ForgetAsync, () => ForgetJobsAsync(kit, jobsAtStart));
        }
    }
}
