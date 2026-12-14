using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Query;
using Xrmd.Query.FetchXml;

namespace Xrmd.Core.ActivityRollup;

/// <summary>X.19b task 1: the orders of a rollup page, each by one column then <c>activityid</c> in the same direction.</summary>
internal enum RollupOrder
{
    /// <summary><c>modifiedon desc</c> (the default).</summary>
    ModifiedOnDescending,

    /// <summary><c>modifiedon asc</c>.</summary>
    ModifiedOnAscending,

    /// <summary><c>scheduledend asc</c>: rows without <c>scheduledend</c> are left out.</summary>
    ScheduledEndAscending,
}

/// <summary>X.19b task 2: the groups of a rollup count.</summary>
internal enum RollupGroupBy
{
    /// <summary>No group: one total.</summary>
    None,

    /// <summary>By <c>activitytypecode</c> (<c>type</c>).</summary>
    Type,

    /// <summary>By <c>activitytypecode</c> then <c>statuscode</c> (<c>typeAndReason</c>).</summary>
    TypeAndReason,
}

/// <summary>X.19b task 2: one count of a request: its key, its own filter (null: the scope only) and its groups.</summary>
internal sealed record RollupCount(string Key, QueryFilter? Filter, RollupGroupBy GroupBy);

/// <summary>X.19b task 2: one group of a count; <see cref="StatusCode"/> and <see cref="StatusCodeLabel"/> only by type and reason.</summary>
internal sealed record RollupCountGroup(string? ActivityTypeCode, int? StatusCode, string? StatusCodeLabel, int Count);

/// <summary>
/// One page of the activity rollup (X.19a, task 4): the <c>activitypointer</c> rows regarding the reached records, read as the caller
/// through <see cref="CoreOperations.RetrieveRecordsAsync"/>, ordered by <c>modifiedon</c> then <c>activityid</c>, both descending, with
/// the keyset condition and the order in the database (X.19b task 1: or by one of the other <see cref="RollupOrder"/>s, ANDed with the
/// request's <see cref="Page.Filter"/>). Every activity table and the pointer share one privilege set and no pointer column
/// can be field-secured (P0, AR-R01), so the secured pointer query returns exactly the activities the caller may read.
/// </summary>
/// <remarks>
/// The regarding filter is an <c>or</c> of <c>(regardingobjecttypecode eq T and regardingobjectid in ids)</c> per table, the ids batched at
/// <see cref="RollupTraversal.Batch"/>; the type is matched too because two tables may share an id. The keyset condition after the last
/// row (m, a) is <c>modifiedon lt m or (modifiedon eq m and activityid lt a)</c> (<c>gt</c> for an ascending order, on its column), so rows with an equal time are cut by the id and never
/// repeated or skipped (review focus 2). The query asks one row more than the page to know whether another page follows.
/// </remarks>
internal static class RollupActivityQuery
{
    /// <summary>The pointer columns a page carries (the response fields of the action).</summary>
    internal static readonly string[] Columns =
    [
        ActivitySchema.ActivityId, ActivitySchema.ActivityTypeCode, ActivitySchema.Subject, "description", "modifiedon", "statecode",
        "statuscode", "ownerid", ActivitySchema.RegardingObjectId, "scheduledend",
    ];

    /// <summary>The filters of a page.</summary>
    /// <param name="Regarding">The regarding records by table logical name (the root included); empty lists and empty input give no rows.</param>
    /// <param name="ActivityTypes">The activity tables to keep; empty keeps every type.</param>
    /// <param name="ModifiedFrom">Inclusive lower bound.</param>
    /// <param name="ModifiedTo">Exclusive upper bound.</param>
    /// <param name="After">The last row of the previous page.</param>
    /// <param name="PageSize">The rows of a page.</param>
    /// <param name="Order">The order (X.19b).</param>
    /// <param name="Filter">The request's filter (<see cref="RollupFilter"/>), ANDed with the others; null: none (X.19b).</param>
    internal sealed record Page(IReadOnlyDictionary<string, IReadOnlyCollection<Guid>> Regarding, IReadOnlyList<string> ActivityTypes,
        DateTimeOffset? ModifiedFrom, DateTimeOffset? ModifiedTo, RollupPosition? After, int PageSize,
        RollupOrder Order = RollupOrder.ModifiedOnDescending, QueryFilter? Filter = null);

    /// <summary>The column of <paramref name="order"/> and whether it descends.</summary>
    internal static (string Column, bool Descending) OrderOf(RollupOrder order) => order switch
    {
        RollupOrder.ModifiedOnDescending => ("modifiedon", true),
        RollupOrder.ModifiedOnAscending => ("modifiedon", false),
        RollupOrder.ScheduledEndAscending => ("scheduledend", false),
        _ => throw new ArgumentOutOfRangeException(nameof(order), order, null),
    };

