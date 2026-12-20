using System.Diagnostics;
using System.Reflection;
using System.ServiceModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;
using Xrmd.Pipeline.Registration;

namespace Xrmd.Pipeline.Sandbox;

/// <summary>Instantiates plug-ins and runs them on the thread pool with a timeout, mapping exceptions to faults.</summary>
public sealed class PluginRunner(PipelineOptions options)
{
    private const int ManagedApplicationHResult = unchecked((int)0x80131500);

    /// <summary>Creates the plug-in with the constructor <c>(string, string)</c>, else <c>(string)</c>, else the default one.</summary>
    /// <exception cref="XrmdFaultException">400 when the type has no supported constructor.</exception>
    /// <exception cref="PluginExecutionException">The constructor threw (mapped as an exception from <c>Execute</c>).</exception>
    public IPlugin CreateInstance(Type type, string? unsecureConfig, string? secureConfig)
    {
        object? instance;
        try
        {
            var two = type.GetConstructor([typeof(string), typeof(string)]);
            if (two is not null) instance = two.Invoke([unsecureConfig, secureConfig]);
            else
            {
                var one = type.GetConstructor([typeof(string)]);
                if (one is not null) instance = one.Invoke([unsecureConfig]);
                else
                {
                    var none = type.GetConstructor(Type.EmptyTypes)
                        ?? throw new XrmdFaultException(ErrorCodes.InvalidArgument,
                            $"Type '{type.FullName}' has no supported constructor.", 400);
                    instance = none.Invoke(null);
                }
            }
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw Map(ex.InnerException, type.FullName ?? type.Name);
        }

        return (IPlugin)instance;
    }

    /// <summary>Runs <c>plugin.Execute(provider)</c> on a pool thread; throws <see cref="PluginExecutionException"/> on failure or timeout.</summary>
    public async Task RunAsync(IPlugin plugin, IServiceProvider provider, string typeName, CancellationToken ct)
    {
        var work = Task.Run(() => plugin.Execute(provider), CancellationToken.None);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delay = Task.Delay(options.PluginTimeout, timeoutCts.Token);

        var first = await Task.WhenAny(work, delay).ConfigureAwait(false);
        if (first != work)
        {
            ct.ThrowIfCancellationRequested();
            // The plug-in thread cannot be aborted; make sure a late failure is observed.
            _ = work.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw new PluginExecutionException(new XrmdFaultException(ErrorCodes.UnexpectedPluginException,
                "The plug-in execution failed because the operation has timed-out at the Sandbox Host.", 500), true);
        }

        timeoutCts.Cancel();
        try
        {
            await work.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw Map(ex, typeName);
        }
    }

    /// <summary>
    /// The fault of an intentional abort (<see cref="InvalidPluginExecutionException"/> semantics): forwards to
    /// <see cref="PluginExecutionException.Aborted"/>, which holds it on the model (S.2i3a, Decision 5).
    /// </summary>
    public static XrmdFaultException Aborted(string message, int code = ErrorCodes.ISVAborted) =>
        PluginExecutionException.Aborted(message, code);

    /// <summary>
    /// Maps an exception thrown by plug-in code: <see cref="InvalidPluginExecutionException"/> → 400 (its code, else
    /// ISVAborted) and <see cref="FaultException{OrganizationServiceFault}"/> → 400 with the fault's code, both expected;
    /// anything else → unexpected 500 <c>0x80040224</c>.
    /// </summary>
    public static PluginExecutionException Map(Exception ex, string typeName)
    {
        var detail = ex.ToString();
        switch (ex)
        {
            case InvalidPluginExecutionException invalid:
                // Without an explicit code ErrorCode is 0 or the default exception HResult (COR_E_APPLICATION).
                var code = invalid.ErrorCode is 0 or ManagedApplicationHResult ? ErrorCodes.ISVAborted : invalid.ErrorCode;
                return new PluginExecutionException(Aborted(invalid.Message, code), false, detail);
            case FaultException<OrganizationServiceFault> fault:
                return new PluginExecutionException(new XrmdFaultException(fault.Detail.ErrorCode, fault.Detail.Message, 400), false, detail);
            default:
                return new PluginExecutionException(new XrmdFaultException(ErrorCodes.UnexpectedPluginException,
                    $"Unexpected exception from plug-in (Execute): {typeName}: {ex.GetType().FullName}: {ex.Message}", 500), true, detail);
        }
    }
}

