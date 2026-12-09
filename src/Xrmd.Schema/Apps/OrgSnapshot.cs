using System.Text.Json.Serialization;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Schema.Apps;

/// <summary>
/// What an organization holds of the things an app definition names (X.15b): plain data read through the Web API, no HTTP here.
/// </summary>
/// <param name="Tables">The tables that exist, by logical name (case-insensitive); a named table that is absent is not a key.</param>
/// <param name="Roles">The security roles of the root business unit.</param>
/// <param name="Solution">The definition's solution when the organization has it; null otherwise.</param>
public sealed record OrgSnapshot(IReadOnlyDictionary<string, OrgTable> Tables, IReadOnlyList<OrgRole> Roles, OrgSolution? Solution);

/// <summary>A table of the organization.</summary>
/// <param name="OwnershipType">As the Web API returns it (<c>UserOwned</c>, <c>OrganizationOwned</c>, ...).</param>
/// <param name="Columns">By logical name (case-insensitive).</param>
/// <param name="OneToMany">The one-to-many relationships whose referenced table is this one.</param>
/// <param name="Views">The public views (querytype 0) with their ids; loaded only for tables the definition names a view of.</param>
public sealed record OrgTable(
    string LogicalName,
    string SchemaName,
    string DisplayName,
    string? CollectionName,
    string? Description,
    string OwnershipType,
    string PrimaryIdAttribute,
    string PrimaryNameAttribute,
    string EntitySetName,
    bool IsActivity,
    IReadOnlyDictionary<string, OrgColumn> Columns,
    IReadOnlyList<OrgRelationship> OneToMany,
    IReadOnlyList<OrgView> Views);

/// <summary>A public view of an organization table: its name and its <c>savedqueryid</c>.</summary>
public sealed record OrgView(string Name, Guid Id);

/// <summary>
/// A column; <paramref name="Type"/> is the server's <c>AttributeType</c>, <paramref name="Targets"/> all lookup targets in server order (empty for
/// non-lookups) and <paramref name="DisplayName"/> its display name (the user label of <c>DisplayName</c>, the language 1033 one when the
/// organization has it), null when it has none: forms of an existing table label the column with it, as the build labels a definition's column.
/// </summary>
public sealed record OrgColumn(string LogicalName, string SchemaName, string Type, IReadOnlyList<string> Targets, string? DisplayName = null)
{
    /// <summary>The single lookup target when there is exactly one, otherwise <c>null</c> (no target, or polymorphic such as Customer).</summary>
    [JsonIgnore]
    public string? Target => Targets.Count == 1 ? Targets[0] : null;
}

/// <summary>A one-to-many relationship.</summary>
public sealed record OrgRelationship(string SchemaName, string ReferencedTable, string ReferencingTable, string ReferencingColumn);

/// <summary>A security role of the root business unit.</summary>
public sealed record OrgRole(Guid Id, string Name);

/// <summary>The solution in the organization; <paramref name="Export"/> is its unpacked unmanaged export, null when managed.</summary>
public sealed record OrgSolution(string UniqueName, bool IsManaged, SourceFiles? Export);
