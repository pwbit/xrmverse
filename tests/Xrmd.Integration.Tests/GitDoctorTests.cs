using System.Data;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin;
using Xrmd.Admin.Git;
using Xrmd.Integration.Tests.Git;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Core.Secrets;
using Xrmd.Metadata;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>Plan X.17a, task 5: the Git binding check of <c>server doctor</c> on the run's engine.</summary>
public sealed class GitDoctorTests(GitSessionFixture fx) : GitDoctorTestsBase(fx), IClassFixture<GitSessionFixture>;

/// <summary>The same tests on a PostgreSQL host of their own.</summary>
[Trait("Category", "Postgres")]
public sealed class GitDoctorPostgresTests(GitSessionPostgresFixture fx) : GitDoctorTestsBase(fx), IClassFixture<GitSessionPostgresFixture>;

public abstract class GitDoctorTestsBase(GitSessionFixture fx) : IAsyncLifetime
{
    private const string Token = "ghp_DOCTOR_secret_token_0123456789";

    private readonly string _tag = "gd" + Guid.NewGuid().ToString("N")[..8];

    private IServiceProvider Keyed => fx.Keyed.Services;
    private IServiceProvider Unkeyed => fx.Inner.App.Services;

    private FakeGitHost Host => fx.Host;

    public Task InitializeAsync()
    {
        Host.ProtectedFlag = true;
        Host.RequiredChecks = [];
        Host.Down = false;
        Host.AuthRefused = false;
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var services in new[] { Keyed, Unkeyed })
        {
            await ExecAsync(services, "DELETE FROM meta.git_binding WHERE solution LIKE @p", _tag + "%");
            await ExecAsync(services, "DELETE FROM meta.git_event WHERE solution LIKE @p", _tag + "%");
        }
    }

    private static async Task ExecAsync(IServiceProvider services, string sql, string parameter)
    {
        await using var conn = await services.GetRequiredService<IDbConnectionFactory>().OpenAsync(default);
        await using var cmd = new DataSession(conn, null).Command(sql);
        cmd.AddParameter("@p", DbType.String, parameter);
        await cmd.ExecuteNonQueryAsync(default);
    }

    private static async Task<string> OrganizationAsync(IServiceProvider services)
    {
        await using var conn = await services.GetRequiredService<IDbConnectionFactory>().OpenAsync(default);
        return await GitEndpoints.OrganizationIdAsync(new DataSession(conn, null), default);
    }

    /// <summary>An unmanaged solution bound with a credential protected by <paramref name="protector"/> for <paramref name="organization"/>.</summary>
    private async Task<string> BindAsync(IServiceProvider services, string suffix, SecretProtector protector, string? organization = null, string branch = "main")
    {
        var name = _tag + "_" + suffix;
        var id = await TestServices.NewOrganizationService(services, fx.Inner.AdminObjectId).CreateAsync(new Entity("solution")
        {
            ["uniquename"] = name, ["friendlyname"] = name, ["version"] = "1.0.0.0",
            ["publisherid"] = new EntityReference("publisher", SystemSeed.DefaultPublisherId),
        });
        var protectedValue = protector.Protect(GitEndpoints.CredentialPurpose, organization ?? await OrganizationAsync(services), Token);
        await using var conn = await services.GetRequiredService<IDbConnectionFactory>().OpenAsync(default);
        var session = new DataSession(conn, null);
        await services.GetRequiredService<GitBindingStore>().InsertAsync(session,
            new GitBinding(id, name, new Uri("https://github.com/acme/app.git"), "github", branch, "src/" + name, DateTime.UtcNow, Guid.NewGuid()),
            new GitCredential(GitCredentialKinds.Token, protectedValue), default);
        return name;
    }

    private static SecretProtector Key(byte seed) => new(Enumerable.Range(1, 32).Select(i => (byte)(i * seed)).ToArray());

    private static SecretProtector HostKey(IServiceProvider services) => services.GetRequiredService<SecretProtectorHolder>().Protector!;

    private static Task<IReadOnlyList<DoctorCheck>> ChecksAsync(IServiceProvider services) =>
        services.GetRequiredService<DoctorReport>().GitBindingCheckAsync(default);

    [Fact]
    public async Task Without_bindings_there_is_no_git_check()
    {
        (await ChecksAsync(Keyed)).Should().BeEmpty();
        (await ChecksAsync(Unkeyed)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_credential_that_decrypts_is_ok_and_the_report_has_no_byte_of_it()
    {
        var solution = await BindAsync(Keyed, "ok", HostKey(Keyed));

        var checks = await ChecksAsync(Keyed);

        checks.Should().ContainSingle(c => c.Name == "gitBinding:" + solution).Which.Status.Should().Be(DoctorReport.Ok);
        checks.Should().OnlyContain(c => !c.Detail.Contains(Token) && !c.Name.Contains(Token));
    }

    [Fact]
    public async Task A_credential_that_decrypts_names_the_key_in_its_detail()
    {
        var solution = await BindAsync(Keyed, "detail", HostKey(Keyed));

        var check = (await ChecksAsync(Keyed)).Single(c => c.Name == "gitBinding:" + solution);

        check.Detail.Should().Be($"credential decrypts (key {HostKey(Keyed).KeyId})");
    }

    [Fact]
    public async Task A_missing_organization_row_fails_explicitly_and_a_present_one_gives_the_lowercase_id()
    {
        await using var conn = await Keyed.GetRequiredService<IDbConnectionFactory>().OpenAsync(default);
        var id = await GitEndpoints.OrganizationIdAsync(new DataSession(conn, null), default);
        id.Should().Be(id.ToLowerInvariant()).And.HaveLength(36);

        // The row is deleted inside a transaction that is rolled back; the foreign keys of other tables may refuse it, which proves nothing here.
        await using var tx = await conn.BeginTransactionAsync(default);
        var session = new DataSession(conn, tx);
        try
        {
            await using (var del = session.Command("DELETE FROM data.organization"))
            {
                try { await del.ExecuteNonQueryAsync(default); }
                catch (System.Data.Common.DbException) { return; }
            }
            var act = () => GitEndpoints.OrganizationIdAsync(session, default);
            (await act.Should().ThrowAsync<XrmdFaultException>()).Which.HttpStatus.Should().Be(409);
        }
        finally { await tx.RollbackAsync(default); }
    }

    [Fact]
    public async Task A_binding_whose_solution_was_deleted_is_a_warning()
    {
        var solution = await BindAsync(Keyed, "gone", HostKey(Keyed));
        await using (var conn = await Keyed.GetRequiredService<IDbConnectionFactory>().OpenAsync(default))
        {
            var session = new DataSession(conn, null);
            await using var cmd = session.Command($"DELETE FROM {session.DataTable("solution")} WHERE {session.Dialect.TextKey("uniquename")} = {session.Dialect.TextKey("@p")}");
            cmd.AddParameter("@p", DbType.String, solution);
            (await cmd.ExecuteNonQueryAsync(default)).Should().Be(1);
        }

        var check = (await ChecksAsync(Keyed)).Single(c => c.Name == "gitBinding:" + solution);

        check.Status.Should().Be(DoctorReport.Warning);
        check.Detail.Should().Contain("no longer exists").And.Contain("xrmd solution git unbind " + solution);
    }

    [Fact]
    public async Task A_credential_protected_with_another_key_is_an_error()
    {
        var solution = await BindAsync(Keyed, "key", Key(11));

        var check = (await ChecksAsync(Keyed)).Single(c => c.Name == "gitBinding:" + solution);

        check.Status.Should().Be(DoctorReport.Error);
        check.Detail.Should().Be("credential cannot be decrypted (key changed?)");
    }

    [Fact]
    public async Task A_credential_of_another_organization_is_an_error()
    {
        var solution = await BindAsync(Keyed, "org", HostKey(Keyed), organization: Guid.NewGuid().ToString("D"));

        var check = (await ChecksAsync(Keyed)).Single(c => c.Name == "gitBinding:" + solution);

        check.Status.Should().Be(DoctorReport.Error);
        check.Detail.Should().Be("credential cannot be decrypted (key changed?)");
    }

    [Fact]
    public async Task Bindings_without_a_secrets_key_are_one_warning()
    {
        await BindAsync(Unkeyed, "a", Key(11));
        await BindAsync(Unkeyed, "b", Key(11));

        var checks = await ChecksAsync(Unkeyed);

        var warning = checks.Should().ContainSingle().Which;
        warning.Status.Should().Be(DoctorReport.Warning);
        warning.Detail.Should().Contain("XRMD_SECRETS_KEY").And.Contain("2 solution(s)");
    }

    private async Task<string> StartSessionAsync(string solution)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/authoring/git/sessions/" + solution);
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.Inner.AdminObjectId, fx.Inner.BaseUrl));
        var res = await fx.KeyedClient.SendAsync(req);
        res.StatusCode.Should().Be(System.Net.HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return solution;
    }

    private static DoctorCheck Check(IReadOnlyList<DoctorCheck> checks, string kind, string solution) =>
        checks.Should().ContainSingle(c => c.Name == kind + ":" + solution).Subject;

    private async Task<GitSession> OpenSessionAsync(string solution)
    {
        await using var conn = await Keyed.GetRequiredService<IDbConnectionFactory>().OpenAsync(default);
        var s = new DataSession(conn, null);
        var binding = (await Keyed.GetRequiredService<GitBindingStore>().GetAsync(s, solution, default))!;
        return (await Keyed.GetRequiredService<GitSessionStore>().GetActiveAsync(s, binding.SolutionId, default))!;
    }

    private async Task<T> InSessionAsync<T>(Func<DataSession, Task<T>> work)
    {
        await using var conn = await Keyed.GetRequiredService<IDbConnectionFactory>().OpenAsync(default);
        return await work(new DataSession(conn, null));
    }

    [Fact]
    public async Task A_reachable_remote_with_an_accepted_credential_and_a_protected_branch_is_ok()
    {
        var solution = await BindAsync(Keyed, "remote", HostKey(Keyed));

        var checks = await ChecksAsync(Keyed);

        var remote = Check(checks, "gitRemote", solution);
        remote.Status.Should().Be(DoctorReport.Ok);
        remote.Detail.Should().Contain("reachable").And.Contain("credential accepted");
        Check(checks, "gitProtection", solution).Status.Should().Be(DoctorReport.Ok);
        checks.Should().NotContain(c => c.Name.StartsWith("gitQueue:") || c.Name == "gitWorker");
    }

    [Fact]
    public async Task Gitchecks_is_ok_when_the_check_is_required()
    {
        var solution = await BindAsync(Keyed, "chkok", HostKey(Keyed));
        Host.RequiredChecks = ["build", "xrmverse-solution-checks"];

        var check = Check(await ChecksAsync(Keyed), "gitChecks", solution);

        check.Status.Should().Be(DoctorReport.Ok);
        check.Detail.Should().Contain("xrmverse-solution-checks").And.Contain("required");
    }

    [Fact]
    public async Task Gitchecks_warns_when_the_check_is_not_required_and_names_the_command()
    {
        var solution = await BindAsync(Keyed, "chkno", HostKey(Keyed));
        Host.RequiredChecks = ["build"];

        var check = Check(await ChecksAsync(Keyed), "gitChecks", solution);

        check.Status.Should().Be(DoctorReport.Warning);
        check.Detail.Should().Contain("not a required check").And.Contain($"xrmd solution git checks {solution}");
    }

    [Fact]
    public async Task Gitchecks_warns_when_the_host_cannot_tell()
    {
        var solution = await BindAsync(Keyed, "chkunk", HostKey(Keyed));
        Host.RequiredChecks = null;

        var check = Check(await ChecksAsync(Keyed), "gitChecks", solution);

        check.Status.Should().Be(DoctorReport.Warning);
        check.Detail.Should().Contain("Cannot confirm");
    }

    [Fact]
    public async Task An_unreachable_remote_is_a_warning_and_skips_the_protection_check()
    {
        var solution = await BindAsync(Keyed, "down", HostKey(Keyed));
        Host.Down = true;

        var checks = await ChecksAsync(Keyed);

        var remote = Check(checks, "gitRemote", solution);
        remote.Status.Should().Be(DoctorReport.Warning);
        remote.Detail.Should().Contain("cannot be reached");
        checks.Should().NotContain(c => c.Name == "gitProtection:" + solution || c.Name == "gitChecks:" + solution);
    }

    [Fact]
    public async Task A_refused_credential_is_an_error_that_never_shows_the_token()
    {
        var solution = await BindAsync(Keyed, "auth", HostKey(Keyed));
        Host.AuthRefused = true;

        var checks = await ChecksAsync(Keyed);

        var remote = Check(checks, "gitRemote", solution);
        remote.Status.Should().Be(DoctorReport.Error);
        remote.Detail.Should().Contain("refused the credential").And.NotContain(Token);
    }

    [Fact]
    public async Task A_missing_branch_is_a_warning()
    {
        var solution = await BindAsync(Keyed, "nobranch", HostKey(Keyed), branch: "release");

        var remote = Check(await ChecksAsync(Keyed), "gitRemote", solution);

        remote.Status.Should().Be(DoctorReport.Warning);
        remote.Detail.Should().Contain("'release' does not exist");
    }

    [Fact]
    public async Task An_unprotected_branch_is_a_warning_and_an_unknown_one_says_it_cannot_confirm()
    {
        var solution = await BindAsync(Keyed, "prot", HostKey(Keyed));
        Host.ProtectedFlag = false;
        var unprotected = Check(await ChecksAsync(Keyed), "gitProtection", solution);
        Host.ProtectedFlag = null;
        var unknown = Check(await ChecksAsync(Keyed), "gitProtection", solution);

        unprotected.Status.Should().Be(DoctorReport.Warning);
        unprotected.Detail.Should().Contain("not protected");
        unknown.Status.Should().Be(DoctorReport.Warning);
        unknown.Detail.Should().Contain("Cannot confirm");
    }

    [Fact]
    public async Task An_open_session_shows_its_queue_and_a_disabled_worker()
    {
        var solution = await BindAsync(Keyed, "queue", HostKey(Keyed));
        await StartSessionAsync(solution);

        var checks = await ChecksAsync(Keyed);

        var queue = Check(checks, "gitQueue", solution);
        queue.Status.Should().Be(DoctorReport.Ok);
        queue.Detail.Should().Contain("0 pending");
        // The test hosts run with Git:CommitWorkerEnabled=false.
        var worker = checks.Should().ContainSingle(c => c.Name == "gitWorker").Subject;
        worker.Status.Should().Be(DoctorReport.Warning);
        worker.Detail.Should().Contain("Git:CommitWorkerEnabled");
    }

    [Fact]
    public async Task Held_and_failed_rows_are_a_warning_with_counts()
    {
        var solution = await BindAsync(Keyed, "rows", HostKey(Keyed));
        await StartSessionAsync(solution);
        var open = await OpenSessionAsync(solution);
        var queue = Keyed.GetRequiredService<GitCommitQueueStore>();
        for (var i = 0; i < 2; i++)
        {
            await InSessionAsync(async s => await queue.EnqueueAsync(s, open.SessionId, default));
            var row = (await InSessionAsync(s => queue.ClaimNextAsync(s, open.SessionId, default)))!;
            if (i == 0) await InSessionAsync(s => queue.HoldAsync(s, row.QueueId, "secretFound: a.js:3 (rule)", default));
            else await InSessionAsync(s => queue.FailAsync(s, row.QueueId, null, "The host refused the credential.", default));
        }

        var check = Check(await ChecksAsync(Keyed), "gitQueue", solution);

        check.Status.Should().Be(DoctorReport.Warning);
        check.Detail.Should().Contain("1 held").And.Contain("1 failed").And.Contain("The host refused the credential.");
    }

    [Fact]
    public async Task A_held_row_superseded_by_a_later_snapshot_is_no_warning()
    {
        var solution = await BindAsync(Keyed, "superseded", HostKey(Keyed));
        await StartSessionAsync(solution);
        var open = await OpenSessionAsync(solution);
        var queue = Keyed.GetRequiredService<GitCommitQueueStore>();
        await InSessionAsync(async s => await queue.EnqueueAsync(s, open.SessionId, default));
        var held = (await InSessionAsync(s => queue.ClaimNextAsync(s, open.SessionId, default)))!;
        await InSessionAsync(s => queue.HoldAsync(s, held.QueueId, "secretFound: a.js:3 (rule)", default));
        await InSessionAsync(async s => await queue.EnqueueAsync(s, open.SessionId, default));
        var clean = (await InSessionAsync(s => queue.ClaimNextAsync(s, open.SessionId, default)))!;
        await InSessionAsync(s => queue.CompleteWithoutCommitAsync(s, clean.QueueId, default));

        var check = Check(await ChecksAsync(Keyed), "gitQueue", solution);

        check.Status.Should().Be(DoctorReport.Ok, check.Detail);
        check.Detail.Should().NotContain("held");
    }

    [Fact]
    public async Task A_finish_that_retries_is_a_warning_with_its_last_error()
    {
        var solution = await BindAsync(Keyed, "retry", HostKey(Keyed));
        await StartSessionAsync(solution);
        var open = await OpenSessionAsync(solution);
        var sessions = Keyed.GetRequiredService<GitSessionStore>();
        await InSessionAsync(s => sessions.BeginFinishAsync(s, open.SessionId, false, default));
        await InSessionAsync(s => sessions.SetFinishRetryAsync(s, open.SessionId, 2, DateTime.UtcNow.AddMinutes(1), "Finish delayed: host unavailable, retrying with a backoff.", default));

        var check = Check(await ChecksAsync(Keyed), "gitQueue", solution);

        check.Status.Should().Be(DoctorReport.Warning);
        check.Detail.Should().Contain("finish is retrying").And.Contain("host unavailable");
    }

    [Fact]
    public async Task The_doctor_endpoint_lists_the_git_checks()
    {
        var solution = await BindAsync(Keyed, "http", HostKey(Keyed));
        var req = new HttpRequestMessage(HttpMethod.Get, "/admin/doctor");
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.Inner.AdminObjectId, fx.Inner.BaseUrl));

        var res = await fx.KeyedClient.SendAsync(req);
        var body = await res.Content.ReadAsStringAsync();

        res.StatusCode.Should().Be(System.Net.HttpStatusCode.OK, body);
        body.Should().Contain("gitBinding:" + solution).And.NotContain(Token);
    }
}
