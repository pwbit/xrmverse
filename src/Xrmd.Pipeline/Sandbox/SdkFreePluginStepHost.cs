using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;
using Xrmd.Pipeline.Registration;

namespace Xrmd.Pipeline.Sandbox;

/// <summary>
/// The plug-in step host of an organization on the xrmverse SDK (S.2i3c2, Decision 5), reached for the steps whose assembly is not
/// native only: the steps of native plug-ins run on the native host (S.4a, Decision 9). Such an organization has no step of a plug-in
/// built on the Microsoft SDK: registration, import and migration refuse those assemblies. A step that reaches this host anyway is
/// refused with the same 400 as their registration (<see cref="Xrmd.Abstractions.Sdk.SdkFreeMessages.PluginAssembly"/>).
/// </summary>
public sealed class SdkFreePluginStepHost : IPluginStepHost
{
    /// <inheritdoc />
    /// <returns>Always a faulted task (S.2i3c2, Decision 5): 400 <see cref="ErrorCodes.FeatureNotAvailable"/>,
    /// <see cref="Xrmd.Abstractions.Sdk.SdkFreeMessages.PluginAssembly"/> (<see cref="XrmdFaultException"/>).</returns>
    public Task<PluginStepOutcome> RunAsync(PipelineExecutor executor, PluginStep step, StepContext context, DataSession session,
        IChainMirror mirror, CancellationToken ct) =>
        Task.FromException<PluginStepOutcome>(
            new XrmdFaultException(ErrorCodes.FeatureNotAvailable, Xrmd.Abstractions.Sdk.SdkFreeMessages.PluginAssembly, 400));
}
