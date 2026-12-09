using System.Data;
using System.Data.Common;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;

namespace Xrmd.Admin.Git;

/// <summary>The states of a Git edit session (<c>meta.git_session.state</c>).</summary>
public static class GitSessionStates
{
    public const string Active = "active";
    public const string Finishing = "finishing";
    public const string Finished = "finished";
    public const string Broken = "broken";

    /// <summary>A cancel is restoring the organization to main (plan X.17c): the session still holds the lock and queues nothing.</summary>
    public const string Cancelling = "cancelling";

    /// <summary>A cancel completed (plan X.17c): the lock is released.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>The states that hold the lock (the filter of the lock index, migration 0026), as a SQL list.</summary>
    internal const string OpenSql = "('active', 'finishing', 'cancelling')";

    internal static bool IsKnown(string state) => state is Active or Finishing or Finished or Broken or Cancelling or Cancelled;
}

/// <summary>
/// A row of <c>meta.git_session</c>: one edit session of a bound solution. <see cref="HeadCommit"/> is the last commit the worker wrote on the
/// session branch (null before the first): the parent the next commit expects; <see cref="ExpectedHead"/> falls back to the base commit.
/// <see cref="PushParent"/> and <see cref="PushDigest"/> describe a push the worker started and has not recorded yet (its parent, and the
/// <see cref="GitCommitProcessor.OwnedDigest"/> of the owned files it produces); null otherwise. <see cref="WithConflicts"/> is what the finish asked
/// for: open the pull request from the per-save branch when main changed a path the session changed too. <see cref="PrParent"/> and
/// <see cref="PrCommit"/> describe the commit the finisher wrote on <c>{branch}-pr</c> (the main head it was built on, and its sha once the host
/// answered); <see cref="FinishAttempts"/> and <see cref="FinishRetryOn"/> are the backoff of a finish whose host could not be reached.
/// </summary>
public sealed record GitSession(Guid SessionId, Guid SolutionId, Guid UserId, DateTime StartedOn, string Branch, string BaseCommit, string State,
    string? PullRequestUrl = null, string? Conflicts = null, string? LastError = null, string? HeadCommit = null, string? PushParent = null, string? PushDigest = null,
    bool WithConflicts = false, string? PrParent = null, string? PrCommit = null, int FinishAttempts = 0, DateTime? FinishRetryOn = null)
{
    /// <summary>The head the session branch must have: the last commit the worker wrote, else the base commit it was created at.</summary>
    public string ExpectedHead => HeadCommit ?? BaseCommit;
}

/// <summary>
/// The edit sessions of Git-bound solutions (<c>meta.git_session</c>, migration 0025), on the caller's session so that a change and its
/// event commit together. The lock is the unique filtered index on <c>solutionid</c> for the states <c>active</c>, <c>finishing</c> and
/// <c>cancelling</c> (migration 0026):
/// the database decides who wins when two people start at once.
/// </summary>
public sealed class GitSessionStore
{
    private const string Columns = "sessionid, solutionid, userid, startedon, branch, basecommit, state, pullrequesturl, conflicts, lasterror, headcommit, pushparent, pushdigest, withconflicts, prparent, prcommit, finishattempts, finishretryon";

