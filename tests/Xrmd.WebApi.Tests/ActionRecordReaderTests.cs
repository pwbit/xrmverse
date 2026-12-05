using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// S.2f6b2b, Decision 6: <c>ActionController.ReadRecord</c> is the model twin of the reading <c>ActionController.ReadEntity</c> did
/// before it became <c>ReadRecord</c>'s SDK shim (<see cref="ReadAsBefore"/>). For every body, the SDK twin of the record it reads
/// (<see cref="SdkRecords.ToSdk(Record)"/>) and the entity of today's <c>ReadEntity</c> have the logical name, id, attributes (in
/// order) and key attributes of the entity read as before, and every body refused before is refused with the same 400 text. Both
/// members are internal, so they are called by reflection.
/// </summary>
public class ActionRecordReaderTests
{
    private const string Operation = "CreateMultiple", Parameter = "Targets";
    private static readonly Guid Id = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6b2b601");
    private static readonly Guid SensorRow = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6b2b602");

    internal static EntityMetadata Entity(string logicalName, string setName, string? tableType, params AttributeMetadata[] attributes)
    {
        var e = new EntityMetadata { LogicalName = logicalName, EntitySetName = setName, OwnershipType = OwnershipTypes.UserOwned, TableType = tableType };
        e.SetAttributes(SystemAttributes.Complete(e, attributes));
        return e;
    }

    internal static readonly EntityMetadata Sensor = Entity("new_sensor", "new_sensors", ElasticTables.TableTypeElastic,
        new StringAttributeMetadata { LogicalName = "new_name", MaxLength = 100 },
        new IntegerAttributeMetadata { LogicalName = "new_value" });

    internal static readonly EntityMetadata Project = Entity("pb_project", "pb_projects", null,
        new StringAttributeMetadata { LogicalName = "pb_name", MaxLength = 100 },
        new LookupAttributeMetadata { LogicalName = "pb_sensorid", Targets = ["new_sensor"] },
        new StringAttributeMetadata { LogicalName = "pb_sensoridpid", MaxLength = 100 });

    private static readonly FakeStore Store = new(Sensor, Project);

    private static readonly Type ActionControllerType =
        typeof(ODataJson).Assembly.GetType("Xrmd.WebApi.ActionController") ?? throw new InvalidOperationException("Xrmd.WebApi.ActionController not found");

    private static readonly Type[] Signature = [typeof(string), typeof(string), typeof(JsonNode), typeof(IMetadataStore), typeof(string)];

    private static readonly MethodInfo ReadRecordMethod =
        ActionControllerType.GetMethod("ReadRecord", BindingFlags.NonPublic | BindingFlags.Static, null, Signature, null)
        ?? throw new InvalidOperationException("ActionController.ReadRecord not found");

    private static readonly MethodInfo ReadEntityMethod =
        ActionControllerType.GetMethod("ReadEntity", BindingFlags.NonPublic | BindingFlags.Static, null, Signature, null)
        ?? throw new InvalidOperationException("ActionController.ReadEntity not found");

