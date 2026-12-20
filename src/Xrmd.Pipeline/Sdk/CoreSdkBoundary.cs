using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;

namespace Xrmd.Pipeline;

/// <summary>
/// S.2e3c3b1 (Decision 3): the core's SDK boundary, the one place where a call of <see cref="IPipelineCore"/> crosses between the SDK
/// and the model. The core answers on the model only (Decision 2); what its entry adapter did for an SDK caller (S.2e3a, S.2e3b,
/// S.2e3c1) happens here, in the same order and with the same mirror, so an SDK caller sees the same responses (CLR types included),
/// faults, stored rows and in-place changes to its request as before the move.
/// <para>
/// Two layers. The internal members (<see cref="CoreAsync"/>, <see cref="NonPipelineAsync"/>, <see cref="ImageAsync"/>) work on a model
/// request and a mirror the caller holds: the pipeline's stage 30 calls them with its chain mirror. The one public member,
/// <see cref="ExecuteNonPipelineAsync"/>, takes the SDK request of a caller that still holds it (the plug-in and activity services): it
/// crosses the request into the model with a mirror of the call, which it registers for the model request
/// (<see cref="SdkMirror.Register"/>), calls the internal member and crosses the answer back with the same mirror, so the response the
/// caller gets is the core's typed instance. It is a plain static method, not an extension: a caller names the boundary, so the SDK
/// crossing is visible at the call. The SDK members only tests called are test copies since S.2i2b (Decision 6).
/// </para>
/// </summary>
public static class CoreSdkBoundary
{
    /// <summary>
    /// Test seam: called by <see cref="ImageAsync"/> with each image record it wrote out into the mirror named for it and that SDK
    /// twin (S.2e3c3b1, Decision 3: <c>CoreHandOff.ImageRead</c>, moved).
    /// </summary>
    internal static readonly AsyncLocal<Action<Entity, Record>?> ImageRead = new();

    /// <summary>
    /// <see cref="IPipelineCore.ExecuteCoreAsync"/> for a caller that holds <paramref name="mirror"/>, the mirror registered for
    /// <paramref name="request"/> (the pipeline's chain mirror, or the call's own mirror of an SDK caller). A message
    /// on the model (<see cref="IPipelineCore.IsCoreMessage"/>) runs as the core's entry adapter ran it (S.2e3b, Decisions 7 and 8;
    /// S.2e3c1, Decision 7): the nested delegate through <see cref="CrudNested"/>, the server values read in as model values, the
    /// caller's Target kept in step (<see cref="KeepCallerTarget"/>, also when the core fails), and the model response paired with
    /// today's typed SDK response (<see cref="CoreResponses.Typed"/>) in <paramref name="mirror"/>, either filled with plain copies of
    /// the rows of a Retrieve, RetrieveMultiple, RetrieveDuplicates or RetrieveEntityChanges (<see cref="CopyReadResults"/>) or written
    /// out once. The model response returned is that ordinary twin, not a shell. Since S.2f4 (Decision 3) the core answers every core
    /// message on the model: a name it does not answer on the model is no core message, and the core refuses it (unchanged, nothing
    /// paired).
    /// </summary>
    /// <remarks><see cref="CoreCall.ServerSetValues"/> of <paramref name="call"/> are SDK or model values, as
    /// <see cref="InvocationContext.ServerSetValues"/> are: an SDK value is read in, a model value is kept as it is.</remarks>
    /// <inheritdoc cref="IPipelineCore.ExecuteCoreAsync" path="/exception"/>
    internal static async Task<Response> CoreAsync(IPipelineCore core, Request request, SdkMirror mirror, CoreCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(core);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(mirror);
        ArgumentNullException.ThrowIfNull(call);
        if (!core.IsCoreMessage(request.Name ?? "")) return await core.ExecuteCoreAsync(request, call, ct);
        Response response;
        try
        {
            // The server values of a Create are SDK or model values (the pipeline's InvocationContext.ServerSetValues): an SDK value is
            // read in as a model value, a model value is kept.
            response = await core.ExecuteCoreAsync(request,
                call with { Nested = CrudNested(mirror, call.Nested), ServerSetValues = ModelValues(call.ServerSetValues) }, ct);
        }
        finally
        {
            KeepCallerTarget(mirror, request);
        }
        // The core answers a message on the model with its canonical name (S.2e3c3b1 Task 2, F2).
        var typed = CoreResponses.Typed(response.Name ?? "");
        mirror.Pair(response, typed);
        if (response.Name is "Retrieve" or "RetrieveMultiple" or "RetrieveDuplicates" or "RetrieveEntityChanges") CopyReadResults(response, typed);
        else mirror.Out(response);
        return response;
    }

