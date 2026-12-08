using System.Globalization;
using System.Xml.Linq;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Schema.Apps;

/// <summary>
/// An app definition checked against an organization (X.15b): what the writers need besides the definition itself.
/// </summary>
/// <param name="Definition">The definition, with the privileges of existing tables adjusted to the organization's ownership (<c>all</c> drops Assign and Share where the table has none).</param>
/// <param name="ExistingTables">The organization's metadata of every table declared <c>existing: true</c>, by logical name.</param>
/// <param name="SchemaNames">The organization's SchemaName of every table the definition names that the organization has, by logical name (case-insensitive).</param>
/// <param name="OrganizationRoles">The ids of the app's roles that the definition does not define, by role name as written (case-insensitive).</param>
/// <param name="OrganizationViews">The organization views that subgrids show, by (table, view name), both case-insensitive.</param>
public sealed record ResolvedApp(
    AppDefinition Definition,
    IReadOnlyDictionary<string, OrgTable> ExistingTables,
    IReadOnlyDictionary<string, string> SchemaNames,
    IReadOnlyDictionary<string, Guid> OrganizationRoles,
    IReadOnlyDictionary<(string Table, string View), OrgViewUse> OrganizationViews)
{
    /// <summary>
    /// The root component behavior that each existing table already has in this solution (its export's <c>Other/Solution.xml</c>), by logical
    /// name: the build keeps it, so a table the solution holds whole (0) stays whole. A table the solution does not hold yet is absent (2, a shell).
    /// </summary>
    public IReadOnlyDictionary<string, int> ExistingBehaviors { get; init; } = new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>
    /// The root component behavior of the existing table <paramref name="table"/> in the build: 0 when the solution holds it whole (kept, so an
    /// import never turns the solution's own table into a shell), otherwise 2 (any other behavior it has, such as 1, and a table the solution
    /// does not hold yet), as before X.15c.
    /// </summary>
    public int ExistingBehavior(string table) => ExistingBehaviors.TryGetValue(table, out var behavior) && behavior == 0 ? 0 : 2;
}

/// <summary>An organization view a subgrid shows: its id and the label of its table (the subgrid's label when the definition does not hold the table).</summary>
public sealed record OrgViewUse(Guid Id, string TableLabel);

/// <summary>Compares (table, view name) keys ignoring case.</summary>
internal sealed class ViewKeyComparer : IEqualityComparer<(string Table, string View)>
{
    public static readonly ViewKeyComparer Instance = new();
    public bool Equals((string Table, string View) x, (string Table, string View) y) =>
        string.Equals(x.Table, y.Table, StringComparison.OrdinalIgnoreCase) && string.Equals(x.View, y.View, StringComparison.OrdinalIgnoreCase);
    public int GetHashCode((string Table, string View) k) => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(k.Table), StringComparer.OrdinalIgnoreCase.GetHashCode(k.View));
}

