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
using Xrmd.Model.Records;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// S.2f6c3b, Decision 6: <c>ActionController.ReadRecords</c> and <c>AuditEndpoints.ReadRecordReference</c> are the model twins of the
/// readings <c>ActionController.ReadEntities</c> and <c>AuditEndpoints.ReadReference</c> did before they became their SDK shims
/// (<see cref="ReadEntitiesAsBefore"/>, <see cref="ReadReferenceAsBefore"/>), as S.2f6c3a did for <c>ReadQueryPaging</c>
/// (<c>ComputeDoorRequestTests.Paging_reader_twins_agree</c>). For every accepted input, the SDK twin of the model value, the value of
/// today's shim and the value read as before are equal property by property; every input the entities reader refuses is refused by
/// all three with the same fault. <c>AuditEndpoints.ReadReference</c> went with its last caller (S.2f6c4a, Decision 7): its reference is compared with the
/// reading it did before only. The members are internal, so they are called by reflection. The tables are those of
/// <c>ActionRecordReaderTests</c> (an elastic table with a key of two columns, a table with a lookup), with <c>account</c> and
/// <c>contact</c> as the probes' tables.
/// </summary>
public class CustomApiReaderTwinTests
{
    private const string Operation = "xt_f6c3b_all", Parameter = "Ents", RefParameter = "Ref";
    private static readonly Guid Id = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c3b301");
    private static readonly Guid Other = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c3b302");

    private static readonly EntityMetadata Account = ActionRecordReaderTests.Entity("account", "accounts", null,
        new StringAttributeMetadata { LogicalName = "name", MaxLength = 100 });

    private static readonly EntityMetadata Contact = ActionRecordReaderTests.Entity("contact", "contacts", null,
        new StringAttributeMetadata { LogicalName = "firstname", MaxLength = 100 });

    private static readonly FakeStore Store = new(ActionRecordReaderTests.Sensor, ActionRecordReaderTests.Project, Account, Contact);