    private static object Invoke(MethodInfo method, JsonNode node, string? defaultTable)
    {
        try
        {
            return method.Invoke(null, [Operation, Parameter, node, Store, defaultTable])!;
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    private static Record ReadRecord(JsonNode node, string? defaultTable) => (Record)Invoke(ReadRecordMethod, node, defaultTable);

    private static Entity ReadEntity(JsonNode node, string? defaultTable) => (Entity)Invoke(ReadEntityMethod, node, defaultTable);

    /// <summary>
    /// The reading <c>ActionController.ReadEntity</c> did before S.2f6b2b (commit 89914c69), written out: the body read by
    /// <see cref="ODataJson.FromJson"/>, then the primary key, when present, set as <see cref="Microsoft.Xrm.Sdk.Entity.Id"/>, with
    /// the same refusals.
    /// </summary>
    private static Entity ReadAsBefore(JsonNode node, string? defaultTable)
    {
        static XrmdFaultException Invalid(string problem) =>
            XrmdFaultException.InvalidArgument($"The parameter '{Parameter}' of operation '{Operation}' {problem}.");
        static string TypeName(string type)
        {
            type = type.TrimStart('#');
            return type.StartsWith("Microsoft.Dynamics.CRM.", StringComparison.Ordinal) ? type["Microsoft.Dynamics.CRM.".Length..] : type;
        }

        if (node is not JsonObject body) throw Invalid("must be an entity (Microsoft.Dynamics.CRM.crmbaseentity) object");
        var type = body["@odata.type"] is JsonValue t && t.TryGetValue<string>(out var typeName) ? TypeName(typeName) : defaultTable;
        if (type is null) throw Invalid("must carry '@odata.type' naming its entity type");
        var m = Store.GetTable(type) ?? throw Invalid($"names the entity type '{type}', which does not exist");
        Entity entity;
        try
        {
            entity = ODataJson.FromJson(body, m, Store);
        }
        catch (XrmdFaultException ex) when (ex.ErrorCode == ErrorCodes.InvalidArgument)
        {
            throw Invalid($"is not a valid '{m.LogicalName}' record: {ex.Message.TrimEnd('.')}");
        }
        if (entity.Attributes.TryGetValue(SystemAttributes.PrimaryIdName(m), out var id) && id is Guid key) entity.Id = key;
        return entity;
    }

    private const string Reads = "";
    private const string Refused = "The parameter 'Targets' of operation 'CreateMultiple' ";

    /// <summary>
    /// Each body, the default table, and <see cref="Reads"/> for a body that is read or the start of the 400 text of its refusal.
    /// </summary>
    public static TheoryData<string, string?, string> Bodies => new()
    {
        { """{ "@odata.type": "Microsoft.Dynamics.CRM.new_sensor", "new_name": "a", "new_value": 5 }""", null, Reads },
        { """{ "@odata.type": "#Microsoft.Dynamics.CRM.new_sensor", "new_name": "a" }""", null, Reads },
        { """{ "@odata.type": "new_sensor", "new_name": "a" }""", null, Reads },
        { """{ "@odata.type": "#new_sensor", "new_name": "a" }""", null, Reads },
        { """{ "new_name": "a", "new_value": 7 }""", "new_sensor", Reads },
        { """{ "@odata.type": "Microsoft.Dynamics.CRM.new_sensor", "new_name": "a" }""", "pb_project", Reads },
        { $$"""{ "@odata.type": "Microsoft.Dynamics.CRM.new_sensor", "new_sensorid": "{{Id}}", "new_value": 1 }""", null, Reads },
        { $$"""{ "@odata.type": "Microsoft.Dynamics.CRM.new_sensor", "new_sensorid": "{{Id}}", "partitionid": "p1", "new_value": 1 }""", null, Reads },
        { """{ "@odata.type": "Microsoft.Dynamics.CRM.new_sensor", "partitionid": "p1", "ttlinseconds": 60 }""", null, Reads },
        { $$"""{ "@odata.type": "Microsoft.Dynamics.CRM.pb_project", "pb_projectid": "{{Id}}", "pb_name": "x", "pb_sensorid@odata.bind": "/new_sensors(new_sensorid={{SensorRow}},partitionid='p1')" }""", null, Reads },
        { $$"""{ "pb_name": "x", "pb_sensorid@odata.bind": "new_sensors({{SensorRow}})" }""", "pb_project", Reads },
        { """{ "@odata.type": "Microsoft.Dynamics.CRM.new_sensor" }""", null, Reads },
        { """[ { "@odata.type": "Microsoft.Dynamics.CRM.new_sensor" } ]""", null, Refused + "must be an entity (Microsoft.Dynamics.CRM.crmbaseentity) object." },
        { "\"new_sensor\"", "new_sensor", Refused + "must be an entity (Microsoft.Dynamics.CRM.crmbaseentity) object." },
        { "42", null, Refused + "must be an entity (Microsoft.Dynamics.CRM.crmbaseentity) object." },
        { """{ "new_name": "a" }""", null, Refused + "must carry '@odata.type' naming its entity type." },
        { """{ "@odata.type": 5, "new_name": "a" }""", null, Refused + "must carry '@odata.type' naming its entity type." },
        { """{ "@odata.type": "Microsoft.Dynamics.CRM.nothing", "new_name": "a" }""", null, Refused + "names the entity type 'nothing', which does not exist." },
        { """{ "new_name": "a" }""", "nothing", Refused + "names the entity type 'nothing', which does not exist." },
        { """{ "@odata.type": "Microsoft.Dynamics.CRM.new_sensor", "new_bogus": "a" }""", null, Refused + "is not a valid 'new_sensor' record: " },
        { """{ "@odata.type": "Microsoft.Dynamics.CRM.new_sensor", "new_value": "five" }""", null, Refused + "is not a valid 'new_sensor' record: " },
        { """{ "@odata.type": "Microsoft.Dynamics.CRM.pb_project", "pb_sensorid": "x" }""", null, Refused + "is not a valid 'pb_project' record: " },
        { """{ "@odata.type": "Microsoft.Dynamics.CRM.pb_project", "pb_sensorid@odata.bind": "nowhere(1)" }""", null, Refused + "is not a valid 'pb_project' record: " },
    };

    /// <summary>
    /// The record <c>ReadRecord</c> reads, as its SDK twin, is the entity read as before (<see cref="ReadAsBefore"/>), and so is the
    /// entity of today's <c>ReadEntity</c>; a body refused before is refused by both with the same 400 text, which starts as the row
    /// says.
    /// </summary>
    [Theory]
    [MemberData(nameof(Bodies))]
    public void Read_record_is_the_model_twin_of_read_entity(string json, string? defaultTable, string refusal)
    {
        if (refusal != Reads)
        {
            var before = FluentActions.Invoking(() => ReadAsBefore(JsonNode.Parse(json)!, defaultTable))
                .Should().Throw<XrmdFaultException>().Which;
            before.HttpStatus.Should().Be(400);
            before.Message.Should().StartWith(refusal);
            foreach (var read in new Action[] { () => ReadRecord(JsonNode.Parse(json)!, defaultTable), () => ReadEntity(JsonNode.Parse(json)!, defaultTable) })
            {
                var fault = FluentActions.Invoking(read).Should().Throw<XrmdFaultException>().Which;
                fault.HttpStatus.Should().Be(400);
                fault.ErrorCode.Should().Be(before.ErrorCode);
                fault.Message.Should().Be(before.Message).And.StartWith(refusal);
            }
            return;
        }

        var expected = ReadAsBefore(JsonNode.Parse(json)!, defaultTable);
        var record = ReadRecord(JsonNode.Parse(json)!, defaultTable);
        record.Id.Should().Be(expected.Id);
        foreach (var entity in new[] { SdkRecords.ToSdk(record), ReadEntity(JsonNode.Parse(json)!, defaultTable) })
        {
            entity.LogicalName.Should().Be(expected.LogicalName);
            entity.Id.Should().Be(expected.Id);
            entity.Attributes.Select(a => a.Key).Should().Equal(expected.Attributes.Select(a => a.Key));
            foreach (var (name, value) in expected.Attributes)
                entity[name].Should().BeEquivalentTo(value, o => o.RespectingRuntimeTypes(), name);
            entity.KeyAttributes.Should().BeEquivalentTo(expected.KeyAttributes);
        }
    }
}
