using System.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin.Git;
using Xrmd.Core.Errors;
using Xrmd.Core.Solutions;
using Xrmd.Integration.Tests.Git;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Security;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>Plan X.17c, task 3: the cancel of an edit session (its plan, the confirmation of data loss, the restore of main), on the run's engine.</summary>
public sealed class GitSessionCancelTests(GitSessionFixture fx) : GitSessionCancelTestsBase(fx), IClassFixture<GitSessionFixture>;

/// <summary>The same tests on PostgreSQL.</summary>
[Trait("Category", "Postgres")]
public sealed class GitSessionCancelPostgresTests(GitSessionPostgresFixture fx) : GitSessionCancelTestsBase(fx), IClassFixture<GitSessionPostgresFixture>;

public abstract class GitSessionCancelTestsBase(GitSessionFixture fx) : IAsyncLifetime
{
    private const string Token = "ghp_SECRET_token_value_0123456789";

    private readonly string _tag = "gc" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<string> _tables = [];
    private long _eventBaseline;

    private Guid AdminOid => fx.Inner.AdminObjectId;
    private IServiceProvider Services => fx.Keyed.Services;
    private IDbConnectionFactory Factory => Services.GetRequiredService<IDbConnectionFactory>();
    private FakeGitHost Host => fx.Host;

    // ---- plumbing ------------------------------------------------------------------------------------------------------------

    private async Task<T> InSessionAsync<T>(Func<DataSession, Task<T>> work)
    {
        await using var conn = await Factory.OpenAsync(default);
        return await work(new DataSession(conn, null));
    }

