using System.Text.Json;
using System.Xml.Linq;
using Xrmd.Cli.Commands;
using Xrmd.Cli.Http;
using Xrmd.Schema.Apps;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Cli.Apps;

/// <summary>Reads from an organization what an <see cref="AppDefinition"/> names (X.15b). Only reads; the one POST is <c>ExportSolution</c>.</summary>
internal static class OrgSnapshotLoader
{
    public static async Task<OrgSnapshot> LoadAsync(XrmdClient client, AppDefinition d, CancellationToken ct)
    {
        var names = NamesOf(d);
        var viewTables = new HashSet<string>(d.References.Where(r => r.Kind == AppReferenceKind.View).Select(r => r.Table), StringComparer.OrdinalIgnoreCase);

        // The organization's relationships, read once (the Web API serves them as RelationshipDefinitions, not per table).
        var relationships = names.Count == 0 ? [] : (await client.GetAllPagesAsync("RelationshipDefinitions?$select=SchemaName,ReferencedEntity,ReferencingEntity,ReferencingAttribute", ct)).ToList();

        var tables = new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names.Order(StringComparer.OrdinalIgnoreCase))
            if (await LoadTableAsync(client, name, viewTables.Contains(name), relationships, ct) is { } table) tables[table.LogicalName] = table;

