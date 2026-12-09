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
using Xrmd.Admin.Git.Hosts;
using Xrmd.Integration.Tests.Git;
using Xrmd.Metadata;
using Xrmd.Security;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>Plan X.17b, task 6: the commit worker of the edit sessions against the in-memory host, on the run's engine.</summary>
public sealed class GitCommitWorkerTests(GitSessionFixture fx) : GitCommitWorkerTestsBase(fx), IClassFixture<GitSessionFixture>;

/// <summary>The same tests on PostgreSQL.</summary>
[Trait("Category", "Postgres")]
public sealed class GitCommitWorkerPostgresTests(GitSessionPostgresFixture fx) : GitCommitWorkerTestsBase(fx), IClassFixture<GitSessionPostgresFixture>;

public abstract class GitCommitWorkerTestsBase(GitSessionFixture fx) : IAsyncLifetime
{
    private const string Token = "ghp_SECRET_token_value_0123456789";
    private const string PlantedToken = "ghp_PLANTEDsecretPLANTEDsecret0123456789";

    private readonly string _tag = "gw" + Guid.NewGuid().ToString("N")[..8];
    private readonly ManualClock _clock = new();
    private long _eventBaseline;

    private Guid AdminOid => fx.Inner.AdminObjectId;
    private IServiceProvider Services => fx.Keyed.Services;
    private IDbConnectionFactory Factory => Services.GetRequiredService<IDbConnectionFactory>();
    private FakeGitHost Host => fx.Host;

    /// <summary>
    /// A <see cref="TimeProvider"/> the test moves by hand: real time plus an offset, so that a row the change hook queues (at the real time) is
    /// due at once, and a test can jump to a moment (<see cref="SetTo"/>) or ahead (<see cref="Advance"/>). The worker has no timing of its own.
    /// </summary>
    private sealed class ManualClock : TimeProvider
    {
        private TimeSpan _offset;

        public DateTimeOffset Now => DateTimeOffset.UtcNow + _offset;

        public override DateTimeOffset GetUtcNow() => Now;

        public void Advance(TimeSpan by) => _offset += by;

        public void SetTo(DateTime utc) => _offset = new DateTimeOffset(utc, TimeSpan.Zero) - DateTimeOffset.UtcNow;
    }

    private sealed class RecordingFinisher : IGitSessionFinisher
    {
        public List<Guid> Calls { get; } = [];

        public Task CompleteAsync(Guid sessionId, CancellationToken ct)
        {
            lock (Calls) Calls.Add(sessionId);
            return Task.CompletedTask;
        }
    }

