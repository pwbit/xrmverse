using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin.Git.Hosts;
using Xrmd.Core.Errors;
using Xrmd.Metadata;

namespace Xrmd.Admin.Git;

/// <summary>
/// The edit session of a Git-bound solution (plan X.17b): start, status, finish and break. The lock is the unique index of
/// <c>meta.git_session</c>; the change hook (<see cref="GitChangeSink"/>) feeds the commit queue, the worker (<see cref="GitCommitProcessor"/>) drains
/// it, and <see cref="GitSessionFinisher"/> completes a finish once the queue is drained.
/// </summary>
public sealed class GitSessionService(IDbConnectionFactory factory, GitBindingStore bindings, GitSessionStore sessions, GitCommitQueueStore queue,
    GitEventLog events, OrganizationProfileStore profile, GitHostConnector connector, IGitCommitSignal signal, GitChecksService checks)
{
    private const int MaxSlugLength = 40;

    /// <summary>
    /// Starts the session of <paramref name="userId"/> on the solution. The caller has checked the privilege. 404 when the solution is not
    /// bound; 409 for a production organization, an unprotected or unconfirmed bound branch, or a session that is active already (the message
    /// names its owner and start time); 503 when the host cannot be reached. The session branch is created from the head of the bound branch.
    /// </summary>
    public async Task<object> StartAsync(Guid userId, string solution, string correlationId, CancellationToken ct)
    {
        await using var conn = await factory.OpenAsync(ct);
        var session = new DataSession(conn, null);
        var binding = await bindings.GetAsync(session, solution, ct) ?? throw GitEndpoints.NotBound(solution);
        if (await profile.GetKindAsync(session, ct) == OrganizationKinds.Production) throw ProductionRefused();
        if (await sessions.GetActiveAsync(session, binding.SolutionId, ct) is { } running) throw await ActiveAsync(session, binding, running, ct);

        var now = DateTime.UtcNow;
        var user = await UserAsync(session, userId, ct) ?? throw GitEndpoints.Conflict("The caller is not a user of the organization.");
        var slug = Slug(user.DomainName, user.FullName);
        string branch = null!, head;
        try
        {
            var client = await connector.CreateAsync(session, binding, ct);
            switch (await client.IsProtectedAsync(binding.Branch, ct))
            {
                case false: throw GitEndpoints.Conflict($"The branch '{binding.Branch}' is not protected on the host: protect {binding.Branch} first.");
                case null: throw GitEndpoints.Conflict($"Cannot start a session: the host cannot confirm that {binding.Branch} is protected.");
            }
            head = await client.BranchHeadAsync(binding.Branch, ct)
                   ?? throw GitEndpoints.Conflict($"The branch '{binding.Branch}' does not exist on the remote.");
            // The name has one-second resolution and one repository can serve several bindings: a name taken already (the same
            // person starting two sessions within a second) moves on to the next second (up to a minute ahead).
            for (var attempt = 0; ; attempt++)
            {
                branch = $"session/{slug}-{now.AddSeconds(attempt).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}";
                try
                {
                    await client.CreateBranchAsync(branch, head, ct);
                    break;
                }
                catch (GitHostConflictException)
                {
                    if (attempt >= 59 || await client.BranchHeadAsync(branch, ct) is null) throw;
                }
            }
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
            throw GitEndpoints.Conflict("The Git host refused to create the session branch: " + ex.Message);
        }

        var row = new GitSession(Guid.NewGuid(), binding.SolutionId, userId, now, branch, head, GitSessionStates.Active);
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            var inTx = new DataSession(conn, tx);
            var started = false;
            try
            {
                // The profile row lock first, as bind and unbind do: a session never starts on a binding that is going away or on an
                // organization that just became a production one.
                if (await profile.LockAndGetKindAsync(inTx, ct) == OrganizationKinds.Production) throw ProductionRefused();
                if (await bindings.GetAsync(inTx, solution, ct) is not { } current || current.SolutionId != binding.SolutionId) throw GitEndpoints.NotBound(solution);
                started = await sessions.TryStartAsync(inTx, row, ct);
                if (started)
                {
                    await events.WriteAsync(inTx, userId, GitEventKinds.SessionStart, binding.Solution, $"branch: {branch}; base: {head}", correlationId, ct);
                    await tx.CommitAsync(CancellationToken.None);
                }
            }
            catch
            {
                await RollbackAsync(tx);
                throw;
            }
            if (!started)
            {
                // On PostgreSQL the failed insert aborted the transaction: it is rolled back, nothing was written.
                await RollbackAsync(tx);
            }
        }
        // The row as the database stores it (its time has the column's precision), so that the answer equals the status read later.
        var stored = await sessions.GetAsync(session, row.SessionId, ct)
                     ?? throw await ActiveAsync(session, binding, await sessions.GetActiveAsync(session, binding.SolutionId, ct), ct);
        return await StatusOfAsync(session, binding, stored, true, ct);
    }

    /// <summary>
    /// The status of the open (<c>active</c> or <c>finishing</c>) session of the solution, else of its last session (finished or broken), so that the
    /// result of a finish (pull request, conflicts, refusal) can be read after it. <paramref name="privileged"/> (a System Administrator or a holder of
    /// <c>prvXrmvGitSession</c>) reads any session, and gets 404 when the solution is not bound or never had a session; any other caller reads only the
    /// session it owns, and gets 403 (<paramref name="denial"/>) otherwise, also when the solution is not bound or has no session: what exists is not
    /// revealed to it.
    /// </summary>
    public async Task<System.Text.Json.Nodes.JsonObject> StatusAsync(string solution, Guid callerId, bool privileged, string denial, CancellationToken ct, bool includeChecks = true)
    {
        await using var conn = await factory.OpenAsync(ct);
        var session = new DataSession(conn, null);
        var binding = await bindings.GetAsync(session, solution, ct);
        var row = binding is null ? null
            : await sessions.GetActiveAsync(session, binding.SolutionId, ct) ?? await sessions.GetLatestAsync(session, binding.SolutionId, ct);
        if (!privileged && (row is null || row.UserId != callerId))
            throw new XrmdFaultException(ErrorCodes.PrivilegeDenied, denial, StatusCodes.Status403Forbidden);
        if (binding is null) throw GitEndpoints.NotBound(solution);
        if (row is null) throw new XrmdFaultException(ErrorCodes.ObjectDoesNotExist, $"The solution '{solution}' has no Git edit session.", StatusCodes.Status404NotFound);
        return await StatusOfAsync(session, binding, row, includeChecks, ct);
    }

    /// <summary>The 403 of a finish by someone who is neither the owner of the session nor a System Administrator.</summary>
    public const string FinishDenied = "Only the owner of the edit session or a System Administrator can finish it.";

    /// <summary>
    /// Asks to finish the open session of the solution: the caller must be its owner or a System Administrator (else 403, checked before anything is
    /// revealed). The session becomes
    /// <c>finishing</c>, a final snapshot is queued and the worker is woken; once the queue is drained, <see cref="GitSessionFinisher"/> opens the pull
    /// request or reports why it cannot (the status shows the result). A session that is <c>finishing</c> already is accepted again unchanged. 404 (to an
    /// administrator) when the solution is not bound or has no open session; 409 when the newest snapshot holds a secret and no newer one is queued.
    /// </summary>
    public async Task<object> FinishAsync(Guid userId, bool isAdministrator, string solution, bool withConflicts, CancellationToken ct)
    {
        await using var conn = await factory.OpenAsync(ct);
        var session = new DataSession(conn, null);
        var binding = await bindings.GetAsync(session, solution, ct);
        var open = binding is null ? null : await sessions.GetActiveAsync(session, binding.SolutionId, ct);
        // Who may finish is checked first: a caller who may not gets 403 whether or not the solution is bound or has an open session.
        if (!isAdministrator && open?.UserId != userId)
            throw new XrmdFaultException(ErrorCodes.PrivilegeDenied, FinishDenied, StatusCodes.Status403Forbidden);
        if (binding is null) throw GitEndpoints.NotBound(solution);
        if (open is null) throw NoSession(solution);
        if (open.State == GitSessionStates.Finishing) return FinishingAgain(binding, open, withConflicts);
        if (open.State == GitSessionStates.Cancelling)
            throw GitEndpoints.Conflict($"The edit session of '{binding.Solution}' is being cancelled: it cannot be finished.");

        var rows = await queue.ListAsync(session, open.SessionId, ct);
        if (rows.Count > 0 && rows[^1].State == GitQueueStates.Held && await queue.OpenCountAsync(session, open.SessionId, ct) == 0)
            throw GitEndpoints.Conflict("Finish refused: the newest snapshot holds a secret. " + rows[^1].LastError);

        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            var inTx = new DataSession(conn, tx);
            try
            {
                if (!await sessions.BeginFinishAsync(inTx, open.SessionId, withConflicts, ct))
                {
                    await RollbackAsync(tx);
                    var now = await sessions.GetAsync(session, open.SessionId, ct);
                    return now?.State == GitSessionStates.Finishing ? FinishingAgain(binding, now, withConflicts) : throw NoSession(solution);
                }
                await queue.EnqueueWithinTransactionAsync(inTx, open.SessionId, ct);
                await tx.CommitAsync(CancellationToken.None);
            }
            catch
            {
                await RollbackAsync(tx);
                throw;
            }
        }
        signal.Notify();
        return Finishing(binding, open with { WithConflicts = withConflicts });
    }

    /// <summary>A finish of a session that is finishing already: accepted again with the same option, refused (409) with the other one.</summary>
    private static object FinishingAgain(GitBinding binding, GitSession row, bool withConflicts) =>
        row.WithConflicts == withConflicts
            ? Finishing(binding, row)
            : throw GitEndpoints.Conflict(row.WithConflicts
                ? "A finish with conflicts is already running for this session; wait for its result."
                : "A finish without conflicts is already running for this session; wait for its result, then finish with conflicts if it reports conflicts.");

    private static object Finishing(GitBinding binding, GitSession row) =>
        new { solution = binding.Solution, state = GitSessionStates.Finishing, branch = row.Branch, withConflicts = row.WithConflicts };

    /// <summary>The status of the active session of the binding, or null: what the binding status carries.</summary>
    public async Task<System.Text.Json.Nodes.JsonObject?> ActiveStatusAsync(DataSession session, GitBinding binding, CancellationToken ct) =>
        await sessions.GetActiveAsync(session, binding.SolutionId, ct) is { } active ? await StatusOfAsync(session, binding, active, true, ct) : null;

    /// <summary>
    /// Breaks the lock: the session becomes <c>broken</c>, its pending commits <c>failed</c>, the event <c>lockBreak</c> names the previous owner.
    /// The caller has checked that it is a System Administrator. The session branch stays on the host.
    /// </summary>
    public async Task<object> BreakAsync(Guid userId, string solution, string correlationId, CancellationToken ct)
    {
        await using var conn = await factory.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var session = new DataSession(conn, tx);
        try
        {
            var binding = await bindings.GetAsync(session, solution, ct) ?? throw GitEndpoints.NotBound(solution);
            var active = await sessions.GetActiveAsync(session, binding.SolutionId, ct) ?? throw NoSession(solution);
            var owner = await UserAsync(session, active.UserId, ct);
            const string reason = "The session lock was broken by an administrator.";
            // A guarded transition: a finish that completed since the read, or a concurrent break, wins; nothing is overwritten.
            if (!await sessions.BreakAsync(session, active.SessionId, reason, ct)) throw NoSession(solution);
            await queue.FailPendingAsync(session, active.SessionId, reason, ct);
            await events.WriteAsync(session, userId, GitEventKinds.LockBreak, binding.Solution,
                $"previous owner: {owner?.Name ?? active.UserId.ToString("D")} ({active.UserId:D}); branch: {active.Branch}", correlationId, ct);
            await tx.CommitAsync(CancellationToken.None);
            return new
            {
                solution = binding.Solution,
                state = GitSessionStates.Broken,
                previousOwner = owner?.Name,
                previousOwnerId = active.UserId,
                branch = active.Branch,
            };
        }
        catch
        {
            await RollbackAsync(tx);
            throw;
        }
    }

    // ---- status --------------------------------------------------------------------------------------------------------------

    private static readonly System.Text.Json.JsonSerializerOptions StatusJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>
    /// The status of a session. <paramref name="includeChecks"/> adds <c>checksRequired</c>: whether the host requires the check xrmverse-solution-checks on the
    /// bound branch (true, false, or null when it cannot tell), from a cache of 60 seconds per binding. The start, the status read and the binding status carry it; a
    /// poll that does not need it (<c>finish --wait</c>) leaves it out.
    /// </summary>
    private async Task<System.Text.Json.Nodes.JsonObject> StatusOfAsync(DataSession session, GitBinding binding, GitSession row, bool includeChecks, CancellationToken ct)
    {
        var owner = await UserAsync(session, row.UserId, ct);
        var rows = await queue.ListAsync(session, row.SessionId, ct);
        // The session's own error (a hold, a failure, a refused finish) is set and cleared at the right moments; the rows' error is the fallback (a
        // retry with a backoff records it on the row only).
        var lastError = row.LastError ?? rows.Where(r => r.LastError is not null && r.State != GitQueueStates.Done).OrderByDescending(r => r.QueueId)
            .Select(r => r.LastError).FirstOrDefault();
        var status = System.Text.Json.JsonSerializer.SerializeToNode(new
        {
            solution = binding.Solution,
            owner = owner?.Name,
            ownerId = row.UserId,
            startedOn = row.StartedOn,
            branch = row.Branch,
            baseCommit = row.BaseCommit,
            state = row.State,
            pending = rows.Count(r => r.State is GitQueueStates.Pending or GitQueueStates.Running),
            held = rows.Count(r => r.State == GitQueueStates.Held),
            failed = rows.Count(r => r.State == GitQueueStates.Failed),
            lastError,
            pullRequest = row.PullRequestUrl,
            conflicts = row.Conflicts?.Split('\n', StringSplitOptions.RemoveEmptyEntries),
            withConflicts = row.WithConflicts,
        }, StatusJson)!.AsObject();
        if (includeChecks) status["checksRequired"] = await checks.RequiredAsync(session, binding, ct);
        return status;
    }

    // ---- helpers -------------------------------------------------------------------------------------------------------------

    private async Task<XrmdFaultException> ActiveAsync(DataSession session, GitBinding binding, GitSession? active, CancellationToken ct)
    {
        if (active is null) return GitEndpoints.Conflict($"The solution '{binding.Solution}' could not be locked for an edit session: try again.");
        var owner = await UserAsync(session, active.UserId, ct);
        return GitEndpoints.Conflict(
            $"The solution '{binding.Solution}' has an edit session started by {owner?.Name ?? active.UserId.ToString("D")} on {active.StartedOn.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC.");
    }

    private static XrmdFaultException ProductionRefused() => GitEndpoints.Conflict("A production organization has no Git edit sessions.");

    private static XrmdFaultException NoSession(string solution) =>
        new(ErrorCodes.ObjectDoesNotExist, $"The solution '{solution}' has no active Git edit session.", StatusCodes.Status404NotFound);

    internal sealed record SessionUser(string FullName, string DomainName, string? Email)
    {
        public string Name => FullName.Length > 0 ? FullName : DomainName;
    }

    /// <summary>The user's full name, domain name and <c>internalemailaddress</c>, or null when there is no such user.</summary>
    internal static async Task<SessionUser?> UserAsync(DataSession s, Guid userId, CancellationToken ct)
    {
        await using var cmd = s.Command($"SELECT fullname, domainname, internalemailaddress FROM {s.DataTable("systemuser")} WHERE systemuserid = @id");
        cmd.AddParameter("@id", DbType.Guid, userId);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return null;
        return new SessionUser(rd.IsDBNull(0) ? "" : rd.GetString(0), rd.IsDBNull(1) ? "" : rd.GetString(1), rd.IsDBNull(2) ? null : rd.GetString(2));
    }

    /// <summary>The user part of a session branch: the lower-case domain name, else the full name, reduced to <c>[a-z0-9-]</c> (runs of other characters become one '-'), at most 40; "user" when nothing is left.</summary>
    internal static string Slug(string? domainName, string? fullName)
    {
        var source = string.IsNullOrWhiteSpace(domainName) ? fullName ?? "" : domainName;
        var sb = new StringBuilder();
        foreach (var c in source.ToLowerInvariant())
        {
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-') sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var slug = sb.ToString().Trim('-');
        if (slug.Length > MaxSlugLength) slug = slug[..MaxSlugLength].TrimEnd('-');
        return slug.Length == 0 ? "user" : slug;
    }

    private static async Task RollbackAsync(DbTransaction tx)
    {
        try
        {
            await tx.RollbackAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            // The transaction is already gone: nothing is committed.
        }
    }
}
