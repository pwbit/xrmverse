using System.CommandLine;
using Xrmd.Solution;

namespace Xrmd.Cli.Commands;

/// <summary>
/// <c>xrmd solution scan &lt;folder&gt;</c> (X.17c): the secret scan of a Git-connected solution (<see cref="GitSecretScanner"/>, the same rules the server
/// runs before every commit), offline. A finding is path, line and rule, never the value.
/// </summary>
internal static class SolutionScan
{
    public static Command Build(CliContext ctx)
    {
        var folder = new Argument<DirectoryInfo>("folder") { Description = "The folder to scan (a solution source folder or the whole repository checkout)." };
        var command = new Command("scan",
            "Scan the text files of a folder for secrets (private keys, GitHub and GitLab tokens, AWS access keys, storage keys, shared access signatures, connection string "
            + "passwords) with the rules the server applies before it commits to a Git repository. Offline; the .git folder is skipped. Prints path, line and rule, never the value. "
            + "Exit code 0 when clean, 9 when there are findings, 2 when the folder cannot be read.") { folder };
        command.SetAction(async (parse, ct) =>
        {
            var dir = parse.GetValue(folder)!;
            if (!dir.Exists) throw new CliException(ExitCodes.Usage, $"Folder '{dir.FullName}' not found.");
            var files = await SolutionCommands.LocalSource(dir.FullName, () => Task.FromResult(Read(dir.FullName)));
            var findings = GitSecretScanner.Scan(files);
            if (ctx.Format == Output.OutputFormat.Json)
                ctx.Write(findings.Select(f => new { path = f.Path, line = f.Line, rule = f.Rule }).ToList());
            else if (findings.Count == 0)
                ctx.Env.Out.WriteLine($"No secrets found in {files.Count} file(s) under {dir.FullName}.");
            else
            {
                foreach (var f in findings) ctx.Env.Out.WriteLine($"{f.Path}:{f.Line}  {f.Rule}");
                ctx.Env.Out.WriteLine();
                ctx.Env.Out.WriteLine($"{findings.Count} finding(s) in {findings.Select(f => f.Path).Distinct(StringComparer.Ordinal).Count()} file(s). The values are not shown.");
            }
            return findings.Count == 0 ? ExitCodes.Ok : ExitCodes.Differences;
        });
        return command;
    }

    /// <summary>Every file under <paramref name="root"/> (relative path with <c>/</c> to its bytes), except under <c>.git</c> and behind links.</summary>
    private static Dictionary<string, byte[]> Read(string root)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                if (entry.LinkTarget is not null) continue;
                if (entry is DirectoryInfo sub)
                {
                    if (!string.Equals(sub.Name, ".git", StringComparison.Ordinal)) pending.Push(sub.FullName);
                }
                else files[Path.GetRelativePath(root, entry.FullName).Replace('\\', '/')] = File.ReadAllBytes(entry.FullName);
            }
        }
        return files;
    }
}
