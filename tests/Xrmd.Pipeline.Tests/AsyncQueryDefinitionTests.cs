using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions.Sdk;
using Xrmd.Pipeline.Async;
using Xrmd.Pipeline.Tests.Sdk;
using Xrmd.Pipeline.Webhooks;

namespace Xrmd.Pipeline.Tests;

/// <summary>
/// S.2e4b Decision 4: <see cref="AsyncJobData.ReadJobQuery"/> reads the query of a bulk duplicate detection
/// job into the model with the two branches of <see cref="AsyncContextSerializer.DeserializeQuery"/> (the own reader, else the SDK
/// fallback), so it reads what the SDK reader reads and counts the same fallbacks.
/// </summary>
public class AsyncQueryDefinitionTests
{
    public static IEnumerable<object[]> Queries()
    {
        var expression = new QueryExpression("contact") { ColumnSet = new ColumnSet("lastname"), PageInfo = new PagingInfo { Count = 1, PageNumber = 1 } };
        expression.Criteria.AddCondition("lastname", ConditionOperator.Equal, "a");
        yield return ["QueryExpression", expression];
        yield return ["QueryByAttribute", new QueryByAttribute("contact") { ColumnSet = new ColumnSet("lastname"), Attributes = { "lastname" }, Values = { "a" } }];
        yield return ["FetchExpression", new FetchExpression("<fetch><entity name='contact'><attribute name='contactid' /></entity></fetch>")];
        var managed = new QueryExpression("contact");
        managed.Criteria.AddCondition("lastname", ConditionOperator.Equal, new BooleanManagedProperty(true));
        yield return ["QueryExpression with a managed property value (SDK fallback)", managed];
    }

    [Theory]
    [MemberData(nameof(Queries))]
    public void Reads_what_the_sdk_reader_reads(string label, QueryBase query)
    {
        var xml = AsyncContextSerializer.SerializeQuery(query);

        var before = AsyncContextSerializer.SdkFallbackCount;
        var sdk = AsyncContextSerializer.DeserializeQuery(xml);
        var sdkFallbacks = AsyncContextSerializer.SdkFallbackCount - before;

        before = AsyncContextSerializer.SdkFallbackCount;
        using var sender = new WebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<WebhookSender>.Instance);
        var model = AsyncJobData.ReadJobQuery(new SdkChainEdge(sender), xml);
        var modelFallbacks = AsyncContextSerializer.SdkFallbackCount - before;

        Assert.Equal(SdkReferenceSerializers.SerializeQuery(sdk), SdkReferenceSerializers.SerializeQuery(model.ToSdk()));
        Assert.Equal(sdkFallbacks, modelFallbacks);
        if (label.EndsWith("(SDK fallback)", StringComparison.Ordinal))
        {
            Assert.False(SdkRemoteContext.ModelCanCarry(query), "the model writer refuses it");
            Assert.Equal(1, modelFallbacks);
        }
        else
        {
            Assert.Equal(0, modelFallbacks);
        }
    }
}
