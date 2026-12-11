using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Admin.Migration;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Records;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using Xrmd.TestSupport;
using Xrmd.Workflows;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using S = Xrmd.Metadata.WorkflowSchema;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c1, Task 1: the probes of the Web API's record team, role privilege, queue, email and workflow operations
/// (<see cref="Xrmd.WebApi.RecordTeamActions"/>, <see cref="Xrmd.WebApi.RolePrivilegeActions"/>, <see cref="Xrmd.WebApi.QueueActions"/>,
/// <see cref="Xrmd.WebApi.EmailActions"/>, <see cref="Xrmd.WebApi.ExecuteWorkflowAction"/>), written on the code before those
/// operations move onto the organization service's model door; the later tasks keep them green with the goldens unchanged. Each probe
/// writes, per case, the request and the answer as received (status, <c>OData-Version</c>, the content type, the body), then what the
/// case reads behind it (the context dumps of a step, the webhook bodies, the queued contexts, the rows read back in SQL), to its own
/// file under <c>tests/fixtures/webapi-action-golden/</c> (<see cref="CoreDump.AssertGolden"/>: written once, never rewritten). Every
/// test runs on the shared organization; every row a probe makes has a fixed id, or an id the server made that is read back and
/// named by role, and is removed by its id, as is every step, plug-in type, service endpoint, workflow, user and role.
/// </summary>
[Collection("xrmd")]
public sealed class WebApiActionProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "webapi-action-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Ns = "Microsoft.Dynamics.CRM";
    private const string DumpType = "Xrmd.TestPlugins.ContextDumpPlugin", BridgeType = "Xrmd.TestPlugins.BridgeProbePlugin";
    private const string Sensor = "new_ed1sensor", SensorId = "new_ed1sensorid";

    /// <summary>The thirteen messages, in the order of the plan (record team, role privilege, queue, email, workflow).</summary>
    internal static readonly string[] Messages =
    [
        "AddUserToRecordTeam", "RemoveUserFromRecordTeam", "AddPrivilegesRole", "RemovePrivilegeRole", QueueSchema.AddToQueue,
        QueueSchema.RemoveFromQueue, QueueSchema.RouteTo, QueueSchema.AddPrincipalToQueue, QueueSchema.PickFromQueue,
        QueueSchema.ReleaseToQueue, QueueSchema.RetrieveUserQueues, "SendEmail", "ExecuteWorkflow",
    ];

    /// <summary>
    /// A fixed id: <c>d0d0d0d0-0000-4000-8000-0000f6c1{n:D4}</c> (contexts 01xx, steps 02xx, faults 03xx, answers 04xx, Task 2 05xx,
    /// Tasks 3 and 4 06xx).
    /// </summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-0000f6c1{n:D4}"));

    private static string InList(IEnumerable<Guid> ids) => string.Join(", ", ids.Select(i => "'" + i.ToString("D") + "'"));

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    private static string Value(object? value) => value switch
    {
        null or DBNull => "null",
        string s => CoreDump.Quote(s),
        Guid g => g.ToString("D"),
        bool b => b ? "true" : "false",
        DateTime d => d.Year < CoreDump.FixedDateYear ? d.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) : "{date}",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    // ==== the arrangement ==========================================================================================================

    /// <summary>
    /// What one test arranges, every id fixed from <c>b</c> on: an <c>account</c> (+0, and +14) with a team template (+1) for it, the
    /// target user (+2, object id +3, a role +4 with Basic read on <c>account</c>), the target role (+5), two private queues (+6, +7) and
    /// a public one (+8) of the administrator, a <c>contact</c> recipient (+9), on-demand workflows on <c>account</c> (+10 background,
    /// +11 real-time, +12 not on demand, +13 a draft), the members (+15 with the privileges, object id +16, role +17; +18 without them,
    /// object id +19, role +20), the member's own public (+21) and private (+22) queues, the webhook endpoint (+23), an elastic row
    /// (+24), the drafts of emails (+30 to +69), and ids no row holds (+90 to +99).
    /// </summary>
    internal sealed class World(CoreScenarioKit kit, int b)
    {
        public Guid Id(int offset) => Fixed(b + offset);
        public Guid Account => Id(0);
        public Guid Template => Id(1);
        public Guid User => Id(2);
        public Guid UserOid => Id(3);
        public Guid UserRole => Id(4);
        public Guid Role => Id(5);
        public Guid Queue1 => Id(6);
        public Guid Queue2 => Id(7);
        public Guid PublicQueue => Id(8);
        public Guid Contact => Id(9);
        public Guid Background => Id(10);
        public Guid Realtime => Id(11);
        public Guid NotOnDemand => Id(12);
        public Guid Draft => Id(13);
        public Guid Account2 => Id(14);
        public Guid Member => Id(15);
        public Guid MemberOid => Id(16);
        public Guid MemberRole => Id(17);
        public Guid Other => Id(18);
        public Guid OtherOid => Id(19);
        public Guid OtherRole => Id(20);
        public Guid MemberPublicQueue => Id(21);
        public Guid MemberPrivateQueue => Id(22);
        public Guid Endpoint => Id(23);
        public Guid ElasticRow => Id(24);
        public Guid Email(int n) => Id(30 + n);
        public Guid Missing(int n) => Id(90 + n);
        public string TaskSubject => "f6c1 workflow task " + I(b);

        public Guid[] Queues => [Queue1, Queue2, PublicQueue, MemberPublicQueue, MemberPrivateQueue];
        public Guid[] Emails => [.. Enumerable.Range(0, 40).Select(Email)];
        public Guid[] Workflows => [Background, Realtime, NotOnDemand, Draft];
        public Guid[] Accounts => [Account, Account2];
        public Guid[] Users => [User, Member, Other];
        public Guid[] Roles => [UserRole, Role, MemberRole, OtherRole];

        /// <summary>The privileges of the member with the privileges (Global).</summary>
        internal static readonly string[] MemberPrivileges =
        [
            "prvReadAccount", "prvWriteAccount", "prvShareAccount", "prvAppendAccount", "prvAppendToAccount",
            "prvCreateActivity", "prvReadActivity", "prvWriteActivity", "prvAppendActivity", "prvAppendToActivity",
            "prvReadQueue", "prvAppendQueue", "prvAppendToQueue",
            "prvCreateQueueItem", "prvReadQueueItem", "prvWriteQueueItem", "prvDeleteQueueItem", "prvAppendQueueItem", "prvAppendToQueueItem",
            "prvReadRole", "prvWriteRole", "prvReadSystemUser", "prvAppendToSystemUser", "prvReadTeam", "prvReadTeamTemplate",
            "prvReadWorkflow", "prvWorkflowExecution", "prvReadContact",
        ];

        /// <summary>Names every fixed id of the world by role.</summary>
        public void Name()
        {
            (Guid, string)[] names =
            [
                (Account, "account"), (Template, "team template"), (User, "user"), (UserOid, "user object id"), (UserRole, "user role"),
                (Role, "role"), (Queue1, "private queue 1"), (Queue2, "private queue 2"), (PublicQueue, "public queue"),
                (Contact, "contact"), (Background, "background workflow"), (Realtime, "real-time workflow"),
                (NotOnDemand, "workflow not on demand"), (Draft, "draft workflow"), (Account2, "account 2"), (Member, "member"),
                (MemberOid, "member object id"), (MemberRole, "member role"), (Other, "member without the privileges"),
                (OtherOid, "member without the privileges object id"), (OtherRole, "member without the privileges role"),
                (MemberPublicQueue, "member's public queue"), (MemberPrivateQueue, "member's private queue"), (Endpoint, "endpoint"),
                (ElasticRow, "elastic row"), (NonMember, "non-member object id"),
            ];
            foreach (var (id, name) in names) kit.Name(id, name);
            for (var n = 0; n < 40; n++) kit.Name(Email(n), "email " + I(n));
            for (var n = 0; n < 10; n++) kit.Name(Missing(n), "missing " + I(n));
            kit.Name(PrivilegeNames.IdOf("prvReadAccount"), "prvReadAccount");
            kit.Name(PrivilegeNames.IdOf("prvWriteAccount"), "prvWriteAccount");
        }

        /// <summary>The XAML of a workflow that creates a task with <see cref="TaskSubject"/> (as <c>ExecuteWorkflowTests</c> makes it).</summary>
        private string TaskXaml() =>
            WorkflowTestHelper.Remove(WorkflowTestHelper.Replace(WorkflowTestHelper.Without(WorkflowFixtures.Xaml("realtime-create-update"), "UpdateStep2"),
                "\"Call the new customer\"", $"\"{TaskSubject}\""), "<mxswa:SetEntityProperty Attribute=\"regardingobjectid\"[^>]*/>");

        private WorkflowRow Workflow(Guid id, string name, bool background, bool onDemand) =>
            WorkflowTestHelper.Realtime(name, TaskXaml(), "account") with
            {
                Id = id, Mode = background ? 0 : 1, OnDemand = onDemand, TriggerOnCreate = false,
                OwnerId = new RecordReference { LogicalName = "systemuser", Id = kit.Caller.UserId },
            };

        /// <summary>Makes the whole world (after <see cref="ForgetAsync"/>).</summary>
        public async Task ArrangeAsync()
        {
            var admin = kit.Admin;
            var root = await SecurityTestHelper.RootBusinessUnitAsync(kit.ConnectionString);
            if (kit.Store.GetEntity("account")!.AutoCreateAccessTeams != true)
                await admin.ExecuteAsync(new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = "account", AutoCreateAccessTeams = true } });
            await admin.CreateAsync(new Entity("account", Account) { ["name"] = "f6c1 account " + I(b) });
            await admin.CreateAsync(new Entity("account", Account2) { ["name"] = "f6c1 account 2 " + I(b) });
            await admin.CreateAsync(new Entity("teamtemplate", Template)
            {
                ["teamtemplatename"] = "f6c1 template " + I(b), ["objecttypecode"] = kit.Store.GetEntity("account")!.ObjectTypeCode!.Value,
                ["defaultaccessrightsmask"] = (int)AccessRights.ReadAccess,
            });
            async Task UserWithRoleAsync(Guid user, Guid oid, Guid role, string name, params (string, DepthMask)[] privileges)
            {
                await WebApiRelationProbeTests.UserAsync(kit, user, oid, name);
                await WebApiRelationProbeTests.RoleAsync(kit, role, name + " role", privileges);
                await TestSql.ExecAsync(kit.ConnectionString,
                    "INSERT INTO data.systemuserroles (systemuserrolesid, systemuserid, roleid, createdon, modifiedon, statecode, statuscode) VALUES (NEWID(), @u, @r, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)",
                    ("@u", user), ("@r", role));
            }
            await UserWithRoleAsync(User, UserOid, UserRole, "f6c1 user " + I(b), ("prvReadAccount", DepthMask.Basic));
            await UserWithRoleAsync(Member, MemberOid, MemberRole, "f6c1 member " + I(b),
                [.. MemberPrivileges.Select(p => (p, DepthMask.Global)).Append(("prvCreateQueue", DepthMask.Basic))]);
            await UserWithRoleAsync(Other, OtherOid, OtherRole, "f6c1 other " + I(b), ("prvReadAccount", DepthMask.Basic));
            await WebApiRelationProbeTests.RoleAsync(kit, Role, "f6c1 target role " + I(b));
            kit.Cache.Invalidate();
            Task Queue(Guid id, string name, int viewType, Guid? owner = null)
            {
                var queue = new Entity("queue", id)
                {
                    ["name"] = name, ["queueviewtype"] = new OptionSetValue(viewType), ["queuetypecode"] = new OptionSetValue(1),
                };
                if (owner is { } o) queue["ownerid"] = new EntityReference("systemuser", o);
                return admin.CreateAsync(queue);
            }
            await Queue(Queue1, "f6c1 private queue 1 " + I(b), QueueSchema.PrivateViewType);
            await Queue(Queue2, "f6c1 private queue 2 " + I(b), QueueSchema.PrivateViewType);
            await Queue(PublicQueue, "f6c1 public queue " + I(b), QueueSchema.PublicViewType);
            await Queue(MemberPublicQueue, "f6c1 member public queue " + I(b), QueueSchema.PublicViewType, Member);
            await Queue(MemberPrivateQueue, "f6c1 member private queue " + I(b), QueueSchema.PrivateViewType, Member);
            // The member's default queue, so a RouteTo the member has a queue to route to.
            await kit.ExecAsync($"UPDATE data.systemuser SET queueid = '{MemberPrivateQueue:D}' WHERE systemuserid = '{Member:D}'");
            await admin.CreateAsync(new Entity("contact", Contact)
            {
                ["firstname"] = "f6c1", ["lastname"] = "recipient " + I(b), ["emailaddress1"] = $"f6c1.recipient{I(b)}@example.com",
            });
            await WorkflowTestHelper.ActivateAsync(kit.Fx, admin, Workflow(Background, "f6c1 background " + I(b), background: true, onDemand: true));
            await WorkflowTestHelper.ActivateAsync(kit.Fx, admin, Workflow(Realtime, "f6c1 real-time " + I(b), background: false, onDemand: true));
            await WorkflowTestHelper.ActivateAsync(kit.Fx, admin, Workflow(NotOnDemand, "f6c1 not on demand " + I(b), background: true, onDemand: false));
            await WorkflowTestHelper.SaveAsync(kit.Fx, Workflow(Draft, "f6c1 draft " + I(b), background: true, onDemand: true));
            foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT queueid, defaultmailbox FROM data.queue WHERE queueid IN ({InList(Queues)})"))
                if (row[1] is Guid mailbox) kit.Name(mailbox, "mailbox of " + QueueName((Guid)row[0]!));
            foreach (var message in Messages) kit.Name(SdkMessageCatalog.MessageId(message), "sdkmessage " + message);
            foreach (var workflow in Workflows)
                if (await kit.ScalarAsync($"SELECT {S.ActiveWorkflowId} FROM data.{S.Table} WHERE {S.WorkflowId} = '{workflow:D}'") is Guid activation)
                    kit.Name(activation, "activation of " + (workflow == Background ? "background workflow" : workflow == Realtime ? "real-time workflow" : "workflow not on demand"));
            kit.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
        }

        private string QueueName(Guid queue) =>
            queue == Queue1 ? "private queue 1" : queue == Queue2 ? "private queue 2" : queue == PublicQueue ? "public queue"
            : queue == MemberPublicQueue ? "member's public queue" : "member's private queue";

        /// <summary>Removes the world's emails and their queue items by id, then drafts emails 0 to <paramref name="count"/> - 1 again.</summary>
        public async Task RedraftAsync(int count, string label)
        {
            await StepsAsync(
                () => kit.ExecAsync($"DELETE FROM data.queueitem WHERE objectid IN ({InList(Emails)})"),
                () => kit.ExecAsync($"DELETE FROM data.activityparty WHERE activityid IN ({InList(Emails)})"),
                () => kit.ExecAsync($"DELETE FROM data.email WHERE activityid IN ({InList(Emails)})"),
                () => kit.ExecAsync($"DELETE FROM data.activitypointer WHERE activityid IN ({InList(Emails)})"));
            for (var n = 0; n < count; n++) await EmailAsync(n, $"f6c1 {label} email {I(n)}");
        }

        /// <summary>A draft email <see cref="Email"/>(<paramref name="n"/>) to the contact, with <paramref name="subject"/> (none when null).</summary>
        public Task<Guid> EmailAsync(int n, string? subject)
        {
            var email = new Entity("email", Email(n))
            {
                ["to"] = new EntityCollection([new Entity("activityparty") { ["partyid"] = new EntityReference("contact", Contact) }]),
            };
            if (subject is not null) email["subject"] = subject;
            return kit.Admin.CreateAsync(email);
        }

        /// <summary>
        /// Places the email <paramref name="email"/> in <paramref name="queue"/> through the SDK member as the administrator; the item the
        /// server makes is named <paramref name="name"/>.
        /// </summary>
        public async Task<Guid> ItemAsync(Guid email, Guid queue, string name)
        {
            var item = (Guid)(await kit.Admin.ExecuteAsync(new AddToQueueRequest
            {
                Target = new EntityReference("email", email), DestinationQueueId = queue,
            })).Results["QueueItemId"];
            kit.Name(item, name);
            return item;
        }

        /// <summary>The queue item of <paramref name="email"/> (the server's id), named <paramref name="name"/>; or null.</summary>
        public async Task<Guid?> ItemOfAsync(Guid email, string name)
        {
            var rows = await TestSql.RowsAsync(kit.ConnectionString, $"SELECT queueitemid FROM data.queueitem WHERE objectid = '{email:D}'");
            if (rows.Count == 0) return null;
            var id = (Guid)rows[0][0]!;
            kit.Name(id, name);
            return id;
        }

        /// <summary>The access teams of <see cref="Account"/> named by role (the server makes them).</summary>
        public async Task NameTeamsAsync()
        {
            foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT teamid FROM data.team WHERE regardingobjectid IN ({InList(Accounts)})"))
                kit.Name((Guid)row[0]!, "access team");
        }

        /// <summary>Removes, by id, what the world made and what the server made for it, each step in a <c>try</c>/<c>finally</c> of its own.</summary>
        public async Task ForgetAsync()
        {
            var queues = InList(Queues);
            var emails = InList(Emails);
            var accounts = InList(Accounts);
            var tasks = new List<Guid>();
            var mailboxes = new List<Guid>();
            await StepsAsync(
                async () => mailboxes.AddRange((await TestSql.RowsAsync(kit.ConnectionString, $"SELECT defaultmailbox FROM data.queue WHERE queueid IN ({queues})"))
                    .Where(r => r[0] is Guid).Select(r => (Guid)r[0]!)),
                async () => tasks.AddRange((await TestSql.RowsAsync(kit.ConnectionString, "SELECT activityid FROM data.task WHERE subject = @s", ("@s", TaskSubject)))
                    .Select(r => (Guid)r[0]!)),
                () => kit.ExecAsync($"DELETE FROM data.queueitem WHERE queueid IN ({queues}) OR objectid IN ({emails})"),
                () => kit.ExecAsync($"DELETE FROM data.queuemembership WHERE queueid IN ({queues}) OR systemuserid IN ({InList(Users)})"));
            var activities = InList([.. Emails, .. tasks]);
            await StepsAsync(
                () => kit.ExecAsync($"DELETE FROM data.activityparty WHERE activityid IN ({activities})"),
                () => kit.ExecAsync($"DELETE FROM data.email WHERE activityid IN ({emails})"),
                () => tasks.Count == 0 ? Task.CompletedTask : kit.ExecAsync($"DELETE FROM data.task WHERE activityid IN ({InList(tasks)})"),
                () => kit.ExecAsync($"DELETE FROM data.activitypointer WHERE activityid IN ({activities})"),
                () => kit.ExecAsync($"DELETE FROM data.teammembership WHERE teamid IN (SELECT teamid FROM data.team WHERE regardingobjectid IN ({accounts}))"),
                () => kit.ExecAsync($"DELETE FROM data.principalobjectaccess WHERE objectid IN ({accounts})"),
                () => kit.ExecAsync($"DELETE FROM data.team WHERE regardingobjectid IN ({accounts})"),
                () => kit.ExecAsync($"DELETE FROM data.teamtemplate WHERE teamtemplateid = '{Template:D}'"),
                async () =>
                {
                    foreach (var workflow in Workflows)
                        if (Convert.ToInt32(await kit.ScalarAsync($"SELECT COUNT(*) FROM data.{S.Table} WHERE {S.WorkflowId} = '{workflow:D}' AND statecode = {S.ActivatedState}"),
                                CultureInfo.InvariantCulture) > 0)
                            await WorkflowTestHelper.DeactivateAsync(kit.Admin, workflow);
                },
                () => kit.ExecAsync($"DELETE FROM data.{S.Table} WHERE {S.ParentWorkflowId} IN ({InList(Workflows)})"),
                () => kit.ExecAsync($"DELETE FROM data.{S.Table} WHERE {S.WorkflowId} IN ({InList(Workflows)})"),
                () =>
                {
                    kit.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
                    return Task.CompletedTask;
                },
                () => kit.ExecAsync($"UPDATE data.systemuser SET queueid = NULL WHERE systemuserid IN ({InList(Users)})"),
                () => kit.ExecAsync($"DELETE FROM data.queue WHERE queueid IN ({queues})"),
                () => mailboxes.Count == 0 ? Task.CompletedTask : kit.ExecAsync($"DELETE FROM data.mailbox WHERE mailboxid IN ({InList(mailboxes)})"),
                () => kit.ExecAsync($"DELETE FROM data.account WHERE accountid IN ({accounts})"),
                () => kit.ExecAsync($"DELETE FROM data.contact WHERE contactid = '{Contact:D}'"),
                () => kit.ExecAsync($"DELETE FROM data.{Sensor} WHERE {SensorId} = '{ElasticRow:D}'"),
                () => WebApiRelationProbeTests.ForgetPrincipalsAsync(kit, Users, Roles, []),
                async () =>
                {
                    if (Convert.ToInt32(await kit.ScalarAsync($"SELECT COUNT(*) FROM data.teamtemplate WHERE objecttypecode = {I(kit.Store.GetEntity("account")!.ObjectTypeCode!.Value)}"),
                            CultureInfo.InvariantCulture) == 0
                        && kit.Store.GetEntity("account")!.AutoCreateAccessTeams == true)
                        await kit.Admin.ExecuteAsync(new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = "account", AutoCreateAccessTeams = false } });
                });
        }

        /// <summary>
        /// Puts the world's rows back as arranged: no queue item in its queues or of its emails, no membership of its queues, no privilege
        /// of the target role, no access team of its accounts.
        /// </summary>
        public async Task ResetAsync()
        {
            await StepsAsync(
                () => kit.ExecAsync($"DELETE FROM data.queueitem WHERE queueid IN ({InList(Queues)}) OR objectid IN ({InList(Emails)})"),
                () => kit.ExecAsync($"DELETE FROM data.queuemembership WHERE queueid IN ({InList(Queues)})"),
                () => kit.ExecAsync($"DELETE FROM data.roleprivileges WHERE roleid = '{Role:D}'"),
                () => kit.ExecAsync($"DELETE FROM data.teammembership WHERE teamid IN (SELECT teamid FROM data.team WHERE regardingobjectid IN ({InList(Accounts)}))"),
                () => kit.ExecAsync($"DELETE FROM data.principalobjectaccess WHERE objectid IN ({InList(Accounts)})"),
                () => kit.ExecAsync($"DELETE FROM data.team WHERE regardingobjectid IN ({InList(Accounts)})"));
            kit.Cache.Invalidate();
        }

        /// <summary>
        /// What the case changed, read back in SQL: the queue items of the world's queues and emails, the memberships of its queues,
        /// the privileges of the target role, the emails <paramref name="emails"/>, the access teams of the account and their members,
        /// and the tasks the workflows made. Rows are ordered by the names of their ids.
        /// </summary>
        public async Task<string> StoredAsync(params int[] emails)
        {
            var text = new StringBuilder();
            async Task Rows(string label, string sql, params string[] columns)
            {
                var rows = (await TestSql.RowsAsync(kit.ConnectionString, sql))
                    .Select(r => string.Join(" ", columns.Select((c, i) => c + "=" + Value(r[i]))))
                    .OrderBy(kit.Mask, StringComparer.Ordinal).ToList();
                text.Append("  stored ").Append(label).Append(": ").Append(I(rows.Count)).Append('\n');
                foreach (var row in rows) text.Append("    ").Append(row).Append('\n');
            }
            await Rows("queue items", $"SELECT queueitemid, queueid, objectid, workerid, statecode, statuscode, priority, title, enteredon FROM data.queueitem WHERE queueid IN ({InList(Queues)}) OR objectid IN ({InList(Emails)})",
                "queueitemid", "queueid", "objectid", "workerid", "statecode", "statuscode", "priority", "title", "enteredon");
            await Rows("queue memberships", $"SELECT queueid, systemuserid FROM data.queuemembership WHERE queueid IN ({InList(Queues)})", "queueid", "systemuserid");
            await Rows("role privileges", $"SELECT privilegeid, privilegedepthmask FROM data.roleprivileges WHERE roleid = '{Role:D}'", "privilegeid", "privilegedepthmask");
            if (emails.Length > 0)
                await Rows("emails", $"SELECT activityid, statecode, statuscode, subject, trackingtoken, directioncode, senton FROM data.email WHERE activityid IN ({InList(emails.Select(Email))})",
                    "activityid", "statecode", "statuscode", "subject", "trackingtoken", "directioncode", "senton");
            await Rows("access teams", $"SELECT teamid, teamtype, name, regardingobjectid, teamtemplateid FROM data.team WHERE regardingobjectid IN ({InList(Accounts)})",
                "teamid", "teamtype", "name", "regardingobjectid", "teamtemplateid");
            await Rows("access team members", $"SELECT teamid, systemuserid FROM data.teammembership WHERE teamid IN (SELECT teamid FROM data.team WHERE regardingobjectid IN ({InList(Accounts)}))",
                "teamid", "systemuserid");
            await Rows("workflow tasks", $"SELECT subject, statecode FROM data.task WHERE subject = '{TaskSubject}'", "subject", "statecode");
            return text.ToString();
        }
    }

    /// <summary>The entity sets the operations are bound to.</summary>
    private sealed class Sets(CoreScenarioKit kit)
    {
        private string Of(string table) => kit.Store.GetTable(table)!.EntitySetName!;
        public string Users => Of("systemuser");
        public string Roles => Of("role");
        public string Queues => Of(QueueSchema.Queue);
        public string Items => Of(QueueSchema.QueueItem);
        public string Emails => Of("email");
        public string Workflows => Of(S.Table);
        public string Accounts => Of("account");
        public string Teams => Of("team");
    }

    /// <summary>The kit on the shared organization with <c>pb_pipe2log</c>, the elastic probe table and the message catalog made.</summary>
    private static async Task<CoreScenarioKit> StartAsync(XrmdFixture fx)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await kit.EnsurePipeAsync();
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        return kit;
    }

    /// <summary>A synchronous webhook step of <paramref name="endpoint"/> at stage 40 on <paramref name="message"/> (no table filter), rank <paramref name="rank"/>.</summary>
    internal static Task<Guid> WebhookStepAsync(CoreScenarioKit kit, Guid endpoint, string message, int rank) =>
        kit.Admin.CreateAsync(new Entity("sdkmessageprocessingstep")
        {
            ["name"] = $"f6c1 hook {message}",
            ["sdkmessageid"] = new EntityReference("sdkmessage", SdkMessageCatalog.MessageId(message)),
            ["eventhandler"] = new EntityReference(ServiceEndpointSchema.Table, endpoint),
            ["stage"] = new OptionSetValue(40),
            ["mode"] = new OptionSetValue(0),
            ["rank"] = rank,
        });

    // ==== the Web API dump ===========================================================================================================

    /// <summary>
    /// The Web API cases of one golden file: each request as sent (method, path, the headers that matter, body) and the answer as
    /// received (status, <c>OData-Version</c> and the content type when set, the body). A line break of a multipart body (<c>\r\n</c>)
    /// is written <c>\n</c>.
    /// </summary>
    private sealed class Dump(XrmdFixture fx, HttpClient client)
    {
        public StringBuilder Text { get; } = new();

        public void Section(string name) => Text.Append("==== ").Append(name).Append(" ====\n");

        /// <summary>When set, the answer body as written to the golden (the body returned to the case is left whole).</summary>
        public Func<string, string>? Written { get; set; }

        /// <summary>One case; returns the status and the body text.</summary>
        public async Task<(HttpStatusCode Status, string Body)> CaseAsync(string label, HttpMethod method, string path, string? body = null,
            (string Name, string Value)[]? headers = null, string? contentType = null, Guid? objectId = null, string? caller = null)
        {
            using var request = new HttpRequestMessage(method, Api + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(objectId ?? fx.AdminObjectId, fx.BaseUrl));
            Text.Append("--- ").Append(label).Append('\n');
            if (caller is not null) Text.Append("> (as ").Append(caller).Append(")\n");
            Text.Append("> ").Append(method.Method).Append(' ').Append(Api).Append(path).Append('\n');
            foreach (var (name, value) in headers ?? [])
            {
                request.Headers.TryAddWithoutValidation(name, value);
                Text.Append("> ").Append(name).Append(": ").Append(value).Append('\n');
            }
            if (body is not null)
            {
                request.Content = new StringContent(body, Encoding.UTF8);
                request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType ?? "application/json");
                if (contentType is not null) Text.Append("> Content-Type: ").Append(contentType).Append('\n');
                Text.Append("> ").Append(body.Replace("\r\n", "\n", StringComparison.Ordinal)).Append('\n');
            }
            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Text.Append("< ").Append(I((int)response.StatusCode)).Append(' ').Append(response.StatusCode).Append('\n');
            if (response.Headers.TryGetValues("OData-Version", out var values))
                Text.Append("< OData-Version: ").Append(string.Join(", ", values)).Append('\n');
            if (response.Content.Headers.ContentType is { } type) Text.Append("< Content-Type: ").Append(type).Append('\n');
            if (text.Length > 0) Text.Append("< ").Append((Written?.Invoke(text) ?? text).Replace("\r\n", "\n", StringComparison.Ordinal)).Append('\n');
            return (response.StatusCode, text);
        }
    }

    /// <summary>
    /// A queue listing with only the given queues in <c>value</c>, and a line saying so: a listing with the public queues also holds
    /// the public queues other classes left, which vary with the run.
    /// </summary>
    private static Func<string, string> OnlyQueues(Guid[] queues) => text =>
    {
        if (JsonNode.Parse(text) is not JsonObject answer || answer["value"] is not JsonArray value) return text;
        var keep = value.Where(q => q?["queueid"]?.GetValue<string>() is { } id && queues.Contains(Guid.Parse(id))).Select(q => q!.DeepClone()).ToArray();
        answer["value"] = new JsonArray(keep);
        return answer.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Default })
               + "\n< (only the probe's queues kept)";
    };

    private static readonly Regex IsoDate = new(@"\b(\d{4})-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?Z");
    private static readonly Regex ETag = new(@"W/(\\u0022|\\""|"")\d+(\\u0022|\\""|"")");
    private static readonly Regex VersionNumber = new(@"""versionnumber"":\d+");
    private static readonly Regex DumpVersion = new(@"(versionnumber: Int64:)\d+");
    private static readonly Regex DumpRowVersion = new(@"(RowVersion: String:"")\d+");
    private static readonly Regex PayloadVersion = new(@"(""key"": ""versionnumber"",\s*""value"": )\d+");
    private static readonly Regex XmlVersion = new(@"(<(\w+:)?key>versionnumber</(\w+:)?key>\s*<(\w+:)?value[^>]*>)\d+");
    private static readonly Regex CustomObjectTypeCode = new(@"OTC=\d{5,}");

    /// <summary>
    /// The golden text: the base URL as <c>{base}</c>, a later ISO date <c>{date}</c>, an etag <c>W/"{etag}"</c>, a
    /// <c>versionnumber</c> <c>{version}</c> (in JSON, a dump, a webhook body and a queued context), a row version <c>{rowversion}</c>,
    /// a custom table's object type code <c>OTC={otc}</c>, ids by role (<see cref="GuardKit.Normalize"/>, dates before
    /// <see cref="CoreDump.FixedDateYear"/> kept).
    /// </summary>
    private string Normalize(CoreScenarioKit kit, string text)
    {
        text = text.Replace(fx.BaseUrl.TrimEnd('/'), "{base}", StringComparison.Ordinal);
        text = IsoDate.Replace(text, m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) < CoreDump.FixedDateYear ? m.Value : "{date}");
        text = ETag.Replace(text, "W/$1{etag}$2");
        text = VersionNumber.Replace(text, "\"versionnumber\":\"{version}\"");
        text = DumpVersion.Replace(text, "$1{version}");
        text = DumpRowVersion.Replace(text, "$1{rowversion}");
        text = PayloadVersion.Replace(text, "$1\"{version}\"");
        text = XmlVersion.Replace(text, "$1{version}");
        text = CustomObjectTypeCode.Replace(text, "OTC={otc}");
        return GuardKit.Normalize(kit, text);
    }

    private void Timed(Stopwatch clock, string test) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{test}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));

    private static string Bound(string set, Guid id, string action) => $"{set}({id:D})/{Ns}.{action}";

    private static string Json(JsonObject body) => body.ToJsonString();

    private static JsonObject Typed(string table, string key, Guid id) => new() { ["@odata.type"] = $"{Ns}.{table}", [key] = id.ToString("D") };

    private static JsonObject Key(string key, Guid id) => new() { [key] = id.ToString("D") };

    /// <summary>The body of AddUserToRecordTeam and RemoveUserFromRecordTeam: the account as <c>Record</c> and the template.</summary>
    private static string TeamBody(World w) => Json(new JsonObject
    {
        ["Record"] = Typed("account", "accountid", w.Account), ["TeamTemplate"] = Key("teamtemplateid", w.Template),
    });

    private static string PrivilegesBody(Guid privilege, JsonNode depth, Guid? businessUnit = null)
    {
        var item = new JsonObject { ["Depth"] = depth, ["PrivilegeId"] = privilege.ToString("D") };
        if (businessUnit is { } bu) item["BusinessUnitId"] = bu.ToString("D");
        return Json(new JsonObject { ["Privileges"] = new JsonArray(item) });
    }

    private static string PrivilegeBody(Guid privilege) => Json(new JsonObject { ["Privilege"] = Typed("privilege", "privilegeid", privilege) });

    private static string TargetBody(Guid email, params (string Name, JsonNode Value)[] more)
    {
        var body = new JsonObject { ["Target"] = Typed("email", "activityid", email) };
        foreach (var (name, value) in more) body[name] = value;
        return Json(body);
    }

    private static string PickBody(Guid worker, bool remove) =>
        Json(new JsonObject { ["SystemUser"] = Typed("systemuser", "systemuserid", worker), ["RemoveQueueItem"] = remove });

    private static string UserQueues(Guid user, string parameters) => $"systemusers({user:D})/{Ns}.{QueueSchema.RetrieveUserQueues}({parameters})";

    /// <summary>Names the job of an ExecuteWorkflow answer (its <c>Id</c>, when not empty) by role.</summary>
    private static void NameJob(CoreScenarioKit kit, string answer)
    {
        try
        {
            if (JsonNode.Parse(answer) is JsonObject json && json["Id"] is JsonValue v && v.TryGetValue<string>(out var text)
                && Guid.TryParse(text, out var id) && id != Guid.Empty)
                kit.Name(id, "workflow job");
        }
        catch (System.Text.Json.JsonException)
        {
            // Not a JSON answer.
        }
    }

    /// <summary>Runs <paramref name="request"/> through <paramref name="service"/>'s SDK member; the outcome on one line.</summary>
    private static async Task<string> OutcomeAsync(OrganizationService service, OrganizationRequest request)
    {
        try
        {
            var response = await service.ExecuteAsync(request);
            return "OK " + response.GetType().Name + string.Concat(response.Results.OrderBy(r => r.Key, StringComparer.Ordinal)
                .Select(r => " " + r.Key + "=" + (r.Value is EntityCollection c ? $"EntityCollection({c.EntityName}, {I(c.Entities.Count)} rows)" : Value(r.Value))));
        }
        catch (Exception ex)
        {
            return FaultText(Unwrap(ex));
        }
    }

    /// <summary>
    /// An organization service of the administrator on the host's services, as <see cref="TestServices.NewOrganizationService"/> makes
    /// one, holding <paramref name="migrationLock"/> (the lock <c>MigrationLockTests</c> loads into a host, set here on an instance of
    /// its own, so the shared organization is never locked).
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

    /// <summary>One request per message, typed as the SDK member takes it, on the world's rows (for the lock and change-set lines).</summary>
    private static IEnumerable<(string Label, Func<OrganizationRequest> Make)> SdkRequests(World w, Guid item)
    {
        var account = new EntityReference("account", w.Account);
        yield return ("AddUserToRecordTeam", () => new AddUserToRecordTeamRequest { Record = account, SystemUserId = w.User, TeamTemplateId = w.Template });
        yield return ("RemoveUserFromRecordTeam", () => new RemoveUserFromRecordTeamRequest { Record = account, SystemUserId = w.User, TeamTemplateId = w.Template });
        yield return ("AddPrivilegesRole", () => new AddPrivilegesRoleRequest
        {
            RoleId = w.Role, Privileges = [new RolePrivilege { PrivilegeId = PrivilegeNames.IdOf("prvReadAccount"), Depth = PrivilegeDepth.Local, BusinessUnitId = Guid.Empty }],
        });
        yield return ("RemovePrivilegeRole", () => new RemovePrivilegeRoleRequest { RoleId = w.Role, PrivilegeId = PrivilegeNames.IdOf("prvReadAccount") });
        yield return ("AddToQueue", () => new AddToQueueRequest { DestinationQueueId = w.Queue2, Target = new EntityReference("email", w.Email(39)) });
        yield return ("RouteTo", () => new RouteToRequest { Target = new EntityReference("queue", w.Queue2), QueueItemId = item });
        yield return ("AddPrincipalToQueue", () => new AddPrincipalToQueueRequest { QueueId = w.Queue2, Principal = new Entity("systemuser", w.User) });
        yield return ("PickFromQueue", () => new PickFromQueueRequest { QueueItemId = item, WorkerId = w.User, RemoveQueueItem = false });
        yield return ("ReleaseToQueue", () => new ReleaseToQueueRequest { QueueItemId = item });
        // Last of the item's operations, so the others find the item.
        yield return ("RemoveFromQueue", () => new RemoveFromQueueRequest { QueueItemId = item });
        yield return ("RetrieveUserQueues", () => new RetrieveUserQueuesRequest { UserId = w.User, IncludePublic = false });
        yield return ("SendEmail", () => new SendEmailRequest { EmailId = w.Email(38), IssueSend = false });
        yield return ("ExecuteWorkflow", () => new ExecuteWorkflowRequest { WorkflowId = w.Realtime, EntityId = w.Account });
    }

    // ==== Contexts_are_todays ======================================================================================================

    /// <summary>
    /// <c>contexts.txt</c>: <c>ContextDumpPlugin</c> at stages 10, 20 and 40 (rank 1), a webhook step at 40 (rank 3)
    /// and an asynchronous <c>ContextDumpPlugin</c> step at 40 (rank 5) on each of the thirteen messages (section
    /// <c>registrations</c>: each registration's outcome). Then each operation through the Web API as the administrator, with and
    /// without each optional input: per case the request and answer, the dumps in sequence order, each webhook body, the queued jobs,
    /// then the rows read back.
    /// </summary>
    [Fact]
    public async Task Contexts_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var w = new World(kit, 100);
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        var dumpsAtStart = await DumpIdsAsync(kit);
        var jobsAtStart = await JobIdsAsync(kit);
        Task CleanAsync() => StepsAsync(
            () => ForgetRegistrationsAsync(kit, steps, types),
            () => ForgetEndpointAsync(kit, w.Endpoint),
            () => w.ForgetAsync(),
            () => ForgetDumpsAsync(kit, dumpsAtStart),
            () => ForgetJobsAsync(kit, jobsAtStart));
        await CleanAsync();
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        try
        {
            w.Name();
            await w.ArrangeAsync();
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, DumpType);
            types.Add(dumpType);
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, w.Endpoint)
            {
                ["name"] = "f6c1 contexts hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6c1-k3y",
            });
            dump.Section("registrations");
            async Task RegisterAsync(string label, Func<Task<Guid>> register)
            {
                dump.Text.Append(label).Append(": ");
                try
                {
                    steps.Add(await register());
                    dump.Text.Append("registered\n");
                }
                catch (Exception ex)
                {
                    dump.Text.Append(FaultText(Unwrap(ex))).Append('\n');
                }
            }
            foreach (var message in Messages)
            {
                foreach (var stage in new[] { 10, 20, 40 })
                    await RegisterAsync($"ContextDumpPlugin at {I(stage)} on {message}",
                        () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, stage, rank: 1, config: TestEntities.PipeLog2));
                await RegisterAsync($"webhook at 40 on {message}", () => WebhookStepAsync(kit, w.Endpoint, message, 3));
                await RegisterAsync($"asynchronous ContextDumpPlugin at 40 on {message}",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, 40, mode: 1, rank: 5, config: TestEntities.PipeLog2));
            }
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();

            async Task CaseAsync(string label, HttpMethod method, Func<Task<(string Path, string? Body)>> arrange, Func<Task>? name = null,
                params int[] emails)
            {
                var arranged = await DumpIdsAsync(kit);
                var jobsArranged = await JobIdsAsync(kit);
                var (path, body) = await arrange();
                var dumpsBefore = await DumpIdsAsync(kit);
                var jobsBefore = await JobIdsAsync(kit);
                while (receiver.Requests.TryDequeue(out _)) { }
                var (_, answer) = await dump.CaseAsync(label, method, path, body);
                NameJob(kit, answer);
                if (name is not null) await name();
                dump.Text.Append(await DumpsAsync(kit, dumpsBefore));
                var bodies = receiver.Requests.ToList();
                dump.Text.Append("  webhook bodies: ").Append(I(bodies.Count)).Append('\n');
                foreach (var received in bodies) dump.Text.Append(Indent(Payload(received.Text, sortKeyValues: false), 4));
                receiver.Errors.Should().BeEmpty();
                dump.Text.Append(await WebApiBulkProbeTests.OrderedJobsAsync(kit, jobsBefore));
                dump.Text.Append(await w.StoredAsync(emails));
                await StepsAsync(() => ForgetDumpsAsync(kit, arranged), () => ForgetJobsAsync(kit, jobsArranged));
            }
            static Func<Task<(string, string?)>> At(string path, string? body = null) => () => Task.FromResult<(string, string?)>((path, body));
            var sets = new Sets(kit);
            var readAccount = PrivilegeNames.IdOf("prvReadAccount");
            Task<Guid> Item(int email, Guid queue) => w.ItemAsync(w.Email(email), queue, "queue item of email " + I(email));

            dump.Section("record team");
            await CaseAsync("AddUserToRecordTeam", HttpMethod.Post, At(Bound(sets.Users, w.User, "AddUserToRecordTeam"), TeamBody(w)), w.NameTeamsAsync);
            await CaseAsync("RemoveUserFromRecordTeam", HttpMethod.Post, At(Bound(sets.Users, w.User, "RemoveUserFromRecordTeam"), TeamBody(w)), w.NameTeamsAsync);
            await w.ResetAsync();

            dump.Section("role privilege");
            await CaseAsync("AddPrivilegesRole without BusinessUnitId", HttpMethod.Post,
                At(Bound(sets.Roles, w.Role, "AddPrivilegesRole"), PrivilegesBody(readAccount, "Local")));
            await w.ResetAsync();
            await CaseAsync("AddPrivilegesRole with BusinessUnitId", HttpMethod.Post,
                At(Bound(sets.Roles, w.Role, "AddPrivilegesRole"), PrivilegesBody(readAccount, "Global", kit.Caller.BusinessUnitId)));
            await CaseAsync("RemovePrivilegeRole", HttpMethod.Post, At(Bound(sets.Roles, w.Role, "RemovePrivilegeRole"), PrivilegeBody(readAccount)));
            await w.ResetAsync();

            dump.Section("queue");
            for (var n = 0; n < 12; n++) await w.EmailAsync(n, "f6c1 ctx email " + I(n));
            await CaseAsync("AddToQueue", HttpMethod.Post, At(Bound(sets.Queues, w.Queue1, QueueSchema.AddToQueue), TargetBody(w.Email(0))),
                () => w.ItemOfAsync(w.Email(0), "queue item of email 0"));
            await CaseAsync("AddToQueue with SourceQueue", HttpMethod.Post, async () =>
            {
                await Item(1, w.Queue1);
                return (Bound(sets.Queues, w.Queue2, QueueSchema.AddToQueue), TargetBody(w.Email(1), ("SourceQueue", Key("queueid", w.Queue1))));
            });
            await CaseAsync("AddToQueue with QueueItemProperties (a status, a lookup and a date)", HttpMethod.Post,
                At(Bound(sets.Queues, w.Queue1, QueueSchema.AddToQueue), TargetBody(w.Email(2), ("QueueItemProperties", new JsonObject
                {
                    ["priority"] = 7, ["statuscode"] = 1, ["workerid@odata.bind"] = $"/{sets.Users}({w.User:D})", ["enteredon"] = "2020-01-02T03:04:05Z",
                }))), () => w.ItemOfAsync(w.Email(2), "queue item of email 2"));
            await CaseAsync("RemoveFromQueue", HttpMethod.Post, async () => (Bound(sets.Items, await Item(3, w.Queue1), QueueSchema.RemoveFromQueue), null));
            await CaseAsync("RouteTo a queue", HttpMethod.Post, async () => (QueueSchema.RouteTo,
                Json(new JsonObject { ["Target"] = Typed("queue", "queueid", w.Queue2), ["QueueItem"] = Key("queueitemid", await Item(4, w.Queue1)) })));
            await CaseAsync("RouteTo a user", HttpMethod.Post, async () => (QueueSchema.RouteTo,
                Json(new JsonObject { ["Target"] = Typed("systemuser", "systemuserid", w.Member), ["QueueItem"] = Key("queueitemid", await Item(5, w.Queue1)) })));
            await CaseAsync("AddPrincipalToQueue", HttpMethod.Post, At(Bound(sets.Queues, w.Queue2, QueueSchema.AddPrincipalToQueue),
                Json(new JsonObject { ["Principal"] = Typed("systemuser", "systemuserid", w.User) })));
            await CaseAsync("PickFromQueue", HttpMethod.Post, async () => (Bound(sets.Items, await Item(6, w.Queue1), QueueSchema.PickFromQueue), PickBody(w.User, false)));
            await CaseAsync("PickFromQueue removing the item", HttpMethod.Post, async () => (Bound(sets.Items, await Item(7, w.Queue1), QueueSchema.PickFromQueue), PickBody(w.User, true)));
            await CaseAsync("ReleaseToQueue", HttpMethod.Post, async () =>
            {
                var picked = await Item(8, w.Queue1);
                await kit.Admin.ExecuteAsync(new PickFromQueueRequest { QueueItemId = picked, WorkerId = w.User, RemoveQueueItem = false });
                return (Bound(sets.Items, picked, QueueSchema.ReleaseToQueue), null);
            });
            await w.ResetAsync();
            await kit.Admin.ExecuteAsync(new AddPrincipalToQueueRequest { QueueId = w.Queue1, Principal = new Entity("systemuser", w.User) });
            await CaseAsync("RetrieveUserQueues, IncludePublic inline", HttpMethod.Get, At(UserQueues(w.User, "IncludePublic=false")));
            await CaseAsync("RetrieveUserQueues, IncludePublic as an alias", HttpMethod.Get, At(UserQueues(w.User, "IncludePublic=@p") + "?@p=false"));
            await w.ResetAsync();

            dump.Section("email");
            for (var n = 20; n < 23; n++) await w.EmailAsync(n, "f6c1 ctx email " + I(n));
            await CaseAsync("SendEmail, IssueSend false", HttpMethod.Post, At(Bound(sets.Emails, w.Email(20), "SendEmail"), """{"IssueSend":false}"""),
                emails: [20]);
            await CaseAsync("SendEmail, IssueSend true", HttpMethod.Post, At(Bound(sets.Emails, w.Email(21), "SendEmail"), """{"IssueSend":true}"""),
                emails: [21]);
            await CaseAsync("SendEmail with a TrackingToken", HttpMethod.Post,
                At(Bound(sets.Emails, w.Email(22), "SendEmail"), """{"IssueSend":false,"TrackingToken":"f6c1:0001"}"""), emails: [22]);

            dump.Section("workflow");
            await CaseAsync("ExecuteWorkflow of a background workflow", HttpMethod.Post,
                At(Bound(sets.Workflows, w.Background, "ExecuteWorkflow"), Json(new JsonObject { ["EntityId"] = w.Account.ToString("D") })));
            await CaseAsync("ExecuteWorkflow of a real-time workflow", HttpMethod.Post,
                At(Bound(sets.Workflows, w.Realtime, "ExecuteWorkflow"), Json(new JsonObject { ["EntityId"] = w.Account.ToString("D") })));
        }
        finally
        {
            options.WebhookAllowAnyPort = allowAnyPort;
            await CleanAsync();
        }
        CoreDump.AssertGolden("contexts.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Contexts_are_todays));
    }
    // ==== Steps_are_todays =========================================================================================================

    /// <summary>
    /// <c>steps.txt</c>: a <c>BridgeProbePlugin</c> step at 20 that replaces an input (<c>IssueSend</c>,
    /// <c>TrackingToken</c>, <c>RemoveQueueItem</c>, <c>Target</c> and <c>DestinationQueueId</c> of AddToQueue, <c>Privileges</c>,
    /// <c>EntityId</c>) or at 40 that replaces an output (<c>AccessTeamId</c>, <c>QueueItemId</c>, <c>Subject</c>, <c>Id</c>) or sets a
    /// column of each row of RetrieveUserQueues' <c>EntityCollection</c>; per case the step's registration (or its fault), the request
    /// and answer, the queued jobs and the rows read back.
    /// </summary>
    [Fact]
    public async Task Steps_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var w = new World(kit, 200);
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var jobsAtStart = await JobIdsAsync(kit);
        Task CleanAsync() => StepsAsync(
            () => ForgetRegistrationsAsync(kit, steps, types),
            () => w.ForgetAsync(),
            () => ForgetJobsAsync(kit, jobsAtStart));
        await CleanAsync();
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        try
        {
            w.Name();
            await w.ArrangeAsync();
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var bridgeType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, BridgeType);
            types.Add(bridgeType);
            var sets = new Sets(kit);
            var readAccount = PrivilegeNames.IdOf("prvReadAccount");
            for (var n = 0; n < 20; n++) await w.EmailAsync(n, "f6c1 step email " + I(n));

            async Task CaseAsync(string message, int stage, string config, string label, HttpMethod method,
                Func<Task<(string Path, string? Body)>> arrange, params int[] emails)
            {
                dump.Text.Append("step at ").Append(I(stage)).Append(" on ").Append(message).Append(": ").Append(config).Append(" -> ");
                Guid? step = null;
                try
                {
                    step = await PluginTestHelper.RegisterStepAsync(kit.Admin, bridgeType, message, null, stage, config: config);
                    steps.Add(step.Value);
                    dump.Text.Append("registered\n");
                }
                catch (Exception ex)
                {
                    dump.Text.Append(FaultText(Unwrap(ex))).Append('\n');
                }
                kit.Services.GetRequiredService<StepRegistry>().Invalidate();
                var jobsArranged = await JobIdsAsync(kit);
                try
                {
                    var (path, body) = await arrange();
                    var jobsBefore = await JobIdsAsync(kit);
                    var (_, answer) = await dump.CaseAsync(label, method, path, body);
                    NameJob(kit, answer);
                    await w.ItemOfAsync(w.Email(emails.Length > 0 ? emails[0] : 99), "queue item");
                    await w.NameTeamsAsync();
                    dump.Text.Append(await WebApiBulkProbeTests.OrderedJobsAsync(kit, jobsBefore));
                    dump.Text.Append(await w.StoredAsync(emails));
                }
                finally
                {
                    await StepsAsync(
                        () => step is { } id ? ForgetRegistrationsAsync(kit, [id], []) : Task.CompletedTask,
                        () => ForgetJobsAsync(kit, jobsArranged),
                        () => w.ResetAsync());
                }
            }
            static Func<Task<(string, string?)>> At(string path, string? body = null) => () => Task.FromResult<(string, string?)>((path, body));
            Task<Guid> Item(int email, Guid queue) => w.ItemAsync(w.Email(email), queue, "queue item of email " + I(email));

            dump.Section("inputs at 20");
            await CaseAsync("SendEmail", 20, "input|IssueSend=bool:true", "SendEmail, IssueSend false", HttpMethod.Post,
                At(Bound(sets.Emails, w.Email(0), "SendEmail"), """{"IssueSend":false}"""), 0);
            await CaseAsync("SendEmail", 20, "input|TrackingToken=string:f6c1:0002", "SendEmail, IssueSend false, no TrackingToken", HttpMethod.Post,
                At(Bound(sets.Emails, w.Email(1), "SendEmail"), """{"IssueSend":false}"""), 1);
            await CaseAsync(QueueSchema.PickFromQueue, 20, "input|RemoveQueueItem=bool:true", "PickFromQueue, RemoveQueueItem false", HttpMethod.Post,
                async () => (Bound(sets.Items, await Item(2, w.Queue1), QueueSchema.PickFromQueue), PickBody(w.User, false)), 2);
            await CaseAsync(QueueSchema.AddToQueue, 20, "input|Target=null:", "AddToQueue", HttpMethod.Post,
                At(Bound(sets.Queues, w.Queue1, QueueSchema.AddToQueue), TargetBody(w.Email(3))), 3);
            await CaseAsync(QueueSchema.AddToQueue, 20, $"input|DestinationQueueId=guid:{w.Queue2:D}", "AddToQueue to private queue 1", HttpMethod.Post,
                At(Bound(sets.Queues, w.Queue1, QueueSchema.AddToQueue), TargetBody(w.Email(4))), 4);
            await CaseAsync("AddPrivilegesRole", 20, "input|Privileges=null:", "AddPrivilegesRole", HttpMethod.Post,
                At(Bound(sets.Roles, w.Role, "AddPrivilegesRole"), PrivilegesBody(readAccount, "Local")));
            await CaseAsync("ExecuteWorkflow", 20, $"input|EntityId=guid:{w.Account2:D}", "ExecuteWorkflow of the background workflow on the account", HttpMethod.Post,
                At(Bound(sets.Workflows, w.Background, "ExecuteWorkflow"), Json(new JsonObject { ["EntityId"] = w.Account.ToString("D") })));

            dump.Section("outputs at 40");
            await CaseAsync("AddUserToRecordTeam", 40, $"output|AccessTeamId=guid:{w.Missing(0):D}", "AddUserToRecordTeam", HttpMethod.Post,
                At(Bound(sets.Users, w.User, "AddUserToRecordTeam"), TeamBody(w)));
            await CaseAsync("AddUserToRecordTeam", 40, "output|AccessTeamId=null:", "AddUserToRecordTeam", HttpMethod.Post,
                At(Bound(sets.Users, w.User, "AddUserToRecordTeam"), TeamBody(w)));
            await CaseAsync(QueueSchema.AddToQueue, 40, $"output|QueueItemId=guid:{w.Missing(1):D}", "AddToQueue", HttpMethod.Post,
                At(Bound(sets.Queues, w.Queue1, QueueSchema.AddToQueue), TargetBody(w.Email(5))), 5);
            await CaseAsync(QueueSchema.AddToQueue, 40, "output|QueueItemId=null:", "AddToQueue", HttpMethod.Post,
                At(Bound(sets.Queues, w.Queue1, QueueSchema.AddToQueue), TargetBody(w.Email(6))), 6);
            await CaseAsync("SendEmail", 40, "output|Subject=string:f6c1 replaced subject", "SendEmail", HttpMethod.Post,
                At(Bound(sets.Emails, w.Email(7), "SendEmail"), """{"IssueSend":false}"""), 7);
            await CaseAsync("SendEmail", 40, "output|Subject=null:", "SendEmail", HttpMethod.Post,
                At(Bound(sets.Emails, w.Email(8), "SendEmail"), """{"IssueSend":false}"""), 8);
            await CaseAsync("ExecuteWorkflow", 40, $"output|Id=guid:{w.Missing(2):D}", "ExecuteWorkflow of the real-time workflow", HttpMethod.Post,
                At(Bound(sets.Workflows, w.Realtime, "ExecuteWorkflow"), Json(new JsonObject { ["EntityId"] = w.Account.ToString("D") })));
            await kit.Admin.ExecuteAsync(new AddPrincipalToQueueRequest { QueueId = w.Queue1, Principal = new Entity("systemuser", w.User) });
            await CaseAsync(QueueSchema.RetrieveUserQueues, 40, "rows|description=f6c1 replaced description", "RetrieveUserQueues", HttpMethod.Get,
                At(UserQueues(w.User, "IncludePublic=false")));
        }
        finally
        {
            await CleanAsync();
        }
        CoreDump.AssertGolden("steps.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Steps_are_todays));
    }

    // ==== Faults_are_todays ========================================================================================================

    /// <summary>
    /// <c>faults.txt</c>. Section <c>http</c>: for each operation a valid request and pairs of inputs that differ by
    /// one (a bound segment of another entity set, without a key, with a malformed key, a malformed body; an unknown parameter with a
    /// missing required one, each alone; each wrongly typed parameter; a row that does not exist; a workflow not on demand or not
    /// activated), as the administrator, a member with the privileges, a member without them and the non-member, with the rows read
    /// back after each caller. Section <c>batch</c>: each operation that runs in a change set, in a change set followed by a POST that
    /// fails and alone; AddToQueue whose <c>Target</c> is a row of an elastic table; SendEmail, ExecuteWorkflow and RetrieveUserQueues
    /// in a change set and as batch requests outside one. Section <c>organization service</c>: through the SDK member, AddToQueue and
    /// RetrieveUserQueues under the migration lock, and the thirteen requests in an open change set (not committed).
    /// </summary>
    [Fact]
    public async Task Faults_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var w = new World(kit, 300);
        var jobsAtStart = await JobIdsAsync(kit);
        var run = Fixed(389);
        Task CleanAsync() => StepsAsync(() => w.ForgetAsync(), () => ForgetJobsAsync(kit, jobsAtStart));
        await CleanAsync();
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        try
        {
            w.Name();
            kit.Name(run, "migration run");
            await w.ArrangeAsync();
            var sets = new Sets(kit);
            var readAccount = PrivilegeNames.IdOf("prvReadAccount");
            const string Malformed = """{"Record":""";
            string Entity(Guid id) => Json(new JsonObject { ["EntityId"] = id.ToString("D") });

            dump.Section("http");
            foreach (var (who, objectId) in new[]
                     {
                         ("the administrator", fx.AdminObjectId), ("a member with the privileges", w.MemberOid),
                         ("a member without the privileges", w.OtherOid), ("the non-member", NonMember),
                     })
            {
                await w.ResetAsync();
                await w.RedraftAsync(10, "fault");
                var items = new Dictionary<int, Guid>();
                foreach (var n in new[] { 1, 2, 3, 4, 5 }) items[n] = await w.ItemAsync(w.Email(n), w.Queue1, "queue item of email " + I(n));
                await kit.Admin.ExecuteAsync(new PickFromQueueRequest { QueueItemId = items[5], WorkerId = w.User, RemoveQueueItem = false });
                await kit.Admin.ExecuteAsync(new AddPrincipalToQueueRequest { QueueId = w.Queue1, Principal = new Entity("systemuser", w.User) });
                // The member with the privileges is a member of both private queues, so a private queue's read check passes for it.
                foreach (var queue in new[] { w.Queue1, w.Queue2 })
                    await kit.Admin.ExecuteAsync(new AddPrincipalToQueueRequest { QueueId = queue, Principal = new Entity("systemuser", w.Member) });
                await TestSql.ExecAsync(kit.ConnectionString, """
                    INSERT INTO data.roleprivileges (roleprivilegesid, roleid, privilegeid, privilegedepthmask, createdon, modifiedon, statecode, statuscode)
                    VALUES (NEWID(), @role, @privilege, 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)
                    """, ("@role", w.Role), ("@privilege", PrivilegeNames.IdOf("prvWriteAccount")));
                kit.Cache.Invalidate();
                dump.Text.Append("=== as ").Append(who).Append(" ===\n");
                Task Case(string label, string path, string? body, HttpMethod? method = null) =>
                    dump.CaseAsync(label, method ?? HttpMethod.Post, path, body, objectId: objectId, caller: who);
                var user = Bound(sets.Users, w.User, "AddUserToRecordTeam");
                var team = TeamBody(w);

                await Case("AddUserToRecordTeam", user, team);
                await Case("AddUserToRecordTeam bound to another entity set", Bound(sets.Accounts, w.Account, "AddUserToRecordTeam"), team);
                await Case("AddUserToRecordTeam without a key", $"{sets.Users}/{Ns}.AddUserToRecordTeam", team);
                await Case("AddUserToRecordTeam with a malformed key", $"{sets.Users}(f6c1)/{Ns}.AddUserToRecordTeam", team);
                await Case("AddUserToRecordTeam with a malformed body", user, Malformed);
                await Case("AddUserToRecordTeam, an unknown parameter, Record missing", user,
                    Json(new JsonObject { ["Other"] = 1, ["TeamTemplate"] = Key("teamtemplateid", w.Template) }));
                await Case("AddUserToRecordTeam, Record missing", user, Json(new JsonObject { ["TeamTemplate"] = Key("teamtemplateid", w.Template) }));
                await Case("AddUserToRecordTeam, an unknown parameter", user, Json(new JsonObject
                {
                    ["Other"] = 1, ["Record"] = Typed("account", "accountid", w.Account), ["TeamTemplate"] = Key("teamtemplateid", w.Template),
                }));
                await Case("AddUserToRecordTeam, a Record without @odata.type", user,
                    Json(new JsonObject { ["Record"] = Key("accountid", w.Account), ["TeamTemplate"] = Key("teamtemplateid", w.Template) }));
                await Case("AddUserToRecordTeam, a TeamTemplate of another type", user, Json(new JsonObject
                {
                    ["Record"] = Typed("account", "accountid", w.Account), ["TeamTemplate"] = Typed("account", "teamtemplateid", w.Template),
                }));
                await Case("AddUserToRecordTeam, a user that does not exist", Bound(sets.Users, w.Missing(0), "AddUserToRecordTeam"), team);
                await Case("AddUserToRecordTeam, a team template that does not exist", user, Json(new JsonObject
                {
                    ["Record"] = Typed("account", "accountid", w.Account), ["TeamTemplate"] = Key("teamtemplateid", w.Missing(1)),
                }));
                await Case("AddUserToRecordTeam, a record that does not exist", user, Json(new JsonObject
                {
                    ["Record"] = Typed("account", "accountid", w.Missing(2)), ["TeamTemplate"] = Key("teamtemplateid", w.Template),
                }));
                await Case("RemoveUserFromRecordTeam", Bound(sets.Users, w.User, "RemoveUserFromRecordTeam"), team);
                await w.NameTeamsAsync();

                var add = Bound(sets.Roles, w.Role, "AddPrivilegesRole");
                await Case("AddPrivilegesRole", add, PrivilegesBody(readAccount, "Local"));
                await Case("AddPrivilegesRole bound to another entity set", Bound(sets.Teams, w.Role, "AddPrivilegesRole"), PrivilegesBody(readAccount, "Local"));
                await Case("AddPrivilegesRole without a key", $"{sets.Roles}/{Ns}.AddPrivilegesRole", PrivilegesBody(readAccount, "Local"));
                await Case("AddPrivilegesRole with a malformed key", $"{sets.Roles}(f6c1)/{Ns}.AddPrivilegesRole", PrivilegesBody(readAccount, "Local"));
                await Case("AddPrivilegesRole with a malformed body", add, """{"Privileges":""");
                await Case("AddPrivilegesRole, an unknown parameter, Privileges missing", add, """{"Other":1}""");
                await Case("AddPrivilegesRole, Privileges missing", add, "{}");
                await Case("AddPrivilegesRole, an unknown parameter", add,
                    Json(new JsonObject { ["Other"] = 1, ["Privileges"] = JsonNode.Parse(PrivilegesBody(readAccount, "Local"))!["Privileges"]!.DeepClone() }));
                await Case("AddPrivilegesRole, Depth \"Local,Deep\"", add, PrivilegesBody(readAccount, "Local,Deep"));
                await Case("AddPrivilegesRole, Depth 5", add, PrivilegesBody(readAccount, 5));
                await Case("AddPrivilegesRole, Depth \"local\"", add, PrivilegesBody(readAccount, "local"));
                await Case("AddPrivilegesRole, a role that does not exist", Bound(sets.Roles, w.Missing(3), "AddPrivilegesRole"), PrivilegesBody(readAccount, "Local"));
                await Case("AddPrivilegesRole, a privilege that does not exist", add, PrivilegesBody(w.Missing(4), "Local"));
                var remove = Bound(sets.Roles, w.Role, "RemovePrivilegeRole");
                await Case("RemovePrivilegeRole", remove, PrivilegeBody(PrivilegeNames.IdOf("prvWriteAccount")));
                await Case("RemovePrivilegeRole, a Privilege of another type", remove,
                    Json(new JsonObject { ["Privilege"] = Typed("role", "privilegeid", readAccount) }));
                await Case("RemovePrivilegeRole, a privilege that does not exist", remove, PrivilegeBody(w.Missing(4)));
                var writeAccount = PrivilegeNames.IdOf("prvWriteAccount");
                await Case("RemovePrivilegeRole bound to another entity set", Bound(sets.Teams, w.Role, "RemovePrivilegeRole"), PrivilegeBody(writeAccount));
                await Case("RemovePrivilegeRole without a key", $"{sets.Roles}/{Ns}.RemovePrivilegeRole", PrivilegeBody(writeAccount));
                await Case("RemovePrivilegeRole with a malformed key", $"{sets.Roles}(f6c1)/{Ns}.RemovePrivilegeRole", PrivilegeBody(writeAccount));
                await Case("RemovePrivilegeRole with a malformed body", remove, """{"Privilege":""");
                await Case("RemovePrivilegeRole, an unknown parameter, Privilege missing", remove, """{"Other":1}""");
                await Case("RemovePrivilegeRole, Privilege missing", remove, "{}");
                await Case("RemovePrivilegeRole, an unknown parameter", remove,
                    Json(new JsonObject { ["Other"] = 1, ["Privilege"] = Typed("privilege", "privilegeid", writeAccount) }));
                await Case("RemovePrivilegeRole, a Privilege without @odata.type", remove, Json(new JsonObject { ["Privilege"] = Key("privilegeid", writeAccount) }));

                var toQueue = Bound(sets.Queues, w.Queue2, QueueSchema.AddToQueue);
                await Case("AddToQueue", toQueue, TargetBody(w.Email(0)));
                await Case("AddToQueue bound to another entity set", Bound(sets.Accounts, w.Queue2, QueueSchema.AddToQueue), TargetBody(w.Email(6)));
                await Case("AddToQueue without a key", $"{sets.Queues}/{Ns}.{QueueSchema.AddToQueue}", TargetBody(w.Email(6)));
                await Case("AddToQueue with a malformed key", $"{sets.Queues}(f6c1)/{Ns}.{QueueSchema.AddToQueue}", TargetBody(w.Email(6)));
                await Case("AddToQueue with a malformed body", toQueue, """{"Target":""");
                await Case("AddToQueue, an unknown parameter, Target missing", toQueue, """{"Other":1}""");
                await Case("AddToQueue, Target missing", toQueue, "{}");
                await Case("AddToQueue, an unknown parameter", toQueue, TargetBody(w.Email(6), ("Other", 1)));
                await Case("AddToQueue, a Target without @odata.type", toQueue, Json(new JsonObject { ["Target"] = Key("activityid", w.Email(6)) }));
                await Case("AddToQueue, a queue that does not exist", Bound(sets.Queues, w.Missing(5), QueueSchema.AddToQueue), TargetBody(w.Email(6)));
                await Case("AddToQueue, a Target that does not exist", toQueue, TargetBody(w.Missing(6)));
                await Case("AddToQueue, a SourceQueue the record is not in", toQueue, TargetBody(w.Email(1), ("SourceQueue", Key("queueid", w.PublicQueue))));
                await Case("RemoveFromQueue", Bound(sets.Items, items[1], QueueSchema.RemoveFromQueue), null);
                await Case("RemoveFromQueue with a parameter", Bound(sets.Items, items[2], QueueSchema.RemoveFromQueue), """{"Other":1}""");
                await Case("RemoveFromQueue, an item that does not exist", Bound(sets.Items, w.Missing(7), QueueSchema.RemoveFromQueue), null);
                await Case("RemoveFromQueue bound to another entity set", Bound(sets.Queues, items[2], QueueSchema.RemoveFromQueue), null);
                await Case("RemoveFromQueue without a key", $"{sets.Items}/{Ns}.{QueueSchema.RemoveFromQueue}", null);
                await Case("RemoveFromQueue with a malformed key", $"{sets.Items}(f6c1)/{Ns}.{QueueSchema.RemoveFromQueue}", null);
                await Case("RouteTo", QueueSchema.RouteTo,
                    Json(new JsonObject { ["Target"] = Typed("queue", "queueid", w.Queue2), ["QueueItem"] = Key("queueitemid", items[2]) }));
                await Case("RouteTo, QueueItem missing", QueueSchema.RouteTo, Json(new JsonObject { ["Target"] = Typed("queue", "queueid", w.Queue2) }));
                await Case("RouteTo with a malformed body", QueueSchema.RouteTo, """{"Target":""");
                await Case("RouteTo, an unknown parameter, Target missing", QueueSchema.RouteTo,
                    Json(new JsonObject { ["Other"] = 1, ["QueueItem"] = Key("queueitemid", items[2]) }));
                await Case("RouteTo, Target missing", QueueSchema.RouteTo, Json(new JsonObject { ["QueueItem"] = Key("queueitemid", items[2]) }));
                await Case("RouteTo, an unknown parameter", QueueSchema.RouteTo,
                    Json(new JsonObject { ["Other"] = 1, ["Target"] = Typed("queue", "queueid", w.Queue2), ["QueueItem"] = Key("queueitemid", items[2]) }));
                await Case("RouteTo, a Target without @odata.type", QueueSchema.RouteTo,
                    Json(new JsonObject { ["Target"] = Key("queueid", w.Queue2), ["QueueItem"] = Key("queueitemid", items[2]) }));
                await Case("RouteTo, a Target of a third type", QueueSchema.RouteTo,
                    Json(new JsonObject { ["Target"] = Typed("account", "accountid", w.Account), ["QueueItem"] = Key("queueitemid", items[2]) }));
                await Case("RouteTo, a user without a default queue", QueueSchema.RouteTo,
                    Json(new JsonObject { ["Target"] = Typed("systemuser", "systemuserid", w.User), ["QueueItem"] = Key("queueitemid", items[2]) }));
                await Case("RouteTo, an item that does not exist", QueueSchema.RouteTo,
                    Json(new JsonObject { ["Target"] = Typed("queue", "queueid", w.Queue2), ["QueueItem"] = Key("queueitemid", w.Missing(7)) }));
                await Case("RouteTo, a queue that does not exist", QueueSchema.RouteTo,
                    Json(new JsonObject { ["Target"] = Typed("queue", "queueid", w.Missing(5)), ["QueueItem"] = Key("queueitemid", items[3]) }));
                var principal = Bound(sets.Queues, w.Queue2, QueueSchema.AddPrincipalToQueue);
                await Case("AddPrincipalToQueue", principal, Json(new JsonObject { ["Principal"] = Typed("systemuser", "systemuserid", w.User) }));
                await Case("AddPrincipalToQueue, a user that does not exist", principal,
                    Json(new JsonObject { ["Principal"] = Typed("systemuser", "systemuserid", w.Missing(0)) }));
                await Case("AddPrincipalToQueue, a Principal without @odata.type", principal, Json(new JsonObject { ["Principal"] = Key("systemuserid", w.User) }));
                var principalBody = Json(new JsonObject { ["Principal"] = Typed("systemuser", "systemuserid", w.User) });
                await Case("AddPrincipalToQueue bound to another entity set", Bound(sets.Accounts, w.Queue2, QueueSchema.AddPrincipalToQueue), principalBody);
                await Case("AddPrincipalToQueue without a key", $"{sets.Queues}/{Ns}.{QueueSchema.AddPrincipalToQueue}", principalBody);
                await Case("AddPrincipalToQueue with a malformed key", $"{sets.Queues}(f6c1)/{Ns}.{QueueSchema.AddPrincipalToQueue}", principalBody);
                await Case("AddPrincipalToQueue with a malformed body", principal, """{"Principal":""");
                await Case("AddPrincipalToQueue, an unknown parameter, Principal missing", principal, """{"Other":1}""");
                await Case("AddPrincipalToQueue, Principal missing", principal, "{}");
                await Case("AddPrincipalToQueue, an unknown parameter", principal,
                    Json(new JsonObject { ["Other"] = 1, ["Principal"] = Typed("systemuser", "systemuserid", w.User) }));
                await Case("AddPrincipalToQueue, a Principal of another type", principal,
                    Json(new JsonObject { ["Principal"] = Typed("account", "accountid", w.Account) }));
                var pick = Bound(sets.Items, items[3], QueueSchema.PickFromQueue);
                await Case("PickFromQueue", pick, PickBody(w.User, false));
                await Case("PickFromQueue bound to another entity set", Bound(sets.Queues, items[3], QueueSchema.PickFromQueue), PickBody(w.User, false));
                await Case("PickFromQueue, a SystemUser of another type", pick,
                    Json(new JsonObject { ["SystemUser"] = Typed("team", "systemuserid", w.User), ["RemoveQueueItem"] = false }));
                await Case("PickFromQueue, RemoveQueueItem missing", pick, Json(new JsonObject { ["SystemUser"] = Typed("systemuser", "systemuserid", w.User) }));
                await Case("PickFromQueue, a worker that does not exist", pick, PickBody(w.Missing(0), false));
                await Case("PickFromQueue, an item that does not exist", Bound(sets.Items, w.Missing(7), QueueSchema.PickFromQueue), PickBody(w.User, false));
                await Case("PickFromQueue without a key", $"{sets.Items}/{Ns}.{QueueSchema.PickFromQueue}", PickBody(w.User, false));
                await Case("PickFromQueue with a malformed key", $"{sets.Items}(f6c1)/{Ns}.{QueueSchema.PickFromQueue}", PickBody(w.User, false));
                await Case("PickFromQueue with a malformed body", pick, """{"SystemUser":""");
                await Case("PickFromQueue, an unknown parameter, SystemUser missing", pick, """{"Other":1,"RemoveQueueItem":false}""");
                await Case("PickFromQueue, SystemUser missing", pick, """{"RemoveQueueItem":false}""");
                await Case("PickFromQueue, an unknown parameter", pick,
                    Json(new JsonObject { ["Other"] = 1, ["SystemUser"] = Typed("systemuser", "systemuserid", w.User), ["RemoveQueueItem"] = false }));
                await Case("PickFromQueue, a SystemUser without @odata.type", pick,
                    Json(new JsonObject { ["SystemUser"] = Key("systemuserid", w.User), ["RemoveQueueItem"] = false }));
                await Case("ReleaseToQueue", Bound(sets.Items, items[5], QueueSchema.ReleaseToQueue), null);
                await Case("ReleaseToQueue, an item that does not exist", Bound(sets.Items, w.Missing(7), QueueSchema.ReleaseToQueue), null);
                await Case("ReleaseToQueue bound to another entity set", Bound(sets.Queues, items[5], QueueSchema.ReleaseToQueue), null);
                await Case("ReleaseToQueue without a key", $"{sets.Items}/{Ns}.{QueueSchema.ReleaseToQueue}", null);
                await Case("ReleaseToQueue with a malformed key", $"{sets.Items}(f6c1)/{Ns}.{QueueSchema.ReleaseToQueue}", null);
                await Case("ReleaseToQueue with a parameter", Bound(sets.Items, items[5], QueueSchema.ReleaseToQueue), """{"Other":1}""");
                Task Get(string label, string path) => Case(label, path, null, HttpMethod.Get);
                await Get("RetrieveUserQueues", UserQueues(w.User, "IncludePublic=false"));
                await Get("RetrieveUserQueues with a malformed key", $"{sets.Users}(f6c1)/{Ns}.{QueueSchema.RetrieveUserQueues}(IncludePublic=false)");
                await Get("RetrieveUserQueues bound to another entity set", $"{sets.Accounts}({w.User:D})/{Ns}.{QueueSchema.RetrieveUserQueues}(IncludePublic=false)");
                await Get("RetrieveUserQueues, IncludePublic repeated", UserQueues(w.User, "IncludePublic=false,IncludePublic=false"));
                await Get("RetrieveUserQueues, IncludePublic TRUE", UserQueues(w.User, "IncludePublic=TRUE"));
                await Get("RetrieveUserQueues, IncludePublic missing", UserQueues(w.User, ""));
                await Get("RetrieveUserQueues, an unknown parameter", UserQueues(w.User, "Other=1,IncludePublic=false"));
                await Get("RetrieveUserQueues, an alias without a value", UserQueues(w.User, "IncludePublic=@p"));
                await Get("RetrieveUserQueues, a user that does not exist", UserQueues(w.Missing(0), "IncludePublic=false"));

                var send = Bound(sets.Emails, w.Email(7), "SendEmail");
                await Case("SendEmail bound to another entity set", Bound(sets.Accounts, w.Email(7), "SendEmail"), """{"IssueSend":false}""");
                await Case("SendEmail without a key", $"{sets.Emails}/{Ns}.SendEmail", """{"IssueSend":false}""");
                await Case("SendEmail with a malformed key", $"{sets.Emails}(f6c1)/{Ns}.SendEmail", """{"IssueSend":false}""");
                await Case("SendEmail with a malformed body", send, """{"IssueSend":""");
                await Case("SendEmail, an unknown parameter, IssueSend missing", send, """{"Other":1}""");
                await Case("SendEmail, IssueSend missing", send, "{}");
                await Case("SendEmail, an unknown parameter", send, """{"Other":1,"IssueSend":false}""");
                await Case("SendEmail, IssueSend a string", send, """{"IssueSend":"false"}""");
                await Case("SendEmail, TrackingToken a number", send, """{"IssueSend":false,"TrackingToken":1}""");
                await Case("SendEmail, an email that does not exist", Bound(sets.Emails, w.Missing(8), "SendEmail"), """{"IssueSend":false}""");
                await Case("SendEmail", send, """{"IssueSend":false}""");
                await Case("SendEmail of an email already sent", send, """{"IssueSend":false}""");

                var execute = Bound(sets.Workflows, w.Realtime, "ExecuteWorkflow");
                await Case("ExecuteWorkflow bound to another entity set", Bound(sets.Accounts, w.Realtime, "ExecuteWorkflow"), Entity(w.Account));
                await Case("ExecuteWorkflow without a key", $"{sets.Workflows}/{Ns}.ExecuteWorkflow", Entity(w.Account));
                await Case("ExecuteWorkflow with a malformed key", $"{sets.Workflows}(f6c1)/{Ns}.ExecuteWorkflow", Entity(w.Account));
                await Case("ExecuteWorkflow with a malformed body", execute, """{"EntityId":""");
                await Case("ExecuteWorkflow, an unknown parameter, EntityId missing", execute, """{"Other":1}""");
                await Case("ExecuteWorkflow, EntityId missing", execute, "{}");
                await Case("ExecuteWorkflow, an unknown parameter", execute, Json(new JsonObject { ["Other"] = 1, ["EntityId"] = w.Account.ToString("D") }));
                await Case("ExecuteWorkflow, EntityId malformed", execute, """{"EntityId":"f6c1"}""");
                await Case("ExecuteWorkflow of a workflow not on demand", Bound(sets.Workflows, w.NotOnDemand, "ExecuteWorkflow"), Entity(w.Account));
                await Case("ExecuteWorkflow of a draft workflow", Bound(sets.Workflows, w.Draft, "ExecuteWorkflow"), Entity(w.Account));
                await Case("ExecuteWorkflow of a workflow that does not exist", Bound(sets.Workflows, w.Missing(9), "ExecuteWorkflow"), Entity(w.Account));
                await Case("ExecuteWorkflow on a record that does not exist", execute, Entity(w.Missing(2)));
                await Case("ExecuteWorkflow", execute, Entity(w.Account));
                await w.NameTeamsAsync();
                dump.Text.Append(await w.StoredAsync(0, 6, 7));
            }

            dump.Section("batch");
            const string Batch = "batch_f6c1", ChangeSet = "changeset_f6c1";
            static string Part(string method, string url, string? json, string contentId) =>
                "Content-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n" + $"Content-ID: {contentId}\r\n\r\n"
                + (json is null ? $"{method} {url} HTTP/1.1\r\n\r\n" : $"{method} {url} HTTP/1.1\r\nContent-Type: application/json; type=entry\r\n\r\n{json}\r\n");
            static string BatchOf(params string[] parts) =>
                $"--{Batch}\r\nContent-Type: multipart/mixed; boundary={ChangeSet}\r\n\r\n"
                + string.Concat(parts.Select(p => $"--{ChangeSet}\r\n" + p)) + $"--{ChangeSet}--\r\n--{Batch}--\r\n";
            static string Outside(string part) => $"--{Batch}\r\n" + part + $"--{Batch}--\r\n";
            var batchType = $"multipart/mixed; boundary=\"{Batch}\"";
            var failing = Part("POST", Api + sets.Accounts, Json(new JsonObject { ["accountid"] = w.Missing(9).ToString("D"), ["numberofemployees"] = "x" }), "2");
            async Task<List<(string Label, string Method, string Path, string? Body)>> ChangeSetCasesAsync()
            {
                await w.ResetAsync();
                await w.RedraftAsync(10, "batch");
                var item1 = await w.ItemAsync(w.Email(1), w.Queue1, "queue item of email 1");
                var item2 = await w.ItemAsync(w.Email(2), w.Queue1, "queue item of email 2");
                var item3 = await w.ItemAsync(w.Email(3), w.Queue1, "queue item of email 3");
                var item4 = await w.ItemAsync(w.Email(4), w.Queue1, "queue item of email 4");
                await kit.Admin.ExecuteAsync(new PickFromQueueRequest { QueueItemId = item4, WorkerId = w.User, RemoveQueueItem = false });
                await kit.Admin.ExecuteAsync(new AddUserToRecordTeamRequest { Record = new EntityReference("account", w.Account), SystemUserId = w.Member, TeamTemplateId = w.Template });
                await TestSql.ExecAsync(kit.ConnectionString, """
                    INSERT INTO data.roleprivileges (roleprivilegesid, roleid, privilegeid, privilegedepthmask, createdon, modifiedon, statecode, statuscode)
                    VALUES (NEWID(), @role, @privilege, 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)
                    """, ("@role", w.Role), ("@privilege", PrivilegeNames.IdOf("prvWriteAccount")));
                kit.Cache.Invalidate();
                await w.NameTeamsAsync();
                return
                [
                    ("AddUserToRecordTeam", "POST", Bound(sets.Users, w.User, "AddUserToRecordTeam"), TeamBody(w)),
                    ("RemoveUserFromRecordTeam", "POST", Bound(sets.Users, w.Member, "RemoveUserFromRecordTeam"), TeamBody(w)),
                    ("AddPrivilegesRole", "POST", Bound(sets.Roles, w.Role, "AddPrivilegesRole"), PrivilegesBody(readAccount, "Local")),
                    ("RemovePrivilegeRole", "POST", Bound(sets.Roles, w.Role, "RemovePrivilegeRole"), PrivilegeBody(PrivilegeNames.IdOf("prvWriteAccount"))),
                    ("AddToQueue", "POST", Bound(sets.Queues, w.Queue2, QueueSchema.AddToQueue), TargetBody(w.Email(0))),
                    ("RemoveFromQueue", "POST", Bound(sets.Items, item1, QueueSchema.RemoveFromQueue), null),
                    ("RouteTo", "POST", QueueSchema.RouteTo, Json(new JsonObject { ["Target"] = Typed("queue", "queueid", w.Queue2), ["QueueItem"] = Key("queueitemid", item2) })),
                    ("AddPrincipalToQueue", "POST", Bound(sets.Queues, w.Queue2, QueueSchema.AddPrincipalToQueue),
                        Json(new JsonObject { ["Principal"] = Typed("systemuser", "systemuserid", w.User) })),
                    ("PickFromQueue", "POST", Bound(sets.Items, item3, QueueSchema.PickFromQueue), PickBody(w.User, false)),
                    ("ReleaseToQueue", "POST", Bound(sets.Items, item4, QueueSchema.ReleaseToQueue), null),
                    ("SendEmail", "POST", Bound(sets.Emails, w.Email(5), "SendEmail"), """{"IssueSend":false}"""),
                    ("ExecuteWorkflow", "POST", Bound(sets.Workflows, w.Realtime, "ExecuteWorkflow"), Entity(w.Account)),
                    ("RetrieveUserQueues", "GET", UserQueues(w.User, "IncludePublic=false"), null),
                ];
            }
            foreach (var index in Enumerable.Range(0, Messages.Length))
            {
                var (label, method, path, body) = (await ChangeSetCasesAsync())[index];
                await dump.CaseAsync($"a change set: {label}, then a POST with an invalid value", HttpMethod.Post, "$batch",
                    BatchOf(Part(method, Api + path, body, "1"), failing), contentType: batchType);
                dump.Text.Append(await w.StoredAsync(0, 5));
                (label, method, path, body) = (await ChangeSetCasesAsync())[index];
                await dump.CaseAsync($"a change set: {label} alone", HttpMethod.Post, "$batch", BatchOf(Part(method, Api + path, body, "1")), contentType: batchType);
                dump.Text.Append(await w.StoredAsync(0, 5));
            }
            await kit.Admin.CreateAsync(new Entity(Sensor, w.ElasticRow) { ["new_name"] = "f6c1 elastic row" });
            await dump.CaseAsync("a change set: AddToQueue of a row of an elastic table", HttpMethod.Post, "$batch",
                BatchOf(Part("POST", Api + Bound(sets.Queues, w.Queue2, QueueSchema.AddToQueue), Json(new JsonObject { ["Target"] = Typed(Sensor, SensorId, w.ElasticRow) }), "1")),
                contentType: batchType);
            dump.Text.Append(await w.StoredAsync());
            foreach (var index in new[] { 10, 11, 12 })
            {
                var (label, method, path, body) = (await ChangeSetCasesAsync())[index];
                await dump.CaseAsync($"a batch request outside a change set: {label}", HttpMethod.Post, "$batch",
                    Outside(Part(method, Api + path, body, "1")), contentType: batchType);
                dump.Text.Append(await w.StoredAsync(5));
            }

            dump.Section("organization service");
            await w.ResetAsync();
            await w.RedraftAsync(0, "service");
            await w.EmailAsync(38, "f6c1 service email 38");
            await w.EmailAsync(39, "f6c1 service email 39");
            var item = await w.ItemAsync(w.Email(38), w.Queue1, "queue item of email 38");
            dump.Text.Append("=== under the migration lock ===\n");
            var migrationLock = new MigrationLock();
            migrationLock.Set(run);
            var locked = LockedService(kit, migrationLock);
            var requests = SdkRequests(w, item).ToList();
            foreach (var (label, make) in requests.Where(r => r.Label is "AddToQueue" or "RetrieveUserQueues"))
                dump.Text.Append(label).Append(": ").Append(await OutcomeAsync(locked, make())).Append('\n');
            dump.Text.Append(await w.StoredAsync(38, 39));
            dump.Text.Append("=== in a change set ===\n");
            var (inSet, changeSet) = TestServices.NewOrganizationServiceInChangeSet(kit.Services, fx.AdminObjectId);
            try
            {
                await changeSet.BeginAsync(CancellationToken.None);
                foreach (var (label, make) in requests)
                    dump.Text.Append(label).Append(": ").Append(await OutcomeAsync(inSet, make())).Append('\n');
                dump.Text.Append("AddToQueue of a row of an elastic table: ").Append(await OutcomeAsync(inSet,
                    new AddToQueueRequest { DestinationQueueId = w.Queue2, Target = new EntityReference(Sensor, w.ElasticRow) })).Append('\n');
            }
            finally
            {
                await changeSet.DisposeAsync();
            }
            dump.Text.Append("after the change set, not committed:\n").Append(await w.StoredAsync(38, 39));
        }
        finally
        {
            await CleanAsync();
        }
        CoreDump.AssertGolden("faults.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Faults_are_todays));
    }

    // ==== Answers_are_todays =======================================================================================================

    /// <summary>
    /// <c>answers.txt</c>: <c>AccessTeamId</c> (a new team, the same team again, RemoveUserFromRecordTeam, a record with
    /// no team), <c>QueueItemId</c> (a new item, the same item moved), <c>Subject</c> (set and null), <c>Id</c> (a job and the empty id),
    /// the 204 of the actions that answer no content, and RetrieveUserQueues' rows: the private queues of a user, as the administrator
    /// with <c>Prefer: odata.include-annotations="*"</c> (a null column, no formatted value), the member's own public and private queues,
    /// and with <c>description</c> secured (in memory) as the member, who cannot read it, and as the administrator.
    /// </summary>
    [Fact]
    public async Task Answers_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var w = new World(kit, 400);
        var jobsAtStart = await JobIdsAsync(kit);
        Task CleanAsync() => StepsAsync(() => w.ForgetAsync(), () => ForgetJobsAsync(kit, jobsAtStart));
        await CleanAsync();
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        try
        {
            w.Name();
            await w.ArrangeAsync();
            var sets = new Sets(kit);
            var readAccount = PrivilegeNames.IdOf("prvReadAccount");
            await w.RedraftAsync(10, "answer");
            await w.EmailAsync(10, null);
            async Task Case(string label, string path, string? body, HttpMethod? method = null, (string, string)[]? headers = null,
                Guid? objectId = null, string? caller = null, params int[] emails)
            {
                var (_, answer) = await dump.CaseAsync(label, method ?? HttpMethod.Post, path, body, headers, objectId: objectId, caller: caller);
                NameJob(kit, answer);
                await w.NameTeamsAsync();
                dump.Text.Append(await w.StoredAsync(emails));
            }

            dump.Section("AccessTeamId");
            await Case("AddUserToRecordTeam: a new team", Bound(sets.Users, w.User, "AddUserToRecordTeam"), TeamBody(w));
            await Case("AddUserToRecordTeam: the same team again", Bound(sets.Users, w.User, "AddUserToRecordTeam"), TeamBody(w));
            await Case("RemoveUserFromRecordTeam", Bound(sets.Users, w.User, "RemoveUserFromRecordTeam"), TeamBody(w));
            await Case("RemoveUserFromRecordTeam: a record with no team", Bound(sets.Users, w.User, "RemoveUserFromRecordTeam"), Json(new JsonObject
            {
                ["Record"] = Typed("account", "accountid", w.Account2), ["TeamTemplate"] = Key("teamtemplateid", w.Template),
            }));

            dump.Section("QueueItemId");
            await Case("AddToQueue: a new item", Bound(sets.Queues, w.Queue1, QueueSchema.AddToQueue), TargetBody(w.Email(0)));
            await w.ItemOfAsync(w.Email(0), "queue item of email 0");
            await Case("AddToQueue: the item moved", Bound(sets.Queues, w.Queue2, QueueSchema.AddToQueue), TargetBody(w.Email(0)));

            dump.Section("Subject");
            await Case("SendEmail: a subject", Bound(sets.Emails, w.Email(1), "SendEmail"), """{"IssueSend":false}""", emails: [1]);
            await Case("SendEmail: no subject", Bound(sets.Emails, w.Email(10), "SendEmail"), """{"IssueSend":false}""", emails: [10]);

            dump.Section("Id");
            await Case("ExecuteWorkflow: a background workflow", Bound(sets.Workflows, w.Background, "ExecuteWorkflow"),
                Json(new JsonObject { ["EntityId"] = w.Account.ToString("D") }));
            await Case("ExecuteWorkflow: a real-time workflow", Bound(sets.Workflows, w.Realtime, "ExecuteWorkflow"),
                Json(new JsonObject { ["EntityId"] = w.Account.ToString("D") }));

            dump.Section("no content");
            await w.ResetAsync();
            var item2 = await w.ItemAsync(w.Email(2), w.Queue1, "queue item of email 2");
            var item3 = await w.ItemAsync(w.Email(3), w.Queue1, "queue item of email 3");
            var item4 = await w.ItemAsync(w.Email(4), w.Queue1, "queue item of email 4");
            await Case("AddPrivilegesRole", Bound(sets.Roles, w.Role, "AddPrivilegesRole"), PrivilegesBody(readAccount, 2));
            await Case("RemovePrivilegeRole", Bound(sets.Roles, w.Role, "RemovePrivilegeRole"), PrivilegeBody(readAccount));
            await Case("RemoveFromQueue", Bound(sets.Items, item2, QueueSchema.RemoveFromQueue), null);
            await Case("RouteTo", QueueSchema.RouteTo, Json(new JsonObject { ["Target"] = Typed("queue", "queueid", w.Queue2), ["QueueItem"] = Key("queueitemid", item3) }));
            await Case("AddPrincipalToQueue", Bound(sets.Queues, w.Queue2, QueueSchema.AddPrincipalToQueue),
                Json(new JsonObject { ["Principal"] = Typed("systemuser", "systemuserid", w.User) }));
            await Case("PickFromQueue", Bound(sets.Items, item4, QueueSchema.PickFromQueue), PickBody(w.User, false));
            await Case("ReleaseToQueue", Bound(sets.Items, item4, QueueSchema.ReleaseToQueue), null);

            dump.Section("RetrieveUserQueues");
            await w.ResetAsync();
            foreach (var queue in new[] { w.Queue1, w.Queue2 })
                await kit.Admin.ExecuteAsync(new AddPrincipalToQueueRequest { QueueId = queue, Principal = new Entity("systemuser", w.User) });
            await kit.Admin.ExecuteAsync(new AddPrincipalToQueueRequest { QueueId = w.MemberPrivateQueue, Principal = new Entity("systemuser", w.Member) });
            foreach (var queue in new[] { w.Queue2, w.MemberPublicQueue, w.MemberPrivateQueue })
                await kit.Admin.UpdateAsync(new Entity("queue", queue) { ["description"] = "f6c1 description" });
            (string, string)[] annotations = [("Prefer", "odata.include-annotations=\"*\"")];
            await Case("the private queues of the user, as the administrator", UserQueues(w.User, "IncludePublic=false"), null, HttpMethod.Get, annotations);
            dump.Written = OnlyQueues(w.Queues);
            await Case("the member's own queues with the public ones, as the member", UserQueues(w.Member, "IncludePublic=true"), null, HttpMethod.Get, annotations,
                w.MemberOid, "the member");
            InMemoryMetadata.ChangeColumn(kit.Store, QueueSchema.Queue, "description", c => c.IsSecured = true);
            kit.Cache.Invalidate();
            try
            {
                await Case("description secured: the member's own queues, as the member", UserQueues(w.Member, "IncludePublic=true"), null, HttpMethod.Get,
                    null, w.MemberOid, "the member");
                dump.Written = null;
                await Case("description secured: the member's own queues, as the administrator", UserQueues(w.Member, "IncludePublic=false"), null, HttpMethod.Get);
            }
            finally
            {
                dump.Written = null;
                InMemoryMetadata.ChangeColumn(kit.Store, QueueSchema.Queue, "description", c => c.IsSecured = false);
                kit.Cache.Invalidate();
            }
        }
        finally
        {
            await CleanAsync();
        }
        CoreDump.AssertGolden("answers.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Answers_are_todays));
    }

    // ==== the operations on the door (Tasks 3 and 4) ===============================================================================

    /// <summary>The route classes on the model door, with the names of their <c>DoorMessage</c> enum.</summary>
    private static readonly (Type Route, string[] Messages)[] DoorRoutes =
    [
        (typeof(Xrmd.WebApi.RecordTeamActions), ["AddUserToRecordTeam", "RemoveUserFromRecordTeam"]),
        (typeof(Xrmd.WebApi.RolePrivilegeActions), ["AddPrivilegesRole", "RemovePrivilegeRole"]),
        (typeof(Xrmd.WebApi.EmailActions), ["SendEmail"]),
        (typeof(Xrmd.WebApi.ExecuteWorkflowAction), ["ExecuteWorkflow"]),
        (typeof(Xrmd.WebApi.QueueActions),
            ["AddToQueue", "RemoveFromQueue", "RouteTo", "AddPrincipalToQueue", "PickFromQueue", "ReleaseToQueue", "RetrieveUserQueues"]),
    ];

    /// <summary>
    /// The route classes, their nested types and the types the compiler made for them (the async members' state machines, the
    /// lambdas' closures) name no SDK type in any member's signature, field, property, event or local variable, by the walk of
    /// <see cref="WebApiBulkProbeTests.Bulk_routes_name_no_sdk_type"/>.
    /// </summary>
    [Fact]
    public void Action_routes_name_no_sdk_type()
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
        foreach (var (route, _) in DoorRoutes)
        {
            var types = Nested(route).ToList();
            types.Should().Contain(t => t.Name.Contains("d__", StringComparison.Ordinal), "the async members' state machines of {0} are walked too", route.Name);
            foreach (var type in types)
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
        members.Should().BeGreaterThanOrEqualTo(ActionMembersFloor, "every member of the action routes is walked");
        found.Distinct().Should().BeEmpty("the action routes run on the model door and the model values");
    }

    /// <summary>The number of members <see cref="Action_routes_name_no_sdk_type"/> walks, as measured when the routes moved to the door.</summary>
    private const int ActionMembersFloor = 362;

    /// <summary>
    /// The names of each route class's <c>DoorMessage</c>, the only names its <c>DoorRequest</c> gives a model request (see
    /// <c>WebApiActionModelTests.Action_routes_build_only_door_requests</c>), are the class's messages, each one a name the organization
    /// service's model door takes: a request of that name with no parameter is taken past the door's name filter, so it is never
    /// answered with the door's <see cref="NotSupportedException"/> (as <c>OrganizationActionDoorTests.Action_names_pass_the_door_filter</c>
    /// checks the thirteen names).
    /// </summary>
    [Fact]
    public async Task Action_routes_send_only_door_messages()
    {
        var service = TestServices.NewOrganizationService(fx.App.Services, fx.AdminObjectId);
        foreach (var (route, messages) in DoorRoutes)
        {
            var enumType = route.GetNestedType("DoorMessage", System.Reflection.BindingFlags.NonPublic);
            enumType.Should().NotBeNull("{0} names its door messages in one enum", route.Name);
            enumType!.IsEnum.Should().BeTrue();
            var names = Enum.GetNames(enumType);
            names.Should().BeEquivalentTo(messages, "{0} sends these through ExecuteAsync(Request)", route.Name);
            foreach (var name in names)
            {
                Exception? fault = null;
                try
                {
                    await service.ExecuteAsync(new Xrmd.Model.Messages.Request { Name = name });
                }
                catch (Exception ex)
                {
                    fault = ex;
                }
                (fault is NotSupportedException).Should().BeFalse("the door takes '{0}' (answered {1})", name, fault?.GetType().Name ?? "no fault");
                fault.Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>("'{0}' with no parameter is refused, never written", name)
                    .Which.ErrorCode.Should().Be(Xrmd.Core.Errors.ErrorCodes.InvalidArgument, "'{0}' with no parameter is a 400 invalid argument", name);
            }
        }
    }
}
