using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Elastic;
using Xrmd.Core.Errors;
using Xrmd.Core.Query;
using Xrmd.Query;
using Xrmd.Query.FetchXml;
using Xrmd.Query.Model;

namespace Xrmd.Core;

/// <summary>The test copy of the SDK query reader of <see cref="CoreOperations"/> (S.2i2b, Decision 5).</summary>
internal static class SdkCoreOperations
{
    /// <summary>Reads a <see cref="QueryExpression"/>, <see cref="QueryByAttribute"/> or <see cref="FetchExpression"/> into the query model.</summary>
    /// <exception cref="XrmdFaultException">InvalidArgument (400) for an invalid or unsupported query.</exception>
    public static QueryModel ReadQuery(QueryBase query)
    {
        ArgumentNullException.ThrowIfNull(query);
        try
        {
            return query switch
            {
                QueryExpression expression => QueryExpressionReaderSdk.Read(expression),
                QueryByAttribute byAttribute => QueryExpressionReaderSdk.Read(byAttribute),
                FetchExpression fetch => FetchXmlParser.Parse(fetch.Query),
                _ => throw XrmdFaultException.InvalidArgument($"Query type '{query.GetType().Name}' is not supported."),
            };
        }
        catch (XrmdValidationException ex)
        {
            throw XrmdFaultException.InvalidArgument(ex.Message);
        }
    }
}

/// <summary>The test copies of the SDK twins of the Retrieve and Delete members of <see cref="CoreOperations"/> (S.2i2b, Decision 5).</summary>
internal static class SdkCoreOperationsTestExtensions
{
    /// <summary>The SDK twin of <see cref="CoreOperations.RetrieveRecordAsync"/>: the columns read in, the entity shaped from the reader.</summary>
    /// <exception cref="XrmdFaultException">As <see cref="CoreOperations.RetrieveRecordAsync"/>.</exception>
    public static async Task<Entity> RetrieveAsync(this CoreOperations ops,
        DataSession s, Caller caller, string entityName, Guid id, ColumnSet? columns, CancellationToken ct, ElasticRecordKey? key = null) =>
        QueryExecutorSdk.ToSdk(await ops.RetrieveRowAsync(s, caller, entityName, id, columns?.ToModel(), QueryExecutorSdk.Rows, ct, key));

    /// <summary>
    /// The SDK twin of <see cref="CoreOperations.DeleteRecordAsync"/> outside a pipeline: its cascaded children are deleted directly by the
    /// same body.
    /// </summary>
    /// <exception cref="XrmdFaultException">As <see cref="CoreOperations.DeleteRecordAsync"/>.</exception>
    public static Task DeleteAsync(this CoreOperations ops, DataSession s, Caller caller, string entityName, Guid id, CancellationToken ct) =>
        ops.DeleteRecordAsync(s, caller, entityName, id, null, ct);
}
