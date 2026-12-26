namespace Xrmd.Plugins.Testing;

/// <summary>
/// An <see cref="IRecordService"/> that keeps its records in memory, for unit tests of native plug-ins (S.4c, Decision 4). It
/// answers as the server does where it can: the same error codes and texts, the same refused values, one call at a time. Every
/// record it stores or returns is a copy, so a plug-in that changes a record after a call does not change the stored row. It runs
/// no pipeline steps, no security and no transaction, returns no system columns but the primary key and compares
/// text ignoring case; it does not run joins, FetchXML or messages without a handler (each a <see cref="NotSupportedException"/>).
/// </summary>
/// <remarks>
/// <para>Every call is recorded in <see cref="Calls"/>, a failed one too; a call whose token is cancelled before it runs is not
/// recorded.</para>
/// <para>A column that holds null is not stored, as the server stores no value: a create or an update that sets a column to null
/// clears it, and a read does not return it.</para>
/// <para>Associate and Disassociate need every record they name to be stored. A link of two tables is the same link from either
/// side; a link of a table with itself has a direction, as on the server: A to B and B to A are two links, and a Disassociate
/// removes both.</para>
/// <para>A Retrieve and a typed query also return the primary key, as the server does, as the column <c>&lt;table&gt;id</c>
/// (a distinct query only when it names it), and a typed query may filter and sort on it.</para>
/// <para>That column and the texts of the server's answers name the primary key <c>&lt;table&gt;id</c>, the key of a table of your
/// own; the server names the key of a table whose key is named otherwise (an activity's is <c>activityid</c>) by that name.</para>
/// <para>A handler (<see cref="Handle"/>, <see cref="QueryHandler"/>, <see cref="FetchXmlHandler"/>) may call this service: the
/// call runs at once, inside the call that asked the handler, and is recorded after it.</para>
/// </remarks>
public sealed class InMemoryRecordService : IRecordService
{
    private const int Unexpected = unchecked((int)0x80040216);
    private const int InvalidArgument = unchecked((int)0x80040203);
    private const int ObjectDoesNotExist = unchecked((int)0x80040217);
    private const int DuplicateRecord = unchecked((int)0x80040237);

    /// <summary>One call at a time, as the server's record services run a plug-in's calls.</summary>
    private readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>Guards the state below, so that a test may read it while a call runs.</summary>
    private readonly object sync = new();

    private readonly Dictionary<string, OrderedDictionary<Guid, Record>> tables = new(StringComparer.Ordinal);
    private readonly List<RecordCall> calls = [];
    private readonly List<(RecordRef Record, string Relationship, RecordRef Related)> associations = [];
    private readonly Dictionary<string, Func<ParameterBag, ParameterBag>> handlers = new(StringComparer.Ordinal);

    /// <summary>True in the flow of a handler this service runs, whose calls of the service run without waiting for their turn.</summary>
    private readonly AsyncLocal<bool> inHandler = new();

    /// <summary>The calls made so far, in order.</summary>
    public IReadOnlyList<RecordCall> Calls
    {
        get
        {
            lock (sync) return calls.ToArray();
        }
    }

    /// <summary>The links made by <see cref="AssociateAsync"/> and not removed by <see cref="DisassociateAsync"/>, in order.</summary>
    public IReadOnlyCollection<(RecordRef Record, string Relationship, RecordRef Related)> Associations
    {
        get
        {
            lock (sync) return associations.ToArray();
        }
    }

    /// <summary>
    /// Asked before each call runs, with the call; a non-null answer is thrown by the call, which changes nothing. Use it to make
    /// the server refuse a call.
    /// </summary>
    public Func<RecordCall, RecordServiceException?>? Refusal { get; set; }

    /// <summary>Answers <see cref="QueryAsync(string, CancellationToken)"/>; without it, a FetchXML query is not run.</summary>
    public Func<string, RecordList>? FetchXmlHandler { get; set; }

    /// <summary>
    /// Asked first by <see cref="QueryAsync(Query, CancellationToken)"/>: a non-null answer is the query's, null lets the service run
    /// the query itself. A query with joins needs it.
    /// </summary>
    public Func<Query, RecordList?>? QueryHandler { get; set; }

    /// <summary>
    /// Stores copies of <paramref name="records"/> as they are but their null columns, with no call recorded; a record with the same
    /// id is replaced.
    /// </summary>
    /// <param name="records">The records, each with its id.</param>
    /// <exception cref="ArgumentException">A record has an empty id.</exception>
    /// <exception cref="PluginException">A record holds a value the server refuses.</exception>
    public void Seed(params Record[] records)
    {
        ArgumentNullException.ThrowIfNull(records);
        foreach (var record in records)
        {
            ArgumentNullException.ThrowIfNull(record, nameof(records));
            if (record.Id == Guid.Empty) throw new ArgumentException("A seeded record needs an id.", nameof(records));
            PluginValues.Check("record", record);
        }

        lock (sync)
            foreach (var record in records)
                Table(record.TableName)[record.Id] = Stored(record);
    }

