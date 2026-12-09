using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Xrmd.Admin.Git;
using Xrmd.Admin.Git.Hosts;

namespace Xrmd.Integration.Tests.Git;

/// <summary>Plan X.17b, task 2: <see cref="GitHubClient"/> and <see cref="GitHubAppTokens"/> against a scripted handler; no real host.</summary>
public sealed class GitHubClientTests
{
    private const string Token = "ghp_ThisIsASecretTokenValue0123456789";
    private static readonly Uri Remote = new("https://github.com/acme/app.git");
    private const string Repo = "/repos/acme/app/";

    private sealed record Seen(string Method, string Path, string Query, string Body, string? Authorization);

    private sealed class Scripted : HttpMessageHandler
    {
        private readonly List<(string Method, string Path, Func<Seen, HttpResponseMessage> Reply)> _routes = [];
        public List<Seen> Requests { get; } = [];

        public Scripted On(string method, string path, Func<Seen, HttpResponseMessage> reply) { _routes.Add((method, path, reply)); return this; }
        public Scripted On(string method, string path, HttpStatusCode status, object? json = null) => On(method, path, _ => Json(status, json));

        public static HttpResponseMessage Json(HttpStatusCode status, object? json) =>
            new(status) { Content = new StringContent(json is null ? "{}" : JsonSerializer.Serialize(json), Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var seen = new Seen(request.Method.Method, path, request.RequestUri.Query, body, request.Headers.Authorization?.ToString());
            Requests.Add(seen);
            if (path.EndsWith("/merges", StringComparison.Ordinal) || System.Text.RegularExpressions.Regex.IsMatch(path, @"/pulls/\d+/merge$"))
                throw new Xunit.Sdk.XunitException("A merge endpoint was called: " + path);
            foreach (var (method, route, reply) in _routes)
                if (method == seen.Method && route == path) return reply(seen);
            throw new Xunit.Sdk.XunitException($"Unscripted request {seen.Method} {path}");
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static GitHubClient Client(Scripted h, GitHostCredential? credential = null, TimeProvider? time = null) =>
        new(new HttpClient(h), Remote, new StaticGitCredentialSource(credential ?? GitHostCredential.ForToken(Token)), time);

    private static JsonElement Body(Seen s) => JsonDocument.Parse(s.Body).RootElement;

    private static Scripted WithBranch(Scripted h, string branch, string head) =>
        h.On("GET", Repo + "git/ref/heads/" + branch, HttpStatusCode.OK, new { @ref = "refs/heads/" + branch, @object = new { sha = head } })
         .On("GET", Repo + "git/commits/" + head, HttpStatusCode.OK, new { sha = head, tree = new { sha = "tree-" + head } });

    [Fact]
    public async Task BranchHead_returns_sha_or_null_and_sends_bearer()
    {
        var h = new Scripted()
            .On("GET", Repo + "git/ref/heads/main", HttpStatusCode.OK, new { @object = new { sha = "abc" } })
            .On("GET", Repo + "git/ref/heads/session/x", HttpStatusCode.NotFound)
            .On("GET", "/repos/acme/app", HttpStatusCode.OK);
        var c = Client(h);
        (await c.BranchHeadAsync("main", default)).Should().Be("abc");
        (await c.BranchHeadAsync("session/x", default)).Should().BeNull();
        h.Requests[0].Authorization.Should().Be("Bearer " + Token);
    }

    [Fact]
    public async Task Tree_filters_prefix_keeps_nested_blobs_and_skips_trees()
    {
        var h = WithBranch(new Scripted(), "main", "c1").On("GET", Repo + "git/trees/tree-c1", HttpStatusCode.OK, new
        {
            truncated = false,
            tree = new object[]
            {
                new { path = "apps", type = "tree", sha = "t1" },
                new { path = "apps/P/app.yaml", type = "blob", sha = "b1" },
                new { path = "apps/P/web/a/b.js", type = "blob", sha = "b2" },
                new { path = "apps/Other/x.txt", type = "blob", sha = "b3" },
                new { path = "apps/PX/y.txt", type = "blob", sha = "b4" },
                new { path = "README.md", type = "blob", sha = "b5" },
            },
        });
        var c = Client(h);
        var scoped = await c.TreeAsync("c1", "apps/P/", default);
        scoped.Should().BeEquivalentTo(new Dictionary<string, string> { ["apps/P/app.yaml"] = "b1", ["apps/P/web/a/b.js"] = "b2" });
        (await c.TreeAsync("c1", "", default)).Should().HaveCount(5);
        h.Requests.Should().Contain(r => r.Query == "?recursive=1");
    }

    [Fact]
    public async Task Truncated_tree_fails_explicitly()
    {
        var h = WithBranch(new Scripted(), "main", "c1").On("GET", Repo + "git/trees/tree-c1", HttpStatusCode.OK, new { truncated = true, tree = Array.Empty<object>() });
        var act = () => Client(h).TreeAsync("c1", "", default);
        (await act.Should().ThrowAsync<GitHostUnavailableException>()).Which.Message.Should().Contain("truncated");
    }

    [Fact]
    public async Task ReadFile_returns_raw_bytes_for_a_nested_path()
    {
        byte[] bytes = [0, 1, 2, 255];
        var h = new Scripted().On("GET", Repo + "contents/apps/P/web/a b.js", s =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        (await Client(h).ReadFileAsync("c1", "apps/P/web/a b.js", default)).Should().Equal(bytes);
        h.Requests[0].Query.Should().Be("?ref=c1");
    }

    [Fact]
    public async Task CreateBranch_posts_ref_and_existing_branch_is_a_conflict()
    {
        var h = new Scripted().On("POST", Repo + "git/refs", s => Scripted.Json(HttpStatusCode.Created, new { }));
        await Client(h).CreateBranchAsync("session/a-1", "c1", default);
        Body(h.Requests[0]).GetProperty("ref").GetString().Should().Be("refs/heads/session/a-1");
        Body(h.Requests[0]).GetProperty("sha").GetString().Should().Be("c1");

        var dup = new Scripted().On("POST", Repo + "git/refs", _ => Scripted.Json(HttpStatusCode.UnprocessableEntity, new { message = "Reference already exists" }));
        await FluentActions.Awaiting(() => Client(dup).CreateBranchAsync("b", "c1", default)).Should().ThrowAsync<GitHostConflictException>();
    }

    private static GitCommitRequest Request(params GitChange[] changes) =>
        new("session/a-1", "c1", changes, "msg\n\nSigned-off-by: A <a@x.invalid>", "A", "a@x.invalid");

    private static Scripted CommitScript(Func<Seen, HttpResponseMessage>? patch = null) =>
        WithBranch(new Scripted(), "session/a-1", "c1")
            .On("POST", Repo + "git/blobs", s => Scripted.Json(HttpStatusCode.Created, new { sha = "blob-" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s.Body)))[..6] }))
            .On("POST", Repo + "git/trees", HttpStatusCode.Created, new { sha = "tree2" })
            .On("POST", Repo + "git/commits", HttpStatusCode.Created, new { sha = "c2" })
            .On("PATCH", Repo + "git/refs/heads/session/a-1", patch ?? (_ => Scripted.Json(HttpStatusCode.OK, new { })));

