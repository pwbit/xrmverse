using Xrmd.Abstractions.Sdk;
using Xrmd.Pipeline.Async;

namespace Xrmd.Core;

/// <summary>
/// S.2e3b (plan Decision 5): the members through which the core on the model reached SDK values that had no model twin. The one
/// member left, <see cref="JobQueryData"/>, goes with the SDK serializer fallback in S.2i; <c>ReadQuery</c>, <c>NestedResponse</c>,
/// <c>Paging</c> and <c>EntityChanges</c> went with S.2f5c (the core reads model query definitions only, the SDK boundary reads the
/// nested answer in, a top-level <c>PagingInfo</c> crosses the mirror as its <c>QueryPaging</c> twin, and the change tracker answers
/// the model twin <c>RecordChanges</c>). The row bridges went as their helpers moved to the model (the Security ones with S.2e3c2a,
/// the rollup one with S.2e4a, the duplicate ones with S.2e4b, the mail ones with S.2e4c1, the elastic ones with S.2e4d1, the audit
/// ones with S.2f1, the file ones, the last, with S.2f3, and with them the crossing that wrote a row out to an SDK twin and read it
/// back; the seam that counted those crossings went with S.2f5a).
/// </summary>
internal static class CoreSdkBridges
{
    /// <summary>
    /// The <c>asyncoperation.data</c> of a BulkDetectDuplicates job (S.2e4b, Decision 5): when the request's chain mirror holds the SDK
    /// twin of <paramref name="query"/> (an SDK caller's own <c>QueryBase</c>), that twin written by
    /// <see cref="AsyncContextSerializer.SerializeQuery(Microsoft.Xrm.Sdk.Query.QueryBase)"/>, exactly today's call on the caller's object,
    /// so a query the model writer cannot carry is still written by the SDK serializer fallback, byte for byte; otherwise (a model
    /// caller) the model query through <see cref="AsyncContextSerializer.SerializeQuery(Xrmd.Model.Query.QueryDefinition)"/>. S.2i
    /// removes it with the SDK serializer fallback.
    /// </summary>
    /// <exception cref="System.Runtime.Serialization.SerializationException">As the serializer.</exception>
    public static string JobQueryData(Xrmd.Model.Messages.Request request, Xrmd.Model.Query.QueryDefinition query)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(query);
        return SdkMirror.For(request) is { } mirror && mirror.TryGetSdk(query, out var twin) && twin is Microsoft.Xrm.Sdk.Query.QueryBase sdk
            ? AsyncContextSerializer.SerializeQuery(sdk)
            : AsyncContextSerializer.SerializeQuery(query);
    }
}
