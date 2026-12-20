using Xrmd.Abstractions;
using Xrmd.Model.Messages;
using Xrmd.Pipeline.Registration;

namespace Xrmd.Pipeline.Sandbox;

/// <summary>
/// Runs the plug-in of a step for the pipeline (S.2i3b1, Decision 3): the pipeline calls it for every step that is not a webhook,
/// after the impersonation and the read of the trace setting, and writes the trace and throws the failure from its outcome.
/// </summary>
public interface IPluginStepHost
{
    /// <summary>
    /// Runs the plug-in type of <paramref name="step"/> with the view of <paramref name="context"/>, its nested calls through
    /// <paramref name="executor"/> in <paramref name="session"/>, and reads the view back. Never throws for the plug-in's own
    /// failure (also when it could not be loaded or created), which it returns.
    /// </summary>
    Task<PluginStepOutcome> RunAsync(PipelineExecutor executor, PluginStep step, StepContext context, DataSession session,
        IChainMirror mirror, CancellationToken ct);
}

/// <summary>
/// What a plug-in step's run gives the pipeline (S.2i3b1, Decision 3): the text it traced, its failure (null when it succeeded), and
/// when it started and how long it ran, for <c>plugintracelog</c>.
/// </summary>
public sealed record PluginStepOutcome(string TraceText, PluginExecutionException? Failure, DateTime Start, int DurationMilliseconds);
