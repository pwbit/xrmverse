using System.Reflection;
using Xrmd.Core.Errors;
using Xrmd.Model;
using Xrmd.Model.Metadata;

namespace Xrmd.WebApi;

/// <summary>
/// The Web API names the metadata routes read on the model (S.2f6d2, Decision 4): the <c>$select</c> names of
/// <c>EntityDefinitions</c> and the column types a cast segment of <c>EntityDefinitions(...)/Attributes(...)/{cast}</c> may name.
/// Fixed lists of the documented Web API names, so the routes need no SDK type to answer.
/// </summary>
internal static class MetadataWireNames
{
    /// <summary>The names <c>$select</c> of <c>EntityDefinitions</c> accepts (ordinal): the properties of the Web API's <c>EntityMetadata</c>.</summary>
    internal static IReadOnlySet<string> EntityProperties { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "ActivityTypeMask", "Attributes", "AutoCreateAccessTeams", "AutoReplicateClusterRecords", "AutoRouteToOwnerQueue",
        "CanBeInCustomEntityAssociation", "CanBeInManyToMany", "CanBePrimaryEntityInRelationship", "CanBeRelatedEntityInRelationship",
        "CanChangeClusterMode", "CanChangeHierarchicalRelationship", "CanChangeTrackingBeEnabled", "CanCreateAttributes",
        "CanCreateCharts", "CanCreateForms", "CanCreateViews", "CanEnableSyncToExternalSearchIndex", "CanModifyAdditionalSettings",
        "CanTriggerWorkflow", "ChangeTrackingEnabled", "ClusterMode", "CollectionSchemaName", "CreatedOn", "DataProviderId",
        "DataSourceId", "DaysSinceRecordLastModified", "Description", "DisplayCollectionName", "DisplayName", "EnforceStateTransitions",
        "EntityColor", "EntityHelpUrl", "EntityHelpUrlEnabled", "EntitySetName", "ExtensionData", "ExternalCollectionName",
        "ExternalName", "HasActivities", "HasChanged", "HasEmailAddresses", "HasFeedback", "HasNotes", "IconLargeName",
        "IconMediumName", "IconSmallName", "IconVectorName", "IntroducedVersion", "IsAIRUpdated", "IsActivity", "IsActivityParty",
        "IsArchivalEnabled", "IsAuditEnabled", "IsAvailableOffline", "IsBPFEntity", "IsBusinessProcessEnabled", "IsChildEntity",
        "IsConnectionsEnabled", "IsCustomEntity", "IsCustomizable", "IsDocumentManagementEnabled", "IsDocumentRecommendationsEnabled",
        "IsDuplicateDetectionEnabled", "IsEnabledForCharts", "IsEnabledForExternalChannels", "IsEnabledForTrace", "IsImportable",
        "IsInteractionCentricEnabled", "IsIntersect", "IsKnowledgeManagementEnabled", "IsLogicalEntity", "IsMSTeamsIntegrationEnabled",
        "IsMailMergeEnabled", "IsManaged", "IsMappable", "IsOfflineInMobileClient", "IsOneNoteIntegrationEnabled",
        "IsOptimisticConcurrencyEnabled", "IsPrivate", "IsQuickCreateEnabled", "IsReadOnlyInMobileClient", "IsReadingPaneEnabled",
        "IsRenameable", "IsRetentionEnabled", "IsRetrieveAuditEnabled", "IsRetrieveMultipleAuditEnabled", "IsSLAEnabled",
        "IsSolutionAware", "IsStateModelAware", "IsValidForAdvancedFind", "IsValidForQueue", "IsVisibleInMobile",
        "IsVisibleInMobileClient", "Keys", "LogicalCollectionName", "LogicalName", "ManyToManyRelationships", "ManyToOneRelationships",
        "MetadataId", "MobileOfflineFilters", "ModifiedOn", "ObjectTypeCode", "OneToManyRelationships", "OwnerId", "OwnerIdType",
        "OwnershipType", "OwningBusinessUnit", "PrimaryIdAttribute", "PrimaryImageAttribute", "PrimaryKey", "PrimaryNameAttribute",
        "Privileges", "RecurrenceBaseEntityLogicalName", "ReportViewName", "SchemaName", "SettingOf", "Settings",
        "SyncToExternalSearchIndex", "TableType", "UsesBusinessDataLabelTable",
    };

