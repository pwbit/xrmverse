using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// S.2f6b1 Task 3: the record JSON on the model records. The writer (<c>ODataJson.ToJson</c>, <c>ToRecordJson</c>, the value switch
/// <c>ValueJson</c> and <c>EntityCollectionJson.ToJson</c>) writes the model twin of each value of
/// <c>tests/fixtures/webapi-record-golden/values.txt</c> as that file holds it for the SDK value; the reader (<c>ODataJson.ReadRecord</c>)
/// reads each body into the model types and refuses each refused body with the text of <c>FromJson</c>.
/// </summary>
public class RecordJsonTests
{
    private const string Base = "https://f6b.example/org/";
    internal static readonly Guid Row = Guid.Parse("d0d0d0d0-0000-4000-8000-000000f6b401");
    internal static readonly Guid Account = Guid.Parse("d0d0d0d0-0000-4000-8000-000000f6b402");
    internal static readonly Guid Sensor = Guid.Parse("d0d0d0d0-0000-4000-8000-000000f6b403");
    internal static readonly Guid Contact = Guid.Parse("d0d0d0d0-0000-4000-8000-000000f6b404");

    private static EntityMetadata Table(string logicalName, string setName, string? tableType, params AttributeMetadata[] attributes)
    {
        var e = new EntityMetadata { LogicalName = logicalName, EntitySetName = setName, OwnershipType = OwnershipTypes.UserOwned, TableType = tableType };
        e.SetAttributes(SdkSystemAttributes.Complete(e, attributes));
        return e;
    }

    private static T Typed<T>(T attribute, AttributeTypeCode type) where T : AttributeMetadata
    {
        typeof(AttributeMetadata).GetProperty(nameof(AttributeMetadata.AttributeType))!.SetValue(attribute, type);
        return attribute;
    }

    private static LookupAttributeMetadata Lookup(string name, params string[] targets) => new() { LogicalName = name, SchemaName = name, Targets = targets };

    private static readonly EntityMetadata AccountTable = Table("account", "accounts", null,
        new StringAttributeMetadata { LogicalName = "name", MaxLength = 160 },
        new StringAttributeMetadata { LogicalName = "telephone1", MaxLength = 50 },
        new StringAttributeMetadata { LogicalName = "accountnumber", MaxLength = 20 },
        new MoneyAttributeMetadata { LogicalName = "revenue" },
        Lookup("primarycontactid", "contact"));

    private static readonly EntityMetadata ContactTable = Table("contact", "contacts", null,
        new StringAttributeMetadata { LogicalName = "lastname", MaxLength = 50 });

    private static readonly EntityMetadata KindsTable = Table("new_f6akinds", "new_f6akindss", null,
        new StringAttributeMetadata { LogicalName = "new_name", MaxLength = 100 },
        new MemoAttributeMetadata { LogicalName = "new_memo", MaxLength = 2000 },
        new IntegerAttributeMetadata { LogicalName = "new_int" },
        new BigIntAttributeMetadata { LogicalName = "new_bigint" },
        new DecimalAttributeMetadata { LogicalName = "new_decimal" },
        new DoubleAttributeMetadata { LogicalName = "new_double" },
        new MoneyAttributeMetadata { LogicalName = "new_money" },
        new BooleanAttributeMetadata { LogicalName = "new_bool" },
        new DateTimeAttributeMetadata { LogicalName = "new_date" },
        new DateTimeAttributeMetadata { LogicalName = "new_when" },
        new PicklistAttributeMetadata { LogicalName = "new_choice" },
        new MultiSelectPicklistAttributeMetadata { LogicalName = "new_choices" },
        new ImageAttributeMetadata { LogicalName = "new_image" },
        new UniqueIdentifierAttributeMetadata { LogicalName = "new_guid" },
        new StateAttributeMetadata { LogicalName = "statecode" },
        new StatusAttributeMetadata { LogicalName = "statuscode" },
        Lookup("new_accountid", "account"),
        Typed(Lookup("new_customerid", "account", "contact"), AttributeTypeCode.Customer),
        new LookupAttributeMetadata { LogicalName = "new_parentid", SchemaName = "new_ParentId", Targets = ["new_f6akinds"] });

    private static readonly EntityMetadata PlainTable = Table("new_f6bplain", "new_f6bplains", null,
        new StringAttributeMetadata { LogicalName = "new_name", MaxLength = 100 },
        new StringAttributeMetadata { LogicalName = "new_text", MaxLength = 100 },
        new IntegerAttributeMetadata { LogicalName = "new_count" },
        Lookup("new_accountid", "account"));

    private static readonly EntityMetadata SensorTable = Table("new_ed1sensor", "new_ed1sensors", ElasticTables.TableTypeElastic,
        new StringAttributeMetadata { LogicalName = "new_name", MaxLength = 100 });

    private static readonly EntityMetadata CosmosTable = Table("new_ed2cosmos", "new_ed2cosmoss", ElasticTables.TableTypeElastic,
        new StringAttributeMetadata { LogicalName = "pb_name", MaxLength = 100 },
        Lookup("new_sensorid", "new_ed1sensor"),
        Lookup("new_accountid", "account"));

    private static readonly EntityMetadata EmailTable = Table("email", "emails", null,
        new StringAttributeMetadata { LogicalName = "subject", MaxLength = 200 },
        Typed(Lookup("from", "account", "contact", "systemuser"), AttributeTypeCode.PartyList),
        Typed(Lookup("to", "account", "contact", "systemuser"), AttributeTypeCode.PartyList),
        Typed(Lookup("cc", "account", "contact", "systemuser"), AttributeTypeCode.PartyList),
        Typed(Lookup("bcc", "account", "contact", "systemuser"), AttributeTypeCode.PartyList),
        Typed(Lookup("related", "account", "contact", "systemuser"), AttributeTypeCode.PartyList));

    private static readonly EntityMetadata PartyTable = Table("activityparty", "activityparties", null,
        Lookup("activityid", "email"),
        Lookup("partyid", "account", "contact", "systemuser"),
        new IntegerAttributeMetadata { LogicalName = "participationtypemask" },
        new StringAttributeMetadata { LogicalName = "addressused", MaxLength = 320 });

