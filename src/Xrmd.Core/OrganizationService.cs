using System.Data.Common;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.Elastic;
using Xrmd.Core.Errors;
using Xrmd.Core.Solutions;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Bulk;
using Xrmd.Query.Model;
using Xrmd.Solution;

namespace Xrmd.Core;

/// <summary>
/// The internal organization service (spec: every front end goes through it). Scoped: the caller's <c>systemuser</c> comes from the
/// scoped <see cref="CallerResolver"/>, so a request resolves it once.
/// <para>
/// S.2e3c3b2a (Decision 2): a partial class in two parts. This part names no SDK type: the migration lock and change-set rules, the
/// caller, the organization id, and the run of a model request through the pipeline's model entry
/// (<see cref="PipelineExecutor.ExecuteModelAsync"/>). The SDK edge (<c>Sdk/OrganizationService.Sdk.cs</c>) holds every public SDK
/// member, crosses the caller's request into the model once, and answers with the SDK twin of the model response.
/// </para>
/// </summary>
public sealed partial class OrganizationService(
    IDbConnectionFactory factory, CallerResolver callerResolver, CoreOperations ops, PipelineExecutor executor, MetadataOperations metadata,
    SolutionImporter importer, SolutionExporter exporter, AuditMessages audit, Xrmd.Security.FieldSecurity fields,
    AutoNumberMessages autoNumbers, SolutionUninstaller uninstaller, SolutionPromoter promoter, AccessMessages access,
    ChangeSet? changeSet = null, IMigrationLock? migrationLock = null)
{
    private readonly IMigrationLock _migrationLock = migrationLock ?? NoMigrationLock.Instance;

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
    private void DemandNotLocked(string requestName)
    {
        if (_migrationLock.ActiveRunId is null) return;
        if (requestName.StartsWith("Retrieve", StringComparison.OrdinalIgnoreCase) || LockFreeMessages.Contains(requestName)) return;
        _migrationLock.Demand();
    }

    private Guid? _organizationId;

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
    /// Web API, final review I2): the stored partition of the row, or null for a standard table, a missing row or a row stored without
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
    private async Task<Response> RunAsync(Request request, ModelRequestChain? chain, CancellationToken ct)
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
    private void ValidateBulkSingle(Request single)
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
    private async Task<Response> ReadMetadataAsync(Request request, CancellationToken ct)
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
    private Task<Caller> CallerAsync(DbConnection conn, CancellationToken ct) => callerResolver.ResolveAsync(conn, ct);

    private async Task<Guid> OrganizationIdAsync(DbConnection conn, CancellationToken ct)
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
