using System.Data.Common;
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
using Microsoft.Xrm.Sdk.Client;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using MimeKit;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Core.Mail;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Records;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Async;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using static Xrmd.Integration.Tests.SecurityTestHelper;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2e4c1, Task 1: the probes of the mail row rules (the email server profile rules, the mailbox rules of users, queues and mailboxes,
/// the organization's tracking token column), the attachment rules, the mail connections and the mailbox test jobs, written on the
/// code before they move from the SDK types onto the model; Tasks 2 to 4 keep them green and unchanged. Each test runs on the shared
/// organization with names unique to the run (the run id is written <c>{run}</c>, <c>{RUN}</c> in upper case) and fixed ids for the
/// rows it creates (<see cref="Fixed"/>, distinct across the fixtures of a test; a leftover of an earlier run is deleted at the start),
/// and removes what it added. The goldens are under <c>tests/fixtures/mail-edge-golden/</c>: written once, never rewritten (see its
/// README).
/// </summary>
[Collection("xrmd")]
public sealed class MailEdgeProbeTests(XrmdFixture fx)
{
    private const string Golden = "mail-edge-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Profile = MailSchema.EmailServerProfile, Mailbox = MailSchema.Mailbox, Queue = QueueSchema.Queue, User = "systemuser";
    private const string Attachment = MailSchema.Attachment;

    private static readonly Regex PluginToken = new("@obj[0-9a-f]{8}-[0-9]+");

    private static readonly Regex IsoDate = new(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?");

    /// <summary>A fixed id of a fixture: <c>d0d0d0d0-0000-4000-8000-0000000c1{n:D3}</c> (each test uses its own hundred).</summary>
    private static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-0000000c1{n:D3}"));

    // ---- paths --------------------------------------------------------------------------------------------------------------

    private delegate Task<(OrganizationResponse? Response, Exception? Fault)> PathRun(CoreScenarioKit kit, OrganizationRequest request);

    private static async Task<(OrganizationResponse? Response, Exception? Fault)> ViaServiceAsync(CoreScenarioKit kit, OrganizationRequest request)
    {
        try
        {
            return (await kit.Admin.ExecuteAsync(request), null);
        }
        catch (Exception ex)
        {
            return (null, Unwrap(ex));
        }
    }

    private static async Task<(OrganizationResponse? Response, Exception? Fault)> ViaPipelineAsync(CoreScenarioKit kit, OrganizationRequest request)
    {
        var (response, fault) = await CoreScenarios.ViaPipelineAsync(kit, request);
        return (response, fault is null ? null : Unwrap(fault));
    }

    /// <summary>
    /// The request through the core's SDK boundary (the plug-in path, <see cref="IPipelineCore.ExecuteCoreAsync"/> as
    /// <see cref="PipelineCoreSdk"/> calls it) as <paramref name="caller"/> (the administrator by default), in a transaction of its own
    /// committed when the call succeeds (as <c>CoreScenarios.ViaCoreAsync</c>: the rows a write leaves are read after it), with the
    /// nested delegate of the pipeline; with <paramref name="importing"/>, inside <see cref="EmailAttachments.BeginImport"/> on that
    /// session.
    /// </summary>
    private static async Task<(OrganizationResponse? Response, Exception? Fault)> ViaBoundaryAsync(CoreScenarioKit kit, OrganizationRequest request,
        Caller? caller = null, Guid? importing = null)
    {
        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<IPipelineCore>();
        var executor = scope.ServiceProvider.GetRequiredService<PipelineExecutor>();
        var who = caller ?? kit.Caller;
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var tx = await conn.BeginTransactionAsync();
        var session = new DataSession(conn, tx);
        using var import = importing is { } email ? EmailAttachments.BeginImport(session, email) : null;
        try
        {
            var response = await core.ExecuteCoreAsync(request, who, session,
                (nested, ct) => executor.ExecuteAsync(nested,
                    new InvocationContext(who, who.UserId, 2, null, session, Guid.NewGuid()) { IsCoreCascade = CascadeHint.IsMarked(nested) }, ct),
                null, default);
            await tx.CommitAsync();
            session.Committed();
            return (response, null);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            session.RolledBack();
            return (null, Unwrap(ex));
        }
        finally
        {
            kit.Cache.Invalidate();
        }
    }

    private static Exception Unwrap(Exception ex) => ex is AggregateException { InnerException: { } inner } ? inner : ex;

    private static IEnumerable<(string Name, PathRun Run)> Paths() =>
    [
        ("service", ViaServiceAsync),
        ("pipeline", ViaPipelineAsync),
        ("boundary", (kit, request) => ViaBoundaryAsync(kit, request)),
    ];

    // ---- lines and rows -----------------------------------------------------------------------------------------------------

    /// <summary><c>{path} {case}: {type}|0x{code:X8}|{status}|{message}</c>, or <c>OK {type}|{ResponseName}</c>; then <paramref name="tail"/>.</summary>
    private static string FaultLine(string path, string name, OrganizationResponse? response, Exception? fault, string tail = "")
    {
        var outcome = fault switch
        {
            null => "OK " + response!.GetType().Name + "|" + response.ResponseName,
            XrmdFaultException x => string.Create(CultureInfo.InvariantCulture, $"{x.GetType().Name}|0x{x.ErrorCode:X8}|{x.HttpStatus}|{OneLine(x.Message)}"),
            _ => fault.GetType().Name + "|-|-|" + OneLine(fault.Message),
        };
        return $"{path} {name}: {outcome}{tail}\n";
    }

    private static string OneLine(string text) => text.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

    /// <summary>The golden text: the kit's ids by role or number, then the run id <c>{run}</c> (and <c>{RUN}</c> in upper case).</summary>
    private static string Text(CoreScenarioKit kit, string run, string text) =>
        kit.Normalize(text).Replace(run, "{run}", StringComparison.Ordinal).Replace(run.ToUpperInvariant(), "{RUN}", StringComparison.Ordinal);

    /// <summary>
    /// The rows of <paramref name="sql"/>, one line each (<c>column=value</c>, in the select's order, or by name with
    /// <paramref name="byName"/>, without the columns of <paramref name="skip"/>), in the order of their <see cref="CoreScenarioKit.Mask"/>.
    /// </summary>
    private static async Task<string> RowsAsync(CoreScenarioKit kit, string title, string sql, (string Name, object? Value)[] parameters,
        bool byName = false, IReadOnlySet<string>? skip = null)
    {
        var rows = new List<string>();
        await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
        await using (var cmd = TestSql.Command(conn, sql, parameters))
        await using (var rd = await cmd.ExecuteReaderAsync())
            while (await rd.ReadAsync())
            {
                var cells = new List<(string Name, string Value)>();
                for (var i = 0; i < rd.FieldCount; i++)
                {
                    var name = rd.GetName(i).ToLowerInvariant();
                    if (skip?.Contains(name) == true) continue;
                    cells.Add((name, Cell(rd.IsDBNull(i) ? null : rd.GetValue(i))));
                }
                if (byName) cells.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                rows.Add(string.Join(", ", cells.Select(c => c.Name + "=" + c.Value)));
            }
        var text = new StringBuilder("--- ").Append(title).Append(": ").Append(rows.Count.ToString(CultureInfo.InvariantCulture)).Append(" row(s) ---\n");
        foreach (var row in rows.OrderBy(kit.Mask, StringComparer.Ordinal).ThenBy(r => r, StringComparer.Ordinal)) text.Append(row).Append('\n');
        return text.ToString();
    }

    /// <summary>A stored value without its engine's CLR type (the goldens hold for both engines).</summary>
    private static string Cell(object? value) => value switch
    {
        null => "null",
        DateTime => "{date}",
        DateTimeOffset => "{date}",
        byte[] bytes => Convert.ToHexString(bytes),
        bool b => b ? "1" : "0",
        Guid g => g.ToString("D"),
        string s => CoreDump.Quote(s),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    /// <summary>The mailbox columns that are timestamps (or the row version), left out of a mailbox row.</summary>
    private static readonly HashSet<string> Timestamps = new(StringComparer.Ordinal) { "createdon", "modifiedon", "overriddencreatedon", "versionnumber" };

    /// <summary>The columns the profile rules read and settle, and the name.</summary>
    private static Task<string> ProfileRowAsync(CoreScenarioKit kit, Guid id) => RowsAsync(kit, "emailserverprofile",
        "SELECT name, servertype, outgoingauthenticationprotocol, outgoingcredentialretrieval, serverauthority, incomingauthenticationprotocol, " +
        "incomingcredentialretrieval FROM data.emailserverprofile WHERE emailserverprofileid = @id", [("@id", id)]);

    /// <summary>The owner's address, approval and delivery columns.</summary>
    private static Task<string> OwnerRowAsync(CoreScenarioKit kit, string table, Guid id) => RowsAsync(kit, table,
        $"SELECT {Mailboxes.AddressColumn(table)} AS address, emailrouteraccessapproval, incomingemaildeliverymethod, outgoingemaildeliverymethod " +
        $"FROM data.{table} WHERE {table}id = @id", [("@id", id)]);

    /// <summary>The mailboxes of <paramref name="owner"/> (all columns but the timestamps, by name), then their sync state rows and secrets.</summary>
    private static async Task<string> MailboxRowsAsync(CoreScenarioKit kit, Guid owner) =>
        await RowsAsync(kit, "mailbox", "SELECT * FROM data.mailbox WHERE regardingobjectid = @id", [("@id", owner)], byName: true, skip: Timestamps)
        + await RowsAsync(kit, "mailbox sync state",
            "SELECT mailboxid, generation, failcount FROM meta.mailbox_sync WHERE mailboxid IN (SELECT mailboxid FROM data.mailbox WHERE regardingobjectid = @id)",
            [("@id", owner)])
        + await RowsAsync(kit, "mailbox secrets",
            "SELECT recordid, name FROM meta.mail_secret WHERE recordid IN (SELECT mailboxid FROM data.mailbox WHERE regardingobjectid = @id)",
            [("@id", owner)]);

    private static async Task<Guid> MailboxOfAsync(CoreScenarioKit kit, string table, Guid owner) =>
        (Guid)(await TestSql.ScalarAsync(kit.ConnectionString, $"SELECT defaultmailbox FROM data.{table} WHERE {table}id = @id", ("@id", owner)))!;

    // ---- arrangement ------------------------------------------------------------------------------------------------------

    private static Entity NewUser(Guid id, string fullname, string? address, Guid businessUnit)
    {
        var user = new Entity(User, id)
        {
            ["fullname"] = fullname, ["domainname"] = $"crg-mail.{Guid.NewGuid():N}@example.com", ["azureactivedirectoryobjectid"] = Guid.NewGuid(),
            ["businessunitid"] = new EntityReference("businessunit", businessUnit),
        };
        if (address is not null) user["internalemailaddress"] = address;
        return user;
    }

    private static Entity NewQueue(Guid id, string name, string? address)
    {
        var queue = new Entity(Queue, id) { ["name"] = name, ["queueviewtype"] = new OptionSetValue(0), ["queuetypecode"] = new OptionSetValue(1) };
        if (address is not null) queue["emailaddress"] = address;
        return queue;
    }

    private static Entity Smtp(Guid id, string name) => new(Profile, id)
    {
        ["name"] = name, ["servertype"] = new OptionSetValue(4), ["outgoingserverlocation"] = "smtp.example.com",
        ["outgoingauthenticationprotocol"] = new OptionSetValue(3), ["outgoingcredentialretrieval"] = new OptionSetValue(1),
        ["outgoingusername"] = "relay@example.com",
    };

    private static Entity Graph(Guid id, string name) => new(Profile, id)
    {
        ["name"] = name, ["servertype"] = new OptionSetValue(0), ["outgoingauthenticationprotocol"] = new OptionSetValue(4),
        ["outgoingcredentialretrieval"] = new OptionSetValue(7), ["oauthclientid"] = "crg-mail-client",
    };

    /// <summary>
    /// Removes users, queues, teams, profiles and emails of the given ids and what came with them, so a test starts and ends without
    /// them: a queue and an email through the service (their mailboxes, secrets and attachments go with them), a team through the
    /// service (its default queue and that queue's mailbox go with it), a profile through the service (its secrets go with it), a user
    /// in SQL (a user cannot be deleted through the service): its mailboxes, their secrets, sync state and jobs, its default queue with
    /// that queue's mailbox and membership, its settings and roles, the jobs it owns.
    /// </summary>
    private static async Task ForgetAsync(CoreScenarioKit kit, IEnumerable<(string Table, Guid Id)> rows)
    {
        var list = rows.ToList();
        async Task<bool> ExistsAsync(string table, Guid id) =>
            await TestSql.CountAsync(kit.ConnectionString, $"SELECT COUNT(*) FROM data.{table} WHERE {(table == "email" ? "activityid" : table + "id")} = @id", ("@id", id)) > 0;
        foreach (var (table, id) in list.Where(r => r.Table is "email"))
            if (await ExistsAsync(table, id))
            {
                await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.email SET statecode = 0, statuscode = 1 WHERE activityid = @id", ("@id", id));
                await kit.Admin.DeleteAsync(table, id);
            }
        foreach (var (table, id) in list.Where(r => r.Table is Queue or Profile or "contact" or Mailbox))
            if (await ExistsAsync(table, id))
            {
                if (table == Profile) await TestSql.ExecAsync(kit.ConnectionString,
                    "UPDATE data.mailbox SET emailserverprofile = NULL WHERE emailserverprofile = @id", ("@id", id));
                await kit.Admin.DeleteAsync(table, id);
            }
        foreach (var (table, id) in list.Where(r => r.Table is "team"))
            if (await ExistsAsync(table, id)) await kit.Admin.DeleteAsync(table, id);
        foreach (var (_, id) in list.Where(r => r.Table is User))
        {
            if (!await ExistsAsync(User, id)) continue;
            var defaultQueue = await TestSql.ScalarAsync(kit.ConnectionString, "SELECT queueid FROM data.systemuser WHERE systemuserid = @id", ("@id", id)) as Guid?;
            var owners = new[] { id, defaultQueue ?? id };
            const string MailboxIds = "SELECT mailboxid FROM data.mailbox WHERE regardingobjectid IN (@u, @q) OR ownerid = @u";
            await TestSql.ExecAsync(kit.ConnectionString, $"""
                DELETE FROM meta.mail_secret WHERE recordid IN ({MailboxIds});
                DELETE FROM meta.mailbox_sync WHERE mailboxid IN ({MailboxIds});
                DELETE FROM data.asyncoperation WHERE regardingobjectid IN ({MailboxIds}) OR ownerid = @u;
                DELETE FROM data.mailbox WHERE regardingobjectid IN (@u, @q) OR ownerid = @u;
                DELETE FROM data.queuemembership WHERE systemuserid = @u OR queueid = @q;
                DELETE FROM data.queue WHERE queueid = @q;
                DELETE FROM data.usersettings WHERE systemuserid = @u;
                DELETE FROM data.systemuserroles WHERE systemuserid = @u;
                DELETE FROM data.systemuser WHERE systemuserid = @u;
                """, ("@u", owners[0]), ("@q", owners[1]));
        }
        kit.Cache.Invalidate();
    }

    // ---- the rows -----------------------------------------------------------------------------------------------------------

    /// <summary>A step of <c>Mail_rows_are_todays</c>: its name, the request it sends (built per path), and the rows it dumps after.</summary>
    private sealed record RowStep(string Name, Func<string, Task<OrganizationRequest>> Request, Func<string, Task<string>>? Rows,
        Func<string, Task>? Before = null);

    /// <summary>
    /// Review Focus 2, 3 and 4: on each path, the writes of profiles, users, queues and mailboxes of the brief, each followed by its
    /// fault line or the stored rows it leaves (<c>rows.txt</c>). Each path has its own fixtures (fixed ids), arranged before its steps.
    /// </summary>
    [Fact]
    public async Task Mail_rows_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Guid.NewGuid().ToString("N")[..8];
        var businessUnit = await RootBusinessUnitAsync(fx);
        // Per path p (0..2): 100 + 20p + k. k: 0 user, 1 queue, 2 team, 3 SMTP Auto Detect, 4 SMTP incoming, 5 Graph, 6 renamed, 7 no name,
        // 8 second user (the queue's new owner).
        Guid Id(int path, int k) => Fixed(100 + 20 * path + k);
        var fixtures = (from p in Enumerable.Range(0, 3)
                        from f in new (int K, string Table)[] { (1, Queue), (2, "team"), (3, Profile), (4, Profile), (5, Profile), (6, Profile), (7, Profile), (0, User), (8, User) }
                        select (f.Table, Id(p, f.K))).ToList();
        fixtures.Select(f => f.Item2).Should().OnlyHaveUniqueItems();
        await ForgetAsync(kit, fixtures);
        var file = new StringBuilder();
        try
        {
            for (var p = 0; p < 3; p++)
            {
                var (path, runPath) = Paths().ElementAt(p);
                var user = Id(p, 0);
                var queue = Id(p, 1);
                var team = Id(p, 2);
                var owner2 = Id(p, 8);
                kit.Name(user, $"user {path}");
                kit.Name(queue, $"queue {path}");
                kit.Name(team, $"team {path}");
                kit.Name(owner2, $"owner2 {path}");
                for (var k = 3; k <= 7; k++) kit.Name(Id(p, k), $"profile{k} {path}");
                string Address(string label) => $"crg.{label}.{path}.{run}@example.com";
                // The second user and the team are arrangement, through the service.
                await kit.Admin.CreateAsync(NewUser(owner2, $"crg-mail owner2 {path} {run}", null, businessUnit));
                await kit.Admin.CreateAsync(new Entity("team", team)
                {
                    ["name"] = $"crg-mail team {path} {run}", ["teamtype"] = new OptionSetValue(0), ["businessunitid"] = new EntityReference("businessunit", businessUnit),
                });
                // A queue's new owner needs a role (the assignee's privilege check runs before any mail rule).
                await AssignRoleAsync(fx, owner2, StandardRoles.BasicUser);
                await AssignRoleAsync(fx, team, StandardRoles.BasicUser, team: true);
                Guid userMailbox = Guid.Empty;
                var named = new HashSet<Guid>();

                // The owner's mailbox is named once it exists (its id is the server's).
                async Task<string> NamedMailboxRowsAsync(string table, Guid owner, string label)
                {
                    if (await TestSql.ScalarAsync(kit.ConnectionString, $"SELECT defaultmailbox FROM data.{table} WHERE {table}id = @id", ("@id", owner)) is Guid m
                        && named.Add(m))
                        kit.Name(m, $"{label} {path}");
                    return await MailboxRowsAsync(kit, owner);
                }
                async Task<string> UserRowsAsync() => await OwnerRowAsync(kit, User, user) + await NamedMailboxRowsAsync(User, user, "mailbox");
                async Task<string> QueueRowsAsync() => await OwnerRowAsync(kit, Queue, queue) + await NamedMailboxRowsAsync(Queue, queue, "queue mailbox");
                Task<string> MailboxOnlyAsync() => MailboxRowsAsync(kit, user);
                Task<OrganizationRequest> Update(string table, Guid id, params (string Column, object? Value)[] values)
                {
                    var target = new Entity(table, id);
                    foreach (var (column, value) in values) target[column] = value;
                    return Task.FromResult<OrganizationRequest>(new UpdateRequest { Target = target });
                }
                Task<OrganizationRequest> Create(Entity target) => Task.FromResult<OrganizationRequest>(new CreateRequest { Target = target });
                // The mailbox server state a reset can be seen on: statuses Success, no sync state.
                async Task TestedAsync(Guid owner)
                {
                    await TestSql.ExecAsync(kit.ConnectionString,
                        "UPDATE data.mailbox SET incomingemailstatus = 1, outgoingemailstatus = 1 WHERE regardingobjectid = @id", ("@id", owner));
                    await TestSql.ExecAsync(kit.ConnectionString,
                        "DELETE FROM meta.mailbox_sync WHERE mailboxid IN (SELECT mailboxid FROM data.mailbox WHERE regardingobjectid = @id)", ("@id", owner));
                }
                async Task ApproveAsync(string table, Guid id) =>
                    await kit.Admin.UpdateAsync(new Entity(table, id) { [MailSchema.ApprovalColumn] = new OptionSetValue(MailSchema.ApprovalApproved) });

                var smtpAuto = Smtp(Id(p, 3), $"crg-mail smtp-auto {path} {run}");
                smtpAuto["outgoingauthenticationprotocol"] = new OptionSetValue(0);
                var smtpIncoming = Smtp(Id(p, 4), $"crg-mail smtp-incoming {path} {run}");
                smtpIncoming["incomingserverlocation"] = "imap.example.com";
                smtpIncoming["incomingauthenticationprotocol"] = new OptionSetValue(0);
                smtpIncoming["incomingcredentialretrieval"] = new OptionSetValue(1);
                var noName = new Entity(Profile, Id(p, 7)) { ["servertype"] = new OptionSetValue(1) };
                var serverColumns = MailSchema.MailboxServerColumns.ToArray();
                Entity? storedServer = null;
                object? Changed(string column) => column switch
                {
                    "emailaddress" => "crg.changed@example.com",
                    MailSchema.ApprovalColumn => new OptionSetValue(1),
                    // Failure: the arrangement stores Success.
                    "incomingemailstatus" or "outgoingemailstatus" => new OptionSetValue(2),
                    "lastsyncerror" => "crg changed",
                    "lastsyncerrorcount" => 3,
                    _ => new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc),
                };

                var steps = new List<RowStep>
                {
                    // Profiles (Review Focus 3).
                    new("Create SMTP profile with Auto Detect", _ => Create(smtpAuto), _ => ProfileRowAsync(kit, Id(p, 3))),
                    new("Update SMTP profile to Auto Detect again", _ => Update(Profile, Id(p, 3), ("outgoingauthenticationprotocol", new OptionSetValue(0))),
                        _ => ProfileRowAsync(kit, Id(p, 3))),
                    new("Create SMTP profile with an incoming side (Auto Detect, in the profile)", _ => Create(smtpIncoming), _ => ProfileRowAsync(kit, Id(p, 4))),
                    new("Update SMTP profile's incoming protocol to Auto Detect again",
                        _ => Update(Profile, Id(p, 4), ("incomingauthenticationprotocol", new OptionSetValue(0))), _ => ProfileRowAsync(kit, Id(p, 4))),
                    new("Create Graph profile without an incoming side", _ => Create(Graph(Id(p, 5), $"crg-mail graph {path} {run}")), _ => ProfileRowAsync(kit, Id(p, 5))),
                    new("Update Graph profile with its stored outgoing protocol", _ => Update(Profile, Id(p, 5), ("outgoingauthenticationprotocol", new OptionSetValue(4))),
                        _ => ProfileRowAsync(kit, Id(p, 5))),
                    new("Create SMTP profile to rename", _ => Create(Smtp(Id(p, 6), $"crg-mail to-rename {path} {run}")), _ => ProfileRowAsync(kit, Id(p, 6))),
                    new("Update stored profile's name only", _ => Update(Profile, Id(p, 6), ("name", $"crg-mail renamed {path} {run}")),
                        _ => ProfileRowAsync(kit, Id(p, 6)), Before: _ => TestSql.ExecAsync(kit.ConnectionString,
                            // A stored row the rules would refuse: an Update of the name alone runs no rule.
                            "UPDATE data.emailserverprofile SET outgoingauthenticationprotocol = 2 WHERE emailserverprofileid = @id", ("@id", Id(p, 6)))),
                    new("Create profile without a name (server type 1)", _ => Create(noName), _ => ProfileRowAsync(kit, Id(p, 7))),

                    // A user and a queue with an address (Review Focus 4).
                    new("Create user with an address", _ => Create(NewUser(user, $"crg-mail user {path} {run}", Address("u"), businessUnit)), _ => UserRowsAsync()),
                    new("Create queue with an address", _ => Create(NewQueue(queue, $"crg-mail queue {path} {run}", Address("q"))), _ => QueueRowsAsync()),
                };
                foreach (var (table, id, rows, label) in new (string, Guid, Func<Task<string>>, string)[] { (User, user, UserRowsAsync, "u"), (Queue, queue, QueueRowsAsync, "q") })
                {
                    var column = Mailboxes.AddressColumn(table)!;
                    async Task Approved(string _)
                    {
                        await ApproveAsync(table, id);
                        await TestedAsync(id);
                    }
                    steps.AddRange(
                    [
                        new($"{table} address in another case only", _ => Update(table, id, (column, Address(label).ToUpperInvariant())), _ => rows(), Approved),
                        new($"{table} address with spaces only around it", _ => Update(table, id, (column, "  " + Address(label).ToUpperInvariant() + " ")), _ => rows(), Approved),
                        new($"{table} address of spaces only", _ => Update(table, id, (column, "   ")), _ => rows(), Approved),
                        new($"{table} new address", _ => Update(table, id, (column, Address(label + "2"))), _ => rows(), Approved),
                        new($"{table} address null", _ => Update(table, id, (column, null)), _ => rows(), Approved),
                        new($"{table} new address with the stored approval", _ => Update(table, id, (column, Address(label + "3")),
                            (MailSchema.ApprovalColumn, new OptionSetValue(MailSchema.ApprovalApproved))), _ => rows(), Approved),
                        new($"{table} new address with another approval (administrator)", _ => Update(table, id, (column, Address(label + "4")),
                            (MailSchema.ApprovalColumn, new OptionSetValue(MailSchema.ApprovalRejected))), _ => rows(), Approved),
                        new($"{table} delivery methods sent back as stored", _ => Update(table, id,
                                ("incomingemaildeliverymethod", new OptionSetValue(0)), ("outgoingemaildeliverymethod", new OptionSetValue(0))), _ => rows(),
                            async _ =>
                            {
                                await TestedAsync(id);
                                // The mailbox's own method, set on the mailbox: a write-back of the owner's stored None leaves it.
                                await TestSql.ExecAsync(kit.ConnectionString,
                                    "UPDATE data.mailbox SET outgoingemaildeliverymethod = 2 WHERE regardingobjectid = @id", ("@id", id));
                            }),
                        new($"{table} incoming delivery method changed", _ => Update(table, id, ("incomingemaildeliverymethod", new OptionSetValue(2))), _ => rows(),
                            _ => TestedAsync(id)),
                        new($"{table} outgoing delivery method changed", _ => Update(table, id, ("outgoingemaildeliverymethod", new OptionSetValue(2))), _ => rows(),
                            async _ =>
                            {
                                await TestedAsync(id);
                                // The mailbox's method back to the owner's stored None, so the owner's change 0 -> 2 is one on the mailbox too.
                                await TestSql.ExecAsync(kit.ConnectionString,
                                    "UPDATE data.mailbox SET outgoingemaildeliverymethod = 0 WHERE regardingobjectid = @id", ("@id", id));
                            }),
                    ]);
                }
                steps.AddRange(
                [
                    new("queue ownerid Update to a user", _ => Update(Queue, queue, ("ownerid", new EntityReference(User, owner2))), _ => QueueRowsAsync()),
                    new("queue Assign to a team", _ => Task.FromResult<OrganizationRequest>(new AssignRequest
                        { Target = new EntityReference(Queue, queue), Assignee = new EntityReference("team", team) }), _ => QueueRowsAsync()),

                    // The user's mailbox, written by a caller (Review Focus 2).
                    new("mailbox name", _ => Update(Mailbox, userMailbox, ("name", $"crg-mail renamed mailbox {path} {run}")), _ => MailboxOnlyAsync(),
                        async _ =>
                        {
                            userMailbox = await MailboxOfAsync(kit, User, user);
                            if (named.Add(userMailbox)) kit.Name(userMailbox, $"mailbox {path}");
                        }),
                ]);
                foreach (var column in serverColumns)
                    steps.Add(new($"mailbox {column} sent back as stored", _ => Update(Mailbox, userMailbox,
                            (column, storedServer!.Contains(column) ? storedServer[column] : null)), null,
                        async _ => storedServer = await kit.Admin.RetrieveAsync(Mailbox, userMailbox, new ColumnSet(serverColumns))));
                steps.Add(new("mailbox after the server columns sent back", null!, _ => MailboxOnlyAsync()));
                foreach (var column in serverColumns)
                    steps.Add(new($"mailbox {column} changed", _ => Update(Mailbox, userMailbox, (column, Changed(column))), null));
                steps.Add(new("mailbox after the server columns changed", null!, _ => MailboxOnlyAsync()));
                steps.AddRange(
                [
                    new("mailbox regardingobjectid sent back", _ => Update(Mailbox, userMailbox, ("regardingobjectid", new EntityReference(User, user))), _ => MailboxOnlyAsync()),
                    new("mailbox regardingobjectid changed", _ => Update(Mailbox, userMailbox, ("regardingobjectid", new EntityReference(Queue, queue))), _ => MailboxOnlyAsync()),
                ]);
                var incoming = new (string Name, (string Column, object? Value) First, (string Column, object? Value) Second)[]
                {
                    ("profile", ("emailserverprofile", new EntityReference(Profile, Id(p, 4))), ("emailserverprofile", new EntityReference(Profile, Id(p, 5)))),
                    ("user name", ("username", "crg-in-1"), ("username", "crg-in-2")),
                    ("password", ("password", "crg-p4ss-1"), ("password", "crg-p4ss-2")),
                    ("incoming method", ("incomingemaildeliverymethod", new OptionSetValue(2)), ("incomingemaildeliverymethod", new OptionSetValue(0))),
                    ("enabledforincomingemail", ("enabledforincomingemail", true), ("enabledforincomingemail", false)),
                };
                foreach (var (name, first, _) in incoming)
                    steps.Add(new($"mailbox incoming {name} without incomingemailstatus", _ => Update(Mailbox, userMailbox, first), _ => MailboxOnlyAsync(),
                        _ => TestedAsync(user)));
                foreach (var (name, _, second) in incoming)
                    steps.Add(new($"mailbox incoming {name} with incomingemailstatus as stored", _ => Update(Mailbox, userMailbox, second,
                        ("incomingemailstatus", new OptionSetValue(1))), _ => MailboxOnlyAsync(), _ => TestedAsync(user)));
                // The incoming method the group above set back to 0, changed again without the status (the first group's case sent the stored 2).
                steps.Add(new("mailbox incoming method changed without incomingemailstatus", _ => Update(Mailbox, userMailbox,
                    ("incomingemaildeliverymethod", new OptionSetValue(2))), _ => MailboxOnlyAsync(), _ => TestedAsync(user)));

                file.Append("=== ").Append(path).Append(" ===\n");
                foreach (var step in steps)
                {
                    if (step.Before is not null) await step.Before(path);
                    if (step.Request is null)
                    {
                        file.Append(path).Append(' ').Append(step.Name).Append(":\n").Append(await step.Rows!(path));
                        continue;
                    }
                    var request = await step.Request(path);
                    var (response, fault) = await runPath(kit, request);
                    file.Append(FaultLine(path, step.Name, response, fault));
                    if (fault is null && step.Rows is not null) file.Append(await step.Rows(path));
                }
            }
            CoreDump.AssertGolden("rows.txt", Text(kit, run, file.ToString()), Golden);
        }
        finally
        {
            await ForgetAsync(kit, fixtures);
        }
    }

    // ---- the faults ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The refusals of the mail row rules on each path, one line each (<c>faults.txt</c>): the profile refusals, Outlook and Forward
    /// Mailbox on <c>mailbox</c>, <c>queue</c> and <c>systemuser</c>, <c>trackingtokenidbase</c> on <c>organization</c> (7 refused, 0 and
    /// null pass), each mailbox server column changed by a caller, and <c>regardingobjectid</c> changed.
    /// </summary>
    [Fact]
    public async Task Mail_faults_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Guid.NewGuid().ToString("N")[..8];
        var businessUnit = await RootBusinessUnitAsync(fx);
        // Per path p: 200 + 10p + k. k: 0 user, 1 queue, 2 a profile id the refused Creates use.
        Guid Id(int path, int k) => Fixed(200 + 10 * path + k);
        var fixtures = (from p in Enumerable.Range(0, 3)
                        from f in new (int K, string Table)[] { (1, Queue), (2, Profile), (0, User) }
                        select (f.Table, Id(p, f.K))).ToList();
        fixtures.Select(f => f.Item2).Should().OnlyHaveUniqueItems();
        await ForgetAsync(kit, fixtures);
        var organization = (Guid)(await kit.ScalarAsync("SELECT organizationid FROM data.organization"))!;
        var idBase = await kit.ScalarAsync($"SELECT {TrackingTokens.IdBaseColumn} FROM data.organization");
        var file = new StringBuilder();
        try
        {
            for (var p = 0; p < 3; p++)
            {
                var (path, runPath) = Paths().ElementAt(p);
                var user = Id(p, 0);
                var queue = Id(p, 1);
                kit.Name(user, $"user {path}");
                kit.Name(queue, $"queue {path}");
                await kit.Admin.CreateAsync(NewUser(user, $"crg-mail user {path} {run}", $"crg.u.{path}.{run}@example.com", businessUnit));
                await kit.Admin.CreateAsync(NewQueue(queue, $"crg-mail queue {path} {run}", $"crg.q.{path}.{run}@example.com"));
                var mailbox = await MailboxOfAsync(kit, User, user);
                kit.Name(mailbox, $"mailbox {path}");
                var profileId = Id(p, 2);
                kit.Name(profileId, $"profile {path}");

                Entity SmtpWith(string name, params (string Column, int? Value)[] values) => With(Smtp(profileId, $"crg-mail {name} {run}"), values);
                Entity GraphWith(string name, params (string Column, int? Value)[] values) => With(Graph(profileId, $"crg-mail {name} {run}"), values);
                static Entity With(Entity e, (string Column, int? Value)[] values)
                {
                    foreach (var (column, value) in values)
                        if (value is null) e.Attributes.Remove(column);
                        else e[column] = new OptionSetValue(value.Value);
                    return e;
                }
                var cases = new List<(string Name, OrganizationRequest Request)>
                {
                    ("profile server type absent", new CreateRequest { Target = SmtpWith("no-type", ("servertype", null)) }),
                    ("profile server type 1", new CreateRequest { Target = SmtpWith("type-1", ("servertype", 1)) }),
                    ("profile server type 2", new CreateRequest { Target = SmtpWith("type-2", ("servertype", 2)) }),
                    ("profile server type 3", new CreateRequest { Target = SmtpWith("type-3", ("servertype", 3)) }),
                    ("SMTP profile protocol NTLM", new CreateRequest { Target = SmtpWith("smtp-ntlm", ("outgoingauthenticationprotocol", 2)) }),
                    ("SMTP profile retrieval server to server", new CreateRequest { Target = SmtpWith("smtp-s2s", ("outgoingcredentialretrieval", 2)) }),
                    ("SMTP profile incoming protocol OAuth", new CreateRequest { Target = SmtpWith("smtp-in-oauth", ("incomingauthenticationprotocol", 4)) }),
                    ("SMTP profile incoming retrieval anonymous", new CreateRequest { Target = SmtpWith("smtp-in-anon", ("incomingcredentialretrieval", 4)) }),
                    ("Graph profile protocol Basic", new CreateRequest { Target = GraphWith("graph-basic", ("outgoingauthenticationprotocol", 3)) }),
                    ("Graph profile retrieval in the profile", new CreateRequest { Target = GraphWith("graph-in-profile", ("outgoingcredentialretrieval", 1)) }),
                    ("Graph profile authority US Government", new CreateRequest { Target = GraphWith("graph-usgov", ("serverauthority", 1)) }),
                    ("Graph profile incoming protocol Basic", new CreateRequest { Target = GraphWith("graph-in-basic", ("incomingauthenticationprotocol", 3)) }),
                    ("Graph profile incoming retrieval by a user", new CreateRequest { Target = GraphWith("graph-in-user", ("incomingcredentialretrieval", 0)) }),
                };
                foreach (var (table, id) in new[] { (Mailbox, mailbox), (Queue, queue), (User, user) })
                    foreach (var column in MailSchema.DeliveryColumns)
                        foreach (var value in new[] { MailSchema.DeliveryOutlook, MailSchema.DeliveryForwardMailbox })
                            cases.Add(($"{table} {column} {value}", new UpdateRequest { Target = new Entity(table, id) { [column] = new OptionSetValue(value) } }));
                foreach (var value in new object?[] { 7, 0, null })
                    cases.Add(($"organization {TrackingTokens.IdBaseColumn} {value ?? "null"}",
                        new UpdateRequest { Target = new Entity("organization", organization) { [TrackingTokens.IdBaseColumn] = value } }));
                foreach (var column in MailSchema.MailboxServerColumns)
                    cases.Add(($"mailbox {column} changed by a caller", new UpdateRequest
                    {
                        Target = new Entity(Mailbox, mailbox)
                        {
                            [column] = column switch
                            {
                                "emailaddress" => "crg.changed@example.com",
                                MailSchema.ApprovalColumn => new OptionSetValue(1),
                                "incomingemailstatus" or "outgoingemailstatus" => new OptionSetValue(2),
                                "lastsyncerror" => "crg changed",
                                "lastsyncerrorcount" => 3,
                                _ => new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc),
                            },
                        },
                    }));
                cases.Add(("mailbox regardingobjectid changed", new UpdateRequest
                    { Target = new Entity(Mailbox, mailbox) { ["regardingobjectid"] = new EntityReference(Queue, queue) } }));

                foreach (var (name, request) in cases)
                {
                    var (response, fault) = await runPath(kit, request);
                    file.Append(FaultLine(path, name, response, fault));
                    // A profile Create that passed today is removed, so the next case can use the id.
                    if (fault is null && request is CreateRequest) await kit.Admin.DeleteAsync(Profile, profileId);
                }
            }
            CoreDump.AssertGolden("faults.txt", Text(kit, run, file.ToString()), Golden);
        }
        finally
        {
            await TestSql.ExecAsync(kit.ConnectionString, $"UPDATE data.organization SET {TrackingTokens.IdBaseColumn} = @v", ("@v", idBase));
            await ForgetAsync(kit, fixtures);
        }
    }

    // ---- the values ---------------------------------------------------------------------------------------------------------

    /// <summary>An early-bound <c>queue</c> (an <see cref="Entity"/> subclass), as a client's generated class is.</summary>
    [EntityLogicalName("queue")]
    private sealed class CrgQueue : Entity
    {
        public CrgQueue(Guid id) : base("queue", id)
        {
        }
    }

    /// <summary>An early-bound <c>systemuser</c>.</summary>
    [EntityLogicalName("systemuser")]
    private sealed class CrgUser : Entity
    {
        public CrgUser(Guid id) : base("systemuser", id)
        {
        }
    }

    /// <summary>
    /// Review Focus 1: the values a mail rule is given, on a queue and a user, through the service and the boundary (a delivery method Outlook as an
    /// <see cref="OptionSetValue"/>, as an <c>int</c> in the Target, as an <c>int</c> a pre-operation plug-in sets (service only: the
    /// boundary runs no step), the approval as an <c>int</c>, an early-bound Target), and through the Web API (JSON numbers): the outcome
    /// line, the request after the call (<see cref="CoreDump.RequestText"/>) and the owner's stored columns (<c>values.txt</c>).
    /// </summary>
    [Fact]
    public async Task Mail_values_reach_the_rules_as_today()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Guid.NewGuid().ToString("N")[..8];
        var businessUnit = await RootBusinessUnitAsync(fx);
        // 300 + 10p + k. k: 0 queue, 1 user. p: 0 service, 1 boundary, 2 webapi.
        Guid Id(int path, int k) => Fixed(300 + 10 * path + k);
        var fixtures = (from p in Enumerable.Range(0, 3) from f in new (int K, string Table)[] { (0, Queue), (1, User) } select (f.Table, Id(p, f.K))).ToList();
        fixtures.Select(f => f.Item2).Should().OnlyHaveUniqueItems();
        await ForgetAsync(kit, fixtures);
        var file = new StringBuilder();
        try
        {
            var paths = new (string Name, PathRun Run)[] { ("service", ViaServiceAsync), ("boundary", (k, r) => ViaBoundaryAsync(k, r)) };
            for (var p = 0; p < 3; p++)
            {
                var path = p == 2 ? "webapi" : paths[p].Name;
                kit.Name(Id(p, 0), $"queue {path}");
                kit.Name(Id(p, 1), $"user {path}");
                await kit.Admin.CreateAsync(NewQueue(Id(p, 0), $"crg-mail queue {path} {run}", $"crg.q.{path}.{run}@example.com"));
                await kit.Admin.CreateAsync(NewUser(Id(p, 1), $"crg-mail user {path} {run}", $"crg.u.{path}.{run}@example.com", businessUnit));
            }

            // A queue has no Outlook option (the option check refuses 1 before a mail rule), so each case runs on a queue and a user.
            Entity Target(string table, Guid id, bool early) => early ? table == Queue ? new CrgQueue(id) : new CrgUser(id) : new Entity(table, id);
            for (var p = 0; p < 2; p++)
            {
                var (path, runPath) = paths[p];
                foreach (var (table, id) in new[] { (Queue, Id(p, 0)), (User, Id(p, 1)) })
                {
                    Entity With(bool early, string column, object value)
                    {
                        var target = Target(table, id, early);
                        target[column] = value;
                        return target;
                    }
                    var cases = new List<(string Name, UpdateRequest Request)>
                    {
                        ("outgoing Outlook as an OptionSetValue", new UpdateRequest { Target = With(false, "outgoingemaildeliverymethod", new OptionSetValue(1)) }),
                        ("outgoing Outlook as an int in the Target", new UpdateRequest { Target = With(false, "outgoingemaildeliverymethod", 1) }),
                        ("outgoing Server-Side as an int in the Target", new UpdateRequest { Target = With(false, "outgoingemaildeliverymethod", 2) }),
                        ("approval as an int", new UpdateRequest { Target = With(false, MailSchema.ApprovalColumn, 1) }),
                        ("early-bound Target, outgoing Outlook", new UpdateRequest { Target = With(true, "outgoingemaildeliverymethod", new OptionSetValue(1)) }),
                        ("early-bound Target, outgoing Server-Side", new UpdateRequest { Target = With(true, "outgoingemaildeliverymethod", new OptionSetValue(2)) }),
                    };
                    foreach (var (name, request) in cases)
                    {
                        var (response, fault) = await runPath(kit, request);
                        file.Append(FaultLine(path, $"{table} {name}", response, fault)).Append(CoreDump.RequestText(request))
                            .Append(await OwnerRowAsync(kit, table, id));
                    }
                }
            }

            // An int a pre-operation plug-in sets (the service; a step does not run on the boundary).
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var type = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.SetTypedAttributePlugin");
            foreach (var (table, id, column) in new[] { (Queue, Id(0, 0), "description"), (User, Id(0, 1), "fullname") })
                foreach (var value in new[] { 1, 2 })
                {
                    var step = await PluginTestHelper.RegisterStepAsync(kit.Admin, type, "Update", table, 20, config: $"outgoingemaildeliverymethod=int:{value}");
                    kit.Services.GetRequiredService<StepRegistry>().Invalidate();
                    try
                    {
                        var request = new UpdateRequest { Target = new Entity(table, id) { [column] = "crg-mail plug-in " + value } };
                        var (response, fault) = await ViaServiceAsync(kit, request);
                        file.Append(FaultLine("service", $"{table} outgoing {value} as an int a pre-operation plug-in sets", response, fault))
                            .Append(CoreDump.RequestText(request)).Append(await OwnerRowAsync(kit, table, id));
                    }
                    finally
                    {
                        await kit.Admin.DeleteAsync("sdkmessageprocessingstep", step);
                        kit.Services.GetRequiredService<StepRegistry>().Invalidate();
                    }
                }

            // JSON numbers through the Web API.
            using var client = kit.CreateClient();
            var webQueue = Id(2, 0);
            var webUser = Id(2, 1);
            var webMailbox = await MailboxOfAsync(kit, User, webUser);
            kit.Name(webMailbox, "mailbox webapi");
            var web = new (string Name, string Uri, JsonObject Body, Func<Task<string>> Stored)[]
            {
                ("queue outgoing 1", $"queues({webQueue})", new JsonObject { ["outgoingemaildeliverymethod"] = 1 }, () => OwnerRowAsync(kit, Queue, webQueue)),
                ("queue outgoing 2", $"queues({webQueue})", new JsonObject { ["outgoingemaildeliverymethod"] = 2 }, () => OwnerRowAsync(kit, Queue, webQueue)),
                ("queue incoming 3", $"queues({webQueue})", new JsonObject { ["incomingemaildeliverymethod"] = 3 }, () => OwnerRowAsync(kit, Queue, webQueue)),
                ("queue approval 1", $"queues({webQueue})", new JsonObject { [MailSchema.ApprovalColumn] = 1 }, () => OwnerRowAsync(kit, Queue, webQueue)),
                ("systemuser outgoing 1", $"systemusers({webUser})", new JsonObject { ["outgoingemaildeliverymethod"] = 1 }, () => OwnerRowAsync(kit, User, webUser)),
                ("systemuser outgoing 2", $"systemusers({webUser})", new JsonObject { ["outgoingemaildeliverymethod"] = 2 }, () => OwnerRowAsync(kit, User, webUser)),
                ("mailbox outgoing 1", $"mailboxes({webMailbox})", new JsonObject { ["outgoingemaildeliverymethod"] = 1 }, () => MailboxRowsAsync(kit, webUser)),
                ("mailbox outgoing 2", $"mailboxes({webMailbox})", new JsonObject { ["outgoingemaildeliverymethod"] = 2 }, () => MailboxRowsAsync(kit, webUser)),
            };
            foreach (var (name, uri, body, stored) in web)
            {
                var (status, text, _) = await WebAsync(client, HttpMethod.Patch, uri, body);
                file.Append("webapi ").Append(name).Append(": ").Append(status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(text).Append('\n')
                    .Append(await stored());
            }

            CoreDump.AssertGolden("values.txt", Text(kit, run, file.ToString()), Golden);
        }
        finally
        {
            await ForgetAsync(kit, fixtures);
        }
    }

    /// <summary>A Web API call as the administrator: the status, the normalized body (properties by name) and the <c>OData-EntityId</c>.</summary>
    private async Task<(int Status, string Body, string? EntityId)> WebAsync(HttpClient client, HttpMethod method, string uri, JsonNode? body = null)
    {
        using var request = new HttpRequestMessage(method, Api + uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, client.BaseAddress!.ToString()));
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var answer = await client.SendAsync(request);
        var text = await answer.Content.ReadAsStringAsync();
        var entityId = answer.Headers.TryGetValues("OData-EntityId", out var values) ? values.FirstOrDefault() : null;
        return ((int)answer.StatusCode, text.Length == 0 ? "(no body)" : Sorted(JsonNode.Parse(text))?.ToJsonString(Relaxed) ?? "null", entityId);
    }

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static JsonNode? Sorted(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                var sorted = new JsonObject();
                foreach (var (key, value) in o.OrderBy(p => p.Key, StringComparer.Ordinal))
                    sorted[key] = key == "versionnumber" ? JsonValue.Create("{rowversion}") : Sorted(value);
                return sorted;
            case JsonArray a:
                return new JsonArray([.. a.Select(Sorted)]);
            case JsonValue v when v.TryGetValue<string>(out var s):
                return JsonValue.Create(s.StartsWith("W/\"", StringComparison.Ordinal) ? "{etag}" : IsoDate.Replace(s, "{date}"));
            default:
                return node?.DeepClone();
        }
    }

    // ---- the attachments ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 5: the attachment's email through the service and the Web API, and an email being imported
    /// (<see cref="EmailAttachments.BeginImport"/>, on the boundary's session: the only path that has one): per case the fault line, or
    /// the attachment's <c>attachmentnumber</c> and <c>objectid</c> and the email's <c>attachmentcount</c> (<c>attachments.txt</c>).
    /// </summary>
    [Fact]
    public async Task Attachment_rules_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Guid.NewGuid().ToString("N")[..8];
        // 400 + 20p + k. k: 0 open email, 1 other open email, 2 sent email, 3 received email (import), 4 contact. p: 0 service, 1 webapi, 2 import.
        Guid Id(int path, int k) => Fixed(400 + 20 * path + k);
        var fixtures = (from p in Enumerable.Range(0, 3)
                        from f in new (int K, string Table)[] { (0, "email"), (1, "email"), (2, "email"), (3, "email"), (4, "contact") }
                        select (f.Table, Id(p, f.K))).ToList();
        fixtures.Select(f => f.Item2).Should().OnlyHaveUniqueItems();
        await ForgetAsync(kit, fixtures);
        var file = new StringBuilder();
        var body = Convert.ToBase64String(Encoding.ASCII.GetBytes("crg-mail attachment"));
        try
        {
            string[] names = ["service", "webapi", "import"];
            for (var p = 0; p < 3; p++)
            {
                kit.Name(Id(p, 0), $"email {names[p]}");
                kit.Name(Id(p, 1), $"other email {names[p]}");
                kit.Name(Id(p, 2), $"sent email {names[p]}");
                kit.Name(Id(p, 3), $"received email {names[p]}");
                kit.Name(Id(p, 4), $"contact {names[p]}");
                for (var k = 0; k < 4; k++) await kit.Admin.CreateAsync(new Entity("email", Id(p, k)) { ["subject"] = $"crg-mail {k} {names[p]} {run}" });
                await kit.Admin.CreateAsync(new Entity("contact", Id(p, 4)) { ["lastname"] = $"crg-mail {names[p]} {run}" });
                await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.email SET statecode = 1, statuscode = 3 WHERE activityid = @id", ("@id", Id(p, 2)));
                await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.email SET statecode = 1, statuscode = 4 WHERE activityid = @id", ("@id", Id(p, 3)));
            }

            async Task<string> StateAsync(Guid attachment, Guid email)
            {
                var number = await TestSql.ScalarAsync(kit.ConnectionString,
                    "SELECT attachmentnumber FROM data.activitymimeattachment WHERE activitymimeattachmentid = @id", ("@id", attachment));
                var objectId = await TestSql.ScalarAsync(kit.ConnectionString,
                    "SELECT objectid FROM data.activitymimeattachment WHERE activitymimeattachmentid = @id", ("@id", attachment));
                var count = await TestSql.ScalarAsync(kit.ConnectionString, "SELECT attachmentcount FROM data.email WHERE activityid = @id", ("@id", email));
                return $"  attachmentnumber={Cell(number)}, objectid={Cell(objectId)}, email.attachmentcount={Cell(count)}\n";
            }
            Entity New(EntityReference? objectId, string fileName = "report.txt", int? number = null)
            {
                var e = new Entity(Attachment) { ["filename"] = fileName, ["body"] = body, ["subject"] = "crg-mail" };
                if (objectId is not null) e["objectid"] = objectId;
                if (number is not null) e[MailSchema.AttachmentNumber] = number.Value;
                return e;
            }

            // The service.
            {
                var (email, other, sent, contact) = (Id(0, 0), Id(0, 1), Id(0, 2), Id(0, 4));
                async Task<Guid?> CreateAsync(string name, Entity target, Guid email)
                {
                    var (response, fault) = await ViaServiceAsync(kit, new CreateRequest { Target = target });
                    file.Append(FaultLine("service", name, response, fault));
                    if (fault is not null) return null;
                    var id = (Guid)response!.Results["id"];
                    kit.Name(id, "attachment service " + name);
                    file.Append(await StateAsync(id, email));
                    return id;
                }
                async Task UpdateAsync(string name, Guid id, Guid email, params (string Column, object? Value)[] values)
                {
                    var target = new Entity(Attachment, id);
                    foreach (var (column, value) in values) target[column] = value;
                    var (response, fault) = await ViaServiceAsync(kit, new UpdateRequest { Target = target });
                    file.Append(FaultLine("service", name, response, fault)).Append(await StateAsync(id, email));
                }
                await CreateAsync("no objectid", New(null), email);
                await CreateAsync("on a contact", New(new EntityReference("contact", contact)), email);
                await CreateAsync("EntityReference without LogicalName", New(new EntityReference { Id = email }), email);
                await CreateAsync("on a sent email", New(new EntityReference("email", sent)), sent);
                file.Append("service on an email being imported: not expressible (the service has no session to import on; see the import path)\n");
                var first = (await CreateAsync("first", New(new EntityReference("email", email)), email))!.Value;
                var second = (await CreateAsync("second", New(new EntityReference("email", email), "two.txt"), email))!.Value;
                await CreateAsync("third with attachmentnumber 7", New(new EntityReference("email", email), "three.txt", 7), email);
                await UpdateAsync("move to another email", first, email, ("objectid", new EntityReference("email", other)));
                await UpdateAsync("detach", first, email, ("objectid", null));
                await UpdateAsync("filename to a blocked extension", first, email, ("filename", "run.exe"));
                var (deleted, deleteFault) = await ViaServiceAsync(kit, new DeleteRequest { Target = new EntityReference(Attachment, second) });
                file.Append(FaultLine("service", "delete the second", deleted, deleteFault)).Append(await StateAsync(second, email));
            }

            // The Web API.
            using (var client = kit.CreateClient())
            {
                var (email, other, sent, contact) = (Id(1, 0), Id(1, 1), Id(1, 2), Id(1, 4));
                var nav = kit.Store.GetOneToManyRelationships()
                    .Single(r => r.ReferencingEntity == Attachment && r.ReferencingAttribute == "objectid" && r.ReferencedEntity == "email")
                    .ReferencingEntityNavigationPropertyName;
                async Task<Guid?> PostAsync(string name, JsonObject json, Guid email)
                {
                    var (status, text, entityId) = await WebAsync(client, HttpMethod.Post, "activitymimeattachments", json);
                    file.Append("webapi ").Append(name).Append(": ").Append(status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(text).Append('\n');
                    if (entityId is null) return null;
                    var id = Guid.Parse(entityId[(entityId.LastIndexOf('(') + 1)..^1]);
                    kit.Name(id, "attachment webapi " + name);
                    file.Append(await StateAsync(id, email));
                    return id;
                }
                async Task PatchAsync(string name, Guid id, Guid email, JsonObject json)
                {
                    var (status, text, _) = await WebAsync(client, HttpMethod.Patch, $"activitymimeattachments({id})", json);
                    file.Append("webapi ").Append(name).Append(": ").Append(status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(text).Append('\n')
                        .Append(await StateAsync(id, email));
                }
                JsonObject Json(string? bind, string fileName = "report.txt", int? number = null)
                {
                    var json = new JsonObject { ["filename"] = fileName, ["body"] = body, ["subject"] = "crg-mail" };
                    if (bind is not null) json[$"{nav}@odata.bind"] = bind;
                    if (number is not null) json[MailSchema.AttachmentNumber] = number.Value;
                    return json;
                }
                await PostAsync("no objectid", Json(null), email);
                await PostAsync("on a contact", Json($"/contacts({contact})"), email);
                file.Append("webapi EntityReference without LogicalName: not expressible (an @odata.bind names its entity set)\n");
                await PostAsync("on a sent email", Json($"/emails({sent})"), sent);
                file.Append("webapi on an email being imported: not expressible (no session to import on; see the import path)\n");
                var first = (await PostAsync("first", Json($"/emails({email})"), email))!.Value;
                var second = (await PostAsync("second", Json($"/emails({email})", "two.txt"), email))!.Value;
                await PostAsync("third with attachmentnumber 7", Json($"/emails({email})", "three.txt", 7), email);
                await PatchAsync("move to another email", first, email, new JsonObject { [$"{nav}@odata.bind"] = $"/emails({other})" });
                await PatchAsync("detach", first, email, new JsonObject { [$"{nav}@odata.bind"] = null });
                await PatchAsync("filename to a blocked extension", first, email, new JsonObject { ["filename"] = "run.exe" });
                var (status, text, _) = await WebAsync(client, HttpMethod.Delete, $"activitymimeattachments({second})");
                file.Append("webapi delete the second: ").Append(status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(text).Append('\n')
                    .Append(await StateAsync(second, email));
            }

            // An email being imported (the boundary, inside EmailAttachments.BeginImport on its session), and the same email without it.
            {
                var (open, received) = (Id(2, 0), Id(2, 3));
                foreach (var (name, email, importing) in new (string, Guid, Guid?)[]
                         {
                             ("on a received email being imported", received, received),
                             ("on a received email, not being imported", received, null),
                             ("on an open email being imported", open, open),
                             ("on another email than the one being imported", received, open),
                         })
                {
                    var (response, fault) = await ViaBoundaryAsync(kit, new CreateRequest { Target = New(new EntityReference("email", email)) }, importing: importing);
                    file.Append(FaultLine("import", name, response, fault));
                    if (fault is not null) continue;
                    var id = (Guid)response!.Results["id"];
                    kit.Name(id, "attachment import " + name);
                    file.Append(await StateAsync(id, email));
                }
            }

            CoreDump.AssertGolden("attachments.txt", Text(kit, run, file.ToString()), Golden);
        }
        finally
        {
            await ForgetAsync(kit, fixtures);
        }
    }

    // ---- the connections ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 3: <see cref="MailConnections.ResolveAsync"/> and <see cref="MailConnections.ResolveIncomingAsync"/> for the profiles of
    /// <c>rows.txt</c> (with their secrets) and the mailbox of a user (its user name and password): the kind, the profile's fields, the
    /// credential user name and whether each secret is present (never its value); then the setup texts of a missing, an inactive and a
    /// refused profile (<c>connections.txt</c>).
    /// </summary>
    [Fact]
    public async Task Mail_connections_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Guid.NewGuid().ToString("N")[..8];
        var businessUnit = await RootBusinessUnitAsync(fx);
        // 500 user; 501..505 profiles; 506 missing; 507 inactive; 508 refused; 509 Auto Detect stored by an Update.
        var user = Fixed(500);
        var fixtures = new List<(string Table, Guid Id)> { (User, user) };
        for (var k = 501; k <= 509; k++) fixtures.Add((Profile, Fixed(k)));
        fixtures.Select(f => f.Id).Should().OnlyHaveUniqueItems();
        await ForgetAsync(kit, fixtures);
        var file = new StringBuilder();
        try
        {
            kit.Name(user, "user");
            await kit.Admin.CreateAsync(NewUser(user, $"crg-mail user {run}", $"crg.u.{run}@example.com", businessUnit));
            var mailbox = await MailboxOfAsync(kit, User, user);
            kit.Name(mailbox, "mailbox");
            await kit.Admin.UpdateAsync(new Entity(Mailbox, mailbox) { ["username"] = "crg-mailbox-user", ["password"] = "crg-mailbox-p4ss" });

            var smtpAuto = Smtp(Fixed(501), $"crg-mail smtp-auto {run}");
            smtpAuto["outgoingauthenticationprotocol"] = new OptionSetValue(0);
            smtpAuto["outgoingpassword"] = "crg-out-p4ss";
            var smtpIncoming = Smtp(Fixed(502), $"crg-mail smtp-incoming {run}");
            smtpIncoming["outgoingpassword"] = "crg-out-p4ss";
            smtpIncoming["incomingserverlocation"] = "imap.example.com";
            smtpIncoming["incomingportnumber"] = 993;
            smtpIncoming["incomingusessl"] = true;
            smtpIncoming["incomingauthenticationprotocol"] = new OptionSetValue(0);
            smtpIncoming["incomingcredentialretrieval"] = new OptionSetValue(1);
            smtpIncoming["incomingusername"] = "crg-inbox";
            smtpIncoming["incomingpassword"] = "crg-in-p4ss";
            smtpIncoming["usesamesettingsforoutgoingconnections"] = false;
            var smtpSame = Smtp(Fixed(503), $"crg-mail smtp-same {run}");
            smtpSame["outgoingcredentialretrieval"] = new OptionSetValue(0);
            smtpSame["incomingserverlocation"] = "imap.example.com";
            smtpSame["incomingcredentialretrieval"] = new OptionSetValue(1);
            smtpSame["incomingusername"] = "crg-inbox";
            smtpSame["incomingpassword"] = "crg-in-p4ss";
            smtpSame["usesamesettingsforoutgoingconnections"] = true;
            var smtpByMailbox = Smtp(Fixed(504), $"crg-mail smtp-by-mailbox {run}");
            smtpByMailbox["outgoingcredentialretrieval"] = new OptionSetValue(0);
            smtpByMailbox["outgoingportnumber"] = 587;
            smtpByMailbox["outgoingusessl"] = false;
            var graph = Graph(Fixed(505), $"crg-mail graph {run}");
            graph["oauthclientsecret"] = "crg-client-s3cret";
            graph["exchangeonlinetenantid"] = "crg-tenant";
            graph["serverauthority"] = new OptionSetValue(3);
            var profiles = new (string Name, Entity Row)[]
            {
                ("SMTP Auto Detect, in the profile", smtpAuto), ("SMTP with an incoming side in the profile", smtpIncoming),
                ("SMTP with the same settings for outgoing", smtpSame), ("SMTP by the mailbox", smtpByMailbox), ("Graph without an incoming side", graph),
            };
            foreach (var (_, row) in profiles) await kit.Admin.CreateAsync(row);
            await kit.Admin.CreateAsync(Smtp(Fixed(507), $"crg-mail inactive {run}"));
            await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.emailserverprofile SET statecode = 1, statuscode = 2 WHERE emailserverprofileid = @id", ("@id", Fixed(507)));
            await kit.Admin.CreateAsync(Smtp(Fixed(508), $"crg-mail refused {run}"));
            await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.emailserverprofile SET servertype = 1 WHERE emailserverprofileid = @id", ("@id", Fixed(508)));
            // The row an Update to Auto Detect (both sides) leaves on a stored SMTP profile whose protocols are Basic (rows.txt): 0 stored on
            // both sides, which the connections then read.
            var autoStored = Smtp(Fixed(509), $"crg-mail auto-stored {run}");
            autoStored["incomingauthenticationprotocol"] = new OptionSetValue(3);
            autoStored["outgoingpassword"] = "crg-out-p4ss";
            autoStored["incomingserverlocation"] = "imap.example.com";
            autoStored["incomingcredentialretrieval"] = new OptionSetValue(1);
            autoStored["incomingusername"] = "crg-inbox";
            autoStored["incomingpassword"] = "crg-in-p4ss";
            await kit.Admin.CreateAsync(autoStored);
            await kit.Admin.UpdateAsync(new Entity(Profile, Fixed(509))
                { ["outgoingauthenticationprotocol"] = new OptionSetValue(0), ["incomingauthenticationprotocol"] = new OptionSetValue(0) });
            file.Append(await ProfileRowAsync(kit, Fixed(509)));
            for (var k = 501; k <= 509; k++) kit.Name(Fixed(k), "profile" + k.ToString(CultureInfo.InvariantCulture));

            using var scope = kit.Services.CreateScope();
            var core = scope.ServiceProvider.GetRequiredService<CoreOperations>();
            await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
            var s = new DataSession(conn, null);
            static string Describe(MailConnection c) =>
                string.Create(CultureInfo.InvariantCulture,
                    $"  Kind={c.Kind}, ServerLocation={c.Profile.ServerLocation ?? "null"}, Port={c.Profile.Port?.ToString(CultureInfo.InvariantCulture) ?? "null"}, " +
                    $"UseSsl={c.Profile.UseSsl}, Protocol={c.Profile.Protocol?.ToString(CultureInfo.InvariantCulture) ?? "null"}, TenantId={c.Profile.TenantId ?? "null"}, " +
                    $"ClientId={c.Profile.ClientId ?? "null"}, ServerAuthority={c.Profile.ServerAuthority}\n" +
                    $"  UserName={c.Credentials.UserName ?? "null"}, Password={(c.Credentials.Password is null ? "absent" : "present")}, " +
                    $"ClientSecret={(c.Credentials.ClientSecret is null ? "absent" : "present")}\n");
            async Task ResolveAsync(string name, Guid profile)
            {
                foreach (var (direction, resolve) in new (string, Func<Task<MailConnection>>)[]
                         {
                             ("outgoing", () => MailConnections.ResolveAsync(s, core, mailbox, profile, $"systemuser {user}", default)),
                             ("incoming", () => MailConnections.ResolveIncomingAsync(s, core, mailbox, profile, $"systemuser {user}", default)),
                         })
                    try
                    {
                        var text = Describe(await resolve());
                        file.Append(direction).Append(' ').Append(name).Append(":\n").Append(text);
                    }
                    catch (Exception ex)
                    {
                        file.Append(direction).Append(' ').Append(name).Append(": ").Append(ex.GetType().Name).Append('|').Append(OneLine(ex.Message)).Append('\n');
                    }
            }
            for (var i = 0; i < profiles.Length; i++) await ResolveAsync(profiles[i].Name, Fixed(501 + i));
            await ResolveAsync("missing profile", Fixed(506));
            await ResolveAsync("inactive profile", Fixed(507));
            await ResolveAsync("refused profile (server type 1 stored)", Fixed(508));
            await ResolveAsync("SMTP with Auto Detect stored by an Update", Fixed(509));
            // The secrets' values never reach this file.
            file.ToString().Should().NotContainAny("crg-out-p4ss", "crg-in-p4ss", "crg-client-s3cret", "crg-mailbox-p4ss");

            CoreDump.AssertGolden("connections.txt", Text(kit, run, file.ToString()), Golden);
        }
        finally
        {
            await ForgetAsync(kit, fixtures);
        }
    }

    // ---- the mailbox test jobs ----------------------------------------------------------------------------------------------

    /// <summary>The recording provider of <c>MailboxTestJobTests</c>: a test call succeeds and is recorded.</summary>
    private sealed class FakeProvider : IMailProvider
    {
        public List<string> Calls { get; } = [];

        public Task SendAsync(MimeMessage message, MailProfile profile, MailCredentials credentials, CancellationToken ct) =>
            throw new InvalidOperationException("A mailbox test sends nothing.");

        public Task TestAsync(string address, MailProfile profile, MailCredentials credentials, CancellationToken ct)
        {
            Calls.Add($"{address} {profile.ServerLocation} {credentials.UserName}");
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// The <c>asyncoperation</c> rows a mailbox Create and Update with <c>testemailconfigurationscheduled</c> true leave (by a user, by the
    /// server, again while one waits), then <see cref="MailboxTestJob.RunAsync"/> with the recording provider on a mailbox without owner,
    /// on a mailbox that is not its owner's default, and on a ready one: the run's message and the mailbox's test columns
    /// (<c>jobs.txt</c>).
    /// </summary>
    [Fact]
    public async Task Mailbox_test_jobs_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Guid.NewGuid().ToString("N")[..8];
        var businessUnit = await RootBusinessUnitAsync(fx);
        // 600 user, 601 profile, 602 extra mailbox (scheduled on Create), 603 mailbox without owner.
        var (user, profile, extra, orphan) = (Fixed(600), Fixed(601), Fixed(602), Fixed(603));
        var fixtures = new List<(string Table, Guid Id)> { (Mailbox, extra), (Mailbox, orphan), (Profile, profile), (User, user) };
        fixtures.Select(f => f.Id).Should().OnlyHaveUniqueItems();
        await ForgetAsync(kit, fixtures);
        var file = new StringBuilder();
        try
        {
            kit.Name(user, "user");
            kit.Name(profile, "profile");
            kit.Name(extra, "extra mailbox");
            kit.Name(orphan, "mailbox without owner");
            var oid = Guid.NewGuid();
            var newUser = NewUser(user, $"crg-mail user {run}", $"crg.u.{run}@example.com", businessUnit);
            newUser["azureactivedirectoryobjectid"] = oid;
            await kit.Admin.CreateAsync(newUser);
            await AssignRoleAsync(fx, user, StandardRoles.BasicUser);
            var userService = ServiceFor(fx, oid);
            var mailbox = await MailboxOfAsync(kit, User, user);
            kit.Name(mailbox, "mailbox");
            var smtp = Smtp(profile, $"crg-mail relay {run}");
            smtp["outgoingpassword"] = "crg-relay-p4ss";
            await kit.Admin.CreateAsync(smtp);

            const string Jobs = "SELECT operationtype, name, messagename, primaryentitytype, data, regardingobjectid, ownerid, owningbusinessunit FROM data.asyncoperation " +
                                "WHERE regardingobjectid IN (@m, @x) AND operationtype = @t";
            async Task<string> JobsAsync(string title) => await RowsAsync(kit, title, Jobs,
                [("@m", mailbox), ("@x", extra), ("@t", AsyncOperationQueue.MailboxTest)]);
            Entity Schedule(Guid id) => new(Mailbox, id) { [MailSchema.TestScheduled] = true };

            var steps = new (string Name, Func<Task<(OrganizationResponse? Response, Exception? Fault)>> Run)[]
            {
                ("Update by the server (Caller.Internal, the boundary)", () => ViaBoundaryAsync(kit, new UpdateRequest { Target = Schedule(mailbox) }, Caller.Internal)),
                ("Update by its user", async () =>
                {
                    try
                    {
                        await userService.UpdateAsync(Schedule(mailbox));
                        return (new UpdateResponse { ResponseName = "Update" }, null);
                    }
                    catch (Exception ex)
                    {
                        return (null, Unwrap(ex));
                    }
                }),
                ("Update by the administrator while one waits", () => ViaServiceAsync(kit, new UpdateRequest { Target = Schedule(mailbox) })),
                ("Create by the administrator", () => ViaServiceAsync(kit, new CreateRequest
                {
                    Target = new Entity(Mailbox, extra)
                    {
                        ["name"] = $"crg-mail extra {run}", ["regardingobjectid"] = new EntityReference(User, user), [MailSchema.TestScheduled] = true,
                    },
                })),
                ("Create by the administrator, not scheduled", () => ViaServiceAsync(kit, new CreateRequest
                    { Target = new Entity(Mailbox, orphan) { ["name"] = $"crg-mail orphan {run}", ["regardingobjectid"] = new EntityReference(User, user) } })),
            };
            foreach (var (name, step) in steps)
            {
                var (response, fault) = await step();
                file.Append(FaultLine("jobs", name, response, fault)).Append(await JobsAsync("jobs after " + name));
            }
            // The queued jobs go, so that no worker runs them while the runs below set the test columns.
            await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.asyncoperation WHERE regardingobjectid IN (@m, @x, @o)",
                ("@m", mailbox), ("@x", extra), ("@o", orphan));

            // The runs.
            await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.mailbox SET regardingobjectid = NULL WHERE mailboxid = @id", ("@id", orphan));
            await kit.Admin.UpdateAsync(new Entity(User, user) { [MailSchema.ApprovalColumn] = new OptionSetValue(MailSchema.ApprovalApproved) });
            await kit.Admin.UpdateAsync(new Entity(Mailbox, mailbox)
            {
                [MailSchema.ProfileColumn] = new EntityReference(Profile, profile), ["outgoingemaildeliverymethod"] = new OptionSetValue(2),
                ["enabledforoutgoingemail"] = true,
            });
            await TestSql.ExecAsync(kit.ConnectionString,
                $"UPDATE data.mailbox SET outgoingemailstatus = 0, incomingemailstatus = 0, lastsyncerror = NULL, lastsyncerrorcount = 0, " +
                $"testmailboxaccesscompletedon = NULL, testemailconfigurationscheduled = {TestSql.False} WHERE mailboxid IN (@m, @x, @o)",
                ("@m", mailbox), ("@x", extra), ("@o", orphan));
            foreach (var (name, id) in new[] { ("mailbox without owner", orphan), ("mailbox that is not its owner's default", extra), ("ready mailbox", mailbox) })
            {
                var fake = new FakeProvider();
                var job = new AsyncOperationRun(Guid.NewGuid(), kit.Caller, kit.Caller.UserId, MailboxTestJob.DataOf(id));
                using var scope = kit.Services.CreateScope();
                await new MailboxTestJob(kit.Services.GetRequiredService<IDbConnectionFactory>(), scope.ServiceProvider.GetRequiredService<CoreOperations>(),
                    new MailProviders(fake, fake), kit.Services.GetRequiredService<AsyncOperationQueue>()).RunAsync(job, CancellationToken.None);
                file.Append("run ").Append(name).Append(": ").Append(OneLine(job.CompletionMessage ?? "null")).Append('\n')
                    .Append("  provider calls: ").Append(string.Join("; ", fake.Calls)).Append('\n')
                    .Append(await RowsAsync(kit, "test columns of " + name,
                        "SELECT outgoingemailstatus, incomingemailstatus, testemailconfigurationscheduled, lastsyncerror, lastsyncerrorcount, " +
                        "testmailboxaccesscompletedon FROM data.mailbox WHERE mailboxid = @id", [("@id", id)]));
            }

            CoreDump.AssertGolden("jobs.txt", Text(kit, run, file.ToString()), Golden);
        }
        finally
        {
            await ForgetAsync(kit, fixtures);
        }
    }

    // ---- the steps ----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A synchronous pre-operation and a post-operation step (the context dump plug-in of <c>PluginContextGoldenTests</c>) on the Update of
    /// <c>mailbox</c> and of <c>queue</c> (both have the filter, Step 1): the Target each step sees for an address change and a delivery
    /// method change, or the fault line (<c>steps.txt</c>).
    /// </summary>
    [Fact]
    public async Task Mail_steps_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Guid.NewGuid().ToString("N")[..8];
        var businessUnit = await RootBusinessUnitAsync(fx);
        var (queue, user) = (Fixed(700), Fixed(701));
        var fixtures = new List<(string Table, Guid Id)> { (Queue, queue), (User, user) };
        fixtures.Select(f => f.Id).Should().OnlyHaveUniqueItems();
        await ForgetAsync(kit, fixtures);
        var file = new StringBuilder();
        var registered = new List<Guid>();
        try
        {
            kit.Name(queue, "queue");
            kit.Name(user, "user");
            await kit.Admin.CreateAsync(NewQueue(queue, $"crg-mail queue {run}", $"crg.q.{run}@example.com"));
            await kit.Admin.CreateAsync(NewUser(user, $"crg-mail user {run}", $"crg.u.{run}@example.com", businessUnit));
            var mailbox = await MailboxOfAsync(kit, User, user);
            kit.Name(mailbox, "mailbox");

            await kit.EnsurePipeAsync();
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var type = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.ContextDumpPlugin");
            foreach (var table in new[] { Mailbox, Queue })
                foreach (var stage in new[] { 20, 40 })
                    try
                    {
                        registered.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, type, "Update", table, stage, config: TestEntities.PipeLog2));
                        file.Append($"step on Update of {table} at {stage}: registered\n");
                    }
                    catch (Exception ex)
                    {
                        file.Append(FaultLine("service", $"step on Update of {table} at {stage}", null, Unwrap(ex)));
                    }
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();

            var cases = new (string Name, Entity Target)[]
            {
                ("queue address change", new Entity(Queue, queue) { ["emailaddress"] = $"crg.q2.{run}@example.com" }),
                ("queue delivery method change", new Entity(Queue, queue) { ["outgoingemaildeliverymethod"] = new OptionSetValue(2) }),
                ("mailbox address change", new Entity(Mailbox, mailbox) { ["emailaddress"] = $"crg.m2.{run}@example.com" }),
                ("mailbox delivery method change", new Entity(Mailbox, mailbox) { ["outgoingemaildeliverymethod"] = new OptionSetValue(2) }),
            };
            foreach (var (name, target) in cases)
            {
                await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
                var (response, fault) = await ViaServiceAsync(kit, new UpdateRequest { Target = target });
                file.Append(FaultLine("service", name, response, fault));
                var dumps = await DumpsAsync(kit);
                file.Append("dumps: ").Append(dumps.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                foreach (var (dumpName, data) in dumps)
                    file.Append("--- dump ").Append(dumpName).Append(" ---\n").Append(Block(data, "InputParameters"));
            }

            CoreDump.AssertGolden("steps.txt", Text(kit, run, Tokens(file.ToString())), Golden);
        }
        finally
        {
            // The steps go first, so no later write of these tables runs them.
            foreach (var step in registered) await kit.Admin.DeleteAsync("sdkmessageprocessingstep", step);
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
            await ForgetAsync(kit, fixtures);
        }
    }

    /// <summary>The dumps <c>ContextDumpPlugin</c> wrote (name and data without the <c>Seq:</c> line), in the order they were written.</summary>
    private static async Task<List<(string Name, string Data)>> DumpsAsync(CoreScenarioKit kit)
    {
        var dumps = new List<(int Seq, string Name, string Data)>();
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var cmd = TestSql.Command(conn, $"SELECT pb_name, pb_data FROM data.{TestEntities.PipeLog2}");
        await using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync())
        {
            var data = (rd.IsDBNull(1) ? "" : rd.GetString(1)).Replace("\r\n", "\n", StringComparison.Ordinal);
            var eol = data.IndexOf('\n', StringComparison.Ordinal);
            dumps.Add((int.Parse(data[..eol].Replace("Seq: ", "", StringComparison.Ordinal), CultureInfo.InvariantCulture), rd.GetString(0), data[(eol + 1)..]));
        }
        return [.. dumps.OrderBy(d => d.Seq).Select(d => (d.Name, d.Data))];
    }

    /// <summary>The context property <paramref name="name"/> of a dump with its nested lines (the lines up to the next property).</summary>
    private static string Block(string dump, string name)
    {
        var lines = dump.Split('\n');
        var start = Array.FindIndex(lines, l => l.StartsWith("  " + name + ":", StringComparison.Ordinal));
        start.Should().BeGreaterThan(0, $"the dump has {name}");
        var text = new StringBuilder(lines[start]).Append('\n');
        for (var i = start + 1; i < lines.Length && lines[i].StartsWith("    ", StringComparison.Ordinal); i++) text.Append(lines[i]).Append('\n');
        return text.ToString();
    }

    /// <summary>The plug-in's identity tokens numbered <c>@1</c>, <c>@2</c>... in first-seen order (the same instance, the same number).</summary>
    private static string Tokens(string text)
    {
        var tokens = new Dictionary<string, string>();
        return PluginToken.Replace(text, m =>
        {
            if (!tokens.TryGetValue(m.Value, out var n)) tokens[m.Value] = n = "@" + (tokens.Count + 1).ToString(CultureInfo.InvariantCulture);
            return n;
        });
    }
    // ---- S.2e4c1, Task 2: the profile rules, the mail connections and the tracking token column on the model -----------------

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }

    /// <summary>
    /// Review Focus 3, Decision 5 (replaces the bridge pair of <c>ApplyProfileRules</c>): <see cref="ProfileRules.Apply"/> settles an SMTP
    /// profile's Auto Detect as Basic, writes nothing the stored row already holds, leaves another table's row alone, and writes nothing
    /// when the rules refuse the row; <see cref="ProfileRules.Validate"/> gives a Graph profile without an incoming side the outgoing one.
    /// No call crosses a bridge.
    /// </summary>
    [Fact]
    public void Profile_rules_are_on_the_model()
    {
        using var count = CoreSdkBridges.CountCrossings();
        var row = new Record(Profile) { ["name"] = "crb", ["servertype"] = new ChoiceValue(MailSchema.ServerTypeImapSmtp) };
        ProfileRules.Apply(row, null);
        row.Attributes.Keys.Should().Equal("name", "servertype", "outgoingauthenticationprotocol");
        row["outgoingauthenticationprotocol"].Should().Be(new ChoiceValue(MailSchema.ProtocolBasic));

        var unchanged = new Record(Profile) { ["servertype"] = new ChoiceValue(MailSchema.ServerTypeImapSmtp) };
        ProfileRules.Apply(unchanged, new Record(Profile)
        {
            ["name"] = "crb", ["servertype"] = new ChoiceValue(MailSchema.ServerTypeImapSmtp),
            ["outgoingauthenticationprotocol"] = new ChoiceValue(MailSchema.ProtocolBasic),
        });
        unchanged.Attributes.Keys.Should().Equal(["servertype"], "the settled Basic is the stored one");

        var contact = new Record("contact") { ["servertype"] = new ChoiceValue(MailSchema.ServerTypeImapSmtp) };
        ProfileRules.Apply(contact, null);
        contact.Attributes.Keys.Should().Equal(["servertype"], "the rules are the email server profile's");
        contact["servertype"].Should().Be(new ChoiceValue(MailSchema.ServerTypeImapSmtp));

        var graph = new Record(Profile)
        {
            ["name"] = "crb graph", ["servertype"] = new ChoiceValue(MailSchema.ServerTypeExchange),
            ["outgoingauthenticationprotocol"] = new ChoiceValue(MailSchema.ProtocolOAuth),
            ["outgoingcredentialretrieval"] = new ChoiceValue(MailSchema.CredentialsEntraOAuth),
        };
        ProfileRules.Validate(graph).Should().Be(MailProviderKind.Graph);
        graph["incomingauthenticationprotocol"].Should().Be(new ChoiceValue(MailSchema.ProtocolOAuth));
        graph["incomingcredentialretrieval"].Should().Be(new ChoiceValue(MailSchema.CredentialsEntraOAuth));

        // The SMTP rules settle the outgoing Auto Detect before they refuse the incoming NTLM: the row keeps what it was sent.
        var refused = new Record(Profile)
        {
            ["name"] = "crb refused", ["servertype"] = new ChoiceValue(MailSchema.ServerTypeImapSmtp),
            ["outgoingauthenticationprotocol"] = new ChoiceValue(MailSchema.ProtocolAutoDetect), ["incomingauthenticationprotocol"] = new ChoiceValue(2),
        };
        var act = () => ProfileRules.Apply(refused, null);
        act.Should().Throw<XrmdFaultException>().WithMessage("Email server profile 'crb refused': incoming authentication protocol 2 (NTLM)*");
        refused.Attributes.Keys.Should().Equal("name", "servertype", "outgoingauthenticationprotocol", "incomingauthenticationprotocol");
        refused["outgoingauthenticationprotocol"].Should().Be(new ChoiceValue(MailSchema.ProtocolAutoDetect));

        // A merged row without a name or an id names the empty id, as the SDK entity did.
        var noName = () => ProfileRules.Apply(new Record(Profile) { ["servertype"] = new ChoiceValue(1) }, null);
        noName.Should().Throw<XrmdFaultException>().WithMessage($"Email server profile '{Guid.Empty}': server type 1 (Other (POP3/SMTP))*");
        count.Value.Should().Be(0, "the rules run on the model");
    }

    /// <summary>
    /// Decision 5 (replaces the bridge pair of <c>DemandSupportedOrganizationColumns</c>): <see cref="TrackingTokens.DemandSupportedOrganizationColumns"/>
    /// refuses a tracking token id base of 7 with the text of <c>faults.txt</c>, and accepts 0, null, no value and another table.
    /// </summary>
    [Fact]
    public async Task Organization_column_rule_is_on_the_model()
    {
        var golden = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "tests", "fixtures", Golden, "faults.txt"));
        using var count = CoreSdkBridges.CountCrossings();
        var act = () => TrackingTokens.DemandSupportedOrganizationColumns(new Record("organization") { [TrackingTokens.IdBaseColumn] = 7 }, "organization");
        var fault = act.Should().Throw<XrmdFaultException>().Which;
        golden.Should().Contain(FaultLine("service", $"organization {TrackingTokens.IdBaseColumn} 7", null, fault));
        foreach (var (table, row) in new (string, Record)[]
                 {
                     ("organization", new Record("organization") { [TrackingTokens.IdBaseColumn] = 0 }),
                     ("organization", new Record("organization") { [TrackingTokens.IdBaseColumn] = null }),
                     ("organization", new Record("organization") { ["name"] = "crb" }),
                     ("account", new Record("account") { [TrackingTokens.IdBaseColumn] = 7 }),
                 })
        {
            var keys = row.Attributes.Keys.ToList();
            TrackingTokens.DemandSupportedOrganizationColumns(row, table);
            row.Attributes.Keys.Should().Equal(keys);
        }
        count.Value.Should().Be(0, "the rule runs on the model");
    }

    /// <summary>
    /// Decision 2: a profile Create and Update and an organization Update of <c>trackingtokenidbase</c> 0 through the organization service
    /// cross no bridge and answer and store as in <c>rows.txt</c> and <c>faults.txt</c>.
    /// </summary>
    [Fact]
    public async Task Profile_and_organization_writes_cross_no_bridge()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Guid.NewGuid().ToString("N")[..8];
        var id = Fixed(800);
        await ForgetAsync(kit, [(Profile, id)]);
        var rows = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "tests", "fixtures", Golden, "rows.txt"));
        var faults = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "tests", "fixtures", Golden, "faults.txt"));
        var organization = (Guid)(await kit.ScalarAsync("SELECT organizationid FROM data.organization"))!;
        var idBase = await kit.ScalarAsync($"SELECT {TrackingTokens.IdBaseColumn} FROM data.organization");
        try
        {
            var profile = Smtp(id, $"crg-mail smtp-auto service {run}");
            profile["outgoingauthenticationprotocol"] = new OptionSetValue(0);
            var steps = new (string Name, OrganizationRequest Request)[]
            {
                ("Create SMTP profile with Auto Detect", new CreateRequest { Target = profile }),
                ("Update SMTP profile to Auto Detect again",
                    new UpdateRequest { Target = new Entity(Profile, id) { ["outgoingauthenticationprotocol"] = new OptionSetValue(0) } }),
            };
            foreach (var (name, request) in steps)
            {
                OrganizationResponse? response;
                Exception? fault;
                using (var count = CoreSdkBridges.CountCrossings())
                {
                    (response, fault) = await ViaServiceAsync(kit, request);
                    count.Value.Should().Be(0, $"the {name} crosses no bridge");
                }
                rows.Should().Contain(Text(kit, run, FaultLine("service", name, response, fault) + await ProfileRowAsync(kit, id)),
                    $"the {name} answers and stores as in rows.txt");
            }

            var caseName = $"organization {TrackingTokens.IdBaseColumn} 0";
            using (var count = CoreSdkBridges.CountCrossings())
            {
                var (response, fault) = await ViaServiceAsync(kit,
                    new UpdateRequest { Target = new Entity("organization", organization) { [TrackingTokens.IdBaseColumn] = 0 } });
                count.Value.Should().Be(0, "the organization Update crosses no bridge");
                faults.Should().Contain(FaultLine("service", caseName, response, fault), "the organization Update answers as in faults.txt");
            }
        }
        finally
        {
            await TestSql.ExecAsync(kit.ConnectionString, $"UPDATE data.organization SET {TrackingTokens.IdBaseColumn} = @v", ("@v", idBase));
            await ForgetAsync(kit, [(Profile, id)]);
        }
    }

    /// <summary>
    /// Decision 2: the profile rules, the mail connections, the tracking tokens and the mail secrets name no SDK type, and the bridges of
    /// the profile rules and the organization column are gone.
    /// </summary>
    [Fact]
    public void Profile_files_are_sdk_free()
    {
        string[] files =
        [
            "src/Xrmd.Core/Mail/ProfileRules.cs", "src/Xrmd.Core/Mail/MailConnections.cs", "src/Xrmd.Core/Mail/TrackingTokens.cs",
            "src/Xrmd.Core/Mail/MailSecrets.cs",
        ];
        var sdk = new Regex(@"Microsoft\.(Xrm|Crm|PowerPlatform)\b");
        foreach (var file in files)
        {
            var text = File.ReadAllText(Path.Combine(RepositoryRoot(), file));
            sdk.IsMatch(text).Should().BeFalse($"{file} names no SDK namespace");
            foreach (var name in new[] { "Xrmd.Metadata.Sdk", "Xrmd.Abstractions.Sdk", "SdkView", "GetEntity(", "ToSdk(", "ToModel(", "EntityMetadata", "AttributeMetadata" })
                text.Should().NotContain(name, $"{file} is on the model");
        }
        var members = typeof(CoreSdkBridges)
            .GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        members.Should().NotContain(["ApplyProfileRules", "DemandSupportedOrganizationColumns"]);
    }

    // ---- S.2e4c1, Task 3: the mailbox rules on the model ----------------------------------------------------------------------

    /// <summary>
    /// A session whose connection is closed: a member that reads or writes through it throws, so a call that returns proves the member
    /// read and wrote nothing (Decision 5: the "skips" bridge tests on a real session). The caller disposes the connection.
    /// </summary>
    private static async Task<(DbConnection Connection, DataSession Session)> ClosedSessionAsync(CoreScenarioKit kit)
    {
        var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await conn.CloseAsync();
        return (conn, new DataSession(conn, null));
    }

    /// <summary>
    /// Review Focus 2 and 4, Decision 5 (replaces the bridge pairs of <c>DemandSupportedDeliveryMethods</c>, <c>DemandMailboxWritable</c>,
    /// <c>ApplyIncomingChangeAsync</c>, <c>ApplyAddressChangeAsync</c>, <c>ChangedDeliveryColumnsAsync</c> and <c>SyncMailboxAsync</c>):
    /// each mailbox rule runs on the model row, and a row the rule has nothing to do with is left as it is, nothing read or written.
    /// No call crosses a bridge.
    /// </summary>
    [Fact]
    public async Task Mailbox_rules_are_on_the_model()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Guid.NewGuid().ToString("N")[..8];
        var (queue, team) = (Fixed(820), Fixed(821));
        var businessUnit = await RootBusinessUnitAsync(fx);
        var faults = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "tests", "fixtures", Golden, "faults.txt"));
        await ForgetAsync(kit, [(Queue, queue), ("team", team)]);
        try
        {
            await kit.Admin.CreateAsync(NewQueue(queue, $"crg-mail rules queue {run}", null));
            await kit.Admin.CreateAsync(new Entity("team", team)
            {
                ["name"] = $"crg-mail rules team {run}", ["teamtype"] = new OptionSetValue(0), ["businessunitid"] = new EntityReference("businessunit", businessUnit),
            });
            var (closedConnection, closed) = await ClosedSessionAsync(kit);
            await using var closedConnectionScope = closedConnection;
            await using var session = await CoreSdkBridgeTests.Session.OpenAsync(kit.ConnectionString);
            using var count = CoreSdkBridges.CountCrossings();

            // Outlook and Forward Mailbox are refused with the text of faults.txt; an int, None, another table and no delivery column pass.
            var outlook = () => Mailboxes.DemandSupportedDeliveryMethods(
                new Record(Mailbox) { ["incomingemaildeliverymethod"] = new ChoiceValue(MailSchema.DeliveryOutlook) }, Mailbox);
            faults.Should().Contain(FaultLine("service", "mailbox incomingemaildeliverymethod 1", null,
                outlook.Should().Throw<XrmdFaultException>().Which));
            foreach (var (table, row) in new (string, Record)[]
                     {
                         (Mailbox, new Record(Mailbox) { ["incomingemaildeliverymethod"] = MailSchema.DeliveryOutlook }),
                         (User, new Record(User) { ["outgoingemaildeliverymethod"] = new ChoiceValue(MailSchema.DeliveryNone) }),
                         ("contact", new Record("contact") { ["incomingemaildeliverymethod"] = new ChoiceValue(MailSchema.DeliveryOutlook) }),
                         (Mailbox, new Record(Mailbox) { ["name"] = "crb" }),
                     })
            {
                var keys = row.Attributes.Keys.ToList();
                Mailboxes.DemandSupportedDeliveryMethods(row, table);
                row.Attributes.Keys.Should().Equal(keys);
            }

            // A mailbox's address changed by a caller is refused; sent back as stored, or written by the server, it passes.
            var caller = new Caller(CoreScenarioKit.UnknownId, CoreScenarioKit.UnknownId);
            var stored = new Record(Mailbox) { ["emailaddress"] = "crb-b@example.test", ["regardingobjectid"] = new RecordReference { LogicalName = User, Id = CoreScenarioKit.UnknownId } };
            var changed = () => Mailboxes.DemandWritable(new Record(Mailbox) { ["emailaddress"] = "crb-a@example.test" }, stored, caller);
            changed.Should().Throw<XrmdFaultException>()
                .WithMessage("The address of a mailbox follows its owner: change the email address of the user or the queue instead.");
            Mailboxes.DemandWritable(new Record(Mailbox) { ["emailaddress"] = "crb-b@example.test" }, stored, caller);
            Mailboxes.DemandWritable(new Record(Mailbox) { ["emailaddress"] = "crb-a@example.test" }, stored, Caller.Internal);
            Mailboxes.DemandWritable(new Record(Mailbox) { ["name"] = "crb" }, new Record(Mailbox), caller);
            var owner = () => Mailboxes.DemandWritable(new Record(Mailbox) { ["regardingobjectid"] = new RecordReference { LogicalName = Queue, Id = queue } },
                stored, caller);
            owner.Should().Throw<XrmdFaultException>().WithMessage("The user or queue a mailbox belongs to cannot be changed.");

            // A password change sends the incoming status back to Not Run; a row that sets the status, or changes no incoming setting, is
            // left alone, nothing read.
            var password = new Record(Mailbox) { ["name"] = "crb" };
            await Mailboxes.ApplyIncomingChangeAsync(session.S, password, CoreScenarioKit.UnknownId, new Dictionary<string, string?> { ["password"] = "x" }, default);
            password["incomingemailstatus"].Should().Be(new ChoiceValue(MailSchema.StatusNotRun));
            var statusSent = new Record(Mailbox) { ["incomingemailstatus"] = new ChoiceValue(1) };
            await Mailboxes.ApplyIncomingChangeAsync(closed, statusSent, CoreScenarioKit.UnknownId, new Dictionary<string, string?> { ["password"] = "x" }, default);
            statusSent.Attributes.Keys.Should().Equal("incomingemailstatus");
            statusSent["incomingemailstatus"].Should().Be(new ChoiceValue(1));
            var nothingIncoming = new Record(Mailbox) { ["name"] = "crb" };
            await Mailboxes.ApplyIncomingChangeAsync(closed, nothingIncoming, CoreScenarioKit.UnknownId, new Dictionary<string, string?>(), default);
            nothingIncoming.Attributes.Keys.Should().Equal("name");

            // A new user address sends the approval back to Pending; the stored address in another case is no change; no address, nothing read.
            var address = $"crb-{run}@example.test";
            var newAddress = new Record(User) { ["internalemailaddress"] = address };
            (await Mailboxes.ApplyAddressChangeAsync(session.S, User, kit.Caller.UserId, newAddress, default)).Should().BeTrue();
            newAddress[MailSchema.ApprovalColumn].Should().Be(new ChoiceValue(MailSchema.ApprovalPending));
            await using (var cmd = session.S.Command("UPDATE data.systemuser SET internalemailaddress = @a WHERE systemuserid = @id"))
            {
                cmd.AddParameter("@a", System.Data.DbType.String, address);
                cmd.AddParameter("@id", System.Data.DbType.Guid, kit.Caller.UserId);
                await cmd.ExecuteNonQueryAsync();
            }
            var sameAddress = new Record(User) { ["internalemailaddress"] = address.ToUpperInvariant() };
            (await Mailboxes.ApplyAddressChangeAsync(session.S, User, kit.Caller.UserId, sameAddress, default)).Should().BeFalse();
            sameAddress.Attributes.Keys.Should().Equal("internalemailaddress");
            var noAddress = new Record(User) { ["firstname"] = "crb" };
            (await Mailboxes.ApplyAddressChangeAsync(closed, User, CoreScenarioKit.UnknownId, noAddress, default)).Should().BeFalse();
            noAddress.Attributes.Keys.Should().Equal("firstname");

            // A changed outgoing method is a delivery change, the stored one (None, no stored row) is not; no delivery column, nothing read.
            (await Mailboxes.ChangedDeliveryColumnsAsync(session.S, User, CoreScenarioKit.UnknownId, new Record(User)
            {
                ["outgoingemaildeliverymethod"] = new ChoiceValue(MailSchema.DeliveryServerSide),
                ["incomingemaildeliverymethod"] = new ChoiceValue(MailSchema.DeliveryNone),
            }, default)).Should().BeEquivalentTo(["outgoingemaildeliverymethod"]);
            (await Mailboxes.ChangedDeliveryColumnsAsync(closed, User, CoreScenarioKit.UnknownId, new Record(User) { ["firstname"] = "crb" }, default))
                .Should().BeEmpty();

            // The queue's name renames its mailbox; its ownerid set to a team moves the mailbox to the team (the object type code of the
            // team table); a row with nothing to set changes nothing.
            await Mailboxes.SyncAsync(session.S, Queue, queue, new Record(Queue) { ["name"] = $"crg-mail rules renamed {run}" }, false, default, kit.Store);
            await Mailboxes.SyncAsync(session.S, Queue, queue, new Record(Queue) { ["ownerid"] = new RecordReference { LogicalName = "team", Id = team } },
                false, default, kit.Store);
            kit.Store.GetTable("team")!.ObjectTypeCode.Should().Be(9);
            await using (var cmd = session.S.Command("SELECT name, ownerid, owneridtype, owninguser, owningteam FROM data.mailbox WHERE regardingobjectid = @id"))
            {
                cmd.AddParameter("@id", System.Data.DbType.Guid, queue);
                await using var rd = await cmd.ExecuteReaderAsync();
                (await rd.ReadAsync()).Should().BeTrue("the queue has its mailbox");
                rd.GetString(0).Should().Be($"crg-mail rules renamed {run}");
                rd.GetGuid(1).Should().Be(team);
                Convert.ToInt32(rd.GetValue(2), CultureInfo.InvariantCulture).Should().Be(9);
                rd.IsDBNull(3).Should().BeTrue();
                rd.GetGuid(4).Should().Be(team);
            }
            var nothing = new Record(Queue) { ["description"] = "crb", ["name"] = "" };
            await Mailboxes.SyncAsync(closed, Queue, queue, nothing, false, default, kit.Store, new HashSet<string>());
            nothing.Attributes.Keys.Should().Equal("description", "name");
            count.Value.Should().Be(0, "the mailbox rules run on the model");
        }
        finally
        {
            await ForgetAsync(kit, [(Queue, queue), ("team", team)]);
        }
    }

    /// <summary>
    /// Decision 3: a user Create, Updates of the user's address and delivery methods, a queue Update of its owner, and mailbox Updates by
    /// a caller, through the organization service, cross no bridge and answer and store as in <c>rows.txt</c> (the steps of its service
    /// path, with the same names and labels, on fixtures of their own).
    /// </summary>
    [Fact]
    public async Task Mailbox_owner_writes_cross_no_bridge()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Guid.NewGuid().ToString("N")[..8];
        const string path = "service";
        var (user, queue, owner2) = (Fixed(810), Fixed(811), Fixed(812));
        var fixtures = new (string, Guid)[] { (Queue, queue), (User, user), (User, owner2) };
        await ForgetAsync(kit, fixtures);
        var businessUnit = await RootBusinessUnitAsync(fx);
        var rows = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "tests", "fixtures", Golden, "rows.txt"));
        try
        {
            kit.Name(user, $"user {path}");
            kit.Name(queue, $"queue {path}");
            kit.Name(owner2, $"owner2 {path}");
            await kit.Admin.CreateAsync(NewUser(owner2, $"crg-mail owner2 {path} {run}", null, businessUnit));
            await AssignRoleAsync(fx, owner2, StandardRoles.BasicUser);
            string Address(string label) => $"crg.{label}.{path}.{run}@example.com";
            async Task<string> NamedRowsAsync(string table, Guid id, string label)
            {
                if (await TestSql.ScalarAsync(kit.ConnectionString, $"SELECT defaultmailbox FROM data.{table} WHERE {table}id = @id", ("@id", id)) is Guid m)
                    kit.Name(m, $"{label} {path}");
                return await OwnerRowAsync(kit, table, id) + await MailboxRowsAsync(kit, id);
            }
            async Task TestedAsync(Guid id)
            {
                await TestSql.ExecAsync(kit.ConnectionString,
                    "UPDATE data.mailbox SET incomingemailstatus = 1, outgoingemailstatus = 1 WHERE regardingobjectid = @id", ("@id", id));
                await TestSql.ExecAsync(kit.ConnectionString,
                    "DELETE FROM meta.mailbox_sync WHERE mailboxid IN (SELECT mailboxid FROM data.mailbox WHERE regardingobjectid = @id)", ("@id", id));
            }
            async Task ApprovedAsync(string table, Guid id)
            {
                await kit.Admin.UpdateAsync(new Entity(table, id) { [MailSchema.ApprovalColumn] = new OptionSetValue(MailSchema.ApprovalApproved) });
                await TestedAsync(id);
            }
            async Task StepAsync(string name, OrganizationRequest request, Func<Task<string>>? after)
            {
                OrganizationResponse? response;
                Exception? fault;
                using (var count = CoreSdkBridges.CountCrossings())
                {
                    (response, fault) = await ViaServiceAsync(kit, request);
                    count.Value.Should().Be(0, $"the {name} crosses no bridge");
                }
                var text = FaultLine(path, name, response, fault) + (fault is null && after is not null ? await after() : "");
                rows.Should().Contain(Text(kit, run, text), $"the {name} answers and stores as in rows.txt");
            }
            static UpdateRequest Update(string table, Guid id, params (string Column, object? Value)[] values)
            {
                var target = new Entity(table, id);
                foreach (var (column, value) in values) target[column] = value;
                return new UpdateRequest { Target = target };
            }

            await StepAsync("Create user with an address", new CreateRequest { Target = NewUser(user, $"crg-mail user {path} {run}", Address("u"), businessUnit) },
                () => NamedRowsAsync(User, user, "mailbox"));
            await StepAsync("Create queue with an address", new CreateRequest { Target = NewQueue(queue, $"crg-mail queue {path} {run}", Address("q")) },
                () => NamedRowsAsync(Queue, queue, "queue mailbox"));
            foreach (var (table, id, label, mailbox) in new[] { (User, user, "u", "mailbox"), (Queue, queue, "q", "queue mailbox") })
            {
                var column = Mailboxes.AddressColumn(table)!;
                Task<string> After() => NamedRowsAsync(table, id, mailbox);
                await ApprovedAsync(table, id);
                await StepAsync($"{table} new address", Update(table, id, (column, Address(label + "2"))), After);
                await ApprovedAsync(table, id);
                await StepAsync($"{table} new address with another approval (administrator)", Update(table, id, (column, Address(label + "4")),
                    (MailSchema.ApprovalColumn, new OptionSetValue(MailSchema.ApprovalRejected))), After);
                await TestedAsync(id);
                await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.mailbox SET outgoingemaildeliverymethod = 2 WHERE regardingobjectid = @id", ("@id", id));
                await StepAsync($"{table} delivery methods sent back as stored", Update(table, id,
                    ("incomingemaildeliverymethod", new OptionSetValue(0)), ("outgoingemaildeliverymethod", new OptionSetValue(0))), After);
                await TestedAsync(id);
                await StepAsync($"{table} incoming delivery method changed", Update(table, id, ("incomingemaildeliverymethod", new OptionSetValue(2))), After);
                await TestedAsync(id);
                await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.mailbox SET outgoingemaildeliverymethod = 0 WHERE regardingobjectid = @id", ("@id", id));
                await StepAsync($"{table} outgoing delivery method changed", Update(table, id, ("outgoingemaildeliverymethod", new OptionSetValue(2))), After);
            }
            await StepAsync("queue ownerid Update to a user", Update(Queue, queue, ("ownerid", new EntityReference(User, owner2))),
                () => NamedRowsAsync(Queue, queue, "queue mailbox"));

            var userMailbox = await MailboxOfAsync(kit, User, user);
            await StepAsync("mailbox name", Update(Mailbox, userMailbox, ("name", $"crg-mail renamed mailbox {path} {run}")), () => MailboxRowsAsync(kit, user));
            await StepAsync("mailbox emailaddress changed", Update(Mailbox, userMailbox, ("emailaddress", "crg.changed@example.com")), null);
            await StepAsync("mailbox regardingobjectid changed", Update(Mailbox, userMailbox, ("regardingobjectid", new EntityReference(Queue, queue))), null);
        }
        finally
        {
            await ForgetAsync(kit, fixtures);
        }
    }

    /// <summary>
    /// Decision 3: the mailbox rules name no SDK type, and the mailbox bridges are gone.
    /// </summary>
    [Fact]
    public void Mailbox_file_is_sdk_free()
    {
        const string file = "src/Xrmd.Core/Mail/Mailboxes.cs";
        var text = File.ReadAllText(Path.Combine(RepositoryRoot(), file));
        new Regex(@"Microsoft\.(Xrm|Crm|PowerPlatform)\b").IsMatch(text).Should().BeFalse($"{file} names no SDK namespace");
        new Regex(@"\b(Entity|EntityReference|OptionSetValue)\b").IsMatch(text).Should().BeFalse($"{file} names no SDK record type");
        foreach (var name in new[] { "Xrmd.Metadata.Sdk", "Xrmd.Abstractions.Sdk", "SdkView", "GetEntity(", "ToSdk(", "ToModel(", "EntityMetadata", "AttributeMetadata" })
            text.Should().NotContain(name, $"{file} is on the model");
        var members = typeof(CoreSdkBridges)
            .GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        members.Should().NotContain(["DemandSupportedDeliveryMethods", "DemandMailboxWritable", "ApplyIncomingChangeAsync", "ApplyAddressChangeAsync",
            "ChangedDeliveryColumnsAsync", "InsertMailboxAsync", "SyncMailboxAsync", "IncomingSettingColumns"]);
    }

    // ---- S.2e4c1, Task 4: the attachment rules, the mailbox test job and the mail secrets on the model ------------------------

    /// <summary>
    /// Decision 4, Decision 5 (replaces the bridge pair of <c>TakeMailSecrets</c>): <see cref="MailSecrets.Take"/> on a mailbox record
    /// without a secret column returns the claimed secrets and leaves the same record; with <c>password</c> it returns it too and the
    /// record becomes a copy without it (the caller's record keeps it). Nothing crosses a bridge.
    /// </summary>
    [Fact]
    public async Task Mail_secrets_are_taken_on_the_model()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var table = kit.Store.GetTable(Mailbox)!;
        using var count = CoreSdkBridges.CountCrossings();

        var record = new Record(Mailbox) { ["name"] = "crb" };
        var original = record;
        var claimed = new Dictionary<string, string?> { ["password"] = "crb-claimed" };
        MailSecrets.Take(table, ref record, claimed).Should().Equal(claimed);
        record.Should().BeSameAs(original);
        record.Attributes.Keys.Should().Equal("name");

        record = new Record(Mailbox) { ["name"] = "crb", ["password"] = "crb-secret" };
        original = record;
        MailSecrets.Take(table, ref record, new Dictionary<string, string?>()).Should().Equal(new Dictionary<string, string?> { ["password"] = "crb-secret" });
        record.Should().NotBeSameAs(original);
        record.Attributes.Keys.Should().Equal("name");
        original.Contains("password").Should().BeTrue();
        count.Value.Should().Be(0, "the secrets are taken on the model");
    }

    /// <summary>
    /// Decision 4, Decision 5 (replaces the bridge pair of <c>EnqueueMailboxTestAsync</c>): <see cref="MailboxTestJob.EnqueueIfScheduledAsync"/>
    /// on the model row. Not scheduled, or scheduled by the server, it reads and writes nothing (a closed session); scheduled by a caller it
    /// adds the <c>asyncoperation</c> row of <c>jobs.txt</c>, and a second call while that one waits adds none. All in one session that is
    /// never committed, so the worker never sees the row. Nothing crosses a bridge.
    /// </summary>
    [Fact]
    public async Task Mailbox_test_is_enqueued_on_the_model()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var jobs = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "tests", "fixtures", Golden, "jobs.txt"));
        var mailbox = Fixed(830);
        kit.Name(mailbox, "extra mailbox");
        await using var scope = kit.Services.CreateAsyncScope();
        var queue = scope.ServiceProvider.GetRequiredService<CoreOperations>().JobQueue;
        using var count = CoreSdkBridges.CountCrossings();

        await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
        {
            await conn.CloseAsync();
            var closed = new DataSession(conn, null);
            foreach (var (caller, scheduled) in new[] { (kit.Caller, (bool?)false), (kit.Caller, null), (Caller.Internal, true) })
            {
                var skipped = new Record(Mailbox) { ["name"] = "crb" };
                if (scheduled is not null) skipped[MailSchema.TestScheduled] = scheduled;
                var keys = skipped.Attributes.Keys.ToList();
                await MailboxTestJob.EnqueueIfScheduledAsync(closed, caller, queue, Mailbox, mailbox, skipped, default);
                skipped.Attributes.Keys.Should().Equal(keys, "a mailbox test not scheduled by a caller leaves the row as it is");
            }
            await MailboxTestJob.EnqueueIfScheduledAsync(closed, kit.Caller, queue, "contact", mailbox,
                new Record("contact") { [MailSchema.TestScheduled] = true }, default);
        }

        await using var session = await CoreSdkBridgeTests.Session.OpenAsync(kit.ConnectionString);
        async Task<List<string>> JobsAsync()
        {
            var rows = new List<string>();
            await using var cmd = session.S.Command(
                "SELECT operationtype, name, messagename, primaryentitytype, data, regardingobjectid, ownerid, owningbusinessunit FROM data.asyncoperation " +
                "WHERE regardingobjectid = @m AND operationtype = @t");
            cmd.AddParameter("@m", System.Data.DbType.Guid, mailbox);
            cmd.AddParameter("@t", System.Data.DbType.Int32, AsyncOperationQueue.MailboxTest);
            await using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                rows.Add(string.Join(", ", Enumerable.Range(0, rd.FieldCount)
                    .Select(i => rd.GetName(i).ToLowerInvariant() + "=" + Cell(rd.IsDBNull(i) ? null : rd.GetValue(i)))));
            return rows;
        }
        (await JobsAsync()).Should().BeEmpty("no leftover of an earlier run");
        var row = new Record(Mailbox) { [MailSchema.TestScheduled] = true };
        await MailboxTestJob.EnqueueIfScheduledAsync(session.S, kit.Caller, queue, Mailbox, mailbox, row, default);
        var queued = await JobsAsync();
        queued.Should().ContainSingle("the test job is queued");
        jobs.Should().Contain(kit.Normalize(queued[0]) + "\n", "the row is the one of jobs.txt");
        row.Attributes.Keys.Should().Equal(MailSchema.TestScheduled);
        row[MailSchema.TestScheduled].Should().Be(true);

        await MailboxTestJob.EnqueueIfScheduledAsync(session.S, kit.Caller, queue, Mailbox, mailbox, row, default);
        (await JobsAsync()).Should().Equal(queued, "one test of the mailbox is still waiting");
        count.Value.Should().Be(0, "the test job is queued on the model");
    }

    /// <summary>
    /// Decision 4: every write of <c>rows.txt</c>, <c>attachments.txt</c> and <c>jobs.txt</c> (the tests that write them, run again
    /// under one count: their service writes, the other paths and the arrangement) crosses no bridge, and answers and stores as their
    /// goldens hold.
    /// </summary>
    [Fact]
    public async Task Mail_writes_cross_no_bridge()
    {
        using var count = CoreSdkBridges.CountCrossings();
        await Mail_rows_are_todays();
        count.Value.Should().Be(0, "the writes of rows.txt cross no bridge");
        await Attachment_rules_are_todays();
        count.Value.Should().Be(0, "the writes of attachments.txt cross no bridge");
        await Mailbox_test_jobs_are_todays();
        count.Value.Should().Be(0, "the writes of jobs.txt cross no bridge");
    }

    /// <summary>
    /// Decision 4: the attachment rules and the mailbox test job name no SDK type, and the mail section of <see cref="CoreSdkBridges"/>
    /// is gone (no mail member, no mail namespace).
    /// </summary>
    [Fact]
    public void Mail_section_is_gone()
    {
        foreach (var file in new[] { "src/Xrmd.Core/Mail/EmailAttachments.cs", "src/Xrmd.Core/Mail/MailboxTestJob.cs" })
        {
            var text = File.ReadAllText(Path.Combine(RepositoryRoot(), file));
            new Regex(@"Microsoft\.(Xrm|Crm|PowerPlatform)\b").IsMatch(text).Should().BeFalse($"{file} names no SDK namespace");
            new Regex(@"\b(Entity|EntityReference|OptionSetValue|ColumnSet)\b").IsMatch(text).Should().BeFalse($"{file} names no SDK record type");
            foreach (var name in new[] { "Xrmd.Metadata.Sdk", "Xrmd.Abstractions.Sdk", "SdkView", "GetEntity(", "ToSdk(", "ToModel(", "EntityMetadata", "AttributeMetadata" })
                text.Should().NotContain(name, $"{file} is on the model");
        }
        var members = typeof(CoreSdkBridges)
            .GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .Select(m => m.Name).ToList();
        foreach (var part in new[] { "Mail", "Profile", "Attachment", "Delivery", "IncomingChange", "AddressChange", "OrganizationColumns", "StoredEmail" })
            members.Should().NotContain(m => m.Contains(part, StringComparison.Ordinal), $"no bridge of {part} is left");
        var bridges = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Xrmd.Core", "Sdk", "CoreSdkBridges.cs"));
        bridges.Should().NotContain("using Xrmd.Core.Mail;").And.NotContain("using Xrmd.Pipeline.Mail;");
    }
}
