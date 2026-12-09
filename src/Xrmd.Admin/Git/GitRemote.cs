using Xrmd.Core.Errors;

namespace Xrmd.Admin.Git;

/// <summary>The hosts a solution can be bound to (<c>meta.git_binding.host</c>).</summary>
public static class GitHosts
{
    public const string GitHub = "github";
    public const string AzureDevOps = "azuredevops";
    public const string GitLab = "gitlab";

    public static readonly IReadOnlyList<string> All = [GitHub, AzureDevOps, GitLab];
}

/// <summary>The remote URL of a Git binding and the host it implies (plan X.17a, Global Constraints).</summary>
public static class GitRemote
{
    /// <summary>
    /// Validates <paramref name="url"/> (absolute <c>https://</c>, no user information, query or fragment) and returns it with the host kind:
    /// <c>github.com</c> is <c>github</c>, <c>dev.azure.com</c> and <c>*.visualstudio.com</c> are <c>azuredevops</c>, <c>gitlab.com</c> is
    /// <c>gitlab</c>; any other server needs <paramref name="host"/> (<c>github|azuredevops|gitlab</c>, as a self-hosted server is
    /// told). A <paramref name="host"/> that contradicts a known server is refused.
    /// </summary>
    /// <exception cref="XrmdFaultException">The URL is not an https remote, or its host kind cannot be determined.</exception>
    public static (Uri Remote, string Host) Parse(string url, string? host)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            throw XrmdFaultException.InvalidArgument("The remote must be an absolute https:// URL.");
        if (uri.Scheme != Uri.UriSchemeHttps)
            throw XrmdFaultException.InvalidArgument("The remote must use https://; other schemes are not accepted.");
        if (uri.UserInfo.Length > 0)
            throw XrmdFaultException.InvalidArgument("The remote URL must not contain user information; the credential is given separately.");
        if (uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw XrmdFaultException.InvalidArgument("The remote URL must not contain a query or a fragment.");

        string? requested = null;
        if (!string.IsNullOrWhiteSpace(host))
        {
            requested = GitHosts.All.FirstOrDefault(h => string.Equals(h, host.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw XrmdFaultException.InvalidArgument($"The host '{host}' is not one of: {string.Join(", ", GitHosts.All)}.");
        }

        var name = uri.IdnHost.ToLowerInvariant();
        var detected = name switch
        {
            "github.com" => GitHosts.GitHub,
            "dev.azure.com" => GitHosts.AzureDevOps,
            "gitlab.com" => GitHosts.GitLab,
            _ when name.EndsWith(".visualstudio.com", StringComparison.Ordinal) => GitHosts.AzureDevOps,
            _ => null,
        };
        if (detected is null)
            return requested is null
                ? throw XrmdFaultException.InvalidArgument($"The server '{name}' is not a known host: give --host {string.Join("|", GitHosts.All)}.")
                : (uri, requested);
        if (requested is not null && requested != detected)
            throw XrmdFaultException.InvalidArgument($"The server '{name}' is a {detected} server; the host '{requested}' does not match.");
        return (uri, detected);
    }
}
