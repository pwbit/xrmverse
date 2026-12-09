using Xrmd.Solution.SourceLayout;

namespace Xrmd.Schema.Apps;

/// <summary>
/// Rule R6 of the Git-connected solutions (X.17b, offline in X.17c): an <c>app.yaml</c> must build the components of the solution source
/// folder it sits next to. The components are compared by digest (<see cref="AppComponents"/>) after the folder is normalized against the build
/// (<see cref="AppSync.Sides"/>), so what the digests ignore is no difference. The server (<c>GitSnapshotBuilder</c>) and the CLI
/// (<c>solution build --verify-folder</c>) share this rule.
/// </summary>
public static class AppFolderVerifier
{
    /// <summary>
    /// The components of <paramref name="folder"/> that the build of <paramref name="definition"/> does not reproduce, as <see cref="Compare"/>
    /// lists them; empty when they are equal. The definition is resolved without an organization.
    /// </summary>
    /// <exception cref="AppDefinitionException">The definition needs the organization (an existing table or a reference).</exception>
    public static IReadOnlyList<string> Verify(AppDefinition definition, SourceFiles folder, AppLock? lockFile = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(folder);
        // The folder is the authority in CI: it stands for the organization's export, the lock's snapshot for the rest of the organization.
        var resolved = lockFile?.Snapshot is { } snapshot
            ? AppResolver.Resolve(definition, snapshot with { Solution = new OrgSolution(definition.Solution.Name, false, folder) })
            : AppResolver.Offline(definition);
        var (organization, built) = AppSync.Sides(folder, resolved);
        var excused = (lockFile?.Excused ?? []).ToHashSet(StringComparer.Ordinal);
        return Compare(organization, built, excused, "folder");
    }

    /// <summary>
    /// The <c>app.lock</c> the server writes next to <c>app.yaml</c>: the digests in step, the <paramref name="excused"/> keys (kept and rewritten
    /// components) and, when the definition names existing tables or references, the organization facts it resolved against, so that
    /// <see cref="Verify"/> reaches the server's answer without the organization.
    /// </summary>
    public static AppLock Lock(string solution, string organization, Guid organizationId, AppDefinition definition, OrgSnapshot org,
        IEnumerable<string> excused, IReadOnlyDictionary<string, string> components)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(org);
        var needsOrganization = definition.ExistingTables.Count > 0 || definition.References.Count > 0;
        return new AppLock(solution, organization, organizationId, components)
        {
            Excused = excused.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            Snapshot = needsOrganization ? org with { Solution = null } : null,
        };
    }

    /// <summary>
    /// The components whose digest differs between the folder (<paramref name="folder"/>) and the build of the definition (<paramref name="yaml"/>), or
    /// that only one side has, in ordinal order; <paramref name="excused"/> components (kept or rewritten by the describer) are not listed.
    /// Each entry is <c>{key}: {what}</c>, naming the folder as <paramref name="folderName"/>.
    /// </summary>
    public static IReadOnlyList<string> Compare(IReadOnlyDictionary<string, string> folder, IReadOnlyDictionary<string, string> yaml, IReadOnlySet<string> excused, string folderName = "exported folder")
    {
        var mismatches = new List<string>();
        foreach (var key in folder.Keys.Union(yaml.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (excused.Contains(key)) continue;
            var inFolder = folder.TryGetValue(key, out var a);
            var inYaml = yaml.TryGetValue(key, out var b);
            if (inFolder && inYaml && a == b) continue;
            mismatches.Add($"{key}: " + (inFolder && inYaml ? $"app.yaml builds a different component than the {folderName}"
                : inFolder ? $"in the {folderName}, not built from app.yaml" : $"built from app.yaml, not in the {folderName}"));
        }
        return mismatches;
    }
}
