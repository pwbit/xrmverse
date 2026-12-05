using System.Globalization;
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
/// S.2f6c4b, Decision 7: <c>FunctionController.ToJson(string, IEnumerable&lt;PrivilegeGrant&gt;)</c> and
/// <c>FunctionController.InitializedJson(string, IMetadataStore, Record)</c> are the model twins of today's writers on
/// <c>RolePrivilege</c> and <c>Entity</c>, as S.2f6c4a did for its writers (<c>AccessAuditTwinTests</c>). Each is compared, node for node
/// and in property order, with a written-out copy of today's writer given the SDK twin of the same input (<see cref="PrivilegesAsBefore"/>,
/// <see cref="InitializedAsBefore"/>); the SDK writers themselves went with their last callers (S.2f6c4b, Decision 7). The store is that of <c>InitializeFromFunctionTests</c> with a column
/// of each kind the maps carry, a lookup without a navigation property and a lookup to a table without an entity set.
/// </summary>
public class FunctionTwinTests
{
    private const string Root = "https://org.example.com/api/data/v9.2/";
    private const string Context = Root + "$metadata#Microsoft.Dynamics.CRM.RetrieveUserPrivilegesResponse";

    private static Guid Fixed(int n) => Guid.Parse($"d0d0d0d0-0000-4000-8000-000f6c4b{n:D4}");

    private static readonly Guid Account = Fixed(9200), Contact = Fixed(9201), Hidden = Fixed(9202), Missing = Fixed(9203);
    private static readonly Guid Privilege = Fixed(9204), Unit = Fixed(9205), OtherUnit = Fixed(9206), Value = Fixed(9207);

    private static readonly FakeStore Store = MakeStore();

    /// <summary>
    /// <c>InitializeFromFunctionTests</c>' store, with a column of each kind on <c>contact</c>, a lookup without a navigation property
    /// (<c>new_accountnonav</c>), a lookup whose navigation property leads to a table without an entity set (<c>new_hiddenid</c>), and
    /// that table (<c>new_f6c4bhidden</c>).
    /// </summary>
    private static FakeStore MakeStore()
    {
        var account = new EntityMetadata { LogicalName = "account", SchemaName = "Account", EntitySetName = "accounts" };
        account.SetAttributes([new UniqueIdentifierAttributeMetadata { LogicalName = "accountid", SchemaName = "AccountId" }]);
        var hidden = new EntityMetadata { LogicalName = "new_f6c4bhidden", SchemaName = "new_f6c4bhidden" };
        hidden.SetAttributes([new UniqueIdentifierAttributeMetadata { LogicalName = "new_f6c4bhiddenid", SchemaName = "new_f6c4bhiddenId" }]);
        var contact = new EntityMetadata { LogicalName = "contact", SchemaName = "Contact", EntitySetName = "contacts" };
        contact.SetAttributes(
        [
            new UniqueIdentifierAttributeMetadata { LogicalName = "contactid", SchemaName = "ContactId" },
            new StringAttributeMetadata { LogicalName = "telephone1", SchemaName = "Telephone1" },
            new IntegerAttributeMetadata { LogicalName = "numberofchildren", SchemaName = "NumberOfChildren" },
            new BigIntAttributeMetadata { LogicalName = "new_big", SchemaName = "new_Big" },
            new DecimalAttributeMetadata { LogicalName = "new_decimal", SchemaName = "new_Decimal" },
            new DoubleAttributeMetadata { LogicalName = "new_float", SchemaName = "new_Float" },
            new MoneyAttributeMetadata { LogicalName = "creditlimit", SchemaName = "CreditLimit" },
            new PicklistAttributeMetadata { LogicalName = "gendercode", SchemaName = "GenderCode" },
            new MultiSelectPicklistAttributeMetadata { LogicalName = "new_choices", SchemaName = "new_Choices" },
            new BooleanAttributeMetadata { LogicalName = "donotemail", SchemaName = "DoNotEMail" },
            new DateTimeAttributeMetadata { LogicalName = "birthdate", SchemaName = "BirthDate" },
            new UniqueIdentifierAttributeMetadata { LogicalName = "new_guid", SchemaName = "new_Guid" },
            new ImageAttributeMetadata { LogicalName = "entityimage", SchemaName = "EntityImage" },
            new LookupAttributeMetadata { LogicalName = "parentcustomerid", SchemaName = "ParentCustomerId", Targets = ["account", "contact"] },
            new LookupAttributeMetadata { LogicalName = "new_accountnonav", SchemaName = "new_AccountNoNav", Targets = ["account"] },
            new LookupAttributeMetadata { LogicalName = "new_hiddenid", SchemaName = "new_HiddenId", Targets = ["new_f6c4bhidden"] },
        ]);
        var store = new FakeStore(account, contact, hidden);
        foreach (var target in new[] { "account", "contact" })
            store.OneToMany.Add(new OneToManyRelationshipMetadata
            {
                SchemaName = $"contact_customer_{target}s", ReferencedEntity = target, ReferencingEntity = "contact",
                ReferencingAttribute = "parentcustomerid", ReferencingEntityNavigationPropertyName = $"parentcustomerid_{target}",
            });
        store.OneToMany.Add(new OneToManyRelationshipMetadata
        {
            SchemaName = "new_f6c4bhidden_contact", ReferencedEntity = "new_f6c4bhidden", ReferencingEntity = "contact",
            ReferencingAttribute = "new_hiddenid", ReferencingEntityNavigationPropertyName = "new_hiddenid",
        });
        return store;
    }

