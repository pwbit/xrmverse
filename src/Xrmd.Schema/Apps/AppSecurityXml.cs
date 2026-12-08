using System.Xml.Linq;

namespace Xrmd.Schema.Apps;

/// <summary>
/// The security roles of an app definition as the <c>Roles</c> element of <c>customizations.xml</c> (X.15a), in the shape pinned by
/// <c>tests/fixtures/app-definitions/shapes</c>: <c>Role@id</c>, <c>Role@name</c>, one <c>RolePrivilege</c> per granted privilege.
/// </summary>
internal static class AppSecurityXml
{
    private static readonly string[] Depths = ["Basic", "Local", "Deep", "Global"];

    /// <summary>The privileges every role of a model-driven app needs: table, privilege prefix, depth.</summary>
    private static readonly (string Table, string SchemaName, string Depth)[] BasicReads =
    [
        ("systemuser", "SystemUser", "Global"), // the catalog allows Global only (a Basic grant is refused by the importer)
        ("appmodule", "AppModule", "Global"),
    ];

    /// <summary>The id of the role <paramref name="name"/> (its defined name, whatever the casing used to refer to it).</summary>
    internal static Guid RoleId(AppDefinition d, string name) =>
        AppIds.Resolve(d.Roles.FirstOrDefault(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Id, d.Solution.Publisher.Prefix, "role", name);

    /// <summary>The defined role that an app refers to as <paramref name="name"/> (case-insensitive).</summary>
    internal static AppRole Resolve(AppDefinition d, string name) =>
        d.Roles.FirstOrDefault(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"The app refers to the role '{name}', which the definition does not define.");

    /// <summary>The id the app's role map holds for the role <paramref name="name"/>: the defined role's id, else the organization's role id (X.15b).</summary>
    internal static Guid MapId(ResolvedApp r, string name)
    {
        ArgumentNullException.ThrowIfNull(r);
        return r.Definition.Roles.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ? RoleId(r.Definition, Resolve(r.Definition, name).Name)
            : r.OrganizationRoles.TryGetValue(name, out var id)
                ? id
                : throw new InvalidOperationException($"The app refers to the role '{name}', which is neither defined nor a role of the organization.");
    }

    /// <summary>The <c>Roles</c> element.</summary>
    internal static XElement Roles(AppDefinition d) => Roles(AppResolver.Offline(d));

    /// <summary>The <c>Roles</c> element of a definition resolved against an organization: privileges on existing tables use the organization's schema name.</summary>
    internal static XElement Roles(ResolvedApp resolved)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        var d = resolved.Definition;
        return new XElement("Roles", d.Roles.Select(r => new XElement("Role",
            new XAttribute("id", RoleId(d, r.Name).ToString("B")),
            new XAttribute("name", r.Name),
            // In the order of an export: by privilege name, ignoring case.
            new XElement("RolePrivileges", Privileges(resolved, r).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(p =>
                new XElement("RolePrivilege", new XAttribute("name", p.Name), new XAttribute("level", p.Level)))))));
    }

    private static List<(string Name, string Level)> Privileges(ResolvedApp resolved, AppRole role)
    {
        var d = resolved.Definition;
        var result = new List<(string Name, string Level)>();
        var basicSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (table, p) in role.Privileges)
        {
            var schemaName = SchemaName(resolved, table);
            foreach (var (verb, depth) in new[]
            {
                ("Create", p.Create), ("Read", p.Read), ("Write", p.Write), ("Delete", p.Delete),
                ("Append", p.Append), ("AppendTo", p.AppendTo), ("Assign", p.Assign), ("Share", p.Share),
            })
            {
                if (depth is null) continue;
                var level = Level(depth);
                foreach (var (basicTable, _, basicDepth) in BasicReads)
                {
                    if (verb == "Read" && table.Equals(basicTable, StringComparison.OrdinalIgnoreCase))
                    {
                        basicSeen.Add(basicTable);
                        if (Array.IndexOf(Depths, basicDepth) > Array.IndexOf(Depths, level)) level = basicDepth;
                    }
                }
                result.Add(($"prv{verb}{schemaName}", level));
            }
        }
        foreach (var (table, schemaName, depth) in BasicReads)
            if (!basicSeen.Contains(table)) result.Add(($"prvRead{schemaName}", depth));
        return result;
    }

    /// <summary>The schema names of the standard tables a role can name (the seeded catalog: <c>prvReadBusinessUnit</c>, <c>prvReadSystemUser</c>).</summary>
    private static readonly Dictionary<string, string> StandardSchemaNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["account"] = "Account", ["contact"] = "Contact", ["systemuser"] = "SystemUser", ["team"] = "Team",
        ["businessunit"] = "BusinessUnit", ["appmodule"] = "AppModule",
    };

    /// <summary>
    /// The name a privilege uses for the table: the schema name a table of the definition gets (the one <see cref="AppEntityXml"/> writes
    /// as <c>entity/@Name</c>, which is what the import derives the privilege names from), else the schema name of the standard table.
    /// </summary>
    private static string SchemaName(ResolvedApp resolved, string table)
    {
        var d = resolved.Definition;
        var own = d.Schema.Tables.FirstOrDefault(t => t.Name.Equals(table, StringComparison.OrdinalIgnoreCase));
        // A table of the definition that the organization already has (existing, X.15b) is named as the organization names it.
        if (own is not null && !d.ExistingTables.Contains(own.Name)) return own.SchemaName ?? own.Name;
        if (resolved.SchemaNames.TryGetValue(table, out var organizations)) return organizations;
        if (own is not null) throw new InvalidOperationException($"The table '{table}' is declared existing but the organization has no schema name for it.");
        return StandardSchemaNames.TryGetValue(table, out var known)
            ? known
            : throw new InvalidOperationException($"The role has privileges on '{table}', which is neither a table of the definition nor a standard table.");
    }

    private static string Level(string depth) => depth switch
    {
        "user" => "Basic",
        "businessUnit" => "Local",
        "parentChildBusinessUnit" => "Deep",
        "organization" => "Global",
        _ => throw new InvalidOperationException($"'{depth}' is not a privilege depth."),
    };
}
