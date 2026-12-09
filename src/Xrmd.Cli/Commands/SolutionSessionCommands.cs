using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Xrmd.Cli.Http;

namespace Xrmd.Cli.Commands;

/// <summary>
/// <c>xrmd solution session start|status|finish|cancel|break &lt;solution&gt;</c> (plans X.17b task 8, X.17c task 3): the Git edit sessions of a bound solution over
/// <c>/authoring/git/sessions</c>. Exit codes as the Git binding commands: a 409 of the server is 2, 404 is 4, 401/403 is 3, 400 is 5.
/// <c>finish --wait &lt;seconds&gt;</c> polls the status every 2 seconds: <c>finished</c> ends with 0 and the pull request URL (or "no changes"); a
/// session that is <c>active</c> again with conflicts or an error, <c>broken</c>, or <c>finishing</c> with a failed commit (which never drains by
/// itself), ends with 2 and prints them; running out of time ends with 6 and the state. <c>cancel</c> shows the plan (what main's version restores,
/// changes back and deletes, and the data it drops) and restores the organization to the bound branch once confirmed; a data loss needs
/// <c>--expect-data-loss</c> for each table or column (exit 2 otherwise, nothing changed), and a plan that changed since it was shown is a 409 (exit 2)
/// that prints the fresh plan.
/// </summary>
internal static class SolutionSessionCommands
{
    private const int PollSeconds = 2;

    public static Command Build(CliContext ctx) => new("session", "Edit sessions of a Git-bound solution: start, status, finish, cancel, break.")
    {
        Start(ctx),
        Status(ctx),
        Finish(ctx),
        Cancel(ctx),
        Break(ctx),
    };

    private static Argument<string> SolutionArgument() => new("solution") { Description = "Unique name of the bound solution." };

    private static string Path(string solution, string suffix = "") => $"git/sessions/{Uri.EscapeDataString(solution)}{suffix}";

