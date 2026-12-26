using Xrmd.Abstractions;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Plugins;
using ApiBag = Xrmd.Plugins.ParameterBag;
using ApiRecord = Xrmd.Plugins.Record;
using ModelRecord = Xrmd.Model.Records.Record;

namespace Xrmd.Pipeline.Native;

/// <summary>
/// The <see cref="IRecordService"/> of one native plug-in run (S.4a, Decision 11): each call becomes the model request of its message
/// and runs through the pipeline one level deeper than <paramref name="parent"/>, as <paramref name="caller"/>, on the step's
/// <paramref name="session"/> (the same transaction) and with the chain's <paramref name="mirror"/>, like a call of the organization
/// service of an SDK plug-in. A message the pipeline does not run (<c>WhoAmI</c>, the metadata reads) is answered by the core for the
/// same caller. The calls go through <paramref name="gate"/>: one at a time, refused once the run has ended, every failure a
/// <see cref="RecordServiceException"/> with its code; the token a call is given cancels that call (an
/// <see cref="OperationCanceledException"/>). <paramref name="beforeCall"/> reads the plug-in's view into the model before each
/// call and <paramref name="afterCall"/> writes the model into the view after it. A failed call inside the transaction dooms it
/// (<see cref="PipelineExecutor.MarkDoomed"/>), whether or not the plug-in catches the exception; so does a call its own token cancels
/// while it runs. An answer of the server the API cannot read is a <see cref="RecordServiceException"/>, never a null.
/// </summary>
internal sealed class NativeRecordService(PipelineExecutor executor, IPipelineCore core, StepContext parent, IChainMirror mirror,
    DataSession session, Func<CancellationToken, Task<Caller>> caller, NativeCallGate gate, Action beforeCall, Action afterCall)
    : IRecordService
{
    /// <inheritdoc />
    public async Task<Guid> CreateAsync(ApiRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        var response = await RunAsync(cancellationToken,
            () => new Request { Name = "Create", Parameters = { ["Target"] = ToModelRecord(record, "record") } });
        return Answer<Guid>(response, "id");
    }

    /// <inheritdoc />
    public async Task<ApiRecord> RetrieveAsync(string tableName, Guid id, IEnumerable<string>? columns,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        var selection = new ColumnSelection { AllColumns = columns is null, Columns = columns?.ToList() ?? new List<string>() };
        var response = await RunAsync(cancellationToken, () => new Request
        {
            Name = "Retrieve", Parameters = { ["Target"] = Reference(tableName, id), ["ColumnSet"] = selection },
        });
        return Answer<ApiRecord>(response, "Entity");
    }

    /// <inheritdoc />
    public async Task UpdateAsync(ApiRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await RunAsync(cancellationToken,
            () => new Request { Name = "Update", Parameters = { ["Target"] = ToModelRecord(record, "record") } });
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string tableName, Guid id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        await RunAsync(cancellationToken, () => new Request { Name = "Delete", Parameters = { ["Target"] = Reference(tableName, id) } });
    }

    /// <inheritdoc />
    public Task AssociateAsync(RecordRef record, string relationship, IEnumerable<RecordRef> related,
        CancellationToken cancellationToken = default) =>
        RelateAsync("Associate", record, relationship, related, cancellationToken);

    /// <inheritdoc />
    public Task DisassociateAsync(RecordRef record, string relationship, IEnumerable<RecordRef> related,
        CancellationToken cancellationToken = default) =>
        RelateAsync("Disassociate", record, relationship, related, cancellationToken);

    /// <inheritdoc />
    public async Task<RecordList> QueryAsync(string fetchXml, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fetchXml);
        var response = await RunAsync(cancellationToken, () => new Request
        {
            Name = "RetrieveMultiple", Parameters = { ["Query"] = new FetchQuery { Text = fetchXml } },
        });
        return Answer<RecordList>(response, "EntityCollection");
    }

    /// <inheritdoc />
    public async Task<RecordList> QueryAsync(Xrmd.Plugins.Query query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        // A value a query cannot compare is refused here, before the call (S.4b, Decision 10).
        var model = NativeQueryMap.ToModel(query);
        var response = await RunAsync(cancellationToken, () => new Request
        {
            Name = "RetrieveMultiple", Parameters = { ["Query"] = model },
        });
        return Answer<RecordList>(response, "EntityCollection");
    }

    /// <inheritdoc />
    public async Task<ApiBag> ExecuteAsync(string message, ApiBag input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(input);
        var response = await RunAsync(cancellationToken, () =>
        {
            var request = new Request { Name = message };
            foreach (var (key, value) in input) request.Parameters[key] = NativeValues.ToModel(value, key);
            return request;
        });
        // A result the API has no type for is left out.
        var results = new ApiBag();
        foreach (var (key, value) in response.Results)
            if (NativeValues.TryToApi(value, out var api)) results[key] = api;
        return results;
    }

    private async Task RelateAsync(string message, RecordRef record, string relationship, IEnumerable<RecordRef> related,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(relationship);
        ArgumentNullException.ThrowIfNull(related);
        await RunAsync(cancellationToken, () =>
        {
            var entities = new RecordReferenceCollection();
            entities.AddRange(related.Select(r => (RecordReference)NativeValues.ToModel(r, "related")!));
            return new Request
            {
                Name = message,
                Parameters =
                {
                    ["Target"] = (RecordReference)NativeValues.ToModel(record, "record")!,
                    ["Relationship"] = new RelationshipName(relationship, null),
                    ["RelatedEntities"] = entities,
                },
            };
        });
    }

    /// <summary>
    /// Runs the request <paramref name="build"/> makes through the gate: the view is read into the model first, the request is built
    /// and run as the caller (through the pipeline, or by the core for a message the pipeline does not run), then the model is written
    /// into the view again. <paramref name="cancellationToken"/> (the plug-in's, for this call) cancels the call as the end of the run
    /// does; a call it cancels while it runs in the pipeline dooms the transaction, as a failed call does.
    /// </summary>
    private Task<Response> RunAsync(CancellationToken cancellationToken, Func<Request> build) => gate.CallAsync(async ct =>
    {
        // A view that cannot be read (a value the API cannot pass) fails the call; the view stays as the plug-in left it.
        beforeCall();
        try
        {
            var request = build();
            var acting = await caller(ct);
            // WhoAmI, the metadata reads...: no pipeline, answered for the acting user, as for an SDK plug-in.
            if (core.IsNonPipelineMessage(request.Name!)) return await core.ExecuteNonPipelineAsync(request, acting, session, ct);
            var invocation = new InvocationContext(acting, parent.InitiatingUserId, parent.Depth + 1, parent, session, parent.CorrelationId)
            {
                Mirror = mirror,
            };
            try
            {
                return await executor.ExecuteModelAsync(request, invocation, ct);
            }
            catch (Exception) when (!gate.HasEnded)
            {
                // Also a call its own token cancelled: what it already wrote cannot be undone alone.
                executor.MarkDoomed(session);
                throw;
            }
        }
        finally
        {
            afterCall();
        }
    }, cancellationToken);

    /// <summary>
    /// The result <paramref name="key"/> of <paramref name="response"/> as the API value <typeparamref name="T"/>.
    /// </summary>
    /// <exception cref="RecordServiceException">The result is missing or has no such API value
    /// (<see cref="Xrmd.Core.Errors.ErrorCodes.Unexpected"/>).</exception>
    internal static T Answer<T>(Response response, string key) where T : notnull
    {
        var model = response.Results.GetValueOrDefault(key);
        if (NativeValues.TryToApi(model, out var api) && api is T value) return value;
        throw new RecordServiceException(Xrmd.Core.Errors.ErrorCodes.Unexpected,
            $"The answer of the server has no value '{key}' of type {typeof(T).FullName} that a native plug-in can read.");
    }

    private static RecordReference Reference(string tableName, Guid id) => new() { LogicalName = tableName, Id = id };

    private static ModelRecord ToModelRecord(ApiRecord record, string key) => (ModelRecord)NativeValues.ToModel(record, key)!;
}
