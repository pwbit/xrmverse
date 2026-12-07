using System.Text.RegularExpressions;
using FluentAssertions;

namespace Xrmd.Repository.Tests;

/// <summary>
/// S.2f6c5a: fourteen Web API operations of <c>ActionController</c> (the file block actions, DeleteFile, GetTrackingTokenEmail,
/// RetrieveExchangeRate, RetrieveFormattedImportJobResults, CloneAsPatch, CloneAsSolution and the three autonumber messages) run on the
/// organization service's model door. The file keeps the SDK request of the operations not yet moved, built in one place
/// (<c>ToRequest(Operation, …)</c>) and sent from one place (<c>PostAsync</c>); every model request it builds is made in
/// <c>DoorRequest</c>, whose name comes from the <c>DoorMessage</c> enum (names the model door takes), the rule
/// <see cref="WebApiFunctionModelTests"/> holds for the function routes, narrowed for that SDK request (S.2f6c5a, Decision 6).
/// </summary>
public sealed class WebApiUnboundModelTests
{
    private const string RouteFile = "src/Xrmd.WebApi/ActionController.cs";

    /// <summary>
    /// The checks of <see cref="WebApiFunctionModelTests.Function_routes_build_only_door_requests"/>, narrowed: a single <c>new Request</c>,
    /// inside the expression-bodied <c>DoorRequest</c> taking a <c>DoorMessage</c> whose body names the request
    /// <c>message.ToString()</c>; every <c>Name =</c> outside a <c>with { … }</c> copy of a parameter (and the <c>$metadata</c>
    /// declaration's <c>EdmNavigationPropertyInfo</c>) is <c>DoorRequest</c>'s; a single
    /// <c>new OrganizationRequest</c>, inside <c>ToRequest(Operation, …)</c>; every request sent through <c>ExecuteAsync</c> is a
    /// <c>DoorRequest(</c> call, a builder of the file answering <c>DoorRequest</c>, or the one SDK call, in <c>PostAsync</c>, whose
    /// argument is <c>ToRequest(</c>, after the branch of the <c>DoorMessage</c> name check whose one send is
    /// <c>.ExecuteAsync(ToDoorRequest(operation.Name, …</c> and which returns its answer; the <c>DoorMessage</c> names are names the door takes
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
        sdkRequests.Should().ContainSingle("the SDK request of {0} is built in ToRequest(Operation, …) only", RouteFile);
        var toRequest = Body(code, @"private static OrganizationRequest ToRequest\(Operation operation");
        (sdkRequests[0].Index > toRequest.Start && sdkRequests[0].Index < toRequest.End).Should()
            .BeTrue("the one new OrganizationRequest of {0} is in ToRequest(Operation, …)", RouteFile);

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
                (call.Index > post.Start && call.Index < post.End).Should().BeTrue("the SDK request of {0} is sent by PostAsync only", RouteFile);
                continue;
            }
            var builder = Regex.Match(argument, @"^(\w+)\(", RegexOptions.CultureInvariant);
            builder.Success.Should().BeTrue($"'{argument}' sent by {RouteFile} is built by DoorRequest or a builder answering it");
            WebApiActionModelTests.BuilderAnswersDoorRequest(code, builder.Groups[1].Value)
                .Should().BeTrue($"'{builder.Groups[1].Value}' of {RouteFile}, whose request is sent to the door, answers DoorRequest");
        }
        sdkCalls.Should().Be(1, "one SDK ExecuteAsync of {0} serves the operations not yet on the door", RouteFile);
        var postBody = code[post.Start..post.End];
        Regex.Matches(postBody, @"\.ExecuteAsync\(\s*ToDoorRequest\(", RegexOptions.CultureInvariant)
            .Should().ContainSingle("PostAsync of {0} sends the model request of a door action", RouteFile);
        var branch = Regex.Match(postBody,
            @"if\s*\(\s*DoorMessages\.ContainsKey\(\s*operation\.Name\s*\)\s*\)\s*return\s+Respond\([^;]*\.ExecuteAsync\(\s*ToDoorRequest\(\s*operation\.Name\b[^;]*;",
            RegexOptions.CultureInvariant);
        branch.Success.Should().BeTrue("PostAsync of {0} answers a door action from the door, in the branch of the DoorMessage name check", RouteFile);
        var sdkSend = Regex.Match(postBody, @"\.ExecuteAsync\(\s*ToRequest\(", RegexOptions.CultureInvariant);
        (branch.Index + branch.Length <= sdkSend.Index).Should().BeTrue("the door branch of PostAsync of {0} returns before the SDK send", RouteFile);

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