    /// <summary>
    /// <see cref="IPipelineCore.ExecuteNonPipelineAsync"/> for a caller that holds <paramref name="mirror"/>, the mirror registered for
    /// <paramref name="request"/>. A message on the model (the access reads, RetrieveUserPrivileges, the reads of S.2e3c1 Task 6 and
    /// the six metadata reads of S.2e3c3b2b2, the five audit messages of S.2f2) answers with a model response of its own: it is paired
    /// with today's typed SDK response (<see cref="CoreResponses.Typed"/>) and written out once, as the core's entry adapter did. Since
    /// S.2f2 (Decision 5) no message answered outside the pipeline is bridged, so every response is the core's model response.
    /// </summary>
    /// <remarks>Precondition: <paramref name="mirror"/> is <c>SdkMirror.For(request)</c>, the mirror registered for
    /// <paramref name="request"/>.</remarks>
    /// <inheritdoc cref="IPipelineCore.ExecuteNonPipelineAsync" path="/exception"/>
    internal static async Task<Response> NonPipelineAsync(IPipelineCore core, Request request, SdkMirror mirror, Caller caller,
        DataSession session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(core);
        ArgumentNullException.ThrowIfNull(mirror);
        var response = await core.ExecuteNonPipelineAsync(request, caller, session, ct);
        mirror.Pair(response, CoreResponses.Typed(response.Name ?? ""));
        mirror.Out(response);
        return response;
    }

    /// <summary>
    /// <see cref="IPipelineCore.RetrieveImageAsync"/> with the record written out into <paramref name="mirror"/> once (S.2e3c1 Task 6,
    /// moved from the core), so the record's SDK twin there is the core's own <c>Entity</c> (the steps' images and the SDK callers read
    /// it); <see cref="ImageRead"/> is called with both. Null, with nothing converted, when the record does not exist.
    /// </summary>
    internal static async Task<Record?> ImageAsync(IPipelineCore core, RecordReference target, string[]? attributes, DataSession session,
        SdkMirror mirror, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(core);
        ArgumentNullException.ThrowIfNull(mirror);
        var record = await core.RetrieveImageAsync(target, attributes, session, ct);
        if (record is null) return record;
        var image = (Entity)mirror.Out(record)!;
        ImageRead.Value?.Invoke(image, record);
        return record;
    }

    /// <inheritdoc cref="IPipelineCore.ExecuteNonPipelineAsync"/>
    public static async Task<OrganizationResponse> ExecuteNonPipelineAsync(IPipelineCore core, OrganizationRequest request,
        Caller caller, DataSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(core);
        var (mirror, model) = Cross(request);
        return mirror.Out(await NonPipelineAsync(core, model, mirror, caller, session, ct))!;
    }

    /// <summary>
    /// The model twin of an SDK request in a mirror of its own, registered for it. An SDK request has no chain mirror of its own (only a
    /// model request is registered), so every call gets a fresh one; both directions of the call use it. No record team mark is copied:
    /// none can be set on an SDK request any more (S.2i2b, Decision 6).
    /// </summary>
    private static (SdkMirror Mirror, Request Model) Cross(OrganizationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var mirror = new SdkMirror();
        var model = mirror.In(request)!;
        SdkMirror.Register(model, mirror);
        return (mirror, model);
    }

    /// <summary>The server values of an SDK caller as model values (<see cref="SdkRecords.ValueToModel"/>).</summary>
    private static Dictionary<string, object?>? ModelValues(IReadOnlyDictionary<string, object?>? values) =>
        values?.ToDictionary(kv => kv.Key, kv => SdkRecords.ValueToModel(kv.Value), StringComparer.Ordinal);

    /// <summary>
    /// Ruling 8a: the rows of a Retrieve, RetrieveMultiple, RetrieveDuplicates (S.2e4b, Decision 6) or RetrieveEntityChanges answer go
    /// into the typed SDK response as plain copies, as the SDK handler built them before S.2e3b (RetrieveDuplicates' before S.2e4b),
    /// not through the chain mirror. S.2f5c (Decision 3): the change page, a top-level part, goes through
    /// <see cref="SdkMessages.TopValueToSdk"/>, the same as <see cref="SdkRecords.ValueToSdk"/> for every other result. An SDK caller
    /// that only reads them (the Web API, the organization service, a plug-in's own call) pays one copy per row and no mirror pairing.
    /// The model response stays paired with the typed one, so a reader that needs the same instances back (the observed pipeline: a step
    /// at stage 40, a workflow, <c>FinishResponse</c>) gets the model rows and writes them out through the mirror itself, which replaces
    /// the copies with mirror twins.
    /// </summary>
    private static void CopyReadResults(Response response, OrganizationResponse typed)
    {
        typed.ResponseName = response.Name;
        typed.Results.Clear();
        foreach (var (key, value) in response.Results) typed.Results[key] = SdkMessages.TopValueToSdk(value);
    }

