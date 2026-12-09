using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OData.Edm.Csdl;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Workflows;
using Xrmd.Security;
using Xrmd.Solution;

namespace Xrmd.WebApi;

/// <summary>
/// <c>$metadata</c> and <c>EntityDefinitions</c> of the Web API (minimal API endpoints, mapped on the
/// <c>/api/data/v9.2</c> group):
/// <list type="bullet">
/// <item><c>GET $metadata</c>: CSDL of <see cref="ODataEdmModelBuilder"/>.</item>
/// <item><c>GET EntityDefinitions</c> with <c>$select</c>, <c>$filter=LogicalName eq 'x'</c>, <c>$expand=Attributes</c>.</item>
/// <item><c>GET EntityDefinitions(LogicalName='x')</c> or <c>EntityDefinitions({MetadataId})</c>, and <c>.../Attributes</c>.</item>
/// <item><c>GET EntityDefinitions(...)/Attributes(LogicalName='y')</c> or <c>Attributes({MetadataId})</c>, optionally cast
/// (<c>.../Microsoft.Dynamics.CRM.PicklistAttributeMetadata</c>), with <c>$select</c> and <c>$expand=OptionSet,GlobalOptionSet</c>.</item>
/// <item><c>GET GlobalOptionSetDefinitions</c> with <c>$select</c>, and <c>GlobalOptionSetDefinitions(Name='x')</c> or
/// <c>GlobalOptionSetDefinitions({MetadataId})</c>.</item>
/// <item><c>POST EntityDefinitions</c> (the primary name is the attribute with <c>IsPrimaryName: true</c>) and
/// <c>POST EntityDefinitions(...)/Attributes</c>: 204 with <c>OData-EntityId</c>; they require <c>prvCreateEntity</c> and
/// <c>prvCreateAttribute</c> (403 PrivilegeDenied), ignore the server-owned properties (<c>IsIntersect</c>, <c>IsManaged</c>,
/// ...) and refuse a <c>SchemaName</c> already used by another entity, ignoring case (400). The created entity or attribute
/// is recorded in the <c>Default</c> solution and in the <c>MSCRM.SolutionUniqueName</c> solution (404 when it does not
/// exist), in the transaction that creates it.</item>
/// <item><c>GET RelationshipDefinitions</c> and <c>RelationshipDefinitions(SchemaName='x')</c> or
/// <c>RelationshipDefinitions({MetadataId})</c>.</item>
/// <item>Through <see cref="MetadataOperations"/> (its privileges, 404/412, the components a delete must not orphan):
/// <c>POST RelationshipDefinitions</c> (a <c>ManyToManyRelationshipMetadata</c>, or a <c>OneToManyRelationshipMetadata</c>
/// with its <c>Lookup</c>) and <c>POST GlobalOptionSetDefinitions</c>: 204 with <c>OData-EntityId</c>; <c>PUT</c> of
/// <c>EntityDefinitions(...)</c> and <c>EntityDefinitions(...)/Attributes(...)</c> (the body's <c>LogicalName</c>, when
/// given, is the URL's); <c>DELETE</c> of <c>EntityDefinitions(...)</c>, <c>EntityDefinitions(...)/Attributes(...)</c>,
/// <c>RelationshipDefinitions(...)</c> and <c>GlobalOptionSetDefinitions(...)</c>: 204. The
/// <c>MSCRM.SolutionUniqueName</c> header becomes the message's <c>SolutionUniqueName</c>.</item>
/// </list>
/// Metadata JSON is written by <see cref="MetadataJson"/>, with <c>@odata.type</c> values prefixed by <c>#</c>;
/// request bodies accept <c>@odata.type</c> with or without <c>#</c>, anywhere in the object.
/// </summary>
public static partial class MetadataController
{
    public const string ServiceRootPath = "/api/data/v9.2/";
    private const string JsonContentType = "application/json; odata.metadata=minimal";
    private const string EntityDefinitions = "EntityDefinitions";
    private const string AttributesSegment = "Attributes";
    private const string GlobalOptionSetDefinitions = "GlobalOptionSetDefinitions";
    private const string RelationshipDefinitions = "RelationshipDefinitions";
    private const string SolutionHeader = "MSCRM.SolutionUniqueName";

    /// <param name="parent">The <c>/api/data/v9.2</c> route group.</param>
    /// <remarks>Every endpoint requires the caller to map to a <c>systemuser</c> (403 NotMemberOfOrganization otherwise).</remarks>
    public static IEndpointRouteBuilder MapMetadataEndpoints(this IEndpointRouteBuilder parent)
    {
        var routes = parent.MapGroup("").RequireOrganizationMember();
        routes.MapGet("/$metadata", GetMetadata);
        routes.MapGet("/" + EntityDefinitions, ListEntities);
        routes.MapGet("/" + EntityDefinitions + "({key})", GetEntity);
        routes.MapGet("/" + EntityDefinitions + "({key})/Keys", ListKeys);
        routes.MapGet("/" + EntityDefinitions + "({key})/" + AttributesSegment, ListAttributes);
        routes.MapGet("/" + EntityDefinitions + "({key})/" + AttributesSegment + "({attributeKey})",
            (HttpContext context, IMetadataStore store, string key, string attributeKey) => GetAttribute(context, store, key, attributeKey, null));
        routes.MapGet("/" + EntityDefinitions + "({key})/" + AttributesSegment + "({attributeKey})/{cast}", GetAttribute);
        routes.MapGet("/" + GlobalOptionSetDefinitions, ListOptionSets);
        routes.MapGet("/" + GlobalOptionSetDefinitions + "({key})", GetOptionSet);
        routes.MapPost("/" + EntityDefinitions, CreateEntityAsync);
        routes.MapPost("/" + EntityDefinitions + "({key})/" + AttributesSegment, CreateAttributeAsync);
        routes.MapGet("/" + RelationshipDefinitions, ListRelationships);
        routes.MapGet("/" + RelationshipDefinitions + "({key})", GetRelationship);
        routes.MapPost("/" + RelationshipDefinitions, CreateRelationshipAsync);
        routes.MapPost("/" + GlobalOptionSetDefinitions, CreateOptionSetAsync);
        routes.MapPost("/" + CustomerColumns.CreateMessage, CreateCustomerRelationshipsAsync);
        routes.MapPut("/" + EntityDefinitions + "({key})", UpdateEntityAsync);
        routes.MapPut("/" + EntityDefinitions + "({key})/" + AttributesSegment + "({attributeKey})", UpdateAttributeAsync);
        routes.MapDelete("/" + EntityDefinitions + "({key})", DeleteEntityAsync);
        routes.MapDelete("/" + EntityDefinitions + "({key})/" + AttributesSegment + "({attributeKey})", DeleteAttributeAsync);
        routes.MapDelete("/" + RelationshipDefinitions + "({key})", DeleteRelationshipAsync);
        routes.MapDelete("/" + GlobalOptionSetDefinitions + "({key})", DeleteOptionSetAsync);
        return parent;
    }