    [Fact]
    public async Task Commit_adds_updates_and_deletes_nested_paths_with_a_new_commit_on_the_parent()
    {
        var h = CommitScript();
        var sha = await Client(h).CommitAsync(Request(
            GitChange.Add("apps/P/web/deep/new.js", Encoding.UTF8.GetBytes("new")),
            GitChange.Update("apps/P/app.yaml", Encoding.UTF8.GetBytes("upd")),
            GitChange.Delete("apps/P/old/gone.txt")), default);
        sha.Should().Be("c2");

        var tree = Body(h.Requests.Single(r => r.Path == Repo + "git/trees"));
        tree.GetProperty("base_tree").GetString().Should().Be("tree-c1");
        var entries = tree.GetProperty("tree").EnumerateArray().ToList();
        entries.Select(e => e.GetProperty("path").GetString()).Should().Equal("apps/P/web/deep/new.js", "apps/P/app.yaml", "apps/P/old/gone.txt");
        entries[0].GetProperty("sha").GetString().Should().StartWith("blob-");
        entries[2].GetProperty("sha").ValueKind.Should().Be(JsonValueKind.Null);

        var blob = Body(h.Requests.First(r => r.Path == Repo + "git/blobs"));
        Convert.FromBase64String(blob.GetProperty("content").GetString()!).Should().Equal(Encoding.UTF8.GetBytes("new"));
        blob.GetProperty("encoding").GetString().Should().Be("base64");

        var commit = Body(h.Requests.Single(r => r.Path == Repo + "git/commits"));
        commit.GetProperty("parents")[0].GetString().Should().Be("c1");
        commit.GetProperty("tree").GetString().Should().Be("tree2");
        commit.GetProperty("author").GetProperty("name").GetString().Should().Be("A");
        commit.GetProperty("author").GetProperty("email").GetString().Should().Be("a@x.invalid");
        commit.GetProperty("message").GetString().Should().Contain("Signed-off-by: A <a@x.invalid>");
    }