    /// <summary>
    /// The Web API column types a cast may name (ordinal, as a type name is case-sensitive), each with the model column class paired
    /// with it by <see cref="WireTypeAttribute"/>: the cast accepts a column that is an instance of that class.
    /// </summary>
    internal static IReadOnlyDictionary<string, Type> ColumnCasts { get; } = new Dictionary<string, Type>(StringComparer.Ordinal)
    {
        ["AttributeMetadata"] = typeof(ColumnDefinition),
        ["BigIntAttributeMetadata"] = typeof(BigIntColumn),
        ["BooleanAttributeMetadata"] = typeof(BooleanColumn),
        ["DateTimeAttributeMetadata"] = typeof(DateTimeColumn),
        ["DecimalAttributeMetadata"] = typeof(DecimalColumn),
        ["DoubleAttributeMetadata"] = typeof(DoubleColumn),
        ["EntityNameAttributeMetadata"] = typeof(EntityNameColumn),
        ["EnumAttributeMetadata"] = typeof(ChoiceColumnBase),
        ["FileAttributeMetadata"] = typeof(FileColumn),
        ["ImageAttributeMetadata"] = typeof(ImageColumn),
        ["IntegerAttributeMetadata"] = typeof(IntegerColumn),
        ["LookupAttributeMetadata"] = typeof(LookupColumn),
        ["ManagedPropertyAttributeMetadata"] = typeof(ManagedPropertyColumn),
        ["MemoAttributeMetadata"] = typeof(MemoColumn),
        ["MoneyAttributeMetadata"] = typeof(MoneyColumn),
        ["MultiSelectPicklistAttributeMetadata"] = typeof(MultiChoiceColumn),
        ["PicklistAttributeMetadata"] = typeof(ChoiceColumn),
        ["StateAttributeMetadata"] = typeof(StateColumn),
        ["StatusAttributeMetadata"] = typeof(StatusColumn),
        ["StringAttributeMetadata"] = typeof(TextColumn),
        ["UniqueIdentifierAttributeMetadata"] = typeof(UniqueIdentifierColumn),
    };

    /// <summary>The Web API type name of the column's class: its <see cref="WireTypeAttribute"/>, the nearest one up the hierarchy.</summary>
    internal static string WireName(ColumnDefinition column)
    {
        for (var type = column.GetType(); type is not null; type = type.BaseType)
            if (type.GetCustomAttribute<WireTypeAttribute>(inherit: false) is { } wire) return wire.Name;
        throw new InvalidOperationException($"{column.GetType().Name} has no [WireType].");
    }

    /// <summary>
    /// A cast segment names the column's Web API type or one of its base types: <c>Microsoft.Dynamics.CRM.</c> followed by a name of
    /// <see cref="ColumnCasts"/> (400 "Unknown attribute metadata type" otherwise), whose model class the column is an instance of
    /// (400 otherwise).
    /// </summary>
    internal static void EnsureCast(ColumnDefinition column, string cast)
    {
        var key = cast.StartsWith(MetadataJson.ODataTypePrefix, StringComparison.Ordinal) ? cast[MetadataJson.ODataTypePrefix.Length..] : null;
        if (key is null || !ColumnCasts.TryGetValue(key, out var type))
            throw XrmdFaultException.InvalidArgument($"Unknown attribute metadata type '{cast}'.");
        if (!type.IsInstanceOfType(column))
            throw XrmdFaultException.InvalidArgument($"Attribute '{column.LogicalName}' is a {WireName(column)}, not a {key}.");
    }
}
