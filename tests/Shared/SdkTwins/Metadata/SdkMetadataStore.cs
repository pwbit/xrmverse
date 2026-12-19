using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata.Sdk;

namespace Xrmd.Metadata;

/// <summary>The test copies of the SDK twins of the static rules of <see cref="MetadataStore"/> (S.2i1, Decision 5).</summary>
internal static class SdkMetadataStore
{
    /// <summary>The first object type code of a custom table (the store's own constant is private).</summary>
    private const int FirstCustomObjectTypeCode = 10000;

    /// <summary>The SDK twin of <see cref="MetadataStore.IsSystemEntity(Xrmd.Model.Metadata.TableDefinition)"/>.</summary>
    public static bool IsSystemEntity(EntityMetadata e) => e.ObjectTypeCode is < FirstCustomObjectTypeCode;

    /// <summary>The SDK twin of <see cref="MetadataStore.IsSystemAttribute(Xrmd.Model.Metadata.TableDefinition, Xrmd.Model.Metadata.ColumnDefinition)"/>.</summary>
    public static bool IsSystemAttribute(EntityMetadata e, AttributeMetadata a) => MetadataStore.IsSystemAttribute(e.ToModel(), a.ToModel());

    /// <summary>The SDK twin of <see cref="MetadataStore.IsCustomAttribute(Xrmd.Model.Metadata.TableDefinition, Xrmd.Model.Metadata.ColumnDefinition)"/>.</summary>
    public static bool IsCustomAttribute(EntityMetadata e, AttributeMetadata a)
    {
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(a);
        return MetadataStore.IsCustomAttribute(e.ToModel(), a.ToModel());
    }
}
