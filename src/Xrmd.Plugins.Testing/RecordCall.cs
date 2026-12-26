namespace Xrmd.Plugins.Testing;

/// <summary>A call a plug-in made to an <see cref="InMemoryRecordService"/>, as the service recorded it.</summary>
/// <param name="Operation">What was called: <c>Create</c>, <c>Retrieve</c>, <c>Update</c>, <c>Delete</c>, <c>Associate</c>,
/// <c>Disassociate</c>, <c>Query</c> or <c>Execute</c>.</param>
/// <param name="TableName">The logical name of the table the call names, or null (a FetchXML query, a message).</param>
/// <param name="Id">The id of the record the call names (for a create, the id the record gets), or null.</param>
/// <param name="Message">The name of the message of an execute, or the relationship of an associate or a disassociate.</param>
public sealed record RecordCall(string Operation, string? TableName = null, Guid? Id = null, string? Message = null);
