using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;

namespace Xrmd.Core;

/// <summary>
/// #131, ruling Z5: <c>LocalTimeFromUtcTime</c> (<c>TimeZoneCode</c>, <c>UtcTime</c> → <c>LocalTime</c>) and
/// <c>UtcTimeFromLocalTime</c> (<c>TimeZoneCode</c>, <c>LocalTime</c> → <c>UtcTime</c>), computed with <see cref="TimeZoneCatalog"/>
/// outside the pipeline (Dataverse marks neither as an event). The caller must be an organization member (the service checks it).
/// <para>
/// S.2f6c4b (Decision 2): a partial class in two parts. This part names no SDK type and holds the body on the model request
/// (<see cref="Execute(Request)"/>); the SDK twin (<c>Sdk/TimeZoneMessages.Sdk.cs</c>) reads the SDK request in and answers today's typed
/// response.
/// </para>
/// </summary>
public static partial class TimeZoneMessages
{
    public const string LocalTimeFromUtcTime = "LocalTimeFromUtcTime";
    public const string UtcTimeFromLocalTime = "UtcTimeFromLocalTime";

    /// <summary>True for one of the two messages.</summary>
    public static bool IsTimeZoneMessage(string? name) => name is LocalTimeFromUtcTime or UtcTimeFromLocalTime;

    /// <summary>
    /// Runs <paramref name="request"/> on the model (S.2f6c4b, Decision 2): the response is named after the message and holds its one
    /// result, the local time with an unspecified kind (<c>LocalTime</c>), the UTC time with kind UTC (<c>UtcTime</c>).
    /// </summary>
    /// <exception cref="XrmdFaultException">400 for a missing or invalid parameter, or a code that is not a time zone code.</exception>
    public static Response Execute(Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var code = request.Parameters.TryGetValue("TimeZoneCode", out var value) && value is int number
            ? number
            : throw Missing(request.Name, "TimeZoneCode");
        if (request.Name == LocalTimeFromUtcTime)
        {
            var utc = Time(request, "UtcTime");
            return new Response { Name = LocalTimeFromUtcTime, Results = { ["LocalTime"] = TimeZoneCatalog.LocalFromUtc(code, utc) } };
        }
        var local = Time(request, "LocalTime");
        return new Response { Name = UtcTimeFromLocalTime, Results = { ["UtcTime"] = TimeZoneCatalog.UtcFromLocal(code, local) } };
    }

    private static DateTime Time(Request request, string name) =>
        request.Parameters.TryGetValue(name, out var value) && value is DateTime time ? time : throw Missing(request.Name, name);

    private static XrmdFaultException Missing(string? request, string parameter) =>
        XrmdFaultException.InvalidArgument($"Required parameter '{parameter}' of request '{request}' is missing or invalid.");
}
