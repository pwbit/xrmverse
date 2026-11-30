using Xrmd.Migration.Mapping;
using Xrmd.Migration.Packaging;
using Xrmd.Migration.Records;

namespace Xrmd.Migration.Planning;

/// <summary>
/// Shows a data-only package without what the plan declines (migration scenarios spec §5.4), after the maps' translation (the plan names
/// the target's tables and columns): a declined table or archive leaves the manifest, a declined N:N its relationships, a declined
/// column its rows, and a declined option value or status reason the rows' value of that column (the organization lacks it).
/// </summary>
public sealed class PlanPackageTranslator : IPackageTranslator
{
    private readonly IPackageTranslator? _inner;
    private readonly HashSet<string> _tables = new(StringComparer.Ordinal);
    private readonly HashSet<string> _relationships = new(StringComparer.Ordinal);
    private readonly HashSet<(string Table, string Column)> _columns = [];
    private readonly HashSet<(string Table, string Column, int Value)> _values = [];

    /// <param name="inner">The maps' translator, applied first; null without maps.</param>
    /// <param name="plan">The plan as the run applies it (<see cref="MigrationPlan.Effective"/>).</param>
    public PlanPackageTranslator(IPackageTranslator? inner, MigrationPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        _inner = inner;
        foreach (var c in plan.Components.Where(c => c.Create == false))
        {
            switch (c.Kind)
            {
                case PlanKind.Table: _tables.Add(c.Name); break;
                case PlanKind.Archive: _tables.Add(c.Source ?? c.Name); break;
                case PlanKind.Relationship: _relationships.Add(c.Name); break;
                case PlanKind.Column: _columns.Add((c.Table!, c.Name)); break;
                case PlanKind.OptionValue: _values.Add((c.Table!, c.Column!, c.Value!.Value)); break;
                case PlanKind.StatusReason: _values.Add((c.Table!, "statuscode", c.Value!.Value)); break;
            }
        }
    }

    public PackageManifest TranslateManifest(PackageManifest raw)
    {
        var manifest = _inner?.TranslateManifest(raw) ?? raw;
        return manifest with
        {
            Tables = [.. manifest.Tables.Where(t => !_tables.Contains(t.LogicalName))],
            Relationships = [.. manifest.Relationships.Where(r => !_relationships.Contains(r.SchemaName))],
        };
    }

    public MigrationRecord Translate(string chunkPath, MigrationRecord record)
    {
        var translated = _inner?.Translate(chunkPath, record) ?? record;
        var parts = chunkPath.Split('/');
        if (parts.Length < 3 || parts[0] is not ("data" or "security") || (_columns.Count == 0 && _values.Count == 0)) return translated;
        var table = _inner is MapPackageTranslator map ? map.Records.TableOf(parts[1]) : parts[1];
        var values = new Dictionary<string, MigrationValue>(StringComparer.Ordinal);
        var changed = false;
        foreach (var (column, value) in translated.Values)
        {
            if (_columns.Contains((table, column)) || (value is OptionValue o && _values.Contains((table, column, o.Value))))
            {
                changed = true;
                continue;
            }
            if (value is OptionsValue many && many.Values.Any(v => _values.Contains((table, column, v))))
            {
                changed = true;
                // A multi-select value keeps the options the organization has; a list of declined options only is left out.
                var kept = many.Values.Where(v => !_values.Contains((table, column, v))).ToList();
                if (kept.Count > 0) values[column] = new OptionsValue(kept);
                continue;
            }
            values[column] = value;
        }
        return changed ? translated with { Values = values } : translated;
    }
}
