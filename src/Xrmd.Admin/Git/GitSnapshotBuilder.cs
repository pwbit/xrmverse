using System.Text;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Schema.Apps;
using Xrmd.Solution;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Admin.Git;

/// <summary>
/// Builds the <see cref="GitSnapshot"/> of a bound solution (plan X.17b): the same files <c>xrmd solution sync</c> writes (export, then
/// <see cref="SolutionUnpacker.Unpack"/>) under the binding's folder, and, when the binding has an app file, the <c>app.yaml</c> and <c>app.lock</c>
/// that <c>xrmd solution describe</c> would give for the organization now. The same organization state gives the same bytes, always.
/// </summary>
/// <remarks>
/// Rule R6: the regenerated <c>app.yaml</c>, built with <see cref="AppSolutionBuilder"/>, must give the component digests (<see cref="AppComponents"/>)
/// of the exported folder. A component the definition cannot hold is not a mismatch (the describer lists it as kept or rewritten and the import
/// leaves it as it is); a component whose digests differ is, and is listed. When the solution cannot be described at all, the snapshot still has
/// the folder, no <c>app.yaml</c> or <c>app.lock</c> is produced (the remote ones stay as they are) and one R6 entry starting with
/// <see cref="NotGeneratedPrefix"/> says why, so that a commit never fails for it and a finish is refused with the reason.
/// </remarks>
public sealed class GitSnapshotBuilder(SolutionExporter exporter, OrgSnapshotStoreLoader loader)
{
    /// <summary>The start of the R6 entry that says <c>app.yaml</c> could not be generated.</summary>
    public const string NotGeneratedPrefix = "app.yaml not generated: ";

    /// <summary>The file name of the lock, next to the app file.</summary>
    public const string AppLockFile = "app.lock";

    private static readonly UTF8Encoding Utf8 = new(false);

    public async Task<GitSnapshot> BuildAsync(DataSession session, GitBinding binding, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(binding);
        var folder = binding.Folder.Trim('/');
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var export = SolutionUnpacker.Unpack(await exporter.ExportAsync(session, binding.Solution, ct));
        foreach (var (path, bytes) in export)
            files[folder.Length == 0 ? path : folder + "/" + path] = bytes;

        var mismatches = new List<string>();
        var keep = new List<string>();
        if (binding.AppFile is { Length: > 0 } appFile)
        {
            keep.Add(appFile);
            keep.Add(LockPath(appFile));
            try
            {
                var org = await loader.LoadAsync(session, binding.Solution, export, ct);
                var (yaml, lockText, found) = Describe(export, org, binding.Solution, await OrganizationAsync(session, ct));
                files[appFile] = Utf8.GetBytes(yaml);
                files[LockPath(appFile)] = Utf8.GetBytes(lockText);
                mismatches.AddRange(found);
            }
            catch (Exception ex) when (ex is AppDescribeException or AppDefinitionException)
            {
                mismatches.Add(NotGeneratedPrefix + ex.Message);
            }
        }
        return new GitSnapshot(files, mismatches, folder, keep);
    }

    /// <summary>The repository path of the lock of <paramref name="appFile"/>: <c>app.lock</c> in the same directory.</summary>
    public static string LockPath(string appFile)
    {
        var slash = appFile.LastIndexOf('/');
        return slash < 0 ? AppLockFile : appFile[..(slash + 1)] + AppLockFile;
    }

    private static (string Yaml, string Lock, IReadOnlyList<string> Mismatches) Describe(SourceFiles export, OrgSnapshot org, string solution, (Guid Id, string Name) organization)
    {
        if (org.Solution is null) throw new AppDescribeException($"The solution '{solution}' is not in the organization.");
        var description = AppDescriber.Describe(export, org);
        var yaml = AppYamlWriter.Write(description.Definition);

        // R6: the definition just written, resolved and built, must hold the same components as the export (what it cannot hold is kept or rewritten).
        var definition = AppYaml.Read(yaml);
        var resolved = AppResolver.Resolve(definition, org);
        var (o, y) = AppSync.Sides(export, resolved);
        IReadOnlySet<string> excused = description.Kept.Select(k => k.Component).Concat(description.Rewritten).ToHashSet(StringComparer.Ordinal);
        var mismatches = CompareComponents(o, y, excused);

        // The lock of a describe: every component in step is recorded (what describe --sync writes without a previous lock and without a conflict).
        var components = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, digest) in o)
            if (y.TryGetValue(key, out var built) && built == digest) components[key] = digest;
        var lockText = AppFolderVerifier.Lock(solution, organization.Name, organization.Id, definition, org, excused, components).Write();
        return (yaml, lockText, mismatches);
    }

    /// <summary>
    /// Rule R6: the components whose digest differs between the exported folder (<paramref name="folder"/>) and the build of the regenerated
    /// <c>app.yaml</c> (<paramref name="yaml"/>), or that only one side has, in ordinal order; <paramref name="excused"/> components (kept or rewritten
    /// by the describer) are not listed. Each entry is <c>{key}: {what}</c>.
    /// </summary>
    public static IReadOnlyList<string> CompareComponents(IReadOnlyDictionary<string, string> folder, IReadOnlyDictionary<string, string> yaml, IReadOnlySet<string> excused) =>
        AppFolderVerifier.Compare(folder, yaml, excused);

    private static async Task<(Guid Id, string Name)> OrganizationAsync(DataSession session, CancellationToken ct)
    {
        await using var cmd = session.Command(session.Dialect.Limit("SELECT organizationid, name FROM data.organization", "1"));
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) throw new InvalidOperationException("The organization has no row (data.organization is empty).");
        return (rd.GetGuid(0), rd.IsDBNull(1) ? "" : rd.GetString(1));
    }
}
