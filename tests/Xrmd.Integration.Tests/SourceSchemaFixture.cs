using System.Text;
using System.Text.Json.Nodes;
using Xrmd.Migration.Packaging;
using Xrmd.Migration.Records;
using static Xrmd.Integration.Tests.MigrationTestPackage;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The <c>schema/source.json</c> of a data-only package (format 3, migration scenarios spec §5.1) in the shape the exporter writes it, and
/// packages that carry it. Invented names: the customer's table <c>new_project</c> (a name, a lookup to account), the custom columns
/// <c>account.new_segment</c> (choice), <c>account.new_code</c> (text) and <c>account.new_tier</c> (choice the target already has), the
/// N:N <c>new_project_contact</c>, a status reason of account and one of new_project, the publisher <c>contoso</c> (prefix <c>new</c>).
/// </summary>
internal static class SourceSchemaFixture
{
    public static readonly Guid Account1 = Guid.Parse("7a000000-0000-0000-0000-000000000001"), Account2 = Guid.Parse("7a000000-0000-0000-0000-000000000002");
    public static readonly Guid Project1 = Guid.Parse("7b000000-0000-0000-0000-000000000001"), Project2 = Guid.Parse("7b000000-0000-0000-0000-000000000002"),
        Project3 = Guid.Parse("7b000000-0000-0000-0000-000000000003"), Contact1 = Guid.Parse("7c000000-0000-0000-0000-000000000001");

    public static JsonObject Label(string text) => new() { ["LocalizedLabels"] = new JsonArray(new JsonObject { ["Label"] = text, ["LanguageCode"] = 1033 }) };

    private static JsonObject Option(int value, string label, int? state = null)
    {
        var o = new JsonObject { ["Value"] = value, ["Label"] = Label(label) };
        if (state is not null) o["State"] = state;
        return o;
    }

    public static JsonObject Schema() => new()
    {
        ["tables"] = new JsonArray(new JsonObject
        {
            ["table"] = "new_project",
            ["metadata"] = new JsonObject
            {
                ["@odata.context"] = "https://contoso.example.com/api/data/v9.2/$metadata#EntityDefinitions/$entity",
                ["MetadataId"] = Guid.NewGuid().ToString(), ["LogicalName"] = "new_project", ["SchemaName"] = "new_Project",
                ["EntitySetName"] = "new_projects", ["PrimaryIdAttribute"] = "new_projectid", ["PrimaryNameAttribute"] = "new_name",
                ["DisplayName"] = Label("Project"), ["DisplayCollectionName"] = Label("Projects"), ["OwnershipType"] = "UserOwned",
                ["IsActivity"] = false, ["TableType"] = "Standard", ["HasNotes"] = true, ["HasActivities"] = false,
            },
        }),
        ["columns"] = new JsonArray(
            Column("new_project", "new_name", "String", new JsonObject { ["@odata.type"] = "#Microsoft.Dynamics.CRM.StringAttributeMetadata", ["MaxLength"] = 200,
                ["RequiredLevel"] = new JsonObject { ["Value"] = "ApplicationRequired" } }),
            Column("new_project", "new_accountid", "Lookup", new JsonObject { ["@odata.type"] = "#Microsoft.Dynamics.CRM.LookupAttributeMetadata", ["Targets"] = new JsonArray("account") },
                new JsonObject
                {
                    ["SchemaName"] = "new_account_new_project", ["ReferencedEntity"] = "account", ["ReferencedAttribute"] = "accountid",
                    ["ReferencingEntity"] = "new_project", ["ReferencingAttribute"] = "new_accountid", ["RelationshipType"] = "OneToManyRelationship",
                }),
            Column("account", "new_segment", "Picklist", new JsonObject
            {
                ["OptionSet"] = new JsonObject
                {
                    ["MetadataId"] = Guid.NewGuid().ToString(), ["IsGlobal"] = false, ["OptionSetType"] = "Picklist", ["Name"] = "account_new_segment",
                    ["Options"] = new JsonArray(Option(100000000, "Retail"), Option(100000003, "Partner")),
                },
            }),
            Column("account", "new_code", "String", new JsonObject { ["@odata.type"] = "#Microsoft.Dynamics.CRM.StringAttributeMetadata", ["MaxLength"] = 100 }),
            Column("account", "new_tier", "Picklist", new JsonObject
            {
                ["OptionSet"] = new JsonObject
                {
                    ["MetadataId"] = Guid.NewGuid().ToString(), ["IsGlobal"] = false, ["OptionSetType"] = "Picklist", ["Name"] = "account_new_tier",
                    ["Options"] = new JsonArray(Option(100000000, "Gold"), Option(100000003, "Platinum")),
                },
            }),
            Column("account", "msdyn_gdproptout", "Boolean", new JsonObject { ["@odata.type"] = "#Microsoft.Dynamics.CRM.BooleanAttributeMetadata" })),
        ["relationships"] = new JsonArray(new JsonObject
        {
            ["schemaName"] = "new_project_contact",
            ["metadata"] = new JsonObject
            {
                ["@odata.context"] = "x", ["SchemaName"] = "new_project_contact", ["Entity1LogicalName"] = "new_project", ["Entity2LogicalName"] = "contact",
                ["IntersectEntityName"] = "new_project_contact", ["Entity1IntersectAttribute"] = "new_projectid", ["Entity2IntersectAttribute"] = "contactid",
                ["RelationshipType"] = "ManyToManyRelationship",
            },
        }),
        ["optionValues"] = new JsonArray(new JsonObject
        {
            ["table"] = "account", ["column"] = "new_tier", ["value"] = 100000003, ["metadata"] = Option(100000003, "Platinum"),
        }),
        ["statusValues"] = new JsonArray(
            new JsonObject { ["table"] = "account", ["column"] = "statuscode", ["value"] = 100000002, ["state"] = 0, ["metadata"] = Option(100000002, "Waiting", 0) },
            new JsonObject { ["table"] = "new_project", ["column"] = "statuscode", ["value"] = 100000004, ["state"] = 1, ["metadata"] = Option(100000004, "Merged", 1) }),
        ["publishers"] = new JsonArray(new JsonObject { ["uniqueName"] = "contoso", ["prefix"] = "new", ["optionValuePrefix"] = 10000, ["friendlyName"] = "Contoso" }),
    };

