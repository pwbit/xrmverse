using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;

namespace Xrmd.Core;

/// <summary>
/// S.2f6c5a (Decision 3): the SDK twin of <see cref="ExecuteAsync(Xrmd.Model.Messages.Request, Caller, DataSession?, CancellationToken)"/>,
/// with today's name and signature, for the callers still on the SDK (the organization service's SDK edge, so SOAP, the CLI and MCP).
/// Transitional: removed with its callers' moves.
/// </summary>
public sealed partial class AutoNumberMessages
{
    /// <summary>
    /// Runs <paramref name="request"/> for <paramref name="caller"/>, in <paramref name="session"/> when given: the request read in through a
    /// mirror, the model body, then today's typed response (<see cref="SetAutoNumberSeedResponse"/>, <see cref="GetAutoNumberSeedResponse"/>
    /// or <see cref="GetNextAutoNumberValueResponse"/>, as their constructors leave them, with the one result of a read).
    /// </summary>
    /// <exception cref="XrmdFaultException">403 PrivilegeDenied; 400 for a missing or invalid parameter, an unknown table or
    /// column, or a column without an AutoNumberFormat.</exception>
    /// <exception cref="NotSupportedException">Not an autonumber message.</exception>
    public async Task<OrganizationResponse> ExecuteAsync(OrganizationRequest request, Caller caller, DataSession? session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(caller);
        var response = await ExecuteAsync(new SdkMirror().In(request)!, caller, session, ct);
        if (response.Results.TryGetValue(AutoNumberSeedValue, out var seed))
            return new GetAutoNumberSeedResponse { Results = { [AutoNumberSeedValue] = seed } };
        if (response.Results.TryGetValue(NextAutoNumberValue, out var next))
            return new GetNextAutoNumberValueResponse { Results = { [NextAutoNumberValue] = next } };
        return new SetAutoNumberSeedResponse();
    }
}
