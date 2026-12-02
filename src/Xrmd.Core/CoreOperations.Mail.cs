using Xrmd.Model.Messages;
using Xrmd.Pipeline;

namespace Xrmd.Core;

/// <summary>
/// S.2e4c2 (Decision 4): SendEmail and GetTrackingTokenEmail on the model request (plans 2.11 and 4.1b). The core reads their
/// parameters as model values and answers a model <see cref="Response"/>; the SDK boundary (<c>CoreSdkBoundary</c>) pairs it with
/// today's typed SDK response.
/// </summary>
public sealed partial class CoreOperations
{
    /// <summary>The mail messages answered by <see cref="ExecuteMailAsync"/> (canonical case).</summary>
    private static readonly HashSet<string> MailMessages = new(StringComparer.Ordinal)
    {
        EmailMessages.SendEmail, EmailMessages.GetTrackingTokenEmail,
    };

    /// <summary>
    /// Stage 30 of SendEmail (<see cref="Core.EmailMessages.ExecuteAsync"/>) and GetTrackingTokenEmail
    /// (<see cref="Core.EmailMessages.GetTrackingTokenAsync"/>), named <paramref name="canonicalName"/>, reading the parameters from
    /// <c>request.Parameters</c> (the plug-ins' <c>InputParameters</c>) as they are after the pre-operation stages. The checks run in the
    /// SDK handler's order: server values first, then the message's own, with today's texts.
    /// </summary>
    /// <exception cref="InvalidOperationException">Server values (written on a Create only).</exception>
    /// <exception cref="Errors.XrmdFaultException">400 for a missing parameter, plus the faults of the operation.</exception>
    private async Task<Response> ExecuteMailAsync(Request request, string canonicalName, CoreCall call, CancellationToken ct)
    {
        if (call.ServerSetValues is not null)
            throw new InvalidOperationException($"Server values are written on a Create only, not on '{request.Name}'.");
        return canonicalName switch
        {
            EmailMessages.SendEmail => await EmailMessages.ExecuteAsync(request, call.Caller, call.Session, ct),
            EmailMessages.GetTrackingTokenEmail => await Core.EmailMessages.GetTrackingTokenAsync(request, call.Session, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(canonicalName), canonicalName, "Not a mail message."),
        };
    }
}
