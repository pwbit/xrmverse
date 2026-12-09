using System.Text.RegularExpressions;
using FluentAssertions;

namespace Xrmd.Cli.Tests;

/// <summary>
/// Every <c>xrmd …</c> line of the app skill (<c>skills/xrmd-apps/SKILL.md</c>), in its code blocks and in inline code, names commands and
/// options that the CLI's help lists (X.15c spec §8): an agent copies these lines as they are.
/// </summary>
public sealed class SkillCommandLinesTests
{
    private static readonly Regex Inline = new(@"`(xrmd [^`]+)`", RegexOptions.CultureInvariant);
    private static readonly Regex Token = new("\"[^\"]*\"|'[^']*'|\\S+", RegexOptions.CultureInvariant);

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "skills", "xrmd-apps", "SKILL.md"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("skills/xrmd-apps/SKILL.md not found above the test folder.");
    }

    /// <summary>The <c>xrmd</c> command lines of the markdown: lines of code blocks that start with <c>xrmd</c> (less a trailing <c># comment</c>), and inline code.</summary>
    internal static List<string> CommandLines(string markdown)
    {
        var lines = new List<string>();
        var inBlock = false;
        foreach (var raw in markdown.ReplaceLineEndings("\n").Split('\n'))
        {
            if (raw.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inBlock = !inBlock;
                continue;
            }
            if (inBlock)
            {
                var line = raw.Trim();
                if (!line.StartsWith("xrmd ", StringComparison.Ordinal)) continue;
                var comment = Regex.Match(line, @"\s#\s");
                lines.Add((comment.Success ? line[..comment.Index] : line).Trim());
            }
            else
                lines.AddRange(Inline.Matches(raw).Select(m => m.Groups[1].Value.Trim()));
        }
        return lines;
    }

    private readonly Dictionary<string, (HashSet<string> Commands, HashSet<string> Options)> _help = new(StringComparer.Ordinal);

    /// <summary>The subcommands and the options (every alias) the help of <paramref name="path"/> lists.</summary>
    private async Task<(HashSet<string> Commands, HashSet<string> Options)> HelpAsync(TestCli cli, IReadOnlyList<string> path)
    {
        var key = string.Join(' ', path);
        if (_help.TryGetValue(key, out var known)) return known;
        (await cli.RunAsync([.. path, "--help"])).Should().Be(0, $"xrmd {key} --help: {cli.Err}");
        var commands = new HashSet<string>(StringComparer.Ordinal);
        var options = new HashSet<string>(StringComparer.Ordinal);
        string? section = null;
        foreach (var line in cli.Out.ToString().ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.Length > 0 && !char.IsWhiteSpace(line[0])) { section = line.TrimEnd(':'); continue; }
            var names = line.Trim();
            var gap = names.IndexOf("  ", StringComparison.Ordinal);
            if (gap > 0) names = names[..gap];
            if (names.Length == 0) continue;
            if (section == "Commands") commands.Add(names.Split(' ')[0]);
            else if (section == "Options")
                foreach (var name in names.Split(", ")) options.Add(name.Split(' ')[0]);
        }
        return _help[key] = (commands, options);
    }

    [Theory]
    [InlineData("xrmd-apps", "solution describe")]
    [InlineData("xrmd-solutions", "solution session cancel")]
    public async Task Every_xrmd_line_of_a_skill_exists_in_the_help(string skill, string expectedLine)
    {
        var lines = CommandLines(File.ReadAllText(Path.Combine(Root(), "skills", skill, "SKILL.md")));
        lines.Should().Contain(l => l.Contains(expectedLine, StringComparison.Ordinal), "the skill shows its commands");
        using var cli = new TestCli();
        var problems = new List<string>();
        foreach (var line in lines)
        {
            var tokens = Token.Matches(line).Select(m => m.Value).Skip(1).ToList();
            var path = new List<string>();
            var help = await HelpAsync(cli, path);
            foreach (var token in tokens)
            {
                if (token.StartsWith('-'))
                {
                    var option = token.Split('=')[0];
                    if (!help.Options.Contains(option)) problems.Add($"{line}: 'xrmd {string.Join(' ', path)}' has no option {option}");
                }
                else if (help.Commands.Contains(token))
                {
                    path.Add(token);
                    help = await HelpAsync(cli, path);
                }
                else if (help.Commands.Count > 0 && !token.StartsWith('<'))
                {
                    // A group takes no argument: a word after it must be one of its commands (a placeholder such as <group> stands for one).
                    problems.Add($"{line}: 'xrmd {string.Join(' ', path)}' has no command {token}".Replace("'xrmd ' has", "'xrmd' has", StringComparison.Ordinal));
                    break;
                }
            }
        }
        problems.Should().BeEmpty(string.Join("\n", problems));
    }

    [Fact]
    public void Command_lines_are_read_from_code_blocks_and_inline_code()
    {
        var lines = CommandLines("Run `xrmd solution list` first.\n```bash\nxrmd solution build app.yaml --check   # offline\necho xrmd no\n```\n");
        lines.Should().Equal("xrmd solution list", "xrmd solution build app.yaml --check");
    }
}
