using System.IO.Compression;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Xrmd.Metadata.Sdk;
using Xrmd.Solution;
using Xrmd.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin.Git;
using Xrmd.Integration.Tests.Postgres;
using Xrmd.Metadata;

namespace Xrmd.Integration.Tests;

[CollectionDefinition("git-binding")]
public class GitBindingCollection : ICollectionFixture<XrmdFixture>;

/// <summary>Plan X.17a, task 2: <see cref="GitRemote"/> rules (no database).</summary>
public sealed class GitRemoteTests
{
    [Theory]
    [InlineData("https://github.com/acme/app.git", null, "github")]
    [InlineData("https://GitHub.com/acme/app", "github", "github")]
    [InlineData("https://dev.azure.com/acme/proj/_git/app", null, "azuredevops")]
    [InlineData("https://acme.visualstudio.com/proj/_git/app", null, "azuredevops")]
    [InlineData("https://gitlab.com/acme/app.git", null, "gitlab")]
    [InlineData("https://git.example.com/acme/app.git", "gitlab", "gitlab")]
    [InlineData("https://git.example.com/acme/app.git", "GitHub", "github")]
    [InlineData("https://git.example.com/acme/app.git", "azuredevops", "azuredevops")]
    public void Host_is_detected_or_given(string url, string? host, string expected)
    {
        var (remote, kind) = GitRemote.Parse(url, host);
        kind.Should().Be(expected);
        remote.Scheme.Should().Be("https");
    }

    [Theory]
    [InlineData("http://github.com/acme/app.git", null)]
    [InlineData("ssh://git@github.com/acme/app.git", null)]
    [InlineData("git@github.com:acme/app.git", null)]
    [InlineData("", null)]
    [InlineData("https://user:pw@github.com/acme/app.git", null)]
    [InlineData("https://github.com/acme/app.git?x=1", null)]
    [InlineData("https://git.example.com/acme/app.git", null)]
    [InlineData("https://git.example.com/acme/app.git", "bitbucket")]
    [InlineData("https://github.com/acme/app.git", "gitlab")]
    public void Unacceptable_remotes_are_refused(string url, string? host)
    {
        var parse = () => GitRemote.Parse(url, host);
        parse.Should().Throw<XrmdFaultException>();
    }

    [Fact]
    public void Detail_is_cut_to_the_limit_with_an_ellipsis()
    {
        GitEventLog.Truncate(new string('x', 2000)).Should().HaveLength(2000).And.NotEndWith("...");
        var cut = GitEventLog.Truncate(new string('x', 5000));
        cut.Should().HaveLength(GitEventLog.MaxDetailLength).And.EndWith("...");
    }
}

/// <summary>The binding tables and stores (migration 0023) on the run's engine.</summary>
[Collection("git-binding")]
public sealed class GitBindingStoreTests(XrmdFixture fx) : GitBindingStoreTestsBase(fx);

/// <summary>The same tests on a PostgreSQL host of their own.</summary>
[Trait("Category", "Postgres")]
public sealed class GitBindingStorePostgresTests(PostgresFixture fx) : GitBindingStoreTestsBase(fx), IClassFixture<PostgresFixture>;

public abstract class GitBindingStoreTestsBase(XrmdFixture fx) : IAsyncLifetime
{
    private readonly GitBindingStore _bindings = new();
    private readonly GitEventLog _events = new();
    private readonly OrganizationProfileStore _profile = new();
    private readonly string _tag = "t" + Guid.NewGuid().ToString("N")[..8];

    private IDbConnectionFactory Factory => fx.App.Services.GetRequiredService<IDbConnectionFactory>();

    private async Task<T> InSessionAsync<T>(Func<DataSession, Task<T>> work)
    {
        await using var conn = await Factory.OpenAsync(default);
        return await work(new DataSession(conn, null));
    }

