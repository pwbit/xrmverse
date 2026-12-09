namespace Xrmd.Admin.Git.Hosts;

/// <summary>
/// The Git operations an edit session needs from a host (plan X.17b), host-neutral and REST only (no git binary, no git library).
/// One instance serves one binding. There is deliberately no member that merges, completes or approves a pull request: a person does that
/// on the host.
/// Worker contract: <see cref="GitHostUnavailableException"/> is retried with backoff; <see cref="GitHostAuthException"/>, <see cref="GitHostRequestException"/>
/// and <see cref="GitHostConflictException"/> (including <see cref="GitHostForeignPushException"/>) are never retried.
/// </summary>
public interface IGitHostClient
{
    /// <summary>The head commit of <paramref name="branch"/>, or null when the branch does not exist.</summary>
    Task<string?> BranchHeadAsync(string branch, CancellationToken ct);

    /// <summary>Repository-relative paths (forward slashes) under <paramref name="pathPrefix"/> (empty = whole tree) mapped to Git blob sha1s at <paramref name="commitSha"/>.</summary>
    Task<IReadOnlyDictionary<string, string>> TreeAsync(string commitSha, string pathPrefix, CancellationToken ct);

    /// <summary>The content of <paramref name="path"/> at <paramref name="commitSha"/>.</summary>
    Task<byte[]> ReadFileAsync(string commitSha, string path, CancellationToken ct);

    /// <summary>Creates <paramref name="branch"/> at <paramref name="fromSha"/>. <see cref="GitHostConflictException"/> when it exists already.</summary>
    Task CreateBranchAsync(string branch, string fromSha, CancellationToken ct);

    /// <summary>
    /// Commits the changes on top of <see cref="GitCommitRequest.ExpectedParentSha"/> and moves the branch (never forced) to the new commit,
    /// whose sha is returned. <see cref="GitHostConflictException"/> when the branch head is not the expected parent.
    /// </summary>
    Task<string> CommitAsync(GitCommitRequest request, CancellationToken ct);

    /// <summary>Opens a pull request (merge request) and returns its web URL. Never merges it.</summary>
    Task<Uri> OpenPullRequestAsync(string sourceBranch, string targetBranch, string title, string body, CancellationToken ct);

    /// <summary>Whether the branch is protected on the host; null when the host cannot tell.</summary>
    Task<bool?> IsProtectedAsync(string branch, CancellationToken ct);

    /// <summary>
    /// The names of the checks the host requires before something is merged into <paramref name="branch"/> (plan X.17c): on GitHub the required status check
    /// contexts (branch protection and rulesets), on Azure DevOps the display names of the enabled, blocking build-validation policies that cover the branch,
    /// an empty list when nothing is required. Null when the host cannot tell (GitLab, or a credential that may not read the protection).
    /// </summary>
    Task<IReadOnlyList<string>?> RequiredChecksAsync(string branch, CancellationToken ct);

    /// <summary>The web URL of an open pull request (merge request) from <paramref name="sourceBranch"/> to <paramref name="targetBranch"/>, or null when there is none.</summary>
    Task<Uri?> FindOpenPullRequestAsync(string sourceBranch, string targetBranch, CancellationToken ct);

    /// <summary>
    /// An open pull request (merge request) from <paramref name="sourceBranch"/> to any branch: its web URL and its target branch, or null when there
    /// is none. When there are several, which one is answered is the host's choice.
    /// </summary>
    Task<(Uri Url, string TargetBranch)?> FindOpenPullRequestFromAsync(string sourceBranch, CancellationToken ct);
}

/// <summary>What a <see cref="GitChange"/> does to its path.</summary>
public enum GitChangeKind
{
    Add,
    Update,
    Delete,
}

/// <summary>One file change: the repository-relative path (forward slashes) and, for add and update, the new content.</summary>
public sealed record GitChange(GitChangeKind Kind, string Path, byte[]? Content)
{
    public static GitChange Add(string path, byte[] content) => new(GitChangeKind.Add, path, content);
    public static GitChange Update(string path, byte[] content) => new(GitChangeKind.Update, path, content);
    public static GitChange Delete(string path) => new(GitChangeKind.Delete, path, null);
}

/// <summary>A commit on <paramref name="Branch"/> on top of <paramref name="ExpectedParentSha"/>.</summary>
public sealed record GitCommitRequest(
    string Branch,
    string ExpectedParentSha,
    IReadOnlyList<GitChange> Changes,
    string Message,
    string AuthorName,
    string AuthorEmail);

/// <summary>The host cannot be reached or failed: network error, timeout, 5xx, 429, or an answer that is not usable. Retry later.</summary>
public class GitHostUnavailableException(string message) : Exception(message);

/// <summary>
/// The host refused the credential (401, 403) or cannot find the repository for it (404 on the repository itself or on a token request: "repository not
/// found or not accessible"). The worker does not retry: the row is <c>failed</c> until the credential is changed.
/// </summary>
public class GitHostAuthException(string message) : Exception(message);

/// <summary>The request cannot be honoured on the current state of the repository: stale parent, existing or missing branch, existing pull request.</summary>
public class GitHostConflictException(string message) : Exception(message);

/// <summary>
/// The host refused the request itself (400, or a 422 that is not a stale parent): retrying the same request cannot succeed. The message is the
/// status and a fixed text. The worker does not retry; the row fails with that message.
/// </summary>
public class GitHostRequestException(string message) : Exception(message);

/// <summary>
/// The commit <b>was created</b> but its parent is not the expected one: a foreign push raced in between the head check and the commit on a host
/// without an expected-parent guard (GitLab). <see cref="CommitSha"/> is the new head. The caller logs a <c>pushFailed</c> event and fails the row.
/// </summary>
public sealed class GitHostForeignPushException(string message, string commitSha) : GitHostConflictException(message)
{
    public string CommitSha { get; } = commitSha;
}
