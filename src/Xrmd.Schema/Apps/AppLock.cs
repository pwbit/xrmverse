using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Xrmd.Schema.Apps;

/// <summary>
/// <c>app.lock</c> (X.15c): the digests of the components of the last import (or sync) of an app definition, next to <c>app.yaml</c>:
/// <c>{ "version": 1, "solution": "…", "organization": "&lt;host[:port]&gt;", "organizationId": "&lt;guid&gt;", "components": { "&lt;key&gt;": "sha256:…" } }</c>.
/// The organization's identity is <c>organizationId</c> (<c>WhoAmI</c>'s <c>OrganizationId</c>); <c>organization</c>, the host it was reached at,
/// only names it in messages. Keys are sorted ordinally, two-space indent, one trailing newline. It holds no secret and no record data.
/// </summary>
/// <remarks>
/// Two optional keys (X.17c) are written by the server for a Git-connected solution, so that <c>solution build --verify-folder</c> applies rule R6 offline
/// as the server did: <c>excused</c>, the keys of the components the describer keeps or rewrites (the definition cannot hold them), and <c>snapshot</c>,
/// the organization facts the definition resolved against (<c>tables</c>, <c>roles</c>) when it names existing tables or references. A lock without them reads as before.
/// </remarks>
public sealed record AppLock(string Solution, string Organization, Guid OrganizationId, IReadOnlyDictionary<string, string> Components)
{
    private static readonly string[] Required = ["version", "solution", "organization", "organizationId", "components"];
    private static readonly string[] Keys = [.. Required, "excused", "snapshot"];

    private static readonly JsonSerializerOptions SnapshotOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The keys of the components the definition cannot hold (kept or rewritten by the describer), ordinal order; null when the lock does not record them.</summary>
    public IReadOnlyList<string>? Excused { get; init; }

    /// <summary>The organization facts (tables and roles; no solution) the definition was resolved against; null when the lock does not record them.</summary>
    public OrgSnapshot? Snapshot { get; init; }

    private sealed record SnapshotShape(IReadOnlyList<OrgTable> Tables, IReadOnlyList<OrgRole> Roles);

    /// <summary>The lock file's text (the caller writes it as UTF-8 without a byte order mark).</summary>
    public string Write()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, IndentSize = 2, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("components");
            foreach (var (key, digest) in Components.OrderBy(c => c.Key, StringComparer.Ordinal)) writer.WriteString(key, digest);
            writer.WriteEndObject();
            if (Excused is not null)
            {
                writer.WriteStartArray("excused");
                foreach (var key in Excused.Order(StringComparer.Ordinal)) writer.WriteStringValue(key);
                writer.WriteEndArray();
            }
            writer.WriteString("organization", Organization);
            writer.WriteString("organizationId", OrganizationId.ToString("D"));
            if (Snapshot is not null)
            {
                writer.WritePropertyName("snapshot");
                var tables = Snapshot.Tables.Values.OrderBy(t => t.LogicalName, StringComparer.Ordinal)
                    .Select(t => t with { Columns = new SortedDictionary<string, OrgColumn>(t.Columns.ToDictionary(c => c.Key, c => c.Value), StringComparer.Ordinal) }).ToList();
                JsonSerializer.Serialize(writer, new SnapshotShape(tables, Snapshot.Roles.OrderBy(r => r.Name, StringComparer.Ordinal).ThenBy(r => r.Id).ToList()), SnapshotOptions);
            }
            writer.WriteString("solution", Solution);
            writer.WriteNumber("version", 1);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    /// <summary>Reads a lock file strictly: an unknown key, a <c>version</c> other than 1 or a wrong shape is an <see cref="AppDefinitionException"/> with line and column.</summary>
    public static AppLock Read(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var bytes = Encoding.UTF8.GetBytes(json);
        try
        {
            return Parse(bytes);
        }
        catch (JsonException ex)
        {
            throw new AppDefinitionException("app.lock is not valid JSON: " + ex.Message, (ex.LineNumber ?? 0) + 1, (ex.BytePositionInLine ?? 0) + 1, ex);
        }
    }