    /// <summary>A copy of the stored record, or null when there is none.</summary>
    /// <param name="tableName">The logical name of the table.</param>
    /// <param name="id">The id of the record.</param>
    /// <returns>The copy, or null.</returns>
    public Record? Get(string tableName, Guid id)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        lock (sync) return Find(tableName, id) is { } row ? Copy(row) : null;
    }

    /// <summary>Copies of the stored records of a table, in the order they were stored.</summary>
    /// <param name="tableName">The logical name of the table.</param>
    /// <returns>The copies.</returns>
    public IReadOnlyList<Record> Rows(string tableName)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        lock (sync) return tables.TryGetValue(tableName, out var rows) ? rows.Values.Select(Copy).ToArray() : [];
    }

    /// <summary>Answers <see cref="ExecuteAsync"/> of <paramref name="message"/> with <paramref name="handler"/>, which gets a copy of the input.</summary>
    /// <param name="message">The name of the message.</param>
    /// <param name="handler">Gives the output parameters from the input parameters.</param>
    /// <returns>This service.</returns>
    public InMemoryRecordService Handle(string message, Func<ParameterBag, ParameterBag> handler)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(handler);
        lock (sync) handlers[message] = handler;
        return this;
    }

    /// <inheritdoc />
    public Task<Guid> CreateAsync(Record record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        var id = record.Id == Guid.Empty ? Guid.NewGuid() : record.Id;
        return RunAsync<Guid>(new RecordCall("Create", record.TableName, id), cancellationToken, () =>
        {
            CheckValue("record", record);
            return () =>
            {
                lock (sync)
                {
                    var table = Table(record.TableName);
                    if (table.ContainsKey(id))
                        throw new RecordServiceException(DuplicateRecord,
                            $"A record that has the attribute values {record.TableName}id = {id} already exists on entity '{record.TableName}'.");
                    var row = Stored(record);
                    row.Id = id;
                    table[id] = row;
                    return id;
                }
            };
        });
    }

    /// <inheritdoc />
    public Task<Record> RetrieveAsync(string tableName, Guid id, IEnumerable<string>? columns, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        var names = columns?.ToList();
        return RunAsync<Record>(new RecordCall("Retrieve", tableName, id), cancellationToken, () => () =>
        {
            lock (sync)
            {
                var row = Existing(tableName, id);
                var result = names is null ? Copy(row) : new Record(tableName, id);
                if (names is not null)
                    foreach (var name in names)
                        if (name is not null && row.Contains(name))
                            result[name] = CopyValue(row[name]);
                // The server also returns the primary key, named or not.
                result[tableName + "id"] = id;
                return result;
            }
        });
    }

    /// <inheritdoc />
    public Task UpdateAsync(Record record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        return RunAsync<bool>(new RecordCall("Update", record.TableName, record.Id), cancellationToken, () =>
        {
            CheckValue("record", record);
            return () =>
            {
                if (record.Id == Guid.Empty)
                    throw new RecordServiceException(InvalidArgument, $"Update of '{record.TableName}' requires the record id.");
                lock (sync)
                {
                    var row = Existing(record.TableName, record.Id);
                    // A null clears the column, as the server stores no value.
                    foreach (var (column, value) in record)
                        if (value is null) row.Remove(column);
                        else row[column] = CopyValue(value);
                }

                return true;
            };
        });
    }

    /// <inheritdoc />
    public Task DeleteAsync(string tableName, Guid id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        return RunAsync<bool>(new RecordCall("Delete", tableName, id), cancellationToken, () => () =>
        {
            lock (sync)
            {
                Existing(tableName, id);
                tables[tableName].Remove(id);
                associations.RemoveAll(a => Names(a.Record, tableName, id) || Names(a.Related, tableName, id));
            }

            return true;
        });
    }

    /// <inheritdoc />
    public Task AssociateAsync(RecordRef record, string relationship, IEnumerable<RecordRef> related,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(relationship);
        ArgumentNullException.ThrowIfNull(related);
        var others = related.ToList();
        return RunAsync<bool>(new RecordCall("Associate", record.TableName, record.Id, relationship), cancellationToken, () =>
        {
            CheckValue("record", record);
            foreach (var other in others) CheckValue("related", other);
            return () =>
            {
                lock (sync)
                {
                    ExistingAll(record, others);
                    var links = new List<(RecordRef, string, RecordRef)>();
                    foreach (var other in others)
                    {
                        var link = (CopyRef(record), relationship, CopyRef(other));
                        if (IndexOf(link) >= 0 || links.Exists(l => Same(l, link)))
                            throw new RecordServiceException(DuplicateRecord, "Cannot insert duplicate key.");
                        links.Add(link);
                    }

                    associations.AddRange(links);
                }

                return true;
            };
        });
    }

    /// <inheritdoc />
    public Task DisassociateAsync(RecordRef record, string relationship, IEnumerable<RecordRef> related,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(relationship);
        ArgumentNullException.ThrowIfNull(related);
        var others = related.ToList();
        return RunAsync<bool>(new RecordCall("Disassociate", record.TableName, record.Id, relationship), cancellationToken, () =>
        {
            CheckValue("record", record);
            foreach (var other in others) CheckValue("related", other);
            return () =>
            {
                // A link that does not exist is no error, as on the server; a link of a table with itself goes either way round.
                lock (sync)
                {
                    ExistingAll(record, others);
                    foreach (var other in others)
                        associations.RemoveAll(a => Same(a, (record, relationship, other)) || Same(a, (other, relationship, record)));
                }

                return true;
            };
        });
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException"><see cref="FetchXmlHandler"/> is not set.</exception>
    public Task<RecordList> QueryAsync(string fetchXml, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fetchXml);
        return RunAsync<RecordList>(new RecordCall("Query"), cancellationToken, () =>
        {
            var handler = FetchXmlHandler
                          ?? throw new NotSupportedException("The in-memory record service does not run FetchXML; set FetchXmlHandler.");
            return () => Answer(Within(() => handler(fetchXml)));
        });
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">The query has joins and <see cref="QueryHandler"/> gives no answer.</exception>
    public Task<RecordList> QueryAsync(Query query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return RunAsync<RecordList>(new RecordCall("Query", query.TableName), cancellationToken, () =>
        {
            var handler = QueryHandler;
            if (handler is null && query.Joins.Count > 0)
                throw new NotSupportedException("The in-memory record service does not run joins; answer the query with QueryHandler.");
            return () =>
            {
                if (handler is not null && Within(() => handler(query)) is { } answer) return Answer(answer);
                if (query.Joins.Count > 0)
                    throw new NotSupportedException("The in-memory record service does not run joins; answer the query with QueryHandler.");
                QueryEvaluator.Check(query);
                List<Record> rows;
                // Each row carries its primary key, as on the server, so the query may filter, sort and return it.
                var key = query.TableName + "id";
                lock (sync)
                    rows = tables.TryGetValue(query.TableName, out var table)
                        ? table.Values.Select(stored =>
                        {
                            var row = Copy(stored);
                            row[key] = row.Id;
                            return row;
                        }).ToList()
                        : [];
                var result = QueryEvaluator.Run(query, rows);
                return CopyList(result);
            };
        });
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">No handler is registered for <paramref name="message"/> (<see cref="Handle"/>).</exception>
    public Task<ParameterBag> ExecuteAsync(string message, ParameterBag input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(input);
        return RunAsync<ParameterBag>(new RecordCall("Execute", Message: message), cancellationToken, () =>
        {
            foreach (var (key, value) in input) CheckValue(key, value);
            Func<ParameterBag, ParameterBag>? handler;
            lock (sync) handlers.TryGetValue(message, out handler);
            if (handler is null)
                throw new NotSupportedException($"No handler for the message '{message}'; register one with Handle.");
            return () =>
            {
                var copy = new ParameterBag();
                foreach (var (key, value) in input) copy[key] = CopyValue(value);
                var results = new ParameterBag();
                // A result the server has no value of the API for is left out, as on the server.
                foreach (var (key, value) in Within(() => handler(copy)) ?? new ParameterBag())
                    if (PluginValues.Passes(value))
                        results[key] = CopyValue(value);
                return results;
            };
        });
    }

    /// <summary>
    /// Runs one call: a token cancelled before the call (or while it waits for its turn) throws and records nothing; then the call
    /// is recorded, <paramref name="prepare"/> checks its arguments and gives the work, <see cref="Refusal"/> is asked, and the work
    /// runs (it takes the state lock itself, and calls a handler outside it). A call made by a handler this service runs does not
    /// wait for its turn: the call that asked the handler holds it.
    /// </summary>
    private async Task<T> RunAsync<T>(RecordCall call, CancellationToken cancellationToken, Func<Func<T>> prepare)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var nested = inHandler.Value;
        if (!nested) await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (sync) calls.Add(call);
            var work = prepare();
            if (Refusal?.Invoke(call) is { } refused) throw refused;
            return work();
        }
        finally
        {
            if (!nested) gate.Release();
        }
    }

    /// <summary>Runs a handler in a flow whose calls of this service do not wait for their turn.</summary>
    private T Within<T>(Func<T> handler)
    {
        var outer = inHandler.Value;
        inHandler.Value = true;
        try
        {
            return handler();
        }
        finally
        {
            inHandler.Value = outer;
        }
    }

    private static void CheckValue(string key, object? value)
    {
        try
        {
            PluginValues.Check(key, value);
        }
        catch (PluginException ex)
        {
            // The server's record services refuse such a call with the code of an unexpected failure and the check's text.
            throw new RecordServiceException(Unexpected, ex.Message);
        }
    }

    private OrderedDictionary<Guid, Record> Table(string tableName)
    {
        if (!tables.TryGetValue(tableName, out var table)) tables[tableName] = table = new OrderedDictionary<Guid, Record>();
        return table;
    }

    private Record? Find(string tableName, Guid id) =>
        tables.TryGetValue(tableName, out var table) && table.TryGetValue(id, out var row) ? row : null;

    private Record Existing(string tableName, Guid id) =>
        Find(tableName, id) ?? throw new RecordServiceException(ObjectDoesNotExist, $"{tableName} With Id = {id} Does Not Exist");

    /// <summary>The record and then each related record, as the server reads them: the first one missing is the answer.</summary>
    private void ExistingAll(RecordRef record, List<RecordRef> related)
    {
        Existing(record.TableName, record.Id);
        foreach (var other in related) Existing(other.TableName, other.Id);
    }

    private int IndexOf((RecordRef Record, string Relationship, RecordRef Related) link) =>
        associations.FindIndex(a => Same(a, link));

    /// <summary>
    /// The same link: a link of two tables is the same either way round, as the server keeps it under the relationship's first
    /// table; a link of a table with itself has a direction.
    /// </summary>
    private static bool Same((RecordRef Record, string Relationship, RecordRef Related) a, (RecordRef Record, string Relationship, RecordRef Related) b) =>
        a.Relationship == b.Relationship
        && ((Names(a.Record, b.Record) && Names(a.Related, b.Related))
            || (a.Record.TableName != a.Related.TableName && Names(a.Record, b.Related) && Names(a.Related, b.Record)));

    private static bool Names(RecordRef reference, RecordRef other) => Names(reference, other.TableName, other.Id);

    private static bool Names(RecordRef reference, string tableName, Guid id) => reference.TableName == tableName && reference.Id == id;

    internal static Record Copy(Record record)
    {
        var copy = new Record(record.TableName, record.Id);
        foreach (var (column, value) in record) copy[column] = CopyValue(value);
        return copy;
    }

    /// <summary>The row to store: a copy without the columns that hold null.</summary>
    private static Record Stored(Record record)
    {
        var row = new Record(record.TableName, record.Id);
        foreach (var (column, value) in record)
            if (value is not null)
                row[column] = CopyValue(value);
        return row;
    }

    private static RecordRef CopyRef(RecordRef reference) => reference with { };

    /// <summary>A copy of a handler's answer, checked as the server checks a value first.</summary>
    private static RecordList Answer(RecordList? list)
    {
        if (list is null) throw new InvalidOperationException("The handler answered null instead of a record list.");
        CheckValue("EntityCollection", list);
        return CopyList(list);
    }

    private static RecordList CopyList(RecordList list)
    {
        var copy = new RecordList { TableName = list.TableName, MoreRecords = list.MoreRecords, PagingCookie = list.PagingCookie };
        copy.AddRange(list.Select(r => r is null ? null! : Copy(r)));
        return copy;
    }

    /// <summary>A deep copy of a value of the API: lists, records, references and byte arrays are copied; the rest is immutable.</summary>
    private static object? CopyValue(object? value)
    {
        switch (value)
        {
            case byte[] bytes:
                return bytes.ToArray();
            case ChoiceList choices:
            {
                var copy = new ChoiceList();
                copy.AddRange(choices);
                return copy;
            }

            case RecordRef reference:
                return CopyRef(reference);
            case RecordRefList references:
            {
                var copy = new RecordRefList();
                copy.AddRange(references.Select(r => r is null ? null! : CopyRef(r)));
                return copy;
            }

            case Record record:
                return Copy(record);
            case RecordList list:
                return CopyList(list);
            case AliasedValue aliased:
                return aliased with { Value = CopyValue(aliased.Value) };
            default:
                return value;
        }
    }
}
