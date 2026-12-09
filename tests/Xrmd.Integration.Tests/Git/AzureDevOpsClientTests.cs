using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Xrmd.Admin.Git.Hosts;

namespace Xrmd.Integration.Tests.Git;

/// <summary>Plan X.17b, task 3: <see cref="AzureDevOpsClient"/> against a scripted handler; no real host.</summary>
public sealed class AzureDevOpsClientTests
{
    private const string Token = "azdoPatThisIsASecretTokenValue0123456789abcdef";
    private static readonly Uri Remote = new("https://dev.azure.com/acme/Proj/_git/app");
    private const string R = "/acme/Proj/_apis/git/repositories/app";
    private const string RepoId = "11111111-2222-3333-4444-555555555555";

    private static AzureDevOpsClient Client(ScriptedHandler h, Uri? remote = null) =>
        new(new HttpClient(h), remote ?? Remote, new StaticGitCredentialSource(GitHostCredential.ForToken(Token)));

    private static JsonElement Body(SeenRequest s) => JsonDocument.Parse(s.Body).RootElement;

    private static ScriptedHandler WithBranch(ScriptedHandler h, string branch, string head) =>
        h.On("GET", R + "/refs", HttpStatusCode.OK, new { value = new object[] { new { name = "refs/heads/" + branch + "-other", objectId = "zzz" }, new { name = "refs/heads/" + branch, objectId = head } } });

    private static GitCommitRequest Request(params GitChange[] changes) =>
        new("session/a-1", "c1", changes, "msg", "A", "a@x.invalid");