    private static object? Internal(Type type, string name, Type[] signature, params object?[] arguments)
    {
        var method = type.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static, null, signature, null)
                     ?? throw new InvalidOperationException($"{type.Name}.{name} not found");
        try
        {
            return method.Invoke(null, arguments);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    private static readonly Type ActionControllerType =
        typeof(ODataJson).Assembly.GetType("Xrmd.WebApi.ActionController") ?? throw new InvalidOperationException("Xrmd.WebApi.ActionController not found");

    private static readonly Type[] CollectionSignature = [typeof(string), typeof(string), typeof(JsonNode), typeof(IMetadataStore), typeof(string)];
    private static readonly Type[] ReferenceSignature = [typeof(string), typeof(string), typeof(JsonNode), typeof(IMetadataStore)];

    private static RecordCollection ReadRecords(JsonNode node, string? defaultTable) =>
        (RecordCollection)Internal(ActionControllerType, "ReadRecords", CollectionSignature, Operation, Parameter, node, Store, defaultTable)!;

    // The bodies of the SDK shims ActionController.ReadEntities, ReadEntity and ReadEntityReference had: the model reader they wrapped,
    // as its SDK value (the shims removed, S.2f6c5c, Decision 8).
    private static EntityCollection ReadEntities(JsonNode node, string? defaultTable) => Xrmd.Abstractions.Sdk.SdkRecords.ToSdk(ReadRecords(node, defaultTable));

    private static Entity ReadEntity(JsonNode node, string? defaultTable) =>
        Xrmd.Abstractions.Sdk.SdkRecords.ToSdk((Xrmd.Model.Records.Record)Internal(ActionControllerType, "ReadRecord", CollectionSignature, Operation, Parameter, node, Store, defaultTable)!);

    private static RecordReference ReadRecordReference(JsonNode node) =>
        (RecordReference)Internal(typeof(AuditEndpoints), "ReadRecordReference", ReferenceSignature, Operation, RefParameter, node, Store)!;

    private static EntityReference ReadEntityReference(JsonNode node) =>
        Xrmd.Abstractions.Sdk.SdkRecords.ToSdk((RecordReference)Internal(ActionControllerType, "ReadRecordReference", ReferenceSignature, Operation, RefParameter, node, Store)!);

    /// <summary>A function alias's text as <c>CustomApiJson</c> reads it to JSON (single-quoted strings allowed).</summary>
    private static JsonNode Alias(string text) =>
        JsonNode.Parse((string)Internal(typeof(AuditEndpoints), "DoubleQuoted", [typeof(string)], text)!)!;

    private static bool TrySplitKeySegment(string segment, out string name, out string key)
    {
        object?[] arguments = [segment, null, null];
        var split = (bool)Internal(typeof(ODataJson), "TrySplitKeySegment", [typeof(string), typeof(string).MakeByRefType(), typeof(string).MakeByRefType()],
            arguments)!;
        name = (string)arguments[1]!;
        key = (string)arguments[2]!;
        return split;
    }

    // ---- ActionController.ReadRecords ----------------------------------------------------------------------------------------

    /// <summary>
    /// The reading <c>ActionController.ReadEntities</c> did before it became the shim of <c>ReadRecords</c>, written out: each item
    /// read by today's <c>ReadEntity</c>, the collection's <see cref="EntityCollection.EntityName"/> set when every record is of one
    /// table, with the same refusals.
    /// </summary>
    private static EntityCollection ReadEntitiesAsBefore(JsonNode node, string? defaultTable)
    {
        static XrmdFaultException Invalid(string problem) =>
            XrmdFaultException.InvalidArgument($"The parameter '{Parameter}' of operation '{Operation}' {problem}.");

        if (node is not JsonArray items) throw Invalid("must be a Collection(Microsoft.Dynamics.CRM.crmbaseentity)");
        var collection = new EntityCollection();
        foreach (var item in items)
            collection.Entities.Add(item is null ? throw Invalid("must not hold a null record") : ReadEntity(item, defaultTable));
        if (collection.Entities.Count > 0 && collection.Entities.Select(e => e.LogicalName).Distinct(StringComparer.Ordinal).Count() == 1)
            collection.EntityName = collection.Entities[0].LogicalName;
        return collection;
    }

    /// <summary>Each accepted <c>Collection(crmbaseentity)</c> value as a body holds it, and the parameter's table.</summary>
    public static TheoryData<string, string?> AcceptedCollections => new()
    {
        { "[]", null },
        { "[]", "account" },
        { """[ { "@odata.type": "Microsoft.Dynamics.CRM.account", "name": "a" } ]""", null },
        { $$"""[ { "@odata.type": "#Microsoft.Dynamics.CRM.account", "accountid": "{{Id}}", "name": "a" }, { "@odata.type": "#Microsoft.Dynamics.CRM.account", "name": "b" } ]""", null },
        { $$"""[ { "@odata.type": "#Microsoft.Dynamics.CRM.account", "accountid": "{{Id}}", "name": "f6c3b ents" }, { "@odata.type": "#Microsoft.Dynamics.CRM.contact", "firstname": "f6c3b" } ]""", "account" },
        { """[ { "name": "a" }, { "name": "b" } ]""", "account" },
        { """[ { "name": "a" }, { "@odata.type": "Microsoft.Dynamics.CRM.contact", "firstname": "b" } ]""", "account" },
        { """[ { "@odata.type": "Microsoft.Dynamics.CRM.contact", "firstname": "b" } ]""", "account" },
        { $$"""[ { "@odata.type": "Microsoft.Dynamics.CRM.new_sensor", "new_sensorid": "{{Id}}", "partitionid": "p1", "new_value": 1 } ]""", null },
        { $$"""[ { "new_sensorid": "{{Id}}", "partitionid": "p1" }, { "new_sensorid": "{{Other}}", "new_name": "x" } ]""", "new_sensor" },
        { $$"""[ { "@odata.type": "Microsoft.Dynamics.CRM.pb_project", "pb_projectid": "{{Id}}", "pb_name": "x", "pb_sensorid@odata.bind": "/new_sensors(new_sensorid={{Other}},partitionid='p1')" } ]""", null },
        { """[ { "@odata.type": "Microsoft.Dynamics.CRM.account" }, { "@odata.type": "Microsoft.Dynamics.CRM.new_sensor" }, { "@odata.type": "Microsoft.Dynamics.CRM.contact" } ]""", null },
    };

    /// <summary>Each refused <c>Collection(crmbaseentity)</c> value as a body holds it, and the parameter's table.</summary>
    public static TheoryData<string, string?> RefusedCollections => new()
    {
        { """{ "@odata.type": "Microsoft.Dynamics.CRM.account" }""", "account" },
        { "\"account\"", "account" },
        { "42", null },
        { "[ null ]", "account" },
        { """[ { "name": "a" }, null ]""", "account" },
        { """[ { "name": "a" } ]""", null },
        { """[ "a" ]""", "account" },
        { """[ [ { "name": "a" } ] ]""", "account" },
        { """[ { "@odata.type": "Microsoft.Dynamics.CRM.nothing" } ]""", null },
        { """[ { "name": "a" } ]""", "nothing" },
        { """[ { "@odata.type": "Microsoft.Dynamics.CRM.account", "bogus": "a" } ]""", null },
        { """[ { "@odata.type": "Microsoft.Dynamics.CRM.new_sensor", "new_value": "five" } ]""", null },
        { """[ { "@odata.type": "Microsoft.Dynamics.CRM.pb_project", "pb_sensorid@odata.bind": "nowhere(1)" } ]""", null },
    };

    /// <summary>
    /// For every accepted collection, the SDK twin of <c>ReadRecords</c>' <see cref="RecordCollection"/> equals, property by property and
    /// record by record, the <see cref="EntityCollection"/> of <c>ReadEntities</c> and of the reading it did before.
    /// </summary>
    [Theory]
    [MemberData(nameof(AcceptedCollections))]
    public void Record_collection_reader_twins_agree(string json, string? defaultTable)
    {
        var expected = ReadEntitiesAsBefore(JsonNode.Parse(json)!, defaultTable);
        var model = ReadRecords(JsonNode.Parse(json)!, defaultTable);
        model.EntityName.Should().Be(expected.EntityName);
        model.Records.Select(r => (r.LogicalName, r.Id)).Should().Equal(expected.Entities.Select(e => (e.LogicalName, e.Id)));
        ShouldEqual(SdkRecords.ToSdk(model), expected);
        ShouldEqual(ReadEntities(JsonNode.Parse(json)!, defaultTable), expected);
    }

    /// <summary>Every refused collection gives the same fault, code, status and text, from both readers and as before.</summary>
    [Theory]
    [MemberData(nameof(RefusedCollections))]
    public void Record_collection_reader_twins_refuse_alike(string json, string? defaultTable)
    {
        var before = FluentActions.Invoking(() => ReadEntitiesAsBefore(JsonNode.Parse(json)!, defaultTable)).Should().Throw<XrmdFaultException>().Which;
        before.HttpStatus.Should().Be(400);
        before.Message.Should().StartWith($"The parameter '{Parameter}' of operation '{Operation}' ");
        foreach (var read in new Action[] { () => ReadRecords(JsonNode.Parse(json)!, defaultTable), () => ReadEntities(JsonNode.Parse(json)!, defaultTable) })
        {
            var fault = FluentActions.Invoking(read).Should().Throw<XrmdFaultException>().Which;
            (fault.ErrorCode, fault.HttpStatus, fault.Message).Should().Be((before.ErrorCode, before.HttpStatus, before.Message));
        }
    }

    /// <summary>
    /// S.2f6c3b, Decision 6: the <see cref="RecordCollection.EntityName"/> of an EntityCollection parameter follows one rule for every
    /// route form: the table name when all the records are of one table, else <c>null</c>. The inputs show it on the body (an account
    /// and a contact give <c>null</c>, one account gives <c>account</c>) and on the function alias (one account gives <c>account</c>,
    /// an account and a contact give <c>null</c>, an empty list gives <c>null</c>; single quotes allowed); both twins and the reading
    /// as before agree on each.
    /// </summary>
    [Theory]
    [InlineData("body", """{ "Ents": [ { "@odata.type": "#Microsoft.Dynamics.CRM.account", "accountid": "d0d0d0d0-0000-4000-8000-0000f6c3b301", "name": "f6c3b ents" }, { "@odata.type": "#Microsoft.Dynamics.CRM.contact", "firstname": "f6c3b" } ] }""", null)]
    [InlineData("body", """{ "Ents": [ { "@odata.type": "#Microsoft.Dynamics.CRM.account", "accountid": "d0d0d0d0-0000-4000-8000-0000f6c3b301", "name": "f6c3b ents" } ] }""", "account")]
    [InlineData("alias", """[{"@odata.type":"#Microsoft.Dynamics.CRM.account","accountid":"d0d0d0d0-0000-4000-8000-0000f6c3b301","name":"f6c3b ents"}]""", "account")]
    [InlineData("alias", """[{'@odata.type':'#Microsoft.Dynamics.CRM.account','name':'a'},{'@odata.type':'#Microsoft.Dynamics.CRM.contact','firstname':'b'}]""", null)]
    [InlineData("alias", "[]", null)]
    public void Record_collection_entity_name_follows_one_rule(string form, string text, string? entityName)
    {
        JsonNode Node() => form == "body" ? JsonNode.Parse(text)![Parameter]! : Alias(text);
        var expected = ReadEntitiesAsBefore(Node(), "account");
        expected.EntityName.Should().Be(entityName);
        var model = ReadRecords(Node(), "account");
        model.EntityName.Should().Be(entityName);
        ShouldEqual(SdkRecords.ToSdk(model), expected);
        ShouldEqual(ReadEntities(Node(), "account"), expected);
    }

    /// <summary>Every public scalar property of <paramref name="collection"/> as <c>name=value</c>, in declaration order.</summary>
    private static List<string> Properties(EntityCollection collection) =>
        typeof(EntityCollection).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && p.Name is not nameof(EntityCollection.Entities) and not "ExtensionData")
            .Select(p => $"{p.Name}={p.GetValue(collection) ?? "null"}").ToList();

