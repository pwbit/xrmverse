using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Xrmd.Schema.Apps;

/// <summary>
/// <c>app.lock</c> (X.15c): the digests of the components of the last import (or sync) of an app definition, next to <c>app.yaml</c>:
/// <c>{ "version": 1, "solution": "…", "organization": "&lt;host[:port]&gt;", "organizationId": "&lt;guid&gt;", "components": { "&lt;key&gt;": "sha256:…" } }</c>.
/// The organization's identity is <c>organizationId</c> (<c>WhoAmI</c>'s <c>OrganizationId</c>); <c>organization</c>, the host it was reached at,
/// only names it in messages. Keys are sorted ordinally, two-space indent, one trailing newline. It holds no secret and no record data.
/// </summary>
public sealed record AppLock(string Solution, string Organization, Guid OrganizationId, IReadOnlyDictionary<string, string> Components)
{
    private static readonly string[] Keys = ["version", "solution", "organization", "organizationId", "components"];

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
            writer.WriteString("organization", Organization);
            writer.WriteString("organizationId", OrganizationId.ToString("D"));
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
        foreach (var missing in Keys.Where(k => !seen.Contains(k))) throw Error($"app.lock has no '{missing}'", bytes, 0);
        return new AppLock(solution!, organization!, organizationId, components!);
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
