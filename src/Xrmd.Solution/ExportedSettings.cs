using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;

namespace Xrmd.Solution;

/// <summary>
/// The table and column settings xrmverse does not model (notes, search flags, mobile settings, ...) as the
/// export writes them, put on the copies the metadata reads hand out (RetrieveEntity, RetrieveAllEntities,
/// RetrieveAttribute, Web API <c>EntityDefinitions</c>), so that a read and the export never show different values.
/// </summary>
/// <remarks>
/// <para>The values come from the component's kept XML (<see cref="UnmodelledXml"/>: what its solution file gave it) or,
/// with nothing kept (created in xrmverse), from the defaults the export writes. A setting is shown on the property of
/// its element's name; an element the Dataverse type has no property for is not shown (there is nothing to differ). A flag is
/// <c>1</c>/<c>0</c> (or <c>True</c>/<c>False</c>) on a <see cref="bool"/> or the value of a <see cref="ManagedFlag"/>; an empty
/// element is null.</para>
/// <para>What a setting gives is what it gave on the SDK types (S.2e3c3b2b1, pinned by
/// <c>tests/fixtures/metadata-read-golden/exported-settings-outcomes.txt</c>): the model types have the same JSON members, the
/// members only the SDK types have are <see cref="SdkOnlySettings"/>, and a fault or a JSON error names the type the SDK
/// property had (<see cref="SdkTypeNames"/>).</para>
/// <para>The store's definitions are not changed: the updates compare a request with the definition as the read shows it
/// (a retrieved definition sent back unchanged passes; see <see cref="MetadataRequestRules"/>).</para>
/// </remarks>
public static partial class ExportedSettings
{
    private static readonly Dictionary<string, string> NoRenames = new(StringComparer.Ordinal);

    /// <summary>
    /// The settings every SDK metadata type had a public property for and the model types have not, with the name of that
    /// property's type: an empty element is not shown, any other text cannot be shown (500).
    /// </summary>
    private static readonly Dictionary<string, string> SdkOnlySettings = new(StringComparer.Ordinal)
    {
        ["ExtensionData"] = "ExtensionDataObject",
    };

    /// <summary>
    /// The name of the type the SDK property had, by the model property's type, where the two differ (a nullable value,
    /// <see cref="bool"/> and <see cref="string"/> have the same names on both sides).
    /// </summary>
    private static readonly Dictionary<Type, string> SdkTypeNames = new()
    {
        [typeof(ManagedFlag)] = "BooleanManagedProperty",
        [typeof(LabelSet)] = "Label",
        [typeof(RequiredLevelSetting)] = "AttributeRequiredLevelManagedProperty",
        [typeof(ColumnTypeName)] = "AttributeTypeDisplayName",
        [typeof(DateTimeBehaviorName)] = "DateTimeBehavior",
        [typeof(MemoFormatId)] = "MemoFormatName",
        [typeof(TextFormatId)] = "StringFormatName",
        [typeof(ChoiceSet)] = "OptionSetMetadata",
        [typeof(BooleanChoiceSet)] = "BooleanOptionSetMetadata",
        [typeof(ColumnTypeCode)] = "AttributeTypeCode",
        [typeof(List<ColumnDefinition>)] = "AttributeMetadata[]",
        [typeof(List<TableKey>)] = "EntityKeyMetadata[]",
        [typeof(List<TableSetting>)] = "EntitySetting[]",
        [typeof(List<TablePrivilege>)] = "SecurityPrivilegeMetadata[]",
        [typeof(List<OneToManyRelationship>)] = "OneToManyRelationshipMetadata[]",
        [typeof(List<ManyToManyRelationship>)] = "ManyToManyRelationshipMetadata[]",
        [typeof(List<string>)] = "String[]",
    };

    /// <summary>The SDK property types that differ by property, not by type: a list the SDK held as a <c>List`1</c>, not an array.</summary>
    private static readonly Dictionary<string, string> SdkTypeNamesByProperty = new(StringComparer.Ordinal)
    {
        [nameof(ChoiceColumn.ChildPicklistLogicalNames)] = "List`1",
    };

    /// <summary>
    /// The full name of the non-nullable value type the SDK property had, by the model property's type: the type an empty
    /// element (null) could not be read as.
    /// </summary>
    private static readonly Dictionary<Type, string> SdkValueTypeFullNames = new()
    {
        [typeof(bool)] = "System.Boolean",
        [typeof(ColumnTypeCode)] = "Microsoft.Xrm.Sdk.Metadata.AttributeTypeCode",
    };

