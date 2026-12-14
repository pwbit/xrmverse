using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Query;

namespace Xrmd.Core.ActivityRollup;

/// <summary>
/// What <see cref="RollupTraversal.WalkAsync"/> reached (plan X.19a): the related records by table logical name, in the order they were
/// first reached (the root is not among them), their number, and whether <c>maxRelatedRecords</c> stopped the walk.
/// </summary>
public sealed record TraversalResult(IReadOnlyDictionary<string, IReadOnlyCollection<Guid>> RecordsByTable, int RelatedRecords, bool LimitReached);

/// <summary>
/// The secured relationship walk of the activity rollup (plan X.19a, task 3). Every step is a query through
/// <see cref="CoreOperations.RetrieveRecordsAsync"/> as the caller, so a record the caller cannot read is not reached, and nothing
/// behind it is (review focus 3: rollup follows records, not activity shares). A table the caller holds no read privilege on is
/// reached the same way: empty, no fault, no count.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><see cref="ResolvedEdge"/> <c>ToMany</c>: the rows of the target table whose lookup is in the current ids; a polymorphic lookup
/// (Customer) keeps only the rows that point to the edge's own table, so each target is its own relationship (review focus 4).</item>
/// <item><c>ToOne</c>: the lookup values of the current ids (null skipped, other target tables skipped), then the readable target rows.</item>
/// <item>Ids in an <c>in</c> condition are batched at <see cref="Batch"/>; each query reads every page, ordered by primary key, so the
/// walk is deterministic.</item>
/// <item>One visited set of (table, id) is shared by every path: a record reached twice is counted and listed once (review focus 1).
/// The root is visited, never related. Each path also keeps its own set, which stops a cycle; a path sharing a prefix with another one
/// still walks on from the records the other one reached.</item>
/// <item>When adding a newly reached record would exceed <c>maxRelatedRecords</c>, <see cref="TraversalResult.LimitReached"/> is set
/// and the walk stops on every path; the records already reached stay (review focus 5).</item>
/// </list>
/// The caller passes the paths to walk (Related: the paths of length 1); every path given is walked in full.
/// </remarks>
public static class RollupTraversal
{
    /// <summary>The most ids in one <c>in</c> condition.</summary>
    internal const int Batch = 500;

    private const int PageSize = 5000;

    /// <summary>Walks <paramref name="paths"/> from the root record as <paramref name="caller"/>.</summary>
    public static async Task<TraversalResult> WalkAsync(CoreOperations core, DataSession s, Caller caller, string rootTable, Guid rootId,
        IReadOnlyList<IReadOnlyList<ResolvedEdge>> paths, int maxRelatedRecords, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(core);
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentException.ThrowIfNullOrEmpty(rootTable);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRelatedRecords, 1);

        var root = (Table: rootTable.ToLowerInvariant(), Id: rootId);
        var visited = new HashSet<(string Table, Guid Id)> { root };
        var byTable = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        var related = 0;

