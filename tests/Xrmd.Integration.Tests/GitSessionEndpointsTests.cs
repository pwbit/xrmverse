using System.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin.Git;
using Xrmd.Admin.Git.Hosts;
using Xrmd.Integration.Tests.Git;
using Xrmd.Integration.Tests.Postgres;
using Xrmd.Metadata;
using Xrmd.Security;
using Xrmd.Solution;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>The keyed host of <see cref="GitKeyedFixture"/> with an in-memory Git host in place of the network (the <see cref="IGitHostClientProvider"/> seam).</summary>
public class GitSessionFixture : GitKeyedFixture
{
    public FakeGitHost Host { get; } = new();

    protected override void ConfigureKeyed(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder) =>
        builder.ConfigureTestServices(s => s.AddSingleton<IGitHostClientProvider>(new FakeGitHostProvider(Host)));
}

public sealed class GitSessionPostgresFixture : GitSessionFixture
{
    protected override XrmdFixture CreateInner() => new PostgresFixture();
}

/// <summary>Plan X.17b, task 5: start, status, break and the change hook of the edit sessions, on the run's engine.</summary>
public sealed class GitSessionEndpointsTests(GitSessionFixture fx) : GitSessionEndpointsTestsBase(fx), IClassFixture<GitSessionFixture>;

/// <summary>The same tests on PostgreSQL.</summary>
[Trait("Category", "Postgres")]
public sealed class GitSessionEndpointsPostgresTests(GitSessionPostgresFixture fx) : GitSessionEndpointsTestsBase(fx), IClassFixture<GitSessionPostgresFixture>;

public abstract class GitSessionEndpointsTestsBase(GitSessionFixture fx) : IAsyncLifetime
{
    private const string Token = "ghp_SECRET_token_value_0123456789";

