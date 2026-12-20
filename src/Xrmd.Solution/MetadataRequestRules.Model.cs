using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;

namespace Xrmd.Solution;

/// <summary>
/// The request rules on the own metadata model (S.2f6d1, Decision 6): each public member here is the twin of the member of the same
/// name of its SDK half, <c>MetadataRequestRulesSdk</c> (S.2i3a, Decision 2), with the same body over the model types (the SDK member
/// is named in each summary), the same names in the same order and the same faults (<c>MetadataRequestRulesTwinTests</c>). The string
/// tables and the JSON-only helpers both classes use are kept here.
/// </summary>
public static class MetadataRequestRules
{
    private const string ODataType = MetadataJson.ODataTypeProperty;

    /// <summary>The entity properties a create takes (the others are table settings). Internal for its SDK half (S.2i3a, Decision 3).</summary>
    internal static readonly HashSet<string> CreatedEntityProperties = new(StringComparer.Ordinal)
    {
        ODataType, nameof(TableDefinition.LogicalName), nameof(TableDefinition.SchemaName), nameof(TableDefinition.DisplayName),
        nameof(TableDefinition.DisplayCollectionName), nameof(TableDefinition.Description), nameof(TableDefinition.EntitySetName),
        nameof(TableDefinition.OwnershipType), nameof(TableDefinition.IsActivity), nameof(TableDefinition.Attributes),
        nameof(TableDefinition.HasChanged), nameof(TableDefinition.PrimaryIdAttribute), nameof(TableDefinition.PrimaryNameAttribute),
        nameof(TableDefinition.IsAuditEnabled), nameof(TableDefinition.AutoCreateAccessTeams), nameof(TableDefinition.ChangeTrackingEnabled),
        // Plan 2.11 (A4, A5): the store applies them and their rules.
        nameof(TableDefinition.HasNotes), nameof(TableDefinition.HasActivities), nameof(TableDefinition.ActivityTypeMask),
        nameof(TableDefinition.IsDuplicateDetectionEnabled), nameof(TableDefinition.TableType),
        // Plan 4.1a: the store applies it and its rule.
        nameof(TableDefinition.IsValidForQueue),
    };

    /// <summary>
    /// The entity properties UpdateEntity does not take (changed through their own messages).
    /// Internal for its SDK half (S.2i3a, Decision 3).
    /// </summary>
    internal static readonly HashSet<string> EntityChildren = new(StringComparer.Ordinal)
    {
        nameof(TableDefinition.Attributes), nameof(TableDefinition.OneToManyRelationships), nameof(TableDefinition.ManyToOneRelationships),
        nameof(TableDefinition.ManyToManyRelationships), nameof(TableDefinition.Privileges), nameof(TableDefinition.Keys),
    };

    /// <summary>
    /// Never compared: the name (it identifies the component), the client's change flag, the JSON type.
    /// Internal for its SDK half (S.2i3a, Decision 3).
    /// </summary>
    internal static readonly HashSet<string> Identity = new(StringComparer.Ordinal)
    {
        ODataType, nameof(TableDefinition.HasChanged), nameof(TableDefinition.LogicalName),
    };

    /// <summary>The labels the store applies. Internal for its SDK half (S.2i3a, Decision 3).</summary>
    internal static readonly HashSet<string> EntityLabels = new(StringComparer.Ordinal)
    {
        nameof(TableDefinition.DisplayName), nameof(TableDefinition.DisplayCollectionName), nameof(TableDefinition.Description),
    };

    /// <summary>Internal for its SDK half (S.2i3a, Decision 3).</summary>
    internal static readonly HashSet<string> AttributeLabels = new(StringComparer.Ordinal)
    {
        nameof(ColumnDefinition.DisplayName), nameof(ColumnDefinition.Description),
    };

    /// <summary>
    /// The properties of an existing option the store applies: its labels and its background colour.
    /// Internal for its SDK half (S.2i3a, Decision 3).
    /// </summary>
    internal static readonly HashSet<string> AppliedOptionProperties = new(StringComparer.Ordinal)
    {
        nameof(ChoiceOption.Label), nameof(ChoiceOption.Description), nameof(ChoiceOption.Color),
    };

