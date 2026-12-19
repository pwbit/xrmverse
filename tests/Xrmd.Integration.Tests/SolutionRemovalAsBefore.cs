using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Metadata;
using Xrmd.Metadata.Computed;
using Xrmd.Metadata.Sdk;
using Xrmd.Solution;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2g1: frozen copies of the SDK forms of the solution removal as they were before it moved onto the model (S.2g1, Decision 4):
/// the bodies of today's members, verbatim, each citing the member it copies. The twin tests compare them with the model forms on the
/// seeded metadata and on the probe's solutions; nothing else calls them.
/// </summary>
internal static class SolutionRemovalAsBefore
{
    /// <summary>A copy of <c>Xrmd.Core.Solutions.ComponentIndex</c> (src/Xrmd.Core/Solutions/ComponentRemover.cs): the published metadata, as SDK views, by <c>MetadataId</c>.</summary>
    internal sealed class Index
    {
        /// <summary>Copy of <c>ComponentIndex(IMetadataStore)</c>.</summary>
        public Index(IMetadataStore store)
        {
            ArgumentNullException.ThrowIfNull(store);
            foreach (var e in store.GetAllEntities())
            {
                EntitiesByName[e.LogicalName] = e;
                if (e.MetadataId is { } entityId) Entities[entityId] = e;
                foreach (var a in e.Attributes ?? [])
                    if (a.MetadataId is { } id) Attributes[id] = (e, a);
            }
            foreach (var r in store.GetOneToManyRelationships())
                if (r.MetadataId is { } id) OneToMany[id] = r;
            foreach (var r in store.GetManyToManyRelationships())
                if (r.MetadataId is { } id) ManyToMany[id] = r;
            foreach (var o in store.GetAllOptionSets())
                if (o.MetadataId is { } id) OptionSets[id] = o;
        }

        public Dictionary<Guid, EntityMetadata> Entities { get; } = [];

        public Dictionary<string, EntityMetadata> EntitiesByName { get; } = new(StringComparer.Ordinal);

        public Dictionary<Guid, (EntityMetadata Entity, AttributeMetadata Attribute)> Attributes { get; } = [];

        public Dictionary<Guid, OneToManyRelationshipMetadata> OneToMany { get; } = [];

        public Dictionary<Guid, ManyToManyRelationshipMetadata> ManyToMany { get; } = [];

        public Dictionary<Guid, OptionSetMetadataBase> OptionSets { get; } = [];

        /// <summary>Copy of <c>ComponentIndex.TableId(string?)</c>.</summary>
        public Guid? TableId(string? logicalName) => logicalName is not null ? EntitiesByName.GetValueOrDefault(logicalName)?.MetadataId : null;
    }

    /// <summary>Copy of <c>ComponentRemover.StoredBy(AttributeMetadata)</c> (src/Xrmd.Core/Solutions/ComponentRemover.cs).</summary>
    public static string? StoredBy(AttributeMetadata a)
    {
        ArgumentNullException.ThrowIfNull(a);
        if (SdkRollupColumns.IsCompanion(a)) return a.AttributeOf;
        return !SdkTypeMapping.IsStoredByOtherAttribute(a) ? null
            : a.AttributeOf ?? (a.LogicalName.EndsWith(TypeMapping.BaseColumnSuffix, StringComparison.Ordinal)
                ? a.LogicalName[..^TypeMapping.BaseColumnSuffix.Length]
                : null);
    }

    /// <summary>
    /// Copy of <c>ComponentRemover.OwnerDeleted(EntityMetadata, AttributeMetadata, Func&lt;Guid, bool&gt;, HashSet&lt;(string, string)&gt;)</c>
    /// (src/Xrmd.Core/Solutions/ComponentRemover.cs).
    /// </summary>
    public static bool OwnerDeleted(EntityMetadata e, AttributeMetadata a, Func<Guid, bool> ownerDeleted,
        HashSet<(string Entity, string Attribute)> deletedLookups)
    {
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(ownerDeleted);
        ArgumentNullException.ThrowIfNull(deletedLookups);
        if (StoredBy(a) is not { } owner) return false;
        if (deletedLookups.Contains((e.LogicalName, owner))) return true;
        var ownerAttribute = (e.Attributes ?? []).FirstOrDefault(x => x.LogicalName == owner);
        return ownerAttribute?.MetadataId is { } ownerId && ownerDeleted(ownerId) && !SdkMetadataStore.IsSystemAttribute(e, ownerAttribute);
    }

    /// <summary>
    /// Copy of <c>ComponentRemover.DeletionOrder(IReadOnlySet&lt;string&gt;, IReadOnlySet&lt;(string, string)&gt;)</c>
    /// (src/Xrmd.Core/Solutions/ComponentRemover.cs), its <c>store</c> given.
    /// </summary>
    public static List<string> DeletionOrder(IMetadataStore store, IReadOnlySet<string> tables, IReadOnlySet<(string Entity, string Attribute)> deletedLookups)
    {
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(deletedLookups);
        var remaining = tables.Order(StringComparer.Ordinal).ToList();
        var order = new List<string>();
        bool Referenced(string table) => remaining.Any(other => other != table
            && (store.GetEntity(other)?.Attributes ?? []).OfType<LookupAttributeMetadata>()
                .Any(l => !deletedLookups.Contains((other, l.LogicalName)) && (l.Targets ?? []).Contains(table, StringComparer.Ordinal)));
        while (remaining.Count > 0)
        {
            var next = remaining.FirstOrDefault(t => !Referenced(t)) ?? remaining[0];
            remaining.Remove(next);
            order.Add(next);
        }
        return order;
    }

