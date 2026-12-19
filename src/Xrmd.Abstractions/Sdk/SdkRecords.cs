using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Model.Security;
using Xrmd.Model.Serialization;

namespace Xrmd.Abstractions.Sdk;

/// <summary>
/// Converters between the Microsoft SDK's record types and our own model (<c>Xrmd.Model.Records</c>). Every conversion
/// copies into new instances; the model and the SDK object never share a mutable collection.
/// <para>
/// Known value types, converted recursively both ways: AccessRights (to AccessMask), PrincipalAccess, RolePrivilege and their exact arrays (see <c>Xrmd.Model.Security</c>), OptionSetValue, OptionSetValueCollection, Money, EntityReference,
/// Entity, EntityCollection, EntityReferenceCollection, AliasedValue, ParameterCollection held as a value (a subclass included, to ParameterBag, S.2e4d2), ColumnSet (with its AttributeExpressions), QueryExpression, QueryByAttribute and FetchExpression (see <see cref="SdkQueries"/>), Relationship, the audit answers (AttributeAuditDetail, RelationshipAuditDetail, ShareAuditDetail, RolePrivilegeAuditDetail and an AuditDetailCollection of those, to their twins in <c>AuditEntries</c>, S.2f2) and exact arrays of Entity, EntityReference, OptionSetValue,
/// Money or object (exact array types only; string[], arrays of other types and subtype arrays pass through). Primitives and anything else (for example BooleanManagedProperty, byte[])
/// pass through unchanged, as the same instance: byte[], string[] and the other pass-through values are shared by reference between the
/// SDK object and the model object, not copied.
/// </para>
/// <para>
/// S.2f5c: a top-level parameter or result value that is a top-level part (<see cref="SdkMessages.IsTopLevelPart"/>: a
/// <c>PagingInfo</c>, or a <c>BusinessEntityChanges</c> the model can carry, <see cref="HasChangesTwin"/>) is converted as a part by
/// <see cref="SdkMessages"/>; these value converters still pass it through.
/// </para>
/// <para>
/// Not carried by the ColumnSet conversion: <c>ExtensionData</c> and the lazy-file members (<c>HasLazyFileAttribute</c>,
/// <c>LazyFileAttributeEntityName</c>, <c>LazyFileAttributeKey</c>, <c>LazyFileAttributeValue</c>,
/// <c>LazyFileAttributeSizeLimit</c>); they are not part of the data contract.
/// </para>
/// </summary>
/// <summary>
/// How a Fill maps the members of what it writes: <see cref="Child"/> for the parts of a record, query or message (always
/// converted), <see cref="Value"/> for attribute, parameter and condition values (only the known value types convert, the rest
/// passes through as itself; <c>current</c> is the SDK value the slot holds before it is refilled). The converters build fresh
/// objects; <see cref="SdkMirror"/> looks up twins.
/// </summary>
internal interface IFillMap
{
    object? Child(object? value);

    object? Value(object? value, object? current);

    /// <summary>False for the converters, which reject null elements of collections; the mirror carries them.</summary>
    bool AllowNullElements { get; }
}

public static class SdkRecords
{
    public static Record ToModel(this Entity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var result = new Record();
        Fill(entity, result, ToModelMap);
        return result;
    }

    public static Entity ToSdk(this Record record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var result = new Entity();
        Fill(record, result, ToSdkMap);
        return result;
    }

    public static RecordReference ToModel(this EntityReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var result = new RecordReference();
        Fill(reference, result, ToModelMap);
        return result;
    }

    public static EntityReference ToSdk(this RecordReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var result = new EntityReference();
        Fill(reference, result, ToSdkMap);
        return result;
    }

    public static RecordCollection ToModel(this EntityCollection collection)
    {
        ArgumentNullException.ThrowIfNull(collection);
        var result = new RecordCollection();
        Fill(collection, result, ToModelMap);
        return result;
    }

    public static EntityCollection ToSdk(this RecordCollection collection)
    {
        ArgumentNullException.ThrowIfNull(collection);
        var result = new EntityCollection();
        Fill(collection, result, ToSdkMap);
        return result;
    }

    public static RecordReferenceCollection ToModel(this EntityReferenceCollection collection)
    {
        ArgumentNullException.ThrowIfNull(collection);
        var result = new RecordReferenceCollection();
        Fill(collection, result, ToModelMap);
        return result;
    }

    public static EntityReferenceCollection ToSdk(this RecordReferenceCollection collection)
    {
        ArgumentNullException.ThrowIfNull(collection);
        var result = new EntityReferenceCollection();
        Fill(collection, result, ToSdkMap);
        return result;
    }

    public static ColumnSelection ToModel(this ColumnSet columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var result = new ColumnSelection();
        Fill(columns, result, ToModelMap);
        return result;
    }

    public static ColumnSet ToSdk(this ColumnSelection columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var result = new ColumnSet();
        Fill(columns, result, ToSdkMap);
        return result;
    }

    public static RelationshipName ToModel(this Relationship relationship)
    {
        ArgumentNullException.ThrowIfNull(relationship);
        return new RelationshipName(relationship.SchemaName, relationship.PrimaryEntityRole is { } role ? (RecordRole)(int)role : null);
    }