    [Fact]
    public async Task Ref_update_is_never_forced()
    {
        var h = CommitScript();
        await Client(h).CommitAsync(Request(GitChange.Delete("a.txt")), default);
        var patch = h.Requests.Single(r => r.Method == "PATCH");
        Body(patch).GetProperty("force").GetBoolean().Should().BeFalse();
        Body(patch).GetProperty("sha").GetString().Should().Be("c2");
    }

    [Fact]
    public async Task Stale_parent_is_a_conflict()
    {
        var h = WithBranch(new Scripted(), "session/a-1", "c9");
        await FluentActions.Awaiting(() => Client(h).CommitAsync(Request(GitChange.Delete("a.txt")), default)).Should().ThrowAsync<GitHostConflictException>();
        h.Requests.Should().NotContain(r => r.Method != "GET");
    }

    [Fact]
    public async Task Not_a_fast_forward_on_the_ref_update_is_a_conflict()
    {
        var h = CommitScript(_ => Scripted.Json(HttpStatusCode.UnprocessableEntity, new { message = "Update is not a fast forward" }));
        await FluentActions.Awaiting(() => Client(h).CommitAsync(Request(GitChange.Delete("a.txt")), default)).Should().ThrowAsync<GitHostConflictException>();
    }

    [Fact]
    public async Task OpenPullRequest_posts_and_returns_the_web_url()
    {
        var h = new Scripted().On("POST", Repo + "pulls", HttpStatusCode.Created, new { html_url = "https://github.com/acme/app/pull/7", number = 7 });
        var uri = await Client(h).OpenPullRequestAsync("session/a-1-pr", "main", "T", "B", default);
        uri.Should().Be(new Uri("https://github.com/acme/app/pull/7"));
        var b = Body(h.Requests[0]);
        b.GetProperty("head").GetString().Should().Be("session/a-1-pr");
        b.GetProperty("base").GetString().Should().Be("main");
    }