    // ---- ToJson(string, IEnumerable<PrivilegeGrant>) ----------------------------------------------------------------------------

    /// <summary>Today's <c>ToJson(string, IEnumerable&lt;RolePrivilege&gt;)</c>, written out.</summary>
    private static JsonObject PrivilegesAsBefore(string context, IEnumerable<RolePrivilege> privileges) => new()
    {
        ["@odata.context"] = context,
        ["RolePrivileges"] = new JsonArray([.. privileges.Select(p => (JsonNode?)new JsonObject
        {
            ["Depth"] = p.Depth.ToString(),
            ["PrivilegeId"] = p.PrivilegeId.ToString(),
            ["BusinessUnitId"] = p.BusinessUnitId.ToString(),
            ["PrivilegeName"] = p.PrivilegeName,
        })]),
    };

    /// <summary>The probes' list: every <c>PrivilegeScope</c> value (9 too), a null, an empty and a set name, an empty list.</summary>
    public static TheoryData<PrivilegeGrant[]> Grants => new()
    {
        Array.Empty<PrivilegeGrant>(),
        new[] { new PrivilegeGrant(Privilege, "prvReadAccount", Unit, PrivilegeScope.Basic) },
        new[] { new PrivilegeGrant(Privilege, "prvReadAccount", Unit, PrivilegeScope.Local) },
        new[] { new PrivilegeGrant(Privilege, "prvReadAccount", Unit, PrivilegeScope.Deep) },
        new[] { new PrivilegeGrant(Privilege, "prvReadAccount", Unit, PrivilegeScope.Global) },
        new[] { new PrivilegeGrant(Privilege, "prvReadAccount", Unit, PrivilegeScope.RecordFilter) },
        new[] { new PrivilegeGrant(Privilege, "prvReadAccount", Unit, (PrivilegeScope)9) },
        new[] { new PrivilegeGrant(Privilege, null, Unit, PrivilegeScope.Global) },
        new[] { new PrivilegeGrant(Privilege, "", Unit, PrivilegeScope.Global) },
        new[]
        {
            new PrivilegeGrant(Privilege, "prvReadAccount", Unit, PrivilegeScope.Global),
            new PrivilegeGrant(Value, null, OtherUnit, PrivilegeScope.Basic),
            new PrivilegeGrant(Guid.Empty, "", Guid.Empty, PrivilegeScope.Deep),
            new PrivilegeGrant(Privilege, "prvWriteAccount", OtherUnit, PrivilegeScope.Local),
        },
    };

    [Theory]
    [MemberData(nameof(Grants))]
    public void Privilege_writer_twins_agree(PrivilegeGrant[] grants)
    {
        var sdk = (RolePrivilege[])new SdkMirror().Out(grants.ToArray())!;

        var model = FunctionController.ToJson(Context, grants);

        AssertSame(model, PrivilegesAsBefore(Context, sdk));
    }

