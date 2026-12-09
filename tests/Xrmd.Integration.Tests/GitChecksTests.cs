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
using Xrmd.Integration.Tests.Git;
using Xrmd.Metadata;
using Xrmd.Security;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>Plan X.17c, task 4: the required checks file (<c>POST /authoring/git/bindings/{solution}/checks</c>) and the <c>checksRequired</c> of the session status, on the run's engine.</summary>
public sealed class GitChecksTests(GitSessionFixture fx) : GitChecksTestsBase(fx), IClassFixture<GitSessionFixture>;

/// <summary>The same tests on PostgreSQL.</summary>
[Trait("Category", "Postgres")]
public sealed class GitChecksPostgresTests(GitSessionPostgresFixture fx) : GitChecksTestsBase(fx), IClassFixture<GitSessionPostgresFixture>;

public abstract class GitChecksTestsBase(GitSessionFixture fx) : IAsyncLifetime
{
    private const string Token = "ghp_SECRET_token_value_0123456789";
    private const string ChecksBranch = "xrmverse/checks";

    private readonly string _tag = "gk" + Guid.NewGuid().ToString("N")[..8];
    private long _eventBaseline;

    private Guid AdminOid => fx.Inner.AdminObjectId;
    private IServiceProvider Services => fx.Keyed.Services;
    private IDbConnectionFactory Factory => Services.GetRequiredService<IDbConnectionFactory>();
    private FakeGitHost Host => fx.Host;

    private async Task<T> InSessionAsync<T>(Func<DataSession, Task<T>> work)
    {
        await using var conn = await Factory.OpenAsync(default);
        return await work(new DataSession(conn, null));
    }

    private async Task ExecAsync(string sql, params (string Name, object Value)[] parameters) =>
        await InSessionAsync(async s =>
        {
            await using var cmd = s.Command(sql);
            foreach (var (name, value) in parameters) cmd.AddParameter(name, value is long ? System.Data.DbType.Int64 : System.Data.DbType.String, value);
            await cmd.ExecuteNonQueryAsync(default);
            return 0;
        });

