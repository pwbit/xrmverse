using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Metadata;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Query;

namespace Xrmd.Core.ActivityRollup;

/// <summary>
/// One page of the activity rollup (X.19a, task 4): the <c>activitypointer</c> rows regarding the reached records, read as the caller
/// through <see cref="CoreOperations.RetrieveRecordsAsync"/>, ordered by <c>modifiedon</c> then <c>activityid</c>, both descending, with
/// the keyset condition and the order in the database. Every activity table and the pointer share one privilege set and no pointer column
/// can be field-secured (P0, AR-R01), so the secured pointer query returns exactly the activities the caller may read.
/// </summary>
/// <remarks>
/// The regarding filter is an <c>or</c> of <c>(regardingobjecttypecode eq T and regardingobjectid in ids)</c> per table, the ids batched at
/// <see cref="RollupTraversal.Batch"/>; the type is matched too because two tables may share an id. The keyset condition after the last
/// row (m, a) is <c>modifiedon lt m or (modifiedon eq m and activityid lt a)</c>, so rows with an equal time are cut by the id and never
/// repeated or skipped (review focus 2). The query asks one row more than the page to know whether another page follows.
/// </remarks>
internal static class RollupActivityQuery
{
    /// <summary>The pointer columns a page carries (the response fields of the action).</summary>
    internal static readonly string[] Columns =
    [
        ActivitySchema.ActivityId, ActivitySchema.ActivityTypeCode, ActivitySchema.Subject, "description", "modifiedon", "statecode",
        "statuscode", "ownerid", ActivitySchema.RegardingObjectId,
    ];

    /// <summary>The filters of a page.</summary>
    /// <param name="Regarding">The regarding records by table logical name (the root included); empty lists and empty input give no rows.</param>
    /// <param name="ActivityTypes">The activity tables to keep; empty keeps every type.</param>
    /// <param name="ModifiedFrom">Inclusive lower bound.</param>
    /// <param name="ModifiedTo">Exclusive upper bound.</param>
    /// <param name="After">The last row of the previous page.</param>
    /// <param name="PageSize">The rows of a page.</param>
    internal sealed record Page(IReadOnlyDictionary<string, IReadOnlyCollection<Guid>> Regarding, IReadOnlyList<string> ActivityTypes,
        DateTimeOffset? ModifiedFrom, DateTimeOffset? ModifiedTo, RollupPosition? After, int PageSize);

    /// <summary>The query of <paramref name="page"/>, or null when no record can be regarded (no row).</summary>
    internal static RecordQuery? Build(Page page)
    {
        var regarding = new QueryFilter { Logic = FilterLogic.Or };
        foreach (var (table, ids) in page.Regarding.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            foreach (var batch in ids.Chunk(RollupTraversal.Batch))
            {
                regarding.Filters.Add(new QueryFilter
                {
                    Logic = FilterLogic.And,
                    Conditions =
                    [
                        Condition(ActivitySchema.RegardingTypeCode, FilterOperator.Equal, table),
                        new QueryCondition { AttributeName = ActivitySchema.RegardingObjectId, Operator = FilterOperator.In, Values = [.. batch.Cast<object?>()] },
                    ],
                });
            }
        }
        if (regarding.Filters.Count == 0) return null;

        var criteria = new QueryFilter { Logic = FilterLogic.And, Filters = [regarding] };
        // X.19a final review m6: the keyset needs modifiedon (PositionOf); a row without one is left out rather than failing the page.
        criteria.Conditions.Add(new QueryCondition { AttributeName = "modifiedon", Operator = FilterOperator.NotNull });
        if (page.ActivityTypes.Count > 0)
            criteria.Conditions.Add(new QueryCondition
            {
                AttributeName = ActivitySchema.ActivityTypeCode, Operator = FilterOperator.In, Values = [.. page.ActivityTypes.Cast<object?>()],
            });
        if (page.ModifiedFrom is { } from) criteria.Conditions.Add(Condition("modifiedon", FilterOperator.GreaterEqual, from.UtcDateTime));
        if (page.ModifiedTo is { } to) criteria.Conditions.Add(Condition("modifiedon", FilterOperator.LessThan, to.UtcDateTime));
        if (page.After is { } after)
            criteria.Filters.Add(new QueryFilter
            {
                Logic = FilterLogic.Or,
                Conditions = [Condition("modifiedon", FilterOperator.LessThan, after.ModifiedOn)],
                Filters =
                [
                    new QueryFilter
                    {
                        Logic = FilterLogic.And,
                        Conditions =
                        [
                            Condition("modifiedon", FilterOperator.Equal, after.ModifiedOn),
                            Condition(ActivitySchema.ActivityId, FilterOperator.LessThan, after.ActivityId),
                        ],
                    },
                ],
            });

        return new RecordQuery
        {
            EntityName = ActivitySchema.Pointer,
            Columns = new ColumnSelection { Columns = [.. Columns] },
            Criteria = criteria,
            Orders =
            [
                new QueryOrder { AttributeName = "modifiedon", Direction = SortDirection.Descending },
                new QueryOrder { AttributeName = ActivitySchema.ActivityId, Direction = SortDirection.Descending },
            ],
            TopCount = page.PageSize + 1,
        };
    }

    /// <summary>Reads <paramref name="page"/> as <paramref name="caller"/>: at most <see cref="Page.PageSize"/> rows, and whether more follow.</summary>
    internal static async Task<(IReadOnlyList<Record> Rows, bool HasMore)> ReadAsync(CoreOperations core, DataSession s, Caller caller,
        Page page, CancellationToken ct)
    {
        if (Build(page) is not { } query) return ([], false);
        var rows = (await core.RetrieveRecordsAsync(s, caller, QueryExpressionReader.Read(query), ct)).Records;
        return rows.Count > page.PageSize ? ([.. rows.Take(page.PageSize)], true) : ([.. rows], false);
    }

    /// <summary>The keyset position of <paramref name="row"/> (its <c>modifiedon</c> in UTC and its id).</summary>
    internal static RollupPosition PositionOf(Record row)
    {
        var on = row.Attributes.TryGetValue("modifiedon", out var value) && value is DateTime t
            ? t
            : throw new InvalidOperationException($"The activity {row.Id} has no modifiedon.");
        return new RollupPosition(on.Kind switch
        {
            DateTimeKind.Utc => on,
            DateTimeKind.Local => on.ToUniversalTime(),
            _ => DateTime.SpecifyKind(on, DateTimeKind.Utc), // the stored value is UTC
        }, row.Id);
    }

    private static QueryCondition Condition(string column, FilterOperator op, object value) =>
        new() { AttributeName = column, Operator = op, Values = [value] };
}
