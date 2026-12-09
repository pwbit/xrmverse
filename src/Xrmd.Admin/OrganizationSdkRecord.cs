using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Abstractions.Storage;
using Xrmd.Metadata;

namespace Xrmd.Admin;

/// <summary>
/// The start of an organization's process refused because the SDK it is configured with is not the one recorded in the
/// organization's database (S.2m2, Decision 6). The message is the whole text for the operator; the host writes it without a stack
/// trace and exits with <c>SdkBootstrap.ExitCode</c>.
/// </summary>
public sealed class SdkModeMismatchException(string message) : InvalidOperationException(message);

/// <summary>
/// The SDK of an organization, recorded in its database (<c>meta.organization_setting</c>, row <see cref="SettingName"/>) by its own
/// process at its first start, and checked at every start (S.2m2, Decisions 3, 4 and 6). No code path changes the row once written
/// (S.2m2, Decision 7). This class names no SDK type: it runs in the process of an organization on the xrmverse SDK too.
/// </summary>
public static class OrganizationSdkRecord
{
    /// <summary>The name of the setting row.</summary>
    public const string SettingName = "sdk-mode";

    /// <summary>
    /// Compares the recorded SDK of the database of <paramref name="s"/> with <paramref name="configured"/>, writing nothing: the
    /// refusal text (<see cref="MismatchMessage"/> or <see cref="UnknownMessage"/>), or null when nothing is recorded (no row, or a
    /// schema older than the table) or the record matches.
    /// </summary>
    /// <param name="database">The database name, which the texts name.</param>
    public static async Task<string?> CheckAsync(DataSession s, string database, SdkMode configured, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        return await OrganizationSettings.ReadAsync(s, SettingName, ct) is { } record ? Compare(database, record.Value, configured) : null;
    }

    /// <summary>
    /// Records <paramref name="configured"/> when the database has no record yet, then compares the record with it (S.2m2, Decisions
    /// 3 and 4), on one connection of <paramref name="factory"/>, in one transaction. A first record of the xrmverse SDK is refused
    /// when the database has plug-in assemblies registered: they need the Microsoft SDK, and nothing is written.
    /// </summary>
    /// <param name="database">The database name, which the texts name.</param>
    /// <exception cref="SdkModeMismatchException">The record differs from <paramref name="configured"/>, holds a value this build does
    /// not know, or a first record of the xrmverse SDK is refused over plug-in assemblies.</exception>
    public static async Task EnsureAsync(IDbConnectionFactory factory, string database, SdkMode configured, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(factory);
        string stored;
        await using (var conn = await factory.OpenAsync(ct))
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            var s = new DataSession(conn, tx);
            var record = await OrganizationSettings.ReadAsync(s, SettingName, ct);
            if (record is null)
            {
                if (configured == SdkMode.None && await HasPluginAssembliesAsync(s, ct))
                    throw new SdkModeMismatchException(PluginAssembliesMessage(database));
                record = await OrganizationSettings.RecordAsync(s, SettingName, SdkModes.ToSetting(configured), ct);
            }
            stored = record.Value;
            await tx.CommitAsync(ct);
        }

        if (Compare(database, stored, configured) is { } refusal) throw new SdkModeMismatchException(refusal);
    }

    /// <summary>The text of a process configured with <paramref name="configured"/> over a database that records <paramref name="recorded"/>.</summary>
    public static string MismatchMessage(string database, SdkMode recorded, SdkMode configured) =>
        $"The organization '{database}' uses {SdkModes.KindName(recorded)}, as recorded in its database, but this process is configured with " +
        $"{SdkModes.ConfigKey} '{SdkModes.ToSetting(configured)}' ({SdkModes.KindName(configured)}). The SDK of an organization is fixed when " +
        $"it is created: start it with {SdkModes.ConfigKey} '{SdkModes.ToSetting(recorded)}'. See {SdkFreeMessages.DocsLink}";

    /// <summary>The text of a database whose record holds <paramref name="value"/>, which this build does not know.</summary>
    public static string UnknownMessage(string database, string value) =>
        $"The organization '{database}' records an SDK this build does not know: '{value}'. See {SdkFreeMessages.DocsLink}";

    /// <summary>The text of a first record of the xrmverse SDK refused because the database has plug-in assemblies registered.</summary>
    public static string PluginAssembliesMessage(string database) =>
        $"The organization '{database}' has plug-in assemblies registered, which need the Microsoft SDK, so it cannot be recorded as using " +
        $"the xrmverse SDK: start it with {SdkModes.ConfigKey} 'standard'. See {SdkFreeMessages.DocsLink}";

    /// <summary>
    /// The refusal text for the stored <paramref name="value"/> against <paramref name="configured"/>, or null when they match: the
    /// value is compared ordinally with the setting values (<c>standard</c>, <c>none</c>); any other value is unknown (S.2m2, Decision 6).
    /// </summary>
    private static string? Compare(string database, string value, SdkMode configured)
    {
        if (!SdkModes.TryParse(value, out var recorded) || !string.Equals(SdkModes.ToSetting(recorded), value, StringComparison.Ordinal))
            return UnknownMessage(database, value);
        return recorded == configured ? null : MismatchMessage(database, recorded, configured);
    }

    /// <summary>True when <c>data.pluginassembly</c> exists and has a row (S.2m2, Decision 4); each check is a statement of its own.</summary>
    private static async Task<bool> HasPluginAssembliesAsync(DataSession s, CancellationToken ct)
    {
        var d = s.Dialect;
        await using (var exists = s.Command($"SELECT CASE WHEN {d.TableExists(DdlGenerator.DataSchema, "pluginassembly")} THEN 1 ELSE 0 END"))
            if (Convert.ToInt32(await exists.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) == 0) return false;
        await using var any = s.Command($"SELECT CASE WHEN EXISTS (SELECT 1 FROM {d.DataTable("pluginassembly")}) THEN 1 ELSE 0 END");
        return Convert.ToInt32(await any.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }
}
