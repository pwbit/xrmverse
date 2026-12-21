using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.EnvironmentVariables;
using Xrmd.Pipeline.Mail;
using Xrmd.Pipeline.Merge;
using Xrmd.Pipeline.Registration;
using Xrmd.Pipeline.Webhooks;
using Xrmd.Pipeline.Workflows;
using Xrmd.Security;

namespace Xrmd.Pipeline;

/// <summary>
/// The internal checks of stage 20 of the <see cref="PipelineExecutor"/> and the guard of the crossed request, on the model request
/// (S.2i3b2a, Decision 6).
/// </summary>
public sealed partial class PipelineExecutor
{
    /// <summary>Test seam: called with each model request the internal checks of stage 20 run on (<see cref="HoldAtCoreAsync"/>).</summary>
    internal static readonly AsyncLocal<Action<Request>?> StageChecked = new();

    /// <summary>
    /// <see cref="SecurityGuard.AuthorizeAsync(Request, Caller, DataSession, CancellationToken)"/> on the model request
    /// <paramref name="request"/> that <paramref name="chain"/> read in (the pipeline's crossing, S.2e3c2a Decision 5), which then
    /// writes what the guard changed out into its SDK twin through the chain's edge (S.2i3b2a, Decision 5): once after a check that
    /// changed it (a field share Create, whose Target gets <c>objectid</c>, <c>objecttypecode</c> and its other columns), and on a
    /// refusal of a request the guard may have changed before refusing it (ruling 4a: a field share refused after its Target was
    /// filled leaves the caller's Target filled, as the guard did on the SDK request). Nothing is written otherwise. <c>RunAsync</c> is its
    /// one caller (S.2i1, Decision 4).
    /// </summary>
    /// <exception cref="XrmdFaultException">As the model member.</exception>
    /// <exception cref="InvalidOperationException">As the model member.</exception>
    private async Task AuthorizeCrossedAsync(SecurityGuard guard, Request request, IChainMirror chain, Caller caller,
        DataSession session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(chain);
        bool changed;
        try
        {
            changed = await guard.AuthorizeAsync(request, caller, session, ct);
        }
        catch (Exception) when (SecurityGuard.MayChange(request))
        {
            edge.WriteOut(chain, request);
            throw;
        }
        if (changed) edge.WriteOut(chain, request);
    }

    /// <summary>
    /// The check of a public write of a process before the pre-operation plug-ins see it (plan 2.21, A16), on the model request (which
    /// the views of stage 10 left current). S.2e3c2b (Decision 4): the model is written out once when the check changed its Target (a
    /// workflow's <c>type</c> 1), and on a refusal (<see cref="StageCheckTables"/>), so the caller's Target holds what it holds today.
    /// </summary>
    private async Task ValidateProcessWriteAsync(Run run, CancellationToken ct)
    {
        bool wrote;
        try
        {
            (_, wrote) = await ValidateWorkflowWriteAsync(run, ct);
        }
        catch (Exception) when (StageCheckTables.Contains(run.EntityName))
        {
            edge.WriteOut(run.Mirror, run.Request);
            throw;
        }
        if (wrote) edge.WriteOut(run.Mirror, run.Request);
    }

    /// <summary>
    /// The internal checks of stage 20 on <see cref="Run.Request"/> (<see cref="HoldAtCoreAsync"/>), with the write-back of Decision 4:
    /// one <c>Out</c> of the model when a check changed it and the core answers on the model or stage 30 merges on it (the window's own
    /// <c>Out</c> carries it otherwise), one on a refusal of a request of <see cref="StageCheckTables"/>.
    /// </summary>
    private async Task StageChecksAsync(Run run, CancellationToken ct)
    {
        StageChecked.Value?.Invoke(run.Request);
        bool changed;
        try
        {
            changed = await AuthorCustomApiAsync(run, ct);
            changed |= await ValidateRegistrationAsync(run, ct);
            changed |= await CheckWorkflowWriteAsync(run, ct);
            changed |= await AuthorServiceEndpointAsync(run, ct);
            changed |= StripMailSecrets(run);
            changed |= run.EntityName == EnvironmentVariableSchema.Value
                       && await PendingEnvironmentVariableSecrets.StripRequestAsync(run.Request, run.Session, ct,
                           PendingEnvironmentVariableSecrets.EffectiveMaxLength(metadata.GetTable(run.Session, EnvironmentVariableSchema.Value)));
        }
        catch (Exception) when (StageCheckTables.Contains(run.EntityName))
        {
            edge.WriteOut(run.Mirror, run.Request);
            throw;
        }
        if (changed && (run.CoreOnModel || run.HooksOnModel || run.MergeOnModel)) edge.WriteOut(run.Mirror, run.Request);
    }

