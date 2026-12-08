using System.CommandLine;
using System.Globalization;
using System.Text;
using Xrmd.Cli.Server;

namespace Xrmd.Cli.Commands;

/// <summary>
/// The SQL (TDS) endpoint was removed (S.2r2). What the CLI still knows of it: the options of an earlier release, kept hidden so
/// that a script that still passes them gets the reason and the link instead of "Unrecognized command or argument" (Decision 3);
/// and what an earlier release left in an installation, which <c>up</c> and <c>upgrade</c> remove and the other commands name (Decision 4).
/// </summary>
public static partial class ServerCommands
{
    /// <summary>The page that says the SQL (TDS) endpoint was removed and what to use instead (S.2r2, Decision 1).</summary>
    internal const string TdsDocsLink = "https://xrmverse.com/docs/sql-endpoint";

    /// <summary>The compose service that copied the SQL endpoint certificates in an earlier release (S.2r2, Decision 4).</summary>
    internal const string TdsCertsService = "tds-certs";

    /// <summary>Why <paramref name="option"/>, an option of the removed SQL (TDS) endpoint, is refused (S.2r2, Decision 3).</summary>
    internal static string TdsOptionRemoved(string option) =>
        $"{option}: the SQL (TDS) endpoint was removed, so {option} is no longer accepted. Read data through the Web API; see {TdsDocsLink}.";

    /// <summary>
    /// The hidden options <paramref name="names"/> of the removed SQL (TDS) endpoint: they take any value (so the parser never
    /// rejects it first) and are refused by <see cref="RefuseRemovedTdsOptions"/> (S.2r2, Decision 3).
    /// </summary>
    private static Option<string?>[] RemovedTdsOptions(params string[] names) =>
        [.. names.Select(n => new Option<string?>(n) { Hidden = true, Arity = ArgumentArity.ZeroOrOne })];

    /// <summary>Exit 2 with <see cref="TdsOptionRemoved"/> when one of <paramref name="options"/> is given, before anything is written.</summary>
    private static void RefuseRemovedTdsOptions(ParseResult parse, IEnumerable<Option<string?>> options)
    {
        foreach (var option in options)
            if (parse.GetResult(option) is { Implicit: false })
                throw new CliException(ExitCodes.Usage, TdsOptionRemoved(option.Name));
    }

    /// <summary>
    /// The <c>status</c> line and the <c>doctor</c> check of an installation whose <c>.env</c> still holds
    /// <see cref="Installation.RemovedTdsSettings"/> (S.2r2, Decision 4).
    /// </summary>
    internal static string TdsSettingsLeft(Installation installation) =>
        $"{installation.EnvPath} still sets {TdsKeys(installation.RemovedTdsSettings)}: the SQL (TDS) endpoint was removed and these " +
        $"settings do nothing. `xrmd server upgrade --dir {installation.Directory}` (or `up`) removes them, the {TdsCertsService} service " +
        $"and {installation.LegacyTdsPath}. See {TdsDocsLink}.";

    /// <summary>
    /// Why <c>org add</c> and <c>org remove</c> refuse an installation whose <c>.env</c> still holds
    /// <see cref="Installation.RemovedTdsSettings"/>: their partial <c>up -d</c> would leave <c>tds-certs</c> running (S.2r2, Decision 4).
    /// </summary>
    internal static string TdsSettingsBlock(Installation installation) =>
        $"{installation.EnvPath} still sets {TdsKeys(installation.RemovedTdsSettings)} of the removed SQL (TDS) endpoint: " +
        $"run `xrmd server upgrade --dir {installation.Directory}` (or `up`) first, which removes them. Nothing was changed.";

