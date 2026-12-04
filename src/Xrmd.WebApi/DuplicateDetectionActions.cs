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
using Xrmd.Model.Query;
using Xrmd.Model.Records;

namespace Xrmd.WebApi;

/// <summary>
/// The duplicate detection operations of the Web API (plan 2.15, rulings D10, D11, D14, D15), each sent as the model request of the
/// same name through the organization service's model door (<see cref="OrganizationService.ExecuteAsync(Request, CancellationToken)"/>;
/// S.2f6c3a, Decision 6), so every check, privilege and refusal is the organization service's:
/// <list type="bullet">
/// <item><c>POST duplicaterules({id})/Microsoft.Dynamics.CRM.PublishDuplicateRule</c> (no body): 200 with the queued
/// <c>asyncoperation</c> (<c>$metadata#asyncoperations/$entity</c>) as known without a read: <c>asyncoperationid</c> (the job id)
/// and <c>operationtype</c> 7.</item>
/// <item><c>POST UnpublishDuplicateRule</c> <c>{ "DuplicateRuleId": "…" }</c>: 204.</item>
/// <item><c>GET RetrieveDuplicates(BusinessEntity=…,MatchingEntityName=…,PagingInfo=…)</c>, each value inline or an <c>@alias</c>
/// of the query string (single-quoted JSON as in Learn's example accepted): 200 with the matches as a collection of the matching
/// table (<c>$metadata#{set}</c>, all columns), with <c>@Microsoft.Dynamics.CRM.morerecords</c> true when a next page exists. <c>BusinessEntity</c> is a record body with <c>@odata.type</c>; its key, when
/// given, names the stored row.</item>
/// <item><c>POST BulkDetectDuplicates</c> with Learn's body: 200 with <c>{ "JobId": "…" }</c>
/// (<c>$metadata#Microsoft.Dynamics.CRM.BulkDetectDuplicatesResponse</c>). <c>Query</c> is a <c>QueryExpression</c> with
/// <c>EntityName</c> only (any other property is refused, explicitly) or a <c>FetchExpression</c> with <c>Query</c>.
/// <c>ToRecipients</c>/<c>CCRecipients</c> take user ids or <c>activityparty</c> objects (Learn's type), read and discarded:
/// email notification is refused.</item>
/// </list>
/// A parameter an operation does not have, or a value of the wrong type, is a 400 naming it.
/// </summary>
public static class DuplicateDetectionActions
{
    private const string Ns = ODataEdmModelBuilder.Namespace;
    private const string ODataType = "@odata.type";
    private const string Publish = "PublishDuplicateRule";
    private const string Unpublish = "UnpublishDuplicateRule";
    private const string Retrieve = "RetrieveDuplicates";
    private const string Bulk = "BulkDetectDuplicates";
    private const string RuleId = "DuplicateRuleId";
    private const string Rule = DuplicateDetectionSchema.Rule;
    private const string AsyncOperation = "asyncoperation";
    private const string MoreRecordsAnnotation = "@Microsoft.Dynamics.CRM.morerecords";

    /// <summary><c>asyncoperation.operationtype</c> of a duplicate rule publish job (Learn: Duplicate Detection Rule Publish).</summary>
    private const int PublishOperationType = 7;

    /// <summary>The unbound operation names (reserved as entity set names, see <see cref="ActionController.OperationNames"/>).</summary>
    public static IReadOnlyList<string> OperationNames { get; } = [Unpublish, Retrieve, Bulk];

    private static readonly string[] RetrieveParameters = ["BusinessEntity", "MatchingEntityName", "PagingInfo"];

    private static readonly string[] BulkParameters =
        ["Query", "JobName", "SendEmailNotification", "TemplateId", "ToRecipients", "CCRecipients", "RecurrencePattern", "RecurrenceStartTime"];

    /// <summary>
    /// The messages the operations send through the organization service's model door: messages the door takes. A model request of
    /// this file is only ever made by <see cref="DoorRequest"/>.
    /// </summary>
    private enum DoorMessage { PublishDuplicateRule, UnpublishDuplicateRule, RetrieveDuplicates, BulkDetectDuplicates }

