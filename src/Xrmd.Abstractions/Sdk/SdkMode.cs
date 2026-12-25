namespace Xrmd.Abstractions.Sdk;

/// <summary>
/// Whether the organization's process uses the Microsoft SDK (<see cref="Standard"/>) or the xrmverse SDK, loading no Microsoft SDK
/// assembly (<see cref="None"/>) (S.2m1, Decision 10).
/// </summary>
public enum SdkMode
{
    /// <summary>The default: the SDK folder is resolved and the SDK-bound features are available.</summary>
    Standard,

    /// <summary>The organization uses the xrmverse SDK: no Microsoft SDK assembly is loaded; the features that need it are refused.</summary>
    None,
}

/// <summary>
/// The <c>Sdk:Mode</c> setting: its keys, parsing and the names of the assemblies the process of an organization on the xrmverse SDK
/// must never load.
/// </summary>
public static class SdkModes
{
    /// <summary>The configuration key of the setting.</summary>
    public const string ConfigKey = "Sdk:Mode";

    /// <summary>The environment variable form of the setting.</summary>
    public const string EnvironmentVariable = "XRMD_SDK_MODE";

    /// <summary>The names of the SDK assemblies, in the order the host looks for them.</summary>
    public static readonly IReadOnlyList<string> AssemblyNames =
    [
        "Microsoft.Xrm.Sdk",
        "Microsoft.Crm.Sdk.Proxy",
        "Microsoft.PowerPlatform.Dataverse.Client",
        "Microsoft.Xrm.Sdk.Workflow",
    ];

    /// <summary>Parses the setting (case-insensitive); null, empty and whitespace mean <see cref="SdkMode.Standard"/>.</summary>
    public static bool TryParse(string? value, out SdkMode mode)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || text.Equals("standard", StringComparison.OrdinalIgnoreCase))
        {
            mode = SdkMode.Standard;
            return true;
        }

        if (text.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            mode = SdkMode.None;
            return true;
        }

        mode = SdkMode.Standard;
        return false;
    }

    /// <summary>The setting value of <paramref name="mode"/>: <c>standard</c> or <c>none</c>.</summary>
    public static string ToSetting(SdkMode mode) => mode == SdkMode.None ? "none" : "standard";

    /// <summary>
    /// The name of the kind of SDK <paramref name="mode"/> stands for, in the texts that name it (S.2m1, Decision 10; S.2m2,
    /// Decision 6): <c>the Microsoft SDK</c> or <c>the xrmverse SDK</c>.
    /// </summary>
    public static string KindName(SdkMode mode) => mode == SdkMode.None ? "the xrmverse SDK" : "the Microsoft SDK";

    /// <summary>The message for a setting value that <see cref="TryParse"/> rejects.</summary>
    public static string InvalidMessage(string value) => $"{ConfigKey} '{value}' is not valid: use 'standard' or 'none'.";
}

/// <summary>The mode the host runs in (a DI singleton).</summary>
public sealed record SdkModeInfo(SdkMode Mode)
{
    /// <summary>True when no SDK assembly is loaded.</summary>
    public bool IsSdkFree => Mode == SdkMode.None;
}

/// <summary>The refusal texts of an organization on the xrmverse SDK (S.2m1, Decision 8); each is one sentence plus the docs link.</summary>
public static class SdkFreeMessages
{
    /// <summary>The documentation section of organizations on the xrmverse SDK.</summary>
    public const string DocsLink = "https://xrmverse.com/docs/microsoft-sdk#organizations-on-the-xrmverse-sdk";

    /// <summary>Registering a plug-in assembly is refused.</summary>
    public const string PluginAssembly =
        "Plug-in assemblies built on the Microsoft SDK cannot be registered in an organization that uses the xrmverse SDK; use native plug-ins (Xrmd.Plugins), webhooks or service endpoints instead. See " + DocsLink;

    /// <summary>The most names <see cref="MigrationContent"/> lists; the others are counted (S.2h2b2, Decision 7).</summary>
    public const int MigrationContentMaxNames = 20;

    /// <summary>
    /// A migration package of format 1 or 2 (<paramref name="version"/>) is refused: an organization on the xrmverse SDK takes its
    /// structure from the diff solutions of a format 3 package only (S.2h2b2, Decision 7).
    /// </summary>
    public static string MigrationFormat(int version) =>
        $"A migration package of format {version} cannot be imported into an organization that uses the xrmverse SDK: " +
        $"export the environment again with this xrmd, which writes format 3. See {DocsLink}";

    /// <summary>
    /// A migration that would bring Microsoft SDK plug-in assemblies or custom workflow activities is refused, naming them: at most
    /// <see cref="MigrationContentMaxNames"/>, then "and N more" (S.2h2b2, Decision 7).
    /// </summary>
    public static string MigrationContent(IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var listed = string.Join(", ", names.Take(MigrationContentMaxNames));
        if (names.Count > MigrationContentMaxNames) listed += $" and {names.Count - MigrationContentMaxNames} more";
        return "The migration would bring Microsoft SDK plug-in assemblies or custom workflow activities, which an organization that uses " +
            $"the xrmverse SDK does not run: {listed}. See {DocsLink}";
    }

    /// <summary>The text of a setting or status that does not apply to an organization on the xrmverse SDK.</summary>
    public const string NotUsed = "Not used (this organization uses the xrmverse SDK).";
}