    /// <summary>
    /// The properties UpdateOptionSet applies to a global option set: the labels and the options.
    /// Internal for its SDK half (S.2i3a, Decision 3).
    /// </summary>
    internal static readonly HashSet<string> OptionSetApplied = new(StringComparer.Ordinal)
    {
        nameof(ChoiceSet.DisplayName), nameof(ChoiceSet.Description), nameof(ChoiceSet.Options),
    };

    /// <summary>
    /// The <c>FormulaDefinition</c> of the column types that can be calculated (plan 2.12a).
    /// Internal for its SDK half (S.2i3a, Decision 3).
    /// </summary>
    internal const string CalculatedFormula = "FormulaDefinition";

    /// <summary>
    /// The column properties that neither <see cref="ExportedSettings.AttributeDefaults(ColumnDefinition)"/> nor the store model, with the
    /// only value the export writes for them (null: none; the export has no element for it): the <c>DisplayMask</c> bits the
    /// export writes as <c>ValidForAdvancedFind|ValidForForm|ValidForGrid</c> and the read flag are true; the deprecation and
    /// inheritance markers, the column number and the linked attribute are not written at all. (The <c>CanBeSecuredFor*</c>
    /// flags are server-owned: <see cref="ServerOwnedProperties"/> clears them, and reads compute them.)
    /// Internal for its SDK half (S.2i3a, Decision 3).
    /// </summary>
    internal static readonly Dictionary<string, string?> UnwrittenAttributeSettings = new(StringComparer.Ordinal)
    {
        [nameof(ColumnDefinition.IsValidForAdvancedFind)] = "1",
        [nameof(ColumnDefinition.IsValidForForm)] = "1",
        [nameof(ColumnDefinition.IsValidForGrid)] = "1",
        [nameof(ColumnDefinition.IsValidForRead)] = "1",
        [nameof(ColumnDefinition.DeprecatedVersion)] = null,
        [nameof(ColumnDefinition.InheritsFrom)] = null,
        [nameof(ColumnDefinition.ColumnNumber)] = null,
        [nameof(ColumnDefinition.LinkedAttributeId)] = null,
    };

    // ---- create -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// The model twin of <c>DemandSupportedEntity(EntityMetadata, bool, bool)</c> (S.2f6d1, Decision 6):
    /// a table xrmverse can hold: when <paramref name="isNew"/>, owned by a user or the organization (null: the default, user,
    /// unless <paramref name="ownershipRequired"/>: a solution file always states it). A custom activity (<c>IsActivity</c>, plan
    /// 2.11 A4) is accepted here; the metadata store checks its own rules (user owned, primary column <c>Subject</c>, ...).
    /// </summary>
    /// <exception cref="XrmdFaultException">400 naming the entity and what is not supported.</exception>
    public static void DemandSupportedEntity(TableDefinition entity, bool isNew, bool ownershipRequired = false)
    {
        ArgumentNullException.ThrowIfNull(entity);
        // The model enum prints each value as its SDK twin does (ModelEnumTextTests.Enums_print_alike).
        var ownership = entity.OwnershipType ?? (ownershipRequired ? null : TableOwnership.UserOwned);
        if (isNew && ownership is not (TableOwnership.UserOwned or TableOwnership.OrganizationOwned))
            throw XrmdFaultException.InvalidArgument(
                $"Entity '{entity.LogicalName}' has the ownership '{ownership}', which xrmverse does not support (only user and organization owned).");
    }

    /// <summary>
    /// The model twin of <c>DemandOnlyModelledSettings(EntityMetadata, string?)</c> (S.2f6d1, Decision 6):
    /// a created table carries no setting xrmverse does not model (notes, colors, quick create, ...), except with the value the
    /// export writes for a table created in xrmverse; its primary name, when given, is the primary name attribute's. The
    /// server-owned properties are cleared first (<see cref="ServerOwnedProperties"/>); the primary key is the server's (a given
    /// <c>PrimaryIdAttribute</c> is ignored: the store names it, an existing ruling).
    /// </summary>
    /// <param name="primaryName">The logical name of the primary name attribute.</param>
    /// <exception cref="XrmdFaultException">400 naming the property.</exception>
    public static void DemandOnlyModelledSettings(TableDefinition entity, string? primaryName)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var name = entity.LogicalName;
        if (entity.PrimaryNameAttribute is { } given && given != primaryName)
            throw XrmdFaultException.InvalidArgument(
                $"Entity '{name}': PrimaryNameAttribute '{given}' is not the primary name attribute '{primaryName}'.");