    private static async Task<IResult> GetMetadata(HttpContext context, ODataEdmModelBuilder builder, CustomApiRegistry customApis)
    {
        // Load the committed custom APIs and activated XAML actions first: Build reads the loaded snapshots without waiting.
        await customApis.AllAsync(context.RequestAborted);
        if (context.RequestServices.GetService<IActivatedActions>() is { } actions) await actions.GetAsync(context.RequestAborted);
        var model = builder.Build();
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
        {
            if (!CsdlWriter.TryWriteCsdl(model, writer, CsdlTarget.OData, out var errors))
                throw new InvalidOperationException("CSDL generation failed: " + string.Join("; ", errors.Select(e => e.ErrorMessage)));
        }
        context.Response.Headers["OData-Version"] = "4.0";
        return Results.Bytes(stream.ToArray(), "application/xml");
    }

    private static IResult ListEntities(HttpContext context, IMetadataStore store)
    {
        var query = ReadQuery(context.Request);
        IEnumerable<TableDefinition> entities = store.GetAllTables();
        if (context.Request.Query["$filter"].ToString() is { Length: > 0 } filter)
        {
            var match = LogicalNameFilter().Match(filter);
            if (!match.Success)
                throw XrmdFaultException.InvalidArgument($"Unsupported $filter '{filter}': only LogicalName eq '<name>' is supported.");
            entities = entities.Where(e => e.LogicalName == match.Groups[1].Value.Replace("''", "'"));
        }

        var value = new JsonArray(entities.Select(e => (JsonNode)ToJson(ExportedSettings.Entity(store, e, query.ExpandAttributes), query)).ToArray());
        var odataContext = ServiceRoot(context.Request) + "$metadata#" + EntityDefinitions + SelectClause(query.Select);
        return Json(context, new JsonObject { ["@odata.context"] = odataContext, ["value"] = value });
    }

    private static IResult GetEntity(HttpContext context, IMetadataStore store, string key)
    {
        var query = ReadQuery(context.Request);
        var json = ToJson(ExportedSettings.Entity(store, FindEntity(store, key), query.ExpandAttributes), query);
        var odataContext = ServiceRoot(context.Request) + "$metadata#" + EntityDefinitions + SelectClause(query.Select) + "/$entity";
        return Json(context, Prepend("@odata.context", odataContext, json));
    }

    /// <summary>The alternate keys of a table: the one an elastic table reports, none for a standard one.</summary>
    private static IResult ListKeys(HttpContext context, IMetadataStore store, string key)
    {
        var entity = FindEntity(store, key);
        var select = SplitList(context.Request.Query["$select"].ToString());
        var value = new JsonArray((ExportedSettings.Entity(store, entity, attributes: false).Keys ?? [])
            .Select(k => (JsonNode)Project(JsonSerializer.SerializeToNode(k, MetadataJson.Options)!.AsObject(), select)).ToArray());
        var odataContext = $"{ServiceRoot(context.Request)}$metadata#{EntityDefinitions}('{entity.LogicalName}')/Keys";
        return Json(context, new JsonObject { ["@odata.context"] = odataContext, ["value"] = value });
    }

    private static IResult ListAttributes(HttpContext context, IMetadataStore store, string key)
    {
        var entity = FindEntity(store, key);
        var select = SplitList(context.Request.Query["$select"].ToString());
        var value = new JsonArray((entity.Attributes ?? [])
            .Select(a => (JsonNode)AttributeToJson(ExportedSettings.Attribute(store, entity.LogicalName!, a), select)).ToArray());
        var odataContext = $"{ServiceRoot(context.Request)}$metadata#{EntityDefinitions}('{entity.LogicalName}')/{AttributesSegment}";
        return Json(context, new JsonObject { ["@odata.context"] = odataContext, ["value"] = value });
    }

    private static IResult GetAttribute(HttpContext context, IMetadataStore store, string key, string attributeKey, string? cast)
    {
        var entity = FindEntity(store, key);
        var attribute = FindAttribute(entity, attributeKey);
        if (cast is not null) MetadataWireNames.EnsureCast(attribute, cast);

        var json = AttributeToJson(ExportedSettings.Attribute(store, entity.LogicalName!, attribute), SplitList(context.Request.Query["$select"].ToString()));
        var optionSet = attribute switch
        {
            ChoiceColumnBase e => (ChoiceSetBase?)e.OptionSet,
            BooleanColumn b => b.OptionSet,
            _ => null,
        };
        foreach (var name in SplitList(context.Request.Query["$expand"].ToString()))
        {
            json[name] = name switch
            {
                "OptionSet" when attribute is ChoiceColumnBase or BooleanColumn =>
                    optionSet is null ? null : OptionSetToJson(optionSet),
                "GlobalOptionSet" when attribute is ChoiceColumnBase or BooleanColumn =>
                    optionSet?.IsGlobal == true ? OptionSetToJson(optionSet) : null,
                _ => throw XrmdFaultException.InvalidArgument(
                    $"Unsupported $expand '{name}': only OptionSet and GlobalOptionSet of an option set attribute are supported."),
            };
        }

        var odataContext = $"{ServiceRoot(context.Request)}$metadata#{EntityDefinitions}('{entity.LogicalName}')/{AttributesSegment}" +
                           (cast is null ? "" : $"({cast})") + "/$entity";
        return Json(context, Prepend("@odata.context", odataContext, json));
    }

