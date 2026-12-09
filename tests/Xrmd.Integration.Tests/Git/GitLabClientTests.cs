using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Xrmd.Admin.Git.Hosts;

namespace Xrmd.Integration.Tests.Git;

/// <summary>Plan X.17b, task 3: <see cref="GitLabClient"/> against a scripted handler; no real host.</summary>
public sealed class GitLabClientTests
{
    private const string Token = "glpat-ThisIsASecretTokenValue01";
    private static readonly Uri Remote = new("https://gitlab.com/acme/sub/app.git");
    private const string P = "/api/v4/projects/acme/sub/app/";

    private static GitLabClient Client(ScriptedHandler h, Uri? remote = null) =>
        new(new HttpClient(h), remote ?? Remote, new StaticGitCredentialSource(GitHostCredential.ForToken(Token)));

    private static JsonElement Body(SeenRequest s) => JsonDocument.Parse(s.Body).RootElement;

    private static ScriptedHandler WithBranch(ScriptedHandler h, string branch, string head) =>
        h.On("GET", P + "repository/branches/" + branch, HttpStatusCode.OK, new { name = branch, commit = new { id = head }, @protected = false });

    private static GitCommitRequest Request(params GitChange[] changes) =>
        new("session/a-1", "c1", changes, "msg", "A", "a@x.invalid");

    [Fact]
    public async Task BranchHead_returns_sha_or_null_sends_private_token_and_encodes_the_project()
    {
        var h = new ScriptedHandler()
            .On("GET", P + "repository/branches/main", HttpStatusCode.OK, new { commit = new { id = "abc" } })
            .On("GET", P + "repository/branches/session/x", HttpStatusCode.NotFound)
            .On("GET", "/api/v4/projects/acme/sub/app", HttpStatusCode.OK);
        var c = Client(h);
        (await c.BranchHeadAsync("main", default)).Should().Be("abc");
        (await c.BranchHeadAsync("session/x", default)).Should().BeNull();
        h.Requests[0].Headers["PRIVATE-TOKEN"].Should().Be(Token);
        h.Requests[0].Authorization.Should().BeNull();
        h.Requests[0].RawPath.Should().Be("/api/v4/projects/acme%2Fsub%2Fapp/repository/branches/main");
        h.Requests[1].RawPath.Should().EndWith("/branches/session%2Fx");
    }

    [Fact]
    public async Task Self_managed_host_uses_its_own_api()
    {
        var h = new ScriptedHandler().On("GET", "/api/v4/projects/g/p/repository/branches/main", HttpStatusCode.OK, new { commit = new { id = "abc" } });
        await Client(h, new Uri("https://git.example.org/g/p")).BranchHeadAsync("main", default);
        h.Requests[0].Path.Should().Be("/api/v4/projects/g/p/repository/branches/main");
    }

    [Fact]
    public async Task Tree_is_paginated_filters_the_prefix_and_keeps_blobs()
    {
        var h = new ScriptedHandler().On("GET", P + "repository/tree", s =>
        {
            var page = s.Query.Contains("page=2") ? 2 : 1;
            var resp = ScriptedHandler.Json(HttpStatusCode.OK, page == 1
                ? new object[] { new { id = "t", type = "tree", path = "apps/P/web" }, new { id = "b1", type = "blob", path = "apps/P/app.yaml" }, new { id = "b9", type = "blob", path = "apps/PX/y" } }
                : new object[] { new { id = "b2", type = "blob", path = "apps/P/web/a/b.js" } });
            if (page == 1) resp.Headers.Add("X-Next-Page", "2"); else resp.Headers.Add("X-Next-Page", "");
            return resp;
        });
        var tree = await Client(h).TreeAsync("c1", "apps/P/", default);
        tree.Should().BeEquivalentTo(new Dictionary<string, string> { ["apps/P/app.yaml"] = "b1", ["apps/P/web/a/b.js"] = "b2" });
        h.Requests.Should().HaveCount(2);
        h.Requests[0].Query.Should().Contain("recursive=true").And.Contain("ref=c1").And.Contain("path=apps%2FP");
    }

