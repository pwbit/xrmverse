using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata;

/// <summary>
/// The server-side setters for <see cref="EntityMetadata"/> members the SDK exposes read-only (S.2b2; removed with the SDK view, S.2i).
/// The setters change their argument in place and keep their SDK body (ruling R3); on the model the properties are plain setters. The
/// SDK twins of the navigation names, with test callers only, are copies in the tests (S.2i1, Decision 5).
/// </summary>
public static partial class EntityMetadataExtensions
{
    public static void SetAttributes(this EntityMetadata entity, IEnumerable<AttributeMetadata> attributes) =>
        SdkProperty.Set(entity, nameof(EntityMetadata.Attributes), attributes.ToArray());

    /// <summary>
    /// Sets the relationships of <paramref name="entity"/>: copies of the one-to-many relationships of
    /// <paramref name="oneToMany"/> (every one, as <see cref="OneToManyRelationships"/> gives them) it is the referencing
    /// entity of (<c>ManyToOneRelationships</c>) or the referenced entity of (<c>OneToManyRelationships</c>), and of the
    /// saved many-to-many relationships of <paramref name="manyToMany"/> it is a side of.
    /// </summary>
    public static void SetRelationships(this EntityMetadata entity, IEnumerable<OneToManyRelationshipMetadata> oneToMany,
        IEnumerable<ManyToManyRelationshipMetadata> manyToMany)
    {
        var all = oneToMany.ToList();
        var manyToOne = all.Where(r => r.ReferencingEntity == entity.LogicalName).Select(MetadataSerializer.Clone).ToArray();
        var referenced = all.Where(r => r.ReferencedEntity == entity.LogicalName).Select(MetadataSerializer.Clone).ToArray();
        var related = manyToMany
            .Where(r => r.Entity1LogicalName == entity.LogicalName || r.Entity2LogicalName == entity.LogicalName)
            .Select(MetadataSerializer.Clone)
            .ToArray();
        SdkProperty.Set(entity, nameof(EntityMetadata.ManyToOneRelationships), manyToOne);
        SdkProperty.Set(entity, nameof(EntityMetadata.OneToManyRelationships), referenced);
        SdkProperty.Set(entity, nameof(EntityMetadata.ManyToManyRelationships), related);
    }
}
