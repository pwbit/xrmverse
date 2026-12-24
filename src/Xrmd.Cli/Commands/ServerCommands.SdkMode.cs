using System.Text.Json;
using Xrmd.Abstractions.Sdk;
using Xrmd.Cli.Server;

namespace Xrmd.Cli.Commands;

/// <summary>
/// The SDK of each organization (S.2m1): an organization uses the Microsoft SDK (the default) or, created with <c>--sdk-free</c>,
/// the xrmverse SDK; the texts of <c>server init</c> and <c>server org add</c>, the notice of the migration from the server-wide
/// key, and the SDK folder check of the commands that start organizations. Since S.2m2 (Decision 9), also the SDK each organization
/// records in its database, read through any running organization, which the commands compare with <c>.env</c> before they act.
/// </summary>
public static partial class ServerCommands
{
    /// <summary>The <c>--sdk-free</c> option of <c>server init</c> (S.2m1, Decision 4; S.2i4, Decision 5).</summary>
    internal const string InitSdkFreeDescription =
        "The organizations this command creates use the xrmverse SDK and never load the Microsoft SDK (no Microsoft SDK " +
        "plug-ins or custom workflow activities; migration from Dataverse takes format 3 packages without them). Fixed at creation. " +
        "See docs/manuals/administrator/microsoft-sdk.md.";

    /// <summary>The <c>--sdk-free</c> option of <c>server org add</c> (S.2m1, Decision 5; S.2i4, Decision 5).</summary>
    internal const string OrgAddSdkFreeDescription =
        "The organization uses the xrmverse SDK and never loads the Microsoft SDK (no Microsoft SDK plug-ins or custom " +
        "workflow activities; migration from Dataverse takes format 3 packages without them). Fixed at creation; without it the " +
        "organization uses the Microsoft SDK. " +
        "See docs/manuals/administrator/microsoft-sdk.md.";

    /// <summary><c>server init --sdk-free --accept-microsoft-license</c> (S.2m1, Decision 4).</summary>
    internal const string SdkFreeExcludesLicense =
        "--sdk-free and --accept-microsoft-license exclude each other: the organizations this init creates use the xrmverse SDK and " +
        "never load the Microsoft SDK. Install it with `xrmd sdk install` when you add an organization that uses it.";

    /// <summary><c>--accept-microsoft-license</c> when every organization of the result uses the xrmverse SDK (S.2m1, Decision 4).</summary>
    internal const string LicenseNotNeeded =
        "--accept-microsoft-license does not apply: every organization of this installation uses the xrmverse SDK and never loads the Microsoft SDK.";

    /// <summary><c>server init --force --sdk-free</c> over an existing organization on the Microsoft SDK (S.2m1, Decision 4).</summary>
    internal static string SdkOfExistingOrganization(string org) =>
        $"The SDK of an existing organization cannot be changed: '{org}' uses the Microsoft SDK. Leave out --sdk-free, or add a new " +
        "organization with `xrmd server org add <name> --sdk-free`.";

    /// <summary>
    /// The notice of a saved <c>.env</c> that had the server-wide <c>XRMD_SDK_MODE</c> of S.2a to S.2r2 (S.2m1, Decision 3):
    /// for <c>none</c>, the organization keys that replaced it, in <c>XRMD_ORGS</c> order; for <c>standard</c> or empty, that it went.
    /// </summary>
    internal static string SdkModeMigrated(Installation installation, string legacyValue)
    {
        var keys = installation.Orgs.Where(o => o.SdkMode == SdkMode.None)
            .Select(o => $"{Installation.OrgSdkModeKey(o.Name)}={SdkModes.ToSetting(SdkMode.None)}").ToList();
        var prefix = $"{installation.EnvPath}: the SDK is now chosen per organization. {Installation.LegacySdkModeKey}={legacyValue}";
        return SdkModes.TryParse(legacyValue, out var mode) && mode == SdkMode.None && keys.Count > 0
            ? $"{prefix} was replaced by {string.Join(", ", keys)}: these organizations use the xrmverse SDK. See {SdkFreeMessages.DocsLink}"
            : $"{prefix} was removed: every organization keeps the Microsoft SDK, the default. See {SdkFreeMessages.DocsLink}";
    }

    /// <summary>Writes <see cref="SdkModeMigrated"/> to stderr once, after the save, when the loaded <c>.env</c> had the server-wide key (S.2m1, Decision 3).</summary>
    private static async Task WriteSdkModeMigratedAsync(CliContext ctx, Installation installation, string? legacyValue)
    {
        if (legacyValue is not null) await ctx.Env.Err.WriteLineAsync(SdkModeMigrated(installation, legacyValue));
    }

