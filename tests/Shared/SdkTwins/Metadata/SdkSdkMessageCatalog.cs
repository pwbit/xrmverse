using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata.Sdk;

namespace Xrmd.Metadata;

/// <summary>The test copy of the SDK twin of <see cref="SdkMessageCatalog"/>'s event check (S.2i1, Decision 5).</summary>
internal static class SdkSdkMessageCatalog
{
    /// <summary>The SDK twin of <see cref="SdkMessageCatalog.IsEventOn(string, Xrmd.Model.Metadata.TableDefinition)"/>.</summary>
    public static bool IsEventOn(string message, EntityMetadata entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return SdkMessageCatalog.IsEventOn(message, entity.ToModel());
    }
}
