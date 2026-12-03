using System.Collections;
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
using MimeKit;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Core.Mail;
using Xrmd.Files;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Async;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using static Xrmd.Integration.Tests.SecurityTestHelper;
using ChoiceValue = Xrmd.Model.Records.ChoiceValue;
using ModelRecord = Xrmd.Model.Records.Record;
using ModelRequest = Xrmd.Model.Messages.Request;
using RecordCollection = Xrmd.Model.Records.RecordCollection;
using RecordReference = Xrmd.Model.Records.RecordReference;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2e4c2, Task 1: the probes of SendEmail, GetTrackingTokenEmail, the email send job (<see cref="EmailSendJob"/>) and incoming email
/// (<see cref="IncomingEmailImporter"/>, <see cref="EmailCorrelator"/>, <see cref="IncomingParties"/>), written on the code before they
/// move from the SDK types onto the model; Tasks 2 to 4 keep them green and unchanged. Each test runs on the shared organization with
/// names unique to the run (the run id is written <c>{run}</c>) and fixed ids for the rows it creates (<see cref="Fixed"/>, distinct
/// across the fixtures of the file; a leftover of an earlier run is deleted at the start), removes what it added and puts back the
/// organization columns and the sender policy it changed. The goldens are under <c>tests/fixtures/mail-message-golden/</c>: written
/// once, never rewritten (see its README).
/// </summary>
[Collection("xrmd")]
public sealed class MailMessageProbeTests(XrmdFixture fx)
{
    private const string Golden = "mail-message-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Email = ActivitySchema.Email, User = "systemuser", Queue = QueueSchema.Queue, Profile = MailSchema.EmailServerProfile;
    private const string SendEmail = EmailMessages.SendEmail, GetToken = EmailMessages.GetTrackingTokenEmail;

    private static readonly Regex PluginToken = new("@obj[0-9a-f]{8}-[0-9]+");