    private static void ShouldEqual(EntityCollection actual, EntityCollection expected)
    {
        Properties(actual).Should().Equal(Properties(expected));
        actual.Entities.Should().HaveCount(expected.Entities.Count);
        for (var i = 0; i < expected.Entities.Count; i++)
        {
            var (entity, before) = (actual.Entities[i], expected.Entities[i]);
            entity.LogicalName.Should().Be(before.LogicalName);
            entity.Id.Should().Be(before.Id);
            entity.RowVersion.Should().Be(before.RowVersion);
            entity.Attributes.Select(a => a.Key).Should().Equal(before.Attributes.Select(a => a.Key));
            foreach (var (name, value) in before.Attributes)
                entity[name].Should().BeEquivalentTo(value, o => o.RespectingRuntimeTypes(), name);
            entity.KeyAttributes.Select(a => a.Key).Should().Equal(before.KeyAttributes.Select(a => a.Key));
            entity.KeyAttributes.Should().BeEquivalentTo(before.KeyAttributes);
        }
    }

    // ---- AuditEndpoints.ReadRecordReference ----------------------------------------------------------------------------------

    /// <summary>
    /// The reading <c>AuditEndpoints.ReadReference</c> did before it became the shim of <c>ReadRecordReference</c> (removed with its last
    /// caller, S.2f6c4a, Decision 7), written out:
    /// <c>{'@odata.id':'set(id)'}</c> (the id may be a full URL), or the entity form read by <c>ActionController.ReadEntityReference</c>,
    /// with the same refusals.
    /// </summary>
    private static EntityReference ReadReferenceAsBefore(JsonNode node)
    {
        if (node is not JsonObject target)
            throw XrmdFaultException.InvalidArgument($"The parameter '{RefParameter}' of operation '{Operation}' must be an entity reference object.");
        if (!target.ContainsKey("@odata.id")) return ReadEntityReference(node);
        if (target.Count != 1 || target["@odata.id"] is not JsonValue v || !v.TryGetValue<string>(out var url))
            throw XrmdFaultException.InvalidArgument(
                $"The parameter '{RefParameter}' of operation '{Operation}' must be {{'@odata.id':'<entityset>(<id>)'}} with no other property.");
        var segment = url[(url.LastIndexOf('/') + 1)..];
        if (!TrySplitKeySegment(segment, out var setName, out var key) || !Guid.TryParseExact(key, "D", out var id))
            throw XrmdFaultException.InvalidArgument($"The '@odata.id' '{url}' of parameter '{RefParameter}' of operation '{Operation}' is not '<entityset>(<id>)'.");
        var entity = Store.GetTableBySetName(setName)
                     ?? throw XrmdFaultException.InvalidArgument(
                         $"The '@odata.id' '{url}' of parameter '{RefParameter}' of operation '{Operation}' names the entity set '{setName}', which does not exist.");
        return new EntityReference(entity.LogicalName, id);
    }

