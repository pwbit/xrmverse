using System.Data;
using System.Data.Common;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Metadata;

namespace Xrmd.Admin.Git;

/// <summary>The states of a commit queue row (<c>meta.git_commit_queue.state</c>).</summary>
public static class GitQueueStates
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Done = "done";
    public const string Held = "held";
    public const string Failed = "failed";
}

/// <summary>
/// A row of <c>meta.git_commit_queue</c>: one snapshot of the bound folder still to be committed (or committed, held or failed).
/// A <c>done</c> row with a null <see cref="CommitSha"/> committed nothing itself: a newer row superseded it (a snapshot covers the
/// whole folder); a status view must not count it as a commit.
/// </summary>
public sealed record GitCommitQueueRow(long QueueId, Guid SessionId, DateTime EnqueuedOn, string State, int Attempts, DateTime NextAttempt, string? LastError, string? CommitSha);

/// <summary>
/// The commit queue of the edit sessions (<c>meta.git_commit_queue</c>, migration 0025), on the caller's session so that a row commits
/// with the change that caused it. A row stands for "snapshot the folder as it is when you run". The worker takes a row with
/// <see cref="ClaimNextAsync"/> (<c>pending</c> to <c>running</c>); a change that arrives while it runs inserts a new <c>pending</c> row,
/// so the last edit is never lost. At most one row per session is <c>pending</c> (a unique filtered index): later changes coalesce into it.
/// Rows are taken oldest first and a later row never commits before an earlier one: a <c>running</c> or <c>failed</c> row in front blocks
/// the rows after it (<see cref="ResetFailedAsync"/> releases a failed one); a <c>held</c> row (a secret was found) does not block, the
/// next snapshot may be clean. Methods that move a row to <c>pending</c> can meet a concurrent <see cref="EnqueueAsync"/> that took the
/// slot first; they retry (the unique violation of that index is the only error caught) and then supersede instead. On PostgreSQL a unique
/// violation aborts the caller's transaction, so call them outside a transaction.
/// </summary>
public sealed class GitCommitQueueStore
{
    private const string Columns = "queueid, sessionid, enqueuedon, state, attempts, nextattempt, lasterror, commitsha";
    private const int PendingSlotRetries = 3;

    /// <summary>
    /// Adds a <c>pending</c> row for the session; false when one is pending already (the change coalesces into it). A <c>running</c> row
    /// does not coalesce: the worker has its snapshot already, so a change during the run gets its own row.
    /// </summary>
    public async Task<bool> EnqueueAsync(DataSession session, Guid sessionId, CancellationToken ct, DateTime? now = null)
    {
        try
        {
            await InsertPendingAsync(session, sessionId, Utc(now), ct);
            return true;
        }
        catch (DbException ex) when (SqlDialects.Classify(ex) == DbErrorKind.UniqueViolation)
        {
            return false;
        }
    }

    /// <summary>
    /// As <see cref="EnqueueAsync"/> for a caller that is inside a transaction it must not lose (the change hook of a metadata write): it
    /// looks first, and the insert that can still lose the race runs under a savepoint where a failed statement aborts the transaction
    /// (PostgreSQL), so that the caller's transaction goes on.
    /// </summary>
    public async Task<bool> EnqueueWithinTransactionAsync(DataSession session, Guid sessionId, CancellationToken ct, DateTime? now = null)
    {
        var at = Utc(now);
        await using (var look = session.Command("SELECT 1 FROM meta.git_commit_queue WHERE sessionid = @session AND state = 'pending'"))
        {
            look.AddParameter("@session", DbType.Guid, sessionId);
            if (await look.ExecuteScalarAsync(ct) is not null) return false;
        }
        try
        {
            await session.RecoverableAsync(async () =>
            {
                await InsertPendingAsync(session, sessionId, at, ct);
                return 0;
            }, ct);
            return true;
        }
        catch (DbException ex) when (SqlDialects.Classify(ex) == DbErrorKind.UniqueViolation)
        {
            return false;
        }
    }

