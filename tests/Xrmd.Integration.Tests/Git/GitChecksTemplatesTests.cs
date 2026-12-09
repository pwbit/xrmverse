using System.Text;
using FluentAssertions;
using Xrmd.Admin.Git;

namespace Xrmd.Integration.Tests.Git;

/// <summary>Plan X.17c, task 4: the CI file of the required checks, pinned byte for byte per host, with and without an app file.</summary>
public sealed class GitChecksTemplatesTests
{
    private const string Version = "0.1.11";

    private static GitBinding Binding(string host, string? appFile) =>
        new(Guid.Empty, "acme_sales", new Uri("https://example.com/acme/app.git"), host, "main", "src/acme_sales", DateTime.UnixEpoch, Guid.Empty, appFile);

    private static string Golden(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Git", "Golden", name));

    [Theory]
    [InlineData("github", null, "checks-github.yml", ".github/workflows/xrmverse-solution-checks.yml")]
    [InlineData("github", "apps/sales/app.yaml", "checks-github-app.yml", ".github/workflows/xrmverse-solution-checks.yml")]
    [InlineData("azuredevops", null, "checks-azuredevops.yml", ".azuredevops/xrmverse-solution-checks.yml")]
    [InlineData("azuredevops", "apps/sales/app.yaml", "checks-azuredevops-app.yml", ".azuredevops/xrmverse-solution-checks.yml")]
    [InlineData("gitlab", null, "checks-gitlab.yml", ".gitlab/xrmverse-solution-checks.yml")]
    [InlineData("gitlab", "apps/sales/app.yaml", "checks-gitlab-app.yml", ".gitlab/xrmverse-solution-checks.yml")]
    public void The_file_is_pinned_per_host(string host, string? appFile, string golden, string path)
    {
        var (actualPath, content) = GitChecksTemplates.For(host, Binding(host, appFile), Version);

        actualPath.Should().Be(path);
        Encoding.UTF8.GetString(content).Should().Be(Golden(golden));
        content.Take(3).Should().NotBeEquivalentTo(new byte[] { 0xEF, 0xBB, 0xBF }, "no byte order mark");
    }

    [Theory]
    [InlineData("github", "checks-github-two.yml")]
    [InlineData("azuredevops", "checks-azuredevops-two.yml")]
    [InlineData("gitlab", "checks-gitlab-two.yml")]
    public void Two_bindings_of_one_repository_give_one_file_with_a_group_per_solution_ordered_by_folder(string host, string golden)
    {
        var sales = Binding(host, "/apps/sales/app.yaml/");
        var service = Binding(host, null) with { Solution = "acme_service", Folder = "src/acme_service/" };

        var (path, content) = GitChecksTemplates.For(host, [sales, service], Version);
        var (_, reversed) = GitChecksTemplates.For(host, [service, sales], Version);

        path.Should().Be(GitChecksTemplates.PathFor(host));
        Encoding.UTF8.GetString(content).Should().Be(Golden(golden));
        reversed.Should().Equal(content, "the order of the input does not matter");
    }

    [Fact]
    public void An_app_file_is_normalized_like_the_folder()
    {
        var text = Encoding.UTF8.GetString(GitChecksTemplates.For("github", Binding("github", "/apps/sales/app.yaml/"), Version).Content);

        text.Should().Contain("xrmd solution build 'apps/sales/app.yaml' --verify-folder 'src/acme_sales'");
    }

    [Fact]
    public void The_same_repository_is_recognised_across_spellings_but_not_another_branch_or_repository()
    {
        var self = Binding("github", null) with { SolutionId = Guid.NewGuid() };
        var same = self with { SolutionId = Guid.NewGuid(), Solution = "b", Folder = "src/b", Remote = new Uri("https://EXAMPLE.com/Acme/App/") };
        var sameToo = self with { SolutionId = Guid.NewGuid(), Solution = "e", Folder = "src/e" };
        var otherRepo = self with { SolutionId = Guid.NewGuid(), Solution = "c", Remote = new Uri("https://example.com/acme/other.git") };
        var otherBranch = self with { SolutionId = Guid.NewGuid(), Solution = "d", Branch = "dev" };

        GitChecksTemplates.CoveredBy(self, [sameToo, same, otherRepo, otherBranch, self]).Select(b => b.Solution).Should().Equal("acme_sales", "b", "e");
    }

    [Theory]
    [InlineData("github")]
    [InlineData("azuredevops")]
    [InlineData("gitlab")]
    public void The_file_runs_only_xrmd_pinned_to_the_version_never_latest(string host)
    {
        var text = Encoding.UTF8.GetString(GitChecksTemplates.For(host, Binding(host, "apps/sales/app.yaml"), Version).Content);

        text.Should().Contain("XRMD_VERSION=0.1.11").And.Contain("solution pack").And.Contain("solution scan").And.Contain("--verify-folder")
            .And.Contain(GitChecksTemplates.CheckName);
        text.Should().NotContain("/latest").And.NotContain("=latest").And.NotContain("@latest"); // a runner image may be called ubuntu-latest, a release never is
        text.Should().NotContain("\r");
    }

    [Fact]
    public void Without_an_app_file_there_is_no_build_step()
    {
        Encoding.UTF8.GetString(GitChecksTemplates.For("github", Binding("github", null), Version).Content).Should().NotContain("solution build");
    }

    [Theory]
    [InlineData("latest")]
    [InlineData("")]
    [InlineData("1.0")]
    [InlineData("0.1.11; rm -rf /")]
    public void A_version_that_is_not_a_release_is_refused(string version)
    {
        var act = () => GitChecksTemplates.For("github", Binding("github", null), version);

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("0.1.11+4671cdd", "0.1.11")]
    [InlineData("1.0.0", "1.0.0")]
    [InlineData("0.2.0-rc.1+abc", "0.2.0-rc.1")]
    [InlineData("unknown", null)]
    [InlineData(null, null)]
    public void The_release_version_is_the_informational_version_without_build_metadata(string? informational, string? expected) =>
        GitChecksTemplates.ReleaseVersion(informational).Should().Be(expected);

    [Fact]
    public void A_folder_with_a_quote_cannot_break_out_of_the_script()
    {
        var binding = Binding("github", null) with { Folder = "src/it's" };

        var text = Encoding.UTF8.GetString(GitChecksTemplates.For("github", binding, Version).Content);

        text.Should().Contain("'src/it'\\''s'");
    }

    [Fact]
    public void The_gitlab_body_carries_the_include_line_and_the_others_do_not()
    {
        GitChecksTemplates.Body("gitlab", Binding("gitlab", null), Version).Should().Contain("include:").And.Contain("local: '.gitlab/xrmverse-solution-checks.yml'");
        GitChecksTemplates.Body("github", Binding("github", null), Version).Should().NotContain("include:").And.Contain("required status check");
        GitChecksTemplates.Body("azuredevops", Binding("azuredevops", "apps/sales/app.yaml"), Version).Should().Contain("build validation policy")
            .And.Contain("xrmd solution build apps/sales/app.yaml --verify-folder src/acme_sales");
    }
}
