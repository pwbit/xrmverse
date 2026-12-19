using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Core.Errors;
using Xrmd.Metadata.Sdk;

namespace Xrmd.Query.Cosmos;

/// <summary>
/// The test copy of the SDK twin of <see cref="CosmosQueryTranslator.Translate(CosmosQuery, Xrmd.Model.Metadata.TableDefinition, IReadOnlyDictionary{string, object?}, int?, string?)"/>
/// (S.2i1, Decision 5): the table becomes its model (a view of the store is looked up, any other object converted afresh).
/// </summary>
internal static class SdkCosmosQueryTranslator
{
    /// <param name="parameters">Normalized: keys with the leading <c>@</c>, values of a ruling J6 type.</param>
    /// <exception cref="XrmdFaultException">400 for every construct, value or cookie that cannot be translated.</exception>
    public static CosmosQueryPlan Translate(CosmosQuery query, EntityMetadata table, IReadOnlyDictionary<string, object?> parameters,
        int? pageSize, string? pagingCookie) =>
        CosmosQueryTranslator.Translate(query, table?.ToModel()!, parameters, pageSize, pagingCookie);
}