    /// <summary>Each accepted entity reference, as a body or a function alias holds it (single quotes allowed).</summary>
    public static TheoryData<string> AcceptedReferences => new()
    {
        $"{{'@odata.id':'accounts({Id})'}}",
        $$"""{"@odata.id":"accounts({{Id}})"}""",
        $$"""{"@odata.id":"https://org.example.com/api/data/v9.2/accounts({{Id}})"}""",
        $"{{'@odata.id':'https://org.example.com/api/data/v9.2/contacts({Other})'}}",
        $$"""{"@odata.id":"new_sensors({{Id}})"}""",
        $$"""{"@odata.type":"Microsoft.Dynamics.CRM.account","accountid":"{{Id}}"}""",
        $$"""{"@odata.type":"#Microsoft.Dynamics.CRM.contact","contactid":"{{Other}}"}""",
        $$"""{"accountid":"{{Id}}","@odata.type":"account"}""",
        $$"""{"@odata.type":"Microsoft.Dynamics.CRM.new_sensor","new_sensorid":"{{Id}}"}""",
    };

    /// <summary>Each refused entity reference, as a body or a function alias holds it (single quotes allowed).</summary>
    public static TheoryData<string> RefusedReferences => new()
    {
        $"[{{'@odata.id':'accounts({Id})'}}]",
        "'accounts'",
        "42",
        $"{{'@odata.id':'accounts({Id})','name':'a'}}",
        $"{{'@odata.id':'accounts({Id})','@odata.type':'Microsoft.Dynamics.CRM.account'}}",
        "{'@odata.id':5}",
        "{'@odata.id':null}",
        "{'@odata.id':'accounts(abc)'}",
        "{'@odata.id':'accounts(name=''a'')'}",
        "{'@odata.id':'accounts'}",
        $"{{'@odata.id':'nothings({Id})'}}",
        $"{{'@odata.id':'https://org.example.com/api/data/v9.2/nothings({Id})'}}",
        $"{{'@odata.type':'Microsoft.Dynamics.CRM.account','accountid':'{Id}','name':'a'}}",
        $"{{'@odata.type':'Microsoft.Dynamics.CRM.new_sensor','new_sensorid':'{Id}','partitionid':'p1'}}",
        "{'@odata.type':'Microsoft.Dynamics.CRM.account'}",
        "{'@odata.type':'Microsoft.Dynamics.CRM.account','accountid':'abc'}",
        $"{{'@odata.type':'Microsoft.Dynamics.CRM.nothing','nothingid':'{Id}'}}",
        $"{{'accountid':'{Id}'}}",
        "{}",
    };