    /// <summary>
    /// What <c>up</c> and <c>upgrade</c> removed of the SQL (TDS) endpoint (S.2r2, Decision 4): the <paramref name="removed"/>
    /// settings, the <c>tds-certs</c> service and, when <paramref name="folderDeleted"/>, the folder <c>tds</c>; the former ports
    /// (the values that are port numbers) to close; and the pair <c>certs/tds.*</c>, which is the customer's and is never deleted.
    /// </summary>
    internal static string TdsRemovedNotice(Installation installation, IReadOnlyList<KeyValuePair<string, string>> removed, bool folderDeleted)
    {
        var parts = new List<string>();
        if (removed.Count > 0) parts.Add($"{TdsKeys(removed)} from .env");
        parts.Add($"the {TdsCertsService} service");
        if (folderDeleted) parts.Add(installation.LegacyTdsPath);
        var text = new StringBuilder("Removed the SQL (TDS) endpoint, which this release no longer has: ")
            .Append(parts.Count == 1 ? parts[0] : string.Join(", ", parts[..^1]) + " and " + parts[^1]).Append('.');
        var ports = removed
            .Select(s => int.TryParse(s.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535 ? port : (int?)null)
            .OfType<int>().Distinct().ToList();
        if (ports.Count > 0)
            text.Append(" Close the former ports (").Append(string.Join(", ", ports.Select(p => p.ToString(CultureInfo.InvariantCulture))))
                .Append(") in your firewall.");
        text.Append(" See ").Append(TdsDocsLink).Append('.');
        if (TdsPairNames.Any(name => File.Exists(Path.Combine(installation.CertsPath, name))))
            text.Append(" certs/tds.crt and certs/tds.key are no longer used; delete them when you like.");
        return text.ToString();
    }

    /// <summary>The pair an earlier release read for the SQL (TDS) endpoint behind the customer's own proxy (S.2r2, Decision 4).</summary>
    private static readonly string[] TdsPairNames = ["tds.crt", "tds.key"];

    /// <summary><c>org add</c> and <c>org remove</c>: exit 5 with <see cref="TdsSettingsBlock"/> before anything is written (S.2r2, Decision 4).</summary>
    private static void RefuseRemovedTdsSettings(Installation installation)
    {
        if (installation.RemovedTdsSettings.Count > 0) throw new CliException(ExitCodes.Rejected, TdsSettingsBlock(installation));
    }

    private static string TdsKeys(IEnumerable<KeyValuePair<string, string>> settings) => string.Join(", ", settings.Select(s => s.Key));

    /// <summary>
    /// <c>up</c> and <c>upgrade</c>, once <c>up -d --remove-orphans</c> has removed the <c>tds-certs</c> container: deletes the
    /// folder <c>tds</c> whenever it exists (so a failed <c>up</c> is finished by the next one), then says what was removed, once
    /// (S.2r2, Decision 4).
    /// </summary>
    private static async Task FinishTdsRemovalAsync(CliContext ctx, Installation installation, IReadOnlyList<KeyValuePair<string, string>> removed,
        CancellationToken ct)
    {
        var path = installation.LegacyTdsPath;
        var existed = LegacyTdsFolderExists(path);
        if (existed) (ctx.Env.DeleteLegacyTdsFolder ?? DeleteOrgFolderQuietly)(path);
        var folderDeleted = existed && !LegacyTdsFolderExists(path);
        if (removed.Count > 0 || folderDeleted)
            await ctx.Env.Err.WriteLineAsync(TdsRemovedNotice(installation, removed, folderDeleted).AsMemory(), ct);
        // Key material is never left on disk without a word: said on every run until the folder is gone (S.2r2, Decision 4).
        if (existed && !folderDeleted) await ctx.Env.Err.WriteLineAsync(TdsFolderNotDeleted(installation).AsMemory(), ct);
    }

    /// <summary>Whether the folder <c>tds</c> (or a symbolic link of that name) is still there (S.2r2, Decision 4).</summary>
    private static bool LegacyTdsFolderExists(string path) => Directory.Exists(path) || new DirectoryInfo(path).LinkTarget is not null;

    /// <summary>
    /// <c>up</c> and <c>upgrade</c>, on every run, when the folder <c>tds</c> could not be deleted: it holds copies of private keys,
    /// so the admin is told to delete it (S.2r2, Decision 4).
    /// </summary>
    internal static string TdsFolderNotDeleted(Installation installation) =>
        $"Could not delete {installation.LegacyTdsPath}, which holds copies of the former SQL (TDS) endpoint certificates and their " +
        $"private keys: delete it yourself. See {TdsDocsLink}.";

    /// <summary>
    /// The <c>status</c> line and the <c>doctor</c> check of an installation whose <c>.env</c> no longer holds TDS settings but
    /// whose folder <c>tds</c> is still there (S.2r2, Decision 4).
    /// </summary>
    internal static string TdsFolderLeft(Installation installation) =>
        $"{installation.LegacyTdsPath} is left from the removed SQL (TDS) endpoint and holds copies of certificates and their private " +
        $"keys: `xrmd server upgrade --dir {installation.Directory}` (or `up`) deletes it; if it cannot, delete it yourself. See {TdsDocsLink}.";

    /// <summary>
    /// What <c>status</c> and <c>doctor</c> say of what an earlier release left: the settings in <c>.env</c>, else the folder
    /// <c>tds</c>; null when nothing is left (S.2r2, Decision 4).
    /// </summary>
    internal static string? TdsLeftovers(Installation installation) =>
        installation.RemovedTdsSettings.Count > 0 ? TdsSettingsLeft(installation)
        : LegacyTdsFolderExists(installation.LegacyTdsPath) ? TdsFolderLeft(installation)
        : null;
}
