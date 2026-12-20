using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;

namespace Xrmd.Core;

/// <summary>
/// The test copy of the SDK twin of <see cref="TimeZoneMessages.Execute(Xrmd.Model.Messages.Request)"/> (S.2i2b, Decision 5).
/// </summary>
internal static class SdkTimeZoneMessages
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
        var response = TimeZoneMessages.Execute(new SdkMirror().In(request)!);
        if (response.Name == TimeZoneMessages.LocalTimeFromUtcTime)
            return new LocalTimeFromUtcTimeResponse { ResponseName = TimeZoneMessages.LocalTimeFromUtcTime, Results = { ["LocalTime"] = response.Results["LocalTime"] } };
        return new UtcTimeFromLocalTimeResponse { ResponseName = TimeZoneMessages.UtcTimeFromLocalTime, Results = { ["UtcTime"] = response.Results["UtcTime"] } };
    }
}
