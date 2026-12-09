using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Xrmd.Admin.Git.Hosts;

/// <summary>
/// <see cref="IGitHostClient"/> over the GitHub REST API (refs, trees, blobs, commits, pull requests). No git binary, no git library.
/// <c>https://github.com/{owner}/{repo}</c> uses <c>https://api.github.com</c>; another host is taken as GitHub Enterprise Server
/// (<c>https://{host}/api/v3</c>). Messages carry the status code and a fixed text only, never a header, token or response body. No member
/// calls a merge endpoint.
/// </summary>
public sealed class GitHubClient : IGitHostClient
{
    private readonly HttpClient _http;
    private readonly IGitCredentialSource _credentials;
    private readonly GitHubAppTokens _appTokens;
    private readonly Uri _repoBase;
    private readonly Uri _repoUri;
    private readonly string _owner;

    public GitHubClient(HttpClient http, Uri remote, IGitCredentialSource credentials, TimeProvider? time = null)
        : this(http, remote, credentials, null, time)
    {
    }

    /// <summary>Uses the given installation-token cache (shared by the clients of one binding) instead of a private one.</summary>
    public GitHubClient(HttpClient http, Uri remote, IGitCredentialSource credentials, GitHubAppTokens? appTokens, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(credentials);
        _http = http;
        _credentials = credentials;
        var segments = remote.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 2) throw new ArgumentException("The GitHub remote must look like https://github.com/{owner}/{repo}.", nameof(remote));
        var owner = segments[0];
        _owner = owner;
        var repo = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? segments[1][..^4] : segments[1];
        if (owner.Length == 0 || repo.Length == 0) throw new ArgumentException("The GitHub remote must look like https://github.com/{owner}/{repo}.", nameof(remote));
        var api = ApiBase(remote);
        _appTokens = appTokens ?? new GitHubAppTokens(http, api, time);
        _repoUri = new Uri(api, $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}");
        _repoBase = new Uri(_repoUri + "/");
    }

    /// <summary>The REST API base of the remote's host.</summary>
    public static Uri ApiBase(Uri remote) =>
        string.Equals(remote.IdnHost, "github.com", StringComparison.OrdinalIgnoreCase)
            ? new Uri("https://api.github.com/")
            : new Uri($"https://{remote.Authority}/api/v3/");

    public async Task<string?> BranchHeadAsync(string branch, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"git/ref/heads/{Path(branch)}", null, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            await RequireRepositoryAsync(ct).ConfigureAwait(false);
            return null;
        }
        ThrowIfFailed(response, "GitHub branch lookup");
        var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        return Sha(json, "object");
    }

    public async Task<IReadOnlyDictionary<string, string>> TreeAsync(string commitSha, string pathPrefix, CancellationToken ct)
    {
        var treeSha = await TreeOfCommitAsync(commitSha, ct).ConfigureAwait(false);
        using var response = await SendAsync(HttpMethod.Get, $"git/trees/{Uri.EscapeDataString(treeSha)}?recursive=1", null, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "GitHub tree listing");
        var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (json.TryGetProperty("truncated", out var truncated) && truncated.ValueKind == JsonValueKind.True)
            throw new GitHostUnavailableException("GitHub tree listing: the repository tree is too large for the recursive tree API (truncated); it cannot be read completely.");
        var prefix = (pathPrefix ?? "").Trim('/');
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!json.TryGetProperty("tree", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw new GitHostUnavailableException("GitHub tree listing: the answer is not usable.");
        foreach (var entry in entries.EnumerateArray())
        {
            if (!entry.TryGetProperty("type", out var type) || type.GetString() != "blob") continue;
            var path = entry.TryGetProperty("path", out var p) ? p.GetString() : null;
            var sha = entry.TryGetProperty("sha", out var s) ? s.GetString() : null;
            if (path is null || sha is null) continue;
            if (prefix.Length > 0 && path != prefix && !path.StartsWith(prefix + "/", StringComparison.Ordinal)) continue;
            result[path] = sha;
        }
        return result;
    }

    public async Task<byte[]> ReadFileAsync(string commitSha, string path, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"contents/{Path(path)}?ref={Uri.EscapeDataString(commitSha)}", null, ct,
            accept: "application/vnd.github.raw+json").ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new GitHostConflictException("GitHub file read: the path does not exist at that commit (404).");
        ThrowIfFailed(response, "GitHub file read");
        try
        {
            return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            throw new GitHostUnavailableException("GitHub file read: the connection failed.");
        }
    }

    public async Task CreateBranchAsync(string branch, string fromSha, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "git/refs", new JsonObject { ["ref"] = "refs/heads/" + branch, ["sha"] = fromSha }, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "GitHub branch creation", notFoundIsAuth: true,
            unprocessableIsConflict: response.StatusCode == HttpStatusCode.UnprocessableEntity && await GitHostHttp.BodyContainsAsync(response, "already exists", ct).ConfigureAwait(false));
    }

    public async Task<string> CommitAsync(GitCommitRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Changes.Count == 0) throw new ArgumentException("A commit needs at least one change.", nameof(request));

        var head = await BranchHeadAsync(request.Branch, ct).ConfigureAwait(false)
            ?? throw new GitHostConflictException("GitHub commit: the branch does not exist.");
        if (!string.Equals(head, request.ExpectedParentSha, StringComparison.OrdinalIgnoreCase))
            throw new GitHostConflictException("GitHub commit: the branch head is not the expected parent.");
        var baseTree = await TreeOfCommitAsync(head, ct).ConfigureAwait(false);

        var entries = new JsonArray();
        foreach (var change in request.Changes)
        {
            if (change.Kind == GitChangeKind.Delete)
            {
                entries.Add(new JsonObject { ["path"] = change.Path, ["mode"] = "100644", ["type"] = "blob", ["sha"] = null });
                continue;
            }
            var content = change.Content ?? throw new ArgumentException("An add or update change needs content.", nameof(request));
            using var blob = await SendAsync(HttpMethod.Post, "git/blobs",
                new JsonObject { ["content"] = Convert.ToBase64String(content), ["encoding"] = "base64" }, ct).ConfigureAwait(false);
            ThrowIfFailed(blob, "GitHub blob creation");
            var blobSha = Sha(await ReadJsonAsync(blob, ct).ConfigureAwait(false), null);
            entries.Add(new JsonObject { ["path"] = change.Path, ["mode"] = "100644", ["type"] = "blob", ["sha"] = blobSha });
        }

        using var tree = await SendAsync(HttpMethod.Post, "git/trees", new JsonObject { ["base_tree"] = baseTree, ["tree"] = entries }, ct).ConfigureAwait(false);
        ThrowIfFailed(tree, "GitHub tree creation");
        var treeSha = Sha(await ReadJsonAsync(tree, ct).ConfigureAwait(false), null);

        JsonObject Person() => new() { ["name"] = request.AuthorName, ["email"] = request.AuthorEmail };
        using var commit = await SendAsync(HttpMethod.Post, "git/commits", new JsonObject
        {
            ["message"] = request.Message,
            ["tree"] = treeSha,
            ["parents"] = new JsonArray(head),
            ["author"] = Person(),
            ["committer"] = Person(),
        }, ct).ConfigureAwait(false);
        ThrowIfFailed(commit, "GitHub commit creation");
        var commitSha = Sha(await ReadJsonAsync(commit, ct).ConfigureAwait(false), null);

        using var patch = await SendAsync(new HttpMethod("PATCH"), $"git/refs/heads/{Path(request.Branch)}",
            new JsonObject { ["sha"] = commitSha, ["force"] = false }, ct).ConfigureAwait(false);
        ThrowIfFailed(patch, "GitHub branch update", unprocessableIsConflict: true);
        return commitSha;
    }

    public async Task<Uri> OpenPullRequestAsync(string sourceBranch, string targetBranch, string title, string body, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "pulls",
            new JsonObject { ["title"] = title, ["head"] = sourceBranch, ["base"] = targetBranch, ["body"] = body }, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "GitHub pull request creation", notFoundIsAuth: true,
            unprocessableIsConflict: response.StatusCode == HttpStatusCode.UnprocessableEntity && await GitHostHttp.BodyContainsAsync(response, "already exists", ct).ConfigureAwait(false));
        var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (json.TryGetProperty("html_url", out var url) && Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri)) return uri;
        throw new GitHostUnavailableException("GitHub pull request creation: the answer is not usable.");
    }

    public async Task<bool?> IsProtectedAsync(string branch, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"branches/{Path(branch)}", null, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            await RequireRepositoryAsync(ct).ConfigureAwait(false);
            throw new GitHostConflictException("GitHub branch lookup: the branch does not exist (404).");
        }
        ThrowIfFailed(response, "GitHub branch lookup");
        var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        return json.TryGetProperty("protected", out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False ? p.GetBoolean() : null;
    }

    public async Task<IReadOnlyList<string>?> RequiredChecksAsync(string branch, CancellationToken ct)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        using (var response = await SendAsync(HttpMethod.Get, $"branches/{Path(branch)}/protection/required_status_checks", null, ct).ConfigureAwait(false))
        {
            switch (response.StatusCode)
            {
                case HttpStatusCode.NotFound:
                    // GitHub answers 404 "Branch not protected" (or "Required status checks not enabled"): nothing is required by protection. Any other 404
                    // (a token without admin rights on a private repository gets "Not Found") cannot tell.
                    if (!await SaysNotProtectedAsync(response, ct).ConfigureAwait(false)) return null;
                    break;
                case HttpStatusCode.Forbidden:
                    return null; // the credential may not read the protection of the branch
                default:
                    ThrowIfFailed(response, "GitHub required status checks lookup");
                    var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
                    if (json.TryGetProperty("contexts", out var contexts) && contexts.ValueKind == JsonValueKind.Array)
                        foreach (var c in contexts.EnumerateArray()) AddName(names, c);
                    if (json.TryGetProperty("checks", out var checks) && checks.ValueKind == JsonValueKind.Array)
                        foreach (var c in checks.EnumerateArray())
                            if (c.ValueKind == JsonValueKind.Object && c.TryGetProperty("context", out var context)) AddName(names, context);
                    break;
            }
        }

        // Rulesets that apply to the branch can require checks too.
        using (var rules = await SendAsync(HttpMethod.Get, $"rules/branches/{Path(branch)}", null, ct).ConfigureAwait(false))
        {
            if (rules.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden) return [.. names];
            ThrowIfFailed(rules, "GitHub branch rules lookup");
            var json = await ReadJsonAsync(rules, ct).ConfigureAwait(false);
            if (json.ValueKind == JsonValueKind.Array)
                foreach (var rule in json.EnumerateArray())
                {
                    if (!rule.TryGetProperty("type", out var type) || type.GetString() != "required_status_checks"
                        || !rule.TryGetProperty("parameters", out var parameters) || parameters.ValueKind != JsonValueKind.Object
                        || !parameters.TryGetProperty("required_status_checks", out var required) || required.ValueKind != JsonValueKind.Array) continue;
                    foreach (var c in required.EnumerateArray())
                        if (c.ValueKind == JsonValueKind.Object && c.TryGetProperty("context", out var context)) AddName(names, context);
                }
        }
        return [.. names];
    }

    private static async Task<bool> SaysNotProtectedAsync(HttpResponseMessage response, CancellationToken ct) =>
        await GitHostHttp.BodyContainsAsync(response, "not protected", ct).ConfigureAwait(false) || await GitHostHttp.BodyContainsAsync(response, "not enabled", ct).ConfigureAwait(false);

    private static void AddName(SortedSet<string> names, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(value.GetString())) names.Add(value.GetString()!);
    }

    public async Task<Uri?> FindOpenPullRequestAsync(string sourceBranch, string targetBranch, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get,
            $"pulls?state=open&head={Uri.EscapeDataString(_owner + ":" + sourceBranch)}&base={Uri.EscapeDataString(targetBranch)}&per_page=1", null, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "GitHub pull request lookup", notFoundIsAuth: true);
        var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (json.ValueKind != JsonValueKind.Array) throw new GitHostUnavailableException("GitHub pull request lookup: the answer is not usable.");
        foreach (var pr in json.EnumerateArray())
            if (pr.TryGetProperty("html_url", out var url) && Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri)) return uri;
        return null;
    }

    public async Task<(Uri Url, string TargetBranch)?> FindOpenPullRequestFromAsync(string sourceBranch, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get,
            $"pulls?state=open&head={Uri.EscapeDataString(_owner + ":" + sourceBranch)}&per_page=1", null, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "GitHub pull request lookup", notFoundIsAuth: true);
        var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (json.ValueKind != JsonValueKind.Array) throw new GitHostUnavailableException("GitHub pull request lookup: the answer is not usable.");
        foreach (var pr in json.EnumerateArray())
            if (pr.TryGetProperty("html_url", out var url) && Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri)
                && pr.TryGetProperty("base", out var target) && target.ValueKind == JsonValueKind.Object
                && target.TryGetProperty("ref", out var name) && name.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(name.GetString()))
                return (uri, name.GetString()!);
        return null;
    }

    private async Task<string> TreeOfCommitAsync(string commitSha, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"git/commits/{Uri.EscapeDataString(commitSha)}", null, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new GitHostConflictException("GitHub commit lookup: the commit does not exist (404).");
        ThrowIfFailed(response, "GitHub commit lookup");
        return Sha(await ReadJsonAsync(response, ct).ConfigureAwait(false), "tree");
    }

    private static string Sha(JsonElement json, string? member)
    {
        var element = json;
        if (member is not null && !json.TryGetProperty(member, out element)) throw new GitHostUnavailableException("GitHub answer is not usable.");
        if (element.TryGetProperty("sha", out var sha) && sha.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(sha.GetString())) return sha.GetString()!;
        throw new GitHostUnavailableException("GitHub answer is not usable.");
    }

    /// <summary>A repository path or branch name as URL path: each segment escaped, slashes kept.</summary>
    private static string Path(string value) => string.Join('/', value.Trim('/').Split('/').Select(Uri.EscapeDataString));

    /// <summary>404 on the repository itself (also what GitHub answers when the token cannot see it) is an auth/configuration error, not a missing branch.</summary>
    private async Task RequireRepositoryAsync(CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, "", null, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "GitHub repository lookup", notFoundIsAuth: true);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string relative, JsonNode? body, CancellationToken ct, string? accept = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            var credential = await _credentials.GetAsync(ct).ConfigureAwait(false);
            var isApp = credential.Kind == GitCredentialKinds.GitHubApp;
            var token = isApp
                ? await _appTokens.GetAsync(credential.AppId!, credential.InstallationId!, credential.PrivateKeyPem!, ct).ConfigureAwait(false)
                : credential.Token ?? throw new GitHostAuthException("The credential has no token.");
            using var request = new HttpRequestMessage(method, relative.Length == 0 ? _repoUri : new Uri(_repoBase, relative));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            AddCommonHeaders(request);
            if (accept is not null)
            {
                request.Headers.Accept.Clear();
                request.Headers.Accept.ParseAdd(accept);
            }
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            var response = await SendAsync(_http, request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized && isApp && attempt == 0)
            {
                // a revoked or expired cached installation token: drop it and retry once with a fresh one
                response.Dispose();
                await _appTokens.EvictAsync(credential.AppId!, credential.InstallationId!, credential.PrivateKeyPem!, ct).ConfigureAwait(false);
                continue;
            }
            return response;
        }
    }

    internal static void AddCommonHeaders(HttpRequestMessage request)
    {
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.UserAgent.ParseAdd("xrmverse");
    }

    internal static Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct) =>
        GitHostHttp.SendAsync(http, request, "GitHub", ct);

    internal static Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct) =>
        GitHostHttp.ReadJsonAsync(response, "GitHub", ct);

    internal static void ThrowIfFailed(HttpResponseMessage response, string what, bool notFoundIsAuth = false, bool unprocessableIsConflict = false) =>
        GitHostHttp.ThrowIfFailed(response, what, notFoundIsAuth, unprocessableIsConflict);
}
