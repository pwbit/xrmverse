using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Audit;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Records;
using Xrmd.Model.Security;
using Xrmd.Pipeline;
using Xrmd.Security;
using static Xrmd.Integration.Tests.SecurityTestHelper;
using static Xrmd.Integration.Tests.TestHelpers;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f2, Task 1: the probes of the audit reads (RetrieveAuditDetails, RetrieveRecordChangeHistory, RetrieveAttributeChangeHistory,
/// DeleteRecordChangeHistory and DeleteAuditData), written on the code before <c>AuditReader</c>, <c>AuditFieldSecurity</c> and
/// <c>AuditMessages</c> move from the SDK types onto the model; Tasks 2 to 4 keep them green and unchanged. Each test runs on the
/// shared organization with <c>new_f2audited</c>, made once (never deleted), and fixed ids for the rows it writes (<see cref="Fixed"/>:
/// messages 1xx, doors 2xx; before each case the rows of its ids and their audit rows are deleted). The organization's auditing is
/// switched on for the test and restored in a <c>finally</c>. The goldens are under <c>tests/fixtures/audit-read-golden/</c>: written
/// once, never rewritten (see its README).
/// </summary>
[Collection("xrmd")]
public sealed class AuditReadProbeTests(XrmdFixture fx)
{
    private const string Golden = "audit-read-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Table = "new_f2audited", TableId = "new_f2auditedid";
    private const string Many = "new_f2audited_account";
    private const string AccountLookup = "new_accountid";
    private const string Secret = "new_secret";
    private const string SoapPath = "XRMServices/2011/Organization.svc/web";
    private const int ChoiceA = 100000000, ChoiceB = 100000001, ChoiceC = 100000002;

    private static readonly SemaphoreSlim TableLock = new(1, 1);
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = false };
    private static readonly Regex IsoDate = new(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?");

    /// <summary>A fixed id: <c>d0d0d0d0-0000-4000-8000-0000000f2{n:D3}</c> (messages 1xx, doors 2xx).</summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-0000000f2{n:D3}"));

    private static List<Guid> Hundred(int hundred) => [.. Enumerable.Range(hundred * 100, 100).Select(Fixed)];

    private static string InList(IEnumerable<Guid> ids) => string.Join(", ", ids.Select(i => "'" + i.ToString("D") + "'"));

    private static readonly string[] Privileges =
    [
        "prvCreatenew_f2audited", "prvReadnew_f2audited", "prvWritenew_f2audited", "prvDeletenew_f2audited", "prvAppendnew_f2audited",
        "prvAppendTonew_f2audited", "prvAssignnew_f2audited", "prvSharenew_f2audited",
    ];

    // ---- the fixture table --------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>new_f2audited</c>, made once if absent (name fixed, never deleted): user-owned and audited, primary name <c>new_name</c>, the
    /// audited <c>new_text</c>, <c>new_big</c>, <c>new_choices</c>, <c>new_money</c>, the lookup <c>new_accountid</c>, the secured
    /// audited <c>new_secret</c> (no field security profile grants it) and the N:N <c>new_f2audited_account</c>.
    /// </summary>
    private static async Task EnsureTableAsync(CoreScenarioKit kit)
    {
        await TableLock.WaitAsync();
        try
        {
            var admin = kit.Admin;
            if (kit.Store.GetTable(Table) is null)
            {
                var entity = TestHelpers.Entity(Table, Table, "F2 audited");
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
            await ColumnAsync(new StringAttributeMetadata { LogicalName = "new_text", SchemaName = "new_Text", MaxLength = 100, DisplayName = Label("Text") });
            await ColumnAsync(new BigIntAttributeMetadata { LogicalName = "new_big", SchemaName = "new_Big", DisplayName = Label("Big") });
            await ColumnAsync(new MultiSelectPicklistAttributeMetadata
            {
                LogicalName = "new_choices", SchemaName = "new_Choices", DisplayName = Label("Choices"),
                OptionSet = new OptionSetMetadata([new OptionMetadata(Label("Alpha"), ChoiceA), new OptionMetadata(Label("Beta"), ChoiceB), new OptionMetadata(Label("Gamma"), ChoiceC)])
                {
                    IsGlobal = false, OptionSetType = OptionSetType.Picklist,
                },
            });
            await ColumnAsync(new MoneyAttributeMetadata
            {
                LogicalName = "new_money", SchemaName = "new_Money", DisplayName = Label("Money"), Precision = 2, PrecisionSource = 0,
            });
            await ColumnAsync(new StringAttributeMetadata
            {
                LogicalName = Secret, SchemaName = "new_Secret", MaxLength = 100, DisplayName = Label("Secret"), IsSecured = true,
            });
            if (!Has(AccountLookup))
                await admin.ExecuteAsync(new CreateOneToManyRequest
                {
                    OneToManyRelationship = new OneToManyRelationshipMetadata
                    {
                        SchemaName = "new_account_new_f2audited", ReferencedEntity = "account", ReferencingEntity = Table,
                        CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                    },
                    Lookup = new LookupAttributeMetadata { LogicalName = AccountLookup, SchemaName = AccountLookup, DisplayName = Label("Account") },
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

    /// <summary>Starts the kit on the shared organization with the table made and the base currency and the privileges of the table named.</summary>
    private async Task<CoreScenarioKit> StartAsync()
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTableAsync(kit);
        if (await kit.ScalarAsync("SELECT basecurrencyid FROM data.organization") is Guid currency) kit.Name(currency, "base currency");
        foreach (var privilege in Privileges.Concat(PrivilegeNames.Audit)) kit.Name(PrivilegeNames.IdOf(privilege), privilege);
        return kit;
    }

    // ---- arrangement helpers ------------------------------------------------------------------------------------------------

    /// <summary>Deletes the rows of <paramref name="ids"/> (<c>new_f2audited</c> and accounts through the service; the N:N rows, shares,
    /// field shares, team templates and currencies in SQL) and every audit row of them.</summary>
    private static async Task ForgetAsync(CoreScenarioKit kit, IEnumerable<Guid> ids)
    {
        var list = ids.ToList();
        if (list.Count == 0) return;
        var inList = InList(list);
        await kit.ExecAsync($"DELETE FROM data.{Many} WHERE {TableId} IN ({inList}) OR accountid IN ({inList})");
        await kit.ExecAsync($"DELETE FROM data.principalobjectaccess WHERE objectid IN ({inList})");
        await kit.ExecAsync($"DELETE FROM data.{FieldSecurityTables.Share} WHERE objectid IN ({inList})");
        await kit.ExecAsync($"DELETE FROM data.teamtemplate WHERE teamtemplateid IN ({inList})");
        await kit.ExecAsync($"DELETE FROM data.transactioncurrency WHERE transactioncurrencyid IN ({inList})");
        foreach (var table in new[] { Table, "account" })
            foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {table}id FROM data.{table} WHERE {table}id IN ({inList})"))
                await kit.Admin.DeleteAsync(table, (Guid)row[0]!);
        await kit.ExecAsync($"DELETE FROM data.audit WHERE objectid IN ({inList}) OR auditid IN ({inList})");
    }

    private static async Task<Guid> OrganizationIdAsync(CoreScenarioKit kit) => (Guid)(await kit.ScalarAsync("SELECT organizationid FROM data.organization"))!;

    private static async Task<bool> OrganizationAuditAsync(CoreScenarioKit kit) =>
        Convert.ToBoolean(await kit.ScalarAsync("SELECT isauditenabled FROM data.organization"), CultureInfo.InvariantCulture);

    private static async Task SetOrganizationAuditAsync(CoreScenarioKit kit, bool enabled) =>
        await kit.Admin.UpdateAsync(new Entity("organization", await OrganizationIdAsync(kit)) { ["isauditenabled"] = enabled });

    /// <summary>
    /// Runs <paramref name="body"/> with the organization's auditing on (restored in a <c>finally</c>), then, in a <c>finally</c>, the
    /// rows of the test's <paramref name="hundred"/>, the audit privileges granted and the principals it made are forgotten.
    /// </summary>
    private async Task AuditedAsync(CoreScenarioKit kit, int hundred, Func<Task> body)
    {
        await ForgetAsync(kit, Hundred(hundred));
        try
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
        finally
        {
            // Nested, so a failing step still runs the others: no grant or principal of a fixed name stays behind.
            try
            {
                await ForgetAsync(kit, Hundred(hundred));
            }
            finally
            {
                try
                {
                    await RevokeAuditPrivilegesAsync(fx);
                }
                finally
                {
                    await ForgetPrincipalsAsync(kit);
                }
            }
        }
    }

    /// <summary>A user in the root business unit named <paramref name="name"/> with <paramref name="privileges"/>, named
    /// <paramref name="role"/> in the goldens (its user id and its object id).</summary>
    private async Task<(Guid Id, Guid ObjectId)> UserAsync(CoreScenarioKit kit, string role, string name, params (string Privilege, DepthMask Depth)[] privileges)
    {
        var objectId = Guid.NewGuid();
        var id = await CreateUserAsync(kit.ConnectionString, kit.Cache, await RootBusinessUnitAsync(fx), objectId, userName: name);
        if (privileges.Length > 0) await GrantAsync(fx, id, team: false, privileges);
        kit.Name(id, role);
        kit.Name(objectId, role + " aad");
        _users.Add(id);
        return (id, objectId);
    }

    /// <summary>A role in the root business unit named <paramref name="name"/> with <paramref name="privileges"/>.</summary>
    private async Task<Guid> RoleAsync(CoreScenarioKit kit, string role, string name, params (string Privilege, DepthMask Depth)[] privileges)
    {
        var id = await CreateRoleAsync(kit.ConnectionString, kit.Cache, name, privileges);
        kit.Name(id, role);
        _roles.Add(id);
        return id;
    }

    private readonly List<Guid> _users = [], _roles = [];

    /// <summary>
    /// Removes in SQL the users and roles this test made (with the <c>grant-</c> roles <see cref="GrantAsync"/> gave them, their role
    /// assignments, shares, field shares and privileges) and every audit row of them.
    /// </summary>
    private async Task ForgetPrincipalsAsync(CoreScenarioKit kit)
    {
        var all = _users.Concat(_roles).ToList();
        if (all.Count == 0) return;
        var roles = _roles.ToList();
        if (_users.Count > 0)
            foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"""
                SELECT r.roleid FROM data.role r WHERE r.name LIKE 'grant-%'
                    AND r.roleid IN (SELECT roleid FROM data.systemuserroles WHERE systemuserid IN ({InList(_users)}))
                """))
                roles.Add((Guid)row[0]!);
        var everything = all.Concat(roles).Distinct().ToList();
        await kit.ExecAsync($"DELETE FROM data.audit WHERE objectid IN ({InList(everything)})");
        await kit.ExecAsync($"DELETE FROM data.principalobjectaccess WHERE principalid IN ({InList(everything)})");
        await kit.ExecAsync($"DELETE FROM data.{FieldSecurityTables.Share} WHERE principalid IN ({InList(everything)})");
        await kit.ExecAsync($"DELETE FROM data.systemuserroles WHERE systemuserid IN ({InList(everything)}) OR roleid IN ({InList(everything)})");
        await kit.ExecAsync($"DELETE FROM data.roleprivileges WHERE roleid IN ({InList(everything)})");
        await kit.ExecAsync($"DELETE FROM data.role WHERE roleid IN ({InList(everything)})");
        await kit.ExecAsync($"DELETE FROM data.systemuser WHERE systemuserid IN ({InList(everything)})");
        _users.Clear();
        _roles.Clear();
        kit.Cache.Invalidate();
    }

    /// <summary>A field share of <c>new_secret</c> on <paramref name="record"/> (read only) to the user <paramref name="principal"/>.</summary>
    private static async Task ShareSecretAsync(CoreScenarioKit kit, Guid record, Guid principal)
    {
        var table = kit.Store.GetEntity(Table)!;
        await TestSql.ExecAsync(kit.ConnectionString, $"""
            INSERT INTO data.{FieldSecurityTables.Share} (principalobjectattributeaccessid, objectid, objectidtype, objecttypecode,
                attributeid, principalid, principalidtype, readaccess, updateaccess)
            VALUES (@id, @record, @otc, @table, @attribute, @principal, 8, 1, 0)
            """, ("@id", Guid.NewGuid()), ("@record", record), ("@otc", table.ObjectTypeCode!.Value), ("@table", Table),
            ("@attribute", table.Attributes.Single(a => a.LogicalName == Secret).MetadataId!.Value), ("@principal", principal));
        kit.Cache.Invalidate();
    }

    /// <summary>
    /// Runs each write of an arrangement through <see cref="StepAsync"/>: the audit row it wrote on the watched records gets its own
    /// <c>createdon</c>, one second after the previous one's (starting at <see cref="StampBase"/>), so the history's order and the names
    /// <c>{a:audit n}</c> do not depend on the clock's resolution.
    /// </summary>
    private sealed class Stamper(CoreScenarioKit kit, Func<IEnumerable<Guid>> watched)
    {
        private readonly List<Guid> _stamped = [];
        private readonly DateTime _start = StampBase();

        public IReadOnlyList<Guid> Stamped => _stamped;

        /// <summary>The stamped rows by the name each step gave them.</summary>
        public Dictionary<string, Guid> ByName { get; } = [];

        /// <summary>A <c>createdon</c> later than every stamp of this arrangement, in the same quarter.</summary>
        public string Later => _start.AddSeconds(LaterThanStamps).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        public async Task StepAsync(Func<Task> write, string? name = null)
        {
            await write();
            var fresh = (await TestSql.RowsAsync(kit.ConnectionString, $"SELECT auditid FROM data.audit WHERE objectid IN ({InList(watched())})"))
                .Select(r => (Guid)r[0]!).Where(id => !_stamped.Contains(id)).ToList();
            fresh.Should().HaveCountLessThanOrEqualTo(1, "each write of the arrangement writes at most one audit row on the watched records");
            foreach (var id in fresh)
            {
                _stamped.Add(id);
                var at = _start.AddSeconds(_stamped.Count).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                await kit.ExecAsync($"UPDATE data.audit SET createdon = '{at}' WHERE auditid = '{id}'");
                kit.Name(id, name ?? "audit " + _stamped.Count);
                ByName[name ?? "audit " + _stamped.Count] = id;
                if (await kit.ScalarAsync($"SELECT transactionid FROM data.audit WHERE auditid = '{id}'") is Guid tx)
                    kit.Name(tx, "transaction of " + (name ?? "audit " + _stamped.Count));
            }
        }
    }

    /// <summary>The audit rows of <paramref name="objects"/> left, oldest first, by role.</summary>
    private static async Task<string> RowsLeftAsync(CoreScenarioKit kit, IEnumerable<Guid> objects)
    {
        var rows = await TestSql.RowsAsync(kit.ConnectionString,
            $"SELECT auditid FROM data.audit WHERE objectid IN ({InList(objects)}) ORDER BY createdon, auditid");
        return string.Create(CultureInfo.InvariantCulture, $"  audit rows left: {rows.Count}") +
               (rows.Count == 0 ? "" : " " + string.Join(", ", rows.Select(r => ((Guid)r[0]!).ToString("D")))) + "\n";
    }

    /// <summary>
    /// The first stamp of an arrangement: an hour before now, but never before the start of the current quarter, so no
    /// DeleteAuditData arrangement (which deletes every closed quarter) deletes an arranged row, whenever the test runs. The rows
    /// stamped after it (a few seconds, or <see cref="LaterThanStamps"/>) stay in the current quarter.
    /// </summary>
    private static DateTime StampBase()
    {
        var now = DateTime.UtcNow;
        var hourAgo = now.AddHours(-1);
        var quarter = QuarterStart(now);
        return hourAgo < quarter ? quarter : hourAgo;
    }

    /// <summary>Seconds after <see cref="StampBase"/> later than every stamp of an arrangement (a row that must be the newest).</summary>
    private const int LaterThanStamps = 600;

    /// <summary>The first instant (UTC) of the calendar quarter of <paramref name="utc"/>.</summary>
    private static DateTime QuarterStart(DateTime utc) => new(utc.Year, (utc.Month - 1) / 3 * 3 + 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// The arrangement of a DeleteAuditData case: the rows of every closed quarter deleted first (so the count is the case's), then one
    /// audit row of record <c>Fixed(n)</c> in each quarter of 2001 (<c>Fixed(n + 1)</c> to <c>Fixed(n + 4)</c>) and one now
    /// (<c>Fixed(n + 5)</c>), written in SQL.
    /// </summary>
    private static async Task OldQuartersAsync(CoreScenarioKit kit, int n)
    {
        await ForgetAsync(kit, Enumerable.Range(n, 6).Select(Fixed));
        await kit.Admin.ExecuteAsync(new DeleteAuditDataRequest { EndDate = QuarterStart(DateTime.UtcNow).AddTicks(-1) });
        var dates = new[]
        {
            ("2001 q1", new DateTime(2001, 2, 10, 12, 0, 0, DateTimeKind.Utc)), ("2001 q2", new DateTime(2001, 5, 10, 12, 0, 0, DateTimeKind.Utc)),
            ("2001 q3", new DateTime(2001, 8, 10, 12, 0, 0, DateTimeKind.Utc)), ("2001 q4", new DateTime(2001, 11, 10, 12, 0, 0, DateTimeKind.Utc)),
            ("this quarter", StampBase().AddSeconds(LaterThanStamps / 2)),
        };
        for (var i = 0; i < dates.Length; i++)
        {
            var (label, at) = dates[i];
            kit.Name(Fixed(n + 1 + i), label);
            await TestSql.ExecAsync(kit.ConnectionString, """
                INSERT INTO data.audit (auditid, createdon, action, operation, objectid, objectidtype, objecttypecode, userid, changedata,
                    transactionid, timetoliveinseconds)
                VALUES (@id, @createdon, 2, 2, @objectid, 1, 'account', @user, '{"v":1,"old":{},"new":{}}', @tx, -1)
                """, ("@id", Fixed(n + 1 + i)), ("@createdon", at), ("@objectid", Fixed(n)), ("@user", kit.Caller.UserId), ("@tx", Fixed(n)));
        }
    }

    // ---- dumps --------------------------------------------------------------------------------------------------------------

    /// <summary>Takes <c>createdon</c> (the time of the write) out of each audit record of <paramref name="value"/>.</summary>
    private static void WithoutCreatedOn(object? value)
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
    }

    /// <summary>A response (its CLR type, <c>ResponseName</c> and results with every public member) or the fault that replaced it.</summary>
    private static string ResponseText(OrganizationResponse? response, Exception? fault)
    {
        if (response is not null)
            foreach (var value in response.Results.Values)
                WithoutCreatedOn(value);
        return CoreDump.Response(response, fault, byName: true, fixedDates: true);
    }

    /// <summary>The response of <paramref name="call"/> or its fault, as <see cref="ResponseText"/>.</summary>
    private static async Task<string> CallAsync(Func<Task<OrganizationResponse>> call)
    {
        try
        {
            return ResponseText(await call(), null);
        }
        catch (Exception ex)
        {
            return ResponseText(null, ex);
        }
    }

    // ---- doors --------------------------------------------------------------------------------------------------------------

    /// <summary><paramref name="request"/> through <c>CoreSdkBoundary.ExecuteNonPipelineAsync</c> as <paramref name="caller"/>, in a
    /// transaction rolled back after.</summary>
    private static Task<OrganizationResponse> BoundaryAsync(CoreScenarioKit kit, OrganizationRequest request, Caller caller) =>
        RolledBackAsync(kit, (core, session, _) => CoreSdkBoundary.ExecuteNonPipelineAsync(core, request, caller, session));

    /// <summary><paramref name="body"/> with the host's <see cref="IPipelineCore"/> in a session of a transaction rolled back after.</summary>
    private static async Task<T> RolledBackAsync<T>(CoreScenarioKit kit, Func<IPipelineCore, DataSession, System.Data.Common.DbTransaction, Task<T>> body)
    {
        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<IPipelineCore>();
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var tx = await conn.BeginTransactionAsync();
        var session = new DataSession(conn, tx);
        try
        {
            return await body(core, session, tx);
        }
        finally
        {
            await tx.RollbackAsync();
            session.RolledBack();
        }
    }

    /// <summary>
    /// <paramref name="request"/> through the SOAP endpoint (an <c>Execute</c> envelope): the response deserialized as the client does
    /// it, or the SOAP fault (HTTP status, error code and message; its timestamp left out).
    /// </summary>
    private async Task<string> SoapAsync(OrganizationRequest request, Guid objectId)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, SoapPath)
        {
            Content = new StringContent(OrganizationSoapEndpointTests.Envelope(OrganizationSoapEndpointTests.Execute(request)), Encoding.UTF8, "text/xml"),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(objectId, fx.BaseUrl));
        using var response = await fx.Client.SendAsync(message);
        if (response.StatusCode == System.Net.HttpStatusCode.OK)
            return ResponseText(await OrganizationSoapEndpointTests.ExecuteResultAsync(response), null);
        XNamespace contracts = "http://schemas.microsoft.com/xrm/2011/Contracts";
        var fault = XDocument.Parse(await response.Content.ReadAsStringAsync()).Descendants(contracts + "OrganizationServiceFault").Single();
        var code = (int)fault.Element(contracts + "ErrorCode")!;
        return string.Create(CultureInfo.InvariantCulture, $"SOAP fault: {(int)response.StatusCode} 0x{code:X8} ") + CoreDump.Quote((string)fault.Element(contracts + "Message")!) + "\n";
    }

    private async Task<(int Status, string Body)> SendAsync(HttpMethod method, string path, string? json = null, Guid? objectId = null)
    {
        using var request = new HttpRequestMessage(method, Api + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(objectId ?? fx.AdminObjectId, fx.BaseUrl));
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await fx.Client.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>A JSON body as returned, re-written compact with its members in order; dates from 2024 on are <c>{date}</c>.</summary>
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
        return IsoDate.Replace(text, m => int.Parse(m.Value[..4], CultureInfo.InvariantCulture) >= CoreDump.FixedDateYear ? "{date}" : m.Value);
    }

    /// <summary>A Web API answer as one line: the status, then the JSON.</summary>
    private async Task<string> WebAsync(HttpMethod method, string path, string? json = null, Guid? objectId = null)
    {
        var (status, body) = await SendAsync(method, path, json, objectId);
        return string.Create(CultureInfo.InvariantCulture, $"Status: {status}\n  ") + Json(body) + "\n";
    }

    /// <summary>A <c>$batch</c> of one change set holding one POST of <paramref name="path"/> with <paramref name="json"/>: the status
    /// and the lines of the answer (boundaries left out).</summary>
    private async Task<string> ChangeSetAsync(string path, string json)
    {
        var batch = "--batch_f2\r\nContent-Type: multipart/mixed; boundary=changeset_f2\r\n\r\n--changeset_f2\r\n" +
                    "Content-Type: application/http\r\nContent-Transfer-Encoding: binary\r\nContent-ID: 1\r\n\r\n" +
                    $"POST {Api}{path} HTTP/1.1\r\nContent-Type: application/json; type=entry\r\n\r\n{json}\r\n" +
                    "--changeset_f2--\r\n--batch_f2--\r\n";
        using var message = new HttpRequestMessage(HttpMethod.Post, Api + "$batch");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
        message.Content = new StringContent(batch, Encoding.UTF8);
        message.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/mixed; boundary=\"batch_f2\"");
        using var answer = await fx.Client.SendAsync(message);
        var body = await answer.Content.ReadAsStringAsync();
        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"Status: {(int)answer.StatusCode}\n"));
        foreach (var line in body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Where(l => l.Length > 0 && !l.StartsWith("--", StringComparison.Ordinal)))
            text.Append("  ").Append(line.StartsWith("Content-Type: multipart/mixed", StringComparison.OrdinalIgnoreCase)
                ? "Content-Type: multipart/mixed; boundary={boundary}"
                : line.StartsWith('{') ? Json(line) : line).Append('\n');
        return text.ToString();
    }

    // ---- Step 2: the messages -----------------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 2, 3, 4 and 5 (<c>messages.txt</c>), through the organization service unless the line names another door: each
    /// message without each parameter and with each wrong type, the names in another case, an unknown audit id, the paging values, the
    /// cookies, an unknown name outside the pipeline; each privilege refusal and the attribute history of the secured column without its
    /// profile and with a field share; DeleteRecordChangeHistory and DeleteAuditData (with the audit rows of the case left after the
    /// call), both in a Web API change set; the SDK audit answers a caller sends in; the caller's request after one call of each
    /// message.
    /// </summary>
    [Fact]
    public async Task Audit_messages_are_todays()
    {
        await using var kit = await StartAsync();
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        var file = new StringBuilder();
        var row = Fixed(101);
        var deleted = Fixed(103);
        var empty = Fixed(104);
        kit.Name(row, "row");
        kit.Name(deleted, "deleted history row");
        kit.Name(empty, "record without rows");
        var admin = kit.Admin;

        await AuditedAsync(kit, 1, async () =>
        {
            // The row's history: a create and an update, each audit row stamped.
            var stamper = new Stamper(kit, () => [row]);
            await stamper.StepAsync(() => admin.CreateAsync(new Entity(Table, row)
            {
                ["new_name"] = "f2 messages row", ["new_text"] = "one", [Secret] = "secret one",
                ["new_choices"] = new OptionSetValueCollection([new OptionSetValue(ChoiceB)]),
            }));
            await stamper.StepAsync(() => admin.UpdateAsync(new Entity(Table, row) { ["new_text"] = "two", [Secret] = "secret two" }));
            var first = stamper.Stamped[0];
            var target = new EntityReference(Table, row);

            async Task CaseAsync(string door, string name, Func<Task<OrganizationResponse>> call, IEnumerable<Guid>? rowsOf = null,
                OrganizationRequest? caller = null)
            {
                file.Append(door).Append(' ').Append(name).Append(":\n").Append(await CallAsync(call));
                if (rowsOf is not null) file.Append(await RowsLeftAsync(kit, rowsOf));
                if (caller is not null) file.Append("  the caller's request after the call:\n").Append(CoreDump.RequestText(caller, fixedDates: true));
            }
            Task ServiceAsync(string name, OrganizationRequest request, IEnumerable<Guid>? rowsOf = null, bool dumpRequest = false) =>
                CaseAsync("service", name, () => admin.ExecuteAsync(request), rowsOf, dumpRequest ? request : null);
            static OrganizationRequest Raw(string name, params (string Key, object? Value)[] parameters)
            {
                var request = new OrganizationRequest(name);
                foreach (var (key, value) in parameters) request[key] = value;
                return request;
            }
            PagingInfo Page(int number, int count, bool total = false, string? cookie = null) =>
                new() { PageNumber = number, Count = count, ReturnTotalRecordCount = total, PagingCookie = cookie };

            // ---- Review Focus 2: the parameters --------------------------------------------------------------------------------
            await ServiceAsync("RetrieveAuditDetails", new RetrieveAuditDetailsRequest { AuditId = first }, dumpRequest: true);
            await ServiceAsync("RetrieveAuditDetails without AuditId", Raw("RetrieveAuditDetails"));
            await ServiceAsync("RetrieveAuditDetails with AuditId as a string", Raw("RetrieveAuditDetails", ("AuditId", first.ToString())));
            await ServiceAsync("RetrieveAuditDetails with AuditId null", Raw("RetrieveAuditDetails", ("AuditId", null)));
            await ServiceAsync("RetrieveAuditDetails of an unknown audit id", new RetrieveAuditDetailsRequest { AuditId = CoreScenarioKit.UnknownId });
            await ServiceAsync("retrieveauditdetails (the message name in lower case)", Raw("retrieveauditdetails", ("AuditId", first)));
            await ServiceAsync("RetrieveAuditDetails with auditid (the parameter name in lower case)", Raw("RetrieveAuditDetails", ("auditid", first)));

            await ServiceAsync("RetrieveRecordChangeHistory", new RetrieveRecordChangeHistoryRequest { Target = target }, dumpRequest: true);
            await ServiceAsync("RetrieveRecordChangeHistory without Target", Raw("RetrieveRecordChangeHistory"));
            await ServiceAsync("RetrieveRecordChangeHistory with Target as an Entity", Raw("RetrieveRecordChangeHistory", ("Target", new Entity(Table, row))));
            await ServiceAsync("RetrieveRecordChangeHistory with Target without an id", Raw("RetrieveRecordChangeHistory", ("Target", new EntityReference(Table, Guid.Empty))));
            await ServiceAsync("RetrieveRecordChangeHistory with Target without a table", Raw("RetrieveRecordChangeHistory", ("Target", new EntityReference { Id = row })));
            await ServiceAsync("RetrieveRecordChangeHistory with Target of an unknown table", Raw("RetrieveRecordChangeHistory", ("Target", new EntityReference("new_f2nosuchtable", row))));
            await ServiceAsync("RetrieveRecordChangeHistory with PagingInfo as a string", Raw("RetrieveRecordChangeHistory", ("Target", target), ("PagingInfo", "1")));
            await ServiceAsync("RetrieveRecordChangeHistory with PagingInfo as an AuditDetailCollection",
                Raw("RetrieveRecordChangeHistory", ("Target", target), ("PagingInfo", new AuditDetailCollection())));
            await ServiceAsync("RetrieveRecordChangeHistory with Count -1", new RetrieveRecordChangeHistoryRequest { Target = target, PagingInfo = Page(1, -1) });
            await ServiceAsync("RetrieveRecordChangeHistory with Count 0 (a page of 5000)", new RetrieveRecordChangeHistoryRequest { Target = target, PagingInfo = Page(1, 0, total: true) });
            await ServiceAsync("RetrieveRecordChangeHistory with Count 5001", new RetrieveRecordChangeHistoryRequest { Target = target, PagingInfo = Page(1, 5001) });
            await ServiceAsync("RetrieveRecordChangeHistory with PageNumber -1", new RetrieveRecordChangeHistoryRequest { Target = target, PagingInfo = Page(-1, 1) });
            await ServiceAsync("RetrieveRecordChangeHistory with PageNumber 0 (the first page)", new RetrieveRecordChangeHistoryRequest { Target = target, PagingInfo = Page(0, 1, total: true) });
            await ServiceAsync("RetrieveRecordChangeHistory page 1 of 1 with the total", new RetrieveRecordChangeHistoryRequest { Target = target, PagingInfo = Page(1, 1, total: true) });
            await ServiceAsync("RetrieveRecordChangeHistory page 2 of 1 with its own cookie",
                new RetrieveRecordChangeHistoryRequest { Target = target, PagingInfo = Page(2, 1, cookie: "<cookie page=\"1\" />") });
            await ServiceAsync("RetrieveRecordChangeHistory page 3 of 1 (past the end)", new RetrieveRecordChangeHistoryRequest { Target = target, PagingInfo = Page(3, 1, total: true) });
            await ServiceAsync("RetrieveRecordChangeHistory with a foreign cookie",
                new RetrieveRecordChangeHistoryRequest { Target = target, PagingInfo = Page(2, 1, cookie: "<cookie page=\"1\"><accountid last=\"{x}\" /></cookie>") });
            await ServiceAsync("retrieverecordchangehistory (the message name in lower case)", Raw("retrieverecordchangehistory", ("Target", target), ("PagingInfo", Page(1, 1))));
            await ServiceAsync("RetrieveRecordChangeHistory with target and paginginfo (the parameter names in lower case)",
                Raw("RetrieveRecordChangeHistory", ("target", target), ("paginginfo", Page(1, 1))));

            await ServiceAsync("RetrieveAttributeChangeHistory new_text",
                new RetrieveAttributeChangeHistoryRequest { Target = target, AttributeLogicalName = "new_text", PagingInfo = Page(1, 1, total: true) }, dumpRequest: true);
            await ServiceAsync("RetrieveAttributeChangeHistory without Target", Raw("RetrieveAttributeChangeHistory", ("AttributeLogicalName", "new_text")));
            await ServiceAsync("RetrieveAttributeChangeHistory without AttributeLogicalName", Raw("RetrieveAttributeChangeHistory", ("Target", target)));
            await ServiceAsync("RetrieveAttributeChangeHistory with AttributeLogicalName empty",
                Raw("RetrieveAttributeChangeHistory", ("Target", target), ("AttributeLogicalName", "")));
            await ServiceAsync("RetrieveAttributeChangeHistory with AttributeLogicalName a number",
                Raw("RetrieveAttributeChangeHistory", ("Target", target), ("AttributeLogicalName", 5)));
            await ServiceAsync("RetrieveAttributeChangeHistory of a column the table does not have",
                new RetrieveAttributeChangeHistoryRequest { Target = target, AttributeLogicalName = "new_nosuchcolumn" });
            await ServiceAsync("RetrieveAttributeChangeHistory of NEW_TEXT (the column name in upper case)",
                new RetrieveAttributeChangeHistoryRequest { Target = target, AttributeLogicalName = "NEW_TEXT" });
            await ServiceAsync("RetrieveAttributeChangeHistory page 2 of 1 past the end", new RetrieveAttributeChangeHistoryRequest
            {
                Target = target, AttributeLogicalName = "new_choices", PagingInfo = Page(2, 1, total: true),
            });

            // ---- Review Focus 4: the deletes ----------------------------------------------------------------------------------
            async Task HistoryRowAsync()
            {
                await ForgetAsync(kit, [deleted]);
                var s = new Stamper(kit, () => [deleted]);
                await s.StepAsync(() => admin.CreateAsync(new Entity(Table, deleted) { ["new_name"] = "f2 deleted history" }), "deleted history create");
                await s.StepAsync(() => admin.UpdateAsync(new Entity(Table, deleted) { ["new_text"] = "changed" }), "deleted history update");
            }
            await HistoryRowAsync();
            var deleteRequest = new DeleteRecordChangeHistoryRequest { Target = new EntityReference(Table, deleted) };
            await ServiceAsync("DeleteRecordChangeHistory of a row with two audit rows", deleteRequest, [deleted], dumpRequest: true);
            await ServiceAsync("DeleteRecordChangeHistory of the same row again", new DeleteRecordChangeHistoryRequest { Target = new EntityReference(Table, deleted) }, [deleted]);
            await ServiceAsync("DeleteRecordChangeHistory of a record with no audit rows", new DeleteRecordChangeHistoryRequest { Target = new EntityReference(Table, empty) }, [empty]);
            await ServiceAsync("DeleteRecordChangeHistory without Target", Raw("DeleteRecordChangeHistory"));
            await ServiceAsync("DeleteRecordChangeHistory with Target as an Entity", Raw("DeleteRecordChangeHistory", ("Target", new Entity(Table, deleted))));

            var quarters = Enumerable.Range(151, 5).Select(Fixed).ToList();
            async Task DeleteAuditDataAsync(string name, OrganizationRequest request, bool dumpRequest = false)
            {
                await OldQuartersAsync(kit, 150);
                await ServiceAsync(name, request, [Fixed(150)], dumpRequest);
            }
            await DeleteAuditDataAsync("DeleteAuditData until 2001-03-31T23:59:59 Utc (the last day of a quarter)",
                new DeleteAuditDataRequest { EndDate = new DateTime(2001, 3, 31, 23, 59, 59, DateTimeKind.Utc) }, dumpRequest: true);
            await DeleteAuditDataAsync("DeleteAuditData until 2001-06-29T12:00:00 Unspecified (the day before the last of a quarter)",
                new DeleteAuditDataRequest { EndDate = new DateTime(2001, 6, 29, 12, 0, 0, DateTimeKind.Unspecified) });
            await DeleteAuditDataAsync("DeleteAuditData until 2001-06-30T00:00:00 Unspecified (the last day of a quarter)",
                new DeleteAuditDataRequest { EndDate = new DateTime(2001, 6, 30, 0, 0, 0, DateTimeKind.Unspecified) });
            await DeleteAuditDataAsync("DeleteAuditData until 2001-11-15T12:00:00 Local (inside a quarter)",
                new DeleteAuditDataRequest { EndDate = new DateTime(2001, 11, 15, 12, 0, 0, DateTimeKind.Utc).ToLocalTime() });
            await DeleteAuditDataAsync("DeleteAuditData until DateTime.MaxValue (the closed quarters only)", new DeleteAuditDataRequest { EndDate = DateTime.MaxValue });
            await DeleteAuditDataAsync("DeleteAuditData until now (a date in the current quarter)", new DeleteAuditDataRequest { EndDate = DateTime.UtcNow });
            await DeleteAuditDataAsync("DeleteAuditData without EndDate", Raw("DeleteAuditData"));
            await DeleteAuditDataAsync("DeleteAuditData with EndDate as a string", Raw("DeleteAuditData", ("EndDate", "2001-06-30")));
            await ForgetAsync(kit, quarters.Append(Fixed(150)));

            // Both deletes in a Web API change set.
            await HistoryRowAsync();
            file.Append("webapi DeleteRecordChangeHistory in a change set:\n")
                .Append(await ChangeSetAsync("DeleteRecordChangeHistory",
                    $$$"""{"Target":{"@odata.type":"Microsoft.Dynamics.CRM.{{{Table}}}","{{{TableId}}}":"{{{deleted}}}"}}"""))
                .Append(await RowsLeftAsync(kit, [deleted]));
            await OldQuartersAsync(kit, 150);
            file.Append("webapi DeleteAuditData in a change set:\n")
                .Append(await ChangeSetAsync("DeleteAuditData", """{"EndDate":"2001-06-30T00:00:00Z"}"""))
                .Append(await RowsLeftAsync(kit, [Fixed(150)]));
            await ForgetAsync(kit, quarters.Append(Fixed(150)).Append(deleted));

            // An unknown name outside the pipeline, and the message names in another case, through the boundary.
            await CaseAsync("service", "RetrieveAuditHistory (no such message)", () => admin.ExecuteAsync(Raw("RetrieveAuditHistory", ("AuditId", first))));
            await CaseAsync("boundary", "RetrieveAuditHistory (no such message)", () => BoundaryAsync(kit, Raw("RetrieveAuditHistory", ("AuditId", first)), kit.Caller));
            await CaseAsync("boundary", "retrieveauditdetails (the message name in lower case)", () => BoundaryAsync(kit, Raw("retrieveauditdetails", ("AuditId", first)), kit.Caller));
            await CaseAsync("boundary", "RetrieveAuditDetails without AuditId", () => BoundaryAsync(kit, Raw("RetrieveAuditDetails"), kit.Caller));

            // A fault of each message sent with its name in lower case: the texts print the name as the caller wrote it.
            (string Name, OrganizationRequest Request)[] lowerCase =
            [
                ("retrieveauditdetails without AuditId", Raw("retrieveauditdetails")),
                ("retrieverecordchangehistory with PagingInfo as a string", Raw("retrieverecordchangehistory", ("Target", target), ("PagingInfo", "1"))),
                ("retrieverecordchangehistory with Target without an id", Raw("retrieverecordchangehistory", ("Target", new EntityReference(Table, Guid.Empty)))),
                ("retrieveattributechangehistory without AttributeLogicalName", Raw("retrieveattributechangehistory", ("Target", target))),
                ("deleterecordchangehistory without Target", Raw("deleterecordchangehistory")),
                ("deleteauditdata without EndDate", Raw("deleteauditdata")),
            ];
            foreach (var (name, request) in lowerCase)
            {
                await CaseAsync("service", name, () => admin.ExecuteAsync(request));
                await CaseAsync("boundary", name, () => BoundaryAsync(kit, request, kit.Caller));
            }

            // Which parameter is checked first: Target, then AttributeLogicalName, then PagingInfo.
            await ServiceAsync("RetrieveAttributeChangeHistory with Target as an Entity, no AttributeLogicalName and PagingInfo as a string",
                Raw("RetrieveAttributeChangeHistory", ("Target", new Entity(Table, row)), ("PagingInfo", "1")));
            await ServiceAsync("RetrieveAttributeChangeHistory without AttributeLogicalName and with PagingInfo as a string",
                Raw("RetrieveAttributeChangeHistory", ("Target", target), ("PagingInfo", "1")));

            // ---- Review Focus 3: who may read and delete ---------------------------------------------------------------------
            var read = ("prvReadnew_f2audited", DepthMask.Global);
            var (_, none) = await UserAsync(kit, "no audit", "f2 no audit", read);
            var (_, summaryOnly) = await UserAsync(kit, "summary only", "f2 summary only", read, (PrivilegeNames.ReadAuditSummary, DepthMask.Global));
            var (_, historyOnly) = await UserAsync(kit, "history only", "f2 history only", read, (PrivilegeNames.ReadRecordAuditHistory, DepthMask.Global));
            var (readerId, reader) = await UserAsync(kit, "reader", "f2 reader", read, (PrivilegeNames.ReadAuditSummary, DepthMask.Global),
                (PrivilegeNames.ReadRecordAuditHistory, DepthMask.Global));
            Task AsAsync(string who, Guid objectId, string name, OrganizationRequest request) =>
                CaseAsync("service", who + " " + name, () => ServiceFor(fx, objectId).ExecuteAsync(request));
            await AsAsync("no audit", none, "RetrieveAuditDetails", new RetrieveAuditDetailsRequest { AuditId = first });
            await AsAsync("no audit", none, "RetrieveAuditDetails without AuditId", Raw("RetrieveAuditDetails"));
            await AsAsync("no audit", none, "RetrieveRecordChangeHistory", new RetrieveRecordChangeHistoryRequest { Target = target });
            await AsAsync("no audit", none, "RetrieveRecordChangeHistory without Target", Raw("RetrieveRecordChangeHistory"));
            await AsAsync("no audit", none, "RetrieveAttributeChangeHistory", new RetrieveAttributeChangeHistoryRequest { Target = target, AttributeLogicalName = "new_text" });
            await AsAsync("no audit", none, "DeleteRecordChangeHistory", new DeleteRecordChangeHistoryRequest { Target = new EntityReference(Table, empty) });
            await AsAsync("no audit", none, "DeleteAuditData", new DeleteAuditDataRequest { EndDate = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
            await AsAsync("summary only", summaryOnly, "RetrieveRecordChangeHistory", new RetrieveRecordChangeHistoryRequest { Target = target });
            await AsAsync("summary only", summaryOnly, "RetrieveAttributeChangeHistory", new RetrieveAttributeChangeHistoryRequest { Target = target, AttributeLogicalName = "new_text" });
            await AsAsync("history only", historyOnly, "RetrieveAuditDetails", new RetrieveAuditDetailsRequest { AuditId = first });
            await AsAsync("history only", historyOnly, "RetrieveRecordChangeHistory", new RetrieveRecordChangeHistoryRequest { Target = target });
            // The privileges are demanded before the secured column is checked.
            await AsAsync("summary only", summaryOnly, "RetrieveAttributeChangeHistory new_secret",
                new RetrieveAttributeChangeHistoryRequest { Target = target, AttributeLogicalName = Secret });
            await AsAsync("history only", historyOnly, "RetrieveAttributeChangeHistory new_secret",
                new RetrieveAttributeChangeHistoryRequest { Target = target, AttributeLogicalName = Secret });

            // The secured column: hidden from the reader without its profile; its attribute history refused; then a field share.
            await AsAsync("reader", reader, "RetrieveAuditDetails of the create", new RetrieveAuditDetailsRequest { AuditId = first });
            await AsAsync("reader", reader, "RetrieveRecordChangeHistory", new RetrieveRecordChangeHistoryRequest { Target = target });
            await AsAsync("reader", reader, "RetrieveAttributeChangeHistory new_secret without its profile",
                new RetrieveAttributeChangeHistoryRequest { Target = target, AttributeLogicalName = Secret });
            await AsAsync("reader", reader, "RetrieveAttributeChangeHistory new_secret of a record with no audit rows without its profile",
                new RetrieveAttributeChangeHistoryRequest { Target = new EntityReference(Table, empty), AttributeLogicalName = Secret });
            await ShareSecretAsync(kit, row, readerId);
            await AsAsync("reader", reader, "RetrieveAttributeChangeHistory new_secret with a field share",
                new RetrieveAttributeChangeHistoryRequest { Target = target, AttributeLogicalName = Secret });
            await AsAsync("reader", reader, "RetrieveRecordChangeHistory with a field share", new RetrieveRecordChangeHistoryRequest { Target = target });
            await kit.ExecAsync($"DELETE FROM data.{FieldSecurityTables.Share} WHERE objectid = '{row}'");
            kit.Cache.Invalidate();

            // ---- Review Focus 5: SDK audit answers a caller sends in -----------------------------------------------------------
            await ServiceAsync("RetrieveAuditDetails with AuditId as an AttributeAuditDetail", Raw("RetrieveAuditDetails", ("AuditId", new AttributeAuditDetail())));
            await ServiceAsync("RetrieveRecordChangeHistory with PagingInfo as an AttributeAuditDetail",
                Raw("RetrieveRecordChangeHistory", ("Target", target), ("PagingInfo", new AttributeAuditDetail())));
            // Each of the five SDK audit types through each text that names a caller's value: the column type check, the condition
            // value texts (Equal, and a positive integer operator) and ExecuteCosmosSqlQuery's parameter types.
            (string Name, Func<object> Make)[] sdkTypes =
            [
                ("an AttributeAuditDetail", () => new AttributeAuditDetail()), ("a RelationshipAuditDetail", () => new RelationshipAuditDetail()),
                ("a ShareAuditDetail", () => new ShareAuditDetail()), ("a RolePrivilegeAuditDetail", () => new RolePrivilegeAuditDetail()),
                ("an AuditDetailCollection", () => new AuditDetailCollection()),
            ];
            foreach (var (name, make) in sdkTypes)
            {
                await CaseAsync("service", $"Create with {name} as the value of new_text",
                    async () => new CreateResponse { Results = { ["id"] = await admin.CreateAsync(new Entity(Table, Fixed(120)) { ["new_text"] = make() }) } },
                    [Fixed(120)]);
                var equal = new QueryExpression(Table) { ColumnSet = new ColumnSet("new_name") };
                equal.Criteria.AddCondition("new_name", ConditionOperator.Equal, make());
                await ServiceAsync($"RetrieveMultiple with {name} as the value of an Equal condition", new RetrieveMultipleRequest { Query = equal });
                var lastDays = new QueryExpression(Table) { ColumnSet = new ColumnSet("new_name") };
                lastDays.Criteria.AddCondition("createdon", ConditionOperator.LastXDays, make());
                await ServiceAsync($"RetrieveMultiple with {name} as the value of a LastXDays condition", new RetrieveMultipleRequest { Query = lastDays });
                await ServiceAsync($"ExecuteCosmosSqlQuery with {name} as a query parameter", Raw("ExecuteCosmosSqlQuery",
                    ("QueryText", "SELECT * FROM c WHERE c.new_name = @p"), ("EntityLogicalName", "new_ed1sensor"),
                    ("QueryParameters", new ParameterCollection { ["p"] = make() })));
            }
            await ServiceAsync("RetrieveMultiple with an AttributeAuditDetail as Query", Raw("RetrieveMultiple", ("Query", new AttributeAuditDetail())));
            await CaseAsync("pipeline", "RetrieveMultiple with an AttributeAuditDetail as Query", async () =>
            {
                var (response, fault) = await CoreScenarios.ViaPipelineAsync(kit, Raw("RetrieveMultiple", ("Query", new AttributeAuditDetail())));
                return fault is null ? response! : throw fault;
            });
            await CaseAsync("boundary core", "RetrieveMultiple with an AttributeAuditDetail as Query", () => RolledBackAsync(kit, (core, session, _) =>
                CoreSdkBoundary.ExecuteCoreAsync(core, Raw("RetrieveMultiple", ("Query", new AttributeAuditDetail())), kit.Caller, session)));
            await CaseAsync("service", "Create transactioncurrency with an AttributeAuditDetail exchangerate",
                async () => new CreateResponse
                {
                    Results =
                    {
                        ["id"] = await admin.CreateAsync(new Entity("transactioncurrency", Fixed(121))
                        {
                            ["currencyname"] = "f2 currency", ["isocurrencycode"] = "XF2", ["currencysymbol"] = "f", ["currencyprecision"] = 2,
                            ["exchangerate"] = new AttributeAuditDetail(),
                        }),
                    },
                }, [Fixed(121)]);
            await CaseAsync("service", "Create teamtemplate with an AttributeAuditDetail defaultaccessrightsmask",
                async () => new CreateResponse
                {
                    Results =
                    {
                        ["id"] = await admin.CreateAsync(new Entity("teamtemplate", Fixed(122))
                        {
                            ["teamtemplatename"] = "f2 template", ["objecttypecode"] = 1, ["defaultaccessrightsmask"] = new AttributeAuditDetail(),
                        }),
                    },
                }, [Fixed(122)]);
            await ServiceAsync("UpdateOptionValue with an AttributeAuditDetail Label", Raw("UpdateOptionValue",
                ("EntityLogicalName", Table), ("AttributeLogicalName", "new_choices"), ("Value", ChoiceA), ("Label", new AttributeAuditDetail())));
            await ServiceAsync("ExportSolution with an AttributeAuditDetail Managed", Raw("ExportSolution", ("SolutionName", "Default"), ("Managed", new AttributeAuditDetail())));
        });

        CoreDump.AssertGolden("messages.txt", kit.Normalize(file.ToString(), keepFixedDates: true), Golden);
    }

    // ---- Step 2: the doors --------------------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 1, 3 and 4 (<c>doors.txt</c>): one attribute, relationship, share and role privilege row (and a role privilege row
    /// whose stored depth is 9), then for the service, SOAP, the core boundary in a transaction (rolled back) and the Web API: the
    /// details, the history in two pages of two with the total count, the attribute history of <c>new_choices</c>, the reader's history
    /// (no profile for <c>new_secret</c>), DeleteRecordChangeHistory and DeleteAuditData with the rows left. The boundary adds an
    /// audited Update in the same transaction and a delete rolled back with it. Last, <c>AuditHistoryPlugin</c> on Update of the pipe
    /// table.
    /// </summary>
    [Fact]
    public async Task Audit_doors_are_todays()
    {
        await using var kit = await StartAsync();
        var file = new StringBuilder();
        var account = Fixed(201);
        var row = Fixed(202);
        kit.Name(account, "account");
        kit.Name(row, "row");
        var admin = kit.Admin;
        var set = kit.Store.GetEntity(Table)!.EntitySetName;

        await AuditedAsync(kit, 2, async () =>
        {
            var (sharer, _) = await UserAsync(kit, "share user", "f2 share user", ("prvReadnew_f2audited", DepthMask.Basic));
            var (_, readerObject) = await UserAsync(kit, "reader", "f2 reader", ("prvReadnew_f2audited", DepthMask.Global),
                (PrivilegeNames.ReadAuditSummary, DepthMask.Global), (PrivilegeNames.ReadRecordAuditHistory, DepthMask.Global));
            var readerCaller = await TestServices.CallerAsync(kit.Services, readerObject);
            var role = await RoleAsync(kit, "role", "f2 doors role");
            var deepRole = await RoleAsync(kit, "depth 9 role", "f2 doors depth role");
            await admin.CreateAsync(new Entity("account", account) { ["name"] = "f2 doors account" });

            // The arrangement: an attribute row (create, two updates), a relationship row, a share row, two role privilege rows.
            var stamper = new Stamper(kit, () => [row, role, deepRole]);
            await stamper.StepAsync(() => admin.CreateAsync(new Entity(Table, row)
            {
                ["new_name"] = "f2 doors row", ["new_text"] = "one", ["new_big"] = 9_000_000_000L,
                ["new_choices"] = new OptionSetValueCollection([new OptionSetValue(ChoiceC), new OptionSetValue(ChoiceA)]),
                ["new_money"] = new Money(12.34m), [AccountLookup] = new EntityReference("account", account), [Secret] = "secret one",
            }), "create");
            await stamper.StepAsync(() => admin.UpdateAsync(new Entity(Table, row)
            {
                ["new_text"] = "two", ["new_choices"] = new OptionSetValueCollection([new OptionSetValue(ChoiceB)]), [Secret] = "secret two",
            }), "update 1");
            await stamper.StepAsync(() => admin.UpdateAsync(new Entity(Table, row) { ["new_big"] = 7L, ["new_choices"] = null, ["new_money"] = null }), "update 2");
            await stamper.StepAsync(() => admin.ExecuteAsync(new AssociateRequest
            {
                Target = new EntityReference(Table, row), Relationship = new Relationship(Many), RelatedEntities = [new EntityReference("account", account)],
            }), "associate");
            await stamper.StepAsync(() => admin.ExecuteAsync(new GrantAccessRequest
            {
                Target = new EntityReference(Table, row),
                PrincipalAccess = new PrincipalAccess { Principal = new EntityReference("systemuser", sharer), AccessMask = AccessRights.ReadAccess | AccessRights.WriteAccess },
            }), "share");
            await stamper.StepAsync(() => admin.ExecuteAsync(new ModifyAccessRequest
            {
                Target = new EntityReference(Table, row),
                PrincipalAccess = new PrincipalAccess { Principal = new EntityReference("systemuser", sharer), AccessMask = AccessRights.ReadAccess },
            }), "share modified");
            await stamper.StepAsync(() => admin.ExecuteAsync(new AddPrivilegesRoleRequest
            {
                RoleId = role, Privileges = [new RolePrivilege { PrivilegeName = "prvReadnew_f2audited", Depth = PrivilegeDepth.Deep }],
            }), "role privilege");
            await stamper.StepAsync(() => admin.ExecuteAsync(new RemovePrivilegeRoleRequest
            {
                RoleId = role, PrivilegeId = PrivilegeNames.IdOf("prvReadnew_f2audited"),
            }), "role privilege removed");
            await stamper.StepAsync(() => admin.ExecuteAsync(new AddPrivilegesRoleRequest
            {
                RoleId = deepRole, Privileges = [new RolePrivilege { PrivilegeName = "prvWritenew_f2audited", Depth = PrivilegeDepth.Global }],
            }), "role privilege of depth 9");
            var audits = stamper.Stamped;
            audits.Should().HaveCount(9);
            var named = stamper.ByName;
            // The stored depth of the last row's grant set to 9, a depth the SDK does not define.
            var depth9 = named["role privilege of depth 9"];
            var stored = (string)(await kit.ScalarAsync($"SELECT changedata FROM data.audit WHERE auditid = '{depth9}'"))!;
            stored.Should().Contain("\"depth\":3");
            await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.audit SET changedata = @c WHERE auditid = @id",
                ("@c", stored.Replace("\"depth\":3", "\"depth\":9", StringComparison.Ordinal)), ("@id", depth9));
            file.Append("arranged: ").Append(string.Join(", ", audits.Select(a => a.ToString("D")))).Append('\n');

            var target = new EntityReference(Table, row);
            var details = new[]
            {
                ("attribute", named["create"]), ("attribute update", named["update 2"]), ("relationship", named["associate"]), ("share", named["share"]),
                ("modified share", named["share modified"]), ("role privilege", named["role privilege"]),
                ("removed role privilege", named["role privilege removed"]), ("role privilege of depth 9", depth9),
            };

            // ---- the SDK doors ------------------------------------------------------------------------------------------------
            var sdkDoors = new (string Door, Func<OrganizationRequest, bool, Task<string>> Call)[]
            {
                ("service", (r, asReader) => CallAsync(() => (asReader ? ServiceFor(fx, readerObject) : admin).ExecuteAsync(r))),
                ("soap", (r, asReader) => SoapAsync(r, asReader ? readerObject : fx.AdminObjectId)),
                ("boundary", (r, asReader) => CallAsync(() => BoundaryAsync(kit, r, asReader ? readerCaller : kit.Caller))),
            };
            var doorIndex = 0;
            foreach (var (door, call) in sdkDoors)
            {
                doorIndex++;
                async Task CaseAsync(string name, OrganizationRequest request, bool asReader = false) =>
                    file.Append(door).Append(' ').Append(name).Append(":\n").Append(await call(request, asReader));
                foreach (var (kind, audit) in details)
                    await CaseAsync("RetrieveAuditDetails of the " + kind + " row", new RetrieveAuditDetailsRequest { AuditId = audit });
                var page1 = new RetrieveRecordChangeHistoryRequest
                {
                    Target = target, PagingInfo = new PagingInfo { PageNumber = 1, Count = 2, ReturnTotalRecordCount = true },
                };
                await CaseAsync("RetrieveRecordChangeHistory page 1 of 2 with the total", page1);
                await CaseAsync("RetrieveRecordChangeHistory page 2 of 2 with the cookie", new RetrieveRecordChangeHistoryRequest
                {
                    Target = target, PagingInfo = new PagingInfo { PageNumber = 2, Count = 2, ReturnTotalRecordCount = true, PagingCookie = "<cookie page=\"1\" />" },
                });
                await CaseAsync("RetrieveAttributeChangeHistory new_choices", new RetrieveAttributeChangeHistoryRequest { Target = target, AttributeLogicalName = "new_choices" });
                await CaseAsync("reader RetrieveRecordChangeHistory (new_secret hidden)", new RetrieveRecordChangeHistoryRequest { Target = target }, asReader: true);

                // DeleteRecordChangeHistory of a row of its own, then DeleteAuditData, with the rows left after the call.
                var history = Fixed(210 + doorIndex);
                kit.Name(history, door + " delete row");
                await ForgetAsync(kit, [history]);
                var s = new Stamper(kit, () => [history]);
                await s.StepAsync(() => admin.CreateAsync(new Entity(Table, history) { ["new_name"] = "f2 doors delete" }), door + " delete create");
                await s.StepAsync(() => admin.UpdateAsync(new Entity(Table, history) { ["new_text"] = "changed" }), door + " delete update");
                await CaseAsync("DeleteRecordChangeHistory", new DeleteRecordChangeHistoryRequest { Target = new EntityReference(Table, history) });
                file.Append(await RowsLeftAsync(kit, [history]));
                await ForgetAsync(kit, [history]);
                await OldQuartersAsync(kit, 250);
                await CaseAsync("DeleteAuditData until 2001-06-30T00:00:00 Utc", new DeleteAuditDataRequest { EndDate = new DateTime(2001, 6, 30, 0, 0, 0, DateTimeKind.Utc) });
                file.Append(await RowsLeftAsync(kit, [Fixed(250)]));
                await ForgetAsync(kit, Enumerable.Range(250, 6).Select(Fixed));
            }

            // ---- the boundary in one transaction: an audited Update seen, a delete rolled back ----------------------------------
            await RolledBackAsync(kit, async (core, session, tx) =>
            {
                await CoreSdkBoundary.ExecuteCoreAsync(core, new UpdateRequest { Target = new Entity(Table, row) { ["new_text"] = "in the transaction" } },
                    kit.Caller, session);
                var conn = tx.Connection!;
                await using (var fresh = TestSql.Command(conn, tx,
                    $"SELECT auditid, transactionid FROM data.audit WHERE objectid = '{row}' AND auditid NOT IN ({InList(audits)})"))
                await using (var read = await fresh.ExecuteReaderAsync())
                    while (await read.ReadAsync())
                    {
                        kit.Name(read.GetGuid(0), "update in the transaction");
                        kit.Name(read.GetGuid(1), "transaction of the update in the transaction");
                    }
                // Its row is the newest whatever the clock did (the arranged rows have stamps of their own).
                await using (var stamp = TestSql.Command(conn, tx,
                    $"UPDATE data.audit SET createdon = '{stamper.Later}' WHERE objectid = '{row}' AND auditid NOT IN ({InList(audits)})"))
                    await stamp.ExecuteNonQueryAsync();
                var seen = await CallAsync(() => CoreSdkBoundary.ExecuteNonPipelineAsync(core, new RetrieveRecordChangeHistoryRequest
                {
                    Target = target, PagingInfo = new PagingInfo { PageNumber = 1, Count = 1, ReturnTotalRecordCount = true },
                }, kit.Caller, session));
                file.Append("boundary RetrieveRecordChangeHistory page 1 of 1 after an Update in the same transaction:\n").Append(seen);
                var deleted = await CallAsync(() => CoreSdkBoundary.ExecuteNonPipelineAsync(core, new DeleteRecordChangeHistoryRequest { Target = target }, kit.Caller, session));
                file.Append("boundary DeleteRecordChangeHistory of the row in the same transaction:\n").Append(deleted);
                await using (var count = TestSql.Command(conn, tx, $"SELECT COUNT(*) FROM data.audit WHERE objectid = '{row}'"))
                    file.Append(CultureInfo.InvariantCulture, $"  audit rows of the row in the transaction: {Convert.ToInt64(await count.ExecuteScalarAsync(), CultureInfo.InvariantCulture)}\n");
                return 0;
            });
            file.Append("after the rollback:\n").Append(await RowsLeftAsync(kit, [row]));

            // ---- the Web API --------------------------------------------------------------------------------------------------
            {
                var odataTarget = Uri.EscapeDataString($"{{'@odata.id':'{set}({row})'}}");
                string Paging(int page, string? cookie = null) => Uri.EscapeDataString(new JsonObject
                {
                    ["PageNumber"] = page, ["Count"] = 2, ["ReturnTotalRecordCount"] = true, ["PagingCookie"] = cookie,
                }.ToJsonString());
                foreach (var (kind, audit) in details)
                    file.Append("webapi GET audits(" + kind + " row)/RetrieveAuditDetails:\n")
                        .Append(await WebAsync(HttpMethod.Get, $"audits({audit})/Microsoft.Dynamics.CRM.RetrieveAuditDetails"));
                file.Append("webapi GET RetrieveRecordChangeHistory page 1 of 2 with the total:\n")
                    .Append(await WebAsync(HttpMethod.Get, $"RetrieveRecordChangeHistory(Target=@t,PagingInfo=@p)?@t={odataTarget}&@p={Paging(1)}"));
                file.Append("webapi GET RetrieveRecordChangeHistory page 2 of 2 with the cookie:\n")
                    .Append(await WebAsync(HttpMethod.Get, $"RetrieveRecordChangeHistory(Target=@t,PagingInfo=@p)?@t={odataTarget}&@p={Paging(2, "<cookie page=\"1\" />")}"));
                file.Append("webapi GET RetrieveAttributeChangeHistory new_choices:\n")
                    .Append(await WebAsync(HttpMethod.Get, $"RetrieveAttributeChangeHistory(Target=@t,AttributeLogicalName=@a)?@t={odataTarget}&@a='new_choices'"));
                file.Append("webapi reader GET RetrieveRecordChangeHistory (new_secret hidden):\n")
                    .Append(await WebAsync(HttpMethod.Get, $"RetrieveRecordChangeHistory(Target=@t)?@t={odataTarget}", objectId: readerObject));
                var history = Fixed(219);
                kit.Name(history, "webapi delete row");
                await ForgetAsync(kit, [history]);
                var s = new Stamper(kit, () => [history]);
                await s.StepAsync(() => admin.CreateAsync(new Entity(Table, history) { ["new_name"] = "f2 doors delete" }), "webapi delete create");
                await s.StepAsync(() => admin.UpdateAsync(new Entity(Table, history) { ["new_text"] = "changed" }), "webapi delete update");
                file.Append("webapi POST DeleteRecordChangeHistory:\n")
                    .Append(await WebAsync(HttpMethod.Post, "DeleteRecordChangeHistory",
                        $$$"""{"Target":{"@odata.type":"Microsoft.Dynamics.CRM.{{{Table}}}","{{{TableId}}}":"{{{history}}}"}}"""))
                    .Append(await RowsLeftAsync(kit, [history]));
                await ForgetAsync(kit, [history]);
                await OldQuartersAsync(kit, 250);
                file.Append("webapi POST DeleteAuditData until 2001-06-30T00:00:00Z:\n")
                    .Append(await WebAsync(HttpMethod.Post, "DeleteAuditData", """{"EndDate":"2001-06-30T00:00:00Z"}"""))
                    .Append(await RowsLeftAsync(kit, [Fixed(250)]));
                await ForgetAsync(kit, Enumerable.Range(250, 6).Select(Fixed));
            }

            // ---- the real plug-in -------------------------------------------------------------------------------------------
            await kit.EnsurePipeAsync();
            var pipe = Fixed(240);
            kit.Name(pipe, "pipe row");
            await admin.ExecuteAsync(new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = TestEntities.Pipe, IsAuditEnabled = new BooleanManagedProperty(true) } });
            try
            {
                await kit.ExecAsync($"DELETE FROM data.{TestEntities.Pipe} WHERE {TestEntities.Pipe}id = '{pipe}'");
                await kit.ExecAsync($"DELETE FROM data.audit WHERE objectid = '{pipe}'");
                var assembly = await PluginTestHelper.RegisterAssemblyAsync(admin, PluginTestHelper.TestPluginBytes);
                var type = await PluginTestHelper.RegisterTypeAsync(admin, assembly, "Xrmd.TestPlugins.AuditHistoryPlugin");
                await PluginTestHelper.RegisterStepAsync(admin, type, "Update", TestEntities.Pipe, 20);
                await admin.CreateAsync(new Entity(TestEntities.Pipe, pipe) { ["pb_name"] = "f2 audited" });
                await admin.UpdateAsync(new Entity(TestEntities.Pipe, pipe) { ["pb_name"] = "f2 changed" });
                file.Append("plugin AuditHistoryPlugin on Update at stage 20: pb_data ")
                    .Append(CoreDump.Quote((string?)await kit.ScalarAsync($"SELECT pb_data FROM data.{TestEntities.Pipe} WHERE {TestEntities.Pipe}id = '{pipe}'") ?? "null"))
                    .Append('\n');
            }
            finally
            {
                await PluginTestHelper.ClearAsync(fx);
                await admin.ExecuteAsync(new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = TestEntities.Pipe, IsAuditEnabled = new BooleanManagedProperty(false) } });
                await kit.ExecAsync($"DELETE FROM data.{TestEntities.Pipe} WHERE {TestEntities.Pipe}id = '{pipe}'");
                await kit.ExecAsync($"DELETE FROM data.audit WHERE objectid = '{pipe}'");
            }
        });

        CoreDump.AssertGolden("doors.txt", kit.Normalize(file.ToString(), keepFixedDates: true), Golden);
    }

    // ---- Task 2: the model twins of the audit answers ---------------------------------------------------------------------

    private static readonly Guid AuditA = Fixed(301), AuditB = Fixed(302), AuditC = Fixed(303), AuditD = Fixed(304);
    private static readonly Guid Row = Fixed(305), Account = Fixed(306), Other = Fixed(307), User = Fixed(308);
    private static readonly Guid PrivilegeA = Fixed(309), PrivilegeB = Fixed(310), Unit = Fixed(311);
    private static readonly DateTime Stamp = new(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);

    /// <summary>The <c>audit</c> record of an entry, on the model.</summary>
    private static Xrmd.Model.Records.Record ModelAudit(Guid id) => new("audit", id)
    {
        ["auditid"] = id, ["action"] = new ChoiceValue(2), ["operation"] = new ChoiceValue(2), ["objecttypecode"] = Table,
        ["objectid"] = new RecordReference { LogicalName = Table, Id = Row },
        ["userid"] = new RecordReference { LogicalName = "systemuser", Id = User, Name = "Test Admin" },
        FormattedValues = { ["action"] = "Update", ["userid"] = "Test Admin" },
    };

    /// <summary>The same <c>audit</c> record as today's reader writes it.</summary>
    private static Entity SdkAudit(Guid id) => new("audit", id)
    {
        ["auditid"] = id, ["action"] = new OptionSetValue(2), ["operation"] = new OptionSetValue(2), ["objecttypecode"] = Table,
        ["objectid"] = new EntityReference(Table, Row),
        ["userid"] = new EntityReference("systemuser", User) { Name = "Test Admin" },
        FormattedValues = { ["action"] = "Update", ["userid"] = "Test Admin" },
    };

    /// <summary>
    /// One entry of each kind and a collection of them, on the model, each with the SDK object today's reader builds for it
    /// (<c>new AttributeAuditDetail { … }</c>, <c>new RolePrivilege(depth, id, bu)</c>). The grants carry <paramref name="privilegeName"/>
    /// (null for an answer the reader builds, <c>""</c> for one read in from the SDK, whose constructor gives it).
    /// </summary>
    private static List<(string Kind, object Model, object Sdk)> AuditPairs(string? privilegeName)
    {
        var attribute = new AttributeAuditEntry
        {
            AuditRecord = ModelAudit(AuditA),
            OldValue = new Xrmd.Model.Records.Record(Table)
            {
                ["new_text"] = "before", ["new_number"] = 7, ["new_big"] = 9_000_000_000L, ["new_decimal"] = 1.25m, ["new_float"] = 2.5d,
                ["new_flag"] = true, ["new_guid"] = Other, ["new_date"] = Stamp, ["new_choice"] = new ChoiceValue(ChoiceA),
                ["new_choices"] = new ChoiceValues { new ChoiceValue(ChoiceA), new ChoiceValue(ChoiceC) }, ["new_money"] = new MoneyValue(12.5m),
                [AccountLookup] = new RecordReference { LogicalName = "account", Id = Account, Name = "Contoso" },
                FormattedValues = { ["new_choice"] = "Alpha", ["new_money"] = "$12.50", [AccountLookup] = "Contoso" },
            },
            NewValue = new Xrmd.Model.Records.Record(Table) { ["new_text"] = "after", FormattedValues = { ["new_text"] = "after" } },
            DeletedAttributes = { [0] = "new_gone", [2] = "new_other" },
        };
        var sdkAttribute = new AttributeAuditDetail
        {
            AuditRecord = SdkAudit(AuditA),
            OldValue = new Entity(Table)
            {
                ["new_text"] = "before", ["new_number"] = 7, ["new_big"] = 9_000_000_000L, ["new_decimal"] = 1.25m, ["new_float"] = 2.5d,
                ["new_flag"] = true, ["new_guid"] = Other, ["new_date"] = Stamp, ["new_choice"] = new OptionSetValue(ChoiceA),
                ["new_choices"] = new OptionSetValueCollection { new OptionSetValue(ChoiceA), new OptionSetValue(ChoiceC) }, ["new_money"] = new Money(12.5m),
                [AccountLookup] = new EntityReference("account", Account) { Name = "Contoso" },
                FormattedValues = { ["new_choice"] = "Alpha", ["new_money"] = "$12.50", [AccountLookup] = "Contoso" },
            },
            NewValue = new Entity(Table) { ["new_text"] = "after", FormattedValues = { ["new_text"] = "after" } },
        };
        sdkAttribute.DeletedAttributes[0] = "new_gone";
        sdkAttribute.DeletedAttributes[2] = "new_other";

        var relationship = new RelationshipAuditEntry
        {
            AuditRecord = ModelAudit(AuditB), RelationshipName = Many,
            TargetRecords = { new RecordReference { LogicalName = "account", Id = Account }, new RecordReference { LogicalName = "account", Id = Other } },
        };
        var sdkRelationship = new RelationshipAuditDetail { AuditRecord = SdkAudit(AuditB), RelationshipName = Many };
        sdkRelationship.TargetRecords.Add(new EntityReference("account", Account));
        sdkRelationship.TargetRecords.Add(new EntityReference("account", Other));

        var share = new ShareAuditEntry
        {
            AuditRecord = ModelAudit(AuditC), Principal = new RecordReference { LogicalName = "systemuser", Id = User, Name = "Test Admin" },
            OldPrivileges = AccessMask.ReadAccess, NewPrivileges = AccessMask.ReadAccess | AccessMask.WriteAccess,
        };
        var sdkShare = new ShareAuditDetail
        {
            AuditRecord = SdkAudit(AuditC), Principal = new EntityReference("systemuser", User) { Name = "Test Admin" },
            OldPrivileges = AccessRights.ReadAccess, NewPrivileges = AccessRights.ReadAccess | AccessRights.WriteAccess,
        };

        var role = new RolePrivilegeAuditEntry
        {
            AuditRecord = ModelAudit(AuditD),
            OldRolePrivileges = [new PrivilegeGrant(PrivilegeA, privilegeName, Unit, PrivilegeScope.Deep)],
            NewRolePrivileges = [new PrivilegeGrant(PrivilegeA, privilegeName, Unit, PrivilegeScope.Deep), new PrivilegeGrant(PrivilegeB, privilegeName, Unit, (PrivilegeScope)9)],
        };
        var sdkRole = new RolePrivilegeAuditDetail
        {
            AuditRecord = SdkAudit(AuditD),
            OldRolePrivileges = [new RolePrivilege((int)PrivilegeDepth.Deep, PrivilegeA, Unit)],
            NewRolePrivileges = [new RolePrivilege((int)PrivilegeDepth.Deep, PrivilegeA, Unit), new RolePrivilege(9, PrivilegeB, Unit)],
        };

        var collection = new AuditEntryCollection
        {
            AuditDetails = { attribute, relationship, share, role }, MoreRecords = true, PagingCookie = "<cookie page=\"2\" />", TotalRecordCount = 7,
        };
        var sdkCollection = new AuditDetailCollection { MoreRecords = true, PagingCookie = "<cookie page=\"2\" />", TotalRecordCount = 7 };
        foreach (var detail in new AuditDetail[] { sdkAttribute, sdkRelationship, sdkShare, sdkRole }) sdkCollection.AuditDetails.Add(detail);

        return
        [
            ("attribute", attribute, sdkAttribute), ("relationship", relationship, sdkRelationship), ("share", share, sdkShare),
            ("role privileges", role, sdkRole), ("collection", collection, sdkCollection),
        ];
    }

    /// <summary>Review Focus 1: each twin written out (by the converter and through the mirror) is the SDK object today's reader builds.</summary>
    [Fact]
    public void Audit_entries_write_out_as_todays_details()
    {
        foreach (var (kind, model, sdk) in AuditPairs(null))
        {
            var expected = CoreDump.ValueText("Value", sdk);
            CoreDump.ValueText("Value", SdkRecords.ValueToSdk(model)).Should().Be(expected, "the converter writes the {0} entry", kind);

            var mirror = new SdkMirror();
            var isCollection = model is AuditEntryCollection;
            var (name, result) = isCollection ? ("RetrieveRecordChangeHistory", "AuditDetailCollection") : ("RetrieveAuditDetails", "AuditDetail");
            var response = new Xrmd.Model.Messages.Response { Name = name, Results = { [result] = model } };
            OrganizationResponse typed = isCollection ? new RetrieveRecordChangeHistoryResponse() : new RetrieveAuditDetailsResponse();
            mirror.Pair(response, typed);
            mirror.Out(response).Should().BeSameAs(typed);
            CoreDump.ValueText("Value", typed.Results[result]).Should().Be(expected, "the mirror writes the {0} entry", kind);
        }

        var role = (RolePrivilegeAuditDetail)SdkRecords.ValueToSdk(AuditPairs(null).Single(p => p.Kind == "role privileges").Model)!;
        role.NewRolePrivileges.Should().AllSatisfy(p =>
        {
            p.PrivilegeName.Should().Be("");
            p.RecordFilterUniqueName.Should().Be("");
        });
        role.NewRolePrivileges[1].Depth.Should().Be((PrivilegeDepth)9);
        var named = new RolePrivilegeAuditEntry { NewRolePrivileges = [new PrivilegeGrant(PrivilegeA, "prvReadAccount", Unit, PrivilegeScope.Global)] };
        ((RolePrivilegeAuditDetail)SdkRecords.ValueToSdk(named)!).NewRolePrivileges[0].PrivilegeName.Should().Be("prvReadAccount");
    }

    /// <summary>
    /// Each SDK detail reads in (through the mirror and the converter) as the twin with the same members; written back out into the
    /// paired SDK object, it keeps the members the twin does not carry.
    /// </summary>
    [Fact]
    public void Audit_entries_read_in_from_sdk_details()
    {
        foreach (var (kind, model, sdk) in AuditPairs(""))
        {
            var expected = CoreDump.ValueText("Value", model);
            CoreDump.ValueText("Value", new SdkMirror().In(sdk)).Should().Be(expected, "the mirror reads the {0} detail", kind);
            CoreDump.ValueText("Value", SdkRecords.ValueToModel(sdk)).Should().Be(expected, "the converter reads the {0} detail", kind);
        }

        var detail = (AttributeAuditDetail)AuditPairs("").Single(p => p.Kind == "attribute").Sdk;
        detail.InvalidNewValueAttributes.Add("x");
        detail.LocLabelLanguageCode = 1036;
        var mirror = new SdkMirror();
        var twin = (AttributeAuditEntry)mirror.In(detail)!;
        twin.DeletedAttributes.Remove(2);
        twin.NewValue!["new_text"] = "changed";
        mirror.Out(twin).Should().BeSameAs(detail);
        detail.InvalidNewValueAttributes.Should().Equal("x");
        detail.LocLabelLanguageCode.Should().Be(1036);
        detail.DeletedAttributes.Should().ContainSingle().Which.Should().Be(new KeyValuePair<int, string>(0, "new_gone"));
        detail.NewValue["new_text"].Should().Be("changed");

        // Every kind read in and written back out lands in the caller's own object.
        foreach (var (kind, _, sdk) in AuditPairs(""))
        {
            var roundTrip = new SdkMirror();
            roundTrip.Out(roundTrip.In(sdk)).Should().BeSameAs(sdk, "the {0} detail is written back into the caller's object", kind);
        }

        // An answer the model cannot twin is its own twin, as before: a relationship detail with a null target, and a collection
        // holding the base detail, a null detail, such a relationship detail or a detail of another kind.
        var nullTarget = new RelationshipAuditDetail { RelationshipName = Many };
        nullTarget.TargetRecords.Add(null!);
        AuditDetailCollection Holding(AuditDetail? element)
        {
            var collection = new AuditDetailCollection();
            collection.AuditDetails.Add(new ShareAuditDetail());
            collection.AuditDetails.Add(element!);
            return collection;
        }
        var withNullTarget = new RelationshipAuditDetail { RelationshipName = Many };
        withNullTarget.TargetRecords.Add(null!);
        foreach (var own in new object[] { nullTarget, Holding(new AuditDetail()), Holding(null), Holding(withNullTarget), Holding(new OtherAuditDetail()) })
        {
            new SdkMirror().In(own).Should().BeSameAs(own);
            SdkRecords.ValueToModel(own).Should().BeSameAs(own);
        }
    }

    /// <summary>An SDK detail of a kind the model does not twin (a caller's subclass of the base detail).</summary>
    private sealed class OtherAuditDetail : AuditDetail;

    /// <summary>
    /// Fix round 1 (I1): a caller's role privilege detail read in and written back keeps its grant arrays and grants, their record
    /// filter members and a null name; a fresh detail still gets today's constructor-built grants.
    /// </summary>
    [Fact]
    public void Audit_role_privileges_written_back_keep_the_callers_grants()
    {
        var filter = Fixed(312);
        RolePrivilege Grant(Guid id, PrivilegeDepth depth) =>
            new() { PrivilegeId = id, BusinessUnitId = Unit, Depth = depth, PrivilegeName = null, RecordFilterId = filter, RecordFilterUniqueName = "new_filter" };
        var oldGrants = new[] { Grant(PrivilegeA, PrivilegeDepth.Basic) };
        var newGrants = new[] { Grant(PrivilegeA, PrivilegeDepth.Basic), Grant(PrivilegeB, PrivilegeDepth.Global) };
        var detail = new RolePrivilegeAuditDetail { AuditRecord = SdkAudit(AuditD), OldRolePrivileges = oldGrants, NewRolePrivileges = newGrants };
        var elements = newGrants.ToArray();

        var mirror = new SdkMirror();
        var twin = (RolePrivilegeAuditEntry)mirror.In(detail)!;
        twin.NewRolePrivileges![1] = twin.NewRolePrivileges[1] with { Depth = PrivilegeScope.Deep };
        mirror.Out(twin).Should().BeSameAs(detail);

        detail.OldRolePrivileges.Should().BeSameAs(oldGrants);
        detail.NewRolePrivileges.Should().BeSameAs(newGrants);
        detail.NewRolePrivileges.Should().Equal(elements, ReferenceEquals);
        detail.NewRolePrivileges[1].Depth.Should().Be(PrivilegeDepth.Deep);
        foreach (var grant in detail.OldRolePrivileges.Concat(detail.NewRolePrivileges))
        {
            grant.RecordFilterId.Should().Be(filter);
            grant.RecordFilterUniqueName.Should().Be("new_filter");
            grant.PrivilegeName.Should().BeNull();
        }

        // A length change writes a new array, as today's reader built it.
        twin.NewRolePrivileges = [new PrivilegeGrant(PrivilegeA, null, Unit, PrivilegeScope.Local)];
        mirror.Out(twin);
        detail.NewRolePrivileges.Should().NotBeSameAs(newGrants);
        detail.NewRolePrivileges.Should().ContainSingle().Which.PrivilegeName.Should().Be("");
    }

    /// <summary>Review Focus 5: every map that names a model value's SDK type in a fault text names the twins' SDK classes.</summary>
    [Fact]
    public void Audit_twins_keep_sdk_names()
    {
        foreach (var (kind, model, sdk) in AuditPairs(null))
        {
            var type = sdk.GetType();
            SdkTypeNames.Of(model.GetType()).Should().Be(type.Name, "the {0} twin", kind);
            SdkTypeNames.FullName(model).Should().Be(type.FullName, "the {0} twin", kind);
            SdkTypeNames.Text(model).Should().Be(sdk.ToString(), "the {0} twin", kind);
            Xrmd.Core.Validation.EntityValidator.TypeName(model).Should().Be(type.Name, "the {0} twin", kind);
            var store = () => ChangeData.Serialize(new AttributeChange(new Dictionary<string, object?>(), new Dictionary<string, object?> { ["new_x"] = model }));
            store.Should().Throw<NotSupportedException>().Which.Message.Should().Contain($"({type.Name})");
        }
    }

    // ---- Task 3: the reader and field security on the model ---------------------------------------------------------------

    /// <summary>
    /// Review Focus 1: the reader answers on the model. The rows of the doors probe's arrangement (its target's six rows and a role
    /// privilege row whose stored depth is set to 9 in SQL), read by <see cref="AuditReader.DetailAsync"/> and
    /// <see cref="AuditReader.HistoryAsync"/> directly: each kind is its model entry with the model values, names and formatted values
    /// <c>doors.txt</c> shows for it, and the history gives its pages, cookies and total; a deleted column and a deleted table as in
    /// <c>AuditReaderTests</c>.
    /// </summary>
    [Fact]
    public async Task Reader_answers_on_the_model()
    {
        await using var kit = await StartAsync();
        var account = Fixed(401);
        var row = Fixed(402);
        var admin = kit.Admin;

        await AuditedAsync(kit, 4, async () =>
        {
            var (sharer, _) = await UserAsync(kit, "share user", "f2 model share user", ("prvReadnew_f2audited", DepthMask.Basic));
            var role = await RoleAsync(kit, "depth 9 role", "f2 model depth role");
            await admin.CreateAsync(new Entity("account", account) { ["name"] = "f2 model account" });
            var stamper = new Stamper(kit, () => [row, role]);
            await stamper.StepAsync(() => admin.CreateAsync(new Entity(Table, row)
            {
                ["new_name"] = "f2 model row", ["new_text"] = "one", ["new_big"] = 9_000_000_000L,
                ["new_choices"] = new OptionSetValueCollection([new OptionSetValue(ChoiceC), new OptionSetValue(ChoiceA)]),
                ["new_money"] = new Money(12.34m), [AccountLookup] = new EntityReference("account", account),
            }), "create");
            await stamper.StepAsync(() => admin.UpdateAsync(new Entity(Table, row)
            {
                ["new_text"] = "two", ["new_choices"] = new OptionSetValueCollection([new OptionSetValue(ChoiceB)]),
            }), "update 1");
            await stamper.StepAsync(() => admin.UpdateAsync(new Entity(Table, row) { ["new_big"] = 7L, ["new_choices"] = null, ["new_money"] = null }), "update 2");
            await stamper.StepAsync(() => admin.ExecuteAsync(new AssociateRequest
            {
                Target = new EntityReference(Table, row), Relationship = new Relationship(Many), RelatedEntities = [new EntityReference("account", account)],
            }), "associate");
            await stamper.StepAsync(() => admin.ExecuteAsync(new GrantAccessRequest
            {
                Target = new EntityReference(Table, row),
                PrincipalAccess = new PrincipalAccess { Principal = new EntityReference("systemuser", sharer), AccessMask = AccessRights.ReadAccess | AccessRights.WriteAccess },
            }), "share");
            await stamper.StepAsync(() => admin.ExecuteAsync(new ModifyAccessRequest
            {
                Target = new EntityReference(Table, row),
                PrincipalAccess = new PrincipalAccess { Principal = new EntityReference("systemuser", sharer), AccessMask = AccessRights.ReadAccess },
            }), "share modified");
            await stamper.StepAsync(() => admin.ExecuteAsync(new AddPrivilegesRoleRequest
            {
                RoleId = role, Privileges = [new RolePrivilege { PrivilegeName = "prvWritenew_f2audited", Depth = PrivilegeDepth.Global }],
            }), "role privilege of depth 9");
            var named = stamper.ByName;
            var depth9 = named["role privilege of depth 9"];
            var stored = (string)(await kit.ScalarAsync($"SELECT changedata FROM data.audit WHERE auditid = '{depth9}'"))!;
            stored.Should().Contain("\"depth\":3");
            await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.audit SET changedata = @c WHERE auditid = @id",
                ("@c", stored.Replace("\"depth\":3", "\"depth\":9", StringComparison.Ordinal)), ("@id", depth9));

            var reader = kit.Services.GetRequiredService<AuditReader>();
            await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
            var session = new DataSession(conn, null);

            // The attribute row: model values typed by the column, with their formatted values; the audit record on the model.
            var created = (await reader.DetailAsync(session, named["create"], default)).Should().BeOfType<AttributeAuditEntry>().Subject;
            created.OldValue!.LogicalName.Should().Be(Table);
            created.OldValue.Attributes.Should().BeEmpty();
            var image = created.NewValue!;
            image.LogicalName.Should().Be(Table);
            image.Id.Should().Be(Guid.Empty);
            image["new_big"].Should().BeOfType<long>().Which.Should().Be(9_000_000_000L);
            image["new_choices"].Should().BeOfType<ChoiceValues>().Which.Select(o => o.Value).Should().Equal(ChoiceC, ChoiceA);
            image["new_money"].Should().BeOfType<MoneyValue>().Which.Value.ToString(CultureInfo.InvariantCulture).Should().Be("12.3400");
            var lookup = image[AccountLookup].Should().BeOfType<RecordReference>().Subject;
            (lookup.LogicalName, lookup.Id, lookup.Name).Should().Be(("account", account, "f2 model account"));
            image["new_text"].Should().Be("one");
            image.FormattedValues["new_big"].Should().Be("9,000,000,000");
            image.FormattedValues["new_choices"].Should().Be("Gamma; Alpha");
            image.FormattedValues["new_money"].Should().Be("12.34");
            image.FormattedValues[AccountLookup].Should().Be("f2 model account");
            image.FormattedValues.Should().NotContainKey("new_text");
            created.DeletedAttributes.Should().BeEmpty();
            var audit = created.AuditRecord!;
            (audit.LogicalName, audit.Id).Should().Be(("audit", named["create"]));
            audit.Attributes.Keys.Should().Equal("auditid", "createdon", "action", "operation", "objectid", "objecttypecode", "userid", "changedata", "transactionid");
            audit["action"].Should().Be(new ChoiceValue(1));
            audit["operation"].Should().Be(new ChoiceValue(1));
            audit["objecttypecode"].Should().Be(Table);
            var objectId = audit["objectid"].Should().BeOfType<RecordReference>().Subject;
            (objectId.LogicalName, objectId.Id, objectId.Name).Should().Be((Table, row, (string?)null));
            var user = audit["userid"].Should().BeOfType<RecordReference>().Subject;
            (user.LogicalName, user.Name).Should().Be(("systemuser", "Test Admin"));
            audit.FormattedValues["action"].Should().Be("Create");
            audit.FormattedValues["operation"].Should().Be("Create");
            audit.FormattedValues["userid"].Should().Be("Test Admin");

            var updated = (await reader.DetailAsync(session, named["update 2"], default)).Should().BeOfType<AttributeAuditEntry>().Subject;
            updated.OldValue!.Attributes.Keys.Should().Equal("new_big", "new_choices", "new_money");
            updated.NewValue!.Attributes.Keys.Should().Equal("new_big");
            updated.NewValue["new_big"].Should().BeOfType<long>().Which.Should().Be(7L);
            updated.OldValue.FormattedValues["new_choices"].Should().Be("Beta");

            // The other kinds.
            var relationship = (await reader.DetailAsync(session, named["associate"], default)).Should().BeOfType<RelationshipAuditEntry>().Subject;
            relationship.RelationshipName.Should().Be(Many);
            var related = relationship.TargetRecords.Should().ContainSingle().Subject;
            (related.LogicalName, related.Id, related.Name).Should().Be(("account", account, (string?)null));
            relationship.AuditRecord!.FormattedValues["action"].Should().Be("Associate Entities");

            var share = (await reader.DetailAsync(session, named["share"], default)).Should().BeOfType<ShareAuditEntry>().Subject;
            (share.Principal!.LogicalName, share.Principal.Id, share.Principal.Name).Should().Be(("systemuser", sharer, (string?)null));
            share.OldPrivileges.Should().Be(AccessMask.None);
            share.NewPrivileges.Should().Be(AccessMask.ReadAccess | AccessMask.WriteAccess);
            var modified = (await reader.DetailAsync(session, named["share modified"], default)).Should().BeOfType<ShareAuditEntry>().Subject;
            modified.OldPrivileges.Should().Be(AccessMask.ReadAccess | AccessMask.WriteAccess);
            modified.NewPrivileges.Should().Be(AccessMask.ReadAccess);

            var privileges = (await reader.DetailAsync(session, depth9, default)).Should().BeOfType<RolePrivilegeAuditEntry>().Subject;
            privileges.OldRolePrivileges.Should().BeEmpty();
            var grant = privileges.NewRolePrivileges.Should().ContainSingle().Subject;
            grant.PrivilegeId.Should().Be(PrivilegeNames.IdOf("prvWritenew_f2audited"));
            grant.Depth.Should().Be((PrivilegeScope)9);
            grant.PrivilegeName.Should().BeNull();
            grant.BusinessUnitId.Should().Be(await RootBusinessUnitAsync(fx));
            privileges.AuditRecord!.FormattedValues["action"].Should().Be("Add Privileges to Role");

            // The history: pages, cookies and total as doors.txt shows them.
            var target = new RecordReference { LogicalName = Table, Id = row };
            var page1 = await reader.HistoryAsync(session, target, null,
                new Xrmd.Model.Query.QueryPaging { PageNumber = 1, Count = 2, ReturnTotalRecordCount = true }, default);
            page1.AuditDetails.Select(d => d.AuditRecord!.Id).Should().Equal(named["share modified"], named["share"]);
            (page1.MoreRecords, page1.PagingCookie, page1.TotalRecordCount).Should().Be((true, "<cookie page=\"1\" />", 6));
            var page2 = await reader.HistoryAsync(session, target, null,
                new Xrmd.Model.Query.QueryPaging { PageNumber = 2, Count = 2, ReturnTotalRecordCount = true, PagingCookie = "<cookie page=\"1\" />" }, default);
            page2.AuditDetails.Select(d => d.AuditRecord!.Id).Should().Equal(named["associate"], named["update 2"]);
            page2.AuditDetails[0].Should().BeOfType<RelationshipAuditEntry>();
            page2.AuditDetails[1].Should().BeOfType<AttributeAuditEntry>();
            (page2.MoreRecords, page2.PagingCookie, page2.TotalRecordCount).Should().Be((true, "<cookie page=\"2\" />", 6));
            var choices = await reader.HistoryAsync(session, target, "new_choices", null, default);
            choices.AuditDetails.Select(d => d.AuditRecord!.Id).Should().Equal(named["update 2"], named["update 1"], named["create"]);
            choices.AuditDetails.Cast<AttributeAuditEntry>().Should().AllSatisfy(d =>
            {
                d.OldValue!.Attributes.Keys.Should().BeSubsetOf(["new_choices"]);
                d.NewValue!.Attributes.Keys.Should().BeSubsetOf(["new_choices"]);
            });
            (choices.MoreRecords, choices.PagingCookie, choices.TotalRecordCount).Should().Be((false, "<cookie page=\"1\" />", -1));

            // A deleted column and a deleted table.
            var change = new AttributeChange(
                new Dictionary<string, object?> { ["new_gone"] = "a", ["new_text"] = "x" },
                new Dictionary<string, object?> { ["new_gone"] = "b", ["new_text"] = "y" });
            var gone = AuditReader.AttributeDetail(kit.Store.GetTable(Table), Table, change, tables: kit.Store.GetTable);
            gone.DeletedAttributes.Should().Equal(new Dictionary<int, string> { [0] = "new_gone" });
            gone.OldValue!.Attributes.Keys.Should().Equal("new_text");
            gone.NewValue!.Attributes.Keys.Should().Equal("new_text");
            var noTable = AuditReader.AttributeDetail(null, "new_f2gonetable", change);
            noTable.OldValue!.LogicalName.Should().Be("new_f2gonetable");
            noTable.OldValue.Attributes.Should().BeEmpty();
            noTable.NewValue!.Attributes.Should().BeEmpty();
            noTable.DeletedAttributes.Should().Equal(new Dictionary<int, string> { [0] = "new_gone", [1] = "new_text" });
        });
    }

    /// <summary>
    /// Review Focus 3: <see cref="AuditFieldSecurity.Hide"/> on a model entry leaves what it left on the SDK detail before S.2f2: the
    /// hidden column out of both images and their formatted values, out of <c>DeletedAttributes</c> (the other positions kept, not
    /// renumbered) and out of the <c>changedata</c> (the text of <c>doors.txt</c>'s reader case for the same change); nothing removed
    /// for an empty set; an unreadable <c>changedata</c> hidden whole.
    /// </summary>
    [Fact]
    public void Field_security_hides_on_the_model()
    {
        static Xrmd.Model.Records.Record Image(ChoiceValues choices, string secret, string text, string formatted) => new(Table)
        {
            ["new_choices"] = choices, [Secret] = secret, ["new_text"] = text,
            FormattedValues = { ["new_choices"] = formatted, [Secret] = secret },
        };
        AttributeAuditEntry Entry(string changeData) => new()
        {
            AuditRecord = new Xrmd.Model.Records.Record("audit", AuditA)
            {
                ["auditid"] = AuditA, ["objecttypecode"] = Table, ["objectid"] = new RecordReference { LogicalName = Table, Id = Row },
                ["changedata"] = changeData,
            },
            OldValue = Image([new ChoiceValue(ChoiceC), new ChoiceValue(ChoiceA)], "secret one", "one", "Gamma; Alpha"),
            NewValue = Image([new ChoiceValue(ChoiceB)], "secret two", "two", "Beta"),
            DeletedAttributes = { [0] = "new_gone", [1] = Secret, [2] = "new_older" },
        };
        var stored = ChangeData.Serialize(new AttributeChange(
            new Dictionary<string, object?> { ["new_choices"] = new ChoiceValues { new(ChoiceC), new(ChoiceA) }, [Secret] = "secret one", ["new_text"] = "one" },
            new Dictionary<string, object?> { ["new_choices"] = new ChoiceValues { new(ChoiceB) }, [Secret] = "secret two", ["new_text"] = "two" }));
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Secret };

        var entry = Entry(stored);
        AuditFieldSecurity.Hide(entry, hidden);
        entry.OldValue!.Attributes.Keys.Should().Equal("new_choices", "new_text");
        entry.OldValue.FormattedValues.Should().Equal(new Dictionary<string, string> { ["new_choices"] = "Gamma; Alpha" });
        entry.NewValue!.Attributes.Keys.Should().Equal("new_choices", "new_text");
        entry.NewValue.FormattedValues.Should().Equal(new Dictionary<string, string> { ["new_choices"] = "Beta" });
        entry.DeletedAttributes.Should().Equal(new Dictionary<int, string> { [0] = "new_gone", [2] = "new_older" });
        const string withoutSecret =
            """{"v":1,"old":{"new_choices":{"$options":[100000002,100000000]},"new_text":"one"},"new":{"new_choices":{"$options":[100000001]},"new_text":"two"}}""";
        entry.AuditRecord!["changedata"].Should().Be(withoutSecret);

        // Written out at the edge, the SDK detail holds the same.
        var sdk = (AttributeAuditDetail)SdkRecords.ValueToSdk(entry)!;
        sdk.OldValue.Attributes.Keys.Should().Equal("new_choices", "new_text");
        sdk.OldValue.FormattedValues.Keys.Should().Equal("new_choices");
        sdk.NewValue.Attributes.Keys.Should().Equal("new_choices", "new_text");
        sdk.NewValue.FormattedValues.Keys.Should().Equal("new_choices");
        sdk.DeletedAttributes.Should().Equal(new Dictionary<int, string> { [0] = "new_gone", [2] = "new_older" });
        sdk.AuditRecord.GetAttributeValue<string>("changedata").Should().Be(withoutSecret);

        // Nothing to hide: nothing removed.
        var untouched = Entry(stored);
        AuditFieldSecurity.Hide(untouched, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        untouched.OldValue!.Attributes.Keys.Should().Equal("new_choices", Secret, "new_text");
        untouched.NewValue!.FormattedValues.Keys.Should().Equal("new_choices", Secret);
        untouched.DeletedAttributes.Keys.Should().Equal(0, 1, 2);
        untouched.AuditRecord!["changedata"].Should().Be(stored);

        // Change data that cannot be read is hidden whole (fails closed).
        var unreadable = Entry("not change data");
        AuditFieldSecurity.Hide(unreadable, hidden);
        unreadable.AuditRecord!.Attributes.Should().ContainKey("changedata").WhoseValue.Should().BeNull();
        var unreadableSdk = (AttributeAuditDetail)SdkRecords.ValueToSdk(unreadable)!;
        unreadableSdk.AuditRecord.Attributes.Should().ContainKey("changedata").WhoseValue.Should().BeNull();
    }

    /// <summary>The reader and field security on audit data name no SDK type and call no SDK view or conversion.</summary>
    [Fact]
    public void Reader_files_are_sdk_free() =>
        AuditWriteProbeTests.ShouldBeSdkFree("src/Xrmd.Audit/AuditReader.cs", "src/Xrmd.Core/AuditFieldSecurity.cs");

    // ---- Task 4: the audit messages on the model; they leave the bridge --------------------------------------------------------

    /// <summary>The six file messages: what the bridge keeps once the audit messages left it (S.2f2, Decision 5).</summary>
    private static readonly string[] FileMessages =
        ["InitializeFileBlocksUpload", "UploadBlock", "CommitFileBlocksUpload", "DeleteFile", "InitializeFileBlocksDownload", "DownloadBlock"];

    /// <summary>The five audit messages and their typed responses.</summary>
    private static readonly (string Name, Type Type)[] TypedAuditResponses =
    [
        ("RetrieveAuditDetails", typeof(RetrieveAuditDetailsResponse)), ("RetrieveRecordChangeHistory", typeof(RetrieveRecordChangeHistoryResponse)),
        ("RetrieveAttributeChangeHistory", typeof(RetrieveAttributeChangeHistoryResponse)),
        ("DeleteRecordChangeHistory", typeof(DeleteRecordChangeHistoryResponse)), ("DeleteAuditData", typeof(DeleteAuditDataResponse)),
    ];

    /// <summary>A model request named <paramref name="name"/> with <paramref name="parameters"/>.</summary>
    private static Xrmd.Model.Messages.Request ModelRequest(string name, params (string Key, object? Value)[] parameters)
    {
        var request = new Xrmd.Model.Messages.Request { Name = name };
        foreach (var (key, value) in parameters) request.Parameters[key] = value;
        return request;
    }

    /// <summary>
    /// Review Focus 1, Decision 5: the bridge keeps the six file messages only and no message answered outside the pipeline; each audit
    /// message has its typed response, named with its name; through the core's model entry each runs on the model request (the SDK
    /// handler seam <see cref="CoreHandOff.HandlerRequest"/> never fires) and answers a model response of its name; the SDK handler of
    /// the non-pipeline messages and its bridge are gone, and <c>AuditMessages.ExecuteAsync</c> takes a model request. What each door
    /// answers stays as <c>doors.txt</c> pins it (<see cref="Audit_doors_are_todays"/>, byte-identical).
    /// </summary>
    [Fact]
    public async Task Audit_messages_left_the_bridge()
    {
        CoreSdkMessages.Bridged.Should().BeEquivalentTo(FileMessages);
        CoreSdkMessages.Bridged.Should().HaveCount(6);
        CoreSdkMessages.Bridged.Should().NotContain(CoreOperations.NonPipelineMessages);
        AuditMessages.Messages.Should().Equal(TypedAuditResponses.Select(t => t.Name));
        foreach (var (name, type) in TypedAuditResponses)
        {
            var typed = CoreResponses.Typed(name);
            typed.Should().BeOfType(type, name);
            typed.ResponseName.Should().Be(name);
        }
        const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static;
        typeof(CoreOperations).GetMethods(all).Select(m => m.Name).Should().NotContain("ExecuteNonPipelineSdkAsync");
        typeof(CoreSdkMessages).GetMethods(all).Select(m => m.Name).Should().NotContain("ExecuteNonPipelineAsync");
        var execute = typeof(AuditMessages).GetMethods(all).Where(m => m.Name == "ExecuteAsync").Should().ContainSingle().Subject;
        execute.GetParameters()[0].ParameterType.Should().Be(typeof(Xrmd.Model.Messages.Request));
        execute.ReturnType.Should().Be(typeof(Task<Xrmd.Model.Messages.Response>));

        await using var kit = await StartAsync();
        var target = new RecordReference { LogicalName = Table, Id = Fixed(598) };
        var requests = new[]
        {
            ModelRequest("RetrieveAuditDetails", ("AuditId", Fixed(599))),
            ModelRequest("RetrieveRecordChangeHistory", ("Target", target),
                ("PagingInfo", new Xrmd.Model.Query.QueryPaging { PageNumber = 1, Count = 2, ReturnTotalRecordCount = true })),
            ModelRequest("RetrieveAttributeChangeHistory", ("Target", target), ("AttributeLogicalName", "new_text")),
            ModelRequest("DeleteRecordChangeHistory", ("Target", target)),
            ModelRequest("DeleteAuditData", ("EndDate", new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc))),
        };
        var handled = new List<string?>();
        CoreHandOff.HandlerRequest.Value = r => handled.Add(r.RequestName);
        try
        {
            foreach (var request in requests)
            {
                var (response, fault) = await RolledBackAsync(kit, async (core, session, _) =>
                {
                    try
                    {
                        return ((Xrmd.Model.Messages.Response?)await core.ExecuteNonPipelineAsync(request, kit.Caller, session, default), (Exception?)null);
                    }
                    catch (Exception ex)
                    {
                        return (null, ex);
                    }
                });
                SdkMirror.For(request).Should().BeNull("{0} crosses no mirror", request.Name);
                if (request.Name == "RetrieveAuditDetails")
                {
                    fault.Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>().Which.HttpStatus.Should().Be(404);
                    continue;
                }
                fault.Should().BeNull(request.Name);
                response!.Name.Should().Be(request.Name);
                response.GetType().Should().Be(typeof(Xrmd.Model.Messages.Response), "{0} answers a model response", request.Name);
            }
            handled.Should().BeEmpty("no audit message reaches an SDK handler");
        }
        finally
        {
            CoreHandOff.HandlerRequest.Value = null;
        }
    }

    /// <summary>
    /// Review Focus 2, Decision 5: the parameters are read on the model request, with today's texts (the SDK name of the paging type in
    /// the wrong-type text; a record where a reference belongs is missing); a name that is no message answered outside the pipeline is
    /// refused by the core's model dispatch with today's text, before any crossing. Every other parameter case stays as
    /// <c>messages.txt</c> pins it (<see cref="Audit_messages_are_todays"/>, byte-identical).
    /// </summary>
    [Fact]
    public async Task Audit_parameters_are_read_on_the_model()
    {
        await using var kit = await StartAsync();
        var audit = kit.Services.GetRequiredService<AuditMessages>();
        var target = new RecordReference { LogicalName = Table, Id = Fixed(597) };

        async Task<Exception?> FaultAsync(Xrmd.Model.Messages.Request request)
        {
            try
            {
                await audit.ExecuteAsync(request, kit.Caller, null, default);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        var paging = await FaultAsync(ModelRequest("RetrieveRecordChangeHistory", ("Target", target), ("PagingInfo", "page 1")));
        paging.Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>().Which.Message
            .Should().Be("The parameter 'PagingInfo' of request 'RetrieveRecordChangeHistory' must be a PagingInfo.");
        var lower = await FaultAsync(ModelRequest("retrieveattributechangehistory", ("Target", target), ("AttributeLogicalName", "new_text"),
            ("PagingInfo", new AuditEntryCollection())));
        lower.Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>().Which.Message
            .Should().Be("The parameter 'PagingInfo' of request 'retrieveattributechangehistory' must be a PagingInfo.");
        var record = await FaultAsync(ModelRequest("DeleteRecordChangeHistory", ("Target", new Xrmd.Model.Records.Record(Table, target.Id))));
        record.Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>().Which.Message
            .Should().Be("Required parameter 'Target' of request 'DeleteRecordChangeHistory' is missing or of the wrong type.");
        var auditId = await FaultAsync(ModelRequest("RetrieveAuditDetails", ("AuditId", Fixed(597).ToString())));
        auditId.Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>().Which.Message
            .Should().Be("Required parameter 'AuditId' of request 'RetrieveAuditDetails' is missing or of the wrong type.");
        var other = await FaultAsync(ModelRequest("WhoAmI"));
        other.Should().BeOfType<NotSupportedException>().Which.Message.Should().Be("Request 'WhoAmI' is not an audit message.");

        var unknown = ModelRequest("NoSuchMessage");
        var handled = new List<string?>();
        CoreHandOff.HandlerRequest.Value = r => handled.Add(r.RequestName);
        try
        {
            var refused = await RolledBackAsync(kit, async (core, session, _) =>
            {
                try
                {
                    await core.ExecuteNonPipelineAsync(unknown, kit.Caller, session, default);
                    return (Exception?)null;
                }
                catch (Exception ex)
                {
                    return ex;
                }
            });
            refused.Should().BeOfType<NotSupportedException>().Which.Message.Should().Be("Request 'NoSuchMessage' is not supported yet.");
        }
        finally
        {
            CoreHandOff.HandlerRequest.Value = null;
        }
        SdkMirror.For(unknown).Should().BeNull("the refusal comes before any crossing");
        handled.Should().BeEmpty();
    }

    /// <summary>
    /// Review Focus 4: through the core boundary in a transaction (as a plug-in calls), the history sees an audited Update the
    /// transaction has not committed, and a DeleteRecordChangeHistory is undone by the rollback; the caller gets today's typed
    /// response, whose entries are the SDK classes.
    /// </summary>
    [Fact]
    public async Task Plugin_session_is_kept()
    {
        await using var kit = await StartAsync();
        var row = Fixed(501);
        await AuditedAsync(kit, 5, async () =>
        {
            await kit.Admin.CreateAsync(new Entity(Table, row) { ["new_name"] = "f2 session row", ["new_text"] = "one" });
            var committed = Convert.ToInt64(await kit.ScalarAsync($"SELECT COUNT(*) FROM data.audit WHERE objectid = '{row}'"), CultureInfo.InvariantCulture);
            committed.Should().Be(1);
            var target = new EntityReference(Table, row);
            await RolledBackAsync(kit, async (core, session, tx) =>
            {
                await CoreSdkBoundary.ExecuteCoreAsync(core, new UpdateRequest { Target = new Entity(Table, row) { ["new_text"] = "in the transaction" } },
                    kit.Caller, session);
                var history = await CoreSdkBoundary.ExecuteNonPipelineAsync(core, new RetrieveRecordChangeHistoryRequest { Target = target }, kit.Caller, session);
                var typed = history.Should().BeOfType<RetrieveRecordChangeHistoryResponse>().Subject;
                typed.ResponseName.Should().Be("RetrieveRecordChangeHistory");
                var collection = typed.Results["AuditDetailCollection"].Should().BeOfType<AuditDetailCollection>().Subject;
                collection.AuditDetails.Should().HaveCount(2).And.AllBeOfType<AttributeAuditDetail>();
                collection.AuditDetails.Cast<AttributeAuditDetail>().Select(d => d.NewValue.GetAttributeValue<string>("new_text"))
                    .Should().Contain("in the transaction", "the history reads in the caller's session");

                var deleted = await CoreSdkBoundary.ExecuteNonPipelineAsync(core, new DeleteRecordChangeHistoryRequest { Target = target }, kit.Caller, session);
                deleted.Should().BeOfType<DeleteRecordChangeHistoryResponse>().Which.Results["DeletedEntriesCount"].Should().Be(2);
                await using var count = TestSql.Command(tx.Connection!, tx, $"SELECT COUNT(*) FROM data.audit WHERE objectid = '{row}'");
                Convert.ToInt64(await count.ExecuteScalarAsync(), CultureInfo.InvariantCulture).Should().Be(0);
                return 0;
            });
            Convert.ToInt64(await kit.ScalarAsync($"SELECT COUNT(*) FROM data.audit WHERE objectid = '{row}'"), CultureInfo.InvariantCulture)
                .Should().Be(committed, "the delete rolled back with the caller's transaction");
        });
    }

    /// <summary>
    /// Decision 7: a model caller without a mirror (the core's model entry) gets the model entries in its model response:
    /// RetrieveAuditDetails an <see cref="AttributeAuditEntry"/>, RetrieveRecordChangeHistory an <see cref="AuditEntryCollection"/>.
    /// </summary>
    [Fact]
    public async Task Model_caller_gets_model_entries()
    {
        await using var kit = await StartAsync();
        var row = Fixed(601);
        await AuditedAsync(kit, 6, async () =>
        {
            await kit.Admin.CreateAsync(new Entity(Table, row) { ["new_name"] = "f2 model caller row", ["new_text"] = "one" });
            var auditId = (Guid)(await kit.ScalarAsync($"SELECT auditid FROM data.audit WHERE objectid = '{row}'"))!;
            var target = new RecordReference { LogicalName = Table, Id = row };
            var detailRequest = ModelRequest("RetrieveAuditDetails", ("AuditId", auditId));
            var historyRequest = ModelRequest("RetrieveRecordChangeHistory", ("Target", target));
            var (detail, history) = await RolledBackAsync(kit, async (core, session, _) =>
                (await core.ExecuteNonPipelineAsync(detailRequest, kit.Caller, session, default),
                    await core.ExecuteNonPipelineAsync(historyRequest, kit.Caller, session, default)));

            detail.Name.Should().Be("RetrieveAuditDetails");
            var entry = detail.Results["AuditDetail"].Should().BeOfType<AttributeAuditEntry>().Subject;
            entry.AuditRecord!.Id.Should().Be(auditId);
            entry.NewValue!["new_text"].Should().Be("one");
            history.Name.Should().Be("RetrieveRecordChangeHistory");
            var collection = history.Results["AuditDetailCollection"].Should().BeOfType<AuditEntryCollection>().Subject;
            collection.AuditDetails.Should().ContainSingle().Which.Should().BeOfType<AttributeAuditEntry>()
                .Which.AuditRecord!.Id.Should().Be(auditId);
            SdkMirror.For(detailRequest).Should().BeNull();
            SdkMirror.For(historyRequest).Should().BeNull();
        });
    }

    /// <summary>The audit messages, their reader and field security on audit data name no SDK type and call no SDK view or conversion.</summary>
    [Fact]
    public void Message_files_are_sdk_free()
    {
        string[] files = ["src/Xrmd.Core/AuditMessages.cs", "src/Xrmd.Audit/AuditReader.cs", "src/Xrmd.Core/AuditFieldSecurity.cs"];
        AuditWriteProbeTests.ShouldBeSdkFree(files);
        var sdkMessageTypes = new Regex(
            @"\b(OrganizationRequest|OrganizationResponse|ParameterCollection|AttributeAuditDetail|RelationshipAuditDetail|ShareAuditDetail|RolePrivilegeAuditDetail|SdkMirror|SdkRecords)\b");
        foreach (var file in files)
            sdkMessageTypes.IsMatch(File.ReadAllText(Path.Combine(ElasticEdgeProbeTests.RepositoryRoot(), file)))
                .Should().BeFalse($"{file} names no SDK request, response or audit detail");
    }
}
