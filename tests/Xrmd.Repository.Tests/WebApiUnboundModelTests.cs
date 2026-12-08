using System.Text.RegularExpressions;
using FluentAssertions;

namespace Xrmd.Repository.Tests;

/// <summary>
/// S.2f6c5a: fourteen Web API operations of <c>ActionController</c> (the file block actions, DeleteFile, GetTrackingTokenEmail,
/// RetrieveExchangeRate, RetrieveFormattedImportJobResults, CloneAsPatch, CloneAsSolution and the three autonumber messages) run on the
/// organization service's model door, then the others (S.2f6c5b1, S.2f6c5b2, S.2f6c5c); the file builds no SDK request and makes no SDK
/// call (S.2f6c5c, Decision 7). Every model request it builds is made in <c>DoorRequest</c>, whose name comes from the
/// <c>DoorMessage</c> enum (names the model door takes), the rule <see cref="WebApiFunctionModelTests"/> holds for the function routes
/// (S.2f6c5a, Decision 6).
/// </summary>
public sealed class WebApiUnboundModelTests
{
    private const string RouteFile = "src/Xrmd.WebApi/ActionController.cs";

    /// <summary>
    /// The checks of <see cref="WebApiFunctionModelTests.Function_routes_build_only_door_requests"/>, narrowed: a single <c>new Request</c>,
    /// inside the expression-bodied <c>DoorRequest</c> taking a <c>DoorMessage</c> whose body names the request
    /// <c>message.ToString()</c>; every <c>Name =</c> outside a <c>with { … }</c> copy of a parameter (and the <c>$metadata</c>
    /// declaration's <c>EdmNavigationPropertyInfo</c>, an EDM initializer, not a request) is <c>DoorRequest</c>'s; no
    /// <c>new OrganizationRequest</c>; every request sent through <c>ExecuteAsync</c> is a <c>DoorRequest(</c> call or a builder of the file
    /// answering <c>DoorRequest</c>, none a <c>ToRequest(</c> call; <c>PostAsync</c> makes one send, <c>.ExecuteAsync(ToDoorRequest(operation.Name, …</c>,
    /// with no name check before it (S.2f6c5c, Decision 7); the <c>DoorMessage</c> names are names the door takes
    /// (<c>WebApiUnboundProbeTests.Unbound_routes_send_only_door_messages</c> checks them against the door itself).
    /// </summary>
    [Fact]
    public void Unbound_routes_build_only_door_requests()
    {
        ArchitectureTests.GitLsFiles("src/Xrmd.WebApi").Should().Contain(RouteFile);
        var code = SdkUsageTests.WithoutComments(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, RouteFile)));

        var door = Regex.Match(code, @"private static Request DoorRequest\(DoorMessage message[^)]*\)\s*=>[^;]*;", RegexOptions.CultureInvariant);
        door.Success.Should().BeTrue("DoorRequest of {0} is an expression-bodied member taking a DoorMessage", RouteFile);
        door.Value.Should().MatchRegex(WebApiRecordModelTests.NewRequest.ToString()).And.MatchRegex(@"Name\s*=\s*message\.ToString\(\)");
        bool InDoor(Match m) => m.Index >= door.Index && m.Index < door.Index + door.Length;

        var newRequests = WebApiRecordModelTests.NewRequest.Matches(code);
        newRequests.Should().ContainSingle("every model request of {0} is built by DoorRequest", RouteFile);
        InDoor(newRequests[0]).Should().BeTrue("the one new Request of {0} is DoorRequest's", RouteFile);

        var copies = Regex.Matches(code, @"\bparameter\s+with\s*\{[^{}]*\}", RegexOptions.CultureInvariant);
        copies.Should().NotBeEmpty("{0} copies its parameter records under another name", RouteFile);
        // The $metadata declaration of SolutionParameters names its navigation property: an EDM initializer, not a request.
        var edm = Regex.Matches(code, @"\bnew\s+EdmNavigationPropertyInfo\s*\{[^{}]*\}", RegexOptions.CultureInvariant);
        var names = WebApiRecordModelTests.NameInitializer.Matches(code)
            .Where(n => !copies.Concat(edm).Any(c => n.Index >= c.Index && n.Index < c.Index + c.Length)).ToList();
        names.Should().ContainSingle("only DoorRequest names a request in {0}", RouteFile);
        InDoor(names[0]).Should().BeTrue("the one Name = of {0} is DoorRequest's", RouteFile);

        var sdkRequests = Regex.Matches(code, @"\bnew\s+(?:global::)?(?:Microsoft\.Xrm\.Sdk\.)?OrganizationRequest\b", RegexOptions.CultureInvariant);
        sdkRequests.Should().BeEmpty("{0} builds no SDK request (S.2f6c5c, Decision 7)", RouteFile);
        Regex.Matches(code, @"\bOrganizationRequest\b", RegexOptions.CultureInvariant).Should().BeEmpty("{0} names no SDK request", RouteFile);

        var post = Body(code, @"private static async Task<IResult> PostAsync\(");
        var calls = Regex.Matches(code, @"\.ExecuteAsync\(\s*([^,)]+)", RegexOptions.CultureInvariant);
        calls.Should().NotBeEmpty("{0} sends its requests to the door", RouteFile);
        var sdkCalls = 0;
        foreach (Match call in calls)
        {
            var argument = call.Groups[1].Value.Trim();
            if (argument.StartsWith("DoorRequest(", StringComparison.Ordinal)) continue;
            if (argument.StartsWith("ToRequest(", StringComparison.Ordinal))
            {
                sdkCalls++;
                continue;
            }
            var builder = Regex.Match(argument, @"^(\w+)\(", RegexOptions.CultureInvariant);
            builder.Success.Should().BeTrue($"'{argument}' sent by {RouteFile} is built by DoorRequest or a builder answering it");
            WebApiActionModelTests.BuilderAnswersDoorRequest(code, builder.Groups[1].Value)
                .Should().BeTrue($"'{builder.Groups[1].Value}' of {RouteFile}, whose request is sent to the door, answers DoorRequest");
        }
        sdkCalls.Should().Be(0, "{0} makes no SDK ExecuteAsync (S.2f6c5c, Decision 7)", RouteFile);
        var postBody = code[post.Start..post.End];
        Regex.Matches(postBody, @"\.ExecuteAsync\(", RegexOptions.CultureInvariant)
            .Should().ContainSingle("PostAsync of {0} makes one send", RouteFile);
        Regex.Matches(postBody, @"\.ExecuteAsync\(\s*ToDoorRequest\(\s*operation\.Name\b", RegexOptions.CultureInvariant)
            .Should().ContainSingle("PostAsync of {0} sends the model request of every action", RouteFile);
        postBody.Should().NotContain("DoorMessages", "PostAsync of {0} sends every action to the door, with no name check", RouteFile);

        Regex.Match(code, @"private enum DoorMessage\s*\{([^}]*)\}", RegexOptions.CultureInvariant).Groups[1].Value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Should().NotBeEmpty().And.BeSubsetOf(WebApiRelationModelTests.DoorNames, "the door takes these names");
    }

    /// <summary>The body (between its braces) of the one member of <paramref name="code"/> whose declaration matches <paramref name="declaration"/>.</summary>
    private static (int Start, int End) Body(string code, string declaration)
    {
        var matches = Regex.Matches(code, declaration, RegexOptions.CultureInvariant);
        matches.Should().ContainSingle(declaration);
        var start = code.IndexOf('{', matches[0].Index);
        var depth = 0;
        for (var i = start; i < code.Length; i++)
        {
            if (code[i] == '{') depth++;
            else if (code[i] == '}' && --depth == 0) return (start, i);
        }
        throw new InvalidOperationException("unbalanced braces after " + declaration);
    }
}
