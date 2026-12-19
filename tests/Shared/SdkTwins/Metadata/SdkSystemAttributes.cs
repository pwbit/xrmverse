using System.Text.Json;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata;

/// <summary>
/// The test copies of the SDK twins of <see cref="SystemAttributes"/> (S.2i1, Decision 5): model results become fresh SDK objects
/// (<see cref="SdkMetadataBridge.ToSdk(ColumnDefinition)"/>, a label through its JSON), as the twins did.
/// </summary>
internal static class SdkSystemAttributes
{
    /// <summary>The SDK twin of <see cref="SystemAttributes.PrimaryIdName(TableDefinition)"/>.</summary>
    public static string PrimaryIdName(EntityMetadata e) => e.PrimaryIdAttribute ?? SystemAttributes.PrimaryIdName(e.LogicalName);

    /// <summary>
    /// The SDK twin of <see cref="SystemAttributes.Complete(TableDefinition, IEnumerable{ColumnDefinition})"/>: the given attributes
    /// come back as the same instances, the generated ones as new SDK objects.
    /// </summary>
    public static IReadOnlyList<AttributeMetadata> Complete(EntityMetadata e, IEnumerable<AttributeMetadata> attrs)
    {
        var given = attrs.ToList();
        var models = given.Select(a => SdkMetadataBridge.ToModel(a)).ToList();
        var originals = new Dictionary<ColumnDefinition, AttributeMetadata>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < models.Count; i++) originals[models[i]] = given[i];
        return SystemAttributes.Complete(e.ToModel(), models)
            .Select(c => originals.TryGetValue(c, out var original) ? original : SdkMetadataBridge.ToSdk(c)).ToList();
    }

    /// <summary>The SDK twin of <see cref="SystemAttributes.PrimaryIdColumn"/>.</summary>
    public static UniqueIdentifierAttributeMetadata PrimaryId(string entityLogicalName, string? logicalName = null) =>
        (UniqueIdentifierAttributeMetadata)SdkMetadataBridge.ToSdk(SystemAttributes.PrimaryIdColumn(entityLogicalName, logicalName));

    /// <summary>The SDK twin of <see cref="SystemAttributes.OwnerColumn"/>.</summary>
    public static LookupAttributeMetadata Owner() => (LookupAttributeMetadata)SdkMetadataBridge.ToSdk(SystemAttributes.OwnerColumn());

    /// <summary>The SDK twin of <see cref="SystemAttributes.MoneyBase(MoneyColumn)"/>.</summary>
    public static MoneyAttributeMetadata MoneyBase(MoneyAttributeMetadata money) =>
        (MoneyAttributeMetadata)SdkMetadataBridge.ToSdk(SystemAttributes.MoneyBase((MoneyColumn)money.ToModel()));

    /// <summary>The SDK twin of <see cref="SystemAttributes.CurrencyLookupColumn"/>.</summary>
    public static LookupAttributeMetadata CurrencyLookup() => (LookupAttributeMetadata)SdkMetadataBridge.ToSdk(SystemAttributes.CurrencyLookupColumn());

    /// <summary>The SDK twin of <see cref="SystemAttributes.ExchangeRateColumn"/>.</summary>
    public static DecimalAttributeMetadata ExchangeRate() => (DecimalAttributeMetadata)SdkMetadataBridge.ToSdk(SystemAttributes.ExchangeRateColumn());

    /// <summary>The SDK twin of <see cref="SystemAttributes.CreateLabelSet"/>: the label converted to SDK through its JSON.</summary>
    public static Label CreateLabel(string text, int languageCode) =>
        JsonSerializer.Deserialize<Label>(JsonSerializer.Serialize(SystemAttributes.CreateLabelSet(text, languageCode), MetadataJson.Options),
            MetadataSerializer.Options)!;
}
