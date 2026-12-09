using System.Net;
using System.Text.Json;
using FluentAssertions;

namespace Xrmd.Cli.Tests;

/// <summary><c>xrmd solution session ...</c> and <c>solution git bind --app-file</c> (X.17b, task 8) against a scripted server.</summary>
public sealed class SolutionSessionCommandsTests
{
    private const string Url = "http://xrmd.test:5000";

    private static string Session(string state, string? pr = null, string? conflicts = null, string? error = null, int failed = 0) =>
        $$"""{"solution":"Acme","owner":"Ann Lee","ownerId":"00000000-0000-0000-0000-000000000001","startedOn":"2026-12-08T10:00:00Z","branch":"session/ann-20261208100000","baseCommit":"abc","state":"{{state}}","pending":2,"held":0,"failed":{{failed}},"lastError":{{(error is null ? "null" : "\"" + error + "\"")}},"pullRequest":{{(pr is null ? "null" : "\"" + pr + "\"")}},"conflicts":{{conflicts ?? "null"}},"withConflicts":false}""";

    /// <summary>Every timer fires at once and moves the clock forward by its due time.</summary>
    private sealed class SteppingClock : TimeProvider
    {
        private long _ticks = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero).UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan) Interlocked.Add(ref _ticks, dueTime.Ticks);
            return System.CreateTimer(callback, state, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    private static async Task<TestCli> LoggedInAsync(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var cli = new TestCli(respond) { Clock = new SteppingClock() };
        (await cli.LoginDevAsync(Url)).Should().Be(0, cli.Err.ToString());
        cli.Handler.Requests.Clear();
        cli.Handler.Bodies.Clear();
        return cli;
    }

    private static HttpResponseMessage Error(HttpStatusCode code, string message) =>
        FakeHandler.Json(code, JsonSerializer.Serialize(new { error = new { code = "0x1", message } }));

    // ---- start / status / break -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Start_posts_and_prints_the_session()
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.Created, Session("active")));

        var code = await cli.RunAsync("solution", "session", "start", "Acme");

        code.Should().Be(0, cli.Err.ToString());
        var request = cli.Handler.Requests.Single();
        request.Method.Should().Be(HttpMethod.Post);
        request.RequestUri!.AbsolutePath.Should().Be("/authoring/git/sessions/Acme");
        cli.Out.ToString().Should().Contain("Acme").And.Contain("active").And.Contain("session/ann-20261208100000").And.Contain("Ann Lee");
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, 2)]
    [InlineData(HttpStatusCode.NotFound, 4)]
    [InlineData(HttpStatusCode.Forbidden, 3)]
    [InlineData(HttpStatusCode.Unauthorized, 3)]
    [InlineData(HttpStatusCode.BadRequest, 5)]
    public async Task Start_maps_the_server_errors_to_exit_codes(HttpStatusCode status, int exit)
    {
        using var cli = await LoggedInAsync(_ => Error(status, "protect main first"));

        var code = await cli.RunAsync("solution", "session", "start", "Acme");

        code.Should().Be(exit, cli.Err.ToString());
        if (status == HttpStatusCode.Conflict) cli.Err.ToString().Should().Contain("protect main first");
    }

    [Theory]
    [InlineData("true", "true")]
    [InlineData("false", "false")]
    [InlineData("null", "unknown")]
    public async Task Status_shows_checks_required(string json, string shown)
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.OK, Session("active").TrimEnd('}') + $$""","checksRequired":{{json}}}"""));

        (await cli.RunAsync("solution", "session", "status", "Acme")).Should().Be(0, cli.Err.ToString());

        cli.Out.ToString().Should().Contain("checksRequired").And.Contain(shown);
    }

    [Fact]
    public async Task Status_prints_json_with_o_json_and_a_row_otherwise()
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.OK, Session("active", conflicts: """["src/Acme/a.xml"]""")));

        (await cli.RunAsync("solution", "session", "status", "Acme", "-o", "json")).Should().Be(0, cli.Err.ToString());
        var json = JsonDocument.Parse(cli.Out.ToString()).RootElement;
        json.GetProperty("state").GetString().Should().Be("active");
        json.GetProperty("conflicts")[0].GetString().Should().Be("src/Acme/a.xml");
        cli.Handler.Requests.Last().Method.Should().Be(HttpMethod.Get);

        (await cli.RunAsync("solution", "session", "status", "Acme")).Should().Be(0, cli.Err.ToString());
        cli.Out.ToString().Should().Contain("src/Acme/a.xml").And.Contain("pending");
    }

    [Fact]
    public async Task Status_without_a_session_is_exit_4()
    {
        using var cli = await LoggedInAsync(_ => Error(HttpStatusCode.NotFound, "The solution has no edit session."));

        (await cli.RunAsync("solution", "session", "status", "Acme")).Should().Be(4);
    }

    [Fact]
    public async Task Break_posts_and_names_the_previous_owner()
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.OK, """{"solution":"Acme","state":"broken","previousOwner":"Ann Lee","branch":"session/x"}"""));

        var code = await cli.RunAsync("solution", "session", "break", "Acme");

        code.Should().Be(0, cli.Err.ToString());
        cli.Handler.Requests.Single().RequestUri!.AbsolutePath.Should().Be("/authoring/git/sessions/Acme/break");
        cli.Out.ToString().Should().Contain("Ann Lee");
    }

    [Fact]
    public async Task Break_by_a_non_administrator_is_exit_3()
    {
        using var cli = await LoggedInAsync(_ => Error(HttpStatusCode.Forbidden, "System Administrator only."));

        (await cli.RunAsync("solution", "session", "break", "Acme")).Should().Be(3);
    }

    // ---- finish ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Finish_without_wait_returns_at_once_and_passes_with_conflicts()
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.Accepted, """{"solution":"Acme","state":"finishing","branch":"session/x","withConflicts":true}"""));

        var code = await cli.RunAsync("solution", "session", "finish", "Acme", "--with-conflicts");

        code.Should().Be(0, cli.Err.ToString());
        var request = cli.Handler.Requests.Single();
        request.Method.Should().Be(HttpMethod.Post);
        request.RequestUri!.PathAndQuery.Should().Be("/authoring/git/sessions/Acme/finish?withConflicts=true");
        cli.Out.ToString().Should().Contain("finishing");
    }

    [Fact]
    public async Task Finish_without_with_conflicts_sends_no_query()
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.Accepted, """{"solution":"Acme","state":"finishing"}"""));

        (await cli.RunAsync("solution", "session", "finish", "Acme")).Should().Be(0, cli.Err.ToString());

        cli.Handler.Requests.Single().RequestUri!.Query.Should().BeEmpty();
    }

    [Fact]
    public async Task Finish_refused_by_the_server_is_exit_2_with_its_message()
    {
        using var cli = await LoggedInAsync(_ => Error(HttpStatusCode.Conflict, "The newest snapshot holds a secret."));

        var code = await cli.RunAsync("solution", "session", "finish", "Acme");

        code.Should().Be(2);
        cli.Err.ToString().Should().Contain("holds a secret");
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> Script(params string[] statuses)
    {
        var polls = 0;
        return req => req.Method == HttpMethod.Post
            ? FakeHandler.Json(HttpStatusCode.Accepted, """{"solution":"Acme","state":"finishing"}""")
            : FakeHandler.Json(HttpStatusCode.OK, statuses[Math.Min(Interlocked.Increment(ref polls) - 1, statuses.Length - 1)]);
    }

    [Fact]
    public async Task Finish_wait_polls_until_finished_and_prints_the_pull_request()
    {
        using var cli = await LoggedInAsync(Script(Session("finishing"), Session("finishing"), Session("finished", pr: "https://github.com/acme/app/pull/7")));

        var code = await cli.RunAsync("solution", "session", "finish", "Acme", "--wait", "60");

        code.Should().Be(0, cli.Err.ToString());
        cli.Out.ToString().Should().Contain("https://github.com/acme/app/pull/7");
        cli.Handler.Requests.Count(r => r.Method == HttpMethod.Get).Should().Be(3);
        cli.Handler.Requests.Where(r => r.Method == HttpMethod.Get).Should().OnlyContain(r => r.RequestUri!.Query == "?checks=false",
            "the poll does not ask the server to look up the required checks on the host");
    }

    [Fact]
    public async Task Finish_wait_with_no_changes_says_so_and_exits_0()
    {
        using var cli = await LoggedInAsync(Script(Session("finished")));

        var code = await cli.RunAsync("solution", "session", "finish", "Acme", "--wait", "60");

        code.Should().Be(0, cli.Err.ToString());
        cli.Out.ToString().Should().Contain("no changes");
    }

    [Fact]
    public async Task Finish_wait_with_conflicts_exits_2_and_lists_them()
    {
        using var cli = await LoggedInAsync(Script(Session("finishing"), Session("active", conflicts: """["src/Acme/a.xml","src/Acme/b.xml"]""")));

        var code = await cli.RunAsync("solution", "session", "finish", "Acme", "--wait", "60");

        code.Should().Be(2);
        cli.Out.ToString().Should().Contain("src/Acme/a.xml").And.Contain("src/Acme/b.xml").And.Contain("--with-conflicts");
    }

    [Fact]
    public async Task Finish_wait_with_a_refusal_error_exits_2_and_prints_it()
    {
        using var cli = await LoggedInAsync(Script(Session("active", error: "The newest snapshot holds a secret at a.js:3.")));

        var code = await cli.RunAsync("solution", "session", "finish", "Acme", "--wait", "60");

        code.Should().Be(2);
        cli.Out.ToString().Should().Contain("holds a secret at a.js:3");
    }

    [Fact]
    public async Task Finish_wait_keeps_waiting_while_finishing_shows_a_delay()
    {
        using var cli = await LoggedInAsync(Script(Session("finishing", error: "Finish delayed: host unavailable, retrying with a backoff."), Session("finished", pr: "https://h/pr/1")));

        (await cli.RunAsync("solution", "session", "finish", "Acme", "--wait", "60")).Should().Be(0, cli.Err.ToString());
    }

    [Fact]
    public async Task Finish_wait_timeout_is_exit_6_and_prints_the_state()
    {
        using var cli = await LoggedInAsync(Script(Session("finishing")));

        var code = await cli.RunAsync("solution", "session", "finish", "Acme", "--wait", "5");

        code.Should().Be(6);
        cli.Out.ToString().Should().Contain("finishing");
        cli.Err.ToString().Should().Contain("still finishing");
        cli.Handler.Requests.Count(r => r.Method == HttpMethod.Get).Should().BeInRange(2, 4);
    }

    [Fact]
    public async Task Finish_wait_on_a_finishing_session_blocked_by_a_failed_commit_is_exit_2()
    {
        using var cli = await LoggedInAsync(Script(Session("finishing", error: "The host refused the credential.", failed: 1)));

        var code = await cli.RunAsync("solution", "session", "finish", "Acme", "--wait", "600");

        code.Should().Be(2, "a failed commit never drains by itself: waiting would only end at the timeout");
        cli.Out.ToString().Should().Contain("The host refused the credential.").And.Contain("set the credential again or break the session");
        cli.Handler.Requests.Count(r => r.Method == HttpMethod.Get).Should().Be(1);
    }

    [Fact]
    public async Task Finish_wait_on_a_broken_session_is_exit_2()
    {
        using var cli = await LoggedInAsync(Script(Session("broken")));

        (await cli.RunAsync("solution", "session", "finish", "Acme", "--wait", "60")).Should().Be(2);
        cli.Out.ToString().Should().Contain("broken");
    }

    [Fact]
    public async Task A_negative_wait_is_a_usage_error()
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.Accepted, "{}"));

        (await cli.RunAsync("solution", "session", "finish", "Acme", "--wait", "-3")).Should().Be(2);
        cli.Handler.Requests.Should().BeEmpty();
    }

    // ---- bind --app-file ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Bind_sends_the_app_file()
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.Created,
            """{"solution":"Acme","remote":"https://github.com/acme/app.git","host":"github","branch":"main","folder":"src/Acme","appFile":"apps/Tracker/app.yaml","credential":{"kind":"token","set":true,"keyId":"1a2b3c4d"},"session":null}"""));
        cli.Input = "ghp_token\n";

        var code = await cli.RunAsync("solution", "git", "bind", "Acme", "--remote", "https://github.com/acme/app.git", "--token-file", "-", "--app-file", "apps/Tracker/app.yaml");

        code.Should().Be(0, cli.Err.ToString());
        JsonDocument.Parse(cli.Handler.Bodies.Single()!).RootElement.GetProperty("appFile").GetString().Should().Be("apps/Tracker/app.yaml");
        cli.Out.ToString().Should().Contain("apps/Tracker/app.yaml");
    }

    [Fact]
    public async Task A_rejected_app_file_is_exit_5()
    {
        using var cli = await LoggedInAsync(_ => Error(HttpStatusCode.BadRequest, "The app file must be a relative repository path."));
        cli.Input = "ghp_token\n";

        (await cli.RunAsync("solution", "git", "bind", "Acme", "--remote", "https://github.com/acme/app.git", "--token-file", "-", "--app-file", "/abs.yaml")).Should().Be(5);
    }

    // ---- cancel (X.17c) -------------------------------------------------------------------------------------------------------

    private const string PlanNoLoss =
        """{"restored":["Role Alpha"],"changed":[{"type":61,"name":"acme_/config.js"}],"deleted":[{"type":20,"name":"Role Gamma"}],"kept":[],"dataLoss":[],"mainCommit":"m41n"}""";

    private const string PlanWithLoss =
        """{"restored":[],"changed":[],"deleted":[{"type":1,"name":"acme_item"}],"kept":[],"dataLoss":[{"table":"acme_item","column":null,"rows":2},{"table":"account","column":"acme_code","rows":5}],"mainCommit":"m41n"}""";

    private static Func<HttpRequestMessage, HttpResponseMessage> CancelServer(string plan, Func<HttpResponseMessage>? post = null) =>
        req => req.Method == HttpMethod.Get
            ? FakeHandler.Json(HttpStatusCode.OK, plan)
            : post?.Invoke() ?? FakeHandler.Json(HttpStatusCode.OK, $$"""{"solution":"Acme","state":"cancelled","plan":{{plan}}}""");

    [Fact]
    public async Task Cancel_plan_prints_the_plan_and_changes_nothing()
    {
        using var cli = await LoggedInAsync(CancelServer(PlanNoLoss));

        var code = await cli.RunAsync("solution", "session", "cancel", "Acme", "--plan");

        code.Should().Be(0, cli.Err.ToString());
        var request = cli.Handler.Requests.Single();
        request.Method.Should().Be(HttpMethod.Get);
        request.RequestUri!.AbsolutePath.Should().Be("/authoring/git/sessions/Acme/cancel-plan");
        cli.Out.ToString().Should().Contain("Role Alpha").And.Contain("Changed back").And.Contain("acme_/config.js").And.Contain("Role Gamma")
            .And.Contain("1 changed back");
    }

    [Fact]
    public async Task Cancel_plan_with_o_json_prints_the_server_document()
    {
        using var cli = await LoggedInAsync(CancelServer(PlanWithLoss));

        (await cli.RunAsync("solution", "session", "cancel", "Acme", "--plan", "-o", "json")).Should().Be(0, cli.Err.ToString());

        var json = JsonDocument.Parse(cli.Out.ToString()).RootElement;
        json.GetProperty("dataLoss").GetArrayLength().Should().Be(2);
        json.GetProperty("mainCommit").GetString().Should().Be("m41n");
    }

    [Fact]
    public async Task Cancel_yes_posts_an_empty_confirmation_and_the_main_commit()
    {
        using var cli = await LoggedInAsync(CancelServer(PlanNoLoss));

        var code = await cli.RunAsync("solution", "session", "cancel", "Acme", "--yes");

        code.Should().Be(0, cli.Err.ToString());
        cli.Handler.Requests.Should().HaveCount(2);
        var post = cli.Handler.Requests[1];
        post.Method.Should().Be(HttpMethod.Post);
        post.RequestUri!.AbsolutePath.Should().Be("/authoring/git/sessions/Acme/cancel");
        var body = JsonDocument.Parse(cli.Handler.Bodies[1]!).RootElement;
        body.GetProperty("expectedDataLoss").GetArrayLength().Should().Be(0);
        body.GetProperty("mainCommit").GetString().Should().Be("m41n");
        cli.Out.ToString().Should().Contain("Cancelled the edit session of 'Acme'").And.Contain("1 restored").And.Contain("1 changed back").And.Contain("1 deleted");
    }

    [Fact]
    public async Task Cancel_expect_data_loss_posts_each_confirmation()
    {
        using var cli = await LoggedInAsync(CancelServer(PlanWithLoss));

        var code = await cli.RunAsync("solution", "session", "cancel", "Acme", "--yes",
            "--expect-data-loss", "acme_item=2", "--expect-data-loss", "account.acme_code=5");

        code.Should().Be(0, cli.Err.ToString());
        var body = JsonDocument.Parse(cli.Handler.Bodies[1]!).RootElement.GetProperty("expectedDataLoss");
        body.GetArrayLength().Should().Be(2);
        body[0].GetProperty("table").GetString().Should().Be("acme_item");
        body[0].GetProperty("column").ValueKind.Should().Be(JsonValueKind.Null);
        body[0].GetProperty("rows").GetInt64().Should().Be(2);
        body[1].GetProperty("table").GetString().Should().Be("account");
        body[1].GetProperty("column").GetString().Should().Be("acme_code");
        body[1].GetProperty("rows").GetInt64().Should().Be(5);
    }

    [Fact]
    public async Task Cancel_with_unconfirmed_data_loss_is_exit_2_and_posts_nothing()
    {
        using var cli = await LoggedInAsync(CancelServer(PlanWithLoss));

        var code = await cli.RunAsync("solution", "session", "cancel", "Acme", "--yes", "--expect-data-loss", "acme_item=2");

        code.Should().Be(2);
        cli.Handler.Requests.Should().ContainSingle().Which.Method.Should().Be(HttpMethod.Get);
        cli.Err.ToString().Should().Contain("would drop data").And.Contain("--expect-data-loss account.acme_code=5").And.NotContain("--expect-data-loss acme_item");
    }

    [Theory]
    [InlineData("acme_item")]
    [InlineData("acme_item=")]
    [InlineData("=2")]
    [InlineData("acme_item=-1")]
    [InlineData("acme_item.=2")]
    [InlineData("acme_item=two")]
    public async Task Cancel_with_a_malformed_expectation_is_exit_2_before_any_request(string value)
    {
        using var cli = await LoggedInAsync(CancelServer(PlanWithLoss));

        var code = await cli.RunAsync("solution", "session", "cancel", "Acme", "--yes", "--expect-data-loss", value);

        code.Should().Be(2);
        cli.Handler.Requests.Should().BeEmpty();
        cli.Err.ToString().Should().Contain("--expect-data-loss");
    }

    [Fact]
    public async Task Cancel_without_yes_and_no_terminal_is_refused_and_posts_nothing()
    {
        using var cli = await LoggedInAsync(CancelServer(PlanNoLoss));

        var code = await cli.RunAsync("solution", "session", "cancel", "Acme");

        code.Should().Be(2);
        cli.Handler.Requests.Should().ContainSingle().Which.Method.Should().Be(HttpMethod.Get);
        cli.Err.ToString().Should().Contain("Role Gamma", "the plan is shown before the question");
    }

    [Fact]
    public async Task Cancel_whose_plan_changed_is_exit_2_and_prints_the_fresh_plan()
    {
        var fresh = """{"restored":[],"changed":[],"deleted":[{"type":20,"name":"Role Delta"}],"kept":[],"dataLoss":[],"mainCommit":"n3w"}""";
        using var cli = await LoggedInAsync(CancelServer(PlanNoLoss, () => FakeHandler.Json(HttpStatusCode.Conflict,
            $$"""{"error":{"code":"0x80040203","message":"The bound branch moved since its plan."},"plan":{{fresh}}}""")));

        var code = await cli.RunAsync("solution", "session", "cancel", "Acme", "--yes");

        code.Should().Be(2);
        cli.Err.ToString().Should().Contain("The bound branch moved").And.Contain("The plan changed").And.Contain("Role Delta");
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, 2)]
    [InlineData(HttpStatusCode.NotFound, 4)]
    [InlineData(HttpStatusCode.Forbidden, 3)]
    public async Task Cancel_plan_maps_the_server_errors_to_exit_codes(HttpStatusCode status, int exit)
    {
        using var cli = await LoggedInAsync(_ => Error(status, "The edit session is finishing: it cannot be cancelled."));

        (await cli.RunAsync("solution", "session", "cancel", "Acme", "--yes")).Should().Be(exit);
        cli.Handler.Requests.Should().ContainSingle();
    }
}
