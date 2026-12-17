using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions.Sdk;
using Xrmd.Model.Records;
using Record = Xrmd.Model.Records.Record;
using S = Xrmd.Metadata.WorkflowSchema;

namespace Xrmd.Workflows.Tests;

/// <summary>
/// The pipeline hook's read of a <c>workflow</c> write's Target, the model twin the chain mirror reads in from the caller's SDK Target
/// (S.2h1c, Decision 2; S.2h1d, Decision 5): a collection with a null element, which a
/// pre-operation plug-in may put in the Target, gives what the SDK reads gave: in a column the row reads, the
/// <see cref="InvalidCastException"/> text of <c>GetAttributeValue</c>; in a column it does not read, or in the related records, no
/// exception, the value kept for the core.
/// </summary>
public sealed class WorkflowHookTargetTests
{
    private static readonly Guid Id = new("5c2e1c00-0000-4000-8000-0000000000a1");

    private static Entity Target(string column, object? value) => new(S.Table, Id) { [S.Name] = "Hook target", [column] = value };

    private static OptionSetValueCollection NullElement() => [null!];

    [Fact]
    public void A_null_element_in_an_option_column_gives_the_sdk_cast_text()
    {
        var target = Target(S.ModeColumn, NullElement());
        var sdk = target.Invoking(t => t.GetAttributeValue<OptionSetValue>(S.ModeColumn)).Should().Throw<InvalidCastException>().Which.Message;

        var read = () => WorkflowStore.FromRecord((Record)new SdkMirror().In(target)!);

        read.Should().Throw<InvalidCastException>().WithMessage(sdk).And.Message.Should()
            .Be("Unable to cast object of type 'Microsoft.Xrm.Sdk.OptionSetValueCollection' to type 'Microsoft.Xrm.Sdk.OptionSetValue'.");
    }

    [Fact]
    public void A_null_element_in_a_text_column_gives_the_sdk_cast_text()
    {
        var target = Target(S.Description, NullElement());
        var sdk = target.Invoking(t => t.GetAttributeValue<string>(S.Description)).Should().Throw<InvalidCastException>().Which.Message;

        var read = () => WorkflowStore.FromRecord((Record)new SdkMirror().In(target)!);

        read.Should().Throw<InvalidCastException>().WithMessage(sdk).And.Message.Should()
            .Be("Unable to cast object of type 'Microsoft.Xrm.Sdk.OptionSetValueCollection' to type 'System.String'.");
    }

    [Fact]
    public void A_null_element_in_a_column_the_row_does_not_read_passes_and_is_kept()
    {
        var target = Target("xrmv_tags", NullElement());
        target.RelatedEntities[new Relationship("xrmv_workflow_tags")] = new EntityCollection { Entities = { null! } };

        var record = (Record)new SdkMirror().In(target)!;
        var row = WorkflowStore.FromRecord(record);

        row.Name.Should().Be("Hook target");
        record["xrmv_tags"].Should().BeOfType<ChoiceValues>().Which.Should().ContainSingle().Which.Should().BeNull();
        record.RelatedRecords.Should().ContainSingle().Which.Value.Records.Should().ContainSingle().Which.Should().BeNull();
    }
}
