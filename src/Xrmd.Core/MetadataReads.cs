using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;
using Xrmd.Solution;

namespace Xrmd.Core;

/// <summary>
/// The six metadata reads on the model (S.2e3c3b2b1): RetrieveEntity, RetrieveAttribute, RetrieveRelationship, RetrieveOptionSet,
/// RetrieveAllOptionSets and RetrieveAllEntities, answered from the published cache with copies (the store's instances are
/// shared). Their SDK forms (<see cref="CoreOperations.RetrieveEntity"/>, <see cref="CoreOperations.RetrieveAttribute"/>,
/// <see cref="MetadataOperations.Retrieve"/>) wrap <see cref="Execute(IMetadataStore, Request)"/>.
/// </summary>
public static class MetadataReads
{
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "RetrieveEntity", "RetrieveAttribute", "RetrieveRelationship", "RetrieveOptionSet", "RetrieveAllOptionSets", "RetrieveAllEntities",
    };

    /// <summary>The six metadata reads, by their canonical names (looked up ignoring case).</summary>
    public static IReadOnlySet<string> Messages => Names;

    /// <summary>
    /// Runs the metadata read <paramref name="request"/>; the response is named by the canonical name of the message.
    /// <list type="bullet">
    /// <item>RetrieveEntity (<c>LogicalName</c>): <c>EntityMetadata</c>, a <see cref="TableDefinition"/> with its settings
    /// (<see cref="ExportedSettings"/>), its attributes and its relationships, whatever the filters.</item>
    /// <item>RetrieveAttribute (<c>EntityLogicalName</c>, then <c>LogicalName</c>): <c>AttributeMetadata</c>, a
    /// <see cref="ColumnDefinition"/> with its settings.</item>
    /// <item>RetrieveRelationship (<c>Name</c>, else <c>MetadataId</c> over the many-to-many then the one-to-many relationships; a
    /// one-to-many relationship without a saved row has no MetadataId): <c>RelationshipMetadata</c>, a
    /// <see cref="RelationshipDefinition"/>.</item>
    /// <item>RetrieveOptionSet (<c>Name</c>, else <c>MetadataId</c>): <c>OptionSetMetadata</c>, a <see cref="ChoiceSetBase"/>.</item>
    /// <item>RetrieveAllOptionSets: <c>OptionSetMetadata</c>, a <see cref="ChoiceSetBase"/> array.</item>
    /// <item>RetrieveAllEntities (<c>EntityFilters</c>, a <see cref="MetadataFilters"/>; any other value is
    /// <see cref="MetadataFilters.Entity"/>): <c>EntityMetadata</c>, a <see cref="TableDefinition"/> array, with the attributes
    /// for <see cref="MetadataFilters.Attributes"/> and the relationships for <see cref="MetadataFilters.Relationships"/>.</item>
    /// </list>
    /// </summary>
    /// <exception cref="XrmdFaultException">400 for a missing parameter; 404 for an unknown component; 500 for a kept setting that
    /// cannot be shown (<see cref="ExportedSettings"/>).</exception>
    /// <exception cref="NotSupportedException">Not a metadata read.</exception>
    public static Response Execute(IMetadataStore store, Request request) => Execute(store, request, null);

    /// <summary>
    /// <see cref="Execute(IMetadataStore, Request)"/>, and, for the SDK edge, the properties a kept empty element made null on each
    /// definition <see cref="ExportedSettings"/> filled, in the order of the result (RetrieveEntity: the table; RetrieveAttribute: the
    /// column, in <see cref="ExportedSettings.NulledSettings.Properties"/>; RetrieveAllEntities: each table). See
    /// <see cref="ExportedSettings.NulledSettings"/> for why the SDK form needs them.
    /// </summary>
    internal static Response Execute(IMetadataStore store, Request request, List<ExportedSettings.NulledSettings>? nulled)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(request);
        var name = Names.TryGetValue(request.Name ?? "", out var canonical)
            ? canonical
            : throw new NotSupportedException($"Request '{request.Name}' is not a metadata read.");
        var response = new Response { Name = name };
        switch (name)
        {
            case "RetrieveEntity":
                response["EntityMetadata"] = RetrieveEntity(store, request, nulled);
                break;
            case "RetrieveAttribute":
                response["AttributeMetadata"] = RetrieveAttribute(store, request, nulled);
                break;
            case "RetrieveRelationship":
            {
                var relationship = ByNameOrId(request, store.GetRelationshipDefinition,
                    id => store.GetManyToManyDefinitions().Cast<RelationshipDefinition>()
                        .Concat(store.GetOneToManyDefinitions()).FirstOrDefault(r => r.MetadataId == id), "relationship");
                response["RelationshipMetadata"] = MetadataJson.Clone(relationship);
                break;
            }
            case "RetrieveOptionSet":
            {
                var choiceSet = ByNameOrId(request, store.GetChoiceSet,
                    id => store.GetAllChoiceSets().FirstOrDefault(o => o.MetadataId == id), "optionset");
                response["OptionSetMetadata"] = MetadataJson.Clone(choiceSet);
                break;
            }
            case "RetrieveAllOptionSets":
                response["OptionSetMetadata"] = store.GetAllChoiceSets().Select(MetadataJson.Clone).ToArray();
                break;
            default: // RetrieveAllEntities
                response["EntityMetadata"] = RetrieveAllEntities(store, request, nulled);
                break;
        }
        return response;
    }

    /// <summary>RetrieveEntity: a copy of the whole table whatever the filters, with its relationships.</summary>
    private static TableDefinition RetrieveEntity(IMetadataStore store, Request request, List<ExportedSettings.NulledSettings>? nulled)
    {
        var entity = Entity(store, nulled, Table(store, StringParameter(request, "LogicalName")), attributes: true);
        entity.SetRelationships(store.GetOneToManyDefinitions(), store.GetManyToManyDefinitions());
        return entity;
    }

    /// <summary>RetrieveAttribute: a copy of the column (the table is checked before the column's name is read).</summary>
    private static ColumnDefinition RetrieveAttribute(IMetadataStore store, Request request, List<ExportedSettings.NulledSettings>? nulled)
    {
        var entity = Table(store, StringParameter(request, "EntityLogicalName"));
        var name = StringParameter(request, "LogicalName");
        var attribute = entity.Attributes?.FirstOrDefault(a => a.LogicalName == name)
            ?? throw new XrmdFaultException(ErrorCodes.ObjectDoesNotExist, $"Could not find attribute {name} of entity {entity.LogicalName}.", 404);
        if (nulled is null) return ExportedSettings.Attribute(store, entity.LogicalName!, attribute);
        var copy = ExportedSettings.Attribute(store, entity.LogicalName!, attribute, out var properties);
        nulled.Add(new ExportedSettings.NulledSettings(properties, []));
        return copy;
    }

    /// <summary>RetrieveAllEntities: a copy of every table, with what the filters ask for.</summary>
    private static TableDefinition[] RetrieveAllEntities(IMetadataStore store, Request request, List<ExportedSettings.NulledSettings>? nulled)
    {
        var filters = request.Parameters.TryGetValue("EntityFilters", out var f) && f is MetadataFilters given ? given : MetadataFilters.Entity;
        return store.GetAllTables().Select(e =>
        {
            var copy = Entity(store, nulled, e, attributes: filters.HasFlag(MetadataFilters.Attributes));
            if (filters.HasFlag(MetadataFilters.Relationships))
                copy.SetRelationships(store.GetOneToManyDefinitions(), store.GetManyToManyDefinitions());
            return copy;
        }).ToArray();
    }

    /// <summary>The copy of <paramref name="entity"/> with its settings; with <paramref name="nulled"/>, what the SDK edge needs.</summary>
    private static TableDefinition Entity(IMetadataStore store, List<ExportedSettings.NulledSettings>? nulled, TableDefinition entity,
        bool attributes)
    {
        if (nulled is null) return ExportedSettings.Entity(store, entity, attributes);
        var copy = ExportedSettings.Entity(store, entity, attributes, out var settings);
        nulled.Add(settings);
        return copy;
    }

    private static TableDefinition Table(IMetadataStore store, string logicalName) =>
        store.GetTable(logicalName)
        ?? throw new XrmdFaultException(ErrorCodes.ObjectDoesNotExist, $"Could not find an entity with name {logicalName}.", 404);

    private static string StringParameter(Request request, string name) =>
        request.Parameters.TryGetValue(name, out var value) && value is string { Length: > 0 } text
            ? text
            : throw XrmdFaultException.InvalidArgument($"Required parameter '{name}' of request '{request.Name}' is missing.");

    /// <summary>The component named by the request's <c>Name</c>, else by its <c>MetadataId</c>.</summary>
    private static T ByNameOrId<T>(Request request, Func<string, T?> byName, Func<Guid, T?> byId, string kind) where T : class
    {
        if (request.Parameters.TryGetValue("Name", out var n) && n is string { Length: > 0 } name)
            return byName(name) ?? throw NotFound($"Could not find {kind} with Name '{name}'.");
        if (request.Parameters.TryGetValue("MetadataId", out var i) && i is Guid id && id != Guid.Empty)
            return byId(id) ?? throw NotFound($"Could not find {kind} with MetadataId '{id}'.");
        throw XrmdFaultException.InvalidArgument($"Request '{request.Name}' needs a Name or a MetadataId.");
    }

    private static XrmdFaultException NotFound(string message) => new(ErrorCodes.ObjectDoesNotExist, message, 404);
}
