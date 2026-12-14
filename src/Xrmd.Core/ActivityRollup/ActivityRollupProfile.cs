using System.Security.Cryptography;
using System.Text.Json;
using Xrmd.Core.Errors;

namespace Xrmd.Core.ActivityRollup;

/// <summary>The direction an edge of a rollup path is followed (X.19a): from the one side to the many side, or back.</summary>
public enum RollupDirection
{
    /// <summary>From the referenced (one) record to the records that reference it.</summary>
    ToMany,

    /// <summary>From a record to the one record its lookup points at.</summary>
    ToOne,
}

/// <summary>The depth of a rollup (X.19a): the root's own activities, one edge, or bounded longer paths.</summary>
public enum RollupMode
{
    /// <summary>Only the activities regarding the root record.</summary>
    Direct,

    /// <summary>The root and the records one edge away.</summary>
    Related,

    /// <summary>The root and the records reached by paths up to the profile's <c>maxDepth</c>.</summary>
    Extended,
}

/// <summary>One step of a rollup path: a one-to-many relationship by schema name and, when it is ambiguous, the direction.</summary>
/// <param name="Relationship">The schema name of the one-to-many relationship.</param>
/// <param name="Direction">Required in the file only when both sides of the relationship are the same table; otherwise null (inferred).</param>
public sealed record RollupEdge(string Relationship, RollupDirection? Direction);

