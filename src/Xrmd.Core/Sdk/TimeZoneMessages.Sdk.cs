using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;

namespace Xrmd.Core;

/// <summary>
/// S.2f6c4b (Decision 2): the SDK twin of <see cref="TimeZoneMessages.Execute(Xrmd.Model.Messages.Request)"/>, with today's name and
/// signature, for the callers still on the SDK (the organization service's SDK edge, so SOAP, the CLI and MCP). Transitional: removed
/// with its callers' moves.
/// </summary>
public static partial class TimeZoneMessages
{
    /// <summary>
    /// Runs <paramref name="request"/>: the request read in through a mirror, the model body, then today's typed response
    /// (<see cref="LocalTimeFromUtcTimeResponse"/> or <see cref="UtcTimeFromLocalTimeResponse"/>, named after the message, with its one
    /// result); the local time is returned with an unspecified kind, the UTC time with kind UTC.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 for a missing or invalid parameter, or a code that is not a time zone code.</exception>
    public static OrganizationResponse Execute(OrganizationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var response = Execute(new SdkMirror().In(request)!);
        if (response.Name == LocalTimeFromUtcTime)
            return new LocalTimeFromUtcTimeResponse { ResponseName = LocalTimeFromUtcTime, Results = { ["LocalTime"] = response.Results["LocalTime"] } };
        return new UtcTimeFromLocalTimeResponse { ResponseName = UtcTimeFromLocalTime, Results = { ["UtcTime"] = response.Results["UtcTime"] } };
    }
}