    /// <summary>
    /// Plan 4.1b: a mail secret leaves the Target (or the Targets of a bulk message) for good here, whatever the message that writes it:
    /// the stage-40, asynchronous and webhook contexts, and the <c>ParentContext</c> of an inner Create, Update or Upsert, never hold it
    /// (an Upsert's inner Create or Update gets the value when its request crosses in, <see cref="PendingMailSecrets.Carry"/>). S.2e3c2b
    /// (Decision 6): the strip runs on the model request. Returns true when a Target changed.
    /// </summary>
    /// <exception cref="Core.Errors.XrmdFaultException">A secret that is not a string or is too long (<see cref="PendingMailSecrets.Extract"/>).</exception>
    private bool StripMailSecrets(Run run) =>
        run.EntityName is not null && metadata.GetTable(run.Session, run.EntityName) is { } mailTable
        && PendingMailSecrets.StripRequest(run.Request, mailTable);

    /// <summary>
    /// The tables whose internal checks of stage 20 may change the Target (Decision 4, pre-flight ruling P5): the custom API tables
    /// (<see cref="AuthorCustomApiAsync"/>), the registration entities (<see cref="ValidateRegistrationAsync"/>), <c>workflow</c> and
    /// <c>processtrigger</c> (<see cref="CheckWorkflowWriteAsync"/>), <c>serviceendpoint</c> (<see cref="AuthorServiceEndpointAsync"/>)
    /// every table with mail secret columns (<see cref="StripMailSecrets"/>) and <c>environmentvariablevalue</c> (X.18,
    /// <see cref="PendingEnvironmentVariableSecrets"/>). A refusal of a write of one of them writes the model out
    /// (a check may change the Target before it refuses); the other checks only read the request.
    /// </summary>
    private static class StageCheckTables
    {
        public static bool Contains(string? entityName) =>
            entityName is not null
            && (CustomApiTables.All.Contains(entityName) || StepRegistry.RegistrationEntities.Contains(entityName)
                || entityName is WorkflowSchema.Table or WorkflowSchema.TriggerTable or ServiceEndpointSchema.Table
                    or EnvironmentVariableSchema.Value
                || MailSchema.SecretColumns.Keys.Any(k => k.StartsWith(entityName + ".", StringComparison.Ordinal)));
    }

    /// <summary>
    /// A create-only Upsert (Web API <c>If-None-Match: *</c>, its model request marked, <see cref="StandardUpsert.IsCreateOnly(Request)"/>)
    /// may answer 412 for an existing row, so the caller first passes the guard of the Create it would otherwise run: one without the
    /// right gets the same 403 whether the row exists or not. S.2e3c2b (Decision 7): the guard runs on a model Create of the Upsert's
    /// model Target, as the checks of stage 20 left it; S.2e3c3a: what the guard changes is written out into the Target's SDK twin, the
    /// caller's, once when it answers true and on a refusal of a request it may have changed first (<see cref="SecurityGuard.MayChange"/>,
    /// as the guard's crossing form).
    /// </summary>
    private async Task CreateOnlyGuardedAsync(Run run, CancellationToken ct)
    {
        if (!StandardUpsert.IsCreateOnly(run.Request)) return;
        var model = (Record)run.Request.Parameters[Target]!;
        var create = new Request { Name = "Create", Parameters = { [Target] = model } };
        bool changed;
        try
        {
            changed = await guard.AuthorizeAsync(create, run.Invocation.Caller, run.Session, ct);
        }
        catch (Exception) when (SecurityGuard.MayChange(create))
        {
            edge.WriteOut(run.Mirror, model);
            throw;
        }
        if (changed) edge.WriteOut(run.Mirror, model);
    }