    private static IResult ListOptionSets(HttpContext context, IMetadataStore store)
    {
        var select = SplitList(context.Request.Query["$select"].ToString());
        var value = new JsonArray(store.GetAllChoiceSets().Select(o => (JsonNode)Project(OptionSetToJson(o), select)).ToArray());
        var odataContext = ServiceRoot(context.Request) + "$metadata#" + GlobalOptionSetDefinitions + SelectClause(select);
        return Json(context, new JsonObject { ["@odata.context"] = odataContext, ["value"] = value });
    }

    private static IResult GetOptionSet(HttpContext context, IMetadataStore store, string key)
    {
        var select = SplitList(context.Request.Query["$select"].ToString());
        var json = Project(OptionSetToJson(FindOptionSet(store, key)), select);
        var odataContext = ServiceRoot(context.Request) + "$metadata#" + GlobalOptionSetDefinitions + SelectClause(select) + "/$entity";
        return Json(context, Prepend("@odata.context", odataContext, json));
    }

    /// <summary>The option set as <see cref="ChoiceSetBase"/> (so with its <c>@odata.type</c>, prefixed by <c>#</c>).</summary>
    private static JsonObject OptionSetToJson(ChoiceSetBase optionSet)
    {
        var json = JsonSerializer.SerializeToNode(optionSet, MetadataJson.Options)!.AsObject();
        PrefixODataTypes(json);
        return json;
    }

    private static IResult ListRelationships(HttpContext context, IMetadataStore store)
    {
        var select = SplitList(context.Request.Query["$select"].ToString());
        var all = store.GetManyToManyDefinitions().Cast<RelationshipDefinition>().Concat(store.GetOneToManyDefinitions())
            .OrderBy(r => r.SchemaName, StringComparer.OrdinalIgnoreCase);
        var value = new JsonArray(all.Select(r => (JsonNode)Project(RelationshipToJson(r), select)).ToArray());
        var odataContext = ServiceRoot(context.Request) + "$metadata#" + RelationshipDefinitions + SelectClause(select);
        return Json(context, new JsonObject { ["@odata.context"] = odataContext, ["value"] = value });
    }

    private static IResult GetRelationship(HttpContext context, IMetadataStore store, string key)
    {
        var select = SplitList(context.Request.Query["$select"].ToString());
        var json = Project(RelationshipToJson(FindRelationship(store, key)), select);
        var odataContext = ServiceRoot(context.Request) + "$metadata#" + RelationshipDefinitions + SelectClause(select) + "/$entity";
        return Json(context, Prepend("@odata.context", odataContext, json));
    }

    /// <summary>The relationship as <see cref="RelationshipDefinition"/> (so with its <c>@odata.type</c>).</summary>
    private static JsonObject RelationshipToJson(RelationshipDefinition relationship) =>
        JsonSerializer.SerializeToNode(relationship, MetadataJson.Options)!.AsObject();

    /// <summary>
    /// <c>POST RelationshipDefinitions</c>: CreateManyToMany for a <c>ManyToManyRelationshipMetadata</c> (the intersect
    /// entity named by <c>IntersectEntityName</c>, else by the SchemaName), CreateOneToMany for a
    /// <c>OneToManyRelationshipMetadata</c> whose <c>Lookup</c> is a <c>LookupAttributeMetadata</c>.
    /// </summary>
    private static async Task<IResult> CreateRelationshipAsync(HttpContext context, CallerResolver callers, MetadataOperations operations)
    {
        JsonObject? lookupJson = null;
        var relationship = await MetadataBodies.ReadAsync<RelationshipDefinition>(context.Request, body =>
        {
            lookupJson = body["Lookup"] as JsonObject;
            body.Remove("Lookup");
            body.Remove(nameof(RelationshipDefinition.MetadataId));
        });

        var (request, idName) = RelationshipRequest(relationship, lookupJson);
        var response = await ExecuteAsync(context, callers, operations, request);
        return NoContentWithEntityId(context, $"{RelationshipDefinitions}({(Guid)response.Results[idName]!})");
    }

