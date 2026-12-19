using System.Text.Json;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata;

/// <summary>
/// The test copies of the SDK twins of <see cref="AuditDefaults"/> (S.2i1, Decision 5): the managed flags converted to SDK through
/// their JSON, as the twins did.
/// </summary>
internal static class SdkAuditDefaults
{
    /// <summary>The SDK twin of <see cref="AuditDefaults.ForEntityFlag"/>.</summary>
    public static BooleanManagedProperty ForEntity(string entityLogicalName, bool seed) => Sdk(AuditDefaults.ForEntityFlag(entityLogicalName, seed));

    /// <summary>The SDK twin of <see cref="AuditDefaults.ForAttribute(ColumnDefinition, string?)"/>.</summary>
    public static BooleanManagedProperty ForAttribute(AttributeMetadata attribute, string? primaryId = null)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        return Sdk(AuditDefaults.ForAttribute(attribute.ToModel(), primaryId));
    }

    /// <summary>The SDK twin of <see cref="AuditDefaults.ManagedFlag"/>.</summary>
    public static BooleanManagedProperty Managed(bool value, bool canBeChanged = true) => Sdk(AuditDefaults.ManagedFlag(value, canBeChanged));

    private static BooleanManagedProperty Sdk(ManagedFlag flag) =>
        JsonSerializer.Deserialize<BooleanManagedProperty>(JsonSerializer.Serialize(flag, MetadataJson.Options), MetadataSerializer.Options)!;
}
