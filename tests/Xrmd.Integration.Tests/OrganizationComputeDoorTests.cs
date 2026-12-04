using System.Diagnostics;
using System.Globalization;
using System.Text;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Admin.Migration;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;
using Probe = Xrmd.Integration.Tests.WebApiComputeProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c3a: the organization service's model door (<see cref="OrganizationService.ExecuteAsync(ModelRequest, CancellationToken)"/>)
/// takes CalculateRollupField, ExecuteCosmosSqlQuery, PublishDuplicateRule, UnpublishDuplicateRule, RetrieveDuplicates and
/// BulkDetectDuplicates and answers as <c>ExecuteAsync(OrganizationRequest)</c> answers the request the Web API's routes send today (the
/// typed <see cref="CalculateRollupFieldRequest"/>, a plain <see cref="OrganizationRequest"/> for the five others). Each case runs twice,
/// once through the SDK member and once through the door with the model twin of a fresh copy of the same request
/// (<see cref="SdkMessages.ToModel(OrganizationRequest)"/>); both runs must write the same text: the answer (the SDK answer read into the
/// model) or the fault, the request after the call (the SDK caller's request read into the model, the door's model request), the
/// <c>ContextDumpPlugin</c> dumps, the webhook bodies, the queued jobs, the rollup rows and the rules with their match codes read back.
/// The world (two members, their roles, the webhook endpoint, the migration run, the missing row and the elastic query rows of
/// <c>new_ed2cosmos</c>; ids 2000 to 2049) is shared by both runs, as one range cannot hold it twice: the elastic query reads the same
/// documents and the same paging cookie in both runs. Every row, rule and job a case uses is made fresh for each run and removed after it
/// (case n of the SDK member's run takes the six ids from 2050 + 6 n, of the door's from 3050 + 6 n; 3000 to 3049 stay unused), each id
/// named by its role, so the two runs compare equal when they behave alike.
/// </summary>
[Collection("xrmd")]
public sealed class OrganizationComputeDoorTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Secure = Probe.Secure, Elastic = Probe.Elastic, Cosmos = Probe.Cosmos;
    private const string Rollup = Probe.Rollup, CosmosQuery = Probe.CosmosQuery, Publish = Probe.Publish, Unpublish = Probe.Unpublish,
        Retrieve = Probe.RetrieveDuplicates, Bulk = Probe.Bulk;
    private const string Code = "f6c3 door code";
    private const string Ordered = "SELECT c.props.pb_name AS n, c.props.new_whole AS w FROM c ORDER BY c.props.new_whole";

    /// <summary>The ids of a run of one case: <c>Span</c> ids from the lane's start plus <c>Span</c> times the case's rank.</summary>
    private const int Span = 6, SdkLane = 2050, DoorLane = 3050, Cases = (2999 - SdkLane + 1) / Span;

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    private readonly Probe _probe = new(fx, output);

    private readonly WebApiFileProbeTests _files = new(fx, output);

    // ==== the cases ==================================================================================================================

    /// <summary>
    /// The state of one run of a case: its own range of fixed ids (<see cref="Probe.World"/>, removed after the run), the rows and rules
    /// its arrangement made (read back after the call), the steps it registered and the paging cookie it read.
    /// </summary>
    private sealed class Run(Probe.World world)
    {
        public Probe.World World => world;

        public List<Guid> Read { get; } = [];

        public List<Guid> Rules { get; } = [];

        public List<Guid> Steps { get; } = [];

        public Guid Row { get; set; }

        public Guid ElasticRow { get; set; }

        public Guid First { get; set; }

        public Guid Rule => Rules[^1];

        public string Cookie { get; set; } = "";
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
    private sealed record ComputeCase(string Name, Func<Run, OrganizationRequest> Sdk, bool Faults, Func<Run, Task>? Arrange = null,
        Who Who = Who.Admin, string? Holds = null);

    /// <summary>The shared world: the members, the webhook endpoint, the migration run, the missing row and the elastic query partition.</summary>
    private sealed class World(Probe.World ids, Probe.Members members, Guid endpoint, Guid lockRun, Guid missing)
    {
        private int _cases;

        public Probe.World Ids => ids;

        public Probe.Members Members => members;

        public Guid Endpoint => endpoint;

        public Guid LockRun => lockRun;

        public Guid Missing => missing;

        public string Partition => ids.Partition;

        /// <summary>The rank of the next case: both of its runs take the ids of that rank in their lane.</summary>
        public int NextCase()
        {
            if (_cases >= Cases)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Case {_cases} is past the end of the lanes."));
            return _cases++;
        }
    }

    // ==== a run ======================================================================================================================

    private OrganizationService ServiceOf(CoreScenarioKit kit, World w, Who who) => who switch
    {
        Who.Member => TestServices.NewOrganizationService(kit.Services, w.Members.MemberOid),
        Who.Other => TestServices.NewOrganizationService(kit.Services, w.Members.OtherOid),
        Who.NonMember => TestServices.NewOrganizationService(kit.Services, NonMember),
        Who.Locked => _files.LockedService(kit, Locked(w)),
        _ => TestServices.NewOrganizationService(kit.Services, fx.AdminObjectId),
    };

    private static MigrationLock Locked(World w)
    {
        var migrationLock = new MigrationLock();
        migrationLock.Set(w.LockRun);
        return migrationLock;
    }

    /// <summary>
    /// One run of a case: the case's arrangement in the run's own range of ids, then the call and the answer or the fault, the request
    /// after the call, the dumps, the webhook bodies, the queued jobs, the rollup rows and the rules read back, normalised. The dumps,
    /// jobs, steps, rows and rules the run made are removed after it. <c>Answer</c> is the answer's own text alone (empty for a fault),
    /// normalised: what <see cref="ComputeCase.Holds"/> is checked against.
    /// </summary>
    private async Task<(string Text, string Answer)> RunAsync(CoreScenarioKit kit, World w, int rank, ComputeCase c, bool door, WebhookDeliveryTests.Receiver? receiver)
    {
        var arranged = await DumpIdsAsync(kit);
        var jobsArranged = await JobIdsAsync(kit);
        var first = (door ? DoorLane : SdkLane) + rank * Span;
        var run = new Run(new Probe.World(kit, first, first + Span - 1));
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
            var answerText = "";
            ChangeSet? changeSet = null;
            try
            {
                OrganizationService service;
                if (c.Who == Who.ChangeSet)
                {
                    (service, changeSet) = TestServices.NewOrganizationServiceInChangeSet(kit.Services, fx.AdminObjectId);
                    await changeSet.BeginAsync(CancellationToken.None);
                }
                else
                    service = ServiceOf(kit, w, c.Who);
                ModelResponse? answer = null;
                OrganizationResponse? sdkAnswer = null;
                try
                {
                    if (door) answer = await service.ExecuteAsync(modelRequest!);
                    else sdkAnswer = await service.ExecuteAsync(sdkRequest!);
                }
                catch (Exception ex)
                {
                    text.Append("fault: ").Append(FaultText(Unwrap(ex))).Append('\n');
                }
                // Outside the catch: an error of the harness itself fails the test rather than reading as a fault.
                if (sdkAnswer is not null) answer = sdkAnswer.ToModel();
                if (answer is not null) answerText = CoreDump.ValueText("answer", answer, fixedDates: true);
                text.Append(answerText);
            }
            finally
            {
                if (changeSet is not null) await changeSet.DisposeAsync();
            }
            // The SDK caller's request after the call, read into the model; the door's model request (the rollup's Target normalised in place).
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
            if (run.Read.Count > 0) text.Append(await Probe.StoredAsync(kit, [.. run.Read]));
            foreach (var rule in run.Rules) text.Append(await Probe.RuleAsync(kit, rule));
            return (_probe.Normalize(kit, text.ToString()), _probe.Normalize(kit, answerText));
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

    /// <summary>Runs every case of a section through the SDK member, then through the door, appending each difference.</summary>
    private async Task CompareAsync(CoreScenarioKit kit, World w, string section, IReadOnlyList<ComputeCase> cases, StringBuilder differences,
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

    // ==== Door_answers_like_the_sdk_edge_for_compute ===============================================================================

    /// <summary>
    /// S.2f6c3a, Decisions 4 to 6. Section <c>contexts</c>: <c>ContextDumpPlugin</c> at 10, 20 and 40 (rank 1), a webhook step at 40 (rank 3)
    /// and an asynchronous step at 40 (rank 5) on CalculateRollupField and ExecuteCosmosSqlQuery; as the administrator, a rollup of each
    /// kind (a count, a decimal sum, a Currency sum, a hierarchical sum) and of a <c>new_crgelastic</c> row, the elastic query with every
    /// parameter, with the two required ones, a first page and its second page; the publish and the unpublish; RetrieveDuplicates with and
    /// without <c>PagingInfo</c>, with a <c>BusinessEntity</c> with and without its key; BulkDetectDuplicates with a
    /// <c>QueryExpression</c> and recipients, and with a <c>FetchExpression</c>. Section <c>faults</c> (the steps of <c>contexts</c> still
    /// registered): each message as a member with the privileges, one without them and the non-member, on valid inputs and on inputs that
    /// differ by one (an unknown, a non-rollup or a secured column, a row that does not exist, a missing parameter, an unknown or a
    /// standard table, a rule that does not exist, a query of an unknown table); the rollup by key of a <c>new_crgelastic</c> row and a
    /// key on a <c>new_f6c3secure</c> row; then each in an open change set (with the rollup of a <c>new_crgelastic</c> row) and while the
    /// organization is locked for a migration (a test-owned <see cref="MigrationLock"/>), as the administrator. Section <c>steps</c>:
    /// <c>BridgeProbePlugin</c> at 20 replacing an input (<c>FieldName</c>, <c>QueryText</c>) or at 40 replacing an output (the rollup's
    /// <c>Entity</c> with a lookup, an option set collection and an aliased value, a string and null; the elastic query's <c>Result</c> with
    /// <c>HasMore</c> and a cookie, and a string), with a <c>ContextDumpPlugin</c> at 40 (rank 2); the door's answer holds the replaced
    /// output. Section <c>answers</c>: as the administrator and as the member, each rollup with the secured one, the elastic query of each
    /// column type, its pages and an empty result, RetrieveDuplicates with a next page and its last page, the bulk detection, the publish
    /// and the unpublish.
    /// </summary>
    [Fact]
    public async Task Door_answers_like_the_sdk_edge_for_compute()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await Probe.StartAsync(fx);
        var ids = new Probe.World(kit, 2000, 2049);
        var members = new Probe.Members(ids);
        var w = new World(ids, members, ids.Take("endpoint"), ids.Take("migration run"), ids.Take("missing row"));
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        await StepsAsync(new Probe.World(kit, 2000, 3999).ForgetRangeAsync, () => ForgetEndpointAsync(kit, w.Endpoint));
        var dumpsAtStart = await DumpIdsAsync(kit);
        var jobsAtStart = await JobIdsAsync(kit);
        var differences = new StringBuilder();
        try
        {
            kit.Name(NonMember, "non-member object id");
            await members.ArrangeAsync();
            // The dump step writes its log as the caller: both members may create and read pb_pipe2log.
            foreach (var role in new[] { members.MemberRole, members.OtherRole })
                foreach (var privilege in new[] { "prvCreatepb_Pipe2Log", "prvReadpb_Pipe2Log" })
                    await TestSql.ExecAsync(kit.ConnectionString, """
                        INSERT INTO data.roleprivileges (roleprivilegesid, roleid, privilegeid, privilegedepthmask, createdon, modifiedon, statecode, statuscode)
                        VALUES (NEWID(), @role, @privilege, @depth, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)
                        """, ("@role", role), ("@privilege", PrivilegeNames.IdOf(privilege)), ("@depth", (int)DepthMask.Global));
            kit.Cache.Invalidate();
            await ids.CosmosRowsAsync();
            var duplicates = await kit.DuplicatesAsync();
            await duplicates.SetOrganizationAsync(true, false);
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var registry = kit.Services.GetRequiredService<StepRegistry>();

            // ---- the requests, as the routes build them ---------------------------------------------------------------------------
            static OrganizationRequest RollupOf(EntityReference target, string? field)
            {
                var request = new CalculateRollupFieldRequest { Target = target };
                if (field is not null) request.FieldName = field;
                return request;
            }
            static EntityReference Row(Run r) => new(Secure, r.Row);
            OrganizationRequest CosmosOf(string? query, string? table = Cosmos, Action<OrganizationRequest>? more = null)
            {
                var request = new OrganizationRequest(CosmosQuery);
                if (query is not null) request["QueryText"] = query;
                if (table is not null) request["EntityLogicalName"] = table;
                request["PartitionId"] = w.Partition;
                more?.Invoke(request);
                return request;
            }
            static OrganizationRequest RuleMessage(string name, Guid? rule)
            {
                var request = new OrganizationRequest(name);
                if (rule is { } id) request["DuplicateRuleId"] = id;
                return request;
            }
            static Entity KeyedEntity(Guid id) => new(Secure, id) { [Probe.SecureId] = id };
            static OrganizationRequest RetrieveOf(Entity entity, string matching, PagingInfo? paging)
            {
                var request = new OrganizationRequest(Retrieve) { ["BusinessEntity"] = entity, ["MatchingEntityName"] = matching };
                if (paging is not null) request["PagingInfo"] = paging;
                return request;
            }
            static OrganizationRequest BulkOf(QueryBase query, Guid[]? to = null) => new(Bulk)
            {
                ["Query"] = query, ["JobName"] = "f6c3 door bulk", ["SendEmailNotification"] = false, ["TemplateId"] = Probe.Template,
                ["ToRecipients"] = to ?? [], ["CCRecipients"] = Array.Empty<Guid>(), ["RecurrencePattern"] = "",
                ["RecurrenceStartTime"] = new DateTime(2015, 7, 15, 5, 30, 0, DateTimeKind.Utc),
            };
            static PagingInfo Page(int number, int count) => new() { PageNumber = number, Count = count };
            var every = new ParameterCollection
            {
                { "@s", "text 1" }, { "@i", 10 }, { "@l", 9_000_000_001L }, { "@d", 1.5 }, { "@m", 13.5m }, { "@b", false },
            };
            const string ByEvery = "SELECT c.props.pb_name AS n FROM c WHERE c.props.new_text = @s AND c.props.new_whole = @i AND c.props.new_big = @l "
                + "AND c.props.new_float = @d AND c.props.new_decimal = @m AND c.props.new_flag = @b";

            // ---- the arrangements (as the administrator) -------------------------------------------------------------------------
            static async Task RollupRow(Run r)
            {
                r.Row = await r.World.RollupRowAsync("rollup row");
                r.Read.Add(r.Row);
            }
            static async Task ElasticRow(Run r) => r.ElasticRow = await r.World.ElasticRowAsync("elastic row");
            Func<Run, Task> WithDuplicates(int rows, bool published) => async r =>
            {
                r.First = await r.World.DuplicateRowAsync("duplicate row 1", Code);
                for (var k = 2; k <= rows; k++) await r.World.DuplicateRowAsync("duplicate row " + I(k), Code);
                r.Rules.Add(await r.World.RuleAsync(published ? "published rule" : "rule"));
                if (published) await duplicates.PublishAndRunAsync(r.Rule);
            };
            static async Task WithRule(Run r) => r.Rules.Add(await r.World.RuleAsync("rule"));
            Func<Run, Task> WithCookie(long pageSize) => async r =>
            {
                var page = await kit.Admin.ExecuteAsync(CosmosOf(Ordered, more: q => q["PageSize"] = pageSize));
                r.Cookie = ((Entity)page.Results["Result"]).GetAttributeValue<string>("PagingCookie") ?? "";
            };

            // ---- contexts --------------------------------------------------------------------------------------------------------
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, Probe.DumpType);
            types.Add(dumpType);
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, w.Endpoint)
            {
                ["name"] = "f6c3 door hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6c3-d00r",
            });
            var contextSteps = new List<Guid>();
            foreach (var message in new[] { Rollup, CosmosQuery })
            {
                foreach (var stage in new[] { 10, 20, 40 })
                    contextSteps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, stage, rank: 1, config: TestEntities.PipeLog2));
                contextSteps.Add(await WebApiActionProbeTests.WebhookStepAsync(kit, w.Endpoint, message, 3));
                contextSteps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, 40, mode: 1, rank: 5, config: TestEntities.PipeLog2));
            }
            steps.AddRange(contextSteps);
            registry.Invalidate();
            await CompareAsync(kit, w, "contexts", [
                new("CalculateRollupField of a count", r => RollupOf(Row(r), Probe.Count), false, RollupRow),
                new("CalculateRollupField of a sum of a decimal", r => RollupOf(Row(r), Probe.Total), false, RollupRow),
                new("CalculateRollupField of a Currency sum", r => RollupOf(Row(r), Probe.MoneyTotal), false, RollupRow),
                new("CalculateRollupField of a hierarchical Currency sum", r => RollupOf(Row(r), Probe.Tree), false, RollupRow),
                new("CalculateRollupField of a new_crgelastic row", r => RollupOf(new EntityReference(Elastic, r.ElasticRow), "new_name"), true, ElasticRow),
                new("ExecuteCosmosSqlQuery with every parameter", _ => CosmosOf(ByEvery, more: q =>
                {
                    q["QueryParameters"] = every;
                    q["PageSize"] = 5L;
                }), false),
                new("ExecuteCosmosSqlQuery with the two required parameters", _ =>
                    new OrganizationRequest(CosmosQuery) { ["QueryText"] = "SELECT c.props.pb_name AS n FROM c WHERE c.props.pb_name = 'f6c3-c-2'", ["EntityLogicalName"] = Cosmos },
                    false),
                new("ExecuteCosmosSqlQuery, the first page (PageSize 2)", _ => CosmosOf(Ordered, more: q => q["PageSize"] = 2L), false),
                new("ExecuteCosmosSqlQuery, the second page (its cookie)", r => CosmosOf(Ordered, more: q =>
                {
                    q["PageSize"] = 2L;
                    q["PagingCookie"] = r.Cookie;
                }), false, WithCookie(2)),
                new("PublishDuplicateRule", r => RuleMessage(Publish, r.Rule), false, WithDuplicates(2, false)),
                new("UnpublishDuplicateRule", r => RuleMessage(Unpublish, r.Rule), false, WithDuplicates(2, true)),
                new("RetrieveDuplicates with PagingInfo, a BusinessEntity with its key", r => RetrieveOf(KeyedEntity(r.First), Secure, Page(1, 50)), false,
                    WithDuplicates(2, true)),
                new("RetrieveDuplicates without PagingInfo, a BusinessEntity without its key", _ => RetrieveOf(new Entity(Secure) { ["new_code"] = Code }, Secure, null),
                    false, WithDuplicates(2, true)),
                new("BulkDetectDuplicates with a QueryExpression, recipients as ids", _ => BulkOf(new QueryExpression(Secure), [kit.Caller.UserId]), false,
                    WithDuplicates(2, true)),
                new("BulkDetectDuplicates with a FetchExpression", _ => BulkOf(new FetchExpression($"<fetch><entity name='{Secure}' /></fetch>")), false,
                    WithDuplicates(2, true)),
            ], differences, receiver);

            // ---- faults (the steps of contexts stay registered) ------------------------------------------------------------------
            var faults = new List<ComputeCase>();
            foreach (var who in new[] { Who.Member, Who.Other, Who.NonMember })
            {
                var prefix = who switch
                {
                    Who.Member => "a member with the privileges: ",
                    Who.Other => "a member without the privileges: ",
                    _ => "the non-member: ",
                };
                var refused = who != Who.Member;
                ComputeCase Case(string name, Func<Run, OrganizationRequest> sdk, bool fails, Func<Run, Task>? arrange = null, bool answers = false) =>
                    new(prefix + name, sdk, !answers && (fails || refused), arrange, who);
                faults.AddRange([
                    Case("CalculateRollupField", r => RollupOf(Row(r), Probe.Count), false, RollupRow),
                    Case("CalculateRollupField, an unknown column", r => RollupOf(Row(r), "new_f6c3nosuch"), true, RollupRow),
                    Case("CalculateRollupField, a column that is not a rollup column", r => RollupOf(Row(r), "new_name"), true, RollupRow),
                    Case("CalculateRollupField, a secured rollup column", r => RollupOf(Row(r), Probe.SecureTotal), false, RollupRow),
                    Case("CalculateRollupField, a row that does not exist", _ => RollupOf(new EntityReference(Secure, w.Missing), Probe.Count), true),
                    Case("CalculateRollupField, no FieldName", r => RollupOf(Row(r), null), true, RollupRow),
                    Case("CalculateRollupField, a Target of an unknown table", _ => RollupOf(new EntityReference("new_f6c3nosuch", w.Missing), Probe.Count), true),
                    Case("CalculateRollupField by key of a new_crgelastic row", r => RollupOf(new EntityReference(Elastic, Probe.ElasticId, r.ElasticRow), "new_name"),
                        true, ElasticRow),
                    Case("CalculateRollupField by key of a new_f6c3secure row", r => RollupOf(new EntityReference(Secure, Probe.SecureId, r.Row), Probe.Count),
                        true, RollupRow),
                    Case("ExecuteCosmosSqlQuery", _ => CosmosOf(Ordered), false),
                    Case("ExecuteCosmosSqlQuery, an unknown table", _ => CosmosOf(Ordered, "new_f6c3nosuch"), true),
                    Case("ExecuteCosmosSqlQuery, a table that is not elastic", _ => CosmosOf(Ordered, Secure), true),
                    Case("ExecuteCosmosSqlQuery, a QueryText that does not parse", _ => CosmosOf("SELECT FROM"), true),
                    Case("ExecuteCosmosSqlQuery, no QueryText", _ => CosmosOf(null), true),
                    Case("PublishDuplicateRule", r => RuleMessage(Publish, r.Rule), false, WithRule),
                    Case("PublishDuplicateRule, a rule that does not exist", _ => RuleMessage(Publish, w.Missing), true),
                    Case("PublishDuplicateRule, no DuplicateRuleId", _ => RuleMessage(Publish, null), true),
                    Case("UnpublishDuplicateRule", r => RuleMessage(Unpublish, r.Rule), false, WithDuplicates(1, true)),
                    Case("UnpublishDuplicateRule, a rule that does not exist", _ => RuleMessage(Unpublish, w.Missing), true),
                    Case("RetrieveDuplicates", r => RetrieveOf(KeyedEntity(r.First), Secure, Page(1, 50)), false, WithDuplicates(2, true)),
                    Case("RetrieveDuplicates, an unknown MatchingEntityName", r => RetrieveOf(KeyedEntity(r.First), "new_f6c3nosuch", Page(1, 50)), true,
                        WithDuplicates(2, true)),
                    Case("RetrieveDuplicates, a MatchingEntityName without a published rule", r => RetrieveOf(KeyedEntity(r.First), "account", Page(1, 50)), false,
                        WithDuplicates(2, true)),
                    Case("RetrieveDuplicates, a BusinessEntity of an unknown table", _ => RetrieveOf(new Entity("new_f6c3nosuch"), Secure, Page(1, 50)), true),
                    Case("BulkDetectDuplicates", _ => BulkOf(new QueryExpression(Secure)), false, WithDuplicates(2, true)),
                    Case("BulkDetectDuplicates, a QueryExpression of an unknown table", _ => BulkOf(new QueryExpression("new_f6c3nosuch")), true, WithDuplicates(2, true)),
                    Case("BulkDetectDuplicates, a FetchExpression that is not FetchXML", _ => BulkOf(new FetchExpression("f6c3")), true, WithDuplicates(2, true)),
                ]);
            }
            // Each in an open change set (rolled back), then while the organization is locked for a migration, as the administrator.
            foreach (var who in new[] { Who.ChangeSet, Who.Locked })
            {
                var prefix = who == Who.ChangeSet ? "a change set: " : "locked: ";
                var locked = who == Who.Locked;
                faults.AddRange([
                    new(prefix + "CalculateRollupField", r => RollupOf(Row(r), Probe.Count), locked, RollupRow, who),
                    new(prefix + "ExecuteCosmosSqlQuery", _ => CosmosOf(Ordered), locked, null, who),
                    new(prefix + "PublishDuplicateRule", r => RuleMessage(Publish, r.Rule), locked, WithRule, who),
                    new(prefix + "UnpublishDuplicateRule", r => RuleMessage(Unpublish, r.Rule), locked, WithDuplicates(1, true), who),
                    new(prefix + "RetrieveDuplicates", r => RetrieveOf(KeyedEntity(r.First), Secure, Page(1, 50)), false, WithDuplicates(2, true), who),
                    new(prefix + "BulkDetectDuplicates", _ => BulkOf(new QueryExpression(Secure)), locked, WithDuplicates(2, true), who),
                ]);
            }
            faults.Add(new("a change set: CalculateRollupField of a new_crgelastic row", r => RollupOf(new EntityReference(Elastic, r.ElasticRow), "new_name"), true,
                ElasticRow, Who.ChangeSet));
            await CompareAsync(kit, w, "faults", faults, differences, receiver);
            await ForgetRegistrationsAsync(kit, contextSteps, []);
            steps.RemoveAll(contextSteps.Contains);

            // ---- steps -----------------------------------------------------------------------------------------------------------
            var bridgeType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, Probe.BridgeType);
            types.Add(bridgeType);
            Func<Run, Task> WithStep(Func<Run, Task>? arrange, string message, int stage, string config) => async r =>
            {
                if (arrange is not null) await arrange(r);
                var replaced = config.Replace("{row}", r.Row.ToString("D"), StringComparison.Ordinal);
                r.Steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, bridgeType, message, null, stage, rank: 1, config: replaced));
                r.Steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, 40, rank: 2, config: TestEntities.PipeLog2));
            };
            await CompareAsync(kit, w, "steps", [
                new("input|FieldName at 20: CalculateRollupField", r => RollupOf(Row(r), Probe.Count), false,
                    WithStep(RollupRow, Rollup, 20, "input|FieldName=string:" + Probe.Total)),
                new("input|QueryText at 20: ExecuteCosmosSqlQuery", _ => CosmosOf(Ordered), false,
                    WithStep(null, CosmosQuery, 20, "input|QueryText=string:SELECT c.props.pb_name AS n FROM c WHERE c.props.pb_name = 'f6c3-c-3'")),
                new("output|Entity (a lookup, an option set collection, an aliased value) at 40: CalculateRollupField", r => RollupOf(Row(r), Probe.Count), false,
                    WithStep(RollupRow, Rollup, 40, $"output|Entity=record:{Secure},{{row}},lookup,choices,aliased"), Holds: "f6c3 aliased"),
                new("output|Entity=string at 40: CalculateRollupField", r => RollupOf(Row(r), Probe.Count), false,
                    WithStep(RollupRow, Rollup, 40, "output|Entity=string:f6c3 not a record"), Holds: "f6c3 not a record"),
                new("output|Entity=null at 40: CalculateRollupField", r => RollupOf(Row(r), Probe.Count), false,
                    WithStep(RollupRow, Rollup, 40, "output|Entity=null:")),
                new("output|Result (HasMore, a cookie) at 40: ExecuteCosmosSqlQuery", _ => CosmosOf(Ordered), false,
                    WithStep(null, CosmosQuery, 40, """output|Result=expando:true;f6c3-cookie;[{"n":"f6c3 replaced"}]"""), Holds: "f6c3-cookie"),
                new("output|Result=string at 40: ExecuteCosmosSqlQuery", _ => CosmosOf(Ordered), false,
                    WithStep(null, CosmosQuery, 40, "output|Result=string:f6c3 not a record"), Holds: "f6c3 not a record"),
            ], differences);

            // ---- answers ---------------------------------------------------------------------------------------------------------
            var answers = new List<ComputeCase>();
            foreach (var who in new[] { Who.Admin, Who.Member })
            {
                var prefix = who == Who.Admin ? "the administrator: " : "a member with the privileges: ";
                ComputeCase Case(string name, Func<Run, OrganizationRequest> sdk, Func<Run, Task>? arrange = null) => new(prefix + name, sdk, false, arrange, who);
                foreach (var field in new[] { Probe.Count, Probe.Total, Probe.MoneyTotal, Probe.Tree, Probe.SecureTotal })
                    answers.Add(Case("CalculateRollupField of " + field, r => RollupOf(Row(r), field), RollupRow));
                answers.AddRange([
                    Case("ExecuteCosmosSqlQuery of each column type", _ => CosmosOf("SELECT c.props.pb_name AS n, c.props.new_whole AS w, c.props.new_big AS b, "
                        + "c.props.new_decimal AS d, c.props.new_float AS f, c.props.new_flag AS g, c.props.new_text AS t FROM c ORDER BY c.props.new_whole")),
                    Case("ExecuteCosmosSqlQuery, the last page", r => CosmosOf(Ordered, more: q =>
                    {
                        q["PageSize"] = 2L;
                        q["PagingCookie"] = r.Cookie;
                    }), WithCookie(2)),
                    Case("ExecuteCosmosSqlQuery, an empty result", _ => CosmosOf("SELECT c.props.pb_name AS n FROM c WHERE c.props.pb_name = 'f6c3-none'")),
                    Case("PublishDuplicateRule", r => RuleMessage(Publish, r.Rule), WithDuplicates(4, false)),
                    Case("RetrieveDuplicates, a next page", r => RetrieveOf(KeyedEntity(r.First), Secure, Page(1, 2)), WithDuplicates(4, true)),
                    Case("RetrieveDuplicates, the last page", r => RetrieveOf(KeyedEntity(r.First), Secure, Page(2, 2)), WithDuplicates(4, true)),
                    Case("BulkDetectDuplicates", _ => BulkOf(new QueryExpression(Secure)), WithDuplicates(2, true)),
                    Case("UnpublishDuplicateRule", r => RuleMessage(Unpublish, r.Rule), WithDuplicates(1, true)),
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
            $"{nameof(Door_answers_like_the_sdk_edge_for_compute)}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));
        differences.ToString().Should().BeEmpty(
            "the model door answers as the SDK edge for CalculateRollupField, ExecuteCosmosSqlQuery and the four duplicate detection messages");
    }

    // ==== Compute_names_pass_the_door_filter ========================================================================================

    /// <summary>
    /// Each of the six names, as a request with no parameter, answers through the door what <c>ExecuteAsync(OrganizationRequest)</c>
    /// answers (the same fault type, code, status and text), never the door's <see cref="NotSupportedException"/>; each name with its
    /// first letter lowercased is refused by the door with that exception, its text unchanged (names compared ordinal).
    /// </summary>
    [Fact]
    public async Task Compute_names_pass_the_door_filter()
    {
        await using var kit = await Probe.StartAsync(fx);
        var service = TestServices.NewOrganizationService(kit.Services, fx.AdminObjectId);
        foreach (var name in Probe.Messages)
        {
            var sdk = await OutcomeAsync(async () => (await service.ExecuteAsync(new OrganizationRequest(name))).ToModel());
            var door = await OutcomeAsync(() => service.ExecuteAsync(new ModelRequest { Name = name }));
            door.Should().NotStartWith(nameof(NotSupportedException), name);
            door.Should().Be(sdk, name);
        }
        foreach (var name in Probe.Messages.Select(n => char.ToLowerInvariant(n[0]) + n[1..]))
        {
            var call = () => service.ExecuteAsync(new ModelRequest { Name = name });
            (await call.Should().ThrowExactlyAsync<NotSupportedException>(name)).Which.Message.Should()
                .Be($"The model door of the organization service does not take '{name}' yet: use the SDK member.");
        }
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