    /// <summary>
    /// The in-place changes a write makes to its Target, carried to the Target's SDK twin, the caller's own instance (an SDK caller's
    /// <c>Entity</c> through the pipeline or an SDK caller of <see cref="CoreAsync"/>): before S.2e3b the SDK handler ran on it and changed it in
    /// place, as the SDK twins still do. The validation removes the values of calculated columns (removed from the twin, which writes
    /// nothing); a write by key (an elastic table, which the core marks on the Target, <see cref="CoreTargetMarks.IsElastic"/>; key
    /// attributes on the Target or on a reference value) gets ids and its <c>partitionid</c>, so the Target is written out into its twin.
    /// An Assign by key gets the assignee's id filled in the same way, and so does the <c>Target</c> by key of a CalculateRollupField
    /// (S.2e4a, Decision 6: the core fills the id of an elastic row's primary-id key in place, before any later fault). The elastic
    /// Upsert's Target follows the Create's and the Update's rule (S.2e4d2, Decision 3: the core marks it elastic before anything can
    /// fail and validates it in place, so its id and <c>partitionid</c> from the key, also when a later check refuses it, reach the
    /// caller's <c>Entity</c> as the SDK handler's in-place change did). A Target without an SDK twin (a model caller) has nothing to keep.
    /// Invariant: the model bodies do change the Target in place (validation strips calculated values, a write by key fills ids and
    /// <c>partitionid</c>), and this method is what copies exactly those changes onto the caller's <c>Entity</c>; the request itself
    /// is otherwise current as it is, so the SDK request is not written out again.
    /// </summary>
    private static void KeepCallerTarget(SdkMirror mirror, Request request)
    {
        if ((IsMessage(request, "Create") || IsMessage(request, "Update") || IsMessage(request, "Upsert"))
            && request.Parameters.TryGetValue("Target", out var target)
            && target is Record record && mirror.TryGetSdk(record, out var twin) && twin is Entity entity)
        {
            if (CoreTargetMarks.IsElastic(record) || record.KeyAttributes.Count > 0
                || record.Attributes.Values.Any(v => v is RecordReference { KeyAttributes.Count: > 0 }))
                mirror.Out(record);
            else
                foreach (var name in entity.Attributes.Keys.Where(name => !record.Contains(name)).ToList()) entity.Attributes.Remove(name);
        }
        else if (IsMessage(request, "Assign") && request.Parameters.TryGetValue("Assignee", out var assignee)
                 && assignee is RecordReference { KeyAttributes.Count: > 0 } byKey && mirror.TryGetSdk(byKey, out _))
            mirror.Out(byKey);
        else if (IsMessage(request, "CalculateRollupField") && request.Parameters.TryGetValue("Target", out var rollupTarget)
                 && rollupTarget is RecordReference { KeyAttributes.Count: > 0 } rollupByKey && mirror.TryGetSdk(rollupByKey, out _))
            mirror.Out(rollupByKey);
    }

