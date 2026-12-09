using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Xrmd.Admin.Git.Hosts;

/// <summary>
/// <see cref="IGitHostClient"/> over the Azure DevOps Git REST API (api-version 7.1: refs, items, pushes, pull requests, policy configurations).
/// Remotes: <c>https://dev.azure.com/{org}/{project}/_git/{repo}</c>, <c>https://dev.azure.com/{org}/_git/{repo}</c> (project = repository),
/// <c>https://{org}.visualstudio.com/[DefaultCollection/]{project}/_git/{repo}</c>, and Azure DevOps Server
/// <c>https://{host}/{collection}/{project}/_git/{repo}</c>. The token is sent as Basic with an empty user. A pull request is created only, never
/// completed. A refused token is answered with a sign-in page (203); it is mapped to <see cref="GitHostAuthException"/>.
/// </summary>
public sealed class AzureDevOpsClient : IGitHostClient
{
    private const string ApiVersion = "7.1";
    private const string ZeroId = "0000000000000000000000000000000000000000";

    private readonly HttpClient _http;
    private readonly IGitCredentialSource _credentials;
    private readonly Uri _repoUri;
    private readonly Uri _projectApi;
    private readonly string _webBase;

    public AzureDevOpsClient(HttpClient http, Uri remote, IGitCredentialSource credentials)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(credentials);
        _http = http;
        _credentials = credentials;
        var segments = remote.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToList();
        var git = segments.IndexOf("_git");
        const string Shape = "The Azure DevOps remote must look like https://dev.azure.com/{org}/{project}/_git/{repo}.";
        if (git < 0 || git != segments.Count - 2) throw new ArgumentException(Shape, nameof(remote));
        var repo = segments[^1];
        if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) repo = repo[..^4];
        var before = segments[..git];
        var onlyOrg = string.Equals(remote.IdnHost, "dev.azure.com", StringComparison.OrdinalIgnoreCase)
            ? before.Count == 1
            : remote.IdnHost.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase) && before.Count == 0;
        if (onlyOrg) before.Add(repo); // no project in the URL: the project carries the repository's name
        if (before.Count == 0 || repo.Length == 0) throw new ArgumentException(Shape, nameof(remote));
        var prefix = $"https://{remote.Authority}/" + string.Join('/', before.Select(Uri.EscapeDataString));
        _projectApi = new Uri(prefix + "/_apis/");
        _repoUri = new Uri(prefix + "/_apis/git/repositories/" + Uri.EscapeDataString(repo));
        _webBase = prefix + "/_git/" + Uri.EscapeDataString(repo);
    }

    public async Task<string?> BranchHeadAsync(string branch, CancellationToken ct)
    {
        var name = "refs/heads/" + branch.Trim('/');
        using var response = await SendAsync(HttpMethod.Get, _repoUri, $"/refs?filter={Path("heads/" + branch.Trim('/'))}", null, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "Azure DevOps branch lookup", notFoundIsAuth: true);
        var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (!json.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
            throw new GitHostUnavailableException("Azure DevOps branch lookup: the answer is not usable.");
        foreach (var r in values.EnumerateArray())
            if (r.TryGetProperty("name", out var n) && n.GetString() == name && r.TryGetProperty("objectId", out var id) && id.GetString() is { Length: > 0 } sha)
                return sha;
        return null; // the filter is a prefix match: only an exact name counts
    }

    public async Task<IReadOnlyDictionary<string, string>> TreeAsync(string commitSha, string pathPrefix, CancellationToken ct)
    {
        var prefix = (pathPrefix ?? "").Trim('/');
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var query = $"/items?scopePath={Uri.EscapeDataString("/" + prefix)}&recursionLevel=Full&includeContentMetadata=false"
            + $"&versionDescriptor.versionType=commit&versionDescriptor.version={Uri.EscapeDataString(commitSha)}";
        using var response = await SendAsync(HttpMethod.Get, _repoUri, query, null, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound && prefix.Length > 0)
        {
            await RequireRepositoryAsync(ct).ConfigureAwait(false);
            return result; // the folder does not exist at that commit
        }
        ThrowIfFailed(response, "Azure DevOps tree listing", notFoundIsAuth: true);
        var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (!json.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
            throw new GitHostUnavailableException("Azure DevOps tree listing: the answer is not usable.");
        foreach (var item in values.EnumerateArray())
        {
            if (!item.TryGetProperty("gitObjectType", out var type) || type.GetString() != "blob") continue;
            var path = item.TryGetProperty("path", out var p) ? p.GetString()?.TrimStart('/') : null;
            var id = item.TryGetProperty("objectId", out var i) ? i.GetString() : null;
            if (path is null || id is null) continue;
            if (prefix.Length > 0 && path != prefix && !path.StartsWith(prefix + "/", StringComparison.Ordinal)) continue;
            result[path] = id;
        }
        return result;
    }

    public async Task<byte[]> ReadFileAsync(string commitSha, string path, CancellationToken ct)
    {
        var query = $"/items?path={Uri.EscapeDataString("/" + path.Trim('/'))}&$format=octetstream&download=true"
            + $"&versionDescriptor.versionType=commit&versionDescriptor.version={Uri.EscapeDataString(commitSha)}";
        using var response = await SendAsync(HttpMethod.Get, _repoUri, query, null, ct, accept: "application/octet-stream").ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new GitHostConflictException("Azure DevOps file read: the path does not exist at that commit (404).");
        ThrowIfFailed(response, "Azure DevOps file read");
        try
        {
            return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            throw new GitHostUnavailableException("Azure DevOps file read: the connection failed.");
        }
    }

    public async Task CreateBranchAsync(string branch, string fromSha, CancellationToken ct)
    {
        var body = new JsonArray(new JsonObject { ["name"] = "refs/heads/" + branch.Trim('/'), ["oldObjectId"] = ZeroId, ["newObjectId"] = fromSha });
        using var response = await SendAsync(HttpMethod.Post, _repoUri, "/refs", body, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "Azure DevOps branch creation", notFoundIsAuth: true);
        var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (!json.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array || values.GetArrayLength() != 1)
            throw new GitHostUnavailableException("Azure DevOps branch creation: the answer is not usable.");
        var result = values[0];
        if (result.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True) return;
        var status = result.TryGetProperty("updateStatus", out var s) ? s.GetString() : null;
        throw status switch
        {
            "staleOldObjectId" => new GitHostConflictException("Azure DevOps branch creation: the branch exists already."),
            "createBranchPermissionRequired" or "writePermissionRequired" => new GitHostAuthException("Azure DevOps branch creation: the credential may not create branches."),
            _ => new GitHostRequestException("Azure DevOps branch creation: the host refused the request."),
        };
    }

    public async Task<string> CommitAsync(GitCommitRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Changes.Count == 0) throw new ArgumentException("A commit needs at least one change.", nameof(request));

        var head = await BranchHeadAsync(request.Branch, ct).ConfigureAwait(false)
            ?? throw new GitHostConflictException("Azure DevOps commit: the branch does not exist.");
        if (!string.Equals(head, request.ExpectedParentSha, StringComparison.OrdinalIgnoreCase))
            throw new GitHostConflictException("Azure DevOps commit: the branch head is not the expected parent.");

        var changes = new JsonArray();
        foreach (var change in request.Changes)
        {
            var item = new JsonObject { ["path"] = "/" + change.Path.TrimStart('/') };
            if (change.Kind == GitChangeKind.Delete)
            {
                changes.Add(new JsonObject { ["changeType"] = "delete", ["item"] = item });
                continue;
            }
            var content = change.Content ?? throw new ArgumentException("An add or update change needs content.", nameof(request));
            changes.Add(new JsonObject
            {
                ["changeType"] = change.Kind == GitChangeKind.Add ? "add" : "edit",
                ["item"] = item,
                ["newContent"] = new JsonObject { ["content"] = Convert.ToBase64String(content), ["contentType"] = "base64encoded" },
            });
        }
        var when = DateTimeOffset.UtcNow.ToString("o");
        JsonObject Person() => new() { ["name"] = request.AuthorName, ["email"] = request.AuthorEmail, ["date"] = when };
        var body = new JsonObject
        {
            // oldObjectId is the expected parent: Azure DevOps refuses the push when the branch moved (never forced)
            ["refUpdates"] = new JsonArray(new JsonObject { ["name"] = "refs/heads/" + request.Branch.Trim('/'), ["oldObjectId"] = request.ExpectedParentSha }),
            ["commits"] = new JsonArray(new JsonObject { ["comment"] = request.Message, ["author"] = Person(), ["committer"] = Person(), ["changes"] = changes }),
        };

        using var response = await SendAsync(HttpMethod.Post, _repoUri, "/pushes", body, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.BadRequest
            && (await GitHostHttp.BodyContainsAsync(response, "already been updated", ct).ConfigureAwait(false)
                || await GitHostHttp.BodyContainsAsync(response, "GitRefStale", ct).ConfigureAwait(false)
                || await GitHostHttp.BodyContainsAsync(response, "TF401028", ct).ConfigureAwait(false)))
            throw new GitHostConflictException("Azure DevOps commit: the branch head is not the expected parent (400).");
        ThrowIfFailed(response, "Azure DevOps push", notFoundIsAuth: true);
        var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        string? sha = null;
        if (json.TryGetProperty("commits", out var commits) && commits.ValueKind == JsonValueKind.Array && commits.GetArrayLength() > 0
            && commits[0].TryGetProperty("commitId", out var cid)) sha = cid.GetString();
        if (string.IsNullOrEmpty(sha)) throw new GitHostUnavailableException("Azure DevOps push: the answer is not usable.");
        return sha;
    }

    public async Task<Uri> OpenPullRequestAsync(string sourceBranch, string targetBranch, string title, string body, CancellationToken ct)
    {
        var description = body.Length > 4000 ? body[..3990] + "\n..." : body; // the host limit
        using var response = await SendAsync(HttpMethod.Post, _repoUri, "/pullrequests", new JsonObject
        {
            ["sourceRefName"] = "refs/heads/" + sourceBranch.Trim('/'),
            ["targetRefName"] = "refs/heads/" + targetBranch.Trim('/'),
            ["title"] = title,
            ["description"] = description,
        }, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "Azure DevOps pull request creation", notFoundIsAuth: true);
        var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (json.TryGetProperty("pullRequestId", out var id) && id.TryGetInt32(out var n))
            return new Uri($"{_webBase}/pullrequest/{n}");
        throw new GitHostUnavailableException("Azure DevOps pull request creation: the answer is not usable.");
    }

    public async Task<bool?> IsProtectedAsync(string branch, CancellationToken ct)
    {
        var name = "refs/heads/" + branch.Trim('/');
        using var repoResponse = await SendAsync(HttpMethod.Get, _repoUri, "", null, ct).ConfigureAwait(false);
        ThrowIfFailed(repoResponse, "Azure DevOps repository lookup", notFoundIsAuth: true);
        var repo = await ReadJsonAsync(repoResponse, ct).ConfigureAwait(false);
        var repoId = repo.TryGetProperty("id", out var rid) ? rid.GetString() : null;
        var defaultBranch = repo.TryGetProperty("defaultBranch", out var db) ? db.GetString() : null;
        if (repoId is null) return null;

        string? token = null;
        for (var page = 0; page < 100; page++)
        {
            var query = "policy/configurations" + (token is null ? "" : "?continuationToken=" + Uri.EscapeDataString(token));
            using var response = await SendAsync(HttpMethod.Get, _projectApi, query, null, ct, relativeIsPath: true).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Forbidden) return null; // the credential may not read policies: the host cannot tell
            ThrowIfFailed(response, "Azure DevOps policy lookup", notFoundIsAuth: true);
            var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
            if (!json.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
                throw new GitHostUnavailableException("Azure DevOps policy lookup: the answer is not usable.");
            foreach (var policy in values.EnumerateArray())
                if (Blocks(policy, repoId, name, defaultBranch)) return true;
            token = response.Headers.TryGetValues("x-ms-continuationtoken", out var t) ? t.FirstOrDefault() : null;
            if (string.IsNullOrEmpty(token)) return false;
        }
        throw new GitHostUnavailableException("Azure DevOps policy lookup: too many pages.");
    }

    /// <summary>The policy type of build validation.</summary>
    private const string BuildPolicyType = "0609b952-1397-4640-95ec-e00a01b2c241";

    public async Task<IReadOnlyList<string>?> RequiredChecksAsync(string branch, CancellationToken ct)
    {
        var name = "refs/heads/" + branch.Trim('/');
        using var repoResponse = await SendAsync(HttpMethod.Get, _repoUri, "", null, ct).ConfigureAwait(false);
        ThrowIfFailed(repoResponse, "Azure DevOps repository lookup", notFoundIsAuth: true);
        var repo = await ReadJsonAsync(repoResponse, ct).ConfigureAwait(false);
        var repoId = repo.TryGetProperty("id", out var rid) ? rid.GetString() : null;
        var defaultBranch = repo.TryGetProperty("defaultBranch", out var db) ? db.GetString() : null;
        if (repoId is null) return null;

        var names = new SortedSet<string>(StringComparer.Ordinal);
        string? token = null;
        for (var page = 0; page < 100; page++)
        {
            var query = "policy/configurations" + (token is null ? "" : "?continuationToken=" + Uri.EscapeDataString(token));
            using var response = await SendAsync(HttpMethod.Get, _projectApi, query, null, ct, relativeIsPath: true).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Forbidden) return null;
            ThrowIfFailed(response, "Azure DevOps policy lookup", notFoundIsAuth: true);
            var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
            if (!json.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
                throw new GitHostUnavailableException("Azure DevOps policy lookup: the answer is not usable.");
            foreach (var policy in values.EnumerateArray())
            {
                if (!policy.TryGetProperty("type", out var type) || !type.TryGetProperty("id", out var typeId)
                    || !string.Equals(typeId.GetString(), BuildPolicyType, StringComparison.OrdinalIgnoreCase)) continue;
                if (!Blocks(policy, repoId, name, defaultBranch)) continue;
                var display = policy.TryGetProperty("settings", out var settings) && settings.TryGetProperty("displayName", out var d) && d.ValueKind == JsonValueKind.String
                    ? d.GetString() : null;
                if (!string.IsNullOrEmpty(display)) names.Add(display);
            }
            token = response.Headers.TryGetValues("x-ms-continuationtoken", out var t) ? t.FirstOrDefault() : null;
            if (string.IsNullOrEmpty(token)) return [.. names];
        }
        throw new GitHostUnavailableException("Azure DevOps policy lookup: too many pages.");
    }

    public async Task<Uri?> FindOpenPullRequestAsync(string sourceBranch, string targetBranch, CancellationToken ct)
    {
        var query = "/pullrequests?searchCriteria.status=active"
                    + "&searchCriteria.sourceRefName=" + Uri.EscapeDataString("refs/heads/" + sourceBranch.Trim('/'))
                    + "&searchCriteria.targetRefName=" + Uri.EscapeDataString("refs/heads/" + targetBranch.Trim('/')) + "&$top=1";
        using var response = await SendAsync(HttpMethod.Get, _repoUri, query, null, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "Azure DevOps pull request lookup", notFoundIsAuth: true);
        var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (!json.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
            throw new GitHostUnavailableException("Azure DevOps pull request lookup: the answer is not usable.");
        foreach (var pr in values.EnumerateArray())
            if (pr.TryGetProperty("pullRequestId", out var id) && id.TryGetInt32(out var n)) return new Uri($"{_webBase}/pullrequest/{n}");
        return null;
    }

    public async Task<(Uri Url, string TargetBranch)?> FindOpenPullRequestFromAsync(string sourceBranch, CancellationToken ct)
    {
        var query = "/pullrequests?searchCriteria.status=active"
                    + "&searchCriteria.sourceRefName=" + Uri.EscapeDataString("refs/heads/" + sourceBranch.Trim('/')) + "&$top=1";
        using var response = await SendAsync(HttpMethod.Get, _repoUri, query, null, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "Azure DevOps pull request lookup", notFoundIsAuth: true);
        var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (!json.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
            throw new GitHostUnavailableException("Azure DevOps pull request lookup: the answer is not usable.");
        foreach (var pr in values.EnumerateArray())
            if (pr.TryGetProperty("pullRequestId", out var id) && id.TryGetInt32(out var n)
                && pr.TryGetProperty("targetRefName", out var target) && target.ValueKind == JsonValueKind.String && target.GetString() is { Length: > 0 } refName)
                return (new Uri($"{_webBase}/pullrequest/{n}"), refName.StartsWith("refs/heads/", StringComparison.Ordinal) ? refName["refs/heads/".Length..] : refName);
        return null;
    }

    /// <summary>An enabled, blocking, not deleted policy whose scope covers the branch of this repository.</summary>
    private static bool Blocks(JsonElement policy, string repoId, string refName, string? defaultBranch)
    {
        static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        if (!Flag(policy, "isEnabled") || !Flag(policy, "isBlocking") || Flag(policy, "isDeleted")) return false;
        if (!policy.TryGetProperty("settings", out var settings) || !settings.TryGetProperty("scope", out var scope) || scope.ValueKind != JsonValueKind.Array) return false;
        foreach (var s in scope.EnumerateArray())
        {
            var scopeRepo = s.TryGetProperty("repositoryId", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            if (scopeRepo is not null && !string.Equals(scopeRepo, repoId, StringComparison.OrdinalIgnoreCase)) continue;
            var scopeRef = s.TryGetProperty("refName", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            var kind = s.TryGetProperty("matchKind", out var k) ? k.GetString() : null;
            var hit = kind switch
            {
                "Exact" => scopeRef == refName,
                "Prefix" => scopeRef is not null && refName.StartsWith(scopeRef, StringComparison.Ordinal),
                "DefaultBranch" => defaultBranch is not null && defaultBranch == refName,
                _ => false,
            };
            if (hit) return true;
        }
        return false;
    }

    private async Task RequireRepositoryAsync(CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, _repoUri, "", null, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "Azure DevOps repository lookup", notFoundIsAuth: true);
    }

    /// <summary>A branch name or path as a query value: each segment escaped, slashes kept.</summary>
    private static string Path(string value) => string.Join('/', value.Split('/').Select(Uri.EscapeDataString));

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri baseUri, string relative, JsonNode? body, CancellationToken ct,
        string? accept = null, bool relativeIsPath = false)
    {
        var credential = await _credentials.GetAsync(ct).ConfigureAwait(false);
        if (credential.Kind != GitCredentialKinds.Token || string.IsNullOrEmpty(credential.Token))
            throw new GitHostAuthException("Azure DevOps needs a token credential.");
        var url = relativeIsPath ? new Uri(baseUri, relative) : new Uri(baseUri.AbsoluteUri + relative);
        var withVersion = url.AbsoluteUri + (url.Query.Length > 0 ? "&" : "?") + "api-version=" + ApiVersion;
        using var request = new HttpRequestMessage(method, new Uri(withVersion));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + credential.Token)));
        request.Headers.Accept.ParseAdd(accept ?? "application/json");
        request.Headers.UserAgent.ParseAdd("xrmverse");
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return await GitHostHttp.SendAsync(_http, request, "Azure DevOps", ct).ConfigureAwait(false);
    }

    private static Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct) => GitHostHttp.ReadJsonAsync(response, "Azure DevOps", ct);

    private static void ThrowIfFailed(HttpResponseMessage response, string what, bool notFoundIsAuth = false) =>
        GitHostHttp.ThrowIfFailed(response, what, notFoundIsAuth);
}
