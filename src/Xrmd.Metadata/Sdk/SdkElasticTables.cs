using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Core.Errors;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata;

/// <summary>The SDK twins of <see cref="ElasticTables"/> (S.2b2; removed with the SDK view, S.2i).</summary>
public static partial class ElasticTables
{
    /// <summary>The SDK twin of <see cref="IsElastic(TableDefinition)"/>.</summary>
    public static bool IsElastic(EntityMetadata e) =>
        e is not null && string.Equals(e.TableType, TableTypeElastic, StringComparison.OrdinalIgnoreCase);

    /// <summary>The SDK twin of <see cref="NoSqlKey(TableDefinition)"/>.</summary>
    public static EntityKeyMetadata NoSqlKey(EntityMetadata e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return SdkTwin.Sdk(NoSqlKey(SdkTwin.Model(e)));
    }

    /// <summary>The SDK twin of <see cref="DemandValidEntity(TableDefinition)"/>.</summary>
    public static void DemandValidEntity(EntityMetadata e)
    {
        ArgumentNullException.ThrowIfNull(e);
        DemandValidEntity(SdkTwin.Model(e));
    }

    /// <summary>The SDK twin of <see cref="DemandValidAttribute(TableDefinition, ColumnDefinition)"/>.</summary>
    public static void DemandValidAttribute(EntityMetadata e, AttributeMetadata a)
    {
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(a);
        DemandValidAttribute(SdkTwin.Model(e), SdkTwin.Model(a));
    }

    /// <summary>The SDK twin of <see cref="DemandValidRelationship(OneToManyRelationship, TableDefinition, TableDefinition)"/>.</summary>
    public static void DemandValidRelationship(OneToManyRelationshipMetadata r, EntityMetadata referenced, EntityMetadata referencing)
    {
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(referenced);
        ArgumentNullException.ThrowIfNull(referencing);
        DemandValidRelationship(SdkTwin.Model(r), SdkTwin.Model(referenced), SdkTwin.Model(referencing));
    }

    /// <summary>The SDK twin of <see cref="UpsertClearedColumns(TableDefinition, Func{string, bool})"/>, for a request record.</summary>
    public static IReadOnlyList<string> UpsertClearedColumns(EntityMetadata e, Entity target)
    {
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(target);
        return UpsertClearedColumns(SdkTwin.Model(e), target.Contains);
    }

    /// <summary>The SDK twin of <see cref="DemandNotElastic(TableDefinition, string)"/>.</summary>
    public static void DemandNotElastic(EntityMetadata e, string feature)
    {
        ArgumentNullException.ThrowIfNull(e);
        DemandNotElastic(SdkTwin.Model(e), feature);
    }
}
