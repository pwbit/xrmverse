using FluentAssertions;
using Xrmd.Core.Errors;
using Xrmd.Core.ActivityRollup;

namespace Xrmd.Core.Tests.ActivityRollup;

/// <summary>X.19a task 1: parsing and validating the activity rollup profile web resource.</summary>
public sealed class ActivityRollupProfileTests
{
    private const string Resource = "new_rollups.json";

    /// <summary>A file with one profile; the body is the profile's properties, with or without the braces.</summary>
    private static string File(string profileBody) =>
        "{\"profiles\":[" + (profileBody.TrimStart().StartsWith('{') ? profileBody : "{" + profileBody + "}") + "]}";

    private static void AssertBadResource(Action act, string reasonPart)
    {
        var e = act.Should().Throw<XrmdFaultException>().Which;
        e.HttpStatus.Should().Be(400);
        e.Message.Should().StartWith($"Web resource '{Resource}' of the setting xrmverse_ActivityRollupProfiles is not a valid activity rollup profile file: ")
            .And.Contain(reasonPart).And.EndWith(".");
    }

    [Fact]
    public void Parses_full_profile()
    {
        var json = File("""
            "name":"sales","version":2,"rootTable":"account","allowedModes":["Direct","Related"],
            "paths":[[{"relationship":"contact_customer_accounts","direction":"toMany"}],
                     [{"relationship":"account_parent_account"},{"relationship":"contact_customer_accounts","direction":"toMany"}]],
            "maxDepth":2,"maxRelatedRecords":40,"maxPageSize":25
            """);

        var profile = ActivityRollupProfile.ParseFile(Resource, json).Should().ContainSingle().Which;

        profile.Name.Should().Be("sales");
        profile.Version.Should().Be(2);
        profile.RootTable.Should().Be("account");
        profile.AllowedModes.Should().BeEquivalentTo([RollupMode.Direct, RollupMode.Related]);
        profile.Paths.Should().HaveCount(2);
        profile.Paths[0].Should().Equal(new RollupEdge("contact_customer_accounts", RollupDirection.ToMany));
        profile.Paths[1].Should().Equal(new RollupEdge("account_parent_account", null), new RollupEdge("contact_customer_accounts", RollupDirection.ToMany));
        (profile.MaxDepth, profile.MaxRelatedRecords, profile.MaxPageSize).Should().Be((2, 40, 25));
        profile.Hash.Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public void Direction_toOne_is_parsed()
    {
        var json = File("""
            "name":"p","version":1,"rootTable":"account","paths":[[{"relationship":"r","direction":"toOne"}]]
            """);
        ActivityRollupProfile.ParseFile(Resource, json)[0].Paths[0][0].Direction.Should().Be(RollupDirection.ToOne);
    }

    [Fact]
    public void Defaults_apply()
    {
        var profile = ActivityRollupProfile.ParseFile(Resource, File("""{"name":"p","version":1,"rootTable":"account"}"""))[0];

        profile.AllowedModes.Should().BeEquivalentTo([RollupMode.Direct, RollupMode.Related, RollupMode.Extended]);
        profile.Paths.Should().BeEmpty();
        (profile.MaxDepth, profile.MaxRelatedRecords, profile.MaxPageSize).Should().Be((3, 500, 100));
    }

    [Fact]
    public void Unknown_property_is_T_BadResource()
    {
        AssertBadResource(() => ActivityRollupProfile.ParseFile(Resource, File("""{"name":"p","version":1,"rootTable":"account","extra":1}""")), "extra");
        AssertBadResource(() => ActivityRollupProfile.ParseFile(Resource, """{"profiles":[],"other":1}"""), "other");
        AssertBadResource(() => ActivityRollupProfile.ParseFile(Resource,
            File("""{"name":"p","version":1,"rootTable":"account","paths":[[{"relationship":"r","nope":1}]]}""")), "nope");
    }

    /// <summary>X.19a final review m1: a key given twice, at the file root, in a profile or in an edge, is T-BadResource.</summary>
    [Theory]
    [InlineData("""{"profiles":[],"profiles":[]}""", "'profiles' appears twice")]
    [InlineData("""{"profiles":[{"name":"p","name":"q","version":1,"rootTable":"account"}]}""", "'name' appears twice")]
    [InlineData("""{"profiles":[{"name":"p","version":1,"rootTable":"account","paths":[[{"relationship":"a","relationship":"b"}]]}]}""",
        "'relationship' appears twice")]
    [InlineData("""{"profiles":[{"name":"p","version":1,"rootTable":"account","paths":[[{"relationship":"a","direction":"toMany","direction":"toOne"}]]}]}""",
        "'direction' appears twice")]
    public void Duplicate_key_is_T_BadResource(string json, string reasonPart) =>
        AssertBadResource(() => ActivityRollupProfile.ParseFile(Resource, json), reasonPart);

    [Theory]
    [InlineData("\"maxDepth\":0")]
    [InlineData("\"maxDepth\":6")]
    [InlineData("\"maxRelatedRecords\":0")]
    [InlineData("\"maxRelatedRecords\":5001")]
    [InlineData("\"maxPageSize\":0")]
    [InlineData("\"maxPageSize\":251")]
    [InlineData("\"maxDepth\":2.5")]
    [InlineData("\"maxDepth\":\"3\"")]
    public void Limits_out_of_range_are_T_BadResource(string limit)
    {
        var name = limit.Split(':')[0].Trim('"');
        AssertBadResource(() => ActivityRollupProfile.ParseFile(Resource, File($$"""{"name":"p","version":1,"rootTable":"account",{{limit}}}""")), name);
    }

    [Fact]
    public void Path_longer_than_maxDepth_is_T_BadResource()
    {
        var json = File("""
            "name":"p","version":1,"rootTable":"account","maxDepth":1,
            "paths":[[{"relationship":"a"},{"relationship":"b"}]]
            """);
        AssertBadResource(() => ActivityRollupProfile.ParseFile(Resource, json), "maxDepth");
    }

    [Fact]
    public void Duplicate_profile_name_in_file_is_T_BadResource()
    {
        var one = """{"name":"p","version":1,"rootTable":"account"}""";
        AssertBadResource(() => ActivityRollupProfile.ParseFile(Resource, $$"""{"profiles":[{{one}},{{one}}]}"""), "'p'");
    }

    [Theory]
    [InlineData("""{"version":1,"rootTable":"account"}""", "name")]
    [InlineData("""{"name":"","version":1,"rootTable":"account"}""", "name")]
    [InlineData("""{"name":"p","version":1}""", "rootTable")]
    [InlineData("""{"name":"p","version":1,"rootTable":""}""", "rootTable")]
    [InlineData("""{"name":"p","rootTable":"account"}""", "version")]
    [InlineData("""{"name":"p","version":0,"rootTable":"account"}""", "version")]
    [InlineData("""{"name":"p","version":1,"rootTable":"account","allowedModes":["direct"]}""", "allowedModes")]
    [InlineData("""{"name":"p","version":1,"rootTable":"account","paths":[[{"relationship":"r","direction":"ToMany"}]]}""", "direction")]
    [InlineData("""{"name":"p","version":1,"rootTable":"account","paths":[[{"direction":"toMany"}]]}""", "relationship")]
    public void Missing_or_invalid_required_values_are_T_BadResource(string profile, string reasonPart) =>
        AssertBadResource(() => ActivityRollupProfile.ParseFile(Resource, $$"""{"profiles":[{{profile}}]}"""), reasonPart);

    [Theory]
    [InlineData("not json", "not valid JSON")]
    [InlineData("[]", "JSON object")]
    [InlineData("""{"profiles":{}}""", "must be an array")]
    [InlineData("""{}""", "must be an array")]
    [InlineData("", "not valid JSON")]
    public void Malformed_file_is_T_BadResource(string json, string reasonPart) =>
        AssertBadResource(() => ActivityRollupProfile.ParseFile(Resource, json), reasonPart);

    [Fact]
    public void Hash_changes_when_paths_change_and_not_with_whitespace()
    {
        const string compact = """{"profiles":[{"name":"p","version":1,"rootTable":"account","paths":[[{"relationship":"a"}]]}]}""";
        const string spaced = """
            { "profiles" : [ { "rootTable" : "account", "name" : "p",
                "version" : 1, "paths" : [ [ { "relationship" : "a" } ] ] } ] }
            """;
        const string otherPath = """{"profiles":[{"name":"p","version":1,"rootTable":"account","paths":[[{"relationship":"b"}]]}]}""";
        const string explicitDefaults = """{"profiles":[{"name":"p","version":1,"rootTable":"account","maxDepth":3,"paths":[[{"relationship":"a"}]]}]}""";

        var hash = ActivityRollupProfile.ParseFile(Resource, compact)[0].Hash;

        ActivityRollupProfile.ParseFile(Resource, spaced)[0].Hash.Should().Be(hash);
        ActivityRollupProfile.ParseFile(Resource, explicitDefaults)[0].Hash.Should().Be(hash);
        ActivityRollupProfile.ParseFile(Resource, otherPath)[0].Hash.Should().NotBe(hash);
    }
}
