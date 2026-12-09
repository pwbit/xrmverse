using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Xrmd.Core.Errors;
using Xrmd.Model.Metadata;

namespace Xrmd.WebApi;

/// <summary>
/// The metadata body reader of the Web API on the model types (S.2f6d2, Decision 3): what <c>MetadataController</c> read with the SDK
/// types (<c>ReadBodyAsync</c>, <c>Deserialize</c>, <c>NormalizeInput</c>, <c>TypedMetadata</c>), on <see cref="MetadataJson.Options"/>,
/// which reads the same wire JSON. A body the SDK reader refused is refused with the same text: each fault text the reader puts after
/// "Invalid request body: " names the SDK types today's reader named (<see cref="SdkText"/>).
/// </summary>
internal static class MetadataBodies
{
    /// <summary>Request-body names of the polymorphic base types: they mean "no subtype" and are dropped (S.2f6d2, Decision 3).</summary>
    private static readonly HashSet<string> BaseTypeNames = new(StringComparer.Ordinal)
    {
        MetadataJson.ODataTypePrefix + "AttributeMetadata",
        MetadataJson.ODataTypePrefix + "OptionMetadata",
        MetadataJson.ODataTypePrefix + "OptionSetMetadataBase",
    };

    /// <summary>
    /// The <see cref="Type.ToString"/> of each model metadata type and of each property type reachable from <see cref="TableDefinition"/>,
    /// <see cref="ColumnDefinition"/>, <see cref="RelationshipDefinition"/> and <see cref="ChoiceSetBase"/> (nullable, list and dictionary
    /// forms included) whose text differs from that of the SDK type at the same place, mapped to the SDK type's text: the type names
    /// today's reader printed in its faults (S.2f6d2, Decision 3). Measured from the public signatures of both sides
    /// (<c>MetadataBodyTwinTests.Sdk_type_texts_cover_every_model_type</c> keeps the table complete, with no stale entry).
    /// </summary>
    internal static IReadOnlyDictionary<string, string> SdkTypeTexts { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["System.Collections.Generic.Dictionary`2[System.String,System.Text.Json.JsonElement]"] = "Microsoft.Xrm.Sdk.KeyAttributeCollection",
        ["System.Collections.Generic.KeyValuePair`2[System.String,System.Text.Json.JsonElement]"] = "System.Collections.Generic.KeyValuePair`2[System.String,System.Object]",
        ["System.Collections.Generic.List`1[System.Int32]"] = "System.Int32[]",
        ["System.Collections.Generic.List`1[System.String]"] = "System.String[]",
        ["System.Collections.Generic.List`1[Xrmd.Model.Metadata.ChoiceOption]"] = "Microsoft.Xrm.Sdk.Metadata.OptionMetadataCollection",
        ["System.Collections.Generic.List`1[Xrmd.Model.Metadata.ColumnDefinition]"] = "Microsoft.Xrm.Sdk.Metadata.AttributeMetadata[]",
        ["System.Collections.Generic.List`1[Xrmd.Model.Metadata.LocalizedText]"] = "Microsoft.Xrm.Sdk.LocalizedLabelCollection",
        ["System.Collections.Generic.List`1[Xrmd.Model.Metadata.ManyToManyRelationship]"] = "Microsoft.Xrm.Sdk.Metadata.ManyToManyRelationshipMetadata[]",
        ["System.Collections.Generic.List`1[Xrmd.Model.Metadata.OneToManyRelationship]"] = "Microsoft.Xrm.Sdk.Metadata.OneToManyRelationshipMetadata[]",
        ["System.Collections.Generic.List`1[Xrmd.Model.Metadata.RelationshipColumnPair]"] = "System.Collections.ObjectModel.Collection`1[Microsoft.Xrm.Sdk.Metadata.RelationshipAttribute]",
        ["System.Collections.Generic.List`1[Xrmd.Model.Metadata.TableKey]"] = "Microsoft.Xrm.Sdk.Metadata.EntityKeyMetadata[]",
        ["System.Collections.Generic.List`1[Xrmd.Model.Metadata.TablePrivilege]"] = "Microsoft.Xrm.Sdk.Metadata.SecurityPrivilegeMetadata[]",
        ["System.Collections.Generic.List`1[Xrmd.Model.Metadata.TableSetting]"] = "Microsoft.Xrm.Sdk.EntitySetting[]",
        ["System.Nullable`1[System.Text.Json.JsonElement]"] = "Microsoft.Xrm.Sdk.Entity",
        ["System.Nullable`1[Xrmd.Model.Metadata.CascadeAction]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.CascadeType]",
        ["System.Nullable`1[Xrmd.Model.Metadata.ChoiceSetKind]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.OptionSetType]",
        ["System.Nullable`1[Xrmd.Model.Metadata.ColumnTypeCode]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.AttributeTypeCode]",
        ["System.Nullable`1[Xrmd.Model.Metadata.DateTimeDisplayFormat]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.DateTimeFormat]",
        ["System.Nullable`1[Xrmd.Model.Metadata.InputMethodMode]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.ImeMode]",
        ["System.Nullable`1[Xrmd.Model.Metadata.IntegerDisplayFormat]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.IntegerFormat]",
        ["System.Nullable`1[Xrmd.Model.Metadata.LookupDisplayFormat]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.LookupFormat]",
        ["System.Nullable`1[Xrmd.Model.Metadata.MenuBehavior]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.AssociatedMenuBehavior]",
        ["System.Nullable`1[Xrmd.Model.Metadata.MenuGroup]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.AssociatedMenuGroup]",
        ["System.Nullable`1[Xrmd.Model.Metadata.SecurityBehaviors]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.SecurityTypes]",
        ["System.Nullable`1[Xrmd.Model.Metadata.TableClusterMode]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.EntityClusterMode]",
        ["System.Nullable`1[Xrmd.Model.Metadata.TableOwnership]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.OwnershipTypes]",
        ["System.Nullable`1[Xrmd.Model.Metadata.TextDisplayFormat]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.StringFormat]",
        ["System.Text.Json.JsonElement"] = "Microsoft.Xrm.Sdk.Entity",
        ["Xrmd.Model.Metadata.BigIntColumn"] = "Microsoft.Xrm.Sdk.Metadata.BigIntAttributeMetadata",
        ["Xrmd.Model.Metadata.BooleanChoiceSet"] = "Microsoft.Xrm.Sdk.Metadata.BooleanOptionSetMetadata",
        ["Xrmd.Model.Metadata.BooleanColumn"] = "Microsoft.Xrm.Sdk.Metadata.BooleanAttributeMetadata",
        ["Xrmd.Model.Metadata.CascadeAction"] = "Microsoft.Xrm.Sdk.Metadata.CascadeType",
        ["Xrmd.Model.Metadata.CascadeSettings"] = "Microsoft.Xrm.Sdk.Metadata.CascadeConfiguration",
        ["Xrmd.Model.Metadata.ChoiceColumn"] = "Microsoft.Xrm.Sdk.Metadata.PicklistAttributeMetadata",
        ["Xrmd.Model.Metadata.ChoiceColumnBase"] = "Microsoft.Xrm.Sdk.Metadata.EnumAttributeMetadata",
        ["Xrmd.Model.Metadata.ChoiceOption"] = "Microsoft.Xrm.Sdk.Metadata.OptionMetadata",
        ["Xrmd.Model.Metadata.ChoiceSet"] = "Microsoft.Xrm.Sdk.Metadata.OptionSetMetadata",
        ["Xrmd.Model.Metadata.ChoiceSetBase"] = "Microsoft.Xrm.Sdk.Metadata.OptionSetMetadataBase",
        ["Xrmd.Model.Metadata.ChoiceSetKind"] = "Microsoft.Xrm.Sdk.Metadata.OptionSetType",
        ["Xrmd.Model.Metadata.ColumnDefinition"] = "Microsoft.Xrm.Sdk.Metadata.AttributeMetadata",
        ["Xrmd.Model.Metadata.ColumnTypeCode"] = "Microsoft.Xrm.Sdk.Metadata.AttributeTypeCode",
        ["Xrmd.Model.Metadata.ColumnTypeName"] = "Microsoft.Xrm.Sdk.Metadata.AttributeTypeDisplayName",
        ["Xrmd.Model.Metadata.DateTimeBehaviorName"] = "Microsoft.Xrm.Sdk.Metadata.DateTimeBehavior",
        ["Xrmd.Model.Metadata.DateTimeColumn"] = "Microsoft.Xrm.Sdk.Metadata.DateTimeAttributeMetadata",
        ["Xrmd.Model.Metadata.DateTimeDisplayFormat"] = "Microsoft.Xrm.Sdk.Metadata.DateTimeFormat",
        ["Xrmd.Model.Metadata.DecimalColumn"] = "Microsoft.Xrm.Sdk.Metadata.DecimalAttributeMetadata",
        ["Xrmd.Model.Metadata.DoubleColumn"] = "Microsoft.Xrm.Sdk.Metadata.DoubleAttributeMetadata",
        ["Xrmd.Model.Metadata.EntityNameColumn"] = "Microsoft.Xrm.Sdk.Metadata.EntityNameAttributeMetadata",
        ["Xrmd.Model.Metadata.FileColumn"] = "Microsoft.Xrm.Sdk.Metadata.FileAttributeMetadata",
        ["Xrmd.Model.Metadata.ImageColumn"] = "Microsoft.Xrm.Sdk.Metadata.ImageAttributeMetadata",
        ["Xrmd.Model.Metadata.InputMethodMode"] = "Microsoft.Xrm.Sdk.Metadata.ImeMode",
        ["Xrmd.Model.Metadata.IntegerColumn"] = "Microsoft.Xrm.Sdk.Metadata.IntegerAttributeMetadata",
        ["Xrmd.Model.Metadata.IntegerDisplayFormat"] = "Microsoft.Xrm.Sdk.Metadata.IntegerFormat",
        ["Xrmd.Model.Metadata.KeyIndexState"] = "Microsoft.Xrm.Sdk.EntityKeyIndexStatus",
        ["Xrmd.Model.Metadata.LabelSet"] = "Microsoft.Xrm.Sdk.Label",
        ["Xrmd.Model.Metadata.LocalizedText"] = "Microsoft.Xrm.Sdk.LocalizedLabel",
        ["Xrmd.Model.Metadata.LookupColumn"] = "Microsoft.Xrm.Sdk.Metadata.LookupAttributeMetadata",
        ["Xrmd.Model.Metadata.LookupDisplayFormat"] = "Microsoft.Xrm.Sdk.Metadata.LookupFormat",
        ["Xrmd.Model.Metadata.ManagedFlag"] = "Microsoft.Xrm.Sdk.BooleanManagedProperty",
        ["Xrmd.Model.Metadata.ManagedPropertyColumn"] = "Microsoft.Xrm.Sdk.Metadata.ManagedPropertyAttributeMetadata",
        ["Xrmd.Model.Metadata.ManyToManyRelationship"] = "Microsoft.Xrm.Sdk.Metadata.ManyToManyRelationshipMetadata",
        ["Xrmd.Model.Metadata.MemoColumn"] = "Microsoft.Xrm.Sdk.Metadata.MemoAttributeMetadata",
        ["Xrmd.Model.Metadata.MemoFormatId"] = "Microsoft.Xrm.Sdk.Metadata.MemoFormatName",
        ["Xrmd.Model.Metadata.MenuBehavior"] = "Microsoft.Xrm.Sdk.Metadata.AssociatedMenuBehavior",
        ["Xrmd.Model.Metadata.MenuGroup"] = "Microsoft.Xrm.Sdk.Metadata.AssociatedMenuGroup",
        ["Xrmd.Model.Metadata.MenuSettings"] = "Microsoft.Xrm.Sdk.Metadata.AssociatedMenuConfiguration",
        ["Xrmd.Model.Metadata.MoneyColumn"] = "Microsoft.Xrm.Sdk.Metadata.MoneyAttributeMetadata",
        ["Xrmd.Model.Metadata.MultiChoiceColumn"] = "Microsoft.Xrm.Sdk.Metadata.MultiSelectPicklistAttributeMetadata",
        ["Xrmd.Model.Metadata.OneToManyRelationship"] = "Microsoft.Xrm.Sdk.Metadata.OneToManyRelationshipMetadata",
        ["Xrmd.Model.Metadata.PrivilegeKind"] = "Microsoft.Xrm.Sdk.Metadata.PrivilegeType",
        ["Xrmd.Model.Metadata.RecordPointer"] = "Microsoft.Xrm.Sdk.EntityReference",
        ["Xrmd.Model.Metadata.RelationshipColumnPair"] = "Microsoft.Xrm.Sdk.Metadata.RelationshipAttribute",
        ["Xrmd.Model.Metadata.RelationshipDefinition"] = "Microsoft.Xrm.Sdk.Metadata.RelationshipMetadataBase",
        ["Xrmd.Model.Metadata.RelationshipKind"] = "Microsoft.Xrm.Sdk.Metadata.RelationshipType",
        ["Xrmd.Model.Metadata.RequiredLevelSetting"] = "Microsoft.Xrm.Sdk.Metadata.AttributeRequiredLevelManagedProperty",
        ["Xrmd.Model.Metadata.RequirementLevel"] = "Microsoft.Xrm.Sdk.Metadata.AttributeRequiredLevel",
        ["Xrmd.Model.Metadata.SecurityBehaviors"] = "Microsoft.Xrm.Sdk.Metadata.SecurityTypes",
        ["Xrmd.Model.Metadata.StateColumn"] = "Microsoft.Xrm.Sdk.Metadata.StateAttributeMetadata",
        ["Xrmd.Model.Metadata.StateOption"] = "Microsoft.Xrm.Sdk.Metadata.StateOptionMetadata",
        ["Xrmd.Model.Metadata.StatusColumn"] = "Microsoft.Xrm.Sdk.Metadata.StatusAttributeMetadata",
        ["Xrmd.Model.Metadata.StatusOption"] = "Microsoft.Xrm.Sdk.Metadata.StatusOptionMetadata",
        ["Xrmd.Model.Metadata.TableClusterMode"] = "Microsoft.Xrm.Sdk.Metadata.EntityClusterMode",
        ["Xrmd.Model.Metadata.TableDefinition"] = "Microsoft.Xrm.Sdk.Metadata.EntityMetadata",
        ["Xrmd.Model.Metadata.TableKey"] = "Microsoft.Xrm.Sdk.Metadata.EntityKeyMetadata",
        ["Xrmd.Model.Metadata.TableOwnership"] = "Microsoft.Xrm.Sdk.Metadata.OwnershipTypes",
        ["Xrmd.Model.Metadata.TablePrivilege"] = "Microsoft.Xrm.Sdk.Metadata.SecurityPrivilegeMetadata",
        ["Xrmd.Model.Metadata.TableSetting"] = "Microsoft.Xrm.Sdk.EntitySetting",
        ["Xrmd.Model.Metadata.TextColumn"] = "Microsoft.Xrm.Sdk.Metadata.StringAttributeMetadata",
        ["Xrmd.Model.Metadata.TextDisplayFormat"] = "Microsoft.Xrm.Sdk.Metadata.StringFormat",
        ["Xrmd.Model.Metadata.TextFormatId"] = "Microsoft.Xrm.Sdk.Metadata.StringFormatName",
        ["Xrmd.Model.Metadata.UniqueIdentifierColumn"] = "Microsoft.Xrm.Sdk.Metadata.UniqueIdentifierAttributeMetadata",
    };

    /// <summary>The keys of <see cref="SdkTypeTexts"/>, longest first, so a generic form is replaced before the types it names.</summary>
    private static readonly string[] ModelTypeTexts =
        SdkTypeTexts.Keys.OrderByDescending(k => k.Length).ThenBy(k => k, StringComparer.Ordinal).ToArray();

    /// <summary>
    /// <paramref name="message"/> with each model type text replaced by the SDK type text today's reader printed, longest key first,
    /// ordinal (S.2f6d2, Decision 3).
    /// </summary>
    internal static string SdkText(string message)
    {
        foreach (var model in ModelTypeTexts)
            if (message.Contains(model, StringComparison.Ordinal)) message = message.Replace(model, SdkTypeTexts[model], StringComparison.Ordinal);
        return message;
    }

    /// <summary>
    /// Reads a metadata body. <c>@odata.type</c> may appear anywhere in an object and with or without <c>#</c>;
    /// System.Text.Json needs it unprefixed, so the body is normalized before deserializing (S.2f6d2, Decision 3).
    /// </summary>
    /// <param name="strip">Removes server-owned properties from the normalized body before it is deserialized.</param>
    /// <exception cref="XrmdFaultException">400 InvalidArgument: the body is no JSON object or does not read as <typeparamref name="T"/>.</exception>
    internal static async Task<T> ReadAsync<T>(HttpRequest request, Action<JsonObject> strip) where T : class
    {
        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        var text = await reader.ReadToEndAsync(request.HttpContext.RequestAborted);
        try
        {
            if (Normalize(JsonNode.Parse(text)) is not JsonObject body)
                throw XrmdFaultException.InvalidArgument("The request body must be a JSON object.");
            strip(body);
            return Deserialize<T>(body);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw XrmdFaultException.InvalidArgument("Invalid request body: " + SdkText(ex.Message));
        }
        catch (ArgumentException ex)
        {
            // Duplicate property names: JsonObject reads its properties lazily and throws on the first access.
            throw XrmdFaultException.InvalidArgument("Invalid request body: " + SdkText(ex.Message));
        }
    }

    /// <summary>Deserializes a normalized body (see <see cref="ReadAsync{T}"/>) (S.2f6d2, Decision 3).</summary>
    /// <exception cref="XrmdFaultException">400 InvalidArgument: the body does not read as <typeparamref name="T"/>.</exception>
    internal static T Deserialize<T>(JsonObject body) where T : class
    {
        try
        {
            return body.Deserialize<T>(MetadataJson.Options)
                   ?? throw XrmdFaultException.InvalidArgument("The request body must be a JSON object.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw XrmdFaultException.InvalidArgument("Invalid request body: " + SdkText(ex.Message));
        }
    }

    /// <summary>
    /// A copy of <paramref name="node"/> in which each object's <c>@odata.type</c> comes first, without <c>#</c>, and is dropped when it
    /// names a polymorphic base type (S.2f6d2, Decision 3).
    /// </summary>
    /// <exception cref="XrmdFaultException">400 InvalidArgument: an <c>@odata.type</c> is no string.</exception>
    internal static JsonNode? Normalize(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                var result = new JsonObject();
                if (obj[MetadataJson.ODataTypeProperty] is JsonValue v && v.TryGetValue<string>(out var type))
                {
                    type = type.TrimStart('#');
                    if (!BaseTypeNames.Contains(type)) result[MetadataJson.ODataTypeProperty] = type;
                }
                else if (obj.ContainsKey(MetadataJson.ODataTypeProperty))
                {
                    throw XrmdFaultException.InvalidArgument("@odata.type must be a string.");
                }
                foreach (var (name, child) in obj)
                    if (name != MetadataJson.ODataTypeProperty) result[name] = Normalize(child);
                return result;
            case JsonArray array:
                return new JsonArray(array.Select(Normalize).ToArray());
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>
    /// The object normalized (see <see cref="Normalize"/>), with the <c>@odata.type</c> of <paramref name="defaultWireType"/> (a Web API
    /// type name, without its namespace) when it has none (S.2f6d2, Decision 3).
    /// </summary>
    internal static JsonObject Typed(JsonObject json, string defaultWireType)
    {
        var normalized = (JsonObject)Normalize(json)!;
        if (normalized.ContainsKey(MetadataJson.ODataTypeProperty)) return normalized;
        var typed = new JsonObject { [MetadataJson.ODataTypeProperty] = MetadataJson.ODataTypePrefix + defaultWireType };
        foreach (var (name, child) in normalized.ToList())
        {
            normalized.Remove(name);
            typed[name] = child;
        }
        return typed;
    }
}
