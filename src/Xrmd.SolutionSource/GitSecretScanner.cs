using System.Text;
using System.Text.RegularExpressions;

namespace Xrmd.Solution;

/// <summary>
/// A secret found in a file of a snapshot: where (path, 1-based line) and which rule. Never the value: nothing that was matched is kept,
/// so a finding can be logged, stored and returned.
/// </summary>
public sealed record GitSecretFinding(string Path, int Line, string Rule);

/// <summary>The stable rule names of <see cref="GitSecretScanner"/>, as events and responses carry them.</summary>
public static class GitSecretRules
{
    public const string PrivateKey = "privateKey";
    public const string GitHubToken = "githubToken";
    public const string GitLabToken = "gitlabToken";
    public const string AwsAccessKey = "awsAccessKey";
    public const string AzureStorageKey = "azureStorageKey";
    public const string SharedAccessSignature = "sharedAccessSignature";
    public const string ConnectionStringPassword = "connectionStringPassword";
}

/// <summary>
/// The secret scan before every commit (own rules, plan X.17b, moved to the solution source library by X.17c so that `xrmd solution scan` runs offline): PEM private key blocks, GitHub tokens (<c>ghp_</c>, <c>github_pat_</c>,
/// <c>gho_</c>, <c>ghs_</c>), GitLab tokens (<c>glpat-</c>), AWS access key ids, <c>AccountKey=</c>, <c>SharedAccessSignature=</c> and connection
/// strings with <c>Password=</c> or <c>Pwd=</c>. Only text files are scanned (a file with a NUL byte and no UTF-16 BOM is binary and skipped). A password rule needs connection-string context on the line. A finding is path,
/// line and rule only.
/// </summary>
public static class GitSecretScanner
{
    private static readonly (string Rule, Regex Pattern)[] LineRules =
    [
        (GitSecretRules.PrivateKey, new Regex(@"-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY(?: BLOCK)?-----", RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        (GitSecretRules.GitHubToken, new Regex(@"\b(?:gh[pos]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,})", RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        (GitSecretRules.GitLabToken, new Regex(@"\bglpat-[A-Za-z0-9_\-]{10,}", RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        (GitSecretRules.AwsAccessKey, new Regex(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        (GitSecretRules.AzureStorageKey, new Regex(@"AccountKey\s*=\s*(?:'[^']{8,}'|""[^""]{8,}""|[^\s;""'<>]{8,})", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        (GitSecretRules.SharedAccessSignature, new Regex(@"SharedAccessSignature\s*=\s*(?:'[^']{8,}'|""[^""]{8,}""|[^\s;""'<>]{8,})", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        (GitSecretRules.ConnectionStringPassword, new Regex(@"(?<![A-Za-z0-9_])(?:Password|Pwd)\s*=\s*(?:'[^']+'|""[^""]+""|[^\s;""'<>]+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled)),
    ];

    // A connection string has another key=value pair next to the password; without one (var password = readPassword(), prose) the rule stays quiet.
    private static readonly Regex ConnectionContext = new(@"(?<![A-Za-z0-9_])(?:Server|Data Source|DataSource|Host|Address|Addr|Port|User Id|UserId|User ID|Uid|User|Username|Database|Initial Catalog|Integrated Security|Trusted_Connection)\s*=", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly UTF8Encoding Utf8 = new(false, false);

    /// <summary>The findings in <paramref name="files"/> (path to content), ordered by path then line then rule.</summary>
    public static IReadOnlyList<GitSecretFinding> Scan(IReadOnlyDictionary<string, byte[]> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var findings = new List<GitSecretFinding>();
        foreach (var (path, content) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var text = Decode(content);
            if (text is null) continue;
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
                foreach (var (rule, pattern) in LineRules)
                    if (pattern.IsMatch(lines[i]) && (rule != GitSecretRules.ConnectionStringPassword || ConnectionContext.IsMatch(lines[i])))
                        findings.Add(new GitSecretFinding(path, i + 1, rule));
        }
        return findings;
    }

    /// <summary>The text of a file: UTF-16 by its BOM, else UTF-8; null for a binary file (a NUL byte without a UTF-16 BOM).</summary>
    private static string? Decode(byte[] content)
    {
        if (content.Length >= 2 && content[0] == 0xFF && content[1] == 0xFE) return Encoding.Unicode.GetString(content, 2, content.Length - 2);
        if (content.Length >= 2 && content[0] == 0xFE && content[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(content, 2, content.Length - 2);
        return Array.IndexOf(content, (byte)0) >= 0 ? null : Utf8.GetString(content);
    }
}
