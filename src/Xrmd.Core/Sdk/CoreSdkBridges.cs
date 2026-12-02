using System.Runtime.CompilerServices;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Abstractions.Storage;
using AccessRights = Microsoft.Crm.Sdk.Messages.AccessRights;
using Xrmd.Audit;
using Xrmd.Files;
using Xrmd.Metadata;
using Xrmd.Metadata.Computed;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Model.Security;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Async;
using Xrmd.Security;
using Xrmd.Security.Sdk;

namespace Xrmd.Core;

/// <summary>
/// S.2e3b (plan Decision 5): the only place where the CRUD bodies on the model reach the SDK-typed helpers owned by later steps
/// (Files and Audit; the Security ones went with S.2e3c2a, the rollup one with S.2e4a, the duplicate ones with S.2e4b, the mail ones
/// with S.2e4c1, the elastic ones with S.2e4d1, their helpers on the model). Each row bridge first runs the helper's own guard,
/// copied from the helper (the comment names it): when the guard says the helper does nothing, nothing is converted and nothing is
/// counted.
/// Otherwise it counts one crossing in <see cref="Crossings"/>, writes the row out through a mirror of the call, runs the helper
/// on the SDK twin and reads the twin back into the same <see cref="Record"/>, so the helper's changes land in place, in the order
/// the helper made them. The metadata a helper takes is the cached SDK view of the table (<see cref="SdkMetadataView.SdkView(TableDefinition)"/>,
/// no conversion). Transitional: each bridge goes when its helper moves to the model.
/// </summary>
internal static class CoreSdkBridges
{
    private static long _crossings;

    /// <summary>
    /// Test seam: the number of bridge calls since the process started whose helper applied, so a row (or a reference of it) was
    /// converted to the SDK and back. A bridge whose guard says the helper does nothing is not counted, and neither is a call that
    /// only passes the cached SDK view of a table or a reference built from a table name and an id (<see cref="IsAuditedAsync"/>, <see cref="AuditedColumns"/>,
    /// <see cref="DeleteRecordFilesAsync"/>,
    /// <see cref="PendingFileCommit"/>, <see cref="WriteRelationshipAuditAsync"/>;
    /// S.2e3c1 Task 3: the access, share and record team bridges, which pass references built from a table name and an id, the cached
    /// SDK view of a table, access masks cast to the SDK enum, and the request's own SDK twin; Task 4:
    /// <see cref="WriteRolePrivilegesAuditAsync"/>, which converts privilege values and a reference built from a table name and an id, <see cref="Paging"/>, and <see cref="EntityChanges"/>, which builds an answer; Task 5:
    /// <see cref="NestedResponse"/>, which reads in an answer; the queue item bridges are gone, their helpers run on the model).
    /// </summary>
    internal static long Crossings => Interlocked.Read(ref _crossings);

    private static readonly AsyncLocal<StrongBox<long>?> Scope = new();

    /// <summary>
    /// Test seam: counts the crossings of this asynchronous flow (the calls awaited under it) from now until disposed, so that a test
    /// is not disturbed by the crossings of tests running in parallel, which <see cref="Crossings"/> also counts.
    /// </summary>
    internal static CrossingCount CountCrossings() => new();

    /// <summary>The crossings of one asynchronous flow (<see cref="CountCrossings"/>).</summary>
    internal sealed class CrossingCount : IDisposable
    {
        private readonly StrongBox<long>? _previous = Scope.Value;
        private readonly StrongBox<long> _box = new();

        internal CrossingCount() => Scope.Value = _box;

        /// <summary>The crossings counted so far.</summary>
        public long Value => Interlocked.Read(ref _box.Value);

        public void Dispose() => Scope.Value = _previous;
    }

    private static void Count()
    {
        Interlocked.Increment(ref _crossings);
        if (Scope.Value is { } box) Interlocked.Increment(ref box.Value);
    }

    /// <summary>
    /// The <c>Query</c> of a model RetrieveMultiple that is not a model query definition: an SDK query the mirror keeps as its own twin
    /// (a <c>QueryBase</c> subclass it does not twin) is read or refused by <see cref="CoreOperations.ReadQuery(Microsoft.Xrm.Sdk.Query.QueryBase)"/>
    /// as today; anything else, a missing value included, is today's 400 for a parameter that is missing or not a <c>QueryBase</c>.
    /// </summary>
    public static Xrmd.Query.Model.QueryModel ReadQuery(object? query, string? requestName) =>
        query is Microsoft.Xrm.Sdk.Query.QueryBase sdk
            ? CoreOperations.ReadQuery(sdk)
            : throw Errors.XrmdFaultException.InvalidArgument($"Required parameter 'Query' of request '{requestName}' is missing or not a QueryBase.");

