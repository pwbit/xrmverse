using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Admin.Migration;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Registration;
using Xrmd.Pipeline.Workflows;
using Xrmd.Security;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;
using Probe = Xrmd.Integration.Tests.WebApiCustomApiProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c3b: the organization service's model door (<see cref="OrganizationService.ExecuteAsync(ModelRequest, CancellationToken)"/>)
/// takes the names of the custom API catalog (the custom APIs and the activated actions, compared ordinal) and answers as
/// <c>ExecuteAsync(OrganizationRequest)</c> answers the plain <see cref="OrganizationRequest"/> the Web API's routes send today. Each case
/// runs twice, once through the SDK member and once through the door with the model twin of a fresh copy of the same request
/// (<see cref="SdkMessages.ToModel(OrganizationRequest)"/>); both runs must write the same text: the answer (the SDK answer read into the
/// model) or the fault, the request after the call (the SDK caller's request read into the model, the door's model request), the
/// <c>ContextDumpPlugin</c> dumps, the webhook bodies, the queued jobs, the orders and the tasks read back. The service is the host's
/// (taken from a request scope of the caller, so the door has the host's catalog); under the migration lock it is one of the test's own
/// with a test-owned <see cref="MigrationLock"/> and the host's <see cref="CustomApiRegistry"/> and <see cref="IActivatedActions"/>.
/// The world (the APIs and actions, two members, their roles, the webhook endpoint and the migration run; ids 7000 to 7049) is shared by
/// both runs, as an API name exists once. Every row a case uses is made fresh for each run and removed after it (case n of the SDK
/// member's run takes the four ids from 7050 + 4 n, of the door's from 8050 + 4 n; 8000 to 8049 belong to
/// <see cref="Catalog_names_pass_the_door_filter"/>), each id named by its role, so the two runs compare equal when they behave alike.
/// </summary>
[Collection("xrmd")]
public sealed class OrganizationCustomApiDoorTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Order = Probe.Order, Elastic = Probe.Elastic;
    private static readonly TestApi Global = Probe.Global, GlobalGet = Probe.GlobalGet, Bound = Probe.Bound, BoundGet = Probe.BoundGet,
        Many = Probe.Many, ManyGet = Probe.ManyGet, ElasticBound = Probe.ElasticBound, ElasticGet = Probe.ElasticGet, All = Probe.All,
        AllGet = Probe.AllGet, EntityOne = Probe.EntityOne, EntityUntyped = Probe.EntityUntyped, Entities = Probe.Entities, Refs = Probe.Refs,
        None = Probe.None, NoneGet = Probe.NoneGet, Tagged = Probe.Tagged, Privileged = Probe.Privileged;
    private const string EchoAction = Probe.EchoAction, RecalcAction = Probe.RecalcAction;

    /// <summary>The value of the GUID parameters (as the probes give it).</summary>
    private static readonly Guid GuidValue = new("d0d0d0d0-0000-4000-8000-0000f6c3b0b0");

    /// <summary>The ids of a run of one case: <c>Span</c> ids from the lane's start plus <c>Span</c> times the case's rank.</summary>
    private const int Span = 4, SdkLane = 7050, DoorLane = 8050, Cases = (7999 - SdkLane + 1) / Span;

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    private string Normalize(CoreScenarioKit kit, string text) => new Probe(fx, output).Normalize(kit, text);

    // ==== the cases ==================================================================================================================

    /// <summary>
    /// The state of one run of a case: its own range of fixed ids (<see cref="Probe.World"/>, removed after the run), the rows its
    /// arrangement made (each taken when first asked for) and the steps it registered.
    /// </summary>
    private sealed class Run(Probe.World world)
    {
        private Guid? _account, _other, _unknown, _missing, _elastic, _order;

        public Probe.World World => world;

        public List<Guid> Steps { get; } = [];

        public List<Guid> Orders { get; } = [];

        public Guid Account => _account ?? throw new InvalidOperationException("The case did not arrange its account.");

        public Guid Other => _other ?? throw new InvalidOperationException("The case did not arrange its other account.");

        public Guid ElasticRow => _elastic ?? throw new InvalidOperationException("The case did not arrange its new_crgelastic row.");

        public Guid OrderRow => _order ?? throw new InvalidOperationException("The case did not arrange its order.");

        /// <summary>An id of a row of an unknown table (no row is made).</summary>
        public Guid Unknown => _unknown ??= world.Take("row of an unknown table");

        /// <summary>An id of no row.</summary>
        public Guid Missing => _missing ??= world.Take("missing row");

        public async Task AccountAsync() => _account = await world.AccountAsync("account");

        public async Task OtherAsync() => _other = await world.AccountAsync("other account");

        public async Task ElasticAsync() => _elastic = await world.ElasticRowAsync("elastic row");

        public async Task OrderAsync()
        {
            _order = await world.OrderAsync("order", 10m);
            Orders.Add(_order.Value);
        }
    }

    /// <summary>
    /// Who calls: the administrator, a member with the privileges, a member without them, the non-member, the administrator in an open
    /// change set, or the administrator while the organization is locked for a migration.
    /// </summary>
    private enum Who
    {
        Admin,
        Member,
        Other,
        NonMember,
        ChangeSet,
        Locked,
    }

    /// <summary>
    /// A case: the SDK request as the route builds it, whether the SDK run faults (a guard that keeps the table meaningful), the
    /// arrangement, the caller, and a text the door's answer must hold (the output a post-operation step replaced).
    /// </summary>
    private sealed record ApiCase(string Name, Func<Run, OrganizationRequest> Sdk, bool Faults, Func<Run, Task>? Arrange = null,
        Who Who = Who.Admin, string? Holds = null);

    /// <summary>The shared world: the fixed ids, the members, the webhook endpoint and the migration run.</summary>
    private sealed class World(Probe.World ids, Probe.Members members, Guid endpoint, Guid lockRun)
    {
        private int _cases;

        public Probe.World Ids => ids;

        public Probe.Members Members => members;

        public Guid Endpoint => endpoint;

        public Guid LockRun => lockRun;

        /// <summary>The rank of the next case: both of its runs take the ids of that rank in their lane.</summary>
        public int NextCase()
        {
            if (_cases >= Cases)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Case {_cases} is past the end of the lanes."));
            return _cases++;
        }
    }

    // ==== the services ===============================================================================================================

    /// <summary>
    /// Runs <paramref name="call"/> on the host's organization service and change set of a request scope whose caller has the Entra
    /// object id <paramref name="objectId"/> (the HTTP context of the scope carries its <c>oid</c> claim).
    /// </summary>
    internal static async Task<T> AsCallerAsync<T>(CoreScenarioKit kit, Guid objectId, Func<OrganizationService, ChangeSet, Task<T>> call)
    {
        var accessor = kit.Services.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", objectId.ToString())], "test")),
        };
        try
        {
            await using var scope = kit.Services.CreateAsyncScope();
            return await call(scope.ServiceProvider.GetRequiredService<OrganizationService>(), scope.ServiceProvider.GetRequiredService<ChangeSet>());
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    /// <summary>
    /// An organization service of the administrator, as <see cref="TestServices.NewOrganizationService"/> makes one, holding
    /// <paramref name="migrationLock"/> (set on an instance of its own, so the shared organization is never locked) and the host's
    /// custom API catalog.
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
            migrationLock: migrationLock, customApis: sp.GetRequiredService<CustomApiRegistry>(), activatedActions: sp.GetRequiredService<IActivatedActions>());
    }

    // ==== a run ======================================================================================================================

    /// <summary>
    /// One run of a case: the case's arrangement in the run's own range of ids, then the call and the answer or the fault, the request
    /// after the call, the dumps, the webhook bodies, the queued jobs, the orders and the tasks read back, normalised. The dumps, jobs,
    /// steps, rows and tasks the run made are removed after it. <c>Answer</c> is the answer's own text alone (empty for a fault),
    /// normalised: what <see cref="ApiCase.Holds"/> is checked against.
    /// </summary>
    private async Task<(string Text, string Answer)> RunAsync(CoreScenarioKit kit, World w, int rank, ApiCase c, bool door,
        WebhookDeliveryTests.Receiver? receiver)
    {
        var arranged = await DumpIdsAsync(kit);
        var jobsArranged = await JobIdsAsync(kit);
        var first = (door ? DoorLane : SdkLane) + rank * Span;
        var run = new Run(new Probe.World(fx, kit, first, first + Span - 1));
        try
        {
            if (c.Arrange is not null) await c.Arrange(run);
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            kit.Cache.Invalidate();
            var dumpsBefore = await DumpIdsAsync(kit);
            var jobsBefore = await JobIdsAsync(kit);
            while (receiver is not null && receiver.Requests.TryDequeue(out _)) { }
            var sdkRequest = door ? null : c.Sdk(run);
            var modelRequest = door ? c.Sdk(run).ToModel() : null;
            var text = new StringBuilder();
            async Task<ModelResponse?> CallAsync(OrganizationService service)
            {
                if (door) return await service.ExecuteAsync(modelRequest!);
                return (await service.ExecuteAsync(sdkRequest!)).ToModel();
            }
            ModelResponse? answer = null;
            try
            {
                answer = c.Who switch
                {
                    Who.Locked => await CallAsync(LockedService(kit, Locked(w))),
                    Who.ChangeSet => await AsCallerAsync(kit, fx.AdminObjectId, async (service, changeSet) =>
                    {
                        await changeSet.BeginAsync(CancellationToken.None);
                        try
                        {
                            return await CallAsync(service);
                        }
                        finally
                        {
                            await changeSet.DisposeAsync();
                        }
                    }),
                    _ => await AsCallerAsync(kit, ObjectId(w, c.Who), (service, _) => CallAsync(service)),
                };
            }
            catch (Exception ex)
            {
                text.Append("fault: ").Append(FaultText(Unwrap(ex))).Append('\n');
            }
            var answerText = answer is null ? "" : CoreDump.ValueText("answer", answer, fixedDates: true);
            text.Append(answerText);
            // The SDK caller's request after the call, read into the model; the door's model request.
            text.Append(CoreDump.ValueText("request after the call", door ? modelRequest! : sdkRequest!.ToModel(), fixedDates: true));
            text.Append(await DumpsAsync(kit, dumpsBefore));
            if (receiver is not null)
            {
                var bodies = receiver.Requests.ToList();
                text.Append("webhook bodies: ").Append(I(bodies.Count)).Append('\n');
                foreach (var received in bodies) text.Append(Indent(Payload(received.Text, sortKeyValues: false), 4));
                receiver.Errors.Should().BeEmpty();
            }
            text.Append(await WebApiFileProbeTests.JobsAsync(kit, jobsBefore));
            if (run.Orders.Count > 0) text.Append(await run.World.OrdersAsync([.. run.Orders]));
            text.Append(await run.World.TaskSubjectsAsync());
            return (Normalize(kit, text.ToString()), Normalize(kit, answerText));
        }
        finally
        {
            await StepsAsync(
                () => ForgetDumpsAsync(kit, arranged),
                () => ForgetJobsAsync(kit, jobsArranged),
                () => ForgetRegistrationsAsync(kit, run.Steps, []),
                run.World.ForgetAsync);
        }
    }

    private Guid ObjectId(World w, Who who) => who switch
    {
        Who.Member => w.Members.MemberOid,
        Who.Other => w.Members.OtherOid,
        Who.NonMember => NonMember,
        _ => fx.AdminObjectId,
    };

    private static MigrationLock Locked(World w)
    {
        var migrationLock = new MigrationLock();
        migrationLock.Set(w.LockRun);
        return migrationLock;
    }

    /// <summary>Runs every case of a section through the SDK member, then through the door, appending each difference.</summary>
    private async Task CompareAsync(CoreScenarioKit kit, World w, string section, IReadOnlyList<ApiCase> cases, StringBuilder differences,
        WebhookDeliveryTests.Receiver? receiver = null)
    {
        foreach (var c in cases)
        {
            var rank = w.NextCase();
            var (sdk, _) = await RunAsync(kit, w, rank, c, door: false, receiver);
            var (door, doorAnswer) = await RunAsync(kit, w, rank, c, door: true, receiver);
            output.WriteLine($"=== {section}: {c.Name} ===\n{sdk}");
            if (sdk.StartsWith("fault: ", StringComparison.Ordinal) != c.Faults)
                differences.Append("=== ").Append(section).Append(": ").Append(c.Name).Append(" ===\nthe SDK run ")
                    .Append(c.Faults ? "answers" : "faults").Append(", against the case's arrangement:\n").Append(sdk);
            if (sdk != door)
                differences.Append("=== ").Append(section).Append(": ").Append(c.Name).Append(" ===\n--- SDK member\n").Append(sdk)
                    .Append("--- model door\n").Append(door);
            // The answer's own text only: the dump at 40 of the steps section also shows the replaced output.
            if (c.Holds is { } holds && !doorAnswer.Contains(holds, StringComparison.Ordinal))
                differences.Append("=== ").Append(section).Append(": ").Append(c.Name).Append(" ===\nthe door's answer does not hold ")
                    .Append(holds).Append(":\n").Append(doorAnswer);
        }
    }

    // ==== the requests, as the routes build them ======================================================================================

    /// <summary>A plain request of <paramref name="name"/> with <paramref name="parameters"/> in order (the route's order: the body's, then <c>tag</c>, then <c>Target</c>).</summary>
    private static OrganizationRequest Plain(string name, params (string Key, object? Value)[] parameters)
    {
        var request = new OrganizationRequest(name);
        foreach (var (key, value) in parameters) request[key] = value;
        return request;
    }

    /// <summary>A record of <c>account</c> as the route reads it from a body: the key, also as <c>Id</c>, and a name.</summary>
    private static Entity AccountRecord(Guid id, string name) => new("account", id) { ["accountid"] = id, ["name"] = name };

    /// <summary>
    /// <see cref="All"/>'s parameters with a value of each type, in the order of the body the probes send (<c>AllBody</c>), as the route
    /// reads them.
    /// </summary>
    private static (string, object?)[] AllValues(Guid account) =>
    [
        ("Bool", true), ("Date", new DateTime(2015, 7, 15, 5, 30, 0, DateTimeKind.Utc)), ("Dec", 1.50m), ("Ent", AccountRecord(account, "f6c3b ent")),
        ("Ents", new EntityCollection([AccountRecord(account, "f6c3b ents"), new Entity("contact") { ["firstname"] = "f6c3b" }])),
        ("Ref", new EntityReference("account", account)), ("Flt", 2.5), ("Int", 42), ("Cash", new Money(3.50m)), ("Pick", new OptionSetValue(2)),
        ("Text", "f6c3b all"), ("Texts", new[] { "a", "b" }), ("Id", GuidValue),
    ];

    /// <summary>
    /// <see cref="AllGet"/>'s parameters with a value of each type, in the order of the function's parameter list the probes send
    /// (<c>AllGetPath</c>: inline values, then the aliases), as the route reads them (the alias collection names its table).
    /// </summary>
    private static (string, object?)[] AllGetValues(Guid account) =>
    [
        ("Bool", true), ("Date", new DateTime(2015, 7, 15, 5, 30, 0, DateTimeKind.Utc)), ("Dec", 1.50m), ("Flt", 2.5), ("Int", 42),
        ("Cash", new Money(3.50m)), ("Pick", new OptionSetValue(2)), ("Text", "f6c3b all"), ("Id", GuidValue), ("Texts", new[] { "a", "b" }),
        ("Ref", new EntityReference("account", account)), ("Ent", AccountRecord(account, "f6c3b ent")),
        ("Ents", new EntityCollection([AccountRecord(account, "f6c3b ents")]) { EntityName = "account" }),
    ];

    // ==== Door_answers_like_the_sdk_edge_for_custom_apis ===========================================================================

    /// <summary>
    /// S.2f6c3b, Decisions 2 to 4. Section <c>contexts</c>: <c>ContextDumpPlugin</c> at 10, 20 and 40 (rank 1), a webhook step at 40
    /// (rank 3) and an asynchronous step at 40 (rank 5) on each API and activated action of the world; as the administrator, the global,
    /// entity-bound (an <c>account</c> and a <c>new_crgelastic</c> row) and collection-bound actions and functions, <c>xt_f6c3b_all</c>
    /// with a value of each type and <c>tag</c>, with the required parameter only, with it given null, with undeclared parameters, and
    /// <c>xt_f6c3b_allget</c> with the function's values; the action-echo with and without <c>Customer</c> and Recalculate on an order.
    /// Section <c>faults</c> (the steps of <c>contexts</c> still registered): as each caller (the administrator, a member with the
    /// privileges, one without them and the non-member), the valid calls and the calls that differ from them by one (a value of another
    /// type, a required parameter left out or null, an undeclared parameter, two names that differ in case, a <c>Target</c> of another
    /// table, missing, of no row or on a global API, <c>tag</c>, an Entity of another table, an API without response properties); then
    /// each API and action in an open change set (with the API bound to <c>new_crgelastic</c>) and while the organization is locked for a
    /// migration, as the administrator. Section <c>steps</c>: <c>BridgeProbePlugin</c> at 20 replacing an input (a String, an
    /// EntityReference, an Entity, an input of each action) or at 40 replacing an output (the single Entity property with a row of a known
    /// and of an unknown table, a string and null; the single EntityCollection property; each property of the multi-property answer and a
    /// value of the wrong type; the output of each action), with a <c>ContextDumpPlugin</c> at 40 (rank 2); the door's answer holds the
    /// replaced output. Section <c>answers</c>: as the administrator and as the member, each answer shape of the probes.
    /// </summary>
    [Fact]
    public async Task Door_answers_like_the_sdk_edge_for_custom_apis()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await Probe.StartAsync(fx);
        var ids = new Probe.World(fx, kit, 7000, 7049);
        var members = new Probe.Members(ids);
        var w = new World(ids, members, ids.Take("endpoint"), ids.Take("migration run"));
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        await StepsAsync(new Probe.World(fx, kit, 7000, 8999).ForgetRangeAsync, () => ForgetEndpointAsync(kit, w.Endpoint));
        var dumpsAtStart = await DumpIdsAsync(kit);
        var jobsAtStart = await JobIdsAsync(kit);
        var differences = new StringBuilder();
        try
        {
            await members.ArrangeAsync();
            // The dump step writes its log as the caller: both members may create and read pb_pipe2log.
            foreach (var role in new[] { members.MemberRole, members.OtherRole })
                foreach (var privilege in new[] { "prvCreatepb_Pipe2Log", "prvReadpb_Pipe2Log" })
                    await TestSql.ExecAsync(kit.ConnectionString, """
                        INSERT INTO data.roleprivileges (roleprivilegesid, roleid, privilegeid, privilegedepthmask, createdon, modifiedon, statecode, statuscode)
                        VALUES (NEWID(), @role, @privilege, @depth, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)
                        """, ("@role", role), ("@privilege", PrivilegeNames.IdOf(privilege)), ("@depth", (int)DepthMask.Global));
            kit.Cache.Invalidate();
            TestApi[] contextApis = [Global, GlobalGet, Bound, BoundGet, Many, ManyGet, ElasticBound, ElasticGet, All, AllGet];
            await ids.ApisAsync([.. contextApis, EntityOne, EntityUntyped, Entities, Refs, None, NoneGet, Tagged, Privileged]);
            await ids.PropertyAsync(EntityUntyped.UniqueName, "EntOut", 3, "account");
            await ids.PropertyAsync(Refs.UniqueName, "RefAccOut", 5, "account");
            await ids.EchoActionAsync();
            await ids.RecalcActionAsync();
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var registry = kit.Services.GetRequiredService<StepRegistry>();

            // ---- the arrangements (as the administrator) -------------------------------------------------------------------------
            static Task WithAccount(Run r) => r.AccountAsync();
            static Task WithElastic(Run r) => r.ElasticAsync();
            static Task WithOrder(Run r) => r.OrderAsync();
            static async Task WithAccounts(Run r)
            {
                await r.AccountAsync();
                await r.OtherAsync();
            }
            static EntityReference AccountOf(Run r) => new("account", r.Account);
            static EntityReference OrderOf(Run r) => new(Order, r.OrderRow);
            static OrganizationRequest Text(TestApi api, string text = "f6c3b") => Plain(api.UniqueName, ("Text", text));
            static OrganizationRequest Echo(string text) => Plain(EchoAction, ("InText", text));
            static OrganizationRequest Recalc(Run r, decimal increment) => Plain(RecalcAction, ("Increment", increment), ("Target", OrderOf(r)));

            // ---- contexts --------------------------------------------------------------------------------------------------------
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, Probe.DumpType);
            types.Add(dumpType);
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, w.Endpoint)
            {
                ["name"] = "f6c3b door hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6c3b-d00r",
            });
            var contextSteps = new List<Guid>();
            foreach (var message in contextApis.Select(a => a.UniqueName).Append(EchoAction).Append(RecalcAction))
            {
                foreach (var stage in new[] { 10, 20, 40 })
                    contextSteps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, stage, rank: 1, config: TestEntities.PipeLog2));
                contextSteps.Add(await WebApiActionProbeTests.WebhookStepAsync(kit, w.Endpoint, message, 3));
                contextSteps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, 40, mode: 1, rank: 5, config: TestEntities.PipeLog2));
            }
            steps.AddRange(contextSteps);
            registry.Invalidate();
            await CompareAsync(kit, w, "contexts", [
                new("global action", _ => Text(Global, "f6c3b global"), false),
                new("global function", _ => Text(GlobalGet, "f6c3b inline"), false),
                new("bound action on account", r => Plain(Bound.UniqueName, ("Text", "f6c3b bound"), ("Target", AccountOf(r))), false, WithAccount),
                new("bound function on account", r => Plain(BoundGet.UniqueName, ("Text", "f6c3b bound"), ("Target", AccountOf(r))), false, WithAccount),
                new("bound action on new_crgelastic", r => Plain(ElasticBound.UniqueName, ("Text", "f6c3b elastic"), ("Target", new EntityReference(Elastic, r.ElasticRow))),
                    false, WithElastic),
                new("bound function on new_crgelastic", r => Plain(ElasticGet.UniqueName, ("Text", "f6c3b elastic"), ("Target", new EntityReference(Elastic, r.ElasticRow))),
                    false, WithElastic),
                new("collection action", _ => Text(Many, "f6c3b many"), false),
                new("collection function", _ => Text(ManyGet, "f6c3b many"), false),
                new("each type given, and tag", r => Plain(All.UniqueName, [.. AllValues(r.Account), ("tag", "f6c3b-tag")]), false, WithAccount),
                new("each optional parameter left out", _ => Text(All, "f6c3b required only"), false),
                new("the required parameter given null", _ => Plain(All.UniqueName, ("Text", null)), true),
                new("undeclared parameters (a string and an object)", _ => Plain(All.UniqueName, ("Text", "f6c3b"), ("Extra", "f6c3b extra"), ("Other", "{\"a\":1}")),
                    true),
                new("the function, a value of each type", r => Plain(AllGet.UniqueName, AllGetValues(r.Account)), false, WithAccount),
                new("the action-echo", _ => Echo("f6c3b echo"), false),
                new("the action-echo with Customer", r => Plain(EchoAction, ("InText", "f6c3b echo customer"), ("Customer", AccountOf(r))),
                    false, WithAccount),
                new("Recalculate bound to an order", r => Recalc(r, 2.5m), false, WithOrder),
            ], differences, receiver);

            // ---- faults (the steps of contexts stay registered) ------------------------------------------------------------------
            var faults = new List<ApiCase>();
            foreach (var who in new[] { Who.Admin, Who.Member, Who.Other, Who.NonMember })
            {
                var prefix = who switch
                {
                    Who.Admin => "the administrator: ",
                    Who.Member => "a member with the privileges: ",
                    Who.Other => "a member without the privileges: ",
                    _ => "the non-member: ",
                };
                // Faults when the call fails for every caller (fails), for the member without the privileges (other) or for the non-member alone.
                ApiCase Case(string name, Func<Run, OrganizationRequest> sdk, bool fails, Func<Run, Task>? arrange = null, bool other = false) =>
                    new(prefix + name, sdk, fails || who == Who.NonMember || (other && who == Who.Other), arrange, who);
                faults.AddRange([
                    Case("global action", _ => Text(Global), false),
                    Case("global function", _ => Text(GlobalGet), false),
                    Case("bound action", r => Plain(Bound.UniqueName, ("Text", "f6c3b"), ("Target", AccountOf(r))), false, WithAccount),
                    Case("bound function", r => Plain(BoundGet.UniqueName, ("Text", "f6c3b"), ("Target", AccountOf(r))), false, WithAccount),
                    Case("collection action", _ => Text(Many), false),
                    Case("collection function", _ => Text(ManyGet), false),
                    Case("an API with an execute privilege", _ => Text(Privileged), false, other: true),
                    Case("the action-echo", _ => Echo("f6c3b echo, " + prefix.TrimEnd(' ', ':')), false, other: true),
                    Case("Recalculate", r => Recalc(r, 1m), false, WithOrder, other: true),
                    Case("Recalculate without Increment", r => Plain(RecalcAction, ("Target", OrderOf(r))), true, WithOrder),
                    Case("the action-echo, an undeclared parameter", _ => Plain(EchoAction, ("InText", "f6c3b"), ("Extra", "1")), true),
                    Case("every type, a string for an Integer", _ => Plain(All.UniqueName, ("Text", "f6c3b"), ("Int", "42")), true),
                    Case("every type, an Integer for a Picklist", _ => Plain(All.UniqueName, ("Text", "f6c3b"), ("Pick", 2)), true),
                    Case("every type, a decimal for Money", _ => Plain(All.UniqueName, ("Text", "f6c3b"), ("Cash", 3.5m)), true),
                    Case("every type, an Entity for an EntityReference", r => Plain(All.UniqueName, ("Text", "f6c3b"), ("Ref", AccountRecord(r.Account, "f6c3b"))),
                        true, WithAccount),
                    Case("the required parameter given null", _ => Plain(All.UniqueName, ("Text", null)), true),
                    Case("the required parameter left out", _ => Plain(All.UniqueName, ("Int", 1)), true),
                    Case("an undeclared parameter", _ => Plain(All.UniqueName, ("Text", "f6c3b"), ("Extra", "x")), true),
                    Case("two parameters that differ in case", _ => Plain(All.UniqueName, ("Text", "f6c3b"), ("text", "x")), true),
                    Case("a Target of another table on an entity-bound API", r => Plain(Bound.UniqueName, ("Text", "f6c3b"), ("Target", new EntityReference("contact", r.Missing))),
                        true),
                    Case("no Target on an entity-bound API", _ => Text(Bound), true),
                    Case("a Target of a row that does not exist", r => Plain(Bound.UniqueName, ("Text", "f6c3b"), ("Target", new EntityReference("account", r.Missing))),
                        false),
                    Case("a Target on a global API", r => Plain(Global.UniqueName, ("Text", "f6c3b"), ("Target", AccountOf(r))), true, WithAccount),
                    Case("tag on an API that does not declare it", _ => Plain(Global.UniqueName, ("Text", "f6c3b"), ("tag", "f6c3b-tag")), false),
                    Case("an API declaring tag, tag given", _ => Plain(Tagged.UniqueName, ("Text", "f6c3b"), ("tag", "x")), false),
                    Case("an Entity of another table than the parameter's", _ => Plain(EntityUntyped.UniqueName, ("Ent", new Entity("contact") { ["firstname"] = "f6c3b" })),
                        true),
                    Case("an action without response properties", _ => Text(None), false),
                    Case("a function without response properties", _ => Text(NoneGet), false),
                    Case("the bound action on another table", r => Plain(RecalcAction, ("Increment", 1m), ("Target", AccountOf(r))), true, WithAccount),
                ]);
            }
            // Each in an open change set (rolled back), then while the organization is locked for a migration, as the administrator.
            foreach (var who in new[] { Who.ChangeSet, Who.Locked })
            {
                var prefix = who == Who.ChangeSet ? "a change set: " : "locked: ";
                var locked = who == Who.Locked;
                ApiCase Case(string name, Func<Run, OrganizationRequest> sdk, Func<Run, Task>? arrange = null) => new(prefix + name, sdk, locked, arrange, who);
                faults.AddRange([
                    Case(Global.UniqueName, _ => Text(Global)),
                    Case(GlobalGet.UniqueName, _ => Text(GlobalGet)),
                    Case(Bound.UniqueName, r => Plain(Bound.UniqueName, ("Text", "f6c3b"), ("Target", AccountOf(r))), WithAccount),
                    Case(BoundGet.UniqueName, r => Plain(BoundGet.UniqueName, ("Text", "f6c3b"), ("Target", AccountOf(r))), WithAccount),
                    Case(Many.UniqueName, _ => Text(Many)),
                    Case(ManyGet.UniqueName, _ => Text(ManyGet)),
                    Case(All.UniqueName, _ => Text(All)),
                    Case(None.UniqueName, _ => Text(None)),
                    Case(Privileged.UniqueName, _ => Text(Privileged)),
                    Case(EchoAction, _ => Echo("f6c3b service echo")),
                    Case(RecalcAction, r => Recalc(r, 1m), WithOrder),
                ]);
            }
            faults.Add(new("a change set: " + ElasticBound.UniqueName + " of a new_crgelastic row",
                r => Plain(ElasticBound.UniqueName, ("Text", "f6c3b"), ("Target", new EntityReference(Elastic, r.ElasticRow))), true, WithElastic, Who.ChangeSet));
            await CompareAsync(kit, w, "faults", faults, differences, receiver);
            await ForgetRegistrationsAsync(kit, contextSteps, []);
            steps.RemoveAll(contextSteps.Contains);

            // ---- steps -----------------------------------------------------------------------------------------------------------
            var bridgeType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, Probe.BridgeType);
            types.Add(bridgeType);
            Func<Run, Task> WithStep(Func<Run, Task>? arrange, string message, int stage, string config) => async r =>
            {
                if (arrange is not null) await arrange(r);
                var replaced = config.Replace("{other}", config.Contains("{other}", StringComparison.Ordinal) ? r.Other.ToString("D") : "", StringComparison.Ordinal)
                    .Replace("{unknown}", config.Contains("{unknown}", StringComparison.Ordinal) ? r.Unknown.ToString("D") : "", StringComparison.Ordinal);
                r.Steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, bridgeType, message, null, stage, rank: 1, config: replaced));
                r.Steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, 40, rank: 2, config: TestEntities.PipeLog2));
            };
            var stepCases = new List<ApiCase>
            {
                new("input|Text at 20: " + Global.UniqueName, _ => Text(Global, "f6c3b global"), false,
                    WithStep(null, Global.UniqueName, 20, "input|Text=string:f6c3b replaced"), Holds: "f6c3b replaced"),
                new("input|Ref at 20: " + All.UniqueName, r => Plain(All.UniqueName, AllValues(r.Account)), false,
                    WithStep(WithAccounts, All.UniqueName, 20, "input|Ref=reference:account,{other}")),
                new("input|Ent at 20: " + All.UniqueName, r => Plain(All.UniqueName, AllValues(r.Account)), false,
                    WithStep(WithAccounts, All.UniqueName, 20, "input|Ent=record:account,{other}")),
                new("input|InText at 20: " + EchoAction, _ => Echo("f6c3b echo"), false,
                    WithStep(null, EchoAction, 20, "input|InText=string:f6c3b replaced echo")),
                new("input|Increment at 20: " + RecalcAction, r => Recalc(r, 2.5m), false,
                    WithStep(WithOrder, RecalcAction, 20, "input|Increment=decimal:5")),
            };
            static OrganizationRequest EntityCall(Run r) => Plain(EntityOne.UniqueName, ("Ent", AccountRecord(r.Account, "f6c3b ent")));
            foreach (var (config, holds, fails) in new (string, string?, bool)[]
                     {
                         ("output|EntOut=record:account,{other}", "other account", false), ("output|EntOut=record:account,{other},text", "other account", false),
                         ("output|EntOut=record:new_f6c3bnosuch,{unknown},lookup,choices,aliased,referencearray,optionarray,moneyarray,objectarray",
                             "row of an unknown table", false),
                         ("output|EntOut=string:not a record", null, true), ("output|EntOut=null:", null, false),
                     })
                stepCases.Add(new($"{config} at 40: {EntityOne.UniqueName}", EntityCall, fails,
                    WithStep(WithAccounts, EntityOne.UniqueName, 40, config), Holds: holds));
            static OrganizationRequest EntitiesCall(Run r) => Plain(Entities.UniqueName, ("Ents", new EntityCollection([AccountRecord(r.Account, "f6c3b ents")])));
            foreach (var (config, holds, fails) in new (string, string?, bool)[]
                     {
                         ("output|EntsOut=records:account,{other}", "other account", false),
                         ("output|EntsOut=records:new_f6c3bnosuch,{unknown},lookup,choices,aliased,referencearray", "row of an unknown table", false),
                         ("output|EntsOut=record:account,{other}", null, true), ("output|EntsOut=null:", null, false),
                     })
                stepCases.Add(new($"{config} at 40: {Entities.UniqueName}", EntitiesCall, fails,
                    WithStep(WithAccounts, Entities.UniqueName, 40, config), Holds: holds));
            foreach (var (config, holds, fails) in new (string, string?, bool)[]
                     {
                         ("output|BoolOut=bool:false", null, false), ("output|DateOut=datetime:2016-02-03T04:05:06Z", "2016", false),
                         ("output|DecOut=decimal:7.10", "7.1", false), ("output|EntOut=record:account,{other}", "other account", false),
                         ("output|EntsOut=records:account,{other}", "other account", false), ("output|RefOut=reference:account,{other}", "other account", false),
                         ("output|FltOut=double:0.25", "0.25", false), ("output|IntOut=int:7", null, false), ("output|CashOut=money:9.90", "9.9", false),
                         ("output|PickOut=option:3", null, false), ("output|TextOut=string:f6c3b replaced", "f6c3b replaced", false),
                         ("output|TextsOut=strings:x,y", null, false), ("output|IdOut=guid:{other}", "other account", false),
                         ("output|RefOut=reference:new_f6c3bnosuch,{unknown}", "row of an unknown table", false),
                         ("output|EntOut=record:new_f6c3bnosuch,{unknown},lookup,choices,aliased", "row of an unknown table", false),
                         ("output|IntOut=string:seven", null, true), ("output|IntOut=long:7", null, true),
                     })
                stepCases.Add(new($"{config} at 40: {All.UniqueName}", r => Plain(All.UniqueName, AllValues(r.Account)), fails,
                    WithStep(WithAccounts, All.UniqueName, 40, config), Holds: holds));
            stepCases.Add(new("output|OutText at 40: " + EchoAction, _ => Echo("f6c3b echo out"), false,
                WithStep(null, EchoAction, 40, "output|OutText=string:f6c3b replaced out"), Holds: "f6c3b replaced out"));
            stepCases.Add(new("output|Total at 40: " + RecalcAction, r => Recalc(r, 1m), false,
                WithStep(WithOrder, RecalcAction, 40, "output|Total=decimal:99.50"), Holds: "99.5"));
            await CompareAsync(kit, w, "steps", stepCases, differences);

            // ---- answers ---------------------------------------------------------------------------------------------------------
            var answers = new List<ApiCase>();
            foreach (var who in new[] { Who.Admin, Who.Member })
            {
                var prefix = who == Who.Admin ? "the administrator: " : "a member with the privileges: ";
                ApiCase Case(string name, Func<Run, OrganizationRequest> sdk, Func<Run, Task>? arrange = null) => new(prefix + name, sdk, false, arrange, who);
                answers.AddRange([
                    Case("no response property", _ => Text(None)),
                    Case("a single Entity property, typed", r => Plain(EntityOne.UniqueName, ("Ent", AccountRecord(r.Account, "f6c3b ent"))), WithAccount),
                    Case("a single Entity property, typed, a record without its key", _ => Plain(EntityOne.UniqueName,
                        ("Ent", new Entity("contact") { ["firstname"] = "f6c3b", ["lastname"] = "ent" }))),
                    Case("a single Entity property of account", r => Plain(EntityUntyped.UniqueName, ("Ent", AccountRecord(r.Account, "f6c3b ent"))), WithAccount),
                    Case("a single Entity property of account, the record without @odata.type", r => Plain(EntityUntyped.UniqueName,
                        ("Ent", AccountRecord(r.Account, "f6c3b"))), WithAccount),
                    Case("a single Entity property, unset", _ => Plain(EntityOne.UniqueName)),
                    Case("a single EntityCollection property", r => Plain(Entities.UniqueName,
                        ("Ents", new EntityCollection([AccountRecord(r.Account, "f6c3b ents"), new Entity("contact") { ["firstname"] = "f6c3b" }]))), WithAccount),
                    Case("a single EntityCollection property, empty", _ => Plain(Entities.UniqueName, ("Ents", new EntityCollection()))),
                    Case("a single EntityCollection property, unset", _ => Plain(Entities.UniqueName)),
                    Case("a value of each type", r => Plain(All.UniqueName, AllValues(r.Account)), WithAccount),
                    Case("each property unset", _ => Text(All)),
                    Case("Decimal and Money as IEEE754 strings with IEEE754Compatible=true", _ => Plain(All.UniqueName, ("Text", "f6c3b"), ("Dec", 1.50m),
                        ("Cash", new Money(3.50m)))),
                    Case("the function, a value of each type", r => Plain(AllGet.UniqueName, AllGetValues(r.Account)), WithAccount),
                    Case("the function, each property unset", _ => Text(AllGet)),
                    Case("references with and without @odata.type", r => Plain(Refs.UniqueName, ("Ref", AccountOf(r)), ("RefAcc", AccountOf(r))), WithAccount),
                    Case("the action-echo", _ => Echo("f6c3b echo, " + prefix.TrimEnd(' ', ':'))),
                    Case("Recalculate", r => Recalc(r, 2.25m), WithOrder),
                ]);
            }
            await CompareAsync(kit, w, "answers", answers, differences);
        }
        finally
        {
            options.WebhookAllowAnyPort = allowAnyPort;
            await StepsAsync(
                () => ForgetRegistrationsAsync(kit, steps, types),
                () => ForgetEndpointAsync(kit, w.Endpoint),
                ids.ForgetAsync,
                () => ForgetDumpsAsync(kit, dumpsAtStart),
                () => ForgetJobsAsync(kit, jobsAtStart));
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{nameof(Door_answers_like_the_sdk_edge_for_custom_apis)}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));
        differences.ToString().Should().BeEmpty("the model door answers as the SDK edge for the custom APIs and the activated actions");
    }

    // ==== Catalog_names_pass_the_door_filter ========================================================================================

    /// <summary>
    /// Each API and activated action of the arrangement, as a request with no parameter, answers through the door what
    /// <c>ExecuteAsync(OrganizationRequest)</c> answers (the same fault type, code, status and text), never the door's
    /// <see cref="NotSupportedException"/>. Each name with its first letter's case flipped, <c>whoAmI</c>, <c>xt_f6c3b_none</c> (no catalog
    /// entry here), an API deleted after one call and every name sent to an organization service built without the catalog are refused by
    /// the door with that exception, its text unchanged (names compared ordinal). The door takes <c>WhoAmI</c> since S.2f6c4b, so its
    /// other casing is the name refused here (S.2f6c4b, Decision 8).
    /// </summary>
    [Fact]
    public async Task Catalog_names_pass_the_door_filter()
    {
        await using var kit = await Probe.StartAsync(fx);
        var world = new Probe.World(fx, kit, 8000, 8049);
        await world.ForgetRangeAsync();
        var jobsAtStart = await JobIdsAsync(kit);
        try
        {
            TestApi[] apis = [Global, GlobalGet, Bound, BoundGet, Many, ManyGet, ElasticBound, ElasticGet, All, AllGet, EntityOne, EntityUntyped, Entities,
                Refs, Tagged, Privileged];
            await world.ApisAsync(apis);
            await world.EchoActionAsync();
            await world.RecalcActionAsync();
            string[] names = [.. apis.Select(a => a.UniqueName), EchoAction, RecalcAction];
            foreach (var name in names)
            {
                var sdk = await AsCallerAsync(kit, fx.AdminObjectId, (service, _) =>
                    OutcomeAsync(async () => (await service.ExecuteAsync(new OrganizationRequest(name))).ToModel()));
                var door = await AsCallerAsync(kit, fx.AdminObjectId, (service, _) => OutcomeAsync(() => service.ExecuteAsync(new ModelRequest { Name = name })));
                door.Should().NotStartWith(nameof(NotSupportedException), name);
                door.Should().Be(sdk, name);
            }
            var flipped = names.Select(n => (char.IsUpper(n[0]) ? char.ToLowerInvariant(n[0]) : char.ToUpperInvariant(n[0])) + n[1..]);
            foreach (var name in flipped.Append("whoAmI").Append(Probe.None.UniqueName))
                await AsCallerAsync(kit, fx.AdminObjectId, (service, _) => RefusedAsync(service, name));
            var bare = TestServices.NewOrganizationService(kit.Services, fx.AdminObjectId);
            foreach (var name in names) await RefusedAsync(bare, name);

            // An API deleted after one call: the registry drops it, and the door refuses its name.
            await world.ApisAsync(Probe.Deleted);
            var deleted = world.Apis[^1];
            var first = await AsCallerAsync(kit, fx.AdminObjectId, (service, _) => OutcomeAsync(() =>
                service.ExecuteAsync(new ModelRequest { Name = Probe.Deleted.UniqueName, Parameters = { ["Text"] = "f6c3b door" } })));
            first.Should().NotStartWith(nameof(NotSupportedException));
            await Probe.ForgetApisAsync(kit, [deleted]);
            world.Apis.Remove(deleted);
            kit.Services.GetRequiredService<CustomApiRegistry>().Invalidate();
            await AsCallerAsync(kit, fx.AdminObjectId, (service, _) => RefusedAsync(service, Probe.Deleted.UniqueName));
        }
        finally
        {
            await StepsAsync(world.ForgetAsync, () => ForgetJobsAsync(kit, jobsAtStart));
        }
    }

    // ==== Sdk_edge_names_are_not_catalog_names ======================================================================================

    /// <summary>
    /// CloneAsPatch, CloneAsSolution, LocalTimeFromUtcTime and UtcTimeFromLocalTime are not catalog names (S.2f6c3b, Decision 3): a custom
    /// API of each name is refused (the publisher prefix fault) and the catalog knows none of them. The door refuses UtcTimeFromLocalTime
    /// with its <see cref="NotSupportedException"/>, its text unchanged; LocalTimeFromUtcTime is one of the door's fixed names since
    /// S.2f6c4b, so its answer to <c>TimeZoneCode</c> 110 and <c>UtcTime</c> 2026-03-29T01:30:00Z is the SDK member's answer to the same
    /// request read into the model (S.2f6c4b, Decision 8). CloneAsPatch and CloneAsSolution are fixed names of the door since S.2f6c5a, so
    /// the door's fault for each is the SDK member's fault for the same name (type, code, status and text) (S.2f6c5a, Decision 8).
    /// </summary>
    [Fact]
    public async Task Sdk_edge_names_are_not_catalog_names()
    {
        await using var kit = await Probe.StartAsync(fx);
        var created = new List<Guid>();
        try
        {
            foreach (var name in new[] { "CloneAsPatch", "CloneAsSolution", "LocalTimeFromUtcTime", "UtcTimeFromLocalTime" })
            {
                var create = async () => created.Add(await kit.Admin.CreateAsync(new Entity("customapi")
                {
                    ["uniquename"] = name, ["name"] = name, ["displayname"] = name, ["bindingtype"] = new OptionSetValue(0), ["isfunction"] = false,
                }));
                var refused = (await create.Should().ThrowAsync<Exception>(name)).Which;
                FaultText(Unwrap(refused)).Should().StartWith(
                    $"XrmdFaultException|0x80040203|400|Custom API '{name}' cannot be created: The custom API name '{name}' does not start with the prefix of an existing publisher",
                    name);
                kit.Services.GetRequiredService<CustomApiRegistry>().Invalidate();
                (await kit.Services.GetRequiredService<CustomApiRegistry>().FindAsync(name, CancellationToken.None)).Should().BeNull(name);
                (await kit.Services.GetRequiredService<IActivatedActions>().GetAsync(CancellationToken.None))
                    .Should().NotContain(a => string.Equals(a.Message, name, StringComparison.OrdinalIgnoreCase), name);
                if (name == "UtcTimeFromLocalTime")
                {
                    await AsCallerAsync(kit, fx.AdminObjectId, (service, _) => RefusedAsync(service, name));
                    continue;
                }
                if (name != "LocalTimeFromUtcTime")
                {
                    var sdkFault = await AsCallerAsync(kit, fx.AdminObjectId, (service, _) =>
                        OutcomeAsync(async () => (await service.ExecuteAsync(new OrganizationRequest(name))).ToModel()));
                    var doorFault = await AsCallerAsync(kit, fx.AdminObjectId, (service, _) =>
                        OutcomeAsync(() => service.ExecuteAsync(new ModelRequest { Name = name })));
                    doorFault.Should().Be(sdkFault, name);
                    continue;
                }
                var utc = new DateTime(2026, 3, 29, 1, 30, 0, DateTimeKind.Utc);
                var sdk = await AsCallerAsync(kit, fx.AdminObjectId, async (service, _) =>
                    (await service.ExecuteAsync(new OrganizationRequest(name) { ["TimeZoneCode"] = 110, ["UtcTime"] = utc })).ToModel());
                var door = await AsCallerAsync(kit, fx.AdminObjectId, (service, _) =>
                    service.ExecuteAsync(new ModelRequest { Name = name, Parameters = { ["TimeZoneCode"] = 110, ["UtcTime"] = utc } }));
                CoreDump.ValueText("answer", door).Should().Be(CoreDump.ValueText("answer", sdk), name);
                ((DateTime)door.Results["LocalTime"]!).Should().Be((DateTime)sdk.Results["LocalTime"]!, name);
                ((DateTime)door.Results["LocalTime"]!).Kind.Should().Be(((DateTime)sdk.Results["LocalTime"]!).Kind, name);
            }
        }
        finally
        {
            await Probe.ForgetApisAsync(kit, created);
        }
    }

    /// <summary>Checks that the door refuses <paramref name="name"/> with its <see cref="NotSupportedException"/>, the text unchanged.</summary>
    private static async Task<bool> RefusedAsync(OrganizationService service, string name)
    {
        var call = () => service.ExecuteAsync(new ModelRequest { Name = name });
        (await call.Should().ThrowExactlyAsync<NotSupportedException>(name)).Which.Message.Should()
            .Be($"The model door of the organization service does not take '{name}' yet: use the SDK member.");
        return true;
    }

    /// <summary>The answer of <paramref name="call"/> (its results by <see cref="CoreDump.ValueText"/>) or its fault, on one text.</summary>
    private static async Task<string> OutcomeAsync(Func<Task<ModelResponse>> call)
    {
        try
        {
            return CoreDump.ValueText("answer", await call(), fixedDates: true);
        }
        catch (Exception ex)
        {
            return FaultText(Unwrap(ex));
        }
    }
}
