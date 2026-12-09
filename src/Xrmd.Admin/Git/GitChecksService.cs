using Microsoft.AspNetCore.Http;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin.Git.Hosts;
using Xrmd.Core.Errors;

namespace Xrmd.Admin.Git;

/// <summary>
/// Proposes the required checks file of a bound solution (plan X.17c): on the branch <see cref="GitChecksTemplates.Branch"/>, created from the head of
/// the bound branch, one commit adds the CI file of the binding's host (<see cref="GitChecksTemplates"/>), and a pull request "xrmverse: solution checks"
/// is opened. Only that branch is ever written: the bound branch never receives the file without a review. The path and the branch are repository-wide, so the
/// file covers every binding of the repository (same host, repository and bound branch), one group of steps per solution; a call always regenerates it.
/// Idempotent: an open pull request from the branch is reported and nothing is opened (when its file is out of date, a commit on the branch updates it); a
/// branch that exists without an open pull request (an earlier proposal that was closed) is refused, never overwritten.
/// </summary>
public sealed class GitChecksService(IDbConnectionFactory factory, GitBindingStore bindings, GitEventLog events, GitHostConnector connector)
{
    /// <summary>The version of the <c>xrmd</c> CLI the file installs; the server's own, a test can set another.</summary>
    internal Func<string?> VersionSource { get; set; } = () => HealthReport.Version;

    public async Task<GitChecksResult> ProposeAsync(Guid userId, string solution, string correlationId, CancellationToken ct)
    {
        await using var conn = await factory.OpenAsync(ct);
        var session = new DataSession(conn, null);
        var binding = await bindings.GetAsync(session, solution, ct) ?? throw GitEndpoints.NotBound(solution);
        var version = GitChecksTemplates.ReleaseVersion(VersionSource())
                      ?? throw GitEndpoints.Conflict("This server build has no release version, so the checks file cannot pin the xrmd CLI to it.");
        var covered = GitChecksTemplates.CoveredBy(binding, await bindings.ListAsync(session, ct));
        var (path, content) = GitChecksTemplates.For(binding.Host, covered, version);

        GitChecksResult result;
        try
        {
            var client = await connector.CreateAsync(session, binding, ct);
            result = await ProposeOnHostAsync(client, binding, covered, session, userId, path, content, version, ct);
        }
        catch (GitHostUnavailableException ex)
        {
            throw new XrmdFaultException(ErrorCodes.Unexpected, "The Git host cannot be reached: " + ex.Message, StatusCodes.Status503ServiceUnavailable);
        }
        catch (GitHostAuthException ex)
        {
            throw GitEndpoints.Conflict("The Git host refused the stored credential: " + ex.Message);
        }
        catch (Exception ex) when (ex is GitHostConflictException or GitHostRequestException)
        {
            throw GitEndpoints.Conflict("The Git host refused a request of the checks proposal: " + ex.Message);
        }

        foreach (var b in covered) Forget(b.SolutionId); // what the host requires may have changed with the proposal
        await events.WriteAsync(session, userId, GitEventKinds.Checks, binding.Solution,
            result.State + (result.Updated ? " (updated)" : "") + (result.PullRequest is null ? "" : "; pull request: " + result.PullRequest) + "; file: " + path
            + (covered.Count > 1 ? "; solutions: " + string.Join(", ", covered.Select(b => b.Solution)) : ""), correlationId, ct);
        return result;
    }

    /// <summary>How long the status waits for the host to tell the required checks.</summary>
    private static readonly TimeSpan RequiredTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How long an answer of the host about the required checks is reused: the status is read often, the host's rate limit is not ours.</summary>
    internal static readonly TimeSpan RequiredTtl = TimeSpan.FromSeconds(60);

    private sealed record CachedRequired(string Key, DateTimeOffset Expires, bool? Value);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, CachedRequired> _required = new();

    /// <summary>The clock of the cache; a test sets another.</summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>Forgets what is cached about the solution (a proposal may have changed what the host requires).</summary>
    internal void Forget(Guid solutionId) => _required.TryRemove(solutionId, out _);

