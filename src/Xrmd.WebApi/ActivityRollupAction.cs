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
using Xrmd.Model.Records;

namespace Xrmd.WebApi;

/// <summary>
/// X.19a: the Web API action <c>POST xrmverse_RetrieveActivityRollup</c>, sent as the model request of the same name through the
/// organization service's model door (<see cref="OrganizationService.ExecuteAsync(Request, CancellationToken)"/>), so every check and
/// refusal is the core message's (<see cref="CoreOperations.RetrieveActivityRollupAsync"/>). The body (PascalCase, as the other actions):
/// <c>Target</c> (the entity form of the actions, <c>{ "@odata.type": "Microsoft.Dynamics.CRM.account", "accountid": "…" }</c>, required),
/// <c>Profile</c>, <c>Mode</c>, <c>Cursor</c> (strings), <c>ActivityTypes</c> (an array of strings), <c>ModifiedFrom</c> and
/// <c>ModifiedTo</c> (<c>Edm.DateTimeOffset</c>), <c>PageSize</c> (<c>Edm.Int32</c>); a <c>null</c> leaves a parameter unset. It answers
/// 200 with <c>xrmverse_RetrieveActivityRollupResponse</c>: <c>Activities</c> (one object per <c>activitypointer</c> row with
/// <c>ActivityId</c>, <c>ActivityTypeCode</c>, <c>Subject</c>, <c>Description</c>, <c>ModifiedOn</c>, <c>StateCode</c>,
/// <c>StatusCode</c>, <c>OwnerId</c>, <c>Regarding</c> (<c>{ LogicalName, Id }</c>), an absent value written as <c>null</c>; with
/// <c>Prefer: odata.include-annotations</c> asking for formatted values, <c>StatusCode</c> and <c>OwnerId</c> (the owner's name) carry
/// <c>@OData.Community.Display.V1.FormattedValue</c> when known), <c>NextCursor</c> (null on the last page) and <c>Coverage</c> (<c>Mode</c>,
/// <c>Profile</c>, <c>ProfileHash</c>, <c>RelatedRecords</c>, <c>LimitReached</c>, <c>HasMore</c>).
/// </summary>
/// <remarks>
/// Its own file rather than a row of <see cref="ActionController"/>'s operation table: that table carries primitive response properties
/// only, and its twin tests freeze the shape of every row; this action answers nested complex types. A read answered outside the pipeline,
/// it is not marked for change sets (<see cref="BatchRequestsExtensions.InChangeSet{TBuilder}"/>): in a <c>$batch</c> it runs as a request
/// of its own, and a change set refuses it as it refuses the other endpoints that do not run as record messages.
/// </remarks>
public static class ActivityRollupAction
{
    private const string Ns = ODataEdmModelBuilder.Namespace;
    private const string Action = CoreOperations.RetrieveActivityRollup;

    /// <summary>The names of the response type and of its complex types (our own, <c>xrmverse_</c> prefix).</summary>
    internal const string ResponseType = "xrmverse_RetrieveActivityRollupResponse", ItemType = "xrmverse_ActivityRollupItem",
        RegardingType = "xrmverse_ActivityRollupRegarding", CoverageType = "xrmverse_ActivityRollupCoverage";

    /// <summary>The body's parameters, in the order <c>$metadata</c> declares them.</summary>
    private static readonly string[] Parameters =
    [
        CoreOperations.RollupTargetParameter, CoreOperations.RollupProfileParameter, CoreOperations.RollupModeParameter,
        CoreOperations.RollupActivityTypesParameter, CoreOperations.RollupModifiedFromParameter, CoreOperations.RollupModifiedToParameter,
        CoreOperations.RollupPageSizeParameter, CoreOperations.RollupCursorParameter,
    ];

    /// <summary>The coverage keys, in the order they are written.</summary>
    private static readonly string[] CoverageKeys = ["Mode", "Profile", "ProfileHash", "RelatedRecords", "LimitReached", "HasMore"];

