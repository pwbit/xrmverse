using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata;

/// <summary>
/// The test copies of the SDK twins of <see cref="ActivitySchema"/> (S.2i1, Decision 5): the SDK-typed members of earlier versions,
/// with the same signatures, delegating to the model members after <c>ToModel()</c>.
/// </summary>
internal static class SdkActivitySchema
{
    /// <summary>The SDK twin of <see cref="ActivitySchema.IsActivityTable(TableDefinition)"/>.</summary>
    public static bool IsActivityTable(EntityMetadata e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return e.IsActivity == true && e.LogicalName != ActivitySchema.Pointer;
    }

    /// <summary>The SDK twin of <see cref="ActivitySchema.PrivilegeStem(TableDefinition)"/>.</summary>
    public static string? PrivilegeStem(EntityMetadata e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return ActivitySchema.PrivilegeStem(e.ToModel());
    }

    /// <summary>The SDK twin of <see cref="ActivitySchema.IsManagedLookup(ColumnDefinition)"/>.</summary>
    public static bool IsManagedLookup(AttributeMetadata a) =>
        a is LookupAttributeMetadata && ActivitySchema.IsManagedLookup(a.EntityLogicalName, a.LogicalName);

    /// <summary>The SDK twin of <see cref="ActivitySchema.IsPartyList(ColumnDefinition?)"/>.</summary>
    public static bool IsPartyList(AttributeMetadata? a) => a is LookupAttributeMetadata { AttributeType: AttributeTypeCode.PartyList };

    /// <summary>The SDK twin of <see cref="ActivitySchema.PartyLists(TableDefinition)"/>.</summary>
    public static IReadOnlyList<(string Attribute, ParticipationType Type, bool Single)> PartyLists(EntityMetadata activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        return ActivitySchema.PartyLists(activity.ToModel());
    }

    /// <summary>The SDK twin of <see cref="ActivitySchema.CommonColumns"/> (new objects on each call).</summary>
    public static IReadOnlyList<AttributeMetadata> CommonAttributes() => ActivitySchema.CommonColumns().Select(SdkMetadataBridge.ToSdk).ToList();

    /// <summary>The SDK twin of <see cref="ActivitySchema.CustomActivityColumns"/> (new objects on each call).</summary>
    public static IReadOnlyList<AttributeMetadata> CustomActivityAttributes() =>
        ActivitySchema.CustomActivityColumns().Select(SdkMetadataBridge.ToSdk).ToList();

    /// <summary>The SDK twin of <see cref="ActivitySchema.CollectionSchemaName(TableDefinition)"/>.</summary>
    public static string CollectionSchemaName(EntityMetadata activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        return ActivitySchema.CollectionSchemaName(activity.ToModel());
    }

    /// <summary>The SDK twin of <see cref="ActivitySchema.RegardingRelationship(TableDefinition, TableDefinition)"/>.</summary>
    public static OneToManyRelationshipMetadata RegardingRelationship(EntityMetadata target, EntityMetadata activity)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(activity);
        return (OneToManyRelationshipMetadata)SdkMetadataBridge.ToSdk(ActivitySchema.RegardingRelationship(target.ToModel(), activity.ToModel()));
    }

    /// <summary>The SDK twin of <see cref="ActivitySchema.NotesRelationship(TableDefinition)"/>.</summary>
    public static OneToManyRelationshipMetadata NotesRelationship(EntityMetadata target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return (OneToManyRelationshipMetadata)SdkMetadataBridge.ToSdk(ActivitySchema.NotesRelationship(target.ToModel()));
    }

    /// <summary>The SDK twin of <see cref="ActivitySchema.PartiesRelationship(TableDefinition)"/>.</summary>
    public static OneToManyRelationshipMetadata PartiesRelationship(EntityMetadata activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        return (OneToManyRelationshipMetadata)SdkMetadataBridge.ToSdk(ActivitySchema.PartiesRelationship(activity.ToModel()));
    }

    /// <summary>The SDK twin of <see cref="ActivitySchema.PartyTargetRelationshipDefinition"/>.</summary>
    public static OneToManyRelationshipMetadata PartyTargetRelationship(string target) =>
        (OneToManyRelationshipMetadata)SdkMetadataBridge.ToSdk(ActivitySchema.PartyTargetRelationshipDefinition(target));
}
