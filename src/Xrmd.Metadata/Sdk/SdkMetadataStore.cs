using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata;

/// <summary>The SDK twins of the static rules of <see cref="MetadataStore"/> (S.2b2; removed with the SDK view, S.2i).</summary>
public sealed partial class MetadataStore
{
    /// <summary>The SDK twin of <see cref="IsSystemEntity(TableDefinition)"/>.</summary>
    public static bool IsSystemEntity(EntityMetadata e) => e.ObjectTypeCode is < FirstCustomObjectTypeCode;

    /// <summary>The SDK twin of <see cref="IsSystemAttribute(TableDefinition, ColumnDefinition)"/>.</summary>
    public static bool IsSystemAttribute(EntityMetadata e, AttributeMetadata a) => IsSystemAttribute(SdkTwin.Model(e), SdkTwin.Model(a));

    /// <summary>The SDK twin of <see cref="IsCustomAttribute(TableDefinition, ColumnDefinition)"/>.</summary>
    public static bool IsCustomAttribute(EntityMetadata e, AttributeMetadata a)
    {
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(a);
        return IsCustomAttribute(SdkTwin.Model(e), SdkTwin.Model(a));
    }
}