    /// <summary>
    /// The rollup scope of <paramref name="page"/>, or null when no record can be regarded (no row): the regarding records, a
    /// <c>modifiedon</c>, the activity types and the dates. X.19b task 2: the page and the counts share it; the page's order, filter and
    /// keyset are not part of it.
    /// </summary>
    internal static QueryFilter? Scope(Page page)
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
        return criteria;
    }

    /// <summary>The query of <paramref name="page"/>, or null when no record can be regarded (no row).</summary>
    internal static RecordQuery? Build(Page page)
    {
        if (Scope(page) is not { } criteria) return null;
        var (column, descending) = OrderOf(page.Order);
        if (column != "modifiedon") criteria.Conditions.Add(new QueryCondition { AttributeName = column, Operator = FilterOperator.NotNull });
        // X.19b: the request's filter is one more AND term; the scope above and the keyset below stay whatever it says.
        if (page.Filter is { } filter) criteria.Filters.Add(filter);
        if (page.After is { } after)
        {
            var past = descending ? FilterOperator.LessThan : FilterOperator.GreaterThan;
            criteria.Filters.Add(new QueryFilter
            {
                Logic = FilterLogic.Or,
                Conditions = [Condition(column, past, after.OrderValue)],
                Filters =
                [
                    new QueryFilter
                    {
                        Logic = FilterLogic.And,
                        Conditions =
                        [
                            Condition(column, FilterOperator.Equal, after.OrderValue),
                            Condition(ActivitySchema.ActivityId, past, after.ActivityId),
                        ],
                    },
                ],
            });
        }

        return new RecordQuery
        {
            EntityName = ActivitySchema.Pointer,
            Columns = new ColumnSelection { Columns = [.. Columns] },
            Criteria = criteria,
            Orders =
            [
                new QueryOrder { AttributeName = column, Direction = descending ? SortDirection.Descending : SortDirection.Ascending },
                new QueryOrder { AttributeName = ActivitySchema.ActivityId, Direction = descending ? SortDirection.Descending : SortDirection.Ascending },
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

    /// <summary>The keyset position of <paramref name="row"/> in <paramref name="order"/> (its order column in UTC and its id).</summary>
    internal static RollupPosition PositionOf(Record row, RollupOrder order = RollupOrder.ModifiedOnDescending)
    {
        var column = OrderOf(order).Column;
        var on = row.Attributes.TryGetValue(column, out var value) && value is DateTime t
            ? t
            : throw new InvalidOperationException($"The activity {row.Id} has no {column}.");
        return new RollupPosition(on.Kind switch
        {
            DateTimeKind.Utc => on,
            DateTimeKind.Local => on.ToUniversalTime(),
            _ => DateTime.SpecifyKind(on, DateTimeKind.Utc), // the stored value is UTC
        }, row.Id);
    }

    /// <summary>
    /// X.19b task 2: <paramref name="count"/> over the scope of <paramref name="scope"/> (<see cref="Scope"/>: its regarding records, types
    /// and dates; its order, filter, keyset and page size do not apply), read as <paramref name="caller"/> through
    /// <see cref="CoreOperations.RetrieveRecordsAsync"/> as an aggregate FetchXML (<see cref="FetchXmlParser"/>) counting
    /// <c>activityid</c>, grouped as asked, with the scope ANDed with the count's filter as its criteria: the same secured predicate
    /// as the page, so it counts exactly the rows paging returns with the same filter. A total (<see cref="RollupGroupBy.None"/>) or the
    /// groups ordered by type then status reason (ordinal); the label of a status reason is the <c>statuscode</c> option of the
    /// activity's own table (<see cref="FormattedValues.ActivityStatus"/>), as on the rows.
    /// </summary>
    internal static async Task<(int? Total, IReadOnlyList<RollupCountGroup>? Groups)> CountAsync(CoreOperations core, DataSession s, Caller caller,
        Page scope, RollupCount count, Func<string, TableDefinition?> tables, int languageCode, CancellationToken ct)
    {
        if (Scope(scope) is not { } criteria) return count.GroupBy == RollupGroupBy.None ? (0, null) : (null, []);
        if (count.Filter is { } filter) criteria.Filters.Add(filter);
        var query = FetchXmlParser.Parse(
            $"""<fetch aggregate="true"><entity name="{ActivitySchema.Pointer}">""" +
            (count.GroupBy == RollupGroupBy.None ? "" : $"""<attribute name="{ActivitySchema.ActivityTypeCode}" groupby="true" alias="type"/>""") +
            (count.GroupBy == RollupGroupBy.TypeAndReason ? """<attribute name="statuscode" groupby="true" alias="reason"/>""" : "") +
            $"""<attribute name="{ActivitySchema.ActivityId}" aggregate="count" alias="n"/></entity></fetch>""");
        query.Root.Filter = QueryExpressionReader.Read(new RecordQuery { EntityName = ActivitySchema.Pointer, Criteria = criteria }).Root.Filter;
        var rows = (await core.RetrieveRecordsAsync(s, caller, query, ct)).Records;

        static object? Value(Record row, string alias) =>
            row.Attributes.TryGetValue(alias, out var value) ? value is AliasedColumnValue aliased ? aliased.Value : value : null;
        static int Number(object? value) => value is null ? 0 : Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
        if (count.GroupBy == RollupGroupBy.None) return (rows.Sum(r => Number(Value(r, "n"))), null);

        var groups = new List<RollupCountGroup>(rows.Count);
        foreach (var row in rows)
        {
            var type = Value(row, "type") as string;
            if (count.GroupBy == RollupGroupBy.Type)
            {
                groups.Add(new RollupCountGroup(type, null, null, Number(Value(row, "n"))));
                continue;
            }
            int? status = Value(row, "reason") switch { ChoiceValue choice => choice.Value, int number => number, _ => null };
            var label = status is { } code ? FormattedValues.ActivityStatus(code, type, tables, languageCode) : null;
            groups.Add(new RollupCountGroup(type, status, label, Number(Value(row, "n"))));
        }
        return (null, [.. groups.OrderBy(g => g.ActivityTypeCode, StringComparer.Ordinal).ThenBy(g => g.StatusCode)]);
    }

    private static QueryCondition Condition(string column, FilterOperator op, object value) =>
        new() { AttributeName = column, Operator = op, Values = [value] };
}
