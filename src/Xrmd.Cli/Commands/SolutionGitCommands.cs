using System.CommandLine;
using System.Text.Json;
using Xrmd.Cli.Http;

namespace Xrmd.Cli.Commands;

/// <summary>
/// <c>xrmd solution git bind|status|unbind|credential|log</c> (plan X.17a, task 5) over the <c>/authoring/git</c> endpoints. The credential
/// never is a command-line argument value: a token comes from <c>--token-file &lt;path&gt;</c> or from stdin (<c>--token-file -</c>), a GitHub
/// App private key from a PEM file. Nothing read from them is echoed, not even in an error. A 409 of the server (managed or unknown
/// solution, bound already, production organization, no secrets key) ends with exit code 2 and the server's message.
/// </summary>
internal static class SolutionGitCommands
{
    private const int DefaultTop = 50;

    public static Command Build(CliContext ctx) => new("git", "Bind an unmanaged solution to a Git repository: bind, status, unbind, credential, checks, log.")
    {
        Bind(ctx),
        Status(ctx),
        Unbind(ctx),
        Credential(ctx),
        Checks(ctx),
        Log(ctx),
    };

    private sealed record CredentialOptions(Option<string?> TokenFile, Option<string?> GitHubApp, Option<string?> Installation, Option<string?> PrivateKey);

    private static CredentialOptions NewCredentialOptions() => new(
        new Option<string?>("--token-file") { Description = "A file that holds the access token, or - to read it from standard input. The token is never an argument value." },
        new Option<string?>("--github-app") { Description = "The id of a GitHub App (github hosts only); with --installation and --private-key." },
        new Option<string?>("--installation") { Description = "The installation id of the GitHub App." },
        new Option<string?>("--private-key") { Description = "A PEM file with the private key of the GitHub App." });

    private static void AddTo(Command command, CredentialOptions o)
    {
        command.Options.Add(o.TokenFile);
        command.Options.Add(o.GitHubApp);
        command.Options.Add(o.Installation);
        command.Options.Add(o.PrivateKey);
        // A token typed as an argument is a usage error that never repeats it.
        MailboxCommands.MarkTakesSecret(command, "A token is never a command-line argument: pass --token-file <path>, or --token-file - to read it from standard input.");
    }

    private static Argument<string> SolutionArgument() => new("solution") { Description = "Unique name of the unmanaged solution." };

    // ---- commands -------------------------------------------------------------------------------------------------------------