    /// <summary>The model request <paramref name="message"/> with <paramref name="parameters"/>, in their order (S.2f6c3a, Decision 6).</summary>
    private static Request DoorRequest(DoorMessage message, ParameterBag parameters) => new Request { Name = message.ToString(), Parameters = parameters };

    public static IEndpointRouteBuilder MapDuplicateDetectionEndpoints(this IEndpointRouteBuilder parent)
    {
        var routes = parent.MapGroup("").RequireOrganizationMember();
        routes.MapPost("/{segment}/" + Ns + "." + Publish, PublishAsync);
        routes.MapPost("/" + Unpublish, UnpublishAsync);
        routes.MapGet("/" + Retrieve + "({parameters})", RetrieveAsync);
        routes.MapPost("/" + Bulk, BulkAsync);
        return parent;
    }

    // ---- PublishDuplicateRule / UnpublishDuplicateRule -------------------------------------------------------------------

    private static async Task<IResult> PublishAsync(HttpContext context, IMetadataStore store, OrganizationService service, string segment)
    {
        var rule = ParseRule(store, segment);
        var body = await ODataJson.ReadBodyAsync(context.Request, allowEmpty: true);
        RefuseUnknown(body, Publish, []);
        var response = await service.ExecuteAsync(ToPublishRequest(rule), context.RequestAborted);
        if (!response.Results.TryGetValue("JobId", out var value) || value is not Guid job)
            throw new XrmdFaultException(ErrorCodes.Unexpected, $"{Publish} returned no JobId.", 500);
        var setName = store.GetTable(AsyncOperation)?.EntitySetName ?? "asyncoperations";
        return ODataJson.Result(context, new JsonObject
        {
            ["@odata.context"] = $"{MetadataController.ServiceRoot(context.Request)}$metadata#{setName}/$entity",
            ["asyncoperationid"] = job,
            ["operationtype"] = PublishOperationType,
        });
    }

    private static async Task<IResult> UnpublishAsync(HttpContext context, OrganizationService service)
    {
        var body = await ODataJson.ReadBodyAsync(context.Request, allowEmpty: true);
        RefuseUnknown(body, Unpublish, [RuleId]);
        await service.ExecuteAsync(ToUnpublishRequest(body[RuleId] is { } node ? ReadGuid(Unpublish, RuleId, node) : null), context.RequestAborted);
        context.Response.Headers["OData-Version"] = "4.0";
        return Results.NoContent();
    }

    /// <summary>The model request of <c>PublishDuplicateRule</c>: <c>DuplicateRuleId</c> (S.2f6c3a, Decision 5).</summary>
    internal static Request ToPublishRequest(Guid rule) => DoorRequest(DoorMessage.PublishDuplicateRule, new ParameterBag { [RuleId] = rule });

    /// <summary>
    /// The model request of <c>UnpublishDuplicateRule</c>: <c>DuplicateRuleId</c> when the body gives it, else no parameter
    /// (S.2f6c3a, Decision 5).
    /// </summary>
    internal static Request ToUnpublishRequest(Guid? rule) =>
        DoorRequest(DoorMessage.UnpublishDuplicateRule, rule is { } id ? new ParameterBag { [RuleId] = id } : new ParameterBag());

    /// <summary>The rule of <c>duplicaterules({id})</c>; another entity set is a 404, as for the other bound actions.</summary>
    private static Guid ParseRule(IMetadataStore store, string segment)
    {
        if (!ODataJson.TrySplitKeySegment(segment, out var setName, out var keyText))
            throw XrmdFaultException.InvalidArgument($"The bound action requires a duplicate detection rule: 'duplicaterules(<id>)'.");
        var entity = store.GetTableBySetName(setName)
                     ?? throw new XrmdFaultException(ErrorCodes.ResourceNotFound, $"Resource not found for the segment '{setName}'.", 404);
        if (entity.LogicalName != Rule)
            throw new XrmdFaultException(ErrorCodes.ResourceNotFound,
                $"Resource not found for the segment '{segment}/{Ns}.{Publish}': the action is bound to {Rule}.", 404);
        return Guid.TryParseExact(keyText, "D", out var id)
            ? id
            : throw XrmdFaultException.InvalidArgument($"Invalid key '{keyText}' for entity set '{setName}': a GUID is expected.");
    }

