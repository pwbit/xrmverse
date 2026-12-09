using System.Net;
using System.Text.Json;
using FluentAssertions;

namespace Xrmd.Cli.Tests;

/// <summary><c>xrmd solution git ...</c> and <c>xrmd server org kind</c> (X.17a, task 5) against a scripted server.</summary>
public sealed class SolutionGitCommandsTests : IDisposable
{
    private const string Secret = "ghp_SuperSecretTokenValue123";
    private const string Status = """{"solution":"Acme","remote":"https://github.com/acme/app.git","host":"github","branch":"main","folder":"src/Acme","credential":{"kind":"token","set":true,"keyId":"1a2b3c4d"},"session":null,"createdOn":"2026-12-08T10:00:00Z","createdBy":"00000000-0000-0000-0000-000000000001"}""";

    private readonly string _dir = Directory.CreateTempSubdirectory("xrmd-git-cli-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private static async Task<TestCli> LoggedInAsync(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var cli = new TestCli(respond);
        (await cli.LoginDevAsync()).Should().Be(0, cli.Err.ToString());
        cli.Handler.Requests.Clear();
        cli.Handler.Bodies.Clear();
        return cli;
    }

    private string Write(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static HttpResponseMessage Error(HttpStatusCode code, string message) =>
        FakeHandler.Json(code, JsonSerializer.Serialize(new { error = new { code = "0x1", message } }));

    // ---- bind ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Bind_with_a_token_file_sends_the_binding_and_prints_the_status()
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.Created, Status));
        var file = Write("token.txt", Secret + "\n");

        var code = await cli.RunAsync("solution", "git", "bind", "Acme", "--remote", "https://github.com/acme/app.git", "--branch", "dev", "--folder", "src/x", "--token-file", file);

        code.Should().Be(0, cli.Err.ToString());
        var request = cli.Handler.Requests.Single();
        request.Method.Should().Be(HttpMethod.Put);
        request.RequestUri!.AbsolutePath.Should().Be("/authoring/git/bindings/Acme");
        var body = JsonDocument.Parse(cli.Handler.Bodies.Single()!).RootElement;
        body.GetProperty("remote").GetString().Should().Be("https://github.com/acme/app.git");
        body.GetProperty("branch").GetString().Should().Be("dev");
        body.GetProperty("folder").GetString().Should().Be("src/x");
        body.GetProperty("credential").GetProperty("kind").GetString().Should().Be("token");
        body.GetProperty("credential").GetProperty("token").GetString().Should().Be(Secret);
        cli.Out.ToString().Should().Contain("Acme").And.Contain("github").And.Contain("1a2b3c4d");
    }

    [Fact]
    public async Task Bind_reads_the_token_from_stdin_with_a_dash()
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.Created, Status));
        cli.Input = Secret + "\n";

        var code = await cli.RunAsync("solution", "git", "bind", "Acme", "--remote", "https://github.com/acme/app.git", "--token-file", "-");

        code.Should().Be(0, cli.Err.ToString());
        JsonDocument.Parse(cli.Handler.Bodies.Single()!).RootElement.GetProperty("credential").GetProperty("token").GetString().Should().Be(Secret);
    }

    [Fact]
    public async Task Bind_with_a_github_app_reads_the_pem_file()
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.Created, Status));
        var pem = "-----BEGIN RSA PRIVATE KEY-----\nabc\n-----END RSA PRIVATE KEY-----\n";

        var code = await cli.RunAsync("solution", "git", "bind", "Acme", "--remote", "https://github.com/acme/app.git",
            "--github-app", "12345", "--installation", "678", "--private-key", Write("key.pem", pem));

        code.Should().Be(0, cli.Err.ToString());
        var credential = JsonDocument.Parse(cli.Handler.Bodies.Single()!).RootElement.GetProperty("credential");
        credential.GetProperty("kind").GetString().Should().Be("githubApp");
        credential.GetProperty("appId").GetString().Should().Be("12345");
        credential.GetProperty("installationId").GetString().Should().Be("678");
        credential.GetProperty("privateKey").GetString().Should().Be(pem);
    }

    [Fact]
    public async Task Bind_passes_the_host()
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.Created, Status));
        (await cli.RunAsync("solution", "git", "bind", "Acme", "--remote", "https://git.example.com/a.git", "--host", "gitlab", "--token-file", Write("t", Secret)))
            .Should().Be(0, cli.Err.ToString());
        JsonDocument.Parse(cli.Handler.Bodies.Single()!).RootElement.GetProperty("host").GetString().Should().Be("gitlab");
    }

    [Theory]
    [InlineData("none")]
    [InlineData("both")]
    [InlineData("partialApp")]
    [InlineData("emptyToken")]
    [InlineData("missingFile")]
    public async Task Bind_with_a_bad_credential_is_a_usage_error_before_any_request(string scenario)
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.Created, Status));
        var args = new List<string> { "solution", "git", "bind", "Acme", "--remote", "https://github.com/acme/app.git" };
        switch (scenario)
        {
            case "both": args.AddRange(["--token-file", Write("t", Secret), "--github-app", "1", "--installation", "2", "--private-key", Write("k", "pem")]); break;
            case "partialApp": args.AddRange(["--github-app", "1"]); break;
            case "emptyToken": args.AddRange(["--token-file", Write("t", "  \n")]); break;
            case "missingFile": args.AddRange(["--token-file", Path.Combine(_dir, "nope")]); break;
        }

        (await cli.RunAsync([.. args])).Should().Be(ExitCodes.Usage, cli.Err.ToString());
        cli.Handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Bind_without_a_remote_is_a_usage_error()
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.Created, Status));
        (await cli.RunAsync("solution", "git", "bind", "Acme", "--token-file", Write("t", Secret))).Should().Be(ExitCodes.Usage);
        cli.Handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_409_is_exit_2_with_the_server_message()
    {
        using var cli = await LoggedInAsync(_ => Error(HttpStatusCode.Conflict, "The solution 'Acme' is managed: only an unmanaged solution can be bound to a Git repository."));
        var code = await cli.RunAsync("solution", "git", "bind", "Acme", "--remote", "https://github.com/acme/app.git", "--token-file", Write("t", Secret));
        code.Should().Be(ExitCodes.Usage);
        cli.Err.ToString().Should().Contain("is managed").And.NotContain(Secret);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, ExitCodes.Auth)]
    [InlineData(HttpStatusCode.Unauthorized, ExitCodes.Auth)]
    [InlineData(HttpStatusCode.BadRequest, ExitCodes.Rejected)]
    public async Task Other_failures_keep_the_existing_exit_codes(HttpStatusCode status, int expected)
    {
        using var cli = await LoggedInAsync(_ => Error(status, "refused"));
        (await cli.RunAsync("solution", "git", "bind", "Acme", "--remote", "https://github.com/acme/app.git", "--token-file", Write("t", Secret))).Should().Be(expected);
    }

    // ---- checks (X.17c task 4) -----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("opened", HttpStatusCode.Created, "Opened the pull request")]
    [InlineData("alreadyOpen", HttpStatusCode.OK, "open already")]
    [InlineData("inPlace", HttpStatusCode.OK, "holds the required checks file")]
    public async Task Checks_posts_and_prints_the_result(string state, HttpStatusCode status, string text)
    {
        var body = $$"""{"solution":"Acme","state":"{{state}}","branch":"xrmverse/checks","path":".github/workflows/xrmverse-solution-checks.yml","pullRequest":"https://github.com/acme/app/pull/3"}""";
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(status, body));

        var code = await cli.RunAsync("solution", "git", "checks", "Acme");

        code.Should().Be(0, cli.Err.ToString());
        var request = cli.Handler.Requests.Single();
        request.Method.Should().Be(HttpMethod.Post);
        request.RequestUri!.AbsolutePath.Should().Be("/authoring/git/bindings/Acme/checks");
        cli.Out.ToString().Should().Contain(text);
        if (state != "inPlace") cli.Out.ToString().Should().Contain("https://github.com/acme/app/pull/3");
    }

    [Fact]
    public async Task Checks_with_o_json_prints_the_server_document()
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.Created, """{"solution":"Acme","state":"opened","pullRequest":"https://github.com/acme/app/pull/3"}"""));

        (await cli.RunAsync("solution", "git", "checks", "Acme", "-o", "json")).Should().Be(0, cli.Err.ToString());

        JsonDocument.Parse(cli.Out.ToString()).RootElement.GetProperty("state").GetString().Should().Be("opened");
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, ExitCodes.Usage)]
    [InlineData(HttpStatusCode.NotFound, ExitCodes.NotFound)]
    [InlineData(HttpStatusCode.Forbidden, ExitCodes.Auth)]
    [InlineData(HttpStatusCode.Unauthorized, ExitCodes.Auth)]
    [InlineData(HttpStatusCode.BadRequest, ExitCodes.Rejected)]
    public async Task Checks_maps_the_server_errors_to_the_exit_codes_of_the_git_commands(HttpStatusCode status, int expected)
    {
        using var cli = await LoggedInAsync(_ => Error(status, "the branch xrmverse/checks exists without an open pull request"));

        (await cli.RunAsync("solution", "git", "checks", "Acme")).Should().Be(expected, cli.Err.ToString());

        if (status == HttpStatusCode.Conflict) cli.Err.ToString().Should().Contain("without an open pull request");
    }

    [Fact]
    public async Task Without_a_profile_the_commands_exit_3()
    {
        using var cli = new TestCli();
        (await cli.RunAsync("solution", "git", "status")).Should().Be(ExitCodes.Auth);
        (await cli.RunAsync("server", "org", "kind")).Should().Be(ExitCodes.Auth);
    }

    // ---- the token is never an argument -------------------------------------------------------------------------------------

    [Fact]
    public async Task Token_is_never_an_argument_value()
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.Created, Status));
        // No option of the git commands carries a token value: only --token-file exists.
        foreach (var verb in new[] { "bind", "credential" })
        {
            (await cli.RunAsync("solution", "git", verb, "--help")).Should().Be(0);
            var help = cli.Out.ToString();
            help.Should().Contain("--token-file");
            System.Text.RegularExpressions.Regex.IsMatch(help, @"--(token|password|secret)(\s|$)").Should().BeFalse(help);
        }

        // And an attempt to pass one is refused as a usage error without a request.
        var code = await cli.RunAsync("solution", "git", "bind", "Acme", "--remote", "https://github.com/acme/app.git", "--token", Secret);
        code.Should().Be(ExitCodes.Usage);
        cli.Handler.Requests.Should().BeEmpty();
        cli.Err.ToString().Should().NotContain(Secret).And.Contain("--token-file");
        cli.Out.ToString().Should().NotContain(Secret);
    }

    [Fact]
    public async Task Token_is_not_echoed()
    {
        // Success and two rejections: the token reaches neither stdout nor stderr from the CLI's own text.
        foreach (var respond in new Func<HttpRequestMessage, HttpResponseMessage>[]
                 {
                     _ => FakeHandler.Json(HttpStatusCode.Created, Status),
                     _ => Error(HttpStatusCode.BadRequest, "'token' must be at most 4096 characters, without white space."),
                     _ => Error(HttpStatusCode.Conflict, "The solution 'Acme' is bound to a Git repository already: unbind it first."),
                 })
        {
            using var cli = await LoggedInAsync(respond);
            await cli.RunAsync("solution", "git", "bind", "Acme", "--remote", "https://github.com/acme/app.git", "--token-file", Write("t", Secret));
            await cli.RunAsync("solution", "git", "credential", "Acme", "--token-file", Write("t2", Secret), "-o", "json");
            cli.Out.ToString().Should().NotContain(Secret);
            cli.Err.ToString().Should().NotContain(Secret);
        }
    }

    [Fact]
    public async Task Empty_stdin_is_a_usage_error_without_echo()
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.Created, Status));
        cli.Input = "";
        (await cli.RunAsync("solution", "git", "bind", "Acme", "--remote", "https://github.com/acme/app.git", "--token-file", "-")).Should().Be(ExitCodes.Usage);
        cli.Err.ToString().Should().Contain("no token");
    }

    // ---- status, log, credential, unbind -------------------------------------------------------------------------------------

    [Fact]
    public async Task Status_of_one_solution_and_of_all()
    {
        using var cli = await LoggedInAsync(r => r.RequestUri!.AbsolutePath.EndsWith("/bindings", StringComparison.Ordinal)
            ? FakeHandler.Json(HttpStatusCode.OK, $"[{Status}]")
            : FakeHandler.Json(HttpStatusCode.OK, Status));

        (await cli.RunAsync("solution", "git", "status", "Acme")).Should().Be(0, cli.Err.ToString());
        cli.Handler.Requests.Last().RequestUri!.AbsolutePath.Should().Be("/authoring/git/bindings/Acme");
        cli.Out.ToString().Should().Contain("token (set)").And.Contain("1a2b3c4d");

        (await cli.RunAsync("solution", "git", "status")).Should().Be(0, cli.Err.ToString());
        cli.Handler.Requests.Last().RequestUri!.AbsolutePath.Should().Be("/authoring/git/bindings");
        cli.Out.ToString().Should().Contain("Acme");

        (await cli.RunAsync("solution", "git", "status", "Acme", "-o", "json")).Should().Be(0);
        JsonDocument.Parse(cli.Out.ToString()).RootElement.GetProperty("credential").GetProperty("keyId").GetString().Should().Be("1a2b3c4d");
    }

    [Fact]
    public async Task Status_of_an_unbound_solution_exits_4()
    {
        using var cli = await LoggedInAsync(_ => Error(HttpStatusCode.NotFound, "The solution 'Acme' is not bound to a Git repository."));
        (await cli.RunAsync("solution", "git", "status", "Acme")).Should().Be(ExitCodes.NotFound);
        cli.Err.ToString().Should().Contain("not bound");
    }

    [Fact]
    public async Task Unbind_deletes_the_binding()
    {
        using var cli = await LoggedInAsync(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        (await cli.RunAsync("solution", "git", "unbind", "Acme")).Should().Be(0, cli.Err.ToString());
        var request = cli.Handler.Requests.Single();
        request.Method.Should().Be(HttpMethod.Delete);
        request.RequestUri!.AbsolutePath.Should().Be("/authoring/git/bindings/Acme");
        cli.Out.ToString().Should().Contain("Unbound 'Acme'");
    }

    [Fact]
    public async Task Unbind_with_an_active_session_exits_2()
    {
        using var cli = await LoggedInAsync(_ => Error(HttpStatusCode.Conflict, "The solution 'Acme' has an active Git session: finish or discard it before unbinding."));
        (await cli.RunAsync("solution", "git", "unbind", "Acme")).Should().Be(ExitCodes.Usage);
        cli.Err.ToString().Should().Contain("active Git session");
    }

    [Fact]
    public async Task Credential_replaces_the_credential()
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.OK, Status));
        (await cli.RunAsync("solution", "git", "credential", "Acme", "--token-file", Write("t", Secret))).Should().Be(0, cli.Err.ToString());
        var request = cli.Handler.Requests.Single();
        request.Method.Should().Be(HttpMethod.Put);
        request.RequestUri!.AbsolutePath.Should().Be("/authoring/git/bindings/Acme/credential");
        JsonDocument.Parse(cli.Handler.Bodies.Single()!).RootElement.GetProperty("credential").GetProperty("token").GetString().Should().Be(Secret);
    }

    [Fact]
    public async Task Credential_for_an_unbound_solution_exits_4_and_without_options_exits_2()
    {
        using var cli = await LoggedInAsync(_ => Error(HttpStatusCode.NotFound, "The solution 'Acme' is not bound to a Git repository."));
        (await cli.RunAsync("solution", "git", "credential", "Acme", "--token-file", Write("t", Secret))).Should().Be(ExitCodes.NotFound);
        (await cli.RunAsync("solution", "git", "credential", "Acme")).Should().Be(ExitCodes.Usage);
    }

    [Fact]
    public async Task Log_lists_events_with_top_and_solution()
    {
        using var cli = await LoggedInAsync(_ => FakeHandler.Json(HttpStatusCode.OK,
            """[{"eventId":"00000000-0000-0000-0000-000000000009","occurredOn":"2026-12-08T10:00:00Z","userId":"00000000-0000-0000-0000-000000000001","kind":"bind","solution":"Acme","detail":"remote: x","correlationId":"c1"}]"""));

        (await cli.RunAsync("solution", "git", "log", "Acme", "--top", "5")).Should().Be(0, cli.Err.ToString());
        var uri = cli.Handler.Requests.Single().RequestUri!;
        uri.AbsolutePath.Should().Be("/authoring/git/events");
        uri.Query.Should().Contain("top=5").And.Contain("solution=Acme");
        cli.Out.ToString().Should().Contain("bind");

        cli.Handler.Requests.Clear();
        (await cli.RunAsync("solution", "git", "log", "-o", "json")).Should().Be(0);
        cli.Handler.Requests.Single().RequestUri!.Query.Should().Be("?top=50");
        JsonDocument.Parse(cli.Out.ToString()).RootElement[0].GetProperty("kind").GetString().Should().Be("bind");

        (await cli.RunAsync("solution", "git", "log", "--top", "0")).Should().Be(ExitCodes.Usage);
    }

    // ---- server org kind ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Org_kind_shows_sets_and_clears()
    {
        using var cli = await LoggedInAsync(r => FakeHandler.Json(HttpStatusCode.OK, r.Method == HttpMethod.Get ? """{"kind":"test"}""" : """{"kind":"production"}"""));

        (await cli.RunAsync("server", "org", "kind")).Should().Be(0, cli.Err.ToString());
        cli.Handler.Requests.Single().RequestUri!.AbsolutePath.Should().Be("/admin/organization/profile");
        cli.Out.ToString().Should().Contain("test");

        (await cli.RunAsync("server", "org", "kind", "production")).Should().Be(0, cli.Err.ToString());
        JsonDocument.Parse(cli.Handler.Bodies.Last()!).RootElement.GetProperty("kind").GetString().Should().Be("production");

        (await cli.RunAsync("server", "org", "kind", "none")).Should().Be(0, cli.Err.ToString());
        cli.Handler.Requests.Last().Method.Should().Be(HttpMethod.Put);
        JsonDocument.Parse(cli.Handler.Bodies.Last()!).RootElement.GetProperty("kind").ValueKind.Should().Be(JsonValueKind.Null);

        (await cli.RunAsync("server", "org", "kind", "staging")).Should().Be(ExitCodes.Usage);
    }

    [Fact]
    public async Task Org_kind_production_with_bindings_exits_2_naming_the_solutions()
    {
        using var cli = await LoggedInAsync(_ => Error(HttpStatusCode.Conflict, "Unbind first: the solutions Acme are bound to a Git repository."));
        (await cli.RunAsync("server", "org", "kind", "production")).Should().Be(ExitCodes.Usage);
        cli.Err.ToString().Should().Contain("Acme");
    }
}
