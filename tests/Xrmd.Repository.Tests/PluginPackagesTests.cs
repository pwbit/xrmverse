using System.Xml.Linq;
using FluentAssertions;

namespace Xrmd.Repository.Tests;

/// <summary>
/// The native plug-in packages (S.4c, Decisions 7 and 8): <c>Xrmd.Plugins</c> and <c>Xrmd.Plugins.Testing</c> at 1.0.0 with their
/// license, notice, README and release notes.
/// </summary>
public sealed class PluginPackagesTests
{
    private const string Notice =
        "xrmverse is an independent project and is not affiliated with, endorsed by or sponsored by Microsoft. Microsoft, Dataverse, " +
        "Dynamics 365 and Power Apps are trademarks of the Microsoft group of companies.";

    private static readonly string RepoRoot = ArchitectureTests.RepoRoot;

    public static TheoryData<string, string> Packages() => new()
    {
        {
            "src/Xrmd.Plugins",
            "1.0.0: the first stable release. Since 1.0.0-preview.1, IRecordService has QueryAsync(Query, CancellationToken) for typed " +
            "queries: a class of your own that implements IRecordService must add it. The assembly version stays 1.0.0.0: the server " +
            "accepts plug-ins built against any 1.x."
        },
        {
            "src/Xrmd.Plugins.Testing",
            "1.0.0: the first release: PluginContextBuilder, InMemoryRecordService, TestPluginLog, PluginRunner and PluginValues, to " +
            "unit-test native plug-ins without a server."
        },
    };

    [Theory]
    [MemberData(nameof(Packages))]
    public void Both_packages_are_1_0_0_with_license_notice_readme_and_release_notes(string folder, string releaseNotes)
    {
        var name = Path.GetFileName(folder);
        var project = XDocument.Load(Path.Combine(RepoRoot, folder, name + ".csproj"));
        string? Property(string property) => project.Descendants(property).SingleOrDefault()?.Value;

        Property("IsPackable").Should().Be("true");
        Property("PackageId").Should().Be(name);
        Property("Version").Should().Be("1.0.0");
        Property("AssemblyVersion").Should().Be("1.0.0.0", "the server compares the major only");
        Property("Description").Should().EndWith(" " + Notice);
        Property("PackageReadmeFile").Should().Be("README.md");
        Property("RepositoryUrl").Should().Be("https://github.com/pwbit/xrmverse");
        Property("RepositoryType").Should().Be("git");
        Property("PackageReleaseNotes").Should().Be(releaseNotes);

        var packed = project.Descendants("None")
            .Where(n => (string?)n.Attribute("Pack") == "true" && (string?)n.Attribute("PackagePath") == "\\")
            .Select(n => (string?)n.Attribute("Include"))
            .ToArray();
        packed.Should().BeEquivalentTo(@"..\..\NOTICE", "README.md");

        var readme = File.ReadAllText(Path.Combine(RepoRoot, folder, "README.md")).TrimEnd();
        readme.Should().StartWith("# " + name);
        readme.Should().Contain("https://xrmverse.com");
        readme.Should().EndWith(Notice, "the notice is the README's last paragraph");
        readme.Split('\n').Length.Should().BeInRange(15, 40);
    }
}
