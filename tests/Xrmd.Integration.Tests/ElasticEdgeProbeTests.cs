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
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Core.Elastic;
using Xrmd.Core.Errors;
using Xrmd.Host;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using static Xrmd.Integration.Tests.SecurityTestHelper;
using static Xrmd.Integration.Tests.TestHelpers;
using ModelRecord = Xrmd.Model.Records.Record;
using ModelRequest = Xrmd.Model.Messages.Request;
using RecordReference = Xrmd.Model.Records.RecordReference;
using TableDefinition = Xrmd.Model.Metadata.TableDefinition;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2e4d1, Task 1: the probes of the elastic row rules (keys, write rules, partitions, lookups, queries, the time to live sweep, the
/// per-stage commit and what steps and webhooks see), written on the code before <c>ElasticRecordKey</c>, <c>ElasticWriteRules</c>,
/// <c>ElasticRecords</c>, <c>ElasticQueryRules</c>, <c>ElasticTtl</c> and <c>ElasticStages</c> move from the SDK types onto the model;
/// Tasks 2 to 4 keep them green and unchanged. Each test runs on the shared organization with three fixed tables made once
/// (<c>new_ed1sensor</c>, <c>new_ed1log</c>, <c>new_ed1reading</c>, never deleted) and fixed ids for the rows it creates
/// (<see cref="Fixed"/>, each test its own hundred; every row of the three tables with one of them is deleted at the start and before
/// each case). The goldens are under <c>tests/fixtures/elastic-edge-golden/</c>: written once, never rewritten (see its README).
/// </summary>
[Collection("xrmd")]
public sealed class ElasticEdgeProbeTests(XrmdFixture fx)
{
    private const string Golden = "elastic-edge-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Sensor = "new_ed1sensor", Log = "new_ed1log", Reading = "new_ed1reading";
    private const string SensorId = "new_ed1sensorid", LogId = "new_ed1logid", ReadingId = "new_ed1readingid";
    private const string Pid = "partitionid", Ttl = "ttlinseconds", SessionToken = "x-ms-session-token", PartitionParameter = "partitionId";
    private const string SensorLookup = "new_sensorid", SensorPid = "new_sensoridpid", AccountLookup = "new_accountid";
    private const string AccountToSensor = "new_account_new_ed1sensor", SensorToReading = "new_ed1sensor_new_ed1reading";
    private const string User = "systemuser";

    private static readonly SemaphoreSlim TablesLock = new(1, 1);
    private static readonly Regex SessionTokenPattern = new("^0:[0-9]+$");
    private static readonly Regex ETagPattern = new("^W/\"[0-9]+\"$");
    private static readonly Regex IsoDate = new(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?");
    private static readonly Regex PluginToken = new("@obj[0-9a-f]{8}-[0-9]+");
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A fixed id: <c>d0d0d0d0-0000-4000-8000-0000000d1{n:D3}</c> (keys 1xx, writes 2xx, rows 3xx, lookups 4xx, queries 5xx, ttl 6xx, steps 7xx).</summary>
    private static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-0000000d1{n:D3}"));

    /// <summary>The hundred fixed ids of a test (<paramref name="hundred"/> 1 to 7).</summary>
    private static List<Guid> Hundred(int hundred) => [.. Enumerable.Range(hundred * 100, 100).Select(Fixed)];

    // ---- the fixture tables -------------------------------------------------------------------------------------------------

    /// <summary>
    /// The three tables, made once if absent (names fixed, never deleted): <c>new_ed1sensor</c> (elastic, user-owned, audited and change
    /// tracked: <c>new_name</c>, <c>new_value</c> Integer, <c>new_payload</c> String with <c>FormatName.Json</c> (4000),
    /// <c>new_notes</c> Memo (4000), the lookup <c>new_accountid</c> to <c>account</c>); <c>new_ed1log</c> (elastic, organization-owned,
    /// audited and change tracked: <c>new_name</c>, <c>new_value</c>); <c>new_ed1reading</c> (standard: <c>new_name</c>, the lookup
    /// <c>new_sensorid</c> to <c>new_ed1sensor</c>, which gets <c>new_sensoridpid</c>).
    /// </summary>
    internal static async Task EnsureTablesAsync(CoreScenarioKit kit)
    {
        await TablesLock.WaitAsync();
        try
        {
            var admin = kit.Admin;
            bool Has(string table, string column) =>
                kit.Store.GetTable(table)?.Attributes?.Any(a => a.LogicalName == column) == true;
            Task Column(string table, AttributeMetadata column) =>
                admin.ExecuteAsync(new CreateAttributeRequest { EntityName = table, Attribute = column });
            async Task TableAsync(string name, string display, bool elastic, OwnershipTypes ownership)
            {
                if (kit.Store.GetTable(name) is not null) return;
                var entity = TestHelpers.Entity(name, name, display);
                entity.OwnershipType = ownership;
                if (elastic)
                {
                    entity.TableType = ElasticTables.TableTypeElastic;
                    entity.IsAuditEnabled = new BooleanManagedProperty(true);
                }
                await admin.ExecuteAsync(new CreateEntityRequest
                {
                    Entity = entity,
                    PrimaryAttribute = new StringAttributeMetadata
                    {
                        LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = Label("Name"),
                        RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                    },
                });
                if (elastic) await admin.ExecuteAsync(new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = name, ChangeTrackingEnabled = true } });
            }

            await TableAsync(Sensor, "Ed1 sensor", elastic: true, OwnershipTypes.UserOwned);
            if (!Has(Sensor, "new_value"))
                await Column(Sensor, new IntegerAttributeMetadata { LogicalName = "new_value", SchemaName = "new_Value", DisplayName = Label("Value") });
            if (!Has(Sensor, "new_payload"))
                await Column(Sensor, new StringAttributeMetadata
                {
                    LogicalName = "new_payload", SchemaName = "new_Payload", DisplayName = Label("Payload"), MaxLength = 4000, FormatName = StringFormatName.Json,
                });
            if (!Has(Sensor, "new_notes"))
                await Column(Sensor, new MemoAttributeMetadata { LogicalName = "new_notes", SchemaName = "new_Notes", DisplayName = Label("Notes"), MaxLength = 4000 });
            if (!Has(Sensor, AccountLookup))
                await admin.ExecuteAsync(new CreateOneToManyRequest
                {
                    OneToManyRelationship = new OneToManyRelationshipMetadata
                    {
                        SchemaName = AccountToSensor, ReferencedEntity = "account", ReferencingEntity = Sensor,
                    },
                    Lookup = new LookupAttributeMetadata { LogicalName = AccountLookup, SchemaName = AccountLookup, DisplayName = Label("Account") },
                });

            await TableAsync(Log, "Ed1 log", elastic: true, OwnershipTypes.OrganizationOwned);
            if (!Has(Log, "new_value"))
                await Column(Log, new IntegerAttributeMetadata { LogicalName = "new_value", SchemaName = "new_Value", DisplayName = Label("Value") });

            await TableAsync(Reading, "Ed1 reading", elastic: false, OwnershipTypes.UserOwned);
            if (!Has(Reading, SensorLookup))
                await admin.ExecuteAsync(new CreateOneToManyRequest
                {
                    OneToManyRelationship = new OneToManyRelationshipMetadata
                    {
                        SchemaName = SensorToReading, ReferencedEntity = Sensor, ReferencingEntity = Reading,
                    },
                    Lookup = new LookupAttributeMetadata { LogicalName = SensorLookup, SchemaName = SensorLookup, DisplayName = Label("Sensor") },
                });
        }
        finally
        {
            TablesLock.Release();
        }
    }

    /// <summary>
    /// Deletes every row of the three tables with one of <paramref name="ids"/> (readings naming one of them too), and the accounts and
    /// contacts with one of them (through the service, contacts first).
    /// </summary>
    internal static async Task ForgetRowsAsync(CoreScenarioKit kit, IEnumerable<Guid> ids)
    {
        var list = ids.ToList();
        var inList = string.Join(", ", list.Select(i => "'" + i.ToString("D") + "'"));
        await kit.ExecAsync($"DELETE FROM data.{Reading} WHERE {ReadingId} IN ({inList}) OR {SensorLookup} IN ({inList})");
        await kit.ExecAsync($"DELETE FROM data.{Sensor} WHERE {SensorId} IN ({inList})");
        // A row the time to live probe named 'poison' (a trigger may refuse its delete) is renamed first.
        await kit.ExecAsync($"UPDATE data.{Log} SET new_name = 'ed1-forgotten' WHERE {LogId} IN ({inList})");
        await kit.ExecAsync($"DELETE FROM data.{Log} WHERE {LogId} IN ({inList})");
        foreach (var table in new[] { "contact", "account" })
            foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {table}id FROM data.{table} WHERE {table}id IN ({inList})"))
                await kit.Admin.DeleteAsync(table, (Guid)row[0]!);
    }

    /// <summary>A user of the root business unit with the Basic User role and Read on <c>new_ed1sensor</c>.</summary>
    private async Task NewUserAsync(CoreScenarioKit kit, Guid id, string name)
    {
        await kit.Admin.CreateAsync(new Entity(User, id)
        {
            ["fullname"] = name, ["domainname"] = $"ed1.{Guid.NewGuid():N}@example.com", ["azureactivedirectoryobjectid"] = Guid.NewGuid(),
            ["businessunitid"] = new EntityReference("businessunit", await RootBusinessUnitAsync(fx)),
        });
        await AssignRoleAsync(fx, id, StandardRoles.BasicUser);
        await GrantAsync(fx, id, team: false, ("prvReadnew_ed1sensor", DepthMask.Global));
        kit.Cache.Invalidate();
    }

    /// <summary>Removes a user in SQL (a user cannot be deleted through the service) with its mailbox, queue, settings, roles and shares.</summary>
    private static async Task ForgetUserAsync(CoreScenarioKit kit, Guid id)
    {
        var cs = kit.ConnectionString;
        await TestSql.ExecAsync(cs, "DELETE FROM data.principalobjectaccess WHERE principalid = @u", ("@u", id));
        await TestSql.ExecAsync(cs, $"DELETE FROM data.{Sensor} WHERE ownerid = @u", ("@u", id));
        if (await TestSql.CountAsync(cs, "SELECT COUNT(*) FROM data.systemuser WHERE systemuserid = @u", ("@u", id)) == 0) return;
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
        kit.Cache.Invalidate();
    }

    /// <summary>
    /// Stops the host's time to live sweep (<see cref="ElasticTtlService"/>, every 60 seconds in the tests) until <see cref="ResumeSweepAsync"/>:
    /// a row of a probe that expires (a time to live of 1 second, a row made expired on purpose) is then deleted only by the probe.
    /// </summary>
    private static async Task<ElasticTtlService?> PauseSweepAsync(CoreScenarioKit kit)
    {
        var sweep = kit.Services.GetServices<IHostedService>().OfType<ElasticTtlService>().SingleOrDefault();
        if (sweep is not null) await sweep.StopAsync(default);
        return sweep;
    }

    private static Task ResumeSweepAsync(ElasticTtlService? sweep) => sweep?.StartAsync(default) ?? Task.CompletedTask;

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
    /// <see cref="PipelineCoreSdk"/> calls it) as the administrator, in a transaction of its own committed when the call succeeds and
    /// rolled back when it fails, with the nested delegate of the pipeline.
    /// </summary>
    private static async Task<(OrganizationResponse? Response, Exception? Fault)> ViaBoundaryAsync(CoreScenarioKit kit, OrganizationRequest request)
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

    private static IReadOnlyList<(string Name, PathRun Run)> Paths() =>
    [
        ("service", ViaServiceAsync),
        ("pipeline", ViaPipelineAsync),
        ("boundary", ViaBoundaryAsync),
    ];

    /// <summary>A request with the seam of <c>CoreOperations.MessageRequest</c> on: the outcome and the model requests the core saw.</summary>
    private static async Task<((OrganizationResponse? Response, Exception? Fault) Outcome, List<ModelRequest> Seen)> SeamAsync(PathRun run,
        CoreScenarioKit kit, OrganizationRequest request)
    {
        var seen = new List<ModelRequest>();
        CoreOperations.MessageRequest.Value = seen.Add;
        try
        {
            return (await run(kit, request), seen);
        }
        finally
        {
            CoreOperations.MessageRequest.Value = null;
        }
    }

    /// <summary>A Web API call as the administrator.</summary>
    private sealed record WebCall(HttpMethod Method, string Uri, JsonNode? Body = null);

    /// <summary>
    /// <c>webapi {case}: {status} {body}</c> (the body with its properties by name, ISO dates <c>{date}</c>, ETags <c>W/"{version}"</c>, a
    /// <c>value</c> array in the order of its masked text), then the session token header and <c>OData-EntityId</c>.
    /// </summary>
    private async Task<string> WebAsync(CoreScenarioKit kit, string name, WebCall call)
    {
        using var client = kit.CreateClient();
        using var request = new HttpRequestMessage(call.Method, Api + call.Uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, client.BaseAddress!.ToString()));
        if (call.Body is not null) request.Content = new StringContent(call.Body.ToJsonString(), Encoding.UTF8, "application/json");
        using var answer = await client.SendAsync(request);
        var text = await answer.Content.ReadAsStringAsync();
        string shown;
        if (text.Length == 0) shown = "(no body)";
        else
            try
            {
                var node = Sorted(JsonNode.Parse(text));
                if (node is JsonObject { } o && o["value"] is JsonArray rows)
                    o["value"] = new JsonArray([.. rows.Select(r => r?.DeepClone()).OrderBy(r => kit.Mask(r?.ToJsonString(Relaxed) ?? "null"), StringComparer.Ordinal)]);
                shown = node?.ToJsonString(Relaxed) ?? "null";
            }
            catch (JsonException)
            {
                shown = "(text) " + OneLine(text);
            }
        var line = new StringBuilder("webapi ").Append(name).Append(": ").Append(((int)answer.StatusCode).ToString(CultureInfo.InvariantCulture))
            .Append(' ').Append(shown).Append('\n');
        line.Append("  header ").Append(SessionToken).Append(": ")
            .Append(TokenText(answer.Headers.TryGetValues(SessionToken, out var tokens) ? tokens.Single() : null)).Append('\n');
        if (answer.Headers.TryGetValues("OData-EntityId", out var entityIds)) line.Append("  header OData-EntityId: ").Append(entityIds.Single()).Append('\n');
        return line.ToString();
    }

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
                return JsonValue.Create(ETagPattern.IsMatch(s) ? "W/\"{version}\"" : IsoDate.Replace(s, "{date}"));
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>The entity set of a table (from the cached metadata).</summary>
    private static string SetOf(CoreScenarioKit kit, string table) => kit.Store.GetTable(table)!.EntitySetName!;

    /// <summary>The key segment <c>({pk}={id},partitionid='{p}')</c>, or <c>({pk}={id})</c> without a partition.</summary>
    private static string KeySegment(string pk, Guid id, string? partition) =>
        partition is null ? $"({pk}={id:D})" : $"({pk}={id:D},{Pid}='{Uri.EscapeDataString(partition.Replace("'", "''", StringComparison.Ordinal))}')";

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

    private static string OneLine(string text) => text.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

    /// <summary><c>0:{version}</c> for a session token <c>0:</c> and digits, <c>none</c> for none, anything else as it is.</summary>
    private static string TokenText(object? value) => value switch
    {
        null => "none",
        string s when SessionTokenPattern.IsMatch(s) => "0:{version}",
        _ => "UNEXPECTED " + value,
    };

    private static string Indent(string text) =>
        string.Concat(text.Split('\n').Where(l => l.Length > 0).Select(l => "  " + l + "\n"));

    /// <summary>The response's results by name: the session token as <see cref="TokenText"/>, the others as <see cref="CoreDump.ValueText"/>.</summary>
    private static string ResultsText(OrganizationResponse? response)
    {
        if (response is null) return "";
        var text = new StringBuilder();
        foreach (var (key, value) in response.Results.OrderBy(p => p.Key, StringComparer.Ordinal))
            text.Append(key == SessionToken
                ? "  result " + key + ": " + TokenText(value) + "\n"
                : Indent(CoreDump.ValueText("result " + key, value, byName: true)));
        return text.ToString();
    }

    /// <summary>The caller's <c>Target</c> after the call (<see cref="CoreDump.ValueText"/>, attributes by name).</summary>
    private static string CallerText(OrganizationRequest request, string parameter = "Target") =>
        request.Parameters.TryGetValue(parameter, out var target) ? Indent(CoreDump.ValueText("caller " + parameter, target, byName: true)) : "";

    /// <summary>
    /// What the <c>CoreOperations.MessageRequest</c> seam saw: per model request its name and each parameter (by name) with its CLR type;
    /// a record or reference with its id, attribute names (in order) and key attributes (each with its CLR type and value); a string
    /// with its value. <c>not reached</c> when the call was refused before the core.
    /// </summary>
    private static string SeamText(List<ModelRequest> seen)
    {
        if (seen.Count == 0) return "  seam: not reached\n";
        var text = new StringBuilder();
        foreach (var request in seen)
            text.Append("  seam: ").Append(request.Name).Append('(')
                .Append(string.Join(", ", request.Parameters.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + ": " + Describe(p.Value)))).Append(")\n");
        return text.ToString();

        static string Keys(IDictionary<string, object?> keys) =>
            string.Join(", ", keys.Select(k => k.Key + ": " + (k.Value?.GetType().FullName ?? "null") + "=" + Short(k.Value)));
        static string Short(object? value) => value switch
        {
            null => "null",
            string s => CoreDump.Quote(s),
            Guid g => g.ToString("D"),
            RecordReference r => r.LogicalName + ":" + r.Id.ToString("D"),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "",
        };
        static string Describe(object? value) => value switch
        {
            null => "null",
            ModelRecord r => $"{r.GetType().FullName} {r.LogicalName} Id={r.Id:D} Attributes=[{string.Join(", ", r.Attributes.Keys)}] KeyAttributes=[{Keys(r.KeyAttributes)}]",
            RecordReference r => $"{r.GetType().FullName} {r.LogicalName} Id={r.Id:D} KeyAttributes=[{Keys(r.KeyAttributes)}]",
            string s => "System.String=" + CoreDump.Quote(s),
            _ => value.GetType().FullName ?? "?",
        };
    }

    /// <summary>
    /// The rows of <paramref name="sql"/>, one line each (<c>column=value</c>, in the select's order), in the order of their
    /// <see cref="CoreScenarioKit.Mask"/>; <c>--- {title}: no row ---</c> when there is none.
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
        if (rows.Count == 0) return "  --- " + title + ": no row ---\n";
        var text = new StringBuilder("  --- ").Append(title).Append(": ").Append(rows.Count.ToString(CultureInfo.InvariantCulture)).Append(" row(s) ---\n");
        foreach (var row in rows.OrderBy(kit.Mask, StringComparer.Ordinal).ThenBy(r => r, StringComparer.Ordinal)) text.Append("  ").Append(row).Append('\n');
        return text.ToString();
    }

    /// <summary>A stored value without its engine's CLR type (the goldens hold for both engines).</summary>
    private static string Cell(object? value) => value switch
    {
        null => "null",
        DateTime => "{date}",
        DateTimeOffset => "{date}",
        bool b => b ? "1" : "0",
        Guid g => g.ToString("D"),
        string s => CoreDump.Quote(s),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    private static string InList(IEnumerable<Guid> ids) => string.Join(", ", ids.Select(i => "'" + i.ToString("D") + "'"));

    /// <summary>The stored sensor rows of <paramref name="ids"/>: id, <c>partitionid</c>, <c>new_value</c>, owner.</summary>
    private static Task<string> SensorRowsAsync(CoreScenarioKit kit, params Guid[] ids) =>
        RowsAsync(kit, "stored " + Sensor, $"SELECT {SensorId}, {Pid}, new_value, ownerid FROM data.{Sensor} WHERE {SensorId} IN ({InList(ids)})");

    private static KeyAttributeCollection Keys(Guid id, string? partition)
    {
        var keys = new KeyAttributeCollection { { SensorId, id } };
        if (partition is not null) keys.Add(Pid, partition);
        return keys;
    }

    private static Entity NewSensor(Guid id, string? partition, int value = 1, string name = "ed1")
    {
        var row = new Entity(Sensor, id) { ["new_name"] = name, ["new_value"] = value };
        if (partition is not null) row[Pid] = partition;
        return row;
    }

    private static OrganizationRequest With(OrganizationRequest request, params (string Name, object? Value)[] parameters)
    {
        foreach (var (name, value) in parameters) request[name] = value;
        return request;
    }

    // ---- keys -----------------------------------------------------------------------------------------------------------------

    /// <summary>The ids of one path's cases: the row a case reads or writes, a new id, an id no row has.</summary>
    private sealed record KeyIds(Guid Row, Guid New, Guid Other, Guid Assignee, Guid Account);

    /// <param name="Partition">The partition the row is arranged in before the case (<c>null</c> none); no row when <paramref name="NoRow"/>.</param>
    private sealed record KeyCase(string Name, string? Partition, bool NoRow, Func<KeyIds, OrganizationRequest> Request, Func<KeyIds, WebCall>? Web);

    private static List<KeyCase> KeyCases(CoreScenarioKit kit)
    {
        const string P = "ed1-keys-1", P2 = "ed1-keys-2";
        var set = SetOf(kit, Sensor);
        string Key(Guid id, string? partition) => set + KeySegment(SensorId, id, partition);
        static Entity Keyed(KeyAttributeCollection keys, int value) => new(Sensor, keys) { ["new_value"] = value };
        static EntityReference Ref(KeyAttributeCollection keys) => new(Sensor, keys);
        static RetrieveRequest Retrieve(EntityReference target) => new() { Target = target, ColumnSet = new ColumnSet(Pid, "new_value") };
        static KeyAttributeCollection GuidText(Guid id, string partition) => new() { { SensorId, id.ToString("D") }, { Pid, partition } };
        const string Select = "?$select=partitionid,new_value";
        var created = new JsonObject { ["new_name"] = "ed1", ["new_value"] = 1 };
        JsonObject Body(Guid id, string? partition)
        {
            var body = (JsonObject)created.DeepClone();
            body[SensorId] = id.ToString("D");
            if (partition is not null) body[Pid] = partition;
            return body;
        }
        return
        [
            new("Create by key (pk and partitionid)", null, true,
                i => new CreateRequest { Target = new Entity(Sensor, Keys(i.New, P)) { ["new_name"] = "ed1", ["new_value"] = 1 } },
                i => new WebCall(HttpMethod.Post, set, Body(i.New, P))),
            new("Create by key (pk alone)", null, true,
                i => new CreateRequest { Target = new Entity(Sensor, Keys(i.New, null)) { ["new_name"] = "ed1", ["new_value"] = 1 } },
                i => new WebCall(HttpMethod.Post, set, Body(i.New, null))),
            new("Create by key (pk as a Guid string)", null, true,
                i => new CreateRequest { Target = new Entity(Sensor, GuidText(i.New, P)) { ["new_name"] = "ed1", ["new_value"] = 1 } }, null),
            new("Update by key (pk and partitionid)", P, false, i => new UpdateRequest { Target = Keyed(Keys(i.Row, P), 2) },
                i => new WebCall(HttpMethod.Patch, Key(i.Row, P), new JsonObject { ["new_value"] = 2 })),
            new("Update by key (pk alone)", null, false, i => new UpdateRequest { Target = Keyed(Keys(i.Row, null), 2) },
                i => new WebCall(HttpMethod.Patch, Key(i.Row, null), new JsonObject { ["new_value"] = 2 })),
            new("Update by key (pk as a Guid string)", P, false, i => new UpdateRequest { Target = Keyed(GuidText(i.Row, P), 2) },
                i => new WebCall(HttpMethod.Patch, $"{set}({SensorId}='{i.Row:D}',{Pid}='{P}')", new JsonObject { ["new_value"] = 2 })),
            new("Retrieve by key (pk and partitionid)", P, false, i => Retrieve(Ref(Keys(i.Row, P))),
                i => new WebCall(HttpMethod.Get, Key(i.Row, P) + Select)),
            new("Retrieve by key (pk alone)", null, false, i => Retrieve(Ref(Keys(i.Row, null))),
                i => new WebCall(HttpMethod.Get, Key(i.Row, null) + Select)),
            new("Retrieve by key (pk as a Guid string)", P, false, i => Retrieve(Ref(GuidText(i.Row, P))),
                i => new WebCall(HttpMethod.Get, $"{set}({SensorId}='{i.Row:D}',{Pid}='{P}')" + Select)),
            new("Delete by key (pk and partitionid)", P, false, i => new DeleteRequest { Target = Ref(Keys(i.Row, P)) },
                i => new WebCall(HttpMethod.Delete, Key(i.Row, P))),
            new("Delete by key (pk alone)", null, false, i => new DeleteRequest { Target = Ref(Keys(i.Row, null)) },
                i => new WebCall(HttpMethod.Delete, Key(i.Row, null))),
            new("Delete by key (pk as a Guid string)", P, false, i => new DeleteRequest { Target = Ref(GuidText(i.Row, P)) },
                i => new WebCall(HttpMethod.Delete, $"{set}({SensorId}='{i.Row:D}',{Pid}='{P}')")),
            new("Assign by key (pk and partitionid)", P, false,
                i => new AssignRequest { Target = Ref(Keys(i.Row, P)), Assignee = new EntityReference(User, i.Assignee) }, null),
            new("Assign by key (pk alone)", null, false,
                i => new AssignRequest { Target = Ref(Keys(i.Row, null)), Assignee = new EntityReference(User, i.Assignee) }, null),
            new("Assign by key (pk as a Guid string)", P, false,
                i => new AssignRequest { Target = Ref(GuidText(i.Row, P)), Assignee = new EntityReference(User, i.Assignee) }, null),
            // The controls: an Assign by id makes a real change (the owner moves to the assignee).
            new("Assign by id (row without a partition)", null, false,
                i => new AssignRequest { Target = new EntityReference(Sensor, i.Row), Assignee = new EntityReference(User, i.Assignee) }, null),
            new("Assign by id with the partitionId parameter", P, false,
                i => With(new AssignRequest { Target = new EntityReference(Sensor, i.Row), Assignee = new EntityReference(User, i.Assignee) }, (PartitionParameter, P)), null),

            // Review Focus 2: the refusals, each on a row arranged in P (a refusal leaves it as it was).
            new("key attributes on a standard table (record)", P, false,
                _ => new RetrieveRequest { Target = new EntityReference("account", new KeyAttributeCollection { { "accountnumber", "ed1" } }), ColumnSet = new ColumnSet("name") },
                _ => new WebCall(HttpMethod.Get, "accounts(accountnumber='ed1')?$select=name")),
            new("key attributes on a standard table (lookup value)", P, false,
                i => new CreateRequest
                {
                    Target = new Entity(Sensor, i.New)
                    {
                        ["new_name"] = "ed1", [Pid] = P, [AccountLookup] = new EntityReference("account", new KeyAttributeCollection { { "accountnumber", "ed1" } }),
                    },
                },
                i => new WebCall(HttpMethod.Post, set, new JsonObject
                {
                    [SensorId] = i.New.ToString("D"), ["new_name"] = "ed1", [Pid] = P, [AccountLookup + "@odata.bind"] = "/accounts(accountnumber='ed1')",
                })),
            new("unknown key attribute", P, false, _ => Retrieve(Ref(new KeyAttributeCollection { { "new_name", "ed1" } })),
                _ => new WebCall(HttpMethod.Get, $"{set}(new_name='ed1')" + Select)),
            new("two key attributes differing only in case", P, false,
                i => Retrieve(Ref(new KeyAttributeCollection { { SensorId, i.Row }, { Pid, P }, { "PartitionId", P } })),
                i => new WebCall(HttpMethod.Get, $"{set}({SensorId}={i.Row:D},{Pid}='{P}',PartitionId='{P}')" + Select)),
            new("key id an int", P, false, _ => Retrieve(Ref(new KeyAttributeCollection { { SensorId, 5 }, { Pid, P } })),
                _ => new WebCall(HttpMethod.Get, $"{set}({SensorId}=5,{Pid}='{P}')" + Select)),
            new("key id an EntityReference", P, false,
                i => Retrieve(Ref(new KeyAttributeCollection { { SensorId, new EntityReference(Sensor, i.Row) }, { Pid, P } })), null),
            new("ids differ: the id and the key", P, false,
                i => new UpdateRequest { Target = new Entity(Sensor, Keys(i.Row, P)) { Id = i.Other, ["new_value"] = 2 } }, null),
            new("ids differ: the id and the pk value", P, false,
                i => new UpdateRequest { Target = new Entity(Sensor, i.Row) { [SensorId] = i.Other, [Pid] = P, ["new_value"] = 2 } },
                i => new WebCall(HttpMethod.Patch, $"{set}({i.Row:D})", new JsonObject { [SensorId] = i.Other.ToString("D"), [Pid] = P, ["new_value"] = 2 })),
            new("ids differ: the key and the pk value", P, false,
                i => new UpdateRequest { Target = new Entity(Sensor, Keys(i.Row, P)) { [SensorId] = i.Other, ["new_value"] = 2 } },
                i => new WebCall(HttpMethod.Patch, Key(i.Row, P), new JsonObject { [SensorId] = i.Other.ToString("D"), ["new_value"] = 2 })),
            new("partition an int", P, false, i => Retrieve(Ref(new KeyAttributeCollection { { SensorId, i.Row }, { Pid, 5 } })),
                i => new WebCall(HttpMethod.Get, $"{set}({SensorId}={i.Row:D},{Pid}=5)" + Select)),
            new("partition empty", P, false, i => Retrieve(Ref(Keys(i.Row, ""))), i => new WebCall(HttpMethod.Get, Key(i.Row, "") + Select)),
            new("partition whitespace", P, false, i => Retrieve(Ref(Keys(i.Row, "  "))), i => new WebCall(HttpMethod.Get, Key(i.Row, "  ") + Select)),
            new("partition of 101 characters", P, false, i => Retrieve(Ref(Keys(i.Row, new string('x', 101)))),
                i => new WebCall(HttpMethod.Get, Key(i.Row, new string('x', 101)) + Select)),
            new("partition a/b", P, false, i => Retrieve(Ref(Keys(i.Row, "a/b"))), i => new WebCall(HttpMethod.Get, Key(i.Row, "a/b") + Select)),
            new("partition with a trailing space", P, false, i => Retrieve(Ref(Keys(i.Row, P + " "))),
                i => new WebCall(HttpMethod.Get, Key(i.Row, P + " ") + Select)),
            new("partitionId given twice in different cases", P, false,
                i => With(Retrieve(new EntityReference(Sensor, i.Row)), (PartitionParameter, P), ("PartitionId", P2)),
                i => new WebCall(HttpMethod.Get, $"{set}({i.Row:D}){Select}&partitionId={P}&PartitionId={P2}")),
            new("partitionId null", P, false, i => With(Retrieve(new EntityReference(Sensor, i.Row)), (PartitionParameter, null)), null),
            new("partitionId not a string", P, false, i => With(Retrieve(new EntityReference(Sensor, i.Row)), (PartitionParameter, 5)), null),
            new("partitionId on a standard table", P, false,
                i => With(new RetrieveRequest { Target = new EntityReference("account", i.Account), ColumnSet = new ColumnSet("name") }, (PartitionParameter, P)),
                i => new WebCall(HttpMethod.Get, $"accounts({i.Account:D})?$select=name&partitionId={P}")),
            new("key partition and partitionid value of a Create differ", null, true,
                i => new CreateRequest { Target = new Entity(Sensor, Keys(i.New, P)) { ["new_name"] = "ed1", [Pid] = P2 } }, null),
        ];
    }

    /// <summary>
    /// Review Focus 1 and 2 (<c>keys.txt</c>): Create, Update, Retrieve, Delete and Assign of <c>new_ed1sensor</c> by key (<c>{pk}</c> and
    /// <c>partitionid</c>, <c>{pk}</c> alone, <c>{pk}</c> as a Guid string) and every refusal of Review Focus 2, through the service, the
    /// pipeline, the boundary and the Web API (where it can say it): per case the outcome line, what the
    /// <c>CoreOperations.MessageRequest</c> seam saw at the core, the response's results, the caller's <c>Target</c> after the call
    /// (its id, <c>partitionid</c> and <c>KeyAttributes</c>) and the stored rows of the case's ids.
    /// </summary>
    [Fact]
    public async Task Keys_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTablesAsync(kit);
        // Per path p: 100 + 20p the row, 101 + 20p the new id, 102 + 20p an id no row has; 190 the assignee, 191 an account.
        KeyIds IdsOf(int p) => new(Fixed(100 + 20 * p), Fixed(101 + 20 * p), Fixed(102 + 20 * p), Fixed(190), Fixed(191));
        var (assignee, account) = (Fixed(190), Fixed(191));
        await ForgetRowsAsync(kit, Hundred(1));
        await ForgetUserAsync(kit, assignee);
        var file = new StringBuilder();
        try
        {
            kit.Name(assignee, "assignee");
            kit.Name(account, "account");
            await NewUserAsync(kit, assignee, "ed1-keys assignee");
            await kit.Admin.CreateAsync(new Entity("account", account) { ["name"] = "ed1-keys account" });
            var cases = KeyCases(kit);
            var paths = Paths();
            for (var p = 0; p < 4; p++)
            {
                var path = p < 3 ? paths[p].Name : "webapi";
                var ids = IdsOf(p);
                kit.Name(ids.Row, "row " + path);
                kit.Name(ids.New, "new " + path);
                kit.Name(ids.Other, "other " + path);
                file.Append("=== ").Append(path).Append(" ===\n");
                foreach (var c in cases)
                {
                    if (p == 3 && c.Web is null) continue;
                    // Each case starts from the same state: none of its rows, then the row in its partition (or none).
                    await ForgetRowsAsync(kit, [ids.Row, ids.New, ids.Other]);
                    if (!c.NoRow) await kit.Admin.CreateAsync(NewSensor(ids.Row, c.Partition, name: "ed1-keys"));
                    if (p < 3)
                    {
                        var request = c.Request(ids);
                        var ((response, fault), seen) = await SeamAsync(paths[p].Run, kit, request);
                        file.Append(FaultLine(path, c.Name, response, fault)).Append(SeamText(seen)).Append(ResultsText(response)).Append(CallerText(request));
                    }
                    else file.Append(await WebAsync(kit, c.Name, c.Web!(ids)));
                    file.Append(await SensorRowsAsync(kit, ids.Row, ids.New, ids.Other));
                }
            }
            CoreDump.AssertGolden("keys.txt", kit.Normalize(file.ToString()), Golden);
        }
        finally
        {
            CoreOperations.MessageRequest.Value = null;
            await ForgetRowsAsync(kit, Hundred(1));
            await ForgetUserAsync(kit, assignee);
        }
    }

    // ---- write rules ----------------------------------------------------------------------------------------------------------

    /// <param name="Arrange">The row the case writes, made before it (<c>sensor</c> without a partition, <c>sensor in p</c>, <c>account</c>), or none.</param>
    private sealed record WriteCase(string Name, string? Arrange, Func<Guid, Guid, OrganizationRequest> Request, Func<Guid, Guid, WebCall>? Web);

    private static List<WriteCase> WriteCases(CoreScenarioKit kit, Guid grantee)
    {
        const string P = "ed1-writes-1", P2 = "ed1-writes-2";
        var set = SetOf(kit, Sensor);
        CreateRequest Create(Guid id, string column, object? value) => new() { Target = new Entity(Sensor, id) { ["new_name"] = "ed1-writes", [column] = value } };
        WebCall Post(Guid id, string column, JsonNode? value) =>
            new(HttpMethod.Post, set, new JsonObject { [SensorId] = id.ToString("D"), ["new_name"] = "ed1-writes", [column] = value });
        GrantAccessRequest Grant(string table, Guid id) => new()
        {
            Target = new EntityReference(table, id),
            PrincipalAccess = new PrincipalAccess { Principal = new EntityReference(User, grantee), AccessMask = AccessRights.ReadAccess },
        };
        WebCall WebGrant(string targetSet, Guid id) => new(HttpMethod.Post, "GrantAccess", new JsonObject
        {
            ["Target"] = new JsonObject { ["@odata.id"] = $"{targetSet}({id:D})" },
            ["PrincipalAccess"] = new JsonObject
            {
                ["AccessMask"] = "ReadAccess",
                ["Principal"] = new JsonObject { ["@odata.type"] = "Microsoft.Dynamics.CRM.systemuser", ["systemuserid"] = grantee.ToString("D") },
            },
        });
        return
        [
            new("ttlinseconds 0", null, (id, _) => Create(id, Ttl, 0), (id, _) => Post(id, Ttl, 0)),
            new("ttlinseconds -1", null, (id, _) => Create(id, Ttl, -1), (id, _) => Post(id, Ttl, -1)),
            new("ttlinseconds 1", null, (id, _) => Create(id, Ttl, 1), (id, _) => Post(id, Ttl, 1)),
            new("ttlinseconds int.MaxValue", null, (id, _) => Create(id, Ttl, int.MaxValue), (id, _) => Post(id, Ttl, int.MaxValue)),
            new("new_payload {\"a\":1}", null, (id, _) => Create(id, "new_payload", """{"a":1}"""), (id, _) => Post(id, "new_payload", """{"a":1}""")),
            new("new_payload {\"a\":", null, (id, _) => Create(id, "new_payload", """{"a":"""), (id, _) => Post(id, "new_payload", """{"a":""")),
            new("new_payload []", null, (id, _) => Create(id, "new_payload", "[]"), (id, _) => Post(id, "new_payload", "[]")),
            new("new_payload the JSON string \"x\"", null, (id, _) => Create(id, "new_payload", "\"x\""), (id, _) => Post(id, "new_payload", "\"x\"")),
            new("new_notes {\"a\": (a Memo)", null, (id, _) => Create(id, "new_notes", """{"a":"""), (id, _) => Post(id, "new_notes", """{"a":""")),
            new("partitionid an int on Create", null, (id, _) => Create(id, Pid, 5), (id, _) => Post(id, Pid, 5)),
            new("deep insert", null,
                (id, _) =>
                {
                    var target = new Entity(Sensor, id) { ["new_name"] = "ed1-writes" };
                    target.RelatedEntities[new Relationship(SensorToReading)] = new EntityCollection([new Entity(Reading) { ["new_name"] = "ed1-deep" }]);
                    return new CreateRequest { Target = target };
                },
                (id, _) => Post(id, SensorToReading, new JsonArray(new JsonObject { ["new_name"] = "ed1-deep" }))),
            new("ttlinseconds 0 on Update", "sensor", (id, _) => new UpdateRequest { Target = new Entity(Sensor, id) { [Ttl] = 0 } },
                (id, _) => new WebCall(HttpMethod.Patch, $"{set}({id:D})", new JsonObject { [Ttl] = 0 })),
            new("new_payload {\"a\": on Update", "sensor", (id, _) => new UpdateRequest { Target = new Entity(Sensor, id) { ["new_payload"] = """{"a":""" } },
                (id, _) => new WebCall(HttpMethod.Patch, $"{set}({id:D})", new JsonObject { ["new_payload"] = """{"a":""" })),
            new("partitionid changed on Update", "sensor in p", (id, _) => new UpdateRequest { Target = new Entity(Sensor, Keys(id, P)) { [Pid] = P2 } },
                (id, _) => new WebCall(HttpMethod.Patch, set + KeySegment(SensorId, id, P), new JsonObject { [Pid] = P2 })),
            new("GrantAccess on a row", "sensor", (id, _) => Grant(Sensor, id), (id, _) => WebGrant(set, id)),
            new("account: name {\"a\":", null,
                (id, _) => new CreateRequest { Target = new Entity("account", id) { ["name"] = """{"a":""" } },
                (id, _) => new WebCall(HttpMethod.Post, "accounts", new JsonObject { ["accountid"] = id.ToString("D"), ["name"] = """{"a":""" })),
            new("account: deep insert", null,
                (id, contact) =>
                {
                    var target = new Entity("account", id) { ["name"] = "ed1-writes" };
                    target.RelatedEntities[new Relationship("contact_customer_accounts")] =
                        new EntityCollection([new Entity("contact", contact) { ["lastname"] = "ed1-deep" }]);
                    return new CreateRequest { Target = target };
                },
                (id, contact) => new WebCall(HttpMethod.Post, "accounts", new JsonObject
                {
                    ["accountid"] = id.ToString("D"), ["name"] = "ed1-writes",
                    ["contact_customer_accounts"] = new JsonArray(new JsonObject { ["contactid"] = contact.ToString("D"), ["lastname"] = "ed1-deep" }),
                })),
            new("account: GrantAccess", "account", (id, _) => Grant("account", id), (id, _) => WebGrant("accounts", id)),
        ];
    }

    /// <summary>
    /// The write rules (<c>writes.txt</c>): <c>ttlinseconds</c> 0, -1, 1 and <c>int.MaxValue</c>; <c>new_payload</c> (JSON) <c>{"a":1}</c>,
    /// <c>{"a":</c>, <c>[]</c> and the JSON string <c>"x"</c>; <c>new_notes</c> (a Memo) holding <c>{"a":</c>; <c>partitionid</c> an
    /// <c>int</c> on Create; a deep insert; the time to live and JSON on Update; <c>partitionid</c> changed on Update; GrantAccess on a row;
    /// the same values on <c>account</c> (passes). Per case and path the outcome line, the stored row (and, for GrantAccess, the share).
    /// The host's sweep is paused, so the row with a time to live of 1 second stays until it is read back.
    /// </summary>
    [Fact]
    public async Task Write_rules_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTablesAsync(kit);
        // Per path p: 200 + 20p + k the row of case k; 280 + p the contact of the account deep insert; 290 the grantee.
        var grantee = Fixed(290);
        await ForgetRowsAsync(kit, Hundred(2));
        await ForgetUserAsync(kit, grantee);
        var sweep = await PauseSweepAsync(kit);
        var file = new StringBuilder();
        try
        {
            kit.Name(grantee, "grantee");
            await NewUserAsync(kit, grantee, "ed1-writes grantee");
            // The grantee can read accounts, so the account's GrantAccess (the control) makes a real share on every path.
            await GrantAsync(fx, grantee, team: false, ("prvReadAccount", DepthMask.Global));
            kit.Cache.Invalidate();
            var cases = WriteCases(kit, grantee);
            cases.Count.Should().BeLessThanOrEqualTo(20);
            var paths = Paths();
            for (var p = 0; p < 4; p++)
            {
                var path = p < 3 ? paths[p].Name : "webapi";
                var contact = Fixed(280 + p);
                kit.Name(contact, "contact " + path);
                file.Append("=== ").Append(path).Append(" ===\n");
                for (var k = 0; k < cases.Count; k++)
                {
                    var c = cases[k];
                    var id = Fixed(200 + 20 * p + k);
                    kit.Name(id, $"row {k} {path}");
                    await ForgetRowsAsync(kit, [id, contact]);
                    switch (c.Arrange)
                    {
                        case "sensor": await kit.Admin.CreateAsync(NewSensor(id, null, name: "ed1-writes")); break;
                        case "sensor in p": await kit.Admin.CreateAsync(NewSensor(id, "ed1-writes-1", name: "ed1-writes")); break;
                        case "account": await kit.Admin.CreateAsync(new Entity("account", id) { ["name"] = "ed1-writes" }); break;
                    }
                    if (p < 3)
                    {
                        var (response, fault) = await paths[p].Run(kit, c.Request(id, contact));
                        file.Append(FaultLine(path, c.Name, response, fault)).Append(ResultsText(response));
                    }
                    else file.Append(await WebAsync(kit, c.Name, c.Web!(id, contact)));
                    file.Append(c.Name.StartsWith("account", StringComparison.Ordinal)
                        ? await RowsAsync(kit, "stored account", "SELECT accountid, name FROM data.account WHERE accountid = @id", ("@id", id))
                          + await RowsAsync(kit, "stored contact", "SELECT contactid, lastname, parentcustomerid FROM data.contact WHERE contactid = @id", ("@id", contact))
                        : await RowsAsync(kit, "stored " + Sensor,
                              $"SELECT {SensorId}, {Pid}, {Ttl}, new_payload, new_notes FROM data.{Sensor} WHERE {SensorId} = @id", ("@id", id))
                          + await RowsAsync(kit, "stored " + Reading, $"SELECT new_name FROM data.{Reading} WHERE new_name = 'ed1-deep'"));
                    if (c.Name.Contains("GrantAccess", StringComparison.Ordinal))
                        file.Append(await RowsAsync(kit, "share", "SELECT principalid, accessrightsmask FROM data.principalobjectaccess WHERE objectid = @id", ("@id", id)));
                    await kit.ExecAsync($"DELETE FROM data.{Reading} WHERE new_name = 'ed1-deep'");
                }
            }
            CoreDump.AssertGolden("writes.txt", kit.Normalize(file.ToString()), Golden);
        }
        finally
        {
            await kit.ExecAsync($"DELETE FROM data.{Reading} WHERE new_name = 'ed1-deep'");
            await ForgetRowsAsync(kit, Hundred(2));
            await ForgetUserAsync(kit, grantee);
            await ResumeSweepAsync(sweep);
        }
    }

    // ---- rows and partitions --------------------------------------------------------------------------------------------------

    /// <param name="Request">From the row with a partition, the row without one and the new id.</param>
    private sealed record RowCase(string Name, Func<Guid, Guid, Guid, OrganizationRequest> Request, Func<Guid, Guid, Guid, WebCall>? Web);

    private static List<RowCase> RowCases(CoreScenarioKit kit)
    {
        const string P = "ed1-rows-1", P2 = "ed1-rows-2", Spaced = "ed1-rows-1 ";
        var set = SetOf(kit, Sensor);
        string Key(Guid id, string? partition) => set + KeySegment(SensorId, id, partition);
        static RetrieveRequest Retrieve(EntityReference target) => new() { Target = target, ColumnSet = new ColumnSet(Pid, "new_value") };
        const string Select = "?$select=partitionid,new_value";
        JsonObject Body(Guid id, string? partition, int value = 1)
        {
            var body = new JsonObject { [SensorId] = id.ToString("D"), ["new_name"] = "ed1-rows", ["new_value"] = value };
            if (partition is not null) body[Pid] = partition;
            return body;
        }
        return
        [
            new("Create with a partition", (_, _, n) => new CreateRequest { Target = NewSensor(n, P, name: "ed1-rows") },
                (_, _, n) => new WebCall(HttpMethod.Post, set, Body(n, P))),
            new("Create without a partition", (_, _, n) => new CreateRequest { Target = NewSensor(n, null, name: "ed1-rows") },
                (_, _, n) => new WebCall(HttpMethod.Post, set, Body(n, null))),
            new("Retrieve by key", (a, _, _) => Retrieve(new EntityReference(Sensor, Keys(a, P))), (a, _, _) => new WebCall(HttpMethod.Get, Key(a, P) + Select)),
            new("Retrieve by the partitionId parameter", (a, _, _) => With(Retrieve(new EntityReference(Sensor, a)), (PartitionParameter, P)),
                (a, _, _) => new WebCall(HttpMethod.Get, $"{set}({a:D}){Select}&partitionId={P}")),
            new("Retrieve in the wrong partition", (a, _, _) => Retrieve(new EntityReference(Sensor, Keys(a, P2))),
                (a, _, _) => new WebCall(HttpMethod.Get, Key(a, P2) + Select)),
            new("Retrieve with a trailing space", (a, _, _) => Retrieve(new EntityReference(Sensor, Keys(a, Spaced))),
                (a, _, _) => new WebCall(HttpMethod.Get, Key(a, Spaced) + Select)),
            new("Retrieve by id of the row without a partition", (_, b, _) => Retrieve(new EntityReference(Sensor, b)),
                (_, b, _) => new WebCall(HttpMethod.Get, $"{set}({b:D}){Select}")),
            new("Retrieve by id of the row with a partition", (a, _, _) => Retrieve(new EntityReference(Sensor, a)),
                (a, _, _) => new WebCall(HttpMethod.Get, $"{set}({a:D}){Select}")),
            new("Update by key", (a, _, _) => new UpdateRequest { Target = new Entity(Sensor, Keys(a, P)) { ["new_value"] = 2 } },
                (a, _, _) => new WebCall(HttpMethod.Patch, Key(a, P), new JsonObject { ["new_value"] = 2 })),
            new("Update by the partitionId parameter", (a, _, _) => With(new UpdateRequest { Target = new Entity(Sensor, a) { ["new_value"] = 2 } }, (PartitionParameter, P)),
                (a, _, _) => new WebCall(HttpMethod.Patch, $"{set}({a:D})?partitionId={P}", new JsonObject { ["new_value"] = 2 })),
            new("Update by the partitionid value", (a, _, _) => new UpdateRequest { Target = new Entity(Sensor, a) { [Pid] = P, ["new_value"] = 2 } },
                (a, _, _) => new WebCall(HttpMethod.Patch, $"{set}({a:D})", new JsonObject { [Pid] = P, ["new_value"] = 2 })),
            new("Update in the wrong partition", (a, _, _) => new UpdateRequest { Target = new Entity(Sensor, Keys(a, P2)) { ["new_value"] = 2 } },
                (a, _, _) => new WebCall(HttpMethod.Patch, Key(a, P2), new JsonObject { ["new_value"] = 2 })),
            new("Update with a trailing space", (a, _, _) => new UpdateRequest { Target = new Entity(Sensor, Keys(a, Spaced)) { ["new_value"] = 2 } },
                (a, _, _) => new WebCall(HttpMethod.Patch, Key(a, Spaced), new JsonObject { ["new_value"] = 2 })),
            new("Update by id of the row without a partition", (_, b, _) => new UpdateRequest { Target = new Entity(Sensor, b) { ["new_value"] = 2 } },
                (_, b, _) => new WebCall(HttpMethod.Patch, $"{set}({b:D})", new JsonObject { ["new_value"] = 2 })),
            new("Precedence: the parameter names the row, a differing value is a change of partition",
                (a, _, _) => With(new UpdateRequest { Target = new Entity(Sensor, a) { [Pid] = P2, ["new_value"] = 5 } }, (PartitionParameter, P)),
                (a, _, _) => new WebCall(HttpMethod.Patch, $"{set}({a:D})?partitionId={P}", new JsonObject { [Pid] = P2, ["new_value"] = 5 })),
            new("Precedence: the key wins over the parameter",
                (a, _, _) => With(new UpdateRequest { Target = new Entity(Sensor, Keys(a, P)) { ["new_value"] = 6 } }, (PartitionParameter, P2)),
                (a, _, _) => new WebCall(HttpMethod.Patch, $"{Key(a, P)}?partitionId={P2}", new JsonObject { ["new_value"] = 6 })),
            new("Precedence: the parameter wins over the value",
                (a, _, _) => With(new UpdateRequest { Target = new Entity(Sensor, a) { [Pid] = P, ["new_value"] = 7 } }, (PartitionParameter, P2)),
                (a, _, _) => new WebCall(HttpMethod.Patch, $"{set}({a:D})?partitionId={P2}", new JsonObject { [Pid] = P, ["new_value"] = 7 })),
            new("Delete by key", (a, _, _) => new DeleteRequest { Target = new EntityReference(Sensor, Keys(a, P)) },
                (a, _, _) => new WebCall(HttpMethod.Delete, Key(a, P))),
            new("Delete by the partitionId parameter", (a, _, _) => With(new DeleteRequest { Target = new EntityReference(Sensor, a) }, (PartitionParameter, P)),
                (a, _, _) => new WebCall(HttpMethod.Delete, $"{set}({a:D})?partitionId={P}")),
            new("Delete in the wrong partition", (a, _, _) => new DeleteRequest { Target = new EntityReference(Sensor, Keys(a, P2)) },
                (a, _, _) => new WebCall(HttpMethod.Delete, Key(a, P2))),
            new("Delete with a trailing space", (a, _, _) => new DeleteRequest { Target = new EntityReference(Sensor, Keys(a, Spaced)) },
                (a, _, _) => new WebCall(HttpMethod.Delete, Key(a, Spaced))),
            new("Delete by id of the row without a partition", (_, b, _) => new DeleteRequest { Target = new EntityReference(Sensor, b) },
                (_, b, _) => new WebCall(HttpMethod.Delete, $"{set}({b:D})")),
            new("The same id created in another partition", (a, _, _) => new CreateRequest { Target = NewSensor(a, P2, name: "ed1-rows") },
                (a, _, _) => new WebCall(HttpMethod.Post, set, Body(a, P2))),
        ];
    }

    /// <summary>
    /// Review Focus 2 (<c>rows.txt</c>): a row created with and without a partition; Retrieve, Update and Delete of it by key, by the
    /// <c>partitionId</c> parameter, by the <c>partitionid</c> value (Update), in the wrong partition and with a trailing space (404); the
    /// precedence key, then parameter, then value; the same id created in another partition. Per case and path the outcome, the
    /// session token (the result, the Web API header) and the stored rows after it. No case crosses to the SDK on the in-process
    /// paths (S.2e4d1).
    /// </summary>
    [Fact]
    public async Task Rows_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTablesAsync(kit);
        // Per path p: 300 + 20p the row with a partition, 301 + 20p the row without, 302 + 20p the new id.
        await ForgetRowsAsync(kit, Hundred(3));
        var file = new StringBuilder();
        try
        {
            var cases = RowCases(kit);
            var paths = Paths();
            for (var p = 0; p < 4; p++)
            {
                var path = p < 3 ? paths[p].Name : "webapi";
                var (a, b, n) = (Fixed(300 + 20 * p), Fixed(301 + 20 * p), Fixed(302 + 20 * p));
                kit.Name(a, "row in a partition " + path);
                kit.Name(b, "row without a partition " + path);
                kit.Name(n, "new " + path);
                file.Append("=== ").Append(path).Append(" ===\n");
                foreach (var c in cases)
                {
                    await ForgetRowsAsync(kit, [a, b, n]);
                    await kit.Admin.CreateAsync(NewSensor(a, "ed1-rows-1", name: "ed1-rows"));
                    await kit.Admin.CreateAsync(NewSensor(b, null, name: "ed1-rows"));
                    if (p < 3)
                    {
                        using var count = CoreSdkBridges.CountCrossings();
                        var (response, fault) = await paths[p].Run(kit, c.Request(a, b, n));
                        count.Value.Should().Be(0, $"{path} {c.Name} crosses nothing");
                        file.Append(FaultLine(path, c.Name, response, fault)).Append(ResultsText(response));
                        if (response is not null && !response.Results.ContainsKey(SessionToken)) file.Append("  result ").Append(SessionToken).Append(": none\n");
                    }
                    else file.Append(await WebAsync(kit, c.Name, c.Web!(a, b, n)));
                    file.Append(await SensorRowsAsync(kit, a, b, n));
                }
            }
            CoreDump.AssertGolden("rows.txt", kit.Normalize(file.ToString()), Golden);
        }
        finally
        {
            await ForgetRowsAsync(kit, Hundred(3));
        }
    }

    // ---- lookups ----------------------------------------------------------------------------------------------------------------

    /// <param name="Arranged">The <c>new_sensorid</c> the reading of an Update case is arranged with (none: no lookup).</param>
    private sealed record LookupCase(string Name, bool Arranged, Func<EntityReference?> Value, Func<JsonNode?> Bind);

    /// <summary>
    /// Review Focus 1 and 3 (<c>lookups.txt</c>): <c>new_ed1reading</c> Created and Updated with <c>new_sensorid</c> by id (a row with a
    /// partition, a row without), by key with and without <c>partitionid</c>, by a key naming a missing row, and cleared; then
    /// <c>new_ed1sensor</c>'s own <c>new_accountid</c> (a lookup to a standard table) set and cleared. Per case and path the outcome, the
    /// stored lookup and partition column, and the caller's lookup <c>EntityReference</c> after the call.
    /// </summary>
    [Fact]
    public async Task Lookups_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTablesAsync(kit);
        const string P = "ed1-lookups-1";
        // 400 the sensor in P, 401 the sensor without a partition, 402 the account, 403 an id no sensor has; per path p, 410 + 20p + k
        // the reading of case k (Create 0-6, Update 7-13), 410 + 20p + 14 the sensor whose own lookup is written.
        var (inPartition, plain, account, missing) = (Fixed(400), Fixed(401), Fixed(402), Fixed(403));
        await ForgetRowsAsync(kit, Hundred(4));
        var file = new StringBuilder();
        try
        {
            kit.Name(inPartition, "sensor in a partition");
            kit.Name(plain, "sensor without a partition");
            kit.Name(account, "account");
            kit.Name(missing, "missing sensor");
            await kit.Admin.CreateAsync(new Entity("account", account) { ["name"] = "ed1-lookups" });
            await kit.Admin.CreateAsync(NewSensor(inPartition, P, name: "ed1-lookups"));
            await kit.Admin.CreateAsync(NewSensor(plain, null, name: "ed1-lookups"));
            var sensorSet = SetOf(kit, Sensor);
            var readingSet = SetOf(kit, Reading);
            var cases = new List<LookupCase>
            {
                new("by id, a row with a partition", false, () => new EntityReference(Sensor, inPartition), () => $"/{sensorSet}({inPartition:D})"),
                new("by id, a row without a partition", false, () => new EntityReference(Sensor, plain), () => $"/{sensorSet}({plain:D})"),
                new("by key with partitionid", false, () => new EntityReference(Sensor, Keys(inPartition, P)),
                    () => "/" + sensorSet + KeySegment(SensorId, inPartition, P)),
                new("by key without partitionid, a row without a partition", false, () => new EntityReference(Sensor, Keys(plain, null)),
                    () => "/" + sensorSet + KeySegment(SensorId, plain, null)),
                new("by key without partitionid, a row with a partition", false, () => new EntityReference(Sensor, Keys(inPartition, null)),
                    () => "/" + sensorSet + KeySegment(SensorId, inPartition, null)),
                new("by a key naming a missing row", false, () => new EntityReference(Sensor, Keys(missing, P)),
                    () => "/" + sensorSet + KeySegment(SensorId, missing, P)),
                new("cleared", true, () => null, () => null),
            };
            var paths = Paths();
            for (var p = 0; p < 4; p++)
            {
                var path = p < 3 ? paths[p].Name : "webapi";
                file.Append("=== ").Append(path).Append(" ===\n");
                for (var k = 0; k < 2 * cases.Count; k++)
                {
                    var (c, update) = (cases[k % cases.Count], k >= cases.Count);
                    var verb = update ? "Update" : "Create";
                    var reading = Fixed(410 + 20 * p + k);
                    kit.Name(reading, $"reading {k} {path}");
                    await ForgetRowsAsync(kit, [reading]);
                    if (update)
                    {
                        var arranged = new Entity(Reading, reading) { ["new_name"] = "ed1-lookups" };
                        if (c.Arranged) arranged[SensorLookup] = new EntityReference(Sensor, inPartition);
                        await kit.Admin.CreateAsync(arranged);
                    }
                    var name = $"{verb} of {Reading}, new_sensorid {c.Name}";
                    if (p < 3)
                    {
                        var target = new Entity(Reading, reading) { ["new_name"] = "ed1-lookups", [SensorLookup] = c.Value() };
                        OrganizationRequest request = update ? new UpdateRequest { Target = target } : new CreateRequest { Target = target };
                        var (response, fault) = await paths[p].Run(kit, request);
                        file.Append(FaultLine(path, name, response, fault));
                        file.Append(Indent(CoreDump.ValueText("caller new_sensorid", target.Attributes.TryGetValue(SensorLookup, out var v) ? v : "(absent)", byName: true)));
                    }
                    else
                    {
                        var body = new JsonObject { ["new_name"] = "ed1-lookups", [SensorLookup + "@odata.bind"] = c.Bind() };
                        if (!update) body[ReadingId] = reading.ToString("D");
                        file.Append(await WebAsync(kit, name, update ? new WebCall(HttpMethod.Patch, $"{readingSet}({reading:D})", body) : new WebCall(HttpMethod.Post, readingSet, body)));
                    }
                    file.Append(await RowsAsync(kit, "stored " + Reading,
                        $"SELECT {ReadingId}, {SensorLookup}, {SensorPid} FROM data.{Reading} WHERE {ReadingId} = @id", ("@id", reading)));
                }

                // The sensor's own lookup to a standard table: set, then cleared.
                var sensor = Fixed(410 + 20 * p + 14);
                kit.Name(sensor, "sensor " + path);
                foreach (var set in new[] { true, false })
                {
                    await ForgetRowsAsync(kit, [sensor]);
                    var arranged = NewSensor(sensor, null, name: "ed1-lookups");
                    if (!set) arranged[AccountLookup] = new EntityReference("account", account);
                    await kit.Admin.CreateAsync(arranged);
                    var name = $"Update of {Sensor}, its own new_accountid {(set ? "set" : "cleared")}";
                    if (p < 3)
                    {
                        var target = new Entity(Sensor, sensor) { [AccountLookup] = set ? new EntityReference("account", account) : null };
                        var (response, fault) = await paths[p].Run(kit, new UpdateRequest { Target = target });
                        file.Append(FaultLine(path, name, response, fault)).Append(ResultsText(response));
                        file.Append(Indent(CoreDump.ValueText("caller new_accountid", target[AccountLookup], byName: true)));
                    }
                    else
                        file.Append(await WebAsync(kit, name, new WebCall(HttpMethod.Patch, $"{sensorSet}({sensor:D})",
                            new JsonObject { [AccountLookup + "@odata.bind"] = set ? $"/accounts({account:D})" : null })));
                    file.Append(await RowsAsync(kit, "stored " + Sensor,
                        $"SELECT {SensorId}, {Pid}, {AccountLookup} FROM data.{Sensor} WHERE {SensorId} = @id", ("@id", sensor)));
                }
            }
            CoreDump.AssertGolden("lookups.txt", kit.Normalize(file.ToString()), Golden);
        }
        finally
        {
            await ForgetRowsAsync(kit, Hundred(4));
        }
    }

    // ---- queries ------------------------------------------------------------------------------------------------------------------

    private sealed record QueryCase(string Name, Func<OrganizationRequest>? Request, string? Web);

    /// <summary>
    /// Review Focus 4 (<c>queries.txt</c>): <c>partitionId</c> a string, an <c>int</c>, on a standard root; an <c>or</c> filter inside the
    /// partition (and the same filter over the test's rows without it); a link from and to an elastic table; a sort on <c>ownerid</c>, on a
    /// lookup and on a Customer lookup (of a standard root: an elastic table has none); a distinct query on a user-owned table, with two
    /// sorts and sorted by an unselected column (on the organization-owned <c>new_ed1log</c>), and a distinct query that passes; an
    /// aggregate with sort and group by, and one without the sort; a <c>top</c>. Through the service (<c>RetrieveMultipleRequest</c> with
    /// <c>["partitionId"]</c>), the pipeline, the boundary and the Web API (<c>?partitionId=</c> with <c>$filter</c>, <c>$expand</c>,
    /// <c>$orderby</c>, <c>$apply</c>, <c>$top</c>): the outcome, the rows returned (id by role and the values selected, in the order of
    /// their masked text) and <c>MoreRecords</c>. No query crosses to the SDK on the in-process paths (S.2e4d1).
    /// </summary>
    [Fact]
    public async Task Queries_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTablesAsync(kit);
        const string P1 = "ed1-queries-1", P2 = "ed1-queries-2", P3 = "ed1-queries-3";
        // 500/501 sensors in P1 (values 1, 2; 500 names the account), 502 a sensor in P2 (1), 503 a sensor without a partition (1),
        // 504 the account, 505 a reading of 500, 506-508 log rows in P3 (values 1, 1, 2), 509 a contact of the account; 510 a sensor in
        // P2 (2), 511 a sensor without a partition (2): outside P1 a row matches each disjunct of the or filter, so a leak of either shows.
        var (s1a, s1b, s2, s0, account, reading, l1, l2, l3, contact) =
            (Fixed(500), Fixed(501), Fixed(502), Fixed(503), Fixed(504), Fixed(505), Fixed(506), Fixed(507), Fixed(508), Fixed(509));
        await ForgetRowsAsync(kit, Hundred(5));
        var (s2b, s0b) = (Fixed(510), Fixed(511));
        var file = new StringBuilder();
        try
        {
            foreach (var (id, name) in new[] { (s1a, "sensor 1a"), (s1b, "sensor 1b"), (s2, "sensor 2"), (s0, "sensor 0"), (s2b, "sensor 2b"), (s0b, "sensor 0b"), (account, "account"),
                         (reading, "reading"), (l1, "log 1"), (l2, "log 2"), (l3, "log 3"), (contact, "contact") })
                kit.Name(id, name);
            await kit.Admin.CreateAsync(new Entity("account", account) { ["name"] = "ed1-queries" });
            var withAccount = NewSensor(s1a, P1, 1, "ed1-queries");
            withAccount[AccountLookup] = new EntityReference("account", account);
            await kit.Admin.CreateAsync(withAccount);
            await kit.Admin.CreateAsync(NewSensor(s1b, P1, 2, "ed1-queries"));
            await kit.Admin.CreateAsync(NewSensor(s2, P2, 1, "ed1-queries"));
            await kit.Admin.CreateAsync(NewSensor(s0, null, 1, "ed1-queries"));
            await kit.Admin.CreateAsync(NewSensor(s2b, P2, 2, "ed1-queries"));
            await kit.Admin.CreateAsync(NewSensor(s0b, null, 2, "ed1-queries"));
            await kit.Admin.CreateAsync(new Entity(Reading, reading) { ["new_name"] = "ed1-queries", [SensorLookup] = new EntityReference(Sensor, s1a) });
            foreach (var (id, value, name) in new[] { (l1, 1, "a"), (l2, 1, "b"), (l3, 2, "c") })
                await kit.Admin.CreateAsync(new Entity(Log, id) { ["new_name"] = "ed1-queries " + name, ["new_value"] = value, [Pid] = P3 });
            await kit.Admin.CreateAsync(new Entity("contact", contact) { ["lastname"] = "ed1-queries", ["parentcustomerid"] = new EntityReference("account", account) });

            var (sensorSet, readingSet) = (SetOf(kit, Sensor), SetOf(kit, Reading));
            OrganizationRequest Multiple(QueryBase query, object? partition = null, bool partitioned = true) =>
                partitioned ? With(new RetrieveMultipleRequest { Query = query }, (PartitionParameter, partition ?? P1)) : new RetrieveMultipleRequest { Query = query };
            QueryExpression Sensors(params string[] columns) => new(Sensor) { ColumnSet = new ColumnSet(columns) };
            var mine = new object[] { s1a, s1b, s2, s0, s2b, s0b };
            var cases = new List<QueryCase>
            {
                new("partitionId a string", () => Multiple(Sensors("new_value")), $"{sensorSet}?partitionId={P1}&$select=new_value"),
                new("partitionId an int", () => Multiple(Sensors("new_value"), 5), $"{sensorSet}?partitionId=5&$select=new_value"),
                new("partitionId on a standard root", () =>
                {
                    var q = new QueryExpression("account") { ColumnSet = new ColumnSet("name") };
                    q.Criteria.AddCondition("accountid", ConditionOperator.Equal, account);
                    return Multiple(q);
                }, $"accounts?partitionId={P1}&$select=name&$filter=accountid eq {account:D}"),
                new("an or filter inside the partition", () =>
                {
                    var q = Sensors("new_value");
                    q.Criteria = new FilterExpression(LogicalOperator.Or);
                    q.Criteria.AddCondition("new_value", ConditionOperator.Equal, 1);
                    q.Criteria.AddCondition("new_value", ConditionOperator.Equal, 2);
                    return Multiple(q);
                }, $"{sensorSet}?partitionId={P1}&$select=new_value&$filter=new_value eq 1 or new_value eq 2"),
                new("the same or filter over the test's rows, without partitionId", () =>
                {
                    var q = Sensors("new_value");
                    q.Criteria.AddCondition(SensorId, ConditionOperator.In, mine);
                    var or = q.Criteria.AddFilter(LogicalOperator.Or);
                    or.AddCondition("new_value", ConditionOperator.Equal, 1);
                    or.AddCondition("new_value", ConditionOperator.Equal, 2);
                    return Multiple(q, partitioned: false);
                }, $"{sensorSet}?$select=new_value&$filter=({SensorId} eq {s1a:D} or {SensorId} eq {s1b:D} or {SensorId} eq {s2:D} or {SensorId} eq {s0:D} or {SensorId} eq {s2b:D} or {SensorId} eq {s0b:D}) and (new_value eq 1 or new_value eq 2)"),
                new("a link from an elastic table", () =>
                {
                    var q = Sensors("new_value");
                    q.AddLink("account", AccountLookup, "accountid").Columns = new ColumnSet("name");
                    return Multiple(q);
                }, $"{sensorSet}?partitionId={P1}&$select=new_value&$expand={AccountLookup}($select=name)"),
                new("a link to an elastic table", () =>
                {
                    var q = new QueryExpression(Reading) { ColumnSet = new ColumnSet("new_name") };
                    q.Criteria.AddCondition(ReadingId, ConditionOperator.Equal, reading);
                    q.AddLink(Sensor, SensorLookup, SensorId).Columns = new ColumnSet("new_value");
                    return Multiple(q, partitioned: false);
                }, $"{readingSet}?$select=new_name&$filter={ReadingId} eq {reading:D}&$expand={SensorLookup}($select=new_value)"),
                new("a sort on ownerid", () =>
                {
                    var q = Sensors("new_value");
                    q.AddOrder("ownerid", OrderType.Ascending);
                    return Multiple(q);
                }, $"{sensorSet}?partitionId={P1}&$select=new_value&$orderby=_ownerid_value"),
                new("a sort on a lookup", () =>
                {
                    var q = Sensors("new_value");
                    q.AddOrder(AccountLookup, OrderType.Ascending);
                    return Multiple(q);
                }, $"{sensorSet}?partitionId={P1}&$select=new_value&$orderby=_{AccountLookup}_value"),
                new("a sort on a Customer lookup (a standard root)", () =>
                {
                    var q = new QueryExpression("contact") { ColumnSet = new ColumnSet("lastname") };
                    q.Criteria.AddCondition("contactid", ConditionOperator.Equal, contact);
                    q.AddOrder("parentcustomerid", OrderType.Ascending);
                    return Multiple(q, partitioned: false);
                }, $"contacts?$select=lastname&$filter=contactid eq {contact:D}&$orderby=_parentcustomerid_value"),
                new("distinct on a user-owned table", () => Multiple(new QueryExpression(Sensor) { ColumnSet = new ColumnSet("new_value"), Distinct = true }), null),
                new("distinct with two sorts (organization-owned)", () =>
                {
                    var q = new QueryExpression(Log) { ColumnSet = new ColumnSet("new_value", "new_name"), Distinct = true };
                    q.AddOrder("new_value", OrderType.Ascending);
                    q.AddOrder("new_name", OrderType.Ascending);
                    return Multiple(q, P3);
                }, null),
                new("distinct sorted by an unselected column (organization-owned)", () =>
                {
                    var q = new QueryExpression(Log) { ColumnSet = new ColumnSet("new_value"), Distinct = true };
                    q.AddOrder("new_name", OrderType.Ascending);
                    return Multiple(q, P3);
                }, null),
                new("distinct sorted by its selected column (organization-owned)", () =>
                {
                    var q = new QueryExpression(Log) { ColumnSet = new ColumnSet("new_value"), Distinct = true };
                    q.AddOrder("new_value", OrderType.Ascending);
                    return Multiple(q, P3);
                }, null),
                new("an aggregate with sort and group by", () => Multiple(new FetchExpression(
                        $"<fetch aggregate='true'><entity name='{Sensor}'><attribute name='new_value' alias='v' groupby='true'/>" +
                        $"<attribute name='{SensorId}' alias='c' aggregate='count'/><order alias='v'/></entity></fetch>")),
                    $"{sensorSet}?partitionId={P1}&$apply=groupby((new_value),aggregate($count as c))&$orderby=new_value"),
                new("an aggregate with group by, no sort", () => Multiple(new FetchExpression(
                        $"<fetch aggregate='true'><entity name='{Sensor}'><attribute name='new_value' alias='v' groupby='true'/>" +
                        $"<attribute name='{SensorId}' alias='c' aggregate='count'/></entity></fetch>")),
                    $"{sensorSet}?partitionId={P1}&$apply=groupby((new_value),aggregate($count as c))"),
                new("a top", () =>
                {
                    var q = Sensors("new_value");
                    q.TopCount = 1;
                    q.AddOrder("new_value", OrderType.Descending);
                    return Multiple(q);
                }, $"{sensorSet}?partitionId={P1}&$select=new_value&$top=1&$orderby=new_value desc"),
            };
            var paths = Paths();
            for (var p = 0; p < 4; p++)
            {
                var path = p < 3 ? paths[p].Name : "webapi";
                file.Append("=== ").Append(path).Append(" ===\n");
                foreach (var c in cases)
                {
                    if (p == 3)
                    {
                        if (c.Web is not null) file.Append(await WebAsync(kit, c.Name, new WebCall(HttpMethod.Get, c.Web)));
                        continue;
                    }
                    using var count = CoreSdkBridges.CountCrossings();
                    var (response, fault) = await paths[p].Run(kit, c.Request!());
                    count.Value.Should().Be(0, $"{path} {c.Name} crosses nothing");
                    file.Append(FaultLine(path, c.Name, response, fault));
                    if (response?.Results["EntityCollection"] is EntityCollection rows)
                    {
                        file.Append("  rows: ").Append(rows.Entities.Count.ToString(CultureInfo.InvariantCulture)).Append(", MoreRecords=")
                            .Append(rows.MoreRecords ? "True" : "False").Append('\n');
                        var lines = rows.Entities.Select(e => "  " + e.LogicalName + ":" + e.Id.ToString("D") + " " + string.Join(", ",
                            e.Attributes.Where(a => a.Key != e.LogicalName + "id").OrderBy(a => a.Key, StringComparer.Ordinal)
                                .Select(a => a.Key + "=" + RowValue(a.Value))) + "\n");
                        foreach (var line in lines.OrderBy(kit.Mask, StringComparer.Ordinal)) file.Append(line);
                    }
                }
            }
            CoreDump.AssertGolden("queries.txt", kit.Normalize(file.ToString()), Golden);
        }
        finally
        {
            await ForgetRowsAsync(kit, Hundred(5));
        }

        static string RowValue(object? value) => value switch
        {
            null => "null",
            AliasedValue aliased => RowValue(aliased.Value),
            EntityReference r => r.LogicalName + ":" + r.Id.ToString("D"),
            OptionSetValue o => o.Value.ToString(CultureInfo.InvariantCulture),
            _ => Cell(value),
        };
    }

    // ---- the time to live sweep ---------------------------------------------------------------------------------------------------

    /// <summary>The instant the probe's expired rows were last modified (their <c>modifiedon</c> is set to it), and the sweep's instant.</summary>
    private static readonly DateTime SweepBase = new(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime SweepAt = SweepBase.AddSeconds(61);

    /// <summary>The sweep's warnings: level, the formatted message and whether the exception is a <see cref="DbException"/>.</summary>
    private sealed class RecordingLogger : ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(logLevel + ": " + formatter(state, exception) + " (" + (exception is null ? "no exception" : exception is DbException ? "a DbException" : exception.GetType().Name) + ")");
    }

    /// <summary>
    /// Review Focus 5 (<c>ttl.txt</c>): <c>ElasticTtl.PurgeAsync</c> (batch 500) on expired rows of two elastic tables (with kept rows: no
    /// time to live, one not expired yet); on a row renewed between the sweep's read and its delete (the renewal holds the row while the
    /// sweep waits, then commits); on rows whose delete fails (a trigger, as <c>ElasticTtlTests</c> forces it); inside a caller's
    /// transaction rolled back, committed, and with a failing row. The probe's rows are made expired by setting their <c>modifiedon</c> to
    /// 2001-01-01 and the sweep runs at 61 seconds past it, so no other test's row is expired then; the host's sweep is paused. Per case:
    /// the count returned, which of the case's rows are gone, the audit rows (action, operation, user) and the change tracking entries of
    /// each, the dumps of the context dump steps registered on the Delete of both tables (none fire; a control Delete through the service
    /// shows they do), and the sweep's warnings.
    /// </summary>
    [Fact]
    public async Task Sweep_is_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTablesAsync(kit);
        await kit.EnsurePipeAsync();
        var mine = Hundred(6);
        await ForgetRowsAsync(kit, mine);
        await kit.ExecAsync($"DELETE FROM data.audit WHERE objectid IN ({InList(mine)})");
        await kit.ExecAsync($"DELETE FROM meta.deleted_record WHERE object_id IN ({InList(mine)})");
        var trigger = "trg_new_ed1log_poison";
        var sweep = await PauseSweepAsync(kit);
        var audit = await TestSql.ScalarAsync(kit.ConnectionString, "SELECT isauditenabled FROM data.organization");
        var organization = (Guid)(await TestSql.ScalarAsync(kit.ConnectionString, "SELECT organizationid FROM data.organization"))!;
        var file = new StringBuilder();
        try
        {
            await using (var scope = kit.Services.CreateAsyncScope())
            await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
                kit.Name(await scope.ServiceProvider.GetRequiredService<CoreOperations>().SystemUserIdAsync(new DataSession(conn, null), default), "SYSTEM");
            await kit.Admin.UpdateAsync(new Entity("organization", organization) { ["isauditenabled"] = true });
            await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var type = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.ContextDumpPlugin");
            foreach (var table in new[] { Sensor, Log })
                foreach (var stage in new[] { 20, 40 })
                    await PluginTestHelper.RegisterStepAsync(kit.Admin, type, "Delete", table, stage, config: TestEntities.PipeLog2);
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();

            async Task<Guid> RowAsync(int n, string table, string label, int? ttl, string? partition = null, string name = "ed1-ttl")
            {
                var id = Fixed(n);
                kit.Name(id, label);
                var row = new Entity(table, id) { ["new_name"] = name };
                if (ttl is not null) row[Ttl] = ttl;
                if (partition is not null) row[Pid] = partition;
                await kit.Admin.CreateAsync(row);
                await kit.ExecAsync($"UPDATE data.{table} SET modifiedon = {(TestProvider.IsPostgres ? "'2001-01-01 00:00:00+00'" : "'2001-01-01T00:00:00'")} WHERE {table}id = '{id:D}'");
                return id;
            }

            async Task<int> PurgeAsync(DataSession? session = null, RecordingLogger? logger = null)
            {
                await using var scope = kit.Services.CreateAsyncScope();
                var core = scope.ServiceProvider.GetRequiredService<CoreOperations>();
                if (session is not null) return await ElasticTtl.PurgeAsync(core, session, SweepAt, 500, default, logger);
                await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
                return await ElasticTtl.PurgeAsync(core, new DataSession(conn, null), SweepAt, 500, default, logger);
            }

            async Task ReportAsync(params (string Table, Guid Id)[] rows)
            {
                foreach (var (table, id) in rows.OrderBy(r => kit.Mask(r.Id.ToString("D")), StringComparer.Ordinal))
                {
                    var present = await TestSql.CountAsync(kit.ConnectionString, $"SELECT COUNT(*) FROM data.{table} WHERE {table}id = @id", ("@id", id));
                    var tracked = await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM meta.deleted_record WHERE object_id = @id", ("@id", id));
                    file.Append("  ").Append(table).Append(':').Append(id.ToString("D")).Append(present > 0 ? " present" : " gone")
                        .Append(", deleted_record entries=").Append(tracked.ToString(CultureInfo.InvariantCulture)).Append('\n');
                    file.Append(Indent(await RowsAsync(kit, "audit", "SELECT action, operation, userid FROM data.audit WHERE objectid = @id", ("@id", id))));
                }
                var dumps = await TestSql.CountAsync(kit.ConnectionString, $"SELECT COUNT(*) FROM data.{TestEntities.PipeLog2}");
                file.Append("  step dumps: ").Append(dumps.ToString(CultureInfo.InvariantCulture)).Append('\n');
                await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
            }

            // The control: a Delete through the service runs the registered steps (two dumps).
            var control = await RowAsync(690, Sensor, "control sensor", null);
            await kit.Admin.DeleteAsync(Sensor, control);
            file.Append("=== control: Delete of a sensor through the service ===\n");
            await ReportAsync((Sensor, control));

            // 1. Expired rows of two elastic tables, with rows kept (no time to live; not expired yet at the sweep's instant).
            var a = await RowAsync(600, Sensor, "expired sensor in a partition", 60, "ed1-ttl-1");
            var b = await RowAsync(601, Sensor, "expired sensor", 60);
            var c = await RowAsync(602, Log, "expired log", 60);
            var keep1 = await RowAsync(603, Sensor, "sensor without ttl", null);
            var keep2 = await RowAsync(604, Sensor, "sensor ttl 3600", 3600);
            var logger = new RecordingLogger();
            file.Append("=== expired rows of two elastic tables ===\n  count: ").Append((await PurgeAsync(logger: logger)).ToString(CultureInfo.InvariantCulture)).Append('\n');
            await ReportAsync((Sensor, a), (Sensor, b), (Log, c), (Sensor, keep1), (Sensor, keep2));
            file.Append("  warnings: ").Append(logger.Lines.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
            await ForgetRowsAsync(kit, [a, b, c, keep1, keep2]);

            // 2. A row renewed between the sweep's read and its delete: the renewal holds the row until the sweep waits on it.
            var renewed = await RowAsync(610, Sensor, "renewed sensor", 60);
            var expired = await RowAsync(611, Sensor, "expired sensor beside it", 60);
            int renewedCount;
            await using (var renewal = await TestProvider.OpenAsync(kit.ConnectionString))
            {
                int spid;
                await using (var cmd = TestSql.Command(renewal, TestSql.SessionIdQuery)) spid = Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
                Task<int> purge;
                await using (var tx = await renewal.BeginTransactionAsync())
                {
                    await using (var cmd = TestSql.Command(renewal, $"UPDATE data.{Sensor} SET modifiedon = @on WHERE {SensorId} = @id", ("@on", SweepBase.AddSeconds(30)), ("@id", renewed)))
                    {
                        cmd.Transaction = tx;
                        await cmd.ExecuteNonQueryAsync();
                    }
                    purge = Task.Run(() => PurgeAsync());
                    var deadline = DateTime.UtcNow.AddSeconds(30);
                    while (await TestSql.CountAsync(kit.ConnectionString, TestSql.BlockedByQuery, ("@spid", spid)) == 0)
                    {
                        purge.IsCompleted.Should().BeFalse("the sweep must wait for the renewal's transaction");
                        DateTime.UtcNow.Should().BeBefore(deadline);
                        await Task.Delay(20);
                    }
                    await tx.CommitAsync();
                }
                renewedCount = await purge;
            }
            file.Append("=== a row renewed between the read and the delete ===\n  count: ").Append(renewedCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
            await ReportAsync((Sensor, renewed), (Sensor, expired));
            await ForgetRowsAsync(kit, [renewed, expired]);

            // 3. Rows whose delete fails (a trigger refuses the poison rows): skipped and logged, the others deleted.
            await kit.ExecAsync(TestProvider.IsPostgres
                ? $"""
                  CREATE OR REPLACE FUNCTION data."{trigger}"() RETURNS trigger LANGUAGE plpgsql AS $$
                  BEGIN IF OLD.new_name = 'poison' THEN RAISE EXCEPTION 'forced failure'; END IF; RETURN OLD; END $$;
                  CREATE TRIGGER "{trigger}" AFTER DELETE ON data."{Log}" FOR EACH ROW EXECUTE FUNCTION data."{trigger}"();
                  """
                : $"CREATE OR ALTER TRIGGER data.[{trigger}] ON data.[{Log}] AFTER DELETE AS "
                  + "IF EXISTS (SELECT 1 FROM deleted WHERE new_name = 'poison') THROW 51000, 'forced failure', 1;");
            var poison1 = await RowAsync(620, Log, "poison log 1", 60, name: "poison");
            var poison2 = await RowAsync(621, Log, "poison log 2", 60, name: "poison");
            var good = await RowAsync(622, Log, "good log", 60);
            var goodSensor = await RowAsync(623, Sensor, "good sensor", 60);
            logger = new RecordingLogger();
            file.Append("=== rows whose delete fails ===\n  count: ").Append((await PurgeAsync(logger: logger)).ToString(CultureInfo.InvariantCulture)).Append('\n');
            await ReportAsync((Log, poison1), (Log, poison2), (Log, good), (Sensor, goodSensor));
            file.Append("  warnings: ").Append(logger.Lines.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
            foreach (var line in logger.Lines.Select(l => kit.Normalize(l)).Order(StringComparer.Ordinal)) file.Append("    ").Append(line).Append('\n');

            // 4. Inside a caller's transaction: rolled back, committed, and with a failing row (the trigger is still there).
            await ForgetRowsAsync(kit, [poison1, poison2, good, goodSensor]);
            foreach (var (label, commit, poisoned) in new[] { ("rolled back", false, false), ("committed", true, false), ("with a failing row, rolled back", false, true) })
            {
                var n = label switch { "rolled back" => 630, "committed" => 640, _ => 650 };
                var x = await RowAsync(n, Sensor, $"sensor ({label})", 60);
                var y = await RowAsync(n + 1, Log, $"log ({label})", 60);
                var z = poisoned ? await RowAsync(n + 2, Log, $"poison log ({label})", 60, name: "poison") : Guid.Empty;
                file.Append("=== inside a caller's transaction, ").Append(label).Append(" ===\n");
                await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
                await using (var tx = await conn.BeginTransactionAsync())
                {
                    var session = new DataSession(conn, tx);
                    try
                    {
                        var count = await PurgeAsync(session);
                        file.Append("  count: ").Append(count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                    }
                    catch (Exception ex)
                    {
                        file.Append("  throws: ").Append(ex is DbException ? "a DbException" : ex.GetType().Name).Append('\n');
                    }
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
                }
                if (poisoned) await ReportAsync((Sensor, x), (Log, y), (Log, z));
                else await ReportAsync((Sensor, x), (Log, y));
                await ForgetRowsAsync(kit, new[] { x, y, z }.Where(i => i != Guid.Empty));
            }

            CoreDump.AssertGolden("ttl.txt", kit.Normalize(file.ToString()), Golden);
        }
        finally
        {
            await kit.ExecAsync(TestProvider.IsPostgres
                ? $"""DROP TRIGGER IF EXISTS "{trigger}" ON data."{Log}"; DROP FUNCTION IF EXISTS data."{trigger}"();"""
                : $"DROP TRIGGER IF EXISTS data.[{trigger}]");
            await kit.Admin.UpdateAsync(new Entity("organization", organization) { ["isauditenabled"] = audit is true or 1 or (byte)1 });
            await PluginTestHelper.ClearAsync(fx);
            await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
            await ForgetRowsAsync(kit, mine);
            await ResumeSweepAsync(sweep);
        }
    }

    // ---- the steps --------------------------------------------------------------------------------------------------------------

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

    private static async Task ForgetEndpointAsync(CoreScenarioKit kit, Guid endpoint)
    {
        await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.sdkmessageprocessingstep WHERE eventhandler = @id", ("@id", endpoint));
        if (await TestSql.CountAsync(kit.ConnectionString, $"SELECT COUNT(*) FROM data.{ServiceEndpointSchema.Table} WHERE serviceendpointid = @id",
                ("@id", endpoint)) > 0)
            await kit.Admin.DeleteAsync(ServiceEndpointSchema.Table, endpoint);
        await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM meta.serviceendpoint_secret WHERE serviceendpointid = @id", ("@id", endpoint));
        kit.Services.GetRequiredService<StepRegistry>().Invalidate();
    }

    /// <summary>
    /// Review Focus 1, 3 and 5 (<c>steps.txt</c>): the catalog rows of Create, Update, Delete, Retrieve and RetrieveMultiple on
    /// <c>new_ed1sensor</c> and of Create on <c>new_ed1reading</c>; synchronous pre-operation (20) and post-operation (40) steps with the
    /// context dump plug-in of <c>PluginContextGoldenTests</c> on Create, Update, Delete and Retrieve of <c>new_ed1sensor</c> and on Create
    /// of <c>new_ed1reading</c>, a second pre-operation step on the sensor's Create that adds <c>new_value</c> (7) to the Target, and
    /// <c>AttributeOrderPlugin</c> at 40 on both Creates (the Target's columns in their order); a synchronous pre-operation webhook step
    /// (the baseline) on the sensor's Create and Update. Through the service and the pipeline: the sensor's Create, its Update by key and
    /// by the <c>partitionId</c> parameter, its Delete and Retrieve by key, the reading's Create with a lookup by key; per call the dumps
    /// (<c>PrimaryEntityName</c>, <c>InputParameters</c> by name with CLR types, the Target's tokens), the column order, the deliveries
    /// (<c>MessageName</c>, <c>PrimaryEntityName</c>, <c>InputParameters</c> names) and the stored row. Then the per-stage commit: a
    /// post-operation step that throws on both Creates, and the row present or not after a first-level elastic Create (service,
    /// pipeline), the same Create in a transaction it does not own (rolled back) and a standard table's Create.
    /// </summary>
    [Fact]
    public async Task Steps_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTablesAsync(kit);
        await kit.EnsurePipeAsync();
        const string P = "ed1-steps-1";
        var endpoint = Fixed(790);
        var mine = Hundred(7);
        await ForgetEndpointAsync(kit, endpoint);
        await ForgetRowsAsync(kit, mine);
        var pipelineOptions = kit.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<PipelineOptions>>().Value;
        var allowAnyPort = pipelineOptions.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        var file = new StringBuilder();
        try
        {
            kit.Name(endpoint, "endpoint");
            foreach (var (message, table) in new[] { ("Create", Sensor), ("Update", Sensor), ("Delete", Sensor), ("Retrieve", Sensor), ("RetrieveMultiple", Sensor), ("Create", Reading) })
            {
                var messages = await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.sdkmessage WHERE sdkmessageid = @id",
                    ("@id", SdkMessageCatalog.MessageId(message)));
                var filters = await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.sdkmessagefilter WHERE sdkmessagefilterid = @id",
                    ("@id", SdkMessageCatalog.FilterId(message, table)));
                file.Append("catalog ").Append(message).Append(" on ").Append(table).Append(": sdkmessage rows=").Append(messages.ToString(CultureInfo.InvariantCulture))
                    .Append(", sdkmessagefilter rows=").Append(filters.ToString(CultureInfo.InvariantCulture))
                    .Append(", IsEventOn=").Append(SdkMessageCatalog.IsEventOn(message, kit.Store.GetTable(table)!) ? "true" : "false").Append('\n');
            }

            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.ContextDumpPlugin");
            var setType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.SetTypedAttributePlugin");
            var orderType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.AttributeOrderPlugin");
            async Task RegisterAsync(string label, Func<Task<Guid>> register)
            {
                try
                {
                    await register();
                    file.Append(label).Append(": registered\n");
                }
                catch (Exception ex)
                {
                    file.Append(FaultLine("service", label, null, Unwrap(ex)));
                }
            }
            foreach (var (message, table) in new[] { ("Create", Sensor), ("Update", Sensor), ("Delete", Sensor), ("Retrieve", Sensor), ("Create", Reading) })
                foreach (var stage in new[] { 20, 40 })
                    await RegisterAsync($"dump step on {message} of {table} at {stage}",
                        () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, table, stage, config: TestEntities.PipeLog2));
            await RegisterAsync($"step adding new_value on Create of {Sensor} at 20 (rank 2)",
                () => PluginTestHelper.RegisterStepAsync(kit.Admin, setType, "Create", Sensor, 20, rank: 2, config: "new_value=int:7"));
            foreach (var table in new[] { Sensor, Reading })
                await RegisterAsync($"column order step on Create of {table} at 40 (rank 2)",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, orderType, "Create", table, 40, rank: 2, config: TestEntities.PipeLog));

            pipelineOptions.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, endpoint)
            {
                ["name"] = "ed1-steps hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "k3y",
            });
            foreach (var message in new[] { "Create", "Update" })
                await RegisterAsync($"webhook step on {message} of {Sensor} at 20",
                    () => WebhookDeliveryTests.CreateWebhookStepAsync(kit.Admin, endpoint, message, Sensor, 20));
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();

            async Task ReportAsync()
            {
                var dumps = await DumpsAsync(kit);
                file.Append("  dumps: ").Append(dumps.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                foreach (var (name, data) in dumps)
                    file.Append("  --- dump ").Append(name).Append(" ---\n").Append(Indent(Block(data, "PrimaryEntityName") + Block(data, "InputParameters")));
                await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
                foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT pb_name, pb_data FROM data.{TestEntities.PipeLog}"))
                    file.Append("  column order ").Append((string)row[0]!).Append(": ").Append(((string)row[1]!).Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", " | ", StringComparison.Ordinal)).Append('\n');
                await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog}");
                var requests = receiver.Requests.ToList();
                receiver.Requests.Clear();
                file.Append("  webhooks: ").Append(requests.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                foreach (var request in requests)
                    file.Append("    ").Append(request.Headers.GetValueOrDefault("x-ms-dynamics-request-name") ?? "null")
                        .Append(": MessageName=").Append(request.Body.GetProperty("MessageName").GetString())
                        .Append(", PrimaryEntityName=").Append(request.Body.GetProperty("PrimaryEntityName").GetString())
                        .Append(", InputParameters=[").Append(string.Join(", ", request.Body.GetProperty("InputParameters").EnumerateArray()
                            .Select(e => e.GetProperty("key").GetString()).Order(StringComparer.Ordinal))).Append("]\n");
                receiver.Errors.Should().BeEmpty();
            }

            var paths = Paths();
            await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
            await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog}");
            for (var p = 0; p < 2; p++)
            {
                var (path, run) = paths[p];
                // Per path p: 700 + 30p the created sensor, +1 updated by key, +2 updated by the parameter, +3 deleted, +4 retrieved,
                // +5 the sensor the reading names, +6 the reading.
                Guid Id(int k) => Fixed(700 + 30 * p + k);
                string[] labels = ["created sensor", "sensor updated by key", "sensor updated by the parameter", "deleted sensor", "retrieved sensor", "named sensor", "reading"];
                for (var k = 0; k < labels.Length; k++) kit.Name(Id(k), labels[k] + " " + path);
                file.Append("=== ").Append(path).Append(" ===\n");
                var calls = new (string Name, Func<Task> Arrange, Func<OrganizationRequest> Request, Guid Row, string Table)[]
                {
                    ($"Create of {Sensor} in a partition", () => Task.CompletedTask,
                        () => new CreateRequest { Target = new Entity(Sensor, Id(0)) { ["new_name"] = "ed1-steps", [Pid] = P } }, Id(0), Sensor),
                    ($"Update of {Sensor} by key", () => kit.Admin.CreateAsync(NewSensor(Id(1), P, name: "ed1-steps")),
                        () => new UpdateRequest { Target = new Entity(Sensor, Keys(Id(1), P)) { ["new_value"] = 2 } }, Id(1), Sensor),
                    ($"Update of {Sensor} by the partitionId parameter", () => kit.Admin.CreateAsync(NewSensor(Id(2), P, name: "ed1-steps")),
                        () => With(new UpdateRequest { Target = new Entity(Sensor, Id(2)) { ["new_value"] = 2 } }, (PartitionParameter, P)), Id(2), Sensor),
                    ($"Delete of {Sensor} by key", () => kit.Admin.CreateAsync(NewSensor(Id(3), P, name: "ed1-steps")),
                        () => new DeleteRequest { Target = new EntityReference(Sensor, Keys(Id(3), P)) }, Id(3), Sensor),
                    ($"Retrieve of {Sensor} by key", () => kit.Admin.CreateAsync(NewSensor(Id(4), P, name: "ed1-steps")),
                        () => new RetrieveRequest { Target = new EntityReference(Sensor, Keys(Id(4), P)), ColumnSet = new ColumnSet(Pid, "new_value") }, Id(4), Sensor),
                    ($"Create of {Reading} with new_sensorid by key", () => kit.Admin.CreateAsync(NewSensor(Id(5), P, name: "ed1-steps")),
                        () => new CreateRequest
                        {
                            Target = new Entity(Reading, Id(6)) { ["new_name"] = "ed1-steps", [SensorLookup] = new EntityReference(Sensor, Keys(Id(5), P)) },
                        }, Id(6), Reading),
                };
                foreach (var (name, arrange, request, row, table) in calls)
                {
                    await arrange();
                    // The arrangement's own steps (the dumps of its Create) are not the call's.
                    await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
                    await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog}");
                    receiver.Requests.Clear();
                    var (response, fault) = await run(kit, request());
                    file.Append(FaultLine(path, name, response, fault));
                    await ReportAsync();
                    file.Append(table == Sensor
                        ? await SensorRowsAsync(kit, row)
                        : await RowsAsync(kit, "stored " + Reading, $"SELECT {ReadingId}, {SensorLookup}, {SensorPid} FROM data.{Reading} WHERE {ReadingId} = @id", ("@id", row)));
                }
            }

            // The per-stage commit (Review Focus 5): a post-operation step that throws on both Creates, nothing else registered.
            await PluginTestHelper.ClearAsync(fx);
            await ForgetEndpointAsync(kit, endpoint);
            var throwAssembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var throwType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, throwAssembly, "Xrmd.TestPlugins.ThrowPlugin");
            foreach (var table in new[] { Sensor, Reading })
                await RegisterAsync($"throwing step on Create of {table} at 40",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, throwType, "Create", table, 40, config: "invalid:ed1 stop"));
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            file.Append("=== the per-stage commit ===\n");
            var (first, firstPipeline, nested, standard) = (Fixed(760), Fixed(761), Fixed(762), Fixed(763));
            kit.Name(first, "first-level sensor (service)");
            kit.Name(firstPipeline, "first-level sensor (pipeline)");
            kit.Name(nested, "sensor in a caller's transaction");
            kit.Name(standard, "reading (standard)");
            Entity Created(Guid id) => new(Sensor, id) { ["new_name"] = "ed1-steps", [Pid] = P };
            var (r1, f1) = await ViaServiceAsync(kit, new CreateRequest { Target = Created(first) });
            file.Append(FaultLine("service", "first-level Create of " + Sensor, r1, f1)).Append(await SensorRowsAsync(kit, first));
            var (r2, f2) = await ViaPipelineAsync(kit, new CreateRequest { Target = Created(firstPipeline) });
            file.Append(FaultLine("pipeline", "first-level Create of " + Sensor, r2, f2)).Append(await SensorRowsAsync(kit, firstPipeline));
            await using (var scope = kit.Services.CreateAsyncScope())
            await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
            await using (var tx = await conn.BeginTransactionAsync())
            {
                var session = new DataSession(conn, tx);
                var executor = scope.ServiceProvider.GetRequiredService<PipelineExecutor>();
                Exception? fault = null;
                try
                {
                    await executor.ExecuteAsync(new CreateRequest { Target = Created(nested) },
                        new InvocationContext(kit.Caller, kit.Caller.UserId, 2, null, session, Guid.NewGuid()), default);
                }
                catch (Exception ex)
                {
                    fault = Unwrap(ex);
                }
                await tx.RollbackAsync();
                session.RolledBack();
                file.Append(FaultLine("pipeline", $"Create of {Sensor} in a caller's transaction (depth 2), the caller rolls back", null, fault));
            }
            file.Append(await SensorRowsAsync(kit, nested));
            var (r4, f4) = await ViaServiceAsync(kit, new CreateRequest { Target = new Entity(Reading, standard) { ["new_name"] = "ed1-steps" } });
            file.Append(FaultLine("service", "first-level Create of " + Reading, r4, f4))
                .Append(await RowsAsync(kit, "stored " + Reading, $"SELECT {ReadingId} FROM data.{Reading} WHERE {ReadingId} = @id", ("@id", standard)));

            CoreDump.AssertGolden("steps.txt", kit.Normalize(Tokens(file.ToString())), Golden);
        }
        finally
        {
            await PluginTestHelper.ClearAsync(fx);
            await ForgetEndpointAsync(kit, endpoint);
            pipelineOptions.WebhookAllowAnyPort = allowAnyPort;
            await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
            await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog}");
            await ForgetRowsAsync(kit, mine);
        }
    }

    // ---- S.2e4d1, Task 2: the keys and the write rules on the model --------------------------------------------------------------

    internal static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }

    /// <summary>The text of the golden <paramref name="name"/> (read only: the probes above keep it byte-identical).</summary>
    private static string GoldenText(string name) => File.ReadAllText(Path.Combine(RepositoryRoot(), "tests", "fixtures", Golden, name));

    /// <summary>The fault <paramref name="call"/> raises (none when it returns).</summary>
    private static XrmdFaultException? FaultOf(Action call)
    {
        try
        {
            call();
            return null;
        }
        catch (XrmdFaultException ex)
        {
            return ex;
        }
    }

    /// <summary>Key attributes (or parameters) in the order given, the model's ordinal dictionary.</summary>
    private static Dictionary<string, object?> ModelKeys(params (string Name, object? Value)[] pairs)
    {
        var keys = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in pairs) keys[name] = value;
        return keys;
    }

    /// <summary>A model Retrieve holding <paramref name="parameters"/> in order.</summary>
    private static ModelRequest ModelRetrieve(params (string Name, object? Value)[] parameters)
    {
        var request = new ModelRequest { Name = "Retrieve" };
        foreach (var (name, value) in parameters) request.Parameters[name] = value;
        return request;
    }

    /// <summary>
    /// Review Focus 1 and 2 on the model: <see cref="ElasticRecordKey.From(TableDefinition, Guid, IDictionary{string, object?}?, ModelRequest?, ModelRecord?)"/>,
    /// <c>Of</c> and both <c>Normalize</c> overloads on <c>new_ed1sensor</c> with model inputs give the key of each case and the fault of
    /// the matching <c>keys.txt</c> case (its service line, ids by role); <c>Normalize</c> of a Create by key fills the id and appends
    /// <c>partitionid</c> last, and fills the id of a lookup value given by key; nothing crosses to the SDK.
    /// </summary>
    [Fact]
    public async Task Keys_are_on_the_model()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTablesAsync(kit);
        const string P = "ed1-keys-1", P2 = "ed1-keys-2", P3 = "ed1-keys-3";
        var golden = GoldenText("keys.txt");
        var table = kit.Store.GetTable(Sensor)!;
        var account = kit.Store.GetTable("account")!;
        var (row, created, other) = (Fixed(100), Fixed(101), Fixed(102));
        kit.Name(row, "row service");
        kit.Name(created, "new service");
        kit.Name(other, "other service");
        var sensorKey = ModelKeys((SensorId, row), (Pid, P));
        using var count = CoreSdkBridges.CountCrossings();

        // The keys: from the key attributes, then the partitionId parameter (the last non-null one, any case), then the Target's value.
        ElasticRecordKey.From(table, Guid.Empty, ModelKeys((SensorId, row), (Pid, P)), null).Should().Be(new ElasticRecordKey(row, P));
        ElasticRecordKey.From(table, Guid.Empty, ModelKeys((SensorId, row)), null).Should().Be(new ElasticRecordKey(row, null));
        ElasticRecordKey.From(table, Guid.Empty, ModelKeys((SensorId, row.ToString("D")), (Pid, P)), null).Should().Be(new ElasticRecordKey(row, P));
        ElasticRecordKey.From(table, row, null, ModelRetrieve((PartitionParameter, P), ("PartitionId", P2))).Should().Be(new ElasticRecordKey(row, P2));
        ElasticRecordKey.From(table, row, null, ModelRetrieve((PartitionParameter, null))).Should().Be(new ElasticRecordKey(row, null));
        var valued = new ModelRecord(Sensor, row) { [Pid] = P3 };
        ElasticRecordKey.From(table, row, ModelKeys((Pid, P)), ModelRetrieve((PartitionParameter, P2)), valued).Should().Be(new ElasticRecordKey(row, P));
        ElasticRecordKey.From(table, row, null, ModelRetrieve((PartitionParameter, P2)), valued).Should().Be(new ElasticRecordKey(row, P2));
        ElasticRecordKey.From(table, row, null, null, valued).Should().Be(new ElasticRecordKey(row, P3));
        ElasticRecordKey.From(table, Guid.Empty, ModelKeys((SensorId, row), (Pid, "")), null).Should().Be(new ElasticRecordKey(row, ""));
        ElasticRecordKey.From(table, Guid.Empty, ModelKeys((SensorId, row), (Pid, "  ")), null).Should().Be(new ElasticRecordKey(row, "  "));
        ElasticRecordKey.From(table, Guid.Empty, ModelKeys((SensorId, row), (Pid, P + " ")), null).Should().Be(new ElasticRecordKey(row, P + " "));
        ElasticRecordKey.Of(table, new RecordReference { LogicalName = Sensor, KeyAttributes = ModelKeys((SensorId, row), (Pid, P)) }, null)
            .Should().Be(new ElasticRecordKey(row, P));
        ElasticRecordKey.Of(account, new RecordReference { LogicalName = "account", Id = row }, ModelRetrieve((PartitionParameter, P))).Should().BeNull();

        // The refusals: each the fault of its keys.txt case.
        var refusals = new List<(string Case, Action Call)>
        {
            ("key attributes on a standard table (record)",
                () => ElasticRecordKey.Of(account, new RecordReference { LogicalName = "account", KeyAttributes = ModelKeys(("accountnumber", "ed1")) }, null)),
            ("key attributes on a standard table (lookup value)", () => ElasticRecordKey.Normalize(table, new ModelRecord(Sensor, created)
            {
                ["new_name"] = "ed1", [Pid] = P, [AccountLookup] = new RecordReference { LogicalName = "account", KeyAttributes = ModelKeys(("accountnumber", "ed1")) },
            }, true, kit.Store.GetTable)),
            ("unknown key attribute", () => ElasticRecordKey.From(table, Guid.Empty, ModelKeys(("new_name", "ed1")), null)),
            ("two key attributes differing only in case", () => ElasticRecordKey.From(table, Guid.Empty, ModelKeys((SensorId, row), (Pid, P), ("PartitionId", P)), null)),
            ("key id an int", () => ElasticRecordKey.From(table, Guid.Empty, ModelKeys((SensorId, 5), (Pid, P)), null)),
            ("key id an EntityReference",
                () => ElasticRecordKey.From(table, Guid.Empty, ModelKeys((SensorId, new RecordReference { LogicalName = Sensor, Id = row }), (Pid, P)), null)),
            ("ids differ: the id and the key", () => ElasticRecordKey.Normalize(table,
                new ModelRecord(Sensor, other) { KeyAttributes = ModelKeys((SensorId, row), (Pid, P)), ["new_value"] = 2 }, false, kit.Store.GetTable)),
            ("ids differ: the id and the pk value", () => ElasticRecordKey.Normalize(table,
                new ModelRecord(Sensor, row) { [SensorId] = other, [Pid] = P, ["new_value"] = 2 }, false, kit.Store.GetTable)),
            ("ids differ: the key and the pk value", () => ElasticRecordKey.Normalize(table,
                new ModelRecord(Sensor) { KeyAttributes = ModelKeys((SensorId, row), (Pid, P)), [SensorId] = other, ["new_value"] = 2 }, false, kit.Store.GetTable)),
            ("partition an int", () => ElasticRecordKey.From(table, Guid.Empty, ModelKeys((SensorId, row), (Pid, 5)), null)),
            ("partition of 101 characters", () => ElasticRecordKey.From(table, Guid.Empty, ModelKeys((SensorId, row), (Pid, new string('x', 101))), null)),
            ("partition a/b", () => ElasticRecordKey.From(table, Guid.Empty, ModelKeys((SensorId, row), (Pid, "a/b")), null)),
            ("partitionId not a string", () => ElasticRecordKey.From(table, row, null, ModelRetrieve((PartitionParameter, 5)))),
            ("key partition and partitionid value of a Create differ", () => ElasticRecordKey.Normalize(table,
                new ModelRecord(Sensor) { KeyAttributes = ModelKeys((SensorId, created), (Pid, P)), ["new_name"] = "ed1", [Pid] = P2 }, true, kit.Store.GetTable)),
        };
        foreach (var (name, call) in refusals)
        {
            var fault = FaultOf(call);
            fault.Should().NotBeNull(name);
            golden.Should().Contain(kit.Normalize(FaultLine("service", name, null, fault)), name);
        }

        // Normalize of a Create by key: the id and partitionid (appended last) filled, the key attributes kept.
        var create = new ModelRecord(Sensor) { ["new_name"] = "ed1", ["new_value"] = 1, KeyAttributes = ModelKeys((SensorId, created), (Pid, P)) };
        ElasticRecordKey.Normalize(table, create, isCreate: true, kit.Store.GetTable);
        create.Id.Should().Be(created);
        create.Attributes.Keys.Should().Equal("new_name", "new_value", Pid);
        create[Pid].Should().Be(P);
        create.KeyAttributes.Keys.Should().Equal(SensorId, Pid);
        // An Update by key: the id filled, no partitionid value added.
        var update = new ModelRecord(Sensor) { ["new_value"] = 2, KeyAttributes = ModelKeys((SensorId, row), (Pid, P)) };
        ElasticRecordKey.Normalize(table, update, isCreate: false, kit.Store.GetTable);
        update.Id.Should().Be(row);
        update.Attributes.Keys.Should().Equal("new_value");
        // A lookup value by key on a standard table's row: its id filled in place.
        var lookup = new RecordReference { LogicalName = Sensor, KeyAttributes = ModelKeys((SensorId, row), (Pid, P)) };
        ElasticRecordKey.Normalize(kit.Store.GetTable(Reading)!, new ModelRecord(Reading) { ["new_name"] = "ed1", [SensorLookup] = lookup }, true, kit.Store.GetTable);
        lookup.Id.Should().Be(row);
        // A reference by key: its id filled in place.
        var reference = new RecordReference { LogicalName = Sensor, KeyAttributes = sensorKey };
        ElasticRecordKey.Normalize(table, reference);
        reference.Id.Should().Be(row);

        count.Value.Should().Be(0, "the keys are on the model");
    }

    /// <summary>
    /// The write rules on the model: <see cref="ElasticWriteRules"/> on <c>new_ed1sensor</c> with model records gives the faults of the
    /// matching <c>writes.txt</c> cases (the time to live, JSON not well-formed, a deep insert, <c>partitionid</c> changed, sharing); a Memo
    /// holding text that is not JSON passes; <c>account</c> passes every check; nothing crosses to the SDK.
    /// </summary>
    [Fact]
    public async Task Write_rules_are_on_the_model()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTablesAsync(kit);
        const string P = "ed1-writes-1", P2 = "ed1-writes-2", Broken = """{"a":""";
        var writes = GoldenText("writes.txt");
        var table = kit.Store.GetTable(Sensor)!;
        var account = kit.Store.GetTable("account")!;
        ModelRecord Deep(string logicalName)
        {
            var record = new ModelRecord(logicalName) { ["new_name"] = "ed1-writes" };
            record.RelatedRecords[new Xrmd.Model.Records.RelationshipName(SensorToReading, null)] = new Xrmd.Model.Records.RecordCollection
            {
                Records = [new ModelRecord(Reading) { ["new_name"] = "ed1-deep" }],
            };
            return record;
        }
        using var count = CoreSdkBridges.CountCrossings();

        var refusals = new List<(string Line, Action Call)>
        {
            // The rule's own text, which the pipeline and the boundary show on Update (the service's validation answers first).
            // The Create case reuses that Update line: on Create every path answers with the validation's own range text before
            // the rule runs, so writes.txt holds the rule's text only on Update, and the rule words it the same for both.
            ("pipeline ttlinseconds 0 on Update", () => ElasticWriteRules.DemandWrite(table, new ModelRecord(Sensor) { [Ttl] = 0 }, true)),
            ("pipeline ttlinseconds 0 on Update", () => ElasticWriteRules.DemandWrite(table, new ModelRecord(Sensor) { [Ttl] = 0 }, false)),
            ("service new_payload {\"a\":", () => ElasticWriteRules.DemandWrite(table, new ModelRecord(Sensor) { ["new_payload"] = Broken }, true)),
            ("service new_payload {\"a\": on Update", () => ElasticWriteRules.DemandWrite(table, new ModelRecord(Sensor) { ["new_payload"] = Broken }, false)),
            ("service deep insert", () => ElasticWriteRules.DemandWrite(table, Deep(Sensor), true)),
            ("service deep insert", () => ElasticWriteRules.DemandNoRelatedEntities(Deep(Sensor))),
            ("service partitionid changed on Update", () => ElasticWriteRules.DemandUpdate(table, new ModelRecord(Sensor) { [Pid] = P2 }, P)),
            ("service GrantAccess on a row", () => ElasticWriteRules.DemandShareable(table)),
        };
        foreach (var (line, call) in refusals)
        {
            var fault = FaultOf(call);
            fault.Should().NotBeNull(line);
            var at = line.IndexOf(' ', StringComparison.Ordinal);
            writes.Should().Contain(FaultLine(line[..at], line[(at + 1)..], null, fault), line);
        }
        FaultOf(() => ElasticWriteRules.DemandCreate(table, new ModelRecord(Sensor) { [Pid] = 5 }))!.Message
            .Should().Be("Invalid partitionid value: it must be a string.");
        // ttlinseconds -1: writes.txt holds no line of the rule's text for it (the validation answers first on Create, and Update
        // probes only 0), so the fault is checked against the rule's text of the 0 line, its value replaced.
        var ttlRule = writes.Split('\n').Single(l => l.StartsWith("pipeline ttlinseconds 0 on Update: ", StringComparison.Ordinal));
        var ttlText = ttlRule[(ttlRule.LastIndexOf('|') + 1)..];
        ttlText.Should().EndWith(", got 0.");
        foreach (var isCreate in new[] { true, false })
        {
            var minusOne = FaultOf(() => ElasticWriteRules.DemandWrite(table, new ModelRecord(Sensor) { [Ttl] = -1 }, isCreate));
            minusOne.Should().NotBeNull($"ttlinseconds -1 (isCreate {isCreate})");
            minusOne!.HttpStatus.Should().Be(400);
            minusOne.Message.Should().StartWith(ttlText[..^"0.".Length]).And.Contain("got -1.");
        }

        foreach (var (column, value) in new (string, object?)[]
                 {
                     (Ttl, 1), (Ttl, int.MaxValue), ("new_payload", """{"a":1}"""), ("new_payload", "[]"), ("new_payload", "\"x\""),
                     ("new_payload", null), ("new_notes", Broken), (Pid, P),
                 })
        {
            FaultOf(() => ElasticWriteRules.DemandWrite(table, new ModelRecord(Sensor) { [column] = value }, true)).Should().BeNull($"{column} {value}");
            FaultOf(() => ElasticWriteRules.DemandWrite(table, new ModelRecord(Sensor) { [column] = value }, false)).Should().BeNull($"{column} {value}");
        }
        FaultOf(() => ElasticWriteRules.DemandUpdate(table, new ModelRecord(Sensor) { [Pid] = P, ["new_value"] = 2 }, P)).Should().BeNull();
        var accountRow = Deep("account");
        accountRow["name"] = Broken;
        accountRow[Ttl] = 0;
        FaultOf(() => ElasticWriteRules.DemandWrite(account, accountRow, true)).Should().BeNull("a standard table passes every check");
        FaultOf(() => ElasticWriteRules.DemandUpdate(account, accountRow, P)).Should().BeNull("a standard table passes every check");
        FaultOf(() => ElasticWriteRules.DemandShareable(account)).Should().BeNull("a standard table is shared");

        count.Value.Should().Be(0, "the write rules are on the model");
    }

    /// <summary>
    /// The four former <c>CoreSdkBridgeTests</c> cases of the key normalisation and the write rules (Decision 6), on the model members
    /// with the same inputs and outcomes, and no crossing.
    /// </summary>
    [Fact]
    public async Task Rows_rules_moved_from_the_bridge()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await kit.EnsureElasticTableAsync();
        var elastic = kit.Store.GetTable("new_crgelastic")!;
        using var count = CoreSdkBridges.CountCrossings();

        // NormalizeElasticKeys on a standard table without keys: nothing filled.
        var contact = new ModelRecord("contact") { ["lastname"] = "crb" };
        FaultOf(() => ElasticRecordKey.Normalize(kit.Store.GetTable("contact")!, contact, true, kit.Store.GetTable)).Should().BeNull();
        contact.Id.Should().Be(Guid.Empty);

        // NormalizeElasticKeys when it applies: the id and the partitionid filled from the key.
        var id = Guid.NewGuid();
        var record = new ModelRecord("new_crgelastic") { ["new_name"] = "crb" };
        record.KeyAttributes[SystemAttributes.PrimaryIdName(elastic)] = id;
        record.KeyAttributes[ElasticTables.PartitionId] = "crb-partition";
        FaultOf(() => ElasticRecordKey.Normalize(elastic, record, true, kit.Store.GetTable)).Should().BeNull();
        record.Id.Should().Be(id);
        record[ElasticTables.PartitionId].Should().Be("crb-partition");

        // DemandElasticWrite on a standard table: passes.
        FaultOf(() => ElasticWriteRules.DemandWrite(kit.Store.GetTable("contact")!, new ModelRecord("contact") { [ElasticTables.TtlInSeconds] = 0 }, true))
            .Should().BeNull();

        // DemandElasticWrite when it applies: refused (400).
        FaultOf(() => ElasticWriteRules.DemandWrite(elastic, new ModelRecord("new_crgelastic") { [ElasticTables.TtlInSeconds] = 0 }, true))
            .Should().BeOfType<XrmdFaultException>().Which.HttpStatus.Should().Be(400);

        count.Value.Should().Be(0, "the rules are on the model");
    }

    /// <summary>An SDK namespace, which a file on the model never names.</summary>
    internal static readonly Regex SdkNamespace = new(@"Microsoft\.(Xrm|Crm|PowerPlatform)\b");

    /// <summary>What a file on the model never holds: the SDK members of xrmverse, the SDK views and conversions, the SDK metadata types.</summary>
    internal static readonly string[] NotOnTheModel =
    [
        "Xrmd.Metadata.Sdk", "Xrmd.Abstractions.Sdk", "SdkView", "GetEntity(", "GetAllEntities(", "ToSdk(", "ToModel(", "EntityMetadata",
        "AttributeMetadata",
    ];

    /// <summary>
    /// The files Task 2 puts on the model name no SDK type (also not in a fully qualified name or a <c>cref</c>) and call no SDK view or
    /// conversion; the four elastic bridges they replace are gone.
    /// </summary>
    [Fact]
    public void Key_files_are_sdk_free()
    {
        string[] files = ["src/Xrmd.Core/Elastic/ElasticRecordKey.cs", "src/Xrmd.Core/Elastic/ElasticWriteRules.cs"];
        var sdk = SdkNamespace;
        foreach (var file in files)
        {
            var text = File.ReadAllText(Path.Combine(RepositoryRoot(), file));
            sdk.IsMatch(text).Should().BeFalse($"{file} names no SDK namespace");
            foreach (var name in NotOnTheModel) text.Should().NotContain(name, $"{file} is on the model");
        }
        var members = typeof(CoreSdkBridges)
            .GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        members.Should().NotContain(["ElasticKeyOf", "NormalizeElasticReference", "NormalizeElasticKeys", "DemandElasticWrite"]);
    }

    // ---- S.2e4d1, Task 3: the record steps on the model ---------------------------------------------------------------------------

    /// <summary>The fault <paramref name="call"/> raises (none when it completes).</summary>
    private static async Task<XrmdFaultException?> FaultOfAsync(Func<Task> call)
    {
        try
        {
            await call();
            return null;
        }
        catch (XrmdFaultException ex)
        {
            return ex;
        }
    }

    /// <summary>A model request named <paramref name="name"/> holding <paramref name="parameters"/> in order.</summary>
    private static ModelRequest ModelCall(string name, params (string Name, object? Value)[] parameters)
    {
        var request = new ModelRequest { Name = name };
        foreach (var (key, value) in parameters) request.Parameters[key] = value;
        return request;
    }

    /// <summary>
    /// Review Focus 2 on the model: in a session (rolled back), <see cref="ElasticRecords.BeforeUpdateAsync"/> and
    /// <see cref="ElasticRecords.BeforeDeleteAsync"/> on the <c>rows.txt</c> cases with model inputs give the outcome of each case's
    /// service line (the 404 text, the immutable-partition text; the id to delete); <see cref="ElasticRecords.FindAsync(DataSession, TableDefinition, ElasticRecordKey, bool, CancellationToken)"/>
    /// finds a row only in its own partition (a trailing space is another partition); <see cref="ElasticRecords.SessionTokenAsync"/> is
    /// <c>0:</c> and digits for an elastic row, null for a missing row and for <c>account</c>; nothing crosses to the SDK. That no write
    /// or read of a <c>rows.txt</c> case crosses on the in-process paths is checked by <see cref="Rows_are_todays"/> itself.
    /// </summary>
    [Fact]
    public async Task Record_steps_are_on_the_model()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTablesAsync(kit);
        const string P = "ed1-rows-1", P2 = "ed1-rows-2", Spaced = "ed1-rows-1 ";
        var golden = GoldenText("rows.txt");
        var table = kit.Store.GetTable(Sensor)!;
        var account = kit.Store.GetTable("account")!;
        await ForgetRowsAsync(kit, Hundred(3));
        try
        {
            var (a, b, n) = (Fixed(300), Fixed(301), Fixed(302));
            kit.Name(a, "row in a partition service");
            kit.Name(b, "row without a partition service");
            kit.Name(n, "new service");
            await kit.Admin.CreateAsync(NewSensor(a, P, name: "ed1-rows"));
            await kit.Admin.CreateAsync(NewSensor(b, null, name: "ed1-rows"));
            void Expect(string name, XrmdFaultException? fault)
            {
                if (fault is null) golden.Should().Contain($"\nservice {name}: OK ", name);
                else golden.Should().Contain("\n" + kit.Normalize(FaultLine("service", name, null, fault)), name);
            }
            await using (var session = await CoreSdkBridgeTests.Session.OpenAsync(kit.ConnectionString))
            {
                var s = session.S;
                using var count = CoreSdkBridges.CountCrossings();
                var updates = new List<(string Case, ModelRecord Target, ModelRequest Request)>
                {
                    ("Update by key", new ModelRecord(Sensor) { KeyAttributes = ModelKeys((SensorId, a), (Pid, P)), ["new_value"] = 2 }, ModelCall("Update")),
                    ("Update by the partitionId parameter", new ModelRecord(Sensor, a) { ["new_value"] = 2 }, ModelCall("Update", (PartitionParameter, P))),
                    ("Update by the partitionid value", new ModelRecord(Sensor, a) { [Pid] = P, ["new_value"] = 2 }, ModelCall("Update")),
                    ("Update in the wrong partition", new ModelRecord(Sensor) { KeyAttributes = ModelKeys((SensorId, a), (Pid, P2)), ["new_value"] = 2 }, ModelCall("Update")),
                    ("Update with a trailing space", new ModelRecord(Sensor) { KeyAttributes = ModelKeys((SensorId, a), (Pid, Spaced)), ["new_value"] = 2 }, ModelCall("Update")),
                    ("Update by id of the row without a partition", new ModelRecord(Sensor, b) { ["new_value"] = 2 }, ModelCall("Update")),
                    ("Precedence: the parameter names the row, a differing value is a change of partition",
                        new ModelRecord(Sensor, a) { [Pid] = P2, ["new_value"] = 5 }, ModelCall("Update", (PartitionParameter, P))),
                    ("Precedence: the key wins over the parameter",
                        new ModelRecord(Sensor) { KeyAttributes = ModelKeys((SensorId, a), (Pid, P)), ["new_value"] = 6 }, ModelCall("Update", (PartitionParameter, P2))),
                    ("Precedence: the parameter wins over the value",
                        new ModelRecord(Sensor, a) { [Pid] = P, ["new_value"] = 7 }, ModelCall("Update", (PartitionParameter, P2))),
                };
                foreach (var (name, target, request) in updates)
                    Expect(name, await FaultOfAsync(() => ElasticRecords.BeforeUpdateAsync(s, table, target, request, default)));

                var deletes = new List<(string Case, RecordReference Target, ModelRequest Request, Guid? Deleted)>
                {
                    ("Delete by key", new RecordReference { LogicalName = Sensor, KeyAttributes = ModelKeys((SensorId, a), (Pid, P)) }, ModelCall("Delete"), a),
                    ("Delete by the partitionId parameter", new RecordReference { LogicalName = Sensor, Id = a }, ModelCall("Delete", (PartitionParameter, P)), a),
                    ("Delete in the wrong partition", new RecordReference { LogicalName = Sensor, KeyAttributes = ModelKeys((SensorId, a), (Pid, P2)) }, ModelCall("Delete"), null),
                    ("Delete with a trailing space", new RecordReference { LogicalName = Sensor, KeyAttributes = ModelKeys((SensorId, a), (Pid, Spaced)) }, ModelCall("Delete"), null),
                    ("Delete by id of the row without a partition", new RecordReference { LogicalName = Sensor, Id = b }, ModelCall("Delete"), b),
                };
                foreach (var (name, target, request, deleted) in deletes)
                {
                    var id = Guid.Empty;
                    var fault = await FaultOfAsync(async () => id = await ElasticRecords.BeforeDeleteAsync(s, table, target, request, default));
                    Expect(name, fault);
                    if (deleted is { } expected) id.Should().Be(expected, name);
                }

                (await ElasticRecords.FindAsync(s, table, new ElasticRecordKey(a, P), lockRow: false, default)).Should().Be((true, P));
                (await ElasticRecords.FindAsync(s, table, new ElasticRecordKey(a, P2), lockRow: false, default)).Should().Be((false, (string?)null));
                (await ElasticRecords.FindAsync(s, table, new ElasticRecordKey(a, Spaced), lockRow: false, default)).Should().Be((false, (string?)null));
                (await ElasticRecords.FindAsync(s, table, new ElasticRecordKey(a, null), lockRow: false, default)).Should().Be((false, (string?)null));
                (await ElasticRecords.FindAsync(s, table, new ElasticRecordKey(b, null), lockRow: false, default)).Should().Be((true, (string?)null));
                (await ElasticRecords.FindAsync(s, table, new ElasticRecordKey(b, P), lockRow: false, default)).Should().Be((false, (string?)null));

                (await ElasticRecords.SessionTokenAsync(s, table, a, default)).Should().MatchRegex(SessionTokenPattern.ToString());
                (await ElasticRecords.SessionTokenAsync(s, table, n, default)).Should().BeNull("no row has the id");
                (await ElasticRecords.SessionTokenAsync(s, account, a, default)).Should().BeNull("a standard table has no session token");

                count.Value.Should().Be(0, "the record steps are on the model");
            }
        }
        finally
        {
            await ForgetRowsAsync(kit, Hundred(3));
        }
    }

    /// <summary>A table (never stored) with a lookup that has a partition column, and one without (moved from <c>CoreSdkBridgeTests</c>).</summary>
    private static TableDefinition LookupTable() => new()
    {
        LogicalName = "new_crblookup",
        Attributes =
        [
            new Xrmd.Model.Metadata.UniqueIdentifierColumn { LogicalName = "new_crblookupid" },
            new Xrmd.Model.Metadata.LookupColumn { LogicalName = "new_parentid", Targets = ["new_crgelastic"] },
            new Xrmd.Model.Metadata.TextColumn { LogicalName = "new_parentidpid", MaxLength = 100 },
            new Xrmd.Model.Metadata.LookupColumn { LogicalName = "new_accountid", Targets = ["account"] },
        ],
    };

    /// <summary>
    /// Review Focus 3 on the model: in a session (rolled back), <see cref="ElasticRecords.ApplyLookupPartitionsAsync"/> on a model
    /// <c>new_ed1reading</c> row with <c>new_sensorid</c> as each Create case of <c>lookups.txt</c> sets <c>new_sensoridpid</c> as the
    /// golden stores it, appended after the row's own columns, or raises the case's fault; <c>new_ed1sensor</c>'s own lookup to
    /// <c>account</c> is left alone. The two former <c>CoreSdkBridgeTests</c> cases on <see cref="LookupTable"/> (Decision 6) keep their
    /// inputs and outcomes. Nothing crosses to the SDK.
    /// </summary>
    [Fact]
    public async Task Lookup_partitions_are_on_the_model()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTablesAsync(kit);
        const string P = "ed1-lookups-1";
        var golden = GoldenText("lookups.txt");
        var (inPartition, plain, account, missing) = (Fixed(400), Fixed(401), Fixed(402), Fixed(403));
        await ForgetRowsAsync(kit, Hundred(4));
        try
        {
            kit.Name(inPartition, "sensor in a partition");
            kit.Name(plain, "sensor without a partition");
            kit.Name(account, "account");
            kit.Name(missing, "missing sensor");
            await kit.Admin.CreateAsync(NewSensor(inPartition, P, name: "ed1-lookups"));
            await kit.Admin.CreateAsync(NewSensor(plain, null, name: "ed1-lookups"));
            var readingColumns = kit.Store.GetTable(Reading)!.Attributes!.ToDictionary(c => c.LogicalName!, StringComparer.Ordinal);
            var sensorColumns = kit.Store.GetTable(Sensor)!.Attributes!.ToDictionary(c => c.LogicalName!, StringComparer.Ordinal);
            RecordReference ByKey(Guid id, string? partition) => new()
            {
                LogicalName = Sensor, KeyAttributes = partition is null ? ModelKeys((SensorId, id)) : ModelKeys((SensorId, id), (Pid, partition)),
            };
            var cases = new List<(string Case, RecordReference? Value)>
            {
                ("by id, a row with a partition", new RecordReference { LogicalName = Sensor, Id = inPartition }),
                ("by id, a row without a partition", new RecordReference { LogicalName = Sensor, Id = plain }),
                ("by key with partitionid", ByKey(inPartition, P)),
                ("by key without partitionid, a row without a partition", ByKey(plain, null)),
                ("by key without partitionid, a row with a partition", ByKey(inPartition, null)),
                ("by a key naming a missing row", ByKey(missing, P)),
                ("cleared", null),
            };

            await using var session = await CoreSdkBridgeTests.Session.OpenAsync(kit.ConnectionString);
            using var count = CoreSdkBridges.CountCrossings();
            for (var k = 0; k < cases.Count; k++)
            {
                var (name, value) = cases[k];
                var line = $"service Create of {Reading}, new_sensorid {name}: ";
                var at = golden.IndexOf("\n" + line, StringComparison.Ordinal);
                at.Should().BeGreaterThanOrEqualTo(0, name);
                var block = golden[at..];
                block = block[1..(block.IndexOf("\nservice ", 1, StringComparison.Ordinal) + 1)];
                var row = new ModelRecord(Reading) { ["new_name"] = "ed1-lookups", [SensorLookup] = value };
                var fault = await FaultOfAsync(() => ElasticRecords.ApplyLookupPartitionsAsync(session.S, kit.Store, readingColumns, row, default));
                if (fault is not null)
                {
                    block.Should().StartWith(kit.Normalize(FaultLine("service", $"Create of {Reading}, new_sensorid {name}", null, fault)), name);
                    continue;
                }
                block.Should().StartWith(line + "OK ", name);
                row.Attributes.Keys.Should().Equal(["new_name", SensorLookup, SensorPid], name);
                block.Should().Contain($", {SensorPid}={Cell(row[SensorPid])}\n", name);
            }

            // The sensor's own lookup to a standard table: no partition column, the row left as it is.
            var own = new ModelRecord(Sensor) { [AccountLookup] = new RecordReference { LogicalName = "account", Id = account } };
            await ElasticRecords.ApplyLookupPartitionsAsync(session.S, kit.Store, sensorColumns, own, default);
            own.Attributes.Keys.Should().Equal(AccountLookup);

            // The former CoreSdkBridgeTests cases: no partitioned lookup written (the row untouched); a partitioned lookup cleared
            // (its partition cleared).
            var table = LookupTable();
            var columns = table.Attributes!.ToDictionary(a => a.LogicalName!, StringComparer.Ordinal);
            var skipped = new ModelRecord(table.LogicalName!) { ["new_accountid"] = null };
            (await FaultOfAsync(() => ElasticRecords.ApplyLookupPartitionsAsync(null!, kit.Store, columns, skipped, default))).Should().BeNull();
            skipped.Attributes.Keys.Should().Equal("new_accountid");
            var cleared = new ModelRecord(table.LogicalName!) { ["new_parentid"] = null };
            (await FaultOfAsync(() => ElasticRecords.ApplyLookupPartitionsAsync(null!, kit.Store, columns, cleared, default))).Should().BeNull();
            cleared.Attributes.Keys.Should().Equal("new_parentid", "new_parentidpid");
            cleared["new_parentidpid"].Should().BeNull();

            count.Value.Should().Be(0, "the lookup partitions are on the model");
        }
        finally
        {
            await ForgetRowsAsync(kit, Hundred(4));
        }
    }

    /// <summary>
    /// The file Task 3 puts on the model (<c>ElasticRecords.cs</c>) names no SDK type and calls no SDK view or conversion; the record
    /// bridges it replaces are gone, and <see cref="ElasticTables"/> keeps no <c>DemandOneRowId</c> twin on an SDK table.
    /// </summary>
    [Fact]
    public void Record_files_are_sdk_free()
    {
        const string file = "src/Xrmd.Core/Elastic/ElasticRecords.cs";
        var text = File.ReadAllText(Path.Combine(RepositoryRoot(), file));
        SdkNamespace.IsMatch(text).Should().BeFalse($"{file} names no SDK namespace");
        foreach (var name in NotOnTheModel) text.Should().NotContain(name, $"{file} is on the model");
        var members = typeof(CoreSdkBridges)
            .GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        members.Should().NotContain(["FindElasticAsync", "BeforeElasticUpdateAsync", "BeforeElasticDeleteAsync", "ElasticSessionTokenAsync",
            "ApplyLookupPartitionsAsync", "SdkColumns"]);
        var demands = typeof(ElasticTables)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(m => m.Name == nameof(ElasticTables.DemandOneRowId)).ToList();
        demands.Should().NotBeEmpty();
        demands.Where(m => m.GetParameters() is not [{ ParameterType: var first }, ..] || first != typeof(TableDefinition))
            .Should().BeEmpty("the DemandOneRowId twin on an SDK table is gone");
    }

    // ---- S.2e4d1, Task 4: the queries, the sweep and the per-stage commit on the model ------------------------------------------

    /// <summary>A model query on <paramref name="table"/> selecting <paramref name="columns"/>.</summary>
    private static Xrmd.Query.Model.QueryModel ModelQuery(string table, params string[] columns)
    {
        var q = new Xrmd.Query.Model.QueryModel { Root = new Xrmd.Query.Model.EntityNode { EntityName = table } };
        foreach (var column in columns) q.Root.Columns.Add(new Xrmd.Query.Model.ColumnNode(column));
        return q;
    }

    /// <summary>
    /// Review Focus 4 on the model: <see cref="ElasticQueryRules.ApplyRequest(Xrmd.Query.Model.QueryModel, ModelRequest, IMetadataStore)"/>
    /// with a model RetrieveMultiple gives the <c>queries.txt</c> fault of a <c>partitionId</c> that is an <c>int</c> and of one on a
    /// standard root; a string partition wraps the original filter (an <c>or</c>) as one nested filter beside the one
    /// <c>partitionid</c> condition with binary collation; no partition (absent or null) leaves the query as it is.
    /// <see cref="ElasticQueryRules.Demand"/> gives the <c>queries.txt</c> fault of each refused construct (links from and to an elastic
    /// table, sorts on lookups, the distinct and aggregate shapes) and passes the shapes it allows. Nothing crosses to the SDK. That no
    /// query of <c>queries.txt</c> crosses on the in-process paths is checked by <see cref="Queries_are_todays"/> itself.
    /// </summary>
    [Fact]
    public async Task Query_rules_are_on_the_model()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTablesAsync(kit);
        const string P = "ed1-queries-1";
        var golden = GoldenText("queries.txt");
        void Expect(string name, XrmdFaultException? fault)
        {
            if (fault is null) golden.Should().Contain($"\nservice {name}: OK ", name);
            else golden.Should().Contain("\n" + kit.Normalize(FaultLine("service", name, null, fault)), name);
        }
        static ModelRequest Multiple(object? partition) => ModelCall("RetrieveMultiple", (PartitionParameter, partition));
        using var count = CoreSdkBridges.CountCrossings();

        // The partitionId parameter.
        Expect("partitionId an int", FaultOf(() => ElasticQueryRules.ApplyRequest(ModelQuery(Sensor, "new_value"), Multiple(5), kit.Store)));
        var account = ModelQuery("account", "name");
        account.Root.Filter.Conditions.Add(new Xrmd.Query.Model.ConditionNode(null, "accountid", Xrmd.Model.Query.FilterOperator.Equal, [Guid.NewGuid()]));
        Expect("partitionId on a standard root", FaultOf(() => ElasticQueryRules.ApplyRequest(account, Multiple(P), kit.Store)));
        var plain = ModelQuery(Sensor, "new_value");
        ElasticQueryRules.ApplyRequest(plain, ModelCall("RetrieveMultiple"), kit.Store).Should().BeSameAs(plain);
        ElasticQueryRules.ApplyRequest(plain, Multiple(null), kit.Store).Should().BeSameAs(plain);

        // A string partition: the original filter nested, so its or cannot escape the partition.
        var or = ModelQuery(Sensor, "new_value");
        var original = or.Root.Filter;
        original.Operator = Xrmd.Model.Query.FilterLogic.Or;
        original.Conditions.Add(new Xrmd.Query.Model.ConditionNode(null, "new_value", Xrmd.Model.Query.FilterOperator.Equal, [1]));
        original.Conditions.Add(new Xrmd.Query.Model.ConditionNode(null, "new_value", Xrmd.Model.Query.FilterOperator.Equal, [2]));
        var partitioned = ElasticQueryRules.ApplyRequest(or, Multiple(P), kit.Store);
        partitioned.Root.EntityName.Should().Be(Sensor);
        partitioned.Root.Columns.Should().Equal(or.Root.Columns);
        partitioned.Root.Filter.Operator.Should().Be(Xrmd.Model.Query.FilterLogic.And);
        partitioned.Root.Filter.Filters.Should().ContainSingle().Which.Should().BeSameAs(original);
        var condition = partitioned.Root.Filter.Conditions.Should().ContainSingle().Subject;
        (condition.EntityAlias, condition.Attribute, condition.Operator, condition.BinaryCollation)
            .Should().Be(((string?)null, Pid, Xrmd.Model.Query.FilterOperator.Equal, true));
        condition.Values.Should().Equal(P);

        // The constructs an elastic table refuses, and the shapes it allows.
        var fromElastic = ModelQuery(Sensor, "new_value");
        fromElastic.Root.Links.Add(new Xrmd.Query.Model.LinkNode { EntityName = "account", From = "accountid", To = AccountLookup });
        Expect("a link from an elastic table", FaultOf(() => ElasticQueryRules.Demand(fromElastic, kit.Store)));
        var toElastic = ModelQuery(Reading, "new_name");
        toElastic.Root.Links.Add(new Xrmd.Query.Model.LinkNode { EntityName = Sensor, From = SensorId, To = SensorLookup });
        Expect("a link to an elastic table", FaultOf(() => ElasticQueryRules.Demand(toElastic, kit.Store)));
        foreach (var (name, table, column, sort) in new[]
                 {
                     ("a sort on ownerid", Sensor, "new_value", "ownerid"), ("a sort on a lookup", Sensor, "new_value", AccountLookup),
                     ("a sort on a Customer lookup (a standard root)", "contact", "lastname", "parentcustomerid"),
                 })
        {
            var q = ModelQuery(table, column);
            q.Root.Orders.Add(new Xrmd.Query.Model.OrderNode(sort, false));
            Expect(name, FaultOf(() => ElasticQueryRules.Demand(q, kit.Store)));
        }
        var distinct = ModelQuery(Sensor, "new_value");
        distinct.Distinct = true;
        Expect("distinct on a user-owned table", FaultOf(() => ElasticQueryRules.Demand(distinct, kit.Store)));
        foreach (var (name, columns, sorts) in new[]
                 {
                     ("distinct with two sorts (organization-owned)", new[] { "new_value", "new_name" }, new[] { "new_value", "new_name" }),
                     ("distinct sorted by an unselected column (organization-owned)", new[] { "new_value" }, new[] { "new_name" }),
                     ("distinct sorted by its selected column (organization-owned)", new[] { "new_value" }, new[] { "new_value" }),
                 })
        {
            var q = ModelQuery(Log, columns);
            q.Distinct = true;
            foreach (var sort in sorts) q.Root.Orders.Add(new Xrmd.Query.Model.OrderNode(sort, false));
            Expect(name, FaultOf(() => ElasticQueryRules.Demand(q, kit.Store)));
        }
        foreach (var (name, sorted) in new[] { ("an aggregate with sort and group by", true), ("an aggregate with group by, no sort", false) })
        {
            var q = new Xrmd.Query.Model.QueryModel { Root = new Xrmd.Query.Model.EntityNode { EntityName = Sensor }, Aggregate = true };
            q.Root.Columns.Add(new Xrmd.Query.Model.ColumnNode("new_value", "v", GroupBy: true));
            q.Root.Columns.Add(new Xrmd.Query.Model.ColumnNode(SensorId, "c", Xrmd.Query.Model.XrmAggregate.Count));
            if (sorted) q.Root.Orders.Add(new Xrmd.Query.Model.OrderNode("v", false, "v"));
            Expect(name, FaultOf(() => ElasticQueryRules.Demand(q, kit.Store)));
        }
        var top = ModelQuery(Sensor, "new_value");
        top.Top = 1;
        top.Root.Orders.Add(new Xrmd.Query.Model.OrderNode("new_value", true));
        Expect("a top", FaultOf(() => ElasticQueryRules.Demand(top, kit.Store)));

        count.Value.Should().Be(0, "the query rules are on the model");
    }

    /// <summary>
    /// Review Focus 5 on the model: in a session (rolled back), <see cref="ElasticTtl.DeleteIfExpiredAsync"/> on <c>new_ed1log</c>'s
    /// model table deletes a row expired at the sweep's instant and keeps a "renewed" row (a row whose <c>modifiedon</c> is
    /// moved later, past the expiry, before the re-check; the real read/delete race is covered by <c>ElasticTtlTests</c>); <see cref="CoreOperations.ElasticTableDefinitions"/> lists <c>new_ed1sensor</c> and <c>new_ed1log</c> in the order of
    /// <see cref="IMetadataStore.GetAllTables"/>; <see cref="ElasticStages.CommitPerStage"/> on the model tables commits per stage only
    /// for a first-level single-record write on an elastic table. Nothing crosses to the SDK. <c>ttl.txt</c> and <c>steps.txt</c> are
    /// kept by <see cref="Sweep_is_todays"/> and <see cref="Steps_are_todays"/>.
    /// </summary>
    [Fact]
    public async Task Sweep_and_stages_are_on_the_model()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTablesAsync(kit);
        var (expired, renewed) = (Fixed(800), Fixed(801));
        await ForgetRowsAsync(kit, Hundred(8));
        try
        {
            // Not expired at the real instant (modifiedon is now), so the host's sweep leaves them; the session moves them back.
            await kit.Admin.CreateAsync(new Entity(Log, expired) { ["new_name"] = "ed1-sweep", [Ttl] = 60 });
            await kit.Admin.CreateAsync(new Entity(Log, renewed) { ["new_name"] = "ed1-sweep", [Ttl] = 60 });
            var log = kit.Store.GetTable(Log)!;
            await using var scope = kit.Services.CreateAsyncScope();
            var core = scope.ServiceProvider.GetRequiredService<CoreOperations>();
            await using (var session = await CoreSdkBridgeTests.Session.OpenAsync(kit.ConnectionString))
            {
                var s = session.S;
                async Task ModifiedOnAsync(Guid id, DateTime on)
                {
                    await using var cmd = s.Command($"UPDATE {s.DataTable(Log)} SET {s.Quote("modifiedon")} = @on WHERE {s.Quote(LogId)} = @id");
                    cmd.AddParameter("@on", System.Data.DbType.DateTime2, on);
                    cmd.AddParameter("@id", System.Data.DbType.Guid, id);
                    await cmd.ExecuteNonQueryAsync();
                }
                async Task<bool> PresentAsync(Guid id)
                {
                    await using var cmd = s.Command($"SELECT COUNT(*) FROM {s.DataTable(Log)} WHERE {s.Quote(LogId)} = @id");
                    cmd.AddParameter("@id", System.Data.DbType.Guid, id);
                    return Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) > 0;
                }
                await ModifiedOnAsync(expired, SweepBase);
                await ModifiedOnAsync(renewed, SweepBase.AddSeconds(30));
                using var count = CoreSdkBridges.CountCrossings();
                (await ElasticTtl.DeleteIfExpiredAsync(core, s, log, expired, SweepAt, default)).Should().BeTrue("the row expired at the sweep's instant");
                (await ElasticTtl.DeleteIfExpiredAsync(core, s, log, renewed, SweepAt, default)).Should().BeFalse("the row was renewed");
                (await ElasticTtl.DeleteIfExpiredAsync(core, s, log, expired, SweepAt, default)).Should().BeFalse("the row is gone");
                count.Value.Should().Be(0, "the sweep is on the model");
                (await PresentAsync(expired)).Should().BeFalse();
                (await PresentAsync(renewed)).Should().BeTrue();
            }

            var elastic = core.ElasticTableDefinitions().Select(t => t.LogicalName).ToList();
            elastic.Should().Equal(kit.Store.GetAllTables().Where(ElasticTables.IsElastic).Select(t => t.LogicalName));
            elastic.Should().Contain(new[] { Sensor, Log });

            var (sensor, account) = (kit.Store.GetTable(Sensor)!, kit.Store.GetTable("account")!);
            foreach (var message in new[] { "Create", "Update", "Delete", "Upsert", "Assign" })
            {
                ElasticStages.CommitPerStage(message, sensor, owned: true).Should().BeTrue(message);
                ElasticStages.CommitPerStage(message, sensor, owned: false).Should().BeFalse(message + " nested");
                ElasticStages.CommitPerStage(message, account, owned: true).Should().BeFalse(message + " on a standard table");
                ElasticStages.CommitPerStage(message, null, owned: true).Should().BeFalse(message + " without a table");
            }
            ElasticStages.CommitPerStage("Retrieve", sensor, owned: true).Should().BeFalse();
        }
        finally
        {
            await ForgetRowsAsync(kit, Hundred(8));
        }
    }

    /// <summary>
    /// The files Task 4 puts on the model (<c>ElasticQueryRules.cs</c>, <c>ElasticTtl.cs</c>, <c>ElasticStages.cs</c>) name no SDK type
    /// and call no SDK view or conversion; <see cref="CoreSdkBridges"/> keeps no elastic member.
    /// </summary>
    [Fact]
    public void Query_and_sweep_files_are_sdk_free()
    {
        string[] files = ["src/Xrmd.Core/Elastic/ElasticQueryRules.cs", "src/Xrmd.Core/Elastic/ElasticTtl.cs", "src/Xrmd.Pipeline/ElasticStages.cs"];
        foreach (var file in files)
        {
            var text = File.ReadAllText(Path.Combine(RepositoryRoot(), file));
            SdkNamespace.IsMatch(text).Should().BeFalse($"{file} names no SDK namespace");
            foreach (var name in NotOnTheModel) text.Should().NotContain(name, $"{file} is on the model");
        }
        typeof(CoreSdkBridges)
            .GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
                        | System.Reflection.BindingFlags.Instance)
            .Select(m => m.Name)
            .Where(n => n.Contains("Elastic", StringComparison.Ordinal) || n is "PartitionParameters" or "ApplyLookupPartitionsAsync")
            .Should().BeEmpty("the elastic bridges are gone");
    }
}