    /// <summary>
    /// The request of <c>POST RelationshipDefinitions</c> for the read <paramref name="relationship"/> and its <c>Lookup</c>
    /// (<paramref name="lookupJson"/>, normalized), before the <c>MSCRM.SolutionUniqueName</c> header, with the name of the result
    /// holding the new id: the keys of the message's request, in their order, with the model values (S.2f6d2, Decision 5).
    /// </summary>
    /// <exception cref="XrmdFaultException">400 InvalidArgument: no <c>Lookup</c> for a one-to-many, a <c>Lookup</c> that is no
    /// <c>LookupAttributeMetadata</c>, or a body of another type.</exception>
    internal static (Request Request, string IdName) RelationshipRequest(RelationshipDefinition relationship, JsonObject? lookupJson)
    {
        switch (relationship)
        {
            case ManyToManyRelationship manyToMany:
            {
                var request = new Request { Name = "CreateManyToMany" };
                request["IntersectEntitySchemaName"] = manyToMany.IntersectEntityName ?? manyToMany.SchemaName;
                request["ManyToManyRelationship"] = manyToMany;
                return (request, "ManyToManyRelationshipId");
            }
            case OneToManyRelationship oneToMany:
            {
                if (lookupJson is null)
                    throw XrmdFaultException.InvalidArgument("A OneToManyRelationshipMetadata needs its Lookup (a LookupAttributeMetadata).");
                RemoveServerOwnedAttributeProperties(lookupJson);
                if (MetadataBodies.Deserialize<ColumnDefinition>(lookupJson) is not LookupColumn lookup)
                    throw XrmdFaultException.InvalidArgument("Lookup must be a Microsoft.Dynamics.CRM.LookupAttributeMetadata.");
                var request = new Request { Name = "CreateOneToMany" };
                request["Lookup"] = lookup;
                request["OneToManyRelationship"] = oneToMany;
                return (request, "RelationshipId");
            }
            default:
                throw XrmdFaultException.InvalidArgument(
                    "The body must be a Microsoft.Dynamics.CRM.ManyToManyRelationshipMetadata or OneToManyRelationshipMetadata (@odata.type).");
        }
    }

    /// <summary>
    /// <c>POST CreateCustomerRelationships</c> (the Dataverse action): <c>{ "Lookup": {...}, "OneToManyRelationships": [{...}, {...}],
    /// "SolutionUniqueName": "..." }</c> becomes the message of the same name, so its privileges, checks and refusals are the
    /// organization service's. Answers 200 with <c>{ AttributeId, RelationshipIds }</c>. <c>@odata.type</c> of the lookup and of each
    /// relationship may be left out (LookupAttributeMetadata and OneToManyRelationshipMetadata); the lookup may also be typed
    /// <c>ComplexLookupAttributeMetadata</c>, the action's own parameter type. A lookup with a SchemaName and no LogicalName gets
    /// the SchemaName in lower case as its LogicalName, as Dataverse does.
    /// </summary>
    private static async Task<IResult> CreateCustomerRelationshipsAsync(HttpContext context, CallerResolver callers, MetadataOperations operations)
    {
        var request = CustomerRelationshipsRequest(await ODataJson.ReadBodyAsync(context.Request));
        var response = await ExecuteAsync(context, callers, operations, request);
        return ODataJson.Result(context, new JsonObject
        {
            ["@odata.context"] = $"{ServiceRoot(context.Request)}$metadata#Microsoft.Dynamics.CRM.CreateCustomerRelationshipsResponse",
            ["AttributeId"] = (Guid)response.Results["AttributeId"]!,
            ["RelationshipIds"] = new JsonArray(((Guid[])response.Results["RelationshipIds"]!).Select(id => (JsonNode)JsonValue.Create(id)).ToArray()),
        });
    }

    /// <summary>The Web API type of the <c>Lookup</c> parameter of <c>CreateCustomerRelationships</c>.</summary>
    private const string ComplexLookupType = "ComplexLookupAttributeMetadata";

    /// <summary>
    /// The request of <c>POST CreateCustomerRelationships</c> for its <paramref name="body"/>, before the <c>MSCRM.SolutionUniqueName</c>
    /// header: <c>Lookup</c> (a <see cref="LookupColumn"/>), <c>OneToManyRelationships</c> (a <see cref="OneToManyRelationship"/> array),
    /// then the body's <c>SolutionUniqueName</c> when it gives one, whatever the body's order (S.2f6d2, Decision 5).
    /// </summary>
    /// <exception cref="XrmdFaultException">400 InvalidArgument: a parameter that is missing, of the wrong type or unknown.</exception>
    internal static Request CustomerRelationshipsRequest(JsonObject body)
    {
        // The message's two parameters hold their places from the start, as in the message's request (S.2f6d2, Decision 5).
        var request = new Request { Name = CustomerColumns.CreateMessage };
        request["Lookup"] = null;
        request["OneToManyRelationships"] = null;
        LookupColumn? lookup = null;
        OneToManyRelationship[]? relationships = null;
        foreach (var (name, node) in body)
        {
            if (name.StartsWith('@')) continue;
            switch (name)
            {
                case "Lookup":
                    if (node is not JsonObject lookupJson)
                        throw XrmdFaultException.InvalidArgument("Lookup must be a Microsoft.Dynamics.CRM.LookupAttributeMetadata object.");
                    var typed = MetadataBodies.Typed(lookupJson, "LookupAttributeMetadata");
                    // The action's parameter type is ComplexLookupAttributeMetadata (Learn's example names it): the same properties.
                    if (typed[MetadataJson.ODataTypeProperty] is JsonValue type && type.TryGetValue<string>(out var typeName)
                        && typeName.TrimStart('#') == MetadataJson.ODataTypePrefix + ComplexLookupType)
                        typed[MetadataJson.ODataTypeProperty] = MetadataJson.ODataTypePrefix + "LookupAttributeMetadata";
                    RemoveServerOwnedAttributeProperties(typed);
                    lookup = MetadataBodies.Deserialize<ColumnDefinition>(typed) as LookupColumn
                             ?? throw XrmdFaultException.InvalidArgument("Lookup must be a Microsoft.Dynamics.CRM.LookupAttributeMetadata.");
                    request["Lookup"] = lookup;
                    break;
                case "OneToManyRelationships":
                    if (node is not JsonArray items)
                        throw XrmdFaultException.InvalidArgument("OneToManyRelationships must be a Collection(Microsoft.Dynamics.CRM.OneToManyRelationshipMetadata).");
                    relationships = items.Select(item =>
                    {
                        if (item is not JsonObject relationshipJson)
                            throw XrmdFaultException.InvalidArgument("OneToManyRelationships must hold OneToManyRelationshipMetadata objects.");
                        var relationship = MetadataBodies.Typed(relationshipJson, "OneToManyRelationshipMetadata");
                        relationship.Remove(nameof(RelationshipDefinition.MetadataId));
                        return MetadataBodies.Deserialize<RelationshipDefinition>(relationship) as OneToManyRelationship
                               ?? throw XrmdFaultException.InvalidArgument("OneToManyRelationships must hold OneToManyRelationshipMetadata objects.");
                    }).ToArray();
                    request["OneToManyRelationships"] = relationships;
                    break;
                case "SolutionUniqueName":
                    request["SolutionUniqueName"] = node is JsonValue v && v.TryGetValue<string>(out var solution)
                        ? solution
                        : throw XrmdFaultException.InvalidArgument("SolutionUniqueName must be a string.");
                    break;
                default:
                    throw XrmdFaultException.InvalidArgument(
                        $"The parameter '{name}' in the request payload is not a valid parameter for the operation '{CustomerColumns.CreateMessage}'.");
            }
        }
        if (lookup is null)
            throw XrmdFaultException.InvalidArgument("The parameter 'Lookup' of the operation 'CreateCustomerRelationships' is required.");
        // Dataverse derives the logical name from the SchemaName when the body gives only the latter (Learn's example does).
        if (string.IsNullOrEmpty(lookup.LogicalName) && !string.IsNullOrEmpty(lookup.SchemaName))
            lookup.LogicalName = lookup.SchemaName.ToLowerInvariant();
        if (relationships is null)
            throw XrmdFaultException.InvalidArgument("The parameter 'OneToManyRelationships' of the operation 'CreateCustomerRelationships' is required.");
        return request;
    }

