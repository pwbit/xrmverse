namespace Xrmd.Abstractions;

/// <summary>
/// The hook of the Git edit sessions (plan X.17b) in the component bookkeeping: <c>SolutionComponentTracker</c> tells the sink, on the
/// caller's own session and so in the transaction of the change, that a component was added to a solution, removed from it or changed. The
/// platform defines the interface here because <c>Xrmd.Solution</c> cannot reference <c>Xrmd.Admin</c>, which implements it; a server without
/// the implementation registered tracks components exactly as before.
/// </summary>
public interface IGitChangeSink
{
    /// <summary>
    /// The component (<paramref name="componentType"/>, <paramref name="objectId"/>) was added to a solution, removed from one (called before the
    /// row goes, so the solution is still found) or changed. A component of a solution with an active edit session queues a commit for it
    /// (one pending commit per session at most); anything else does nothing. A component of a solution with an open edit session changed by
    /// anyone but the session owner, the commit worker or the cancel of that session (<see cref="GitCallerScope"/>) is refused (409) before anything is queued
    /// (plan X.17c): the caller's transaction must roll back.
    /// </summary>
    Task ComponentChangedAsync(DataSession session, int componentType, Guid objectId, CancellationToken ct);

    /// <summary>
    /// The components with these object ids (any type) were deleted and leave every solution (called before their rows go): as
    /// <see cref="ComponentChangedAsync"/> for each. <paramref name="parentTables"/> names the tables the deleted components belonged to (a column,
    /// relationship, view, form or chart), read before the delete: a solution holding one of those tables is changed too.
    /// </summary>
    Task ComponentsDeletedAsync(DataSession session, IReadOnlyCollection<Guid> objectIds, CancellationToken ct, IReadOnlyCollection<string>? parentTables = null);

    /// <summary>
    /// Before an import writes anything (plan X.17c): refuses (409) the import of the solution <paramref name="solutionUniqueName"/> when it, a
    /// component with one of <paramref name="objectIds"/> or one of the <paramref name="tables"/> (logical names) belongs to a solution with an
    /// open edit session of someone else than the caller (the commit worker passes; the cancel of a session passes that session only).
    /// </summary>
    Task DemandImportAllowedAsync(DataSession session, string solutionUniqueName, IReadOnlyCollection<Guid> objectIds, IReadOnlyCollection<string> tables,
        CancellationToken ct);
}
