using System.Net;
using System.Text.Json;
using FluentAssertions;
using Xrmd.Schema.Apps;
using Xrmd.Solution.SourceLayout;
using Xrmd.TestSupport;

namespace Xrmd.Cli.Tests;

/// <summary><c>xrmd solution describe --sync</c> (X.15c task 6) against a scripted organization that holds a built project tracker.</summary>
public sealed class SolutionDescribeSyncCommandTests : IDisposable
{
    private const string OrgUrl = "http://xrmd.test:5000";
    private const string Host = "xrmd.test:5000";
    private const string AllProjects = "view:ac_project|all projects";
    private static readonly Guid OrganizationId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "xrmd-describe-sync-tests", Guid.NewGuid().ToString("N"));

    public SolutionDescribeSyncCommandTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private string Yaml => Path.Combine(_root, "app.yaml");

    private string Lock => Path.Combine(_root, "app.lock");

    private static AppDefinition Tracker() =>
        AppYaml.Read(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "app-definitions", "project-tracker.yaml")));

    private static AppDefinition WithAllProjects(AppDefinition d, Func<IReadOnlyList<string>, IReadOnlyList<string>> columns) => d with
    {
        Ui = d.Ui.ToDictionary(p => p.Key, p => p.Key != "ac_project" ? p.Value : p.Value with
        {
            Views = p.Value.Views.Select(v => v.Name == "All Projects" ? v with { Columns = columns(v.Columns) } : v).ToList(),
        }),
    };

    /// <summary>"All Projects" as a person changes it in the web admin.</summary>
    private static AppDefinition ChangedInTheOrganization() => WithAllProjects(Tracker(), c => ["ac_budget", .. c.Where(x => x != "ac_budget")]);

    /// <summary>"All Projects" as an agent changes it in app.yaml.</summary>
    private static AppDefinition ChangedInYaml() => WithAllProjects(Tracker(), c => [.. c, "ac_startdate"]);

    private static OrgSnapshot Snapshot(SourceFiles export) =>
        new(new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase), [], new OrgSolution("ProjectTracker", false, export));

    /// <summary>The lock <c>build --import</c> writes after importing <paramref name="d"/>.</summary>
    private static AppLock LockOf(AppDefinition d, string host = Host, Guid? organizationId = null)
    {
        var export = AppSolutionBuilder.Folder(d);
        return new AppLock("ProjectTracker", host, organizationId ?? OrganizationId, AppSync.Sides(export, AppResolver.Resolve(d, Snapshot(export))).Definition);
    }

    private static async Task<TestCli> OrgCliAsync(AppDefinition inOrganization)
    {
        var exported = Convert.ToBase64String(AppSolutionBuilder.Zip(inOrganization));
        var cli = new TestCli(request =>
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
            if (url.EndsWith("/WhoAmI", StringComparison.Ordinal))
                return FakeHandler.Json(HttpStatusCode.OK, $$"""{"UserId":"33333333-3333-3333-3333-333333333333","BusinessUnitId":"11111111-1111-1111-1111-111111111111","OrganizationId":"{{OrganizationId}}"}""");
            if (url.Contains("RelationshipDefinitions?")) return FakeHandler.Json(HttpStatusCode.OK, """{"value":[]}""");
            if (url.Contains("businessunits")) return FakeHandler.Json(HttpStatusCode.OK, """{"value":[{"businessunitid":"11111111-1111-1111-1111-111111111111"}]}""");
            if (url.Contains("roles?")) return FakeHandler.Json(HttpStatusCode.OK, """{"value":[]}""");
            if (url.Contains("solutions?")) return FakeHandler.Json(HttpStatusCode.OK, """{"value":[{"uniquename":"ProjectTracker","ismanaged":false}]}""");
            if (url.EndsWith("/ExportSolution", StringComparison.Ordinal))
                return FakeHandler.Json(HttpStatusCode.OK, $$"""{"ExportSolutionFile":"{{exported}}"}""");
            return FakeHandler.Json(HttpStatusCode.NotFound, """{"error":{"code":"0x80060888","message":"not found"}}""");
        });
        (await cli.RunAsync("auth", "login", "--url", OrgUrl, "--profile", "org", "--mode", "dev")).Should().Be(0, cli.Err.ToString());
        return cli;
    }

    private void Given(AppDefinition yaml, AppLock? lockFile)
    {
        File.WriteAllText(Yaml, "# an agent's comment\n" + AppYamlWriter.Write(yaml));
        if (lockFile is not null) File.WriteAllText(Lock, lockFile.Write());
    }

    [Fact]
    public async Task Sync_without_profile_exits_3()
    {
        using var cli = await OrgCliAsync(Tracker());
        Given(Tracker(), LockOf(Tracker()));
        (await cli.RunAsync("solution", "describe", "ProjectTracker", "--sync", Yaml)).Should().Be(ExitCodes.Auth);
        cli.Handler.Requests.Should().NotContain(r => r.RequestUri!.AbsolutePath.Contains("/api/data/"));
    }

    [Fact]
    public async Task Sync_with_out_or_dry_run_without_sync_exits_2()
    {
        using var cli = await OrgCliAsync(Tracker());
        Given(Tracker(), LockOf(Tracker()));
        (await cli.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker", "--sync", Yaml, "--out", Path.Combine(_root, "x.yaml"))).Should().Be(ExitCodes.Usage);
        (await cli.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker", "--dry-run")).Should().Be(ExitCodes.Usage);
        cli.Err.ToString().Should().Contain("--sync");
    }

    [Fact]
    public async Task Sync_in_step_writes_nothing_and_exits_0()
    {
        using var cli = await OrgCliAsync(Tracker());
        Given(Tracker(), LockOf(Tracker()));
        var yaml = File.ReadAllText(Yaml);
        var lockText = File.ReadAllText(Lock);

        (await cli.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker", "--sync", Yaml)).Should().Be(0, cli.Err.ToString());

        cli.Out.ToString().Should().Contain("in step");
        File.ReadAllText(Yaml).Should().Be(yaml, "nothing was pulled: app.yaml keeps its comments");
        File.ReadAllText(Lock).Should().Be(lockText);
    }

    [Fact]
    public async Task Sync_pulls_a_change_made_in_the_organization_and_updates_the_lock()
    {
        using var cli = await OrgCliAsync(ChangedInTheOrganization());
        Given(Tracker(), LockOf(Tracker()));

        (await cli.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker", "--sync", Yaml)).Should().Be(0, cli.Err.ToString());

        cli.Out.ToString().Should().Contain($"pulled {AllProjects}").And.Contain("comments are not kept");
        var synced = AppYaml.Read(File.ReadAllText(Yaml));
        synced.Ui["ac_project"].Views.Single(v => v.Name == "All Projects").Columns.Should().Equal("ac_budget", "ac_name", "ac_status");
        File.ReadAllText(Yaml).Should().NotContain("# an agent's comment");
        AppLock.Read(File.ReadAllText(Lock)).Components[AllProjects].Should().Be(LockOf(ChangedInTheOrganization()).Components[AllProjects]);
        Directory.GetFiles(_root).Select(Path.GetFileName).Should().BeEquivalentTo(["app.yaml", "app.lock"], "the temporary files are moved into place");
        // The organization is only read.
        cli.Handler.Requests.Where(r => r.RequestUri!.AbsolutePath.Contains("/api/data/")).Should()
            .OnlyContain(r => r.Method == HttpMethod.Get || r.RequestUri!.AbsolutePath.EndsWith("/ExportSolution", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Sync_leaves_a_change_made_in_app_yaml_for_the_import()
    {
        using var cli = await OrgCliAsync(Tracker());
        Given(ChangedInYaml(), LockOf(Tracker()));
        var yaml = File.ReadAllText(Yaml);
        var lockText = File.ReadAllText(Lock);

        (await cli.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker", "--sync", Yaml)).Should().Be(0, cli.Err.ToString());

        cli.Out.ToString().Should().Contain($"pushed {AllProjects} (left for build --import)");
        File.ReadAllText(Yaml).Should().Be(yaml);
        File.ReadAllText(Lock).Should().Be(lockText, "a pushed component keeps its lock entry");
    }

    [Fact]
    public async Task Sync_conflict_exits_9_and_writes_nothing()
    {
        using var cli = await OrgCliAsync(ChangedInTheOrganization());
        Given(ChangedInYaml(), LockOf(Tracker()));
        var yaml = File.ReadAllText(Yaml);
        var lockText = File.ReadAllText(Lock);

        (await cli.RunAsync("-o", "json", "--profile", "org", "solution", "describe", "ProjectTracker", "--sync", Yaml)).Should().Be(ExitCodes.Differences, cli.Err.ToString());

        var result = JsonDocument.Parse(cli.Out.ToString()).RootElement;
        result.GetProperty("written").GetBoolean().Should().BeFalse();
        var items = result.GetProperty("items").EnumerateArray().ToList();
        var conflict = items.Single(i => i.GetProperty("action").GetString() == "conflict");
        conflict.GetProperty("component").GetString().Should().Be(AllProjects);
        conflict.GetProperty("detail").GetString().Should().Contain("organization").And.Contain("app.yaml");
        items.Should().Contain(i => i.GetProperty("action").GetString() == "inStep");
        File.ReadAllText(Yaml).Should().Be(yaml);
        File.ReadAllText(Lock).Should().Be(lockText);
    }

    [Fact]
    public async Task Dry_run_prints_the_plan_and_writes_nothing()
    {
        using var cli = await OrgCliAsync(ChangedInTheOrganization());
        Given(Tracker(), LockOf(Tracker()));
        var yaml = File.ReadAllText(Yaml);
        var lockText = File.ReadAllText(Lock);

        (await cli.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker", "--sync", Yaml, "--dry-run")).Should().Be(0, cli.Err.ToString());

        cli.Out.ToString().Should().Contain($"pulled {AllProjects}").And.Contain("dry run");
        File.ReadAllText(Yaml).Should().Be(yaml);
        File.ReadAllText(Lock).Should().Be(lockText);
    }

    [Fact]
    public async Task Sync_without_a_lock_lists_differences_as_conflicts()
    {
        using var cli = await OrgCliAsync(ChangedInTheOrganization());
        Given(Tracker(), null);

        (await cli.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker", "--sync", Yaml)).Should().Be(ExitCodes.Differences, cli.Err.ToString());

        cli.Out.ToString().Should().Contain($"conflict {AllProjects}: no app.lock").And.Contain("No app.lock was created");
        File.Exists(Lock).Should().BeFalse("a lock of the in-step components only would turn the conflicts into pulls and pushes");

        // A second run still has no baseline: the same conflict.
        (await cli.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker", "--sync", Yaml)).Should().Be(ExitCodes.Differences, cli.Err.ToString());
        cli.Out.ToString().Should().Contain($"conflict {AllProjects}: no app.lock").And.Contain("No app.lock was created");
        File.Exists(Lock).Should().BeFalse();
    }

    [Fact]
    public async Task Sync_without_a_lock_and_without_conflicts_creates_the_lock()
    {
        using var cli = await OrgCliAsync(Tracker());
        Given(Tracker(), null);

        (await cli.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker", "--sync", Yaml)).Should().Be(0, cli.Err.ToString());

        AppLock.Read(File.ReadAllText(Lock)).Components.Should().Equal(LockOf(Tracker()).Components);
    }

    [Fact]
    public async Task Sync_with_a_lock_of_another_organization_exits_2()
    {
        using var cli = await OrgCliAsync(ChangedInTheOrganization());
        var other = Guid.Parse("55555555-5555-5555-5555-555555555555");
        Given(Tracker(), LockOf(Tracker(), "other.example.com", other));
        var yaml = File.ReadAllText(Yaml);
        var lockText = File.ReadAllText(Lock);

        (await cli.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker", "--sync", Yaml)).Should().Be(ExitCodes.Usage);

        cli.Err.ToString().Should().Contain($"app.lock is for other.example.com (organization {other})");
        File.ReadAllText(Yaml).Should().Be(yaml);
        File.ReadAllText(Lock).Should().Be(lockText);
        cli.Handler.Requests.Should().NotContain(r => r.RequestUri!.AbsolutePath.EndsWith("/ExportSolution", StringComparison.Ordinal), "the lock is refused before the solution is read");
    }

    [Fact]
    public async Task Sync_of_a_definition_of_another_solution_exits_2()
    {
        using var cli = await OrgCliAsync(Tracker());
        Given(Tracker() with { Solution = Tracker().Solution with { Name = "Other" } }, null);

        (await cli.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker", "--sync", Yaml)).Should().Be(ExitCodes.Usage);

        cli.Err.ToString().Should().Contain("'Other'");
    }
}
