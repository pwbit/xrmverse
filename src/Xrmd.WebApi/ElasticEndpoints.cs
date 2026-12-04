using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Core.Elastic;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;

namespace Xrmd.WebApi;

/// <summary>
/// The Web API surface of elastic tables (plan 3.4) beyond the record routes of <see cref="EntitySetController"/>: the four bulk
/// actions bound to an entity set (they serve every table: on a standard table, #76, CreateMultiple, UpdateMultiple and
/// UpsertMultiple run all or nothing and DeleteMultiple is refused), each sent as the model request of the same name through the
/// organization service's model door (<see cref="OrganizationService.ExecuteAsync(Request, CancellationToken)"/>; ruling E5,
/// S.2f6b2b), and the helpers the record routes share (the <c>partitionId</c> query parameter, the session token header, the
/// deep insert refusal).
/// <list type="bullet">
/// <item><c>POST {entityset}/Microsoft.Dynamics.CRM.CreateMultiple</c> <c>{ "Targets": [ { "@odata.type": …, columns } ] }</c>:
/// 200 with <c>{ "@odata.context": "…$metadata#Microsoft.Dynamics.CRM.CreateMultipleResponse", "Ids": [ … ] }</c>.</item>
/// <item><c>…/Microsoft.Dynamics.CRM.UpdateMultiple</c> and <c>…/UpsertMultiple</c> (same body, each target with its primary key
/// and, when the row has one, its <c>partitionid</c>): 204.</item>
/// <item><c>…/Microsoft.Dynamics.CRM.DeleteMultiple</c> (each target only <c>@odata.type</c>, the primary key and
/// <c>partitionid</c>): 204.</item>
/// </list>
/// Every target must carry <c>@odata.type</c> naming the table of the entity set; a <c>partitionId</c> query parameter is ignored,
/// as Dataverse does on writes. The writes answer the <c>x-ms-session-token</c>
/// header of the last row written; a failure is the first failed target's error, with the failed targets in the
/// <c>@Microsoft.PowerApps.CDS.ErrorDetails.Plugin.BulkApiErrorDetails</c> annotation when asked for
/// (<see cref="ODataErrorMiddleware"/>).
/// </summary>
public static class ElasticEndpoints
{
    private const string Ns = ODataEdmModelBuilder.Namespace;
    private const string ODataType = "@odata.type";
    private const string TargetsParameter = "Targets";
    private const string CreateMultiple = "CreateMultiple";
    private const string UpdateMultiple = "UpdateMultiple";
    private const string UpsertMultiple = "UpsertMultiple";
    private const string DeleteMultiple = "DeleteMultiple";

    /// <summary>
    /// The messages the bulk actions send through the organization service's model door: each one a message the door takes, so the
    /// door's refusal of another name is never an HTTP answer. A model request of this file is only ever made by <see cref="DoorRequest"/>.
    /// </summary>
    private enum DoorMessage { CreateMultiple, UpdateMultiple, UpsertMultiple, DeleteMultiple }

    /// <summary>The model request <paramref name="message"/> with its <c>Targets</c> (S.2f6b2b, Decision 5).</summary>
    private static Request DoorRequest(DoorMessage message, object targets) =>
        new Request { Name = message.ToString(), Parameters = { [TargetsParameter] = targets } };

    /// <summary>The four bulk actions, in the order they are mapped.</summary>
    public static IReadOnlyList<string> BulkActions { get; } = [CreateMultiple, UpdateMultiple, UpsertMultiple, DeleteMultiple];

    public static IEndpointRouteBuilder MapElasticEndpoints(this IEndpointRouteBuilder parent)
    {
        var routes = parent.MapGroup("").RequireOrganizationMember();
        foreach (var action in BulkActions)
            routes.MapPost("/{segment}/" + Ns + "." + action,
                (HttpContext context, IMetadataStore store, OrganizationService service, string segment) =>
                    BulkAsync(context, store, service, segment, action));
        return parent;
    }