    [Theory]
    [InlineData("""{"protected":true}""", true)]
    [InlineData("""{"protected":false}""", false)]
    [InlineData("""{"name":"main"}""", null)]
    public async Task IsProtected_reads_the_protected_flag(string json, bool? expected)
    {
        var h = new Scripted().On("GET", Repo + "branches/main", s => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        (await Client(h).IsProtectedAsync("main", default)).Should().Be(expected);
    }

    [Fact]
    public async Task IsProtected_missing_branch_is_a_conflict()
    {
        var h = new Scripted().On("GET", Repo + "branches/nope", HttpStatusCode.NotFound).On("GET", "/repos/acme/app", HttpStatusCode.OK);
        await FluentActions.Awaiting(() => Client(h).IsProtectedAsync("nope", default)).Should().ThrowAsync<GitHostConflictException>();
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Throttling_and_server_errors_are_unavailable(HttpStatusCode status)
    {
        var h = new Scripted().On("GET", Repo + "git/ref/heads/main", status);
        await FluentActions.Awaiting(() => Client(h).BranchHeadAsync("main", default)).Should().ThrowAsync<GitHostUnavailableException>();
    }

    [Fact]
    public async Task Network_failure_is_unavailable()
    {
        var c = new GitHubClient(new HttpClient(new ThrowingHandler()), Remote, new StaticGitCredentialSource(GitHostCredential.ForToken(Token)));
        await FluentActions.Awaiting(() => c.BranchHeadAsync("main", default)).Should().ThrowAsync<GitHostUnavailableException>();
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw new HttpRequestException("boom " + request.Headers.Authorization);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Refused_credential_is_an_auth_error(HttpStatusCode status)
    {
        var h = new Scripted().On("GET", Repo + "git/ref/heads/main", status);
        await FluentActions.Awaiting(() => Client(h).BranchHeadAsync("main", default)).Should().ThrowAsync<GitHostAuthException>();
    }

    [Fact]
    public async Task Token_never_in_exception_message()
    {
        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.InternalServerError, HttpStatusCode.UnprocessableEntity })
        {
            var h = new Scripted().On("GET", Repo + "git/ref/heads/main", s =>
                Scripted.Json(status, new { message = "echo " + Token, authorization = s.Authorization }));
            var ex = await FluentActions.Awaiting(() => Client(h).BranchHeadAsync("main", default)).Should().ThrowAsync<Exception>();
            ex.Which.ToString().Should().NotContain(Token).And.NotContain("Bearer");
        }
        var net = new GitHubClient(new HttpClient(new ThrowingHandler()), Remote, new StaticGitCredentialSource(GitHostCredential.ForToken(Token)));
        var e2 = await FluentActions.Awaiting(() => net.BranchHeadAsync("main", default)).Should().ThrowAsync<Exception>();
        e2.Which.ToString().Should().NotContain(Token).And.NotContain("Bearer");
    }

    [Fact]
    public async Task No_request_targets_a_merge_endpoint()
    {
        var h = CommitScript().On("POST", Repo + "pulls", HttpStatusCode.Created, new { html_url = "https://github.com/acme/app/pull/1" })
            .On("GET", Repo + "branches/main", HttpStatusCode.OK, new { @protected = true });
        var c = Client(h);
        await c.CommitAsync(Request(GitChange.Delete("a.txt")), default);
        await c.OpenPullRequestAsync("a", "main", "t", "b", default);
        await c.IsProtectedAsync("main", default);
        h.Requests.Should().NotContain(r => r.Path.EndsWith("/merges") || r.Path.EndsWith("/merge"));
        typeof(IGitHostClient).GetMethods().Select(m => m.Name).Should().NotContain(n => n.Contains("Merge") || n.Contains("Complete") || n.Contains("Approve"));
    }

    [Fact]
    public async Task Missing_repository_is_an_auth_error_but_a_missing_branch_is_not()
    {
        var h = new Scripted().On("GET", Repo + "git/ref/heads/main", HttpStatusCode.NotFound).On("GET", "/repos/acme/app", HttpStatusCode.NotFound);
        var ex = await FluentActions.Awaiting(() => Client(h).BranchHeadAsync("main", default)).Should().ThrowAsync<GitHostAuthException>();
        ex.Which.Message.Should().Contain("repository not found or not accessible");
        var post = new Scripted().On("POST", Repo + "git/refs", HttpStatusCode.NotFound);
        await FluentActions.Awaiting(() => Client(post).CreateBranchAsync("b", "c1", default)).Should().ThrowAsync<GitHostAuthException>();
    }

    [Fact]
    public async Task Other_422_is_a_request_error_not_a_conflict()
    {
        var h = WithBranch(new Scripted(), "session/a-1", "c1")
            .On("POST", Repo + "git/blobs", HttpStatusCode.UnprocessableEntity);
        var ex = await FluentActions.Awaiting(() => Client(h).CommitAsync(Request(GitChange.Add("a.txt", [1])), default)).Should().ThrowAsync<GitHostRequestException>();
        ex.Which.Message.Should().Contain("422");
        var pr = new Scripted().On("POST", Repo + "pulls", _ => Scripted.Json(HttpStatusCode.UnprocessableEntity, new { message = "No commits between main and x" }));
        await FluentActions.Awaiting(() => Client(pr).OpenPullRequestAsync("x", "main", "t", "b", default)).Should().ThrowAsync<GitHostRequestException>();
        var dup = new Scripted().On("POST", Repo + "pulls", _ => Scripted.Json(HttpStatusCode.UnprocessableEntity, new { message = "A pull request already exists for acme:x." }));
        await FluentActions.Awaiting(() => Client(dup).OpenPullRequestAsync("x", "main", "t", "b", default)).Should().ThrowAsync<GitHostConflictException>();
    }

    [Fact]
    public async Task App_token_404_is_an_auth_error()
    {
        var (pem, _) = NewKey();
        var h = new Scripted().On("POST", "/app/installations/42/access_tokens", HttpStatusCode.NotFound);
        await FluentActions.Awaiting(() => Client(h, GitHostCredential.ForGitHubApp("123", "42", pem)).BranchHeadAsync("main", default)).Should().ThrowAsync<GitHostAuthException>();
    }

    [Fact]
    public async Task App_token_cache_follows_the_private_key()
    {
        var clock = new Clock(new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero));
        var h = TokenScript(() => clock.Now.AddHours(1));
        var tokens = new GitHubAppTokens(new HttpClient(h), new Uri("https://api.github.com/"), clock);
        await tokens.GetAsync("123", "42", NewKey().Pem, default);
        await tokens.GetAsync("123", "42", NewKey().Pem, default); // another key: not served from the cache
        h.Requests.Count(r => r.Path.EndsWith("access_tokens")).Should().Be(2);
    }

