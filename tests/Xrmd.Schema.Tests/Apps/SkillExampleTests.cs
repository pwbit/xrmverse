using FluentAssertions;
using Xrmd.Schema.Apps;

namespace Xrmd.Schema.Tests.Apps;

public class SkillExampleTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "skills", "xrmd-apps", "references", "app-yaml.md"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("skills/xrmd-apps/references/app-yaml.md not found above the test folder.");
    }

    [Fact]
    public void Skill_reference_example_is_the_fixture_and_parses()
    {
        var markdown = File.ReadAllText(Path.Combine(Root(), "skills", "xrmd-apps", "references", "app-yaml.md")).ReplaceLineEndings("\n");
        var start = markdown.IndexOf("```yaml\n", StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, "the reference has a yaml block");
        start += "```yaml\n".Length;
        var end = markdown.IndexOf("\n```", start, StringComparison.Ordinal);
        var block = markdown[start..end] + "\n";

        var fixture = File.ReadAllText(Path.Combine(Root(), "tests", "fixtures", "app-definitions", "project-tracker.yaml")).ReplaceLineEndings("\n");
        block.Should().Be(fixture);
        FluentActions.Invoking(() => AppYaml.Read(block)).Should().NotThrow();
    }

    [Fact]
    public void Skill_existing_org_example_is_the_fixture_and_parses()
    {
        var markdown = File.ReadAllText(Path.Combine(Root(), "skills", "xrmd-apps", "references", "app-yaml.md")).ReplaceLineEndings("\n");
        var heading = markdown.IndexOf("## Existing organizations", StringComparison.Ordinal);
        heading.Should().BeGreaterThanOrEqualTo(0, "the reference has the section 'Existing organizations'");
        var start = markdown.IndexOf("```yaml\n", heading, StringComparison.Ordinal);
        start.Should().BeGreaterThan(heading, "the section has a yaml block");
        start += "```yaml\n".Length;
        var end = markdown.IndexOf("\n```", start, StringComparison.Ordinal);
        var block = markdown[start..end] + "\n";

        var fixture = File.ReadAllText(Path.Combine(Root(), "tests", "fixtures", "app-definitions", "account-extension.yaml")).ReplaceLineEndings("\n");
        block.Should().Be(fixture);
        FluentActions.Invoking(() => AppYaml.Read(block)).Should().NotThrow();
    }
}
