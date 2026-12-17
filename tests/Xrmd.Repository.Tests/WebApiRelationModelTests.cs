using System.Text.RegularExpressions;
using FluentAssertions;

namespace Xrmd.Repository.Tests;

/// <summary>
/// S.2f6b2a: the Web API's <c>$ref</c> routes (Task 3) and delta queries (Task 4) run on the organization service's model door.
/// <c>RefController.cs</c> and <c>DeltaQuery.cs</c> use no SDK namespace, and every model request each builds is made in one place,
/// <c>DoorRequest</c>, whose name comes from the <c>DoorMessage</c> enum (names the model door takes), the rule
/// <see cref="WebApiRecordModelTests"/> sets for the entity-set routes. The SDK half of the delta, <c>Sdk/DeltaQuery.Sdk.cs</c>, is
/// gone: <c>PageOf</c>, the reader of a page a step left with no model twin, is declared in <c>DeltaQuery.cs</c> and reads such a page
/// through the converter (S.2h2a, Decision 6).
/// </summary>
public sealed class WebApiRelationModelTests
{
    private static readonly string[] RouteFiles = ["src/Xrmd.WebApi/RefController.cs", "src/Xrmd.WebApi/DeltaQuery.cs"];

    private const string DeltaShimFile = "src/Xrmd.WebApi/Sdk/DeltaQuery.Sdk.cs";

    /// <summary>The names the organization service's model door takes.</summary>
    internal static readonly string[] DoorNames =
        ["Create", "Retrieve", "Update", "Upsert", "Delete", "Associate", "Disassociate", "RetrieveEntityChanges",
            "CreateMultiple", "UpdateMultiple", "UpsertMultiple", "DeleteMultiple", "AddUserToRecordTeam", "RemoveUserFromRecordTeam",
            "AddPrivilegesRole", "RemovePrivilegeRole", "AddToQueue", "RemoveFromQueue", "RouteTo", "AddPrincipalToQueue", "PickFromQueue",
            "ReleaseToQueue", "RetrieveUserQueues", "SendEmail", "ExecuteWorkflow", "InitializeFileBlocksUpload", "UploadBlock",
            "CommitFileBlocksUpload", "InitializeFileBlocksDownload", "DownloadBlock", "CalculateRollupField", "ExecuteCosmosSqlQuery",
            "PublishDuplicateRule", "UnpublishDuplicateRule", "RetrieveDuplicates", "BulkDetectDuplicates", "RetrieveAuditDetails",
            "RetrieveRecordChangeHistory", "RetrieveAttributeChangeHistory", "DeleteRecordChangeHistory", "DeleteAuditData",
            "RetrievePrincipalAccess", "RetrieveSharedPrincipalsAndAccess", "GrantAccess", "ModifyAccess", "RevokeAccess",
            // The five function names (S.2f6c4b, Decision 6).
            "WhoAmI", "RetrieveUserPrivileges", "RetrieveAppComponents", "InitializeFrom", "LocalTimeFromUtcTime",
            // The nine names of the file, seed and read actions (S.2f6c5a, Decision 6).
            "DeleteFile", "GetTrackingTokenEmail", "RetrieveExchangeRate", "RetrieveFormattedImportJobResults", "CloneAsPatch", "CloneAsSolution",
            "SetAutoNumberSeed", "GetAutoNumberSeed", "GetNextAutoNumberValue",
            // The four names of the publish and solution component actions (S.2f6c5b1, Decision 6).
            "PublishXml", "PublishAllXml", "AddSolutionComponent", "RemoveSolutionComponent",
            // The two names of the option value actions (S.2f6c5b2, Decision 8).
            "InsertOptionValue", "UpdateOptionValue",
            // The eight names of the solution actions (S.2f6c5c, Decision 8).
            "ImportSolution", "ImportSolutionAsync", "ExportSolution", "UninstallSolutionAsync", "StageAndUpgrade", "StageAndUpgradeAsync",
            "DeleteAndPromote", "DeleteAndPromoteAsync",
            // X.18: the read of a secret environment variable.
            "RetrieveEnvironmentVariableSecretValue",
            // X.19a: the activity rollup read.
            "xrmverse_RetrieveActivityRollup"];

    [Fact]
    public void Ref_and_delta_routes_are_sdk_free()
    {
        var tracked = ArchitectureTests.GitLsFiles("src/Xrmd.WebApi");
        tracked.Should().Contain(RouteFiles);

        foreach (var path in RouteFiles)
            SdkUsageTests.UsesSdk(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, path))).Should().BeFalse(path);
    }

    /// <summary>
    /// Each route file builds its model requests in one place only: a single <c>new Request</c> and a single <c>Name =</c> in the
    /// file, both inside the expression-bodied <c>DoorRequest</c>, whose <c>Name</c> is a <c>DoorMessage</c>; every request sent through
    /// <c>ExecuteAsync</c> is built by it; the <c>DoorMessage</c> names are names the door takes
    /// (<c>WebApiRelationProbeTests.Ref_and_delta_routes_send_only_door_messages</c> checks them against the door itself).
    /// </summary>
    [Fact]
    public void Ref_and_delta_routes_build_only_door_requests()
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
                Regex.IsMatch(code, $@"\b{Regex.Escape(argument)}\s*=\s*DoorRequest\(", RegexOptions.CultureInvariant)
                    .Should().BeTrue($"'{argument}' sent to the door by {path} is built by DoorRequest");
            }
            (names[0].Index >= door.Index && names[0].Index < door.Index + door.Length).Should().BeTrue("the one Name = of {0} is DoorRequest's", path);
            Regex.Match(code, @"private enum DoorMessage\s*\{([^}]*)\}", RegexOptions.CultureInvariant).Groups[1].Value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Should().NotBeEmpty().And.BeSubsetOf(DoorNames, "the door takes these names");
        }
    }

    /// <summary>
    /// <c>Sdk/DeltaQuery.Sdk.cs</c> is gone, and its page reader, <c>PageOf</c>, is declared in <c>DeltaQuery.cs</c>, by the member
    /// rules of <see cref="WebApiRecordModelTests.Record_json_is_sdk_free"/>.
    /// </summary>
    [Fact]
    public void Delta_page_reader_is_declared_in_DeltaQuery()
    {
        ArchitectureTests.GitLsFiles("src/Xrmd.WebApi").Should().NotContain(DeltaShimFile);
        var delta = SdkUsageTests.WithoutComments(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, "src/Xrmd.WebApi/DeltaQuery.cs")));
        var members = WebApiRecordModelTests.MemberDeclaration.Matches(delta).Select(m => m.Groups[1].Value)
            .Concat(WebApiRecordModelTests.ImplicitDeclaration.Matches(delta).Select(m => m.Groups[1].Value))
            .Distinct(StringComparer.Ordinal).ToList();
        members.Should().Contain("PageOf");
    }
}
