using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata;

/// <summary>
/// The SDK half of <see cref="FieldSecurability"/>, a class of its own (S.2i3a, Decision 2): its SDK twins (S.2b2; removed with the
/// SDK view, S.2i).
/// </summary>
/// <remarks>
/// <see cref="Apply(EntityMetadata, AttributeMetadata)"/> sets SDK properties the SDK exposes read-only, so it and the check it reads
/// stay on the SDK side; the twin of <c>MainColumnOf</c>, with test callers only, is a copy in the tests (S.2i1, Decision 5). The class
/// moves to the adapters in S.2i3c.
/// </remarks>
public static class FieldSecurabilitySdk
{
    /// <summary>The SDK twin of <see cref="FieldSecurability.IsSecurable(TableDefinition, ColumnDefinition)"/>.</summary>
    public static bool IsSecurable(EntityMetadata entity, AttributeMetadata attribute)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(attribute);
        return FieldSecurability.IsSecurable(SdkTwin.Model(entity), SdkTwin.Model(attribute));
    }

    /// <summary>
    /// Sets <c>CanBeSecuredForCreate</c>, <c>CanBeSecuredForRead</c> and <c>CanBeSecuredForUpdate</c> of
    /// <paramref name="attribute"/> (a copy a read hands out) from <see cref="IsSecurable"/>.
    /// The SDK twin of <see cref="FieldSecurability.Apply(TableDefinition, ColumnDefinition)"/>; it changes <paramref name="attribute"/> in place, so it
    /// keeps its SDK body (S.2b2 ruling R3).
    /// </summary>
    public static void Apply(EntityMetadata entity, AttributeMetadata attribute)
    {
        var securable = IsSecurable(entity, attribute);
        SdkProperty.Set(attribute, nameof(AttributeMetadata.CanBeSecuredForCreate), securable);
        SdkProperty.Set(attribute, nameof(AttributeMetadata.CanBeSecuredForRead), securable);
        SdkProperty.Set(attribute, nameof(AttributeMetadata.CanBeSecuredForUpdate), securable);
    }
}
