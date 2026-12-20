using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Elastic;
using Xrmd.Core.Errors;
using Xrmd.Core.Solutions;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Bulk;
using Xrmd.Pipeline.Merge;
using Xrmd.Query;
using Xrmd.Query.FetchXml;
using Xrmd.Query.Model;
using Xrmd.Solution;

namespace Xrmd.Core;

/// <remarks>
/// The SDK edge of the organization service (S.2e3c3b2a, Decision 2): the <see cref="IOrganizationService"/> members. Each crosses
/// the caller's request into the model once (<see cref="RunAsync(OrganizationRequest, bool, CancellationToken)"/>) and answers with the
/// SDK twin of the model response the pipeline gives back.
/// Create, Retrieve, Update, Delete, RetrieveMultiple, Assign, SetState, Associate, Disassociate and custom actions run
/// through the plug-in <see cref="PipelineExecutor"/>;
/// WhoAmI, the six metadata reads, the metadata writes (<see cref="MetadataOperations"/>), the audit messages
/// (<see cref="AuditMessages"/>) and the autonumber seed messages (<see cref="AutoNumberMessages"/>) do not. The metadata reads
/// (RetrieveEntity, RetrieveAttribute, RetrieveRelationship, RetrieveOptionSet, RetrieveAllOptionSets, RetrieveAllEntities) cross
/// into the model and are answered there (<see cref="ReadMetadataSdkAsync"/>, S.2e3c3b2b2); the metadata writes stay on the SDK
/// (<see cref="MetadataOperations.ExecuteAsync"/>).
/// The synchronous SDK members block on the <c>*Async</c> ones, which front ends should call directly.
/// Since S.2i2b (Decision 2) the edge reads in and writes out the messages it answers outside the pipeline itself, and calls the model
/// members: <see cref="CoreOperations.RetrieveUserPrivilegesAsync(Request, Caller, DataSession, CancellationToken)"/>,
/// <see cref="CoreOperations.RetrieveAppComponentsAsync(Request, Caller, DataSession, CancellationToken)"/>,
/// <see cref="CoreOperations.InitializeFromAsync(Request, Caller, DataSession, CancellationToken)"/>,
/// <see cref="CoreOperations.RetrieveEnvironmentVariableSecretValueAsync(Request, Caller, DataSession, CancellationToken)"/>,
/// <see cref="CoreOperations.WhoAmIOf"/>, <see cref="CoreOperations.ImportJobIdParameter(Request)"/>,
/// <see cref="CoreOperations.FormattedImportJobResults(Record)"/>, <see cref="CoreOperations.UnpublishedTarget(Request)"/>,
/// <see cref="CoreOperations.ValidateRecord"/>, <see cref="CoreOperations.TableOf"/>,
/// <see cref="AccessMessages.ExecuteAsync(Request, Caller, DataSession, CancellationToken)"/> and
/// <see cref="UnmaskedData.Refuse(object?)"/>. Since S.2i2b (Decision 5) it also writes out the answers of the autonumber and time zone
/// messages (<see cref="AutoNumberMessages.ExecuteAsync(Request, Caller, DataSession?, CancellationToken)"/>,
/// <see cref="TimeZoneMessages.Execute(Request)"/>) and reads an SDK query in itself (<see cref="ReadQuery(QueryBase)"/>).
/// </remarks>
public sealed partial class OrganizationService : IOrganizationService
{
    public Guid Create(Entity entity) => CreateAsync(entity).GetAwaiter().GetResult();

    public Entity Retrieve(string entityName, Guid id, ColumnSet columnSet) =>
        RetrieveAsync(entityName, id, columnSet).GetAwaiter().GetResult();

    public void Update(Entity entity) => UpdateAsync(entity).GetAwaiter().GetResult();

    public void Delete(string entityName, Guid id) => DeleteAsync(entityName, id).GetAwaiter().GetResult();

    public OrganizationResponse Execute(OrganizationRequest request) => ExecuteAsync(request).GetAwaiter().GetResult();

