using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Core.Errors;
using Xrmd.Metadata;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// What <c>MetadataController</c> did with the Web API's metadata bodies and casts before it moved onto the model, frozen as the reference
/// of the twin tests (S.2f6d2): the body reader (<c>ReadBodyAsync</c>, <c>Deserialize</c>, <c>NormalizeInput</c>, <c>TypedMetadata</c>,
/// <c>BaseTypeNames</c>) on a string, the <c>$select</c> names (<c>EntityProperties</c>), the cast check (<c>EnsureCast</c>), the requests
/// <c>POST RelationshipDefinitions</c> and <c>POST CreateCustomerRelationships</c> built from their bodies, and the strips of the routes.
/// Each member is today's body verbatim on the SDK types, citing the controller member it copies; faults are
/// <see cref="XrmdFaultException"/>s, as the routes answered them. <see cref="Bodies"/> lists the bodies of the probes
/// (<c>WebApiMetadataRouteProbeTests</c> reads <see cref="FocusBodies"/>) and of the metadata corpus.
/// </summary>
internal static class MetadataRoutesAsBefore
{
    // ==== MetadataController.BaseTypeNames, EntityProperties, ComplexLookupType ===================================================

    /// <summary>Copy of <c>MetadataController.BaseTypeNames</c>.</summary>
    private static readonly HashSet<string> BaseTypeNames = new(StringComparer.Ordinal)
    {
        MetadataSerializer.ODataTypePrefix + nameof(AttributeMetadata),
        MetadataSerializer.ODataTypePrefix + nameof(OptionMetadata),
        MetadataSerializer.ODataTypePrefix + nameof(OptionSetMetadataBase),
    };

    /// <summary>Copy of <c>MetadataController.EntityProperties</c>: the names <c>$select</c> of <c>EntityDefinitions</c> accepts.</summary>
    internal static IReadOnlySet<string> EntityProperties { get; } =
        typeof(EntityMetadata).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>Copy of <c>MetadataController.ComplexLookupType</c>.</summary>
    private const string ComplexLookupType = "ComplexLookupAttributeMetadata";

    // ==== the body reader ========================================================================================================

    /// <summary>
    /// <c>MetadataController.ReadBodyAsync</c> on the body's text: the text parsed and normalized (<see cref="Normalize"/>), refused unless
    /// it is an object, <paramref name="strip"/> applied, then deserialized (<see cref="Deserialize{T}"/>).
    /// </summary>
    /// <exception cref="XrmdFaultException">400 InvalidArgument, with today's text.</exception>
    internal static T Read<T>(string body, Action<JsonObject> strip) where T : class
    {
        var text = body;
        try
        {
            if (Normalize(JsonNode.Parse(text)) is not JsonObject json)
                throw XrmdFaultException.InvalidArgument("The request body must be a JSON object.");
            strip(json);
            return Deserialize<T>(json);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw XrmdFaultException.InvalidArgument("Invalid request body: " + ex.Message);
        }
        catch (ArgumentException ex)
        {
            // Duplicate property names: JsonObject reads its properties lazily and throws on the first access.
            throw XrmdFaultException.InvalidArgument("Invalid request body: " + ex.Message);
        }
    }

