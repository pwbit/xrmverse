using System.Globalization;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The reads the seven startup settings upgrades of <c>Xrmd.Solution</c> make of the metadata through the store's SDK views, frozen as
/// they are before the upgrades move onto the model (S.2g2a, Decision 3): each member copies today's expressions (SDK types, the
/// same order) and names the source lines it copies. For each upgrade, the selection it makes over <c>GetAllEntities()</c> (and
/// <c>GetEntity</c>, <c>GetOneToManyRelationships</c>, <c>GetRelationship</c> where it reads them), each table or column with what
/// the SDK predicates answer for it, and the values it would write before any kept XML is read. An SDK twin that goes when the
/// upgrades move is copied here by its body, so these reads stay what they are today.
/// </summary>
internal static class SettingsUpgradesAsBefore
{
    private static string Flag(bool value) => value ? "true" : "false";

    // ---- AuditSettingsUpgrade ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>AuditSettingsUpgrade.EnsureAsync</c> l. 42–68: every table without <c>IsAuditEnabled</c> (an intersect table apart), then
    /// every column of each table without it.
    /// </summary>
    internal static List<(string Table, string? Column, string Reason)> Audit(IMetadataStore store)
    {
        var selection = new List<(string, string?, string)>();
        foreach (var entity in store.GetAllEntities())
        {
            if (entity.IsAuditEnabled is null)
                selection.Add((entity.LogicalName, null, entity.IsIntersect == true ? "no setting, intersect" : "no setting"));
            foreach (var attribute in (entity.Attributes ?? []).Where(a => a.IsAuditEnabled is null))
                selection.Add((entity.LogicalName, attribute.LogicalName, "no setting"));
        }
        return selection;
    }

    /// <summary>
    /// The settings <c>AuditSettingsUpgrade.EnsureAsync</c> would write when no kept XML gives a value (l. 48–54 and 60–67): a table
    /// its default (<c>AuditDefaults.ForEntity</c> with <c>MetadataStore.IsSystemEntity</c>), an intersect table off and fixed; a
    /// column the rule of <c>AuditDefaults.ForAttribute</c> with the table's primary id.
    /// </summary>
    internal static List<(string Entity, string? Attribute, bool Value, bool CanBeChanged)> AuditSettings(IMetadataStore store)
    {
        var settings = new List<(string, string?, bool, bool)>();
        foreach (var entity in store.GetAllEntities())
        {
            if (entity.IsAuditEnabled is null)
            {
                var fallback = SdkAuditDefaults.ForEntity(entity.LogicalName, SdkMetadataStore.IsSystemEntity(entity));
                var setting = entity.IsIntersect == true
                    ? SdkAuditDefaults.Managed(false, canBeChanged: false)
                    : SdkAuditDefaults.Managed(fallback.Value, fallback.CanBeChanged);
                settings.Add((entity.LogicalName, null, setting.Value, setting.CanBeChanged));
            }
            foreach (var attribute in (entity.Attributes ?? []).Where(a => a.IsAuditEnabled is null))
            {
                var rule = SdkAuditDefaults.ForAttribute(attribute, entity.PrimaryIdAttribute);
                var setting = SdkAuditDefaults.Managed(rule.Value, rule.CanBeChanged);
                settings.Add((entity.LogicalName, attribute.LogicalName, setting.Value, setting.CanBeChanged));
            }
        }
        return settings;
    }

    // ---- AccessTeamSettingsUpgrade -------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>AccessTeamSettingsUpgrade.EnsureAsync</c> l. 39–58: for each table, what its SDK definition answers once a kept
    /// <c>1</c> is read: already on (l. 46), not allowed (l. 47), or allowed.
    /// </summary>
    internal static List<(string Table, string? Column, string Reason)> AccessTeams(IMetadataStore store)
    {
        var selection = new List<(string, string?, string)>();
        foreach (var entity in store.GetAllEntities())
            selection.Add((entity.LogicalName, null,
                entity.AutoCreateAccessTeams == true ? "on"
                : !AllowsAccessTeams(entity.OwnershipType) || entity.IsIntersect == true ? "not allowed"
                : "allowed"));
        return selection;
    }

    /// <summary>The body of the SDK twin <c>AccessTeamSchema.AllowsAccessTeams(OwnershipTypes?)</c> (<c>Sdk/SdkAccessTeamSchema.cs</c> l. 11).</summary>
    private static bool AllowsAccessTeams(OwnershipTypes? ownership) => AccessTeamSchema.AllowsAccessTeams((TableOwnership?)(int?)ownership);

