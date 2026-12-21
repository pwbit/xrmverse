using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Metadata.Computed;
using Xrmd.Model.Security;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Async;
using Xrmd.Security;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pins (S.2i2b, Decision 10) of the organization service's SDK edge, written on the code before the SDK twins it calls move
/// into the edge or to the tests, into <c>tests/fixtures/core-edge-twin/</c>: (a) the answers of the messages the edge answers outside
/// the pipeline, (b) what the edge's write and read checks answer and leave in the caller's entity, (c) the <c>data</c> of a duplicate
/// detection job. Each pin runs on an organization on a database of its own, so every row is a seeded one or one the test writes
/// (prefix <c>ce</c>). Every answer is printed with its kind or as the exception's type, error code, HTTP status and text; every list is
/// ordered by an ordinal key; ids, dates and versions are masked. A missing file is written once and the test fails; an existing file is
/// never rewritten. These are twin pins of our own members, not goldens of a stored or wire format.
/// </summary>
[Collection("xrmd")]
public sealed class CoreEdgeTwinTests(XrmdFixture fx)
{
    private const string TwinDirectory = "core-edge-twin";
    private const string Item = "ce_item", Child = "ce_child", Elastic = "ce_elastic", Unknown = "ce_none";

    private static readonly DateTime Noon = new(2020, 6, 15, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>A fixed id: the same on every run, so the masks name it the same way.</summary>
    private static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"ce0e0000-0000-4000-8000-{n:D12}"));

    private static Label L(string text) => new(text, 1033);

    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // ==== the organization of a pin =================================================================================================

    /// <summary>
    /// On the kit's own database: the publisher <c>cepublisher</c> (prefix <c>ce</c>), the user-owned table <see cref="Item"/> (<c>ce_name</c>,
    /// the autonumber <c>ce_code</c>, <c>ce_plain</c>, the money <c>ce_amount</c>, the whole number <c>ce_quantity</c> and the calculated
    /// <c>ce_total</c> = amount × quantity), <see cref="Child"/> with the lookup <c>ce_itemid</c> to it, and the elastic <see cref="Elastic"/>,
    /// all created through the organization service.
    /// </summary>
    private static async Task TablesAsync(CoreScenarioKit kit)
    {
        var admin = kit.Admin;
        await admin.CreateAsync(new Entity("publisher", Fixed(1))
        {
            ["uniquename"] = "cepublisher", ["friendlyname"] = "cepublisher", ["customizationprefix"] = "ce", ["customizationoptionvalueprefix"] = 10078,
        });
        async Task TableAsync(string name, string? tableType = null)
        {
            var entity = new EntityMetadata
            {
                LogicalName = name, SchemaName = name, DisplayName = L(name), DisplayCollectionName = L(name + "s"), OwnershipType = OwnershipTypes.UserOwned,
            };
            if (tableType is not null) entity.TableType = tableType;
            await admin.ExecuteAsync(new CreateEntityRequest
            {
                Entity = entity,
                PrimaryAttribute = new StringAttributeMetadata
                {
                    LogicalName = "ce_name", SchemaName = "ce_name", MaxLength = 100, DisplayName = L("Name"),
                    RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                },
            });
        }
        Task ColumnAsync(string table, AttributeMetadata column)
        {
            column.SchemaName ??= column.LogicalName;
            column.DisplayName ??= L(column.LogicalName);
            return admin.ExecuteAsync(new CreateAttributeRequest { EntityName = table, Attribute = column });
        }
        await TableAsync(Item);
        await ColumnAsync(Item, new StringAttributeMetadata { LogicalName = "ce_code", MaxLength = 100, AutoNumberFormat = "CE-{SEQNUM:4}" });
        await ColumnAsync(Item, new StringAttributeMetadata { LogicalName = "ce_plain", MaxLength = 100 });
        await ColumnAsync(Item, new MoneyAttributeMetadata { LogicalName = "ce_amount", PrecisionSource = 2 });
        await ColumnAsync(Item, new IntegerAttributeMetadata { LogicalName = "ce_quantity" });
        var total = new MoneyAttributeMetadata { LogicalName = "ce_total", PrecisionSource = 0, Precision = 2, SourceType = ComputedColumnRules.Calculated };
        ComputedColumnRulesSdk.SetFormula(total, File.ReadAllText(Path.Combine(System.AppContext.BaseDirectory, "fixtures", "calculated", "arithmetic-money.xaml"))
            .Replace("xrmv_calcorder", Item).Replace("xrmv_", "ce_"));
        await ColumnAsync(Item, total);
        await TableAsync(Child);
        await admin.ExecuteAsync(new CreateOneToManyRequest
        {
            OneToManyRelationship = new OneToManyRelationshipMetadata
            {
                SchemaName = "ce_item_ce_child", ReferencedEntity = Item, ReferencedAttribute = "ce_itemid", ReferencingEntity = Child,
            },
            Lookup = new LookupAttributeMetadata { LogicalName = "ce_itemid", SchemaName = "ce_itemid", DisplayName = L("Item") },
        });
        await TableAsync(Elastic, ElasticTables.TableTypeElastic);
        kit.Cache.Invalidate();
    }

    /// <summary>The pin's text with the kit's masks, a privilege name written <c>{privilege}</c>.</summary>
    private static string Masked(CoreScenarioKit kit, string text) =>
        Regex.Replace(kit.Normalize(text, keepFixedDates: true), @"\bprv[A-Za-z0-9_]+", "{privilege}");

    private static void AssertTwin(string name, string text) => CoreDump.AssertGolden(name, text, TwinDirectory);

    private static string FaultText(Exception ex) => CoreDump.Response(null, ex);

    /// <summary>The answer of <paramref name="call"/>: the response's type, name and results, or the fault.</summary>
    private static async Task<string> ResponseAsync(Func<Task<OrganizationResponse>> call)
    {
        OrganizationResponse response;
        try
        {
            response = await call();
        }
        catch (Exception ex)
        {
            return FaultText(ex);
        }
        // Long or ordered-by-the-engine results as a count and a digest of their lines, ordered (the list itself is not in the file).
        if (response.Results.TryGetValue("RolePrivileges", out var value) && value is RolePrivilege[] privileges)
            response.Results["RolePrivileges"] = Digest(privileges.Select(p => string.Join("|",
                p.PrivilegeId.ToString("D"), p.Depth.ToString(), p.BusinessUnitId.ToString("D"), p.PrivilegeName ?? "null")));
        if (response.Results.TryGetValue("FormattedResults", out var formatted) && formatted is string workbook)
            // The import log's times (HH:mm:ss.ff) change with every run.
            response.Results["FormattedResults"] = string.Create(CultureInfo.InvariantCulture,
                $"[{workbook.Length}] sha256:{Sha(Regex.Replace(workbook, @"\b\d{2}:\d{2}:\d{2}\.\d{2}\b", "{time}"))}");
        return CoreDump.Response(response, null, byName: true, fixedDates: true);
    }

    private static string Digest(IEnumerable<string> lines)
    {
        var sorted = lines.Order(StringComparer.Ordinal).ToList();
        return string.Create(CultureInfo.InvariantCulture, $"{sorted.Count} entries, sha256:{Sha(string.Join("\n", sorted))}");
    }

    /// <summary>The value <paramref name="call"/> returns, or the fault.</summary>
    private static async Task<string> ValueAsync(Func<Task<object?>> call)
    {
        try
        {
            return CoreDump.ValueText("Result", await call(), byName: true, fixedDates: true);
        }
        catch (Exception ex)
        {
            return FaultText(ex);
        }
    }

    // ==== (a) the messages the edge answers outside the pipeline =================================================================

    /// <summary>
    /// S.2i2b, Decision 10(a): on an organization of its own with the tables of <see cref="TablesAsync"/>, the answer of
    /// <see cref="OrganizationServiceSdk.ExecuteAsync(OrganizationService, OrganizationRequest, CancellationToken)"/> for each request of
    /// the pin, as the
    /// administrator and, for the access reads, RetrieveUserPrivileges and WhoAmI, as the user <c>crg user</c> of the core response goldens'
    /// scenarios (<see cref="CoreScenarioKit.UserAsync"/>, with a role of its own).
    /// </summary>
    [Fact]
    public async Task Edge_messages_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        kit.Section = "ce";
        await TablesAsync(kit);
        var admin = kit.Admin;
        var itemTable = kit.Store.GetTable(Item)!;
        var userId = await kit.UserAsync((PrivilegeNames.For(AccessMask.ReadAccess, itemTable), DepthMask.Basic));
        kit.Name(userId, "crg user");
        var userOid = (Guid)(await kit.ScalarAsync($"SELECT azureactivedirectoryobjectid FROM data.systemuser WHERE systemuserid = '{userId:D}'"))!;
        var user = TestServices.NewOrganizationService(kit.Services, userOid);
        var userRef = new EntityReference("systemuser", userId);
        var adminRef = new EntityReference("systemuser", kit.Caller.UserId);

        var shared = await admin.CreateAsync(new Entity(Item, Fixed(10)) { ["ce_name"] = "ce shared" });
        var unshared = await admin.CreateAsync(new Entity(Item, Fixed(11)) { ["ce_name"] = "ce unshared" });
        kit.Name(shared, "shared row");
        kit.Name(unshared, "unshared row");
        await admin.ExecuteAsync(new GrantAccessRequest
        {
            Target = new EntityReference(Item, shared), PrincipalAccess = new PrincipalAccess { Principal = userRef, AccessMask = AccessRights.ReadAccess },
        });
        var parent = await admin.CreateAsync(new Entity(Item, Fixed(12)) { ["ce_name"] = "ce parent" });
        kit.Name(parent, "parent row");
        var app = await admin.CreateAsync(new Entity("appmodule", Fixed(13)) { ["name"] = "ce app", ["uniquename"] = "ce_app" });
        kit.Name(app, "app");
        var page = await admin.CreateAsync(new Entity("webresource", Fixed(14))
        {
            ["name"] = "ce_/page.js", ["displayname"] = "ce page", ["webresourcetype"] = new OptionSetValue(3),
            ["content"] = Convert.ToBase64String("var ce = 1;"u8.ToArray()),
        });
        kit.Name(page, "web resource");
        var importJob = Fixed(15);
        kit.Name(importJob, "import job");
        await admin.ExecuteAsync(new ImportSolutionRequest
        {
            CustomizationFile = SolutionImportProbeTests.ManagedFile("1.0.0.0"), ImportJobId = importJob,
        });
        kit.Name(CoreScenarioKit.UnknownId, "unknown");

        static OrganizationRequest R(string name, params (string Key, object? Value)[] parameters)
        {
            var request = new OrganizationRequest(name);
            foreach (var (key, value) in parameters) request[key] = value;
            return request;
        }
        var adminCases = new List<(string Label, OrganizationRequest Request)>();
        var userCases = new List<(string Label, OrganizationRequest Request)>();
        void Both(string label, OrganizationRequest request)
        {
            adminCases.Add((label, request));
            userCases.Add((label, request));
        }

        // ---- the access reads ----
        var sharedRef = new EntityReference(Item, shared);
        var unsharedRef = new EntityReference(Item, unshared);
        Both("RetrievePrincipalAccess, the shared row, the user", R("RetrievePrincipalAccess", ("Target", sharedRef), ("Principal", userRef)));
        Both("RetrievePrincipalAccess, the unshared row, the user", R("RetrievePrincipalAccess", ("Target", unsharedRef), ("Principal", userRef)));
        Both("RetrievePrincipalAccess, the shared row, the administrator", R("RetrievePrincipalAccess", ("Target", sharedRef), ("Principal", adminRef)));
        Both("RetrievePrincipalAccess without Target", R("RetrievePrincipalAccess", ("Principal", userRef)));
        Both("RetrievePrincipalAccess without Principal", R("RetrievePrincipalAccess", ("Target", sharedRef)));
        Both("RetrievePrincipalAccess, an unknown row", R("RetrievePrincipalAccess", ("Target", new EntityReference(Item, CoreScenarioKit.UnknownId)), ("Principal", userRef)));
        Both("RetrievePrincipalAccess, an unknown table", R("RetrievePrincipalAccess", ("Target", new EntityReference(Unknown, shared)), ("Principal", userRef)));
        Both("RetrieveSharedPrincipalsAndAccess, the shared row", R("RetrieveSharedPrincipalsAndAccess", ("Target", sharedRef)));
        Both("RetrieveSharedPrincipalsAndAccess, the unshared row", R("RetrieveSharedPrincipalsAndAccess", ("Target", unsharedRef)));
        Both("RetrieveSharedPrincipalsAndAccess without Target", R("RetrieveSharedPrincipalsAndAccess"));
        Both("retrieveprincipalaccess (another casing), the shared row", R("retrieveprincipalaccess", ("Target", sharedRef), ("Principal", userRef)));

        // ---- RetrieveUserPrivileges ----
        Both("RetrieveUserPrivileges, the administrator", R("RetrieveUserPrivileges", ("UserId", kit.Caller.UserId)));
        Both("RetrieveUserPrivileges, the user", R("RetrieveUserPrivileges", ("UserId", userId)));
        Both("RetrieveUserPrivileges, an unknown id", R("RetrieveUserPrivileges", ("UserId", CoreScenarioKit.UnknownId)));
        Both("RetrieveUserPrivileges without UserId", R("RetrieveUserPrivileges"));
        Both("RetrieveUserPrivileges, UserId empty", R("RetrieveUserPrivileges", ("UserId", Guid.Empty)));

        // ---- the autonumber messages ----
        void Admin(string label, OrganizationRequest request) => adminCases.Add((label, request));
        foreach (var (label, table, column) in new[]
                 {
                     ("the autonumber column", Item, "ce_code"), ("a column without a format", Item, "ce_plain"),
                     ("an unknown table", Unknown, "ce_code"), ("an unknown column", Item, "ce_nothing"),
                 })
        {
            Admin($"GetAutoNumberSeed, {label}", R("GetAutoNumberSeed", ("EntityName", table), ("AttributeName", column)));
            Admin($"SetAutoNumberSeed, {label}, 500", R("SetAutoNumberSeed", ("EntityName", table), ("AttributeName", column), ("Value", 500L)));
            Admin($"GetAutoNumberSeed, {label}, after the seed", R("GetAutoNumberSeed", ("EntityName", table), ("AttributeName", column)));
            Admin($"GetNextAutoNumberValue, {label}", R("GetNextAutoNumberValue", ("EntityName", table), ("AttributeName", column)));
        }
        Admin("SetAutoNumberSeed, an int value", R("SetAutoNumberSeed", ("EntityName", Item), ("AttributeName", "ce_code"), ("Value", 7)));
        Admin("SetAutoNumberSeed, a negative value", R("SetAutoNumberSeed", ("EntityName", Item), ("AttributeName", "ce_code"), ("Value", -1L)));
        Admin("SetAutoNumberSeed, a string value", R("SetAutoNumberSeed", ("EntityName", Item), ("AttributeName", "ce_code"), ("Value", "9")));
        Admin("SetAutoNumberSeed without Value", R("SetAutoNumberSeed", ("EntityName", Item), ("AttributeName", "ce_code")));
        Admin("GetAutoNumberSeed without EntityName", R("GetAutoNumberSeed", ("AttributeName", "ce_code")));
        Admin("GetAutoNumberSeed without AttributeName", R("GetAutoNumberSeed", ("EntityName", Item)));
        Admin("GetNextAutoNumberValue without parameters", R("GetNextAutoNumberValue"));
        Admin("getnextautonumbervalue (another casing)", R("getnextautonumbervalue", ("EntityName", Item), ("AttributeName", "ce_code")));

        // ---- the time zone messages ----
        foreach (var code in new[] { 85, 4, 9999 })
        {
            var c = code.ToString(CultureInfo.InvariantCulture);
            Admin($"LocalTimeFromUtcTime, code {c}, a UTC time", R("LocalTimeFromUtcTime", ("TimeZoneCode", code), ("UtcTime", Noon)));
            Admin($"LocalTimeFromUtcTime, code {c}, an unspecified time", R("LocalTimeFromUtcTime", ("TimeZoneCode", code),
                ("UtcTime", DateTime.SpecifyKind(Noon, DateTimeKind.Unspecified))));
            // The same instant in the machine's zone: the answer does not depend on that zone.
            Admin($"LocalTimeFromUtcTime, code {c}, a local time of the same instant", R("LocalTimeFromUtcTime", ("TimeZoneCode", code),
                ("UtcTime", Noon.ToLocalTime())));
            Admin($"UtcTimeFromLocalTime, code {c}, an unspecified time", R("UtcTimeFromLocalTime", ("TimeZoneCode", code),
                ("LocalTime", DateTime.SpecifyKind(Noon, DateTimeKind.Unspecified))));
            Admin($"UtcTimeFromLocalTime, code {c}, a UTC time", R("UtcTimeFromLocalTime", ("TimeZoneCode", code), ("LocalTime", Noon)));
            Admin($"UtcTimeFromLocalTime, code {c}, a local time of the same wall clock", R("UtcTimeFromLocalTime", ("TimeZoneCode", code),
                ("LocalTime", DateTime.SpecifyKind(Noon, DateTimeKind.Local))));
        }
        Admin("LocalTimeFromUtcTime without TimeZoneCode", R("LocalTimeFromUtcTime", ("UtcTime", Noon)));
        Admin("LocalTimeFromUtcTime without UtcTime", R("LocalTimeFromUtcTime", ("TimeZoneCode", 85)));
        Admin("LocalTimeFromUtcTime, UtcTime a string", R("LocalTimeFromUtcTime", ("TimeZoneCode", 85), ("UtcTime", "2020-06-15T12:00:00Z")));
        Admin("UtcTimeFromLocalTime without TimeZoneCode", R("UtcTimeFromLocalTime", ("LocalTime", Noon)));
        Admin("UtcTimeFromLocalTime without LocalTime", R("UtcTimeFromLocalTime", ("TimeZoneCode", 85)));
        Admin("UtcTimeFromLocalTime, TimeZoneCode a string", R("UtcTimeFromLocalTime", ("TimeZoneCode", "85"), ("LocalTime", Noon)));

        // ---- the other reads ----
        Admin("RetrieveAppComponents, the app", R("RetrieveAppComponents", ("AppModuleId", app)));
        Admin("RetrieveAppComponents, an unknown id", R("RetrieveAppComponents", ("AppModuleId", CoreScenarioKit.UnknownId)));
        Admin("RetrieveAppComponents without AppModuleId", R("RetrieveAppComponents"));
        foreach (var type in new[] { 0, 1, 2, 3 })
            Admin($"InitializeFrom, the parent row to {Child}, TargetFieldType {type.ToString(CultureInfo.InvariantCulture)}", R("InitializeFrom",
                ("EntityMoniker", new EntityReference(Item, parent)), ("TargetEntityName", Child), ("TargetFieldType", new OptionSetValue(type))));
        Admin($"InitializeFrom, the parent row to {Child}, no TargetFieldType", R("InitializeFrom",
            ("EntityMoniker", new EntityReference(Item, parent)), ("TargetEntityName", Child)));
        var all = ("TargetFieldType", (object?)new OptionSetValue(0));
        Admin($"InitializeFrom, the parent row to {Item}", R("InitializeFrom",
            ("EntityMoniker", new EntityReference(Item, parent)), ("TargetEntityName", Item), all));
        Admin("InitializeFrom without EntityMoniker", R("InitializeFrom", ("TargetEntityName", Child), all));
        Admin("InitializeFrom without TargetEntityName", R("InitializeFrom", ("EntityMoniker", new EntityReference(Item, parent)), all));
        Admin("InitializeFrom, an unknown target table", R("InitializeFrom",
            ("EntityMoniker", new EntityReference(Item, parent)), ("TargetEntityName", Unknown), all));
        Admin("InitializeFrom, an unknown source table", R("InitializeFrom",
            ("EntityMoniker", new EntityReference(Unknown, parent)), ("TargetEntityName", Child), all));
        Admin("InitializeFrom, an unknown row", R("InitializeFrom",
            ("EntityMoniker", new EntityReference(Item, CoreScenarioKit.UnknownId)), ("TargetEntityName", Child), all));
        Admin("InitializeFrom, TargetFieldType an int", R("InitializeFrom",
            ("EntityMoniker", new EntityReference(Item, parent)), ("TargetEntityName", Child), ("TargetFieldType", 0)));
        Admin("RetrieveUnpublished, the web resource", R("RetrieveUnpublished",
            ("Target", new EntityReference("webresource", page)), ("ColumnSet", new ColumnSet("name", "displayname", "webresourcetype"))));
        Admin("RetrieveUnpublished, the web resource, all columns", R("RetrieveUnpublished",
            ("Target", new EntityReference("webresource", page)), ("ColumnSet", new ColumnSet(true))));
        Admin("RetrieveUnpublished, an unknown id", R("RetrieveUnpublished",
            ("Target", new EntityReference("webresource", CoreScenarioKit.UnknownId)), ("ColumnSet", new ColumnSet("name"))));
        Admin("RetrieveUnpublished without ColumnSet", R("RetrieveUnpublished", ("Target", new EntityReference("webresource", page))));
        Admin("RetrieveUnpublished without Target", R("RetrieveUnpublished", ("ColumnSet", new ColumnSet("name"))));
        Admin($"RetrieveUnpublished, a row of {Item}", R("RetrieveUnpublished",
            ("Target", new EntityReference(Item, parent)), ("ColumnSet", new ColumnSet("ce_name"))));
        Admin("RetrieveEnvironmentVariableSecretValue, an unknown name", R("RetrieveEnvironmentVariableSecretValue", ("EnvironmentVariableName", "ce_nosuch")));
        Admin("RetrieveEnvironmentVariableSecretValue without EnvironmentVariableName", R("RetrieveEnvironmentVariableSecretValue"));
        Both("WhoAmI", R("WhoAmI"));
        Admin("RetrieveFormattedImportJobResults without ImportJobId", R("RetrieveFormattedImportJobResults"));
        Admin("RetrieveFormattedImportJobResults, ImportJobId empty", R("RetrieveFormattedImportJobResults", ("ImportJobId", Guid.Empty)));
        Admin("RetrieveFormattedImportJobResults, an unknown id", R("RetrieveFormattedImportJobResults", ("ImportJobId", CoreScenarioKit.UnknownId)));
        Admin("RetrieveFormattedImportJobResults, ImportJobId a string", R("RetrieveFormattedImportJobResults", ("ImportJobId", importJob.ToString("D"))));
        Admin("RetrieveFormattedImportJobResults, the import job", R("RetrieveFormattedImportJobResults", ("ImportJobId", importJob)));

        var text = new StringBuilder();
        foreach (var (who, service, cases) in new[] { ("the administrator", admin, adminCases), ("crg user", user, userCases) })
            foreach (var (label, request) in cases)
                text.Append("## ").Append(label).Append(", as ").Append(who).Append('\n')
                    .Append(await ResponseAsync(() => service.ExecuteAsync(request)));
        AssertTwin("edge-messages.txt", Masked(kit, text.ToString()));
    }

    // ==== (b) the write and read checks ==========================================================================================

    /// <summary>
    /// S.2i2b, Decision 10(b): on an organization of its own with the tables of <see cref="TablesAsync"/>, a row <c>ce target</c> of
    /// <see cref="Item"/> and a row of <see cref="Elastic"/> in partition <c>p1</c>, each entity of the pin through each write entry of the
    /// organization service (<c>CreateAsync</c>, <c>UpdateAsync</c> and <c>ExecuteAsync</c> of Create, Update, Upsert, CreateMultiple and
    /// UpdateMultiple), then each read (<c>RetrieveAsync</c>, <c>RetrieveMultipleAsync</c> and <c>ExecuteAsync</c> of Retrieve and
    /// RetrieveMultiple, with each <c>UnMaskedData</c> value), as the administrator: the outcome, then the caller's entity after the call
    /// (also after a fault). Last, a <c>systemuser</c> created through the edge: its <c>usersettings.owneridtype</c> and whether it has a
    /// <c>queueid</c>, read with SQL.
    /// </summary>
    [Fact]
    public async Task Edge_write_checks_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        kit.Section = "ce";
        await TablesAsync(kit);
        var admin = kit.Admin;
        var target = await admin.CreateAsync(new Entity(Item, Fixed(20)) { ["ce_name"] = "ce target", ["ce_amount"] = new Money(2m), ["ce_quantity"] = 3 });
        kit.Name(target, "target row");
        // The reads read a row the writes leave as it is.
        var read = await admin.CreateAsync(new Entity(Item, Fixed(22)) { ["ce_name"] = "ce read", ["ce_amount"] = new Money(2m), ["ce_quantity"] = 3 });
        kit.Name(read, "read row");
        var elasticRow = Fixed(21);
        kit.Name(elasticRow, "elastic row");
        await admin.CreateAsync(new Entity(Elastic, elasticRow) { ["ce_name"] = "ce elastic", ["partitionid"] = "p1" });
        kit.Name(CoreScenarioKit.UnknownId, "unknown");
        var next = 100;

        // Each entity of the pin, fresh for each call: for a Create (no id but by key) or for an Update (the target row's id).
        var entities = new (string Label, Func<bool, Entity> Make)[]
        {
            ("valid", create => new Entity(Item, create ? Guid.Empty : target) { ["ce_name"] = "ce valid", ["ce_amount"] = new Money(4m), ["ce_quantity"] = 5 }),
            ("an unknown table", create => new Entity(Unknown, create ? Guid.Empty : target) { ["ce_name"] = "ce unknown" }),
            ("a null table name", create => new Entity { Id = create ? Guid.Empty : target, ["ce_name"] = "ce null" }),
            ("an attribute the table lacks", create => new Entity(Item, create ? Guid.Empty : target) { ["ce_name"] = "ce lacks", ["ce_nothing"] = 1 }),
            ("a value of the wrong type", create => new Entity(Item, create ? Guid.Empty : target) { ["ce_name"] = "ce wrong", ["ce_quantity"] = "three" }),
            ("a value for the calculated column", create => new Entity(Item, create ? Guid.Empty : target)
            {
                ["ce_name"] = "ce calculated", ["ce_total"] = new Money(99m), ["ce_amount"] = new Money(1.5m), ["ce_quantity"] = 2,
            }),
            ("a value for the calculated column and a value of the wrong type", create => new Entity(Item, create ? Guid.Empty : target)
            {
                ["ce_total"] = new Money(99m), ["ce_name"] = "ce calculated wrong", ["ce_quantity"] = 2.5m,
            }),
            ("by an alternate key of a standard table", create => new Entity(Item, "ce_name", "ce target") { ["ce_plain"] = "ce by key" }),
            ("by key on the elastic table", create =>
            {
                var id = create ? Fixed(next++) : elasticRow;
                return new Entity(Elastic, new KeyAttributeCollection { ["ce_elasticid"] = id, ["partitionid"] = "p1" }) { ["ce_name"] = "ce by key" };
            }),
            ("by key on the elastic table, another partition value", create =>
                new Entity(Elastic, new KeyAttributeCollection { ["ce_elasticid"] = create ? Fixed(next++) : elasticRow, ["partitionid"] = "p1" })
                {
                    ["ce_name"] = "ce other partition", ["partitionid"] = "p2",
                }),
            ("on the elastic table with a partitionid value", create =>
                new Entity(Elastic, create ? Fixed(next++) : elasticRow) { ["ce_name"] = "ce partition value", ["partitionid"] = "p1" }),
        };
        // Name the ids the elastic cases give, so a write by key that fills the id shows it by name.
        for (var n = 100; n < 100 + 7 * entities.Length; n++) kit.Name(Fixed(n), "given id " + n.ToString(CultureInfo.InvariantCulture));

        var writes = new (string Label, bool Create, Func<Entity, Task<object?>> Call)[]
        {
            ("CreateAsync", true, async e => await admin.CreateAsync(e)),
            ("UpdateAsync", false, async e => { await admin.UpdateAsync(e); return null; }),
            ("ExecuteAsync Create", true, async e => await admin.ExecuteAsync(new CreateRequest { Target = e })),
            ("ExecuteAsync Update", false, async e => await admin.ExecuteAsync(new UpdateRequest { Target = e })),
            ("ExecuteAsync Upsert", false, async e => await admin.ExecuteAsync(new UpsertRequest { Target = e })),
            ("ExecuteAsync CreateMultiple", true, async e => await admin.ExecuteAsync(new CreateMultipleRequest
                { Targets = new EntityCollection([e]) { EntityName = e.LogicalName } })),
            ("ExecuteAsync UpdateMultiple", false, async e => await admin.ExecuteAsync(new UpdateMultipleRequest
                { Targets = new EntityCollection([e]) { EntityName = e.LogicalName } })),
        };

        var text = new StringBuilder();
        foreach (var (call, create, run) in writes)
            foreach (var (label, make) in entities)
            {
                var entity = make(create);
                text.Append("## ").Append(call).Append(", ").Append(label).Append('\n');
                text.Append(await ValueAsync(() => run(entity)));
                text.Append(CoreDump.ValueText("Entity after", entity, fixedDates: true));
            }

        // ---- the reads ----
        var columns = new ColumnSet("ce_name", "ce_code", "ce_amount", "ce_quantity", "ce_total");
        var reads = new List<(string Label, Func<Task<object?>> Call)>
        {
            ("RetrieveAsync, the read row", async () => await admin.RetrieveAsync(Item, read, columns)),
            ("RetrieveAsync, an unknown table", async () => await admin.RetrieveAsync(Unknown, read, columns)),
            ("RetrieveAsync, a null table name", async () => await admin.RetrieveAsync(null!, read, columns)),
            ("RetrieveAsync, an unknown id", async () => await admin.RetrieveAsync(Item, CoreScenarioKit.UnknownId, columns)),
            ("RetrieveAsync, an unknown column", async () => await admin.RetrieveAsync(Item, read, new ColumnSet("ce_nothing"))),
        };
        var queries = new (string Label, Func<QueryBase> Make)[]
        {
            ("a QueryExpression", () => new QueryExpression(Item)
            {
                ColumnSet = columns, Criteria = { Conditions = { new ConditionExpression("ce_name", ConditionOperator.Equal, "ce read") } },
            }),
            ("a QueryExpression of an unknown table", () => new QueryExpression(Unknown) { ColumnSet = new ColumnSet("ce_name") }),
            ("a QueryExpression with an unknown column", () => new QueryExpression(Item) { ColumnSet = new ColumnSet("ce_nothing") }),
            ("a QueryByAttribute", () => new QueryByAttribute(Item) { ColumnSet = columns, Attributes = { "ce_name" }, Values = { "ce read" } }),
            ("a QueryByAttribute with more values than attributes", () => new QueryByAttribute(Item)
            {
                ColumnSet = columns, Attributes = { "ce_name" }, Values = { "ce read", "ce other" },
            }),
            ("a FetchExpression", () => new FetchExpression(
                $"<fetch><entity name='{Item}'><attribute name='ce_name' /><attribute name='ce_total' /><filter><condition attribute='ce_name' operator='eq' value='ce read' /></filter></entity></fetch>")),
            ("a FetchExpression of malformed XML", () => new FetchExpression($"<fetch><entity name='{Item}'><attribute name='ce_name'></entity>")),
        };
        foreach (var (label, make) in queries) reads.Add(($"RetrieveMultipleAsync, {label}", async () => await admin.RetrieveMultipleAsync(make())));
        reads.Add(("RetrieveMultipleAsync, null", async () => await admin.RetrieveMultipleAsync((QueryBase)null!)));

        var unmasked = new (string Label, object? Value, bool Given)[]
        {
            ("true", true, true), ("\"true\"", "true", true), ("\" TRUE \"", " TRUE ", true), ("false", false, true), ("\"x\"", "x", true),
            ("1", 1, true), ("null", null, true), ("absent", null, false),
        };
        foreach (var (label, value, given) in unmasked)
        {
            reads.Add(($"ExecuteAsync Retrieve, the read row, UnMaskedData {label}", async () =>
            {
                var request = new RetrieveRequest { Target = new EntityReference(Item, read), ColumnSet = columns };
                if (given) request[UnmaskedData.Parameter] = value;
                return await admin.ExecuteAsync(request);
            }));
            reads.Add(($"ExecuteAsync RetrieveMultiple, a QueryExpression, UnMaskedData {label}", async () =>
            {
                var request = new RetrieveMultipleRequest { Query = queries[0].Make() };
                if (given) request[UnmaskedData.Parameter] = value;
                return await admin.ExecuteAsync(request);
            }));
        }
        reads.Add(("ExecuteAsync Retrieve, unmaskeddata true (another casing)", async () =>
        {
            var request = new RetrieveRequest { Target = new EntityReference(Item, read), ColumnSet = columns };
            request["unmaskeddata"] = true;
            return await admin.ExecuteAsync(request);
        }));
        reads.Add(("ExecuteAsync Retrieve, an unknown table", async () =>
            await admin.ExecuteAsync(new RetrieveRequest { Target = new EntityReference(Unknown, read), ColumnSet = columns })));
        reads.Add(("ExecuteAsync Retrieve, by an alternate key of a standard table", async () =>
            await admin.ExecuteAsync(new RetrieveRequest { Target = new EntityReference(Item, "ce_name", "ce read"), ColumnSet = columns })));
        reads.Add(("ExecuteAsync Retrieve, by key on the elastic table", async () => await admin.ExecuteAsync(new RetrieveRequest
        {
            Target = new EntityReference(Elastic, new KeyAttributeCollection { ["ce_elasticid"] = elasticRow, ["partitionid"] = "p1" }),
            ColumnSet = new ColumnSet("ce_name", "partitionid"),
        })));
        foreach (var (label, make) in queries)
            reads.Add(($"ExecuteAsync RetrieveMultiple, {label}", async () => await admin.ExecuteAsync(new RetrieveMultipleRequest { Query = make() })));
        foreach (var (label, call) in reads)
            text.Append("## ").Append(label).Append('\n').Append(await ValueAsync(call));

        // ---- a user created through the edge ----
        var root = await SecurityTestHelper.RootBusinessUnitAsync(kit.ConnectionString);
        var newUser = new Entity("systemuser")
        {
            ["fullname"] = "ce new user", ["domainname"] = "ce.new@example.invalid", ["azureactivedirectoryobjectid"] = Fixed(30),
            ["businessunitid"] = new EntityReference("businessunit", root),
        };
        text.Append("## CreateAsync, a systemuser\n");
        var created = await admin.CreateAsync(newUser);
        kit.Name(created, "new user");
        text.Append(CoreDump.ValueText("Entity after", newUser, fixedDates: true));
        var ownerType = await kit.ScalarAsync($"SELECT owneridtype FROM data.usersettings WHERE systemuserid = '{created:D}'");
        var queue = await kit.ScalarAsync($"SELECT queueid FROM data.systemuser WHERE systemuserid = '{created:D}'");
        text.Append("usersettings.owneridtype: ").Append(ownerType is null ? "null" : ownerType.GetType().Name + ":" + Convert.ToString(ownerType, CultureInfo.InvariantCulture))
            .Append('\n').Append("systemuser.queueid set: ").Append(queue is not null ? "True" : "False").Append('\n');
        AssertTwin("edge-writes.txt", Masked(kit, text.ToString()));
    }

    // ==== (c) the data of a duplicate detection job ==============================================================================

    /// <summary>
    /// S.2i2b, Decision 10(c): on an organization of its own with the tables of <see cref="TablesAsync"/>, duplicate detection on for
    /// <see cref="Item"/> and a published rule on <c>ce_name</c>: BulkDetectDuplicates through the organization service with each query
    /// of the pin, and through the Web API action (a model caller): the outcome, then the <c>data</c> of the job's
    /// <c>asyncoperation</c> row, read with SQL.
    /// </summary>
    [Fact]
    public async Task Job_query_data_is_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        kit.Section = "ce";
        await TablesAsync(kit);
        var admin = kit.Admin;
        await admin.ExecuteAsync(new UpdateEntityRequest
        {
            Entity = new EntityMetadata { LogicalName = Item, IsDuplicateDetectionEnabled = new BooleanManagedProperty(true) },
        });
        var organization = (Guid)(await kit.ScalarAsync("SELECT organizationid FROM data.organization"))!;
        await admin.UpdateAsync(new Entity("organization", organization) { [DuplicateDetectionSchema.OrgEnabled] = true });
        var rule = await admin.CreateAsync(new Entity(DuplicateDetectionSchema.Rule, Fixed(40))
        {
            ["name"] = "ce rule", ["baseentityname"] = Item, ["matchingentityname"] = Item, ["excludeinactiverecords"] = false, ["iscasesensitive"] = false,
        });
        await admin.CreateAsync(new Entity(DuplicateDetectionSchema.Condition, Fixed(41))
        {
            ["regardingobjectid"] = new EntityReference(DuplicateDetectionSchema.Rule, rule),
            ["baseattributename"] = "ce_name", ["matchingattributename"] = "ce_name",
            ["operatorcode"] = new OptionSetValue((int)DuplicateDetectionSchema.DuplicateOperator.ExactMatch),
        });
        var publish = (Guid)(await admin.ExecuteAsync(new PublishDuplicateRuleRequest { DuplicateRuleId = rule })).Results["JobId"];
        var worker = new AsyncOperationWorker(kit.Services, kit.Services.GetRequiredService<AsyncOperationQueue>(),
            Options.Create(new PipelineOptions { AsyncPollInterval = TimeSpan.FromMilliseconds(100) }));
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (Convert.ToInt32(await kit.ScalarAsync($"SELECT statecode FROM data.asyncoperation WHERE asyncoperationid = '{publish:D}'"),
                   CultureInfo.InvariantCulture) != 3)
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the publish job completes");
            if (!await worker.RunOnceAsync(default)) await Task.Delay(20);
        }
        kit.Cache.Invalidate();

        var text = new StringBuilder();
        async Task DataAsync(string label, Func<Task<Guid>> enqueue)
        {
            text.Append("## ").Append(label).Append('\n');
            Guid job;
            try
            {
                job = await enqueue();
            }
            catch (Exception ex)
            {
                text.Append(FaultText(ex));
                return;
            }
            kit.Name(job, "job " + label);
            var data = await kit.ScalarAsync($"SELECT data FROM data.asyncoperation WHERE asyncoperationid = '{job:D}'");
            text.Append("data: ").Append(data is string s ? "String:" + CoreDump.Quote(s) : data is null ? "null" : data.GetType().Name).Append('\n');
        }
        async Task<Guid> SdkAsync(QueryBase query, string name) =>
            (Guid)(await admin.ExecuteAsync(new BulkDetectDuplicatesRequest { Query = query, JobName = name })).Results["JobId"];

        await DataAsync("the organization service, a QueryExpression", () => SdkAsync(new QueryExpression(Item)
        {
            ColumnSet = new ColumnSet("ce_name", "ce_quantity"),
            Criteria = { Conditions = { new ConditionExpression("ce_quantity", ConditionOperator.GreaterThan, 1) } },
            Orders = { new OrderExpression("ce_name", OrderType.Descending) },
        }, "ce qe"));
        await DataAsync("the organization service, a QueryExpression with every column and a link", () => SdkAsync(new QueryExpression(Item)
        {
            ColumnSet = new ColumnSet(true),
            Criteria = new FilterExpression(LogicalOperator.Or)
            {
                Conditions =
                {
                    new ConditionExpression("ce_name", ConditionOperator.Like, "ce%"),
                    new ConditionExpression("ce_amount", ConditionOperator.Null),
                    new ConditionExpression("ce_quantity", ConditionOperator.In, 1, 2, 3),
                },
            },
            LinkEntities = { new LinkEntity(Item, Child, "ce_itemid", "ce_itemid", JoinOperator.LeftOuter) { EntityAlias = "child" } },
        }, "ce qe link"));
        await DataAsync("the organization service, a QueryByAttribute", () => SdkAsync(new QueryByAttribute(Item)
        {
            ColumnSet = new ColumnSet("ce_name"), Attributes = { "ce_name" }, Values = { "ce target" },
        }, "ce qba"));
        await DataAsync("the organization service, a FetchExpression", () => SdkAsync(new FetchExpression(
            $"<fetch><entity name='{Item}'><attribute name='ce_name' /><filter><condition attribute='ce_quantity' operator='gt' value='1' /></filter></entity></fetch>"),
            "ce fetch"));
        // A condition value of a type outside the model set (a float): the model writer cannot carry the query.
        await DataAsync("the organization service, a QueryExpression with a float value", () => SdkAsync(new QueryExpression(Item)
        {
            ColumnSet = new ColumnSet("ce_name"), Criteria = { Conditions = { new ConditionExpression("ce_quantity", ConditionOperator.Equal, 2.5f) } },
        }, "ce float"));
        await DataAsync("the organization service, a QueryExpression with a short value", () => SdkAsync(new QueryExpression(Item)
        {
            ColumnSet = new ColumnSet("ce_name"), Criteria = { Conditions = { new ConditionExpression("ce_quantity", ConditionOperator.Equal, (short)2) } },
        }, "ce short"));

        using var client = kit.CreateClient();
        async Task<Guid> WebApiAsync(JsonObject query, string name)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/data/v9.2/BulkDetectDuplicates")
            {
                Content = new StringContent(new JsonObject { ["Query"] = query, ["JobName"] = name }.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"{(int)response.StatusCode} {body}");
            return Guid.Parse(JsonNode.Parse(body)!["JobId"]!.GetValue<string>());
        }
        await DataAsync("the Web API action, a QueryExpression", () => WebApiAsync(new JsonObject
        {
            ["@odata.type"] = "#Microsoft.Dynamics.CRM.QueryExpression", ["EntityName"] = Item,
        }, "ce webapi qe"));
        await DataAsync("the Web API action, a FetchExpression", () => WebApiAsync(new JsonObject
        {
            ["@odata.type"] = "#Microsoft.Dynamics.CRM.FetchExpression",
            ["Query"] = $"<fetch><entity name='{Item}'><attribute name='ce_name' /></entity></fetch>",
        }, "ce webapi fetch"));
        AssertTwin("job-query-data.txt", Masked(kit, text.ToString()));
    }
}
