using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Model.Messages;
using Xrmd.WebApi;

namespace Xrmd.Mcp.Tools;

/// <summary>
/// <c>create_record</c>, <c>update_record</c>, <c>delete_record</c>: the Web API's POST/PATCH/DELETE on a table, through
/// <see cref="OrganizationService"/> as the caller (plug-ins, privileges and record access apply). <c>data</c> is read
/// by <see cref="ODataJson.ReadRecord"/>: column values by logical name, lookups as <c>{nav}@odata.bind</c>. The record is written by a
/// model Create or Update through the model door, and deleted by <see cref="OrganizationService.DeleteRecordAsync"/> (S.2h2a, Decision 5).
/// </summary>
[McpServerToolType]
public static class RecordTools
{
    private const string DataDescription =
        "Column values in Web API form, by logical name, e.g. {\"name\":\"Acme\",\"parentaccountid@odata.bind\":\"/accounts(<id>)\"}.";

    [McpServerTool(Name = "create_record", Destructive = false)]
    [Description("Creates a record with the caller's security. Returns {id}.")]
    public static Task<string> CreateRecord(IServiceProvider services,
        [Description("The table's logical name, e.g. account.")] string table,
        [Description(DataDescription)] JsonElement data, CancellationToken cancellationToken) =>
        McpCall.ToolAsync(services, async (request, _) =>
        {
            var store = request.GetRequiredService<IMetadataStore>();
            var record = ODataJson.ReadRecord(McpCall.Data(data), McpCall.Table(store, table), store);
            var create = new Request { Name = "Create", Parameters = { ["Target"] = record } };
            var id = (Guid)(await request.GetRequiredService<OrganizationService>().ExecuteAsync(create, cancellationToken)).Results["id"]!;
            return new JsonObject { ["id"] = id.ToString() };
        }, cancellationToken);

    [McpServerTool(Name = "update_record", Destructive = true, Idempotent = true)]
    [Description("Updates the given columns of a record with the caller's security. Returns {id}.")]
    public static Task<string> UpdateRecord(IServiceProvider services,
        [Description("The table's logical name, e.g. account.")] string table,
        [Description("The record's id (GUID).")] string id,
        [Description(DataDescription)] JsonElement data, CancellationToken cancellationToken) =>
        McpCall.ToolAsync(services, async (request, _) =>
        {
            var store = request.GetRequiredService<IMetadataStore>();
            var key = McpCall.Id(id);
            var record = ODataJson.ReadRecord(McpCall.Data(data), McpCall.Table(store, table), store);
            record.Id = key;
            var update = new Request { Name = "Update", Parameters = { ["Target"] = record } };
            await request.GetRequiredService<OrganizationService>().ExecuteAsync(update, cancellationToken);
            return new JsonObject { ["id"] = key.ToString() };
        }, cancellationToken);

    [McpServerTool(Name = "delete_record", Destructive = true)]
    [Description("Deletes a record with the caller's security. Returns {id}.")]
    public static Task<string> DeleteRecord(IServiceProvider services,
        [Description("The table's logical name, e.g. account.")] string table,
        [Description("The record's id (GUID).")] string id, CancellationToken cancellationToken) =>
        McpCall.ToolAsync(services, async (request, _) =>
        {
            var m = McpCall.Table(request.GetRequiredService<IMetadataStore>(), table);
            var key = McpCall.Id(id);
            await request.GetRequiredService<OrganizationService>().DeleteRecordAsync(m.LogicalName!, key, cancellationToken);
            return new JsonObject { ["id"] = key.ToString() };
        }, cancellationToken);
}