    // ---- InitializedJson(string, IMetadataStore, Record) ------------------------------------------------------------------------

    /// <summary>Today's <c>InitializedJson(string, IMetadataStore, Entity)</c>, written out.</summary>
    private static JsonObject InitializedAsBefore(string serviceRoot, IMetadataStore store, Entity entity)
    {
        var table = store.GetTable(entity.LogicalName)
                    ?? throw XrmdFaultException.InvalidArgument($"The table '{entity.LogicalName}' does not exist.");
        var json = new JsonObject
        {
            ["@odata.context"] = $"{serviceRoot}$metadata#{table.EntitySetName}/$entity",
            ["@odata.type"] = $"#{ODataEdmModelBuilder.Namespace}.{table.LogicalName}",
        };
        var relationships = store.GetOneToManyDefinitions();
        foreach (var (name, value) in entity.Attributes)
        {
            if (value is null) continue;
            if (value is EntityReference reference)
            {
                var lookup = table.Attributes?.OfType<LookupColumn>().FirstOrDefault(a => a.LogicalName == name);
                var navigation = lookup is null ? null : NavigationOf(table, lookup, relationships, reference.LogicalName);
                var set = store.GetTable(reference.LogicalName)?.EntitySetName;
                if (navigation is null || set is null) continue;
                json[$"{navigation}@odata.bind"] = $"{set}({reference.Id:D})";
                continue;
            }
            json[name] = ToJsonValue(value);
        }
        return json;
    }

    // NavigationOf is internal: it is called by reflection, as AccessAuditTwinTests does.
    private static string? NavigationOf(TableDefinition m, LookupColumn lookup, IEnumerable<OneToManyRelationship>? relationships, string target) =>
        (string?)Internal("NavigationOf", [typeof(TableDefinition), typeof(LookupColumn), typeof(IEnumerable<OneToManyRelationship>), typeof(string)],
            m, lookup, relationships, target);

    /// <summary>
    /// The SDK value writer today's writer called (<c>ODataJson.ToJsonValue</c>, removed with its last caller in S.2f6c4b, Decision 7),
    /// written out: the comparisons of this file and of <c>CustomApiDoorRequestTests</c> keep today's texts.
    /// </summary>
    internal static JsonNode? ToJsonValue(object? value) => value switch
    {
        null => null,
        Money money => JsonValue.Create(Normalize(money.Value)),
        decimal d => JsonValue.Create(Normalize(d)),
        OptionSetValueCollection options => string.Join(",", options.Select(o => o.Value.ToString(CultureInfo.InvariantCulture))),
        OptionSetValue option => option.Value,
        DateTime dt => (dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : dt).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        Guid g => g.ToString(),
        byte[] bytes => Convert.ToBase64String(bytes),
        string s => s,
        bool b => b,
        int i => i,
        long l => l,
        double f => f,
        _ => value.ToString(),
    };

    private static decimal Normalize(decimal value) => value / 1.0000000000000000000000000000m;

    private static object? Internal(string name, Type[] signature, params object?[] arguments)
    {
        var method = typeof(ODataJson).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static, null, signature, null)
                     ?? throw new InvalidOperationException($"ODataJson.{name} not found");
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

    private static Record Contact_(params (string Name, object? Value)[] columns)
    {
        var record = new Record("contact", Contact);
        foreach (var (name, value) in columns) record.Attributes[name] = value;
        return record;
    }

