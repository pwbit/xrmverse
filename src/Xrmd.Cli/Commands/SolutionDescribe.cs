using System.CommandLine;
using Xrmd.Cli.Apps;
using Xrmd.Cli.Output;
using Xrmd.Schema.Apps;

namespace Xrmd.Cli.Commands;

/// <summary>
/// <c>xrmd solution describe &lt;solution&gt;</c> (X.15c): the app definition of a solution of the organization, with the real ids, for an
/// agent to take over an app made elsewhere (<see cref="AppDescriber"/>). The organization is only read.
/// </summary>
internal static class SolutionDescribe
{
    public static Command Build(CliContext ctx)
    {
        var name = new Argument<string>("solution") { Description = "Unique name of the unmanaged solution to describe." };
        var output = new Option<FileInfo?>("--out") { Description = "The app definition to write (app.yaml); without it the definition goes to stdout." };
        var force = new Option<bool>("--force") { Description = "Replace the --out file when it exists." };
        var sync = new Option<FileInfo?>("--sync")
        {
            Description = "Sync this app definition (app.yaml) with the organization instead of writing a new one, per component, against app.lock next to it (the last import): "
                          + "changed only in the organization, pulled into app.yaml (rewritten in canonical form: comments are not kept); changed only in app.yaml, left for "
                          + "`solution build --import`; changed on both sides (or without app.lock, any difference), listed as a conflict and neither side written. "
                          + "app.lock is updated for the components that end up in step. Not combined with --out or --force; exit 9 when a conflict remains.",
        };
        var dryRun = new Option<bool>("--dry-run") { Description = "With --sync: print the plan and write nothing." };
        var command = new Command("describe",
            "Write the app definition (app.yaml) of a solution of the organization, with the real ids of its forms, views and roles, so that the next build updates them instead "
            + "of copying them. Needs an explicit --profile; the organization is only read. Every component is checked by a round trip (building the definition must give the "
            + "organization's component back): what does not come back equal is left out and listed as kept with a reason (on stderr, or in -o json), and stays as it is in the "
            + "organization, since an import never deletes. Generated views (quick find, lookup, associated) that the build writes differently are listed as rewritten. "
            + "With --sync app.yaml, bring an existing definition in step with changes made in the web admin instead (see --sync). The organization is never written. "
            + "Exit code 2 when the solution is not in the organization, is managed or cannot be described, when --out exists without --force, or (--sync) for an invalid "
            + "definition, a definition of another solution or an app.lock of another organization; 3 without --profile; 9 when --sync leaves a conflict.")
        { name, output, force, sync, dryRun };
        command.SetAction(async (parse, ct) =>
        {
            var solution = parse.GetValue(name)!;
            var target = parse.GetValue(output);
            var syncFile = parse.GetValue(sync);
            if (parse.GetValue(dryRun) && syncFile is null)
                throw new CliException(ExitCodes.Usage, "--dry-run applies only with --sync.");
            if (syncFile is not null && (target is not null || parse.GetValue(force)))
                throw new CliException(ExitCodes.Usage, "--sync updates the definition it is given: it cannot be combined with --out or --force.");
            if (ctx.ProfileName is null)
                throw new CliException(ExitCodes.Auth, "describe reads an organization: give --profile <org> (the current profile is not used implicitly).");
            ctx.RequireProfile();
            if (syncFile is not null) return await SyncAsync(ctx, solution, syncFile, parse.GetValue(dryRun), ct);
            if (target is not null && File.Exists(target.FullName) && !parse.GetValue(force))
                throw new CliException(ExitCodes.Usage, $"{target.FullName} exists: give --force to replace it.");

            var org = await OrgSnapshotLoader.LoadForSolutionAsync(ctx.CreateClient(), solution, ct);
            if (org.Solution is null) throw new CliException(ExitCodes.Usage, $"The solution '{solution}' is not in the organization.");
            if (org.Solution.IsManaged || org.Solution.Export is null)
                throw new CliException(ExitCodes.Usage, $"'{org.Solution.UniqueName}' is managed: describe the unmanaged solution that layers on it");
            AppDescription description;
            try { description = AppDescriber.Describe(org.Solution.Export, org); }
            catch (AppDescribeException ex) { throw new CliException(ExitCodes.Usage, ex.Message, ex); }

            var yaml = AppYamlWriter.Write(description.Definition);
            if (target is not null)
                await SolutionCommands.LocalSource(target.FullName, async () =>
                {
                    await SolutionCommands.WriteAtomicAsync(target.FullName, new System.Text.UTF8Encoding(false).GetBytes(yaml), ct);
                    return 0;
                });
            var kept = description.Kept.Select(k => new { component = k.Component, reason = k.Reason }).ToList();
            if (ctx.Format == OutputFormat.Json)
            {
                ctx.Write(new { solution = org.Solution.UniqueName, file = target?.FullName, yaml = target is null ? yaml : null, kept, rewritten = description.Rewritten });
                return ExitCodes.Ok;
            }
            if (target is null) ctx.Env.Out.Write(yaml);
            var err = ctx.Env.Err;
            foreach (var k in description.Kept) err.WriteLine($"kept       {k.Component}: {k.Reason}");
            foreach (var r in description.Rewritten) err.WriteLine($"rewritten  {r}: the build writes this generated view differently; the next import replaces it");
            err.WriteLine($"Described '{org.Solution.UniqueName}'{(target is null ? "" : $" into {target.FullName}")}: {description.Kept.Count} kept (not in the definition, "
                          + $"left as they are), {description.Rewritten.Count} rewritten.");
            return ExitCodes.Ok;
        });
        return command;
    }

