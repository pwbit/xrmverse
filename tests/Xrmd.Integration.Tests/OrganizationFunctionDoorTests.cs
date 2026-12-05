using System.Diagnostics;
using System.Globalization;
using System.Text;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions.Sdk;
using Xrmd.Admin.Migration;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using ApiProbe = Xrmd.Integration.Tests.WebApiCustomApiProbeTests;
using FieldType = Xrmd.Core.InitializeFrom.TargetFieldType;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;
using Probe = Xrmd.Integration.Tests.WebApiFunctionProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c4b: the organization service's model door (<see cref="OrganizationService.ExecuteAsync(ModelRequest, CancellationToken)"/>)
/// takes WhoAmI, RetrieveUserPrivileges, RetrieveAppComponents, InitializeFrom and LocalTimeFromUtcTime, names compared ordinal, and
/// answers as <c>ExecuteAsync(OrganizationRequest)</c> answers the request the Web API's function routes send today; the organization row
/// the route <c>RetrieveCurrentOrganization</c> reads goes through the door's Retrieve and answers as the SDK member
/// <c>RetrieveAsync</c>. Each case runs twice, once through the SDK member and once through the door with the model twin of a fresh copy
/// of the same request (<see cref="SdkMessages.ToModel(OrganizationRequest)"/>, its SDK <c>TargetFieldType</c> swapped for
/// <see cref="FieldType"/>, Decision 6); both runs must write the same text: the answer (the SDK answer read into the model) or the
/// fault, the request after the call (the SDK caller's request read into the model, the door's model request), the
/// <c>ContextDumpPlugin</c> dumps, the webhook bodies and the queued jobs. The service is the host's, taken from a request scope of the
/// caller; under the migration lock it is one of the test's own with a test-owned <see cref="MigrationLock"/>. The world (the members,
/// the rows the source rows point at, the webhook endpoint and the migration run; ids 3000 to 3049) is shared by both runs. Every row,
/// user, role, team and app module a case uses is made fresh for each run and removed after it (case n of the SDK member's run takes its
/// ids from 3050 + 12 n, of the door's from 5050 + 12 n), each id named by its role, so the two runs compare equal when they behave alike
/// (S.2f6c4b, Decisions 3 to 6).
/// </summary>
[Collection("xrmd")]
public sealed class OrganizationFunctionDoorTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Source = Probe.Source, Target = Probe.Target;

    /// <summary>The ids of a run of one case: <c>Span</c> ids from the lane's start plus <c>Span</c> times the case's rank.</summary>
    private const int Span = 12, SdkLane = 3050, DoorLane = 5050, Cases = (4999 - SdkLane + 1) / Span;

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    private string Normalize(CoreScenarioKit kit, string text) => new WebApiComputeProbeTests(fx, output).Normalize(kit, text);

    // ==== the cases ==================================================================================================================

    /// <summary>The state of one run of a case: its own range of fixed ids (<see cref="Probe.World"/>, removed after the run).</summary>
    private sealed class Run(Probe.World world, World shared)
    {
        private Guid? _row, _app, _user, _missing;

        public Probe.World World => world;

        public Guid Row => _row ?? throw new InvalidOperationException("The case did not arrange its source row.");

        public Guid App => _app ?? throw new InvalidOperationException("The case did not arrange its app module.");

        public Guid User => _user ?? throw new InvalidOperationException("The case did not arrange its user.");

        /// <summary>An id of no row.</summary>
        public Guid Missing => _missing ??= world.Take("missing row");

        public EntityReference Moniker => new(Source, Row);

        /// <summary>A row of <see cref="Source"/> with one value of each kind the maps carry.</summary>
        public async Task FullRowAsync() => _row = await world.RowAsync(Source, "full source row", r => Probe.FullValues(r, shared.Lookups));

        /// <summary>A row of <see cref="Source"/> with some values, some null.</summary>
        public async Task PartialRowAsync() => _row = await world.RowAsync(Source, "partial source row", r =>
        {
            r["new_text"] = "f6c4b partial";
            r["new_whole"] = 0;
            r["new_flag"] = false;
            r["new_decimal"] = null;
            r[Probe.AccountLookup] = null;
        });

        /// <summary>A row of <see cref="Source"/> with its name only.</summary>
        public async Task EmptyRowAsync() => _row = await world.RowAsync(Source, "empty source row");

        /// <summary>A row of <see cref="Target"/>.</summary>
        public async Task TargetRowAsync() => _row = await world.RowAsync(Target, "target row");

        public async Task AppAsync(params (int Kind, Guid ObjectId)[] kinds) => _app = await world.AppAsync("app", "new_f6c4bdoor", kinds);

        public async Task UserAsync(params (string, DepthMask)[] privileges) => _user = (await world.UserAsync("user", "f6c4b door user", privileges)).Id;

        public async Task TeamRoleAsync(params (string, DepthMask)[] privileges) =>
            await world.TeamAsync("team of the user", "f6c4b door team", [User], privileges);

        public async Task SecondRoleAsync(params (string, DepthMask)[] privileges) =>
            await world.RoleOfAsync(User, "second role of the user", "f6c4b door second role", false, privileges);
    }

    /// <summary>
    /// Who calls: the administrator, a member with the privileges, a member without them, a member without a role, the non-member, the
    /// administrator in an open change set, or the administrator while the organization is locked for a migration.
    /// </summary>
    private enum Who
    {
        Admin,
        Member,
        Other,
        NoRole,
        NonMember,
        ChangeSet,
        Locked,
    }

    /// <summary>
    /// A case: the SDK request as the route builds it (or, for the organization row, the request whose <c>Target</c> and
    /// <c>ColumnSet</c> the route passes to <c>RetrieveAsync</c>), whether the SDK run is expected to fault (null when the two runs are
    /// only compared), the arrangement and the caller.
    /// </summary>
    private sealed record Case(string Name, Func<Run, OrganizationRequest> Sdk, bool? Faults, Func<Run, Task>? Arrange = null, Who Who = Who.Admin,
        bool OrganizationRow = false);

    /// <summary>The shared world: the fixed ids, the members, the rows a full source row points at, the endpoint and the migration run.</summary>
    private sealed class World(Probe.World ids, Guid organization, Guid memberOid, Guid otherOid, Guid noRoleOid, (Guid, Guid, Guid) lookups,
        Guid endpoint, Guid lockRun)
    {
        private int _cases;

        public Probe.World Ids => ids;

        public Guid Organization => organization;

        public Guid MemberOid => memberOid;

        public Guid OtherOid => otherOid;

        public Guid NoRoleOid => noRoleOid;

        public (Guid Account, Guid Contact, Guid Team) Lookups => lookups;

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

    // ==== a run ======================================================================================================================

    /// <summary>
    /// The model twin of <paramref name="request"/>: <see cref="SdkMessages.ToModel(OrganizationRequest)"/>, an SDK
    /// <c>TargetFieldType</c> swapped for the core's member of the same value (S.2f6c4b, Decision 6).
    /// </summary>
    private static ModelRequest Model(OrganizationRequest request)
    {
        var model = request.ToModel();
        if (model.Parameters.TryGetValue("TargetFieldType", out var type) && type is TargetFieldType sdk) model["TargetFieldType"] = (FieldType)(int)sdk;
        return model;
    }

    /// <summary>
    /// One run of a case: the case's arrangement in the run's own range of ids, then the call and the answer or the fault, the request
    /// after the call, the dumps, the webhook bodies and the queued jobs, normalised. The dumps, jobs, rows and principals the run made are
    /// removed after it.
    /// </summary>
    private async Task<string> RunAsync(CoreScenarioKit kit, World w, int rank, Case c, bool door, WebhookDeliveryTests.Receiver? receiver)
    {
        var arranged = await DumpIdsAsync(kit);
        var jobsArranged = await JobIdsAsync(kit);
        var first = (door ? DoorLane : SdkLane) + rank * Span;
        var run = new Run(new Probe.World(kit, first, first + Span - 1), w);
        try
        {
            if (c.Arrange is not null) await c.Arrange(run);
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            kit.Cache.Invalidate();
            var dumpsBefore = await DumpIdsAsync(kit);
            var jobsBefore = await JobIdsAsync(kit);
            while (receiver is not null && receiver.Requests.TryDequeue(out _)) { }
            var sdkRequest = door ? null : c.Sdk(run);
            var modelRequest = door ? Model(c.Sdk(run)) : null;
            var text = new StringBuilder();
            async Task<ModelResponse> CallAsync(OrganizationService service)
            {
                if (door) return await service.ExecuteAsync(modelRequest!);
                if (!c.OrganizationRow) return (await service.ExecuteAsync(sdkRequest!)).ToModel();
                // The route's read of the organization row: the SDK member RetrieveAsync, its answer as the Retrieve response.
                var target = (EntityReference)sdkRequest!["Target"];
                var entity = await service.RetrieveAsync(target.LogicalName, target.Id, (ColumnSet)sdkRequest["ColumnSet"]);
                return new RetrieveResponse { ResponseName = "Retrieve", Results = { ["Entity"] = entity } }.ToModel();
            }
            ModelResponse? answer = null;
            try
            {
                answer = c.Who switch
                {
                    Who.Locked => await CallAsync(new WebApiFileProbeTests(fx, output).LockedService(kit, Locked(w))),
                    Who.ChangeSet => await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, async (service, changeSet) =>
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
                    _ => await OrganizationCustomApiDoorTests.AsCallerAsync(kit, ObjectId(w, c.Who), (service, _) => CallAsync(service)),
                };
            }
            catch (Exception ex)
            {
                text.Append("fault: ").Append(FaultText(Unwrap(ex))).Append('\n');
            }
            if (answer is not null) text.Append(CoreDump.ValueText("answer", answer, fixedDates: true));
            // The SDK caller's request after the call, read into the model as the door's is built; the door's model request.
            text.Append(CoreDump.ValueText("request after the call", door ? modelRequest! : Model(sdkRequest!), fixedDates: true));
            text.Append(await DumpsAsync(kit, dumpsBefore));
            if (receiver is not null)
            {
                var bodies = receiver.Requests.ToList();
                text.Append("webhook bodies: ").Append(I(bodies.Count)).Append('\n');
                foreach (var received in bodies) text.Append(Indent(Payload(received.Text, sortKeyValues: false), 4));
                receiver.Errors.Should().BeEmpty();
            }
            text.Append(await WebApiBulkProbeTests.OrderedJobsAsync(kit, jobsBefore));
            return Normalize(kit, text.ToString());
        }
        finally
        {
            await StepsAsync(
                () => ForgetDumpsAsync(kit, arranged),
                () => ForgetJobsAsync(kit, jobsArranged),
                run.World.ForgetAsync);
        }
    }

    private Guid ObjectId(World w, Who who) => who switch
    {
        Who.Member => w.MemberOid,
        Who.Other => w.OtherOid,
        Who.NoRole => w.NoRoleOid,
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
    private async Task CompareAsync(CoreScenarioKit kit, World w, string section, IReadOnlyList<Case> cases, StringBuilder differences,
        WebhookDeliveryTests.Receiver? receiver = null)
    {
        foreach (var c in cases)
        {
            var rank = w.NextCase();
            var sdk = await RunAsync(kit, w, rank, c, door: false, receiver);
            var door = await RunAsync(kit, w, rank, c, door: true, receiver);
            output.WriteLine($"=== {section}: {c.Name} ===\n{sdk}");
            if (c.Faults is { } faults && sdk.StartsWith("fault: ", StringComparison.Ordinal) != faults)
                differences.Append("=== ").Append(section).Append(": ").Append(c.Name).Append(" ===\nthe SDK run ")
                    .Append(faults ? "answers" : "faults").Append(", against the case's arrangement:\n").Append(sdk);
            if (sdk != door)
                differences.Append("=== ").Append(section).Append(": ").Append(c.Name).Append(" ===\n--- SDK member\n").Append(sdk)
                    .Append("--- model door\n").Append(door);
        }
    }

    // ==== the requests, as the routes build them ======================================================================================

    /// <summary>A plain request of <paramref name="name"/> with <paramref name="parameters"/> in order (the order the route reads them).</summary>
    private static OrganizationRequest Plain(string name, params (string Key, object? Value)[] parameters)
    {
        var request = new OrganizationRequest(name);
        foreach (var (key, value) in parameters) request[key] = value;
        return request;
    }

    /// <summary>The organization row as <c>RetrieveCurrentOrganization</c> reads it (S.2f6c4b, Decision 5).</summary>
    private static OrganizationRequest OrganizationRow(Guid id, string column = "name") =>
        new RetrieveRequest { Target = new EntityReference("organization", id), ColumnSet = new ColumnSet(column) };

    private static OrganizationRequest Initialize(EntityReference moniker, string target, TargetFieldType type, bool? skip = null)
    {
        var request = new InitializeFromRequest { EntityMoniker = moniker, TargetEntityName = target, TargetFieldType = type };
        if (skip is { } value) request.SkipParentalRelationshipMapping = value;
        return request;
    }

    private static OrganizationRequest LocalTime(int code, DateTime utc) => new LocalTimeFromUtcTimeRequest { TimeZoneCode = code, UtcTime = utc };

    private static readonly DateTime Utc = new(2023, 3, 26, 1, 30, 0, DateTimeKind.Utc);

    // ==== Door_answers_like_the_sdk_edge_for_functions =============================================================================

    /// <summary>
    /// S.2f6c4b, Decisions 2 to 6. Section <c>contexts</c>: <c>ContextDumpPlugin</c> at 10, 20 and 40 (rank 1), a webhook step at 40 (rank
    /// 3) and an asynchronous step at 40 (rank 5) on Retrieve of <c>organization</c>; the organization row as each caller of the
    /// arrangement, and each of the five messages once as the administrator. Section <c>faults</c> (the steps of <c>contexts</c> still
    /// registered), as the administrator: each message and the calls that differ from it by one (a parameter missing, of another type or
    /// unknown, a row, user or app that does not exist, an unknown table, a table without a map, an unknown code), then each message and
    /// the organization row in an open change set and while the organization is locked for a migration. Section <c>answers</c>: WhoAmI and
    /// the organization row as each member; RetrieveUserPrivileges of users with roles at each depth, with no role, through a team role
    /// and with two roles; RetrieveAppComponents of an app with no component and with components of several kinds; InitializeFrom of a
    /// full, a partial and an empty source row with each <c>TargetFieldType</c> member and <c>SkipParentalRelationshipMapping</c> true,
    /// false and absent; LocalTimeFromUtcTime for the codes and times of the Web API probes in each <see cref="DateTimeKind"/>.
    /// </summary>
    [Fact]
    public async Task Door_answers_like_the_sdk_edge_for_functions()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await Probe.StartAsync(fx);
        var ids = new Probe.World(kit, 3000, 3049);
        var lookups = new List<(string Table, Guid Id)>();
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        var endpoint = ids.Take("endpoint");
        await StepsAsync(new Probe.World(kit, 3000, 6999).ForgetRangeAsync, () => Probe.ForgetLookupRangeAsync(kit, 3000, 6999),
            () => ForgetEndpointAsync(kit, endpoint));
        var dumpsAtStart = await DumpIdsAsync(kit);
        var jobsAtStart = await JobIdsAsync(kit);
        var differences = new StringBuilder();
        string[] privileges = ["prvReadAccount", "prvWriteAccount", "prvCreateAccount", "prvDeleteAccount", "prvReadContact", "prvWriteContact"];
        foreach (var privilege in privileges) kit.Name(PrivilegeNames.IdOf(privilege), privilege);
        var sourceMetadata = kit.Store.GetTable(Source)!.MetadataId!.Value;
        kit.Name(sourceMetadata, "metadata id of the source table");
        try
        {
            var log = ("prvCreate" + kit.Store.GetTable(TestEntities.PipeLog2)!.SchemaName, DepthMask.Global);
            var (_, memberOid) = await ids.UserAsync("member", "f6c4b door member", ("prvReadOrganization", DepthMask.Global),
                (Probe.Privilege(kit, "Read", "systemuser"), DepthMask.Global), (Probe.Privilege(kit, "Read", "appmodule"), DepthMask.Global),
                (Probe.Privilege(kit, "Read", Source), DepthMask.Global), (Probe.Privilege(kit, "Read", Target), DepthMask.Global), log);
            var (_, otherOid) = await ids.UserAsync("member without the privileges", "f6c4b door other", (Probe.Privilege(kit, "Read", Source), DepthMask.Basic), log);
            var (_, noRoleOid) = await ids.UserAsync("member without a role", "f6c4b door no role");
            var related = await Probe.LookupRowsAsync(kit, ids, lookups);
            var organization = (Guid)(await kit.ScalarAsync("SELECT organizationid FROM data.organization"))!;
            var w = new World(ids, organization, memberOid, otherOid, noRoleOid, related, endpoint, ids.Take("migration run"));

            // ---- the arrangements ------------------------------------------------------------------------------------------------
            static Task WithFull(Run r) => r.FullRowAsync();
            static Task WithApp(Run r) => r.AppAsync();
            Task WithComponents(Run r) => r.AppAsync(
                (AppModuleSchema.ComponentType.Entity, sourceMetadata),
                (AppModuleSchema.ComponentType.View, r.World.Take("view")),
                (AppModuleSchema.ComponentType.Chart, r.World.Take("chart")),
                (AppModuleSchema.ComponentType.Form, r.World.Take("form")),
                (AppModuleSchema.ComponentType.SiteMap, r.World.Take("site map")));
            static Task WithUser(Run r) => r.UserAsync(("prvReadAccount", DepthMask.Global));
            var row = (Func<Run, OrganizationRequest>)(_ => OrganizationRow(w.Organization));

            // ---- contexts ----------------------------------------------------------------------------------------------------
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, WebApiAccessAuditProbeTests.DumpType);
            types.Add(dumpType);
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, endpoint)
            {
                ["name"] = "f6c4b door hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6c4b-d00r",
            });
            kit.Name(SdkMessageCatalog.FilterId("Retrieve", "organization"), "sdkmessagefilter Retrieve of organization");
            foreach (var stage in new[] { 10, 20, 40 })
                steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, "Retrieve", "organization", stage, rank: 1, config: TestEntities.PipeLog2));
            steps.Add(await WebApiBulkProbeTests.WebhookStepAsync(kit, endpoint, "Retrieve", "organization", 3));
            steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, "Retrieve", "organization", 40, mode: 1, rank: 5, config: TestEntities.PipeLog2));
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            await CompareAsync(kit, w, "contexts", [
                new("the organization row, the administrator", row, false, OrganizationRow: true),
                new("the organization row, a member with the privileges", row, null, Who: Who.Member, OrganizationRow: true),
                new("the organization row, a member without the privileges", row, null, Who: Who.Other, OrganizationRow: true),
                new("the organization row, a member without a role", row, null, Who: Who.NoRole, OrganizationRow: true),
                new("the organization row, the non-member", row, null, Who: Who.NonMember, OrganizationRow: true),
                new("WhoAmI", _ => new WhoAmIRequest(), false),
                new("RetrieveUserPrivileges", r => new RetrieveUserPrivilegesRequest { UserId = r.User }, false, WithUser),
                new("RetrieveAppComponents", r => new RetrieveAppComponentsRequest { AppModuleId = r.App }, false, WithApp),
                new("InitializeFrom", r => Initialize(r.Moniker, Target, TargetFieldType.ValidForCreate), false, WithFull),
                new("LocalTimeFromUtcTime", _ => LocalTime(110, new DateTime(2023, 3, 26, 0, 30, 0, DateTimeKind.Utc)), false),
            ], differences, receiver);

            // ---- faults (the steps of contexts stay registered), as the administrator ---------------------------------------------
            await CompareAsync(kit, w, "faults", [
                new("WhoAmI with a parameter it does not take", _ => Plain("WhoAmI", ("Foo", 1)), null),
                new("the organization row, an id of no row", r => OrganizationRow(r.Missing), true, OrganizationRow: true),
                new("the organization row, an unknown column", _ => OrganizationRow(w.Organization, "new_f6c4bnosuch"), true, OrganizationRow: true),
                new("RetrieveUserPrivileges without UserId", _ => Plain("RetrieveUserPrivileges"), true),
                new("RetrieveUserPrivileges, UserId a string", _ => Plain("RetrieveUserPrivileges", ("UserId", "f6c4b")), true),
                new("RetrieveUserPrivileges of a user that does not exist", r => new RetrieveUserPrivilegesRequest { UserId = r.Missing }, true),
                new("RetrieveUserPrivileges, the empty GUID", _ => new RetrieveUserPrivilegesRequest { UserId = Guid.Empty }, true),
                new("RetrieveAppComponents without AppModuleId", _ => Plain("RetrieveAppComponents"), true),
                new("RetrieveAppComponents, AppModuleId a string", _ => Plain("RetrieveAppComponents", ("AppModuleId", "f6c4b")), true),
                new("RetrieveAppComponents of an app that does not exist", r => new RetrieveAppComponentsRequest { AppModuleId = r.Missing }, true),
                new("RetrieveAppComponents, the empty GUID", _ => new RetrieveAppComponentsRequest { AppModuleId = Guid.Empty }, true),
                new("InitializeFrom without EntityMoniker", _ => Plain("InitializeFrom", ("TargetEntityName", Target), ("TargetFieldType", TargetFieldType.All)), true),
                new("InitializeFrom without TargetEntityName", r => Plain("InitializeFrom", ("EntityMoniker", r.Moniker), ("TargetFieldType", TargetFieldType.All)),
                    true, WithFull),
                new("InitializeFrom without TargetFieldType", r => Plain("InitializeFrom", ("EntityMoniker", r.Moniker), ("TargetEntityName", Target)), null, WithFull),
                new("InitializeFrom, TargetFieldType a number", r => Plain("InitializeFrom", ("EntityMoniker", r.Moniker), ("TargetEntityName", Target),
                    ("TargetFieldType", 0)), null, WithFull),
                new("InitializeFrom, an unknown parameter", r => Plain("InitializeFrom", ("EntityMoniker", r.Moniker), ("TargetEntityName", Target),
                    ("TargetFieldType", TargetFieldType.All), ("Foo", 1)), null, WithFull),
                new("InitializeFrom of a row that does not exist", r => Initialize(new EntityReference(Source, r.Missing), Target, TargetFieldType.All), true),
                new("InitializeFrom of an unknown table", r => Initialize(new EntityReference("new_f6c4bnosuch", r.Missing), Target, TargetFieldType.All), true),
                new("InitializeFrom to an unknown table", r => Initialize(r.Moniker, "new_f6c4bnosuch", TargetFieldType.All), true, WithFull),
                new("InitializeFrom to a table without a map", r => Initialize(r.Moniker, "account", TargetFieldType.All), true, WithFull),
                new("InitializeFrom from the target to the source", r => Initialize(new EntityReference(Target, r.Row), Source, TargetFieldType.All), true,
                    r => r.TargetRowAsync()),
                new("LocalTimeFromUtcTime, an unknown code", _ => LocalTime(9999, Utc), true),
                new("LocalTimeFromUtcTime, a negative code", _ => LocalTime(-1, Utc), true),
                new("LocalTimeFromUtcTime without TimeZoneCode", _ => Plain("LocalTimeFromUtcTime", ("UtcTime", Utc)), true),
                new("LocalTimeFromUtcTime without UtcTime", _ => Plain("LocalTimeFromUtcTime", ("TimeZoneCode", 110)), true),
                new("LocalTimeFromUtcTime, TimeZoneCode a long", _ => Plain("LocalTimeFromUtcTime", ("TimeZoneCode", 110L), ("UtcTime", Utc)), true),
                new("LocalTimeFromUtcTime, UtcTime a string", _ => Plain("LocalTimeFromUtcTime", ("TimeZoneCode", 110), ("UtcTime", "2023-03-26T01:30:00Z")), true),
                new("LocalTimeFromUtcTime, UtcTime a DateTimeOffset", _ => Plain("LocalTimeFromUtcTime", ("TimeZoneCode", 110), ("UtcTime", new DateTimeOffset(Utc))), true),
                new("LocalTimeFromUtcTime, an unknown parameter", _ => Plain("LocalTimeFromUtcTime", ("TimeZoneCode", 110), ("UtcTime", Utc), ("Foo", 1)), false),
            ], differences, receiver);
            // Each message and the organization row in an open change set (rolled back), then while the organization is locked for a
            // migration, as the administrator.
            foreach (var who in new[] { Who.ChangeSet, Who.Locked })
            {
                var prefix = who == Who.ChangeSet ? "a change set: " : "locked: ";
                await CompareAsync(kit, w, "faults", [
                    new(prefix + "the organization row", row, null, null, who, OrganizationRow: true),
                    new(prefix + "WhoAmI", _ => new WhoAmIRequest(), null, null, who),
                    new(prefix + "RetrieveUserPrivileges", r => new RetrieveUserPrivilegesRequest { UserId = r.User }, null, WithUser, who),
                    new(prefix + "RetrieveAppComponents", r => new RetrieveAppComponentsRequest { AppModuleId = r.App }, null, WithComponents, who),
                    new(prefix + "InitializeFrom", r => Initialize(r.Moniker, Target, TargetFieldType.All), null, WithFull, who),
                    new(prefix + "LocalTimeFromUtcTime", _ => LocalTime(110, Utc), null, null, who),
                ], differences, receiver);
            }
            await ForgetRegistrationsAsync(kit, steps, []);
            steps.Clear();
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();

            // ---- answers -----------------------------------------------------------------------------------------------------
            var answers = new List<Case>();
            foreach (var (who, label) in new[] { (Who.Admin, "the administrator"), (Who.Member, "a member with the privileges"), (Who.Other, "a member without the privileges") })
                answers.Add(new("WhoAmI, " + label, _ => new WhoAmIRequest(), false, null, who));
            foreach (var (who, label) in new[] { (Who.Admin, "the administrator"), (Who.Member, "a member with the privileges") })
                answers.Add(new("the organization row, " + label, row, false, null, who, OrganizationRow: true));
            static OrganizationRequest Privileges(Run r) => new RetrieveUserPrivilegesRequest { UserId = r.User };
            answers.AddRange([
                new("RetrieveUserPrivileges, a role at each depth", Privileges, false, r => r.UserAsync(("prvReadAccount", DepthMask.Basic),
                    ("prvWriteAccount", DepthMask.Local), ("prvCreateAccount", DepthMask.Deep), ("prvDeleteAccount", DepthMask.Global))),
                new("RetrieveUserPrivileges, no role", Privileges, false, r => r.UserAsync()),
                new("RetrieveUserPrivileges, a team role only", Privileges, false, async r =>
                {
                    await r.UserAsync();
                    await r.TeamRoleAsync(("prvReadContact", DepthMask.Global));
                }),
                new("RetrieveUserPrivileges, an own role and a team role", Privileges, false, async r =>
                {
                    await r.UserAsync(("prvReadContact", DepthMask.Local));
                    await r.TeamRoleAsync(("prvReadContact", DepthMask.Global), ("prvWriteContact", DepthMask.Deep));
                }),
                new("RetrieveUserPrivileges, two own roles", Privileges, false, async r =>
                {
                    await r.UserAsync(("prvReadAccount", DepthMask.Basic));
                    await r.SecondRoleAsync(("prvReadAccount", DepthMask.Deep), ("prvWriteAccount", DepthMask.Basic));
                }),
                new("RetrieveAppComponents, an app without a component", r => new RetrieveAppComponentsRequest { AppModuleId = r.App }, false, WithApp),
                new("RetrieveAppComponents, an app with components", r => new RetrieveAppComponentsRequest { AppModuleId = r.App }, false, WithComponents),
            ]);
            foreach (var type in new[] { TargetFieldType.All, TargetFieldType.ValidForCreate, TargetFieldType.ValidForUpdate, TargetFieldType.ValidForRead })
                answers.Add(new("InitializeFrom, the full row, " + type, r => Initialize(r.Moniker, Target, type), false, WithFull));
            foreach (var skip in new[] { true, false })
                answers.Add(new("InitializeFrom, the full row, SkipParentalRelationshipMapping " + skip, r => Initialize(r.Moniker, Target, TargetFieldType.ValidForCreate, skip),
                    false, WithFull));
            answers.AddRange([
                new("InitializeFrom, the partial row", r => Initialize(r.Moniker, Target, TargetFieldType.All), false, r => r.PartialRowAsync()),
                new("InitializeFrom, the empty row", r => Initialize(r.Moniker, Target, TargetFieldType.All), false, r => r.EmptyRowAsync()),
                new("InitializeFrom, the empty row, SkipParentalRelationshipMapping true", r => Initialize(r.Moniker, Target, TargetFieldType.All, true), false,
                    r => r.EmptyRowAsync()),
                new("InitializeFrom, TargetEntityName in another casing", r => Initialize(r.Moniker, Target.ToUpperInvariant(), TargetFieldType.All), false, WithFull),
            ]);
            foreach (var (label, code, utc) in Probe.TimeCases)
            {
                var instant = DateTime.Parse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                foreach (var kind in new[] { DateTimeKind.Utc, DateTimeKind.Unspecified, DateTimeKind.Local })
                {
                    var time = kind == DateTimeKind.Local ? instant.ToLocalTime() : DateTime.SpecifyKind(instant, kind);
                    answers.Add(new($"LocalTimeFromUtcTime, {label}, UtcTime as {kind}", _ => LocalTime(code, time), false));
                }
            }
            await CompareAsync(kit, w, "answers", answers, differences);
        }
        finally
        {
            options.WebhookAllowAnyPort = allowAnyPort;
            await StepsAsync(
                () => ForgetRegistrationsAsync(kit, steps, types),
                () => ForgetEndpointAsync(kit, endpoint),
                ids.ForgetAsync,
                () => Probe.ForgetLookupRowsAsync(kit, lookups),
                () => ForgetDumpsAsync(kit, dumpsAtStart),
                () => ForgetJobsAsync(kit, jobsAtStart));
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{nameof(Door_answers_like_the_sdk_edge_for_functions)}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));
        differences.ToString().Should().BeEmpty("the model door answers as the SDK edge for the function messages");
    }

    // ==== Function_names_pass_the_door_filter ======================================================================================

    /// <summary>
    /// Each of the five names, as a request with no parameter, answers through the door what <c>ExecuteAsync(OrganizationRequest)</c>
    /// answers (the same answer, or the same fault type, code, status and text), never the door's <see cref="NotSupportedException"/>.
    /// Each name with its first letter's case flipped and <c>UtcTimeFromLocalTime</c> are refused by the door with that exception, its
    /// text unchanged (names compared ordinal); a custom API of the arrangement of <see cref="OrganizationCustomApiDoorTests"/> still
    /// passes (S.2f6c4b, Decision 3). The API takes the ids 9050 to 9099 of <see cref="ApiProbe.Fixed"/>.
    /// </summary>
    [Fact]
    public async Task Function_names_pass_the_door_filter()
    {
        await using var kit = await ApiProbe.StartAsync(fx);
        var apis = new ApiProbe.World(fx, kit, 9050, 9099);
        await apis.ForgetRangeAsync();
        var jobsAtStart = await JobIdsAsync(kit);
        try
        {
            foreach (var name in Probe.FunctionMessages)
            {
                var sdk = await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) =>
                    OutcomeAsync(async () => (await service.ExecuteAsync(new OrganizationRequest(name))).ToModel()));
                var door = await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) =>
                    OutcomeAsync(() => service.ExecuteAsync(new ModelRequest { Name = name })));
                door.Should().NotStartWith(nameof(NotSupportedException), name);
                door.Should().Be(sdk, name);
            }
            var flipped = Probe.FunctionMessages.Select(n => (char.IsUpper(n[0]) ? char.ToLowerInvariant(n[0]) : char.ToUpperInvariant(n[0])) + n[1..]);
            foreach (var name in flipped.Append(TimeZoneMessages.UtcTimeFromLocalTime))
                await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) => RefusedAsync(service, name));

            await apis.ApisAsync(ApiProbe.Global);
            var api = await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) => OutcomeAsync(() =>
                service.ExecuteAsync(new ModelRequest { Name = ApiProbe.Global.UniqueName, Parameters = { ["Text"] = "f6c4b door" } })));
            api.Should().NotStartWith(nameof(NotSupportedException));
        }
        finally
        {
            await StepsAsync(apis.ForgetAsync, () => ForgetJobsAsync(kit, jobsAtStart));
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
