using System.Globalization;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;

namespace Xrmd.Core.Tests;

/// <summary>
/// S.2f6c4b (Decision 2): the model twin <see cref="TimeZoneMessages.Execute(ModelRequest)"/> and the SDK shim
/// <see cref="SdkTimeZoneMessages.Execute(OrganizationRequest)"/> answer and refuse as a written-out copy of the SDK body they replace
/// (<see cref="TodaysExecute"/>), for both messages, the codes and times of the Web API probes and each <see cref="DateTimeKind"/>.
/// </summary>
public class TimeZoneTwinTests
{
    /// <summary>The codes and times of <c>WebApiFunctionProbeTests</c>: both sides of the date line, the daylight-saving changes.</summary>
    private static readonly (int Code, string Utc)[] Times =
    [
        (0, "2023-06-15T12:00:00Z"), (1, "2023-06-15T12:00:00Z"), (300, "2023-06-15T12:00:00Z"),
        (110, "2023-03-26T00:59:59Z"), (110, "2023-03-26T01:00:00Z"), (110, "2023-03-26T01:30:00Z"), (110, "2023-03-26T02:30:00Z"),
        (110, "2023-10-29T00:59:59Z"), (110, "2023-10-29T01:00:00Z"), (110, "2023-10-29T02:30:00Z"),
        (35, "2023-03-12T07:00:00Z"), (35, "2023-03-12T06:59:59Z"), (35, "2023-11-05T06:00:00Z"), (35, "2023-11-05T05:59:59Z"),
        (255, "2023-04-01T15:59:59Z"), (255, "2023-04-01T16:00:00Z"), (255, "2023-09-30T16:00:00Z"), (255, "2023-09-30T15:59:59Z"),
        (4, "2023-06-15T12:00:00.999Z"),
    ];

    private static readonly string[] Names = [TimeZoneMessages.LocalTimeFromUtcTime, TimeZoneMessages.UtcTimeFromLocalTime];

    private static string TimeParameter(string name) => name == TimeZoneMessages.LocalTimeFromUtcTime ? "UtcTime" : "LocalTime";

    private static OrganizationRequest Plain(string name, params (string Key, object? Value)[] parameters)
    {
        var request = new OrganizationRequest(name);
        foreach (var (key, value) in parameters) request[key] = value;
        return request;
    }

    /// <summary>Every valid input: each name, code and time, each <see cref="DateTimeKind"/>.</summary>
    private static IEnumerable<(string Label, OrganizationRequest Request)> Inputs()
    {
        foreach (var name in Names)
            foreach (var (code, utc) in Times)
            {
                var instant = DateTime.Parse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                foreach (var kind in new[] { DateTimeKind.Utc, DateTimeKind.Unspecified, DateTimeKind.Local })
                {
                    var time = kind == DateTimeKind.Local ? instant.ToLocalTime() : DateTime.SpecifyKind(instant, kind);
                    yield return ($"{name} {code} {utc} {kind}", Plain(name, ("TimeZoneCode", code), (TimeParameter(name), time)));
                }
                yield return ($"{name} {code} {utc} with an unknown parameter",
                    Plain(name, ("TimeZoneCode", code), (TimeParameter(name), instant), ("Foo", 1)));
                yield return ($"{name} {code} {utc} the time first", Plain(name, (TimeParameter(name), instant), ("TimeZoneCode", code)));
            }
        yield return ("LocalTimeFromUtcTime typed", new LocalTimeFromUtcTimeRequest
            { TimeZoneCode = 110, UtcTime = new DateTime(2023, 3, 26, 1, 30, 0, DateTimeKind.Utc) });
        yield return ("UtcTimeFromLocalTime typed", new UtcTimeFromLocalTimeRequest
            { TimeZoneCode = 110, LocalTime = new DateTime(2023, 3, 26, 2, 30, 0, DateTimeKind.Unspecified) });
    }

    /// <summary>
    /// The shim (given the request as it is, typed or plain) and the copy of today's body give the same response type, <c>ResponseName</c>, result key, value and kind; the model twin
    /// of the request read in gives the same name, key, value and kind (S.2f6c4b, Decision 2).
    /// </summary>
    [Fact]
    public void Time_zone_twins_agree()
    {
        var count = 0;
        foreach (var (label, request) in Inputs())
        {
            var today = TodaysExecute(Copy(request));
            var shim = SdkTimeZoneMessages.Execute(request);
            shim.GetType().Should().Be(today.GetType(), label);
            shim.ResponseName.Should().Be(today.ResponseName, label);
            shim.Results.Keys.Should().Equal(today.Results.Keys, label);
            var key = today.Results.Keys.Single();
            var expected = (DateTime)today.Results[key];
            ((DateTime)shim.Results[key]).Should().Be(expected, label);
            ((DateTime)shim.Results[key]).Kind.Should().Be(expected.Kind, label);

            ModelResponse model = TimeZoneMessages.Execute(new SdkMirror().In(request)!);
            model.Name.Should().Be(today.ResponseName, label);
            model.Results.Keys.Should().Equal([key], label);
            model.Results[key].Should().BeOfType<DateTime>(label);
            ((DateTime)model.Results[key]!).Should().Be(expected, label);
            ((DateTime)model.Results[key]!).Kind.Should().Be(expected.Kind, label);
            count++;
        }
        count.Should().Be(2 * Times.Length * 5 + 2, "every input ran");
    }

