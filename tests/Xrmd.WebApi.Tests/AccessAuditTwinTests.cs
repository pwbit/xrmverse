using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;
using Xrmd.Model.Security;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// S.2f6c4a, Decision 7: <c>ActionController.ReadRecordReference</c>, <c>AuditEndpoints.ToJson(AuditEntry, …)</c> and its
/// <c>Reference</c> and <c>Privileges</c> twins are the model twins of today's <c>ActionController.ReadEntityReference</c> and of
/// <c>AuditEndpoints.ToJson(AuditDetail, …)</c>, which went with its last caller, as S.2f6c3a and S.2f6c3b did for their readers
/// (<c>ComputeDoorRequestTests</c>, <c>CustomApiReaderTwinTests</c>). Each is compared with a written-out copy of the reader or writer
/// (<see cref="ReadEntityReferenceAsBefore"/>, <see cref="ToJsonAsBefore"/>); the model writer is compared with the copy only: every accepted reference reads alike from the model
/// twin, today's shim and the copy, every refused one is refused with the same fault, and every audit entry kind is written node
/// for node as the copy writes its SDK detail, with and without formatted values, also after the round trip MCP makes. The
/// <c>AccessMask</c> names, values, order and texts are the SDK enumeration's. The readers are internal, so they are called by
/// reflection. The tables are those of <c>ActionRecordReaderTests</c>, with <c>account</c> and an audited table of each column kind.
/// </summary>
public class AccessAuditTwinTests
{
    private const string Operation = "DeleteRecordChangeHistory", Parameter = "Target";
    private const string Ns = "Microsoft.Dynamics.CRM", ODataType = "@odata.type";
    private const string Audited = "new_f6c4audited";

    private static Guid Fixed(int n) => Guid.Parse($"d0d0d0d0-0000-4000-8000-0000f6c4{n:D4}");

    private static readonly Guid Id = Fixed(9100), Other = Fixed(9101), User = Fixed(9102), Team = Fixed(9103), Unit = Fixed(9104);
    private static readonly Guid Privilege = Fixed(9105), AuditId = Fixed(9106);

    private static readonly EntityMetadata Account = ActionRecordReaderTests.Entity("account", "accounts", null,
        new StringAttributeMetadata { LogicalName = "name", MaxLength = 100 });

    private static readonly EntityMetadata AuditedTable = ActionRecordReaderTests.Entity(Audited, "new_f6c4auditeds", null,
        new StringAttributeMetadata { LogicalName = "new_text", MaxLength = 100 },
        new IntegerAttributeMetadata { LogicalName = "new_number" },
        new PicklistAttributeMetadata { LogicalName = "new_choice" },
        new MultiSelectPicklistAttributeMetadata { LogicalName = "new_choices" },
        new MoneyAttributeMetadata { LogicalName = "new_amount" },
        new LookupAttributeMetadata { LogicalName = "new_accountid", Targets = ["account"] });

    private static readonly FakeStore Store = MakeStore();

    private static FakeStore MakeStore()
    {
        var store = new FakeStore(ActionRecordReaderTests.Sensor, ActionRecordReaderTests.Project, Account, AuditedTable);
        store.OneToMany.Add(new OneToManyRelationshipMetadata
        {
            SchemaName = "new_account_f6c4audited", ReferencedEntity = "account", ReferencedAttribute = "accountid",
            ReferencingEntity = Audited, ReferencingAttribute = "new_accountid", ReferencingEntityNavigationPropertyName = "new_accountid",
        });
        return store;
    }

