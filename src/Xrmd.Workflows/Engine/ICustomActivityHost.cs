using Xrmd.Pipeline;
using Xrmd.Workflows.Authoring;
using Xrmd.Workflows.Xaml;

namespace Xrmd.Workflows.Engine;

/// <summary>
/// Runs the custom workflow activity of a <see cref="CustomActivityStep"/> (plan 2.14, W17) for the engine, on the model (S.2h1d,
/// Decision 9): its inputs and outputs are model values. The host of an organization on the Microsoft SDK is
/// <c>Custom.CustomActivityRunner</c>, the edge that converts the values for the customer's activity. Where the workflow SDK is not
/// installed (an organization on the xrmverse SDK), the definition still activates, the parser makes such a step an
/// <see cref="UnsupportedStep"/>, and the run is refused (400) before the host is reached. The host also reads the arguments of a
/// registered activity for workflow authoring (S.2i3a, Decision 6).
/// </summary>
public interface ICustomActivityHost
{
    /// <summary>
    /// Runs <paramref name="step"/> with <paramref name="inputs"/> (its input values, already evaluated, by argument name) on
    /// <paramref name="run"/>; its requests run through <paramref name="executor"/> (the engine's: never resolved from the container).
    /// </summary>
    /// <returns>The values of the step's output arguments, by argument name, or how the activity ended the run.</returns>
    /// <exception cref="Xrmd.Core.Errors.XrmdFaultException">400 for an argument the step cannot pass faithfully, an unregistered activity
    /// or a missing workflow SDK; the activity's own fault (400 abort, 500 unexpected or timed out).</exception>
    Task<CustomActivityResult> RunAsync(CustomActivityStep step, IReadOnlyDictionary<string, object?> inputs, WorkflowRun run,
        PipelineExecutor executor, CancellationToken ct);

    /// <summary>
    /// The input and output arguments of the registered activity <paramref name="typeName"/> of the assembly
    /// <paramref name="assemblyId"/> at <paramref name="version"/>, ordinal by name, as the runner reads them; null when the loader
    /// refuses the type (S.2i3a, Decision 6).
    /// </summary>
    Task<IReadOnlyList<CalleeArgument>?> ArgumentsAsync(Guid assemblyId, long version, string typeName, CancellationToken ct);
}

/// <summary>What a custom workflow activity step gave: its outputs by argument name, or how a <c>StopWorkflowException</c> ended the run.</summary>
/// <param name="Outputs">The values of the step's output arguments (empty when <paramref name="Stop"/> is set).</param>
/// <param name="Stop">Null when the activity returned; <see cref="WorkflowOutcome.Completed"/> or <see cref="WorkflowOutcome.Canceled"/>
/// when it stopped the workflow.</param>
public sealed record CustomActivityResult(IReadOnlyDictionary<string, object?> Outputs, WorkflowOutcome? Stop);