        ElasticTables.DemandValidEntity(entity); // the table type and what an elastic table cannot be (plan 3.4, ruling E9)
        DemandCreatableAuditSetting(entity.IsAuditEnabled, $"Entity '{name}'", fixedValue: null);
        foreach (var (property, value) in ModelJson(entity, typeof(TableDefinition)))
        {
            if (CreatedEntityProperties.Contains(property) || value is null || value is JsonArray { Count: 0 }) continue;
            // A custom activity is available offline (plan 2.11 A4): true is the one value it takes.
            if (property == nameof(TableDefinition.IsAvailableOffline) && entity.IsActivity == true)
            {
                if (Text(value) == "1") continue;
                throw XrmdFaultException.InvalidArgument($"Entity '{name}': IsAvailableOffline of a custom activity can only be true.");
            }
            var expected = UnmodelledXml.EntityDefault(property);
            if (expected is not null && Text(value) is { } text && text == Normalize(expected)) continue;
            throw XrmdFaultException.InvalidArgument(expected is null
                ? $"Entity '{name}': the property {property} is not modelled by xrmverse and cannot be set."
                : $"Entity '{name}': {property} = {value.ToJsonString()} is not supported by xrmverse (only the default, {expected}).");
        }
    }

    /// <summary>
    /// The model twin of <c>DemandOnlyModelledAttributeSettings(AttributeMetadata, string?)</c>
    /// (S.2f6d1, Decision 6): a created column carries no setting xrmverse does not model (auditing, sorting, search flags, IME
    /// mode, ...) except with the value the export writes for a column created in xrmverse (<see cref="ExportedSettings"/>), so
    /// that RetrieveAttribute and the export never differ. Checked for CreateAttribute, the attributes of CreateEntity and the
    /// lookup of CreateOneToMany; the server-owned properties are cleared first.
    /// </summary>
    /// <param name="attribute">The attribute to create.</param>
    /// <param name="entity">The logical name of its entity, for the error.</param>
    /// <exception cref="XrmdFaultException">400 naming the property.</exception>
    public static void DemandOnlyModelledAttributeSettings(ColumnDefinition attribute, string? entity)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        var defaults = ExportedSettings.AttributeDefaults(attribute);
        DemandCreatableAuditSetting(attribute.IsAuditEnabled, $"Attribute '{entity}.{attribute.LogicalName}'", AuditDefaults.ForAttribute(attribute));
        foreach (var (property, value) in ModelJson(attribute, typeof(ColumnDefinition)))
        {
            if (value is null || property == nameof(ColumnDefinition.IsAuditEnabled)) continue;
            if (!defaults.TryGetValue(property, out var expected))
            {
                if (!UnwrittenAttributeSettings.TryGetValue(property, out expected)) continue;
                if (expected is null)
                    throw XrmdFaultException.InvalidArgument(
                        $"Attribute '{entity}.{attribute.LogicalName}': the property {property} is not modelled by xrmverse and cannot be set.");
            }
            if (Text(value) is { } text && string.Equals(text, Normalize(expected), StringComparison.OrdinalIgnoreCase)) continue;
            throw XrmdFaultException.InvalidArgument(
                $"Attribute '{entity}.{attribute.LogicalName}': {property} = {value.ToJsonString()} is not supported by xrmverse (only the default, {expected}).");
        }
    }

    /// <summary>
    /// The model twin of the SDK <c>DemandCreatableAuditSetting</c> (S.2f6d1, Decision 6): a created table or column takes either
    /// value of <c>IsAuditEnabled</c>, but not a managed property that says it cannot change, nor another managed property name. A
    /// column that cannot change (<paramref name="fixedValue"/>) takes only its fixed value.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 naming <c>IsAuditEnabled</c>.</exception>
    private static void DemandCreatableAuditSetting(ManagedFlag? given, string what, ManagedFlag? fixedValue)
    {
        if (given is null) return;
        if (!given.CanBeChanged)
            throw XrmdFaultException.InvalidArgument($"{what}: IsAuditEnabled cannot be created with CanBeChanged false.");
        if (given.ManagedPropertyLogicalName is { } managed
            && !string.Equals(managed, AuditDefaults.ManagedPropertyName, StringComparison.OrdinalIgnoreCase))
            throw XrmdFaultException.InvalidArgument(
                $"{what}: the ManagedPropertyLogicalName of IsAuditEnabled is '{AuditDefaults.ManagedPropertyName}', not '{managed}'.");
        if (fixedValue is { CanBeChanged: false } && given.Value != fixedValue.Value)
            throw XrmdFaultException.InvalidArgument(
                $"{what}: IsAuditEnabled cannot be {(given.Value ? "enabled" : "disabled")}: its value is fixed to {(fixedValue.Value ? "true" : "false")}.");
    }

    /// <summary>
    /// The model twin of the SDK <c>UnappliedAuditChanges</c> (S.2f6d1, Decision 6): what an update asks of <c>IsAuditEnabled</c>
    /// that xrmverse does not apply: a changed value while the current setting cannot be changed, a managed property that says it
    /// cannot change, or another managed property name. A <c>CanBeChanged</c> of true on a setting that cannot change is not a
    /// request (a new object has it by default): only a changed value is.
    /// Known limit: a Web API body that sends <c>CanBeChanged</c> true explicitly is read the same way, because the request reaches
    /// this check as an object (<see cref="ManagedFlag"/>, whose <c>CanBeChanged</c> defaults to true) that no longer tells a given
    /// value from the default.
    /// </summary>
    private static IEnumerable<string> UnappliedAuditChanges(ManagedFlag? current, ManagedFlag? changes)
    {
        if (changes is null || current is null) yield break;
        if (changes.Value != current.Value && !current.CanBeChanged) yield return nameof(TableDefinition.IsAuditEnabled);
        if (!changes.CanBeChanged && current.CanBeChanged) yield return nameof(TableDefinition.IsAuditEnabled) + ".CanBeChanged";
        if (changes.ManagedPropertyLogicalName is { } managed
            && !string.Equals(managed, AuditDefaults.ManagedPropertyName, StringComparison.OrdinalIgnoreCase))
            yield return nameof(TableDefinition.IsAuditEnabled) + ".ManagedPropertyLogicalName";
    }

    // ---- update -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// The model twin of <c>UnappliedEntityChanges(EntityMetadata, EntityMetadata)</c>
    /// (S.2f6d1, Decision 6): the properties of <paramref name="changes"/> that differ from <paramref name="current"/> and that
    /// UpdateEntity does not apply: anything but the labels, <c>IsAuditEnabled</c>, <c>AutoCreateAccessTeams</c>,
    /// <c>ChangeTrackingEnabled</c>, <c>HasActivities</c>, <c>HasNotes</c>, <c>IsDuplicateDetectionEnabled</c> and <c>IsValidForQueue</c>
    /// (the store applies their rules; the child collections are not part of UpdateEntity and are not compared). <c>IsActivity</c> and
    /// <c>ActivityTypeMask</c> are compared: they cannot change.
    /// </summary>
    public static IReadOnlyList<string> UnappliedEntityChanges(TableDefinition current, TableDefinition changes)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(changes);
        var differences = Differences(ModelJson(current, typeof(TableDefinition)), ModelJson(changes, typeof(TableDefinition)),
            ModelJson(new TableDefinition(), typeof(TableDefinition)),
            property => Identity.Contains(property) || EntityChildren.Contains(property) || EntityLabels.Contains(property)
                        || property is nameof(TableDefinition.IsAuditEnabled) or nameof(TableDefinition.AutoCreateAccessTeams)
                            or nameof(TableDefinition.ChangeTrackingEnabled) or nameof(TableDefinition.HasActivities) or nameof(TableDefinition.HasNotes)
                            or nameof(TableDefinition.IsDuplicateDetectionEnabled) or nameof(TableDefinition.IsValidForQueue), "");
        differences.AddRange(UnappliedAuditChanges(current.IsAuditEnabled, changes.IsAuditEnabled));
        return differences;
    }

    /// <summary>
    /// The model twin of <c>UnappliedAttributeChanges(AttributeMetadata, AttributeMetadata, bool)</c>
    /// (S.2f6d1, Decision 6): the properties of <paramref name="changes"/> that differ from <paramref name="current"/> and that
    /// UpdateAttribute does not apply: anything but the labels, the required level, <c>IsSecured</c> (the store applies the securable
    /// rule), <c>AutoNumberFormat</c> and <c>MaxLength</c> (text), <c>MaxLength</c> (memo), <c>MaxSizeInKB</c> (file, image),
    /// <c>CanStoreFullImage</c> and <c>IsPrimaryImage</c> (image) and the options of a choice, a multi-select choice, a <c>statecode</c>
    /// or a <c>statuscode</c> column (new options, the labels of existing ones), and the <c>FormulaDefinition</c> and <c>SourceType</c>
    /// of a calculated column (the store re-validates the formula and refuses a <c>SourceType</c> change, plan 2.12a ruling K4);
    /// <c>SourceTypeMask</c> is the server's and never compared. With <paramref name="labelsOnly"/> (a system component for a restricted
    /// caller), anything but the labels. The type is not compared (the store refuses a type change).
    /// </summary>
    public static IReadOnlyList<string> UnappliedAttributeChanges(ColumnDefinition current, ColumnDefinition changes, bool labelsOnly)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(changes);
        var enumOptions = changes is ChoiceColumnBase && current is ChoiceColumnBase;
        var maxLength = changes is TextColumn or MemoColumn;
        var differences = Differences(ModelJson(current, typeof(ColumnDefinition)), ModelJson(changes, typeof(ColumnDefinition)),
            ModelJson(New(changes), typeof(ColumnDefinition)),
            property => Identity.Contains(property) || AttributeLabels.Contains(property) || property == nameof(ColumnDefinition.IsAuditEnabled)
                        || property == ServerOwnedProperties.SourceTypeMask // computed by every read (plan 2.12a, ruling K12)
                        || (enumOptions && property == nameof(ChoiceColumnBase.OptionSet))
                        // A calculated column's definition (ruling K4): the store re-validates the formula and refuses a SourceType change.
                        || (!labelsOnly && property is nameof(ColumnDefinition.SourceType) or CalculatedFormula)
                        || (!labelsOnly && (property == nameof(ColumnDefinition.RequiredLevel) || property == nameof(ColumnDefinition.IsSecured)
                                            || (changes is TextColumn && property == nameof(ColumnDefinition.AutoNumberFormat))
                                            || (maxLength && property == nameof(TextColumn.MaxLength))
                                            || (changes is FileColumn && property == nameof(FileColumn.MaxSizeInKB))
                                            || (changes is ImageColumn && property is nameof(ImageColumn.MaxSizeInKB)
                                                or nameof(ImageColumn.CanStoreFullImage) or nameof(ImageColumn.IsPrimaryImage)))),
            "");
        differences.AddRange(UnappliedAuditChanges(current.IsAuditEnabled, changes.IsAuditEnabled));
        if (labelsOnly && changes.IsAuditEnabled is { } audit && current.IsAuditEnabled is { } now && audit.Value != now.Value
            && !differences.Contains(nameof(ColumnDefinition.IsAuditEnabled)))
            differences.Add(nameof(ColumnDefinition.IsAuditEnabled));
        if (enumOptions && ((ChoiceColumnBase)changes).OptionSet is { } set)
            differences.AddRange(OptionSetDifferences(((ChoiceColumnBase)current).OptionSet, set, labelsOnly));
        return differences;
    }

    /// <summary>
    /// The model twin of <c>UnappliedOptionSetChanges(OptionSetMetadata, OptionSetMetadata)</c>
    /// (S.2f6d1, Decision 6): the properties of <paramref name="changes"/> that differ from <paramref name="current"/> and that
    /// UpdateOptionSet does not apply to a global option set: anything but the labels and the options (new ones are added, the labels
    /// of existing ones changed; the other properties of an existing option are compared as in UnappliedAttributeChanges).
    /// </summary>
    public static IReadOnlyList<string> UnappliedOptionSetChanges(ChoiceSet current, ChoiceSet changes)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(changes);
        return OptionSetDifferences(current, changes, labelsOnly: false, prefix: "",
            ignored: property => Identity.Contains(property) || OptionSetApplied.Contains(property));
    }

    /// <summary>
    /// The model twin of <c>RemoveUnchangedOptions(AttributeMetadata, AttributeMetadata)</c>
    /// (S.2f6d1, Decision 6): removes from the options of <paramref name="changes"/> those equal to the current ones (a retrieved
    /// definition sent back): only new and relabelled options reach the store. It compares the options as written: the write passes
    /// the cloned definition, where an absent <c>ExternalValue</c> reads as empty, as the store's options have it.
    /// </summary>
    public static void RemoveUnchangedOptions(ColumnDefinition current, ColumnDefinition changes)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(changes);
        if (changes is not ChoiceColumnBase { OptionSet.Options: { Count: > 0 } options } || current is not ChoiceColumnBase currentEnum) return;
        foreach (var option in options.ToList())
        {
            var existing = currentEnum.OptionSet?.Options?.FirstOrDefault(o => o.Value == option.Value);
            if (existing is not null && JsonNode.DeepEquals(ModelNode(option, option.GetType()), ModelNode(existing, existing.GetType()))) options.Remove(option);
        }
    }

    /// <summary>The model twin of the SDK <c>OptionSetDifferences</c> (S.2f6d1, Decision 6).</summary>
    private static List<string> OptionSetDifferences(ChoiceSet? current, ChoiceSet changes, bool labelsOnly,
        string prefix = "OptionSet.", Func<string, bool>? ignored = null)
    {
        var differences = Differences(ModelJson(current, typeof(ChoiceSet)), ModelJson(changes, typeof(ChoiceSet)),
            ModelJson(new ChoiceSet(), typeof(ChoiceSet)),
            property => property == nameof(ChoiceSet.Options) || (ignored?.Invoke(property) ?? false), prefix);
        foreach (var option in changes.Options ?? [])
        {
            var existing = current?.Options?.FirstOrDefault(o => o.Value == option.Value);
            var at = $"{prefix}Options[{option.Value?.ToString(CultureInfo.InvariantCulture)}]";
            if (existing is null)
            {
                if (labelsOnly) differences.Add($"{at} (a new option)");
                continue;
            }
            differences.AddRange(Differences(ModelJson(existing, existing.GetType()), ModelJson(option, option.GetType()),
                ModelJson(Activator.CreateInstance(option.GetType()), option.GetType()), AppliedOptionProperties.Contains, at + "."));
        }
        return differences;
    }

    // ---- JSON (both parts) ------------------------------------------------------------------------------------------

    /// <summary>
    /// The properties of <paramref name="changes"/> (not <paramref name="ignored"/>, not null, not the value a new object has)
    /// whose value differs from <paramref name="current"/>'s.
    /// Internal for its SDK half (S.2i3a, Decision 3).
    /// </summary>
    internal static List<string> Differences(JsonObject current, JsonObject changes, JsonObject defaults, Func<string, bool> ignored, string prefix)
    {
        var differences = new List<string>();
        foreach (var (property, value) in changes)
        {
            if (ignored(property) || value is null) continue;
            if (defaults.TryGetPropertyValue(property, out var initial) && JsonNode.DeepEquals(value, initial)) continue;
            if (!JsonNode.DeepEquals(value, current[property])) differences.Add(prefix + property);
        }
        return differences;
    }

    /// <summary>
    /// A setting's value as the export writes it: <c>1</c>/<c>0</c> for a flag (a managed property's value), else its text.
    /// Internal for its SDK half (S.2i3a, Decision 3).
    /// </summary>
    internal static string? Text(JsonNode value) => value switch
    {
        JsonObject managed when managed["Value"] is { } inner => Text(inner),
        JsonValue v when v.TryGetValue<bool>(out var flag) => flag ? "1" : "0",
        JsonValue v when v.TryGetValue<string>(out var text) => text,
        JsonValue v => v.ToJsonString(),
        _ => null,
    };

    /// <summary>Internal for its SDK half (S.2i3a, Decision 3).</summary>
    internal static string Normalize(string exported) => exported switch
    {
        "True" or "true" => "1",
        "False" or "false" => "0",
        _ => exported,
    };

    // ---- JSON (the model part) --------------------------------------------------------------------------------------

    /// <summary>A new column of the type of <paramref name="attribute"/>, whose values count as not given.</summary>
    private static ColumnDefinition New(ColumnDefinition attribute) => (ColumnDefinition)Activator.CreateInstance(attribute.GetType())!;

    private static JsonObject ModelJson(object? value, Type type) => value is null ? new JsonObject() : ModelNode(value, type);

    private static JsonObject ModelNode(object value, Type type) => JsonSerializer.SerializeToNode(value, type, MetadataJson.Options)!.AsObject();
}