    private static async Task InsertPendingAsync(DataSession session, Guid sessionId, DateTime at, CancellationToken ct)
    {
        await using var cmd = session.Command("INSERT INTO meta.git_commit_queue (sessionid, enqueuedon, state, attempts, nextattempt) VALUES (@session, @on, 'pending', 0, @on)");
        cmd.AddParameter("@session", DbType.Guid, sessionId);
        cmd.AddParameter("@on", DbType.DateTime2, at);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// The worker takes the oldest row of the session: the <c>pending</c> row moves to <c>running</c> and is returned. Null when there is
    /// none, its next attempt is not due yet, a <c>running</c> or <c>failed</c> row is in front (nothing commits ahead of it), or another
    /// worker claimed it first. The move is one conditional UPDATE, so two workers never both get the row.
    /// </summary>
    public async Task<GitCommitQueueRow?> ClaimNextAsync(DataSession session, Guid sessionId, CancellationToken ct, DateTime? now = null)
    {
        var at = Utc(now);
        long id;
        await using (var find = session.Command("SELECT queueid FROM meta.git_commit_queue WHERE sessionid = @session AND state = 'pending'"))
        {
            find.AddParameter("@session", DbType.Guid, sessionId);
            var found = await find.ExecuteScalarAsync(ct);
            if (found is null or DBNull) return null;
            id = Convert.ToInt64(found);
        }
        await using (var claim = session.Command(
            "UPDATE meta.git_commit_queue SET state = 'running' WHERE queueid = @id AND state = 'pending' AND nextattempt <= @now AND " +
            "NOT EXISTS (SELECT 1 FROM meta.git_commit_queue r WHERE r.sessionid = @session AND r.state IN ('running', 'failed') AND r.queueid < @id)"))
        {
            claim.AddParameter("@id", DbType.Int64, id);
            claim.AddParameter("@session", DbType.Guid, sessionId);
            claim.AddParameter("@now", DbType.DateTime2, at);
            if (await claim.ExecuteNonQueryAsync(ct) == 0) return null;
        }
        return await GetAsync(session, id, ct);
    }

    public async Task<GitCommitQueueRow?> GetAsync(DataSession session, long queueId, CancellationToken ct)
    {
        await using var cmd = session.Command($"SELECT {Columns} FROM meta.git_commit_queue WHERE queueid = @id");
        cmd.AddParameter("@id", DbType.Int64, queueId);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        return await rd.ReadAsync(ct) ? Read(rd) : null;
    }

    /// <summary>The rows of the session, oldest first.</summary>
    public async Task<IReadOnlyList<GitCommitQueueRow>> ListAsync(DataSession session, Guid sessionId, CancellationToken ct)
    {
        await using var cmd = session.Command($"SELECT {Columns} FROM meta.git_commit_queue WHERE sessionid = @session ORDER BY queueid");
        cmd.AddParameter("@session", DbType.Guid, sessionId);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<GitCommitQueueRow>();
        while (await rd.ReadAsync(ct)) rows.Add(Read(rd));
        return rows;
    }

    /// <summary>
    /// The <c>running</c> row is committed: state <c>done</c> with the commit sha; the last error is cleared, and the older <c>held</c> rows of the
    /// session are superseded (<see cref="SupersedeHeldBeforeAsync"/>). False when the row is not running (and then nothing changes).
    /// </summary>
    public async Task<bool> CompleteAsync(DataSession session, long queueId, string commitSha, CancellationToken ct)
    {
        GitColumnLimits.Require(commitSha, "commitsha", GitColumnLimits.CommitSha);
        await using var cmd = session.Command("UPDATE meta.git_commit_queue SET state = 'done', commitsha = @sha, lasterror = NULL WHERE queueid = @id AND state = 'running'");
        cmd.AddParameter("@id", DbType.Int64, queueId);
        cmd.AddParameter("@sha", DbType.String, commitSha, -1);
        if (await cmd.ExecuteNonQueryAsync(ct) == 0) return false;
        await SupersedeHeldBeforeAsync(session, queueId, ct);
        return true;
    }

    /// <summary>
    /// The <c>running</c> row needs no commit: the snapshot equals the session branch, or the session is no longer open. State <c>done</c>
    /// without a commit sha, the last error cleared and, when <paramref name="supersedeHeld"/> (the snapshot was found unchanged, so clean), the older
    /// <c>held</c> rows of the session are superseded (<see cref="SupersedeHeldBeforeAsync"/>); a row of a session that is no longer open supersedes
    /// nothing (no snapshot was taken). False when the row is not running (and then nothing changes).
    /// </summary>
    public async Task<bool> CompleteWithoutCommitAsync(DataSession session, long queueId, CancellationToken ct, bool supersedeHeld = true)
    {
        await using var cmd = session.Command("UPDATE meta.git_commit_queue SET state = 'done', commitsha = NULL, lasterror = NULL WHERE queueid = @id AND state = 'running'");
        cmd.AddParameter("@id", DbType.Int64, queueId);
        if (await cmd.ExecuteNonQueryAsync(ct) == 0) return false;
        if (supersedeHeld) await SupersedeHeldBeforeAsync(session, queueId, ct);
        return true;
    }

    /// <summary>
    /// A later snapshot of the session was committed clean or found unchanged: the <c>held</c> rows before <paramref name="queueId"/> (a secret that is
    /// gone now) become <c>done</c> without a commit sha (superseded) and lose their error, so that the status and the doctor stop reporting them. The
    /// <c>secretFound</c> events keep the record. Returns how many rows were superseded.
    /// </summary>
    public async Task<int> SupersedeHeldBeforeAsync(DataSession session, long queueId, CancellationToken ct)
    {
        await using var cmd = session.Command("""
            UPDATE meta.git_commit_queue SET state = 'done', commitsha = NULL, lasterror = NULL
            WHERE state = 'held' AND queueid < @id AND sessionid = (SELECT q.sessionid FROM meta.git_commit_queue q WHERE q.queueid = @id)
            """);
        cmd.AddParameter("@id", DbType.Int64, queueId);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// An attempt of the <c>running</c> row failed: attempts + 1 and the error kept. With a <paramref name="nextAttempt"/> the row goes back
    /// to <c>pending</c> and is taken again at that time (backoff), unless a newer <c>pending</c> row exists for the session (a change
    /// arrived during the run): that one supersedes it, so the row becomes <c>done</c> without a commit sha and the pending row commits
    /// the whole folder. With null the row becomes <c>failed</c> (credentials, a foreign push) and blocks the rows after it.
    /// False when the row is not running.
    /// </summary>
    public async Task<bool> FailAsync(DataSession session, long queueId, DateTime? nextAttempt, string error, CancellationToken ct)
    {
        if (nextAttempt is { Kind: not DateTimeKind.Utc }) throw new ArgumentException("nextAttempt must be a UTC time (DateTimeKind.Utc).", nameof(nextAttempt));
        const string running = " WHERE queueid = @id AND state = 'running'";
        var sql = nextAttempt is null
            ? "UPDATE meta.git_commit_queue SET state = 'failed', attempts = attempts + 1, lasterror = @error" + running
            : "UPDATE meta.git_commit_queue SET attempts = attempts + 1, nextattempt = @next, lasterror = @error, " +
              "state = CASE WHEN EXISTS (SELECT 1 FROM meta.git_commit_queue p WHERE p.sessionid = (SELECT sessionid FROM meta.git_commit_queue WHERE queueid = @id) AND p.state = 'pending') THEN 'done' ELSE 'pending' END" + running;
        return await RetryOnPendingSlotAsync(async () =>
        {
            await using var cmd = session.Command(sql);
            cmd.AddParameter("@id", DbType.Int64, queueId);
            cmd.AddParameter("@error", DbType.String, GitEventLog.Truncate(error ?? ""), -1);
            if (nextAttempt is not null) cmd.AddParameter("@next", DbType.DateTime2, nextAttempt.Value);
            return await cmd.ExecuteNonQueryAsync(ct) > 0;
        });
    }

    /// <summary>The <c>running</c> row's snapshot holds a secret: state <c>held</c>, nothing pushed. The error text must not contain the value found. False when the row is not running.</summary>
    public async Task<bool> HoldAsync(DataSession session, long queueId, string error, CancellationToken ct)
    {
        await using var cmd = session.Command("UPDATE meta.git_commit_queue SET state = 'held', lasterror = @error WHERE queueid = @id AND state = 'running'");
        cmd.AddParameter("@id", DbType.Int64, queueId);
        cmd.AddParameter("@error", DbType.String, GitEventLog.Truncate(error ?? ""), -1);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// After a credential change: the newest <c>failed</c> row of the session becomes <c>pending</c> again (attempts 0, due now). Older failed
    /// rows, and every failed row when a <c>pending</c> one exists, are superseded (a row is a snapshot of the whole folder, so the next
    /// one covers them) and become <c>done</c> without a commit sha. Returns how many failed rows were resolved. It is one UPDATE; when a
    /// concurrent <see cref="EnqueueAsync"/> takes the pending slot between its check and its write, the statement runs again and then
    /// supersedes the failed row.
    /// </summary>
    public Task<int> ResetFailedAsync(DataSession session, Guid sessionId, CancellationToken ct, DateTime? now = null)
    {
        var at = Utc(now);
        return RetryOnPendingSlotAsync(async () =>
        {
            await using var cmd = session.Command(
                "UPDATE meta.git_commit_queue SET " +
                "state = CASE WHEN queueid < (SELECT MAX(f.queueid) FROM meta.git_commit_queue f WHERE f.sessionid = @session AND f.state = 'failed') " +
                "OR EXISTS (SELECT 1 FROM meta.git_commit_queue p WHERE p.sessionid = @session AND p.state = 'pending') THEN 'done' ELSE 'pending' END, " +
                "attempts = CASE WHEN queueid < (SELECT MAX(f.queueid) FROM meta.git_commit_queue f WHERE f.sessionid = @session AND f.state = 'failed') " +
                "OR EXISTS (SELECT 1 FROM meta.git_commit_queue p WHERE p.sessionid = @session AND p.state = 'pending') THEN attempts ELSE 0 END, " +
                "nextattempt = CASE WHEN queueid < (SELECT MAX(f.queueid) FROM meta.git_commit_queue f WHERE f.sessionid = @session AND f.state = 'failed') " +
                "OR EXISTS (SELECT 1 FROM meta.git_commit_queue p WHERE p.sessionid = @session AND p.state = 'pending') THEN nextattempt ELSE @now END " +
                "WHERE sessionid = @session AND state = 'failed'");
            cmd.AddParameter("@session", DbType.Guid, sessionId);
            cmd.AddParameter("@now", DbType.DateTime2, at);
            return await cmd.ExecuteNonQueryAsync(ct);
        });
    }

    /// <summary>
    /// After a restart of the worker: every <c>running</c> row (its worker is gone) goes back to <c>pending</c>, or becomes <c>done</c>
    /// without a commit sha when a newer <c>pending</c> row of its session supersedes it. Returns how many rows were recovered.
    /// </summary>
    public Task<int> RecoverRunningAsync(DataSession session, CancellationToken ct) =>
        RetryOnPendingSlotAsync(async () =>
        {
            await using var cmd = session.Command(
                "UPDATE meta.git_commit_queue SET state = CASE WHEN EXISTS (SELECT 1 FROM meta.git_commit_queue p WHERE p.sessionid = meta.git_commit_queue.sessionid AND p.state = 'pending') THEN 'done' ELSE 'pending' END " +
                "WHERE state = 'running'");
            return await cmd.ExecuteNonQueryAsync(ct);
        });

    /// <summary>
    /// The pending rows of the session become <c>done</c> without a commit (a cancel, plan X.17c: what they would commit is thrown away); returns
    /// how many.
    /// </summary>
    public async Task<int> DropPendingAsync(DataSession session, Guid sessionId, CancellationToken ct)
    {
        await using var cmd = session.Command("UPDATE meta.git_commit_queue SET state = 'done', commitsha = NULL, lasterror = NULL WHERE sessionid = @session AND state = 'pending'");
        cmd.AddParameter("@session", DbType.Guid, sessionId);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The pending rows of the session become <c>failed</c> with the error (a broken lock); returns how many.</summary>
    public async Task<int> FailPendingAsync(DataSession session, Guid sessionId, string error, CancellationToken ct)
    {
        await using var cmd = session.Command("UPDATE meta.git_commit_queue SET state = 'failed', lasterror = @error WHERE sessionid = @session AND state = 'pending'");
        cmd.AddParameter("@session", DbType.Guid, sessionId);
        cmd.AddParameter("@error", DbType.String, GitEventLog.Truncate(error ?? ""), -1);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// The number of rows of the session still to commit: <c>pending</c> and <c>running</c>. The queue is drained when it is 0; a
    /// <c>failed</c> row is not counted (it needs a credential change) and a <c>held</c> row is not counted (it does not block the next
    /// snapshot), so the caller that finishes a session checks them with <see cref="ListAsync"/>.
    /// </summary>
    public async Task<int> OpenCountAsync(DataSession session, Guid sessionId, CancellationToken ct)
    {
        await using var cmd = session.Command("SELECT COUNT(*) FROM meta.git_commit_queue WHERE sessionid = @session AND state IN ('pending', 'running')");
        cmd.AddParameter("@session", DbType.Guid, sessionId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    private static async Task<T> RetryOnPendingSlotAsync<T>(Func<Task<T>> statement)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await statement(); }
            catch (DbException ex) when (attempt < PendingSlotRetries && SqlDialects.Classify(ex) == DbErrorKind.UniqueViolation) { }
        }
    }

    private static DateTime Utc(DateTime? now)
    {
        var at = now ?? DateTime.UtcNow;
        if (at.Kind != DateTimeKind.Utc) throw new ArgumentException("The time must be a UTC time (DateTimeKind.Utc).", nameof(now));
        return at;
    }

    private static GitCommitQueueRow Read(DbDataReader rd) =>
        new(rd.GetInt64(0), rd.GetGuid(1), DateTime.SpecifyKind(rd.GetDateTime(2), DateTimeKind.Utc), rd.GetString(3), rd.GetInt32(4),
            DateTime.SpecifyKind(rd.GetDateTime(5), DateTimeKind.Utc), rd.IsDBNull(6) ? null : rd.GetString(6), rd.IsDBNull(7) ? null : rd.GetString(7));
}