/// <summary>
/// An activity rollup profile (plan X.19a): the paths a solution maker allows from a root table, the modes and the limits.
/// Read from the JSON web resources named by the setting <c>xrmverse_ActivityRollupProfiles</c>.
/// </summary>
/// <param name="Name">The profile name, unique in its file.</param>
/// <param name="Version">The profile version, 1 or more.</param>
/// <param name="RootTable">The logical name of the table the profile starts from.</param>
/// <param name="AllowedModes">The modes the profile allows (all three by default).</param>
/// <param name="Paths">The paths, each a non-empty list of edges, none longer than <paramref name="MaxDepth"/>.</param>
/// <param name="MaxDepth">1 to 5 (default 3).</param>
/// <param name="MaxRelatedRecords">1 to 5000 (default 500).</param>
/// <param name="MaxPageSize">1 to 250 (default 100).</param>
/// <param name="Hash">Lowercase hex SHA-256 of the profile's canonical JSON (defaults filled in, no whitespace).</param>
public sealed record ActivityRollupProfile(
    string Name,
    int Version,
    string RootTable,
    IReadOnlySet<RollupMode> AllowedModes,
    IReadOnlyList<IReadOnlyList<RollupEdge>> Paths,
    int MaxDepth,
    int MaxRelatedRecords,
    int MaxPageSize,
    string Hash)
{
    private const int DefaultMaxDepth = 3, DefaultMaxRelatedRecords = 500, DefaultMaxPageSize = 100;

    /// <summary>
    /// Parses the content of one profile web resource. Every problem is a 400 with the T-BadResource text.
    /// </summary>
    /// <param name="resourceName">The web resource name, for the message.</param>
    /// <param name="json">The UTF-8 file content as text.</param>
    /// <exception cref="XrmdFaultException">400: malformed JSON, an unknown, missing or repeated property, a value out of range, a duplicate name, a path longer than <c>maxDepth</c>.</exception>
    public static IReadOnlyList<ActivityRollupProfile> ParseFile(string resourceName, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
            return ParseRoot(doc.RootElement);
        }
        catch (JsonException e)
        {
            throw BadResource(resourceName, "it is not valid JSON (" + e.Message + ")");
        }
        catch (ProfileFileException e)
        {
            throw BadResource(resourceName, e.Message);
        }
    }

    private static XrmdFaultException BadResource(string resource, string reason) => XrmdFaultException.InvalidArgument(
        $"Web resource '{resource}' of the setting xrmverse_ActivityRollupProfiles is not a valid activity rollup profile file: {reason}.");

    private sealed class ProfileFileException(string message) : Exception(message);

    private static IReadOnlyList<ActivityRollupProfile> ParseRoot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new ProfileFileException("the file must be a JSON object with a 'profiles' array");
        JsonElement? profiles = null;
        foreach (var p in root.EnumerateObject())
        {
            if (p.Name != "profiles") throw new ProfileFileException($"unknown property '{p.Name}'");
            // X.19a final review m1: a key given twice is refused, as in a profile (JsonDocument keeps both).
            if (profiles is not null) throw new ProfileFileException("the property 'profiles' appears twice in the file");
            profiles = p.Value;
        }
        if (profiles is not { ValueKind: JsonValueKind.Array } array) throw new ProfileFileException("'profiles' must be an array");

        var result = new List<ActivityRollupProfile>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in array.EnumerateArray())
        {
            var profile = ParseProfile(element);
            if (!names.Add(profile.Name)) throw new ProfileFileException($"the profile name '{profile.Name}' is used twice");
            result.Add(profile);
        }
        return result;
    }

    private static ActivityRollupProfile ParseProfile(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) throw new ProfileFileException("each profile must be a JSON object");
        string? name = null, rootTable = null;
        int? version = null;
        int maxDepth = DefaultMaxDepth, maxRelated = DefaultMaxRelatedRecords, maxPage = DefaultMaxPageSize;
        HashSet<RollupMode> modes = [RollupMode.Direct, RollupMode.Related, RollupMode.Extended];
        var paths = new List<IReadOnlyList<RollupEdge>>();
        JsonElement? pathsElement = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in e.EnumerateObject())
        {
            if (!seen.Add(p.Name)) throw new ProfileFileException($"the property '{p.Name}' appears twice in a profile");
            switch (p.Name)
            {
                case "name": name = RequiredString(p.Value, "name"); break;
                case "rootTable": rootTable = RequiredString(p.Value, "rootTable"); break;
                case "version": version = Int(p.Value, "version", 1, int.MaxValue); break;
                case "allowedModes": modes = ParseModes(p.Value); break;
                case "paths": pathsElement = p.Value; break;
                case "maxDepth": maxDepth = Int(p.Value, "maxDepth", 1, 5); break;
                case "maxRelatedRecords": maxRelated = Int(p.Value, "maxRelatedRecords", 1, 5000); break;
                case "maxPageSize": maxPage = Int(p.Value, "maxPageSize", 1, 250); break;
                default: throw new ProfileFileException($"unknown property '{p.Name}' in a profile");
            }
        }
        if (name is null) throw new ProfileFileException("a profile has no 'name'");
        if (rootTable is null) throw new ProfileFileException($"profile '{name}' has no 'rootTable'");
        if (version is null) throw new ProfileFileException($"profile '{name}' has no 'version'");
        if (pathsElement is { } pe)
        {
            if (pe.ValueKind != JsonValueKind.Array) throw new ProfileFileException($"'paths' of profile '{name}' must be an array");
            foreach (var path in pe.EnumerateArray()) paths.Add(ParsePath(path, name, maxDepth));
        }

        var orderedModes = modes.OrderBy(m => (int)m).ToArray();
        return new ActivityRollupProfile(name, version.Value, rootTable, orderedModes.ToHashSet(), paths, maxDepth, maxRelated, maxPage,
            ComputeHash(name, version.Value, rootTable, orderedModes, paths, maxDepth, maxRelated, maxPage));
    }

    private static string RequiredString(JsonElement v, string property)
    {
        if (v.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(v.GetString()))
            throw new ProfileFileException($"'{property}' must be a non-empty string");
        return v.GetString()!;
    }

    private static int Int(JsonElement v, string property, int min, int max)
    {
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n) || n < min || n > max)
            throw new ProfileFileException(max == int.MaxValue
                ? $"'{property}' must be an integer of {min} or more"
                : $"'{property}' must be an integer from {min} to {max}");
        return n;
    }

    private static HashSet<RollupMode> ParseModes(JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Array) throw new ProfileFileException("'allowedModes' must be an array");
        var set = new HashSet<RollupMode>();
        foreach (var m in v.EnumerateArray())
        {
            var text = m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            RollupMode mode = text switch
            {
                "Direct" => RollupMode.Direct,
                "Related" => RollupMode.Related,
                "Extended" => RollupMode.Extended,
                _ => throw new ProfileFileException("'allowedModes' holds only \"Direct\", \"Related\" and \"Extended\""),
            };
            set.Add(mode);
        }
        if (set.Count == 0) throw new ProfileFileException("'allowedModes' must not be empty");
        return set;
    }

    private static IReadOnlyList<RollupEdge> ParsePath(JsonElement path, string profile, int maxDepth)
    {
        if (path.ValueKind != JsonValueKind.Array) throw new ProfileFileException($"each path of profile '{profile}' must be an array of edges");
        var edges = new List<RollupEdge>();
        foreach (var edge in path.EnumerateArray())
        {
            if (edge.ValueKind != JsonValueKind.Object) throw new ProfileFileException($"each edge of profile '{profile}' must be a JSON object");
            string? relationship = null;
            RollupDirection? direction = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in edge.EnumerateObject())
            {
                if (!seen.Add(p.Name))
                    throw new ProfileFileException($"the property '{p.Name}' appears twice in an edge of profile '{profile}'");
                switch (p.Name)
                {
                    case "relationship": relationship = RequiredString(p.Value, "relationship"); break;
                    case "direction":
                        direction = (p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null) switch
                        {
                            "toMany" => RollupDirection.ToMany,
                            "toOne" => RollupDirection.ToOne,
                            _ => throw new ProfileFileException("'direction' must be \"toMany\" or \"toOne\""),
                        };
                        break;
                    default: throw new ProfileFileException($"unknown property '{p.Name}' in an edge of profile '{profile}'");
                }
            }
            if (relationship is null) throw new ProfileFileException($"an edge of profile '{profile}' has no 'relationship'");
            edges.Add(new RollupEdge(relationship, direction));
        }
        if (edges.Count == 0) throw new ProfileFileException($"a path of profile '{profile}' is empty");
        if (edges.Count > maxDepth)
            throw new ProfileFileException($"a path of profile '{profile}' has {edges.Count} edges, more than its maxDepth {maxDepth}");
        return edges;
    }

    private static string ComputeHash(string name, int version, string rootTable, RollupMode[] modes,
        IReadOnlyList<IReadOnlyList<RollupEdge>> paths, int maxDepth, int maxRelated, int maxPage)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteString("name", name);
            w.WriteNumber("version", version);
            w.WriteString("rootTable", rootTable);
            w.WriteStartArray("allowedModes");
            foreach (var m in modes) w.WriteStringValue(m.ToString());
            w.WriteEndArray();
            w.WriteStartArray("paths");
            foreach (var path in paths)
            {
                w.WriteStartArray();
                foreach (var edge in path)
                {
                    w.WriteStartObject();
                    w.WriteString("relationship", edge.Relationship);
                    if (edge.Direction is { } d) w.WriteString("direction", d == RollupDirection.ToMany ? "toMany" : "toOne");
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            w.WriteEndArray();
            w.WriteNumber("maxDepth", maxDepth);
            w.WriteNumber("maxRelatedRecords", maxRelated);
            w.WriteNumber("maxPageSize", maxPage);
            w.WriteEndObject();
        }
        return Convert.ToHexString(SHA256.HashData(stream.ToArray())).ToLowerInvariant();
    }
}