    public static Relationship ToSdk(this RelationshipName relationship)
    {
        ArgumentNullException.ThrowIfNull(relationship);
        var result = new Relationship();
        Fill(relationship, result);
        return result;
    }

    /// <summary>
    /// The page of a RetrieveEntityChanges answer that a step left as an SDK <see cref="BusinessEntityChanges"/> with no model twin
    /// (S.2f5c: an item with a null record or reference, a non-default RecordCountLessThanMarv, extension data, a subclass), copied into
    /// a new <see cref="RecordChanges"/> item by item (a null record or reference kept null; a null item, or one of another type, as a
    /// null entry) with the members the Web API's delta writes (<c>DataToken</c>, <c>MoreRecords</c>, <c>PagingCookie</c>,
    /// <c>GlobalMetadataVersion</c>); null for any value that is not an SDK page. The delta's SDK arm, moved here unchanged
    /// (S.2h2a, Decision 6); only an organization on the Microsoft SDK can hold such a page.
    /// </summary>
    /// <exception cref="InvalidOperationException">An SDK page whose <c>Changes</c> is null, which is not read as an empty page (the
    /// delta and its <c>$count</c> fail on it as they did on the SDK page).</exception>
    public static RecordChanges? CopyChanges(object? value)
    {
        if (value is not BusinessEntityChanges sdk) return null;
        var items = sdk.Changes ?? throw new InvalidOperationException("RetrieveEntityChanges returned a page with no Changes.");
        var copy = new RecordChanges
        {
            DataToken = sdk.DataToken,
            MoreRecords = sdk.MoreRecords,
            PagingCookie = sdk.PagingCookie,
            GlobalMetadataVersion = sdk.GlobalMetadataVersion,
        };
        foreach (var item in items)
            copy.Changes.Add(item switch
            {
                NewOrUpdatedItem changed => new ChangedRecord { NewOrUpdatedEntity = changed.NewOrUpdatedEntity?.ToModel() },
                RemovedOrDeletedItem removed => new RemovedRecord { RemovedItem = removed.RemovedItem?.ToModel() },
                // A null item, or an item of another type: a null entry, which the delta GET skips and its $count counts,
                // as they did with the SDK item.
                _ => null!,
            });
        return copy;
    }

    // Fill: write the whole state of the source into an existing target. Containers are cleared and refilled in source
    // order (SDK containers through Refill, which leaves an unchanged one as it is); members that are objects of a known type go through map (a fresh conversion for ToModel/ToSdk, the mirror's
    // twin lookup for SdkMirror). The same code builds a new object, so the mirror and the converters cannot drift apart.

    internal static void Fill(Entity from, Record into, IFillMap map)
    {
        into.LogicalName = from.LogicalName;
        into.Id = from.Id;
        into.RowVersion = from.RowVersion;
        into.State = from.EntityState is { } state ? (RecordState)(int)state : null;
        into.Attributes.Clear();
        foreach (var a in from.Attributes) into.Attributes[a.Key] = map.Value(a.Value, null);
        into.FormattedValues.Clear();
        foreach (var f in from.FormattedValues) into.FormattedValues[f.Key] = f.Value;
        into.KeyAttributes.Clear();
        foreach (var k in from.KeyAttributes) into.KeyAttributes[k.Key] = map.Value(k.Value, null);
        var related = from.RelatedEntities.Select(r => (Key: (RelationshipName)map.Child(NotNull(r.Key, map, "relationship"))!, Value: (RecordCollection)map.Child(NotNull(r.Value, map, "collection"))!)).ToList();
        into.RelatedRecords.Clear();
        foreach (var r in related) into.RelatedRecords[r.Key] = r.Value;
    }

    internal static void Fill(Record from, Entity into, IFillMap map)
    {
        into.LogicalName = from.LogicalName;
        if (into.Id != from.Id) into.Id = from.Id;
        into.RowVersion = from.RowVersion;
        var oldAttributes = Snapshot(into.Attributes);
        var oldKeys = Snapshot(into.KeyAttributes);
        Refill(into.Attributes, [.. from.Attributes.Select(a => Pair(a.Key, map.Value(a.Value, Slot(oldAttributes, a.Key))))]);
        Refill(into.FormattedValues, [.. from.FormattedValues]);
        Refill(into.KeyAttributes, [.. from.KeyAttributes.Select(k => Pair(k.Key, map.Value(k.Value, Slot(oldKeys, k.Key))))]);
        Refill(into.RelatedEntities, [.. from.RelatedRecords.Select(r => KeyValuePair.Create((Relationship)map.Child(NotNull(r.Key, map, "relationship"))!, (EntityCollection)map.Child(NotNull(r.Value, map, "collection"))!))]);
        into.EntityState = from.State is { } state ? (EntityState)(int)state : null;
    }

    internal static void Fill(EntityReference from, RecordReference into, IFillMap map)
    {
        into.LogicalName = from.LogicalName;
        into.Id = from.Id;
        into.Name = from.Name;
        into.RowVersion = from.RowVersion;
        into.KeyAttributes.Clear();
        foreach (var k in from.KeyAttributes) into.KeyAttributes[k.Key] = map.Value(k.Value, null);
    }

