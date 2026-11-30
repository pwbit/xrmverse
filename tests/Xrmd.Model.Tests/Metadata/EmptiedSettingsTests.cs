using FluentAssertions;
using Xrmd.Model.Metadata;

namespace Xrmd.Model.Tests.Metadata;

/// <summary>
/// S.2e3c3b2b2, Task 2 (Decision 2): the properties a kept empty setting made null travel beside the model copy, per instance, and
/// never in its JSON.
/// </summary>
public sealed class EmptiedSettingsTests
{
    [Fact]
    public void Marks_are_kept_per_instance()
    {
        var column = Emptied();

        EmptiedSettings.Mark(column, ["AttributeType", "AttributeTypeName"]);

        EmptiedSettings.Of(column).Should().Equal("AttributeType", "AttributeTypeName");
        EmptiedSettings.Of(new TextColumn()).Should().BeEmpty();
        EmptiedSettings.Mark(column, []);
        EmptiedSettings.Of(column).Should().BeEmpty();
    }

    [Fact]
    public void A_clone_has_no_mark()
    {
        var marked = Emptied();
        EmptiedSettings.Mark(marked, ["AttributeType", "AttributeTypeName"]);

        EmptiedSettings.Of(MetadataJson.Clone(marked)).Should().BeEmpty();
        MetadataJson.SerializeColumn(marked).Should().Be(MetadataJson.SerializeColumn(Emptied()), "the mark is not JSON");
    }

    [Fact]
    public void Emptied_settings_are_sdk_free()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Xrmd.Model", "Metadata", "EmptiedSettings.cs"));

        text.Should().NotContain("Microsoft.");
    }

    private static TextColumn Emptied() =>
        new() { LogicalName = "new_name", SchemaName = "new_Name", AttributeType = null, AttributeTypeName = null };

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }
}
