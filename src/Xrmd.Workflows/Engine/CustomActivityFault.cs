using Xrmd.Core.Errors;
using Xrmd.Workflows.Xaml;

namespace Xrmd.Workflows.Engine;

/// <summary>The fault of a custom workflow activity step (S.2i3c2, Decision 5), shared by its hosts.</summary>
public static class CustomActivityFault
{
    /// <summary>400 <c>InvalidArgument</c>: <c>Workflow '&lt;name&gt;': the step '&lt;label&gt;': &lt;what&gt;</c>.</summary>
    public static XrmdFaultException Of(WorkflowRun run, CustomActivityStep step, string what) =>
        XrmdFaultException.InvalidArgument($"Workflow '{run.Workflow.Name}': the step '{step.Label}': {what}");
}