    private static async Task<IResult> CreateOptionSetAsync(HttpContext context, CallerResolver callers, MetadataOperations operations)
    {
        var optionSet = await MetadataBodies.ReadAsync<ChoiceSetBase>(context.Request, body => body.Remove(nameof(ChoiceSetBase.MetadataId)));
        var request = new Request { Name = "CreateOptionSet" };
        request["OptionSet"] = optionSet;
        var response = await ExecuteAsync(context, callers, operations, request);
        return NoContentWithEntityId(context, $"{GlobalOptionSetDefinitions}({(Guid)response.Results["OptionSetId"]!})");
    }

    private static async Task<IResult> UpdateEntityAsync(HttpContext context, IMetadataStore store, CallerResolver callers,
        MetadataOperations operations, string key)
    {
        var current = FindEntity(store, key);
        var entity = await MetadataBodies.ReadAsync<TableDefinition>(context.Request, body => body.Remove(nameof(TableDefinition.Attributes)));
        entity.LogicalName = SameName(entity.LogicalName, current.LogicalName!, "entity");
        // The keys of the message's request, in its order: MergeLabels false, as the request's default (S.2f6d2, Decision 5).
        var request = new Request { Name = "UpdateEntity" };
        request["Entity"] = entity;
        request["MergeLabels"] = false;
        await ExecuteAsync(context, callers, operations, request);
        return NoContent(context);
    }

    private static async Task<IResult> UpdateAttributeAsync(HttpContext context, IMetadataStore store, CallerResolver callers,
        MetadataOperations operations, string key, string attributeKey)
    {
        var entity = FindEntity(store, key);
        var current = FindAttribute(entity, attributeKey);
        var attribute = await MetadataBodies.ReadAsync<ColumnDefinition>(context.Request, RemoveServerOwnedAttributeProperties);
        attribute.LogicalName = SameName(attribute.LogicalName, current.LogicalName!, "attribute");
        // The keys of the message's request, in its order: MergeLabels false, as the request's default (S.2f6d2, Decision 5).
        var request = new Request { Name = "UpdateAttribute" };
        request["Attribute"] = attribute;
        request["EntityName"] = entity.LogicalName;
        request["MergeLabels"] = false;
        await ExecuteAsync(context, callers, operations, request);
        return NoContent(context);
    }

    /// <summary>The URL's name, when the body names the same component or none (400 otherwise).</summary>
    private static string SameName(string? bodyName, string urlName, string kind) =>
        bodyName is null || bodyName == urlName
            ? urlName
            : throw XrmdFaultException.InvalidArgument($"The body names {kind} '{bodyName}', the URL {kind} '{urlName}'.");

    private static async Task<IResult> DeleteEntityAsync(HttpContext context, IMetadataStore store, CallerResolver callers,
        MetadataOperations operations, string key)
    {
        var entity = FindEntity(store, key);
        var request = new Request { Name = "DeleteEntity" };
        request["LogicalName"] = entity.LogicalName;
        await ExecuteAsync(context, callers, operations, request);
        return NoContent(context);
    }

    private static async Task<IResult> DeleteAttributeAsync(HttpContext context, IMetadataStore store, CallerResolver callers,
        MetadataOperations operations, string key, string attributeKey)
    {
        var entity = FindEntity(store, key);
        var attribute = FindAttribute(entity, attributeKey);
        // The keys of the message's request, in its order (S.2f6d2, Decision 5).
        var request = new Request { Name = "DeleteAttribute" };
        request["LogicalName"] = attribute.LogicalName;
        request["EntityLogicalName"] = entity.LogicalName;
        await ExecuteAsync(context, callers, operations, request);
        return NoContent(context);
    }

    private static async Task<IResult> DeleteRelationshipAsync(HttpContext context, IMetadataStore store, CallerResolver callers,
        MetadataOperations operations, string key)
    {
        var relationship = FindRelationship(store, key);
        var request = new Request { Name = "DeleteRelationship" };
        request["Name"] = relationship.SchemaName;
        await ExecuteAsync(context, callers, operations, request);
        return NoContent(context);
    }

    private static async Task<IResult> DeleteOptionSetAsync(HttpContext context, IMetadataStore store, CallerResolver callers,
        MetadataOperations operations, string key)
    {
        var optionSet = FindOptionSet(store, key);
        var request = new Request { Name = "DeleteOptionSet" };
        request["Name"] = optionSet.Name;
        await ExecuteAsync(context, callers, operations, request);
        return NoContent(context);
    }

