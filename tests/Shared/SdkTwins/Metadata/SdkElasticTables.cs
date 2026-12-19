using System.Text.Json;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata;

/// <summary>The test copies of the SDK twins of <see cref="ElasticTables"/> (S.2i1, Decision 5).</summary>
internal static class SdkElasticTables
{
    /// <summary>The SDK twin of <see cref="ElasticTables.IsElastic(TableDefinition)"/>.</summary>
    public static bool IsElastic(EntityMetadata e) =>
        e is not null && string.Equals(e.TableType, ElasticTables.TableTypeElastic, StringComparison.OrdinalIgnoreCase);

    /// <summary>The SDK twin of <see cref="ElasticTables.NoSqlKey(TableDefinition)"/>: the key converted to SDK through its JSON.</summary>
    public static EntityKeyMetadata NoSqlKey(EntityMetadata e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return JsonSerializer.Deserialize<EntityKeyMetadata>(JsonSerializer.Serialize(ElasticTables.NoSqlKey(e.ToModel()), MetadataJson.Options),
            MetadataSerializer.Options)!;
    }

    /// <summary>The SDK twin of <see cref="ElasticTables.DemandValidEntity(TableDefinition)"/>.</summary>
    public static void DemandValidEntity(EntityMetadata e)
    {
        ArgumentNullException.ThrowIfNull(e);
        ElasticTables.DemandValidEntity(e.ToModel());
    }

    /// <summary>The SDK twin of <see cref="ElasticTables.DemandValidAttribute(TableDefinition, ColumnDefinition)"/>.</summary>
    public static void DemandValidAttribute(EntityMetadata e, AttributeMetadata a)
    {
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(a);
        ElasticTables.DemandValidAttribute(e.ToModel(), a.ToModel());
    }

    /// <summary>
    /// The SDK twin of <see cref="ElasticTables.DemandValidRelationship(OneToManyRelationship, TableDefinition, TableDefinition)"/>:
    /// the relationship converted with <see cref="SdkMetadataBridge.ToModel(RelationshipMetadataBase)"/>.
    /// </summary>
    public static void DemandValidRelationship(OneToManyRelationshipMetadata r, EntityMetadata referenced, EntityMetadata referencing)
    {
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(referenced);
        ArgumentNullException.ThrowIfNull(referencing);
        ElasticTables.DemandValidRelationship((OneToManyRelationship)SdkMetadataBridge.ToModel(r), referenced.ToModel(), referencing.ToModel());
    }

    /// <summary>The SDK twin of <see cref="ElasticTables.DemandNotElastic(TableDefinition, string)"/>.</summary>
    public static void DemandNotElastic(EntityMetadata e, string feature)
    {
        ArgumentNullException.ThrowIfNull(e);
        ElasticTables.DemandNotElastic(e.ToModel(), feature);
    }
}