        foreach (var path in paths)
        {
            var seenOnPath = new HashSet<(string Table, Guid Id)> { root };
            IReadOnlyList<Guid> frontier = [rootId];
            foreach (var edge in path)
            {
                if (frontier.Count == 0) break;
                var next = new List<Guid>();
                foreach (var id in await StepAsync(core, s, caller, edge, frontier, ct))
                {
                    var key = (edge.ToTable, id);
                    if (!seenOnPath.Add(key)) continue; // a cycle on this path
                    if (!visited.Contains(key))
                    {
                        if (related == maxRelatedRecords)
                            return Result(byTable, related, limitReached: true);
                        visited.Add(key);
                        related++;
                        if (!byTable.TryGetValue(edge.ToTable, out var ids)) byTable[edge.ToTable] = ids = [];
                        ids.Add(id);
                    }
                    next.Add(id);
                }
                frontier = next;
            }
        }
        return Result(byTable, related, limitReached: false);
    }

    private static TraversalResult Result(Dictionary<string, List<Guid>> byTable, int related, bool limitReached) =>
        new(byTable.ToDictionary(p => p.Key, p => (IReadOnlyCollection<Guid>)p.Value.AsReadOnly(), StringComparer.Ordinal), related, limitReached);

    /// <summary>The readable records of <see cref="ResolvedEdge.ToTable"/> one edge away from <paramref name="from"/>, distinct, in query order.</summary>
    private static async Task<IReadOnlyList<Guid>> StepAsync(CoreOperations core, DataSession s, Caller caller, ResolvedEdge edge,
        IReadOnlyList<Guid> from, CancellationToken ct)
    {
        var fromKey = SystemAttributes.PrimaryIdName(core.TableOf(edge.FromTable));
        var toKey = SystemAttributes.PrimaryIdName(core.TableOf(edge.ToTable));
        // ResolvedEdge carries no direction: a ToMany edge leaves FromTable by its key, a ToOne edge by a lookup (never the key).
        if (edge.FromColumn == fromKey)
        {
            // ToMany: the target rows whose lookup points to one of the current records of FromTable.
            var rows = await ReadAsync(core, s, caller, edge.ToTable, toKey, match: edge.ToColumn, read: edge.ToColumn, from, ct);
            return Distinct(rows.Where(r => PointsTo(r, edge.ToColumn, edge.FromTable)).Select(r => r.Id));
        }

        // ToOne: the lookup values of the current records, then the readable targets.
        var sources = await ReadAsync(core, s, caller, edge.FromTable, fromKey, match: fromKey, read: edge.FromColumn, from, ct);
        var targets = Distinct(sources.Select(r => r.Attributes.TryGetValue(edge.FromColumn, out var v) ? v : null)
            .OfType<RecordReference>().Where(r => r.LogicalName == edge.ToTable).Select(r => r.Id));
        if (targets.Count == 0) return [];
        return Distinct((await ReadAsync(core, s, caller, edge.ToTable, toKey, match: edge.ToColumn, read: toKey, targets, ct)).Select(r => r.Id));
    }

    private static bool PointsTo(Record row, string lookup, string table) =>
        row.Attributes.TryGetValue(lookup, out var value) && value is RecordReference reference && reference.LogicalName == table;

    private static List<Guid> Distinct(IEnumerable<Guid> ids) => ids.Distinct().ToList();

    /// <summary>
    /// The rows of <paramref name="table"/> whose <paramref name="match"/> is in <paramref name="ids"/>, as the caller reads them, with
    /// the key and <paramref name="read"/> only; every page of every batch, ordered by key. No read privilege on the table: no rows.
    /// </summary>
    private static async Task<List<Record>> ReadAsync(CoreOperations core, DataSession s, Caller caller, string table, string key,
        string match, string read, IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var rows = new List<Record>();
        foreach (var batch in ids.Chunk(Batch))
        {
            string? cookie = null;
            for (var page = 1; ; page++)
            {
                var query = new RecordQuery
                {
                    EntityName = table,
                    Columns = new ColumnSelection { Columns = key == read ? [key] : [key, read] },
                    Criteria = new QueryFilter
                    {
                        Conditions = [new QueryCondition { AttributeName = match, Operator = FilterOperator.In, Values = [.. batch.Cast<object?>()] }],
                    },
                    Orders = [new QueryOrder { AttributeName = key, Direction = SortDirection.Ascending }],
                    Paging = new QueryPaging { Count = PageSize, PageNumber = page, PagingCookie = cookie },
                };
                RecordCollection result;
                try
                {
                    result = await core.RetrieveRecordsAsync(s, caller, QueryExpressionReader.Read(query), ct);
                }
                catch (XrmdFaultException ex) when (ex.ErrorCode == ErrorCodes.PrivilegeDenied)
                {
                    return []; // no read privilege on the table: nothing of it is reachable
                }
                rows.AddRange(result.Records);
                if (!result.MoreRecords) break;
                cookie = result.PagingCookie;
            }
        }
        return rows;
    }
}