    internal static void Fill(RecordReference from, EntityReference into, IFillMap map)
    {
        into.LogicalName = from.LogicalName;
        into.Id = from.Id;
        into.Name = from.Name;
        into.RowVersion = from.RowVersion;
        var oldKeys = Snapshot(into.KeyAttributes);
        Refill(into.KeyAttributes, [.. from.KeyAttributes.Select(k => Pair(k.Key, map.Value(k.Value, Slot(oldKeys, k.Key))))]);
    }

    internal static void Fill(EntityCollection from, RecordCollection into, IFillMap map)
    {
        into.EntityName = from.EntityName;
        into.MoreRecords = from.MoreRecords;
        into.PagingCookie = from.PagingCookie;
        into.TotalRecordCount = from.TotalRecordCount;
        into.TotalRecordCountLimitExceeded = from.TotalRecordCountLimitExceeded;
        into.MinActiveRowVersion = from.MinActiveRowVersion;
        into.RecordCountLessThanMarv = from.RecordCountLessThanMarv;
        into.Records.Clear();
        foreach (var e in from.Entities) into.Records.Add((Record)map.Child(NotNull(e, map, "entity"))!);
    }

    internal static void Fill(RecordCollection from, EntityCollection into, IFillMap map)
    {
        into.EntityName = from.EntityName;
        into.MoreRecords = from.MoreRecords;
        into.PagingCookie = from.PagingCookie;
        into.TotalRecordCount = from.TotalRecordCount;
        into.TotalRecordCountLimitExceeded = from.TotalRecordCountLimitExceeded;
        into.MinActiveRowVersion = from.MinActiveRowVersion;
        into.RecordCountLessThanMarv = from.RecordCountLessThanMarv;
        Refill(into.Entities, [.. from.Records.Select(r => (Entity)map.Child(NotNull(r, map, "record"))!)]);
    }

    internal static void Fill(EntityReferenceCollection from, RecordReferenceCollection into, IFillMap map)
    {
        into.Clear();
        foreach (var r in from) into.Add((RecordReference)map.Child(NotNull(r, map, "reference"))!);
    }

    internal static void Fill(RecordReferenceCollection from, EntityReferenceCollection into, IFillMap map) =>
        Refill(into, [.. from.Select(r => (EntityReference)map.Child(NotNull(r, map, "reference"))!)]);

    internal static void Fill(OptionSetValueCollection from, ChoiceValues into, IFillMap map)
    {
        into.Clear();
        foreach (var o in from) into.Add((ChoiceValue)map.Value(o, null)!);
    }

    internal static void Fill(ChoiceValues from, OptionSetValueCollection into, IFillMap map)
    {
        var old = into.ToArray();
        Refill(into, [.. from.Select((o, i) => (OptionSetValue)map.Value(o, i < old.Length ? old[i] : null)!)]);
    }

    internal static void Fill(ColumnSet from, ColumnSelection into, IFillMap map)
    {
        into.AllColumns = from.AllColumns;
        into.Columns ??= new List<string>();
        into.Columns.Clear();
        foreach (var c in from.Columns) into.Columns.Add(c);
        into.Expressions.Clear();
        foreach (var e in from.AttributeExpressions) into.Expressions.Add((ColumnExpression)map.Child(e)!);
    }

    internal static void Fill(ColumnSelection from, ColumnSet into, IFillMap map)
    {
        into.AllColumns = from.AllColumns;
        Refill(into.Columns, [.. from.Columns ?? []]);
        Refill(into.AttributeExpressions, [.. (from.Expressions ?? []).Select(e => (XrmAttributeExpression)map.Child(e)!)]);
    }

    internal static void Fill(RelationshipName from, Relationship into)
    {
        into.SchemaName = from.SchemaName;
        into.PrimaryEntityRole = from.PrimaryEntityRole is { } role ? (EntityRole)(int)role : null;
    }

    // S.2f2 (Decision 3): the audit answers. A fill writes only the members the twin carries, so an SDK detail keeps its own values for
    // the others (a fresh one its constructor's: empty invalid values and privileges, label language 0; a paired one what it holds).
    // Records and references go through map.Child, the masks by value; the grants of a role privilege entry as today's reader wrote
    // them (AuditPrivilege), never through the PrivilegeGrant value arm.

    internal static void Fill(AttributeAuditEntry from, AttributeAuditDetail into, IFillMap map)
    {
        into.AuditRecord = (Entity?)map.Child(from.AuditRecord);
        into.OldValue = (Entity?)map.Child(from.OldValue);
        into.NewValue = (Entity?)map.Child(from.NewValue);
        Refill(into.DeletedAttributes, [.. from.DeletedAttributes]);
    }

    internal static void Fill(AttributeAuditDetail from, AttributeAuditEntry into, IFillMap map)
    {
        into.AuditRecord = (Record?)map.Child(from.AuditRecord);
        into.OldValue = (Record?)map.Child(from.OldValue);
        into.NewValue = (Record?)map.Child(from.NewValue);
        into.DeletedAttributes.Clear();
        foreach (var d in from.DeletedAttributes) into.DeletedAttributes.Add(d.Key, d.Value);
    }

