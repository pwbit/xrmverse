using Xrmd.Core.Elastic;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Pipeline;

namespace Xrmd.Core;

/// <summary>
/// S.2e4d2 (Decisions 2 and 3): the elastic messages on the model request. ExecuteCosmosSqlQuery and the elastic Upsert read their
/// parameters as model values and answer a model <see cref="Response"/>; the SDK boundary (<c>CoreSdkBoundary</c>) pairs it with
/// today's typed response of its edge (the plain one of the query, the Upsert's own) and keeps the caller's Upsert Target in step.
/// </summary>
public sealed partial class CoreOperations
{
    /// <summary>The elastic messages answered by <see cref="ExecuteElasticAsync"/> (canonical case).</summary>
    private static readonly HashSet<string> ElasticMessages = new(StringComparer.Ordinal)
    {
        ElasticCosmosQuery.MessageName,
        ElasticUpsert.MessageName,
    };

    /// <summary>
    /// Stage 30 of ExecuteCosmosSqlQuery (<see cref="ElasticCosmosQuery.ExecuteAsync"/>) and of the elastic Upsert
    /// (<see cref="ElasticUpsert.ExecuteAsync"/>), named <paramref name="canonicalName"/>, reading the parameters from
    /// <c>request.Parameters</c> (the plug-ins' <c>InputParameters</c>) as they are after the pre-operation stages. The checks run in the
    /// SDK handler's order: server values first, then, for the query, the unmasked-data parameter, for the Upsert, its <c>Target</c>, then
    /// the message's own, with today's texts. An Upsert's <c>Target</c> on an elastic table is marked first (<see cref="MarkElastic"/>, as
    /// a Create's or an Update's), before anything can fail, so the boundary keeps the caller's own Target record in step.
    /// </summary>
    /// <exception cref="InvalidOperationException">Server values (written on a Create only).</exception>
    /// <exception cref="NotSupportedException">An Upsert on a standard table (the pipeline answers it in its merge stage).</exception>
    /// <exception cref="Errors.XrmdFaultException">400 for a bad parameter, plus the faults of the query or of the write.</exception>
    private async Task<Response> ExecuteElasticAsync(Request request, string canonicalName, CoreCall call, CancellationToken ct)
    {
        if (canonicalName == ElasticUpsert.MessageName && request.Parameters.TryGetValue("Target", out var written) && written is Record upserted)
            MarkElastic(upserted);
        if (call.ServerSetValues is not null)
            throw new InvalidOperationException($"Server values are written on a Create only, not on '{request.Name}'.");
        switch (canonicalName)
        {
            case ElasticCosmosQuery.MessageName:
                UnmaskedData.Refuse(request);
                return await ElasticCosmosQuery.ExecuteAsync(this, call.Session, call.Caller, request, ct);
            case ElasticUpsert.MessageName:
                return await new ElasticUpsert(this).ExecuteAsync(call.Session, call.Caller, Parameter<Record>(request, "Target", "Entity"),
                    request, ct);
            default:
                throw new ArgumentOutOfRangeException(nameof(canonicalName), canonicalName, "Not an elastic message.");
        }
    }
}