    // ---- RetrieveDuplicates -----------------------------------------------------------------------------------------------

    private static async Task<IResult> RetrieveAsync(HttpContext context, IMetadataStore store, OrganizationService service, string parameters)
    {
        Func<string, string?> aliases = alias => context.Request.Query[alias].ToString() is { Length: > 0 } v ? v : null;
        return await AnswerRetrieveAsync(context, store, service, ToRetrieveRequest(parameters, aliases, store));
    }

    /// <summary>
    /// Sends <paramref name="request"/> and writes its matches; the matching table is the request's <c>MatchingEntityName</c> as the
    /// caller's request holds it after the run (S.2f6c3a, Decision 6).
    /// </summary>
    private static async Task<IResult> AnswerRetrieveAsync(HttpContext context, IMetadataStore store, OrganizationService service, Request request)
    {
        var response = await service.ExecuteAsync(request, context.RequestAborted);
        var collection = (RecordCollection)response.Results["DuplicateCollection"]!;
        var m = store.GetTable((string)request["MatchingEntityName"]!)
                ?? throw new XrmdFaultException(ErrorCodes.Unexpected, $"The matching table of {Retrieve} does not exist.", 500);
        var unreadable = collection.Records.Any(e => e.Attributes.Values.Any(v => v is null))
            ? await service.UnreadableColumnsAsync([m.LogicalName!], context.RequestAborted)
            : null;
        var json = EntityCollectionJson.ToJson(collection, m, ODataJson.BaseUrl(context.Request), [], includeFormattedValues: false, nextLink: null,
            relationships: store.GetOneToManyDefinitions(), unreadable: unreadable);
        if (collection.MoreRecords) json[MoreRecordsAnnotation] = true;
        return ODataJson.Result(context, json);
    }

