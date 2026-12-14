using System.Text;
using System.Text.Json;
using FluentAssertions;
using Xrmd.Core.ActivityRollup;

namespace Xrmd.Core.Tests.ActivityRollup;

/// <summary>X.19a task 4: the activity rollup cursor (a keyset position bound to the request and the caller, one hour long); X.19b task 1:
/// the binding covers the order and the filter.</summary>
public sealed class RollupCursorTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly DateTimeOffset Start = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);

    private static readonly RollupPosition Position =
        new(new DateTime(2026, 12, 12, 8, 30, 15, DateTimeKind.Utc).AddTicks(1234567), Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"));

    private static RollupCursorBinding Binding(Guid? user = null, string profile = "p", RollupMode mode = RollupMode.Related,
        string[]? types = null, DateTimeOffset? from = null, int pageSize = 5, string order = "modifiedon desc", string filterHash = "") =>
        new(user ?? Guid.Parse("11111111-2222-3333-4444-555555555555"), "account", Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
            profile, "abc123", mode, types ?? ["email", "task"], from, null, pageSize, order, filterHash);

    private static string ToBase64Url(string json) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string FromBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        return Encoding.UTF8.GetString(Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=')));
    }

    [Fact]
    public void Round_trip_keeps_position_exactly()
    {
        var clock = new Clock(Start);
        var cursor = RollupCursor.Encode(Position, Binding(), clock);

        cursor.Should().NotContain("=").And.NotContain("+").And.NotContain("/");
        RollupCursor.TryDecode(cursor, Binding(), clock, out var decoded).Should().BeTrue();
        decoded.Should().Be(Position);
        decoded.OrderValue.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public void Payload_has_the_documented_shape()
    {
        var cursor = RollupCursor.Encode(Position, Binding(), new Clock(Start));
        using var doc = JsonDocument.Parse(FromBase64Url(cursor));
        doc.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal("v", "m", "a", "b", "t");
        doc.RootElement.GetProperty("v").GetInt32().Should().Be(1);
        doc.RootElement.GetProperty("a").GetGuid().Should().Be(Position.ActivityId);
        doc.RootElement.GetProperty("b").GetString().Should().Be(Binding().Hash());
    }

    [Fact]
    public void Binding_hash_covers_every_field_and_sorts_types()
    {
        var hash = Binding().Hash();
        hash.Should().MatchRegex("^[0-9a-f]{64}$");
        Binding(types: ["task", "email"]).Hash().Should().Be(hash);
        new[]
        {
            Binding(user: Guid.NewGuid()).Hash(), Binding(profile: "q").Hash(), Binding(mode: RollupMode.Extended).Hash(),
            Binding(types: ["email"]).Hash(), Binding(from: Start).Hash(), Binding(pageSize: 6).Hash(),
            (Binding() with { RootId = Guid.NewGuid() }).Hash(), (Binding() with { RootTable = "contact" }).Hash(),
            (Binding() with { ProfileHash = "other" }).Hash(), (Binding() with { ModifiedTo = Start }).Hash(),
            (Binding() with { Profile = null, ProfileHash = null }).Hash(),
            Binding(order: "modifiedon asc").Hash(), Binding(order: "scheduledend asc").Hash(),
            Binding(filterHash: RollupFilter.Hash("<filter/>")).Hash(),
        }.Should().OnlyHaveUniqueItems().And.NotContain(hash);
    }

    /// <summary>X.19b task 1: the filter is bound by the lowercase hex SHA-256 of its UTF-8 text; no filter is the empty string.</summary>
    [Fact]
    public void Filter_hash_is_sha256_of_the_text()
    {
        RollupFilter.Hash(null).Should().Be("");
        RollupFilter.Hash("<filter/>").Should().Be(
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("<filter/>"))));
        RollupFilter.Hash("<filter />").Should().NotBe(RollupFilter.Hash("<filter/>"));
    }

    [Fact]
    public void Other_binding_is_refused()
    {
        var clock = new Clock(Start);
        var cursor = RollupCursor.Encode(Position, Binding(), clock);
        RollupCursor.TryDecode(cursor, Binding(user: Guid.NewGuid()), clock, out _).Should().BeFalse();
        RollupCursor.TryDecode(cursor, Binding(types: ["email"]), clock, out _).Should().BeFalse();
        RollupCursor.TryDecode(cursor, Binding(order: "modifiedon asc"), clock, out _).Should().BeFalse();
        RollupCursor.TryDecode(cursor, Binding(filterHash: RollupFilter.Hash("<filter/>")), clock, out _).Should().BeFalse();
    }

    [Fact]
    public void Expired_after_one_hour()
    {
        var clock = new Clock(Start);
        var cursor = RollupCursor.Encode(Position, Binding(), clock);
        clock.Now = Start.AddMinutes(59);
        RollupCursor.TryDecode(cursor, Binding(), clock, out _).Should().BeTrue();
        clock.Now = Start.AddMinutes(61);
        RollupCursor.TryDecode(cursor, Binding(), clock, out _).Should().BeFalse();
    }

    [Fact]
    public void Issued_in_the_future_is_refused()
    {
        var cursor = RollupCursor.Encode(Position, Binding(), new Clock(Start.AddMinutes(10)));
        RollupCursor.TryDecode(cursor, Binding(), new Clock(Start), out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a cursor")]
    [InlineData("e30")] // {}
    [InlineData("!!!!")]
    public void Garbage_is_refused(string cursor) =>
        RollupCursor.TryDecode(cursor, Binding(), new Clock(Start), out _).Should().BeFalse();

    [Fact]
    public void Tampered_payload_is_refused()
    {
        var clock = new Clock(Start);
        var json = FromBase64Url(RollupCursor.Encode(Position, Binding(), clock));
        // Another position with the binding kept is still a valid position (the cursor carries only a position; security is re-run).
        // Another version, a changed binding, a missing or extra field, or a non-UTC time is refused.
        RollupCursor.TryDecode(ToBase64Url(json.Replace("\"v\":1", "\"v\":2")), Binding(), clock, out _).Should().BeFalse();
        RollupCursor.TryDecode(ToBase64Url(json.Replace(Binding().Hash(), new string('0', 64))), Binding(), clock, out _).Should().BeFalse();
        RollupCursor.TryDecode(ToBase64Url(json.Replace("\"v\":1,", "")), Binding(), clock, out _).Should().BeFalse();
        RollupCursor.TryDecode(ToBase64Url(json.Replace("{", "{\"x\":1,")), Binding(), clock, out _).Should().BeFalse();
        RollupCursor.TryDecode(ToBase64Url(json.Replace("Z\",\"a\"", "+02:00\",\"a\"")), Binding(), clock, out _).Should().BeFalse();
        RollupCursor.TryDecode(ToBase64Url(json + "x"), Binding(), clock, out _).Should().BeFalse();
    }
}
