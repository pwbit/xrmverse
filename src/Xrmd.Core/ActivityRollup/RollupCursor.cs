using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Xrmd.Core.ActivityRollup;

/// <summary>
/// A keyset position of the activity rollup (X.19a): the last row of a page, by its order column then <c>activityid</c>. X.19b task 1:
/// <paramref name="OrderValue"/> is the value (UTC) of the request's order column, <c>modifiedon</c> or <c>scheduledend</c>.
/// </summary>
public readonly record struct RollupPosition(DateTime OrderValue, Guid ActivityId);

/// <summary>
/// What a rollup cursor is bound to (X.19a, Global Constraints): the caller, the root, the profile and its hash, the mode, the filters
/// and the page size; X.19b task 1: the order and the filter. A cursor issued for one binding is refused for any other.
/// </summary>
/// <param name="UserId">The caller's <c>systemuser</c> id.</param>
/// <param name="RootTable">The root's table logical name.</param>
/// <param name="RootId">The root's id.</param>
/// <param name="Profile">The profile name; null without a profile.</param>
/// <param name="ProfileHash">The profile's hash; null without a profile.</param>
/// <param name="Mode">The mode.</param>
/// <param name="ActivityTypes">The activity type filter (order does not matter; empty: every type).</param>
/// <param name="ModifiedFrom">The inclusive lower bound of <c>modifiedon</c>, if any.</param>
/// <param name="ModifiedTo">The exclusive upper bound of <c>modifiedon</c>, if any.</param>
/// <param name="PageSize">The page size.</param>
/// <param name="Order">The order, as the request names it (<c>modifiedon desc</c> when it names none).</param>
/// <param name="FilterHash">The filter's <see cref="RollupFilter.Hash"/> (the empty string without a filter).</param>
public sealed record RollupCursorBinding(Guid UserId, string RootTable, Guid RootId, string? Profile, string? ProfileHash, RollupMode Mode,
    IReadOnlyList<string> ActivityTypes, DateTimeOffset? ModifiedFrom, DateTimeOffset? ModifiedTo, int PageSize, string Order, string FilterHash)
{
    /// <summary>Lowercase hex SHA-256 of the fields as a JSON array (types sorted ordinal, times as round-trip UTC text).</summary>
    public string Hash()
    {
        static string? Time(DateTimeOffset? t) => t?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        var fields = new object?[]
        {
            UserId.ToString("D"), RootTable, RootId.ToString("D"), Profile ?? "", ProfileHash ?? "", Mode.ToString(),
            ActivityTypes.Order(StringComparer.Ordinal).ToArray(), Time(ModifiedFrom), Time(ModifiedTo), PageSize, Order, FilterHash,
        };
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields)));
    }
}

/// <summary>
/// The activity rollup cursor (X.19a): base64url (no padding) of the JSON <c>{"v":1,"m":…,"a":…,"b":…,"t":…}</c>, the position
/// (<c>m</c>, <c>a</c>), the binding hash (<c>b</c>) and the issue time in UTC (<c>t</c>). A cursor is valid for its binding during
/// <see cref="Lifetime"/>.
/// </summary>
/// <remarks>
/// Ruling (X.19a): the cursor carries only a position, not a signature. Every page reads every record again as the caller, so a forged or
/// edited position reveals nothing the caller could not read with a request of its own; the binding only stops a cursor being reused for
/// another request or by another user by mistake.
/// </remarks>
public static class RollupCursor
{
    /// <summary>How long a cursor stays valid after it was issued.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    /// <summary>How far in the future an issue time may be (clock skew between servers).</summary>
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(1);

    private const int Version = 1;

    /// <summary>The cursor for the page after <paramref name="position"/>, issued now by <paramref name="clock"/>.</summary>
    public static string Encode(RollupPosition position, RollupCursorBinding binding, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(clock);
        var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("v", Version);
            w.WriteString("m", Utc(position.OrderValue).ToString("O", CultureInfo.InvariantCulture));
            w.WriteString("a", position.ActivityId.ToString("D"));
            w.WriteString("b", binding.Hash());
            w.WriteString("t", clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            w.WriteEndObject();
        }
        return Convert.ToBase64String(buffer.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    /// Reads <paramref name="cursor"/>: false when it cannot be parsed, has another version, another binding, an unknown or missing
    /// field, a time that is not UTC, or was issued more than <see cref="Lifetime"/> ago (or in the future) by <paramref name="clock"/>.
    /// </summary>
    public static bool TryDecode(string? cursor, RollupCursorBinding binding, TimeProvider clock, out RollupPosition position)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(clock);
        position = default;
        if (string.IsNullOrEmpty(cursor) || cursor.Length > 1024 || !cursor.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return false;
        byte[] bytes;
        try
        {
            var text = cursor.Replace('-', '+').Replace('_', '/');
            bytes = Convert.FromBase64String(text.PadRight(text.Length + (4 - text.Length % 4) % 4, '='));
        }
        catch (FormatException)
        {
            return false;
        }

        int? version = null;
        string? m = null, a = null, b = null, t = null;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                switch (p.Name)
                {
                    case "v" when version is null && p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var v): version = v; break;
                    case "m" when m is null && p.Value.ValueKind == JsonValueKind.String: m = p.Value.GetString(); break;
                    case "a" when a is null && p.Value.ValueKind == JsonValueKind.String: a = p.Value.GetString(); break;
                    case "b" when b is null && p.Value.ValueKind == JsonValueKind.String: b = p.Value.GetString(); break;
                    case "t" when t is null && p.Value.ValueKind == JsonValueKind.String: t = p.Value.GetString(); break;
                    default: return false;
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }

        if (version != Version || m is null || a is null || b is null || t is null) return false;
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(b), Encoding.ASCII.GetBytes(binding.Hash()))) return false;
        if (!TryUtc(m, out var orderValue) || !TryUtc(t, out var issued) || !Guid.TryParseExact(a, "D", out var activityId)) return false;
        var now = clock.GetUtcNow().UtcDateTime;
        if (issued > now + Skew || now - issued > Lifetime) return false;
        position = new RollupPosition(orderValue, activityId);
        return true;
    }

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    /// <summary>A round-trip ("O") UTC time: ends with <c>Z</c>.</summary>
    private static bool TryUtc(string text, out DateTime value) =>
        DateTime.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value) && value.Kind == DateTimeKind.Utc;
}
