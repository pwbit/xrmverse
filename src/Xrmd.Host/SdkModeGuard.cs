using System.Runtime.CompilerServices;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin;

namespace Xrmd.Host;

/// <summary>
/// The early check of the SDK recorded in the organization's database, before the SDK is loaded (S.2m2, Decision 5): a process
/// configured with the other SDK is refused before <see cref="SdkBootstrap.Ensure"/>, so a process for an organization on the
/// xrmverse SDK never loads the Microsoft SDK, and one for an organization on the Microsoft SDK started without it gets the
/// mismatch text rather than the text of the missing SDK or the refusal of a component that requests it.
/// </summary>
/// <remarks>
/// Read only: it writes nothing and takes no lock; the record is written, and checked with authority, by the startup's database work
/// (S.2m2, Decisions 3 and 6), which gives the same text. This class names no SDK type, for the reason given on
/// <see cref="SdkBootstrap"/>.
/// </remarks>
public static class SdkModeGuard
{
    /// <summary>
    /// The refusal text (the caller writes it and exits with <see cref="SdkBootstrap.ExitCode"/>), or null to let the start go on:
    /// when <c>ConnectionStrings:Org</c> names no database, when <c>Sdk:Mode</c> is invalid (<see cref="SdkBootstrap.Ensure"/> refuses
    /// it), when the database does not exist, or when it records no SDK (no <c>meta.organization_setting</c> table or no row), or the
    /// one configured.
    /// </summary>
    /// <remarks>The server-level connection is opened with the startup's retries (<see cref="DatabaseBootstrapper.OpenServerAsync"/>);
    /// a server still unreachable after them, or a failed login, fails the start as the startup itself would.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static async Task<string?> CheckAsync(IConfiguration configuration, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var connectionString = configuration.GetConnectionString("Org");
        if (string.IsNullOrWhiteSpace(connectionString)) return null;
        var database = StorageConnectionStrings.DatabaseName(connectionString);
        if (string.IsNullOrWhiteSpace(database)) return null;
        if (!SdkModes.TryParse(SdkBootstrap.ModeSetting(configuration), out var configured)) return null;
        var provider = StorageSettings.ParseProvider(configuration[StorageSettings.ProviderKey]);

        using var loggers = LoggerFactory.Create(b => b.AddConsole());
        var logger = loggers.CreateLogger(typeof(SdkModeGuard).FullName!);

        await using (var server = await DatabaseBootstrapper.OpenServerAsync(configuration, logger, ct))
            if (!await DatabaseBootstrapper.DatabaseExistsAsync(server, provider, database, ct)) return null;

        // Through the storage seams (plan 2.7a, ruling P3): the connection and its engine are OrganizationDatabase's.
        return await OrganizationDatabase.CheckSdkRecordAsync(connectionString, provider, database, configured, ct);
    }
}
