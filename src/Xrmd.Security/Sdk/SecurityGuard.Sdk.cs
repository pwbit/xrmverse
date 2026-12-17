using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;

namespace Xrmd.Security;

// The SDK twin of DemandAccessAsync went with its last caller, the workflows, which call the model member (S.2h1d, Decision 11).
// (S.2e3c2a, Decision 5): the pipeline crosses its request itself and runs the guard on the model request through the crossing form below.

public sealed partial class SecurityGuard
{
    /// <summary>
    /// <see cref="AuthorizeAsync(Request, Caller, DataSession, CancellationToken)"/> on the model request <paramref name="request"/> that
    /// <paramref name="mirror"/> read in (the pipeline's crossing, Decision 5), which then writes what the guard changed out into its SDK
    /// twin: once after a check that changed it (a field share Create, whose Target gets <c>objectid</c>, <c>objecttypecode</c> and the
    /// access flags), and on a refusal of a request the guard may have changed before refusing it (ruling 4a: a field share refused after
    /// its Target was filled leaves the caller's Target filled, as the guard did on the SDK request). Nothing is written otherwise.
    /// </summary>
    /// <exception cref="XrmdFaultException">As the model member.</exception>
    /// <exception cref="InvalidOperationException">As the model member.</exception>
    public async Task AuthorizeAsync(Request request, SdkMirror mirror, Caller caller, DataSession session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(mirror);
        bool changed;
        try
        {
            changed = await AuthorizeAsync(request, caller, session, ct);
        }
        catch (Exception) when (MayChange(request))
        {
            mirror.Out(request);
            throw;
        }
        if (changed) mirror.Out(request);
    }
}
