using Xrmd.Admin.Git.Hosts;

namespace Xrmd.Admin.Git;

/// <summary>
/// What an edit session commits for a bound solution (plan X.17b): every file of the solution's source folder under the binding's folder,
/// plus <c>app.yaml</c> and <c>app.lock</c> when the binding has an app file. Paths are repository-relative with forward slashes.
/// </summary>
/// <param name="Files">Path to content, in ordinal path order.</param>
/// <param name="R6Mismatches">Components whose regenerated <c>app.yaml</c> builds a different component than the exported folder (rule R6), or a note
/// that <c>app.yaml</c> could not be generated (see <see cref="GitSnapshotBuilder.NotGeneratedPrefix"/>); empty when they agree.</param>
/// <param name="Folder">The binding's folder (no trailing slash): the only place where a file the snapshot lacks is deleted. Empty: nothing is deleted.</param>
/// <param name="KeepRemote">Paths that are never deleted although the snapshot lacks them: the app file and lock of a binding whose app could not be described.</param>
public sealed record GitSnapshot(IReadOnlyDictionary<string, byte[]> Files, IReadOnlyList<string> R6Mismatches, string Folder = "", IReadOnlyCollection<string>? KeepRemote = null)
{
    /// <summary>
    /// The changes that turn the remote tree into this snapshot: add for a path the remote lacks, update for one with another blob id, delete
    /// for a remote file under the folder that the snapshot lacks. Nothing outside the owned paths is ever produced: a remote file elsewhere
    /// (even when <paramref name="remoteTree"/> lists the whole repository) is ignored. In ordinal path order, so the same input gives the same list.
    /// </summary>
    /// <param name="remoteTree">Path to Git blob sha1 (<see cref="IGitHostClient.TreeAsync"/>).</param>
    public IReadOnlyList<GitChange> Changes(IReadOnlyDictionary<string, string> remoteTree)
    {
        ArgumentNullException.ThrowIfNull(remoteTree);
        var changes = new List<GitChange>();
        foreach (var (path, content) in Files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            if (!remoteTree.TryGetValue(path, out var sha)) changes.Add(GitChange.Add(path, content));
            else if (!string.Equals(sha, GitBlob.Sha1(content), StringComparison.OrdinalIgnoreCase)) changes.Add(GitChange.Update(path, content));
        }
        if (Folder.Length > 0)
        {
            var prefix = Folder + "/";
            foreach (var path in remoteTree.Keys.Where(p => p.StartsWith(prefix, StringComparison.Ordinal) && !Files.ContainsKey(p) && KeepRemote?.Contains(p) != true).Order(StringComparer.Ordinal))
                changes.Add(GitChange.Delete(path));
        }
        return changes.OrderBy(c => c.Path, StringComparer.Ordinal).ToList();
    }
}