    private readonly string _tag = "gs" + Guid.NewGuid().ToString("N")[..8];
    private long _eventBaseline;
    private readonly List<string> _tables = [];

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
        // Sessions and queue rows go with their binding (ON DELETE CASCADE).
        await ExecAsync("DELETE FROM meta.git_binding WHERE solution LIKE @p", ("@p", _tag + "%"));
        foreach (var table in _tables)
            await TestServices.NewOrganizationService(Services, AdminOid).ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.DeleteEntityRequest { LogicalName = table });
        await ExecAsync("DELETE FROM meta.git_event WHERE eventid > @b", ("@b", _eventBaseline));
        await ExecAsync("UPDATE meta.organization_profile SET kind = NULL");
    }

    private async Task<string> CreateSolutionAsync(string suffix)
    {
        var name = _tag + "_" + suffix;
        await TestServices.NewOrganizationService(Services, AdminOid).CreateAsync(new Entity("solution")
        {
            ["uniquename"] = name, ["friendlyname"] = name, ["version"] = "1.0.0.0",
            ["publisherid"] = new EntityReference("publisher", SystemSeed.DefaultPublisherId),
        });
        return name;
    }

    private async Task<string> BoundSolutionAsync(string suffix)
    {
        var solution = await CreateSolutionAsync(suffix);
        var res = await SendAsync(HttpMethod.Put, "/bindings/" + solution, AdminOid, new
        {
            remote = "https://github.com/acme/app.git", credential = new { kind = "token", token = Token },
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return solution;
    }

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

    private async Task<JsonNode> StartOkAsync(string solution, Guid? oid = null) =>
        await JsonAsync(await SendAsync(HttpMethod.Post, "/sessions/" + solution, oid ?? AdminOid), HttpStatusCode.Created);

    private async Task<string> ErrorAsync(HttpResponseMessage res, HttpStatusCode expected) =>
        (await JsonAsync(res, expected))["error"]!["message"]!.GetValue<string>();

    private Task<long> SessionRowsAsync(string solution) =>
        ScalarAsync("SELECT COUNT(*) FROM meta.git_session s JOIN meta.git_binding b ON b.solutionid = s.solutionid WHERE b.solution = @s", ("@s", solution));

    private async Task<IReadOnlyList<GitCommitQueueRow>> QueueAsync(string solution) =>
        await InSessionAsync(async s =>
        {
            var binding = (await new GitBindingStore().GetAsync(s, solution, default))!;
            var active = await new GitSessionStore().GetActiveAsync(s, binding.SolutionId, default);
            return active is null ? [] : await new GitCommitQueueStore().ListAsync(s, active.SessionId, default);
        });

    private Task<IReadOnlyList<GitEvent>> MyEventsAsync() =>
        InSessionAsync(async s => (IReadOnlyList<GitEvent>)(await new GitEventLog().ListAsync(s, null, 1000, default))
            .Where(e => e.EventId > _eventBaseline).ToList());

    /// <summary>A user holding only <paramref name="privilege"/> (null: a role with none); returns its Entra object id.</summary>
    private async Task<Guid> UserWithAsync(string? privilege)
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
            if (privilege is not null)
                await Exec($"""
                    INSERT INTO data.roleprivileges (roleprivilegesid, roleid, privilegeid, privilegedepthmask, createdon, modifiedon, statecode, statuscode)
                    VALUES (@id, @role, @priv, @depth, {now}, {now}, 0, 1)
                    """, ("@id", Guid.NewGuid()), ("@role", roleId), ("@priv", PrivilegeNames.IdOf(privilege)), ("@depth", (int)DepthMask.Global));
            await Exec($"""
                INSERT INTO data.systemuserroles (systemuserrolesid, systemuserid, roleid, createdon, modifiedon, statecode, statuscode)
                VALUES (@id, @user, @role, {now}, {now}, 0, 1)
                """, ("@id", Guid.NewGuid()), ("@user", userId), ("@role", roleId));
            return 0;
        });
        Services.GetRequiredService<SecurityCache>().Invalidate();
        return oid;
    }

    /// <summary>Creates a role in the solution (a tracked component); returns its id.</summary>
    private async Task<Guid> CreateRoleInAsync(string? solution)
    {
        var service = TestServices.NewOrganizationService(Services, AdminOid);
        var bu = await InSessionAsync(async s => (await s.RootBusinessUnitAsync(default))!.Value.BusinessUnitId);
        var request = new Microsoft.Xrm.Sdk.Messages.CreateRequest
        {
            Target = new Entity("role") { ["name"] = "Role " + Guid.NewGuid().ToString("N")[..8], ["businessunitid"] = new EntityReference("businessunit", bu) },
        };
        if (solution is not null) request["SolutionUniqueName"] = solution;
        return (Guid)(await service.ExecuteAsync(request)).Results["id"];
    }

    private Task RenameRoleAsync(Guid role) =>
        TestServices.NewOrganizationService(Services, AdminOid).UpdateAsync(new Entity("role", role) { ["name"] = "Renamed " + Guid.NewGuid().ToString("N")[..8] });

    // ---- start ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Start_creates_branch_from_main_head()
    {
        var solution = await BoundSolutionAsync("start");
        var head = Host.Head("main");
        var status = await StartOkAsync(solution);

        var branch = status["branch"]!.GetValue<string>();
        branch.Should().MatchRegex("^session/[a-z0-9-]+-[0-9]{14}$");
        branch.Length.Should().BeLessThan(session_max);
        status["baseCommit"]!.GetValue<string>().Should().Be(head);
        Host.Head(branch).Should().Be(head, "the session branch starts at the head of main");
        Host.Head("main").Should().Be(head, "main is never written");
        status["state"]!.GetValue<string>().Should().Be("active");
        status["solution"]!.GetValue<string>().Should().Be(solution);
        status["pending"]!.GetValue<int>().Should().Be(0);
        status["held"]!.GetValue<int>().Should().Be(0);
        status["failed"]!.GetValue<int>().Should().Be(0);
        status["pullRequest"].Should().BeNull();
        status["conflicts"].Should().BeNull();
        status["startedOn"]!.GetValue<DateTime>().Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(2));

        var read = await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid), HttpStatusCode.OK);
        read.ToJsonString().Should().Be(status.ToJsonString());
        var binding = await JsonAsync(await SendAsync(HttpMethod.Get, "/bindings/" + solution, AdminOid), HttpStatusCode.OK);
        binding["session"]!["branch"]!.GetValue<string>().Should().Be(branch);

        var events = (await MyEventsAsync()).Where(e => e.Kind == GitEventKinds.SessionStart).ToList();
        events.Should().ContainSingle(e => e.Solution == solution).Which.Detail.Should().Contain(branch).And.Contain(head!).And.NotContain(Token);
    }

    private const int session_max = 100;

    [Fact]
    public async Task Start_branch_name_uses_the_lower_case_domain_name()
    {
        var solution = await BoundSolutionAsync("slug");
        var holder = await UserWithAsync(PrivilegeNames.GitSession);
        var branch = (await StartOkAsync(solution, holder))["branch"]!.GetValue<string>();
        branch.Should().MatchRegex("^session/u[0-9a-f]{8}-contoso-test-[0-9]{14}$");
    }

    [Fact]
    public async Task Slug_keeps_a_to_z_digits_and_dashes_and_at_most_40()
    {
        GitSessionService.Slug("Ann.Lee@Contoso.com", "x").Should().Be("ann-lee-contoso-com");
        GitSessionService.Slug("", "Ann Lee").Should().Be("ann-lee");
        GitSessionService.Slug(null, "  ").Should().Be("user");
        GitSessionService.Slug(new string('a', 60), null).Should().HaveLength(40);
        GitSessionService.Slug("--Ünï--", null).Should().Be("n");
    }

    [Fact]
    public async Task Customizer_without_privilege_cannot_start()
    {
        var solution = await BoundSolutionAsync("noprv");
        var branches = Host.Branches().Count;
        foreach (var oid in new[] { await UserWithAsync(null), Guid.NewGuid() })
            (await SendAsync(HttpMethod.Post, "/sessions/" + solution, oid)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await SendAsync(HttpMethod.Post, "/sessions/" + solution, null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await SessionRowsAsync(solution)).Should().Be(0);
        Host.Branches().Count.Should().Be(branches);
    }

    [Fact]
    public async Task A_holder_of_prvXrmvGitSession_starts_and_reads_the_status()
    {
        var solution = await BoundSolutionAsync("holder");
        var holder = await UserWithAsync(PrivilegeNames.GitSession);
        await StartOkAsync(solution, holder);
        (await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution, holder), HttpStatusCode.OK))["state"]!.GetValue<string>().Should().Be("active");
        (await SendAsync(HttpMethod.Get, "/sessions/" + solution, await UserWithAsync(null))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Start_refused_for_a_solution_without_binding()
    {
        var solution = await CreateSolutionAsync("unbound");
        (await SendAsync(HttpMethod.Post, "/sessions/" + solution, AdminOid)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Status_is_404_while_the_solution_never_had_a_session()
    {
        var solution = await BoundSolutionAsync("nosession");
        (await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Start_refused_in_a_production_organization()
    {
        var solution = await BoundSolutionAsync("prod");
        await ExecAsync("UPDATE meta.organization_profile SET kind = 'production'");
        var message = await ErrorAsync(await SendAsync(HttpMethod.Post, "/sessions/" + solution, AdminOid), HttpStatusCode.Conflict);
        message.Should().Contain("production");
        (await SessionRowsAsync(solution)).Should().Be(0);
    }

    [Fact]
    public async Task Start_refused_when_the_bound_branch_is_not_protected()
    {
        var solution = await BoundSolutionAsync("unprot");
        Host.ProtectedFlag = false;
        var branches = Host.Branches().Count;
        var message = await ErrorAsync(await SendAsync(HttpMethod.Post, "/sessions/" + solution, AdminOid), HttpStatusCode.Conflict);
        message.Should().Contain("protect main first");
        (await SessionRowsAsync(solution)).Should().Be(0);
        Host.Branches().Count.Should().Be(branches, "no branch is created for a refused start");
    }

    [Fact]
    public async Task Start_refused_when_the_host_cannot_say_whether_the_branch_is_protected()
    {
        var solution = await BoundSolutionAsync("unknown");
        Host.ProtectedFlag = null;
        var message = await ErrorAsync(await SendAsync(HttpMethod.Post, "/sessions/" + solution, AdminOid), HttpStatusCode.Conflict);
        message.Should().Contain("the host cannot confirm that main is protected");
        (await SessionRowsAsync(solution)).Should().Be(0);
    }

    [Fact]
    public async Task Start_reports_an_unreachable_host_as_503_and_a_refused_credential_as_409()
    {
        var solution = await BoundSolutionAsync("hostdown");
        Host.Down = true;
        (await SendAsync(HttpMethod.Post, "/sessions/" + solution, AdminOid)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        Host.Down = false;
        Host.AuthRefused = true;
        (await ErrorAsync(await SendAsync(HttpMethod.Post, "/sessions/" + solution, AdminOid), HttpStatusCode.Conflict)).Should().Contain("credential").And.NotContain(Token);
        (await SessionRowsAsync(solution)).Should().Be(0);
    }

    [Fact]
    public async Task Start_refused_while_a_session_is_active_and_names_its_owner_and_time()
    {
        var solution = await BoundSolutionAsync("twice");
        var holder = await UserWithAsync(PrivilegeNames.GitSession);
        var first = await StartOkAsync(solution, holder);
        var branches = Host.Branches().Count;

        var message = await ErrorAsync(await SendAsync(HttpMethod.Post, "/sessions/" + solution, AdminOid), HttpStatusCode.Conflict);
        message.Should().Contain(first["owner"]!.GetValue<string>()).And.Contain(first["startedOn"]!.GetValue<DateTime>().ToString("yyyy-MM-dd HH:mm"));
        (await SessionRowsAsync(solution)).Should().Be(1);
        Host.Branches().Count.Should().Be(branches);
    }

    [Fact]
    public async Task Concurrent_start_one_wins()
    {
        var solution = await BoundSolutionAsync("race");
        var holders = new[] { await UserWithAsync(PrivilegeNames.GitSession), await UserWithAsync(PrivilegeNames.GitSession), AdminOid };
        var responses = await Task.WhenAll(holders.Select(oid => Task.Run(() => SendAsync(HttpMethod.Post, "/sessions/" + solution, oid))));

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).Should().Be(1, string.Join(" | ", await Task.WhenAll(responses.Select(r => r.Content.ReadAsStringAsync()))));
        responses.Count(r => r.StatusCode == HttpStatusCode.Conflict).Should().Be(2);
        (await SessionRowsAsync(solution)).Should().Be(1);
        foreach (var loser in responses.Where(r => r.StatusCode == HttpStatusCode.Conflict))
            (await JsonAsync(loser, HttpStatusCode.Conflict))["error"]!["message"]!.GetValue<string>().Should().Contain("edit session started by");
    }

    // ---- the change hook -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Role_change_enqueues_one_pending_row()
    {
        var solution = await BoundSolutionAsync("hook");
        await StartOkAsync(solution);
        (await QueueAsync(solution)).Should().BeEmpty();

        var role = await CreateRoleInAsync(solution);
        var rows = await QueueAsync(solution);
        rows.Should().ContainSingle().Which.State.Should().Be(GitQueueStates.Pending);

        // Further changes coalesce into the pending row.
        await RenameRoleAsync(role);
        await RenameRoleAsync(role);
        (await QueueAsync(solution)).Should().ContainSingle().Which.QueueId.Should().Be(rows[0].QueueId);
        (await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid), HttpStatusCode.OK))["pending"]!.GetValue<int>().Should().Be(1);
    }

    /// <summary>Takes the pending row of the active session of the solution (as the worker does): the next change must queue a new one.</summary>
    private async Task ClaimPendingAsync(string solution)
    {
        var claimed = await InSessionAsync(async s =>
        {
            var session = (await new GitSessionStore().GetActiveAsync(s, (await new GitBindingStore().GetAsync(s, solution, default))!.SolutionId, default))!;
            return await new GitCommitQueueStore().ClaimNextAsync(s, session.SessionId, default);
        });
        claimed.Should().NotBeNull("a pending row was expected before the change");
    }

    private async Task AssertNewPendingAfterClaimAsync(string solution, Func<Task> change)
    {
        await ClaimPendingAsync(solution);
        (await QueueAsync(solution)).Select(r => r.State).Should().Equal(GitQueueStates.Running);
        await change();
        (await QueueAsync(solution)).Select(r => r.State).Should().Equal(GitQueueStates.Running, GitQueueStates.Pending);
    }

    [Fact]
    public async Task Removal_of_a_component_from_the_solution_enqueues_a_new_row()
    {
        var solution = await BoundSolutionAsync("remove");
        var role = await CreateRoleInAsync(solution);
        await StartOkAsync(solution);
        await RenameRoleAsync(role);
        await AssertNewPendingAfterClaimAsync(solution, () => TestServices.NewOrganizationService(Services, AdminOid).ExecuteAsync(
            new RemoveSolutionComponentRequest { ComponentId = role, ComponentType = ComponentType.Role, SolutionUniqueName = solution }));
    }

    [Fact]
    public async Task Deletion_of_a_component_enqueues_a_new_row()
    {
        var solution = await BoundSolutionAsync("delete");
        var role = await CreateRoleInAsync(solution);
        await StartOkAsync(solution);
        await RenameRoleAsync(role);
        await AssertNewPendingAfterClaimAsync(solution, () => TestServices.NewOrganizationService(Services, AdminOid).DeleteAsync("role", role));
    }

    [Fact]
    public async Task Web_resource_content_update_through_the_web_api_enqueues_a_row()
    {
        var solution = await BoundSolutionAsync("webres");
        var service = TestServices.NewOrganizationService(Services, AdminOid);
        var create = new Microsoft.Xrm.Sdk.Messages.CreateRequest
        {
            Target = new Entity("webresource")
            {
                ["name"] = "gs_/" + _tag + ".js", ["displayname"] = "script", ["webresourcetype"] = new OptionSetValue(3),
                ["content"] = Convert.ToBase64String("/* one */"u8.ToArray()),
            },
        };
        create["SolutionUniqueName"] = solution;
        var id = (Guid)(await service.ExecuteAsync(create)).Results["id"];
        await StartOkAsync(solution);
        await RenameRoleAsync(await CreateRoleInAsync(solution));

        await AssertNewPendingAfterClaimAsync(solution, async () =>
            (await PatchAsync($"webresourceset({id})", new { content = Convert.ToBase64String("/* two */"u8.ToArray()) })).StatusCode.Should().Be(HttpStatusCode.NoContent));
    }

    [Fact]
    public async Task Form_save_through_the_web_api_enqueues_a_row()
    {
        var solution = await BoundSolutionAsync("form");
        var service = TestServices.NewOrganizationService(Services, AdminOid);
        var create = new Microsoft.Xrm.Sdk.Messages.CreateRequest
        {
            Target = new Entity("systemform")
            {
                ["name"] = "Form " + _tag, ["objecttypecode"] = "account", ["type"] = new OptionSetValue(2), ["formxml"] = "<form><tabs /></form>",
            },
        };
        create["SolutionUniqueName"] = solution;
        var id = (Guid)(await service.ExecuteAsync(create)).Results["id"];
        await StartOkAsync(solution);
        await RenameRoleAsync(await CreateRoleInAsync(solution));

        await AssertNewPendingAfterClaimAsync(solution, async () =>
            (await PatchAsync($"systemforms({id})", new { formxml = "<form><tabs><tab name=\"x\" /></tabs></form>" })).StatusCode.Should().Be(HttpStatusCode.NoContent));
    }

    /// <summary>
    /// A table created in the solution (behavior 0: its columns, forms and views are exported with it) and, outside the solution, one column and
    /// one main form of it (tracked only in <c>Default</c>); returns the table's logical name, the column and the form id.
    /// </summary>
    private async Task<(string Table, string Column, Guid Form)> TableWithSubcomponentsAsync(string solution)
    {
        var service = TestServices.NewOrganizationService(Services, AdminOid);
        var table = ("new_" + _tag + Guid.NewGuid().ToString("N")[..4]).ToLowerInvariant();
        var createTable = new Microsoft.Xrm.Sdk.Messages.CreateEntityRequest
        {
            Entity = TestHelpers.Entity(table, table, "Table " + table),
            PrimaryAttribute = new Microsoft.Xrm.Sdk.Metadata.StringAttributeMetadata
            {
                LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = TestHelpers.Label("Name"),
            },
            SolutionUniqueName = solution,
        };
        await service.ExecuteAsync(createTable);
        _tables.Add(table);
        const string column = "new_note";
        await service.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.CreateAttributeRequest
        {
            EntityName = table,
            Attribute = new Microsoft.Xrm.Sdk.Metadata.StringAttributeMetadata
            {
                LogicalName = column, SchemaName = "new_Note", MaxLength = 100, DisplayName = TestHelpers.Label("Note"),
            },
        });
        var form = await service.CreateAsync(new Entity("systemform")
        {
            ["name"] = "Form " + _tag, ["objecttypecode"] = table, ["type"] = new OptionSetValue(2), ["formxml"] = "<form><tabs /></form>",
        });
        // Only the table is a component of the solution: the column and the form are in Default alone.
        var held = await ScalarAsync($"""
            SELECT COUNT(*) FROM data.solutioncomponent c JOIN data.solution s ON s.solutionid = c.solutionid
            WHERE s.uniquename = @s AND c.objectid = @form
            """, ("@s", solution), ("@form", form));
        held.Should().Be(0, "the form is not a component of the solution of its own");
        return (table, column, form);
    }

    [Fact]
    public async Task Form_of_a_table_held_with_its_subcomponents_enqueues_without_solution_name()
    {
        var solution = await BoundSolutionAsync("tblform");
        var (_, _, form) = await TableWithSubcomponentsAsync(solution);
        await StartOkAsync(solution);
        await RenameRoleAsync(await CreateRoleInAsync(solution));

        await AssertNewPendingAfterClaimAsync(solution, async () =>
            (await PatchAsync($"systemforms({form})", new { formxml = "<form><tabs><tab name=\"x\" /></tabs></form>" })).StatusCode.Should().Be(HttpStatusCode.NoContent));
    }

    [Fact]
    public async Task Column_of_a_table_held_with_its_subcomponents_enqueues_without_solution_name()
    {
        var solution = await BoundSolutionAsync("tblcol");
        var (table, column, _) = await TableWithSubcomponentsAsync(solution);
        await StartOkAsync(solution);
        await RenameRoleAsync(await CreateRoleInAsync(solution));

        await AssertNewPendingAfterClaimAsync(solution, () => TestServices.NewOrganizationService(Services, AdminOid).ExecuteAsync(
            new Microsoft.Xrm.Sdk.Messages.UpdateAttributeRequest
            {
                EntityName = table,
                Attribute = new Microsoft.Xrm.Sdk.Metadata.StringAttributeMetadata { LogicalName = column, DisplayName = TestHelpers.Label("Note changed") },
            }));
    }

    [Fact]
    public async Task Deleted_column_of_a_table_held_with_its_subcomponents_enqueues()
    {
        var solution = await BoundSolutionAsync("tbldel");
        var (table, column, _) = await TableWithSubcomponentsAsync(solution);
        await StartOkAsync(solution);
        await RenameRoleAsync(await CreateRoleInAsync(solution));

        await AssertNewPendingAfterClaimAsync(solution, () => TestServices.NewOrganizationService(Services, AdminOid).ExecuteAsync(
            new Microsoft.Xrm.Sdk.Messages.DeleteAttributeRequest { EntityLogicalName = table, LogicalName = column }));
    }

    [Theory]
    [InlineData("referenced")]
    [InlineData("referencing")]
    [InlineData("manytomany")]
    public async Task Deleted_relationship_reports_both_of_its_tables_so_a_held_table_enqueues(string heldSide)
    {
        // The relationship is a component of no solution: only the table list passed to the sink can enqueue the row.
        var solution = await BoundSolutionAsync("reldel" + heldSide[..3]);
        var (held, _, _) = await TableWithSubcomponentsAsync(solution);
        var (other, _, _) = await TableWithSubcomponentsAsync(await CreateSolutionAsync("relout" + heldSide[..3]));
        var service = TestServices.NewOrganizationService(Services, AdminOid);
        var schemaName = "new_" + _tag + "rel" + Guid.NewGuid().ToString("N")[..4];
        if (heldSide == "manytomany")
        {
            await service.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.CreateManyToManyRequest
            {
                IntersectEntitySchemaName = schemaName,
                ManyToManyRelationship = new Microsoft.Xrm.Sdk.Metadata.ManyToManyRelationshipMetadata
                {
                    SchemaName = schemaName, Entity1LogicalName = other, Entity2LogicalName = held,
                },
            });
        }
        else
        {
            var (referenced, referencing) = heldSide == "referenced" ? (held, other) : (other, held);
            await service.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.CreateOneToManyRequest
            {
                OneToManyRelationship = new Microsoft.Xrm.Sdk.Metadata.OneToManyRelationshipMetadata
                {
                    SchemaName = schemaName, ReferencedEntity = referenced, ReferencingEntity = referencing,
                },
                Lookup = new Microsoft.Xrm.Sdk.Metadata.LookupAttributeMetadata
                {
                    LogicalName = "new_parent", SchemaName = "new_Parent", DisplayName = TestHelpers.Label("Parent"),
                },
            });
        }
        await StartOkAsync(solution);
        await RenameRoleAsync(await CreateRoleInAsync(solution));

        await AssertNewPendingAfterClaimAsync(solution, () => service.ExecuteAsync(
            new Microsoft.Xrm.Sdk.Messages.DeleteRelationshipRequest { Name = schemaName }));
    }

    [Fact]
    public async Task Form_of_a_table_outside_the_session_solution_enqueues_nothing()
    {
        var bound = await BoundSolutionAsync("tblin");
        var other = await CreateSolutionAsync("tblout");
        var (_, _, form) = await TableWithSubcomponentsAsync(other);
        await StartOkAsync(bound);

        (await PatchAsync($"systemforms({form})", new { formxml = "<form><tabs><tab name=\"y\" /></tabs></form>" })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await QueueAsync(bound)).Should().BeEmpty();
    }

    private Task<HttpResponseMessage> PatchAsync(string path, object body)
    {
        var req = new HttpRequestMessage(HttpMethod.Patch, "/api/data/v9.2/" + path) { Content = JsonContent.Create(body) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(AdminOid, fx.Inner.BaseUrl));
        return fx.KeyedClient.SendAsync(req);
    }

    [Fact]
    public async Task A_change_after_the_row_was_taken_queues_a_new_row()
    {
        var solution = await BoundSolutionAsync("running");
        await StartOkAsync(solution);
        var role = await CreateRoleInAsync(solution);
        var claimed = await InSessionAsync(async s =>
        {
            var session = (await new GitSessionStore().GetActiveAsync(s, (await new GitBindingStore().GetAsync(s, solution, default))!.SolutionId, default))!;
            return await new GitCommitQueueStore().ClaimNextAsync(s, session.SessionId, default);
        });
        claimed.Should().NotBeNull();
        await RenameRoleAsync(role);
        (await QueueAsync(solution)).Select(r => r.State).Should().Equal(GitQueueStates.Running, GitQueueStates.Pending);
    }

    [Fact]
    public async Task Change_outside_session_solution_enqueues_nothing()
    {
        var bound = await BoundSolutionAsync("inside");
        var other = await CreateSolutionAsync("outside");
        await StartOkAsync(bound);

        var inOther = await CreateRoleInAsync(other);
        var inNone = await CreateRoleInAsync(null);
        await RenameRoleAsync(inOther);
        await RenameRoleAsync(inNone);
        (await QueueAsync(bound)).Should().BeEmpty();
    }

    [Fact]
    public async Task Change_without_a_session_enqueues_nothing()
    {
        var solution = await BoundSolutionAsync("idle");
        await RenameRoleAsync(await CreateRoleInAsync(solution));
        (await ScalarAsync("SELECT COUNT(*) FROM meta.git_commit_queue q JOIN meta.git_session s ON s.sessionid = q.sessionid JOIN meta.git_binding b ON b.solutionid = s.solutionid WHERE b.solution = @s", ("@s", solution)))
            .Should().Be(0);
    }

    [Fact]
    public async Task A_component_in_two_locked_solutions_enqueues_for_both()
    {
        var a = await BoundSolutionAsync("twoa");
        var b = await BoundSolutionAsync("twob");
        var role = await CreateRoleInAsync(a);
        await TestServices.NewOrganizationService(Services, AdminOid).ExecuteAsync(new AddSolutionComponentRequest
        {
            ComponentId = role, ComponentType = ComponentType.Role, SolutionUniqueName = b, AddRequiredComponents = false,
        });
        await StartOkAsync(a);
        await StartOkAsync(b);

        await RenameRoleAsync(role);
        (await QueueAsync(a)).Should().ContainSingle().Which.State.Should().Be(GitQueueStates.Pending);
        (await QueueAsync(b)).Should().ContainSingle().Which.State.Should().Be(GitQueueStates.Pending);
    }

    [Fact]
    public async Task The_change_and_its_row_commit_together()
    {
        var solution = await BoundSolutionAsync("tx");
        await StartOkAsync(solution);
        var tracker = Services.GetRequiredService<Xrmd.Solution.SolutionComponentTracker>();
        var solutionId = await InSessionAsync(async s => (await new GitBindingStore().GetAsync(s, solution, default))!.SolutionId);
        // The changes are the session owner's (plan X.17c).
        using var caller = GitCallerScope.Begin((await TestServices.CallerAsync(Services, AdminOid)).UserId, GitCallerKind.User);

        // A rolled back change leaves no row, a committed one leaves one; on PostgreSQL the hook never aborts the caller's transaction.
        await using (var conn = await Factory.OpenAsync(default))
        await using (var tx = await conn.BeginTransactionAsync(default))
        {
            var s = new DataSession(conn, tx);
            await tracker.AddAsync(s, solutionId, ComponentType.Role, Guid.NewGuid(), null, default);
            await tracker.AddAsync(s, solutionId, ComponentType.Role, Guid.NewGuid(), null, default);
            await tx.RollbackAsync(default);
        }
        (await QueueAsync(solution)).Should().BeEmpty();

        await using (var conn = await Factory.OpenAsync(default))
        await using (var tx = await conn.BeginTransactionAsync(default))
        {
            var s = new DataSession(conn, tx);
            await tracker.AddAsync(s, solutionId, ComponentType.Role, Guid.NewGuid(), null, default);
            await tracker.AddAsync(s, solutionId, ComponentType.Role, Guid.NewGuid(), null, default);
            await tx.CommitAsync(default);
        }
        (await QueueAsync(solution)).Should().ContainSingle();
    }

    // ---- break ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Break_is_admin_only_and_logged()
    {
        var solution = await BoundSolutionAsync("break");
        var holder = await UserWithAsync(PrivilegeNames.GitSession);
        var owner = await StartOkAsync(solution, holder);
        // The holder's change (plan X.17c: anyone else, an administrator too, is refused by the lock).
        using (GitCallerScope.Begin(owner["ownerId"]!.GetValue<Guid>(), GitCallerKind.User))
            await RenameRoleAsync(await CreateRoleInAsync(solution));

        foreach (var oid in new[] { holder, await UserWithAsync(null) })
            (await SendAsync(HttpMethod.Post, "/sessions/" + solution + "/break", oid)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await SendAsync(HttpMethod.Post, "/sessions/" + solution + "/break", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid)).StatusCode.Should().Be(HttpStatusCode.OK, "a refused break changes nothing");

        var broken = await JsonAsync(await SendAsync(HttpMethod.Post, "/sessions/" + solution + "/break", AdminOid), HttpStatusCode.OK);
        broken["state"]!.GetValue<string>().Should().Be("broken");
        broken["previousOwner"]!.GetValue<string>().Should().Be(owner["owner"]!.GetValue<string>());

        // The status shows the last session once it has ended (task 7): its state is broken.
        (await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid), HttpStatusCode.OK))["state"]!.GetValue<string>().Should().Be("broken");
        var rows = await InSessionAsync(async s =>
        {
            var binding = (await new GitBindingStore().GetAsync(s, solution, default))!;
            await using var cmd = s.Command("SELECT q.state FROM meta.git_commit_queue q JOIN meta.git_session g ON g.sessionid = q.sessionid WHERE g.solutionid = @id AND g.state = 'broken'");
            cmd.AddParameter("@id", DbType.Guid, binding.SolutionId);
            var states = new List<string>();
            await using var rd = await cmd.ExecuteReaderAsync(CancellationToken.None);
            while (await rd.ReadAsync(default)) states.Add(rd.GetString(0));
            return states;
        });
        rows.Should().Equal(GitQueueStates.Failed);

        var events = (await MyEventsAsync()).Where(e => e.Kind == GitEventKinds.LockBreak).ToList();
        events.Should().ContainSingle(e => e.Solution == solution).Which.Detail.Should().Contain(owner["owner"]!.GetValue<string>());

        // The lock is free again: the next session starts, and a break without a session is a 404.
        (await SendAsync(HttpMethod.Post, "/sessions/" + solution + "/break", AdminOid)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await StartOkAsync(solution);
    }

    // ---- unbind --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Unbind_refused_while_session_active()
    {
        var solution = await BoundSolutionAsync("unbind");
        await StartOkAsync(solution);

        var message = await ErrorAsync(await SendAsync(HttpMethod.Delete, "/bindings/" + solution, AdminOid), HttpStatusCode.Conflict);
        message.Should().Contain("active");
        (await SessionRowsAsync(solution)).Should().Be(1, "the session survived the refused unbind");
        (await SendAsync(HttpMethod.Get, "/bindings/" + solution, AdminOid)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await SendAsync(HttpMethod.Post, "/sessions/" + solution + "/break", AdminOid)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SendAsync(HttpMethod.Delete, "/bindings/" + solution, AdminOid)).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }
}
