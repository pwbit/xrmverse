using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Xrmd.Abstractions;
using Xrmd.Admin.Git.Hosts;
using Xrmd.Core.Errors;
using Xrmd.Solution;

namespace Xrmd.Admin.Git;

/// <summary>
/// Completes a <c>finishing</c> session once the worker has drained its queue (plan X.17b): compares main with the base, opens the pull request
/// or reports the conflicts. The worker calls it at most once per drained queue (again after a restart, or after a new row was committed), so an
/// implementation must be idempotent and leave the session <c>finishing</c> when it cannot complete it now (it is called again at the next pass).
/// <see cref="GitSessionFinisher"/> is the implementation; <see cref="NoGitSessionFinisher"/> does nothing (tests of the worker alone).
/// </summary>
public interface IGitSessionFinisher
{
    Task CompleteAsync(Guid sessionId, CancellationToken ct);
}

/// <summary>The default <see cref="IGitSessionFinisher"/>: nothing happens, the session stays <c>finishing</c>.</summary>
public sealed class NoGitSessionFinisher : IGitSessionFinisher
{
    public Task CompleteAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>What one queue row came to.</summary>
public enum GitCommitOutcome
{
    /// <summary>A commit was pushed to the session branch.</summary>
    Committed,

    /// <summary>Nothing to push: the branch has the snapshot already, or the session is no longer open.</summary>
    NoCommit,

    /// <summary>The snapshot holds a secret: the row is <c>held</c>, nothing was pushed.</summary>
    Held,

    /// <summary>The host could not be reached (or the commit could not be prepared): the row is back to <c>pending</c> with a backoff.</summary>
    Retry,

