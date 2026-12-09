using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin.Git;
using Xrmd.Integration.Tests.Postgres;
using Xrmd.Metadata;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>Plan X.17b, task 1: the session and commit queue tables and stores (migration 0025) on the run's engine.</summary>
[Collection("git-binding")]
public sealed class GitSessionStoreTests(XrmdFixture fx) : GitSessionStoreTestsBase(fx);

/// <summary>The same tests on a PostgreSQL host of their own.</summary>
[Trait("Category", "Postgres")]
public sealed class GitSessionStorePostgresTests(PostgresFixture fx) : GitSessionStoreTestsBase(fx), IClassFixture<PostgresFixture>;

public abstract class GitSessionStoreTestsBase(XrmdFixture fx) : IAsyncLifetime
{
    private readonly GitBindingStore _bindings = new();
    private readonly GitSessionStore _sessions = new();
    private readonly GitCommitQueueStore _queue = new();
    private readonly string _tag = "t" + Guid.NewGuid().ToString("N")[..8];
    private static readonly DateTime T0 = new(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);

    private IDbConnectionFactory Factory => fx.App.Services.GetRequiredService<IDbConnectionFactory>();

    private async Task<T> InSessionAsync<T>(Func<DataSession, Task<T>> work)
    {
        await using var conn = await Factory.OpenAsync(default);
        return await work(new DataSession(conn, null));
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() =>
        await InSessionAsync(async s =>
        {
            // Sessions and queue rows go with their binding (ON DELETE CASCADE).
            foreach (var b in (await _bindings.ListAsync(s, default)).Where(b => b.Solution.StartsWith(_tag, StringComparison.Ordinal)))
                await _bindings.DeleteAsync(s, b.Solution, default);
            return 0;
        });

    private async Task<GitBinding> BindAsync(string suffix)
    {
        var b = new GitBinding(Guid.NewGuid(), _tag + suffix, new Uri("https://github.com/acme/app.git"), "github", "main", "src/x", T0, Guid.NewGuid());
        await InSessionAsync(async s => { await _bindings.InsertAsync(s, b, new GitCredential("token", "v1:k:x"), default); return 0; });
        return b;
    }

    private static GitSession NewSession(GitBinding b, string state = GitSessionStates.Active) =>
        new(Guid.NewGuid(), b.SolutionId, Guid.NewGuid(), T0, "session/ann-20261208100000", new string('a', 40), state);

    private Task<bool> StartAsync(GitSession row) => InSessionAsync(s => _sessions.TryStartAsync(s, row, default));

    [Fact]
    public async Task Session_round_trips()
    {
        var b = await BindAsync("_rt");
        var row = NewSession(b);
        (await StartAsync(row)).Should().BeTrue();

        var read = await InSessionAsync(s => _sessions.GetAsync(s, row.SessionId, default));
        read.Should().BeEquivalentTo(row);
        read!.StartedOn.Kind.Should().Be(DateTimeKind.Utc);
        (await InSessionAsync(s => _sessions.GetActiveAsync(s, b.SolutionId, default))).Should().BeEquivalentTo(row);
        (await InSessionAsync(s => _sessions.ListOpenAsync(s, default))).Select(x => x.SessionId).Should().Contain(row.SessionId);
        (await InSessionAsync(s => _sessions.GetAsync(s, Guid.NewGuid(), default))).Should().BeNull();
        (await InSessionAsync(s => _sessions.GetActiveAsync(s, Guid.NewGuid(), default))).Should().BeNull();

        (await InSessionAsync(s => _sessions.SetStateAsync(s, row.SessionId, "finishing", null, null, "x", default))).Should().BeTrue();
        (await InSessionAsync(s => _sessions.GetActiveAsync(s, b.SolutionId, default)))!.State.Should().Be("finishing");
        (await InSessionAsync(s => _sessions.SetStateAsync(s, row.SessionId, "finished", "https://github.com/acme/app/pull/7", null, null, default))).Should().BeTrue();
        var done = await InSessionAsync(s => _sessions.GetAsync(s, row.SessionId, default));
        done.Should().Match<GitSession>(x => x.State == "finished" && x.PullRequestUrl == "https://github.com/acme/app/pull/7" && x.LastError == null);
        (await InSessionAsync(s => _sessions.SetStateAsync(s, Guid.NewGuid(), "broken", null, null, null, default))).Should().BeFalse();
    }

    [Fact]
    public async Task Break_is_a_guarded_transition_that_keeps_the_pull_request()
    {
        var b = await BindAsync("_brk");
        var row = NewSession(b);
        (await StartAsync(row)).Should().BeTrue();
        (await InSessionAsync(s => _sessions.BeginFinishAsync(s, row.SessionId, false, default))).Should().BeTrue();
        (await InSessionAsync(s => _sessions.SetPullRequestAsync(s, row.SessionId, "https://github.com/acme/app/pull/9", null, default))).Should().BeTrue();
        (await InSessionAsync(s => _sessions.TransitionAsync(s, row.SessionId, GitSessionStates.Finishing, GitSessionStates.Finished,
            "https://github.com/acme/app/pull/9", null, null, default))).Should().BeTrue();

        // A break that read the session before the finish completed changes nothing.
        (await InSessionAsync(s => _sessions.BreakAsync(s, row.SessionId, "broken", default))).Should().BeFalse();
        var finished = (await InSessionAsync(s => _sessions.GetAsync(s, row.SessionId, default)))!;
        finished.State.Should().Be(GitSessionStates.Finished);
        finished.PullRequestUrl.Should().Be("https://github.com/acme/app/pull/9");
        finished.LastError.Should().BeNull();

        // An open session is broken once: the second of two concurrent breaks finds nothing to break.
        var open = NewSession(b);
        (await StartAsync(open)).Should().BeTrue();
        (await InSessionAsync(s => _sessions.SetPullRequestAsync(s, open.SessionId, "https://x.example.org/never", null, default))).Should().BeFalse("only while finishing");
        (await InSessionAsync(s => _sessions.BreakAsync(s, open.SessionId, "broken by an administrator", default))).Should().BeTrue();
        (await InSessionAsync(s => _sessions.BreakAsync(s, open.SessionId, "again", default))).Should().BeFalse();
        var broken = (await InSessionAsync(s => _sessions.GetAsync(s, open.SessionId, default)))!;
        broken.State.Should().Be(GitSessionStates.Broken);
        broken.LastError.Should().Be("broken by an administrator");
    }

    [Fact]
    public async Task Second_active_session_on_same_solution_is_refused()
    {
        var b = await BindAsync("_two");
        var first = NewSession(b);
        (await StartAsync(first)).Should().BeTrue();
        (await StartAsync(NewSession(b))).Should().BeFalse("the lock is held");
        (await InSessionAsync(s => _sessions.GetActiveAsync(s, b.SolutionId, default)))!.SessionId.Should().Be(first.SessionId);

        // The lock covers finishing as well.
        await InSessionAsync(s => _sessions.SetStateAsync(s, first.SessionId, "finishing", null, null, null, default));
        (await StartAsync(NewSession(b))).Should().BeFalse("a finishing session holds the lock");

        // Another solution has its own lock.
        (await StartAsync(NewSession(await BindAsync("_other")))).Should().BeTrue();
    }

    [Theory]
    [InlineData("finished")]
    [InlineData("broken")]
    public async Task Finished_session_releases_the_lock(string end)
    {
        var b = await BindAsync("_rel");
        var first = NewSession(b);
        (await StartAsync(first)).Should().BeTrue();
        await InSessionAsync(s => _sessions.SetStateAsync(s, first.SessionId, end, null, null, null, default));
        (await InSessionAsync(s => _sessions.GetActiveAsync(s, b.SolutionId, default))).Should().BeNull();

        var second = NewSession(b);
        (await StartAsync(second)).Should().BeTrue();
        (await InSessionAsync(s => _sessions.GetActiveAsync(s, b.SolutionId, default)))!.SessionId.Should().Be(second.SessionId);
        (await InSessionAsync(s => _sessions.GetAsync(s, first.SessionId, default)))!.State.Should().Be(end, "the old session is kept");
    }

    [Fact]
    public async Task Concurrent_start_one_wins()
    {
        for (var round = 0; round < 5; round++)
        {
            var b = await BindAsync("_race" + round);
            var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => StartAsync(NewSession(b)))));
            results.Count(r => r).Should().Be(1, "exactly one start wins (round {0})", round);
            await using var conn = await Factory.OpenAsync(default);
            await using var cmd = new DataSession(conn, null).Command("SELECT COUNT(*) FROM meta.git_session WHERE solutionid = @id AND state IN ('active', 'finishing')");
            cmd.AddParameter("@id", System.Data.DbType.Guid, b.SolutionId);
            Convert.ToInt32(await cmd.ExecuteScalarAsync()).Should().Be(1);
        }
    }

    [Fact]
    public async Task Only_the_lock_violation_is_swallowed()
    {
        var b = await BindAsync("_fk");
        // A foreign key violation (unknown solution) is not "somebody holds the lock": it surfaces.
        var orphan = NewSession(b) with { SolutionId = Guid.NewGuid() };
        var start = async () => await StartAsync(orphan);
        await start.Should().ThrowAsync<System.Data.Common.DbException>();
        var bad = async () => await StartAsync(NewSession(b) with { State = "nope" });
        await bad.Should().ThrowAsync<ArgumentException>();
        var longBranch = async () => await StartAsync(NewSession(b) with { Branch = new string('b', 256) });
        (await longBranch.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("branch");
        var local = async () => await StartAsync(NewSession(b) with { StartedOn = DateTime.Now });
        await local.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Session_conflicts_and_error_round_trip_and_clear()
    {
        var b = await BindAsync("_conf");
        var row = NewSession(b);
        await StartAsync(row);
        var paths = string.Join('\n', Enumerable.Range(0, 500).Select(i => $"src/x/webresources/file{i}.js"));
        await InSessionAsync(s => _sessions.SetStateAsync(s, row.SessionId, "active", null, paths, new string('e', 5000), default));
        var read = (await InSessionAsync(s => _sessions.GetAsync(s, row.SessionId, default)))!;
        read.Conflicts.Should().Be(paths);
        read.LastError.Should().HaveLength(2000).And.EndWith("...");
        await InSessionAsync(s => _sessions.SetStateAsync(s, row.SessionId, "active", null, null, null, default));
        (await InSessionAsync(s => _sessions.GetAsync(s, row.SessionId, default)))!.Should().Match<GitSession>(x => x.Conflicts == null && x.LastError == null);
    }

    [Fact]
    public async Task Session_and_queue_go_with_the_binding()
    {
        var b = await BindAsync("_cascade");
        var row = NewSession(b);
        await StartAsync(row);
        await InSessionAsync(s => _queue.EnqueueAsync(s, row.SessionId, default));
        await InSessionAsync(s => _bindings.DeleteAsync(s, b.Solution, default));
        (await InSessionAsync(s => _sessions.GetAsync(s, row.SessionId, default))).Should().BeNull();
        (await InSessionAsync(s => _queue.ListAsync(s, row.SessionId, default))).Should().BeEmpty();
    }

    private async Task<GitSession> SessionAsync(string suffix)
    {
        var row = NewSession(await BindAsync(suffix));
        (await StartAsync(row)).Should().BeTrue();
        return row;
    }

    [Fact]
    public async Task Enqueue_coalesces_pending()
    {
        var a = await SessionAsync("_q1");
        var other = await SessionAsync("_q2");
        (await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default))).Should().BeTrue();
        (await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default))).Should().BeFalse("one is pending");
        (await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default))).Should().BeFalse();
        (await InSessionAsync(s => _queue.OpenCountAsync(s, a.SessionId, default))).Should().Be(1);
        (await InSessionAsync(s => _queue.EnqueueAsync(s, other.SessionId, default))).Should().BeTrue("another session has its own row");

        var row = (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default)))!;
        row.Should().Match<GitCommitQueueRow>(r => r.State == "running" && r.Attempts == 0 && r.CommitSha == null && r.LastError == null);
        await InSessionAsync(s => _queue.CompleteAsync(s, row.QueueId, new string('c', 40), default));
        (await InSessionAsync(s => _queue.OpenCountAsync(s, a.SessionId, default))).Should().Be(0);
        (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default))).Should().BeNull();
        (await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default))).Should().BeTrue("the done row no longer coalesces");
        (await InSessionAsync(s => _queue.GetAsync(s, row.QueueId, default)))!.Should().Match<GitCommitQueueRow>(r => r.State == "done" && r.CommitSha == new string('c', 40));
    }

    [Fact]
    public async Task Next_returns_oldest_ready_row()
    {
        var a = await SessionAsync("_next");
        var t = DateTime.UtcNow;
        await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default, t));
        var first = (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default, t.AddSeconds(1))))!;

        // A failed attempt with a backoff: not ready until the next attempt is due.
        await InSessionAsync(s => _queue.FailAsync(s, first.QueueId, t.AddSeconds(30), "unavailable", default));
        (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default, t.AddSeconds(29)))).Should().BeNull();
        var again = (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default, t.AddSeconds(30))))!;
        again.Should().Match<GitCommitQueueRow>(r => r.QueueId == first.QueueId && r.Attempts == 1 && r.State == "running" && r.LastError == "unavailable");

        // Done rows are skipped; the next pending row is taken.
        await InSessionAsync(s => _queue.CompleteAsync(s, first.QueueId, "abc", default));
        await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default, t.AddMinutes(1)));
        var second = (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default, t.AddMinutes(2))))!;
        second.QueueId.Should().BeGreaterThan(first.QueueId);
        (await InSessionAsync(s => _queue.ClaimNextAsync(s, Guid.NewGuid(), default))).Should().BeNull();
    }

    [Fact]
    public async Task Failed_row_blocks_later_rows_until_retry()
    {
        var a = await SessionAsync("_fail");
        var t = DateTime.UtcNow;
        await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default, t));
        var first = (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default, t)))!;
        await InSessionAsync(s => _queue.FailAsync(s, first.QueueId, null, "401", default));
        (await InSessionAsync(s => _queue.OpenCountAsync(s, a.SessionId, default))).Should().Be(0);

        // A later change enqueues a row (no row is pending), but it never goes ahead of the failed one.
        (await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default, t.AddSeconds(5)))).Should().BeTrue();
        (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default, t.AddHours(1)))).Should().BeNull();

        // The credential changed: the failed row is superseded by the pending one; the next row is taken.
        (await InSessionAsync(s => _queue.ResetFailedAsync(s, a.SessionId, default, t.AddMinutes(1)))).Should().Be(1);
        (await InSessionAsync(s => _queue.GetAsync(s, first.QueueId, default)))!.State.Should().Be("done");
        var next = (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default, t.AddMinutes(1))))!;
        next.QueueId.Should().BeGreaterThan(first.QueueId);

        // Without a later row, the failed row itself is retried.
        await InSessionAsync(s => _queue.FailAsync(s, next.QueueId, null, "401", default));
        (await InSessionAsync(s => _queue.ResetFailedAsync(s, a.SessionId, default, t.AddMinutes(2)))).Should().Be(1);
        var retried = (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default, t.AddMinutes(2))))!;
        retried.Should().Match<GitCommitQueueRow>(r => r.QueueId == next.QueueId && r.Attempts == 0 && r.State == "running");
        (await InSessionAsync(s => _queue.ResetFailedAsync(s, a.SessionId, default))).Should().Be(0);
    }

    [Fact]
    public async Task Held_row_does_not_block_and_fail_pending_marks_failed()
    {
        var a = await SessionAsync("_hold");
        await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default));
        var first = (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default)))!;
        await InSessionAsync(s => _queue.HoldAsync(s, first.QueueId, "secret in src/x/a.js:3", default));
        (await InSessionAsync(s => _queue.GetAsync(s, first.QueueId, default)))!.Should().Match<GitCommitQueueRow>(r => r.State == "held" && r.LastError == "secret in src/x/a.js:3");
        (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default))).Should().BeNull();

        (await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default))).Should().BeTrue("a held row does not coalesce");
        (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default))).Should().NotBeNull("a held row does not block the next snapshot");

        (await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default))).Should().BeTrue("the running row does not coalesce");
        (await InSessionAsync(s => _queue.FailPendingAsync(s, a.SessionId, "lock broken", default))).Should().Be(1);
        (await InSessionAsync(s => _queue.ListAsync(s, a.SessionId, default))).Select(r => r.State).Should().Equal("held", "running", "failed");
    }

    [Fact]
    public async Task Change_during_a_run_is_not_lost()
    {
        var a = await SessionAsync("_lost");
        await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default));
        var running = (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default)))!;
        running.State.Should().Be("running");
        (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default))).Should().BeNull("the row is taken");

        // A change (or the final snapshot of a finish) arrives while the worker runs: it gets its own pending row.
        (await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default))).Should().BeTrue();
        (await InSessionAsync(s => _queue.CompleteAsync(s, running.QueueId, new string('c', 40), default))).Should().BeTrue();
        (await InSessionAsync(s => _queue.OpenCountAsync(s, a.SessionId, default))).Should().Be(1, "a pending row remains");
        var next = (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default)))!;
        next.QueueId.Should().BeGreaterThan(running.QueueId);

        // Complete, Fail and Hold only act on a running row.
        (await InSessionAsync(s => _queue.CompleteAsync(s, running.QueueId, "x", default))).Should().BeFalse();
        (await InSessionAsync(s => _queue.FailAsync(s, running.QueueId, null, "x", default))).Should().BeFalse();
        (await InSessionAsync(s => _queue.HoldAsync(s, running.QueueId, "x", default))).Should().BeFalse();
        (await InSessionAsync(s => _queue.GetAsync(s, running.QueueId, default)))!.State.Should().Be("done");
    }

    [Fact]
    public async Task Running_row_blocks_later_rows_and_a_newer_pending_row_supersedes_a_retry()
    {
        var a = await SessionAsync("_order");
        var t = DateTime.UtcNow;
        await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default, t));
        var first = (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default, t)))!;
        await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default, t));
        (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default, t.AddHours(1)))).Should().BeNull("a later row never commits before the running one");

        // The attempt fails transiently, but a newer pending row exists: it supersedes the retry.
        (await InSessionAsync(s => _queue.FailAsync(s, first.QueueId, t.AddSeconds(30), "unavailable", default))).Should().BeTrue();
        (await InSessionAsync(s => _queue.GetAsync(s, first.QueueId, default)))!.Should().Match<GitCommitQueueRow>(r => r.State == "done" && r.CommitSha == null && r.LastError == "unavailable");
        (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default, t.AddHours(1)))).Should().NotBeNull();
    }

    [Fact]
    public async Task Recover_running_resets_or_supersedes()
    {
        var a = await SessionAsync("_rec1");
        var b = await SessionAsync("_rec2");
        await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default));
        var ra = (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default)))!;
        await InSessionAsync(s => _queue.EnqueueAsync(s, b.SessionId, default));
        var rb = (await InSessionAsync(s => _queue.ClaimNextAsync(s, b.SessionId, default)))!;
        await InSessionAsync(s => _queue.EnqueueAsync(s, b.SessionId, default));

        (await InSessionAsync(s => _queue.RecoverRunningAsync(s, default))).Should().BeGreaterThanOrEqualTo(2);
        (await InSessionAsync(s => _queue.GetAsync(s, ra.QueueId, default)))!.State.Should().Be("pending");
        (await InSessionAsync(s => _queue.GetAsync(s, rb.QueueId, default)))!.Should().Match<GitCommitQueueRow>(r => r.State == "done" && r.CommitSha == null);
        (await InSessionAsync(s => _queue.OpenCountAsync(s, b.SessionId, default))).Should().Be(1);
        (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default))).Should().NotBeNull();
    }

    [Fact]
    public async Task Reset_failed_and_enqueue_interleaved_never_fail()
    {
        for (var round = 0; round < 10; round++)
        {
            var a = await SessionAsync("_reset" + round);
            await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default));
            var row = (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default)))!;
            await InSessionAsync(s => _queue.FailAsync(s, row.QueueId, null, "401", default));

            var gate = new TaskCompletionSource();
            var reset = Task.Run(async () => { await gate.Task; return await InSessionAsync(s => _queue.ResetFailedAsync(s, a.SessionId, default)); });
            var enqueue = Task.Run(async () => { await gate.Task; return await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default)); });
            gate.SetResult();
            await Task.WhenAll(reset, enqueue); // neither throws the unique violation of the pending index

            var rows = await InSessionAsync(s => _queue.ListAsync(s, a.SessionId, default));
            rows.Count(r => r.State == "pending").Should().Be(1, "round {0}", round);
            rows.Should().NotContain(r => r.State == "failed");
        }
    }

    [Fact]
    public async Task Queue_error_is_cut_to_2000_and_times_must_be_utc()
    {
        var a = await SessionAsync("_err");
        await InSessionAsync(s => _queue.EnqueueAsync(s, a.SessionId, default));
        var row = (await InSessionAsync(s => _queue.ClaimNextAsync(s, a.SessionId, default)))!;
        await InSessionAsync(s => _queue.FailAsync(s, row.QueueId, DateTime.UtcNow, new string('e', 4000), default));
        (await InSessionAsync(s => _queue.GetAsync(s, row.QueueId, default)))!.LastError.Should().HaveLength(2000);
        var local = async () => await InSessionAsync(s => _queue.FailAsync(s, row.QueueId, DateTime.Now, "x", default));
        await local.Should().ThrowAsync<ArgumentException>();
        var sha = async () => await InSessionAsync(s => _queue.CompleteAsync(s, row.QueueId, new string('c', 65), default));
        (await sha.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("commitsha");
    }

    [Fact]
    public async Task Migration_runs_twice()
    {
        var database = "xrmd_gitsession_" + Guid.NewGuid().ToString("N");
        await TestProvider.CreateDatabaseAsync(fx.ConnectionString, database);
        var factory = TestProvider.Factory(TestProvider.WithDatabase(fx.ConnectionString, database));
        var migrator = new SchemaMigrator(factory);
        await migrator.MigrateAsync();
        await migrator.MigrateAsync();
        (await migrator.GetStatusAsync()).PendingMigrations.Should().Be(0);

        await using var conn = await factory.OpenAsync();
        var s = new DataSession(conn, null);
        foreach (var column in new[] { "git_binding.appfile", "git_session.sessionid", "git_session.pullrequesturl", "git_commit_queue.queueid", "git_commit_queue.nextattempt" })
        {
            var (table, name) = (column.Split('.')[0], column.Split('.')[1]);
            await using var cmd = s.Command("SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'meta' AND table_name = @t AND column_name = @c");
            cmd.AddParameter("@t", System.Data.DbType.String, table, -1);
            cmd.AddParameter("@c", System.Data.DbType.String, name, -1);
            Convert.ToInt32(await cmd.ExecuteScalarAsync()).Should().Be(1, column);
        }
    }

    [Fact]
    public async Task Migration_0026_applies_again_and_admits_the_cancel_states()
    {
        var database = "xrmd_gitcancel_" + Guid.NewGuid().ToString("N");
        await TestProvider.CreateDatabaseAsync(fx.ConnectionString, database);
        var factory = TestProvider.Factory(TestProvider.WithDatabase(fx.ConnectionString, database));
        var migrator = new SchemaMigrator(factory);
        await migrator.MigrateAsync();

        // The script is guarded: run again (as if never recorded), it changes nothing and fails nothing.
        await using (var conn = await factory.OpenAsync())
        await using (var cmd = new DataSession(conn, null).Command("DELETE FROM meta.schema_version WHERE version = 26"))
            (await cmd.ExecuteNonQueryAsync()).Should().Be(1);
        await migrator.MigrateAsync();
        (await migrator.GetStatusAsync()).PendingMigrations.Should().Be(0);

        await using var check = await factory.OpenAsync();
        var s = new DataSession(check, null);
        var b = new GitBinding(Guid.NewGuid(), _tag + "_m26", new Uri("https://github.com/acme/app.git"), "github", "main", "src/x", T0, Guid.NewGuid());
        await _bindings.InsertAsync(s, b, new GitCredential("token", "v1:k:x"), default);
        (await _sessions.TryStartAsync(s, NewSession(b, GitSessionStates.Cancelling), default)).Should().BeTrue();
        (await _sessions.TryStartAsync(s, NewSession(b, GitSessionStates.Finishing), default)).Should().BeFalse("cancelling holds the lock");
        (await _sessions.TryStartAsync(s, NewSession(b, GitSessionStates.Cancelled), default)).Should().BeTrue("cancelled does not");
    }

    [Fact]
    public async Task The_lock_and_coalesce_indexes_are_unique_and_filtered()
    {
        // On both providers, the two unique indexes exist and are partial (provider catalogs differ, the question is the same).
        var sql = fx.Provider == StorageProvider.PostgreSql
            ? "SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'meta' AND indexname IN ('UX_meta_git_session_lock', 'UX_meta_git_commit_queue_pending') AND indexdef LIKE 'CREATE UNIQUE INDEX%' AND indexdef LIKE '% WHERE %'"
            : "SELECT COUNT(*) FROM sys.indexes WHERE name IN ('UX_meta_git_session_lock', 'UX_meta_git_commit_queue_pending') AND is_unique = 1 AND has_filter = 1";
        await using var conn = await Factory.OpenAsync(default);
        await using var cmd = new DataSession(conn, null).Command(sql);
        Convert.ToInt32(await cmd.ExecuteScalarAsync()).Should().Be(2);
    }
}