    private static async Task<IResult> BulkAsync(HttpContext context, IMetadataStore store, OrganizationService service, string segment,
        string action)
    {
        var (m, id, _) = EntitySetController.Resolve(store, segment);
        if (id is not null)
            throw XrmdFaultException.InvalidArgument($"{action} is bound to the entity set: use '{m.EntitySetName}/{Ns}.{action}' without a key.");
        var targets = ReadTargets(action, m, await ODataJson.ReadBodyAsync(context.Request), store);
        var request = DoorRequest(MessageOf(action), targets);
        var response = await service.ExecuteAsync(request, context.RequestAborted);
        SetSessionToken(context, response);
        if (action != CreateMultiple)
        {
            context.Response.Headers["OData-Version"] = "4.0";
            return Results.NoContent();
        }
        var ids = new JsonArray();
        foreach (var created in (Guid[])response.Results["Ids"]!) ids.Add(created.ToString());
        return ODataJson.Result(context, new JsonObject
        {
            ["@odata.context"] = $"{MetadataController.ServiceRoot(context.Request)}$metadata#{Ns}.{CreateMultiple}Response",
            ["Ids"] = ids,
        });
    }

    /// <summary>
    /// The model request of bulk action <paramref name="action"/> bound to the table <paramref name="m"/>, as the action sends it
    /// through the organization service's model door: named after the action, with the <c>Targets</c> of <see cref="ReadTargets"/>.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 naming the problem, as <see cref="ReadTargets"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="action"/> is not one of the four bulk actions.</exception>
    public static Request ToRequest(string action, TableDefinition m, JsonObject body, IMetadataStore store)
    {
        var targets = ReadTargets(action, m, body, store);
        return DoorRequest(MessageOf(action), targets);
    }

    /// <summary>The door message of bulk action <paramref name="action"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="action"/> is not one of the four bulk actions.</exception>
    private static DoorMessage MessageOf(string action) => action switch
    {
        CreateMultiple => DoorMessage.CreateMultiple,
        UpdateMultiple => DoorMessage.UpdateMultiple,
        UpsertMultiple => DoorMessage.UpsertMultiple,
        DeleteMultiple => DoorMessage.DeleteMultiple,
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Not a bulk action."),
    };

    /// <summary>
    /// The <c>Targets</c> of bulk action <paramref name="action"/> bound to the table <paramref name="m"/>: records of
    /// <paramref name="m"/> in a <see cref="RecordCollection"/> named after it (CreateMultiple, UpdateMultiple, UpsertMultiple) or,
    /// for DeleteMultiple, references in a <see cref="RecordReferenceCollection"/>. An UpdateMultiple or DeleteMultiple target with
    /// a <c>partitionid</c> names its row by key (primary key and <c>partitionid</c>), so the row is found in that partition; an
    /// UpsertMultiple target keeps the value, which the Upsert reads.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 naming the problem: a parameter other than <c>Targets</c>, <c>Targets</c> missing
    /// or not an array, a target without <c>@odata.type</c> or of another table, a related record (deep insert), a column the
    /// table does not have, a DeleteMultiple target with a column other than its key or without primary key.</exception>
    private static object ReadTargets(string action, TableDefinition m, JsonObject body, IMetadataStore store)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(m);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(store);
        foreach (var (name, _) in body)
            if (name != TargetsParameter)
                throw XrmdFaultException.InvalidArgument($"The parameter '{name}' is not a parameter of operation '{action}'.");
        if (body[TargetsParameter] is not JsonArray items)
            throw XrmdFaultException.InvalidArgument(
                $"The parameter '{TargetsParameter}' of operation '{action}' is required and must be a Collection({Ns}.crmbaseentity).");

