using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Xrmd.Admin.Git.Hosts;

/// <summary>
/// <see cref="IGitHostClient"/> over the GitLab REST API v4 (branches, repository tree and files, commits with actions, merge requests, protected
/// branches). <c>https://gitlab.com/{group}/{project}</c> uses <c>https://gitlab.com/api/v4</c>; a self-managed server uses its own host. No git
/// binary, no git library; the credential is a token sent as <c>PRIVATE-TOKEN</c>. No member calls the merge endpoint.
/// <para>
/// GitLab has no expected-parent guard on <c>POST repository/commits</c>: <see cref="CommitAsync"/> reads the branch head first
/// (<see cref="GitHostConflictException"/> on a mismatch) and, after the commit, checks that its parent is the expected sha. A foreign push that
/// raced in between surfaces as <see cref="GitHostForeignPushException"/> (the commit exists). Known issue; it stays.
/// </para>
/// </summary>
public sealed class GitLabClient : IGitHostClient
{
    private const int PageSize = 100;
    private const int MaxPages = 1000;

    private readonly HttpClient _http;
    private readonly IGitCredentialSource _credentials;
    private readonly Uri _projectBase;

    public GitLabClient(HttpClient http, Uri remote, IGitCredentialSource credentials)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(credentials);
        _http = http;
        _credentials = credentials;
        var segments = remote.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToList();
        if (segments.Count > 0 && segments[^1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)) segments[^1] = segments[^1][..^4];
        var dash = segments.IndexOf("-");
        if (dash >= 0) segments = segments[..dash];
        if (segments.Count < 2 || segments.Any(s => s.Length == 0))
            throw new ArgumentException("The GitLab remote must look like https://gitlab.com/{group}/{project}.", nameof(remote));
        var projectId = Uri.EscapeDataString(string.Join('/', segments));
        _projectBase = new Uri($"https://{remote.Authority}/api/v4/projects/{projectId}/");
    }

    public async Task<string?> BranchHeadAsync(string branch, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"repository/branches/{Enc(branch)}", null, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            await RequireProjectAsync(ct).ConfigureAwait(false);
            return null;
        }
        ThrowIfFailed(response, "GitLab branch lookup");
        var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        return json.TryGetProperty("commit", out var commit) && commit.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 } sha
            ? sha
            : throw new GitHostUnavailableException("GitLab branch lookup: the answer is not usable.");
    }

    public async Task<IReadOnlyDictionary<string, string>> TreeAsync(string commitSha, string pathPrefix, CancellationToken ct)
    {
        var prefix = (pathPrefix ?? "").Trim('/');
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var page = 1;
        for (var n = 0; n < MaxPages; n++)
        {
            var url = $"repository/tree?recursive=true&per_page={PageSize}&page={page}&ref={Uri.EscapeDataString(commitSha)}"
                + (prefix.Length > 0 ? "&path=" + Uri.EscapeDataString(prefix) : "");
            using var response = await SendAsync(HttpMethod.Get, url, null, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound && prefix.Length > 0)
            {
                // older GitLab versions answer 404 for a folder that does not exist yet
                await RequireProjectAsync(ct).ConfigureAwait(false);
                return result;
            }
            ThrowIfFailed(response, "GitLab tree listing");
            var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
            if (json.ValueKind != JsonValueKind.Array) throw new GitHostUnavailableException("GitLab tree listing: the answer is not usable.");
            foreach (var entry in json.EnumerateArray())
            {
                if (!entry.TryGetProperty("type", out var type) || type.GetString() != "blob") continue;
                var path = entry.TryGetProperty("path", out var p) ? p.GetString() : null;
                var id = entry.TryGetProperty("id", out var i) ? i.GetString() : null;
                if (path is null || id is null) continue;
                if (prefix.Length > 0 && path != prefix && !path.StartsWith(prefix + "/", StringComparison.Ordinal)) continue;
                result[path] = id;
            }
            var next = response.Headers.TryGetValues("X-Next-Page", out var values) ? values.FirstOrDefault() : null;
            if (string.IsNullOrWhiteSpace(next) || !int.TryParse(next, out var nextPage) || nextPage <= page) return result;
            page = nextPage;
        }
        throw new GitHostUnavailableException("GitLab tree listing: the repository tree has too many pages.");
    }

    public async Task<byte[]> ReadFileAsync(string commitSha, string path, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"repository/files/{Enc(path)}/raw?ref={Uri.EscapeDataString(commitSha)}&lfs=false", null, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new GitHostConflictException("GitLab file read: the path does not exist at that commit (404).");
        ThrowIfFailed(response, "GitLab file read");
        try
        {
            return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            throw new GitHostUnavailableException("GitLab file read: the connection failed.");
        }
    }

    public async Task CreateBranchAsync(string branch, string fromSha, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "repository/branches", new JsonObject { ["branch"] = branch, ["ref"] = fromSha }, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.BadRequest && await GitHostHttp.BodyContainsAsync(response, "already exists", ct).ConfigureAwait(false))
            throw new GitHostConflictException("GitLab branch creation: the branch exists already (400).");
        ThrowIfFailed(response, "GitLab branch creation", notFoundIsAuth: true);
    }

    public async Task<string> CommitAsync(GitCommitRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Changes.Count == 0) throw new ArgumentException("A commit needs at least one change.", nameof(request));

        var head = await BranchHeadAsync(request.Branch, ct).ConfigureAwait(false)
            ?? throw new GitHostConflictException("GitLab commit: the branch does not exist.");
        if (!string.Equals(head, request.ExpectedParentSha, StringComparison.OrdinalIgnoreCase))
            throw new GitHostConflictException("GitLab commit: the branch head is not the expected parent.");

        var actions = new JsonArray();
        foreach (var change in request.Changes)
        {
            var action = new JsonObject
            {
                ["action"] = change.Kind switch { GitChangeKind.Add => "create", GitChangeKind.Update => "update", _ => "delete" },
                ["file_path"] = change.Path,
            };
            if (change.Kind != GitChangeKind.Delete)
            {
                var content = change.Content ?? throw new ArgumentException("An add or update change needs content.", nameof(request));
                action["content"] = Convert.ToBase64String(content);
                action["encoding"] = "base64";
            }
            actions.Add(action);
        }

        using var response = await SendAsync(HttpMethod.Post, "repository/commits", new JsonObject
        {
            ["branch"] = request.Branch,
            ["commit_message"] = request.Message,
            ["author_name"] = request.AuthorName,
            ["author_email"] = request.AuthorEmail,
            ["actions"] = actions,
        }, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "GitLab commit creation", notFoundIsAuth: true);
        var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        var sha = json.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
        if (string.IsNullOrEmpty(sha)) throw new GitHostUnavailableException("GitLab commit creation: the answer is not usable.");

        var parents = await ParentsAsync(json, sha, ct).ConfigureAwait(false);
        if (parents.Count != 1 || !string.Equals(parents[0], request.ExpectedParentSha, StringComparison.OrdinalIgnoreCase))
            throw new GitHostForeignPushException("GitLab commit: a foreign push raced in; the new commit is not on the expected parent.", sha);
        return sha;
    }

    public async Task<Uri> OpenPullRequestAsync(string sourceBranch, string targetBranch, string title, string body, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "merge_requests", new JsonObject
        {
            ["source_branch"] = sourceBranch,
            ["target_branch"] = targetBranch,
            ["title"] = title,
            ["description"] = body,
            ["squash"] = true,
        }, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "GitLab merge request creation", notFoundIsAuth: true);
        var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (json.TryGetProperty("web_url", out var url) && Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri)) return uri;
        throw new GitHostUnavailableException("GitLab merge request creation: the answer is not usable.");
    }

    public async Task<bool?> IsProtectedAsync(string branch, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"protected_branches/{Enc(branch)}", null, ct).ConfigureAwait(false);
        var viaNotFound = response.StatusCode == HttpStatusCode.NotFound;
        switch (response.StatusCode)
        {
            case HttpStatusCode.OK:
                return true;
            case HttpStatusCode.NotFound:
                await RequireProjectAsync(ct).ConfigureAwait(false);
                break; // protected_branches/{name} matches names and patterns exactly: a wildcard rule (release/*) answers 404, the branch flag accounts for it
            case HttpStatusCode.Forbidden:
                break; // below Maintainer the protected_branches API is closed: the branch itself still tells
            default:
                ThrowIfFailed(response, "GitLab protected branch lookup");
                return null;
        }
        using var fallback = await SendAsync(HttpMethod.Get, $"repository/branches/{Enc(branch)}", null, ct).ConfigureAwait(false);
        if (fallback.StatusCode == HttpStatusCode.NotFound)
        {
            if (viaNotFound) return false;
            throw new GitHostConflictException("GitLab branch lookup: the branch does not exist (404).");
        }
        ThrowIfFailed(fallback, "GitLab branch lookup");
        var json = await ReadJsonAsync(fallback, ct).ConfigureAwait(false);
        return json.TryGetProperty("protected", out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False ? p.GetBoolean() : null;
    }

    /// <summary>GitLab has no API that lists the checks required for a merge (a pipeline that must succeed is a project setting): it cannot tell.</summary>
    public Task<IReadOnlyList<string>?> RequiredChecksAsync(string branch, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>?>(null);

    public async Task<Uri?> FindOpenPullRequestAsync(string sourceBranch, string targetBranch, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get,
            $"merge_requests?state=opened&source_branch={Uri.EscapeDataString(sourceBranch)}&target_branch={Uri.EscapeDataString(targetBranch)}&per_page=1", null, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "GitLab merge request lookup", notFoundIsAuth: true);
        var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (json.ValueKind != JsonValueKind.Array) throw new GitHostUnavailableException("GitLab merge request lookup: the answer is not usable.");
        foreach (var mr in json.EnumerateArray())
            if (mr.TryGetProperty("web_url", out var url) && Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri)) return uri;
        return null;
    }

    public async Task<(Uri Url, string TargetBranch)?> FindOpenPullRequestFromAsync(string sourceBranch, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get,
            $"merge_requests?state=opened&source_branch={Uri.EscapeDataString(sourceBranch)}&per_page=1", null, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "GitLab merge request lookup", notFoundIsAuth: true);
        var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (json.ValueKind != JsonValueKind.Array) throw new GitHostUnavailableException("GitLab merge request lookup: the answer is not usable.");
        foreach (var mr in json.EnumerateArray())
            if (mr.TryGetProperty("web_url", out var url) && Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri)
                && mr.TryGetProperty("target_branch", out var target) && target.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(target.GetString()))
                return (uri, target.GetString()!);
        return null;
    }

    private async Task<IReadOnlyList<string>> ParentsAsync(JsonElement commit, string sha, CancellationToken ct)
    {
        if (!commit.TryGetProperty("parent_ids", out var parents) || parents.ValueKind != JsonValueKind.Array)
        {
            using var response = await SendAsync(HttpMethod.Get, $"repository/commits/{Uri.EscapeDataString(sha)}", null, ct).ConfigureAwait(false);
            ThrowIfFailed(response, "GitLab commit lookup");
            var fetched = await ReadJsonAsync(response, ct).ConfigureAwait(false);
            if (!fetched.TryGetProperty("parent_ids", out parents) || parents.ValueKind != JsonValueKind.Array)
                throw new GitHostUnavailableException("GitLab commit lookup: the answer is not usable.");
        }
        return parents.EnumerateArray().Select(p => p.GetString() ?? "").ToList();
    }

    private async Task RequireProjectAsync(CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, "", null, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "GitLab project lookup", notFoundIsAuth: true);
    }

    /// <summary>One URL path segment: everything escaped, slashes included (GitLab takes branch names and file paths as one encoded segment).</summary>
    private static string Enc(string value) => Uri.EscapeDataString(value.Trim('/'));

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string relative, JsonNode? body, CancellationToken ct)
    {
        var credential = await _credentials.GetAsync(ct).ConfigureAwait(false);
        if (credential.Kind != GitCredentialKinds.Token || string.IsNullOrEmpty(credential.Token))
            throw new GitHostAuthException("GitLab needs a token credential.");
        using var request = new HttpRequestMessage(method, relative.Length == 0 ? new Uri(_projectBase.AbsoluteUri.TrimEnd('/')) : new Uri(_projectBase, relative));
        request.Headers.TryAddWithoutValidation("PRIVATE-TOKEN", credential.Token);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.ParseAdd("xrmverse");
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return await GitHostHttp.SendAsync(_http, request, "GitLab", ct).ConfigureAwait(false);
    }

    private static Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct) => GitHostHttp.ReadJsonAsync(response, "GitLab", ct);

    private static void ThrowIfFailed(HttpResponseMessage response, string what, bool notFoundIsAuth = false) =>
        GitHostHttp.ThrowIfFailed(response, what, notFoundIsAuth);
}
