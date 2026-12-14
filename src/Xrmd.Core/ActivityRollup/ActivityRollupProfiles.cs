using System.Data;
using System.Text;
using System.Text.Json;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;

namespace Xrmd.Core.ActivityRollup;

/// <summary>
/// One edge of a rollup path resolved against the metadata (plan X.19a): the table the walk leaves, the table it reaches and the
/// two columns the query matches. For <see cref="RollupDirection.ToMany"/>, <paramref name="FromColumn"/> is the referenced attribute
/// (the primary key) and <paramref name="ToColumn"/> the referencing lookup; for <see cref="RollupDirection.ToOne"/>, the lookup on
/// <paramref name="FromTable"/> and the key of <paramref name="ToTable"/>. Table names are logical names (lower case).
/// </summary>
public sealed record ResolvedEdge(string Relationship, string FromTable, string ToTable, string FromColumn, string ToColumn);

/// <summary>
/// Resolves an activity rollup profile by name (plan X.19a): reads the environment value of the setting
/// <see cref="AppModuleSchema.ActivityRollupProfiles"/> (the <c>organizationsetting</c> value, else the definition's default, as
/// <c>EmailSendPolicy</c> reads its setting), the JSON web resources it names, finds the profile and resolves each edge of each
/// path against <see cref="IMetadataStore"/>. Every problem is a 400 with the plan's own text.
/// </summary>
public static class ActivityRollupProfiles
{
    private const string SettingValueResource = "(setting value)";

    /// <summary>Resolves <paramref name="profileName"/> for a root record of <paramref name="rootTable"/>.</summary>
    /// <exception cref="XrmdFaultException">400: T-NoProfile (no value, or no file defines the name), T-BadResource (the value is not a
    /// JSON array of names, a resource is missing or invalid, or two files define one name), T-RootTable, T-BadProfile (an edge is unknown,
    /// many-to-many, does not continue the path, is self-referential without a direction, contradicts the tables, or references a column other than the primary key).</exception>
    public static async Task<(ActivityRollupProfile Profile, IReadOnlyList<IReadOnlyList<ResolvedEdge>> Paths)> ResolveAsync(
        DataSession s, IMetadataStore store, string profileName, string rootTable, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrEmpty(profileName);
        ArgumentException.ThrowIfNullOrEmpty(rootTable);

        var resources = ParseNames(await ReadSettingValueAsync(s, ct));
        ActivityRollupProfile? found = null;
        var definedIn = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var resource in resources)
        {
            var content = await ReadResourceAsync(s, resource, ct);
            foreach (var profile in ActivityRollupProfile.ParseFile(resource, content))
            {
                if (definedIn.TryGetValue(profile.Name, out var first))
                    throw BadResource(resource, $"the profile name '{profile.Name}' is already defined by the web resource '{first}'");
                definedIn[profile.Name] = resource;
                if (profile.Name == profileName) found = profile;
            }
        }
        if (found is null)
            throw XrmdFaultException.InvalidArgument(
                $"Profile '{profileName}' is not defined in the web resources of the setting {AppModuleSchema.ActivityRollupProfiles}.");
        if (!string.Equals(found.RootTable, rootTable, StringComparison.OrdinalIgnoreCase))
            throw XrmdFaultException.InvalidArgument($"Activity rollup profile '{found.Name}' is for table '{found.RootTable}', not '{rootTable}'.");

