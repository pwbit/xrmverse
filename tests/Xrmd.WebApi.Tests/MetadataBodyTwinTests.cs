using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model;
using Xrmd.Model.Metadata;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// S.2f6d2, Decision 3: <c>MetadataBodies</c>, the metadata body reader on the model, reads every body of the routes as today's SDK
/// reader (<see cref="MetadataRoutesAsBefore"/>) did. For every body today's reader accepts, the model value is the value the S.2f6d1
/// edge read in (<see cref="SdkMetadataBridge"/><c>.ToModel</c> of today's SDK value: the same <see cref="MetadataJson"/> text, the
/// paired runtime type); every body it refuses is refused with the same fault (code, status, text; an exception that was no fault,
/// the same type and text), but for the one expected difference of <see cref="IsRequiredLevelValueDifference"/>. The routes' flows
/// around the reader (the relationship request, <c>CreateCustomerRelationships</c>) are written here on the model, as the controller
/// will run them. <c>MetadataBodies</c> is internal, so it is called by reflection.
/// </summary>
public class MetadataBodyTwinTests
{
    private const string BodiesTypeName = "Xrmd.WebApi.MetadataBodies";
    private const string ComplexLookupType = "ComplexLookupAttributeMetadata";

    private static Type BodiesType =>
        typeof(ODataJson).Assembly.GetType(BodiesTypeName) ?? throw new InvalidOperationException($"{BodiesTypeName} not found.");

    private static object? Call(MethodInfo method, params object?[] arguments)
    {
        try
        {
            return method.Invoke(null, arguments);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    private static MethodInfo Method(Type type, string name) =>
        type.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)
        ?? throw new InvalidOperationException($"{type.Name}.{name} not found.");

    // ==== MetadataBodies by reflection =========================================================================================

    private static T Deserialize<T>(JsonObject body) where T : class =>
        (T)Call(Method(BodiesType, "Deserialize").MakeGenericMethod(typeof(T)), body)!;

    private static JsonObject Typed(JsonObject json, string defaultWireType) =>
        (JsonObject)Call(Method(BodiesType, "Typed"), json, defaultWireType)!;

    private static T ReadAsync<T>(string text, Action<JsonObject> strip) where T : class
    {
        var task = (Task<T>)Call(Method(BodiesType, "ReadAsync").MakeGenericMethod(typeof(T)), Request(text), strip)!;
        return task.GetAwaiter().GetResult();
    }

    private static IReadOnlyDictionary<string, string> SdkTypeTexts =>
        (IReadOnlyDictionary<string, string>)(BodiesType.GetProperty("SdkTypeTexts", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)
                                              ?.GetValue(null)
                                              ?? BodiesType.GetField("SdkTypeTexts", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                                              ?? throw new InvalidOperationException("MetadataBodies.SdkTypeTexts not found."));

    /// <summary><c>ODataJson.ReadBodyAsync</c> (no empty body allowed), as <c>CreateCustomerRelationships</c> reads its body.</summary>
    private static JsonObject ReadObject(string text)
    {
        var task = (Task<JsonObject>)Call(Method(typeof(ODataJson), "ReadBodyAsync"), Request(text), false)!;
        return task.GetAwaiter().GetResult();
    }

    private static HttpRequest Request(string text)
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(text));
        return context.Request;
    }

    // ==== the routes' reads on the model =======================================================================================

    /// <summary>The model root each SDK root of <see cref="MetadataRoutesAsBefore.Readers"/> reads as.</summary>
    private static readonly Dictionary<Type, Type> ModelRoots = new()
    {
        [typeof(EntityMetadata)] = typeof(TableDefinition),
        [typeof(AttributeMetadata)] = typeof(ColumnDefinition),
        [typeof(OptionSetMetadataBase)] = typeof(ChoiceSetBase),
        [typeof(RelationshipMetadataBase)] = typeof(RelationshipDefinition),
    };

