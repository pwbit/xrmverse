using System.Runtime.CompilerServices;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xrmd.Abstractions.Sdk;
using Xrmd.Model.Messages;
using Xrmd.Pipeline.Async;

namespace Xrmd.Core;

/// <summary>
/// S.2e3b (plan Decision 5): the members through which the core on the model reaches SDK values that have no model twin yet: the
/// query, nested-response and change tracking members. The row bridges went as their helpers moved to the model (the Security ones
/// with S.2e3c2a, the rollup one with S.2e4a, the duplicate ones with S.2e4b, the mail ones with S.2e4c1, the elastic ones with
/// S.2e4d1, the audit ones with S.2f1, the file ones, the last, with S.2f3, and with them the crossing that wrote a row out to an SDK
/// twin and read it back). Transitional: S.2f5 removes what is left.
/// </summary>
internal static class CoreSdkBridges
{
    private static readonly AsyncLocal<StrongBox<long>?> Scope = new();

    /// <summary>
    /// Test seam: counts the crossings of this asynchronous flow (the calls awaited under it) from now until disposed, the seam the
    /// "crosses no bridge" assertions of other tests use. Since S.2f3 no member converts a row any more, so nothing counts and a count
    /// is always 0; S.2f5 removes the seam with the class, or rules on it.
    /// </summary>
    internal static CrossingCount CountCrossings() => new();

    /// <summary>The crossings of one asynchronous flow (<see cref="CountCrossings"/>): always 0 since S.2f3.</summary>
    internal sealed class CrossingCount : IDisposable
    {
        private readonly StrongBox<long>? _previous = Scope.Value;
        private readonly StrongBox<long> _box = new();

        internal CrossingCount() => Scope.Value = _box;

        /// <summary>The crossings counted so far.</summary>
        public long Value => Interlocked.Read(ref _box.Value);

        public void Dispose() => Scope.Value = _previous;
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
    /// the request's own twin, so it is not counted in <see cref="CountCrossings"/>; S.2i removes it with the SDK serializer fallback.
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

    /// <summary>
    /// The answer of a request the core issued through the nested delegate (S.2e3c1 Task 5: the <c>queueitem</c> Create of
    /// AddToQueue), current: when the request's chain mirror holds the SDK twin of <paramref name="response"/> (an unread shell, or a
    /// response the pipeline answered after its steps), that twin is read in first, so its results are the ones the SDK response holds,
    /// as the SDK body read them; otherwise <paramref name="response"/> as it is. Not counted in <see cref="CountCrossings"/>: it converts an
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

    // ---- change tracking (S.2e3c1 Task 4: the change tracking answer and paging, which have no model twin as parameter values) --------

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
    /// <see cref="CountCrossings"/>.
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
}
