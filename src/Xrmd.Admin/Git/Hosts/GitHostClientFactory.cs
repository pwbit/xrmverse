using System.Collections.Concurrent;

namespace Xrmd.Admin.Git.Hosts;

/// <summary>
/// Builds the <see cref="IGitHostClient"/> of a binding. Every <see cref="Create"/> returns a thin client that uses the credential source of that
/// call, so concurrent callers of one binding never share mutable credential state. Only the GitHub App installation-token cache is kept per
/// (solution id, host, remote) and shared by those clients; it is keyed by app, installation and a SHA-256 fingerprint of the private key, so an
/// old key never serves an old token. A <c>githubApp</c> credential is only valid for host <c>github</c> (checked when the client asks for the
/// credential, since the source is asynchronous): <see cref="GitHostAuthException"/> otherwise.
/// </summary>
public sealed class GitHostClientFactory(HttpClient http, TimeProvider? time = null)
{
    private readonly ConcurrentDictionary<string, GitHubAppTokens> _tokens = new(StringComparer.Ordinal);

    public IGitHostClient Create(GitBinding binding, IGitCredentialSource credential)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(credential);
        var source = new HostCheckedSource(binding.Host, credential);
        switch (binding.Host)
        {
            case GitHosts.GitHub:
                var key = $"{binding.SolutionId:N}|{binding.Host}|{binding.Remote.AbsoluteUri}";
                var tokens = _tokens.GetOrAdd(key, _ => new GitHubAppTokens(http, GitHubClient.ApiBase(binding.Remote), time));
                return new GitHubClient(http, binding.Remote, source, tokens, time);
            case GitHosts.GitLab:
                return new GitLabClient(http, binding.Remote, source);
            case GitHosts.AzureDevOps:
                return new AzureDevOpsClient(http, binding.Remote, source);
            default:
                throw new ArgumentException($"The host '{binding.Host}' is not supported.", nameof(binding));
        }
    }

    private sealed class HostCheckedSource(string host, IGitCredentialSource inner) : IGitCredentialSource
    {
        public async Task<GitHostCredential> GetAsync(CancellationToken ct)
        {
            var credential = await inner.GetAsync(ct).ConfigureAwait(false);
            if (credential.Kind == GitCredentialKinds.GitHubApp && host != GitHosts.GitHub)
                throw new GitHostAuthException($"A GitHub App credential can only be used with a github host, not '{host}'; use a token.");
            return credential;
        }
    }
}