    internal static void Fill(RelationshipAuditEntry from, RelationshipAuditDetail into, IFillMap map)
    {
        into.AuditRecord = (Entity?)map.Child(from.AuditRecord);
        into.RelationshipName = from.RelationshipName;
        Refill(into.TargetRecords, [.. from.TargetRecords.Select(r => (EntityReference)map.Child(NotNull(r, map, "reference"))!)]);
    }

    internal static void Fill(RelationshipAuditDetail from, RelationshipAuditEntry into, IFillMap map)
    {
        into.AuditRecord = (Record?)map.Child(from.AuditRecord);
        into.RelationshipName = from.RelationshipName;
        var targets = from.TargetRecords.Select(r => (RecordReference)map.Child(NotNull(r, map, "reference"))!).ToList();
        into.TargetRecords.Clear();
        foreach (var t in targets) into.TargetRecords.Add(t);
    }

    internal static void Fill(ShareAuditEntry from, ShareAuditDetail into, IFillMap map)
    {
        into.AuditRecord = (Entity?)map.Child(from.AuditRecord);
        into.Principal = (EntityReference?)map.Child(from.Principal);
        into.OldPrivileges = (AccessRights)(int)from.OldPrivileges;
        into.NewPrivileges = (AccessRights)(int)from.NewPrivileges;
    }

    internal static void Fill(ShareAuditDetail from, ShareAuditEntry into, IFillMap map)
    {
        into.AuditRecord = (Record?)map.Child(from.AuditRecord);
        into.Principal = (RecordReference?)map.Child(from.Principal);
        into.OldPrivileges = (AccessMask)(int)from.OldPrivileges;
        into.NewPrivileges = (AccessMask)(int)from.NewPrivileges;
    }

    internal static void Fill(RolePrivilegeAuditEntry from, RolePrivilegeAuditDetail into, IFillMap map)
    {
        into.AuditRecord = (Entity?)map.Child(from.AuditRecord);
        into.OldRolePrivileges = AuditPrivileges(from.OldRolePrivileges, into.OldRolePrivileges);
        into.NewRolePrivileges = AuditPrivileges(from.NewRolePrivileges, into.NewRolePrivileges);
    }

    internal static void Fill(RolePrivilegeAuditDetail from, RolePrivilegeAuditEntry into, IFillMap map)
    {
        into.AuditRecord = (Record?)map.Child(from.AuditRecord);
        into.OldRolePrivileges = AuditGrants(from.OldRolePrivileges);
        into.NewRolePrivileges = AuditGrants(from.NewRolePrivileges);
    }

    internal static void Fill(AuditEntryCollection from, AuditDetailCollection into, IFillMap map)
    {
        into.MoreRecords = from.MoreRecords;
        into.PagingCookie = from.PagingCookie;
        into.TotalRecordCount = from.TotalRecordCount;
        Refill(into.AuditDetails, [.. from.AuditDetails.Select(d => (AuditDetail)map.Child(NotNull(d, map, "detail"))!)]);
    }

    internal static void Fill(AuditDetailCollection from, AuditEntryCollection into, IFillMap map)
    {
        into.MoreRecords = from.MoreRecords;
        into.PagingCookie = from.PagingCookie;
        into.TotalRecordCount = from.TotalRecordCount;
        var details = from.AuditDetails.Select(d => (AuditEntry)map.Child(NotNull(d, map, "detail"))!).ToList();
        into.AuditDetails.Clear();
        foreach (var d in details) into.AuditDetails.Add(d);
    }

    // S.2f5c (Decision 3): the change page of RetrieveEntityChanges. The page's items are refilled through map.Child (an SDK list that
    // already holds the same items is left as it is); each item's record or reference goes through map.Child, and out, its Type is set
    // to the item's kind. Only a page that holds nothing else is twinned (HasChangesTwin).

    internal static void Fill(BusinessEntityChanges from, RecordChanges into, IFillMap map)
    {
        into.DataToken = from.DataToken;
        into.MoreRecords = from.MoreRecords;
        into.PagingCookie = from.PagingCookie;
        into.GlobalMetadataVersion = from.GlobalMetadataVersion;
        Refill(into.Changes, [.. (from.Changes ?? []).Select(c => (RecordChange)map.Child(NotNull(c, map, "change"))!)]);
    }

    internal static void Fill(RecordChanges from, BusinessEntityChanges into, IFillMap map)
    {
        into.DataToken = from.DataToken;
        into.MoreRecords = from.MoreRecords;
        into.PagingCookie = from.PagingCookie;
        into.GlobalMetadataVersion = from.GlobalMetadataVersion;
        var items = from.Changes.Select(c => (IChangedItem)map.Child(NotNull(c, map, "change"))!).ToList();
        Refill(into.Changes ??= new BusinessEntityChangesCollection(), items);
    }

    internal static void Fill(NewOrUpdatedItem from, ChangedRecord into, IFillMap map) =>
        into.NewOrUpdatedEntity = (Record?)map.Child(from.NewOrUpdatedEntity);

    internal static void Fill(ChangedRecord from, NewOrUpdatedItem into, IFillMap map)
    {
        into.Type = ChangeType.NewOrUpdated;
        into.NewOrUpdatedEntity = (Entity?)map.Child(from.NewOrUpdatedEntity);
    }