    /// <summary>
    /// <c>describe --sync</c> (X.15c): the three-way plan of <see cref="AppSync"/> (the organization, the build of <paramref name="file"/>, its
    /// app.lock), the pulled components merged into the definition, and the lock updated for the components that end up in step. A conflict
    /// blocks only its own component: neither side of it is written, and the exit code is 9.
    /// </summary>
    private static async Task<int> SyncAsync(CliContext ctx, string solution, FileInfo file, bool dryRun, CancellationToken ct)
    {
        var host = SolutionCommands.HostOf(ctx.RequireProfile().Profile.Url);
        var text = await SolutionCommands.LocalSource(file.FullName, async () => await File.ReadAllTextAsync(file.FullName, ct));
        var definition = Read(file, text);
        if (!string.Equals(definition.Solution.Name, solution, StringComparison.OrdinalIgnoreCase))
            throw new CliException(ExitCodes.Usage, $"{file.FullName} defines the solution '{definition.Solution.Name}', not '{solution}'.");
        // Before the solution is read: a lock of another organization or solution is no baseline (exit 2).
        var client = ctx.CreateClient();
        var organizationId = await SolutionCommands.OrganizationIdAsync(client, ct);
        var lockFile = SolutionCommands.ReadLock(file, definition.Solution.Name, host, organizationId);

        var org = await OrgSnapshotLoader.LoadForSolutionAsync(client, solution, definition, ct);
        if (org.Solution is null) throw new CliException(ExitCodes.Usage, $"The solution '{solution}' is not in the organization.");
        if (org.Solution.IsManaged || org.Solution.Export is not { } export)
            throw new CliException(ExitCodes.Usage, $"'{org.Solution.UniqueName}' is managed: describe the unmanaged solution that layers on it");

        var (o, y) = await Sides(file, export, Resolve(file, definition, org));
        AppDescription described;
        try { described = AppDescriber.Describe(export, org); }
        catch (AppDescribeException ex) { throw new CliException(ExitCodes.Usage, ex.Message, ex); }
        var plan = AppSync.Plan(o, y, lockFile, described);

        // The pulled components merged in; the digests again, of the merged definition, to settle the lock.
        string? merged = null;
        if (plan.Items.Any(i => i.Action == AppSyncAction.Pull))
        {
            merged = AppYamlWriter.Write(AppSync.Merge(definition, described, plan));
            AppDefinition reread;
            ResolvedApp resolved;
            try
            {
                reread = AppYaml.Read(merged);
                resolved = AppResolver.Resolve(reread, org);
            }
            catch (AppDefinitionException ex)
            {
                throw new CliException(ExitCodes.Usage, $"The components pulled from the organization leave {file.Name} invalid (line {ex.Line}, column {ex.Column} of the merged definition: {ex.Detail}); nothing was written.", ex);
            }
            (o, y) = await Sides(file, export, resolved);
            // Every pulled component must now be in step: the merged definition builds what the organization has. The describer's round trip
            // guarantees it for each component it holds, so this is not expected to fail; if it does, the merge would record a pull that did
            // not happen (and the next sync would read it as a push), so nothing is written. Not reachable from a test without a describer bug.
            foreach (var item in plan.Items.Where(i => i.Action == AppSyncAction.Pull))
                if (o.GetValueOrDefault(item.Component) != y.GetValueOrDefault(item.Component))
                    throw new CliException(ExitCodes.Usage,
                        $"The component {item.Component} pulled from the organization does not build back equal from the merged {file.Name}; nothing was written.");
        }
        var blocked = plan.Items.Where(i => i.Action is AppSyncAction.Push or AppSyncAction.Conflict).Select(i => i.Component).ToHashSet(StringComparer.Ordinal);
        var components = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var keys = new SortedSet<string>(o.Keys, StringComparer.Ordinal);
        keys.UnionWith(y.Keys);
        if (lockFile is not null) keys.UnionWith(lockFile.Components.Keys);
        foreach (var key in keys)
        {
            var recorded = lockFile?.Components.GetValueOrDefault(key);
            var theirs = o.GetValueOrDefault(key);
            // In step after the merge: the lock records it (removed from both sides: the lock forgets it). Anything else keeps its entry.
            var digest = !blocked.Contains(key) && theirs == y.GetValueOrDefault(key) ? theirs : recorded;
            if (digest is not null) components[key] = digest;
        }
        var lockPath = Path.Combine(file.DirectoryName ?? ".", SolutionCommands.AppLockFile);
        var lockText = new AppLock(definition.Solution.Name, host, organizationId, components).Write();
        var oldLock = File.Exists(lockPath) ? await SolutionCommands.LocalSource(lockPath, async () => await File.ReadAllTextAsync(lockPath, ct)) : null;
        var writeYaml = merged is not null && merged != text;
        var conflicts = plan.Items.Count(i => i.Action == AppSyncAction.Conflict);
        // Without a lock, a new one would record only the components in step, and the next sync would read every conflict left as a pull or a
        // push: no lock is created while a conflict remains (all of them then stay conflicts until they are resolved).
        var noBaseline = lockFile is null && conflicts > 0;
        var writeLock = !noBaseline && lockText != oldLock && (components.Count > 0 || oldLock is not null);
        if (!dryRun)
        {
            var utf8 = new System.Text.UTF8Encoding(false);
            // app.yaml first, app.lock after it: a lock never records a merge that was not written.
            if (writeYaml) await SolutionCommands.LocalSource(file.FullName, async () => { await SolutionCommands.WriteAtomicAsync(file.FullName, utf8.GetBytes(merged!), ct); return 0; });
            if (writeLock) await SolutionCommands.LocalSource(lockPath, async () => { await SolutionCommands.WriteAtomicAsync(lockPath, utf8.GetBytes(lockText), ct); return 0; });
        }
        var written = !dryRun && (writeYaml || writeLock);
        var exit = conflicts > 0 ? ExitCodes.Differences : ExitCodes.Ok;

        if (ctx.Format == OutputFormat.Json)
        {
            ctx.Write(new { items = plan.Items.Select(i => new { component = i.Component, action = ActionText(i.Action), detail = i.Detail }).ToList(), written });
            return exit;
        }
        var outText = ctx.Env.Out;
        foreach (var item in plan.Items)
        {
            switch (item.Action)
            {
                case AppSyncAction.Pull:
                    outText.WriteLine(o.ContainsKey(item.Component) ? $"pulled {item.Component}" : $"pulled {item.Component} (deleted in the organization: removed from {file.Name})");
                    break;
                case AppSyncAction.Push:
                    outText.WriteLine($"pushed {item.Component} (left for build --import)");
                    break;
                case AppSyncAction.Conflict:
                    outText.WriteLine($"conflict {item.Component}: {item.Detail}");
                    break;
            }
        }
        outText.WriteLine($"in step {plan.Items.Count(i => i.Action == AppSyncAction.InStep)}");
        if (dryRun)
            outText.WriteLine("This was a dry run: nothing was written.");
        else
        {
            if (writeYaml) outText.WriteLine($"Rewrote {file.FullName} in canonical form (comments are not kept).");
            if (writeLock) outText.WriteLine($"Wrote {lockPath}.");
            if (!written) outText.WriteLine("Nothing to write.");
        }
        if (noBaseline)
            outText.WriteLine($"No {SolutionCommands.AppLockFile} was created: it is created once no conflict remains.");
        if (conflicts > 0)
            outText.WriteLine($"{conflicts} conflict(s): neither side was written for them. Resolve each one in app.yaml or in the organization, then sync again.");
        return exit;
    }