    /// <summary>The relationship request on the model: <c>MetadataRoutesAsBefore.RelationshipRequest</c>'s steps on the model types.</summary>
    private static (RelationshipDefinition Relationship, LookupColumn? Lookup, string? Intersect, string IdName) ModelRelationshipRequest(string body)
    {
        JsonObject? lookupJson = null;
        var relationship = ReadAsync<RelationshipDefinition>(body, json =>
        {
            lookupJson = json["Lookup"] as JsonObject;
            json.Remove("Lookup");
            json.Remove(nameof(RelationshipDefinition.MetadataId));
        });
        switch (relationship)
        {
            case ManyToManyRelationship manyToMany:
                return (manyToMany, null, manyToMany.IntersectEntityName ?? manyToMany.SchemaName, "ManyToManyRelationshipId");
            case OneToManyRelationship oneToMany:
                if (lookupJson is null)
                    throw XrmdFaultException.InvalidArgument("A OneToManyRelationshipMetadata needs its Lookup (a LookupAttributeMetadata).");
                MetadataRoutesAsBefore.RemoveServerOwnedAttributeProperties(lookupJson);
                if (Deserialize<ColumnDefinition>(lookupJson) is not LookupColumn lookup)
                    throw XrmdFaultException.InvalidArgument("Lookup must be a Microsoft.Dynamics.CRM.LookupAttributeMetadata.");
                return (oneToMany, lookup, null, "RelationshipId");
            default:
                throw XrmdFaultException.InvalidArgument(
                    "The body must be a Microsoft.Dynamics.CRM.ManyToManyRelationshipMetadata or OneToManyRelationshipMetadata (@odata.type).");
        }
    }

    /// <summary><c>CreateCustomerRelationships</c> on the model: <c>MetadataRoutesAsBefore.CustomerRelationshipsRequest</c>'s steps on the model types.</summary>
    private static (LookupColumn Lookup, OneToManyRelationship[] Relationships, string? Solution) ModelCustomerRequest(string text)
    {
        var body = ReadObject(text);
        LookupColumn? lookup = null;
        OneToManyRelationship[]? relationships = null;
        string? solution = null;
        foreach (var (name, node) in body)
        {
            if (name.StartsWith('@')) continue;
            switch (name)
            {
                case "Lookup":
                    if (node is not JsonObject lookupJson)
                        throw XrmdFaultException.InvalidArgument("Lookup must be a Microsoft.Dynamics.CRM.LookupAttributeMetadata object.");
                    var typed = Typed(lookupJson, "LookupAttributeMetadata");
                    if (typed[MetadataJson.ODataTypeProperty] is JsonValue type && type.TryGetValue<string>(out var typeName)
                        && typeName.TrimStart('#') == MetadataJson.ODataTypePrefix + ComplexLookupType)
                        typed[MetadataJson.ODataTypeProperty] = MetadataJson.ODataTypePrefix + "LookupAttributeMetadata";
                    MetadataRoutesAsBefore.RemoveServerOwnedAttributeProperties(typed);
                    lookup = Deserialize<ColumnDefinition>(typed) as LookupColumn
                             ?? throw XrmdFaultException.InvalidArgument("Lookup must be a Microsoft.Dynamics.CRM.LookupAttributeMetadata.");
                    break;
                case "OneToManyRelationships":
                    if (node is not JsonArray items)
                        throw XrmdFaultException.InvalidArgument("OneToManyRelationships must be a Collection(Microsoft.Dynamics.CRM.OneToManyRelationshipMetadata).");
                    relationships = items.Select(item =>
                    {
                        if (item is not JsonObject relationshipJson)
                            throw XrmdFaultException.InvalidArgument("OneToManyRelationships must hold OneToManyRelationshipMetadata objects.");
                        var relationship = Typed(relationshipJson, "OneToManyRelationshipMetadata");
                        relationship.Remove(nameof(RelationshipDefinition.MetadataId));
                        return Deserialize<RelationshipDefinition>(relationship) as OneToManyRelationship
                               ?? throw XrmdFaultException.InvalidArgument("OneToManyRelationships must hold OneToManyRelationshipMetadata objects.");
                    }).ToArray();
                    break;
                case "SolutionUniqueName":
                    solution = node is JsonValue v && v.TryGetValue<string>(out var s)
                        ? s
                        : throw XrmdFaultException.InvalidArgument("SolutionUniqueName must be a string.");
                    break;
                default:
                    throw XrmdFaultException.InvalidArgument(
                        $"The parameter '{name}' in the request payload is not a valid parameter for the operation '{CustomerColumns.CreateMessage}'.");
            }
        }
        if (lookup is null)
            throw XrmdFaultException.InvalidArgument("The parameter 'Lookup' of the operation 'CreateCustomerRelationships' is required.");
        if (string.IsNullOrEmpty(lookup.LogicalName) && !string.IsNullOrEmpty(lookup.SchemaName))
            lookup.LogicalName = lookup.SchemaName.ToLowerInvariant();
        if (relationships is null)
            throw XrmdFaultException.InvalidArgument("The parameter 'OneToManyRelationships' of the operation 'CreateCustomerRelationships' is required.");
        return (lookup, relationships, solution);
    }

