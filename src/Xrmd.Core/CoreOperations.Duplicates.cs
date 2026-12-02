using Xrmd.Core.Duplicates;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Pipeline;

namespace Xrmd.Core;

/// <summary>
/// S.2e4b (Decision 5): the four duplicate detection messages on the model request (plan 2.15). The core reads their parameters as
/// model values and answers a model <see cref="Response"/>; the SDK boundary (<c>CoreSdkBoundary</c>) pairs it with today's typed SDK
/// response, and fills RetrieveDuplicates' rows into it as plain copies, as it does for Retrieve and RetrieveMultiple (Decision 6).
/// </summary>
public sealed partial class CoreOperations
{
    /// <summary>The duplicate detection messages answered by <see cref="ExecuteDuplicatesAsync"/> (canonical case).</summary>
    private static readonly HashSet<string> DuplicateMessages = new(StringComparer.Ordinal)
    {
        DuplicateRulePublisher.PublishMessage, DuplicateRulePublisher.UnpublishMessage, DuplicateFinder.RetrieveMessage, BulkDetectDuplicatesJob.Message,
    };

    /// <summary>
    /// Stage 30 of PublishDuplicateRule and UnpublishDuplicateRule (<see cref="DuplicateRulePublisher"/>), RetrieveDuplicates
    /// (<see cref="Duplicates.DuplicateFinder"/>) and BulkDetectDuplicates (<see cref="BulkDetectDuplicatesJob.EnqueueAsync"/>: the job is
    /// queued), named <paramref name="canonicalName"/>, reading the parameters from <c>request.Parameters</c> (the plug-ins'
    /// <c>InputParameters</c>) as they are after the pre-operation stages. The checks run in the SDK handler's order: server values,
    /// then the message's own (<c>DuplicateRuleId</c>; <c>UnMaskedData</c>, <c>BusinessEntity</c>, <c>MatchingEntityName</c>, then the
    /// finder's; the job's), with today's texts (the SDK type names included).
    /// </summary>
    /// <exception cref="InvalidOperationException">Server values (written on a Create only).</exception>
    /// <exception cref="Errors.XrmdFaultException">400 for a missing parameter, plus the faults of the operation.</exception>
    private async Task<Response> ExecuteDuplicatesAsync(Request request, string canonicalName, CoreCall call, CancellationToken ct)
    {
        if (call.ServerSetValues is not null)
            throw new InvalidOperationException($"Server values are written on a Create only, not on '{request.Name}'.");
        switch (canonicalName)
        {
            case DuplicateRulePublisher.PublishMessage:
                var jobId = await duplicates.PublishAsync(call.Session, call.Caller, GuidParameter(request, DuplicateRulePublisher.RuleIdParameter), ct);
                return new Response { Name = DuplicateRulePublisher.PublishMessage, Results = { ["JobId"] = jobId } };
            case DuplicateFinder.RetrieveMessage:
                UnmaskedData.Refuse(request);
                // The caller's record is read as it is (the finder never writes it). A PagingInfo of an SDK caller crosses the mirror as its
                // own twin (a top-level paging is no query part), read as a model copy; any other value is no paging, as the SDK body's
                // "as PagingInfo" said.
                var collection = await DuplicateFinder.RetrieveAsync(call.Session, call.Caller,
                    Parameter<Record>(request, "BusinessEntity", "Entity"), StringParameter(request, "MatchingEntityName"),
                    request.Parameters.TryGetValue("PagingInfo", out var paging) ? paging as QueryPaging ?? CoreSdkBridges.Paging(paging) : null, ct);
                return new Response { Name = DuplicateFinder.RetrieveMessage, Results = { ["DuplicateCollection"] = collection } };
            case BulkDetectDuplicatesJob.Message:
                var bulkJob = await BulkDetectDuplicatesJob.EnqueueAsync(call.Session, call.Caller, request, store, duplicates.MatchCodes.Cache,
                    duplicates.Queue, ct);
                return new Response { Name = BulkDetectDuplicatesJob.Message, Results = { ["JobId"] = bulkJob } };
            case DuplicateRulePublisher.UnpublishMessage:
                await duplicates.UnpublishAsync(call.Session, call.Caller, GuidParameter(request, DuplicateRulePublisher.RuleIdParameter), ct);
                return new Response { Name = DuplicateRulePublisher.UnpublishMessage };
            default:
                throw new ArgumentOutOfRangeException(nameof(canonicalName), canonicalName, "Not a duplicate detection message.");
        }
    }
}
