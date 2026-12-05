using System.Text.RegularExpressions;
using FluentAssertions;

namespace Xrmd.Repository.Tests;

/// <summary>
/// S.2f6c3b: the Web API's custom API operations (<c>CustomApiEndpoints</c>, <c>CustomApiJson</c>) run on the organization service's
/// model door. Both files use no SDK namespace. <c>CustomApiEndpoints</c> builds its model requests in one place, <c>DoorRequest</c>, as
/// the rule of <see cref="WebApiComputeModelTests"/> requires, with the one difference Decision 5 sets: a catalog name cannot be a member
/// of a fixed <c>DoorMessage</c> enum, so the name comes from the catalog definition the route found and checked. <c>CustomApiJson</c>
/// fills parameter bags and writes answers only.
/// </summary>
public sealed class WebApiCustomApiModelTests
{
    private const string Endpoints = "src/Xrmd.WebApi/CustomApiEndpoints.cs";
    private const string Json = "src/Xrmd.WebApi/CustomApiJson.cs";

    private static string Code(string path) => SdkUsageTests.WithoutComments(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, path)));

    [Fact]
    public void Custom_api_routes_are_sdk_free()
    {
        ArchitectureTests.GitLsFiles("src/Xrmd.WebApi").Should().Contain([Endpoints, Json]);
        foreach (var path in new[] { Endpoints, Json })
            SdkUsageTests.UsesSdk(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, path))).Should().BeFalse(path);
    }

    /// <summary>
    /// <c>CustomApiEndpoints</c> keeps every check of <see cref="WebApiComputeModelTests.Compute_routes_build_only_door_requests"/>: a
    /// single <c>new Request</c> and a single <c>Name =</c> in the file, both inside the expression-bodied <c>DoorRequest</c>; every
    /// request sent through <c>ExecuteAsync</c> is built by it, directly, through a variable assigned from it, through a member of the file
    /// declared <c>static Request {name}(</c> whose every <c>return</c> (or expression body) answers <c>DoorRequest(</c>, or through a
    /// forwarded <c>Request</c> parameter. In place of the <c>DoorMessage</c> enum (the file has none) it holds Decision 5's three: (1)
    /// <c>DoorRequest</c> takes <c>(CustomApiDefinition api, ParameterBag parameters)</c> and names the request <c>api.UniqueName</c>; (2)
    /// every call of <c>DoorRequest</c> passes the local <c>api</c>, assigned once, from <c>registry.FindAsync(</c>…<c>?? await
    /// FindActionAsync(</c>, and refused unless its <c>UniqueName</c> equals the name ordinal; (3) <c>new CustomApiDefinition(</c> appears
    /// only in <c>AsCustomApi</c> (an activated action as the API it stands for). <c>Custom_api_routes_send_only_door_names</c>
    /// (<c>WebApiCustomApiProbeTests</c>) checks the names against the door itself. <c>CustomApiJson</c> has no <c>new Request</c>, no
    /// <c>Name =</c>, names no <c>OrganizationService</c>, and its only <c>ExecuteAsync</c> calls are its answer's, on the
    /// <c>HttpContext</c>.
    /// </summary>
    [Fact]
    public void Custom_api_routes_build_only_door_requests()
    {
        var code = Code(Endpoints);

        // The checks of Compute_routes_build_only_door_requests.
        WebApiRecordModelTests.NewRequest.Matches(code).Should().ContainSingle("every model request of {0} is built by DoorRequest", Endpoints);
        var names = WebApiRecordModelTests.NameInitializer.Matches(code);
        names.Should().ContainSingle("only DoorRequest names a request in {0}", Endpoints);
        var door = Regex.Match(code, @"private static Request DoorRequest\(CustomApiDefinition api, ParameterBag parameters\)\s*=>[^;]*;",
            RegexOptions.CultureInvariant);
        door.Success.Should().BeTrue("DoorRequest of {0} is an expression-bodied member taking a CustomApiDefinition and a ParameterBag", Endpoints);
        door.Value.Should().MatchRegex(WebApiRecordModelTests.NewRequest.ToString()).And.MatchRegex(@"Name\s*=\s*api\.UniqueName\s*,")
            .And.MatchRegex(@"Parameters\s*=\s*parameters\s*\}");
        var calls = Regex.Matches(code, @"\.ExecuteAsync\(\s*([^,)]+)", RegexOptions.CultureInvariant);
        calls.Should().NotBeEmpty("{0} sends its requests to the door", Endpoints);
        foreach (Match call in calls)
        {
            var argument = call.Groups[1].Value.Trim();
            if (argument.StartsWith("DoorRequest(", StringComparison.Ordinal)) continue;
            if (Regex.Match(argument, @"^(\w+)\(", RegexOptions.CultureInvariant) is { Success: true } builder)
            {
                WebApiActionModelTests.BuilderAnswersDoorRequest(code, builder.Groups[1].Value)
                    .Should().BeTrue($"'{builder.Groups[1].Value}' of {Endpoints}, whose request is sent to the door, answers DoorRequest");
                continue;
            }
            if (WebApiActionModelTests.ForwardedParameterIsDoorRequest(code, argument, call.Index)) continue;
            Regex.IsMatch(code, $@"\b{Regex.Escape(argument)}\s*=\s*DoorRequest\(", RegexOptions.CultureInvariant)
                .Should().BeTrue($"'{argument}' sent to the door by {Endpoints} is built by DoorRequest");
        }
        (names[0].Index >= door.Index && names[0].Index < door.Index + door.Length).Should().BeTrue("the one Name = of {0} is DoorRequest's", Endpoints);
        Regex.IsMatch(code, @"\bDoorMessage\b", RegexOptions.CultureInvariant).Should().BeFalse("{0} names catalog definitions, not a fixed enum", Endpoints);

        // Decision 5 (2): every DoorRequest call passes the one api the route found in the catalog and checked.
        var doorCalls = Regex.Matches(code, @"\bDoorRequest\(", RegexOptions.CultureInvariant).Where(m => m.Index != door.Index + door.Value.IndexOf("DoorRequest(", StringComparison.Ordinal)).ToList();
        doorCalls.Should().NotBeEmpty();
        foreach (var doorCall in doorCalls)
            Regex.IsMatch(code[doorCall.Index..], @"\ADoorRequest\(\s*api\s*,", RegexOptions.CultureInvariant)
                .Should().BeTrue("DoorRequest is called with the catalog definition 'api' in {0}", Endpoints);
        var assignments = Regex.Matches(code, @"(?<![\w.])api\s*=(?![=>])", RegexOptions.CultureInvariant);
        assignments.Should().ContainSingle("'api' of {0} is assigned once", Endpoints);
        Regex.IsMatch(code[(assignments[0].Index - "var ".Length)..],
                @"\Avar api\s*=\s*await registry\.FindAsync\(name,\s*context\.RequestAborted\)\s*\?\?\s*await FindActionAsync\(context,\s*name\);"
                + @"\s*if \(api is null \|\| !string\.Equals\(api\.UniqueName,\s*name,\s*StringComparison\.Ordinal\)\) throw notFound;",
                RegexOptions.CultureInvariant)
            .Should().BeTrue("'api' of {0} comes from the catalog and is refused unless its name is the one called, ordinal", Endpoints);
        assignments[0].Index.Should().BeLessThan(doorCalls.Min(c => c.Index), "'api' is found before the request is built");

        // Decision 5 (3): a definition is made only for an activated action.
        var definitions = Regex.Matches(code, @"\bnew\s+(?:Xrmd\.Pipeline\.CustomApis\.)?CustomApiDefinition\s*\(", RegexOptions.CultureInvariant);
        definitions.Should().ContainSingle("{0} makes a definition only of an activated action", Endpoints);
        // The member runs from its signature to the next closing brace at member indentation (braces inside it do not end it).
        var asCustomApi = Regex.Match(code, @"public static CustomApiDefinition AsCustomApi\(ActionDefinition action\)[\s\S]*?\n    \}", RegexOptions.CultureInvariant);
        asCustomApi.Success.Should().BeTrue("{0} declares AsCustomApi", Endpoints);
        (definitions[0].Index > asCustomApi.Index && definitions[0].Index < asCustomApi.Index + asCustomApi.Length)
            .Should().BeTrue("the one new CustomApiDefinition( of {0} is AsCustomApi's", Endpoints);

        // CustomApiJson fills bags and writes answers only.
        var json = Code(Json);
        WebApiRecordModelTests.NewRequest.IsMatch(json).Should().BeFalse("{0} builds no request", Json);
        WebApiRecordModelTests.NameInitializer.IsMatch(json).Should().BeFalse("{0} names no request", Json);
        Regex.IsMatch(json, @"\bOrganizationService\b", RegexOptions.CultureInvariant).Should().BeFalse("{0} sends nothing", Json);
        foreach (Match call in Regex.Matches(json, @"\.ExecuteAsync\(([^)]*)\)", RegexOptions.CultureInvariant))
            call.Groups[1].Value.Trim().Should().Be("httpContext", "the only ExecuteAsync of {0} is its answer's", Json);
    }
}
