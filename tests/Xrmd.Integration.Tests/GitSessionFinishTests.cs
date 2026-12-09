using System.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin.Git;
using Xrmd.Admin.Git.Hosts;
using Xrmd.Integration.Tests.Git;
using Xrmd.Metadata;
using Xrmd.Security;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>Plan X.17b, task 7: finishing an edit session (the pull request, conflicts, refusals) against the in-memory host, on the run's engine.</summary>
public sealed class GitSessionFinishTests(GitSessionFixture fx) : GitSessionFinishTestsBase(fx), IClassFixture<GitSessionFixture>;

/// <summary>The same tests on PostgreSQL.</summary>
[Trait("Category", "Postgres")]
public sealed class GitSessionFinishPostgresTests(GitSessionPostgresFixture fx) : GitSessionFinishTestsBase(fx), IClassFixture<GitSessionPostgresFixture>;

/// <summary>Tests that need no database: the host interface has no way to merge.</summary>
public sealed class GitNoMergeTests
{
    [Fact]
    public void No_code_path_calls_a_merge()
    {
        Func<string, bool> forbidden = name =>
            name.Contains("Merge", StringComparison.OrdinalIgnoreCase) || name.Contains("Complete", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Approve", StringComparison.OrdinalIgnoreCase);

        var members = typeof(IGitHostClient).GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        members.Should().NotBeEmpty();
        members.Select(m => m.Name).Should().NotContain(n => forbidden(n), "a person merges, completes or approves a pull request on the host");

        // Nor do the clients that implement it expose such a member.
        var clients = typeof(IGitHostClient).Assembly.GetTypes().Where(t => typeof(IGitHostClient).IsAssignableFrom(t) && t is { IsClass: true, IsAbstract: false }).ToList();
        clients.Should().HaveCountGreaterThanOrEqualTo(3);
        foreach (var client in clients)
            client.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Select(m => m.Name).Should().NotContain(n => forbidden(n), client.Name + " must not merge, complete or approve");
    }

    [Fact]
    public void No_host_client_names_a_merge_endpoint()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        var hosts = Path.Combine(dir!.FullName, "src", "Xrmd.Admin", "Git", "Hosts");
        var files = Directory.GetFiles(hosts, "*.cs");
        files.Should().NotBeEmpty();
        // GitHub /merges and /pulls/{n}/merge, GitLab /merge_requests/{iid}/merge, Azure DevOps completion (completionOptions, autoCompleteSetBy,
        // status completed). The creation of a merge request ("merge_requests") is allowed.
        string[] forbidden = ["/merges", "/merge\"", "/merge?", "\"merge\"", "completionOptions", "autoCompleteSetBy", "\"completed\""];
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (var needle in forbidden)
                text.Should().NotContain(needle, $"{Path.GetFileName(file)} must not call a host merge endpoint");
        }
    }
}

public abstract class GitSessionFinishTestsBase(GitSessionFixture fx) : IAsyncLifetime
{
    private const string Token = "ghp_SECRET_token_value_0123456789";
    private const string PlantedToken = "ghp_PLANTEDsecretPLANTEDsecret0123456789";