    /// <summary>
    /// The message the action sends through the organization service's model door: a message the door takes. A model request of this
    /// file is only ever made by <see cref="DoorRequest"/>.
    /// </summary>
    private enum DoorMessage { xrmverse_RetrieveActivityRollup }

    /// <summary>The model request <paramref name="message"/> with <paramref name="parameters"/>, in their order.</summary>
    private static Request DoorRequest(DoorMessage message, ParameterBag parameters) => new Request { Name = message.ToString(), Parameters = parameters };

    /// <summary>The unbound operation names (reserved as entity set names, see <see cref="ActionController.OperationNames"/>).</summary>
    public static IReadOnlyList<string> OperationNames { get; } = [Action];

    public static IEndpointRouteBuilder MapActivityRollupEndpoints(this IEndpointRouteBuilder parent)
    {
        parent.MapGroup("").RequireOrganizationMember().MapPost("/" + Action, PostAsync);
        return parent;
    }

    private static async Task<IResult> PostAsync(HttpContext context, IMetadataStore store, OrganizationService service)
    {
        var body = await ODataJson.ReadBodyAsync(context.Request, allowEmpty: true);
        var response = await service.ExecuteAsync(ToDoorRequest(body, store), context.RequestAborted);
        var annotations = EntitySetController.FormattedValuesPreference(context.Request);
        if (annotations is not null) context.Response.Headers["Preference-Applied"] = annotations;
        var formatted = annotations is not null;
        return ODataJson.Result(context, ResponseJson(MetadataController.ServiceRoot(context.Request), response, formatted));
    }