    internal static void Fill(RemovedOrDeletedItem from, RemovedRecord into, IFillMap map) =>
        into.RemovedItem = (RecordReference?)map.Child(from.RemovedItem);

    internal static void Fill(RemovedRecord from, RemovedOrDeletedItem into, IFillMap map)
    {
        into.Type = ChangeType.RemoveOrDeleted;
        into.RemovedItem = (EntityReference?)map.Child(from.RemovedItem);
    }

    /// <summary>
    /// True when an SDK change page has a model twin (S.2f5c, Decision 3): it is exactly a <c>BusinessEntityChanges</c> with no
    /// extension data and a <c>RecordCountLessThanMarv</c> of 0 (members <see cref="RecordChanges"/> does not hold), its <c>Changes</c>
    /// is not null and every item is exactly a <c>NewOrUpdatedItem</c> whose <c>Type</c> is <c>NewOrUpdated</c> and whose record is not
    /// null, or exactly a <c>RemovedOrDeletedItem</c> whose <c>Type</c> is <c>RemoveOrDeleted</c> and whose reference is not null, with no
    /// extension data. Any other page (a null <c>Changes</c>, a null item, an item of another kind, a subclass, a mismatched
    /// <c>Type</c>, a non-default <c>RecordCountLessThanMarv</c>, extension data) is its own twin, as every page was before S.2f5c, so
    /// nothing the model cannot carry is lost, by the mirror or by the converter copies.
    /// </summary>
    // Re-checked at every crossing on purpose: an SDK page can change between crossings (an item appended, a record set to null).
    internal static bool HasChangesTwin(BusinessEntityChanges changes) =>
        changes.GetType() == typeof(BusinessEntityChanges) && changes.ExtensionData is null && changes.RecordCountLessThanMarv == 0
        && changes.Changes is { } items && items.All(item => HasChangeItemTwin(item));

    /// <summary>The per-item condition of <see cref="HasChangesTwin"/>: an item the model carries whole as a <see cref="ChangedRecord"/> or a <see cref="RemovedRecord"/>.</summary>
    internal static bool HasChangeItemTwin(object? item) => item switch
    {
        NewOrUpdatedItem n => n.GetType() == typeof(NewOrUpdatedItem) && n.ExtensionData is null && n.Type == ChangeType.NewOrUpdated
                              && n.NewOrUpdatedEntity is not null,
        RemovedOrDeletedItem r => r.GetType() == typeof(RemovedOrDeletedItem) && r.ExtensionData is null && r.Type == ChangeType.RemoveOrDeleted
                                  && r.RemovedItem is not null,
        _ => false,
    };

    /// <summary>
    /// True when an SDK audit answer has a model twin: an attribute, share or role privilege detail always; a relationship detail
    /// without a null target; a detail collection whose every detail is one of those (a subclass included, none null). Any other
    /// (the base detail, another kind, a null element) is its own twin, as every audit answer was before S.2f2, so reading one in
    /// never fails where it passed through before.
    /// </summary>
    // Re-checked at every crossing on purpose: an SDK answer can change between crossings (a target set to null, a detail added).
    internal static bool HasAuditTwin(object detail) => detail switch
    {
        AttributeAuditDetail or ShareAuditDetail or RolePrivilegeAuditDetail => true,
        RelationshipAuditDetail r => r.TargetRecords.All(t => t is not null),
        AuditDetailCollection c => c.AuditDetails.All(d => d is not null && HasAuditTwin(d)),
        _ => false,
    };

    /// <summary>
    /// The grants written into a role privilege detail. When <paramref name="current"/> (what the detail holds: a paired one keeps
    /// what it holds) has as many elements as <paramref name="grants"/>, it is kept and its elements are written in place (depth, id,
    /// business unit, and the name only when the grant carries one), so their record filter members and a null name stay. Otherwise
    /// (a fresh detail, a null array, another length) a new array of the grants as today's reader wrote them (see
    /// <see cref="AuditPrivilege"/>). A null grant gives a null element.
    /// </summary>
    private static RolePrivilege[]? AuditPrivileges(PrivilegeGrant[]? grants, RolePrivilege[]? current)
    {
        if (grants is null) return null;
        if (current is null || current.Length != grants.Length)
            return Array.ConvertAll(grants, g => g is null ? null! : AuditPrivilege(g));
        for (var i = 0; i < grants.Length; i++)
        {
            var g = grants[i];
            if (g is null) current[i] = null!;
            else if (current[i] is null) current[i] = AuditPrivilege(g);
            else
            {
                var p = current[i];
                p.Depth = (PrivilegeDepth)(int)g.Depth;
                p.PrivilegeId = g.PrivilegeId;
                p.BusinessUnitId = g.BusinessUnitId;
                if (g.PrivilegeName is not null) p.PrivilegeName = g.PrivilegeName;
            }
        }
        return current;
    }