    [Fact]
    public async Task App_token_is_evicted_on_401_and_the_call_retried_once()
    {
        var clock = new Clock(new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero));
        var (pem, _) = NewKey();
        var minted = 0;
        var calls = 0;
        var h = new Scripted()
            .On("POST", "/app/installations/42/access_tokens", _ => Scripted.Json(HttpStatusCode.Created, new { token = "ghs_" + ++minted, expires_at = clock.Now.AddHours(1).ToString("o") }))
            .On("GET", Repo + "git/ref/heads/main", s => ++calls == 1 ? Scripted.Json(HttpStatusCode.Unauthorized, null) : Scripted.Json(HttpStatusCode.OK, new { @object = new { sha = "abc" } }));
        var c = Client(h, GitHostCredential.ForGitHubApp("123", "42", pem), clock);
        (await c.BranchHeadAsync("main", default)).Should().Be("abc");
        minted.Should().Be(2);
        h.Requests.Where(r => r.Path.EndsWith("heads/main")).Select(r => r.Authorization).Should().Equal("Bearer ghs_1", "Bearer ghs_2");

        // a second 401 is an auth error: no endless loop
        var h2 = new Scripted()
            .On("POST", "/app/installations/42/access_tokens", _ => Scripted.Json(HttpStatusCode.Created, new { token = "ghs_x", expires_at = clock.Now.AddHours(1).ToString("o") }))
            .On("GET", Repo + "git/ref/heads/main", HttpStatusCode.Unauthorized);
        await FluentActions.Awaiting(() => Client(h2, GitHostCredential.ForGitHubApp("123", "42", pem), clock).BranchHeadAsync("main", default)).Should().ThrowAsync<GitHostAuthException>();
        h2.Requests.Count(r => r.Path.EndsWith("heads/main")).Should().Be(2);
    }

    // ---- GitHub App tokens ----

    private static (string Pem, RSA Key) NewKey()
    {
        var rsa = RSA.Create(2048);
        return (rsa.ExportRSAPrivateKeyPem(), rsa);
    }

    private static Scripted TokenScript(Func<DateTimeOffset> expires, Action? onToken = null) =>
        new Scripted().On("POST", "/app/installations/42/access_tokens", s =>
        {
            onToken?.Invoke();
            return Scripted.Json(HttpStatusCode.Created, new { token = "ghs_InstallationTokenValue", expires_at = expires().ToString("o") });
        }).On("GET", Repo + "git/ref/heads/main", HttpStatusCode.OK, new { @object = new { sha = "abc" } });

