using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.WebApi;

namespace Xrmd.Mcp.Tools;

/// <summary>
/// <c>get_plugin_traces</c> (<c>plugintracelog</c>) and <c>get_async_jobs</c> (<c>asyncoperation</c>): the newest rows
/// first, read by <see cref="OrganizationService"/> as the caller (the caller's read privilege on each table applies); and
/// <c>get_audit_history</c>. The queries, requests and rows are the model's (S.2h2a, Decisions 4 and 5).
/// </summary>
[McpServerToolType]
public static class DiagnosticsTools
{
    private static readonly string[] AsyncJobColumns =
    [
        "asyncoperationid", "name", "operationtype", "messagename", "primaryentitytype", "statecode", "statuscode", "message",
        "friendlymessage", "errorcode", "retrycount", "depth", "correlationid", "regardingobjectid", "owningextensionid",
        "createdon", "startedon", "completedon", "postponeuntil",
    ];

    /// <summary>The <c>asyncoperation</c> status reasons by name (Dataverse's <c>statuscode</c> options).</summary>
    private static readonly Dictionary<string, int> AsyncStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WaitingForResources"] = 0, ["Waiting"] = 10, ["InProgress"] = 20, ["Pausing"] = 21, ["Canceling"] = 22,
        ["Succeeded"] = 30, ["Failed"] = 31, ["Canceled"] = 32,
    };

    [McpServerTool(Name = "get_plugin_traces", ReadOnly = true)]
    [Description("Reads the newest plug-in trace logs (plugintracelog), optionally for one plug-in type name.")]
    public static Task<string> GetPluginTraces(IServiceProvider services,
        [Description("How many traces, newest first: 1 to 500 (default 20).")] int take = 20,
        [Description("Only the traces of this plug-in type (typename, e.g. Acme.Plugins.AccountPlugin).")] string? typeName = null,
        CancellationToken cancellationToken = default) =>
        McpCall.ToolAsync(services, async (request, _) =>
        {
            var query = new RecordQuery
            {
                EntityName = "plugintracelog",
                Columns = new ColumnSelection { AllColumns = true },
                TopCount = McpCall.Take(take),
                Orders = { Descending("createdon") },
            };
            if (!string.IsNullOrWhiteSpace(typeName)) Equal(query, "typename", typeName);
            return await RunAsync(request, query, cancellationToken);
        }, cancellationToken);

    [McpServerTool(Name = "get_async_jobs", ReadOnly = true)]
    [Description("Reads the newest system jobs (asyncoperation), optionally with one status reason: WaitingForResources, Waiting, InProgress, Pausing, Canceling, Succeeded, Failed, Canceled (or its statuscode value).")]
    public static Task<string> GetAsyncJobs(IServiceProvider services,
        [Description("How many jobs, newest first: 1 to 500 (default 20).")] int take = 20,
        [Description("Only the jobs with this status reason (name or statuscode value).")] string? status = null,
        CancellationToken cancellationToken = default) =>
        McpCall.ToolAsync(services, async (request, _) =>
        {
            var m = McpCall.Table(request.GetRequiredService<IMetadataStore>(), "asyncoperation");
            var query = new RecordQuery
            {
                EntityName = "asyncoperation",
                Columns = new ColumnSelection { Columns = [.. AsyncJobColumns.Where(c => m.Attributes!.Any(a => a.LogicalName == c))] },
                TopCount = McpCall.Take(take),
                Orders = { Descending("createdon") },
            };
            if (!string.IsNullOrWhiteSpace(status)) Equal(query, "statuscode", StatusCode(status));
            return await RunAsync(request, query, cancellationToken);
        }, cancellationToken);

    [McpServerTool(Name = "get_audit_history", ReadOnly = true)]
    [Description("Reads the audit history of one record, newest first, as the Web API returns it (RetrieveRecordChangeHistory / RetrieveAttributeChangeHistory): AuditDetailCollection.AuditDetails, each with its OldValue and NewValue, plus an AuditRecord with the entry's id, date, action and user. Needs the audit privileges.")]
    public static Task<string> GetAuditHistory(IServiceProvider services,
        [Description("Logical name of the table of the record.")] string table,
        [Description("Id of the record (a GUID).")] string id,
        [Description("Only the history of this column (logical name).")] string? column = null,
        [Description("How many audit entries, newest first: 1 to 500 (default 20).")] int take = 20,
        CancellationToken cancellationToken = default) =>
        McpCall.ToolAsync(services, async (request, _) =>
        {
            var store = request.GetRequiredService<IMetadataStore>();
            var target = new RecordReference { LogicalName = McpCall.Table(store, table).LogicalName!, Id = McpCall.Id(id) };
            var paging = new QueryPaging { PageNumber = 1, Count = McpCall.Take(take) };
            var message = string.IsNullOrWhiteSpace(column) ? "RetrieveRecordChangeHistory" : "RetrieveAttributeChangeHistory";
            var history = new Request { Name = message, Parameters = { ["Target"] = target, ["PagingInfo"] = paging } };
            if (!string.IsNullOrWhiteSpace(column)) history["AttributeLogicalName"] = column;
            var response = await request.GetRequiredService<OrganizationService>().ExecuteAsync(history, cancellationToken);
            var collection = (AuditEntryCollection)response.Results["AuditDetailCollection"]!;

            var details = new JsonArray();
            foreach (var detail in collection.AuditDetails)
            {
                var json = AuditDetailJson(detail, store);
                if (detail.AuditRecord is { } audit)
                {
                    var user = audit.GetValue<RecordReference>("userid");
                    json["AuditRecord"] = new JsonObject
                    {
                        ["auditid"] = audit.Id.ToString(),
                        ["createdon"] = audit.GetValue<DateTime?>("createdon")?.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                        ["action"] = audit.FormattedValues.TryGetValue("action", out var label) ? label : audit.GetValue<ChoiceValue>("action")?.Value.ToString(CultureInfo.InvariantCulture),
                        ["userid"] = user?.Id.ToString(),
                        ["username"] = user?.Name,
                    };
                }
                details.Add(json);
            }
            return new JsonObject
            {
                ["AuditDetailCollection"] = new JsonObject
                {
                    ["MoreRecords"] = collection.MoreRecords,
                    ["PagingCookie"] = collection.PagingCookie,
                    ["TotalRecordCount"] = collection.TotalRecordCount,
                    ["AuditDetails"] = details,
                },
            };
        }, cancellationToken);

    /// <summary>
    /// An audit entry of a history as the Web API writes it, by
    /// <see cref="AuditEndpoints.ToJson(AuditEntry, IMetadataStore, string, bool)"/> (S.2f6c4a, Decision 7; S.2h2a, Decision 5). Any other
    /// value (a detail that has no model twin) is refused with the exception and text the SDK writer gave the base detail, naming the
    /// value's own type.
    /// </summary>
    internal static JsonObject AuditDetailJson(object? entry, IMetadataStore store)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return AuditEndpoints.ToJson(entry as AuditEntry
            ?? throw new InvalidOperationException($"The audit detail type '{entry.GetType().Name}' has no Web API form in xrmverse."),
            store, "", includeFormattedValues: false);
    }

    private static int StatusCode(string status) =>
        AsyncStatuses.TryGetValue(status.Trim(), out var code) ? code
        : int.TryParse(status, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && AsyncStatuses.ContainsValue(value) ? value
        : throw XrmdFaultException.InvalidArgument(
            $"Unknown asyncoperation status '{status}': use one of {string.Join(", ", AsyncStatuses.Keys)} or its statuscode value.");

    /// <summary>The rows of <paramref name="query"/>, read with the door's model query (S.2h2a, Decisions 3 and 4).</summary>
    private static async Task<JsonNode> RunAsync(IServiceProvider request, RecordQuery query, CancellationToken ct)
    {
        var store = request.GetRequiredService<IMetadataStore>();
        var service = request.GetRequiredService<OrganizationService>();
        var result = await service.RetrieveRecordsAsync(query, ct);
        return new JsonObject
        {
            ["records"] = await McpCall.RecordsAsync(service, result, McpCall.Table(store, query.EntityName), store,
                LinkedTables(query.Links), ct),
        };
    }

    /// <summary>The tables of <paramref name="links"/> and of the links nested in them, at any depth.</summary>
    private static IEnumerable<string> LinkedTables(IEnumerable<QueryLink> links) =>
        links.SelectMany(l => LinkedTables(l.Links).Prepend(l.ToEntityName!));

    /// <summary>A descending order on <paramref name="column"/>.</summary>
    private static QueryOrder Descending(string column) => new() { AttributeName = column, Direction = SortDirection.Descending };

    /// <summary>An <c>Equal</c> condition of <paramref name="query"/>'s criteria on <paramref name="column"/>, with the one value.</summary>
    private static void Equal(RecordQuery query, string column, object value) =>
        query.Criteria!.Conditions.Add(new QueryCondition { AttributeName = column, Operator = FilterOperator.Equal, Values = [value] });
}
