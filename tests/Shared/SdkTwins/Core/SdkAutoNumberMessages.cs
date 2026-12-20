using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;

namespace Xrmd.Core;

/// <summary>
/// The test copy of the SDK twin of <see cref="AutoNumberMessages.ExecuteAsync(Xrmd.Model.Messages.Request, Caller, DataSession?, CancellationToken)"/>
/// (S.2i2b, Decision 5).
/// </summary>
internal static class SdkAutoNumberMessagesTestExtensions
{
    /// <summary>
    /// Runs <paramref name="request"/> for <paramref name="caller"/>, in <paramref name="session"/> when given: the request read in through a
    /// mirror, the model body, then today's typed response (<see cref="SetAutoNumberSeedResponse"/>, <see cref="GetAutoNumberSeedResponse"/>
    /// or <see cref="GetNextAutoNumberValueResponse"/>, as their constructors leave them, with the one result of a read).
    /// </summary>
    /// <exception cref="XrmdFaultException">403 PrivilegeDenied; 400 for a missing or invalid parameter, an unknown table or
    /// column, or a column without an AutoNumberFormat.</exception>
    /// <exception cref="NotSupportedException">Not an autonumber message.</exception>
    public static async Task<OrganizationResponse> ExecuteAsync(this AutoNumberMessages messages, OrganizationRequest request, Caller caller,
        DataSession? session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(caller);
        var response = await messages.ExecuteAsync(new SdkMirror().In(request)!, caller, session, ct);
        if (response.Results.TryGetValue(AutoNumberMessages.AutoNumberSeedValue, out var seed))
            return new GetAutoNumberSeedResponse { Results = { [AutoNumberMessages.AutoNumberSeedValue] = seed } };
        if (response.Results.TryGetValue(AutoNumberMessages.NextAutoNumberValue, out var next))
            return new GetNextAutoNumberValueResponse { Results = { [AutoNumberMessages.NextAutoNumberValue] = next } };
        return new SetAutoNumberSeedResponse();
    }
}
