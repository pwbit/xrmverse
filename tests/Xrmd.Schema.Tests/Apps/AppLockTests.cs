using FluentAssertions;
using Xrmd.Schema.Apps;

namespace Xrmd.Schema.Tests.Apps;

public class AppLockTests
{
    [Fact]
    public void Lock_round_trips_and_is_sorted()
    {
        var lockFile = new AppLock("ProjectTracker", "org.example.com", Guid.Parse("0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0"), new Dictionary<string, string> { ["view:b"] = "sha256:2", ["column:a.x"] = "sha256:1", ["app:z"] = "sha256:3" });
        var text = lockFile.Write();
        text.Should().Be("{\n  \"components\": {\n    \"app:z\": \"sha256:3\",\n    \"column:a.x\": \"sha256:1\",\n    \"view:b\": \"sha256:2\"\n  },\n  \"organization\": \"org.example.com\",\n  \"organizationId\": \"0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0\",\n  \"solution\": \"ProjectTracker\",\n  \"version\": 1\n}\n");
        var read = AppLock.Read(text);
        read.Solution.Should().Be("ProjectTracker");
        read.Organization.Should().Be("org.example.com");
        read.OrganizationId.Should().Be(Guid.Parse("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0"));
        read.Components.Should().Equal(lockFile.Components);
        read.Write().Should().Be(text);
    }

    [Fact]
    public void Lock_with_unknown_key_is_refused()
    {
        var ex = Assert.Throws<AppDefinitionException>(() => AppLock.Read("{\n  \"version\": 1,\n  \"extra\": 1,\n  \"solution\": \"S\",\n  \"organization\": \"o\",\n  \"components\": {}\n}"));
        ex.Message.Should().Contain("extra");
        (ex.Line, ex.Column).Should().Be((3L, 3L));
    }

    [Fact]
    public void Lock_with_another_version_is_refused()
    {
        var ex = Assert.Throws<AppDefinitionException>(() => AppLock.Read("{ \"version\": 2, \"solution\": \"S\", \"organization\": \"o\", \"components\": {} }"));
        ex.Message.Should().Contain("version 2");
        ex.Line.Should().Be(1);
    }

    [Fact]
    public void Lock_that_is_not_json_is_refused_with_a_position()
    {
        var ex = Assert.Throws<AppDefinitionException>(() => AppLock.Read("{\n  \"version\": \n"));
        ex.Line.Should().BeGreaterThan(1);
    }

    [Fact]
    public void Lock_with_content_after_the_object_is_refused()
    {
        var ex = Assert.Throws<AppDefinitionException>(() => AppLock.Read("{ \"version\": 1, \"solution\": \"S\", \"organization\": \"o\", \"components\": {} }\n{}"));
        ex.Message.Should().Contain("after");
        ex.Line.Should().Be(2);
    }

    [Fact]
    public void Truncated_lock_reports_where_it_ends_not_a_missing_key()
    {
        var ex = Assert.Throws<AppDefinitionException>(() => AppLock.Read("{\n  \"version\": 1,\n  \"solution\": \"S\""));
        ex.Message.Should().NotContain("has no '");
        ex.Line.Should().BeGreaterThan(1);
    }

    [Fact]
    public void Lock_without_organization_id_is_refused()
    {
        var ex = Assert.Throws<AppDefinitionException>(() => AppLock.Read("{ \"version\": 1, \"solution\": \"S\", \"organization\": \"o\", \"components\": {} }"));
        ex.Message.Should().Contain("has no 'organizationId'");
    }

    [Fact]
    public void Lock_with_an_organization_id_that_is_not_a_guid_is_refused()
    {
        var ex = Assert.Throws<AppDefinitionException>(() => AppLock.Read("{\n  \"organizationId\": \"acme\",\n  \"version\": 1\n}"));
        ex.Message.Should().Contain("not a GUID");
        ex.Line.Should().Be(2);
    }

    private const string Table =
        "{ \"logicalName\": \"account\", \"schemaName\": \"Account\", \"displayName\": \"Account\", \"collectionName\": null, \"description\": null, " +
        "\"ownershipType\": \"UserOwned\", \"primaryIdAttribute\": \"accountid\", \"primaryNameAttribute\": \"name\", \"entitySetName\": \"accounts\", " +
        "\"isActivity\": false, \"columns\": {}, \"oneToMany\": [], \"views\": [] }";

    private static string WithSnapshot(string snapshot) =>
        "{\n  \"components\": {},\n  \"organization\": \"o\",\n  \"organizationId\": \"0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0\",\n  \"snapshot\": " + snapshot +
        ",\n  \"solution\": \"S\",\n  \"version\": 1\n}\n";

    [Fact]
    public void Lock_with_a_valid_snapshot_reads()
    {
        var read = AppLock.Read(WithSnapshot("{ \"tables\": [" + Table + "], \"roles\": [] }"));
        read.Snapshot!.Tables.Should().ContainKey("ACCOUNT");
    }

    [Theory]
    [InlineData("null", "an object")]
    [InlineData("[]", "an object")]
    [InlineData("{ \"tables\": null, \"roles\": [] }", "'tables' is missing")]
    [InlineData("{ \"tables\": [], \"roles\": null }", "'roles' is missing")]
    [InlineData("{ \"tables\": [null], \"roles\": [] }", "a table is null")]
    [InlineData("{ \"tables\": [{ \"logicalName\": \"account\" }], \"roles\": [] }", "the table 'account' lacks")]
    [InlineData("{ \"tables\": [TABLE, TABLE], \"roles\": [] }", "the table 'account' is there twice")]
    [InlineData("{ \"tables\": [], \"roles\": [null] }", "a role is incomplete")]
    [InlineData("{ \"tables\": [], \"roles\": [], \"extra\": 1 }", "wrong shape")]
    [InlineData("{ \"tables\": 3, \"roles\": [] }", "wrong shape")]
    public void Lock_with_a_malformed_snapshot_is_an_app_definition_error(string snapshot, string message)
    {
        var ex = Assert.Throws<AppDefinitionException>(() => AppLock.Read(WithSnapshot(snapshot.Replace("TABLE", Table, StringComparison.Ordinal))));
        ex.Message.Should().Contain(message);
        ex.Line.Should().BeGreaterThan(1);
    }
}