    // ---- ChangeTrackingSettingsUpgrade ---------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>ChangeTrackingSettingsUpgrade.EnsureAsync</c> l. 40–53: for each table, already tracked (l. 48), can be tracked
    /// (<c>ChangeTrackingSchema.CanBeEnabled</c>, l. 49) or not.
    /// </summary>
    internal static List<(string Table, string? Column, string Reason)> ChangeTracking(IMetadataStore store)
    {
        var selection = new List<(string, string?, string)>();
        foreach (var entity in store.GetAllEntities())
            selection.Add((entity.LogicalName, null,
                entity.ChangeTrackingEnabled == true ? "on" : SdkChangeTrackingSchema.CanBeEnabled(entity) ? "allowed" : "not allowed"));
        return selection;
    }

    // ---- DuplicateDetectionSettingsUpgrade -----------------------------------------------------------------------------------------

    /// <summary>
    /// <c>DuplicateDetectionSettingsUpgrade.EnsureAsync</c> l. 38–50: for each table, already on (l. 45), allowed
    /// (<c>DuplicateDetectionSchema.CanBeEnabled</c>, l. 46) or not.
    /// </summary>
    internal static List<(string Table, string? Column, string Reason)> DuplicateDetection(IMetadataStore store)
    {
        var selection = new List<(string, string?, string)>();
        foreach (var entity in store.GetAllEntities())
            selection.Add((entity.LogicalName, null,
                entity.IsDuplicateDetectionEnabled?.Value == true ? "on" : SdkDuplicateDetectionSchema.CanBeEnabled(entity) ? "allowed" : "not allowed"));
        return selection;
    }

    // ---- the (On, Allowed) tuple of the three upgrades that read it, for the twin comparison ---------------------------------------------

    /// <summary>For each table: on (as <c>AccessTeamSettingsUpgrade.Candidates</c> has it), and allowed (<c>AllowsAccessTeams(ownership) &amp;&amp; IsIntersect != true</c>, l. 47).</summary>
    internal static List<(string Table, bool On, bool Allowed)> AccessTeamsState(IMetadataStore store) =>
        [.. store.GetAllEntities().Select(e => (e.LogicalName, e.AutoCreateAccessTeams == true, AllowsAccessTeams(e.OwnershipType) && e.IsIntersect != true))];

    /// <summary>For each table: on, and allowed (<c>!on &amp;&amp; ChangeTrackingSchema.CanBeEnabled</c>, l. 49).</summary>
    internal static List<(string Table, bool On, bool Allowed)> ChangeTrackingState(IMetadataStore store) =>
        [.. store.GetAllEntities().Select(e => (e.LogicalName, e.ChangeTrackingEnabled == true, e.ChangeTrackingEnabled != true && SdkChangeTrackingSchema.CanBeEnabled(e)))];

    /// <summary>For each table: on, and allowed (<c>!on &amp;&amp; DuplicateDetectionSchema.CanBeEnabled</c>, l. 46).</summary>
    internal static List<(string Table, bool On, bool Allowed)> DuplicateDetectionState(IMetadataStore store) =>
        [.. store.GetAllEntities().Select(e => (e.LogicalName, e.IsDuplicateDetectionEnabled?.Value == true, e.IsDuplicateDetectionEnabled?.Value != true && SdkDuplicateDetectionSchema.CanBeEnabled(e)))];

    // ---- CurrencyColumnsUpgrade ----------------------------------------------------------------------------------------------------

    /// <summary>The tables <c>CurrencyColumnsUpgrade.EnsureAsync</c> upgrades (l. 39–43), verbatim.</summary>
    internal static List<string> CurrencyTables(IMetadataStore store) =>
        store.GetAllEntities()
            .Where(e => e.IsIntersect != true && SdkCurrencySchema.MoneyAttributes(e).Count > 0 && NeedsUpgrade(store, e))
            .Select(e => e.LogicalName)
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// For each table, why <c>CurrencyColumnsUpgrade.EnsureAsync</c> (l. 39–43) takes it or not: an intersect table, no money
    /// column, up to date, or to upgrade.
    /// </summary>
    internal static List<(string Table, string? Column, string Reason)> Currency(IMetadataStore store)
    {
        var selection = new List<(string, string?, string)>();
        foreach (var e in store.GetAllEntities())
            selection.Add((e.LogicalName, null,
                e.IsIntersect == true ? "intersect"
                : SdkCurrencySchema.MoneyAttributes(e).Count == 0 ? "no money column"
                : NeedsUpgrade(store, e) ? "to upgrade" : "up to date"));
        return selection;
    }

    /// <summary>
    /// <c>CurrencyColumnsUpgrade.NeedsUpgrade</c> (l. 80–84), verbatim but for the body of the SDK twin
    /// <c>SystemAttributes.SetBaseMoneyMetadata(MoneyAttributeMetadata)</c> (<see cref="SetBaseMoneyMetadata"/>).
    /// </summary>
    internal static bool NeedsUpgrade(IMetadataStore store, EntityMetadata entity) =>
        !SdkCurrencySchema.HasCurrencyColumns(entity)
        || store.GetRelationship(CurrencySchema.RelationshipName(entity.LogicalName)) is null
        || (entity.Attributes ?? []).OfType<MoneyAttributeMetadata>()
            .Any(m => m.IsBaseCurrency == true && SetBaseMoneyMetadata(MetadataSerializer.Clone(m)));

