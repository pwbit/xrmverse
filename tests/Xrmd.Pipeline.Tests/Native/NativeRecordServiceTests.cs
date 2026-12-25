using FluentAssertions;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Pipeline.Native;
using Xrmd.Plugins;
using ApiRecord = Xrmd.Plugins.Record;
using ModelRecord = Xrmd.Model.Records.Record;

namespace Xrmd.Pipeline.Tests.Native;

/// <summary>The answers of a native plug-in's record service calls (S.4a, Decision 11).</summary>
public sealed class NativeRecordServiceTests
{
    [Fact]
    public void An_answer_is_converted_to_its_api_value()
    {
        var id = Guid.NewGuid();
        var response = new Response { Results = { ["Entity"] = new ModelRecord("account", id) { ["name"] = "Contoso" }, ["id"] = id } };

        var record = NativeRecordService.Answer<ApiRecord>(response, "Entity");

        record.Id.Should().Be(id);
        record["name"].Should().Be("Contoso");
        NativeRecordService.Answer<Guid>(response, "id").Should().Be(id);
    }

    [Fact]
    public void A_missing_answer_is_a_refused_call_not_a_null()
    {
        var act = () => NativeRecordService.Answer<ApiRecord>(new Response(), "Entity");

        var refused = act.Should().ThrowExactly<RecordServiceException>().Which;
        refused.ErrorCode.Should().Be(ErrorCodes.Unexpected);
        refused.Message.Should().Be(
            "The answer of the server has no value 'Entity' of type Xrmd.Plugins.Record that a native plug-in can read.");
    }

    [Fact]
    public void An_answer_the_api_cannot_read_is_a_refused_call()
    {
        var response = new Response { Results = { ["EntityCollection"] = new ColumnSelection() } };

        var act = () => NativeRecordService.Answer<RecordList>(response, "EntityCollection");

        act.Should().ThrowExactly<RecordServiceException>().Which.ErrorCode.Should().Be(ErrorCodes.Unexpected);
    }
}
