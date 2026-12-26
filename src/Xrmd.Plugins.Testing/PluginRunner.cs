namespace Xrmd.Plugins.Testing;

/// <summary>
/// Runs a native plug-in as the server runs it (S.4c, Decision 4): on the thread pool, with a token cancelled at the timeout, and
/// then checks the values it left in the context (<see cref="PluginValues.Check(PluginContext)"/>).
/// </summary>
public static class PluginRunner
{
    /// <summary>The timeout of a run when none is given: the server's default time limit of a step.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);

    private const string NoTaskMessage =
        "ExecuteAsync returned null instead of a task; return Task.CompletedTask when there is nothing to wait for.";

    private const string TimeoutMessage = "The plug-in execution failed because the operation has timed-out at the Sandbox Host.";

    /// <summary>Runs <paramref name="plugin"/> once with <paramref name="context"/>.</summary>
    /// <param name="plugin">The plug-in.</param>
    /// <param name="context">The context, such as one <see cref="PluginContextBuilder.Build"/> gives.</param>
    /// <param name="timeout">How long the run may take; null for <see cref="DefaultTimeout"/>.</param>
    /// <returns>A task that completes when the plug-in has run and its values are checked.</returns>
    /// <exception cref="InvalidOperationException"><see cref="IXrmPlugin.ExecuteAsync"/> returned null.</exception>
    /// <exception cref="TimeoutException">The run took longer than <paramref name="timeout"/>; thrown at the timeout, also when the
    /// plug-in ignores its token.</exception>
    /// <exception cref="PluginException">The plug-in left a value the server refuses in the context.</exception>
    /// <remarks>An exception of the plug-in itself is thrown unchanged. After a <see cref="TimeoutException"/> the plug-in may keep
    /// running and changing <paramref name="context"/>.</remarks>
    public static async Task RunAsync(IXrmPlugin plugin, PluginContext context, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        ArgumentNullException.ThrowIfNull(context);
        var limit = timeout ?? DefaultTimeout;
        using var source = new CancellationTokenSource();
        var token = source.Token;
        var work = Task.Run(() => plugin.ExecuteAsync(context, token) ?? throw new InvalidOperationException(NoTaskMessage),
            CancellationToken.None);
        using (var delayCancel = new CancellationTokenSource())
        {
            var delay = Task.Delay(limit, delayCancel.Token);
            source.CancelAfter(limit);
            if (await Task.WhenAny(work, delay).ConfigureAwait(false) != work)
            {
                await source.CancelAsync().ConfigureAwait(false);
                // The plug-in's thread cannot be stopped; a late failure is observed and dropped.
                _ = work.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
                throw new TimeoutException(TimeoutMessage);
            }

            await delayCancel.CancelAsync().ConfigureAwait(false);
        }

        try
        {
            await work.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The plug-in gave up on its token at the timeout.
            throw new TimeoutException(TimeoutMessage);
        }

        PluginValues.Check(context);
    }

    /// <summary>Runs a new instance of <typeparamref name="TPlugin"/> once with <paramref name="context"/>, as the server creates one per run.</summary>
    /// <typeparam name="TPlugin">The plug-in type, with a public parameterless constructor.</typeparam>
    /// <param name="context">The context, such as one <see cref="PluginContextBuilder.Build"/> gives.</param>
    /// <param name="timeout">How long the run may take; null for <see cref="DefaultTimeout"/>.</param>
    /// <returns>A task that completes when the plug-in has run and its values are checked.</returns>
    public static Task RunAsync<TPlugin>(PluginContext context, TimeSpan? timeout = null)
        where TPlugin : IXrmPlugin, new() =>
        RunAsync(new TPlugin(), context, timeout);
}