    /// <summary>Copy of <c>MetadataController.Deserialize</c>.</summary>
    internal static T Deserialize<T>(JsonObject body) where T : class
    {
        try
        {
            return body.Deserialize<T>(MetadataSerializer.Options)
                   ?? throw XrmdFaultException.InvalidArgument("The request body must be a JSON object.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw XrmdFaultException.InvalidArgument("Invalid request body: " + ex.Message);
        }
    }

    /// <summary>Copy of <c>MetadataController.NormalizeInput</c>.</summary>
    internal static JsonNode? Normalize(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                var result = new JsonObject();
                if (obj[MetadataSerializer.ODataTypeProperty] is JsonValue v && v.TryGetValue<string>(out var type))
                {
                    type = type.TrimStart('#');
                    if (!BaseTypeNames.Contains(type)) result[MetadataSerializer.ODataTypeProperty] = type;
                }
                else if (obj.ContainsKey(MetadataSerializer.ODataTypeProperty))
                {
                    throw XrmdFaultException.InvalidArgument("@odata.type must be a string.");
                }
                foreach (var (name, child) in obj)
                    if (name != MetadataSerializer.ODataTypeProperty) result[name] = Normalize(child);
                return result;
            case JsonArray array:
                return new JsonArray(array.Select(Normalize).ToArray());
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>Copy of <c>MetadataController.TypedMetadata</c>.</summary>
    internal static JsonObject Typed(JsonObject json, string defaultType)
    {
        var normalized = (JsonObject)Normalize(json)!;
        if (normalized.ContainsKey(MetadataSerializer.ODataTypeProperty)) return normalized;
        var typed = new JsonObject { [MetadataSerializer.ODataTypeProperty] = MetadataSerializer.ODataTypePrefix + defaultType };
        foreach (var (name, child) in normalized.ToList())
        {
            normalized.Remove(name);
            typed[name] = child;
        }
        return typed;
    }

    // ==== the strips of the routes ==============================================================================================

    /// <summary>Copy of <c>MetadataController.RemoveServerOwnedAttributeProperties</c> (<c>POST/PUT …/Attributes</c>, every <c>Lookup</c>).</summary>
    internal static void RemoveServerOwnedAttributeProperties(JsonObject attribute)
    {
        foreach (var name in ServerOwnedProperties.Attribute) attribute.Remove(name);
        attribute.Remove(ServerOwnedProperties.SourceTypeMask); // declared by the column types that can be calculated (ruling K12)
    }

    /// <summary>The strip of <c>MetadataController.CreateEntityAsync</c> (<c>POST EntityDefinitions</c>).</summary>
    internal static void StripCreateEntity(JsonObject body)
    {
        foreach (var name in ServerOwnedProperties.Entity) body.Remove(name);
        if (body[nameof(EntityMetadata.Attributes)] is JsonArray attributes)
            foreach (var a in attributes.OfType<JsonObject>()) RemoveServerOwnedAttributeProperties(a);
    }

    /// <summary>The strip of <c>MetadataController.UpdateEntityAsync</c> (<c>PUT EntityDefinitions(…)</c>).</summary>
    internal static void StripUpdateEntity(JsonObject body) => body.Remove(nameof(EntityMetadata.Attributes));

    /// <summary>The strip of <c>MetadataController.CreateOptionSetAsync</c> (<c>POST GlobalOptionSetDefinitions</c>).</summary>
    internal static void StripCreateOptionSet(JsonObject body) => body.Remove(nameof(OptionSetMetadataBase.MetadataId));

    /// <summary>
    /// The body reads of the routes: the route, the type it reads and the strip it applies (the relationship route through
    /// <see cref="RelationshipRequest"/>, <c>CreateCustomerRelationships</c> through <see cref="CustomerRelationshipsRequest"/>).
    /// </summary>
    internal static IReadOnlyList<(string Route, Type Root, Action<JsonObject> Strip)> Readers { get; } =
    [
        ("POST EntityDefinitions", typeof(EntityMetadata), StripCreateEntity),
        ("PUT EntityDefinitions(…)", typeof(EntityMetadata), StripUpdateEntity),
        ("POST EntityDefinitions(…)/Attributes", typeof(AttributeMetadata), RemoveServerOwnedAttributeProperties),
        ("PUT EntityDefinitions(…)/Attributes(…)", typeof(AttributeMetadata), RemoveServerOwnedAttributeProperties),
        ("POST GlobalOptionSetDefinitions", typeof(OptionSetMetadataBase), StripCreateOptionSet),
    ];

    // ==== MetadataController.EnsureCast ========================================================================================

    /// <summary>Copy of <c>MetadataController.EnsureCast</c>: a cast segment names the attribute's metadata type or one of its base types.</summary>
    internal static void EnsureCast(AttributeMetadata attribute, string cast)
    {
        var type = cast.StartsWith(MetadataSerializer.ODataTypePrefix, StringComparison.Ordinal)
            ? typeof(AttributeMetadata).Assembly.GetType(typeof(AttributeMetadata).Namespace + "." + cast[MetadataSerializer.ODataTypePrefix.Length..])
            : null;
        if (type is null || !typeof(AttributeMetadata).IsAssignableFrom(type))
            throw XrmdFaultException.InvalidArgument($"Unknown attribute metadata type '{cast}'.");
        if (!type.IsInstanceOfType(attribute))
            throw XrmdFaultException.InvalidArgument(
                $"Attribute '{attribute.LogicalName}' is a {attribute.GetType().Name}, not a {type.Name}.");
    }

    // ==== the requests of POST RelationshipDefinitions and POST CreateCustomerRelationships ======================================

    /// <summary>
    /// The request <c>MetadataController.CreateRelationshipAsync</c> built from the body (before the <c>MSCRM.SolutionUniqueName</c>
    /// header and the call), and the name of the result holding the new id.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 InvalidArgument, with today's text.</exception>
    internal static (OrganizationRequest Request, string IdName) RelationshipRequest(string body)
    {
        JsonObject? lookupJson = null;
        var relationship = Read<RelationshipMetadataBase>(body, json =>
        {
            lookupJson = json["Lookup"] as JsonObject;
            json.Remove("Lookup");
            json.Remove(nameof(RelationshipMetadataBase.MetadataId));
        });

        OrganizationRequest request;
        string idName;
        switch (relationship)
        {
            case ManyToManyRelationshipMetadata manyToMany:
                request = new CreateManyToManyRequest
                {
                    ManyToManyRelationship = manyToMany,
                    IntersectEntitySchemaName = manyToMany.IntersectEntityName ?? manyToMany.SchemaName,
                };
                idName = "ManyToManyRelationshipId";
                break;
            case OneToManyRelationshipMetadata oneToMany:
                if (lookupJson is null)
                    throw XrmdFaultException.InvalidArgument("A OneToManyRelationshipMetadata needs its Lookup (a LookupAttributeMetadata).");
                RemoveServerOwnedAttributeProperties(lookupJson);
                if (Deserialize<AttributeMetadata>(lookupJson) is not LookupAttributeMetadata lookup)
                    throw XrmdFaultException.InvalidArgument("Lookup must be a Microsoft.Dynamics.CRM.LookupAttributeMetadata.");
                request = new CreateOneToManyRequest { OneToManyRelationship = oneToMany, Lookup = lookup };
                idName = "RelationshipId";
                break;
            default:
                throw XrmdFaultException.InvalidArgument(
                    "The body must be a Microsoft.Dynamics.CRM.ManyToManyRelationshipMetadata or OneToManyRelationshipMetadata (@odata.type).");
        }
        return (request, idName);
    }

    /// <summary>
    /// The request <c>MetadataController.CreateCustomerRelationshipsAsync</c> built from the body (before the <c>MSCRM.SolutionUniqueName</c>
    /// header and the call); the body read as <c>ODataJson.ReadBodyAsync</c> read it.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 InvalidArgument, with today's text.</exception>
    internal static OrganizationRequest CustomerRelationshipsRequest(string text)
    {
        var body = ReadObject(text);
        var request = new CreateCustomerRelationshipsRequest();
        foreach (var (name, node) in body)
        {
            if (name.StartsWith('@')) continue;
            switch (name)
            {
                case "Lookup":
                    if (node is not JsonObject lookupJson)
                        throw XrmdFaultException.InvalidArgument("Lookup must be a Microsoft.Dynamics.CRM.LookupAttributeMetadata object.");
                    var typed = Typed(lookupJson, nameof(LookupAttributeMetadata));
                    // The action's parameter type is ComplexLookupAttributeMetadata (Learn's example names it): the same properties.
                    if (typed[MetadataSerializer.ODataTypeProperty] is JsonValue type && type.TryGetValue<string>(out var typeName)
                        && typeName.TrimStart('#') == MetadataSerializer.ODataTypePrefix + ComplexLookupType)
                        typed[MetadataSerializer.ODataTypeProperty] = MetadataSerializer.ODataTypePrefix + nameof(LookupAttributeMetadata);
                    RemoveServerOwnedAttributeProperties(typed);
                    request.Lookup = Deserialize<AttributeMetadata>(typed) as LookupAttributeMetadata
                                     ?? throw XrmdFaultException.InvalidArgument("Lookup must be a Microsoft.Dynamics.CRM.LookupAttributeMetadata.");
                    break;
                case "OneToManyRelationships":
                    if (node is not JsonArray items)
                        throw XrmdFaultException.InvalidArgument("OneToManyRelationships must be a Collection(Microsoft.Dynamics.CRM.OneToManyRelationshipMetadata).");
                    request.OneToManyRelationships = items.Select(item =>
                    {
                        if (item is not JsonObject relationshipJson)
                            throw XrmdFaultException.InvalidArgument("OneToManyRelationships must hold OneToManyRelationshipMetadata objects.");
                        var relationship = Typed(relationshipJson, nameof(OneToManyRelationshipMetadata));
                        relationship.Remove(nameof(RelationshipMetadataBase.MetadataId));
                        return Deserialize<RelationshipMetadataBase>(relationship) as OneToManyRelationshipMetadata
                               ?? throw XrmdFaultException.InvalidArgument("OneToManyRelationships must hold OneToManyRelationshipMetadata objects.");
                    }).ToArray();
                    break;
                case "SolutionUniqueName":
                    request.SolutionUniqueName = node is JsonValue v && v.TryGetValue<string>(out var solution)
                        ? solution
                        : throw XrmdFaultException.InvalidArgument("SolutionUniqueName must be a string.");
                    break;
                default:
                    throw XrmdFaultException.InvalidArgument(
                        $"The parameter '{name}' in the request payload is not a valid parameter for the operation '{CustomerColumns.CreateMessage}'.");
            }
        }
        if (request.Lookup is null)
            throw XrmdFaultException.InvalidArgument("The parameter 'Lookup' of the operation 'CreateCustomerRelationships' is required.");
        // Dataverse derives the logical name from the SchemaName when the body gives only the latter (Learn's example does).
        if (string.IsNullOrEmpty(request.Lookup.LogicalName) && !string.IsNullOrEmpty(request.Lookup.SchemaName))
            request.Lookup.LogicalName = request.Lookup.SchemaName.ToLowerInvariant();
        if (request.OneToManyRelationships is null)
            throw XrmdFaultException.InvalidArgument("The parameter 'OneToManyRelationships' of the operation 'CreateCustomerRelationships' is required.");
        return request;
    }

    /// <summary>Copy of <c>ODataJson.ReadBodyAsync</c> (no empty body allowed) on the body's text.</summary>
    private static JsonObject ReadObject(string text)
    {
        try
        {
            var body = JsonNode.Parse(text) as JsonObject ?? throw XrmdFaultException.InvalidArgument("The request body must be a JSON object.");
            _ = body.Count; // JsonObject reads its properties lazily: a duplicate key throws here, not at the caller's first access
            return body;
        }
        catch (JsonException ex)
        {
            throw XrmdFaultException.InvalidArgument("Invalid request body: " + ex.Message);
        }
        catch (ArgumentException ex)
        {
            // Duplicate property names ("An item with the same key has already been added. Key: …").
            throw XrmdFaultException.InvalidArgument("Invalid request body: " + ex.Message);
        }
    }

    /// <summary>
    /// The <c>MSCRM.SolutionUniqueName</c> header as <c>MetadataController.ExecuteAsync</c> set it on a request: the indexer, so a
    /// <c>SolutionUniqueName</c> the body gave keeps its place.
    /// </summary>
    internal static void SetSolutionHeader(OrganizationRequest request, string solution) => request["SolutionUniqueName"] = solution;

    // ==== the bodies ===========================================================================================================

    /// <summary>The names the bodies use: kept components of the probe's organization, so that a body read in reaches no write.</summary>
    internal const string Base = "new_f6d2base", Other = "new_f6d2other", Text = "new_f6d2text", LookupId = "new_f6d2lookupid",
        OneToMany = "new_f6d2other_new_f6d2base", Choice = "new_f6d2choice";

    private const string Ns = "Microsoft.Dynamics.CRM.";

    /// <summary>JSON written with <c>'</c> for <c>"</c> (no text of the bodies holds an apostrophe).</summary>
    private static string J(string text) => text.Replace('\'', '"');

    /// <summary>A label in 1033, as the Web API writes it.</summary>
    internal static string Label(string text) => J("{'LocalizedLabels':[{'Label':'" + text + "','LanguageCode':1033}]}");

    /// <summary>
    /// The public SDK classes assignable to <see cref="AttributeMetadata"/> (itself and the abstract ones included), by name: the
    /// <c>@odata.type</c> values the column bodies take.
    /// </summary>
    internal static IReadOnlyList<string> ColumnTypeNames { get; } =
        typeof(AttributeMetadata).Assembly.GetExportedTypes()
            .Where(t => t.IsClass && typeof(AttributeMetadata).IsAssignableFrom(t))
            .Select(t => t.Name).Order(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Every body of the probes for <paramref name="root"/> (<see cref="FocusBodies"/>), then every definition of the metadata corpus for
    /// it (<c>tests/fixtures/metadata-golden/</c>, read as <c>MetadataRequestRulesTwinTests</c> reads it and written by
    /// <see cref="MetadataSerializer"/>): <see cref="EntityMetadata"/>, <see cref="AttributeMetadata"/>, <see cref="RelationshipMetadataBase"/>,
    /// <see cref="OptionSetMetadataBase"/>, <see cref="LookupAttributeMetadata"/> (the <c>Lookup</c> of a relationship or of
    /// <c>CreateCustomerRelationships</c>) and <see cref="CreateCustomerRelationshipsRequest"/> (whole bodies of that action).
    /// </summary>
    internal static IEnumerable<(string Label, string Body)> Bodies(Type root) => FocusBodies(root).Concat(CorpusBodies(root));

    /// <summary>The bodies of the probe <c>WebApiMetadataRouteProbeTests.Bodies_are_todays</c> for <paramref name="root"/>.</summary>
    internal static IEnumerable<(string Label, string Body)> FocusBodies(Type root)
    {
        if (root == typeof(EntityMetadata)) return EntityBodies();
        if (root == typeof(AttributeMetadata)) return ColumnBodies();
        if (root == typeof(LookupAttributeMetadata)) return LookupBodies();
        if (root == typeof(RelationshipMetadataBase)) return RelationshipBodies();
        if (root == typeof(OptionSetMetadataBase)) return ChoiceBodies();
        if (root == typeof(CreateCustomerRelationshipsRequest)) return CustomerBodies();
        throw new ArgumentException($"No bodies for {root.Name}.", nameof(root));
    }

    /// <summary>The bodies that are no JSON object (each read refuses them).</summary>
    private static IEnumerable<(string, string)> NotObjects() =>
    [
        ("an empty body", ""),
        ("null", "null"),
        ("an array", "[]"),
        ("a number", "1"),
        ("a string", J("'f6d2'")),
        ("true", "true"),
        ("a literal that is no JSON", "f6d2"),
        ("an object cut short", J("{'LogicalName':")),
    ];

    /// <summary>Puts <c>"@odata.type": <paramref name="type"/></c> first or last in <paramref name="members"/> (JSON members, no braces).</summary>
    private static string Typed(string type, string members, bool last = false) =>
        last ? "{" + members + J(",'@odata.type':'") + type + "\"}" : J("{'@odata.type':'") + type + "\"," + members + "}";

    /// <summary><paramref name="json"/> (an object) with <paramref name="members"/> added at its end.</summary>
    private static string Plus(string json, string members) => json[..^1] + "," + J(members) + "}";

    /// <summary><paramref name="json"/> with <paramref name="from"/> replaced by <paramref name="to"/> (both written with <c>'</c>).</summary>
    private static string Swap(string json, string from, string to)
    {
        var old = J(from);
        if (!json.Contains(old, StringComparison.Ordinal)) throw new InvalidOperationException($"'{old}' is not in {json}.");
        return json.Replace(old, J(to), StringComparison.Ordinal);
    }

    // ---- tables

    private static string Primary(string type = "#" + Ns + "StringAttributeMetadata") =>
        Typed(type, J("'LogicalName':'new_name','SchemaName':'new_Name','MaxLength':100,'IsPrimaryName':true,'DisplayName':") + Label("Name")
                    + J(",'RequiredLevel':{'Value':'None'}"));

    private static string TableMembers(string attributes) =>
        J("'LogicalName':'" + Base + "','SchemaName':'new_F6d2Base','DisplayName':") + Label("F6d2 base") + J(",'DisplayCollectionName':")
        + Label("F6d2 bases") + J(",'OwnershipType':'UserOwned','Attributes':[") + attributes + "]";

    private static IEnumerable<(string, string)> EntityBodies()
    {
        var members = TableMembers(Primary());
        var table = "{" + members + "}";
        yield return ("a table, no @odata.type", table);
        yield return ("@odata.type #EntityMetadata first", Typed("#" + Ns + "EntityMetadata", members));
        yield return ("@odata.type EntityMetadata first, no #", Typed(Ns + "EntityMetadata", members));
        yield return ("@odata.type #EntityMetadata last", Typed("#" + Ns + "EntityMetadata", members, last: true));
        yield return ("@odata.type of another type (#OptionSetMetadata)", Typed("#" + Ns + "OptionSetMetadata", members));
        yield return ("@odata.type unknown (#NoSuchMetadata)", Typed("#" + Ns + "NoSuchMetadata", members));
        yield return ("@odata.type a number", J("{'@odata.type':7,") + members + "}");
        yield return ("@odata.type null", J("{'@odata.type':null,") + members + "}");
        yield return ("the primary name column, @odata.type last, no #", "{" + TableMembers(
            Typed(Ns + "StringAttributeMetadata", J("'LogicalName':'new_name','SchemaName':'new_Name','MaxLength':100,'IsPrimaryName':true"), last: true)) + "}");
        yield return ("the primary name column, @odata.type #AttributeMetadata", "{" + TableMembers(Primary("#" + Ns + "AttributeMetadata")) + "}");
        yield return ("the primary name column, no @odata.type", "{" + TableMembers(J("{'LogicalName':'new_name','SchemaName':'new_Name','IsPrimaryName':true}")) + "}");
        yield return ("the primary name column, @odata.type unknown", "{" + TableMembers(Primary("#" + Ns + "NoSuchAttributeMetadata")) + "}");
        yield return ("the primary name column, @odata.type #EnumAttributeMetadata", "{" + TableMembers(Primary("#" + Ns + "EnumAttributeMetadata")) + "}");
        yield return ("the primary name column and a Picklist whose option set and option are typed", "{" + TableMembers(Primary() + ","
            + Typed("#" + Ns + "PicklistAttributeMetadata", J("'LogicalName':'new_f6d2pick','SchemaName':'new_F6d2Pick','OptionSet':")
                + Typed("#" + Ns + "OptionSetMetadata", J("'IsGlobal':false,'OptionSetType':'Picklist','Options':[")
                    + Typed(Ns + "OptionMetadata", J("'Value':1,'Label':") + Label("One"), last: true) + "]"))) + "}");
        yield return ("labels typed (#Label first, LocalizedLabel last)", Swap(table, "'DisplayName':" + Label("F6d2 base").Replace('"', '\''),
            "'DisplayName':{'@odata.type':'#" + Ns + "Label','LocalizedLabels':[{'Label':'F6d2 base','LanguageCode':1033,'@odata.type':'" + Ns + "LocalizedLabel'}]}"));
        yield return ("a property EntityMetadata does not have", Plus(table, "'NoSuchProperty':1"));
        yield return ("a property without a public setter (IsIntersect)", Plus(table, "'IsIntersect':true"));
        yield return ("a server-owned property (ObjectTypeCode)", Plus(table, "'ObjectTypeCode':10999"));
        yield return ("LogicalName a number", Swap(table, "'LogicalName':'" + Base + "'", "'LogicalName':1"));
        yield return ("IsActivity a string", Plus(table, "'IsActivity':'yes'"));
        yield return ("ActivityTypeMask a string", Plus(table, "'ActivityTypeMask':'1'"));
        yield return ("OwnershipType a number", Swap(table, "'OwnershipType':'UserOwned'", "'OwnershipType':1"));
        yield return ("OwnershipType unknown", Swap(table, "'OwnershipType':'UserOwned'", "'OwnershipType':'NoSuchOwnership'"));
        yield return ("DisplayName an array", Swap(table, "'DisplayName':" + Label("F6d2 base").Replace('"', '\''), "'DisplayName':[]"));
        yield return ("Attributes an object", "{" + Swap(TableMembers(""), "'Attributes':[]", "'Attributes':" + Primary().Replace('"', '\'')) + "}");
        yield return ("IsAuditEnabled a Boolean", Plus(table, "'IsAuditEnabled':true"));
        yield return ("IsAuditEnabled with Value null", Plus(table, "'IsAuditEnabled':{'Value':null,'CanBeChanged':true}"));
        yield return ("a LanguageCode null", Swap(table, "'F6d2 bases','LanguageCode':1033", "'F6d2 bases','LanguageCode':null"));
        yield return ("LogicalName twice", Plus(table, "'LogicalName':'" + Base + "'"));
        foreach (var (label, body) in NotObjects()) yield return (label, body);
    }

    // ---- columns

    private static string ColumnMembers() =>
        J("'LogicalName':'" + Text + "','SchemaName':'new_F6d2Text','DisplayName':") + Label("Text") + J(",'RequiredLevel':{'Value':'None'}");

    private static string Options(string options) => J("'OptionSet':{'IsGlobal':false,'OptionSetType':'Picklist','Options':[") + options + "]}";

    private static string Option(int value, string label) => J("{'Value':" + value.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",'Label':") + Label(label) + "}";

    private static IEnumerable<(string, string)> ColumnBodies()
    {
        var members = ColumnMembers();
        foreach (var name in ColumnTypeNames)
        {
            yield return ($"@odata.type #{name} first", Typed("#" + Ns + name, members));
            yield return ($"@odata.type {name} first, no #", Typed(Ns + name, members));
            yield return ($"@odata.type #{name} last", Typed("#" + Ns + name, members, last: true));
        }
        var text = Typed("#" + Ns + "StringAttributeMetadata", members + J(",'MaxLength':100"));
        var pick = "#" + Ns + "PicklistAttributeMetadata";
        yield return ("no @odata.type", "{" + members + "}");
        yield return ("@odata.type #OptionSetMetadata (not a column)", Typed("#" + Ns + "OptionSetMetadata", members));
        yield return ("@odata.type #EntityMetadata (not a column)", Typed("#" + Ns + "EntityMetadata", members));
        yield return ("@odata.type #ComplexLookupAttributeMetadata", Typed("#" + Ns + ComplexLookupType, members));
        yield return ("@odata.type unknown (#NoSuchAttributeMetadata)", Typed("#" + Ns + "NoSuchAttributeMetadata", members));
        yield return ("@odata.type in lower case", Typed("#microsoft.dynamics.crm.stringattributemetadata", members));
        yield return ("@odata.type without its namespace", Typed("#StringAttributeMetadata", members));
        yield return ("@odata.type of the SDK namespace", Typed("Microsoft.Xrm.Sdk.Metadata.StringAttributeMetadata", members));
        yield return ("@odata.type empty", Typed("", members));
        yield return ("@odata.type #", Typed("#", members));
        yield return ("@odata.type ##StringAttributeMetadata", Typed("##" + Ns + "StringAttributeMetadata", members));
        yield return ("@odata.type a number", J("{'@odata.type':7,") + members + "}");
        yield return ("@odata.type null", J("{'@odata.type':null,") + members + "}");
        yield return ("@odata.type an object", J("{'@odata.type':{},") + members + "}");
        yield return ("@odata.type twice", Plus(Typed("#" + Ns + "StringAttributeMetadata", members), "'@odata.type':'#" + Ns + "MemoAttributeMetadata'"));
        yield return ("a Picklist, its option set typed #OptionSetMetadata first", Typed(pick, members + ","
            + J("'OptionSet':") + Typed("#" + Ns + "OptionSetMetadata", J("'IsGlobal':false,'OptionSetType':'Picklist','Options':[") + Option(1, "One") + "]")));
        yield return ("a Picklist, its option set typed OptionSetMetadata last, no #", Typed(pick, members + ","
            + J("'OptionSet':") + Typed(Ns + "OptionSetMetadata", J("'IsGlobal':false,'OptionSetType':'Picklist','Options':[") + Option(1, "One") + "]", last: true)));
        yield return ("a Picklist, its option set typed #OptionSetMetadataBase", Typed(pick, members + ","
            + J("'OptionSet':") + Typed("#" + Ns + "OptionSetMetadataBase", J("'IsGlobal':false,'OptionSetType':'Picklist','Options':[") + Option(1, "One") + "]")));
        yield return ("a Picklist, its option set untyped, an option typed #OptionMetadata", Typed(pick, members + ","
            + Options(Typed("#" + Ns + "OptionMetadata", J("'Value':1,'Label':") + Label("One")))));
        yield return ("a Picklist, its option set typed #BooleanOptionSetMetadata", Typed(pick, members + ","
            + J("'OptionSet':") + Typed("#" + Ns + "BooleanOptionSetMetadata", J("'TrueOption':") + Option(1, "Yes") + J(",'FalseOption':") + Option(0, "No"))));
        yield return ("a Picklist, an option typed #StateOptionMetadata", Typed(pick, members + ","
            + Options(Typed("#" + Ns + "StateOptionMetadata", J("'Value':1,'DefaultStatus':2,'Label':") + Label("One")))));
        yield return ("a Picklist, an option typed unknown", Typed(pick, members + ","
            + Options(Typed("#" + Ns + "NoSuchOptionMetadata", J("'Value':1,'Label':") + Label("One")))));
        yield return ("a Boolean, its option set and options typed", Typed("#" + Ns + "BooleanAttributeMetadata", members + ","
            + J("'OptionSet':") + Typed("#" + Ns + "BooleanOptionSetMetadata",
                J("'TrueOption':") + Typed("#" + Ns + "OptionMetadata", J("'Value':1,'Label':") + Label("Yes"))
                + J(",'FalseOption':") + Typed(Ns + "OptionMetadata", J("'Value':0,'Label':") + Label("No"), last: true))));
        yield return ("a Boolean, its option set typed #OptionSetMetadata", Typed("#" + Ns + "BooleanAttributeMetadata", members + ","
            + J("'OptionSet':") + Typed("#" + Ns + "OptionSetMetadata", J("'Options':[]"))));
        yield return ("a String, labels typed (#Label first, LocalizedLabel last)", Swap(text, "'DisplayName':" + Label("Text").Replace('"', '\''),
            "'DisplayName':{'@odata.type':'#" + Ns + "Label','LocalizedLabels':[{'Label':'Text','LanguageCode':1033,'@odata.type':'" + Ns + "LocalizedLabel'}]}"));
        yield return ("a String, RequiredLevel typed", Swap(text, "'RequiredLevel':{'Value':'None'}",
            "'RequiredLevel':{'@odata.type':'#" + Ns + "AttributeRequiredLevelManagedProperty','Value':'None'}"));
        yield return ("a property the type does not have", Plus(text, "'NoSuchProperty':1"));
        yield return ("a property of another column type (Targets on a String)", Plus(text, "'Targets':['account']"));
        yield return ("a property without a public setter (IsPrimaryName)", Plus(text, "'IsPrimaryName':true"));
        yield return ("a property without a public setter (ColumnNumber)", Plus(text, "'ColumnNumber':7"));
        yield return ("a server-owned property (IsCustomAttribute)", Plus(text, "'IsCustomAttribute':false"));
        yield return ("LogicalName a number", Swap(text, "'LogicalName':'" + Text + "'", "'LogicalName':1"));
        yield return ("LogicalName null", Swap(text, "'LogicalName':'" + Text + "'", "'LogicalName':null"));
        yield return ("MaxLength a string", Swap(text, "'MaxLength':100", "'MaxLength':'100'"));
        yield return ("MaxLength a decimal number", Swap(text, "'MaxLength':100", "'MaxLength':100.5"));
        yield return ("MaxLength null", Swap(text, "'MaxLength':100", "'MaxLength':null"));
        yield return ("IsSecured a string", Plus(text, "'IsSecured':'yes'"));
        yield return ("DisplayName an array", Swap(text, "'DisplayName':" + Label("Text").Replace('"', '\''), "'DisplayName':[]"));
        yield return ("DisplayName a string", Swap(text, "'DisplayName':" + Label("Text").Replace('"', '\''), "'DisplayName':'Text'"));
        yield return ("LocalizedLabels an object", Swap(text, "'LocalizedLabels':[{'Label':'Text','LanguageCode':1033}]", "'LocalizedLabels':{'Label':'Text','LanguageCode':1033}"));
        yield return ("a LanguageCode null", Swap(text, "'Text','LanguageCode':1033", "'Text','LanguageCode':null"));
        yield return ("a LanguageCode a string", Swap(text, "'Text','LanguageCode':1033", "'Text','LanguageCode':'1033'"));
        yield return ("RequiredLevel an array", Swap(text, "'RequiredLevel':{'Value':'None'}", "'RequiredLevel':[]"));
        yield return ("RequiredLevel a string", Swap(text, "'RequiredLevel':{'Value':'None'}", "'RequiredLevel':'None'"));
        yield return ("RequiredLevel with Value null", Swap(text, "'RequiredLevel':{'Value':'None'}", "'RequiredLevel':{'Value':null}"));
        yield return ("RequiredLevel with Value unknown", Swap(text, "'RequiredLevel':{'Value':'None'}", "'RequiredLevel':{'Value':'NoSuchLevel'}"));
        yield return ("RequiredLevel with Value a number", Swap(text, "'RequiredLevel':{'Value':'None'}", "'RequiredLevel':{'Value':2}"));
        yield return ("IsValidForAdvancedFind a Boolean", Plus(text, "'IsValidForAdvancedFind':true"));
        yield return ("FormatName a string", Plus(text, "'FormatName':'Email'"));
        yield return ("a Lookup, Targets an object", Typed("#" + Ns + "LookupAttributeMetadata", members + J(",'Targets':{'account':true}")));
        yield return ("a Lookup, Targets a string", Typed("#" + Ns + "LookupAttributeMetadata", members + J(",'Targets':'account'")));
        yield return ("a Lookup, Targets [null]", Typed("#" + Ns + "LookupAttributeMetadata", members + J(",'Targets':[null]")));
        yield return ("a Picklist, Options an object", Typed(pick, members + "," + J("'OptionSet':{'IsGlobal':false,'OptionSetType':'Picklist','Options':") + Option(1, "One") + "}"));
        yield return ("a Picklist, an option Value a string", Typed(pick, members + "," + Options(J("{'Value':'1','Label':") + Label("One") + "}")));
        yield return ("LogicalName twice", Plus(text, "'LogicalName':'" + Text + "'"));
        foreach (var (label, body) in NotObjects()) yield return (label, body);
    }

    // ---- lookups (the Lookup of a one-to-many, the Lookup of CreateCustomerRelationships)

    private static string LookupMembers() =>
        J("'LogicalName':'" + LookupId + "','SchemaName':'new_F6d2LookupId','DisplayName':") + Label("Lookup") + J(",'RequiredLevel':{'Value':'None'}");

    private static string Lookup(string? type = "#" + Ns + "LookupAttributeMetadata") => type is null ? "{" + LookupMembers() + "}" : Typed(type, LookupMembers());

    private static IEnumerable<(string, string)> LookupBodies()
    {
        var members = LookupMembers();
        var lookup = Lookup();
        yield return ("@odata.type #LookupAttributeMetadata first", lookup);
        yield return ("@odata.type LookupAttributeMetadata first, no #", Typed(Ns + "LookupAttributeMetadata", members));
        yield return ("@odata.type #LookupAttributeMetadata last", Typed("#" + Ns + "LookupAttributeMetadata", members, last: true));
        yield return ("no @odata.type", Lookup(null));
        yield return ("@odata.type #ComplexLookupAttributeMetadata", Lookup("#" + Ns + ComplexLookupType));
        yield return ("@odata.type ComplexLookupAttributeMetadata last, no #", Typed(Ns + ComplexLookupType, members, last: true));
        yield return ("@odata.type #AttributeMetadata", Lookup("#" + Ns + "AttributeMetadata"));
        yield return ("@odata.type #StringAttributeMetadata (not a lookup)", Lookup("#" + Ns + "StringAttributeMetadata"));
        yield return ("@odata.type #MultiSelectPicklistAttributeMetadata (not a lookup)", Lookup("#" + Ns + "MultiSelectPicklistAttributeMetadata"));
        yield return ("@odata.type unknown", Lookup("#" + Ns + "NoSuchAttributeMetadata"));
        yield return ("@odata.type a number", J("{'@odata.type':7,") + members + "}");
        yield return ("only a SchemaName", Typed("#" + Ns + "LookupAttributeMetadata", J("'SchemaName':'new_F6d2LookupId'")));
        yield return ("only a SchemaName, no @odata.type", J("{'SchemaName':'new_F6d2LookupId'}"));
        yield return ("an empty object", "{}");
        yield return ("Targets given", Plus(lookup, "'Targets':['" + Other + "']"));
        yield return ("Targets an object", Plus(lookup, "'Targets':{}"));
        yield return ("LogicalName a number", Swap(lookup, "'LogicalName':'" + LookupId + "'", "'LogicalName':1"));
        yield return ("a property the type does not have", Plus(lookup, "'NoSuchProperty':1"));
        yield return ("a server-owned property (IsCustomAttribute)", Plus(lookup, "'IsCustomAttribute':false"));
        yield return ("LogicalName twice", Plus(lookup, "'LogicalName':'" + LookupId + "'"));
    }

    // ---- relationships

    private static string OneToManyMembers(string? lookup = null) =>
        J("'SchemaName':'" + OneToMany + "','ReferencedEntity':'" + Other + "','ReferencingEntity':'" + Base + "','ReferencedAttribute':'" + Other
          + "id','Lookup':") + (lookup ?? Lookup());

    private static string ManyToManyMembers() =>
        J("'SchemaName':'" + OneToMany + "','Entity1LogicalName':'" + Base + "','Entity2LogicalName':'" + Other + "','IntersectEntityName':'" + OneToMany + "'");

    private static IEnumerable<(string, string)> RelationshipBodies()
    {
        var oneToMany = OneToManyMembers();
        var manyToMany = ManyToManyMembers();
        foreach (var (name, members) in new[] { ("OneToManyRelationshipMetadata", oneToMany), ("ManyToManyRelationshipMetadata", manyToMany) })
        {
            yield return ($"@odata.type #{name} first", Typed("#" + Ns + name, members));
            yield return ($"@odata.type {name} first, no #", Typed(Ns + name, members));
            yield return ($"@odata.type #{name} last", Typed("#" + Ns + name, members, last: true));
        }
        var o2m = "#" + Ns + "OneToManyRelationshipMetadata";
        var typed = Typed(o2m, oneToMany);
        yield return ("no @odata.type, a one-to-many with its Lookup", "{" + oneToMany + "}");
        yield return ("@odata.type #RelationshipMetadataBase", Typed("#" + Ns + "RelationshipMetadataBase", oneToMany));
        yield return ("@odata.type unknown", Typed("#" + Ns + "NoSuchRelationshipMetadata", oneToMany));
        yield return ("@odata.type #AttributeMetadata (a base name of another root)", Typed("#" + Ns + "AttributeMetadata", oneToMany));
        yield return ("@odata.type a number", J("{'@odata.type':7,") + oneToMany + "}");
        yield return ("a one-to-many, its Lookup without @odata.type", Typed(o2m, OneToManyMembers(Lookup(null))));
        yield return ("a one-to-many, its Lookup typed LookupAttributeMetadata last, no #", Typed(o2m,
            OneToManyMembers(Typed(Ns + "LookupAttributeMetadata", LookupMembers(), last: true))));
        yield return ("a one-to-many, its Lookup a StringAttributeMetadata", Typed(o2m, OneToManyMembers(Lookup("#" + Ns + "StringAttributeMetadata"))));
        yield return ("a one-to-many, its Lookup typed #ComplexLookupAttributeMetadata", Typed(o2m, OneToManyMembers(Lookup("#" + Ns + ComplexLookupType))));
        yield return ("a one-to-many, its Lookup typed unknown", Typed(o2m, OneToManyMembers(Lookup("#" + Ns + "NoSuchAttributeMetadata"))));
        yield return ("a one-to-many, its Lookup a string", Typed(o2m, OneToManyMembers(J("'" + LookupId + "'"))));
        yield return ("a one-to-many, its Lookup null", Typed(o2m, OneToManyMembers("null")));
        yield return ("a one-to-many, its Lookup's @odata.type a number", Typed(o2m, OneToManyMembers(J("{'@odata.type':7,") + LookupMembers() + "}")));
        yield return ("a one-to-many, its Lookup's LogicalName a number", Typed(o2m, OneToManyMembers(Swap(Lookup(), "'LogicalName':'" + LookupId + "'", "'LogicalName':1"))));
        yield return ("a many-to-many with a Lookup", Typed("#" + Ns + "ManyToManyRelationshipMetadata", manyToMany + J(",'Lookup':") + Lookup()));
        yield return ("a many-to-many without IntersectEntityName", Typed("#" + Ns + "ManyToManyRelationshipMetadata",
            Swap(manyToMany, ",'IntersectEntityName':'" + OneToMany + "'", "")));
        yield return ("CascadeConfiguration typed", Plus(typed, "'CascadeConfiguration':{'@odata.type':'#" + Ns + "CascadeConfiguration','Delete':'RemoveLink'}"));
        yield return ("CascadeConfiguration with Delete unknown", Plus(typed, "'CascadeConfiguration':{'Delete':'NoSuchCascade'}"));
        yield return ("CascadeConfiguration an array", Plus(typed, "'CascadeConfiguration':[]"));
        yield return ("AssociatedMenuConfiguration with Order a string", Plus(typed, "'AssociatedMenuConfiguration':{'Order':'1'}"));
        yield return ("RelationshipType of the other kind", Plus(typed, "'RelationshipType':'ManyToManyRelationship'"));
        yield return ("a property the type does not have", Plus(typed, "'NoSuchProperty':1"));
        yield return ("a property of the other kind (Entity1LogicalName on a one-to-many)", Plus(typed, "'Entity1LogicalName':'" + Base + "'"));
        yield return ("a property without a public setter (IsManaged)", Plus(typed, "'IsManaged':true"));
        yield return ("a server-owned property (MetadataId)", Plus(typed, "'MetadataId':'d0d0d0d0-0000-4000-8000-0000f6d21999'"));
        yield return ("SchemaName a number", Swap(typed, "'SchemaName':'" + OneToMany + "'", "'SchemaName':1"));
        yield return ("IsCustomizable a Boolean", Plus(typed, "'IsCustomizable':true"));
        yield return ("IsValidForAdvancedFind a string", Plus(typed, "'IsValidForAdvancedFind':'yes'"));
        yield return ("SchemaName twice", Plus(typed, "'SchemaName':'" + OneToMany + "'"));
        foreach (var (label, body) in NotObjects()) yield return (label, body);
    }

    // ---- global choices

    private static string ChoiceMembers() =>
        J("'Name':'" + Choice + "','DisplayName':") + Label("F6d2 choice") + J(",'IsGlobal':true,'OptionSetType':'Picklist','Options':[") + Option(100000000, "One") + "]";

    private static IEnumerable<(string, string)> ChoiceBodies()
    {
        var members = ChoiceMembers();
        var boolean = J("'Name':'" + Choice + "','DisplayName':") + Label("F6d2 choice") + J(",'IsGlobal':true,'OptionSetType':'Boolean','TrueOption':")
                      + Option(1, "Yes") + J(",'FalseOption':") + Option(0, "No");
        foreach (var (name, body) in new[] { ("OptionSetMetadata", members), ("BooleanOptionSetMetadata", boolean) })
        {
            yield return ($"@odata.type #{name} first", Typed("#" + Ns + name, body));
            yield return ($"@odata.type {name} first, no #", Typed(Ns + name, body));
            yield return ($"@odata.type #{name} last", Typed("#" + Ns + name, body, last: true));
        }
        var typed = Typed("#" + Ns + "OptionSetMetadata", members);
        var option = Option(100000000, "One").Replace('"', '\'');
        string WithOption(string replacement) => Swap(typed, option, replacement);
        yield return ("no @odata.type", "{" + members + "}");
        yield return ("@odata.type #OptionSetMetadataBase", Typed("#" + Ns + "OptionSetMetadataBase", members));
        yield return ("@odata.type OptionSetMetadataBase last, no #", Typed(Ns + "OptionSetMetadataBase", members, last: true));
        yield return ("@odata.type #OptionMetadata (a base name of another root)", Typed("#" + Ns + "OptionMetadata", members));
        yield return ("@odata.type unknown", Typed("#" + Ns + "NoSuchOptionSetMetadata", members));
        yield return ("@odata.type a number", J("{'@odata.type':7,") + members + "}");
        yield return ("an option typed #OptionMetadata", WithOption("{'@odata.type':'#" + Ns + "OptionMetadata'," + option[1..]));
        yield return ("an option typed StateOptionMetadata last, no #", WithOption(option[..^1] + ",'@odata.type':'" + Ns + "StateOptionMetadata'}"));
        yield return ("an option typed #StatusOptionMetadata", WithOption("{'@odata.type':'#" + Ns + "StatusOptionMetadata','State':0," + option[1..]));
        yield return ("an option typed unknown", WithOption("{'@odata.type':'#" + Ns + "NoSuchOptionMetadata'," + option[1..]));
        yield return ("an option's @odata.type a number", WithOption("{'@odata.type':7," + option[1..]));
        yield return ("a property the type does not have", Plus(typed, "'NoSuchProperty':1"));
        yield return ("a property of the other kind (TrueOption on an OptionSetMetadata)", Plus(typed, "'TrueOption':" + Option(1, "Yes").Replace('"', '\'')));
        yield return ("a property without a public setter (IsManaged)", Plus(typed, "'IsManaged':true"));
        yield return ("a server-owned property (MetadataId)", Plus(typed, "'MetadataId':'d0d0d0d0-0000-4000-8000-0000f6d21998'"));
        yield return ("Name a number", Swap(typed, "'Name':'" + Choice + "'", "'Name':1"));
        yield return ("IsGlobal a string", Swap(typed, "'IsGlobal':true", "'IsGlobal':'yes'"));
        yield return ("OptionSetType unknown", Swap(typed, "'OptionSetType':'Picklist'", "'OptionSetType':'NoSuchType'"));
        yield return ("OptionSetType a number out of range", Swap(typed, "'OptionSetType':'Picklist'", "'OptionSetType':99"));
        yield return ("Options an object", Swap(typed, "[" + option + "]", option));
        yield return ("Options holding a number", Swap(typed, "[" + option + "]", "[1]"));
        yield return ("an option Value a string", Swap(typed, "'Value':100000000", "'Value':'100000000'"));
        yield return ("an option Value null", Swap(typed, "'Value':100000000", "'Value':null"));
        yield return ("an option Color a number", Swap(typed, "'Value':100000000", "'Value':100000000,'Color':255"));
        yield return ("Name twice", Plus(typed, "'Name':'" + Choice + "'"));
        foreach (var (label, body) in NotObjects()) yield return (label, body);
    }

    // ---- CreateCustomerRelationships

    private static string CustomerRelationshipMembers(string target) =>
        J("'SchemaName':'new_f6d2base_customer_" + target + "','ReferencedEntity':'" + target + "','ReferencingEntity':'" + Base
            + "','CascadeConfiguration':{'Delete':'RemoveLink'}");

    private static string CustomerRelationship(string target, string? type = null) =>
        type is null ? "{" + CustomerRelationshipMembers(target) + "}" : Typed(type, CustomerRelationshipMembers(target));

    private static string Customer(string? lookup, string? relationships, string? more = null)
    {
        var parts = new List<string>();
        if (lookup is not null) parts.Add(J("'Lookup':") + lookup);
        if (relationships is not null) parts.Add(J("'OneToManyRelationships':") + relationships);
        if (more is not null) parts.Add(J(more));
        return "{" + string.Join(",", parts) + "}";
    }

    private static IEnumerable<(string, string)> CustomerBodies()
    {
        var two = "[" + CustomerRelationship("account") + "," + CustomerRelationship("contact") + "]";
        string Items(string first, string second) => "[" + first + "," + second + "]";
        var body = Customer(Lookup(), two);
        yield return ("Lookup and two relationships", body);
        yield return ("SolutionUniqueName in the body", Customer(Lookup(), two, "'SolutionUniqueName':'f6d2solution'"));
        yield return ("SolutionUniqueName first in the body", J("{'SolutionUniqueName':'f6d2solution',") + body[1..]);
        yield return ("an annotation (@odata.context)", J("{'@odata.context':'f6d2',") + body[1..]);
        yield return ("the relationships first", Customer(null, two, "'Lookup':" + Lookup().Replace('"', '\'')));
        yield return ("the lookup without @odata.type", Customer(Lookup(null), two));
        yield return ("the lookup typed #ComplexLookupAttributeMetadata", Customer(Lookup("#" + Ns + ComplexLookupType), two));
        yield return ("the lookup typed ComplexLookupAttributeMetadata, no #", Customer(Lookup(Ns + ComplexLookupType), two));
        yield return ("the lookup typed #StringAttributeMetadata", Customer(Lookup("#" + Ns + "StringAttributeMetadata"), two));
        yield return ("the lookup typed #AttributeMetadata", Customer(Lookup("#" + Ns + "AttributeMetadata"), two));
        yield return ("the lookup typed unknown", Customer(Lookup("#" + Ns + "NoSuchAttributeMetadata"), two));
        yield return ("the lookup with only a SchemaName", Customer(J("{'SchemaName':'new_F6d2LookupId'}"), two));
        yield return ("the lookup with only a SchemaName, typed", Customer(Typed("#" + Ns + "LookupAttributeMetadata", J("'SchemaName':'new_F6d2LookupId'")), two));
        yield return ("the lookup with an empty LogicalName and a SchemaName",
            Customer(Typed("#" + Ns + "LookupAttributeMetadata", J("'LogicalName':'','SchemaName':'new_F6d2LookupId'")), two));
        yield return ("the lookup an empty object", Customer("{}", two));
        yield return ("the lookup a string", Customer(J("'" + LookupId + "'"), two));
        yield return ("the lookup an array", Customer("[]", two));
        yield return ("the lookup a number", Customer("1", two));
        yield return ("the lookup null", Customer("null", two));
        yield return ("the lookup's @odata.type a number", Customer(J("{'@odata.type':7,") + LookupMembers() + "}", two));
        yield return ("OneToManyRelationships missing", Customer(Lookup(), null));
        yield return ("OneToManyRelationships empty", Customer(Lookup(), "[]"));
        yield return ("OneToManyRelationships an object", Customer(Lookup(), CustomerRelationship("account")));
        yield return ("OneToManyRelationships a string", Customer(Lookup(), J("'" + OneToMany + "'")));
        yield return ("OneToManyRelationships null", Customer(Lookup(), "null"));
        yield return ("an item that is no object (a string)", Customer(Lookup(), Items(CustomerRelationship("account"), J("'contact'"))));
        yield return ("an item null", Customer(Lookup(), Items(CustomerRelationship("account"), "null")));
        yield return ("items typed #OneToManyRelationshipMetadata and OneToManyRelationshipMetadata", Customer(Lookup(),
            Items(CustomerRelationship("account", "#" + Ns + "OneToManyRelationshipMetadata"), CustomerRelationship("contact", Ns + "OneToManyRelationshipMetadata"))));
        yield return ("an item typed #ManyToManyRelationshipMetadata", Customer(Lookup(),
            Items(CustomerRelationship("account", "#" + Ns + "ManyToManyRelationshipMetadata"), CustomerRelationship("contact"))));
        yield return ("an item typed unknown", Customer(Lookup(),
            Items(CustomerRelationship("account", "#" + Ns + "NoSuchRelationshipMetadata"), CustomerRelationship("contact"))));
        yield return ("an item with a MetadataId", Customer(Lookup(),
            Items(Plus(CustomerRelationship("account"), "'MetadataId':'d0d0d0d0-0000-4000-8000-0000f6d21997'"), CustomerRelationship("contact"))));
        string FirstItem(string first) => Customer(Lookup(), Items(first, CustomerRelationship("contact")));
        var account = CustomerRelationship("account");
        yield return ("an item typed #OneToManyRelationshipMetadata last",
            FirstItem(Typed("#" + Ns + "OneToManyRelationshipMetadata", CustomerRelationshipMembers("account"), last: true)));
        yield return ("an item's @odata.type a number", FirstItem(J("{'@odata.type':7,") + CustomerRelationshipMembers("account") + "}"));
        yield return ("an item's @odata.type null", FirstItem(J("{'@odata.type':null,") + CustomerRelationshipMembers("account") + "}"));
        yield return ("an item typed #RelationshipMetadataBase (the base name)", FirstItem(CustomerRelationship("account", "#" + Ns + "RelationshipMetadataBase")));
        yield return ("an item typed #AttributeMetadata (a base name of another root)", FirstItem(CustomerRelationship("account", "#" + Ns + "AttributeMetadata")));
        yield return ("an item with a property the type does not have", FirstItem(Plus(account, "'NoSuchProperty':1")));
        yield return ("an item with a property of the other kind (Entity1LogicalName)", FirstItem(Plus(account, "'Entity1LogicalName':'" + Base + "'")));
        yield return ("an item with a property without a public setter (IsManaged)", FirstItem(Plus(account, "'IsManaged':true")));
        yield return ("an item with CascadeConfiguration an array", FirstItem(Swap(account, "'CascadeConfiguration':{'Delete':'RemoveLink'}", "'CascadeConfiguration':[]")));
        yield return ("an item with CascadeConfiguration's Delete unknown", FirstItem(Swap(account, "'Delete':'RemoveLink'", "'Delete':'NoSuchCascade'")));
        yield return ("an item with ReferencedEntity a number", FirstItem(Swap(account, "'ReferencedEntity':'account'", "'ReferencedEntity':1")));
        yield return ("an item with SchemaName twice", FirstItem(Plus(account, "'SchemaName':'new_f6d2base_customer_account'")));
        yield return ("an item with @odata.type twice", FirstItem(Plus(CustomerRelationship("account", "#" + Ns + "OneToManyRelationshipMetadata"),
            "'@odata.type':'#" + Ns + "OneToManyRelationshipMetadata'")));
        yield return ("an item with SchemaName a number", Customer(Lookup(),
            Items(Swap(CustomerRelationship("account"), "'SchemaName':'new_f6d2base_customer_account'", "'SchemaName':1"), CustomerRelationship("contact"))));
        yield return ("SolutionUniqueName a number", Customer(Lookup(), two, "'SolutionUniqueName':7"));
        yield return ("SolutionUniqueName null", Customer(Lookup(), two, "'SolutionUniqueName':null"));
        yield return ("SolutionUniqueName an object", Customer(Lookup(), two, "'SolutionUniqueName':{}"));
        yield return ("an unknown parameter", Customer(Lookup(), two, "'NoSuchParameter':1"));
        yield return ("a parameter in another casing (lookup)", J("{'lookup':") + Lookup() + J(",'OneToManyRelationships':") + two + "}");
        yield return ("Lookup twice", Customer(Lookup(), two, "'Lookup':" + Lookup().Replace('"', '\'')));
        foreach (var (label, text) in NotObjects()) yield return (label, text);
    }

    // ---- the metadata corpus

    private static IEnumerable<(string Label, string Body)> CorpusBodies(Type root)
    {
        var corpus = Path.Combine(RepoRoot(), "tests", "fixtures", "metadata-golden");
        IEnumerable<string> Files(string directory, string pattern) =>
            Directory.EnumerateFiles(Path.Combine(corpus, directory), pattern).Order(StringComparer.Ordinal);
        string Name(string file) => "corpus " + Path.GetRelativePath(corpus, file).Replace('\\', '/');
        if (root == typeof(EntityMetadata))
            return Files("tables", "*.json").Concat(Files("full", "EntityMetadata*.json"))
                .Order(StringComparer.Ordinal).Select(f => (Name(f), MetadataSerializer.Serialize(ReadTable(File.ReadAllText(f)))));
        if (root == typeof(AttributeMetadata))
            return Files("full", "*AttributeMetadata*.json")
                .Select(f => (Name(f), MetadataSerializer.SerializeAttribute(MetadataSerializer.DeserializeAttribute(File.ReadAllText(f)))));
        if (root == typeof(LookupAttributeMetadata))
            return Files("full", "LookupAttributeMetadata*.json")
                .Select(f => (Name(f), MetadataSerializer.SerializeAttribute(MetadataSerializer.DeserializeAttribute(File.ReadAllText(f)))));
        if (root == typeof(RelationshipMetadataBase))
            return Files("full", "*RelationshipMetadata*.json")
                .Select(f => (Name(f), MetadataSerializer.SerializeRelationship(MetadataSerializer.DeserializeRelationship(File.ReadAllText(f)))));
        if (root == typeof(OptionSetMetadataBase))
            return Files("full", "*OptionSetMetadata*.json")
                .Select(f => (Name(f), MetadataSerializer.SerializeOptionSet(MetadataSerializer.DeserializeOptionSet(File.ReadAllText(f)))));
        return [];
    }

    /// <summary>
    /// A corpus table as <c>MetadataRequestRulesTwinTests</c> reads it: the SDK reader cannot read <c>Privileges</c> (no usable
    /// constructor) nor <c>Keys[].AsyncJob</c>, so those are left out.
    /// </summary>
    private static EntityMetadata ReadTable(string json)
    {
        var node = JsonNode.Parse(json)!.AsObject();
        node.Remove(nameof(EntityMetadata.Privileges));
        if (node[nameof(EntityMetadata.Keys)] is JsonArray keys)
            foreach (var key in keys.OfType<JsonObject>()) key.Remove(nameof(EntityKeyMetadata.AsyncJob));
        return MetadataSerializer.Deserialize(node.ToJsonString());
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("xrmverse.sln not found.");
    }

    /// <summary>The text of a request's parameters: each key in order (for the twin tests' failure messages).</summary>
    internal static string KeysText(OrganizationRequest request) =>
        new StringBuilder(request.RequestName).Append('(').Append(string.Join(", ", request.Parameters.Keys)).Append(')').ToString();
}
