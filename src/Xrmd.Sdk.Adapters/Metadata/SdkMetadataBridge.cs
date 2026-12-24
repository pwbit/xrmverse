using System.Runtime.CompilerServices;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata;

/// <summary>
/// Converts between the SDK metadata types and the own model types (<c>Xrmd.Model.Metadata</c>). Both serializers write
/// identical JSON (proven by the golden files), so each conversion is "serialize on one side, deserialize on the other";
/// runtime types are kept (<c>StringAttributeMetadata</c> ↔ <c>TextColumn</c>). This is a planned, temporary SDK edge:
/// only the SDK edges of the server call it, everything else works on the model.
/// </summary>
/// <remarks>
/// <para><c>ToSdk(TableDefinition)</c> fails for a table that carries <c>Privileges</c> or <c>Keys[].AsyncJob</c>: the SDK side
/// cannot read them (no usable constructor; an abstract <c>KeyAttributeCollection</c>). Stored metadata never carries them.</para>
/// <para>The JSON carries no null the SDK constructor overrides, so <c>ToSdk</c> of a table or a column also sets to null the
/// properties the definition is marked with (<see cref="EmptiedSettings"/>: a kept empty setting on a read's copy, S.2e3c3b2b2); an
/// unmarked null takes the constructor's default, as it always did.</para>
/// </remarks>
public static class SdkMetadataBridge
{
    /// <summary>
    /// Installs the metadata twins of the mirror (<see cref="MetadataTwins.Install"/>, S.2e3c3b2b2): a model metadata value
    /// crosses out as <see cref="ToSdkResult"/> of that same instance, so its marks (<see cref="EmptiedSettings"/>) are read.
    /// Every model definition the server hands out comes from an <c>IMetadataStore</c> filled by <c>Xrmd.Metadata</c> code
    /// (<c>MetadataStore</c>, <c>ExportedSettings</c>' server-owned steps), so this module is loaded, and its initializer has run,
    /// before such a value can cross; the mirror also initializes this module itself before it would refuse a value for want of a
    /// converter (a definition built without touching this module). It touches only <see cref="MetadataTwins"/>, which names no SDK
    /// type, never <see cref="SdkMirror"/> (whose static constructor loads the SDK), so loading this module does not need the SDK.
    /// </summary>
#pragma warning disable CA2255 // A module initializer in a library: the mirror's metadata converter is installed by the module that owns it.
    [ModuleInitializer]
    internal static void InstallMirrorTwins() => MetadataTwins.Install(ToSdkTwin);
#pragma warning restore CA2255

    private static object ToSdkTwin(object model) => ToSdkResult(model)!;

    public static TableDefinition ToModel(EntityMetadata entity) =>
        MetadataJson.DeserializeTable(MetadataSerializer.Serialize(entity));

    /// <summary>
    /// The SDK form of <paramref name="table"/>, with the properties it and each of its attributes are marked with
    /// (<see cref="EmptiedSettings"/>) set to null; the attributes are matched by index (one JSON array, the same order).
    /// </summary>
    /// <exception cref="InvalidOperationException">The SDK form has another number of attributes (a server bug).</exception>
    public static EntityMetadata ToSdk(TableDefinition table)
    {
        var entity = MetadataSerializer.Deserialize(MetadataJson.Serialize(table));
        WriteMarks(table, entity);
        if (table.Attributes is not { Count: > 0 } columns) return entity;
        var attributes = entity.Attributes ?? [];
        if (attributes.Length != columns.Count)
            throw new InvalidOperationException(
                $"The SDK form of table '{table.LogicalName}' has {attributes.Length} attributes, its model {columns.Count}.");
        for (var i = 0; i < columns.Count; i++)
            if (columns[i] is { } column && attributes[i] is { } attribute) WriteMarks(column, attribute);
        return entity;
    }

    public static ColumnDefinition ToModel(AttributeMetadata attribute) =>
        MetadataJson.DeserializeColumn(MetadataSerializer.SerializeAttribute(attribute));

    /// <summary>The SDK form of <paramref name="column"/>, with the properties it is marked with (<see cref="EmptiedSettings"/>) set to null.</summary>
    public static AttributeMetadata ToSdk(ColumnDefinition column)
    {
        var attribute = MetadataSerializer.DeserializeAttribute(MetadataJson.SerializeColumn(column));
        WriteMarks(column, attribute);
        return attribute;
    }

    /// <summary>Sets to null, on <paramref name="sdk"/>, each property <paramref name="model"/> is marked with.</summary>
    private static void WriteMarks(object model, object sdk)
    {
        foreach (var property in EmptiedSettings.Of(model)) SdkProperty.Set(sdk, property, null);
    }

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