        var pk = SystemAttributes.PrimaryIdName(m);
        var rows = new List<Record>();
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is not JsonObject item)
                throw XrmdFaultException.InvalidArgument($"Target {i} of operation '{action}' must be a {Ns}.crmbaseentity object.");
            DemandNoDeepInsert(m, item);
            if (action == DeleteMultiple)
                foreach (var (name, _) in item)
                    if (name != ODataType && name != pk && name != ElasticTables.PartitionId)
                        throw XrmdFaultException.InvalidArgument(
                            $"Target {i} of operation '{action}' has the property '{name}': only {pk} and {ElasticTables.PartitionId} identify the row to delete.");
            var row = ActionController.ReadRecord(action, TargetsParameter, item, store, defaultTable: null);
            if (row.LogicalName != m.LogicalName)
                throw XrmdFaultException.InvalidArgument(
                    $"Target {i} of operation '{action}' is a '{row.LogicalName}' record: the action is bound to '{m.LogicalName}' ({m.EntitySetName}).");
            if (action == DeleteMultiple && row.Id == Guid.Empty)
                throw XrmdFaultException.InvalidArgument($"Target {i} of operation '{action}' must carry its key '{pk}'.");
            rows.Add(row);
        }

        if (action == DeleteMultiple)
        {
            var references = new RecordReferenceCollection();
            foreach (var row in rows)
                references.Add(row.GetValue<string>(ElasticTables.PartitionId) is { } partition
                    ? new RecordReference { LogicalName = m.LogicalName!, Id = row.Id, KeyAttributes = RecordKey(pk, row.Id, partition) }
                    : new RecordReference { LogicalName = m.LogicalName!, Id = row.Id });
            return references;
        }
        if (action == UpdateMultiple)
            foreach (var row in rows)
                if (row.Id != Guid.Empty && row.GetValue<string>(ElasticTables.PartitionId) is { } partition)
                    row.KeyAttributes = RecordKey(pk, row.Id, partition);
        return new RecordCollection { EntityName = m.LogicalName, Records = [.. rows] };
    }

    /// <summary>
    /// The key of an elastic row on the model (<see cref="Xrmd.Model.Records.Record.KeyAttributes"/>,
    /// <see cref="Xrmd.Model.Records.RecordReference.KeyAttributes"/>): its primary id, then <c>partitionid</c>.
    /// </summary>
    internal static Dictionary<string, object?> RecordKey(string pk, Guid id, string partition) =>
        new(StringComparer.Ordinal) { { pk, id }, { ElasticTables.PartitionId, partition } };

    /// <summary>
    /// The <c>partitionId</c> query parameter (any case), null when absent. The value is taken as given, or without its single
    /// quotes when quoted (<c>'p'</c>, a quote inside doubled), as both forms appear in Dataverse examples.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 when given more than once, or not a valid partition id.</exception>
    internal static string? PartitionIdOf(HttpRequest request)
    {
        string? found = null;
        foreach (var (name, values) in request.Query)
        {
            if (!string.Equals(name, ElasticRecordKey.PartitionIdParameter, StringComparison.OrdinalIgnoreCase)) continue;
            if (values.Count != 1 || found is not null)
                throw XrmdFaultException.InvalidArgument($"The query parameter {ElasticRecordKey.PartitionIdParameter} is specified more than once.");
            var value = values[0] ?? "";
            if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'') value = value[1..^1].Replace("''", "'", StringComparison.Ordinal);
            ElasticTables.DemandValidPartitionId(value);
            found = value;
        }
        return found;
    }

    /// <summary>
    /// Copies the session token of a write on an elastic table answered by the organization service's model door, if any, to the
    /// <c>x-ms-session-token</c> header.
    /// </summary>
    internal static void SetSessionToken(HttpContext context, Response response)
    {
        if (response.Results.TryGetValue(ElasticRecords.SessionToken, out var token) && token is string text)
            context.Response.Headers[ElasticRecords.SessionToken] = text;
    }

    /// <summary>
    /// A body that creates related records with a record of an elastic table (a property holding an object or an array that is
    /// not a column: a navigation property with nested records) is refused, as the SDK path refuses <c>RelatedEntities</c>
    /// (ruling E9). A standard table passes: its deep insert is answered as before.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 (<see cref="ElasticWriteRules.DemandNoRelatedEntities"/>).</exception>
    internal static void DemandNoDeepInsert(TableDefinition m, JsonObject body)
    {
        if (!ElasticTables.IsElastic(m)) return;
        var columns = (m.Attributes ?? []).Select(a => a.LogicalName).ToHashSet(StringComparer.Ordinal);
        var related = new Xrmd.Model.Records.Record(m.LogicalName!);
        foreach (var (name, node) in body)
            if (!name.Contains('@') && node is JsonObject or JsonArray && !columns.Contains(name))
                related.RelatedRecords[new Xrmd.Model.Records.RelationshipName(name, null)] = new Xrmd.Model.Records.RecordCollection();
        ElasticWriteRules.DemandNoRelatedEntities(related);
    }
}