    private static readonly EntityMetadata AttachmentTable = Table("activitymimeattachment", "activitymimeattachments", null,
        new StringAttributeMetadata { LogicalName = "filename", MaxLength = 255 },
        Lookup("objectid", "email"));

    private static readonly EntityMetadata SystemUserTable = Table("systemuser", "systemusers", null,
        new StringAttributeMetadata { LogicalName = "fullname", MaxLength = 200 });

    internal static readonly FakeStore Store = CreateStore();

    private static FakeStore CreateStore()
    {
        var store = new FakeStore(AccountTable, ContactTable, KindsTable, PlainTable, SensorTable, CosmosTable, EmailTable, PartyTable, AttachmentTable,
            SystemUserTable);
        store.OneToMany.Add(new OneToManyRelationshipMetadata
        {
            SchemaName = "email_activity_parties", ReferencingEntity = "activityparty", ReferencingAttribute = "activityid",
            ReferencedEntity = "email", ReferencedAttribute = "activityid", ReferencedEntityNavigationPropertyName = "email_activity_parties",
            ReferencingEntityNavigationPropertyName = "activityid_email",
        });
        return store;
    }

    internal static TableDefinition Kinds => Store.GetTable("new_f6akinds")!;
    internal static TableDefinition Plain => Store.GetTable("new_f6bplain")!;
    internal static TableDefinition Cosmos => Store.GetTable("new_ed2cosmos")!;
    internal static TableDefinition AccountDefinition => Store.GetTable("account")!;
    internal static TableDefinition ContactDefinition => Store.GetTable("contact")!;

    // ---- the writer ------------------------------------------------------------------------------------------------------------

    private static readonly MethodInfo ValueJsonMethod =
        typeof(ODataJson).GetMethod("ValueJson", BindingFlags.NonPublic | BindingFlags.Static, null, [typeof(object)], null)
        ?? throw new InvalidOperationException("ODataJson.ValueJson(object) not found");

    private static readonly MethodInfo ToRecordJsonMethod = typeof(ODataJson).GetMethod("ToRecordJson", BindingFlags.NonPublic | BindingFlags.Static, null,
        [typeof(Record), typeof(TableDefinition), typeof(bool), typeof(IReadOnlyDictionary<string, ODataExpand>), typeof(IReadOnlyList<OneToManyRelationship>),
            typeof(IReadOnlyDictionary<string, IReadOnlySet<string>>)], null)
        ?? throw new InvalidOperationException("ODataJson.ToRecordJson(Record, …) not found");

    private static string Json(JsonNode? node) => node is null ? "null" : node.ToJsonString();

    private static string ValueJson(object? value) => Json((JsonNode?)ValueJsonMethod.Invoke(null, [value]));

    private static JsonObject ToRecordJson(Record record, TableDefinition m, bool includeFormattedValues, IReadOnlyDictionary<string, ODataExpand>? expands = null,
        IReadOnlyList<OneToManyRelationship>? relationships = null, IReadOnlyDictionary<string, IReadOnlySet<string>>? unreadable = null) =>
        (JsonObject)ToRecordJsonMethod.Invoke(null, [record, m, includeFormattedValues, expands, relationships, unreadable])!;

    /// <summary>A line of <c>values.txt</c> with its placeholders replaced by this test's values.</summary>
    private static string Golden(string text, string etag = "1234") => text
        .Replace("{a:row}", Row.ToString(), StringComparison.Ordinal)
        .Replace("{a:account}", Account.ToString(), StringComparison.Ordinal)
        .Replace("{a:sensor}", Sensor.ToString(), StringComparison.Ordinal)
        .Replace("{empty}", Guid.Empty.ToString(), StringComparison.Ordinal)
        .Replace("{etag}", etag, StringComparison.Ordinal)
        .Replace("\"versionnumber\":\"{version}\"", "\"versionnumber\":1234", StringComparison.Ordinal);

