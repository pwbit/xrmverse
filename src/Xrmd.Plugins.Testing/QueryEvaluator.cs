using System.Text;
using System.Text.RegularExpressions;

namespace Xrmd.Plugins.Testing;

/// <summary>
/// Runs a typed <see cref="Query"/> without joins over rows in memory (S.4c, Decision 4): the filter (nested, <c>All</c> or
/// <c>Any</c>), the fifteen comparisons, the sorts (nulls first when ascending), the columns, <c>Distinct</c>, <c>Top</c> and the
/// page. Values compare as the server maps them: a <see cref="Choice"/> as its number, a <see cref="Money"/> as its amount, a
/// <see cref="RecordRef"/> as its id, every number as a <see cref="decimal"/>, text ordinally ignoring case. A row that does not
/// carry a column holds null there. The rows carry their primary key <c>&lt;table&gt;id</c>. The query is checked first with the
/// server's codes and texts.
/// </summary>
internal sealed class QueryEvaluator
{
    private const int InvalidArgument = unchecked((int)0x80040203);

    /// <summary>The number of rows of a page when the query sets no page size: the server's default.</summary>
    private const int DefaultPageSize = 5000;

    /// <summary>The deepest nesting of filters the server reads; the top filter is level 1.</summary>
    private const int MaxFilterDepth = 32;

    private QueryEvaluator()
    {
    }

    /// <summary>Refuses a query the server refuses: a malformed part, a value a query cannot compare, a wrong number of values.</summary>
    /// <exception cref="RecordServiceException">The server's code and text.</exception>
    public static void Check(Query query)
    {
        if (query.Columns is { } columns && columns.Contains(null!)) throw Refusal("The columns of the query hold a null name.");
        var seen = new HashSet<Filter>(ReferenceEqualityComparer.Instance);
        var open = new HashSet<Filter>(ReferenceEqualityComparer.Instance);
        var conditions = new List<Condition>();
        CheckFilter(query.Filter, 1, seen, open, conditions);
        foreach (var sort in query.Sorts)
        {
            if (sort is null) throw Refusal("The query holds a null sort.");
            if (sort.Column is null) throw Refusal("A sort of the query has no column.");
        }

        // The number of values is the core's check, made once the query is read.
        foreach (var condition in conditions) CheckCount(condition);
    }

    /// <summary>The page of <paramref name="rows"/> that <paramref name="query"/> returns; the rows are not copied.</summary>
    public static RecordList Run(Query query, IReadOnlyList<Record> rows)
    {
        IEnumerable<Record> kept = rows.Where(row => Matches(row, query.Filter));
        if (query.Sorts.Count > 0)
        {
            IOrderedEnumerable<Record>? ordered = null;
            foreach (var sort in query.Sorts)
            {
                var comparer = new SortComparer(sort.Descending);
                ordered = ordered is null
                    ? kept.OrderBy(row => row[sort.Column], comparer)
                    : ordered.ThenBy(row => row[sort.Column], comparer);
            }

            kept = ordered!;
        }

        var projected = kept.Select(row => Project(row, query.Columns, query.Distinct));
        if (query.Distinct) projected = Distinct(projected);
        if (query.Top is { } top) projected = projected.Take(Math.Max(0, top));

        var all = projected.ToList();
        // Without a page size the server sends no paging: the first page of the default size, whatever the page number.
        var size = query.PageSize ?? DefaultPageSize;
        var page = query.PageSize is null ? 1 : Math.Max(1, query.Page);
        var start = (long)(page - 1) * size;
        var result = new RecordList { TableName = query.TableName, MoreRecords = all.Count > start + size, PagingCookie = null };
        result.AddRange(all.Skip((int)Math.Min(int.MaxValue, start)).Take(size));
        return result;
    }

