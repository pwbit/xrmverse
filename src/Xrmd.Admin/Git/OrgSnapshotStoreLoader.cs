using System.Data;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Model.Metadata;
using Xrmd.Schema.Apps;
using Xrmd.Solution;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Admin.Git;

/// <summary>
/// The server-side twin of the CLI's <c>OrgSnapshotLoader.LoadForSolutionAsync</c> (X.15c): the facts <see cref="AppDescriber"/> needs, read from the
/// organization's metadata store and database instead of the Web API, so that <c>app.yaml</c> comes out the same as <c>xrmd solution describe</c> writes it.
/// The solution with its unmanaged export (none when it is managed), every table the export holds or names with its columns, one-to-many
/// relationships and public views, and the roles of the root business unit. Only reads.
/// </summary>
public sealed class OrgSnapshotStoreLoader(IMetadataStore store, SolutionExporter exporter)
{
    /// <summary>The snapshot for <paramref name="solution"/>; the solution is exported here.</summary>
    public Task<OrgSnapshot> LoadAsync(DataSession session, string solution, CancellationToken ct) => LoadAsync(session, solution, null, ct);

    /// <summary>The snapshot for <paramref name="solution"/>, using <paramref name="export"/> (its unpacked unmanaged export) when the caller has it already.</summary>
    public async Task<OrgSnapshot> LoadAsync(DataSession session, string solution, SourceFiles? export, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(solution);
        var loaded = await LoadSolutionAsync(session, solution, export, ct);
        var roles = await LoadRolesAsync(session, ct);
        var tables = new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase);
        if (loaded?.Export is not { } files) return new OrgSnapshot(tables, roles, loaded);
        var oneToMany = store.GetOneToManyDefinitions();
        foreach (var name in AppExportTables.Of(files))
            if (store.GetTable(name) is { } table && await LoadTableAsync(session, table, oneToMany, ct) is { } loadedTable)
                tables[loadedTable.LogicalName] = loadedTable;
        return new OrgSnapshot(tables, roles, loaded);
    }

    private async Task<OrgSolution?> LoadSolutionAsync(DataSession session, string uniqueName, SourceFiles? export, CancellationToken ct)
    {
        await using var cmd = session.Command("SELECT uniquename, ismanaged FROM data.solution WHERE uniquename = @name");
        cmd.AddParameter("@name", DbType.String, uniqueName, -1);
        string name;
        bool managed;
        await using (var rd = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await rd.ReadAsync(ct)) return null;
            name = rd.GetString(0);
            managed = !rd.IsDBNull(1) && Convert.ToBoolean(rd.GetValue(1));
        }
        if (managed) return new OrgSolution(name, true, null);
        return new OrgSolution(name, false, export ?? SolutionUnpacker.Unpack(await exporter.ExportAsync(session, name, ct)));
    }

    private static async Task<IReadOnlyList<OrgRole>> LoadRolesAsync(DataSession session, CancellationToken ct)
    {
        await using var cmd = session.Command(
            "SELECT r.roleid, r.name FROM data.role r JOIN data.businessunit b ON b.businessunitid = r.businessunitid WHERE b.parentbusinessunitid IS NULL ORDER BY r.name, r.roleid");
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        var roles = new List<OrgRole>();
        while (await rd.ReadAsync(ct))
            if (!rd.IsDBNull(1)) roles.Add(new OrgRole(rd.GetGuid(0), rd.GetString(1)));
        return roles;
    }

    private static async Task<OrgTable?> LoadTableAsync(DataSession session, TableDefinition table, IReadOnlyList<OneToManyRelationship> oneToMany, CancellationToken ct)
    {
        var logical = table.LogicalName ?? "";
        if (logical.Length == 0) return null;
        var columns = new Dictionary<string, OrgColumn>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in table.Attributes ?? [])
        {
            if (column.LogicalName is not { Length: > 0 } name) continue;
            IReadOnlyList<string> targets = column is LookupColumn lookup ? (lookup.Targets ?? []).ToList() : [];
            columns[name] = new OrgColumn(name, column.SchemaName ?? name, column.AttributeType?.ToString() ?? "", targets, ColumnLabel(column.DisplayName));
        }
        var relationships = oneToMany
            .Where(r => string.Equals(r.ReferencedEntity, logical, StringComparison.OrdinalIgnoreCase))
            .OrderBy(r => r.SchemaName, StringComparer.OrdinalIgnoreCase)
            .Select(r => new OrgRelationship(r.SchemaName ?? "", r.ReferencedEntity ?? "", r.ReferencingEntity ?? "", r.ReferencingAttribute ?? ""))
            .ToList();
        var views = new List<OrgView>();
        await using (var cmd = session.Command("SELECT name, savedqueryid FROM data.savedquery WHERE returnedtypecode = @table AND querytype = 0 ORDER BY name, savedqueryid"))
        {
            cmd.AddParameter("@table", DbType.String, logical, -1);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
                if (!rd.IsDBNull(0)) views.Add(new OrgView(rd.GetString(0), rd.GetGuid(1)));
        }
        return new OrgTable(logical, table.SchemaName ?? logical, Label(table.DisplayName) ?? logical, Label(table.DisplayCollectionName),
            Label(table.Description), table.OwnershipType?.ToString() ?? "", table.PrimaryIdAttribute ?? "", table.PrimaryNameAttribute ?? "",
            table.EntitySetName ?? "", table.IsActivity == true, columns, relationships, views);
    }

    /// <summary>A table label as the CLI reads it from the Web API: the user label, otherwise the first language.</summary>
    private static string? Label(LabelSet? label)
    {
        if (label is null) return null;
        if (label.UserLocalizedLabel?.Label is { } user) return user;
        return label.LocalizedLabels is { Count: > 0 } all ? all[0].Label : null;
    }

    /// <summary>The display name of a column as the CLI reads it: its 1033 label, otherwise its user label, null without a non-empty one.</summary>
    private static string? ColumnLabel(LabelSet? label)
    {
        if (label is null) return null;
        foreach (var item in label.LocalizedLabels ?? [])
            if (item.LanguageCode == 1033 && item.Label is { Length: > 0 } text) return text;
        return label.UserLocalizedLabel?.Label is { Length: > 0 } user ? user : null;
    }
}