    [Fact]
    public async Task BranchHead_matches_the_exact_ref_sends_basic_auth_and_api_version()
    {
        var h = WithBranch(new ScriptedHandler(), "main", "abc");
        var c = Client(h);
        (await c.BranchHeadAsync("main", default)).Should().Be("abc");
        var seen = h.Requests[0];
        seen.Query.Should().Contain("filter=heads/main").And.Contain("api-version=7.1");
        seen.Authorization.Should().Be("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + Token)));
        var none = new ScriptedHandler().On("GET", R + "/refs", HttpStatusCode.OK, new { value = new object[] { new { name = "refs/heads/mainline", objectId = "x" } } });
        (await Client(none).BranchHeadAsync("main", default)).Should().BeNull();
        h.Requests[0].Query.Should().Contain("filter=heads/main");
    }

    [Fact]
    public async Task Tree_asks_for_full_recursion_filters_the_prefix_and_keeps_blobs()
    {
        var h = new ScriptedHandler().On("GET", R + "/items", HttpStatusCode.OK, new
        {
            value = new object[]
            {
                new { objectId = "t", gitObjectType = "tree", path = "/apps/P" },
                new { objectId = "b1", gitObjectType = "blob", path = "/apps/P/app.yaml" },
                new { objectId = "b2", gitObjectType = "blob", path = "/apps/P/web/a/b.js" },
                new { objectId = "b3", gitObjectType = "blob", path = "/apps/PX/y" },
            },
        });
        var tree = await Client(h).TreeAsync("c1", "apps/P/", default);
        tree.Should().BeEquivalentTo(new Dictionary<string, string> { ["apps/P/app.yaml"] = "b1", ["apps/P/web/a/b.js"] = "b2" });
        h.Requests[0].Query.Should().Contain("recursionLevel=Full").And.Contain("versionDescriptor.version=c1").And.Contain("versionDescriptor.versionType=commit").And.Contain("scopePath=%2Fapps%2FP");
    }

    [Fact]
    public async Task Tree_of_a_missing_folder_is_empty_but_a_missing_repository_is_an_auth_error()
    {
        var h = new ScriptedHandler().On("GET", R + "/items", HttpStatusCode.NotFound).On("GET", R, HttpStatusCode.OK, new { id = RepoId });
        (await Client(h).TreeAsync("c1", "apps/P", default)).Should().BeEmpty();
        var gone = new ScriptedHandler().On("GET", R + "/items", HttpStatusCode.NotFound).On("GET", R, HttpStatusCode.NotFound);
        await FluentActions.Awaiting(() => Client(gone).TreeAsync("c1", "apps/P", default)).Should().ThrowAsync<GitHostAuthException>();
    }

    [Fact]
    public async Task ReadFile_returns_raw_bytes_and_404_is_a_conflict()
    {
        byte[] bytes = [0, 1, 2, 255];
        var h = new ScriptedHandler().On("GET", R + "/items", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        (await Client(h).ReadFileAsync("c1", "apps/P/a b.js", default)).Should().Equal(bytes);
        h.Requests[0].Query.Should().Contain("path=%2Fapps%2FP%2Fa%20b.js").And.Contain("version=c1");
        var miss = new ScriptedHandler().On("GET", R + "/items", HttpStatusCode.NotFound);
        await FluentActions.Awaiting(() => Client(miss).ReadFileAsync("c1", "x", default)).Should().ThrowAsync<GitHostConflictException>();
    }

    [Fact]
    public async Task CreateBranch_posts_a_ref_update_from_the_zero_id_and_an_existing_branch_is_a_conflict()
    {
        var h = new ScriptedHandler().On("POST", R + "/refs", HttpStatusCode.OK, new { value = new object[] { new { success = true, updateStatus = "succeeded" } } });
        await Client(h).CreateBranchAsync("session/a-1", "c1", default);
        var u = Body(h.Requests[0])[0];
        u.GetProperty("name").GetString().Should().Be("refs/heads/session/a-1");
        u.GetProperty("oldObjectId").GetString().Should().Be(new string('0', 40));
        u.GetProperty("newObjectId").GetString().Should().Be("c1");
        var dup = new ScriptedHandler().On("POST", R + "/refs", HttpStatusCode.OK, new { value = new object[] { new { success = false, updateStatus = "staleOldObjectId" } } });
        await FluentActions.Awaiting(() => Client(dup).CreateBranchAsync("b", "c1", default)).Should().ThrowAsync<GitHostConflictException>();
        var perm = new ScriptedHandler().On("POST", R + "/refs", HttpStatusCode.OK, new { value = new object[] { new { success = false, updateStatus = "createBranchPermissionRequired" } } });
        await FluentActions.Awaiting(() => Client(perm).CreateBranchAsync("b", "c1", default)).Should().ThrowAsync<GitHostAuthException>();
    }

    [Fact]
    public async Task Commit_pushes_with_the_expected_parent_as_oldObjectId()
    {
        var h = WithBranch(new ScriptedHandler(), "session/a-1", "c1")
            .On("POST", R + "/pushes", HttpStatusCode.Created, new { commits = new object[] { new { commitId = "c2" } } });
        var sha = await Client(h).CommitAsync(Request(
            GitChange.Add("apps/P/new.js", Encoding.UTF8.GetBytes("new")),
            GitChange.Update("apps/P/app.yaml", Encoding.UTF8.GetBytes("upd")),
            GitChange.Delete("apps/P/old.js")), default);
        sha.Should().Be("c2");
        var b = Body(h.Requests.Single(r => r.Method == "POST"));
        b.GetProperty("refUpdates")[0].GetProperty("name").GetString().Should().Be("refs/heads/session/a-1");
        b.GetProperty("refUpdates")[0].GetProperty("oldObjectId").GetString().Should().Be("c1");
        var commit = b.GetProperty("commits")[0];
        commit.GetProperty("author").GetProperty("email").GetString().Should().Be("a@x.invalid");
        var changes = commit.GetProperty("changes").EnumerateArray().ToList();
        changes.Select(c => c.GetProperty("changeType").GetString()).Should().Equal("add", "edit", "delete");
        changes[0].GetProperty("item").GetProperty("path").GetString().Should().Be("/apps/P/new.js");
        changes[0].GetProperty("newContent").GetProperty("contentType").GetString().Should().Be("base64encoded");
        Convert.FromBase64String(changes[0].GetProperty("newContent").GetProperty("content").GetString()!).Should().Equal(Encoding.UTF8.GetBytes("new"));
        changes[2].TryGetProperty("newContent", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Stale_parent_is_a_conflict_before_and_during_the_push()
    {
        var before = WithBranch(new ScriptedHandler(), "session/a-1", "c9");
        await FluentActions.Awaiting(() => Client(before).CommitAsync(Request(GitChange.Delete("a.txt")), default)).Should().ThrowAsync<GitHostConflictException>();
        before.Requests.Should().NotContain(r => r.Method != "GET");

        foreach (var reply in new Func<SeenRequest, HttpResponseMessage>[]
        {
            _ => ScriptedHandler.Json(HttpStatusCode.Conflict, new { message = "x" }),
            _ => ScriptedHandler.Json(HttpStatusCode.BadRequest, new { message = "TF401028: The reference 'refs/heads/x' has already been updated by another client" }),
        })
        {
            var during = WithBranch(new ScriptedHandler(), "session/a-1", "c1").On("POST", R + "/pushes", reply);
            await FluentActions.Awaiting(() => Client(during).CommitAsync(Request(GitChange.Delete("a.txt")), default)).Should().ThrowAsync<GitHostConflictException>();
        }
        var other = WithBranch(new ScriptedHandler(), "session/a-1", "c1").On("POST", R + "/pushes", HttpStatusCode.BadRequest);
        await FluentActions.Awaiting(() => Client(other).CommitAsync(Request(GitChange.Delete("a.txt")), default)).Should().ThrowAsync<GitHostRequestException>();
    }

    [Fact]
    public async Task OpenPullRequest_posts_refs_and_returns_the_web_url()
    {
        var h = new ScriptedHandler().On("POST", R + "/pullrequests", HttpStatusCode.Created, new { pullRequestId = 7 });
        var uri = await Client(h).OpenPullRequestAsync("session/a-1-pr", "main", "T", new string('x', 5000), default);
        uri.Should().Be(new Uri("https://dev.azure.com/acme/Proj/_git/app/pullrequest/7"));
        var b = Body(h.Requests[0]);
        b.GetProperty("sourceRefName").GetString().Should().Be("refs/heads/session/a-1-pr");
        b.GetProperty("targetRefName").GetString().Should().Be("refs/heads/main");
        b.GetProperty("description").GetString()!.Length.Should().BeLessThanOrEqualTo(4000);
        var dup = new ScriptedHandler().On("POST", R + "/pullrequests", HttpStatusCode.Conflict);
        await FluentActions.Awaiting(() => Client(dup).OpenPullRequestAsync("a", "b", "t", "b", default)).Should().ThrowAsync<GitHostConflictException>();
    }

    private static object Policy(bool enabled, bool blocking, params object[] scope) => new { isEnabled = enabled, isBlocking = blocking, isDeleted = false, settings = new { scope } };

    private static ScriptedHandler Policies(params object[] policies) =>
        new ScriptedHandler().On("GET", R, HttpStatusCode.OK, new { id = RepoId, defaultBranch = "refs/heads/main" })
            .On("GET", "/acme/Proj/_apis/policy/configurations", HttpStatusCode.OK, new { value = policies });

    [Fact]
    public async Task IsProtected_is_any_enabled_blocking_policy_scoped_to_the_branch()
    {
        var exact = new { refName = "refs/heads/main", matchKind = "Exact", repositoryId = RepoId };
        (await Client(Policies(Policy(true, true, exact))).IsProtectedAsync("main", default)).Should().BeTrue();
        (await Client(Policies(Policy(true, true, new { refName = "refs/heads/main", matchKind = "Exact", repositoryId = (string?)null }))).IsProtectedAsync("main", default)).Should().BeTrue();
        (await Client(Policies(Policy(true, true, new { refName = "refs/heads/rel/", matchKind = "Prefix", repositoryId = RepoId }))).IsProtectedAsync("rel/1", default)).Should().BeTrue();
        (await Client(Policies(Policy(true, true, new { refName = (string?)null, matchKind = "DefaultBranch", repositoryId = RepoId }))).IsProtectedAsync("main", default)).Should().BeTrue();

        (await Client(Policies(Policy(true, false, exact))).IsProtectedAsync("main", default)).Should().BeFalse(); // not blocking
        (await Client(Policies(Policy(false, true, exact))).IsProtectedAsync("main", default)).Should().BeFalse(); // disabled
        (await Client(Policies(Policy(true, true, new { refName = "refs/heads/main", matchKind = "Exact", repositoryId = "other" }))).IsProtectedAsync("main", default)).Should().BeFalse();
        (await Client(Policies(Policy(true, true, new { refName = "refs/heads/dev", matchKind = "Exact", repositoryId = RepoId }))).IsProtectedAsync("main", default)).Should().BeFalse();
    }

    [Fact]
    public async Task IsProtected_pages_through_policies_and_403_means_the_host_cannot_tell()
    {
        var h = new ScriptedHandler().On("GET", R, HttpStatusCode.OK, new { id = RepoId })
            .On("GET", "/acme/Proj/_apis/policy/configurations", s =>
            {
                if (s.Query.Contains("continuationToken=tok"))
                    return ScriptedHandler.Json(HttpStatusCode.OK, new { value = new[] { Policy(true, true, new { refName = "refs/heads/main", matchKind = "Exact", repositoryId = (string?)null }) } });
                var first = ScriptedHandler.Json(HttpStatusCode.OK, new { value = Array.Empty<object>() });
                first.Headers.Add("x-ms-continuationtoken", "tok");
                return first;
            });
        (await Client(h).IsProtectedAsync("main", default)).Should().BeTrue();
        var denied = new ScriptedHandler().On("GET", R, HttpStatusCode.OK, new { id = RepoId }).On("GET", "/acme/Proj/_apis/policy/configurations", HttpStatusCode.Forbidden);
        (await Client(denied).IsProtectedAsync("main", default)).Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Throttling_and_server_errors_are_unavailable(HttpStatusCode status)
    {
        var h = new ScriptedHandler().On("GET", R + "/refs", status);
        await FluentActions.Awaiting(() => Client(h).BranchHeadAsync("main", default)).Should().ThrowAsync<GitHostUnavailableException>();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NonAuthoritativeInformation)] // the sign-in page answered for a refused token
    public async Task Refused_credential_is_an_auth_error(HttpStatusCode status)
    {
        var h = new ScriptedHandler().On("GET", R + "/refs", status);
        await FluentActions.Awaiting(() => Client(h).BranchHeadAsync("main", default)).Should().ThrowAsync<GitHostAuthException>();
    }

    [Fact]
    public async Task Missing_repository_is_an_auth_error()
    {
        var h = new ScriptedHandler().On("GET", R + "/refs", HttpStatusCode.NotFound);
        (await FluentActions.Awaiting(() => Client(h).BranchHeadAsync("main", default)).Should().ThrowAsync<GitHostAuthException>()).Which.Message.Should().Contain("repository not found or not accessible");
    }

    [Fact]
    public async Task A_github_app_credential_is_refused()
    {
        var c = new AzureDevOpsClient(new HttpClient(new ScriptedHandler()), Remote, new StaticGitCredentialSource(GitHostCredential.ForGitHubApp("1", "2", "pem")));
        await FluentActions.Awaiting(() => c.BranchHeadAsync("main", default)).Should().ThrowAsync<GitHostAuthException>();
    }

    [Fact]
    public async Task Token_never_in_exception_message()
    {
        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.InternalServerError, HttpStatusCode.BadRequest })
        {
            var h = new ScriptedHandler().On("GET", R + "/refs", s => ScriptedHandler.Json(status, new { message = "echo " + Token, authorization = s.Authorization }));
            var ex = await FluentActions.Awaiting(() => Client(h).BranchHeadAsync("main", default)).Should().ThrowAsync<Exception>();
            ex.Which.ToString().Should().NotContain(Token).And.NotContain("Basic");
        }
        var net = new AzureDevOpsClient(new HttpClient(new Throwing()), Remote, new StaticGitCredentialSource(GitHostCredential.ForToken(Token)));
        (await FluentActions.Awaiting(() => net.BranchHeadAsync("main", default)).Should().ThrowAsync<GitHostUnavailableException>()).Which.ToString().Should().NotContain(Token);
    }

    private sealed class Throwing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw new HttpRequestException("boom " + request.Headers.Authorization);
    }

    [Fact]
    public async Task No_request_targets_a_merge_or_completion_endpoint()
    {
        var h = WithBranch(new ScriptedHandler(), "session/a-1", "c1")
            .On("POST", R + "/pushes", HttpStatusCode.Created, new { commits = new object[] { new { commitId = "c2" } } })
            .On("POST", R + "/pullrequests", HttpStatusCode.Created, new { pullRequestId = 1 });
        var c = Client(h);
        await c.CommitAsync(Request(GitChange.Delete("a.txt")), default);
        await c.OpenPullRequestAsync("a", "main", "t", "b", default);
        h.Requests.Should().NotContain(r => r.Method == "PATCH" || r.Method == "PUT");
        typeof(IGitHostClient).GetMethods().Select(m => m.Name).Should().NotContain(n => n.Contains("Merge") || n.Contains("Complete") || n.Contains("Approve"));
    }

    [Theory]
    [InlineData("https://dev.azure.com/acme/Proj/_git/app", "https://dev.azure.com/acme/Proj/_apis/git/repositories/app/refs")]
    [InlineData("https://dev.azure.com/acme/_git/app", "https://dev.azure.com/acme/app/_apis/git/repositories/app/refs")]
    [InlineData("https://dev.azure.com/acme/My%20Proj/_git/app", "https://dev.azure.com/acme/My%20Proj/_apis/git/repositories/app/refs")]
    [InlineData("https://acme.visualstudio.com/Proj/_git/app", "https://acme.visualstudio.com/Proj/_apis/git/repositories/app/refs")]
    [InlineData("https://acme.visualstudio.com/DefaultCollection/Proj/_git/app", "https://acme.visualstudio.com/DefaultCollection/Proj/_apis/git/repositories/app/refs")]
    [InlineData("https://tfs.example.org/tfs/Col/Proj/_git/app", "https://tfs.example.org/tfs/Col/Proj/_apis/git/repositories/app/refs")]
    public async Task Remote_forms_map_to_the_repository_api(string remote, string refs)
    {
        Uri? seen = null;
        var h = new ScriptedHandler();
        var handler = new Capture(u => seen = u);
        var c = new AzureDevOpsClient(new HttpClient(handler), new Uri(remote), new StaticGitCredentialSource(GitHostCredential.ForToken("t")));
        await c.BranchHeadAsync("main", default);
        seen!.GetLeftPart(UriPartial.Path).Should().Be(refs);
        seen.Query.Should().Contain("api-version=7.1");
        _ = h;
    }

    private sealed class Capture(Action<Uri> on) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            on(request.RequestUri!);
            return Task.FromResult(ScriptedHandler.Json(HttpStatusCode.OK, new { value = Array.Empty<object>() }));
        }
    }

    [Fact]
    public void Remote_must_contain_git_segment()
    {
        FluentActions.Invoking(() => new AzureDevOpsClient(new HttpClient(), new Uri("https://dev.azure.com/acme/Proj"), new StaticGitCredentialSource(GitHostCredential.ForToken("t")))).Should().Throw<ArgumentException>();
    }

    // ---- X.17c task 4: required checks and the open pull request -------------------------------------------------------------

    private const string BuildType = "0609b952-1397-4640-95ec-e00a01b2c241";

    private static object BuildPolicy(string typeId, string? display, bool enabled, bool blocking, params object[] scope) =>
        new { isEnabled = enabled, isBlocking = blocking, isDeleted = false, type = new { id = typeId }, settings = new { displayName = display, scope } };

    [Fact]
    public async Task Required_checks_detected_azuredevops_are_the_display_names_of_blocking_build_policies_on_the_branch()
    {
        var main = new { refName = "refs/heads/main", matchKind = "Exact", repositoryId = RepoId };
        var h = Policies(
            BuildPolicy(BuildType, "xrmverse-solution-checks", true, true, main),
            BuildPolicy(BuildType, "unit tests", true, true, new { refName = (string?)null, matchKind = "DefaultBranch", repositoryId = RepoId }),
            BuildPolicy(BuildType, "disabled one", false, true, main),
            BuildPolicy(BuildType, "not blocking", true, false, main),
            BuildPolicy(BuildType, "other branch", true, true, new { refName = "refs/heads/dev", matchKind = "Exact", repositoryId = RepoId }),
            BuildPolicy("fa4e907d-c16b-4a4c-9dfa-4906e5d171dd", "minimum reviewers", true, true, main)); // not a build validation

        (await Client(h).RequiredChecksAsync("main", default)).Should().Equal("unit tests", "xrmverse-solution-checks");
    }

    [Fact]
    public async Task Required_checks_without_policies_are_empty_and_403_means_the_host_cannot_tell()
    {
        (await Client(Policies()).RequiredChecksAsync("main", default)).Should().BeEmpty();
        var denied = new ScriptedHandler().On("GET", R, HttpStatusCode.OK, new { id = RepoId }).On("GET", "/acme/Proj/_apis/policy/configurations", HttpStatusCode.Forbidden);
        (await Client(denied).RequiredChecksAsync("main", default)).Should().BeNull();
    }

    [Fact]
    public async Task Find_open_pull_request_filters_by_active_status_and_both_refs()
    {
        var h = new ScriptedHandler().On("GET", R + "/pullrequests", HttpStatusCode.OK, new { value = new[] { new { pullRequestId = 12 } } });

        (await Client(h).FindOpenPullRequestAsync("xrmverse/checks", "main", default)).Should().Be(new Uri("https://dev.azure.com/acme/Proj/_git/app/pullrequest/12"));

        var query = Uri.UnescapeDataString(h.Requests.Single().Query);
        query.Should().Contain("searchCriteria.status=active").And.Contain("searchCriteria.sourceRefName=refs/heads/xrmverse/checks").And.Contain("searchCriteria.targetRefName=refs/heads/main");
        var none = new ScriptedHandler().On("GET", R + "/pullrequests", HttpStatusCode.OK, new { value = Array.Empty<object>() });
        (await Client(none).FindOpenPullRequestAsync("xrmverse/checks", "main", default)).Should().BeNull();
    }

    [Fact]
    public async Task Find_open_pull_request_from_a_branch_to_any_target_names_its_target()
    {
        var h = new ScriptedHandler().On("GET", R + "/pullrequests", HttpStatusCode.OK,
            new { value = new[] { new { pullRequestId = 12, targetRefName = "refs/heads/release" } } });

        (await Client(h).FindOpenPullRequestFromAsync("xrmverse/checks", default))
            .Should().Be((new Uri("https://dev.azure.com/acme/Proj/_git/app/pullrequest/12"), "release"));

        var query = Uri.UnescapeDataString(h.Requests.Single().Query);
        query.Should().Contain("searchCriteria.status=active").And.Contain("searchCriteria.sourceRefName=refs/heads/xrmverse/checks").And.NotContain("targetRefName");
        var none = new ScriptedHandler().On("GET", R + "/pullrequests", HttpStatusCode.OK, new { value = Array.Empty<object>() });
        (await Client(none).FindOpenPullRequestFromAsync("xrmverse/checks", default)).Should().BeNull();
    }
}