    private static JsonObject Column(string table, string column, string type, JsonObject metadata, JsonObject? relationship = null)
    {
        metadata["LogicalName"] = column;
        metadata["SchemaName"] = column;
        metadata["AttributeType"] = type;
        metadata["DisplayName"] = Label(column);
        var item = new JsonObject { ["table"] = table, ["column"] = column, ["type"] = type, ["metadata"] = metadata };
        if (relationship is not null) item["relationship"] = relationship;
        return item;
    }

    /// <summary>A format-3 package with <see cref="Schema"/> (or <paramref name="schema"/>) and its data.</summary>
    public static string Package(string root, JsonObject? schema = null, Action<PackageBuilder>? more = null, PackageMapsPart? maps = null,
        bool lookupValues = false) => BuildStructured(root, p =>
    {
        p.File("schema/source.json", Encoding.UTF8.GetBytes((schema ?? Schema()).ToJsonString()));
        p.File("schema/unsupported.json", "[]"u8.ToArray());
        p.Table("account", "accountid",
        [
            Record(Account1, ("name", new StringValue("Fabrikam")), ("new_segment", new OptionValue(100000000)), ("new_code", new StringValue("F-1")),
                ("new_tier", new OptionValue(100000003)), ("statuscode", new OptionValue(100000002)), ("statecode", new OptionValue(0))),
            Record(Account2, ("name", new StringValue("Contoso")), ("new_segment", new OptionValue(100000003)), ("new_code", new StringValue("C-2"))),
        ]);
        p.Table("new_project", "new_projectid",
        [
            Record(Project1, ("new_name", new StringValue("Alpha")), ("new_accountid", new LookupValue("account", Account1))),
            Record(Project2, ("new_name", new StringValue("Beta")), ("statecode", new OptionValue(1)), ("statuscode", new OptionValue(100000004))),
            lookupValues
                ? Record(Project3, ("new_name", new StringValue("Gamma")), ("new_quoteid", new LookupValue("quote", Guid.Parse("7d000000-0000-0000-0000-000000000001"))))
                : Record(Project3, ("new_name", new StringValue("Gamma"))),
        ]);
        p.Table("contact", "contactid", [Record(Contact1, ("lastname", new StringValue("Example")))]);
        p.Relationship("new_project_contact", [Record(Guid.NewGuid(), ("new_projectid", new GuidValue(Project1)), ("contactid", new GuidValue(Contact1)))]);
        more?.Invoke(p);
    }, maps);
}
