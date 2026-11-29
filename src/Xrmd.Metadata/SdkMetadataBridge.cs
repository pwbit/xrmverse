using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata;

/// <summary>
/// Converts between the SDK metadata types and the own model types (<c>Xrmd.Model.Metadata</c>). Both serializers write
/// identical JSON (proven by the golden files), so each conversion is "serialize on one side, deserialize on the other";
/// runtime types are kept (<c>StringAttributeMetadata</c> ↔ <c>TextColumn</c>). This is a planned, temporary SDK edge:
/// only the SDK edges of the server call it, everything else works on the model.
/// </summary>
/// <remarks>
/// <c>ToSdk(TableDefinition)</c> fails for a table that carries <c>Privileges</c> or <c>Keys[].AsyncJob</c>: the SDK side
/// cannot read them (no usable constructor; an abstract <c>KeyAttributeCollection</c>). Stored metadata never carries them.
/// </remarks>
public static class SdkMetadataBridge
{
    public static TableDefinition ToModel(EntityMetadata entity) =>
        MetadataJson.DeserializeTable(MetadataSerializer.Serialize(entity));

    public static EntityMetadata ToSdk(TableDefinition table) =>
        MetadataSerializer.Deserialize(MetadataJson.Serialize(table));

    public static ColumnDefinition ToModel(AttributeMetadata attribute) =>
        MetadataJson.DeserializeColumn(MetadataSerializer.SerializeAttribute(attribute));

    public static AttributeMetadata ToSdk(ColumnDefinition column) =>
        MetadataSerializer.DeserializeAttribute(MetadataJson.SerializeColumn(column));

    public static ChoiceSetBase ToModel(OptionSetMetadataBase optionSet) =>
        MetadataJson.DeserializeChoiceSet(MetadataSerializer.SerializeOptionSet(optionSet));

    public static OptionSetMetadataBase ToSdk(ChoiceSetBase choiceSet) =>
        MetadataSerializer.DeserializeOptionSet(MetadataJson.SerializeChoiceSet(choiceSet));

    public static RelationshipDefinition ToModel(RelationshipMetadataBase relationship) =>
        MetadataJson.DeserializeRelationship(MetadataSerializer.SerializeRelationship(relationship));

    public static RelationshipMetadataBase ToSdk(RelationshipDefinition relationship) =>
        MetadataSerializer.DeserializeRelationship(MetadataJson.SerializeRelationship(relationship));

    /// <summary>
    /// The SDK form of a result of a model metadata read (S.2e3c3b2b1): a <see cref="TableDefinition"/> as an
    /// <see cref="EntityMetadata"/>, a <see cref="TableDefinition"/> array as an <see cref="EntityMetadata"/> array, a
    /// <see cref="ColumnDefinition"/> as an <see cref="AttributeMetadata"/>, a <see cref="RelationshipDefinition"/> as a
    /// <see cref="RelationshipMetadataBase"/>, a <see cref="ChoiceSetBase"/> as an <see cref="OptionSetMetadataBase"/> and a
    /// <see cref="ChoiceSetBase"/> array as an <see cref="OptionSetMetadataBase"/> array (the arrays of exactly these element
    /// types, as the SDK responses held them); any other value as it is (the same instance).
    /// </summary>
    public static object? ToSdkResult(object? model) => model switch
    {
        TableDefinition table => ToSdk(table),
        TableDefinition[] tables => Array.ConvertAll(tables, t => ToSdk(t)),
        ColumnDefinition column => ToSdk(column),
        RelationshipDefinition relationship => ToSdk(relationship),
        ChoiceSetBase choiceSet => ToSdk(choiceSet),
        ChoiceSetBase[] choiceSets => Array.ConvertAll(choiceSets, c => ToSdk(c)),
        _ => model,
    };
}
