using Xrmd.Migration.Packaging;
using Xrmd.Migration.Records;

namespace Xrmd.Admin.Migration.Planning;

/// <summary>
/// How many rows of a package need each component of its source schema (migration scenarios spec §5.2): rows per table, rows holding a
/// value per column, rows holding each option or status value, and pairs per N:N relationship.
/// </summary>
public sealed record PlanRows(IReadOnlyDictionary<string, long> Tables, IReadOnlyDictionary<(string Table, string Column), long> Columns,
    IReadOnlyDictionary<(string Table, string Column, int Value), long> Values, IReadOnlyDictionary<string, long> Pairs)
{
    public long TableRows(string table) => Tables.GetValueOrDefault(table);

    public long ColumnRows(string table, string column) => Columns.GetValueOrDefault((table, column));

    public long ValueRows(string table, string column, int value) => Values.GetValueOrDefault((table, column, value));

    /// <summary>
    /// Counts the rows of <paramref name="package"/>: the tables and pairs from the manifest, the columns and values by reading the chunks of
    /// the tables <paramref name="schema"/> names (one pass per table). Always under the source's names, as exported: the package's
    /// translator (maps, declined components) is set aside while it counts.
    /// </summary>
    public static async Task<PlanRows> CountAsync(PackageReader package, SourceSchema schema, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(schema);
        var manifest = package.RawManifest;
        var tables = manifest.Tables.ToDictionary(t => t.LogicalName, t => t.Records, StringComparer.Ordinal);
        var pairs = manifest.Relationships.ToDictionary(r => r.SchemaName, r => r.Pairs, StringComparer.Ordinal);
        var columns = new Dictionary<(string, string), long>();
        var values = new Dictionary<(string, string, int), long>();
        var wanted = schema.Columns.Select(c => c.Table).Concat(schema.OptionValues.Select(v => v.Table)).Concat(schema.StatusValues.Select(v => v.Table))
            .ToHashSet(StringComparer.Ordinal);
        var translator = package.Translator;
        package.Translator = null;
        try
        {
            foreach (var table in manifest.Tables.Where(t => wanted.Contains(t.LogicalName)))
                await foreach (var record in ChunkReader.ReadAsync(package, table.Chunks, ct))
                    foreach (var (column, value) in record.Values)
                    {
                        if (value is NullValue) continue;
                        Add(columns, (table.LogicalName, column));
                        if (value is OptionValue o) Add(values, (table.LogicalName, column, o.Value));
                        else if (value is OptionsValue many)
                            foreach (var v in many.Values) Add(values, (table.LogicalName, column, v));
                    }
        }
        finally
        {
            package.Translator = translator;
        }
        return new PlanRows(tables, columns, values, pairs);

        static void Add<TKey>(Dictionary<TKey, long> counts, TKey key) where TKey : notnull => counts[key] = counts.GetValueOrDefault(key) + 1;
    }
}
