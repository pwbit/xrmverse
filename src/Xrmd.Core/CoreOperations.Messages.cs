using Xrmd.Abstractions;
using Xrmd.Audit;
using Xrmd.Core.Duplicates;
using Xrmd.Core.Elastic;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Mail;
using Xrmd.Query;
using Xrmd.Query.FetchXml;
using Xrmd.Query.Model;
using Xrmd.Security;
using Xrmd.Solution;

namespace Xrmd.Core;

/// <summary>
/// S.2e3c1 (Decision 2): the model dispatch every core message enters (<see cref="ExecuteMessageAsync"/>,
/// <see cref="ExecuteNonPipelineMessageAsync"/>). Every message runs its model body: outside the pipeline since S.2f2 (Decision 5),
/// through it since S.2f4 (Decision 3), when the file messages left the SDK message bridge, which is gone. A name that is no core
/// message is refused by the model dispatch itself with today's <see cref="NotSupportedException"/>, before any conversion.
/// <para>
/// S.2e3b (Task 8): the eight CRUD messages (Create, Retrieve, Update, Delete, RetrieveMultiple, Assign, Associate, Disassociate)
/// dispatched on the model request: the parameters are read as model values and the model bodies run, with no conversion of the
/// request. The answer is a model <see cref="Response"/> with today's results; the SDK boundary of the pipeline
/// (<see cref="CoreSdkBoundary"/>, S.2e3c3b1) pairs it with today's typed SDK response for an SDK caller. A helper of another step
/// that is still on the SDK is reached through <see cref="CoreSdkBridges"/>, which converts only when the helper applies.
/// </para>
/// <para>
/// S.2e3c3b1 (Decision 2): the core is model only. The members of <see cref="IPipelineCore"/> below are plain calls of the model
/// dispatch: they register no mirror, pair no response with a typed SDK one and write no image out (the entry adapter
/// <c>Sdk/CoreOperations.Sdk.cs</c> that did is now <see cref="CoreSdkBoundary"/>). The bridge that stayed SDK went in S.2f4.
/// </para>
/// </summary>
public sealed partial class CoreOperations
{
    /// <inheritdoc />
    /// <remarks>
    /// S.2e3c3b1 (Decision 2): every message enters the model dispatch (<see cref="ExecuteMessageAsync"/>) under its canonical name,
    /// and the answer is the dispatch's own: a model response (S.2f4: every core message is on the model; a name that is no core message
    /// is refused). The query model a front end built rides beside the request (<see cref="QueryModelHint"/>).
    /// </remarks>
    public async Task<Response> ExecuteCoreAsync(Request request, CoreCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(call);
        var canonical = CoreMessages.TryGetValue(request.Name ?? "", out var name) ? name : request.Name ?? "";
        return await ExecuteMessageAsync(request, canonical, call, ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// S.2e3c1 (Decision 2), S.2e3c3b1 (Decision 2): every message enters the model dispatch
    /// (<see cref="ExecuteNonPipelineMessageAsync"/>) under its canonical name, and the answer is the dispatch's own.
    /// </remarks>
    public async Task<Response> ExecuteNonPipelineAsync(Request request, Caller caller, DataSession session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var canonical = NonPipelineMessages.TryGetValue(request.Name ?? "", out var name) ? name : request.Name ?? "";
        return await ExecuteNonPipelineMessageAsync(request, canonical, caller, session, ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// S.2e3c1 (Task 6): the image is read on the model (<see cref="ReadImageAsync"/>). S.2e3c3b1 (Decision 3): nothing is converted
    /// here; a caller that wants the record's SDK twin writes it out itself (<see cref="CoreSdkBoundary"/>).
    /// </remarks>
    public async Task<Record?> RetrieveImageAsync(RecordReference target, string[]? attributes, DataSession session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        return await ReadImageAsync(target, attributes, session, ct);
    }

    /// <summary>
    /// Test seam: called with each model request <see cref="ExecuteCrudAsync"/> dispatches (the CRUD messages never reached the bridge's
    /// <c>CoreHandOff.HandlerRequest</c> seam, which nothing fires since S.2f4: no core message has an SDK handler any more).
    /// </summary>
    internal static readonly AsyncLocal<Action<Request>?> CrudRequest = new();

    /// <summary>
    /// Test seam: called with each model request that enters the model dispatch (<see cref="ExecuteMessageAsync"/>,
    /// <see cref="ExecuteNonPipelineMessageAsync"/>), a name that is no message included. <see cref="CrudRequest"/> still fires for the
    /// CRUD branch (ruling P1).
    /// </summary>
    internal static readonly AsyncLocal<Action<Request>?> MessageRequest = new();

    /// <summary>
    /// True for a core message whose body runs on the model (the eight CRUD messages, S.2e3b; the share and record team messages,
    /// S.2e3c1 Task 3; the role privilege messages, RetrieveExchangeRate and RetrieveEntityChanges, Task 4; the queue messages, Task 5; ExecuteWorkflow, refused, Task 6; CalculateRollupField, S.2e4a; the four duplicate messages, S.2e4b; SendEmail and GetTrackingTokenEmail, S.2e4c2; ExecuteCosmosSqlQuery and the elastic Upsert, S.2e4d2; the six file messages, S.2f4): every core message of <see cref="CoreMessages"/> since S.2f4, when the bridge went. The
    /// SDK boundary (<see cref="CoreSdkBoundary"/>) pairs its model response with today's typed SDK response. Each such name has a model case in
    /// <see cref="ExecuteMessageAsync"/> and a typed response in <see cref="CoreResponses.Typed"/>.
    /// Invariant: the model response of each such message is named with its canonical name, because the boundary pairs it with
    /// <c>CoreResponses.Typed(response.Name)</c>.
    /// </summary>
    private static bool IsOnModel(string canonicalName) => CoreMessages.Contains(canonicalName);

    /// <summary>
    /// True for a message answered outside the pipeline whose body runs on the model (RetrievePrincipalAccess and
    /// RetrieveSharedPrincipalsAndAccess, S.2e3c1 Task 3; RetrieveUserPrivileges, Task 4; WhoAmI, RetrieveAppComponents,
    /// RetrieveUnpublished, InitializeFrom, RetrieveFormattedImportJobResults and the refusals from a plug-in, Task 6; the six metadata
    /// reads of <see cref="MetadataReads"/>, S.2e3c3b2b2 Decision 4; the five audit messages, S.2f2 Decision 5): every one of
    /// <see cref="NonPipelineMessages"/>. As
    /// <see cref="IsOnModel"/>, each has a model case in <see cref="ExecuteNonPipelineMessageAsync"/> and a typed response.
    /// Invariant: the model response of each such message is named with its canonical name, because the boundary pairs it with
    /// <c>CoreResponses.Typed(response.Name)</c>.
    /// </summary>
    private static bool IsNonPipelineOnModel(string canonicalName) => NonPipelineMessages.Contains(canonicalName);

    /// <summary>
    /// A core message, named <paramref name="canonicalName"/> (the canonical case of <see cref="CoreMessages"/>, or the request's own
    /// name when it is no core message), on the model request: a message on the model runs its model body (the CRUD messages,
    /// <see cref="ExecuteCrudAsync"/>; the access messages, <see cref="ExecuteAccessAsync"/>; the role privilege, currency and change
    /// tracking messages, <see cref="ExecuteRoleCurrencyOrChangeAsync"/>; the queue messages, <see cref="ExecuteQueueAsync"/>; ExecuteWorkflow, refused; CalculateRollupField, S.2e4a, <see cref="CalculateRollupFieldAsync"/>; PublishDuplicateRule, UnpublishDuplicateRule, RetrieveDuplicates and BulkDetectDuplicates, S.2e4b, <see cref="ExecuteDuplicatesAsync"/>; SendEmail and GetTrackingTokenEmail, S.2e4c2, <see cref="ExecuteMailAsync"/>; ExecuteCosmosSqlQuery and the elastic Upsert, S.2e4d2, <see cref="ExecuteElasticAsync"/>; the six file messages, S.2f4, <see cref="ExecuteFilesAsync"/>). A name that is no core message is refused here, before any conversion, in the SDK switch's order of today: server values first.
    /// </summary>
    /// <exception cref="InvalidOperationException">Server values with a name that is no core message (today's text).</exception>
    /// <exception cref="NotSupportedException">A name that is no core message (today's text).</exception>
    private async Task<Response> ExecuteMessageAsync(Request request, string canonicalName, CoreCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(call);
        MessageRequest.Value?.Invoke(request);
        if (!IsOnModel(canonicalName))
            throw call.ServerSetValues is not null
                ? new InvalidOperationException($"Server values are written on a Create only, not on '{request.Name}'.")
                : new NotSupportedException($"Request '{request.Name}' is not supported yet.");
        if (FileMessages.Contains(canonicalName)) return await ExecuteFilesAsync(request, canonicalName, call, ct);
        if (IsAccessMessage(canonicalName)) return await ExecuteAccessAsync(request, canonicalName, call, ct);
        if (IsRoleCurrencyOrChangeMessage(canonicalName)) return await ExecuteRoleCurrencyOrChangeAsync(request, canonicalName, call, ct);
        if (QueueSchema.Messages.Contains(canonicalName)) return await ExecuteQueueAsync(request, call, ct);
        if (canonicalName == PipelineExecutor.ExecuteWorkflowMessage) throw ExecuteWorkflowRefusal(request, call);
        if (canonicalName == CalculateRollupFieldMessage) return await CalculateRollupFieldAsync(request, call, ct);
        if (DuplicateMessages.Contains(canonicalName)) return await ExecuteDuplicatesAsync(request, canonicalName, call, ct);
        if (MailMessages.Contains(canonicalName)) return await ExecuteMailAsync(request, canonicalName, call, ct);
        if (ElasticMessages.Contains(canonicalName)) return await ExecuteElasticAsync(request, canonicalName, call, ct);
        return await ExecuteCrudAsync(request, canonicalName, call, ct);
    }

    /// <summary>
    /// ExecuteWorkflow at the core (S.2e3c1 Task 6): its stage 30 is <c>IWorkflowPipelineHook.ExecuteWorkflowAsync</c>, which the
    /// pipeline runs (plan 2.14, W21), so the core refuses it with today's texts (the check of server values first, as the SDK handler did).
    /// </summary>
    private static InvalidOperationException ExecuteWorkflowRefusal(Request request, CoreCall call) =>
        call.ServerSetValues is not null
            ? new InvalidOperationException($"Server values are written on a Create only, not on '{request.Name}'.")
            : new InvalidOperationException("ExecuteWorkflow runs through the pipeline, which hands it to the classic workflows.");

    /// <summary>
    /// The queue messages (S.2e3c1 Task 5) on the model request (<see cref="Core.QueueMessages"/>, plan 4.1a): the item and membership
    /// writes run through the pipeline, one level deeper (decision 4), as model requests the SDK boundary (<see cref="CoreSdkBoundary"/>)
    /// pairs with today's request classes.
    /// </summary>
    /// <exception cref="InvalidOperationException">Server values (written on a Create only).</exception>
    private Task<Response> ExecuteQueueAsync(Request request, CoreCall call, CancellationToken ct)
    {
        if (call.ServerSetValues is not null)
            throw new InvalidOperationException($"Server values are written on a Create only, not on '{request.Name}'.");
        return QueueMessages.ExecuteAsync(request, call.Caller, call.Session, call.Nested, ct);
    }

    /// <summary>
    /// A message answered outside the pipeline, named <paramref name="canonicalName"/> (the canonical case of
    /// <see cref="NonPipelineMessages"/>, or the request's own name), on the model request: the access reads, RetrieveUserPrivileges, the
    /// six metadata reads (<see cref="MetadataReads.Execute"/> on the published cache, S.2e3c3b2b2 Decision 4) and the reads and refusals
    /// of <see cref="ExecuteNonPipelineReadAsync"/> run their model body (<see cref="AccessMessages"/>, in the caller's session, so a
    /// plug-in's call sees its uncommitted rows: plan 3.5 UI-1b final review, I3); the five audit messages run theirs
    /// (<see cref="AuditMessages.ExecuteAsync"/>, S.2f2 Decision 5) in the caller's session too, so the reads see its uncommitted rows
    /// and the deletes roll back with it. Any other name is refused with today's text (the SDK switch's before S.2f2), before anything
    /// crosses to the SDK.
    /// </summary>
    /// <exception cref="NotSupportedException">A name that is no such message.</exception>
    private async Task<Response> ExecuteNonPipelineMessageAsync(Request request, string canonicalName, Caller caller, DataSession session,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        MessageRequest.Value?.Invoke(request);
        // The caller is checked first, as the SDK switch did before S.2f2.
        ArgumentNullException.ThrowIfNull(caller);
        if (!IsNonPipelineOnModel(canonicalName)) throw new NotSupportedException($"Request '{request.Name}' is not supported yet.");
        return canonicalName switch
        {
            _ when AuditMessages.IsAuditMessage(canonicalName) => await auditMessages.ExecuteAsync(request, caller, session, ct),
            AccessMessages.RetrievePrincipalAccess or AccessMessages.RetrieveSharedPrincipalsAndAccess =>
                await accessMessages.ExecuteAsync(request, caller, session, ct),
            "RetrieveUserPrivileges" => await RetrieveUserPrivilegesAsync(request, caller, session, ct),
            _ when MetadataReads.Messages.Contains(canonicalName) => MetadataReads.Execute(store, request),
            _ when IsNonPipelineRead(canonicalName) => await ExecuteNonPipelineReadAsync(request, canonicalName, caller, session, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(canonicalName), canonicalName, "Not a message answered outside the pipeline on the model."),
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// S.2e3c1 (Task 4): read on the model request, its name and its <c>Relationship</c> (a <see cref="RelationshipName"/>); no SDK request
    /// is built. Associate/Disassociate over a security relationship: its intersect (<c>systemuserroles</c>, <c>teamroles</c>,
    /// <c>teammembership</c>, <c>systemuserprofiles</c>, <c>teamprofiles</c>), over a saved many-to-many relationship: its intersect
    /// entity; AddPrivilegesRole, ReplacePrivilegesRole, RemovePrivilegeRole: <c>roleprivileges</c>; AddUserToRecordTeam,
    /// RemoveUserFromRecordTeam: <c>team</c>, <c>teammembership</c> and <c>principalobjectaccess</c> (plan 2.16, ruling A9);
    /// PublishDuplicateRule, UnpublishDuplicateRule: <c>duplicaterule</c>.
    /// </remarks>
    public IReadOnlyCollection<string> WrittenEntities(Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        switch (CoreMessages.TryGetValue(request.Name ?? "", out var canonical) ? canonical : request.Name)
        {
            case "Associate" or "Disassociate":
                if (!request.Parameters.TryGetValue("Relationship", out var r) || r is not RelationshipName relationship) return [];
                if (SecurityAdministration.FindRelationship(relationship.SchemaName) is { } security) return [security.IntersectEntity];
                return store.GetRelationshipDefinition(relationship.SchemaName ?? "") is Model.Metadata.ManyToManyRelationship manyToMany
                    ? [manyToMany.IntersectEntityName!]
                    : [];
            case "AddPrivilegesRole" or "ReplacePrivilegesRole" or "RemovePrivilegeRole":
                return [RolePrivileges];
            case AccessTeamRules.AddUserToRecordTeam or AccessTeamRules.RemoveUserFromRecordTeam:
                return [Team, "teammembership", PrincipalObjectAccess];
            case DuplicateRulePublisher.PublishMessage or DuplicateRulePublisher.UnpublishMessage:
                return [DuplicateDetectionSchema.Rule];
            default:
                return [];
        }
    }

    /// <summary>
    /// One of the eight CRUD messages, named <paramref name="canonicalName"/> (the canonical case of <see cref="CoreMessages"/>), on the
    /// model request. The order of the reads and checks is the one of the SDK handlers it replaces, so the same fault comes first.
    /// </summary>
    /// <exception cref="InvalidOperationException">Server values on a message other than Create.</exception>
    /// <exception cref="XrmdFaultException">400 for a missing parameter or one of another type (named with today's SDK type); the
    /// faults of the model bodies.</exception>
    private async Task<Response> ExecuteCrudAsync(Request request, string canonicalName, CoreCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(call);
        // S.2e3c3b1 (Decision 4): before anything can fail, so the boundary keeps the caller's Entity as it did when it read the store.
        if (canonicalName is "Create" or "Update" && request.Parameters.TryGetValue("Target", out var written) && written is Record writeTarget)
            MarkElastic(writeTarget);
        if (call.ServerSetValues is not null && canonicalName != "Create")
            throw new InvalidOperationException($"Server values are written on a Create only, not on '{request.Name}'.");
        CrudRequest.Value?.Invoke(request);
        var (caller, session) = (call.Caller, call.Session);
        switch (canonicalName)
        {
            case "Create":
                var created = Parameter<Record>(request, "Target", "Entity");
                var detectOnCreate = DetectDuplicates(request);
                var id = await CreateRecordAsync(session, caller, created, PendingMailSecrets.Claim(created), ct,
                    detectOnCreate, call.ServerSetValues);
                if (ComponentTypeOf(created) is { } componentType)
                    await tracker.TrackAsync(session, componentType, id, SolutionUniqueName(request), ct, markActive: caller != Caller.Internal);
                await MarkParentChangedAsync(session, caller, created.LogicalName, id, null, ct);
                return await WithSessionTokenAsync(session, TableOf(created.LogicalName), id,
                    new Response { Name = "Create", Results = { ["id"] = id } }, ct);
            case "Retrieve":
                UnmaskedData.Refuse(request);
                var target = Parameter<RecordReference>(request, "Target", "EntityReference");
                var columns = request.Parameters.TryGetValue("ColumnSet", out var c) ? c as ColumnSelection : null;
                var record = await RetrieveRecordAsync(session, caller, target.LogicalName, target.Id, columns, ct,
                    ElasticRecordKey.Of(TableOf(target.LogicalName), target, request));
                return new Response { Name = "Retrieve", Results = { ["Entity"] = record } };
            case "Update":
                var updated = Parameter<Record>(request, "Target", "Entity");
                var updatedTable = TableOf(updated.LogicalName);
                // Plan 3.4: an elastic row is found in its partition first (404), under an update lock.
                await ElasticRecords.BeforeUpdateAsync(session, updatedTable, updated, request, ct);
                // SetState runs as an Update the pipeline marks with its own audit action (ruling A6).
                var detectOnUpdate = DetectDuplicates(request);
                await UpdateRecordAsync(session, caller, updated, AuditActionHint.Of(request) ?? AuditActions.Update, null,
                    PendingMailSecrets.Claim(updated), null, ct, detectOnUpdate);
                return await WithSessionTokenAsync(session, updatedTable, UpdateId(updated, updatedTable, SystemAttributes.PrimaryIdName(updatedTable)),
                    new Response { Name = "Update" }, ct);
            case "Delete":
                var deleted = Parameter<RecordReference>(request, "Target", "EntityReference");
                var deletedId = await ElasticRecords.BeforeDeleteAsync(session, TableOf(deleted.LogicalName), deleted, request, ct);
                await DeleteRecordAsync(session, caller, deleted.LogicalName, deletedId, call.Nested, ct);
                return new Response { Name = "Delete" };
            case "RetrieveMultiple":
                UnmaskedData.Refuse(request);
                // A front end that built the query model itself passes it along (QueryModelHint); a plug-in that replaced Query wins.
                var model = QueryModelHint.Of(request) ?? ReadQuery(request);
                model = ElasticQueryRules.ApplyRequest(model, request, store);
                var collection = await RetrieveRecordsAsync(session, caller, model, ct);
                return new Response { Name = "RetrieveMultiple", Results = { ["EntityCollection"] = collection } };
            case "Assign":
                var assigned = Parameter<RecordReference>(request, "Target", "EntityReference");
                await AssignRecordAsync(session, caller, assigned, Parameter<RecordReference>(request, "Assignee", "EntityReference"), ct);
                return new Response { Name = "Assign" };
            case "Associate":
            case "Disassociate":
                var associate = canonicalName == "Associate";
                await AssociateRecordsAsync(session, caller, Parameter<RecordReference>(request, "Target", "EntityReference"),
                    Parameter<RelationshipName>(request, "Relationship", "Relationship"),
                    Parameter<RecordReferenceCollection>(request, "RelatedEntities", "EntityReferenceCollection"), associate, ct);
                return new Response { Name = canonicalName };
            default:
                throw new ArgumentOutOfRangeException(nameof(canonicalName), canonicalName, "Not a CRUD message.");
        }
    }

    /// <summary>
    /// S.2e3c3b1 (Decision 4): marks the Target of a Create or Update on an elastic table (<see cref="CoreTargetMarks"/>) before the body
    /// runs (and before the server values are checked, so a refused call is kept in step as before), so the SDK boundary keeps the
    /// caller's <c>Entity</c> in step with what the write by key fills (ids, <c>partitionid</c>) without reading the metadata store.
    /// </summary>
    private void MarkElastic(Record target)
    {
        if (store.GetTable(target.LogicalName ?? "") is { } table && ElasticTables.IsElastic(table)) CoreTargetMarks.MarkElastic(target);
    }

    /// <summary>
    /// A required parameter of the model <paramref name="request"/>; InvalidArgument (400) when missing or of another type, the type
    /// named as the SDK one a caller passes (<paramref name="sdkTypeName"/>), as the SDK handlers said it.
    /// </summary>
    internal static T Parameter<T>(Request request, string name, string sdkTypeName) where T : class =>
        request.Parameters.TryGetValue(name, out var value) && value is T typed
            ? typed
            : throw XrmdFaultException.InvalidArgument($"Required parameter '{name}' of request '{request.Name}' is missing or not a {sdkTypeName}.");

    /// <summary>
    /// A required string parameter of the model <paramref name="request"/>; InvalidArgument (400) when missing, empty or not a string,
    /// with the SDK handlers' text.
    /// </summary>
    internal static string StringParameter(Request request, string name) =>
        request.Parameters.TryGetValue(name, out var value) && value is string { Length: > 0 } text
            ? text
            : throw XrmdFaultException.InvalidArgument($"Required parameter '{name}' of request '{request.Name}' is missing.");

    /// <summary>The model <c>DetectDuplicates</c>: true when <c>SuppressDuplicateDetection</c> is false (plan 2.15, ruling D1).</summary>
    /// <exception cref="XrmdFaultException">400 for a value that is not a Boolean.</exception>
    internal static bool DetectDuplicates(Request request)
    {
        if (!request.Parameters.TryGetValue(DuplicateFinder.SuppressParameter, out var value)) return false;
        return value is bool suppress
            ? !suppress
            : throw XrmdFaultException.InvalidArgument(
                $"The parameter '{DuplicateFinder.SuppressParameter}' of request '{request.Name}' must be a Boolean, got '{value ?? "null"}'.");
    }

    /// <summary>The optional <c>SolutionUniqueName</c> parameter (a Create in a solution); null when absent or empty.</summary>
    private static string? SolutionUniqueName(Request request) =>
        request.Parameters.TryGetValue("SolutionUniqueName", out var value) && value is string { Length: > 0 } name ? name : null;

    /// <summary>
    /// The component type of a created record (the model counterpart of the removed SDK <c>ComponentType.OfRow</c>): a <c>workflow</c> row is a component only as a
    /// definition.
    /// </summary>
    private static int? ComponentTypeOf(Record record) =>
        ComponentType.OfTable(record.LogicalName) is { } type
        && (type != ComponentType.Workflow || ComponentType.IsWorkflowDefinition(
            record.Attributes.TryGetValue(WorkflowSchema.TypeColumn, out var value) ? value is ChoiceValue choice ? choice.Value : value : null))
            ? type
            : null;

    /// <summary>
    /// The query of a RetrieveMultiple request, read from its <c>Query</c> parameter: a model query definition, or (through
    /// <see cref="CoreSdkBridges.ReadQuery"/>) any other value, which the SDK reader answers or refuses as today.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 for an invalid or unsupported query, or a missing one.</exception>
    private static QueryModel ReadQuery(Request request)
    {
        var query = request.Parameters.TryGetValue("Query", out var value) ? value : null;
        if (query is RecordQuery or AttributeQuery or FetchQuery) return ReadQuery((QueryDefinition)query);
        try
        {
            return CoreSdkBridges.ReadQuery(query, request.Name);
        }
        catch (XrmdValidationException ex)
        {
            throw XrmdFaultException.InvalidArgument(ex.Message);
        }
    }

    /// <summary>
    /// Reads a model query definition into the query model (S.2e4b, Decision 4): a <see cref="RecordQuery"/> or
    /// <see cref="AttributeQuery"/> through <see cref="QueryExpressionReader"/>, a <see cref="FetchQuery"/> through
    /// <see cref="FetchXmlParser"/>, as the SDK overload of <c>ReadQuery</c> reads their SDK twins.
    /// </summary>
    /// <exception cref="XrmdFaultException">InvalidArgument (400) for an invalid or unsupported query.</exception>
    internal static QueryModel ReadQuery(QueryDefinition query)
    {
        ArgumentNullException.ThrowIfNull(query);
        try
        {
            return query switch
            {
                RecordQuery expression => QueryExpressionReader.Read(expression),
                AttributeQuery byAttribute => QueryExpressionReader.Read(byAttribute),
                FetchQuery fetch => FetchXmlParser.Parse(fetch.Text!),
                _ => throw XrmdFaultException.InvalidArgument($"Query type '{query.GetType().Name}' is not supported."),
            };
        }
        catch (XrmdValidationException ex)
        {
            throw XrmdFaultException.InvalidArgument(ex.Message);
        }
    }

    /// <summary>
    /// <paramref name="response"/> with the session token of the write of <paramref name="id"/> on an elastic table
    /// (<see cref="ElasticRecords.SessionTokenAsync"/>); unchanged for a standard table. Internal for the elastic Upsert
    /// (<see cref="ElasticUpsert"/>, S.2e4d2 Decision 3).
    /// </summary>
    internal static async Task<Response> WithSessionTokenAsync(DataSession s, Model.Metadata.TableDefinition table,
        Guid id, Response response, CancellationToken ct)
    {
        if (await ElasticRecords.SessionTokenAsync(s, table, id, ct) is { } token) response.Results[ElasticRecords.SessionToken] = token;
        return response;
    }
}