    /// <summary>The body of the SDK twin <c>SystemAttributes.SetBaseMoneyMetadata(MoneyAttributeMetadata)</c> (<c>Sdk/SdkSystemAttributes.cs</c> l. 51–63).</summary>
    private static bool SetBaseMoneyMetadata(MoneyAttributeMetadata baseMoney)
    {
        ArgumentNullException.ThrowIfNull(baseMoney);
        var changed = baseMoney.Precision != CurrencySchema.BaseMoneyPrecision
                      || baseMoney.PrecisionSource != CurrencySchema.BaseMoneyPrecisionSource
                      || baseMoney.MinValue != (double)CurrencySchema.MinBaseMoney
                      || baseMoney.MaxValue != (double)CurrencySchema.MaxBaseMoney;
        baseMoney.Precision = CurrencySchema.BaseMoneyPrecision;
        baseMoney.PrecisionSource = CurrencySchema.BaseMoneyPrecisionSource;
        baseMoney.MinValue = (double)CurrencySchema.MinBaseMoney;
        baseMoney.MaxValue = (double)CurrencySchema.MaxBaseMoney;
        return changed;
    }

    /// <summary>The value of the internal <c>MetadataStore.LegacyCurrencyNavigation</c> (<c>RelationshipStore.cs</c> l. 303).</summary>
    private const string LegacyCurrencyNavigation = "TransactionCurrencyId";

    /// <summary>
    /// The one-to-many relationships whose navigation property makes <c>CurrencyColumnsUpgrade.EnsureAsync</c> rename (l. 49–50):
    /// on <c>transactioncurrency</c>, with the legacy navigation property.
    /// </summary>
    internal static List<string> LegacyCurrencyNavigations(IMetadataStore store) =>
        store.GetOneToManyRelationships().Where(r => r.ReferencedEntity == CurrencySchema.Table
                                                     && r.ReferencingEntityNavigationPropertyName == LegacyCurrencyNavigation)
            .Select(r => r.SchemaName).ToList();

    // ---- ActivitySettingsUpgrade ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>ActivitySettingsUpgrade.EnsureAsync</c> l. 45–77: for each table, what the SDK definition answers: its activities and notes
    /// (l. 63), the type mask the export writes (l. 54), and the refusal of each setting (l. 71, the SDK twin
    /// <c>MetadataStore.ActivitySettingRefusal(EntityMetadata, bool, bool)</c>, <c>Sdk/SdkMetadataStore.cs</c> l. 26–30, by its body).
    /// </summary>
    internal static List<(string Table, string? Column, string Reason)> Activities(IMetadataStore store)
    {
        var concrete = (MetadataStore)store;
        var selection = new List<(string, string?, string)>();
        foreach (var entity in store.GetAllEntities())
        {
            var mask = entity.IsActivity == true ? entity.ActivityTypeMask?.ToString(CultureInfo.InvariantCulture) : null;
            selection.Add((entity.LogicalName, null,
                $"activities {Flag(entity.HasActivities == true)}, notes {Flag(entity.HasNotes == true)}, type mask {mask ?? "none"}, " +
                $"activities refused: {ActivitySettingRefusal(concrete, entity, true, false) ?? "no"}, " +
                $"notes refused: {ActivitySettingRefusal(concrete, entity, false, true) ?? "no"}"));
        }
        return selection;
    }

