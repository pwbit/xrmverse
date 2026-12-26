using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;
using Xrmd.Pipeline.Registration;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Plugins;

namespace Xrmd.Pipeline.Native;

/// <summary>
/// The plug-in step host of native plug-ins (S.4a, Decision 10), reached through <see cref="PluginStepRouter"/> for a step whose
/// assembly is native, in both kinds of organization. Per run: resolves the step's type (<see cref="NativePluginLoader"/>), creates a
/// new instance with its public parameterless constructor, lends it the view of the step's context
/// (<see cref="NativeContextView.Lend"/>), runs <see cref="IXrmPlugin.ExecuteAsync"/> on the thread pool with a token cancelled at
/// <see cref="PipelineOptions.PluginTimeout"/>, revokes its record services and reads the view back
/// (<see cref="NativeContextView.Return"/>). The logger keeps the <see cref="PipelineExecutor"/> category.
/// </summary>
public sealed class NativePluginStepHost(NativePluginLoader loader, StepRegistry registry, IPipelineCore core,
    IOptions<PipelineOptions> options, ILogger<PipelineExecutor>? logger = null) : IPluginStepHost
{
    /// <summary>How long a step waits for a nested call of its (ended) plug-in before going on, as for SDK plug-ins.</summary>
    private static readonly TimeSpan RevocationDrainTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The message of the failure of a plug-in whose <see cref="IXrmPlugin.ExecuteAsync"/> returned null.</summary>
    internal const string NoTaskMessage =
        "ExecuteAsync returned null instead of a task; return Task.CompletedTask when there is nothing to wait for.";

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger<PipelineExecutor>.Instance;

    /// <summary>The pipeline core the record services run non-pipeline messages and resolve SYSTEM with (S.4a, Decision 11).</summary>
    internal IPipelineCore Core => core;

    /// <inheritdoc />
    public async Task<PluginStepOutcome> RunAsync(PipelineExecutor executor, PluginStep step, StepContext context, DataSession session,
        IChainMirror mirror, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(session);
        var log = new NativePluginLog();
        var start = DateTime.UtcNow;
        var watch = Stopwatch.StartNew();
        PluginExecutionException? failure = null;
        PluginContext? view = null;
        var completed = false;
        // The plug-in's token: cancelled at the timeout, with the request, and when the run ends; its record services work only
        // while it is not cancelled.
        using var plugin = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var services = RecordServices(executor, context, session, mirror, () => view, plugin.Token);
        try
        {
            IXrmPlugin instance;
            try
            {
                instance = await CreateAsync(step, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The plug-in could not be loaded or created (not native, refused, missing type, a constructor that threw...).
                failure = PluginExecutionException.LoadFailure(step.TypeName,
                    ex is TargetInvocationException { InnerException: { } inner } ? inner : ex);
                return Outcome(log, failure, start, watch);
            }

            ReadHeld(executor, mirror, context);
            view = NativeContextView.Lend(context, step, services.Records, services.System, log);
            (failure, completed) = await RunPluginAsync(instance, view, step.TypeName, plugin, ct);
        }
        finally
        {
            await plugin.CancelAsync();
            if (!await services.RevokeAsync(RevocationDrainTimeout))
                _logger.LogWarning("A nested call of step {StepId} ({StepName}) was still running {Seconds} s after its plug-in ended.",
                    step.Id, step.Name, RevocationDrainTimeout.TotalSeconds);
        }

        // A plug-in that timed out may still be changing its view on its own thread: its view is not read back (the step fails).
        if (completed)
        {
            try
            {
                NativeContextView.Return(view, context);
                WriteTwins(executor, mirror, context);
            }
            catch (Exception ex) when (failure is null)
            {
                failure = NativeErrorMap.Map(ex, step.TypeName);
            }
            catch (Exception) when (failure is not null)
            {
                // The plug-in's own failure is the step's.
            }
        }

        return Outcome(log, failure, start, watch);
    }

    /// <summary>
    /// Runs the plug-in on the thread pool; the failure (null when it succeeded) and whether it ended before the timeout. A request
    /// cancellation is rethrown.
    /// </summary>
    private async Task<(PluginExecutionException? Failure, bool Completed)> RunPluginAsync(IXrmPlugin instance, PluginContext view,
        string typeName, CancellationTokenSource plugin, CancellationToken ct)
    {
        var timeout = options.Value.PluginTimeout;
        var token = plugin.Token;
        // A null task would end as a cancelled one: it fails the step with a text that says what happened.
        var work = Task.Run(() => instance.ExecuteAsync(view, token) ?? throw new InvalidOperationException(NoTaskMessage),
            CancellationToken.None);
        using var delayCancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delay = Task.Delay(timeout, delayCancel.Token);
        plugin.CancelAfter(timeout);

        var first = await Task.WhenAny(work, delay).ConfigureAwait(false);
        if (first != work)
        {
            // The plug-in's thread cannot be stopped; a late failure is observed and dropped, also when the request was cancelled.
            _ = work.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            ct.ThrowIfCancellationRequested();
            return (NativeErrorMap.Timeout(), false);
        }

        await delayCancel.CancelAsync();
        try
        {
            await work.ConfigureAwait(false);
            return (null, true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The plug-in gave up on its token at the timeout.
            return (NativeErrorMap.Timeout(), true);
        }
        catch (Exception ex)
        {
            return (NativeErrorMap.Map(ex, typeName), true);
        }
    }

    private async Task<IXrmPlugin> CreateAsync(PluginStep step, CancellationToken ct)
    {
        var type = await loader.ResolveAsync(step.AssemblyId, step.AssemblyVersion, step.TypeName,
            c => registry.GetAssemblyContentAsync(step.AssemblyId, c), ct);
        // A new instance per execution, as for SDK plug-ins; only a public parameterless constructor.
        return (IXrmPlugin)Activator.CreateInstance(type)!;
    }

    /// <summary>
    /// The record services of one run (S.4a, Decision 11): <c>Records</c> acts as the user of the step (as SYSTEM when the step runs
    /// for nobody in particular, an internal run), <c>RecordsAsSystem</c> as SYSTEM (resolved once, on first use), both through one
    /// <see cref="NativeCallGate"/> on <paramref name="pluginToken"/>; the revocation is the gate's. Before each call the running view
    /// is read into the model and after it the model is written into the view.
    /// </summary>
    private NativeRunServices RecordServices(PipelineExecutor executor, StepContext context, DataSession session,
        IChainMirror mirror, Func<PluginContext?> view, CancellationToken pluginToken)
    {
        var gate = new NativeCallGate(pluginToken);
        Caller? system = null;
        // The calls run one at a time (the gate), so SYSTEM is resolved once.
        async Task<Caller> SystemAsync(CancellationToken c) =>
            system ??= await core.ResolveUserAsync(await core.SystemUserIdAsync(session, c), session, c);
        Func<CancellationToken, Task<Caller>> user = context.UserId == Guid.Empty
            ? SystemAsync
            : _ => Task.FromResult(new Caller(context.UserId, context.BusinessUnitId));

        void Before()
        {
            if (view() is not { } running) return;
            NativeContextView.Return(running, context);
            WriteTwins(executor, mirror, context);
        }

        void After()
        {
            if (view() is not { } running) return;
            ReadHeld(executor, mirror, context);
            NativeContextView.Refresh(running, context);
        }

        return new NativeRunServices(
            new NativeRecordService(executor, core, context, mirror, session, user, gate, Before, After),
            new NativeRecordService(executor, core, context, mirror, session, SystemAsync, gate, Before, After),
            gate.RevokeAsync);
    }

    /// <summary>
    /// A level of the chain whose request the core holds (a custom API's main operation, stage 30) is read into the model before the
    /// view is lent or refreshed, as the SDK lend does (S.4b, Decision 4); nothing on an edge without twins.
    /// </summary>
    private static void ReadHeld(PipelineExecutor executor, IChainMirror mirror, StepContext context) =>
        executor.Edge.SyncHeld(mirror, context);

    /// <summary>
    /// What the plug-in wrote in the model's parameters reaches their twins in the chain (the caller's SDK parameters, its Target in
    /// place, and the request the core holds), once the view is read back, as after a real-time workflow (S.4b, Decision 4); nothing
    /// on an edge without twins.
    /// </summary>
    private static void WriteTwins(PipelineExecutor executor, IChainMirror mirror, StepContext context)
    {
        var edge = executor.Edge;
        foreach (var bag in new[] { context.InputParameters, context.OutputParameters, context.SharedVariables })
            if (edge.HasTwin(mirror, bag)) edge.WriteOut(mirror, bag);
    }

    private static PluginStepOutcome Outcome(NativePluginLog log, PluginExecutionException? failure, DateTime start, Stopwatch watch)
    {
        watch.Stop();
        return new PluginStepOutcome(log.Text, failure, start, (int)Math.Min(int.MaxValue, watch.ElapsedMilliseconds));
    }
}

/// <summary>
/// The record services of one native plug-in run (S.4a, Decision 11) and their revocation: <paramref name="Revoke"/> waits at most its
/// timeout for a call in flight and is false when one was still running.
/// </summary>
internal sealed record NativeRunServices(IRecordService Records, IRecordService System, Func<TimeSpan, Task<bool>> Revoke)
{
    public Task<bool> RevokeAsync(TimeSpan timeout) => Revoke(timeout);
}

/// <summary>A record service that refuses every call: the services of a view lent outside a run (S.4a, Decision 11).</summary>
internal sealed class UnavailableRecordService : IRecordService
{
    public static readonly UnavailableRecordService Instance = new();

    private static Task Refused() => Refused<bool>();

    private static Task<T> Refused<T>() =>
        Task.FromException<T>(new RecordServiceException(ErrorCodes.UnexpectedPluginException, "The record service is not available."));

    public Task<Guid> CreateAsync(Xrmd.Plugins.Record record, CancellationToken cancellationToken = default) => Refused<Guid>();

    public Task<Xrmd.Plugins.Record> RetrieveAsync(string tableName, Guid id, IEnumerable<string>? columns,
        CancellationToken cancellationToken = default) => Refused<Xrmd.Plugins.Record>();

    public Task UpdateAsync(Xrmd.Plugins.Record record, CancellationToken cancellationToken = default) => Refused();

    public Task DeleteAsync(string tableName, Guid id, CancellationToken cancellationToken = default) => Refused();

    public Task AssociateAsync(RecordRef record, string relationship, IEnumerable<RecordRef> related,
        CancellationToken cancellationToken = default) => Refused();

    public Task DisassociateAsync(RecordRef record, string relationship, IEnumerable<RecordRef> related,
        CancellationToken cancellationToken = default) => Refused();

    public Task<RecordList> QueryAsync(string fetchXml, CancellationToken cancellationToken = default) => Refused<RecordList>();

    public Task<RecordList> QueryAsync(Xrmd.Plugins.Query query, CancellationToken cancellationToken = default) => Refused<RecordList>();

    public Task<Xrmd.Plugins.ParameterBag> ExecuteAsync(string message, Xrmd.Plugins.ParameterBag input,
        CancellationToken cancellationToken = default) => Refused<Xrmd.Plugins.ParameterBag>();
}