    /// <summary>
    /// <c>server init --force</c>: the SDK of each organization of the existing <c>.env</c> (its <c>XRMD_ORGS</c>), from its own key,
    /// else the server-wide key of S.2a to S.2r2 (S.2m1, Decision 4); an empty organization key is present and is the Microsoft SDK,
    /// as <see cref="Installation.Load"/> reads it. Exit 5 on a value that is not an SDK mode, naming the key. Empty without a file.
    /// A legacy single-service <c>.env</c> (no <c>XRMD_ORGS</c>) with <c>XRMD_SDK_MODE=none</c> ran its one service on the
    /// xrmverse SDK: every organization of <paramref name="orgNames"/> keeps it (S.2m1, Decision 4).
    /// </summary>
    private static Dictionary<string, SdkMode> ExistingSdkModes(string envPath, IEnumerable<string> orgNames)
    {
        var modes = new Dictionary<string, SdkMode>(StringComparer.Ordinal);
        var existing = Installation.ReadRawValues(envPath, withEmpty: true);
        SdkMode Parse(string key)
        {
            var value = existing.GetValueOrDefault(key)?.Trim('\'', '"');
            return SdkModes.TryParse(value, out var mode) ? mode
                : throw Installation.Inconsistent(envPath, key, $"must be standard or none: '{value}'");
        }
        var legacy = Parse(Installation.LegacySdkModeKey);
        if (!existing.TryGetValue(Installation.OrgsKey, out var orgList))
        {
            if (legacy == SdkMode.None) foreach (var name in orgNames) modes[name] = SdkMode.None;
            return modes;
        }
        foreach (var name in orgList.Trim('\'', '"').Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var key = Installation.OrgSdkModeKey(name);
            modes[name] = existing.ContainsKey(key) ? Parse(key) : legacy;
        }
        return modes;
    }

    /// <summary>
    /// Ruling B7: no container starts without the SDK (the host exits 3 without it), for <c>up</c>, <c>upgrade</c> and <c>org add</c>,
    /// but only for the organizations of <paramref name="starting"/> (null: every organization) that use the Microsoft SDK
    /// (S.2m1, Decision 6). A legacy single-service directory (<paramref name="installation"/> null) is refused even with an SDK
    /// folder, unless its <c>XRMD_SDK_MODE</c> is <c>none</c>: its compose file never mounts it. Without compose file and .env there is
    /// nothing to start, and <c>ComposeAsync</c> reports that first (usage error).
    /// </summary>
    private static void RequireSdk(string composeDir, Installation? installation, IReadOnlyList<OrgEntry>? starting = null)
    {
        var fullDir = Path.GetFullPath(composeDir);
        if (!File.Exists(Path.Combine(fullDir, ComposeFileName)) || !File.Exists(Path.Combine(fullDir, EnvFileName))) return;
        var sdkFolder = Path.Combine(fullDir, "sdk");
        if (installation is null)
        {
            if (Installation.ReadRawValues(Path.Combine(fullDir, EnvFileName)).TryGetValue(Installation.LegacySdkModeKey, out var rawMode)
                && Installation.IsSdkFreeValue(rawMode)) return;
            throw new CliException(ExitCodes.Unexpected, SdkPackage.MissingMessage(sdkFolder) +
                $" This installation uses the old single-service layout, which does not mount the SDK folder. Run 'xrmd server init --force --dir {fullDir}' to migrate it, then 'xrmd sdk install --dir {fullDir}'.");
        }
        var microsoft = (starting ?? installation.Orgs).Where(o => o.SdkMode == SdkMode.Standard).Select(o => o.Name).ToList();
        if (microsoft.Count == 0 || SdkFolder.TryRead(sdkFolder) is not null) return;
        throw new CliException(ExitCodes.Unexpected,
            $"{SdkPackage.MissingMessage(sdkFolder)} Needed by the organizations that use the Microsoft SDK: {string.Join(", ", microsoft)}. " +
            $"For this installation run: xrmd sdk install --dir {fullDir}");
    }

    /// <summary>The end of the refusal lines of <c>server up</c> (S.2m2, Decision 9).</summary>
    internal const string UpNothingDone = " Nothing was written or started.";

    /// <summary>The end of the refusal lines of <c>server upgrade</c> (S.2m2, Decision 9).</summary>
    internal const string UpgradeNothingDone = " Nothing was pulled or restarted.";

