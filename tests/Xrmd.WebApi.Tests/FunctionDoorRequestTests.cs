using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Http;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// S.2f6c4b, Decision 6: the model request each route of <c>FunctionController</c> sends through the organization service's model door
/// is the model twin of the SDK request the route built before (<see cref="SdkMessages.ToModel(OrganizationRequest)"/> of that request,
/// written here with today's SDK values): the same name, the same parameters in the same order, equal values of the same CLR types; the
/// one exception is <c>TargetFieldType</c>, whose model value is the core's <c>InitializeFrom.TargetFieldType</c>, compared by its type
/// name and its number. The builders other than <see cref="FunctionController.ParseInitializeFrom"/> are private, so they are called by
/// reflection. An input with two faults is refused with the text of the one today's parser reads first.
/// </summary>
public class FunctionDoorRequestTests
{
    private const string Ns = "Microsoft.Dynamics.CRM";

    private static Guid Fixed(int n) => Guid.Parse($"d0d0d0d0-0000-4000-8000-000f6c4b{n:D4}");

    private static readonly Guid Account = Fixed(9300), User = Fixed(9301), App = Fixed(9302), Organization = Fixed(9303);

    private static FakeStore Store()
    {
        var account = new EntityMetadata { LogicalName = "account", SchemaName = "Account", EntitySetName = "accounts" };
        account.SetAttributes([new UniqueIdentifierAttributeMetadata { LogicalName = "accountid", SchemaName = "AccountId" }]);
        var contact = new EntityMetadata { LogicalName = "contact", SchemaName = "Contact", EntitySetName = "contacts" };
        contact.SetAttributes([new UniqueIdentifierAttributeMetadata { LogicalName = "contactid", SchemaName = "ContactId" }]);
        var user = new EntityMetadata { LogicalName = "systemuser", SchemaName = "SystemUser", EntitySetName = "systemusers" };
        user.SetAttributes([new UniqueIdentifierAttributeMetadata { LogicalName = "systemuserid", SchemaName = "SystemUserId" }]);
        return new FakeStore(account, contact, user);
    }

