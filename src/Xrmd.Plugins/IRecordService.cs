namespace Xrmd.Plugins;

/// <summary>
/// Runs messages from a plug-in, in the transaction of the operation that runs the plug-in and one level deeper; the steps
/// registered on those messages run too. A call the server refuses throws <see cref="RecordServiceException"/>. A call whose
/// <c>cancellationToken</c> is cancelled throws <see cref="OperationCanceledException"/>; cancelled while it runs, it counts as a
/// failed call. The token of <see cref="IXrmPlugin.ExecuteAsync"/> also ends every call when the execution ends.
/// </summary>
public interface IRecordService
{
    /// <summary>Creates a record.</summary>
    /// <param name="record">The record to create; an empty id lets the server choose one.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The id of the created record.</returns>
    Task<Guid> CreateAsync(Record record, CancellationToken cancellationToken = default);

    /// <summary>Reads a record.</summary>
    /// <param name="tableName">The logical name of the table.</param>
    /// <param name="id">The id of the record.</param>
    /// <param name="columns">The columns to read; null reads every column.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The record with the columns asked for.</returns>
    Task<Record> RetrieveAsync(string tableName, Guid id, IEnumerable<string>? columns, CancellationToken cancellationToken = default);

    /// <summary>Updates the columns a record carries.</summary>
    /// <param name="record">The record, with its id and the columns to write.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when the record is updated.</returns>
    Task UpdateAsync(Record record, CancellationToken cancellationToken = default);

    /// <summary>Deletes a record.</summary>
    /// <param name="tableName">The logical name of the table.</param>
    /// <param name="id">The id of the record.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when the record is deleted.</returns>
    Task DeleteAsync(string tableName, Guid id, CancellationToken cancellationToken = default);

    /// <summary>Links records to a record through a relationship.</summary>
    /// <param name="record">The record to link from.</param>
    /// <param name="relationship">The schema name of the relationship.</param>
    /// <param name="related">The records to link.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when the records are linked.</returns>
    Task AssociateAsync(RecordRef record, string relationship, IEnumerable<RecordRef> related, CancellationToken cancellationToken = default);

    /// <summary>Removes the links between a record and other records through a relationship.</summary>
    /// <param name="record">The record to unlink from.</param>
    /// <param name="relationship">The schema name of the relationship.</param>
    /// <param name="related">The records to unlink.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when the links are removed.</returns>
    Task DisassociateAsync(RecordRef record, string relationship, IEnumerable<RecordRef> related, CancellationToken cancellationToken = default);

    /// <summary>Runs a FetchXML query.</summary>
    /// <param name="fetchXml">The query text.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>One page of the records the query returns.</returns>
    Task<RecordList> QueryAsync(string fetchXml, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a typed query; a joined column comes back as an <see cref="AliasedValue"/> under <c>&lt;alias&gt;.&lt;column&gt;</c> (the
    /// alias defaults to the joined table's name).
    /// </summary>
    /// <param name="query">The query.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>One page of the records the query returns.</returns>
    Task<RecordList> QueryAsync(Query query, CancellationToken cancellationToken = default);

    /// <summary>Runs any other message by name, a custom API included.</summary>
    /// <param name="message">The name of the message.</param>
    /// <param name="input">The input parameters.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The output parameters.</returns>
    Task<ParameterBag> ExecuteAsync(string message, ParameterBag input, CancellationToken cancellationToken = default);
}
