using System.Collections;
using System.Globalization;

namespace Xrmd.Plugins;

/// <summary>
/// A record of a table: its table name, its id and the values of the columns it carries. Column names are compared ordinally.
/// A column holds null or one of the values of this package's API: <see cref="string"/>, <see cref="bool"/>, <see cref="int"/>,
/// <see cref="long"/>, <see cref="double"/>, <see cref="decimal"/>, <see cref="Guid"/>, <see cref="DateTime"/>, a byte array,
/// <see cref="Money"/>, <see cref="Choice"/>, <see cref="ChoiceList"/>, <see cref="RecordRef"/>, <see cref="RecordRefList"/>,
/// <see cref="Record"/>, <see cref="RecordList"/> or <see cref="AliasedValue"/>.
/// </summary>
public sealed class Record : IEnumerable<KeyValuePair<string, object?>>
{
    private readonly Dictionary<string, object?> columns = new(StringComparer.Ordinal);

    /// <summary>Creates a record of a table, with no column.</summary>
    /// <param name="tableName">The logical name of the table.</param>
    /// <param name="id">The id of the record; empty for a record the server gives an id on create.</param>
    public Record(string tableName, Guid id = default)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        TableName = tableName;
        Id = id;
    }

    /// <summary>The logical name of the table.</summary>
    public string TableName { get; }

    /// <summary>The id of the record; empty when not known yet.</summary>
    public Guid Id { get; set; }

    /// <summary>The value of a column; reading a column the record does not carry gives null.</summary>
    /// <param name="column">The logical name of the column.</param>
    public object? this[string column]
    {
        get => columns.TryGetValue(column, out var value) ? value : null;
        set => columns[column] = value;
    }

    /// <summary>The names of the columns the record carries.</summary>
    public IReadOnlyCollection<string> Columns => columns.Keys;

    /// <summary>True when the record carries the column, even with a null value.</summary>
    /// <param name="column">The logical name of the column.</param>
    public bool Contains(string column) => columns.ContainsKey(column);

    /// <summary>Removes a column from the record.</summary>
    /// <param name="column">The logical name of the column.</param>
    /// <returns>True when the record carried the column.</returns>
    public bool Remove(string column) => columns.Remove(column);

    /// <summary>
    /// The value of a column as <typeparamref name="T"/>: the default of <typeparamref name="T"/> when the column is absent or
    /// null, the value when it is a <typeparamref name="T"/>, and a number converted to another number type.
    /// </summary>
    /// <typeparam name="T">The type to read the value as; a nullable type reads an absent column as null.</typeparam>
    /// <param name="column">The logical name of the column.</param>
    /// <exception cref="InvalidCastException">The value is neither a <typeparamref name="T"/> nor a number read as a number type.</exception>
    public T? Get<T>(string column)
    {
        var value = this[column];
        switch (value)
        {
            case null:
                return default;
            case T typed:
                return typed;
        }

        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        if (IsNumber(value.GetType()) && IsNumber(target))
            return (T)Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
        throw new InvalidCastException(
            $"The column '{column}' holds a value of type {value.GetType().FullName}, which cannot be read as {typeof(T).FullName}.");
    }

    /// <summary>A reference to this record: its table name and id.</summary>
    public RecordRef ToRef() => new(TableName, Id);

    /// <inheritdoc />
    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => columns.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private static bool IsNumber(Type type) =>
        type == typeof(int) || type == typeof(long) || type == typeof(double) || type == typeof(decimal);
}