    /// <summary>
    /// The <c>asyncoperation.data</c> of a BulkDetectDuplicates job (S.2e4b, Decision 5): when the request's chain mirror holds the SDK
    /// twin of <paramref name="query"/> (an SDK caller's own <c>QueryBase</c>), that twin written by
    /// <see cref="AsyncContextSerializer.SerializeQuery(Microsoft.Xrm.Sdk.Query.QueryBase)"/>, exactly today's call on the caller's object,
    /// so a query the model writer cannot carry is still written by the SDK serializer fallback, byte for byte; otherwise (a model
    /// caller) the model query through <see cref="AsyncContextSerializer.SerializeQuery(Xrmd.Model.Query.QueryDefinition)"/>. It passes
    /// the request's own twin, so it is not counted in <see cref="Crossings"/>; S.2i removes it with the SDK serializer fallback.
    /// </summary>
    /// <exception cref="System.Runtime.Serialization.SerializationException">As the serializer.</exception>
    public static string JobQueryData(Xrmd.Model.Messages.Request request, Xrmd.Model.Query.QueryDefinition query)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(query);
        return SdkMirror.For(request) is { } mirror && mirror.TryGetSdk(query, out var twin) && twin is Microsoft.Xrm.Sdk.Query.QueryBase sdk
            ? AsyncContextSerializer.SerializeQuery(sdk)
            : AsyncContextSerializer.SerializeQuery(query);
    }

    // ---- the crossing --------------------------------------------------------------------------------------------------

    /// <summary>Counts a crossing, writes <paramref name="row"/> out, runs <paramref name="helper"/> on its twin and reads it back.</summary>
    private static async Task<T> CrossAsync<T>(Record row, Func<Entity, Task<T>> helper)
    {
        Count();
        var mirror = new SdkMirror();
        var entity = (Entity)mirror.Out(row)!;
        try
        {
            return await helper(entity);
        }
        finally
        {
            mirror.In(entity);
        }
    }

    private static Task CrossAsync(Record row, Func<Entity, Task> helper) => CrossAsync(row, async entity =>
    {
        await helper(entity);
        return 0;
    });

    // ---- Files (ruling F4), duplicates (plan 2.15) --------------------------------------------------------------------------

    /// <summary>
    /// <see cref="FileColumnService.ApplyImagesAsync"/>. Guard (the helper's own): the row writes an image column.
    /// </summary>
    public static Task ApplyImagesAsync(FileColumnService files, DataSession s, TableDefinition table,
        IReadOnlyDictionary<string, ColumnDefinition> columns, Guid id, Record row, bool isCreate, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!row.Attributes.Keys.Any(name => columns.GetValueOrDefault(name) is ImageColumn)) return Task.CompletedTask;
        return CrossAsync(row, e => files.ApplyImagesAsync(s, table.SdkView(), id, e, isCreate, ct));
    }

    /// <summary>
    /// <see cref="FileColumnService.ApplyOnUpdateAsync"/>. Guard (the helper's own): a commit, or a file column set to null.
    /// </summary>
    public static Task ApplyFilesOnUpdateAsync(FileColumnService files, DataSession s, TableDefinition table,
        IReadOnlyDictionary<string, ColumnDefinition> columns, Guid id, Record row, FileCommitGrant? commit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (commit is null && !row.Attributes.Any(kv => kv.Value is null && columns.GetValueOrDefault(kv.Key) is FileColumn))
            return Task.CompletedTask;
        return CrossAsync(row, e => files.ApplyOnUpdateAsync(s, table.SdkView(), id, e, commit, ct));
    }

    /// <summary>
    /// <see cref="FileColumnService.DeleteRecordFilesAsync"/> (ruling F8: the files of a deleted record; the cached view of the table
    /// only, nothing converted, not counted). Guard (the helper's own): a table with a file or image column, or a permanent target
    /// (a note's body), that has an object type code.
    /// </summary>
    public static Task DeleteRecordFilesAsync(FileColumnService files, DataSession s, TableDefinition table, Guid id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(table);
        if (!((table.Attributes ?? []).Any(FileColumns.IsFileOrImage) || FileColumns.IsPermanentTarget(table.LogicalName))
            || table.ObjectTypeCode is null) return Task.CompletedTask;
        return files.DeleteRecordFilesAsync(s, table.SdkView(), id, ct);
    }

    // ---- after the write: match codes (plan 2.15), queues (plan 4.1a), audit (plan 13) -----------------------------------------

    /// <summary>
    /// <see cref="FileColumnService.PendingCommit"/>, keyed by the table and id of <paramref name="target"/> only (the helper reads nothing
    /// else): the commit of a file the Update writes, if any.
    /// </summary>
    public static FileCommitGrant? PendingFileCommit(FileColumnService files, DataSession s, Record target)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(target);
        return files.PendingCommit(s, new Entity(target.LogicalName, target.Id));
    }

    /// <summary>
    /// The answer of a request the core issued through the nested delegate (S.2e3c1 Task 5: the <c>queueitem</c> Create of
    /// AddToQueue), current: when the request's chain mirror holds the SDK twin of <paramref name="response"/> (an unread shell, or a
    /// response the pipeline answered after its steps), that twin is read in first, so its results are the ones the SDK response holds,
    /// as the SDK body read them; otherwise <paramref name="response"/> as it is. Not counted in <see cref="Crossings"/>: it converts an
    /// answer, no row of the core.
    /// </summary>
    public static Response NestedResponse(Request request, Response response)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);
        return SdkMirror.For(request) is { } mirror && mirror.TryGetSdk(response, out var twin) && twin is OrganizationResponse sdk
            ? mirror.In(sdk)!
            : response;
    }

    /// <summary><see cref="AuditWriter.IsAuditedAsync"/>: whether a write of <paramref name="table"/> is audited now (the cached view only).</summary>
    public static Task<bool> IsAuditedAsync(AuditWriter audit, DataSession s, TableDefinition table, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(audit);
        return audit.IsAuditedAsync(s, table.SdkView(), ct);
    }

    /// <summary><see cref="AuditPolicy.AuditedAttributes"/> by logical name (the cached view only).</summary>
    public static IEnumerable<string> AuditedColumns(TableDefinition table) =>
        AuditPolicy.AuditedAttributes(table.SdkView()).Select(a => a.LogicalName);

    /// <summary>
    /// The audit row of a write: <see cref="AuditWriter.AttributeChange"/> of the images (none before a Create), read on the model, and
    /// <see cref="AuditWriter.WriteAsync"/>. Guard (<see cref="AuditWriter.AttributeChange"/>'s own): an audited table and an image; the
    /// caller reads the images only when <see cref="IsAuditedAsync"/> says the write is audited. The images are what crosses: an audited
    /// table converts exactly its audit images.
    /// </summary>
    public static Task WriteAuditAsync(AuditWriter audit, DataSession s, Caller caller, int action, int operation, TableDefinition table, Guid id,
        Record? before, Record? after, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(table);
        var view = table.SdkView();
        if (!AuditPolicy.IsAudited(view) || (before is null && after is null)) return Task.CompletedTask;
        Count();
        return WriteAuditAsync(audit, s, caller, action, operation, view, id, before?.ToSdk(), after?.ToSdk(), ct);
    }

    private static async Task WriteAuditAsync(AuditWriter audit, DataSession s, Caller caller, int action, int operation, EntityMetadata view,
        Guid id, Entity? before, Entity? after, CancellationToken ct)
    {
        if (AuditWriter.AttributeChange(view, before, after) is { } change)
            await audit.WriteAsync(s, caller, action, operation, new EntityReference(view.LogicalName, id), change, ct);
    }

    // ---- associate (security relationships, relationship audit) -------------------------------------------------------------

    /// <summary>
    /// <see cref="AuditWriter.WriteAsync"/> of a relationship change on <paramref name="target"/>: the records that really changed
    /// (<paramref name="changed"/>, at least one; the caller writes nothing otherwise). The writer takes references built from a table
    /// name and an id, as the SDK body built them, so nothing is converted.
    /// </summary>
    public static Task WriteRelationshipAuditAsync(AuditWriter audit, DataSession s, Caller caller, int action, RecordReference target,
        string relationship, IReadOnlyList<RecordReference> changed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(changed);
        return audit.WriteAsync(s, caller, action, AuditOperations.Update, new EntityReference(target.LogicalName, target.Id),
            new RelationshipChange(relationship, changed.Select(e => new EntityReference(e.LogicalName, e.Id)).ToList()), ct);
    }

    // ---- sharing (S.2e3c1 Task 3: the audit writer until S.2f) --------------------------------------------------------------------

    /// <summary>
    /// The audit row of a share change on <paramref name="target"/> (<see cref="AuditWriter.WriteAsync"/> of a <see cref="ShareChange"/>):
    /// the writer takes references built from a table name and an id, as the SDK body built them (it reads nothing else of the
    /// target), so nothing is converted.
    /// </summary>
    public static Task WriteShareAuditAsync(AuditWriter audit, DataSession s, Caller caller, int action, RecordReference target,
        RecordReference principal, AccessMask old, AccessMask now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(audit);
        return audit.WriteAsync(s, caller, action, AuditOperations.Update, Reference(target),
            new ShareChange(Reference(principal), (AccessRights)(int)old, (AccessRights)(int)now), ct);
    }

    // ---- role privileges, change tracking (S.2e3c1 Task 4: the audit writer until S.2f; the change tracking answer and paging, which
    // have no model twin as parameter values) ------------------------------------------------------------------------------------------

    /// <summary>
    /// The audit row of a role privilege change on the role <paramref name="roleId"/> (<see cref="AuditWriter.WriteAsync"/> of a
    /// <see cref="RolePrivilegesChange"/>): the grants of <see cref="SecurityAdministration.RoleGrantsAsync"/> go back to the SDK privileges they were read from
    /// (no name, no record filter), and the role is a reference built from the table name and the id, as the SDK body built it.
    /// </summary>
    public static Task WriteRolePrivilegesAuditAsync(AuditWriter audit, DataSession s, Caller caller, int action, Guid roleId,
        IReadOnlyList<PrivilegeGrant> old, IReadOnlyList<PrivilegeGrant> now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(old);
        ArgumentNullException.ThrowIfNull(now);
        return audit.WriteAsync(s, caller, action, AuditOperations.Update, new EntityReference("role", roleId),
            new RolePrivilegesChange([.. old.Select(g => g.ToSdk())], [.. now.Select(g => g.ToSdk())]), ct);
    }

    /// <summary>
    /// The paging of a RetrieveEntityChanges <c>PageInfo</c> parameter: an SDK <c>PagingInfo</c> crosses the mirror as its own twin (it
    /// is a query part only inside a query), so it is read here as a model copy; null for a value of any other type, as the SDK body's
    /// <c>as PagingInfo</c>.
    /// </summary>
    public static Model.Query.QueryPaging? Paging(object? value) => value is Microsoft.Xrm.Sdk.Query.PagingInfo paging ? paging.ToModel() : null;

    /// <summary>
    /// The <c>EntityChanges</c> result of RetrieveEntityChanges for <paramref name="page"/>: the SDK <c>BusinessEntityChanges</c> (no model
    /// twin; the mirror carries it as its own twin, as the SDK body's answer was), the updates as <c>NewOrUpdatedItem</c>s of the
    /// records written out as plain copies (as the read answers are, ruling 8a), then the deletions as <c>RemovedOrDeletedItem</c>s of
    /// references built from the table name and the id. This builds the answer and runs no helper, so it is not counted in
    /// <see cref="Crossings"/>.
    /// </summary>
    public static object EntityChanges(ChangePage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        var changes = new BusinessEntityChangesCollection();
        foreach (var record in page.Updated) changes.Add(new NewOrUpdatedItem(ChangeType.NewOrUpdated, record.ToSdk()));
        foreach (var deleted in page.Deleted)
            changes.Add(new RemovedOrDeletedItem(ChangeType.RemoveOrDeleted, new EntityReference(deleted.LogicalName, deleted.Id)));
        return new BusinessEntityChanges
        {
            Changes = changes, DataToken = page.DataToken, MoreRecords = page.MoreRecords, PagingCookie = page.PagingCookie,
            GlobalMetadataVersion = page.GlobalMetadataVersion,
        };
    }

    /// <summary>A reference built from the table name and the id of <paramref name="reference"/>.</summary>
    private static EntityReference Reference(RecordReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return new EntityReference(reference.LogicalName, reference.Id);
    }
}