    private static object? Internal(Type type, string name, Type[] signature, params object?[] arguments)
    {
        var method = type.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static, null, signature, null)
                     ?? throw new InvalidOperationException($"{type.Name}.{name} not found");
        return Invoke(method, arguments);
    }

    private static object? Invoke(MethodInfo method, params object?[] arguments)
    {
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

    private static readonly Type[] ReferenceSignature = [typeof(string), typeof(string), typeof(JsonNode), typeof(IMetadataStore)];

    private static RecordReference ReadRecordReference(JsonNode node) =>
        (RecordReference)Internal(ActionControllerType, "ReadRecordReference", ReferenceSignature, Operation, Parameter, node, Store)!;

    /// <summary>The body of the SDK shim <c>ActionController.ReadEntityReference</c> had: the reference <see cref="ReadRecordReference"/>
    /// reads, as an SDK <see cref="EntityReference"/> (the shim removed, S.2f6c5c, Decision 8).</summary>
    private static EntityReference ReadEntityReference(JsonNode node) => Xrmd.Abstractions.Sdk.SdkRecords.ToSdk(ReadRecordReference(node));

    /// <summary>The reading of <c>AuditEndpoints.ReadRecordReference</c>, which reads the entity form through the model twin.</summary>
    private static RecordReference ReadAuditReference(JsonNode node) =>
        (RecordReference)Internal(typeof(AuditEndpoints), "ReadRecordReference", ReferenceSignature, Operation, Parameter, node, Store)!;

    // ---- ActionController.ReadRecordReference ---------------------------------------------------------------------------------

    /// <summary>
    /// The reading <c>ActionController.ReadEntityReference</c> did before it became the shim of <c>ReadRecordReference</c>, written
    /// out: the entity form only (<c>@odata.type</c>, short or qualified, and the primary key), any other property refused, naming it.
    /// </summary>
    private static EntityReference ReadEntityReferenceAsBefore(JsonNode node)
    {
        static XrmdFaultException Invalid(string parameter, string problem) =>
            XrmdFaultException.InvalidArgument($"The parameter '{parameter}' of operation '{Operation}' {problem}.");

        static string TypeName(string type)
        {
            type = type.TrimStart('#');
            return type.StartsWith(Ns + ".", StringComparison.Ordinal) ? type[(Ns.Length + 1)..] : type;
        }

        if (node is not JsonObject entity) throw Invalid(Parameter, $"must be an entity ({Ns}.crmbaseentity) object");
        var type = entity[ODataType] is JsonValue t && t.TryGetValue<string>(out var typeName) ? TypeName(typeName) : null;
        if (type is null) throw Invalid(Parameter, $"must carry '{ODataType}' naming its entity type");
        var m = Store.GetTable(type) ?? throw Invalid(Parameter, $"names the entity type '{type}', which does not exist");
        var key = SystemAttributes.PrimaryIdName(m);
        foreach (var (name, _) in entity)
            if (name != ODataType && name != key)
                throw Invalid($"{Parameter}/{name}", $"is not supported: only '{key}' identifies the {m.LogicalName} record");
        if (entity[key] is not { } id) throw Invalid(Parameter, $"must carry its key '{key}'");
        var keyParameter = $"{Parameter}/{key}";
        var text = id is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw Invalid(keyParameter, "must be an Edm.Guid");
        return Guid.TryParseExact(text, "D", out var guid)
            ? new EntityReference(m.LogicalName, guid)
            : throw Invalid(keyParameter, "must be an Edm.Guid");
    }

    /// <summary>Each accepted entity form, as a body holds it: each table, <c>@odata.type</c> short, qualified and with <c>#</c>.</summary>
    public static TheoryData<string> AcceptedReferences => new()
    {
        $$"""{"@odata.type":"Microsoft.Dynamics.CRM.account","accountid":"{{Id}}"}""",
        $$"""{"@odata.type":"#Microsoft.Dynamics.CRM.account","accountid":"{{Id}}"}""",
        $$"""{"@odata.type":"account","accountid":"{{Id}}"}""",
        $$"""{"accountid":"{{Id}}","@odata.type":"account"}""",
        $$"""{"@odata.type":"Microsoft.Dynamics.CRM.{{Audited}}","{{Audited}}id":"{{Other}}"}""",
        $$"""{"@odata.type":"{{Audited}}","{{Audited}}id":"{{Other}}"}""",
        $$"""{"@odata.type":"Microsoft.Dynamics.CRM.new_sensor","new_sensorid":"{{Id}}"}""",
        $$"""{"@odata.type":"#Microsoft.Dynamics.CRM.pb_project","pb_projectid":"{{Other}}"}""",
        $$"""{"@odata.type":"pb_project","pb_projectid":"{{Other.ToString().ToUpperInvariant()}}"}""",
    };

    /// <summary>Each refused entity form: not an object, no <c>@odata.type</c>, an unknown table, another column, no key, a bad key.</summary>
    public static TheoryData<string> RefusedReferences => new()
    {
        $$"""[{"@odata.type":"Microsoft.Dynamics.CRM.account","accountid":"{{Id}}"}]""",
        "\"accounts\"",
        "42",
        "null",
        $$"""{"accountid":"{{Id}}"}""",
        $$"""{"@odata.type":5,"accountid":"{{Id}}"}""",
        $$"""{"@odata.type":null,"accountid":"{{Id}}"}""",
        "{}",
        $$"""{"@odata.type":"Microsoft.Dynamics.CRM.nothing","nothingid":"{{Id}}"}""",
        $$"""{"@odata.type":"Microsoft.Dynamics.CRM.account","accountid":"{{Id}}","name":"a"}""",
        $$"""{"name":"a","@odata.type":"Microsoft.Dynamics.CRM.account","accountid":"{{Id}}"}""",
        $$"""{"@odata.type":"Microsoft.Dynamics.CRM.new_sensor","new_sensorid":"{{Id}}","partitionid":"p1"}""",
        $$"""{"@odata.id":"accounts({{Id}})"}""",
        $$"""{"@odata.id":"accounts({{Id}})","@odata.type":"Microsoft.Dynamics.CRM.account"}""",
        """{"@odata.type":"Microsoft.Dynamics.CRM.account"}""",
        """{"@odata.type":"Microsoft.Dynamics.CRM.account","accountid":null}""",
        """{"@odata.type":"Microsoft.Dynamics.CRM.account","accountid":"abc"}""",
        """{"@odata.type":"Microsoft.Dynamics.CRM.account","accountid":42}""",
        $$"""{"@odata.type":"Microsoft.Dynamics.CRM.account","accountid":"{{Id:N}}"}""",
        $$"""{"@odata.type":"Microsoft.Dynamics.CRM.account","accountid":"{{Id:B}}"}""",
    };

    /// <summary>
    /// For every accepted entity form, the SDK twin of <c>ReadRecordReference</c>'s reference, today's <c>ReadEntityReference</c> and
    /// the reading it did before agree: logical name, id, name, key attributes and row version; <c>AuditEndpoints.ReadRecordReference</c>
    /// reads the same model reference.
    /// </summary>
    [Theory]
    [MemberData(nameof(AcceptedReferences))]
    public void Entity_reference_reader_twins_agree(string text)
    {
        var expected = ReadEntityReferenceAsBefore(JsonNode.Parse(text)!);
        foreach (var model in new[] { ReadRecordReference(JsonNode.Parse(text)!), ReadAuditReference(JsonNode.Parse(text)!) })
        {
            (model.LogicalName, model.Id, model.Name, model.RowVersion).Should().Be((expected.LogicalName, expected.Id, expected.Name, expected.RowVersion));
            model.KeyAttributes.Should().BeEmpty();
        }
        foreach (var reference in new[] { SdkRecords.ToSdk(ReadRecordReference(JsonNode.Parse(text)!)), ReadEntityReference(JsonNode.Parse(text)!) })
        {
            (reference.LogicalName, reference.Id, reference.Name, reference.RowVersion)
                .Should().Be((expected.LogicalName, expected.Id, expected.Name, expected.RowVersion));
            reference.KeyAttributes.Select(a => a.Key).Should().Equal(expected.KeyAttributes.Select(a => a.Key));
            reference.KeyAttributes.Should().BeEquivalentTo(expected.KeyAttributes);
        }
    }

    /// <summary>Every refused entity form gives the same fault, code, status and text, from both readers and as before.</summary>
    [Theory]
    [MemberData(nameof(RefusedReferences))]
    public void Entity_reference_reader_twins_refuse_alike(string text)
    {
        // A JSON null parses to no node; all three refuse it as "not an object".
        var node = JsonNode.Parse(text)!;
        var before = FluentActions.Invoking(() => ReadEntityReferenceAsBefore(node)).Should().Throw<XrmdFaultException>().Which;
        before.HttpStatus.Should().Be(400);
        var reads = new List<Action> { () => ReadRecordReference(node), () => ReadEntityReference(node) };
        // The audit reader also takes an @odata.id and words the refusal of a value that is no object its own way, so only the objects
        // that carry no @odata.id are refused by it with the same fault.
        if (node is JsonObject && !text.Contains("@odata.id", StringComparison.Ordinal)) reads.Add(() => ReadAuditReference(node));
        foreach (var read in reads)
        {
            var fault = FluentActions.Invoking(read).Should().Throw<XrmdFaultException>().Which;
            (fault.ErrorCode, fault.HttpStatus, fault.Message).Should().Be((before.ErrorCode, before.HttpStatus, before.Message));
        }
    }

    // ---- AuditEndpoints.ToJson -----------------------------------------------------------------------------------------------

    // ToRecordJson(Record), the model writer the goldens pin; an SDK record converts at the call.
    private static readonly MethodInfo RecordJson = typeof(ODataJson)
        .GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
        .Single(m => m.Name == "ToRecordJson" && m.GetParameters()[0].ParameterType == typeof(Record));

    /// <summary>
    /// The writing <c>AuditEndpoints.ToJson(AuditDetail, …)</c> did before it was removed with its last caller (S.2f6c4a, Decision 7),
    /// written out with its <c>Record</c>, <c>Reference</c> and
    /// <c>Privileges</c>: <c>@odata.type</c> of the detail's type, then the members of its kind.
    /// </summary>
    private static JsonObject ToJsonAsBefore(AuditDetail detail, IMetadataStore store, bool includeFormattedValues)
    {
        JsonObject Reference(EntityReference reference)
        {
            var key = store.GetTable(reference.LogicalName) is { } m ? SystemAttributes.PrimaryIdName(m) : reference.LogicalName + "id";
            return new JsonObject { [ODataType] = $"#{Ns}.{reference.LogicalName}", [key] = reference.Id.ToString() };
        }

        JsonObject Record(Entity? entity)
        {
            if (entity is null) return new JsonObject();
            var json = new JsonObject { [ODataType] = $"#{Ns}.{entity.LogicalName}" };
            if (store.GetTable(entity.LogicalName) is not { } m) return json;
            var record = (JsonObject)Invoke(RecordJson, entity.ToModel(), m, includeFormattedValues, null, store.GetOneToManyDefinitions(), null)!;
            foreach (var (name, value) in record.ToList())
            {
                record.Remove(name);
                json[name] = value;
            }
            return json;
        }

        static JsonArray Privileges(RolePrivilege[]? privileges) =>
            new([.. (privileges ?? []).Select(p => (JsonNode?)new JsonObject
            {
                ["Depth"] = p.Depth.ToString(),
                ["PrivilegeId"] = p.PrivilegeId.ToString(),
                ["BusinessUnitId"] = p.BusinessUnitId.ToString(),
            })]);

        var json = new JsonObject { [ODataType] = $"#{Ns}.{detail.GetType().Name}" };
        switch (detail)
        {
            case AttributeAuditDetail a:
                json["InvalidNewValueAttributes"] = new JsonArray([.. (a.InvalidNewValueAttributes ?? Enumerable.Empty<string>()).Select(n => (JsonNode?)n)]);
                json["LocLabelLanguageCode"] = a.LocLabelLanguageCode;
                var deleted = a.DeletedAttributes ?? [];
                json["DeletedAttributes"] = new JsonObject
                {
                    ["Count"] = deleted.Count,
                    ["Keys"] = new JsonArray([.. deleted.Keys.Select(k => (JsonNode?)k)]),
                    ["Values"] = new JsonArray([.. deleted.Values.Select(v => (JsonNode?)v)]),
                };
                json["OldValue"] = Record(a.OldValue);
                json["NewValue"] = Record(a.NewValue);
                break;
            case RelationshipAuditDetail r:
                json["RelationshipName"] = r.RelationshipName;
                json["TargetRecords"] = new JsonArray([.. (r.TargetRecords ?? Enumerable.Empty<EntityReference>()).Select(t => (JsonNode?)Reference(t))]);
                break;
            case ShareAuditDetail s:
                json["OldPrivileges"] = s.OldPrivileges.ToString();
                json["NewPrivileges"] = s.NewPrivileges.ToString();
                json["Principal"] = s.Principal is null ? null : Reference(s.Principal);
                break;
            case RolePrivilegeAuditDetail p:
                json["InvalidNewPrivileges"] = new JsonArray([.. (p.InvalidNewPrivileges ?? Enumerable.Empty<Guid>()).Select(g => (JsonNode?)g.ToString())]);
                json["OldRolePrivileges"] = Privileges(p.OldRolePrivileges);
                json["NewRolePrivileges"] = Privileges(p.NewRolePrivileges);
                break;
            default:
                throw new InvalidOperationException($"The audit detail type '{detail.GetType().Name}' has no Web API form in xrmverse.");
        }
        return json;
    }

    /// <summary>
    /// Every access mask: none, each named bit, every pair of them, all, an unnamed bit alone and with a named
    /// one, a high bit and -1.
    /// </summary>
    internal static IReadOnlyList<int> Masks()
    {
        var bits = Enum.GetValues<AccessMask>().Where(v => v != AccessMask.None).Select(v => (int)v).ToArray();
        var masks = new List<int> { 0 };
        masks.AddRange(bits);
        for (var i = 0; i < bits.Length; i++)
            for (var j = i + 1; j < bits.Length; j++)
                masks.Add(bits[i] | bits[j]);
        masks.Add(bits.Aggregate(0, (all, bit) => all | bit));
        masks.AddRange([8, 8 | 1, 1 << 20, -1]);
        return masks;
    }

    /// <summary>Every depth: the five named ones, then 5, 9 and -1, which the reader writes as numbers.</summary>
    private static readonly int[] Depths = [0, 1, 2, 3, 4, 5, 9, -1];

    private static Record AuditRow() => new("audit", AuditId) { ["auditid"] = AuditId, ["action"] = new ChoiceValue(2) };

    private static Record Values(string text, int number, int choice, decimal amount, bool formatted)
    {
        var record = new Record(Audited, Id)
        {
            ["new_text"] = text,
            ["new_number"] = number,
            ["new_choice"] = new ChoiceValue(choice),
            ["new_choices"] = new ChoiceValues { new(choice), new(choice + 1) },
            ["new_amount"] = new MoneyValue(amount),
            ["new_accountid"] = new RecordReference { LogicalName = "account", Id = Other, Name = "A. Datum" },
        };
        if (formatted)
        {
            record.FormattedValues["new_number"] = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            record.FormattedValues["new_choice"] = $"Choice {choice}";
            record.FormattedValues["new_choices"] = $"Choice {choice}; Choice {choice + 1}";
            record.FormattedValues["new_amount"] = amount.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            record.FormattedValues["new_accountid"] = "A. Datum";
        }
        return record;
    }

    /// <summary>The audit entries of the four kinds built as model entries, each named.</summary>
    private static IEnumerable<(string Name, AuditEntry Entry)> Entries()
    {
        yield return ("attribute, every column kind", new AttributeAuditEntry
        {
            AuditRecord = AuditRow(), OldValue = Values("before", 1, 100000000, 12.34m, true), NewValue = Values("after", 2, 100000001, 0.5m, true),
        });
        yield return ("attribute, without formatted values in the rows", new AttributeAuditEntry
        {
            OldValue = Values("before", 1, 100000000, 12.34m, false), NewValue = Values("after", 2, 100000001, 0.5m, false),
        });
        yield return ("attribute, no old and no new value", new AttributeAuditEntry());
        yield return ("attribute, empty rows", new AttributeAuditEntry { OldValue = new Record(Audited), NewValue = new Record(Audited, Id) });
        var nulls = new AttributeAuditEntry
        {
            OldValue = new Record(Audited, Id) { ["new_text"] = null, ["new_number"] = null, ["new_choice"] = null, ["new_accountid"] = null },
            NewValue = new Record(Audited, Id) { ["new_text"] = "", ["new_choices"] = new ChoiceValues() },
        };
        yield return ("attribute, null and empty values", nulls);
        yield return ("attribute, a deleted table", new AttributeAuditEntry
        {
            OldValue = new Record("new_f6c4gone", Id) { ["new_text"] = "gone" }, NewValue = new Record("new_f6c4gone", Id) { ["new_text"] = "gone too" },
        });
        var dropped = new AttributeAuditEntry
        {
            OldValue = new Record(Audited, Id) { ["new_text"] = "kept", ["new_dropped"] = "old" },
            NewValue = new Record(Audited, Id) { ["new_text"] = "kept too" },
        };
        dropped.DeletedAttributes[0] = "new_dropped";
        dropped.DeletedAttributes[3] = "new_dropped2";
        yield return ("attribute, deleted columns", dropped);

        var associate = new RelationshipAuditEntry { AuditRecord = AuditRow(), RelationshipName = "new_account_f6c4audited" };
        associate.TargetRecords.Add(new RecordReference { LogicalName = "account", Id = Other, Name = "A. Datum" });
        associate.TargetRecords.Add(new RecordReference { LogicalName = Audited, Id = Id });
        associate.TargetRecords.Add(new RecordReference { LogicalName = "new_f6c4gone", Id = Id });
        yield return ("relationship, three targets", associate);
        yield return ("relationship, no name and no target", new RelationshipAuditEntry());

        var masks = Masks();
        for (var i = 0; i < masks.Count; i++)
            yield return ($"share, mask {masks[i]}", new ShareAuditEntry
            {
                AuditRecord = i == 0 ? AuditRow() : null,
                Principal = new RecordReference { LogicalName = i % 2 == 0 ? "systemuser" : "team", Id = i % 2 == 0 ? User : Team },
                OldPrivileges = (AccessMask)masks[masks.Count - 1 - i], NewPrivileges = (AccessMask)masks[i],
            });
        yield return ("share, no principal", new ShareAuditEntry { OldPrivileges = AccessMask.ReadAccess });
        yield return ("share, a principal of a known table", new ShareAuditEntry
        {
            Principal = new RecordReference { LogicalName = "account", Id = Other }, NewPrivileges = AccessMask.ShareAccess,
        });

        yield return ("role privilege, null privileges", new RolePrivilegeAuditEntry());
        yield return ("role privilege, empty privileges", new RolePrivilegeAuditEntry { OldRolePrivileges = [], NewRolePrivileges = [] });
        foreach (var depth in Depths)
            yield return ($"role privilege, depth {depth}", new RolePrivilegeAuditEntry
            {
                AuditRecord = AuditRow(),
                OldRolePrivileges = [new PrivilegeGrant(Privilege, null, Unit, (PrivilegeScope)depth)],
                NewRolePrivileges =
                [
                    new PrivilegeGrant(Privilege, "prvReadnew_f6c4audited", Unit, (PrivilegeScope)depth),
                    new PrivilegeGrant(Other, "", Guid.Empty, PrivilegeScope.Global),
                ],
            });
    }

    public static TheoryData<string> EntryNames()
    {
        var names = new TheoryData<string>();
        foreach (var (name, _) in Entries()) names.Add(name);
        return names;
    }

    private static AuditEntry Entry(string name) => Entries().Single(e => e.Name == name).Entry;

    private static void ShouldMatch(JsonObject actual, JsonObject expected)
    {
        actual.ToJsonString().Should().Be(expected.ToJsonString());
        JsonNode.DeepEquals(actual, expected).Should().BeTrue();
    }

    /// <summary>
    /// For each audit entry of the four kinds, with and without formatted values, the model writer writes, node for node, what
    /// today's writer writes for the SDK detail the mirror makes of it.
    /// </summary>
    [Theory]
    [MemberData(nameof(EntryNames))]
    public void Audit_writer_twins_agree(string name)
    {
        foreach (var formatted in new[] { false, true })
        {
            var entry = Entry(name);
            var detail = (AuditDetail)new SdkMirror().Out(entry)!;
            var expected = ToJsonAsBefore(detail, Store, formatted);
            ShouldMatch(AuditEndpoints.ToJson(entry, Store, "https://host", formatted), expected);
        }
    }

    /// <summary>
    /// MCP's path: the SDK detail read into the model and written by the model writer equals today's writing of the detail, for each
    /// entry, with and without formatted values.
    /// </summary>
    [Theory]
    [MemberData(nameof(EntryNames))]
    public void Audit_writer_round_trip_agrees(string name)
    {
        foreach (var formatted in new[] { false, true })
        {
            var detail = (AuditDetail)new SdkMirror().Out(Entry(name))!;
            var expected = ToJsonAsBefore(detail, Store, formatted);
            var entry = (AuditEntry)new SdkMirror().In(new SdkMirror().Out(Entry(name)))!;
            ShouldMatch(AuditEndpoints.ToJson(entry, Store, "", includeFormattedValues: formatted), expected);
        }
    }

    // ---- AccessMask -----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <see cref="AccessMask"/> has the SDK enumeration's names and values in the same order, and every mask of the list above has the
    /// SDK enumeration's text.
    /// </summary>
    [Fact]
    public void Access_rights_twins_agree()
    {
        Enum.GetNames<AccessMask>().Should().Equal(Enum.GetNames<AccessRights>());
        Enum.GetValues<AccessMask>().Select(v => (int)v).Should().Equal(Enum.GetValues<AccessRights>().Select(v => (int)v));
        foreach (var mask in Masks())
            ((AccessMask)mask).ToString().Should().Be(((AccessRights)mask).ToString(), $"the text of {mask}");
        Depths.Select(d => ((PrivilegeScope)d).ToString()).Should().Equal(Depths.Select(d => ((PrivilegeDepth)d).ToString()));
    }
}