        var paths = new List<IReadOnlyList<ResolvedEdge>>();
        foreach (var path in found.Paths)
        {
            var current = found.RootTable.ToLowerInvariant();
            var edges = new List<ResolvedEdge>();
            foreach (var edge in path)
            {
                var resolved = ResolveEdge(store, found.Name, edge, current);
                edges.Add(resolved);
                current = resolved.ToTable;
            }
            paths.Add(edges);
        }
        return (found, paths);
    }

    private static ResolvedEdge ResolveEdge(IMetadataStore store, string profile, RollupEdge edge, string current)
    {
        XrmdFaultException Bad(string reason) => XrmdFaultException.InvalidArgument($"Activity rollup profile '{profile}' is invalid: {reason}.");

        var definition = store.GetRelationshipDefinition(edge.Relationship);
        if (definition is null) throw Bad($"the relationship '{edge.Relationship}' does not exist");
        if (definition is not OneToManyRelationship oneToMany)
            throw Bad($"the relationship '{edge.Relationship}' is many-to-many; only one-to-many relationships can be followed");
        if (oneToMany.ReferencedEntity is not { Length: > 0 } one || oneToMany.ReferencingEntity is not { Length: > 0 } many
            || oneToMany.ReferencedAttribute is not { Length: > 0 } key || oneToMany.ReferencingAttribute is not { Length: > 0 } lookup)
            throw Bad($"the relationship '{edge.Relationship}' has no referenced or referencing table or column");

        one = one.ToLowerInvariant();
        many = many.ToLowerInvariant();
        var isOne = current == one;
        var isMany = current == many;
        if (!isOne && !isMany)
            throw Bad($"the relationship '{edge.Relationship}' connects '{one}' and '{many}' and does not continue the path at '{current}'");
        // X.19a final review m4: the walk and the query take the referenced column for the key of the one side (the direction is
        // inferred from it), so a relationship to another column of that table (an alternate key) is refused, not followed wrongly.
        var primaryKey = store.GetTable(one) is { } referenced ? SystemAttributes.PrimaryIdName(referenced) : SystemAttributes.PrimaryIdName(one);
        if (!string.Equals(key, primaryKey, StringComparison.OrdinalIgnoreCase))
            throw Bad($"the relationship '{edge.Relationship}' cannot be followed: its referenced column is not the primary key of '{one}'");

        RollupDirection direction;
        if (isOne && isMany)
            direction = edge.Direction ?? throw Bad($"the relationship '{edge.Relationship}' connects '{current}' to itself, so the edge needs a direction (toMany or toOne)");
        else
        {
            var inferred = isOne ? RollupDirection.ToMany : RollupDirection.ToOne;
            if (edge.Direction is { } given && given != inferred)
                throw Bad($"the direction {Name(given)} of the relationship '{edge.Relationship}' contradicts the path: at '{current}' it can only be followed {Name(inferred)}");
            direction = inferred;
        }

        return direction == RollupDirection.ToMany
            ? new ResolvedEdge(edge.Relationship, one, many, key, lookup)
            : new ResolvedEdge(edge.Relationship, many, one, lookup, key);
    }

    private static string Name(RollupDirection d) => d == RollupDirection.ToMany ? "toMany" : "toOne";

    private static XrmdFaultException BadResource(string resource, string reason) => XrmdFaultException.InvalidArgument(
        $"Web resource '{resource}' of the setting {AppModuleSchema.ActivityRollupProfiles} is not a valid activity rollup profile file: {reason}.");

    /// <summary>The environment value: the organizationsetting row's, else the definition's default; null when empty or undefined.</summary>
    private static async Task<string?> ReadSettingValueAsync(DataSession s, CancellationToken ct)
    {
        await using var cmd = s.Command($"""
            SELECT o.value, d.defaultvalue FROM {s.DataTable(AppModuleSchema.SettingDefinition)} d
            LEFT JOIN {s.DataTable(AppModuleSchema.OrganizationSetting)} o ON o.settingdefinitionid = d.settingdefinitionid
            WHERE d.settingdefinitionid = @id
            """);
        cmd.AddParameter("@id", DbType.Guid, AppModuleSchema.ActivityRollupProfilesId);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return null;
        var value = !rd.IsDBNull(0) && rd.GetString(0).Trim() is { Length: > 0 } set ? set : rd.IsDBNull(1) ? null : rd.GetString(1).Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static List<string> ParseNames(string? value)
    {
        if (value is null) return [];
        var names = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(value);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new FormatException();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString())) throw new FormatException();
                names.Add(item.GetString()!.Trim());
            }
        }
        catch (Exception e) when (e is JsonException or FormatException)
        {
            throw BadResource(SettingValueResource, "the value of the setting must be a JSON array of web resource names");
        }
        return names;
    }

    private static async Task<string> ReadResourceAsync(DataSession s, string name, CancellationToken ct)
    {
        await using var cmd = s.Command($"SELECT content FROM {s.DataTable("webresource")} WHERE name = @name");
        cmd.AddParameter("@name", DbType.String, name);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) throw BadResource(name, "the web resource does not exist");
        if (rd.IsDBNull(0)) throw BadResource(name, "the web resource has no content");
        try
        {
            return new UTF8Encoding(false, true).GetString(Convert.FromBase64String(rd.GetString(0)));
        }
        catch (Exception e) when (e is FormatException or DecoderFallbackException)
        {
            throw BadResource(name, "its content is not UTF-8 text in base64");
        }
    }
}