    /// <summary>
    /// Inserts the session; false when the solution has a session that holds the lock already (the unique violation of the
    /// lock index, and only that error). On PostgreSQL a unique violation aborts the caller's transaction: start a session outside a
    /// transaction, or roll back on false. A duplicate session id is a unique violation too and also gives false: confirm with
    /// <see cref="GetActiveAsync"/> before reporting the lock owner.
    /// </summary>
    public async Task<bool> TryStartAsync(DataSession session, GitSession row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.StartedOn.Kind != DateTimeKind.Utc)
            throw new ArgumentException("StartedOn must be a UTC time (DateTimeKind.Utc).", nameof(row));
        if (!GitSessionStates.IsKnown(row.State))
            throw new ArgumentException($"Unknown session state '{row.State}'.", nameof(row));
        GitColumnLimits.Require(row.Branch, "branch", GitColumnLimits.Branch);
        GitColumnLimits.Require(row.BaseCommit, "basecommit", GitColumnLimits.CommitSha);
        GitColumnLimits.Require(row.HeadCommit ?? "", "headcommit", GitColumnLimits.CommitSha);
        GitColumnLimits.Require(row.PushParent ?? "", "pushparent", GitColumnLimits.CommitSha);
        GitColumnLimits.Require(row.PushDigest ?? "", "pushdigest", GitColumnLimits.CommitSha);
        GitColumnLimits.Require(row.PullRequestUrl ?? "", "pullrequesturl", GitColumnLimits.PullRequestUrl);
        GitColumnLimits.Require(row.PrParent ?? "", "prparent", GitColumnLimits.CommitSha);
        GitColumnLimits.Require(row.PrCommit ?? "", "prcommit", GitColumnLimits.CommitSha);
        try
        {
            await using var cmd = session.Command($"INSERT INTO meta.git_session ({Columns}) VALUES (@id, @solution, @user, @on, @branch, @base, @state, @pr, @conflicts, @error, @head, @pushparent, @pushdigest, @withconflicts, @prparent, @prcommit, @attempts, @retryon)");
            cmd.AddParameter("@id", DbType.Guid, row.SessionId);
            cmd.AddParameter("@solution", DbType.Guid, row.SolutionId);
            cmd.AddParameter("@user", DbType.Guid, row.UserId);
            cmd.AddParameter("@on", DbType.DateTime2, row.StartedOn);
            cmd.AddParameter("@branch", DbType.String, row.Branch, -1);
            cmd.AddParameter("@base", DbType.String, row.BaseCommit, -1);
            cmd.AddParameter("@state", DbType.String, row.State, -1);
            cmd.AddParameter("@pr", DbType.String, (object?)row.PullRequestUrl ?? DBNull.Value, -1);
            cmd.AddParameter("@conflicts", DbType.String, (object?)row.Conflicts ?? DBNull.Value, -1);
            cmd.AddParameter("@error", DbType.String, row.LastError is null ? DBNull.Value : GitEventLog.Truncate(row.LastError), -1);
            cmd.AddParameter("@head", DbType.String, (object?)row.HeadCommit ?? DBNull.Value, -1);
            cmd.AddParameter("@pushparent", DbType.String, (object?)row.PushParent ?? DBNull.Value, -1);
            cmd.AddParameter("@pushdigest", DbType.String, (object?)row.PushDigest ?? DBNull.Value, -1);
            cmd.AddParameter("@withconflicts", DbType.Boolean, row.WithConflicts);
            cmd.AddParameter("@prparent", DbType.String, (object?)row.PrParent ?? DBNull.Value, -1);
            cmd.AddParameter("@prcommit", DbType.String, (object?)row.PrCommit ?? DBNull.Value, -1);
            cmd.AddParameter("@attempts", DbType.Int32, row.FinishAttempts == 0 ? DBNull.Value : row.FinishAttempts);
            cmd.AddParameter("@retryon", DbType.DateTime2, (object?)row.FinishRetryOn ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct);
            return true;
        }
        catch (DbException ex) when (SqlDialects.Classify(ex) == DbErrorKind.UniqueViolation)
        {
            return false;
        }
    }

    /// <summary>The <c>active</c>, <c>finishing</c> or <c>cancelling</c> session of the solution (the holder of the lock), or null.</summary>
    public async Task<GitSession?> GetActiveAsync(DataSession session, Guid solutionId, CancellationToken ct)
    {
        await using var cmd = session.Command($"SELECT {Columns} FROM meta.git_session WHERE solutionid = @solution AND state IN {GitSessionStates.OpenSql}");
        cmd.AddParameter("@solution", DbType.Guid, solutionId);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        return await rd.ReadAsync(ct) ? Read(rd) : null;
    }

    public async Task<GitSession?> GetAsync(DataSession session, Guid sessionId, CancellationToken ct)
    {
        await using var cmd = session.Command($"SELECT {Columns} FROM meta.git_session WHERE sessionid = @id");
        cmd.AddParameter("@id", DbType.Guid, sessionId);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        return await rd.ReadAsync(ct) ? Read(rd) : null;
    }

    /// <summary>The newest session of the solution whatever its state (the open one, else the last finished or broken one), or null.</summary>
    public async Task<GitSession?> GetLatestAsync(DataSession session, Guid solutionId, CancellationToken ct)
    {
        await using var cmd = session.Command(session.Dialect.Limit(
            $"SELECT {Columns} FROM meta.git_session WHERE solutionid = @solution ORDER BY startedon DESC, sessionid DESC", "1"));
        cmd.AddParameter("@solution", DbType.Guid, solutionId);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        return await rd.ReadAsync(ct) ? Read(rd) : null;
    }

    /// <summary>
    /// An <c>active</c> session becomes <c>finishing</c>: <paramref name="withConflicts"/> is recorded, the conflicts and the last error of a previous
    /// refused finish are cleared, and so is the retry backoff. False when the session is not <c>active</c> (a concurrent finish or break won).
    /// </summary>
    public async Task<bool> BeginFinishAsync(DataSession session, Guid sessionId, bool withConflicts, CancellationToken ct)
    {
        await using var cmd = session.Command(
            "UPDATE meta.git_session SET state = 'finishing', withconflicts = @with, conflicts = NULL, lasterror = NULL, finishattempts = NULL, finishretryon = NULL " +
            "WHERE sessionid = @id AND state = 'active'");
        cmd.AddParameter("@id", DbType.Guid, sessionId);
        cmd.AddParameter("@with", DbType.Boolean, withConflicts);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// Records the URL of the pull request just opened (and the conflicts it carries), without changing the state, so that a finish that is interrupted
    /// opens no second one. Only while the session is <c>finishing</c>: false when it is not (a break won the race), and then nothing changes.
    /// </summary>
    public async Task<bool> SetPullRequestAsync(DataSession session, Guid sessionId, string url, string? conflicts, CancellationToken ct)
    {
        GitColumnLimits.Require(url, "pullrequesturl", GitColumnLimits.PullRequestUrl);
        await using var cmd = session.Command("UPDATE meta.git_session SET pullrequesturl = @pr, conflicts = @conflicts WHERE sessionid = @id AND state = 'finishing'");
        cmd.AddParameter("@id", DbType.Guid, sessionId);
        cmd.AddParameter("@pr", DbType.String, url, -1);
        cmd.AddParameter("@conflicts", DbType.String, (object?)conflicts ?? DBNull.Value, -1);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// As <see cref="SetStateAsync"/>, only while the session is in <paramref name="fromState"/>: false when it is not (a break won the race), and then
    /// nothing changes. The finish retry backoff is cleared.
    /// </summary>
    public async Task<bool> TransitionAsync(DataSession session, Guid sessionId, string fromState, string state, string? pullRequestUrl, string? conflicts, string? error, CancellationToken ct)
    {
        if (!GitSessionStates.IsKnown(state)) throw new ArgumentException($"Unknown session state '{state}'.", nameof(state));
        GitColumnLimits.Require(pullRequestUrl ?? "", "pullrequesturl", GitColumnLimits.PullRequestUrl);
        await using var cmd = session.Command(
            "UPDATE meta.git_session SET state = @state, pullrequesturl = @pr, conflicts = @conflicts, lasterror = @error, finishattempts = NULL, finishretryon = NULL " +
            "WHERE sessionid = @id AND state = @from");
        cmd.AddParameter("@id", DbType.Guid, sessionId);
        cmd.AddParameter("@from", DbType.String, fromState, -1);
        cmd.AddParameter("@state", DbType.String, state, -1);
        cmd.AddParameter("@pr", DbType.String, (object?)pullRequestUrl ?? DBNull.Value, -1);
        cmd.AddParameter("@conflicts", DbType.String, (object?)conflicts ?? DBNull.Value, -1);
        cmd.AddParameter("@error", DbType.String, error is null ? DBNull.Value : GitEventLog.Truncate(error), -1);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// A refused finish: a <c>finishing</c> session goes back to <c>active</c> with the reason and the conflicts; the retry backoff is cleared. Only
    /// while no pull request URL is recorded (a session whose pull request is open is finished with it, never reopened): false otherwise, or when the
    /// session is not <c>finishing</c>, and then nothing changes.
    /// </summary>
    public async Task<bool> RefuseFinishAsync(DataSession session, Guid sessionId, string? conflicts, string error, CancellationToken ct)
    {
        await using var cmd = session.Command(
            "UPDATE meta.git_session SET state = 'active', conflicts = @conflicts, lasterror = @error, finishattempts = NULL, finishretryon = NULL " +
            "WHERE sessionid = @id AND state = 'finishing' AND pullrequesturl IS NULL");
        cmd.AddParameter("@id", DbType.Guid, sessionId);
        cmd.AddParameter("@conflicts", DbType.String, (object?)conflicts ?? DBNull.Value, -1);
        cmd.AddParameter("@error", DbType.String, GitEventLog.Truncate(error), -1);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// A cancel starts (plan X.17c): an <c>active</c> session becomes <c>cancelling</c>; it keeps the lock and queues nothing more. False when the
    /// session is not <c>active</c> (a finish, a break or another cancel won), and then nothing changes.
    /// </summary>
    public async Task<bool> BeginCancelAsync(DataSession session, Guid sessionId, CancellationToken ct)
    {
        await using var cmd = session.Command("UPDATE meta.git_session SET state = 'cancelling' WHERE sessionid = @id AND state = 'active'");
        cmd.AddParameter("@id", DbType.Guid, sessionId);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// A cancel ends (plan X.17c): a <c>cancelling</c> session becomes <paramref name="state"/> (<c>cancelled</c>, which releases the lock, or
    /// <c>active</c> again after a failure) with <paramref name="error"/> as its last error (null clears it). False when the session is not
    /// <c>cancelling</c> (broken meanwhile), and then nothing changes.
    /// </summary>
    public async Task<bool> EndCancelAsync(DataSession session, Guid sessionId, string state, string? error, CancellationToken ct)
    {
        if (state is not (GitSessionStates.Cancelled or GitSessionStates.Active))
            throw new ArgumentException($"A cancel ends as '{GitSessionStates.Cancelled}' or '{GitSessionStates.Active}', not '{state}'.", nameof(state));
        await using var cmd = session.Command("UPDATE meta.git_session SET state = @state, lasterror = @error WHERE sessionid = @id AND state = 'cancelling'");
        cmd.AddParameter("@id", DbType.Guid, sessionId);
        cmd.AddParameter("@state", DbType.String, state, -1);
        cmd.AddParameter("@error", DbType.String, error is null ? DBNull.Value : GitEventLog.Truncate(error), -1);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// The sessions that are <c>active</c> or <c>finishing</c>, oldest first (what the worker drains after a restart). A <c>cancelling</c> session
    /// is not listed: nothing of it is committed any more (plan X.17c).
    /// </summary>
    public async Task<IReadOnlyList<GitSession>> ListOpenAsync(DataSession session, CancellationToken ct)
    {
        await using var cmd = session.Command($"SELECT {Columns} FROM meta.git_session WHERE state IN ('active', 'finishing') ORDER BY startedon, sessionid");
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<GitSession>();
        while (await rd.ReadAsync(ct)) rows.Add(Read(rd));
        return rows;
    }

    /// <summary>The sessions that hold a lock (<c>active</c>, <c>finishing</c> or <c>cancelling</c>), oldest first (the lock query of plan X.17c).</summary>
    public async Task<IReadOnlyList<GitSession>> ListLockingAsync(DataSession session, CancellationToken ct)
    {
        await using var cmd = session.Command($"SELECT {Columns} FROM meta.git_session WHERE state IN {GitSessionStates.OpenSql} ORDER BY startedon, sessionid");
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<GitSession>();
        while (await rd.ReadAsync(ct)) rows.Add(Read(rd));
        return rows;
    }

    /// <summary>
    /// Sets the state and replaces <c>pullrequesturl</c>, <c>conflicts</c> and <c>lasterror</c> with the given values (null clears a column);
    /// false when there is no such session. A state that leaves <c>active</c>/<c>finishing</c> releases the lock.
    /// </summary>
    public async Task<bool> SetStateAsync(DataSession session, Guid sessionId, string state, string? pullRequestUrl, string? conflicts, string? error, CancellationToken ct)
    {
        if (!GitSessionStates.IsKnown(state)) throw new ArgumentException($"Unknown session state '{state}'.", nameof(state));
        GitColumnLimits.Require(pullRequestUrl ?? "", "pullrequesturl", GitColumnLimits.PullRequestUrl);
        await using var cmd = session.Command("UPDATE meta.git_session SET state = @state, pullrequesturl = @pr, conflicts = @conflicts, lasterror = @error WHERE sessionid = @id");
        cmd.AddParameter("@id", DbType.Guid, sessionId);
        cmd.AddParameter("@state", DbType.String, state, -1);
        cmd.AddParameter("@pr", DbType.String, (object?)pullRequestUrl ?? DBNull.Value, -1);
        cmd.AddParameter("@conflicts", DbType.String, (object?)conflicts ?? DBNull.Value, -1);
        cmd.AddParameter("@error", DbType.String, error is null ? DBNull.Value : GitEventLog.Truncate(error), -1);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// Breaks the lock: an <c>active</c>, <c>finishing</c> or <c>cancelling</c> session becomes <c>broken</c> with <paramref name="error"/>; its pull
    /// request URL and conflicts are kept. A cancel that is running then fails at its end and changes nothing (its transaction is rolled back); a
    /// cancel interrupted by a stop of the server is ended this way. False when the session is no longer open (a finish or cancel completed, or
    /// another break won), and then nothing changes.
    /// </summary>
    public async Task<bool> BreakAsync(DataSession session, Guid sessionId, string error, CancellationToken ct)
    {
        await using var cmd = session.Command(
            $"UPDATE meta.git_session SET state = 'broken', lasterror = @error WHERE sessionid = @id AND state IN {GitSessionStates.OpenSql}");
        cmd.AddParameter("@id", DbType.Guid, sessionId);
        cmd.AddParameter("@error", DbType.String, GitEventLog.Truncate(error), -1);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// The worker wrote <paramref name="commitSha"/> on the session branch: it becomes the expected parent of the next commit; the last error and
    /// the pending push are cleared. False when there is no such session.
    /// </summary>
    public async Task<bool> SetHeadCommitAsync(DataSession session, Guid sessionId, string commitSha, CancellationToken ct)
    {
        GitColumnLimits.Require(commitSha, "headcommit", GitColumnLimits.CommitSha);
        await using var cmd = session.Command("UPDATE meta.git_session SET headcommit = @head, lasterror = NULL, pushparent = NULL, pushdigest = NULL WHERE sessionid = @id");
        cmd.AddParameter("@id", DbType.Guid, sessionId);
        cmd.AddParameter("@head", DbType.String, commitSha, -1);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// Before a push: records its parent and the digest of the owned files it produces, so that a push whose answer is lost can be recognized on the
    /// branch later. Cleared by <see cref="SetHeadCommitAsync"/>. False when there is no such session.
    /// </summary>
    public async Task<bool> SetPendingPushAsync(DataSession session, Guid sessionId, string parentSha, string digest, CancellationToken ct)
    {
        GitColumnLimits.Require(parentSha, "pushparent", GitColumnLimits.CommitSha);
        GitColumnLimits.Require(digest, "pushdigest", GitColumnLimits.CommitSha);
        await using var cmd = session.Command("UPDATE meta.git_session SET pushparent = @parent, pushdigest = @digest WHERE sessionid = @id");
        cmd.AddParameter("@id", DbType.Guid, sessionId);
        cmd.AddParameter("@parent", DbType.String, parentSha, -1);
        cmd.AddParameter("@digest", DbType.String, digest, -1);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// Records the commit of the <c>{branch}-pr</c> branch of a finish: <paramref name="parentSha"/> is the main head it is built on, <paramref name="commitSha"/>
    /// its sha (null before the host has answered). False when there is no such session.
    /// </summary>
    public async Task<bool> SetPrCommitAsync(DataSession session, Guid sessionId, string parentSha, string? commitSha, CancellationToken ct)
    {
        GitColumnLimits.Require(parentSha, "prparent", GitColumnLimits.CommitSha);
        GitColumnLimits.Require(commitSha ?? "", "prcommit", GitColumnLimits.CommitSha);
        await using var cmd = session.Command("UPDATE meta.git_session SET prparent = @parent, prcommit = @commit WHERE sessionid = @id");
        cmd.AddParameter("@id", DbType.Guid, sessionId);
        cmd.AddParameter("@parent", DbType.String, parentSha, -1);
        cmd.AddParameter("@commit", DbType.String, (object?)commitSha ?? DBNull.Value, -1);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// A finish whose host could not be reached waits: its attempt count, the UTC time of its next attempt and the error the status shows. Only while
    /// the session is <c>finishing</c>: false when it is not.
    /// </summary>
    public async Task<bool> SetFinishRetryAsync(DataSession session, Guid sessionId, int attempts, DateTime retryOn, string error, CancellationToken ct)
    {
        if (retryOn.Kind != DateTimeKind.Utc) throw new ArgumentException("retryOn must be a UTC time (DateTimeKind.Utc).", nameof(retryOn));
        await using var cmd = session.Command(
            "UPDATE meta.git_session SET finishattempts = @attempts, finishretryon = @on, lasterror = @error WHERE sessionid = @id AND state = 'finishing'");
        cmd.AddParameter("@id", DbType.Guid, sessionId);
        cmd.AddParameter("@attempts", DbType.Int32, attempts);
        cmd.AddParameter("@on", DbType.DateTime2, retryOn);
        cmd.AddParameter("@error", DbType.String, GitEventLog.Truncate(error), -1);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>Sets (or, with null, clears) the last error of the session without changing its state. The text must not contain a secret.</summary>
    public async Task<bool> SetLastErrorAsync(DataSession session, Guid sessionId, string? error, CancellationToken ct)
    {
        await using var cmd = session.Command("UPDATE meta.git_session SET lasterror = @error WHERE sessionid = @id");
        cmd.AddParameter("@id", DbType.Guid, sessionId);
        cmd.AddParameter("@error", DbType.String, error is null ? DBNull.Value : GitEventLog.Truncate(error), -1);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    private static GitSession Read(DbDataReader rd) =>
        new(rd.GetGuid(0), rd.GetGuid(1), rd.GetGuid(2), DateTime.SpecifyKind(rd.GetDateTime(3), DateTimeKind.Utc), rd.GetString(4), rd.GetString(5), rd.GetString(6),
            rd.IsDBNull(7) ? null : rd.GetString(7), rd.IsDBNull(8) ? null : rd.GetString(8), rd.IsDBNull(9) ? null : rd.GetString(9),
            rd.IsDBNull(10) ? null : rd.GetString(10), rd.IsDBNull(11) ? null : rd.GetString(11), rd.IsDBNull(12) ? null : rd.GetString(12),
            !rd.IsDBNull(13) && rd.GetBoolean(13), rd.IsDBNull(14) ? null : rd.GetString(14), rd.IsDBNull(15) ? null : rd.GetString(15),
            rd.IsDBNull(16) ? 0 : rd.GetInt32(16), rd.IsDBNull(17) ? null : DateTime.SpecifyKind(rd.GetDateTime(17), DateTimeKind.Utc));
}
