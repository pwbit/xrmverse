using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.OData.Edm;
using Xrmd.Metadata;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;

namespace Xrmd.WebApi;

/// <summary>
/// The Web API actions bound to <c>systemuser</c> (plan 2.16, ruling A10), each sent as the model request of the same name through
/// the organization service's model door (<see cref="OrganizationService.ExecuteAsync(Request, CancellationToken)"/>; S.2f6c1,
/// Decision 6) so the pipeline and the security checks apply:
/// <c>POST systemusers({id})/Microsoft.Dynamics.CRM.AddUserToRecordTeam</c> and <c>…RemoveUserFromRecordTeam</c> with
/// <c>{"Record":{"@odata.type":"Microsoft.Dynamics.CRM.{table}","{table}id":"…"},"TeamTemplate":{"teamtemplateid":"…"}}</c>:
/// 200 with <c>{"@odata.context":"…$metadata#Microsoft.Dynamics.CRM.{Action}Response","AccessTeamId":"…"}</c>.
/// A missing or untyped <c>Record</c>, a missing id or an unknown top-level parameter is 400; other properties of Record and TeamTemplate are ignored.
/// </summary>
public static class RecordTeamActions
{
    private const string Ns = ODataEdmModelBuilder.Namespace;
    private const string AddName = "AddUserToRecordTeam";
    private const string RemoveName = "RemoveUserFromRecordTeam";

    /// <summary>
    /// The messages the record team actions send through the organization service's model door: each one a message the door takes.
    /// A model request of this file is only ever made by <see cref="DoorRequest"/>.
    /// </summary>
    private enum DoorMessage { AddUserToRecordTeam, RemoveUserFromRecordTeam }

    /// <summary>The model request <paramref name="message"/> with <paramref name="parameters"/>, in their order (S.2f6c1, Decision 5).</summary>
    private static Request DoorRequest(DoorMessage message, ParameterBag parameters) => new Request { Name = message.ToString(), Parameters = parameters };

    public static IEndpointRouteBuilder MapRecordTeamEndpoints(this IEndpointRouteBuilder parent)
    {
        var routes = parent.MapGroup("").RequireOrganizationMember();
        routes.MapPost("/{segment}/" + Ns + "." + AddName, (HttpContext c, IMetadataStore s, OrganizationService o, string segment) =>
            PostAsync(c, s, o, segment, AddName)).InChangeSet();
        routes.MapPost("/{segment}/" + Ns + "." + RemoveName, (HttpContext c, IMetadataStore s, OrganizationService o, string segment) =>
            PostAsync(c, s, o, segment, RemoveName)).InChangeSet();
        return parent;
    }

    private static async Task<IResult> PostAsync(HttpContext context, IMetadataStore store, OrganizationService service, string segment, string action)
    {
        var userId = ParseUser(store, segment);
        var body = await ODataJson.ReadBodyAsync(context.Request, allowEmpty: true);
        var response = await service.ExecuteAsync(ToRequest(action, userId, body, store), context.RequestAborted);
        if (!response.Results.TryGetValue("AccessTeamId", out var value) || value is not Guid team)
            throw new XrmdFaultException(ErrorCodes.Unexpected, $"{action} returned no AccessTeamId.", 500);
        context.Response.Headers["OData-Version"] = "4.0";
        return Results.Json(new JsonObject
        {
            ["@odata.context"] = $"{MetadataController.ServiceRoot(context.Request)}$metadata#{Ns}.{action}Response",
            ["AccessTeamId"] = team,
        });
    }

    /// <summary>
    /// The model request of record team action <paramref name="action"/> for the user <paramref name="userId"/>, as the action sends
    /// it through the organization service's model door: <c>Record</c>, <c>TeamTemplateId</c> and <c>SystemUserId</c>, the parameters
    /// of the SDK request of the same name in their order (S.2f6c1, Decision 5).
    /// </summary>
    /// <exception cref="XrmdFaultException">400 naming the problem: an unknown parameter; <c>Record</c> missing, not an object,
    /// untyped, of a table that does not exist or without its key; <c>TeamTemplate</c> missing, of another type or without its id.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="action"/> is not one of the two record team actions.</exception>
    internal static Request ToRequest(string action, Guid userId, JsonObject body, IMetadataStore store)
    {
        foreach (var (name, _) in body)
            if (name is not ("Record" or "TeamTemplate") && !name.StartsWith('@'))
                throw XrmdFaultException.InvalidArgument(
                    $"The parameter '{name}' in the request payload is not a valid parameter for the operation '{action}'.");
        if (body["Record"] is null)
            throw XrmdFaultException.InvalidArgument($"The parameter 'Record' of operation '{action}' is required.");
        var record = ReadRecord(body["Record"]!, action, store);
        var template = ReadTemplate(body, action);
        return DoorRequest(MessageOf(action), new ParameterBag
        {
            ["Record"] = record,
            ["TeamTemplateId"] = template,
            ["SystemUserId"] = userId,
        });
    }