    /// <summary>
    /// The custom API rules of stage 20 (<see cref="CustomApiAuthoring"/>, plan 3.1), for every caller but
    /// <see cref="Caller.Internal"/>: before a Create, Update or Delete of the custom API tables, on the model request. A Delete of an API
    /// keeps its message in <see cref="Run.ApiMessage"/>, which <see cref="CustomApiAuthoring.AfterDeleteAsync"/> removes after the core
    /// Delete. An Update of a missing record is left to the core operation's 404. Returns true when the Target changed.
    /// </summary>
    private async Task<bool> AuthorCustomApiAsync(Run run, CancellationToken ct)
    {
        var entityName = run.EntityName;
        if (run.Invocation.Caller == Caller.Internal || entityName is null || !CustomApiTables.All.Contains(entityName)
            || !run.Request.Parameters.TryGetValue(Target, out var target)) return false;
        switch (run.Request.Name?.ToLowerInvariant())
        {
            case "create" when target is Record created:
                return await customApiAuthoring.BeforeCreateAsync(run.Request, created, run.Session, ct);
            case "update" when target is Record updated && run.EntityId != Guid.Empty
                               && await StoredImageAsync(entityName, run.EntityId, null, run.Session, ct) is { } existing:
                return await customApiAuthoring.BeforeUpdateAsync(updated, existing, run.Session, ct);
            case "delete" when target is RecordReference deleted:
                run.ApiMessage = await customApiAuthoring.BeforeDeleteAsync(deleted, run.Session, ct);
                return false;
            default:
                return false;
        }
    }

    /// <summary>
    /// The internal check of stage 20 on the model request: a Create/Update of a registration entity goes through the
    /// <see cref="RegistrationValidator"/> (an Update on the stored record overlaid with the target; a missing record is
    /// left to the core operation's 404); an Associate or Disassociate over <c>eventhandler</c> is refused. Returns true when the Target
    /// changed.
    /// </summary>
    private async Task<bool> ValidateRegistrationAsync(Run run, CancellationToken ct)
    {
        RegistrationValidator.DemandNotEventHandlerAssociate(run.Request);
        var entityName = run.EntityName;
        if (entityName is null || !StepRegistry.RegistrationEntities.Contains(entityName)
            || !run.Request.Parameters.TryGetValue(Target, out var t) || t is not Record target) return false;
        if (string.Equals(run.Request.Name, "Create", StringComparison.OrdinalIgnoreCase))
            return await validator.ValidateAsync(entityName, target, null, run.Session, ct);
        if (string.Equals(run.Request.Name, "Update", StringComparison.OrdinalIgnoreCase) && run.EntityId != Guid.Empty
            && await StoredImageAsync(entityName, run.EntityId, null, run.Session, ct) is { } existing)
            return await validator.ValidateAsync(entityName, target, existing, run.Session, ct);
        return false;
    }

    /// <summary>
    /// The checks of a public Create or Update of <c>workflow</c> or <c>processtrigger</c> (plan 2.21, ruling A16) on the model Target as
    /// it is now: <see cref="SystemTableRules.DemandValidProcessWrite(string, Record, Caller)"/>, then <see cref="IWorkflowPipelineHook.ValidateWriteAsync"/>
    /// (the stored row, the XAML). A Create of <c>workflow</c> without a <c>type</c> is a definition: the Target gets <c>type</c> 1 (Dataverse's
    /// default from memory, checklist 1a), so the registry and the activation, which read definitions by their type, find it.
    /// <see cref="Caller.Internal"/> is exempt from every rule.
    /// </summary>
    /// <remarks>
    /// (S.2h1d, Decision 5): the hook takes the model Target of the request as it is now. The <c>type</c> 1 (<see cref="ChoiceValue"/> 1)
    /// is set on the model before the hook; the write-out keeps the caller's attributes in today's order (<c>SdkRecords.Refill</c> removes
    /// and sets by key, so <c>type</c> takes a slot the caller freed, as a direct write did).
    /// </remarks>
    /// <returns>The message (Create or Update) of a <c>workflow</c> write, else null; and whether the Target changed (<c>type</c> 1).</returns>
    private async Task<(string? Message, bool Wrote)> ValidateWorkflowWriteAsync(Run run, CancellationToken ct)
    {
        var entityName = run.EntityName;
        if (entityName is not (WorkflowSchema.Table or WorkflowSchema.TriggerTable)
            || !run.Request.Parameters.TryGetValue(Target, out var t) || t is not Record target) return (null, false);
        var message = run.Request.Name?.ToLowerInvariant() switch { "create" => "Create", "update" => "Update", _ => null };
        if (message is null) return (null, false);
        var caller = run.Invocation.Caller;
        SystemTableRules.DemandValidProcessWrite(message, target, caller);
        if (entityName != WorkflowSchema.Table) return (null, false);
        var wrote = caller != Caller.Internal && message == "Create" && !target.Contains(WorkflowSchema.TypeColumn);
        if (wrote) target[WorkflowSchema.TypeColumn] = new ChoiceValue((int)WorkflowSchema.Type.Definition);
        await _workflows.ValidateWriteAsync(run.Session, caller, message, target, ct);
        return (message, wrote);
    }

