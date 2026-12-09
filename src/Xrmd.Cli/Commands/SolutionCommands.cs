using System.CommandLine;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Xrmd.Cli.Apps;
using Xrmd.Cli.Http;
using Xrmd.Cli.Output;
using Xrmd.Core.Errors;
using Xrmd.Schema;
using Xrmd.Schema.Apps;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Cli.Commands;

/// <summary>
/// <c>xrmd solution</c>: solutions through the Web API solution actions (<c>ImportSolution</c>, <c>ImportSolutionAsync</c>,
/// <c>StageAndUpgrade</c>, <c>StageAndUpgradeAsync</c>, <c>ExportSolution</c>, <c>AddSolutionComponent</c>, <c>PublishAllXml</c>) as the
/// signed-in user. <c>import --mode</c> picks the message: <c>update</c> is <c>ImportSolution</c>, <c>upgrade</c> is <c>StageAndUpgrade</c>
/// and <c>stage</c> is <c>ImportSolution</c> with <c>HoldingSolution</c> (plan 2.6, ruling M16). There is no <c>--managed</c> option on
/// <c>export</c>: xrmverse cannot produce managed files, so the parser refuses it (exit 2).
/// The cascade delete, <c>uninstall</c>, <c>promote</c> and <c>layers</c> are the Admin API's (<c>DELETE /admin/solutions/{uniquename}?cascade=true</c>,
/// <c>POST /admin/solutions/{uniquename}/uninstall</c> and <c>/promote</c>, <c>GET /admin/solutions/{uniquename}/layers</c>,
/// <c>GET /admin/layers/{componenttype}/{objectid}</c>).
/// </summary>
public static class SolutionCommands
{
    /// <summary>Seconds between two polls of an asynchronous import.</summary>
    private const int PollSeconds = 2;

    /// <summary>Consecutive failed reads of the system job (unreachable, 5xx, 404) tolerated while polling.</summary>
    internal const int MaxConsecutivePollFailures = 5;

    /// <summary>Default of <c>--timeout</c> (minutes) for <c>solution import --async</c>.</summary>
    private const int DefaultTimeoutMinutes = 60;

    // asyncoperation outcome (Dataverse): statecode 3 = Completed; statuscode 30 = Succeeded, 31 = Failed, 32 = Canceled.
    private const int Completed = 3;
    private const int Succeeded = 30;
    private const int Failed = 31;
    private const int Canceled = 32;

    /// <summary>The component type names <c>add-component --type</c> accepts, with their <c>componenttype</c> values.</summary>
    public static readonly (string Name, int Value)[] ComponentTypes =
    [
        ("entity", 1), ("attribute", 2), ("relationship", 3), ("optionset", 9), ("entityrelationship", 10), ("role", 20), ("roleprivilege", 21),
        ("savedquery", 26), ("workflow", 29), ("systemform", 60), ("webresource", 61), ("sitemap", 62), ("fieldsecurityprofile", 70), ("appmodule", 80),
        ("plugintype", 90), ("pluginassembly", 91), ("sdkmessageprocessingstep", 92), ("sdkmessageprocessingstepimage", 93),
        ("customapi", 9990), ("environmentvariabledefinition", 380), ("customcontrol", 66), ("savedqueryvisualization", 59),
    ];

    public static Command Build(CliContext ctx) => new("solution", "Create, import (update, upgrade or stage), export, list, uninstall, promote and delete solutions, list component layers, unpack or pack solution source folders, and compare or sync a source folder with the organization.")
    {
        Create(ctx),
        Import(ctx),
        Export(ctx),
        List(ctx),
        AddComponent(ctx),
        Publish(ctx),
        Delete(ctx),
        Uninstall(ctx),
        Promote(ctx),
        Layers(ctx),
        Unpack(ctx),
        Pack(ctx),
        BuildApp(ctx),
        SolutionDescribe.Build(ctx),
        SolutionScan.Build(ctx),
        Diff(ctx),
        Sync(ctx),
        SolutionGitCommands.Build(ctx),
        SolutionSessionCommands.Build(ctx),
    };

    private static string SolutionPath(string uniqueName) => $"solutions?$select=solutionid,uniquename&$filter=uniquename eq {UserRoleLookup.Literal(uniqueName)}";

    private static string? Str(JsonElement row, string name) => UserRoleLookup.Str(row, name);

    private static async Task<Guid> SolutionIdAsync(XrmdClient client, string uniqueName, CancellationToken ct)
    {
        var rows = await client.GetAllPagesAsync(SolutionPath(uniqueName), ct);
        return rows.Count > 0 && Guid.TryParse(Str(rows[0], "solutionid"), out var id)
            ? id
            : throw new CliException(ExitCodes.NotFound, $"Solution '{uniqueName}' not found.");
    }

    // ---- create -------------------------------------------------------------------------------------------------------

    private static Command Create(CliContext ctx)
    {
        var name = new Argument<string>("uniquename") { Description = "Unique name of the new solution." };
        var publisher = new Option<string>("--publisher") { Description = "Unique name of the publisher.", Required = true };
        var displayName = new Option<string?>("--display-name") { Description = "Display name; default: the unique name." };
        var version = new Option<string>("--version") { Description = "Solution version.", DefaultValueFactory = _ => "1.0.0.0" };
        var command = new Command("create", "Create an unmanaged solution.") { name, publisher, displayName, version };
        command.SetAction(async (parse, ct) =>
        {
            var uniqueName = parse.GetValue(name)!;
            var publisherName = parse.GetValue(publisher)!;
            var client = ctx.CreateClient();
            var publishers = await client.GetAllPagesAsync(
                $"publishers?$select=publisherid&$filter=uniquename eq {UserRoleLookup.Literal(publisherName)}", ct);
            if (publishers.Count == 0 || Str(publishers[0], "publisherid") is not { } publisherId)
                throw new CliException(ExitCodes.NotFound, $"Publisher '{publisherName}' not found.");
            var versionText = parse.GetValue(version)!;
            var response = await client.SendJsonAsync(HttpMethod.Post, "solutions", new Dictionary<string, object?>
            {
                ["uniquename"] = uniqueName,
                ["friendlyname"] = parse.GetValue(displayName) ?? uniqueName,
                ["version"] = versionText,
                ["publisherid@odata.bind"] = $"/publishers({publisherId})",
            }, cancellationToken: ct);
            ctx.WriteResult(new { uniquename = uniqueName, solutionId = response.EntityId, publisher = publisherName, version = versionText },
                $"Created solution '{uniqueName}' (publisher '{publisherName}', version {versionText}).");
            return ExitCodes.Ok;
        });
        return command;
    }

    // ---- import -------------------------------------------------------------------------------------------------------

    private static Command Import(CliContext ctx)
    {
        var file = new Argument<FileInfo>("zip") { Description = "The solution zip file." };
        var mode = new Option<string>("--mode")
        {
            Description = "update (default): import over the installed version; upgrade: import and apply it at once (StageAndUpgrade; refused when it would drop data); "
                          + "stage: import as the holding solution {name}_Upgrade, to apply later with 'solution promote'.",
            DefaultValueFactory = _ => "update",
        };
        mode.AcceptOnlyFromAmong("update", "upgrade", "stage");
        var async = new Option<bool>("--async") { Description = "Queue the import as a system job and wait for it (polls every 2 s, progress on stderr)." };
        var timeout = new Option<int>("--timeout")
        {
            Description = $"With --async: minutes to wait for the system job before giving up (exit 6; the import keeps running). Default {DefaultTimeoutMinutes}.",
            DefaultValueFactory = _ => DefaultTimeoutMinutes,
        };
        var overwrite = new Option<bool>("--overwrite") { Description = "Overwrite unmanaged customizations." };
        var command = new Command("import", "Import a solution zip: update, upgrade or stage.") { file, mode, async, timeout, overwrite };
        command.SetAction(async (parse, ct) =>
        {
            var info = parse.GetValue(file)!;
            var isAsync = parse.GetValue(async);
            var minutes = parse.GetValue(timeout);
            if (minutes <= 0) throw new CliException(ExitCodes.Usage, "--timeout must be a positive number of minutes.");
            if (!isAsync && parse.GetResult(timeout) is { Implicit: false }) throw new CliException(ExitCodes.Usage, "--timeout applies only with --async.");
            if (!info.Exists) throw new CliException(ExitCodes.Usage, $"File '{info.FullName}' not found.");
            var body = ImportBody(await File.ReadAllBytesAsync(info.FullName, ct), parse.GetValue(overwrite));
            var importMode = parse.GetValue(mode)!;
            if (importMode == "stage") body["HoldingSolution"] = true;
            var messageName = (importMode == "upgrade" ? "StageAndUpgrade" : "ImportSolution") + (isAsync ? "Async" : "");
            var done = importMode switch
            {
                "upgrade" => "Imported and upgraded the solution",
                "stage" => StagedMessage(UniqueNameOf(info.FullName)),
                _ => "Imported the solution",
            };
            var client = ctx.CreateClient();
            if (isAsync) await ImportAsyncAsync(ctx, client, messageName, done, body, TimeSpan.FromMinutes(minutes), ct);
            else await ImportSyncAsync(ctx, client, messageName, done, body, ct);
            return ExitCodes.Ok;
        });
        return command;
    }

