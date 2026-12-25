namespace Xrmd.Plugins;

/// <summary>A reference to a record: its table and its id, and the record's primary name when known.</summary>
/// <param name="TableName">The logical name of the table.</param>
/// <param name="Id">The id of the record.</param>
public sealed record RecordRef(string TableName, Guid Id)
{
    /// <summary>The primary name of the referenced record, when the server supplies it.</summary>
    public string? Name { get; init; }
}
