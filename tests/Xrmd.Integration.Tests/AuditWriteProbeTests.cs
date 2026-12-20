using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions.Sdk;
using Xrmd.Audit;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Records;
using Xrmd.Model.Security;
using Xrmd.Security;
using static Xrmd.Integration.Tests.SecurityTestHelper;
using static Xrmd.Integration.Tests.TestHelpers;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f1, Task 1: the probes of the audit writes (the change data of the attribute events and of Associate, the shares and the role
/// privilege messages), of what the audit messages answer for them, and of the change data codec, written on the code before the
/// change records, <c>ChangeData</c>, <c>AuditPolicy</c> and <c>AuditWriter</c> move from the SDK types onto the model; Tasks 2 and 3
/// keep them green and unchanged. Each test runs on the shared organization with <c>new_f1audited</c>, made once (never deleted), and
/// fixed ids for the rows it writes (<see cref="Fixed"/>, each test its own hundred; before each case the rows of its ids and their
/// audit rows are deleted). The organization's auditing is switched on for the test and restored in a <c>finally</c>. The goldens are
/// under <c>tests/fixtures/audit-write-golden/</c>: written once, never rewritten (see its README).
/// </summary>
[Collection("xrmd")]
public sealed class AuditWriteProbeTests(XrmdFixture fx)
{
    private const string Golden = "audit-write-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Table = "new_f1audited", TableId = "new_f1auditedid";
    private const string Many = "new_f1audited_account";
    private const string AccountLookup = "new_accountid", CustomerLookup = "new_customerid";
    private const string Gone = "new_f1gone";
    private const string SystemUserRoles = "systemuserroles_association", TeamRoles = "teamroles_association";
    private const int ChoiceA = 100000000, ChoiceB = 100000001, ChoiceC = 100000002;

    private static readonly SemaphoreSlim TableLock = new(1, 1);
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = false };
    private static readonly Regex IsoDate = new(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?");
    private static readonly Regex ETag = new("W/\\\\?\"[0-9]+\\\\?\"");

    /// <summary>A fixed id: <c>d0d0d0d0-0000-4000-8000-0000000f1{n:D3}</c> (attribute changes 1xx, events 2xx, reads 3xx, codec 4xx).</summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-0000000f1{n:D3}"));

    private static List<Guid> Hundred(int hundred) => [.. Enumerable.Range(hundred * 100, 100).Select(Fixed)];

    private static string InList(IEnumerable<Guid> ids) => string.Join(", ", ids.Select(i => "'" + i.ToString("D") + "'"));

    // ---- the fixture table --------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>new_f1audited</c>, made once if absent (name fixed, never deleted): user-owned and audited, primary name <c>new_name</c>, one
    /// audited column per type of Review Focus 1 (<c>new_text</c>, <c>new_memo</c>, <c>new_whole</c>, <c>new_big</c>, <c>new_decimal</c>,
    /// <c>new_float</c>, <c>new_money</c>, <c>new_flag</c>, <c>new_local</c>, <c>new_dateonly</c>, <c>new_tzi</c>, <c>new_choice</c>,
    /// <c>new_choices</c>, the lookup <c>new_accountid</c>, the customer <c>new_customerid</c>), the unaudited <c>new_quiet</c>, the secured
    /// audited <c>new_secret</c> (no field security profile grants it), the file <c>new_doc</c>, the image <c>new_pic</c>, and the N:N
    /// <c>new_f1audited_account</c>.
    /// </summary>
    internal static async Task EnsureTableAsync(CoreScenarioKit kit)
    {
        await TableLock.WaitAsync();
        try
        {
            var admin = kit.Admin;
            if (kit.Store.GetTable(Table) is null)
            {
                var entity = TestHelpers.Entity(Table, Table, "F1 audited");
                entity.OwnershipType = OwnershipTypes.UserOwned;
                entity.IsAuditEnabled = new BooleanManagedProperty(true);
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
            bool Has(string column) => kit.Store.GetTable(Table)?.Attributes?.Any(a => a.LogicalName == column) == true;
            async Task ColumnAsync(AttributeMetadata column)
            {
                if (!Has(column.LogicalName)) await admin.ExecuteAsync(new CreateAttributeRequest { EntityName = Table, Attribute = column });
            }
            static OptionSetMetadata Options() =>
                new([new OptionMetadata(Label("Alpha"), ChoiceA), new OptionMetadata(Label("Beta"), ChoiceB), new OptionMetadata(Label("Gamma"), ChoiceC)])
                {
                    IsGlobal = false, OptionSetType = OptionSetType.Picklist,
                };
            await ColumnAsync(new StringAttributeMetadata { LogicalName = "new_text", SchemaName = "new_Text", MaxLength = 100, DisplayName = Label("Text") });
            await ColumnAsync(new MemoAttributeMetadata { LogicalName = "new_memo", SchemaName = "new_Memo", MaxLength = 10000, DisplayName = Label("Memo") });
            await ColumnAsync(new IntegerAttributeMetadata { LogicalName = "new_whole", SchemaName = "new_Whole", DisplayName = Label("Whole") });
            await ColumnAsync(new BigIntAttributeMetadata { LogicalName = "new_big", SchemaName = "new_Big", DisplayName = Label("Big") });
            await ColumnAsync(new DecimalAttributeMetadata
            {
                LogicalName = "new_decimal", SchemaName = "new_Decimal", DisplayName = Label("Decimal"), Precision = 10, MinValue = -1000000, MaxValue = 1000000,
            });
            await ColumnAsync(new DoubleAttributeMetadata
            {
                LogicalName = "new_float", SchemaName = "new_Float", DisplayName = Label("Float"), Precision = 5, MinValue = -1000000, MaxValue = 1000000,
            });
            await ColumnAsync(new MoneyAttributeMetadata
            {
                LogicalName = "new_money", SchemaName = "new_Money", DisplayName = Label("Money"), Precision = 2, PrecisionSource = 0,
            });
            await ColumnAsync(new BooleanAttributeMetadata
            {
                LogicalName = "new_flag", SchemaName = "new_Flag", DisplayName = Label("Flag"),
                OptionSet = new BooleanOptionSetMetadata(new OptionMetadata(Label("Yes"), 1), new OptionMetadata(Label("No"), 0)),
            });
            await ColumnAsync(new DateTimeAttributeMetadata
            {
                LogicalName = "new_local", SchemaName = "new_Local", DisplayName = Label("Local"), Format = DateTimeFormat.DateAndTime,
                DateTimeBehavior = DateTimeBehavior.UserLocal,
            });
            await ColumnAsync(new DateTimeAttributeMetadata
            {
                LogicalName = "new_dateonly", SchemaName = "new_DateOnly", DisplayName = Label("Date only"), Format = DateTimeFormat.DateOnly,
                DateTimeBehavior = DateTimeBehavior.DateOnly,
            });
            await ColumnAsync(new DateTimeAttributeMetadata
            {
                LogicalName = "new_tzi", SchemaName = "new_Tzi", DisplayName = Label("Time zone independent"), Format = DateTimeFormat.DateAndTime,
                DateTimeBehavior = DateTimeBehavior.TimeZoneIndependent,
            });
            await ColumnAsync(new PicklistAttributeMetadata { LogicalName = "new_choice", SchemaName = "new_Choice", DisplayName = Label("Choice"), OptionSet = Options() });
            await ColumnAsync(new MultiSelectPicklistAttributeMetadata
            {
                LogicalName = "new_choices", SchemaName = "new_Choices", DisplayName = Label("Choices"), OptionSet = Options(),
            });
            await ColumnAsync(new StringAttributeMetadata
            {
                LogicalName = "new_quiet", SchemaName = "new_Quiet", MaxLength = 100, DisplayName = Label("Quiet"), IsAuditEnabled = new BooleanManagedProperty(false),
            });
            await ColumnAsync(new StringAttributeMetadata
            {
                LogicalName = "new_secret", SchemaName = "new_Secret", MaxLength = 100, DisplayName = Label("Secret"), IsSecured = true,
            });
            await ColumnAsync(new FileAttributeMetadata { LogicalName = "new_doc", SchemaName = "new_Doc", DisplayName = Label("Doc") });
            await ColumnAsync(new ImageAttributeMetadata { LogicalName = "new_pic", SchemaName = "new_Pic", DisplayName = Label("Picture") });
            if (!Has(AccountLookup))
                await admin.ExecuteAsync(new CreateOneToManyRequest
                {
                    OneToManyRelationship = new OneToManyRelationshipMetadata
                    {
                        SchemaName = "new_account_new_f1audited", ReferencedEntity = "account", ReferencingEntity = Table,
                        CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                    },
                    Lookup = new LookupAttributeMetadata { LogicalName = AccountLookup, SchemaName = AccountLookup, DisplayName = Label("Account") },
                });
            if (!Has(CustomerLookup))
                await admin.ExecuteAsync(new CreateCustomerRelationshipsRequest
                {
                    Lookup = new LookupAttributeMetadata
                    {
                        LogicalName = CustomerLookup, SchemaName = CustomerLookup, DisplayName = Label("Customer"),
                        RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                    },
                    OneToManyRelationships =
                    [
                        new OneToManyRelationshipMetadata
                        {
                            SchemaName = "new_f1audited_customer_account", ReferencingEntity = Table, ReferencedEntity = "account",
                            CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                        },
                        new OneToManyRelationshipMetadata
                        {
                            SchemaName = "new_f1audited_customer_contact", ReferencingEntity = Table, ReferencedEntity = "contact",
                            CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                        },
                    ],
                });
            if (kit.Store.GetTable(Many) is null)
                await admin.ExecuteAsync(new CreateManyToManyRequest
                {
                    ManyToManyRelationship = new ManyToManyRelationshipMetadata { SchemaName = Many, Entity1LogicalName = Table, Entity2LogicalName = "account" },
                    IntersectEntitySchemaName = Many,
                });
        }
        finally
        {
            TableLock.Release();
        }
    }

    // ---- arrangement helpers ------------------------------------------------------------------------------------------------

    /// <summary>Deletes the rows of <paramref name="ids"/> (<c>new_f1audited</c> through the service, so its files go too; the N:N rows,
    /// shares, accounts and contacts) and every audit row of them.</summary>
    private static async Task ForgetAsync(CoreScenarioKit kit, IEnumerable<Guid> ids)
    {
        var list = ids.ToList();
        if (list.Count == 0) return;
        var inList = InList(list);
        await kit.ExecAsync($"DELETE FROM data.{Many} WHERE {TableId} IN ({inList}) OR accountid IN ({inList})");
        await kit.ExecAsync($"DELETE FROM data.principalobjectaccess WHERE objectid IN ({inList})");
        foreach (var table in new[] { Table, "account", "contact" })
            foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {table}id FROM data.{table} WHERE {table}id IN ({inList})"))
                await kit.Admin.DeleteAsync(table, (Guid)row[0]!);
        await kit.ExecAsync($"DELETE FROM data.audit WHERE objectid IN ({inList})");
    }

    private async Task<Guid> OrganizationIdAsync(CoreScenarioKit kit) => (Guid)(await kit.ScalarAsync("SELECT organizationid FROM data.organization"))!;

    private async Task<bool> OrganizationAuditAsync(CoreScenarioKit kit) =>
        Convert.ToBoolean(await kit.ScalarAsync("SELECT isauditenabled FROM data.organization"), CultureInfo.InvariantCulture);

    private async Task SetOrganizationAuditAsync(CoreScenarioKit kit, bool enabled) =>
        await kit.Admin.UpdateAsync(new Entity("organization", await OrganizationIdAsync(kit)) { ["isauditenabled"] = enabled });

    /// <summary>Runs <paramref name="body"/> with the organization's auditing on, restoring the setting it had in a <c>finally</c>.</summary>
    private async Task WithAuditAsync(CoreScenarioKit kit, Func<Task> body)
    {
        var was = await OrganizationAuditAsync(kit);
        await SetOrganizationAuditAsync(kit, true);
        try
        {
            await body();
        }
        finally
        {
            await SetOrganizationAuditAsync(kit, was);
        }
    }

    /// <summary>
    /// <see cref="WithAuditAsync"/>, then, in a <c>finally</c> (so a failing case leaves nothing behind), the rows of the test's
    /// <paramref name="hundred"/> and the principals it made forgotten.
    /// </summary>
    private async Task AuditedAsync(CoreScenarioKit kit, int hundred, Func<Task> body)
    {
        try
        {
            await WithAuditAsync(kit, body);
        }
        finally
        {
            await ForgetAsync(kit, Hundred(hundred));
            await ForgetPrincipalsAsync(kit);
        }
    }

    /// <summary>A user in the root business unit named <paramref name="name"/> (a fixed name: lookups store it), with
    /// <paramref name="privileges"/>; named <paramref name="role"/> in the goldens.</summary>
    private async Task<Guid> UserAsync(CoreScenarioKit kit, string role, string name, Guid? objectId = null, params (string Privilege, DepthMask Depth)[] privileges)
    {
        var id = await CreateUserAsync(kit.ConnectionString, kit.Cache, await RootBusinessUnitAsync(fx), objectId, userName: name);
        if (privileges.Length > 0) await GrantAsync(fx, id, team: false, privileges);
        kit.Name(id, role);
        _users.Add(id);
        return id;
    }

    /// <summary>An owner team in the root business unit named <paramref name="name"/>, with <paramref name="privileges"/>.</summary>
    private async Task<Guid> TeamAsync(CoreScenarioKit kit, string role, string name, params (string Privilege, DepthMask Depth)[] privileges)
    {
        var id = Guid.NewGuid();
        var bu = await RootBusinessUnitAsync(fx);
        await TestSql.ExecAsync(kit.ConnectionString, $"""
            INSERT INTO data.team (teamid, name, businessunitid, teamtype, isdefault, owningbusinessunit, createdon, modifiedon, statecode, statuscode)
            VALUES (@id, @name, @bu, 0, {TestSql.False}, @bu, {TestSql.Dialect.UtcNow}, {TestSql.Dialect.UtcNow}, 0, 1)
            """, ("@id", id), ("@name", name), ("@bu", bu));
        kit.Cache.Invalidate();
        if (privileges.Length > 0) await GrantAsync(fx, id, team: true, privileges);
        kit.Name(id, role);
        _teams.Add(id);
        return id;
    }

    /// <summary>A role in the root business unit named <paramref name="name"/> with <paramref name="privileges"/>.</summary>
    private async Task<Guid> RoleAsync(CoreScenarioKit kit, string role, string name, params (string Privilege, DepthMask Depth)[] privileges)
    {
        var id = await CreateRoleAsync(kit.ConnectionString, kit.Cache, name, privileges);
        kit.Name(id, role);
        _roles.Add(id);
        return id;
    }

    private readonly List<Guid> _users = [], _teams = [], _roles = [];

    /// <summary>
    /// Removes in SQL the users, teams and roles this test made (with the <c>grant-</c> roles <see cref="GrantAsync"/> gave them, their
    /// role assignments, shares and privileges) and every audit row of them, so nothing of a run stays behind. The users were inserted
    /// in SQL, so they own no queue, mailbox or settings.
    /// </summary>
    private async Task ForgetPrincipalsAsync(CoreScenarioKit kit)
    {
        var principals = _users.Concat(_teams).ToList();
        var all = principals.Concat(_roles).ToList();
        if (all.Count == 0) return;
        var roles = _roles.ToList();
        if (principals.Count > 0)
            foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"""
                SELECT r.roleid FROM data.role r WHERE r.name LIKE 'grant-%' AND (
                    r.roleid IN (SELECT roleid FROM data.systemuserroles WHERE systemuserid IN ({InList(principals)}))
                    OR r.roleid IN (SELECT roleid FROM data.teamroles WHERE teamid IN ({InList(principals)})))
                """))
                roles.Add((Guid)row[0]!);
        var everything = all.Concat(roles).Distinct().ToList();
        await kit.ExecAsync($"DELETE FROM data.audit WHERE objectid IN ({InList(everything)})");
        await kit.ExecAsync($"DELETE FROM data.principalobjectaccess WHERE principalid IN ({InList(everything)})");
        await kit.ExecAsync($"DELETE FROM data.systemuserroles WHERE systemuserid IN ({InList(everything)}) OR roleid IN ({InList(everything)})");
        await kit.ExecAsync($"DELETE FROM data.teamroles WHERE teamid IN ({InList(everything)}) OR roleid IN ({InList(everything)})");
        await kit.ExecAsync($"DELETE FROM data.roleprivileges WHERE roleid IN ({InList(everything)})");
        await kit.ExecAsync($"DELETE FROM data.role WHERE roleid IN ({InList(everything)})");
        await kit.ExecAsync($"DELETE FROM data.team WHERE teamid IN ({InList(everything)})");
        await kit.ExecAsync($"DELETE FROM data.systemuser WHERE systemuserid IN ({InList(everything)})");
        kit.Cache.Invalidate();
    }

    private static string FaultText(Exception ex)
    {
        var inner = ex is AggregateException { InnerException: { } e } ? e : ex;
        return inner.GetType().Name + (inner is XrmdFaultException x
            ? string.Create(CultureInfo.InvariantCulture, $" 0x{x.ErrorCode:X8} {x.HttpStatus}")
            : "") + " " + CoreDump.Quote(inner.Message);
    }

    /// <summary>The audit rows of <paramref name="objects"/>, oldest first: one line each (action, operation, table, record, user and
    /// calling user), then the change data as stored.</summary>
    private static async Task<List<string>> AuditRowsAsync(CoreScenarioKit kit, IEnumerable<Guid> objects)
    {
        var rows = await TestSql.RowsAsync(kit.ConnectionString, $"""
            SELECT action, operation, objecttypecode, objectid, userid, callinguserid, changedata FROM data.audit
            WHERE objectid IN ({InList(objects)}) ORDER BY createdon, auditid
            """);
        return
        [
            .. rows.Select(r => string.Create(CultureInfo.InvariantCulture,
                $"  action {r[0]} operation {r[1]} {r[2]} {r[3]} user {r[4]} calling {r[5]?.ToString() ?? "null"}\n    {r[6]}\n")),
        ];
    }

    /// <summary>
    /// One case: the rows of <paramref name="ids"/> forgotten, <paramref name="arrange"/>, the audit rows of the watched records (the
    /// ids, or <paramref name="watched"/>) deleted, then <paramref name="act"/>; written as <c>{name}: rows {n}</c>, the fault when it
    /// threw, and each audit row it wrote.
    /// </summary>
    private static async Task CaseAsync(CoreScenarioKit kit, StringBuilder file, string name, IReadOnlyList<Guid> ids, Func<Task>? arrange, Func<Task> act,
        Func<IEnumerable<Guid>>? watched = null)
    {
        await ForgetAsync(kit, ids);
        if (arrange is not null) await arrange();
        var objects = (watched?.Invoke() ?? ids).ToList();
        await kit.ExecAsync($"DELETE FROM data.audit WHERE objectid IN ({InList(objects)})");
        string? fault = null;
        try
        {
            await act();
        }
        catch (Exception ex)
        {
            fault = FaultText(ex);
        }
        var rows = await AuditRowsAsync(kit, objects);
        file.Append(CultureInfo.InvariantCulture, $"{name}: rows {rows.Count}\n");
        if (fault is not null) file.Append("  fault: ").Append(fault).Append('\n');
        foreach (var row in rows) file.Append(row);
    }

    /// <summary>A fixed instant (2020-01-02 03:04:05 UTC) as a <see cref="DateTimeKind.Local"/> value: the same instant on every machine.</summary>
    private static DateTime LocalKind(int year, int month, int day, int hour, int minute, int second) =>
        new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc).ToLocalTime();

    /// <summary>The values of Review Focus 1 for a Create (<paramref name="second"/> false) or the other values for an Update.</summary>
    private static Entity Values(Guid id, bool second, Guid account, EntityReference customer, string? name = "f1 row")
    {
        var e = new Entity(Table, id);
        if (name is not null) e["new_name"] = name;
        if (!second)
        {
            e["new_text"] = "alpha";
            e["new_memo"] = "memo one\nline two";
            e["new_whole"] = 42;
            e["new_big"] = 9_000_000_000L;
            e["new_decimal"] = 1.0123456789m;
            e["new_float"] = 3.14159;
            e["new_money"] = new Money(12.34m);
            e["new_flag"] = true;
            e["new_local"] = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            e["new_dateonly"] = new DateTime(2020, 1, 2);
            e["new_tzi"] = new DateTime(2020, 1, 2, 3, 4, 5);
            e["new_choice"] = new OptionSetValue(ChoiceA);
            e["new_choices"] = new OptionSetValueCollection([new OptionSetValue(ChoiceC), new OptionSetValue(ChoiceA)]);
            e[AccountLookup] = new EntityReference("account", account) { Name = "a name the caller gave" };
            e[CustomerLookup] = customer;
            e["new_quiet"] = "quiet";
            e["new_secret"] = "secret one";
        }
        else
        {
            e["new_text"] = "beta";
            e["new_memo"] = "memo two";
            e["new_whole"] = -7;
            e["new_big"] = 7L;
            e["new_decimal"] = -0.0000000001m;
            e["new_float"] = -2.5;
            e["new_money"] = new Money(0.01m);
            e["new_flag"] = false;
            e["new_local"] = LocalKind(2021, 12, 31, 23, 59, 59);
            e["new_dateonly"] = new DateTime(2021, 12, 31);
            e["new_tzi"] = new DateTime(2021, 12, 31, 23, 59, 59);
            e["new_choice"] = new OptionSetValue(ChoiceB);
            e["new_choices"] = new OptionSetValueCollection([new OptionSetValue(ChoiceB)]);
            e[AccountLookup] = new EntityReference("account", account);
            e[CustomerLookup] = customer;
            e["new_quiet"] = "quiet two";
            e["new_secret"] = "secret two";
        }
        return e;
    }

    private static readonly string[] Columns =
    [
        "new_text", "new_memo", "new_whole", "new_big", "new_decimal", "new_float", "new_money", "new_flag", "new_local", "new_dateonly",
        "new_tzi", "new_choice", "new_choices", AccountLookup, CustomerLookup, "new_quiet", "new_secret",
    ];

    private static Task<Guid> AccountAsync(CoreScenarioKit kit, Guid id, string name) =>
        kit.Admin.CreateAsync(new Entity("account", id) { ["name"] = name });

    private static Task<Guid> ContactAsync(CoreScenarioKit kit, Guid id, string name) =>
        kit.Admin.CreateAsync(new Entity("contact", id) { ["lastname"] = name });

    /// <summary>Starts the kit on the shared organization with the table made and the base currency and the privileges of the table named.</summary>
    private async Task<CoreScenarioKit> StartAsync()
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTableAsync(kit);
        if (await kit.ScalarAsync("SELECT basecurrencyid FROM data.organization") is Guid currency) kit.Name(currency, "base currency");
        foreach (var privilege in Privileges) kit.Name(PrivilegeNames.IdOf(privilege), privilege);
        return kit;
    }

    private static readonly string[] Privileges =
    [
        "prvCreatenew_f1audited", "prvReadnew_f1audited", "prvWritenew_f1audited", "prvDeletenew_f1audited", "prvAppendnew_f1audited",
        "prvAppendTonew_f1audited", "prvAssignnew_f1audited", "prvSharenew_f1audited",
    ];

    // ---- Web API ------------------------------------------------------------------------------------------------------------

    private async Task<(int Status, string Body)> SendAsync(HttpMethod method, string path, string? json = null, Guid? objectId = null)
    {
        using var request = new HttpRequestMessage(method, Api + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(objectId ?? fx.AdminObjectId, fx.BaseUrl));
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await fx.Client.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>A JSON body as returned, re-written compact with its members in order; dates from 2024 on are <c>{date}</c>, etags <c>{etag}</c>.</summary>
    private static string Json(string body)
    {
        string text;
        try
        {
            text = JsonNode.Parse(body)!.ToJsonString(Relaxed);
        }
        catch (JsonException)
        {
            text = body;
        }
        text = IsoDate.Replace(text, m => int.Parse(m.Value[..4], CultureInfo.InvariantCulture) >= CoreDump.FixedDateYear ? "{date}" : m.Value);
        return ETag.Replace(text, "{etag}");
    }

    // ---- Step 2: the attribute changes ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Attribute_changes_are_todays()
    {
        await using var kit = await StartAsync();
        var file = new StringBuilder();
        var next = 100;
        Guid Next(string role)
        {
            var id = Fixed(next++);
            kit.Name(id, role);
            return id;
        }

        await ForgetAsync(kit, Hundred(1));
        await AuditedAsync(kit, 1, async () =>
        {
            var admin = kit.Admin;
            var assignee = await UserAsync(kit, "assignee", "f1 assignee");
            await AssignRoleAsync(fx, assignee, StandardRoles.SystemAdministrator);
            var impersonated = await UserAsync(kit, "impersonated", "f1 impersonated");
            await AssignRoleAsync(fx, impersonated, StandardRoles.SystemAdministrator);

            // Each case arranges its own row and the records its lookups name.
            async Task<(Guid Row, Guid Account, Guid Other, Guid Contact)> FullRowAsync(string label, bool withValues = true)
            {
                var row = Next(label + " row");
                var account = Next(label + " account");
                var other = Next(label + " other account");
                var contact = Next(label + " contact");
                await ForgetAsync(kit, [row, account, other, contact]);
                await AccountAsync(kit, account, label + " account");
                await AccountAsync(kit, other, label + " other account");
                await ContactAsync(kit, contact, label + " contact");
                if (withValues) await admin.CreateAsync(Values(row, false, account, new EntityReference("contact", contact)));
                else await admin.CreateAsync(new Entity(Table, row) { ["new_name"] = label });
                return (row, account, other, contact);
            }

            // Create, Update, Delete, Assign, SetState of new_f1audited with every value (Review Focus 1).
            {
                var row = Next("create row");
                var account = Next("create account");
                var contact = Next("create contact");
                await CaseAsync(kit, file, "create f1 every value", [row, account, contact],
                    async () =>
                    {
                        await AccountAsync(kit, account, "create account");
                        await ContactAsync(kit, contact, "create contact");
                    },
                    () => admin.CreateAsync(Values(row, false, account, new EntityReference("contact", contact) { Name = "another name" })),
                    () => [row]);
            }
            {
                (Guid row, Guid account, Guid other, Guid contact) = (default, default, default, default);
                await CaseAsync(kit, file, "update f1 every value", [],
                    async () => (row, account, other, contact) = await FullRowAsync("update"),
                    () => admin.UpdateAsync(Values(row, true, other, new EntityReference("account", account), name: null)),
                    () => [row]);
            }
            {
                Guid row = default;
                await CaseAsync(kit, file, "update f1 every value cleared", [],
                    async () => row = (await FullRowAsync("clear")).Row,
                    () =>
                    {
                        var e = new Entity(Table, row);
                        foreach (var column in Columns) e[column] = null;
                        return admin.UpdateAsync(e);
                    },
                    () => [row]);
            }
            foreach (var (label, text) in new[]
                     {
                         ("memo of 5000", new string('x', 5000)),
                         ("memo of 5001", new string('y', 4999) + "zw"),
                         ("memo cut inside a surrogate pair", new string('z', 4999) + "\U0001F600" + "tail"),
                     })
            {
                Guid row = default;
                await CaseAsync(kit, file, "update f1 " + label, [],
                    async () => row = (await FullRowAsync(label, withValues: false)).Row,
                    () => admin.UpdateAsync(new Entity(Table, row) { ["new_memo"] = text }),
                    () => [row]);
            }
            {
                Guid row = default;
                await CaseAsync(kit, file, "delete f1 every value", [],
                    async () => row = (await FullRowAsync("delete")).Row,
                    () => admin.DeleteAsync(Table, row),
                    () => [row]);
            }
            {
                Guid row = default;
                await CaseAsync(kit, file, "assign f1", [],
                    async () => row = (await FullRowAsync("assign")).Row,
                    () => admin.ExecuteAsync(new AssignRequest { Target = new EntityReference(Table, row), Assignee = new EntityReference("systemuser", assignee) { Name = "a caller's name" } }),
                    () => [row]);
            }
            {
                Guid row = default;
                await CaseAsync(kit, file, "setstate f1", [],
                    async () => row = (await FullRowAsync("setstate")).Row,
                    () => admin.ExecuteAsync(new SetStateRequest
                    {
                        EntityMoniker = new EntityReference(Table, row), State = new OptionSetValue(1), Status = new OptionSetValue(2),
                    }),
                    () => [row]);
            }
            {
                Guid row = default;
                await CaseAsync(kit, file, "update f1 statecode and statuscode", [],
                    async () => row = (await FullRowAsync("state update")).Row,
                    () => admin.UpdateAsync(new Entity(Table, row) { ["statecode"] = new OptionSetValue(1), ["statuscode"] = new OptionSetValue(2) }),
                    () => [row]);
            }
            {
                Guid row = default;
                await CaseAsync(kit, file, "update f1 by an impersonating caller", [],
                    async () => row = (await FullRowAsync("impersonated")).Row,
                    () => TestServices.NewOrganizationService(fx.App.Services, fx.AdminObjectId, callerId: impersonated)
                        .UpdateAsync(new Entity(Table, row) { ["new_text"] = "by another" }),
                    () => [row]);
            }

            // account: Create, Update, Delete, Assign, SetState.
            {
                var row = Next("account row");
                var parent = Next("account parent");
                var other = Next("account other parent");
                var contact = Next("account contact");
                await CaseAsync(kit, file, "create account", [row, parent, other, contact],
                    async () =>
                    {
                        await AccountAsync(kit, parent, "account parent");
                        await AccountAsync(kit, other, "account other parent");
                        await ContactAsync(kit, contact, "account contact");
                    },
                    () => admin.CreateAsync(new Entity("account", row)
                    {
                        ["name"] = "f1 account", ["accountnumber"] = "F1-001", ["telephone1"] = "555-0100", ["emailaddress1"] = "f1@example.com",
                        ["websiteurl"] = "https://example.com/f1", ["address1_line1"] = "1 First Street", ["address1_city"] = "Springfield",
                        ["address1_postalcode"] = "12345", ["address1_country"] = "Utopia",
                        ["parentaccountid"] = new EntityReference("account", parent) { Name = "caller's name" },
                        ["primarycontactid"] = new EntityReference("contact", contact),
                    }),
                    () => [row]);
                await CaseAsync(kit, file, "update account", [],
                    null,
                    () => admin.UpdateAsync(new Entity("account", row)
                    {
                        ["name"] = "f1 account renamed", ["telephone1"] = null, ["address1_city"] = "Shelbyville",
                        ["parentaccountid"] = new EntityReference("account", other), ["primarycontactid"] = null,
                    }),
                    () => [row]);
                await CaseAsync(kit, file, "assign account", [],
                    null,
                    () => admin.ExecuteAsync(new AssignRequest { Target = new EntityReference("account", row), Assignee = new EntityReference("systemuser", assignee) }),
                    () => [row]);
                await CaseAsync(kit, file, "setstate account", [],
                    null,
                    () => admin.ExecuteAsync(new SetStateRequest
                    {
                        EntityMoniker = new EntityReference("account", row), State = new OptionSetValue(1), Status = new OptionSetValue(2),
                    }),
                    () => [row]);
                await CaseAsync(kit, file, "delete account", [],
                    null,
                    () => admin.DeleteAsync("account", row),
                    () => [row]);
            }

            // The no-change rules (Review Focus 2).
            {
                Guid row = default, account = default, contact = default;
                await CaseAsync(kit, file, "update f1 with the stored values", [],
                    async () => (row, account, _, contact) = await FullRowAsync("same"),
                    () => admin.UpdateAsync(Values(row, false, account, new EntityReference("contact", contact))),
                    () => [row]);
            }
            {
                Guid row = default, account = default;
                await CaseAsync(kit, file, "update f1 lookup by the same id with another name", [],
                    async () => (row, account, _, _) = await FullRowAsync("lookup name"),
                    () => admin.UpdateAsync(new Entity(Table, row) { [AccountLookup] = new EntityReference("account", account) { Name = "another name" } }),
                    () => [row]);
            }
            {
                Guid row = default;
                await CaseAsync(kit, file, "update f1 choices in another order", [],
                    async () => row = (await FullRowAsync("choices order")).Row,
                    () => admin.UpdateAsync(new Entity(Table, row)
                    {
                        ["new_choices"] = new OptionSetValueCollection([new OptionSetValue(ChoiceA), new OptionSetValue(ChoiceC)]),
                    }),
                    () => [row]);
            }
            {
                Guid row = default;
                await CaseAsync(kit, file, "update f1 currency 1.0 against 1.00", [],
                    async () =>
                    {
                        row = (await FullRowAsync("money scale")).Row;
                        await admin.UpdateAsync(new Entity(Table, row) { ["new_money"] = new Money(1.00m) });
                        await kit.ExecAsync($"DELETE FROM data.audit WHERE objectid = '{row}'");
                    },
                    () => admin.UpdateAsync(new Entity(Table, row) { ["new_money"] = new Money(1.0m) }),
                    () => [row]);
            }
            {
                Guid row = default;
                await CaseAsync(kit, file, "update f1 unaudited column only", [],
                    async () => row = (await FullRowAsync("quiet")).Row,
                    () => admin.UpdateAsync(new Entity(Table, row) { ["new_quiet"] = "quiet changed" }),
                    () => [row]);
            }
            {
                Guid row = default;
                await CaseAsync(kit, file, "update f1 image column only", [],
                    async () => row = (await FullRowAsync("image")).Row,
                    () => admin.UpdateAsync(new Entity(Table, row) { ["new_pic"] = RowKit.ImageBytes }),
                    () => [row]);
            }
            {
                Guid row = default;
                await CaseAsync(kit, file, "upload f1 file column only", [],
                    async () => row = (await FullRowAsync("file")).Row,
                    async () =>
                    {
                        var token = ((InitializeFileBlocksUploadResponse)await admin.ExecuteAsync(new InitializeFileBlocksUploadRequest
                        {
                            Target = new EntityReference(Table, row), FileAttributeName = "new_doc", FileName = "a.txt",
                        })).FileContinuationToken;
                        await admin.ExecuteAsync(new UploadBlockRequest { FileContinuationToken = token, BlockId = CoreScenarioKit.BlockId, BlockData = [1, 2, 3] });
                        await admin.ExecuteAsync(new CommitFileBlocksUploadRequest
                        {
                            FileContinuationToken = token, BlockList = [CoreScenarioKit.BlockId], FileName = "a.txt", MimeType = "text/plain",
                        });
                    },
                    () => [row]);
            }
            {
                Guid row = default;
                await CaseAsync(kit, file, "update f1 with the organization's auditing off", [],
                    async () => row = (await FullRowAsync("organization off")).Row,
                    async () =>
                    {
                        await SetOrganizationAuditAsync(kit, false);
                        try
                        {
                            await admin.UpdateAsync(new Entity(Table, row) { ["new_text"] = "organization off" });
                        }
                        finally
                        {
                            await SetOrganizationAuditAsync(kit, true);
                        }
                    },
                    () => [row]);
            }
            {
                Guid row = default;
                await CaseAsync(kit, file, "update f1 with the table's auditing off", [],
                    async () => row = (await FullRowAsync("table off")).Row,
                    async () =>
                    {
                        await admin.ExecuteAsync(new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = Table, IsAuditEnabled = new BooleanManagedProperty(false) } });
                        try
                        {
                            await admin.UpdateAsync(new Entity(Table, row) { ["new_text"] = "table off" });
                        }
                        finally
                        {
                            await admin.ExecuteAsync(new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = Table, IsAuditEnabled = new BooleanManagedProperty(true) } });
                        }
                    },
                    () => [row]);
            }
            {
                Guid row = default;
                await CaseAsync(kit, file, "update f1 with the column's auditing off", [],
                    async () => row = (await FullRowAsync("column off")).Row,
                    async () =>
                    {
                        await admin.ExecuteAsync(new UpdateAttributeRequest
                        {
                            EntityName = Table,
                            Attribute = new StringAttributeMetadata { LogicalName = "new_text", IsAuditEnabled = new BooleanManagedProperty(false) },
                        });
                        try
                        {
                            await admin.UpdateAsync(new Entity(Table, row) { ["new_text"] = "column off", ["new_whole"] = 43 });
                        }
                        finally
                        {
                            await admin.ExecuteAsync(new UpdateAttributeRequest
                            {
                                EntityName = Table,
                                Attribute = new StringAttributeMetadata { LogicalName = "new_text", IsAuditEnabled = new BooleanManagedProperty(true) },
                            });
                        }
                    },
                    () => [row]);
            }

            // The Web API control of Decision 6: the same values through the other entry.
            {
                var row = Next("webapi row");
                var account = Next("webapi account");
                var other = Next("webapi other account");
                var contact = Next("webapi contact");
                var set = kit.Store.GetTable(Table)!.EntitySetName;
                await CaseAsync(kit, file, "webapi create f1", [row, account, other, contact],
                    async () =>
                    {
                        await AccountAsync(kit, account, "webapi account");
                        await AccountAsync(kit, other, "webapi other account");
                        await ContactAsync(kit, contact, "webapi contact");
                    },
                    async () =>
                    {
                        var (status, body) = await SendAsync(HttpMethod.Post, set!, $$"""
                            {"{{TableId}}":"{{row}}","new_name":"f1 row","new_text":"alpha","new_memo":"memo one\nline two","new_whole":42,
                             "new_big":9000000000,"new_decimal":1.0123456789,"new_float":3.14159,"new_money":12.34,"new_flag":true,
                             "new_local":"2020-01-02T03:04:05Z","new_dateonly":"2020-01-02","new_tzi":"2020-01-02T03:04:05",
                             "new_choice":{{ChoiceA}},"new_choices":"{{ChoiceC}},{{ChoiceA}}","new_quiet":"quiet","new_secret":"secret one",
                             "{{AccountLookup}}@odata.bind":"/accounts({{account}})","{{CustomerLookup}}_contact@odata.bind":"/contacts({{contact}})"}
                            """);
                        if (status >= 300) throw new InvalidOperationException($"{status} {body}");
                    },
                    () => [row]);
                await CaseAsync(kit, file, "webapi update f1", [],
                    null,
                    async () =>
                    {
                        var (status, body) = await SendAsync(HttpMethod.Patch, $"{set}({row})", $$"""
                            {"new_text":"beta","new_memo":"memo two","new_whole":-7,"new_big":7,"new_decimal":-0.0000000001,"new_float":-2.5,
                             "new_money":0.01,"new_flag":false,"new_local":"2021-12-31T23:59:59Z","new_dateonly":"2021-12-31",
                             "new_tzi":"2021-12-31T23:59:59","new_choice":{{ChoiceB}},"new_choices":"{{ChoiceB}}","new_quiet":"quiet two",
                             "new_secret":"secret two","{{AccountLookup}}@odata.bind":"/accounts({{other}})",
                             "{{CustomerLookup}}_account@odata.bind":"/accounts({{account}})"}
                            """);
                        if (status >= 300) throw new InvalidOperationException($"{status} {body}");
                    },
                    () => [row]);
            }
        });

        CoreDump.AssertGolden("changedata.txt", kit.Normalize(file.ToString(), keepFixedDates: true), Golden);
    }

    // ---- Step 2: the events -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Event_changes_are_todays()
    {
        await using var kit = await StartAsync();
        var file = new StringBuilder();
        var next = 200;
        Guid Next(string role)
        {
            var id = Fixed(next++);
            kit.Name(id, role);
            return id;
        }

        await ForgetAsync(kit, Hundred(2));
        await AuditedAsync(kit, 2, async () =>
        {
            var admin = kit.Admin;
            const AccessRights Read = AccessRights.ReadAccess;
            EntityReference Row(Guid id) => new(Table, id) { Name = "a row name the caller gave" };
            EntityReference Account(Guid id) => new("account", id) { Name = "an account name the caller gave" };
            EntityReference UserRef(Guid id) => new("systemuser", id) { Name = "a user name the caller gave" };
            EntityReference TeamRef(Guid id) => new("team", id) { Name = "a team name the caller gave" };
            EntityReference RoleRef(Guid id) => new("role", id) { Name = "a role name the caller gave" };
            AssociateRequest Associate(string relationship, EntityReference target, params EntityReference[] related) =>
                new() { Target = target, Relationship = new Relationship(relationship), RelatedEntities = [.. related] };
            DisassociateRequest Disassociate(string relationship, EntityReference target, params EntityReference[] related) =>
                new() { Target = target, Relationship = new Relationship(relationship), RelatedEntities = [.. related] };
            async Task<Guid> RowAsync(Guid id, string name) => await admin.CreateAsync(new Entity(Table, id) { ["new_name"] = name });
            Task GrantAsync(Guid row, EntityReference principal, AccessRights rights) => admin.ExecuteAsync(new GrantAccessRequest
            {
                Target = Row(row), PrincipalAccess = new PrincipalAccess { Principal = principal, AccessMask = rights },
            });

            // Associate and Disassociate on the custom N:N (references with a Name).
            {
                var row = Next("nn row");
                var a1 = Next("nn account 1");
                var a2 = Next("nn account 2");
                await CaseAsync(kit, file, "associate new_f1audited_account from the row", [row, a1, a2],
                    async () =>
                    {
                        await RowAsync(row, "nn row");
                        await AccountAsync(kit, a1, "nn account 1");
                        await AccountAsync(kit, a2, "nn account 2");
                    },
                    () => admin.ExecuteAsync(Associate(Many, Row(row), Account(a1), Account(a2))));
                await CaseAsync(kit, file, "associate new_f1audited_account again", [],
                    null,
                    () => admin.ExecuteAsync(Associate(Many, Row(row), Account(a1))),
                    () => [row, a1, a2]);
                await CaseAsync(kit, file, "disassociate new_f1audited_account from the row", [],
                    null,
                    () => admin.ExecuteAsync(Disassociate(Many, Row(row), Account(a1), Account(a2))),
                    () => [row, a1, a2]);
                await CaseAsync(kit, file, "disassociate new_f1audited_account again", [],
                    null,
                    () => admin.ExecuteAsync(Disassociate(Many, Row(row), Account(a1))),
                    () => [row, a1, a2]);
                await CaseAsync(kit, file, "associate new_f1audited_account from the account", [],
                    null,
                    () => admin.ExecuteAsync(Associate(Many, Account(a2), Row(row))),
                    () => [row, a1, a2]);
            }

            // Role assignment and removal for a user and a team, from either side.
            {
                var user = await UserAsync(kit, "role user", "f1 role user");
                var team = await TeamAsync(kit, "role team", "f1 role team");
                var role = await RoleAsync(kit, "assigned role", "f1 assigned role");
                async Task RoleCaseAsync(string name, OrganizationRequest request) =>
                    await CaseAsync(kit, file, name, [], null, () => admin.ExecuteAsync(request), () => [user, team, role]);
                await RoleCaseAsync("assign a role to a user", Associate(SystemUserRoles, UserRef(user), RoleRef(role)));
                await RoleCaseAsync("remove a role from a user", Disassociate(SystemUserRoles, UserRef(user), RoleRef(role)));
                await RoleCaseAsync("assign a role to a team", Associate(TeamRoles, TeamRef(team), RoleRef(role)));
                await RoleCaseAsync("remove a role from a team", Disassociate(TeamRoles, TeamRef(team), RoleRef(role)));
                await RoleCaseAsync("assign a user to a role from the role", Associate(SystemUserRoles, RoleRef(role), UserRef(user)));
                await RoleCaseAsync("assign a team to a role from the role", Associate(TeamRoles, RoleRef(role), TeamRef(team)));
                await RoleCaseAsync("remove a user from a role from the role", Disassociate(SystemUserRoles, RoleRef(role), UserRef(user)));
            }

            // GrantAccess, ModifyAccess and RevokeAccess to a user and a team, with combined masks.
            {
                var user = await UserAsync(kit, "share user", "f1 share user", null, ("prvReadnew_f1audited", DepthMask.Basic));
                var team = await TeamAsync(kit, "share team", "f1 share team", ("prvReadnew_f1audited", DepthMask.Basic));
                async Task ShareCaseAsync(string name, Func<Guid, Task>? arrange, Func<Guid, Task> act)
                {
                    var row = Next(name + " row");
                    await CaseAsync(kit, file, name, [row],
                        async () =>
                        {
                            await RowAsync(row, name);
                            if (arrange is not null) await arrange(row);
                        },
                        () => act(row));
                }
                await ShareCaseAsync("grant to a user", null,
                    row => GrantAsync(row, UserRef(user), Read | AccessRights.WriteAccess | AccessRights.AppendAccess | AccessRights.AppendToAccess));
                await ShareCaseAsync("grant to a user who has a share", row => GrantAsync(row, UserRef(user), Read),
                    row => GrantAsync(row, UserRef(user), AccessRights.WriteAccess | AccessRights.ShareAccess));
                await ShareCaseAsync("modify a user's share", row => GrantAsync(row, UserRef(user), Read),
                    row => admin.ExecuteAsync(new ModifyAccessRequest
                    {
                        Target = Row(row),
                        PrincipalAccess = new PrincipalAccess
                        {
                            Principal = UserRef(user),
                            AccessMask = Read | AccessRights.WriteAccess | AccessRights.DeleteAccess | AccessRights.AssignAccess | AccessRights.ShareAccess,
                        },
                    }));
                await ShareCaseAsync("modify without a share", null,
                    row => admin.ExecuteAsync(new ModifyAccessRequest
                    {
                        Target = Row(row), PrincipalAccess = new PrincipalAccess { Principal = UserRef(user), AccessMask = Read | AccessRights.AppendToAccess },
                    }));
                await ShareCaseAsync("revoke a user's share", row => GrantAsync(row, UserRef(user), Read | AccessRights.WriteAccess),
                    row => admin.ExecuteAsync(new RevokeAccessRequest { Target = Row(row), Revokee = UserRef(user) }));
                await ShareCaseAsync("grant to a team", null,
                    row => GrantAsync(row, TeamRef(team), Read | AccessRights.AppendToAccess));
                await ShareCaseAsync("modify a team's share", row => GrantAsync(row, TeamRef(team), Read | AccessRights.AppendToAccess),
                    row => admin.ExecuteAsync(new ModifyAccessRequest
                    {
                        Target = Row(row),
                        PrincipalAccess = new PrincipalAccess { Principal = TeamRef(team), AccessMask = Read | AccessRights.AppendAccess | AccessRights.ShareAccess },
                    }));
                await ShareCaseAsync("revoke a team's share", row => GrantAsync(row, TeamRef(team), Read | AccessRights.AppendToAccess),
                    row => admin.ExecuteAsync(new RevokeAccessRequest { Target = Row(row), Revokee = TeamRef(team) }));
                await ShareCaseAsync("revoke without a share", null,
                    row => admin.ExecuteAsync(new RevokeAccessRequest { Target = Row(row), Revokee = UserRef(user) }));
                await ShareCaseAsync("grant the rights a user has", row => GrantAsync(row, UserRef(user), Read),
                    row => GrantAsync(row, UserRef(user), Read));
            }

            // AddPrivilegesRole, ReplacePrivilegesRole and RemovePrivilegeRole at each depth (the role's business unit in each grant).
            // The grants are stored in the order the database sorts their privilege ids, which differs between SQL Server and
            // PostgreSQL (see the README): each case uses privileges that both engines sort alike (Read, Append, Delete; Read,
            // AppendTo, Create), so the file is the same on both.
            {
                async Task PrivilegeCaseAsync(string name, (string Privilege, DepthMask Depth)[] arranged, Func<Guid, OrganizationRequest> request)
                {
                    var role = await RoleAsync(kit, name + " role", "f1 " + name, arranged);
                    await CaseAsync(kit, file, name, [], null, () => admin.ExecuteAsync(request(role)), () => [role]);
                }
                RolePrivilege P(string name, PrivilegeDepth depth) => new() { PrivilegeName = name, Depth = depth };
                var read = ("prvReadnew_f1audited", DepthMask.Basic);
                foreach (var depth in new[] { PrivilegeDepth.Basic, PrivilegeDepth.Local, PrivilegeDepth.Deep, PrivilegeDepth.Global })
                    await PrivilegeCaseAsync("add a privilege at " + depth, [read],
                        role => new AddPrivilegesRoleRequest { RoleId = role, Privileges = [P("prvAppendnew_f1audited", depth)] });
                await PrivilegeCaseAsync("add privileges at three depths", [],
                    role => new AddPrivilegesRoleRequest
                    {
                        RoleId = role,
                        Privileges =
                        [
                            P("prvDeletenew_f1audited", PrivilegeDepth.Global), P("prvReadnew_f1audited", PrivilegeDepth.Basic),
                            P("prvAppendnew_f1audited", PrivilegeDepth.Local),
                        ],
                    });
                await PrivilegeCaseAsync("add a privilege at another depth", [read],
                    role => new AddPrivilegesRoleRequest { RoleId = role, Privileges = [P("prvReadnew_f1audited", PrivilegeDepth.Global)] });
                await PrivilegeCaseAsync("add a privilege the role has", [read],
                    role => new AddPrivilegesRoleRequest { RoleId = role, Privileges = [P("prvReadnew_f1audited", PrivilegeDepth.Basic)] });
                await PrivilegeCaseAsync("replace privileges", [read, ("prvAppendnew_f1audited", DepthMask.Local)],
                    role => new ReplacePrivilegesRoleRequest
                    {
                        RoleId = role,
                        Privileges =
                        [
                            P("prvCreatenew_f1audited", PrivilegeDepth.Global), P("prvReadnew_f1audited", PrivilegeDepth.Local),
                            P("prvAppendTonew_f1audited", PrivilegeDepth.Deep),
                        ],
                    });
                await PrivilegeCaseAsync("replace privileges with the same", [read],
                    role => new ReplacePrivilegesRoleRequest { RoleId = role, Privileges = [P("prvReadnew_f1audited", PrivilegeDepth.Basic)] });
                await PrivilegeCaseAsync("remove a privilege",
                    [("prvReadnew_f1audited", DepthMask.Deep), ("prvAppendnew_f1audited", DepthMask.Local), ("prvDeletenew_f1audited", DepthMask.Global)],
                    role => new RemovePrivilegeRoleRequest { RoleId = role, PrivilegeId = PrivilegeNames.IdOf("prvAppendnew_f1audited") });
                await PrivilegeCaseAsync("remove a privilege the role lacks", [read],
                    role => new RemovePrivilegeRoleRequest { RoleId = role, PrivilegeId = PrivilegeNames.IdOf("prvWritenew_f1audited") });
            }
        });

        CoreDump.AssertGolden("events.txt", kit.Normalize(file.ToString(), keepFixedDates: true), Golden);
    }

    // ---- Step 2: the audit answers ------------------------------------------------------------------------------------------

    /// <summary>The golden text of an audit answer: <c>createdon</c> (the time of the write) taken out of each audit record first.</summary>
    private static string Answer(string label, object? value)
    {
        IEnumerable<AuditDetail> details = value switch
        {
            AuditDetail d => [d],
            AuditDetailCollection c => c.AuditDetails,
            _ => [],
        };
        foreach (var detail in details)
        {
            detail.AuditRecord?.Attributes.Remove("createdon");
            detail.AuditRecord?.FormattedValues.Remove("createdon");
        }
        return CoreDump.ValueText(label, value, byName: true, fixedDates: true);
    }

    [Fact]
    public async Task Audit_reads_are_todays()
    {
        await using var kit = await StartAsync();
        var file = new StringBuilder();
        var account = Fixed(301);
        var other = Fixed(302);
        var contact = Fixed(303);
        var row = Fixed(304);
        var deleted = Fixed(305);
        var gone = Fixed(306);
        kit.Name(account, "account");
        kit.Name(other, "other account");
        kit.Name(contact, "contact");
        kit.Name(row, "row");
        kit.Name(deleted, "deleted row");
        kit.Name(gone, "row of a deleted column");
        var admin = kit.Admin;
        var set = kit.Store.GetTable(Table)!.EntitySetName;

        async Task DropGoneAsync()
        {
            if (kit.Store.GetTable(Table)!.Attributes!.Any(a => a.LogicalName == Gone))
                await admin.ExecuteAsync(new DeleteAttributeRequest { EntityLogicalName = Table, LogicalName = Gone });
        }

        await ForgetAsync(kit, Hundred(3));
        await DropGoneAsync();
        var readerObject = Guid.NewGuid();
        kit.Name(readerObject, "reader aad");
        Guid role = default;
        try
        {
            await WithAuditAsync(kit, async () =>
            {
                // The writes of the first two tests, on one row. Each write's audit row is given a createdon of its own, one second after
                // the previous write's, so the order of the history is the order of the writes whatever the clock did.
                var assignee = await UserAsync(kit, "assignee", "f1 assignee");
                await AssignRoleAsync(fx, assignee, StandardRoles.SystemAdministrator);
                var sharer = await UserAsync(kit, "share user", "f1 share user", null, ("prvReadnew_f1audited", DepthMask.Basic));
                var reader = await UserAsync(kit, "reader", "f1 reader", readerObject, ("prvReadnew_f1audited", DepthMask.Global),
                    (PrivilegeNames.ReadAuditSummary, DepthMask.Global), (PrivilegeNames.ReadRecordAuditHistory, DepthMask.Global));
                role = await RoleAsync(kit, "role", "f1 reads role", ("prvReadnew_f1audited", DepthMask.Basic));
                var stamped = new HashSet<Guid>();
                var start = DateTime.UtcNow.AddHours(-1);
                async Task StepAsync(Func<Task> write)
                {
                    await write();
                    var fresh = (await TestSql.RowsAsync(kit.ConnectionString,
                            $"SELECT auditid FROM data.audit WHERE objectid IN ({InList([row, deleted, gone, role])})"))
                        .Select(r => (Guid)r[0]!).Where(id => !stamped.Contains(id)).ToList();
                    fresh.Should().HaveCountLessThanOrEqualTo(1, "each write of the arrangement writes at most one audit row on the watched records");
                    foreach (var id in fresh)
                    {
                        stamped.Add(id);
                        var at = start.AddSeconds(stamped.Count).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                        await kit.ExecAsync($"UPDATE data.audit SET createdon = '{at}' WHERE auditid = '{id}'");
                    }
                }
                await AccountAsync(kit, account, "reads account");
                await AccountAsync(kit, other, "reads other account");
                await ContactAsync(kit, contact, "reads contact");
                await StepAsync(() => admin.CreateAsync(Values(row, false, account, new EntityReference("contact", contact))));
                await StepAsync(() => admin.UpdateAsync(Values(row, true, other, new EntityReference("account", account), name: null)));
                await StepAsync(() => admin.ExecuteAsync(new AssignRequest { Target = new EntityReference(Table, row), Assignee = new EntityReference("systemuser", assignee) }));
                await StepAsync(() => admin.ExecuteAsync(new SetStateRequest
                {
                    EntityMoniker = new EntityReference(Table, row), State = new OptionSetValue(1), Status = new OptionSetValue(2),
                }));
                await StepAsync(() => admin.ExecuteAsync(new AssociateRequest
                {
                    Target = new EntityReference(Table, row), Relationship = new Relationship(Many), RelatedEntities = [new EntityReference("account", account) { Name = "caller" }],
                }));
                await StepAsync(() => admin.ExecuteAsync(new GrantAccessRequest
                {
                    Target = new EntityReference(Table, row),
                    PrincipalAccess = new PrincipalAccess { Principal = new EntityReference("systemuser", sharer), AccessMask = AccessRights.ReadAccess | AccessRights.WriteAccess },
                }));
                await StepAsync(() => admin.ExecuteAsync(new RevokeAccessRequest { Target = new EntityReference(Table, row), Revokee = new EntityReference("systemuser", sharer) }));
                await StepAsync(() => admin.ExecuteAsync(new AddPrivilegesRoleRequest
                {
                    RoleId = role, Privileges = [new RolePrivilege { PrivilegeName = "prvAppendnew_f1audited", Depth = PrivilegeDepth.Deep }],
                }));
                await StepAsync(() => admin.CreateAsync(Values(deleted, false, account, new EntityReference("contact", contact), name: "deleted row")));
                await StepAsync(() => admin.DeleteAsync(Table, deleted));

                // A column created, written and deleted.
                await admin.ExecuteAsync(new CreateAttributeRequest
                {
                    EntityName = Table, Attribute = new StringAttributeMetadata { LogicalName = Gone, SchemaName = "new_F1Gone", MaxLength = 100, DisplayName = Label("Gone") },
                });
                await StepAsync(() => admin.CreateAsync(new Entity(Table, gone) { ["new_name"] = "gone row", [Gone] = "gone one" }));
                await StepAsync(() => admin.UpdateAsync(new Entity(Table, gone) { ["new_text"] = "kept", [Gone] = "gone two" }));
                await DropGoneAsync();

                // Every audit row by role, oldest first; its transaction too.
                var rows = await TestSql.RowsAsync(kit.ConnectionString, $"""
                    SELECT auditid, transactionid FROM data.audit WHERE objectid IN ({InList([row, deleted, gone, role])}) ORDER BY createdon, auditid
                    """);
                for (var i = 0; i < rows.Count; i++)
                {
                    kit.Name((Guid)rows[i][0]!, "audit " + (i + 1));
                    if (rows[i][1] is Guid tx) kit.Name(tx, "transaction " + (i + 1));
                }

                // RetrieveAuditDetails of each row, through the service.
                foreach (var (i, audit) in rows.Select((r, i) => (i + 1, (Guid)r[0]!)))
                {
                    var answer = (RetrieveAuditDetailsResponse)await admin.ExecuteAsync(new RetrieveAuditDetailsRequest { AuditId = audit });
                    file.Append(CultureInfo.InvariantCulture, $"RetrieveAuditDetails audit {i}:\n").Append(Answer("AuditDetail", answer.AuditDetail));
                }

                // RetrieveRecordChangeHistory: two pages, the cookie, the total count.
                var first = ((RetrieveRecordChangeHistoryResponse)await admin.ExecuteAsync(new RetrieveRecordChangeHistoryRequest
                {
                    Target = new EntityReference(Table, row), PagingInfo = new PagingInfo { PageNumber = 1, Count = 4, ReturnTotalRecordCount = true },
                })).AuditDetailCollection;
                file.Append("RetrieveRecordChangeHistory row page 1 of 4:\n").Append(Answer("AuditDetailCollection", first));
                var second = ((RetrieveRecordChangeHistoryResponse)await admin.ExecuteAsync(new RetrieveRecordChangeHistoryRequest
                {
                    Target = new EntityReference(Table, row), PagingInfo = new PagingInfo { PageNumber = 2, Count = 4, PagingCookie = first.PagingCookie },
                })).AuditDetailCollection;
                file.Append("RetrieveRecordChangeHistory row page 2 of 4:\n").Append(Answer("AuditDetailCollection", second));
                foreach (var column in new[] { "new_big", "new_choices" })
                {
                    var history = ((RetrieveAttributeChangeHistoryResponse)await admin.ExecuteAsync(new RetrieveAttributeChangeHistoryRequest
                    {
                        Target = new EntityReference(Table, row), AttributeLogicalName = column,
                    })).AuditDetailCollection;
                    file.Append(CultureInfo.InvariantCulture, $"RetrieveAttributeChangeHistory row {column}:\n").Append(Answer("AuditDetailCollection", history));
                }
                foreach (var (label, id) in new[] { ("deleted row", deleted), ("row of a deleted column", gone) })
                {
                    var history = ((RetrieveRecordChangeHistoryResponse)await admin.ExecuteAsync(new RetrieveRecordChangeHistoryRequest
                    {
                        Target = new EntityReference(Table, id),
                    })).AuditDetailCollection;
                    file.Append(CultureInfo.InvariantCulture, $"RetrieveRecordChangeHistory {label}:\n").Append(Answer("AuditDetailCollection", history));
                }

                // The reader without a field security profile for new_secret.
                var asReader = ServiceFor(fx, readerObject);
                var readerHistory = ((RetrieveRecordChangeHistoryResponse)await asReader.ExecuteAsync(new RetrieveRecordChangeHistoryRequest
                {
                    Target = new EntityReference(Table, row),
                })).AuditDetailCollection;
                file.Append("reader RetrieveRecordChangeHistory row:\n").Append(Answer("AuditDetailCollection", readerHistory));
                var readerDetail = ((RetrieveAuditDetailsResponse)await asReader.ExecuteAsync(new RetrieveAuditDetailsRequest { AuditId = (Guid)rows[0][0]! })).AuditDetail;
                file.Append("reader RetrieveAuditDetails audit 1:\n").Append(Answer("AuditDetail", readerDetail));
                foreach (var (label, service) in new[] { ("admin", admin), ("reader", asReader) })
                {
                    var query = new QueryExpression("audit") { ColumnSet = new ColumnSet("changedata") };
                    query.Criteria.AddCondition("objectid", ConditionOperator.Equal, row);
                    query.AddOrder("createdon", OrderType.Ascending);
                    var changeData = (await service.RetrieveMultipleAsync(query)).Entities.Select(e => e.GetAttributeValue<string>("changedata") ?? "null");
                    file.Append(CultureInfo.InvariantCulture, $"{label} RetrieveMultiple audit changedata of row:\n");
                    foreach (var text in changeData) file.Append("  ").Append(text).Append('\n');
                }

                // The Web API, as returned.
                var target = Uri.EscapeDataString($"{{'@odata.id':'{set}({row})'}}");
                foreach (var (label, path, objectId) in new (string, string, Guid?)[]
                         {
                             ("GET audits(audit 1)/RetrieveAuditDetails", $"audits({rows[0][0]})/Microsoft.Dynamics.CRM.RetrieveAuditDetails", null),
                             ("GET audits(audit 2)/RetrieveAuditDetails", $"audits({rows[1][0]})/Microsoft.Dynamics.CRM.RetrieveAuditDetails", null),
                             ("GET RetrieveRecordChangeHistory(row)", $"RetrieveRecordChangeHistory(Target=@t)?@t={target}", null),
                             ("GET RetrieveAttributeChangeHistory(row, new_big)", $"RetrieveAttributeChangeHistory(Target=@t,AttributeLogicalName=@a)?@t={target}&@a='new_big'", null),
                             ("GET RetrieveAttributeChangeHistory(row, new_choices)", $"RetrieveAttributeChangeHistory(Target=@t,AttributeLogicalName=@a)?@t={target}&@a='new_choices'", null),
                             ("GET audits changedata of row", $"audits?$select=changedata&$filter=_objectid_value eq {row}&$orderby=createdon asc", null),
                             ("reader GET RetrieveRecordChangeHistory(row)", $"RetrieveRecordChangeHistory(Target=@t)?@t={target}", readerObject),
                             ("reader GET audits changedata of row", $"audits?$select=changedata&$filter=_objectid_value eq {row}&$orderby=createdon asc", readerObject),
                         })
                {
                    var (status, body) = await SendAsync(HttpMethod.Get, path, objectId: objectId);
                    file.Append(CultureInfo.InvariantCulture, $"{label}: {status}\n  ").Append(Json(body)).Append('\n');
                }
            });
        }
        finally
        {
            await DropGoneAsync();
            await RevokeAuditPrivilegesAsync(fx);
            await ForgetAsync(kit, Hundred(3));
            await ForgetPrincipalsAsync(kit);
        }

        CoreDump.AssertGolden("reads.txt", kit.Normalize(file.ToString(), keepFixedDates: true), Golden);
    }

    // ---- Step 2: the codec --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Change_data_codec_is_todays()
    {
        await using var kit = await StartAsync();
        var lookup = Fixed(401);
        var user = Fixed(402);
        var privilege = Fixed(403);
        var unit = Fixed(404);
        var guid = Fixed(405);
        kit.Name(lookup, "lookup");
        kit.Name(user, "user");
        kit.Name(privilege, "privilege");
        kit.Name(unit, "business unit");
        kit.Name(guid, "guid");
        string Lookup(Guid id, string table, string? name = null, bool withName = true) =>
            "{\"$lookup\":{\"id\":\"" + id + "\",\"logicalName\":\"" + table + "\"" + (withName ? ",\"name\":" + (name is null ? "null" : "\"" + name + "\"") : "") + "}}";
        string Privilege(int depth) => "{\"id\":\"" + privilege + "\",\"depth\":" + depth + ",\"businessUnitId\":\"" + unit + "\"}";
        var every = "{\"exchangerate\":{\"$decimal\":\"1.0000000000\"},\"new_accountid\":" + Lookup(lookup, "account", "An \\u00e9 account") +
            ",\"new_big\":9000000000,\"new_choice\":{\"$option\":100000000},\"new_choices\":{\"$options\":[100000002,100000000]},\"new_dateonly\":{\"$datetime\":\"2020-01-02T00:00:00.000Z\"}," +
            "\"new_decimal\":{\"$decimal\":\"1.0123456789\"},\"new_flag\":true,\"new_float\":{\"$double\":3.14159},\"new_guid\":{\"$guid\":\"" + guid + "\"}," +
            "\"new_memo\":\"memo one\\nline two \\u2026\",\"new_money\":{\"$money\":\"12.3400\"},\"new_null\":null,\"new_secret\":\"secret one\",\"new_small\":-7," +
            "\"new_text\":\"alpha\",\"new_tzi\":{\"$datetime\":\"2020-01-02T03:04:05.000Z\"}}";
        (string Name, string Stored)[] cases =
        [
            // Each kind as today's writer stores it.
            ("create", "{\"v\":1,\"old\":{},\"new\":" + every + "}"),
            ("update", "{\"v\":1,\"old\":{\"new_secret\":\"secret one\",\"new_text\":\"alpha\",\"new_whole\":42},\"new\":{\"new_secret\":null,\"new_text\":\"beta\",\"new_whole\":43}}"),
            ("delete", "{\"v\":1,\"old\":" + every + ",\"new\":{}}"),
            ("update of new_secret only", "{\"v\":1,\"old\":{\"new_secret\":\"secret one\"},\"new\":{\"new_secret\":\"secret two\"}}"),
            ("no values", "{\"v\":1,\"old\":{},\"new\":{}}"),
            ("relationship", "{\"v\":1,\"kind\":\"relationship\",\"relationship\":\"new_f1audited_account\",\"targets\":[" + Lookup(lookup, "account") + "," + Lookup(user, "account") + "]}"),
            ("share", "{\"v\":1,\"kind\":\"share\",\"principal\":" + Lookup(user, "systemuser") + ",\"old\":1,\"new\":524311}"),
            ("roleprivileges", "{\"v\":1,\"kind\":\"roleprivileges\",\"old\":[" + Privilege(0) + "],\"new\":[" + Privilege(1) + "," + Privilege(2) + "," + Privilege(3) + "]}"),
            // Stored text the codec did not write this way.
            ("members out of order", "{\"new\":{\"new_text\":\"b\",\"new_secret\":\"s\"},\"old\":{},\"v\":1}"),
            ("a name member with an escape", "{\"v\":1,\"old\":{},\"new\":{\"new_accountid\":" + Lookup(lookup, "account", "caf\\u00e9 \\\"x\\\"") + "}}"),
            ("a lookup with no name member", "{\"v\":1,\"old\":{},\"new\":{\"new_accountid\":" + Lookup(lookup, "account", withName: false) + "}}"),
            ("a relationship target with no name member", "{\"v\":1,\"kind\":\"relationship\",\"relationship\":\"r\",\"targets\":[" + Lookup(lookup, "account", withName: false) + "]}"),
            ("a share principal with a name", "{\"v\":1,\"kind\":\"share\",\"principal\":" + Lookup(user, "team", "a team") + ",\"old\":0,\"new\":1}"),
            ("a text of 5001 characters", "{\"v\":1,\"old\":{},\"new\":{\"new_text\":\"" + new string('t', 5001) + "\"}}"),
            ("an extra top-level member", "{\"v\":1,\"old\":{},\"new\":{},\"extra\":true}"),
            ("a column twice", "{\"v\":1,\"old\":{},\"new\":{\"new_text\":\"one\",\"new_text\":\"two\"}}"),
            ("a negative whole number", "{\"v\":1,\"old\":{},\"new\":{\"new_whole\":-2147483648}}"),
            ("a whole number above a long", "{\"v\":1,\"old\":{},\"new\":{\"new_big\":9223372036854775808}}"),
            ("a whole number written 1e3", "{\"v\":1,\"old\":{},\"new\":{\"new_whole\":1e3}}"),
            ("a decimal with an exponent", "{\"v\":1,\"old\":{},\"new\":{\"new_decimal\":{\"$decimal\":\"1e3\"}}}"),
            ("a money with spaces", "{\"v\":1,\"old\":{},\"new\":{\"new_money\":{\"$money\":\" 12.5 \"}}}"),
            ("a money with a thousands separator", "{\"v\":1,\"old\":{},\"new\":{\"new_money\":{\"$money\":\"1,234.5\"}}}"),
            ("a datetime without milliseconds", "{\"v\":1,\"old\":{},\"new\":{\"new_tzi\":{\"$datetime\":\"2020-01-02T03:04:05Z\"}}}"),
            ("a double written as a string", "{\"v\":1,\"old\":{},\"new\":{\"new_float\":{\"$double\":\"1.5\"}}}"),
            ("a double of 1e300", "{\"v\":1,\"old\":{},\"new\":{\"new_float\":{\"$double\":1e300}}}"),
            ("a privilege depth of 9", "{\"v\":1,\"kind\":\"roleprivileges\",\"old\":[],\"new\":[" + Privilege(9) + "]}"),
            ("a privilege depth of -1", "{\"v\":1,\"kind\":\"roleprivileges\",\"old\":[],\"new\":[" + Privilege(-1) + "]}"),
            ("a privilege with an extra member", "{\"v\":1,\"kind\":\"roleprivileges\",\"old\":[],\"new\":[{\"id\":\"" + privilege + "\",\"depth\":0,\"businessUnitId\":\"" + unit + "\",\"name\":\"x\"}]}"),
            ("a mask with unknown bits", "{\"v\":1,\"kind\":\"share\",\"principal\":" + Lookup(user, "systemuser") + ",\"old\":1073741825,\"new\":-1}"),
            // Malformed and foreign text.
            ("not JSON", "{\"v\":1,"),
            ("an array", "[1]"),
            ("no version", "{\"old\":{},\"new\":{}}"),
            ("version 2", "{\"v\":2,\"old\":{},\"new\":{}}"),
            ("version 0", "{\"v\":0,\"old\":{},\"new\":{}}"),
            ("version 1.0", "{\"v\":1.0,\"old\":{},\"new\":{}}"),
            ("version as a string", "{\"v\":\"1\",\"old\":{},\"new\":{}}"),
            ("an unknown kind", "{\"v\":1,\"kind\":\"merge\"}"),
            ("a kind that is not a string", "{\"v\":1,\"kind\":3}"),
            ("an unknown tag", "{\"v\":1,\"old\":{},\"new\":{\"new_text\":{\"$blob\":\"x\"}}}"),
            ("an extra member in a tag", "{\"v\":1,\"old\":{},\"new\":{\"new_choice\":{\"$option\":1,\"extra\":2}}}"),
            ("an empty tag object", "{\"v\":1,\"old\":{},\"new\":{\"new_choice\":{}}}"),
            ("a fraction", "{\"v\":1,\"old\":{},\"new\":{\"new_whole\":1.5}}"),
            ("an array value", "{\"v\":1,\"old\":{},\"new\":{\"new_whole\":[1]}}"),
            ("a string where a number belongs in an option", "{\"v\":1,\"old\":{},\"new\":{\"new_choice\":{\"$option\":\"1\"}}}"),
            ("a string where a number belongs in a mask", "{\"v\":1,\"kind\":\"share\",\"principal\":" + Lookup(user, "systemuser") + ",\"old\":\"1\",\"new\":2}"),
            ("a number where a string belongs in a money", "{\"v\":1,\"old\":{},\"new\":{\"new_money\":{\"$money\":12.5}}}"),
            ("a lookup id that is not a guid", "{\"v\":1,\"old\":{},\"new\":{\"new_accountid\":{\"$lookup\":{\"id\":\"x\",\"logicalName\":\"account\",\"name\":null}}}}"),
            ("a lookup with no logical name", "{\"v\":1,\"old\":{},\"new\":{\"new_accountid\":{\"$lookup\":{\"id\":\"" + lookup + "\",\"name\":null}}}}"),
            ("no new", "{\"v\":1,\"old\":{}}"),
            ("an old that is not an object", "{\"v\":1,\"old\":[],\"new\":{}}"),
            ("a relationship without targets", "{\"v\":1,\"kind\":\"relationship\",\"relationship\":\"r\"}"),
            ("a share without a principal", "{\"v\":1,\"kind\":\"share\",\"old\":0,\"new\":1}"),
            ("a privilege without a depth", "{\"v\":1,\"kind\":\"roleprivileges\",\"old\":[],\"new\":[{\"id\":\"" + privilege + "\",\"businessUnitId\":\"" + unit + "\"}]}"),
        ];

        var file = new StringBuilder();
        foreach (var (name, stored) in cases)
        {
            file.Append(name).Append(": ").Append(stored).Append('\n');
            string roundTrip;
            try
            {
                roundTrip = ChangeData.Serialize(ChangeData.Deserialize(stored));
            }
            catch (Exception ex)
            {
                roundTrip = "throws " + ex.GetType().Name + " " + CoreDump.Quote(ex.Message);
            }
            file.Append("  round trip: ").Append(roundTrip).Append('\n');
            foreach (var column in new[] { "new_text", "new_secret" })
            {
                string without;
                try
                {
                    without = AuditFieldSecurity.WithoutColumns(stored, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { column }) ?? "null";
                }
                catch (Exception ex)
                {
                    without = "throws " + ex.GetType().Name + " " + CoreDump.Quote(ex.Message);
                }
                file.Append("  without ").Append(column).Append(": ").Append(without).Append('\n');
            }
        }

        CoreDump.AssertGolden("codec.txt", kit.Normalize(file.ToString()), Golden);
    }

    // ---- S.2f1, Task 2: the change records and the codec on model values ------------------------------------------------------

    /// <summary>A line of the golden <paramref name="name"/>, as written (no line end).</summary>
    private static string[] GoldenLines(string name) =>
        File.ReadAllText(Path.Combine(ElasticEdgeProbeTests.RepositoryRoot(), "tests", "fixtures", Golden, name)).Split('\n');

    /// <summary>
    /// The codec on model values (Review Focus 5): a lookup, a choice, choices, a currency and each primitive are written as
    /// <c>changedata.txt</c> holds them (the whole "create f1 every value" row byte for byte, built from model values); stored text reads
    /// back as model values (<c>codec.txt</c>'s inputs: unknown privilege depths and mask bits kept as they are); a value the format
    /// cannot store is refused naming the SDK type a caller would have seen.
    /// </summary>
    [Fact]
    public void Codec_is_on_the_model()
    {
        var account = Guid.NewGuid();
        var contact = Guid.NewGuid();
        var admin = Guid.NewGuid();
        var currency = Guid.NewGuid();
        static DateTime Utc(int y, int mo, int d, int h = 0, int mi = 0, int s = 0) => new(y, mo, d, h, mi, s, DateTimeKind.Utc);

        // The brief's values, one of each.
        var ada = Guid.Parse("0b3f9b7a-2a54-4f6e-8a1e-2b2e6d1c9a01");
        var brief = ChangeData.Serialize(new AttributeChange(new Dictionary<string, object?>(), new Dictionary<string, object?>
        {
            ["a_lookup"] = new RecordReference { LogicalName = "contact", Id = ada, Name = "Ada" },
            ["b_choice"] = new ChoiceValue(7),
            ["c_choices"] = new ChoiceValues { new(1), new(3) },
            ["d_money"] = new MoneyValue(1234567.89m),
            ["e_text"] = "text",
            ["f_flag"] = false,
            ["g_int"] = 42,
            ["h_long"] = 9_000_000_000L,
            ["i_decimal"] = 0.1234567890m,
            ["j_double"] = 2.5e-7,
            ["k_date"] = new DateTime(2026, 11, 10, 8, 30, 15, 123, DateTimeKind.Utc),
            ["l_guid"] = ada,
            ["m_null"] = null,
        }));
        brief.Should().Be("""{"v":1,"old":{},"new":{"a_lookup":{"$lookup":{"id":"0b3f9b7a-2a54-4f6e-8a1e-2b2e6d1c9a01","logicalName":"contact","name":"Ada"}},"b_choice":{"$option":7},"c_choices":{"$options":[1,3]},"d_money":{"$money":"1234567.89"},"e_text":"text","f_flag":false,"g_int":42,"h_long":9000000000,"i_decimal":{"$decimal":"0.1234567890"},"j_double":{"$double":2.5E-07},"k_date":{"$datetime":"2026-11-10T08:30:15.123Z"},"l_guid":{"$guid":"0b3f9b7a-2a54-4f6e-8a1e-2b2e6d1c9a01"},"m_null":null}}""");

        // The create row of changedata.txt, from model values.
        var create = ChangeData.Serialize(new AttributeChange(new Dictionary<string, object?>(), new Dictionary<string, object?>
        {
            ["exchangerate"] = 1.0000000000m,
            [AccountLookup] = new RecordReference { LogicalName = "account", Id = account, Name = "create account" },
            ["new_big"] = 9_000_000_000L,
            ["new_choice"] = new ChoiceValue(ChoiceA),
            ["new_choices"] = new ChoiceValues { new(ChoiceC), new(ChoiceA) },
            [CustomerLookup] = new RecordReference { LogicalName = "contact", Id = contact, Name = "create contact" },
            ["new_dateonly"] = Utc(2020, 1, 2),
            ["new_decimal"] = 1.0123456789m,
            ["new_flag"] = true,
            ["new_float"] = 3.14159,
            ["new_local"] = Utc(2020, 1, 2, 3, 4, 5),
            ["new_memo"] = "memo one\nline two",
            ["new_money"] = new MoneyValue(12.3400m),
            ["new_name"] = "f1 row",
            ["new_secret"] = "secret one",
            ["new_text"] = "alpha",
            ["new_tzi"] = new DateTime(2020, 1, 2, 3, 4, 5),
            ["new_whole"] = 42,
            ["ownerid"] = new RecordReference { LogicalName = "systemuser", Id = admin, Name = "Test Admin" },
            ["statecode"] = new ChoiceValue(0),
            ["statuscode"] = new ChoiceValue(1),
            ["transactioncurrencyid"] = new RecordReference { LogicalName = "transactioncurrency", Id = currency, Name = "Euro" },
        }));
        var named = create.Replace(account.ToString(), "{a:create account}").Replace(contact.ToString(), "{a:create contact}")
            .Replace(admin.ToString(), "{user}").Replace(currency.ToString(), "{a:base currency}");
        var lines = GoldenLines("changedata.txt");
        lines[0].Should().Be("create f1 every value: rows 1");
        lines[2].Should().Be("    " + named, "the model values are stored as today's SDK values were");

        // codec.txt's inputs read back as model values.
        var lookup = Fixed(401);
        var user = Fixed(402);
        var privilege = Fixed(403);
        var unit = Fixed(404);
        var every = ChangeData.Deserialize("{\"v\":1,\"old\":{},\"new\":{\"new_accountid\":{\"$lookup\":{\"id\":\"" + lookup +
            "\",\"logicalName\":\"account\",\"name\":\"An \\u00e9 account\"}},\"new_choice\":{\"$option\":100000000},\"new_choices\":{\"$options\":[100000002,100000000]}," +
            "\"new_money\":{\"$money\":\"12.3400\"},\"new_big\":9000000000,\"new_small\":-7}}").Should().BeOfType<AttributeChange>().Subject.New;
        every[AccountLookup].Should().BeOfType<RecordReference>()
            .Which.Should().Match<RecordReference>(r => r.LogicalName == "account" && r.Id == lookup && r.Name == "An é account");
        every["new_choice"].Should().Be(new ChoiceValue(ChoiceA));
        every["new_choices"].Should().BeOfType<ChoiceValues>().Which.Select(c => c.Value).Should().Equal(ChoiceC, ChoiceA);
        every["new_money"].Should().Be(new MoneyValue(12.3400m));
        ((MoneyValue)every["new_money"]!).Value.ToString(CultureInfo.InvariantCulture).Should().Be("12.3400", "the stored scale is kept");
        every["new_big"].Should().BeOfType<long>();
        every["new_small"].Should().BeOfType<int>();
        var noName = ChangeData.Deserialize("{\"v\":1,\"kind\":\"relationship\",\"relationship\":\"r\",\"targets\":[{\"$lookup\":{\"id\":\"" + lookup +
            "\",\"logicalName\":\"account\"}}]}").Should().BeOfType<RelationshipChange>().Subject;
        noName.Targets.Should().ContainSingle().Which.Should().Match<RecordReference>(r => r.Id == lookup && r.Name == null);
        string Privilege(int depth) => "{\"id\":\"" + privilege + "\",\"depth\":" + depth + ",\"businessUnitId\":\"" + unit + "\"}";
        var grants = ChangeData.Deserialize("{\"v\":1,\"kind\":\"roleprivileges\",\"old\":[" + Privilege(0) + "],\"new\":[" + Privilege(9) + "," + Privilege(-1) + "]}")
            .Should().BeOfType<RolePrivilegesChange>().Subject;
        grants.Old.Should().Equal(new PrivilegeGrant(privilege, null, unit, PrivilegeScope.Basic));
        grants.New.Should().Equal(new PrivilegeGrant(privilege, null, unit, (PrivilegeScope)9), new PrivilegeGrant(privilege, null, unit, (PrivilegeScope)(-1)));
        var masks = "{\"v\":1,\"kind\":\"share\",\"principal\":{\"$lookup\":{\"id\":\"" + user + "\",\"logicalName\":\"systemuser\",\"name\":null}},\"old\":1073741825,\"new\":-1}";
        var share = ChangeData.Deserialize(masks).Should().BeOfType<ShareChange>().Subject;
        share.Principal.Should().Match<RecordReference>(p => p.LogicalName == "systemuser" && p.Id == user && p.Name == null);
        (share.Old, share.New).Should().Be(((AccessMask)1073741825, (AccessMask)(-1)));
        ChangeData.Serialize(share).Should().Be(masks, "unknown bits are kept");

        // A value the format cannot store: the SDK type name a caller would have seen.
        foreach (var (value, name) in new (object, string)[]
                 {
                     (new RecordCollection(), "EntityCollection"), (new Xrmd.Model.Records.Record("account"), "Entity"), (new RecordReferenceCollection(), "EntityReferenceCollection"),
                     (new AliasedColumnValue("account", "name", "x"), "AliasedValue"), (new byte[] { 1, 2 }, "Byte[]"),
                 })
        {
            var act = () => ChangeData.Serialize(new AttributeChange(new Dictionary<string, object?>(), new Dictionary<string, object?> { ["new_x"] = value }));
            act.Should().Throw<NotSupportedException>().WithMessage($"The value of 'new_x' ({name}) cannot be stored in the audit change data.");
        }
    }

    /// <summary>
    /// The event changes the core hands the writer are model records (Review Focus 3): an Associate and a Grant whose references carry a
    /// <c>Name</c> store <c>"name":null</c>, as <c>events.txt</c> holds for the same cases, and read back as model references.
    /// </summary>
    [Fact]
    public async Task Event_changes_are_on_the_model()
    {
        await using var kit = await StartAsync();
        var row = Fixed(290);
        var a1 = Fixed(291);
        var a2 = Fixed(292);
        var shared = Fixed(293);
        kit.Name(row, "nn row");
        kit.Name(a1, "nn account 1");
        kit.Name(a2, "nn account 2");
        kit.Name(shared, "grant to a user row");
        var golden = GoldenLines("events.txt");
        string Stored(string name) => golden[Array.IndexOf(golden, name + ": rows 1") + 2];

        await ForgetAsync(kit, [row, a1, a2, shared]);
        await AuditedAsync(kit, 2, async () =>
        {
            var admin = kit.Admin;
            var user = await UserAsync(kit, "share user", "f1 share user", null, ("prvReadnew_f1audited", DepthMask.Basic));
            await admin.CreateAsync(new Entity(Table, row) { ["new_name"] = "nn row" });
            await admin.CreateAsync(new Entity(Table, shared) { ["new_name"] = "grant to a user" });
            await AccountAsync(kit, a1, "nn account 1");
            await AccountAsync(kit, a2, "nn account 2");
            await kit.ExecAsync($"DELETE FROM data.audit WHERE objectid IN ({InList([row, shared])})");

            await admin.ExecuteAsync(new AssociateRequest
            {
                Target = new EntityReference(Table, row) { Name = "a row name the caller gave" }, Relationship = new Relationship(Many),
                RelatedEntities = [new EntityReference("account", a1) { Name = "a name" }, new EntityReference("account", a2) { Name = "another" }],
            });
            await admin.ExecuteAsync(new GrantAccessRequest
            {
                Target = new EntityReference(Table, shared) { Name = "a row name the caller gave" },
                PrincipalAccess = new PrincipalAccess
                {
                    Principal = new EntityReference("systemuser", user) { Name = "a user name the caller gave" },
                    AccessMask = AccessRights.ReadAccess | AccessRights.WriteAccess | AccessRights.AppendAccess | AccessRights.AppendToAccess,
                },
            });

            var associated = (string)(await kit.ScalarAsync($"SELECT changedata FROM data.audit WHERE objectid = '{row}'"))!;
            kit.Normalize("    " + associated + "\n", keepFixedDates: true).Should().Be(Stored("associate new_f1audited_account from the row") + "\n");
            var relationship = ChangeData.Deserialize(associated).Should().BeOfType<RelationshipChange>().Subject;
            relationship.Targets.Select(t => (t.LogicalName, t.Id, t.Name)).Should().Equal(("account", a1, (string?)null), ("account", a2, null));

            var granted = (string)(await kit.ScalarAsync($"SELECT changedata FROM data.audit WHERE objectid = '{shared}'"))!;
            kit.Normalize("    " + granted + "\n", keepFixedDates: true).Should().Be(Stored("grant to a user") + "\n");
            var share = ChangeData.Deserialize(granted).Should().BeOfType<ShareChange>().Subject;
            share.Principal.Should().Match<RecordReference>(p => p.LogicalName == "systemuser" && p.Id == user && p.Name == null);
            (share.Old, share.New).Should().Be((AccessMask.None,
                AccessMask.ReadAccess | AccessMask.WriteAccess | AccessMask.AppendAccess | AccessMask.AppendToAccess));
        });
    }

    /// <summary>
    /// The reader answers from model changes with today's SDK values (Review Focus 4): a lookup as an <c>EntityReference</c> with its
    /// name, choices as an <c>OptionSetValueCollection</c>, a currency as <c>Money</c>, a big integer decoded as an <c>int</c> as a
    /// <c>long</c>, each with its formatted value (<c>reads.txt</c>, pinned by <see cref="Audit_reads_are_todays"/>, holds them as read).
    /// </summary>
    [Fact]
    public async Task Reader_answers_from_model_changes()
    {
        await using var kit = await StartAsync();
        var account = Guid.NewGuid();
        var stored = ChangeData.Serialize(new AttributeChange(
            new Dictionary<string, object?> { ["new_big"] = 5L, ["new_choice"] = new ChoiceValue(ChoiceA) },
            new Dictionary<string, object?>
            {
                ["new_big"] = 6L,
                ["new_choice"] = new ChoiceValue(ChoiceB),
                ["new_choices"] = new ChoiceValues { new(ChoiceC), new(ChoiceA) },
                ["new_money"] = new MoneyValue(12.3400m),
                [AccountLookup] = new RecordReference { LogicalName = "account", Id = account, Name = "Ada" },
            }));
        var change = ChangeData.Deserialize(stored).Should().BeOfType<AttributeChange>().Subject;
        change.New["new_big"].Should().BeOfType<int>("the codec reads a whole number that fits as an int");

        var detail = (AttributeAuditDetail)SdkRecords.ValueToSdk(AuditReader.AttributeDetail(kit.Store.GetTable(Table), Table, change, tables: kit.Store.GetTable))!;

        detail.OldValue["new_big"].Should().BeOfType<long>().Which.Should().Be(5L);
        detail.NewValue["new_big"].Should().BeOfType<long>().Which.Should().Be(6L);
        detail.NewValue.FormattedValues["new_big"].Should().Be("6");
        detail.OldValue["new_choice"].Should().BeOfType<OptionSetValue>().Which.Value.Should().Be(ChoiceA);
        detail.NewValue.FormattedValues["new_choice"].Should().Be("Beta");
        detail.NewValue["new_choices"].Should().BeOfType<OptionSetValueCollection>().Which.Select(o => o.Value).Should().Equal(ChoiceC, ChoiceA);
        detail.NewValue.FormattedValues["new_choices"].Should().Be("Gamma; Alpha");
        detail.NewValue["new_money"].Should().BeOfType<Money>().Which.Value.ToString(CultureInfo.InvariantCulture).Should().Be("12.3400");
        detail.NewValue.FormattedValues["new_money"].Should().Be("12.34");
        var lookup = detail.NewValue[AccountLookup].Should().BeOfType<EntityReference>().Subject;
        (lookup.LogicalName, lookup.Id, lookup.Name).Should().Be(("account", account, "Ada"));
        detail.NewValue.FormattedValues[AccountLookup].Should().Be("Ada");
        detail.DeletedAttributes.Should().BeEmpty();
    }

    /// <summary>The change records and the codec name no SDK type and call no SDK view or conversion; SDK names only as the
    /// string literals of the codec's fault text.</summary>
    [Fact]
    public void Change_files_are_sdk_free() => ShouldBeSdkFree("src/Xrmd.Audit/AuditChange.cs", "src/Xrmd.Audit/ChangeData.cs");

    /// <summary>
    /// <paramref name="files"/> name no SDK namespace, member of xrmverse's SDK edge, SDK view or conversion, and no SDK type outside a
    /// string literal holding only its name (the codec's fault text prints such names, as <c>"EntityReference"</c> or <c>"Money[]"</c>).
    /// </summary>
    internal static void ShouldBeSdkFree(params string[] files)
    {
        foreach (var file in files)
        {
            var text = File.ReadAllText(Path.Combine(ElasticEdgeProbeTests.RepositoryRoot(), file));
            ElasticEdgeProbeTests.SdkNamespace.IsMatch(text).Should().BeFalse($"{file} names no SDK namespace");
            foreach (var name in ElasticEdgeProbeTests.NotOnTheModel.Append("EntityOf(")) text.Should().NotContain(name, $"{file} is on the model");
            SdkTypeIn(text).Should().BeNull($"{file} names no SDK type");
        }
    }

    /// <summary>
    /// The first SDK type <paramref name="text"/> names, or null. Only a whole string literal holding just a type name (<c>"Money"</c>,
    /// <c>"Money[]"</c>), not an attribute value (a <c>cref</c>), is exempt; a cref or a literal with other words fails.
    /// </summary>
    private static string? SdkTypeIn(string text)
    {
        var code = WholeLiteral.Replace(text, "\"\"");
        return SdkTypes.FirstOrDefault(type => Regex.IsMatch(code, $@"\b{type}\b"));
    }

    private static readonly Regex WholeLiteral = new(@"(?<![=\w])""[A-Za-z]+(\[[,]*\])*""");

    /// <summary>The SDK-free check exempts only a whole literal: a cref, a half-literal and plain code naming an SDK type fail.</summary>
    [Fact]
    public void Sdk_free_check_exempts_only_whole_literals()
    {
        SdkTypeIn("""Name(x) => x switch { A => "Money", B => "EntityReference[]", C => "OptionSetValue[,]" };""").Should().BeNull();
        SdkTypeIn("""/// <see cref="Money"/>""").Should().Be("Money");
        SdkTypeIn("""var t = "Money is stored";""").Should().Be("Money");
        SdkTypeIn("""var t = "a OptionSetValue";""").Should().Be("OptionSetValue");
        SdkTypeIn("""EntityReference r = null;""").Should().Be("EntityReference");
    }

    private static readonly string[] SdkTypes =
    [
        "EntityReference", "EntityCollection", "OptionSetValue", "OptionSetValueCollection", "Money", "AccessRights",
        "RolePrivilege", "PrivilegeDepth", "BooleanManagedProperty", "AliasedValue",
    ];

    // ---- Task 3: the policy and the writer on the model ---------------------------------------------------------------------

    /// <summary>A model image of <c>new_f1audited</c> as the core reads it (<c>AuditImageAsync</c>): the values of Review Focus 1
    /// (<paramref name="second"/> false: the Create's, true: the Update's), the system columns, and unaudited columns that never count.</summary>
    private static Xrmd.Model.Records.Record Image(Guid row, bool second, RecordReference account, RecordReference customer, Guid owner, Guid currency)
    {
        static DateTime Utc(int y, int mo, int d, int h = 0, int mi = 0, int s = 0) => new(y, mo, d, h, mi, s, DateTimeKind.Utc);
        var image = new Xrmd.Model.Records.Record(Table, row)
        {
            [TableId] = row,
            ["new_name"] = "f1 row",
            ["exchangerate"] = 1.0000000000m,
            ["ownerid"] = new RecordReference { LogicalName = "systemuser", Id = owner, Name = "Test Admin" },
            ["statecode"] = new ChoiceValue(0),
            ["statuscode"] = new ChoiceValue(1),
            ["transactioncurrencyid"] = new RecordReference { LogicalName = "transactioncurrency", Id = currency, Name = "Euro" },
            ["modifiedon"] = DateTime.UtcNow,
            [AccountLookup] = account,
            [CustomerLookup] = customer,
        };
        if (!second)
        {
            image["new_text"] = "alpha";
            image["new_memo"] = "memo one\nline two";
            image["new_whole"] = 42;
            image["new_big"] = 9_000_000_000L;
            image["new_decimal"] = 1.0123456789m;
            image["new_float"] = 3.14159;
            image["new_money"] = new MoneyValue(12.3400m);
            image["new_money_base"] = new MoneyValue(12.3400m);
            image["new_flag"] = true;
            image["new_local"] = Utc(2020, 1, 2, 3, 4, 5);
            image["new_dateonly"] = Utc(2020, 1, 2);
            image["new_tzi"] = new DateTime(2020, 1, 2, 3, 4, 5);
            image["new_choice"] = new ChoiceValue(ChoiceA);
            image["new_choices"] = new ChoiceValues { new(ChoiceC), new(ChoiceA) };
            image["new_quiet"] = "quiet";
            image["new_secret"] = "secret one";
        }
        else
        {
            image["new_text"] = "beta";
            image["new_memo"] = "memo two";
            image["new_whole"] = -7;
            image["new_big"] = 7L;
            image["new_decimal"] = -0.0000000001m;
            image["new_float"] = -2.5;
            image["new_money"] = new MoneyValue(0.0100m);
            image["new_money_base"] = new MoneyValue(0.0100m);
            image["new_flag"] = false;
            image["new_local"] = Utc(2021, 12, 31, 23, 59, 59);
            image["new_dateonly"] = Utc(2021, 12, 31);
            image["new_tzi"] = new DateTime(2021, 12, 31, 23, 59, 59);
            image["new_choice"] = new ChoiceValue(ChoiceB);
            image["new_choices"] = new ChoiceValues { new(ChoiceB) };
            image["new_quiet"] = "quiet two";
            image["new_secret"] = "secret two";
        }
        return image;
    }

    /// <summary>
    /// The attribute change on the model (Review Focus 1, 2): <see cref="AuditWriter.AttributeChange"/> of model images of
    /// <c>new_f1audited</c> gives, through <see cref="ChangeData.Serialize"/>, the bytes <c>changedata.txt</c> holds for the same values
    /// (a Create, an Update of every value, the same values cleared, a Delete); each no-change pair gives null; and
    /// <see cref="AuditPolicy.AuditedAttributes"/> names, for every table of the store, the columns today's SDK filter named, in order.
    /// </summary>
    [Fact]
    public async Task Attribute_change_is_on_the_model()
    {
        await using var kit = await StartAsync();
        var table = kit.Store.GetTable(Table)!;
        var golden = GoldenLines("changedata.txt");
        string Stored(string name) => golden[Array.IndexOf(golden, name + ": rows 1") + 2];
        var owner = Guid.NewGuid();
        var currency = Guid.NewGuid();
        var names = new Dictionary<Guid, string> { [owner] = "{user}", [currency] = "{a:base currency}" };
        RecordReference Reference(string logicalName, string label)
        {
            var id = Guid.NewGuid();
            names[id] = "{a:" + label + "}";
            return new RecordReference { LogicalName = logicalName, Id = id, Name = label };
        }
        string Named(AttributeChange? change) =>
            names.Aggregate("    " + ChangeData.Serialize(change!), (text, name) => text.Replace(name.Key.ToString(), name.Value));

        var created = Image(Guid.NewGuid(), false, Reference("account", "create account"), Reference("contact", "create contact"), owner, currency);
        Named(AuditWriter.AttributeChange(table, null, created)).Should().Be(Stored("create f1 every value"));

        var updateAccount = Reference("account", "update account");
        var before = Image(Guid.NewGuid(), false, updateAccount, Reference("contact", "update contact"), owner, currency);
        var after = Image(before.Id, true, Reference("account", "update other account"),
            new RecordReference { LogicalName = "account", Id = updateAccount.Id, Name = "update account" }, owner, currency);
        Named(AuditWriter.AttributeChange(table, before, after)).Should().Be(Stored("update f1 every value"));

        var full = Image(Guid.NewGuid(), false, Reference("account", "clear account"), Reference("contact", "clear contact"), owner, currency);
        var cleared = Image(full.Id, false, (RecordReference)full[AccountLookup]!, (RecordReference)full[CustomerLookup]!, owner, currency);
        foreach (var column in Columns) cleared[column] = null;
        Named(AuditWriter.AttributeChange(table, full, cleared)).Should().Be(Stored("update f1 every value cleared"));

        var deleted = Image(Guid.NewGuid(), false, Reference("account", "delete account"), Reference("contact", "delete contact"), owner, currency);
        Named(AuditWriter.AttributeChange(table, deleted, null)).Should().Be(Stored("delete f1 every value"));

        // The no-change pairs (Review Focus 2): no change, exactly where changedata.txt holds no row.
        var account = Guid.NewGuid();
        Xrmd.Model.Records.Record Row(params (string Name, object? Value)[] values)
        {
            var row = new Xrmd.Model.Records.Record(Table, account);
            foreach (var (name, value) in values) row[name] = value;
            return row;
        }
        foreach (var (label, was, now) in new (string, Xrmd.Model.Records.Record, Xrmd.Model.Records.Record)[]
                 {
                     ("the stored values", created, Image(created.Id, false, (RecordReference)created[AccountLookup]!, (RecordReference)created[CustomerLookup]!, owner, currency)),
                     ("a lookup by the same id with another name",
                         Row((AccountLookup, new RecordReference { LogicalName = "account", Id = account, Name = "one name" })),
                         Row((AccountLookup, new RecordReference { LogicalName = "account", Id = account, Name = "another name" }))),
                     ("choices in another order", Row(("new_choices", new ChoiceValues { new(ChoiceC), new(ChoiceA) })),
                         Row(("new_choices", new ChoiceValues { new(ChoiceA), new(ChoiceC) }))),
                     ("currency 1.0 against 1.00", Row(("new_money", new MoneyValue(1.0m))), Row(("new_money", new MoneyValue(1.00m)))),
                     ("an unaudited column only", Row(("new_quiet", "one")), Row(("new_quiet", "two"))),
                     ("a money base only", Row(("new_money_base", new MoneyValue(1m))), Row(("new_money_base", new MoneyValue(2m)))),
                     ("an image column only", Row(("new_pic", new byte[] { 1 })), Row(("new_pic", new byte[] { 2 }))),
                     ("a file column only", Row(("new_doc", Guid.NewGuid())), Row(("new_doc", Guid.NewGuid()))),
                 })
            AuditWriter.AttributeChange(table, was, now).Should().BeNull($"{label} is no change");
        var switchedOff = new Xrmd.Model.Metadata.TableDefinition
        {
            LogicalName = Table, Attributes = table.Attributes, IsAuditEnabled = new Xrmd.Model.Metadata.ManagedFlag { Value = false },
        };
        AuditWriter.AttributeChange(switchedOff, before, after).Should().BeNull("the table's auditing is off");
        AuditPolicy.IsAudited(new OrganizationAuditSettings(false, 30), table).Should().BeFalse("the organization's auditing is off");
        AuditPolicy.IsAudited(new OrganizationAuditSettings(true, 30), table).Should().BeTrue();
        var quietWhole = new Xrmd.Model.Metadata.TableDefinition
        {
            LogicalName = Table, IsAuditEnabled = table.IsAuditEnabled,
            Attributes = [.. table.Attributes!.Where(c => c.LogicalName != "new_whole"),
                new Xrmd.Model.Metadata.IntegerColumn { LogicalName = "new_whole", IsAuditEnabled = new Xrmd.Model.Metadata.ManagedFlag { Value = false } }],
        };
        AuditWriter.AttributeChange(quietWhole, Row(("new_whole", 42)), Row(("new_whole", 43))).Should().BeNull("the column's auditing is off");
        AuditWriter.AttributeChange(table, Row(("new_whole", 42)), Row(("new_whole", 43)))!.New.Should()
            .Equal(new Dictionary<string, object?> { ["new_whole"] = 43 }, "changedata.txt holds the column's change when its switch is on");

        // The audited columns of every table, as today's SDK filter over the SDK view named them.
        static IEnumerable<string> SdkAudited(EntityMetadata entity) => entity.IsAuditEnabled?.Value != true
            ? []
            : (entity.Attributes ?? []).Where(a => a.IsAuditEnabled?.Value == true && a.AttributeOf is null
                                                   && !Xrmd.Metadata.SdkFileColumns.IsFileOrImage(a) && a is not MoneyAttributeMetadata { IsBaseCurrency: true }
                                                   && !Xrmd.Metadata.Computed.SdkRollupColumns.IsRollup(a) && Xrmd.Metadata.SdkTypeMapping.ToColumns(a).Count > 0)
                .Select(a => a.LogicalName);
        var tables = kit.Store.GetAllTables();
        tables.Should().Contain(t => t.LogicalName == Table);
        foreach (var t in tables)
            AuditPolicy.AuditedAttributes(t).Select(c => c.LogicalName).Should()
                .Equal(SdkAudited(kit.Store.GetEntity(t.LogicalName!)!), $"the audited columns of {t.LogicalName} are today's");
        GoldenLines("changedata.txt").Should().Equal(golden);
    }

    /// <summary>
    /// The audited writes on the model (Review Focus 2, 3): an audited Create, Update and Delete of <c>new_f1audited</c>, an Associate,
    /// a Grant and an AddPrivilegesRole write the rows <c>changedata.txt</c> and <c>events.txt</c> hold for the same cases;
    /// <c>CoreSdkBridges</c> keeps none of the six audit members, and <see cref="AuditWriter"/> and <see cref="AuditPolicy"/> no
    /// member taking or giving an SDK type.
    /// </summary>
    [Fact]
    public async Task Audit_writes_cross_no_bridge()
    {
        await using var kit = await StartAsync();
        var changes = GoldenLines("changedata.txt");
        var events = GoldenLines("events.txt");
        static string Rows(string[] golden, string name)
        {
            var at = Array.IndexOf(golden, name + ": rows 1");
            at.Should().BeGreaterThan(-1, $"the golden holds {name}");
            return golden[at + 1] + "\n" + golden[at + 2] + "\n";
        }
        var next = 500;
        Guid Next(string role)
        {
            var id = Fixed(next++);
            kit.Name(id, role);
            return id;
        }
        async Task CrossesNothingAsync(string[] golden, string name, IEnumerable<Guid> watched, Func<Task> act)
        {
            var objects = watched.ToList();
            await kit.ExecAsync($"DELETE FROM data.audit WHERE objectid IN ({InList(objects)})");
            await act();
            kit.Normalize(string.Concat(await AuditRowsAsync(kit, objects)), keepFixedDates: true)
                .Should().Be(Rows(golden, name), $"{name} writes today's row");
        }

        await ForgetAsync(kit, Hundred(5));
        await AuditedAsync(kit, 5, async () =>
        {
            var admin = kit.Admin;
            async Task<(Guid Row, Guid Account, Guid Other, Guid Contact)> FullRowAsync(string label)
            {
                var row = Next(label + " row");
                var account = Next(label + " account");
                var other = Next(label + " other account");
                var contact = Next(label + " contact");
                await AccountAsync(kit, account, label + " account");
                await AccountAsync(kit, other, label + " other account");
                await ContactAsync(kit, contact, label + " contact");
                return (row, account, other, contact);
            }

            var created = await FullRowAsync("create");
            await CrossesNothingAsync(changes, "create f1 every value", [created.Row],
                () => admin.CreateAsync(Values(created.Row, false, created.Account, new EntityReference("contact", created.Contact) { Name = "another name" })));

            var updated = await FullRowAsync("update");
            await admin.CreateAsync(Values(updated.Row, false, updated.Account, new EntityReference("contact", updated.Contact)));
            await CrossesNothingAsync(changes, "update f1 every value", [updated.Row],
                () => admin.UpdateAsync(Values(updated.Row, true, updated.Other, new EntityReference("account", updated.Account), name: null)));

            var deleted = await FullRowAsync("delete");
            await admin.CreateAsync(Values(deleted.Row, false, deleted.Account, new EntityReference("contact", deleted.Contact)));
            await CrossesNothingAsync(changes, "delete f1 every value", [deleted.Row], () => admin.DeleteAsync(Table, deleted.Row));

            var row = Next("nn row");
            var a1 = Next("nn account 1");
            var a2 = Next("nn account 2");
            await admin.CreateAsync(new Entity(Table, row) { ["new_name"] = "nn row" });
            await AccountAsync(kit, a1, "nn account 1");
            await AccountAsync(kit, a2, "nn account 2");
            await CrossesNothingAsync(events, "associate new_f1audited_account from the row", [row, a1, a2],
                () => admin.ExecuteAsync(new AssociateRequest
                {
                    Target = new EntityReference(Table, row) { Name = "a row name the caller gave" }, Relationship = new Relationship(Many),
                    RelatedEntities = [new EntityReference("account", a1) { Name = "a name" }, new EntityReference("account", a2) { Name = "another" }],
                }));

            var user = await UserAsync(kit, "share user", "f1 share user", null, ("prvReadnew_f1audited", DepthMask.Basic));
            var shared = Next("grant to a user row");
            await admin.CreateAsync(new Entity(Table, shared) { ["new_name"] = "grant to a user" });
            await CrossesNothingAsync(events, "grant to a user", [shared],
                () => admin.ExecuteAsync(new GrantAccessRequest
                {
                    Target = new EntityReference(Table, shared) { Name = "a row name the caller gave" },
                    PrincipalAccess = new PrincipalAccess
                    {
                        Principal = new EntityReference("systemuser", user) { Name = "a user name the caller gave" },
                        AccessMask = AccessRights.ReadAccess | AccessRights.WriteAccess | AccessRights.AppendAccess | AccessRights.AppendToAccess,
                    },
                }));

            var role = await RoleAsync(kit, "add a privilege at Basic role", "f1 add a privilege at Basic", ("prvReadnew_f1audited", DepthMask.Basic));
            await CrossesNothingAsync(events, "add a privilege at Basic", [role],
                () => admin.ExecuteAsync(new AddPrivilegesRoleRequest
                {
                    RoleId = role, Privileges = [new RolePrivilege { PrivilegeName = "prvAppendnew_f1audited", Depth = PrivilegeDepth.Basic }],
                }));
        });

        // The organization's switch off: the writer says the write is not audited and writes no row (Review Focus 2).
        var was = await OrganizationAuditAsync(kit);
        await SetOrganizationAuditAsync(kit, false);
        try
        {
            await using var scope = kit.Services.CreateAsyncScope();
            var writer = scope.ServiceProvider.GetRequiredService<AuditWriter>();
            await using var session = await CoreSdkBridgeTests.Session.OpenAsync(kit.ConnectionString);
            var table = kit.Store.GetTable(Table)!;
            var off = Fixed(599);
            (await writer.IsAuditedAsync(session.S, table, default)).Should().BeFalse("the organization's auditing is off");
            await writer.WriteAsync(session.S, kit.Caller, 2, 2, new RecordReference { LogicalName = Table, Id = off },
                new AttributeChange(new Dictionary<string, object?> { ["new_whole"] = 42 }, new Dictionary<string, object?> { ["new_whole"] = 43 }), default);
            await using var cmd = session.S.Command($"SELECT COUNT(*) FROM data.audit WHERE objectid = '{off}'");
            Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture).Should().Be(0, "no row is written with the organization's auditing off");
        }
        finally
        {
            await SetOrganizationAuditAsync(kit, was);
        }

        // The six audit bridges are gone; the policy and the writer take and give no SDK type.
        const System.Reflection.BindingFlags All = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly;
        // The bridge type is gone: its last member moved to the serializer (S.2i2b, Decision 3).
        var bridges = typeof(Xrmd.Core.CoreOperations).Assembly.GetType("Xrmd.Core.CoreSdkBridges");
        bridges.Should().BeNull("the bridges went with S.2i2b");
        (bridges?.GetMembers(All) ?? []).Select(m => m.Name).Should().NotContain(
            ["IsAuditedAsync", "AuditedColumns", "WriteAuditAsync", "WriteRelationshipAuditAsync", "WriteShareAuditAsync", "WriteRolePrivilegesAuditAsync"]);
        static bool Sdk(Type type) =>
            type.Namespace is { } ns && (ElasticEdgeProbeTests.SdkNamespace.IsMatch(ns + ".") || ns.StartsWith("Xrmd.", StringComparison.Ordinal) && ns.EndsWith(".Sdk", StringComparison.Ordinal))
            || type.HasElementType && Sdk(type.GetElementType()!)
            || type.IsGenericType && type.GetGenericArguments().Any(Sdk);
        foreach (var type in new[] { typeof(AuditWriter), typeof(AuditPolicy) })
            foreach (var method in type.GetMethods(All).Cast<System.Reflection.MethodBase>().Concat(type.GetConstructors(All)))
            {
                var types = method.GetParameters().Select(p => p.ParameterType)
                    .Concat(method is System.Reflection.MethodInfo info ? [info.ReturnType] : []);
                types.Where(Sdk).Should().BeEmpty($"{type.Name}.{method.Name} takes and gives no SDK type");
            }
    }

    /// <summary>The policy, the writer and the core's audit call sites name no SDK type and call no SDK view or conversion.</summary>
    [Fact]
    public void Writer_files_are_sdk_free() => ShouldBeSdkFree(
        "src/Xrmd.Audit/AuditPolicy.cs", "src/Xrmd.Audit/AuditWriter.cs", "src/Xrmd.Core/CoreOperations.Create.cs",
        "src/Xrmd.Core/CoreOperations.Update.cs", "src/Xrmd.Core/CoreOperations.Delete.cs", "src/Xrmd.Core/CoreOperations.Write.cs",
        "src/Xrmd.Core/CoreOperations.Associate.cs", "src/Xrmd.Core/CoreOperations.Access.cs", "src/Xrmd.Core/CoreOperations.Roles.cs");
}
