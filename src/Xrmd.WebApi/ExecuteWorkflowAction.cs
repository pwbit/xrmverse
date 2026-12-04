using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.OData.Edm;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;

namespace Xrmd.WebApi;

/// <summary>
/// The Web API action <c>ExecuteWorkflow</c> bound to <c>workflow</c> (plan 2.14, ruling W21), sent as the model request of the same
/// name through the organization service's model door (<see cref="OrganizationService.ExecuteAsync(Request, CancellationToken)"/>;
/// S.2f6c1, Decision 6) so the pipeline and the security checks apply: <c>POST workflows({id})/Microsoft.Dynamics.CRM.ExecuteWorkflow</c>
/// with <c>{"EntityId":"…"}</c>: 200 with <c>{"@odata.context":"…$metadata#Microsoft.Dynamics.CRM.ExecuteWorkflowResponse","Id":"…"}</c>
/// (the job id, or the empty Guid for a real-time workflow). A missing or malformed <c>EntityId</c> or any other parameter is 400.
/// </summary>
public static class ExecuteWorkflowAction
{
    private const string Ns = ODataEdmModelBuilder.Namespace;
    private const string Action = "ExecuteWorkflow";
    private const string EntityId = "EntityId";

    /// <summary>
    /// The message the ExecuteWorkflow action sends through the organization service's model door: a message the door takes. A model
    /// request of this file is only ever made by <see cref="DoorRequest"/>.
    /// </summary>
    private enum DoorMessage { ExecuteWorkflow }

    /// <summary>The model request <paramref name="message"/> with <paramref name="parameters"/>, in their order (S.2f6c1, Decision 5).</summary>
    private static Request DoorRequest(DoorMessage message, ParameterBag parameters) => new Request { Name = message.ToString(), Parameters = parameters };

    public static IEndpointRouteBuilder MapExecuteWorkflowEndpoints(this IEndpointRouteBuilder parent)
    {
        parent.MapGroup("").RequireOrganizationMember().MapPost("/{segment}/" + Ns + "." + Action,
            (HttpContext c, IMetadataStore s, OrganizationService o, string segment) => PostAsync(c, s, o, segment));
        return parent;
    }

    private static async Task<IResult> PostAsync(HttpContext context, IMetadataStore store, OrganizationService service, string segment)
    {
        var workflowId = ParseWorkflow(store, segment);
        var body = await ODataJson.ReadBodyAsync(context.Request, allowEmpty: true);
        // The door reads the answer in, so Id is kept: the job id (or the empty Guid) as before (S.2f6c1).
        var response = await service.ExecuteAsync(ToRequest(workflowId, body), context.RequestAborted);
        if (!response.Results.TryGetValue("Id", out var value) || value is not Guid job)
            throw new XrmdFaultException(ErrorCodes.Unexpected, $"{Action} returned no Id.", 500);
        context.Response.Headers["OData-Version"] = "4.0";
        return Results.Json(new JsonObject
        {
            ["@odata.context"] = $"{MetadataController.ServiceRoot(context.Request)}$metadata#{Ns}.{Action}Response",
            ["Id"] = job,
        });
    }

    /// <summary>
    /// The model request ExecuteWorkflow of the workflow <paramref name="workflowId"/>, as the action sends it through the
    /// organization service's model door: <c>EntityId</c> then <c>WorkflowId</c>, the parameters of the SDK request of the same name
    /// in their order (S.2f6c1, Decision 5).
    /// </summary>
    /// <exception cref="XrmdFaultException">400 naming the problem: a parameter other than <c>EntityId</c>, <c>EntityId</c> missing
    /// or not an Edm.Guid.</exception>
    internal static Request ToRequest(Guid workflowId, JsonObject body)
    {
        foreach (var (name, _) in body)
            if (name != EntityId && !name.StartsWith('@'))
                throw XrmdFaultException.InvalidArgument(
                    $"The parameter '{name}' in the request payload is not a valid parameter for the operation '{Action}'.");
        var entityId = body[EntityId] is JsonValue v && v.TryGetValue<string>(out var text) && Guid.TryParseExact(text, "D", out var id)
            ? id
            : throw XrmdFaultException.InvalidArgument($"The parameter '{EntityId}' of operation '{Action}' is required and must be an Edm.Guid.");
        return DoorRequest(DoorMessage.ExecuteWorkflow, new ParameterBag { [EntityId] = entityId, ["WorkflowId"] = workflowId });
    }

    private static Guid ParseWorkflow(IMetadataStore store, string segment)
    {
        if (!ODataJson.TrySplitKeySegment(segment, out var setName, out var keyText))
            throw XrmdFaultException.InvalidArgument("The bound action requires a process: 'workflows(<id>)'.");
        var entity = store.GetTableBySetName(setName)
                     ?? throw new XrmdFaultException(ErrorCodes.ResourceNotFound, $"Resource not found for the segment '{setName}'.", 404);
        if (entity.LogicalName != WorkflowSchema.Table)
            throw new XrmdFaultException(ErrorCodes.ResourceNotFound,
                $"Resource not found for the segment '{segment}/{Ns}.{Action}': the action is bound to workflow.", 404);
        return Guid.TryParseExact(keyText, "D", out var id)
            ? id
            : throw XrmdFaultException.InvalidArgument($"Invalid key '{keyText}' for entity set '{setName}': a GUID is expected.");
    }

    /// <summary>Declares the bound action and its response complex type in <c>$metadata</c>.</summary>
    internal static void AddOperations(EdmModel model, IReadOnlyDictionary<string, EdmEntityType> entityTypes)
    {
        if (!entityTypes.TryGetValue(WorkflowSchema.Table, out var workflow)) return;
        var response = new EdmComplexType(Ns, Action + "Response");
        response.AddStructuralProperty("Id", EdmPrimitiveTypeKind.Guid, isNullable: false);
        model.AddElement(response);
        var operation = new EdmAction(Ns, Action, new EdmComplexTypeReference(response, false), isBound: true, entitySetPathExpression: null);
        operation.AddParameter("entity", new EdmEntityTypeReference(workflow, false));
        operation.AddParameter(EntityId, EdmCoreModel.Instance.GetGuid(false));
        model.AddElement(operation);
    }
}
