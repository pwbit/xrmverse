using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Metadata.Sdk;

namespace Xrmd.Metadata;

/// <summary>
/// The SDK twins of <see cref="SdkMessageCatalog"/>'s table helpers (S.2b2, ruling R4). Transitional: gone with the SDK view (S.2i).
/// </summary>
public sealed partial class SdkMessageCatalog
{
    /// <summary>The SDK twin of <see cref="EntityMessagesOf(Xrmd.Model.Metadata.TableDefinition)"/>.</summary>
    public static IReadOnlyList<string> EntityMessagesOf(EntityMetadata entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return EntityMessagesOf(SdkTwin.Model(entity));
    }

    /// <summary>The SDK twin of <see cref="IsEventOn(string, Xrmd.Model.Metadata.TableDefinition)"/>.</summary>
    public static bool IsEventOn(string message, EntityMetadata entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return IsEventOn(message, SdkTwin.Model(entity));
    }
}