    /// <summary>The row is <c>failed</c> (credential refused, request refused, foreign push): it blocks the rows after it.</summary>
    Failed,
}

/// <summary>
/// One pass of the commit worker of the Git edit sessions (plan X.17b), with no timing of its own: the hosted worker calls
/// <see cref="RecoverAsync"/> once at its start, then <see cref="RunOnceAsync"/> every 5 seconds and when the change hook signals. A pass takes
/// the open sessions of the organization one at a time, oldest first, and commits their queue rows in order: per row it builds the snapshot of
/// the bound folder, scans it for secrets (a finding holds the row and pushes nothing), checks that the session branch is still where the worker
/// left it (anything else is a foreign push: the row fails and nothing is ever forced), and commits the changes against that head as the session
/// owner with a sign-off. An unreachable host puts the row back to <c>pending</c> with a backoff of 30 s, 1, 2, 4, 8, then 15 minutes; a refused
/// credential or request fails the row until the credential is changed. A <c>finishing</c> session whose queue is drained is handed to the
/// <see cref="IGitSessionFinisher"/>. Events carry the correlation id <c>queue:{queueid}</c> and never a host's response body.
/// </summary>
public sealed class GitCommitProcessor(IDbConnectionFactory factory, GitBindingStore bindings, GitSessionStore sessions, GitCommitQueueStore queue,
    GitSnapshotBuilder snapshots, GitEventLog events, GitHostConnector connector, IGitSessionFinisher finisher, TimeProvider time,
    ILogger<GitCommitProcessor> logger)
{
    /// <summary>The wait before the next attempt after the 1st, 2nd, … failed attempt; the last value is the cap.</summary>
    public static readonly IReadOnlyList<TimeSpan> Backoff =
        [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(8), TimeSpan.FromMinutes(15)];

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Test seam: runs before each outcome write with its stage (record, fail, retry, hold, complete); it may throw to simulate a database failure.</summary>
    internal Func<string, Task>? BeforeWrite { get; set; }

    // Per finishing session, the newest queue row and the finish retry time when the finisher was last called: it is called once per drained queue
    // and per retry the finisher scheduled.
    private readonly ConcurrentDictionary<Guid, (long Newest, DateTime? RetryOn)> _finished = new();

    // Rows this processor claimed whose outcome could not be written (a database failure): queue id to session id. The next pass puts them back to
    // pending with the backoff; without that they would stay running, and block their session, until the next start.
    private readonly ConcurrentDictionary<long, Guid> _stranded = new();

    /// <summary>
    /// How long a push that has started may take: the stop of the worker does not interrupt it (it is then recorded), only this limit does. A push
    /// cut off by it is ambiguous; the next attempt recognizes it on the branch (<see cref="GitSession.PushDigest"/>).
    /// </summary>
    internal static readonly TimeSpan PushGrace = TimeSpan.FromSeconds(30);

    private const string InterruptedError = "The commit was interrupted; it is retried.";

    /// <summary>The wait after <paramref name="attempts"/> failed attempts (1 = the first failure): 30 s, 1, 2, 4, 8, then 15 minutes.</summary>
    public static TimeSpan BackoffAfter(int attempts) => Backoff[Math.Clamp(attempts, 1, Backoff.Count) - 1];

    /// <summary>The correlation id of the events of a queue row.</summary>
    public static string Correlation(long queueId) => "queue:" + queueId.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// At the worker's start only: the rows a stopped worker left <c>running</c> go back to <c>pending</c> (one process serves an organization
    /// database, the instance lock, so no other worker is running them). Returns how many.
    /// </summary>
    public async Task<int> RecoverAsync(CancellationToken ct)
    {
        await using var conn = await factory.OpenAsync(ct);
        return await queue.RecoverRunningAsync(new DataSession(conn, null), ct);
    }

    /// <summary>
    /// One pass over the open sessions of the organization; returns how many commits were pushed. A failure of one session is logged and does not
    /// stop the others. Cancellation leaves the row being worked on <c>running</c>; <see cref="RecoverAsync"/> puts it back at the next start.
    /// </summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        // The worker is never refused by the edit session lock (plan X.17c): nothing it does on the organization is a change of a user.
        using var caller = GitCallerScope.Begin(null, GitCallerKind.Worker);
        await _gate.WaitAsync(ct);
        try
        {
            await using var conn = await factory.OpenAsync(ct);
            var session = new DataSession(conn, null);
            var commits = 0;
            var opened = await sessions.ListOpenAsync(session, ct);
            foreach (var gone in _finished.Keys.Except(opened.Select(o => o.SessionId)).ToList()) _finished.TryRemove(gone, out _);
            foreach (var open in opened)
            {
                try
                {
                    commits += await DrainAsync(session, open, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "The Git commit worker could not process the edit session {SessionId}; it tries again at its next pass.", open.SessionId);
                }
            }
            return commits;
        }
        finally
        {
            _gate.Release();
        }
    }

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    private async Task<int> DrainAsync(DataSession session, GitSession open, CancellationToken ct)
    {
        var binding = await bindings.GetByIdAsync(session, open.SolutionId, ct);
        if (binding is null) return 0;
        await ReleaseStrandedAsync(session, open.SessionId, ct);
        var commits = 0;
        while (await queue.ClaimNextAsync(session, open.SessionId, ct, Now) is { } row)
        {
            GitCommitOutcome outcome;
            try
            {
                outcome = await ProcessAsync(session, binding, row, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The outcome could not be written (a database failure): the row is still running. The next pass releases it.
                _stranded[row.QueueId] = row.SessionId;
                throw;
            }
            if (outcome == GitCommitOutcome.Committed) commits++;
            if (outcome is GitCommitOutcome.Retry or GitCommitOutcome.Failed) break;
        }
        await CompleteIfDrainedAsync(session, open.SessionId, ct);
        return commits;
    }

    /// <summary>
    /// The rows of the session this processor left <c>running</c> after a failed outcome write go back to <c>pending</c> with the backoff (or are
    /// superseded by a newer pending row). Only this process's own rows: one process serves an organization database (the instance lock).
    /// </summary>
    private async Task ReleaseStrandedAsync(DataSession session, Guid sessionId, CancellationToken ct)
    {
        foreach (var (queueId, owner) in _stranded.ToArray())
        {
            if (owner != sessionId) continue;
            var row = await queue.GetAsync(session, queueId, ct);
            if (row?.State == GitQueueStates.Running)
                await queue.FailAsync(session, queueId, Now + BackoffAfter(row.Attempts + 1), InterruptedError, CancellationToken.None);
            _stranded.TryRemove(queueId, out _);
        }
    }

    /// <summary>
    /// Hands a <c>finishing</c> session to the finisher when nothing is left to commit: no pending, running or failed row. A held newest row (a secret
    /// in the final snapshot) is handed over too: the finisher refuses the finish and the session goes back to <c>active</c>. A finish that waits for an
    /// unreachable host (<see cref="GitSession.FinishRetryOn"/>) is handed over again once that time has come.
    /// </summary>
    private async Task CompleteIfDrainedAsync(DataSession session, Guid sessionId, CancellationToken ct)
    {
        var current = await sessions.GetAsync(session, sessionId, ct);
        if (current?.State != GitSessionStates.Finishing)
        {
            _finished.TryRemove(sessionId, out _);
            return;
        }
        if (await queue.OpenCountAsync(session, sessionId, ct) > 0) return;
        var rows = await queue.ListAsync(session, sessionId, ct);
        if (rows.Any(r => r.State == GitQueueStates.Failed)) return;
        if (current.FinishRetryOn is { } retryOn && retryOn > Now) return;
        var key = (rows.Count == 0 ? 0 : rows[^1].QueueId, current.FinishRetryOn);
        if (_finished.TryGetValue(sessionId, out var called) && called == key) return;
        await finisher.CompleteAsync(sessionId, ct);
        _finished[sessionId] = key;
    }

    /// <summary>Commits one claimed (<c>running</c>) row.</summary>
    internal async Task<GitCommitOutcome> ProcessAsync(DataSession session, GitBinding binding, GitCommitQueueRow row, CancellationToken ct)
    {
        var correlation = Correlation(row.QueueId);
        var attempt = row.Attempts + 1;

        // The session may have been broken (or finished) since the row was queued: nothing is pushed for it.
        var current = await sessions.GetAsync(session, row.SessionId, ct);
        if (current is null || !IsOpen(current))
        {
            await CompleteWithoutCommitAsync(session, row, unchanged: false);
            return GitCommitOutcome.NoCommit;
        }

        var pushed = false;
        using var grace = new CancellationTokenSource();
        try
        {
            var snapshot = await snapshots.BuildAsync(session, binding, ct);
            var findings = GitSecretScanner.Scan(snapshot.Files);
            if (findings.Count > 0)
            {
                await HoldAsync(session, binding, current, row, findings, correlation);
                return GitCommitOutcome.Held;
            }

            // Defense in depth: the bound branch is never written, whatever the session row says.
            if (string.Equals(current.Branch, binding.Branch, StringComparison.OrdinalIgnoreCase))
                return await FailAsync(session, binding, current, row, attempt, "request",
                    "The session branch is the bound branch, which xrmverse never writes; nothing was pushed. Break the session and start a new one.", correlation);

            var client = await connector.CreateAsync(session, binding, ct);
            var head = await client.BranchHeadAsync(current.Branch, ct);
            if (head is null)
                return await FailAsync(session, binding, current, row, attempt, "missingBranch",
                    $"The session branch '{current.Branch}' no longer exists on the host; nothing was pushed.", correlation);
            var prefixes = OwnedPrefixes(binding);
            var adopted = false;
            if (!string.Equals(head, current.ExpectedHead, StringComparison.OrdinalIgnoreCase))
            {
                if (!await IsOwnPushAsync(client, current, head, prefixes, ct))
                    return await ForeignPushAsync(session, binding, current, row, attempt, head, correlation);
                current = await AdoptAsync(session, binding, current, row, head, correlation);
                adopted = true;
            }

            var tree = await OwnedTreeAsync(client, head, prefixes, ct);
            var changes = snapshot.Changes(tree);
            if (changes.Count == 0)
            {
                // Nothing left to push; a row whose own push was adopted holds that commit.
                if (adopted)
                {
                    await BeforeWriteAsync("complete");
                    await queue.CompleteAsync(session, row.QueueId, head, CancellationToken.None);
                }
                else await CompleteWithoutCommitAsync(session, row, unchanged: true);
                return GitCommitOutcome.NoCommit;
            }

            var (name, email) = await AuthorAsync(session, current.UserId, ct);
            var message = $"{binding.Solution}: edit session change\n\nSigned-off-by: {name} <{email}>";

            // Re-read the session just before the push: a break since the start of this row pushes nothing.
            if (!IsOpen(await sessions.GetAsync(session, row.SessionId, ct)))
            {
                await CompleteWithoutCommitAsync(session, row, unchanged: false);
                return GitCommitOutcome.NoCommit;
            }

            // Remember what is about to be pushed, so that a push whose answer is lost is recognized on the branch at the next attempt.
            await sessions.SetPendingPushAsync(session, current.SessionId, head, OwnedDigest(Apply(tree, changes)), CancellationToken.None);

            // A push that has started is not interrupted by the stop of the worker (only by the grace limit), and its record follows it.
            grace.CancelAfter(PushGrace);
            var sha = await client.CommitAsync(new GitCommitRequest(current.Branch, head, changes, message, name, email), grace.Token);
            pushed = true;
            await RecordCommitAsync(session, binding, current, row, sha, changes.Count, correlation);
            return GitCommitOutcome.Committed;
        }
        catch (Exception ex) when (pushed)
        {
            // Pushed but not recorded (a database failure): the row stays running and is released at the next pass, which adopts the commit.
            logger.LogError(ex, "The Git commit worker pushed the commit of queue row {QueueId} but could not record it; the next pass recognizes it on the branch.", row.QueueId);
            throw;
        }
        catch (OperationCanceledException) when (grace.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // The push got no answer within the grace limit: it may have landed; the next attempt recognizes it if it did.
            return await RetryAsync(session, binding, current, row, attempt, "unavailable", UnavailableError, correlation);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || grace.IsCancellationRequested)
        {
            throw; // the row stays running; the next start recovers it
        }
        catch (GitHostForeignPushException ex)
        {
            return await ForeignPushAsync(session, binding, current, row, attempt, ex.CommitSha, correlation);
        }
        catch (GitHostConflictException)
        {
            // The branch moved between the head check and the commit: someone else pushed. Never forced.
            return await ForeignPushAsync(session, binding, current, row, attempt, null, correlation);
        }
        // The row and the session keep a fixed text per category, never the host's message; the server log has the exception.
        catch (GitHostAuthException ex)
        {
            logger.LogWarning(ex, "The Git host refused the credential for queue row {QueueId}.", row.QueueId);
            return await FailAsync(session, binding, current, row, attempt, "auth", "The host refused the credential. Set the credential again to resume.", correlation);
        }
        catch (GitHostRequestException ex)
        {
            logger.LogWarning(ex, "The Git host refused the commit request of queue row {QueueId}.", row.QueueId);
            return await FailAsync(session, binding, current, row, attempt, "request", "The host refused the commit request; see the server log.", correlation);
        }
        catch (GitHostUnavailableException ex)
        {
            logger.LogInformation(ex, "The Git host could not be reached for queue row {QueueId}; it retries with a backoff.", row.QueueId);
            return await RetryAsync(session, binding, current, row, attempt, "unavailable", UnavailableError, correlation);
        }
        catch (XrmdFaultException ex)
        {
            // The installation has no secrets key (409): the row waits until it has one.
            logger.LogWarning(ex, "The Git commit worker cannot prepare queue row {QueueId} on this installation; it retries with a backoff.", row.QueueId);
            return await RetryAsync(session, binding, current, row, attempt, "configuration",
                "The commit cannot be prepared on this installation (for example, no secrets key is configured); see the server log.", correlation);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The Git commit worker could not prepare the commit of queue row {QueueId}; it retries with a backoff.", row.QueueId);
            return await RetryAsync(session, binding, current, row, attempt, "error",
                $"The commit could not be prepared ({ex.GetType().Name}); see the server log.", correlation);
        }
    }

    private const string UnavailableError = "The host could not be reached; the commit is retried.";

    private static bool IsOpen(GitSession? session) => session?.State is GitSessionStates.Active or GitSessionStates.Finishing;

    /// <summary>
    /// The prefixes of the paths the session owns: the binding folder (the whole tree when it is the root) and the directory of the app file. A
    /// commit of the worker changes nothing outside them.
    /// </summary>
    internal static IReadOnlyList<string> OwnedPrefixes(GitBinding binding)
    {
        var prefixes = new List<string> { binding.Folder.Trim('/') };
        if (binding.AppFile is { Length: > 0 } appFile)
        {
            var slash = appFile.LastIndexOf('/');
            prefixes.Add(slash < 0 ? "" : appFile[..slash]);
        }
        return prefixes.Contains("") ? [""] : prefixes.Distinct(StringComparer.Ordinal).ToList();
    }

    private static bool IsOwned(string path, IReadOnlyList<string> prefixes) =>
        prefixes.Any(p => p.Length == 0 || path == p || path.StartsWith(p + "/", StringComparison.Ordinal));

    /// <summary>The remote files under the owned prefixes at <paramref name="commitSha"/>.</summary>
    internal static async Task<IReadOnlyDictionary<string, string>> OwnedTreeAsync(IGitHostClient client, string commitSha, IReadOnlyList<string> prefixes, CancellationToken ct)
    {
        var tree = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prefix in prefixes)
            foreach (var (path, sha) in await client.TreeAsync(commitSha, prefix, ct))
                tree[path] = sha;
        return tree;
    }