    [Fact]
    public async Task Tree_of_a_missing_folder_is_empty_but_a_missing_project_is_an_auth_error()
    {
        var h = new ScriptedHandler().On("GET", P + "repository/tree", HttpStatusCode.NotFound).On("GET", "/api/v4/projects/acme/sub/app", HttpStatusCode.OK);
        (await Client(h).TreeAsync("c1", "apps/P", default)).Should().BeEmpty();
        var gone = new ScriptedHandler().On("GET", P + "repository/tree", HttpStatusCode.NotFound).On("GET", "/api/v4/projects/acme/sub/app", HttpStatusCode.NotFound);
        await FluentActions.Awaiting(() => Client(gone).TreeAsync("c1", "apps/P", default)).Should().ThrowAsync<GitHostAuthException>();
    }

    [Fact]
    public async Task ReadFile_returns_raw_bytes_for_an_encoded_path_and_404_is_a_conflict()
    {
        byte[] bytes = [0, 1, 2, 255];
        var h = new ScriptedHandler().On("GET", P + "repository/files/apps/P/web/a b.js/raw", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        (await Client(h).ReadFileAsync("c1", "apps/P/web/a b.js", default)).Should().Equal(bytes);
        h.Requests[0].RawPath.Should().Contain("files/apps%2FP%2Fweb%2Fa%20b.js/raw");
        h.Requests[0].Query.Should().Contain("ref=c1");
        var miss = new ScriptedHandler().On("GET", P + "repository/files/x/raw", HttpStatusCode.NotFound);
        await FluentActions.Awaiting(() => Client(miss).ReadFileAsync("c1", "x", default)).Should().ThrowAsync<GitHostConflictException>();
    }

    [Fact]
    public async Task CreateBranch_posts_and_an_existing_branch_is_a_conflict()
    {
        var h = new ScriptedHandler().On("POST", P + "repository/branches", HttpStatusCode.Created);
        await Client(h).CreateBranchAsync("session/a-1", "c1", default);
        Body(h.Requests[0]).GetProperty("branch").GetString().Should().Be("session/a-1");
        Body(h.Requests[0]).GetProperty("ref").GetString().Should().Be("c1");
        var dup = new ScriptedHandler().On("POST", P + "repository/branches", _ => ScriptedHandler.Json(HttpStatusCode.BadRequest, new { message = "Branch already exists" }));
        await FluentActions.Awaiting(() => Client(dup).CreateBranchAsync("b", "c1", default)).Should().ThrowAsync<GitHostConflictException>();
        var bad = new ScriptedHandler().On("POST", P + "repository/branches", _ => ScriptedHandler.Json(HttpStatusCode.BadRequest, new { message = "Invalid reference name" }));
        await FluentActions.Awaiting(() => Client(bad).CreateBranchAsync("b", "zz", default)).Should().ThrowAsync<GitHostRequestException>();
    }

    [Fact]
    public async Task Commit_sends_actions_on_the_branch_and_checks_the_parent()
    {
        var h = WithBranch(new ScriptedHandler(), "session/a-1", "c1")
            .On("POST", P + "repository/commits", HttpStatusCode.Created, new { id = "c2", parent_ids = new[] { "c1" } });
        var sha = await Client(h).CommitAsync(Request(
            GitChange.Add("apps/P/new.js", Encoding.UTF8.GetBytes("new")),
            GitChange.Update("apps/P/app.yaml", Encoding.UTF8.GetBytes("upd")),
            GitChange.Delete("apps/P/old.js")), default);
        sha.Should().Be("c2");
        var post = h.Requests.Single(r => r.Method == "POST");
        var b = Body(post);
        b.GetProperty("branch").GetString().Should().Be("session/a-1");
        b.GetProperty("author_email").GetString().Should().Be("a@x.invalid");
        var actions = b.GetProperty("actions").EnumerateArray().ToList();
        actions.Select(a => a.GetProperty("action").GetString()).Should().Equal("create", "update", "delete");
        actions[0].GetProperty("encoding").GetString().Should().Be("base64");
        Convert.FromBase64String(actions[0].GetProperty("content").GetString()!).Should().Equal(Encoding.UTF8.GetBytes("new"));
        actions[2].TryGetProperty("content", out _).Should().BeFalse();
        h.Requests.First().Method.Should().Be("GET"); // the head is read before the commit
    }

    [Fact]
    public async Task Stale_parent_is_a_conflict_before_anything_is_written()
    {
        var h = WithBranch(new ScriptedHandler(), "session/a-1", "c9");
        await FluentActions.Awaiting(() => Client(h).CommitAsync(Request(GitChange.Delete("a.txt")), default)).Should().ThrowAsync<GitHostConflictException>();
        h.Requests.Should().NotContain(r => r.Method != "GET");
    }

    [Fact]
    public async Task A_foreign_push_between_head_check_and_commit_is_a_distinct_conflict_carrying_the_commit()
    {
        var h = WithBranch(new ScriptedHandler(), "session/a-1", "c1")
            .On("POST", P + "repository/commits", HttpStatusCode.Created, new { id = "c3", parent_ids = new[] { "foreign" } });
        var ex = await FluentActions.Awaiting(() => Client(h).CommitAsync(Request(GitChange.Delete("a.txt")), default)).Should().ThrowAsync<GitHostForeignPushException>();
        ex.Which.CommitSha.Should().Be("c3");
        ex.Which.Should().BeAssignableTo<GitHostConflictException>();
    }

    [Fact]
    public async Task Parents_are_read_from_the_commit_when_the_answer_has_none()
    {
        var h = WithBranch(new ScriptedHandler(), "session/a-1", "c1")
            .On("POST", P + "repository/commits", HttpStatusCode.Created, new { id = "c2" })
            .On("GET", P + "repository/commits/c2", HttpStatusCode.OK, new { id = "c2", parent_ids = new[] { "c1" } });
        (await Client(h).CommitAsync(Request(GitChange.Delete("a.txt")), default)).Should().Be("c2");
    }

    [Fact]
    public async Task OpenPullRequest_posts_a_squash_merge_request_and_returns_the_web_url()
    {
        var h = new ScriptedHandler().On("POST", P + "merge_requests", HttpStatusCode.Created, new { web_url = "https://gitlab.com/acme/sub/app/-/merge_requests/7", iid = 7 });
        var uri = await Client(h).OpenPullRequestAsync("session/a-1-pr", "main", "T", "B", default);
        uri.Should().Be(new Uri("https://gitlab.com/acme/sub/app/-/merge_requests/7"));
        var b = Body(h.Requests[0]);
        b.GetProperty("source_branch").GetString().Should().Be("session/a-1-pr");
        b.GetProperty("target_branch").GetString().Should().Be("main");
        b.GetProperty("squash").GetBoolean().Should().BeTrue();
        var dup = new ScriptedHandler().On("POST", P + "merge_requests", HttpStatusCode.Conflict);
        await FluentActions.Awaiting(() => Client(dup).OpenPullRequestAsync("a", "b", "t", "b", default)).Should().ThrowAsync<GitHostConflictException>();
    }

    [Fact]
    public async Task IsProtected_reads_protected_branches()
    {
        var yes = new ScriptedHandler().On("GET", P + "protected_branches/main", HttpStatusCode.OK, new { name = "main" });
        (await Client(yes).IsProtectedAsync("main", default)).Should().BeTrue();
        var no = new ScriptedHandler().On("GET", P + "protected_branches/main", HttpStatusCode.NotFound).On("GET", "/api/v4/projects/acme/sub/app", HttpStatusCode.OK);
        no.On("GET", P + "repository/branches/main", HttpStatusCode.OK, new { name = "main", @protected = false });
        (await Client(no).IsProtectedAsync("main", default)).Should().BeFalse();
        var gone = new ScriptedHandler().On("GET", P + "protected_branches/main", HttpStatusCode.NotFound).On("GET", "/api/v4/projects/acme/sub/app", HttpStatusCode.NotFound);
        await FluentActions.Awaiting(() => Client(gone).IsProtectedAsync("main", default)).Should().ThrowAsync<GitHostAuthException>();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task IsProtected_follows_the_branch_flag_when_only_a_wildcard_rule_may_match(bool flag, bool expected)
    {
        var h = new ScriptedHandler().On("GET", P + "protected_branches/release/1", HttpStatusCode.NotFound).On("GET", "/api/v4/projects/acme/sub/app", HttpStatusCode.OK)
            .On("GET", P + "repository/branches/release/1", HttpStatusCode.OK, new { name = "release/1", @protected = flag });
        (await Client(h).IsProtectedAsync("release/1", default)).Should().Be(expected);
    }

    [Fact]
    public async Task IsProtected_is_false_when_the_branch_is_missing_and_unprotected()
    {
        var h = new ScriptedHandler().On("GET", P + "protected_branches/x", HttpStatusCode.NotFound).On("GET", "/api/v4/projects/acme/sub/app", HttpStatusCode.OK)
            .On("GET", P + "repository/branches/x", HttpStatusCode.NotFound);
        (await Client(h).IsProtectedAsync("x", default)).Should().BeFalse();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task IsProtected_falls_back_to_the_branch_flag_below_maintainer(bool flag, bool expected)
    {
        var h = new ScriptedHandler().On("GET", P + "protected_branches/main", HttpStatusCode.Forbidden)
            .On("GET", P + "repository/branches/main", HttpStatusCode.OK, new { name = "main", @protected = flag });
        (await Client(h).IsProtectedAsync("main", default)).Should().Be(expected);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task Throttling_and_server_errors_are_unavailable(HttpStatusCode status)
    {
        var h = new ScriptedHandler().On("GET", P + "repository/branches/main", status);
        await FluentActions.Awaiting(() => Client(h).BranchHeadAsync("main", default)).Should().ThrowAsync<GitHostUnavailableException>();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Refused_credential_is_an_auth_error(HttpStatusCode status)
    {
        var h = new ScriptedHandler().On("GET", P + "repository/branches/main", status);
        await FluentActions.Awaiting(() => Client(h).BranchHeadAsync("main", default)).Should().ThrowAsync<GitHostAuthException>();
    }

    [Fact]
    public async Task Missing_project_is_an_auth_error_and_other_422_a_request_error()
    {
        var h = new ScriptedHandler().On("GET", P + "repository/branches/main", HttpStatusCode.NotFound).On("GET", "/api/v4/projects/acme/sub/app", HttpStatusCode.NotFound);
        (await FluentActions.Awaiting(() => Client(h).BranchHeadAsync("main", default)).Should().ThrowAsync<GitHostAuthException>()).Which.Message.Should().Contain("repository not found or not accessible");
        var r = new ScriptedHandler().On("POST", P + "merge_requests", HttpStatusCode.UnprocessableEntity);
        await FluentActions.Awaiting(() => Client(r).OpenPullRequestAsync("a", "b", "t", "b", default)).Should().ThrowAsync<GitHostRequestException>();
    }

    [Fact]
    public async Task A_github_app_credential_is_refused()
    {
        var c = new GitLabClient(new HttpClient(new ScriptedHandler()), Remote, new StaticGitCredentialSource(GitHostCredential.ForGitHubApp("1", "2", "pem")));
        await FluentActions.Awaiting(() => c.BranchHeadAsync("main", default)).Should().ThrowAsync<GitHostAuthException>();
    }

    [Fact]
    public async Task Token_never_in_exception_message()
    {
        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.InternalServerError, HttpStatusCode.UnprocessableEntity, HttpStatusCode.BadRequest })
        {
            var h = new ScriptedHandler().On("GET", P + "repository/branches/main", s => ScriptedHandler.Json(status, new { message = "echo " + Token, token = s.Headers["PRIVATE-TOKEN"] }));
            var ex = await FluentActions.Awaiting(() => Client(h).BranchHeadAsync("main", default)).Should().ThrowAsync<Exception>();
            ex.Which.ToString().Should().NotContain(Token);
        }
        var net = new GitLabClient(new HttpClient(new Throwing()), Remote, new StaticGitCredentialSource(GitHostCredential.ForToken(Token)));
        (await FluentActions.Awaiting(() => net.BranchHeadAsync("main", default)).Should().ThrowAsync<GitHostUnavailableException>()).Which.ToString().Should().NotContain(Token);
    }

    private sealed class Throwing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw new HttpRequestException("boom " + request.Headers.GetValues("PRIVATE-TOKEN").First());
    }

    [Fact]
    public async Task No_request_targets_a_merge_endpoint()
    {
        var h = WithBranch(new ScriptedHandler(), "session/a-1", "c1")
            .On("POST", P + "repository/commits", HttpStatusCode.Created, new { id = "c2", parent_ids = new[] { "c1" } })
            .On("POST", P + "merge_requests", HttpStatusCode.Created, new { web_url = "https://gitlab.com/acme/sub/app/-/merge_requests/1" })
            .On("GET", P + "protected_branches/main", HttpStatusCode.OK);
        var c = Client(h);
        await c.CommitAsync(Request(GitChange.Delete("a.txt")), default);
        await c.OpenPullRequestAsync("a", "main", "t", "b", default);
        await c.IsProtectedAsync("main", default);
        h.Requests.Should().NotContain(r => r.Path.EndsWith("/merge"));
    }

    [Fact]
    public void Remote_must_have_group_and_project()
    {
        FluentActions.Invoking(() => new GitLabClient(new HttpClient(), new Uri("https://gitlab.com/acme"), new StaticGitCredentialSource(GitHostCredential.ForToken("t")))).Should().Throw<ArgumentException>();
    }

    // ---- X.17c task 4: required checks and the open merge request -------------------------------------------------------------

    [Fact]
    public async Task Gitlab_cannot_tell_is_null_and_makes_no_request()
    {
        var h = new ScriptedHandler();

        (await Client(h).RequiredChecksAsync("main", default)).Should().BeNull();

        h.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Find_open_merge_request_filters_by_state_and_both_branches()
    {
        var h = new ScriptedHandler().On("GET", P + "merge_requests", HttpStatusCode.OK, new[] { new { web_url = "https://gitlab.com/acme/sub/app/-/merge_requests/4" } });

        (await Client(h).FindOpenPullRequestAsync("xrmverse/checks", "main", default)).Should().Be(new Uri("https://gitlab.com/acme/sub/app/-/merge_requests/4"));

        var query = Uri.UnescapeDataString(h.Requests.Single().Query);
        query.Should().Contain("state=opened").And.Contain("source_branch=xrmverse/checks").And.Contain("target_branch=main");
        var none = new ScriptedHandler().On("GET", P + "merge_requests", HttpStatusCode.OK, Array.Empty<object>());
        (await Client(none).FindOpenPullRequestAsync("xrmverse/checks", "main", default)).Should().BeNull();
    }

    [Fact]
    public async Task Find_open_merge_request_from_a_branch_to_any_target_names_its_target()
    {
        var h = new ScriptedHandler().On("GET", P + "merge_requests", HttpStatusCode.OK,
            new[] { new { web_url = "https://gitlab.com/acme/sub/app/-/merge_requests/4", target_branch = "release" } });

        (await Client(h).FindOpenPullRequestFromAsync("xrmverse/checks", default))
            .Should().Be((new Uri("https://gitlab.com/acme/sub/app/-/merge_requests/4"), "release"));

        var query = Uri.UnescapeDataString(h.Requests.Single().Query);
        query.Should().Contain("state=opened").And.Contain("source_branch=xrmverse/checks").And.NotContain("target_branch");
        var none = new ScriptedHandler().On("GET", P + "merge_requests", HttpStatusCode.OK, Array.Empty<object>());
        (await Client(none).FindOpenPullRequestFromAsync("xrmverse/checks", default)).Should().BeNull();
    }
}
