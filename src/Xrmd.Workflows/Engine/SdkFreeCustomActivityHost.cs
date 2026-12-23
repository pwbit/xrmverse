using Xrmd.Pipeline;
using Xrmd.Workflows.Xaml;

namespace Xrmd.Workflows.Engine;

/// <summary>
/// The custom activity host of an organization on the xrmverse SDK (S.2i3c2, Decision 5). Such an organization has no custom
/// workflow activity: registration, import and migration refuse them, and the parser makes such a step an
/// <see cref="UnsupportedStep"/>. A step that reaches this host anyway is refused with the parser's text
/// (<see cref="XamlWorkflowParser.WorkflowSdkMissingReason"/>); no activity's arguments can be read.
/// </summary>
public sealed class SdkFreeCustomActivityHost : ICustomActivityHost
{
    /// <inheritdoc />
    /// <returns>Always a faulted task (S.2i3c2, Decision 5): 400 <c>InvalidArgument</c> (<see cref="CustomActivityFault.Of"/> with
    /// <see cref="XamlWorkflowParser.WorkflowSdkMissingReason"/>, a <see cref="Xrmd.Core.Errors.XrmdFaultException"/>).</returns>
    public Task<CustomActivityResult> RunAsync(CustomActivityStep step, IReadOnlyDictionary<string, object?> inputs, WorkflowRun run,
        PipelineExecutor executor, CancellationToken ct) =>
        Task.FromException<CustomActivityResult>(CustomActivityFault.Of(run, step, XamlWorkflowParser.WorkflowSdkMissingReason));

    /// <inheritdoc />
    /// <returns>Null: no activity's arguments can be read.</returns>
    public Task<IReadOnlyList<CalleeArgument>?> ArgumentsAsync(Guid assemblyId, long version, string typeName, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CalleeArgument>?>(null);
}