    /// <summary>
    /// The model request of the action for its JSON <paramref name="body"/>, in the body's order: annotations skipped, a parameter the
    /// action does not have refused (400 naming it), a <c>null</c> left unset; <c>Target</c> a <see cref="RecordReference"/>,
    /// <c>ActivityTypes</c> a <c>string[]</c>, the dates <see cref="DateTimeOffset"/>s in UTC, <c>PageSize</c> an <see cref="int"/>, the
    /// others strings.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 naming the parameter: unknown, or a value of the wrong type.</exception>
    internal static Request ToDoorRequest(JsonObject body, IMetadataStore store)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(store);
        var parameters = new ParameterBag();
        foreach (var (name, node) in body)
        {
            if (name.StartsWith('@')) continue; // instance annotations
            if (!Parameters.Contains(name, StringComparer.Ordinal))
                throw XrmdFaultException.InvalidArgument(
                    $"The parameter '{name}' in the request payload is not a valid parameter for the operation '{Action}'.");
            if (node is null) continue;
            parameters[name] = name switch
            {
                CoreOperations.RollupTargetParameter => ActionController.ReadRecordReference(Action, name, node, store),
                CoreOperations.RollupActivityTypesParameter => node is JsonArray names
                    ? names.Select(n => n is JsonValue v && v.TryGetValue<string>(out var text) ? text
                        : throw Invalid(name, "must be a Collection(Edm.String)")).ToArray()
                    : throw Invalid(name, "must be a Collection(Edm.String)"),
                CoreOperations.RollupModifiedFromParameter or CoreOperations.RollupModifiedToParameter =>
                    new DateTimeOffset(AuditEndpoints.ReadDateTimeOffset(Action, name, node)), // a UTC DateTime: offset 0
                CoreOperations.RollupPageSizeParameter =>
                    node is JsonValue n && n.GetValueKind() == System.Text.Json.JsonValueKind.Number && n.TryGetValue<int>(out var size)
                        ? size
                        : throw Invalid(name, "must be an Edm.Int32"),
                _ => node is JsonValue s && s.TryGetValue<string>(out var text) ? text : throw Invalid(name, "must be an Edm.String"),
            };
        }
        return DoorRequest(DoorMessage.xrmverse_RetrieveActivityRollup, parameters);
    }

    /// <summary>
    /// The response type written from <paramref name="response"/>: its <c>@odata.context</c> under <paramref name="serviceRoot"/>, the
    /// activities, the next cursor and the coverage, as the class summary says.
    /// </summary>
    /// <param name="formatted">Write the formatted values of <c>StatusCode</c> and <c>OwnerId</c>.</param>
    internal static JsonObject ResponseJson(string serviceRoot, Response response, bool formatted)
    {
        ArgumentNullException.ThrowIfNull(response);
        var activities = new JsonArray();
        if (response.Results.TryGetValue(CoreOperations.RollupActivitiesProperty, out var rows) && rows is RecordCollection collection)
            foreach (var row in collection.Records) activities.Add(ItemJson(row, formatted));
        var coverage = new JsonObject();
        var bag = response.Results.TryGetValue(CoreOperations.RollupCoverageProperty, out var c) ? c as ParameterBag : null;
        foreach (var key in CoverageKeys)
            coverage[key] = ODataJson.ValueJson(bag is not null && bag.TryGetValue(key, out var value) ? value : null);
        return new JsonObject
        {
            ["@odata.context"] = $"{serviceRoot}$metadata#{Ns}.{ResponseType}",
            [CoreOperations.RollupActivitiesProperty] = activities,
            [CoreOperations.RollupNextCursorProperty] =
                response.Results.TryGetValue(CoreOperations.RollupNextCursorProperty, out var next) ? next as string : null,
            [CoreOperations.RollupCoverageProperty] = coverage,
        };
    }

    /// <summary>One activity: the pointer columns under their response names, an absent value <c>null</c>.</summary>
    private static JsonObject ItemJson(Record row, bool formatted)
    {
        object? Column(string name) => row.Attributes.TryGetValue(name, out var value) ? value : null;
        var json = new JsonObject
        {
            ["ActivityId"] = (Column(ActivitySchema.ActivityId) as Guid? ?? row.Id).ToString(),
            ["ActivityTypeCode"] = ODataJson.ValueJson(Column(ActivitySchema.ActivityTypeCode)),
            ["Subject"] = ODataJson.ValueJson(Column(ActivitySchema.Subject)),
            ["Description"] = ODataJson.ValueJson(Column("description")),
            ["ModifiedOn"] = ODataJson.ValueJson(Column("modifiedon")),
            ["StateCode"] = ODataJson.ValueJson(Column("statecode")),
        };
        json["StatusCode"] = ODataJson.ValueJson(Column("statuscode"));
        if (formatted && Column("statuscode") is not null && row.FormattedValues.TryGetValue("statuscode", out var status))
            json["StatusCode" + ODataJson.FormattedValueAnnotation] = status;
        var owner = Column("ownerid") as RecordReference;
        json["OwnerId"] = owner?.Id.ToString();
        if (formatted && owner is not null
            && (row.FormattedValues.TryGetValue("ownerid", out var ownerName) ? ownerName : owner.Name) is { } name)
            json["OwnerId" + ODataJson.FormattedValueAnnotation] = name;
        json["Regarding"] = Column(ActivitySchema.RegardingObjectId) is RecordReference regarding
            ? new JsonObject { ["LogicalName"] = regarding.LogicalName, ["Id"] = regarding.Id.ToString() }
            : null;
        return json;
    }

    private static XrmdFaultException Invalid(string name, string problem) =>
        XrmdFaultException.InvalidArgument($"The parameter '{name}' of operation '{Action}' {problem}.");

    // ---- $metadata --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Declares the unbound action with its parameters and its import, and its response type <c>xrmverse_RetrieveActivityRollupResponse</c>
    /// with <c>xrmverse_ActivityRollupItem</c>, <c>xrmverse_ActivityRollupRegarding</c> and <c>xrmverse_ActivityRollupCoverage</c>. Runs
    /// after <see cref="ActionController"/>'s operations, which declare <c>crmbaseentity</c>.
    /// </summary>
    internal static void AddOperations(EdmModel model, EdmEntityContainer container)
    {
        var core = EdmCoreModel.Instance;
        var crmBase = (IEdmEntityType)(model.FindDeclaredType($"{Ns}.crmbaseentity")
                                       ?? throw new InvalidOperationException("crmbaseentity must be declared before the activity rollup action."));

        var regarding = new EdmComplexType(Ns, RegardingType);
        regarding.AddStructuralProperty("LogicalName", EdmPrimitiveTypeKind.String, isNullable: true);
        regarding.AddStructuralProperty("Id", EdmPrimitiveTypeKind.Guid, isNullable: true);
        model.AddElement(regarding);

        var item = new EdmComplexType(Ns, ItemType);
        item.AddStructuralProperty("ActivityId", EdmPrimitiveTypeKind.Guid, isNullable: true);
        item.AddStructuralProperty("ActivityTypeCode", EdmPrimitiveTypeKind.String, isNullable: true);
        item.AddStructuralProperty("Subject", EdmPrimitiveTypeKind.String, isNullable: true);
        item.AddStructuralProperty("Description", EdmPrimitiveTypeKind.String, isNullable: true);
        item.AddStructuralProperty("ModifiedOn", EdmPrimitiveTypeKind.DateTimeOffset, isNullable: true);
        item.AddStructuralProperty("StateCode", EdmPrimitiveTypeKind.Int32, isNullable: true);
        item.AddStructuralProperty("StatusCode", EdmPrimitiveTypeKind.Int32, isNullable: true);
        item.AddStructuralProperty("OwnerId", EdmPrimitiveTypeKind.Guid, isNullable: true);
        item.AddStructuralProperty("Regarding", new EdmComplexTypeReference(regarding, true));
        model.AddElement(item);

        var coverage = new EdmComplexType(Ns, CoverageType);
        coverage.AddStructuralProperty("Mode", EdmPrimitiveTypeKind.String, isNullable: true);
        coverage.AddStructuralProperty("Profile", EdmPrimitiveTypeKind.String, isNullable: true);
        coverage.AddStructuralProperty("ProfileHash", EdmPrimitiveTypeKind.String, isNullable: true);
        coverage.AddStructuralProperty("RelatedRecords", EdmPrimitiveTypeKind.Int32, isNullable: true);
        coverage.AddStructuralProperty("LimitReached", EdmPrimitiveTypeKind.Boolean, isNullable: true);
        coverage.AddStructuralProperty("HasMore", EdmPrimitiveTypeKind.Boolean, isNullable: true);
        model.AddElement(coverage);

        var response = new EdmComplexType(Ns, ResponseType);
        response.AddStructuralProperty(CoreOperations.RollupActivitiesProperty,
            new EdmCollectionTypeReference(new EdmCollectionType(new EdmComplexTypeReference(item, false))));
        response.AddStructuralProperty(CoreOperations.RollupNextCursorProperty, EdmPrimitiveTypeKind.String, isNullable: true);
        response.AddStructuralProperty(CoreOperations.RollupCoverageProperty, new EdmComplexTypeReference(coverage, true));
        model.AddElement(response);

        var action = new EdmAction(Ns, Action, new EdmComplexTypeReference(response, false), isBound: false, entitySetPathExpression: null);
        action.AddParameter(CoreOperations.RollupTargetParameter, new EdmEntityTypeReference(crmBase, false));
        action.AddParameter(CoreOperations.RollupProfileParameter, core.GetString(true));
        action.AddParameter(CoreOperations.RollupModeParameter, core.GetString(true));
        action.AddParameter(CoreOperations.RollupActivityTypesParameter, new EdmCollectionTypeReference(new EdmCollectionType(core.GetString(false))));
        action.AddParameter(CoreOperations.RollupModifiedFromParameter, core.GetDateTimeOffset(true));
        action.AddParameter(CoreOperations.RollupModifiedToParameter, core.GetDateTimeOffset(true));
        action.AddParameter(CoreOperations.RollupPageSizeParameter, core.GetInt32(true));
        action.AddParameter(CoreOperations.RollupCursorParameter, core.GetString(true));
        model.AddElement(action);
        container.AddActionImport(action);
    }
}
