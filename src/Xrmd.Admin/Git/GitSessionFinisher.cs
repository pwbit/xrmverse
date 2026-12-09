using System.Text;
using Microsoft.Extensions.Logging;
using Xrmd.Abstractions;
using Xrmd.Admin.Git.Hosts;
using Xrmd.Solution;

namespace Xrmd.Admin.Git;

/// <summary>
/// Completes the finish of an edit session (plan X.17b) once the worker has drained its queue. In order:
/// <list type="number">
/// <item>the newest snapshot holds a secret (a held row): refused;</item>
/// <item>the binding has an app file and the regenerated <c>app.yaml</c> does not describe the solution (rule R6): refused, listing the components;</item>
/// <item>the session branch is not where the worker left it (a foreign push): refused;</item>
/// <item>the files the session changed are scanned for secrets again: a finding refuses;</item>
/// <item>conflict: a path changed on main since the base and in the session, with another result on each side. Without <c>withConflicts</c>: refused,
/// the session keeps its lock and its <c>conflicts</c>. With it: the pull request is opened from the per-save session branch;</item>
/// <item>otherwise <c>{branch}-pr</c> is created at main's head with one commit of the session's net changes (its changes since the base, applied on
/// main: what main changed elsewhere stays), authored by the session owner with a sign-off, and the pull request is opened from it.</item>
/// </list>
/// A refusal puts the session back to <c>active</c> with the reason in its last error and a <c>finish</c> event; a pull request makes it
/// <c>finished</c> (the lock is released) with a <c>finish</c> event carrying the URL. xrmverse never merges and never deletes the session branch.
/// Idempotent: called again after a restart, it never opens a second pull request (its URL is recorded as soon as it is opened), and it reuses a
/// <c>-pr</c> branch only when its head is the commit it recorded for this finish (<see cref="GitSession.PrCommit"/>) or the commit whose answer was
/// lost, and that commit still is the session's net changes on main's current head; any other <c>-pr</c> branch is refused, never overwritten.
/// An unreachable host leaves the session <c>finishing</c> with a backoff (30 s doubling to 15 minutes, as the worker's) that the status shows; any
/// other unexpected error puts it back to <c>active</c> with a fixed error, unless the pull request is open already (its URL is recorded): the
/// session is then finished with it, never reopened and its URL never cleared.
/// </summary>
public sealed class GitSessionFinisher(IDbConnectionFactory factory, GitBindingStore bindings, GitSessionStore sessions, GitCommitQueueStore queue,
    GitSnapshotBuilder snapshots, GitEventLog events, GitHostConnector connector, TimeProvider time, ILogger<GitSessionFinisher> logger) : IGitSessionFinisher
{
    /// <summary>What the status shows while a finish waits for an unreachable host.</summary>
    public const string HostUnavailableError = "Finish delayed: host unavailable, retrying with a backoff.";

    /// <summary>A refusal decided deep in the proposal (fixed text, never a host's message).</summary>
    private sealed class FinishRefusedException(string error, string detail) : Exception(error)
    {
        public string Error { get; } = error;
        public string Detail { get; } = detail;
    }

    /// <summary>Test seam: runs before each outcome write with its stage (finished, refuse); it may throw to simulate a database failure.</summary>
    internal Func<string, Task>? BeforeWrite { get; set; }

    /// <summary>The most changed paths a pull request body lists; the rest are counted.</summary>
    public const int MaxListedPaths = 200;

    /// <summary>The suffix of the branch that carries the squashed commit of a finish.</summary>
    public const string PullRequestBranchSuffix = "-pr";

    public async Task CompleteAsync(Guid sessionId, CancellationToken ct)
    {
        await using var conn = await factory.OpenAsync(ct);
        var s = new DataSession(conn, null);
        var current = await sessions.GetAsync(s, sessionId, ct);
        if (current?.State != GitSessionStates.Finishing) return; // finished, refused or broken already: nothing to do
        var binding = await bindings.GetByIdAsync(s, current.SolutionId, ct);
        if (binding is null) return;
        var rows = await queue.ListAsync(s, sessionId, ct);
        var correlation = rows.Count == 0 ? "finish:" + sessionId.ToString("D") : GitCommitProcessor.Correlation(rows[^1].QueueId);
        var ctx = new Context(s, binding, current, correlation);

        try
        {
            // A pull request opened by an interrupted attempt: only the record is left to write.
            if (current.PullRequestUrl is { } opened)
            {
                await FinishedAsync(ctx, opened, current.Conflicts, "pull request: " + opened);
                return;
            }

            if (rows.Count > 0 && rows[^1].State == GitQueueStates.Held)
            {
                await RefuseAsync(ctx, "Finish refused: the final snapshot holds a secret. " + rows[^1].LastError, "refused: secret found in the final snapshot");
                return;
            }

            if (binding.AppFile is { Length: > 0 })
            {
                var snapshot = await snapshots.BuildAsync(s, binding, ct);
                if (snapshot.R6Mismatches.Count > 0)
                {
                    var list = string.Join("; ", snapshot.R6Mismatches);
                    await RefuseAsync(ctx, "Finish refused (R6): the regenerated app.yaml does not describe the solution: " + list, "refused: R6: " + list);
                    return;
                }
            }

            await ProposeAsync(ctx, await connector.CreateAsync(s, binding, ct), ct);
        }
        catch (FinishRefusedException refused)
        {
            await RefuseAsync(ctx, refused.Error, refused.Detail);
        }
        catch (GitHostUnavailableException ex)
        {
            // Stays finishing; the worker calls again once the backoff has passed. Logged once, when the finish starts to wait.
            var attempts = current.FinishAttempts + 1;
            var next = time.GetUtcNow().UtcDateTime + GitCommitProcessor.BackoffAfter(attempts);
            if (current.FinishAttempts == 0)
                logger.LogWarning(ex, "The Git host could not be reached to finish the edit session {SessionId}; the finish is retried with a backoff.", sessionId);
            await sessions.SetFinishRetryAsync(s, sessionId, attempts, next, HostUnavailableError, CancellationToken.None);
        }
        catch (GitHostAuthException ex)
        {
            logger.LogWarning(ex, "The Git host refused the credential while finishing the edit session {SessionId}.", sessionId);
            await RefuseAsync(ctx, "Finish refused: the host refused the credential. Set the credential again, then finish again.", "refused: credential");
        }
        catch (Exception ex) when (ex is GitHostRequestException or GitHostConflictException)
        {
            logger.LogWarning(ex, "The Git host refused a request while finishing the edit session {SessionId}.", sessionId);
            await RefuseAsync(ctx, "Finish refused: the host refused a request of the finish; see the server log. Finish again, or break the session.", "refused: host request");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Anything else (a snapshot that cannot be built, no secrets key, a fault of ours): the finish fails explicitly instead of looping.
            var category = ex is Xrmd.Core.Errors.XrmdFaultException ? "configuration" : "unexpected error";
            logger.LogError(ex, "The finish of the Git edit session {SessionId} failed ({Category}).", sessionId, category);
            await RefuseAsync(ctx, $"Finish failed: {category}. See the server log; finish again, or break the session.", "failed: " + category, log: false);
        }
    }

    private sealed record Context(DataSession Session, GitBinding Binding, GitSession Current, string Correlation);

    private async Task ProposeAsync(Context ctx, IGitHostClient client, CancellationToken ct)
    {
        var (binding, current) = (ctx.Binding, ctx.Current);
        var prefixes = GitCommitProcessor.OwnedPrefixes(binding);

        var sessionHead = await client.BranchHeadAsync(current.Branch, ct);
        if (sessionHead is null)
        {
            await RefuseAsync(ctx, $"Finish refused: the session branch '{current.Branch}' no longer exists on the host. Break the session and start a new one.", "refused: session branch missing");
            return;
        }
        if (!string.Equals(sessionHead, current.ExpectedHead, StringComparison.OrdinalIgnoreCase))
        {
            await RefuseAsync(ctx, $"Finish refused: the session branch '{current.Branch}' has a commit that xrmverse did not write (expected head {current.ExpectedHead}, found {sessionHead}); " +
                                   "nothing was proposed. Break the session and start a new one.", "refused: foreign push on the session branch");
            return;
        }
        var mainHead = await client.BranchHeadAsync(binding.Branch, ct);
        if (mainHead is null)
        {
            await RefuseAsync(ctx, $"Finish refused: the branch '{binding.Branch}' does not exist on the host.", "refused: bound branch missing");
            return;
        }

        var baseTree = await GitCommitProcessor.OwnedTreeAsync(client, current.BaseCommit, prefixes, ct);
        var sessionTree = string.Equals(sessionHead, current.BaseCommit, StringComparison.OrdinalIgnoreCase)
            ? baseTree : await GitCommitProcessor.OwnedTreeAsync(client, sessionHead, prefixes, ct);
        var mainTree = string.Equals(mainHead, current.BaseCommit, StringComparison.OrdinalIgnoreCase)
            ? baseTree : await GitCommitProcessor.OwnedTreeAsync(client, mainHead, prefixes, ct);
        var sessionChanged = Changed(baseTree, sessionTree);
        var mainChanged = Changed(baseTree, mainTree).ToHashSet(StringComparer.Ordinal);
        var conflicts = sessionChanged.Where(p => mainChanged.Contains(p) && !SameBlob(mainTree, sessionTree, p)).ToList();

        // The content the session proposes, scanned once more before anything is proposed.
        var contents = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var path in sessionChanged)
            if (sessionTree.ContainsKey(path))
                contents[path] = await client.ReadFileAsync(sessionHead, path, ct);
        var findings = GitSecretScanner.Scan(contents);
        if (findings.Count > 0)
        {
            var first = findings[0];
            await RefuseAsync(ctx, $"Finish refused: a secret was found in {findings.Count} place(s) of the session's changes (first: {first.Path} line {first.Line}, {first.Rule}). " +
                                   "Remove it: the next change commits a clean snapshot.", "refused: secret found in the session's changes", findings: findings);
            return;
        }

        var (name, email) = await GitCommitProcessor.AuthorAsync(ctx.Session, current.UserId, ct);
        var title = $"{binding.Solution}: edit session by {name}";

        if (conflicts.Count > 0)
        {
            var joined = string.Join('\n', conflicts);
            if (!current.WithConflicts)
            {
                await RefuseAsync(ctx, $"Finish refused: {conflicts.Count} path(s) changed on {binding.Branch} and in the session with different content (conflict): " +
                                       string.Join(", ", conflicts.Take(20)) + (conflicts.Count > 20 ? $" and {conflicts.Count - 20} more" : "") +
                                       ". Finish with conflicts to propose the session branch as it is, or resolve on the host.",
                    "conflicts: " + string.Join("; ", conflicts), joined);
                return;
            }
            // The per-save branch is proposed as it is: the host shows the conflict, nothing is overwritten.
            var url = await OpenAsync(ctx, client, current.Branch, title, Body(binding, current, name, sessionChanged, conflicts), joined, ct);
            await FinishedAsync(ctx, url, joined, PullRequestDetail(url, current.Branch) + $"; conflicts: {string.Join("; ", conflicts)}");
            return;
        }

        // The session's net changes, applied on main's head: what main changed elsewhere stays.
        var changes = new List<GitChange>();
        foreach (var path in sessionChanged)
        {
            if (contents.TryGetValue(path, out var content))
            {
                if (!mainTree.TryGetValue(path, out var onMain)) changes.Add(GitChange.Add(path, content));
                else if (!string.Equals(onMain, sessionTree[path], StringComparison.OrdinalIgnoreCase)) changes.Add(GitChange.Update(path, content));
            }
            else if (mainTree.ContainsKey(path)) changes.Add(GitChange.Delete(path));
        }
        if (changes.Count == 0)
        {
            await FinishedAsync(ctx, null, null, $"no pull request: {binding.Branch} already holds every change of the session");
            return;
        }

        var prBranch = current.Branch + PullRequestBranchSuffix;
        var expected = GitCommitProcessor.Apply(mainTree, changes);
        var prHead = await client.BranchHeadAsync(prBranch, ct);
        if (prHead is null)
        {
            try
            {
                await client.CreateBranchAsync(prBranch, mainHead, ct);
                prHead = mainHead;
            }
            catch (GitHostConflictException)
            {
                // Created meanwhile (an attempt whose answer was lost): go on with it; a branch that is still missing is the host's error.
                prHead = await client.BranchHeadAsync(prBranch, ct);
                if (prHead is null) throw;
            }
        }
        if (string.Equals(prHead, mainHead, StringComparison.OrdinalIgnoreCase))
        {
            // Recorded before the push, so that a commit whose answer is lost is recognized at the next attempt; its sha once the host answered.
            await sessions.SetPrCommitAsync(ctx.Session, current.SessionId, mainHead, null, CancellationToken.None);
            var message = $"{title}\n\nSigned-off-by: {name} <{email}>";
            var sha = await client.CommitAsync(new GitCommitRequest(prBranch, prHead, changes, message, name, email), ct);
            await sessions.SetPrCommitAsync(ctx.Session, current.SessionId, mainHead, sha, CancellationToken.None);
        }
        else if (!await IsThisFinishCommitAsync(client, current, prHead, mainHead, prefixes, expected, ct))
        {
            await RefuseAsync(ctx, $"Finish refused: the branch '{prBranch}' exists on the host and its head is not the commit xrmverse recorded for this finish " +
                                   $"(the session's net changes on the head of {binding.Branch}); nothing was overwritten. Delete the branch '{prBranch}' on the host and finish again, " +
                                   "or break the session.", $"refused: {prBranch} exists with other content");
            return;
        }
        else if (current.PrCommit is null)
        {
            // The commit whose answer was lost: it becomes the recorded one.
            await sessions.SetPrCommitAsync(ctx.Session, current.SessionId, mainHead, prHead, CancellationToken.None);
        }
        var prUrl = await OpenAsync(ctx, client, prBranch, title, Body(binding, current, name, changes.Select(c => c.Path).ToList(), []), null, ct);
        await FinishedAsync(ctx, prUrl, null, PullRequestDetail(prUrl, prBranch) + $"; files: {changes.Count}");
    }

    /// <summary>
    /// Whether the head of an existing <c>-pr</c> branch is the commit this finish wrote, and still is what it would write now: it was built on the main
    /// head that is current (<see cref="GitSession.PrParent"/>), it is the recorded <see cref="GitSession.PrCommit"/> (or, when the host's answer was
    /// lost and none is recorded, a commit with exactly that content), its owned files are exactly the session's net changes on main's head, and nothing
    /// outside the owned paths differs from main's head.
    /// </summary>
    private static async Task<bool> IsThisFinishCommitAsync(IGitHostClient client, GitSession current, string prHead, string mainHead, IReadOnlyList<string> prefixes,
        IReadOnlyDictionary<string, string> expected, CancellationToken ct)
    {
        if (!string.Equals(current.PrParent, mainHead, StringComparison.OrdinalIgnoreCase)) return false;
        if (current.PrCommit is { } recorded && !string.Equals(recorded, prHead, StringComparison.OrdinalIgnoreCase)) return false;
        var owned = await GitCommitProcessor.OwnedTreeAsync(client, prHead, prefixes, ct);
        if (!string.Equals(GitCommitProcessor.OwnedDigest(owned), GitCommitProcessor.OwnedDigest(expected), StringComparison.OrdinalIgnoreCase)) return false;
        if (prefixes.Contains("")) return true;
        var outsideHead = GitCommitProcessor.Outside(await client.TreeAsync(prHead, "", ct), prefixes);
        var outsideMain = GitCommitProcessor.Outside(await client.TreeAsync(mainHead, "", ct), prefixes);
        return outsideHead.Count == outsideMain.Count
               && outsideHead.All(f => outsideMain.TryGetValue(f.Key, out var sha) && string.Equals(sha, f.Value, StringComparison.OrdinalIgnoreCase));
    }

    private static string PullRequestDetail(string? url, string source) =>
        url is null
            ? $"pull request opened from {source}; its URL is longer than {GitColumnLimits.PullRequestUrl} characters and was not recorded"
            : $"pull request: {url}; source: {source}";

    /// <summary>
    /// Opens the pull request to the bound branch and records its URL at once, so that an interrupted finish never opens a second one. A URL longer than
    /// the column is not recorded (null is returned): the pull request exists, the finish event says so. A pull request from the same branches that is
    /// already open (the host's conflict) refuses the finish with a fixed text naming the branches.
    /// </summary>
    private async Task<string?> OpenAsync(Context ctx, IGitHostClient client, string source, string title, string body, string? conflicts, CancellationToken ct)
    {
        string url;
        try
        {
            url = (await client.OpenPullRequestAsync(source, ctx.Binding.Branch, title, body, ct)).AbsoluteUri;
        }
        catch (GitHostConflictException ex)
        {
            logger.LogWarning(ex, "The Git host refused to open a pull request from {Source} for the edit session {SessionId}.", source, ctx.Current.SessionId);
            throw new FinishRefusedException(
                $"Finish refused: a pull request from '{source}' to '{ctx.Binding.Branch}' is already open on the host, probably from an earlier attempt. " +
                "Close it on the host and finish again, or break the session.", $"refused: a pull request from {source} is already open");
        }
        if (url.Length > GitColumnLimits.PullRequestUrl)
        {
            logger.LogWarning("The pull request of the edit session {SessionId} has a URL of {Length} characters; it is not recorded.", ctx.Current.SessionId, url.Length);
            return null;
        }
        if (!await sessions.SetPullRequestAsync(ctx.Session, ctx.Current.SessionId, url, conflicts, CancellationToken.None))
            logger.LogWarning("The pull request {Url} was opened for the edit session {SessionId}, which is no longer finishing (broken meanwhile).", url, ctx.Current.SessionId);
        return url;
    }

    /// <summary>The paths whose blob differs between two trees (added, changed or removed), in ordinal order.</summary>
    private static List<string> Changed(IReadOnlyDictionary<string, string> from, IReadOnlyDictionary<string, string> to) =>
        from.Keys.Union(to.Keys, StringComparer.Ordinal).Where(p => !SameBlob(from, to, p)).Order(StringComparer.Ordinal).ToList();

    private static bool SameBlob(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b, string path)
    {
        var inA = a.TryGetValue(path, out var x);
        var inB = b.TryGetValue(path, out var y);
        return inA == inB && (!inA || string.Equals(x, y, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The pull request body: the changed paths (at most <see cref="MaxListedPaths"/>, then "and N more"), the conflicts if any, the owner.</summary>
    internal static string Body(GitBinding binding, GitSession session, string owner, IReadOnlyList<string> paths, IReadOnlyList<string> conflicts)
    {
        var body = new StringBuilder();
        body.Append("Edit session of `").Append(binding.Solution).Append("` by ").Append(owner).Append(", started ")
            .Append(session.StartedOn.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)).Append(" UTC on branch `")
            .Append(session.Branch).Append("`.\n\nChanged paths:\n\n");
        foreach (var path in paths.Take(MaxListedPaths)) body.Append("- `").Append(path).Append("`\n");
        if (paths.Count > MaxListedPaths) body.Append("- and ").Append(paths.Count - MaxListedPaths).Append(" more\n");
        if (conflicts.Count > 0)
        {
            body.Append("\nAlso changed on `").Append(binding.Branch).Append("` since the session started (conflicts to resolve here):\n\n");
            foreach (var path in conflicts.Take(MaxListedPaths)) body.Append("- `").Append(path).Append("`\n");
            if (conflicts.Count > MaxListedPaths) body.Append("- and ").Append(conflicts.Count - MaxListedPaths).Append(" more\n");
        }
        body.Append("\nOpened by xrmverse. xrmverse never merges: review and merge it here.\n");
        return body.ToString();
    }

    // ---- outcomes ------------------------------------------------------------------------------------------------------------

    /// <summary>The finish is refused: the session goes back to <c>active</c> (it keeps the lock) with the reason, and a <c>finish</c> event is written.</summary>
    private async Task RefuseAsync(Context ctx, string error, string detail, string? conflicts = null, IReadOnlyList<GitSecretFinding>? findings = null, bool log = true)
    {
        // A pull request is open already (its URL is recorded): whatever failed after it, the session is finished with it, never reopened. A
        // failure of that write too propagates, so that the worker calls again and the next attempt completes through the recorded URL.
        if (await FinishedWithRecordedPullRequestAsync(ctx)) return;
        await BeforeWriteAsync("refuse");
        var applied = false;
        await InTransactionAsync(ctx.Session, async tx =>
        {
            if (!await sessions.RefuseFinishAsync(tx, ctx.Current.SessionId, conflicts, error, CancellationToken.None))
                return; // broken meanwhile (nothing to report), or a pull request was recorded meanwhile (handled below)
            applied = true;
            // Path, line and rule only: the value found is never logged, stored or returned.
            foreach (var finding in findings ?? [])
                await events.WriteAsync(tx, ctx.Current.UserId, GitEventKinds.SecretFound, ctx.Binding.Solution,
                    $"path: {finding.Path}; line: {finding.Line}; rule: {finding.Rule}; at: finish", ctx.Correlation, CancellationToken.None);
            await events.WriteAsync(tx, ctx.Current.UserId, GitEventKinds.Finish, ctx.Binding.Solution, detail, ctx.Correlation, CancellationToken.None);
        });
        if (applied && log) logger.LogInformation("The finish of the Git edit session {SessionId} was refused: {Reason}", ctx.Current.SessionId, detail);
        if (!applied) await FinishedWithRecordedPullRequestAsync(ctx);
    }

    /// <summary>
    /// When the session is still <c>finishing</c> and its pull request URL is recorded, finishes it with that URL (the lock is released) and logs the
    /// failure that led here; true then. False otherwise (nothing changes).
    /// </summary>
    private async Task<bool> FinishedWithRecordedPullRequestAsync(Context ctx)
    {
        var now = await sessions.GetAsync(ctx.Session, ctx.Current.SessionId, CancellationToken.None);
        if (now?.State != GitSessionStates.Finishing || now.PullRequestUrl is not { } url) return false;
        logger.LogError("The finish of the Git edit session {SessionId} failed after its pull request {Url} was opened; the session is finished with it.",
            ctx.Current.SessionId, url);
        await FinishedAsync(ctx, url, now.Conflicts, "pull request: " + url);
        return true;
    }

    private Task BeforeWriteAsync(string stage) => BeforeWrite is { } hook ? hook(stage) : Task.CompletedTask;

    /// <summary>The session is <c>finished</c> (the lock is released) with its pull request, and a <c>finish</c> event is written.</summary>
    private async Task FinishedAsync(Context ctx, string? url, string? conflicts, string detail)
    {
        await BeforeWriteAsync("finished");
        await InTransactionAsync(ctx.Session, async tx =>
        {
            if (!await sessions.TransitionAsync(tx, ctx.Current.SessionId, GitSessionStates.Finishing, GitSessionStates.Finished, url, conflicts, null, CancellationToken.None))
                return; // broken meanwhile: the break is what the status shows
            await events.WriteAsync(tx, ctx.Current.UserId, GitEventKinds.Finish, ctx.Binding.Solution, detail, ctx.Correlation, CancellationToken.None);
        });
    }

    private static async Task InTransactionAsync(DataSession session, Func<DataSession, Task> work)
    {
        await using var tx = await session.Connection.BeginTransactionAsync(CancellationToken.None);
        try
        {
            await work(new DataSession(session.Connection, tx));
            await tx.CommitAsync(CancellationToken.None);
        }
        catch
        {
            try { await tx.RollbackAsync(CancellationToken.None); }
            catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException) { }
            throw;
        }
    }
}