    /// <summary>
    /// The candidate list of <c>ComponentRemover.ComputedFirst(ComponentIndex, IEnumerable&lt;Guid&gt;, IReadOnlySet&lt;string&gt;)</c>
    /// (src/Xrmd.Core/Solutions/ComponentRemover.cs), copied up to the point where the order of <c>ComputedOrder.Order</c> is applied.
    /// </summary>
    public static List<(Guid Id, bool Listed, string Entity, string Attribute)> ComputedCandidates(Index meta, IEnumerable<Guid> columns,
        IReadOnlySet<string> deletedTables)
    {
        ArgumentNullException.ThrowIfNull(meta);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(deletedTables);
        var candidates = new List<(Guid Id, bool Listed, string Entity, string Attribute)>();
        foreach (var id in columns)
            if (meta.Attributes.TryGetValue(id, out var found) && SdkComputedOrder.IsComputed(found.Attribute)
                && !SdkMetadataStore.IsSystemAttribute(found.Entity, found.Attribute) && candidates.All(c => c.Id != id))
                candidates.Add((id, true, found.Entity.LogicalName, found.Attribute.LogicalName));
        foreach (var table in deletedTables.Order(StringComparer.Ordinal))
            foreach (var a in (meta.EntitiesByName[table].Attributes ?? []).Where(SdkComputedOrder.IsComputed).OrderBy(a => a.MetadataId))
                if (a.MetadataId is { } id && candidates.All(c => c.Id != id))
                    candidates.Add((id, false, table, a.LogicalName));
        return candidates;
    }

    /// <summary>Copy of <c>DataLossGuard.PhysicalColumns(EntityMetadata, AttributeMetadata)</c> (private; src/Xrmd.Core/Solutions/DataLossGuard.cs).</summary>
    public static List<string> PhysicalColumns(EntityMetadata e, AttributeMetadata a)
    {
        var names = SdkTypeMapping.ToColumns(a).Select(c => c.Name).ToList();
        foreach (var companion in (e.Attributes ?? []).Where(c => c.LogicalName != a.LogicalName
                     && (c.AttributeOf == a.LogicalName || StoredBy(c) == a.LogicalName)))
            names.AddRange(SdkTypeMapping.ToColumns(companion).Select(c => c.Name));
        return names.Where(n => n != "versionnumber").Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Copy of <c>ComponentRemover.MetadataRequest(ComponentIndex, int, Guid)</c> (private; src/Xrmd.Core/Solutions/ComponentRemover.cs).</summary>
    public static OrganizationRequest MetadataRequest(Index meta, int type, Guid id) => type switch
    {
        ComponentType.Entity when meta.Entities.TryGetValue(id, out var e) => new DeleteEntityRequest { LogicalName = e.LogicalName },
        ComponentType.Attribute when meta.Attributes.TryGetValue(id, out var a) =>
            new DeleteAttributeRequest { EntityLogicalName = a.Entity.LogicalName, LogicalName = a.Attribute.LogicalName },
        ComponentType.EntityRelationship when meta.OneToMany.TryGetValue(id, out var r) => new DeleteRelationshipRequest { Name = r.SchemaName },
        ComponentType.EntityRelationship when meta.ManyToMany.TryGetValue(id, out var m) => new DeleteRelationshipRequest { Name = m.SchemaName },
        ComponentType.OptionSet when meta.OptionSets.TryGetValue(id, out var o) && o.Name is { } name => new DeleteOptionSetRequest { Name = name },
        _ => throw new InvalidOperationException($"The component {id} of type {type} is not a metadata component xrmverse has."),
    };

    /// <summary>
    /// The request each guard check of the removal builds (<c>SolutionUninstaller.AuthorizeAsync</c>, <c>SolutionCascadeDeleter.PlanAsync</c>;
    /// src/Xrmd.Core/Solutions/SolutionUninstaller.cs, src/Xrmd.Admin/SolutionCascadeDeleter.cs):
    /// <c>new DeleteRequest { Target = new EntityReference(table, id) }</c>.
    /// </summary>
    public static OrganizationRequest DeleteRequestOf(string table, Guid id) => new DeleteRequest { Target = new EntityReference(table, id) };

    /// <summary>Copy of the request of <c>WorkflowSolutionComponents.AddWorkflowAsync</c> (src/Xrmd.Admin/WorkflowSolutionComponents.cs).</summary>
    public static OrganizationRequest AddWorkflowRequest(string solution, Guid id) => new AddSolutionComponentRequest
    {
        ComponentType = 29, ComponentId = id, SolutionUniqueName = solution, AddRequiredComponents = false,
    };
}
