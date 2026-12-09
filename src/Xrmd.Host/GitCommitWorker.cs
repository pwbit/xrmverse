using Xrmd.Abstractions;
using Xrmd.Admin.Git;

namespace Xrmd.Host;

/// <summary>
/// The in-process signal of the Git change hook (<see cref="IGitCommitSignal"/>): a change queued a commit, the worker should look now. It is only a
/// hint (the hook fires before the change's transaction commits), so the worker also polls every <see cref="GitCommitWorker.PollInterval"/>.
/// Several notifications before the worker looks count as one.
/// </summary>
public sealed class GitCommitWakeup : IGitCommitSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Notify()
    {
        try
        {
            if (_signal.CurrentCount == 0) _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Signalled already.
        }
    }

    /// <summary>Waits until <see cref="Notify"/> is called or <paramref name="timeout"/> has passed on <paramref name="time"/>; true when signalled.</summary>
    public async Task<bool> WaitAsync(TimeSpan timeout, TimeProvider time, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var signalled = _signal.WaitAsync(cts.Token);
        var delay = Task.Delay(timeout, time, cts.Token);
        var first = await Task.WhenAny(signalled, delay);
        await cts.CancelAsync();
        ct.ThrowIfCancellationRequested();
        if (first == signalled) return true;
        // The delay won; the signal may have been taken in the same instant: keep it for the next wait.
        try
        {
            await signalled;
            Notify();
        }
        catch (OperationCanceledException)
        {
        }
        return false;
    }
}

/// <summary>
/// The commit worker of the Git edit sessions (plan X.17b): at its start it puts back the rows a stopped worker left running
/// (<see cref="GitCommitProcessor.RecoverAsync"/>, right because one process serves an organization database, the instance lock), then runs a pass
/// (<see cref="GitCommitProcessor.RunOnceAsync"/>) every <see cref="PollInterval"/> and whenever the change hook signals. Idle when
/// <c>Git:CommitWorkerEnabled</c> is false or the host has no organization database, and while a migration holds the organization. Stopping
/// cancels the pass: the row being pushed stays <c>running</c> and is taken again after the next start.
/// </summary>
public sealed class GitCommitWorker(Func<GitCommitProcessor> processor, GitCommitWakeup wakeup, bool enabled, ILogger<GitCommitWorker> logger,
    TimeProvider time, IMigrationLock? migrationLock = null) : BackgroundService
{
    /// <summary>How often the worker looks at the queue without a signal.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    /// <summary>The setting that turns the worker off (default on).</summary>
    public const string EnabledSetting = "Git:CommitWorkerEnabled";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!enabled) return;
        try
        {
            var worker = processor();
            await RecoverAsync(worker, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                // Migration plan M3 (R4): no background write while the organization is locked for a migration.
                if (migrationLock?.ActiveRunId is null)
                {
                    try
                    {
                        await worker.RunOnceAsync(stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "The Git commit worker pass failed; it runs again in {Interval}.", PollInterval);
                    }
                }
                await wakeup.WaitAsync(PollInterval, time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task RecoverAsync(GitCommitProcessor worker, CancellationToken ct)
    {
        // The recovery must run before the first pass: retried until the database answers.
        while (true)
        {
            try
            {
                var recovered = await worker.RecoverAsync(ct);
                if (recovered > 0) logger.LogInformation("The Git commit worker put {Count} interrupted commit(s) back in the queue.", recovered);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The Git commit worker could not recover its interrupted commits; it tries again in {Interval}.", PollInterval);
                await Task.Delay(PollInterval, time, ct);
            }
        }
    }
}