    private GitBinding Binding(string solution) =>
        new(Guid.NewGuid(), solution, new Uri("https://github.com/acme/app.git"), "github", "main", $"src/{solution}",
            new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc), Guid.NewGuid());

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await using var conn = await Factory.OpenAsync(default);
        var s = new DataSession(conn, null);
        foreach (var b in await _bindings.ListAsync(s, default).ContinueWith(t => t.Result.Where(b => b.Solution.StartsWith(_tag, StringComparison.Ordinal))))
            await _bindings.DeleteAsync(s, b.Solution, default);
        await using var cmd = s.Command("DELETE FROM meta.git_event WHERE solution LIKE @p");
        cmd.AddParameter("@p", System.Data.DbType.String, _tag + "%", -1);
        await cmd.ExecuteNonQueryAsync();
        await _profile.SetKindAsync(s, null, default);
    }

    [Fact]
    public void Default_folder_is_src_and_the_solution_name()
    {
        GitBinding.DefaultFolder("Acme_Sales").Should().Be("src/Acme_Sales");
    }

    [Theory]
    [InlineData("remote")]
    [InlineData("folder")]
    [InlineData("branch")]
    [InlineData("solution")]
    public async Task Over_long_binding_values_are_refused_before_any_sql(string column)
    {
        var b = Binding(_tag + "_len");
        b = column switch
        {
            "remote" => b with { Remote = new Uri("https://github.com/acme/" + new string('a', 1010)) },
            "folder" => b with { Folder = new string('f', 513) },
            "branch" => b with { Branch = new string('b', 256) },
            _ => b with { Solution = new string('s', 129) },
        };
        var insert = async () => await InSessionAsync(async s => { await _bindings.InsertAsync(s, b, new GitCredential("token", "v1:k:x"), default); return 0; });
        (await insert.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be(column);
        (await InSessionAsync(s => _bindings.ListAsync(s, default))).Should().NotContain(x => x.SolutionId == b.SolutionId);
    }

    [Fact]
    public async Task Values_at_the_limit_are_stored()
    {
        var b = Binding(_tag + "_max") with { Folder = new string('f', 512), Branch = new string('b', 255) };
        await InSessionAsync(async s => { await _bindings.InsertAsync(s, b, new GitCredential("token", "v1:k:x"), default); return 0; });
        (await InSessionAsync(s => _bindings.GetAsync(s, b.Solution, default)))!.Folder.Should().HaveLength(512);
    }

    [Fact]
    public async Task A_binding_time_that_is_not_utc_is_refused()
    {
        foreach (var kind in new[] { DateTimeKind.Local, DateTimeKind.Unspecified })
        {
            var b = Binding(_tag + "_kind") with { CreatedOn = new DateTime(2026, 12, 8, 10, 0, 0, kind) };
            var insert = async () => await InSessionAsync(async s => { await _bindings.InsertAsync(s, b, new GitCredential("token", "v1:k:x"), default); return 0; });
            (await insert.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain("UTC");
        }
    }

    [Theory]
    [InlineData("correlationid")]
    [InlineData("kind")]
    [InlineData("solution")]
    public async Task Over_long_event_values_are_refused_before_any_sql(string column)
    {
        var (kind, solution, correlation) = ("bind", _tag + "_ev", "c");
        if (column == "correlationid") correlation = new string('c', 129);
        else if (column == "kind") kind = new string('k', 65);
        else solution = new string('s', 129);
        var write = async () => await InSessionAsync(async s => { await _events.WriteAsync(s, Guid.NewGuid(), kind, solution, "d", correlation, default); return 0; });
        (await write.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be(column);
    }

    [Fact]
    public async Task Text_columns_compare_case_sensitively_except_the_solution_name()
    {
        var b = Binding(_tag + "_case") with { Branch = "Main" };
        await InSessionAsync(async s => { await _bindings.InsertAsync(s, b, new GitCredential("token", "v1:k:x"), default); return 0; });
        (await InSessionAsync(s => _bindings.GetAsync(s, b.Solution.ToUpperInvariant(), default))).Should().NotBeNull("the solution unique name is case-insensitive");
        (await InSessionAsync(s => _bindings.GetAsync(s, b.Solution, default)))!.Branch.Should().Be("Main");
    }

    [Fact]
    public async Task A_bound_solutions_export_has_no_trace_of_the_binding()
    {
        await TestEntities.EnsurePipeAsync(fx.App.Services.GetRequiredService<IMetadataStore>());
        await fx.App.Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
        await SolutionImportTests.ClearImportAsync(fx);
        var admin = SecurityTestHelper.ServiceFor(fx, fx.AdminObjectId);
        const string remote = "https://git-binding-export-probe.example.com/secret-org/secret-repo.git";
        var binding = Binding(SolutionFixtureZip.FixtureName) with { Remote = new Uri(remote), Branch = "probe-branch" };
        try
        {
            await admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = SolutionFixtureZip.Build(), ImportJobId = Guid.NewGuid() });
            await InSessionAsync(async s => { await _bindings.InsertAsync(s, binding, new GitCredential("token", "v1:k:probe-secret-value"), default); return 0; });

            var zip = ((ExportSolutionResponse)await admin.ExecuteAsync(new ExportSolutionRequest { SolutionName = SolutionFixtureZip.FixtureName })).ExportSolutionFile;
            using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
            foreach (var entry in archive.Entries)
            {
                using var ms = new MemoryStream();
                await using (var stream = entry.Open()) await stream.CopyToAsync(ms);
                var text = System.Text.Encoding.UTF8.GetString(ms.ToArray());
                text.Should().NotContain("git-binding-export-probe", entry.FullName);
                text.Should().NotContain("secret-repo", entry.FullName);
                text.Should().NotContain("probe-secret-value", entry.FullName);
                text.Should().NotContain("probe-branch", entry.FullName);
            }
        }
        finally
        {
            await InSessionAsync(s => _bindings.DeleteAsync(s, binding.Solution, default));
            await SolutionImportTests.ClearImportAsync(fx);
        }
    }

    [Fact]
    public async Task Migration_runs_twice()
    {
        var database = "xrmd_git_" + Guid.NewGuid().ToString("N");
        await TestProvider.CreateDatabaseAsync(fx.ConnectionString, database);
        var factory = TestProvider.Factory(TestProvider.WithDatabase(fx.ConnectionString, database));
        var migrator = new SchemaMigrator(factory);
        await migrator.MigrateAsync();
        await migrator.MigrateAsync();

        await using var conn = await factory.OpenAsync();
        var s = new DataSession(conn, null);
        await using (var count = s.Command("SELECT COUNT(*) FROM meta.organization_profile"))
            Convert.ToInt32(await count.ExecuteScalarAsync()).Should().Be(1, "the profile is one row, however often the migration ran");
        (await _profile.GetKindAsync(s, default)).Should().BeNull();

        (await migrator.GetStatusAsync()).PendingMigrations.Should().Be(0);
    }

    [Fact]
    public async Task Binding_round_trips()
    {
        var binding = Binding(_tag + "_acme");
        var credential = new GitCredential(GitCredentialKinds.Token, "v1:abcd1234:" + new string('A', 3000));
        await InSessionAsync(async s => { await _bindings.InsertAsync(s, binding, credential, default); return 0; });

        var read = await InSessionAsync(s => _bindings.GetAsync(s, binding.Solution, default));
        read.Should().BeEquivalentTo(binding);
        read!.CreatedOn.Kind.Should().Be(DateTimeKind.Utc);
        (await InSessionAsync(s => _bindings.GetCredentialAsync(s, binding.SolutionId, default))).Should().Be(credential);
        (await InSessionAsync(s => _bindings.ListAsync(s, default))).Select(b => b.Solution).Should().Contain(binding.Solution);

        (await InSessionAsync(s => _bindings.ReplaceCredentialAsync(s, binding.SolutionId, new GitCredential(GitCredentialKinds.GitHubApp, "v1:k:x"), default)))
            .Should().BeTrue();
        (await InSessionAsync(s => _bindings.GetCredentialAsync(s, binding.SolutionId, default)))!.Kind.Should().Be("githubApp");

        (await InSessionAsync(s => _bindings.DeleteAsync(s, binding.Solution, default))).Should().BeTrue();
        (await InSessionAsync(s => _bindings.GetAsync(s, binding.Solution, default))).Should().BeNull();
        (await InSessionAsync(s => _bindings.GetCredentialAsync(s, binding.SolutionId, default))).Should().BeNull("the credential goes with the binding");
        (await InSessionAsync(s => _bindings.DeleteAsync(s, binding.Solution, default))).Should().BeFalse();
    }

    [Fact]
    public async Task App_file_round_trips_and_is_null_by_default()
    {
        var none = Binding(_tag + "_noapp");
        var withApp = Binding(_tag + "_app") with { AppFile = "apps/ProjectTracker/app.yaml" };
        var max = Binding(_tag + "_appmax") with { AppFile = new string('a', 400 - ".yaml".Length) + ".yaml" };
        var credential = new GitCredential(GitCredentialKinds.Token, "v1:k:x");
        await InSessionAsync(async s =>
        {
            foreach (var b in new[] { none, withApp, max }) await _bindings.InsertAsync(s, b, credential, default);
            return 0;
        });
        (await InSessionAsync(s => _bindings.GetAsync(s, none.Solution, default)))!.AppFile.Should().BeNull();
        (await InSessionAsync(s => _bindings.GetAsync(s, withApp.Solution, default)))!.AppFile.Should().Be("apps/ProjectTracker/app.yaml");
        (await InSessionAsync(s => _bindings.GetAsync(s, max.Solution, default)))!.AppFile.Should().HaveLength(400);
    }

    [Theory]
    [InlineData("/apps/app.yaml")]
    [InlineData("apps/../app.yaml")]
    [InlineData("../app.yaml")]
    [InlineData("apps\\app.yaml")]
    [InlineData("apps/app.yml")]
    [InlineData("apps/app.json")]
    [InlineData("C:/apps/app.yaml")]
    [InlineData("apps//app.yaml")]
    [InlineData("")]
    public async Task Unacceptable_app_files_are_refused_before_any_sql(string appFile)
    {
        var b = Binding(_tag + "_badapp") with { AppFile = appFile };
        var insert = async () => await InSessionAsync(async s => { await _bindings.InsertAsync(s, b, new GitCredential("token", "v1:k:x"), default); return 0; });
        (await insert.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("appfile");
        (await InSessionAsync(s => _bindings.ListAsync(s, default))).Should().NotContain(x => x.SolutionId == b.SolutionId);
    }

    [Fact]
    public async Task An_over_long_app_file_is_refused()
    {
        var b = Binding(_tag + "_longapp") with { AppFile = new string('a', 400) + ".yaml" };
        var insert = async () => await InSessionAsync(async s => { await _bindings.InsertAsync(s, b, new GitCredential("token", "v1:k:x"), default); return 0; });
        (await insert.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("appfile");
    }

    [Fact]
    public async Task One_binding_per_solution()
    {
        var name = _tag + "_one";
        var credential = new GitCredential(GitCredentialKinds.Token, "v1:k:x");
        await InSessionAsync(async s => { await _bindings.InsertAsync(s, Binding(name), credential, default); return 0; });

        var second = async () => await InSessionAsync(async s => { await _bindings.InsertAsync(s, Binding(name.ToUpperInvariant()), credential, default); return 0; });
        await second.Should().ThrowAsync<GitBindingExistsException>();
        (await InSessionAsync(s => _bindings.ListAsync(s, default))).Count(b => b.Solution.StartsWith(_tag, StringComparison.OrdinalIgnoreCase)).Should().Be(1);
    }

    [Fact]
    public async Task Events_list_newest_first_and_filter_by_solution()
    {
        var (a, b) = (_tag + "_a", _tag + "_b");
        var user = Guid.NewGuid();
        await InSessionAsync(async s =>
        {
            await _events.WriteAsync(s, user, GitEventKinds.Bind, a, "first", "corr-1", default);
            await Task.Delay(20);
            await _events.WriteAsync(s, user, GitEventKinds.Credential, b, "second", "corr-2", default);
            await Task.Delay(20);
            await _events.WriteAsync(s, user, GitEventKinds.Unbind, a, "third", "corr-3", default);
            return 0;
        });

        var all = (await InSessionAsync(s => _events.ListAsync(s, null, 100, default))).Where(e => e.Solution.StartsWith(_tag, StringComparison.Ordinal)).ToList();
        all.Select(e => e.Detail).Should().Equal("third", "second", "first");
        all[0].Should().Match<GitEvent>(e => e.UserId == user && e.Kind == "unbind" && e.CorrelationId == "corr-3" && e.OccurredOn.Kind == DateTimeKind.Utc);
        all[0].OccurredOn.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(5));

        (await InSessionAsync(s => _events.ListAsync(s, a, 100, default))).Select(e => e.Detail).Should().Equal("third", "first");
        (await InSessionAsync(s => _events.ListAsync(s, null, 1, default))).Should().HaveCount(1);
    }

    [Fact]
    public async Task Event_detail_is_truncated_to_2000_characters()
    {
        var name = _tag + "_long";
        await InSessionAsync(async s => { await _events.WriteAsync(s, Guid.NewGuid(), "bind", name, new string('d', 5000), "c", default); return 0; });
        var written = (await InSessionAsync(s => _events.ListAsync(s, name, 10, default))).Single();
        written.Detail.Should().HaveLength(2000).And.EndWith("...");
    }

    [Fact]
    public async Task Profile_kind_round_trips()
    {
        (await InSessionAsync(s => _profile.GetKindAsync(s, default))).Should().BeNull("not set until an administrator sets it");
        foreach (var kind in new[] { "development", "test", "production" })
        {
            await InSessionAsync(async s => { await _profile.SetKindAsync(s, kind, default); return 0; });
            (await InSessionAsync(s => _profile.GetKindAsync(s, default))).Should().Be(kind);
        }
        await InSessionAsync(async s => { await _profile.SetKindAsync(s, null, default); return 0; });
        (await InSessionAsync(s => _profile.GetKindAsync(s, default))).Should().BeNull();

        var bad = async () => await InSessionAsync(async s => { await _profile.SetKindAsync(s, "staging", default); return 0; });
        await bad.Should().ThrowAsync<XrmdFaultException>();

        await using var conn = await Factory.OpenAsync(default);
        await using var second = new DataSession(conn, null).Command("INSERT INTO meta.organization_profile (profileid, kind) VALUES (2, NULL)");
        var insert = async () => await second.ExecuteNonQueryAsync();
        await insert.Should().ThrowAsync<System.Data.Common.DbException>("the profile is a single row");
    }
}