    /// <summary>The model twin of the record of every kind of <c>values.txt</c>.</summary>
    internal static Record Full()
    {
        var full = new Record("new_f6akinds", Row)
        {
            ["new_name"] = "f6b values", ["new_memo"] = "f6b memo", ["new_int"] = 42, ["new_bigint"] = 9007199254740993L, ["new_decimal"] = 12.3400m,
            ["new_double"] = 1.25, ["new_money"] = new MoneyValue(12.5000m), ["new_bool"] = true,
            ["new_date"] = new DateTime(2001, 2, 3, 0, 0, 0, DateTimeKind.Utc), ["new_when"] = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Unspecified),
            ["new_choice"] = new ChoiceValue(2), ["new_choices"] = new ChoiceValues { new(1), new(2) },
            ["new_image"] = new byte[] { 137, 80, 78, 71 }, ["new_accountid"] = new RecordReference { LogicalName = "account", Id = Account },
            ["new_customerid"] = new RecordReference { LogicalName = "contact", Id = Account }, ["new_parentid"] = new RecordReference { LogicalName = "new_f6akinds", Id = Row },
            ["versionnumber"] = 1234L, ["new_f6akindsid"] = Row,
        };
        full.FormattedValues["new_choice"] = "Two";
        full.FormattedValues["new_money"] = "$12.50";
        return full;
    }

    internal static Record LocalRow() =>
        new("new_f6akinds", Row) { ["new_name"] = "f6b", ["new_when"] = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc).ToLocalTime(), RowVersion = "77" };

    /// <summary>The model twin of the aliased values of <c>values.txt</c>.</summary>
    internal static Record Aliased()
    {
        var aliased = new Record("new_f6bplain", Row)
        {
            ["new_name"] = "f6b",
            ["acc.accountid"] = new AliasedColumnValue("account", "accountid", Account),
            ["acc.primarycontactid"] = new AliasedColumnValue("account", "primarycontactid", new RecordReference { LogicalName = "contact", Id = Account }),
            ["acc.name"] = new AliasedColumnValue("account", "name", "f6b account"),
            ["acc.telephone1"] = new AliasedColumnValue("account", "telephone1", null),
            ["acc.revenue"] = new AliasedColumnValue("account", "revenue", new MoneyValue(1.5000m)),
            ["total"] = new AliasedColumnValue("new_f6bplain", "new_count", 3),
            ["new_text"] = null,
        };
        aliased.FormattedValues["acc.name"] = "f6b account";
        aliased.FormattedValues["acc.revenue"] = "$1.50";
        return aliased;
    }

    /// <summary>A row with a link to <c>account</c> (alias <c>acc</c>) and, through it, to <c>contact</c> (alias <c>con</c>).</summary>
    internal static Record Linked(bool withContact)
    {
        var linked = new Record("new_f6bplain", Row)
        {
            ["new_name"] = "f6b",
            ["acc.accountid"] = new AliasedColumnValue("account", "accountid", Account),
            ["acc.name"] = new AliasedColumnValue("account", "name", "f6b account"),
            ["acc.telephone1"] = new AliasedColumnValue("account", "telephone1", null),
            ["acc.revenue"] = new AliasedColumnValue("account", "revenue", new MoneyValue(1.5000m)),
            ["acc.primarycontactid"] = new AliasedColumnValue("account", "primarycontactid", new RecordReference { LogicalName = "contact", Id = Contact }),
            ["con.lastname"] = new AliasedColumnValue("contact", "lastname", "f6b contact"),
        };
        if (withContact) linked["con.contactid"] = new AliasedColumnValue("contact", "contactid", Contact);
        linked.FormattedValues["acc.name"] = "f6b account";
        linked.FormattedValues["acc.revenue"] = "$1.50";
        linked.FormattedValues["acc.primarycontactid"] = "f6b contact";
        return linked;
    }

    internal static IReadOnlyDictionary<string, ODataExpand> OneLevel() =>
        new Dictionary<string, ODataExpand> { ["new_accountid"] = new("acc", AccountDefinition, new Dictionary<string, ODataExpand>()) };

    internal static IReadOnlyDictionary<string, ODataExpand> TwoLevels() => new Dictionary<string, ODataExpand>
    {
        ["new_accountid"] = new("acc", AccountDefinition,
            new Dictionary<string, ODataExpand> { ["primarycontactid"] = new("con", ContactDefinition, new Dictionary<string, ODataExpand>()) }),
    };

    internal static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> Unreadable = new Dictionary<string, IReadOnlySet<string>>
    {
        ["account"] = new HashSet<string>(["telephone1"]), ["new_f6bplain"] = new HashSet<string>(["new_text"]),
    };

    [Fact]
    public void Writer_writes_each_model_value()
    {
        var relationships = Store.GetOneToManyDefinitions();
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            // values.txt, section ToJsonValue: the model twin of each value, by the arm that writes it.
            var values = new (object? Value, string Expected)[]
            {
                (null, "null"),
                (new MoneyValue(12.5000m), "12.5"),
                (new MoneyValue(0.0100m), "0.01"),
                (12.3400m, "12.34"),
                (-0.000m, "0"),
                (new ChoiceValues { new(1), new(2) }, "\"1,2\""),
                (new ChoiceValues(), "\"\""),
                (new ChoiceValue(2), "2"),
                (new DateTime(2001, 2, 3, 4, 5, 6, 789, DateTimeKind.Utc), "\"2001-02-03T04:05:06Z\""),
                (new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Unspecified), "\"2001-02-03T04:05:06Z\""),
                (new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc).ToLocalTime(), "\"2001-02-03T04:05:06Z\""),
                (Row, Golden("\"{a:row}\"")),
                (new byte[] { 0, 1, 2, 250 }, "\"AAEC\\u002Bg==\""),
                ("f6b \"text\"", "\"f6b \\u0022text\\u0022\""),
                (true, "true"),
                (42, "42"),
                (9007199254740993L, "9007199254740993"),
                (1.25, "1.25"),
                (1e300, "1E+300"),
                (1.5f, "\"1.5\""),
                ((short)7, "\"7\""),
                (new DateTimeOffset(2001, 2, 3, 4, 5, 6, TimeSpan.FromHours(2)), "\"02/03/2001 04:05:06 \\u002B02:00\""),
                (new BooleanManagedProperty(true), "\"Microsoft.Xrm.Sdk.BooleanManagedProperty\""),
            };
            foreach (var (value, expected) in values) ValueJson(value).Should().Be(expected, value?.GetType().Name ?? "null");

            // values.txt, section ToJson.
            Json(ODataJson.ToJson(Full(), Kinds, Base)).Should().Be(Golden("""
                {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_f6akindss/$entity","@odata.etag":"W/\u0022{etag}\u0022","new_name":"f6b values","new_memo":"f6b memo","new_int":42,"new_bigint":9007199254740993,"new_decimal":12.34,"new_double":1.25,"new_money":12.5,"new_bool":true,"new_date":"2001-02-03T00:00:00Z","new_when":"2001-02-03T04:05:06Z","new_choice":2,"new_choices":"1,2","new_image":"iVBORw==","_new_accountid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"new_accountid","_new_accountid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"account","_new_accountid_value":"{a:account}","_new_customerid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"new_customerid_contact","_new_customerid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"contact","_new_customerid_value":"{a:account}","_new_parentid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"new_ParentId","_new_parentid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"new_f6akinds","_new_parentid_value":"{a:row}","versionnumber":"{version}","new_f6akindsid":"{a:row}"}
                """));
            Json(ODataJson.ToJson(Full(), Kinds, Base, ["new_name", "new_choice"], includeFormattedValues: true, relationships: relationships)).Should().Be(Golden("""
                {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_f6akindss(new_name,new_choice)/$entity","@odata.etag":"W/\u0022{etag}\u0022","new_name":"f6b values","new_memo":"f6b memo","new_int":42,"new_bigint":9007199254740993,"new_decimal":12.34,"new_double":1.25,"new_money@OData.Community.Display.V1.FormattedValue":"$12.50","new_money":12.5,"new_bool":true,"new_date":"2001-02-03T00:00:00Z","new_when":"2001-02-03T04:05:06Z","new_choice@OData.Community.Display.V1.FormattedValue":"Two","new_choice":2,"new_choices":"1,2","new_image":"iVBORw==","_new_accountid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"new_accountid","_new_accountid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"account","_new_accountid_value":"{a:account}","_new_customerid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"new_customerid_contact","_new_customerid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"contact","_new_customerid_value":"{a:account}","_new_parentid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"new_ParentId","_new_parentid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"new_f6akinds","_new_parentid_value":"{a:row}","versionnumber":"{version}","new_f6akindsid":"{a:row}"}
                """));
            Json(ODataJson.ToJson(LocalRow(), Kinds, Base)).Should().Be(Golden("""
                {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_f6akindss/$entity","@odata.etag":"W/\u0022{etag}\u0022","new_name":"f6b","new_when":"2001-02-03T04:05:06Z"}
                """, "77"));
            var unlisted = new Record("new_f6bplain", Row) { ["new_name"] = "f6b", ["new_count"] = 1.5f, ["new_text"] = new BooleanManagedProperty(false), ["new_nosuch"] = (short)3 };
            Json(ODataJson.ToJson(unlisted, Plain, Base)).Should().Be("""
                {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_f6bplains/$entity","new_name":"f6b","new_count":"1.5","new_text":"Microsoft.Xrm.Sdk.BooleanManagedProperty","new_nosuch":"3"}
                """);
            Json(ODataJson.ToJson(Aliased(), Plain, Base, includeFormattedValues: true)).Should().Be(Golden("""
                {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_f6bplains/$entity","new_name":"f6b","acc.accountid":"{a:account}","acc.primarycontactid":"{a:account}","acc.name@OData.Community.Display.V1.FormattedValue":"f6b account","acc.name":"f6b account","acc.telephone1":null,"acc.revenue@OData.Community.Display.V1.FormattedValue":"$1.50","acc.revenue":1.5,"total":3,"new_text":null}
                """));
            Json(ODataJson.ToJson(Aliased(), Plain, Base, includeFormattedValues: true, unreadable: Unreadable)).Should().Be(Golden("""
                {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_f6bplains/$entity","new_name":"f6b","acc.accountid":"{a:account}","acc.primarycontactid":"{a:account}","acc.name@OData.Community.Display.V1.FormattedValue":"f6b account","acc.name":"f6b account","acc.revenue@OData.Community.Display.V1.FormattedValue":"$1.50","acc.revenue":1.5,"total":3}
                """));
            var collectionAttribute = new Record("new_f6bplain", Row)
            {
                ["new_name"] = "f6b",
                ["new_parties"] = new RecordCollection { Records = [new Record("activityparty") { ["addressused"] = "f6b@example.com" }] },
            };
            Json(ODataJson.ToJson(collectionAttribute, Plain, Base)).Should().Be("""
                {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_f6bplains/$entity","new_name":"f6b"}
                """);
            var keyed = new Record("new_ed2cosmos", Row)
            {
                ["pb_name"] = "f6b",
                ["new_sensorid"] = new RecordReference
                {
                    LogicalName = "new_ed1sensor", Id = Sensor, KeyAttributes = new Dictionary<string, object?> { ["new_ed1sensorid"] = Sensor, ["partitionid"] = "f6b-p" },
                },
                ["new_accountid"] = new RecordReference { LogicalName = "account", KeyAttributes = new Dictionary<string, object?> { ["accountnumber"] = "f6b-1" } },
            };
            Json(ODataJson.ToJson(keyed, Cosmos, Base, relationships: relationships)).Should().Be(Golden("""
                {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_ed2cosmoss/$entity","pb_name":"f6b","_new_sensorid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"new_sensorid","_new_sensorid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"new_ed1sensor","_new_sensorid_value":"{a:sensor}","_new_accountid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"new_accountid","_new_accountid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"account","_new_accountid_value":"{empty}"}
                """));

            // values.txt, section ToRecordJson.
            Json(ToRecordJson(Full(), Kinds, true, relationships: relationships)).Should().Be(Golden("""
                {"@odata.etag":"W/\u0022{etag}\u0022","new_name":"f6b values","new_memo":"f6b memo","new_int":42,"new_bigint":9007199254740993,"new_decimal":12.34,"new_double":1.25,"new_money@OData.Community.Display.V1.FormattedValue":"$12.50","new_money":12.5,"new_bool":true,"new_date":"2001-02-03T00:00:00Z","new_when":"2001-02-03T04:05:06Z","new_choice@OData.Community.Display.V1.FormattedValue":"Two","new_choice":2,"new_choices":"1,2","new_image":"iVBORw==","_new_accountid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"new_accountid","_new_accountid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"account","_new_accountid_value":"{a:account}","_new_customerid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"new_customerid_contact","_new_customerid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"contact","_new_customerid_value":"{a:account}","_new_parentid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"new_ParentId","_new_parentid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"new_f6akinds","_new_parentid_value":"{a:row}","versionnumber":"{version}","new_f6akindsid":"{a:row}"}
                """));
            Json(ToRecordJson(Aliased(), Plain, false, unreadable: Unreadable)).Should().Be(Golden("""
                {"new_name":"f6b","acc.accountid":"{a:account}","acc.primarycontactid":"{a:account}","acc.name":"f6b account","acc.revenue":1.5,"total":3}
                """));

            // $expand of one and two levels, with and without formatted values, with the unreadable columns.
            foreach (var (label, record, expands, formatted, expected) in ExpandCases())
                Json(ODataJson.ToJson(record, Plain, Base, includeFormattedValues: formatted, expands: expands, relationships: relationships, unreadable: Unreadable))
                    .Should().Be(expected, label);

            // values.txt, section EntityCollectionJson.
            var collection = new RecordCollection { Records = [Full(), LocalRow()], EntityName = "new_f6akinds", TotalRecordCount = 2 };
            Json(EntityCollectionJson.ToJson(collection, Kinds, Base, ["new_name"], true, Base + "api/data/v9.2/new_f6akindss?$skiptoken=x", relationships: relationships,
                totalCountAnnotations: true)).Should().Be(Golden("""
                {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_f6akindss(new_name)","@odata.count":2,"@Microsoft.Dynamics.CRM.totalrecordcount":2,"@Microsoft.Dynamics.CRM.totalrecordcountlimitexceeded":false,"value":[{"@odata.etag":"W/\u0022{etag}\u0022","new_name":"f6b values","new_memo":"f6b memo","new_int":42,"new_bigint":9007199254740993,"new_decimal":12.34,"new_double":1.25,"new_money@OData.Community.Display.V1.FormattedValue":"$12.50","new_money":12.5,"new_bool":true,"new_date":"2001-02-03T00:00:00Z","new_when":"2001-02-03T04:05:06Z","new_choice@OData.Community.Display.V1.FormattedValue":"Two","new_choice":2,"new_choices":"1,2","new_image":"iVBORw==","_new_accountid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"new_accountid","_new_accountid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"account","_new_accountid_value":"{a:account}","_new_customerid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"new_customerid_contact","_new_customerid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"contact","_new_customerid_value":"{a:account}","_new_parentid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"new_ParentId","_new_parentid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"new_f6akinds","_new_parentid_value":"{a:row}","versionnumber":"{version}","new_f6akindsid":"{a:row}"},{"@odata.etag":"W/\u0022{etag2}\u0022","new_name":"f6b","new_when":"2001-02-03T04:05:06Z"}],"@odata.nextLink":"https://f6b.example/org/api/data/v9.2/new_f6akindss?$skiptoken=x"}
                """.Replace("{etag2}", "77", StringComparison.Ordinal)));
            var uncounted = new RecordCollection { Records = [Aliased()], EntityName = "new_f6bplain", TotalRecordCount = -1 };
            Json(EntityCollectionJson.ToJson(uncounted, Plain, Base, [], false, null, unreadable: Unreadable)).Should().Be(Golden("""
                {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_f6bplains","value":[{"new_name":"f6b","acc.accountid":"{a:account}","acc.primarycontactid":"{a:account}","acc.name":"f6b account","acc.revenue":1.5,"total":3}]}
                """));
            Json(EntityCollectionJson.ToJson(new RecordCollection(), Plain, Base, [], false, null)).Should().Be("""
                {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_f6bplains","@odata.count":0,"value":[]}
                """);

            // The count annotations with a total of -1, 0 and 3, and the records of a $expand.
            foreach (var (total, expected) in CountCases())
            {
                var counted = new RecordCollection
                {
                    Records = [Linked(withContact: true), Linked(withContact: false)], EntityName = "new_f6bplain", TotalRecordCount = total,
                    TotalRecordCountLimitExceeded = total == 3,
                };
                Json(EntityCollectionJson.ToJson(counted, Plain, Base, ["new_name"], true, null, TwoLevels(), relationships, Unreadable, totalCountAnnotations: true))
                    .Should().Be(expected, $"total {total}");
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    /// <summary>The <c>$expand</c> cases with the JSON today's writer gives for their SDK twins.</summary>
    private static IEnumerable<(string Label, Record Record, IReadOnlyDictionary<string, ODataExpand> Expands, bool Formatted, string Expected)> ExpandCases()
    {
        yield return ("one level", Linked(withContact: true), OneLevel(), false, Golden(ExpectedOneLevel));
        yield return ("one level, formatted values", Linked(withContact: true), OneLevel(), true, Golden(ExpectedOneLevelFormatted));
        yield return ("two levels", Linked(withContact: true), TwoLevels(), false, Golden(ExpectedTwoLevels));
        yield return ("two levels, formatted values", Linked(withContact: true), TwoLevels(), true, Golden(ExpectedTwoLevelsFormatted));
        yield return ("two levels, no row at the second", Linked(withContact: false), TwoLevels(), true, Golden(ExpectedTwoLevelsMissing));
    }

    private static IEnumerable<(int Total, string Expected)> CountCases()
    {
        yield return (-1, Golden(ExpectedCountMinusOne));
        yield return (0, Golden(ExpectedCountZero));
        yield return (3, Golden(ExpectedCountThree));
    }

    // The JSON of today's writer (the SDK ToJson before S.2f6b1 Task 3) for the SDK twins of the cases above.
    private const string ExpectedOneLevel = """
        {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_f6bplains/$entity","new_name":"f6b","con.lastname":"f6b contact","con.contactid":"d0d0d0d0-0000-4000-8000-000000f6b404","new_accountid":{"accountid":"d0d0d0d0-0000-4000-8000-000000f6b402","name":"f6b account","revenue":1.5,"_primarycontactid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"primarycontactid","_primarycontactid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"contact","_primarycontactid_value":"d0d0d0d0-0000-4000-8000-000000f6b404"}}
        """;
    private const string ExpectedOneLevelFormatted = """
        {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_f6bplains/$entity","new_name":"f6b","con.lastname":"f6b contact","con.contactid":"d0d0d0d0-0000-4000-8000-000000f6b404","new_accountid":{"accountid":"d0d0d0d0-0000-4000-8000-000000f6b402","name@OData.Community.Display.V1.FormattedValue":"f6b account","name":"f6b account","revenue@OData.Community.Display.V1.FormattedValue":"$1.50","revenue":1.5,"_primarycontactid_value@OData.Community.Display.V1.FormattedValue":"f6b contact","_primarycontactid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"primarycontactid","_primarycontactid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"contact","_primarycontactid_value":"d0d0d0d0-0000-4000-8000-000000f6b404"}}
        """;
    private const string ExpectedTwoLevels = """
        {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_f6bplains/$entity","new_name":"f6b","new_accountid":{"accountid":"d0d0d0d0-0000-4000-8000-000000f6b402","name":"f6b account","revenue":1.5,"_primarycontactid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"primarycontactid","_primarycontactid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"contact","_primarycontactid_value":"d0d0d0d0-0000-4000-8000-000000f6b404","primarycontactid":{"lastname":"f6b contact","contactid":"d0d0d0d0-0000-4000-8000-000000f6b404"}}}
        """;
    private const string ExpectedTwoLevelsFormatted = """
        {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_f6bplains/$entity","new_name":"f6b","new_accountid":{"accountid":"d0d0d0d0-0000-4000-8000-000000f6b402","name@OData.Community.Display.V1.FormattedValue":"f6b account","name":"f6b account","revenue@OData.Community.Display.V1.FormattedValue":"$1.50","revenue":1.5,"_primarycontactid_value@OData.Community.Display.V1.FormattedValue":"f6b contact","_primarycontactid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"primarycontactid","_primarycontactid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"contact","_primarycontactid_value":"d0d0d0d0-0000-4000-8000-000000f6b404","primarycontactid":{"lastname":"f6b contact","contactid":"d0d0d0d0-0000-4000-8000-000000f6b404"}}}
        """;
    private const string ExpectedTwoLevelsMissing = """
        {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_f6bplains/$entity","new_name":"f6b","new_accountid":{"accountid":"d0d0d0d0-0000-4000-8000-000000f6b402","name@OData.Community.Display.V1.FormattedValue":"f6b account","name":"f6b account","revenue@OData.Community.Display.V1.FormattedValue":"$1.50","revenue":1.5,"_primarycontactid_value@OData.Community.Display.V1.FormattedValue":"f6b contact","_primarycontactid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"primarycontactid","_primarycontactid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"contact","_primarycontactid_value":"d0d0d0d0-0000-4000-8000-000000f6b404","primarycontactid":null}}
        """;
    private const string ExpectedCountMinusOne = """
        {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_f6bplains(new_name)","@Microsoft.Dynamics.CRM.totalrecordcount":-1,"@Microsoft.Dynamics.CRM.totalrecordcountlimitexceeded":false,"value":[{"new_name":"f6b","new_accountid":{"accountid":"d0d0d0d0-0000-4000-8000-000000f6b402","name@OData.Community.Display.V1.FormattedValue":"f6b account","name":"f6b account","revenue@OData.Community.Display.V1.FormattedValue":"$1.50","revenue":1.5,"_primarycontactid_value@OData.Community.Display.V1.FormattedValue":"f6b contact","_primarycontactid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"primarycontactid","_primarycontactid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"contact","_primarycontactid_value":"d0d0d0d0-0000-4000-8000-000000f6b404","primarycontactid":{"lastname":"f6b contact","contactid":"d0d0d0d0-0000-4000-8000-000000f6b404"}}},{"new_name":"f6b","new_accountid":{"accountid":"d0d0d0d0-0000-4000-8000-000000f6b402","name@OData.Community.Display.V1.FormattedValue":"f6b account","name":"f6b account","revenue@OData.Community.Display.V1.FormattedValue":"$1.50","revenue":1.5,"_primarycontactid_value@OData.Community.Display.V1.FormattedValue":"f6b contact","_primarycontactid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"primarycontactid","_primarycontactid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"contact","_primarycontactid_value":"d0d0d0d0-0000-4000-8000-000000f6b404","primarycontactid":null}}]}
        """;
    private const string ExpectedCountZero = """
        {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_f6bplains(new_name)","@odata.count":0,"@Microsoft.Dynamics.CRM.totalrecordcount":0,"@Microsoft.Dynamics.CRM.totalrecordcountlimitexceeded":false,"value":[{"new_name":"f6b","new_accountid":{"accountid":"d0d0d0d0-0000-4000-8000-000000f6b402","name@OData.Community.Display.V1.FormattedValue":"f6b account","name":"f6b account","revenue@OData.Community.Display.V1.FormattedValue":"$1.50","revenue":1.5,"_primarycontactid_value@OData.Community.Display.V1.FormattedValue":"f6b contact","_primarycontactid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"primarycontactid","_primarycontactid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"contact","_primarycontactid_value":"d0d0d0d0-0000-4000-8000-000000f6b404","primarycontactid":{"lastname":"f6b contact","contactid":"d0d0d0d0-0000-4000-8000-000000f6b404"}}},{"new_name":"f6b","new_accountid":{"accountid":"d0d0d0d0-0000-4000-8000-000000f6b402","name@OData.Community.Display.V1.FormattedValue":"f6b account","name":"f6b account","revenue@OData.Community.Display.V1.FormattedValue":"$1.50","revenue":1.5,"_primarycontactid_value@OData.Community.Display.V1.FormattedValue":"f6b contact","_primarycontactid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"primarycontactid","_primarycontactid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"contact","_primarycontactid_value":"d0d0d0d0-0000-4000-8000-000000f6b404","primarycontactid":null}}]}
        """;
    private const string ExpectedCountThree = """
        {"@odata.context":"https://f6b.example/org/api/data/v9.2/$metadata#new_f6bplains(new_name)","@odata.count":3,"@Microsoft.Dynamics.CRM.totalrecordcount":3,"@Microsoft.Dynamics.CRM.totalrecordcountlimitexceeded":true,"value":[{"new_name":"f6b","new_accountid":{"accountid":"d0d0d0d0-0000-4000-8000-000000f6b402","name@OData.Community.Display.V1.FormattedValue":"f6b account","name":"f6b account","revenue@OData.Community.Display.V1.FormattedValue":"$1.50","revenue":1.5,"_primarycontactid_value@OData.Community.Display.V1.FormattedValue":"f6b contact","_primarycontactid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"primarycontactid","_primarycontactid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"contact","_primarycontactid_value":"d0d0d0d0-0000-4000-8000-000000f6b404","primarycontactid":{"lastname":"f6b contact","contactid":"d0d0d0d0-0000-4000-8000-000000f6b404"}}},{"new_name":"f6b","new_accountid":{"accountid":"d0d0d0d0-0000-4000-8000-000000f6b402","name@OData.Community.Display.V1.FormattedValue":"f6b account","name":"f6b account","revenue@OData.Community.Display.V1.FormattedValue":"$1.50","revenue":1.5,"_primarycontactid_value@OData.Community.Display.V1.FormattedValue":"f6b contact","_primarycontactid_value@Microsoft.Dynamics.CRM.associatednavigationproperty":"primarycontactid","_primarycontactid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"contact","_primarycontactid_value":"d0d0d0d0-0000-4000-8000-000000f6b404","primarycontactid":null}}]}
        """;

    // ---- the reader ------------------------------------------------------------------------------------------------------------

    private static JsonObject Body(string json) => JsonNode.Parse(json)!.AsObject();

    private static Record Read(string table, string json, bool replacePartyLists = false) =>
        ODataJson.ReadRecord(Body(json), Store.GetTable(table)!, Store, replacePartyLists);

    [Fact]
    public void Reader_reads_the_model_twins()
    {
        // Each kind (values.txt, the bodies of ODataJsonTests and ODataModelLayerTests).
        var kinds = Read("new_f6akinds", $$"""
            {"new_f6akindsid":"{{Row}}","new_name":"f6b","new_memo":"m","new_int":42,"new_bigint":9007199254740993,"new_decimal":12.3400,"new_double":1.25,
             "new_money":12.5000,"new_bool":true,"new_date":"2001-02-03","new_when":"2001-02-03T04:05:06+02:00","new_choice":2,"new_choices":"1, 2",
             "new_image":"iVBORw==","new_guid":"{{Account}}","statecode":0,"statuscode":1,
             "new_accountid@odata.bind":"/accounts({{Account}})","new_customerid_contact@odata.bind":"contacts({{Account}})",
             "new_ParentId@odata.bind":"{{Base}}api/data/v9.2/new_f6akindss({{Row}})","@odata.type":"#Microsoft.Dynamics.CRM.new_f6akinds",
             "new_name@OData.Community.Display.V1.FormattedValue":"x"}
            """);
        kinds.LogicalName.Should().Be("new_f6akinds");
        kinds.Id.Should().Be(Guid.Empty);
        kinds.Attributes.Keys.Should().Equal("new_f6akindsid", "new_name", "new_memo", "new_int", "new_bigint", "new_decimal", "new_double", "new_money",
            "new_bool", "new_date", "new_when", "new_choice", "new_choices", "new_image", "new_guid", "statecode", "statuscode", "new_accountid",
            "new_customerid", "new_parentid");
        kinds["new_f6akindsid"].Should().Be(Row);
        kinds["new_name"].Should().Be("f6b");
        kinds["new_memo"].Should().Be("m");
        kinds["new_int"].Should().BeOfType<int>().Which.Should().Be(42);
        kinds["new_bigint"].Should().BeOfType<long>().Which.Should().Be(9007199254740993L);
        kinds["new_decimal"].Should().BeOfType<decimal>().Which.ToString(CultureInfo.InvariantCulture).Should().Be("12.3400");
        kinds["new_double"].Should().BeOfType<double>().Which.Should().Be(1.25);
        kinds["new_money"].Should().BeOfType<MoneyValue>().Which.Value.ToString(CultureInfo.InvariantCulture).Should().Be("12.5000");
        kinds["new_bool"].Should().Be(true);
        kinds["new_date"].Should().Be(new DateTime(2001, 2, 3, 0, 0, 0, DateTimeKind.Utc));
        ((DateTime)kinds["new_when"]!).Should().Be(new DateTime(2001, 2, 3, 2, 5, 6, DateTimeKind.Utc));
        ((DateTime)kinds["new_when"]!).Kind.Should().Be(DateTimeKind.Utc);
        kinds["new_choice"].Should().BeOfType<ChoiceValue>().Which.Value.Should().Be(2);
        kinds["new_choices"].Should().BeOfType<ChoiceValues>().Which.Select(o => o.Value).Should().Equal(1, 2);
        kinds["new_image"].Should().BeOfType<byte[]>().Which.Should().Equal(137, 80, 78, 71);
        kinds["new_guid"].Should().Be(Account);
        kinds["statecode"].Should().BeOfType<ChoiceValue>().Which.Value.Should().Be(0);
        kinds["statuscode"].Should().BeOfType<ChoiceValue>().Which.Value.Should().Be(1);
        ShouldReference(kinds["new_accountid"], "account", Account);
        ShouldReference(kinds["new_customerid"], "contact", Account);
        ShouldReference(kinds["new_parentid"], "new_f6akinds", Row);
        kinds.FormattedValues.Should().BeEmpty();
        kinds.KeyAttributes.Should().BeEmpty();

        // Nulls stay null; a null bind is a null reference.
        var nulls = Read("new_f6akinds", """{"new_name":null,"new_money":null,"new_choices":null,"new_accountid@odata.bind":null}""");
        nulls.Attributes.Should().Equal(new Dictionary<string, object?> { ["new_name"] = null, ["new_money"] = null, ["new_choices"] = null, ["new_accountid"] = null });

        // The bind forms.
        foreach (var bind in new[] { $"accounts({Account})", $"/accounts({Account})", $"{Base}api/data/v9.2/accounts({Account})" })
            ShouldReference(Read("new_f6bplain", $$"""{"new_accountid@odata.bind":"{{bind}}"}""")["new_accountid"], "account", Account);

        // An elastic bind by key and partition, by key alone and by id.
        var byKey = Read("new_ed2cosmos", $$"""{"new_sensorid@odata.bind":"/new_ed1sensors(new_ed1sensorid={{Sensor}},partitionid='f6b-p')"}""")["new_sensorid"]
            .Should().BeOfType<RecordReference>().Which;
        byKey.LogicalName.Should().Be("new_ed1sensor");
        byKey.Id.Should().Be(Sensor);
        byKey.KeyAttributes.Should().Equal(new Dictionary<string, object?> { ["new_ed1sensorid"] = Sensor, ["partitionid"] = "f6b-p" });
        byKey.KeyAttributes.Keys.Should().Equal("new_ed1sensorid", "partitionid");
        var byKeyAlone = (RecordReference)Read("new_ed2cosmos", $$"""{"new_sensorid@odata.bind":"/new_ed1sensors(new_ed1sensorid={{Sensor}})"}""")["new_sensorid"]!;
        byKeyAlone.Id.Should().Be(Sensor);
        byKeyAlone.KeyAttributes.Should().Equal(new Dictionary<string, object?> { ["new_ed1sensorid"] = Sensor });
        ShouldReference(Read("new_ed2cosmos", $$"""{"new_sensorid@odata.bind":"/new_ed1sensors({{Sensor}})"}""")["new_sensorid"], "new_ed1sensor", Sensor);

        // The parties of an email on POST (only the types present) and on PATCH (every party list of the table).
        var parties = $$"""
            {"subject":"f6b","email_activity_parties":[
              {"participationtypemask":1,"partyid_systemuser@odata.bind":"/systemusers({{Row}})"},
              {"participationtypemask":2,"partyid_contact@odata.bind":"/contacts({{Contact}})","addressused":"c@example.com"},
              {"participationtypemask":2,"addressused":"x@example.com"}]}
            """;
        var posted = Read("email", parties);
        posted.Attributes.Keys.Should().Equal("subject", "from", "to");
        var from = posted["from"].Should().BeOfType<RecordCollection>().Which;
        from.EntityName.Should().Be("activityparty");
        from.Records.Should().ContainSingle();
        from.Records[0].LogicalName.Should().Be("activityparty");
        ShouldReference(from.Records[0]["partyid"], "systemuser", Row);
        var to = (RecordCollection)posted["to"]!;
        to.EntityName.Should().Be("activityparty");
        to.Records.Should().HaveCount(2);
        ShouldReference(to.Records[0]["partyid"], "contact", Contact);
        to.Records[0]["addressused"].Should().Be("c@example.com");
        to.Records[0].Attributes.Keys.Should().Equal("partyid", "addressused");
        to.Records[1].Attributes.Should().Equal(new Dictionary<string, object?> { ["addressused"] = "x@example.com" });
        var patched = Read("email", parties, replacePartyLists: true);
        patched.Attributes.Keys.Should().Equal("subject", "from", "to", "cc", "bcc", "related");
        foreach (var column in new[] { "cc", "bcc", "related" })
        {
            var empty = patched[column].Should().BeOfType<RecordCollection>().Which;
            empty.EntityName.Should().Be("activityparty");
            empty.Records.Should().BeEmpty();
        }
        ((RecordCollection)Read("email", """{"email_activity_parties":[]}""", replacePartyLists: true)["to"]!).Records.Should().BeEmpty();

        // The attachment's objecttypecode next to its objectid bind: not stored.
        var attachment = Read("activitymimeattachment", $$"""{"objecttypecode":"email","objectid@odata.bind":"/emails({{Row}})","filename":"a.txt"}""");
        attachment.Attributes.Keys.Should().Equal("objectid", "filename");
        ShouldReference(attachment["objectid"], "email", Row);

        // Each refused body: the 400 text of FromJson. FromJson now reads with the same reader as the model, so this loop guards only the
        // shim's equality with it, not the refusal texts.
        foreach (var (table, json) in RefusedBodies())
        {
            var model = Refusal(() => Read(table, json));
            var sdk = Refusal(() => ODataJson.ReadRecord(Body(json), Store.GetTable(table)!, Store).ToSdk());
            model.Should().Be(sdk, json);
        }
    }

    private static void ShouldReference(object? value, string logicalName, Guid id)
    {
        var reference = value.Should().BeOfType<RecordReference>().Which;
        reference.LogicalName.Should().Be(logicalName);
        reference.Id.Should().Be(id);
        reference.Name.Should().BeNull();
        reference.KeyAttributes.Should().BeEmpty();
        reference.RowVersion.Should().BeNull();
    }

    private static string Refusal(Action act) =>
        act.Should().Throw<XrmdFaultException>().Where(e => e.ErrorCode == ErrorCodes.InvalidArgument && e.HttpStatus == 400).Which.Message;

    private static IEnumerable<(string Table, string Json)> RefusedBodies()
    {
        foreach (var json in new[]
                 {
                     """{ "new_count": "seven" }""", """{ "new_count": 1.5 }""", """{ "new_name": 3 }""", """{ "new_count": "1" }""",
                     """{ "new_nosuch": 1 }""", """{ "_new_accountid_value": "6f1b5c55-2a8e-4b8e-9d55-3c1a1b2c3d4e" }""",
                     """{ "new_accountid": "6f1b5c55-2a8e-4b8e-9d55-3c1a1b2c3d4e" }""",
                     """{ "new_name@odata.bind": "/accounts(6f1b5c55-2a8e-4b8e-9d55-3c1a1b2c3d4e)" }""",
                     """{ "new_accountid@odata.bind": "/nosuchset(6f1b5c55-2a8e-4b8e-9d55-3c1a1b2c3d4e)" }""",
                     """{ "new_accountid@odata.bind": "/accounts(notaguid)" }""", """{ "new_accountid@odata.bind": 1 }""",
                     """{ "new_accountid@odata.bind": "accounts" }""",
                 })
            yield return ("new_f6bplain", json);
        foreach (var json in new[]
                 {
                     """{ "new_money": "1" }""", """{ "new_when": "not a date" }""", """{ "new_when": "11/07/2026" }""", """{ "new_double": 1e400 }""",
                     """{ "new_bool": "yes" }""", """{ "new_choices": "1,x" }""", """{ "new_choice": "1" }""", """{ "statecode": 1.5 }""",
                     """{ "new_image": "not base64!" }""", """{ "new_guid": "nope" }""",
                     $$"""{ "new_customerid@odata.bind": "/accounts({{Account}})" }""",
                     $$"""{ "new_customerid_account@odata.bind": "/contacts({{Contact}})" }""",
                     $$"""{ "new_customerid_account@odata.bind": "/accounts({{Account}})", "new_customerid_contact@odata.bind": "/contacts({{Contact}})" }""",
                 })
            yield return ("new_f6akinds", json);
        yield return ("new_ed2cosmos", $$"""{ "new_sensorid@odata.bind": "/new_f6bplains(new_f6bplainid={{Row}},partitionid='p1')" }""");
        foreach (var json in new[]
                 {
                     """{ "email_activity_parties": {} }""", """{ "email_activity_parties": [1] }""",
                     """{ "email_activity_parties": [{ "addressused": "a@example.com" }] }""",
                     """{ "email_activity_parties": [{ "participationtypemask": "1" }] }""",
                     """{ "email_activity_parties": [{ "participationtypemask": 8 }] }""",
                     """{ "email_activity_parties": [{ "participationtypemask": 9 }] }""",
                     """{ "email_activity_parties": [{ "participationtypemask": 5 }] }""",
                     """{ "email_activity_parties": [{ "participationtypemask": 1, "addressused": 1 }] }""",
                     """{ "email_activity_parties": [{ "participationtypemask": 1, "other": 1 }] }""",
                     $$"""{ "email_activity_parties": [{ "participationtypemask": 1, "activityid_email@odata.bind": "/emails({{Row}})" }] }""",
                 })
            yield return ("email", json);
        foreach (var json in new[]
                 {
                     """{ "objecttypecode": 1 }""", """{ "objecttypecode": "email" }""",
                     $$"""{ "objecttypecode": "account", "objectid@odata.bind": "/emails({{Row}})" }""",
                 })
            yield return ("activitymimeattachment", json);
    }
}