    private static HttpRequest Http(params (string Name, string Value)[] query)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = QueryString.Create(query.Select(q => new KeyValuePair<string, string?>(q.Name, q.Value)));
        return context.Request;
    }

    /// <summary>A private static builder of <c>FunctionController</c>, called by reflection; a fault it throws is rethrown as it is.</summary>
    private static Request Builder(string name, Type[] signature, params object?[] arguments)
    {
        var method = typeof(FunctionController).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static, null, signature, null)
                     ?? throw new InvalidOperationException($"FunctionController.{name} not found");
        try
        {
            return (Request)method.Invoke(null, arguments)!;
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    // `(object)` lets this file build whatever the parser answers, so a parser that answers another type fails the cast at run time.
    private static Request Initialize(HttpRequest request, string parameters) =>
        (Request)(object)FunctionController.ParseInitializeFrom(request, Store(), parameters);

    // ---- the requests ------------------------------------------------------------------------------------------------------------

    /// <summary>One input of one builder: the builder call, and today's request, as the route built it.</summary>
    private sealed record Case(string Label, Func<Request> Build, OrganizationRequest Today);

    private static readonly string[] FieldTypes = ["All", "ValidForCreate", "ValidForUpdate", "ValidForRead"];

    private static IEnumerable<Case> InitializeCases()
    {
        var monikers = new[]
        {
            $"{{'@odata.id':'accounts({Account})'}}",
            $"{{\"@odata.id\":\"accounts({Account})\"}}",
            $"{{'@odata.id':'https://org.example.com/api/data/v9.2/accounts({Account})'}}",
            $"{{\"@odata.id\":\"https://org.example.com/api/data/v9.2/accounts({Account})\"}}",
        };
        var skips = new (string? Text, bool? Value)[] { (null, null), ("true", true), ("false", false), ("True", true), ("FALSE", false) };
        foreach (var moniker in monikers)
            for (var member = 0; member < FieldTypes.Length; member++)
                foreach (var type in new[] { $"{Ns}.TargetFieldType'{FieldTypes[member]}'", $"'{FieldTypes[member]}'" })
                    foreach (var (skipText, skip) in skips)
                    {
                        var today = new InitializeFromRequest
                        {
                            EntityMoniker = new EntityReference("account", Account), TargetEntityName = "contact", TargetFieldType = (TargetFieldType)member,
                        };
                        if (skip is { } flag) today.SkipParentalRelationshipMapping = flag;
                        var skipPart = skipText is null ? "" : $",SkipParentalRelationshipMapping={skipText}";
                        var label = $"{moniker} {type} skip {skipText ?? "absent"}";
                        yield return new($"aliased {label}", () => Initialize(
                            Http(("@p1", moniker), ("@p2", "'contact'"), ("@p3", type)),
                            "EntityMoniker=@p1,TargetEntityName=@p2,TargetFieldType=@p3" + skipPart), today);
                        yield return new($"inline {label}", () => Initialize(Http(),
                            $"EntityMoniker={moniker},TargetEntityName='contact',TargetFieldType={type}" + skipPart), today);
                        yield return new($"reversed {label}", () => Initialize(Http(("@m", moniker)),
                            (skipText is null ? "" : $"SkipParentalRelationshipMapping={skipText},") + $"TargetFieldType={type},TargetEntityName='contact',EntityMoniker=@m"),
                            today);
                    }

        // The target name as the URL holds it (the core reads it in lower case), and an alias with spaces around its value.
        yield return new("the target name in another casing", () => Initialize(Http(),
                $"EntityMoniker={monikers[0]},TargetEntityName='Contact',TargetFieldType='All'"),
            new InitializeFromRequest { EntityMoniker = new EntityReference("account", Account), TargetEntityName = "Contact", TargetFieldType = TargetFieldType.All });
        yield return new("an alias with spaces", () => Initialize(Http(("@p", $" {monikers[1]} ")),
                "EntityMoniker = @p , TargetEntityName = 'contact' , TargetFieldType = 'ValidForRead'"),
            new InitializeFromRequest { EntityMoniker = new EntityReference("account", Account), TargetEntityName = "contact", TargetFieldType = TargetFieldType.ValidForRead });
    }

    private static IEnumerable<Case> RouteCases()
    {
        yield return new("WhoAmI", () => Builder("ToWhoAmI", []), new WhoAmIRequest());
        yield return new("the organization row", () => Builder("ToOrganizationRetrieve", [typeof(Guid)], Organization),
            new RetrieveRequest { Target = new EntityReference("organization", Organization), ColumnSet = new ColumnSet("name") });

        Type[] user = [typeof(Xrmd.Abstractions.IMetadataStore), typeof(string)];
        foreach (var segment in new[] { $"systemusers({User})", $"systemusers({User.ToString().ToUpperInvariant()})" })
            yield return new($"RetrieveUserPrivileges {segment}", () => Builder("ToRetrieveUserPrivileges", user, Store(), segment),
                new RetrieveUserPrivilegesRequest { UserId = User });

        Type[] parsed = [typeof(HttpRequest), typeof(string)];
        foreach (var (label, list, query) in new (string, string, (string, string)[])[]
                 {
                     ("inline", $"AppModuleId={App}", []),
                     ("quoted", $"AppModuleId='{App}'", []),
                     ("in braces", $"AppModuleId={{{App}}}", []),
                     ("upper case", $"AppModuleId={App.ToString().ToUpperInvariant()}", []),
                     ("aliased", "AppModuleId=@p", [("@p", App.ToString())]),
                     ("aliased and quoted", "AppModuleId=@p", [("@p", $"'{App}'")]),
                     ("spaces", $" AppModuleId = {App} ", []),
                 })
            yield return new($"RetrieveAppComponents {label}", () => Builder("ToRetrieveAppComponents", parsed, Http(query), list),
                new RetrieveAppComponentsRequest { AppModuleId = App });

        static OrganizationRequest LocalTime(int code, DateTime utc) =>
            new(TimeZoneMessagesName) { ["TimeZoneCode"] = code, ["UtcTime"] = utc };
        var berlin = new DateTime(2023, 3, 26, 1, 30, 0, DateTimeKind.Utc);
        foreach (var (label, list, query, today) in new (string, string, (string, string)[], OrganizationRequest)[]
                 {
                     ("inline", "TimeZoneCode=110,UtcTime=2023-03-26T01:30:00Z", [], LocalTime(110, berlin)),
                     ("reversed", "UtcTime=2023-03-26T01:30:00Z,TimeZoneCode=110", [], LocalTime(110, berlin)),
                     ("aliased", "TimeZoneCode=@c,UtcTime=@u", [("@c", "110"), ("@u", "2023-03-26T01:30:00Z")], LocalTime(110, berlin)),
                     ("an offset", "TimeZoneCode=110,UtcTime=2023-03-26T03:30:00+02:00", [], LocalTime(110, berlin)),
                     ("a negative offset", "TimeZoneCode=35,UtcTime=2023-11-05T01:30:00-04:00", [],
                         LocalTime(35, new DateTime(2023, 11, 5, 5, 30, 0, DateTimeKind.Utc))),
                     ("no zone", "TimeZoneCode=110,UtcTime=2023-03-26T01:30:00", [], LocalTime(110, berlin)),
                     ("fractions", "TimeZoneCode=110,UtcTime=2023-03-26T00:59:59.999Z", [],
                         LocalTime(110, new DateTime(2023, 3, 26, 0, 59, 59, 999, DateTimeKind.Utc))),
                     ("quoted", "TimeZoneCode='4',UtcTime='2023-06-15T12:00:00Z'", [],
                         LocalTime(4, new DateTime(2023, 6, 15, 12, 0, 0, DateTimeKind.Utc))),
                     ("a negative code", "TimeZoneCode=-1,UtcTime=2023-03-26T01:30:00Z", [], LocalTime(-1, berlin)),
                     ("an unknown code", "TimeZoneCode=9999,UtcTime=2023-03-26T01:30:00Z", [], LocalTime(9999, berlin)),
                 })
            yield return new($"LocalTimeFromUtcTime {label}", () => Builder("ToLocalTimeFromUtcTime", parsed, Http(query), list), today);
    }

    private const string TimeZoneMessagesName = "LocalTimeFromUtcTime";

    /// <summary>
    /// For the inputs of the probes that build a request (<c>ParseInitializeFrom</c> with inline and aliased values, in either order,
    /// single and double quotes, a full URL, each <c>TargetFieldType</c> form and member, <c>SkipParentalRelationshipMapping</c> true,
    /// false, in another casing and absent; the WhoAmI, RetrieveUserPrivileges, RetrieveAppComponents, LocalTimeFromUtcTime and
    /// organization Retrieve requests the routes build, through the same parsers), each request is the model twin of today's.
    /// </summary>
    [Fact]
    public void Function_requests_are_the_model_twins_of_todays()
    {
        var cases = InitializeCases().Concat(RouteCases()).ToList();
        cases.Should().HaveCount(4 * 4 * 2 * 5 * 3 + 2 + 2 + 2 + 7 + 10);
        using var scope = new AssertionScope();
        foreach (var c in cases)
        {
            var expected = c.Today.ToModel();
            var actual = c.Build();
            actual.Name.Should().Be(c.Today.RequestName, c.Label).And.Be(expected.Name, c.Label);
            actual.Parameters.Keys.Should().Equal(expected.Parameters.Keys, c.Label);
            foreach (var (key, value) in expected.Parameters)
                if (actual.Parameters.TryGetValue(key, out var given))
                {
                    if (key == "TargetFieldType")
                    {
                        // The one value whose model type is not the mirror's: the core's enumeration, same name and number (Decision 6).
                        given.Should().BeOfType<Xrmd.Core.InitializeFrom.TargetFieldType>(c.Label);
                        value.Should().BeOfType<TargetFieldType>(c.Label);
                        (given!.GetType().Name, Convert.ToInt32(given, CultureInfo.InvariantCulture), given.ToString())
                            .Should().Be((value!.GetType().Name, Convert.ToInt32(value, CultureInfo.InvariantCulture), value.ToString()), c.Label);
                        continue;
                    }
                    Text(given).Should().Be(Text(value), $"{c.Label}: {key}");
                }
        }
    }

    /// <summary>
    /// A value as compared: its CLR type, then its members (a reference by name, id, keys and row version; a column selection by its
    /// properties; a <see cref="DateTime"/> with its kind).
    /// </summary>
    private static string Text(object? value) => value switch
    {
        null => "null",
        RecordReference r => $"RecordReference {r.LogicalName} {r.Id} {r.Name ?? "-"} " + string.Join("; ", r.KeyAttributes.Select(a => $"{a.Key}={Text(a.Value)}")) + $" {r.RowVersion ?? "-"}",
        ColumnSelection s => $"{value.GetType().FullName} {JsonSerializer.Serialize(s)}",
        DateTime d => $"DateTime {d.ToString("O", CultureInfo.InvariantCulture)} {d.Kind}",
        IFormattable f => $"{value.GetType().FullName} {f.ToString(null, CultureInfo.InvariantCulture)}",
        _ => $"{value.GetType().FullName} {value}",
    };

    // ---- First_fault_is_todays ------------------------------------------------------------------------------------------------

    /// <summary>One input with two faults: the parser call, and the status and text of the fault today's parser raised first.</summary>
    private sealed record FirstFault(string Label, Action Build, int Status, string Text);

    private static IEnumerable<FirstFault> FirstFaults()
    {
        var moniker = $"{{'@odata.id':'accounts({Account})'}}";
        const string BadMoniker = "{'@odata.ref':'x'}";
        var typeText = $"Invalid TargetFieldType 1: expected {Ns}.TargetFieldType'<All|ValidForCreate|ValidForUpdate|ValidForRead>'.";
        void Parse(string parameters, params (string, string)[] query) => _ = Initialize(Http(query), parameters);

        yield return new("an unknown parameter and a bad EntityMoniker",
            () => Parse($"EntityMoniker={BadMoniker},TargetEntityName='contact',TargetFieldType='All',Extra=1"),
            400, "Unknown parameter 'Extra' of function InitializeFrom.");
        yield return new("a bad EntityMoniker and an unknown parameter after it in the URL",
            () => Parse($"Extra=1,EntityMoniker={BadMoniker},TargetEntityName='contact',TargetFieldType='All'"),
            400, "Unknown parameter 'Extra' of function InitializeFrom.");
        yield return new("an alias without a value and an unknown parameter",
            () => Parse("Extra=1,EntityMoniker=@m,TargetEntityName='contact',TargetFieldType='All'"),
            400, "Parameter alias '@m' of function InitializeFrom has no value.");
        yield return new("a bad EntityMoniker and a bad TargetEntityName",
            () => Parse($"TargetEntityName=contact,EntityMoniker={BadMoniker},TargetFieldType='All'"),
            400, $"Invalid EntityMoniker '{BadMoniker}': expected {{'@odata.id':'<set>(<id>)'}}.");
        yield return new("an unknown entity set and a bad TargetEntityName",
            () => Parse($"EntityMoniker={{'@odata.id':'nothings({Account})'}},TargetEntityName=contact,TargetFieldType='All'"),
            404, "Resource not found for the segment 'nothings'.");
        yield return new("a bad TargetEntityName and a bad TargetFieldType",
            () => Parse($"TargetFieldType=1,EntityMoniker={moniker},TargetEntityName=contact"),
            400, "Invalid TargetEntityName contact: a quoted table name is expected.");
        yield return new("a bad TargetFieldType and a bad SkipParentalRelationshipMapping",
            () => Parse($"SkipParentalRelationshipMapping=maybe,EntityMoniker={moniker},TargetEntityName='contact',TargetFieldType=1"),
            400, typeText);
        yield return new("a bad TargetFieldType and no TargetEntityName",
            () => Parse($"EntityMoniker={moniker},TargetFieldType=1"),
            400, "The function InitializeFrom requires the parameter TargetEntityName.");
    }

    /// <summary>
    /// For an input with two faults, <see cref="FunctionController.ParseInitializeFrom"/> is refused with today's status and text of the
    /// fault it reads first: an alias without a value while the list is read, then an unknown parameter, then <c>EntityMoniker</c>,
    /// <c>TargetEntityName</c>, <c>TargetFieldType</c> and <c>SkipParentalRelationshipMapping</c>, whatever the URL's order.
    /// </summary>
    [Fact]
    public void First_fault_is_todays()
    {
        var cases = FirstFaults().ToList();
        cases.Should().HaveCount(8);
        using var scope = new AssertionScope();
        foreach (var c in cases)
        {
            var fault = FluentActions.Invoking(c.Build).Should().Throw<XrmdFaultException>(c.Label).Which;
            (fault.HttpStatus, fault.Message).Should().Be((c.Status, c.Text), c.Label);
        }
    }
}