    /// <summary>The door message of record team action <paramref name="action"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="action"/> is not one of the two record team actions.</exception>
    private static DoorMessage MessageOf(string action) => action switch
    {
        AddName => DoorMessage.AddUserToRecordTeam,
        RemoveName => DoorMessage.RemoveUserFromRecordTeam,
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Not a record team action."),
    };

    private static Guid ParseUser(IMetadataStore store, string segment)
    {
        if (!ODataJson.TrySplitKeySegment(segment, out var setName, out var keyText))
            throw XrmdFaultException.InvalidArgument("The bound action requires a user: 'systemusers(<id>)'.");
        var entity = store.GetTableBySetName(setName)
                     ?? throw new XrmdFaultException(ErrorCodes.ResourceNotFound, $"Resource not found for the segment '{setName}'.", 404);
        if (entity.LogicalName != "systemuser")
            throw new XrmdFaultException(ErrorCodes.ResourceNotFound, $"Resource not found for the segment '{segment}/{Ns}.…': the action is bound to systemuser.", 404);
        return Guid.TryParseExact(keyText, "D", out var id)
            ? id
            : throw XrmdFaultException.InvalidArgument($"Invalid key '{keyText}' for entity set '{setName}': a GUID is expected.");
    }

    /// <summary>The <c>Record</c>: its <c>@odata.type</c> names the table and its primary key the record; other columns are ignored.</summary>
    private static RecordReference ReadRecord(JsonNode node, string action, IMetadataStore store)
    {
        if (node is not JsonObject record)
            throw XrmdFaultException.InvalidArgument($"The parameter 'Record' of operation '{action}' must be an entity ({Ns}.crmbaseentity) object.");
        var type = record["@odata.type"] is JsonValue t && t.TryGetValue<string>(out var typeName) ? typeName.TrimStart('#') : null;
        if (type is null)
            throw XrmdFaultException.InvalidArgument($"The parameter 'Record' of operation '{action}' must carry '@odata.type' naming its entity type.");
        if (type.StartsWith(Ns + ".", StringComparison.Ordinal)) type = type[(Ns.Length + 1)..];
        var table = store.GetTable(type)
                    ?? throw XrmdFaultException.InvalidArgument($"The parameter 'Record' of operation '{action}' names the entity type '{type}', which does not exist.");
        var key = SystemAttributes.PrimaryIdName(table);
        return record[key] is JsonValue v && v.TryGetValue<string>(out var text) && Guid.TryParseExact(text, "D", out var id)
            ? new RecordReference { LogicalName = table.LogicalName!, Id = id }
            : throw XrmdFaultException.InvalidArgument($"The parameter 'Record' of operation '{action}' must carry its key '{key}' as an Edm.Guid.");
    }

    private static Guid ReadTemplate(JsonObject body, string action)
    {
        if (body["TeamTemplate"] is not JsonObject template)
            throw XrmdFaultException.InvalidArgument($"The parameter 'TeamTemplate' of operation '{action}' must be a {Ns}.teamtemplate object.");
        foreach (var (name, value) in template)
        {
            if (name == "@odata.type")
            {
                var type = value is JsonValue t && t.TryGetValue<string>(out var s) ? s.TrimStart('#') : null;
                if (type != Ns + ".teamtemplate")
                    throw XrmdFaultException.InvalidArgument($"The parameter 'TeamTemplate' of operation '{action}' must be a {Ns}.teamtemplate object.");
            }
            // Other properties are ignored: Dataverse accepts a full entity payload.
        }
        return template["teamtemplateid"] is JsonValue v && v.TryGetValue<string>(out var text) && Guid.TryParseExact(text, "D", out var id)
            ? id
            : throw XrmdFaultException.InvalidArgument($"The parameter 'TeamTemplate/teamtemplateid' of operation '{action}' must be an Edm.Guid.");
    }

    /// <summary>Declares the two bound actions and their response complex types in <c>$metadata</c>.</summary>
    internal static void AddOperations(EdmModel model, IReadOnlyDictionary<string, EdmEntityType> entityTypes)
    {
        if (!entityTypes.TryGetValue("systemuser", out var user) || model.FindDeclaredType($"{Ns}.crmbaseentity") is not IEdmEntityType baseEntity) return;
        foreach (var name in new[] { AddName, RemoveName })
        {
            var response = new EdmComplexType(Ns, name + "Response");
            response.AddStructuralProperty("AccessTeamId", EdmPrimitiveTypeKind.Guid, isNullable: false);
            model.AddElement(response);
            var action = new EdmAction(Ns, name, new EdmComplexTypeReference(response, false), isBound: true, entitySetPathExpression: null);
            action.AddParameter("entity", new EdmEntityTypeReference(user, false));
            action.AddParameter("Record", new EdmEntityTypeReference(baseEntity, false));
            action.AddParameter("TeamTemplate", new EdmEntityTypeReference(
                entityTypes.TryGetValue("teamtemplate", out var template) ? template : baseEntity, false));
            model.AddElement(action);
        }
    }
}