    /// <summary>
    /// The model request of <c>RetrieveDuplicates</c> for its parameter list (<c>Name=value</c> pairs, each value inline or an
    /// <c>@alias</c> that <paramref name="alias"/> resolves). <c>PagingInfo</c> is nullable (absent or <c>null</c>: unset).
    /// </summary>
    /// <exception cref="XrmdFaultException">400 for an unknown, repeated or missing parameter, an alias without a value, or a value
    /// of the wrong shape.</exception>
    /// <remarks>The parameters in the URL's order: <c>BusinessEntity</c> a <see cref="Record"/>, <c>MatchingEntityName</c> a
    /// <see cref="string"/>, <c>PagingInfo</c> a <see cref="QueryPaging"/> (S.2f6c3a, Decision 5).</remarks>
    internal static Request ToRetrieveRequest(string parameters, Func<string, string?> alias, IMetadataStore store)
    {
        var bag = new ParameterBag();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in AuditEndpoints.SplitTopLevel(parameters))
        {
            var eq = pair.IndexOf('=');
            var name = eq > 0 ? pair[..eq].Trim() : pair.Trim();
            if (eq <= 0 || !RetrieveParameters.Contains(name, StringComparer.Ordinal))
                throw XrmdFaultException.InvalidArgument($"The parameter '{name}' is not a valid parameter for the function '{Retrieve}'.");
            if (!seen.Add(name))
                throw XrmdFaultException.InvalidArgument($"The parameter '{name}' of function '{Retrieve}' is given more than once.");
            var text = pair[(eq + 1)..].Trim();
            if (text.StartsWith('@'))
                text = alias(text) ?? throw XrmdFaultException.InvalidArgument($"Parameter alias '{text}' of function '{Retrieve}' has no value.");
            if (text == "null")
            {
                if (name == "PagingInfo") continue;
                throw XrmdFaultException.InvalidArgument($"The parameter '{name}' of function '{Retrieve}' must not be null.");
            }
            bag[name] = name switch
            {
                "BusinessEntity" => ActionController.ReadRecord(Retrieve, name, AuditEndpoints.Parse(Retrieve, name, text), store, defaultTable: null),
                "MatchingEntityName" => AuditEndpoints.ReadString(Retrieve, name, text),
                _ => AuditEndpoints.ReadQueryPaging(Retrieve, AuditEndpoints.Parse(Retrieve, name, text)),
            };
        }
        foreach (var required in RetrieveParameters.Where(p => p != "PagingInfo"))
            if (!bag.ContainsKey(required))
                throw XrmdFaultException.InvalidArgument($"Required parameter '{required}' of function '{Retrieve}' is missing.");
        return DoorRequest(DoorMessage.RetrieveDuplicates, bag);
    }

    // ---- BulkDetectDuplicates ---------------------------------------------------------------------------------------------

    private static async Task<IResult> BulkAsync(HttpContext context, OrganizationService service)
    {
        var body = await ODataJson.ReadBodyAsync(context.Request, allowEmpty: true);
        var response = await service.ExecuteAsync(ToBulkRequest(body), context.RequestAborted);
        if (!response.Results.TryGetValue("JobId", out var value) || value is not Guid job)
            throw new XrmdFaultException(ErrorCodes.Unexpected, $"{Bulk} returned no JobId.", 500);
        return ODataJson.Result(context, new JsonObject
        {
            ["@odata.context"] = $"{MetadataController.ServiceRoot(context.Request)}$metadata#{Ns}.{Bulk}Response",
            ["JobId"] = job,
        });
    }

    /// <summary>
    /// The model request of <c>BulkDetectDuplicates</c> for its JSON body, in the body's order (<c>Query</c>: a
    /// <see cref="RecordQuery"/> or a <see cref="FetchQuery"/>; <c>ToRecipients</c> and <c>CCRecipients</c>: <c>Guid[]</c>, sent as
    /// arrays of <c>Edm.Guid</c>; <c>RecurrenceStartTime</c>: UTC; S.2f6c3a, Decision 5). A <c>null</c> leaves the parameter unset; the
    /// core then refuses a missing <c>Query</c>, email notification and recurrence.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 for an unknown parameter or a value of the wrong type, naming it.</exception>
    internal static Request ToBulkRequest(JsonObject body)
    {
        RefuseUnknown(body, Bulk, BulkParameters);
        var bag = new ParameterBag();
        foreach (var (name, node) in body)
        {
            if (name.StartsWith('@') || node is null) continue;
            bag[name] = name switch
            {
                "Query" => ReadQuery(node),
                "JobName" or "RecurrencePattern" => node is JsonValue v && v.TryGetValue<string>(out var text)
                    ? text
                    : throw Invalid(Bulk, name, "must be an Edm.String"),
                "SendEmailNotification" => node is JsonValue b && b.TryGetValue<bool>(out var flag) ? flag : throw Invalid(Bulk, name, "must be an Edm.Boolean"),
                "TemplateId" => ReadGuid(Bulk, name, node),
                "ToRecipients" or "CCRecipients" => ReadRecipients(name, node),
                _ => AuditEndpoints.ReadDateTimeOffset(Bulk, name, node), // RecurrenceStartTime
            };
        }
        return DoorRequest(DoorMessage.BulkDetectDuplicates, bag);
    }

    /// <summary>
    /// <c>ToRecipients</c>/<c>CCRecipients</c>: an array of user ids (<c>Edm.Guid</c>, the SDK's shape) or of <c>activityparty</c>
    /// objects (Learn's type). The ids are passed on; an object is read as an entity and discarded, since the email notification
    /// these lists address is refused by the core (no recipient is ever used).
    /// </summary>
    private static Guid[] ReadRecipients(string name, JsonNode node)
    {
        const string expected = "must be a collection of Edm.Guid or of activityparty objects";
        if (node is not JsonArray items) throw Invalid(Bulk, name, expected);
        var ids = new List<Guid>();
        foreach (var item in items)
        {
            if (item is JsonObject) continue; // an activityparty: not used (no email is sent)
            ids.Add(item is JsonValue ? ReadGuid(Bulk, name, item) : throw Invalid(Bulk, name, expected));
        }
        return [.. ids];
    }

    /// <summary>
    /// The <c>Query</c> of BulkDetectDuplicates: <c>{"@odata.type":"#Microsoft.Dynamics.CRM.QueryExpression","EntityName":"…"}</c>
    /// (Learn's example; the job reads every row of the table) or <c>{"@odata.type":"#Microsoft.Dynamics.CRM.FetchExpression","Query":"&lt;fetch…"}</c>
    /// (which can filter). The other <c>QueryExpression</c> properties are not read by xrmverse: they are refused, not ignored. The
    /// model's query: a <see cref="RecordQuery"/> of the table, the model twin of the SDK's <c>QueryExpression</c> of it, or a
    /// <see cref="FetchQuery"/> of the text (S.2f6c3a, Decision 5).
    /// </summary>
    private static QueryDefinition ReadQuery(JsonNode node)
    {
        const string name = "Query";
        if (node is not JsonObject query) throw Invalid(Bulk, name, $"must be a {Ns}.QueryBase object");
        var type = query[ODataType] is JsonValue t && t.TryGetValue<string>(out var typeName) ? typeName.TrimStart('#') : null;
        if (type is not null && type.StartsWith(Ns + ".", StringComparison.Ordinal)) type = type[(Ns.Length + 1)..];
        var (property, result) = type switch
        {
            "QueryExpression" => ("EntityName", (Func<string, QueryDefinition>)(text => new RecordQuery { EntityName = text })),
            "FetchExpression" => ("Query", text => new FetchQuery { Text = text }),
            _ => throw Invalid(Bulk, name, $"must carry '{ODataType}' naming {Ns}.QueryExpression or {Ns}.FetchExpression"),
        };
        foreach (var (key, _) in query)
            if (key != ODataType && key != property)
                throw Invalid(Bulk, $"{name}/{key}",
                    type == "QueryExpression"
                        ? $"is not supported: a {Ns}.QueryExpression gives only its EntityName here; send a {Ns}.FetchExpression to filter the rows"
                        : $"is not a property of {Ns}.{type}");
        return query[property] is JsonValue v && v.TryGetValue<string>(out var value) && value.Length > 0
            ? result(value)
            : throw Invalid(Bulk, $"{name}/{property}", "must be a non-empty Edm.String");
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------------

    private static void RefuseUnknown(JsonObject body, string operation, IReadOnlyCollection<string> allowed)
    {
        foreach (var (name, _) in body)
            if (!name.StartsWith('@') && !allowed.Contains(name))
                throw XrmdFaultException.InvalidArgument(
                    $"The parameter '{name}' in the request payload is not a valid parameter for the operation '{operation}'.");
    }

    private static Guid ReadGuid(string operation, string name, JsonNode node) =>
        node is JsonValue v && v.TryGetValue<string>(out var text) && Guid.TryParseExact(text, "D", out var id)
            ? id
            : throw Invalid(operation, name, "must be an Edm.Guid");

    private static XrmdFaultException Invalid(string operation, string name, string problem) =>
        XrmdFaultException.InvalidArgument($"The parameter '{name}' of operation '{operation}' {problem}.");

    // ---- $metadata --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Declares <c>PublishDuplicateRule</c> (bound to <c>duplicaterule</c>, returning <c>asyncoperation</c>; left out when either table
    /// is missing), <c>UnpublishDuplicateRule</c>, <c>RetrieveDuplicates</c> (returning <c>Collection(crmbaseentity)</c>) and
    /// <c>BulkDetectDuplicates</c> with <c>BulkDetectDuplicatesResponse</c>, and the abstract <c>QueryBase</c> with
    /// <c>QueryExpression</c> (open: only <c>EntityName</c> is declared) and <c>FetchExpression</c>. Runs after
    /// <see cref="AuditEndpoints"/>'s, which declares <c>PagingInfo</c>.
    /// </summary>
    internal static void AddOperations(EdmModel model, EdmEntityContainer container, IReadOnlyDictionary<string, EdmEntityType> entityTypes)
    {
        var core = EdmCoreModel.Instance;
        var crmBase = (IEdmEntityType)(model.FindDeclaredType($"{Ns}.crmbaseentity")
                                       ?? throw new InvalidOperationException("crmbaseentity must be declared before the duplicate detection operations."));
        var paging = (IEdmComplexType)(model.FindDeclaredType($"{Ns}.PagingInfo")
                                       ?? throw new InvalidOperationException("PagingInfo must be declared before the duplicate detection operations."));

        if (entityTypes.TryGetValue(Rule, out var rule) && entityTypes.TryGetValue(AsyncOperation, out var job))
        {
            var publish = new EdmAction(Ns, Publish, new EdmEntityTypeReference(job, false), isBound: true, entitySetPathExpression: null);
            publish.AddParameter("entity", new EdmEntityTypeReference(rule, false));
            model.AddElement(publish);
        }

        var unpublish = new EdmAction(Ns, Unpublish, null, isBound: false, entitySetPathExpression: null);
        unpublish.AddParameter(RuleId, core.GetGuid(false));
        model.AddElement(unpublish);
        container.AddActionImport(unpublish);

        var retrieve = new EdmFunction(Ns, Retrieve,
            new EdmCollectionTypeReference(new EdmCollectionType(new EdmEntityTypeReference(crmBase, false))),
            isBound: false, entitySetPathExpression: null, isComposable: false);
        retrieve.AddParameter("BusinessEntity", new EdmEntityTypeReference(crmBase, false));
        retrieve.AddParameter("MatchingEntityName", core.GetString(false));
        retrieve.AddParameter("PagingInfo", new EdmComplexTypeReference(paging, true));
        model.AddElement(retrieve);
        container.AddFunctionImport(Retrieve, retrieve, null, includeInServiceDocument: false);

        var queryBase = new EdmComplexType(Ns, "QueryBase", null, isAbstract: true, isOpen: false);
        model.AddElement(queryBase);
        var queryExpression = new EdmComplexType(Ns, "QueryExpression", queryBase, isAbstract: false, isOpen: true);
        queryExpression.AddStructuralProperty("EntityName", EdmPrimitiveTypeKind.String, isNullable: true);
        model.AddElement(queryExpression);
        var fetchExpression = new EdmComplexType(Ns, "FetchExpression", queryBase, isAbstract: false, isOpen: false);
        fetchExpression.AddStructuralProperty("Query", EdmPrimitiveTypeKind.String, isNullable: true);
        model.AddElement(fetchExpression);

        var response = new EdmComplexType(Ns, Bulk + "Response");
        response.AddStructuralProperty("JobId", EdmPrimitiveTypeKind.Guid, isNullable: false);
        model.AddElement(response);
        var bulk = new EdmAction(Ns, Bulk, new EdmComplexTypeReference(response, false), isBound: false, entitySetPathExpression: null);
        bulk.AddParameter("Query", new EdmComplexTypeReference(queryBase, true));
        bulk.AddParameter("JobName", core.GetString(false));
        bulk.AddParameter("SendEmailNotification", core.GetBoolean(false));
        bulk.AddParameter("TemplateId", core.GetGuid(false));
        // Learn types the recipients Collection(activityparty); the SDK request takes the users' ids, which xrmverse reads.
        bulk.AddParameter("ToRecipients", new EdmCollectionTypeReference(new EdmCollectionType(core.GetGuid(false))));
        bulk.AddParameter("CCRecipients", new EdmCollectionTypeReference(new EdmCollectionType(core.GetGuid(false))));
        bulk.AddParameter("RecurrencePattern", core.GetString(false));
        bulk.AddParameter("RecurrenceStartTime", core.GetDateTimeOffset(false));
        model.AddElement(bulk);
        container.AddActionImport(bulk);
    }
}