    /// <summary>
    /// For every accepted reference, <c>ReadRecordReference</c>'s <see cref="RecordReference"/> and its SDK twin equal the
    /// <see cref="EntityReference"/> of the reading <c>ReadReference</c> did before: logical name, id, name, key attributes and row version.
    /// </summary>
    [Theory]
    [MemberData(nameof(AcceptedReferences))]
    public void Reference_reader_twins_agree(string text)
    {
        var expected = ReadReferenceAsBefore(Alias(text));
        var model = ReadRecordReference(Alias(text));
        (model.LogicalName, model.Id, model.Name, model.RowVersion).Should().Be((expected.LogicalName, expected.Id, expected.Name, expected.RowVersion));
        model.KeyAttributes.Select(a => a.Key).Should().Equal(expected.KeyAttributes.Select(a => a.Key));
        var reference = SdkRecords.ToSdk(model);
        (reference.LogicalName, reference.Id, reference.Name, reference.RowVersion)
            .Should().Be((expected.LogicalName, expected.Id, expected.Name, expected.RowVersion));
        reference.KeyAttributes.Select(a => a.Key).Should().Equal(expected.KeyAttributes.Select(a => a.Key));
        reference.KeyAttributes.Should().BeEquivalentTo(expected.KeyAttributes);
    }

    /// <summary>Every refused reference gives the same fault, code, status and text, from <c>ReadRecordReference</c> and as before.</summary>
    [Theory]
    [MemberData(nameof(RefusedReferences))]
    public void Reference_reader_twins_refuse_alike(string text)
    {
        var before = FluentActions.Invoking(() => ReadReferenceAsBefore(Alias(text))).Should().Throw<XrmdFaultException>().Which;
        before.HttpStatus.Should().Be(400);
        var fault = FluentActions.Invoking(() => ReadRecordReference(Alias(text))).Should().Throw<XrmdFaultException>().Which;
        (fault.ErrorCode, fault.HttpStatus, fault.Message).Should().Be((before.ErrorCode, before.HttpStatus, before.Message));
    }
}
