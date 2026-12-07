using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;

namespace Xrmd.Core;

/// <summary>
/// The model entry of <see cref="MetadataOperations"/>, which names no SDK type (S.2f6c5b1, Decision 3). It takes PublishXml, PublishAllXml,
/// AddSolutionComponent and RemoveSolutionComponent; the SDK member reads those four in and answers through it.
/// </summary>
public sealed partial class MetadataOperations
{
    /// <summary>The metadata messages the model entry takes (S.2f6c5b1, Decision 3).</summary>
    private static readonly HashSet<string> ModelMessages =
        new(["PublishXml", "PublishAllXml", "AddSolutionComponent", "RemoveSolutionComponent"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True for a message the model entry takes: PublishXml, PublishAllXml, AddSolutionComponent or RemoveSolutionComponent, ignoring case
    /// as the metadata messages are compared (S.2f6c5b1, Decision 3).
    /// </summary>
    public static bool IsModelMessage(string? messageName) => messageName is not null && ModelMessages.Contains(messageName);

    /// <summary>
    /// Runs PublishXml, PublishAllXml, AddSolutionComponent or RemoveSolutionComponent for <paramref name="caller"/> on the model request
    /// (S.2f6c5b1, Decision 3), as the SDK member runs them: AddSolutionComponent and RemoveSolutionComponent in
    /// <paramref name="session"/> when given and in a transaction of their own otherwise; publishing reloads the metadata cache when no
    /// session is given. The response is named as the canonical message; the component messages answer <c>id</c>, the
    /// <c>solutioncomponentid</c>.
    /// </summary>
    /// <exception cref="XrmdFaultException">403 PrivilegeDenied; 400 for a missing or invalid parameter, a managed solution or a removal
    /// from <c>Default</c>; 404 for an unknown solution or component.</exception>
    /// <exception cref="InvalidOperationException">A session without a transaction.</exception>
    /// <exception cref="NotSupportedException">Any other message.</exception>
    public async Task<Response> ExecuteAsync(Request request, Caller caller, DataSession? session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(caller);
        if (!IsModelMessage(request.Name))
            throw new NotSupportedException(
                $"Request '{request.Name}' is not a metadata message the model entry takes yet: use the SDK member (S.2f6c5b1, Decision 3).");
        var demand = WriteMessages[request.Name!];
        if (session is { Transaction: null })
            throw new InvalidOperationException("Metadata writes need a transaction: the session has none.");

        var message = Canonical(request.Name!);
        await guard.DemandPrivilegeAsync(caller, demand.Privilege, demand.Kind, ct);
        if (message is "PublishXml" or "PublishAllXml")
        {
            // Committed metadata is already live: publishing only reloads the cache (not from inside a session).
            if (session is null) await store.LoadAsync(ct);
            return new Response { Name = message };
        }

        // Awaited as the SDK member awaited it before these names moved here (S.2f6c5b1, Decision 3).
        await guard.IsAdministratorAsync(caller, ct);
        var components = new SolutionComponentMessages(store, tracker);
        if (session is not null) return await components.ExecuteAsync(request, session, ct);
        return await InOwnSessionAsync((own, token) => components.ExecuteAsync(request, own, token), ct);
    }
}
