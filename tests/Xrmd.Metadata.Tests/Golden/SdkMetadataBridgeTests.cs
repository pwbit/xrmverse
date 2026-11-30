using FluentAssertions;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata.Tests.Golden;

/// <summary>
/// S.2b1, Task 6: the bridge converts SDK metadata to the own model and back; both serializers write the same JSON, so
/// each direction, through the bridge, must reproduce the golden text.
/// </summary>
public sealed class SdkMetadataBridgeTests
{
    public static TheoryData<string> Names()
    {
        var data = new TheoryData<string>();
        foreach (var (name, _, _) in MetadataCorpus.Entries)
            if (name != UnreadableBySdk) data.Add(name);
        return data;
    }

    // The reflection-filled entity carries members the SDK serializer cannot read back at all (Privileges: no usable
    // constructor; Keys[].AsyncJob: an abstract KeyAttributeCollection). It is a corpus artefact, not stored metadata;
    // the bridge tests cover every other entry, and the seed tables stand for the entity root.
    private const string UnreadableBySdk = "full/EntityMetadata";

    [Theory]
    [MemberData(nameof(Names))]
    public void Sdk_to_model_to_sdk_writes_the_golden_text(string name)
    {
        var (_, root, golden) = MetadataCorpus.Entries.First(e => e.Name == name);

        var written = root switch
        {
            MetadataCorpus.Table => MetadataSerializer.Serialize(SdkMetadataBridge.ToSdk(SdkMetadataBridge.ToModel(MetadataSerializer.Deserialize(golden)))),
            MetadataCorpus.Column => MetadataSerializer.SerializeAttribute(SdkMetadataBridge.ToSdk(SdkMetadataBridge.ToModel(MetadataSerializer.DeserializeAttribute(golden)))),
            MetadataCorpus.Choiceset => MetadataSerializer.SerializeOptionSet(SdkMetadataBridge.ToSdk(SdkMetadataBridge.ToModel(MetadataSerializer.DeserializeOptionSet(golden)))),
            MetadataCorpus.Relationship => MetadataSerializer.SerializeRelationship(SdkMetadataBridge.ToSdk(SdkMetadataBridge.ToModel(MetadataSerializer.DeserializeRelationship(golden)))),
            _ => throw new InvalidOperationException($"Unknown root {root}."),
        };

        written.Should().Be(golden);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Model_to_sdk_to_model_writes_the_golden_text(string name)
    {
        var (_, root, golden) = MetadataCorpus.Entries.First(e => e.Name == name);

        var written = root switch
        {
            MetadataCorpus.Table => MetadataJson.Serialize(SdkMetadataBridge.ToModel(SdkMetadataBridge.ToSdk(MetadataJson.DeserializeTable(golden)))),
            MetadataCorpus.Column => MetadataJson.SerializeColumn(SdkMetadataBridge.ToModel(SdkMetadataBridge.ToSdk(MetadataJson.DeserializeColumn(golden)))),
            MetadataCorpus.Choiceset => MetadataJson.SerializeChoiceSet(SdkMetadataBridge.ToModel(SdkMetadataBridge.ToSdk(MetadataJson.DeserializeChoiceSet(golden)))),
            MetadataCorpus.Relationship => MetadataJson.SerializeRelationship(SdkMetadataBridge.ToModel(SdkMetadataBridge.ToSdk(MetadataJson.DeserializeRelationship(golden)))),
            _ => throw new InvalidOperationException($"Unknown root {root}."),
        };

        written.Should().Be(golden);
    }

    [Fact]
    public void Sdk_cannot_read_privileges_or_key_async_job()
    {
        var (_, _, golden) = MetadataCorpus.Entries.First(e => e.Name == UnreadableBySdk);

        var act = () => MetadataSerializer.Deserialize(golden);

        act.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void Runtime_types_are_kept()
    {
        var sdk = new StringAttributeMetadata("name") { SchemaName = "Name" };
        var column = SdkMetadataBridge.ToModel(sdk);
        column.Should().BeOfType<TextColumn>();
        SdkMetadataBridge.ToSdk(column).Should().BeOfType<StringAttributeMetadata>();

        var relationship = new OneToManyRelationshipMetadata { SchemaName = "a_b" };
        var model = SdkMetadataBridge.ToModel(relationship);
        model.Should().BeOfType<OneToManyRelationship>();
        SdkMetadataBridge.ToSdk(model).Should().BeOfType<OneToManyRelationshipMetadata>();

        var choiceSet = new OptionSetMetadata { Name = "os" };
        SdkMetadataBridge.ToModel(choiceSet).Should().BeOfType<ChoiceSet>();
        SdkMetadataBridge.ToSdk(SdkMetadataBridge.ToModel(choiceSet)).Should().BeOfType<OptionSetMetadata>();
    }

    /// <summary>S.2e3c3b2b1, Decision 5: the SDK form of a read's result keeps the array types the SDK responses held.</summary>
    [Fact]
    public void To_sdk_result_keeps_the_array_types()
    {
        var tables = new TableDefinition[] { new() { LogicalName = "a", SchemaName = "A" }, new() { LogicalName = "b", SchemaName = "B" } };
        var entities = SdkMetadataBridge.ToSdkResult(tables).Should().BeOfType<EntityMetadata[]>().Subject;
        entities.Select(e => e.LogicalName).Should().Equal("a", "b");

        var choiceSets = new ChoiceSetBase[] { new ChoiceSet { Name = "os" }, new BooleanChoiceSet { Name = "two" } };
        var optionSets = SdkMetadataBridge.ToSdkResult(choiceSets).Should().BeOfType<OptionSetMetadataBase[]>().Subject;
        optionSets.Select(o => o.GetType()).Should().Equal(typeof(OptionSetMetadata), typeof(BooleanOptionSetMetadata));

        SdkMetadataBridge.ToSdkResult(new TableDefinition { LogicalName = "a", SchemaName = "A" }).Should().BeOfType<EntityMetadata>();
        SdkMetadataBridge.ToSdkResult(new TextColumn { LogicalName = "name" }).Should().BeOfType<StringAttributeMetadata>();
        SdkMetadataBridge.ToSdkResult(new ManyToManyRelationship { SchemaName = "a_b" }).Should().BeOfType<ManyToManyRelationshipMetadata>();
        SdkMetadataBridge.ToSdkResult(new ChoiceSet { Name = "os" }).Should().BeOfType<OptionSetMetadata>();

        const string text = "text";
        SdkMetadataBridge.ToSdkResult(text).Should().BeSameAs(text);
        SdkMetadataBridge.ToSdkResult(null).Should().BeNull();
    }

    /// <summary>
    /// S.2e3c3b2b2, Task 2 (Decision 2): the properties a column or table is marked with (<see cref="EmptiedSettings"/>) are null on its
    /// SDK form, where the SDK constructor sets a default; a table's attributes are matched by index.
    /// </summary>
    [Fact]
    public void Marked_nulls_cross_the_bridge()
    {
        var text = EmptiedText();
        EmptiedSettings.Mark(text, ["AttributeType", "AttributeTypeName"]);
        var sdkText = SdkMetadataBridge.ToSdk(text);
        sdkText.AttributeType.Should().BeNull();
        sdkText.AttributeTypeName.Should().BeNull();

        var file = new FileColumn { LogicalName = "new_doc", SchemaName = "new_Doc", IsValidForCreate = null, IsValidForUpdate = null };
        EmptiedSettings.Mark(file, ["IsValidForCreate", "IsValidForUpdate"]);
        var sdkFile = SdkMetadataBridge.ToSdk(file);
        sdkFile.IsValidForCreate.Should().BeNull();
        sdkFile.IsValidForUpdate.Should().BeNull();

        var table = new TableDefinition
        {
            LogicalName = "new_t", SchemaName = "new_T",
            Attributes = [new TextColumn { LogicalName = "new_other", SchemaName = "new_Other" }, text],
        };
        var entity = SdkMetadataBridge.ToSdk(table);
        entity.Attributes[1].AttributeType.Should().BeNull();
        entity.Attributes[0].AttributeType.Should().NotBeNull();
    }

    /// <summary>S.2e3c3b2b2, Task 2 (Decision 2): no general null → null rule; an unmarked null takes the SDK constructor's default.</summary>
    [Fact]
    public void Unmarked_null_takes_the_constructor_default()
    {
        SdkMetadataBridge.ToSdk(EmptiedText()).AttributeType.Should().Be(AttributeTypeCode.String);
    }

    private static TextColumn EmptiedText() =>
        new() { LogicalName = "new_name", SchemaName = "new_Name", AttributeType = null, AttributeTypeName = null };

    /// <summary>S.2e3c3b2b1, Decision 4: <see cref="MetadataFilters"/> has the values of the SDK's entity filters, member by member.</summary>
    [Fact]
    public void Metadata_filters_have_the_sdk_values()
    {
        var names = Enum.GetNames<EntityFilters>();
        names.Should().BeEquivalentTo(Enum.GetNames<MetadataFilters>());
        foreach (var name in names)
            ((int)Enum.Parse<MetadataFilters>(name)).Should().Be((int)Enum.Parse<EntityFilters>(name), name);
    }
}
