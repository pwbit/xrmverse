using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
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
using Xrmd.Metadata.Sdk;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c3a: the probes of the Web API's rollup function (<see cref="Xrmd.WebApi.RollupActions"/>:
/// <c>GET CalculateRollupField(…)</c>), elastic query function (<see cref="Xrmd.WebApi.CosmosQueryFunction"/>:
/// <c>GET ExecuteCosmosSqlQuery(…)</c>) and duplicate detection operations (<see cref="Xrmd.WebApi.DuplicateDetectionActions"/>:
/// <c>POST duplicaterules({id})/Microsoft.Dynamics.CRM.PublishDuplicateRule</c>, <c>POST UnpublishDuplicateRule</c>,
/// <c>GET RetrieveDuplicates(…)</c>, <c>POST BulkDetectDuplicates</c>), written on the code before those routes send their requests
/// through the organization service's model door; the later tasks keep them green with the goldens unchanged. Each probe writes, per
/// case, the request (method, path, the headers that matter, the body) and the answer (status, the headers the route sets, the body),
/// then what the case reads behind it (the context dumps of a step, the webhook bodies, the queued jobs, the rows, the rule and its
/// match codes), to its own file under <c>tests/fixtures/webapi-compute-golden/</c> (<see cref="CoreDump.AssertGolden"/>: written once,
/// never rewritten). Every test runs on the shared organization, on the probe's own tables <c>new_f6c3secure</c> and
/// <c>new_f6c3order</c> (<see cref="EnsureTablesAsync"/>), the elastic table <c>new_crgelastic</c> of the core goldens and
/// <c>new_ed2cosmos</c> of <see cref="ElasticMessageProbeTests"/> (each made if missing, kept); every row, rule, job, step, plug-in type,
/// service endpoint, user and role a probe makes has a fixed id (or is read back by the id the server gave it) and is removed by its id.
/// </summary>
[Collection("xrmd")]
public sealed class WebApiComputeProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "webapi-compute-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Ns = "Microsoft.Dynamics.CRM";

    /// <summary>The probe's tables: the rollup row (with the duplicate detection columns) and its orders.</summary>
    internal const string Secure = "new_f6c3secure", Order = "new_f6c3order";

    internal const string SecureId = Secure + "id", OrderId = Order + "id";
    internal const string Elastic = "new_crgelastic", ElasticId = Elastic + "id";
    internal const string Cosmos = "new_ed2cosmos", CosmosId = Cosmos + "id";
    internal const string DumpType = "Xrmd.TestPlugins.ContextDumpPlugin", BridgeType = "Xrmd.TestPlugins.BridgeProbePlugin";
    internal const string Rollup = "CalculateRollupField", CosmosQuery = "ExecuteCosmosSqlQuery", Publish = "PublishDuplicateRule",
        Unpublish = "UnpublishDuplicateRule", RetrieveDuplicates = "RetrieveDuplicates", Bulk = "BulkDetectDuplicates";

    /// <summary>The six messages the routes send, in the order of the plan.</summary>
    internal static readonly string[] Messages = [Rollup, CosmosQuery, Publish, Unpublish, RetrieveDuplicates, Bulk];

    /// <summary>The rollup columns of <c>new_f6c3secure</c>: a count, a decimal sum, a Currency sum and a hierarchical Currency sum.</summary>
    internal const string Count = "new_ordercount", Total = "new_ordertotal", MoneyTotal = "new_ordermoney", Tree = "new_treebudget",
        SecureTotal = "new_securetotal";

    /// <summary>
    /// A fixed id: <c>d0d0d0d0-0000-4000-8000-0000f6c3{n:D4}</c> (contexts 0100 to 0299, steps 0300 to 0499, faults 0500 to 0999,
    /// answers 1000 to 1199; the door tests 2000 to 3999, 4000 to 4199 and 4200 to 4499).
    /// </summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-0000f6c3{n:D4}"));

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    private static string InList(IEnumerable<Guid> ids)
    {
        var list = ids.Select(i => "'" + i.ToString("D") + "'").ToList();
        return list.Count == 0 ? "NULL" : string.Join(", ", list);
    }

    // ==== the tables ===============================================================================================================

    private static readonly SemaphoreSlim TablesLock = new(1, 1);

    private static Label Label(string text) => new(text, 1033);

    private static string Xaml(string name) =>
        File.ReadAllText(Path.Combine(System.AppContext.BaseDirectory, "fixtures", "rollup", "real", $"account-{name}.xaml"));

    /// <summary>The parity export's rollup <paramref name="name"/> over the orders of the probe (<c>new_f6c3order</c> by <c>new_parentid</c>).</summary>
    private static string OrderXaml(string name) => Xaml(name)
        .Replace("xrmv_calcorder_AccountId_account", "new_f6c3order_parent", StringComparison.Ordinal)
        .Replace("xrmv_accountid", "new_parentid", StringComparison.Ordinal)
        .Replace("xrmv_calcorder", Order, StringComparison.Ordinal)
        .Replace("xrmv_", "new_", StringComparison.Ordinal);

    /// <summary>
    /// <c>new_f6c3secure</c> and <c>new_f6c3order</c>, made once if absent (names fixed, never deleted). <c>new_f6c3secure</c>: user-owned,
    /// primary column <c>new_name</c>, <c>new_budget</c> (Currency), <c>new_code</c> (the duplicate rules' column), <c>new_secret</c> (a
    /// secured text column), the lookup <c>new_accountid</c> to <c>account</c>, the hierarchical self lookup
    /// <c>new_treeparentid</c> (relationship <c>new_f6c3secure_tree</c>), duplicate detection on, and the rollups of the parity export over
    /// the orders: <c>new_ordercount</c> (COUNT), <c>new_ordertotal</c> (SUM of <c>new_amount</c> of status 2), <c>new_ordermoney</c> (SUM
    /// of <c>new_price</c> of status 2, Currency), <c>new_treebudget</c> (SUM of <c>new_budget</c> over the hierarchy, Currency) and the
    /// secured <c>new_securetotal</c> (as <c>new_ordertotal</c>). <c>new_f6c3order</c>: user-owned, <c>new_name</c>, <c>new_amount</c>
    /// (decimal), <c>new_price</c> (Currency), <c>new_status</c> (choice 1 to 3) and the lookup <c>new_parentid</c> to <c>new_f6c3secure</c>
    /// (relationship <c>new_f6c3order_parent</c>).
    /// </summary>
    internal static async Task EnsureTablesAsync(CoreScenarioKit kit)
    {
        await TablesLock.WaitAsync();
        try
        {
            var admin = kit.Admin;
            async Task TableAsync(string table, string display)
            {
                if (kit.Store.GetTable(table) is not null) return;
                var entity = TestHelpers.Entity(table, table, display);
                entity.OwnershipType = OwnershipTypes.UserOwned;
                await admin.ExecuteAsync(new CreateEntityRequest
                {
                    Entity = entity,
                    PrimaryAttribute = new StringAttributeMetadata
                    {
                        LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = Label("Name"),
                        RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                    },
                });
            }
            bool Has(string table, string column) => kit.Store.GetTable(table)?.Attributes?.Any(a => a.LogicalName == column) == true;
            async Task ColumnAsync(string table, AttributeMetadata column)
            {
                if (!Has(table, column.LogicalName)) await admin.ExecuteAsync(new CreateAttributeRequest { EntityName = table, Attribute = column });
            }
            async Task LookupAsync(string schema, string referenced, string referencing, string lookup, bool hierarchical = false)
            {
                if (Has(referencing, lookup)) return;
                await admin.ExecuteAsync(new CreateOneToManyRequest
                {
                    OneToManyRelationship = new OneToManyRelationshipMetadata
                    {
                        SchemaName = schema, ReferencedEntity = referenced, ReferencingEntity = referencing, IsHierarchical = hierarchical,
                        CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                    },
                    Lookup = new LookupAttributeMetadata { LogicalName = lookup, SchemaName = lookup, DisplayName = Label(lookup) },
                });
            }

            await TableAsync(Secure, "F6c3 secure");
            await TableAsync(Order, "F6c3 order");
            await ColumnAsync(Secure, new MoneyAttributeMetadata { LogicalName = "new_budget", SchemaName = "new_Budget", DisplayName = Label("Budget"), PrecisionSource = 2 });
            await ColumnAsync(Secure, new StringAttributeMetadata { LogicalName = "new_code", SchemaName = "new_Code", MaxLength = 100, DisplayName = Label("Code") });
            await ColumnAsync(Secure, new StringAttributeMetadata
            {
                LogicalName = "new_secret", SchemaName = "new_Secret", MaxLength = 100, DisplayName = Label("Secret"), IsSecured = true,
            });
            await LookupAsync("new_account_new_f6c3secure", "account", Secure, "new_accountid");
            await LookupAsync("new_f6c3secure_tree", Secure, Secure, "new_treeparentid", hierarchical: true);
            await ColumnAsync(Order, new DecimalAttributeMetadata { LogicalName = "new_amount", SchemaName = "new_Amount", DisplayName = Label("Amount"), Precision = 2 });
            await ColumnAsync(Order, new MoneyAttributeMetadata { LogicalName = "new_price", SchemaName = "new_Price", DisplayName = Label("Price"), PrecisionSource = 2 });
            await ColumnAsync(Order, new PicklistAttributeMetadata
            {
                LogicalName = "new_status", SchemaName = "new_Status", DisplayName = Label("Status"),
                OptionSet = new OptionSetMetadata([.. new[] { 1, 2, 3 }.Select(v => new OptionMetadata(Label("Option " + I(v)), v))])
                {
                    IsGlobal = false, OptionSetType = OptionSetType.Picklist,
                },
            });
            await LookupAsync("new_f6c3order_parent", Secure, Order, "new_parentid");

            var store = (MetadataStore)kit.Store;
            async Task RollupAsync(AttributeMetadata column, string name, string xaml, bool secured = false)
            {
                if (Has(Secure, name)) return;
                column.LogicalName = name;
                column.SchemaName = name;
                column.DisplayName = Label(name);
                column.SourceType = RollupColumns.Rollup;
                column.IsSecured = secured;
                ComputedColumnRulesSdk.SetFormula(column, xaml);
                await store.AddAttributeAsync(Secure, column);
            }
            await RollupAsync(new IntegerAttributeMetadata(), Count, OrderXaml("xrmv_ordercount"));
            await RollupAsync(new DecimalAttributeMetadata { Precision = 2 }, Total, OrderXaml("xrmv_ordertotal"));
            await RollupAsync(new MoneyAttributeMetadata { PrecisionSource = 2 }, MoneyTotal,
                OrderXaml("xrmv_ordertotal").Replace("Attribute=\"new_amount\"", "Attribute=\"new_price\"", StringComparison.Ordinal));
            await RollupAsync(new MoneyAttributeMetadata { PrecisionSource = 2 }, Tree, Xaml("xrmv_treebudget")
                .Replace("account_parent_account", "new_f6c3secure_tree", StringComparison.Ordinal)
                .Replace("EntityName=\"account\"", $"EntityName=\"{Secure}\"", StringComparison.Ordinal)
                .Replace("xrmv_budget", "new_budget", StringComparison.Ordinal));
            await RollupAsync(new DecimalAttributeMetadata { Precision = 2 }, SecureTotal, OrderXaml("xrmv_ordertotal"), secured: true);
            await store.RollupJobNotifications;
            if (kit.Store.GetTable(Secure)!.IsDuplicateDetectionEnabled?.Value != true)
                await admin.ExecuteAsync(new UpdateEntityRequest
                {
                    Entity = new EntityMetadata { LogicalName = Secure, IsDuplicateDetectionEnabled = new BooleanManagedProperty(true) },
                });
        }
        finally
        {
            TablesLock.Release();
        }
    }

    /// <summary>The kit on the shared organization with <c>pb_pipe2log</c>, the probe's tables, <c>new_crgelastic</c> and <c>new_ed2cosmos</c> made.</summary>
    internal static async Task<CoreScenarioKit> StartAsync(XrmdFixture fx)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await kit.EnsurePipeAsync();
        await kit.EnsureElasticTableAsync();
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await ElasticMessageProbeTests.EnsureCosmosTableAsync(kit);
        await EnsureTablesAsync(kit);
        foreach (var message in Messages) kit.Name(SdkMessageCatalog.MessageId(message), "sdkmessage " + message);
        kit.Name(NonMember, "non-member object id");
        kit.Name(Template, "TemplateId of BulkDetectDuplicates");
        return kit;
    }

    internal static string Set(CoreScenarioKit kit, string table) => kit.Store.GetTable(table)!.EntitySetName!;

    // ==== the world of a test ======================================================================================================

    /// <summary>
    /// The fixed ids of one test, from <paramref name="first"/> to <paramref name="last"/> (a test that runs past the end of its range
    /// fails), each named by role when it is taken, with the rows, rules and principals the test's cleanup removes.
    /// </summary>
    internal sealed class World(CoreScenarioKit kit, int first, int last)
    {
        private int _next = first;
        private readonly int _first = first, _last = last;

        public List<Guid> Secures { get; } = [];
        public List<Guid> Orders { get; } = [];
        public List<Guid> Elastics { get; } = [];
        public List<Guid> Cosmoses { get; } = [];
        public List<Guid> Rules { get; } = [];
        public List<Guid> Users { get; } = [];
        public List<Guid> Roles { get; } = [];
        public string Partition { get; } = "f6c3-cosmos-" + I(first);

        public Guid Take(string role)
        {
            if (_next > _last)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Fixed id {_next} is past the end of the test's range ({_last})."));
            var id = Fixed(_next++);
            kit.Name(id, role);
            return id;
        }

        /// <summary>A rollup row with three orders (100 and 25.5 of status 2, 7 of status 1; prices 40, 2.5 and 1000), a budget of 20 and a child of budget 50.</summary>
        public async Task<Guid> RollupRowAsync(string role)
        {
            var parent = Take(role);
            var child = Take(role + ", child");
            Secures.AddRange([parent, child]);
            await kit.Admin.CreateAsync(new Entity(Secure, parent) { ["new_name"] = "f6c3 " + role, ["new_budget"] = new Money(20m) });
            await kit.Admin.CreateAsync(new Entity(Secure, child)
            {
                ["new_name"] = "f6c3 " + role + " child", ["new_budget"] = new Money(50m), ["new_treeparentid"] = new EntityReference(Secure, parent),
            });
            foreach (var (amount, status, price) in new[] { (100m, 2, 40m), (25.5m, 2, 2.5m), (7m, 1, 1000m) })
            {
                var order = Take(role + ", order " + amount.ToString(CultureInfo.InvariantCulture));
                Orders.Add(order);
                await kit.Admin.CreateAsync(new Entity(Order, order)
                {
                    ["new_name"] = "f6c3 order", ["new_parentid"] = new EntityReference(Secure, parent), ["new_amount"] = amount,
                    ["new_status"] = new OptionSetValue(status), ["new_price"] = new Money(price),
                });
            }
            return parent;
        }

        /// <summary>A row of <c>new_crgelastic</c>.</summary>
        public async Task<Guid> ElasticRowAsync(string role)
        {
            var id = Take(role);
            Elastics.Add(id);
            await kit.Admin.CreateAsync(new Entity(Elastic, id) { ["new_name"] = "f6c3 " + role });
            return id;
        }

        /// <summary>Three rows of <c>new_ed2cosmos</c> in the test's partition (<c>f6c3-c-1</c> to <c>-3</c>, <c>new_whole</c> 10, 20, 30, <c>new_text</c> "text k").</summary>
        public async Task CosmosRowsAsync()
        {
            for (var k = 1; k <= 3; k++)
            {
                var id = Take("cosmos row " + I(k));
                Cosmoses.Add(id);
                await kit.Admin.CreateAsync(new Entity(Cosmos, id)
                {
                    ["pb_name"] = "f6c3-c-" + I(k), [ElasticTables.PartitionId] = Partition, ["new_whole"] = 10 * k, ["new_text"] = "text " + I(k),
                    ["new_big"] = 9_000_000_000L + k, ["new_decimal"] = 12.5m + k, ["new_float"] = 0.5 + k, ["new_flag"] = k % 2 == 0,
                });
            }
        }

        /// <summary>A row of <c>new_f6c3secure</c> with the code <paramref name="code"/>, a secret and an account lookup.</summary>
        public async Task<Guid> DuplicateRowAsync(string role, string code, Guid? account = null)
        {
            var id = Take(role);
            Secures.Add(id);
            var row = new Entity(Secure, id) { ["new_name"] = "f6c3 " + role, ["new_code"] = code, ["new_secret"] = "f6c3 secret" };
            if (account is { } a) row["new_accountid"] = new EntityReference("account", a);
            await kit.Admin.CreateAsync(row);
            return id;
        }

        /// <summary>An unpublished rule of <c>new_f6c3secure</c> on <c>new_code</c> (exact match), with its condition.</summary>
        public async Task<Guid> RuleAsync(string role)
        {
            var rule = Take(role);
            var condition = Take(role + ", condition");
            Rules.Add(rule);
            await kit.Admin.CreateAsync(new Entity(DuplicateDetectionSchema.Rule, rule)
            {
                ["name"] = "f6c3 " + role, ["baseentityname"] = Secure, ["matchingentityname"] = Secure, ["excludeinactiverecords"] = false,
                ["iscasesensitive"] = false,
            });
            await kit.Admin.CreateAsync(new Entity(DuplicateDetectionSchema.Condition, condition)
            {
                ["regardingobjectid"] = new EntityReference(DuplicateDetectionSchema.Rule, rule), ["baseattributename"] = "new_code",
                ["matchingattributename"] = "new_code", ["operatorcode"] = new OptionSetValue((int)DuplicateDetectionSchema.DuplicateOperator.ExactMatch),
            });
            return rule;
        }

        /// <summary>A user with the object id <paramref name="oid"/> and a role of its own with <paramref name="privileges"/>.</summary>
        public async Task UserAsync(Guid user, Guid oid, Guid role, string name, params (string, DepthMask)[] privileges)
        {
            Users.Add(user);
            Roles.Add(role);
            await WebApiRelationProbeTests.UserAsync(kit, user, oid, name);
            await WebApiRelationProbeTests.RoleAsync(kit, role, name + " role", privileges);
            await TestSql.ExecAsync(kit.ConnectionString,
                "INSERT INTO data.systemuserroles (systemuserrolesid, systemuserid, roleid, createdon, modifiedon, statecode, statuscode) VALUES (NEWID(), @u, @r, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)",
                ("@u", user), ("@r", role));
            kit.Cache.Invalidate();
        }

        /// <summary>
        /// Removes every row, rule and principal whose id lies in the test's fixed-id range (what a run that was stopped may have left), by
        /// id, each kind in a step of its own; run before the test arranges anything.
        /// </summary>
        public async Task ForgetRangeAsync()
        {
            var all = Enumerable.Range(_first, _last - _first + 1).Select(Fixed).ToList();
            var rules = new List<Guid>();
            await StepsAsync(
                () => kit.ExecAsync($"DELETE FROM data.{Order} WHERE {OrderId} IN ({InList(all)})"),
                () => kit.ExecAsync($"UPDATE data.{Secure} SET new_treeparentid = NULL WHERE {SecureId} IN ({InList(all)})"),
                () => kit.ExecAsync($"DELETE FROM data.{Secure} WHERE {SecureId} IN ({InList(all)})"),
                () => kit.ExecAsync($"DELETE FROM data.{Elastic} WHERE {ElasticId} IN ({InList(all)})"),
                () => kit.ExecAsync($"DELETE FROM data.{Cosmos} WHERE {CosmosId} IN ({InList(all)})"),
                async () => rules.AddRange((await TestSql.RowsAsync(kit.ConnectionString,
                    $"SELECT duplicateruleid FROM data.duplicaterule WHERE duplicateruleid IN ({InList(all)})")).Select(r => (Guid)r[0]!)),
                () => ForgetRulesAsync(kit, rules),
                () => WebApiRelationProbeTests.ForgetPrincipalsAsync(kit, all, all, []));
        }

        /// <summary>Removes the world's rows, rules and principals by id, each in a step of its own.</summary>
        public Task ForgetAsync() => StepsAsync(
            () => kit.ExecAsync($"DELETE FROM data.{Order} WHERE {OrderId} IN ({InList(Orders)})"),
            () => kit.ExecAsync($"UPDATE data.{Secure} SET new_treeparentid = NULL WHERE {SecureId} IN ({InList(Secures)})"),
            () => kit.ExecAsync($"DELETE FROM data.{Secure} WHERE {SecureId} IN ({InList(Secures)})"),
            () => kit.ExecAsync($"DELETE FROM data.{Elastic} WHERE {ElasticId} IN ({InList(Elastics)})"),
            () => kit.ExecAsync($"DELETE FROM data.{Cosmos} WHERE {CosmosId} IN ({InList(Cosmoses)})"),
            () => ForgetRulesAsync(kit, Rules),
            () => WebApiRelationProbeTests.ForgetPrincipalsAsync(kit, Users, Roles, []));
    }

    /// <summary>Deletes each rule of <paramref name="rules"/> that exists (with its conditions and match codes), by id.</summary>
    private static Task ForgetRulesAsync(CoreScenarioKit kit, IEnumerable<Guid> rules) => StepsAsync([
        .. rules.ToList().Select<Guid, Func<Task>>(rule => async () =>
        {
            if (await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.duplicaterule WHERE duplicateruleid = @id", ("@id", rule)) > 0)
                await kit.Admin.DeleteAsync(DuplicateDetectionSchema.Rule, rule);
        }),
    ]);

    /// <summary>The members of a test: one with the privileges the six operations take (Global), one without them.</summary>
    internal sealed class Members(World world)
    {
        public Guid Member { get; } = world.Take("member");
        public Guid MemberOid { get; } = world.Take("member object id");
        public Guid MemberRole { get; } = world.Take("member role");
        public Guid Other { get; } = world.Take("member without the privileges");
        public Guid OtherOid { get; } = world.Take("member without the privileges object id");
        public Guid OtherRole { get; } = world.Take("member without the privileges role");

        /// <summary>The privileges of the member with the privileges.</summary>
        internal static readonly string[] Privileges =
        [
            .. new[] { Secure, Order, Elastic }.SelectMany(t => new[] { "Create", "Read", "Write", "Delete", "Append", "AppendTo" }.Select(p => "prv" + p + t)),
            "prvRead" + Cosmos, "prvReadDuplicateRule", "prvWriteDuplicateRule", "prvReadAccount", "prvReadAsyncOperation",
        ];

        public async Task ArrangeAsync()
        {
            await world.UserAsync(Member, MemberOid, MemberRole, "f6c3 member", [.. Privileges.Select(p => (p, DepthMask.Global))]);
            await world.UserAsync(Other, OtherOid, OtherRole, "f6c3 other", ("prvReadAccount", DepthMask.Basic));
        }

        public (string Who, Guid ObjectId, string Tag)[] Callers(XrmdFixture fx) =>
        [
            ("the administrator", fx.AdminObjectId, "administrator"),
            ("a member with the privileges", MemberOid, "member"),
            ("a member without the privileges", OtherOid, "member without the privileges"),
            ("the non-member", NonMember, "non-member"),
        ];
    }

    // ==== the Web API dump =========================================================================================================

    /// <summary>The headers a route or a batch sets, in the order they are written.</summary>
    private static readonly string[] AnswerHeaders = ["OData-Version", "Content-Type", "Location", "OData-EntityId", "Preference-Applied"];

    /// <summary>
    /// The Web API cases of one golden file: each request as sent (method, path, the headers that matter, the body) and the answer as
    /// received (status, the headers of <see cref="AnswerHeaders"/> when set, the body as text). A line break of a multipart body
    /// (<c>\r\n</c>) is written <c>\n</c>.
    /// </summary>
    internal sealed class Dump(XrmdFixture fx, HttpClient client)
    {
        public StringBuilder Text { get; } = new();

        public void Section(string name) => Text.Append("==== ").Append(name).Append(" ====\n");

        public void Line(string line) => Text.Append(line).Append('\n');

        /// <summary>One case; returns the status and the body.</summary>
        public async Task<(HttpStatusCode Status, string Body)> CaseAsync(string label, HttpMethod method, string path, string? body = null,
            string? contentType = null, Guid? objectId = null, string? caller = null, params (string Name, string Value)[] headers)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(objectId ?? fx.AdminObjectId, fx.BaseUrl));
            Text.Append("--- ").Append(label).Append('\n');
            if (caller is not null) Text.Append("> (as ").Append(caller).Append(")\n");
            Text.Append("> ").Append(method.Method).Append(' ').Append(path).Append('\n');
            foreach (var (name, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(name, value);
                Text.Append("> ").Append(name).Append(": ").Append(value).Append('\n');
            }
            if (body is not null)
            {
                request.Content = new StringContent(body, Encoding.UTF8);
                request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType ?? "application/json");
                Text.Append("> Content-Type: ").Append(contentType ?? "application/json").Append('\n');
                Text.Append("> ").Append(body.Replace("\r\n", "\n", StringComparison.Ordinal)).Append('\n');
            }
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            }
            catch (Exception ex)
            {
                Text.Append("< (no answer: ").Append(Unwrap(ex).GetType().Name).Append(")\n");
                return ((HttpStatusCode)0, "");
            }
            using (response)
            {
                Text.Append("< ").Append(I((int)response.StatusCode)).Append(' ').Append(response.StatusCode).Append('\n');
                foreach (var name in AnswerHeaders)
                    if (response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values))
                        Text.Append("< ").Append(name).Append(": ").Append(string.Join(", ", values)).Append('\n');
                string text;
                try
                {
                    text = await response.Content.ReadAsStringAsync();
                }
                catch (Exception ex)
                {
                    Text.Append("< (the body could not be read: ").Append(Unwrap(ex).GetType().Name).Append(")\n");
                    return (response.StatusCode, "");
                }
                if (text.Length > 0) Text.Append("< ").Append(text.Replace("\r\n", "\n", StringComparison.Ordinal)).Append('\n');
                return (response.StatusCode, text);
            }
        }
    }

    // ==== the paths ================================================================================================================

    private static string Q(string text) => Uri.EscapeDataString(text);

    /// <summary><c>CalculateRollupField(Target=@t,FieldName=@f)</c> with the two aliases.</summary>
    private static string RollupPath(string target, string field) =>
        $"{Api}{Rollup}(Target=@t,FieldName=@f)?@t={Q(target)}&@f={Q(field)}";

    /// <summary>The <c>TemplateId</c> of Learn's BulkDetectDuplicates example.</summary>
    internal static readonly Guid Template = new("07b94c1d-c85f-492f-b120-f0a743c540e6");

    private static string Reference(string set, Guid id) => $"{{'@odata.id':'{set}({id:D})'}}";

    /// <summary>The function call <c>ExecuteCosmosSqlQuery(…)</c>: each given parameter as an alias <c>@p1</c>… in order.</summary>
    private static string CosmosPath(params (string Name, string Value)[] parameters)
    {
        var names = new List<string>();
        var values = new List<string>();
        for (var i = 0; i < parameters.Length; i++)
        {
            names.Add($"{parameters[i].Name}=@p{I(i + 1)}");
            values.Add($"@p{I(i + 1)}={Q(parameters[i].Value)}");
        }
        return $"{Api}{CosmosQuery}({string.Join(",", names)})?{string.Join("&", values)}";
    }

    private static string RetrievePath(string entity, string matching, string? paging) =>
        paging is null
            ? $"{Api}{RetrieveDuplicates}(BusinessEntity=@b,MatchingEntityName=@m)?@b={Q(entity)}&@m={Q(matching)}"
            : $"{Api}{RetrieveDuplicates}(BusinessEntity=@b,MatchingEntityName=@m,PagingInfo=@p)?@b={Q(entity)}&@m={Q(matching)}&@p={Q(paging)}";

    private static string BusinessEntity(Guid? id, string? code = null)
    {
        var members = new List<string> { $"'@odata.type':'{Ns}.{Secure}'" };
        if (id is { } i) members.Add($"'{SecureId}':'{i:D}'");
        if (code is not null) members.Add($"'new_code':'{code}'");
        return "{" + string.Join(",", members) + "}";
    }

    private static string PublishPath(string segment) => $"{Api}{segment}/{Ns}.{Publish}";

    /// <summary>The body of BulkDetectDuplicates (Learn's) over <c>new_f6c3secure</c>, with <paramref name="change"/> applied.</summary>
    private static string BulkBody(Action<JsonObject>? change = null)
    {
        var body = new JsonObject
        {
            ["Query"] = new JsonObject { ["@odata.type"] = $"#{Ns}.QueryExpression", ["EntityName"] = Secure },
            ["JobName"] = "f6c3 bulk",
            ["SendEmailNotification"] = false,
            ["TemplateId"] = Template.ToString("D"),
            ["ToRecipients"] = new JsonArray(),
            ["CCRecipients"] = new JsonArray(),
            ["RecurrencePattern"] = "",
            ["RecurrenceStartTime"] = "2015-07-15T05:30:00Z",
        };
        change?.Invoke(body);
        return body.ToJsonString();
    }

    // ==== normalisation ============================================================================================================

    private static readonly Regex IsoDate = new(@"\b(\d{4})-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?Z");
    private static readonly Regex ETag = new(@"W/(\\u0022|\\""|"")\d+(\\u0022|\\""|"")");
    private static readonly Regex VersionNumber = new(@"""versionnumber"":\d+");
    private static readonly Regex DumpVersion = new(@"(versionnumber: Int64:)\d+");
    private static readonly Regex DumpRowVersion = new(@"(RowVersion: String:"")\d+");
    private static readonly Regex PayloadVersion = new(@"(""key"": ""versionnumber"",\s*""value"": )\d+");
    private static readonly Regex XmlVersion = new(@"(<(\w+:)?key>versionnumber</(\w+:)?key>\s*<(\w+:)?value[^>]*>)\d+");
    private static readonly Regex CustomObjectTypeCode = new(@"OTC=\d{5,}");
    private static readonly Regex SessionToken = new(@"(x-ms-session-token(: String:|"",\s*""value"": |</(\w+:)?key>\s*<(\w+:)?value[^>]*>)""?)0:\d+");

    /// <summary>
    /// The golden text: the base URL as <c>{base}</c>, a later ISO date <c>{date}</c>, an etag <c>W/"{etag}"</c>, a <c>versionnumber</c>
    /// <c>{version}</c>, a row version <c>{rowversion}</c>, an elastic session token <c>0:{version}</c> (the paging
    /// cookie of the elastic query is kept: it holds the fixed ids of an ordered page), a custom table's object type code <c>OTC={otc}</c>, ids by role (<see cref="GuardKit.Normalize"/>, dates before
    /// <see cref="CoreDump.FixedDateYear"/> kept).
    /// </summary>
    internal string Normalize(CoreScenarioKit kit, string text)
    {
        text = text.Replace(fx.BaseUrl.TrimEnd('/'), "{base}", StringComparison.Ordinal);
        text = IsoDate.Replace(text, m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) < CoreDump.FixedDateYear ? m.Value : "{date}");
        text = ETag.Replace(text, "W/$1{etag}$2");
        text = VersionNumber.Replace(text, "\"versionnumber\":\"{version}\"");
        text = DumpVersion.Replace(text, "$1{version}");
        text = DumpRowVersion.Replace(text, "$1{rowversion}");
        text = PayloadVersion.Replace(text, "$1\"{version}\"");
        text = XmlVersion.Replace(text, "$1{version}");
        text = SessionToken.Replace(text, "${1}0:{version}");
        text = CustomObjectTypeCode.Replace(text, "OTC={otc}");
        return GuardKit.Normalize(kit, text);
    }

    private void Timed(Stopwatch clock, string test) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{test}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));

    // ==== what a case reads behind it ==============================================================================================

    private static string Value(object? value) => value switch
    {
        null or DBNull => "null",
        string s => CoreDump.Quote(s),
        Guid g => g.ToString("D"),
        bool b => b ? "true" : "false",
        DateTime d => d.Year < CoreDump.FixedDateYear ? d.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) : "{date}",
        decimal m => (m / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    /// <summary>The columns of <c>new_f6c3secure</c> a case reads back.</summary>
    private static readonly string[] SecureColumns =
    [
        "new_name", "new_code", "new_budget", Count, Count + "_state", Count + "_date", Total, Total + "_state", Total + "_date", MoneyTotal,
        MoneyTotal + "_base", MoneyTotal + "_state", MoneyTotal + "_date", Tree, Tree + "_base", Tree + "_state", Tree + "_date", SecureTotal,
        SecureTotal + "_state", SecureTotal + "_date",
    ];

    /// <summary>The rows <paramref name="ids"/> of <c>new_f6c3secure</c> read back in SQL, by id.</summary>
    internal static async Task<string> StoredAsync(CoreScenarioKit kit, params Guid[] ids)
    {
        var text = new StringBuilder("  stored:\n");
        foreach (var id in ids)
        {
            var rows = await TestSql.RowsAsync(kit.ConnectionString,
                $"SELECT {string.Join(", ", SecureColumns)} FROM data.{Secure} WHERE {SecureId} = @id", ("@id", id));
            text.Append("    ").Append(id.ToString("D")).Append(':');
            if (rows.Count == 0) text.Append(" no row");
            else
                for (var i = 0; i < SecureColumns.Length; i++)
                    if (rows[0][i] is not (null or DBNull)) text.Append(' ').Append(SecureColumns[i]).Append('=').Append(Value(rows[0][i]));
            text.Append('\n');
        }
        return text.ToString();
    }

    /// <summary>The rule <paramref name="rule"/>: its state and status, and its match codes (the row ids, each code named by role in first-seen order).</summary>
    internal static async Task<string> RuleAsync(CoreScenarioKit kit, Guid rule)
    {
        var rows = await TestSql.RowsAsync(kit.ConnectionString, "SELECT statecode, statuscode FROM data.duplicaterule WHERE duplicateruleid = @id", ("@id", rule));
        var text = new StringBuilder("  rule ").Append(rule.ToString("D")).Append(": ");
        if (rows.Count == 0) return text.Append("no row\n").ToString();
        text.Append("statecode=").Append(Value(rows[0][0])).Append(", statuscode=").Append(Value(rows[0][1])).Append('\n');
        var table = DuplicateDetectionSchema.MatchCodeTableName(rule);
        if (await TestSql.CountAsync(kit.ConnectionString,
                "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = 'meta' AND table_name = @t", ("@t", table)) == 0)
            return text.Append("    match codes: no table\n").ToString();
        var codes = await TestSql.RowsAsync(kit.ConnectionString, $"SELECT objectid, matchcode FROM meta.{table} ORDER BY objectid");
        var named = new Dictionary<string, string>(StringComparer.Ordinal);
        text.Append("    match codes: ").Append(I(codes.Count)).Append('\n');
        foreach (var code in codes.OrderBy(c => c[0]!.ToString(), StringComparer.Ordinal))
        {
            var hex = code[1] is byte[] b ? Convert.ToHexString(b) : "null";
            if (!named.TryGetValue(hex, out var name)) named[hex] = name = hex == "null" ? "null" : "{code " + I(named.Count + 1) + "}";
            text.Append("      ").Append(Value(code[0])).Append(": ").Append(name).Append('\n');
        }
        return text.ToString();
    }

    /// <summary>The job id an answer names (<c>asyncoperationid</c> or <c>JobId</c>), named <paramref name="role"/>.</summary>
    private static Guid NameJob(CoreScenarioKit kit, string body, string role)
    {
        try
        {
            if (JsonNode.Parse(body) is JsonObject json && (json["asyncoperationid"] ?? json["JobId"]) is JsonValue v && v.TryGetValue<string>(out var text)
                && Guid.TryParse(text, out var job))
            {
                kit.Name(job, role);
                return job;
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }
        return Guid.Empty;
    }

    /// <summary>A webhook step at 40 on <paramref name="message"/> of <paramref name="table"/> (no table when null).</summary>
    private static Task<Guid> WebhookAsync(CoreScenarioKit kit, Guid endpoint, string message, string? table, int rank) =>
        table is null ? WebApiActionProbeTests.WebhookStepAsync(kit, endpoint, message, rank) : WebApiBulkProbeTests.WebhookStepAsync(kit, endpoint, message, table, rank);

    // ==== Contexts_are_todays ======================================================================================================

    /// <summary>
    /// <c>contexts.txt</c>: <c>ContextDumpPlugin</c> at stages 10, 20 and 40 (rank 1), a webhook step at 40 (rank 3) and an asynchronous
    /// <c>ContextDumpPlugin</c> step at 40 (rank 5) on each of the six messages (no table), then a dump step (rank 2) and a webhook step
    /// (rank 4) of each with its primary table, and a dump step at 40 on Update of <c>new_f6c3secure</c> (section <c>registrations</c>:
    /// each registration's outcome). Then each route as the administrator: per case the requests and answers, the dumps in sequence
    /// order, each webhook body, the queued jobs, then the rows (and the rule) read back.
    /// </summary>
    [Fact]
    public async Task Contexts_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 100, 299);
        var endpoint = world.Take("endpoint");
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        await StepsAsync(world.ForgetRangeAsync, () => ForgetEndpointAsync(kit, endpoint));
        var dumpsAtStart = await DumpIdsAsync(kit);
        var jobsAtStart = await JobIdsAsync(kit);
        try
        {
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, DumpType);
            types.Add(dumpType);
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, endpoint)
            {
                ["name"] = "f6c3 contexts hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6c3-k3y",
            });
            dump.Section("registrations");
            async Task RegisterAsync(string label, Func<Task<Guid>> register)
            {
                dump.Text.Append(label).Append(": ");
                try
                {
                    steps.Add(await register());
                    dump.Text.Append("registered\n");
                }
                catch (Exception ex)
                {
                    dump.Text.Append(FaultText(Unwrap(ex))).Append('\n');
                }
            }
            foreach (var message in Messages)
            {
                foreach (var stage in new[] { 10, 20, 40 })
                    await RegisterAsync($"ContextDumpPlugin at {I(stage)} on {message}",
                        () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, stage, rank: 1, config: TestEntities.PipeLog2));
                await RegisterAsync($"webhook at 40 on {message}", () => WebhookAsync(kit, endpoint, message, null, 3));
                await RegisterAsync($"asynchronous ContextDumpPlugin at 40 on {message}",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, 40, mode: 1, rank: 5, config: TestEntities.PipeLog2));
            }
            foreach (var (message, table) in new[]
                     {
                         (Rollup, Secure), (CosmosQuery, Cosmos), (Publish, DuplicateDetectionSchema.Rule), (Unpublish, DuplicateDetectionSchema.Rule),
                         (RetrieveDuplicates, Secure), (Bulk, Secure),
                     })
            {
                kit.Name(SdkMessageCatalog.FilterId(message, table), $"sdkmessagefilter {message} of {table}");
                await RegisterAsync($"ContextDumpPlugin at 40 on {message} of {table}",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, table, 40, rank: 2, config: TestEntities.PipeLog2));
                await RegisterAsync($"webhook at 40 on {message} of {table}", () => WebhookAsync(kit, endpoint, message, table, 4));
            }
            await RegisterAsync($"ContextDumpPlugin at 40 on Update of {Secure}",
                () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, "Update", Secure, 40, rank: 6, config: TestEntities.PipeLog2));
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();

            async Task CaseAsync(string label, Guid[] read, Guid? rule, Func<Task> act, Func<Task>? after = null)
            {
                var arranged = await DumpIdsAsync(kit);
                var jobsBefore = await JobIdsAsync(kit);
                while (receiver.Requests.TryDequeue(out _)) { }
                dump.Text.Append("=== ").Append(label).Append('\n');
                await act();
                dump.Text.Append(await DumpsAsync(kit, arranged));
                var bodies = receiver.Requests.ToList();
                dump.Text.Append("  webhook bodies: ").Append(I(bodies.Count)).Append('\n');
                foreach (var received in bodies) dump.Text.Append(Indent(Payload(received.Text, sortKeyValues: false), 4));
                receiver.Errors.Should().BeEmpty();
                dump.Text.Append(await WebApiFileProbeTests.JobsAsync(kit, jobsBefore));
                if (read.Length > 0) dump.Text.Append(await StoredAsync(kit, read));
                if (rule is { } r) dump.Text.Append(await RuleAsync(kit, r));
                if (after is not null) await after();
                await StepsAsync(() => ForgetDumpsAsync(kit, arranged), () => ForgetJobsAsync(kit, jobsBefore));
            }
            Task<(HttpStatusCode, string)> Get(string label, string path) => dump.CaseAsync(label, HttpMethod.Get, path);
            Task<(HttpStatusCode, string)> Post(string label, string path, string? body) => dump.CaseAsync(label, HttpMethod.Post, path, body);

            // ---- CalculateRollupField
            dump.Section("rollup");
            var row = await world.RollupRowAsync("rollup row");
            var elastic = await world.ElasticRowAsync("elastic row");
            var secureSet = Set(kit, Secure);
            foreach (var (kind, field) in new[] { ("a count", Count), ("a sum of a decimal", Total), ("a Currency sum", MoneyTotal), ("a hierarchical Currency sum", Tree) })
                await CaseAsync($"{kind} ({field})", [row], null, () => Get(Rollup, RollupPath(Reference(secureSet, row), $"'{field}'")));
            await CaseAsync("a row of new_crgelastic", [], null, () => Get(Rollup, RollupPath(Reference(Set(kit, Elastic), elastic), "'new_name'")));

            // ---- ExecuteCosmosSqlQuery
            dump.Section("elastic query");
            await world.CosmosRowsAsync();
            const string Ordered = "SELECT c.props.pb_name AS n, c.props.new_whole AS w FROM c ORDER BY c.props.new_whole";
            var every = """{"Keys":["@s","@i","@l","@d","@m","@b"],"Values":[{"Type":"System.String","Value":"text 1"},{"Type":"System.Int32","Value":"10"},"""
                + """{"Type":"System.Int64","Value":"9000000001"},{"Type":"System.Double","Value":"1.5"},{"Type":"System.Decimal","Value":"13.5"},"""
                + """{"Type":"System.Boolean","Value":"false"}]}""";
            const string ByEvery = "SELECT c.props.pb_name AS n FROM c WHERE c.props.new_text = @s AND c.props.new_whole = @i AND c.props.new_big = @l "
                + "AND c.props.new_float = @d AND c.props.new_decimal = @m AND c.props.new_flag = @b";
            await CaseAsync("every parameter (QueryParameters of each accepted type, PageSize, PartitionId), PagingCookie null", [], null,
                () => Get(CosmosQuery, $"{Api}{CosmosQuery}(QueryText=@q,EntityLogicalName=@e,QueryParameters=@p,PageSize=@n,PartitionId=@r,PagingCookie=null)"
                    + $"?@q={Q("'" + ByEvery + "'")}&@e={Q("'" + Cosmos + "'")}&@p={Q(every)}&@n=5&@r={Q(world.Partition)}"));
            await CaseAsync("an alias quoted and an alias unquoted", [], null,
                () => Get(CosmosQuery, $"{Api}{CosmosQuery}(QueryText=@q,EntityLogicalName=@e,PartitionId=@r)?@q={Q("'" + Ordered + "'")}&@e={Cosmos}&@r={Q(world.Partition)}"));
            await CaseAsync("only the two required parameters, inline", [], null,
                () => Get(CosmosQuery, $"{Api}{CosmosQuery}(QueryText={Q("'SELECT c.props.pb_name AS n FROM c WHERE c.props.pb_name = ''f6c3-c-2'''")},EntityLogicalName='{Cosmos}')"));
            var cookie = "";
            await CaseAsync("the first page (PageSize 2)", [], null, async () =>
            {
                var (_, body) = await Get(CosmosQuery, CosmosPath(("QueryText", "'" + Ordered + "'"), ("EntityLogicalName", $"'{Cosmos}'"), ("PageSize", "2"),
                    ("PartitionId", $"'{world.Partition}'")));
                cookie = JsonNode.Parse(body)?["PagingCookie"]?.GetValue<string>() ?? "";
            });
            await CaseAsync("the second page (its cookie)", [], null, () => Get(CosmosQuery, CosmosPath(("QueryText", "'" + Ordered + "'"),
                ("EntityLogicalName", $"'{Cosmos}'"), ("PageSize", "2"), ("PartitionId", $"'{world.Partition}'"), ("PagingCookie", $"'{cookie}'"))));

            // ---- the duplicate detection operations
            dump.Section("duplicate detection");
            var duplicates = await kit.DuplicatesAsync();
            await duplicates.SetOrganizationAsync(true, false);
            var code = "f6c3 contexts code";
            var first = await world.DuplicateRowAsync("duplicate row 1", code);
            await world.DuplicateRowAsync("duplicate row 2", code);
            var rule = await world.RuleAsync("rule");
            var publishJob = Guid.Empty;
            await CaseAsync("PublishDuplicateRule", [], rule, async () =>
            {
                var (_, body) = await Post(Publish, PublishPath($"duplicaterules({rule:D})"), null);
                publishJob = NameJob(kit, body, "publish job");
            }, async () =>
            {
                await duplicates.RunJobAsync(publishJob);
                dump.Text.Append("  after the publish job ran:\n").Append(await RuleAsync(kit, rule));
            });
            await CaseAsync("RetrieveDuplicates with PagingInfo, a BusinessEntity with its key", [], null,
                () => Get(RetrieveDuplicates, RetrievePath(BusinessEntity(first), $"'{Secure}'", "{'PageNumber':1,'Count':50}")));
            await CaseAsync("RetrieveDuplicates without PagingInfo, a BusinessEntity without its key", [], null,
                () => Get(RetrieveDuplicates, RetrievePath(BusinessEntity(null, code), $"'{Secure}'", null)));
            await CaseAsync("BulkDetectDuplicates with a QueryExpression, recipients as ids", [], null, async () =>
            {
                var (_, body) = await Post(Bulk, Api + Bulk, BulkBody(b => b["ToRecipients"] = new JsonArray(kit.Caller.UserId.ToString("D"))));
                NameJob(kit, body, "bulk job 1");
            });
            await CaseAsync("BulkDetectDuplicates with a FetchExpression, recipients as activityparty objects", [], null, async () =>
            {
                var (_, body) = await Post(Bulk, Api + Bulk, BulkBody(b =>
                {
                    b["Query"] = new JsonObject { ["@odata.type"] = $"#{Ns}.FetchExpression", ["Query"] = $"<fetch><entity name='{Secure}' /></fetch>" };
                    b["ToRecipients"] = new JsonArray(new JsonObject
                    {
                        ["@odata.type"] = $"{Ns}.activityparty", ["partyid_systemuser@odata.bind"] = $"systemusers({kit.Caller.UserId:D})",
                    });
                }));
                NameJob(kit, body, "bulk job 2");
            });
            await CaseAsync("UnpublishDuplicateRule", [], rule, () => Post(Unpublish, Api + Unpublish, $$"""{"DuplicateRuleId":"{{rule:D}}"}"""));
        }
        finally
        {
            options.WebhookAllowAnyPort = allowAnyPort;
            await StepsAsync(
                () => ForgetRegistrationsAsync(kit, steps, types),
                () => ForgetEndpointAsync(kit, endpoint),
                world.ForgetAsync,
                () => ForgetDumpsAsync(kit, dumpsAtStart),
                () => ForgetJobsAsync(kit, jobsAtStart));
        }
        CoreDump.AssertGolden("contexts.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Contexts_are_todays));
    }

    // ==== Steps_are_todays =========================================================================================================

    /// <summary>
    /// <c>steps.txt</c>: a <c>BridgeProbePlugin</c> step at 20 that replaces an input (<c>FieldName</c> of CalculateRollupField;
    /// <c>QueryText</c>, <c>PageSize</c> and <c>EntityLogicalName</c> of ExecuteCosmosSqlQuery; <c>PagingInfo</c> and
    /// <c>MatchingEntityName</c> of RetrieveDuplicates, <c>JobName</c> of BulkDetectDuplicates, <c>DuplicateRuleId</c> of
    /// PublishDuplicateRule) or at 40 that replaces an output (<c>Entity</c> of CalculateRollupField with each kind of column value, of
    /// another table, a string and null; <c>Result</c> of ExecuteCosmosSqlQuery as an <c>expando</c> with a cookie and rows of every JSON
    /// kind, as text that is not JSON, a string and null; <c>JobId</c> of PublishDuplicateRule and BulkDetectDuplicates,
    /// <c>DuplicateCollection</c> of RetrieveDuplicates); per case the step's registration (or its fault), the requests and answers, the
    /// queued jobs and the rows read back.
    /// </summary>
    [Fact]
    public async Task Steps_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 300, 498);
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        await world.ForgetRangeAsync();
        var jobsAtStart = await JobIdsAsync(kit);
        try
        {
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var bridgeType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, BridgeType);
            types.Add(bridgeType);
            var secureSet = Set(kit, Secure);

            async Task CaseAsync(string message, int stage, string config, Func<Task<Guid[]>> arrange, Func<Guid[], Task> act)
            {
                var read = await arrange();
                config = config.Replace("{row}", read.Length > 0 ? read[0].ToString("D") : "", StringComparison.Ordinal);
                dump.Text.Append("step at ").Append(I(stage)).Append(" on ").Append(message).Append(": BridgeProbePlugin ").Append(config).Append(" -> ");
                Guid? step = null;
                try
                {
                    step = await PluginTestHelper.RegisterStepAsync(kit.Admin, bridgeType, message, null, stage, config: config);
                    steps.Add(step.Value);
                    dump.Text.Append("registered\n");
                }
                catch (Exception ex)
                {
                    dump.Text.Append(FaultText(Unwrap(ex))).Append('\n');
                }
                kit.Services.GetRequiredService<StepRegistry>().Invalidate();
                var jobsBefore = await JobIdsAsync(kit);
                try
                {
                    await act(read);
                    dump.Text.Append(await WebApiFileProbeTests.JobsAsync(kit, jobsBefore));
                    if (read.Length > 0) dump.Text.Append(await StoredAsync(kit, read));
                }
                finally
                {
                    await StepsAsync(
                        () => step is { } id ? ForgetRegistrationsAsync(kit, [id], []) : Task.CompletedTask,
                        () => ForgetJobsAsync(kit, jobsBefore));
                    kit.Services.GetRequiredService<StepRegistry>().Invalidate();
                }
            }
            Task<(HttpStatusCode, string)> Get(string label, string path) => dump.CaseAsync(label, HttpMethod.Get, path);
            Task<(HttpStatusCode, string)> Post(string label, string path, string? body) => dump.CaseAsync(label, HttpMethod.Post, path, body);
            var rows = 0;
            async Task<Guid[]> RollupRow() => [await world.RollupRowAsync("rollup row " + I(++rows))];
            Task RollupOf(Guid[] read, string field) => Get(Rollup, RollupPath(Reference(secureSet, read[0]), $"'{field}'"));
            static Task<Guid[]> Nothing() => Task.FromResult<Guid[]>([]);
            await world.CosmosRowsAsync();
            const string Ordered = "SELECT c.props.pb_name AS n, c.props.new_whole AS w FROM c ORDER BY c.props.new_whole";
            string OrderedPath(params (string, string)[] more) => CosmosPath([("QueryText", "'" + Ordered + "'"), ("EntityLogicalName", $"'{Cosmos}'"),
                ("PartitionId", $"'{world.Partition}'"), .. more]);

            dump.Section("inputs at 20");
            await CaseAsync(Rollup, 20, "input|FieldName=string:" + Total, RollupRow, read => RollupOf(read, Count));
            await CaseAsync(Rollup, 20, "input|FieldName=string:new_name", RollupRow, read => RollupOf(read, Count));
            await CaseAsync(CosmosQuery, 20, "input|QueryText=string:SELECT c.props.pb_name AS n FROM c WHERE c.props.pb_name = 'f6c3-c-3'", Nothing,
                _ => Get(CosmosQuery, OrderedPath()));
            await CaseAsync(CosmosQuery, 20, "input|PageSize=long:1", Nothing, _ => Get(CosmosQuery, OrderedPath(("PageSize", "2"))));
            await CaseAsync(CosmosQuery, 20, "input|EntityLogicalName=string:" + Secure, Nothing, _ => Get(CosmosQuery, OrderedPath()));

            var duplicates = await kit.DuplicatesAsync();
            await duplicates.SetOrganizationAsync(true, false);
            const string Code = "f6c3 steps code";
            var first = await world.DuplicateRowAsync("duplicate row 1", Code);
            await world.DuplicateRowAsync("duplicate row 2", Code);
            var rule = await world.RuleAsync("published rule");
            await duplicates.PublishAndRunAsync(rule);
            var other = await world.RuleAsync("unpublished rule");
            string Retrieve() => RetrievePath(BusinessEntity(first), $"'{Secure}'", "{'PageNumber':1,'Count':50}");
            await CaseAsync(RetrieveDuplicates, 20, "put|PagingInfo", Nothing, _ => Get(RetrieveDuplicates, Retrieve()));
            await CaseAsync(RetrieveDuplicates, 20, "input|MatchingEntityName=string:account", Nothing, _ => Get(RetrieveDuplicates, Retrieve()));
            await CaseAsync(Bulk, 20, "input|JobName=string:f6c3 replaced", Nothing, async _ =>
            {
                var (_, body) = await Post(Bulk, Api + Bulk, BulkBody());
                NameJob(kit, body, "bulk job, input step");
            });
            await CaseAsync(Publish, 20, $"input|DuplicateRuleId=guid:{rule:D}", Nothing, async _ =>
            {
                var (_, body) = await Post(Publish, PublishPath($"duplicaterules({other:D})"), null);
                NameJob(kit, body, "publish job, input step");
            });

            dump.Section("outputs at 40");
            kit.Name(Fixed(499), "job id of an output step");
            foreach (var kinds in new[]
                     {
                         "lookup,choices,aliased", "references,records,entity,entities", "referencearray,optionarray,moneyarray,objectarray",
                         "money,option,text,number",
                     })
                await CaseAsync(Rollup, 40, $"output|Entity=record:{Secure},{{row}},{kinds}", RollupRow, read => RollupOf(read, Count));
            await CaseAsync(Rollup, 40, "output|Entity=record:account,{row},text", RollupRow, read => RollupOf(read, Count));
            await CaseAsync(Rollup, 40, "output|Entity=record:new_f6c3nosuch,{row},text", RollupRow, read => RollupOf(read, Count));
            await CaseAsync(Rollup, 40, "output|Entity=string:not a record", RollupRow, read => RollupOf(read, Count));
            await CaseAsync(Rollup, 40, "output|Entity=null:", RollupRow, read => RollupOf(read, Count));
            await CaseAsync(CosmosQuery, 40, """output|Result=expando:true;f6c3-cookie;[{"n":"f6c3 replaced","@odata.type":"#f6c3"},5,"f6c3",null,[1]]""", Nothing,
                _ => Get(CosmosQuery, OrderedPath()));
            await CaseAsync(CosmosQuery, 40, "output|Result=expando:false;-;not json", Nothing, _ => Get(CosmosQuery, OrderedPath()));
            await CaseAsync(CosmosQuery, 40, "output|Result=string:not a record", Nothing, _ => Get(CosmosQuery, OrderedPath()));
            await CaseAsync(CosmosQuery, 40, "output|Result=null:", Nothing, _ => Get(CosmosQuery, OrderedPath()));
            await CaseAsync(RetrieveDuplicates, 40, "output|DuplicateCollection=string:not a collection", Nothing, _ => Get(RetrieveDuplicates, Retrieve()));
            await CaseAsync(Bulk, 40, $"output|JobId=guid:{Fixed(499):D}", Nothing, async _ =>
            {
                var (_, body) = await Post(Bulk, Api + Bulk, BulkBody());
                NameJob(kit, body, "bulk job, output step");
            });
            await CaseAsync(Publish, 40, $"output|JobId=guid:{Fixed(499):D}", Nothing, async _ =>
            {
                var (_, body) = await Post(Publish, PublishPath($"duplicaterules({rule:D})"), null);
                NameJob(kit, body, "publish job, output step");
            });
        }
        finally
        {
            await StepsAsync(
                () => ForgetRegistrationsAsync(kit, steps, types),
                world.ForgetAsync,
                () => ForgetJobsAsync(kit, jobsAtStart));
        }
        CoreDump.AssertGolden("steps.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Steps_are_todays));
    }

    // ==== Faults_are_todays ========================================================================================================

    /// <summary>
    /// <c>faults.txt</c>. Section <c>http</c>: for each route the valid request and the requests that differ from it by one input, as the
    /// administrator, a member with the privileges, a member without them and the non-member (the rows and rules arranged again for each
    /// caller; after each caller the queued jobs, the rows and the rules read back). Section <c>batch</c>: each route in a <c>$batch</c>
    /// change set alone, each POST route followed by a POST that fails in the same change set, and each route as a batch request outside a
    /// change set. Section <c>organization service</c>: the six messages through the SDK member under the migration lock and in an open
    /// change set (with CalculateRollupField of a <c>new_crgelastic</c> row), each outcome on one line, then the rows and rules read back.
    /// </summary>
    [Fact]
    public async Task Faults_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 500, 999);
        var members = new Members(world);
        var missing = world.Take("missing row");
        var run = world.Take("migration run");
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        await world.ForgetRangeAsync();
        var jobsAtStart = await JobIdsAsync(kit);
        try
        {
            await members.ArrangeAsync();
            var secureSet = Set(kit, Secure);
            var elasticSet = Set(kit, Elastic);
            await world.CosmosRowsAsync();
            var duplicates = await kit.DuplicatesAsync();
            await duplicates.SetOrganizationAsync(true, false);
            const string Code = "f6c3 faults code";
            var first = await world.DuplicateRowAsync("duplicate row 1", Code);
            await world.DuplicateRowAsync("duplicate row 2", Code);
            var shared = await world.RuleAsync("published rule");
            await duplicates.PublishAndRunAsync(shared);
            var jobs = 0;

            const string Ordered = "SELECT c.props.pb_name AS n, c.props.new_whole AS w FROM c ORDER BY c.props.new_whole";
            const string ByA = "SELECT c.props.pb_name AS n FROM c WHERE c.props.new_text = @a";
            static string Quoted(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";
            string Partition() => Quoted(world.Partition);
            string CosmosOf(params (string, string)[] parameters) => CosmosPath(parameters);
            (string, string) Query(string text) => ("QueryText", Quoted(text));
            (string, string) Table(string name = Cosmos) => ("EntityLogicalName", Quoted(name));
            (string, string) InPartition() => ("PartitionId", Partition());
            (string, string) Parameters(string json) => ("QueryParameters", json);
            const string OneString = """{"Keys":["@a"],"Values":[{"Type":"System.String","Value":"text 1"}]}""";
            string RetrieveOf(string? entity, string? matching, string? paging, string? extra = null)
            {
                var names = new List<string>();
                var values = new List<string>();
                void Add(string name, string alias, string? value)
                {
                    if (value is null) return;
                    names.Add($"{name}=@{alias}");
                    values.Add($"@{alias}={Q(value)}");
                }
                Add("BusinessEntity", "b", entity);
                Add("MatchingEntityName", "m", matching);
                Add("PagingInfo", "p", paging);
                if (extra is not null) Add(extra, "x", "1");
                return $"{Api}{RetrieveDuplicates}({string.Join(",", names)})?{string.Join("&", values)}";
            }
            const string Paging = "{'PageNumber':1,'Count':50}";

            dump.Section("http");
            foreach (var (who, objectId, tag) in members.Callers(fx))
            {
                var row = await world.RollupRowAsync("rollup row, " + tag);
                var elastic = await world.ElasticRowAsync("elastic row, " + tag);
                var unpublished = await world.RuleAsync("unpublished rule, " + tag);
                var published = await world.RuleAsync("rule to unpublish, " + tag);
                var republished = await world.RuleAsync("rule to publish again, " + tag);
                await duplicates.PublishAndRunAsync(published);
                await duplicates.PublishAndRunAsync(republished);
                var jobsBefore = await JobIdsAsync(kit);
                dump.Text.Append("=== as ").Append(who).Append(" ===\n");
                Task<(HttpStatusCode, string)> Get(string label, string path) => dump.CaseAsync(label, HttpMethod.Get, path, null, null, objectId, who);
                async Task<(HttpStatusCode, string)> Post(string label, string path, string? body, string contentType = "application/json")
                {
                    var answer = await dump.CaseAsync(label, HttpMethod.Post, path, body, contentType, objectId, who);
                    NameJob(kit, answer.Body, "job " + I(++jobs));
                    return answer;
                }
                var target = Reference(secureSet, row);

                // ---- CalculateRollupField
                await Get("CalculateRollupField", RollupPath(target, $"'{Count}'"));
                await Get("CalculateRollupField, inline", $"{Api}{Rollup}(Target={Q(target)},FieldName='{Count}')");
                await Get("CalculateRollupField, an unknown parameter", $"{Api}{Rollup}(Target=@t,FieldName=@f,Extra=@x)?@t={Q(target)}&@f={Q($"'{Count}'")}&@x=1");
                await Get("CalculateRollupField, a parameter given twice", $"{Api}{Rollup}(Target=@t,FieldName=@f,FieldName=@f)?@t={Q(target)}&@f={Q($"'{Count}'")}");
                await Get("CalculateRollupField, no FieldName", $"{Api}{Rollup}(Target=@t)?@t={Q(target)}");
                await Get("CalculateRollupField, no Target", $"{Api}{Rollup}(FieldName=@f)?@f={Q($"'{Count}'")}");
                await Get("CalculateRollupField, an alias without a value", $"{Api}{Rollup}(Target=@t,FieldName=@f)?@t={Q(target)}");
                await Get("CalculateRollupField, a Target that is not a record reference", RollupPath("'f6c3'", $"'{Count}'"));
                await Get("CalculateRollupField, a Target of an unknown entity set", RollupPath(Reference("new_f6c3nosuches", row), $"'{Count}'"));
                await Get("CalculateRollupField, a Target with a malformed key", RollupPath($"{{'@odata.id':'{secureSet}(f6c3)'}}", $"'{Count}'"));
                await Get("CalculateRollupField, a Target that does not exist", RollupPath(Reference(secureSet, missing), $"'{Count}'"));
                await Get("CalculateRollupField, a FieldName without quotes", RollupPath(target, Count));
                await Get("CalculateRollupField, a Target in double quotes", RollupPath($"{{\"@odata.id\":\"{secureSet}({row:D})\"}}", $"'{Count}'"));
                await Get("CalculateRollupField, a Target as a full URL",
                    RollupPath($"{{'@odata.id':'{fx.BaseUrl.TrimEnd('/')}{Api}{secureSet}({row:D})'}}", $"'{Count}'"));
                await Get("CalculateRollupField, an unknown column", RollupPath(target, "'new_f6c3nosuch'"));
                await Get("CalculateRollupField, a column that is not a rollup column", RollupPath(target, "'new_name'"));
                await Get("CalculateRollupField, a secured rollup column", RollupPath(target, $"'{SecureTotal}'"));
                await Get("CalculateRollupField, a Target of new_crgelastic", RollupPath(Reference(elasticSet, elastic), $"'{Count}'"));
                await dump.CaseAsync("CalculateRollupField, POST", HttpMethod.Post, RollupPath(target, $"'{Count}'"), "{}", null, objectId, who);

                // ---- ExecuteCosmosSqlQuery
                await Get("ExecuteCosmosSqlQuery", CosmosOf(Query(Ordered), Table(), InPartition()));
                await Get("ExecuteCosmosSqlQuery, an unknown parameter", CosmosOf(Query(Ordered), Table(), InPartition(), ("Extra", "'x'")));
                await Get("ExecuteCosmosSqlQuery, a parameter given twice", CosmosOf(Query(Ordered), Table(), InPartition(), InPartition()));
                await Get("ExecuteCosmosSqlQuery, no QueryText", CosmosOf(Table(), InPartition()));
                await Get("ExecuteCosmosSqlQuery, no EntityLogicalName", CosmosOf(Query(Ordered), InPartition()));
                await Get("ExecuteCosmosSqlQuery, an alias given twice in the query string",
                    $"{Api}{CosmosQuery}(QueryText=@q,EntityLogicalName=@e)?@q={Q(Quoted(Ordered))}&@e={Q(Quoted(Cosmos))}&@e={Q(Quoted(Cosmos))}");
                await Get("ExecuteCosmosSqlQuery, an alias without a value", $"{Api}{CosmosQuery}(QueryText=@q,EntityLogicalName=@e)?@q={Q(Quoted(Ordered))}");
                await Get("ExecuteCosmosSqlQuery, an inline string without quotes", $"{Api}{CosmosQuery}(QueryText={Q(Quoted(Ordered))},EntityLogicalName={Cosmos})");
                await Get("ExecuteCosmosSqlQuery, an inline string with an unescaped quote",
                    $"{Api}{CosmosQuery}(QueryText={Q("'SELECT c.props.pb_name AS n FROM c WHERE c.props.pb_name = 'f6c3-c-1''")},EntityLogicalName='{Cosmos}')");
                await Get("ExecuteCosmosSqlQuery, an alias with an unescaped quote", $"{Api}{CosmosQuery}(QueryText=@q,EntityLogicalName=@e,PartitionId=@r)"
                    + $"?@q={Q("'SELECT c.props.pb_name AS n FROM c WHERE c.props.pb_name = 'f6c3-c-1''")}&@e={Q(Quoted(Cosmos))}&@r={Q(Partition())}");
                await Get("ExecuteCosmosSqlQuery, PartitionId null", CosmosOf(Query(Ordered), Table(), ("PartitionId", "null")));
                await Get("ExecuteCosmosSqlQuery, PageSize not a number", CosmosOf(Query(Ordered), Table(), InPartition(), ("PageSize", "x")));
                await Get("ExecuteCosmosSqlQuery, PageSize 0", CosmosOf(Query(Ordered), Table(), InPartition(), ("PageSize", "0")));
                await Get("ExecuteCosmosSqlQuery, PageSize -1", CosmosOf(Query(Ordered), Table(), InPartition(), ("PageSize", "-1")));
                await Get("ExecuteCosmosSqlQuery, PageSize 100000", CosmosOf(Query(Ordered), Table(), InPartition(), ("PageSize", "100000")));
                await Get("ExecuteCosmosSqlQuery, PageSize past Int64", CosmosOf(Query(Ordered), Table(), InPartition(), ("PageSize", "9223372036854775808")));
                await Get("ExecuteCosmosSqlQuery, a PagingCookie that is not a cookie", CosmosOf(Query(Ordered), Table(), InPartition(), ("PagingCookie", "'f6c3'")));
                await Get("ExecuteCosmosSqlQuery, QueryText that does not parse", CosmosOf(Query("SELECT FROM"), Table(), InPartition()));
                await Get("ExecuteCosmosSqlQuery, an empty QueryText", CosmosOf(Query(""), Table(), InPartition()));
                await Get("ExecuteCosmosSqlQuery, an unknown table", CosmosOf(Query(Ordered), Table("new_f6c3nosuch"), InPartition()));
                await Get("ExecuteCosmosSqlQuery, a table that is not elastic", CosmosOf(Query(Ordered), Table(Secure), InPartition()));
                await Get("ExecuteCosmosSqlQuery, QueryParameters", CosmosOf(Query(ByA), Table(), InPartition(), Parameters(OneString)));
                await Get("ExecuteCosmosSqlQuery, QueryParameters not JSON", CosmosOf(Query(ByA), Table(), InPartition(), Parameters("{x")));
                await Get("ExecuteCosmosSqlQuery, QueryParameters without Values", CosmosOf(Query(ByA), Table(), InPartition(), Parameters("""{"Keys":["@a"]}""")));
                await Get("ExecuteCosmosSqlQuery, QueryParameters with more Keys than Values", CosmosOf(Query(ByA), Table(), InPartition(),
                    Parameters("""{"Keys":["@a","@b"],"Values":[{"Type":"System.String","Value":"text 1"}]}""")));
                await Get("ExecuteCosmosSqlQuery, QueryParameters with a key that is not a string", CosmosOf(Query(ByA), Table(), InPartition(),
                    Parameters("""{"Keys":[1],"Values":[{"Type":"System.String","Value":"text 1"}]}""")));
                await Get("ExecuteCosmosSqlQuery, QueryParameters with a value without a Type", CosmosOf(Query(ByA), Table(), InPartition(),
                    Parameters("""{"Keys":["@a"],"Values":[{"Value":"text 1"}]}""")));
                await Get("ExecuteCosmosSqlQuery, QueryParameters of an unsupported type", CosmosOf(Query(ByA), Table(), InPartition(),
                    Parameters("""{"Keys":["@a"],"Values":[{"Type":"System.Guid","Value":"text 1"}]}""")));
                await Get("ExecuteCosmosSqlQuery, QueryParameters with a value not of its type", CosmosOf(Query(ByA), Table(), InPartition(),
                    Parameters("""{"Keys":["@a"],"Values":[{"Type":"System.Int32","Value":"text 1"}]}""")));
                await Get("ExecuteCosmosSqlQuery, QueryParameters with a key given twice", CosmosOf(Query(ByA), Table(), InPartition(),
                    Parameters("""{"Keys":["@a","@a"],"Values":[{"Type":"System.String","Value":"text 1"},{"Type":"System.String","Value":"text 2"}]}""")));
                await Get("ExecuteCosmosSqlQuery, QueryParameters with keys that differ in case", CosmosOf(Query(ByA), Table(), InPartition(),
                    Parameters("""{"Keys":["@a","@A"],"Values":[{"Type":"System.String","Value":"text 1"},{"Type":"System.String","Value":"text 2"}]}""")));
                await Get("ExecuteCosmosSqlQuery, QueryParameters with a key without @", CosmosOf(Query(ByA), Table(), InPartition(),
                    Parameters("""{"Keys":["a"],"Values":[{"Type":"System.String","Value":"text 1"}]}""")));
                await Get("ExecuteCosmosSqlQuery, QueryParameters without the key the query uses", CosmosOf(Query(ByA), Table(), InPartition(),
                    Parameters("""{"Keys":["@b"],"Values":[{"Type":"System.String","Value":"text 1"}]}""")));

                // ---- PublishDuplicateRule
                await Post("PublishDuplicateRule", PublishPath($"duplicaterules({unpublished:D})"), null);
                await Post("PublishDuplicateRule, a rule that is published", PublishPath($"duplicaterules({republished:D})"), null);
                await Post("PublishDuplicateRule, a rule that does not exist", PublishPath($"duplicaterules({missing:D})"), null);
                await Post("PublishDuplicateRule, an entity set that is not duplicaterules", PublishPath($"{secureSet}({first:D})"), null);
                await Post("PublishDuplicateRule, an unknown entity set", PublishPath($"new_f6c3nosuches({unpublished:D})"), null);
                await Post("PublishDuplicateRule, a malformed key", PublishPath("duplicaterules(f6c3)"), null);
                await Post("PublishDuplicateRule, no key", PublishPath("duplicaterules"), null);
                await Post("PublishDuplicateRule, a body with a parameter", PublishPath($"duplicaterules({unpublished:D})"), $$"""{"DuplicateRuleId":"{{unpublished:D}}"}""");
                await Post("PublishDuplicateRule, a body that is not JSON", PublishPath($"duplicaterules({unpublished:D})"), "f6c3");
                await Post("PublishDuplicateRule, unbound", Api + Publish, $$"""{"DuplicateRuleId":"{{unpublished:D}}"}""");

                // ---- UnpublishDuplicateRule
                await Post("UnpublishDuplicateRule", Api + Unpublish, $$"""{"DuplicateRuleId":"{{published:D}}"}""");
                await Post("UnpublishDuplicateRule, a rule that is not published", Api + Unpublish, $$"""{"DuplicateRuleId":"{{published:D}}"}""");
                await Post("UnpublishDuplicateRule, a rule that does not exist", Api + Unpublish, $$"""{"DuplicateRuleId":"{{missing:D}}"}""");
                await Post("UnpublishDuplicateRule, no DuplicateRuleId", Api + Unpublish, "{}");
                await Post("UnpublishDuplicateRule, no body", Api + Unpublish, null);
                await Post("UnpublishDuplicateRule, DuplicateRuleId null", Api + Unpublish, """{"DuplicateRuleId":null}""");
                await Post("UnpublishDuplicateRule, DuplicateRuleId not a GUID", Api + Unpublish, """{"DuplicateRuleId":"f6c3"}""");
                await Post("UnpublishDuplicateRule, DuplicateRuleId a number", Api + Unpublish, """{"DuplicateRuleId":1}""");
                await Post("UnpublishDuplicateRule, an unknown parameter", Api + Unpublish, $$"""{"DuplicateRuleId":"{{published:D}}","Extra":1}""");
                await Post("UnpublishDuplicateRule, bound", PublishPath($"duplicaterules({published:D})").Replace(Publish, Unpublish, StringComparison.Ordinal), null);

                // ---- RetrieveDuplicates
                var entity = BusinessEntity(first);
                var matching = $"'{Secure}'";
                await Get("RetrieveDuplicates", RetrieveOf(entity, matching, Paging));
                await Get("RetrieveDuplicates, inline", $"{Api}{RetrieveDuplicates}(BusinessEntity={Q(entity)},MatchingEntityName={Q(matching)},PagingInfo={Q(Paging)})");
                await Get("RetrieveDuplicates, an unknown parameter", RetrieveOf(entity, matching, Paging, "Extra"));
                await Get("RetrieveDuplicates, a parameter given twice",
                    $"{Api}{RetrieveDuplicates}(BusinessEntity=@b,MatchingEntityName=@m,MatchingEntityName=@m)?@b={Q(entity)}&@m={Q(matching)}");
                await Get("RetrieveDuplicates, no BusinessEntity", RetrieveOf(null, matching, Paging));
                await Get("RetrieveDuplicates, no MatchingEntityName", RetrieveOf(entity, null, Paging));
                await Get("RetrieveDuplicates, PagingInfo null", RetrieveOf(entity, matching, "null"));
                await Get("RetrieveDuplicates, BusinessEntity null", RetrieveOf("null", matching, Paging));
                await Get("RetrieveDuplicates, an alias without a value", $"{Api}{RetrieveDuplicates}(BusinessEntity=@b,MatchingEntityName=@m)?@b={Q(entity)}");
                await Get("RetrieveDuplicates, a BusinessEntity without @odata.type", RetrieveOf($"{{'{SecureId}':'{first:D}'}}", matching, Paging));
                await Get("RetrieveDuplicates, a BusinessEntity of an unknown table", RetrieveOf($"{{'@odata.type':'{Ns}.new_f6c3nosuch'}}", matching, Paging));
                await Get("RetrieveDuplicates, a BusinessEntity that is not JSON", RetrieveOf("f6c3", matching, Paging));
                await Get("RetrieveDuplicates, a BusinessEntity whose key does not exist", RetrieveOf(BusinessEntity(missing), matching, Paging));
                await Get("RetrieveDuplicates, a BusinessEntity with an unknown column", RetrieveOf(
                    $"{{'@odata.type':'{Ns}.{Secure}','new_f6c3nosuch':'x'}}", matching, Paging));
                await Get("RetrieveDuplicates, a MatchingEntityName without quotes", RetrieveOf(entity, Secure, Paging));
                await Get("RetrieveDuplicates, an unknown MatchingEntityName", RetrieveOf(entity, "'new_f6c3nosuch'", Paging));
                await Get("RetrieveDuplicates, a MatchingEntityName without duplicate detection", RetrieveOf(entity, $"'{Order}'", Paging));
                await Get("RetrieveDuplicates, a MatchingEntityName without a published rule", RetrieveOf(entity, "'account'", Paging));
                await Get("RetrieveDuplicates, a PagingInfo that is not JSON", RetrieveOf(entity, matching, "f6c3"));
                await Get("RetrieveDuplicates, a PagingInfo with Count 0", RetrieveOf(entity, matching, "{'PageNumber':1,'Count':0}"));
                await Get("RetrieveDuplicates, a PagingInfo with PageNumber 0", RetrieveOf(entity, matching, "{'PageNumber':0,'Count':50}"));
                await Get("RetrieveDuplicates, a PagingInfo with an unknown property", RetrieveOf(entity, matching, "{'PageNumber':1,'Count':50,'Extra':1}"));

                // ---- BulkDetectDuplicates
                await Post("BulkDetectDuplicates", Api + Bulk, BulkBody());
                await Post("BulkDetectDuplicates, an unknown parameter", Api + Bulk, BulkBody(b => b["Extra"] = 1));
                await Post("BulkDetectDuplicates, no Query", Api + Bulk, BulkBody(b => b.Remove("Query")));
                await Post("BulkDetectDuplicates, Query null", Api + Bulk, BulkBody(b => b["Query"] = null));
                await Post("BulkDetectDuplicates, a QueryExpression with ColumnSet", Api + Bulk, BulkBody(b =>
                    b["Query"] = new JsonObject { ["@odata.type"] = $"#{Ns}.QueryExpression", ["EntityName"] = Secure, ["ColumnSet"] = new JsonObject() }));
                await Post("BulkDetectDuplicates, a Query without @odata.type", Api + Bulk, BulkBody(b => b["Query"] = new JsonObject { ["EntityName"] = Secure }));
                await Post("BulkDetectDuplicates, a Query of an unknown type", Api + Bulk, BulkBody(b =>
                    b["Query"] = new JsonObject { ["@odata.type"] = $"#{Ns}.QueryByAttribute", ["EntityName"] = Secure }));
                await Post("BulkDetectDuplicates, a QueryExpression of an unknown table", Api + Bulk, BulkBody(b =>
                    b["Query"] = new JsonObject { ["@odata.type"] = $"#{Ns}.QueryExpression", ["EntityName"] = "new_f6c3nosuch" }));
                await Post("BulkDetectDuplicates, a QueryExpression of a table without duplicate detection", Api + Bulk, BulkBody(b =>
                    b["Query"] = new JsonObject { ["@odata.type"] = $"#{Ns}.QueryExpression", ["EntityName"] = Order }));
                await Post("BulkDetectDuplicates, a FetchExpression that is not FetchXML", Api + Bulk, BulkBody(b =>
                    b["Query"] = new JsonObject { ["@odata.type"] = $"#{Ns}.FetchExpression", ["Query"] = "f6c3" }));
                // Named by a role of its own, so that the job numbers of the other cases stay as they are.
                var (_, noFetch) = await dump.CaseAsync("BulkDetectDuplicates, a FetchExpression without Query", HttpMethod.Post, Api + Bulk,
                    BulkBody(b => b["Query"] = new JsonObject { ["@odata.type"] = $"#{Ns}.FetchExpression" }), null, objectId, who);
                NameJob(kit, noFetch, "job of a FetchExpression without Query, " + tag);
                await Post("BulkDetectDuplicates, SendEmailNotification true", Api + Bulk, BulkBody(b => b["SendEmailNotification"] = true));
                await Post("BulkDetectDuplicates, a RecurrencePattern", Api + Bulk, BulkBody(b => b["RecurrencePattern"] = "FREQ=DAILY;INTERVAL=1"));
                await Post("BulkDetectDuplicates, JobName a number", Api + Bulk, BulkBody(b => b["JobName"] = 1));
                await Post("BulkDetectDuplicates, no JobName", Api + Bulk, BulkBody(b => b.Remove("JobName")));
                await Post("BulkDetectDuplicates, a TemplateId that is not a GUID", Api + Bulk, BulkBody(b => b["TemplateId"] = "f6c3"));
                await Post("BulkDetectDuplicates, ToRecipients of strings that are not GUIDs", Api + Bulk, BulkBody(b => b["ToRecipients"] = new JsonArray("f6c3")));
                await Post("BulkDetectDuplicates, ToRecipients not an array", Api + Bulk, BulkBody(b => b["ToRecipients"] = "f6c3"));
                await Post("BulkDetectDuplicates, a RecurrenceStartTime that is not a date", Api + Bulk, BulkBody(b => b["RecurrenceStartTime"] = "f6c3"));
                await Post("BulkDetectDuplicates, a body that is not JSON", Api + Bulk, "f6c3");
                await Post("BulkDetectDuplicates, an empty body", Api + Bulk, null);

                dump.Text.Append(await WebApiFileProbeTests.JobsAsync(kit, jobsBefore));
                dump.Text.Append(await StoredAsync(kit, row));
                foreach (var rule in new[] { unpublished, published, republished, shared }) dump.Text.Append(await RuleAsync(kit, rule));
                // A table holds at most five published rules: the caller's rules go before the next caller's are published.
                await StepsAsync(() => ForgetJobsAsync(kit, jobsBefore), () => ForgetRulesAsync(kit, [unpublished, published, republished]));
            }

            dump.Section("batch");
            const string Batch = "batch_f6c3", ChangeSet = "changeset_f6c3";
            static string Part(string method, string url, string? body, string contentId) =>
                "Content-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n" + $"Content-ID: {contentId}\r\n\r\n"
                + $"{method} {url} HTTP/1.1\r\n" + (body is null ? "\r\n" : $"Content-Type: application/json\r\n\r\n{body}\r\n");
            static string InChangeSet(params string[] parts) =>
                $"--{Batch}\r\nContent-Type: multipart/mixed; boundary={ChangeSet}\r\n\r\n"
                + string.Concat(parts.Select(p => $"--{ChangeSet}\r\n" + p)) + $"--{ChangeSet}--\r\n--{Batch}--\r\n";
            static string Outside(string part) => $"--{Batch}\r\n" + part + $"--{Batch}--\r\n";
            var batchType = $"multipart/mixed; boundary=\"{Batch}\"";
            var failing = Part("POST", Api + Set(kit, "account"), $"{{\"accountid\":\"{missing:D}\",\"numberofemployees\":\"x\"}}", "2");
            var batchRow = await world.RollupRowAsync("batch rollup row");
            var batchJobsBefore = await JobIdsAsync(kit);
            var batchRules = 0;
            async Task<(string Label, Func<string, string> Part, bool Post, Guid[] Rules)> BatchCaseAsync(int index)
            {
                var unpublished = await world.RuleAsync("batch rule " + I(++batchRules));
                var published = await world.RuleAsync("batch rule " + I(++batchRules));
                await duplicates.PublishAndRunAsync(published);
                (string, Func<string, string>, bool)[] cases =
                [
                    ("CalculateRollupField", id => Part("GET", RollupPath(Reference(secureSet, batchRow), $"'{Count}'"), null, id), false),
                    ("ExecuteCosmosSqlQuery", id => Part("GET", CosmosOf(Query(Ordered), Table(), InPartition()), null, id), false),
                    ("PublishDuplicateRule", id => Part("POST", PublishPath($"duplicaterules({unpublished:D})"), null, id), true),
                    ("UnpublishDuplicateRule", id => Part("POST", Api + Unpublish, $$"""{"DuplicateRuleId":"{{published:D}}"}""", id), true),
                    ("RetrieveDuplicates", id => Part("GET", RetrieveOf(BusinessEntity(first), $"'{Secure}'", Paging), null, id), false),
                    ("BulkDetectDuplicates", id => Part("POST", Api + Bulk, BulkBody(), id), true),
                ];
                var (label, part, post) = cases[index];
                // The rule a route acts on is read back after the case; both rules are removed after it.
                return (label, part, post, label == Publish ? [unpublished, published] : label == Unpublish ? [published, unpublished] : [unpublished, published]);
            }
            async Task BatchAsync(string label, string body, Guid[] rules)
            {
                var (_, text) = await dump.CaseAsync(label, HttpMethod.Post, Api + "$batch", body, batchType);
                foreach (Match m in Regex.Matches(text, @"""(asyncoperationid|JobId)"":""([0-9a-f-]{36})"""))
                    kit.Name(Guid.Parse(m.Groups[2].Value), "job " + I(++jobs));
                if (label.Contains("DuplicateRule", StringComparison.Ordinal)) dump.Text.Append(await RuleAsync(kit, rules[0]));
                await ForgetRulesAsync(kit, rules);
            }
            for (var index = 0; index < Messages.Length; index++)
            {
                var (label, part, post, rules) = await BatchCaseAsync(index);
                await BatchAsync($"a change set: {label} alone", InChangeSet(part("1")), rules);
                if (post)
                {
                    (label, part, _, rules) = await BatchCaseAsync(index);
                    await BatchAsync($"a change set: {label}, then a POST with an invalid value", InChangeSet(part("1"), failing), rules);
                }
                (label, part, _, rules) = await BatchCaseAsync(index);
                await BatchAsync($"a batch request outside a change set: {label}", Outside(part("1")), rules);
            }
            dump.Text.Append(await WebApiFileProbeTests.JobsAsync(kit, batchJobsBefore));
            dump.Text.Append(await StoredAsync(kit, batchRow));
            await ForgetJobsAsync(kit, batchJobsBefore);

            dump.Section("organization service");
            var serviceRow = await world.RollupRowAsync("service rollup row");
            var serviceElastic = await world.ElasticRowAsync("service elastic row");
            var serviceUnpublished = await world.RuleAsync("service rule to publish");
            var servicePublished = await world.RuleAsync("service rule to unpublish");
            await duplicates.PublishAndRunAsync(servicePublished);
            var serviceJobsBefore = await JobIdsAsync(kit);
            IEnumerable<(string Label, Func<OrganizationService, Task<object>> Call)> Calls() =>
            [
                (Rollup, async s => await s.ExecuteAsync(new CalculateRollupFieldRequest { Target = new EntityReference(Secure, serviceRow), FieldName = Count })),
                (CosmosQuery, async s => await s.ExecuteAsync(new OrganizationRequest(CosmosQuery)
                    { ["QueryText"] = Ordered, ["EntityLogicalName"] = Cosmos, ["PartitionId"] = world.Partition })),
                (Publish, async s => await s.ExecuteAsync(new OrganizationRequest(Publish) { ["DuplicateRuleId"] = serviceUnpublished })),
                (Unpublish, async s => await s.ExecuteAsync(new OrganizationRequest(Unpublish) { ["DuplicateRuleId"] = servicePublished })),
                (RetrieveDuplicates, async s => await s.ExecuteAsync(new OrganizationRequest(RetrieveDuplicates)
                {
                    ["BusinessEntity"] = new Entity(Secure, first), ["MatchingEntityName"] = Secure, ["PagingInfo"] = new PagingInfo { PageNumber = 1, Count = 50 },
                })),
                (Bulk, async s => await s.ExecuteAsync(new OrganizationRequest(Bulk)
                {
                    ["Query"] = new QueryExpression(Secure), ["JobName"] = "f6c3 service", ["SendEmailNotification"] = false, ["TemplateId"] = Template,
                    ["ToRecipients"] = Array.Empty<Guid>(), ["CCRecipients"] = Array.Empty<Guid>(), ["RecurrencePattern"] = "",
                    ["RecurrenceStartTime"] = new DateTime(2015, 7, 15, 5, 30, 0, DateTimeKind.Utc),
                })),
            ];
            dump.Text.Append("=== under the migration lock ===\n");
            var migrationLock = new Xrmd.Admin.Migration.MigrationLock();
            migrationLock.Set(run);
            var locked = new WebApiFileProbeTests(fx, output).LockedService(kit, migrationLock);
            foreach (var (label, call) in Calls())
                dump.Text.Append(label).Append(": ").Append(await WebApiFileProbeTests.OutcomeAsync(() => call(locked))).Append('\n');
            dump.Text.Append(await StoredAsync(kit, serviceRow));
            dump.Text.Append(await RuleAsync(kit, serviceUnpublished)).Append(await RuleAsync(kit, servicePublished));
            dump.Text.Append("=== in a change set ===\n");
            var (inSet, changeSet) = TestServices.NewOrganizationServiceInChangeSet(kit.Services, fx.AdminObjectId);
            try
            {
                await changeSet.BeginAsync(CancellationToken.None);
                foreach (var (label, call) in Calls())
                {
                    var outcome = await WebApiFileProbeTests.OutcomeAsync(() => call(inSet));
                    foreach (Match m in Regex.Matches(outcome, @"JobId=([0-9a-fA-F-]{36})")) kit.Name(Guid.Parse(m.Groups[1].Value), "job " + I(++jobs));
                    dump.Text.Append(label).Append(": ").Append(outcome).Append('\n');
                }
                dump.Text.Append("CalculateRollupField of a new_crgelastic row: ").Append(await WebApiFileProbeTests.OutcomeAsync(async () =>
                    await inSet.ExecuteAsync(new CalculateRollupFieldRequest { Target = new EntityReference(Elastic, serviceElastic), FieldName = "new_name" }))).Append('\n');
            }
            finally
            {
                await changeSet.DisposeAsync();
            }
            dump.Text.Append("after the change set, not committed:\n").Append(await StoredAsync(kit, serviceRow));
            dump.Text.Append(await RuleAsync(kit, serviceUnpublished)).Append(await RuleAsync(kit, servicePublished));
            dump.Text.Append(await WebApiFileProbeTests.JobsAsync(kit, serviceJobsBefore));
        }
        finally
        {
            await StepsAsync(world.ForgetAsync, () => ForgetJobsAsync(kit, jobsAtStart));
        }
        CoreDump.AssertGolden("faults.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Faults_are_todays));
    }

    // ==== Answers_are_todays =======================================================================================================

    /// <summary>
    /// <c>answers.txt</c>: what each route answers, as the administrator and as a member with the privileges, with the rows and rules read
    /// back: CalculateRollupField of each kind of rollup (a count, a decimal sum, a Currency sum with its <c>_base</c>, a hierarchical
    /// sum) and of the secured rollup column; ExecuteCosmosSqlQuery of each column type, a first page with its cookie, the last page, an
    /// empty result and a projection of whole documents; PublishDuplicateRule (the job id, <c>operationtype</c> 7) and the rule once its job
    /// ran; UnpublishDuplicateRule (204); RetrieveDuplicates with a next page (<c>morerecords</c>), the last page, and the secured column of
    /// the matches; BulkDetectDuplicates (the job id).
    /// </summary>
    [Fact]
    public async Task Answers_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 1000, 1199);
        var members = new Members(world);
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        await world.ForgetRangeAsync();
        var jobsAtStart = await JobIdsAsync(kit);
        try
        {
            await members.ArrangeAsync();
            var callers = members.Callers(fx).Take(2).ToArray();
            var secureSet = Set(kit, Secure);
            var jobs = 0;

            dump.Section("rollup");
            foreach (var (who, objectId, tag) in callers)
            {
                var row = await world.RollupRowAsync("rollup row, " + tag);
                foreach (var field in new[] { Count, Total, MoneyTotal, Tree, SecureTotal })
                    await dump.CaseAsync($"CalculateRollupField of {field}", HttpMethod.Get, RollupPath(Reference(secureSet, row), $"'{field}'"), null, null, objectId, who);
                dump.Text.Append(await StoredAsync(kit, row));
            }

            dump.Section("elastic query");
            await world.CosmosRowsAsync();
            var partition = "'" + world.Partition + "'";
            string Cosmos(string query, params (string, string)[] more) =>
                CosmosPath([("QueryText", "'" + query.Replace("'", "''", StringComparison.Ordinal) + "'"), ("EntityLogicalName", $"'{WebApiComputeProbeTests.Cosmos}'"),
                    ("PartitionId", partition), .. more]);
            const string Every = "SELECT c.props.pb_name AS n, c.props.new_whole AS w, c.props.new_big AS b, c.props.new_decimal AS d, c.props.new_float AS f, "
                + "c.props.new_flag AS g, c.props.new_text AS t FROM c ORDER BY c.props.new_whole";
            const string Ordered = "SELECT c.props.pb_name AS n FROM c ORDER BY c.props.new_whole";
            foreach (var (who, objectId, _) in callers)
            {
                Task<(HttpStatusCode, string)> Get(string label, string path) => dump.CaseAsync(label, HttpMethod.Get, path, null, null, objectId, who);
                await Get("ExecuteCosmosSqlQuery, each column type", Cosmos(Every));
                var (_, page) = await Get("ExecuteCosmosSqlQuery, the first page (PageSize 2)", Cosmos(Ordered, ("PageSize", "2")));
                var cookie = JsonNode.Parse(page)?["PagingCookie"]?.GetValue<string>() ?? "";
                await Get("ExecuteCosmosSqlQuery, the last page", Cosmos(Ordered, ("PageSize", "2"), ("PagingCookie", $"'{cookie}'")));
                await Get("ExecuteCosmosSqlQuery, an empty result", Cosmos("SELECT c.props.pb_name AS n FROM c WHERE c.props.pb_name = 'f6c3-none'"));
                await Get("ExecuteCosmosSqlQuery, a VALUE projection", Cosmos("SELECT VALUE c.props.new_whole FROM c ORDER BY c.props.new_whole"));
                await Get("ExecuteCosmosSqlQuery, COUNT", Cosmos("SELECT VALUE COUNT(1) FROM c"));
            }

            dump.Section("duplicate detection");
            var duplicates = await kit.DuplicatesAsync();
            await duplicates.SetOrganizationAsync(true, false);
            const string Code = "f6c3 answers code";
            var first = await world.DuplicateRowAsync("duplicate row 1", Code);
            foreach (var k in new[] { 2, 3, 4 }) await world.DuplicateRowAsync("duplicate row " + I(k), Code);
            foreach (var (who, objectId, tag) in callers)
            {
                var rule = await world.RuleAsync("rule, " + tag);
                var (_, body) = await dump.CaseAsync("PublishDuplicateRule", HttpMethod.Post, PublishPath($"duplicaterules({rule:D})"), null, null, objectId, who);
                var job = NameJob(kit, body, "publish job, " + tag);
                dump.Text.Append(await RuleAsync(kit, rule));
                if (job != Guid.Empty) await duplicates.RunJobAsync(job);
                dump.Text.Append("  after the publish job ran:\n").Append(await RuleAsync(kit, rule));
                var entity = BusinessEntity(first);
                await dump.CaseAsync("RetrieveDuplicates, a next page", HttpMethod.Get, RetrievePath(entity, $"'{Secure}'", "{'PageNumber':1,'Count':2}"), null, null, objectId, who);
                await dump.CaseAsync("RetrieveDuplicates, the last page", HttpMethod.Get, RetrievePath(entity, $"'{Secure}'", "{'PageNumber':2,'Count':2}"), null, null, objectId, who);
                await dump.CaseAsync("RetrieveDuplicates, a BusinessEntity without its key", HttpMethod.Get, RetrievePath(BusinessEntity(null, Code), $"'{Secure}'", null),
                    null, null, objectId, who);
                var (_, bulk) = await dump.CaseAsync("BulkDetectDuplicates", HttpMethod.Post, Api + Bulk, BulkBody(), null, objectId, who);
                NameJob(kit, bulk, "bulk job " + I(++jobs));
                await dump.CaseAsync("UnpublishDuplicateRule", HttpMethod.Post, Api + Unpublish, $$"""{"DuplicateRuleId":"{{rule:D}}"}""", null, objectId, who);
                dump.Text.Append(await RuleAsync(kit, rule));
            }
        }
        finally
        {
            await StepsAsync(world.ForgetAsync, () => ForgetJobsAsync(kit, jobsAtStart));
        }
        CoreDump.AssertGolden("answers.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Answers_are_todays));
    }

    // ==== S.2f6c3a, Tasks 3 and 4: the rollup, the elastic query and the duplicate detection operations on the model door ==========

    /// <summary>
    /// The classes of the rollup, elastic query and duplicate detection routes and of the activity rollup action (X.19a), each with the
    /// names of its <c>DoorMessage</c> (S.2f6c3a, Decision 6).
    /// </summary>
    private static readonly (Type Route, string[] Messages)[] ComputeRoutes =
    [
        (typeof(Xrmd.WebApi.RollupActions), [Rollup]),
        (typeof(Xrmd.WebApi.CosmosQueryFunction), [CosmosQuery]),
        (typeof(Xrmd.WebApi.DuplicateDetectionActions), [Publish, Unpublish, RetrieveDuplicates, Bulk]),
        // X.19a: the activity rollup action, on the same rules.
        (typeof(Xrmd.WebApi.ActivityRollupAction), [Xrmd.Core.CoreOperations.RetrieveActivityRollup]),
    ];

    /// <summary>
    /// The rollup, elastic query and duplicate detection route classes (<see cref="Xrmd.WebApi.RollupActions"/>,
    /// <see cref="Xrmd.WebApi.CosmosQueryFunction"/>, <see cref="Xrmd.WebApi.DuplicateDetectionActions"/>) and the activity rollup action
    /// (<see cref="Xrmd.WebApi.ActivityRollupAction"/>, X.19a), their nested types and the
    /// types the compiler made for them (the async members' state machines, the lambdas' closures) name no SDK type in any member's
    /// signature, field, property, event or local variable, by the walk of <c>WebApiFileProbeTests.File_routes_name_no_sdk_type</c>.
    /// </summary>
    [Fact]
    public void Compute_routes_name_no_sdk_type()
    {
        const System.Reflection.BindingFlags Declared = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly;
        static IEnumerable<Type> Nested(Type type) =>
            new[] { type }.Concat(type.GetNestedTypes(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).SelectMany(Nested));
        static IEnumerable<Type> Named(Type type) =>
            new[] { type }.Concat(type.IsGenericType ? type.GetGenericArguments().SelectMany(Named) : [])
                .Concat(type.HasElementType ? Named(type.GetElementType()!) : []);
        static bool IsSdk(Type type) => type.Namespace is { } ns
            && (ns == "Microsoft.Xrm.Sdk" || ns.StartsWith("Microsoft.Xrm.Sdk.", StringComparison.Ordinal)
                || ns == "Microsoft.Crm.Sdk" || ns.StartsWith("Microsoft.Crm.Sdk.", StringComparison.Ordinal));

        var found = new List<string>();
        var members = 0;
        foreach (var route in ComputeRoutes.Select(r => r.Route))
        {
            var types = Nested(route).ToList();
            types.Should().Contain(t => t.Name.Contains("d__", StringComparison.Ordinal), "the async members' state machines of {0} are walked too", route.Name);
            foreach (var type in types)
                foreach (var member in type.GetMembers(Declared))
                {
                    members++;
                    IEnumerable<Type> named = member switch
                    {
                        System.Reflection.MethodBase method => method.GetParameters().Select(p => p.ParameterType)
                            .Concat(method is System.Reflection.MethodInfo info ? [info.ReturnType] : [])
                            .Concat(method.GetMethodBody()?.LocalVariables.Select(l => l.LocalType) ?? []),
                        System.Reflection.FieldInfo field => [field.FieldType],
                        System.Reflection.PropertyInfo property => [property.PropertyType],
                        System.Reflection.EventInfo e => [e.EventHandlerType!],
                        _ => [],
                    };
                    found.AddRange(named.SelectMany(Named).Where(IsSdk).Select(t => $"{type.FullName}.{member.Name}: {t.FullName}"));
                }
        }
        output.WriteLine($"members walked: {members}");
        members.Should().BeGreaterThanOrEqualTo(ComputeMembersFloor, "every member of the compute routes is walked");
        found.Distinct().Should().BeEmpty("the rollup, elastic query and duplicate detection routes run on the model door and the model values");
    }

    /// <summary>
    /// The least number of members <see cref="Compute_routes_name_no_sdk_type"/> walks: the lower of the Debug and Release counts, which
    /// differ (S.2i4, Decision 8).
    /// </summary>
    private const int ComputeMembersFloor = 240;

    /// <summary>
    /// The names of each route class's <c>DoorMessage</c>, the only names its <c>DoorRequest</c> gives a model request (see
    /// <c>WebApiComputeModelTests.Compute_routes_build_only_door_requests</c>), are the class's messages, each one a name the organization
    /// service's model door takes: a request of that name with no parameter is taken past the door's name filter, so it is never
    /// answered with the door's <see cref="NotSupportedException"/>.
    /// </summary>
    [Fact]
    public async Task Compute_routes_send_only_door_messages()
    {
        var service = TestServices.NewOrganizationService(fx.App.Services, fx.AdminObjectId);
        foreach (var (route, messages) in ComputeRoutes)
        {
            var enumType = route.GetNestedType("DoorMessage", System.Reflection.BindingFlags.NonPublic);
            enumType.Should().NotBeNull("{0} names its door messages in one enum", route.Name);
            enumType!.IsEnum.Should().BeTrue();
            var names = Enum.GetNames(enumType);
            names.Should().BeEquivalentTo(messages, "{0} sends these through ExecuteAsync(Request)", route.Name);
            foreach (var name in names)
            {
                Exception? fault = null;
                try
                {
                    await service.ExecuteAsync(new Xrmd.Model.Messages.Request { Name = name });
                }
                catch (Exception ex)
                {
                    fault = ex;
                }
                (fault is NotSupportedException).Should().BeFalse("the door takes '{0}' (answered {1})", name, fault?.GetType().Name ?? "no fault");
                fault.Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>("'{0}' with no parameter is refused, never run", name);
            }
        }
    }
}