    /// <summary>The <c>MSCRM.SolutionUniqueName</c> header; null when absent or empty.</summary>
    private static string? SolutionUniqueName(HttpContext context) =>
        context.Request.Headers[SolutionHeader].ToString() is { Length: > 0 } solution ? solution : null;

    /// <summary>
    /// Runs a metadata message as the caller on the model entry; the <c>MSCRM.SolutionUniqueName</c> header is its
    /// <c>SolutionUniqueName</c>, set last through the indexer, so a key the body gave keeps its place (S.2f6d2, Decision 5).
    /// </summary>
    private static async Task<Response> ExecuteAsync(HttpContext context, CallerResolver callers, MetadataOperations operations,
        Request request)
    {
        if (SolutionUniqueName(context) is { } solution) request["SolutionUniqueName"] = solution;
        var caller = await callers.ResolveAsync(context.RequestAborted);
        return await operations.ExecuteAsync(request, caller, null, context.RequestAborted);
    }

    private static IResult NoContent(HttpContext context)
    {
        context.Response.Headers["OData-Version"] = "4.0";
        return Results.NoContent();
    }

    private static async Task<IResult> CreateEntityAsync(HttpContext context, IMetadataStore store, CallerResolver callers,
        SecurityGuard guard, MetadataOperations operations, PublisherPrefixRule prefixes)
    {
        await guard.DemandPrivilegeAsync(await callers.ResolveAsync(context.RequestAborted), PrivilegeNames.CreateEntity,
            EntityDefinitions, context.RequestAborted);
        var entity = await MetadataBodies.ReadAsync<TableDefinition>(context.Request, body =>
        {
            foreach (var name in ServerOwnedProperties.Entity) body.Remove(name);
            if (body[nameof(TableDefinition.Attributes)] is JsonArray attributes)
                foreach (var a in attributes.OfType<JsonObject>()) RemoveServerOwnedAttributeProperties(a);
        });

        LogicalNameValidator.EnsureValid(entity.LogicalName, "entity");
        entity.EntitySetName ??= entity.LogicalName + "s";
        if (!LogicalNameValidator.IsValidEntitySetName(entity.EntitySetName))
            throw XrmdFaultException.InvalidArgument(LogicalNameValidator.InvalidEntitySetNameMessage(entity.EntitySetName));

        var primaryNames = (entity.Attributes ?? []).Where(a => a.IsPrimaryName == true).ToList();
        if (primaryNames is not [TextColumn primaryName])
            throw XrmdFaultException.InvalidArgument(
                "Attributes must contain exactly one StringAttributeMetadata with IsPrimaryName = true (the primary name attribute).");
        // Every name the body supplies (the primary name is one of its Attributes).
        prefixes.DemandEntity(entity, null);
        if ((entity.Attributes ?? []).GroupBy(a => a.LogicalName, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } duplicate)
            throw XrmdFaultException.InvalidArgument($"Attribute '{duplicate.Key}' appears more than once in Attributes.");
        // The same rules as CreateEntity of the organization service and the solution import (S.2f6d2, Decision 6).
        MetadataRequestRules.DemandSupportedEntity(entity, isNew: true);
        MetadataRequestRules.DemandOnlyModelledSettings(entity, primaryName.LogicalName);
        foreach (var given in entity.Attributes ?? []) MetadataRequestRules.DemandOnlyModelledAttributeSettings(given, entity.LogicalName);

        if (EntityExists(store, entity)) throw DuplicateEntity(entity);
        // Privilege names are built from the SchemaName (compared ignoring case): two entities must not share one.
        var schemaName = entity.SchemaName ?? entity.LogicalName;
        if (store.GetAllTables().FirstOrDefault(e =>
                string.Equals(e.SchemaName ?? e.LogicalName, schemaName, StringComparison.OrdinalIgnoreCase)) is { } clash)
            throw XrmdFaultException.InvalidArgument(
                $"SchemaName '{schemaName}' is already used by entity '{clash.LogicalName}' (SchemaName is unique, ignoring case).");

        entity.MetadataId = Guid.NewGuid();
        try
        {
            await operations.CreateTrackedAsync((session, ct) => store.CreateEntityAsync(session, entity, primaryName, ct),
                ComponentType.Entity, entity.MetadataId.Value, SolutionUniqueName(context), context.RequestAborted);
        }
        catch (MetadataComponentExistsException) when (EntityExists(store, entity))
        {
            throw DuplicateEntity(entity); // lost a race with a concurrent create
        }

        return NoContentWithEntityId(context, $"{EntityDefinitions}({entity.MetadataId})");
    }

    private static async Task<IResult> CreateAttributeAsync(HttpContext context, IMetadataStore store, CallerResolver callers,
        SecurityGuard guard, MetadataOperations operations, PublisherPrefixRule prefixes, string key)
    {
        await guard.DemandPrivilegeAsync(await callers.ResolveAsync(context.RequestAborted), PrivilegeNames.CreateAttribute,
            AttributesSegment, context.RequestAborted);
        var entity = FindEntity(store, key);
        var attribute = await MetadataBodies.ReadAsync<ColumnDefinition>(context.Request, RemoveServerOwnedAttributeProperties);
        LogicalNameValidator.EnsureValid(attribute.LogicalName, "attribute"); // a missing or malformed name before the prefix rule
        prefixes.Demand(attribute.LogicalName, "column");
        MetadataRequestRules.DemandOnlyModelledAttributeSettings(attribute, entity.LogicalName);

        if (HasAttribute(store, entity.LogicalName!, attribute.LogicalName)) throw DuplicateAttribute(entity, attribute);

        attribute.MetadataId = Guid.NewGuid();
        try
        {
            await operations.CreateTrackedAsync((session, ct) => store.AddAttributeAsync(session, entity.LogicalName!, attribute, ct),
                ComponentType.Attribute, attribute.MetadataId.Value, SolutionUniqueName(context), context.RequestAborted,
                addedTo: (entity.LogicalName!, $"attribute '{attribute.LogicalName}'"));
        }
        catch (MetadataComponentExistsException) when (HasAttribute(store, entity.LogicalName!, attribute.LogicalName))
        {
            throw DuplicateAttribute(entity, attribute); // lost a race with a concurrent add
        }

        return NoContentWithEntityId(context, $"{EntityDefinitions}({entity.MetadataId})/{AttributesSegment}({attribute.MetadataId})");
    }

