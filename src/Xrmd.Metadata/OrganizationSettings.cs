using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;

namespace Xrmd.Metadata;

/// <summary>A row of <c>meta.organization_setting</c>: a setting of the organization itself and when it was recorded (UTC).</summary>
public sealed record OrganizationSetting(string Name, string Value, DateTime RecordedOn);

/// <summary>
/// The settings of the organization itself (<c>meta.organization_setting</c>, migration 0024; S.2m2, Decision 1): values that no
/// API reaches, written once by the organization's own process and never changed (S.2m2, Decision 7). This class names no SDK type.
/// </summary>
public static class OrganizationSettings
{
    /// <summary>The table, in the <c>meta</c> schema.</summary>
    public const string Table = "organization_setting";

    /// <summary>The table's qualified name, also the key lock's table name.</summary>
    public const string QualifiedTable = "meta." + Table;

    /// <summary>
    /// The setting <paramref name="name"/>, or null when the database has no such row or no <c>meta.organization_setting</c> table
    /// (a schema older than migration 0024). Runs in the session's transaction, if any.
    /// </summary>
    public static Task<OrganizationSetting?> ReadAsync(DataSession s, string name, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentException.ThrowIfNullOrEmpty(name);
        return ReadAsync(s, name, mode: null, ct);
    }

    /// <summary>The row of <paramref name="name"/>, read with the lock <paramref name="mode"/> (null: no lock).</summary>
    private static async Task<OrganizationSetting?> ReadAsync(DataSession s, string name, RowLock? mode, CancellationToken ct)
    {
        var d = s.Dialect;
        // A statement of its own: on PostgreSQL a query of a missing table would abort the caller's transaction.
        await using (var exists = s.Command($"SELECT CASE WHEN {d.TableExists("meta", Table)} THEN 1 ELSE 0 END"))
            if (Convert.ToInt32(await exists.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) == 0) return null;

        var hint = mode is { } h ? d.LockHint(h) : "";
        var clause = mode is { } c ? d.LockClause(c) : "";
        await using var cmd = s.Command($"SELECT value, recorded_on FROM {QualifiedTable}{hint} WHERE name = @name{clause}");
        cmd.AddParameter("@name", DbValueTypes.Of(name), name);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return null;
        return new OrganizationSetting(name, rd.GetString(0), DateTime.SpecifyKind(rd.GetDateTime(1), DateTimeKind.Utc));
    }

    /// <summary>
    /// Records <paramref name="value"/> for the setting <paramref name="name"/> when the database has no row for it (with the
    /// database's current UTC time), under the key lock of the name, in the session's transaction; an existing row is kept as it is.
    /// </summary>
    /// <returns>The stored row: the new one, or the existing one, unchanged.</returns>
    public static async Task<OrganizationSetting> RecordAsync(DataSession s, string name, string value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(value);
        await s.KeyLockAsync(QualifiedTable, name, ct);
        if (await ReadAsync(s, name, RowLock.UpdateRange, ct) is { } existing) return existing;

        await using (var insert = s.Command(
                         $"INSERT INTO {QualifiedTable} (name, value, recorded_on) VALUES (@name, @value, {s.Dialect.UtcNow})"))
        {
            insert.AddParameter("@name", DbValueTypes.Of(name), name);
            insert.AddParameter("@value", DbValueTypes.Of(value), value);
            await insert.ExecuteNonQueryAsync(ct);
        }
        return await ReadAsync(s, name, mode: null, ct)
            ?? throw new InvalidOperationException($"The organization setting '{name}' was not found after it was recorded.");
    }
}
