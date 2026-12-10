using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.Errors;
using Xrmd.Metadata;

namespace Xrmd.Solution;

/// <summary>
/// The process trigger rows of the solution import, moved verbatim out of the importer's main file: the rows and the owner of a
/// workflow row are types of <c>Xrmd.Workflows</c> until S.2h1 (S.2g2c, Decision 4).
/// </summary>
public sealed partial class SolutionImporter
{
    /// <summary>
    /// The <c>processtrigger</c> rows of a process's <c>ProcessTrigger</c> elements, by their id. The child element names are read
    /// ignoring case (not verified on a real export, checklist 1h). A <c>formid</c> naming a form the organization does not have is
    /// left out with a warning: the trigger is kept without it.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 for a value that is not a number or an id where one is expected.</exception>
    private async Task<List<Entity>> ProcessTriggersAsync(DataSession s, PackageWorkflow workflow, ImportJobLog log, CancellationToken ct)
    {
        var triggers = new List<Entity>();
        foreach (var element in workflow.ProcessTriggers)
        {
            var id = CustomizationsReader.ProcessTriggerId(element)!.Value;
            string? Child(string name) =>
                element.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } child
                && !CustomizationsReader.IsNil(child) && child.Value.Trim().Length > 0
                    ? child.Value.Trim()
                    : null;
            OptionSetValue? Option(string name) => Child(name) is not { } value
                ? null
                : int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number)
                    ? new OptionSetValue(number)
                    : throw XrmdFaultException.InvalidArgument(
                        $"The trigger {id} of process '{workflow.Name}' has the {name} '{value}', which is not a number.");
            Guid? Id(string name) => Child(name) is not { } value
                ? null
                : Guid.TryParse(value, out var guid)
                    ? guid
                    : throw XrmdFaultException.InvalidArgument($"The trigger {id} of process '{workflow.Name}' has the {name} '{value}', which is not an id.");

            var trigger = new Entity(WorkflowSchema.TriggerTable, id)
            {
                [WorkflowSchema.Event] = Child(WorkflowSchema.Event),
                [WorkflowSchema.PrimaryEntityTypeCode] = Child(WorkflowSchema.PrimaryEntityTypeCode)?.ToLowerInvariant(),
                [WorkflowSchema.ControlName] = Child(WorkflowSchema.ControlName),
                [WorkflowSchema.ControlType] = Option(WorkflowSchema.ControlType),
                [WorkflowSchema.TriggerScope] = Option(WorkflowSchema.TriggerScope),
                [WorkflowSchema.PipelineStage] = Option(WorkflowSchema.PipelineStage),
                [WorkflowSchema.MethodId] = Id(WorkflowSchema.MethodId),
            };
            if (Id(WorkflowSchema.FormId) is { } form)
            {
                if (await ExistsAsync(s, "systemform", form, ct)) trigger[WorkflowSchema.FormId] = new EntityReference("systemform", form);
                else log.Warn(ImportJobLog.Processes, workflow.Id.ToString("D"), workflow.Name,
                    $"The trigger {id} of process '{workflow.Name}' names the form {form}, which this organization does not have: the trigger is imported without it.");
            }
            triggers.Add(trigger);
        }
        return triggers;
    }

    /// <summary>
    /// The owner of a new process (<see cref="WriteWorkflowAsync"/>): the importing user, or none for an import without a user
    /// (<see cref="Caller.Internal"/>, a restore), which leaves it to SYSTEM.
    /// </summary>
    private static EntityReference? OwnerOf(Caller caller) =>
        caller.UserId == Guid.Empty ? null : new EntityReference("systemuser", caller.UserId);
}