    /// <summary>Each column kind, null values, each lookup shape, in a fixed order.</summary>
    public static TheoryData<string, Record> Records => new()
    {
        { "empty", Contact_() },
        { "text", Contact_(("telephone1", "555 0100")) },
        { "empty text", Contact_(("telephone1", "")) },
        { "whole number", Contact_(("numberofchildren", 3)) },
        { "big number", Contact_(("new_big", 9_007_199_254_740_993L)) },
        { "decimal", Contact_(("new_decimal", 12.500m)) },
        { "float", Contact_(("new_float", 0.1d)) },
        { "currency", Contact_(("creditlimit", new MoneyValue(1000.10m))) },
        { "choice", Contact_(("gendercode", new ChoiceValue(2))) },
        { "choices", Contact_(("new_choices", new ChoiceValues { new(1), new(3) })) },
        { "no choices", Contact_(("new_choices", new ChoiceValues())) },
        { "yes", Contact_(("donotemail", true)) },
        { "no", Contact_(("donotemail", false)) },
        { "date utc", Contact_(("birthdate", new DateTime(2026, 12, 5, 10, 30, 0, DateTimeKind.Utc))) },
        { "date unspecified", Contact_(("birthdate", new DateTime(2026, 12, 5, 10, 30, 0, DateTimeKind.Unspecified))) },
        { "date local", Contact_(("birthdate", new DateTime(2026, 12, 5, 10, 30, 0, DateTimeKind.Local))) },
        { "guid", Contact_(("new_guid", Value)) },
        { "bytes", Contact_(("entityimage", new byte[] { 1, 2, 3 })) },
        { "nulls", Contact_(("telephone1", null), ("numberofchildren", null), ("parentcustomerid", null), ("creditlimit", null)) },
        { "lookup with navigation", Contact_(("parentcustomerid", new RecordReference { LogicalName = "account", Id = Account, Name = "Contoso" })) },
        { "lookup to the same table", Contact_(("parentcustomerid", new RecordReference { LogicalName = "contact", Id = Contact })) },
        { "lookup without navigation", Contact_(("new_accountnonav", new RecordReference { LogicalName = "account", Id = Account })) },
        { "lookup to a table without a set", Contact_(("new_hiddenid", new RecordReference { LogicalName = "new_f6c4bhidden", Id = Hidden })) },
        { "lookup to an unknown table", Contact_(("parentcustomerid", new RecordReference { LogicalName = "new_f6c4bnothing", Id = Missing })) },
        { "lookup not a column", Contact_(("new_notacolumn", new RecordReference { LogicalName = "account", Id = Account })) },
        { "column not in the table", Contact_(("new_notacolumn", "x")) },
        {
            "every kind", Contact_(
                ("new_hiddenid", new RecordReference { LogicalName = "new_f6c4bhidden", Id = Hidden }),
                ("telephone1", "555 0100"),
                ("parentcustomerid", new RecordReference { LogicalName = "account", Id = Account, Name = "Contoso" }),
                ("numberofchildren", 0),
                ("creditlimit", new MoneyValue(0m)),
                ("new_decimal", 1.0m),
                ("gendercode", null),
                ("new_float", 2.5d),
                ("new_choices", new ChoiceValues { new(5) }),
                ("donotemail", true),
                ("new_accountnonav", new RecordReference { LogicalName = "account", Id = Account }),
                ("birthdate", new DateTime(2000, 1, 2, 3, 4, 5, DateTimeKind.Utc)),
                ("gendercode2", new ChoiceValue(1)),
                ("new_guid", Value))
        },
    };

    [Theory]
    [MemberData(nameof(Records))]
    public void Initialized_writer_twins_agree(string name, Record record)
    {
        _ = name;
        var sdk = SdkRecords.ToSdk(record);

        var model = FunctionController.InitializedJson(Root, Store, record);

        AssertSame(model, InitializedAsBefore(Root, Store, sdk));
    }

    [Fact]
    public void An_unknown_table_gives_the_same_fault_from_both()
    {
        var record = new Record("new_f6c4bnothing", Missing) { Attributes = { ["telephone1"] = "x" } };
        var sdk = SdkRecords.ToSdk(record);

        var model = Fault(() => FunctionController.InitializedJson(Root, Store, record));
        var before = Fault(() => InitializedAsBefore(Root, Store, sdk));

        (model.ErrorCode, model.HttpStatus, model.Message).Should().Be((before.ErrorCode, before.HttpStatus, before.Message));
        model.Message.Should().Be("The table 'new_f6c4bnothing' does not exist.");
    }

    private static XrmdFaultException Fault(Action action) =>
        FluentActions.Invoking(action).Should().Throw<XrmdFaultException>().Which;

    /// <summary>Node for node (<see cref="JsonNode.DeepEquals"/>) and in property order (the written text).</summary>
    private static void AssertSame(JsonNode actual, JsonNode expected)
    {
        JsonNode.DeepEquals(actual, expected).Should().BeTrue($"{actual.ToJsonString()} vs {expected.ToJsonString()}");
        actual.ToJsonString().Should().Be(expected.ToJsonString());
    }
}