    /// <summary>Runs an <see cref="AssociateRequest"/> (one-to-many relationships derived from lookups, and the security relationships).</summary>
    public void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) =>
        ExecuteAsync(new AssociateRequest
        {
            Target = new EntityReference(entityName, entityId), Relationship = relationship, RelatedEntities = relatedEntities,
        }).GetAwaiter().GetResult();

    /// <summary>Runs a <see cref="DisassociateRequest"/> (one-to-many relationships derived from lookups, and the security relationships).</summary>
    public void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) =>
        ExecuteAsync(new DisassociateRequest
        {
            Target = new EntityReference(entityName, entityId), Relationship = relationship, RelatedEntities = relatedEntities,
        }).GetAwaiter().GetResult();

    public EntityCollection RetrieveMultiple(QueryBase query) => RetrieveMultipleAsync(query).GetAwaiter().GetResult();

    /// <summary>
    /// Inserts the record. Id: <see cref="Entity.Id"/>, else the primary key attribute, else a new one. Sets
    /// createdon/modifiedon (UTC now), createdby/modifiedby (caller), owningbusinessunit, statecode 0/statuscode 1 when
    /// not given and, for user-owned entities, ownerid (default: caller) with owninguser.
    /// </summary>
    /// <exception cref="XrmdFaultException">InvalidArgument (400) for invalid input; ObjectDoesNotExist (404) for a
    /// lookup to a missing record; DuplicateRecord (412) when the id is taken; 403 when the caller has no systemuser.</exception>
    public Task<Guid> CreateAsync(Entity entity, CancellationToken ct = default) => CreateAsync(entity, null, ct);

    /// <summary>
    /// <see cref="CreateAsync(Entity, CancellationToken)"/> with the request's <c>SolutionUniqueName</c>: a row that is a
    /// solution component is also added to that solution (404 when it does not exist).
    /// </summary>
    public async Task<Guid> CreateAsync(Entity entity, string? solutionUniqueName, CancellationToken ct = default)
    {
        DemandNotLocked("Create");
        ValidateWrite(entity, isCreate: true); // before any connection: invalid input is a 400 whoever the caller is
        var request = new CreateRequest { Target = entity };
        if (!string.IsNullOrEmpty(solutionUniqueName)) request["SolutionUniqueName"] = solutionUniqueName;
        var response = await RunAsync(request, false, ct);
        return (Guid)response.Results["id"];
    }

    /// <summary>
    /// Reads one record with the columns of <paramref name="columnSet"/> (primary key first; <c>AllColumns</c> → every
    /// readable attribute; null/empty → the primary key only), through the <see cref="QueryExecutor"/>: lookups carry the
    /// target's name and the entity its formatted values, as in RetrieveMultiple.
    /// </summary>
    /// <exception cref="XrmdFaultException">InvalidArgument (400) for an unknown entity or column; ObjectDoesNotExist (404)
    /// when the record does not exist.</exception>
    public async Task<Entity> RetrieveAsync(string entityName, Guid id, ColumnSet columnSet, CancellationToken ct = default)
    {
        ops.TableOf(entityName); // an unknown entity is a 400 whoever the caller is (the model table, S.2i2b, Decision 2)
        var response = await RunAsync(
            new RetrieveRequest { Target = new EntityReference(entityName, id), ColumnSet = columnSet }, false, ct);
        return (Entity)response.Results["Entity"];
    }

    /// <summary>
    /// Writes only the given (updatable) attributes plus modifiedon/modifiedby. Read-only attributes are ignored, so a
    /// retrieved entity can be sent back. A new ownerid also moves owninguser and owningbusinessunit.
    /// </summary>
    /// <exception cref="XrmdFaultException">ObjectDoesNotExist (404) when the record or a referenced record does not exist.</exception>
    public async Task UpdateAsync(Entity entity, CancellationToken ct = default)
    {
        DemandNotLocked("Update");
        ValidateWrite(entity, isCreate: false);
        await RunAsync(new UpdateRequest { Target = entity }, false, ct);
    }

    /// <summary>
    /// Deletes the record through the pipeline. The Delete of a managed <c>solution</c> row is its uninstall instead (plan 2.6,
    /// ruling M9: <see cref="SolutionUninstaller"/>, outside the pipeline, in a transaction of its own, refused when it would
    /// drop data, ruling M10). Since S.2f6b1 the body is the model door's <see cref="DeleteRecordAsync"/> (its signature names no SDK
    /// type).
    /// </summary>
    /// <exception cref="XrmdFaultException">ObjectDoesNotExist (404) when the record does not exist; the refusals of the
    /// uninstall.</exception>
    public Task DeleteAsync(string entityName, Guid id, CancellationToken ct = default) => DeleteRecordAsync(entityName, id, ct);

    /// <summary>
    /// Runs a <see cref="QueryExpression"/>, <see cref="QueryByAttribute"/> or <see cref="FetchExpression"/> (see
    /// <see cref="QueryExecutor.ExecuteAsync"/>). The caller is resolved first.
    /// </summary>
    /// <exception cref="XrmdFaultException">403 when the caller has no systemuser; InvalidArgument (400) for an invalid or
    /// unsupported query; AggregateQueryRecordLimitExceeded (400).</exception>
    public Task<EntityCollection> RetrieveMultipleAsync(QueryBase query, CancellationToken ct = default) =>
        RetrieveMultipleAsync(query, null, ct);

    private async Task<EntityCollection> RetrieveMultipleAsync(QueryBase query, OrganizationRequest? source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        await callerResolver.ResolveAsync(ct); // before parsing, so that an unknown caller is a 403 whatever the query
        ReadQuery(query); // an invalid query is a 400 before any plug-in runs
        var request = new RetrieveMultipleRequest { Query = query };
        var response = await RunAsync(source is null ? request : CarryParameters(source, request), false, ct); // partitionId, plan 3.4
        return (EntityCollection)response.Results["EntityCollection"];
    }

    /// <summary>
    /// Runs a query already in the <see cref="QueryModel"/> form (frontends that build the AST themselves, such as the
    /// Web API) for the resolved caller (see <see cref="QueryExecutor.ExecuteAsync"/>).
    /// </summary>
    /// <exception cref="XrmdFaultException">403 when the caller has no systemuser; InvalidArgument (400) for an invalid or
    /// unsupported query; AggregateQueryRecordLimitExceeded (400).</exception>
    public async Task<EntityCollection> RetrieveMultipleAsync(QueryModel query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var request = QueryRequest(query);
        var mirror = new SdkMirror();
        SdkMirror.Register(request, mirror);
        var response = await RunAsync(request, null, ct);
        return mirror.TryGetSdk(response, out var sdk) && sdk is OrganizationResponse typed
            ? (EntityCollection)typed.Results["EntityCollection"]
            : throw new InvalidOperationException("The model response of 'RetrieveMultiple' has no SDK twin.");
    }

    /// <summary>
    /// Runs a data message through the pipeline as the resolved caller, at depth 1 (S.2e3c3b2a, Decisions 2, 4 and 5): the request
    /// crosses into the model once, here, in a mirror of its own registered for the model request; a create-only Upsert
    /// (<paramref name="createOnly"/>) marks the crossed model request (<see cref="StandardUpsert.MarkCreateOnly"/>), which the pipeline
    /// reads at stage 30. Nothing else is changed on the model after the crossing, so its SDK twin stays current. The answer is the SDK
    /// twin of the model response (the pipeline's own typed response, never written out again).
    /// </summary>
    /// <exception cref="XrmdFaultException">403 when the caller has no systemuser, else the faults of the model run.</exception>
    /// <exception cref="InvalidOperationException">The model response has no SDK twin (a server bug).</exception>
    /// <remarks>The conversion of the request (the mirror's read) is lenient: an undefined <c>PrivilegeDepth</c> or a null privilege
    /// crosses as it is and the core refuses it later, so the read raises no fault that could come before the 403.</remarks>
    private async Task<OrganizationResponse> RunAsync(OrganizationRequest request, bool createOnly, CancellationToken ct)
    {
        var mirror = new SdkMirror();
        return await RunCrossedAsync(mirror, mirror.In(request)!, request.RequestName, createOnly, ct);
    }

    /// <summary>
    /// The run of <see cref="RunAsync(OrganizationRequest, bool, CancellationToken)"/> after its read (S.2f5b): <paramref name="model"/>
    /// is the caller's request read into <paramref name="mirror"/>, its SDK twin current; it is registered for that mirror, marked
    /// create-only when <paramref name="createOnly"/>, run, and answered with the SDK twin of the model response.
    /// </summary>
    /// <exception cref="XrmdFaultException">403 when the caller has no systemuser, else the faults of the model run.</exception>
    /// <exception cref="InvalidOperationException">The model response has no SDK twin (a server bug).</exception>
    private async Task<OrganizationResponse> RunCrossedAsync(SdkMirror mirror, Request model, string requestName, bool createOnly,
        CancellationToken ct)
    {
        SdkMirror.Register(model, mirror);
        if (createOnly) StandardUpsert.MarkCreateOnly(model);
        var response = await RunAsync(model, null, ct);
        return mirror.TryGetSdk(response, out var sdk) && sdk is OrganizationResponse typed
            ? typed
            : throw new InvalidOperationException($"The model response of '{requestName}' has no SDK twin.");
    }

    /// <summary>
    /// <paramref name="to"/> with the parameters of <paramref name="from"/> that name the row's partition (<c>partitionId</c>), so
    /// the request the organization service rebuilds for the pipeline keeps them. The SDK twin of the model door's
    /// <c>CarryPartition</c>: a change to one goes to both.
    /// </summary>
    private static T CarryParameters<T>(OrganizationRequest from, T to) where T : OrganizationRequest
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        foreach (var (name, value) in from.Parameters)
            if (string.Equals(name, ElasticRecordKey.PartitionIdParameter, StringComparison.OrdinalIgnoreCase))
                to[name] = value;
        return to;
    }

    /// <summary>
    /// <paramref name="to"/> with the <see cref="ElasticRecords.SessionToken"/> of <paramref name="from"/>, if any. The SDK twin of the
    /// model door's <c>CarrySessionToken(Response, Response)</c>: a change to one goes to both.
    /// </summary>
    private static T CarrySessionToken<T>(OrganizationResponse from, T to) where T : OrganizationResponse
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (from.Results.TryGetValue(ElasticRecords.SessionToken, out var token)) to.Results[ElasticRecords.SessionToken] = token;
        return to;
    }

    /// <summary>
    /// True when the Retrieve or Delete of <paramref name="target"/> must reach the pipeline with the reference as given (its key
    /// attributes and partition): a reference by key, or any reference to an elastic table. The SDK twin of the model door's
    /// <c>NeedsKey(TableDefinition, RecordReference)</c>: a change to one goes to both.
    /// </summary>
    private static bool NeedsKey(TableDefinition table, EntityReference target)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(target);
        return target.KeyAttributes is { Count: > 0 } || ElasticTables.IsElastic(table);
    }

    /// <summary>
    /// The SDK edge of the elastic bulk fan-out (S.2e4d2 Decision 4, S.2f5b Decision 2): the bulk request is read into the model once,
    /// in a mirror of its own, and <see cref="ElasticBulkMessages.ExecuteAsync"/> runs the loop on the model. Each target's model
    /// single runs through the pipeline's model entry on one request chain over that mirror (<see cref="ModelRequestChain.Over"/>), so
    /// it runs on the caller's own objects and rows that share one value keep sharing it: the caller's target is read in again first
    /// (a step of an earlier target may have changed in place a value this target shares), the single is checked
    /// (<see cref="ValidateBulkSingle"/>) and the validation's in-place changes are written back into the caller's target, also when
    /// it throws. The answer is <see cref="BulkTargets.Response"/> of the singles' SDK responses, with the session token of the last
    /// write.
    /// </summary>
    private async Task<OrganizationResponse> ElasticBulkAsync(OrganizationRequest request, CancellationToken ct)
    {
        var mirror = new SdkMirror();
        var model = mirror.In(request)!;
        var chain = ModelRequestChain.Over(mirror);
        var targets = BulkTargets.Read(request);
        var singles = await ElasticBulkMessages.ExecuteAsync(model, async (single, i) =>
        {
            var target = mirror.In(targets.Items[i]);
            try
            {
                ValidateBulkSingle(single);
            }
            finally
            {
                if (target is not null) mirror.Out(target);
            }
            return await RunAsync(single, chain, ct);
        }, ops.Store, ct);
        var sdk = singles.Select(single => single is null ? null
            : mirror.TryGetSdk(single, out var twin) && twin is OrganizationResponse typed ? typed
            : throw new InvalidOperationException($"The model response of a target of '{request.RequestName}' has no SDK twin.")).ToArray();
        var response = BulkTargets.Response(targets.Message, sdk);
        // The session token of the last target written (a failure throws, so every other entry ran); a delete carries none.
        var lastWrite = targets.Message == BulkTargets.DeleteMultiple ? null : sdk.LastOrDefault(single => single is not null);
        return lastWrite is null ? response : CarrySessionToken(lastWrite, response);
    }

    /// <summary>
    /// The SDK side of the door's elastic bulk fan-out (S.2f6b2b, Decision 3): the caller's model targets get SDK twins in a
    /// mirror of their own, made once, in which one model value held by several targets (a choice, an amount, a reference) is one SDK
    /// object in every slot that holds it, as an SDK caller's targets hold one shared SDK value. The singles run on a request chain over
    /// that mirror (<see cref="Chain"/>), so a step's in-place change to a shared value reaches every target, as at the SDK edge
    /// (<c>ElasticBulkAsync</c>): each target is read in again from its twin before its single (<see cref="ReadIn"/>), written out after
    /// its checks (<see cref="WriteOut"/>), and every target is read in at the end (<see cref="ReadAllIn"/>). A target that is not a
    /// record (a DeleteMultiple reference) has no twin here.
    /// </summary>
    private sealed class DoorBulkTwins
    {
        private readonly SdkMirror _mirror = new();
        private readonly Record?[] _targets;
        private readonly Entity?[] _twins;

        public DoorBulkTwins(IReadOnlyList<object?> targets)
        {
            Chain = ModelRequestChain.Over(_mirror);
            _targets = [.. targets.Select(t => t as Record)];
            _twins = new Entity?[_targets.Length];
            // The SDK object of each shared model value instance: the one its first slot was given.
            var shared = new Dictionary<object, object?>(ReferenceEqualityComparer.Instance);
            for (var i = 0; i < _targets.Length; i++)
            {
                if (_targets[i] is not { } record) continue;
                var twin = (Entity)_mirror.Out(record)!;
                _twins[i] = twin;
                foreach (var (name, value) in record.Attributes)
                {
                    if (value is null or string or ValueType) continue;
                    if (shared.TryGetValue(value, out var sdk)) twin[name] = sdk;
                    else shared[value] = twin.Attributes.TryGetValue(name, out var own) ? own : null;
                }
            }
        }

        /// <summary>The request chain the singles run on.</summary>
        public ModelRequestChain Chain { get; }

        /// <summary>Target <paramref name="i"/> read in again from its twin (a step of an earlier single may have changed a value it shares).</summary>
        public void ReadIn(int i)
        {
            if (_twins[i] is { } twin) _mirror.In(twin);
        }

        /// <summary>Target <paramref name="i"/> written out into its twin (the checks change it in place).</summary>
        public void WriteOut(int i)
        {
            if (_targets[i] is { } record) _mirror.Out(record);
        }

        /// <summary>Every target read in from its twin, so each holds what its twin holds after the last single.</summary>
        public void ReadAllIn()
        {
            foreach (var twin in _twins)
                if (twin is not null) _mirror.In(twin);
        }
    }

    /// <summary>
    /// The model door's answer (S.2f6b1): <paramref name="response"/>, the model entry's answer to <paramref name="request"/>, read in
    /// when it is an unread shell (a typed response nothing converted, such as the standard Upsert's, S.2e3c3a), with the mirror the
    /// model entry registered the request with, as the pipeline reads an inner answer; any other response is returned as it is.
    /// </summary>
    private static Response ReadAnswer(Request request, Response response)
    {
        if (SdkMirror.For(request) is { } mirror && mirror.IsUnread(response) && mirror.TryGetSdk(response, out var sdk))
            mirror.In((OrganizationResponse)sdk!);
        return response;
    }

    /// <summary>
    /// The SDK edge of <see cref="ReadMetadataAsync"/> (S.2e3c3b2b2, Decision 5): the request crosses into the model in a mirror of its
    /// own (the read raises nothing, so the 403 of a non-member still comes first), and the model response is paired with today's typed
    /// SDK response (<see cref="CoreResponses.Typed"/>, named with the canonical name) and written out once: each definition the read
    /// copied crosses as itself, with its mark (<see cref="Xrmd.Model.Metadata.EmptiedSettings"/>).
    /// </summary>
    /// <exception cref="XrmdFaultException">403 when the caller has no systemuser; 400 for a missing parameter; 404 for an unknown
    /// component.</exception>
    private async Task<OrganizationResponse> ReadMetadataSdkAsync(OrganizationRequest request, CancellationToken ct)
    {
        var mirror = new SdkMirror();
        var response = await ReadMetadataAsync(mirror.In(request)!, ct);
        mirror.Pair(response, CoreResponses.Typed(response.Name!));
        return mirror.Out(response)!;
    }

    /// <summary>
    /// An audit message (S.2f2, Decision 5) on the model: the caller resolved first (as before), then the request read into the model
    /// with a mirror of the call, answered by <see cref="AuditMessages.ExecuteAsync"/> without a session (each read on a connection of
    /// its own, each delete in a transaction of its own), and its model response paired with today's typed SDK response
    /// (<see cref="CoreResponses.Typed"/>, named with the canonical name) and written out once, as <see cref="ReadMetadataSdkAsync"/>.
    /// </summary>
    /// <exception cref="XrmdFaultException">403 when the caller has no systemuser or lacks the privilege; 400 for a missing or invalid
    /// parameter; 404 for an unknown audit id.</exception>
    private async Task<OrganizationResponse> ExecuteAuditSdkAsync(OrganizationRequest request, CancellationToken ct)
    {
        var caller = await callerResolver.ResolveAsync(ct);
        var mirror = new SdkMirror();
        var response = await audit.ExecuteAsync(mirror.In(request)!, caller, null, ct);
        mirror.Pair(response, CoreResponses.Typed(response.Name!));
        return mirror.Out(response)!;
    }

    /// <summary>
    /// A model request that holds the parameters of an ExportSolution SDK request as sent, in their order, unread (S.2i2a, Decision 4):
    /// the model reader's 400 for a boolean option of another type names the CLR type of the value, and the mirror reads some SDK values
    /// in as model values (an <see cref="EntityCollection"/> as a <see cref="RecordCollection"/>), so the options are read on the values
    /// as sent first, and the 400 names the SDK type as before; the request is then read in with a mirror for the export.
    /// </summary>
    private static Request ExportOptionsAsSent(OrganizationRequest request)
    {
        var sent = new Request { Name = request.RequestName };
        foreach (var (name, value) in request.Parameters) sent.Parameters[name] = value;
        return sent;
    }

    private void RefuseOutsideChangeSet(OrganizationRequest request) => RefuseOutsideChangeSet(request.RequestName);

    /// <summary>
    /// Upserts <paramref name="target"/>: the <c>Upsert</c> message, as <see cref="ExecuteAsync(OrganizationRequest, CancellationToken)"/> runs it. With
    /// <paramref name="createOnly"/> an existing row of a standard table is a 412 DuplicateRecord, raised inside the Upsert's
    /// transaction after the id lock (Web API <c>If-None-Match: *</c>, #76 ruling B11); the mark is not a request parameter.
    /// </summary>
    /// <returns>The response with <c>RecordCreated</c> and <c>Target</c>.</returns>
    public Task<UpsertResponse> UpsertAsync(Entity target, bool createOnly, CancellationToken ct = default) =>
        UpsertAsync(target, createOnly, null, ct);

    /// <inheritdoc cref="UpsertAsync(Entity, bool, CancellationToken)"/>
    /// <param name="suppressDuplicateDetection">The duplicate check of the inner Create or Update; null leaves the default.</param>
    public async Task<UpsertResponse> UpsertAsync(Entity target, bool createOnly, bool? suppressDuplicateDetection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        var request = new UpsertRequest { Target = target };
        if (suppressDuplicateDetection is { } suppress) request[Core.Duplicates.DuplicateFinder.SuppressParameter] = suppress;
        return (UpsertResponse)await ExecuteAsync(request, createOnly, ct);
    }

    /// <summary>
    /// Supports <see cref="CreateRequest"/>, <see cref="RetrieveRequest"/>, <see cref="UpdateRequest"/>,
    /// <see cref="DeleteRequest"/>, <see cref="RetrieveMultipleRequest"/>, <see cref="WhoAmIRequest"/>, <see cref="RetrieveEntityRequest"/> (by logical name;
    /// the whole definition whatever the filters, relationships derived from lookups) and
    /// <see cref="RetrieveAttributeRequest"/> (by logical names), dispatched on <see cref="OrganizationRequest.RequestName"/>
    /// so a plain <see cref="OrganizationRequest"/> works too. Assign, SetState (as an Update), Associate/Disassociate
    /// (one-to-many and the security relationships), GrantAccess/ModifyAccess/RevokeAccess,
    /// AddPrivilegesRole/ReplacePrivilegesRole/RemovePrivilegeRole and custom actions (custom <c>sdkmessage</c> rows) go to the
    /// pipeline as they are; the metadata reads (RetrieveEntity, RetrieveAttribute, RetrieveRelationship, RetrieveOptionSet,
    /// RetrieveAllOptionSets, RetrieveAllEntities) cross into the model and are answered by <see cref="MetadataReads"/>
    /// (<see cref="ReadMetadataSdkAsync"/>); the metadata writes (CreateEntity, CreateAttribute, CreateOneToMany, CreateManyToMany,
    /// CreateOptionSet, Update* (UpdateOptionValue included), InsertOptionValue, Delete*, PublishXml, PublishAllXml) go to
    /// <see cref="MetadataOperations"/>, each in a transaction of its own; ImportSolution goes to the <see cref="SolutionImporter"/>
    /// (its own transaction, <c>importjob</c> log);
    /// ImportSolutionAsync and ExecuteAsync (of ImportSolution, StageAndUpgrade or DeleteAndPromote; any other request is a 400) queue the import as a system
    /// job (<see cref="SolutionImporter.EnqueueAsync"/>); ExportSolution goes to the <see cref="SolutionExporter"/> (unmanaged
    /// only, a data read); RetrieveFormattedImportJobResults returns the <c>importjob</c> log as an Excel workbook;
    /// RetrieveEnvironmentVariableSecretValue returns the plain value of a secret environment variable (X.18);
    /// xrmverse_RetrieveActivityRollup is refused (400, a Web API action only: X.19a, ruling R8);
    /// LocalTimeFromUtcTime and UtcTimeFromLocalTime go to <see cref="TimeZoneMessages"/> (#131);
    /// RetrieveAuditDetails, RetrieveRecordChangeHistory, RetrieveAttributeChangeHistory, DeleteRecordChangeHistory and
    /// DeleteAuditData go to <see cref="AuditMessages"/>; UninstallSolutionAsync queues the uninstall of a managed solution as a
    /// system job (<see cref="SolutionUninstaller.EnqueueAsync"/>, and Delete of a managed <c>solution</c> row uninstalls it,
    /// <see cref="DeleteAsync"/>); StageAndUpgrade, StageAndUpgradeAsync, DeleteAndPromote and DeleteAndPromoteAsync go to the
    /// <see cref="SolutionPromoter"/> (plan 2.6, ruling M11); CloneAsPatch and CloneAsSolution are refused (400: solution patches
    /// are not supported yet); Upsert goes to the pipeline (plan 3.4, ruling E6; on a standard table #76, ruling B10); CreateMultiple,
    /// UpdateMultiple, UpsertMultiple and DeleteMultiple run each target as the single-record message on an
    /// elastic table (the loop on the model, <see cref="ElasticBulkMessages"/>, ruling E5 and S.2e4d2 Decision 4; each target through
    /// the pipeline's model entry on one request chain, on the caller's own objects, S.2f5b); on a standard table the first three run as one pipeline
    /// execution, all or nothing (#76, <see cref="BulkTargets.Prepare"/>), and DeleteMultiple is refused; any other request throws
    /// <see cref="NotSupportedException"/>.
    /// </summary>
    public Task<OrganizationResponse> ExecuteAsync(OrganizationRequest request, CancellationToken ct = default) =>
        ExecuteAsync(request, false, ct);

    /// <summary>
    /// <see cref="ExecuteAsync(OrganizationRequest, CancellationToken)"/>, with the create-only flag of an Upsert (S.2e3c3b2a, Decision 5:
    /// <see cref="UpsertAsync(Entity, bool, bool?, CancellationToken)"/>; a parameter, never a mark on the SDK request).
    /// </summary>
    private async Task<OrganizationResponse> ExecuteAsync(OrganizationRequest request, bool createOnly, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        DemandNotLocked(request.RequestName);
        RefuseOutsideChangeSet(request);
        switch (request.RequestName)
        {
            case "Create":
                var created = Parameter<Entity>(request, "Target");
                ValidateWrite(created, isCreate: true);
                var create = new CreateRequest { Target = created };
                if (request.Parameters.TryGetValue("SolutionUniqueName", out var solution) && solution is string { Length: > 0 })
                    create["SolutionUniqueName"] = solution;
                CopySuppressDuplicateDetection(request, create);
                var createdResponse = await RunAsync(CarryParameters(request, create), false, ct);
                return CarrySessionToken(createdResponse,
                    new CreateResponse { ResponseName = "Create", Results = { ["id"] = (Guid)createdResponse.Results["id"] } });
            case "Retrieve":
                RefuseUnmasked(request);
                var target = Parameter<EntityReference>(request, "Target");
                var entity = NeedsKey(ops.TableOf(target.LogicalName), target)
                    // Plan 3.4: a row by key or of an elastic table keeps its key attributes and partition.
                    ? (Entity)(await RunAsync(CarryParameters(request,
                        new RetrieveRequest { Target = target, ColumnSet = Parameter<ColumnSet>(request, "ColumnSet") }), false, ct)).Results["Entity"]
                    : await RetrieveAsync(target.LogicalName, target.Id, Parameter<ColumnSet>(request, "ColumnSet"), ct);
                return new RetrieveResponse { ResponseName = "Retrieve", Results = { ["Entity"] = entity } };
            case "Update":
                var updated = Parameter<Entity>(request, "Target");
                ValidateWrite(updated, isCreate: false);
                var update = new UpdateRequest { Target = updated };
                CopySuppressDuplicateDetection(request, update);
                return CarrySessionToken(await RunAsync(CarryParameters(request, update), false, ct),
                    new UpdateResponse { ResponseName = "Update" });
            case "Delete":
                var deleted = Parameter<EntityReference>(request, "Target");
                if (NeedsKey(ops.TableOf(deleted.LogicalName), deleted))
                    await RunAsync(CarryParameters(request, new DeleteRequest { Target = deleted }), false, ct); // plan 3.4
                else
                    await DeleteAsync(deleted.LogicalName, deleted.Id, ct);
                return new DeleteResponse { ResponseName = "Delete" };
            case ElasticUpsert.MessageName:
                // Plan 3.4, ruling E6 (elastic) and #76, ruling B10 (standard: an inner Create or Update in the pipeline).
                var upserted = Parameter<Entity>(request, "Target");
                var upsert = new UpsertRequest { Target = upserted };
                // The model table, with the same refusal of an unknown table (S.2i1, Decision 4).
                if (ElasticTables.IsElastic(ops.TableOf(upserted.LogicalName)))
                {
                    // The elastic Upsert replaces the row and never reads the create-only mark: refuse it rather than ignore it.
                    if (createOnly)
                        throw XrmdFaultException.InvalidArgument(
                            $"Create-only upsert is not supported for the elastic table '{upserted.LogicalName}'.");
                    ValidateWrite(upserted, isCreate: true);
                }
                else
                    // Standard: the inner Create or Update validates the target with its own rules (key attributes refused there)
                    // and gets the optional parameters a direct Create or Update would get (StandardUpsert.CarryParameters).
                    CopySuppressDuplicateDetection(request, upsert);
                // The create-only mark goes onto the crossed model request (Decision 5).
                return await RunAsync(CarryParameters(request, upsert), createOnly, ct);
            case var name when ElasticBulkMessages.IsBulkMessage(name):
                var bulk = BulkTargets.Prepare(request, ops.Store, out var bulkTable);
                // The model of the store's view (S.2i1, Decision 4).
                if (ElasticTables.IsElastic(SdkMetadataView.ToModel(bulkTable)) || bulk.RequestName == BulkTargets.DeleteMultiple)
                    // Plan 3.4, ruling E5: each target as a single-record message through this same entry.
                    return await ElasticBulkAsync(request, ct);
                // #76, ruling B1: one pipeline execution, all or nothing, with the optional parameters a single message gets.
                // Each target is validated first, as a direct Create or Update is (no plug-in sees an invalid one); an UpsertMultiple
                // target is validated by the branch its inner Upsert takes (ruling B10).
                if (bulk.RequestName != BulkTargets.UpsertMultiple)
                    foreach (var bulkTarget in ((EntityCollection)bulk[BulkTargets.TargetsParameter]).Entities)
                        ValidateWrite(bulkTarget, isCreate: bulk.RequestName == BulkTargets.CreateMultiple);
                CopySuppressDuplicateDetection(request, bulk);
                return await RunAsync(CarryParameters(request, bulk), false, ct);
            case CoreOperations.CalculateRollupFieldMessage:
                // Plan 2.12b: a Target given by key is resolved (or refused) before the security check, which then reads the same row.
                // The model Target is normalised and written out into the caller's reference, so the twin is current before the run.
                // Reading the request into the mirror raises no fault, so the normalisation's faults come first.
                var rollupMirror = new SdkMirror();
                var rollup = rollupMirror.In(request)!;
                if (rollup.Parameters.TryGetValue("Target", out var rollupTarget) && rollupTarget is RecordReference rollupRow)
                {
                    ops.NormalizeRollupTarget(rollupRow);
                    rollupMirror.Out(rollupRow);
                }
                return await RunCrossedAsync(rollupMirror, rollup, request.RequestName, false, ct);
            case "RetrieveMultiple":
                RefuseUnmasked(request);
                var collection = await RetrieveMultipleAsync(Parameter<QueryBase>(request, "Query"), request, ct);
                return new RetrieveMultipleResponse { ResponseName = "RetrieveMultiple", Results = { ["EntityCollection"] = collection } };
            case "WhoAmI":
                return await WhoAmIAsync(ct);
            case "RetrieveUserPrivileges":
                return await ReadOutsidePipelineAsync(request,
                    (model, caller, session) => ops.RetrieveUserPrivilegesAsync(model, caller, session, ct), ct);
            case CoreOperations.RetrieveAppComponents:
                return await ReadOutsidePipelineAsync(request,
                    (model, caller, session) => ops.RetrieveAppComponentsAsync(model, caller, session, ct), ct);
            case InitializeFrom.MessageName:
                return await ReadOutsidePipelineAsync(request,
                    (model, caller, session) => ops.InitializeFromAsync(model, caller, session, ct), ct);
            case CoreOperations.RetrieveUnpublished:
                // No unpublished layer: a Retrieve of the published row, through the pipeline as any Retrieve. The request read in
                // with a mirror of its own, and the caller's own Target and ColumnSet taken back from it (S.2i2b, Decision 2).
                var unpublishedMirror = new SdkMirror();
                var (unpublishedTarget, unpublishedSelection) = CoreOperations.UnpublishedTarget(unpublishedMirror.In(request)!);
                unpublishedMirror.TryGetSdk(unpublishedTarget, out var unpublishedSdk);
                unpublishedMirror.TryGetSdk(unpublishedSelection, out var unpublishedSdkColumns);
                var (unpublished, unpublishedColumns) = ((EntityReference)unpublishedSdk!, (ColumnSet)unpublishedSdkColumns!);
                return new RetrieveUnpublishedResponse
                {
                    ResponseName = CoreOperations.RetrieveUnpublished,
                    Results = { ["Entity"] = await RetrieveAsync(unpublished.LogicalName, unpublished.Id, unpublishedColumns, ct) },
                };
            case var name when TimeZoneMessages.IsTimeZoneMessage(name):
                // #131: plain conversions, outside the pipeline, for organization members.
                await callerResolver.ResolveAsync(ct);
                return TimeZoneResponse(request);
            case var name when AccessMessages.IsAccessMessage(name):
                // Plan 3.5 UI-1b task 2: read messages, outside the pipeline (no plug-in step on them), in a connection of their own.
                // The request read in with a mirror of its own and the model answer written out as today's typed response
                // (S.2i2b, Decision 2).
                var accessCaller = await callerResolver.ResolveAsync(ct);
                await using (var accessConn = await factory.OpenAsync(ct))
                {
                    var accessMirror = new SdkMirror();
                    return TypedOut(accessMirror,
                        await access.ExecuteAsync(accessMirror.In(request)!, accessCaller, new DataSession(accessConn, null), ct));
                }
            case "RetrieveEntity":
            case "RetrieveAttribute":
                // Ordinal, as before: another casing goes to the pipeline (S.2e3c3b2b2, Decision 5).
                return await ReadMetadataSdkAsync(request, ct);
            case "ImportSolution":
                // Outside the pipeline, in a transaction of its own (metadata before data); prvImportCustomization is demanded first.
                // The request read in with a mirror of its own and read by the model reader (S.2i2a, Decision 4).
                var (file, options) = SolutionImporter.ReadRequest(new SdkMirror().In(request)!);
                await importer.ImportInOwnTransactionAsync(await callerResolver.ResolveAsync(ct), file, options, ct);
                return new ImportSolutionResponse { ResponseName = "ImportSolution" };
            case "ExportSolution":
                // A plain data read outside the pipeline; the options are checked and prvExportCustomization demanded first.
                // The options checked on the values as sent, then the request read in with a mirror of its own (S.2i2a, Decision 4).
                var exportCaller = await callerResolver.ResolveAsync(ct);
                SolutionExporter.ReadRequest(ExportOptionsAsSent(request));
                var exported = await exporter.ExportAsync(exportCaller, new SdkMirror().In(request)!, ct);
                return new ExportSolutionResponse { ResponseName = "ExportSolution", Results = { ["ExportSolutionFile"] = exported } };
            case "ImportSolutionAsync":
                var (queuedFile, queuedOptions) = SolutionImporter.ReadRequest(new SdkMirror().In(request)!);
                var (operationId, importJobId) = await importer.EnqueueAsync(await callerResolver.ResolveAsync(ct), queuedFile, queuedOptions, ct);
                return new ImportSolutionAsyncResponse
                {
                    ResponseName = "ImportSolutionAsync",
                    Results = { ["AsyncOperationId"] = operationId, ["ImportJobKey"] = importJobId.ToString() },
                };
            case "ExecuteAsync":
                return await ExecuteAsyncAsync(request, ct);
            case "UninstallSolutionAsync":
                // Queued as a system job (asyncoperation 208, plan 2.6 ruling M9); the job uninstalls with the SDK's rules.
                var uninstalled = request.Parameters.TryGetValue("SolutionUniqueName", out var uninstallName) && uninstallName is string { Length: > 0 } text
                    ? text
                    : throw XrmdFaultException.InvalidArgument("Required parameter 'SolutionUniqueName' of request 'UninstallSolutionAsync' is missing.");
                var uninstallJob = await uninstaller.EnqueueAsync(await callerResolver.ResolveAsync(ct), uninstalled, ct);
                return new UninstallSolutionAsyncResponse { ResponseName = "UninstallSolutionAsync", Results = { ["AsyncOperationId"] = uninstallJob } };
            case "StageAndUpgrade":
                // Staged and promoted in one transaction (plan 2.6, ruling M11); a solution that is not installed is installed.
                var (upgradeFile, upgradeOptions) = SolutionImporter.ReadRequest(new SdkMirror().In(request)!);
                var upgraded = await promoter.StageAndUpgradeAsync(await callerResolver.ResolveAsync(ct), upgradeFile, upgradeOptions, ct);
                return new StageAndUpgradeResponse { ResponseName = "StageAndUpgrade", Results = { ["SolutionId"] = upgraded.SolutionId } };
            case "StageAndUpgradeAsync":
                var (queuedUpgradeFile, queuedUpgradeOptions) = SolutionImporter.ReadRequest(new SdkMirror().In(request)!);
                var (upgradeJob, upgradeImportJob) = await promoter.EnqueueStageAndUpgradeAsync(await callerResolver.ResolveAsync(ct),
                    queuedUpgradeFile, queuedUpgradeOptions, ct);
                return new StageAndUpgradeAsyncResponse
                {
                    ResponseName = "StageAndUpgradeAsync",
                    Results = { ["AsyncOperationId"] = upgradeJob, ["ImportJobKey"] = upgradeImportJob.ToString() },
                };
            case "DeleteAndPromote":
                var (promotedId, _) = await promoter.PromoteInOwnTransactionAsync(await callerResolver.ResolveAsync(ct), PromoteName(request),
                    new PromoteOptions(DropData: false, DryRun: false, FromSdk: true), ct);
                return new DeleteAndPromoteResponse { ResponseName = "DeleteAndPromote", Results = { ["SolutionId"] = promotedId } };
            case "DeleteAndPromoteAsync":
                var promoteJob = await promoter.EnqueueAsync(await callerResolver.ResolveAsync(ct), PromoteName(request), ct);
                return new DeleteAndPromoteAsyncResponse { ResponseName = "DeleteAndPromoteAsync", Results = { ["AsyncOperationId"] = promoteJob } };
            case "CloneAsPatch" or "CloneAsSolution":
                // Solution patches are deferred (plan 2.6, ruling M12): refused with the reason, not as an unknown message.
                await callerResolver.ResolveAsync(ct);
                throw XrmdFaultException.InvalidArgument($"{request.RequestName} is not supported: {PatchDetector.NotSupported}.");
            case "RetrieveFormattedImportJobResults":
                return await RetrieveFormattedImportJobResultsAsync(request, ct);
            case CoreOperations.RetrieveEnvironmentVariableSecretValue:
                // X.18: outside the pipeline, in a connection of its own (no SDK type: a plain OrganizationResponse).
                return await ReadOutsidePipelineAsync(request,
                    (model, caller, session) => ops.RetrieveEnvironmentVariableSecretValueAsync(model, caller, session, ct), ct);
            case var name when string.Equals(name, CoreOperations.RetrieveActivityRollup, StringComparison.OrdinalIgnoreCase):
                // X.19a final review I1 (ruling R8): a Web API action only, in both SDK modes; the model door serves it.
                await callerResolver.ResolveAsync(ct);
                throw XrmdFaultException.InvalidArgument(CoreOperations.RollupRefusedOnSdk);
            case var name when AuditMessages.IsAuditMessage(name):
                // Outside the pipeline, as in Dataverse; each in a connection of its own.
                return await ExecuteAuditSdkAsync(request, ct);
            case var name when AutoNumberMessages.IsAutoNumberMessage(name):
                // Outside the pipeline, like the metadata messages. The request read in with a mirror of its own and the model answer
                // written out as today's typed response (S.2i2b, Decision 5).
                var autoNumberCaller = await callerResolver.ResolveAsync(ct);
                return AutoNumberResponse(await autoNumbers.ExecuteAsync(new SdkMirror().In(request)!, autoNumberCaller, null, ct));
            case var name when MetadataOperations.IsMetadataMessage(name) && !MetadataOperations.IsWriteMessage(name):
                // The four other reads, any casing (S.2e3c3b2b2, Decision 5): on the model, as RetrieveEntity.
                return await ReadMetadataSdkAsync(request, ct);
            case var name when MetadataOperations.IsMetadataMessage(name):
                // The writes, outside the pipeline: no plug-in step can write data before the metadata is written.
                return await metadata.ExecuteAsync(request, await callerResolver.ResolveAsync(ct), null, ct);
            default:
                // Assign, SetState, Associate, Disassociate, the sharing messages, custom actions; the pipeline refuses any other message.
                return await RunAsync(request, false, ct);
        }
    }

    /// <summary>
    /// Carries the optional parameter <c>SuppressDuplicateDetection</c> of a Create or Update over to the request the pipeline runs
    /// (plan 2.15, ruling D1); the core checks its value. The SDK twin of the model door's
    /// <c>CopySuppressDuplicateDetection(Request, Request)</c>: a change to one goes to both.
    /// </summary>
    private static void CopySuppressDuplicateDetection(OrganizationRequest from, OrganizationRequest to)
    {
        if (from.Parameters.TryGetValue(Duplicates.DuplicateFinder.SuppressParameter, out var suppress))
            to[Duplicates.DuplicateFinder.SuppressParameter] = suppress;
    }

    /// <summary>
    /// ExecuteAsync: its <c>Request</c> is queued as its async form would queue it: ImportSolution as ImportSolutionAsync
    /// (<see cref="SolutionImporter.EnqueueAsync"/>, system job 203), StageAndUpgrade as StageAndUpgradeAsync (211) and
    /// DeleteAndPromote as DeleteAndPromoteAsync (207, <see cref="SolutionPromoter"/>; plan 2.6, ruling M11); <c>AsyncJobId</c>
    /// is the <c>asyncoperationid</c>. Merge, which Dataverse also runs this way, and any other request are refused (400).
    /// </summary>
    /// <exception cref="XrmdFaultException">400 for a missing request or one xrmverse does not queue; the faults of the async
    /// form.</exception>
    private async Task<OrganizationResponse> ExecuteAsyncAsync(OrganizationRequest request, CancellationToken ct)
    {
        var inner = request.Parameters.TryGetValue("Request", out var value) && value is OrganizationRequest r
            ? r
            : throw XrmdFaultException.InvalidArgument("Required parameter 'Request' of request 'ExecuteAsync' is missing.");
        Guid operationId;
        switch (inner.RequestName)
        {
            case "ImportSolution":
                // The inner request read in with a mirror of its own and read by the model reader (S.2i2a, Decision 4).
                var (file, options) = SolutionImporter.ReadRequest(new SdkMirror().In(inner)!);
                (operationId, _) = await importer.EnqueueAsync(await callerResolver.ResolveAsync(ct), file, options, ct);
                break;
            case "StageAndUpgrade":
                var (upgradeFile, upgradeOptions) = SolutionImporter.ReadRequest(new SdkMirror().In(inner)!);
                (operationId, _) = await promoter.EnqueueStageAndUpgradeAsync(await callerResolver.ResolveAsync(ct), upgradeFile, upgradeOptions, ct);
                break;
            case "DeleteAndPromote":
                operationId = await promoter.EnqueueAsync(await callerResolver.ResolveAsync(ct), PromoteName(inner), ct);
                break;
            default:
                // Merge, which Dataverse also runs this way, is not queued by xrmverse: one wording for every refusal.
                throw XrmdFaultException.InvalidArgument(
                    $"Request '{inner.RequestName}' cannot be executed asynchronously by xrmverse: ExecuteAsync supports ImportSolution, StageAndUpgrade and DeleteAndPromote only.");
        }
        return new ExecuteAsyncResponse { ResponseName = "ExecuteAsync", Results = { ["AsyncJobId"] = operationId } };
    }

    /// <summary>The <c>UniqueName</c> of a DeleteAndPromote or DeleteAndPromoteAsync request.</summary>
    /// <exception cref="XrmdFaultException">400 when it is missing or empty.</exception>
    private static string PromoteName(OrganizationRequest request) =>
        request.Parameters.TryGetValue("UniqueName", out var value) && value is string { Length: > 0 } name
            ? name
            : throw XrmdFaultException.InvalidArgument($"Required parameter 'UniqueName' of request '{request.RequestName}' is missing.");

    /// <summary>
    /// RetrieveFormattedImportJobResults: the <c>data</c> of the <c>importjob</c> (the raw import log, which stays as it is)
    /// read through the pipeline as a Retrieve of the caller (read privilege and access on <c>importjob</c>; 404 when it does
    /// not exist), returned in <c>FormattedResults</c> as an Excel workbook (<see cref="ImportJobLog.ToSpreadsheet"/>), as
    /// Learn says Dataverse does ("in Microsoft Excel format"; the column layout is not verified).
    /// </summary>
    /// <exception cref="XrmdFaultException">400 without <c>ImportJobId</c>; 404 for an unknown import job; the Retrieve's faults.</exception>
    /// <remarks>The id read by the model reader from the request read in with a mirror of its own, and the job read back into a mirror
    /// of its own for the model answer (S.2i2b, Decision 2).</remarks>
    private async Task<OrganizationResponse> RetrieveFormattedImportJobResultsAsync(OrganizationRequest request, CancellationToken ct)
    {
        var job = await RetrieveAsync("importjob", CoreOperations.ImportJobIdParameter(new SdkMirror().In(request)!), new ColumnSet("data"), ct);
        var mirror = new SdkMirror();
        return TypedOut(mirror, CoreOperations.FormattedImportJobResults((Record)mirror.In(job)!));
    }

    /// <summary>A required parameter of <paramref name="request"/>; InvalidArgument (400) when missing or of another type (S.2i2b, Decision 2).</summary>
    private static T Parameter<T>(OrganizationRequest request, string name) where T : class =>
        request.Parameters.TryGetValue(name, out var value) && value is T typed
            ? typed
            : throw XrmdFaultException.InvalidArgument($"Required parameter '{name}' of request '{request.RequestName}' is missing or not a {typeof(T).Name}.");

    private async Task<WhoAmIResponse> WhoAmIAsync(CancellationToken ct)
    {
        await using var conn = await factory.OpenAsync(ct);
        var caller = await CallerAsync(conn, ct);
        // The model answer written out as today's typed response (S.2i2b, Decision 2).
        return (WhoAmIResponse)TypedOut(new SdkMirror(), CoreOperations.WhoAmIOf(caller, await OrganizationIdAsync(conn, ct)));
    }

    /// <summary>
    /// A read answered outside the pipeline by a model member of <see cref="CoreOperations"/> (RetrieveUserPrivileges,
    /// RetrieveAppComponents, InitializeFrom, RetrieveEnvironmentVariableSecretValue; S.2i2b, Decision 2), in a connection of its own and
    /// with a mirror of its own; the model answer is written out as today's typed response (<see cref="TypedOut"/>).
    /// </summary>
    /// <exception cref="XrmdFaultException">The faults of the caller lookup and of the model member; the list states no order.</exception>
    private async Task<OrganizationResponse> ReadOutsidePipelineAsync(OrganizationRequest request,
        Func<Request, Caller, DataSession, Task<Response>> read, CancellationToken ct)
    {
        await using var conn = await factory.OpenAsync(ct);
        var caller = await callerResolver.ResolveAsync(ct);
        var mirror = new SdkMirror();
        return TypedOut(mirror, await read(mirror.In(request)!, caller, new DataSession(conn, null)));
    }

    /// <summary>
    /// The model <paramref name="response"/> paired in <paramref name="mirror"/> with today's typed SDK response
    /// (<see cref="CoreResponses.Typed"/>, named with the model response's name) and written out once (S.2i2b, Decision 2).
    /// </summary>
    private static OrganizationResponse TypedOut(SdkMirror mirror, Response response)
    {
        mirror.Pair(response, CoreResponses.Typed(response.Name!));
        return mirror.Out(response)!;
    }

    /// <summary>
    /// The write check of an SDK caller's <paramref name="entity"/> (S.2i2b, Decision 2): <see cref="CoreOperations.ValidateRecord"/> on
    /// its twin in a mirror of its own, written back into it, also when the validation throws, so the entity changes in place as before
    /// (the ids of key attributes filled in, the values of calculated columns removed).
    /// </summary>
    /// <exception cref="XrmdFaultException">As <see cref="CoreOperations.ValidateRecord"/>.</exception>
    private void ValidateWrite(Entity entity, bool isCreate)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var mirror = new SdkMirror();
        var record = (Record)mirror.In(entity)!;
        try
        {
            ops.ValidateRecord(record, isCreate);
        }
        finally
        {
            mirror.Out(record);
        }
    }

    /// <summary>
    /// The <c>UnMaskedData</c> parameter of an SDK Retrieve or RetrieveMultiple, checked by <see cref="UnmaskedData.Refuse(object?)"/>
    /// when the request has one (S.2i2b, Decision 2).
    /// </summary>
    /// <exception cref="XrmdFaultException">400 when the request asks for unmasked data.</exception>
    private static void RefuseUnmasked(OrganizationRequest request)
    {
        if (request.Parameters.TryGetValue(UnmaskedData.Parameter, out var value)) UnmaskedData.Refuse(value);
    }

    /// <summary>
    /// The model answer of an autonumber message as today's typed response (S.2i2b, Decision 5): <see cref="GetAutoNumberSeedResponse"/>,
    /// <see cref="GetNextAutoNumberValueResponse"/> or <see cref="SetAutoNumberSeedResponse"/>, as their constructors leave them, with the
    /// one result of a read.
    /// </summary>
    private static OrganizationResponse AutoNumberResponse(Response response)
    {
        if (response.Results.TryGetValue(AutoNumberMessages.AutoNumberSeedValue, out var seed))
            return new GetAutoNumberSeedResponse { Results = { [AutoNumberMessages.AutoNumberSeedValue] = seed } };
        if (response.Results.TryGetValue(AutoNumberMessages.NextAutoNumberValue, out var next))
            return new GetNextAutoNumberValueResponse { Results = { [AutoNumberMessages.NextAutoNumberValue] = next } };
        return new SetAutoNumberSeedResponse();
    }

    /// <summary>
    /// Runs a time zone message (S.2i2b, Decision 5): the request read in through a mirror, the model body
    /// (<see cref="TimeZoneMessages.Execute(Request)"/>), then today's typed response (<see cref="LocalTimeFromUtcTimeResponse"/> or
    /// <see cref="UtcTimeFromLocalTimeResponse"/>, named after the message, with its one result); the local time is returned with an
    /// unspecified kind, the UTC time with kind UTC.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 for a missing or invalid parameter, or a code that is not a time zone code.</exception>
    private static OrganizationResponse TimeZoneResponse(OrganizationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var response = TimeZoneMessages.Execute(new SdkMirror().In(request)!);
        if (response.Name == TimeZoneMessages.LocalTimeFromUtcTime)
            return new LocalTimeFromUtcTimeResponse { ResponseName = TimeZoneMessages.LocalTimeFromUtcTime, Results = { ["LocalTime"] = response.Results["LocalTime"] } };
        return new UtcTimeFromLocalTimeResponse { ResponseName = TimeZoneMessages.UtcTimeFromLocalTime, Results = { ["UtcTime"] = response.Results["UtcTime"] } };
    }

    /// <summary>
    /// Reads a <see cref="QueryExpression"/>, <see cref="QueryByAttribute"/> or <see cref="FetchExpression"/> into the query model
    /// (S.2i2b, Decision 5).
    /// </summary>
    /// <exception cref="XrmdFaultException">InvalidArgument (400) for an invalid or unsupported query.</exception>
    private static QueryModel ReadQuery(QueryBase query)
    {
        ArgumentNullException.ThrowIfNull(query);
        try
        {
            return query switch
            {
                QueryExpression expression => QueryExpressionReader.Read(expression),
                QueryByAttribute byAttribute => QueryExpressionReader.Read(byAttribute),
                FetchExpression fetch => FetchXmlParser.Parse(fetch.Query),
                _ => throw XrmdFaultException.InvalidArgument($"Query type '{query.GetType().Name}' is not supported."),
            };
        }
        catch (XrmdValidationException ex)
        {
            throw XrmdFaultException.InvalidArgument(ex.Message);
        }
    }
}