/// <summary>
/// Checks an <see cref="AppDefinition"/> against an <see cref="OrgSnapshot"/> (X.15b, pure: no HTTP). Every problem is an
/// <see cref="AppDefinitionException"/> at the position of the offending item; when several things are wrong the first by position is reported.
/// </summary>
public static class AppResolver
{
    /// <summary>Checks <paramref name="d"/> against <paramref name="org"/>.</summary>
    /// <exception cref="AppDefinitionException">The first problem by position.</exception>
    public static ResolvedApp Resolve(AppDefinition d, OrgSnapshot org)
    {
        ArgumentNullException.ThrowIfNull(d);
        ArgumentNullException.ThrowIfNull(org);
        if (org.Solution is { IsManaged: true })
            throw At(d, AppPositions.Solution, $"'{d.Solution.Name}' is managed in the organization; build into an unmanaged solution");

        var problems = new List<(int Line, int Column, string Message)>();
        void Problem((int Line, int Column) at, string message) => problems.Add((at.Line, at.Column, message));
        (int, int) Where(string key) => d.Positions is not null && d.Positions.TryGetValue(key, out var at) ? at : (0, 0);

        var ours = new Ours(org.Solution?.Export);
        var prefix = d.Solution.Publisher.Prefix + "_";

        // Tables and columns the definition declares.
        foreach (var table in d.Schema.Tables)
        {
            var existing = d.ExistingTables.Contains(table.Name);
            org.Tables.TryGetValue(table.Name, out var orgTable);
            if (existing && orgTable is null)
                Problem(Where(AppPositions.Table(table.Name)), $"The table '{table.Name}' does not exist in the organization; remove 'existing: true' to create it");
            if (existing && orgTable is not null && !AppEntityXml.OwnershipSupported(orgTable.OwnershipType))
                Problem(Where(AppPositions.Table(table.Name)), $"The table '{table.Name}' has the ownership '{orgTable.OwnershipType}' in the organization, which app definitions do not support");
            // A table this solution already holds whole (behavior 0) may be existing too: the build keeps its behavior (ExistingBehaviors).
            if (!existing && orgTable is not null && !ours.CreatedTable(orgTable))
                Problem(Where(AppPositions.Table(table.Name)), $"The table '{table.Name}' exists in the organization: mark the table 'existing: true'");
            foreach (var column in table.Columns)
            {
                var at = Where(AppPositions.Column(table.Name, column.Name));
                if (existing && !column.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    Problem(at, $"The new column '{table.Name}.{column.Name}' of an existing table must start with '{prefix}'");
                if (orgTable is not null && orgTable.Columns.ContainsKey(column.Name) && !ours.HasColumn(orgTable, column.Name))
                    Problem(at, $"The column '{table.Name}.{column.Name}' exists in the organization: remove it or use another name");
            }
        }

        // What the reader could not resolve offline.
        var roleIds = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in d.References)
        {
            var at = (r.Line, r.Column);
            switch (r.Kind)
            {
                case AppReferenceKind.Table when !d.ExistingTables.Contains(r.Name) && !org.Tables.ContainsKey(r.Name):
                    Problem(at, $"The table '{r.Name}' does not exist in the organization");
                    break;
                case AppReferenceKind.LookupTarget when !org.Tables.ContainsKey(r.Name):
                    Problem(at, $"The lookup target '{r.Name}' (column of '{r.Table}') is not a table of the organization");
                    break;
                case AppReferenceKind.Column when org.Tables.TryGetValue(r.Table, out var t) && !t.Columns.ContainsKey(r.Name):
                    Problem(at, $"The column '{r.Table}.{r.Name}' does not exist in the organization");
                    break;
                case AppReferenceKind.Relationship:
                    CheckRelationship(d, org, r, Problem);
                    break;
                case AppReferenceKind.View when org.Tables.TryGetValue(r.Table, out var t) && !t.Views.Any(v => string.Equals(v.Name, r.Name, StringComparison.OrdinalIgnoreCase)):
                    Problem(at, $"The view '{r.Name}' is not a public view of the table '{r.Table}' in the organization");
                    break;
                case AppReferenceKind.Role:
                    if (org.Roles.FirstOrDefault(x => string.Equals(x.Name, r.Name, StringComparison.OrdinalIgnoreCase)) is { } role) roleIds[r.Name] = role.Id;
                    else Problem(at, $"The role '{r.Name}' is neither defined in the definition nor a security role of the organization");
                    break;
            }
        }

        CheckFilters(d, org, Where, Problem);
        var roles = CheckPrivileges(d, org, Where, Problem);

        if (problems.Count > 0)
        {
            // A problem without a position (0, 0) sorts after every positioned one and is reported at 1:1.
            var first = problems.OrderBy(p => p.Line == 0 ? int.MaxValue : p.Line).ThenBy(p => p.Column).First();
            throw first.Line == 0 ? new AppDefinitionException(first.Message, 1, 1) : new AppDefinitionException(first.Message, first.Line, first.Column);
        }

        var existingTables = new Dictionary<string, OrgTable>(StringComparer.Ordinal);
        var behaviors = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var name in d.ExistingTables)
        {
            existingTables[name] = org.Tables[name];
            if (ours.Behavior(org.Tables[name]) is { } behavior) behaviors[name] = behavior;
        }
        var schemaNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in org.Tables.Values) schemaNames[t.LogicalName] = t.SchemaName;
        return new ResolvedApp(d with { Roles = roles }, existingTables, schemaNames, roleIds, OrganizationViewsOf(d, org)) { ExistingBehaviors = behaviors };
    }

    /// <summary>
    /// The definition without an organization: only valid when it has nothing to resolve (no existing table, no reference).
    /// </summary>
    /// <exception cref="AppDefinitionException">The definition needs the organization (<c>--profile</c>); the first reference by position.</exception>
    public static ResolvedApp Offline(AppDefinition d)
    {
        ArgumentNullException.ThrowIfNull(d);
        if (d.References.Count > 0)
        {
            var first = d.References.OrderBy(r => r.Line).ThenBy(r => r.Column).First();
            throw new AppDefinitionException(
                $"'{first.Name}' is not in the definition; build with --profile <org> to check it against the organization", first.Line, first.Column);
        }
        return new ResolvedApp(d, new Dictionary<string, OrgTable>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<(string Table, string View), OrgViewUse>(ViewKeyComparer.Instance));
    }

    /// <summary>The organization views the form subgrids show: those the definition does not define (the resolver checked that they exist).</summary>
    private static Dictionary<(string Table, string View), OrgViewUse> OrganizationViewsOf(AppDefinition d, OrgSnapshot org)
    {
        var result = new Dictionary<(string Table, string View), OrgViewUse>(ViewKeyComparer.Instance);
        foreach (var subgrid in d.Ui.Values.SelectMany(ui => ui.Main?.Tabs ?? []).SelectMany(t => t.Sections).Select(s => s.Subgrid).OfType<AppSubgrid>())
        {
            var defined = d.Ui.TryGetValue(subgrid.Table, out var ui) && ui.Views.Any(v => string.Equals(v.Name, subgrid.View, StringComparison.OrdinalIgnoreCase));
            if (defined || !org.Tables.TryGetValue(subgrid.Table, out var table)) continue;
            if (table.Views.FirstOrDefault(v => string.Equals(v.Name, subgrid.View, StringComparison.OrdinalIgnoreCase)) is { } view)
                result[(subgrid.Table, subgrid.View)] = new OrgViewUse(view.Id, table.CollectionName ?? table.DisplayName);
        }
        return result;
    }

    private static AppDefinitionException At(AppDefinition d, string key, string message) =>
        d.Positions is not null && d.Positions.TryGetValue(key, out var at) ? new(message, at.Line, at.Column) : new(message, 1, 1);

    // ---------------------------------------------------------------- subgrid relationships

    private static void CheckRelationship(AppDefinition d, OrgSnapshot org, AppReference r, Action<(int, int), string> problem)
    {
        var at = (r.Line, r.Column);
        if (!org.Tables.TryGetValue(r.Table, out var host))
        {
            // The form's table is new in the definition: the organization has no relationship to it (the table, if declared existing, is reported itself).
            if (!d.ExistingTables.Contains(r.Table)) problem(at, $"The relationship '{r.Name}' does not exist in the organization: the table '{r.Table}' is new");
            return;
        }
        var subgrids = d.Ui.TryGetValue(r.Table, out var ui)
            ? (ui.Main?.Tabs ?? []).SelectMany(t => t.Sections).Select(s => s.Subgrid).OfType<AppSubgrid>()
                .Where(s => string.Equals(s.Relationship, r.Name, StringComparison.Ordinal)).ToList()
            : [];
        var relationship = host.OneToMany.FirstOrDefault(x => string.Equals(x.SchemaName, r.Name, StringComparison.OrdinalIgnoreCase));
        if (relationship is null)
        {
            problem(at, $"The relationship '{r.Name}' does not exist in the organization (no one-to-many relationship of '{r.Table}' has this name)");
            return;
        }
        foreach (var subgrid in subgrids)
            if (!string.Equals(relationship.ReferencingTable, subgrid.Table, StringComparison.OrdinalIgnoreCase))
                problem(at, $"The relationship '{r.Name}' does not relate '{subgrid.Table}' to '{r.Table}' (it relates '{relationship.ReferencingTable}' to '{relationship.ReferencedTable}')");
    }

    // ---------------------------------------------------------------- filters on the organization's columns

    private static void CheckFilters(AppDefinition d, OrgSnapshot org, Func<string, (int, int)> where, Action<(int, int), string> problem)
    {
        foreach (var (table, ui) in d.Ui)
        {
            if (!d.ExistingTables.Contains(table) || !org.Tables.TryGetValue(table, out var orgTable)) continue;
            var added = d.Schema.Tables.First(t => t.Name == table).Columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var view in ui.Views)
                foreach (var filter in view.Filter)
                {
                    // The reader checked the definition's own columns; the others are the organization's.
                    if (added.Contains(filter.Column) || !orgTable.Columns.TryGetValue(filter.Column, out var column)) continue;
                    var at = where(AppPositions.Filter(table, view.Name, filter.Column));
                    var prefix = $"The view '{view.Name}' of table '{table}'";
                    if (filter.Operator == "eq-userid")
                    {
                        // A multi-target column (Owner: systemuser and team) is a systemuser lookup when systemuser is one of its targets.
                        if (!(IsLookup(column) && column.Targets.Contains("systemuser", StringComparer.OrdinalIgnoreCase)))
                            problem(at, $"{prefix}: eq-userid applies to a lookup to systemuser (such as ownerid), not to '{filter.Column}'.");
                        continue;
                    }
                    var type = AppAttributeTypes.Schema(column.Type);
                    foreach (var value in filter.Values)
                        if (type is not null && AppYaml.FilterValueProblem(type, filter.Column, value) is { } text)
                        {
                            problem(at, $"{prefix}: {text}");
                            break;
                        }
                }
        }
    }

    private static bool IsLookup(OrgColumn c) => c.Type is "Lookup" or "Customer" or "Owner";

    // ---------------------------------------------------------------- privileges on existing tables

    private enum Owner { Any, Organization, Business }

    /// <summary>The server's <c>OwnershipType</c>: organization-owned has the Global depth and no Assign or Share; business-owned no Basic depth and no Assign or Share.</summary>
    private static Owner OwnerOf(string ownership) => ownership switch
    {
        "OrganizationOwned" => Owner.Organization,
        "BusinessOwned" or "BusinessParented" => Owner.Business,
        _ => Owner.Any,
    };

    private static List<AppRole> CheckPrivileges(AppDefinition d, OrgSnapshot org, Func<string, (int, int)> where, Action<(int, int), string> problem)
    {
        var roles = new List<AppRole>();
        foreach (var role in d.Roles)
        {
            var privileges = new Dictionary<string, AppPrivilege>(role.Privileges, StringComparer.Ordinal);
            foreach (var (table, privilege) in role.Privileges)
            {
                if (!d.ExistingTables.Contains(table) || !org.Tables.TryGetValue(table, out var orgTable)) continue;
                var owner = OwnerOf(orgTable.OwnershipType);
                if (owner == Owner.Any) continue;
                var at = where(AppPositions.Privilege(role.Name, table));
                var owned = owner == Owner.Organization ? "the organization" : "the business";
                // 'all' sets every privilege: on a table without Assign and Share it means the privileges the table has.
                var fromAll = privilege.All;
                var adjusted = fromAll ? privilege with { Assign = null, Share = null } : privilege;
                if (!fromAll && (privilege.Assign is not null || privilege.Share is not null))
                    problem(at, $"The role '{role.Name}' on '{table}': the table is owned by {owned}, so it has no 'assign' and no 'share' privilege (use 'all' for every privilege it has).");
                foreach (var depth in new[] { adjusted.Create, adjusted.Read, adjusted.Write, adjusted.Delete, adjusted.Append, adjusted.AppendTo, adjusted.Assign, adjusted.Share })
                {
                    if (owner == Owner.Organization && depth is not (null or "organization"))
                    {
                        problem(at, $"The role '{role.Name}' on '{table}': the table is owned by the organization, so its privileges have the depth organization, not '{depth}'.");
                        break;
                    }
                    if (owner == Owner.Business && depth == "user")
                    {
                        problem(at, $"The role '{role.Name}' on '{table}': the table is owned by the business, so its privileges have the depth businessUnit, parentChildBusinessUnit or organization, not 'user'.");
                        break;
                    }
                }
                privileges[table] = adjusted;
            }
            roles.Add(role with { Privileges = privileges });
        }
        return roles;
    }

    // ---------------------------------------------------------------- what this solution holds

    /// <summary>What the organization's export of this solution says it holds (<c>Other/Solution.xml</c>, <c>Entities/…/Entity.xml</c>).</summary>
    private sealed class Ours
    {
        private readonly SourceFiles? _export;
        private readonly HashSet<string> _created = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _behaviors = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> _columns = new(StringComparer.OrdinalIgnoreCase);

        public Ours(SourceFiles? export)
        {
            _export = export;
            if (export is null) return;
            if (export.TryGetValue("Other/Solution.xml", out var manifest))
                foreach (var root in Load(manifest).Descendants("RootComponent"))
                {
                    if ((string?)root.Attribute("type") != "1" || (string?)root.Attribute("schemaName") is not { } name) continue;
                    // behavior 0 (also when absent) includes the whole table: the solution created it; 1 and 2 are shells of a table that exists otherwise.
                    var behavior = int.TryParse((string?)root.Attribute("behavior") ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) ? b : 0;
                    _behaviors[name] = behavior;
                    if (behavior == 0) _created.Add(name);
                }
            foreach (var path in export.Keys.Where(k => k.StartsWith("Entities/", StringComparison.Ordinal) && k.EndsWith("/Entity.xml", StringComparison.Ordinal)))
            {
                var entity = Load(export[path]).Root;
                var name = (string?)entity?.Element("Name") ?? path.Split('/')[1];
                var columns = entity?.Elements("EntityInfo").Elements("entity").Elements("attributes").Elements("attribute")
                    .Select(a => (string?)a.Attribute("PhysicalName") ?? (string?)a.Element("LogicalName") ?? (string?)a.Element("Name"))
                    .OfType<string>() ?? [];
                _columns[name] = new HashSet<string>(columns, StringComparer.OrdinalIgnoreCase);
            }
        }

        /// <summary>Reads a file of the export from its bytes: an unpacked file starts with a byte order mark, which <see cref="XDocument.Parse(string)"/> refuses.</summary>
        private static XDocument Load(byte[] bytes)
        {
            using var stream = new MemoryStream(bytes);
            return XDocument.Load(stream);
        }

        /// <summary>The solution created the table (it is not a shell of a table that existed).</summary>
        public bool CreatedTable(OrgTable table) => _created.Contains(table.LogicalName) || _created.Contains(table.SchemaName);

        /// <summary>The root component behavior of the table in this solution; null when the solution does not hold it.</summary>
        public int? Behavior(OrgTable table) =>
            _behaviors.TryGetValue(table.LogicalName, out var behavior) || _behaviors.TryGetValue(table.SchemaName, out behavior) ? behavior : null;

        /// <summary>The solution holds the column (the export's <c>Entity.xml</c> lists it).</summary>
        public bool HasColumn(OrgTable table, string column) =>
            (_columns.TryGetValue(table.SchemaName, out var set) || _columns.TryGetValue(table.LogicalName, out set)) && set.Contains(column);
    }
}
