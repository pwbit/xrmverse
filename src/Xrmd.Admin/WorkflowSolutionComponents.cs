using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Model.Messages;
using Xrmd.Workflows.Authoring;

namespace Xrmd.Admin;

/// <summary>
/// The <c>AddSolutionComponent</c> of the authoring service (plan 2.21, A15, A19): the metadata message, run as the caller in the
/// service's transaction (<see cref="MetadataOperations"/> demands <c>prvWriteSolution</c> and refuses a managed or unknown solution).
/// </summary>
public sealed class WorkflowSolutionComponents(MetadataOperations operations) : IAuthoringSolutionComponents
{
    private const int Workflow = 29;

    public Task AddWorkflowAsync(Caller caller, string solution, Guid workflowId, DataSession s, CancellationToken ct) =>
        operations.ExecuteAsync(AddWorkflowRequest(solution, workflowId), caller, s, ct);

    /// <summary>
    /// The model <c>AddSolutionComponent</c> request of the workflow <paramref name="workflowId"/>, keyed as the typed SDK request was,
    /// keys in that request's order (S.2g1, Decision 6).
    /// </summary>
    internal static Request AddWorkflowRequest(string solution, Guid workflowId) => new()
    {
        Name = "AddSolutionComponent",
        Parameters =
        {
            ["ComponentId"] = workflowId, ["ComponentType"] = Workflow, ["SolutionUniqueName"] = solution, ["AddRequiredComponents"] = false,
        },
    };
}
