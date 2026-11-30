using System.Text.Json.Nodes;
using Xrmd.Migration.Packaging;
using Xrmd.Migration.Source;

namespace Xrmd.Admin.Migration.Planning;

/// <summary>A table of <c>schema/source.json</c>: its Web API metadata.</summary>
public sealed record SourceSchemaTable(string Table, JsonObject Metadata);

/// <summary>A column of <c>schema/source.json</c>, with the 1:N relationship of a lookup.</summary>
public sealed record SourceSchemaColumn(string Table, string Column, string Type, JsonObject Metadata, JsonObject? Relationship);

/// <summary>An N:N relationship of <c>schema/source.json</c>.</summary>
public sealed record SourceSchemaRelationship(string SchemaName, JsonObject Metadata)
{
    public string? Entity1 => (string?)Metadata["Entity1LogicalName"];
    public string? Entity2 => (string?)Metadata["Entity2LogicalName"];
}

/// <summary>An option or status value of <c>schema/source.json</c> for a column the source schema does not list (a standard column).</summary>
public sealed record SourceSchemaValue(string Table, string Column, int Value, int? State, string? OptionSet, JsonObject Metadata);

/// <summary>
/// The custom schema of a data-only package (migration scenarios spec §5.1): the tables, columns, N:N relationships, option and status values
/// of the source that are custom, in the source's Web API metadata, and the publishers of their prefixes.
/// </summary>
public sealed record SourceSchema(IReadOnlyList<SourceSchemaTable> Tables, IReadOnlyList<SourceSchemaColumn> Columns,
    IReadOnlyList<SourceSchemaRelationship> Relationships, IReadOnlyList<SourceSchemaValue> OptionValues, IReadOnlyList<SourceSchemaValue> StatusValues,
    IReadOnlyList<SourcePublisher> Publishers)
{
    public static SourceSchema Empty { get; } = new([], [], [], [], [], []);

    /// <summary>Reads <see cref="SchemaDelta.SourcePath"/>; <see cref="Empty"/> when the package has none.</summary>
    public static async Task<SourceSchema> LoadAsync(PackageReader package, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (!package.Manifest.Entries.Any(e => e.Path == SchemaDelta.SourcePath)) return Empty;
        JsonObject root;
        await using (var entry = package.OpenEntry(SchemaDelta.SourcePath))
            root = (await JsonNode.ParseAsync(entry, cancellationToken: ct))?.AsObject() ?? [];
        IEnumerable<JsonObject> Items(string key) => root[key] is JsonArray a ? a.OfType<JsonObject>() : [];
        static JsonObject Meta(JsonObject item) => item["metadata"] as JsonObject ?? [];
        return new SourceSchema(
            [.. Items("tables").Select(i => new SourceSchemaTable((string)i["table"]!, Meta(i)))],
            [.. Items("columns").Select(i => new SourceSchemaColumn((string)i["table"]!, (string)i["column"]!, (string?)i["type"] ?? "", Meta(i), i["relationship"] as JsonObject))],
            [.. Items("relationships").Select(i => new SourceSchemaRelationship((string)i["schemaName"]!, Meta(i)))],
            [.. Items("optionValues").Select(i => Value(i))],
            [.. Items("statusValues").Select(i => Value(i))],
            [.. Items("publishers").Select(p => new SourcePublisher((string?)p["uniqueName"] ?? "", (string?)p["prefix"] ?? "", (int?)p["optionValuePrefix"] ?? 0,
                (string?)p["friendlyName"] ?? ""))]);

        static SourceSchemaValue Value(JsonObject i) =>
            new((string)i["table"]!, (string)i["column"]!, (int)i["value"]!, (int?)i["state"], (string?)i["optionSet"], Meta(i));
    }

    /// <summary>The label of an option's or status value's metadata in English (1033), else the first one.</summary>
    public static string? LabelOf(JsonObject? option)
    {
        if (option?["Label"]?["LocalizedLabels"] is not JsonArray labels) return null;
        var all = labels.OfType<JsonObject>().ToList();
        return (string?)(all.FirstOrDefault(l => (int?)l["LanguageCode"] == 1033) ?? all.FirstOrDefault())?["Label"];
    }
}
