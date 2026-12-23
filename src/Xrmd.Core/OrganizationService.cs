using System.Data.Common;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.Elastic;
using Xrmd.Core.Errors;
using Xrmd.Core.Solutions;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Bulk;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Merge;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Query.Model;
using Xrmd.Solution;

namespace Xrmd.Core;

/// <summary>
/// The internal organization service (spec: every front end goes through it). Scoped: the caller's <c>systemuser</c> comes from the
/// scoped <see cref="Xrmd.Core.CallerResolver"/>, so a request resolves it once.
/// <para>
/// S.2i3b3a (Decision 4): model code, naming no SDK type: the migration lock and change-set rules, the caller, the organization id,
/// and the run of a model request through the pipeline's model entry (<see cref="PipelineExecutor.ExecuteModelAsync"/>). The SDK edge
/// is a class of its own in <c>src/Xrmd.Sdk.Adapters/Core/Sdk/OrganizationService.Sdk.cs</c> (in the SDK adapters since S.2i3c3,
/// Decision 2): <c>OrganizationServiceSdk</c> holds the public SDK members as extensions of this class, crosses the caller's request into
/// the model once and answers with the SDK twin of the model response; <c>SdkOrganizationService</c> is the synchronous
/// <c>IOrganizationService</c> over it. The members that edge reads are <c>internal</c> (S.2i3b3a, Decision 5).
/// </para>
/// <para>
/// S.2f6b1 (Decisions 2 and 3): this class also holds the model door, the model twins of the SDK members a front end on the model calls
/// for the record messages (<see cref="ExecuteAsync(Request, CancellationToken)"/> for Create, Retrieve, Update, Upsert and Delete,
/// <see cref="UpsertAsync(Record, bool, bool?, CancellationToken)"/>, <see cref="RetrieveRecordsAsync(QueryModel, CancellationToken)"/> and
/// <see cref="DeleteRecordAsync"/>), with the checks the SDK edge shares with it.
/// </para>
/// </summary>
public sealed class OrganizationService(
    IDbConnectionFactory factory, CallerResolver callerResolver, CoreOperations ops, PipelineExecutor executor, MetadataOperations metadata,
    SolutionImporter importer, SolutionExporter exporter, AuditMessages audit, Xrmd.Security.FieldSecurity fields,
    AutoNumberMessages autoNumbers, SolutionUninstaller uninstaller, SolutionPromoter promoter, AccessMessages access,
    ChangeSet? changeSet = null, IMigrationLock? migrationLock = null, CustomApiRegistry? customApis = null,
    Xrmd.Pipeline.Workflows.IActivatedActions? activatedActions = null)
{
    private readonly IMigrationLock _migrationLock = migrationLock ?? NoMigrationLock.Instance;

    // The parts of the service the SDK edge reads (S.2i3b3a, Decision 5).

    /// <summary>The connections of the organization's database.</summary>
    internal IDbConnectionFactory Factory => factory;

    /// <summary>The resolver of the request's caller.</summary>
    internal CallerResolver CallerResolver => callerResolver;

    /// <summary>The core's record operations.</summary>
    internal CoreOperations Ops => ops;

    /// <summary>The metadata messages.</summary>
    internal MetadataOperations Metadata => metadata;

    /// <summary>The solution importer.</summary>
    internal SolutionImporter Importer => importer;

    /// <summary>The solution exporter.</summary>
    internal SolutionExporter Exporter => exporter;

    /// <summary>The audit messages.</summary>
    internal AuditMessages Audit => audit;

    /// <summary>The autonumber seed messages.</summary>
    internal AutoNumberMessages AutoNumbers => autoNumbers;

    /// <summary>The uninstaller of managed solutions.</summary>
    internal SolutionUninstaller Uninstaller => uninstaller;

    /// <summary>The solution promoter (StageAndUpgrade, DeleteAndPromote).</summary>
    internal SolutionPromoter Promoter => promoter;

    /// <summary>The access reads.</summary>
    internal AccessMessages Access => access;

    /// <summary>
    /// The messages that only read, which go through while the organization is locked for a migration (migration plan M3, R4):
    /// every <c>Retrieve*</c> message and these.
    /// </summary>
    private static readonly HashSet<string> LockFreeMessages = new(StringComparer.OrdinalIgnoreCase)
    {
        "WhoAmI", "ExportSolution", "InitializeFrom", "LocalTimeFromUtcTime", "UtcTimeFromLocalTime", "FetchXmlToQueryExpression",
        "QueryExpressionToFetchXml", "RetrieveMultiple",
    };

    /// <summary>The 503 of a migration lock for a request that writes (any message but the reads of <see cref="LockFreeMessages"/>).</summary>
    internal void DemandNotLocked(string requestName)
    {
        if (_migrationLock.ActiveRunId is null) return;
        if (requestName.StartsWith("Retrieve", StringComparison.OrdinalIgnoreCase) || LockFreeMessages.Contains(requestName)) return;
        _migrationLock.Demand();
    }

    private Guid? _organizationId;

    /// <summary>The message that answers the log of an <c>importjob</c> as a workbook.</summary>
    private const string RetrieveFormattedImportJobResults = "RetrieveFormattedImportJobResults";

    /// <summary>
    /// The secured columns the resolved caller cannot read through its field security profiles, for each of
    /// <paramref name="entities"/> (logical names; unknown ones have none); empty when field security does not restrict the
    /// caller (ruling F1). A front end uses it to tell a column the caller may not see (which the organization service returns as
    /// null, ruling F3) from an empty one; field shares are not in it: a column a share grants on a record comes back with its value.
    /// </summary>
    /// <exception cref="XrmdFaultException">403 when the caller has no systemuser.</exception>
    public async Task<IReadOnlyDictionary<string, IReadOnlySet<string>>> UnreadableColumnsAsync(IEnumerable<string> entities,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entities);
        var caller = await callerResolver.ResolveAsync(ct);
        var result = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entity in entities.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var set = await fields.ForAsync(caller, entity, ct);
            if (ReferenceEquals(set, Xrmd.Security.FieldPermissionSet.Unrestricted)) return new Dictionary<string, IReadOnlySet<string>>();
            if (set.UnreadableSecured.Count > 0) result[entity] = set.UnreadableSecured;
        }
        return result;
    }

    /// <summary>
    /// The partition the row <paramref name="id"/> of an elastic table is stored in, found by id alone (the id is unique, plan 3.4
    /// ruling E1), for a front end that names a row by id alone and must reach it whatever its partition (the file routes of the
    /// Web API): the stored partition of the row, or null for a standard table, a missing row or a row stored without
    /// partition; the request that then carries the partition is handled as any other. On the model (S.2f5b).
    /// </summary>
    /// <exception cref="XrmdFaultException">403 when the caller has no systemuser; 400 for an unknown entity.</exception>
    public async Task<string?> StoredPartitionAsync(string entityName, Guid id, CancellationToken ct = default)
    {
        var table = ops.TableOf(entityName);
        if (!ElasticTables.IsElastic(table)) return null;
        await using var conn = await factory.OpenAsync(ct);
        await CallerAsync(conn, ct);
        return (await ElasticRecords.StoredPartitionAsync(new DataSession(conn, null), table, id, ct)).Partition;
    }

    /// <summary>
    /// Runs a model request through the pipeline's model entry as the resolved caller, at depth 1, in the open change set if any.
    /// The request is the one the SDK edge crossed (its twin current in the mirror registered for it), with its marks, or a model
    /// request derived from it on <paramref name="chain"/> (the elastic bulk singles, S.2f5b).
    /// </summary>
    /// <param name="request">The model request.</param>
    /// <param name="chain">The request chain the request runs on (<see cref="InvocationContext.Chain"/>), or null.</param>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="XrmdFaultException">403 when the caller has no systemuser; 400 for a request in a change set whose Target or Targets is an elastic table;
    /// else the pipeline's faults.</exception>
    internal async Task<Response> RunAsync(Request request, ModelRequestChain? chain, CancellationToken ct)
    {
        var caller = await callerResolver.ResolveAsync(ct);
        var session = changeSet?.Session;
        if (session is not null) RefuseElasticInChangeSet(request);
        return await executor.ExecuteModelAsync(request,
            new InvocationContext(caller, caller.UserId, 1, null, session, Guid.NewGuid()) { Chain = chain }, ct);
    }

    /// <summary>
    /// The checks of an elastic bulk single (<see cref="Elastic.ElasticBulkMessages"/>) before it runs (S.2f5b), in the order a
    /// single-record message made them: the migration lock, then for a Create, an Update or an Upsert the validation of its model
    /// <c>Target</c> in place (<see cref="CoreOperations.ValidateRecord"/>; an Upsert as a Create); nothing more for a Delete. The run
    /// follows in <see cref="RunAsync(Request, ModelRequestChain?, CancellationToken)"/>.
    /// </summary>
    /// <exception cref="XrmdFaultException">503 when the organization is locked for a migration; 400 for a missing or invalid
    /// Target.</exception>
    internal void ValidateBulkSingle(Request single)
    {
        DemandNotLocked(single.Name!);
        if (single.Name is "Create" or "Update" or "Upsert")
            ops.ValidateRecord(CoreOperations.Parameter<Record>(single, "Target", "Entity"), isCreate: single.Name != "Update");
    }

    /// <summary>
    /// Answers one of the six metadata reads on the model (S.2e3c3b2b2, Decision 5): the caller is resolved first (metadata is for
    /// organization members only, so a non-member gets the 403 before any parameter fault), then <see cref="MetadataReads.Execute"/>
    /// on the published cache, outside the pipeline.
    /// </summary>
    /// <exception cref="XrmdFaultException">403 when the caller has no systemuser; else the faults of <see cref="MetadataReads.Execute"/>.</exception>
    internal async Task<Response> ReadMetadataAsync(Request request, CancellationToken ct)
    {
        await callerResolver.ResolveAsync(ct);
        return MetadataReads.Execute(ops.Store, request);
    }

    /// <summary>
    /// A query already in the <see cref="QueryModel"/> form as a model RetrieveMultiple (S.2e3c3b2a, Decision 6): <c>Query</c> is a
    /// placeholder naming the entity (what a plug-in sees, written out once by the model entry) and the query model rides beside the
    /// request (<see cref="QueryModelHint"/>), which the core runs unless a plug-in replaced <c>Query</c>.
    /// </summary>
    internal static Request QueryRequest(QueryModel query)
    {
        var placeholder = new RecordQuery
        {
            EntityName = query.Root.EntityName,
            Columns = new ColumnSelection { AllColumns = query.Root.AllColumns },
        };
        var request = new Request { Name = "RetrieveMultiple", Parameters = { ["Query"] = placeholder } };
        QueryModelHint.Attach(request, query, placeholder);
        return request;
    }

    /// <summary>
    /// The model door (S.2f6b1, Decisions 2 and 3; S.2f6b2a, Decision 2; S.2f6b2b, Decision 3; S.2f6c1, Decision 3; S.2f6c2, Decision 3;
    /// S.2f6c3a, Decision 3; S.2f6c4a, Decision 3; S.2f6c4b, Decision 3; S.2f6c5a, Decision 4; S.2f6c5b1, Decision 4; S.2f6c5c,
    /// Decision 5): a model Create,
    /// Retrieve, Update, Upsert, Delete, Associate, Disassociate, RetrieveEntityChanges, CreateMultiple, UpdateMultiple, UpsertMultiple, DeleteMultiple,
    /// AddUserToRecordTeam, RemoveUserFromRecordTeam,
    /// AddPrivilegesRole, RemovePrivilegeRole, AddToQueue, RemoveFromQueue, RouteTo, AddPrincipalToQueue, PickFromQueue, ReleaseToQueue, RetrieveUserQueues,
    /// SendEmail, ExecuteWorkflow, InitializeFileBlocksUpload, UploadBlock, CommitFileBlocksUpload, InitializeFileBlocksDownload,
    /// DownloadBlock, CalculateRollupField, ExecuteCosmosSqlQuery, PublishDuplicateRule, UnpublishDuplicateRule, RetrieveDuplicates,
    /// BulkDetectDuplicates, RetrieveAuditDetails, RetrieveRecordChangeHistory, RetrieveAttributeChangeHistory, DeleteRecordChangeHistory,
    /// DeleteAuditData, RetrievePrincipalAccess, RetrieveSharedPrincipalsAndAccess, GrantAccess, ModifyAccess, RevokeAccess, WhoAmI,
    /// RetrieveUserPrivileges, RetrieveAppComponents, InitializeFrom, LocalTimeFromUtcTime, DeleteFile, GetTrackingTokenEmail,
    /// RetrieveExchangeRate, RetrieveFormattedImportJobResults, CloneAsPatch, CloneAsSolution, SetAutoNumberSeed, GetAutoNumberSeed,
    /// GetNextAutoNumberValue, PublishXml, PublishAllXml, AddSolutionComponent, RemoveSolutionComponent, InsertOptionValue,
    /// UpdateOptionValue, ImportSolution, ImportSolutionAsync, ExportSolution, UninstallSolutionAsync, StageAndUpgrade,
    /// StageAndUpgradeAsync, DeleteAndPromote or DeleteAndPromoteAsync (74 fixed names, the name compared ordinal; S.2f6c4a, Decision 3;
    /// S.2f6c4b, Decision 3; S.2f6c5a, Decision 4; S.2f6c5b1, Decision 4; S.2f6c5b2, Decision 6; S.2f6c5c, Decision 5), or any custom API or activated
    /// action the catalog knows (the name compared ordinal), run as the SDK member's default branch runs it (S.2f6c3b, Decision 3), answered as
    /// <c>ExecuteAsync(OrganizationRequest)</c> answers the same request:
    /// the same checks, the request the pipeline runs built with its parameters in the same order, run through the pipeline's model entry
    /// (<see cref="RunAsync(Request, ModelRequestChain?, CancellationToken)"/>), which hands the steps the typed request of its name. The
    /// caller's <c>Target</c> is validated in place, as the SDK member changes the caller's entity. Associate, Disassociate,
    /// RetrieveEntityChanges, the thirteen messages from AddUserToRecordTeam to ExecuteWorkflow, the five file block messages from
    /// InitializeFileBlocksUpload to DownloadBlock, ExecuteCosmosSqlQuery, the four duplicate detection messages, the three share
    /// messages, DeleteFile, GetTrackingTokenEmail and RetrieveExchangeRate run the caller's request itself, as the SDK member's default
    /// branch runs the caller's request read in (<see cref="DefaultBranchMessages"/>). The five audit messages and the two access reads run
    /// as the SDK member's audit and access arms run them, on the caller's request itself: the audit messages through
    /// <see cref="AuditMessages"/> without a session, the access
    /// reads through <see cref="AccessMessages"/> in a connection of their own. WhoAmI, RetrieveUserPrivileges, RetrieveAppComponents,
    /// InitializeFrom and LocalTimeFromUtcTime run as the SDK member's arms of the same names run them, on the caller's request itself:
    /// WhoAmI, RetrieveUserPrivileges, RetrieveAppComponents and InitializeFrom through the core's model members in a connection of their
    /// own, LocalTimeFromUtcTime through <see cref="TimeZoneMessages.Execute(Request)"/>, with the same checks and the same run as the SDK edge.
    /// RetrieveFormattedImportJobResults, CloneAsPatch, CloneAsSolution and the three autonumber messages run as the SDK member's arms of the
    /// same names run them, with the same checks and the same run as the SDK edge: RetrieveFormattedImportJobResults reads the
    /// <c>importjob</c> through a model Retrieve run as the SDK member's <c>RetrieveAsync</c> runs it, CloneAsPatch and CloneAsSolution are
    /// refused with the SDK member's fault, the autonumber messages run through <see cref="AutoNumberMessages"/> without a session.
    /// PublishXml, PublishAllXml, AddSolutionComponent, RemoveSolutionComponent, InsertOptionValue and UpdateOptionValue run as the SDK
    /// member's metadata arm runs them, through the model entry of <see cref="MetadataOperations"/> without a session, with the same checks
    /// and the same run as the SDK edge (InsertOptionValue and UpdateOptionValue take their <c>Label</c> and <c>Description</c> as
    /// <see cref="Xrmd.Model.Metadata.LabelSet"/>s).
    /// The eight solution messages run as the SDK member's arms of the same names run them, outside the pipeline, with the same checks
    /// and the same run as the SDK edge (S.2f6c5c, Decision 5): ImportSolution, ImportSolutionAsync, StageAndUpgrade and
    /// StageAndUpgradeAsync read the file and the options with <see cref="SolutionImporter.ReadRequest(Request)"/> and hand them to the
    /// importer or the promoter; ExportSolution runs <see cref="SolutionExporter.ExportAsync(Caller, Request, CancellationToken)"/>;
    /// UninstallSolutionAsync reads <c>SolutionUniqueName</c> and queues the uninstall; DeleteAndPromote and DeleteAndPromoteAsync read
    /// <c>UniqueName</c> and promote or queue the promotion. <c>ExecuteAsync</c> is not taken (the SDK member runs it). The solution
    /// parameters with no simpler model value are a <see cref="SolutionStagingValue"/> (<c>SolutionParameters</c>), an
    /// <see cref="OpaqueValue"/> (<c>LayerDesiredOrder</c>, <c>ExportComponentsParams</c>) and a <see cref="RecordCollection"/>
    /// (<c>ComponentParameters</c>).
    /// CalculateRollupField runs the caller's request itself too, its <c>Target</c>, when it is a <see cref="RecordReference"/>,
    /// normalised in place first (a key resolved or refused), as the SDK member normalises the caller's reference. The four bulk messages
    /// take one of two paths: on a standard table CreateMultiple, UpdateMultiple and UpsertMultiple run as one pipeline execution of the
    /// prepared request, all or nothing; on an elastic table, and DeleteMultiple on any table, each target runs as its single-record
    /// message on the caller's own target (a failed target does not stop the others).
    /// </summary>
    /// <returns>Create: <c>id</c> and, when the run answered one, the session token; Retrieve: <c>Entity</c>; Update: the session token
    /// when answered; Upsert: the pipeline's response (<c>RecordCreated</c>, <c>Target</c>); Delete, Associate and Disassociate: no
    /// result; RetrieveEntityChanges: the pipeline's response, <c>EntityChanges</c> holding the page (a
    /// <see cref="RecordChanges"/>, or the page a step left there when it has no model twin); CreateMultiple: <c>Ids</c>, a
    /// <see cref="Guid"/> array in target order; UpsertMultiple: <c>Results</c>, one <c>Upsert</c> response per target; UpdateMultiple
    /// and DeleteMultiple: no result; on an elastic table, the session token of the last write except for DeleteMultiple; the thirteen
    /// messages from AddUserToRecordTeam to ExecuteWorkflow, the five file block messages, CalculateRollupField, ExecuteCosmosSqlQuery, the
    /// four duplicate detection messages and the three share messages: the model entry's response as it is (read in when it is an unread
    /// shell, so an output a post-operation step replaced reaches the caller); an audit message or an access read: the model response as it
    /// is; WhoAmI, RetrieveUserPrivileges, RetrieveAppComponents, InitializeFrom and LocalTimeFromUtcTime: the model response as it is;
    /// DeleteFile, GetTrackingTokenEmail and RetrieveExchangeRate: the model entry's response as it is (read in when it is an unread shell);
    /// RetrieveFormattedImportJobResults and the autonumber messages: the model response as it is; PublishXml, PublishAllXml,
    /// AddSolutionComponent, RemoveSolutionComponent, InsertOptionValue (<c>NewOptionValue</c>, an <see cref="int"/>) and UpdateOptionValue:
    /// the model response as it is; ImportSolution: no result; ImportSolutionAsync and StageAndUpgradeAsync: <c>AsyncOperationId</c> (a
    /// <see cref="Guid"/>) and <c>ImportJobKey</c> (the import job id as a string); ExportSolution: <c>ExportSolutionFile</c> (the
    /// solution file's bytes); UninstallSolutionAsync and DeleteAndPromoteAsync: <c>AsyncOperationId</c>; StageAndUpgrade and
    /// DeleteAndPromote: <c>SolutionId</c>; a
    /// custom API or an activated action: the model entry's response as it is (read
    /// in when it is an unread shell).</returns>
    /// <exception cref="NotSupportedException">Any other message.</exception>
    /// <exception cref="XrmdFaultException">As the SDK member: 503 while the organization is locked for a migration, 400 for a
    /// missing or invalid parameter or an unknown table, 403 when the caller has no systemuser, else the pipeline's faults; for an
    /// elastic bulk message the first failed target's fault, with <c>Plugin.BulkApiErrorDetails</c> listing every failed target.</exception>
    public Task<Response> ExecuteAsync(Request request, CancellationToken ct = default) => ExecuteModelAsync(request, false, ct);

    /// <summary>
    /// Upserts <paramref name="target"/> through the model door (the model twin of the SDK <c>UpsertAsync(Entity, bool, bool?, …)</c>,
    /// the Web API's PATCH, #76 ruling B11): with <paramref name="createOnly"/> an existing row of a standard table is a 412
    /// DuplicateRecord, raised inside the Upsert's transaction; the mark is not a request parameter.
    /// </summary>
    /// <param name="suppressDuplicateDetection">The duplicate check of the inner Create or Update; null leaves the default.</param>
    /// <returns>The pipeline's response, with <c>RecordCreated</c> and <c>Target</c>.</returns>
    public async Task<Response> UpsertAsync(Record target, bool createOnly, bool? suppressDuplicateDetection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        var request = new Request { Name = ElasticUpsert.MessageName, Parameters = { ["Target"] = target } };
        if (suppressDuplicateDetection is { } suppress) request[Duplicates.DuplicateFinder.SuppressParameter] = suppress;
        return await ExecuteModelAsync(request, createOnly, ct);
    }

    /// <summary>
    /// Runs a query already in the <see cref="QueryModel"/> form for the resolved caller, on the model (the twin of the SDK
    /// <c>RetrieveMultipleAsync(QueryModel)</c>): the rows are the core's own records.
    /// </summary>
    /// <exception cref="XrmdFaultException">403 when the caller has no systemuser; InvalidArgument (400) for an invalid or
    /// unsupported query; AggregateQueryRecordLimitExceeded (400).</exception>
    public async Task<RecordCollection> RetrieveRecordsAsync(QueryModel query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return (RecordCollection)(await RunDoorAsync(QueryRequest(query), ct)).Results["EntityCollection"]!;
    }

    /// <summary>
    /// Runs a <see cref="RecordQuery"/> for the resolved caller, on the model (S.2h2a, Decision 3): the model twin of the SDK
    /// <c>RetrieveMultipleAsync(QueryBase)</c> for a query expression. The caller is resolved first, then the query is read, as the SDK member does, then a model RetrieveMultiple whose
    /// <c>Query</c> is <paramref name="query"/> itself runs through the pipeline's model entry. The steps get the typed request of its
    /// name with the query's SDK twin; a step's change to that twin is read back into <paramref name="query"/>, as a step's change reaches
    /// the caller's own query object on the SDK member. The runs of one query instance (the pages a caller reads with it) share a request
    /// chain, so the steps of every page see one SDK twin of it, as they see the caller's one query object on the SDK member.
    /// A <see cref="RecordQuery"/> instance must not run concurrently on one service: all pages of one query share one request chain.
    /// </summary>
    /// <exception cref="XrmdFaultException">403 when the caller has no systemuser; InvalidArgument (400) for an invalid or
    /// unsupported query; AggregateQueryRecordLimitExceeded (400).</exception>
    public async Task<RecordCollection> RetrieveRecordsAsync(RecordQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await callerResolver.ResolveAsync(ct); // the caller first, then the query, as the SDK member does
        CoreOperations.ReadQuery(query);
        var request = new Request { Name = "RetrieveMultiple", Parameters = { ["Query"] = query } };
        return (RecordCollection)(await RunDoorAsync(request, _queryChains.GetValue(query, _ => new ModelRequestChain()), ct))
            .Results["EntityCollection"]!;
    }

    /// <summary>The request chain of each query run by <see cref="RetrieveRecordsAsync(RecordQuery, CancellationToken)"/> (S.2h2a, Decision 3).</summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<RecordQuery, ModelRequestChain> _queryChains = new();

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
    /// Deletes the record through the pipeline, on the model. The Delete of a managed <c>solution</c> row is its uninstall instead
    /// (plan 2.6, ruling M9: <see cref="SolutionUninstaller"/>, outside the pipeline, in a transaction of its own, refused when it
    /// would drop data, ruling M10).
    /// </summary>
    /// <exception cref="XrmdFaultException">ObjectDoesNotExist (404) when the record does not exist; the refusals of the
    /// uninstall.</exception>
    public async Task DeleteRecordAsync(string entityName, Guid id, CancellationToken ct = default)
    {
        DemandNotLocked("Delete");
        var m = ops.TableOf(entityName);
        if (m.LogicalName == SolutionDeleter.Table)
        {
            if (changeSet?.Session is not null)
                throw XrmdFaultException.InvalidArgument("A solution cannot be deleted in a change set: its uninstall commits in a transaction of its own.");
            var caller = await callerResolver.ResolveAsync(ct);
            if (await uninstaller.ManagedNameAsync(id, ct) is { } managed)
            {
                await uninstaller.UninstallAsync(caller, managed, new UninstallOptions(DropData: false, DryRun: false, FromSdk: true), ct);
                return;
            }
        }
        await RunAsync(new Request { Name = "Delete", Parameters = { ["Target"] = new RecordReference { LogicalName = entityName, Id = id } } }, null, ct);
    }

    /// <summary>
    /// The messages the SDK edge's <c>default:</c> arm runs (one pipeline run of the caller's request read in), which the model door runs
    /// the same way, the caller's request itself (S.2f6b2a, Decision 2; S.2f6c1, Decision 3; S.2f6c2, Decision 3; S.2f6c3a, Decision 3):
    /// Associate, Disassociate, RetrieveEntityChanges, the record team, role privilege and queue messages, SendEmail, ExecuteWorkflow, the
    /// five file block messages (InitializeFileBlocksUpload, UploadBlock, CommitFileBlocksUpload, InitializeFileBlocksDownload,
    /// DownloadBlock), ExecuteCosmosSqlQuery and the four duplicate detection messages (PublishDuplicateRule, UnpublishDuplicateRule,
    /// RetrieveDuplicates, BulkDetectDuplicates) (S.2f6c3a, Decision 3), the three share messages (GrantAccess, ModifyAccess, RevokeAccess)
    /// (S.2f6c4a, Decision 3), and DeleteFile, RetrieveExchangeRate and GetTrackingTokenEmail (S.2f6c5a, Decision 4). Names compared
    /// ordinal.
    /// </summary>
    private static readonly HashSet<string> DefaultBranchMessages = new(StringComparer.Ordinal)
    {
        "Associate", "Disassociate", ChangeTracker.MessageName, Xrmd.Security.AccessTeamRules.AddUserToRecordTeam,
        Xrmd.Security.AccessTeamRules.RemoveUserFromRecordTeam, "AddPrivilegesRole", "RemovePrivilegeRole", QueueSchema.AddToQueue,
        QueueSchema.RemoveFromQueue, QueueSchema.RouteTo, QueueSchema.AddPrincipalToQueue, QueueSchema.PickFromQueue, QueueSchema.ReleaseToQueue,
        QueueSchema.RetrieveUserQueues, EmailMessages.SendEmail, PipelineExecutor.ExecuteWorkflowMessage, "InitializeFileBlocksUpload",
        "UploadBlock", "CommitFileBlocksUpload", "InitializeFileBlocksDownload", "DownloadBlock", ElasticCosmosQuery.MessageName,
        Duplicates.DuplicateRulePublisher.PublishMessage, Duplicates.DuplicateRulePublisher.UnpublishMessage,
        Duplicates.DuplicateFinder.RetrieveMessage, Duplicates.BulkDetectDuplicatesJob.Message, "GrantAccess", "ModifyAccess", "RevokeAccess",
        "DeleteFile", CurrencyMessages.MessageName, EmailMessages.GetTrackingTokenEmail,
    };

    /// <summary>
    /// True when <paramref name="name"/> is the name of a custom API or of an activated action that the catalog knows, compared ordinal
    /// (S.2f6c3b, Decision 3): never a name the server handles itself (<see cref="PipelineExecutor.IsReservedMessageName(string)"/>) or a
    /// name of <see cref="DefaultBranchMessages"/>; a custom API whose unique name equals it, else an activated action whose message
    /// equals it. Raises no fault of its own; false on a service built without the catalog.
    /// </summary>
    private async Task<bool> IsCatalogNameAsync(string name, CancellationToken ct)
    {
        if (executor.IsReservedMessageName(name) || DefaultBranchMessages.Contains(name)) return false;
        if (customApis is not null && await customApis.FindAsync(name, ct) is { } api && string.Equals(api.UniqueName, name, StringComparison.Ordinal))
            return true;
        return activatedActions is not null
               && (await activatedActions.GetAsync(ct)).Any(action => string.Equals(action.Message, name, StringComparison.Ordinal));
    }

    /// <summary>
    /// The model door's switch (Decision 2): <paramref name="createOnly"/> is the create-only flag of an Upsert
    /// (<see cref="UpsertAsync(Record, bool, bool?, CancellationToken)"/>; a parameter, never a mark on the caller's request).
    /// </summary>
    private async Task<Response> ExecuteModelAsync(Request request, bool createOnly, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var fixedName = request.Name is "Create" or "Retrieve" or "Update" or "Delete" or ElasticUpsert.MessageName or BulkTargets.CreateMultiple
            or BulkTargets.UpdateMultiple or BulkTargets.UpsertMultiple or BulkTargets.DeleteMultiple or CoreOperations.CalculateRollupFieldMessage
            || (request.Name is { } given && DefaultBranchMessages.Contains(given))
            // The five audit messages and the two access reads, compared ordinal (S.2f6c4a, Decision 3).
            || (request.Name is { } audited && AuditMessages.Messages.Contains(audited, StringComparer.Ordinal))
            || request.Name is AccessMessages.RetrievePrincipalAccess or AccessMessages.RetrieveSharedPrincipalsAndAccess
            // The five function messages, compared ordinal as the SDK edge's arms compare them (S.2f6c4b, Decision 3).
            || request.Name is "WhoAmI" or "RetrieveUserPrivileges" or CoreOperations.RetrieveAppComponents or InitializeFrom.MessageName
                or TimeZoneMessages.LocalTimeFromUtcTime
            // The job read, the patch refusals and the three autonumber messages, compared ordinal (S.2f6c5a, Decision 4).
            || request.Name is RetrieveFormattedImportJobResults or "CloneAsPatch" or "CloneAsSolution"
            // X.18: the read of a secret environment variable, compared ordinal.
            || request.Name is CoreOperations.RetrieveEnvironmentVariableSecretValue
            // X.19a: the activity rollup read, compared ordinal.
            || request.Name is CoreOperations.RetrieveActivityRollup
            || (request.Name is { } seeded && AutoNumberMessages.Messages.Contains(seeded, StringComparer.Ordinal))
            // The publish and solution component messages, compared ordinal (S.2f6c5b1, Decision 4).
            || request.Name is "PublishXml" or "PublishAllXml" or "AddSolutionComponent" or "RemoveSolutionComponent"
            // The two option value messages, compared ordinal (S.2f6c5b2, Decision 6).
            || request.Name is "InsertOptionValue" or "UpdateOptionValue"
            // The eight solution messages, compared ordinal as the SDK edge's arms compare them; ExecuteAsync stays refused (S.2f6c5c,
            // Decision 5).
            || request.Name is "ImportSolution" or "ImportSolutionAsync" or "ExportSolution" or "UninstallSolutionAsync" or "StageAndUpgrade"
                or "StageAndUpgradeAsync" or "DeleteAndPromote" or "DeleteAndPromoteAsync";
        // A name outside the fixed set is looked up once in the custom API catalog (S.2f6c3b, Decision 3).
        var catalog = !fixedName && request.Name is { } candidate && await IsCatalogNameAsync(candidate, ct);
        if (!fixedName && !catalog)
            throw new NotSupportedException($"The model door of the organization service does not take '{request.Name}' yet: use the SDK member.");
        var name = request.Name!; // a fixed name or a catalog name, never null
        DemandNotLocked(name);
        RefuseOutsideChangeSet(name);
        switch (name)
        {
            case "Create":
                var created = CoreOperations.Parameter<Record>(request, "Target", "Entity");
                ops.ValidateRecord(created, isCreate: true);
                var create = new Request { Name = "Create", Parameters = { ["Target"] = created } };
                if (request.Parameters.TryGetValue("SolutionUniqueName", out var solution) && solution is string { Length: > 0 })
                    create["SolutionUniqueName"] = solution;
                CopySuppressDuplicateDetection(request, create);
                var createdResponse = await RunDoorAsync(CarryPartition(request, create), ct);
                return CarrySessionToken(createdResponse, new Response { Name = "Create", Results = { ["id"] = (Guid)createdResponse.Results["id"]! } });
            case "Retrieve":
                UnmaskedData.Refuse(request);
                var target = CoreOperations.Parameter<RecordReference>(request, "Target", "EntityReference");
                Record entity;
                if (NeedsKey(ops.TableOf(target.LogicalName), target))
                {
                    // Plan 3.4: a row by key or of an elastic table keeps its key attributes and partition.
                    var keyed = new Request
                    {
                        Name = "Retrieve",
                        Parameters = { ["Target"] = target, ["ColumnSet"] = CoreOperations.Parameter<ColumnSelection>(request, "ColumnSet", "ColumnSet") },
                    };
                    entity = (Record)(await RunDoorAsync(CarryPartition(request, keyed), ct)).Results["Entity"]!;
                }
                else
                {
                    var columns = CoreOperations.Parameter<ColumnSelection>(request, "ColumnSet", "ColumnSet");
                    ops.TableOf(target.LogicalName);
                    var byId = new Request
                    {
                        Name = "Retrieve",
                        Parameters = { ["Target"] = new RecordReference { LogicalName = target.LogicalName, Id = target.Id }, ["ColumnSet"] = columns },
                    };
                    entity = (Record)(await RunDoorAsync(byId, ct)).Results["Entity"]!;
                }
                return new Response { Name = "Retrieve", Results = { ["Entity"] = entity } };
            case "Update":
                var updated = CoreOperations.Parameter<Record>(request, "Target", "Entity");
                ops.ValidateRecord(updated, isCreate: false);
                var update = new Request { Name = "Update", Parameters = { ["Target"] = updated } };
                CopySuppressDuplicateDetection(request, update);
                return CarrySessionToken(await RunDoorAsync(CarryPartition(request, update), ct), new Response { Name = "Update" });
            case "Delete":
                var deleted = CoreOperations.Parameter<RecordReference>(request, "Target", "EntityReference");
                if (NeedsKey(ops.TableOf(deleted.LogicalName), deleted))
                    await RunDoorAsync(CarryPartition(request, new Request { Name = "Delete", Parameters = { ["Target"] = deleted } }), ct); // plan 3.4
                else
                    await DeleteRecordAsync(deleted.LogicalName, deleted.Id, ct);
                return new Response { Name = "Delete" };
            case CoreOperations.CalculateRollupFieldMessage:
                // A Target given by key is resolved (or refused) before the run, in place: the caller's model reference is the one
                // normalised, as the SDK member writes the normalised reference into the caller's. A Target of another type is left to the
                // core's fault (plan 2.12b; S.2f6c3a, Decision 3).
                if (request.Parameters.TryGetValue("Target", out var rollupTarget) && rollupTarget is RecordReference rollupRow)
                    ops.NormalizeRollupTarget(rollupRow);
                return await RunDoorAsync(request, ct);
            case var n when AuditMessages.Messages.Contains(n, StringComparer.Ordinal):
                // The SDK member's audit arm without the mirror: the same checks and the same run as the SDK edge, the model response
                // returned as it is (S.2f6c4a, Decision 3).
                return await audit.ExecuteAsync(request, await callerResolver.ResolveAsync(ct), null, ct);
            case AccessMessages.RetrievePrincipalAccess or AccessMessages.RetrieveSharedPrincipalsAndAccess:
            {
                // The SDK member's access arm without the mirror: the same checks and the same run as the SDK edge, the model response
                // returned as it is (S.2f6c4a, Decision 3).
                var accessCaller = await callerResolver.ResolveAsync(ct);
                await using var accessConn = await factory.OpenAsync(ct);
                return await access.ExecuteAsync(request, accessCaller, new DataSession(accessConn, null), ct);
            }
            case "WhoAmI":
            {
                // The SDK member's WhoAmI arm without the mirror: the same checks and the same run as the SDK edge, the model response
                // returned as it is (S.2f6c4b, Decision 3).
                await using var whoAmIConn = await factory.OpenAsync(ct);
                var whoAmICaller = await CallerAsync(whoAmIConn, ct);
                return CoreOperations.WhoAmIOf(whoAmICaller, await OrganizationIdAsync(whoAmIConn, ct));
            }
            case "RetrieveUserPrivileges":
                // The SDK member's arm without the mirror, in a connection of its own: the same checks and the same run as the SDK edge,
                // the model response returned as it is (S.2f6c4b, Decision 3).
                await using (var privilegesConn = await factory.OpenAsync(ct))
                    return await ops.RetrieveUserPrivilegesAsync(request, await callerResolver.ResolveAsync(ct),
                        new DataSession(privilegesConn, null), ct);
            case CoreOperations.RetrieveAppComponents:
                // As RetrieveUserPrivileges (S.2f6c4b, Decision 3).
                await using (var componentsConn = await factory.OpenAsync(ct))
                    return await ops.RetrieveAppComponentsAsync(request, await callerResolver.ResolveAsync(ct),
                        new DataSession(componentsConn, null), ct);
            case InitializeFrom.MessageName:
                // As RetrieveUserPrivileges (S.2f6c4b, Decision 3).
                await using (var initializeConn = await factory.OpenAsync(ct))
                    return await ops.InitializeFromAsync(request, await callerResolver.ResolveAsync(ct), new DataSession(initializeConn, null), ct);
            case TimeZoneMessages.LocalTimeFromUtcTime:
                // The SDK member's time zone arm without the mirror: the same checks and the same run as the SDK edge, the model body's
                // response returned as it is (S.2f6c4b, Decisions 2 and 3).
                await callerResolver.ResolveAsync(ct);
                return TimeZoneMessages.Execute(request);
            case RetrieveFormattedImportJobResults:
            {
                // The SDK member's arm without the mirror: the job id, the table, then the Retrieve of the job's data run as RetrieveAsync
                // runs it, in that order; the same checks and the same run as the SDK edge, the model response returned as it is
                // (S.2f6c5a, Decision 4).
                var jobId = CoreOperations.ImportJobIdParameter(request);
                ops.TableOf("importjob");
                var read = new Request
                {
                    Name = "Retrieve",
                    Parameters =
                    {
                        ["Target"] = new RecordReference { LogicalName = "importjob", Id = jobId },
                        ["ColumnSet"] = new ColumnSelection { Columns = ["data"] },
                    },
                };
                return CoreOperations.FormattedImportJobResults((Record)(await RunDoorAsync(read, ct)).Results["Entity"]!);
            }
            case CoreOperations.RetrieveEnvironmentVariableSecretValue:
                // X.18: as RetrieveUserPrivileges, the SDK member's arm without the mirror: the core's model member in a connection of
                // its own, the model response returned as it is.
                await using (var secretConn = await factory.OpenAsync(ct))
                    return await ops.RetrieveEnvironmentVariableSecretValueAsync(request, await callerResolver.ResolveAsync(ct),
                        new DataSession(secretConn, null), ct);
            case CoreOperations.RetrieveActivityRollup:
                // X.19a: as RetrieveEnvironmentVariableSecretValue, the core's model member in a connection of its own (a read: no
                // transaction), the model response returned as it is.
                await using (var rollupConn = await factory.OpenAsync(ct))
                    return await ops.RetrieveActivityRollupAsync(request, await callerResolver.ResolveAsync(ct),
                        new DataSession(rollupConn, null), ct);
            case "CloneAsPatch" or "CloneAsSolution":
                // The SDK member's arm: solution patches are deferred (plan 2.6, ruling M12), refused with the same checks and the same
                // fault as the SDK edge (S.2f6c5a, Decision 4).
                await callerResolver.ResolveAsync(ct);
                throw XrmdFaultException.InvalidArgument($"{name} is not supported: {PatchDetector.NotSupported}.");
            case var n when AutoNumberMessages.Messages.Contains(n, StringComparer.Ordinal):
                // The SDK member's autonumber arm without the mirror: the model twin, the same checks and the same run as the SDK edge,
                // the model response returned as it is (S.2f6c5a, Decisions 3 and 4).
                return await autoNumbers.ExecuteAsync(request, await callerResolver.ResolveAsync(ct), null, ct);
            case "PublishXml" or "PublishAllXml" or "AddSolutionComponent" or "RemoveSolutionComponent" or "InsertOptionValue" or "UpdateOptionValue":
                // The SDK member's metadata arm without the mirror: the model entry of MetadataOperations without a session, the same checks
                // and the same run as the SDK edge, the model response returned as it is (S.2f6c5b1, Decision 4; the two option value
                // messages: S.2f6c5b2, Decision 6).
                return await metadata.ExecuteAsync(request, await callerResolver.ResolveAsync(ct), null, ct);
            case "ImportSolution":
            {
                // The SDK member's arm without the mirror, the request read by the importer's model reader: the import in a transaction of
                // its own, with the same checks and the same run as the SDK edge (S.2f6c5c, Decision 5).
                var (file, options) = SolutionImporter.ReadRequest(request);
                await importer.ImportInOwnTransactionAsync(await callerResolver.ResolveAsync(ct), file, options, ct);
                return new Response { Name = "ImportSolution" };
            }
            case "ExportSolution":
            {
                // The SDK member's arm without the mirror, through the exporter's model entry: the same checks and the same run as the SDK
                // edge (S.2f6c5c, Decision 5).
                var exported = await exporter.ExportAsync(await callerResolver.ResolveAsync(ct), request, ct);
                return new Response { Name = "ExportSolution", Results = { ["ExportSolutionFile"] = exported } };
            }
            case "ImportSolutionAsync":
            {
                // As ImportSolution, queued (S.2f6c5c, Decision 5).
                var (queuedFile, queuedOptions) = SolutionImporter.ReadRequest(request);
                var (operationId, importJobId) = await importer.EnqueueAsync(await callerResolver.ResolveAsync(ct), queuedFile, queuedOptions, ct);
                return new Response
                {
                    Name = "ImportSolutionAsync",
                    Results = { ["AsyncOperationId"] = operationId, ["ImportJobKey"] = importJobId.ToString() },
                };
            }
            case "UninstallSolutionAsync":
            {
                // The SDK member's arm without the mirror, the name read inline: the uninstall queued, with the same checks and the same run
                // as the SDK edge (S.2f6c5c, Decision 5).
                var uninstalled = request.Parameters.TryGetValue("SolutionUniqueName", out var uninstallName) && uninstallName is string { Length: > 0 } text
                    ? text
                    : throw XrmdFaultException.InvalidArgument("Required parameter 'SolutionUniqueName' of request 'UninstallSolutionAsync' is missing.");
                var uninstallJob = await uninstaller.EnqueueAsync(await callerResolver.ResolveAsync(ct), uninstalled, ct);
                return new Response { Name = "UninstallSolutionAsync", Results = { ["AsyncOperationId"] = uninstallJob } };
            }
            case "StageAndUpgrade":
            {
                // The SDK member's arm without the mirror, the request read by the importer's model reader: staged and promoted in one
                // transaction, with the same checks and the same run as the SDK edge (S.2f6c5c, Decision 5).
                var (upgradeFile, upgradeOptions) = SolutionImporter.ReadRequest(request);
                var upgraded = await promoter.StageAndUpgradeAsync(await callerResolver.ResolveAsync(ct), upgradeFile, upgradeOptions, ct);
                return new Response { Name = "StageAndUpgrade", Results = { ["SolutionId"] = upgraded.SolutionId } };
            }
            case "StageAndUpgradeAsync":
            {
                // As StageAndUpgrade, queued (S.2f6c5c, Decision 5).
                var (queuedUpgradeFile, queuedUpgradeOptions) = SolutionImporter.ReadRequest(request);
                var (upgradeJob, upgradeImportJob) = await promoter.EnqueueStageAndUpgradeAsync(await callerResolver.ResolveAsync(ct),
                    queuedUpgradeFile, queuedUpgradeOptions, ct);
                return new Response
                {
                    Name = "StageAndUpgradeAsync",
                    Results = { ["AsyncOperationId"] = upgradeJob, ["ImportJobKey"] = upgradeImportJob.ToString() },
                };
            }
            case "DeleteAndPromote":
            {
                // The SDK member's arm without the mirror, the name read by PromoteName(Request): the promotion in a transaction of its own,
                // with the same checks and the same run as the SDK edge (S.2f6c5c, Decision 5).
                var (promotedId, _) = await promoter.PromoteInOwnTransactionAsync(await callerResolver.ResolveAsync(ct), PromoteName(request),
                    new PromoteOptions(DropData: false, DryRun: false, FromSdk: true), ct);
                return new Response { Name = "DeleteAndPromote", Results = { ["SolutionId"] = promotedId } };
            }
            case "DeleteAndPromoteAsync":
            {
                // As DeleteAndPromote, queued (S.2f6c5c, Decision 5).
                var promoteJob = await promoter.EnqueueAsync(await callerResolver.ResolveAsync(ct), PromoteName(request), ct);
                return new Response { Name = "DeleteAndPromoteAsync", Results = { ["AsyncOperationId"] = promoteJob } };
            }
            case var n when DefaultBranchMessages.Contains(n):
                // The SDK member's default branch, the caller's request run as it is (S.2f6b2a, Decision 2; S.2f6c1, Decision 3; S.2f6c2,
                // Decision 3; S.2f6c3a, Decision 3; S.2f6c5a, Decision 4).
                return await RunDoorAsync(request, ct);
            case var _ when catalog:
                // A custom API or an activated action: the SDK member's default branch, the caller's request run as it is (plan 15;
                // issue #343; S.2f6c3b, Decision 3).
                return await RunDoorAsync(request, ct);
            case BulkTargets.CreateMultiple or BulkTargets.UpdateMultiple or BulkTargets.UpsertMultiple or BulkTargets.DeleteMultiple:
                return await DoorBulkAsync(request, ct);
            default: // ElasticUpsert.MessageName
                // Plan 3.4, ruling E6 (elastic) and #76, ruling B10 (standard: an inner Create or Update in the pipeline).
                var upserted = CoreOperations.Parameter<Record>(request, "Target", "Entity");
                var upsert = new Request { Name = ElasticUpsert.MessageName, Parameters = { ["Target"] = upserted } };
                if (ElasticTables.IsElastic(ops.TableOf(upserted.LogicalName)))
                {
                    // The elastic Upsert replaces the row and never reads the create-only mark: refuse it rather than ignore it.
                    if (createOnly)
                        throw XrmdFaultException.InvalidArgument(
                            $"Create-only upsert is not supported for the elastic table '{upserted.LogicalName}'.");
                    ops.ValidateRecord(upserted, isCreate: true);
                }
                else
                    // Standard: the inner Create or Update validates the target with its own rules and gets the optional parameters
                    // a direct Create or Update would get (StandardUpsert.CarryParameters).
                    CopySuppressDuplicateDetection(request, upsert);
                var crossed = CarryPartition(request, upsert);
                if (createOnly) StandardUpsert.MarkCreateOnly(crossed);
                return await RunDoorAsync(crossed, ct);
        }
    }

    /// <summary>
    /// A request of the model door run as <see cref="RunAsync(Request, ModelRequestChain?, CancellationToken)"/> runs it, its answer
    /// read in when the model entry gave back an unread shell (<see cref="IChainEdge.ReadAnswer"/>, S.2i3b3a, Decision 2), so the door's
    /// answer holds the results.
    /// </summary>
    private Task<Response> RunDoorAsync(Request request, CancellationToken ct) => RunDoorAsync(request, null, ct);

    /// <summary>
    /// <see cref="RunDoorAsync(Request, CancellationToken)"/> on <paramref name="chain"/> (the elastic bulk singles of the door, S.2f6b2b).
    /// </summary>
    private async Task<Response> RunDoorAsync(Request request, ModelRequestChain? chain, CancellationToken ct) =>
        executor.Edge.ReadAnswer(request, await RunAsync(request, chain, ct));

    /// <summary>
    /// The door's CreateMultiple, UpdateMultiple, UpsertMultiple and DeleteMultiple (S.2f6b2b, Decision 3), as the SDK member runs them:
    /// the targets prepared (<see cref="BulkTargets.Prepare(Request, IMetadataStore, out TableDefinition)"/>); on an elastic table, and
    /// for DeleteMultiple, each target as the single-record message (<see cref="DoorElasticBulkAsync"/>); on a standard table one
    /// pipeline execution of the prepared request, all or nothing (#76, ruling B1), each target of a CreateMultiple or an UpdateMultiple
    /// validated in place (an UpsertMultiple target is validated by the branch its inner Upsert takes, ruling B10), with the
    /// optional parameters a single message gets.
    /// </summary>
    /// <returns>The pipeline's response (CreateMultiple: <c>Ids</c>, a <see cref="Guid"/> array in target order), or the answer of
    /// <see cref="DoorElasticBulkAsync"/>.</returns>
    private async Task<Response> DoorBulkAsync(Request request, CancellationToken ct)
    {
        var bulk = BulkTargets.Prepare(request, ops.Store, out var table);
        if (ElasticTables.IsElastic(table) || bulk.Name == BulkTargets.DeleteMultiple)
            // Plan 3.4, ruling E5: each target as a single-record message through this same entry.
            return await DoorElasticBulkAsync(request, ct);
        if (bulk.Name != BulkTargets.UpsertMultiple)
            foreach (var target in ((RecordCollection)bulk.Parameters[BulkTargets.TargetsParameter]!).Records)
                ops.ValidateRecord(target, isCreate: bulk.Name == BulkTargets.CreateMultiple);
        CopySuppressDuplicateDetection(request, bulk);
        return await RunDoorAsync(CarryPartition(request, bulk), ct);
    }

    /// <summary>
    /// The door's elastic bulk fan-out (S.2f6b2b, Decision 3; the model twin of the SDK edge's <c>ElasticBulkAsync</c>):
    /// <see cref="ElasticBulkMessages.ExecuteAsync"/> runs each target as its single-record message, each target checked
    /// (<see cref="ValidateBulkSingle"/>) and run on one request chain (<see cref="IChainEdge.BulkTwins"/>, S.2i3b3a, Decision 2). The
    /// singles hold the caller's own model targets, so the checks' in-place changes are the caller's; a value several targets hold is one
    /// SDK value on that chain, so a step's in-place change to it reaches every target that holds it, as it reaches every target of an
    /// SDK caller sharing one value. The answer is <see cref="BulkTargets.Response(string, IReadOnlyList{Response})"/> of the singles'
    /// answers, with the session token of the last write (none for DeleteMultiple).
    /// </summary>
    private async Task<Response> DoorElasticBulkAsync(Request request, CancellationToken ct)
    {
        var targets = BulkTargets.Read(request);
        var message = targets.Message;
        var twins = executor.Edge.BulkTwins(targets.Items);
        Response?[] singles;
        try
        {
            singles = await ElasticBulkMessages.ExecuteAsync(request, async (single, i) =>
            {
                twins.ReadIn(i);
                try
                {
                    ValidateBulkSingle(single);
                }
                finally
                {
                    twins.WriteOut(i);
                }
                return await RunDoorAsync(single, twins.Chain, ct);
            }, ops.Store, ct);
        }
        finally
        {
            twins.ReadAllIn();
        }
        var response = BulkTargets.Response(message, singles);
        // The session token of the last target written (a failure throws, so every other entry ran); a delete carries none.
        var lastWrite = message == BulkTargets.DeleteMultiple ? null : singles.LastOrDefault(single => single is not null);
        return lastWrite is null ? response : CarrySessionToken(lastWrite, response);
    }

    /// <summary>
    /// Carries the optional parameter <c>SuppressDuplicateDetection</c> of a model Create, Update or Upsert over to the request the
    /// pipeline runs (plan 2.15, ruling D1); the core checks its value.
    /// </summary>
    private static void CopySuppressDuplicateDetection(Request from, Request to)
    {
        if (from.Parameters.TryGetValue(Duplicates.DuplicateFinder.SuppressParameter, out var suppress))
            to[Duplicates.DuplicateFinder.SuppressParameter] = suppress;
    }

    /// <summary>
    /// <paramref name="to"/> with the parameters of <paramref name="from"/> that name the row's partition (<c>partitionId</c>, any
    /// case), so the request the organization service rebuilds for the pipeline keeps them.
    /// </summary>
    private static Request CarryPartition(Request from, Request to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        foreach (var (name, value) in from.Parameters)
            if (string.Equals(name, ElasticRecordKey.PartitionIdParameter, StringComparison.OrdinalIgnoreCase))
                to[name] = value;
        return to;
    }

    /// <summary><paramref name="to"/> with the <see cref="ElasticRecords.SessionToken"/> of <paramref name="from"/>, if any.</summary>
    private static Response CarrySessionToken(Response from, Response to)
    {
        if (from.Results.TryGetValue(ElasticRecords.SessionToken, out var token)) to.Results[ElasticRecords.SessionToken] = token;
        return to;
    }

    /// <summary>
    /// True when the Retrieve or Delete of <paramref name="target"/> must reach the pipeline with the reference as given (its key
    /// attributes and partition): a reference by key, or any reference to an elastic table.
    /// </summary>
    private static bool NeedsKey(TableDefinition table, RecordReference target)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(target);
        return target.KeyAttributes is { Count: > 0 } || ElasticTables.IsElastic(table);
    }

    /// <summary>
    /// The <c>UniqueName</c> of a DeleteAndPromote or DeleteAndPromoteAsync model request: the model twin of the SDK edge's
    /// <c>PromoteName(OrganizationRequest)</c>, the same text with <see cref="Request.Name"/> (S.2f6c5c, Decision 5).
    /// </summary>
    /// <exception cref="XrmdFaultException">400 when it is missing or empty.</exception>
    private static string PromoteName(Request request) =>
        request.Parameters.TryGetValue("UniqueName", out var value) && value is string { Length: > 0 } name
            ? name
            : throw XrmdFaultException.InvalidArgument($"Required parameter 'UniqueName' of request '{request.Name}' is missing.");

    /// <summary>
    /// A message that commits in a transaction of its own (<see cref="OwnTransactionMessages"/>, the audit, autonumber and metadata
    /// messages) is refused while a change set is open.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 in an open change set.</exception>
    internal void RefuseOutsideChangeSet(string requestName)
    {
        if (changeSet?.Session is null) return;
        var name = requestName;
        if (OwnTransactionMessages.Contains(name) || AuditMessages.IsAuditMessage(name) || AutoNumberMessages.IsAutoNumberMessage(name)
            || MetadataOperations.IsMetadataMessage(name))
            throw XrmdFaultException.InvalidArgument($"The {name} message cannot run in a change set: it commits in a transaction of its own.");
    }

    /// <summary>
    /// The messages that write outside the pipeline, each in a transaction of its own, cannot join a change set (#130): refused
    /// with a 400 rather than run outside it.
    /// </summary>
    private static readonly HashSet<string> OwnTransactionMessages = new(StringComparer.Ordinal)
    {
        "ImportSolution", "ImportSolutionAsync", "ExecuteAsync", "UninstallSolutionAsync", "StageAndUpgrade", "StageAndUpgradeAsync",
        "DeleteAndPromote", "DeleteAndPromoteAsync",
    };

    /// <summary>
    /// Learn: elastic tables do not support multi-record transactions, so a change set cannot write one (#130). The table is the model
    /// <c>Target</c>'s (a record or a reference), else the <c>EntityName</c> of the model <c>Targets</c>.
    /// </summary>
    private void RefuseElasticInChangeSet(Request request)
    {
        var table = request.Parameters.TryGetValue("Target", out var target)
            ? target switch { Record r => r.LogicalName, RecordReference r => r.LogicalName, _ => null }
            : request.Parameters.TryGetValue(BulkTargets.TargetsParameter, out var targets) && targets is RecordCollection c ? c.EntityName : null;
        if (table is not null && ops.Store.GetTable(table) is { } m && ElasticTables.IsElastic(m))
            throw XrmdFaultException.InvalidArgument($"The elastic table '{table}' does not support transactions: it cannot be written in a change set.");
    }

    /// <exception cref="XrmdFaultException">403 NotMemberOfOrganization when no systemuser matches.</exception>
    internal Task<Caller> CallerAsync(DbConnection conn, CancellationToken ct) => callerResolver.ResolveAsync(conn, ct);

    internal async Task<Guid> OrganizationIdAsync(DbConnection conn, CancellationToken ct)
    {
        if (_organizationId is { } cached) return cached;
        var d = SqlDialects.For(conn);
        await using var cmd = conn.Command(d.Limit($"SELECT organizationid FROM {d.DataTable("organization")}", "1"));
        var id = await cmd.ExecuteScalarAsync(ct) as Guid?
                 ?? throw new InvalidOperationException("The organization has not been seeded (data.organization is empty).");
        _organizationId = id;
        return id;
    }
}
