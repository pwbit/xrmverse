using System.Text.RegularExpressions;
using FluentAssertions;

namespace Xrmd.Repository.Tests;

/// <summary>
/// S.2f6b1 Task 3: the Web API's record JSON is written and read on the model records. <c>ODataJson.cs</c> and
/// <c>EntityCollectionJson.cs</c> use no SDK namespace; the SDK half of both lives in <c>Sdk/RecordJson.Sdk.cs</c>, which declares
/// only the shims kept for the callers not moved yet (<c>ToJson</c>, <c>ToRecordJson</c> and <c>FromJson</c>; <c>ToJsonValue</c> went
/// with its last caller in S.2f6c4b, Decision 7).
/// Task 4: <c>EntitySetController.cs</c> uses no SDK namespace either, and every model request it builds is made in one place,
/// <c>DoorRequest</c>, whose name comes from the <c>DoorMessage</c> enum (the messages the organization service's model door takes).
/// </summary>
public sealed class WebApiRecordModelTests
{
    private const string ShimFile = "src/Xrmd.WebApi/Sdk/RecordJson.Sdk.cs";

    private const string EntitySetFile = "src/Xrmd.WebApi/EntitySetController.cs";

    private static readonly string[] ModelFiles = ["src/Xrmd.WebApi/ODataJson.cs", "src/Xrmd.WebApi/EntityCollectionJson.cs", EntitySetFile];

    private static readonly string[] Shims = ["FromJson", "ToJson", "ToRecordJson"];

    // A member declaration: an access modifier, then the rest of the signature up to the member's name and its parameter list.
    internal static readonly Regex MemberDeclaration = new(
        @"\b(?:public|internal|private|protected)\b[^;{}=()]*?\b(\w+)\s*(?:<[^>]*>)?\s*\(", RegexOptions.CultureInvariant);

    // A declaration with no access modifier (implicitly private), at the start of a line: a type, then the member's name and its parameter list.
    internal static readonly Regex ImplicitDeclaration = new(
        @"^[ \t]*(?:(?:static|partial|async|extern|unsafe|new)\s+)*(?:[A-Z]\w*|void|bool|int|long|string|object)(?:<[^>]*>)?[?\[\]]*[ \t]+(\w+)[ \t]*(?:<[^>]*>)?[ \t]*\(",
        RegexOptions.CultureInvariant | RegexOptions.Multiline);

    [Fact]
    public void Record_json_is_sdk_free()
    {
        var tracked = ArchitectureTests.GitLsFiles("src/Xrmd.WebApi");
        tracked.Should().Contain(ModelFiles).And.Contain(ShimFile);

        foreach (var path in ModelFiles)
            SdkUsageTests.UsesSdk(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, path))).Should().BeFalse(path);

        var shims = SdkUsageTests.WithoutComments(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, ShimFile)));
        var members = MemberDeclaration.Matches(shims).Select(m => m.Groups[1].Value).Concat(ImplicitDeclaration.Matches(shims).Select(m => m.Groups[1].Value)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        members.Should().Equal(Shims);
    }

    // A model request made with `new Request` (or its qualified name); a name given to anything with `Name =` (an initializer or an
    // assignment such as `request.Name =`; `LogicalName =` and `EntityName =` are not matched).
    internal static readonly Regex NewRequest = new(@"\bnew\s+(?:global::)?(?:Xrmd\.Model\.Messages\.)?Request\b", RegexOptions.CultureInvariant);
    internal static readonly Regex NameInitializer = new(@"(?<!\w)Name\s*=(?!=)", RegexOptions.CultureInvariant);

    /// <summary>
    /// The entity-set routes build their model requests in one place only: a single <c>new Request</c> and a single <c>Name =</c> in
    /// the file, both inside <c>DoorRequest</c>, whose <c>Name</c> is a <c>DoorMessage</c>
    /// (<c>WebApiRecordProbeTests.Entity_set_routes_send_only_door_messages</c> checks those names against the door).
    /// </summary>
    [Fact]
    public void Entity_set_routes_build_only_door_requests()
    {
        var code = SdkUsageTests.WithoutComments(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, EntitySetFile)));
        NewRequest.Matches(code).Should().ContainSingle("every model request of the routes is built by DoorRequest");
        var names = NameInitializer.Matches(code);
        names.Should().ContainSingle("only DoorRequest names a request");

        var door = Regex.Match(code, @"private static Request DoorRequest\(DoorMessage message[^)]*\)\s*=>[^;]*;", RegexOptions.CultureInvariant);
        door.Success.Should().BeTrue("DoorRequest is an expression-bodied member taking a DoorMessage");
        door.Value.Should().MatchRegex(NewRequest.ToString()).And.MatchRegex(@"Name\s*=\s*message\.ToString\(\)");
        // Every call that sends a request to the door takes DoorRequest(...) or a local assigned from it.
        foreach (Match call in Regex.Matches(code, @"\.(?:ExecuteAsync|ExecuteModelAsync)\(\s*([^,)]+)", RegexOptions.CultureInvariant))
        {
            var argument = call.Groups[1].Value.Trim();
            if (argument.StartsWith("DoorRequest(", StringComparison.Ordinal)) continue;
            Regex.IsMatch(code, $@"\b{Regex.Escape(argument)}\s*=\s*DoorRequest\(", RegexOptions.CultureInvariant)
                .Should().BeTrue($"'{argument}' sent to the door is built by DoorRequest");
        }
        (names[0].Index >= door.Index && names[0].Index < door.Index + door.Length).Should().BeTrue("the one Name = is DoorRequest's");
        Regex.Match(code, @"private enum DoorMessage\s*\{([^}]*)\}", RegexOptions.CultureInvariant).Groups[1].Value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Should().NotBeEmpty().And.BeSubsetOf(["Create", "Retrieve", "Update", "Upsert", "Delete"], "the door takes these five names");
    }
}