    private static void CheckFilter(Filter? filter, int depth, HashSet<Filter> seen, HashSet<Filter> open, List<Condition> conditions)
    {
        if (filter is null) throw Refusal("A filter of the query holds a null nested filter.");
        if (open.Contains(filter)) throw Refusal("A filter of the query contains itself.");
        if (!seen.Add(filter)) throw Refusal("A filter appears more than once in the query.");
        open.Add(filter);
        if (depth > MaxFilterDepth) throw Refusal($"Filters are nested more than {MaxFilterDepth} levels deep.");
        foreach (var condition in filter.Conditions)
        {
            if (condition is null) throw Refusal("A filter of the query holds a null condition.");
            if (condition.Column is null) throw Refusal("A condition of the query has no column.");
            if (condition.Values is null) throw Refusal($"The condition on '{condition.Column}' has no list of values.");
            _ = OperatorName(condition.Comparison);
            foreach (var value in condition.Values)
                if (value is not (null or string or bool or int or long or double or decimal or Guid or DateTime or Choice or Money or RecordRef))
                    throw Refusal($"The condition on '{condition.Column}' has a value of type {value.GetType().FullName}, which a query cannot compare.");
            conditions.Add(condition);
        }

        foreach (var nested in filter.Filters) CheckFilter(nested, depth + 1, seen, open, conditions);
        open.Remove(filter);
    }

    private static void CheckCount(Condition condition)
    {
        var name = OperatorName(condition.Comparison);
        var count = condition.Values.Count;
        var target = $"Operator {name} on attribute '{condition.Column}'";
        switch (condition.Comparison)
        {
            case Comparison.Null or Comparison.NotNull:
                if (count != 0) throw Refusal($"{target} takes no value.");
                break;
            case Comparison.In or Comparison.NotIn:
                if (count == 0) throw Refusal($"{target} requires at least one value.");
                break;
            case Comparison.Between:
                if (count != 2) throw Refusal($"{target} requires exactly two values, got {count}.");
                break;
            default:
                if (count != 1) throw Refusal($"{target} requires exactly one value, got {count}.");
                break;
        }
    }

    /// <summary>The name the server's texts give a comparison.</summary>
    private static string OperatorName(Comparison comparison) => comparison switch
    {
        Comparison.Equal => "Equal",
        Comparison.NotEqual => "NotEqual",
        Comparison.GreaterThan => "GreaterThan",
        Comparison.GreaterOrEqual => "GreaterEqual",
        Comparison.LessThan => "LessThan",
        Comparison.LessOrEqual => "LessEqual",
        Comparison.Like => "Like",
        Comparison.NotLike => "NotLike",
        Comparison.BeginsWith => "BeginsWith",
        Comparison.EndsWith => "EndsWith",
        Comparison.In => "In",
        Comparison.NotIn => "NotIn",
        Comparison.Between => "Between",
        Comparison.Null => "Null",
        Comparison.NotNull => "NotNull",
        _ => throw Refusal($"The comparison {(int)comparison} is not a comparison of a query."),
    };

    private static bool Matches(Record row, Filter filter)
    {
        var parts = filter.Conditions.Select(c => (Func<bool>)(() => Meets(row, c)))
            .Concat(filter.Filters.Select(f => (Func<bool>)(() => Matches(row, f))))
            .ToList();
        if (parts.Count == 0) return true;
        return filter.Mode == FilterMode.Any ? parts.Any(p => p()) : parts.All(p => p());
    }

    private static bool Meets(Record row, Condition condition)
    {
        var value = Normalize(row[condition.Column]);
        var values = condition.Values.Select(Normalize).ToList();
        switch (condition.Comparison)
        {
            case Comparison.Null:
                return value is null;
            case Comparison.NotNull:
                return value is not null;
        }

        // A null column meets no other comparison, as in SQL.
        if (value is null) return false;
        return condition.Comparison switch
        {
            Comparison.Equal => Compare(value, values[0]) == 0,
            Comparison.NotEqual => Compare(value, values[0]) is { } c && c != 0,
            Comparison.GreaterThan => Compare(value, values[0]) > 0,
            Comparison.GreaterOrEqual => Compare(value, values[0]) >= 0,
            Comparison.LessThan => Compare(value, values[0]) < 0,
            Comparison.LessOrEqual => Compare(value, values[0]) <= 0,
            Comparison.Like => value is string text && values[0] is string pattern && Like(text, pattern),
            Comparison.NotLike => value is string text && values[0] is string pattern && !Like(text, pattern),
            Comparison.BeginsWith => value is string text && values[0] is string start
                                     && text.StartsWith(start, StringComparison.OrdinalIgnoreCase),
            Comparison.EndsWith => value is string text && values[0] is string end
                                   && text.EndsWith(end, StringComparison.OrdinalIgnoreCase),
            Comparison.In => values.Any(v => Compare(value, v) == 0),
            Comparison.NotIn => values.All(v => Compare(value, v) is { } c && c != 0),
            Comparison.Between => Compare(value, values[0]) >= 0 && Compare(value, values[1]) <= 0,
            _ => false,
        };
    }