    private GitCommitProcessor NewWorker(IGitSessionFinisher? finisher = null) =>
        ActivatorUtilities.CreateInstance<GitCommitProcessor>(Services, _clock, finisher ?? new RecordingFinisher());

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
        Host.BeforeCommit = null;
        Host.AfterCommit = null;
    }

    public async Task DisposeAsync()
    {
        Host.Down = false;
        Host.AuthRefused = false;
        Host.BeforeCommit = null;
        Host.AfterCommit = null;
        await ExecAsync("DELETE FROM meta.git_binding WHERE solution LIKE @p", ("@p", _tag + "%"));
        await ExecAsync("DELETE FROM meta.git_event WHERE eventid > @b", ("@b", _eventBaseline));
    }

    private async Task<string> BoundSolutionAsync(string suffix)
    {
        var name = _tag + "_" + suffix;
        await TestServices.NewOrganizationService(Services, AdminOid).CreateAsync(new Entity("solution")
        {
            ["uniquename"] = name, ["friendlyname"] = name, ["version"] = "1.0.0.0",
            ["publisherid"] = new EntityReference("publisher", SystemSeed.DefaultPublisherId),
        });
        var res = await SendAsync(HttpMethod.Put, "/bindings/" + name, new
        {
            remote = "https://github.com/acme/app.git", credential = new { kind = "token", token = Token },
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return name;
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null)
    {
        var req = new HttpRequestMessage(method, "/authoring/git" + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(AdminOid, fx.Inner.BaseUrl));
        if (body is not null) req.Content = JsonContent.Create(body);
        return fx.KeyedClient.SendAsync(req);
    }

    private static async Task<JsonNode> JsonAsync(HttpResponseMessage res, HttpStatusCode expected)
    {
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, text);
        return JsonNode.Parse(text)!;
    }

    /// <summary>Starts the session (as the administrator) and returns it as stored.</summary>
    private async Task<GitSession> StartAsync(string solution)
    {
        await JsonAsync(await SendAsync(HttpMethod.Post, "/sessions/" + solution), HttpStatusCode.Created);
        return (await SessionAsync(solution))!;
    }

    private Task<GitSession?> SessionAsync(string solution) =>
        InSessionAsync(async s =>
        {
            var binding = (await new GitBindingStore().GetAsync(s, solution, default))!;
            return await ScalarSessionAsync(s, binding.SolutionId);
        });

    private static async Task<GitSession?> ScalarSessionAsync(DataSession s, Guid solutionId)
    {
        await using var cmd = s.Command("SELECT sessionid FROM meta.git_session WHERE solutionid = @id ORDER BY startedon DESC");
        cmd.AddParameter("@id", DbType.Guid, solutionId);
        var id = await cmd.ExecuteScalarAsync(default);
        return id is Guid g ? await new GitSessionStore().GetAsync(s, g, default) : null;
    }

    private Task<IReadOnlyList<GitCommitQueueRow>> QueueAsync(GitSession session) =>
        InSessionAsync(s => new GitCommitQueueStore().ListAsync(s, session.SessionId, default));

    private Task<IReadOnlyList<GitEvent>> MyEventsAsync() =>
        InSessionAsync(async s => (IReadOnlyList<GitEvent>)(await new GitEventLog().ListAsync(s, null, 1000, default))
            .Where(e => e.EventId > _eventBaseline).OrderBy(e => e.EventId).ToList());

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

    private Task RenameRoleAsync(Guid role, string name) =>
        TestServices.NewOrganizationService(Services, AdminOid).UpdateAsync(new Entity("role", role) { ["name"] = name });

    private async Task<Guid> CreateWebResourceInAsync(string solution, string content)
    {
        var create = new Microsoft.Xrm.Sdk.Messages.CreateRequest
        {
            Target = new Entity("webresource")
            {
                ["name"] = "gs_/" + _tag + "/config.js", ["displayname"] = "config", ["webresourcetype"] = new OptionSetValue(3),
                ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)),
            },
        };
        create["SolutionUniqueName"] = solution;
        return (Guid)(await TestServices.NewOrganizationService(Services, AdminOid).ExecuteAsync(create)).Results["id"];
    }

    /// <summary>A user with the given names (no role: the worker does not check privileges); the session is handed to it.</summary>
    private async Task<Guid> HandSessionToNewUserAsync(GitSession session, string fullName, string domainName, string? email)
    {
        var userId = Guid.NewGuid();
        await InSessionAsync(async s =>
        {
            var (bu, _) = (await s.RootBusinessUnitAsync(default))!.Value;
            var now = s.Dialect.UtcNow;
            await using var cmd = s.Command($"""
                INSERT INTO data.systemuser (systemuserid, fullname, domainname, internalemailaddress, azureactivedirectoryobjectid, businessunitid, isdisabled,
                    owningbusinessunit, createdon, createdby, modifiedon, modifiedby, statecode, statuscode)
                VALUES (@id, @name, @domain, @email, @oid, @bu, @disabled, @bu, {now}, @id, {now}, @id, 0, 1)
                """);
            cmd.AddParameter("@id", DbType.Guid, userId);
            cmd.AddParameter("@name", DbType.String, fullName);
            cmd.AddParameter("@domain", DbType.String, domainName);
            cmd.AddParameter("@email", DbType.String, (object?)email ?? DBNull.Value);
            cmd.AddParameter("@oid", DbType.Guid, Guid.NewGuid());
            cmd.AddParameter("@bu", DbType.Guid, bu);
            cmd.AddParameter("@disabled", DbType.Boolean, false);
            await cmd.ExecuteNonQueryAsync();
            return 0;
        });
        await ExecAsync("UPDATE meta.git_session SET userid = @u WHERE sessionid = @s", ("@u", userId), ("@s", session.SessionId));
        return userId;
    }

    private void Advance(TimeSpan by) => _clock.Advance(by);

    // ---- commits -------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Change_becomes_one_commit_with_owner_and_signoff()
    {
        var solution = await BoundSolutionAsync("commit");
        var session = await StartAsync(solution);
        // The changes below are the new owner's (plan X.17c: anyone else is refused by the lock).
        using var owner = GitCallerScope.Begin(await HandSessionToNewUserAsync(session, "Ann Lee", "ann.lee@contoso.test", "ann@contoso.test"), GitCallerKind.User);
        var main = Host.Head("main");
        await CreateRoleInAsync(solution);

        (await NewWorker().RunOnceAsync(default)).Should().Be(1);

        var request = Host.CommitRequests.Should().ContainSingle(r => r.Branch == session.Branch).Which;
        request.AuthorName.Should().Be("Ann Lee");
        request.AuthorEmail.Should().Be("ann@contoso.test");
        request.Message.Should().Be($"{solution}: edit session change\n\nSigned-off-by: Ann Lee <ann@contoso.test>");
        request.ExpectedParentSha.Should().Be(session.BaseCommit);
        request.Changes.Should().NotBeEmpty().And.OnlyContain(c => c.Path.StartsWith($"src/{solution}/", StringComparison.Ordinal));
        request.Changes.Should().OnlyContain(c => c.Kind == GitChangeKind.Add, "the session branch had no file of the folder");
        Host.Head("main").Should().Be(main, "the bound branch is never written");

        var head = Host.Head(session.Branch)!;
        var row = (await QueueAsync(session)).Should().ContainSingle().Which;
        row.State.Should().Be(GitQueueStates.Done);
        row.CommitSha.Should().Be(head);
        (await SessionAsync(solution))!.HeadCommit.Should().Be(head);
        Host.Commit(head).Parent.Should().Be(session.BaseCommit);

        // Later changes commit on top of the first; a rename moves the role's file (a delete within the folder).
        var role = await CreateRoleInAsync(solution, "Before");
        (await NewWorker().RunOnceAsync(default)).Should().Be(1);
        await RenameRoleAsync(role, "After");
        (await NewWorker().RunOnceAsync(default)).Should().Be(1);
        Host.CommitRequests.Last().Changes.Should().Contain(c => c.Kind == GitChangeKind.Delete && c.Path.EndsWith("/Before.xml", StringComparison.Ordinal))
            .And.Contain(c => c.Kind == GitChangeKind.Add && c.Path.EndsWith("/After.xml", StringComparison.Ordinal));
        Host.Commit(Host.Head(session.Branch)!).Parent.Should().NotBe(head);
    }

    [Fact]
    public async Task Author_email_falls_back_to_the_domain_name()
    {
        var solution = await BoundSolutionAsync("noemail");
        var session = await StartAsync(solution);
        // The changes below are the new owner's (plan X.17c: anyone else is refused by the lock).
        using var owner = GitCallerScope.Begin(await HandSessionToNewUserAsync(session, "Bob Ray", "bob", null), GitCallerKind.User);
        await CreateRoleInAsync(solution);
        await NewWorker().RunOnceAsync(default);
        var request = Host.CommitRequests.Last(r => r.Branch == session.Branch);
        request.AuthorEmail.Should().Be("bob@users.noreply.invalid");
        request.Message.Should().EndWith("Signed-off-by: Bob Ray <bob@users.noreply.invalid>");
    }

    [Fact]
    public async Task Author_email_is_the_domain_name_when_it_is_an_address()
    {
        var solution = await BoundSolutionAsync("upn");
        var session = await StartAsync(solution);
        // The changes below are the new owner's (plan X.17c: anyone else is refused by the lock).
        using var owner = GitCallerScope.Begin(await HandSessionToNewUserAsync(session, "Ann <Lee>\r\nX", "ann.lee@contoso.test", null), GitCallerKind.User);
        await CreateRoleInAsync(solution);
        await NewWorker().RunOnceAsync(default);
        var request = Host.CommitRequests.Last(r => r.Branch == session.Branch);
        request.AuthorEmail.Should().Be("ann.lee@contoso.test", "a user principal name is an address already");
        request.AuthorName.Should().Be("Ann LeeX", "angle brackets and line breaks would corrupt the author and the sign-off");
        request.Message.Should().EndWith("Signed-off-by: Ann LeeX <ann.lee@contoso.test>");
    }

    [Fact]
    public async Task No_change_no_commit()
    {
        var solution = await BoundSolutionAsync("nochange");
        var session = await StartAsync(solution);
        await CreateRoleInAsync(solution);
        await NewWorker().RunOnceAsync(default);
        var head = Host.Head(session.Branch);
        var commits = Host.CommitRequests.Count;

        // A row whose snapshot equals the branch (nothing changed since the last commit).
        await InSessionAsync(s => new GitCommitQueueStore().EnqueueAsync(s, session.SessionId, default));
        (await NewWorker().RunOnceAsync(default)).Should().Be(0);

        Host.CommitRequests.Should().HaveCount(commits);
        Host.Head(session.Branch).Should().Be(head);
        var rows = await QueueAsync(session);
        rows.Should().HaveCount(2).And.OnlyContain(r => r.State == GitQueueStates.Done);
        rows[1].CommitSha.Should().BeNull();
        (await MyEventsAsync()).Count(e => e.Kind == GitEventKinds.Commit && e.Solution == solution).Should().Be(1);
    }

    [Fact]
    public async Task Offline_queue_replays_in_order()
    {
        var solution = await BoundSolutionAsync("offline");
        var session = await StartAsync(solution);
        Host.Down = true;
        await CreateRoleInAsync(solution, "First");
        await NewWorker().RunOnceAsync(default);
        await CreateRoleInAsync(solution, "Second");
        Advance(TimeSpan.FromMinutes(1));
        await NewWorker().RunOnceAsync(default);
        var rows = await QueueAsync(session);
        rows.Should().ContainSingle("the changes coalesce while the row waits").Which.State.Should().Be(GitQueueStates.Pending);
        rows[0].Attempts.Should().Be(2);
        Host.CommitRequests.Should().NotContain(r => r.Branch == session.Branch);

        // The host comes back; while the first snapshot is being pushed, a third change arrives and queues a row of its own.
        Host.Down = false;
        Host.BeforeCommit = async (_, _) =>
        {
            Host.BeforeCommit = null;
            await CreateRoleInAsync(solution, "Third");
        };
        Advance(TimeSpan.FromMinutes(15));
        (await NewWorker().RunOnceAsync(default)).Should().Be(2);

        rows = await QueueAsync(session);
        rows.Should().HaveCount(2).And.OnlyContain(r => r.State == GitQueueStates.Done && r.CommitSha != null);
        var (first, second) = (Host.Commit(rows[0].CommitSha!), Host.Commit(rows[1].CommitSha!));
        first.Parent.Should().Be(session.BaseCommit);
        second.Parent.Should().Be(first.Sha, "a later row never commits before an earlier one");
        Host.Head(session.Branch).Should().Be(second.Sha);

        var firstFiles = FilesAt(first);
        var secondFiles = FilesAt(second);
        firstFiles.Should().Contain("First").And.Contain("Second").And.NotContain("Third");
        secondFiles.Should().Contain("First").And.Contain("Second").And.Contain("Third");
    }

    /// <summary>The text of every file of a commit, joined.</summary>
    private string FilesAt(FakeGitHost.FakeCommit commit)
    {
        const string probe = "probe/";
        var branch = probe + commit.Sha;
        if (Host.Head(branch) is null) Host.CreateBranchAsync(branch, commit.Sha, default).GetAwaiter().GetResult();
        return string.Join("\n", Host.Files(branch).Values.Select(Encoding.UTF8.GetString));
    }

    [Fact]
    public async Task Backoff_schedule()
    {
        GitCommitProcessor.Backoff.Should().Equal(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4),
            TimeSpan.FromMinutes(8), TimeSpan.FromMinutes(15));
        GitCommitProcessor.BackoffAfter(9).Should().Be(TimeSpan.FromMinutes(15), "the cap");

        var solution = await BoundSolutionAsync("backoff");
        var session = await StartAsync(solution);
        Host.Down = true;
        await CreateRoleInAsync(solution);
        var worker = NewWorker();

        var expected = new[] { 30, 60, 120, 240, 480, 900, 900 }.Select(s => TimeSpan.FromSeconds(s)).ToArray();
        for (var i = 0; i < expected.Length; i++)
        {
            var before = _clock.Now.UtcDateTime;
            await worker.RunOnceAsync(default);
            var after = _clock.Now.UtcDateTime;
            var row = (await QueueAsync(session)).Should().ContainSingle().Which;
            row.State.Should().Be(GitQueueStates.Pending);
            row.Attempts.Should().Be(i + 1);
            row.NextAttempt.Should().BeOnOrAfter(before + expected[i] - TimeSpan.FromMilliseconds(1)).And.BeOnOrBefore(after + expected[i] + TimeSpan.FromMilliseconds(1));

            // Not due yet: nothing is attempted.
            _clock.SetTo(row.NextAttempt - TimeSpan.FromSeconds(1));
            await worker.RunOnceAsync(default);
            (await QueueAsync(session)).Single().Attempts.Should().Be(i + 1);
            _clock.SetTo(row.NextAttempt);
        }

        var failures = (await MyEventsAsync()).Where(e => e.Kind == GitEventKinds.PushFailed && e.Solution == solution).ToList();
        failures.Should().HaveCount(expected.Length);
        failures.Select(e => e.Detail).Should().OnlyContain(d => d.Contains("status: unavailable"));
        failures[2].Detail.Should().Contain("attempt: 3");

        Host.Down = false;
        (await worker.RunOnceAsync(default)).Should().Be(1);
        (await QueueAsync(session)).Single().State.Should().Be(GitQueueStates.Done);
    }

    [Fact]
    public async Task Auth_failure_marks_failed_and_credential_change_resets()
    {
        var solution = await BoundSolutionAsync("auth");
        var session = await StartAsync(solution);
        Host.AuthRefused = true;
        await CreateRoleInAsync(solution, "Before refusal");
        await NewWorker().RunOnceAsync(default);

        var failed = (await QueueAsync(session)).Should().ContainSingle().Which;
        failed.State.Should().Be(GitQueueStates.Failed);
        failed.LastError.Should().Contain("credential");
        (await SessionAsync(solution))!.LastError.Should().Contain("credential");
        var status = await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution), HttpStatusCode.OK);
        status["failed"]!.GetValue<int>().Should().Be(1);
        status["lastError"]!.GetValue<string>().Should().Contain("credential");
        (await MyEventsAsync()).Should().Contain(e => e.Kind == GitEventKinds.PushFailed && e.Solution == solution && e.Detail.Contains("status: auth"));

        // The host accepts again, but the failed row blocks the queue until the credential is changed; no retry by time.
        Host.AuthRefused = false;
        await CreateRoleInAsync(solution, "After refusal");
        Advance(TimeSpan.FromHours(1));
        (await NewWorker().RunOnceAsync(default)).Should().Be(0);
        (await QueueAsync(session)).Select(r => r.State).Should().Equal(GitQueueStates.Failed, GitQueueStates.Pending);

        (await SendAsync(HttpMethod.Put, $"/bindings/{solution}/credential", new { credential = new { kind = "token", token = Token + "2" } }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await QueueAsync(session)).Should().NotContain(r => r.State == GitQueueStates.Failed);

        (await NewWorker().RunOnceAsync(default)).Should().Be(1);
        var commit = Host.Commit(Host.Head(session.Branch)!);
        FilesAt(commit).Should().Contain("Before refusal").And.Contain("After refusal");
        (await SessionAsync(solution))!.LastError.Should().BeNull("a commit clears the error");
    }

    [Fact]
    public async Task Foreign_push_on_session_branch_is_never_overwritten()
    {
        var solution = await BoundSolutionAsync("foreign");
        var session = await StartAsync(solution);
        await CreateRoleInAsync(solution);
        await NewWorker().RunOnceAsync(default);
        var ours = Host.Head(session.Branch)!;

        var theirs = Host.ForeignPush(session.Branch, new Dictionary<string, byte[]?> { ["notes/theirs.txt"] = "theirs"u8.ToArray() });
        await CreateRoleInAsync(solution);
        var commits = Host.CommitRequests.Count;
        (await NewWorker().RunOnceAsync(default)).Should().Be(0);

        Host.Head(session.Branch).Should().Be(theirs, "nothing is forced over the foreign commit");
        Host.CommitRequests.Should().HaveCount(commits);
        var row = (await QueueAsync(session)).Last();
        row.State.Should().Be(GitQueueStates.Failed);
        row.LastError.Should().Contain("did not write").And.Contain(ours).And.Contain(theirs);
        (await SessionAsync(solution))!.LastError.Should().Contain("nothing was overwritten");
        var status = await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution), HttpStatusCode.OK);
        status["lastError"]!.GetValue<string>().Should().Contain("did not write");
        (await MyEventsAsync()).Should().Contain(e => e.Kind == GitEventKinds.PushFailed && e.Detail.Contains("status: foreignPush")
            && e.CorrelationId == GitCommitProcessor.Correlation(row.QueueId));

        // Later changes stay behind the failed row: nothing is ever pushed over the foreign commit.
        await CreateRoleInAsync(solution);
        Advance(TimeSpan.FromHours(1));
        (await NewWorker().RunOnceAsync(default)).Should().Be(0);
        Host.Head(session.Branch).Should().Be(theirs);
    }

    [Fact]
    public async Task Foreign_push_racing_the_commit_fails_the_row()
    {
        var solution = await BoundSolutionAsync("race");
        var session = await StartAsync(solution);
        await CreateRoleInAsync(solution);
        string? theirs = null;
        Host.BeforeCommit = (request, _) =>
        {
            Host.BeforeCommit = null;
            theirs = Host.ForeignPush(request.Branch, new Dictionary<string, byte[]?> { ["x.txt"] = "x"u8.ToArray() });
            return Task.CompletedTask;
        };
        (await NewWorker().RunOnceAsync(default)).Should().Be(0);
        Host.Head(session.Branch).Should().Be(theirs);
        (await QueueAsync(session)).Single().State.Should().Be(GitQueueStates.Failed);

        // A host without a parent guard (GitLab) reports the commit it made on top of the foreign one: the row fails as well.
        var solution2 = await BoundSolutionAsync("race2");
        var session2 = await StartAsync(solution2);
        await CreateRoleInAsync(solution2);
        Host.BeforeCommit = (_, _) =>
        {
            Host.BeforeCommit = null;
            throw new GitHostForeignPushException("The branch moved during the commit.", "abc123");
        };
        (await NewWorker().RunOnceAsync(default)).Should().Be(0);
        var row = (await QueueAsync(session2)).Single();
        row.State.Should().Be(GitQueueStates.Failed);
        row.LastError.Should().Contain("abc123");
        (await SessionAsync(solution2))!.HeadCommit.Should().BeNull("the worker did not write that commit on its expected parent");
    }

    [Fact]
    public async Task Secret_holds_row_and_pushes_nothing()
    {
        var solution = await BoundSolutionAsync("secret");
        var session = await StartAsync(solution);
        var resource = await CreateWebResourceInAsync(solution, $"var config = {{\n  token: '{PlantedToken}'\n}};\n");
        var worker = NewWorker();
        (await worker.RunOnceAsync(default)).Should().Be(0);

        Host.CommitRequests.Should().NotContain(r => r.Branch == session.Branch);
        Host.Head(session.Branch).Should().Be(session.BaseCommit);
        var row = (await QueueAsync(session)).Should().ContainSingle().Which;
        row.State.Should().Be(GitQueueStates.Held);
        row.LastError.Should().NotContain(PlantedToken).And.Contain("secret");
        var current = (await SessionAsync(solution))!;
        current.LastError.Should().Contain("secret").And.NotContain(PlantedToken);

        var events = await MyEventsAsync();
        var found = events.Where(e => e.Kind == GitEventKinds.SecretFound && e.Solution == solution).ToList();
        found.Should().NotBeEmpty();
        found.Should().OnlyContain(e => e.Detail.Contains("path: ") && e.Detail.Contains("line: 2") && e.Detail.Contains("rule: githubToken")
            && e.CorrelationId == GitCommitProcessor.Correlation(row.QueueId));
        events.Should().NotContain(e => e.Detail.Contains(PlantedToken));
        var status = await SendAsync(HttpMethod.Get, "/sessions/" + solution);
        (await status.Content.ReadAsStringAsync()).Should().NotContain(PlantedToken);

        // The held row does not block: once the token is removed the next snapshot is clean and commits.
        await TestServices.NewOrganizationService(Services, AdminOid).UpdateAsync(new Entity("webresource", resource)
        {
            ["content"] = Convert.ToBase64String("var config = {};\n"u8.ToArray()),
        });
        (await worker.RunOnceAsync(default)).Should().Be(1);
        // The clean commit supersedes the held row (done, no commit sha): the status no longer reports the removed secret.
        var rows = await QueueAsync(session);
        rows.Select(r => r.State).Should().Equal(GitQueueStates.Done, GitQueueStates.Done);
        rows[0].CommitSha.Should().BeNull("a superseded row committed nothing itself");
        string.Join("\n", Host.Files(session.Branch).Values.Select(Encoding.UTF8.GetString)).Should().NotContain(PlantedToken);
        var after = JsonNode.Parse(await (await SendAsync(HttpMethod.Get, "/sessions/" + solution)).Content.ReadAsStringAsync())!;
        after["held"]!.GetValue<int>().Should().Be(0);
        after["lastError"].Should().BeNull();
    }

    [Fact]
    public async Task A_held_row_is_superseded_by_a_later_unchanged_snapshot()
    {
        var solution = await BoundSolutionAsync("secretgone");
        var session = await StartAsync(solution);
        var resource = await CreateWebResourceInAsync(solution, "var config = {};\n");
        var worker = NewWorker();
        (await worker.RunOnceAsync(default)).Should().Be(1);
        var head = Host.Head(session.Branch);

        // A secret comes and goes before the next commit: the held row is followed by a snapshot equal to the branch (nothing to commit).
        var service = TestServices.NewOrganizationService(Services, AdminOid);
        await service.UpdateAsync(new Entity("webresource", resource) { ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes($"var t = '{PlantedToken}';\n")) });
        (await worker.RunOnceAsync(default)).Should().Be(0);
        (await QueueAsync(session)).Select(r => r.State).Should().Equal(GitQueueStates.Done, GitQueueStates.Held);
        await service.UpdateAsync(new Entity("webresource", resource) { ["content"] = Convert.ToBase64String("var config = {};\n"u8.ToArray()) });
        (await worker.RunOnceAsync(default)).Should().Be(0);

        Host.Head(session.Branch).Should().Be(head);
        (await QueueAsync(session)).Select(r => r.State).Should().Equal(GitQueueStates.Done, GitQueueStates.Done, GitQueueStates.Done);
        (await SessionAsync(solution))!.LastError.Should().BeNull();
        var status = JsonNode.Parse(await (await SendAsync(HttpMethod.Get, "/sessions/" + solution)).Content.ReadAsStringAsync())!;
        status["held"]!.GetValue<int>().Should().Be(0);
        status["lastError"].Should().BeNull();
    }

    [Fact]
    public async Task Restart_resumes_finishing_session()
    {
        var solution = await BoundSolutionAsync("restart");
        var session = await StartAsync(solution);
        await CreateRoleInAsync(solution);

        // The server stops while the row is being pushed: the cancellation leaves it running.
        using var stop = new CancellationTokenSource();
        Host.BeforeCommit = async (_, _) =>
        {
            Host.BeforeCommit = null;
            await stop.CancelAsync();
            stop.Token.ThrowIfCancellationRequested();
        };
        var stopped = () => NewWorker().RunOnceAsync(stop.Token);
        await stopped.Should().ThrowAsync<OperationCanceledException>();
        (await QueueAsync(session)).Single().State.Should().Be(GitQueueStates.Running);

        // The session was being finished; the next start recovers the row, drains the queue and hands the session to the finisher once.
        await InSessionAsync(s => new GitSessionStore().SetStateAsync(s, session.SessionId, GitSessionStates.Finishing, null, null, null, default));
        var finisher = new RecordingFinisher();
        var restarted = NewWorker(finisher);
        (await restarted.RecoverAsync(default)).Should().BeGreaterThanOrEqualTo(1);
        (await QueueAsync(session)).Single().State.Should().Be(GitQueueStates.Pending);
        (await restarted.RunOnceAsync(default)).Should().Be(1);
        (await QueueAsync(session)).Single().State.Should().Be(GitQueueStates.Done);
        finisher.Calls.Should().Equal(session.SessionId);

        await restarted.RunOnceAsync(default);
        finisher.Calls.Should().ContainSingle("the finisher is called once per drained queue");
    }

    [Fact]
    public async Task Finisher_waits_for_a_failed_row()
    {
        var solution = await BoundSolutionAsync("waits");
        var session = await StartAsync(solution);
        Host.AuthRefused = true;
        await CreateRoleInAsync(solution);
        await InSessionAsync(s => new GitSessionStore().SetStateAsync(s, session.SessionId, GitSessionStates.Finishing, null, null, null, default));
        var finisher = new RecordingFinisher();
        await NewWorker(finisher).RunOnceAsync(default);
        (await QueueAsync(session)).Single().State.Should().Be(GitQueueStates.Failed);
        finisher.Calls.Should().BeEmpty("a failed row is not drained");
    }

    [Fact]
    public async Task A_held_newest_row_is_handed_to_the_finisher_once()
    {
        var solution = await BoundSolutionAsync("heldfin");
        var session = await StartAsync(solution);
        await CreateWebResourceInAsync(solution, $"var config = {{\n  token: '{PlantedToken}'\n}};\n");
        await InSessionAsync(s => new GitSessionStore().SetStateAsync(s, session.SessionId, GitSessionStates.Finishing, null, null, null, default));
        var finisher = new RecordingFinisher();
        var worker = NewWorker(finisher);
        await worker.RunOnceAsync(default);
        (await QueueAsync(session)).Single().State.Should().Be(GitQueueStates.Held);
        finisher.Calls.Should().Equal([session.SessionId], "a held final snapshot is handed over: the finisher refuses it");
        await worker.RunOnceAsync(default);
        finisher.Calls.Should().ContainSingle();
    }

    [Fact]
    public async Task Finisher_backoff_is_respected()
    {
        var solution = await BoundSolutionAsync("finback");
        var session = await StartAsync(solution);
        await InSessionAsync(s => new GitSessionStore().SetStateAsync(s, session.SessionId, GitSessionStates.Finishing, null, null, null, default));
        await InSessionAsync(s => new GitSessionStore().SetFinishRetryAsync(s, session.SessionId, 1, _clock.Now.UtcDateTime.AddSeconds(30), "waiting", default));
        var finisher = new RecordingFinisher();
        var worker = NewWorker(finisher);
        await worker.RunOnceAsync(default);
        finisher.Calls.Should().BeEmpty("the finish waits for its next attempt");

        _clock.Advance(TimeSpan.FromSeconds(31));
        await worker.RunOnceAsync(default);
        finisher.Calls.Should().Equal([session.SessionId]);
        await worker.RunOnceAsync(default);
        finisher.Calls.Should().ContainSingle("called once per drained queue and per retry time");

        // The finisher scheduled another attempt: it is called again once that time has come.
        await InSessionAsync(s => new GitSessionStore().SetFinishRetryAsync(s, session.SessionId, 2, _clock.Now.UtcDateTime.AddMinutes(1), "waiting", default));
        await worker.RunOnceAsync(default);
        finisher.Calls.Should().ContainSingle();
        _clock.Advance(TimeSpan.FromSeconds(61));
        await worker.RunOnceAsync(default);
        finisher.Calls.Should().HaveCount(2);
    }

    [Fact]
    public async Task Broken_session_row_completes_without_a_push()
    {
        var solution = await BoundSolutionAsync("broken");
        var session = await StartAsync(solution);
        await CreateRoleInAsync(solution);
        var claimed = await InSessionAsync(s => new GitCommitQueueStore().ClaimNextAsync(s, session.SessionId, default, _clock.Now.UtcDateTime));
        claimed.Should().NotBeNull();
        (await SendAsync(HttpMethod.Post, $"/sessions/{solution}/break")).StatusCode.Should().Be(HttpStatusCode.OK);

        var binding = await InSessionAsync(s => new GitBindingStore().GetAsync(s, solution, default));
        var outcome = await InSessionAsync(s => NewWorker().ProcessAsync(s, binding!, claimed!, default));
        outcome.Should().Be(GitCommitOutcome.NoCommit);
        var row = (await QueueAsync(session)).Single();
        row.State.Should().Be(GitQueueStates.Done);
        row.CommitSha.Should().BeNull();
        Host.CommitRequests.Should().NotContain(r => r.Branch == session.Branch);
    }

    [Fact]
    public async Task A_row_of_a_broken_session_supersedes_no_held_row_and_keeps_the_break_reason()
    {
        var solution = await BoundSolutionAsync("brokenheld");
        var session = await StartAsync(solution);
        var queue = new GitCommitQueueStore();
        await InSessionAsync(async s => await queue.EnqueueAsync(s, session.SessionId, default, _clock.Now.UtcDateTime));
        var held = (await InSessionAsync(s => queue.ClaimNextAsync(s, session.SessionId, default, _clock.Now.UtcDateTime)))!;
        await InSessionAsync(s => queue.HoldAsync(s, held.QueueId, "A secret was found.", default));
        await InSessionAsync(async s => await queue.EnqueueAsync(s, session.SessionId, default, _clock.Now.UtcDateTime));
        var claimed = (await InSessionAsync(s => queue.ClaimNextAsync(s, session.SessionId, default, _clock.Now.UtcDateTime)))!;
        (await SendAsync(HttpMethod.Post, $"/sessions/{solution}/break")).StatusCode.Should().Be(HttpStatusCode.OK);

        var binding = await InSessionAsync(s => new GitBindingStore().GetAsync(s, solution, default));
        (await InSessionAsync(s => NewWorker().ProcessAsync(s, binding!, claimed, default))).Should().Be(GitCommitOutcome.NoCommit);

        // No snapshot was taken for the broken session: the held row is not superseded and the break stays the session's error.
        (await QueueAsync(session)).Select(r => r.State).Should().Equal(GitQueueStates.Held, GitQueueStates.Done);
        (await SessionAsync(solution))!.LastError.Should().Be("The session lock was broken by an administrator.");
    }

    [Fact]
    public async Task Events_carry_queue_correlation_and_no_body()
    {
        var solution = await BoundSolutionAsync("events");
        var session = await StartAsync(solution);
        await CreateRoleInAsync(solution);
        await NewWorker().RunOnceAsync(default);
        var committed = (await QueueAsync(session)).Single();

        // A refused request whose text carries a response body: the event never repeats it.
        const string body = "RESPONSE-BODY-{\"message\":\"internal detail\"}";
        await CreateRoleInAsync(solution);
        Host.BeforeCommit = (_, _) =>
        {
            Host.BeforeCommit = null;
            throw new GitHostRequestException("400: " + body);
        };
        await NewWorker().RunOnceAsync(default);
        var refused = (await QueueAsync(session)).Last();
        refused.State.Should().Be(GitQueueStates.Failed);

        var events = (await MyEventsAsync()).Where(e => e.Solution == solution && e.Kind != GitEventKinds.SessionStart).ToList();
        var commit = events.Should().ContainSingle(e => e.Kind == GitEventKinds.Commit).Which;
        commit.CorrelationId.Should().Be("queue:" + committed.QueueId);
        commit.Detail.Should().Contain(committed.CommitSha!).And.Contain("row: " + committed.QueueId);
        commit.UserId.Should().Be(session.UserId);
        var failed = events.Should().ContainSingle(e => e.Kind == GitEventKinds.PushFailed).Which;
        failed.CorrelationId.Should().Be("queue:" + refused.QueueId);
        failed.Detail.Should().Contain("status: request").And.Contain("attempt: 1").And.NotContain("RESPONSE-BODY").And.NotContain("internal detail");
        events.Should().NotContain(e => e.Detail.Contains(Token));

        // The row's and the session's last error hold a fixed text of the category, never the host's message.
        refused.LastError.Should().NotBeNullOrEmpty().And.NotContain("RESPONSE-BODY").And.NotContain("internal detail");
        (await SessionAsync(solution))!.LastError.Should().NotBeNullOrEmpty().And.NotContain("RESPONSE-BODY");
    }

    // ---- ambiguous pushes and stranded rows ------------------------------------------------------------------------------------

    [Fact]
    public async Task Push_applied_but_answer_lost_is_adopted_not_foreign()
    {
        var solution = await BoundSolutionAsync("lost");
        var session = await StartAsync(solution);
        await CreateRoleInAsync(solution, "Lost answer");
        string? pushed = null;
        Host.AfterCommit = (_, sha, _) =>
        {
            Host.AfterCommit = null;
            pushed = sha;
            throw new GitHostUnavailableException("The connection was reset after the ref update.");
        };
        var worker = NewWorker();
        (await worker.RunOnceAsync(default)).Should().Be(0);
        Host.Head(session.Branch).Should().Be(pushed, "the host applied the push");
        (await QueueAsync(session)).Single().State.Should().Be(GitQueueStates.Pending);
        (await SessionAsync(solution))!.HeadCommit.Should().BeNull();

        Advance(TimeSpan.FromMinutes(1));
        await worker.RunOnceAsync(default);
        var row = (await QueueAsync(session)).Single();
        row.State.Should().Be(GitQueueStates.Done, "the worker recognizes its own push");
        row.CommitSha.Should().Be(pushed);
        var current = (await SessionAsync(solution))!;
        current.HeadCommit.Should().Be(pushed);
        current.LastError.Should().BeNull();
        current.PushParent.Should().BeNull("the pending push is cleared once recorded");
        current.PushDigest.Should().BeNull();
        Host.Head(session.Branch).Should().Be(pushed);
        var events = (await MyEventsAsync()).Where(e => e.Solution == solution).ToList();
        events.Should().NotContain(e => e.Detail.Contains("foreignPush"));
        events.Should().Contain(e => e.Kind == GitEventKinds.Commit && e.Detail.Contains(pushed!) && e.Detail.Contains("adopted"));

        // The session goes on: the next change commits on top of the adopted commit.
        await CreateRoleInAsync(solution, "After adoption");
        (await worker.RunOnceAsync(default)).Should().Be(1);
        Host.Commit(Host.Head(session.Branch)!).Parent.Should().Be(pushed);
    }

    [Fact]
    public async Task Record_failure_after_push_is_adopted()
    {
        var solution = await BoundSolutionAsync("record");
        var session = await StartAsync(solution);
        await CreateRoleInAsync(solution, "Unrecorded");
        var worker = NewWorker();
        worker.BeforeWrite = stage =>
        {
            if (stage != "record") return Task.CompletedTask;
            worker.BeforeWrite = null;
            throw new InvalidOperationException("The database connection was lost.");
        };
        (await worker.RunOnceAsync(default)).Should().Be(0);
        var pushed = Host.Head(session.Branch)!;
        pushed.Should().NotBe(session.BaseCommit, "the push reached the host");
        (await QueueAsync(session)).Single().State.Should().Be(GitQueueStates.Running, "its outcome could not be written");
        (await MyEventsAsync()).Should().NotContain(e => e.Solution == solution && e.Kind == GitEventKinds.PushFailed, "the push did not fail");

        // The next pass releases the stranded row with a backoff; once due, the worker adopts its own commit and goes on.
        await worker.RunOnceAsync(default);
        var released = (await QueueAsync(session)).Single();
        released.State.Should().Be(GitQueueStates.Pending);
        released.NextAttempt.Should().BeAfter(_clock.Now.UtcDateTime);
        _clock.SetTo(released.NextAttempt);
        await worker.RunOnceAsync(default);
        var row = (await QueueAsync(session)).Single();
        row.State.Should().Be(GitQueueStates.Done);
        row.CommitSha.Should().Be(pushed);
        (await SessionAsync(solution))!.HeadCommit.Should().Be(pushed);

        await CreateRoleInAsync(solution, "Next");
        (await worker.RunOnceAsync(default)).Should().Be(1);
        Host.Commit(Host.Head(session.Branch)!).Parent.Should().Be(pushed);
    }

    [Fact]
    public async Task Shutdown_during_push_records_the_commit()
    {
        var solution = await BoundSolutionAsync("shutdown");
        var session = await StartAsync(solution);
        await CreateRoleInAsync(solution);
        using var stop = new CancellationTokenSource();
        Host.AfterCommit = async (_, _, token) =>
        {
            Host.AfterCommit = null;
            await stop.CancelAsync();
            token.IsCancellationRequested.Should().BeFalse("a push that started is not interrupted by the stop");
        };
        try { await NewWorker().RunOnceAsync(stop.Token); }
        catch (OperationCanceledException) { }
        var head = Host.Head(session.Branch)!;
        head.Should().NotBe(session.BaseCommit);
        var row = (await QueueAsync(session)).Single();
        row.State.Should().Be(GitQueueStates.Done);
        row.CommitSha.Should().Be(head);
        (await SessionAsync(solution))!.HeadCommit.Should().Be(head);
    }

    [Fact]
    public async Task Foreign_commit_after_lost_answer_still_fails()
    {
        // The push landed, its answer was lost, then someone changed a file the session owns: not adopted.
        var solution = await BoundSolutionAsync("lostin");
        var session = await StartAsync(solution);
        await CreateRoleInAsync(solution);
        Host.AfterCommit = (_, _, _) =>
        {
            Host.AfterCommit = null;
            throw new GitHostUnavailableException("timeout");
        };
        await NewWorker().RunOnceAsync(default);
        var owned = Host.Files(session.Branch).Keys.First(p => p.StartsWith($"src/{solution}/", StringComparison.Ordinal));
        var theirs = Host.ForeignPush(session.Branch, new Dictionary<string, byte[]?> { [owned] = "theirs"u8.ToArray() });
        Advance(TimeSpan.FromMinutes(1));
        await NewWorker().RunOnceAsync(default);
        await ExpectForeignAsync(solution, session, theirs);
    }

    [Fact]
    public async Task Foreign_change_outside_owned_paths_after_lost_answer_is_not_adopted()
    {
        var solution = await BoundSolutionAsync("lostout");
        var session = await StartAsync(solution);
        await CreateRoleInAsync(solution);
        Host.AfterCommit = (_, _, _) =>
        {
            Host.AfterCommit = null;
            throw new GitHostUnavailableException("timeout");
        };
        await NewWorker().RunOnceAsync(default);
        var theirs = Host.ForeignPush(session.Branch, new Dictionary<string, byte[]?> { ["notes/x.txt"] = "x"u8.ToArray() });
        Advance(TimeSpan.FromMinutes(1));
        await NewWorker().RunOnceAsync(default);
        await ExpectForeignAsync(solution, session, theirs);
    }

    [Fact]
    public async Task Foreign_push_after_a_push_that_did_not_land_still_fails()
    {
        // The pending push was recorded but never applied (the host was down); a foreign commit then moves the branch.
        var solution = await BoundSolutionAsync("lostnone");
        var session = await StartAsync(solution);
        await CreateRoleInAsync(solution);
        Host.BeforeCommit = (_, _) =>
        {
            Host.BeforeCommit = null;
            throw new GitHostUnavailableException("timeout");
        };
        await NewWorker().RunOnceAsync(default);
        (await SessionAsync(solution))!.PushParent.Should().Be(session.BaseCommit);
        var theirs = Host.ForeignPush(session.Branch, new Dictionary<string, byte[]?> { ["notes/y.txt"] = "y"u8.ToArray() });
        Advance(TimeSpan.FromMinutes(1));
        await NewWorker().RunOnceAsync(default);
        await ExpectForeignAsync(solution, session, theirs);
    }

    private async Task ExpectForeignAsync(string solution, GitSession session, string theirs)
    {
        Host.Head(session.Branch).Should().Be(theirs, "nothing is forced over the foreign commit");
        var row = (await QueueAsync(session)).Last();
        row.State.Should().Be(GitQueueStates.Failed);
        row.LastError.Should().Contain("did not write");
        (await SessionAsync(solution))!.HeadCommit.Should().BeNull();
        (await MyEventsAsync()).Should().Contain(e => e.Solution == solution && e.Kind == GitEventKinds.PushFailed && e.Detail.Contains("status: foreignPush"));
        (await MyEventsAsync()).Should().NotContain(e => e.Solution == solution && e.Detail.Contains("adopted"));
    }

    [Fact]
    public async Task Database_failure_after_claim_releases_the_row_at_the_next_pass()
    {
        var solution = await BoundSolutionAsync("stranded");
        var session = await StartAsync(solution);
        await CreateRoleInAsync(solution);
        Host.Down = true;
        var worker = NewWorker();
        worker.BeforeWrite = stage =>
        {
            if (stage != "retry") return Task.CompletedTask;
            worker.BeforeWrite = null;
            throw new InvalidOperationException("The database connection was lost.");
        };
        await worker.RunOnceAsync(default);
        (await QueueAsync(session)).Single().State.Should().Be(GitQueueStates.Running);

        await worker.RunOnceAsync(default);
        var row = (await QueueAsync(session)).Single();
        row.State.Should().Be(GitQueueStates.Pending, "the next pass releases the stranded row without a restart");
        row.Attempts.Should().Be(1);
        row.NextAttempt.Should().BeAfter(_clock.Now.UtcDateTime, "with the backoff");

        Host.Down = false;
        _clock.SetTo(row.NextAttempt);
        (await worker.RunOnceAsync(default)).Should().Be(1);
        (await QueueAsync(session)).Single().State.Should().Be(GitQueueStates.Done);
    }

    [Fact]
    public async Task Main_branch_is_never_written_even_by_a_session_pointing_at_it()
    {
        var solution = await BoundSolutionAsync("mainguard");
        var session = await StartAsync(solution);
        var main = Host.Head("main");
        await ExecAsync("UPDATE meta.git_session SET branch = 'main', basecommit = @h WHERE sessionid = @s", ("@h", main!), ("@s", session.SessionId));
        await CreateRoleInAsync(solution);
        await NewWorker().RunOnceAsync(default);
        Host.Head("main").Should().Be(main);
        var row = (await QueueAsync(session)).Single();
        row.State.Should().Be(GitQueueStates.Failed);
        (await MyEventsAsync()).Should().Contain(e => e.Solution == solution && e.Kind == GitEventKinds.PushFailed && e.Detail.Contains("status: request"));
    }

    [Fact]
    public async Task Signal_wakes_the_wakeup_and_a_timeout_does_not()
    {
        var wakeup = new Xrmd.Host.GitCommitWakeup();
        (await wakeup.WaitAsync(TimeSpan.FromMilliseconds(20), TimeProvider.System, default)).Should().BeFalse();
        wakeup.Notify();
        wakeup.Notify();
        (await wakeup.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, default)).Should().BeTrue();
        (await wakeup.WaitAsync(TimeSpan.FromMilliseconds(20), TimeProvider.System, default)).Should().BeFalse("several notifications count as one");
        Services.GetRequiredService<IGitCommitSignal>().Should().BeOfType<Xrmd.Host.GitCommitWakeup>("the change hook wakes the host's worker");
    }
}