    /// <summary>
    /// The workflow part of the internal check of stage 20, after the pre-operation plug-ins: a public write of a process is checked
    /// again (<see cref="ValidateWorkflowWriteAsync"/>: a plug-in may have widened the Target), then an Update of <c>workflow</c>
    /// (SetState arrives as one) whose <c>statecode</c> differs from the stored one activates or deactivates the definition through
    /// the <see cref="IWorkflowPipelineHook"/> (plan 2.14, ruling W4), in the Update's transaction. A missing record is left to the
    /// core operation's 404. Returns true when the Target changed.
    /// </summary>
    private async Task<bool> CheckWorkflowWriteAsync(Run run, CancellationToken ct)
    {
        var (message, wrote) = await ValidateWorkflowWriteAsync(run, ct);
        if (message != "Update" || run.EntityId == Guid.Empty
            || run.Request.Parameters[Target] is not Record target
            || (!target.Contains("statecode") && !target.Contains("statuscode"))) return wrote;
        if (await StoredImageAsync(run.EntityName!, run.EntityId, ["statecode", WorkflowSchema.TypeColumn], run.Session, ct)
            is not { } stored) return wrote;
        // Only a definition changes state: a state or status Update of an activation (or any other type) is 400, even when it asks
        // for the state the row already has (final review M5).
        if (stored.SdkValue<ChoiceValue>(WorkflowSchema.TypeColumn)?.Value is { } type and not (int)WorkflowSchema.Type.Definition)
            throw XrmdFaultException.InvalidArgument(
                $"The process {run.EntityId} is not a definition (type {type}): only a definition (type 1) is activated or deactivated.");
        if (target.SdkValue<ChoiceValue>("statecode") is not { } state
            || stored.SdkValue<ChoiceValue>("statecode")?.Value == state.Value) return wrote;
        await _workflows.OnSetStateAsync(run.Session, run.Invocation.Caller, run.EntityId, state.Value, ct);
        return wrote;
    }

    /// <summary>
    /// The internal check of stage 20 for <c>serviceendpoint</c> (plan 3.2), for every caller, on the model request: a Create or Update
    /// must give an accepted webhook as the row will be (<see cref="ServiceEndpointRules.ValidateAsync(Record, Record?, bool, WebhookSecrets, DataSession, CancellationToken)"/>),
    /// then its <c>authvalue</c> is taken out of the target into the secret table (<see cref="WebhookSecrets.TakeAsync(Record, DataSession, CancellationToken)"/>),
    /// the endpoint kept in <see cref="Run.WebhookSecret"/>; a Delete removes the secret (its steps and their images go through the Delete
    /// Cascade relationship). An Update of a missing record is left to the core operation's 404. Returns true when the Target changed:
    /// when a value was taken (pre-flight ruling P6).
    /// </summary>
    private async Task<bool> AuthorServiceEndpointAsync(Run run, CancellationToken ct)
    {
        var entityName = run.EntityName;
        if (entityName != ServiceEndpointSchema.Table || !run.Request.Parameters.TryGetValue(Target, out var target)) return false;
        switch (run.Request.Name?.ToLowerInvariant())
        {
            case "create" when target is Record created:
                await ServiceEndpointRules.ValidateAsync(created, null, Options.WebhookAllowAnyPort, webhookSecrets, run.Session, ct);
                run.WebhookSecret = await webhookSecrets.TakeAsync(created, run.Session, ct);
                return run.WebhookSecret is not null;
            case "update" when target is Record updated && run.EntityId != Guid.Empty
                               && await StoredImageAsync(entityName, run.EntityId, null, run.Session, ct) is { } existing:
                await ServiceEndpointRules.ValidateAsync(updated, existing, Options.WebhookAllowAnyPort, webhookSecrets, run.Session, ct);
                run.WebhookSecret = await webhookSecrets.TakeAsync(updated, run.Session, ct);
                return run.WebhookSecret is not null;
            case "delete" when target is RecordReference deleted:
                await webhookSecrets.DeleteAsync(deleted.Id, run.Session, ct);
                return false;
            default:
                return false;
        }
    }
}