    private static readonly Regex IsoDate = new(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?");

    /// <summary>The random part of a Message-ID the send job makes (<see cref="MimeBuilder.NewMessageId"/>).</summary>
    private static readonly Regex NewMessageId = new("[0-9a-f]{32}@");

    /// <summary>The Date header of the incoming messages, and the time the server reports it received them.</summary>
    private static readonly DateTime DateHeader = new(2026, 11, 20, 8, 30, 0, DateTimeKind.Utc), ReceivedOn = new(2026, 11, 20, 8, 31, 0, DateTimeKind.Utc);

    /// <summary>A fixed id of a fixture: <c>d0d0d0d0-0000-4000-8000-0000000c2{n:D3}</c> (each test uses its own hundred).</summary>
    private static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-0000000c2{n:D3}"));

    // ---- paths --------------------------------------------------------------------------------------------------------------

    private delegate Task<(OrganizationResponse? Response, Exception? Fault)> PathRun(CoreScenarioKit kit, OrganizationRequest request);

    /// <summary>The organization service as the administrator, or impersonating <paramref name="callerId"/> (<c>CallerId</c>).</summary>
    private static async Task<(OrganizationResponse? Response, Exception? Fault)> ViaServiceAsync(CoreScenarioKit kit, OrganizationRequest request,
        Guid? callerId = null)
    {
        try
        {
            var service = callerId is { } id ? TestServices.NewOrganizationService(kit.Services, kit.Fx.AdminObjectId, callerId: id) : kit.Admin;
            return (await service.ExecuteAsync(request), null);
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
    /// <see cref="PipelineCoreSdk"/> calls it) as the administrator, with <paramref name="serverValues"/> when given, in a transaction of
    /// its own committed when the call succeeds (rolled back with <paramref name="commit"/> false, and when it fails), with the nested
    /// delegate of the pipeline.
    /// </summary>
    private static async Task<(OrganizationResponse? Response, Exception? Fault)> ViaBoundaryAsync(CoreScenarioKit kit, OrganizationRequest request,
        IReadOnlyDictionary<string, object?>? serverValues = null, bool commit = true)
    {
        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<IPipelineCore>();
        var executor = scope.ServiceProvider.GetRequiredService<PipelineExecutor>();
        var who = kit.Caller;
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var tx = await conn.BeginTransactionAsync();
        var session = new DataSession(conn, tx);
        try
        {
            var response = await core.ExecuteCoreAsync(request, who, session,
                (nested, ct) => executor.ExecuteAsync(nested,
                    new InvocationContext(who, who.UserId, 2, null, session, Guid.NewGuid()) { IsCoreCascade = CascadeHint.IsMarked(nested) }, ct),
                serverValues, default);
            if (commit)
            {
                await tx.CommitAsync();
                session.Committed();
            }
            else
            {
                await tx.RollbackAsync();
                session.RolledBack();
            }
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

    private static IReadOnlyList<(string Name, PathRun Run)> Paths() =>
    [
        ("service", (kit, request) => ViaServiceAsync(kit, request)),
        ("pipeline", ViaPipelineAsync),
        ("boundary", (kit, request) => ViaBoundaryAsync(kit, request)),
    ];

    /// <summary>A Web API call as the administrator: <c>{status} {body}</c>, the body with its properties by name and ISO dates <c>{date}</c>.</summary>
    private async Task<string> WebAsync(CoreScenarioKit kit, HttpMethod method, string uri, JsonNode? body)
    {
        using var client = kit.CreateClient();
        using var request = new HttpRequestMessage(method, Api + uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, client.BaseAddress!.ToString()));
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var answer = await client.SendAsync(request);
        var text = await answer.Content.ReadAsStringAsync();
        return ((int)answer.StatusCode).ToString(CultureInfo.InvariantCulture) + " " +
               (text.Length == 0 ? "(no body)" : Sorted(JsonNode.Parse(text))?.ToJsonString(Relaxed) ?? "null");
    }

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static JsonNode? Sorted(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                var sorted = new JsonObject();
                foreach (var (key, value) in o.OrderBy(p => p.Key, StringComparer.Ordinal)) sorted[key] = Sorted(value);
                return sorted;
            case JsonArray a:
                return new JsonArray([.. a.Select(Sorted)]);
            case JsonValue v when v.TryGetValue<string>(out var s):
                return JsonValue.Create(IsoDate.Replace(s, "{date}"));
            default:
                return node?.DeepClone();
        }
    }

    // ---- lines and rows -----------------------------------------------------------------------------------------------------

    /// <summary><c>{path} {case}: {type}|0x{code:X8}|{status}|{message}</c>, or <c>OK {type}|{ResponseName}</c>.</summary>
    private static string FaultLine(string path, string name, OrganizationResponse? response, Exception? fault)
    {
        var outcome = fault switch
        {
            null => "OK " + response!.GetType().Name + "|" + response.ResponseName,
            XrmdFaultException x => string.Create(CultureInfo.InvariantCulture, $"{x.GetType().Name}|0x{x.ErrorCode:X8}|{x.HttpStatus}|{OneLine(x.Message)}"),
            _ => fault.GetType().Name + "|-|-|" + OneLine(fault.Message),
        };
        return $"{path} {name}: {outcome}\n";
    }

    /// <summary>The fault line, then the response (type, <c>ResponseName</c>, <c>Results</c>) when there is one.</summary>
    private static string Outcome(string path, string name, OrganizationResponse? response, Exception? fault) =>
        FaultLine(path, name, response, fault) + (response is null ? "" : CoreDump.Response(response, null));

    private static string OneLine(string text) => text.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

    /// <summary>
    /// A run id of eight characters that always holds a letter, so its upper-case form differs from it and <see cref="Text"/> masks
    /// both the same way on every run.
    /// </summary>
    private static string Run() => "r" + Guid.NewGuid().ToString("N")[..7];

    /// <summary>The golden text: the generated Message-IDs, the kit's ids by role or number, then the run id <c>{run}</c> (<c>{RUN}</c> in upper case).</summary>
    private static string Text(CoreScenarioKit kit, string run, string text) =>
        kit.Normalize(NewMessageId.Replace(text, "{messageid}@")).Replace(run, "{run}", StringComparison.Ordinal)
            .Replace(run.ToUpperInvariant(), "{RUN}", StringComparison.Ordinal);

    /// <summary>
    /// The rows of <paramref name="sql"/>, one line each (<c>column=value</c>, in the select's order), in the order of their
    /// <see cref="CoreScenarioKit.Mask"/>.
    /// </summary>
    private static async Task<string> RowsAsync(CoreScenarioKit kit, string title, string sql, params (string Name, object? Value)[] parameters)
    {
        var rows = new List<string>();
        await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
        await using (var cmd = TestSql.Command(conn, sql, parameters))
        await using (var rd = await cmd.ExecuteReaderAsync())
            while (await rd.ReadAsync())
            {
                var cells = new List<string>();
                for (var i = 0; i < rd.FieldCount; i++) cells.Add(rd.GetName(i).ToLowerInvariant() + "=" + Cell(rd.IsDBNull(i) ? null : rd.GetValue(i)));
                rows.Add(string.Join(", ", cells));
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

    /// <summary>A record reference, SDK or model, as <c>{table}:{id}</c> (a value, never its CLR type: Task 2 changes the type).</summary>
    private static string Ref(object? reference) => reference switch
    {
        null => "null",
        EntityReference e => e.LogicalName + ":" + e.Id.ToString("D"),
        RecordReference r => r.LogicalName + ":" + r.Id.ToString("D"),
        _ => "?" + reference.GetType().Name,
    };

    /// <summary>The <c>MaxLength</c> of a text or memo column of the cached metadata.</summary>
    private static int MaxLength(CoreScenarioKit kit, string table, string column) =>
        kit.Store.GetTable(table)!.Attributes!.First(a => a.LogicalName == column) switch
        {
            Xrmd.Model.Metadata.TextColumn { MaxLength: { } length } => length,
            Xrmd.Model.Metadata.MemoColumn { MaxLength: { } length } => length,
            _ => int.MaxValue,
        };

    // ---- the organization -----------------------------------------------------------------------------------------------------

    /// <summary>The organization columns the tests change; each test puts them back as it found them.</summary>
    private static readonly string[] OrgColumns =
    [
        "trackingprefix", "trackingtokeniddigits", "nexttrackingnumber", "maximumtrackingnumber", "allowunresolvedpartiesonemailsend",
        MailSchema.CorrelationEnabledColumn, "blockedattachments", "maxuploadfilesize",
    ];

    /// <summary>The organization columns of <see cref="OrgColumns"/> and the <c>organizationsetting</c> rows of the sender policy as found.</summary>
    private sealed record OrgState(object?[] Columns, List<object?[]> Policy);

    private static async Task<OrgState> SaveOrgAsync(CoreScenarioKit kit) => new(
        (await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {string.Join(", ", OrgColumns)} FROM data.organization")).Single(),
        await TestSql.RowsAsync(kit.ConnectionString, "SELECT organizationsettingid, value FROM data.organizationsetting WHERE settingdefinitionid = @id",
            ("@id", AppModuleSchema.EmailSendFromId)));

    private static async Task RestoreOrgAsync(CoreScenarioKit kit, OrgState state)
    {
        var sets = new List<string>();
        var parameters = new List<(string, object?)>();
        for (var i = 0; i < OrgColumns.Length; i++)
            if (state.Columns[i] is null) sets.Add(OrgColumns[i] + " = NULL");
            else
            {
                sets.Add(string.Create(CultureInfo.InvariantCulture, $"{OrgColumns[i]} = @p{i}"));
                parameters.Add((string.Create(CultureInfo.InvariantCulture, $"@p{i}"), state.Columns[i]));
            }
        await TestSql.ExecAsync(kit.ConnectionString, $"UPDATE data.organization SET {string.Join(", ", sets)}", [.. parameters]);
        var kept = state.Policy.Select(r => (Guid)r[0]!).ToHashSet();
        foreach (var row in await TestSql.RowsAsync(kit.ConnectionString,
                     "SELECT organizationsettingid FROM data.organizationsetting WHERE settingdefinitionid = @id", ("@id", AppModuleSchema.EmailSendFromId)))
            if (!kept.Contains((Guid)row[0]!))
                await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.organizationsetting WHERE organizationsettingid = @id", ("@id", row[0]));
        foreach (var row in state.Policy)
            await TestSql.ExecAsync(kit.ConnectionString, row[1] is null
                ? "UPDATE data.organizationsetting SET value = NULL WHERE organizationsettingid = @id"
                : "UPDATE data.organizationsetting SET value = @v WHERE organizationsettingid = @id", ("@id", row[0]), ("@v", row[1] ?? ""));
    }

    /// <summary>
    /// Sets the organization state of a case explicitly (nothing an earlier case left counts): tracking tokens on (<c>CRM:</c>, four
    /// digits) or off, the next and the maximum tracking number, unresolved recipients allowed or not, correlation on or off, the default
    /// blocked attachments, the upload limit, and the sender policy (<c>null</c>: no value, the default <c>userOrQueue</c>).
    /// </summary>
    private static async Task SetOrgAsync(CoreScenarioKit kit, bool tracking = false, int next = 7, int? max = null, bool allowUnresolved = false,
        bool correlation = true, string? policy = null, int maxUpload = 5242880)
    {
        await TestSql.ExecAsync(kit.ConnectionString,
            $"UPDATE data.organization SET trackingprefix = {(tracking ? "'CRM:'" : "NULL")}, trackingtokeniddigits = {(tracking ? "4" : "NULL")}, " +
            string.Create(CultureInfo.InvariantCulture, $"nexttrackingnumber = {next}, maximumtrackingnumber = {(max is { } m ? m.ToString(CultureInfo.InvariantCulture) : "NULL")}, ") +
            $"allowunresolvedpartiesonemailsend = {(allowUnresolved ? TestSql.True : TestSql.False)}, " +
            $"{MailSchema.CorrelationEnabledColumn} = {(correlation ? TestSql.True : TestSql.False)}, blockedattachments = @blocked, " +
            string.Create(CultureInfo.InvariantCulture, $"maxuploadfilesize = {maxUpload}"),
            ("@blocked", MailSchema.DefaultBlockedAttachments));
        var exists = await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.organizationsetting WHERE settingdefinitionid = @id",
            ("@id", AppModuleSchema.EmailSendFromId)) > 0;
        if (exists)
            await TestSql.ExecAsync(kit.ConnectionString, policy is null
                ? "UPDATE data.organizationsetting SET value = NULL WHERE settingdefinitionid = @id"
                : "UPDATE data.organizationsetting SET value = @v WHERE settingdefinitionid = @id", ("@id", AppModuleSchema.EmailSendFromId), ("@v", policy ?? ""));
        else if (policy is not null)
            await kit.Admin.CreateAsync(new Entity(AppModuleSchema.OrganizationSetting)
            {
                ["uniquename"] = AppModuleSchema.EmailSendFrom, ["displayname"] = AppModuleSchema.EmailSendFrom, ["value"] = policy,
                ["settingdefinitionid"] = new EntityReference(AppModuleSchema.SettingDefinition, AppModuleSchema.EmailSendFromId),
            });
    }

    // ---- arrangement --------------------------------------------------------------------------------------------------------

    private static Entity NewUser(Guid id, string fullname, string? address, Guid businessUnit, Guid? objectId = null)
    {
        var user = new Entity(User, id)
        {
            ["fullname"] = fullname, ["domainname"] = $"crg-msg.{Guid.NewGuid():N}@example.com", ["azureactivedirectoryobjectid"] = objectId ?? Guid.NewGuid(),
            ["businessunitid"] = new EntityReference("businessunit", businessUnit),
        };
        if (address is not null) user["internalemailaddress"] = address;
        return user;
    }

    private static Entity NewQueue(Guid id, string name, string? address, int viewType = 0)
    {
        var queue = new Entity(Queue, id) { ["name"] = name, ["queueviewtype"] = new OptionSetValue(viewType), ["queuetypecode"] = new OptionSetValue(1) };
        if (address is not null) queue["emailaddress"] = address;
        return queue;
    }

    private static Entity NewContact(Guid id, string name, string? address, Guid? owner = null)
    {
        var contact = new Entity("contact", id) { ["firstname"] = name, ["lastname"] = "Example" };
        if (address is not null) contact["emailaddress1"] = address;
        if (owner is { } o) contact["ownerid"] = new EntityReference(User, o);
        return contact;
    }

    private static Entity NewAccount(Guid id, string name, string? address, Guid? owner = null)
    {
        var account = new Entity("account", id) { ["name"] = name };
        if (address is not null) account["emailaddress1"] = address;
        if (owner is { } o) account["ownerid"] = new EntityReference(User, o);
        return account;
    }

    /// <summary>An SMTP profile with the credentials in it (as <c>EmailSendTests</c>).</summary>
    private static Entity NewProfile(Guid id, string name) => new(Profile, id)
    {
        ["name"] = name, ["servertype"] = new OptionSetValue(4), ["outgoingserverlocation"] = "smtp.example.com", ["outgoingportnumber"] = 587,
        ["outgoingusessl"] = false, ["outgoingauthenticationprotocol"] = new OptionSetValue(3), ["outgoingcredentialretrieval"] = new OptionSetValue(1),
        ["outgoingusername"] = "relay@example.com", ["outgoingpassword"] = "crg-relay-p4ss",
    };

    private static Entity Party(string table, Guid id) => new(ActivitySchema.Party) { [ActivitySchema.PartyId] = new EntityReference(table, id) };

    private static Entity AddressParty(string address) => new(ActivitySchema.Party) { [ActivitySchema.AddressUsed] = address };

    /// <summary>A draft email with the given subject, recipients and sender, created by <paramref name="service"/> (the administrator by default).</summary>
    private static Task<Guid> DraftAsync(CoreScenarioKit kit, Guid id, string? subject, Entity[]? to, Entity[]? from = null,
        OrganizationService? service = null, Action<Entity>? more = null)
    {
        var email = new Entity(Email, id);
        if (subject is not null) email["subject"] = subject;
        if (to is not null) email["to"] = new EntityCollection([.. to]);
        if (from is not null) email["from"] = new EntityCollection([.. from]);
        more?.Invoke(email);
        return (service ?? kit.Admin).CreateAsync(email);
    }

    /// <summary>A Basic User with an address (and so a mailbox) and the privileges given; returns its Entra object id.</summary>
    private async Task<Guid> BasicUserAsync(CoreScenarioKit kit, Guid id, string name, string? address, Guid businessUnit,
        params (string Privilege, DepthMask Depth)[] privileges)
    {
        var oid = Guid.NewGuid();
        await kit.Admin.CreateAsync(NewUser(id, name, address, businessUnit, oid));
        await AssignRoleAsync(fx, id, StandardRoles.BasicUser);
        if (privileges.Length > 0) await GrantAsync(fx, id, team: false, privileges);
        return oid;
    }

    private static async Task<Guid> MailboxOfAsync(CoreScenarioKit kit, string table, Guid owner) =>
        (Guid)(await TestSql.ScalarAsync(kit.ConnectionString, $"SELECT defaultmailbox FROM data.{table} WHERE {table}id = @id", ("@id", owner)))!;

    /// <summary>
    /// Removes the rows of the given ids and what came with them, so a test starts and ends without them: emails (and the emails the
    /// listed users and teams own) through the service once reopened, with their send jobs and queue items; contacts, accounts, queues
    /// and profiles through the service (a profile is unset from the mailboxes that name it first); teams through the service; users in
    /// SQL (a user cannot be deleted through the service) with their mailboxes, mail secrets, sync state, jobs, default queue, settings
    /// and roles.
    /// </summary>
    private static async Task ForgetAsync(CoreScenarioKit kit, IEnumerable<(string Table, Guid Id)> rows)
    {
        var list = rows.ToList();
        var cs = kit.ConnectionString;
        async Task<bool> ExistsAsync(string table, Guid id) =>
            await TestSql.CountAsync(cs, $"SELECT COUNT(*) FROM data.{table} WHERE {(table == Email ? "activityid" : table + "id")} = @id", ("@id", id)) > 0;
        var emails = list.Where(r => r.Table == Email).Select(r => r.Id).ToList();
        foreach (var (_, owner) in list.Where(r => r.Table is User or "team"))
            emails.AddRange((await TestSql.RowsAsync(cs, "SELECT activityid FROM data.email WHERE ownerid = @id", ("@id", owner))).Select(r => (Guid)r[0]!));
        foreach (var id in emails.Distinct())
        {
            await TestSql.ExecAsync(cs, "DELETE FROM data.asyncoperation WHERE regardingobjectid = @id", ("@id", id));
            await TestSql.ExecAsync(cs, "DELETE FROM data.queueitem WHERE objectid = @id", ("@id", id));
            if (!await ExistsAsync(Email, id)) continue;
            await TestSql.ExecAsync(cs, "UPDATE data.email SET statecode = 0, statuscode = 1 WHERE activityid = @id", ("@id", id));
            await kit.Admin.DeleteAsync(Email, id);
        }
        foreach (var (table, id) in list.Where(r => r.Table is "contact" or "account" or Queue or Profile))
            if (await ExistsAsync(table, id))
            {
                if (table == Profile)
                    await TestSql.ExecAsync(cs, "UPDATE data.mailbox SET emailserverprofile = NULL WHERE emailserverprofile = @id", ("@id", id));
                if (table == Queue) await TestSql.ExecAsync(cs, "DELETE FROM data.queueitem WHERE queueid = @id", ("@id", id));
                await kit.Admin.DeleteAsync(table, id);
            }
        foreach (var (_, id) in list.Where(r => r.Table is "team"))
            if (await ExistsAsync("team", id))
            {
                await TestSql.ExecAsync(cs, "DELETE FROM data.queueitem WHERE queueid IN (SELECT queueid FROM data.team WHERE teamid = @id)", ("@id", id));
                await kit.Admin.DeleteAsync("team", id);
            }
        foreach (var (_, id) in list.Where(r => r.Table is User))
        {
            if (!await ExistsAsync(User, id)) continue;
            var defaultQueue = await TestSql.ScalarAsync(cs, "SELECT queueid FROM data.systemuser WHERE systemuserid = @id", ("@id", id)) as Guid?;
            const string MailboxIds = "SELECT mailboxid FROM data.mailbox WHERE regardingobjectid IN (@u, @q) OR ownerid = @u";
            await TestSql.ExecAsync(cs, $"""
                DELETE FROM meta.mail_secret WHERE recordid IN ({MailboxIds});
                DELETE FROM meta.mailbox_sync WHERE mailboxid IN ({MailboxIds});
                DELETE FROM data.asyncoperation WHERE regardingobjectid IN ({MailboxIds}) OR ownerid = @u;
                DELETE FROM data.mailbox WHERE regardingobjectid IN (@u, @q) OR ownerid = @u;
                DELETE FROM data.queuemembership WHERE systemuserid = @u OR queueid = @q;
                DELETE FROM data.queueitem WHERE queueid = @q;
                DELETE FROM data.queue WHERE queueid = @q;
                DELETE FROM data.usersettings WHERE systemuserid = @u;
                DELETE FROM data.systemuserroles WHERE systemuserid = @u;
                DELETE FROM data.systemuser WHERE systemuserid = @u;
                """, ("@u", id), ("@q", defaultQueue ?? id));
        }
        kit.Cache.Invalidate();
    }

    // ---- SendEmail ----------------------------------------------------------------------------------------------------------

    /// <summary>What SendEmail left on the email, its sender party, its pointer, its send job, its queue items and the counter.</summary>
    private static async Task<string> SentRowsAsync(CoreScenarioKit kit, Guid id) =>
        await RowsAsync(kit, "email", "SELECT statecode, statuscode, directioncode, senton, deliveryattempts, subject, trackingtoken FROM data.email WHERE activityid = @id",
            ("@id", id))
        + await RowsAsync(kit, "from", "SELECT partyid, addressused FROM data.activityparty WHERE activityid = @id AND participationtypemask = 1", ("@id", id))
        + await RowsAsync(kit, "activitypointer", "SELECT statecode, statuscode FROM data.activitypointer WHERE activityid = @id", ("@id", id))
        + await RowsAsync(kit, "send job",
            "SELECT operationtype, name, messagename, data, ownerid, regardingobjectid FROM data.asyncoperation WHERE regardingobjectid = @id AND operationtype = @t",
            ("@id", id), ("@t", AsyncOperationQueue.EmailSend))
        + await RowsAsync(kit, "queue items", "SELECT queueid, statecode, statuscode FROM data.queueitem WHERE objectid = @id", ("@id", id))
        + await RowsAsync(kit, "organization", "SELECT nexttrackingnumber FROM data.organization");

    /// <summary>A case of <c>SendEmail_is_todays</c>: the request's values, the email's arrangement and the organization's state.</summary>
    private sealed record SendCase(string Name, bool IssueSend, string? TrackingToken, Func<Guid, string, Task> Arrange, Func<Task> Org,
        Guid? CallerId = null);

    /// <summary>
    /// Review Focus 2 and 3: SendEmail on each path and the Web API, each case on a new draft email of its own and with the organization
    /// state set before it: the response, then the email's state, status, direction, <c>senton</c>, attempts, subject and token, its
    /// sender party, its pointer, its send job, its queue items and the next tracking number (<c>sendemail.txt</c>).
    /// </summary>
    [Fact]
    public async Task SendEmail_is_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Run();
        var businessUnit = await RootBusinessUnitAsync(fx);
        // Per path p (0 service, 1 pipeline, 2 boundary, 3 webapi): the email of case k is 100 + 20p + k; 183 + p the email whose token a
        // subject quotes. 180 the recipient (a contact), 181 the queue, 182 the impersonated user.
        const int Cases = 13;
        Guid Mail(int p, int k) => Fixed(100 + 20 * p + k);
        var (contact, queue, user) = (Fixed(180), Fixed(181), Fixed(182));
        var fixtures = (from p in Enumerable.Range(0, 4) from k in Enumerable.Range(0, Cases) select (Email, Mail(p, k)))
            .Concat(Enumerable.Range(0, 4).Select(p => (Email, Fixed(183 + p))))
            .Concat([("contact", contact), (Queue, queue), (User, user)]).ToList();
        fixtures.Select(f => f.Item2).Should().OnlyHaveUniqueItems();
        await ForgetAsync(kit, fixtures);
        var org = await SaveOrgAsync(kit);
        var file = new StringBuilder();
        try
        {
            kit.Name(contact, "contact");
            kit.Name(queue, "queue");
            kit.Name(user, "impersonated user");
            await kit.Admin.CreateAsync(NewContact(contact, "crg-send", $"crg.contact.{run}@example.com"));
            await kit.Admin.CreateAsync(NewQueue(queue, $"crg-send queue {run}", $"crg.queue.{run}@example.com"));
            await BasicUserAsync(kit, user, $"crg-send user {run}", $"crg.user.{run}@example.com", businessUnit,
                ("prvCreateActivity", DepthMask.Basic), ("prvReadActivity", DepthMask.Basic), ("prvWriteActivity", DepthMask.Basic),
                ("prvReadContact", DepthMask.Global));
            var impersonated = TestServices.NewOrganizationService(kit.Services, fx.AdminObjectId, callerId: user);
            Entity[] to = [Party("contact", contact)];
            Entity[] fromQueue = [Party(Queue, queue)];
            string Subject(string label, string path) => $"crg-send {label} {path} {run}";

            var cases = new SendCase[]
            {
                new("IssueSend false, no from", false, null, (id, path) => DraftAsync(kit, id, Subject("false", path), to), () => SetOrgAsync(kit)),
                new("IssueSend true, no from", true, null, (id, path) => DraftAsync(kit, id, Subject("true", path), to), () => SetOrgAsync(kit)),
                new("TrackingToken given, in the subject (tracking on)", true, "CRM:0099",
                    (id, path) => DraftAsync(kit, id, Subject("given-in", path) + " CRM:0099", to), () => SetOrgAsync(kit, tracking: true)),
                new("TrackingToken given, not in the subject (tracking on)", true, "CRM:0099",
                    (id, path) => DraftAsync(kit, id, Subject("given-out", path), to), () => SetOrgAsync(kit, tracking: true)),
                new("tracking on, no TrackingToken (nexttrackingnumber 7)", true, null,
                    (id, path) => DraftAsync(kit, id, Subject("tracked", path), to), () => SetOrgAsync(kit, tracking: true)),
                new("failed email sent again, its own token in the subject", true, null, async (id, path) =>
                {
                    await DraftAsync(kit, id, Subject("failed", path) + " CRM:0005", to);
                    await TestSql.ExecAsync(kit.ConnectionString,
                        "UPDATE data.email SET statecode = 0, statuscode = 8, trackingtoken = 'CRM:0005', senton = @senton WHERE activityid = @id",
                        ("@id", id), ("@senton", new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc)));
                }, () => SetOrgAsync(kit, tracking: true)),
                new("another email's token in the subject", true, null,
                    (id, path) => DraftAsync(kit, id, "Re: " + Subject("quoted", path) + " CRM:0042", to), () => SetOrgAsync(kit, tracking: true)),
                new("tracking off, TrackingToken given", true, "XV:0001", (id, path) => DraftAsync(kit, id, Subject("off", path), to), () => SetOrgAsync(kit)),
                new("no subject (tracking on)", true, null, (id, _) => DraftAsync(kit, id, null, to), () => SetOrgAsync(kit, tracking: true)),
                new("from a queue with an active queue item", true, null, async (id, path) =>
                {
                    await DraftAsync(kit, id, Subject("queued", path), to, fromQueue);
                    var item = ((AddToQueueResponse)await kit.Admin.ExecuteAsync(new AddToQueueRequest
                        { Target = new EntityReference(Email, id), DestinationQueueId = queue })).QueueItemId;
                    kit.Name(item, $"item {path}");
                }, () => SetOrgAsync(kit)),
                new("allowunresolvedpartiesonemailsend on, an address-only recipient", true, null,
                    (id, path) => DraftAsync(kit, id, Subject("unresolved", path), [AddressParty($"crg.nobody.{path}.{run}@example.com")]),
                    () => SetOrgAsync(kit, allowUnresolved: true)),
                new("queueOnly, a queue sender", true, null, (id, path) => DraftAsync(kit, id, Subject("queue-only", path), to, fromQueue),
                    () => SetOrgAsync(kit, policy: AppModuleSchema.EmailSendFromQueueOnly)),
                new("no from, under CallerId impersonation", true, null,
                    (id, path) => DraftAsync(kit, id, Subject("impersonated", path), to, service: impersonated), () => SetOrgAsync(kit), CallerId: user),
            };
            cases.Should().HaveCount(Cases);

            var paths = Paths().Select(p => (p.Name, (PathRun?)p.Run)).Append(("webapi", null)).ToList();
            for (var p = 0; p < paths.Count; p++)
            {
                var (path, runPath) = paths[p];
                // The email whose token another email's subject quotes (stored on it, as SendEmail stores one).
                var quoted = Fixed(183 + p);
                kit.Name(quoted, $"quoted email {path}");
                await DraftAsync(kit, quoted, Subject("quoted", path), to);
                await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.email SET trackingtoken = 'CRM:0042' WHERE activityid = @id", ("@id", quoted));
                file.Append("=== ").Append(path).Append(" ===\n");
                for (var k = 0; k < cases.Length; k++)
                {
                    var c = cases[k];
                    // Impersonation is a header of the organization service: the service path only.
                    if (c.CallerId is not null && path != "service") continue;
                    var id = Mail(p, k);
                    kit.Name(id, $"email {k} {path}");
                    await c.Org();
                    await c.Arrange(id, path);
                    if (runPath is null)
                    {
                        var body = new JsonObject { ["IssueSend"] = c.IssueSend };
                        if (c.TrackingToken is not null) body["TrackingToken"] = c.TrackingToken;
                        file.Append(path).Append(' ').Append(c.Name).Append(": ")
                            .Append(await WebAsync(kit, HttpMethod.Post, $"emails({id})/Microsoft.Dynamics.CRM.SendEmail", body)).Append('\n');
                    }
                    else
                    {
                        var request = new SendEmailRequest { EmailId = id, IssueSend = c.IssueSend };
                        if (c.TrackingToken is not null) request.TrackingToken = c.TrackingToken;
                        var (response, fault) = c.CallerId is { } caller ? await ViaServiceAsync(kit, request, caller) : await runPath(kit, request);
                        file.Append(Outcome(path, c.Name, response, fault));
                    }
                    file.Append(await SentRowsAsync(kit, id));
                }
            }

            CoreDump.AssertGolden("sendemail.txt", Text(kit, run, file.ToString()), Golden);
        }
        finally
        {
            await RestoreOrgAsync(kit, org);
            await ForgetAsync(kit, fixtures);
        }
    }

    // ---- the faults ---------------------------------------------------------------------------------------------------------

    /// <summary>A case of <c>Mail_message_faults_are_todays</c> or <c>Mail_message_parameters_reach_the_core_as_today</c>.</summary>
    private sealed record MessageCase(string Name, Func<Task> Org, Func<Guid, Task>? Arrange, Func<Guid, OrganizationRequest> Request,
        IReadOnlyDictionary<string, object?>? ServerValues = null);

    /// <summary>
    /// Review Focus 1, 2 and 3: the refusals of SendEmail and GetTrackingTokenEmail on each path, one line each (<c>faults.txt</c>),
    /// each SendEmail case on an email of its own and with the organization state set before it. Server values are given at the
    /// boundary only (the other paths have no such argument).
    /// </summary>
    [Fact]
    public async Task Mail_message_faults_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Run();
        var businessUnit = await RootBusinessUnitAsync(fx);
        // Per path p: the email of case k is 200 + 25p + k. 280 another user, 281 the recipient (a contact), 282 a contact as the sender.
        Guid Mail(int p, int k) => Fixed(200 + 25 * p + k);
        var (other, recipient, contactSender) = (Fixed(280), Fixed(281), Fixed(282));
        var cases = FaultCases(kit, run, other, recipient, contactSender);
        cases.Count.Should().BeLessThanOrEqualTo(25);
        var fixtures = (from p in Enumerable.Range(0, 3) from k in Enumerable.Range(0, cases.Count) select (Email, Mail(p, k)))
            .Concat([("contact", recipient), ("contact", contactSender), (User, other)]).ToList();
        fixtures.Select(f => f.Item2).Should().OnlyHaveUniqueItems();
        await ForgetAsync(kit, fixtures);
        var org = await SaveOrgAsync(kit);
        var file = new StringBuilder();
        try
        {
            kit.Name(other, "other user");
            kit.Name(recipient, "recipient");
            kit.Name(contactSender, "contact sender");
            await kit.Admin.CreateAsync(NewUser(other, $"crg-faults other {run}", $"crg.other.{run}@example.com", businessUnit));
            await kit.Admin.CreateAsync(NewContact(recipient, "crg-faults", $"crg.recipient.{run}@example.com"));
            await kit.Admin.CreateAsync(NewContact(contactSender, "crg-faults sender", $"crg.sender.{run}@example.com"));
            for (var p = 0; p < 3; p++)
            {
                var (path, runPath) = Paths()[p];
                for (var k = 0; k < cases.Count; k++)
                {
                    var c = cases[k];
                    if (c.ServerValues is not null && path != "boundary") continue;
                    var id = Mail(p, k);
                    kit.Name(id, $"email {k} {path}");
                    await c.Org();
                    if (c.Arrange is not null) await c.Arrange(id);
                    var request = c.Request(id);
                    var (response, fault) = c.ServerValues is not null ? await ViaBoundaryAsync(kit, request, c.ServerValues) : await runPath(kit, request);
                    file.Append(FaultLine(path, c.Name, response, fault));
                }
            }
            CoreDump.AssertGolden("faults.txt", Text(kit, run, file.ToString()), Golden);
        }
        finally
        {
            await RestoreOrgAsync(kit, org);
            await ForgetAsync(kit, fixtures);
        }
    }

    private static List<MessageCase> FaultCases(CoreScenarioKit kit, string run, Guid other, Guid recipient, Guid contactSender)
    {
        Entity[] to = [Party("contact", recipient)];
        Task Draft(Guid id, Entity[]? recipients = null, Entity[]? from = null, string? subject = null) =>
            DraftAsync(kit, id, subject ?? $"crg-faults {id:N} {run}", recipients ?? to, from);
        OrganizationRequest Send(Guid id, bool issueSend = false) => new SendEmailRequest { EmailId = id, IssueSend = issueSend };
        Task Off() => SetOrgAsync(kit);
        var subjectMax = MaxLength(kit, Email, "subject");
        return
        [
            new("SendEmail without EmailId", Off, null, _ => new OrganizationRequest(SendEmail) { ["IssueSend"] = false }),
            new("SendEmail with EmailId a string", Off, id => Draft(id), id => new OrganizationRequest(SendEmail) { ["EmailId"] = id.ToString("D"), ["IssueSend"] = false }),
            new("SendEmail with EmailId an EntityReference", Off, id => Draft(id),
                id => new OrganizationRequest(SendEmail) { ["EmailId"] = new EntityReference(Email, id), ["IssueSend"] = false }),
            new("SendEmail without IssueSend", Off, id => Draft(id), id => new OrganizationRequest(SendEmail) { ["EmailId"] = id }),
            new("SendEmail with IssueSend a string", Off, id => Draft(id), id => new OrganizationRequest(SendEmail) { ["EmailId"] = id, ["IssueSend"] = "true" }),
            new("SendEmail on an unknown email", Off, null, _ => Send(CoreScenarioKit.UnknownId)),
            new("SendEmail on a completed email", Off, async id =>
            {
                await Draft(id);
                await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.email SET statecode = 1, statuscode = 3 WHERE activityid = @id", ("@id", id));
            }, id => Send(id)),
            new("SendEmail without recipients", Off, id => DraftAsync(kit, id, $"crg-faults lonely {run}", null), id => Send(id, issueSend: true)),
            new("SendEmail from another user", Off, id => Draft(id, from: [Party(User, other)]), id => Send(id, issueSend: true)),
            new("SendEmail from a contact", Off, id => Draft(id, from: [Party("contact", contactSender)]), id => Send(id, issueSend: true)),
            new("SendEmail from an address alone", Off, id => Draft(id, from: [AddressParty($"crg.alone.{run}@example.com")]), id => Send(id, issueSend: true)),
            new("SendEmail with an unresolved recipient", Off, id => Draft(id, [AddressParty($"crg.unresolved.{run}@example.com")]), id => Send(id, issueSend: true)),
            new("SendEmail under queueOnly from the calling user", () => SetOrgAsync(kit, policy: AppModuleSchema.EmailSendFromQueueOnly),
                id => Draft(id, from: [Party(User, kit.Caller.UserId)]), id => Send(id, issueSend: true)),
            new("SendEmail under queueOnly with no sender", () => SetOrgAsync(kit, policy: AppModuleSchema.EmailSendFromQueueOnly),
                id => Draft(id), id => Send(id, issueSend: true)),
            new("SendEmail under an unknown policy value", () => SetOrgAsync(kit, policy: "crgUnknown"), id => Draft(id), id => Send(id, issueSend: true)),
            new("SendEmail with a subject the token pushes past MaxLength", () => SetOrgAsync(kit, tracking: true),
                id => Draft(id, subject: new string('s', subjectMax - 3)), id => Send(id, issueSend: true)),
            new("SendEmail as sendemail in lower case", Off, id => Draft(id), id => new OrganizationRequest("sendemail") { ["EmailId"] = id, ["IssueSend"] = false }),
            new("SendEmail with server values (boundary)", Off, id => Draft(id), id => Send(id),
                new Dictionary<string, object?> { ["senton"] = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc) }),
            new("GetTrackingTokenEmail with tracking off", Off, null, _ => new GetTrackingTokenEmailRequest { Subject = "crg subject" }),
            new("GetTrackingTokenEmail with Subject an int", () => SetOrgAsync(kit, tracking: true), null,
                _ => new OrganizationRequest(GetToken) { ["Subject"] = 42 }),
            new("GetTrackingTokenEmail with Subject an EntityReference", () => SetOrgAsync(kit, tracking: true), null,
                _ => new OrganizationRequest(GetToken) { ["Subject"] = new EntityReference(Email, CoreScenarioKit.UnknownId) }),
            new("GetTrackingTokenEmail with no token left", () => SetOrgAsync(kit, tracking: true, next: 10, max: 9), null,
                _ => new GetTrackingTokenEmailRequest { Subject = "crg subject" }),
        ];
    }

    // ---- the parameters -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 1 (Step 1): through the service, the pipeline and the boundary, each odd value of SendEmail's and
    /// GetTrackingTokenEmail's parameters: the request name and each parameter's CLR type that the <c>CoreOperations.MessageRequest</c>
    /// seam saw at the core (by name; <c>not reached</c> when the call was refused before), the outcome line, the caller's request after
    /// the call (<see cref="CoreDump.RequestText"/>) and, for SendEmail, the email's state and token (<c>parameters.txt</c>).
    /// </summary>
    [Fact]
    public async Task Mail_message_parameters_reach_the_core_as_today()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Run();
        // Per path p: the email of case k is 300 + 25p + k; 380 the recipient (a contact).
        Guid Mail(int p, int k) => Fixed(300 + 25 * p + k);
        var recipient = Fixed(380);
        Task Draft(Guid id) => DraftAsync(kit, id, $"crg-parameters {id:N} {run}", [Party("contact", recipient)]);
        Task Off() => SetOrgAsync(kit);
        Task On() => SetOrgAsync(kit, tracking: true);
        var cases = new List<MessageCase>
        {
            new("SendEmail, EmailId a Guid", Off, Draft, id => new SendEmailRequest { EmailId = id, IssueSend = false }),
            new("SendEmail, EmailId a string", Off, Draft, id => new OrganizationRequest(SendEmail) { ["EmailId"] = id.ToString("D"), ["IssueSend"] = false }),
            new("SendEmail, EmailId an EntityReference", Off, Draft,
                id => new OrganizationRequest(SendEmail) { ["EmailId"] = new EntityReference(Email, id), ["IssueSend"] = false }),
            new("SendEmail, IssueSend missing", Off, Draft, id => new OrganizationRequest(SendEmail) { ["EmailId"] = id }),
            new("SendEmail, IssueSend a string", Off, Draft, id => new OrganizationRequest(SendEmail) { ["EmailId"] = id, ["IssueSend"] = "false" }),
            new("SendEmail, TrackingToken an int", Off, Draft,
                id => new OrganizationRequest(SendEmail) { ["EmailId"] = id, ["IssueSend"] = false, ["TrackingToken"] = 42 }),
            new("SendEmail, TrackingToken empty", Off, Draft, id => new SendEmailRequest { EmailId = id, IssueSend = false, TrackingToken = "" }),
            new("SendEmail, TrackingToken whitespace", Off, Draft, id => new SendEmailRequest { EmailId = id, IssueSend = false, TrackingToken = "  " }),
            new("SendEmail, the name in lower case", Off, Draft, id => new OrganizationRequest("sendemail") { ["EmailId"] = id, ["IssueSend"] = false }),
            new("SendEmail, server values (boundary)", Off, Draft, id => new SendEmailRequest { EmailId = id, IssueSend = false },
                new Dictionary<string, object?> { ["senton"] = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc) }),
            new("GetTrackingTokenEmail, Subject a string", On, null, _ => new GetTrackingTokenEmailRequest { Subject = "crg subject" }),
            new("GetTrackingTokenEmail, no Subject", On, null, _ => new GetTrackingTokenEmailRequest()),
            new("GetTrackingTokenEmail, Subject an int", On, null, _ => new OrganizationRequest(GetToken) { ["Subject"] = 42 }),
            new("GetTrackingTokenEmail, Subject an EntityReference", On, null,
                _ => new OrganizationRequest(GetToken) { ["Subject"] = new EntityReference(Email, CoreScenarioKit.UnknownId) }),
        };
        var fixtures = (from p in Enumerable.Range(0, 3) from k in Enumerable.Range(0, cases.Count) select (Email, Mail(p, k)))
            .Append(("contact", recipient)).ToList();
        fixtures.Select(f => f.Item2).Should().OnlyHaveUniqueItems();
        await ForgetAsync(kit, fixtures);
        var org = await SaveOrgAsync(kit);
        var file = new StringBuilder();
        try
        {
            kit.Name(recipient, "recipient");
            await kit.Admin.CreateAsync(NewContact(recipient, "crg-parameters", $"crg.recipient.{run}@example.com"));
            for (var p = 0; p < 3; p++)
            {
                var (path, runPath) = Paths()[p];
                for (var k = 0; k < cases.Count; k++)
                {
                    var c = cases[k];
                    if (c.ServerValues is not null && path != "boundary") continue;
                    var id = Mail(p, k);
                    kit.Name(id, $"email {k} {path}");
                    await c.Org();
                    if (c.Arrange is not null) await c.Arrange(id);
                    var request = c.Request(id);
                    var seen = new List<ModelRequest>();
                    (OrganizationResponse? Response, Exception? Fault) outcome;
                    CoreOperations.MessageRequest.Value = seen.Add;
                    try
                    {
                        outcome = c.ServerValues is not null ? await ViaBoundaryAsync(kit, request, c.ServerValues) : await runPath(kit, request);
                    }
                    finally
                    {
                        CoreOperations.MessageRequest.Value = null;
                    }
                    file.Append(FaultLine(path, c.Name, outcome.Response, outcome.Fault));
                    if (seen.Count == 0) file.Append("  seam: not reached\n");
                    foreach (var entered in seen)
                        file.Append("  seam: ").Append(entered.Name).Append('(')
                            .Append(string.Join(", ", entered.Parameters.OrderBy(e => e.Key, StringComparer.Ordinal)
                                .Select(e => e.Key + ": " + (e.Value?.GetType().FullName ?? "null"))))
                            .Append(")\n");
                    file.Append(CoreDump.RequestText(request));
                    if (c.Arrange is not null)
                        file.Append(await RowsAsync(kit, "email", "SELECT statecode, statuscode, trackingtoken FROM data.email WHERE activityid = @id", ("@id", id)));
                }
            }
            CoreDump.AssertGolden("parameters.txt", Text(kit, run, file.ToString()), Golden);
        }
        finally
        {
            CoreOperations.MessageRequest.Value = null;
            await RestoreOrgAsync(kit, org);
            await ForgetAsync(kit, fixtures);
        }
    }

    // ---- the tracking tokens ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 3: GetTrackingTokenEmail on each path and the Web API with tracking on: two calls in a row (with and without
    /// <c>Subject</c>), a call rolled back at the boundary, and the counter at its maximum; the response and the organization's
    /// <c>nexttrackingnumber</c> after each (<c>tokens.txt</c>).
    /// </summary>
    [Fact]
    public async Task Tracking_tokens_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Run();
        var org = await SaveOrgAsync(kit);
        var file = new StringBuilder();
        try
        {
            async Task<string> CounterAsync() =>
                "  nexttrackingnumber=" + Cell(await TestSql.ScalarAsync(kit.ConnectionString, "SELECT nexttrackingnumber FROM data.organization")) + "\n";
            var paths = Paths().Select(p => (p.Name, (PathRun?)p.Run)).Append(("webapi", null)).ToList();
            foreach (var (path, runPath) in paths)
            {
                async Task CallAsync(string name, string? subject)
                {
                    if (runPath is null)
                    {
                        var body = new JsonObject();
                        if (subject is not null) body["Subject"] = subject;
                        file.Append(path).Append(' ').Append(name).Append(": ").Append(await WebAsync(kit, HttpMethod.Post, GetToken, body)).Append('\n');
                    }
                    else
                    {
                        var request = new GetTrackingTokenEmailRequest();
                        if (subject is not null) request.Subject = subject;
                        var (response, fault) = await runPath(kit, request);
                        file.Append(Outcome(path, name, response, fault));
                    }
                    file.Append(await CounterAsync());
                }

                await SetOrgAsync(kit, tracking: true, next: 7);
                await CallAsync("first call, with Subject (next 7)", $"crg-tokens {run}");
                await CallAsync("second call, without Subject", null);
                await SetOrgAsync(kit, tracking: true, next: 9, max: 9);
                await CallAsync("at the maximum (next 9, maximum 9)", $"crg-tokens {run}");
                await CallAsync("past the maximum", $"crg-tokens {run}");
            }
            await SetOrgAsync(kit, tracking: true, next: 7);
            var (rolledBack, rollbackFault) = await ViaBoundaryAsync(kit, new GetTrackingTokenEmailRequest { Subject = $"crg-tokens {run}" }, commit: false);
            file.Append(Outcome("boundary", "rolled back (next 7)", rolledBack, rollbackFault)).Append(await CounterAsync());

            CoreDump.AssertGolden("tokens.txt", Text(kit, run, file.ToString()), Golden);
        }
        finally
        {
            await RestoreOrgAsync(kit, org);
        }
    }

    // ---- the send job -------------------------------------------------------------------------------------------------------

    /// <summary>One message handed to the recording provider.</summary>
    private sealed record SentMail(string? From, IReadOnlyList<string> To, string Subject, string? InReplyTo, IReadOnlyList<string> References);

    /// <summary>The recording provider of <c>EmailSendTests</c>: records each message, then runs <see cref="After"/> (which may throw).</summary>
    private sealed class FakeProvider : IMailProvider
    {
        public List<SentMail> Calls { get; } = [];

        public Func<int, Task>? After { get; init; }

        public async Task SendAsync(MimeMessage message, MailProfile profile, MailCredentials credentials, CancellationToken ct)
        {
            Calls.Add(new SentMail(message.From.Mailboxes.FirstOrDefault()?.Address, [.. message.To.Mailboxes.Select(m => m.Address)],
                message.Subject ?? "", message.InReplyTo, [.. message.References]));
            if (After is { } after) await after(Calls.Count);
        }

        public Task TestAsync(string address, MailProfile profile, MailCredentials credentials, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>A case of <c>Send_jobs_are_todays</c>.</summary>
    private sealed record JobCase(string Name, Func<Guid, Task<Guid>> Arrange, Func<Guid, Task>? AfterSend = null, FakeProvider? Provider = null,
        bool AllowUnresolved = false);

    /// <summary>
    /// Review Focus 2: <see cref="EmailSendJob.RunAsync"/> with the recording provider, each case on an email of its own sent by its user
    /// with SendEmail (IssueSend true), the mailboxes and the organization made ready before it: the run's message (or its fault), its
    /// suspension, the provider calls, the email's state, status, attempts, <c>messageid</c>, <c>inreplyto</c> and <c>senton</c>, the
    /// sender mailbox's outgoing status and error columns, the email's queue items and its message key (<c>sendjob.txt</c>).
    /// </summary>
    [Fact]
    public async Task Send_jobs_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Run();
        var businessUnit = await RootBusinessUnitAsync(fx);
        var cs = kit.ConnectionString;
        // 500 the sender (a Basic User), 501 another user, 502 the profile, 503 a private queue, 504 a public queue, 505 the recipient,
        // 506 a contact without an address, 507..509 the received emails of the chain, 510 + k the email of case k.
        var (sender, otherUser, profile, privateQueue, publicQueue, recipient, noAddress) =
            (Fixed(500), Fixed(501), Fixed(502), Fixed(503), Fixed(504), Fixed(505), Fixed(506));
        Guid[] chain = [Fixed(507), Fixed(508), Fixed(509)];
        Guid Mail(int k) => Fixed(510 + k);
        const int Cases = 17;
        var fixtures = Enumerable.Range(0, Cases).Select(k => (Email, Mail(k))).Concat(chain.Select(c => (Email, c)))
            .Concat([("contact", recipient), ("contact", noAddress), (Queue, privateQueue), (Queue, publicQueue), (Profile, profile), (User, sender), (User, otherUser)])
            .ToList();
        fixtures.Select(f => f.Item2).Should().OnlyHaveUniqueItems();
        await ForgetAsync(kit, fixtures);
        var org = await SaveOrgAsync(kit);
        var file = new StringBuilder();
        try
        {
            kit.Name(sender, "sender");
            kit.Name(otherUser, "other user");
            kit.Name(profile, "profile");
            kit.Name(privateQueue, "private queue");
            kit.Name(publicQueue, "public queue");
            kit.Name(recipient, "recipient");
            kit.Name(noAddress, "contact without address");
            for (var i = 0; i < chain.Length; i++) kit.Name(chain[i], $"chain m{i + 1}");
            await SetOrgAsync(kit);
            var oid = await BasicUserAsync(kit, sender, $"crg-job sender {run}", $"crg.sender.{run}@example.com", businessUnit,
                ("prvCreateActivity", DepthMask.Basic), ("prvReadActivity", DepthMask.Basic), ("prvWriteActivity", DepthMask.Basic),
                ("prvReadContact", DepthMask.Global));
            var service = ServiceFor(fx, oid);
            await kit.Admin.CreateAsync(NewUser(otherUser, $"crg-job other {run}", $"crg.other.{run}@example.com", businessUnit));
            await kit.Admin.CreateAsync(NewProfile(profile, $"crg-job relay {run}"));
            await kit.Admin.CreateAsync(NewQueue(privateQueue, $"crg-job private {run}", $"crg.private.{run}@example.com", viewType: 1));
            await kit.Admin.CreateAsync(NewQueue(publicQueue, $"crg-job public {run}", $"crg.public.{run}@example.com"));
            await kit.Admin.CreateAsync(NewContact(recipient, "crg-job", $"crg.recipient.{run}@example.com"));
            await kit.Admin.CreateAsync(NewContact(noAddress, "crg-job no address", null));
            var mailboxes = new Dictionary<string, Guid>();
            foreach (var (table, owner, label) in new[] { (User, sender, "sender mailbox"), (Queue, privateQueue, "private queue mailbox"), (Queue, publicQueue, "public queue mailbox") })
            {
                // Ready as EmailSendTests makes it: approved, on the profile, Server-Side Synchronization, enabled, tested.
                await kit.Admin.UpdateAsync(new Entity(table, owner) { [MailSchema.ApprovalColumn] = new OptionSetValue(MailSchema.ApprovalApproved) });
                var mailbox = await MailboxOfAsync(kit, table, owner);
                kit.Name(mailbox, label);
                mailboxes[label] = mailbox;
                await kit.Admin.UpdateAsync(new Entity(MailSchema.Mailbox, mailbox)
                {
                    [MailSchema.ProfileColumn] = new EntityReference(Profile, profile), ["outgoingemaildeliverymethod"] = new OptionSetValue(2),
                    ["enabledforoutgoingemail"] = true,
                });
            }
            // The chain the reply answers: received emails of the sender, oldest first, each with its Message-ID.
            for (var i = 0; i < chain.Length; i++)
            {
                var received = new Entity(Email, chain[i]) { ["subject"] = $"crg-job received m{i + 1} {run}", ["messageid"] = $"<m{i + 1}.{run}@customer.example>" };
                if (i > 0) received["parentactivityid"] = new EntityReference(Email, chain[i - 1]);
                await service.CreateAsync(received);
            }

            // Every case starts from the same state: the organization's defaults, the three mailboxes ready, the sender's own mailbox its default.
            async Task ReadyAsync(bool allowUnresolved)
            {
                await SetOrgAsync(kit, allowUnresolved: allowUnresolved);
                await TestSql.ExecAsync(cs, $"""
                    UPDATE data.systemuser SET emailrouteraccessapproval = 1, defaultmailbox = @m WHERE systemuserid = @u;
                    UPDATE data.queue SET emailrouteraccessapproval = 1 WHERE queueid IN (@q1, @q2);
                    UPDATE data.mailbox SET emailserverprofile = @p, outgoingemaildeliverymethod = 2, enabledforoutgoingemail = {TestSql.True},
                        statecode = 0, statuscode = 1, outgoingemailstatus = 1, lastsyncerror = NULL, lastsyncerrorcount = 0 WHERE mailboxid IN (@m, @m1, @m2);
                    """, ("@u", sender), ("@m", mailboxes["sender mailbox"]), ("@q1", privateQueue), ("@q2", publicQueue), ("@p", profile),
                    ("@m1", mailboxes["private queue mailbox"]), ("@m2", mailboxes["public queue mailbox"]));
                kit.Cache.Invalidate();
            }
            Entity[] to = [Party("contact", recipient)];
            Task<Guid> Own(Guid id, string label, Entity[]? recipients = null, Entity[]? from = null, Action<Entity>? more = null) =>
                DraftAsync(kit, id, $"crg-job {label} {run}", recipients ?? to, from, service, more);
            Task Sql(string sql, Guid id) => TestSql.ExecAsync(cs, sql, ("@id", id), ("@u", sender), ("@m", mailboxes["sender mailbox"]), ("@other", otherUser));
            FakeProvider Throwing(string message, bool transient, MailFailureScope scope) =>
                new() { After = _ => throw new MailSendException(message, transient) { Scope = scope } };
            var membership = new Relationship(QueueSchema.MembershipRelationshipName);

            var cases = new JobCase[]
            {
                new("sent (success)", id => Own(id, "success")),
                new("a reply in a chain of three", id => Own(id, "reply", more: e => e["parentactivityid"] = new EntityReference(Email, chain[2]))),
                new("a queue sender no longer readable", async id =>
                {
                    await kit.Admin.ExecuteAsync(new AssociateRequest
                        { Target = new EntityReference(Queue, privateQueue), Relationship = membership, RelatedEntities = [new EntityReference(User, sender)] });
                    kit.Cache.Invalidate();
                    return await Own(id, "private", from: [Party(Queue, privateQueue)]);
                }, async _ =>
                {
                    await kit.Admin.ExecuteAsync(new DisassociateRequest
                        { Target = new EntityReference(Queue, privateQueue), Relationship = membership, RelatedEntities = [new EntityReference(User, sender)] });
                    kit.Cache.Invalidate();
                }),
                new("a user sender who is not the owner", id => Own(id, "not-owner"),
                    id => Sql("UPDATE data.activityparty SET partyid = @other WHERE activityid = @id AND participationtypemask = 1", id)),
                new("the policy turned queueOnly after the send", id => Own(id, "policy"),
                    _ => SetOrgAsync(kit, policy: AppModuleSchema.EmailSendFromQueueOnly)),
                new("the sender has no mailbox", id => Own(id, "no-mailbox"), id => Sql("UPDATE data.systemuser SET defaultmailbox = NULL WHERE systemuserid = @u", id)),
                new("the mailbox is not approved", id => Own(id, "not-approved"),
                    id => Sql("UPDATE data.systemuser SET emailrouteraccessapproval = 2 WHERE systemuserid = @u", id)),
                new("the mailbox has no profile", id => Own(id, "no-profile"), id => Sql("UPDATE data.mailbox SET emailserverprofile = NULL WHERE mailboxid = @m", id)),
                new("the mailbox is inactive", id => Own(id, "inactive"), id => Sql("UPDATE data.mailbox SET statecode = 1, statuscode = 2 WHERE mailboxid = @m", id)),
                new("the mailbox is not Server-Side Synchronization", id => Own(id, "not-ssync"),
                    id => Sql("UPDATE data.mailbox SET outgoingemaildeliverymethod = 0 WHERE mailboxid = @m", id)),
                new("the mailbox is not tested", id => Own(id, "not-tested"), id => Sql("UPDATE data.mailbox SET outgoingemailstatus = 0 WHERE mailboxid = @m", id)),
                new("a recipient without an address", id => Own(id, "no-address", [Party("contact", noAddress)])),
                new("a recipient with an invalid address", id => Own(id, "invalid-address", [AddressParty("crg not an address")]), AllowUnresolved: true),
                new("a permanent failure", id => Own(id, "permanent"),
                    Provider: Throwing("SMTP authentication failed.", false, MailFailureScope.Mailbox)),
                new("a transient failure", id => Own(id, "transient"), Provider: Throwing("Server busy (1).", true, MailFailureScope.Mailbox)),
                new("the email no longer Pending Send", id => Own(id, "reopened"),
                    id => Sql("UPDATE data.email SET statecode = 0, statuscode = 1 WHERE activityid = @id", id)),
                new("a queue sender whose items were deactivated", async id =>
                {
                    await Own(id, "queued", from: [Party(Queue, publicQueue)]);
                    var item = ((AddToQueueResponse)await kit.Admin.ExecuteAsync(new AddToQueueRequest
                        { Target = new EntityReference(Email, id), DestinationQueueId = publicQueue })).QueueItemId;
                    kit.Name(item, "item");
                    return id;
                }, Provider: Throwing("SMTP server answered 550: 5.1.1 no such user", false, MailFailureScope.Message)),
            };
            cases.Should().HaveCount(Cases);

            for (var k = 0; k < cases.Length; k++)
            {
                var c = cases[k];
                var id = Mail(k);
                kit.Name(id, $"email {k}");
                await ReadyAsync(c.AllowUnresolved);
                await c.Arrange(id);
                var (sent, sendFault) = await ViaServiceWithAsync(service, new SendEmailRequest { EmailId = id, IssueSend = true });
                if (sendFault is not null)
                {
                    file.Append(FaultLine("job", c.Name + " (SendEmail)", sent, sendFault));
                    continue;
                }
                if (c.AfterSend is not null) await c.AfterSend(id);
                kit.Cache.Invalidate();
                var fake = c.Provider ?? new FakeProvider();
                var job = (await TestSql.RowsAsync(cs,
                    "SELECT asyncoperationid, ownerid, owningbusinessunit, data FROM data.asyncoperation WHERE regardingobjectid = @id AND operationtype = @t",
                    ("@id", id), ("@t", AsyncOperationQueue.EmailSend))).Single();
                var owner = (Guid)job[1]!;
                var runOf = new AsyncOperationRun((Guid)job[0]!, new Caller(owner, (Guid)job[2]!), owner, job[3] as string);
                Exception? runFault = null;
                using (var scope = kit.Services.CreateScope())
                {
                    try
                    {
                        await new EmailSendJob(kit.Services.GetRequiredService<IDbConnectionFactory>(), scope.ServiceProvider.GetRequiredService<CoreOperations>(),
                            new MailProviders(fake, fake), kit.Services.GetRequiredService<FileColumnService>(), kit.Services.GetRequiredService<SecurityGuard>())
                            .RunAsync(runOf, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        runFault = ex;
                    }
                }
                file.Append("run ").Append(c.Name).Append(": ")
                    .Append(runFault is null ? "message=" + OneLine(runOf.CompletionMessage ?? "null") : runFault.GetType().Name + "|" + OneLine(runFault.Message)).Append('\n');
                file.Append("  suspension: ").Append(runOf.Suspension is { } suspension
                    ? "until=+" + (suspension.Until - runOf.Now)?.ToString("c", CultureInfo.InvariantCulture) + " data=" + suspension.Data
                    : "none").Append('\n');
                file.Append("  provider calls: ").Append(fake.Calls.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                foreach (var call in fake.Calls)
                    file.Append("    from=").Append(call.From).Append(", to=[").Append(string.Join("; ", call.To)).Append("], subject=").Append(call.Subject)
                        .Append(", in-reply-to=").Append(call.InReplyTo ?? "null").Append(", references=[").Append(string.Join("; ", call.References)).Append("]\n");
                var mailbox = c.Name.StartsWith("a queue sender no longer", StringComparison.Ordinal) ? mailboxes["private queue mailbox"]
                    : c.Name.StartsWith("a queue sender whose", StringComparison.Ordinal) ? mailboxes["public queue mailbox"] : mailboxes["sender mailbox"];
                file.Append(await RowsAsync(kit, "email",
                        "SELECT statecode, statuscode, deliveryattempts, messageid, inreplyto, senton FROM data.email WHERE activityid = @id", ("@id", id)))
                    .Append(await RowsAsync(kit, "sender mailbox",
                        "SELECT mailboxid, outgoingemailstatus, lastsyncerror, lastsyncerrorcount FROM data.mailbox WHERE mailboxid = @id", ("@id", mailbox)))
                    .Append(await RowsAsync(kit, "queue items", "SELECT queueid, statecode, statuscode FROM data.queueitem WHERE objectid = @id", ("@id", id)))
                    .Append(await RowsAsync(kit, "message key", "SELECT emailid, incoming FROM meta.mail_message WHERE emailid = @id", ("@id", id)));
            }

            CoreDump.AssertGolden("sendjob.txt", Text(kit, run, file.ToString()), Golden);
        }
        finally
        {
            await RestoreOrgAsync(kit, org);
            await ForgetAsync(kit, fixtures);
        }
    }

    private static async Task<(OrganizationResponse? Response, Exception? Fault)> ViaServiceWithAsync(OrganizationService service, OrganizationRequest request)
    {
        try
        {
            return (await service.ExecuteAsync(request), null);
        }
        catch (Exception ex)
        {
            return (null, Unwrap(ex));
        }
    }

    // ---- incoming email -----------------------------------------------------------------------------------------------------

    /// <summary>An incoming message: <c>crg-import {label} {run}</c>, dated <see cref="DateHeader"/>, with the given addresses and Message-ID.</summary>
    private static MimeMessage Incoming(string run, string label, string? from, string[] to, string messageId, string? html = null)
    {
        var m = new MimeMessage { Subject = $"crg-import {label} {run}" };
        if (from is not null) m.From.Add(MailboxAddress.Parse(from));
        foreach (var address in to) m.To.Add(MailboxAddress.Parse(address));
        m.Date = new DateTimeOffset(DateHeader);
        m.Body = new TextPart("html") { Text = html ?? "<p>Hi</p>" };
        m.MessageId = messageId;
        return m;
    }

    /// <summary>
    /// Imports <paramref name="m"/> into <paramref name="mailbox"/> as the sync job does (with the filter given, and the importer's metadata
    /// store <paramref name="metadata"/> when given, else the host's); the outcome or the exception.
    /// </summary>
    private static async Task<string> ImportAsync(CoreScenarioKit kit, Guid mailbox, MimeMessage m, int? filter = MailSchema.FilterAll,
        IMetadataStore? metadata = null)
    {
        MailboxReceiver receiver;
        Caller user;
        await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
        {
            var s = new DataSession(conn, null);
            receiver = (await Mailboxes.ResolveReceiverAsync(s, mailbox, default))!;
            user = await Mailboxes.DeliveryUserAsync(s, receiver, default);
        }
        if (filter is { } f) receiver = receiver with { Filter = f };
        using var scope = kit.Services.CreateScope();
        var importer = new IncomingEmailImporter(kit.Services.GetRequiredService<IDbConnectionFactory>(), scope.ServiceProvider.GetRequiredService<PipelineExecutor>(),
            metadata ?? kit.Store, kit.Services.GetRequiredService<SecurityGuard>());
        var item = new IncomingRef("crg-" + Guid.NewGuid().ToString("N"), m.MessageId is null ? null : $"<{m.MessageId}>", null, ReceivedOn, null);
        try
        {
            return (await importer.ImportAsync(receiver, user, item, m, default)).ToString();
        }
        catch (Exception ex)
        {
            return ex.GetType().Name + "|" + OneLine(ex.Message) + (ex.InnerException is { } inner ? " (inner " + inner.GetType().Name + ")" : "");
        }
    }

    /// <summary>
    /// Removes the service endpoint <paramref name="endpoint"/> left by an earlier run, with the steps that name it (in SQL, as a step of
    /// a removed run may be the only thing left) and its secret (through the service's Delete).
    /// </summary>
    private static async Task ForgetEndpointAsync(CoreScenarioKit kit, Guid endpoint)
    {
        await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.sdkmessageprocessingstep WHERE eventhandler = @id", ("@id", endpoint));
        if (await TestSql.CountAsync(kit.ConnectionString, $"SELECT COUNT(*) FROM data.{ServiceEndpointSchema.Table} WHERE serviceendpointid = @id",
                ("@id", endpoint)) > 0)
            await kit.Admin.DeleteAsync(ServiceEndpointSchema.Table, endpoint);
        await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM meta.serviceendpoint_secret WHERE serviceendpointid = @id", ("@id", endpoint));
        kit.Services.GetRequiredService<StepRegistry>().Invalidate();
    }

    /// <summary>The email that owns the key of <paramref name="messageId"/>; null when none does.</summary>
    private static async Task<Guid?> EmailOfAsync(CoreScenarioKit kit, string messageId) =>
        await TestSql.ScalarAsync(kit.ConnectionString, "SELECT emailid FROM meta.mail_message WHERE messagekey = @k",
            ("@k", MailMessageKeys.KeyOf(MailMessageKeys.Normalize(messageId)!))) as Guid?;

    /// <summary>What an import wrote: the email's columns (text lengths, the source of <c>senton</c>), its parties, attachments, notes and queue items.</summary>
    private static async Task<string> ImportedAsync(CoreScenarioKit kit, Guid id)
    {
        var row = (await TestSql.RowsAsync(kit.ConnectionString,
            "SELECT statecode, statuscode, directioncode, subject, description, messageid, inreplyto, conversationindex, sender, torecipients, " +
            "isduplicatesenderunresolved, correlationmethod, senton, ownerid, regardingobjectid, parentactivityid, emailsender FROM data.email WHERE activityid = @id",
            ("@id", id))).Single();
        static string Length(object? value) => value is string s ? s.Length.ToString(CultureInfo.InvariantCulture) : "null";
        var senton = row[12] is DateTime d
            ? d.Ticks == DateHeader.Ticks ? "the Date header" : d.Ticks == ReceivedOn.Ticks ? "the received time" : "another time"
            : "null";
        var text = new StringBuilder("--- email ---\n")
            .Append("statecode=").Append(Cell(row[0])).Append(", statuscode=").Append(Cell(row[1])).Append(", directioncode=").Append(Cell(row[2]))
            .Append(", subject length=").Append(Length(row[3])).Append(", description length=").Append(Length(row[4])).Append('\n')
            .Append("messageid=").Append(Cell(row[5])).Append(", inreplyto=").Append(Cell(row[6])).Append(", conversationindex=").Append(Cell(row[7])).Append('\n')
            .Append("sender=").Append(Cell(row[8])).Append(", torecipients=").Append(Cell(row[9])).Append(", isduplicatesenderunresolved=").Append(Cell(row[10]))
            .Append(", correlationmethod=").Append(Cell(row[11])).Append(", senton=").Append(senton).Append('\n')
            .Append("ownerid=").Append(Cell(row[13])).Append(", regardingobjectid=").Append(Cell(row[14])).Append(", parentactivityid=").Append(Cell(row[15]))
            .Append(", emailsender=").Append(Cell(row[16])).Append('\n');
        return text
            + await RowsAsync(kit, "parties", "SELECT participationtypemask, partyid, addressused FROM data.activityparty WHERE activityid = @id", ("@id", id))
            + await RowsAsync(kit, "attachments", "SELECT filename, mimetype, filesize FROM data.activitymimeattachment WHERE objectid = @id", ("@id", id))
            + await RowsAsync(kit, "notes", "SELECT subject, notetext FROM data.annotation WHERE objectid = @id", ("@id", id))
            + await RowsAsync(kit, "queue items", "SELECT queueid, statecode, statuscode FROM data.queueitem WHERE objectid = @id", ("@id", id));
    }

    /// <summary>A message with attachments (a <see cref="BodyBuilder"/> body).</summary>
    private static MimeMessage WithAttachments(MimeMessage m, params (string Name, byte[] Body)[] files)
    {
        var builder = new BodyBuilder { HtmlBody = "<p>Files</p>" };
        foreach (var (name, body) in files) builder.Attachments.Add(name, body, ContentType.Parse("application/octet-stream"));
        m.Body = builder.ToMessageBody();
        return m;
    }

    /// <summary>The users, queues and team of the import tests: a Basic User's mailbox, a queue's and a team-owned queue's.</summary>
    private sealed record Receivers(Guid UserMailbox, Guid QueueMailbox, Guid TeamQueueMailbox, string UserAddress, string QueueAddress, string TeamAddress);

    /// <summary>
    /// The mailboxes incoming email is imported into: a Basic User's (<paramref name="ids"/>[0], with the privileges given), a queue's
    /// (<paramref name="ids"/>[2], owned by the Basic User <paramref name="ids"/>[1]) and a team-owned queue's (the default queue of the team
    /// <paramref name="ids"/>[4], whose administrator is the Basic User <paramref name="ids"/>[3]).
    /// </summary>
    private async Task<Receivers> ReceiversAsync(CoreScenarioKit kit, string run, string prefix, Guid[] ids, params (string Privilege, DepthMask Depth)[] privileges)
    {
        var businessUnit = await RootBusinessUnitAsync(fx);
        var (user, queueOwner, queue, lead, team) = (ids[0], ids[1], ids[2], ids[3], ids[4]);
        string Address(string label) => $"crg.{prefix}.{label}.{run}@example.com";
        await BasicUserAsync(kit, user, $"crg-{prefix} user {run}", Address("user"), businessUnit, privileges);
        await BasicUserAsync(kit, queueOwner, $"crg-{prefix} queue owner {run}", null, businessUnit, privileges);
        await kit.Admin.CreateAsync(NewQueue(queue, $"crg-{prefix} queue {run}", Address("queue")));
        await kit.Admin.UpdateAsync(new Entity(Queue, queue) { ["ownerid"] = new EntityReference(User, queueOwner) });
        await BasicUserAsync(kit, lead, $"crg-{prefix} lead {run}", null, businessUnit, privileges);
        await kit.Admin.CreateAsync(new Entity("team", team)
        {
            ["name"] = $"crg-{prefix} team {run}", ["teamtype"] = new OptionSetValue(0), ["administratorid"] = new EntityReference(User, lead),
            ["businessunitid"] = new EntityReference("businessunit", businessUnit),
        });
        await kit.Admin.ExecuteAsync(new AssociateRequest
        {
            Target = new EntityReference("team", team), Relationship = new Relationship("teammembership_association"), RelatedEntities = [new EntityReference(User, lead)],
        });
        var teamQueue = (Guid)(await TestSql.ScalarAsync(kit.ConnectionString, "SELECT queueid FROM data.team WHERE teamid = @id", ("@id", team)))!;
        kit.Name(teamQueue, "team queue");
        await kit.Admin.UpdateAsync(new Entity(Queue, teamQueue) { ["emailaddress"] = Address("team") });
        var receivers = new Receivers(await MailboxOfAsync(kit, User, user), await MailboxOfAsync(kit, Queue, queue), await MailboxOfAsync(kit, Queue, teamQueue),
            Address("user"), Address("queue"), Address("team"));
        kit.Name(receivers.UserMailbox, "user mailbox");
        kit.Name(receivers.QueueMailbox, "queue mailbox");
        kit.Name(receivers.TeamQueueMailbox, "team queue mailbox");
        kit.Cache.Invalidate();
        return receivers;
    }

    /// <summary>
    /// Review Focus 4: <see cref="IncomingEmailImporter.ImportAsync"/> as the sync job calls it, each case with its own Message-ID (only the
    /// duplicate case imports one twice) and the organization's defaults set before it: the outcome, then the email the import wrote
    /// (state, status, direction, text lengths, message ids, conversation index, sender, recipients, the ambiguity flag, the correlation
    /// method, where <c>senton</c> came from, owner, regarding, parent and <c>emailsender</c>), its party rows, attachments, notes and
    /// queue items (<c>imports.txt</c>).
    /// </summary>
    [Fact]
    public async Task Imports_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Run();
        // 600 the Basic User of the user mailbox, 601 the queue's owner, 602 the queue, 603 the team's administrator, 604 the team;
        // 605 a contact the user reads (the usual sender), 606 a contact the user cannot read, 607 and 608 two contacts with one address,
        // 609 a contact and 610 an account with one address, 611 an account the user may append to, 612 one it may not; 613 a parent email
        // of the user regarding 611, 614 a parent email of the administrator regarding 612, 615 a parent email of the user regarding 612.
        Guid[] receiverIds = [Fixed(600), Fixed(601), Fixed(602), Fixed(603), Fixed(604)];
        var (sender, unreadable, twinA, twinB, sharedContact, sharedAccount, appendable, foreign, parentOwn, parentForeign, parentMixed) =
            (Fixed(605), Fixed(606), Fixed(607), Fixed(608), Fixed(609), Fixed(610), Fixed(611), Fixed(612), Fixed(613), Fixed(614), Fixed(615));
        var fixtures = new List<(string Table, Guid Id)>
        {
            (Email, parentOwn), (Email, parentForeign), (Email, parentMixed), ("contact", sender), ("contact", unreadable), ("contact", twinA),
            ("contact", twinB), ("contact", sharedContact), ("account", sharedAccount), ("account", appendable), ("account", foreign),
            (Queue, receiverIds[2]), ("team", receiverIds[4]), (User, receiverIds[0]), (User, receiverIds[1]), (User, receiverIds[3]),
        };
        fixtures.Select(f => f.Id).Should().OnlyHaveUniqueItems();
        await ForgetAsync(kit, fixtures);
        var org = await SaveOrgAsync(kit);
        var imported = new List<Guid>();
        var file = new StringBuilder();
        try
        {
            await SetOrgAsync(kit);
            string[] labels = ["user", "queue owner", "queue", "team lead", "team"];
            for (var i = 0; i < receiverIds.Length; i++) kit.Name(receiverIds[i], labels[i]);
            var receivers = await ReceiversAsync(kit, run, "import", receiverIds,
                ("prvReadContact", DepthMask.Basic), ("prvReadAccount", DepthMask.Basic), ("prvAppendToAccount", DepthMask.Basic));
            var user = receiverIds[0];
            string Address(string label) => $"crg.import.{label}.{run}@example.com";
            foreach (var (id, label) in new[]
                     {
                         (sender, "sender contact"), (unreadable, "unreadable contact"), (twinA, "twin contact a"), (twinB, "twin contact b"),
                         (sharedContact, "shared contact"), (sharedAccount, "shared account"), (appendable, "appendable account"), (foreign, "foreign account"),
                         (parentOwn, "parent own"), (parentForeign, "parent foreign"), (parentMixed, "parent mixed"),
                     })
                kit.Name(id, label);
            await kit.Admin.CreateAsync(NewContact(sender, "crg-import sender", Address("sender"), user));
            await kit.Admin.CreateAsync(NewContact(unreadable, "crg-import unreadable", Address("unreadable")));
            await kit.Admin.CreateAsync(NewContact(twinA, "crg-import twin a", Address("twin"), user));
            await kit.Admin.CreateAsync(NewContact(twinB, "crg-import twin b", Address("twin"), user));
            await kit.Admin.CreateAsync(NewContact(sharedContact, "crg-import shared", Address("shared"), user));
            await kit.Admin.CreateAsync(NewAccount(sharedAccount, $"crg-import shared {run}", Address("shared"), user));
            await kit.Admin.CreateAsync(NewAccount(appendable, $"crg-import appendable {run}", null, user));
            await kit.Admin.CreateAsync(NewAccount(foreign, $"crg-import foreign {run}", null));
            foreach (var (id, owner, regarding, label) in new[]
                     {
                         (parentOwn, user, appendable, "parent-own"), (parentForeign, kit.Caller.UserId, foreign, "parent-foreign"),
                         (parentMixed, user, foreign, "parent-mixed"),
                     })
            {
                await kit.Admin.CreateAsync(new Entity(Email, id)
                {
                    ["subject"] = $"crg-import {label} {run}", ["ownerid"] = new EntityReference(User, owner),
                    ["regardingobjectid"] = new EntityReference("account", regarding),
                });
                await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
                (await MailMessageKeys.RegisterOutgoingAsync(new DataSession(conn, null), id, $"<{label}.{run}@example.com>", default)).Should().BeTrue();
            }

            var subjectMax = MaxLength(kit, Email, "subject");
            var descriptionMax = MaxLength(kit, Email, "description");
            var messageIdMax = MaxLength(kit, Email, "messageid");
            static string Shown(int max) => max == int.MaxValue ? "none" : max.ToString(CultureInfo.InvariantCulture);
            file.Append("columns: subject MaxLength=").Append(Shown(subjectMax))
                .Append(", description MaxLength=").Append(Shown(descriptionMax))
                .Append(", messageid MaxLength=").Append(Shown(messageIdMax)).Append('\n');
            // A column too long to pass in a test (the description's 1073741823) gets a long value of a fixed length instead, which the
            // importer stores whole.
            static int Past(int max) => max > 100000 ? 20000 : max + 10;
            string Id(string label) => $"crg-{label}.{run}@example.com";
            var stranger = Address("stranger");
            var cases = new List<(string Name, Guid Mailbox, Func<MimeMessage> Message, int? Filter, int MaxUpload, bool Twice)>
            {
                ("a user mailbox", receivers.UserMailbox, () => Incoming(run, "user", Address("sender"), [receivers.UserAddress], Id("user")), MailSchema.FilterAll, 5242880, false),
                ("a queue mailbox", receivers.QueueMailbox, () => Incoming(run, "queue", stranger, [receivers.QueueAddress], Id("queue")), MailSchema.FilterAll, 5242880, false),
                ("a team-owned queue mailbox", receivers.TeamQueueMailbox, () => Incoming(run, "team", stranger, [receivers.TeamAddress], Id("team")),
                    MailSchema.FilterAll, 5242880, false),
                ("a reply by In-Reply-To, the parent regarding an account", receivers.UserMailbox, () =>
                {
                    var m = Incoming(run, "reply", Address("sender"), [receivers.UserAddress], Id("reply"));
                    m.InReplyTo = $"parent-own.{run}@example.com";
                    return m;
                }, MailSchema.FilterAll, 5242880, false),
                ("a reply whose regarding record the user cannot append to", receivers.UserMailbox, () =>
                {
                    var m = Incoming(run, "reply-mixed", Address("sender"), [receivers.UserAddress], Id("reply-mixed"));
                    m.InReplyTo = $"parent-mixed.{run}@example.com";
                    return m;
                }, MailSchema.FilterAll, 5242880, false),
                ("a reply whose regarding record and parent the user cannot append to", receivers.UserMailbox, () =>
                {
                    var m = Incoming(run, "reply-foreign", Address("sender"), [receivers.UserAddress], Id("reply-foreign"));
                    m.InReplyTo = $"parent-foreign.{run}@example.com";
                    return m;
                }, MailSchema.FilterAll, 5242880, false),
                ("a sender the user cannot read", receivers.UserMailbox, () => Incoming(run, "unreadable", Address("unreadable"), [receivers.UserAddress], Id("unreadable")),
                    MailSchema.FilterAll, 5242880, false),
                ("an ambiguous sender", receivers.UserMailbox, () => Incoming(run, "ambiguous", Address("twin"), [receivers.UserAddress], Id("ambiguous")),
                    MailSchema.FilterAll, 5242880, false),
                ("a recipient matching a contact and an account", receivers.UserMailbox,
                    () => Incoming(run, "shared", Address("sender"), [receivers.UserAddress, Address("shared")], Id("shared")), MailSchema.FilterAll, 5242880, false),
                ("the same address twice", receivers.UserMailbox,
                    () => Incoming(run, "twice-address", Address("sender"), [receivers.UserAddress, receivers.UserAddress.ToUpperInvariant(), stranger, stranger], Id("twice-address")),
                    MailSchema.FilterAll, 5242880, false),
                ("no From", receivers.UserMailbox, () => Incoming(run, "no-from", null, [receivers.UserAddress], Id("no-from")), MailSchema.FilterAll, 5242880, false),
                ("no Date", receivers.UserMailbox, () =>
                {
                    var m = Incoming(run, "no-date", Address("sender"), [receivers.UserAddress], Id("no-date"));
                    m.Headers.Remove(HeaderId.Date);
                    return m;
                }, MailSchema.FilterAll, 5242880, false),
                ("a subject and Message-ID longer than their columns, a long body", receivers.UserMailbox, () =>
                {
                    var m = Incoming(run, "long", Address("sender"), [receivers.UserAddress], new string('l', Past(messageIdMax)) + "." + Id("long"),
                        "<p>" + new string('b', Past(descriptionMax)) + "</p>");
                    m.Subject += " " + new string('s', Past(subjectMax));
                    return m;
                }, MailSchema.FilterAll, 5242880, false),
                ("attachments: one stored, one blocked, one oversized", receivers.UserMailbox,
                    () => WithAttachments(Incoming(run, "attachments", Address("sender"), [receivers.UserAddress], Id("attachments")),
                        ("fine.txt", "fine"u8.ToArray()), ("run.exe", [1, 2, 3]), ("big.bin", new byte[101])), MailSchema.FilterAll, 100, false),
                ("the same message twice", receivers.UserMailbox, () => Incoming(run, "twice", Address("sender"), [receivers.UserAddress], Id("twice")),
                    MailSchema.FilterAll, 5242880, true),
                ("a filtered message (contacts and accounts only, a stranger)", receivers.UserMailbox,
                    () => Incoming(run, "filtered", stranger, [receivers.UserAddress], Id("filtered")), MailSchema.FilterContactsAccounts, 5242880, false),
            };
            foreach (var (name, mailbox, message, filter, maxUpload, twice) in cases)
            {
                await SetOrgAsync(kit, maxUpload: maxUpload);
                var m = message();
                file.Append("import ").Append(name).Append(": ").Append(await ImportAsync(kit, mailbox, m, filter));
                if (twice) file.Append(", again: ").Append(await ImportAsync(kit, mailbox, message(), filter));
                file.Append('\n');
                if (await EmailOfAsync(kit, m.MessageId!) is not { } id)
                {
                    file.Append("--- no email ---\n");
                    continue;
                }
                imported.Add(id);
                kit.Name(id, "email " + name);
                file.Append(await ImportedAsync(kit, id));
            }

            CoreDump.AssertGolden("imports.txt", Text(kit, run, file.ToString()), Golden);
        }
        finally
        {
            await RestoreOrgAsync(kit, org);
            await ForgetAsync(kit, [.. imported.Select(id => (Email, id)), .. fixtures]);
        }
    }

    // ---- correlation and parties --------------------------------------------------------------------------------------------

    /// <summary>A party list, SDK or model, as values: <c>{list} mask={n} partyid={table}:{id}|null addressused={a}</c> per party.</summary>
    private static string PartyLines(string list, object collection)
    {
        IEnumerable<IReadOnlyDictionary<string, object?>> parties = collection switch
        {
            EntityCollection e => e.Entities.Select(p => (IReadOnlyDictionary<string, object?>)p.Attributes.ToDictionary(a => a.Key, a => (object?)a.Value)),
            RecordCollection r => r.Records.Select(p => (IReadOnlyDictionary<string, object?>)p.Attributes),
            _ => throw new InvalidOperationException("Not a party list: " + collection.GetType().Name),
        };
        var text = new StringBuilder();
        foreach (var party in parties)
        {
            var mask = party.GetValueOrDefault(ActivitySchema.ParticipationTypeMask) switch
            {
                OptionSetValue o => o.Value.ToString(CultureInfo.InvariantCulture),
                ChoiceValue c => c.Value.ToString(CultureInfo.InvariantCulture),
                var other => "?" + other?.GetType().Name,
            };
            text.Append("  ").Append(list).Append(" mask=").Append(mask).Append(" partyid=").Append(Ref(party.GetValueOrDefault(ActivitySchema.PartyId)))
                .Append(" addressused=").Append(party.GetValueOrDefault(ActivitySchema.AddressUsed) as string ?? "null").Append('\n');
        }
        return text.ToString();
    }

    /// <summary>
    /// Review Focus 4: <see cref="EmailCorrelator.CorrelateAsync"/> for each step and its misses, and <see cref="IncomingParties.ResolveAsync"/>
    /// and <see cref="IncomingParties.Build"/> for the kinds of addresses of <c>imports.txt</c>, written as values (method, ids, tables),
    /// never as CLR types (<c>correlation.txt</c>).
    /// </summary>
    [Fact]
    public async Task Correlation_and_parties_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Run();
        var businessUnit = await RootBusinessUnitAsync(fx);
        // 700 the regarding account; 701 parent by In-Reply-To, 702 by References, 703 by token, 704 by conversation index, 705 without
        // regarding, 706 regarding an unknown object type code; 710 a contact, 711 and 712 two contacts with one address, 713 a contact and
        // 714 an account with one address, 715 a user, 716 a queue.
        var account = Fixed(700);
        var (byReply, byReferences, byToken, byIndex, noRegarding, unknownType) = (Fixed(701), Fixed(702), Fixed(703), Fixed(704), Fixed(705), Fixed(706));
        var (single, twinA, twinB, sharedContact, sharedAccount, user, queue) = (Fixed(710), Fixed(711), Fixed(712), Fixed(713), Fixed(714), Fixed(715), Fixed(716));
        var fixtures = new List<(string Table, Guid Id)>
        {
            (Email, byReply), (Email, byReferences), (Email, byToken), (Email, byIndex), (Email, noRegarding), (Email, unknownType), ("account", account),
            ("contact", single), ("contact", twinA), ("contact", twinB), ("contact", sharedContact), ("account", sharedAccount), (Queue, queue), (User, user),
        };
        fixtures.Select(f => f.Id).Should().OnlyHaveUniqueItems();
        await ForgetAsync(kit, fixtures);
        var org = await SaveOrgAsync(kit);
        var file = new StringBuilder();
        try
        {
            foreach (var (id, label) in new[]
                     {
                         (account, "account"), (byReply, "parent in-reply-to"), (byReferences, "parent references"), (byToken, "parent token"),
                         (byIndex, "parent index"), (noRegarding, "parent without regarding"), (unknownType, "parent unknown type"), (single, "contact"),
                         (twinA, "twin contact a"), (twinB, "twin contact b"), (sharedContact, "shared contact"), (sharedAccount, "shared account"),
                         (user, "user"), (queue, "queue"),
                     })
                kit.Name(id, label);
            await SetOrgAsync(kit);
            await kit.Admin.CreateAsync(NewAccount(account, $"crg-correlation {run}", null));
            // The conversation index of 704 (a header of 22 bytes) and of a message answering it (one block of 5 more).
            var header = Fixed(704).ToByteArray().Concat(new byte[] { 7, 0, 4, 7, 0, 4 }).ToArray();
            var parentIndex = Convert.ToBase64String(header);
            var childIndex = Convert.ToBase64String([.. header, 1, 2, 3, 4, 5]);
            foreach (var (id, label, regarding) in new[]
                     {
                         (byReply, "reply", (Guid?)account), (byReferences, "references", account), (byToken, "token", account), (byIndex, "index", account),
                         (noRegarding, "no-regarding", null), (unknownType, "unknown-type", null),
                     })
            {
                var email = new Entity(Email, id) { ["subject"] = $"crg-correlation {label} {run}" };
                if (regarding is { } r) email["regardingobjectid"] = new EntityReference("account", r);
                await kit.Admin.CreateAsync(email);
                await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
                await MailMessageKeys.RegisterOutgoingAsync(new DataSession(conn, null), id, $"<crg-{label}.{run}@example.com>", default);
            }
            await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.email SET trackingtoken = 'CRM:7030004' WHERE activityid = @id", ("@id", byToken));
            await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.email SET conversationindex = @v WHERE activityid = @id", ("@v", parentIndex), ("@id", byIndex));
            await TestSql.ExecAsync(kit.ConnectionString,
                "UPDATE data.email SET regardingobjectid = @r, regardingobjectidtype = 2147000000 WHERE activityid = @id", ("@r", CoreScenarioKit.UnknownId), ("@id", unknownType));

            MimeMessage Message(string subject, string? inReplyTo = null, params string[] references)
            {
                var m = new MimeMessage { Subject = subject };
                if (inReplyTo is not null) m.InReplyTo = inReplyTo;
                foreach (var reference in references) m.References.Add(reference);
                return m;
            }
            string Id(string label) => $"crg-{label}.{run}@example.com";
            var correlations = new (string Name, Func<Task> Org, MimeMessage Message, string? Index)[]
            {
                ("In-Reply-To", () => SetOrgAsync(kit), Message("Re: hello", Id("reply")), null),
                ("References (the last known one)", () => SetOrgAsync(kit), Message("Re: hello", null, Id("references"), Id("nothing-1")), null),
                ("a tracking token in the subject", () => SetOrgAsync(kit, tracking: true), Message("Re: hello CRM:7030004"), null),
                ("a conversation index", () => SetOrgAsync(kit), Message("Re: hello"), childIndex),
                ("correlation off (In-Reply-To of a known email)", () => SetOrgAsync(kit, correlation: false), Message("Re: hello", Id("reply")), null),
                ("no hit", () => SetOrgAsync(kit), Message("Re: hello", Id("nothing-2")), null),
                ("a parent without regarding", () => SetOrgAsync(kit), Message("Re: hello", Id("no-regarding")), null),
                ("a parent regarding an unknown object type code", () => SetOrgAsync(kit), Message("Re: hello", Id("unknown-type")), null),
            };
            foreach (var (name, setOrg, message, index) in correlations)
            {
                await setOrg();
                await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
                try
                {
                    var c = await EmailCorrelator.CorrelateAsync(new DataSession(conn, null), kit.Store, message, index, default);
                    file.Append("correlate ").Append(name).Append(": method=").Append(c.Method.ToString(CultureInfo.InvariantCulture))
                        .Append(" parent=").Append(c.ParentEmailId?.ToString("D") ?? "null").Append(" regarding=").Append(Ref(c.Regarding)).Append('\n');
                }
                catch (Exception ex)
                {
                    file.Append("correlate ").Append(name).Append(": ").Append(ex.GetType().Name).Append('|').Append(OneLine(ex.Message)).Append('\n');
                }
            }
            await SetOrgAsync(kit);

            // The addresses: one contact, two contacts, a contact and an account, a user, a queue, none, the same twice, too long.
            string Address(string label) => $"crg.correlation.{label}.{run}@example.com";
            await kit.Admin.CreateAsync(NewContact(single, "crg-correlation single", Address("single")));
            await kit.Admin.CreateAsync(NewContact(twinA, "crg-correlation twin a", Address("twin")));
            await kit.Admin.CreateAsync(NewContact(twinB, "crg-correlation twin b", Address("twin")));
            await kit.Admin.CreateAsync(NewContact(sharedContact, "crg-correlation shared", Address("shared")));
            await kit.Admin.CreateAsync(NewAccount(sharedAccount, $"crg-correlation shared {run}", Address("shared")));
            await kit.Admin.CreateAsync(NewUser(user, $"crg-correlation user {run}", Address("user"), businessUnit));
            await kit.Admin.CreateAsync(NewQueue(queue, $"crg-correlation queue {run}", Address("queue")));
            var tooLong = new string('x', ActivitySchema.AddressUsedMaxLength) + "@example.com";
            string[] addresses =
            [
                Address("single"), Address("twin"), Address("shared"), Address("user"), Address("queue"), Address("none"),
                " " + Address("single").ToUpperInvariant() + " ", tooLong,
            ];
            IReadOnlyDictionary<string, AddressMatch> matches;
            await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
                matches = await IncomingParties.ResolveAsync(new DataSession(conn, null), kit.Store, addresses, default);
            static string Shown(string address) => address.Length > 100 ? $"(an address of {address.Length} characters)" : CoreDump.Quote(address);
            file.Append("resolve: ").Append(matches.Count.ToString(CultureInfo.InvariantCulture)).Append(" key(s)\n");
            foreach (var address in addresses)
                file.Append("  ").Append(Shown(address)).Append(" -> ")
                    .Append(matches.TryGetValue(address.Trim(), out var match)
                        ? Shown(match.Address) + " [" + string.Join(", ", match.Records.Select(r => Ref(r))) + "]"
                        : "(no key)")
                    .Append('\n');
            AddressMatch Match(string address) => matches.TryGetValue(address.Trim(), out var m) ? m : new AddressMatch(address, []);
            foreach (var (name, from, to, cc, bcc) in new (string, string, string[], string[], string[])[]
                     {
                         ("an ambiguous sender", Address("twin"), [Address("single"), Address("shared"), Address("none"), " " + Address("single").ToUpperInvariant() + " "],
                             [Address("user")], [Address("queue")]),
                         ("one sender, the same address twice", Address("single"), [Address("none"), Address("none").ToUpperInvariant(), Address("user")],
                             [Address("user")], []),
                         ("an unknown sender, no recipient", Address("none"), [], [], []),
                     })
            {
                var built = IncomingParties.Build(Match(from), [.. to.Select(Match)], [.. cc.Select(Match)], [.. bcc.Select(Match)]);
                file.Append("build ").Append(name).Append(": sender=").Append(Ref(built.Sender)).Append(" ambiguous=").Append(built.SenderAmbiguous ? "true" : "false").Append('\n')
                    .Append(PartyLines("from", built.From)).Append(PartyLines("to", built.To)).Append(PartyLines("cc", built.Cc)).Append(PartyLines("bcc", built.Bcc));
            }

            CoreDump.AssertGolden("correlation.txt", Text(kit, run, file.ToString()), Golden);
        }
        finally
        {
            await RestoreOrgAsync(kit, org);
            await ForgetAsync(kit, fixtures);
        }
    }

    // ---- the steps ----------------------------------------------------------------------------------------------------------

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

    /// <summary>
    /// Review Focus 5 (Step 1): the catalog rows of the messages and tables, then synchronous pre-operation (20) and post-operation (40)
    /// steps with the context dump plug-in of <c>PluginContextGoldenTests</c> on SendEmail (<c>email</c>), on GetTrackingTokenEmail (its
    /// registration refusal), and on what an import into a queue mailbox runs (the Create of <c>email</c>, with a post image of
    /// <c>correlationmethod</c>, <c>senton</c> and <c>emailsender</c>; of <c>activitymimeattachment</c> and <c>annotation</c>; AddToQueue;
    /// the nested <c>queueitem</c> Create): per call the dumps' primary table, <c>InputParameters</c>, <c>SharedVariables</c> and, at 40,
    /// <c>PostEntityImages</c>; and the webhook baseline: synchronous pre-operation webhook steps on the Create of <c>email</c> and on
    /// AddToQueue, with per call each delivery's request name, <c>MessageName</c>, <c>PrimaryEntityName</c>, stage and depth
    /// (<c>steps.txt</c>). The import comes from a contact the queue's owner owns and reads, so <c>emailsender</c> is set.
    /// </summary>
    [Fact]
    public async Task Mail_message_steps_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Run();
        var businessUnit = await RootBusinessUnitAsync(fx);
        // 800 the queue's owner (the delivery user), 801 the queue, 802 the draft SendEmail sends, 803 its recipient (a contact),
        // 804 the import's sender (a contact the queue's owner owns, so the import resolves it), 805 the webhook service endpoint.
        var (owner, queue, draft, recipient, sender, endpoint) = (Fixed(800), Fixed(801), Fixed(802), Fixed(803), Fixed(804), Fixed(805));
        var fixtures = new List<(string Table, Guid Id)>
            { (Email, draft), ("contact", recipient), ("contact", sender), (Queue, queue), (User, owner) };
        fixtures.Select(f => f.Id).Should().OnlyHaveUniqueItems();
        await ForgetEndpointAsync(kit, endpoint);
        await ForgetAsync(kit, fixtures);
        var org = await SaveOrgAsync(kit);
        var imported = new List<Guid>();
        var registered = new List<Guid>();
        var pipelineOptions = kit.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<PipelineOptions>>().Value;
        var allowAnyPort = pipelineOptions.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        var file = new StringBuilder();
        try
        {
            kit.Name(owner, "queue owner");
            kit.Name(queue, "queue");
            kit.Name(draft, "draft");
            kit.Name(recipient, "recipient");
            kit.Name(sender, "sender contact");
            kit.Name(endpoint, "endpoint");
            await SetOrgAsync(kit);
            await kit.EnsurePipeAsync();
            await BasicUserAsync(kit, owner, $"crg-steps owner {run}", null, businessUnit, ("prvCreatepb_Pipe2Log", DepthMask.Basic),
                ("prvReadContact", DepthMask.Basic));
            await kit.Admin.CreateAsync(NewQueue(queue, $"crg-steps queue {run}", $"crg.steps.queue.{run}@example.com"));
            await kit.Admin.UpdateAsync(new Entity(Queue, queue) { ["ownerid"] = new EntityReference(User, owner) });
            var mailbox = await MailboxOfAsync(kit, Queue, queue);
            kit.Name(mailbox, "queue mailbox");
            await kit.Admin.CreateAsync(NewContact(recipient, "crg-steps", $"crg.steps.recipient.{run}@example.com"));
            await DraftAsync(kit, draft, $"crg-steps draft {run}", [Party("contact", recipient)]);
            await kit.Admin.CreateAsync(NewContact(sender, "crg-steps sender", $"crg.steps.sender.{run}@example.com", owner));

            // Step 1: the catalog rows each registration needs.
            var registrations = new (string Message, string? Table)[]
            {
                (SendEmail, Email), (GetToken, null), ("Create", Email), ("Create", MailSchema.Attachment), ("Create", ActivitySchema.Annotation),
                ("AddToQueue", null), ("Create", QueueSchema.QueueItem),
            };
            foreach (var (message, table) in registrations)
            {
                var messages = await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.sdkmessage WHERE sdkmessageid = @id",
                    ("@id", SdkMessageCatalog.MessageId(message)));
                var filters = table is null
                    ? await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.sdkmessagefilter WHERE sdkmessageid = @id",
                        ("@id", SdkMessageCatalog.MessageId(message)))
                    : await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.sdkmessagefilter WHERE sdkmessagefilterid = @id",
                        ("@id", SdkMessageCatalog.FilterId(message, table)));
                file.Append("catalog ").Append(message).Append(" on ").Append(table ?? "(no table)")
                    .Append(": sdkmessage rows=").Append(messages.ToString(CultureInfo.InvariantCulture))
                    .Append(", sdkmessagefilter rows=").Append(filters.ToString(CultureInfo.InvariantCulture))
                    .Append(", IsEventOn=").Append(table is null ? "-" : SdkMessageCatalog.IsEventOn(message, kit.Store.GetTable(table)!) ? "true" : "false")
                    .Append('\n');
            }

            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var type = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.ContextDumpPlugin");
            foreach (var (message, table) in registrations)
                foreach (var stage in new[] { 20, 40 })
                    try
                    {
                        var step = await PluginTestHelper.RegisterStepAsync(kit.Admin, type, message, table, stage, config: TestEntities.PipeLog2);
                        registered.Add(step);
                        if (message == "Create" && table == Email && stage == 40)
                            await PluginTestHelper.RegisterImageAsync(kit.Admin, step, 1, "post", "correlationmethod,senton,emailsender");
                        file.Append("step on ").Append(message).Append(" of ").Append(table ?? "(no table)").Append(" at ")
                            .Append(stage.ToString(CultureInfo.InvariantCulture)).Append(": registered\n");
                    }
                    catch (Exception ex)
                    {
                        file.Append(FaultLine("service", $"step on {message} of {table ?? "(no table)"} at {stage}", null, Unwrap(ex)));
                    }

            // The webhook baseline: synchronous pre-operation (20) webhook steps on the import's Create of email and on AddToQueue.
            pipelineOptions.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, endpoint)
            {
                ["name"] = $"crg-steps hook {run}", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "k3y",
            });
            foreach (var (message, table) in new (string, string?)[] { ("Create", Email), ("AddToQueue", null) })
                try
                {
                    registered.Add(await WebhookDeliveryTests.CreateWebhookStepAsync(kit.Admin, endpoint, message, table, 20));
                    file.Append("webhook step on ").Append(message).Append(" of ").Append(table ?? "(no table)").Append(" at 20: registered\n");
                }
                catch (Exception ex)
                {
                    file.Append(FaultLine("service", $"webhook step on {message} of {table ?? "(no table)"} at 20", null, Unwrap(ex)));
                }
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();

            void Hooks()
            {
                var requests = receiver.Requests.ToList();
                receiver.Requests.Clear();
                file.Append("webhooks: ").Append(requests.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                foreach (var request in requests)
                    file.Append("  ").Append(request.Headers.GetValueOrDefault("x-ms-dynamics-request-name") ?? "null")
                        .Append(": MessageName=").Append(request.Body.GetProperty("MessageName").GetString())
                        .Append(", PrimaryEntityName=").Append(request.Body.GetProperty("PrimaryEntityName").GetString())
                        .Append(", Stage=").Append(request.Body.GetProperty("Stage").GetInt32().ToString(CultureInfo.InvariantCulture))
                        .Append(", Depth=").Append(request.Body.GetProperty("Depth").GetInt32().ToString(CultureInfo.InvariantCulture)).Append('\n');
                receiver.Errors.Should().BeEmpty();
            }

            async Task DumpAsync()
            {
                var dumps = await DumpsAsync(kit);
                file.Append("dumps: ").Append(dumps.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                foreach (var (name, data) in dumps)
                {
                    file.Append("--- dump ").Append(name).Append(" ---\n").Append(Block(data, "PrimaryEntityName")).Append(Block(data, "InputParameters"))
                        .Append(Block(data, "SharedVariables"));
                    if (name.Split('|')[1] == "40") file.Append(Block(data, "PostEntityImages"));
                }
            }

            await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
            var (sent, sendFault) = await ViaServiceAsync(kit, new SendEmailRequest { EmailId = draft, IssueSend = false });
            file.Append(FaultLine("service", "SendEmail", sent, sendFault));
            await DumpAsync();
            Hooks();

            await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
            await SetOrgAsync(kit, tracking: true);
            var (token, tokenFault) = await ViaServiceAsync(kit, new GetTrackingTokenEmailRequest { Subject = $"crg-steps {run}" });
            file.Append(FaultLine("service", "GetTrackingTokenEmail", token, tokenFault));
            await DumpAsync();
            Hooks();
            await SetOrgAsync(kit);

            await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
            var m = WithAttachments(Incoming(run, "steps", $"crg.steps.sender.{run}@example.com", [$"crg.steps.queue.{run}@example.com"], $"crg-steps.{run}@example.com"),
                ("fine.txt", "fine"u8.ToArray()), ("run.exe", [1, 2, 3]));
            file.Append("import into the queue mailbox: ").Append(await ImportAsync(kit, mailbox, m)).Append('\n');
            if (await EmailOfAsync(kit, m.MessageId!) is { } email)
            {
                imported.Add(email);
                kit.Name(email, "imported email");
            }
            await DumpAsync();
            Hooks();

            CoreDump.AssertGolden("steps.txt", Text(kit, run, Tokens(file.ToString())), Golden);
        }
        finally
        {
            // The steps go first, so no later write of these tables runs them.
            foreach (var step in registered) await kit.Admin.DeleteAsync("sdkmessageprocessingstep", step);
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            await ForgetEndpointAsync(kit, endpoint);
            pipelineOptions.WebhookAllowAnyPort = allowAnyPort;
            await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
            await RestoreOrgAsync(kit, org);
            await ForgetAsync(kit, [.. imported.Select(id => (Email, id)), .. fixtures]);
        }
    }

    // ---- S.2e4c2, Task 2: incoming email on the model ----------------------------------------------------------------------

    /// <summary>
    /// Decision 2: <see cref="IncomingParties.Build"/> gives model party lists (<c>activityparty</c> records with <c>partyid</c>,
    /// <c>addressused</c> and <c>participationtypemask</c>, in that order; <c>partyid</c> present and null for an address alone) and
    /// <see cref="EmailCorrelator.CorrelateAsync"/> a model regarding reference (<c>correlation.txt</c> keeps the values).
    /// </summary>
    [Fact]
    public async Task Incoming_parties_and_correlation_are_on_the_model()
    {
        const string A = "crg-model-party@example.com";
        var contact = new RecordReference { LogicalName = "contact", Id = Guid.NewGuid() };

        var one = IncomingParties.Build(new AddressMatch(A, [contact]), [], [], []);
        one.From.Should().BeOfType<RecordCollection>();
        one.From.EntityName.Should().Be(ActivitySchema.Party);
        var party = one.From.Records.Should().ContainSingle().Subject;
        party.LogicalName.Should().Be(ActivitySchema.Party);
        party.Attributes.Keys.Should().Equal(ActivitySchema.PartyId, ActivitySchema.AddressUsed, ActivitySchema.ParticipationTypeMask);
        party[ActivitySchema.PartyId].Should().BeSameAs(contact);
        party[ActivitySchema.AddressUsed].Should().Be(A);
        party[ActivitySchema.ParticipationTypeMask].Should().Be(new ChoiceValue((int)ParticipationType.Sender));
        one.Sender.Should().BeSameAs(contact);
        one.SenderAmbiguous.Should().BeFalse();
        foreach (var list in new[] { one.To, one.Cc, one.Bcc })
        {
            list.EntityName.Should().Be(ActivitySchema.Party);
            list.Records.Should().BeEmpty();
        }

        var two = IncomingParties.Build(new AddressMatch(A, [contact, new RecordReference { LogicalName = "contact", Id = Guid.NewGuid() }]), [], [], []);
        two.Sender.Should().BeNull();
        two.SenderAmbiguous.Should().BeTrue();
        var unresolved = two.From.Records.Should().ContainSingle().Subject;
        unresolved.Attributes.Keys.Should().Equal(ActivitySchema.PartyId, ActivitySchema.AddressUsed, ActivitySchema.ParticipationTypeMask);
        unresolved.Contains(ActivitySchema.PartyId).Should().BeTrue();
        unresolved[ActivitySchema.PartyId].Should().BeNull();

        // A correlation hit (In-Reply-To of an email regarding an account) names the regarding record as a model reference.
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Run();
        var (account, parent) = (Fixed(930), Fixed(931));
        var fixtures = new List<(string Table, Guid Id)> { (Email, parent), ("account", account) };
        await ForgetAsync(kit, fixtures);
        var org = await SaveOrgAsync(kit);
        try
        {
            await SetOrgAsync(kit);
            await kit.Admin.CreateAsync(NewAccount(account, $"crg-model {run}", null));
            await kit.Admin.CreateAsync(new Entity(Email, parent)
            {
                ["subject"] = $"crg-model parent {run}", ["regardingobjectid"] = new EntityReference("account", account),
            });
            await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
            var s = new DataSession(conn, null);
            (await MailMessageKeys.RegisterOutgoingAsync(s, parent, $"<crg-model.{run}@example.com>", default)).Should().BeTrue();
            var reply = Incoming(run, "model", "crg-model-sender@example.com", ["crg-model-to@example.com"], $"crg-model-reply.{run}@example.com");
            reply.InReplyTo = $"crg-model.{run}@example.com";

            var correlation = await EmailCorrelator.CorrelateAsync(s, kit.Store, reply, null, default);

            correlation.Method.Should().Be(MailSchema.CorrelationInReplyTo);
            correlation.ParentEmailId.Should().Be(parent);
            correlation.Regarding.Should().BeOfType<RecordReference>()
                .Which.Should().Match<RecordReference>(r => r.LogicalName == "account" && r.Id == account);
        }
        finally
        {
            await RestoreOrgAsync(kit, org);
            await ForgetAsync(kit, fixtures);
        }
    }

    /// <summary>
    /// Review Focus 5, Decision 2: the import builds model requests. <c>CoreResponses.TypedRequest("AddToQueue")</c> is the typed SDK
    /// request steps saw before; at the core (<c>CoreOperations.MessageRequest</c>) an import into a queue mailbox is a Create of
    /// <c>email</c> whose Target is a model record (<c>ownerid</c> a model reference, <c>to</c> a model list) and an AddToQueue whose
    /// Target is a model reference and <c>DestinationQueueId</c> a <see cref="Guid"/> (<c>steps.txt</c> pins what steps see of it).
    /// </summary>
    [Fact]
    public async Task Import_requests_cross_as_today()
    {
        CoreResponses.TypedRequest("AddToQueue").Should().BeOfType<AddToQueueRequest>()
            .Which.RequestName.Should().Be("AddToQueue");

        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Run();
        var businessUnit = await RootBusinessUnitAsync(fx);
        // 910 the queue's owner (the delivery user), 911 the queue, 912 the import's sender (a contact the owner owns).
        var (owner, queue, sender) = (Fixed(910), Fixed(911), Fixed(912));
        var fixtures = new List<(string Table, Guid Id)> { ("contact", sender), (Queue, queue), (User, owner) };
        await ForgetAsync(kit, fixtures);
        var org = await SaveOrgAsync(kit);
        var imported = new List<Guid>();
        var seen = new List<ModelRequest>();
        try
        {
            await SetOrgAsync(kit);
            await BasicUserAsync(kit, owner, $"crg-cross owner {run}", null, businessUnit, ("prvReadContact", DepthMask.Basic));
            await kit.Admin.CreateAsync(NewQueue(queue, $"crg-cross queue {run}", $"crg.cross.queue.{run}@example.com"));
            await kit.Admin.UpdateAsync(new Entity(Queue, queue) { ["ownerid"] = new EntityReference(User, owner) });
            var mailbox = await MailboxOfAsync(kit, Queue, queue);
            await kit.Admin.CreateAsync(NewContact(sender, "crg-cross sender", $"crg.cross.sender.{run}@example.com", owner));
            var m = Incoming(run, "cross", $"crg.cross.sender.{run}@example.com", [$"crg.cross.queue.{run}@example.com"], $"crg-cross.{run}@example.com");

            string outcome;
            CoreOperations.MessageRequest.Value = seen.Add;
            try
            {
                outcome = await ImportAsync(kit, mailbox, m);
            }
            finally
            {
                CoreOperations.MessageRequest.Value = null;
            }
            outcome.Should().Be(nameof(ImportOutcome.Created));
            var email = (await EmailOfAsync(kit, m.MessageId!))!.Value;
            imported.Add(email);

            var create = seen.Should().ContainSingle(r => r.Name == "Create" && r.Parameters["Target"] is ModelRecord
                && ((ModelRecord)r.Parameters["Target"]!).LogicalName == Email).Subject;
            var target = (ModelRecord)create.Parameters["Target"]!;
            target.Id.Should().Be(email);
            target["ownerid"].Should().BeOfType<RecordReference>().Which.Should().Match<RecordReference>(r => r.LogicalName == User && r.Id == owner);
            target["to"].Should().BeOfType<RecordCollection>();
            target["from"].Should().BeOfType<RecordCollection>();
            target["statecode"].Should().Be(new ChoiceValue(1));
            var add = seen.Should().ContainSingle(r => r.Name == QueueSchema.AddToQueue).Subject;
            add.Parameters.Keys.Should().Equal("Target", "DestinationQueueId");
            add.Parameters["Target"].Should().BeOfType<RecordReference>().Which.Should().Match<RecordReference>(r => r.LogicalName == Email && r.Id == email);
            add.Parameters["DestinationQueueId"].Should().BeOfType<Guid>().Which.Should().Be(queue);
        }
        finally
        {
            CoreOperations.MessageRequest.Value = null;
            await RestoreOrgAsync(kit, org);
            await ForgetAsync(kit, [.. imported.Select(id => (Email, id)), .. fixtures]);
        }
    }

    /// <summary>
    /// Decision 2: server values given as model values (<see cref="ChoiceValue"/>, <see cref="RecordReference"/>) on a Create through
    /// <see cref="PipelineExecutor.ExecuteModelAsync"/> store what the SDK values store on a Create through
    /// <see cref="PipelineExecutor.ExecuteAsync(OrganizationRequest, InvocationContext, CancellationToken)"/> (the assertions of
    /// <c>MailboxDeliveryContextTests.ServerSetValues_WrittenOnCreate_NotInTarget_InPostImage</c>), and neither reaches the Target.
    /// </summary>
    [Fact]
    public async Task Server_values_take_model_values()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Run();
        var (viaSdk, viaModel) = (Fixed(900), Fixed(901));
        var fixtures = new List<(string Table, Guid Id)> { (Email, viaSdk), (Email, viaModel) };
        await ForgetAsync(kit, fixtures);
        var caller = kit.Caller;
        var sentOn = new DateTime(2026, 11, 20, 8, 30, 0, DateTimeKind.Utc);
        string[] serverColumns = ["senton", "correlationmethod", "emailsender"];
        var seen = new List<ModelRequest>();
        try
        {
            using (var scope = kit.Services.CreateScope())
            {
                var pipeline = scope.ServiceProvider.GetRequiredService<PipelineExecutor>();
                var sdkTarget = new Entity(Email, viaSdk) { ["subject"] = $"crg-values sdk {run}" };
                await pipeline.ExecuteAsync(new CreateRequest { Target = sdkTarget },
                    new InvocationContext(caller, caller.UserId, 1, null, null, Guid.NewGuid())
                    {
                        ServerSetValues = new Dictionary<string, object?>
                        {
                            ["senton"] = sentOn, ["correlationmethod"] = new OptionSetValue(MailSchema.CorrelationInReplyTo),
                            ["emailsender"] = new EntityReference(User, caller.UserId),
                        },
                    }, default);
                sdkTarget.Attributes.Keys.Should().NotContain(serverColumns);

                var modelTarget = new ModelRecord(Email, viaModel) { ["subject"] = $"crg-values model {run}" };
                CoreOperations.MessageRequest.Value = seen.Add;
                try
                {
                    await pipeline.ExecuteModelAsync(new ModelRequest { Name = "Create", Parameters = { ["Target"] = modelTarget } },
                        new InvocationContext(caller, caller.UserId, 1, null, null, Guid.NewGuid())
                        {
                            ServerSetValues = new Dictionary<string, object?>
                            {
                                ["senton"] = sentOn, ["correlationmethod"] = new ChoiceValue(MailSchema.CorrelationInReplyTo),
                                ["emailsender"] = new RecordReference { LogicalName = User, Id = caller.UserId },
                            },
                        }, default);
                }
                finally
                {
                    CoreOperations.MessageRequest.Value = null;
                }
                modelTarget.Attributes.Keys.Should().NotContain(serverColumns);
            }

            var core = seen.Should().ContainSingle(r => r.Name == "Create").Subject;
            ((ModelRecord)core.Parameters["Target"]!).Attributes.Keys.Should().NotContain(serverColumns);
            foreach (var id in new[] { viaSdk, viaModel })
            {
                var stored = await kit.Admin.RetrieveAsync(Email, id, new Microsoft.Xrm.Sdk.Query.ColumnSet("senton", "correlationmethod", "emailsender"));
                stored.GetAttributeValue<DateTime>("senton").Should().Be(sentOn);
                stored.GetAttributeValue<OptionSetValue>("correlationmethod").Value.Should().Be(MailSchema.CorrelationInReplyTo);
                stored.GetAttributeValue<EntityReference>("emailsender").Id.Should().Be(caller.UserId);
                stored.GetAttributeValue<EntityReference>("emailsender").LogicalName.Should().Be(User);
            }
            const string Columns = "SELECT senton, correlationmethod, emailsender FROM data.email WHERE activityid = @id";
            var sdkRow = (await TestSql.RowsAsync(kit.ConnectionString, Columns, ("@id", viaSdk))).Single();
            var modelRow = (await TestSql.RowsAsync(kit.ConnectionString, Columns, ("@id", viaModel))).Single();
            modelRow.Select(Cell).Should().Equal(sdkRow.Select(Cell));
        }
        finally
        {
            CoreOperations.MessageRequest.Value = null;
            await ForgetAsync(kit, fixtures);
        }
    }

    /// <summary>
    /// A metadata store that answers as <paramref name="inner"/>, except that the session read of <c>email</c>
    /// (<see cref="IMetadataStore.GetTable(DataSession, string)"/>) gives a copy whose <c>description</c> has the <c>MaxLength</c>
    /// <paramref name="descriptionMax"/>.
    /// </summary>
    private class LoweredMemoStore : System.Reflection.DispatchProxy
    {
        public IMetadataStore Inner { get; set; } = null!;

        public int DescriptionMax { get; set; }

        private static T Shallow<T>(T value) where T : class =>
            (T)typeof(object).GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(value, null)!;

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(Inner, args);
            if (targetMethod.Name != nameof(IMetadataStore.GetTable) || args is not [DataSession, Email] || result is not Xrmd.Model.Metadata.TableDefinition table)
                return result;
            var copy = Shallow(table);
            copy.Attributes = [.. table.Attributes!.Select(a =>
            {
                if (a is not Xrmd.Model.Metadata.MemoColumn { LogicalName: "description" } memo) return a;
                var lowered = Shallow(memo);
                lowered.MaxLength = DescriptionMax;
                return lowered;
            })];
            return copy;
        }

        public static IMetadataStore Over(IMetadataStore inner, int descriptionMax)
        {
            var store = System.Reflection.DispatchProxy.Create<IMetadataStore, LoweredMemoStore>();
            var proxy = (LoweredMemoStore)(object)store;
            proxy.Inner = inner;
            proxy.DescriptionMax = descriptionMax;
            return store;
        }
    }

    /// <summary>
    /// Review Focus 4, Decision 2: an import whose subject, body and <c>Message-ID</c> exceed their columns stores the subject cut to the
    /// model <see cref="Xrmd.Model.Metadata.TextColumn"/>'s <c>MaxLength</c> and the body cut to the
    /// <see cref="Xrmd.Model.Metadata.MemoColumn"/>'s, both read from <c>GetTable(s, "email")</c> of the importer's metadata store (whose
    /// <c>description</c> is lowered here, as the seeded one is too long to pass), and no <c>messageid</c> (<c>imports.txt</c> keeps the
    /// lines of the seeded lengths).
    /// </summary>
    [Fact]
    public async Task Import_fits_values_to_the_model_columns()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Run();
        var businessUnit = await RootBusinessUnitAsync(fx);
        var user = Fixed(920);
        var fixtures = new List<(string Table, Guid Id)> { (User, user) };
        await ForgetAsync(kit, fixtures);
        var org = await SaveOrgAsync(kit);
        var imported = new List<Guid>();
        try
        {
            await SetOrgAsync(kit);
            var address = $"crg.fit.user.{run}@example.com";
            await BasicUserAsync(kit, user, $"crg-fit user {run}", address, businessUnit);
            var mailbox = await MailboxOfAsync(kit, User, user);
            const int DescriptionMax = 1000;
            var store = LoweredMemoStore.Over(kit.Store, DescriptionMax);
            int subjectMax, messageIdMax;
            await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
            {
                var table = store.GetTable(new DataSession(conn, null), Email)!;
                int Max(string column) => table.Attributes!.First(a => a.LogicalName == column) switch
                {
                    Xrmd.Model.Metadata.TextColumn { MaxLength: { } length } => length,
                    Xrmd.Model.Metadata.MemoColumn { MaxLength: { } length } => length,
                    var other => throw new InvalidOperationException($"{column} is a {other.GetType().Name}"),
                };
                subjectMax = Max("subject");
                messageIdMax = Max("messageid");
                Max("description").Should().Be(DescriptionMax);
            }
            var messageId = new string('l', messageIdMax + 10) + $".crg-fit.{run}@example.com";
            var m = Incoming(run, "fit", $"crg.fit.stranger.{run}@example.com", [address], messageId, "<p>" + new string('b', DescriptionMax * 3) + "</p>");
            m.Subject += " " + new string('s', subjectMax + 10);

            (await ImportAsync(kit, mailbox, m, metadata: store)).Should().Be(nameof(ImportOutcome.Created));

            var email = (await EmailOfAsync(kit, m.MessageId!))!.Value;
            imported.Add(email);
            var row = (await TestSql.RowsAsync(kit.ConnectionString, "SELECT subject, description, messageid FROM data.email WHERE activityid = @id",
                ("@id", email))).Single();
            row[0].Should().Be(m.Subject[..subjectMax]);
            row[1].Should().Be(m.HtmlBody![..DescriptionMax]);
            row[2].Should().BeNull();
        }
        finally
        {
            await RestoreOrgAsync(kit, org);
            await ForgetAsync(kit, [.. imported.Select(id => (Email, id)), .. fixtures]);
        }
    }

    /// <summary>The incoming email files name no SDK type and call no SDK view (as <c>MailEdgeProbeTests.Profile_files_are_sdk_free</c>).</summary>
    [Fact]
    public void Incoming_files_are_sdk_free()
    {
        string[] files = ["src/Xrmd.Core/Mail/EmailCorrelator.cs", "src/Xrmd.Core/Mail/IncomingParties.cs", "src/Xrmd.Core/Mail/IncomingEmailImporter.cs"];
        var sdk = new Regex(@"Microsoft\.(Xrm|Crm|PowerPlatform)\b");
        foreach (var file in files)
        {
            var text = File.ReadAllText(Path.Combine(RepositoryRoot(), file));
            sdk.IsMatch(text).Should().BeFalse($"{file} names no SDK namespace");
            foreach (var name in new[]
                     {
                         "Xrmd.Metadata.Sdk", "Xrmd.Abstractions.Sdk", "SdkView", "GetEntity(", "GetEntityByObjectTypeCode(", "ToSdk(", "ToModel(",
                         "EntityMetadata", "AttributeMetadata",
                     })
                text.Should().NotContain(name, $"{file} is on the model");
        }
    }

    // ---- S.2e4c2, Task 3: the sender policy and the send job on the model ------------------------------------------------------

    /// <summary>
    /// Review Focus 2, Decision 3: <see cref="EmailSendPolicy.QueueOnlyRefusal"/> takes a model sender and words it as
    /// <c>faults.txt</c> does (a user; none, "empty"); <c>EmailMessages.CompleteSendAsync</c> writes the job's outcome on the model in the
    /// caller's session: Sent (state 1, status 3, <c>senton</c> set) or Failed (state 0, status 8), audited as an Update, and no
    /// synchronous Update step of <c>email</c> fires (a registered context dump step stays silent; it does dump a plain Update after).
    /// <c>sendjob.txt</c> keeps the job's messages.
    /// </summary>
    [Fact]
    public async Task Send_job_is_on_the_model()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Run();

        var faults = File.ReadAllLines(Path.Combine(RepositoryRoot(), "tests", "fixtures", Golden, "faults.txt"));
        string Refusal(string name) => faults.Single(l => l.StartsWith("service " + name + ": ", StringComparison.Ordinal)).Split('|', 4)[3];
        var (fromUser, fromNobody) = (Guid.NewGuid(), Guid.NewGuid());
        kit.Name(fromUser, "email 12 service");
        kit.Name(fromNobody, "email 13 service");
        Text(kit, run, EmailSendPolicy.QueueOnlyRefusal(fromUser, new RecordReference { LogicalName = User, Id = kit.Caller.UserId }))
            .Should().Be(Refusal("SendEmail under queueOnly from the calling user"));
        Text(kit, run, EmailSendPolicy.QueueOnlyRefusal(fromNobody, null)).Should().Be(Refusal("SendEmail under queueOnly with no sender"));

        // 940 the email the job sends, 941 the email the job fails; both Pending Send.
        var (sent, failed) = (Fixed(940), Fixed(941));
        var fixtures = new List<(string Table, Guid Id)> { (Email, sent), (Email, failed) };
        await ForgetAsync(kit, fixtures);
        var organization = (Guid)(await TestSql.ScalarAsync(kit.ConnectionString, "SELECT organizationid FROM data.organization"))!;
        var audited = Convert.ToBoolean(await TestSql.ScalarAsync(kit.ConnectionString, "SELECT isauditenabled FROM data.organization"),
            CultureInfo.InvariantCulture);
        var registered = new List<Guid>();
        try
        {
            await kit.EnsurePipeAsync();
            foreach (var id in new[] { sent, failed })
            {
                await DraftAsync(kit, id, $"crg-complete {id:N} {run}", null);
                await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.email SET statecode = 0, statuscode = @status WHERE activityid = @id",
                    ("@status", MailSchema.EmailPendingSend), ("@id", id));
            }
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var type = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.ContextDumpPlugin");
            foreach (var stage in new[] { 20, 40 })
                registered.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, type, "Update", Email, stage, config: TestEntities.PipeLog2));
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            await kit.Admin.UpdateAsync(new Entity("organization", organization) { ["isauditenabled"] = true });
            await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");

            using (var scope = kit.Services.CreateScope())
            {
                var core = scope.ServiceProvider.GetRequiredService<CoreOperations>();
                await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
                var s = new DataSession(conn, await conn.BeginTransactionAsync());
                await core.EmailMessages.CompleteSendAsync(s, kit.Caller, sent, sent: true, default);
                await core.EmailMessages.CompleteSendAsync(s, kit.Caller, failed, sent: false, default);
                await s.Transaction!.CommitAsync();
                s.Committed();
            }

            (await DumpsAsync(kit)).Should().BeEmpty("the outcome is not an Update message: no Update step fires");
            foreach (var (id, state, status, sentOn) in new[] { (sent, 1, MailSchema.EmailSent, true), (failed, 0, MailSchema.EmailFailed, false) })
            {
                var row = (await TestSql.RowsAsync(kit.ConnectionString, "SELECT statecode, statuscode, senton FROM data.email WHERE activityid = @id",
                    ("@id", id))).Single();
                Convert.ToInt32(row[0], CultureInfo.InvariantCulture).Should().Be(state);
                Convert.ToInt32(row[1], CultureInfo.InvariantCulture).Should().Be(status);
                (row[2] is not null and not DBNull).Should().Be(sentOn);
                var actions = await TestSql.RowsAsync(kit.ConnectionString,
                    "SELECT action FROM data.audit WHERE objectid = @id ORDER BY createdon, auditid", ("@id", id));
                Convert.ToInt32(actions[^1][0], CultureInfo.InvariantCulture).Should().Be(Xrmd.Audit.AuditActions.Update);
            }

            // The control: the same step dumps a plain Update of the email.
            await kit.Admin.UpdateAsync(new Entity(Email, failed) { ["subject"] = $"crg-complete again {run}" });
            (await DumpsAsync(kit)).Should().NotBeEmpty("the registered step runs on an Update message");
        }
        finally
        {
            // The audit restore first: a failed step delete must never leave auditing on for the shared collection.
            await kit.Admin.UpdateAsync(new Entity("organization", organization) { ["isauditenabled"] = audited });
            foreach (var step in registered) await kit.Admin.DeleteAsync("sdkmessageprocessingstep", step);
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
            await ForgetAsync(kit, fixtures);
        }
    }

    /// <summary>The sender policy and the send job name no SDK type and call no SDK view (as <see cref="Incoming_files_are_sdk_free"/>).</summary>
    [Fact]
    public void Send_job_files_are_sdk_free()
    {
        string[] files = ["src/Xrmd.Core/Mail/EmailSendPolicy.cs", "src/Xrmd.Core/Mail/EmailSendJob.cs"];
        var sdk = new Regex(@"Microsoft\.(Xrm|Crm|PowerPlatform)\b");
        foreach (var file in files)
        {
            var text = File.ReadAllText(Path.Combine(RepositoryRoot(), file));
            sdk.IsMatch(text).Should().BeFalse($"{file} names no SDK namespace");
            foreach (var name in new[]
                     {
                         "Xrmd.Metadata.Sdk", "Xrmd.Abstractions.Sdk", "SdkView", "GetEntity(", "GetEntityByObjectTypeCode(", "ToSdk(", "ToModel(",
                         "EntityMetadata", "AttributeMetadata", "EntityReference", "EntityCollection", "OptionSetValue",
                     })
                text.Should().NotContain(name, $"{file} is on the model");
        }
    }

    // ---- S.2e4c2, Task 4: SendEmail and GetTrackingTokenEmail leave the bridge -----------------------------------------------------

    /// <summary>
    /// Review Focus 1, Decision 4: SendEmail and GetTrackingTokenEmail are no longer bridged (the bridge kept 13 names; 12 since S.2e4d2 moved ExecuteCosmosSqlQuery, 11 since it moved the elastic Upsert, then 6 since S.2f2 moved the five audit messages; 0 since S.2f4), the core's SDK
    /// boundary pairs each model response with today's typed SDK response, and through the pipeline and the boundary each reaches the
    /// core as a model request with the parameter types of <c>parameters.txt</c>, answered there: the SDK handler seam
    /// (<see cref="CoreHandOff.HandlerRequest"/>) never fires. Server values on SendEmail at the boundary give the <c>faults.txt</c> line.
    /// </summary>
    [Fact]
    public async Task Mail_messages_left_the_bridge()
    {
        CoreSdkMessages.Bridged.Should().BeEmpty();
        CoreSdkMessages.Bridged.Should().NotContain([SendEmail, GetToken]);
        foreach (var (name, type) in new[] { (SendEmail, typeof(SendEmailResponse)), (GetToken, typeof(GetTrackingTokenEmailResponse)) })
        {
            var typed = CoreResponses.Typed(name);
            typed.Should().BeOfType(type, name);
            typed.ResponseName.Should().Be(name);
        }

        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Run();
        // 950 the recipient (a contact); 951 the email of the pipeline, 952 the boundary's, 953 the one given server values.
        var (recipient, viaPipeline, viaBoundary, withValues) = (Fixed(950), Fixed(951), Fixed(952), Fixed(953));
        var fixtures = new List<(string Table, Guid Id)> { (Email, viaPipeline), (Email, viaBoundary), (Email, withValues), ("contact", recipient) };
        await ForgetAsync(kit, fixtures);
        var org = await SaveOrgAsync(kit);
        var faults = File.ReadAllLines(Path.Combine(RepositoryRoot(), "tests", "fixtures", Golden, "faults.txt"));
        var entered = new List<ModelRequest>();
        var handled = new List<string?>();
        try
        {
            await kit.Admin.CreateAsync(NewContact(recipient, "crg-bridge", $"crg.bridge.recipient.{run}@example.com"));
            foreach (var id in new[] { viaPipeline, viaBoundary, withValues })
                await DraftAsync(kit, id, $"crg-bridge {id:N} {run}", [Party("contact", recipient)]);

            CoreOperations.MessageRequest.Value = entered.Add;
            CoreHandOff.HandlerRequest.Value = r => handled.Add(r.RequestName);
            foreach (var (path, runPath, email) in new[] { ("pipeline", Paths()[1].Run, viaPipeline), ("boundary", Paths()[2].Run, viaBoundary) })
            {
                await SetOrgAsync(kit);
                entered.Clear();
                var (sent, sendFault) = await runPath(kit, new SendEmailRequest { EmailId = email, IssueSend = false });
                sendFault.Should().BeNull(path);
                sent.Should().BeOfType<SendEmailResponse>(path).Which.ResponseName.Should().Be(SendEmail);
                var send = entered.Should().ContainSingle(r => r.Name == SendEmail, path).Subject;
                send.Parameters.Keys.Should().BeEquivalentTo(["EmailId", "IssueSend"], path);
                send.Parameters["EmailId"].Should().BeOfType<Guid>(path).Which.Should().Be(email);
                send.Parameters["IssueSend"].Should().BeOfType<bool>(path);

                await SetOrgAsync(kit, tracking: true);
                entered.Clear();
                var (token, tokenFault) = await runPath(kit, new GetTrackingTokenEmailRequest { Subject = $"crg-bridge {run}" });
                tokenFault.Should().BeNull(path);
                token.Should().BeOfType<GetTrackingTokenEmailResponse>(path).Which.ResponseName.Should().Be(GetToken);
                var get = entered.Should().ContainSingle(r => r.Name == GetToken, path).Subject;
                get.Parameters.Keys.Should().Equal(["Subject"], path);
                get.Parameters["Subject"].Should().BeOfType<string>(path);
            }

            await SetOrgAsync(kit);
            var (response, fault) = await ViaBoundaryAsync(kit, new SendEmailRequest { EmailId = withValues, IssueSend = false },
                new Dictionary<string, object?> { ["senton"] = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc) });
            FaultLine("boundary", "SendEmail with server values (boundary)", response, fault).TrimEnd('\n')
                .Should().Be(faults.Single(l => l.StartsWith("boundary SendEmail with server values (boundary): ", StringComparison.Ordinal)));
            handled.Should().BeEmpty("SendEmail and GetTrackingTokenEmail never reach an SDK handler");
        }
        finally
        {
            CoreOperations.MessageRequest.Value = null;
            CoreHandOff.HandlerRequest.Value = null;
            await RestoreOrgAsync(kit, org);
            await ForgetAsync(kit, fixtures);
        }
    }

    /// <summary>
    /// Review Focus 3, Decision 4: with tracking on, SendEmail takes the subject's limit from the model <see cref="Xrmd.Model.Metadata.TextColumn"/>
    /// <c>subject</c> of <c>GetTable("email")</c>: a subject of <c>MaxLength</c> minus 2 is refused with the <c>faults.txt</c> text naming
    /// that limit; one that fits exactly with " " and its token (<c>MaxLength</c> in total) is sent, the token appended.
    /// </summary>
    [Fact]
    public async Task Subject_limit_comes_from_the_model_column()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var run = Run();
        var max = kit.Store.GetTable(Email)!.Attributes!.OfType<Xrmd.Model.Metadata.TextColumn>().Single(a => a.LogicalName == "subject").MaxLength!.Value;
        // 960 the recipient (a contact); 961 the email refused, 962 the email that fits.
        var (recipient, tooLong, fits) = (Fixed(960), Fixed(961), Fixed(962));
        var fixtures = new List<(string Table, Guid Id)> { (Email, tooLong), (Email, fits), ("contact", recipient) };
        await ForgetAsync(kit, fixtures);
        var org = await SaveOrgAsync(kit);
        var faults = File.ReadAllLines(Path.Combine(RepositoryRoot(), "tests", "fixtures", Golden, "faults.txt"));
        var template = faults.Single(l => l.StartsWith("service SendEmail with a subject the token pushes past MaxLength: ", StringComparison.Ordinal))
            .Split('|', 4)[3];
        const string Token = "CRM:0007";
        try
        {
            await kit.Admin.CreateAsync(NewContact(recipient, "crg-limit", $"crg.limit.recipient.{run}@example.com"));
            await DraftAsync(kit, tooLong, new string('s', max - 2), [Party("contact", recipient)]);
            var subject = new string('f', max - 1 - Token.Length);
            await DraftAsync(kit, fits, subject, [Party("contact", recipient)]);

            await SetOrgAsync(kit, tracking: true);
            var (refused, fault) = await ViaServiceAsync(kit, new SendEmailRequest { EmailId = tooLong, IssueSend = true });
            refused.Should().BeNull();
            var expected = template.Replace("{a:email 15 service}", tooLong.ToString("D"), StringComparison.Ordinal)
                .Replace(" is 806 characters long", string.Create(CultureInfo.InvariantCulture, $" is {max - 2 + 1 + Token.Length} characters long"),
                    StringComparison.Ordinal)
                .Replace("MaxLength 800.", string.Create(CultureInfo.InvariantCulture, $"MaxLength {max}."), StringComparison.Ordinal);
            fault.Should().BeOfType<XrmdFaultException>().Which.Message.Should().Be(expected);

            await SetOrgAsync(kit, tracking: true);
            var (sent, sendFault) = await ViaServiceAsync(kit, new SendEmailRequest { EmailId = fits, IssueSend = true });
            sendFault.Should().BeNull();
            var answered = sent.Should().BeOfType<SendEmailResponse>().Subject.Subject;
            answered.Should().Be(subject + " " + Token).And.HaveLength(max);
            var row = (await TestSql.RowsAsync(kit.ConnectionString, "SELECT subject, trackingtoken FROM data.email WHERE activityid = @id", ("@id", fits))).Single();
            row[0].Should().Be(subject + " " + Token);
            row[1].Should().Be(Token);
        }
        finally
        {
            await RestoreOrgAsync(kit, org);
            await ForgetAsync(kit, fixtures);
        }
    }

    /// <summary>
    /// The mail message files name no SDK type and call no SDK view (as <see cref="Incoming_files_are_sdk_free"/>); the SDK twins of the
    /// party read and of the message Update are gone.
    /// </summary>
    [Fact]
    public void Mail_message_files_are_sdk_free()
    {
        string[] files = ["src/Xrmd.Core/EmailMessages.cs", "src/Xrmd.Core/CoreOperations.Mail.cs"];
        var sdk = new Regex(@"Microsoft\.(Xrm|Crm|PowerPlatform)\b");
        foreach (var file in files)
        {
            var text = File.ReadAllText(Path.Combine(RepositoryRoot(), file));
            sdk.IsMatch(text).Should().BeFalse($"{file} names no SDK namespace");
            foreach (var name in new[]
                     {
                         "Xrmd.Metadata.Sdk", "Xrmd.Abstractions.Sdk", "SdkView", "GetEntity(", "GetEntityByObjectTypeCode(", "ToSdk(", "ToModel(",
                         "EntityMetadata", "AttributeMetadata", "EntityReference", "EntityCollection", "OptionSetValue",
                     })
                text.Should().NotContain(name, $"{file} is on the model");
        }
        File.Exists(Path.Combine(RepositoryRoot(), "src", "Xrmd.Core", "Sdk", "ActivityParties.Sdk.cs")).Should().BeFalse();
        const System.Reflection.BindingFlags All = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static;
        typeof(CoreOperations).GetMember("UpdateForMessageAsync", All).Should().BeEmpty();
        typeof(ActivityParties).GetMethods(All).Where(m => m.Name == "ReadAsync")
            .Should().OnlyContain(m => m.GetParameters().Length > 1 && m.GetParameters()[1].ParameterType == typeof(Xrmd.Model.Metadata.TableDefinition));
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }
}