    // ==== the cases ============================================================================================================

    /// <summary>One read of one body: its name, today's read and the read on the model, each giving the values to compare.</summary>
    private sealed record Case(string Name, Func<IReadOnlyList<(string Part, object? Value)>> Sdk, Func<IReadOnlyList<(string Part, object? Value)>> Model);

    private const string OneToManyHead =
        "{\"@odata.type\":\"#Microsoft.Dynamics.CRM.OneToManyRelationshipMetadata\",\"SchemaName\":\"new_f6d2other_new_f6d2base\","
        + "\"ReferencedEntity\":\"new_f6d2other\",\"ReferencingEntity\":\"new_f6d2base\",\"ReferencedAttribute\":\"new_f6d2otherid\",\"Lookup\":";

    private const string CustomerTail =
        ",\"OneToManyRelationships\":[{\"SchemaName\":\"new_f6d2base_customer_account\",\"ReferencedEntity\":\"account\","
        + "\"ReferencingEntity\":\"new_f6d2base\"},{\"SchemaName\":\"new_f6d2base_customer_contact\",\"ReferencedEntity\":\"contact\","
        + "\"ReferencingEntity\":\"new_f6d2base\"}]}";

    private static IEnumerable<Case> Cases()
    {
        foreach (var (route, root, strip) in MetadataRoutesAsBefore.Readers)
        {
            var modelRoot = ModelRoots[root];
            var sdkRead = typeof(MetadataRoutesAsBefore).GetMethod(nameof(MetadataRoutesAsBefore.Read), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(root);
            var modelRead = typeof(MetadataBodyTwinTests).GetMethod(nameof(ReadAsync), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(modelRoot);
            foreach (var (label, body) in MetadataRoutesAsBefore.Bodies(root))
                yield return new Case($"{route}: {label}",
                    () => [("body", Call(sdkRead, body, strip))],
                    () => [("body", Call(modelRead, body, strip))]);
        }

        foreach (var (label, body) in MetadataRoutesAsBefore.Bodies(typeof(RelationshipMetadataBase)))
            yield return RelationshipCase($"POST RelationshipDefinitions: {label}", body);

        foreach (var (label, lookup) in MetadataRoutesAsBefore.Bodies(typeof(LookupAttributeMetadata)))
        {
            yield return RelationshipCase($"POST RelationshipDefinitions, the Lookup: {label}", OneToManyHead + lookup + "}");
            yield return CustomerCase($"POST CreateCustomerRelationships, the Lookup: {label}", "{\"Lookup\":" + lookup + CustomerTail);
        }

        foreach (var (label, body) in MetadataRoutesAsBefore.Bodies(typeof(CreateCustomerRelationshipsRequest)))
            yield return CustomerCase($"POST CreateCustomerRelationships: {label}", body);

        foreach (var c in NestedRequiredLevelCases()) yield return c;
    }

    /// <summary>
    /// A column's <c>RequiredLevel.Value</c> that does not convert (null, an unknown name) inside the bodies that hold a column: a table's
    /// <c>Attributes[n]</c>, the <c>Lookup</c> of a one-to-many, the <c>Lookup</c> of <c>CreateCustomerRelationships</c>
    /// (<see cref="IsRequiredLevelValueDifference"/> at a nested path).
    /// </summary>
    private static IEnumerable<Case> NestedRequiredLevelCases()
    {
        var create = MetadataRoutesAsBefore.Readers[0];
        create.Route.Should().Be("POST EntityDefinitions");
        var sdkRead = typeof(MetadataRoutesAsBefore).GetMethod(nameof(MetadataRoutesAsBefore.Read), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(typeof(EntityMetadata));
        foreach (var (label, value) in new[] { ("null", "null"), ("unknown", "\"NoSuchLevel\"") })
        {
            var table = "{\"LogicalName\":\"new_f6d2base\",\"SchemaName\":\"new_F6d2Base\",\"OwnershipType\":\"UserOwned\",\"Attributes\":["
                        + "{\"@odata.type\":\"#Microsoft.Dynamics.CRM.StringAttributeMetadata\",\"LogicalName\":\"new_name\",\"SchemaName\":\"new_Name\","
                        + "\"MaxLength\":100,\"IsPrimaryName\":true,\"RequiredLevel\":{\"Value\":" + value + "}}]}";
            yield return new Case($"{create.Route}: Attributes[0].RequiredLevel with Value {label}",
                () => [("body", Call(sdkRead, table, create.Strip))],
                () => [("body", ReadAsync<TableDefinition>(table, create.Strip))]);
            var lookup = "{\"@odata.type\":\"#Microsoft.Dynamics.CRM.LookupAttributeMetadata\",\"LogicalName\":\"new_f6d2lookupid\","
                         + "\"SchemaName\":\"new_F6d2LookupId\",\"RequiredLevel\":{\"Value\":" + value + "}}";
            yield return RelationshipCase($"POST RelationshipDefinitions, the Lookup: RequiredLevel with Value {label}", OneToManyHead + lookup + "}");
            yield return CustomerCase($"POST CreateCustomerRelationships, the Lookup: RequiredLevel with Value {label}", "{\"Lookup\":" + lookup + CustomerTail);
        }
    }

    /// <summary>The route group of a case: its name before the first <c>": "</c>.</summary>
    private static string Group(Case c) => c.Name[..c.Name.IndexOf(": ", StringComparison.Ordinal)];

    private static Case RelationshipCase(string name, string body) => new(name,
        () =>
        {
            var (request, idName) = MetadataRoutesAsBefore.RelationshipRequest(body);
            return request switch
            {
                CreateManyToManyRequest m => [("relationship", m.ManyToManyRelationship), ("lookup", null), ("intersect", m.IntersectEntitySchemaName), ("id", idName)],
                CreateOneToManyRequest o => [("relationship", o.OneToManyRelationship), ("lookup", o.Lookup), ("intersect", null), ("id", idName)],
                _ => throw new InvalidOperationException(request.RequestName),
            };
        },
        () =>
        {
            var (relationship, lookup, intersect, idName) = ModelRelationshipRequest(body);
            return [("relationship", relationship), ("lookup", lookup), ("intersect", intersect), ("id", idName)];
        });

    private static Case CustomerCase(string name, string body) => new(name,
        () =>
        {
            var request = (CreateCustomerRelationshipsRequest)MetadataRoutesAsBefore.CustomerRelationshipsRequest(body);
            var parts = new List<(string, object?)> { ("lookup", request.Lookup), ("solution", request.SolutionUniqueName), ("count", request.OneToManyRelationships.Length) };
            parts.AddRange(request.OneToManyRelationships.Select((r, i) => ($"relationship {i}", (object?)r)));
            return parts;
        },
        () =>
        {
            var (lookup, relationships, solution) = ModelCustomerRequest(body);
            var parts = new List<(string, object?)> { ("lookup", lookup), ("solution", solution), ("count", relationships.Length) };
            parts.AddRange(relationships.Select((r, i) => ($"relationship {i}", (object?)r)));
            return parts;
        });

    /// <summary>The outcome of one side: the values read, or the exception thrown.</summary>
    private static (IReadOnlyList<(string Part, object? Value)>? Values, Exception? Fault) Run(Func<IReadOnlyList<(string Part, object? Value)>> read)
    {
        try
        {
            return (read(), null);
        }
        catch (Exception e)
        {
            return (null, e);
        }
    }

    // ==== comparing ============================================================================================================

    /// <summary>The model form of an SDK value, as the S.2f6d1 edge read it in.</summary>
    private static object? ToModel(object? sdk) => sdk switch
    {
        EntityMetadata e => SdkMetadataBridge.ToModel(e),
        AttributeMetadata a => SdkMetadataBridge.ToModel(a),
        OptionSetMetadataBase o => SdkMetadataBridge.ToModel(o),
        RelationshipMetadataBase r => SdkMetadataBridge.ToModel(r),
        _ => sdk,
    };

    /// <summary>The <see cref="MetadataJson"/> text of a model value (its root type, so the discriminator is written), or its text.</summary>
    private static string Text(object? model) => model switch
    {
        null => "null",
        TableDefinition t => MetadataJson.Serialize(t),
        ColumnDefinition c => MetadataJson.SerializeColumn(c),
        ChoiceSetBase c => MetadataJson.SerializeChoiceSet(c),
        RelationshipDefinition r => MetadataJson.SerializeRelationship(r),
        _ => Convert.ToString(model, System.Globalization.CultureInfo.InvariantCulture) ?? "",
    };

    /// <summary>The differences of an accepted body: each part's text and the runtime type pairing.</summary>
    private static IEnumerable<string> ValueDifferences(string name, IReadOnlyList<(string Part, object? Value)> sdk, IReadOnlyList<(string Part, object? Value)> model)
    {
        if (!sdk.Select(p => p.Part).SequenceEqual(model.Select(p => p.Part)))
        {
            yield return $"{name}: parts [{string.Join(", ", sdk.Select(p => p.Part))}] / [{string.Join(", ", model.Select(p => p.Part))}]";
            yield break;
        }
        for (var i = 0; i < sdk.Count; i++)
        {
            var (part, sdkValue) = sdk[i];
            var modelValue = model[i].Value;
            var expected = Text(ToModel(sdkValue));
            var actual = Text(modelValue);
            if (expected != actual) yield return $"{name}, {part}:\n  SDK   {expected}\n  model {actual}";
            if (sdkValue is not null && sdkValue.GetType().Assembly == typeof(EntityMetadata).Assembly)
            {
                var wire = modelValue?.GetType().GetCustomAttribute<WireTypeAttribute>()?.Name;
                if (wire != sdkValue.GetType().Name)
                    yield return $"{name}, {part}: runtime type {modelValue?.GetType().Name} ({wire}) for {sdkValue.GetType().Name}";
            }
        }
    }

    private static string FaultText(Exception e) => e is XrmdFaultException f
        ? $"{nameof(XrmdFaultException)} {f.ErrorCode:X8} {f.HttpStatus} {f.Message}"
        : $"{e.GetType().FullName} {e.Message}";

    [Fact]
    public void Bodies_read_as_the_sdk_reader()
    {
        var differences = new List<string>();
        var accepted = 0;
        var groups = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in Cases())
        {
            groups.TryAdd(Group(c), 0);
            var (sdk, sdkFault) = Run(c.Sdk);
            if (sdkFault is not null) continue;
            accepted++;
            groups[Group(c)]++;
            var (model, modelFault) = Run(c.Model);
            if (modelFault is not null)
            {
                differences.Add($"{c.Name}: accepted today, refused on the model: {FaultText(modelFault)}");
                continue;
            }
            differences.AddRange(ValueDifferences(c.Name, sdk!, model!));
        }

        accepted.Should().BeGreaterThanOrEqualTo(MinimumAccepted);
        groups.Should().HaveCount(Groups).And.OnlyContain(g => g.Value > 0, "each route reads at least one body");
        differences.Should().BeEmpty("every accepted body must read the same; all differences:\n{0}", string.Join("\n", differences));
    }

    /// <summary>The counts measured on the bodies of <see cref="MetadataRoutesAsBefore"/>: a body lost from a group fails the tests.</summary>
    private const int MinimumAccepted = 579, MinimumRefused = 250, Groups = 9, RequiredLevelValueDifferences = 10;

    private const string ManagedPropertyText = "Microsoft.Xrm.Sdk.Metadata.AttributeRequiredLevelManagedProperty";
    private const string EnumText = "Microsoft.Xrm.Sdk.Metadata.AttributeRequiredLevel";

    /// <summary>A converter text naming <see cref="ManagedPropertyText"/> at a path ending in <c>.RequiredLevel.Value</c>.</summary>
    private static readonly System.Text.RegularExpressions.Regex RequiredLevelValueText = new(
        @"^(?<head>.*)" + System.Text.RegularExpressions.Regex.Escape(ManagedPropertyText) + @"(?<tail>\. Path: \$[^ ]*\.RequiredLevel\.Value .*)$",
        System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// The one expected difference (S.2f6d2, Decision 3): where a column's <c>RequiredLevel.Value</c> does not convert (null, an unknown
    /// name), at any path, code and status stay, but System.Text.Json names the enum (<c>…AttributeRequiredLevel</c>), the model's
    /// property type, where today's reader named the containing class (<c>…AttributeRequiredLevelManagedProperty</c>). The model text
    /// must be today's with only that one type name replaced.
    /// </summary>
    private static bool IsRequiredLevelValueDifference(Exception sdk, Exception model) =>
        sdk is XrmdFaultException s && model is XrmdFaultException m
        && s.ErrorCode == m.ErrorCode && s.HttpStatus == m.HttpStatus
        && RequiredLevelValueText.Match(s.Message) is { Success: true } match
        && m.Message == match.Groups["head"].Value + EnumText + match.Groups["tail"].Value;

    [Fact]
    public void Body_faults_read_as_the_sdk_reader()
    {
        var differences = new List<string>();
        var refused = 0;
        var requiredLevelDifferences = new List<string>();
        var groups = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in Cases())
        {
            groups.TryAdd(Group(c), 0);
            var (_, sdkFault) = Run(c.Sdk);
            if (sdkFault is null) continue;
            refused++;
            groups[Group(c)]++;
            var (_, modelFault) = Run(c.Model);
            if (modelFault is null)
            {
                differences.Add($"{c.Name}: refused today ({FaultText(sdkFault)}), accepted on the model");
                continue;
            }
            var expected = FaultText(sdkFault);
            var actual = FaultText(modelFault);
            if (expected == actual) continue;
            if (IsRequiredLevelValueDifference(sdkFault, modelFault))
            {
                requiredLevelDifferences.Add($"{c.Name}:\n  SDK   {expected}\n  model {actual}");
                continue;
            }
            differences.Add($"{c.Name}:\n  SDK   {expected}\n  model {actual}");
        }

        refused.Should().BeGreaterThanOrEqualTo(MinimumRefused);
        groups.Should().HaveCount(Groups).And.OnlyContain(g => g.Value > 0, "each route refuses at least one body");
        requiredLevelDifferences.Should().HaveCount(RequiredLevelValueDifferences,
            "RequiredLevel.Value null and unknown on POST and PUT …/Attributes, in a table's Attributes and in both Lookups; found:\n{0}",
            string.Join("\n", requiredLevelDifferences));
        differences.Should().BeEmpty("every refused body must be refused the same; all differences:\n{0}", string.Join("\n", differences));
    }

    // ==== the SDK type texts ===================================================================================================

    /// <summary>
    /// The pairs of type texts reachable from the four model roots and their SDK pairs: each model metadata type, its public
    /// subclasses (paired by <see cref="WireTypeAttribute"/> with the public SDK class of that name), and each public instance
    /// property's type paired with the type of the SDK property of the same name (nullable, list, array and dictionary forms and
    /// their element types included). Only pairs whose texts differ are kept.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> MeasuredTypeTexts()
    {
        var pairs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<(Type, Type)>();
        var problems = new List<string>();
        var modelAssembly = typeof(TableDefinition).Assembly;
        var sdkTypes = typeof(EntityMetadata).Assembly.GetExportedTypes();

        void Pair(Type model, Type sdk, string where)
        {
            if (!seen.Add((model, sdk))) return;
            var (modelText, sdkText) = (model.ToString(), sdk.ToString());
            if (modelText != sdkText)
            {
                if (pairs.TryGetValue(modelText, out var other) && other != sdkText)
                    problems.Add($"{modelText} pairs with {other} and {sdkText} ({where})");
                pairs[modelText] = sdkText;
            }

            var modelUnder = Nullable.GetUnderlyingType(model);
            var sdkUnder = Nullable.GetUnderlyingType(sdk);
            if (modelUnder is not null || sdkUnder is not null)
            {
                Pair(modelUnder ?? model, sdkUnder ?? sdk, where);
                return;
            }

            if (Element(model) is { } modelElement)
            {
                if (Element(sdk) is { } sdkElement) Pair(modelElement, sdkElement, where + "[]");
                else problems.Add($"{model} is a collection, {sdk} is not ({where})");
                return;
            }

            if (model.Assembly != modelAssembly || !model.IsClass) return;
            foreach (var property in model.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var sdkProperty = sdk.GetProperty(property.Name, BindingFlags.Public | BindingFlags.Instance);
                if (sdkProperty is null) problems.Add($"{sdk} has no property {property.Name} ({where})");
                else Pair(property.PropertyType, sdkProperty.PropertyType, $"{where}.{property.Name}");
            }
            foreach (var derived in modelAssembly.GetExportedTypes().Where(t => t.IsClass && t.BaseType == model))
            {
                var wire = derived.GetCustomAttribute<WireTypeAttribute>()?.Name;
                var sdkDerived = sdkTypes.SingleOrDefault(t => t.IsClass && t.Name == wire && sdk.IsAssignableFrom(t));
                if (sdkDerived is null) problems.Add($"{derived} ({wire}) has no SDK class derived from {sdk}");
                else Pair(derived, sdkDerived, derived.Name);
            }
        }

        Pair(typeof(TableDefinition), typeof(EntityMetadata), nameof(TableDefinition));
        Pair(typeof(ColumnDefinition), typeof(AttributeMetadata), nameof(ColumnDefinition));
        Pair(typeof(RelationshipDefinition), typeof(RelationshipMetadataBase), nameof(RelationshipDefinition));
        Pair(typeof(ChoiceSetBase), typeof(OptionSetMetadataBase), nameof(ChoiceSetBase));

        problems.Should().BeEmpty("the model and SDK types must pair; all problems:\n{0}", string.Join("\n", problems));
        return pairs;
    }

    /// <summary>The element type of an array, a list or a dictionary (its key/value pair), or null; a string is no collection.</summary>
    private static Type? Element(Type type)
    {
        if (type == typeof(string)) return null;
        if (type.IsArray) return type.GetElementType();
        return type.GetInterfaces().Append(type)
            .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))?.GetGenericArguments()[0];
    }

    [Fact]
    public void Sdk_type_texts_cover_every_model_type()
    {
        var measured = MeasuredTypeTexts();
        var table = SdkTypeTexts;

        measured.Keys.Except(table.Keys).Should().BeEmpty("every differing model type text needs its SDK text");
        table.Keys.Except(measured.Keys).Should().BeEmpty("no stale entry");
        table.Should().BeEquivalentTo(measured, "each entry is the SDK type text at the same property");
    }
}