    /// <summary>
    /// A null request, a missing parameter, a null value, a value of the wrong CLR type and an unknown code: the shim, the model twin and
    /// the copy of today's body throw the same exception type with the same text (S.2f6c4b, Decision 2).
    /// </summary>
    [Fact]
    public void Time_zone_twins_refuse_alike()
    {
        Outcome(() => TodaysExecute(null!)).Should().Be(Outcome(() => SdkTimeZoneMessages.Execute((OrganizationRequest)null!)))
            .And.Be(Outcome(() => TimeZoneMessages.Execute((ModelRequest)null!))).And.StartWith(nameof(ArgumentNullException));
        var utc = new DateTime(2023, 3, 26, 1, 30, 0, DateTimeKind.Utc);
        foreach (var name in Names)
        {
            var time = TimeParameter(name);
            (string, OrganizationRequest)[] cases =
            [
                ("an unknown code", Plain(name, ("TimeZoneCode", 9999), (time, utc))),
                ("a negative code", Plain(name, ("TimeZoneCode", -1), (time, utc))),
                ("no parameter", Plain(name)),
                ("TimeZoneCode missing", Plain(name, (time, utc))),
                (time + " missing", Plain(name, ("TimeZoneCode", 110))),
                ("TimeZoneCode null", Plain(name, ("TimeZoneCode", null), (time, utc))),
                (time + " null", Plain(name, ("TimeZoneCode", 110), (time, null))),
                ("TimeZoneCode a long", Plain(name, ("TimeZoneCode", 110L), (time, utc))),
                ("TimeZoneCode a string", Plain(name, ("TimeZoneCode", "110"), (time, utc))),
                (time + " a DateTimeOffset", Plain(name, ("TimeZoneCode", 110), (time, new DateTimeOffset(utc)))),
                (time + " a string", Plain(name, ("TimeZoneCode", 110), (time, "2023-03-26T01:30:00Z"))),
                (time + " a long", Plain(name, ("TimeZoneCode", 110), (time, utc.Ticks))),
                ("the other message's time", Plain(name, ("TimeZoneCode", 110), (TimeParameter(Names.Single(n => n != name)), utc))),
            ];
            foreach (var (label, request) in cases)
            {
                var today = Outcome(() => TodaysExecute(Copy(request)));
                today.Should().StartWith(nameof(XrmdFaultException), $"{name}, {label}");
                Outcome(() => SdkTimeZoneMessages.Execute(Copy(request))).Should().Be(today, $"{name}, {label}");
                Outcome(() => TimeZoneMessages.Execute(new SdkMirror().In(Copy(request))!)).Should().Be(today, $"{name}, {label}");
            }
        }
    }

    /// <summary>A fresh request of the same name with the same parameters in the same order.</summary>
    private static OrganizationRequest Copy(OrganizationRequest request)
    {
        var copy = new OrganizationRequest(request.RequestName);
        foreach (var (key, value) in request.Parameters) copy[key] = value;
        return copy;
    }

    private static string Outcome(Action call)
    {
        try
        {
            call();
            return "no fault";
        }
        catch (XrmdFaultException fault)
        {
            return $"{nameof(XrmdFaultException)}|{fault.ErrorCode}|{fault.HttpStatus}|{fault.Message}";
        }
        catch (Exception ex)
        {
            return $"{ex.GetType().Name}|{ex.Message}";
        }
    }

    // ==== today's body, written out (the SDK member before S.2f6c4b) ==================================================================

    private static OrganizationResponse TodaysExecute(OrganizationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var code = request.Parameters.TryGetValue("TimeZoneCode", out var value) && value is int number
            ? number
            : throw TodaysMissing(request.RequestName, "TimeZoneCode");
        if (request.RequestName == TimeZoneMessages.LocalTimeFromUtcTime)
        {
            var utc = TodaysTime(request, "UtcTime");
            return new LocalTimeFromUtcTimeResponse
            {
                ResponseName = TimeZoneMessages.LocalTimeFromUtcTime, Results = { ["LocalTime"] = TimeZoneCatalog.LocalFromUtc(code, utc) },
            };
        }
        var local = TodaysTime(request, "LocalTime");
        return new UtcTimeFromLocalTimeResponse
        {
            ResponseName = TimeZoneMessages.UtcTimeFromLocalTime, Results = { ["UtcTime"] = TimeZoneCatalog.UtcFromLocal(code, local) },
        };
    }

    private static DateTime TodaysTime(OrganizationRequest request, string name) =>
        request.Parameters.TryGetValue(name, out var value) && value is DateTime time ? time : throw TodaysMissing(request.RequestName, name);

    private static XrmdFaultException TodaysMissing(string request, string parameter) =>
        XrmdFaultException.InvalidArgument($"Required parameter '{parameter}' of request '{request}' is missing or invalid.");
}