    /// <summary>The owned tree a commit of <paramref name="changes"/> on top of <paramref name="tree"/> produces.</summary>
    internal static Dictionary<string, string> Apply(IReadOnlyDictionary<string, string> tree, IReadOnlyList<GitChange> changes)
    {
        var result = new Dictionary<string, string>(tree, StringComparer.Ordinal);
        foreach (var change in changes)
        {
            if (change.Kind == GitChangeKind.Delete) result.Remove(change.Path);
            else result[change.Path] = GitBlob.Sha1(change.Content ?? []);
        }
        return result;
    }

    /// <summary>The SHA-256 (lower-case hex) of owned files: every path and its Git blob sha, in ordinal path order.</summary>
    internal static string OwnedDigest(IReadOnlyDictionary<string, string> tree)
    {
        var text = new StringBuilder();
        foreach (var (path, sha) in tree.OrderBy(t => t.Key, StringComparer.Ordinal))
            text.Append(path).Append('\0').Append(sha.ToLowerInvariant()).Append('\n');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>
    /// Whether the unexpected <paramref name="head"/> is the worker's own push whose answer (or record) was lost: a push was pending on the expected
    /// head, the owned files at <paramref name="head"/> are exactly those it pushed, and nothing outside the owned paths differs from its parent.
    /// Anything else is a foreign push.
    /// </summary>
    private static async Task<bool> IsOwnPushAsync(IGitHostClient client, GitSession current, string head, IReadOnlyList<string> prefixes, CancellationToken ct)
    {
        if (current.PushParent is not { } parent || current.PushDigest is not { } digest) return false;
        if (!string.Equals(parent, current.ExpectedHead, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(OwnedDigest(await OwnedTreeAsync(client, head, prefixes, ct)), digest, StringComparison.OrdinalIgnoreCase)) return false;
        if (prefixes.Contains("")) return true;
        var outsideHead = Outside(await client.TreeAsync(head, "", ct), prefixes);
        var outsideParent = Outside(await client.TreeAsync(parent, "", ct), prefixes);
        return outsideHead.Count == outsideParent.Count
               && outsideHead.All(f => outsideParent.TryGetValue(f.Key, out var sha) && string.Equals(sha, f.Value, StringComparison.OrdinalIgnoreCase));
    }

    internal static Dictionary<string, string> Outside(IReadOnlyDictionary<string, string> tree, IReadOnlyList<string> prefixes) =>
        tree.Where(t => !IsOwned(t.Key, prefixes)).ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal);

    /// <summary>
    /// The commit author: the session owner's full name and <c>internalemailaddress</c>; else the domain name when it is an address (a user principal
    /// name), else <c>{domainname}@users.noreply.invalid</c>. Angle brackets and line breaks are removed: they would corrupt the author and the sign-off.
    /// </summary>
    internal static async Task<(string Name, string Email)> AuthorAsync(DataSession session, Guid userId, CancellationToken ct)
    {
        var user = await GitSessionService.UserAsync(session, userId, ct);
        var fallback = userId.ToString("D");
        var name = Clean(user?.Name);
        if (name.Length == 0) name = fallback;
        var email = Clean(user?.Email);
        if (email.Length == 0)
        {
            var domain = Clean(user?.DomainName);
            email = domain.Contains('@') ? domain : (domain.Length == 0 ? fallback : domain) + "@users.noreply.invalid";
        }
        return (name, email);
    }

    private static string Clean(string? value) =>
        value is null ? "" : new string(value.Where(c => c is not ('<' or '>' or '\r' or '\n')).ToArray()).Trim();

    // ---- outcomes ------------------------------------------------------------------------------------------------------------

    private async Task RecordCommitAsync(DataSession session, GitBinding binding, GitSession current, GitCommitQueueRow row, string sha, int files, string correlation)
    {
        await InTransactionAsync(session, async tx =>
        {
            await BeforeWriteAsync("record");
            await queue.CompleteAsync(tx, row.QueueId, sha, CancellationToken.None);
            await sessions.SetHeadCommitAsync(tx, current.SessionId, sha, CancellationToken.None);
            await events.WriteAsync(tx, current.UserId, GitEventKinds.Commit, binding.Solution,
                $"sha: {sha}; row: {row.QueueId}; branch: {current.Branch}; files: {files}", correlation, CancellationToken.None);
        });
    }

    private async Task HoldAsync(DataSession session, GitBinding binding, GitSession current, GitCommitQueueRow row, IReadOnlyList<GitSecretFinding> findings, string correlation)
    {
        // Path, line and rule only: the value found is never logged, stored or returned.
        var first = findings[0];
        var error = $"A secret was found in {findings.Count} place(s) (first: {first.Path} line {first.Line}, {first.Rule}); nothing was pushed. " +
                    "Remove it: the next change commits a clean snapshot.";
        await InTransactionAsync(session, async tx =>
        {
            await BeforeWriteAsync("hold");
            await queue.HoldAsync(tx, row.QueueId, error, CancellationToken.None);
            foreach (var finding in findings)
                await events.WriteAsync(tx, current.UserId, GitEventKinds.SecretFound, binding.Solution,
                    $"path: {finding.Path}; line: {finding.Line}; rule: {finding.Rule}; row: {row.QueueId}", correlation, CancellationToken.None);
            await sessions.SetLastErrorAsync(tx, current.SessionId, error, CancellationToken.None);
        });
    }

    private Task<GitCommitOutcome> ForeignPushAsync(DataSession session, GitBinding binding, GitSession current, GitCommitQueueRow row, int attempt, string? found, string correlation)
    {
        var error = $"The session branch '{current.Branch}' has a commit that xrmverse did not write (expected head {current.ExpectedHead}" +
                    (found is null ? "" : $", found {found}") + "); nothing was overwritten. Break the session and start a new one.";
        return FailAsync(session, binding, current, row, attempt, "foreignPush", error, correlation);
    }

    /// <summary>The row becomes <c>failed</c> (it blocks the rows after it), the session shows the error, a <c>pushFailed</c> event is written.</summary>
    private async Task<GitCommitOutcome> FailAsync(DataSession session, GitBinding binding, GitSession current, GitCommitQueueRow row, int attempt, string status, string error, string correlation)
    {
        await InTransactionAsync(session, async tx =>
        {
            await BeforeWriteAsync("fail");
            await queue.FailAsync(tx, row.QueueId, null, error, CancellationToken.None);
            await sessions.SetLastErrorAsync(tx, current.SessionId, error, CancellationToken.None);
            await events.WriteAsync(tx, current.UserId, GitEventKinds.PushFailed, binding.Solution, PushFailedDetail(status, attempt, row, status == "foreignPush" ? error : null),
                correlation, CancellationToken.None);
        });
        return GitCommitOutcome.Failed;
    }

    /// <summary>The row goes back to <c>pending</c> with the backoff (or is superseded by a newer pending row); a <c>pushFailed</c> event is written.</summary>
    private async Task<GitCommitOutcome> RetryAsync(DataSession session, GitBinding binding, GitSession current, GitCommitQueueRow row, int attempt, string status, string error, string correlation)
    {
        var next = Now + BackoffAfter(attempt);
        await BeforeWriteAsync("retry");
        // Outside a transaction: on PostgreSQL the pending-slot race of FailAsync would abort one.
        if (!await queue.FailAsync(session, row.QueueId, next, error, CancellationToken.None)) return GitCommitOutcome.Retry;
        var after = await queue.GetAsync(session, row.QueueId, CancellationToken.None);
        var then = after?.State == GitQueueStates.Pending
            ? $"; next attempt: {next.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC"
            : "; superseded by a newer row";
        await events.WriteAsync(session, current.UserId, GitEventKinds.PushFailed, binding.Solution, PushFailedDetail(status, attempt, row, null) + then,
            correlation, CancellationToken.None);
        return GitCommitOutcome.Retry;
    }

    /// <summary>
    /// The unexpected head is the worker's own push whose answer was lost: it becomes the session's head commit (the pending push is cleared) and a
    /// <c>commit</c> event marked adopted is written. Returns the session as it now is.
    /// </summary>
    private async Task<GitSession> AdoptAsync(DataSession session, GitBinding binding, GitSession current, GitCommitQueueRow row, string head, string correlation)
    {
        await InTransactionAsync(session, async tx =>
        {
            await BeforeWriteAsync("adopt");
            await sessions.SetHeadCommitAsync(tx, current.SessionId, head, CancellationToken.None);
            await events.WriteAsync(tx, current.UserId, GitEventKinds.Commit, binding.Solution,
                $"sha: {head}; row: {row.QueueId}; branch: {current.Branch}; adopted: a push whose answer was lost reached the branch", correlation, CancellationToken.None);
        });
        logger.LogInformation("The Git commit worker recognized its own commit {Sha} on {Branch} (queue row {QueueId}).", head, current.Branch, row.QueueId);
        return current with { HeadCommit = head, PushParent = null, PushDigest = null, LastError = null };
    }

    /// <summary>
    /// The row needs no commit. <paramref name="unchanged"/>: its snapshot equals the session branch (so it is clean); it then supersedes the older held
    /// rows (a secret that is gone), and the session's last error, which reported the secret, is cleared with it: the status no longer shows a secret
    /// that was removed. Otherwise the session is no longer open: no snapshot was taken, the held rows and the session's error (a break) stay.
    /// </summary>
    private async Task CompleteWithoutCommitAsync(DataSession session, GitCommitQueueRow row, bool unchanged)
    {
        await InTransactionAsync(session, async tx =>
        {
            await BeforeWriteAsync("complete");
            var held = unchanged
                && (await queue.ListAsync(tx, row.SessionId, CancellationToken.None)).Any(r => r.State == GitQueueStates.Held && r.QueueId < row.QueueId);
            if (await queue.CompleteWithoutCommitAsync(tx, row.QueueId, CancellationToken.None, supersedeHeld: unchanged) && held)
                await sessions.SetLastErrorAsync(tx, row.SessionId, null, CancellationToken.None);
        });
    }

    private Task BeforeWriteAsync(string stage) => BeforeWrite is { } hook ? hook(stage) : Task.CompletedTask;

    /// <summary>The detail of a <c>pushFailed</c> event: a status word and the attempt, never a host's response body (only xrmverse's own fixed text).</summary>
    private static string PushFailedDetail(string status, int attempt, GitCommitQueueRow row, string? fixedText) =>
        $"status: {status}; attempt: {attempt}; row: {row.QueueId}" + (fixedText is null ? "" : "; " + fixedText);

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