    /// <summary>The body of the SDK twin: the model rule on the model of the SDK view.</summary>
    private static string? ActivitySettingRefusal(MetadataStore store, EntityMetadata entity, bool activities, bool notes)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return store.ActivitySettingRefusal(entity.ToModel(), activities, notes);
    }

    // ---- QueueSettingsUpgrade ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>QueueSettingsUpgrade.EnsureAsync</c> l. 47–74: for each table, what the SDK definition answers: on (l. 49), a value or
    /// none (l. 60, 71), an activity table (l. 71), and the refusal (l. 64 and 71, the SDK twin
    /// <c>MetadataStore.QueueSettingRefusal(EntityMetadata)</c>, <c>Sdk/SdkMetadataStore.cs</c> l. 33–37, by its body).
    /// </summary>
    internal static List<(string Table, string? Column, string Reason)> Queues(IMetadataStore store)
    {
        var concrete = (MetadataStore)store;
        var selection = new List<(string, string?, string)>();
        foreach (var entity in store.GetAllEntities())
            selection.Add((entity.LogicalName, null,
                $"on {Flag(entity.IsValidForQueue?.Value == true)}, value {(entity.IsValidForQueue is null ? "none" : "set")}, " +
                $"activity table {Flag(SdkActivitySchema.IsActivityTable(entity))}, refused: {QueueSettingRefusal(concrete, entity) ?? "no"}"));
        return selection;
    }

    /// <summary>The body of the SDK twin: the model rule on the model of the SDK view.</summary>
    private static string? QueueSettingRefusal(MetadataStore store, EntityMetadata entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return store.QueueSettingRefusal(entity.ToModel());
    }

    /// <summary>
    /// What <c>QueueSettingsUpgrade.BackfillDefaultQueuesAsync</c> reads of the metadata (l. 103–105, 145, 157–159): whether the
    /// organization has <c>queue</c>, the type codes of <c>systemuser</c> and <c>team</c>, the primary id of <c>queue</c>, and the
    /// membership table with its primary id.
    /// </summary>
    internal static string QueueBackfill(IMetadataStore store)
    {
        if (store.GetEntity(QueueSchema.Queue) is not { } queue) return "no queue table";
        var userType = store.GetEntity("systemuser")?.ObjectTypeCode ?? 8;
        var teamType = store.GetEntity("team")?.ObjectTypeCode ?? 9;
        var membership = store.GetEntity(QueueSchema.QueueMembership);
        return string.Create(CultureInfo.InvariantCulture,
            $"queue {SdkSystemAttributes.PrimaryIdName(queue)}, user type {userType}, team type {teamType}, membership {(membership is null ? "none" : membership.LogicalName + " " + SdkSystemAttributes.PrimaryIdName(membership))}");
    }

    // ---- the pairs of store members ------------------------------------------------------------------------------------------------

    /// <summary>
    /// The differences between each SDK view the upgrades read and the model member it is built from (S.2g2a, Decision 3): the ids
    /// and order of <c>GetAllEntities</c> and <c>GetAllTables</c>, of <c>GetOneToManyRelationships</c> and
    /// <c>GetOneToManyDefinitions</c>; <c>GetEntity</c> and <c>GetTable</c>, <c>GetRelationship</c> and
    /// <c>GetRelationshipDefinition</c> for each name; and each table, column or relationship whose name the model leaves null.
    /// Empty when they agree.
    /// </summary>
    internal static List<string> ViewDifferences(IMetadataStore store)
    {
        var differences = new List<string>();
        var views = store.GetAllEntities();
        var tables = store.GetAllTables();
        if (!views.Select(e => (e.MetadataId, (string?)e.LogicalName)).SequenceEqual(tables.Select(t => (t.MetadataId, t.LogicalName))))
            differences.Add("GetAllEntities and GetAllTables differ");
        foreach (var table in tables)
        {
            if (table.LogicalName is null)
            {
                differences.Add($"table {table.MetadataId} has no logical name");
                continue;
            }
            if (store.GetEntity(table.LogicalName)?.MetadataId != store.GetTable(table.LogicalName)?.MetadataId)
                differences.Add($"GetEntity and GetTable differ for '{table.LogicalName}'");
            foreach (var column in table.Attributes ?? [])
                if (column.LogicalName is null) differences.Add($"a column of '{table.LogicalName}' has no logical name");
            var viewColumns = views.First(e => e.LogicalName == table.LogicalName).Attributes ?? [];
            if (!viewColumns.Select(a => (a.MetadataId, (string?)a.LogicalName)).SequenceEqual((table.Attributes ?? []).Select(c => (c.MetadataId, c.LogicalName))))
                differences.Add($"the columns of '{table.LogicalName}' differ");
        }
        var viewRelationships = store.GetOneToManyRelationships();
        var relationships = store.GetOneToManyDefinitions();
        if (!viewRelationships.Select(r => (r.MetadataId, (string?)r.SchemaName)).SequenceEqual(relationships.Select(r => (r.MetadataId, r.SchemaName))))
            differences.Add("GetOneToManyRelationships and GetOneToManyDefinitions differ");
        foreach (var relationship in relationships)
        {
            if (relationship.SchemaName is null)
            {
                differences.Add($"relationship {relationship.MetadataId} has no schema name");
                continue;
            }
            if (store.GetRelationship(relationship.SchemaName)?.MetadataId != store.GetRelationshipDefinition(relationship.SchemaName)?.MetadataId)
                differences.Add($"GetRelationship and GetRelationshipDefinition differ for '{relationship.SchemaName}'");
        }
        foreach (var table in tables.Where(t => t.LogicalName is not null))
        {
            var name = CurrencySchema.RelationshipName(table.LogicalName!);
            if (store.GetRelationship(name)?.MetadataId != store.GetRelationshipDefinition(name)?.MetadataId)
                differences.Add($"GetRelationship and GetRelationshipDefinition differ for '{name}'");
        }
        return differences;
    }
}