    /// <summary>A value as the server compares it: choices, amounts and numbers as decimals, references as their ids.</summary>
    private static object? Normalize(object? value) => value switch
    {
        Choice choice => (decimal)choice.Value,
        Money money => money.Value,
        RecordRef reference => reference.Id,
        AliasedValue aliased => Normalize(aliased.Value),
        int i => (decimal)i,
        long l => (decimal)l,
        double d => ToDecimal(d),
        _ => value,
    };

    private static object ToDecimal(double value)
    {
        try
        {
            return (decimal)value;
        }
        catch (OverflowException)
        {
            return value;
        }
    }

    /// <summary>The order of two normalized values of one kind, or null when they cannot be compared (one is null, or the kinds differ).</summary>
    private static int? Compare(object? left, object? right) => (left, right) switch
    {
        (null, _) or (_, null) => null,
        (string a, string b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase),
        (decimal a, decimal b) => a.CompareTo(b),
        (double a, double b) => a.CompareTo(b),
        (decimal a, double b) => ((double)a).CompareTo(b),
        (double a, decimal b) => a.CompareTo((double)b),
        (bool a, bool b) => a.CompareTo(b),
        (Guid a, Guid b) => a.CompareTo(b),
        (DateTime a, DateTime b) => a.CompareTo(b),
        _ => null,
    };

    /// <summary>A <c>Like</c> pattern: <c>%</c> any text, <c>_</c> one character, the rest itself, ignoring case.</summary>
    private static bool Like(string text, string pattern)
    {
        var regex = new StringBuilder("^");
        foreach (var c in pattern)
            regex.Append(c switch
            {
                '%' => ".*",
                '_' => ".",
                _ => Regex.Escape(c.ToString()),
            });
        regex.Append('$');
        return Regex.IsMatch(text, regex.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }

    /// <summary>
    /// The columns of <paramref name="row"/> the query returns: all of them, or the named ones that hold a value and the primary key,
    /// which a distinct query returns only when it names it (so that the key does not make every row distinct), as on the server.
    /// </summary>
    private static Record Project(Record row, List<string>? columns, bool distinct)
    {
        if (columns is null) return row;
        var projected = new Record(row.TableName, row.Id);
        var key = row.TableName + "id";
        if (!distinct && row.Contains(key)) projected[key] = row[key];
        foreach (var column in columns)
            if (row.Contains(column))
                projected[column] = row[column];
        return projected;
    }

    /// <summary>The first row of each set of rows whose columns hold equal values, compared as the filter compares them.</summary>
    private static IEnumerable<Record> Distinct(IEnumerable<Record> rows)
    {
        var kept = new List<Record>();
        foreach (var row in rows)
            if (!kept.Exists(other => SameValues(row, other)))
                kept.Add(row);
        return kept;
    }

    private static bool SameValues(Record a, Record b) =>
        a.Columns.Count == b.Columns.Count
        && a.Columns.All(column => b.Contains(column)
                                   && (Normalize(a[column]), Normalize(b[column])) switch
                                   {
                                       (null, null) => true,
                                       var (x, y) => Compare(x, y) == 0 || Equals(x, y),
                                   });

    private static RecordServiceException Refusal(string message) => new(InvalidArgument, message);

    /// <summary>Orders values as the server sorts them: nulls first when ascending, last when descending.</summary>
    private sealed class SortComparer(bool descending) : IComparer<object?>
    {
        public int Compare(object? x, object? y)
        {
            var a = Normalize(x);
            var b = Normalize(y);
            int order;
            if (a is null || b is null) order = a is null ? (b is null ? 0 : -1) : 1;
            else order = QueryEvaluator.Compare(a, b) ?? string.CompareOrdinal(a.GetType().FullName, b.GetType().FullName);
            return descending ? -order : order;
        }
    }
}
