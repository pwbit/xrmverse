using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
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
using World = Xrmd.Integration.Tests.WebApiActionProbeTests.World;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c1, Task 2: the organization service's model door (<see cref="OrganizationService.ExecuteAsync(ModelRequest, CancellationToken)"/>)
/// takes the record team, role privilege, queue, email and workflow messages and answers as <c>ExecuteAsync(OrganizationRequest)</c>
/// answers the typed SDK request the Web API's routes send today. Each case runs twice, once through the SDK member and once through the
/// door with the model twin of a fresh copy of the same request (<see cref="SdkMessages.ToModel(OrganizationRequest)"/>); both runs must
/// write the same text: the answer (the SDK answer read into the model) or the fault, the request after the call (the SDK caller's
/// request read into the model, the door's model request), the <c>ContextDumpPlugin</c> dumps, the webhook bodies, the queued jobs and
/// the rows read back. The world of <see cref="WebApiActionProbeTests.World"/> (users, roles, queues, workflows; ids <c>05xx</c>) is
/// shared by both runs and put back between them; the emails, queue items, access teams and privileges a case uses are made fresh for
/// each run (the emails of the door's run 20 ids further), and ids are written by role, so the two runs compare equal when they behave
/// alike.
/// </summary>
[Collection("xrmd")]
public sealed class OrganizationActionDoorTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string DumpType = "Xrmd.TestPlugins.ContextDumpPlugin", BridgeType = "Xrmd.TestPlugins.BridgeProbePlugin";
    private const string Sensor = "new_ed1sensor";

    /// <summary>The fixed id <c>d0d0d0d0-0000-4000-8000-0000f6c1{n:D4}</c> (this class: 0500 to 0599).</summary>
    private static Guid Fixed(int n) => WebApiActionProbeTests.Fixed(n);

    /// <summary>The run id of the migration lock (an offset the world leaves free).</summary>
    private static Guid LockRun => Fixed(570);

    /// <summary>The messages the steps of the <c>contexts</c> section are registered on.</summary>
    private static readonly string[] StepMessages =
    [
        "AddUserToRecordTeam", "RemoveUserFromRecordTeam", QueueSchema.AddToQueue, QueueSchema.RemoveFromQueue, QueueSchema.RouteTo,
        QueueSchema.AddPrincipalToQueue, QueueSchema.PickFromQueue, QueueSchema.ReleaseToQueue, QueueSchema.RetrieveUserQueues, "SendEmail",
    ];

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    // ==== the cases ==================================================================================================================

    /// <summary>
    /// The state of one run: the offset of its emails (0 for the SDK member's run, 20 for the door's), the queue item its arrangement
    /// made and the steps it registered (removed by id after the run).
    /// </summary>
    private sealed class Run(World w, int emails)
    {
        public Guid Email(int k) => w.Email(emails + k);

        public int Index(int k) => emails + k;

        public Guid Item { get; set; }

        public List<Guid> Steps { get; } = [];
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
    /// A case: the typed SDK request as the route builds it, whether the SDK run faults (a guard that keeps the table meaningful), the
    /// arrangement, the caller and the emails read back after the run.
    /// </summary>
    private sealed record ActionCase(string Name, Func<Run, OrganizationRequest> Sdk, bool Faults, Func<Run, Task>? Arrange = null,
        Who Who = Who.Admin, int[]? Emails = null);

    // ==== the arrangement ==========================================================================================================

    /// <summary>The kit on the shared organization with <c>pb_pipe2log</c> and the elastic probe table made.</summary>
    private static async Task<CoreScenarioKit> StartAsync(XrmdFixture fx)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await kit.EnsurePipeAsync();
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        return kit;
    }

    /// <summary>Removes, by id, the tasks the world's workflows made (their parties, rows and activity pointers).</summary>
    private static async Task ForgetTasksAsync(CoreScenarioKit kit, World w)
    {
        var tasks = (await TestSql.RowsAsync(kit.ConnectionString, "SELECT activityid FROM data.task WHERE subject = @s", ("@s", w.TaskSubject)))
            .Select(r => (Guid)r[0]!).ToList();
        if (tasks.Count == 0) return;
        var ids = string.Join(", ", tasks.Select(t => "'" + t.ToString("D") + "'"));
        await StepsAsync(
            () => kit.ExecAsync($"DELETE FROM data.activityparty WHERE activityid IN ({ids})"),
            () => kit.ExecAsync($"DELETE FROM data.task WHERE activityid IN ({ids})"),
            () => kit.ExecAsync($"DELETE FROM data.activitypointer WHERE activityid IN ({ids})"));
    }

    /// <summary>
    /// An organization service of the administrator on the host's services holding <paramref name="migrationLock"/> (the lock
    /// <c>MigrationLockTests</c> loads into a host, set here on an instance of its own, so the shared organization is never locked).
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
            migrationLock: migrationLock);
    }

    // ==== a run ======================================================================================================================

    private static readonly Regex IsoDate = new(@"\b(\d{4})-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?Z");
    private static readonly Regex DumpVersion = new(@"(versionnumber: Int64:)\d+");
    private static readonly Regex DumpRowVersion = new(@"(RowVersion: String:"")\d+");
    private static readonly Regex PayloadVersion = new(@"(""key"": ""versionnumber"",\s*""value"": )\d+");

    /// <summary>
    /// The run's text with later ISO dates <c>{date}</c>, version numbers and row versions by role, a custom table's object type code
    /// <c>OTC={otc}</c> and ids by the kit (<see cref="GuardKit.Normalize"/>).
    /// </summary>
    private static string Normalize(CoreScenarioKit kit, string text)
    {
        text = IsoDate.Replace(text, m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) < CoreDump.FixedDateYear ? m.Value : "{date}");
        text = DumpVersion.Replace(text, "$1{version}");
        text = DumpRowVersion.Replace(text, "$1{rowversion}");
        text = PayloadVersion.Replace(text, "$1\"{version}\"");
        return GuardKit.Normalize(kit, text);
    }

    private OrganizationService ServiceOf(CoreScenarioKit kit, World w, Who who) => who switch
    {
        Who.Member => TestServices.NewOrganizationService(kit.Services, w.MemberOid),
        Who.Other => TestServices.NewOrganizationService(kit.Services, w.OtherOid),
        Who.NonMember => TestServices.NewOrganizationService(kit.Services, NonMember),
        Who.Locked => LockedService(kit, Locked()),
        _ => TestServices.NewOrganizationService(kit.Services, fx.AdminObjectId),
    };

    private static MigrationLock Locked()
    {
        var migrationLock = new MigrationLock();
        migrationLock.Set(LockRun);
        return migrationLock;
    }

    /// <summary>
    /// One run of a case: the world put back as arranged and its emails and workflow tasks removed, the case's arrangement, then the call
    /// and the answer or the fault, the request after the call, the dumps, the webhook bodies, the queued jobs and the rows read back,
    /// normalised. What the run made is removed after it.
    /// </summary>
    private async Task<string> RunAsync(CoreScenarioKit kit, World w, ActionCase c, bool door, WebhookDeliveryTests.Receiver? receiver)
    {
        await w.ResetAsync();
        await w.RedraftAsync(0, "door");
        await ForgetTasksAsync(kit, w);
        var arranged = await DumpIdsAsync(kit);
        var jobsArranged = await JobIdsAsync(kit);
        var run = new Run(w, door ? 20 : 0);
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
                try
                {
                    answer = door ? await service.ExecuteAsync(modelRequest!) : (await service.ExecuteAsync(sdkRequest!)).ToModel();
                }
                catch (Exception ex)
                {
                    text.Append("fault: ").Append(FaultText(Unwrap(ex))).Append('\n');
                }
                // Outside the catch: an error of the harness itself fails the test rather than reading as a fault.
                if (answer is not null) text.Append(CoreDump.ValueText("answer", answer, fixedDates: true));
            }
            finally
            {
                if (changeSet is not null) await changeSet.DisposeAsync();
            }
            text.Append(CoreDump.ValueText("request after the call", door ? modelRequest : sdkRequest!.ToModel(), fixedDates: true));
            text.Append(await DumpsAsync(kit, dumpsBefore));
            if (receiver is not null)
            {
                var bodies = receiver.Requests.ToList();
                text.Append("webhook bodies: ").Append(I(bodies.Count)).Append('\n');
                foreach (var received in bodies) text.Append(Payload(received.Text, sortKeyValues: false)).Append('\n');
                receiver.Errors.Should().BeEmpty();
            }
            text.Append(await WebApiBulkProbeTests.OrderedJobsAsync(kit, jobsBefore));
            await w.NameTeamsAsync();
            text.Append(await w.StoredAsync([.. (c.Emails ?? []).Select(run.Index)]));
            return Normalize(kit, text.ToString());
        }
        finally
        {
            await StepsAsync(
                () => ForgetDumpsAsync(kit, arranged),
                () => ForgetJobsAsync(kit, jobsArranged),
                () => ForgetRegistrationsAsync(kit, run.Steps, []),
                () => ForgetTasksAsync(kit, w));
        }
    }

    /// <summary>Runs every case of a section through the SDK member, then through the door, appending each difference.</summary>
    private async Task CompareAsync(CoreScenarioKit kit, World w, string section, IReadOnlyList<ActionCase> cases, StringBuilder differences,
        WebhookDeliveryTests.Receiver? receiver = null)
    {
        foreach (var c in cases)
        {
            var sdk = await RunAsync(kit, w, c, door: false, receiver);
            var door = await RunAsync(kit, w, c, door: true, receiver);
            output.WriteLine($"=== {section}: {c.Name} ===\n{sdk}");
            if (sdk.StartsWith("fault: ", StringComparison.Ordinal) != c.Faults)
                differences.Append("=== ").Append(section).Append(": ").Append(c.Name).Append(" ===\nthe SDK run ")
                    .Append(c.Faults ? "answers" : "faults").Append(", against the case's arrangement:\n").Append(sdk);
            if (sdk != door)
                differences.Append("=== ").Append(section).Append(": ").Append(c.Name).Append(" ===\n--- SDK member\n").Append(sdk)
                    .Append("--- model door\n").Append(door);
        }
    }

    // ==== Door_answers_like_the_sdk_edge_for_actions ==============================================================================

    /// <summary>
    /// Review Focus 1 to 5. Section <c>contexts</c>: <c>ContextDumpPlugin</c> at 10, 20 and 40 (rank 1), a webhook step at 40 (rank 3)
    /// and an asynchronous step at 40 (rank 5) on each message of <see cref="StepMessages"/>; each of the thirteen messages as the
    /// administrator, with and without each optional input (<c>BusinessUnitId</c>, <c>SourceQueueId</c>, <c>QueueItemProperties</c>
    /// with a choice, a lookup and a date, <c>TrackingToken</c>), SendEmail with <c>IssueSend</c> true and false, ExecuteWorkflow of a
    /// background and a real-time workflow, RouteTo a queue and a user, PickFromQueue removing the item or not. Section <c>faults</c> (the
    /// steps of <c>contexts</c> still registered): each message as a member with the privileges, one without them and the non-member,
    /// on valid inputs, a row that does not exist (the user, the team template, the record, the role, the privilege, the queue, the
    /// item, the worker, the email, the workflow), a workflow not on demand or not activated, a parameter missing or of another type, a
    /// target of a third type, a user without a default queue; then the thirteen in an open change set and AddToQueue there of a row of an
    /// elastic table, and the thirteen while the organization is locked for a migration, as the administrator. Section <c>steps</c>:
    /// <c>BridgeProbePlugin</c> at 20 replacing an input (<c>IssueSend</c>, <c>TrackingToken</c>, <c>RemoveQueueItem</c>, <c>Target</c>
    /// and <c>DestinationQueueId</c> of AddToQueue) or at 40 replacing an output (<c>AccessTeamId</c>, <c>QueueItemId</c>,
    /// <c>Subject</c>) or a column of each row of RetrieveUserQueues, with a <c>ContextDumpPlugin</c> at 40 (rank 2) on the same message.
    /// </summary>
    [Fact]
    public async Task Door_answers_like_the_sdk_edge_for_actions()
    {
        await using var kit = await StartAsync(fx);
        var w = new World(kit, 500);
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        var dumpsAtStart = await DumpIdsAsync(kit);
        var jobsAtStart = await JobIdsAsync(kit);
        Task CleanAsync() => StepsAsync(
            () => ForgetRegistrationsAsync(kit, steps, types),
            () => ForgetEndpointAsync(kit, w.Endpoint),
            () => ForgetTasksAsync(kit, w),
            () => w.ForgetAsync(),
            () => ForgetDumpsAsync(kit, dumpsAtStart),
            () => ForgetJobsAsync(kit, jobsAtStart));
        await CleanAsync();
        var differences = new StringBuilder();
        try
        {
            // The emails of the door's run (20 ids further) are named as those of the SDK member's run.
            for (var k = 0; k < 20; k++) kit.Name(w.Email(k + 20), "email " + I(k));
            w.Name();
            kit.Name(LockRun, "migration run");
            await w.ArrangeAsync();
            // The dump step writes its log as the caller: both members may create and read pb_pipe2log.
            foreach (var role in new[] { w.MemberRole, w.OtherRole })
                foreach (var privilege in new[] { "prvCreatepb_Pipe2Log", "prvReadpb_Pipe2Log" })
                    await TestSql.ExecAsync(kit.ConnectionString, """
                        INSERT INTO data.roleprivileges (roleprivilegesid, roleid, privilegeid, privilegedepthmask, createdon, modifiedon, statecode, statuscode)
                        VALUES (NEWID(), @role, @privilege, @depth, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)
                        """, ("@role", role), ("@privilege", PrivilegeNames.IdOf(privilege)), ("@depth", (int)DepthMask.Global));
            kit.Cache.Invalidate();
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var registry = kit.Services.GetRequiredService<StepRegistry>();
            var readAccount = PrivilegeNames.IdOf("prvReadAccount");
            var account = new EntityReference("account", w.Account);

            // ---- the requests, as the routes build them ---------------------------------------------------------------------------
            OrganizationRequest AddTeam(Guid user, Guid template, EntityReference record) =>
                new AddUserToRecordTeamRequest { Record = record, SystemUserId = user, TeamTemplateId = template };
            OrganizationRequest RemoveTeam(Guid user, Guid template, EntityReference record) =>
                new RemoveUserFromRecordTeamRequest { Record = record, SystemUserId = user, TeamTemplateId = template };
            OrganizationRequest AddPrivileges(Guid role, Guid privilege, PrivilegeDepth depth, Guid businessUnit) => new AddPrivilegesRoleRequest
            {
                RoleId = role, Privileges = [new RolePrivilege { PrivilegeId = privilege, Depth = depth, BusinessUnitId = businessUnit }],
            };
            OrganizationRequest RemovePrivilege(Guid role, Guid privilege) => new RemovePrivilegeRoleRequest { RoleId = role, PrivilegeId = privilege };
            OrganizationRequest AddToQueue(Guid queue, EntityReference target, Guid? source = null, Entity? properties = null)
            {
                var request = new AddToQueueRequest { DestinationQueueId = queue, Target = target };
                if (source is { } s) request.SourceQueueId = s;
                if (properties is not null) request.QueueItemProperties = properties;
                return request;
            }
            OrganizationRequest RemoveFromQueue(Guid item) => new RemoveFromQueueRequest { QueueItemId = item };
            OrganizationRequest RouteTo(EntityReference target, Guid item) => new RouteToRequest { Target = target, QueueItemId = item };
            OrganizationRequest AddPrincipal(Guid queue, Entity principal) => new AddPrincipalToQueueRequest { QueueId = queue, Principal = principal };
            OrganizationRequest Pick(Guid item, Guid worker, bool remove) => new PickFromQueueRequest { QueueItemId = item, WorkerId = worker, RemoveQueueItem = remove };
            OrganizationRequest Release(Guid item) => new ReleaseToQueueRequest { QueueItemId = item };
            OrganizationRequest UserQueues(Guid user, bool includePublic) => new RetrieveUserQueuesRequest { UserId = user, IncludePublic = includePublic };
            OrganizationRequest SendEmail(Guid email, bool issueSend, string? token = null)
            {
                var request = new SendEmailRequest { EmailId = email, IssueSend = issueSend };
                if (token is not null) request.TrackingToken = token;
                return request;
            }
            OrganizationRequest ExecuteWorkflow(Guid workflow, Guid entity) => new ExecuteWorkflowRequest { WorkflowId = workflow, EntityId = entity };
            EntityReference EmailRef(Run r, int k) => new("email", r.Email(k));
            EntityReference QueueRef(Guid queue) => new("queue", queue);
            EntityReference UserRef(Guid user) => new("systemuser", user);

            // ---- the arrangements -----------------------------------------------------------------------------------------------
            Func<Run, Task> Emails(params int[] ks) => async r =>
            {
                foreach (var k in ks) await w.EmailAsync(r.Index(k), "f6c1 door email " + I(k));
            };
            Func<Run, Task> ItemIn(int k, Guid queue) => async r =>
            {
                await Emails(k)(r);
                r.Item = await w.ItemAsync(r.Email(k), queue, "queue item");
            };
            Func<Run, Task> Picked(int k) => async r =>
            {
                await ItemIn(k, w.Queue1)(r);
                await kit.Admin.ExecuteAsync(new PickFromQueueRequest { QueueItemId = r.Item, WorkerId = w.User, RemoveQueueItem = false });
            };
            async Task UserInQueue1(Run r) =>
                await kit.Admin.ExecuteAsync(new AddPrincipalToQueueRequest { QueueId = w.Queue1, Principal = new Entity("systemuser", w.User) });
            async Task TeamAdded(Run r) => await kit.Admin.ExecuteAsync(AddTeam(w.User, w.Template, account));
            async Task Granted(Run r)
            {
                await TestSql.ExecAsync(kit.ConnectionString, """
                    INSERT INTO data.roleprivileges (roleprivilegesid, roleid, privilegeid, privilegedepthmask, createdon, modifiedon, statecode, statuscode)
                    VALUES (NEWID(), @role, @privilege, 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)
                    """, ("@role", w.Role), ("@privilege", readAccount));
                kit.Cache.Invalidate();
            }
            // The member with the privileges is a member of both private queues, so a private queue's read check passes for it.
            async Task Callers(Run r)
            {
                foreach (var queue in new[] { w.Queue1, w.Queue2 })
                    await kit.Admin.ExecuteAsync(new AddPrincipalToQueueRequest { QueueId = queue, Principal = new Entity("systemuser", w.Member) });
            }
            Func<Run, Task> All(params Func<Run, Task>?[] arrangements) => async r =>
            {
                foreach (var arrange in arrangements)
                    if (arrange is not null) await arrange(r);
            };

            // ---- contexts --------------------------------------------------------------------------------------------------------
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, DumpType);
            types.Add(dumpType);
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, w.Endpoint)
            {
                ["name"] = "f6c1 door hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6c1-d00r",
            });
            var contextSteps = new List<Guid>();
            foreach (var message in StepMessages)
            {
                foreach (var stage in new[] { 10, 20, 40 })
                    contextSteps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, stage, rank: 1, config: TestEntities.PipeLog2));
                contextSteps.Add(await WebApiActionProbeTests.WebhookStepAsync(kit, w.Endpoint, message, 3));
                contextSteps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, 40, mode: 1, rank: 5, config: TestEntities.PipeLog2));
            }
            steps.AddRange(contextSteps);
            registry.Invalidate();
            var queueItemProperties = new Entity(QueueSchema.QueueItem)
            {
                ["priority"] = 7, ["statuscode"] = new OptionSetValue(1), ["workerid"] = UserRef(w.User),
                ["enteredon"] = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            };
            await CompareAsync(kit, w, "contexts", [
                new("AddUserToRecordTeam", _ => AddTeam(w.User, w.Template, account), false),
                new("RemoveUserFromRecordTeam", _ => RemoveTeam(w.User, w.Template, account), false, TeamAdded),
                new("AddPrivilegesRole without BusinessUnitId", _ => AddPrivileges(w.Role, readAccount, PrivilegeDepth.Local, Guid.Empty), false),
                new("AddPrivilegesRole with BusinessUnitId", _ => AddPrivileges(w.Role, readAccount, PrivilegeDepth.Global, kit.Caller.BusinessUnitId), false),
                new("RemovePrivilegeRole", _ => RemovePrivilege(w.Role, readAccount), false, Granted),
                new("AddToQueue", r => AddToQueue(w.Queue1, EmailRef(r, 0)), false, Emails(0), Emails: [0]),
                new("AddToQueue with SourceQueueId", r => AddToQueue(w.Queue2, EmailRef(r, 1), w.Queue1), false, ItemIn(1, w.Queue1), Emails: [1]),
                new("AddToQueue with QueueItemProperties (a choice, a lookup and a date)", r => AddToQueue(w.Queue1, EmailRef(r, 2), properties: queueItemProperties),
                    false, Emails(2), Emails: [2]),
                new("RemoveFromQueue", r => RemoveFromQueue(r.Item), false, ItemIn(3, w.Queue1), Emails: [3]),
                new("RouteTo a queue", r => RouteTo(QueueRef(w.Queue2), r.Item), false, ItemIn(4, w.Queue1), Emails: [4]),
                new("RouteTo a user", r => RouteTo(UserRef(w.Member), r.Item), false, ItemIn(5, w.Queue1), Emails: [5]),
                new("AddPrincipalToQueue", _ => AddPrincipal(w.Queue2, new Entity("systemuser", w.User)), false),
                new("PickFromQueue", r => Pick(r.Item, w.User, false), false, ItemIn(6, w.Queue1), Emails: [6]),
                new("PickFromQueue removing the item", r => Pick(r.Item, w.User, true), false, ItemIn(7, w.Queue1), Emails: [7]),
                new("ReleaseToQueue", r => Release(r.Item), false, Picked(8), Emails: [8]),
                new("RetrieveUserQueues", _ => UserQueues(w.User, false), false, UserInQueue1),
                new("SendEmail, IssueSend false", r => SendEmail(r.Email(9), false), false, Emails(9), Emails: [9]),
                new("SendEmail, IssueSend true", r => SendEmail(r.Email(10), true), false, Emails(10), Emails: [10]),
                new("SendEmail with a TrackingToken", r => SendEmail(r.Email(11), false, "f6c1:0001"), false, Emails(11), Emails: [11]),
                new("ExecuteWorkflow of a background workflow", _ => ExecuteWorkflow(w.Background, w.Account), false),
                new("ExecuteWorkflow of a real-time workflow", _ => ExecuteWorkflow(w.Realtime, w.Account), false),
            ], differences, receiver);

            // ---- faults (the steps of contexts stay registered) ------------------------------------------------------------------
            var faults = new List<ActionCase>();
            foreach (var who in new[] { Who.Member, Who.Other, Who.NonMember })
            {
                var prefix = who switch
                {
                    Who.Member => "a member with the privileges: ",
                    Who.Other => "a member without the privileges: ",
                    _ => "the non-member: ",
                };
                var refused = who != Who.Member;
                ActionCase Case(string name, Func<Run, OrganizationRequest> sdk, bool fails, Func<Run, Task>? arrange = null, int[]? emails = null) =>
                    new(prefix + name, sdk, fails || refused, All(Callers, arrange), who, emails);
                faults.AddRange([
                    Case("AddUserToRecordTeam", _ => AddTeam(w.User, w.Template, account), false),
                    Case("AddUserToRecordTeam, a user that does not exist", _ => AddTeam(w.Missing(0), w.Template, account), true),
                    Case("AddUserToRecordTeam, a team template that does not exist", _ => AddTeam(w.User, w.Missing(1), account), true),
                    Case("AddUserToRecordTeam, a record that does not exist", _ => AddTeam(w.User, w.Template, new EntityReference("account", w.Missing(2))), true),
                    Case("AddUserToRecordTeam without Record", _ => new AddUserToRecordTeamRequest { SystemUserId = w.User, TeamTemplateId = w.Template }, true),
                    Case("RemoveUserFromRecordTeam", _ => RemoveTeam(w.User, w.Template, account), false, TeamAdded),
                    Case("RemoveUserFromRecordTeam, a record with no team", _ => RemoveTeam(w.User, w.Template, new EntityReference("account", w.Account2)), false),
                    Case("AddPrivilegesRole", _ => AddPrivileges(w.Role, readAccount, PrivilegeDepth.Local, Guid.Empty), false),
                    Case("AddPrivilegesRole, a role that does not exist", _ => AddPrivileges(w.Missing(3), readAccount, PrivilegeDepth.Local, Guid.Empty), true),
                    Case("AddPrivilegesRole, a privilege that does not exist", _ => AddPrivileges(w.Role, w.Missing(4), PrivilegeDepth.Local, Guid.Empty), true),
                    Case("AddPrivilegesRole without Privileges", _ => new AddPrivilegesRoleRequest { RoleId = w.Role }, true),
                    Case("RemovePrivilegeRole", _ => RemovePrivilege(w.Role, readAccount), false, Granted),
                    Case("RemovePrivilegeRole, a privilege the role does not hold", _ => RemovePrivilege(w.Role, readAccount), false),
                    Case("RemovePrivilegeRole, a privilege that does not exist", _ => RemovePrivilege(w.Role, w.Missing(4)), true, Granted),
                    Case("RemovePrivilegeRole, a role that does not exist", _ => RemovePrivilege(w.Missing(3), readAccount), true),
                    Case("AddToQueue", r => AddToQueue(w.Queue1, EmailRef(r, 0)), false, Emails(0), [0]),
                    Case("AddToQueue, a queue that does not exist", r => AddToQueue(w.Missing(5), EmailRef(r, 0)), true, Emails(0), [0]),
                    Case("AddToQueue, a target that does not exist", _ => AddToQueue(w.Queue1, new EntityReference("email", w.Missing(6))), true),
                    Case("AddToQueue without Target", _ => new AddToQueueRequest { DestinationQueueId = w.Queue1 }, true),
                    Case("AddToQueue, a Target of another type", r => new AddToQueueRequest { DestinationQueueId = w.Queue1, ["Target"] = new Entity("email", r.Email(0)) },
                        true, Emails(0), [0]),
                    Case("RemoveFromQueue", r => RemoveFromQueue(r.Item), false, ItemIn(1, w.Queue1), [1]),
                    Case("RemoveFromQueue, an item that does not exist", _ => RemoveFromQueue(w.Missing(7)), true),
                    Case("RouteTo a queue", r => RouteTo(QueueRef(w.Queue2), r.Item), false, ItemIn(2, w.Queue1), [2]),
                    Case("RouteTo, an item that does not exist", _ => RouteTo(QueueRef(w.Queue2), w.Missing(7)), true),
                    Case("RouteTo, a Target of a third type", r => RouteTo(account, r.Item), true, ItemIn(2, w.Queue1), [2]),
                    Case("RouteTo, a user without a default queue", r => RouteTo(UserRef(w.User), r.Item), true, ItemIn(2, w.Queue1), [2]),
                    Case("AddPrincipalToQueue", _ => AddPrincipal(w.Queue2, new Entity("systemuser", w.User)), false),
                    Case("AddPrincipalToQueue, a queue that does not exist", _ => AddPrincipal(w.Missing(5), new Entity("systemuser", w.User)), true),
                    Case("AddPrincipalToQueue, a Principal of another type", _ => AddPrincipal(w.Queue2, new Entity("account", w.Account)), true),
                    Case("PickFromQueue", r => Pick(r.Item, w.User, false), false, ItemIn(3, w.Queue1), [3]),
                    Case("PickFromQueue, an item that does not exist", _ => Pick(w.Missing(7), w.User, false), true),
                    Case("PickFromQueue, a worker that does not exist", r => Pick(r.Item, w.Missing(0), false), true, ItemIn(3, w.Queue1), [3]),
                    Case("ReleaseToQueue", r => Release(r.Item), false, Picked(4), [4]),
                    Case("ReleaseToQueue, an item that does not exist", _ => Release(w.Missing(7)), true),
                    Case("RetrieveUserQueues", _ => UserQueues(w.User, false), false, UserInQueue1),
                    Case("RetrieveUserQueues, a user that does not exist", _ => UserQueues(w.Missing(0), false), true),
                    Case("SendEmail", r => SendEmail(r.Email(5), false), false, Emails(5), [5]),
                    Case("SendEmail, an email that does not exist", _ => SendEmail(w.Missing(8), false), true),
                    Case("ExecuteWorkflow", _ => ExecuteWorkflow(w.Realtime, w.Account), false),
                    Case("ExecuteWorkflow, a workflow that does not exist", _ => ExecuteWorkflow(w.Missing(9), w.Account), true),
                    Case("ExecuteWorkflow, a workflow not on demand", _ => ExecuteWorkflow(w.NotOnDemand, w.Account), true),
                    Case("ExecuteWorkflow, a workflow not activated", _ => ExecuteWorkflow(w.Draft, w.Account), true),
                    Case("ExecuteWorkflow, a record that does not exist", _ => ExecuteWorkflow(w.Realtime, w.Missing(2)), true),
                ]);
            }
            // The thirteen in an open change set (rolled back), then while the organization is locked for a migration, as the administrator.
            foreach (var who in new[] { Who.ChangeSet, Who.Locked })
            {
                var prefix = who == Who.ChangeSet ? "a change set: " : "locked: ";
                var locked = who == Who.Locked;
                faults.AddRange([
                    new(prefix + "AddUserToRecordTeam", _ => AddTeam(w.User, w.Template, account), locked, null, who),
                    new(prefix + "RemoveUserFromRecordTeam", _ => RemoveTeam(w.User, w.Template, account), locked, TeamAdded, who),
                    new(prefix + "AddPrivilegesRole", _ => AddPrivileges(w.Role, readAccount, PrivilegeDepth.Local, Guid.Empty), locked, null, who),
                    new(prefix + "RemovePrivilegeRole", _ => RemovePrivilege(w.Role, readAccount), locked, Granted, who),
                    new(prefix + "AddToQueue", r => AddToQueue(w.Queue1, EmailRef(r, 0)), locked, Emails(0), who, [0]),
                    new(prefix + "RemoveFromQueue", r => RemoveFromQueue(r.Item), locked, ItemIn(1, w.Queue1), who, [1]),
                    new(prefix + "RouteTo", r => RouteTo(QueueRef(w.Queue2), r.Item), locked, ItemIn(2, w.Queue1), who, [2]),
                    new(prefix + "AddPrincipalToQueue", _ => AddPrincipal(w.Queue2, new Entity("systemuser", w.User)), locked, null, who),
                    new(prefix + "PickFromQueue", r => Pick(r.Item, w.User, false), locked, ItemIn(3, w.Queue1), who, [3]),
                    new(prefix + "ReleaseToQueue", r => Release(r.Item), locked, Picked(4), who, [4]),
                    new(prefix + "RetrieveUserQueues", _ => UserQueues(w.User, false), false, UserInQueue1, who),
                    new(prefix + "SendEmail", r => SendEmail(r.Email(5), false), locked, Emails(5), who, [5]),
                    new(prefix + "ExecuteWorkflow", _ => ExecuteWorkflow(w.Realtime, w.Account), locked, null, who),
                ]);
            }
            faults.Add(new("a change set: AddToQueue of a row of an elastic table",
                _ => AddToQueue(w.Queue2, new EntityReference(Sensor, w.ElasticRow)), true, null, Who.ChangeSet));
            await CompareAsync(kit, w, "faults", faults, differences, receiver);
            await ForgetRegistrationsAsync(kit, contextSteps, []);

            // ---- steps -----------------------------------------------------------------------------------------------------------
            var bridgeType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, BridgeType);
            types.Add(bridgeType);
            Func<Run, Task> WithStep(Func<Run, Task>? arrange, string message, int stage, string config) => async r =>
            {
                if (arrange is not null) await arrange(r);
                r.Steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, bridgeType, message, null, stage, rank: 1, config: config));
                r.Steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, 40, rank: 2, config: TestEntities.PipeLog2));
            };
            await CompareAsync(kit, w, "steps", [
                new("input|IssueSend=bool:true at 20: SendEmail, IssueSend false", r => SendEmail(r.Email(0), false), false,
                    WithStep(Emails(0), "SendEmail", 20, "input|IssueSend=bool:true"), Emails: [0]),
                new("input|TrackingToken at 20: SendEmail without TrackingToken", r => SendEmail(r.Email(1), false), false,
                    WithStep(Emails(1), "SendEmail", 20, "input|TrackingToken=string:f6c1:0002"), Emails: [1]),
                new("input|RemoveQueueItem=bool:true at 20: PickFromQueue, RemoveQueueItem false", r => Pick(r.Item, w.User, false), false,
                    WithStep(ItemIn(2, w.Queue1), QueueSchema.PickFromQueue, 20, "input|RemoveQueueItem=bool:true"), Emails: [2]),
                new("input|Target=null at 20: AddToQueue", r => AddToQueue(w.Queue1, EmailRef(r, 3)), true,
                    WithStep(Emails(3), QueueSchema.AddToQueue, 20, "input|Target=null:"), Emails: [3]),
                new("input|DestinationQueueId at 20: AddToQueue to private queue 1", r => AddToQueue(w.Queue1, EmailRef(r, 4)), false,
                    WithStep(Emails(4), QueueSchema.AddToQueue, 20, $"input|DestinationQueueId=guid:{w.Queue2:D}"), Emails: [4]),
                new("output|AccessTeamId at 40: AddUserToRecordTeam", _ => AddTeam(w.User, w.Template, account), false,
                    WithStep(null, "AddUserToRecordTeam", 40, $"output|AccessTeamId=guid:{w.Missing(0):D}")),
                new("output|AccessTeamId=null at 40: AddUserToRecordTeam", _ => AddTeam(w.User, w.Template, account), false,
                    WithStep(null, "AddUserToRecordTeam", 40, "output|AccessTeamId=null:")),
                new("output|QueueItemId at 40: AddToQueue", r => AddToQueue(w.Queue1, EmailRef(r, 5)), false,
                    WithStep(Emails(5), QueueSchema.AddToQueue, 40, $"output|QueueItemId=guid:{w.Missing(1):D}"), Emails: [5]),
                new("output|QueueItemId=null at 40: AddToQueue", r => AddToQueue(w.Queue1, EmailRef(r, 6)), false,
                    WithStep(Emails(6), QueueSchema.AddToQueue, 40, "output|QueueItemId=null:"), Emails: [6]),
                new("output|Subject at 40: SendEmail", r => SendEmail(r.Email(7), false), false,
                    WithStep(Emails(7), "SendEmail", 40, "output|Subject=string:f6c1 replaced subject"), Emails: [7]),
                new("output|Subject=null at 40: SendEmail", r => SendEmail(r.Email(8), false), false,
                    WithStep(Emails(8), "SendEmail", 40, "output|Subject=null:"), Emails: [8]),
                new("rows|description at 40: RetrieveUserQueues", _ => UserQueues(w.User, false), false,
                    WithStep(UserInQueue1, QueueSchema.RetrieveUserQueues, 40, "rows|description=f6c1 replaced description")),
            ], differences);
        }
        finally
        {
            options.WebhookAllowAnyPort = allowAnyPort;
            await CleanAsync();
        }
        differences.ToString().Should().BeEmpty("the model door answers as the SDK edge for the record team, role privilege, queue, email and workflow messages");
    }

    // ==== Action_names_pass_the_door_filter =========================================================================================

    /// <summary>
    /// Each of the thirteen names, as a request with no parameter, answers through the door what <c>ExecuteAsync(OrganizationRequest)</c>
    /// answers (the same fault type, code, status and text), never the door's <see cref="NotSupportedException"/>; each name with its
    /// first letter lowercased is refused by the door with that exception, its text unchanged (names compared ordinal).
    /// </summary>
    [Fact]
    public async Task Action_names_pass_the_door_filter()
    {
        await using var kit = await StartAsync(fx);
        var service = TestServices.NewOrganizationService(kit.Services, fx.AdminObjectId);
        foreach (var name in WebApiActionProbeTests.Messages)
        {
            var sdk = await OutcomeAsync(async () => (await service.ExecuteAsync(new OrganizationRequest(name))).ToModel());
            var door = await OutcomeAsync(() => service.ExecuteAsync(new ModelRequest { Name = name }));
            door.Should().NotStartWith(nameof(NotSupportedException), name);
            door.Should().Be(sdk, name);
        }
        foreach (var name in WebApiActionProbeTests.Messages.Select(n => char.ToLowerInvariant(n[0]) + n[1..]))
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