    /// <summary>
    /// The SDK each database of the server records (S.2m2, Decision 9): <c>GET /admin/orgs</c> through the profiles of the
    /// installation's organizations, in <c>XRMD_ORGS</c> order, stopping at the first that answers a JSON array, all the attempts
    /// together within one <see cref="ProbeTimeout"/>. Database name (case-insensitive) to recorded SDK, for the rows whose
    /// <c>sdkMode</c> is <c>standard</c> or <c>none</c> (any other value is the host's to judge). Null when no organization answered
    /// (a stopped installation, no profile, a refused token) or the answer carries no record (an older server): the commands then go
    /// on as before, with no extra output.
    /// </summary>
    /// <param name="askOnly">When given, only these organizations are asked (<c>status</c> and <c>doctor</c>: those whose own probe
    /// answered).</param>
    internal static async Task<IReadOnlyDictionary<string, SdkMode>?> RecordedSdkModesAsync(CliContext ctx, Installation installation, CancellationToken ct,
        IReadOnlySet<string>? askOnly = null)
    {
        var profiles = ctx.Profiles.Load().Profiles;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ProbeTimeout(ctx));
        foreach (var org in installation.Orgs)
        {
            if (askOnly is not null && !askOnly.Contains(org.Name)) continue;
            if (profiles.GetValueOrDefault(org.Name) is not { } profile) continue;
            JsonElement? json;
            try
            {
                json = (await ctx.CreateClient(profile).AdminAsync(HttpMethod.Get, "orgs", cancellationToken: limit.Token)).Json;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null; // the time of the lookup is spent
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                continue; // whatever keeps this organization from answering, the next one may (an early check, never a new failure)
            }
            if (json is not { ValueKind: JsonValueKind.Array } rows) continue;

            var modes = new Dictionary<string, SdkMode>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object
                    || !row.TryGetProperty("database", out var database) || database.ValueKind != JsonValueKind.String
                    || !row.TryGetProperty("sdkMode", out var sdkMode) || sdkMode.ValueKind != JsonValueKind.String) continue;
                // Only the stored settings themselves: SdkModes.TryParse also reads an empty value as the Microsoft SDK.
                var value = sdkMode.GetString();
                if (SdkModes.TryParse(value, out var mode) && SdkModes.ToSetting(mode) == value) modes[database.GetString()!] = mode;
            }
            return modes.Count == 0 ? null : modes;
        }
        return null;
    }

    /// <summary>
    /// The line of an organization whose <c>.env</c> SDK differs from the one its database records (S.2m2, Decision 9), with the
    /// change of <c>.env</c> that matches the record.
    /// </summary>
    internal static string SdkRecordMismatch(Installation installation, OrgEntry org, SdkMode recorded)
    {
        var key = Installation.OrgSdkModeKey(org.Name);
        var fix = recorded == SdkMode.None ? $"set {key}={SdkModes.ToSetting(SdkMode.None)} in .env" : $"remove {key} from .env";
        return $"{installation.EnvPath}: the organization '{org.Name}' uses {SdkModes.KindName(recorded)}, as recorded in its database, " +
               $"but .env gives it {SdkModes.KindName(org.SdkMode)}. The SDK of an organization is fixed at creation: {fix}. See {SdkFreeMessages.DocsLink}";
    }

    /// <summary><c>server org add</c> over a kept database that records the other SDK (S.2m2, Decision 9).</summary>
    internal static string KeptDatabaseSdk(string org, SdkMode recorded) =>
        $"The database '{org}' is kept from an organization that used {SdkModes.KindName(recorded)}, as recorded in it, and the SDK of an " +
        $"organization is fixed at creation. Run `xrmd server org add {org}{(recorded == SdkMode.None ? " --sdk-free" : "")}` to serve it, " +
        $"or delete the database first with `xrmd org delete {org}`. Nothing was written.";

    /// <summary>The <see cref="SdkRecordMismatch"/> lines of the organizations of <paramref name="installation"/>, in <c>XRMD_ORGS</c> order.</summary>
    private static List<string> SdkRecordMismatches(Installation installation, IReadOnlyDictionary<string, SdkMode> recorded) =>
        installation.Orgs
            .Where(o => recorded.TryGetValue(o.Name, out var mode) && mode != o.SdkMode)
            .Select(o => SdkRecordMismatch(installation, o, recorded[o.Name]))
            .ToList();

    /// <summary>
    /// <c>server up</c> and <c>server upgrade</c>: exit 5 when an organization's <c>.env</c> SDK differs from its record, one line
    /// per organization ending with <paramref name="suffix"/>, before anything is written, pulled or started (S.2m2, Decision 9).
    /// Nothing happens when no organization can tell the record.
    /// </summary>
    private static async Task RequireRecordedSdkModesAsync(CliContext ctx, Installation installation, string suffix, CancellationToken ct)
    {
        if (await RecordedSdkModesAsync(ctx, installation, ct) is not { } recorded) return;
        var lines = SdkRecordMismatches(installation, recorded);
        if (lines.Count > 0)
            throw new CliException(ExitCodes.Rejected, string.Join(Environment.NewLine, lines.Select(l => l + suffix)));
    }

    /// <summary>
    /// The <c>sdk-record</c> check of <c>server doctor</c> for <paramref name="org"/> (S.2m2, Decision 9); null when its record is not
    /// known.
    /// </summary>
    private static HostCheck? SdkRecordCheck(Installation installation, OrgEntry org, IReadOnlyDictionary<string, SdkMode>? recorded)
    {
        if (recorded is null || !recorded.TryGetValue(org.Name, out var mode)) return null;
        return mode == org.SdkMode
            ? new HostCheck("sdk-record", "ok", $"Recorded in the database: {SdkModes.KindName(mode)}, as in .env.")
            : new HostCheck("sdk-record", "error", SdkRecordMismatch(installation, org, mode));
    }
}