    private static void RemoveServerOwnedAttributeProperties(JsonObject attribute)
    {
        foreach (var name in ServerOwnedProperties.Attribute) attribute.Remove(name);
        attribute.Remove(ServerOwnedProperties.SourceTypeMask); // declared by the column types that can be calculated (ruling K12)
    }

    /// <summary>Same LogicalName, or same EntitySetName ignoring case (routing ignores case).</summary>
    private static bool EntityExists(IMetadataStore store, TableDefinition entity) =>
        store.GetTable(entity.LogicalName!) is not null
        || store.GetAllTables().Any(e => string.Equals(e.EntitySetName, entity.EntitySetName, StringComparison.OrdinalIgnoreCase));

    private static bool HasAttribute(IMetadataStore store, string entityLogicalName, string? attributeLogicalName) =>
        store.GetTable(entityLogicalName)?.Attributes?.Any(a => a.LogicalName == attributeLogicalName) == true;

    private static XrmdFaultException DuplicateEntity(TableDefinition entity) =>
        new(ErrorCodes.DuplicateRecord,
            $"An entity with LogicalName '{entity.LogicalName}' or EntitySetName '{entity.EntitySetName}' already exists.", 412);

    private static XrmdFaultException DuplicateAttribute(TableDefinition entity, ColumnDefinition attribute) =>
        new(ErrorCodes.DuplicateRecord, $"Attribute '{attribute.LogicalName}' already exists on entity '{entity.LogicalName}'.", 412);

    private static IResult NoContentWithEntityId(HttpContext context, string relativeUrl)
    {
        context.Response.Headers["OData-Version"] = "4.0";
        context.Response.Headers["OData-EntityId"] = ServiceRoot(context.Request) + relativeUrl;
        return Results.NoContent();
    }

    /// <summary>Resolves <c>LogicalName='x'</c> or a MetadataId GUID (S.2f6d2, Decision 2).</summary>
    private static TableDefinition FindEntity(IMetadataStore store, string key)
    {
        var match = LogicalNameKey().Match(key);
        if (match.Success)
        {
            var name = match.Groups[1].Value.Replace("''", "'");
            return store.GetTable(name)
                   ?? throw new XrmdFaultException(ErrorCodes.ObjectDoesNotExist, $"Could not find entity with LogicalName '{name}'.", 404);
        }
        if (Guid.TryParse(key, out var id))
        {
            return store.GetAllTables().FirstOrDefault(e => e.MetadataId == id)
                   ?? throw new XrmdFaultException(ErrorCodes.ObjectDoesNotExist, $"EntityMetadata With Id = {id} Does Not Exist", 404);
        }
        throw XrmdFaultException.InvalidArgument($"Invalid EntityDefinitions key '{key}': use LogicalName='<name>' or a MetadataId.");
    }

    /// <summary>Resolves <c>LogicalName='x'</c> or a MetadataId GUID among the table's columns (S.2f6d2, Decision 2).</summary>
    private static ColumnDefinition FindAttribute(TableDefinition entity, string key)
    {
        var match = LogicalNameKey().Match(key);
        if (match.Success)
        {
            var name = match.Groups[1].Value.Replace("''", "'");
            return (entity.Attributes ?? []).FirstOrDefault(a => a.LogicalName == name)
                   ?? throw new XrmdFaultException(ErrorCodes.ObjectDoesNotExist,
                       $"Could not find attribute with LogicalName '{name}' on entity '{entity.LogicalName}'.", 404);
        }
        if (Guid.TryParse(key, out var id))
        {
            return (entity.Attributes ?? []).FirstOrDefault(a => a.MetadataId == id)
                   ?? throw new XrmdFaultException(ErrorCodes.ObjectDoesNotExist, $"AttributeMetadata With Id = {id} Does Not Exist", 404);
        }
        throw XrmdFaultException.InvalidArgument($"Invalid Attributes key '{key}': use LogicalName='<name>' or a MetadataId.");
    }

    /// <summary>Resolves <c>Name='x'</c> or a MetadataId GUID among the global option sets (S.2f6d2, Decision 2).</summary>
    private static ChoiceSetBase FindOptionSet(IMetadataStore store, string key)
    {
        var match = NameKey().Match(key);
        if (match.Success)
        {
            var name = match.Groups[1].Value.Replace("''", "'");
            return store.GetChoiceSet(name)
                   ?? throw new XrmdFaultException(ErrorCodes.ObjectDoesNotExist, $"Could not find optionset with Name '{name}'.", 404);
        }
        if (Guid.TryParse(key, out var id))
        {
            return store.GetAllChoiceSets().FirstOrDefault(o => o.MetadataId == id)
                   ?? throw new XrmdFaultException(ErrorCodes.ObjectDoesNotExist, $"OptionSetMetadata With Id = {id} Does Not Exist", 404);
        }
        throw XrmdFaultException.InvalidArgument($"Invalid GlobalOptionSetDefinitions key '{key}': use Name='<name>' or a MetadataId.");
    }

