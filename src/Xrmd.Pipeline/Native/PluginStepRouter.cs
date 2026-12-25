using Xrmd.Abstractions;
using Xrmd.Model.Messages;
using Xrmd.Pipeline.Registration;
using Xrmd.Pipeline.Sandbox;

namespace Xrmd.Pipeline.Native;

/// <summary>
/// The plug-in step host of both kinds of organization (S.4a, Decision 9): a step whose assembly is native (it references
/// <c>Xrmd.Plugins</c>, <see cref="NativeAssemblyReader"/>) runs on <paramref name="native"/>, every other one on
/// <paramref name="sdkSide"/> (the SDK plug-in host, or the refusal of an organization on the xrmverse SDK), unchanged. The kind is
/// read once per assembly version (<see cref="NativePluginLoader.InfoAsync"/>); a content that cannot be read goes to
/// <paramref name="sdkSide"/>, which answers it as before.
/// </summary>
public sealed class PluginStepRouter(IPluginStepHost sdkSide, NativePluginStepHost native, NativePluginLoader loader, StepRegistry registry)
    : IPluginStepHost
{
    /// <summary>The host of the steps whose assembly is not native.</summary>
    public IPluginStepHost SdkSide => sdkSide;

    /// <inheritdoc />
    public async Task<PluginStepOutcome> RunAsync(PipelineExecutor executor, PluginStep step, StepContext context, DataSession session,
        IChainMirror mirror, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(step);
        NativeAssemblyInfo? info;
        try
        {
            info = await loader.InfoAsync(step.AssemblyId, step.AssemblyVersion, c => registry.GetAssemblyContentAsync(step.AssemblyId, c), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // No content (or none readable): not known to be native, so the SDK side answers it as it did before native plug-ins.
            info = null;
        }

        return info is { IsNative: true }
            ? await native.RunAsync(executor, step, context, session, mirror, ct)
            : await sdkSide.RunAsync(executor, step, context, session, mirror, ct);
    }
}