    public async Task InitializeAsync()
    {
        _eventBaseline = await InSessionAsync(async s =>
        {
            await using var cmd = s.Command("SELECT COALESCE(MAX(eventid), 0) FROM meta.git_event");
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(default));
        });
        await ExecAsync("UPDATE meta.organization_profile SET kind = NULL");
        Host.ProtectedFlag = true;
        Host.RequiredChecks = [];
        Host.Down = false;
        Host.AuthRefused = false;
        // The fake host is shared by the tests of the fixture: the proposal of an earlier test is closed and its branch deleted.
        foreach (var pr in Host.PullRequests.Where(p => p.Source == ChecksBranch)) pr.Closed = true;
        Host.DeleteBranch(ChecksBranch);
        Host.Seed("main", new Dictionary<string, byte[]> { ["README.md"] = Encoding.UTF8.GetBytes("# repo\n") });
    }

    public async Task DisposeAsync()
    {
        await ExecAsync("DELETE FROM meta.git_binding WHERE solution LIKE @p", ("@p", _tag + "%"));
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

    private async Task<string> BoundAsync(string suffix, string remote = "https://github.com/acme/app.git", string? appFile = null, string? folder = null)
    {
        var name = _tag + "_" + suffix;
        await Service().CreateAsync(new Entity("solution")
        {
            ["uniquename"] = name, ["friendlyname"] = name, ["version"] = "1.0.0.0",
            ["publisherid"] = new EntityReference("publisher", SystemSeed.DefaultPublisherId),
        });
        var res = await SendAsync(HttpMethod.Put, "/bindings/" + name, AdminOid, new { remote, appFile, folder, credential = new { kind = "token", token = Token } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return name;
    }

    private Task<HttpResponseMessage> ChecksAsync(string solution, Guid? oid = null) => SendAsync(HttpMethod.Post, $"/bindings/{solution}/checks", oid ?? AdminOid);

    private async Task<IReadOnlyList<GitEvent>> EventsAsync(string solution) =>
        await InSessionAsync(async s => (IReadOnlyList<GitEvent>)(await new GitEventLog().ListAsync(s, solution, 1000, default)).Where(e => e.EventId > _eventBaseline).ToList());

    // ---- the proposal --------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("https://github.com/acme/app.git", ".github/workflows/xrmverse-solution-checks.yml")]
    [InlineData("https://dev.azure.com/acme/Proj/_git/app", ".azuredevops/xrmverse-solution-checks.yml")]
    [InlineData("https://gitlab.com/acme/app.git", ".gitlab/xrmverse-solution-checks.yml")]
    public async Task Proposes_on_checks_branch_and_opens_pr(string remote, string path)
    {
        var solution = await BoundAsync("prop" + Math.Abs(remote.GetHashCode()) % 1000, remote);
        var mainBefore = Host.Head("main");

        var json = await JsonAsync(await ChecksAsync(solution), HttpStatusCode.Created);

        json["state"]!.GetValue<string>().Should().Be("opened");
        json["branch"]!.GetValue<string>().Should().Be(ChecksBranch);
        json["path"]!.GetValue<string>().Should().Be(path);
        var pr = Host.PullRequests.Single(p => p.Source == ChecksBranch && !p.Closed);
        pr.Target.Should().Be("main");
        pr.Title.Should().Be("xrmverse: solution checks");
        json["pullRequest"]!.GetValue<string>().Should().Be(pr.Url.AbsoluteUri);
        Host.Files(ChecksBranch).Keys.Should().Contain(path);
        Host.Files(ChecksBranch)[path].Should().Equal(GitChecksTemplates.For(remote.Contains("azure") ? "azuredevops" : remote.Contains("gitlab") ? "gitlab" : "github",
            (await InSessionAsync(async s => (await new GitBindingStore().GetAsync(s, solution, default))!)), "1.0.0").Content);
        Host.Head("main").Should().Be(mainBefore);
        (await EventsAsync(solution)).Should().ContainSingle(e => e.Kind == "checks").Which.Detail.Should().Contain(pr.Url.AbsoluteUri);
    }

    [Fact]
    public async Task The_commit_is_the_checks_file_only_from_main_head_with_a_sign_off()
    {
        var solution = await BoundAsync("one");
        var mainHead = Host.Head("main")!;

        await JsonAsync(await ChecksAsync(solution), HttpStatusCode.Created);

        var commit = Host.Commit(Host.Head(ChecksBranch)!);
        commit.Parent.Should().Be(mainHead);
        commit.Message.Should().Contain("Signed-off-by:");
        Host.Files(ChecksBranch).Keys.Except(Host.Files("main").Keys).Should().Equal(".github/workflows/xrmverse-solution-checks.yml");
    }

    [Fact]
    public async Task An_app_file_adds_the_build_step_with_its_path()
    {
        var solution = await BoundAsync("app", appFile: "apps/sales/app.yaml");

        await JsonAsync(await ChecksAsync(solution), HttpStatusCode.Created);

        var text = Encoding.UTF8.GetString(Host.Files(ChecksBranch)[".github/workflows/xrmverse-solution-checks.yml"]);
        text.Should().Contain("xrmd solution build 'apps/sales/app.yaml' --verify-folder 'src/" + solution + "'");
    }

    [Fact]
    public async Task Second_call_with_open_pr_opens_none()
    {
        var solution = await BoundAsync("twice");
        var first = await JsonAsync(await ChecksAsync(solution), HttpStatusCode.Created);
        var commits = Host.CommitRequests.Count;
        var branchHead = Host.Head(ChecksBranch);

        var second = await JsonAsync(await ChecksAsync(solution), HttpStatusCode.OK);

        second["state"]!.GetValue<string>().Should().Be("alreadyOpen");
        second["pullRequest"]!.GetValue<string>().Should().Be(first["pullRequest"]!.GetValue<string>());
        Host.PullRequests.Count(p => p.Source == ChecksBranch && !p.Closed).Should().Be(1);
        Host.CommitRequests.Count.Should().Be(commits);
        Host.Head(ChecksBranch).Should().Be(branchHead);
    }

    private const string GitHubPath = ".github/workflows/xrmverse-solution-checks.yml";

    [Fact]
    public async Task Two_solutions_in_one_repository_share_one_file_listing_both()
    {
        var first = await BoundAsync("a", folder: "src/" + _tag + "_a");
        await JsonAsync(await ChecksAsync(first), HttpStatusCode.Created);
        var second = await BoundAsync("b", folder: "src/" + _tag + "_b", appFile: "apps/b/app.yaml"); // bound after the proposal opened

        var again = await JsonAsync(await ChecksAsync(second), HttpStatusCode.OK);

        again["state"]!.GetValue<string>().Should().Be("alreadyOpen");
        again["updated"]!.GetValue<bool>().Should().BeTrue("the second solution brings the file up to date on the open branch");
        var text = Encoding.UTF8.GetString(Host.Files(ChecksBranch)[GitHubPath]);
        text.Should().Contain($"xrmd solution pack 'src/{_tag}_a'").And.Contain($"xrmd solution pack 'src/{_tag}_b'")
            .And.Contain($"xrmd solution build 'apps/b/app.yaml' --verify-folder 'src/{_tag}_b'");
        text.IndexOf($"'src/{_tag}_a'", StringComparison.Ordinal).Should().BeLessThan(text.IndexOf($"'src/{_tag}_b'", StringComparison.Ordinal));
        Host.PullRequests.Count(p => p.Source == ChecksBranch && !p.Closed).Should().Be(1, "no second pull request");
        var head = Host.Commit(Host.Head(ChecksBranch)!);
        head.Parent.Should().NotBeNull();
        Host.Commit(head.Parent!).Parent.Should().Be(Host.Head("main"), "one commit from main, one update on top");
    }

    [Fact]
    public async Task A_second_call_with_nothing_new_commits_nothing_and_a_binding_of_another_repository_is_not_listed()
    {
        var one = await BoundAsync("r1", folder: "src/" + _tag + "_r1");
        await BoundAsync("r2", remote: "https://github.com/acme/other.git", folder: "src/" + _tag + "_r2");
        await JsonAsync(await ChecksAsync(one), HttpStatusCode.Created);
        var head = Host.Head(ChecksBranch);

        var again = await JsonAsync(await ChecksAsync(one), HttpStatusCode.OK);

        again["updated"]!.GetValue<bool>().Should().BeFalse();
        Host.Head(ChecksBranch).Should().Be(head);
        Encoding.UTF8.GetString(Host.Files(ChecksBranch)[GitHubPath]).Should().NotContain(_tag + "_r2");
    }

    [Fact]
    public async Task A_pull_request_opened_meanwhile_is_reported_not_a_409()
    {
        var solution = await BoundAsync("raced");
        Host.BeforeOpenPullRequest = () =>
        {
            Host.BeforeOpenPullRequest = null;
            Host.PullRequests.Add(new FakeGitHost.FakePullRequest(ChecksBranch, "main", "someone else's", "", new Uri("https://fake.example.invalid/pull/race")));
            throw new Xrmd.Admin.Git.Hosts.GitHostConflictException("A pull request exists already.");
        };

        var json = await JsonAsync(await ChecksAsync(solution), HttpStatusCode.OK);

        json["state"]!.GetValue<string>().Should().Be("alreadyOpen");
        json["pullRequest"]!.GetValue<string>().Should().Be("https://fake.example.invalid/pull/race");
    }

    [Fact]
    public async Task Main_never_written()
    {
        var solution = await BoundAsync("main");
        var mainHead = Host.Head("main");
        var mainFiles = Host.Files("main");

        await JsonAsync(await ChecksAsync(solution), HttpStatusCode.Created);
        await JsonAsync(await ChecksAsync(solution), HttpStatusCode.OK);

        Host.Head("main").Should().Be(mainHead);
        Host.Files("main").Keys.Should().Equal(mainFiles.Keys);
        Host.CommitRequests.Should().OnlyContain(c => c.Branch != "main");
    }

    [Fact]
    public async Task A_closed_proposal_leaves_its_branch_which_is_refused_never_overwritten()
    {
        var solution = await BoundAsync("closed");
        await JsonAsync(await ChecksAsync(solution), HttpStatusCode.Created);
        Host.PullRequests.Single(p => p.Source == ChecksBranch && !p.Closed).Closed = true;
        var head = Host.Head(ChecksBranch);

        var res = await ChecksAsync(solution);

        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await res.Content.ReadAsStringAsync()).Should().Contain("without an open pull request");
        Host.Head(ChecksBranch).Should().Be(head);
    }

    [Fact]
    public async Task An_open_proposal_to_another_branch_is_named_never_to_be_deleted()
    {
        // Two bindings of one repository on different branches: the first proposal (to main) is open from xrmverse/checks.
        var first = await BoundAsync("tomain");
        var opened = await JsonAsync(await ChecksAsync(first), HttpStatusCode.Created);
        var release = "release-" + _tag;
        await Host.CreateBranchAsync(release, Host.Head("main")!, default);
        var name = _tag + "_torelease";
        await Service().CreateAsync(new Entity("solution")
        {
            ["uniquename"] = name, ["friendlyname"] = name, ["version"] = "1.0.0.0",
            ["publisherid"] = new EntityReference("publisher", SystemSeed.DefaultPublisherId),
        });
        (await SendAsync(HttpMethod.Put, "/bindings/" + name, AdminOid, new
        {
            remote = "https://github.com/acme/app.git", branch = release, credential = new { kind = "token", token = Token },
        })).StatusCode.Should().Be(HttpStatusCode.Created);
        var head = Host.Head(ChecksBranch);

        var res = await ChecksAsync(name);

        var text = (await JsonAsync(res, HttpStatusCode.Conflict))["error"]!["message"]!.GetValue<string>();
        text.Should().Contain("to 'main'").And.Contain(opened["pullRequest"]!.GetValue<string>()).And.Contain("merge or close it first").And.NotContain("delete");
        Host.Head(ChecksBranch).Should().Be(head, "the first proposal is not touched");
        Host.PullRequests.Where(p => p.Source == ChecksBranch && !p.Closed).Should().ContainSingle().Which.Target.Should().Be("main");
    }

    [Fact]
    public async Task A_file_main_holds_already_is_reported_in_place_and_nothing_is_opened()
    {
        var solution = await BoundAsync("inplace");
        var binding = await InSessionAsync(async s => (await new GitBindingStore().GetAsync(s, solution, default))!);
        var (path, content) = GitChecksTemplates.For("github", binding, "1.0.0");
        Host.ForeignPush("main", new Dictionary<string, byte[]?> { [path] = content });

        var json = await JsonAsync(await ChecksAsync(solution), HttpStatusCode.OK);

        json["state"]!.GetValue<string>().Should().Be("inPlace");
        Host.Branches().Should().NotContain(ChecksBranch);
        Host.PullRequests.Should().NotContain(p => p.Source == ChecksBranch && !p.Closed);
    }

    [Fact]
    public async Task A_different_file_on_main_is_updated_on_the_checks_branch_only()
    {
        var solution = await BoundAsync("update");
        var path = ".github/workflows/xrmverse-solution-checks.yml";
        Host.ForeignPush("main", new Dictionary<string, byte[]?> { [path] = Encoding.UTF8.GetBytes("name: old\n") });
        var mainHead = Host.Head("main");

        await JsonAsync(await ChecksAsync(solution), HttpStatusCode.Created);

        Host.Head("main").Should().Be(mainHead);
        Encoding.UTF8.GetString(Host.Files("main")[path]).Should().Be("name: old\n");
        Encoding.UTF8.GetString(Host.Files(ChecksBranch)[path]).Should().Contain("xrmverse-solution-checks");
    }

    [Fact]
    public async Task Only_a_system_administrator_may_propose_and_an_unbound_solution_is_404()
    {
        var solution = await BoundAsync("auth");

        (await ChecksAsync(solution, Guid.NewGuid())).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ChecksAsync(_tag + "_nope")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        Host.Branches().Should().NotContain(ChecksBranch);
    }

    [Fact]
    public async Task A_host_that_is_down_is_503_and_a_refused_credential_is_409_without_the_token()
    {
        var solution = await BoundAsync("host");

        Host.Down = true;
        (await ChecksAsync(solution)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        Host.Down = false;
        Host.AuthRefused = true;
        var refused = await ChecksAsync(solution);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync()).Should().NotContain(Token);
    }

    [Fact]
    public async Task A_server_without_a_release_version_refuses_instead_of_pinning_latest()
    {
        var solution = await BoundAsync("ver");
        var service = Services.GetRequiredService<GitChecksService>();
        service.VersionSource = () => "unknown";
        try
        {
            var res = await ChecksAsync(solution);

            res.StatusCode.Should().Be(HttpStatusCode.Conflict);
            Host.Branches().Should().NotContain(ChecksBranch);
        }
        finally { service.VersionSource = () => Xrmd.Admin.HealthReport.Version; }
    }

    // ---- health ---------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("xrmverse-solution-checks", "true")]
    [InlineData("build", "false")]
    [InlineData(null, "null")]
    public async Task The_session_status_shows_checks_required(string? required, string expected)
    {
        var solution = await BoundAsync("stat" + (required ?? "x").Length);
        Host.RequiredChecks = required is null ? null : [required];
        await JsonAsync(await SendAsync(HttpMethod.Post, "/sessions/" + solution, AdminOid), HttpStatusCode.Created);

        var status = await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid), HttpStatusCode.OK);

        (status.AsObject().ContainsKey("checksRequired")).Should().BeTrue();
        (status["checksRequired"]?.ToJsonString() ?? "null").Should().Be(expected);
    }

    [Fact]
    public async Task A_host_that_does_not_answer_makes_checks_required_null_not_an_error()
    {
        var solution = await BoundAsync("statdown");
        await JsonAsync(await SendAsync(HttpMethod.Post, "/sessions/" + solution, AdminOid), HttpStatusCode.Created);
        var service = Services.GetRequiredService<GitChecksService>();
        service.Forget((await InSessionAsync(async s => (await new GitBindingStore().GetAsync(s, solution, default))!)).SolutionId); // the start cached an answer
        Host.Down = true;

        var status = await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid), HttpStatusCode.OK);

        status["checksRequired"].Should().BeNull();
    }

    [Fact]
    public async Task The_start_and_the_binding_status_carry_checks_required_like_the_status_read()
    {
        var solution = await BoundAsync("cons");
        Host.RequiredChecks = ["xrmverse-solution-checks"];

        var start = await JsonAsync(await SendAsync(HttpMethod.Post, "/sessions/" + solution, AdminOid), HttpStatusCode.Created);
        var read = await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid), HttpStatusCode.OK);
        var binding = await JsonAsync(await SendAsync(HttpMethod.Get, "/bindings/" + solution, AdminOid), HttpStatusCode.OK);

        start["checksRequired"]!.GetValue<bool>().Should().BeTrue();
        read.ToJsonString().Should().Be(start.ToJsonString());
        binding["session"]!.ToJsonString().Should().Be(start.ToJsonString());
    }

    [Fact]
    public async Task Checks_required_is_cached_for_a_minute_and_the_wait_poll_does_not_ask_the_host()
    {
        var solution = await BoundAsync("cache");
        var baseline = Host.RequiredChecksCalls;
        await JsonAsync(await SendAsync(HttpMethod.Post, "/sessions/" + solution, AdminOid), HttpStatusCode.Created);
        var before = Host.RequiredChecksCalls - baseline;

        var first = await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid), HttpStatusCode.OK);
        var afterFirst = Host.RequiredChecksCalls - baseline; // the start cached it already
        Host.RequiredChecks = ["xrmverse-solution-checks"];
        var second = await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid), HttpStatusCode.OK);

        before.Should().Be(1, "the start asked once");
        afterFirst.Should().Be(1, "the read within the TTL made no host call");
        (Host.RequiredChecksCalls - baseline).Should().Be(1);
        second["checksRequired"]!.GetValue<bool>().Should().BeFalse("the cached answer is served within the TTL");
        first["checksRequired"]!.GetValue<bool>().Should().BeFalse();

        var polled = await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution + "?checks=false", AdminOid), HttpStatusCode.OK);
        polled.AsObject().ContainsKey("checksRequired").Should().BeFalse();
        (Host.RequiredChecksCalls - baseline).Should().Be(1);
    }

    [Fact]
    public async Task The_cache_expires_and_a_proposal_invalidates_it()
    {
        var solution = await BoundAsync("expire");
        var service = Services.GetRequiredService<GitChecksService>();
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        service.Clock = clock;
        try
        {
            await JsonAsync(await SendAsync(HttpMethod.Post, "/sessions/" + solution, AdminOid), HttpStatusCode.Created);
            var calls = Host.RequiredChecksCalls;
            Host.RequiredChecks = ["xrmverse-solution-checks"];

            await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid), HttpStatusCode.OK);
            Host.RequiredChecksCalls.Should().Be(calls);

            clock.Advance(TimeSpan.FromSeconds(61));
            var expired = await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid), HttpStatusCode.OK);
            expired["checksRequired"]!.GetValue<bool>().Should().BeTrue();
            Host.RequiredChecksCalls.Should().Be(calls + 1);

            Host.RequiredChecks = [];
            await ChecksAsync(solution);
            var afterProposal = await JsonAsync(await SendAsync(HttpMethod.Get, "/sessions/" + solution, AdminOid), HttpStatusCode.OK);
            afterProposal["checksRequired"]!.GetValue<bool>().Should().BeFalse("a proposal forgets the cached answer");
        }
        finally { service.Clock = TimeProvider.System; }
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
