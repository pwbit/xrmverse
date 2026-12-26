namespace Xrmd.Plugins;

/// <summary>
/// A typed query of one table: its columns, a filter, sorts, joins to other tables and an optional page; run it with
/// <see cref="IRecordService.QueryAsync(Query, CancellationToken)"/>.
/// </summary>
/// <param name="tableName">The logical name of the table to query.</param>
public sealed class Query(string tableName)
{
    /// <summary>The logical name of the table to query.</summary>
    public string TableName { get; } = tableName ?? throw new ArgumentNullException(nameof(tableName));

    /// <summary>The columns to return; null returns every column.</summary>
    public List<string>? Columns { get; set; }

    /// <summary>The conditions the rows meet.</summary>
    public Filter Filter { get; } = new();

    /// <summary>The order of the rows, first sort first.</summary>
    public List<Sort> Sorts { get; } = [];

    /// <summary>The tables joined to this table.</summary>
    public List<Join> Joins { get; } = [];

    /// <summary>True to return each distinct row once.</summary>
    public bool Distinct { get; set; }

    /// <summary>The largest number of rows to return; null for no limit.</summary>
    public int? Top { get; set; }

    /// <summary>The number of rows of a page; null returns one page with the server's default size.</summary>
    public int? PageSize { get; set; }

    /// <summary>The number of the page to return, from 1; used with <see cref="PageSize"/>.</summary>
    public int Page { get; set; } = 1;

    /// <summary>The paging cookie of the previous page (<see cref="RecordList.PagingCookie"/>), to ask for the next one.</summary>
    public string? PagingCookie { get; set; }

    /// <summary>Adds a condition to <see cref="Filter"/>.</summary>
    /// <param name="column">The logical name of the column.</param>
    /// <param name="comparison">How the column is compared.</param>
    /// <param name="values">The values the column is compared with: none, one or several, as the comparison takes.</param>
    /// <returns>This query.</returns>
    public Query Where(string column, Comparison comparison, params object?[] values)
    {
        Filter.Where(column, comparison, values);
        return this;
    }

    /// <summary>Adds a sort to <see cref="Sorts"/>.</summary>
    /// <param name="column">The logical name of the column.</param>
    /// <param name="descending">True for the largest value first.</param>
    /// <returns>This query.</returns>
    public Query OrderBy(string column, bool descending = false)
    {
        Sorts.Add(new Sort(column, descending));
        return this;
    }
}

/// <summary>How the conditions and the nested filters of a <see cref="Filter"/> combine.</summary>
public enum FilterMode
{
    /// <summary>A row meets every condition and every nested filter.</summary>
    All = 0,

    /// <summary>A row meets at least one condition or nested filter.</summary>
    Any = 1,
}

/// <summary>Conditions and nested filters that combine as <see cref="Mode"/> says.</summary>
public sealed class Filter
{
    /// <summary>How the conditions and the nested filters combine.</summary>
    public FilterMode Mode { get; set; }

    /// <summary>The conditions.</summary>
    public List<Condition> Conditions { get; } = [];

    /// <summary>The nested filters.</summary>
    public List<Filter> Filters { get; } = [];

    /// <summary>Adds a condition to <see cref="Conditions"/>.</summary>
    /// <param name="column">The logical name of the column.</param>
    /// <param name="comparison">How the column is compared.</param>
    /// <param name="values">The values the column is compared with: none, one or several, as the comparison takes.</param>
    /// <returns>This filter.</returns>
    public Filter Where(string column, Comparison comparison, params object?[] values)
    {
        Conditions.Add(new Condition(column, comparison, values ?? [null]));
        return this;
    }
}

/// <summary>A comparison of a column with values.</summary>
/// <param name="Column">The logical name of the column.</param>
/// <param name="Comparison">How the column is compared.</param>
/// <param name="Values">The values the column is compared with: text, a number, yes/no, a <see cref="Guid"/>, a
/// <see cref="DateTime"/>, a <see cref="Choice"/>, a <see cref="Money"/> or a <see cref="RecordRef"/>. The condition keeps a
/// copy, so a later change of the list does not change it; two conditions are equal when their values are equal one by one.</param>
public sealed record Condition(string Column, Comparison Comparison, IReadOnlyList<object?> Values)
{
    private readonly IReadOnlyList<object?> values = Copy(Values);