    /// <summary>True when <paramref name="request"/> is the core message <paramref name="canonicalName"/> (any case, as the core's
    /// lookup of its canonical name).</summary>
    private static bool IsMessage(Request request, string canonicalName) =>
        string.Equals(request.Name, canonicalName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The model nested delegate a CRUD body calls (the cascaded children of a Delete), through the chain mirror: the request the core
    /// built is registered with the mirror and written out into today's typed SDK request (<see cref="CoreResponses.TypedRequest"/>, a
    /// <see cref="DeleteRequest"/> for a cascaded child) carrying the SDK cascade mark. The guard and the pipeline read the cascade mark
    /// on the model request; the SDK copy serves only the SDK-typed callers of <see cref="CoreAsync"/> and a plug-in that casts
    /// the request. The model delegate runs on the model request itself. The answer the core gets is current (S.2f5c, Decision 4): when
    /// the mirror holds its SDK twin (an unread shell, or a response the pipeline answered after its steps, which a post-operation step
    /// may have changed), that twin is read in first, so its results are the ones the SDK response holds; otherwise the answer is
    /// returned as it is.
    /// </summary>
    private static NestedRequest? CrudNested(SdkMirror mirror, NestedRequest? nested) =>
        nested is null
            ? null
            : async (request, ct) =>
            {
                SdkMirror.Register(request, mirror);
                if (!mirror.TryGetSdk(request, out _)) mirror.Pair(request, CoreResponses.TypedRequest(request.Name));
                var sdk = mirror.Out(request)!;
                if (CascadeHint.IsMarked(request)) CascadeHintSdk.Mark(sdk);
                var answer = await nested(request, ct);
                if (answer is null) return answer!;
                return mirror.TryGetSdk(answer, out var twin) && twin is OrganizationResponse response ? mirror.In(response)! : answer;
            };
}

/// <summary>
/// The typed SDK response of each message on the model (S.2e3b, Decision 7; S.2e3c1, Decision 4): the boundary (<see cref="CoreSdkBoundary"/>;
/// the core's entry adapter before S.2e3c3b1, Decision 3) pairs the model response of a handler with one of these and writes it out
/// once, so a caller that takes the SDK response (the pipeline, an SDK caller of the boundary) gets the typed object filled. The core's
/// SDK twins reach it through <c>InternalsVisibleTo</c>.
/// </summary>
internal static class CoreResponses
{
    /// <summary>A new typed response for <paramref name="canonicalName"/>, its <c>ResponseName</c> set.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The name is not a message on the model (ordinal, canonical case).</exception>
    public static OrganizationResponse Typed(string canonicalName)
    {
        OrganizationResponse response = canonicalName switch
        {
            "Create" => new CreateResponse(),
            "Retrieve" => new RetrieveResponse(),
            "Update" => new UpdateResponse(),
            "Delete" => new DeleteResponse(),
            "RetrieveMultiple" => new RetrieveMultipleResponse(),
            "Assign" => new AssignResponse(),
            "Associate" => new AssociateResponse(),
            "Disassociate" => new DisassociateResponse(),
            // S.2e3c1 Task 3: access, sharing and record teams.
            "GrantAccess" => new GrantAccessResponse(),
            "ModifyAccess" => new ModifyAccessResponse(),
            "RevokeAccess" => new RevokeAccessResponse(),
            "RetrievePrincipalAccess" => new RetrievePrincipalAccessResponse(),
            "RetrieveSharedPrincipalsAndAccess" => new RetrieveSharedPrincipalsAndAccessResponse(),
            "AddUserToRecordTeam" => new AddUserToRecordTeamResponse(),
            "RemoveUserFromRecordTeam" => new RemoveUserFromRecordTeamResponse(),
            // S.2e3c1 Task 4: role privileges, exchange rate, change tracking.
            "AddPrivilegesRole" => new AddPrivilegesRoleResponse(),
            "ReplacePrivilegesRole" => new ReplacePrivilegesRoleResponse(),
            "RemovePrivilegeRole" => new RemovePrivilegeRoleResponse(),
            "RetrieveUserPrivileges" => new RetrieveUserPrivilegesResponse(),
            "RetrieveExchangeRate" => new RetrieveExchangeRateResponse(),
            "RetrieveEntityChanges" => new RetrieveEntityChangesResponse(),
            // S.2e3c1 Task 5: queues.
            "AddToQueue" => new AddToQueueResponse(),
            "RemoveFromQueue" => new RemoveFromQueueResponse(),
            "RouteTo" => new RouteToResponse(),
            "AddPrincipalToQueue" => new AddPrincipalToQueueResponse(),
            "PickFromQueue" => new PickFromQueueResponse(),
            "ReleaseToQueue" => new ReleaseToQueueResponse(),
            "RetrieveUserQueues" => new RetrieveUserQueuesResponse(),
            // S.2e3c1 Task 6: the non-pipeline reads.
            "WhoAmI" => new WhoAmIResponse(),
            "RetrieveAppComponents" => new RetrieveAppComponentsResponse(),
            "RetrieveUnpublished" => new RetrieveUnpublishedResponse(),
            "InitializeFrom" => new InitializeFromResponse(),
            "RetrieveFormattedImportJobResults" => new RetrieveFormattedImportJobResultsResponse(),
            // X.18: the read of a secret environment variable (the SDK has no typed response of that name).
            "RetrieveEnvironmentVariableSecretValue" => new OrganizationResponse(),
            // S.2e3c3b2b2 Task 4: the six metadata reads.
            "RetrieveEntity" => new RetrieveEntityResponse(),
            "RetrieveAttribute" => new RetrieveAttributeResponse(),
            "RetrieveRelationship" => new RetrieveRelationshipResponse(),
            "RetrieveOptionSet" => new RetrieveOptionSetResponse(),
            "RetrieveAllOptionSets" => new RetrieveAllOptionSetsResponse(),
            "RetrieveAllEntities" => new RetrieveAllEntitiesResponse(),
            // S.2e4a Decision 6: the rollup message.
            "CalculateRollupField" => new CalculateRollupFieldResponse(),
            // S.2e4b Decision 5: the duplicate detection messages.
            "PublishDuplicateRule" => new PublishDuplicateRuleResponse(),
            "UnpublishDuplicateRule" => new UnpublishDuplicateRuleResponse(),
            "RetrieveDuplicates" => new RetrieveDuplicatesResponse(),
            "BulkDetectDuplicates" => new BulkDetectDuplicatesResponse(),
            // S.2e4c2 Decision 4: the mail messages.
            "SendEmail" => new SendEmailResponse(),
            "GetTrackingTokenEmail" => new GetTrackingTokenEmailResponse(),
            // S.2e4d2 Decision 2: the Cosmos query, answered with the plain response its SDK handler returned.
            "ExecuteCosmosSqlQuery" => new OrganizationResponse(),
            // S.2e4d2 Decision 3: the elastic Upsert (a standard one is answered by the pipeline's merge stage, never by the core).
            "Upsert" => new UpsertResponse(),
            // S.2f2 Decision 5: the audit messages, answered outside the pipeline.
            "RetrieveAuditDetails" => new RetrieveAuditDetailsResponse(),
            "RetrieveRecordChangeHistory" => new RetrieveRecordChangeHistoryResponse(),
            "RetrieveAttributeChangeHistory" => new RetrieveAttributeChangeHistoryResponse(),
            "DeleteRecordChangeHistory" => new DeleteRecordChangeHistoryResponse(),
            "DeleteAuditData" => new DeleteAuditDataResponse(),
            // S.2f4 Decision 3: the file messages.
            "InitializeFileBlocksUpload" => new InitializeFileBlocksUploadResponse(),
            "UploadBlock" => new UploadBlockResponse(),
            "CommitFileBlocksUpload" => new CommitFileBlocksUploadResponse(),
            "DeleteFile" => new DeleteFileResponse(),
            "InitializeFileBlocksDownload" => new InitializeFileBlocksDownloadResponse(),
            "DownloadBlock" => new DownloadBlockResponse(),
            _ => throw new ArgumentOutOfRangeException(nameof(canonicalName), canonicalName, "Not a message on the model."),
        };
        response.ResponseName = canonicalName;
        return response;
    }

