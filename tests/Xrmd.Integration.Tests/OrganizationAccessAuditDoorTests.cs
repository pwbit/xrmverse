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
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;
using Probe = Xrmd.Integration.Tests.WebApiAccessAuditProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c4a: the organization service's model door (<see cref="OrganizationService.ExecuteAsync(ModelRequest, CancellationToken)"/>)
/// takes the five audit messages (RetrieveAuditDetails, RetrieveRecordChangeHistory, RetrieveAttributeChangeHistory,
/// DeleteRecordChangeHistory, DeleteAuditData), the two access reads (RetrievePrincipalAccess, RetrieveSharedPrincipalsAndAccess) and the
/// three share messages (GrantAccess, ModifyAccess, RevokeAccess), names compared ordinal, and answers as
/// <c>ExecuteAsync(OrganizationRequest)</c> answers the request the Web API's routes send today. Each case runs twice, once through the SDK
/// member and once through the door with the model twin of a fresh copy of the same request
/// (<see cref="SdkMessages.ToModel(OrganizationRequest)"/>); both runs must write the same text: the answer (the SDK answer read into the
/// model) or the fault, the request after the call (the SDK caller's request read into the model, the door's model request), the
/// <c>ContextDumpPlugin</c> dumps, the webhook bodies, the queued jobs, the share rows and the audit rows left. The service is the host's,
/// taken from a request scope of the caller; under the migration lock it is one of the test's own with a test-owned
/// <see cref="MigrationLock"/>. The world (the principals, the members, the webhook endpoint and the migration run; ids 3000 to 3049) is
/// shared by both runs. Every row a case uses is made fresh for each run and removed after it (case n of the SDK member's run takes its
/// ids from 3050 + 6 n, of the door's from 5050 + 6 n), each id named by its role, so the two runs compare equal when they behave alike
/// (S.2f6c4a, Decision 3).
/// </summary>
[Collection("xrmd")]
public sealed class OrganizationAccessAuditDoorTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Audited = Probe.Audited, Shared = Probe.Shared;

    /// <summary>The ids of a run of one case: <c>Span</c> ids from the lane's start plus <c>Span</c> times the case's rank.</summary>
    private const int Span = 6, SdkLane = 3050, DoorLane = 5050, Cases = (4999 - SdkLane + 1) / Span;

    /// <summary>The ten names the door takes for these operations (S.2f6c4a, Decision 3).</summary>
    private static readonly string[] Names =
    [
        "RetrieveAuditDetails", "RetrieveRecordChangeHistory", "RetrieveAttributeChangeHistory", "DeleteRecordChangeHistory", "DeleteAuditData",
        "RetrievePrincipalAccess", "RetrieveSharedPrincipalsAndAccess", "GrantAccess", "ModifyAccess", "RevokeAccess",
    ];

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    private string Normalize(CoreScenarioKit kit, string text) => new Probe(fx, output).Normalize(kit, text);

    // ==== the cases ==================================================================================================================

    /// <summary>
    /// The state of one run of a case: its own range of fixed ids (<see cref="Probe.World"/>, removed after the run) and the rows and audit
    /// rows its arrangement made, each audit row stamped and named by the write that made it (<see cref="AuditReadProbeTests.Stamper"/>).
    /// </summary>
    private sealed class Run(CoreScenarioKit kit, Probe.World world)
    {
        private Guid? _row, _shared, _role, _quarters, _missing;
        private AuditReadProbeTests.Stamper? _stamper;

        public Probe.World World => world;

        public Guid? RowOrNull => _row;

        public Guid? QuartersOrNull => _quarters;

        public Guid Row => _row ?? throw new InvalidOperationException("The case did not arrange its row.");

        public Guid SharedRow => _shared ?? throw new InvalidOperationException("The case did not arrange its shared row.");

        public Guid Role => _role ?? throw new InvalidOperationException("The case did not arrange its role.");

        public Guid Quarters => _quarters ?? throw new InvalidOperationException("The case did not arrange its 2002 record.");

        /// <summary>An id of no row.</summary>
        public Guid Missing => _missing ??= world.Take("missing row");

        public EntityReference Target => new(Audited, Row);

        /// <summary>The audit row the arrangement's write <paramref name="name"/> made.</summary>
        public Guid Audit(string name) => (_stamper ?? throw new InvalidOperationException("The case did not arrange audit rows.")).ByName[name];

        private AuditReadProbeTests.Stamper Stamper => _stamper ??= new AuditReadProbeTests.Stamper(kit, Watched);

        private IEnumerable<Guid> Watched()
        {
            if (_row is { } row) yield return row;
            if (_role is { } role) yield return role;
        }

        public Task StepAsync(Func<Task> write, string name) => Stamper.StepAsync(write, name);

        /// <summary>A row of <see cref="Audited"/>, its create stamped as <c>create</c>.</summary>
        public Task RowAsync() => Stamper.StepAsync(async () => _row = await world.AuditedAsync("row"), "create");

        public async Task SharedAsync() => _shared = await world.SharedAsync("shared row");

        public async Task RoleAsync() => _role = await world.RoleAsync("role", "f6c4 door role");

        /// <summary>A record with one audit row in each quarter of 2002 (<see cref="Probe.Quarters2002Async"/>).</summary>
        public Task QuartersAsync()
        {
            _quarters = world.Take("2002 record");
            return Probe.Quarters2002Async(kit, world, _quarters.Value, "run");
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
    /// A case: the SDK request as the route builds it, whether the SDK run is expected to fault (null when the two runs are only
    /// compared), the arrangement and the caller.
    /// </summary>
    private sealed record Case(string Name, Func<Run, OrganizationRequest> Sdk, bool? Faults, Func<Run, Task>? Arrange = null, Who Who = Who.Admin);

    /// <summary>The shared world: the fixed ids, the principals, the members, the webhook endpoint and the migration run.</summary>
    private sealed class World(Probe.World ids, Guid user, Guid team, Guid memberOid, Guid otherOid, Guid endpoint, Guid lockRun)
    {
        private int _cases;

        public Probe.World Ids => ids;

        public EntityReference User => new("systemuser", user);

        public EntityReference Team => new("team", team);

        public Guid MemberOid => memberOid;

        public Guid OtherOid => otherOid;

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
    /// One run of a case: the case's arrangement in the run's own range of ids, then the call and the answer or the fault, the request
    /// after the call, the dumps, the webhook bodies, the queued jobs, the share rows of the run's row and the audit rows left, normalised.
    /// The dumps, jobs, rows, audit rows and principals the run made are removed after it.
    /// </summary>
    private async Task<string> RunAsync(CoreScenarioKit kit, World w, int rank, Case c, bool door, WebhookDeliveryTests.Receiver? receiver)
    {
        var arranged = await DumpIdsAsync(kit);
        var jobsArranged = await JobIdsAsync(kit);
        var first = (door ? DoorLane : SdkLane) + rank * Span;
        var run = new Run(kit, new Probe.World(kit, first, first + Span - 1));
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
            async Task<ModelResponse> CallAsync(OrganizationService service)
            {
                if (door) return await service.ExecuteAsync(modelRequest!);
                return (await service.ExecuteAsync(sdkRequest!)).ToModel();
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
            // A role privilege entry's grant has no name: the SDK answer read into the model gives the empty string of the SDK type's
            // constructor, the door's model answer null. No route or tool writes the name (S.2f6c4a, Decisions 3 and 7), so both read as null.
            if (answer is not null)
                text.Append(EmptyPrivilegeName.Replace(CoreDump.ValueText("answer", answer, fixedDates: true), "${indent}PrivilegeName: null"));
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
            text.Append(await WebApiBulkProbeTests.OrderedJobsAsync(kit, jobsBefore));
            if (run.RowOrNull is { } row)
            {
                text.Append(await Probe.SharesAsync(kit, row));
                text.Append("  audit rows of the row: ").Append(I(await TestSql.CountAsync(kit.ConnectionString,
                    "SELECT COUNT(*) FROM data.audit WHERE objectid = @id", ("@id", row)))).Append('\n');
            }
            if (run.QuartersOrNull is { } quarters) text.Append(await AuditReadProbeTests.RowsLeftAsync(kit, [quarters]));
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
        Who.NonMember => NonMember,
        _ => fx.AdminObjectId,
    };

    /// <summary>A whole line <c>PrivilegeName: String:""</c> of the answer's text, its indentation kept (S.2f6c4a, Decisions 3 and 7).</summary>
    private static readonly System.Text.RegularExpressions.Regex EmptyPrivilegeName =
        new(@"(?m)^(?<indent>[ ]+)PrivilegeName: String:""""$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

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

    private static PrincipalAccess Mask(AccessRights rights, EntityReference who) => new() { Principal = who, AccessMask = rights };

    private static OrganizationRequest Grant(Run r, AccessRights rights, EntityReference who) =>
        new GrantAccessRequest { Target = r.Target, PrincipalAccess = Mask(rights, who) };

    private static OrganizationRequest Modify(Run r, AccessRights rights, EntityReference who) =>
        new ModifyAccessRequest { Target = r.Target, PrincipalAccess = Mask(rights, who) };

    private static OrganizationRequest Revoke(Run r, EntityReference who) => new RevokeAccessRequest { Target = r.Target, Revokee = who };

    private static OrganizationRequest RecordHistory(EntityReference target, PagingInfo? paging = null) => paging is null
        ? Plain("RetrieveRecordChangeHistory", ("Target", target))
        : Plain("RetrieveRecordChangeHistory", ("Target", target), ("PagingInfo", paging));

    private static OrganizationRequest ColumnHistory(EntityReference target, string column, PagingInfo? paging = null) => paging is null
        ? Plain("RetrieveAttributeChangeHistory", ("Target", target), ("AttributeLogicalName", column))
        : Plain("RetrieveAttributeChangeHistory", ("Target", target), ("AttributeLogicalName", column), ("PagingInfo", paging));

    private static PagingInfo Page(int number, int count, string? cookie = null) =>
        new() { PageNumber = number, Count = count, ReturnTotalRecordCount = true, PagingCookie = cookie };

    private static readonly DateTime EndOfFirstQuarter = new(2002, 3, 31, 0, 0, 0, DateTimeKind.Utc);

    // ==== Door_answers_like_the_sdk_edge_for_access_and_audit =====================================================================

    /// <summary>
    /// S.2f6c4a, Decisions 2 to 4. Section <c>contexts</c>: <c>ContextDumpPlugin</c> at 10, 20 and 40 (rank 1), a webhook step at 40
    /// (rank 3) and an asynchronous step at 40 (rank 5) on GrantAccess, ModifyAccess and RevokeAccess, and a dump (rank 2) and a webhook
    /// (rank 4) at 40 of each with the table <c>new_f6c4audited</c>; as the administrator, GrantAccess and ModifyAccess on a user and on a
    /// team with a single right, several rights, <c>None</c> and <c>CreateAccess</c>, RevokeAccess with and without a share. Section
    /// <c>faults</c> (the steps of <c>contexts</c> still registered): as each caller of the arrangement (the administrator, a member with the
    /// privileges, one without them and the non-member), each of the ten messages and the calls that differ from them by one (a parameter
    /// missing or of another type, an unknown audit id, an unknown table, a row that does not exist, a principal of another table, a mask
    /// the share messages refuse, a page past the limit); then each of the ten in an open change set and while the organization is locked
    /// for a migration, as the administrator. Section <c>answers</c>: as the administrator and as the member, RetrieveAuditDetails of each
    /// kind of audit row, both histories (paged, a column of each kind, a role), the two deletes, RetrievePrincipalAccess and
    /// RetrieveSharedPrincipalsAndAccess with no share, user shares and team shares.
    /// </summary>
    [Fact]
    public async Task Door_answers_like_the_sdk_edge_for_access_and_audit()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await Probe.StartAsync(fx);
        var ids = new Probe.World(kit, 3000, 3049);
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        var endpoint = ids.Take("endpoint");
        await StepsAsync(new Probe.World(kit, 3000, 6999).ForgetRangeAsync, () => ForgetEndpointAsync(kit, endpoint));
        var dumpsAtStart = await DumpIdsAsync(kit);
        var jobsAtStart = await JobIdsAsync(kit);
        var differences = new StringBuilder();
        try
        {
            await Probe.AuditedAsync(kit, async () =>
            {
                var (user, _) = await ids.UserAsync("user", "f6c4 door user", Probe.TablePrivileges(DepthMask.Basic));
                var team = await ids.TeamAsync("team", "f6c4 door team", Probe.TablePrivileges(DepthMask.Basic));
                var (_, memberOid) = await ids.UserAsync("member", "f6c4 door member",
                    [.. Probe.TablePrivileges(DepthMask.Global), .. PrivilegeNames.Audit.Select(p => (p, DepthMask.Global))]);
                var memberRole = ids.Roles[^1];
                var (_, otherOid) = await ids.UserAsync("member without the privileges", "f6c4 door other", ("prvRead" + Audited, DepthMask.Basic));
                var otherRole = ids.Roles[^1];
                // The dump step writes its log as the caller: both members may create and read pb_pipe2log.
                foreach (var role in new[] { memberRole, otherRole })
                    foreach (var privilege in new[] { "prvCreatepb_Pipe2Log", "prvReadpb_Pipe2Log" })
                        await TestSql.ExecAsync(kit.ConnectionString, """
                            INSERT INTO data.roleprivileges (roleprivilegesid, roleid, privilegeid, privilegedepthmask, createdon, modifiedon, statecode, statuscode)
                            VALUES (NEWID(), @role, @privilege, @depth, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)
                            """, ("@role", role), ("@privilege", PrivilegeNames.IdOf(privilege)), ("@depth", (int)DepthMask.Global));
                kit.Cache.Invalidate();
                var w = new World(ids, user, team, memberOid, otherOid, endpoint, ids.Take("migration run"));

                // ---- the arrangements (as the administrator) ---------------------------------------------------------------------
                static Task WithRow(Run r) => r.RowAsync();
                static Task WithQuarters(Run r) => r.QuartersAsync();
                Func<Run, Task> WithShare(AccessRights rights, params EntityReference[] principals) => async r =>
                {
                    await r.RowAsync();
                    foreach (var principal in principals) await kit.Admin.ExecuteAsync(Grant(r, rights, principal));
                };
                async Task WithHistory(Run r)
                {
                    await r.RowAsync();
                    await r.SharedAsync();
                    await r.RoleAsync();
                    await r.StepAsync(() => kit.Admin.UpdateAsync(new Entity(Audited, r.Row)
                    {
                        ["new_text"] = "f6c4 two", ["new_whole"] = -8, ["new_choice"] = new OptionSetValue(Probe.ChoiceB),
                        ["new_choices"] = new OptionSetValueCollection([new OptionSetValue(Probe.ChoiceC), new OptionSetValue(Probe.ChoiceA)]),
                        ["new_money"] = new Money(0.5m), [Probe.Lookup] = new EntityReference(Shared, r.SharedRow),
                    }), "update");
                    await r.StepAsync(() => kit.Admin.ExecuteAsync(new AssociateRequest
                    {
                        Target = r.Target, Relationship = new Relationship(Probe.Many), RelatedEntities = [new EntityReference(Shared, r.SharedRow)],
                    }), "associate");
                    await r.StepAsync(() => kit.Admin.ExecuteAsync(new DisassociateRequest
                    {
                        Target = r.Target, Relationship = new Relationship(Probe.Many), RelatedEntities = [new EntityReference(Shared, r.SharedRow)],
                    }), "disassociate");
                    await r.StepAsync(() => kit.Admin.ExecuteAsync(Grant(r, AccessRights.ReadAccess, w.Team)), "share");
                    await r.StepAsync(() => kit.Admin.ExecuteAsync(Modify(r, AccessRights.ReadAccess | AccessRights.WriteAccess, w.Team)), "share change");
                    await r.StepAsync(() => kit.Admin.ExecuteAsync(new AddPrivilegesRoleRequest
                    {
                        RoleId = r.Role,
                        Privileges =
                        [
                            new RolePrivilege { PrivilegeName = "prvRead" + Shared, Depth = PrivilegeDepth.Basic },
                            new RolePrivilege { PrivilegeName = "prvWrite" + Shared, Depth = PrivilegeDepth.Local },
                            new RolePrivilege { PrivilegeName = "prvCreate" + Shared, Depth = PrivilegeDepth.Deep },
                            new RolePrivilege { PrivilegeName = "prvDelete" + Shared, Depth = PrivilegeDepth.Global },
                        ],
                    }), "role privileges added");
                    await r.StepAsync(() => kit.Admin.ExecuteAsync(new RemovePrivilegeRoleRequest
                        { RoleId = r.Role, PrivilegeId = PrivilegeNames.IdOf("prvRead" + Shared) }), "role privilege removed");
                }
                foreach (var privilege in new[] { "Read", "Write", "Create", "Delete" }.Select(v => "prv" + v + Shared))
                    kit.Name(PrivilegeNames.IdOf(privilege), privilege);

                // ---- contexts ----------------------------------------------------------------------------------------------------
                var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
                var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, Probe.DumpType);
                types.Add(dumpType);
                options.WebhookAllowAnyPort = true;
                await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, endpoint)
                {
                    ["name"] = "f6c4 door hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                    ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6c4-d00r",
                });
                foreach (var message in Probe.ShareMessages)
                {
                    foreach (var stage in new[] { 10, 20, 40 })
                        steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, stage, rank: 1, config: TestEntities.PipeLog2));
                    steps.Add(await WebApiActionProbeTests.WebhookStepAsync(kit, endpoint, message, 3));
                    steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, 40, mode: 1, rank: 5, config: TestEntities.PipeLog2));
                    kit.Name(SdkMessageCatalog.FilterId(message, Audited), $"sdkmessagefilter {message} of {Audited}");
                    steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, Audited, 40, rank: 2, config: TestEntities.PipeLog2));
                    steps.Add(await WebApiBulkProbeTests.WebhookStepAsync(kit, endpoint, message, Audited, 4));
                }
                kit.Services.GetRequiredService<StepRegistry>().Invalidate();
                var contexts = new List<Case>();
                foreach (var (action, build) in new (string, Func<Run, AccessRights, EntityReference, OrganizationRequest>)[] { ("GrantAccess", Grant), ("ModifyAccess", Modify) })
                {
                    // ModifyAccess changes a share the arrangement grants first.
                    Func<Run, Task> Arranged(EntityReference who) => action == "GrantAccess" ? WithRow : WithShare(AccessRights.ReadAccess, who);
                    contexts.AddRange([
                        new($"{action}, a user, a single right", r => build(r, AccessRights.ReadAccess, w.User), null, Arranged(w.User)),
                        new($"{action}, a user, several rights", r => build(r, AccessRights.ReadAccess | AccessRights.WriteAccess | AccessRights.ShareAccess, w.User),
                            null, Arranged(w.User)),
                        new($"{action}, a user, None", r => build(r, AccessRights.None, w.User), null, Arranged(w.User)),
                        new($"{action}, a user, CreateAccess", r => build(r, AccessRights.CreateAccess, w.User), null, Arranged(w.User)),
                        new($"{action}, a team, a single right", r => build(r, AccessRights.AppendToAccess, w.Team), null, Arranged(w.Team)),
                        new($"{action}, a team, several rights", r => build(r,
                            AccessRights.ReadAccess | AccessRights.AppendAccess | AccessRights.DeleteAccess | AccessRights.AssignAccess, w.Team), null, Arranged(w.Team)),
                        new($"{action}, a team, None", r => build(r, AccessRights.None, w.Team), null, Arranged(w.Team)),
                    ]);
                }
                contexts.AddRange([
                    new("RevokeAccess, a user", r => Revoke(r, w.User), null, WithShare(AccessRights.ReadAccess, w.User)),
                    new("RevokeAccess, a team", r => Revoke(r, w.Team), null, WithShare(AccessRights.ReadAccess, w.Team)),
                    new("RevokeAccess, a user without a share", r => Revoke(r, w.User), null, WithShare(AccessRights.ReadAccess, w.Team)),
                ]);
                await CompareAsync(kit, w, "contexts", contexts, differences, receiver);

                // ---- faults (the steps of contexts stay registered) --------------------------------------------------------------
                var faults = new List<Case>();
                foreach (var who in new[] { Who.Admin, Who.Member, Who.Other, Who.NonMember })
                {
                    var prefix = who switch
                    {
                        Who.Admin => "the administrator: ",
                        Who.Member => "a member with the privileges: ",
                        Who.Other => "a member without the privileges: ",
                        _ => "the non-member: ",
                    };
                    Case C(string name, Func<Run, OrganizationRequest> sdk, Func<Run, Task>? arrange = null) =>
                        new(prefix + name, sdk, null, arrange, who);
                    faults.AddRange([
                        C("RetrieveAuditDetails", r => new RetrieveAuditDetailsRequest { AuditId = r.Audit("create") }, WithRow),
                        C("RetrieveAuditDetails of an unknown audit id", r => new RetrieveAuditDetailsRequest { AuditId = r.Missing }),
                        C("RetrieveAuditDetails without AuditId", _ => Plain("RetrieveAuditDetails")),
                        C("RetrieveAuditDetails, AuditId a string", _ => Plain("RetrieveAuditDetails", ("AuditId", "f6c4"))),
                        C("RetrieveRecordChangeHistory", r => RecordHistory(r.Target), WithRow),
                        C("RetrieveRecordChangeHistory without Target", _ => Plain("RetrieveRecordChangeHistory")),
                        C("RetrieveRecordChangeHistory, Target a string", _ => Plain("RetrieveRecordChangeHistory", ("Target", "f6c4"))),
                        C("RetrieveRecordChangeHistory, Target of an unknown table", r => RecordHistory(new EntityReference("new_f6c4nosuch", r.Missing))),
                        C("RetrieveRecordChangeHistory, Target of a row that does not exist", r => RecordHistory(new EntityReference(Audited, r.Missing))),
                        C("RetrieveRecordChangeHistory, a page of 5001 rows", r => RecordHistory(r.Target, Page(1, 5001)), WithRow),
                        C("RetrieveRecordChangeHistory, a parameter it does not take", r => Plain("RetrieveRecordChangeHistory", ("Target", r.Target), ("Extra", "x")),
                            WithRow),
                        C("RetrieveAttributeChangeHistory", r => ColumnHistory(r.Target, "new_name"), WithRow),
                        C("RetrieveAttributeChangeHistory, an unknown column", r => ColumnHistory(r.Target, "new_f6c4nosuch"), WithRow),
                        C("RetrieveAttributeChangeHistory without AttributeLogicalName", r => Plain("RetrieveAttributeChangeHistory", ("Target", r.Target)),
                            WithRow),
                        C("DeleteRecordChangeHistory", r => Plain("DeleteRecordChangeHistory", ("Target", new EntityReference(Audited, r.Quarters))), WithQuarters),
                        C("DeleteRecordChangeHistory without Target", _ => Plain("DeleteRecordChangeHistory")),
                        C("DeleteAuditData", _ => Plain("DeleteAuditData", ("EndDate", EndOfFirstQuarter)), WithQuarters),
                        C("DeleteAuditData without EndDate", _ => Plain("DeleteAuditData")),
                        C("DeleteAuditData, EndDate a string", _ => Plain("DeleteAuditData", ("EndDate", "2002-03-31"))),
                        C("RetrievePrincipalAccess", r => new RetrievePrincipalAccessRequest { Target = r.Target, Principal = w.User }, WithRow),
                        C("RetrievePrincipalAccess, a Target that does not exist", r => new RetrievePrincipalAccessRequest
                            { Target = new EntityReference(Audited, r.Missing), Principal = w.User }),
                        C("RetrievePrincipalAccess, a Principal of another table", r => new RetrievePrincipalAccessRequest
                            { Target = r.Target, Principal = new EntityReference("account", r.Missing) }, WithRow),
                        C("RetrievePrincipalAccess, a user that does not exist", r => new RetrievePrincipalAccessRequest
                            { Target = r.Target, Principal = new EntityReference("systemuser", r.Missing) }, WithRow),
                        C("RetrievePrincipalAccess without Principal", r => new RetrievePrincipalAccessRequest { Target = r.Target }, WithRow),
                        C("RetrieveSharedPrincipalsAndAccess", r => new RetrieveSharedPrincipalsAndAccessRequest { Target = r.Target }, WithShare(AccessRights.ReadAccess, w.Team)),
                        C("RetrieveSharedPrincipalsAndAccess, a Target that does not exist", r => new RetrieveSharedPrincipalsAndAccessRequest
                            { Target = new EntityReference(Audited, r.Missing) }),
                        C("RetrieveSharedPrincipalsAndAccess, a Target of an unknown table", r => new RetrieveSharedPrincipalsAndAccessRequest
                            { Target = new EntityReference("new_f6c4nosuch", r.Missing) }),
                        C("GrantAccess", r => Grant(r, AccessRights.WriteAccess, w.User), WithRow),
                        C("GrantAccess, None", r => Grant(r, AccessRights.None, w.User), WithRow),
                        C("GrantAccess, CreateAccess", r => Grant(r, AccessRights.CreateAccess, w.User), WithRow),
                        C("GrantAccess, a Target that does not exist", r => new GrantAccessRequest
                            { Target = new EntityReference(Audited, r.Missing), PrincipalAccess = Mask(AccessRights.ReadAccess, w.User) }),
                        C("GrantAccess, a Principal of another table", r => Grant(r, AccessRights.ReadAccess, new EntityReference("account", r.Missing)), WithRow),
                        C("GrantAccess, a Target of a table without shares", r => new GrantAccessRequest
                            { Target = new EntityReference("transactioncurrency", r.Missing), PrincipalAccess = Mask(AccessRights.ReadAccess, w.User) }),
                        C("GrantAccess without PrincipalAccess", r => new GrantAccessRequest { Target = r.Target }, WithRow),
                        C("ModifyAccess", r => Modify(r, AccessRights.ReadAccess, w.User), WithShare(AccessRights.WriteAccess, w.User)),
                        C("ModifyAccess without PrincipalAccess", r => new ModifyAccessRequest { Target = r.Target }, WithRow),
                        C("RevokeAccess", r => Revoke(r, w.User), WithShare(AccessRights.ReadAccess, w.User)),
                        C("RevokeAccess without Revokee", r => new RevokeAccessRequest { Target = r.Target }, WithRow),
                        C("RevokeAccess, a Revokee that does not exist", r => Revoke(r, new EntityReference("systemuser", r.Missing)), WithRow),
                        C("RevokeAccess, a Target that does not exist", r => new RevokeAccessRequest
                            { Target = new EntityReference(Audited, r.Missing), Revokee = w.User }),
                    ]);
                }
                // Each of the ten in an open change set (rolled back), then while the organization is locked for a migration, as the
                // administrator.
                foreach (var who in new[] { Who.ChangeSet, Who.Locked })
                {
                    var prefix = who == Who.ChangeSet ? "a change set: " : "locked: ";
                    Case C(string name, Func<Run, OrganizationRequest> sdk, Func<Run, Task>? arrange) => new(prefix + name, sdk, null, arrange, who);
                    faults.AddRange([
                        C("RetrieveAuditDetails", r => new RetrieveAuditDetailsRequest { AuditId = r.Audit("create") }, WithRow),
                        C("RetrieveRecordChangeHistory", r => RecordHistory(r.Target), WithRow),
                        C("RetrieveAttributeChangeHistory", r => ColumnHistory(r.Target, "new_name"), WithRow),
                        C("DeleteRecordChangeHistory", r => Plain("DeleteRecordChangeHistory", ("Target", new EntityReference(Audited, r.Quarters))), WithQuarters),
                        C("DeleteAuditData", _ => Plain("DeleteAuditData", ("EndDate", EndOfFirstQuarter)), WithQuarters),
                        C("RetrievePrincipalAccess", r => new RetrievePrincipalAccessRequest { Target = r.Target, Principal = w.User }, WithRow),
                        C("RetrieveSharedPrincipalsAndAccess", r => new RetrieveSharedPrincipalsAndAccessRequest { Target = r.Target },
                            WithShare(AccessRights.ReadAccess, w.Team)),
                        C("GrantAccess", r => Grant(r, AccessRights.WriteAccess, w.User), WithRow),
                        C("ModifyAccess", r => Modify(r, AccessRights.ReadAccess, w.User), WithShare(AccessRights.WriteAccess, w.User)),
                        C("RevokeAccess", r => Revoke(r, w.User), WithShare(AccessRights.ReadAccess, w.User)),
                    ]);
                }
                await CompareAsync(kit, w, "faults", faults, differences, receiver);
                await ForgetRegistrationsAsync(kit, steps, []);
                steps.Clear();
                kit.Services.GetRequiredService<StepRegistry>().Invalidate();

                // ---- answers -----------------------------------------------------------------------------------------------------
                var answers = new List<Case>();
                foreach (var who in new[] { Who.Admin, Who.Member })
                {
                    var prefix = who == Who.Admin ? "the administrator: " : "a member with the privileges: ";
                    Case C(string name, Func<Run, OrganizationRequest> sdk, Func<Run, Task>? arrange) => new(prefix + name, sdk, false, arrange, who);
                    foreach (var audit in new[] { "create", "update", "associate", "disassociate", "share", "share change", "role privileges added", "role privilege removed" })
                        answers.Add(C("RetrieveAuditDetails of the " + audit, r => new RetrieveAuditDetailsRequest { AuditId = r.Audit(audit) }, WithHistory));
                    answers.AddRange([
                        C("the row's history", r => RecordHistory(r.Target), WithHistory),
                        C("the row's history, page 1 of 2 rows with the total", r => RecordHistory(r.Target, Page(1, 2)), WithHistory),
                        C("the row's history, page 2 of 2 rows with the cookie of page 1", r => RecordHistory(r.Target, Page(2, 2, "<cookie page=\"1\" />")),
                            WithHistory),
                        C("the row's history, PagingInfo before Target", r => Plain("RetrieveRecordChangeHistory", ("PagingInfo", Page(1, 3)), ("Target", r.Target)),
                            WithHistory),
                        C("the role's history", r => RecordHistory(new EntityReference("role", r.Role)), WithHistory),
                    ]);
                    foreach (var column in new[] { "new_text", "new_whole", "new_choice", "new_choices", "new_money", Probe.Lookup })
                        answers.Add(C("the history of " + column, r => ColumnHistory(r.Target, column), WithHistory));
                    answers.AddRange([
                        C("the history of new_text, page 1 of 1 row with the total", r => ColumnHistory(r.Target, "new_text", Page(1, 1)), WithHistory),
                        C("DeleteRecordChangeHistory of the row", r => Plain("DeleteRecordChangeHistory", ("Target", r.Target)), WithHistory),
                        C("DeleteAuditData to the end of 2002", _ => Plain("DeleteAuditData", ("EndDate", new DateTime(2002, 12, 31, 0, 0, 0, DateTimeKind.Utc))),
                            WithQuarters),
                        C("RetrievePrincipalAccess of a user without a share", r => new RetrievePrincipalAccessRequest { Target = r.Target, Principal = w.User },
                            WithRow),
                        C("RetrievePrincipalAccess of a user with ReadAccess", r => new RetrievePrincipalAccessRequest { Target = r.Target, Principal = w.User },
                            WithShare(AccessRights.ReadAccess, w.User)),
                        C("RetrievePrincipalAccess of a user with every right a share holds", r => new RetrievePrincipalAccessRequest { Target = r.Target, Principal = w.User },
                            WithShare(AccessRights.ReadAccess | AccessRights.WriteAccess | AccessRights.AppendAccess | AccessRights.AppendToAccess
                                | AccessRights.DeleteAccess | AccessRights.ShareAccess | AccessRights.AssignAccess, w.User)),
                        C("RetrievePrincipalAccess of a team with several rights", r => new RetrievePrincipalAccessRequest { Target = r.Target, Principal = w.Team },
                            WithShare(AccessRights.ReadAccess | AccessRights.AppendToAccess | AccessRights.ShareAccess, w.Team)),
                        C("RetrieveSharedPrincipalsAndAccess, no share", r => new RetrieveSharedPrincipalsAndAccessRequest { Target = r.Target }, WithRow),
                        C("RetrieveSharedPrincipalsAndAccess, a user share", r => new RetrieveSharedPrincipalsAndAccessRequest { Target = r.Target },
                            WithShare(AccessRights.ReadAccess | AccessRights.WriteAccess, w.User)),
                        C("RetrieveSharedPrincipalsAndAccess, a user share and a team share", r => new RetrieveSharedPrincipalsAndAccessRequest { Target = r.Target },
                            WithShare(AccessRights.ReadAccess, w.User, w.Team)),
                    ]);
                }
                await CompareAsync(kit, w, "answers", answers, differences);
            });
        }
        finally
        {
            options.WebhookAllowAnyPort = allowAnyPort;
            await StepsAsync(
                () => ForgetRegistrationsAsync(kit, steps, types),
                () => ForgetEndpointAsync(kit, endpoint),
                ids.ForgetAsync,
                () => ForgetDumpsAsync(kit, dumpsAtStart),
                () => ForgetJobsAsync(kit, jobsAtStart));
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{nameof(Door_answers_like_the_sdk_edge_for_access_and_audit)}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));
        differences.ToString().Should().BeEmpty("the model door answers as the SDK edge for the audit and access messages");
    }

    // ==== Access_and_audit_names_pass_the_door_filter ===============================================================================

    /// <summary>
    /// Each of the ten names, as a request with no parameter, answers through the door what <c>ExecuteAsync(OrganizationRequest)</c> answers
    /// (the same fault type, code, status and text), never the door's <see cref="NotSupportedException"/>. Each name with its first letter's
    /// case flipped and <c>whoAmI</c> are refused by the door with that exception, its text unchanged (names compared ordinal); a custom API
    /// of the arrangement of <see cref="OrganizationCustomApiDoorTests"/> still passes (S.2f6c4a, Decision 3). The door takes <c>WhoAmI</c>
    /// since S.2f6c4b, so its other casing is the name refused here (S.2f6c4b, Decision 8).
    /// </summary>
    [Fact]
    public async Task Access_and_audit_names_pass_the_door_filter()
    {
        await using var kit = await ApiProbe.StartAsync(fx);
        var apis = new ApiProbe.World(fx, kit, 9000, 9049);
        await apis.ForgetRangeAsync();
        var jobsAtStart = await JobIdsAsync(kit);
        try
        {
            foreach (var name in Names)
            {
                var sdk = await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) =>
                    OutcomeAsync(async () => (await service.ExecuteAsync(new OrganizationRequest(name))).ToModel()));
                var door = await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) =>
                    OutcomeAsync(() => service.ExecuteAsync(new ModelRequest { Name = name })));
                door.Should().NotStartWith(nameof(NotSupportedException), name);
                door.Should().Be(sdk, name);
            }
            var flipped = Names.Select(n => (char.IsUpper(n[0]) ? char.ToLowerInvariant(n[0]) : char.ToUpperInvariant(n[0])) + n[1..]);
            foreach (var name in flipped.Append("whoAmI"))
                await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) => RefusedAsync(service, name));

            await apis.ApisAsync(ApiProbe.Global);
            var api = await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) => OutcomeAsync(() =>
                service.ExecuteAsync(new ModelRequest { Name = ApiProbe.Global.UniqueName, Parameters = { ["Text"] = "f6c4 door" } })));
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