    /// <summary>
    /// A grant of a role privilege entry as today's reader wrote it: the SDK constructor (depth, id, business unit), which gives
    /// <c>PrivilegeName</c> and <c>RecordFilterUniqueName</c> as empty strings and takes a depth the SDK does not define as it is; the
    /// name is set only when the grant carries one. The <see cref="PrivilegeGrant"/> value arm would write a null name.
    /// </summary>
    private static RolePrivilege AuditPrivilege(PrivilegeGrant g)
    {
        var privilege = new RolePrivilege((int)g.Depth, g.PrivilegeId, g.BusinessUnitId);
        if (g.PrivilegeName is not null) privilege.PrivilegeName = g.PrivilegeName;
        return privilege;
    }

    /// <summary>The grants of an SDK role privilege detail, the depth cast by value, unchecked (a stored depth 9 reads back as it is).</summary>
    private static PrivilegeGrant[]? AuditGrants(RolePrivilege[]? privileges) =>
        privileges is null ? null : Array.ConvertAll(privileges, p => p is null
            ? null!
            : new PrivilegeGrant(p.PrivilegeId, p.PrivilegeName, p.BusinessUnitId, (PrivilegeScope)(int)p.Depth));

    internal static readonly IFillMap ToModelMap = new ConverterMap(true);

    internal static readonly IFillMap ToSdkMap = new ConverterMap(false);

    private sealed class ConverterMap(bool toModel) : IFillMap
    {
        public object? Child(object? value) => toModel ? ToModelAny(value) : ToSdkAny(value);

        public object? Value(object? value, object? current) => toModel ? ValueToModel(value) : ValueToSdk(value);

        public bool AllowNullElements => false;
    }

    private static T NotNull<T>(T? element, IFillMap map, string parameterName) where T : class
    {
        if (element is null && !map.AllowNullElements) throw new ArgumentNullException(parameterName);
        return element!;
    }

    private static KeyValuePair<string, object?> Pair(string key, object? value) => KeyValuePair.Create(key, value);

    /// <summary>
    /// Writes <paramref name="values"/> into a keyed SDK container: when it holds exactly these keys in this order only the values are
    /// set, which keeps valid an enumeration a plug-in has open on it (across a call of its organization service, around which its
    /// view is read back and written again); otherwise the keys missing from <paramref name="values"/> are removed and the rest set in
    /// source order, so a key the container still holds keeps its position and a new key takes the slot a removed one freed, as a direct
    /// write on the SDK object (remove a column, set another) placed it. When none of its keys is kept it is cleared, and the values
    /// go in in source order.
    /// </summary>
    internal static void Refill<TKey, TValue>(DataCollection<TKey, TValue> into, IReadOnlyList<KeyValuePair<TKey, TValue>> values)
    {
        if (!SameKeys(into, values))
        {
            var keep = new HashSet<TKey>(values.Count);
            foreach (var p in values) keep.Add(p.Key);
            List<TKey>? gone = null;
            foreach (var p in into)
                if (!keep.Contains(p.Key)) (gone ??= []).Add(p.Key);
            if (gone is not null && gone.Count == into.Count) into.Clear();
            else if (gone is not null)
                foreach (var key in gone) into.Remove(key);
        }
        foreach (var p in values) into[p.Key] = p.Value;
    }

    /// <summary>
    /// Writes <paramref name="values"/> into an SDK list: left untouched when it already holds the same items (the same instances; equal
    /// values for strings and value types) in the same order, so an open enumeration stays valid; otherwise cleared and refilled.
    /// </summary>
    internal static void Refill<T>(ICollection<T> into, IReadOnlyList<T> values)
    {
        if (SameItems(into, values)) return;
        into.Clear();
        foreach (var v in values) into.Add(v);
    }

    private static bool SameKeys<TKey, TValue>(DataCollection<TKey, TValue> into, IReadOnlyList<KeyValuePair<TKey, TValue>> values)
    {
        if (into.Count != values.Count) return false;
        var i = 0;
        foreach (var p in into)
            if (!EqualityComparer<TKey>.Default.Equals(p.Key, values[i++].Key)) return false;
        return true;
    }

    private static bool SameItems<T>(ICollection<T> into, IReadOnlyList<T> values)
    {
        if (into.Count != values.Count) return false;
        var i = 0;
        foreach (var item in into)
        {
            object? current = item, next = values[i++];
            if (!ReferenceEquals(current, next) && !(current is string or ValueType && Equals(current, next))) return false;
        }
        return true;
    }

    /// <summary>A copy of a container's content taken before it is cleared and refilled; null while it is empty.</summary>
    internal static Dictionary<string, object?>? Snapshot(IEnumerable<KeyValuePair<string, object?>> source)
    {
        Dictionary<string, object?>? result = null;
        foreach (var p in source) (result ??= new Dictionary<string, object?>(StringComparer.Ordinal))[p.Key] = p.Value;
        return result;
    }

    internal static object? Slot(Dictionary<string, object?>? snapshot, string key) => snapshot is not null && snapshot.TryGetValue(key, out var v) ? v : null;

