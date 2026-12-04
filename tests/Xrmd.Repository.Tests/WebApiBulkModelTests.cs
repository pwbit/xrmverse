using System.Text.RegularExpressions;
using FluentAssertions;

namespace Xrmd.Repository.Tests;

/// <summary>
/// S.2f6b2b: the Web API's bulk actions bound to an entity set (<c>ElasticEndpoints</c>: CreateMultiple, UpdateMultiple,
/// UpsertMultiple and DeleteMultiple) run on the organization service's model door. <c>ElasticEndpoints.cs</c> uses no SDK namespace,
/// and every model request it builds is made in one place, <c>DoorRequest</c>, whose name comes from the <c>DoorMessage</c> enum (names
/// the model door takes), the rule <see cref="WebApiRelationModelTests"/> sets for the <c>$ref</c> and delta routes.
/// </summary>
public sealed class WebApiBulkModelTests
{
    private const string RouteFile = "src/Xrmd.WebApi/ElasticEndpoints.cs";

    [Fact]
    public void Bulk_routes_are_sdk_free()
    {
        ArchitectureTests.GitLsFiles("src/Xrmd.WebApi").Should().Contain(RouteFile);
        SdkUsageTests.UsesSdk(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, RouteFile))).Should().BeFalse(RouteFile);
    }

    /// <summary>
    /// The route file builds its model requests in one place only: a single <c>new Request</c> and a single <c>Name =</c> in the file,
    /// both inside the expression-bodied <c>DoorRequest</c>, whose <c>Name</c> is a <c>DoorMessage</c>; every request sent through
    /// <c>ExecuteAsync</c> is built by it; the <c>DoorMessage</c> names are names the door takes
    /// (<c>WebApiBulkProbeTests.Bulk_routes_send_only_door_messages</c> checks them against the door itself).
    /// </summary>
    [Fact]
    public void Bulk_routes_build_only_door_requests()
    {
        var code = SdkUsageTests.WithoutComments(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, RouteFile)));
        WebApiRecordModelTests.NewRequest.Matches(code).Should().ContainSingle("every model request of {0} is built by DoorRequest", RouteFile);
        var names = WebApiRecordModelTests.NameInitializer.Matches(code);
        names.Should().ContainSingle("only DoorRequest names a request in {0}", RouteFile);

        var door = Regex.Match(code, @"private static Request DoorRequest\(DoorMessage message[^)]*\)\s*=>[^;]*;", RegexOptions.CultureInvariant);
        door.Success.Should().BeTrue("DoorRequest of {0} is an expression-bodied member taking a DoorMessage", RouteFile);
        door.Value.Should().MatchRegex(WebApiRecordModelTests.NewRequest.ToString()).And.MatchRegex(@"Name\s*=\s*message\.ToString\(\)");
        var calls = Regex.Matches(code, @"\.ExecuteAsync\(\s*([^,)]+)", RegexOptions.CultureInvariant);
        calls.Should().NotBeEmpty("{0} sends its requests to the door", RouteFile);
        foreach (Match call in calls)
        {
            var argument = call.Groups[1].Value.Trim();
            if (argument.StartsWith("DoorRequest(", StringComparison.Ordinal)) continue;
            Regex.IsMatch(code, $@"\b{Regex.Escape(argument)}\s*=\s*DoorRequest\(", RegexOptions.CultureInvariant)
                .Should().BeTrue($"'{argument}' sent to the door by {RouteFile} is built by DoorRequest");
        }
        (names[0].Index >= door.Index && names[0].Index < door.Index + door.Length).Should().BeTrue("the one Name = of {0} is DoorRequest's", RouteFile);
        Regex.Match(code, @"private enum DoorMessage\s*\{([^}]*)\}", RegexOptions.CultureInvariant).Groups[1].Value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Should().NotBeEmpty().And.BeSubsetOf(WebApiRelationModelTests.DoorNames, "the door takes these twelve names");
    }
}