    private static Command Start(CliContext ctx)
    {
        var solution = SolutionArgument();
        var command = new Command("start",
            "Start an edit session: locks the solution for you and creates a session branch from the bound branch. Exit code 2 when the " +
            "branch is not protected on the host, the organization is a production organization, or another session is open.")
        { solution };
        command.SetAction(async (parse, ct) =>
        {
            var response = await SolutionGitCommands.CallAsync(ctx, HttpMethod.Post, Path(parse.GetValue(solution)!), null, ct);
            WriteStatus(ctx, response.Json);
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command Status(CliContext ctx)
    {
        var solution = SolutionArgument();
        var command = new Command("status",
            "Show the edit session of a solution: owner, branch, state, queued, held and failed commits, the last error, the conflicts and the pull request. " +
            "Without an open session it shows the last one. Use -o json for the full document.")
        { solution };
        command.SetAction(async (parse, ct) =>
        {
            WriteStatus(ctx, (await SolutionGitCommands.CallAsync(ctx, HttpMethod.Get, Path(parse.GetValue(solution)!), null, ct)).Json);
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command Finish(CliContext ctx)
    {
        var solution = SolutionArgument();
        var withConflicts = new Option<bool>("--with-conflicts")
        {
            Description = "When main changed a path the session changed too, open the pull request from the session branch anyway: the host shows the conflict, nothing is overwritten.",
        };
        var wait = new Option<int?>("--wait")
        {
            Description = "Wait up to this many seconds for the result (polls every 2 seconds): exit 0 when finished, 2 on conflicts, a refusal or a failed commit, 6 when the time is up.",
        };
        var command = new Command("finish",
            "Finish the edit session: commits what is queued, then opens a pull request to the bound branch (xrmverse never merges it). " +
            "Without --wait the command returns at once; read the result with 'session status'.")
        { solution, withConflicts, wait };
        command.SetAction(async (parse, ct) =>
        {
            var name = parse.GetValue(solution)!;
            var seconds = parse.GetValue(wait);
            if (seconds is < 0) throw new CliException(ExitCodes.Usage, "--wait must be zero or a positive number of seconds.");
            var path = Path(name, "/finish") + (parse.GetValue(withConflicts) ? "?withConflicts=true" : "");
            var response = await SolutionGitCommands.CallAsync(ctx, HttpMethod.Post, path, null, ct);
            if (seconds is null)
            {
                WriteStatus(ctx, response.Json);
                return ExitCodes.Ok;
            }
            return await WaitAsync(ctx, name, TimeSpan.FromSeconds(seconds.Value), ct);
        });
        return command;
    }

    private static Command Cancel(CliContext ctx)
    {
        var solution = SolutionArgument();
        var planOnly = new Option<bool>("--plan")
        {
            Description = "Print what the cancel would restore, change back and delete, and the data it would drop; change nothing.",
        };
        var expect = new Option<string[]>("--expect-data-loss")
        {
            Description = "Confirm a data loss of the plan: <table>=<rows> for a table, <table>.<column>=<rows> for a column. Repeat it for each one the plan lists; " +
                          "without it a cancel that drops data is refused.",
        };
        var command = new Command("cancel",
            "Cancel the edit session: restore the organization to the solution's version on the bound branch (what main has comes back, what it lacks is " +
            "deleted) and release the lock. The session branch stays on the host. A finishing session cannot be cancelled (exit 2).")
        { solution, planOnly, expect, ctx.YesOption };
        command.SetAction(async (parse, ct) =>
        {
            var name = parse.GetValue(solution)!;
            var expected = ParseExpectations(parse.GetValue(expect) ?? []);
            var plan = (await SolutionGitCommands.CallAsync(ctx, HttpMethod.Get, Path(name, "/cancel-plan"), null, ct)).Json
                       ?? throw new CliException(ExitCodes.Unexpected, "The server returned no JSON for the cancel plan.");
            if (parse.GetValue(planOnly))
            {
                if (ctx.Format == Output.OutputFormat.Json) ctx.Write(plan);
                else SolutionCommands.WritePlan(ctx, ctx.Env.Out, plan, $"Cancelling the edit session of '{name}' would leave");
                return ExitCodes.Ok;
            }

            var yes = parse.GetValue(ctx.YesOption);
            var losses = SolutionCommands.DataLoss(plan);
            if (!yes || losses.Count > 0) SolutionCommands.WritePlan(ctx, ctx.Env.Err, plan, $"Cancelling the edit session of '{name}' would leave");
            var missing = losses.Where(l => !expected.Any(e => Same(e.Table, Text(l, "table")) && Same(e.Column ?? "", Text(l, "column")))).ToList();
            if (missing.Count > 0)
                throw new CliException(ExitCodes.Usage,
                    "This cancel would drop data (listed above). Nothing was changed. Confirm the loss with " +
                    string.Join(" ", missing.Select(l => $"--expect-data-loss {Text(l, "table")}{(Text(l, "column").Length > 0 ? "." + Text(l, "column") : "")}={Text(l, "rows")}")) + ".");
            await ctx.ConfirmDestructiveAsync(
                $"This restores the organization to the bound branch: the components listed above are restored, changed back or deleted{(losses.Count > 0 ? ", and the data listed above is dropped" : "")}. Continue?", yes);

            var body = new Dictionary<string, object?>
            {
                ["expectedDataLoss"] = expected.Select(e => new Dictionary<string, object?> { ["table"] = e.Table, ["column"] = e.Column, ["rows"] = e.Rows }).ToList(),
                ["mainCommit"] = Text(plan, "mainCommit"),
            };
            XrmdResponse response;
            try
            {
                response = await SolutionGitCommands.CallAsync(ctx, HttpMethod.Post, Path(name, "/cancel"), body, ct);
            }
            catch (CliException ex) when (ex.HttpStatus == 409 && FreshPlan(ex) is { } fresh)
            {
                SolutionCommands.WritePlan(ctx, ctx.Env.Err, fresh, "The plan changed; it now would leave");
                throw;
            }
            var result = response.Json ?? throw new CliException(ExitCodes.Unexpected, "The server returned no JSON for the cancel.");
            if (ctx.Format == Output.OutputFormat.Json) ctx.Write(result);
            else
            {
                var applied = result.TryGetProperty("plan", out var p) ? p : plan;
                ctx.Env.Out.WriteLine($"Cancelled the edit session of '{name}': {Count(applied, "restored")} restored, {Count(applied, "changed")} changed back, " +
                                      $"{Count(applied, "deleted")} deleted; the organization holds the version of {Text(applied, "mainCommit")}.");
            }
            return ExitCodes.Ok;
        });
        return command;
    }

    /// <summary>A confirmed data loss of <c>--expect-data-loss</c>.</summary>
    private sealed record Expectation(string Table, string? Column, long Rows);

    /// <summary>Parses <c>table=rows</c> and <c>table.column=rows</c>; exit 2 for anything else.</summary>
    private static List<Expectation> ParseExpectations(IEnumerable<string> values)
    {
        var list = new List<Expectation>();
        foreach (var value in values)
        {
            var eq = value.LastIndexOf('=');
            var target = eq > 0 ? value[..eq].Trim() : "";
            var dot = target.IndexOf('.', StringComparison.Ordinal);
            var (table, column) = dot < 0 ? (target, (string?)null) : (target[..dot], target[(dot + 1)..]);
            if (eq <= 0 || table.Length == 0 || column is { Length: 0 }
                || !long.TryParse(value[(eq + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var rows))
                throw new CliException(ExitCodes.Usage, $"--expect-data-loss '{value}': expected <table>=<rows> or <table>.<column>=<rows>, rows a whole number.");
            list.Add(new Expectation(table, column, rows));
        }
        return list;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static int Count(JsonElement plan, string name) =>
        plan.ValueKind == JsonValueKind.Object && plan.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.GetArrayLength() : 0;

    /// <summary>The fresh plan a 409 of the cancel carries next to its error, or null.</summary>
    private static JsonElement? FreshPlan(CliException ex)
    {
        var body = ex.ResponseBody ?? (ex.InnerException as CliException)?.ResponseBody;
        if (string.IsNullOrEmpty(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("plan", out var plan) && plan.ValueKind == JsonValueKind.Object
                ? plan.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Command Break(CliContext ctx)
    {
        var solution = SolutionArgument();
        var command = new Command("break",
            "Break the lock of an open edit session (System Administrator): the session ends as broken, its queued commits fail, the session branch stays on the host.")
        { solution };
        command.SetAction(async (parse, ct) =>
        {
            var name = parse.GetValue(solution)!;
            var response = await SolutionGitCommands.CallAsync(ctx, HttpMethod.Post, Path(name, "/break"), null, ct);
            var owner = response.Json is { ValueKind: JsonValueKind.Object } body ? Text(body, "previousOwner") : "";
            if (ctx.Format == Output.OutputFormat.Json && response.Json is { } json) ctx.Write(json);
            else ctx.Env.Out.WriteLine($"Broke the edit session of '{name}'{(owner.Length == 0 ? "" : $" (owner {owner})")}.");
            return ExitCodes.Ok;
        });
        return command;
    }

    // ---- wait -----------------------------------------------------------------------------------------------------------------

    private static async Task<int> WaitAsync(CliContext ctx, string solution, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = ctx.Env.Clock.GetUtcNow() + timeout;
        while (true)
        {
            var status = (await SolutionGitCommands.CallAsync(ctx, HttpMethod.Get, Path(solution, "?checks=false"), null, ct)).Json
                         ?? throw new CliException(ExitCodes.Unexpected, "The server returned no JSON for the edit session.");
            var state = Text(status, "state");
            if (state == "finished")
            {
                var url = Text(status, "pullRequest");
                if (ctx.Format == Output.OutputFormat.Json) ctx.Write(status);
                else ctx.Env.Out.WriteLine(url.Length > 0 ? url : "The session finished with no changes: no pull request was opened.");
                return ExitCodes.Ok;
            }
            var conflicts = Strings(status, "conflicts");
            var error = Text(status, "lastError");
            // A finishing session with a failed commit (a refused credential, a foreign push) never drains by itself: it is reported, not waited out.
            var blocked = state == "finishing" && Number(status, "failed") > 0;
            if (state == "broken" || blocked || (state == "active" && (conflicts.Count > 0 || error.Length > 0)))
            {
                if (ctx.Format == Output.OutputFormat.Json) ctx.Write(status);
                else
                {
                    ctx.Env.Out.WriteLine(state == "broken" ? "The session was broken by an administrator."
                        : blocked ? "The finish is blocked by a failed commit: set the credential again or break the session."
                        : "The finish was refused; the session is active again.");
                    if (conflicts.Count > 0)
                        ctx.Env.Out.WriteLine("Conflicts (changed in the session and on the bound branch): " + string.Join(", ", conflicts)
                            + ". Finish again with --with-conflicts to open the pull request anyway.");
                    if (error.Length > 0) ctx.Env.Out.WriteLine("Error: " + error);
                }
                return ExitCodes.Usage;
            }

            if (ctx.Env.Clock.GetUtcNow() >= deadline)
            {
                WriteStatus(ctx, status);
                throw new CliException(ExitCodes.Unreachable,
                    $"The session of '{solution}' is still {(state.Length == 0 ? "not finished" : state)} after {timeout.TotalSeconds.ToString("0.##", CultureInfo.InvariantCulture)} second(s); " +
                    "stopped waiting. It keeps going on the server: read 'xrmd solution session status'.");
            }
            await Task.Delay(TimeSpan.FromSeconds(PollSeconds), ctx.Env.Clock, ct);
        }
    }

    // ---- output ---------------------------------------------------------------------------------------------------------------

    private static string Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : "";

    private static int Number(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;

    private static List<string> Strings(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(i => i.ToString()).ToList()
            : [];

    /// <summary>Json as the server sent it, or one flat row.</summary>
    private static void WriteStatus(CliContext ctx, JsonElement? json)
    {
        var body = json ?? throw new CliException(ExitCodes.Unexpected, "The server returned no JSON for the edit session.");
        if (ctx.Format == Output.OutputFormat.Json) { ctx.Write(body); return; }
        ctx.Write(new List<Dictionary<string, object?>>
        {
            new()
            {
                ["solution"] = Text(body, "solution"),
                ["state"] = Text(body, "state"),
                ["owner"] = Text(body, "owner"),
                ["branch"] = Text(body, "branch"),
                ["startedOn"] = Text(body, "startedOn"),
                ["pending"] = Text(body, "pending"),
                ["held"] = Text(body, "held"),
                ["failed"] = Text(body, "failed"),
                ["lastError"] = Text(body, "lastError"),
                ["conflicts"] = string.Join(", ", Strings(body, "conflicts")),
                ["pullRequest"] = Text(body, "pullRequest"),
                ["checksRequired"] = body.TryGetProperty("checksRequired", out var required) ? (required.ValueKind == JsonValueKind.Null ? "unknown" : required.ToString().ToLowerInvariant()) : "",
            },
        });
    }
}