/// <summary>A keyed host whose own commit worker runs (the other fixtures turn it off).</summary>
public sealed class GitRunningWorkerFixture : GitSessionFixture
{
    protected override void ConfigureKeyed(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureKeyed(builder);
        builder.UseSetting(Xrmd.Host.GitCommitWorker.EnabledSetting, "true");
    }
}

/// <summary>The hosted worker of a running server: a change reaches the session branch without anyone calling a pass.</summary>
public sealed class GitCommitWorkerHostedTests(GitRunningWorkerFixture fx) : IClassFixture<GitRunningWorkerFixture>
{
    [Fact]
    public async Task Running_worker_commits_a_change()
    {
        var services = fx.Keyed.Services;
        var admin = fx.Inner.AdminObjectId;
        var solution = "gh" + Guid.NewGuid().ToString("N")[..8];
        var org = TestServices.NewOrganizationService(services, admin);
        await org.CreateAsync(new Entity("solution")
        {
            ["uniquename"] = solution, ["friendlyname"] = solution, ["version"] = "1.0.0.0",
            ["publisherid"] = new EntityReference("publisher", SystemSeed.DefaultPublisherId),
        });
        async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body = null)
        {
            var req = new HttpRequestMessage(method, "/authoring/git" + path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(admin, fx.Inner.BaseUrl));
            if (body is not null) req.Content = JsonContent.Create(body);
            return await fx.KeyedClient.SendAsync(req);
        }
        (await Send(HttpMethod.Put, "/bindings/" + solution, new { remote = "https://github.com/acme/app.git", credential = new { kind = "token", token = "ghp_hosted_token_value_0123456789" } }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var started = JsonNode.Parse(await (await Send(HttpMethod.Post, "/sessions/" + solution)).Content.ReadAsStringAsync())!;
        var branch = started["branch"]!.GetValue<string>();
        Guid bu;
        await using (var conn = await services.GetRequiredService<IDbConnectionFactory>().OpenAsync(default))
            bu = (await new DataSession(conn, null).RootBusinessUnitAsync(default))!.Value.BusinessUnitId;
        var create = new Microsoft.Xrm.Sdk.Messages.CreateRequest
        {
            Target = new Entity("role") { ["name"] = "Hosted", ["businessunitid"] = new EntityReference("businessunit", bu) },
        };
        create["SolutionUniqueName"] = solution;
        await org.ExecuteAsync(create);

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (fx.Host.Head(branch) == started["baseCommit"]!.GetValue<string>() && DateTime.UtcNow < deadline) await Task.Delay(100);
        fx.Host.Head(branch).Should().NotBe(started["baseCommit"]!.GetValue<string>(), "the hosted worker commits the change");
        fx.Host.Files(branch).Keys.Should().Contain(p => p.StartsWith($"src/{solution}/Roles/", StringComparison.Ordinal));
    }
}
