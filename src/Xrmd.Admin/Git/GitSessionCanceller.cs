using System.Data.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.Errors;
using Xrmd.Core.Solutions;
using Xrmd.Security;
using Xrmd.Solution;

namespace Xrmd.Admin.Git;

/// <summary>
/// The plan of a cancel changed since it was shown (main moved, the organization changed, a data loss was not confirmed): nothing was changed,
/// and <see cref="Plan"/> is the fresh one to show and confirm again (409).
/// </summary>
public sealed class GitCancelPlanChangedException(string message, GitCancelPlan plan) : Exception(message)
{
    public GitCancelPlan Plan { get; } = plan;
}

/// <summary>
/// The cancel of an edit session (plan X.17c, rule R2): restores the organization to the version of the solution on the bound branch. The owner of
/// the session or a System Administrator; the session must be <c>active</c> (a <c>finishing</c> one cannot be cancelled: 409).
/// <list type="number">
/// <item>The plan is made again (<see cref="GitCancelPlanner"/>) and must be the one the caller saw: when <c>mainCommit</c> is given it must be main's
/// head, and every data loss must be in <c>expectedDataLoss</c> (<see cref="DataLossGuard.DemandExpected"/>; <c>[]</c> when the plan drops none).
/// Otherwise 409 with the fresh plan, and nothing changes.</item>
/// <item>The session becomes <c>cancelling</c> (it keeps the lock; nobody but the cancel changes its components; nothing more is queued) and its
/// pending commits are dropped (<c>done</c> without a commit). The plan is made once more: a different one goes back to <c>active</c> with 409.</item>
/// <item>Before that, under the cancel's caller scope of this session: the import's own checks (<c>prvImportCustomization</c>, its plan) and the
/// lock of every other open session holding a component the import or the deletes change (409 naming that session; nothing changes).</item>
/// <item>In one transaction, under the cancel's caller scope (<see cref="GitCallerKind.Cancel"/> with this session, so this session's lock does not
/// refuse the cancel's own writes, while another session's lock does): main's solution file is imported with overwrite as the caller; the deletes are planned again under the locks, their data loss demanded
/// again, and run as the caller; the components main lacks leave the solution; the session becomes <c>cancelled</c> (the lock is released) and the
/// event <c>cancel</c> records the counts (never any content).</item>
/// </list>
/// A failure rolls the transaction back and puts the session back to <c>active</c> with a fixed last error, an event <c>cancel</c> naming the
/// failure, and one pending commit (so that the session branch catches up with what was dropped). The session branch is never deleted.
/// </summary>
public sealed class GitSessionCanceller(IDbConnectionFactory factory, GitBindingStore bindings, GitSessionStore sessions, GitCommitQueueStore queue,
    GitEventLog events, GitCancelPlanner planner, SolutionImporter importer, ComponentRemover remover, SolutionComponentTracker tracker,
    IGitCommitSignal signal, ILogger<GitSessionCanceller> logger)
{
    /// <summary>The 403 of the cancel and of its plan.</summary>
    public const string CancelDenied = "Cancelling a Git edit session requires being its owner or the System Administrator role.";

    /// <summary>The last error of a session whose cancel failed.</summary>
    public const string FailedError = "Cancel failed: the organization was not changed. See the server log; cancel again, or break the session.";

    /// <summary>The last error of a session whose cancel was refused because its plan changed after the cancel started.</summary>
    public const string PlanChangedError = "Cancel refused: the plan changed while the cancel started; nothing was changed. Review the plan and cancel again.";

    /// <summary>Test seam: runs in the cancel's transaction after the import, before the deletes; it may throw to simulate a failure.</summary>
    internal Func<Task>? BeforeDeletes { get; set; }

    /// <summary>The plan of a cancel of the solution's session, for the owner or a System Administrator (see the class).</summary>
    public async Task<GitCancelPlan> PlanAsync(Caller caller, bool isAdministrator, string solution, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var conn = await factory.OpenAsync(ct);
        var s = new DataSession(conn, null);
        var (binding, _) = await ActiveSessionAsync(s, caller, isAdministrator, solution, ct);
        return await planner.PlanAsync(s, binding, ct);
    }

    /// <summary>
    /// Cancels the solution's session (see the class). <paramref name="expected"/> is the data loss the caller confirms (required: empty when the
    /// plan drops no data); <paramref name="mainCommit"/>, when given, the main commit of the plan the caller saw.
    /// </summary>
    /// <exception cref="GitCancelPlanChangedException">The plan is not the one confirmed: nothing was changed.</exception>
    /// <exception cref="XrmdFaultException">403, 404 (not bound, no open session), 409 (not <c>active</c>, the host refuses), 503 (host
    /// unreachable); the faults of the import and of the deletes (the session is then <c>active</c> again).</exception>
    public async Task<GitCancelPlan> CancelAsync(Caller caller, bool isAdministrator, string solution, IReadOnlyCollection<DataLossKey> expected,
        string? mainCommit, string correlationId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(expected);
        await using var conn = await factory.OpenAsync(ct);
        var s = new DataSession(conn, null);
        var (binding, open) = await ActiveSessionAsync(s, caller, isAdministrator, solution, ct);
        var what = $"The cancel of the edit session of '{binding.Solution}'";

        // 1. The plan the caller confirmed, made again: anything else changes nothing.
        var shown = await planner.PrepareAsync(s, binding, ct);
        Demand(shown.Plan, expected, mainCommit, what);
        var options = new ImportOptions(null, OverwriteUnmanagedCustomizations: true, PublishWorkflows: false);
        // The checks of the import and of the deletes before the state changes, under this session's cancel scope (final review I1, I3): a caller
        // without prvImportCustomization (403), or a component another session locks (409: the cancel never overwrites or deletes the
        // components of another user's session), is refused while nothing has changed. The change hook checks every write again.
        using (GitCallerScope.Begin(caller.UserId, GitCallerKind.Cancel, open.SessionId))
        {
            await importer.DemandImportableAsync(caller, shown.MainPackage, options, ct);
            if (shown.Ordered.Count > 0)
                await tracker.DemandImportAllowedAsync(s, binding.Solution, shown.Ordered.Select(c => c.Id).ToList(), [], ct);
        }

        // 2. Cancelling: the lock stays, nothing more is committed.
        await InTransactionAsync(conn, async tx =>
        {
            if (!await sessions.BeginCancelAsync(tx, open.SessionId, ct))
                throw GitEndpoints.Conflict($"The edit session of '{binding.Solution}' changed meanwhile (a finish, a break or another cancel); nothing was changed.");
            await queue.DropPendingAsync(tx, open.SessionId, ct);
        });

        try
        {
            // Nobody but the cancel changes the solution's components from here: the plan made now is the one applied.
            var work = await planner.PrepareAsync(s, binding, ct);
            if (!work.Plan.SameAs(shown.Plan))
                throw new GitCancelPlanChangedException($"{what} was refused: its plan changed while the cancel started. Nothing was changed; review the plan and cancel again.", work.Plan);

            var applied = work.Plan;
            using (GitCallerScope.Begin(caller.UserId, GitCallerKind.Cancel, open.SessionId))
            {
                await importer.ImportThenAsync(caller, work.MainPackage, options,
                    async (tx, c) =>
                    {
                        if (BeforeDeletes is { } hook) await hook();
                        var (ordered, deleted, kept, losses) = await planner.DeletionAsync(tx, binding, work.Removed, locked: true, c);
                        var fresh = work.Plan with { Deleted = deleted, Kept = [.. kept, .. work.Plan.Kept.Where(IsUnresolved)], DataLoss = losses };
                        if (!ordered.ToHashSet().SetEquals(work.Ordered))
                            throw new GitCancelPlanChangedException($"{what} was refused: what it deletes changed since its plan. Nothing was changed; review the plan and cancel again.", fresh);
                        try
                        {
                            DataLossGuard.DemandExpected(losses, expected, what, "cancel");
                        }
                        catch (XrmdFaultException ex)
                        {
                            throw new GitCancelPlanChangedException(ex.Message, fresh);
                        }
                        await remover.ExecuteAsync(tx, caller, ordered, c);
                        foreach (var (type, id) in work.Removed) await tracker.RemoveAsync(tx, binding.SolutionId, type, id, c);
                        if (!await sessions.EndCancelAsync(tx, open.SessionId, GitSessionStates.Cancelled, null, c))
                            throw GitEndpoints.Conflict($"The edit session of '{binding.Solution}' was broken while it was being cancelled; nothing was changed.");
                        await events.WriteAsync(tx, caller.UserId, GitEventKinds.Cancel, binding.Solution,
                            $"main: {work.Plan.MainCommit}; restored: {work.Plan.Restored.Count}; changed: {work.Plan.Changed.Count}; deleted: {deleted.Count}; " +
                            $"kept: {fresh.Kept.Count}; dataLoss: {losses.Count}; branch: {open.Branch}", correlationId, c);
                        applied = fresh;
                    }, ct);
            }
            logger.LogInformation("The Git edit session {SessionId} of {Solution} was cancelled: the organization holds the version of {Commit}.",
                open.SessionId, binding.Solution, work.Plan.MainCommit);
            return applied;
        }
        catch (GitCancelPlanChangedException)
        {
            await BackToActiveAsync(conn, caller, binding, open, PlanChangedError, "refused: the plan changed", correlationId);
            throw;
        }
        catch (Exception ex)
        {
            var category = ex is OperationCanceledException ? "interrupted" : ex is XrmdFaultException ? "refused" : "unexpected error";
            logger.LogError(ex, "The cancel of the Git edit session {SessionId} of {Solution} failed ({Category}).", open.SessionId, binding.Solution, category);
            await BackToActiveAsync(conn, caller, binding, open, FailedError, "failed: " + category, correlationId);
            if (ex is XrmdFaultException or OperationCanceledException) throw;
            throw new XrmdFaultException(ErrorCodes.Unexpected, FailedError, StatusCodes.Status500InternalServerError);
        }
    }

    private static bool IsUnresolved(CascadeKept kept) => kept.Reason == GitCancelPlanner.NotFound;

    private static void Demand(GitCancelPlan plan, IReadOnlyCollection<DataLossKey> expected, string? mainCommit, string what)
    {
        if (mainCommit is { Length: > 0 } && !string.Equals(mainCommit, plan.MainCommit, StringComparison.OrdinalIgnoreCase))
            throw new GitCancelPlanChangedException(
                $"{what} was refused: the bound branch moved since its plan (from {mainCommit} to {plan.MainCommit}). Nothing was changed; review the plan and cancel again.", plan);
        try
        {
            DataLossGuard.DemandExpected(plan.DataLoss, expected, what, "cancel");
        }
        catch (XrmdFaultException ex)
        {
            throw new GitCancelPlanChangedException(ex.Message, plan);
        }
    }

    /// <summary>The binding and the open session of the solution, for its owner or a System Administrator; the session must be <c>active</c>.</summary>
    private async Task<(GitBinding Binding, GitSession Session)> ActiveSessionAsync(DataSession s, Caller caller, bool isAdministrator, string solution, CancellationToken ct)
    {
        var binding = await bindings.GetAsync(s, solution, ct);
        var open = binding is null ? null : await sessions.GetActiveAsync(s, binding.SolutionId, ct);
        // Who may cancel is checked first: a caller who may not gets 403 whether or not the solution is bound or has an open session.
        if (!isAdministrator && open?.UserId != caller.UserId)
            throw new XrmdFaultException(ErrorCodes.PrivilegeDenied, CancelDenied, StatusCodes.Status403Forbidden);
        if (binding is null) throw GitEndpoints.NotBound(solution);
        if (open is null)
            throw new XrmdFaultException(ErrorCodes.ObjectDoesNotExist, $"The solution '{solution}' has no active Git edit session.", StatusCodes.Status404NotFound);
        return open.State switch
        {
            GitSessionStates.Active => (binding, open),
            GitSessionStates.Finishing => throw GitEndpoints.Conflict(
                $"The edit session of '{binding.Solution}' is finishing: it cannot be cancelled. Wait for the result of the finish, or break the session."),
            _ => throw GitEndpoints.Conflict(
                $"The edit session of '{binding.Solution}' is being cancelled already. If no cancel is running (the server stopped during one), break the session."),
        };
    }

    /// <summary>A refused or failed cancel: the session is <c>active</c> again with <paramref name="error"/>, one pending commit and an event.</summary>
    private async Task BackToActiveAsync(DbConnection conn, Caller caller, GitBinding binding, GitSession open, string error, string detail, string correlationId)
    {
        try
        {
            var queued = false;
            await InTransactionAsync(conn, async tx =>
            {
                if (!await sessions.EndCancelAsync(tx, open.SessionId, GitSessionStates.Active, error, CancellationToken.None)) return; // broken meanwhile
                // The pending commits were dropped when the cancel started: the organization is unchanged, so the branch catches up with it.
                queued = await queue.EnqueueWithinTransactionAsync(tx, open.SessionId, CancellationToken.None);
                await events.WriteAsync(tx, caller.UserId, GitEventKinds.Cancel, binding.Solution, detail, correlationId, CancellationToken.None);
            });
            if (queued) signal.Notify();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            // The session stays cancelling: a break ends it. The cause of the failure is what the caller sees.
            logger.LogError(ex, "The Git edit session {SessionId} could not be put back to active after its cancel failed; break it to release the lock.", open.SessionId);
        }
    }

    private static async Task InTransactionAsync(DbConnection conn, Func<DataSession, Task> work)
    {
        await using var tx = await conn.BeginTransactionAsync(CancellationToken.None);
        try
        {
            await work(new DataSession(conn, tx));
            await tx.CommitAsync(CancellationToken.None);
        }
        catch
        {
            try { await tx.RollbackAsync(CancellationToken.None); }
            catch (Exception ex) when (ex is DbException or InvalidOperationException) { }
            throw;
        }
    }
}
