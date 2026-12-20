using System.Xml.Linq;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Pipeline.Bulk;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Workflows;

namespace Xrmd.Pipeline;

/// <summary>
/// The primary entity of a message, read on the model request (S.2i3b1, Decision 4): the table and record id a step's context
/// shows as <c>PrimaryEntityName</c> and <c>PrimaryEntityId</c>.
/// </summary>
internal static class MessagePrimaryEntity
{
    private const string Target = "Target";

    /// <summary>
    /// The primary entity of a custom API call (plan 15, C3): the bound table (none for a global API), and the id of
    /// <c>Target</c> for an entity-bound API (empty otherwise).
    /// </summary>
    public static (string? Name, Guid Id) OfCustomApi(CustomApiDefinition api, Request request) =>
        (api.BindingType == 0 ? null : api.BoundEntity,
            api.BindingType == 1 && request.Parameters.TryGetValue(Target, out var t) && t is RecordReference r ? r.Id : Guid.Empty);

    /// <summary>
    /// The primary entity of a XAML action call (plan 2.14, W14): the bound table (none for a global action), and the id of
    /// <c>Target</c> for a bound action (empty otherwise).
    /// </summary>
    public static (string? Name, Guid Id) OfAction(ActionDefinition action, Request request) =>
        (action.BoundEntity,
            action.BoundEntity is not null && request.Parameters.TryGetValue(Target, out var t) && t is RecordReference r ? r.Id : Guid.Empty);

    /// <summary>The primary entity of a message: from <c>Targets</c> (a bulk message), <c>Target</c> (record or reference), <c>EntityName</c> (RetrieveEntityChanges),
    /// <c>EmailId</c> (SendEmail), <c>TransactionCurrencyId</c> (RetrieveExchangeRate), <c>QueueItemId</c> (RouteTo, RemoveFromQueue,
    /// PickFromQueue, ReleaseToQueue), <c>QueueId</c> (AddPrincipalToQueue), <c>UserId</c> (RetrieveUserQueues) or <c>Query</c>.</summary>
    public static (string? Name, Guid Id) Of(Request request)
    {
        var parameters = request.Parameters;
        // A bulk message (#76): the table of Targets, no id.
        if (BulkTargets.MessageOf(request.Name) is not null) return (BulkTargets.TableNameOf(request), Guid.Empty);
        // Plan 4.1a: RouteTo and RemoveFromQueue act on a queue item (RouteTo's Target is where it goes), AddPrincipalToQueue on a queue.
        if (string.Equals(request.Name, QueueSchema.RouteTo, StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.Name, QueueSchema.RemoveFromQueue, StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.Name, QueueSchema.PickFromQueue, StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.Name, QueueSchema.ReleaseToQueue, StringComparison.OrdinalIgnoreCase))
            return (QueueSchema.QueueItem, parameters.TryGetValue("QueueItemId", out var item) && item is Guid itemId ? itemId : Guid.Empty);
        if (string.Equals(request.Name, QueueSchema.AddPrincipalToQueue, StringComparison.OrdinalIgnoreCase))
            return (QueueSchema.Queue, parameters.TryGetValue("QueueId", out var queue) && queue is Guid queueId ? queueId : Guid.Empty);
        // RetrieveUserQueues: the user whose queues are read (the Web API binds it to systemuser; from memory for the plug-in context).
        if (string.Equals(request.Name, QueueSchema.RetrieveUserQueues, StringComparison.OrdinalIgnoreCase))
            return ("systemuser", parameters.TryGetValue("UserId", out var user) && user is Guid userId ? userId : Guid.Empty);
        if (parameters.TryGetValue(Target, out var target))
        {
            switch (target)
            {
                case Record e:
                    var id = e.Id != Guid.Empty ? e.Id
                        : e.LogicalName is not null && e.Attributes.TryGetValue(e.LogicalName + "id", out var pk) && pk is Guid g ? g
                        : Guid.Empty;
                    return (e.LogicalName, id);
                case RecordReference r:
                    return (r.LogicalName, r.Id);
            }
        }

        // RetrieveEntityChanges (plan 2.13): the tracked table.
        if (string.Equals(request.Name, "RetrieveEntityChanges", StringComparison.OrdinalIgnoreCase)
            && parameters.TryGetValue("EntityName", out var tracked) && tracked is string trackedName)
            return (trackedName, Guid.Empty);

        // ExecuteCosmosSqlQuery (plan #78, ruling J9): the queried table.
        if (string.Equals(request.Name, "ExecuteCosmosSqlQuery", StringComparison.OrdinalIgnoreCase)
            && parameters.TryGetValue("EntityLogicalName", out var cosmosTable) && cosmosTable is string cosmosTableName)
            return (cosmosTableName.ToLowerInvariant(), Guid.Empty); // logical names are lower case: a plug-in sees the canonical one

        // SendEmail (plan 2.11, A17): the email.
        if (string.Equals(request.Name, ActivitySchema.SendEmailMessage, StringComparison.OrdinalIgnoreCase))
            return (ActivitySchema.Email, parameters.TryGetValue("EmailId", out var email) && email is Guid emailId ? emailId : Guid.Empty);

        // RetrieveExchangeRate (plan 2.10): the currency.
        if (string.Equals(request.Name, "RetrieveExchangeRate", StringComparison.OrdinalIgnoreCase)
            && parameters.TryGetValue("TransactionCurrencyId", out var currency) && currency is Guid currencyId)
            return ("transactioncurrency", currencyId);

        if (parameters.TryGetValue("Query", out var query))
        {
            switch (query)
            {
                case RecordQuery q: return (q.EntityName, Guid.Empty);
                case AttributeQuery q: return (q.EntityName, Guid.Empty);
                case FetchQuery f: return (FetchEntityName(f.Text), Guid.Empty);
            }
        }

        return (null, Guid.Empty);
    }

    private static string? FetchEntityName(string? fetchXml)
    {
        if (string.IsNullOrWhiteSpace(fetchXml)) return null;
        try
        {
            return XDocument.Parse(fetchXml).Root?.Element("entity")?.Attribute("name")?.Value;
        }
        catch (System.Xml.XmlException)
        {
            return null; // the core operation reports the invalid query
        }
    }
}