    /// <summary>The values the column is compared with, a copy of the values given.</summary>
    public IReadOnlyList<object?> Values
    {
        get => values;
        init => values = Copy(value);
    }

    /// <summary>True when <paramref name="other"/> has the same column, comparison and values, one by one.</summary>
    /// <param name="other">The condition to compare with.</param>
    /// <returns>True when the two conditions are equal.</returns>
    public bool Equals(Condition? other) =>
        other is not null && Column == other.Column && Comparison == other.Comparison
        && (ReferenceEquals(Values, other.Values) || (Values is not null && other.Values is not null && Values.SequenceEqual(other.Values)));

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Column);
        hash.Add(Comparison);
        if (Values is not null)
            foreach (var value in Values) hash.Add(value);
        return hash.ToHashCode();
    }

    private static IReadOnlyList<object?> Copy(IReadOnlyList<object?> values) => values is null ? null! : Array.AsReadOnly(values.ToArray());
}

/// <summary>How a <see cref="Condition"/> compares its column with its values.</summary>
public enum Comparison
{
    /// <summary>Equal to the value.</summary>
    Equal = 0,

    /// <summary>Not equal to the value.</summary>
    NotEqual = 1,

    /// <summary>Greater than the value.</summary>
    GreaterThan = 2,

    /// <summary>Greater than or equal to the value.</summary>
    GreaterOrEqual = 3,

    /// <summary>Less than the value.</summary>
    LessThan = 4,

    /// <summary>Less than or equal to the value.</summary>
    LessOrEqual = 5,

    /// <summary>Matches the pattern of the value (<c>%</c> any text, <c>_</c> one character).</summary>
    Like = 6,

    /// <summary>Does not match the pattern of the value.</summary>
    NotLike = 7,

    /// <summary>Begins with the value.</summary>
    BeginsWith = 8,

    /// <summary>Ends with the value.</summary>
    EndsWith = 9,

    /// <summary>Equal to one of the values.</summary>
    In = 10,

    /// <summary>Equal to none of the values.</summary>
    NotIn = 11,

    /// <summary>Between the two values, both included.</summary>
    Between = 12,

    /// <summary>Has no value; takes no value.</summary>
    Null = 13,

    /// <summary>Has a value; takes no value.</summary>
    NotNull = 14,
}

/// <summary>A sort of the rows by a column.</summary>
/// <param name="Column">The logical name of the column.</param>
/// <param name="Descending">True for the largest value first.</param>
public sealed record Sort(string Column, bool Descending = false);

/// <summary>Which rows a <see cref="Join"/> keeps.</summary>
public enum JoinMode
{
    /// <summary>Only the rows that have a joined row.</summary>
    Inner = 0,

    /// <summary>Every row, with empty joined columns when there is no joined row.</summary>
    Outer = 1,
}

/// <summary>
/// A table joined to the table of a query (or of another join) where <see cref="FromColumn"/> equals <see cref="ToColumn"/>. Its
/// columns come back as <see cref="AliasedValue"/> under <c>&lt;alias&gt;.&lt;column&gt;</c>.
/// </summary>
/// <param name="tableName">The logical name of the joined table.</param>
/// <param name="fromColumn">The column of the table it joins from.</param>
/// <param name="toColumn">The column of the joined table.</param>
/// <param name="mode">Which rows the join keeps.</param>
public sealed class Join(string tableName, string fromColumn, string toColumn, JoinMode mode = JoinMode.Inner)
{
    /// <summary>The logical name of the joined table.</summary>
    public string TableName { get; } = tableName ?? throw new ArgumentNullException(nameof(tableName));

    /// <summary>The column of the table it joins from.</summary>
    public string FromColumn { get; } = fromColumn ?? throw new ArgumentNullException(nameof(fromColumn));

    /// <summary>The column of the joined table.</summary>
    public string ToColumn { get; } = toColumn ?? throw new ArgumentNullException(nameof(toColumn));

    /// <summary>Which rows the join keeps.</summary>
    public JoinMode Mode { get; } = mode;

    /// <summary>The name its columns come back under; null for the joined table's name.</summary>
    public string? Alias { get; set; }

    /// <summary>The columns of the joined table to return; empty returns none.</summary>
    public List<string> Columns { get; } = [];

    /// <summary>The conditions the joined rows meet.</summary>
    public Filter Filter { get; } = new();

    /// <summary>The tables joined to this joined table.</summary>
    public List<Join> Joins { get; } = [];
}