    /// <summary>
    /// Whether the host requires <see cref="GitChecksTemplates.CheckName"/> on the bound branch: true or false, or null when the host cannot tell (GitLab, a
    /// credential that cannot read the protection, a host that does not answer in time). Never throws for a host problem. An answer of the host (also "cannot
    /// tell") is kept for <see cref="RequiredTtl"/> per binding, so a status polled often makes one round trip a minute; a failure is never kept.
    /// </summary>
    public async Task<bool?> RequiredAsync(DataSession session, GitBinding binding, CancellationToken ct)
    {
        var key = binding.Host + "|" + binding.Remote.AbsoluteUri + "|" + binding.Branch;
        var now = Clock.GetUtcNow();
        if (_required.TryGetValue(binding.SolutionId, out var cached) && cached.Key == key && cached.Expires > now) return cached.Value;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequiredTimeout);
        try
        {
            var client = await connector.CreateAsync(session, binding, timeout.Token);
            var value = Contains(await client.RequiredChecksAsync(binding.Branch, timeout.Token));
            _required[binding.SolutionId] = new CachedRequired(key, Clock.GetUtcNow().Add(RequiredTtl), value);
            return value;
        }
        catch (Exception ex) when (ex is GitHostAuthException or GitHostUnavailableException or GitHostConflictException or GitHostRequestException or XrmdFaultException
                                       || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>True or false for a list of required checks, null when the host could not tell (a null list).</summary>
    public static bool? Contains(IReadOnlyList<string>? required) =>
        required is null ? null : required.Contains(GitChecksTemplates.CheckName, StringComparer.Ordinal);

    private static async Task<GitChecksResult> ProposeOnHostAsync(IGitHostClient client, GitBinding binding, IReadOnlyList<GitBinding> covered, DataSession session,
        Guid userId, string path, byte[] content, string version, CancellationToken ct)
    {
        var branch = GitChecksTemplates.Branch;
        var sha = GitBlob.Sha1(content);
        if (await client.FindOpenPullRequestAsync(branch, binding.Branch, ct) is { } open)
            return await ReportOpenAsync(client, binding, session, userId, path, content, sha, open, ct);

        var mainHead = await client.BranchHeadAsync(binding.Branch, ct)
                       ?? throw GitEndpoints.Conflict($"The branch '{binding.Branch}' does not exist on the remote.");
        var onMain = await client.TreeAsync(mainHead, path, ct);
        if (onMain.TryGetValue(path, out var current) && string.Equals(current, sha, StringComparison.OrdinalIgnoreCase))
            return new GitChecksResult(binding.Solution, GitChecksResult.InPlace, null, path, null);

        // A proposal of another branch of the repository (another binding) is open from the same branch: it is never touched (final review M5).
        if (await client.FindOpenPullRequestFromAsync(branch, ct) is { } other)
            throw GitEndpoints.Conflict($"A pull request from '{branch}' to '{other.TargetBranch}' is open ({other.Url.AbsoluteUri}): " +
                                        $"merge or close it first, then propose again for '{binding.Branch}'. Nothing was changed.");
        if (await client.BranchHeadAsync(branch, ct) is not null)
            throw GitEndpoints.Conflict($"The branch '{branch}' exists on the host without an open pull request (an earlier proposal that was closed): " +
                                        $"delete it on the host, then propose again. Nothing was overwritten.");
        await client.CreateBranchAsync(branch, mainHead, ct);

        var (name, email) = await GitCommitProcessor.AuthorAsync(session, userId, ct);
        var change = onMain.ContainsKey(path) ? GitChange.Update(path, content) : GitChange.Add(path, content);
        await client.CommitAsync(new GitCommitRequest(branch, mainHead, [change], $"{GitChecksTemplates.PullRequestTitle}\n\nSigned-off-by: {name} <{email}>", name, email), ct);

        Uri url;
        try
        {
            url = await client.OpenPullRequestAsync(branch, binding.Branch, GitChecksTemplates.PullRequestTitle, GitChecksTemplates.Body(binding.Host, covered, version), ct);
        }
        catch (GitHostConflictException)
        {
            // Opened meanwhile by someone else: that one is reported.
            if (await client.FindOpenPullRequestAsync(branch, binding.Branch, ct) is not { } raced) throw;
            return new GitChecksResult(binding.Solution, GitChecksResult.AlreadyOpen, branch, path, raced.AbsoluteUri);
        }
        return new GitChecksResult(binding.Solution, GitChecksResult.Opened, branch, path, url.AbsoluteUri);
    }

    /// <summary>An open pull request exists: it is reported; when the file on its branch differs from the regenerated one (another solution was bound since), one commit on the branch brings it up to date.</summary>
    private static async Task<GitChecksResult> ReportOpenAsync(IGitHostClient client, GitBinding binding, DataSession session, Guid userId, string path, byte[] content,
        string sha, Uri open, CancellationToken ct)
    {
        var branch = GitChecksTemplates.Branch;
        var updated = false;
        if (await client.BranchHeadAsync(branch, ct) is { } head)
        {
            var onBranch = await client.TreeAsync(head, path, ct);
            if (!(onBranch.TryGetValue(path, out var current) && string.Equals(current, sha, StringComparison.OrdinalIgnoreCase)))
            {
                var (name, email) = await GitCommitProcessor.AuthorAsync(session, userId, ct);
                var change = onBranch.ContainsKey(path) ? GitChange.Update(path, content) : GitChange.Add(path, content);
                await client.CommitAsync(new GitCommitRequest(branch, head, [change],
                    $"{GitChecksTemplates.PullRequestTitle}: update\n\nSigned-off-by: {name} <{email}>", name, email), ct);
                updated = true;
            }
        }
        return new GitChecksResult(binding.Solution, GitChecksResult.AlreadyOpen, branch, path, open.AbsoluteUri, updated);
    }
}

/// <summary>What a checks proposal did: <c>opened</c> (a new pull request), <c>alreadyOpen</c> (one was open: reported, nothing opened; <c>Updated</c> when a commit brought its file up to date) or <c>inPlace</c> (the bound branch holds the file already).</summary>
public sealed record GitChecksResult(string Solution, string State, string? Branch, string Path, string? PullRequest, bool Updated = false)
{
    public const string Opened = "opened";
    public const string AlreadyOpen = "alreadyOpen";
    public const string InPlace = "inPlace";
}
