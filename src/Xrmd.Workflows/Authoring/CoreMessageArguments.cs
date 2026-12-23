using System.Collections.Frozen;
using Xrmd.Workflows.Engine;

namespace Xrmd.Workflows.Authoring;

/// <summary>
/// The parameters of the messages a perform action step may call among the core's own (S.2h1b, Decision 4): for each, the request
/// parameters and the response properties xrmverse gives it, each with the full name of its CLR type, the same in both kinds of
/// organization (on the Microsoft SDK and on the xrmverse SDK). The inputs come first, then the outputs, each by ordinal name; the
/// bound <c>Target</c> is not one of them. The core's messages answered outside the pipeline, which a step does not call, are listed
/// too, with the same answers as before the table (S.2h1b, Decision 4).
/// </summary>
internal static class CoreMessageArguments
{
    /// <summary>The arguments of each message of the table, by message name (case ignored, as the pipeline matches messages).</summary>
    private static readonly FrozenDictionary<string, CalleeArgument[]> Table = new Dictionary<string, CalleeArgument[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["Create"] =
        [
            Out("id", "System.Guid"),
        ],
        ["Retrieve"] =
        [
            In("ColumnSet", "Microsoft.Xrm.Sdk.Query.ColumnSet"),
            In("RelatedEntitiesQuery", "Microsoft.Xrm.Sdk.RelationshipQueryCollection"),
            In("ReturnNotifications", "System.Boolean"),
            Out("Entity", "Microsoft.Xrm.Sdk.Entity"),
            Out("Notifications", "System.Object"),
        ],
        ["Update"] =
        [
            In("ConcurrencyBehavior", "Microsoft.Xrm.Sdk.ConcurrencyBehavior"),
        ],
        ["Delete"] =
        [
            In("ConcurrencyBehavior", "Microsoft.Xrm.Sdk.ConcurrencyBehavior"),
        ],
        ["RetrieveMultiple"] =
        [
            In("Query", "Microsoft.Xrm.Sdk.Query.QueryBase"),
            Out("EntityCollection", "Microsoft.Xrm.Sdk.EntityCollection"),
        ],
        ["Assign"] =
        [
            In("Assignee", "Microsoft.Xrm.Sdk.EntityReference"),
        ],
        ["Associate"] =
        [
            In("RelatedEntities", "Microsoft.Xrm.Sdk.EntityReferenceCollection"),
            In("Relationship", "Microsoft.Xrm.Sdk.Relationship"),
        ],
        ["Disassociate"] =
        [
            In("RelatedEntities", "Microsoft.Xrm.Sdk.EntityReferenceCollection"),
            In("Relationship", "Microsoft.Xrm.Sdk.Relationship"),
        ],
        ["GrantAccess"] =
        [
            In("PrincipalAccess", "Microsoft.Crm.Sdk.Messages.PrincipalAccess"),
        ],
        ["ModifyAccess"] =
        [
            In("PrincipalAccess", "Microsoft.Crm.Sdk.Messages.PrincipalAccess"),
        ],
        ["RevokeAccess"] =
        [
            In("Revokee", "Microsoft.Xrm.Sdk.EntityReference"),
        ],
        ["AddPrivilegesRole"] =
        [
            In("Privileges", "Microsoft.Crm.Sdk.Messages.RolePrivilege[]"),
            In("RoleId", "System.Guid"),
        ],
        ["ReplacePrivilegesRole"] =
        [
            In("Privileges", "Microsoft.Crm.Sdk.Messages.RolePrivilege[]"),
            In("RoleId", "System.Guid"),
        ],
        ["RemovePrivilegeRole"] =
        [
            In("PrivilegeId", "System.Guid"),
            In("RoleId", "System.Guid"),
        ],
        ["InitializeFileBlocksUpload"] =
        [
            In("FileAttributeName", "System.String"),
            In("FileName", "System.String"),
            Out("FileContinuationToken", "System.String"),
        ],
        ["UploadBlock"] =
        [
            In("BlockData", "System.Byte[]"),
            In("BlockId", "System.String"),
            In("FileContinuationToken", "System.String"),
        ],
        ["CommitFileBlocksUpload"] =
        [
            In("BlockList", "System.String[]"),
            In("FileContinuationToken", "System.String"),
            In("FileName", "System.String"),
            In("MimeType", "System.String"),
            Out("FileId", "System.Guid"),
            Out("FileSizeInBytes", "System.Int64"),
        ],
        ["DeleteFile"] =
        [
            In("FileId", "System.Guid"),
        ],
        ["InitializeFileBlocksDownload"] =
        [
            In("DataSource", "System.String"),
            In("FileAttributeName", "System.String"),
            Out("FileContinuationToken", "System.String"),
            Out("FileName", "System.String"),
            Out("FileSizeInBytes", "System.Int64"),
            Out("IsChunkingSupported", "System.Boolean"),
        ],
        ["DownloadBlock"] =
        [
            In("BlockLength", "System.Int64"),
            In("FileContinuationToken", "System.String"),
            In("Offset", "System.Int64"),
            Out("Data", "System.Byte[]"),
        ],
        ["AddUserToRecordTeam"] =
        [
            In("Record", "Microsoft.Xrm.Sdk.EntityReference"),
            In("SystemUserId", "System.Guid"),
            In("TeamTemplateId", "System.Guid"),
            Out("AccessTeamId", "System.Guid"),
        ],
        ["RemoveUserFromRecordTeam"] =
        [
            In("Record", "Microsoft.Xrm.Sdk.EntityReference"),
            In("SystemUserId", "System.Guid"),
            In("TeamTemplateId", "System.Guid"),
            Out("AccessTeamId", "System.Guid"),
        ],
        ["RetrieveEntityChanges"] =
        [
            In("Columns", "Microsoft.Xrm.Sdk.Query.ColumnSet"),
            In("DataVersion", "System.String"),
            In("EntityName", "System.String"),
            In("GetGlobalMetadataVersion", "System.Boolean"),
            In("PageInfo", "Microsoft.Xrm.Sdk.Query.PagingInfo"),
            Out("EntityChanges", "Microsoft.Xrm.Sdk.BusinessEntityChanges"),
        ],
        ["PublishDuplicateRule"] =
        [
            In("DuplicateRuleId", "System.Guid"),
            Out("JobId", "System.Guid"),
        ],
        ["UnpublishDuplicateRule"] =
        [
            In("DuplicateRuleId", "System.Guid"),
        ],
        ["RetrieveDuplicates"] =
        [
            In("BusinessEntity", "Microsoft.Xrm.Sdk.Entity"),
            In("MatchingEntityName", "System.String"),
            In("PagingInfo", "Microsoft.Xrm.Sdk.Query.PagingInfo"),
            Out("DuplicateCollection", "Microsoft.Xrm.Sdk.EntityCollection"),
        ],
        ["BulkDetectDuplicates"] =
        [
            In("CCRecipients", "System.Guid[]"),
            In("JobName", "System.String"),
            In("Query", "Microsoft.Xrm.Sdk.Query.QueryBase"),
            In("RecurrencePattern", "System.String"),
            In("RecurrenceStartTime", "System.DateTime"),
            In("SendEmailNotification", "System.Boolean"),
            In("TemplateId", "System.Guid"),
            In("ToRecipients", "System.Guid[]"),
            Out("JobId", "System.Guid"),
        ],
        ["RetrieveExchangeRate"] =
        [
            In("TransactionCurrencyId", "System.Guid"),
            Out("ExchangeRate", "System.Decimal"),
        ],
        ["SendEmail"] =
        [
            In("EmailId", "System.Guid"),
            In("IssueSend", "System.Boolean"),
            In("TrackingToken", "System.String"),
            Out("Subject", "System.String"),
        ],
        ["GetTrackingTokenEmail"] =
        [
            In("Subject", "System.String"),
            Out("TrackingToken", "System.String"),
        ],
        ["Upsert"] =
        [
            Out("RecordCreated", "System.Boolean"),
        ],
        ["ExecuteCosmosSqlQuery"] = [],
        ["AddToQueue"] =
        [
            In("DestinationQueueId", "System.Guid"),
            In("QueueItemProperties", "Microsoft.Xrm.Sdk.Entity"),
            In("SourceQueueId", "System.Guid"),
            Out("QueueItemId", "System.Guid"),
        ],
        ["RemoveFromQueue"] =
        [
            In("QueueItemId", "System.Guid"),
        ],
        ["RouteTo"] =
        [
            In("QueueItemId", "System.Guid"),
        ],
        ["AddPrincipalToQueue"] =
        [
            In("Principal", "Microsoft.Xrm.Sdk.Entity"),
            In("QueueId", "System.Guid"),
        ],
        ["PickFromQueue"] =
        [
            In("QueueItemId", "System.Guid"),
            In("RemoveQueueItem", "System.Boolean"),
            In("WorkerId", "System.Guid"),
        ],
        ["ReleaseToQueue"] =
        [
            In("QueueItemId", "System.Guid"),
        ],
        ["RetrieveUserQueues"] =
        [
            In("IncludePublic", "System.Boolean"),
            In("UserId", "System.Guid"),
            Out("EntityCollection", "Microsoft.Xrm.Sdk.EntityCollection"),
        ],
        ["CalculateRollupField"] =
        [
            In("FieldName", "System.String"),
            Out("Entity", "Microsoft.Xrm.Sdk.Entity"),
        ],
        ["ExecuteWorkflow"] =
        [
            In("EntityId", "System.Guid"),
            In("InputArguments", "Microsoft.Crm.Sdk.Messages.InputArgumentCollection"),
            In("WorkflowId", "System.Guid"),
            Out("Id", "System.Guid"),
        ],
        ["WhoAmI"] =
        [
            Out("BusinessUnitId", "System.Guid"),
            Out("OrganizationId", "System.Guid"),
            Out("UserId", "System.Guid"),
        ],
        ["RetrieveUserPrivileges"] =
        [
            In("UserId", "System.Guid"),
            Out("RolePrivileges", "Microsoft.Crm.Sdk.Messages.RolePrivilege[]"),
        ],
        ["RetrieveAppComponents"] =
        [
            In("AppModuleId", "System.Guid"),
            Out("AppComponents", "Microsoft.Xrm.Sdk.EntityCollection"),
        ],
        ["RetrieveUnpublished"] =
        [
            In("ColumnSet", "Microsoft.Xrm.Sdk.Query.ColumnSet"),
            Out("Entity", "Microsoft.Xrm.Sdk.Entity"),
        ],
        ["InitializeFrom"] =
        [
            In("EntityMoniker", "Microsoft.Xrm.Sdk.EntityReference"),
            In("SkipParentalRelationshipMapping", "System.Boolean"),
            In("TargetEntityName", "System.String"),
            In("TargetFieldType", "Microsoft.Crm.Sdk.Messages.TargetFieldType"),
            Out("Entity", "Microsoft.Xrm.Sdk.Entity"),
        ],
        ["RetrieveEntity"] =
        [
            In("EntityFilters", "Microsoft.Xrm.Sdk.Metadata.EntityFilters"),
            In("LogicalName", "System.String"),
            In("MetadataId", "System.Guid"),
            In("RetrieveAsIfPublished", "System.Boolean"),
            Out("EntityMetadata", "Microsoft.Xrm.Sdk.Metadata.EntityMetadata"),
        ],
        ["RetrieveAttribute"] =
        [
            In("ColumnNumber", "System.Int32"),
            In("EntityLogicalName", "System.String"),
            In("LogicalName", "System.String"),
            In("MetadataId", "System.Guid"),
            In("RetrieveAsIfPublished", "System.Boolean"),
            Out("AttributeMetadata", "Microsoft.Xrm.Sdk.Metadata.AttributeMetadata"),
        ],
        ["ImportSolution"] =
        [
            In("AsyncRibbonProcessing", "System.Boolean"),
            In("ComponentParameters", "Microsoft.Xrm.Sdk.EntityCollection"),
            In("ConvertToManaged", "System.Boolean"),
            In("CustomizationFile", "System.Byte[]"),
            In("HoldingSolution", "System.Boolean"),
            In("ImportJobId", "System.Guid"),
            In("IsTemplateMode", "System.Boolean"),
            In("LayerDesiredOrder", "Microsoft.Xrm.Sdk.LayerDesiredOrder"),
            In("OverwriteUnmanagedCustomizations", "System.Boolean"),
            In("PublishWorkflows", "System.Boolean"),
            In("SkipProductUpdateDependencies", "System.Boolean"),
            In("SkipQueueRibbonJob", "System.Boolean"),
            In("SolutionParameters", "Microsoft.Xrm.Sdk.SolutionParameters"),
            In("TemplateDisplayNamePrefix", "System.String"),
            In("TemplateSuffix", "System.String"),
        ],
        ["RetrieveFormattedImportJobResults"] =
        [
            In("ImportJobId", "System.Guid"),
            Out("FormattedResults", "System.String"),
        ],
        ["RetrievePrincipalAccess"] =
        [
            In("Principal", "Microsoft.Xrm.Sdk.EntityReference"),
            Out("AccessRights", "Microsoft.Crm.Sdk.Messages.AccessRights"),
        ],
        ["RetrieveSharedPrincipalsAndAccess"] =
        [
            Out("PrincipalAccesses", "Microsoft.Crm.Sdk.Messages.PrincipalAccess[]"),
        ],
        ["ImportSolutionAsync"] =
        [
            In("AsyncRibbonProcessing", "System.Boolean"),
            In("ComponentParameters", "Microsoft.Xrm.Sdk.EntityCollection"),
            In("ConvertToManaged", "System.Boolean"),
            In("CustomizationFile", "System.Byte[]"),
            In("HoldingSolution", "System.Boolean"),
            In("ImportJobId", "System.Guid"),
            In("IsTemplateMode", "System.Boolean"),
            In("LayerDesiredOrder", "Microsoft.Xrm.Sdk.LayerDesiredOrder"),
            In("OverwriteUnmanagedCustomizations", "System.Boolean"),
            In("PublishWorkflows", "System.Boolean"),
            In("SkipProductUpdateDependencies", "System.Boolean"),
            In("SkipQueueRibbonJob", "System.Boolean"),
            In("SolutionParameters", "Microsoft.Xrm.Sdk.SolutionParameters"),
            In("TemplateDisplayNamePrefix", "System.String"),
            In("TemplateSuffix", "System.String"),
            Out("AsyncOperationId", "System.Guid"),
            Out("ImportJobKey", "System.String"),
        ],
        ["ExecuteAsync"] =
        [
            In("Request", "Microsoft.Xrm.Sdk.OrganizationRequest"),
            Out("AsyncJobId", "System.Guid"),
        ],
        ["UninstallSolutionAsync"] =
        [
            In("SolutionUniqueName", "System.String"),
            Out("AsyncOperationId", "System.Guid"),
        ],
        ["StageAndUpgradeAsync"] =
        [
            In("AsyncRibbonProcessing", "System.Boolean"),
            In("ComponentParameters", "Microsoft.Xrm.Sdk.EntityCollection"),
            In("ConvertToManaged", "System.Boolean"),
            In("CustomizationFile", "System.Byte[]"),
            In("ImportJobId", "System.Guid"),
            In("LayerDesiredOrder", "Microsoft.Xrm.Sdk.LayerDesiredOrder"),
            In("OverwriteUnmanagedCustomizations", "System.Boolean"),
            In("PublishWorkflows", "System.Boolean"),
            In("SkipProductUpdateDependencies", "System.Boolean"),
            In("SkipQueueRibbonJob", "System.Boolean"),
            In("SolutionParameters", "Microsoft.Xrm.Sdk.SolutionParameters"),
            Out("AsyncOperationId", "System.Guid"),
            Out("ImportJobKey", "System.String"),
        ],
        ["DeleteAndPromoteAsync"] =
        [
            In("UniqueName", "System.String"),
            Out("AsyncOperationId", "System.Guid"),
        ],
        ["ExportSolution"] =
        [
            In("ExportAutoNumberingSettings", "System.Boolean"),
            In("ExportCalendarSettings", "System.Boolean"),
            In("ExportComponentsParams", "Microsoft.Xrm.Sdk.ExportComponentsParams"),
            In("ExportCustomizationSettings", "System.Boolean"),
            In("ExportEmailTrackingSettings", "System.Boolean"),
            In("ExportExternalApplications", "System.Boolean"),
            In("ExportGeneralSettings", "System.Boolean"),
            In("ExportIsvConfig", "System.Boolean"),
            In("ExportMarketingSettings", "System.Boolean"),
            In("ExportOutlookSynchronizationSettings", "System.Boolean"),
            In("ExportRelationshipRoles", "System.Boolean"),
            In("ExportSales", "System.Boolean"),
            In("Managed", "System.Boolean"),
            In("SolutionName", "System.String"),
            In("TargetVersion", "System.String"),
            Out("ExportSolutionFile", "System.Byte[]"),
        ],
        ["StageAndUpgrade"] =
        [
            In("AsyncRibbonProcessing", "System.Boolean"),
            In("ComponentParameters", "Microsoft.Xrm.Sdk.EntityCollection"),
            In("ConvertToManaged", "System.Boolean"),
            In("CustomizationFile", "System.Byte[]"),
            In("ImportJobId", "System.Guid"),
            In("LayerDesiredOrder", "Microsoft.Xrm.Sdk.LayerDesiredOrder"),
            In("OverwriteUnmanagedCustomizations", "System.Boolean"),
            In("PublishWorkflows", "System.Boolean"),
            In("SkipProductUpdateDependencies", "System.Boolean"),
            In("SkipQueueRibbonJob", "System.Boolean"),
            In("SolutionParameters", "Microsoft.Xrm.Sdk.SolutionParameters"),
            Out("SolutionId", "System.Guid"),
        ],
        ["DeleteAndPromote"] =
        [
            In("UniqueName", "System.String"),
            Out("SolutionId", "System.Guid"),
        ],
        ["CreateEntity"] =
        [
            In("Entity", "Microsoft.Xrm.Sdk.Metadata.EntityMetadata"),
            In("HasActivities", "System.Boolean"),
            In("HasFeedback", "System.Boolean"),
            In("HasNotes", "System.Boolean"),
            In("PrimaryAttribute", "Microsoft.Xrm.Sdk.Metadata.StringAttributeMetadata"),
            In("SolutionUniqueName", "System.String"),
            Out("AttributeId", "System.Guid"),
            Out("EntityId", "System.Guid"),
        ],
        ["CreateAttribute"] =
        [
            In("Attribute", "Microsoft.Xrm.Sdk.Metadata.AttributeMetadata"),
            In("EntityName", "System.String"),
            In("SolutionUniqueName", "System.String"),
            Out("AttributeId", "System.Guid"),
        ],
        ["CreateOneToMany"] =
        [
            In("Lookup", "Microsoft.Xrm.Sdk.Metadata.LookupAttributeMetadata"),
            In("OneToManyRelationship", "Microsoft.Xrm.Sdk.Metadata.OneToManyRelationshipMetadata"),
            In("SolutionUniqueName", "System.String"),
            Out("AttributeId", "System.Guid"),
            Out("RelationshipId", "System.Guid"),
        ],
        ["CreateManyToMany"] =
        [
            In("IntersectEntitySchemaName", "System.String"),
            In("ManyToManyRelationship", "Microsoft.Xrm.Sdk.Metadata.ManyToManyRelationshipMetadata"),
            In("SolutionUniqueName", "System.String"),
            Out("ManyToManyRelationshipId", "System.Guid"),
        ],
        ["CreateCustomerRelationships"] =
        [
            In("Lookup", "Microsoft.Xrm.Sdk.Metadata.LookupAttributeMetadata"),
            In("OneToManyRelationships", "Microsoft.Xrm.Sdk.Metadata.OneToManyRelationshipMetadata[]"),
            In("SolutionUniqueName", "System.String"),
            Out("AttributeId", "System.Guid"),
            Out("RelationshipIds", "System.Guid[]"),
        ],
        ["CreateOptionSet"] =
        [
            In("OptionSet", "Microsoft.Xrm.Sdk.Metadata.OptionSetMetadataBase"),
            In("SolutionUniqueName", "System.String"),
            Out("OptionSetId", "System.Guid"),
        ],
        ["UpdateEntity"] =
        [
            In("Entity", "Microsoft.Xrm.Sdk.Metadata.EntityMetadata"),
            In("HasActivities", "System.Nullable`1[[System.Boolean, System.Private.CoreLib, Version=10.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]"),
            In("HasFeedback", "System.Nullable`1[[System.Boolean, System.Private.CoreLib, Version=10.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]"),
            In("HasNotes", "System.Nullable`1[[System.Boolean, System.Private.CoreLib, Version=10.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]"),
            In("MergeLabels", "System.Boolean"),
            In("SolutionUniqueName", "System.String"),
        ],
        ["UpdateAttribute"] =
        [
            In("Attribute", "Microsoft.Xrm.Sdk.Metadata.AttributeMetadata"),
            In("EntityName", "System.String"),
            In("MergeLabels", "System.Boolean"),
            In("SolutionUniqueName", "System.String"),
        ],
        ["UpdateOptionSet"] =
        [
            In("MergeLabels", "System.Boolean"),
            In("OptionSet", "Microsoft.Xrm.Sdk.Metadata.OptionSetMetadataBase"),
            In("SolutionUniqueName", "System.String"),
        ],
        ["InsertOptionValue"] =
        [
            In("AttributeLogicalName", "System.String"),
            In("Description", "Microsoft.Xrm.Sdk.Label"),
            In("EntityLogicalName", "System.String"),
            In("Label", "Microsoft.Xrm.Sdk.Label"),
            In("OptionSetName", "System.String"),
            In("ParentValues", "System.Int32[]"),
            In("SolutionUniqueName", "System.String"),
            In("Value", "System.Nullable`1[[System.Int32, System.Private.CoreLib, Version=10.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]"),
            Out("NewOptionValue", "System.Int32"),
        ],
        ["UpdateOptionValue"] =
        [
            In("AttributeLogicalName", "System.String"),
            In("Description", "Microsoft.Xrm.Sdk.Label"),
            In("EntityLogicalName", "System.String"),
            In("Label", "Microsoft.Xrm.Sdk.Label"),
            In("MergeLabels", "System.Boolean"),
            In("OptionSetName", "System.String"),
            In("ParentValues", "System.Int32[]"),
            In("SolutionUniqueName", "System.String"),
            In("Value", "System.Int32"),
        ],
        ["DeleteEntity"] =
        [
            In("LogicalName", "System.String"),
        ],
        ["DeleteAttribute"] =
        [
            In("EntityLogicalName", "System.String"),
            In("LogicalName", "System.String"),
        ],
        ["DeleteRelationship"] =
        [
            In("Name", "System.String"),
        ],
        ["DeleteOptionSet"] =
        [
            In("Name", "System.String"),
        ],
        ["PublishXml"] =
        [
            In("ParameterXml", "System.String"),
        ],
        ["PublishAllXml"] = [],
        ["AddSolutionComponent"] =
        [
            In("AddRequiredComponents", "System.Boolean"),
            In("ComponentId", "System.Guid"),
            In("ComponentType", "System.Int32"),
            In("DoNotIncludeSubcomponents", "System.Boolean"),
            In("IncludedComponentSettingsValues", "System.String[]"),
            In("SolutionUniqueName", "System.String"),
            Out("id", "System.Guid"),
        ],
        ["RemoveSolutionComponent"] =
        [
            In("ComponentId", "System.Guid"),
            In("ComponentType", "System.Int32"),
            In("SolutionUniqueName", "System.String"),
            Out("id", "System.Guid"),
        ],
        ["RetrieveRelationship"] =
        [
            In("MetadataId", "System.Guid"),
            In("Name", "System.String"),
            In("RetrieveAsIfPublished", "System.Boolean"),
            Out("RelationshipMetadata", "Microsoft.Xrm.Sdk.Metadata.RelationshipMetadataBase"),
        ],
        ["RetrieveOptionSet"] =
        [
            In("MetadataId", "System.Guid"),
            In("Name", "System.String"),
            In("RetrieveAsIfPublished", "System.Boolean"),
            Out("OptionSetMetadata", "Microsoft.Xrm.Sdk.Metadata.OptionSetMetadataBase"),
        ],
        ["RetrieveAllOptionSets"] =
        [
            In("RetrieveAsIfPublished", "System.Boolean"),
            Out("OptionSetMetadata", "Microsoft.Xrm.Sdk.Metadata.OptionSetMetadataBase[]"),
        ],
        ["RetrieveAllEntities"] =
        [
            In("EntityFilters", "Microsoft.Xrm.Sdk.Metadata.EntityFilters"),
            In("RetrieveAsIfPublished", "System.Boolean"),
            Out("EntityMetadata", "Microsoft.Xrm.Sdk.Metadata.EntityMetadata[]"),
            Out("Timestamp", "System.String"),
        ],
        ["RetrieveAuditDetails"] =
        [
            In("AuditId", "System.Guid"),
            Out("AuditDetail", "Microsoft.Crm.Sdk.Messages.AuditDetail"),
        ],
        ["RetrieveRecordChangeHistory"] =
        [
            In("PagingInfo", "Microsoft.Xrm.Sdk.Query.PagingInfo"),
            Out("AuditDetailCollection", "Microsoft.Crm.Sdk.Messages.AuditDetailCollection"),
        ],
        ["RetrieveAttributeChangeHistory"] =
        [
            In("AttributeLogicalName", "System.String"),
            In("PagingInfo", "Microsoft.Xrm.Sdk.Query.PagingInfo"),
            Out("AuditDetailCollection", "Microsoft.Crm.Sdk.Messages.AuditDetailCollection"),
        ],
        ["DeleteRecordChangeHistory"] =
        [
            Out("DeletedEntriesCount", "System.Int32"),
        ],
        ["DeleteAuditData"] =
        [
            In("EndDate", "System.DateTime"),
            Out("PartitionsDeleted", "System.Int32"),
        ],
        ["SetState"] =
        [
            In("EntityMoniker", "Microsoft.Xrm.Sdk.EntityReference"),
            In("State", "Microsoft.Xrm.Sdk.OptionSetValue"),
            In("Status", "Microsoft.Xrm.Sdk.OptionSetValue"),
        ],
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every message name of the table, case ignored (S.2h1b, Decision 4).</summary>
    internal static IReadOnlySet<string> Known { get; } = Table.Keys.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The arguments of <paramref name="message"/> (case ignored); none for a name the table does not hold.</summary>
    internal static IReadOnlyList<CalleeArgument> Of(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return Table.TryGetValue(message, out var arguments) ? Array.AsReadOnly(arguments) : [];
    }

    private static CalleeArgument In(string name, string clrType) => new(name, clrType, true);

    private static CalleeArgument Out(string name, string clrType) => new(name, clrType, false);
}