    private static AppLock Parse(byte[] bytes)
    {
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        string? solution = null, organization = null;
        var organizationId = Guid.Empty;
        Dictionary<string, string>? components = null;
        List<string>? excused = null;
        OrgSnapshot? snapshot = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Expect(ref reader, bytes, JsonTokenType.StartObject, "an object");
        while (Next(ref reader, bytes) && reader.TokenType == JsonTokenType.PropertyName)
        {
            var key = reader.GetString()!;
            var at = reader.TokenStartIndex;
            if (!Keys.Contains(key)) throw Error($"app.lock has the unknown key '{key}'", bytes, at);
            if (!seen.Add(key)) throw Error($"app.lock has the key '{key}' twice", bytes, at);
            switch (key)
            {
                case "version":
                    Expect(ref reader, bytes, JsonTokenType.Number, "the number 1");
                    if (!reader.TryGetInt32(out var v) || v != 1) throw Error($"app.lock has the version {Encoding.UTF8.GetString(reader.ValueSpan)}; only version 1 is supported", bytes, reader.TokenStartIndex);
                    break;
                case "solution":
                    Expect(ref reader, bytes, JsonTokenType.String, "a string");
                    solution = reader.GetString();
                    break;
                case "organization":
                    Expect(ref reader, bytes, JsonTokenType.String, "a string");
                    organization = reader.GetString();
                    break;
                case "organizationId":
                    Expect(ref reader, bytes, JsonTokenType.String, "a string");
                    if (!Guid.TryParseExact(reader.GetString(), "D", out organizationId))
                        throw Error($"app.lock has the organizationId '{reader.GetString()}', which is not a GUID", bytes, reader.TokenStartIndex);
                    break;
                case "excused":
                    Expect(ref reader, bytes, JsonTokenType.StartArray, "an array of component keys");
                    excused = [];
                    while (Next(ref reader, bytes) && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType != JsonTokenType.String) throw Error("app.lock expects a component key (a string) here", bytes, reader.TokenStartIndex);
                        excused.Add(reader.GetString()!);
                    }
                    break;
                case "snapshot":
                    Next(ref reader, bytes);
                    var snapshotAt = reader.TokenStartIndex;
                    if (reader.TokenType != JsonTokenType.StartObject) throw Error("app.lock expects an object for the snapshot", bytes, snapshotAt);
                    SnapshotShape? shape;
                    try
                    {
                        shape = JsonSerializer.Deserialize<SnapshotShape>(ref reader, SnapshotOptions);
                    }
                    catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
                    {
                        throw Error("app.lock has a snapshot of the wrong shape: " + ex.Message, bytes, snapshotAt);
                    }
                    snapshot = SnapshotOf(shape, bytes, snapshotAt);
                    break;
                default:
                    Expect(ref reader, bytes, JsonTokenType.StartObject, "an object");
                    components = new Dictionary<string, string>(StringComparer.Ordinal);
                    while (Next(ref reader, bytes) && reader.TokenType == JsonTokenType.PropertyName)
                    {
                        var component = reader.GetString()!;
                        var start = reader.TokenStartIndex;
                        Expect(ref reader, bytes, JsonTokenType.String, "a digest string");
                        if (!components.TryAdd(component, reader.GetString()!)) throw Error($"app.lock has the component '{component}' twice", bytes, start);
                    }
                    break;
            }
        }
        if (reader.TokenType != JsonTokenType.EndObject) throw Error("app.lock expects a key or the end of the object here", bytes, reader.TokenStartIndex);
        if (reader.Read()) throw Error("app.lock has content after its object", bytes, reader.TokenStartIndex);
        foreach (var missing in Required.Where(k => !seen.Contains(k))) throw Error($"app.lock has no '{missing}'", bytes, 0);
        return new AppLock(solution!, organization!, organizationId, components!) { Excused = excused, Snapshot = snapshot };
    }

    /// <summary>
    /// The snapshot of a lock checked for the shape the server writes (final review M4): a hand-edited lock with a missing list, a null entry, a
    /// missing name or a table or column named twice is an <see cref="AppDefinitionException"/> at the snapshot, never another exception.
    /// </summary>
    private static OrgSnapshot SnapshotOf(SnapshotShape? shape, byte[] bytes, long at)
    {
        AppDefinitionException Bad(string what) => Error("app.lock has a snapshot of the wrong shape: " + what, bytes, at);
        if (shape is null) throw Bad("it is null");
        if (shape.Tables is null) throw Bad("'tables' is missing");
        if (shape.Roles is null) throw Bad("'roles' is missing");
        var tables = new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in shape.Tables)
        {
            if (table is null) throw Bad("a table is null");
            if (string.IsNullOrEmpty(table.LogicalName)) throw Bad("a table has no 'logicalName'");
            var name = table.LogicalName;
            if (table.SchemaName is null || table.DisplayName is null || table.OwnershipType is null || table.PrimaryIdAttribute is null
                || table.PrimaryNameAttribute is null || table.EntitySetName is null)
                throw Bad($"the table '{name}' lacks one of 'schemaName', 'displayName', 'ownershipType', 'primaryIdAttribute', 'primaryNameAttribute', 'entitySetName'");
            if (table.Columns is null || table.OneToMany is null || table.Views is null) throw Bad($"the table '{name}' lacks one of 'columns', 'oneToMany', 'views'");
            var columns = new Dictionary<string, OrgColumn>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, column) in table.Columns)
            {
                if (column is null || string.IsNullOrEmpty(column.LogicalName) || column.SchemaName is null || column.Type is null || column.Targets is null
                    || column.Targets.Any(t => t is null))
                    throw Bad($"the column '{key}' of the table '{name}' lacks one of 'logicalName', 'schemaName', 'type', 'targets'");
                if (!columns.TryAdd(key, column)) throw Bad($"the table '{name}' has the column '{key}' twice");
            }
            if (table.OneToMany.Any(r => r is null || r.SchemaName is null || r.ReferencedTable is null || r.ReferencingTable is null || r.ReferencingColumn is null))
                throw Bad($"a relationship of the table '{name}' is incomplete");
            if (table.Views.Any(v => v is null || v.Name is null)) throw Bad($"a view of the table '{name}' is incomplete");
            if (!tables.TryAdd(name, table with { Columns = columns })) throw Bad($"the table '{name}' is there twice");
        }
        if (shape.Roles.Any(r => r is null || r.Name is null)) throw Bad("a role is incomplete");
        return new OrgSnapshot(tables, shape.Roles, null);
    }

    private static bool Next(ref Utf8JsonReader reader, byte[] bytes)
    {
        if (!reader.Read()) throw Error("app.lock ends early", bytes, bytes.Length);
        return true;
    }

    private static void Expect(ref Utf8JsonReader reader, byte[] bytes, JsonTokenType type, string what)
    {
        Next(ref reader, bytes);
        if (reader.TokenType != type) throw Error($"app.lock expects {what} here", bytes, reader.TokenStartIndex);
    }

    private static AppDefinitionException Error(string message, byte[] bytes, long index)
    {
        long line = 1, column = 1;
        for (var i = 0; i < index && i < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'\n') { line++; column = 1; }
            else if ((bytes[i] & 0xC0) != 0x80) column++;
        }
        return new AppDefinitionException(message, line, column);
    }
}