    private static Command Bind(CliContext ctx)
    {
        var solution = SolutionArgument();
        var remote = new Option<string>("--remote") { Description = "The https URL of the Git repository.", Required = true };
        var host = new Option<string?>("--host") { Description = "github, azuredevops or gitlab; needed for a host that is not recognized from the remote." };
        var branch = new Option<string?>("--branch") { Description = "The branch (default main)." };
        var folder = new Option<string?>("--folder") { Description = "The folder in the repository (default src/<solution>)." };
        var appFile = new Option<string?>("--app-file") { Description = "The repository path of the app.yaml that describes the application built on this solution (for example apps/Tracker/app.yaml); app.lock sits next to it. Optional." };
        var credential = NewCredentialOptions();
        var command = new Command("bind",
            "Bind an unmanaged solution to a Git repository, with the credential that reaches it. Exit code 2 for a rejected request " +
            "(managed or unknown solution, already bound, production organization, XRMD_SECRETS_KEY not set) and for a bad command line.")
        { solution, remote, host, branch, folder, appFile };
        AddTo(command, credential);
        command.SetAction(async (parse, ct) =>
        {
            var body = new Dictionary<string, object?> { ["remote"] = parse.GetValue(remote), ["credential"] = await ReadCredentialAsync(ctx, parse, credential, ct) };
            if (parse.GetValue(host) is { } h) body["host"] = h;
            if (parse.GetValue(branch) is { } b) body["branch"] = b;
            if (parse.GetValue(folder) is { } f) body["folder"] = f;
            if (parse.GetValue(appFile) is { } a) body["appFile"] = a;
            var response = await CallAsync(ctx, HttpMethod.Put, $"git/bindings/{Uri.EscapeDataString(parse.GetValue(solution)!)}", body, ct);
            WriteStatus(ctx, response.Json);
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command Status(CliContext ctx)
    {
        var solution = new Argument<string?>("solution") { Description = "Unique name of the solution; without it, every binding.", Arity = ArgumentArity.ZeroOrOne };
        var command = new Command("status", "Show the Git binding of a solution, or of all solutions (never the credential: its kind, whether it is set, and the id of the key that protects it).") { solution };
        command.SetAction(async (parse, ct) =>
        {
            var name = parse.GetValue(solution);
            var path = name is null ? "git/bindings" : $"git/bindings/{Uri.EscapeDataString(name)}";
            WriteStatus(ctx, (await CallAsync(ctx, HttpMethod.Get, path, null, ct)).Json);
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command Unbind(CliContext ctx)
    {
        var solution = SolutionArgument();
        var command = new Command("unbind", "Remove the Git binding of a solution, with its credential.") { solution };
        command.SetAction(async (parse, ct) =>
        {
            var name = parse.GetValue(solution)!;
            await CallAsync(ctx, HttpMethod.Delete, $"git/bindings/{Uri.EscapeDataString(name)}", null, ct);
            ctx.WriteResult(new { unbound = name }, $"Unbound '{name}'.");
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command Credential(CliContext ctx)
    {
        var solution = SolutionArgument();
        var credential = NewCredentialOptions();
        var command = new Command("credential", "Replace the credential of a bound solution (the same options as bind).") { solution };
        AddTo(command, credential);
        command.SetAction(async (parse, ct) =>
        {
            var body = new Dictionary<string, object?> { ["credential"] = await ReadCredentialAsync(ctx, parse, credential, ct) };
            var response = await CallAsync(ctx, HttpMethod.Put, $"git/bindings/{Uri.EscapeDataString(parse.GetValue(solution)!)}/credential", body, ct);
            WriteStatus(ctx, response.Json);
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command Checks(CliContext ctx)
    {
        var solution = new Argument<string>("solution") { Description = "Unique name of the bound solution." };
        var command = new Command("checks",
            "Propose the required checks file (System Administrator): writes the CI file of the repository's host on the branch xrmverse/checks (from the bound branch) and opens the pull request " +
            "\"xrmverse: solution checks\". The check is named xrmverse-solution-checks; it installs the xrmd CLI of the server's version and runs 'solution pack', 'solution scan' and, with an app file, " +
            "'solution build --verify-folder'. xrmverse never writes the bound branch and never merges: review and merge the pull request, then require the check on the host. " +
            "A pull request that is open already is reported, not duplicated. Exit code 2 when the branch xrmverse/checks exists without an open pull request or the host refuses.")
        { solution };
        command.SetAction(async (parse, ct) =>
        {
            var name = parse.GetValue(solution)!;
            var result = (await CallAsync(ctx, HttpMethod.Post, $"git/bindings/{Uri.EscapeDataString(name)}/checks", null, ct)).Json
                         ?? throw new CliException(ExitCodes.Unexpected, "The server returned no JSON for the checks proposal.");
            if (ctx.Format == Output.OutputFormat.Json) { ctx.Write(result); return ExitCodes.Ok; }
            string Text(string member) => result.TryGetProperty(member, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : "";
            ctx.Env.Out.WriteLine(Text("state") switch
            {
                "opened" => $"Opened the pull request for the required checks file {Text("path")} of '{name}': {Text("pullRequest")}",
                "alreadyOpen" => $"A pull request for the required checks file of '{name}' is open already (nothing was opened): {Text("pullRequest")}",
                _ => $"The bound branch holds the required checks file {Text("path")} of '{name}' already: nothing to propose.",
            });
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command Log(CliContext ctx)
    {
        var solution = new Argument<string?>("solution") { Description = "Unique name of the solution; without it, every solution.", Arity = ArgumentArity.ZeroOrOne };
        var top = new Option<int>("--top") { Description = $"How many events, newest first (default {DefaultTop}).", DefaultValueFactory = _ => DefaultTop };
        var command = new Command("log", "List the Git events (bind, unbind, credential, checks, organization kind), newest first.") { solution, top };
        command.SetAction(async (parse, ct) =>
        {
            var count = parse.GetValue(top);
            if (count < 1) throw new CliException(ExitCodes.Usage, "--top must be a positive number.");
            var path = $"git/events?top={count.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            if (parse.GetValue(solution) is { } name) path += "&solution=" + Uri.EscapeDataString(name);
            ctx.Write((await CallAsync(ctx, HttpMethod.Get, path, null, ct)).Json ?? throw new CliException(ExitCodes.Unexpected, "The server returned no JSON for the Git events."));
            return ExitCodes.Ok;
        });
        return command;
    }

    // ---- helpers --------------------------------------------------------------------------------------------------------------

    /// <summary>Calls the authoring API; a 409 becomes exit code 2 with the server's message (Global Constraints).</summary>
    internal static async Task<XrmdResponse> CallAsync(CliContext ctx, HttpMethod method, string path, object? body, CancellationToken ct, bool admin = false)
    {
        var client = ctx.CreateClient();
        var content = body is null ? null : XrmdClient.JsonContent(body);
        try
        {
            return admin ? await client.AdminAsync(method, path, content, ct) : await client.AuthoringAsync(method, path, content, ct);
        }
        catch (CliException ex) when (ex.HttpStatus == 409)
        {
            throw new CliException(ExitCodes.Usage, ex.Message, ex) { HttpStatus = ex.HttpStatus };
        }
    }

    /// <summary>The credential object of the request from the options; exit code 2 when they are incomplete or conflicting.</summary>
    private static async Task<object> ReadCredentialAsync(CliContext ctx, ParseResult parse, CredentialOptions o, CancellationToken ct)
    {
        var tokenFile = parse.GetValue(o.TokenFile);
        var app = parse.GetValue(o.GitHubApp);
        var installation = parse.GetValue(o.Installation);
        var keyFile = parse.GetValue(o.PrivateKey);
        if (tokenFile is not null && (app is not null || installation is not null || keyFile is not null))
            throw new CliException(ExitCodes.Usage, "Give either --token-file, or --github-app with --installation and --private-key, not both.");
        if (tokenFile is not null)
        {
            string text;
            try
            {
                text = tokenFile == "-" ? await ctx.Env.In.ReadToEndAsync(ct) : await File.ReadAllTextAsync(tokenFile, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new CliException(ExitCodes.Usage, $"Cannot read the token from '{tokenFile}'.");
            }
            var token = text.Trim();
            if (token.Length == 0) throw new CliException(ExitCodes.Usage, tokenFile == "-" ? "Standard input holds no token." : $"The token file '{tokenFile}' is empty.");
            return new { kind = "token", token };
        }
        if (app is null && installation is null && keyFile is null)
            throw new CliException(ExitCodes.Usage, "A credential is required: --token-file <path>|- or --github-app <appId> --installation <id> --private-key <pem file>.");
        if (app is null || installation is null || keyFile is null)
            throw new CliException(ExitCodes.Usage, "A GitHub App credential needs --github-app, --installation and --private-key together.");
        string pem;
        try
        {
            pem = await File.ReadAllTextAsync(keyFile, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new CliException(ExitCodes.Usage, $"Cannot read the private key from '{keyFile}'.");
        }
        if (string.IsNullOrWhiteSpace(pem)) throw new CliException(ExitCodes.Usage, $"The private key file '{keyFile}' is empty.");
        return new { kind = "githubApp", appId = app, installationId = installation, privateKey = pem };
    }

    /// <summary>Json as the server sent it; a table with one flat row per binding.</summary>
    private static void WriteStatus(CliContext ctx, JsonElement? json)
    {
        var body = json ?? throw new CliException(ExitCodes.Unexpected, "The server returned no JSON for the Git binding.");
        if (ctx.Format == Output.OutputFormat.Json) { ctx.Write(body); return; }
        var items = body.ValueKind == JsonValueKind.Array ? body.EnumerateArray().ToList() : [body];
        ctx.Write(items.Select(Flatten).ToList());
    }

    private static Dictionary<string, object?> Flatten(JsonElement b)
    {
        string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : "";
        var credential = b.TryGetProperty("credential", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
        var set = credential.ValueKind == JsonValueKind.Object && credential.TryGetProperty("set", out var s) && s.ValueKind == JsonValueKind.True;
        return new Dictionary<string, object?>
        {
            ["solution"] = Text(b, "solution"),
            ["remote"] = Text(b, "remote"),
            ["host"] = Text(b, "host"),
            ["branch"] = Text(b, "branch"),
            ["folder"] = Text(b, "folder"),
            ["appFile"] = Text(b, "appFile"),
            ["credential"] = credential.ValueKind == JsonValueKind.Object ? $"{Text(credential, "kind")} ({(set ? "set" : "not set")})" : "",
            ["keyId"] = credential.ValueKind == JsonValueKind.Object ? Text(credential, "keyId") : "",
            ["createdOn"] = Text(b, "createdOn"),
        };
    }
}
