using System.Text;
using System.Text.RegularExpressions;

namespace Xrmd.Admin.Git;

/// <summary>
/// The CI file of the required checks of a Git-bound solution (plan X.17c): one file per host, our own text, that installs the <c>xrmd</c> CLI of the
/// server's version from the public release and runs only <c>xrmd</c>: <c>solution pack</c>, <c>solution scan</c> and, when the binding has an app
/// file, <c>solution build --verify-folder</c>. The check is named <see cref="CheckName"/> on every host. The output is a pure function of its inputs
/// (the golden files pin it byte for byte).
/// </summary>
public static partial class GitChecksTemplates
{
    /// <summary>The name of the check (the job name, which is what a host lists as a required check).</summary>
    public const string CheckName = "xrmverse-solution-checks";

    /// <summary>The branch the proposal is written on.</summary>
    public const string Branch = "xrmverse/checks";

    /// <summary>The title of the pull request.</summary>
    public const string PullRequestTitle = "xrmverse: solution checks";

    /// <summary>Where the public releases of the CLI are.</summary>
    public const string ReleaseUrl = "https://github.com/pwbit/xrmverse/releases/download";

    private static readonly UTF8Encoding Utf8 = new(false);

    [GeneratedRegex(@"^\d+\.\d+\.\d+(-[0-9A-Za-z][0-9A-Za-z.-]*)?$")]
    private static partial Regex VersionPattern();

    /// <summary>The release version of a server build (<c>0.1.11+sha</c> gives <c>0.1.11</c>); null when it is not a release version.</summary>
    public static string? ReleaseVersion(string? informational)
    {
        var version = (informational ?? "").Split('+')[0].Trim();
        return VersionPattern().IsMatch(version) ? version : null;
    }

    /// <summary>The repository path of the file for <paramref name="host"/> (<c>github|azuredevops|gitlab</c>).</summary>
    public static string PathFor(string host) => host switch
    {
        GitHosts.GitHub => ".github/workflows/xrmverse-solution-checks.yml",
        GitHosts.AzureDevOps => ".azuredevops/xrmverse-solution-checks.yml",
        GitHosts.GitLab => ".gitlab/xrmverse-solution-checks.yml",
        _ => throw new ArgumentException($"Unknown Git host '{host}'.", nameof(host)),
    };

    /// <summary>The path and the content of the CI file for one binding, pinned to <paramref name="xrmdVersion"/> (a release version, never "latest").</summary>
    public static (string Path, byte[] Content) For(string host, GitBinding binding, string xrmdVersion) => For(host, [binding], xrmdVersion);

