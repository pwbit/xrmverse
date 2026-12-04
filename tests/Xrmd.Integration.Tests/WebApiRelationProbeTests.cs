using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Admin.Migration;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using static Xrmd.Integration.Tests.TestHelpers;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6b2a, Task 1: the probes of the Web API's <c>$ref</c> routes (<see cref="Xrmd.WebApi.RefController"/>: Associate and
/// Disassociate) and of its delta queries (<c>DeltaQuery</c>: RetrieveEntityChanges), written on the code before those routes move onto
/// the organization service's model door; the later tasks keep them green with the goldens unchanged. Each probe writes, per case, the
/// request and the answer as received (status, <c>OData-Version</c>, <c>Preference-Applied</c>, the content type, the body), then what
/// the case reads behind it (the context dumps of a step, the webhook bodies, the queued contexts, the stored link or row), to its own
/// file under <c>tests/fixtures/webapi-relation-golden/</c> (<see cref="CoreDump.AssertGolden"/>: written once, never rewritten). Every
/// test runs on the shared organization with the tracked probe table <c>new_f6b2track</c> (made once and kept); every row a probe makes
/// has a fixed id and is removed by its id, every link by its pair, and every step, plug-in type, service endpoint, user, role and team
/// by its id.
/// </summary>
[Collection("xrmd")]
public sealed class WebApiRelationProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "webapi-relation-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Track = "new_f6b2track", TrackId = "new_f6b2trackid";
    private const string Sensor = "new_ed1sensor", SensorId = "new_ed1sensorid", AccountToSensor = "new_account_new_ed1sensor";
    private const string DumpType = "Xrmd.TestPlugins.ContextDumpPlugin", ProbeType = "Xrmd.TestPlugins.BridgeProbePlugin";
    private const string Changes = "RetrieveEntityChanges";
    private const string TrackChanges = "odata.track-changes";

    private static readonly SemaphoreSlim TrackLock = new(1, 1);

    /// <summary>
    /// A fixed id: <c>d0d0d0d0-0000-4000-8000-00000f6b2{n:D3}</c> (contexts 1xx, steps 2xx, faults 3xx, pages 4xx, Tasks 2 to 4 5xx).
    /// </summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-00000f6b2{n:D3}"));

    private static string InList(IEnumerable<Guid> ids) => string.Join(", ", ids.Select(i => "'" + i.ToString("D") + "'"));

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    // ==== the probe table ==========================================================================================================

    /// <summary>
    /// <c>new_f6b2track</c>, made once if absent (name fixed, never deleted): user-owned, primary column <c>new_name</c>, the text column
    /// <c>new_text</c>, the secured text column <c>new_secret</c>, change tracking on.
    /// </summary>
    internal static async Task EnsureTrackTableAsync(CoreScenarioKit kit)
    {
        await TrackLock.WaitAsync();
        try
        {
            var admin = kit.Admin;
            if (kit.Store.GetTable(Track) is null)
            {
                var entity = Entity(Track, Track, "F6b2 track");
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
            bool Has(string column) => kit.Store.GetTable(Track)?.Attributes?.Any(a => a.LogicalName == column) == true;
            if (!Has("new_text"))
                await admin.ExecuteAsync(new CreateAttributeRequest
                {
                    EntityName = Track, Attribute = new StringAttributeMetadata { LogicalName = "new_text", SchemaName = "new_Text", MaxLength = 100, DisplayName = Label("Text") },
                });
            if (!Has("new_secret"))
                await admin.ExecuteAsync(new CreateAttributeRequest
                {
                    EntityName = Track,
                    Attribute = new StringAttributeMetadata
                    {
                        LogicalName = "new_secret", SchemaName = "new_Secret", MaxLength = 100, DisplayName = Label("Secret"), IsSecured = true,
                    },
                });
            if (!kit.Store.ChangeTrackingTables.Contains(Track))
                await admin.ExecuteAsync(new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = Track, ChangeTrackingEnabled = true } });
        }
        finally
        {
            TrackLock.Release();
        }
    }

    // ==== the arrangement ==========================================================================================================

    /// <summary>The kit on the shared organization with the probe tables made.</summary>
    private static async Task<CoreScenarioKit> StartAsync(XrmdFixture fx)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTrackTableAsync(kit);
        await TestEntities.EnsureProjectTagAsync(kit.Store, kit.ConnectionString);
        await TestEntities.EnsurePipeParentAsync(kit.Store);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await kit.EnsurePipeAsync();
        return kit;
    }

    private static string TrackSet(CoreScenarioKit kit) => kit.Store.GetTable(Track)!.EntitySetName!;

    /// <summary>
    /// Removes the rows of <paramref name="ids"/>, by id, each table in a step of its own: <c>new_f6b2track</c> (and its deletion log
    /// entries), <c>pb_pipe</c>, <c>pb_pipeparent</c>, <c>pb_project</c>, <c>new_tag</c>, <c>new_ed1sensor</c>, <c>account</c>.
    /// </summary>
    internal static Task ForgetRowsAsync(CoreScenarioKit kit, IReadOnlyCollection<Guid> ids) => StepsAsync(
        () => kit.ExecAsync($"DELETE FROM data.{Track} WHERE {TrackId} IN ({InList(ids)})"),
        () => kit.ExecAsync($"DELETE FROM meta.deleted_record WHERE object_id IN ({InList(ids)})"),
        () => kit.ExecAsync($"DELETE FROM data.{TestEntities.Pipe} WHERE {TestEntities.Pipe}id IN ({InList(ids)})"),
        () => kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeParent} WHERE {TestEntities.PipeParent}id IN ({InList(ids)})"),
        () => kit.ExecAsync($"DELETE FROM data.{TestEntities.Project} WHERE {TestEntities.Project}id IN ({InList(ids)})"),
        () => kit.ExecAsync($"DELETE FROM data.{TestEntities.Tag} WHERE {TestEntities.Tag}id IN ({InList(ids)})"),
        () => kit.ExecAsync($"DELETE FROM data.{Sensor} WHERE {SensorId} IN ({InList(ids)})"),
        () => kit.ExecAsync($"DELETE FROM data.account WHERE accountid IN ({InList(ids)})"));

    /// <summary>
    /// Removes, by id, the <c>new_f6b2track</c> rows of the whole <c>f6b2</c> range and their deletion log entries, so that a first
    /// sync sees only the case's rows (the table is this class's own).
    /// </summary>
    private static Task ForgetTrackRangeAsync(CoreScenarioKit kit)
    {
        var ids = Enumerable.Range(100, 900).Select(Fixed).ToList();
        return StepsAsync(
            () => kit.ExecAsync($"DELETE FROM data.{Track} WHERE {TrackId} IN ({InList(ids)})"),
            () => kit.ExecAsync($"DELETE FROM meta.deleted_record WHERE object_id IN ({InList(ids)})"));
    }

    /// <summary>The link of <c>new_project_new_tag</c> between <paramref name="project"/> and <paramref name="tag"/>, removed by the pair.</summary>
    internal static Task ForgetTagLinkAsync(CoreScenarioKit kit, Guid project, Guid tag) => TestSql.ExecAsync(kit.ConnectionString,
        $"DELETE FROM data.{TestEntities.ProjectTag} WHERE pb_projectid = @p AND new_tagid = @t", ("@p", project), ("@t", tag));

    internal static async Task<string> TagLinksAsync(CoreScenarioKit kit, Guid project, Guid tag) =>
        $"stored new_project_new_tag links of {project:D} and {tag:D}: " + I(await TestSql.CountAsync(kit.ConnectionString,
            $"SELECT COUNT(*) FROM data.{TestEntities.ProjectTag} WHERE pb_projectid = @p AND new_tagid = @t", ("@p", project), ("@t", tag))) + "\n";

    /// <summary>A user with a fixed id and Entra object id in the root business unit, as <see cref="SecurityTestHelper.CreateUserAsync(string, SecurityCache, Guid, Guid?, bool, string?)"/> makes one.</summary>
    internal static async Task UserAsync(CoreScenarioKit kit, Guid id, Guid objectId, string name)
    {
        var root = await SecurityTestHelper.RootBusinessUnitAsync(kit.ConnectionString);
        await TestSql.ExecAsync(kit.ConnectionString, """
            INSERT INTO data.systemuser (systemuserid, fullname, domainname, azureactivedirectoryobjectid, businessunitid, isdisabled,
                owningbusinessunit, createdon, createdby, modifiedon, modifiedby, statecode, statuscode)
            VALUES (@id, @name, @name, @oid, @bu, @disabled, @bu, SYSUTCDATETIME(), @id, SYSUTCDATETIME(), @id, 0, 1)
            """, ("@id", id), ("@name", name), ("@oid", objectId), ("@bu", root), ("@disabled", false));
        kit.Cache.Invalidate();
    }

    /// <summary>A role with a fixed id in the root business unit holding <paramref name="privileges"/>.</summary>
    internal static async Task RoleAsync(CoreScenarioKit kit, Guid id, string name, params (string Privilege, DepthMask Depth)[] privileges)
    {
        var root = await SecurityTestHelper.RootBusinessUnitAsync(kit.ConnectionString);
        await TestSql.ExecAsync(kit.ConnectionString, """
            INSERT INTO data.role (roleid, name, businessunitid, isinherited, owningbusinessunit, createdon, modifiedon, statecode, statuscode)
            VALUES (@id, @name, @bu, 1, @bu, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)
            """, ("@id", id), ("@name", name), ("@bu", root));
        foreach (var (privilege, depth) in privileges)
            await TestSql.ExecAsync(kit.ConnectionString, """
                INSERT INTO data.roleprivileges (roleprivilegesid, roleid, privilegeid, privilegedepthmask, createdon, modifiedon, statecode, statuscode)
                VALUES (NEWID(), @role, @privilege, @depth, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)
                """, ("@role", id), ("@privilege", PrivilegeNames.IdOf(privilege)), ("@depth", (int)depth));
        kit.Cache.Invalidate();
    }

    /// <summary>An owner team with a fixed id in the root business unit, no member.</summary>
    internal static async Task TeamAsync(CoreScenarioKit kit, Guid id, string name)
    {
        var root = await SecurityTestHelper.RootBusinessUnitAsync(kit.ConnectionString);
        await TestSql.ExecAsync(kit.ConnectionString, """
            INSERT INTO data.team (teamid, name, businessunitid, teamtype, isdefault, owningbusinessunit, createdon, modifiedon, statecode, statuscode)
            VALUES (@id, @name, @bu, 0, @isdefault, @bu, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)
            """, ("@id", id), ("@name", name), ("@bu", root), ("@isdefault", false));
        kit.Cache.Invalidate();
    }

    /// <summary>
    /// Removes, by id, the users, roles and teams of the test with their role assignments, role privileges and team memberships
    /// (each removal by the principal's id), then invalidates the security cache.
    /// </summary>
    internal static Task ForgetPrincipalsAsync(CoreScenarioKit kit, IReadOnlyCollection<Guid> users, IReadOnlyCollection<Guid> roles,
        IReadOnlyCollection<Guid> teams)
    {
        Task Delete(string sql, IReadOnlyCollection<Guid> ids) => ids.Count == 0 ? Task.CompletedTask : kit.ExecAsync(sql + "(" + InList(ids) + ")");
        return StepsAsync(
        () => Delete("DELETE FROM data.systemuserroles WHERE systemuserid IN ", users),
        () => Delete("DELETE FROM data.systemuserroles WHERE roleid IN ", roles),
        () => Delete("DELETE FROM data.teammembership WHERE teamid IN ", teams),
        () => Delete("DELETE FROM data.teammembership WHERE systemuserid IN ", users),
        () => Delete("DELETE FROM data.roleprivileges WHERE roleid IN ", roles),
        () => Delete("DELETE FROM data.role WHERE roleid IN ", roles),
        () => Delete("DELETE FROM data.team WHERE teamid IN ", teams),
        () => Delete("DELETE FROM data.systemuser WHERE systemuserid IN ", users),
        () =>
        {
            kit.Cache.Invalidate();
            return Task.CompletedTask;
        });
    }

    /// <summary>A synchronous webhook step of <paramref name="endpoint"/> at stage 40 on <paramref name="message"/> (no table filter).</summary>
    internal static Task<Guid> WebhookStepAsync(CoreScenarioKit kit, Guid endpoint, string message) =>
        kit.Admin.CreateAsync(new Entity("sdkmessageprocessingstep")
        {
            ["name"] = $"f6b2 hook {message}",
            ["sdkmessageid"] = new EntityReference("sdkmessage", SdkMessageCatalog.MessageId(message)),
            ["eventhandler"] = new EntityReference(ServiceEndpointSchema.Table, endpoint),
            ["stage"] = new OptionSetValue(40),
            ["mode"] = new OptionSetValue(0),
            ["rank"] = 2,
        });

    // ==== the Web API dump ===========================================================================================================

    /// <summary>
    /// The Web API cases of one golden file: each request as sent (method, path, the headers that matter, body) and the answer as
    /// received (status, <c>OData-Version</c>, <c>Preference-Applied</c> and the content type when set, the body). A line break of a
    /// multipart body (<c>\r\n</c>) is written <c>\n</c>.
    /// </summary>
    private sealed class Dump(XrmdFixture fx, HttpClient client)
    {
        public StringBuilder Text { get; } = new();

        public void Section(string name) => Text.Append("==== ").Append(name).Append(" ====\n");

        /// <summary>
        /// One case; returns the status and the body text. <paramref name="sortMembers"/> writes each record of a collection (and a
        /// JSON object) with its members by name.
        /// </summary>
        public async Task<(HttpStatusCode Status, string Body)> CaseAsync(string label, HttpMethod method, string path, string? body = null,
            (string Name, string Value)[]? headers = null, bool sortMembers = false, string? contentType = null, Guid? objectId = null,
            string? caller = null)
        {
            var mark = Text.Length;
            using var request = new HttpRequestMessage(method, Api + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(objectId ?? fx.AdminObjectId, fx.BaseUrl));
            Text.Append("--- ").Append(label).Append('\n');
            if (caller is not null) Text.Append("> (as ").Append(caller).Append(")\n");
            Text.Append("> ").Append(method.Method).Append(' ').Append(Api).Append(path).Append('\n');
            foreach (var (name, value) in headers ?? [])
            {
                request.Headers.TryAddWithoutValidation(name, value);
                Text.Append("> ").Append(name).Append(": ").Append(value).Append('\n');
            }
            if (body is not null)
            {
                request.Content = new StringContent(body, Encoding.UTF8);
                request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType ?? "application/json");
                if (contentType is not null) Text.Append("> Content-Type: ").Append(contentType).Append('\n');
                Text.Append("> ").Append(body.Replace("\r\n", "\n", StringComparison.Ordinal)).Append('\n');
            }
            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Text.Append("< ").Append(I((int)response.StatusCode)).Append(' ').Append(response.StatusCode).Append('\n');
            foreach (var name in new[] { "OData-Version", "Preference-Applied" })
                if (response.Headers.TryGetValues(name, out var values))
                    Text.Append("< ").Append(name).Append(": ").Append(string.Join(", ", values)).Append('\n');
            if (response.Content.Headers.ContentType is { } type) Text.Append("< Content-Type: ").Append(type).Append('\n');
            var written = sortMembers && text.Length > 0 && text[0] == '{' ? SortRecordMembers(text) : text;
            if (written.Length > 0) Text.Append("< ").Append(written.Replace("\r\n", "\n", StringComparison.Ordinal)).Append('\n');
            Tokens(mark, path);
            return (response.StatusCode, text);
        }

        /// <summary>
        /// Writes the change tracking tokens and paging cookies of the text from <paramref name="from"/> on by role: the token of the
        /// request's <c>$deltatoken</c> (<paramref name="path"/>) <c>{start token}</c>, any other <c>{token}</c> (the fixed expired token
        /// of the arrangement kept), a cookie <c>{cookie:phase}</c>.
        /// </summary>
        public void Tokens(int from, string path)
        {
            var segment = Text.ToString(from, Text.Length - from);
            Text.Length = from;
            Text.Append(TokenText(segment, StartOf(path)));
        }
    }

    /// <summary>The fixed token of the expired cases: version 1 predates the tracking of every table.</summary>
    internal const string ExpiredToken = "1!2026-01-01 00:00:00";

    /// <summary>A token as written: <c>{version}!{yyyy-MM-dd HH:mm:ss}</c>.</summary>
    private static string TokenKey(Match m) => $"{m.Groups[1].Value}!{m.Groups[3].Value} {m.Groups[5].Value}:{m.Groups[7].Value}:{m.Groups[9].Value}";

    /// <summary>The token of the <c>$deltatoken</c> of <paramref name="path"/>, or null.</summary>
    private static string? StartOf(string path)
    {
        var i = path.IndexOf("$deltatoken=", StringComparison.Ordinal);
        if (i < 0) return null;
        var value = path[(i + "$deltatoken=".Length)..];
        if (value.IndexOf('&', StringComparison.Ordinal) is var amp and >= 0) value = value[..amp];
        return Token.Match(Uri.UnescapeDataString(value)) is { Success: true } m ? TokenKey(m) : null;
    }

    /// <summary>
    /// <paramref name="text"/> with each change tracking token by role (<paramref name="start"/> <c>{start token}</c>, the fixed
    /// <see cref="ExpiredToken"/> kept, any other <c>{token}</c>) and each paging cookie <c>{cookie:phase}</c>.
    /// </summary>
    internal static string TokenText(string text, string? start)
    {
        text = Token.Replace(text, m => TokenKey(m) is var key && key == ExpiredToken ? m.Value : key == start ? "{start token}" : "{token}");
        return Cookie.Replace(text, m => "{cookie:" + m.Groups[3].Value + "}");
    }

    /// <summary>The path after <c>/api/data/v9.2/</c> of an absolute link of the answer.</summary>
    private static string PathOf(string link) => link[(link.IndexOf(Api, StringComparison.Ordinal) + Api.Length)..];

    /// <summary>The <c>@odata.id</c> body of a <c>$ref</c> POST naming <paramref name="set"/>(<paramref name="id"/>) by an absolute URL.</summary>
    private string RefBody(string set, Guid id) => new JsonObject { ["@odata.id"] = $"{fx.BaseUrl.TrimEnd('/')}{Api}{set}({id})" }.ToJsonString();

    /// <summary>The <c>$id</c> of a <c>$ref</c> DELETE naming <paramref name="set"/>(<paramref name="id"/>) by an absolute URL, escaped.</summary>
    private string RefId(string set, Guid id) => Uri.EscapeDataString($"{fx.BaseUrl.TrimEnd('/')}{Api}{set}({id})");

    private static readonly Regex IsoDate = new(@"\b(\d{4})-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?Z");
    private static readonly Regex ETag = new(@"W/(\\u0022|\\""|"")\d+(\\u0022|\\""|"")");
    private static readonly Regex VersionNumber = new(@"""versionnumber"":\d+");
    private static readonly Regex DumpVersion = new(@"(versionnumber: Int64:)\d+");
    private static readonly Regex DumpRowVersion = new(@"(RowVersion: String:"")\d+");
    /// <summary>A custom table's object type code in a fault text (five digits or more).</summary>
    private static readonly Regex CustomObjectTypeCode = new(@"OTC=\d{5,}");
    private static readonly Regex PayloadVersion = new(@"(""key"": ""versionnumber"",\s*""value"": )\d+");

    /// <summary>A change tracking token (<c>{version}!{yyyy-MM-dd HH:mm:ss}</c>), as written and URL-escaped.</summary>
    private static readonly Regex Token = new(@"(?<=^|[^0-9A-Za-z%]|%[0-9A-Fa-f]{2})(\d+)(!|%21)(\d{4}-\d{2}-\d{2})( |%20|\+)(\d{2})(:|%3A)(\d{2})(:|%3A)(\d{2})\b");

    /// <summary>
    /// A change tracking paging cookie (<c>{to}!{phase}!{lastVersion}!{issuedUnixSeconds}</c>), as written and URL-escaped (after a
    /// whole <c>%XX</c> escape, as in a <c>$skiptoken</c>).
    /// </summary>
    private static readonly Regex Cookie = new(@"(?<=^|[^0-9A-Za-z%]|%[0-9A-Fa-f]{2})(\d+)(!|%21)([ud])(!|%21)(\d+)(!|%21)(\d+)\b");

    /// <summary>
    /// The golden text: change tracking tokens and paging cookies left by the cases by role (<see cref="TokenText"/>, no start token),
    /// the base URL as <c>{base}</c>, ids by role (<see cref="CoreScenarioKit.Normalize"/>,
    /// dates before <see cref="CoreDump.FixedDateYear"/> kept), a later ISO date <c>{date}</c>, an etag <c>W/"{etag}"</c>, a
    /// <c>versionnumber</c> <c>{version}</c>, a row version <c>{rowversion}</c>, a custom table's object type code in a fault text
    /// <c>OTC={otc}</c> (it depends on the order the shared organization's tables were created in, as in
    /// <see cref="GuardFaultGoldenTests.Normalize"/>).
    /// </summary>
    private string Normalize(CoreScenarioKit kit, string text)
    {
        text = CustomObjectTypeCode.Replace(text, "OTC={otc}");
        text = TokenText(text, null);
        text = text.Replace(fx.BaseUrl.TrimEnd('/'), "{base}", StringComparison.Ordinal);
        text = IsoDate.Replace(text, m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) < CoreDump.FixedDateYear ? m.Value : "{date}");
        text = ETag.Replace(text, "W/$1{etag}$2");
        text = VersionNumber.Replace(text, "\"versionnumber\":\"{version}\"");
        text = DumpVersion.Replace(text, "$1{version}");
        text = DumpRowVersion.Replace(text, "$1{rowversion}");
        text = PayloadVersion.Replace(text, "$1\"{version}\"");
        return kit.Normalize(text, keepFixedDates: true);
    }

    private void Timed(Stopwatch clock, string test) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{test}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));

    /// <summary>
    /// The delta arrangement on <c>new_f6b2track</c>: rows <paramref name="a"/> and <paramref name="b"/> made, a token taken (a tracked
    /// read of <c>$select=new_name</c> to its <c>@odata.deltaLink</c>), then <paramref name="a"/> updated and <paramref name="b"/>
    /// deleted. Returns the token as the <c>$deltatoken</c> value of the link (URL-escaped).
    /// </summary>
    private async Task<string> ArrangeDeltaAsync(CoreScenarioKit kit, HttpClient client, Guid a, Guid b, string prefix)
    {
        await ForgetRowsAsync(kit, [a, b]);
        await kit.Admin.CreateAsync(new Entity(Track, a) { ["new_name"] = prefix + " a", ["new_text"] = "t0", ["new_secret"] = "s0" });
        await kit.Admin.CreateAsync(new Entity(Track, b) { ["new_name"] = prefix + " b", ["new_text"] = "t0" });
        var token = await TokenAsync(kit, client);
        await kit.Admin.UpdateAsync(new Entity(Track, a) { ["new_text"] = "t1" });
        await kit.Admin.DeleteAsync(Track, b);
        return token;
    }

    /// <summary>A token of <c>new_f6b2track</c> now: the URL-escaped <c>$deltatoken</c> of the <c>@odata.deltaLink</c> of a tracked read.</summary>
    private async Task<string> TokenAsync(CoreScenarioKit kit, HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Api}{TrackSet(kit)}?$select=new_name");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
        request.Headers.TryAddWithoutValidation("Prefer", TrackChanges);
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var link = JsonNode.Parse(body)!["@odata.deltaLink"]!.GetValue<string>();
        return new Uri(link).Query.TrimStart('?').Split('&').Single(p => p.StartsWith("$deltatoken=", StringComparison.Ordinal))["$deltatoken=".Length..];
    }

    // ==== Contexts_are_todays ======================================================================================================

    /// <summary>
    /// Review Focus 2 (<c>contexts.txt</c>): <c>ContextDumpPlugin</c> at stages 10, 20 and 40 (rank 1), a webhook step at 40 (rank 2)
    /// and an asynchronous <c>ContextDumpPlugin</c> step at 40 (rank 3) on Associate, Disassociate and RetrieveEntityChanges, and
    /// <c>ContextDumpPlugin</c> at 10, 20 and 40 on Update of <c>pb_pipe</c>. Section <c>$ref</c>: POST, DELETE by key, POST and DELETE
    /// with <c>$id</c> on <c>new_project_new_tag</c>, <c>pb_pipe_pb_parentid_pb_pipeparent</c>, <c>systemuserroles_association</c> and
    /// <c>teammembership_association</c>. Section <c>delta</c>: a first sync, a delta with an update and a deletion, both pages of a
    /// <c>Prefer: odata.maxpagesize=1</c> delta, and <c>/$count?$deltatoken=</c>. Per case: the request and answer, the dumps in
    /// sequence order, each webhook body, the queued jobs, then the stored link or row.
    /// </summary>
    [Fact]
    public async Task Contexts_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var (project, tag, parent, pipe, user, userOid, role, team, endpoint) =
            (Fixed(101), Fixed(102), Fixed(103), Fixed(104), Fixed(105), Fixed(106), Fixed(107), Fixed(108), Fixed(190));
        var rows = new List<Guid> { project, tag, parent, pipe };
        rows.AddRange(Enumerable.Range(110, 20).Select(Fixed));
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        Task CleanAsync() => StepsAsync(
            () => ForgetRegistrationsAsync(kit, steps, types),
            () => ForgetEndpointAsync(kit, endpoint),
            () => ForgetTagLinkAsync(kit, project, tag),
            () => ForgetPrincipalsAsync(kit, [user], [role], [team]),
            () => ForgetRowsAsync(kit, rows));
        await CleanAsync();
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        try
        {
            kit.Name(project, "project");
            kit.Name(tag, "tag");
            kit.Name(parent, "parent");
            kit.Name(pipe, "pipe");
            kit.Name(user, "user");
            kit.Name(userOid, "user object id");
            kit.Name(role, "role");
            kit.Name(team, "team");
            kit.Name(endpoint, "endpoint");
            for (var n = 110; n < 130; n++) kit.Name(Fixed(n), "row " + I(n));
            await kit.Admin.CreateAsync(new Entity(TestEntities.Project, project) { ["pb_name"] = "f6b2 ctx project" });
            await kit.Admin.CreateAsync(new Entity(TestEntities.Tag, tag) { ["new_name"] = "f6b2 ctx tag" });
            await kit.Admin.CreateAsync(new Entity(TestEntities.PipeParent, parent) { ["pb_name"] = "f6b2 ctx parent" });
            await kit.Admin.CreateAsync(new Entity(TestEntities.Pipe, pipe) { ["pb_name"] = "f6b2 ctx pipe" });
            await UserAsync(kit, user, userOid, "f6b2 ctx user");
            await RoleAsync(kit, role, "f6b2 ctx role");
            await TeamAsync(kit, team, "f6b2 ctx team");
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, DumpType);
            types.Add(dumpType);
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, endpoint)
            {
                ["name"] = "f6b2 contexts hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6b2-k3y",
            });
            foreach (var message in new[] { "Associate", "Disassociate", Changes })
            {
                foreach (var stage in new[] { 10, 20, 40 })
                    steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, stage, config: TestEntities.PipeLog2));
                steps.Add(await WebhookStepAsync(kit, endpoint, message));
                steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, 40, mode: 1, rank: 3, config: TestEntities.PipeLog2));
            }
            foreach (var stage in new[] { 10, 20, 40 })
                steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, "Update", TestEntities.Pipe, stage, config: TestEntities.PipeLog2));
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();

            async Task<string> CaseAsync(string label, HttpMethod method, Func<Task<string>> arrange, string? body, (string, string)[] headers,
                Func<Task<string>>? stored, bool sortMembers = false)
            {
                var arranged = await DumpIdsAsync(kit);
                var jobsArranged = await JobIdsAsync(kit);
                var mark = dump.Text.Length;
                try
                {
                    var path = await arrange();
                    var dumpsBefore = await DumpIdsAsync(kit);
                    var jobsBefore = await JobIdsAsync(kit);
                    while (receiver.Requests.TryDequeue(out _)) { }
                    var (_, answer) = await dump.CaseAsync(label, method, path, body, headers, sortMembers);
                    dump.Text.Append(await DumpsAsync(kit, dumpsBefore));
                    var bodies = receiver.Requests.ToList();
                    dump.Text.Append("  webhook bodies: ").Append(I(bodies.Count)).Append('\n');
                    foreach (var received in bodies) dump.Text.Append(Indent(Payload(received.Text, sortKeyValues: false), 4));
                    receiver.Errors.Should().BeEmpty();
                    dump.Text.Append(await JobsAsync(kit, jobsBefore));
                    if (stored is not null) dump.Text.Append(await stored());
                    dump.Tokens(mark, path);
                    return answer;
                }
                finally
                {
                    try { await ForgetDumpsAsync(kit, arranged); }
                    finally { await ForgetJobsAsync(kit, jobsArranged); }
                }
            }
            Func<Task<string>> At(string path) => () => Task.FromResult(path);

            dump.Section("$ref");
            async Task<string> Pairs(string table, string first, Guid left, string second, Guid right) =>
                $"stored {table} rows of {left:D} and {right:D}: " + I(await TestSql.CountAsync(kit.ConnectionString,
                    $"SELECT COUNT(*) FROM data.{table} WHERE {first} = @a AND {second} = @b", ("@a", left), ("@b", right))) + "\n";
            async Task<string> ParentOf() => CoreDump.ValueText("stored pb_pipe",
                (await kit.Admin.RetrieveAsync(TestEntities.Pipe, pipe, new ColumnSet("pb_parentid"))).Attributes.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Value), fixedDates: true);
            var cases = new (string Name, string Left, Guid LeftId, string Navigation, string Right, Guid RightId, Func<Task<string>> Stored)[]
            {
                (TestEntities.ProjectTag, TestEntities.ProjectSet, project, TestEntities.ProjectTag, TestEntities.TagSet, tag,
                    () => TagLinksAsync(kit, project, tag)),
                (TestEntities.PipeParentRelationship, "pb_pipeparents", parent, TestEntities.PipeParentRelationship, TestEntities.PipeSet, pipe, ParentOf),
                (SecurityAdministration.SystemUserRoles, "systemusers", user, SecurityAdministration.SystemUserRoles, "roles", role,
                    () => Pairs("systemuserroles", "systemuserid", user, "roleid", role)),
                (SecurityAdministration.TeamMembership, "teams", team, SecurityAdministration.TeamMembership, "systemusers", user,
                    () => Pairs("teammembership", "teamid", team, "systemuserid", user)),
            };
            foreach (var c in cases)
            {
                var refPath = $"{c.Left}({c.LeftId})/{c.Navigation}/$ref";
                await CaseAsync($"{c.Name}: POST", HttpMethod.Post, At(refPath), RefBody(c.Right, c.RightId), [], c.Stored);
                await CaseAsync($"{c.Name}: DELETE by key", HttpMethod.Delete, At($"{c.Left}({c.LeftId})/{c.Navigation}({c.RightId})/$ref"), null, [], c.Stored);
                await CaseAsync($"{c.Name}: POST again", HttpMethod.Post, At(refPath), RefBody(c.Right, c.RightId), [], c.Stored);
                await CaseAsync($"{c.Name}: DELETE with $id", HttpMethod.Delete, At($"{refPath}?$id={RefId(c.Right, c.RightId)}"), null, [], c.Stored);
            }

            dump.Section("delta");
            var set = TrackSet(kit);
            var (sync1, sync2) = (Fixed(110), Fixed(111));
            await ForgetTrackRangeAsync(kit);
            try
            {
                await CaseAsync("a first sync (Prefer: odata.track-changes)", HttpMethod.Get, async () =>
                {
                    await kit.Admin.CreateAsync(new Entity(Track, sync1) { ["new_name"] = "f6b2 ctx sync 1", ["new_text"] = "t0" });
                    await kit.Admin.CreateAsync(new Entity(Track, sync2) { ["new_name"] = "f6b2 ctx sync 2", ["new_text"] = "t0" });
                    return $"{set}?$select=new_name,new_text";
                }, null, [("Prefer", TrackChanges)], null);
            }
            finally
            {
                await ForgetRowsAsync(kit, [sync1, sync2]);
            }
            var (a, b) = (Fixed(112), Fixed(113));
            try
            {
                await CaseAsync("a delta: an update and a deletion", HttpMethod.Get,
                    async () => $"{set}?$select=new_name,new_text&$deltatoken={await ArrangeDeltaAsync(kit, client, a, b, "f6b2 ctx delta")}", null, [], null);
            }
            finally
            {
                await ForgetRowsAsync(kit, [a, b]);
            }
            (a, b) = (Fixed(114), Fixed(115));
            try
            {
                var page = await CaseAsync("a delta, Prefer: odata.maxpagesize=1, the first page", HttpMethod.Get,
                    async () => $"{set}?$select=new_name,new_text&$deltatoken={await ArrangeDeltaAsync(kit, client, a, b, "f6b2 ctx page")}", null,
                    [("Prefer", "odata.maxpagesize=1")], null);
                if (JsonNode.Parse(page)?["@odata.nextLink"]?.GetValue<string>() is { } next)
                    await CaseAsync("a delta, Prefer: odata.maxpagesize=1, the next link", HttpMethod.Get, At(PathOf(next)), null,
                        [("Prefer", "odata.maxpagesize=1")], null);
                else dump.Text.Append("(no next link)\n");
            }
            finally
            {
                await ForgetRowsAsync(kit, [a, b]);
            }
            (a, b) = (Fixed(116), Fixed(117));
            try
            {
                await CaseAsync("/$count?$deltatoken=", HttpMethod.Get,
                    async () => $"{set}/$count?$deltatoken={await ArrangeDeltaAsync(kit, client, a, b, "f6b2 ctx count")}", null, [], null);
            }
            finally
            {
                await ForgetRowsAsync(kit, [a, b]);
            }
        }
        finally
        {
            options.WebhookAllowAnyPort = allowAnyPort;
            await CleanAsync();
        }
        CoreDump.AssertGolden("contexts.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Contexts_are_todays));
    }

    // ==== Steps_are_todays =========================================================================================================

    /// <summary>
    /// Review Focus 1 (<c>steps.txt</c>). Section <c>pre-operation on Associate</c>: <c>BridgeProbePlugin</c> at 20 on Associate with
    /// <c>related|add</c> (a second reference appended in place, on <c>new_project_new_tag</c> and on the 1:N) and with
    /// <c>relationship|replace</c> (the same schema name, then an unknown one), <c>ContextDumpPlugin</c> at 40 on Associate; per case the
    /// <c>$ref</c> POST, the dumps at 40 and the stored links or lookups. Section <c>post-operation on RetrieveEntityChanges</c>:
    /// <c>BridgeProbePlugin</c> at 40 with each <c>changes|…</c> mode, through a delta GET with <c>$select</c>, without, and through
    /// <c>/$count</c>; the delta answer as received.
    /// </summary>
    [Fact]
    public async Task Steps_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var (project, tag1, tag2, parent, pipe1, pipe2) = (Fixed(201), Fixed(202), Fixed(203), Fixed(204), Fixed(205), Fixed(206));
        var rows = new List<Guid> { project, tag1, tag2, parent, pipe1, pipe2 };
        rows.AddRange(Enumerable.Range(210, 60).Select(Fixed));
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        Task CleanAsync() => StepsAsync(
            () => ForgetRegistrationsAsync(kit, steps, types),
            () => ForgetTagLinkAsync(kit, project, tag1),
            () => ForgetTagLinkAsync(kit, project, tag2),
            () => ForgetRowsAsync(kit, rows));
        await CleanAsync();
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        try
        {
            kit.Name(project, "project");
            kit.Name(tag1, "tag 1");
            kit.Name(tag2, "tag 2");
            kit.Name(parent, "parent");
            kit.Name(pipe1, "pipe 1");
            kit.Name(pipe2, "pipe 2");
            for (var n = 210; n < 270; n++) kit.Name(Fixed(n), "row " + I(n));
            await kit.Admin.CreateAsync(new Entity(TestEntities.Project, project) { ["pb_name"] = "f6b2 step project" });
            await kit.Admin.CreateAsync(new Entity(TestEntities.Tag, tag1) { ["new_name"] = "f6b2 step tag 1" });
            await kit.Admin.CreateAsync(new Entity(TestEntities.Tag, tag2) { ["new_name"] = "f6b2 step tag 2" });
            await kit.Admin.CreateAsync(new Entity(TestEntities.PipeParent, parent) { ["pb_name"] = "f6b2 step parent" });
            await kit.Admin.CreateAsync(new Entity(TestEntities.Pipe, pipe1) { ["pb_name"] = "f6b2 step pipe 1" });
            await kit.Admin.CreateAsync(new Entity(TestEntities.Pipe, pipe2) { ["pb_name"] = "f6b2 step pipe 2" });
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var probeType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, ProbeType);
            types.Add(probeType);
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, DumpType);
            types.Add(dumpType);

            dump.Section("pre-operation on Associate");
            var dumpStep = await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, "Associate", null, 40, rank: 2, config: TestEntities.PipeLog2);
            steps.Add(dumpStep);
            async Task<string> TagLinks() => await TagLinksAsync(kit, project, tag1) + await TagLinksAsync(kit, project, tag2);
            async Task<string> Parents() => string.Concat(await Task.WhenAll(new[] { pipe1, pipe2 }.Select(async p =>
                CoreDump.ValueText("stored pb_pipe " + p.ToString("D"),
                    (await kit.Admin.RetrieveAsync(TestEntities.Pipe, p, new ColumnSet("pb_parentid"))).Attributes.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Value), fixedDates: true))));
            var preCases = new (string Label, string Config, string Path, string Body, Func<Task<string>> Stored)[]
            {
                ($"related|add on {TestEntities.ProjectTag}", $"related|add={TestEntities.Tag}:{tag2}",
                    $"{TestEntities.ProjectSet}({project})/{TestEntities.ProjectTag}/$ref", RefBody(TestEntities.TagSet, tag1), TagLinks),
                ($"related|add on {TestEntities.PipeParentRelationship}", $"related|add={TestEntities.Pipe}:{pipe2}",
                    $"pb_pipeparents({parent})/{TestEntities.PipeParentRelationship}/$ref", RefBody(TestEntities.PipeSet, pipe1), Parents),
                ($"relationship|replace with the same schema name on {TestEntities.ProjectTag}", $"relationship|replace={TestEntities.ProjectTag}",
                    $"{TestEntities.ProjectSet}({project})/{TestEntities.ProjectTag}/$ref", RefBody(TestEntities.TagSet, tag1), TagLinks),
                ($"relationship|replace with an unknown schema name on {TestEntities.ProjectTag}", "relationship|replace=new_f6b2nosuch",
                    $"{TestEntities.ProjectSet}({project})/{TestEntities.ProjectTag}/$ref", RefBody(TestEntities.TagSet, tag1), TagLinks),
            };
            foreach (var c in preCases)
            {
                var step = await PluginTestHelper.RegisterStepAsync(kit.Admin, probeType, "Associate", null, 20, config: c.Config);
                steps.Add(step);
                kit.Services.GetRequiredService<StepRegistry>().Invalidate();
                var dumpsBefore = await DumpIdsAsync(kit);
                try
                {
                    dump.Text.Append("step at 20: ").Append(c.Config).Append('\n');
                    await dump.CaseAsync(c.Label, HttpMethod.Post, c.Path, c.Body);
                    dump.Text.Append(await DumpsAsync(kit, dumpsBefore));
                    dump.Text.Append(await c.Stored());
                }
                finally
                {
                    await StepsAsync(
                        () => ForgetDumpsAsync(kit, dumpsBefore),
                        () => ForgetRegistrationsAsync(kit, [step], []),
                        () => ForgetTagLinkAsync(kit, project, tag1),
                        () => ForgetTagLinkAsync(kit, project, tag2),
                        () => kit.ExecAsync($"UPDATE data.{TestEntities.Pipe} SET pb_parentid = NULL WHERE {TestEntities.Pipe}id IN ({InList([pipe1, pipe2])})"));
                }
            }
            await ForgetRegistrationsAsync(kit, [dumpStep], []);

            dump.Section("post-operation on RetrieveEntityChanges");
            var set = TrackSet(kit);
            var modes = new[] { "changes|set=new_name=f6b2 set at 40", "changes|dropfirst", "changes|token=f6b2-token", "changes|replace", "changes|nullitem" };
            var index = 210;
            foreach (var mode in modes)
                foreach (var (form, sort) in new[] { ("a delta GET with $select", false), ("a delta GET without $select (members by name)", true), ("/$count", false) })
                {
                    var (a, b, c) = (Fixed(index), Fixed(index + 1), Fixed(index + 2));
                    index += 3;
                    var token = await ArrangeDeltaAsync(kit, client, a, b, "f6b2 step");
                    await kit.Admin.CreateAsync(new Entity(Track, c) { ["new_name"] = "f6b2 step c", ["new_text"] = "t0" });
                    var step = await PluginTestHelper.RegisterStepAsync(kit.Admin, probeType, Changes, null, 40, config: mode);
                    steps.Add(step);
                    kit.Services.GetRequiredService<StepRegistry>().Invalidate();
                    try
                    {
                        var path = form switch
                        {
                            "/$count" => $"{set}/$count?$deltatoken={token}",
                            _ when sort => $"{set}?$deltatoken={token}",
                            _ => $"{set}?$select=new_name,new_text&$deltatoken={token}",
                        };
                        await dump.CaseAsync($"{mode}: {form}", HttpMethod.Get, path, sortMembers: sort);
                    }
                    finally
                    {
                        await StepsAsync(() => ForgetRegistrationsAsync(kit, [step], []), () => ForgetRowsAsync(kit, [a, b, c]));
                    }
                }
        }
        finally
        {
            await CleanAsync();
        }
        CoreDump.AssertGolden("steps.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Steps_are_todays));
    }

    // ==== Faults_are_todays ========================================================================================================

    /// <summary>
    /// Review Focus 3 (<c>faults.txt</c>). Section <c>http</c>: pairs of inputs that differ by one (an unknown or known entity set with a
    /// malformed body; an unknown or known navigation with a reference of the wrong or right table; a related record missing or
    /// stored; a linked and an unlinked pair, associated and disassociated; an untracked or tracked table with a refused option; an
    /// empty and a doubled <c>$deltatoken</c>; a page size out of range or in range with an invalid skip token; an expired token and one
    /// that does not parse), each as the administrator, as a member with the privileges, as a member without privileges and as the
    /// non-member. Section <c>batch</c>: a change set with a <c>$ref</c> POST, then a failing POST; a change set with a <c>$ref</c> POST
    /// on the relationship of an elastic table, then the same POST alone. Section <c>organization service</c>: Associate,
    /// Disassociate and RetrieveEntityChanges through the organization service's SDK member under the migration lock and in a change
    /// set.
    /// </summary>
    [Fact]
    public async Task Faults_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var (project, tag, other, linkedProject, linkedTag, missing) = (Fixed(301), Fixed(302), Fixed(303), Fixed(304), Fixed(305), Fixed(398));
        var (trackRow, account, sensor) = (Fixed(310), Fixed(330), Fixed(331));
        var (member, memberOid, memberRole, bare, bareOid, run) = (Fixed(320), Fixed(321), Fixed(322), Fixed(323), Fixed(324), Fixed(390));
        var (other2, other2Oid, other2Role) = (Fixed(325), Fixed(326), Fixed(327));
        var rows = Enumerable.Range(300, 100).Select(Fixed).ToList();
        Task CleanAsync() => StepsAsync(
            () => ForgetTagLinkAsync(kit, project, tag),
            () => ForgetTagLinkAsync(kit, linkedProject, linkedTag),
            () => ForgetPrincipalsAsync(kit, [member, bare, other2], [memberRole, other2Role], []),
            () => ForgetRowsAsync(kit, rows));
        await CleanAsync();
        await ForgetTrackRangeAsync(kit);
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        try
        {
            kit.Name(project, "project");
            kit.Name(tag, "tag");
            kit.Name(other, "other project");
            kit.Name(linkedProject, "linked project");
            kit.Name(linkedTag, "linked tag");
            kit.Name(missing, "missing row");
            kit.Name(trackRow, "tracked row");
            kit.Name(account, "account");
            kit.Name(sensor, "sensor");
            kit.Name(member, "member");
            kit.Name(memberOid, "member object id");
            kit.Name(memberRole, "member role");
            kit.Name(bare, "member with no role");
            kit.Name(bareOid, "member with no role object id");
            kit.Name(other2, "member without the privileges");
            kit.Name(other2Oid, "member without the privileges object id");
            kit.Name(other2Role, "member without the privileges role");
            kit.Name(Fixed(306), "batch row");
            kit.Name(NonMember, "non-member object id");
            kit.Name(run, "migration run");
            await kit.Admin.CreateAsync(new Entity(TestEntities.Project, project) { ["pb_name"] = "f6b2 fault project" });
            await kit.Admin.CreateAsync(new Entity(TestEntities.Tag, tag) { ["new_name"] = "f6b2 fault tag" });
            await kit.Admin.CreateAsync(new Entity(TestEntities.Project, other) { ["pb_name"] = "f6b2 fault other" });
            await kit.Admin.CreateAsync(new Entity(TestEntities.Project, linkedProject) { ["pb_name"] = "f6b2 fault linked project" });
            await kit.Admin.CreateAsync(new Entity(TestEntities.Tag, linkedTag) { ["new_name"] = "f6b2 fault linked tag" });
            await kit.Admin.CreateAsync(new Entity(Track, trackRow) { ["new_name"] = "f6b2 fault tracked" });
            await kit.Admin.CreateAsync(new Entity("account", account) { ["name"] = "f6b2 fault account" });
            await kit.Admin.CreateAsync(new Entity(Sensor, sensor) { ["new_name"] = "f6b2 fault sensor", ["partitionid"] = "f6b2-p" });
            var link = new AssociateRequest
            {
                Target = new EntityReference(TestEntities.Project, linkedProject), Relationship = new Relationship(TestEntities.ProjectTag),
                RelatedEntities = [new EntityReference(TestEntities.Tag, linkedTag)],
            };
            await kit.Admin.ExecuteAsync(link);
            await UserAsync(kit, member, memberOid, "f6b2 fault member");
            await RoleAsync(kit, memberRole, "f6b2 fault member role",
                ("prvReadpb_Project", DepthMask.Global), ("prvWritepb_Project", DepthMask.Global), ("prvAppendpb_Project", DepthMask.Global),
                ("prvAppendTopb_Project", DepthMask.Global), ("prvReadnew_tag", DepthMask.Global), ("prvWritenew_tag", DepthMask.Global),
                ("prvAppendnew_tag", DepthMask.Global), ("prvAppendTonew_tag", DepthMask.Global), ("prvRead" + Track, DepthMask.Global));
            await TestSql.ExecAsync(kit.ConnectionString,
                "INSERT INTO data.systemuserroles (systemuserrolesid, systemuserid, roleid, createdon, modifiedon, statecode, statuscode) VALUES (NEWID(), @u, @r, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)",
                ("@u", member), ("@r", memberRole));
            await UserAsync(kit, bare, bareOid, "f6b2 fault bare member");
            await UserAsync(kit, other2, other2Oid, "f6b2 fault other member");
            await RoleAsync(kit, other2Role, "f6b2 fault other member role", ("prvReadAccount", DepthMask.Basic));
            await TestSql.ExecAsync(kit.ConnectionString,
                "INSERT INTO data.systemuserroles (systemuserrolesid, systemuserid, roleid, createdon, modifiedon, statecode, statuscode) VALUES (NEWID(), @u, @r, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)",
                ("@u", other2), ("@r", other2Role));
            kit.Cache.Invalidate();
            var set = TrackSet(kit);
            const string Malformed = """{"@odata.id":""";

            dump.Section("http");
            foreach (var (who, objectId) in new[]
                     {
                         ("the administrator", fx.AdminObjectId), ("a member with the privileges", memberOid),
                         ("a member without the privileges", other2Oid), ("a member with no role", bareOid), ("the non-member", NonMember),
                     })
            {
                dump.Text.Append("=== as ").Append(who).Append(" ===\n");
                Task Case(string label, HttpMethod method, string path, string? body = null, (string, string)[]? headers = null) =>
                    dump.CaseAsync(label, method, path, body, headers, objectId: objectId, caller: who);
                var refPath = $"{TestEntities.ProjectSet}({project})/{TestEntities.ProjectTag}/$ref";
                await Case("a malformed body, an unknown entity set", HttpMethod.Post, $"nosuchsets({project})/{TestEntities.ProjectTag}/$ref", Malformed);
                await Case("a malformed body, a known entity set", HttpMethod.Post, refPath, Malformed);
                await Case("an unknown navigation, a reference of the wrong table", HttpMethod.Post, $"{TestEntities.ProjectSet}({project})/new_f6b2nosuch/$ref",
                    RefBody(TestEntities.ProjectSet, other));
                await Case("an unknown navigation, a reference of the right table", HttpMethod.Post, $"{TestEntities.ProjectSet}({project})/new_f6b2nosuch/$ref",
                    RefBody(TestEntities.TagSet, tag));
                await Case("a known navigation, a reference of the wrong table", HttpMethod.Post, refPath, RefBody(TestEntities.ProjectSet, other));
                await Case("a related record that does not exist", HttpMethod.Post, refPath, RefBody(TestEntities.TagSet, missing));
                await Case("a related record that exists", HttpMethod.Post, refPath, RefBody(TestEntities.TagSet, tag));
                dump.Text.Append(await TagLinksAsync(kit, project, tag));
                await ForgetTagLinkAsync(kit, project, tag);
                await Case("associating a pair already linked", HttpMethod.Post, $"{TestEntities.ProjectSet}({linkedProject})/{TestEntities.ProjectTag}/$ref",
                    RefBody(TestEntities.TagSet, linkedTag));
                await Case("disassociating a pair not linked", HttpMethod.Delete, $"{TestEntities.ProjectSet}({project})/{TestEntities.ProjectTag}({tag})/$ref");
                await Case("disassociating a linked pair", HttpMethod.Delete, $"{TestEntities.ProjectSet}({linkedProject})/{TestEntities.ProjectTag}({linkedTag})/$ref");
                dump.Text.Append(await TagLinksAsync(kit, linkedProject, linkedTag));
                await ForgetTagLinkAsync(kit, linkedProject, linkedTag);
                await kit.Admin.ExecuteAsync(link);
                await Case("an untracked table with a refused option", HttpMethod.Get, $"{TestEntities.ProjectSet}?$select=pb_name&$filter=pb_name eq 'x'",
                    headers: [("Prefer", TrackChanges)]);
                await Case("a tracked table with a refused option", HttpMethod.Get, $"{set}?$select=new_name&$filter=new_name eq 'x'", headers: [("Prefer", TrackChanges)]);
                await Case("a first sync", HttpMethod.Get, $"{set}?$select=new_name", headers: [("Prefer", TrackChanges)]);
                await Case("an empty $deltatoken", HttpMethod.Get, $"{set}?$select=new_name&$deltatoken=");
                await Case("a doubled $deltatoken", HttpMethod.Get, $"{set}?$select=new_name&$deltatoken=garbage&$deltatoken=garbage");
                await Case("a page size out of range, an invalid skip token", HttpMethod.Get, $"{set}?$select=new_name&$skiptoken=garbage",
                    headers: [("Prefer", TrackChanges + ",odata.maxpagesize=0")]);
                await Case("a page size in range, an invalid skip token", HttpMethod.Get, $"{set}?$select=new_name&$skiptoken=garbage",
                    headers: [("Prefer", TrackChanges + ",odata.maxpagesize=1")]);
                await Case("an expired token", HttpMethod.Get, $"{set}?$select=new_name&$deltatoken={Uri.EscapeDataString("1!2026-01-01 00:00:00")}");
                await Case("a token that does not parse", HttpMethod.Get, $"{set}?$select=new_name&$deltatoken=garbage");
                await Case("/$count of an expired token", HttpMethod.Get, $"{set}/$count?$deltatoken={Uri.EscapeDataString("1!2026-01-01 00:00:00")}");
                await Case("/$count of a token that does not parse", HttpMethod.Get, $"{set}/$count?$deltatoken=garbage");
            }

            dump.Section("batch");
            const string Batch = "batch_f6b2", ChangeSet = "changeset_f6b2";
            static string Part(string method, string url, string json, string contentId) =>
                "Content-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n" + $"Content-ID: {contentId}\r\n\r\n" +
                $"{method} {url} HTTP/1.1\r\nContent-Type: application/json; type=entry\r\n\r\n{json}\r\n";
            string BatchOf(params string[] parts) =>
                $"--{Batch}\r\nContent-Type: multipart/mixed; boundary={ChangeSet}\r\n\r\n"
                + string.Concat(parts.Select(p => $"--{ChangeSet}\r\n" + p)) + $"--{ChangeSet}--\r\n--{Batch}--\r\n";
            var batchType = $"multipart/mixed; boundary=\"{Batch}\"";
            await dump.CaseAsync("a change set: a $ref POST, then a POST with an invalid value", HttpMethod.Post, "$batch",
                BatchOf(Part("POST", $"{Api}{TestEntities.ProjectSet}({project})/{TestEntities.ProjectTag}/$ref", RefBody(TestEntities.TagSet, tag), "1"),
                    Part("POST", Api + TestEntities.ProjectSet, $$"""{"{{TestEntities.Project}}id":"{{Fixed(306)}}","pb_count":"x"}""", "2")),
                contentType: batchType);
            dump.Text.Append(await TagLinksAsync(kit, project, tag));
            await ForgetTagLinkAsync(kit, project, tag);
            async Task<string> SensorLookup()
            {
                try
                {
                    var response = await kit.Admin.ExecuteAsync(new RetrieveRequest
                    {
                        Target = new EntityReference(Sensor, new KeyAttributeCollection { { SensorId, sensor }, { "partitionid", "f6b2-p" } }),
                        ColumnSet = new ColumnSet("new_accountid"),
                    });
                    return CoreDump.ValueText("stored " + Sensor, ((Entity)response.Results["Entity"]).Attributes.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Value), fixedDates: true);
                }
                catch (Exception ex)
                {
                    return "stored " + Sensor + ": " + FaultText(Unwrap(ex)) + "\n";
                }
            }
            var sensorRef = $"accounts({account})/{AccountToSensor}/$ref";
            await dump.CaseAsync($"a change set: a $ref POST on {AccountToSensor}", HttpMethod.Post, "$batch",
                BatchOf(Part("POST", Api + sensorRef, RefBody(kit.Store.GetTable(Sensor)!.EntitySetName!, sensor), "1")), contentType: batchType);
            dump.Text.Append(await SensorLookup());
            await kit.ExecAsync($"UPDATE data.{Sensor} SET new_accountid = NULL WHERE {SensorId} = '{sensor}'");
            dump.Text.Append("lookup cleared\n").Append(await SensorLookup());
            await dump.CaseAsync($"the same $ref POST on {AccountToSensor} alone", HttpMethod.Post, sensorRef, RefBody(kit.Store.GetTable(Sensor)!.EntitySetName!, sensor));
            dump.Text.Append(await SensorLookup());

            dump.Section("organization service");
            AssociateRequest Associate() => new()
            {
                Target = new EntityReference(TestEntities.Project, project), Relationship = new Relationship(TestEntities.ProjectTag),
                RelatedEntities = [new EntityReference(TestEntities.Tag, tag)],
            };
            DisassociateRequest Disassociate() => new()
            {
                Target = new EntityReference(TestEntities.Project, project), Relationship = new Relationship(TestEntities.ProjectTag),
                RelatedEntities = [new EntityReference(TestEntities.Tag, tag)],
            };
            AssociateRequest AssociateSensor() => new()
            {
                Target = new EntityReference("account", account), Relationship = new Relationship(AccountToSensor),
                RelatedEntities = [new EntityReference(Sensor, sensor)],
            };
            RetrieveEntityChangesRequest RetrieveChanges() => new()
            {
                EntityName = Track, Columns = new ColumnSet("new_name"), PageInfo = new PagingInfo { Count = 50, PageNumber = 1 },
            };
            async Task OutcomeAsync(string name, OrganizationService service, OrganizationRequest request)
            {
                string outcome;
                try
                {
                    outcome = "OK " + Short(await service.ExecuteAsync(request));
                }
                catch (Exception ex)
                {
                    outcome = FaultText(Unwrap(ex));
                }
                dump.Text.Append(name).Append(": ").Append(outcome).Append('\n');
            }
            await kit.ExecAsync($"UPDATE data.{Sensor} SET new_accountid = NULL WHERE {SensorId} = '{sensor}'");
            dump.Text.Append("=== under the migration lock ===\n");
            var migrationLock = new MigrationLock();
            migrationLock.Set(run);
            var locked = LockedService(kit, migrationLock);
            await OutcomeAsync("Associate", locked, Associate());
            await OutcomeAsync("Disassociate", locked, Disassociate());
            await OutcomeAsync("RetrieveEntityChanges", locked, RetrieveChanges());
            dump.Text.Append(await TagLinksAsync(kit, project, tag));
            dump.Text.Append("=== in a change set ===\n");
            var (inSet, changeSet) = TestServices.NewOrganizationServiceInChangeSet(kit.Services, fx.AdminObjectId);
            try
            {
                await changeSet.BeginAsync(CancellationToken.None);
                await OutcomeAsync("Associate", inSet, Associate());
                await OutcomeAsync("RetrieveEntityChanges", inSet, RetrieveChanges());
                await OutcomeAsync($"Associate on {AccountToSensor}", inSet, AssociateSensor());
                await OutcomeAsync("Disassociate", inSet, Disassociate());
            }
            finally
            {
                await changeSet.DisposeAsync();
            }
            dump.Text.Append("after the change set, not committed:\n");
            dump.Text.Append(await TagLinksAsync(kit, project, tag));
            dump.Text.Append(await SensorLookup());
        }
        finally
        {
            await CleanAsync();
        }
        CoreDump.AssertGolden("faults.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Faults_are_todays));
    }

    /// <summary>
    /// An organization service of the administrator on the host's services, as <see cref="TestServices.NewOrganizationService"/> makes
    /// one, holding <paramref name="migrationLock"/> (the lock <c>MigrationLockTests</c> loads into a host, set here on an instance of
    /// its own, so the shared organization is never locked).
    /// </summary>
    private OrganizationService LockedService(CoreScenarioKit kit, MigrationLock migrationLock)
    {
        var sp = kit.Services;
        var (ops, executor) = TestServices.NewCore(sp);
        var factory = sp.GetRequiredService<IDbConnectionFactory>();
        var importer = TestServices.NewImporter(sp, ops, executor);
        return new OrganizationService(factory,
            new CallerResolver(factory, new TestServices.StubUser(fx.AdminObjectId), sp.GetRequiredService<SecurityCache>()), ops, executor,
            sp.GetRequiredService<MetadataOperations>(), importer, TestServices.NewExporter(sp),
            sp.GetRequiredService<AuditMessages>(), sp.GetRequiredService<FieldSecurity>(), sp.GetRequiredService<AutoNumberMessages>(),
            TestServices.NewUninstaller(sp, ops, importer), TestServices.NewPromoter(sp, ops, importer), sp.GetRequiredService<AccessMessages>(),
            migrationLock: migrationLock);
    }

    /// <summary>The answer of a call in one line: the response's name and results by name (a change page by its items).</summary>
    private static string Short(object? value) => value switch
    {
        null => "null",
        OrganizationResponse r => r.GetType().Name + "|" + r.ResponseName + string.Concat(r.Results.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => " " + p.Key + "=" + Short(p.Value))),
        BusinessEntityChanges c => "BusinessEntityChanges(DataToken=" + (c.DataToken ?? "null") + " MoreRecords=" + (c.MoreRecords ? "true" : "false") + " "
                                   + string.Join(" ", c.Changes.Select(i => i switch
                                   {
                                       NewOrUpdatedItem u => "NewOrUpdated(" + u.NewOrUpdatedEntity?.Id.ToString("D") + ")",
                                       RemovedOrDeletedItem d => "RemovedOrDeleted(" + d.RemovedItem?.Id.ToString("D") + ")",
                                       _ => i.GetType().Name,
                                   })) + ")",
        _ => value.GetType().Name,
    };

    // ==== Pages_are_todays =========================================================================================================

    /// <summary>
    /// Review Focus 4 (<c>pages.txt</c>): change pages outside the plain cases, each a delta read from a token taken before the case's
    /// changes: a row with the secured <c>new_secret</c> as the administrator and as a reader with Global read and no field
    /// permission; <c>$select</c> naming a hidden column and an unknown one; a row created and deleted between two tokens; rows whose
    /// <c>new_name</c> is null (as both callers); <c>Prefer: odata.include-annotations="*"</c>; <c>$count=true</c> on a delta, also with
    /// <c>Prefer: odata.maxpagesize=1</c>.
    /// </summary>
    [Fact]
    public async Task Pages_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var (reader, readerOid, readerRole) = (Fixed(420), Fixed(421), Fixed(422));
        var rows = Enumerable.Range(400, 20).Select(Fixed).ToList();
        Task CleanAsync() => StepsAsync(() => ForgetPrincipalsAsync(kit, [reader], [readerRole], []), () => ForgetRowsAsync(kit, rows));
        await CleanAsync();
        await ForgetTrackRangeAsync(kit);
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        try
        {
            for (var n = 400; n < 420; n++) kit.Name(Fixed(n), "row " + I(n));
            kit.Name(reader, "reader");
            kit.Name(readerOid, "reader object id");
            kit.Name(readerRole, "reader role");
            await UserAsync(kit, reader, readerOid, "f6b2 page reader");
            await RoleAsync(kit, readerRole, "f6b2 page reader role", ("prvRead" + Track, DepthMask.Global));
            await TestSql.ExecAsync(kit.ConnectionString,
                "INSERT INTO data.systemuserroles (systemuserrolesid, systemuserid, roleid, createdon, modifiedon, statecode, statuscode) VALUES (NEWID(), @u, @r, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)",
                ("@u", reader), ("@r", readerRole));
            kit.Cache.Invalidate();
            var set = TrackSet(kit);
            const string Reader = "a reader with Global read and no field permission";

            dump.Section("a secured column");
            var token = await TokenAsync(kit, client);
            await kit.Admin.CreateAsync(new Entity(Track, Fixed(401)) { ["new_name"] = "f6b2 page secret", ["new_secret"] = "s1" });
            var path = $"{set}?$select=new_name,new_secret&$deltatoken={token}";
            await dump.CaseAsync("$select=new_name,new_secret", HttpMethod.Get, path, caller: "the administrator");
            await dump.CaseAsync("$select=new_name,new_secret", HttpMethod.Get, path, objectId: readerOid, caller: Reader);
            await dump.CaseAsync("$select=new_name,new_secret, Prefer: odata.include-annotations=\"*\"", HttpMethod.Get, path,
                headers: [("Prefer", "odata.include-annotations=\"*\"")], objectId: readerOid, caller: Reader);
            await ForgetRowsAsync(kit, rows);

            dump.Section("$select naming a hidden column");
            await dump.CaseAsync("the party list column to of email", HttpMethod.Get, "emails?$select=subject,to", headers: [("Prefer", TrackChanges)]);
            await dump.CaseAsync("a column new_f6b2track does not have", HttpMethod.Get, $"{set}?$select=new_name,new_f6b2nosuch", headers: [("Prefer", TrackChanges)]);

            dump.Section("a row created and deleted between two tokens");
            token = await TokenAsync(kit, client);
            await kit.Admin.CreateAsync(new Entity(Track, Fixed(402)) { ["new_name"] = "f6b2 page created and deleted" });
            await kit.Admin.DeleteAsync(Track, Fixed(402));
            await dump.CaseAsync("the delta", HttpMethod.Get, $"{set}?$select=new_name&$deltatoken={token}");
            await ForgetRowsAsync(kit, rows);

            dump.Section("rows whose new_name is null");
            token = await TokenAsync(kit, client);
            await kit.Admin.CreateAsync(new Entity(Track, Fixed(403)) { ["new_text"] = "f6b2 page no name" });
            await kit.Admin.CreateAsync(new Entity(Track, Fixed(404)) { ["new_text"] = "f6b2 page no name either", ["new_secret"] = "s2" });
            path = $"{set}?$select=new_name,new_text,new_secret&$deltatoken={token}";
            await dump.CaseAsync("the delta", HttpMethod.Get, path, caller: "the administrator");
            await dump.CaseAsync("the delta", HttpMethod.Get, path, objectId: readerOid, caller: Reader);
            await ForgetRowsAsync(kit, rows);

            dump.Section("formatted values");
            token = await TokenAsync(kit, client);
            await kit.Admin.CreateAsync(new Entity(Track, Fixed(405)) { ["new_name"] = "f6b2 page formatted" });
            await dump.CaseAsync("Prefer: odata.include-annotations=\"*\"", HttpMethod.Get, $"{set}?$select=new_name,statecode,createdon&$deltatoken={token}",
                headers: [("Prefer", "odata.include-annotations=\"*\"")]);
            await dump.CaseAsync("Prefer: odata.include-annotations=\"*\", a first sync", HttpMethod.Get, $"{set}?$select=new_name,statecode",
                headers: [("Prefer", TrackChanges + ",odata.include-annotations=\"*\"")]);
            await ForgetRowsAsync(kit, rows);

            dump.Section("$count=true");
            await kit.Admin.CreateAsync(new Entity(Track, Fixed(406)) { ["new_name"] = "f6b2 page count 1" });
            token = await TokenAsync(kit, client);
            await kit.Admin.CreateAsync(new Entity(Track, Fixed(407)) { ["new_name"] = "f6b2 page count 2" });
            await kit.Admin.DeleteAsync(Track, Fixed(406));
            await dump.CaseAsync("$count=true on a delta", HttpMethod.Get, $"{set}?$select=new_name&$count=true&$deltatoken={token}");
            var (_, first) = await dump.CaseAsync("$count=true on a delta, Prefer: odata.maxpagesize=1", HttpMethod.Get,
                $"{set}?$select=new_name&$count=true&$deltatoken={token}", headers: [("Prefer", "odata.maxpagesize=1")]);
            if (JsonNode.Parse(first)?["@odata.nextLink"]?.GetValue<string>() is { } next)
                await dump.CaseAsync("the next link", HttpMethod.Get, PathOf(next), headers: [("Prefer", "odata.maxpagesize=1")]);
            else dump.Text.Append("(no next link)\n");
            await dump.CaseAsync("$count=true on a first sync", HttpMethod.Get, $"{set}?$select=new_name&$count=true", headers: [("Prefer", TrackChanges)]);
        }
        finally
        {
            await CleanAsync();
        }
        CoreDump.AssertGolden("pages.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Pages_are_todays));
    }

    // ==== Task 3: the $ref routes on the door ======================================================================================

    /// <summary>
    /// Tasks 3 and 4: no member of <see cref="Xrmd.WebApi.RefController"/> or of the internal <c>DeltaQuery</c>, public or not, nor of
    /// their nested types (compiler-made ones
    /// included: the closures and the state machines of its async members, whose fields hold their locals), names a type of an SDK
    /// namespace (<c>Microsoft.Xrm.Sdk*</c>, <c>Microsoft.Crm.Sdk*</c>) as a parameter, return, field, property or local variable type,
    /// tuple and generic arguments, arrays and by-ref types included. The one exception is <c>DeltaQuery.PageOf</c>, the SDK shim
    /// declared alone in <c>Sdk/DeltaQuery.Sdk.cs</c> (<c>WebApiRelationModelTests.Delta_shim_declares_only_its_page_reader</c>), which
    /// reads a page a step left with no model twin.
    /// </summary>
    [Fact]
    public void Ref_and_delta_routes_name_no_sdk_type()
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

        foreach (var route in new[] { typeof(Xrmd.WebApi.RefController), DeltaQueryType })
        {
            var types = Nested(route).ToList();
            types.Should().Contain(t => t.Name.Contains("d__", StringComparison.Ordinal), "the async members' state machines of {0} are walked too", route.Name);
            var found = new List<string>();
            var members = 0;
            foreach (var type in types)
                foreach (var member in type.GetMembers(Declared))
                {
                    members++;
                    if (type == DeltaQueryType && member.Name == "PageOf") continue;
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
            members.Should().BeGreaterThan(20, "every member of {0} is walked", route.Name);
            found.Distinct().Should().BeEmpty("the routes of {0} run on the model door and the model records", route.Name);
        }
    }

    /// <summary>The internal <c>DeltaQuery</c> of the Web API (its internals are not visible to this assembly).</summary>
    private static Type DeltaQueryType =>
        typeof(Xrmd.WebApi.ODataJson).Assembly.GetType("Xrmd.WebApi.DeltaQuery") ?? throw new InvalidOperationException("Xrmd.WebApi.DeltaQuery not found");

    /// <summary>
    /// Tasks 3 and 4: the names of <c>RefController.DoorMessage</c> and <c>DeltaQuery.DoorMessage</c>, the only names their
    /// <c>DoorRequest</c> gives a model request (see <c>WebApiRelationModelTests.Ref_and_delta_routes_build_only_door_requests</c>), are
    /// names the organization service's model door takes: each request is taken past the door's name filter and stops at its first
    /// parameter check (a 400 naming the missing parameter), so no <c>$ref</c> or delta route can be answered with the door's
    /// <see cref="NotSupportedException"/>.
    /// </summary>
    [Fact]
    public async Task Ref_and_delta_routes_send_only_door_messages()
    {
        var routes = new (Type Route, string[] Names, string FirstParameter)[]
        {
            (typeof(Xrmd.WebApi.RefController), ["Associate", "Disassociate"], "Target"),
            (DeltaQueryType, ["RetrieveEntityChanges"], "EntityName"),
        };
        var service = TestServices.NewOrganizationService(fx.App.Services, fx.AdminObjectId);
        foreach (var (route, expected, first) in routes)
        {
            var enumType = route.GetNestedType("DoorMessage", System.Reflection.BindingFlags.NonPublic);
            enumType.Should().NotBeNull("the routes of {0} name their door messages in one enum", route.Name);
            enumType!.IsEnum.Should().BeTrue();
            var names = Enum.GetNames(enumType);
            names.Should().BeEquivalentTo(expected, "the routes of {0} send these through ExecuteAsync(Request)", route.Name);

            foreach (var name in names)
            {
                var call = () => service.ExecuteAsync(new Xrmd.Model.Messages.Request { Name = name });
                var fault = (await call.Should().ThrowExactlyAsync<Xrmd.Core.Errors.XrmdFaultException>(name)).Which;
                fault.HttpStatus.Should().Be(400, "the door took '{0}' and stopped at its first parameter check", name);
                fault.Message.Should().StartWith($"Required parameter '{first}' of request '{name}' is missing", "the door took '{0}'", name);
            }
        }
    }
}
