namespace Xrmd.Abstractions;

/// <summary>Who changes components, as the Git edit session lock sees it (plan X.17c).</summary>
public enum GitCallerKind
{
    /// <summary>A user (or nobody yet: the caller of a request before it is resolved).</summary>
    User,

    /// <summary>The commit worker of the edit sessions: it reads the organization for its snapshots and is never refused.</summary>
    Worker,

    /// <summary>
    /// The cancel of one edit session (<see cref="GitCallerScope.CancelledSessionId"/>): its own import and removals restore that session's
    /// solution and are not refused by that session's lock. Every other session that holds a changed component is checked as for the caller.
    /// </summary>
    Cancel,
}

/// <summary>
/// The ambient caller of the Git edit session lock (plan X.17c): the flow-local answer to "who makes this component change", read by the
/// change hook (<see cref="IGitChangeSink"/>), which refuses a change of a component of a locked solution by anyone but the session owner, the
/// commit worker and the cancel of that session. A flag of the flow only: nothing a request carries can set it.
/// </summary>
/// <remarks>
/// A request opens a scope with <see cref="BeginRequest"/> before its endpoint runs; the caller resolution of the request
/// (<c>CallerResolver</c>) fills it with <see cref="CallerResolved"/>, so every change the request makes afterwards, however deep, carries the
/// caller. A background flow names itself with <see cref="Begin"/>. Without a scope (a system job, an import outside a request) the caller is
/// none: such a change is refused for the components of a locked solution.
/// </remarks>
public static class GitCallerScope
{
    private static readonly AsyncLocal<Frame?> Current = new();

    /// <summary>The caller of the current flow: its user id (null when none or not resolved yet) and kind; null outside any scope.</summary>
    public static (Guid? CallerId, GitCallerKind Kind)? Caller => Current.Value is { } frame ? (frame.CallerId, frame.Kind) : null;

    /// <summary>The session a <see cref="GitCallerKind.Cancel"/> flow cancels; null for any other flow (and outside any scope).</summary>
    public static Guid? CancelledSessionId => Current.Value is { Kind: GitCallerKind.Cancel } frame ? frame.SessionId : null;

    /// <summary>
    /// Names the caller of the current flow until the result is disposed; the previous scope comes back then. A <see cref="GitCallerKind.Cancel"/>
    /// flow names the session it cancels with <paramref name="sessionId"/>: only that session's lock lets it through (none without it).
    /// </summary>
    public static IDisposable Begin(Guid? callerId, GitCallerKind kind, Guid? sessionId = null)
    {
        var previous = Current.Value;
        Current.Value = new Frame(callerId, kind, open: false) { SessionId = kind == GitCallerKind.Cancel ? sessionId : null };
        return new Scope(previous);
    }

    /// <summary>
    /// Opens the scope of a request: a user scope whose caller is filled once, by <see cref="CallerResolved"/>, when the request resolves it.
    /// Inside a scope named by <see cref="Begin"/> (the worker, the cancel) nothing changes: the named caller stays the caller of the flow.
    /// </summary>
    public static IDisposable BeginRequest()
    {
        var previous = Current.Value;
        if (previous is { Open: false }) return new Scope(previous);
        Current.Value = new Frame(null, GitCallerKind.User, open: true);
        return new Scope(previous);
    }

    /// <summary>
    /// The request's caller is <paramref name="userId"/>: fills the scope of <see cref="BeginRequest"/> when it is still empty. Does nothing
    /// outside such a scope or once it is filled (the first caller a request resolves is its caller).
    /// </summary>
    public static void CallerResolved(Guid userId)
    {
        if (Current.Value is { Open: true, CallerId: null } frame) frame.CallerId = userId;
    }

    private sealed class Frame(Guid? callerId, GitCallerKind kind, bool open)
    {
        public Guid? CallerId { get; set; } = callerId;
        public GitCallerKind Kind { get; } = kind;
        public bool Open { get; } = open;
        public Guid? SessionId { get; init; }
    }

    private sealed class Scope(Frame? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