/// <summary>
/// The plug-in step host of SDK plug-ins (S.2i3b1, Decision 3): loads and creates the step's <see cref="IPlugin"/>, lends it the view
/// <see cref="PluginContextAdapter.Lend"/> gives of the step's context with its services (tracing, the organization service factory,
/// the logger), runs it, and reads the view back (<see cref="PluginContextAdapter.Return"/>) once its nested calls are drained, whether
/// it succeeded or not. The logger keeps the <see cref="PipelineExecutor"/> category.
/// </summary>
public sealed class SdkPluginStepHost(PluginAssemblyLoader loader, PluginRunner runner, StepRegistry registry, IPipelineCore core,
    ILogger<PipelineExecutor>? logger = null) : IPluginStepHost
{
    /// <summary>How long a step waits for a cancelled nested call of its (ended) plug-in before going on.</summary>
    private static readonly TimeSpan RevocationDrainTimeout = TimeSpan.FromSeconds(30);

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger<PipelineExecutor>.Instance;

    /// <inheritdoc/>
    /// <remarks><paramref name="mirror"/> is read with an explicit cast (S.2i3b1, Decision 2): a handle of another kind fails with
    /// <see cref="InvalidCastException"/>.</remarks>
    public async Task<PluginStepOutcome> RunAsync(PipelineExecutor executor, PluginStep step, StepContext context, DataSession session,
        IChainMirror mirror, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(session);
        var twins = (SdkMirror)mirror;
        var tracing = new TracingService();
        // The plug-in's organization service works only while this execution runs: revoked when the plug-in returns,
        // times out (its thread may live on) or the request is cancelled, before the transaction is rolled back.
        using var revocation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var factory = new PluginOrganizationServiceFactory(executor, core, context, twins, session, revocation.Token);
        var view = PluginContextAdapter.Lend(context, twins, PipelineExecutor.HeldLevels(twins));
        var services = new PluginServiceProvider(view, tracing, factory, new PluginLogger(tracing, _logger));

        var start = DateTime.UtcNow;
        var watch = Stopwatch.StartNew();
        PluginExecutionException? failure = null;
        try
        {
            var plugin = await InstantiateAsync(step, ct);
            await runner.RunAsync(plugin, services, step.TypeName, ct);
        }
        catch (PluginExecutionException ex)
        {
            failure = ex;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The plug-in could not be loaded or created (bad assembly, missing type or dependency, no constructor...).
            failure = PluginExecutionException.LoadFailure(step.TypeName, ex);
        }
        finally
        {
            await revocation.CancelAsync();
            if (!await factory.RevokeAsync(RevocationDrainTimeout))
                _logger.LogWarning("A nested call of step {StepId} ({StepName}) was still running {Seconds} s after its plug-in ended.",
                    step.Id, step.Name, RevocationDrainTimeout.TotalSeconds);
            PluginContextAdapter.Return(view, twins);
        }

        watch.Stop();
        return new PluginStepOutcome(tracing.Text, failure, start, (int)Math.Min(int.MaxValue, watch.ElapsedMilliseconds));
    }

    private async Task<IPlugin> InstantiateAsync(PluginStep step, CancellationToken ct)
    {
        // The content is read only when this version is not loaded yet, and never inside the loader's lock.
        var type = loader.TryResolvePluginType(step.AssemblyId, step.AssemblyVersion, null, step.TypeName)
                   ?? loader.TryResolvePluginType(step.AssemblyId, step.AssemblyVersion,
                       await registry.GetAssemblyContentAsync(step.AssemblyId, ct), step.TypeName)!;
        return runner.CreateInstance(type, step.UnsecureConfiguration, step.SecureConfiguration);
    }
}
