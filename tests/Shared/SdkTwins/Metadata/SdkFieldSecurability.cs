using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata;

/// <summary>The test copy of the SDK twin of <see cref="FieldSecurability.MainColumnOf(TableDefinition, ColumnDefinition)"/> (S.2i1, Decision 5).</summary>
internal static class SdkFieldSecurability
{
    /// <summary>The SDK twin of <see cref="FieldSecurability.MainColumnOf(TableDefinition, ColumnDefinition)"/>.</summary>
    public static string? MainColumnOf(EntityMetadata entity, AttributeMetadata attribute)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(attribute);
        return FieldSecurability.MainColumnOf(entity.ToModel(), attribute.ToModel());
    }
}