        var roles = await LoadRolesAsync(client, ct);
        var solution = await LoadSolutionAsync(client, d.Solution.Name, ct);
        return new OrgSnapshot(tables, roles, solution);
    }

    /// <summary>The tables a definition names: its own, its existing ones, the targets and tables of its references and its subgrid tables.</summary>
    private static HashSet<string> NamesOf(AppDefinition d)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in d.Schema.Tables) names.Add(t.Name);
        foreach (var t in d.ExistingTables) names.Add(t);
        foreach (var r in d.References)
        {
            if (r.Kind is AppReferenceKind.Table or AppReferenceKind.LookupTarget && r.Name.Length > 0) names.Add(r.Name);
            if (r.Table.Length > 0) names.Add(r.Table);
        }
        foreach (var ui in d.Ui.Values)
            foreach (var tab in ui.Main?.Tabs ?? [])
                foreach (var section in tab.Sections)
                    if (section.Subgrid is { } subgrid) names.Add(subgrid.Table);
        return names;
    }

    /// <summary>
    /// The snapshot <c>xrmd solution describe</c> needs (X.15c): the solution with its unmanaged export (null when the organization does not
    /// have it, no export when it is managed), every table the export holds or names (lookup targets, subgrid tables, navigation) with its
    /// public views, and the roles. Through the X.15b calls only.
    /// </summary>
    public static Task<OrgSnapshot> LoadForSolutionAsync(XrmdClient client, string solution, CancellationToken ct) => LoadForSolutionAsync(client, solution, null, ct);

    /// <summary>
    /// The snapshot of <c>describe --sync</c> (X.15c): as <see cref="LoadForSolutionAsync(XrmdClient, string, CancellationToken)"/>, plus every table
    /// <paramref name="definition"/> names (with its public views), so that app.yaml and the solution's export are resolved against the same snapshot.
    /// </summary>
    public static async Task<OrgSnapshot> LoadForSolutionAsync(XrmdClient client, string solution, AppDefinition? definition, CancellationToken ct)
    {
        var loaded = await LoadSolutionAsync(client, solution, ct);
        var roles = await LoadRolesAsync(client, ct);
        var tables = new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase);
        if (loaded?.Export is not { } export) return new OrgSnapshot(tables, roles, loaded);
        IReadOnlyList<string> names = definition is null ? TablesOf(export) : TablesOf(export).Union(NamesOf(definition).Select(n => n.ToLowerInvariant()), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var relationships = names.Count == 0 ? [] : (await client.GetAllPagesAsync("RelationshipDefinitions?$select=SchemaName,ReferencedEntity,ReferencingEntity,ReferencingAttribute", ct)).ToList();
        foreach (var name in names)
            if (await LoadTableAsync(client, name, true, relationships, ct) is { } table) tables[table.LogicalName] = table;
        return new OrgSnapshot(tables, roles, loaded);
    }

    /// <summary>The tables an export holds (its entities) or names (lookup targets and sources, subgrid tables, navigation items), lower case, sorted.</summary>
    internal static IReadOnlyList<string> TablesOf(SourceFiles export)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        void Add(string? name)
        {
            if (!string.IsNullOrWhiteSpace(name)) names.Add(name.Trim().ToLowerInvariant());
        }
        foreach (var (path, bytes) in export)
        {
            var parts = path.Split('/');
            if (!path.EndsWith(".xml", StringComparison.Ordinal)) continue;
            switch (parts)
            {
                case ["Entities", _, "Entity.xml"]:
                {
                    var root = Load(bytes).Root;
                    Add((string?)root?.Element("EntityInfo")?.Element("entity")?.Attribute("Name") ?? (string?)root?.Element("Name") ?? parts[1]);
                    break;
                }
                case ["Entities", _, "FormXml", _, _]:
                    foreach (var target in Load(bytes).Descendants("TargetEntityType")) Add(target.Value);
                    break;
                case ["Other", "Relationships", _]:
                    foreach (var relationship in Load(bytes).Descendants("EntityRelationship"))
                    {
                        Add((string?)relationship.Element("ReferencedEntityName"));
                        Add((string?)relationship.Element("ReferencingEntityName"));
                    }
                    break;
                case ["AppModuleSiteMaps", _, _]:
                    foreach (var sub in Load(bytes).Descendants("SubArea")) Add((string?)sub.Attribute("Entity"));
                    break;
            }
        }
        return names.ToList();
    }

    private static XDocument Load(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        return XDocument.Load(stream);
    }

    private static string? Str(JsonElement row, string name) => UserRoleLookup.Str(row, name);

    private static async Task<OrgTable?> LoadTableAsync(XrmdClient client, string name, bool withViews, IReadOnlyList<JsonElement> allRelationships, CancellationToken ct)
    {
        var path = $"EntityDefinitions(LogicalName={UserRoleLookup.Literal(name)})";
        JsonElement entity;
        try { entity = await client.GetJsonAsync(path, ct); }
        catch (CliException ex) when (ex.ExitCode == ExitCodes.NotFound) { return null; }

        var logical = Str(entity, "LogicalName") ?? name;
        var columns = new Dictionary<string, OrgColumn>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in await client.GetAllPagesAsync($"{path}/Attributes", ct))
        {
            if (Str(a, "LogicalName") is not { } column) continue;
            columns[column] = new OrgColumn(column, Str(a, "SchemaName") ?? column, Str(a, "AttributeType") ?? "",
                a.TryGetProperty("Targets", out var t) && t.ValueKind == JsonValueKind.Array
                    ? t.EnumerateArray().Select(x => x.GetString()).OfType<string>().ToList()
                    : [],
                DisplayLabel(a));
        }
        // One-to-many relationships this table is the "one" of (many-to-many rows carry no ReferencedEntity).
        var relationships = allRelationships.Where(r => string.Equals(Str(r, "ReferencedEntity"), logical, StringComparison.OrdinalIgnoreCase))
            .Select(r => new OrgRelationship(Str(r, "SchemaName") ?? "", Str(r, "ReferencedEntity") ?? "", Str(r, "ReferencingEntity") ?? "", Str(r, "ReferencingAttribute") ?? ""))
            .ToList();
        var views = new List<OrgView>();
        if (withViews)
            views = (await client.GetAllPagesAsync($"savedqueries?$select=name,savedqueryid&$filter=returnedtypecode eq {UserRoleLookup.Literal(logical)} and querytype eq 0", ct))
                .Where(v => Str(v, "name") is not null && Guid.TryParse(Str(v, "savedqueryid"), out _))
                .Select(v => new OrgView(Str(v, "name")!, Guid.Parse(Str(v, "savedqueryid")!))).ToList();

        return new OrgTable(logical, Str(entity, "SchemaName") ?? logical, Label(entity, "DisplayName") ?? logical, Label(entity, "DisplayCollectionName"),
            Label(entity, "Description"), Str(entity, "OwnershipType") ?? "", Str(entity, "PrimaryIdAttribute") ?? "", Str(entity, "PrimaryNameAttribute") ?? "",
            Str(entity, "EntitySetName") ?? "", entity.TryGetProperty("IsActivity", out var act) && act.ValueKind == JsonValueKind.True,
            columns, relationships, views);
    }

    /// <summary>The display name of a column: its 1033 label (the language the build writes), otherwise its user label, null without one.</summary>
    private static string? DisplayLabel(JsonElement attribute)
    {
        if (!attribute.TryGetProperty("DisplayName", out var label) || label.ValueKind != JsonValueKind.Object) return null;
        if (label.TryGetProperty("LocalizedLabels", out var all) && all.ValueKind == JsonValueKind.Array)
            foreach (var item in all.EnumerateArray())
                if (item.TryGetProperty("LanguageCode", out var code) && code.ValueKind == JsonValueKind.Number && code.GetInt32() == 1033
                    && Str(item, "Label") is { Length: > 0 } text)
                    return text;
        return label.TryGetProperty("UserLocalizedLabel", out var user) && user.ValueKind == JsonValueKind.Object && Str(user, "Label") is { Length: > 0 } userText
            ? userText : null;
    }

    private static string? Label(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var label) || label.ValueKind != JsonValueKind.Object) return null;
        if (label.TryGetProperty("UserLocalizedLabel", out var user) && user.ValueKind == JsonValueKind.Object && Str(user, "Label") is { } text) return text;
        return label.TryGetProperty("LocalizedLabels", out var all) && all.ValueKind == JsonValueKind.Array && all.GetArrayLength() > 0 ? Str(all[0], "Label") : null;
    }

    private static async Task<IReadOnlyList<OrgRole>> LoadRolesAsync(XrmdClient client, CancellationToken ct)
    {
        var root = await UserRoleLookup.RootBusinessUnitAsync(client, ct);
        var rows = await client.GetAllPagesAsync($"roles?$select=roleid,name&$filter=_businessunitid_value eq {root}", ct);
        return rows.Where(r => Guid.TryParse(Str(r, "roleid"), out _) && Str(r, "name") is not null)
            .Select(r => new OrgRole(Guid.Parse(Str(r, "roleid")!), Str(r, "name")!)).ToList();
    }

    private static async Task<OrgSolution?> LoadSolutionAsync(XrmdClient client, string uniqueName, CancellationToken ct)
    {
        var rows = await client.GetAllPagesAsync($"solutions?$select=uniquename,ismanaged&$filter=uniquename eq {UserRoleLookup.Literal(uniqueName)}", ct);
        if (rows.Count == 0) return null;
        var managed = rows[0].TryGetProperty("ismanaged", out var m) && m.ValueKind == JsonValueKind.True;
        return new OrgSolution(Str(rows[0], "uniquename") ?? uniqueName, managed,
            managed ? null : await SolutionExport.OrganizationSourceAsync(client, uniqueName, ct));
    }
}
