using System.Text.Json;

namespace Xrmd.Admin.Git.Hosts;

/// <summary>The credential of a binding in the clear: a token, or a GitHub App (app id, installation id, private key PEM). Never logged.</summary>
public sealed class GitHostCredential
{
    private GitHostCredential() { }

    public string Kind { get; private init; } = GitCredentialKinds.Token;
    public string? Token { get; private init; }
    public string? AppId { get; private init; }
    public string? InstallationId { get; private init; }
    public string? PrivateKeyPem { get; private init; }

    public static GitHostCredential ForToken(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        return new GitHostCredential { Kind = GitCredentialKinds.Token, Token = token };
    }

    public static GitHostCredential ForGitHubApp(string appId, string installationId, string privateKeyPem)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appId);
        ArgumentException.ThrowIfNullOrWhiteSpace(installationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(privateKeyPem);
        return new GitHostCredential { Kind = GitCredentialKinds.GitHubApp, AppId = appId, InstallationId = installationId, PrivateKeyPem = privateKeyPem };
    }

    /// <summary>
    /// Parses the plaintext as <c>GitEndpoints</c> stores it: the token itself for kind <c>token</c>, <c>{appId, installationId, privateKey}</c> JSON for
    /// <c>githubApp</c>. A failure message never echoes the plaintext.
    /// </summary>
    /// <exception cref="GitHostAuthException">The plaintext does not have the shape of its kind.</exception>
    public static GitHostCredential FromPlaintext(string kind, string plaintext)
    {
        if (kind == GitCredentialKinds.Token)
            return string.IsNullOrWhiteSpace(plaintext) ? throw new GitHostAuthException("The stored credential is empty.") : ForToken(plaintext.Trim());
        if (kind != GitCredentialKinds.GitHubApp) throw new GitHostAuthException("The stored credential has an unknown kind.");
        try
        {
            using var doc = JsonDocument.Parse(plaintext);
            var root = doc.RootElement;
            string? Text(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            return ForGitHubApp(Text("appId")!, Text("installationId")!, Text("privateKey")!);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new GitHostAuthException("The stored GitHub App credential is malformed.");
        }
    }
}

/// <summary>Yields the credential of one binding when a client needs it (the clear value is produced by the caller, never by the client).</summary>
public interface IGitCredentialSource
{
    Task<GitHostCredential> GetAsync(CancellationToken ct);
}

/// <summary>An <see cref="IGitCredentialSource"/> over a fixed credential.</summary>
public sealed class StaticGitCredentialSource(GitHostCredential credential) : IGitCredentialSource
{
    public Task<GitHostCredential> GetAsync(CancellationToken ct) => Task.FromResult(credential);
}
