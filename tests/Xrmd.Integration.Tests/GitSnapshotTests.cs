using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin.Git;
using Xrmd.Admin.Git.Hosts;
using Xrmd.Cli;
using Xrmd.Integration.Tests.Postgres;
using Xrmd.Schema.Apps;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Core;
using Xrmd.Solution;
using Xrmd.Solution.SourceLayout;
using Xrmd.TestSupport;
using static Xrmd.Integration.Tests.SecurityTestHelper;

namespace Xrmd.Integration.Tests;

/// <summary>Plan X.17b task 4: the snapshot of a bound solution, on SQL Server.</summary>
[Collection("app-definition")]
public sealed class GitSnapshotTests(XrmdFixture fx) : GitSnapshotTestsBase(fx);

/// <summary>The same tests on a PostgreSQL host of their own.</summary>
[Trait("Category", "Postgres")]
public sealed class GitSnapshotPostgresTests(PostgresFixture fx) : GitSnapshotTestsBase(fx), IClassFixture<PostgresFixture>;

public abstract class GitSnapshotTestsBase(XrmdFixture fx) : IAsyncLifetime
{
    private const string Publisher = "{ uniqueName: acmeweb, displayName: Acme Web, prefix: aw, optionValuePrefix: 12345 }";

    private const string AppYamlText = $$"""
        solution: { name: AcmeWeb, displayName: Acme Web, version: 1.0.0.0, publisher: {{Publisher}} }
        tables:
          - name: aw_job
            label: Job
            pluralLabel: Jobs
            ownership: user
            primaryName: { name: aw_name, label: Name, maxLength: 200 }
            columns:
              - { name: aw_due, type: datetime, label: Due }
              - { name: aw_contactid, type: lookup, target: contact, label: Contact }
            forms:
              main: { tabs: [{ label: General, sections: [{ label: Details, columns: 2, fields: [aw_name, aw_due, aw_contactid, ownerid] }] }] }
              quickCreate: { fields: [aw_name, aw_due] }
            views:
              - { name: Open Jobs, columns: [aw_name, aw_due], filter: { statecode: active }, sort: [{ column: aw_due }] }
        roles:
          - name: Job Planner
            privileges: { aw_job: { all: organization } }
        app:
          name: aw_Jobs
          displayName: Jobs
          roles: [Job Planner]
          navigation: [{ area: Work, groups: [{ group: Jobs, items: [aw_job] }] }]
        """;

    private string _dir = "";
    private bool _loggedIn;
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    private IMetadataStore Store => fx.App.Services.GetRequiredService<IMetadataStore>();

    private OrganizationService Admin => ServiceFor(fx, fx.AdminObjectId);