    /// <summary>A copy of <paramref name="entity"/> with its settings (and, with <paramref name="attributes"/>, its attributes' settings).</summary>
    /// <param name="attributes">Fill the copy's attributes too; false leaves the copy without attributes.</param>
    /// <exception cref="XrmdFaultException">500 Unexpected for a kept setting that cannot be shown on its property (never dropped silently).</exception>
    /// <exception cref="JsonException">An empty kept setting of a property that cannot be null, as the SDK reader failed.</exception>
    public static TableDefinition Entity(IMetadataStore store, TableDefinition entity, bool attributes = true) =>
        Entity(store, entity, attributes, out _);

    /// <summary>
    /// <see cref="Entity(IMetadataStore, TableDefinition, bool)"/>, and the properties a kept empty element made null on the copy
    /// and on each of its attributes (in the order of the copy's attributes), for the SDK edge (see <see cref="NulledSettings"/>).
    /// </summary>
    internal static TableDefinition Entity(IMetadataStore store, TableDefinition entity, bool attributes, out NulledSettings nulled)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(entity);
        var component = $"entity '{entity.LogicalName}'";
        var (type, key) = UnmodelledXml.EntityKey(entity.LogicalName!);
        var kept = SolutionExporter.Kept(store.GetUnmodelledXml(type, key), "entity", component);
        var emptied = new List<string>();
        var copy = Fill(entity, typeof(TableDefinition), Settings(kept, UnmodelledXml.EntityShape, new XElement("entity")), NoRenames, component, emptied);
        // Server-owned (ServerOwnedProperties): custom unless the table is one of the seeded system tables.
        copy.IsCustomEntity = !MetadataStore.IsSystemEntity(entity);
        copy.IsAuditEnabled ??= AuditDefaults.ForEntityFlag(entity.LogicalName!, MetadataStore.IsSystemEntity(entity)); // before the startup upgrade has run
        copy.AutoCreateAccessTeams ??= false; // modelled (plan 2.16): a table without the setting has none
        copy.ChangeTrackingEnabled ??= false; // modelled (plan 2.13): a table without the setting is not tracked
        // Modelled (plan 2.11 A4, A5): a table without the settings has neither notes nor activities; ActivityTypeMask is an
        // activity's own value, set at creation (null for any other table).
        copy.HasNotes ??= false;
        copy.HasActivities ??= false;
        copy.ActivityTypeMask = entity.IsActivity == true ? entity.ActivityTypeMask : null;
        copy.IsDuplicateDetectionEnabled ??= ModelFactory.Flag(false); // modelled (plan 2.15): a table without the setting has none
        // Modelled (plan 4.1a): a table without the setting is not queue-enabled; the read shows the stored shape.
        copy.IsValidForQueue = QueueSchema.SettingManagedFlag(entity.IsValidForQueue?.Value == true);
        copy.CanChangeTrackingBeEnabled = ModelFactory.Flag(ChangeTrackingSchema.CanBeEnabled(entity)); // computed, never stored
        copy.TableType = ElasticTables.NormalizeTableType(entity.TableType); // a table stored without a type is Standard
        if (ElasticTables.IsElastic(entity)) copy.Keys = [ElasticTables.NoSqlKey(entity)]; // computed, never stored
        var columns = new List<ColumnDefinition>();
        var attributesNulled = new List<IReadOnlyList<string>>();
        foreach (var attribute in attributes ? entity.Attributes ?? [] : [])
        {
            columns.Add(Attribute(store, entity.LogicalName!, attribute, out var attributeNulled));
            attributesNulled.Add(attributeNulled);
        }
        copy.Attributes = columns;
        nulled = new NulledSettings(StillNull(copy, emptied), attributesNulled);
        return copy;
    }

    /// <summary>A copy of the attribute <paramref name="attribute"/> of <paramref name="entity"/> with its settings.</summary>
    /// <exception cref="XrmdFaultException">500 Unexpected for a kept setting that cannot be shown on its property.</exception>
    /// <exception cref="JsonException">An empty kept setting of a property that cannot be null, as the SDK reader failed.</exception>
    public static ColumnDefinition Attribute(IMetadataStore store, string entity, ColumnDefinition attribute) =>
        Attribute(store, entity, attribute, out _);

    /// <summary>
    /// <see cref="Attribute(IMetadataStore, string, ColumnDefinition)"/>, and the properties a kept empty element made null on the
    /// copy, for the SDK edge (see <see cref="NulledSettings"/>).
    /// </summary>
    internal static ColumnDefinition Attribute(IMetadataStore store, string entity, ColumnDefinition attribute, out IReadOnlyList<string> nulled)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(attribute);
        var component = $"attribute '{entity}.{attribute.LogicalName}'";
        var (type, key) = UnmodelledXml.AttributeKey(entity, attribute.LogicalName!);
        var kept = SolutionExporter.Kept(store.GetUnmodelledXml(type, key), "attribute", component);
        var emptied = new List<string>();
        var copy = Fill(attribute, typeof(ColumnDefinition), Settings(kept, UnmodelledXml.AttributeShape, Written(attribute)), NoRenames, component, emptied);
        var owner = store.GetTable(entity);
        copy.IsAuditEnabled ??= AuditDefaults.ForAttribute(attribute, owner?.PrimaryIdAttribute);
        copy.IsSecured ??= false; // a column stored before IsSecured was applied
        // Server-owned (ServerOwnedProperties): the Dataverse IsCustomAttribute, see MetadataStore.IsCustomAttribute; the
        // CanBeSecuredFor* flags, computed here from the rule and never from a stored value.
        if (owner is not null)
        {
            copy.IsCustomAttribute = MetadataStore.IsCustomAttribute(owner, attribute);
            FieldSecurability.Apply(owner, copy);
        }
        nulled = StillNull(copy, emptied);
        return copy;
    }

    /// <summary>
    /// The properties a kept empty element made null on a read's copy (<see cref="Properties"/>; <see cref="Attributes"/>: those of
    /// each of the copy's attributes, in its order). The SDK edge needs them: the SDK form of a copy is its bridge
    /// (<see cref="SdkMetadataBridge"/>), which writes no null, so a property the SDK type's constructor sets (a column's
    /// <c>AttributeType</c> and <c>AttributeTypeName</c>, a file column's <c>IsValidForCreate</c> and <c>IsValidForUpdate</c>) would
    /// come back with that default instead of the null the read shows.
    /// </summary>
    internal sealed record NulledSettings(IReadOnlyList<string> Properties, IReadOnlyList<IReadOnlyList<string>> Attributes);

    /// <summary>The properties of <paramref name="emptied"/> that are still null on <paramref name="copy"/> (after the server-owned steps).</summary>
    private static IReadOnlyList<string> StillNull(object copy, List<string> emptied) =>
        emptied.Distinct(StringComparer.Ordinal).Where(p => PropertyOf(copy.GetType(), p)!.GetValue(copy) is null).ToList();

    /// <summary>
    /// The settings the export writes for a column of <paramref name="attribute"/>'s type created in xrmverse, by property
    /// (only those the Dataverse type has).
    /// </summary>
    internal static IReadOnlyDictionary<string, string> AttributeDefaults(ColumnDefinition attribute) =>
        Settings(null, UnmodelledXml.AttributeShape, Written(attribute))
            .Where(s => PropertyOf(attribute.GetType(), s.Name) is not null || SdkOnlySettings.ContainsKey(s.Name))
            .ToDictionary(s => s.Name, s => s.Value, StringComparer.Ordinal);

    /// <summary>What the attribute defaults depend on: the type (<c>datetime</c>, <c>lookup</c>).</summary>
    private static XElement Written(ColumnDefinition attribute) => new("attribute", new XElement("Type", attribute switch
    {
        DateTimeColumn => "datetime",
        LookupColumn => "lookup",
        _ => "",
    }));

    /// <summary>The leaf settings of the kept XML (or the shape's defaults) that xrmverse does not model: (element, value).</summary>
    private static List<(string Name, string Value)> Settings(XElement? kept, UnmodelledShape shape, XElement written) =>
        ((kept ?? shape.Defaults?.Invoke(written))?.Elements() ?? [])
        .Where(e => !UnmodelledXml.IsMarker(e) && !e.HasElements && !shape.Children.Contains(e.Name.LocalName))
        .Select(e => (e.Name.LocalName, e.Value))
        .ToList();

    /// <param name="emptied">Receives the properties set to null (an empty element).</param>
    private static T Fill<T>(T value, Type declared, List<(string Name, string Value)> settings, Dictionary<string, string> renames, string component,
        List<string> emptied)
        where T : class
    {
        var node = JsonSerializer.SerializeToNode(value, declared, MetadataJson.Options)!.AsObject();
        var shown = new List<(PropertyInfo Property, JsonNode? Value, string Element)>();
        foreach (var (element, text) in settings)
        {
            var name = renames.GetValueOrDefault(element, element);
            var property = PropertyOf(value.GetType(), name);
            if (property is null)
            {
                if (SdkOnlySettings.TryGetValue(name, out var sdkType) && text.Length > 0)
                    throw Unshowable(component, element, text, name, sdkType);
                continue; // the Dataverse type shows no such setting (or an empty one of the SDK's own members): nothing to differ
            }
            var json = Json(text, property.PropertyType)
                       ?? throw Unshowable(component, element, text, property);
            node[property.Name] = json.Value;
            shown.Add((property, json.Value, element));
            if (json.Value is null) emptied.Add(property.Name);
        }
        DemandReadable(node, value.GetType());
        var copy = (T)JsonSerializer.Deserialize(node, declared, MetadataJson.Options)!;
        foreach (var (property, expected, element) in shown)
        {
            var actual = property.GetValue(copy);
            var actualJson = actual is null ? null : JsonSerializer.SerializeToNode(actual, property.PropertyType, MetadataJson.Options);
            if (!JsonNode.DeepEquals(actualJson, expected)) throw Unshowable(component, element, expected?.ToJsonString() ?? "", property);
        }
        return copy;
    }

    /// <summary>
    /// The JSON error of the first null (an empty element) of a property that cannot be null, in the order of the JSON, as the
    /// SDK reader raised it: its message names the type the SDK property had and the path (the reader's position in the JSON is
    /// left out; it is an offset into the serialized text, not behaviour).
    /// </summary>
    private static void DemandReadable(JsonObject node, Type runtime)
    {
        // With several empty non-nullable settings the first one reported follows the model's JSON member order, which can differ from the SDK reader's; the golden pins one setting at a time.
        foreach (var (name, json) in node)
        {
            if (json is not null || PropertyOf(runtime, name) is not { } property) continue;
            if (!property.PropertyType.IsValueType || Nullable.GetUnderlyingType(property.PropertyType) is not null) continue;
            var sdkType = SdkValueTypeFullNames.GetValueOrDefault(property.PropertyType)
                          ?? throw new InvalidOperationException($"No SDK type name for the property {name} ({property.PropertyType.Name}).");
            var path = "$." + name;
            throw new JsonException($"The JSON value could not be converted to {sdkType}. Path: {path}", path, null, null);
        }
    }

    private static PropertyInfo? PropertyOf(Type type, string name) => type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);

    /// <summary>The JSON of <paramref name="text"/> as <paramref name="type"/>; null when it is not one (Value null: the property is null).</summary>
    private static Shown? Json(string text, Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (underlying == typeof(string)) return new Shown(JsonValue.Create(text));
        if (text.Length == 0) return new Shown(null);
        if (underlying == typeof(bool)) return Flag(text) is { } flag ? new Shown(JsonValue.Create(flag)) : null;
        if (underlying == typeof(ManagedFlag))
            return Flag(text) is { } managed
                ? new Shown(JsonSerializer.SerializeToNode(ModelFactory.Flag(managed), MetadataJson.Options))
                : null;
        if (underlying == typeof(int))
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? new Shown(JsonValue.Create(number)) : null;
        if (underlying.IsEnum && Enum.TryParse(underlying, text, ignoreCase: true, out var member) && Enum.IsDefined(underlying, member!))
            return new Shown(JsonSerializer.SerializeToNode(member, underlying, MetadataJson.Options));
        return null;
    }

    /// <summary>A JSON value to show (null: the property is null).</summary>
    private readonly record struct Shown(JsonNode? Value);

    private static bool? Flag(string text) => text switch
    {
        "1" => true,
        "0" => false,
        _ when bool.TryParse(text, out var flag) => flag,
        _ => null,
    };

    private static XrmdFaultException Unshowable(string component, string element, string text, PropertyInfo property) =>
        Unshowable(component, element, text, property.Name, SdkTypeName(property));

    private static XrmdFaultException Unshowable(string component, string element, string text, string property, string sdkType) =>
        new(ErrorCodes.Unexpected,
            $"The setting {element} = '{text}' of {component} cannot be shown on its property {property} ({sdkType}).",
            500);

    /// <summary>The name of the type the SDK property of <paramref name="property"/> had (see <see cref="SdkTypeNames"/>).</summary>
    private static string SdkTypeName(PropertyInfo property)
    {
        if (SdkTypeNamesByProperty.TryGetValue(property.Name, out var byProperty)) return byProperty;
        if (SdkTypeNames.TryGetValue(property.PropertyType, out var name)) return name;
        var type = property.PropertyType;
        return Nullable.GetUnderlyingType(type) is not null || type == typeof(bool) || type == typeof(string)
            ? type.Name
            : throw new InvalidOperationException($"No SDK type name for the property {property.Name} ({type.Name}).");
    }
}
