namespace Xrmd.Plugins;

/// <summary>A currency amount.</summary>
/// <param name="Value">The amount.</param>
public readonly record struct Money(decimal Value);

/// <summary>The value of a choice column.</summary>
/// <param name="Value">The number of the selected option.</param>
public readonly record struct Choice(int Value);

/// <summary>The value of a column that holds several choices.</summary>
public sealed class ChoiceList : List<Choice>;

/// <summary>A list of record references, such as the related records of an associate.</summary>
public sealed class RecordRefList : List<RecordRef>;

/// <summary>Records returned by a query.</summary>
public sealed class RecordList : List<Record>
{
    /// <summary>The logical name of the table the records come from.</summary>
    public string? TableName { get; init; }

    /// <summary>True when the query has more records than this page holds.</summary>
    public bool MoreRecords { get; init; }

    /// <summary>The paging cookie to ask for the next page, when the server returns one.</summary>
    public string? PagingCookie { get; init; }
}

/// <summary>A value a query returns under an alias, such as a column of a linked table or an aggregate.</summary>
/// <param name="TableName">The logical name of the table the value comes from, when known.</param>
/// <param name="Column">The logical name of the column the value comes from, when known.</param>
/// <param name="Value">The value.</param>
public sealed record AliasedValue(string? TableName, string? Column, object? Value);