    private static string ActionText(AppSyncAction action) => action switch
    {
        AppSyncAction.InStep => "inStep",
        AppSyncAction.Pull => "pull",
        AppSyncAction.Push => "push",
        _ => "conflict",
    };

    private static AppDefinition Read(FileInfo file, string text)
    {
        try { return AppYaml.Read(text); }
        catch (AppDefinitionException ex) { throw new CliException(ExitCodes.Usage, $"{file.FullName} line {ex.Line}, column {ex.Column}: {ex.Detail}", ex); }
    }

    private static ResolvedApp Resolve(FileInfo file, AppDefinition definition, OrgSnapshot org)
    {
        try { return AppResolver.Resolve(definition, org); }
        catch (AppDefinitionException ex) { throw new CliException(ExitCodes.Usage, $"{file.FullName} line {ex.Line}, column {ex.Column}: {ex.Detail}", ex); }
    }

    /// <summary>The digests of the organization and of the build, as <c>build --diff</c> computes them (a component the layout cannot carry is exit 5).</summary>
    private static Task<(IReadOnlyDictionary<string, string> Organization, IReadOnlyDictionary<string, string> Definition)> Sides(FileInfo file, Xrmd.Solution.SourceLayout.SourceFiles export, ResolvedApp resolved) =>
        SolutionCommands.LocalSource(file.FullName, () => Task.FromResult(AppSync.Sides(export, resolved)));
}