    /// <summary>Resolves <c>SchemaName='x'</c> or a MetadataId GUID among the relationships (S.2f6d2, Decision 2).</summary>
    private static RelationshipDefinition FindRelationship(IMetadataStore store, string key)
    {
        var match = SchemaNameKey().Match(key);
        if (match.Success)
        {
            var name = match.Groups[1].Value.Replace("''", "'");
            return store.GetRelationshipDefinition(name)
                   ?? throw new XrmdFaultException(ErrorCodes.ObjectDoesNotExist, $"Could not find relationship with SchemaName '{name}'.", 404);
        }
        if (Guid.TryParse(key, out var id))
        {
            return store.GetManyToManyDefinitions().Cast<RelationshipDefinition>().Concat(store.GetOneToManyDefinitions())
                       .FirstOrDefault(r => r.MetadataId == id)
                   ?? throw new XrmdFaultException(ErrorCodes.ObjectDoesNotExist, $"RelationshipMetadata With Id = {id} Does Not Exist", 404);
        }
        throw XrmdFaultException.InvalidArgument($"Invalid RelationshipDefinitions key '{key}': use SchemaName='<name>' or a MetadataId.");
    }

    private sealed record Query(IReadOnlyList<string> Select, bool ExpandAttributes, IReadOnlyList<string> AttributeSelect);

    private static Query ReadQuery(HttpRequest request)
    {
        var select = SplitList(request.Query["$select"].ToString());
        foreach (var name in select)
            if (!MetadataWireNames.EntityProperties.Contains(name))
                throw XrmdFaultException.InvalidArgument($"Could not find a property named '{name}' on type 'Microsoft.Dynamics.CRM.EntityMetadata'.");

        var expand = request.Query["$expand"].ToString();
        if (expand.Length == 0) return new Query(select, false, []);
        var match = AttributesExpand().Match(expand);
        if (!match.Success)
            throw XrmdFaultException.InvalidArgument($"Unsupported $expand '{expand}': only Attributes or Attributes($select=...) is supported.");
        return new Query(select, true, SplitList(match.Groups[1].Value));
    }

    private static List<string> SplitList(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static string SelectClause(IReadOnlyList<string> select) => select.Count == 0 ? "" : $"({string.Join(',', select)})";

    private static JsonObject ToJson(TableDefinition entity, Query query)
    {
        var json = JsonSerializer.SerializeToNode(entity, MetadataJson.Options)!.AsObject();
        json.Remove(nameof(TableDefinition.Attributes));
        json = Project(json, query.Select);
        if (query.ExpandAttributes)
            json[nameof(TableDefinition.Attributes)] =
                new JsonArray((entity.Attributes ?? []).Select(a => (JsonNode)AttributeToJson(a, query.AttributeSelect)).ToArray());
        return json;
    }

    private static JsonObject AttributeToJson(ColumnDefinition attribute, IReadOnlyList<string> select)
    {
        var json = JsonSerializer.SerializeToNode(attribute, MetadataJson.Options)!.AsObject();
        return Project(json, select);
    }

    /// <summary>Keeps the selected properties (plus <c>@odata.type</c> and <c>MetadataId</c>), in serializer order.</summary>
    private static JsonObject Project(JsonObject json, IReadOnlyList<string> select)
    {
        PrefixODataTypes(json);
        if (select.Count == 0) return json;
        var keep = new HashSet<string>(select, StringComparer.Ordinal) { MetadataJson.ODataTypeProperty, "MetadataId" };
        var result = new JsonObject();
        foreach (var (name, value) in json.ToList())
        {
            if (!keep.Contains(name)) continue;
            json.Remove(name);
            result[name] = value;
        }
        return result;
    }

    /// <summary>Web API responses write <c>"@odata.type": "#Microsoft.Dynamics.CRM.Xxx"</c> (with <c>#</c>), at any depth.</summary>
    private static void PrefixODataTypes(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj[MetadataJson.ODataTypeProperty] is JsonValue v && v.TryGetValue<string>(out var type) && !type.StartsWith('#'))
                    obj[MetadataJson.ODataTypeProperty] = "#" + type;
                foreach (var (_, child) in obj.ToList()) PrefixODataTypes(child);
                break;
            case JsonArray array:
                foreach (var child in array) PrefixODataTypes(child);
                break;
        }
    }

    private static JsonObject Prepend(string name, JsonNode value, JsonObject json)
    {
        var result = new JsonObject { [name] = value };
        foreach (var (key, child) in json.ToList())
        {
            json.Remove(key);
            result[key] = child;
        }
        return result;
    }

    private static IResult Json(HttpContext context, JsonObject json)
    {
        context.Response.Headers["OData-Version"] = "4.0";
        return Results.Text(json.ToJsonString(MetadataJson.Options), JsonContentType, Encoding.UTF8);
    }

    internal static string ServiceRoot(HttpRequest request) => $"{request.Scheme}://{request.Host}{request.PathBase}{ServiceRootPath}";

    [GeneratedRegex(@"\A\s*LogicalName\s+eq\s+'((?:[^']|'')*)'\s*\z", RegexOptions.CultureInvariant)]
    private static partial Regex LogicalNameFilter();

    [GeneratedRegex(@"\ALogicalName='((?:[^']|'')*)'\z", RegexOptions.CultureInvariant)]
    private static partial Regex LogicalNameKey();

    [GeneratedRegex(@"\AName='((?:[^']|'')*)'\z", RegexOptions.CultureInvariant)]
    private static partial Regex NameKey();

    [GeneratedRegex(@"\ASchemaName='((?:[^']|'')*)'\z", RegexOptions.CultureInvariant)]
    private static partial Regex SchemaNameKey();

    [GeneratedRegex(@"\A\s*Attributes(?:\(\s*\$select=([^)]*)\))?\s*\z", RegexOptions.CultureInvariant)]
    private static partial Regex AttributesExpand();
}
