using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using ModelContextProtocol.Client;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c4a: the probes of the Web API's audit operations (<see cref="Xrmd.WebApi.AuditEndpoints"/>: <c>GET audits({id})/Microsoft.Dynamics.CRM.RetrieveAuditDetails</c>,
/// <c>GET RetrieveRecordChangeHistory(…)</c>, <c>GET RetrieveAttributeChangeHistory(…)</c>, <c>POST DeleteRecordChangeHistory</c>, <c>POST DeleteAuditData</c>)
/// and access operations (<see cref="Xrmd.WebApi.AccessActions"/>: <c>GET systemusers({id})/</c> and <c>teams({id})/Microsoft.Dynamics.CRM.RetrievePrincipalAccess(…)</c>,
/// <c>GET RetrieveSharedPrincipalsAndAccess(…)</c>, <c>POST GrantAccess</c>, <c>ModifyAccess</c> and <c>RevokeAccess</c>), and of the MCP tool
/// <c>get_audit_history</c>, written on the code before those routes send their requests through the organization service's model door;
/// the later tasks keep them green with the goldens unchanged (S.2f6c4a, Decision 9). Each probe writes, per case, the request (method,
/// path, the headers that matter, the body) and the answer (status, the headers the route sets, the body), then what the case reads behind
/// it (the context dumps of a step, the webhook bodies, the queued jobs, the share rows, the audit rows left), to its own file under
/// <c>tests/fixtures/webapi-access-golden/</c> (<see cref="CoreDump.AssertGolden"/>: written once, never rewritten). Every test runs on the
/// shared organization with tables of its own (<c>new_f6c4audited</c> and <c>new_f6c4shared</c>, made once if missing and kept), and every
/// row, audit row, share, user, team, role, job, step, plug-in type and service endpoint a probe makes has a fixed id (or is read back by
/// the id the server gave it) and is removed by its id.
/// </summary>
[Collection("xrmd")]
public sealed class WebApiAccessAuditProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "webapi-access-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Ns = "Microsoft.Dynamics.CRM";
    internal const string DumpType = "Xrmd.TestPlugins.ContextDumpPlugin";

    /// <summary>The audited table: user-owned, auditing on, one column of each kind, a lookup to <see cref="Shared"/> and an N:N with it.</summary>
    internal const string Audited = "new_f6c4audited", AuditedId = Audited + "id";

    /// <summary>The table the lookup and the N:N of <see cref="Audited"/> point at (user-owned).</summary>
    internal const string Shared = "new_f6c4shared", SharedId = Shared + "id";

    /// <summary>The N:N of <see cref="Audited"/> and <see cref="Shared"/>.</summary>
    internal const string Many = "new_f6c4audited_shared";

    /// <summary>The lookup of <see cref="Audited"/> to <see cref="Shared"/>.</summary>
    internal const string Lookup = "new_sharedid";

    /// <summary>The column of <see cref="Audited"/> that <c>Answers_are_todays</c> makes, changes and deletes.</summary>
    internal const string Dropped = "new_dropped";

    /// <summary>The table <c>Answers_are_todays</c> makes, writes a row of and deletes (an audited row of a table deleted after the change).</summary>
    internal const string Gone = "new_f6c4gone";

    internal const int ChoiceA = 100000000, ChoiceB = 100000001, ChoiceC = 100000002;

    internal static readonly string[] ShareMessages = ["GrantAccess", "ModifyAccess", "RevokeAccess"];

    /// <summary>The rights a share may carry, one at a time, in the order of their values.</summary>
    private static readonly string[] SingleRights =
        ["ReadAccess", "WriteAccess", "AppendAccess", "AppendToAccess", "DeleteAccess", "ShareAccess", "AssignAccess"];

    private static readonly SemaphoreSlim TableLock = new(1, 1);

    /// <summary>Every privilege of <see cref="Audited"/> at <paramref name="depth"/>.</summary>
    internal static (string, DepthMask)[] TablePrivileges(DepthMask depth) =>
        [.. new[] { "Read", "Write", "Append", "AppendTo", "Create", "Delete", "Share", "Assign" }.Select(v => ("prv" + v + Audited, depth))];

    // ==== ids =======================================================================================================================

    /// <summary>A fixed id: <c>d0d0d0d0-0000-4000-8000-0000f6c4{n:D4}</c> (contexts 0 to 499, answers 500 to 1499, faults 1500 to 2999).</summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-0000f6c4{n:D4}"));

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    private static string InList(IEnumerable<Guid> ids)
    {
        var list = ids.Select(i => "'" + i.ToString("D") + "'").ToList();
        return list.Count == 0 ? "NULL" : string.Join(", ", list);
    }

    private static string Q(string text) => Uri.EscapeDataString(text);

    internal static string Set(CoreScenarioKit kit, string table) => kit.Store.GetTable(table)!.EntitySetName!;

    // ==== the tables ================================================================================================================

    /// <summary>
    /// <see cref="Shared"/> (user-owned, primary name <c>new_name</c>) and <see cref="Audited"/> (user-owned, auditing on, primary name
    /// <c>new_name</c>, <c>new_text</c>, <c>new_whole</c>, <c>new_choice</c>, <c>new_choices</c>, <c>new_money</c>, the lookup
    /// <see cref="Lookup"/> and the N:N <see cref="Many"/>), each made once if missing and kept.
    /// </summary>
    internal static async Task EnsureTablesAsync(CoreScenarioKit kit)
    {
        await TableLock.WaitAsync();
        try
        {
            var admin = kit.Admin;
            if (kit.Store.GetTable(Shared) is null)
            {
                var shared = TestHelpers.Entity(Shared, Shared, "F6c4 shared");
                shared.OwnershipType = OwnershipTypes.UserOwned;
                await admin.ExecuteAsync(new CreateEntityRequest { Entity = shared, PrimaryAttribute = Name() });
            }
            if (kit.Store.GetTable(Audited) is null)
            {
                var audited = TestHelpers.Entity(Audited, Audited, "F6c4 audited");
                audited.OwnershipType = OwnershipTypes.UserOwned;
                audited.IsAuditEnabled = new BooleanManagedProperty(true);
                await admin.ExecuteAsync(new CreateEntityRequest { Entity = audited, PrimaryAttribute = Name() });
            }
            bool Has(string column) => kit.Store.GetTable(Audited)?.Attributes?.Any(a => a.LogicalName == column) == true;
            async Task ColumnAsync(AttributeMetadata column)
            {
                if (!Has(column.LogicalName)) await admin.ExecuteAsync(new CreateAttributeRequest { EntityName = Audited, Attribute = column });
            }
            await ColumnAsync(new StringAttributeMetadata { LogicalName = "new_text", SchemaName = "new_Text", MaxLength = 100, DisplayName = TestHelpers.Label("Text") });
            await ColumnAsync(new IntegerAttributeMetadata { LogicalName = "new_whole", SchemaName = "new_Whole", DisplayName = TestHelpers.Label("Whole"), MinValue = -100000, MaxValue = 100000 });
            await ColumnAsync(new PicklistAttributeMetadata
            {
                LogicalName = "new_choice", SchemaName = "new_Choice", DisplayName = TestHelpers.Label("Choice"),
                OptionSet = new OptionSetMetadata([new OptionMetadata(TestHelpers.Label("One"), ChoiceA), new OptionMetadata(TestHelpers.Label("Two"), ChoiceB)])
                {
                    IsGlobal = false, OptionSetType = OptionSetType.Picklist,
                },
            });
            await ColumnAsync(new MultiSelectPicklistAttributeMetadata
            {
                LogicalName = "new_choices", SchemaName = "new_Choices", DisplayName = TestHelpers.Label("Choices"),
                OptionSet = new OptionSetMetadata([new OptionMetadata(TestHelpers.Label("Alpha"), ChoiceA), new OptionMetadata(TestHelpers.Label("Beta"), ChoiceB),
                    new OptionMetadata(TestHelpers.Label("Gamma"), ChoiceC)])
                {
                    IsGlobal = false, OptionSetType = OptionSetType.Picklist,
                },
            });
            await ColumnAsync(new MoneyAttributeMetadata { LogicalName = "new_money", SchemaName = "new_Money", DisplayName = TestHelpers.Label("Money"), Precision = 2, PrecisionSource = 0 });
            if (!Has(Lookup))
                await admin.ExecuteAsync(new CreateOneToManyRequest
                {
                    OneToManyRelationship = new OneToManyRelationshipMetadata
                    {
                        SchemaName = "new_f6c4shared_new_f6c4audited", ReferencedEntity = Shared, ReferencingEntity = Audited,
                        CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                    },
                    Lookup = new LookupAttributeMetadata { LogicalName = Lookup, SchemaName = Lookup, DisplayName = TestHelpers.Label("Shared") },
                });
            if (kit.Store.GetTable(Many) is null)
                await admin.ExecuteAsync(new CreateManyToManyRequest
                {
                    ManyToManyRelationship = new ManyToManyRelationshipMetadata { SchemaName = Many, Entity1LogicalName = Audited, Entity2LogicalName = Shared },
                    IntersectEntitySchemaName = Many,
                });
        }
        finally
        {
            TableLock.Release();
        }

        static StringAttributeMetadata Name() => new()
        {
            LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = TestHelpers.Label("Name"),
            RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
        };
    }

    /// <summary>The kit on the shared organization with the tables made, <c>pb_pipe2log</c> made and the kit's ids named.</summary>
    internal static async Task<CoreScenarioKit> StartAsync(XrmdFixture fx)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTablesAsync(kit);
        await kit.EnsurePipeAsync();
        if (await kit.ScalarAsync("SELECT basecurrencyid FROM data.organization") is Guid currency) kit.Name(currency, "base currency");
        kit.Name(NonMember, "non-member object id");
        return kit;
    }

    // ==== the world of a test =======================================================================================================

    /// <summary>
    /// The fixed ids of one test, from <paramref name="first"/> to <paramref name="last"/> (a test that runs past the end of its range
    /// fails), each named by role when it is taken, with the rows, principals and audit objects the test's cleanup removes by id.
    /// </summary>
    internal sealed class World(CoreScenarioKit kit, int first, int last)
    {
        private readonly int _first = first;
        private int _next = first;

        public List<Guid> Rows { get; } = [];
        public List<Guid> Users { get; } = [];
        public List<Guid> Roles { get; } = [];
        public List<Guid> Teams { get; } = [];

        public Guid Take(string role)
        {
            if (_next > last)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Fixed id {_next} is past the end of the test's range ({last})."));
            var id = Fixed(_next++);
            kit.Name(id, role);
            return id;
        }

        /// <summary>A row of <see cref="Audited"/> owned by the administrator, through the organization service.</summary>
        public async Task<Guid> AuditedAsync(string role, Action<Entity>? values = null)
        {
            var id = Take(role);
            Rows.Add(id);
            var row = new Entity(Audited, id) { ["new_name"] = "f6c4 " + role };
            values?.Invoke(row);
            await kit.Admin.CreateAsync(row);
            return id;
        }

        /// <summary>A row of <see cref="Shared"/> owned by the administrator.</summary>
        public async Task<Guid> SharedAsync(string role)
        {
            var id = Take(role);
            Rows.Add(id);
            await kit.Admin.CreateAsync(new Entity(Shared, id) { ["new_name"] = "f6c4 " + role });
            return id;
        }

        /// <summary>A user with a role of its own holding <paramref name="privileges"/> (none: no role).</summary>
        public async Task<(Guid Id, Guid ObjectId)> UserAsync(string role, string name, params (string, DepthMask)[] privileges)
        {
            var id = Take(role);
            var oid = Take(role + " object id");
            Users.Add(id);
            await WebApiRelationProbeTests.UserAsync(kit, id, oid, name);
            if (privileges.Length > 0)
            {
                var roleId = Take(role + " role");
                Roles.Add(roleId);
                await WebApiRelationProbeTests.RoleAsync(kit, roleId, name + " role", privileges);
                await SecurityTestHelper.AssignRoleAsync(kit.ConnectionString, kit.Cache, id, roleId);
            }
            return (id, oid);
        }

        /// <summary>An owner team with a role of its own holding <paramref name="privileges"/>.</summary>
        public async Task<Guid> TeamAsync(string role, string name, params (string, DepthMask)[] privileges)
        {
            var id = Take(role);
            Teams.Add(id);
            await WebApiRelationProbeTests.TeamAsync(kit, id, name);
            if (privileges.Length > 0)
            {
                var roleId = Take(role + " role");
                Roles.Add(roleId);
                await WebApiRelationProbeTests.RoleAsync(kit, roleId, name + " role", privileges);
                await SecurityTestHelper.AssignRoleAsync(kit.ConnectionString, kit.Cache, id, roleId, team: true);
            }
            return id;
        }

        /// <summary>A role with no privilege (its privileges change through the organization service).</summary>
        public async Task<Guid> RoleAsync(string role, string name)
        {
            var id = Take(role);
            Roles.Add(id);
            await WebApiRelationProbeTests.RoleAsync(kit, id, name);
            return id;
        }

        /// <summary>Removes what a run that was stopped may have left in the test's fixed-id range, each kind in a step of its own.</summary>
        public Task ForgetRangeAsync()
        {
            var all = Enumerable.Range(_first, last - _first + 1).Select(Fixed).ToList();
            return ForgetIdsAsync(all, all, all, all);
        }

        /// <summary>Removes the world's shares, rows, audit rows and principals by id, each in a step of its own.</summary>
        public Task ForgetAsync()
        {
            var taken = Enumerable.Range(_first, _next - _first).Select(Fixed).ToList();
            return ForgetIdsAsync(taken, Users, Roles, Teams);
        }

        private Task ForgetIdsAsync(List<Guid> ids, IReadOnlyCollection<Guid> users, IReadOnlyCollection<Guid> roles, IReadOnlyCollection<Guid> teams) =>
            StepsAsync([
                .. Chunks(ids).Select<string, Func<Task>>(list => () => kit.ExecAsync($"DELETE FROM data.principalobjectaccess WHERE objectid IN ({list}) OR principalid IN ({list})")),
                .. Chunks(ids).Select<string, Func<Task>>(list => () => kit.ExecAsync($"DELETE FROM data.{Many} WHERE {AuditedId} IN ({list}) OR {SharedId} IN ({list})")),
                .. Chunks(ids).Select<string, Func<Task>>(list => () => kit.ExecAsync($"DELETE FROM data.{Audited} WHERE {AuditedId} IN ({list})")),
                .. Chunks(ids).Select<string, Func<Task>>(list => () => kit.ExecAsync($"DELETE FROM data.{Shared} WHERE {SharedId} IN ({list})")),
                .. Chunks(ids).Select<string, Func<Task>>(list => () => kit.ExecAsync($"DELETE FROM data.audit WHERE objectid IN ({list}) OR auditid IN ({list})")),
                .. Chunks(teams.ToList()).Select<string, Func<Task>>(list => () => kit.ExecAsync($"DELETE FROM data.teamroles WHERE teamid IN ({list})")),
                .. Chunks(roles.ToList()).Select<string, Func<Task>>(list => () => kit.ExecAsync($"DELETE FROM data.teamroles WHERE roleid IN ({list})")),
                () => WebApiRelationProbeTests.ForgetPrincipalsAsync(kit, users, roles, teams),
            ]);

        private static IEnumerable<string> Chunks(List<Guid> ids)
        {
            for (var i = 0; i < ids.Count; i += 200) yield return InList(ids.Skip(i).Take(200));
        }
    }

    // ==== shared pieces =============================================================================================================

    /// <summary>
    /// The golden text: the normalisation of <see cref="WebApiComputeProbeTests.Normalize"/> (the base URL, later dates, etags, versions,
    /// a custom table's object type code, ids by role), the list of the publisher prefixes as <c>{prefixes}</c>, and the items of
    /// each <c>OldRolePrivileges</c> and <c>NewRolePrivileges</c> list sorted as text: the server lists them by privilege id, and SQL
    /// Server and PostgreSQL sort ids in different orders.
    /// </summary>
    internal string Normalize(CoreScenarioKit kit, string text) =>
        RolePrivilegeLists.Replace(
            Prefixes.Replace(new WebApiComputeProbeTests(fx, output).Normalize(kit, text), "$1{prefixes}."),
            m => m.Groups[1].Value + string.Join(",", RolePrivilegeItems.Matches(m.Groups[2].Value).Select(i => i.Value)
                .Order(StringComparer.Ordinal)) + "]");

    private static readonly Regex Prefixes = new(@"(The existing prefixes are )'[^.]*\.", RegexOptions.CultureInvariant);
    private static readonly Regex RolePrivilegeLists = new(@"(\\?""(?:Old|New)RolePrivileges\\?"":\[)([^\[\]]*)\]", RegexOptions.CultureInvariant);
    private static readonly Regex RolePrivilegeItems = new(@"\{[^{}]*\}", RegexOptions.CultureInvariant);

    private void Timed(Stopwatch clock, string test) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{test}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));

    /// <summary>The <c>@odata.id</c> reference of the row <paramref name="id"/> of <paramref name="table"/>, single-quoted as Learn writes it.</summary>
    private static string OdataId(CoreScenarioKit kit, string table, Guid id) => $"{{'@odata.id':'{Set(kit, table)}({id:D})'}}";

    /// <summary>The entity form of a reference: <c>@odata.type</c> and the primary key.</summary>
    private static string EntityForm(string table, Guid id) => $$"""{"@odata.type":"{{Ns}}.{{table}}","{{table}}id":"{{id:D}}"}""";

    /// <summary>The <c>@odata.id</c> form of a reference in a body.</summary>
    private static string IdForm(CoreScenarioKit kit, string table, Guid id) => $$"""{"@odata.id":"{{Set(kit, table)}}({{id:D}})"}""";

    private string FullIdForm(CoreScenarioKit kit, string table, Guid id) => $$"""{"@odata.id":"{{fx.BaseUrl.TrimEnd('/')}}{{Api}}{{Set(kit, table)}}({{id:D}})"}""";

    private static string Access(string mask, string principal) => $$"""{"AccessMask":"{{mask}}","Principal":{{principal}}}""";

    private static string Body(string target, string second, string value) => $$"""{"Target":{{target}},"{{second}}":{{value}}}""";

    /// <summary>The share rows of <paramref name="records"/> read back in SQL, by principal: principal, its type, the table, the masks.</summary>
    internal static async Task<string> SharesAsync(CoreScenarioKit kit, params Guid[] records)
    {
        var text = new StringBuilder();
        foreach (var record in records)
        {
            var rows = await TestSql.RowsAsync(kit.ConnectionString,
                "SELECT principalid, principaltypecode, objecttypecode, accessrightsmask, inheritedaccessrightsmask FROM data.principalobjectaccess WHERE objectid = @id",
                ("@id", record));
            text.Append("  share rows of ").Append(record.ToString("D")).Append(": ").Append(I(rows.Count)).Append('\n');
            foreach (var row in rows.OrderBy(r => ((Guid)r[0]!).ToString("D"), StringComparer.Ordinal))
            {
                var otc = Convert.ToInt32(row[2], CultureInfo.InvariantCulture);
                var table = kit.Store.GetTableByObjectTypeCode(otc)?.LogicalName ?? I(otc);
                text.Append("    principal=").Append(((Guid)row[0]!).ToString("D")).Append(" principaltypecode=").Append(Convert.ToString(row[1], CultureInfo.InvariantCulture))
                    .Append(" table=").Append(table).Append(" accessrightsmask=").Append(Convert.ToString(row[3], CultureInfo.InvariantCulture))
                    .Append(" inheritedaccessrightsmask=").Append(row[4] is null or DBNull ? "null" : Convert.ToString(row[4], CultureInfo.InvariantCulture)).Append('\n');
            }
        }
        return text.ToString();
    }

    /// <summary>The organization's auditing switched on for <paramref name="body"/> and set back to what it was in a <c>finally</c>.</summary>
    internal static async Task AuditedAsync(CoreScenarioKit kit, Func<Task> body)
    {
        var was = await AuditReadProbeTests.OrganizationAuditAsync(kit);
        await AuditReadProbeTests.SetOrganizationAuditAsync(kit, true);
        try
        {
            await body();
        }
        finally
        {
            await AuditReadProbeTests.SetOrganizationAuditAsync(kit, was);
        }
    }

    /// <summary>
    /// One audit row of the record <paramref name="record"/> in each quarter of 2002, written in SQL with fixed ids; first, that no audit row
    /// older than 2003 is held by any other record (a DeleteAuditData case of 2002 deletes only these).
    /// </summary>
    internal static async Task Quarters2002Async(CoreScenarioKit kit, World world, Guid record, string tag)
    {
        await kit.ExecAsync($"DELETE FROM data.audit WHERE objectid = '{record:D}'");
        var others = await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.audit WHERE createdon < @limit",
            ("@limit", new DateTime(2003, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        others.Should().Be(0, "no audit row older than 2003 other than the probe's may exist when a DeleteAuditData case of 2002 runs");
        var dates = new[]
        {
            new DateTime(2002, 2, 10, 12, 0, 0, DateTimeKind.Utc), new DateTime(2002, 5, 10, 12, 0, 0, DateTimeKind.Utc),
            new DateTime(2002, 8, 10, 12, 0, 0, DateTimeKind.Utc), new DateTime(2002, 11, 10, 12, 0, 0, DateTimeKind.Utc),
        };
        for (var i = 0; i < dates.Length; i++)
        {
            var id = world.Take($"2002 q{i + 1} row, {tag}");
            await TestSql.ExecAsync(kit.ConnectionString, """
                INSERT INTO data.audit (auditid, createdon, action, operation, objectid, objectidtype, objecttypecode, userid, changedata,
                    transactionid, timetoliveinseconds)
                VALUES (@id, @createdon, 2, 2, @objectid, 1, 'account', @user, '{"v":1,"old":{},"new":{}}', @tx, -1)
                """, ("@id", id), ("@createdon", dates[i]), ("@objectid", record), ("@user", kit.Caller.UserId), ("@tx", record));
        }
    }

    /// <summary>A step registration's outcome, the step's id kept for the cleanup.</summary>
    private static async Task RegisterAsync(CoreScenarioKit kit, StringBuilder text, List<Guid> steps, string label, Func<Task<Guid>> register)
    {
        text.Append(label).Append(": ");
        try
        {
            steps.Add(await register());
            text.Append("registered\n");
        }
        catch (Exception ex)
        {
            text.Append(FaultText(Unwrap(ex))).Append('\n');
        }
        kit.Services.GetRequiredService<StepRegistry>().Invalidate();
    }

    // ==== Contexts_are_todays =======================================================================================================

    /// <summary>
    /// <c>contexts.txt</c>: <c>ContextDumpPlugin</c> at stages 10, 20 and 40 (rank 1), a webhook step at 40 (rank 3) and an asynchronous
    /// <c>ContextDumpPlugin</c> step at 40 (rank 5) on GrantAccess, ModifyAccess and RevokeAccess, then a dump step (rank 2) and a webhook
    /// step (rank 4) of each with the table <see cref="Audited"/> (section <c>registrations</c>: each registration's outcome). Then each share
    /// action as the administrator, on a user and on a team, with a single right, several rights and <c>None</c>, the target in each form:
    /// per case the request and the answer, the dumps in sequence order, each webhook body, the queued jobs, the share rows after the call
    /// (S.2f6c4a, Decision 4).
    /// </summary>
    [Fact]
    public async Task Contexts_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 0, 499);
        var endpoint = world.Take("endpoint");
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await StepsAsync(world.ForgetRangeAsync, () => ForgetEndpointAsync(kit, endpoint));
        var dumpsAtStart = await DumpIdsAsync(kit);
        var jobsAtStart = await JobIdsAsync(kit);
        try
        {
            var (user, _) = await world.UserAsync("user", "f6c4 contexts user", ("prvRead" + Audited, DepthMask.Basic));
            var team = await world.TeamAsync("team", "f6c4 contexts team", ("prvRead" + Audited, DepthMask.Basic));
            var row = await world.AuditedAsync("row");

            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, DumpType);
            types.Add(dumpType);
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, endpoint)
            {
                ["name"] = "f6c4 contexts hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6c4-k3y",
            });
            dump.Section("registrations");
            foreach (var message in ShareMessages)
            {
                foreach (var stage in new[] { 10, 20, 40 })
                    await RegisterAsync(kit, dump.Text, steps, $"ContextDumpPlugin at {I(stage)} on {message}",
                        () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, stage, rank: 1, config: TestEntities.PipeLog2));
                await RegisterAsync(kit, dump.Text, steps, $"webhook at 40 on {message}", () => WebApiActionProbeTests.WebhookStepAsync(kit, endpoint, message, 3));
                await RegisterAsync(kit, dump.Text, steps, $"asynchronous ContextDumpPlugin at 40 on {message}",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, 40, mode: 1, rank: 5, config: TestEntities.PipeLog2));
            }
            foreach (var message in ShareMessages)
            {
                kit.Name(SdkMessageCatalog.FilterId(message, Audited), $"sdkmessagefilter {message} of {Audited}");
                await RegisterAsync(kit, dump.Text, steps, $"ContextDumpPlugin at 40 on {message} of {Audited}",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, Audited, 40, rank: 2, config: TestEntities.PipeLog2));
                await RegisterAsync(kit, dump.Text, steps, $"webhook at 40 on {message} of {Audited}",
                    () => WebApiBulkProbeTests.WebhookStepAsync(kit, endpoint, message, Audited, 4));
            }

            async Task CaseAsync(string label, string action, string body)
            {
                var arranged = await DumpIdsAsync(kit);
                var jobsBefore = await JobIdsAsync(kit);
                while (receiver.Requests.TryDequeue(out _)) { }
                dump.Text.Append("=== ").Append(label).Append('\n');
                await dump.CaseAsync(action, HttpMethod.Post, Api + action, body);
                dump.Text.Append(await DumpsAsync(kit, arranged));
                var bodies = receiver.Requests.ToList();
                dump.Text.Append("  webhook bodies: ").Append(I(bodies.Count)).Append('\n');
                foreach (var received in bodies) dump.Text.Append(Indent(Payload(received.Text, sortKeyValues: false), 4));
                receiver.Errors.Should().BeEmpty();
                dump.Text.Append(await WebApiBulkProbeTests.OrderedJobsAsync(kit, jobsBefore));
                dump.Text.Append(await SharesAsync(kit, row));
                await StepsAsync(() => ForgetDumpsAsync(kit, arranged), () => ForgetJobsAsync(kit, jobsBefore));
            }

            var userForm = EntityForm("systemuser", user);
            var teamForm = EntityForm("team", team);
            foreach (var action in new[] { "GrantAccess", "ModifyAccess" })
            {
                dump.Section(action);
                await CaseAsync($"{action}, a user, a single right, Target as @odata.id", action,
                    Body(IdForm(kit, Audited, row), "PrincipalAccess", Access("ReadAccess", userForm)));
                await CaseAsync($"{action}, a user, several rights, Target as @odata.id with a full URL", action,
                    Body(FullIdForm(kit, Audited, row), "PrincipalAccess", Access("ReadAccess, WriteAccess, ShareAccess", userForm)));
                await CaseAsync($"{action}, a user, None, Target in the entity form", action,
                    Body(EntityForm(Audited, row), "PrincipalAccess", Access("None", userForm)));
                await CaseAsync($"{action}, a team, a single right, Target in the entity form", action,
                    Body(EntityForm(Audited, row), "PrincipalAccess", Access("AppendToAccess", teamForm)));
                await CaseAsync($"{action}, a team, several rights, Target as @odata.id", action,
                    Body(IdForm(kit, Audited, row), "PrincipalAccess", Access("ReadAccess,AppendAccess,DeleteAccess,AssignAccess", teamForm)));
                await CaseAsync($"{action}, a team, None, Target as @odata.id with a full URL", action,
                    Body(FullIdForm(kit, Audited, row), "PrincipalAccess", Access("None", teamForm)));
            }
            dump.Section("RevokeAccess");
            await CaseAsync("RevokeAccess, a user, Target as @odata.id", "RevokeAccess", Body(IdForm(kit, Audited, row), "Revokee", userForm));
            await CaseAsync("RevokeAccess, a team, Target in the entity form", "RevokeAccess", Body(EntityForm(Audited, row), "Revokee", teamForm));
            await CaseAsync("RevokeAccess, a user without a share, Target as @odata.id with a full URL", "RevokeAccess",
                Body(FullIdForm(kit, Audited, row), "Revokee", IdForm(kit, "systemuser", user)));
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

    // ==== Answers_are_todays ========================================================================================================

    /// <summary>
    /// <c>answers.txt</c>, as the administrator, the organization's auditing on. Section <c>audit details</c>: RetrieveAuditDetails of every
    /// audit row the arrangement writes (an attribute change of each column kind, a column and a table deleted after the change, an
    /// associate and a disassociate, a share and its changes with each single right and a combination, a team share, role privilege
    /// changes of each depth the reader produces), the attribute rows also with <c>Prefer: odata.include-annotations</c>. Section
    /// <c>histories</c>: both histories of the row, of each column and of the roles, with and without the annotations, over two pages.
    /// Section <c>deletes</c>: DeleteRecordChangeHistory and DeleteAuditData (dates in 2002) with the audit rows left. Section <c>mcp</c>:
    /// <c>get_audit_history</c> of the same histories. Section <c>access</c>: RetrievePrincipalAccess bound to a user and to a team for each
    /// right alone, a combination and none; RetrieveSharedPrincipalsAndAccess with no share, a user share and a team share; each
    /// <c>AccessRights</c> input form the reader takes.
    /// </summary>
    [Fact]
    public async Task Answers_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 500, 1499);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await StepsAsync(world.ForgetRangeAsync, () => DropColumnAsync(kit), () => DropGoneAsync(kit));
        foreach (var privilege in new[] { "Read", "Write", "Create", "Delete", "Append" }.Select(v => "prv" + v + Shared))
            kit.Name(PrivilegeNames.IdOf(privilege), privilege);
        try
        {
            await AuditedAsync(kit, async () =>
            {
                var (user, _) = await world.UserAsync("user", "f6c4 answers user", TablePrivileges(DepthMask.Basic));
                var team = await world.TeamAsync("team", "f6c4 answers team", TablePrivileges(DepthMask.Basic));
                var first = await world.SharedAsync("shared row 1");
                var second = await world.SharedAsync("shared row 2");
                var role = await world.RoleAsync("role", "f6c4 answers role");
                var depthRole = await world.RoleAsync("depth role", "f6c4 answers depth role");
                await kit.Admin.ExecuteAsync(new CreateAttributeRequest
                {
                    EntityName = Audited,
                    Attribute = new StringAttributeMetadata { LogicalName = Dropped, SchemaName = "new_Dropped", MaxLength = 100, DisplayName = TestHelpers.Label("Dropped") },
                });
                var rowId = world.Take("row");
                world.Rows.Add(rowId);
                var stamper = new AuditReadProbeTests.Stamper(kit, () => [rowId, role, depthRole]);
                var principal = (Guid id, string table) => new EntityReference(table, id);
                async Task ShareStepAsync(string name, OrganizationRequest request) => await stamper.StepAsync(() => kit.Admin.ExecuteAsync(request), name);
                PrincipalAccess Mask(AccessRights rights, EntityReference who) => new() { Principal = who, AccessMask = rights };

                // ---- the arrangement: each kind of audit row, each stamped
                await stamper.StepAsync(() => kit.Admin.CreateAsync(new Entity(Audited, rowId)
                {
                    ["new_name"] = "f6c4 row", ["new_text"] = "one", ["new_whole"] = 7, ["new_choice"] = new OptionSetValue(ChoiceA),
                    ["new_choices"] = new OptionSetValueCollection([new OptionSetValue(ChoiceC), new OptionSetValue(ChoiceA)]), ["new_money"] = new Money(12.34m),
                    [Lookup] = new EntityReference(Shared, first), [Dropped] = "dropped one",
                }), "create");
                await stamper.StepAsync(() => kit.Admin.UpdateAsync(new Entity(Audited, rowId)
                {
                    ["new_text"] = "two", ["new_whole"] = -8, ["new_choice"] = new OptionSetValue(ChoiceB),
                    ["new_choices"] = new OptionSetValueCollection([new OptionSetValue(ChoiceB)]), ["new_money"] = new Money(0.5m),
                    [Lookup] = new EntityReference(Shared, second), [Dropped] = "dropped two",
                }), "update");
                await stamper.StepAsync(() => kit.Admin.UpdateAsync(new Entity(Audited, rowId)
                {
                    ["new_text"] = null, ["new_whole"] = null, ["new_choice"] = null, ["new_choices"] = null, ["new_money"] = null, [Lookup] = null,
                }), "update to null");
                await stamper.StepAsync(() => kit.Admin.ExecuteAsync(new AssociateRequest
                {
                    Target = new EntityReference(Audited, rowId), Relationship = new Relationship(Many), RelatedEntities = [new EntityReference(Shared, first)],
                }), "associate");
                await stamper.StepAsync(() => kit.Admin.ExecuteAsync(new DisassociateRequest
                {
                    Target = new EntityReference(Audited, rowId), Relationship = new Relationship(Many), RelatedEntities = [new EntityReference(Shared, first)],
                }), "disassociate");
                var target = new EntityReference(Audited, rowId);
                var userRef = principal(user, "systemuser");
                var teamRef = principal(team, "team");
                await ShareStepAsync("share ReadAccess", new GrantAccessRequest { Target = target, PrincipalAccess = Mask(AccessRights.ReadAccess, userRef) });
                foreach (var right in SingleRights.Skip(1))
                    await ShareStepAsync("share changed to " + right, new ModifyAccessRequest { Target = target, PrincipalAccess = Mask(Enum.Parse<AccessRights>(right), userRef) });
                await ShareStepAsync("share granted ReadAccess, WriteAccess", new GrantAccessRequest
                    { Target = target, PrincipalAccess = Mask(AccessRights.ReadAccess | AccessRights.WriteAccess, userRef) });
                await ShareStepAsync("share revoked", new RevokeAccessRequest { Target = target, Revokee = userRef });
                await ShareStepAsync("team share", new GrantAccessRequest
                    { Target = target, PrincipalAccess = Mask(AccessRights.ReadAccess | AccessRights.AppendToAccess | AccessRights.ShareAccess, teamRef) });
                await stamper.StepAsync(() => kit.Admin.ExecuteAsync(new AddPrivilegesRoleRequest
                {
                    RoleId = role,
                    Privileges =
                    [
                        new RolePrivilege { PrivilegeName = "prvRead" + Shared, Depth = PrivilegeDepth.Basic },
                        new RolePrivilege { PrivilegeName = "prvWrite" + Shared, Depth = PrivilegeDepth.Local },
                        new RolePrivilege { PrivilegeName = "prvCreate" + Shared, Depth = PrivilegeDepth.Deep },
                        new RolePrivilege { PrivilegeName = "prvDelete" + Shared, Depth = PrivilegeDepth.Global },
                    ],
                }), "role privileges added");
                await stamper.StepAsync(() => kit.Admin.ExecuteAsync(new RemovePrivilegeRoleRequest { RoleId = role, PrivilegeId = PrivilegeNames.IdOf("prvRead" + Shared) }),
                    "role privilege removed");
                await stamper.StepAsync(() => kit.Admin.ExecuteAsync(new AddPrivilegesRoleRequest
                {
                    RoleId = depthRole, Privileges = [new RolePrivilege { PrivilegeName = "prvAppend" + Shared, Depth = PrivilegeDepth.Global }],
                }), "role privilege of depth 4");
                await stamper.StepAsync(() => kit.Admin.ExecuteAsync(new AddPrivilegesRoleRequest
                {
                    RoleId = depthRole, Privileges = [new RolePrivilege { PrivilegeName = "prvRead" + Shared, Depth = PrivilegeDepth.Global }],
                }), "role privilege of depth 9");
                // Depths the organization service does not write, written in SQL on the probe's own rows: RecordFilter (4) and 9.
                foreach (var (name, depth) in new[] { ("role privilege of depth 4", 4), ("role privilege of depth 9", 9) })
                {
                    var id = stamper.ByName[name];
                    var stored = (string)(await kit.ScalarAsync($"SELECT changedata FROM data.audit WHERE auditid = '{id:D}'"))!;
                    stored.Should().Contain("\"depth\":3");
                    await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.audit SET changedata = @c WHERE auditid = @id",
                        ("@c", stored.Replace("\"depth\":3", "\"depth\":" + I(depth), StringComparison.Ordinal)), ("@id", id));
                }
                await kit.Admin.ExecuteAsync(new DeleteAttributeRequest { EntityLogicalName = Audited, LogicalName = Dropped });

                // A row of a table deleted after the change.
                await kit.Admin.ExecuteAsync(new CreateEntityRequest
                {
                    Entity = GoneTable(),
                    PrimaryAttribute = new StringAttributeMetadata { LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = TestHelpers.Label("Name") },
                });
                var goneRow = world.Take("row of the deleted table");
                var goneStamper = new AuditReadProbeTests.Stamper(kit, () => [goneRow]);
                await goneStamper.StepAsync(() => kit.Admin.CreateAsync(new Entity(Gone, goneRow) { ["new_name"] = "f6c4 gone one" }), "create of the deleted table's row");
                await goneStamper.StepAsync(() => kit.Admin.UpdateAsync(new Entity(Gone, goneRow) { ["new_name"] = "f6c4 gone two" }), "update of the deleted table's row");
                await kit.Admin.ExecuteAsync(new DeleteEntityRequest { LogicalName = Gone });

                var stamped = stamper.Stamped.Concat(goneStamper.Stamped).ToList();
                dump.Line("arranged: " + string.Join(", ", stamped.Select(a => a.ToString("D"))));
                var auditSet = Set(kit, "audit");
                var annotations = ("Prefer", "odata.include-annotations=\"*\"");

                // ---- RetrieveAuditDetails
                dump.Section("audit details");
                foreach (var (name, id) in stamper.ByName.Concat(goneStamper.ByName).OrderBy(p => stamped.IndexOf(p.Value)))
                    await dump.CaseAsync(name, HttpMethod.Get, $"{Api}{auditSet}({id:D})/{Ns}.RetrieveAuditDetails");
                foreach (var name in new[] { "create", "update", "update to null", "create of the deleted table's row" })
                {
                    var id = stamper.ByName.TryGetValue(name, out var a) ? a : goneStamper.ByName[name];
                    await dump.CaseAsync(name + ", with the annotations", HttpMethod.Get, $"{Api}{auditSet}({id:D})/{Ns}.RetrieveAuditDetails", null, null, null, null, annotations);
                }

                // ---- the histories
                dump.Section("histories");
                string Record(string table, Guid id) => $"{Api}RetrieveRecordChangeHistory(Target=@t)?@t={Q(OdataId(kit, table, id))}";
                string Paged(string table, Guid id, string paging) =>
                    $"{Api}RetrieveRecordChangeHistory(Target=@t,PagingInfo=@p)?@t={Q(OdataId(kit, table, id))}&@p={Q(paging)}";
                string Column(string column, string? paging = null) => paging is null
                    ? $"{Api}RetrieveAttributeChangeHistory(Target=@t,AttributeLogicalName='{column}')?@t={Q(OdataId(kit, Audited, rowId))}"
                    : $"{Api}RetrieveAttributeChangeHistory(Target=@t,AttributeLogicalName='{column}',PagingInfo=@p)?@t={Q(OdataId(kit, Audited, rowId))}&@p={Q(paging)}";
                await dump.CaseAsync("the row's history", HttpMethod.Get, Record(Audited, rowId));
                await dump.CaseAsync("the row's history, with the annotations", HttpMethod.Get, Record(Audited, rowId), null, null, null, null, annotations);
                await dump.CaseAsync("the row's history, page 1 of 5 rows with the total", HttpMethod.Get,
                    Paged(Audited, rowId, "{'PageNumber':1,'Count':5,'ReturnTotalRecordCount':true}"));
                await dump.CaseAsync("the row's history, page 2 of 5 rows with the cookie of page 1", HttpMethod.Get,
                    Paged(Audited, rowId, "{'PageNumber':2,'Count':5,'ReturnTotalRecordCount':true,'PagingCookie':'<cookie page=\"1\" />'}"));
                await dump.CaseAsync("the row's history, a page past the end", HttpMethod.Get,
                    Paged(Audited, rowId, "{'PageNumber':9,'Count':5,'ReturnTotalRecordCount':true}"));
                foreach (var column in new[] { "new_text", "new_whole", "new_choice", "new_choices", "new_money", Lookup, Dropped })
                    await dump.CaseAsync("the history of " + column, HttpMethod.Get, Column(column));
                await dump.CaseAsync("the history of new_text, with the annotations", HttpMethod.Get, Column("new_text"), null, null, null, null, annotations);
                await dump.CaseAsync("the history of new_text, page 1 of 1 row with the total", HttpMethod.Get,
                    Column("new_text", "{'PageNumber':1,'Count':1,'ReturnTotalRecordCount':true}"));
                await dump.CaseAsync("the history of new_text, page 2 of 1 row with the cookie of page 1", HttpMethod.Get,
                    Column("new_text", "{'PageNumber':2,'Count':1,'ReturnTotalRecordCount':true,'PagingCookie':'<cookie page=\"1\" />'}"));
                await dump.CaseAsync("the role's history", HttpMethod.Get, Record("role", role));
                await dump.CaseAsync("the history of the role with the depths 4 and 9", HttpMethod.Get, Record("role", depthRole));
                await dump.CaseAsync("the history of the deleted table's row, Target as @odata.id", HttpMethod.Get,
                    $"{Api}RetrieveRecordChangeHistory(Target=@t)?@t={Q($"{{'@odata.id':'{Gone}s({goneRow:D})'}}")}");
                await dump.CaseAsync("the history of the deleted table's row, Target in the entity form", HttpMethod.Get,
                    $"{Api}RetrieveRecordChangeHistory(Target=@t)?@t={Q(EntityForm(Gone, goneRow))}");

                // ---- get_audit_history
                dump.Section("mcp");
                await using (var mcp = await McpTests.ConnectAsync(fx.App, fx.BaseUrl, fx.AdminObjectId))
                {
                    async Task ToolAsync(string label, Dictionary<string, object?> args)
                    {
                        dump.Text.Append("--- ").Append(label).Append('\n').Append("> get_audit_history ")
                            .Append(string.Join(", ", args.Select(a => a.Key + "=" + Convert.ToString(a.Value, CultureInfo.InvariantCulture)))).Append('\n');
                        var result = await mcp.CallToolAsync("get_audit_history", args);
                        dump.Text.Append("< isError=").Append(result.IsError == true ? "true" : "false").Append('\n')
                            .Append("< ").Append(McpTests.Text(result).Replace("\r\n", "\n", StringComparison.Ordinal)).Append('\n');
                    }
                    await ToolAsync("the row's history", new() { ["table"] = Audited, ["id"] = rowId.ToString("D"), ["take"] = 50 });
                    await ToolAsync("the row's history, two entries", new() { ["table"] = Audited, ["id"] = rowId.ToString("D"), ["take"] = 2 });
                    await ToolAsync("the history of new_text", new() { ["table"] = Audited, ["id"] = rowId.ToString("D"), ["column"] = "new_text" });
                    await ToolAsync("the history of new_dropped", new() { ["table"] = Audited, ["id"] = rowId.ToString("D"), ["column"] = Dropped });
                    await ToolAsync("the role's history", new() { ["table"] = "role", ["id"] = role.ToString("D") });
                    await ToolAsync("the history of the role with the depths 4 and 9", new() { ["table"] = "role", ["id"] = depthRole.ToString("D") });
                    await ToolAsync("the history of the deleted table's row", new() { ["table"] = Gone, ["id"] = goneRow.ToString("D") });
                }

                // ---- the deletes
                dump.Section("deletes");
                var history = world.Take("row with a history");
                world.Rows.Add(history);
                var historyStamper = new AuditReadProbeTests.Stamper(kit, () => [history]);
                await historyStamper.StepAsync(() => kit.Admin.CreateAsync(new Entity(Audited, history) { ["new_name"] = "f6c4 row with a history" }),
                    "create of the row with a history");
                await historyStamper.StepAsync(() => kit.Admin.UpdateAsync(new Entity(Audited, history) { ["new_text"] = "changed" }), "update of the row with a history");
                var none = world.Take("record without audit rows");
                await dump.CaseAsync("DeleteRecordChangeHistory of a row with two audit rows", HttpMethod.Post, Api + "DeleteRecordChangeHistory",
                    $$"""{"Target":{{EntityForm(Audited, history)}}}""");
                dump.Text.Append(await AuditReadProbeTests.RowsLeftAsync(kit, [history]));
                await dump.CaseAsync("DeleteRecordChangeHistory of the same row again", HttpMethod.Post, Api + "DeleteRecordChangeHistory",
                    $$"""{"Target":{{EntityForm(Audited, history)}}}""");
                await dump.CaseAsync("DeleteRecordChangeHistory of a record without audit rows", HttpMethod.Post, Api + "DeleteRecordChangeHistory",
                    $$"""{"Target":{{EntityForm(Audited, none)}}}""");
                var quarters = world.Take("2002 record");
                await Quarters2002Async(kit, world, quarters, "deletes");
                dump.Text.Append(await AuditReadProbeTests.RowsLeftAsync(kit, [quarters]));
                foreach (var (label, endDate) in new[]
                         {
                             ("until 2002-06-30T00:00:00Z (the last day of a quarter)", "2002-06-30T00:00:00Z"),
                             ("until 2002-06-30T00:00:00Z again", "2002-06-30T00:00:00Z"),
                             ("until 2002-12-31 (a date without time)", "2002-12-31"),
                         })
                {
                    await dump.CaseAsync("DeleteAuditData " + label, HttpMethod.Post, Api + "DeleteAuditData", $$"""{"EndDate":"{{endDate}}"}""");
                    dump.Text.Append(await AuditReadProbeTests.RowsLeftAsync(kit, [quarters]));
                }

                // ---- the access operations
                dump.Section("access");
                string PrincipalPath(string set, Guid id) => $"{Api}{set}({id:D})/{Ns}.RetrievePrincipalAccess(Target=@t)?@t={Q(OdataId(kit, Audited, rowId))}";
                var sharedPath = $"{Api}RetrieveSharedPrincipalsAndAccess(Target=@t)?@t={Q(OdataId(kit, Audited, rowId))}";
                await kit.Admin.ExecuteAsync(new RevokeAccessRequest { Target = target, Revokee = teamRef });
                await dump.CaseAsync("RetrieveSharedPrincipalsAndAccess, no share", HttpMethod.Get, sharedPath);
                foreach (var (set, who, reference) in new[] { ("systemusers", "user", userRef), ("teams", "team", teamRef) })
                {
                    await dump.CaseAsync($"RetrievePrincipalAccess, the {who}, no share", HttpMethod.Get, PrincipalPath(set, reference.Id));
                    foreach (var right in SingleRights)
                    {
                        await kit.Admin.ExecuteAsync(new ModifyAccessRequest { Target = target, PrincipalAccess = Mask(Enum.Parse<AccessRights>(right), reference) });
                        await dump.CaseAsync($"RetrievePrincipalAccess, the {who}, a share of {right}", HttpMethod.Get, PrincipalPath(set, reference.Id));
                    }
                    await kit.Admin.ExecuteAsync(new ModifyAccessRequest
                    {
                        Target = target, PrincipalAccess = Mask(AccessRights.ReadAccess | AccessRights.WriteAccess | AccessRights.ShareAccess | AccessRights.AssignAccess, reference),
                    });
                    await dump.CaseAsync($"RetrievePrincipalAccess, the {who}, a share of four rights", HttpMethod.Get, PrincipalPath(set, reference.Id));
                    await dump.CaseAsync($"RetrieveSharedPrincipalsAndAccess, a {who} share", HttpMethod.Get, sharedPath);
                }
                await dump.CaseAsync("RetrieveSharedPrincipalsAndAccess, a user share and a team share, Target in the entity form", HttpMethod.Get,
                    $"{Api}RetrieveSharedPrincipalsAndAccess(Target=@t)?@t={Q(EntityForm(Audited, rowId))}");
                var owned = await world.AuditedAsync("row of the user", r => r["ownerid"] = userRef);
                await dump.CaseAsync("RetrievePrincipalAccess, the user, a row the user owns", HttpMethod.Get,
                    $"{Api}systemusers({user:D})/{Ns}.RetrievePrincipalAccess(Target=@t)?@t={Q(OdataId(kit, Audited, owned))}");
                await dump.CaseAsync("RetrievePrincipalAccess, the administrator, the row", HttpMethod.Get, PrincipalPath("systemusers", kit.Caller.UserId));

                foreach (var (label, mask) in new[]
                         {
                             ("a name in another casing", "readaccess"), ("names with spaces", "  WriteAccess ,  AppendAccess  "),
                             ("a list of every shareable name", "ReadAccess, WriteAccess, AppendAccess, AppendToAccess, DeleteAccess, ShareAccess, AssignAccess"),
                             ("a name given twice", "ReadAccess, ReadAccess"), ("a number", "1"), ("an unknown name", "ReadAccess, NoSuchAccess"),
                             ("an empty element", "ReadAccess,"), ("an empty string", ""), ("CreateAccess", "CreateAccess"),
                         })
                {
                    await dump.CaseAsync("ModifyAccess, AccessMask " + label, HttpMethod.Post, Api + "ModifyAccess",
                        Body(IdForm(kit, Audited, rowId), "PrincipalAccess", Access(mask, EntityForm("systemuser", user))));
                    dump.Text.Append(await SharesAsync(kit, rowId));
                }
                await dump.CaseAsync("ModifyAccess, AccessMask a JSON number", HttpMethod.Post, Api + "ModifyAccess",
                    Body(IdForm(kit, Audited, rowId), "PrincipalAccess", $$"""{"AccessMask":1,"Principal":{{EntityForm("systemuser", user)}}}"""));
                await dump.CaseAsync("ModifyAccess, AccessMask null", HttpMethod.Post, Api + "ModifyAccess",
                    Body(IdForm(kit, Audited, rowId), "PrincipalAccess", $$"""{"AccessMask":null,"Principal":{{EntityForm("systemuser", user)}}}"""));
            });
        }
        finally
        {
            await StepsAsync(world.ForgetAsync, () => DropColumnAsync(kit), () => DropGoneAsync(kit));
        }
        CoreDump.AssertGolden("answers.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Answers_are_todays));
    }

    /// <summary>The metadata of <see cref="Gone"/>: user-owned, auditing on.</summary>
    private static EntityMetadata GoneTable()
    {
        var gone = TestHelpers.Entity(Gone, Gone, "F6c4 gone");
        gone.OwnershipType = OwnershipTypes.UserOwned;
        gone.IsAuditEnabled = new BooleanManagedProperty(true);
        return gone;
    }

    /// <summary>Deletes <see cref="Dropped"/> of <see cref="Audited"/> when it exists.</summary>
    private static async Task DropColumnAsync(CoreScenarioKit kit)
    {
        if (kit.Store.GetTable(Audited)?.Attributes?.Any(a => a.LogicalName == Dropped) == true)
            await kit.Admin.ExecuteAsync(new DeleteAttributeRequest { EntityLogicalName = Audited, LogicalName = Dropped });
    }

    /// <summary>Deletes <see cref="Gone"/> when it exists.</summary>
    private static async Task DropGoneAsync(CoreScenarioKit kit)
    {
        if (kit.Store.GetTable(Gone) is not null) await kit.Admin.ExecuteAsync(new DeleteEntityRequest { LogicalName = Gone });
    }

    // ==== Faults_are_todays =========================================================================================================

    /// <summary>
    /// <c>faults.txt</c>, the organization's auditing on. Section <c>http</c>: for each route the valid request and the requests that differ
    /// from it by one input, as the administrator, a member with the privileges, a member without them and the non-member (the rows, shares
    /// and audit rows arranged again for each caller; after each caller the share rows and the audit rows left). Section <c>batch</c>: each
    /// route in a <c>$batch</c> change set and as a batch request outside a change set. Section <c>organization service</c>: the ten
    /// messages through the SDK member under the migration lock and in an open change set (not committed), each outcome on one line.
    /// </summary>
    [Fact]
    public async Task Faults_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 1500, 2999);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await world.ForgetRangeAsync();
        var jobsAtStart = await JobIdsAsync(kit);
        try
        {
            await AuditedAsync(kit, async () =>
            {
                var (_, memberOid) = await world.UserAsync("member", "f6c4 member",
                    [.. TablePrivileges(DepthMask.Global), .. PrivilegeNames.Audit.Select(p => (p, DepthMask.Global))]);
                var (_, otherOid) = await world.UserAsync("member without the privileges", "f6c4 other", ("prvRead" + Audited, DepthMask.Basic));
                var (user, _) = await world.UserAsync("user", "f6c4 faults user", TablePrivileges(DepthMask.Basic));
                var team = await world.TeamAsync("team", "f6c4 faults team", TablePrivileges(DepthMask.Basic));
                (string Who, Guid ObjectId, string Tag)[] callers =
                [
                    ("the administrator", fx.AdminObjectId, "administrator"), ("a member with the privileges", memberOid, "member"),
                    ("a member without the privileges", otherOid, "member without the privileges"), ("the non-member", NonMember, "non-member"),
                ];
                var auditSet = Set(kit, "audit");
                var set = Set(kit, Audited);
                var userForm = EntityForm("systemuser", user);
                var teamForm = EntityForm("team", team);

                dump.Section("http");
                foreach (var (who, objectId, tag) in callers)
                {
                    var row = await world.AuditedAsync("row, " + tag);
                    var audit = (Guid)(await kit.ScalarAsync($"SELECT auditid FROM data.audit WHERE objectid = '{row:D}'"))!;
                    kit.Name(audit, "audit of the row, " + tag);
                    await kit.Admin.ExecuteAsync(new GrantAccessRequest
                    {
                        Target = new EntityReference(Audited, row),
                        PrincipalAccess = new PrincipalAccess { Principal = new EntityReference("team", team), AccessMask = AccessRights.ReadAccess },
                    });
                    var quarters = world.Take("2002 record, " + tag);
                    await Quarters2002Async(kit, world, quarters, tag);
                    var missing = world.Take("missing record, " + tag);
                    var target = OdataId(kit, Audited, row);
                    dump.Text.Append("=== as ").Append(who).Append(" ===\n");
                    Task Get(string label, string path) => dump.CaseAsync(label, HttpMethod.Get, path, null, null, objectId, who);
                    Task Post(string label, string action, string? body, string contentType = "application/json") =>
                        dump.CaseAsync(label, HttpMethod.Post, Api + action, body, contentType, objectId, who);

                    // ---- RetrieveAuditDetails
                    string Details(string segment) => $"{Api}{segment}/{Ns}.RetrieveAuditDetails";
                    await Get("RetrieveAuditDetails", Details($"{auditSet}({audit:D})"));
                    await Get("RetrieveAuditDetails of an unknown audit id", Details($"{auditSet}({missing:D})"));
                    await Get("RetrieveAuditDetails, a key that is not a GUID", Details($"{auditSet}(f6c4)"));
                    await Get("RetrieveAuditDetails, a key in braces", Details($"{auditSet}({{{audit:D}}})"));
                    await Get("RetrieveAuditDetails, no key", Details(auditSet));
                    await Get("RetrieveAuditDetails, bound to another set", Details($"{set}({row:D})"));
                    await Get("RetrieveAuditDetails, an unknown set", Details($"new_f6c4nosuches({audit:D})"));
                    await Get("RetrieveAuditDetails, the name in another casing", $"{Api}{auditSet}({audit:D})/{Ns}.retrieveauditdetails");
                    await Get("RetrieveAuditDetails, without the namespace", $"{Api}{auditSet}({audit:D})/RetrieveAuditDetails");

                    // ---- the histories
                    string History(string function, string list, string query = "") => $"{Api}{function}({list}){query}";
                    var t = "?@t=" + Q(target);
                    const string Record = "RetrieveRecordChangeHistory", Column = "RetrieveAttributeChangeHistory";
                    await Get("RetrieveRecordChangeHistory", History(Record, "Target=@t", t));
                    await Get("RetrieveRecordChangeHistory, Target inline", History(Record, $"Target={target}"));
                    await Get("RetrieveRecordChangeHistory, Target as @odata.id with a full URL", History(Record, "Target=@t",
                        "?@t=" + Q($"{{'@odata.id':'{fx.BaseUrl.TrimEnd('/')}{Api}{set}({row:D})'}}")));
                    await Get("RetrieveRecordChangeHistory, Target in the entity form", History(Record, "Target=@t", "?@t=" + Q(EntityForm(Audited, row))));
                    await Get("RetrieveRecordChangeHistory, Target in the entity form with another column", History(Record, "Target=@t",
                        "?@t=" + Q($$"""{"@odata.type":"{{Ns}}.{{Audited}}","{{AuditedId}}":"{{row:D}}","new_name":"x"}""")));
                    await Get("RetrieveRecordChangeHistory, Target with another property", History(Record, "Target=@t",
                        "?@t=" + Q($"{{'@odata.id':'{set}({row:D})','name':'x'}}")));
                    await Get("RetrieveRecordChangeHistory, Target of an unknown set", History(Record, "Target=@t", "?@t=" + Q($"{{'@odata.id':'new_f6c4nosuches({row:D})'}}")));
                    await Get("RetrieveRecordChangeHistory, Target with a key that is not a GUID", History(Record, "Target=@t", "?@t=" + Q($"{{'@odata.id':'{set}(f6c4)'}}")));
                    await Get("RetrieveRecordChangeHistory, Target a string", History(Record, "Target='f6c4'"));
                    await Get("RetrieveRecordChangeHistory, Target not JSON", History(Record, "Target=@t", "?@t=" + Q("{f6c4")));
                    await Get("RetrieveRecordChangeHistory, Target null", History(Record, "Target=null"));
                    await Get("RetrieveRecordChangeHistory, Target of a record without audit rows", History(Record, "Target=@t", "?@t=" + Q(OdataId(kit, Audited, missing))));
                    await Get("RetrieveRecordChangeHistory, Target missing", History(Record, ""));
                    await Get("RetrieveRecordChangeHistory, Target given twice", History(Record, "Target=@t,Target=@t", t));
                    await Get("RetrieveRecordChangeHistory, an unknown parameter", History(Record, "Target=@t,Foo=1", t));
                    await Get("RetrieveRecordChangeHistory, the parameter in another casing", History(Record, "target=@t", t));
                    await Get("RetrieveRecordChangeHistory, a pair without a value", History(Record, "Target", t));
                    await Get("RetrieveRecordChangeHistory, an alias the query lacks", History(Record, "Target=@t"));
                    await Get("RetrieveRecordChangeHistory, PagingInfo", History(Record, "Target=@t,PagingInfo=@p", t + "&@p=" + Q("{'PageNumber':1,'Count':1}")));
                    await Get("RetrieveRecordChangeHistory, PagingInfo first", History(Record, "PagingInfo=@p,Target=@t", t + "&@p=" + Q("{'PageNumber':1,'Count':1}")));
                    await Get("RetrieveRecordChangeHistory, PagingInfo null", History(Record, "Target=@t,PagingInfo=null", t));
                    await Get("RetrieveRecordChangeHistory, PagingInfo with @odata.type", History(Record, "Target=@t,PagingInfo=@p",
                        t + "&@p=" + Q($"{{'@odata.type':'{Ns}.PagingInfo','PageNumber':1,'Count':1}}")));
                    await Get("RetrieveRecordChangeHistory, PagingInfo with an unknown property", History(Record, "Target=@t,PagingInfo=@p", t + "&@p=" + Q("{'Page':1}")));
                    await Get("RetrieveRecordChangeHistory, PagingInfo with a string Count", History(Record, "Target=@t,PagingInfo=@p", t + "&@p=" + Q("{'Count':'1'}")));
                    await Get("RetrieveRecordChangeHistory, PagingInfo not an object", History(Record, "Target=@t,PagingInfo=@p", t + "&@p=" + Q("1")));
                    await Get("RetrieveRecordChangeHistory, PagingInfo with a foreign cookie", History(Record, "Target=@t,PagingInfo=@p",
                        t + "&@p=" + Q("{'PageNumber':2,'Count':1,'PagingCookie':'<cookie page=\"1\"><x /></cookie>'}")));
                    await Get("RetrieveRecordChangeHistory, PagingInfo given twice", History(Record, "Target=@t,PagingInfo=@p,PagingInfo=@p", t + "&@p=" + Q("{'PageNumber':1,'Count':1}")));
                    await Get("RetrieveRecordChangeHistory, PagingInfo given twice inline", History(Record, "Target=@t,PagingInfo={'Count':1},PagingInfo={'Count':2}", t));
                    await Get("RetrieveRecordChangeHistory, PagingInfo with Count 5001", History(Record, "Target=@t,PagingInfo=@p", t + "&@p=" + Q("{'Count':5001}")));
                    await Get("RetrieveRecordChangeHistory, the name in another casing", History("retrieverecordchangehistory", "Target=@t", t));
                    await Get("RetrieveRecordChangeHistory, with the namespace", History($"{Ns}.{Record}", "Target=@t", t));
                    await Get("RetrieveRecordChangeHistory, no parameter list", Api + Record);
                    await dump.CaseAsync("RetrieveRecordChangeHistory, called with POST", HttpMethod.Post, History(Record, "Target=@t", t), "{}", null, objectId, who);
                    await Get("RetrieveAttributeChangeHistory", History(Column, "Target=@t,AttributeLogicalName='new_text'", t));
                    await Get("RetrieveAttributeChangeHistory, AttributeLogicalName double-quoted", History(Column, "Target=@t,AttributeLogicalName=\"new_text\"", t));
                    await Get("RetrieveAttributeChangeHistory, AttributeLogicalName as an alias", History(Column, "Target=@t,AttributeLogicalName=@a", t + "&@a=" + Q("'new_text'")));
                    await Get("RetrieveAttributeChangeHistory, AttributeLogicalName first", History(Column, "AttributeLogicalName='new_text',Target=@t", t));
                    await Get("RetrieveAttributeChangeHistory, AttributeLogicalName unquoted", History(Column, "Target=@t,AttributeLogicalName=new_text", t));
                    await Get("RetrieveAttributeChangeHistory, AttributeLogicalName a number", History(Column, "Target=@t,AttributeLogicalName=5", t));
                    await Get("RetrieveAttributeChangeHistory, AttributeLogicalName null", History(Column, "Target=@t,AttributeLogicalName=null", t));
                    await Get("RetrieveAttributeChangeHistory, AttributeLogicalName empty", History(Column, "Target=@t,AttributeLogicalName=''", t));
                    await Get("RetrieveAttributeChangeHistory, AttributeLogicalName missing", History(Column, "Target=@t", t));
                    await Get("RetrieveAttributeChangeHistory, AttributeLogicalName given twice", History(Column, "Target=@t,AttributeLogicalName='new_text',AttributeLogicalName='new_name'", t));
                    await Get("RetrieveAttributeChangeHistory, AttributeLogicalName an alias the query lacks", History(Column, "Target=@t,AttributeLogicalName=@a", t));
                    await Get("RetrieveAttributeChangeHistory, PagingInfo given twice", History(Column, "Target=@t,AttributeLogicalName='new_text',PagingInfo=@p,PagingInfo=@p",
                        t + "&@p=" + Q("{'PageNumber':1,'Count':1}")));
                    await Get("RetrieveAttributeChangeHistory, PagingInfo given twice inline", History(Column, "Target=@t,AttributeLogicalName='new_text',PagingInfo={'Count':1},PagingInfo={'Count':2}", t));
                    await Get("RetrieveAttributeChangeHistory, Target of an unknown set", History(Column, "Target=@t,AttributeLogicalName='new_text'",
                        "?@t=" + Q($"{{'@odata.id':'new_f6c4nosuches({row:D})'}}")));
                    await Get("RetrieveAttributeChangeHistory, Target with another property", History(Column, "Target=@t,AttributeLogicalName='new_text'",
                        "?@t=" + Q($"{{'@odata.id':'{set}({row:D})','name':'x'}}")));
                    await Get("RetrieveAttributeChangeHistory, Target in the entity form with another column", History(Column, "Target=@t,AttributeLogicalName='new_text'",
                        "?@t=" + Q($$"""{"@odata.type":"{{Ns}}.{{Audited}}","{{AuditedId}}":"{{row:D}}","new_name":"x"}""")));
                    await Get("RetrieveAttributeChangeHistory, a column the table does not have", History(Column, "Target=@t,AttributeLogicalName='new_nosuch'", t));
                    await Get("RetrieveAttributeChangeHistory, Target missing", History(Column, "AttributeLogicalName='new_text'"));
                    await Get("RetrieveAttributeChangeHistory, Target missing and AttributeLogicalName a number", History(Column, "AttributeLogicalName=5"));
                    await Get("RetrieveAttributeChangeHistory, PagingInfo not an object and AttributeLogicalName missing",
                        History(Column, "Target=@t,PagingInfo=@p", t + "&@p=" + Q("1")));

                    // ---- the deletes
                    const string DeleteHistory = "DeleteRecordChangeHistory", DeleteData = "DeleteAuditData";
                    await Post("DeleteRecordChangeHistory of a record without audit rows", DeleteHistory, $$"""{"Target":{{EntityForm(Audited, missing)}}}""");
                    await Post("DeleteRecordChangeHistory, Target as @odata.id", DeleteHistory, $$"""{"Target":{{IdForm(kit, Audited, missing)}}}""");
                    await Post("DeleteRecordChangeHistory, Target with another column", DeleteHistory,
                        $$$"""{"Target":{"@odata.type":"{{{Ns}}}.{{{Audited}}}","{{{AuditedId}}}":"{{{missing:D}}}","new_name":"x"}}""");
                    await Post("DeleteRecordChangeHistory, Target of an unknown table", DeleteHistory, $$"""{"Target":{{EntityForm("new_f6c4nosuch", missing)}}}""");
                    await Post("DeleteRecordChangeHistory, Target without its key", DeleteHistory, $$$"""{"Target":{"@odata.type":"{{{Ns}}}.{{{Audited}}}"}}""");
                    await Post("DeleteRecordChangeHistory, Target a string", DeleteHistory, """{"Target":"f6c4"}""");
                    await Post("DeleteRecordChangeHistory, Target null", DeleteHistory, """{"Target":null}""");
                    await Post("DeleteRecordChangeHistory, Target missing", DeleteHistory, "{}");
                    await Post("DeleteRecordChangeHistory, an instance annotation", DeleteHistory, $$"""{"@f6c4.note":"x","Target":{{EntityForm(Audited, missing)}}}""");
                    await Post("DeleteRecordChangeHistory, Target given twice", DeleteHistory,
                        $$"""{"Target":{{EntityForm(Audited, missing)}},"Target":{{EntityForm(Shared, missing)}}}""");
                    await Post("DeleteRecordChangeHistory, an unknown parameter", DeleteHistory, $$"""{"Target":{{EntityForm(Audited, missing)}},"Foo":1}""");
                    await Post("DeleteRecordChangeHistory, a body that is not JSON", DeleteHistory, "f6c4");
                    await Post("DeleteRecordChangeHistory, an empty body", DeleteHistory, null);
                    await Post("DeleteAuditData, EndDate in 2001 (no row)", DeleteData, """{"EndDate":"2001-12-31T00:00:00Z"}""");
                    await Post("DeleteAuditData, EndDate with an offset", DeleteData, """{"EndDate":"2002-03-31T23:00:00-02:00"}""");
                    await Post("DeleteAuditData, EndDate without seconds", DeleteData, """{"EndDate":"2002-06-30T00:00Z"}""");
                    await Post("DeleteAuditData, EndDate with fractions", DeleteData, """{"EndDate":"2002-09-30T00:00:00.5Z"}""");
                    await Post("DeleteAuditData, EndDate not a date", DeleteData, """{"EndDate":"f6c4"}""");
                    await Post("DeleteAuditData, EndDate a number", DeleteData, """{"EndDate":2002}""");
                    await Post("DeleteAuditData, EndDate without a zone", DeleteData, """{"EndDate":"2002-12-31T00:00:00"}""");
                    await Post("DeleteAuditData, EndDate null", DeleteData, """{"EndDate":null}""");
                    await Post("DeleteAuditData, EndDate missing", DeleteData, "{}");
                    await Post("DeleteAuditData, EndDate given twice", DeleteData, """{"EndDate":"2001-12-31T00:00:00Z","EndDate":"2001-06-30T00:00:00Z"}""");
                    await Post("DeleteAuditData, an unknown parameter", DeleteData, """{"EndDate":"2001-12-31T00:00:00Z","Foo":1}""");
                    await Post("DeleteAuditData, an empty body", DeleteData, null);
                    await Get("DeleteAuditData, called with GET", Api + DeleteData);

                    // ---- RetrievePrincipalAccess
                    string Principal(string segment, string list, string query) => $"{Api}{segment}/{Ns}.RetrievePrincipalAccess({list}){query}";
                    var users = Set(kit, "systemuser");
                    var teams = Set(kit, "team");
                    await Get("RetrievePrincipalAccess of a user", Principal($"{users}({user:D})", "Target=@t", t));
                    await Get("RetrievePrincipalAccess of a team", Principal($"{teams}({team:D})", "Target=@t", t));
                    await Get("RetrievePrincipalAccess, Target inline", Principal($"{users}({user:D})", $"Target={target}", ""));
                    await Get("RetrievePrincipalAccess, Target as @odata.id with a full URL", Principal($"{users}({user:D})", "Target=@t",
                        "?@t=" + Q($"{{'@odata.id':'{fx.BaseUrl.TrimEnd('/')}{Api}{set}({row:D})'}}")));
                    await Get("RetrievePrincipalAccess, Target in the entity form", Principal($"{users}({user:D})", "Target=@t", "?@t=" + Q(EntityForm(Audited, row))));
                    await Get("RetrievePrincipalAccess, Target in the entity form with another column", Principal($"{users}({user:D})", "Target=@t",
                        "?@t=" + Q($$"""{"@odata.type":"{{Ns}}.{{Audited}}","{{AuditedId}}":"{{row:D}}","new_name":"x"}""")));
                    await Get("RetrievePrincipalAccess, Target with another property", Principal($"{users}({user:D})", "Target=@t",
                        "?@t=" + Q($"{{'@odata.id':'{set}({row:D})','name':'x'}}")));
                    await Get("RetrievePrincipalAccess, Target of an unknown set", Principal($"{users}({user:D})", "Target=@t",
                        "?@t=" + Q($"{{'@odata.id':'new_f6c4nosuches({row:D})'}}")));
                    await Get("RetrievePrincipalAccess, Target of a row that does not exist", Principal($"{users}({user:D})", "Target=@t", "?@t=" + Q(OdataId(kit, Audited, missing))));
                    await Get("RetrievePrincipalAccess, Target null", Principal($"{users}({user:D})", "Target=null", ""));
                    await Get("RetrievePrincipalAccess, Target missing", Principal($"{users}({user:D})", "", ""));
                    await Get("RetrievePrincipalAccess, Target given twice", Principal($"{users}({user:D})", "Target=@t,Target=@t", t));
                    await Get("RetrievePrincipalAccess, an unknown parameter", Principal($"{users}({user:D})", "Target=@t,Foo=1", t));
                    await Get("RetrievePrincipalAccess, an alias the query lacks", Principal($"{users}({user:D})", "Target=@t", ""));
                    await Get("RetrievePrincipalAccess, a principal that does not exist", Principal($"{users}({missing:D})", "Target=@t", t));
                    await Get("RetrievePrincipalAccess, bound to another set", Principal($"{set}({row:D})", "Target=@t", t));
                    await Get("RetrievePrincipalAccess, bound to an unknown set", Principal($"new_f6c4nosuches({user:D})", "Target=@t", t));
                    await Get("RetrievePrincipalAccess, a key that is not a GUID", Principal($"{users}(f6c4)", "Target=@t", t));
                    await Get("RetrievePrincipalAccess, no key", Principal(users, "Target=@t", t));
                    await Get("RetrievePrincipalAccess, the name in another casing", $"{Api}{users}({user:D})/{Ns}.retrieveprincipalaccess(Target=@t){t}");
                    await Get("RetrievePrincipalAccess, unbound", $"{Api}RetrievePrincipalAccess(Target=@t){t}");

                    // ---- RetrieveSharedPrincipalsAndAccess
                    string SharedPath(string list, string query) => $"{Api}RetrieveSharedPrincipalsAndAccess({list}){query}";
                    await Get("RetrieveSharedPrincipalsAndAccess", SharedPath("Target=@t", t));
                    await Get("RetrieveSharedPrincipalsAndAccess, Target in the entity form", SharedPath("Target=@t", "?@t=" + Q(EntityForm(Audited, row))));
                    await Get("RetrieveSharedPrincipalsAndAccess, Target with another property", SharedPath("Target=@t", "?@t=" + Q($"{{'@odata.id':'{set}({row:D})','name':'x'}}")));
                    await Get("RetrieveSharedPrincipalsAndAccess, Target in the entity form with another column", SharedPath("Target=@t",
                        "?@t=" + Q($$"""{"@odata.type":"{{Ns}}.{{Audited}}","{{AuditedId}}":"{{row:D}}","new_name":"x"}""")));
                    await Get("RetrieveSharedPrincipalsAndAccess, Target of an unknown set", SharedPath("Target=@t", "?@t=" + Q($"{{'@odata.id':'new_f6c4nosuches({row:D})'}}")));
                    await Get("RetrieveSharedPrincipalsAndAccess, Target of a row that does not exist", SharedPath("Target=@t", "?@t=" + Q(OdataId(kit, Audited, missing))));
                    await Get("RetrieveSharedPrincipalsAndAccess, Target of a table without shares", SharedPath("Target=@t", "?@t=" + Q($"{{'@odata.id':'{Set(kit, "systemuser")}({user:D})'}}")));
                    await Get("RetrieveSharedPrincipalsAndAccess, Target missing", SharedPath("", ""));
                    await Get("RetrieveSharedPrincipalsAndAccess, Target given twice", SharedPath("Target=@t,Target=@t", t));
                    await Get("RetrieveSharedPrincipalsAndAccess, an unknown parameter", SharedPath("Target=@t,Foo=1", t));
                    await Get("RetrieveSharedPrincipalsAndAccess, an alias the query lacks", SharedPath("Target=@t", ""));
                    await Get("RetrieveSharedPrincipalsAndAccess, the name in another casing", $"{Api}retrievesharedprincipalsandaccess(Target=@t){t}");

                    // ---- GrantAccess, ModifyAccess, RevokeAccess
                    foreach (var action in new[] { "GrantAccess", "ModifyAccess" })
                    {
                        var valid = Access("ReadAccess", userForm);
                        await Post(action, action, Body(IdForm(kit, Audited, row), "PrincipalAccess", valid));
                        await Post(action + ", a team", action, Body(IdForm(kit, Audited, row), "PrincipalAccess", Access("ReadAccess", teamForm)));
                        await Post(action + ", Principal as @odata.id", action, Body(IdForm(kit, Audited, row), "PrincipalAccess", Access("ReadAccess", IdForm(kit, "systemuser", user))));
                        await Post(action + ", Target in the entity form", action, Body(EntityForm(Audited, row), "PrincipalAccess", valid));
                        await Post(action + ", Target with another property", action,
                            Body($$"""{"@odata.id":"{{set}}({{row:D}})","name":"x"}""", "PrincipalAccess", valid));
                        await Post(action + ", Target in the entity form with another column", action,
                            Body($$"""{"@odata.type":"{{Ns}}.{{Audited}}","{{AuditedId}}":"{{row:D}}","new_name":"x"}""", "PrincipalAccess", valid));
                        await Post(action + ", Target of an unknown set", action, Body($$"""{"@odata.id":"new_f6c4nosuches({{row:D}})"}""", "PrincipalAccess", valid));
                        await Post(action + ", Target of a row that does not exist", action, Body(IdForm(kit, Audited, missing), "PrincipalAccess", valid));
                        await Post(action + ", Target a string", action, Body("\"f6c4\"", "PrincipalAccess", valid));
                        await Post(action + ", Target null", action, Body("null", "PrincipalAccess", valid));
                        await Post(action + ", Target missing", action, $$"""{"PrincipalAccess":{{valid}}}""");
                        await Post(action + ", PrincipalAccess missing", action, $$"""{"Target":{{IdForm(kit, Audited, row)}}}""");
                        await Post(action + ", Target and PrincipalAccess missing", action, "{}");
                        await Post(action + ", PrincipalAccess null", action, Body(IdForm(kit, Audited, row), "PrincipalAccess", "null"));
                        await Post(action + ", PrincipalAccess not an object", action, Body(IdForm(kit, Audited, row), "PrincipalAccess", "\"ReadAccess\""));
                        await Post(action + ", PrincipalAccess with @odata.type", action, Body(IdForm(kit, Audited, row), "PrincipalAccess",
                            $$"""{"@odata.type":"{{Ns}}.PrincipalAccess","AccessMask":"ReadAccess","Principal":{{userForm}}}"""));
                        await Post(action + ", PrincipalAccess with another property", action, Body(IdForm(kit, Audited, row), "PrincipalAccess",
                            $$"""{"AccessMask":"ReadAccess","Principal":{{userForm}},"Other":1}"""));
                        await Post(action + ", PrincipalAccess without AccessMask", action, Body(IdForm(kit, Audited, row), "PrincipalAccess", $$"""{"Principal":{{userForm}}}"""));
                        await Post(action + ", PrincipalAccess without Principal", action, Body(IdForm(kit, Audited, row), "PrincipalAccess", """{"AccessMask":"ReadAccess"}"""));
                        await Post(action + ", AccessMask unknown and Principal missing", action, Body(IdForm(kit, Audited, row), "PrincipalAccess", """{"AccessMask":"NoSuchAccess"}"""));
                        await Post(action + ", AccessMask an unknown name", action, Body(IdForm(kit, Audited, row), "PrincipalAccess", Access("NoSuchAccess", userForm)));
                        await Post(action + ", AccessMask None", action, Body(IdForm(kit, Audited, row), "PrincipalAccess", Access("None", userForm)));
                        await Post(action + ", AccessMask CreateAccess", action, Body(IdForm(kit, Audited, row), "PrincipalAccess", Access("CreateAccess", userForm)));
                        await Post(action + ", Principal of another table", action, Body(IdForm(kit, Audited, row), "PrincipalAccess", Access("ReadAccess", EntityForm(Audited, row))));
                        await Post(action + ", Principal that does not exist", action, Body(IdForm(kit, Audited, row), "PrincipalAccess", Access("ReadAccess", EntityForm("systemuser", missing))));
                        await Post(action + ", Principal a string", action, Body(IdForm(kit, Audited, row), "PrincipalAccess", Access("ReadAccess", "\"f6c4\"")));
                        await Post(action + ", Target of a table without shares", action, Body(IdForm(kit, "systemuser", user), "PrincipalAccess", valid));
                        await Post(action + ", Target given twice", action,
                            $$"""{"Target":{{IdForm(kit, Audited, row)}},"Target":{{IdForm(kit, Audited, missing)}},"PrincipalAccess":{{valid}}}""");
                        await Post(action + ", PrincipalAccess given twice", action,
                            $$"""{"Target":{{IdForm(kit, Audited, row)}},"PrincipalAccess":{{valid}},"PrincipalAccess":{{Access("WriteAccess", teamForm)}}}""");
                        await Post(action + ", an unknown parameter", action, $$"""{"Target":{{IdForm(kit, Audited, row)}},"PrincipalAccess":{{valid}},"Foo":1}""");
                        await Post(action + ", an instance annotation", action, $$"""{"@f6c4.note":"x","Target":{{IdForm(kit, Audited, row)}},"PrincipalAccess":{{valid}}}""");
                        await Post(action + ", Revokee in place of PrincipalAccess", action, Body(IdForm(kit, Audited, row), "Revokee", userForm));
                        await Post(action + ", a body that is not JSON", action, "f6c4");
                        await Post(action + ", an empty body", action, null);
                        await Post(action + ", the name in another casing", action.ToLowerInvariant(), Body(IdForm(kit, Audited, row), "PrincipalAccess", valid));
                        await Post(action + ", with the namespace", $"{Ns}.{action}", Body(IdForm(kit, Audited, row), "PrincipalAccess", valid));
                        await Get(action + ", called with GET", Api + action);
                    }
                    const string Revoke = "RevokeAccess";
                    await Post(Revoke, Revoke, Body(IdForm(kit, Audited, row), "Revokee", userForm));
                    await Post(Revoke + ", a team", Revoke, Body(IdForm(kit, Audited, row), "Revokee", teamForm));
                    await Post(Revoke + ", a principal without a share", Revoke, Body(IdForm(kit, Audited, row), "Revokee", userForm));
                    await Post(Revoke + ", Revokee as @odata.id", Revoke, Body(IdForm(kit, Audited, row), "Revokee", IdForm(kit, "systemuser", user)));
                    await Post(Revoke + ", Revokee of another table", Revoke, Body(IdForm(kit, Audited, row), "Revokee", EntityForm(Audited, row)));
                    await Post(Revoke + ", Revokee that does not exist", Revoke, Body(IdForm(kit, Audited, row), "Revokee", EntityForm("systemuser", missing)));
                    await Post(Revoke + ", Revokee null", Revoke, Body(IdForm(kit, Audited, row), "Revokee", "null"));
                    await Post(Revoke + ", Revokee missing", Revoke, $$"""{"Target":{{IdForm(kit, Audited, row)}}}""");
                    await Post(Revoke + ", Target missing", Revoke, $$"""{"Revokee":{{userForm}}}""");
                    await Post(Revoke + ", Target of a row that does not exist", Revoke, Body(IdForm(kit, Audited, missing), "Revokee", userForm));
                    await Post(Revoke + ", PrincipalAccess in place of Revokee", Revoke, Body(IdForm(kit, Audited, row), "PrincipalAccess", Access("ReadAccess", userForm)));
                    await Post(Revoke + ", Target of an unknown set", Revoke, Body($$"""{"@odata.id":"new_f6c4nosuches({{row:D}})"}""", "Revokee", userForm));
                    await Post(Revoke + ", Target a string", Revoke, Body("\"f6c4\"", "Revokee", userForm));
                    await Post(Revoke + ", Target null", Revoke, Body("null", "Revokee", userForm));
                    await Post(Revoke + ", Target in the entity form", Revoke, Body(EntityForm(Audited, row), "Revokee", userForm));
                    await Post(Revoke + ", Target given twice", Revoke,
                        $$"""{"Target":{{IdForm(kit, Audited, row)}},"Target":{{IdForm(kit, Audited, missing)}},"Revokee":{{userForm}}}""");
                    await Post(Revoke + ", Revokee given twice", Revoke,
                        $$"""{"Target":{{IdForm(kit, Audited, row)}},"Revokee":{{userForm}},"Revokee":{{teamForm}}}""");
                    await Post(Revoke + ", an unknown parameter", Revoke, $$"""{"Target":{{IdForm(kit, Audited, row)}},"Revokee":{{userForm}},"Foo":1}""");
                    await Post(Revoke + ", an empty body", Revoke, null);

                    dump.Text.Append(await SharesAsync(kit, row));
                    dump.Text.Append(await AuditReadProbeTests.RowsLeftAsync(kit, [row, quarters]));
                    await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.audit WHERE objectid = @id", ("@id", quarters));
                }

                // ---- $batch
                dump.Section("batch");
                const string Batch = "batch_f6c4", ChangeSet = "changeset_f6c4";
                static string Part(string method, string url, string? body, string contentId) =>
                    "Content-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n" + $"Content-ID: {contentId}\r\n\r\n"
                    + $"{method} {url} HTTP/1.1\r\n" + (body is null ? "\r\n" : $"Content-Type: application/json\r\n\r\n{body}\r\n");
                static string InChangeSet(params string[] parts) =>
                    $"--{Batch}\r\nContent-Type: multipart/mixed; boundary={ChangeSet}\r\n\r\n"
                    + string.Concat(parts.Select(p => $"--{ChangeSet}\r\n" + p)) + $"--{ChangeSet}--\r\n--{Batch}--\r\n";
                static string Outside(string part) => $"--{Batch}\r\n" + part + $"--{Batch}--\r\n";
                var batchType = $"multipart/mixed; boundary=\"{Batch}\"";
                var batchRow = await world.AuditedAsync("batch row");
                var batchAudit = (Guid)(await kit.ScalarAsync($"SELECT auditid FROM data.audit WHERE objectid = '{batchRow:D}'"))!;
                kit.Name(batchAudit, "audit of the batch row");
                var batchQuarters = world.Take("2002 record, batch");
                var batchHistory = world.Take("batch record without audit rows");
                var bt = "?@t=" + Q(OdataId(kit, Audited, batchRow));
                (string Label, string Method, string Url, string? Body)[] forms =
                [
                    ("RetrieveAuditDetails", "GET", $"{Api}{auditSet}({batchAudit:D})/{Ns}.RetrieveAuditDetails", null),
                    ("RetrieveRecordChangeHistory", "GET", $"{Api}RetrieveRecordChangeHistory(Target=@t){bt}", null),
                    ("RetrieveAttributeChangeHistory", "GET", $"{Api}RetrieveAttributeChangeHistory(Target=@t,AttributeLogicalName='new_name'){bt}", null),
                    ("DeleteRecordChangeHistory", "POST", Api + "DeleteRecordChangeHistory", $$"""{"Target":{{EntityForm(Audited, batchHistory)}}}"""),
                    ("DeleteAuditData", "POST", Api + "DeleteAuditData", """{"EndDate":"2002-03-31T00:00:00Z"}"""),
                    ("RetrievePrincipalAccess", "GET", $"{Api}{Set(kit, "systemuser")}({user:D})/{Ns}.RetrievePrincipalAccess(Target=@t){bt}", null),
                    ("RetrieveSharedPrincipalsAndAccess", "GET", $"{Api}RetrieveSharedPrincipalsAndAccess(Target=@t){bt}", null),
                    ("GrantAccess", "POST", Api + "GrantAccess", Body(IdForm(kit, Audited, batchRow), "PrincipalAccess", Access("WriteAccess", userForm))),
                    ("ModifyAccess", "POST", Api + "ModifyAccess", Body(IdForm(kit, Audited, batchRow), "PrincipalAccess", Access("ReadAccess", userForm))),
                    ("RevokeAccess", "POST", Api + "RevokeAccess", Body(IdForm(kit, Audited, batchRow), "Revokee", userForm)),
                ];
                var failing = Part("POST", Api + set, $"{{\"{AuditedId}\":\"{batchHistory:D}\",\"new_whole\":\"x\"}}", "2");
                foreach (var (label, method, url, body) in forms)
                {
                    foreach (var inChangeSet in new[] { true, false })
                    {
                        if (label == "DeleteAuditData") await Quarters2002Async(kit, world, batchQuarters, inChangeSet ? "batch in a change set" : "batch outside");
                        await dump.CaseAsync((inChangeSet ? "a change set: " : "a batch request outside a change set: ") + label, HttpMethod.Post, Api + "$batch",
                            inChangeSet ? InChangeSet(Part(method, url, body, "1")) : Outside(Part(method, url, body, "1")), batchType);
                        dump.Text.Append(await SharesAsync(kit, batchRow)).Append(await AuditReadProbeTests.RowsLeftAsync(kit, [batchQuarters]));
                    }
                }
                await kit.Admin.ExecuteAsync(new RevokeAccessRequest { Target = new EntityReference(Audited, batchRow), Revokee = new EntityReference("systemuser", user) });
                foreach (var (label, method, url, body) in forms.Where(f => f.Method == "POST"))
                {
                    if (label == "DeleteAuditData") await Quarters2002Async(kit, world, batchQuarters, "batch rolled back");
                    await dump.CaseAsync($"a change set: {label}, then a POST with an invalid value", HttpMethod.Post, Api + "$batch",
                        InChangeSet(Part(method, url, body, "1"), failing), batchType);
                    dump.Text.Append(await SharesAsync(kit, batchRow)).Append(await AuditReadProbeTests.RowsLeftAsync(kit, [batchQuarters]));
                }
                await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.audit WHERE objectid = @id", ("@id", batchQuarters));

                // ---- through the organization service's SDK member
                dump.Section("organization service");
                var serviceRow = await world.AuditedAsync("service row");
                var serviceAudit = (Guid)(await kit.ScalarAsync($"SELECT auditid FROM data.audit WHERE objectid = '{serviceRow:D}'"))!;
                kit.Name(serviceAudit, "audit of the service row");
                var serviceQuarters = world.Take("2002 record, service");
                var serviceTarget = new EntityReference(Audited, serviceRow);
                var userRef = new EntityReference("systemuser", user);
                IEnumerable<(string Label, Func<OrganizationService, Task<object>> Call)> Calls() =>
                [
                    ("RetrieveAuditDetails", async s => await s.ExecuteAsync(new RetrieveAuditDetailsRequest { AuditId = serviceAudit })),
                    ("RetrieveRecordChangeHistory", async s => await s.ExecuteAsync(new RetrieveRecordChangeHistoryRequest { Target = serviceTarget })),
                    ("RetrieveAttributeChangeHistory", async s => await s.ExecuteAsync(new RetrieveAttributeChangeHistoryRequest { Target = serviceTarget, AttributeLogicalName = "new_name" })),
                    ("DeleteRecordChangeHistory", async s => await s.ExecuteAsync(new DeleteRecordChangeHistoryRequest { Target = new EntityReference(Audited, serviceQuarters) })),
                    ("DeleteAuditData", async s => await s.ExecuteAsync(new DeleteAuditDataRequest { EndDate = new DateTime(2002, 3, 31, 0, 0, 0, DateTimeKind.Utc) })),
                    ("RetrievePrincipalAccess", async s => await s.ExecuteAsync(new RetrievePrincipalAccessRequest { Target = serviceTarget, Principal = userRef })),
                    ("RetrieveSharedPrincipalsAndAccess", async s => await s.ExecuteAsync(new RetrieveSharedPrincipalsAndAccessRequest { Target = serviceTarget })),
                    ("GrantAccess", async s => await s.ExecuteAsync(new GrantAccessRequest
                        { Target = serviceTarget, PrincipalAccess = new PrincipalAccess { Principal = userRef, AccessMask = AccessRights.WriteAccess } })),
                    ("ModifyAccess", async s => await s.ExecuteAsync(new ModifyAccessRequest
                        { Target = serviceTarget, PrincipalAccess = new PrincipalAccess { Principal = userRef, AccessMask = AccessRights.ReadAccess } })),
                    ("RevokeAccess", async s => await s.ExecuteAsync(new RevokeAccessRequest { Target = serviceTarget, Revokee = userRef })),
                ];
                async Task ServiceAsync(string section, OrganizationService service)
                {
                    dump.Text.Append("=== ").Append(section).Append(" ===\n");
                    await Quarters2002Async(kit, world, serviceQuarters, section);
                    foreach (var (label, call) in Calls())
                    {
                        dump.Text.Append(label).Append(": ").Append(await WebApiFileProbeTests.OutcomeAsync(() => call(service))).Append('\n');
                        dump.Text.Append(await SharesAsync(kit, serviceRow)).Append(await AuditReadProbeTests.RowsLeftAsync(kit, [serviceQuarters]));
                    }
                }
                var migrationLock = new Xrmd.Admin.Migration.MigrationLock();
                migrationLock.Set(world.Take("migration run"));
                await ServiceAsync("under the migration lock", new WebApiFileProbeTests(fx, output).LockedService(kit, migrationLock));
                var (inSet, changeSet) = TestServices.NewOrganizationServiceInChangeSet(kit.Services, fx.AdminObjectId);
                try
                {
                    await changeSet.BeginAsync(CancellationToken.None);
                    await ServiceAsync("in a change set", inSet);
                }
                finally
                {
                    await changeSet.DisposeAsync();
                }
                dump.Text.Append("after the change set, not committed:\n").Append(await SharesAsync(kit, serviceRow))
                    .Append(await AuditReadProbeTests.RowsLeftAsync(kit, [serviceQuarters]));
                dump.Text.Append(await WebApiBulkProbeTests.OrderedJobsAsync(kit, jobsAtStart));
            });
        }
        finally
        {
            await StepsAsync(world.ForgetAsync, () => ForgetJobsAsync(kit, jobsAtStart));
        }
        CoreDump.AssertGolden("faults.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Faults_are_todays));
    }

    // ==== Metadata_is_todays ========================================================================================================

    /// <summary>The CSDL names <see cref="Xrmd.WebApi.AuditEndpoints"/>' and <see cref="Xrmd.WebApi.AccessActions"/>' <c>AddOperations</c> declare.</summary>
    private static readonly HashSet<string> Declared =
    [
        "PagingInfo", "AccessRights", "AuditDetail", "AttributeAuditDetail", "RelationshipAuditDetail", "ShareAuditDetail", "RolePrivilegeAuditDetail",
        "AuditDetailCollection", "RetrieveAuditDetailsResponse", "RetrieveRecordChangeHistoryResponse", "RetrieveAttributeChangeHistoryResponse",
        "DeleteRecordChangeHistoryResponse", "DeleteAuditDataResponse", "RetrieveAuditDetails", "RetrieveRecordChangeHistory",
        "RetrieveAttributeChangeHistory", "DeleteRecordChangeHistory", "DeleteAuditData", "PrincipalAccess", "RetrievePrincipalAccessResponse",
        "RetrieveSharedPrincipalsAndAccessResponse", "RetrievePrincipalAccess", "RetrieveSharedPrincipalsAndAccess", "GrantAccess", "ModifyAccess",
        "RevokeAccess",
    ];

    /// <summary>
    /// <c>metadata.txt</c>: the elements of <c>$metadata</c> that <see cref="Xrmd.WebApi.AuditEndpoints"/>' and
    /// <see cref="Xrmd.WebApi.AccessActions"/>' <c>AddOperations</c> declare (the types, the enumeration, the functions, the actions and their
    /// imports), each as it is written, in document order.
    /// </summary>
    [Fact]
    public async Task Metadata_is_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        using var client = kit.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, Api + "$metadata");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var document = XDocument.Parse(await response.Content.ReadAsStringAsync());
        var text = new StringBuilder();
        foreach (var element in document.Descendants().Where(e => e.Attribute("Name")?.Value is { } name && Declared.Contains(name)
                     && e.Name.LocalName is "ComplexType" or "EnumType" or "Function" or "Action" or "FunctionImport" or "ActionImport"))
            text.Append(element.ToString(SaveOptions.None).Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace(" xmlns=\"http://docs.oasis-open.org/odata/ns/edm\"", "", StringComparison.Ordinal)).Append('\n');
        CoreDump.AssertGolden("metadata.txt", Normalize(kit, text.ToString()), Golden);
        Timed(clock, nameof(Metadata_is_todays));
    }

    // ==== S.2f6c4a, Decisions 5 and 7: the audit and access routes on the model door ==========================================================

    /// <summary>The classes of the audit and access routes, each with the names of its <c>DoorMessage</c> (S.2f6c4a, Decision 5).</summary>
    private static readonly (Type Route, string[] Messages)[] AccessAuditRoutes =
    [
        (typeof(Xrmd.WebApi.AuditEndpoints),
            ["RetrieveAuditDetails", "RetrieveRecordChangeHistory", "RetrieveAttributeChangeHistory", "DeleteRecordChangeHistory", "DeleteAuditData"]),
        (typeof(Xrmd.WebApi.AccessActions),
            ["RetrievePrincipalAccess", "RetrieveSharedPrincipalsAndAccess", "GrantAccess", "ModifyAccess", "RevokeAccess"]),
    ];

    /// <summary>
    /// The audit and access route classes (<see cref="Xrmd.WebApi.AuditEndpoints"/>, <see cref="Xrmd.WebApi.AccessActions"/>), their
    /// nested types and the types the compiler made for them (the async members' state machines, the lambdas' closures) name no SDK type
    /// in any member's signature, field, property, event or local variable, by the walk of
    /// <c>WebApiComputeProbeTests.Compute_routes_name_no_sdk_type</c>.
    /// </summary>
    [Fact]
    public void Access_and_audit_routes_name_no_sdk_type()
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
        foreach (var route in AccessAuditRoutes.Select(r => r.Route))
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
        members.Should().BeGreaterThanOrEqualTo(AccessAuditMembersFloor, "every member of the audit and access routes is walked");
        found.Distinct().Should().BeEmpty("the audit and access routes run on the model door and the model values");
    }

    /// <summary>The number of members <see cref="Access_and_audit_routes_name_no_sdk_type"/> walks, as measured when the routes moved to the door.</summary>
    private const int AccessAuditMembersFloor = 271;

    /// <summary>
    /// The names of each route class's <c>DoorMessage</c>, the only names its <c>DoorRequest</c> gives a model request (see
    /// <c>WebApiAccessAuditModelTests.Access_and_audit_routes_build_only_door_requests</c>), are the class's messages, each one a name the
    /// organization service's model door takes: a request of that name with no parameter is taken past the door's name filter, so it is
    /// never answered with the door's <see cref="NotSupportedException"/>.
    /// </summary>
    [Fact]
    public async Task Access_and_audit_routes_send_only_door_messages()
    {
        var service = TestServices.NewOrganizationService(fx.App.Services, fx.AdminObjectId);
        foreach (var (route, messages) in AccessAuditRoutes)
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

    /// <summary>
    /// <c>get_audit_history</c> writes each detail of the history through the model writer (S.2f6c4a, Decision 7). A detail that has no
    /// model twin (the base detail, or a relationship detail with a null target) is refused with the
    /// <see cref="InvalidOperationException"/> "has no Web API form in xrmverse"; a detail with a twin is written as the Web API writes its model twin.
    /// </summary>
    [Fact]
    public void Mcp_audit_detail_without_a_model_twin_is_refused_with_the_base_detail_text()
    {
        var store = fx.App.Services.GetRequiredService<Xrmd.Abstractions.IMetadataStore>();
        var relationship = new RelationshipAuditDetail { RelationshipName = Many };
        relationship.TargetRecords.Add(null);
        foreach (var detail in new AuditDetail[] { new(), relationship })
            FluentActions.Invoking(() => Xrmd.Mcp.Tools.DiagnosticsTools.AuditDetailJson(new Xrmd.Abstractions.Sdk.SdkMirror().In(detail), store))
                .Should().ThrowExactly<InvalidOperationException>(detail.GetType().Name)
                .WithMessage($"The audit detail type '{detail.GetType().Name}' has no Web API form in xrmverse.");

        var share = new ShareAuditDetail
        {
            Principal = new EntityReference("systemuser", Fixed(7000)), OldPrivileges = AccessRights.None,
            NewPrivileges = AccessRights.ReadAccess | AccessRights.ShareAccess,
        };
        Xrmd.Mcp.Tools.DiagnosticsTools.AuditDetailJson(new Xrmd.Abstractions.Sdk.SdkMirror().In(share), store).ToJsonString().Should().Be(Xrmd.WebApi.AuditEndpoints.ToJson(
            new Xrmd.Model.Records.ShareAuditEntry
            {
                Principal = new Xrmd.Model.Records.RecordReference { LogicalName = "systemuser", Id = Fixed(7000) },
                OldPrivileges = Xrmd.Model.Security.AccessMask.None,
                NewPrivileges = Xrmd.Model.Security.AccessMask.ReadAccess | Xrmd.Model.Security.AccessMask.ShareAccess,
            }, store, "", includeFormattedValues: false).ToJsonString());
    }
}
