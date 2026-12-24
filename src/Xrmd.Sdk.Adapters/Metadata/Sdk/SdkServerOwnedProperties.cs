using Microsoft.Xrm.Sdk.Metadata;

namespace Xrmd.Metadata;

/// <summary>
/// The SDK half of <see cref="ServerOwnedProperties"/>, a class of its own (S.2i3a, Decision 2): its SDK twins (S.2b2; removed with
/// the SDK view, S.2i). They change their argument in place, so they keep their SDK body (ruling R3). The class moves to the adapters
/// in S.2i3c.
/// </summary>
public static class ServerOwnedPropertiesSdk
{
    /// <summary>Sets the server-owned properties of <paramref name="entity"/> and of its attributes to null.</summary>
    public static void Clear(EntityMetadata entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        foreach (var name in ServerOwnedProperties.Entity) SdkProperty.Set(entity, name, null);
        foreach (var attribute in entity.Attributes ?? []) Clear(attribute);
    }

    /// <summary>Sets the server-owned properties of <paramref name="attribute"/> to null.</summary>
    public static void Clear(AttributeMetadata attribute)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        foreach (var name in ServerOwnedProperties.Attribute) SdkProperty.Set(attribute, name, null);
        // The SDK declares SourceTypeMask only on the column types that can be calculated (plan 2.12a, ruling K12).
        if (attribute.GetType().GetProperty(ServerOwnedProperties.SourceTypeMask) is not null) SdkProperty.Set(attribute, ServerOwnedProperties.SourceTypeMask, null);
    }
}