    private GitSnapshotBuilder Builder => fx.App.Services.GetRequiredService<GitSnapshotBuilder>();

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), "xgs", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        await CleanAsync();
        await fx.App.Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
    }

    public async Task DisposeAsync()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (DirectoryNotFoundException) { }
        await CleanAsync();
    }

    private async Task CleanAsync()
    {
        await TestEntities.EnsurePipeAsync(Store);
        await SolutionImportTests.ClearImportAsync(fx);
        await TestEntities.InSessionAsync(fx.ConnectionString, async s =>
        {
            foreach (var table in new[] { "aw_job", "aw_item" })
                if (Store.GetEntity(table) is not null) await Store.DeleteEntityAsync(s, table, default);
        });
        await ExecAsync("DELETE FROM data.systemuserroles WHERE roleid IN (SELECT roleid FROM data.role WHERE name = 'Job Planner')");
        await ExecAsync("DELETE FROM data.roleprivileges WHERE roleid IN (SELECT roleid FROM data.role WHERE name = 'Job Planner')");
        await ExecAsync("DELETE FROM data.role WHERE name = 'Job Planner'");
        await ExecAsync("DELETE FROM data.appmoduleroles");
        await ExecAsync("DELETE FROM data.appmodulecomponent");
    }

    private async Task ExecAsync(string sql)
    {
        await using var conn = await TestProvider.OpenAsync(fx.ConnectionString);
        await using var cmd = TestSql.Command(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class NoProcess : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No process may run.");
    }

    private async Task<int> CliAsync(params string[] args)
    {
        if (!_loggedIn)
        {
            _loggedIn = true;
            (await CliAsync("auth", "login", "--profile", "org", "--url", fx.BaseUrl, "--mode", "dev", "--object-id", fx.AdminObjectId.ToString())).Should().Be(0, _err.ToString());
        }
        _out.GetStringBuilder().Clear();
        _err.GetStringBuilder().Clear();
        var env = new CliEnvironment(_out, _err, new StringReader(""), false, fx.App.Server.CreateHandler(), Path.Combine(_dir, "config"), new NoProcess(), TimeProvider.System)
        {
            GetEnvironmentVariable = name => name == "XRMD_DEV_SIGNING_KEY" ? DevTokenFactory.SigningKey : null,
        };
        return await CliApp.RunAsync(args, env);
    }

    private async Task ImportAsync(string yaml)
    {
        var job = Guid.NewGuid();
        await Admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = AppSolutionBuilder.Zip(AppYaml.Read(yaml)), ImportJobId = job });
        await using var conn = await TestProvider.OpenAsync(fx.ConnectionString);
        await using var cmd = TestSql.Command($"SELECT data FROM data.importjob WHERE importjobid = '{job}'", conn);
        var log = (string)(await cmd.ExecuteScalarAsync())!;
        XElement.Parse(log).Descendants("result").Where(r => (string?)r.Attribute("result") is "failure").Select(r => r.ToString()).Should().BeEmpty();
    }

    private static GitBinding BindingOf(string solution, string? appFile) =>
        new(Guid.NewGuid(), solution, new Uri("https://github.com/acme/app.git"), "github", "main", "src/" + solution,
            new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc), Guid.NewGuid(), appFile);

    private async Task<GitSnapshot> SnapshotAsync(GitBinding binding)
    {
        await using var conn = await TestProvider.OpenAsync(fx.ConnectionString);
        return await Builder.BuildAsync(new DataSession(conn, null), binding, default);
    }

    [Fact]
    public async Task App_yaml_regenerated_when_appfile_set()
    {
        await ImportAsync(AppYamlText);
        var binding = BindingOf("AcmeWeb", "apps/AcmeWeb/app.yaml");
        var snapshot = await SnapshotAsync(binding);
        snapshot.R6Mismatches.Should().BeEmpty();

        // The folder is what `solution sync` writes: the export, unpacked, under the binding's folder.
        var export = SolutionUnpacker.Unpack(((ExportSolutionResponse)await Admin.ExecuteAsync(new ExportSolutionRequest { SolutionName = "AcmeWeb" })).ExportSolutionFile);
        foreach (var (path, bytes) in export) snapshot.Files["src/AcmeWeb/" + path].Should().Equal(bytes, path);
        snapshot.Files.Keys.Should().BeEquivalentTo(export.Keys.Select(k => "src/AcmeWeb/" + k).Concat(["apps/AcmeWeb/app.yaml", "apps/AcmeWeb/app.lock"]));

        // app.yaml is what `xrmd solution describe` writes for the same solution.
        var file = Path.Combine(_dir, "app.yaml");
        (await CliAsync("--profile", "org", "solution", "describe", "AcmeWeb", "--out", file)).Should().Be(0, _err.ToString());
        Encoding.UTF8.GetString(snapshot.Files["apps/AcmeWeb/app.yaml"]).Should().Be(await File.ReadAllTextAsync(file));

        // app.lock is what `describe --sync` records for it (the host the CLI reached the organization at is the only difference).
        (await CliAsync("--profile", "org", "solution", "describe", "AcmeWeb", "--sync", file)).Should().Be(0, _out + _err.ToString());
        var cli = AppLock.Read(await File.ReadAllTextAsync(Path.Combine(_dir, "app.lock")));
        var server = AppLock.Read(Encoding.UTF8.GetString(snapshot.Files["apps/AcmeWeb/app.lock"]));
        server.Solution.Should().Be(cli.Solution);
        server.OrganizationId.Should().Be(cli.OrganizationId);
        server.Components.Should().Equal(cli.Components);
        server.Components.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Same_state_gives_the_same_bytes_and_no_changes()
    {
        await ImportAsync(AppYamlText);
        var binding = BindingOf("AcmeWeb", "apps/AcmeWeb/app.yaml");
        var first = await SnapshotAsync(binding);
        var second = await SnapshotAsync(binding);
        second.Files.Keys.Should().Equal(first.Files.Keys);
        foreach (var (path, bytes) in first.Files) second.Files[path].Should().Equal(bytes, path);
        second.Changes(first.Files.ToDictionary(f => f.Key, f => GitBlob.Sha1(f.Value))).Should().BeEmpty();
        // Every path is inside the owned paths.
        first.Files.Keys.Should().OnlyContain(p => p.StartsWith("src/AcmeWeb/", StringComparison.Ordinal) || p == "apps/AcmeWeb/app.yaml" || p == "apps/AcmeWeb/app.lock");
    }

    [Fact]
    public async Task Without_an_appfile_only_the_folder_is_produced()
    {
        await ImportAsync(AppYamlText);
        var snapshot = await SnapshotAsync(BindingOf("AcmeWeb", null));
        snapshot.Files.Keys.Should().OnlyContain(p => p.StartsWith("src/AcmeWeb/", StringComparison.Ordinal));
        snapshot.R6Mismatches.Should().BeEmpty();
    }

    [Fact]
    public async Task A_solution_that_cannot_be_described_still_gets_its_folder_and_an_R6_note()
    {
        await ImportAsync(AppYamlText);
        // The app module leaves the solution: what remains has no app, so no definition can describe it.
        await ExecAsync("DELETE FROM data.solutioncomponent WHERE componenttype = 80 AND solutionid IN (SELECT solutionid FROM data.solution WHERE uniquename = 'AcmeWeb')");
        var snapshot = await SnapshotAsync(BindingOf("AcmeNoApp", "apps/AcmeNoApp/app.yaml") with { Solution = "AcmeWeb", Folder = "src/AcmeNoApp" });
        snapshot.Files.Keys.Should().NotBeEmpty().And.OnlyContain(p => p.StartsWith("src/AcmeNoApp/", StringComparison.Ordinal));
        snapshot.R6Mismatches.Should().ContainSingle().Which.Should().StartWith(GitSnapshotBuilder.NotGeneratedPrefix);
        // A remote app.yaml is left alone when it cannot be regenerated.
        snapshot.Changes(new Dictionary<string, string> { ["apps/AcmeNoApp/app.yaml"] = GitBlob.Sha1([1]) }).Should().NotContain(c => c.Path.StartsWith("apps/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_app_file_inside_the_folder_that_cannot_be_described_keeps_the_remote_app_files()
    {
        await ImportAsync(AppYamlText);
        await ExecAsync("DELETE FROM data.solutioncomponent WHERE componenttype = 80 AND solutionid IN (SELECT solutionid FROM data.solution WHERE uniquename = 'AcmeWeb')");
        var snapshot = await SnapshotAsync(BindingOf("AcmeWeb", "src/AcmeWeb/app.yaml"));
        snapshot.R6Mismatches.Should().ContainSingle().Which.Should().StartWith(GitSnapshotBuilder.NotGeneratedPrefix);
        var remote = new Dictionary<string, string>
        {
            ["src/AcmeWeb/app.yaml"] = GitBlob.Sha1([1]), ["src/AcmeWeb/app.lock"] = GitBlob.Sha1([2]), ["src/AcmeWeb/old.xml"] = GitBlob.Sha1([3]),
        };
        var deleted = snapshot.Changes(remote).Where(c => c.Kind == GitChangeKind.Delete).Select(c => c.Path).ToList();
        deleted.Should().Equal("src/AcmeWeb/old.xml");
    }
}