    private async Task<long> ScalarAsync(string sql, params (string Name, object Value)[] parameters) =>
        await InSessionAsync(async s =>
        {
            await using var cmd = s.Command(sql);
            foreach (var (name, value) in parameters) cmd.AddParameter(name, value is Guid ? DbType.Guid : DbType.String, value);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(default));
        });

    private async Task ExecAsync(string sql, params (string Name, object Value)[] parameters) =>
        await InSessionAsync(async s =>
        {
            await using var cmd = s.Command(sql);
            foreach (var (name, value) in parameters) cmd.AddParameter(name, value is Guid ? DbType.Guid : value is long ? DbType.Int64 : DbType.String, value);
            await cmd.ExecuteNonQueryAsync(default);
            return 0;
        });

    public async Task InitializeAsync()
    {
        _eventBaseline = await ScalarAsync("SELECT COALESCE(MAX(eventid), 0) FROM meta.git_event");
        await ExecAsync("UPDATE meta.organization_profile SET kind = NULL");
        Host.ProtectedFlag = true;
        Host.Down = false;
        Host.AuthRefused = false;
    }

    public async Task DisposeAsync()
    {
        await ExecAsync("DELETE FROM meta.git_binding WHERE solution LIKE @p", ("@p", _tag + "%"));
        foreach (var table in _tables)
            if (Services.GetRequiredService<IMetadataStore>().GetEntity(table) is not null)
                await Service().ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.DeleteEntityRequest { LogicalName = table });
        await ExecAsync("DELETE FROM meta.git_event WHERE eventid > @b", ("@b", _eventBaseline));
    }

    private Xrmd.Core.OrganizationService Service() => TestServices.NewOrganizationService(Services, AdminOid);

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Guid? oid, object? body = null)
    {
        var req = new HttpRequestMessage(method, "/authoring/git" + path);
        if (oid is { } o) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(o, fx.Inner.BaseUrl));
        if (body is not null) req.Content = JsonContent.Create(body);
        return fx.KeyedClient.SendAsync(req);
    }

    private static async Task<JsonNode> JsonAsync(HttpResponseMessage res, HttpStatusCode expected)
    {
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, text);
        return JsonNode.Parse(text)!;
    }

    private async Task<string> BoundSolutionAsync(string suffix)
    {
        var name = _tag + "_" + suffix;
        await Service().CreateAsync(new Entity("solution")
        {
            ["uniquename"] = name, ["friendlyname"] = name, ["version"] = "1.0.0.0",
            ["publisherid"] = new EntityReference("publisher", SystemSeed.DefaultPublisherId),
        });
        var res = await SendAsync(HttpMethod.Put, "/bindings/" + name, AdminOid, new
        {
            remote = "https://github.com/acme/app.git", credential = new { kind = "token", token = Token },
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return name;
    }

    /// <summary>Main receives the organization's solution as it is now (as if an earlier session's pull request had been merged).</summary>
    private async Task MergeToMainAsync(string solution)
    {
        var snapshot = await InSessionAsync(async s =>
            await Services.GetRequiredService<GitSnapshotBuilder>().BuildAsync(s, (await new GitBindingStore().GetAsync(s, solution, default))!, default));
        Host.ForeignPush("main", snapshot.Files.ToDictionary(f => f.Key, f => (byte[]?)f.Value), "merge " + solution);
    }

    private async Task<GitSession> StartAsync(string solution, Guid? oid = null)
    {
        await JsonAsync(await SendAsync(HttpMethod.Post, "/sessions/" + solution, oid ?? AdminOid), HttpStatusCode.Created);
        return (await SessionAsync(solution))!;
    }

    private Task<HttpResponseMessage> PlanAsync(string solution, Guid? oid = null) => SendAsync(HttpMethod.Get, $"/sessions/{solution}/cancel-plan", oid ?? AdminOid);

    private Task<HttpResponseMessage> CancelAsync(string solution, object[] expectedDataLoss, string? mainCommit = null, Guid? oid = null) =>
        SendAsync(HttpMethod.Post, $"/sessions/{solution}/cancel", oid ?? AdminOid, new { expectedDataLoss, mainCommit });

    private Task<GitSession?> SessionAsync(string solution) =>
        InSessionAsync(async s =>
        {
            var binding = (await new GitBindingStore().GetAsync(s, solution, default))!;
            return await new GitSessionStore().GetLatestAsync(s, binding.SolutionId, default);
        });

    private Task<IReadOnlyList<GitEvent>> EventsAsync(string solution) =>
        InSessionAsync(async s => (IReadOnlyList<GitEvent>)(await new GitEventLog().ListAsync(s, solution, 1000, default))
            .Where(e => e.EventId > _eventBaseline).OrderBy(e => e.EventId).ToList());

    private GitCommitProcessor NewWorker() => ActivatorUtilities.CreateInstance<GitCommitProcessor>(Services);

    private async Task<Guid> CreateRoleInAsync(string solution, string name)
    {
        var bu = await InSessionAsync(async s => (await s.RootBusinessUnitAsync(default))!.Value.BusinessUnitId);
        var request = new Microsoft.Xrm.Sdk.Messages.CreateRequest
        {
            Target = new Entity("role") { ["name"] = name, ["businessunitid"] = new EntityReference("businessunit", bu) },
        };
        request["SolutionUniqueName"] = solution;
        return (Guid)(await Service().ExecuteAsync(request)).Results["id"];
    }

    private async Task<Guid> CreateWebResourceInAsync(string solution, string content)
    {
        var create = new Microsoft.Xrm.Sdk.Messages.CreateRequest
        {
            Target = new Entity("webresource")
            {
                ["name"] = "gc_/" + _tag + "/config.js", ["displayname"] = "config", ["webresourcetype"] = new OptionSetValue(3),
                ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)),
            },
        };
        create["SolutionUniqueName"] = solution;
        return (Guid)(await Service().ExecuteAsync(create)).Results["id"];
    }

    private Task UpdateWebResourceAsync(Guid id, string content) =>
        Service().UpdateAsync(new Entity("webresource", id) { ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)) });

    private async Task<string?> WebResourceContentAsync(Guid id) =>
        await InSessionAsync(async s =>
        {
            await using var cmd = s.Command($"SELECT content FROM {s.DataTable("webresource")} WHERE webresourceid = @id");
            cmd.AddParameter("@id", DbType.Guid, id);
            return await cmd.ExecuteScalarAsync(default) is string b64 ? Encoding.UTF8.GetString(Convert.FromBase64String(b64)) : null;
        });

    private Task<long> RoleCountAsync(Guid id) => ScalarAsync("SELECT COUNT(*) FROM data.role WHERE roleid = @id", ("@id", id));

    /// <summary>A custom table created in the solution with <paramref name="rows"/> rows; returns its logical name.</summary>
    private async Task<string> TableWithRowsAsync(string solution, int rows)
    {
        var table = ("new_" + _tag + Guid.NewGuid().ToString("N")[..4]).ToLowerInvariant();
        await Service().ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.CreateEntityRequest
        {
            Entity = TestHelpers.Entity(table, table, "Table " + table),
            PrimaryAttribute = new Microsoft.Xrm.Sdk.Metadata.StringAttributeMetadata
            {
                LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = TestHelpers.Label("Name"),
            },
            SolutionUniqueName = solution,
        });
        _tables.Add(table);
        for (var i = 0; i < rows; i++) await Service().CreateAsync(new Entity(table) { ["new_name"] = "row " + i });
        return table;
    }

    /// <summary>A user holding <paramref name="privilege"/> and the standard <paramref name="roles"/>; returns its Entra object id.</summary>
    private async Task<Guid> UserWithAsync(string privilege, params Guid[] roles) => (await UserAsync(privilege, roles)).Oid;

    /// <summary>A user (named <c>U{8 hex}@Contoso.test</c>) holding <paramref name="privilege"/> and the standard <paramref name="roles"/>.</summary>
    private async Task<(Guid UserId, Guid Oid, string Name)> UserAsync(string privilege, params Guid[] roles)
    {
        var (userId, roleId, oid) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await InSessionAsync(async s =>
        {
            var (bu, _) = (await s.RootBusinessUnitAsync(default))!.Value;
            var now = s.Dialect.UtcNow;
            async Task Exec(string sql, params (string, object)[] ps)
            {
                await using var cmd = s.Command(sql);
                foreach (var (n, v) in ps) cmd.AddParameter(n, v is bool ? DbType.Boolean : v is int ? DbType.Int32 : v is Guid ? DbType.Guid : DbType.String, v);
                await cmd.ExecuteNonQueryAsync();
            }
            await Exec($"""
                INSERT INTO data.systemuser (systemuserid, fullname, domainname, azureactivedirectoryobjectid, businessunitid, isdisabled,
                    owningbusinessunit, createdon, createdby, modifiedon, modifiedby, statecode, statuscode)
                VALUES (@id, @name, @name, @oid, @bu, @disabled, @bu, {now}, @id, {now}, @id, 0, 1)
                """, ("@id", userId), ("@name", "U" + userId.ToString("N")[..8] + "@Contoso.test"), ("@oid", oid), ("@bu", bu), ("@disabled", false));
            await Exec($"""
                INSERT INTO data.role (roleid, name, businessunitid, isinherited, owningbusinessunit, createdon, modifiedon, statecode, statuscode)
                VALUES (@id, @name, @bu, @inh, @bu, {now}, {now}, 0, 1)
                """, ("@id", roleId), ("@name", "r" + roleId.ToString("N")[..8]), ("@bu", bu), ("@inh", 1));
            await Exec($"""
                INSERT INTO data.roleprivileges (roleprivilegesid, roleid, privilegeid, privilegedepthmask, createdon, modifiedon, statecode, statuscode)
                VALUES (@id, @role, @priv, @depth, {now}, {now}, 0, 1)
                """, ("@id", Guid.NewGuid()), ("@role", roleId), ("@priv", PrivilegeNames.IdOf(privilege)), ("@depth", (int)DepthMask.Global));
            await Exec($"""
                INSERT INTO data.systemuserroles (systemuserrolesid, systemuserid, roleid, createdon, modifiedon, statecode, statuscode)
                VALUES (@id, @user, @role, {now}, {now}, 0, 1)
                """, ("@id", Guid.NewGuid()), ("@user", userId), ("@role", roleId));
            foreach (var role in roles)
                await Exec($"""
                    INSERT INTO data.systemuserroles (systemuserrolesid, systemuserid, roleid, createdon, modifiedon, statecode, statuscode)
                    VALUES (@id, @user, @role, {now}, {now}, 0, 1)
                    """, ("@id", Guid.NewGuid()), ("@user", userId), ("@role", role));
            return 0;
        });
        Services.GetRequiredService<SecurityCache>().Invalidate();
        return (userId, oid, "U" + userId.ToString("N")[..8] + "@Contoso.test");
    }

    /// <summary>
    /// A bound solution whose main holds role A, role B and a web resource (content v1); a session is started on it in which role A is deleted,
    /// the web resource gets content v2 and role C is created.
    /// </summary>
    private async Task<(string Solution, GitSession Session, Guid RoleA, Guid WebResource, Guid RoleC)> EditedAsync(string suffix)
    {
        var solution = await BoundSolutionAsync(suffix);
        var roleA = await CreateRoleInAsync(solution, "Role A " + _tag);
        await CreateRoleInAsync(solution, "Role B " + _tag);
        var webResource = await CreateWebResourceInAsync(solution, "var v = 1;");
        await MergeToMainAsync(solution);
        var session = await StartAsync(solution);
        await Service().DeleteAsync("role", roleA);
        await UpdateWebResourceAsync(webResource, "var v = 2;");
        var roleC = await CreateRoleInAsync(solution, "Role C " + _tag);
        return (solution, session, roleA, webResource, roleC);
    }

    private static List<string> Names(JsonNode plan, string list) =>
        plan[list]!.AsArray().Select(n => n is JsonValue ? n.GetValue<string>() : n!["name"]!.GetValue<string>()).ToList();

    // ---- plan ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Plan_lists_restored_changed_deleted()
    {
        var (solution, _, _, _, _) = await EditedAsync("plan");

        var plan = await JsonAsync(await PlanAsync(solution), HttpStatusCode.OK);

        Names(plan, "restored").Should().Equal("Role A " + _tag);
        Names(plan, "changed").Should().Equal("gc_/" + _tag + "/config.js");
        plan["changed"]![0]!["type"]!.GetValue<int>().Should().Be(61);
        Names(plan, "deleted").Should().Equal("Role C " + _tag);
        plan["deleted"]![0]!["type"]!.GetValue<int>().Should().Be(20);
        plan["kept"]!.AsArray().Should().BeEmpty();
        plan["dataLoss"]!.AsArray().Should().BeEmpty();
        plan["mainCommit"]!.GetValue<string>().Should().Be(Host.Head("main"));
        (await SessionAsync(solution))!.State.Should().Be(GitSessionStates.Active, "a plan changes nothing");
    }

    [Fact]
    public async Task Plan_counts_data_loss()
    {
        var solution = await BoundSolutionAsync("loss");
        await CreateRoleInAsync(solution, "Role A " + _tag);
        await MergeToMainAsync(solution);
        await StartAsync(solution);
        var table = await TableWithRowsAsync(solution, 2);

        var plan = await JsonAsync(await PlanAsync(solution), HttpStatusCode.OK);

        plan["deleted"]!.AsArray().Should().Contain(d => d!["type"]!.GetValue<int>() == 1 && d["name"]!.GetValue<string>() == table);
        var loss = plan["dataLoss"]!.AsArray().Should().ContainSingle().Subject!;
        loss["table"]!.GetValue<string>().Should().Be(table);
        loss["column"].Should().BeNull();
        loss["rows"]!.GetValue<long>().Should().Be(2);
    }

    // ---- cancel --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Cancel_with_unconfirmed_data_loss_deletes_nothing()
    {
        var solution = await BoundSolutionAsync("unconfirmed");
        await CreateRoleInAsync(solution, "Role A " + _tag);
        await MergeToMainAsync(solution);
        await StartAsync(solution);
        var table = await TableWithRowsAsync(solution, 2);
        var head = Host.Head("main")!;

        var refused = await JsonAsync(await CancelAsync(solution, [], head), HttpStatusCode.Conflict);

        refused["error"]!["message"]!.GetValue<string>().Should().Contain(table).And.Contain("Nothing was changed");
        refused["plan"]!["dataLoss"]![0]!["table"]!.GetValue<string>().Should().Be(table, "the 409 carries the fresh plan");
        Services.GetRequiredService<IMetadataStore>().GetEntity(table).Should().NotBeNull();
        (await ScalarAsync($"SELECT COUNT(*) FROM data.{table}")).Should().Be(2);
        (await SessionAsync(solution))!.State.Should().Be(GitSessionStates.Active);
        (await EventsAsync(solution)).Should().NotContain(e => e.Kind == GitEventKinds.Cancel, "nothing started");

        // Without the field at all: a 400, nothing changes either.
        var missing = await SendAsync(HttpMethod.Post, $"/sessions/{solution}/cancel", AdminOid, new { mainCommit = head });
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest, await missing.Content.ReadAsStringAsync());
        Services.GetRequiredService<IMetadataStore>().GetEntity(table).Should().NotBeNull();

        // Confirmed: the table goes with its rows.
        var done = await JsonAsync(await CancelAsync(solution, [new { table, column = (string?)null, rows = 2 }], head), HttpStatusCode.OK);
        done["state"]!.GetValue<string>().Should().Be("cancelled");
        Services.GetRequiredService<IMetadataStore>().GetEntity(table).Should().BeNull();
    }

    [Fact]
    public async Task Cancel_restores_main_and_releases_lock()
    {
        var (solution, session, roleA, webResource, roleC) = await EditedAsync("restore");
        var plan = await JsonAsync(await PlanAsync(solution), HttpStatusCode.OK);

        var done = await JsonAsync(await CancelAsync(solution, [], plan["mainCommit"]!.GetValue<string>()), HttpStatusCode.OK);

        done["state"]!.GetValue<string>().Should().Be("cancelled");
        (await RoleCountAsync(roleA)).Should().Be(1, "main's role A is restored");
        (await WebResourceContentAsync(webResource)).Should().Be("var v = 1;", "the web resource is changed back to main's");
        (await RoleCountAsync(roleC)).Should().Be(0, "role C, which main lacks, is deleted");
        (await ScalarAsync($"SELECT COUNT(*) FROM data.solutioncomponent c JOIN data.solution s ON s.solutionid = c.solutionid WHERE s.uniquename = @s AND c.objectid = @id",
            ("@s", solution), ("@id", roleA))).Should().Be(1, "role A is a component of the solution again");

        var stored = (await SessionAsync(solution))!;
        stored.SessionId.Should().Be(session.SessionId);
        stored.State.Should().Be(GitSessionStates.Cancelled);
        stored.LastError.Should().BeNull();
        (await InSessionAsync(async s => await new GitSessionStore().GetActiveAsync(s, stored.SolutionId, default))).Should().BeNull("the lock is released");
        var status = await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid), HttpStatusCode.OK);
        status["state"]!.GetValue<string>().Should().Be("cancelled");

        var events = await EventsAsync(solution);
        var cancel = events.Should().ContainSingle(e => e.Kind == GitEventKinds.Cancel).Subject;
        cancel.Detail.Should().Contain("restored: 1").And.Contain("changed: 1").And.Contain("deleted: 1").And.NotContain("var v");
        events.Should().NotContain(e => e.Kind == GitEventKinds.LockRefused, "the cancel's own import and deletes are not refused by the lock");

        // The lock is free: a new session starts.
        await StartAsync(solution);
    }

    [Fact]
    public async Task Main_moved_after_plan_is_409()
    {
        var (solution, _, roleA, webResource, roleC) = await EditedAsync("moved");
        var shown = (await JsonAsync(await PlanAsync(solution), HttpStatusCode.OK))["mainCommit"]!.GetValue<string>();
        var moved = Host.ForeignPush("main", new Dictionary<string, byte[]?> { ["README.md"] = Encoding.UTF8.GetBytes("# moved\n") });

        var refused = await JsonAsync(await CancelAsync(solution, [], shown), HttpStatusCode.Conflict);

        refused["plan"]!["mainCommit"]!.GetValue<string>().Should().Be(moved, "the 409 carries the plan made on main's new head");
        refused["error"]!["message"]!.GetValue<string>().Should().Contain(shown).And.Contain(moved);
        (await RoleCountAsync(roleA)).Should().Be(0, "nothing was applied");
        (await RoleCountAsync(roleC)).Should().Be(1);
        (await WebResourceContentAsync(webResource)).Should().Be("var v = 2;");
        (await SessionAsync(solution))!.State.Should().Be(GitSessionStates.Active);
    }

    [Fact]
    public async Task Finishing_session_cannot_be_cancelled()
    {
        var (solution, _, _, _, roleC) = await EditedAsync("finishing");
        (await SendAsync(HttpMethod.Post, $"/sessions/{solution}/finish", AdminOid)).StatusCode.Should().Be(HttpStatusCode.Accepted);

        (await PlanAsync(solution)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var refused = await CancelAsync(solution, []);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("finishing");
        (await SessionAsync(solution))!.State.Should().Be(GitSessionStates.Finishing);
        (await RoleCountAsync(roleC)).Should().Be(1);
    }

    [Fact]
    public async Task Pending_rows_dropped_no_commit_after_cancel()
    {
        var (solution, session, _, _, _) = await EditedAsync("pending");
        var rows = await InSessionAsync(async s => await new GitCommitQueueStore().ListAsync(s, session.SessionId, default));
        rows.Should().Contain(r => r.State == GitQueueStates.Pending, "the session's changes are queued and not committed yet");

        await JsonAsync(await CancelAsync(solution, []), HttpStatusCode.OK);

        rows = await InSessionAsync(async s => await new GitCommitQueueStore().ListAsync(s, session.SessionId, default));
        rows.Should().OnlyContain(r => r.State == GitQueueStates.Done && r.CommitSha == null);
        (await NewWorker().RunOnceAsync(default)).Should().Be(0);
        Host.Head(session.Branch).Should().Be(session.BaseCommit, "nothing was committed for the cancelled session");
    }

    [Fact]
    public async Task Cancel_failure_back_to_active()
    {
        var (solution, session, roleA, webResource, roleC) = await EditedAsync("failure");
        var caller = await TestServices.CallerAsync(Services, AdminOid);
        using var scope = Services.CreateScope();
        var canceller = scope.ServiceProvider.GetRequiredService<GitSessionCanceller>();
        canceller.BeforeDeletes = () => throw new InvalidOperationException("simulated failure");

        var act = () => canceller.CancelAsync(caller, isAdministrator: true, solution, [], null, "test", default);

        (await act.Should().ThrowAsync<XrmdFaultException>()).Which.HttpStatus.Should().Be(500);
        var stored = (await SessionAsync(solution))!;
        stored.State.Should().Be(GitSessionStates.Active);
        stored.LastError.Should().Be(GitSessionCanceller.FailedError);
        (await RoleCountAsync(roleA)).Should().Be(0, "the import was rolled back");
        (await WebResourceContentAsync(webResource)).Should().Be("var v = 2;");
        (await RoleCountAsync(roleC)).Should().Be(1);
        (await EventsAsync(solution)).Should().Contain(e => e.Kind == GitEventKinds.Cancel && e.Detail.StartsWith("failed"));
        var rows = await InSessionAsync(async s => await new GitCommitQueueStore().ListAsync(s, session.SessionId, default));
        rows.Should().ContainSingle(r => r.State == GitQueueStates.Pending, "the branch catches up with what the cancel dropped");

        // The session keeps working: the next cancel succeeds.
        await JsonAsync(await CancelAsync(solution, []), HttpStatusCode.OK);
        (await RoleCountAsync(roleA)).Should().Be(1);
    }

    [Fact]
    public async Task Session_branch_kept()
    {
        var (solution, session, _, _, _) = await EditedAsync("branch");
        (await NewWorker().RunOnceAsync(default)).Should().Be(1);
        var head = Host.Head(session.Branch);

        await JsonAsync(await CancelAsync(solution, []), HttpStatusCode.OK);

        Host.Head(session.Branch).Should().Be(head, "the session branch is never deleted nor moved");
    }

    [Fact]
    public async Task Non_owner_non_admin_403()
    {
        var (solution, _, _, _, roleC) = await EditedAsync("denied");
        var other = await UserWithAsync(PrivilegeNames.GitSession);

        (await PlanAsync(solution, other)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var refused = await CancelAsync(solution, [], oid: other);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.Content.ReadAsStringAsync()).Should().Contain(GitSessionCanceller.CancelDenied);
        (await SessionAsync(solution))!.State.Should().Be(GitSessionStates.Active);
        (await RoleCountAsync(roleC)).Should().Be(1);
    }

    // ---- final review fixes --------------------------------------------------------------------------------------------------

    private Task<object?> FormXmlAsync(Guid form) =>
        InSessionAsync(async s =>
        {
            await using var cmd = s.Command($"SELECT formxml FROM {s.DataTable("systemform")} WHERE systemformid = @id");
            cmd.AddParameter("@id", DbType.Guid, form);
            return await cmd.ExecuteScalarAsync(default);
        });

    [Fact]
    public async Task Cancel_touching_another_users_session_is_409_and_changes_nothing()
    {
        // S1 and S2 both hold a table (S2 by a component row of its own) and its form; main of S1 has the form's first version.
        var s1 = await BoundSolutionAsync("shared1");
        var s2 = await BoundSolutionAsync("shared2");
        var table = await TableWithRowsAsync(s1, 0);
        var form = await Service().CreateAsync(new Entity("systemform")
        {
            ["name"] = "Form " + _tag, ["objecttypecode"] = table, ["type"] = new OptionSetValue(2), ["formxml"] = "<form><tabs /></form>",
        });
        var tableId = Services.GetRequiredService<IMetadataStore>().GetEntity(table)!.MetadataId!.Value;
        await Service().ExecuteAsync(new Microsoft.Crm.Sdk.Messages.AddSolutionComponentRequest
        {
            ComponentId = tableId, ComponentType = Xrmd.Solution.ComponentType.Entity, SolutionUniqueName = s2, AddRequiredComponents = false,
        });
        await MergeToMainAsync(s1);
        // The form changes before the sessions start: the organization's version is not main's.
        await Service().UpdateAsync(new Entity("systemform", form) { ["formxml"] = "<form><tabs><tab name=\"b\" /></tabs></form>" });
        var formXml = await FormXmlAsync(form);

        var a = await StartAsync(s1);
        var b = await UserAsync(PrivilegeNames.GitSession, StandardRoles.SystemCustomizer);
        var bSession = await StartAsync(s2, b.Oid);
        var plan = await JsonAsync(await PlanAsync(s1), HttpStatusCode.OK);

        var refused = await JsonAsync(await CancelAsync(s1, [], plan["mainCommit"]!.GetValue<string>()), HttpStatusCode.Conflict);

        refused["error"]!["message"]!.GetValue<string>().Should().Be($"the solution {s2} is in an edit session of {b.Name}");
        (await FormXmlAsync(form)).Should().Be(formXml, "the cancel does not overwrite the components of another user's session");
        (await InSessionAsync(async s => await new GitCommitQueueStore().ListAsync(s, bSession.SessionId, default)))
            .Should().BeEmpty("nothing was queued for the other session");
        var stored = (await SessionAsync(s1))!;
        stored.SessionId.Should().Be(a.SessionId);
        stored.State.Should().Be(GitSessionStates.Active, "the refusal came before the cancel started");
        stored.LastError.Should().BeNull();
        (await SessionAsync(s2))!.State.Should().Be(GitSessionStates.Active);
        (await EventsAsync(s1)).Should().NotContain(e => e.Kind == GitEventKinds.Cancel, "nothing started");

        // Once the other session is broken, the cancel goes through.
        (await SendAsync(HttpMethod.Post, $"/sessions/{s2}/break", AdminOid)).StatusCode.Should().Be(HttpStatusCode.OK);
        await JsonAsync(await CancelAsync(s1, [], plan["mainCommit"]!.GetValue<string>()), HttpStatusCode.OK);
        (await FormXmlAsync(form)).Should().NotBe(formXml, "main's version of the form is restored");
    }

    [Fact]
    public async Task Non_admin_owner_cancels_own_session()
    {
        // A System Customizer holding prvXrmvGitSession: the privileges a cancel needs (prvImportCustomization, the deletes of the components).
        var owner = await UserWithAsync(PrivilegeNames.GitSession, StandardRoles.SystemCustomizer);
        var solution = await BoundSolutionAsync("customizer");
        var roleA = await CreateRoleInAsync(solution, "Role A " + _tag);
        var webResource = await CreateWebResourceInAsync(solution, "var v = 1;");
        await MergeToMainAsync(solution);
        var session = await StartAsync(solution, owner);
        var asOwner = TestServices.NewOrganizationService(Services, owner);
        await asOwner.DeleteAsync("role", roleA);
        asOwner = TestServices.NewOrganizationService(Services, owner);
        await asOwner.UpdateAsync(new Entity("webresource", webResource) { ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("var v = 2;")) });
        var create = new Microsoft.Xrm.Sdk.Messages.CreateRequest
        {
            Target = new Entity("webresource")
            {
                ["name"] = "gc_/" + _tag + "/added.js", ["displayname"] = "added", ["webresourcetype"] = new OptionSetValue(3),
                ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("var added = 1;")),
            },
        };
        create["SolutionUniqueName"] = solution;
        asOwner = TestServices.NewOrganizationService(Services, owner);
        var added = (Guid)(await asOwner.ExecuteAsync(create)).Results["id"];

        var plan = await JsonAsync(await PlanAsync(solution, owner), HttpStatusCode.OK);
        var done = await JsonAsync(await CancelAsync(solution, [], plan["mainCommit"]!.GetValue<string>(), owner), HttpStatusCode.OK);

        done["state"]!.GetValue<string>().Should().Be("cancelled");
        (await RoleCountAsync(roleA)).Should().Be(1);
        (await WebResourceContentAsync(webResource)).Should().Be("var v = 1;");
        (await WebResourceContentAsync(added)).Should().BeNull("the web resource main lacks is deleted");
        var stored = (await SessionAsync(solution))!;
        stored.SessionId.Should().Be(session.SessionId);
        stored.State.Should().Be(GitSessionStates.Cancelled);
    }

    [Fact]
    public async Task Owner_without_import_privilege_gets_403_and_session_stays_active()
    {
        // prvXrmvGitSession alone starts a session, but a cancel imports main's version: it needs prvImportCustomization too.
        var owner = await UserWithAsync(PrivilegeNames.GitSession);
        var solution = await BoundSolutionAsync("noimport");
        await CreateRoleInAsync(solution, "Role A " + _tag);
        await MergeToMainAsync(solution);
        var session = await StartAsync(solution, owner);
        var plan = await JsonAsync(await PlanAsync(solution, owner), HttpStatusCode.OK);

        var refused = await CancelAsync(solution, [], plan["mainCommit"]!.GetValue<string>(), owner);

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, await refused.Content.ReadAsStringAsync());
        (await refused.Content.ReadAsStringAsync()).Should().Contain(PrivilegeNames.ImportCustomization);
        var stored = (await SessionAsync(solution))!;
        stored.SessionId.Should().Be(session.SessionId);
        stored.State.Should().Be(GitSessionStates.Active, "the privilege is checked before the cancel starts");
        stored.LastError.Should().BeNull();
        (await EventsAsync(solution)).Should().NotContain(e => e.Kind == GitEventKinds.Cancel, "nothing started");
    }
}
