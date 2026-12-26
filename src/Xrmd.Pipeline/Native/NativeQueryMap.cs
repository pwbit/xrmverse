using Xrmd.Core.Errors;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Plugins;
using Xrmd.Query;
using ApiQuery = Xrmd.Plugins.Query;

namespace Xrmd.Pipeline.Native;

/// <summary>
/// The typed query of a native plug-in as the model's <see cref="RecordQuery"/> (S.4b, Decision 10). The condition values and the
/// shape are checked here: a null part, a filter or a join that appears twice or contains itself, and nesting deeper than the core
/// reads (<see cref="QueryLimits"/>, with the core's texts) are refused before the core sees the query. The core validates the rest
/// (the number of values of a comparison, <c>Top</c> with paging, unknown columns) with its own answers.
/// </summary>
internal static class NativeQueryMap
{
    /// <summary>The model query of <paramref name="query"/>.</summary>
    /// <exception cref="RecordServiceException">A condition holds a value a query cannot compare, or the query has a null part, a
    /// filter or a join in more than one place or in itself, or nesting deeper than the core reads
    /// (<see cref="ErrorCodes.InvalidArgument"/>).</exception>
    public static RecordQuery ToModel(ApiQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var walk = new Walk();
        return new RecordQuery
        {
            EntityName = query.TableName,
            Columns = new ColumnSelection
            {
                AllColumns = query.Columns is null, Columns = query.Columns is null ? [] : Names(query.Columns, "The columns of the query"),
            },
            Criteria = walk.Map(query.Filter, depth: 1),
            Orders = query.Sorts.Select(ToModel).ToList(),
            Links = query.Joins.Select(j => walk.Map(j, query.TableName, depth: 1)).ToList(),
            Distinct = query.Distinct,
            TopCount = query.Top,
            Paging = query.PageSize is { } size
                ? new QueryPaging { Count = size, PageNumber = query.Page, PagingCookie = query.PagingCookie }
                : null,
        };
    }

    /// <summary>
    /// One mapping: the filters and joins met so far and the ones being mapped, by reference, so that a part met twice is refused
    /// before it is mapped again.
    /// </summary>
    private sealed class Walk
    {
        private readonly HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<object> _open = new(ReferenceEqualityComparer.Instance);

        /// <param name="depth">1 for the top filter of the query or of a join.</param>
        public QueryFilter Map(Filter? filter, int depth)
        {
            if (filter is null) throw Refusal("A filter of the query holds a null nested filter.");
            Enter(filter, "filter");
            if (depth > QueryLimits.MaxFilterDepth)
                throw Refusal($"Filters are nested more than {QueryLimits.MaxFilterDepth} levels deep.");
            var mapped = new QueryFilter
            {
                Logic = filter.Mode == FilterMode.Any ? FilterLogic.Or : FilterLogic.And,
                Conditions = filter.Conditions.Select(ToModel).ToList(),
                Filters = filter.Filters.Select(f => Map(f, depth + 1)).ToList(),
            };
            _open.Remove(filter);
            return mapped;
        }

        /// <param name="depth">1 for a join of the query.</param>
        public QueryLink Map(Join? join, string fromTable, int depth)
        {
            if (join is null) throw Refusal("The query holds a null join.");
            Enter(join, "join");
            if (depth > QueryLimits.MaxLinkDepth)
                throw Refusal($"Link-entities are nested more than {QueryLimits.MaxLinkDepth} levels deep.");
            var mapped = new QueryLink
            {
                FromEntityName = fromTable,
                FromAttributeName = join.FromColumn,
                ToEntityName = join.TableName,
                ToAttributeName = join.ToColumn,
                Join = join.Mode == JoinMode.Outer ? JoinKind.LeftOuter : JoinKind.Inner,
                Alias = join.Alias ?? join.TableName,
                Columns = new ColumnSelection { AllColumns = false, Columns = Names(join.Columns, $"The columns of the join to '{join.TableName}'") },
                Criteria = Map(join.Filter, depth: 1),
                Links = join.Joins.Select(j => Map(j, join.TableName, depth + 1)).ToList(),
            };
            _open.Remove(join);
            return mapped;
        }

        private void Enter(object part, string kind)
        {
            if (_open.Contains(part)) throw Refusal($"A {kind} of the query contains itself.");
            if (!_seen.Add(part)) throw Refusal($"A {kind} appears more than once in the query.");
            _open.Add(part);
        }
    }

    private static List<string> Names(List<string> names, string what) =>
        names.Contains(null!) ? throw Refusal(what + " hold a null name.") : names.ToList();

    private static QueryOrder ToModel(Sort? sort)
    {
        if (sort is null) throw Refusal("The query holds a null sort.");
        if (sort.Column is null) throw Refusal("A sort of the query has no column.");
        return new QueryOrder
        {
            AttributeName = sort.Column, Direction = sort.Descending ? SortDirection.Descending : SortDirection.Ascending,
        };
    }

    private static QueryCondition ToModel(Condition? condition)
    {
        if (condition is null) throw Refusal("A filter of the query holds a null condition.");
        if (condition.Column is null) throw Refusal("A condition of the query has no column.");
        if (condition.Values is null) throw Refusal($"The condition on '{condition.Column}' has no list of values.");
        return new QueryCondition
        {
            AttributeName = condition.Column,
            Operator = ToModel(condition.Comparison),
            Values = condition.Values.Select(v => ToModel(v, condition.Column)).ToList(),
        };
    }

    private static RecordServiceException Refusal(string message) => new(ErrorCodes.InvalidArgument, message);

    private static FilterOperator ToModel(Comparison comparison) => comparison switch
    {
        Comparison.Equal => FilterOperator.Equal,
        Comparison.NotEqual => FilterOperator.NotEqual,
        Comparison.GreaterThan => FilterOperator.GreaterThan,
        Comparison.GreaterOrEqual => FilterOperator.GreaterEqual,
        Comparison.LessThan => FilterOperator.LessThan,
        Comparison.LessOrEqual => FilterOperator.LessEqual,
        Comparison.Like => FilterOperator.Like,
        Comparison.NotLike => FilterOperator.NotLike,
        Comparison.BeginsWith => FilterOperator.BeginsWith,
        Comparison.EndsWith => FilterOperator.EndsWith,
        Comparison.In => FilterOperator.In,
        Comparison.NotIn => FilterOperator.NotIn,
        Comparison.Between => FilterOperator.Between,
        Comparison.Null => FilterOperator.Null,
        Comparison.NotNull => FilterOperator.NotNull,
        _ => throw Refusal($"The comparison {(int)comparison} is not a comparison of a query."),
    };

    /// <summary>A condition value as the model compares it; a null stays null, for the core to answer.</summary>
    private static object? ToModel(object? value, string column) => value switch
    {
        null or string or bool or int or long or double or decimal or Guid or DateTime => value,
        Choice choice => choice.Value,
        Money money => money.Value,
        RecordRef reference => reference.Id,
        _ => throw Refusal(
            $"The condition on '{column}' has a value of type {value.GetType().FullName}, which a query cannot compare."),
    };
}