    private readonly string _tag = "gf" + Guid.NewGuid().ToString("N")[..8];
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
        Reset();
    }

    public async Task DisposeAsync()
    {
        Reset();
        await ExecAsync("DELETE FROM meta.git_binding WHERE solution LIKE @p", ("@p", _tag + "%"));
        await ExecAsync("DELETE FROM meta.git_event WHERE eventid > @b", ("@b", _eventBaseline));
    }

    private void Reset()
    {
        Host.ProtectedFlag = true;
        Host.Down = false;
        Host.AuthRefused = false;
        Host.BeforeCommit = null;
        Host.AfterCommit = null;
        Host.BeforeOpenPullRequest = null;
        Host.PullRequestUrl = null;
    }

    private async Task<string> BoundSolutionAsync(string suffix)
    {
        var name = _tag + "_" + suffix;
        await TestServices.NewOrganizationService(Services, AdminOid).CreateAsync(new Entity("solution")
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

    private async Task<GitSession> StartAsync(string solution, Guid? oid = null)
    {
        await JsonAsync(await SendAsync(HttpMethod.Post, "/sessions/" + solution, oid ?? AdminOid), HttpStatusCode.Created);
        return (await SessionAsync(solution))!;
    }

    private Task<HttpResponseMessage> FinishAsync(string solution, Guid? oid = null, bool withConflicts = false) =>
        SendAsync(HttpMethod.Post, $"/sessions/{solution}/finish" + (withConflicts ? "?withConflicts=true" : ""), oid ?? AdminOid);

    private async Task<JsonNode> StatusAsync(string solution) =>
        await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid), HttpStatusCode.OK);

    /// <summary>The newest session of the solution, whatever its state.</summary>
    private Task<GitSession?> SessionAsync(string solution) =>
        InSessionAsync(async s =>
        {
            var binding = (await new GitBindingStore().GetAsync(s, solution, default))!;
            await using var cmd = s.Command("SELECT sessionid FROM meta.git_session WHERE solutionid = @id ORDER BY startedon DESC");
            cmd.AddParameter("@id", DbType.Guid, binding.SolutionId);
            var id = await cmd.ExecuteScalarAsync(default);
            return id is Guid g ? await new GitSessionStore().GetAsync(s, g, default) : null;
        });

    private Task<IReadOnlyList<GitEvent>> MyEventsAsync() =>
        InSessionAsync(async s => (IReadOnlyList<GitEvent>)(await new GitEventLog().ListAsync(s, null, 1000, default))
            .Where(e => e.EventId > _eventBaseline).OrderBy(e => e.EventId).ToList());

    /// <summary>A worker built from the keyed host's services: its finisher is the real one.</summary>
    private GitCommitProcessor NewWorker() => ActivatorUtilities.CreateInstance<GitCommitProcessor>(Services);

    private async Task<Guid> CreateRoleInAsync(string solution, string? name = null)
    {
        var bu = await InSessionAsync(async s => (await s.RootBusinessUnitAsync(default))!.Value.BusinessUnitId);
        var request = new Microsoft.Xrm.Sdk.Messages.CreateRequest
        {
            Target = new Entity("role") { ["name"] = name ?? "Role " + Guid.NewGuid().ToString("N")[..8], ["businessunitid"] = new EntityReference("businessunit", bu) },
        };
        request["SolutionUniqueName"] = solution;
        return (Guid)(await TestServices.NewOrganizationService(Services, AdminOid).ExecuteAsync(request)).Results["id"];
    }

    private async Task<Guid> CreateWebResourceInAsync(string solution, string content)
    {
        var create = new Microsoft.Xrm.Sdk.Messages.CreateRequest
        {
            Target = new Entity("webresource")
            {
                ["name"] = "gf_/" + _tag + "/config.js", ["displayname"] = "config", ["webresourcetype"] = new OptionSetValue(3),
                ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)),
            },
        };
        create["SolutionUniqueName"] = solution;
        return (Guid)(await TestServices.NewOrganizationService(Services, AdminOid).ExecuteAsync(create)).Results["id"];
    }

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

    /// <summary>Starts a session, adds a role and commits it on the session branch; returns the session as stored.</summary>
    private async Task<GitSession> EditedSessionAsync(string solution, Guid? oid = null)
    {
        await StartAsync(solution, oid);
        await CreateRoleInAsync(solution);
        (await NewWorker().RunOnceAsync(default)).Should().Be(1);
        return (await SessionAsync(solution))!;
    }

    /// <summary>The files the session branch changed under the solution's folder since its base.</summary>
    private IReadOnlyList<string> SessionPaths(GitSession session, string solution) =>
        Host.Files(session.Branch).Keys.Where(p => p.StartsWith($"src/{solution}/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();

    /// <summary>The finish retry of the solution's session is due now (as if its backoff had passed).</summary>
    private async Task DueAsync(string solution)
    {
        var session = (await SessionAsync(solution))!;
        session.FinishRetryOn.Should().NotBeNull("a retry was scheduled");
        await ExecAsync("UPDATE meta.git_session SET finishretryon = NULL WHERE sessionid = @id", ("@id", session.SessionId));
    }

    private async Task<string> RefusedErrorAsync(string solution)
    {
        var status = await StatusAsync(solution);
        status["state"]!.GetValue<string>().Should().Be("active");
        return status["lastError"]!.GetValue<string>();
    }

    // ---- finish --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Finish_opens_one_squashed_pr_from_main_head()
    {
        var solution = await BoundSolutionAsync("squash");
        var session = await EditedSessionAsync(solution);
        await CreateRoleInAsync(solution);
        (await NewWorker().RunOnceAsync(default)).Should().Be(1);
        var mainHead = Host.Head("main")!;
        var sessionHead = Host.Head(session.Branch)!;
        Host.Commit(sessionHead).Parent.Should().NotBe(session.BaseCommit, "two per-save commits are on the session branch");
        var prsBefore = Host.PullRequests.Count;

        var accepted = await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        accepted["state"]!.GetValue<string>().Should().Be("finishing");
        (await StatusAsync(solution))["state"]!.GetValue<string>().Should().Be("finishing");
        (await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted))["state"]!.GetValue<string>().Should().Be("finishing", "a finish of a finishing session is accepted again");

        await NewWorker().RunOnceAsync(default);

        var pr = Host.PullRequests.Should().HaveCount(prsBefore + 1).And.Subject.Last();
        pr.Source.Should().Be(session.Branch + "-pr");
        pr.Target.Should().Be("main");
        var status = await StatusAsync(solution);
        var owner = status["owner"]!.GetValue<string>();
        pr.Title.Should().Be($"{solution}: edit session by {owner}");
        var paths = SessionPaths(session, solution);
        paths.Should().NotBeEmpty();
        foreach (var path in paths) pr.Body.Should().Contain(path);
        pr.Body.Should().Contain(owner);

        // One commit on top of main's head, holding the session's net changes; main is never written.
        var prHead = Host.Head(session.Branch + "-pr")!;
        var commit = Host.Commit(prHead);
        commit.Parent.Should().Be(mainHead);
        commit.Message.Should().StartWith($"{solution}: edit session by {owner}").And.Contain("Signed-off-by: ");
        Host.Head("main").Should().Be(mainHead);
        var prFiles = Host.Files(session.Branch + "-pr");
        foreach (var path in paths) prFiles[path].Should().Equal(Host.Files(session.Branch)[path]);

        status["state"]!.GetValue<string>().Should().Be("finished");
        status["pullRequest"]!.GetValue<string>().Should().Be(pr.Url.AbsoluteUri);
        var finish = (await MyEventsAsync()).Where(e => e.Kind == GitEventKinds.Finish && e.Solution == solution).ToList();
        finish.Should().ContainSingle().Which.Detail.Should().Contain(pr.Url.AbsoluteUri);

        // Idempotent: the finisher called again (a restart) opens nothing more.
        await Services.GetRequiredService<IGitSessionFinisher>().CompleteAsync(session.SessionId, default);
        await NewWorker().RunOnceAsync(default);
        Host.PullRequests.Should().HaveCount(prsBefore + 1);
        Host.Head(session.Branch + "-pr").Should().Be(prHead);
    }

    [Fact]
    public async Task Main_moved_without_overlap_is_merged_in()
    {
        var solution = await BoundSolutionAsync("moved");
        var session = await EditedSessionAsync(solution);
        var paths = SessionPaths(session, solution);
        var mainHead = Host.ForeignPush("main", new Dictionary<string, byte[]?>
        {
            ["README.md"] = "# changed on main\n"u8.ToArray(),
            [$"src/{solution}/notes.txt"] = "main's own file\n"u8.ToArray(),
        });

        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);

        (await StatusAsync(solution))["state"]!.GetValue<string>().Should().Be("finished");
        var prBranch = session.Branch + "-pr";
        Host.Commit(Host.Head(prBranch)!).Parent.Should().Be(mainHead);
        var files = Host.Files(prBranch);
        Encoding.UTF8.GetString(files["README.md"]).Should().Be("# changed on main\n");
        files.Should().ContainKey($"src/{solution}/notes.txt", "a file main added is not taken away by the session");
        foreach (var path in paths) files[path].Should().Equal(Host.Files(session.Branch)[path]);
        Host.PullRequests.Last().Source.Should().Be(prBranch);
    }

    [Fact]
    public async Task Overlap_is_a_conflict_listing_paths_and_keeps_lock()
    {
        var solution = await BoundSolutionAsync("overlap");
        var session = await EditedSessionAsync(solution);
        var path = SessionPaths(session, solution).First(p => p.EndsWith(".xml", StringComparison.Ordinal) && !p.EndsWith("Solution.xml", StringComparison.Ordinal));
        Host.ForeignPush("main", new Dictionary<string, byte[]?> { [path] = "<different/>"u8.ToArray() });
        var prs = Host.PullRequests.Count;

        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);

        Host.PullRequests.Should().HaveCount(prs);
        Host.Head(session.Branch + "-pr").Should().BeNull();
        var status = await StatusAsync(solution);
        status["state"]!.GetValue<string>().Should().Be("active");
        status["conflicts"]!.AsArray().Select(c => c!.GetValue<string>()).Should().Contain(path);
        status["lastError"]!.GetValue<string>().Should().Contain("conflict");
        (await MyEventsAsync()).Should().Contain(e => e.Kind == GitEventKinds.Finish && e.Solution == solution && e.Detail.Contains(path));

        // The lock is kept: nobody else starts a session.
        (await SendAsync(HttpMethod.Post, "/sessions/" + solution, AdminOid)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_refusal_after_a_removed_secret_shows_its_own_reason()
    {
        var solution = await BoundSolutionAsync("heldconf");
        var session = await StartAsync(solution);
        var resource = await CreateWebResourceInAsync(solution, $"var t = '{PlantedToken}';\n");
        await NewWorker().RunOnceAsync(default);
        await TestServices.NewOrganizationService(Services, AdminOid).UpdateAsync(new Entity("webresource", resource)
        {
            ["content"] = Convert.ToBase64String("var config = {};\n"u8.ToArray()),
        });
        (await NewWorker().RunOnceAsync(default)).Should().Be(1);
        var path = SessionPaths(session, solution).First(p => p.EndsWith(".xml", StringComparison.Ordinal) && !p.EndsWith("Solution.xml", StringComparison.Ordinal));
        Host.ForeignPush("main", new Dictionary<string, byte[]?> { [path] = "<different/>"u8.ToArray() });

        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);

        var error = await RefusedErrorAsync(solution);
        error.Should().StartWith("Finish refused:").And.Contain("conflict").And.NotContain("A secret was found");
        (await StatusAsync(solution))["held"]!.GetValue<int>().Should().Be(0);
    }

    [Fact]
    public async Task With_conflicts_opens_pr_from_session_branch()
    {
        var solution = await BoundSolutionAsync("withconf");
        var session = await EditedSessionAsync(solution);
        var path = SessionPaths(session, solution).First(p => p.EndsWith(".xml", StringComparison.Ordinal) && !p.EndsWith("Solution.xml", StringComparison.Ordinal));
        var mainHead = Host.ForeignPush("main", new Dictionary<string, byte[]?> { [path] = "<different/>"u8.ToArray() });
        var sessionHead = Host.Head(session.Branch);

        await JsonAsync(await FinishAsync(solution, withConflicts: true), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);

        var pr = Host.PullRequests.Last();
        pr.Source.Should().Be(session.Branch);
        pr.Target.Should().Be("main");
        Host.Head(session.Branch + "-pr").Should().BeNull("the per-save branch is proposed as it is");
        Host.Head(session.Branch).Should().Be(sessionHead, "nothing is overwritten");
        Host.Head("main").Should().Be(mainHead);
        var status = await StatusAsync(solution);
        status["state"]!.GetValue<string>().Should().Be("finished");
        status["pullRequest"]!.GetValue<string>().Should().Be(pr.Url.AbsoluteUri);
        status["conflicts"]!.AsArray().Select(c => c!.GetValue<string>()).Should().Contain(path);
    }

    [Fact]
    public async Task Secret_blocks_finish()
    {
        var solution = await BoundSolutionAsync("secret");
        var session = await StartAsync(solution);
        await CreateWebResourceInAsync(solution, $"var config = {{\n  token: '{PlantedToken}'\n}};\n");
        var prs = Host.PullRequests.Count;

        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);

        Host.PullRequests.Should().HaveCount(prs);
        Host.Head(session.Branch).Should().Be(session.BaseCommit, "nothing was pushed");
        var text = await (await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid)).Content.ReadAsStringAsync();
        text.Should().NotContain(PlantedToken);
        var status = JsonNode.Parse(text)!;
        status["state"]!.GetValue<string>().Should().Be("active", "the finish is refused and the session goes on");
        status["lastError"]!.GetValue<string>().Should().Contain("secret").And.Contain("line 2");

        // While the newest snapshot holds the secret, a finish is refused at once.
        (await FinishAsync(solution)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var events = await MyEventsAsync();
        events.Should().Contain(e => e.Kind == GitEventKinds.Finish && e.Solution == solution && e.Detail.Contains("secret"));
        events.Should().NotContain(e => e.Detail.Contains(PlantedToken));
    }

    [Fact]
    public async Task R6_mismatch_blocks_finish()
    {
        var solution = await BoundSolutionAsync("r6");
        await ExecAsync("UPDATE meta.git_binding SET appfile = @f WHERE solution = @s", ("@f", $"apps/{solution}/app.yaml"), ("@s", solution));
        var session = await EditedSessionAsync(solution);
        var prs = Host.PullRequests.Count;

        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);

        Host.PullRequests.Should().HaveCount(prs);
        Host.Head(session.Branch + "-pr").Should().BeNull();
        var status = await StatusAsync(solution);
        status["state"]!.GetValue<string>().Should().Be("active");
        status["lastError"]!.GetValue<string>().Should().Contain("R6").And.Contain(GitSnapshotBuilder.NotGeneratedPrefix.TrimEnd());
        (await MyEventsAsync()).Should().Contain(e => e.Kind == GitEventKinds.Finish && e.Solution == solution && e.Detail.Contains("R6"));
    }

    [Fact]
    public async Task Finish_by_other_non_admin_is_403()
    {
        var solution = await BoundSolutionAsync("other");
        var owner = await UserWithAsync(PrivilegeNames.GitSession);
        await StartAsync(solution, owner);

        foreach (var oid in new[] { await UserWithAsync(PrivilegeNames.GitSession), await UserWithAsync(null) })
            (await FinishAsync(solution, oid)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await SendAsync(HttpMethod.Post, $"/sessions/{solution}/finish", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await StatusAsync(solution))["state"]!.GetValue<string>().Should().Be("active", "a refused finish changes nothing");

        (await JsonAsync(await FinishAsync(solution, owner), HttpStatusCode.Accepted))["state"]!.GetValue<string>().Should().Be("finishing");

        // The administrator may finish someone else's session too; a solution without a session is a 404.
        var other = await BoundSolutionAsync("other2");
        await StartAsync(other, owner);
        (await FinishAsync(other)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await FinishAsync(await BoundSolutionAsync("none"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>Takes every privilege away from the roles of the user with that Entra object id.</summary>
    private async Task RevokePrivilegesAsync(Guid oid)
    {
        await ExecAsync("""
            DELETE FROM data.roleprivileges WHERE roleid IN (
                SELECT ur.roleid FROM data.systemuserroles ur JOIN data.systemuser u ON u.systemuserid = ur.systemuserid
                WHERE u.azureactivedirectoryobjectid = @oid)
            """, ("@oid", oid));
        Services.GetRequiredService<SecurityCache>().Invalidate();
    }

    [Fact]
    public async Task Owner_without_the_privilege_reads_and_finishes_own_session()
    {
        var solution = await BoundSolutionAsync("ownerread");
        var owner = await UserWithAsync(PrivilegeNames.GitSession);
        await StartAsync(solution, owner);
        await RevokePrivilegesAsync(owner);

        var status = await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution, owner), HttpStatusCode.OK);
        status["state"]!.GetValue<string>().Should().Be("active");
        (await JsonAsync(await FinishAsync(solution, owner), HttpStatusCode.Accepted))["state"]!.GetValue<string>().Should().Be("finishing");
        (await SendAsync(HttpMethod.Get, "/sessions/" + solution, owner)).StatusCode.Should().Be(HttpStatusCode.OK, "finish --wait polls the status");

        // Once the session has ended the owner still reads its result (it is the solution's last session).
        await NewWorker().RunOnceAsync(default);
        (await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution, owner), HttpStatusCode.OK))["state"]!.GetValue<string>().Should().Be("finished");
    }

    [Fact]
    public async Task Non_privileged_non_owner_gets_403_before_404()
    {
        var solution = await BoundSolutionAsync("stranger");
        var owner = await UserWithAsync(PrivilegeNames.GitSession);
        await StartAsync(solution, owner);
        var stranger = await UserWithAsync(null);
        var unbound = _tag + "_unbound";

        foreach (var name in new[] { solution, unbound, await BoundSolutionAsync("nosession") })
        {
            (await SendAsync(HttpMethod.Get, "/sessions/" + name, stranger)).StatusCode.Should().Be(HttpStatusCode.Forbidden, name);
            (await FinishAsync(name, stranger)).StatusCode.Should().Be(HttpStatusCode.Forbidden, name);
        }
        var message = (await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution, stranger), HttpStatusCode.Forbidden))["error"]!["message"]!.GetValue<string>();
        message.Should().Contain("owner");

        // A privilege holder who is not the owner reads every status, and still gets 404 where there is nothing to read.
        var holder = await UserWithAsync(PrivilegeNames.GitSession);
        (await SendAsync(HttpMethod.Get, "/sessions/" + solution, holder)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SendAsync(HttpMethod.Get, "/sessions/" + unbound, holder)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await FinishAsync(solution, holder)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "only the owner or an administrator finishes");
    }

    [Fact]
    public async Task Lock_released_after_pr()
    {
        var solution = await BoundSolutionAsync("lock");
        await EditedSessionAsync(solution);
        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);
        (await StatusAsync(solution))["state"]!.GetValue<string>().Should().Be("finished");

        await StartAsync(solution);
        (await StatusAsync(solution))["state"]!.GetValue<string>().Should().Be("active");
    }

    [Fact]
    public async Task Session_branch_kept()
    {
        var solution = await BoundSolutionAsync("kept");
        var session = await EditedSessionAsync(solution);
        var head = Host.Head(session.Branch);
        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);

        (await StatusAsync(solution))["state"]!.GetValue<string>().Should().Be("finished");
        Host.Head(session.Branch).Should().Be(head, "xrmverse never deletes the session branch");
        Host.Head(session.Branch + "-pr").Should().NotBeNull();
    }

    [Fact]
    public async Task Interrupted_finish_reuses_the_pr_branch_and_opens_one_pr()
    {
        var solution = await BoundSolutionAsync("resume");
        var session = await EditedSessionAsync(solution);
        var prs = Host.PullRequests.Count;
        Host.BeforeOpenPullRequest = () =>
        {
            Host.BeforeOpenPullRequest = null;
            throw new GitHostUnavailableException("down while opening the pull request");
        };

        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);
        (await StatusAsync(solution))["state"]!.GetValue<string>().Should().Be("finishing", "the host was down: the finish is retried");
        var prHead = Host.Head(session.Branch + "-pr");
        prHead.Should().NotBeNull();
        var waiting = (await SessionAsync(solution))!;
        waiting.PrCommit.Should().Be(prHead, "the commit of the -pr branch is recorded");
        waiting.PrParent.Should().Be(Host.Head("main"));

        await DueAsync(solution);
        await NewWorker().RunOnceAsync(default);
        (await StatusAsync(solution))["state"]!.GetValue<string>().Should().Be("finished");
        Host.Head(session.Branch + "-pr").Should().Be(prHead, "the branch of the first attempt already holds the changes");
        Host.PullRequests.Should().HaveCount(prs + 1);
    }

    [Fact]
    public async Task A_foreign_pr_branch_fails_the_finish_explicitly()
    {
        var solution = await BoundSolutionAsync("foreignpr");
        var session = await EditedSessionAsync(solution);
        await Host.CreateBranchAsync(session.Branch + "-pr", Host.Head("main")!, default);
        var foreign = Host.ForeignPush(session.Branch + "-pr", new Dictionary<string, byte[]?> { ["other.txt"] = "x"u8.ToArray() });
        var prs = Host.PullRequests.Count;

        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);

        Host.PullRequests.Should().HaveCount(prs);
        Host.Head(session.Branch + "-pr").Should().Be(foreign, "nothing is overwritten");
        var status = await StatusAsync(solution);
        status["state"]!.GetValue<string>().Should().Be("active");
        status["lastError"]!.GetValue<string>().Should().Contain(session.Branch + "-pr");
    }

    [Fact]
    public async Task Status_shows_the_last_session_after_it_ended()
    {
        var solution = await BoundSolutionAsync("ended");
        (await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid)).StatusCode.Should().Be(HttpStatusCode.NotFound, "no session yet");
        await StartAsync(solution);
        (await SendAsync(HttpMethod.Post, $"/sessions/{solution}/break", AdminOid)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await StatusAsync(solution))["state"]!.GetValue<string>().Should().Be("broken");
        (await FinishAsync(solution)).StatusCode.Should().Be(HttpStatusCode.NotFound, "a finish needs an open session");
    }

    [Fact]
    public async Task A_stale_pr_branch_holding_the_changes_and_more_is_refused()
    {
        var solution = await BoundSolutionAsync("stalepr");
        var session = await EditedSessionAsync(solution);
        var prBranch = session.Branch + "-pr";
        await Host.CreateBranchAsync(prBranch, Host.Head("main")!, default);
        var push = SessionPaths(session, solution).ToDictionary(p => p, p => (byte[]?)Host.Files(session.Branch)[p]);
        push[".github/workflows/ci.yml"] = "on: push\n"u8.ToArray();
        var stale = Host.ForeignPush(prBranch, push);
        var prs = Host.PullRequests.Count;

        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);

        Host.PullRequests.Should().HaveCount(prs);
        Host.Head(prBranch).Should().Be(stale, "nothing is overwritten");
        (await RefusedErrorAsync(solution)).Should().Contain($"Delete the branch '{prBranch}' on the host and finish again");
    }

    [Fact]
    public async Task A_recorded_pr_commit_whose_changes_moved_on_is_refused()
    {
        var solution = await BoundSolutionAsync("movedon");
        var session = await EditedSessionAsync(solution);
        var prBranch = session.Branch + "-pr";
        Host.BeforeOpenPullRequest = () =>
        {
            Host.BeforeOpenPullRequest = null;
            throw new GitHostAuthException("refused while opening the pull request");
        };
        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);
        (await RefusedErrorAsync(solution)).Should().Contain("credential");
        var recorded = Host.Head(prBranch);
        (await SessionAsync(solution))!.PrCommit.Should().Be(recorded);

        // The session changes again: the recorded -pr commit no longer is its net changes.
        await CreateRoleInAsync(solution);
        await NewWorker().RunOnceAsync(default);
        var prs = Host.PullRequests.Count;
        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);

        Host.PullRequests.Should().HaveCount(prs);
        Host.Head(prBranch).Should().Be(recorded);
        (await RefusedErrorAsync(solution)).Should().Contain($"Delete the branch '{prBranch}' on the host and finish again");
    }

    [Fact]
    public async Task A_lost_pr_commit_answer_is_recognized_and_reused()
    {
        var solution = await BoundSolutionAsync("lostpr");
        var session = await EditedSessionAsync(solution);
        var prBranch = session.Branch + "-pr";
        var mainHead = Host.Head("main");
        Host.AfterCommit = (request, _, _) =>
        {
            if (request.Branch != prBranch) return Task.CompletedTask;
            Host.AfterCommit = null;
            throw new GitHostUnavailableException("the answer of the commit was lost");
        };

        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);
        (await StatusAsync(solution))["state"]!.GetValue<string>().Should().Be("finishing");
        var landed = Host.Head(prBranch);
        landed.Should().NotBe(mainHead);
        (await SessionAsync(solution))!.PrCommit.Should().BeNull("the answer was lost");

        await DueAsync(solution);
        await NewWorker().RunOnceAsync(default);

        (await StatusAsync(solution))["state"]!.GetValue<string>().Should().Be("finished");
        Host.Head(prBranch).Should().Be(landed, "the commit that landed is reused");
        Host.Commit(landed!).Parent.Should().Be(mainHead, "one commit on top of main's head");
        Host.PullRequests.Last().Source.Should().Be(prBranch);
        Host.CommitRequests.Count(r => r.Branch == prBranch).Should().Be(1);
    }

    [Fact]
    public async Task Unexpected_error_returns_the_session_to_active()
    {
        var solution = await BoundSolutionAsync("unexpected");
        var session = await EditedSessionAsync(solution);
        Host.BeforeOpenPullRequest = () =>
        {
            Host.BeforeOpenPullRequest = null;
            throw new InvalidOperationException("an internal fault");
        };

        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);

        var error = await RefusedErrorAsync(solution);
        error.Should().StartWith("Finish failed: unexpected error").And.NotContain("an internal fault");
        (await MyEventsAsync()).Should().Contain(e => e.Kind == GitEventKinds.Finish && e.Solution == solution && e.Detail == "failed: unexpected error");

        // The next finish reuses the -pr commit it recorded and opens one pull request.
        var prs = Host.PullRequests.Count;
        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);
        (await StatusAsync(solution))["state"]!.GetValue<string>().Should().Be("finished");
        Host.PullRequests.Should().HaveCount(prs + 1);
        Host.CommitRequests.Count(r => r.Branch == session.Branch + "-pr").Should().Be(1);
    }

    [Fact]
    public async Task Neither_the_credential_nor_a_planted_secret_reaches_a_log_response_event_or_error()
    {
        // Values of this test only: nothing else can put them in the log.
        var token = "ghp_LOGTOKEN" + Guid.NewGuid().ToString("N");
        var planted = "ghp_LOGPLANTED" + Guid.NewGuid().ToString("N");
        var responses = new List<string>();
        async Task<string> Text(HttpResponseMessage r, HttpStatusCode expected)
        {
            var t = await r.Content.ReadAsStringAsync();
            r.StatusCode.Should().Be(expected, t);
            responses.Add(t);
            return t;
        }
        var errors = new List<string?>();
        async Task NoteErrorsAsync(string solution)
        {
            var status = JsonNode.Parse(await Text(await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid), HttpStatusCode.OK))!;
            errors.Add(status["lastError"]?.GetValue<string>());
            var session = (await SessionAsync(solution))!;
            errors.Add(session.LastError);
            errors.AddRange(await InSessionAsync(async s => (await new GitCommitQueueStore().ListAsync(s, session.SessionId, default)).Select(r => r.LastError).ToList()));
        }

        // Bind with the token, start, plant a secret: the row is held.
        var solution = _tag + "_nolog";
        await TestServices.NewOrganizationService(Services, AdminOid).CreateAsync(new Entity("solution")
        {
            ["uniquename"] = solution, ["friendlyname"] = solution, ["version"] = "1.0.0.0",
            ["publisherid"] = new EntityReference("publisher", SystemSeed.DefaultPublisherId),
        });
        await Text(await SendAsync(HttpMethod.Put, "/bindings/" + solution, AdminOid, new
        {
            remote = "https://github.com/acme/app.git", credential = new { kind = "token", token },
        }), HttpStatusCode.Created);
        await Text(await SendAsync(HttpMethod.Post, "/sessions/" + solution, AdminOid), HttpStatusCode.Created);
        var resource = await CreateWebResourceInAsync(solution, $"var config = {{\n  token: '{planted}'\n}};\n");
        await NewWorker().RunOnceAsync(default);
        (await SessionAsync(solution))!.LastError.Should().Contain("secret", "the planted value was found, or the checks below are vacuous");
        await NoteErrorsAsync(solution);
        await Text(await FinishAsync(solution), HttpStatusCode.Conflict);

        // The host refuses the credential once: the row fails, the credential is set again, the clean snapshot commits.
        Host.AuthRefused = true;
        await TestServices.NewOrganizationService(Services, AdminOid).UpdateAsync(new Entity("webresource", resource)
        {
            ["content"] = Convert.ToBase64String("var config = {};\n"u8.ToArray()),
        });
        await NewWorker().RunOnceAsync(default);
        await NoteErrorsAsync(solution);
        Host.AuthRefused = false;
        await Text(await SendAsync(HttpMethod.Put, $"/bindings/{solution}/credential", AdminOid, new { credential = new { kind = "token", token } }), HttpStatusCode.OK);
        (await NewWorker().RunOnceAsync(default)).Should().Be(1);
        await NoteErrorsAsync(solution);

        // Finish: the pull request is opened.
        await Text(await FinishAsync(solution), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);
        await NoteErrorsAsync(solution);
        (await SessionAsync(solution))!.State.Should().Be(GitSessionStates.Finished);
        await Text(await SendAsync(HttpMethod.Get, "/bindings/" + solution, AdminOid), HttpStatusCode.OK);
        await Text(await SendAsync(HttpMethod.Get, "/events?top=1000", AdminOid), HttpStatusCode.OK);

        Func<string?, bool> leaks = text => text is not null && (text.Contains(token, StringComparison.Ordinal) || text.Contains(planted, StringComparison.Ordinal));
        responses.Where(leaks).Should().BeEmpty();
        errors.Should().Contain(e => e != null && e.Contains("credential"), "the refused credential was reported, or the check is vacuous");
        errors.Where(leaks).Should().BeEmpty();
        var events = await MyEventsAsync();
        events.Should().Contain(e => e.Kind == GitEventKinds.SecretFound && e.Solution == solution);
        events.Where(e => leaks(e.Detail)).Should().BeEmpty();
        var log = Services.GetRequiredService<Xrmd.Admin.LogRingBuffer>().Query(Microsoft.Extensions.Logging.LogLevel.Trace, null, 5000);
        log.Should().Contain(e => e.Message.Contains("/authoring/git/sessions/" + solution), "the request log must hold the calls, or the check below is vacuous");
        log.Should().Contain(e => e.Category.Contains("Git") && e.Level >= Microsoft.Extensions.Logging.LogLevel.Warning, "the refused credential was logged");
        log.Where(e => leaks(e.Message) || leaks(e.Exception) || leaks(e.Category)).Should().BeEmpty();
    }

    /// <summary>The finisher of the keyed host (the one the worker calls), with its test seam.</summary>
    private GitSessionFinisher Finisher => (GitSessionFinisher)Services.GetRequiredService<IGitSessionFinisher>();

    [Fact]
    public async Task A_failure_after_the_pr_is_recorded_finishes_the_session_with_it()
    {
        var solution = await BoundSolutionAsync("afterpr");
        await EditedSessionAsync(solution);
        var prs = Host.PullRequests.Count;
        var failures = 1;
        Finisher.BeforeWrite = stage => stage == "finished" && failures-- > 0 ? throw new InvalidOperationException("database down") : Task.CompletedTask;
        try
        {
            await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
            await NewWorker().RunOnceAsync(default);
        }
        finally
        {
            Finisher.BeforeWrite = null;
        }

        Host.PullRequests.Should().HaveCount(prs + 1);
        var status = await StatusAsync(solution);
        status["state"]!.GetValue<string>().Should().Be("finished", "a recorded pull request is never reopened");
        status["pullRequest"]!.GetValue<string>().Should().Be(Host.PullRequests.Last().Url.AbsoluteUri);
        (await MyEventsAsync()).Where(e => e.Kind == GitEventKinds.Finish && e.Solution == solution).Should().ContainSingle()
            .Which.Detail.Should().Contain(Host.PullRequests.Last().Url.AbsoluteUri);
    }

    [Fact]
    public async Task A_recorded_pr_survives_a_failing_finish_and_the_next_pass_completes_it()
    {
        var solution = await BoundSolutionAsync("afterpr2");
        await EditedSessionAsync(solution);
        var prs = Host.PullRequests.Count;
        var worker = NewWorker();
        Finisher.BeforeWrite = stage => stage is "finished" or "refuse" ? throw new InvalidOperationException("database down") : Task.CompletedTask;
        try
        {
            await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
            await worker.RunOnceAsync(default);
        }
        finally
        {
            Finisher.BeforeWrite = null;
        }
        var waiting = (await SessionAsync(solution))!;
        waiting.State.Should().Be(GitSessionStates.Finishing, "the session is never reopened once its pull request is open");
        waiting.PullRequestUrl.Should().Be(Host.PullRequests.Last().Url.AbsoluteUri, "the recorded URL is kept");

        // The same worker calls the finisher again (a failed call stores no "already handed over" key): it completes through the recorded URL.
        await worker.RunOnceAsync(default);
        var status = await StatusAsync(solution);
        status["state"]!.GetValue<string>().Should().Be("finished");
        status["pullRequest"]!.GetValue<string>().Should().Be(waiting.PullRequestUrl);
        Host.PullRequests.Should().HaveCount(prs + 1);
    }

    [Fact]
    public async Task Unreachable_host_backs_off_and_shows_it()
    {
        var solution = await BoundSolutionAsync("backoff");
        await EditedSessionAsync(solution);
        var calls = 0;
        Host.BeforeOpenPullRequest = () =>
        {
            calls++;
            throw new GitHostUnavailableException("down");
        };

        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        var before = DateTime.UtcNow;
        await NewWorker().RunOnceAsync(default);
        var status = await StatusAsync(solution);
        status["state"]!.GetValue<string>().Should().Be("finishing");
        status["lastError"]!.GetValue<string>().Should().Contain("host unavailable, retrying");
        var waiting = (await SessionAsync(solution))!;
        waiting.FinishAttempts.Should().Be(1);
        waiting.FinishRetryOn.Should().BeCloseTo(before + TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10));
        calls.Should().Be(1);

        // Not before the backoff has passed.
        await NewWorker().RunOnceAsync(default);
        calls.Should().Be(1);

        await DueAsync(solution);
        before = DateTime.UtcNow;
        await NewWorker().RunOnceAsync(default);
        calls.Should().Be(2);
        waiting = (await SessionAsync(solution))!;
        waiting.FinishAttempts.Should().Be(2);
        waiting.FinishRetryOn.Should().BeCloseTo(before + TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10));

        Host.BeforeOpenPullRequest = null;
        await DueAsync(solution);
        await NewWorker().RunOnceAsync(default);
        status = await StatusAsync(solution);
        status["state"]!.GetValue<string>().Should().Be("finished");
        status["lastError"].Should().BeNull();
    }

    [Fact]
    public async Task A_long_pr_url_is_kept_up_to_2000_characters()
    {
        var solution = await BoundSolutionAsync("longurl");
        await EditedSessionAsync(solution);
        var longUrl = new Uri("https://fake.example.invalid/pull/" + new string('a', 1500));
        Host.PullRequestUrl = _ => longUrl;
        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);
        var status = await StatusAsync(solution);
        status["state"]!.GetValue<string>().Should().Be("finished");
        status["pullRequest"]!.GetValue<string>().Should().Be(longUrl.AbsoluteUri);

        // Longer than the column: the pull request exists, the session is finished, the URL is not recorded and the event says so.
        var other = await BoundSolutionAsync("tooLong");
        await EditedSessionAsync(other);
        Host.PullRequestUrl = _ => new Uri("https://fake.example.invalid/pull/" + new string('b', 2100));
        await JsonAsync(await FinishAsync(other), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);
        status = await StatusAsync(other);
        status["state"]!.GetValue<string>().Should().Be("finished");
        status["pullRequest"].Should().BeNull();
        (await MyEventsAsync()).Should().Contain(e => e.Kind == GitEventKinds.Finish && e.Solution == other && e.Detail.Contains("not recorded"));
    }

    [Fact]
    public async Task An_already_open_pull_request_is_refused_with_its_branches()
    {
        var solution = await BoundSolutionAsync("dupe");
        var session = await EditedSessionAsync(solution);
        Host.BeforeOpenPullRequest = () =>
        {
            Host.BeforeOpenPullRequest = null;
            throw new GitHostConflictException("422: A pull request already exists");
        };
        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        await NewWorker().RunOnceAsync(default);
        (await RefusedErrorAsync(solution)).Should().Contain("already open").And.Contain(session.Branch + "-pr").And.NotContain("A pull request already exists").And.NotContain("422:");
    }

    [Fact]
    public async Task A_finish_with_other_conflict_option_while_finishing_is_409()
    {
        var solution = await BoundSolutionAsync("option");
        await EditedSessionAsync(solution);
        await JsonAsync(await FinishAsync(solution), HttpStatusCode.Accepted);
        (await FinishAsync(solution, withConflicts: true)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await FinishAsync(solution)).StatusCode.Should().Be(HttpStatusCode.Accepted);
    }
}