    [Fact]
    public async Task App_token_is_cached_until_five_minutes_before_expiry()
    {
        var clock = new Clock(new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero));
        var expiry = clock.Now.AddHours(1);
        var (pem, _) = NewKey();
        var h = TokenScript(() => expiry);
        var c = Client(h, GitHostCredential.ForGitHubApp("123", "42", pem), clock);

        await c.BranchHeadAsync("main", default);
        clock.Now = expiry.AddMinutes(-5.1);
        await c.BranchHeadAsync("main", default);
        h.Requests.Count(r => r.Path.EndsWith("access_tokens")).Should().Be(1);
        h.Requests.Last().Authorization.Should().Be("Bearer ghs_InstallationTokenValue");

        clock.Now = expiry.AddMinutes(-4.9);
        await c.BranchHeadAsync("main", default);
        h.Requests.Count(r => r.Path.EndsWith("access_tokens")).Should().Be(2);
    }

    [Fact]
    public async Task Jwt_claims_and_signature()
    {
        var now = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
        var (pem, key) = NewKey();
        var h = TokenScript(() => now.AddHours(1));
        var c = Client(h, GitHostCredential.ForGitHubApp("123", "42", pem), new Clock(now));
        await c.BranchHeadAsync("main", default);

        var auth = h.Requests.Single(r => r.Path.EndsWith("access_tokens")).Authorization!;
        auth.Should().StartWith("Bearer ");
        var parts = auth["Bearer ".Length..].Split('.');
        parts.Should().HaveCount(3);
        static byte[] Decode(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/').PadRight((s.Length + 3) / 4 * 4, '='));
        JsonDocument.Parse(Decode(parts[0])).RootElement.GetProperty("alg").GetString().Should().Be("RS256");
        var claims = JsonDocument.Parse(Decode(parts[1])).RootElement;
        claims.GetProperty("iat").GetInt64().Should().Be(now.AddSeconds(-60).ToUnixTimeSeconds());
        claims.GetProperty("exp").GetInt64().Should().Be(now.AddMinutes(9).ToUnixTimeSeconds());
        claims.GetProperty("iss").GetString().Should().Be("123");
        key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Decode(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).Should().BeTrue();
    }

    [Fact]
    public async Task App_token_request_refused_is_an_auth_error_without_key_material()
    {
        var (pem, _) = NewKey();
        var h = new Scripted().On("POST", "/app/installations/42/access_tokens", HttpStatusCode.Unauthorized);
        var ex = await FluentActions.Awaiting(() => Client(h, GitHostCredential.ForGitHubApp("123", "42", pem)).BranchHeadAsync("main", default))
            .Should().ThrowAsync<GitHostAuthException>();
        ex.Which.Message.Should().NotContain("PRIVATE KEY");
    }

    [Fact]
    public async Task Bad_private_key_is_an_auth_error()
    {
        var h = new Scripted();
        var c = Client(h, GitHostCredential.ForGitHubApp("123", "42", "-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----"));
        await FluentActions.Awaiting(() => c.BranchHeadAsync("main", default)).Should().ThrowAsync<GitHostAuthException>();
    }

    // ---- credential parsing ----

    [Fact]
    public void Credential_plaintext_shapes_of_X17a()
    {
        GitHostCredential.FromPlaintext(GitCredentialKinds.Token, Token).Token.Should().Be(Token);
        var app = GitHostCredential.FromPlaintext(GitCredentialKinds.GitHubApp,
            JsonSerializer.Serialize(new { appId = "1", installationId = "2", privateKey = "PEM" }));
        (app.AppId, app.InstallationId, app.PrivateKeyPem).Should().Be(("1", "2", "PEM"));
        FluentActions.Invoking(() => GitHostCredential.FromPlaintext(GitCredentialKinds.GitHubApp, "{\"appId\":\"1\"}")).Should().Throw<GitHostAuthException>();
        FluentActions.Invoking(() => GitHostCredential.FromPlaintext(GitCredentialKinds.GitHubApp, "not json " + Token)).Should().Throw<GitHostAuthException>()
            .Which.Message.Should().NotContain(Token);
    }

    [Fact]
    public void Remote_must_be_owner_and_repo()
    {
        FluentActions.Invoking(() => new GitHubClient(new HttpClient(), new Uri("https://github.com/acme"), new StaticGitCredentialSource(GitHostCredential.ForToken("t"))))
            .Should().Throw<ArgumentException>();
    }

    // ---- X.17c task 4: required checks and the open pull request -------------------------------------------------------------

    [Fact]
    public async Task Required_checks_detected_github_from_protection_contexts_checks_and_rulesets()
    {
        var h = new Scripted()
            .On("GET", Repo + "branches/main/protection/required_status_checks", HttpStatusCode.OK,
                new { contexts = new[] { "build" }, checks = new[] { new { context = "xrmverse-solution-checks", app_id = 1 }, new { context = "build", app_id = 2 } } })
            .On("GET", Repo + "rules/branches/main", HttpStatusCode.OK,
                new object[] { new { type = "required_status_checks", parameters = new { required_status_checks = new[] { new { context = "lint" } } } }, new { type = "deletion" } });

        var required = await Client(h).RequiredChecksAsync("main", default);

        required.Should().Equal("build", "lint", "xrmverse-solution-checks");
    }

    [Fact]
    public async Task Required_checks_of_an_unprotected_branch_are_an_empty_list_and_a_credential_that_cannot_read_them_is_null()
    {
        var none = new Scripted()
            .On("GET", Repo + "branches/main/protection/required_status_checks", HttpStatusCode.NotFound, new { message = "Branch not protected" })
            .On("GET", Repo + "rules/branches/main", HttpStatusCode.OK, Array.Empty<object>());
        (await Client(none).RequiredChecksAsync("main", default)).Should().BeEmpty();

        var denied = new Scripted().On("GET", Repo + "branches/main/protection/required_status_checks", HttpStatusCode.Forbidden);
        (await Client(denied).RequiredChecksAsync("main", default)).Should().BeNull();

        // A 404 that does not say "not protected" (a token without admin rights, a missing repository) cannot tell: null, never an empty list.
        var notFound = new Scripted().On("GET", Repo + "branches/main/protection/required_status_checks", HttpStatusCode.NotFound, new { message = "Not Found" });
        (await Client(notFound).RequiredChecksAsync("main", default)).Should().BeNull();
        var noBody = new Scripted().On("GET", Repo + "branches/main/protection/required_status_checks", HttpStatusCode.NotFound);
        (await Client(noBody).RequiredChecksAsync("main", default)).Should().BeNull();
    }

    [Fact]
    public async Task Find_open_pull_request_asks_for_the_head_in_the_owner_namespace()
    {
        var h = new Scripted().On("GET", Repo + "pulls", _ => Scripted.Json(HttpStatusCode.OK, new[] { new { html_url = "https://github.com/acme/app/pull/9" } }));

        var url = await Client(h).FindOpenPullRequestAsync("xrmverse/checks", "main", default);

        url.Should().Be(new Uri("https://github.com/acme/app/pull/9"));
        h.Requests.Single().Query.Should().Contain("state=open").And.Contain("head=acme%3Axrmverse%2Fchecks").And.Contain("base=main");
        var none = new Scripted().On("GET", Repo + "pulls", HttpStatusCode.OK, Array.Empty<object>());
        (await Client(none).FindOpenPullRequestAsync("xrmverse/checks", "main", default)).Should().BeNull();
    }

    [Fact]
    public async Task Find_open_pull_request_from_a_branch_to_any_base_names_its_base()
    {
        var h = new Scripted().On("GET", Repo + "pulls", _ => Scripted.Json(HttpStatusCode.OK,
            new[] { new { html_url = "https://github.com/acme/app/pull/9", @base = new { @ref = "release" } } }));

        var found = await Client(h).FindOpenPullRequestFromAsync("xrmverse/checks", default);

        found.Should().Be((new Uri("https://github.com/acme/app/pull/9"), "release"));
        h.Requests.Single().Query.Should().Contain("state=open").And.Contain("head=acme%3Axrmverse%2Fchecks").And.NotContain("base=");
        var none = new Scripted().On("GET", Repo + "pulls", HttpStatusCode.OK, Array.Empty<object>());
        (await Client(none).FindOpenPullRequestFromAsync("xrmverse/checks", default)).Should().BeNull();
    }
}
