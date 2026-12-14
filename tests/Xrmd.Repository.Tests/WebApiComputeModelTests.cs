using System.Text.RegularExpressions;
using FluentAssertions;

namespace Xrmd.Repository.Tests;

/// <summary>
/// S.2f6c3a: the Web API's rollup function (<c>RollupActions</c>), elastic query function (<c>CosmosQueryFunction</c>), duplicate
/// detection operations (<c>DuplicateDetectionActions</c>) and, since X.19a, the activity rollup action (<c>ActivityRollupAction</c>)
/// run on the organization service's model door. Each file uses no SDK
/// namespace, and every model request each file builds is made in one place, <c>DoorRequest</c>, whose name comes from the
/// <c>DoorMessage</c> enum (names the model door takes), the rule <see cref="WebApiFileModelTests"/> sets for the file routes.
/// </summary>
public sealed class WebApiComputeModelTests
{
    private static readonly string[] RouteFiles =
        ["src/Xrmd.WebApi/RollupActions.cs", "src/Xrmd.WebApi/CosmosQueryFunction.cs", "src/Xrmd.WebApi/DuplicateDetectionActions.cs",
            // X.19a: the activity rollup action, on the same rules.
            "src/Xrmd.WebApi/ActivityRollupAction.cs"];

    [Fact]
    public void Compute_routes_are_sdk_free()
    {
        ArchitectureTests.GitLsFiles("src/Xrmd.WebApi").Should().Contain(RouteFiles);
        foreach (var path in RouteFiles)
            SdkUsageTests.UsesSdk(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, path))).Should().BeFalse(path);
    }

    /// <summary>
    /// Each route file builds its model requests in one place only: a single <c>new Request</c> and a single <c>Name =</c> in the file,
    /// both inside the expression-bodied <c>DoorRequest</c>, whose <c>Name</c> is a <c>DoorMessage</c>; every request sent through
    /// <c>ExecuteAsync</c> is built by it, directly, through a variable assigned from it, or through a member of the file declared
    /// <c>static Request {name}(</c> whose every <c>return</c> (or expression body) answers <c>DoorRequest(</c>, or through a parameter
    /// <c>Request {argument}</c> of the one member of the file that sends it, every call of which passes such a request there; the
    /// <c>DoorMessage</c> names are names the door takes (<c>WebApiComputeProbeTests.Compute_routes_send_only_door_messages</c> checks
    /// them against the door itself).
    /// </summary>
    [Fact]
    public void Compute_routes_build_only_door_requests()
    {
        foreach (var path in RouteFiles)
        {
            var code = SdkUsageTests.WithoutComments(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, path)));
            WebApiRecordModelTests.NewRequest.Matches(code).Should().ContainSingle("every model request of {0} is built by DoorRequest", path);
            var names = WebApiRecordModelTests.NameInitializer.Matches(code);
            names.Should().ContainSingle("only DoorRequest names a request in {0}", path);

            var door = Regex.Match(code, @"private static Request DoorRequest\(DoorMessage message[^)]*\)\s*=>[^;]*;", RegexOptions.CultureInvariant);
            door.Success.Should().BeTrue("DoorRequest of {0} is an expression-bodied member taking a DoorMessage", path);
            door.Value.Should().MatchRegex(WebApiRecordModelTests.NewRequest.ToString()).And.MatchRegex(@"Name\s*=\s*message\.ToString\(\)");
            var calls = Regex.Matches(code, @"\.ExecuteAsync\(\s*([^,)]+)", RegexOptions.CultureInvariant);
            calls.Should().NotBeEmpty("{0} sends its requests to the door", path);
            foreach (Match call in calls)
            {
                var argument = call.Groups[1].Value.Trim();
                if (argument.StartsWith("DoorRequest(", StringComparison.Ordinal)) continue;
                if (Regex.Match(argument, @"^(\w+)\(", RegexOptions.CultureInvariant) is { Success: true } builder)
                {
                    WebApiActionModelTests.BuilderAnswersDoorRequest(code, builder.Groups[1].Value)
                        .Should().BeTrue($"'{builder.Groups[1].Value}' of {path}, whose request is sent to the door, answers DoorRequest");
                    continue;
                }
                if (WebApiActionModelTests.ForwardedParameterIsDoorRequest(code, argument, call.Index)) continue;
                Regex.IsMatch(code, $@"\b{Regex.Escape(argument)}\s*=\s*DoorRequest\(", RegexOptions.CultureInvariant)
                    .Should().BeTrue($"'{argument}' sent to the door by {path} is built by DoorRequest");
            }
            (names[0].Index >= door.Index && names[0].Index < door.Index + door.Length).Should().BeTrue("the one Name = of {0} is DoorRequest's", path);
            Regex.Match(code, @"private enum DoorMessage\s*\{([^}]*)\}", RegexOptions.CultureInvariant).Groups[1].Value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Should().NotBeEmpty().And.BeSubsetOf(WebApiRelationModelTests.DoorNames, "the door takes these names");
        }
    }
}
