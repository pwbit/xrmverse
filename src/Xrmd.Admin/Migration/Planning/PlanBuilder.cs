using System.Text.Json.Nodes;
using Xrmd.Abstractions;
using Xrmd.Migration.Mapping;
using Xrmd.Migration.Packaging;
using Xrmd.Migration.Planning;
using Xrmd.Migration.Source;
using Xrmd.Model.Metadata;

namespace Xrmd.Admin.Migration.Planning;

/// <summary>
/// The plan of a data-only package against an organization (migration scenarios spec §5.2): every custom table, column, option value,
/// status reason and N:N relationship of the source schema that the organization lacks and the package's data need, after the maps; the
/// archive candidates no map names; and, as blocking, the differences adding a component cannot fix. Components of first-party prefixes
/// are never listed. A lookup comes with its 1:N relationship: it is one column entry, not a relationship entry.
/// </summary>
public static class PlanBuilder
{
    public static MigrationPlan Build(SourceSchema schema, MapSet maps, IMetadataStore target, IReadOnlySet<string> targetPublishers, PlanRows rows,
        IReadOnlyList<PackageTable> archiveCandidates, PlanPackage package, PlanTarget targetInfo, IReadOnlyList<string> mapNames)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(maps);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(rows);
        var components = new List<PlanComponent>();
        var blocking = new List<PlanBlocking>();
        var sourceTables = schema.Tables.ToDictionary(t => t.Table, StringComparer.Ordinal);

