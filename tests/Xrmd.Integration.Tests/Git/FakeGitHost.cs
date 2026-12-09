using System.Security.Cryptography;
using System.Text;
using Xrmd.Admin.Git;
using Xrmd.Admin.Git.Hosts;

namespace Xrmd.Integration.Tests.Git;

/// <summary>
/// An in-memory Git host for the session and worker tests (plan X.17b): branches point to commits, a commit holds a whole tree (path to blob sha) and
/// its parent, blobs are content-addressed with the Git blob id. Like the real clients it never merges: it has no member that does, and a pull request
/// is only recorded. Switches: <see cref="ProtectedFlag"/> (what <c>IsProtectedAsync</c> answers), <see cref="Down"/> (every call throws
/// <see cref="GitHostUnavailableException"/>), <see cref="AuthRefused"/> (every call throws <see cref="GitHostAuthException"/>).
/// Tests reuse it; the commit sha is the SHA-1 of parent, tree and message, so the same content gives the same sha.
/// </summary>
public sealed class FakeGitHost : IGitHostClient
{
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _branches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FakeCommit> _commits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _blobs = new(StringComparer.Ordinal);

    public sealed record FakeCommit(string Sha, string? Parent, IReadOnlyDictionary<string, string> Tree, string Message, string AuthorName, string AuthorEmail);

    public sealed record FakePullRequest(string Source, string Target, string Title, string Body, Uri Url)
    {
        /// <summary>A pull request a person closed or merged on the host (a test sets it).</summary>
        public bool Closed { get; set; }
    }

    /// <summary>What <see cref="IsProtectedAsync"/> answers: true, false, or null (the host cannot tell).</summary>
    public bool? ProtectedFlag { get; set; } = true;

    /// <summary>What <see cref="RequiredChecksAsync"/> answers: the required check names, or null (the host cannot tell).</summary>
    public IReadOnlyList<string>? RequiredChecks { get; set; } = [];

    /// <summary>When true every call throws <see cref="GitHostUnavailableException"/>.</summary>
    public bool Down { get; set; }

    /// <summary>When true every call throws <see cref="GitHostAuthException"/>.</summary>
    public bool AuthRefused { get; set; }

    public List<FakePullRequest> PullRequests { get; } = [];

    /// <summary>Every commit made through <see cref="CommitAsync"/>, in order.</summary>
    public List<GitCommitRequest> CommitRequests { get; } = [];

    public FakeGitHost(string mainBranch = "main", IReadOnlyDictionary<string, byte[]>? files = null)
    {
        Seed(mainBranch, files ?? new Dictionary<string, byte[]> { ["README.md"] = Encoding.UTF8.GetBytes("# repo\n") });
    }

    /// <summary>Creates (or moves) <paramref name="branch"/> on a new root commit holding <paramref name="files"/>; returns the commit sha.</summary>
    public string Seed(string branch, IReadOnlyDictionary<string, byte[]> files)
    {
        lock (_gate)
        {
            var sha = AddCommit(null, files.ToDictionary(f => f.Key, f => Store(f.Value)), "seed", "seed", "seed@example.invalid");
            _branches[branch] = sha;
            return sha;
        }
    }

    /// <summary>A push by someone else: a commit on top of the head of <paramref name="branch"/> that sets or deletes (null) the given files.</summary>
    public string ForeignPush(string branch, IReadOnlyDictionary<string, byte[]?> changes, string message = "foreign")
    {
        lock (_gate)
        {
            var head = _branches[branch];
            var tree = new Dictionary<string, string>(_commits[head].Tree);
            foreach (var (path, content) in changes)
            {
                if (content is null) tree.Remove(path);
                else tree[path] = Store(content);
            }
            var sha = AddCommit(head, tree, message, "someone", "someone@example.invalid");
            _branches[branch] = sha;
            return sha;
        }
    }

    public string? Head(string branch)
    {
        lock (_gate) return _branches.TryGetValue(branch, out var sha) ? sha : null;
    }

