namespace Xrmd.Host;

/// <summary>
/// The SQL (TDS) endpoint was removed in every organization (S.2r2, Decision 5): a host that still receives <c>Tds:*</c> settings
/// starts as usual, ignores them and logs <see cref="SettingsIgnored"/> once.
/// </summary>
public static class TdsRemoval
{
    /// <summary>The configuration section of the former endpoint (<c>Tds:Port</c>, <c>Tds:CertificatePath</c>, …).</summary>
    public const string Section = "Tds";

    /// <summary>The page that explains the removal and what to use instead.</summary>
    public const string DocsLink = "https://xrmverse.com/docs/sql-endpoint";

    /// <summary>The startup warning of a host that still has <c>Tds</c> settings.</summary>
    public const string SettingsIgnored =
        "The SQL (TDS) endpoint was removed; the Tds settings are ignored and nothing listens on Tds:Port. Read data through the Web API. See " + DocsLink;
}