        // The tables the data need: rows of their own, or the target of a lookup column that holds values.
        var lookupTargets = schema.Columns.Where(c => c.Type is "Lookup" or "Customer" && rows.ColumnRows(c.Table, c.Column) > 0)
            .SelectMany(c => c.Metadata["Targets"] is JsonArray t ? t.Select(x => (string?)x).OfType<string>() : []).ToHashSet(StringComparer.Ordinal);
        var plannedTables = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in schema.Tables.OrderBy(t => t.Table, StringComparer.Ordinal))
        {
            if (maps.BySource(t.Table) is not null || ExclusionCatalog.IsFirstParty(t.Table)) continue;
            var existing = target.GetTable(t.Table);
            if (existing is not null)
            {
                var source = (string?)t.Metadata["OwnershipType"];
                if (source is not null && existing.OwnershipType is { } ownership && !string.Equals(source, ownership.ToString(), StringComparison.Ordinal))
                    blocking.Add(new PlanBlocking("ownership", t.Table, t.Table, source, ownership.ToString(), rows.TableRows(t.Table)));
                continue;
            }
            if (rows.TableRows(t.Table) == 0 && !lookupTargets.Contains(t.Table)) continue;
            plannedTables.Add(t.Table);
            components.Add(new PlanComponent(PlanKind.Table, t.Table, Rows: rows.TableRows(t.Table)));
        }

        foreach (var c in schema.Columns.OrderBy(c => c.Table, StringComparer.Ordinal).ThenBy(c => c.Column, StringComparer.Ordinal))
        {
            if (ExclusionCatalog.IsFirstParty(c.Column) || ExclusionCatalog.IsFirstParty(c.Table)) continue;
            var (table, column) = TargetOf(maps, c.Table, c.Column);
            if (table is null || column is null) continue;
            var count = rows.ColumnRows(c.Table, c.Column);
            if (count == 0) continue;
            var existingTable = target.GetTable(table);
            if (existingTable is null && !plannedTables.Contains(table)) continue;
            var existing = existingTable?.Attributes?.FirstOrDefault(a => a.LogicalName == column);
            if (existing is null)
            {
                string? to = null;
                if (c.Type is "Lookup" or "Customer")
                {
                    // Spec §5.2: a lookup needs its other end present or planned; a solution cannot carry a lookup to a missing table.
                    var ends = (c.Metadata["Targets"] is JsonArray t ? t.Select(x => (string?)x).OfType<string>() : []).Select(x => maps.TargetOf(x) ?? x).ToList();
                    var missing = ends.Where(e => target.GetTable(e) is null && !plannedTables.Contains(e)).ToList();
                    if (missing.Count > 0)
                    {
                        blocking.Add(new PlanBlocking("lookup-target-missing", table, column, c.Type, $"no table {string.Join(", ", missing)}", count));
                        continue;
                    }
                    to = string.Join(",", ends);
                }
                components.Add(new PlanComponent(PlanKind.Column, column, Table: table, Type: c.Type, To: to, Rows: count));
                continue;
            }
            if (!Compatible(c, existing))
                blocking.Add(new PlanBlocking(c.Type is "Lookup" or "Customer" ? "lookup-target" : "column-type", table, column, c.Type, TargetShape(existing), count));
        }

        foreach (var v in schema.OptionValues.OrderBy(v => v.Table, StringComparer.Ordinal).ThenBy(v => v.Column, StringComparer.Ordinal).ThenBy(v => v.Value))
        {
            var (table, column) = TargetOf(maps, v.Table, v.Column);
            if (table is null || column is null || maps.BySource(v.Table)?.Columns.ContainsKey(v.Column) == true) continue;
            var count = rows.ValueRows(v.Table, v.Column, v.Value);
            if (count == 0 || target.GetTable(table)?.Attributes?.FirstOrDefault(a => a.LogicalName == column) is not ChoiceColumnBase choice) continue;
            var label = SourceSchema.LabelOf(v.Metadata);
            var option = choice.OptionSet?.Options?.FirstOrDefault(o => o.Value == v.Value);
            if (option is null) components.Add(new PlanComponent(PlanKind.OptionValue, column, Table: table, Column: column, Value: v.Value, Label: label, Rows: count));
            else if (label is not null && LabelOf(option.Label) is { Length: > 0 } existingLabel && !string.Equals(label, existingLabel, StringComparison.OrdinalIgnoreCase))
                blocking.Add(new PlanBlocking("option-label", table, $"{column}:{v.Value}", label, existingLabel, count));
        }

        foreach (var v in schema.StatusValues.OrderBy(v => v.Table, StringComparer.Ordinal).ThenBy(v => v.Value))
        {
            // A mapped table translates its states (mapping spec §6.3): its status reasons are the map's business, not the plan's.
            if (maps.BySource(v.Table) is not null || ExclusionCatalog.IsFirstParty(v.Table)) continue;
            var count = rows.ValueRows(v.Table, "statuscode", v.Value);
            if (count == 0) continue;
            var existing = target.GetTable(v.Table);
            if (existing is null && !plannedTables.Contains(v.Table)) continue;
            var statuses = existing?.Attributes?.FirstOrDefault(a => a.LogicalName == "statuscode") is ChoiceColumnBase s ? s.OptionSet?.Options : null;
            if (statuses?.Any(o => o.Value == v.Value) == true) continue;
            components.Add(new PlanComponent(PlanKind.StatusReason, v.Table, Table: v.Table, Value: v.Value, State: v.State, Label: SourceSchema.LabelOf(v.Metadata), Rows: count));
        }

        foreach (var r in schema.Relationships.OrderBy(r => r.SchemaName, StringComparer.Ordinal))
        {
            var name = maps.RelationshipTargetOf(r.SchemaName) ?? r.SchemaName;
            var pairs = rows.Pairs.GetValueOrDefault(r.SchemaName);
            if (pairs == 0 || target.GetRelationshipDefinition(name) is not null || ExclusionCatalog.IsFirstParty(name)) continue;
            var from = maps.TargetOf(r.Entity1 ?? "") ?? r.Entity1;
            var to = maps.TargetOf(r.Entity2 ?? "") ?? r.Entity2;
            var absent = new[] { from, to }.OfType<string>().Where(e => target.GetTable(e) is null && !plannedTables.Contains(e)).ToList();
            if (absent.Count > 0)
            {
                blocking.Add(new PlanBlocking("relationship-end-missing", from ?? "", name, "ManyToMany", $"no table {string.Join(", ", absent)}", pairs));
                continue;
            }
            components.Add(new PlanComponent(PlanKind.Relationship, name, Type: "ManyToMany", From: from, To: to, Rows: pairs));
        }

        foreach (var candidate in archiveCandidates.OrderBy(c => c.LogicalName, StringComparer.Ordinal))
        {
            if (maps.BySource(candidate.LogicalName) is not null || target.GetTable(candidate.LogicalName) is not null) continue;
            var archive = ArchiveNames.Table(candidate.LogicalName);
            if (target.GetTable(archive) is not null) continue;
            components.Add(new PlanComponent(PlanKind.Archive, candidate.LogicalName, Source: candidate.LogicalName, Target: archive, Rows: candidate.Records));
        }

        var prefixes = components.Where(c => c.Kind != PlanKind.Archive).Select(c => PrefixOf(c.Kind is PlanKind.StatusReason or PlanKind.OptionValue ? c.Column ?? c.Name : c.Name))
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var publishers = schema.Publishers.Where(p => prefixes.Contains(p.Prefix))
            .Select(p => new PlanPublisher(p.UniqueName, p.Prefix, p.OptionValuePrefix, targetPublishers.Contains(p.UniqueName))).ToList();
        return new MigrationPlan(package, targetInfo, mapNames, publishers, components, blocking);
    }

    /// <summary>The prefix of a customer component's name (before its first <c>_</c>), null for a name without one.</summary>
    public static string? PrefixOf(string name) => name.IndexOf('_') is > 0 and var underscore ? name[..underscore] : null;

    /// <summary>
    /// Where a source column lands after the maps: its own table and name, the target table for a carried custom column of a renamed table,
    /// the column the map lists; (null, null) for a column the map drops or a renamed table's column that is not carried.
    /// </summary>
    private static (string? Table, string? Column) TargetOf(MapSet maps, string table, string column)
    {
        if (maps.BySource(table) is not { } map) return (table, column);
        if (map.Columns.TryGetValue(column, out var mapped)) return mapped.Drop ? (null, null) : (map.Target, mapped.Target);
        return map.IsRenamed && !map.CarryCustomColumns ? (null, null) : (map.Target, column);
    }

    private static bool Compatible(SourceSchemaColumn source, ColumnDefinition target)
    {
        var type = TargetShape(target);
        if (source.Type == "MultiSelectPicklist") return type == "MultiSelectPicklist";
        if (!string.Equals(source.Type, type, StringComparison.Ordinal)) return false;
        if (source.Type is "String" or "Memo" && (int?)source.Metadata["MaxLength"] is { } length
            && (target as TextColumn)?.MaxLength is { } textMax && textMax < length) return false;
        if (source.Type is "Memo" && (int?)source.Metadata["MaxLength"] is { } memoLength && (target as MemoColumn)?.MaxLength is { } memoMax && memoMax < memoLength) return false;
        if (source.Type is "Lookup" or "Customer" && target is LookupColumn lookup
            && source.Metadata["Targets"] is JsonArray targets && targets.Select(t => (string?)t).Any(t => t is not null && lookup.Targets?.Contains(t) != true)) return false;
        return true;
    }

    private static string TargetShape(ColumnDefinition c) =>
        c.AttributeTypeName?.Value == "MultiSelectPicklistType" ? "MultiSelectPicklist" : c.AttributeType?.ToString() ?? "";

    private static string? LabelOf(LabelSet? label) =>
        label?.LocalizedLabels?.FirstOrDefault(l => l.LanguageCode == 1033)?.Label ?? label?.UserLocalizedLabel?.Label ?? label?.LocalizedLabels?.FirstOrDefault()?.Label;
}