    /// <summary>A fresh conversion of any known SDK object to its model form (value types and query parts included).</summary>
    internal static object? ToModelAny(object? value) => value switch
    {
        FilterExpression f => f.ToModel(),
        ConditionExpression c => c.ToModel(),
        LinkEntity l => l.ToModel(),
        OrderExpression o => o.ToModel(),
        PagingInfo p => p.ToModel(),
        XrmAttributeExpression e => e.ToModel(),
        BusinessEntityChanges c when HasChangesTwin(c) => Converted(c, new RecordChanges(), Fill, ToModelMap),
        NewOrUpdatedItem i when HasChangeItemTwin(i) => Converted(i, new ChangedRecord(), Fill, ToModelMap),
        RemovedOrDeletedItem i when HasChangeItemTwin(i) => Converted(i, new RemovedRecord(), Fill, ToModelMap),
        _ => ValueToModel(value),
    };

    /// <summary>A fresh conversion of any known model object to its SDK form (value types and query parts included).</summary>
    internal static object? ToSdkAny(object? value) => value switch
    {
        QueryFilter f => f.ToSdk(),
        QueryCondition c => c.ToSdk(),
        QueryLink l => l.ToSdk(),
        QueryOrder o => o.ToSdk(),
        QueryPaging p => p.ToSdk(),
        ColumnExpression e => e.ToSdk(),
        RecordChanges c => Converted(c, new BusinessEntityChanges(), Fill, ToSdkMap),
        ChangedRecord i => Converted(i, new NewOrUpdatedItem(), Fill, ToSdkMap),
        RemovedRecord i => Converted(i, new RemovedOrDeletedItem(), Fill, ToSdkMap),
        _ => ValueToSdk(value),
    };

    /// <summary>Converts an SDK attribute or parameter value to its model form; see the class remarks for the known types.</summary>
    public static object? ValueToModel(object? value) => value switch
    {
        null => null,
        OptionSetValue o => new ChoiceValue(o.Value),
        OptionSetValueCollection c => ToChoiceValues(c),
        Money m => new MoneyValue(m.Value),
        EntityReference r => r.ToModel(),
        Entity e => e.ToModel(),
        EntityCollection c => c.ToModel(),
        EntityReferenceCollection c => c.ToModel(),
        ColumnSet c => c.ToModel(),
        QueryExpression q => q.ToModel(),
        QueryByAttribute q => q.ToModel(),
        FetchExpression q => q.ToModel(),
        Relationship r => r.ToModel(),
        AliasedValue a => new AliasedColumnValue(a.EntityLogicalName, a.AttributeLogicalName, ValueToModel(a.Value)),
        ParameterCollection b => ToBag(b),
        AccessRights r => (AccessMask)(int)r,
        PrincipalAccess p => PrincipalToModel(p),
        RolePrivilege p => PrivilegeToModel(p),
        PrincipalAccess[] a when a.GetType() == typeof(PrincipalAccess[]) => Array.ConvertAll(a, PrincipalToModel),
        RolePrivilege[] a when a.GetType() == typeof(RolePrivilege[]) => Array.ConvertAll(a, PrivilegeToModel),
        AttributeAuditDetail d => Converted(d, new AttributeAuditEntry(), Fill, ToModelMap),
        RelationshipAuditDetail d when HasAuditTwin(d) => Converted(d, new RelationshipAuditEntry(), Fill, ToModelMap),
        ShareAuditDetail d => Converted(d, new ShareAuditEntry(), Fill, ToModelMap),
        RolePrivilegeAuditDetail d => Converted(d, new RolePrivilegeAuditEntry(), Fill, ToModelMap),
        AuditDetailCollection c when HasAuditTwin(c) => Converted(c, new AuditEntryCollection(), Fill, ToModelMap),
        Entity[] a when a.GetType() == typeof(Entity[]) => Array.ConvertAll(a, e => e.ToModel()),
        EntityReference[] a when a.GetType() == typeof(EntityReference[]) => Array.ConvertAll(a, r => r.ToModel()),
        OptionSetValue[] a when a.GetType() == typeof(OptionSetValue[]) => Array.ConvertAll(a, o => new ChoiceValue(o.Value)),
        Money[] a when a.GetType() == typeof(Money[]) => Array.ConvertAll(a, m => new MoneyValue(m.Value)),
        object[] a when a.GetType() == typeof(object[]) => Array.ConvertAll(a, ValueToModel),
        _ => value,
    };

