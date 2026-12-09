using System.Net;
using FluentAssertions;
using Xrmd.Admin.Git;
using Xrmd.Admin.Git.Hosts;

namespace Xrmd.Integration.Tests.Git;

/// <summary>Plan X.17b, task 3: <see cref="GitHostClientFactory"/>.</summary>
public sealed class GitHostClientFactoryTests
{
    private static GitBinding Binding(string host, string remote, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), "Sol", new Uri(remote), host, "main", "src/Sol", DateTime.UtcNow, Guid.NewGuid());

    private static StaticGitCredentialSource Token(string t = "t") => new(GitHostCredential.ForToken(t));
    private static StaticGitCredentialSource App() => new(GitHostCredential.ForGitHubApp("1", "2", "pem"));

    [Theory]
    [InlineData(GitHosts.GitHub, "https://github.com/a/b", typeof(GitHubClient))]
    [InlineData(GitHosts.GitLab, "https://gitlab.com/a/b", typeof(GitLabClient))]
    [InlineData(GitHosts.AzureDevOps, "https://dev.azure.com/o/p/_git/r", typeof(AzureDevOpsClient))]
    public void Creates_the_client_of_the_host(string host, string remote, Type type) =>
        new GitHostClientFactory(new HttpClient()).Create(Binding(host, remote), Token()).Should().BeOfType(type);

    [Fact]
    public void Each_create_returns_its_own_client()
    {
        var f = new GitHostClientFactory(new HttpClient());
        var b = Binding(GitHosts.GitHub, "https://github.com/a/b");
        f.Create(b, Token()).Should().NotBeSameAs(f.Create(b, Token()));
    }

    [Theory]
    [InlineData(GitHosts.GitLab, "https://gitlab.com/a/b")]
    [InlineData(GitHosts.AzureDevOps, "https://dev.azure.com/o/p/_git/r")]
    public async Task GitHub_app_credential_is_refused_for_other_hosts_with_a_clear_message(string host, string remote)
    {
        var client = new GitHostClientFactory(new HttpClient(new ScriptedHandler())).Create(Binding(host, remote), App());
        var ex = await FluentActions.Awaiting(() => client.BranchHeadAsync("main", default)).Should().ThrowAsync<GitHostAuthException>();
        ex.Which.Message.Should().Contain("GitHub App credential can only be used with a github host");
    }

    [Fact]
    public async Task A_changed_credential_is_used_by_the_next_client()
    {
        var h = new ScriptedHandler().On("GET", "/api/v4/projects/a/b/repository/branches/main", HttpStatusCode.OK, new { commit = new { id = "x" } });
        var f = new GitHostClientFactory(new HttpClient(h));
        var b = Binding(GitHosts.GitLab, "https://gitlab.com/a/b");
        await f.Create(b, Token("one")).BranchHeadAsync("main", default);
        await f.Create(b, Token("two")).BranchHeadAsync("main", default);
        h.Requests.Select(r => r.Headers["PRIVATE-TOKEN"]).Should().Equal("one", "two");
    }

    private sealed class GatedSource(string token, TaskCompletionSource arrived, Task release) : IGitCredentialSource
    {
        public async Task<GitHostCredential> GetAsync(CancellationToken ct)
        {
            arrived.SetResult();
            await release;
            return GitHostCredential.ForToken(token);
        }
    }

    [Fact]
    public async Task Concurrent_creates_on_one_binding_each_use_their_own_credential()
    {
        var h = new ScriptedHandler().On("GET", "/api/v4/projects/a/b/repository/branches/main", HttpStatusCode.OK, new { commit = new { id = "x" } });
        var f = new GitHostClientFactory(new HttpClient(h));
        var b = Binding(GitHosts.GitLab, "https://gitlab.com/a/b");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivedOne = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivedTwo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = f.Create(b, new GatedSource("one", arrivedOne, release.Task));
        var callOne = first.BranchHeadAsync("main", default);
        await arrivedOne.Task; // the first call is in flight and has not read its credential yet
        var callTwo = f.Create(b, new GatedSource("two", arrivedTwo, release.Task)).BranchHeadAsync("main", default);
        await arrivedTwo.Task;
        release.SetResult();
        await Task.WhenAll(callOne, callTwo);
        h.Requests.Select(r => r.Headers["PRIVATE-TOKEN"]).Should().BeEquivalentTo(["one", "two"]);
    }
}