    public IReadOnlyList<string> Branches()
    {
        lock (_gate) return [.. _branches.Keys.OrderBy(b => b, StringComparer.Ordinal)];
    }

    public FakeCommit Commit(string sha)
    {
        lock (_gate) return _commits[sha];
    }

    /// <summary>The files (path to content) at the head of <paramref name="branch"/>.</summary>
    public IReadOnlyDictionary<string, byte[]> Files(string branch)
    {
        lock (_gate) return _commits[_branches[branch]].Tree.ToDictionary(t => t.Key, t => _blobs[t.Value]);
    }

    // ---- IGitHostClient ------------------------------------------------------------------------------------------------------

    public Task<string?> BranchHeadAsync(string branch, CancellationToken ct)
    {
        Check();
        return Task.FromResult(Head(branch));
    }

    public Task<IReadOnlyDictionary<string, string>> TreeAsync(string commitSha, string pathPrefix, CancellationToken ct)
    {
        Check();
        lock (_gate)
        {
            var prefix = pathPrefix.Trim('/');
            var tree = _commits.TryGetValue(commitSha, out var c) ? c.Tree : new Dictionary<string, string>();
            IReadOnlyDictionary<string, string> result = tree
                .Where(t => prefix.Length == 0 || t.Key == prefix || t.Key.StartsWith(prefix + "/", StringComparison.Ordinal))
                .ToDictionary(t => t.Key, t => t.Value);
            return Task.FromResult(result);
        }
    }

    public Task<byte[]> ReadFileAsync(string commitSha, string path, CancellationToken ct)
    {
        Check();
        lock (_gate)
        {
            if (!_commits.TryGetValue(commitSha, out var c) || !c.Tree.TryGetValue(path, out var blob))
                throw new GitHostRequestException($"404: {path} not found at {commitSha}.");
            return Task.FromResult(_blobs[blob]);
        }
    }