    /// <summary>Converts a model attribute or parameter value to its SDK form; the inverse of <see cref="ValueToModel"/>.</summary>
    public static object? ValueToSdk(object? value) => value switch
    {
        null => null,
        ChoiceValue o => new OptionSetValue(o.Value),
        ChoiceValues c => ToOptionSetValues(c),
        MoneyValue m => new Money(m.Value),
        RecordReference r => r.ToSdk(),
        Record e => e.ToSdk(),
        RecordCollection c => c.ToSdk(),
        RecordReferenceCollection c => c.ToSdk(),
        ColumnSelection c => c.ToSdk(),
        RecordQuery q => q.ToSdk(),
        AttributeQuery q => q.ToSdk(),
        FetchQuery q => q.ToSdk(),
        RelationshipName r => r.ToSdk(),
        AliasedColumnValue a => new AliasedValue(a.EntityLogicalName, a.AttributeLogicalName, ValueToSdk(a.Value)),
        ParameterBag b => ToCollection(b),
        AccessMask m => (AccessRights)(int)m,
        PrincipalAccessValue p => PrincipalToSdk(p),
        PrivilegeGrant g => PrivilegeToSdk(g),
        PrincipalAccessValue[] a when a.GetType() == typeof(PrincipalAccessValue[]) => Array.ConvertAll(a, PrincipalToSdk),
        PrivilegeGrant[] a when a.GetType() == typeof(PrivilegeGrant[]) => Array.ConvertAll(a, PrivilegeToSdk),
        AttributeAuditEntry e => Converted(e, new AttributeAuditDetail(), Fill, ToSdkMap),
        RelationshipAuditEntry e => Converted(e, new RelationshipAuditDetail(), Fill, ToSdkMap),
        ShareAuditEntry e => Converted(e, new ShareAuditDetail(), Fill, ToSdkMap),
        RolePrivilegeAuditEntry e => Converted(e, new RolePrivilegeAuditDetail(), Fill, ToSdkMap),
        AuditEntryCollection c => Converted(c, new AuditDetailCollection(), Fill, ToSdkMap),
        Record[] a when a.GetType() == typeof(Record[]) => Array.ConvertAll(a, e => e.ToSdk()),
        RecordReference[] a when a.GetType() == typeof(RecordReference[]) => Array.ConvertAll(a, r => r.ToSdk()),
        ChoiceValue[] a when a.GetType() == typeof(ChoiceValue[]) => Array.ConvertAll(a, o => new OptionSetValue(o.Value)),
        MoneyValue[] a when a.GetType() == typeof(MoneyValue[]) => Array.ConvertAll(a, m => new Money(m.Value)),
        object[] a when a.GetType() == typeof(object[]) => Array.ConvertAll(a, ValueToSdk),
        _ => value,
    };

    /// <summary>A fresh conversion of an audit answer: <paramref name="into"/> filled from <paramref name="from"/> with <paramref name="map"/>.</summary>
    private static TTo Converted<TFrom, TTo>(TFrom from, TTo into, Action<TFrom, TTo, IFillMap> fill, IFillMap map)
    {
        fill(from, into, map);
        return into;
    }

    // S.2e4d2 (ruling F1): a parameter collection held as a value (ExecuteCosmosSqlQuery's QueryParameters), its values converted
    // recursively, in order. These converters copy, so a collection that holds itself (directly or through a record) would recurse
    // without end: past the nesting bound of SdkRemoteContext (BagStep per collection, BagLimit in all) a collection is its own twin,
    // as every nested collection was before S.2e4d2.
    private const int BagStep = 4;
    private const int BagLimit = ContextXml.MaxNesting - 8;

    [ThreadStatic]
    private static int _bagDepth;

    private static object ToBag(ParameterCollection source)
    {
        if (_bagDepth + BagStep > BagLimit) return source;
        _bagDepth += BagStep;
        try
        {
            var bag = new ParameterBag();
            foreach (var p in source) bag[p.Key] = ValueToModel(p.Value);
            return bag;
        }
        finally
        {
            _bagDepth -= BagStep;
        }
    }

    private static object ToCollection(ParameterBag source)
    {
        if (_bagDepth + BagStep > BagLimit) return source;
        _bagDepth += BagStep;
        try
        {
            var collection = new ParameterCollection();
            foreach (var p in source) collection[p.Key] = ValueToSdk(p.Value);
            return collection;
        }
        finally
        {
            _bagDepth -= BagStep;
        }
    }

    // Access and privilege values: the rules the security type conversions followed, kept by their test copy since S.2i1 (Decision 5).
    // The access flags are cast by int value; the privilege depth is range-checked.
    private static PrincipalAccessValue PrincipalToModel(PrincipalAccess p) =>
        new(p.Principal?.ToModel()!, (AccessMask)(int)p.AccessMask);

    private static PrincipalAccess PrincipalToSdk(PrincipalAccessValue p) =>
        new() { Principal = p.Principal?.ToSdk(), AccessMask = (AccessRights)(int)p.AccessMask };

    private static PrivilegeGrant PrivilegeToModel(RolePrivilege p)
    {
        var depth = (PrivilegeScope)(int)p.Depth;
        if (!Enum.IsDefined(depth)) throw new ArgumentOutOfRangeException(nameof(p), p.Depth, "Not a defined PrivilegeDepth.");
        return new PrivilegeGrant(p.PrivilegeId, p.PrivilegeName, p.BusinessUnitId, depth);
    }

    private static RolePrivilege PrivilegeToSdk(PrivilegeGrant g)
    {
        if (!Enum.IsDefined(g.Depth)) throw new ArgumentOutOfRangeException(nameof(g), g.Depth, "Not a defined PrivilegeScope.");
        return new RolePrivilege { PrivilegeId = g.PrivilegeId, PrivilegeName = g.PrivilegeName, BusinessUnitId = g.BusinessUnitId, Depth = (PrivilegeDepth)(int)g.Depth };
    }

    private static ChoiceValues ToChoiceValues(OptionSetValueCollection source)
    {
        var result = new ChoiceValues();
        foreach (var o in source) result.Add(new ChoiceValue(o.Value));
        return result;
    }

    private static OptionSetValueCollection ToOptionSetValues(ChoiceValues source)
    {
        var result = new OptionSetValueCollection();
        foreach (var o in source) result.Add(new OptionSetValue(o.Value));
        return result;
    }
}