    /// <summary>
    /// A new typed request for <paramref name="name"/> (S.2e3b Task 8: the twin of a request the core issues on the model, such as the
    /// Delete of a cascaded child, which the security guard and the plug-ins see as before; S.2e3c1 Task 5, Decision 4: the Create,
    /// Update and Delete of <c>queueitem</c> and the Associate of <c>queuemembership_association</c> the queue messages issue; S.2e4c2,
    /// Decision 2: the AddToQueue an incoming email's import issues on the model, which steps see as the <see cref="AddToQueueRequest"/>
    /// the importer built before): one of the eight CRUD requests, <see cref="AddToQueueRequest"/>, or a plain
    /// <see cref="OrganizationRequest"/> of that name for any other message.
    /// </summary>
    public static OrganizationRequest TypedRequest(string? name) => name switch
    {
        "Create" => new CreateRequest(),
        "Retrieve" => new RetrieveRequest(),
        "Update" => new UpdateRequest(),
        "Delete" => new DeleteRequest(),
        "RetrieveMultiple" => new RetrieveMultipleRequest(),
        "Assign" => new AssignRequest(),
        "Associate" => new AssociateRequest(),
        "Disassociate" => new DisassociateRequest(),
        "AddToQueue" => new AddToQueueRequest(),
        _ => new OrganizationRequest(name),
    };

    /// <summary>True for the eight CRUD names <see cref="Typed"/> answers.</summary>
    public static bool IsCrud(string canonicalName) =>
        canonicalName is "Create" or "Retrieve" or "Update" or "Delete" or "RetrieveMultiple" or "Assign" or "Associate" or "Disassociate";
}