    public Task CreateBranchAsync(string branch, string fromSha, CancellationToken ct)
    {
        Check();
        lock (_gate)
        {
            if (_branches.ContainsKey(branch)) throw new GitHostConflictException($"The branch '{branch}' exists already.");
            if (!_commits.ContainsKey(fromSha)) throw new GitHostRequestException($"The commit {fromSha} does not exist.");
            _branches[branch] = fromSha;
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Runs at the start of <see cref="CommitAsync"/>, before the head check: a test can make a change, push as someone else (a race) or throw
    /// (an error of the host) there. One-shot hooks clear themselves.
    /// </summary>
    public Func<GitCommitRequest, CancellationToken, Task>? BeforeCommit { get; set; }

    /// <summary>
    /// Runs at the end of <see cref="CommitAsync"/>, after the branch moved to the new commit (its sha is passed): a test can throw there to lose the
    /// answer of a push the host applied, or stop the worker. One-shot hooks clear themselves.
    /// </summary>
    public Func<GitCommitRequest, string, CancellationToken, Task>? AfterCommit { get; set; }

    public async Task<string> CommitAsync(GitCommitRequest request, CancellationToken ct)
    {
        Check();
        if (BeforeCommit is { } hook) await hook(request, ct);
        var sha = CommitLocked(request);
        if (AfterCommit is { } after) await after(request, sha, ct);
        return sha;
    }

    private string CommitLocked(GitCommitRequest request)
    {
        lock (_gate)
        {
            if (!_branches.TryGetValue(request.Branch, out var head)) throw new GitHostRequestException($"The branch '{request.Branch}' does not exist.");
            if (head != request.ExpectedParentSha) throw new GitHostConflictException($"The branch '{request.Branch}' moved: expected {request.ExpectedParentSha}, found {head}.");
            var tree = new Dictionary<string, string>(_commits[head].Tree);
            foreach (var change in request.Changes)
            {
                if (change.Kind == GitChangeKind.Delete) tree.Remove(change.Path);
                else tree[change.Path] = Store(change.Content ?? []);
            }
            var sha = AddCommit(head, tree, request.Message, request.AuthorName, request.AuthorEmail);
            _branches[request.Branch] = sha;
            CommitRequests.Add(request);
            return sha;
        }
    }

    /// <summary>Runs at the start of <see cref="OpenPullRequestAsync"/>: a test can throw there (an error of the host). One-shot hooks clear themselves.</summary>
    public Action? BeforeOpenPullRequest { get; set; }

    /// <summary>When set, makes the URL of the n-th pull request (1-based) instead of the default one.</summary>
    public Func<int, Uri>? PullRequestUrl { get; set; }

    public Task<Uri> OpenPullRequestAsync(string sourceBranch, string targetBranch, string title, string body, CancellationToken ct)
    {
        Check();
        BeforeOpenPullRequest?.Invoke();
        lock (_gate)
        {
            if (!_branches.ContainsKey(sourceBranch) || !_branches.ContainsKey(targetBranch)) throw new GitHostRequestException("A branch of the pull request does not exist.");
            var url = PullRequestUrl?.Invoke(PullRequests.Count + 1) ?? new Uri($"https://fake.example.invalid/pull/{PullRequests.Count + 1}");
            PullRequests.Add(new FakePullRequest(sourceBranch, targetBranch, title, body, url));
            return Task.FromResult(url);
        }
    }

    /// <summary>How many times <see cref="RequiredChecksAsync"/> was called (also when the host is down).</summary>
    public int RequiredChecksCalls => Volatile.Read(ref _requiredChecksCalls);

    private int _requiredChecksCalls;

    public Task<IReadOnlyList<string>?> RequiredChecksAsync(string branch, CancellationToken ct)
    {
        Interlocked.Increment(ref _requiredChecksCalls);
        Check();
        return Task.FromResult(RequiredChecks);
    }

    public Task<Uri?> FindOpenPullRequestAsync(string sourceBranch, string targetBranch, CancellationToken ct)
    {
        Check();
        lock (_gate) return Task.FromResult(PullRequests.FirstOrDefault(p => p.Source == sourceBranch && p.Target == targetBranch && !p.Closed)?.Url);
    }

    public Task<(Uri Url, string TargetBranch)?> FindOpenPullRequestFromAsync(string sourceBranch, CancellationToken ct)
    {
        Check();
        lock (_gate)
            return Task.FromResult(PullRequests.FirstOrDefault(p => p.Source == sourceBranch && !p.Closed) is { } pr ? ((Uri, string)?)(pr.Url, pr.Target) : null);
    }

    /// <summary>Removes a branch (a closed proposal's branch deleted on the host).</summary>
    public void DeleteBranch(string branch)
    {
        lock (_gate) _branches.Remove(branch);
    }

    public Task<bool?> IsProtectedAsync(string branch, CancellationToken ct)
    {
        Check();
        return Task.FromResult(ProtectedFlag);
    }

    // ---- internals -----------------------------------------------------------------------------------------------------------

    private void Check()
    {
        if (Down) throw new GitHostUnavailableException("The fake host is down.");
        if (AuthRefused) throw new GitHostAuthException("The fake host refused the credential.");
    }

    private string Store(byte[] content)
    {
        var sha = GitBlob.Sha1(content);
        _blobs[sha] = content;
        return sha;
    }

    private string AddCommit(string? parent, IReadOnlyDictionary<string, string> tree, string message, string author, string email)
    {
        var text = new StringBuilder().Append(parent).Append('\n');
        foreach (var (path, blob) in tree.OrderBy(t => t.Key, StringComparer.Ordinal)) text.Append(path).Append('=').Append(blob).Append('\n');
        text.Append(message).Append('\n').Append(author).Append(email);
        var sha = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        _commits[sha] = new FakeCommit(sha, parent, new Dictionary<string, string>(tree), message, author, email);
        return sha;
    }
}

/// <summary>The test seam: every binding gets the same <see cref="FakeGitHost"/> (the credential source is never asked).</summary>
public sealed class FakeGitHostProvider(FakeGitHost host) : IGitHostClientProvider
{
    public FakeGitHost Host { get; } = host;

    public IGitHostClient Create(GitBinding binding, IGitCredentialSource credential) => Host;
}
