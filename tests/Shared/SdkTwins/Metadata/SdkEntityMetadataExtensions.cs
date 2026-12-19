using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata;

/// <summary>
/// The test copies of the SDK twins of the navigation names of <see cref="EntityMetadataExtensions"/> (S.2i1, Decision 5): the
/// relationships converted with <see cref="SdkMetadataBridge.ToModel(RelationshipMetadataBase)"/>.
/// </summary>
internal static class SdkEntityMetadataExtensions
{
    /// <summary>The SDK twin of <see cref="EntityMetadataExtensions.ReferencingNavigationName(TableDefinition, LookupColumn, IEnumerable{OneToManyRelationship}?)"/>.</summary>
    public static string ReferencingNavigationName(EntityMetadata entity, LookupAttributeMetadata lookup,
        IEnumerable<OneToManyRelationshipMetadata>? relationships = null)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(lookup);
        return EntityMetadataExtensions.ReferencingNavigationName(entity.ToModel(), (LookupColumn)lookup.ToModel(),
            relationships?.Select(r => (OneToManyRelationship)SdkMetadataBridge.ToModel(r)));
    }

    /// <summary>The SDK twin of <see cref="EntityMetadataExtensions.CustomerNavigations(TableDefinition, LookupColumn, IEnumerable{OneToManyRelationship}?)"/>.</summary>
    public static IEnumerable<(string Name, string Target)> CustomerNavigations(EntityMetadata entity, LookupAttributeMetadata lookup,
        IEnumerable<OneToManyRelationshipMetadata>? relationships = null)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(lookup);
        return EntityMetadataExtensions.CustomerNavigations(entity.ToModel(), (LookupColumn)lookup.ToModel(),
            relationships?.Select(r => (OneToManyRelationship)SdkMetadataBridge.ToModel(r)));
    }
}