    /// <summary>
    /// The path and the content of the CI file for every binding of one repository (and branch): the file path and the branch are repository-wide, so one file
    /// holds one group of steps per bound solution, in the order of their folders (then their names). The install steps are written once.
    /// </summary>
    public static (string Path, byte[] Content) For(string host, IReadOnlyList<GitBinding> bindings, string xrmdVersion)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        if (bindings.Count == 0) throw new ArgumentException("At least one binding is required.", nameof(bindings));
        if (ReleaseVersion(xrmdVersion) != xrmdVersion) throw new ArgumentException("The xrmd version must be a release version such as 0.1.11.", nameof(xrmdVersion));
        var ordered = Ordered(bindings);
        var script = Script(ordered, xrmdVersion);
        var text = host switch
        {
            GitHosts.GitHub => GitHubFile(ordered[0], xrmdVersion, script),
            GitHosts.AzureDevOps => AzureFile(xrmdVersion, script),
            GitHosts.GitLab => GitLabFile(xrmdVersion, script),
            _ => throw new ArgumentException($"Unknown Git host '{host}'.", nameof(host)),
        };
        return (PathFor(host), Utf8.GetBytes(text));
    }

    private static List<GitBinding> Ordered(IReadOnlyList<GitBinding> bindings) =>
        [.. bindings.OrderBy(Folder, StringComparer.Ordinal).ThenBy(b => b.Solution, StringComparer.Ordinal)];

    /// <summary>The pull request body for one binding.</summary>
    public static string Body(string host, GitBinding binding, string xrmdVersion) => Body(host, [binding], xrmdVersion);

    /// <summary>The pull request body: what the file does for every bound solution, how to make the check required on this host, and for GitLab the line to add to <c>.gitlab-ci.yml</c>.</summary>
    public static string Body(string host, IReadOnlyList<GitBinding> bindings, string xrmdVersion)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        if (bindings.Count == 0) throw new ArgumentException("At least one binding is required.", nameof(bindings));
        var ordered = Ordered(bindings);
        var first = ordered[0];
        var b = new StringBuilder();
        b.Append("Adds `").Append(PathFor(host)).Append("`, the CI check `").Append(CheckName).Append(ordered.Count == 1 ? "` for the solution `" : "` for the solutions `")
            .Append(string.Join("`, `", ordered.Select(o => o.Solution))).Append("`.\n\n");
        b.Append("The job installs the `xrmd` CLI ").Append(xrmdVersion).Append(" (the version of the xrmverse server that wrote this file) from the public release, then runs:\n\n");
        foreach (var binding in ordered)
        {
            var prefix = ordered.Count == 1 ? "" : "`" + binding.Solution + "`: ";
            b.Append("- ").Append(prefix).Append("`xrmd solution pack ").Append(Folder(binding)).Append("`: the folder packs into a solution;\n");
            b.Append("- ").Append(prefix).Append("`xrmd solution scan ").Append(Folder(binding)).Append("`: no secret in the files;\n");
            if (AppFile(binding) is { } app)
                b.Append("- ").Append(prefix).Append("`xrmd solution build ").Append(app).Append(" --verify-folder ").Append(Folder(binding)).Append("`: the app file describes the solution.\n");
        }
        b.Append("\nReview it like any change: xrmverse wrote this one file on this branch only and never merges.\n\n");
        switch (host)
        {
            case GitHosts.GitHub:
                b.Append("To require it: in the branch protection (or ruleset) of `").Append(first.Branch).Append("`, add the required status check `").Append(CheckName).Append("`.\n");
                break;
            case GitHosts.AzureDevOps:
                b.Append("To require it: create the pipeline from this file, then add a build validation policy on `").Append(first.Branch)
                    .Append("` for that pipeline with the display name `").Append(CheckName).Append("` (the display name must be exactly that: it is how xrmverse tells that the check is required).\n");
                break;
            default:
                b.Append("GitLab reads one root `.gitlab-ci.yml`, which xrmverse never edits. After merging, add this to it:\n\n```yaml\ninclude:\n  - local: '")
                    .Append(PathFor(host)).Append("'\n```\n\nThen require the pipeline to succeed (merge request settings: pipelines must succeed).\n");
                break;
        }
        return b.ToString();
    }

    /// <summary>The bindings of <paramref name="all"/> that one checks file covers together with <paramref name="binding"/>: the same repository (host, server and path, case-insensitive, without <c>.git</c>) and the same bound branch.</summary>
    public static List<GitBinding> CoveredBy(GitBinding binding, IEnumerable<GitBinding> all)
    {
        ArgumentNullException.ThrowIfNull(binding);
        var key = RepositoryKey(binding);
        var list = all.Where(b => b.SolutionId != binding.SolutionId && RepositoryKey(b) == key && string.Equals(b.Branch, binding.Branch, StringComparison.Ordinal)).ToList();
        list.Add(binding);
        return Ordered(list);
    }

    private static string RepositoryKey(GitBinding binding)
    {
        var path = binding.Remote.AbsolutePath.Trim('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) path = path[..^4];
        return (binding.Host + "|" + binding.Remote.Host + ":" + binding.Remote.Port + "/" + path).ToLowerInvariant();
    }

    /// <summary>The app file as a repository path (no leading or trailing slash), or null when the binding has none.</summary>
    private static string? AppFile(GitBinding binding)
    {
        var app = binding.AppFile?.Trim('/');
        return string.IsNullOrEmpty(app) ? null : app;
    }

    private static string Folder(GitBinding binding)
    {
        var folder = binding.Folder.Trim('/');
        return folder.Length == 0 ? "." : folder;
    }

    private static string Sh(string value) => "'" + value.Replace("'", "'\\''") + "'";

    private static string Yaml(string value) => "'" + value.Replace("'", "''") + "'";

    /// <summary>The shell lines every host runs (one script, one step): the install once, then the checks of each binding.</summary>
    private static List<string> Script(IReadOnlyList<GitBinding> bindings, string version)
    {
        var lines = new List<string>
        {
            "set -euo pipefail",
            "export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1",
            $"XRMD_VERSION={version}",
            $"BASE={ReleaseUrl}/v$XRMD_VERSION",
            "BIN=\"$(mktemp -d)\"",
            "curl -fsSL -o \"$BIN/xrmd-linux-x64.tar.gz\" \"$BASE/xrmd-linux-x64.tar.gz\"",
            "curl -fsSL -o \"$BIN/SHA256SUMS\" \"$BASE/SHA256SUMS\"",
            "(cd \"$BIN\" && sha256sum -c --ignore-missing SHA256SUMS)",
            "tar -C \"$BIN\" -xzf \"$BIN/xrmd-linux-x64.tar.gz\" xrmd",
            "export PATH=\"$BIN:$PATH\"",
            "xrmd --version",
        };
        foreach (var binding in bindings)
        {
            var folder = Sh(Folder(binding));
            lines.Add($"xrmd solution pack {folder} --out \"$BIN/xrmverse-solution.zip\"");
            lines.Add($"xrmd solution scan {folder}");
            if (AppFile(binding) is { } app) lines.Add($"xrmd solution build {Sh(app)} --verify-folder {folder}");
        }
        return lines;
    }

    private static string Indented(IEnumerable<string> lines, string indent) => string.Concat(lines.Select(l => indent + l + "\n"));

    private static string Header(string version) =>
        "# Written by xrmverse for the check " + CheckName + ". It installs the xrmd CLI " + version + " from the public release and runs only xrmd.\n" +
        "# Review it like any change; xrmverse never merges.\n";

    private static string GitHubFile(GitBinding binding, string version, List<string> script) =>
        Header(version) +
        $"name: {CheckName}\n\n" +
        "on:\n  pull_request:\n    branches:\n      - " + Yaml(binding.Branch) + "\n\n" +
        "permissions:\n  contents: read\n\n" +
        "jobs:\n" +
        $"  {CheckName}:\n" +
        $"    name: {CheckName}\n" +
        "    runs-on: ubuntu-latest\n" +
        "    steps:\n" +
        "      - uses: actions/checkout@v4\n" +
        "      - name: Run the solution checks\n" +
        "        run: |\n" + Indented(script, "          ");

    private static string AzureFile(string version, List<string> script) =>
        Header(version) +
        "trigger: none\n\n" +
        "pool:\n  vmImage: ubuntu-latest\n\n" +
        "jobs:\n" +
        "  - job: xrmverse_solution_checks\n" +
        $"    displayName: {CheckName}\n" +
        "    steps:\n" +
        "      - checkout: self\n" +
        "      - bash: |\n" + Indented(script, "          ") +
        "        displayName: Run the solution checks\n";

    private static string GitLabFile(string version, List<string> script) =>
        Header(version) +
        $"{CheckName}:\n" +
        "  image: ubuntu:24.04\n" +
        "  rules:\n" +
        "    - if: '$CI_PIPELINE_SOURCE == \"merge_request_event\"'\n" +
        "  script:\n" +
        "    - apt-get update -qq && apt-get install -y -qq curl ca-certificates > /dev/null\n" +
        "    - |\n" + Indented(script, "      ");
}