    /// <summary>The outcome line of <c>import --mode stage</c>, naming the holding solution and the promote command.</summary>
    /// <param name="uniqueName">The solution's unique name from its <c>solution.xml</c>; null when the file does not say.</param>
    internal static string StagedMessage(string? uniqueName) => uniqueName is null
        ? "Staged the solution as its holding solution (its unique name with the suffix _Upgrade); apply it with 'xrmd solution promote <uniquename>'"
        : $"Staged the solution as its holding solution {uniqueName}_Upgrade; apply it with 'xrmd solution promote {uniqueName}'";

    /// <summary>
    /// The unique name in <c>solution.xml</c> of the solution zip <paramref name="path"/>
    /// (<c>ImportExportXml/SolutionManifest/UniqueName</c>); null when the file is not such a zip (the server judges the file).
    /// </summary>
    internal static string? UniqueNameOf(string path)
    {
        try
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(path);
            var entry = zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, "solution.xml", StringComparison.OrdinalIgnoreCase));
            if (entry is null) return null;
            using var stream = entry.Open();
            var name = (string?)XDocument.Load(stream).Root?.Element("SolutionManifest")?.Element("UniqueName");
            return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Xml.XmlException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The <c>ImportSolution</c> body of <c>solution import</c> and <c>solution build --import</c> for a solution zip.</summary>
    private static Dictionary<string, object?> ImportBody(byte[] zip, bool overwriteUnmanaged) => new()
    {
        ["CustomizationFile"] = Convert.ToBase64String(zip),
        ["OverwriteUnmanagedCustomizations"] = overwriteUnmanaged,
        ["PublishWorkflows"] = false,
    };

    private static async Task ImportSyncAsync(CliContext ctx, XrmdClient client, string messageName, string done, Dictionary<string, object?> body,
        CancellationToken ct)
    {
        var jobId = await ImportSyncCoreAsync(ctx, client, messageName, body, ct);
        ctx.WriteResult(new { importJobId = jobId, status = "completed" }, $"{done} (import job {jobId}).");
    }

    /// <summary>Sends the import and waits for it (the job log goes to stderr when it fails); returns the import job id. Reports nothing on success.</summary>
    private static async Task<Guid> ImportSyncCoreAsync(CliContext ctx, XrmdClient client, string messageName, Dictionary<string, object?> body,
        CancellationToken ct)
    {
        var jobId = Guid.NewGuid();
        body["ImportJobId"] = jobId;
        try
        {
            await client.SendJsonAsync(HttpMethod.Post, messageName, body, cancellationToken: ct);
        }
        catch (CliException ex) when (ex.ExitCode is ExitCodes.Unexpected or ExitCodes.NotFound or ExitCodes.Rejected)
        {
            // A failed import leaves its log in the importjob: show it, and exit 5 whatever the status of the refusal was.
            if (await PrintImportLogAsync(ctx, client, jobId, ct)) throw new CliException(ExitCodes.Rejected, $"Solution import failed: {ex.Message}", ex);
            throw;
        }
        return jobId;
    }

    /// <summary>
    /// Queues the import and polls its system job on the injected clock until it completes or <paramref name="timeout"/>
    /// passes. A failed read of the system job (unreachable, 5xx, 404) is retried up to
    /// <see cref="MaxConsecutivePollFailures"/> times in a row; 401/403 and any other error end the command at once. The
    /// import progress is a courtesy: its read failing (except 401/403) only drops the percentage. On timeout the command
    /// exits 6 without claiming anything about the import, which keeps running on the server.
    /// </summary>
    private static async Task ImportAsyncAsync(CliContext ctx, XrmdClient client, string messageName, string done, Dictionary<string, object?> body,
        TimeSpan timeout, CancellationToken ct)
    {
        var started = await client.SendJsonAsync(HttpMethod.Post, messageName, body, cancellationToken: ct);
        var json = started.Json ?? throw new CliException(ExitCodes.Unexpected, $"The server returned no JSON for {messageName}.");
        var operationId = Guid.Parse(Str(json, "AsyncOperationId") ?? throw new CliException(ExitCodes.Unexpected, $"{messageName} returned no AsyncOperationId."));
        var jobKey = Str(json, "ImportJobKey");
        await ctx.Env.Err.WriteLineAsync($"Queued import (system job {operationId}).");

        var deadline = ctx.Env.Clock.GetUtcNow() + timeout;
        var failures = 0;
        string? last = null;
        while (true)
        {
            JsonElement? read = null;
            try
            {
                read = await client.GetJsonAsync($"asyncoperations({operationId})?$select=statecode,statuscode,message", ct);
                failures = 0;
            }
            catch (CliException ex) when (IsTransient(ex) && !ct.IsCancellationRequested)
            {
                if (++failures >= MaxConsecutivePollFailures)
                    throw new CliException(ex.ExitCode,
                        $"Reading system job {operationId} failed {failures} times in a row ({ex.Message}). The import may still be running; check asyncoperation {operationId}.",
                        ex) { HttpStatus = ex.HttpStatus };
                await ctx.Env.Err.WriteLineAsync($"(could not read the system job: {ex.Message}; retrying)");
            }

            if (read is { } operation)
            {
                var state = operation.GetProperty("statecode").GetInt32();
                var status = operation.GetProperty("statuscode").GetInt32();
                var progress = jobKey is not null && Guid.TryParse(jobKey, out var key) ? await ProgressAsync(client, key, ct) : null;
                var line = $"{StatusText(state, status)}{(progress is { } p ? $", import progress {p.ToString("0.##", CultureInfo.InvariantCulture)}%" : "")}";
                if (line != last)
                {
                    await ctx.Env.Err.WriteLineAsync(line);
                    last = line;
                }
                if (state == Completed)
                {
                    if (status == Succeeded)
                    {
                        ctx.WriteResult(new { importJobId = jobKey, asyncOperationId = operationId, status = "completed" },
                            $"{done} (import job {jobKey}).");
                        return;
                    }
                    var message = Str(operation, "message") ?? StatusText(state, status);
                    if (jobKey is not null && Guid.TryParse(jobKey, out var failedKey)) await PrintImportLogAsync(ctx, client, failedKey, ct);
                    throw new CliException(ExitCodes.Rejected, $"Solution import {(status == Canceled ? "was canceled" : "failed")}: {message}");
                }
            }

            if (ctx.Env.Clock.GetUtcNow() >= deadline)
                throw new CliException(ExitCodes.Unreachable,
                    $"Import still running after {timeout.TotalMinutes:0.##} minute(s); stopped waiting. Check asyncoperation {operationId}" +
                    $"{(jobKey is null ? "" : $" (import job {jobKey})")} for its outcome.");
            await Task.Delay(TimeSpan.FromSeconds(PollSeconds), ctx.Env.Clock, ct);
        }
    }

    /// <summary>A failed read worth retrying while polling: unreachable server, a 5xx or a 404 (never 401/403 or another 4xx).</summary>
    private static bool IsTransient(CliException ex) =>
        ex.ExitCode == ExitCodes.Unreachable || ex.HttpStatus is >= 500 or 404;

    private static string StatusText(int state, int status) => (state, status) switch
    {
        (0, _) => "Waiting",
        (1, _) => "Waiting",
        (2, _) => "In progress",
        (3, Succeeded) => "Succeeded",
        (3, Failed) => "Failed",
        (3, Canceled) => "Canceled",
        _ => $"State {state}, status {status}",
    };

    private static async Task<double?> ProgressAsync(XrmdClient client, Guid importJobId, CancellationToken ct)
    {
        try
        {
            var job = await client.GetJsonAsync($"importjobs({importJobId})?$select=progress", ct);
            return job.TryGetProperty("progress", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : null;
        }
        catch (CliException ex) when (ex.ExitCode != ExitCodes.Auth && !ct.IsCancellationRequested)
        {
            return null; // 404: the job has not started yet; anything else but 401/403: the percentage is a courtesy
        }
    }

    /// <summary>Writes the failing entries of an import job's log to stderr; false when the import job does not exist.</summary>
    private static async Task<bool> PrintImportLogAsync(CliContext ctx, XrmdClient client, Guid importJobId, CancellationToken ct)
    {
        JsonElement job;
        try
        {
            job = await client.GetJsonAsync($"importjobs({importJobId})?$select=data,progress", ct);
        }
        catch (CliException ex)
        {
            // The log is a courtesy: whatever went wrong fetching it must not replace the import's own error.
            await ctx.Env.Err.WriteLineAsync($"(import log not available: {ex.Message})");
            return false;
        }
        await ctx.Env.Err.WriteLineAsync($"Import job {importJobId} log:");
        await ctx.Env.Err.WriteLineAsync(Str(job, "data") is { Length: > 0 } data ? SummarizeLog(data) : "  (the import job has no log)");
        return true;
    }

    /// <summary>The failures (and the number of warnings) of an import log, one line per failing component; the raw text if it is not XML.</summary>
    internal static string SummarizeLog(string logXml)
    {
        XElement root;
        try
        {
            root = XElement.Parse(logXml);
        }
        catch (System.Xml.XmlException)
        {
            return logXml;
        }
        var lines = new List<string>();
        foreach (var result in root.Descendants("result"))
        {
            var kind = (string?)result.Attribute("result");
            if (kind != "failure") continue;
            var owner = result.Parent;
            var component = owner is null || owner.Name == "solutionManifest" && owner.Parent?.Name == "solutionManifests"
                ? "solution"
                : $"{owner.Name.LocalName} {(string?)owner.Attribute("LocalizedName") ?? (string?)owner.Attribute("id")}";
            var code = (string?)result.Attribute("errorcode");
            lines.Add($"  failure: {component}: {(string?)result.Attribute("errortext")}{(code is { Length: > 1 } && code != "0" ? $" ({code})" : "")}");
        }
        var warnings = root.Descendants("result").Count(r => (string?)r.Attribute("result") == "warning");
        if (warnings > 0) lines.Add($"  ({warnings} warning(s) in the log)");
        return lines.Count > 0 ? string.Join(Environment.NewLine, lines) : "  (the log lists no failure)";
    }

    // ---- unpack / pack (offline) ----------------------------------------------------------------------------------------

    private static Command Unpack(CliContext ctx)
    {
        var file = new Argument<FileInfo>("file") { Description = "The unmanaged solution zip to split into source files." };
        var folder = new Option<DirectoryInfo>("--folder") { Description = "Folder to write the source files to (created if missing; an earlier unpack there is brought up to date).", Required = true };
        var command = new Command("unpack",
            "Split an unmanaged solution zip into a folder of source files. Only the layout's component folders (Other/, Entities/, "
            + "WebResources/ …) are written and cleaned up; anything else in the folder, such as a README or .git/, is left alone.") { file, folder };
        command.SetAction(async (parse, ct) =>
        {
            var zip = parse.GetValue(file)!;
            var dir = parse.GetValue(folder)!.FullName;
            var wanted = await LocalSource(zip.FullName, async () => SolutionUnpacker.Unpack(await File.ReadAllBytesAsync(zip.FullName, ct)));
            var uniqueName = SolutionName(wanted);
            var plan = await LocalSource(dir, () =>
            {
                RefuseUnrelatedFolder(dir, uniqueName);
                var p = SourceFolder.Plan(dir, wanted);
                SourceFolder.Apply(dir, p, wanted);
                return Task.FromResult(p);
            });
            ctx.WriteResult(new { solution = uniqueName, folder = dir, written = plan.Write, removed = plan.Remove },
                $"Unpacked '{uniqueName}' into {dir}: {plan.Write.Count} written, {plan.Remove.Count} removed.");
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command Pack(CliContext ctx)
    {
        var folder = new Argument<DirectoryInfo>("folder") { Description = "Folder with the source files (or a .cdsproj folder holding src/)." };
        var output = new Option<FileInfo>("--out") { Description = "Zip file to write (replaced when it exists).", Required = true };
        var command = new Command("pack",
            "Build an unmanaged solution zip from a folder of source files. Only the layout's component folders are read; "
            + "a file inside them that has no place in a solution is refused.") { folder, output };
        command.SetAction(async (parse, ct) =>
        {
            var dir = parse.GetValue(folder)!.FullName;
            var target = parse.GetValue(output)!;
            var bytes = await LocalSource(dir, () => Task.FromResult(SolutionPacker.Pack(SourceFolder.Read(dir))));
            await LocalSource(target.FullName, async () => { await File.WriteAllBytesAsync(target.FullName, bytes, ct); return 0; });
            ctx.WriteResult(new { folder = dir, file = target.FullName, bytes = bytes.LongLength },
                $"Packed {dir} into {target.FullName} ({bytes.Length} bytes).");
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command BuildApp(CliContext ctx)
    {
        var file = new Argument<FileInfo>("file") { Description = "The app definition (app.yaml)." };
        var check = new Option<bool>("--check") { Description = "Only read and validate the definition (against the organization with --profile); write nothing (not combined with --folder, --out or --diff)." };
        var diff = new Option<bool>("--diff")
        {
            Description = "Show what importing the built solution would do to the organization's solution of the same name: + added, ~ changed, "
                          + "- not defined (only in the organization; an import never deletes it), ! drift (changed in the organization since the last import recorded in app.lock, next to the definition; an import would overwrite it). Needs an explicit --profile; exit 9 when there are differences. "
                          + "Components are compared as app.lock records them (the ids of a form's tabs, sections and cells and the order of a view's elements are no difference); those that are equal are not listed.",
        };
        var import = new Option<bool>("--import")
        {
            Description = "Build and import in one step: import the built solution into the organization (as `solution import`, synchronously), publish all customizations, then write app.lock next to the definition. "
                          + "Needs an explicit --profile; not combined with --check or --diff. Refused with exit 9, importing nothing, when a component the build would change was changed in the organization since the last import (see --diff, status !).",
        };
        var overwrite = new Option<bool>("--overwrite") { Description = "With --import: import over components changed in the organization since the last import (drift)." };
        var folder = new Option<DirectoryInfo?>("--folder") { Description = "Folder to write the solution source files to (same rules as `solution unpack`)." };
        var output = new Option<FileInfo?>("--out") { Description = "Solution zip to write (replaced when it exists)." };
        var verifyFolder = new Option<DirectoryInfo?>("--verify-folder")
        {
            Description = "Offline check of a Git-connected solution (X.17c): build the definition and compare its components (by digest, as --diff does) with this solution source folder "
                          + "(or a .cdsproj folder holding src/). Exit 0 when they are equal, 9 listing the components that differ; nothing is written and no server is called. "
                          + "Not combined with --check, --diff, --import, --folder or --out; the definition must not need the organization.",
        };
        var command = new Command("build",
            "Build the unmanaged solution of an app definition (tables, forms, views, roles and the model-driven app). Offline, unless --profile <org> is given (--url alone stays offline, it needs a profile to read the organization): "
            + "then the definition is checked against the organization (tables, columns, relationships and roles it names that it does not define) and built with the organization's metadata; "
            + "the organization is only read. Without --check or --diff, --folder and/or --out is required. "
            + "Exit code 2 for an invalid or unresolved definition (or an app.lock of another organization), 3 for --diff or --import without --profile, 5 for a component the layout cannot carry, 9 for --diff with differences or an --import refused because of drift.")
        { file, check, diff, import, overwrite, folder, output, verifyFolder };
        command.SetAction(async (parse, ct) =>
        {
            var source = parse.GetValue(file)!;
            if (parse.GetValue(verifyFolder) is { } verifyDir)
            {
                if (parse.GetValue(check) || parse.GetValue(diff) || parse.GetValue(import) || parse.GetValue(overwrite) || parse.GetValue(folder) is not null || parse.GetValue(output) is not null)
                    throw new CliException(ExitCodes.Usage, "--verify-folder only reads and compares: it cannot be combined with --check, --diff, --import, --overwrite, --folder or --out.");
                return await VerifyFolderAsync(ctx, source, verifyDir, ct);
            }
            var importing = parse.GetValue(import);
            var overwriting = parse.GetValue(overwrite);
            var dir = parse.GetValue(folder)?.FullName;
            var target = parse.GetValue(output);
            var checkOnly = parse.GetValue(check);
            var showDiff = parse.GetValue(diff);
            if (checkOnly && showDiff)
                throw new CliException(ExitCodes.Usage, "--check and --diff cannot be combined: --check validates, --diff compares with the organization.");
            if (importing && (checkOnly || showDiff))
                throw new CliException(ExitCodes.Usage, "--import cannot be combined with --check or --diff: --import changes the organization, --check and --diff only read it.");
            if (overwriting && !importing)
                throw new CliException(ExitCodes.Usage, "--overwrite applies only with --import.");
            if (checkOnly && (dir is not null || target is not null))
                throw new CliException(ExitCodes.Usage, "--check only validates and writes nothing: it cannot be combined with --folder or --out.");
            if (!checkOnly && !showDiff && !importing && dir is null && target is null)
                throw new CliException(ExitCodes.Usage, "There is nothing to write: give --folder and/or --out, or --check to only validate, or --diff to compare.");
            // --diff compares with an organization and names it: without an explicit --profile it is exit 3 (never the current profile
            // implicitly, as with --check and the build), before the file is read.
            if (showDiff && ctx.ProfileName is null)
                throw new CliException(ExitCodes.Auth, "--diff compares with an organization: give --profile <org> (the current profile is not used implicitly).");
            if (importing && ctx.ProfileName is null)
                throw new CliException(ExitCodes.Auth, "--import changes an organization: give --profile <org> (the current profile is not used implicitly).");
            string? host = null;
            if (showDiff || importing) host = HostOf(ctx.RequireProfile().Profile.Url);
            var online = showDiff || importing || ctx.ProfileName is not null;
            var yaml = await LocalSource(source.FullName, async () => await File.ReadAllTextAsync(source.FullName, ct));

            ResolvedApp resolved;
            OrgSnapshot? organization = null;
            XrmdClient? client = null;
            var organizationId = Guid.Empty;
            try
            {
                var definition = AppYaml.Read(yaml);
                if (online)
                {
                    client = ctx.CreateClient();
                    // The organization's identity, which app.lock records: --diff and --import refuse the lock of another one.
                    if (showDiff || importing) organizationId = await OrganizationIdAsync(client, ct);
                    organization = await OrgSnapshotLoader.LoadAsync(client, definition, ct);
                    resolved = AppResolver.Resolve(definition, organization);
                }
                else
                    resolved = AppResolver.Offline(definition);
            }
            catch (AppDefinitionException ex)
            {
                if (ctx.Format == OutputFormat.Json)
                {
                    ctx.Write(new { errors = new[] { new { line = ex.Line, column = ex.Column, message = ex.Detail } } });
                    return ExitCodes.Usage;
                }
                throw new CliException(ExitCodes.Usage, $"{source.FullName} line {ex.Line}, column {ex.Column}: {ex.Detail}", ex);
            }
            var definitionOk = resolved.Definition;

            long? bytes = null;
            SourceDiff? differences = null;
            Guid? importedJob = null;
            string? importedLock = null;
            if (!checkOnly)
            {
                var uniqueName = definitionOk.Solution.Name;
                var zip = await LocalSource(source.FullName, () => Task.FromResult(AppSolutionBuilder.Zip(resolved)));
                var wanted = await LocalSource(source.FullName, () => Task.FromResult(SolutionUnpacker.Unpack(zip)));
                // What an import would change: the built files against the organization's export of the solution (none yet: everything is new).
                // The export has what the writers emit; AppExportNormalizer removes what cannot be known offline and what the database orders
                // (privileges of a role, the missing dependencies, the parts of an existing table the build does not write; see its remarks).
                if (showDiff || importing)
                {
                    var orgSide = AppExportNormalizer.Export(organization!.Solution?.Export ?? new SourceFiles(), wanted, resolved);
                    var builtSide = AppExportNormalizer.Built(wanted);
                    var lockFile = ReadLock(source, uniqueName, host!, organizationId);
                    List<(string Key, string? Path)> drifted = lockFile is null ? [] : Drifted(orgSide, builtSide, lockFile);
                    if (showDiff) differences = BuildDiff(orgSide, builtSide, drifted);
                    if (importing)
                    {
                        if (drifted.Count > 0 && !overwriting)
                            throw new CliException(ExitCodes.Differences,
                                $"Nothing imported: {drifted.Count} component(s) changed in the organization since the last import and the build would overwrite them:\n"
                                + string.Join("\n", drifted.Select(d => $"  ! {d.Key.Replace(':', ' ')}")) + "\nRun `solution build --diff` to see them; --overwrite imports anyway.");
                        if (lockFile is null)
                            await ctx.Env.Err.WriteLineAsync($"No app.lock next to {source.Name}: first import, there is no baseline to check changes made in the organization against; writing one after the import.");
                        var jobId = await ImportSyncCoreAsync(ctx, client!, "ImportSolution", ImportBody(zip, false), ct);
                        var lockPath = Path.Combine(source.DirectoryName ?? ".", AppLockFile);
                        var written = new AppLock(uniqueName, host!, organizationId, ImportedLock(orgSide, builtSide, lockFile)).Write();
                        await LocalSource(lockPath, async () => { await WriteAtomicAsync(lockPath, new UTF8Encoding(false).GetBytes(written), ct); return 0; });
                        // The import is done: the lock records it before the publish, so a failed publish does not lose the baseline.
                        await client!.SendJsonAsync(HttpMethod.Post, "PublishAllXml", cancellationToken: ct);
                        importedJob = jobId;
                        importedLock = lockPath;
                    }
                }
                if (dir is not null)
                {
                    await LocalSource(dir, () =>
                    {
                        RefuseUnrelatedFolder(dir, uniqueName);
                        SourceFolder.Apply(dir, SourceFolder.Plan(dir, wanted), wanted);
                        return Task.FromResult(0);
                    });
                }
                if (target is not null)
                {
                    await LocalSource(target.FullName, async () => { await File.WriteAllBytesAsync(target.FullName, zip, ct); return 0; });
                    bytes = zip.LongLength;
                }
            }

            if (differences is not null)
            {
                var items = differences.Items.Select(i => new { status = DiffStatus(i.Status), type = i.Type, name = i.Name, path = i.Path }).ToList();
                if (ctx.Format == OutputFormat.Json) ctx.Write(items);
                else WriteBuildDiff(ctx.Env.Out, items.Select(i => (i.status, i.type, i.name, i.path)).ToList(), definitionOk.Solution.Name);
                return differences.Any ? ExitCodes.Differences : ExitCodes.Ok;
            }

            // Counted from the definition: forms = main + quick create forms; views = the user views + the three generated per table the definition creates.
            var created = definitionOk.Schema.Tables.Count(t => !resolved.ExistingTables.ContainsKey(t.Name));
            var components = new
            {
                tables = definitionOk.Schema.Tables.Count,
                forms = definitionOk.Ui.Values.Sum(u => (u.Main is null ? 0 : 1) + (u.QuickCreate is null ? 0 : 1)),
                views = definitionOk.Ui.Values.Sum(u => u.Views.Count) + 3 * created,
                roles = definitionOk.Roles.Count,
                apps = 1,
            };
            if (importedJob is not null)
            {
                ctx.WriteResult(new { file = source.FullName, solution = definitionOk.Solution.Name, version = definitionOk.Solution.Version, imported = true, importJobId = importedJob, published = true, @lock = importedLock, components },
                    $"Built, imported and published '{definitionOk.Solution.Name}' {definitionOk.Solution.Version} (import job {importedJob}); wrote {importedLock}.");
                return ExitCodes.Ok;
            }
            var against = organization is null ? "" : $" against the organization ({resolved.ExistingTables.Count} existing tables)";
            var message = checkOnly
                ? $"'{definitionOk.Solution.Name}' {definitionOk.Solution.Version} is valid{against}: {components.tables} tables, {components.forms} forms, {components.views} views, {components.roles} roles, {components.apps} app."
                : $"Built '{definitionOk.Solution.Name}' {definitionOk.Solution.Version}{(dir is null ? "" : $" into {dir}")}{(target is null ? "" : $" and {target.FullName} ({bytes} bytes)")}: "
                  + $"{components.tables} tables, {components.forms} forms, {components.views} views, {components.roles} roles, {components.apps} app.";
            ctx.WriteResult(new
            {
                file = source.FullName,
                solution = definitionOk.Solution.Name,
                version = definitionOk.Solution.Version,
                folder = dir,
                zip = target?.FullName,
                bytes,
                components,
            }, message);
            return ExitCodes.Ok;
        });
        return command;
    }

    internal const string AppLockFile = "app.lock";
    private const string DriftStatus = "drift";

    /// <summary>The organization's host of a profile URL, lower case: what <c>app.lock</c> records as its organization.</summary>
    internal static string HostOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? (uri.IsDefaultPort ? uri.IdnHost : $"{uri.IdnHost}:{uri.Port}").ToLowerInvariant()
            : url.ToLowerInvariant();

    /// <summary><c>solution build --verify-folder</c>: rule R6 offline (<see cref="AppFolderVerifier"/>), exit 9 with the components that differ.</summary>
    private static async Task<int> VerifyFolderAsync(CliContext ctx, FileInfo source, DirectoryInfo dir, CancellationToken ct)
    {
        var yaml = await LocalSource(source.FullName, async () => await File.ReadAllTextAsync(source.FullName, ct));
        IReadOnlyList<string> differences;
        string solution;
        try
        {
            var definition = AppYaml.Read(yaml);
            solution = definition.Solution.Name;
            var files = await LocalSource(dir.FullName, () => Task.FromResult(SourceFolder.Read(dir.FullName)));
            differences = AppFolderVerifier.Verify(definition, files, ReadLockOffline(source, definition.Solution.Name));
        }
        catch (AppDefinitionException ex)
        {
            if (ctx.Format == OutputFormat.Json)
            {
                ctx.Write(new { errors = new[] { new { line = ex.Line, column = ex.Column, message = ex.Detail } } });
                return ExitCodes.Usage;
            }
            throw new CliException(ExitCodes.Usage, $"{source.FullName} line {ex.Line}, column {ex.Column}: {ex.Detail}", ex);
        }
        if (ctx.Format == OutputFormat.Json) ctx.Write(differences);
        else if (differences.Count == 0) ctx.Env.Out.WriteLine($"The folder {dir.FullName} matches the build of '{solution}' ({source.Name}).");
        else
        {
            foreach (var line in differences) ctx.Env.Out.WriteLine(line);
            ctx.Env.Out.WriteLine();
            ctx.Env.Out.WriteLine($"{differences.Count} component(s) of the folder differ from the build of '{solution}' ({source.Name}).");
        }
        return differences.Count == 0 ? ExitCodes.Ok : ExitCodes.Differences;
    }

    /// <summary>
    /// <c>app.lock</c> next to the definition for the offline verify (it names what the server excused and the organization facts it resolved
    /// against), or null when there is none. One that cannot be read or is for another solution is exit 2; the organization is not asked.
    /// </summary>
    private static AppLock? ReadLockOffline(FileInfo definition, string uniqueName)
    {
        var path = Path.Combine(definition.DirectoryName ?? ".", AppLockFile);
        if (!File.Exists(path)) return null;
        AppLock lockFile;
        try { lockFile = AppLock.Read(File.ReadAllText(path)); }
        catch (AppDefinitionException ex) { throw new CliException(ExitCodes.Usage, $"{path} line {ex.Line}, column {ex.Column}: {ex.Detail}", ex); }
        catch (IOException ex) { throw new CliException(ExitCodes.Usage, $"Cannot read '{path}': {ex.Message}", ex); }
        if (!string.Equals(lockFile.Solution, uniqueName, StringComparison.OrdinalIgnoreCase))
            throw new CliException(ExitCodes.Usage, $"app.lock is for the solution '{lockFile.Solution}', not '{uniqueName}'.");
        return lockFile;
    }

    /// <summary>The id of the organization the client talks to (<c>WhoAmI</c>'s <c>OrganizationId</c>): the identity <c>app.lock</c> records.</summary>
    internal static async Task<Guid> OrganizationIdAsync(XrmdClient client, CancellationToken ct)
    {
        var who = await client.GetJsonAsync("WhoAmI", ct);
        return Str(who, "OrganizationId") is { } text && Guid.TryParse(text, out var id) && id != Guid.Empty
            ? id
            : throw new CliException(ExitCodes.Unexpected, "WhoAmI returned no OrganizationId: the organization the app.lock records cannot be told.");
    }

    /// <summary>
    /// <c>app.lock</c> next to the definition, or null when there is none. A lock that cannot be read, or that is for another solution or
    /// organization (another <c>organizationId</c>; the host only names it), is exit 2: drift against the wrong baseline would be a wrong answer.
    /// </summary>
    internal static AppLock? ReadLock(FileInfo definition, string uniqueName, string host, Guid organizationId)
    {
        var path = Path.Combine(definition.DirectoryName ?? ".", AppLockFile);
        if (!File.Exists(path)) return null;
        AppLock lockFile;
        try { lockFile = AppLock.Read(File.ReadAllText(path)); }
        catch (AppDefinitionException ex) { throw new CliException(ExitCodes.Usage, $"{path} line {ex.Line}, column {ex.Column}: {ex.Detail}", ex); }
        catch (IOException ex) { throw new CliException(ExitCodes.Usage, $"Cannot read '{path}': {ex.Message}", ex); }
        if (lockFile.OrganizationId != organizationId)
            throw new CliException(ExitCodes.Usage, $"app.lock is for {lockFile.Organization} (organization {lockFile.OrganizationId}), not {host} (organization {organizationId}): "
                + "it records another organization's import. Delete it to start from this organization.");
        if (!string.Equals(lockFile.Solution, uniqueName, StringComparison.OrdinalIgnoreCase))
            throw new CliException(ExitCodes.Usage, $"app.lock is for the solution '{lockFile.Solution}', not '{uniqueName}'. Delete it to start over.");
        return lockFile;
    }

    /// <summary>
    /// The components the build would change (its digest differs from the organization's, or the organization has none) whose organization
    /// digest is not the lock's: changed (or deleted) in the organization since the last import. A component the lock does not know is not drifted.
    /// </summary>
    private static List<(string Key, string? Path)> Drifted(SourceFiles organization, SourceFiles built, AppLock lockFile)
    {
        var o = AppComponents.Digests(organization);
        var b = AppComponents.Digests(built);
        var paths = AppComponents.Paths(built);
        return b.Where(c => !o.TryGetValue(c.Key, out var digest) || digest != c.Value)
            .Where(c => lockFile.Components.TryGetValue(c.Key, out var recorded) && (!o.TryGetValue(c.Key, out var current) || current != recorded))
            .Select(c => (c.Key, paths.GetValueOrDefault(c.Key)))
            .ToList();
    }

    /// <summary>
    /// What <c>build --diff</c> lists, decided from the component digests (<see cref="AppComponents"/>) of both normalized sides, so what the
    /// digests ignore (the ids of a form's tabs, sections and cells, the order of a view's elements, a missing <c>isquickfindquery</c>) is no
    /// difference. Each file holding a component whose digest differs is listed once, named as <see cref="SourceComparer"/> names it:
    /// <c>missing</c> (only in the build), <c>new</c> (only in the organization) or <c>changed</c>. A drifted component is listed as
    /// <c>drift</c> by its key in place of its file (the file is listed as well when another of its components differs). Files that hold no
    /// component (<c>Other/</c>, a table's <c>RibbonDiff.xml</c>) are compared whole, as <see cref="SourceComparer"/> does.
    /// </summary>
    internal static SourceDiff BuildDiff(SourceFiles organization, SourceFiles built, IReadOnlyList<(string Key, string? Path)> drifted)
    {
        var o = AppComponents.Digests(organization);
        var b = AppComponents.Digests(built);
        var orgPaths = AppComponents.Paths(organization);
        var builtPaths = AppComponents.Paths(built);
        var driftedKeys = drifted.Select(d => d.Key).ToHashSet(StringComparer.Ordinal);
        var covered = orgPaths.Values.Concat(builtPaths.Values).ToHashSet(StringComparer.Ordinal);
        var differing = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var key in o.Keys.Union(b.Keys))
        {
            if (driftedKeys.Contains(key) || o.GetValueOrDefault(key) == b.GetValueOrDefault(key)) continue;
            if (builtPaths.TryGetValue(key, out var builtPath)) differing.Add(builtPath);
            if (orgPaths.TryGetValue(key, out var orgPath)) differing.Add(orgPath);
        }
        var items = new Dictionary<string, ComponentDifference>(StringComparer.Ordinal);
        foreach (var file in differing)
        {
            var inOrganization = organization.ContainsKey(file);
            var inBuild = built.ContainsKey(file);
            var (type, name, path) = SourceComparer.ComponentOf(file, inOrganization ? organization : built);
            var status = inOrganization && inBuild ? "changed" : inBuild ? "missing" : "new";
            if (items.TryGetValue(path, out var seen))
                items[path] = seen with { Status = seen.Status == status ? status : "changed", Files = [.. seen.Files, file] };
            else
                items[path] = new ComponentDifference(status, type, name, path, [file]);
        }
        var list = items.Values.ToList();
        list.AddRange(SourceComparer.Compare(organization, built).Items.Where(i => !i.Files.Any(covered.Contains)));
        foreach (var (key, path) in drifted)
        {
            var colon = key.IndexOf(':', StringComparison.Ordinal);
            list.Add(new ComponentDifference(DriftStatus, key[..colon], key[(colon + 1)..], path ?? "", path is null ? [] : [path]));
        }
        return new SourceDiff(list.OrderBy(i => i.Path, StringComparer.Ordinal).ThenBy(i => i.Name, StringComparer.Ordinal).ToList());
    }

    /// <summary>
    /// The components <c>build --import</c> records in app.lock: every component of the build, and the components the previous lock recorded
    /// that the organization still has but the build no longer holds (deleted only in app.yaml, which an import never deletes), with the
    /// previous lock's digest, so that <c>describe --sync</c> keeps reading them as a push and does not pull them back. A component the
    /// organization has that neither the build nor the previous lock holds (one <c>describe</c> keeps) is not recorded.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> ImportedLock(SourceFiles organization, SourceFiles built, AppLock? previous)
    {
        var components = new SortedDictionary<string, string>(AppComponents.Digests(built).ToDictionary(c => c.Key, c => c.Value), StringComparer.Ordinal);
        if (previous is null) return components;
        foreach (var key in AppComponents.Digests(organization).Keys)
            if (!components.ContainsKey(key) && previous.Components.TryGetValue(key, out var recorded)) components[key] = recorded;
        return components;
    }

    /// <summary>Writes <paramref name="bytes"/> to a temporary file next to <paramref name="path"/>, then moves it over <paramref name="path"/>.</summary>
    internal static async Task WriteAtomicAsync(string path, byte[] bytes, CancellationToken ct)
    {
        var temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".", $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, ct);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    /// <summary>The <c>--diff</c> status of a <see cref="BuildDiff"/> item: only in the build is added, only in the organization is notDefined.</summary>
    private static string DiffStatus(string status) => status switch
    {
        DriftStatus => "drift",
        "missing" => "added",
        "new" => "notDefined",
        _ => "changed",
    };

    private static void WriteBuildDiff(TextWriter writer, IReadOnlyList<(string Status, string Type, string Name, string Path)> items, string solution)
    {
        if (items.Count == 0)
        {
            writer.WriteLine($"No differences between the built '{solution}' and the organization.");
            return;
        }
        var typeWidth = items.Max(i => i.Type.Length);
        var nameWidth = items.Max(i => i.Name.Length);
        foreach (var (status, type, name, path) in items)
            writer.WriteLine($"{(status switch { "added" => "+", "notDefined" => "-", "drift" => "!", _ => "~" })}  {type.PadRight(typeWidth)}  {name.PadRight(nameWidth)}  {path}");
        writer.WriteLine();
        writer.WriteLine($"{items.Count} component(s) differ: {Count("added")} added (+), {Count("changed")} changed (~), {Count("notDefined")} not defined (-, an import never deletes them)"
            + (Count("drift") > 0 ? $", {Count("drift")} drifted (!, changed in the organization since the last import; an import refuses them without --overwrite)." : "."));

        int Count(string status) => items.Count(i => i.Status == status);
    }

    // ---- diff / sync (organization against a source folder) -----------------------------------------------------------

    private static Command Diff(CliContext ctx)
    {
        var name = new Argument<string>("uniquename") { Description = "Unique name of the solution in the organization." };
        var folder = new Option<DirectoryInfo>("--folder") { Description = "Source folder to compare (or a .cdsproj folder holding src/).", Required = true };
        var zip = new Option<FileInfo?>("--zip") { Description = "Compare this unmanaged solution zip instead of the organization's export; no server is called." };
        var command = new Command("diff",
            "Compare the organization's solution (exported unmanaged) or a zip with a source folder, component by component. "
            + "Prints one line per component that is changed, missing (only in the folder) or new (only in the organization); "
            + "files outside the layout's component folders and files ending in _managed.xml are not compared. "
            + "Exit code 0 when they match, 9 when they differ.") { name, folder, zip };
        command.SetAction(async (parse, ct) =>
        {
            var uniqueName = parse.GetValue(name)!;
            var dir = parse.GetValue(folder)!.FullName;
            var local = await LocalSource(dir, () => Task.FromResult(SourceFolder.Read(dir)));
            SourceFiles organization;
            if (parse.GetValue(zip) is { } file)
            {
                organization = await LocalSource(file.FullName, async () => SolutionUnpacker.Unpack(await File.ReadAllBytesAsync(file.FullName, ct)));
                var inZip = SolutionName(organization);
                if (!string.Equals(inZip, uniqueName, StringComparison.OrdinalIgnoreCase))
                    throw new CliException(ExitCodes.Usage, $"The zip '{file.FullName}' holds the solution '{inZip}', not '{uniqueName}'.");
            }
            else
                organization = await SolutionExport.OrganizationSourceAsync(ctx.CreateClient(), uniqueName, ct);

            var diff = SourceComparer.Compare(organization, local);
            if (ctx.Format == Output.OutputFormat.Json)
                ctx.Write(diff.Items.Select(i => new { status = i.Status, type = i.Type, name = i.Name, path = i.Path, files = i.Files }).ToList());
            else
                WriteDiff(ctx.Env.Out, diff, uniqueName, dir);
            return diff.Any ? ExitCodes.Differences : ExitCodes.Ok;
        });
        return command;
    }

    private static void WriteDiff(TextWriter writer, SourceDiff diff, string uniqueName, string dir)
    {
        if (!diff.Any)
        {
            writer.WriteLine($"No differences between '{uniqueName}' and {dir}.");
            return;
        }
        var statusWidth = diff.Items.Max(i => i.Status.Length);
        var typeWidth = diff.Items.Max(i => i.Type.Length);
        var nameWidth = diff.Items.Max(i => i.Name.Length);
        foreach (var item in diff.Items)
        {
            writer.WriteLine($"{item.Status.PadRight(statusWidth)}  {item.Type.PadRight(typeWidth)}  {item.Name.PadRight(nameWidth)}  {item.Path}");
            if (item.Status != "changed") continue;
            foreach (var file in item.Files) writer.WriteLine($"    {file}");
        }
        writer.WriteLine();
        writer.WriteLine($"{diff.Items.Count} component(s) differ: {Count("changed")} changed, {Count("missing")} missing, {Count("new")} new.");

        int Count(string status) => diff.Items.Count(i => i.Status == status);
    }

    private static Command Sync(CliContext ctx)
    {
        var name = new Argument<string>("uniquename") { Description = "Unique name of the solution in the organization." };
        var folder = new Option<DirectoryInfo>("--folder")
        {
            Description = "Source folder to bring up to date (or a .cdsproj folder holding src/); an empty or new folder receives a first copy.",
            Required = true,
        };
        var dryRun = new Option<bool>("--dry-run") { Description = "Only list the files that would be written and removed; change nothing." };
        var command = new Command("sync",
            "Bring a source folder in line with the organization's solution (exported unmanaged): write changed and new files and remove "
            + "the files of components the solution no longer holds. Files ending in _managed.xml, the .cdsproj and anything outside "
            + "the layout's component folders are left alone.") { name, folder, dryRun };
        command.SetAction(async (parse, ct) =>
        {
            var uniqueName = parse.GetValue(name)!;
            var dir = parse.GetValue(folder)!.FullName;
            var dry = parse.GetValue(dryRun);
            var wanted = await SolutionExport.OrganizationSourceAsync(ctx.CreateClient(), uniqueName, ct);
            var plan = await LocalSource(dir, () =>
            {
                RefuseUnrelatedFolder(dir, uniqueName);
                var p = SourceFolder.Plan(dir, wanted);
                if (!dry) SourceFolder.Apply(dir, p, wanted);
                return Task.FromResult(p);
            });
            if (ctx.Format == Output.OutputFormat.Json)
            {
                ctx.Write(new { solution = uniqueName, folder = dir, dryRun = dry, written = plan.Write, removed = plan.Remove });
            }
            else if (dry)
            {
                var writer = ctx.Env.Out;
                writer.WriteLine($"Dry run: syncing '{uniqueName}' into {dir} would write {plan.Write.Count} and remove {plan.Remove.Count} file(s).");
                foreach (var path in plan.Write) writer.WriteLine($"  write   {path}");
                foreach (var path in plan.Remove) writer.WriteLine($"  remove  {path}");
            }
            else
            {
                ctx.Env.Out.WriteLine($"Synced '{uniqueName}' into {dir}: {plan.Write.Count} written, {plan.Remove.Count} removed.");
            }
            return ExitCodes.Ok;
        });
        return command;
    }

    /// <summary>
    /// Never write into a folder that is not empty and is not an earlier unpack of <paramref name="uniqueName"/> (compared
    /// ignoring case): a folder with no solution, or with the solution of another name, is refused with exit 2.
    /// </summary>
    private static void RefuseUnrelatedFolder(string dir, string uniqueName)
    {
        string resolved;
        try { resolved = SourceFolder.Resolve(dir); }
        catch (XrmdFaultException)
        {
            var root = SourceFolder.ResolveForWrite(dir);
            if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
                throw new CliException(ExitCodes.Usage, $"'{dir}' is not empty and holds no unpacked solution; choose an empty or new folder.");
            return;
        }
        var path = Path.Combine(resolved, "Other", "Solution.xml");
        var inFolder = SolutionName(File.ReadAllBytes(path), path);
        if (!string.Equals(inFolder, uniqueName, StringComparison.OrdinalIgnoreCase))
            throw new CliException(ExitCodes.Usage, $"'{dir}' holds the solution '{inFolder}', not '{uniqueName}'; choose its own folder or an empty one.");
    }

    private static string SolutionName(SourceFiles files) =>
        files.TryGetValue("Other/Solution.xml", out var bytes) ? SolutionName(bytes, "Other/Solution.xml") : "(unnamed)";

    /// <summary>The unique name in the manifest of a <c>Solution.xml</c> (read with no DTD and no external resources).</summary>
    private static string SolutionName(byte[] bytes, string path)
    {
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(bytes, writable: false), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return XDocument.Load(reader).Root?.Element("SolutionManifest")?.Element("UniqueName")?.Value ?? "(unnamed)";
        }
        catch (XmlException ex)
        {
            throw new CliException(ExitCodes.Usage, $"The file {path} is not valid XML: {ex.Message}", ex);
        }
    }

    /// <summary>Runs a local file operation; maps solution faults and IO errors to the exit codes of the offline commands.</summary>
    internal static async Task<T> LocalSource<T>(string path, Func<Task<T>> action)
    {
        try { return await action(); }
        catch (XrmdFaultException ex) when (ex.ErrorCode == ErrorCodes.UnsupportedComponent) { throw new CliException(ExitCodes.Rejected, ex.Message, ex); }
        catch (XrmdFaultException ex) when (ex.HttpStatus == 400) { throw new CliException(ExitCodes.Usage, ex.Message, ex); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliException(ExitCodes.Usage, $"Cannot access '{path}': {ex.Message}", ex);
        }
    }

    // ---- export / list ------------------------------------------------------------------------------------------------

    private static Command Export(CliContext ctx)
    {
        var name = new Argument<string>("uniquename") { Description = "Unique name of the solution." };
        var output = new Option<FileInfo>("--out") { Description = "File to write the zip to.", Required = true };
        var command = new Command("export", "Export an unmanaged solution to a zip file.") { name, output };
        command.SetAction(async (parse, ct) =>
        {
            var uniqueName = parse.GetValue(name)!;
            var target = parse.GetValue(output)!;
            var file = await SolutionExport.ExportUnmanagedAsync(ctx.CreateClient(), uniqueName, ct);
            await File.WriteAllBytesAsync(target.FullName, file, ct);
            ctx.WriteResult(new { solution = uniqueName, file = target.FullName, bytes = file.LongLength },
                $"Exported '{uniqueName}' to {target.FullName} ({file.Length} bytes).");
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command List(CliContext ctx)
    {
        var command = new Command("list", "List the solutions.");
        command.SetAction(async (_, ct) =>
        {
            var client = ctx.CreateClient();
            var publishers = (await client.GetAllPagesAsync("publishers?$select=publisherid,uniquename", ct))
                .Where(p => Str(p, "publisherid") is not null)
                .ToDictionary(p => Str(p, "publisherid")!, p => Str(p, "uniquename"), StringComparer.OrdinalIgnoreCase);
            var rows = await client.GetAllPagesAsync("solutions?$select=uniquename,friendlyname,version,ismanaged,_publisherid_value", ct);
            ctx.Write(rows.OrderBy(r => Str(r, "uniquename"), StringComparer.Ordinal).Select(r => new
            {
                uniquename = Str(r, "uniquename"),
                friendlyname = Str(r, "friendlyname"),
                version = Str(r, "version"),
                managed = r.TryGetProperty("ismanaged", out var m) && m.ValueKind == JsonValueKind.True,
                publisher = Str(r, "_publisherid_value") is { } id && publishers.TryGetValue(id, out var name) ? name : null,
            }).ToList());
            return ExitCodes.Ok;
        });
        return command;
    }

    // ---- add-component / publish --------------------------------------------------------------------------------------

    private static Command AddComponent(CliContext ctx)
    {
        var name = new Argument<string>("uniquename") { Description = "Unique name of the solution." };
        var type = new Option<string>("--type") { Description = "Component type: an integer or " + string.Join(", ", ComponentTypes.Select(t => t.Name)) + ".", Required = true };
        var id = new Option<string>("--id") { Description = "Id of the component (MetadataId or row id).", Required = true };
        var command = new Command("add-component", "Add a component to an unmanaged solution.") { name, type, id };
        command.SetAction(async (parse, ct) =>
        {
            var uniqueName = parse.GetValue(name)!;
            var typeValue = ParseComponentType(parse.GetValue(type)!);
            if (!Guid.TryParse(parse.GetValue(id), out var componentId))
                throw new CliException(ExitCodes.Usage, $"--id: '{parse.GetValue(id)}' is not a GUID.");
            var response = await ctx.CreateClient().SendJsonAsync(HttpMethod.Post, "AddSolutionComponent", new Dictionary<string, object?>
            {
                ["ComponentId"] = componentId,
                ["ComponentType"] = typeValue,
                ["SolutionUniqueName"] = uniqueName,
                ["AddRequiredComponents"] = false,
                ["DoNotIncludeSubcomponents"] = false,
            }, cancellationToken: ct);
            var solutionComponentId = response.Json is { } json ? Str(json, "id") : null;
            ctx.WriteResult(new { solution = uniqueName, componentType = typeValue, componentId, solutionComponentId },
                $"Added component {componentId} (type {typeValue}) to '{uniqueName}'.");
            return ExitCodes.Ok;
        });
        return command;
    }

    private static int ParseComponentType(string text)
    {
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) return value;
        foreach (var (name, number) in ComponentTypes)
            if (string.Equals(name, text, StringComparison.OrdinalIgnoreCase)) return number;
        throw new CliException(ExitCodes.Usage,
            $"--type: unknown component type '{text}'. Use an integer or one of: {string.Join(", ", ComponentTypes.Select(t => t.Name))}.");
    }

    private static Command Publish(CliContext ctx)
    {
        var command = new Command("publish", "Publish all customizations (PublishAllXml).");
        command.SetAction(async (_, ct) =>
        {
            await ctx.CreateClient().SendJsonAsync(HttpMethod.Post, "PublishAllXml", cancellationToken: ct);
            ctx.WriteResult(new { published = true }, "Published all customizations.");
            return ExitCodes.Ok;
        });
        return command;
    }

    // ---- uninstall / promote / layers ---------------------------------------------------------------------------------

    private static Command Uninstall(CliContext ctx)
    {
        var name = new Argument<string>("uniquename") { Description = "Unique name of the managed solution." };
        var dropData = new Option<bool>("--drop-data")
        {
            Description = "Confirm the loss of data (tables with rows, columns with values) the uninstall would drop; without it such an uninstall is refused.",
        };
        var dryRun = new Option<bool>("--dry-run") { Description = "Print what the uninstall would delete, restore and keep, and change nothing." };
        var command = new Command("uninstall", "Uninstall a managed solution: delete what only it delivered, restore the layer below for the rest.")
            { name, dropData, dryRun, ctx.YesOption };
        command.SetAction(async (parse, ct) =>
        {
            await RemoveAsync(ctx, "uninstall", parse.GetValue(name)!, parse.GetValue(dropData), parse.GetValue(dryRun), parse.GetValue(ctx.YesOption), "Uninstalled", ct);
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command Promote(CliContext ctx)
    {
        var name = new Argument<string>("uniquename") { Description = "Unique name of the managed solution whose staged upgrade {name}_Upgrade is applied." };
        var dropData = new Option<bool>("--drop-data")
        {
            Description = "Confirm the loss of data (tables with rows, columns with values) the upgrade would drop; without it such a promote is refused.",
        };
        var command = new Command("promote", "Apply the staged upgrade {name}_Upgrade of a managed solution (DeleteAndPromote).") { name, dropData, ctx.YesOption };
        command.SetAction(async (parse, ct) =>
        {
            await RemoveAsync(ctx, "promote", parse.GetValue(name)!, parse.GetValue(dropData), dryRun: false, parse.GetValue(ctx.YesOption), "Promoted", ct);
            return ExitCodes.Ok;
        });
        return command;
    }

    /// <summary>
    /// <c>uninstall</c> and <c>promote</c> (Admin API): with <paramref name="dryRun"/> the plan is the output; without <c>--yes</c> the
    /// plan is printed to stderr and confirmed (a plan that drops data without <c>--drop-data</c> is refused, exit 5, before the
    /// question); then the operation runs. The server refuses a data loss without <c>dropData</c> whatever the CLI did.
    /// </summary>
    private static async Task RemoveAsync(CliContext ctx, string action, string uniqueName, bool dropData, bool dryRun, bool yes, string past,
        CancellationToken ct)
    {
        var client = ctx.CreateClient();
        var path = $"solutions/{Uri.EscapeDataString(uniqueName)}/{action}";

        async Task<JsonElement> PostAsync(bool dry)
        {
            var response = await client.AdminAsync(HttpMethod.Post, path,
                XrmdClient.JsonContent(new Dictionary<string, object?> { ["dropData"] = dropData, ["dryRun"] = dry }), ct);
            return response.Json ?? throw new CliException(ExitCodes.Unexpected, $"The server returned no JSON for the {action}.");
        }

        if (dryRun)
        {
            var plan = await PostAsync(true);
            if (ctx.Format == Output.OutputFormat.Json) ctx.Write(plan);
            else WritePlan(ctx, ctx.Env.Out, plan, $"Dry run: '{uniqueName}' would be {past.ToLowerInvariant()}");
            return;
        }
        if (!yes)
        {
            var plan = await PostAsync(true);
            WritePlan(ctx, ctx.Env.Err, plan, $"'{uniqueName}' would be {past.ToLowerInvariant()}");
            if (DataLoss(plan).Count > 0 && !dropData)
                throw new CliException(ExitCodes.Rejected,
                    $"This {action} would drop data (listed above). Nothing was changed. Run it again with --drop-data to confirm the loss.");
            await ctx.ConfirmDestructiveAsync($"This {action}s the managed solution '{uniqueName}'{(DataLoss(plan).Count > 0 ? " and drops the data listed above" : "")}. Continue?");
        }
        var result = await PostAsync(false);
        if (ctx.Format == Output.OutputFormat.Json) ctx.Write(result);
        else WritePlan(ctx, ctx.Env.Out, result, $"{past} '{uniqueName}'");
    }

    private static List<JsonElement> Items(JsonElement plan, string name) =>
        plan.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : [];

    internal static List<JsonElement> DataLoss(JsonElement plan) => Items(plan, "dataLoss");

    /// <summary>
    /// The plan of an uninstall or promote (<c>{deleted, restored, kept, dataLoss}</c>), or of the cancel of a Git edit session (with <c>changed</c>,
    /// plan X.17c), as text: a summary line and one table per list.
    /// </summary>
    internal static void WritePlan(CliContext ctx, TextWriter writer, JsonElement plan, string title)
    {
        var deleted = Items(plan, "deleted");
        var restored = Items(plan, "restored");
        var kept = Items(plan, "kept");
        var loss = DataLoss(plan);
        var hasChanged = plan.ValueKind == JsonValueKind.Object && plan.TryGetProperty("changed", out _);
        var changed = Items(plan, "changed");
        writer.WriteLine($"{title}: {deleted.Count} component(s) deleted, {restored.Count} restored, {(hasChanged ? $"{changed.Count} changed back, " : "")}{kept.Count} kept.");
        var renderer = new Output.Renderer(writer);
        void Section(string heading, IReadOnlyList<object> rows)
        {
            if (rows.Count == 0) return;
            writer.WriteLine();
            writer.WriteLine(heading);
            renderer.Write(rows, Output.OutputFormat.Table);
        }
        Section("Deleted", deleted.Select(c => (object)new { type = TypeText(c), name = Str(c, "name") }).ToList());
        Section("Restored", restored.Select(c => (object)new { name = c.ValueKind == JsonValueKind.String ? c.GetString() : Str(c, "name") }).ToList());
        Section("Changed back", changed.Select(c => (object)new { type = TypeText(c), name = Str(c, "name") }).ToList());
        Section("Kept", kept.Select(c => (object)new { type = TypeText(c), name = Str(c, "name"), reason = Str(c, "reason") }).ToList());
        Section("Data loss", loss.Select(l => (object)new
        {
            table = Str(l, "table"),
            column = Str(l, "column"),
            rows = l.TryGetProperty("rows", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt64() : 0,
        }).ToList());
    }

    private static Command Layers(CliContext ctx)
    {
        var name = new Argument<string?>("uniquename")
        {
            Description = "Unique name of a solution: lists the layers it owns. Omit it and give --type and --id for the stack of one component.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var type = new Option<string?>("--type") { Description = "Component type: an integer or " + string.Join(", ", ComponentTypes.Select(t => t.Name)) + "." };
        var id = new Option<string?>("--id") { Description = "Id of the component (MetadataId or row id)." };
        var command = new Command("layers", "List the layers of a solution's components, or the stack of one component (top layer first).") { name, type, id };
        command.SetAction(async (parse, ct) =>
        {
            var uniqueName = parse.GetValue(name);
            var typeText = parse.GetValue(type);
            var idText = parse.GetValue(id);
            string path;
            if (uniqueName is not null)
            {
                if (typeText is not null || idText is not null) throw new CliException(ExitCodes.Usage, "Give a solution name, or --type with --id, not both.");
                path = $"solutions/{Uri.EscapeDataString(uniqueName)}/layers";
            }
            else
            {
                if (typeText is null || idText is null) throw new CliException(ExitCodes.Usage, "Give a solution name, or both --type and --id.");
                if (!Guid.TryParse(idText, out var componentId)) throw new CliException(ExitCodes.Usage, $"--id: '{idText}' is not a GUID.");
                path = $"layers/{ParseComponentType(typeText).ToString(CultureInfo.InvariantCulture)}/{componentId}";
            }
            var response = await ctx.CreateClient().AdminAsync(HttpMethod.Get, path, cancellationToken: ct);
            var rows = response.Json is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray().ToList()
                : throw new CliException(ExitCodes.Unexpected, "The server returned no list of layers.");
            ctx.Write(rows.Select(r => new
            {
                type = TypeText(r, "componentType"),
                objectId = Str(r, "objectId"),
                solution = Str(r, "solution"),
                kind = Str(r, "kind"),
                order = r.TryGetProperty("order", out var o) && o.ValueKind == JsonValueKind.Number ? o.GetInt64() : 0,
                version = Str(r, "version"),
            }).ToList());
            return ExitCodes.Ok;
        });
        return command;
    }

    // ---- delete -------------------------------------------------------------------------------------------------------

    private static Command Delete(CliContext ctx)
    {
        var name = new Argument<string>("uniquename") { Description = "Unique name of the solution." };
        var cascade = new Option<bool>("--cascade")
        {
            Description = "Also delete the components no other solution holds (tables and their data, columns, relationships, choices, ...) through the Admin API. "
                          + "Without it only the solution is deleted and its components stay in the system.",
        };
        var command = new Command("delete", "Delete a solution; with --cascade also its components.") { name, cascade, ctx.YesOption };
        command.SetAction(async (parse, ct) =>
        {
            var uniqueName = parse.GetValue(name)!;
            var client = ctx.CreateClient();
            if (!parse.GetValue(cascade))
            {
                await ctx.ConfirmDestructiveAsync($"This deletes the solution '{uniqueName}'; its components stay in the system. Continue?");
                var id = await SolutionIdAsync(client, uniqueName, ct);
                await client.SendJsonAsync(HttpMethod.Delete, $"solutions({id})", cancellationToken: ct);
                ctx.WriteResult(new { deleted = uniqueName }, $"Deleted solution '{uniqueName}' (its components were kept).");
                return ExitCodes.Ok;
            }

            await ctx.ConfirmDestructiveAsync(
                $"This permanently deletes the solution '{uniqueName}' and every component no other solution holds, including tables and their data. Continue?");
            var response = await client.AdminAsync(HttpMethod.Delete, $"solutions/{Uri.EscapeDataString(uniqueName)}?cascade=true", cancellationToken: ct);
            var result = response.Json ?? throw new CliException(ExitCodes.Unexpected, "The server returned no JSON for the cascade delete.");
            var deleted = result.TryGetProperty("deleted", out var d) && d.ValueKind == JsonValueKind.Array ? d.EnumerateArray().ToList() : [];
            var kept = result.TryGetProperty("kept", out var k) && k.ValueKind == JsonValueKind.Array ? k.EnumerateArray().ToList() : [];
            if (ctx.Format == Output.OutputFormat.Json)
            {
                ctx.Write(result);
            }
            else
            {
                ctx.Env.Out.WriteLine($"Deleted solution '{uniqueName}' and {deleted.Count} component(s); kept {kept.Count}.");
                if (deleted.Count > 0)
                {
                    ctx.Env.Out.WriteLine();
                    ctx.Env.Out.WriteLine("Deleted");
                    ctx.Write(deleted.Select(c => new { type = TypeText(c), name = Str(c, "name") }).ToList());
                }
                if (kept.Count > 0)
                {
                    ctx.Env.Out.WriteLine();
                    ctx.Env.Out.WriteLine("Kept");
                    ctx.Write(kept.Select(c => new { type = TypeText(c), name = Str(c, "name"), reason = Str(c, "reason") }).ToList());
                }
            }
            return ExitCodes.Ok;
        });
        return command;
    }

    private static string TypeText(JsonElement component, string property = "type")
    {
        if (!component.TryGetProperty(property, out var t) || t.ValueKind != JsonValueKind.Number) return "";
        var value = t.GetInt32();
        var name = ComponentTypes.FirstOrDefault(c => c.Value == value).Name;
        return name is null ? value.ToString(CultureInfo.InvariantCulture) : $"{name} ({value})";
    }
}
