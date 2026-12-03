using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Core.Elastic;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using static Xrmd.Integration.Tests.SecurityTestHelper;
using static Xrmd.Integration.Tests.TestHelpers;
using ModelRecord = Xrmd.Model.Records.Record;
using ModelRequest = Xrmd.Model.Messages.Request;
using RecordReference = Xrmd.Model.Records.RecordReference;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2e4d2, Task 1: the probes of the elastic Upsert, ExecuteCosmosSqlQuery and the elastic bulk fan-out (CreateMultiple,
/// UpdateMultiple, UpsertMultiple, DeleteMultiple), written on the code before <c>ElasticUpsert</c>, <c>ElasticCosmosQuery</c> and
/// <c>ElasticBulkMessages</c> move from the SDK types onto the model; Tasks 2 to 4 keep them green and unchanged. Each test runs on the
/// shared organization with the S.2e4d1 tables (<see cref="ElasticEdgeProbeTests.EnsureTablesAsync"/>) and <c>new_ed2cosmos</c>, made once
/// (never deleted), and fixed ids for the rows it creates (<see cref="Fixed"/>, each test its own hundred; every row with one of a case's
/// ids is deleted before the case). The goldens are under <c>tests/fixtures/elastic-message-golden/</c>: written once, never rewritten
/// (see its README). The names of the SDK handler requests each case reached (<c>CoreHandOff.HandlerRequest</c>) are written beside the
/// test assembly (<c>elastic-message-handlers/</c>), never into a golden.
/// </summary>
[Collection("xrmd")]
public sealed class ElasticMessageProbeTests(XrmdFixture fx)
{
    private const string Golden = "elastic-message-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Sensor = "new_ed1sensor", SensorId = "new_ed1sensorid";
    private const string Cosmos = "new_ed2cosmos", CosmosId = "new_ed2cosmosid";
    private const string Pid = "partitionid", Ttl = "ttlinseconds", SessionToken = "x-ms-session-token", PartitionParameter = "partitionId";
    private const string AccountLookup = "new_accountid", CosmosToAccount = "new_account_new_ed2cosmos";
    private const string User = "systemuser";
    private const string SensorLookup = "new_sensorid", SensorToCosmos = "new_ed1sensor_new_ed2cosmos", FileColumn = "new_doc";
    private const string CosmosMessage = "ExecuteCosmosSqlQuery";
    private const string BulkDetails = "Plugin.BulkApiErrorDetails";
    private const int ChoiceA = 100000000, ChoiceB = 100000001;

    private static readonly SemaphoreSlim CosmosLock = new(1, 1);
    private static readonly Regex SessionTokenPattern = new("^0:[0-9]+$");
    private static readonly Regex ETagPattern = new("^W/\"[0-9]+\"$");
    private static readonly Regex IsoDate = new(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?");
    private static readonly Regex PluginToken = new("@obj[0-9a-f]{8}-[0-9]+");
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A fixed id: <c>d0d0d0d0-0000-4000-8000-0000000d2{n:D3}</c> (upsert 1xx, cosmos 2xx, bulk 3xx, parameters 4xx, steps 5xx).</summary>
    private static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-0000000d2{n:D3}"));

    /// <summary>The hundred fixed ids of a test (<paramref name="hundred"/> 1 to 5).</summary>
    private static List<Guid> Hundred(int hundred) => [.. Enumerable.Range(hundred * 100, 100).Select(Fixed)];

    // ---- the fixture table --------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>new_ed2cosmos</c>, made once if absent (name fixed, never deleted): elastic and user-owned, with the primary name <c>pb_name</c>
    /// (the column <c>UpsertRecordPlugin</c> writes) and one column per type an elastic table takes (Review Focus 2): <c>new_text</c>
    /// (String), <c>new_memo</c> (Memo), <c>new_whole</c> (Integer), <c>new_big</c> (BigInt), <c>new_decimal</c> (Decimal),
    /// <c>new_float</c> (Double), <c>new_flag</c> (Two options), <c>new_local</c> (date and time, user local), <c>new_dateonly</c> (date
    /// only), <c>new_tzi</c> (date and time, time zone independent), <c>new_choice</c> (Choice), the lookup <c>new_accountid</c> to
    /// <c>account</c>, <c>new_payload</c> (String, JSON) and <c>new_secret</c> (String, JSON, secured: no field security profile grants it to
    /// the probe user). Currency, Choices and Customer are refused on an elastic table (E9), so the table has none.
    /// </summary>
    private static async Task EnsureCosmosTableAsync(CoreScenarioKit kit)
    {
        await CosmosLock.WaitAsync();
        try
        {
            var admin = kit.Admin;
            if (kit.Store.GetTable(Cosmos) is null)
            {
                var entity = TestHelpers.Entity(Cosmos, Cosmos, "Ed2 cosmos");
                entity.OwnershipType = OwnershipTypes.UserOwned;
                entity.TableType = ElasticTables.TableTypeElastic;
                await admin.ExecuteAsync(new CreateEntityRequest
                {
                    Entity = entity,
                    PrimaryAttribute = new StringAttributeMetadata
                    {
                        LogicalName = "pb_name", SchemaName = "pb_Name", MaxLength = 100, DisplayName = Label("Name"),
                        RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                    },
                });
            }
            bool Has(string column) => kit.Store.GetTable(Cosmos)?.Attributes?.Any(a => a.LogicalName == column) == true;
            async Task ColumnAsync(AttributeMetadata column)
            {
                if (!Has(column.LogicalName)) await admin.ExecuteAsync(new CreateAttributeRequest { EntityName = Cosmos, Attribute = column });
            }
            static OptionSetMetadata Options(params (string Label, int Value)[] options) =>
                new([.. options.Select(o => new OptionMetadata(Label(o.Label), o.Value))]) { IsGlobal = false, OptionSetType = OptionSetType.Picklist };
            await ColumnAsync(new StringAttributeMetadata { LogicalName = "new_text", SchemaName = "new_Text", MaxLength = 100, DisplayName = Label("Text") });
            await ColumnAsync(new MemoAttributeMetadata { LogicalName = "new_memo", SchemaName = "new_Memo", MaxLength = 4000, DisplayName = Label("Memo") });
            await ColumnAsync(new IntegerAttributeMetadata { LogicalName = "new_whole", SchemaName = "new_Whole", DisplayName = Label("Whole") });
            await ColumnAsync(new BigIntAttributeMetadata { LogicalName = "new_big", SchemaName = "new_Big", DisplayName = Label("Big") });
            await ColumnAsync(new DecimalAttributeMetadata
            {
                LogicalName = "new_decimal", SchemaName = "new_Decimal", DisplayName = Label("Decimal"), Precision = 2, MinValue = -1000000, MaxValue = 1000000,
            });
            await ColumnAsync(new DoubleAttributeMetadata
            {
                LogicalName = "new_float", SchemaName = "new_Float", DisplayName = Label("Float"), Precision = 3, MinValue = -1000000, MaxValue = 1000000,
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
            await ColumnAsync(new PicklistAttributeMetadata
            {
                LogicalName = "new_choice", SchemaName = "new_Choice", DisplayName = Label("Choice"), OptionSet = Options(("Alpha", ChoiceA), ("Beta", ChoiceB)),
            });
            await ColumnAsync(new StringAttributeMetadata
            {
                LogicalName = "new_payload", SchemaName = "new_Payload", MaxLength = 4000, DisplayName = Label("Payload"), FormatName = StringFormatName.Json,
            });
            await ColumnAsync(new StringAttributeMetadata
            {
                LogicalName = "new_secret", SchemaName = "new_Secret", MaxLength = 4000, DisplayName = Label("Secret"), FormatName = StringFormatName.Json,
                IsSecured = true,
            });
            if (!Has(AccountLookup))
                await admin.ExecuteAsync(new CreateOneToManyRequest
                {
                    OneToManyRelationship = new OneToManyRelationshipMetadata { SchemaName = CosmosToAccount, ReferencedEntity = "account", ReferencingEntity = Cosmos },
                    Lookup = new LookupAttributeMetadata { LogicalName = AccountLookup, SchemaName = AccountLookup, DisplayName = Label("Account") },
                });
            // M3: a lookup to an elastic table, so a lookup value given by key resolves. M2: a file column, which a replace keeps.
            if (!Has(SensorLookup))
                await admin.ExecuteAsync(new CreateOneToManyRequest
                {
                    OneToManyRelationship = new OneToManyRelationshipMetadata { SchemaName = SensorToCosmos, ReferencedEntity = Sensor, ReferencingEntity = Cosmos },
                    Lookup = new LookupAttributeMetadata { LogicalName = SensorLookup, SchemaName = SensorLookup, DisplayName = Label("Sensor") },
                });
            await ColumnAsync(new FileAttributeMetadata { LogicalName = FileColumn, SchemaName = "new_Doc", DisplayName = Label("Doc") });
        }
        finally
        {
            CosmosLock.Release();
        }
    }

    /// <summary>
    /// Every row of the S.2e4d1 tables, <c>new_ed2cosmos</c>, <c>account</c> and <c>contact</c> with one of <paramref name="ids"/>, and every
    /// <c>new_ed1sensor</c> and <c>new_ed2cosmos</c> row whose name starts with <paramref name="namePrefix"/> (rows a case created without
    /// a fixed id).
    /// </summary>
    private static async Task ForgetAsync(CoreScenarioKit kit, IEnumerable<Guid> ids, string? namePrefix = null)
    {
        var list = ids.ToList();
        await kit.ExecAsync($"DELETE FROM data.{Cosmos} WHERE {CosmosId} IN ({InList(list)})");
        if (namePrefix is not null)
        {
            await kit.ExecAsync($"DELETE FROM data.{Cosmos} WHERE pb_name LIKE '{namePrefix}%'");
            await kit.ExecAsync($"DELETE FROM data.{Sensor} WHERE new_name LIKE '{namePrefix}%'");
        }
        await ElasticEdgeProbeTests.ForgetRowsAsync(kit, list);
    }

    /// <summary>Uploads one block to <c>new_doc</c> of the <c>new_ed2cosmos</c> row <paramref name="id"/> (named by id alone); returns the file id.</summary>
    private static async Task<Guid> UploadFileAsync(CoreScenarioKit kit, Guid id)
    {
        var token = ((Microsoft.Crm.Sdk.Messages.InitializeFileBlocksUploadResponse)await kit.Admin.ExecuteAsync(new Microsoft.Crm.Sdk.Messages.InitializeFileBlocksUploadRequest
        {
            Target = new EntityReference(Cosmos, id), FileAttributeName = FileColumn, FileName = "a.txt",
        })).FileContinuationToken;
        var block = Convert.ToBase64String("block-000000"u8.ToArray());
        await kit.Admin.ExecuteAsync(new Microsoft.Crm.Sdk.Messages.UploadBlockRequest { FileContinuationToken = token, BlockId = block, BlockData = [1, 2, 3] });
        return ((Microsoft.Crm.Sdk.Messages.CommitFileBlocksUploadResponse)await kit.Admin.ExecuteAsync(new Microsoft.Crm.Sdk.Messages.CommitFileBlocksUploadRequest
        {
            FileContinuationToken = token, BlockList = [block], FileName = "a.txt", MimeType = "text/plain",
        })).FileId;
    }

    /// <summary>A user of the root business unit with the Basic User role and the privileges given, with a fixed Entra object id.</summary>
    private async Task NewUserAsync(CoreScenarioKit kit, Guid id, Guid objectId, string name, params (string Privilege, DepthMask Depth)[] privileges)
    {
        await kit.Admin.CreateAsync(new Entity(User, id)
        {
            ["fullname"] = name, ["domainname"] = $"ed2.{id:N}@example.com", ["azureactivedirectoryobjectid"] = objectId,
            ["businessunitid"] = new EntityReference("businessunit", await RootBusinessUnitAsync(fx)),
        });
        await AssignRoleAsync(fx, id, StandardRoles.BasicUser);
        await GrantAsync(fx, id, team: false, privileges);
        kit.Cache.Invalidate();
    }

    /// <summary>Removes a user in SQL with its mailbox, queue, settings, roles, shares and the rows it owns.</summary>
    private static async Task ForgetUserAsync(CoreScenarioKit kit, Guid id)
    {
        var cs = kit.ConnectionString;
        await TestSql.ExecAsync(cs, "DELETE FROM data.principalobjectaccess WHERE principalid = @u", ("@u", id));
        await TestSql.ExecAsync(cs, $"DELETE FROM data.{Sensor} WHERE ownerid = @u", ("@u", id));
        await TestSql.ExecAsync(cs, $"DELETE FROM data.{Cosmos} WHERE ownerid = @u", ("@u", id));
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

    // ---- paths --------------------------------------------------------------------------------------------------------------

    /// <summary>Who runs a call: the caller of the pipeline and the boundary, and the Entra object id of the organization service.</summary>
    private sealed record Who(Caller Caller, Guid ObjectId);

    private delegate Task<(OrganizationResponse? Response, Exception? Fault)> PathRun(CoreScenarioKit kit, OrganizationRequest request);

    private static Who Admin(CoreScenarioKit kit) => new(kit.Caller, kit.Fx.AdminObjectId);

    private static async Task<(OrganizationResponse? Response, Exception? Fault)> ViaServiceAsync(CoreScenarioKit kit, OrganizationRequest request,
        Who? who = null, CancellationToken ct = default)
    {
        try
        {
            return (await TestServices.NewOrganizationService(kit.Services, (who ?? Admin(kit)).ObjectId).ExecuteAsync(request, ct), null);
        }
        catch (Exception ex)
        {
            return (null, Unwrap(ex));
        }
    }

    /// <summary><c>PipelineExecutor.ExecuteAsync</c> at depth 1 with no session, as <paramref name="who"/> (the administrator by default).</summary>
    private static async Task<(OrganizationResponse? Response, Exception? Fault)> ViaPipelineAsync(CoreScenarioKit kit, OrganizationRequest request,
        Who? who = null, IReadOnlyDictionary<string, object?>? serverValues = null)
    {
        var caller = (who ?? Admin(kit)).Caller;
        await using var scope = kit.Services.CreateAsyncScope();
        var executor = scope.ServiceProvider.GetRequiredService<PipelineExecutor>();
        try
        {
            return (await executor.ExecuteAsync(request,
                new InvocationContext(caller, caller.UserId, 1, null, null, Guid.NewGuid()) { ServerSetValues = serverValues }, default), null);
        }
        catch (Exception ex)
        {
            return (null, Unwrap(ex));
        }
        finally
        {
            kit.Cache.Invalidate();
        }
    }

    /// <summary>
    /// The request through the core's SDK boundary (the plug-in path, <see cref="IPipelineCore.ExecuteCoreAsync"/>) as <paramref name="who"/>,
    /// in a transaction of its own committed when the call succeeds and rolled back when it fails, with the nested delegate of the pipeline.
    /// </summary>
    private static async Task<(OrganizationResponse? Response, Exception? Fault)> ViaBoundaryAsync(CoreScenarioKit kit, OrganizationRequest request,
        Who? who = null, IReadOnlyDictionary<string, object?>? serverValues = null)
    {
        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<IPipelineCore>();
        var executor = scope.ServiceProvider.GetRequiredService<PipelineExecutor>();
        var caller = (who ?? Admin(kit)).Caller;
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var tx = await conn.BeginTransactionAsync();
        var session = new DataSession(conn, tx);
        try
        {
            var response = await core.ExecuteCoreAsync(request, caller, session,
                (nested, ct) => executor.ExecuteAsync(nested,
                    new InvocationContext(caller, caller.UserId, 2, null, session, Guid.NewGuid()) { IsCoreCascade = CascadeHint.IsMarked(nested) }, ct),
                serverValues, default);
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

    private static IReadOnlyList<(string Name, PathRun Run)> Paths(Who? who = null) =>
    [
        ("service", (k, r) => ViaServiceAsync(k, r, who)),
        ("pipeline", (k, r) => ViaPipelineAsync(k, r, who)),
        ("boundary", (k, r) => ViaBoundaryAsync(k, r, who)),
    ];

    /// <summary>What the core saw of one call: the model requests of <c>CoreOperations.MessageRequest</c> and the SDK handler requests.</summary>
    private sealed class Seen
    {
        public List<ModelRequest> Requests { get; } = [];

        public List<string?> Handled { get; } = [];
    }

    /// <summary>
    /// A call with the seams of <c>CoreOperations.MessageRequest</c> and <c>CoreHandOff.HandlerRequest</c> on: the outcome, what the core
    /// saw, and a line <c>{label}: [names]</c> in <paramref name="handlers"/> (the handler requests, never written into a golden).
    /// </summary>
    private static async Task<((OrganizationResponse? Response, Exception? Fault) Outcome, Seen Seen)> SeamAsync(StringBuilder handlers, string label,
        Func<Task<(OrganizationResponse? Response, Exception? Fault)>> run)
    {
        var seen = new Seen();
        CoreOperations.MessageRequest.Value = seen.Requests.Add;
        CoreHandOff.HandlerRequest.Value = r => seen.Handled.Add(r.RequestName);
        try
        {
            return (await run(), seen);
        }
        finally
        {
            CoreOperations.MessageRequest.Value = null;
            CoreHandOff.HandlerRequest.Value = null;
            handlers.Append(label).Append(": [").Append(string.Join(", ", seen.Handled)).Append("]\n");
        }
    }

    /// <summary>Writes the handler requests of a test beside the test assembly (<c>elastic-message-handlers/{test}.txt</c>).</summary>
    private static void WriteHandlers(string test, StringBuilder handlers)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "elastic-message-handlers");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, test + ".txt"), handlers.ToString());
    }

    /// <summary>A Web API call as the administrator, with extra request headers.</summary>
    private sealed record WebCall(HttpMethod Method, string Uri, JsonNode? Body = null, params (string Name, string Value)[] Headers);

    /// <summary>
    /// <c>webapi {case}: {status} {body}</c> (the body with its properties by name, ISO dates <c>{date}</c>, ETags <c>W/"{version}"</c>, a
    /// <c>value</c> array in the order of its masked text, an error detail's JSON re-serialised), then the session token header and
    /// <c>OData-EntityId</c>.
    /// </summary>
    private async Task<string> WebAsync(CoreScenarioKit kit, string name, WebCall call, Func<Task<IReadOnlyDictionary<long, Guid>>>? versions = null)
    {
        using var client = kit.CreateClient();
        using var request = new HttpRequestMessage(call.Method, Api + call.Uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, client.BaseAddress!.ToString()));
        foreach (var (header, value) in call.Headers) request.Headers.TryAddWithoutValidation(header, value);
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
            .Append(TokenText(answer.Headers.TryGetValues(SessionToken, out var tokens) ? tokens.Single() : null, versions is null ? null : await versions())).Append('\n');
        if (answer.Headers.TryGetValues("OData-EntityId", out var entityIds)) line.Append("  header OData-EntityId: ").Append(entityIds.Single()).Append('\n');
        return line.ToString();
    }

    /// <summary>A JSON node with its object properties by name; a string that holds a JSON array or object is re-serialised the same way.</summary>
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
                if (s.Length > 1 && s[0] is '[' or '{' && TryParse(s) is { } inner) return JsonValue.Create(Sorted(inner)!.ToJsonString(Relaxed));
                return JsonValue.Create(ETagPattern.IsMatch(s) ? "W/\"{version}\"" : IsoDate.Replace(s, "{date}"));
            default:
                return node?.DeepClone();
        }
    }

    private static JsonNode? TryParse(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The entity set of a table (from the cached metadata).</summary>
    private static string SetOf(CoreScenarioKit kit, string table) => kit.Store.GetTable(table)!.EntitySetName!;

    /// <summary>The key segment <c>({pk}={id},partitionid='{p}')</c>, or <c>({pk}={id})</c> without a partition.</summary>
    private static string KeySegment(string pk, Guid id, string? partition) =>
        partition is null ? $"({pk}={id:D})" : $"({pk}={id:D},{Pid}='{Uri.EscapeDataString(partition.Replace("'", "''", StringComparison.Ordinal))}')";

    // ---- lines and rows -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>{path} {case}: {type}|0x{code:X8}|{status}|{message}</c>, or <c>OK {type}|{ResponseName}</c>; then each error detail of a fault
    /// (a JSON value re-serialised with its properties by name).
    /// </summary>
    private static string FaultLine(string path, string name, OrganizationResponse? response, Exception? fault)
    {
        var outcome = fault switch
        {
            null => "OK " + response!.GetType().Name + "|" + response.ResponseName,
            XrmdFaultException x => string.Create(CultureInfo.InvariantCulture, $"{x.GetType().Name}|0x{x.ErrorCode:X8}|{x.HttpStatus}|{OneLine(x.Message)}"),
            _ => fault.GetType().Name + "|-|-|" + OneLine(fault.Message),
        };
        var text = new StringBuilder($"{path} {name}: {outcome}\n");
        if (fault is XrmdFaultException { ErrorDetails.Count: > 0 } withDetails)
            foreach (var (key, value) in withDetails.ErrorDetails.OrderBy(p => p.Key, StringComparer.Ordinal))
                text.Append("  error detail ").Append(key).Append(": ")
                    .Append(value is string s && TryParse(s) is { } json ? Sorted(json)!.ToJsonString(Relaxed) : Short(value)).Append('\n');
        return text.ToString();
    }

    private static string OneLine(string text) => text.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

    /// <summary>
    /// <c>0:{version}</c> for a session token <c>0:</c> and digits, <c>none</c> for none, anything else as it is. With
    /// <paramref name="versions"/> (the stored rows' <c>versionnumber</c> by id, <see cref="VersionsAsync"/>), the token is also written by
    /// role: <c>0:{version} = version of row {id}</c>, the row whose version it is, or <c>= no stored row's version</c>; never the number.
    /// </summary>
    private static string TokenText(object? value, IReadOnlyDictionary<long, Guid>? versions = null) => value switch
    {
        null => "none",
        string s when SessionTokenPattern.IsMatch(s) => versions is null ? "0:{version}"
            : versions.TryGetValue(long.Parse(s[2..], CultureInfo.InvariantCulture), out var row) ? "0:{version} = version of row " + row.ToString("D")
            : "0:{version} = no stored row's version",
        _ => "UNEXPECTED " + value,
    };

    /// <summary>
    /// The <c>versionnumber</c> of each stored <c>new_ed1sensor</c> and <c>new_ed2cosmos</c> row with one of <paramref name="ids"/> or a name
    /// starting with <paramref name="namePrefix"/>, mapped to the row's id (I2: a session token is pinned by the row it is the version of).
    /// </summary>
    private static async Task<IReadOnlyDictionary<long, Guid>> VersionsAsync(CoreScenarioKit kit, IEnumerable<Guid> ids, string namePrefix)
    {
        var list = ids.ToList();
        var versions = new Dictionary<long, Guid>();
        foreach (var (table, pk, name) in new[] { (Sensor, SensorId, "new_name"), (Cosmos, CosmosId, "pb_name") })
            foreach (var row in await TestSql.RowsAsync(kit.ConnectionString,
                         $"SELECT {pk}, CAST(versionnumber AS bigint) FROM data.{table} WHERE {pk} IN ({InList(list)}) OR {name} LIKE '{namePrefix}%'"))
                versions[Convert.ToInt64(row[1], CultureInfo.InvariantCulture)] = (Guid)row[0]!;
        return versions;
    }

    private static string Indent(string text) =>
        string.Concat(text.Split('\n').Where(l => l.Length > 0).Select(l => "  " + l + "\n"));

    /// <summary>A short invariant text of a value: strings quoted, ids <c>D</c>, references <c>{table}:{id}</c>, choices <c>option:{n}</c>.</summary>
    private static string Short(object? value) => value switch
    {
        null => "null",
        string s => CoreDump.Quote(s),
        Guid g => g.ToString("D"),
        EntityReference r => r.LogicalName + ":" + r.Id.ToString("D"),
        OptionSetValue o => "option:" + o.Value.ToString(CultureInfo.InvariantCulture),
        Money m => "money:" + m.Value.ToString(CultureInfo.InvariantCulture),
        DateTime d => d.ToString("O", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.GetType().Name,
    };

    /// <summary>
    /// The response's results by name: the session token as <see cref="TokenText"/>, <c>Ids</c> as a list, <c>Results</c> of an
    /// UpsertMultiple per entry (its CLR type, <c>RecordCreated</c>, <c>Target</c>, its own session token, and whether every entry is a
    /// distinct instance), the others as <see cref="CoreDump.ValueText"/>; <c>result x-ms-session-token: none</c> when the response has none
    /// and <paramref name="token"/>.
    /// </summary>
    private static string ResultsText(OrganizationResponse? response, bool token = true, IReadOnlyDictionary<long, Guid>? versions = null)
    {
        if (response is null) return "";
        var text = new StringBuilder();
        foreach (var (key, value) in response.Results.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            switch (value)
            {
                case string when key == SessionToken:
                    text.Append("  result ").Append(key).Append(": ").Append(TokenText(value, versions)).Append('\n');
                    break;
                case Guid[] ids:
                    text.Append("  result ").Append(key).Append(": Guid[").Append(ids.Length).Append("] [").Append(string.Join(", ", ids.Select(i => i.ToString("D")))).Append("]\n");
                    break;
                case OrganizationResponse[] singles:
                    text.Append("  result ").Append(key).Append(": ").Append(value.GetType().Name).Append(" distinct instances=")
                        .Append(singles.Distinct(ReferenceEqualityComparer.Instance).Count() == singles.Length ? "true" : "false").Append('\n');
                    for (var i = 0; i < singles.Length; i++)
                    {
                        var single = singles[i];
                        text.Append("    [").Append(i).Append("]: ").Append(single?.GetType().Name ?? "null");
                        if (single is not null)
                            text.Append('|').Append(single.ResponseName).Append(" RecordCreated=")
                                .Append(Short(single.Results.TryGetValue("RecordCreated", out var created) ? created : null))
                                .Append(" Target=").Append(Short(single.Results.TryGetValue("Target", out var target) ? target : null))
                                .Append(" token=").Append(TokenText(single.Results.TryGetValue(SessionToken, out var own) ? own : null, versions))
                                .Append(" keys=[").Append(string.Join(", ", single.Results.Keys.Order(StringComparer.Ordinal))).Append(']');
                        text.Append('\n');
                    }
                    break;
                default:
                    text.Append(Indent(CoreDump.ValueText("result " + key, value, byName: true)));
                    break;
            }
        }
        if (token && !response.Results.ContainsKey(SessionToken)) text.Append("  result ").Append(SessionToken).Append(": none\n");
        return text.ToString();
    }

    /// <summary>
    /// An entity of the caller after the call: <c>Id</c>, <c>partitionid</c> (or <c>absent</c>), <c>KeyAttributes</c> by name (each with its
    /// CLR type), the attribute keys in order, and the <c>Id</c> of each lookup value.
    /// </summary>
    private static string EntityText(string label, Entity entity)
    {
        var text = new StringBuilder("  ").Append(label).Append(": ").Append(entity.LogicalName).Append(" Id=").Append(entity.Id.ToString("D"))
            .Append(", partitionid=").Append(entity.Attributes.TryGetValue(Pid, out var p) ? Short(p) : "absent")
            .Append(", KeyAttributes=[").Append(string.Join(", ", entity.KeyAttributes.OrderBy(k => k.Key, StringComparer.Ordinal)
                .Select(k => k.Key + ": " + (k.Value?.GetType().Name ?? "null") + "=" + Short(k.Value)))).Append(']')
            .Append(", Attributes=[").Append(string.Join(", ", entity.Attributes.Keys)).Append(']');
        foreach (var (name, value) in entity.Attributes)
            if (value is EntityReference r) text.Append(", ").Append(name).Append(".Id=").Append(r.Id.ToString("D"));
        return text.Append('\n').ToString();
    }

    /// <summary>The objects of a request's <c>Target</c> as the caller sent them: the Target itself and each reference, choice or money value.</summary>
    private sealed record SentObjects(object? Target, IReadOnlyList<(string Name, object Value)> Values);

    private static SentObjects Sent(OrganizationRequest request)
    {
        var target = request.Parameters.TryGetValue("Target", out var t) ? t : null;
        return new SentObjects(target, target is Entity e
            ? [.. e.Attributes.Where(a => a.Value is EntityReference or OptionSetValue or Money or OptionSetValueCollection).Select(a => (a.Key, a.Value))]
            : []);
    }

    /// <summary>
    /// The caller's <c>Target</c> after the call (<see cref="EntityText"/>), or its type when it is not an entity; with
    /// <paramref name="sent"/>, whether the Target and each of its value objects are still the instances the caller sent (M4).
    /// </summary>
    private static string CallerText(OrganizationRequest request, SentObjects? sent = null)
    {
        var text = !request.Parameters.TryGetValue("Target", out var target) ? "  caller Target: absent\n"
            : target is Entity entity ? EntityText("caller Target", entity)
            : "  caller Target: " + (target?.GetType().Name ?? "null") + "\n";
        if (sent is null || sent.Target is not Microsoft.Xrm.Sdk.Entity) return text;
        var after = target as Entity;
        var line = new StringBuilder(text).Append("  caller Target same instance=").Append(ReferenceEquals(sent.Target, target) ? "true" : "false");
        foreach (var (name, value) in sent.Values)
            line.Append(", ").Append(name).Append(" same instance=")
                .Append(after is null || !after.Attributes.TryGetValue(name, out var now) ? "absent" : ReferenceEquals(value, now) ? "true" : "false");
        return line.Append('\n').ToString();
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

    /// <summary>A CLR type's full name, generic arguments written by name (no assembly version reaches a golden).</summary>
    private static string TypeName(object? value) => value is null ? "null" : TypeName(value.GetType());

    private static string TypeName(Type type) => type.IsGenericType
        ? $"{type.GetGenericTypeDefinition().FullName![..type.GetGenericTypeDefinition().FullName!.IndexOf('`', StringComparison.Ordinal)]}<{string.Join(", ", type.GetGenericArguments().Select(TypeName))}>"
        : type.FullName ?? type.Name;

    private static string InList(IEnumerable<Guid> ids) => string.Join(", ", ids.Select(i => "'" + i.ToString("D") + "'"));

    /// <summary>The stored sensor rows with one of <paramref name="ids"/> or a name starting with <paramref name="namePrefix"/>.</summary>
    private static Task<string> SensorRowsAsync(CoreScenarioKit kit, IEnumerable<Guid> ids, string namePrefix) =>
        RowsAsync(kit, "stored " + Sensor,
            $"SELECT {SensorId}, {Pid}, new_name, new_value, {Ttl}, new_payload, new_notes, {AccountLookup}, ownerid FROM data.{Sensor} " +
            $"WHERE {SensorId} IN ({InList(ids)}) OR new_name LIKE '{namePrefix}%'");

    /// <summary>The stored <c>new_ed2cosmos</c> rows with one of <paramref name="ids"/> or a name starting with <paramref name="namePrefix"/>.</summary>
    private static Task<string> CosmosRowsAsync(CoreScenarioKit kit, IEnumerable<Guid> ids, string namePrefix) =>
        RowsAsync(kit, "stored " + Cosmos,
            $"SELECT {CosmosId}, {Pid}, pb_name, new_choice, {AccountLookup}, {Ttl}, ownerid FROM data.{Cosmos} " +
            $"WHERE {CosmosId} IN ({InList(ids)}) OR pb_name LIKE '{namePrefix}%'");

    private static Task<string> AccountRowsAsync(CoreScenarioKit kit, IEnumerable<Guid> ids) =>
        RowsAsync(kit, "stored account", $"SELECT accountid, name FROM data.account WHERE accountid IN ({InList(ids)})");

    private static KeyAttributeCollection Keys(string pk, Guid id, string? partition)
    {
        var keys = new KeyAttributeCollection { { pk, id } };
        if (partition is not null) keys.Add(Pid, partition);
        return keys;
    }

    private static KeyAttributeCollection GuidText(string pk, Guid id, string partition) => new() { { pk, id.ToString("D") }, { Pid, partition } };

    private static OrganizationRequest With(OrganizationRequest request, params (string Name, object? Value)[] parameters)
    {
        foreach (var (name, value) in parameters) request[name] = value;
        return request;
    }

    // ---- Upsert ---------------------------------------------------------------------------------------------------------------

    /// <summary>The ids of one path's Upsert cases: the arranged row, a new id, the standard table's row.</summary>
    private sealed record UpsertIds(Guid Row, Guid New, Guid Account, string Name);

    /// <param name="Arranged">The partition the row is arranged in (<c>""</c> none), or null for no row.</param>
    private sealed record UpsertCase(string Name, string? Arranged, Func<UpsertIds, OrganizationRequest> Request, Func<UpsertIds, WebCall>? Web);

    private static List<UpsertCase> UpsertCases(CoreScenarioKit kit, Guid lookupAccount)
    {
        const string P = "ed2-upsert-1", P2 = "ed2-upsert-2";
        var set = SetOf(kit, Sensor);
        string Key(Guid id, string? partition) => set + KeySegment(SensorId, id, partition);
        static UpsertRequest Upsert(Entity target) => new() { Target = target };
        static Entity Keyed(KeyAttributeCollection keys, string name) => new(Sensor, keys) { ["new_name"] = name, ["new_value"] = 5 };
        static Entity ById(Guid id, string name) => new(Sensor, id) { ["new_name"] = name, ["new_value"] = 5 };
        static JsonObject Body(string name) => new() { ["new_name"] = name, ["new_value"] = 5 };
        return
        [
            new("create by key (pk and partitionid)", null, i => Upsert(Keyed(Keys(SensorId, i.New, P), i.Name)),
                i => new WebCall(HttpMethod.Patch, Key(i.New, P), Body(i.Name))),
            new("create by key (pk alone)", null, i => Upsert(Keyed(Keys(SensorId, i.New, null), i.Name)),
                i => new WebCall(HttpMethod.Patch, Key(i.New, null), Body(i.Name))),
            new("create by key (pk as a Guid string)", null, i => Upsert(Keyed(GuidText(SensorId, i.New, P), i.Name)),
                i => new WebCall(HttpMethod.Patch, $"{set}({SensorId}='{i.New:D}',{Pid}='{P}')", Body(i.Name))),
            new("create by id with the partitionId parameter", null, i => With(Upsert(ById(i.New, i.Name)), (PartitionParameter, P)),
                i => new WebCall(HttpMethod.Patch, $"{set}({i.New:D})?partitionId={P}", Body(i.Name))),
            new("create by id with the partitionid value", null, i => Upsert(new Entity(Sensor, i.New) { ["new_name"] = i.Name, [Pid] = P }),
                i => new WebCall(HttpMethod.Patch, $"{set}({i.New:D})", new JsonObject { ["new_name"] = i.Name, [Pid] = P })),
            new("create by id without a partition", null, i => Upsert(ById(i.New, i.Name)), i => new WebCall(HttpMethod.Patch, $"{set}({i.New:D})", Body(i.Name))),
            new("create without an id", null, i => Upsert(new Entity(Sensor) { ["new_name"] = i.Name, [Pid] = P }), null),
            new("replace by key (pk and partitionid)", P, i => Upsert(Keyed(Keys(SensorId, i.Row, P), i.Name)),
                i => new WebCall(HttpMethod.Patch, Key(i.Row, P), Body(i.Name))),
            new("replace by key (pk alone)", "", i => Upsert(Keyed(Keys(SensorId, i.Row, null), i.Name)),
                i => new WebCall(HttpMethod.Patch, Key(i.Row, null), Body(i.Name))),
            new("replace by key (pk as a Guid string)", P, i => Upsert(Keyed(GuidText(SensorId, i.Row, P), i.Name)),
                i => new WebCall(HttpMethod.Patch, $"{set}({SensorId}='{i.Row:D}',{Pid}='{P}')", Body(i.Name))),
            new("replace by id with the partitionId parameter", P, i => With(Upsert(ById(i.Row, i.Name)), (PartitionParameter, P)),
                i => new WebCall(HttpMethod.Patch, $"{set}({i.Row:D})?partitionId={P}", Body(i.Name))),
            new("replace by id with the partitionid value", P, i => Upsert(new Entity(Sensor, i.Row) { ["new_name"] = i.Name, [Pid] = P }),
                i => new WebCall(HttpMethod.Patch, $"{set}({i.Row:D})", new JsonObject { ["new_name"] = i.Name, [Pid] = P })),
            new("replace by id of a row without a partition", "", i => Upsert(ById(i.Row, i.Name)),
                i => new WebCall(HttpMethod.Patch, $"{set}({i.Row:D})", Body(i.Name))),
            new("with a lookup value by id", P, i => Upsert(new Entity(Sensor, Keys(SensorId, i.Row, P))
                    { ["new_name"] = i.Name, [AccountLookup] = new EntityReference("account", lookupAccount) }),
                i => new WebCall(HttpMethod.Patch, Key(i.Row, P), new JsonObject { ["new_name"] = i.Name, [AccountLookup + "@odata.bind"] = $"/accounts({lookupAccount:D})" })),
            new("with a lookup value by key", null, i => Upsert(new Entity(Sensor, Keys(SensorId, i.New, P))
                    { ["new_name"] = i.Name, [AccountLookup] = new EntityReference("account", new KeyAttributeCollection { { "accountnumber", "ed2" } }) }),
                i => new WebCall(HttpMethod.Patch, Key(i.New, P), new JsonObject { ["new_name"] = i.Name, [AccountLookup + "@odata.bind"] = "/accounts(accountnumber='ed2')" })),
            new("validation fails after the id was filled (ttlinseconds 0)", null, i => Upsert(new Entity(Sensor, Keys(SensorId, i.New, P)) { ["new_name"] = i.Name, [Ttl] = 0 }),
                i => new WebCall(HttpMethod.Patch, Key(i.New, P), new JsonObject { ["new_name"] = i.Name, [Ttl] = 0 })),
            new("validation fails after the id was filled (JSON)", P, i => Upsert(new Entity(Sensor, Keys(SensorId, i.Row, P)) { ["new_name"] = i.Name, ["new_payload"] = """{"a":""" }),
                i => new WebCall(HttpMethod.Patch, Key(i.Row, P), new JsonObject { ["new_name"] = i.Name, ["new_payload"] = """{"a":""" })),
            new("id stored in another partition", P, i => Upsert(Keyed(Keys(SensorId, i.Row, P2), i.Name)),
                i => new WebCall(HttpMethod.Patch, Key(i.Row, P2), Body(i.Name))),
            new("partitionid value differs from the key", null, i => Upsert(new Entity(Sensor, Keys(SensorId, i.New, P)) { ["new_name"] = i.Name, [Pid] = P2 }),
                i => new WebCall(HttpMethod.Patch, Key(i.New, P), new JsonObject { ["new_name"] = i.Name, [Pid] = P2 })),
            new("partitionid value differs from the parameter", null,
                i => With(Upsert(new Entity(Sensor, i.New) { ["new_name"] = i.Name, [Pid] = P2 }), (PartitionParameter, P)),
                i => new WebCall(HttpMethod.Patch, $"{set}({i.New:D})?partitionId={P}", new JsonObject { ["new_name"] = i.Name, [Pid] = P2 })),
            new("lower-case upsert", null, i => new OrganizationRequest("upsert") { ["Target"] = Keyed(Keys(SensorId, i.New, P), i.Name) }, null),
            new("on a standard table (account)", null, i => Upsert(new Entity("account", i.Account) { ["name"] = i.Name }),
                i => new WebCall(HttpMethod.Patch, $"accounts({i.Account:D})", new JsonObject { ["name"] = i.Name })),
            new("Target missing", null, _ => new OrganizationRequest("Upsert"), null),
            new("Target an EntityReference", null, i => new OrganizationRequest("Upsert") { ["Target"] = new EntityReference(Sensor, i.New) }, null),
        ];
    }

    /// <summary>
    /// Review Focus 1 and 4 (<c>upsert.txt</c>): the elastic Upsert of <c>new_ed1sensor</c> by key (<c>{pk}</c> and <c>partitionid</c>,
    /// <c>{pk}</c> alone, <c>{pk}</c> as a Guid string), by id with the <c>partitionId</c> parameter or the <c>partitionid</c> value, without
    /// a partition and without an id, creating and replacing (the arranged row has a time to live, a payload, notes, a lookup and another
    /// owner, so a replace shows what it clears and keeps), with a lookup value by id and by key, two validation failures after the id was
    /// filled, an id stored in another partition, a <c>partitionid</c> value that differs from the key or the parameter, a lower-case
    /// <c>upsert</c>, a standard table, a missing Target and a Target of the wrong type; through the service, the pipeline, the boundary
    /// and the Web API (a PATCH, update only on an elastic table), then <c>UpsertAsync</c> with and without create-only and the server values
    /// of the pipeline and the boundary. Per case the outcome, the <c>Results</c>, the caller's Target after the call and the stored rows.
    /// </summary>
    [Fact]
    public async Task Upserts_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await EnsureCosmosTableAsync(kit);
        // Per path p: 100 + 20p the arranged row, 101 + 20p the new id, 102 + 20p the account; 180-182 the extra calls; 190 the owner
        // of the arranged rows, 191 the account a lookup names.
        var (owner, lookupAccount) = (Fixed(190), Fixed(191));
        var mine = Hundred(1);
        await ForgetAsync(kit, mine, "ed2-u-");
        await ForgetUserAsync(kit, owner);
        var file = new StringBuilder();
        var handlers = new StringBuilder();
        try
        {
            kit.Name(owner, "owner");
            kit.Name(lookupAccount, "lookup account");
            await NewUserAsync(kit, owner, Fixed(192), "ed2-upsert owner", ("prvReadnew_ed1sensor", DepthMask.Global));
            await kit.Admin.CreateAsync(new Entity("account", lookupAccount) { ["name"] = "ed2-upsert account" });
            var cases = UpsertCases(kit, lookupAccount);
            var paths = Paths();
            async Task ArrangeAsync(Guid row, string? partition, string name)
            {
                if (partition is null) return;
                var arranged = new Entity(Sensor, row)
                {
                    ["new_name"] = name + "-arranged", ["new_value"] = 1, [Ttl] = 3600, ["new_payload"] = """{"kept":false}""", ["new_notes"] = "notes",
                    [AccountLookup] = new EntityReference("account", lookupAccount), ["ownerid"] = new EntityReference(User, owner),
                };
                if (partition.Length > 0) arranged[Pid] = partition;
                await kit.Admin.CreateAsync(arranged);
            }
            for (var p = 0; p < 4; p++)
            {
                var path = p < 3 ? paths[p].Name : "webapi";
                var ids = new UpsertIds(Fixed(100 + 20 * p), Fixed(101 + 20 * p), Fixed(102 + 20 * p), $"ed2-u-{p}");
                kit.Name(ids.Row, "row " + path);
                kit.Name(ids.New, "new " + path);
                kit.Name(ids.Account, "account " + path);
                file.Append("=== ").Append(path).Append(" ===\n");
                foreach (var c in cases)
                {
                    if (p == 3 && c.Web is null) continue;
                    await ForgetAsync(kit, [ids.Row, ids.New, ids.Account], ids.Name);
                    await ArrangeAsync(ids.Row, c.Arranged, ids.Name);
                    if (p < 3)
                    {
                        var request = c.Request(ids);
                        var sent = Sent(request);
                        var ((response, fault), seen) = await SeamAsync(handlers, $"{path} {c.Name}", () => paths[p].Run(kit, request));
                        seen.Handled.Should().BeEmpty($"{path} {c.Name}: the elastic Upsert is answered on the model (S.2e4d2 Task 3)");
                        file.Append(FaultLine(path, c.Name, response, fault)).Append(ResultsText(response, versions: await VersionsAsync(kit, [ids.Row, ids.New], ids.Name)))
                            .Append(CallerText(request, sent));
                    }
                    else file.Append(await WebAsync(kit, c.Name, c.Web!(ids), () => VersionsAsync(kit, [ids.Row, ids.New], ids.Name)));
                    file.Append(await SensorRowsAsync(kit, [ids.Row, ids.New], ids.Name)).Append(await AccountRowsAsync(kit, [ids.Account]));
                }
            }

            // UpsertAsync with and without create-only (the service), and server values (the pipeline and the boundary).
            file.Append("=== extra ===\n");
            var (extraRow, extraNew) = (Fixed(180), Fixed(181));
            kit.Name(extraRow, "extra row");
            kit.Name(extraNew, "extra new");
            const string Extra = "ed2-u-x";
            foreach (var createOnly in new[] { false, true })
                foreach (var arranged in new[] { false, true })
                {
                    var name = $"UpsertAsync createOnly {(createOnly ? "true" : "false")}, {(arranged ? "row exists" : "no row")}";
                    await ForgetAsync(kit, [extraRow, extraNew], Extra);
                    if (arranged) await ArrangeAsync(extraRow, "ed2-upsert-1", Extra);
                    var target = new Entity(Sensor, Keys(SensorId, arranged ? extraRow : extraNew, "ed2-upsert-1")) { ["new_name"] = Extra, ["new_value"] = 5 };
                    var ((response, fault), seen) = await SeamAsync(handlers, "service " + name, async () =>
                    {
                        try
                        {
                            return (await kit.Admin.UpsertAsync(target, createOnly), null);
                        }
                        catch (Exception ex)
                        {
                            return (null, Unwrap(ex));
                        }
                    });
                    seen.Handled.Should().BeEmpty($"service {name}: the elastic Upsert is answered on the model (S.2e4d2 Task 3)");
                    file.Append(FaultLine("service", name, response, fault)).Append(ResultsText(response, versions: await VersionsAsync(kit, [extraRow, extraNew], Extra)))
                        .Append(EntityText("caller Target", target))
                        .Append(await SensorRowsAsync(kit, [extraRow, extraNew], Extra));
                }
            var values = new Dictionary<string, object?> { ["new_value"] = 9 };
            foreach (var (path, run) in new (string, Func<OrganizationRequest, Task<(OrganizationResponse?, Exception?)>>)[]
                     {
                         ("pipeline", r => ViaPipelineAsync(kit, r, null, values)),
                         ("boundary", r => ViaBoundaryAsync(kit, r, null, values)),
                     })
            {
                await ForgetAsync(kit, [extraRow, extraNew], Extra);
                var request = new UpsertRequest { Target = new Entity(Sensor, Keys(SensorId, extraNew, "ed2-upsert-1")) { ["new_name"] = Extra } };
                var ((response, fault), seen) = await SeamAsync(handlers, $"{path} server values", () => run(request));
                seen.Handled.Should().BeEmpty($"{path} server values: the elastic Upsert is answered on the model (S.2e4d2 Task 3)");
                file.Append(FaultLine(path, "server values", response, fault)).Append(CallerText(request))
                    .Append(await SensorRowsAsync(kit, [extraRow, extraNew], Extra));
            }
            // M2 and M3: a replace of a new_ed2cosmos row that has a file (the file is kept) and a lookup to the sensor given by key (it
            // resolves, and the caller's EntityReference gets its id); then the same lookup on a create.
            file.Append("=== new_ed2cosmos ===\n");
            const string CosmosName = "ed2-u-c", P1 = "ed2-upsert-1";
            for (var p = 0; p < 3; p++)
            {
                var path = paths[p].Name;
                var (row, sensor) = (Fixed(170 + p), Fixed(175 + p));
                kit.Name(row, "cosmos row " + path);
                kit.Name(sensor, "sensor " + path);
                foreach (var replace in new[] { true, false })
                {
                    var name = replace ? "replace by key of a row with a file, a lookup to the sensor by key" : "create by key, a lookup to the sensor by key";
                    await ForgetAsync(kit, [row, sensor], CosmosName);
                    await kit.Admin.CreateAsync(new Entity(Sensor, sensor) { ["new_name"] = CosmosName, [Pid] = P1 });
                    Guid? fileId = null;
                    if (replace)
                    {
                        await kit.Admin.CreateAsync(new Entity(Cosmos, row) { ["pb_name"] = CosmosName + "-arranged", ["new_text"] = "arranged", [Pid] = P1 });
                        fileId = await UploadFileAsync(kit, row);
                    }
                    var request = new UpsertRequest
                    {
                        Target = new Entity(Cosmos, Keys(CosmosId, row, P1))
                        {
                            ["pb_name"] = CosmosName, [SensorLookup] = new EntityReference(Sensor, Keys(SensorId, sensor, P1)),
                        },
                    };
                    var sent = Sent(request);
                    var ((response, fault), seen) = await SeamAsync(handlers, $"{path} {name}", () => paths[p].Run(kit, request));
                    seen.Handled.Should().BeEmpty($"{path} {name}: the elastic Upsert is answered on the model (S.2e4d2 Task 3)");
                    file.Append(FaultLine(path, name, response, fault)).Append(ResultsText(response, versions: await VersionsAsync(kit, [row], CosmosName)))
                        .Append(CallerText(request, sent))
                        .Append(await RowsAsync(kit, "stored " + Cosmos,
                            $"SELECT {CosmosId}, {Pid}, pb_name, new_text, {SensorLookup} FROM data.{Cosmos} WHERE {CosmosId} = '{row:D}'"));
                    var stored = await TestSql.CountAsync(kit.ConnectionString, $"SELECT COUNT(*) FROM data.{Cosmos} WHERE {CosmosId} = @id", ("@id", row)) > 0
                        ? ((RetrieveResponse)await kit.Admin.ExecuteAsync(new RetrieveRequest
                        {
                            Target = new EntityReference(Cosmos, Keys(CosmosId, row, P1)), ColumnSet = new Microsoft.Xrm.Sdk.Query.ColumnSet(FileColumn),
                        })).Entity.GetAttributeValue<Guid?>(FileColumn)
                        : null;
                    file.Append("  stored ").Append(FileColumn).Append(": ")
                        .Append(fileId is null ? stored is null ? "none" : "a file" : stored == fileId ? "the arranged file" : stored is null ? "none" : "another file").Append('\n');
                }
                await ForgetAsync(kit, [row, sensor], CosmosName);
            }
            CoreDump.AssertGolden("upsert.txt", kit.Normalize(file.ToString()), Golden);
        }
        finally
        {
            CoreOperations.MessageRequest.Value = null;
            CoreHandOff.HandlerRequest.Value = null;
            WriteHandlers(nameof(Upserts_are_todays), handlers);
            await ForgetAsync(kit, mine, "ed2-u-");
            await ForgetUserAsync(kit, owner);
        }
    }

    // ---- S.2e4d2, Task 3: the elastic Upsert leaves the bridge ----------------------------------------------------------------

    /// <summary>
    /// Review Focus 1 and 4, Decision 3: the model <see cref="ElasticUpsert.ExecuteAsync"/> changes the caller's <see cref="ModelRecord"/>
    /// in place as the SDK handler changed the held <c>Entity</c>: a Target by key (<c>{pk}</c> and <c>partitionid</c>) gets its
    /// <c>Id</c>, and <c>partitionid</c> is appended last, also when a write rule refuses it afterwards (a <c>ttlinseconds</c> of -1).
    /// Through the SDK boundary, the caller's <c>Entity</c> by key shows the <c>upsert.txt</c> line of the boundary after a success and
    /// after that fault (<c>CoreSdkBoundary.KeepCallerTarget</c> takes Upsert). A replace sets each column of
    /// <see cref="ElasticTables.UpsertClearedColumns"/> to null: the stored row is the one of <c>upsert.txt</c>.
    /// </summary>
    [Fact]
    public async Task Upsert_keeps_the_callers_target()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await EnsureCosmosTableAsync(kit);
        const string P = "ed2-upsert-1", Name = "ed2-u-2";
        var (created, refused, replaced, account) = (Fixed(195), Fixed(196), Fixed(197), Fixed(198));
        List<Guid> ids = [created, refused, replaced, account];
        var golden = GoldenLines("upsert.txt");
        await ForgetAsync(kit, ids, Name);
        try
        {
            var table = kit.Store.GetTable(Sensor)!;
            async Task<(Xrmd.Model.Messages.Response? Response, Exception? Fault)> ModelAsync(ModelRecord target)
            {
                await using var scope = kit.Services.CreateAsyncScope();
                var upsert = new ElasticUpsert(scope.ServiceProvider.GetRequiredService<CoreOperations>());
                await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
                await using var tx = await conn.BeginTransactionAsync();
                try
                {
                    var response = await upsert.ExecuteAsync(new DataSession(conn, tx), kit.Caller, target, new ModelRequest { Name = "Upsert" }, default);
                    await tx.CommitAsync();
                    return (response, null);
                }
                catch (Exception ex)
                {
                    await tx.RollbackAsync();
                    return (null, ex);
                }
            }
            ModelRecord ByKey(Guid id) => new(Sensor) { KeyAttributes = { [SensorId] = id, [Pid] = P }, ["new_name"] = Name, ["new_value"] = 5 };

            // The model Target by key: the id filled and partitionid appended last.
            var target = ByKey(created);
            var (response, fault) = await ModelAsync(target);
            fault.Should().BeNull();
            response!.Name.Should().Be("Upsert");
            response.Results["RecordCreated"].Should().Be(true);
            response.Results["Target"].Should().BeOfType<RecordReference>().Which.Id.Should().Be(created);
            target.Id.Should().Be(created);
            target.Attributes.Keys.Should().Equal("new_name", "new_value", Pid);
            target[Pid].Should().Be(P);

            // A write rule that refuses the Target after the id was filled: the Target keeps the id and partitionid.
            var bad = ByKey(refused);
            bad.Attributes.Remove("new_value");
            bad[Ttl] = -1;
            (_, fault) = await ModelAsync(bad);
            fault.Should().BeOfType<XrmdFaultException>().Which.HttpStatus.Should().Be(400);
            bad.Id.Should().Be(refused);
            bad.Attributes.Keys.Should().Equal("new_name", Ttl, Pid);
            (await TestSql.CountAsync(kit.ConnectionString, $"SELECT COUNT(*) FROM data.{Sensor} WHERE {SensorId} = @id", ("@id", refused))).Should().Be(0);

            // Through the boundary: the caller's Entity as upsert.txt's boundary lines (the same id name, so the same text).
            string CallerLines(string caseName)
            {
                var at = Array.IndexOf(golden, golden.First(l => l.StartsWith($"boundary {caseName}: ", StringComparison.Ordinal)));
                var first = Array.FindIndex(golden, at + 1, l => l.StartsWith("  caller Target: ", StringComparison.Ordinal));
                return golden[first] + "\n" + golden[first + 1] + "\n";
            }
            kit.Name(refused, "new boundary");
            await ForgetAsync(kit, ids, Name);
            var success = new UpsertRequest { Target = new Entity(Sensor, Keys(SensorId, refused, P)) { ["new_name"] = Name, ["new_value"] = 5 } };
            var sent = Sent(success);
            var (sdkResponse, sdkFault) = await ViaBoundaryAsync(kit, success);
            sdkFault.Should().BeNull();
            sdkResponse.Should().BeOfType<UpsertResponse>().Which.RecordCreated.Should().BeTrue();
            kit.Normalize(CallerText(success, sent)).Should().Be(CallerLines("create by key (pk and partitionid)"));
            await ForgetAsync(kit, ids, Name);
            var failing = new UpsertRequest { Target = new Entity(Sensor, Keys(SensorId, refused, P)) { ["new_name"] = Name, [Ttl] = -1 } };
            sent = Sent(failing);
            (_, sdkFault) = await ViaBoundaryAsync(kit, failing);
            sdkFault.Should().BeOfType<XrmdFaultException>().Which.HttpStatus.Should().Be(400);
            kit.Normalize(CallerText(failing, sent)).Should().Be(CallerLines("validation fails after the id was filled (ttlinseconds 0)"));

            // A replace clears every column the Target does not carry: the stored row of upsert.txt (its owner aside).
            kit.Name(replaced, "row boundary");
            await kit.Admin.CreateAsync(new Entity("account", account) { ["name"] = "ed2-upsert account" });
            await kit.Admin.CreateAsync(new Entity(Sensor, replaced)
            {
                ["new_name"] = Name + "-arranged", ["new_value"] = 1, [Ttl] = 3600, ["new_payload"] = """{"kept":false}""", ["new_notes"] = "notes",
                [AccountLookup] = new EntityReference("account", account), [Pid] = P,
            });
            var replacement = ByKey(replaced);
            var cleared = ElasticTables.UpsertClearedColumns(table, replacement.Contains);
            cleared.Should().Contain([Ttl, "new_payload", "new_notes", AccountLookup]);
            (response, fault) = await ModelAsync(replacement);
            fault.Should().BeNull();
            response!.Results["RecordCreated"].Should().Be(false);
            var stored = await TestSql.RowsAsync(kit.ConnectionString,
                $"SELECT {string.Join(", ", cleared)} FROM data.{Sensor} WHERE {SensorId} = '{replaced:D}'");
            stored.Should().ContainSingle().Which.Should().OnlyContain(v => v == null, "a replace sets each cleared column to null");
            static string WithoutOwner(string line) => line[..line.IndexOf(", ownerid=", StringComparison.Ordinal)];
            var row = kit.Normalize(await SensorRowsAsync(kit, [replaced], "ed2-u-none")).Split('\n')[1];
            var goldenRow = golden[Array.FindIndex(golden, Array.IndexOf(golden, golden.First(l => l.StartsWith("boundary replace by key (pk and partitionid): ", StringComparison.Ordinal))),
                l => l.StartsWith("  --- stored new_ed1sensor: 1 row(s) ---", StringComparison.Ordinal)) + 1];
            WithoutOwner(row).Should().Be(WithoutOwner(goldenRow));
        }
        finally
        {
            await ForgetAsync(kit, ids, Name);
        }
    }

    /// <summary>
    /// Review Focus 5, Decision 3: the elastic Upsert is no longer bridged (the bridge kept 11 names: the six file messages and the five
    /// audit messages; 6 since S.2f2 moved the audit messages), the SDK boundary pairs its model response with an <see cref="UpsertResponse"/> named for it, and through
    /// the pipeline the core answers it on the model request: the pipeline holds no window for it (<see cref="CoreHandOff.Held"/>) and no
    /// SDK handler runs (<see cref="CoreHandOff.HandlerRequest"/>). The SDK members only the SDK handler called are gone: the SDK
    /// <c>ElasticRecordKey.From</c>, the SDK <c>ElasticRecords.FindAsync</c> and the SDK <c>ElasticTables.UpsertClearedColumns</c>.
    /// <c>upsert.txt</c> and <c>steps.txt</c> stay byte-identical (their own probes), and <c>parameters.txt</c> too except the two lines
    /// edited by hand under the Task 3 seam note of the golden README.
    /// </summary>
    [Fact]
    public async Task Upsert_left_the_bridge()
    {
        CoreSdkMessages.Bridged.Should().BeEquivalentTo([
            "InitializeFileBlocksUpload", "UploadBlock", "CommitFileBlocksUpload", "DeleteFile", "InitializeFileBlocksDownload", "DownloadBlock"]);
        CoreSdkMessages.Bridged.Should().HaveCount(6);
        var typed = CoreResponses.Typed("Upsert");
        typed.GetType().Should().Be(typeof(UpsertResponse));
        typed.ResponseName.Should().Be("Upsert");

        static bool FirstTableIsModel(System.Reflection.MethodInfo m) =>
            m.GetParameters().FirstOrDefault(p => p.ParameterType == typeof(Xrmd.Model.Metadata.TableDefinition)
                || p.ParameterType == typeof(EntityMetadata)) is { } first && first.ParameterType == typeof(Xrmd.Model.Metadata.TableDefinition);
        typeof(ElasticRecordKey).GetMethods().Where(m => m.Name == "From").Should().OnlyContain(m => m.GetParameters()[0].ParameterType == typeof(Xrmd.Model.Metadata.TableDefinition));
        var finds = typeof(ElasticRecords).GetMethods().Where(m => m.Name == "FindAsync").ToList();
        finds.Should().NotBeEmpty();
        finds.Where(m => !FirstTableIsModel(m)).Should().BeEmpty("the SDK FindAsync (an EntityMetadata table) is gone");
        typeof(ElasticTables).GetMethods().Where(m => m.Name == "UpsertClearedColumns")
            .Should().NotBeEmpty().And.OnlyContain(m => m.GetParameters().All(p => p.ParameterType != typeof(Entity)));

        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await EnsureCosmosTableAsync(kit);
        const string P = "ed2-upsert-1", Name = "ed2-u-l";
        var (id, other) = (Fixed(193), Fixed(194));
        await ForgetAsync(kit, [id, other], Name);
        var handled = new List<string?>();
        var held = new List<string?>();
        CoreHandOff.HandlerRequest.Value = r => handled.Add(r.RequestName);
        CoreHandOff.Held.Value = r => held.Add(r.Name);
        try
        {
            foreach (var target in new[] { id, other })
            {
                var request = new UpsertRequest { Target = new Entity(Sensor, Keys(SensorId, target, P)) { ["new_name"] = Name } };
                var (response, fault) = await ViaPipelineAsync(kit, request);
                fault.Should().BeNull();
                response.Should().BeOfType<UpsertResponse>().Which.RecordCreated.Should().BeTrue();
                ((Entity)request.Target).Id.Should().Be(target, "the caller's Entity gets the id of its key");
            }
            var replace = new UpsertRequest { Target = new Entity(Sensor, id) { ["new_name"] = Name } };
            replace[PartitionParameter] = P;
            var (replaced, replaceFault) = await ViaPipelineAsync(kit, replace);
            replaceFault.Should().BeNull();
            replaced.Should().BeOfType<UpsertResponse>().Which.RecordCreated.Should().BeFalse();
            handled.Should().BeEmpty("the elastic Upsert never reaches an SDK handler");
            held.Should().NotContain(n => string.Equals(n, "Upsert", StringComparison.OrdinalIgnoreCase), "the pipeline holds no window for the elastic Upsert");
        }
        finally
        {
            CoreHandOff.HandlerRequest.Value = null;
            CoreHandOff.Held.Value = null;
            await ForgetAsync(kit, [id, other], Name);
        }
    }

    /// <summary>
    /// Decision 3, Global Constraints: <c>ElasticUpsert.cs</c> names no SDK type (also not in a fully qualified name, a string or a
    /// <c>cref</c>) and calls no SDK view or conversion, as <see cref="Cosmos_files_are_sdk_free"/>.
    /// </summary>
    [Fact]
    public void Upsert_file_is_sdk_free()
    {
        const string file = "src/Xrmd.Core/Elastic/ElasticUpsert.cs";
        var text = File.ReadAllText(Path.Combine(ElasticEdgeProbeTests.RepositoryRoot(), file));
        ElasticEdgeProbeTests.SdkNamespace.IsMatch(text).Should().BeFalse($"{file} names no SDK namespace");
        foreach (var name in ElasticEdgeProbeTests.NotOnTheModel.Append("EntityOf("))
            text.Should().NotContain(name, $"{file} is on the model");
    }

    // ---- ExecuteCosmosSqlQuery ------------------------------------------------------------------------------------------------

    /// <summary>A parameter left out of a request (<see cref="Query"/>).</summary>
    private static readonly object Omit = new();

    /// <summary>An ExecuteCosmosSqlQuery on <c>new_ed2cosmos</c> with <paramref name="text"/>, then the parameters given (<see cref="Omit"/> removes one).</summary>
    private static OrganizationRequest Query(object? text, params (string Name, object? Value)[] parameters)
    {
        var request = new OrganizationRequest(CosmosMessage) { ["QueryText"] = text, ["EntityLogicalName"] = Cosmos };
        foreach (var (name, value) in parameters)
            if (ReferenceEquals(value, Omit)) request.Parameters.Remove(name);
            else request[name] = value;
        if (ReferenceEquals(text, Omit)) request.Parameters.Remove("QueryText");
        return request;
    }

    /// <summary>The function call <c>ExecuteCosmosSqlQuery(QueryText=@p1,EntityLogicalName=@p2,…)</c> with each parameter as an alias.</summary>
    private static string Function(string? text, string? table = Cosmos, string? parameters = null, string? pageSize = null, string? partition = null,
        string? cookie = null)
    {
        var names = new List<string>();
        var values = new List<string>();
        void Add(string name, string alias, string? value)
        {
            if (value is null) return;
            names.Add($"{name}=@{alias}");
            values.Add($"@{alias}={Uri.EscapeDataString(value)}");
        }
        Add("QueryText", "p1", text is null ? null : "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'");
        Add("EntityLogicalName", "p2", table is null ? null : $"'{table}'");
        Add("QueryParameters", "p3", parameters);
        Add("PageSize", "p4", pageSize);
        Add("PartitionId", "p5", partition is null ? null : $"'{partition}'");
        Add("PagingCookie", "p6", cookie is null ? null : $"'{cookie}'");
        return $"{CosmosMessage}({string.Join(",", names)})?{string.Join("&", values)}";
    }

    private sealed record CosmosCase(string Name, Func<OrganizationRequest> Request, string? Web, bool AsUser = false);

    private const string AllColumns =
        "SELECT c.props.pb_name, c.props.new_text, c.props.new_memo, c.props.new_whole, c.props.new_big, c.props.new_decimal, c.props.new_float, " +
        "c.props.new_flag, c.props.new_local, c.props.new_dateonly, c.props.new_tzi, c.props.new_choice, c.props.new_accountid, c.props.ownerid, " +
        "c.props.new_ed2cosmosid, c.props.partitionid, c.props.ttlinseconds, c.props.new_payload, c.props.new_secret FROM c";

    private const string ByText = "SELECT c.props.pb_name AS n FROM c WHERE c.props.new_text = @v";

    /// <param name="valueKinds">S.2e4d2 Task 2, fix round 1: also the <c>QueryParameters</c> values of the SDK types the mirror reads in as
    /// another model type (arrays of the known types, a query, a column set, a relationship, entity filters); only the cosmos test
    /// (<c>cosmos.txt</c>) runs them, captured on the code before Task 2.</param>
    private static List<CosmosCase> CosmosCases(Guid reference, bool valueKinds = false)
    {
        static ParameterCollection One(object? value) => new() { ["@v"] = value };
        static string Typed(string type, string value) => $$"""{"Keys":["@v"],"Values":[{"Type":"{{type}}","Value":"{{value}}"}]}""";
        const string Paths = "SELECT c.props.pb_name AS n, c.props.new_payload AS whole, c.props.new_payload.s AS property, " +
            "c.props.new_payload.list[1].x AS indexed, c.props.new_payload.list[0] AS first, c.props.new_payload.nope AS missing, " +
            "c.props.new_payload.list[9] AS beyond, c.props.new_payload.s.deeper AS scalar, c.props.new_payload.s[0] AS indexOnText, " +
            "c.props.new_payload.list.k AS propertyOnArray FROM c";
        var pad = "SELECT c.props.pb_name AS n FROM c WHERE c.props.new_text = '";
        var at32768 = pad + new string('a', 32768 - pad.Length - 1) + "'";
        var at32769 = pad + new string('a', 32769 - pad.Length - 1) + "'";
        const string Ordered = "SELECT c.props.pb_name AS n FROM c ORDER BY c.props.new_whole";
        return
        [
            new("projection of every column", () => Query(AllColumns), Function(AllColumns)),
            new("SELECT *", () => Query("SELECT * FROM c"), Function("SELECT * FROM c")),
            new("JSON paths (property, index, missing, wrong kind)", () => Query(Paths), Function(Paths)),
            new("a path into a non-JSON column", () => Query("SELECT c.props.new_text.x FROM c"), Function("SELECT c.props.new_text.x FROM c")),
            new("filter on a JSON path", () => Query("SELECT c.props.pb_name AS n FROM c WHERE c.props.new_payload.k = 1"),
                Function("SELECT c.props.pb_name AS n FROM c WHERE c.props.new_payload.k = 1")),
            new("QueryParameters string", () => Query(ByText, ("QueryParameters", One("text 1"))), Function(ByText, parameters: Typed("System.String", "text 1"))),
            new("QueryParameters int", () => Query("SELECT c.props.pb_name AS n FROM c WHERE c.props.new_whole = @v", ("QueryParameters", One(10))),
                Function("SELECT c.props.pb_name AS n FROM c WHERE c.props.new_whole = @v", parameters: Typed("System.Int32", "10"))),
            new("QueryParameters long", () => Query("SELECT c.props.pb_name AS n FROM c WHERE c.props.new_big = @v", ("QueryParameters", One(9000000002L))),
                Function("SELECT c.props.pb_name AS n FROM c WHERE c.props.new_big = @v", parameters: Typed("System.Int64", "9000000002"))),
            new("QueryParameters double", () => Query("SELECT c.props.pb_name AS n FROM c WHERE c.props.new_float = @v", ("QueryParameters", One(3.5))),
                Function("SELECT c.props.pb_name AS n FROM c WHERE c.props.new_float = @v", parameters: Typed("System.Double", "3.5"))),
            new("QueryParameters decimal", () => Query("SELECT c.props.pb_name AS n FROM c WHERE c.props.new_decimal = @v", ("QueryParameters", One(15.34m))),
                Function("SELECT c.props.pb_name AS n FROM c WHERE c.props.new_decimal = @v", parameters: Typed("System.Decimal", "15.34"))),
            new("QueryParameters bool", () => Query("SELECT c.props.pb_name AS n FROM c WHERE c.props.new_flag = @v", ("QueryParameters", One(true))),
                Function("SELECT c.props.pb_name AS n FROM c WHERE c.props.new_flag = @v", parameters: Typed("System.Boolean", "true"))),
            new("QueryParameters Guid", () => Query(ByText, ("QueryParameters", One(reference))), Function(ByText, parameters: Typed("System.Guid", reference.ToString("D")))),
            new("QueryParameters DateTime", () => Query(ByText, ("QueryParameters", One(new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc)))),
                Function(ByText, parameters: Typed("System.DateTime", "2001-02-03T04:05:06Z"))),
            new("QueryParameters EntityReference", () => Query(ByText, ("QueryParameters", One(new EntityReference("account", reference)))), null),
            new("QueryParameters OptionSetValue", () => Query(ByText, ("QueryParameters", One(new OptionSetValue(ChoiceA)))), null),
            new("QueryParameters Money", () => Query(ByText, ("QueryParameters", One(new Money(1.5m)))), null),
            new("QueryParameters null", () => Query(ByText, ("QueryParameters", One(null))), null),
            new("QueryParameters a nested ParameterCollection", () => Query(ByText, ("QueryParameters", One(new ParameterCollection { ["@w"] = "x" }))), null),
            new("QueryParameters an array", () => Query(ByText, ("QueryParameters", One(new[] { 1, 2 }))), null),
            new("QueryParameters Entity", () => Query(ByText, ("QueryParameters", One(new Entity("account", reference) { ["name"] = "x" }))), null),
            new("QueryParameters EntityCollection", () => Query(ByText, ("QueryParameters", One(new EntityCollection([new Entity("account", reference)]) { EntityName = "account" }))), null),
            new("QueryParameters EntityReferenceCollection", () => Query(ByText, ("QueryParameters", One(new EntityReferenceCollection { new EntityReference("account", reference) }))), null),
            new("QueryParameters OptionSetValueCollection", () => Query(ByText, ("QueryParameters", One(new OptionSetValueCollection { new OptionSetValue(ChoiceA) }))), null),
            new("QueryParameters AliasedValue", () => Query(ByText, ("QueryParameters", One(new AliasedValue("account", "name", "x")))), null),
            .. (valueKinds ? ValueKinds() : []),
            new("QueryParameters as a string", () => Query(ByText, ("QueryParameters", "@v=text 1")), null),
            new("QueryParameters as a Dictionary", () => Query(ByText, ("QueryParameters", new Dictionary<string, object> { ["@v"] = "text 1" })), null),
            new("QueryParameters a key without @", () => Query(ByText, ("QueryParameters", new ParameterCollection { ["v"] = "text 1" })),
                Function(ByText, parameters: """{"Keys":["v"],"Values":[{"Type":"System.String","Value":"text 1"}]}""")),
            new("QueryParameters a parameter given twice", () => Query(ByText, ("QueryParameters", new ParameterCollection { ["v"] = "text 1", ["@v"] = "text 1" })),
                Function(ByText, parameters: """{"Keys":["v","@v"],"Values":[{"Type":"System.String","Value":"text 1"},{"Type":"System.String","Value":"text 1"}]}""")),
            new("QueryParameters missing a parameter", () => Query(ByText), Function(ByText)),
            new("QueryText missing", () => Query(Omit), Function(null)),
            new("QueryText an int", () => Query(5), null),
            new("QueryText whitespace", () => Query("   "), Function("   ")),
            new("QueryText of 32768 characters", () => Query(at32768), null),
            new("QueryText of 32769 characters", () => Query(at32769), null),
            new("EntityLogicalName missing", () => Query("SELECT c.props.pb_name FROM c", ("EntityLogicalName", Omit)), Function("SELECT c.props.pb_name FROM c", table: null)),
            new("EntityLogicalName unknown", () => Query("SELECT c.props.pb_name FROM c", ("EntityLogicalName", "new_ed2nosuch")),
                Function("SELECT c.props.pb_name FROM c", table: "new_ed2nosuch")),
            new("EntityLogicalName account", () => Query("SELECT c.props.name FROM c", ("EntityLogicalName", "account")), Function("SELECT c.props.name FROM c", table: "account")),
            new("EntityLogicalName in upper case", () => Query("SELECT c.props.pb_name AS n FROM c", ("EntityLogicalName", "NEW_ED2COSMOS")),
                Function("SELECT c.props.pb_name AS n FROM c", table: "NEW_ED2COSMOS")),
            new("PageSize an int", () => Query(Ordered, ("PageSize", 2)), null),
            new("PageSize a long", () => Query(Ordered, ("PageSize", 2L)), Function(Ordered, pageSize: "2")),
            new("PageSize 0", () => Query(Ordered, ("PageSize", 0)), Function(Ordered, pageSize: "0")),
            new("PageSize 5001", () => Query(Ordered, ("PageSize", 5001)), Function(Ordered, pageSize: "5001")),
            new("PageSize a string", () => Query(Ordered, ("PageSize", "2")), Function(Ordered, pageSize: "'2'")),
            new("PagingCookie not valid", () => Query(Ordered, ("PageSize", 2), ("PagingCookie", "not a cookie!")), Function(Ordered, pageSize: "2", cookie: "not a cookie!")),
            new("PagingCookie an int", () => Query(Ordered, ("PageSize", 2), ("PagingCookie", 5)), null),
            new("PartitionId a string", () => Query(Ordered, ("PartitionId", "ed2-cosmos-1")), Function(Ordered, partition: "ed2-cosmos-1")),
            new("PartitionId an int", () => Query(Ordered, ("PartitionId", 5)), null),
            new("PartitionId with an or filter", () => Query("SELECT c.props.pb_name AS n FROM c WHERE c.props.new_whole = 10 OR c.props.new_whole = 40",
                ("PartitionId", "ed2-cosmos-1")),
                Function("SELECT c.props.pb_name AS n FROM c WHERE c.props.new_whole = 10 OR c.props.new_whole = 40", partition: "ed2-cosmos-1")),
            new("the secured column as the probe user", () => Query("SELECT c.props.pb_name AS n, c.props.new_secret AS s, c.props.new_secret.k AS k FROM c"),
                null, AsUser: true),
            new("a filter on the secured column as the probe user", () => Query("SELECT c.props.pb_name AS n FROM c WHERE c.props.new_secret.k = 's1'"),
                null, AsUser: true),
            new("every column as the probe user", () => Query(AllColumns), null, AsUser: true),
            new("UnMaskedData true", () => Query(Ordered, (UnmaskedData.Parameter, true)), null),
            new("UnMaskedData false", () => Query(Ordered, (UnmaskedData.Parameter, false)), null),
            new("the message name in lower case", () => With(new OrganizationRequest(CosmosMessage.ToLowerInvariant()), ("QueryText", Ordered), ("EntityLogicalName", Cosmos)), null),
        ];

        List<CosmosCase> ValueKinds() =>
        [
            new("QueryParameters EntityReference[]", () => Query(ByText, ("QueryParameters", One(new[] { new EntityReference("account", reference) }))), null),
            new("QueryParameters Entity[]", () => Query(ByText, ("QueryParameters", One(new[] { new Entity("account", reference) }))), null),
            new("QueryParameters OptionSetValue[]", () => Query(ByText, ("QueryParameters", One(new[] { new OptionSetValue(ChoiceA) }))), null),
            new("QueryParameters Money[]", () => Query(ByText, ("QueryParameters", One(new[] { new Money(1.5m) }))), null),
            new("QueryParameters ColumnSet", () => Query(ByText, ("QueryParameters", One(new Microsoft.Xrm.Sdk.Query.ColumnSet("name")))), null),
            new("QueryParameters QueryExpression", () => Query(ByText, ("QueryParameters", One(new Microsoft.Xrm.Sdk.Query.QueryExpression("account")))), null),
            new("QueryParameters Relationship", () => Query(ByText, ("QueryParameters", One(new Relationship(CosmosToAccount)))), null),
            new("QueryParameters EntityFilters", () => Query(ByText, ("QueryParameters", One(EntityFilters.Entity))), null),
        ];
    }

    /// <summary>The <c>new_ed2cosmos</c> row <paramref name="k"/> of the cosmos probe: every column set, or only its name and partition when <paramref name="empty"/>.</summary>
    private static Entity CosmosRow(Guid id, int k, string partition, Guid account, bool empty = false)
    {
        var row = new Entity(Cosmos, id) { ["pb_name"] = $"ed2-c-{k}", [Pid] = partition };
        if (empty) return row;
        row["new_text"] = $"text {k}";
        row["new_memo"] = $"memo\nline {k}";
        row["new_whole"] = 10 * k;
        row["new_big"] = 9_000_000_000L + k;
        row["new_decimal"] = 12.34m + k;
        row["new_float"] = 0.5 + k;
        row["new_flag"] = k % 2 == 0;
        row["new_local"] = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc).AddDays(k);
        row["new_dateonly"] = new DateTime(2001, 2, 3).AddDays(k);
        row["new_tzi"] = new DateTime(2001, 2, 3, 4, 5, 6).AddDays(k);
        row["new_choice"] = new OptionSetValue(k % 2 == 0 ? ChoiceA : ChoiceB);
        row[AccountLookup] = new EntityReference("account", account);
        row["new_payload"] = $$"""{"k":{{k}},"list":[{{k}},{"x":"y{{k}}"}],"s":"t{{k}}"}""";
        row["new_secret"] = $$"""{"k":"s{{k}}"}""";
        row[Ttl] = 3600;
        return row;
    }

    /// <summary>The <c>Result</c> of a query response: <c>HasMore</c>, <c>Result</c> as it is and <c>PagingCookie</c> present or absent.</summary>
    private static string ExpandoText(OrganizationResponse? response)
    {
        if (response is null) return "";
        var text = new StringBuilder("  result keys: [").Append(string.Join(", ", response.Results.Keys.Order(StringComparer.Ordinal))).Append("]\n");
        if (!response.Results.TryGetValue("Result", out var value) || value is not Entity expando)
            return text.Append("  Result: ").Append(response.Results.TryGetValue("Result", out var other) ? other?.GetType().Name ?? "null" : "absent").Append('\n').ToString();
        text.Append("  Result: ").Append(expando.GetType().Name).Append('(').Append(expando.LogicalName).Append(") Id=").Append(expando.Id.ToString("D"))
            .Append(" Attributes=[").Append(string.Join(", ", expando.Attributes.Select(a => a.Key + ": " + (a.Value?.GetType().Name ?? "null")))).Append("]\n");
        text.Append("  HasMore: ").Append(Short(expando.Attributes.TryGetValue("HasMore", out var more) ? more : null)).Append('\n');
        text.Append("  Result JSON: ").Append(expando.Attributes.TryGetValue("Result", out var json) ? json as string ?? Short(json) : "absent").Append('\n');
        text.Append("  PagingCookie: ").Append(expando.Attributes.ContainsKey("PagingCookie") ? "present" : "absent").Append('\n');
        return text.ToString();
    }

    /// <summary>
    /// Review Focus 2 (<c>cosmos.txt</c>): ExecuteCosmosSqlQuery on <c>new_ed2cosmos</c> over six fixed rows (five with every column set, in
    /// two partitions, one with only its name): a projection of every column, <c>SELECT *</c>, each JSON path kind, each
    /// <c>QueryParameters</c> value type (accepted and refused), <c>QueryParameters</c> as a string and as a <c>Dictionary</c>, the
    /// <c>QueryText</c>, <c>EntityLogicalName</c>, <c>PageSize</c>, <c>PagingCookie</c> and <c>PartitionId</c> cases, three pages through the
    /// paging cookie, the secured column as the probe user, the unmasked-data parameter, the message name in lower case and server values;
    /// through the service, the pipeline, the boundary and the Web API function. First the CLR type of each column in a model row of the core
    /// (<c>RetrieveRecordsAsync</c>) against the SDK row (<c>RetrieveMultipleAsync</c>). Per case the outcome and the <c>Result</c>
    /// (<c>HasMore</c>, the JSON as it is, <c>PagingCookie</c> present).
    /// </summary>
    [Fact]
    public async Task Cosmos_queries_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await EnsureCosmosTableAsync(kit);
        kit.Name(Fixed(299), "parameter reference");
        // 200-205 the rows, 290 the account their lookup names, 291 the probe user, 292 its Entra object id.
        var rows = Enumerable.Range(0, 6).Select(k => Fixed(200 + k)).ToList();
        var (account, user, userObject) = (Fixed(290), Fixed(291), Fixed(292));
        var mine = Hundred(2);
        await ForgetAsync(kit, mine, "ed2-c-");
        await ForgetUserAsync(kit, user);
        var file = new StringBuilder();
        var handlers = new StringBuilder();
        try
        {
            for (var k = 0; k < rows.Count; k++) kit.Name(rows[k], "row " + k);
            kit.Name(account, "account");
            kit.Name(user, "probe user");
            await NewUserAsync(kit, user, userObject, "ed2-cosmos probe user", ("prvReadnew_ed2cosmos", DepthMask.Global));
            var probeUser = new Who(await TestServices.CallerAsync(kit.Services, userObject), userObject);
            await kit.Admin.CreateAsync(new Entity("account", account) { ["name"] = "ed2-cosmos account" });
            async Task ArrangeAsync()
            {
                await ForgetAsync(kit, rows, "ed2-c-");
                for (var k = 0; k < rows.Count; k++)
                    await kit.Admin.CreateAsync(CosmosRow(rows[k], k, k < 3 ? "ed2-cosmos-1" : "ed2-cosmos-2", account, empty: k == 5));
            }
            await ArrangeAsync();

            // Step 1: the CLR type of each column in a model row and in the SDK row of the same query.
            file.Append("=== row types ===\n");
            await using (var scope = kit.Services.CreateAsyncScope())
            await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
            {
                var core = scope.ServiceProvider.GetRequiredService<CoreOperations>();
                var columns = kit.Store.GetTable(Cosmos)!.Attributes!.Select(a => a.LogicalName!).Order(StringComparer.Ordinal).ToList();
                Xrmd.Query.Model.QueryModel Model()
                {
                    var q = new Xrmd.Query.Model.QueryModel { Root = new Xrmd.Query.Model.EntityNode { EntityName = Cosmos } };
                    foreach (var column in new[] { CosmosId, "pb_name", "new_text", "new_memo", "new_whole", "new_big", "new_decimal", "new_float", "new_flag",
                                 "new_local", "new_dateonly", "new_tzi", "new_choice", AccountLookup, "ownerid", Pid, Ttl, "new_payload", "new_secret" })
                        q.Root.Columns.Add(new Xrmd.Query.Model.ColumnNode(column));
                    q.Root.Filter.Conditions.Add(new Xrmd.Query.Model.ConditionNode(null, CosmosId, Xrmd.Model.Query.FilterOperator.Equal, [rows[1]]));
                    return q;
                }
                var session = new DataSession(conn, null);
                var model = (await core.RetrieveRecordsAsync(session, kit.Caller, Model(), default)).Records.Single();
                var sdk = (await core.RetrieveMultipleAsync(session, kit.Caller, Model(), default)).Entities.Single();
                foreach (var name in model.Attributes.Keys.Union(sdk.Attributes.Keys).Order(StringComparer.Ordinal))
                    file.Append("  ").Append(name).Append(": model ")
                        .Append(model.Attributes.TryGetValue(name, out var m) ? TypeName(m) : "absent").Append(", sdk ")
                        .Append(sdk.Attributes.TryGetValue(name, out var e) ? TypeName(e) : "absent").Append('\n');
            }

            var cases = CosmosCases(Fixed(299), valueKinds: true);
            var paths = Paths();
            for (var p = 0; p < 4; p++)
            {
                var path = p < 3 ? paths[p].Name : "webapi";
                file.Append("=== ").Append(path).Append(" ===\n");
                await ArrangeAsync();
                foreach (var c in cases)
                {
                    if (p == 3 && c.Web is null) continue;
                    if (p < 3)
                    {
                        var run = c.AsUser ? Paths(probeUser)[p].Run : paths[p].Run;
                        var request = c.Request();
                        var ((response, fault), seen) = await SeamAsync(handlers, $"{path} {c.Name}", () => run(kit, request));
                        seen.Handled.Should().BeEmpty($"{path} {c.Name}: ExecuteCosmosSqlQuery is answered on the model (S.2e4d2 Task 2)");
                        file.Append(FaultLine(path, c.Name, response, fault)).Append(ExpandoText(response));
                    }
                    else
                    {
                        // A cookie outside the three pages below is not followed: it is written {cookie}.
                        file.Append(Regex.Replace(await WebAsync(kit, c.Name, new WebCall(HttpMethod.Get, c.Web!)),
                            "\"PagingCookie\":\"[^\"]*\"", "\"PagingCookie\":\"{cookie}\""));
                    }
                }

                // Three pages through the paging cookie, then the cookie of the last page given back.
                const string Ordered = "SELECT c.props.pb_name AS n FROM c ORDER BY c.props.new_whole";
                string? cookie = null;
                for (var page = 1; page <= 3; page++)
                {
                    var name = $"page {page} of 3 (PageSize 2{(cookie is null ? "" : ", the cookie of page " + (page - 1))})";
                    string? next;
                    if (p < 3)
                    {
                        var request = Query(Ordered, ("PageSize", 2), ("PagingCookie", cookie ?? Omit));
                        var ((response, fault), seen) = await SeamAsync(handlers, $"{path} {name}", () => paths[p].Run(kit, request));
                        seen.Handled.Should().BeEmpty($"{path} {name}: ExecuteCosmosSqlQuery is answered on the model (S.2e4d2 Task 2)");
                        file.Append(FaultLine(path, name, response, fault)).Append(ExpandoText(response));
                        next = response?.Results["Result"] is Entity e && e.Attributes.TryGetValue("PagingCookie", out var c) ? c as string : null;
                    }
                    else
                    {
                        using var client = kit.CreateClient();
                        using var message = new HttpRequestMessage(HttpMethod.Get, Api + Function(Ordered, pageSize: "2", cookie: cookie));
                        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, client.BaseAddress!.ToString()));
                        using var answer = await client.SendAsync(message);
                        var body = JsonNode.Parse(await answer.Content.ReadAsStringAsync())!.AsObject();
                        next = body["PagingCookie"]?.GetValue<string>();
                        body.Remove("PagingCookie");
                        file.Append("webapi ").Append(name).Append(": ").Append(((int)answer.StatusCode).ToString(CultureInfo.InvariantCulture)).Append(' ')
                            .Append(Sorted(body)!.ToJsonString(Relaxed)).Append("\n  PagingCookie: ").Append(next is null ? "absent" : "present").Append('\n');
                    }
                    if (next is not null) file.Append("  cookie: {cookie-").Append(page).Append("}\n");
                    cookie = next;
                }
                cookie.Should().BeNull($"{path}: the third page is the last");
            }

            // Server values at the boundary and in the pipeline.
            file.Append("=== server values ===\n");
            var values = new Dictionary<string, object?> { ["new_whole"] = 1 };
            {
                var request = Query("SELECT c.props.pb_name AS n FROM c");
                var ((response, fault), seen) = await SeamAsync(handlers, "boundary server values", () => ViaBoundaryAsync(kit, request, null, values));
                seen.Handled.Should().BeEmpty("boundary server values: ExecuteCosmosSqlQuery is answered on the model (S.2e4d2 Task 2)");
                file.Append(FaultLine("boundary", "server values", response, fault)).Append(ExpandoText(response));
                request = Query("SELECT c.props.pb_name AS n FROM c");
                ((response, fault), seen) = await SeamAsync(handlers, "pipeline server values", () => ViaPipelineAsync(kit, request, null, values));
                seen.Handled.Should().BeEmpty("pipeline server values: ExecuteCosmosSqlQuery is answered on the model (S.2e4d2 Task 2)");
                file.Append(FaultLine("pipeline", "server values", response, fault)).Append(ExpandoText(response));
            }
            CoreDump.AssertGolden("cosmos.txt", kit.Normalize(file.ToString()), Golden);
        }
        finally
        {
            CoreOperations.MessageRequest.Value = null;
            CoreHandOff.HandlerRequest.Value = null;
            WriteHandlers(nameof(Cosmos_queries_are_todays), handlers);
            await ForgetAsync(kit, mine, "ed2-c-");
            await ForgetUserAsync(kit, user);
        }
    }

    // ---- S.2e4d2, Task 2: ExecuteCosmosSqlQuery leaves the bridge -------------------------------------------------------------------

    /// <summary>The lines of the golden <paramref name="name"/> (read only: the probes above keep it byte-identical).</summary>
    private static string[] GoldenLines(string name) =>
        File.ReadAllLines(Path.Combine(ElasticEdgeProbeTests.RepositoryRoot(), "tests", "fixtures", Golden, name));

    /// <summary>The model row of <see cref="CosmosRow"/>: the values a model row of the core holds (<c>cosmos.txt</c>, "row types").</summary>
    private static ModelRecord CosmosModelRow(Guid id, int k, string partition, Guid account, Guid owner, bool empty = false)
    {
        var row = new ModelRecord(Cosmos, id) { ["pb_name"] = $"ed2-c-{k}", [Pid] = partition, ["ownerid"] = new RecordReference { LogicalName = User, Id = owner }, [CosmosId] = id };
        if (empty) return row;
        row["new_text"] = $"text {k}";
        row["new_memo"] = $"memo\nline {k}";
        row["new_whole"] = 10 * k;
        row["new_big"] = 9_000_000_000L + k;
        row["new_decimal"] = 12.34m + k;
        row["new_float"] = 0.5 + k;
        row["new_flag"] = k % 2 == 0;
        row["new_local"] = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc).AddDays(k);
        row["new_dateonly"] = new DateTime(2001, 2, 3, 0, 0, 0, DateTimeKind.Utc).AddDays(k);
        row["new_tzi"] = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc).AddDays(k);
        row["new_choice"] = new Xrmd.Model.Records.ChoiceValue(k % 2 == 0 ? ChoiceA : ChoiceB);
        row[AccountLookup] = new RecordReference { LogicalName = "account", Id = account };
        row["new_payload"] = $$"""{"k":{{k}},"list":[{{k}},{"x":"y{{k}}"}],"s":"t{{k}}"}""";
        row["new_secret"] = $$"""{"k":"s{{k}}"}""";
        row[Ttl] = 3600;
        return row;
    }

    /// <summary>
    /// Review Focus 2, Decision 2: <see cref="ElasticCosmosQuery.WriteResult"/> on model rows holding <c>cosmos.txt</c>'s values (a
    /// <see cref="RecordReference"/> lookup and owner, a <see cref="Xrmd.Model.Records.ChoiceValue"/> and each primitive) writes that
    /// golden's JSON of the projection of every column, and the <see cref="Xrmd.Model.Records.MoneyValue"/> and
    /// <see cref="Xrmd.Model.Records.ChoiceValues"/> arms (no elastic column holds them, E9) write a number and an array as the SDK arms
    /// did. <see cref="ElasticCosmosQuery.ExecuteAsync"/> on a model request whose <c>QueryParameters</c> is a <see cref="Xrmd.Model.Messages.ParameterBag"/>
    /// holding a model value refuses it with <c>cosmos.txt</c>'s text naming the SDK type the caller sent, and a plain dictionary with
    /// "must be a ParameterCollection".
    /// </summary>
    [Fact]
    public async Task Cosmos_query_is_on_the_model()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await EnsureCosmosTableAsync(kit);
        var golden = GoldenLines("cosmos.txt");
        var reference = Fixed(299);
        var (account, owner) = (Fixed(290), kit.Caller.UserId);
        var ids = Enumerable.Range(0, 6).Select(k => Fixed(200 + k)).ToList();
        for (var k = 0; k < ids.Count; k++) kit.Name(ids[k], "row " + k);
        kit.Name(account, "account");

        var table = kit.Store.GetTable(Cosmos)!;
        var plan = Xrmd.Query.Cosmos.CosmosQueryTranslator.Translate(Xrmd.Query.Cosmos.CosmosSqlParser.Parse(AllColumns), table,
            new Dictionary<string, object?>(), null, null);
        var rows = ids.Select((id, k) => CosmosModelRow(id, k, k < 3 ? "ed2-cosmos-1" : "ed2-cosmos-2", account, owner, empty: k == 5)).ToList();
        var json = kit.Normalize(ElasticCosmosQuery.WriteResult(rows, plan.Projection, table));
        var at = Array.IndexOf(golden, "service projection of every column: OK OrganizationResponse|ExecuteCosmosSqlQuery");
        at.Should().BeGreaterThan(0);
        golden.Skip(at + 1).First(l => l.StartsWith("  Result JSON: ", StringComparison.Ordinal)).Should().Be("  Result JSON: " + json);

        var other = new ModelRecord("x")
        {
            ["m"] = new Xrmd.Model.Records.MoneyValue(1.5m),
            ["c"] = new Xrmd.Model.Records.ChoiceValues { new(ChoiceA), new(ChoiceB) },
        };
        ElasticCosmosQuery.WriteResult([other], [new("m", "m", []), new("c", "c", [])])
            .Should().Be("""[{"m":1.5,"c":[100000000,100000001]}]""");

        (string Case, object? Value)[] refused =
        [
            ("QueryParameters EntityReference", new RecordReference { LogicalName = "account", Id = reference }),
            ("QueryParameters OptionSetValue", new Xrmd.Model.Records.ChoiceValue(ChoiceA)),
            ("QueryParameters Money", new Xrmd.Model.Records.MoneyValue(1.5m)),
            ("QueryParameters null", null),
            ("QueryParameters a nested ParameterCollection", new Xrmd.Model.Messages.ParameterBag { ["@w"] = "x" }),
            ("QueryParameters an array", new[] { 1, 2 }),
            ("QueryParameters Guid", reference),
            ("QueryParameters DateTime", new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc)),
            ("QueryParameters Entity", new ModelRecord("account", reference) { ["name"] = "x" }),
            ("QueryParameters EntityCollection", new Xrmd.Model.Records.RecordCollection { EntityName = "account", Records = { new ModelRecord("account", reference) } }),
            ("QueryParameters EntityReferenceCollection", new Xrmd.Model.Records.RecordReferenceCollection { new RecordReference { LogicalName = "account", Id = reference } }),
            ("QueryParameters OptionSetValueCollection", new Xrmd.Model.Records.ChoiceValues { new(ChoiceA) }),
            ("QueryParameters AliasedValue", new Xrmd.Model.Records.AliasedColumnValue("account", "name", "x")),
        ];
        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<CoreOperations>();
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        var session = new DataSession(conn, null);
        async Task<string> RunAsync(string name, object? queryParameters)
        {
            var request = new ModelRequest
            {
                Name = CosmosMessage,
                Parameters = { ["QueryText"] = ByText, ["EntityLogicalName"] = Cosmos, ["QueryParameters"] = queryParameters },
            };
            try
            {
                var response = await ElasticCosmosQuery.ExecuteAsync(core, session, kit.Caller, request, default);
                return $"service {name}: OK {response.Name}";
            }
            catch (XrmdFaultException ex)
            {
                return FaultLine("service", name, null, ex).TrimEnd('\n');
            }
        }
        foreach (var (name, value) in refused)
        {
            var line = await RunAsync(name, new Xrmd.Model.Messages.ParameterBag { ["@v"] = value });
            line.Should().Be(golden.Single(l => l.StartsWith($"service {name}: ", StringComparison.Ordinal)), name);
        }
        (await RunAsync("QueryParameters as a Dictionary", new Dictionary<string, object?> { ["@v"] = "text 1" }))
            .Should().Be(golden.Single(l => l.StartsWith("service QueryParameters as a Dictionary: ", StringComparison.Ordinal)));
        (await RunAsync("QueryParameters as a string", "@v=text 1"))
            .Should().Be(golden.Single(l => l.StartsWith("service QueryParameters as a string: ", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Review Focus 5, Decision 2: ExecuteCosmosSqlQuery is no longer bridged (the bridge kept 12 names; 11 since Task 3, then 6 since S.2f2 moved the five audit messages), the SDK boundary pairs its
    /// model response with the plain <see cref="OrganizationResponse"/> named for it, and through the service, the pipeline and the
    /// boundary it reaches the core as a model request whose <c>QueryParameters</c> is a <see cref="Xrmd.Model.Messages.ParameterBag"/>
    /// of model values (ruling F1), answered there: no SDK handler runs (<see cref="CoreHandOff.HandlerRequest"/>) and the pipeline holds
    /// no window (<see cref="CoreHandOff.Held"/>). The caller's own <c>ParameterCollection</c> and the values in it are the same instances
    /// after the call. <c>steps.txt</c> stays byte-identical (its own probe), and <c>parameters.txt</c> too except the two lines edited by
    /// hand under the Task 3 seam note of the golden README.
    /// </summary>
    [Fact]
    public async Task Cosmos_query_left_the_bridge()
    {
        CoreSdkMessages.Bridged.Should().HaveCount(6); // 12 after Task 2; 11 since Task 3 moved the elastic Upsert; 6 since S.2f2 moved the audit messages
        CoreSdkMessages.Bridged.Should().NotContain(CosmosMessage);
        var typed = CoreResponses.Typed(CosmosMessage);
        typed.GetType().Should().Be(typeof(OrganizationResponse));
        typed.ResponseName.Should().Be(CosmosMessage);

        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await EnsureCosmosTableAsync(kit);
        var entered = new List<ModelRequest>();
        var handled = new List<string?>();
        var held = new List<string?>();
        CoreOperations.MessageRequest.Value = entered.Add;
        CoreHandOff.HandlerRequest.Value = r => handled.Add(r.RequestName);
        CoreHandOff.Held.Value = r => held.Add(r.Name);
        try
        {
            foreach (var (path, run) in Paths())
            {
                var reference = new EntityReference("account", Fixed(299));
                var nested = new ParameterCollection { ["@v"] = reference };
                var accepted = new ParameterCollection { ["@v"] = "text 1" };
                entered.Clear();
                var acceptedRequest = Query(ByText, ("QueryParameters", accepted));
                var (response, fault) = await run(kit, acceptedRequest);
                fault.Should().BeNull(path);
                response.Should().BeOfType<OrganizationResponse>(path).Which.ResponseName.Should().Be(CosmosMessage);
                response!.Results["Result"].Should().BeOfType<Entity>(path).Which.LogicalName.Should().Be("expando");
                var bag = entered.Should().ContainSingle(r => r.Name == CosmosMessage, path).Subject.Parameters["QueryParameters"]
                    .Should().BeOfType<Xrmd.Model.Messages.ParameterBag>(path).Subject;
                bag["@v"].Should().Be("text 1", path);
                acceptedRequest["QueryParameters"].Should().BeSameAs(accepted, path);

                entered.Clear();
                var refusedRequest = Query(ByText, ("QueryParameters", nested));
                (_, fault) = await run(kit, refusedRequest);
                fault.Should().BeOfType<XrmdFaultException>(path).Which.Message.Should()
                    .Be("ExecuteCosmosSqlQuery: the parameter '@v' has an unsupported type 'Microsoft.Xrm.Sdk.EntityReference'.", path);
                entered.Should().ContainSingle(r => r.Name == CosmosMessage, path).Subject.Parameters["QueryParameters"]
                    .Should().BeOfType<Xrmd.Model.Messages.ParameterBag>(path).Which["@v"].Should().BeOfType<RecordReference>(path);
                refusedRequest["QueryParameters"].Should().BeSameAs(nested, path);
                nested["@v"].Should().BeSameAs(reference, path);
            }
            handled.Should().BeEmpty("ExecuteCosmosSqlQuery never reaches an SDK handler");
            held.Should().NotContain(CosmosMessage, "the pipeline holds no window for ExecuteCosmosSqlQuery");
        }
        finally
        {
            CoreOperations.MessageRequest.Value = null;
            CoreHandOff.HandlerRequest.Value = null;
            CoreHandOff.Held.Value = null;
        }
    }

    /// <summary>
    /// Decision 2, Global Constraints: the files of the Cosmos query on the model name no SDK type (also not in a fully qualified name, a
    /// string or a <c>cref</c>) and call no SDK view or conversion (as <see cref="ElasticEdgeProbeTests.Key_files_are_sdk_free"/>); the
    /// SDK names of the refusal text come from <c>SdkTypeNames</c> (Xrmd.Security).
    /// </summary>
    [Fact]
    public void Cosmos_files_are_sdk_free()
    {
        foreach (var file in new[] { "src/Xrmd.Core/Elastic/ElasticCosmosQuery.cs", "src/Xrmd.Core/CoreOperations.Elastic.cs" })
        {
            var text = File.ReadAllText(Path.Combine(ElasticEdgeProbeTests.RepositoryRoot(), file));
            ElasticEdgeProbeTests.SdkNamespace.IsMatch(text).Should().BeFalse($"{file} names no SDK namespace");
            foreach (var name in ElasticEdgeProbeTests.NotOnTheModel.Append("EntityOf("))
                text.Should().NotContain(name, $"{file} is on the model");
        }
    }

    /// <summary>An early-bound entity class, for the refusal text below.</summary>
    [Microsoft.Xrm.Sdk.Client.EntityLogicalName("account")]
    private sealed class EarlyAccount : Entity
    {
        public EarlyAccount() : base("account") { }
    }

    /// <summary>
    /// Ruling T2-I1 (early-bound): an early-bound <see cref="Entity"/> subclass in <c>QueryParameters</c> is read in as a plain model
    /// record, so the refusal names <c>Microsoft.Xrm.Sdk.Entity</c>, not the subclass (before S.2e4d2 it named the subclass's own CLR
    /// name); the code, status and wording are unchanged, and the caller's instance is the same after the call. On every SDK path.
    /// </summary>
    [Fact]
    public async Task An_early_bound_entity_is_refused_as_an_entity()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await EnsureCosmosTableAsync(kit);
        foreach (var (path, run) in Paths())
        {
            var early = new EarlyAccount { Id = Fixed(298) };
            var parameters = new ParameterCollection { ["@v"] = early };
            var (_, fault) = await run(kit, Query(ByText, ("QueryParameters", parameters)));
            FaultLine(path, "QueryParameters an early-bound Entity", null, fault).Should().Be(
                $"{path} QueryParameters an early-bound Entity: XrmdFaultException|0x80040203|400|ExecuteCosmosSqlQuery: the parameter '@v' has an unsupported type 'Microsoft.Xrm.Sdk.Entity'.\n");
            parameters["@v"].Should().BeSameAs(early, path);
        }
    }

    /// <summary>A caller's own <see cref="ParameterCollection"/> subclass, for the case below.</summary>
    private sealed class CallerParameters : ParameterCollection;

    /// <summary>
    /// Final review I1: a <see cref="ParameterCollection"/> subclass as <c>QueryParameters</c> is accepted as before S.2e4d2 (the handler
    /// tested <c>is ParameterCollection</c>): it reaches the core as a <see cref="Xrmd.Model.Messages.ParameterBag"/> and answers the same
    /// <c>Result</c> as a plain <see cref="ParameterCollection"/>, and the caller's request holds its own subclass instance after the
    /// call. On every SDK path (service, pipeline, boundary).
    /// </summary>
    [Fact]
    public async Task A_parameter_collection_subclass_is_accepted_as_query_parameters()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await EnsureCosmosTableAsync(kit);
        var entered = new List<ModelRequest>();
        CoreOperations.MessageRequest.Value = entered.Add;
        try
        {
            foreach (var (path, run) in Paths())
            {
                static string Text(OrganizationResponse? response) =>
                    string.Join("|", ((Entity)response!.Results["Result"]).Attributes.Select(a => $"{a.Key}={a.Value}"));

                var plain = new ParameterCollection { ["@v"] = "text 1" };
                var (expected, fault) = await run(kit, Query(ByText, ("QueryParameters", plain)));
                fault.Should().BeNull(path);

                var own = new CallerParameters { ["@v"] = "text 1" };
                var request = Query(ByText, ("QueryParameters", own));
                entered.Clear();
                var (response, ownFault) = await run(kit, request);
                ownFault.Should().BeNull(path);
                Text(response).Should().Be(Text(expected), path);
                entered.Should().ContainSingle(r => r.Name == CosmosMessage, path).Subject.Parameters["QueryParameters"]
                    .Should().BeOfType<Xrmd.Model.Messages.ParameterBag>(path).Which["@v"].Should().Be("text 1", path);
                request["QueryParameters"].Should().BeSameAs(own, path);
                own["@v"].Should().Be("text 1", path);
            }
        }
        finally
        {
            CoreOperations.MessageRequest.Value = null;
        }
    }

    // ---- the bulk fan-out -----------------------------------------------------------------------------------------------------

    /// <summary>The ids of one path's bulk cases (<c>A</c> to <c>E</c>), the shared lookup account and the rows' name prefix.</summary>
    private sealed record BulkIds(Guid A, Guid B, Guid C, Guid D, Guid E, Guid Shared, string Name)
    {
        public IEnumerable<Guid> All => [A, B, C, D, E];
    }

    /// <param name="Arrange">The rows arranged before the case: <c>(table, id, partition)</c>.</param>
    private sealed record BulkCase(string Name, Func<BulkIds, IEnumerable<(string Table, Guid Id, string? Partition)>> Arrange,
        Func<BulkIds, OrganizationRequest>? Request, Func<BulkIds, CoreScenarioKit, WebCall>? Web, bool Cancelled = false);

    private static List<BulkCase> BulkCases()
    {
        const string P = "ed2-bulk-1";
        static IEnumerable<(string, Guid, string?)> None(BulkIds _) => [];
        static EntityCollection Targets(string table, params Entity[] targets) => new(targets.ToList()) { EntityName = table };
        static Entity Row(Guid id, string name, int value, string? partition = P)
        {
            var row = new Entity(Sensor, id) { ["new_name"] = name, ["new_value"] = value };
            if (partition is not null) row[Pid] = partition;
            return row;
        }
        static JsonObject Json(string table, Guid? id, string name, int? value, string? partition = P, params (string Name, JsonNode? Value)[] more)
        {
            var o = new JsonObject { ["@odata.type"] = $"Microsoft.Dynamics.CRM.{table}" };
            if (id is { } given) o[table + "id"] = given.ToString("D");
            o[table == "account" ? "name" : table == Cosmos ? "pb_name" : "new_name"] = name;
            if (value is { } v) o["new_value"] = v;
            if (partition is not null) o[Pid] = partition;
            foreach (var (key, node) in more) o[key] = node;
            return o;
        }
        // A DeleteMultiple target: the primary id and, when given, the partition (the only properties a delete takes).
        static JsonObject Ref(string table, Guid id, string? partition)
        {
            var o = new JsonObject { ["@odata.type"] = $"Microsoft.Dynamics.CRM.{table}", [table + "id"] = id.ToString("D") };
            if (partition is not null) o[Pid] = partition;
            return o;
        }
        static WebCall Post(CoreScenarioKit kit, string table, string message, params JsonObject[] targets) =>
            new(HttpMethod.Post, $"{SetOf(kit, table)}/Microsoft.Dynamics.CRM.{message}", new JsonObject { ["Targets"] = new JsonArray(targets) },
                ("Prefer", "odata.include-annotations=\"*\""));
        static Entity Failing(Guid id, string name) => new(Sensor, id) { ["new_name"] = name, [Pid] = P, [Ttl] = 0 };
        IEnumerable<(string, Guid, string?)> Two(BulkIds i) => [(Sensor, i.A, P), (Sensor, i.B, P)];
        return
        [
            new("CreateMultiple three rows", None,
                i => new CreateMultipleRequest { Targets = Targets(Sensor, Row(i.A, i.Name, 1), Row(i.B, i.Name, 2), Row(i.C, i.Name, 3)) },
                (i, k) => Post(k, Sensor, "CreateMultiple", Json(Sensor, i.A, i.Name, 1), Json(Sensor, i.B, i.Name, 2), Json(Sensor, i.C, i.Name, 3))),
            new("CreateMultiple without ids", None,
                i => new CreateMultipleRequest { Targets = Targets(Sensor, new Entity(Sensor) { ["new_name"] = i.Name + "-noid", [Pid] = P }) },
                (i, k) => Post(k, Sensor, "CreateMultiple", Json(Sensor, null, i.Name + "-noid", null))),
            new("UpdateMultiple two rows", Two,
                i => new UpdateMultipleRequest { Targets = Targets(Sensor, Row(i.A, i.Name, 21), Row(i.B, i.Name, 22)) },
                (i, k) => Post(k, Sensor, "UpdateMultiple", Json(Sensor, i.A, i.Name, 21), Json(Sensor, i.B, i.Name, 22))),
            new("UpsertMultiple a replace and a create", i => [(Sensor, i.A, P)],
                i => new UpsertMultipleRequest { Targets = Targets(Sensor, new Entity(Sensor, i.A) { ["new_name"] = i.Name, [Pid] = P }, Row(i.B, i.Name, 32)) },
                (i, k) => Post(k, Sensor, "UpsertMultiple", Json(Sensor, i.A, i.Name, null), Json(Sensor, i.B, i.Name, 32))),
            new("DeleteMultiple by key", Two,
                i => new DeleteMultipleRequest { Targets = [new EntityReference(Sensor, Keys(SensorId, i.A, P)), new EntityReference(Sensor, Keys(SensorId, i.B, P))] },
                (i, k) => Post(k, Sensor, "DeleteMultiple", Ref(Sensor, i.A, P), Ref(Sensor, i.B, P))),
            new("DeleteMultiple by id with the partitionId parameter", Two,
                i => With(new DeleteMultipleRequest { Targets = [new EntityReference(Sensor, i.A), new EntityReference(Sensor, i.B)] }, (PartitionParameter, P)), null),
            new("a failing target first", None,
                i => new CreateMultipleRequest { Targets = Targets(Sensor, Failing(i.A, i.Name), Row(i.B, i.Name, 2), Row(i.C, i.Name, 3)) },
                (i, k) => Post(k, Sensor, "CreateMultiple", Json(Sensor, i.A, i.Name, null, P, (Ttl, 0)), Json(Sensor, i.B, i.Name, 2), Json(Sensor, i.C, i.Name, 3))),
            new("a failing target in the middle", None,
                i => new CreateMultipleRequest { Targets = Targets(Sensor, Row(i.A, i.Name, 1), Failing(i.B, i.Name), Row(i.C, i.Name, 3)) },
                (i, k) => Post(k, Sensor, "CreateMultiple", Json(Sensor, i.A, i.Name, 1), Json(Sensor, i.B, i.Name, null, P, (Ttl, 0)), Json(Sensor, i.C, i.Name, 3))),
            new("a failing target last", None,
                i => new CreateMultipleRequest { Targets = Targets(Sensor, Row(i.A, i.Name, 1), Row(i.B, i.Name, 2), Failing(i.C, i.Name)) },
                (i, k) => Post(k, Sensor, "CreateMultiple", Json(Sensor, i.A, i.Name, 1), Json(Sensor, i.B, i.Name, 2), Json(Sensor, i.C, i.Name, null, P, (Ttl, 0)))),
            new("two failures with different statuses", i => [(Sensor, i.B, P), (Sensor, i.C, P)],
                i => new UpdateMultipleRequest
                {
                    Targets = Targets(Sensor, Row(i.A, i.Name, 1), new Entity(Sensor, i.B) { [Pid] = P, [Ttl] = 0 }, Row(i.C, i.Name, 3)),
                },
                (i, k) => Post(k, Sensor, "UpdateMultiple", Json(Sensor, i.A, i.Name, 1), Json(Sensor, i.B, i.Name, null, P, (Ttl, 0)), Json(Sensor, i.C, i.Name, 3))),
            new("a validation failure (a name too long)", None,
                i => new CreateMultipleRequest { Targets = Targets(Sensor, Row(i.A, i.Name, 1), Row(i.B, i.Name + new string('x', 101), 2)) },
                (i, k) => Post(k, Sensor, "CreateMultiple", Json(Sensor, i.A, i.Name, 1), Json(Sensor, i.B, i.Name + new string('x', 101), 2))),
            new("a validation failure (JSON)", None,
                i => new CreateMultipleRequest { Targets = Targets(Sensor, Row(i.A, i.Name, 1), new Entity(Sensor, i.B) { ["new_name"] = i.Name, ["new_payload"] = """{"a":""" }) },
                (i, k) => Post(k, Sensor, "CreateMultiple", Json(Sensor, i.A, i.Name, 1), Json(Sensor, i.B, i.Name, null, P, ("new_payload", """{"a":""")))),
            new("UpdateMultiple a repeated id", i => [(Sensor, i.A, P)],
                i => new UpdateMultipleRequest { Targets = Targets(Sensor, Row(i.A, i.Name, 41), Row(i.A, i.Name, 42)) },
                (i, k) => Post(k, Sensor, "UpdateMultiple", Json(Sensor, i.A, i.Name, 41), Json(Sensor, i.A, i.Name, 42))),
            new("UpdateMultiple a repeated id that fails first", None,
                i => new UpdateMultipleRequest { Targets = Targets(Sensor, Row(i.A, i.Name, 41), Row(i.A, i.Name, 42)) }, null),
            new("UpsertMultiple an id twice", None,
                i => new UpsertMultipleRequest { Targets = Targets(Sensor, Row(i.A, i.Name, 1), Row(i.B, i.Name, 2), Row(i.B, i.Name, 3)) },
                (i, k) => Post(k, Sensor, "UpsertMultiple", Json(Sensor, i.A, i.Name, 1), Json(Sensor, i.B, i.Name, 2), Json(Sensor, i.B, i.Name, 3))),
            new("UpdateMultiple by key", Two,
                i => new UpdateMultipleRequest
                {
                    Targets = Targets(Sensor, new Entity(Sensor, Keys(SensorId, i.A, P)) { ["new_value"] = 51 }, new Entity(Sensor, Keys(SensorId, i.B, P)) { ["new_value"] = 52 }),
                }, null),
            new("UpsertMultiple by key", i => [(Sensor, i.A, P)],
                i => new UpsertMultipleRequest
                {
                    Targets = Targets(Sensor, new Entity(Sensor, Keys(SensorId, i.A, P)) { ["new_name"] = i.Name }, new Entity(Sensor, Keys(SensorId, i.B, P)) { ["new_name"] = i.Name }),
                }, null),
            new("UpsertMultiple with partitionId, SuppressDuplicateDetection and SolutionUniqueName", i => [(Sensor, i.A, P)],
                i => With(new UpsertMultipleRequest
                {
                    Targets = Targets(Sensor, new Entity(Sensor, i.A) { ["new_name"] = i.Name }, new Entity(Sensor, i.B) { ["new_name"] = i.Name }),
                }, (PartitionParameter, P), ("SuppressDuplicateDetection", true), ("SolutionUniqueName", "ed2nosuchsolution")), null),
            new("UpdateMultiple with the partitionId parameter", Two,
                i => With(new UpdateMultipleRequest
                {
                    Targets = Targets(Sensor, new Entity(Sensor, i.A) { ["new_value"] = 61 }, new Entity(Sensor, i.B) { ["new_value"] = 62 }),
                }, (PartitionParameter, P)), null),
            new("CreateMultiple cancelled", None,
                i => new CreateMultipleRequest { Targets = Targets(Sensor, Row(i.A, i.Name, 1), Row(i.B, i.Name, 2)) }, null, Cancelled: true),
            new("Targets missing", None, _ => new OrganizationRequest("CreateMultiple"),
                (_, k) => new WebCall(HttpMethod.Post, $"{SetOf(k, Sensor)}/Microsoft.Dynamics.CRM.CreateMultiple", new JsonObject())),
            new("Targets empty", None, _ => new CreateMultipleRequest { Targets = new EntityCollection { EntityName = Sensor } },
                (_, k) => new WebCall(HttpMethod.Post, $"{SetOf(k, Sensor)}/Microsoft.Dynamics.CRM.CreateMultiple", new JsonObject { ["Targets"] = new JsonArray() })),
            new("Targets of another table", None,
                i => new CreateMultipleRequest { Targets = Targets(Sensor, Row(i.A, i.Name, 1), new Entity("account", i.D) { ["name"] = i.Name }) },
                (i, k) => Post(k, Sensor, "CreateMultiple", Json(Sensor, i.A, i.Name, 1), Json("account", i.D, i.Name, null, null))),
            new("Targets of an unknown table", None,
                i => new CreateMultipleRequest { Targets = Targets("new_ed2nosuch", new Entity("new_ed2nosuch", i.A) { ["new_name"] = i.Name }) }, null),
            new("DeleteMultiple on account", i => [("account", i.D, null)],
                i => new DeleteMultipleRequest { Targets = [new EntityReference("account", i.D)] },
                (i, k) => Post(k, "account", "DeleteMultiple", Ref("account", i.D, null))),
            new("CreateMultiple on account", None,
                i => new CreateMultipleRequest { Targets = Targets("account", new Entity("account", i.D) { ["name"] = i.Name }, new Entity("account", i.E) { ["name"] = i.Name }) },
                (i, k) => Post(k, "account", "CreateMultiple", Json("account", i.D, i.Name, null, null), Json("account", i.E, i.Name, null, null))),
            new("CreateMultiple whose rows share one lookup value", None,
                i =>
                {
                    var shared = new EntityReference("account", i.Shared);
                    return new CreateMultipleRequest
                    {
                        Targets = Targets(Sensor, Row(i.A, i.Name, 1).With(AccountLookup, shared), Row(i.B, i.Name, 2).With(AccountLookup, shared),
                            Row(i.C, i.Name, 3).With(AccountLookup, shared)),
                    };
                },
                (i, k) => Post(k, Sensor, "CreateMultiple", Json(Sensor, i.A, i.Name, 1, P, (AccountLookup + "@odata.bind", $"/accounts({i.Shared:D})")),
                    Json(Sensor, i.B, i.Name, 2, P, (AccountLookup + "@odata.bind", $"/accounts({i.Shared:D})")))),
            new("CreateMultiple of new_ed2cosmos whose rows share one choice and one lookup value", None,
                i =>
                {
                    var (choice, account) = (new OptionSetValue(ChoiceA), new EntityReference("account", i.Shared));
                    return new CreateMultipleRequest
                    {
                        Targets = Targets(Cosmos,
                            new Entity(Cosmos, i.A) { ["pb_name"] = i.Name, [Pid] = P, ["new_choice"] = choice, [AccountLookup] = account },
                            new Entity(Cosmos, i.B) { ["pb_name"] = i.Name, [Pid] = P, ["new_choice"] = choice, [AccountLookup] = account }),
                    };
                }, null),
            new("UpsertMultiple of new_ed2cosmos whose rows share one choice and one lookup value", i => [(Cosmos, i.A, P)],
                i =>
                {
                    var (choice, account) = (new OptionSetValue(ChoiceB), new EntityReference("account", i.Shared));
                    return new UpsertMultipleRequest
                    {
                        Targets = Targets(Cosmos,
                            new Entity(Cosmos, i.A) { ["pb_name"] = i.Name, [Pid] = P, ["new_choice"] = choice, [AccountLookup] = account },
                            new Entity(Cosmos, i.B) { ["pb_name"] = i.Name, [Pid] = P, ["new_choice"] = choice, [AccountLookup] = account }),
                    };
                }, null),
            new("createmultiple in lower case", None,
                i => new OrganizationRequest("createmultiple") { ["Targets"] = Targets(Sensor, Row(i.A, i.Name, 1)) }, null),
        ];
    }

    /// <summary>
    /// The caller's <c>Targets</c> after the call: each entity (<see cref="EntityText"/>) or reference, and for each lookup or choice value
    /// the rows share, whether they still share one instance.
    /// </summary>
    private static string TargetsText(OrganizationRequest request)
    {
        if (!request.Parameters.TryGetValue("Targets", out var targets)) return "  caller Targets: absent\n";
        var text = new StringBuilder();
        switch (targets)
        {
            case EntityCollection collection:
                for (var i = 0; i < collection.Entities.Count; i++) text.Append(EntityText($"caller Targets[{i}]", collection.Entities[i]));
                foreach (var name in collection.Entities.SelectMany(e => e.Attributes).Where(a => a.Value is EntityReference or OptionSetValue)
                             .Select(a => a.Key).Distinct().Order(StringComparer.Ordinal))
                {
                    var values = collection.Entities.Select(e => e.Attributes.TryGetValue(name, out var v) ? v : null).Where(v => v is not null).ToList();
                    text.Append("  caller Targets ").Append(name).Append(": ").Append(string.Join(", ", values.Select(Short))).Append(", one instance=")
                        .Append(values.Distinct(ReferenceEqualityComparer.Instance).Count() == 1 ? "true" : "false").Append('\n');
                }
                break;
            case EntityReferenceCollection references:
                for (var i = 0; i < references.Count; i++)
                    text.Append("  caller Targets[").Append(i).Append("]: ").Append(references[i].LogicalName).Append(" Id=").Append(references[i].Id.ToString("D"))
                        .Append(", KeyAttributes=[").Append(string.Join(", ", references[i].KeyAttributes.OrderBy(k => k.Key, StringComparer.Ordinal)
                            .Select(k => k.Key + "=" + Short(k.Value)))).Append("]\n");
                break;
            default:
                text.Append("  caller Targets: ").Append(targets?.GetType().Name ?? "null").Append('\n');
                break;
        }
        return text.ToString();
    }

    /// <summary>The <c>$batch</c> body of one change set holding <paramref name="call"/>.</summary>
    private static string ChangeSetBatch(WebCall call) =>
        "--batch_ed2\r\nContent-Type: multipart/mixed; boundary=changeset_ed2\r\n\r\n--changeset_ed2\r\n" +
        "Content-Type: application/http\r\nContent-Transfer-Encoding: binary\r\nContent-ID: 1\r\n\r\n" +
        $"{call.Method.Method} {Api}{call.Uri} HTTP/1.1\r\nContent-Type: application/json; type=entry\r\n\r\n{call.Body!.ToJsonString()}\r\n" +
        "--changeset_ed2--\r\n--batch_ed2--\r\n";

    /// <summary>
    /// Review Focus 1 and 3 (<c>bulk.txt</c>): CreateMultiple, UpdateMultiple, UpsertMultiple and DeleteMultiple on <c>new_ed1sensor</c>
    /// (with and without ids, by key, by the <c>partitionId</c> parameter), a failing target first, in the middle and last, two failures
    /// with different statuses, validation failures, a repeated UpdateMultiple id, an UpsertMultiple naming one id twice, the optional
    /// parameters of the bulk request, a cancelled call, missing, empty, mixed and unknown targets, DeleteMultiple and CreateMultiple on
    /// <c>account</c>, rows that share one lookup or choice instance, a lower-case name, and an elastic CreateMultiple in a Web API change
    /// set; through the service, the pipeline, the boundary and the Web API. Per case the response (<c>Ids</c>, each <c>Results</c> entry,
    /// the session token) or the fault with its error details, the caller's <c>Targets</c> after the call and the stored rows.
    /// </summary>
    [Fact]
    public async Task Bulk_fan_out_is_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await EnsureCosmosTableAsync(kit);
        // Per path p: 300 + 10p + k (k 0-4) the ids A to E; 390 the shared lookup account; 395-396 the change set's rows.
        var shared = Fixed(390);
        var mine = Hundred(3);
        await ForgetAsync(kit, mine, "ed2-b-");
        var file = new StringBuilder();
        var handlers = new StringBuilder();
        try
        {
            kit.Name(shared, "shared account");
            await kit.Admin.CreateAsync(new Entity("account", shared) { ["name"] = "ed2-bulk shared" });
            var cases = BulkCases();
            var paths = Paths();
            for (var p = 0; p < 4; p++)
            {
                var path = p < 3 ? paths[p].Name : "webapi";
                Guid Id(int k) => Fixed(300 + 10 * p + k);
                var ids = new BulkIds(Id(0), Id(1), Id(2), Id(3), Id(4), shared, $"ed2-b-{p}");
                foreach (var (label, k) in new[] { ("A", 0), ("B", 1), ("C", 2), ("D", 3), ("E", 4) }) kit.Name(Id(k), $"{label} {path}");
                file.Append("=== ").Append(path).Append(" ===\n");
                foreach (var c in cases)
                {
                    if (p == 3 ? c.Web is null : c.Request is null) continue;
                    if (c.Cancelled && p != 0) continue;
                    await ForgetAsync(kit, ids.All, ids.Name);
                    foreach (var (table, id, partition) in c.Arrange(ids))
                    {
                        var row = table switch
                        {
                            "account" => new Entity("account", id) { ["name"] = ids.Name + "-arranged" },
                            Cosmos => new Entity(Cosmos, id) { ["pb_name"] = ids.Name + "-arranged", ["new_choice"] = new OptionSetValue(ChoiceA), [Ttl] = 3600 },
                            _ => new Entity(Sensor, id) { ["new_name"] = ids.Name + "-arranged", ["new_value"] = 1, [Ttl] = 3600 },
                        };
                        if (partition is not null) row[Pid] = partition;
                        await kit.Admin.CreateAsync(row);
                    }
                    if (p < 3)
                    {
                        var request = c.Request!(ids);
                        using var cancelled = new CancellationTokenSource();
                        if (c.Cancelled) await cancelled.CancelAsync();
                        var ((response, fault), _) = await SeamAsync(handlers, $"{path} {c.Name}",
                            () => c.Cancelled ? ViaServiceAsync(kit, request, null, cancelled.Token) : paths[p].Run(kit, request));
                        file.Append(FaultLine(path, c.Name, response, fault)).Append(ResultsText(response, versions: await VersionsAsync(kit, ids.All, ids.Name)))
                            .Append(TargetsText(request));
                    }
                    else file.Append(await WebAsync(kit, c.Name, c.Web!(ids, kit), () => VersionsAsync(kit, ids.All, ids.Name)));
                    file.Append(await SensorRowsAsync(kit, ids.All, ids.Name)).Append(await CosmosRowsAsync(kit, ids.All, ids.Name))
                        .Append(await AccountRowsAsync(kit, ids.All));
                }
            }

            // An elastic CreateMultiple in a Web API change set.
            file.Append("=== webapi change set ===\n");
            var (first, second) = (Fixed(395), Fixed(396));
            kit.Name(first, "change set row 1");
            kit.Name(second, "change set row 2");
            await ForgetAsync(kit, [first, second], "ed2-b-cs");
            var type = $"Microsoft.Dynamics.CRM.{Sensor}";
            var batch = ChangeSetBatch(new WebCall(HttpMethod.Post, $"{SetOf(kit, Sensor)}/Microsoft.Dynamics.CRM.CreateMultiple", new JsonObject
            {
                ["Targets"] = new JsonArray(
                    new JsonObject { ["@odata.type"] = type, [SensorId] = first.ToString("D"), ["new_name"] = "ed2-b-cs", [Pid] = "ed2-bulk-1" },
                    new JsonObject { ["@odata.type"] = type, [SensorId] = second.ToString("D"), ["new_name"] = "ed2-b-cs", [Pid] = "ed2-bulk-1" }),
            }));
            using (var client = kit.CreateClient())
            using (var message = new HttpRequestMessage(HttpMethod.Post, Api + "$batch"))
            {
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, client.BaseAddress!.ToString()));
                message.Content = new StringContent(batch, Encoding.UTF8);
                message.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/mixed; boundary=\"batch_ed2\"");
                using var answer = await client.SendAsync(message);
                var body = await answer.Content.ReadAsStringAsync();
                file.Append("webapi CreateMultiple in a change set: ").Append(((int)answer.StatusCode).ToString(CultureInfo.InvariantCulture)).Append('\n');
                foreach (var line in body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Where(l => l.Length > 0 && !l.StartsWith("--", StringComparison.Ordinal)))
                {
                    var shown = line.StartsWith("x-ms-session-token:", StringComparison.OrdinalIgnoreCase)
                        ? "x-ms-session-token: " + TokenText(line["x-ms-session-token:".Length..].Trim())
                        : line.StartsWith("Content-Type: multipart/mixed", StringComparison.OrdinalIgnoreCase) ? "Content-Type: multipart/mixed; boundary={boundary}"
                        : line.StartsWith('{') && TryParse(line) is { } json ? Sorted(json)!.ToJsonString(Relaxed)
                        : line;
                    file.Append("  ").Append(shown).Append('\n');
                }
            }
            file.Append(await SensorRowsAsync(kit, [first, second], "ed2-b-cs"));
            CoreDump.AssertGolden("bulk.txt", kit.Normalize(file.ToString()), Golden);
        }
        finally
        {
            CoreOperations.MessageRequest.Value = null;
            CoreHandOff.HandlerRequest.Value = null;
            WriteHandlers(nameof(Bulk_fan_out_is_todays), handlers);
            await ForgetAsync(kit, mine, "ed2-b-");
        }
    }

    /// <summary>
    /// Review Focus 3, Decision 4: the elastic bulk fan-out runs on the model. <see cref="ElasticBulkMessages.ExecuteAsync"/> reads a model
    /// bulk request and runs each target through the given single-record entry, in order, as the model single-record request (named
    /// Create, Update, Upsert or Delete) holding the target's own <see cref="ModelRecord"/> instance and only the <c>partitionId</c>
    /// parameters of the bulk request; it answers the singles' responses in target order (null for a target that did not run). A
    /// failed target does not stop the others, and the request then fails with the first failure's code, status and text and the error
    /// details of every failed target (<c>bulk.txt</c>'s texts and shapes); a repeated UpdateMultiple id is skipped (not in the details);
    /// an UpsertMultiple naming one id twice, an unknown table and a DeleteMultiple or CreateMultiple on <c>account</c> are refused before
    /// any target runs; a cancelled token stops before the next target.
    /// </summary>
    [Fact]
    public async Task Bulk_fan_out_is_on_the_model()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        var golden = GoldenLines("bulk.txt");
        var (a, b, c) = (Fixed(600), Fixed(601), Fixed(602));
        kit.Name(a, "A service");
        kit.Name(b, "B service");
        kit.Name(c, "C service");
        const string P = "ed2-bulk-1";
        var store = kit.Store;
        static ModelRecord Row(Guid id, int value) =>
            new(Sensor, id) { ["new_name"] = "ed2-b-m", ["new_value"] = value, [Pid] = P };
        static ModelRequest Bulk(string name, params ModelRecord[] rows) =>
            new() { Name = name, Parameters = { ["Targets"] = new Xrmd.Model.Records.RecordCollection { Records = [.. rows], EntityName = Sensor } } };
        string Line(string name, Exception fault) => kit.Normalize(FaultLine("service", name, null, fault));
        string GoldenCase(string name)
        {
            var at = Array.FindIndex(golden, l => l.StartsWith($"service {name}: ", StringComparison.Ordinal));
            at.Should().BeGreaterThanOrEqualTo(0, name);
            var lines = new List<string> { golden[at] };
            lines.AddRange(golden.Skip(at + 1).TakeWhile(l => l.StartsWith("  error detail ", StringComparison.Ordinal)));
            return string.Concat(lines.Select(l => l + "\n"));
        }

        // A CreateMultiple with partitionId, SuppressDuplicateDetection and SolutionUniqueName: three Creates in order, each on the
        // target's own instance, carrying partitionId only.
        var rows = new[] { Row(a, 1), Row(b, 2), Row(c, 3) };
        var create = Bulk("CreateMultiple", rows);
        create[PartitionParameter] = P;
        create["SuppressDuplicateDetection"] = true;
        create["SolutionUniqueName"] = "ed2solution";
        var calls = new List<(ModelRequest Single, int Index)>();
        var answers = await ElasticBulkMessages.ExecuteAsync(create, (single, i) =>
        {
            calls.Add((single, i));
            return Task.FromResult(new Xrmd.Model.Messages.Response { Name = single.Name });
        }, store, default);
        calls.Select(x => x.Index).Should().Equal(0, 1, 2);
        for (var i = 0; i < 3; i++)
        {
            calls[i].Single.Name.Should().Be("Create");
            calls[i].Single.Parameters.Keys.Should().Equal("Target", PartitionParameter);
            calls[i].Single["Target"].Should().BeSameAs(rows[i]);
            calls[i].Single[PartitionParameter].Should().Be(P);
        }
        answers.Should().HaveCount(3).And.OnlyContain(r => r != null && r.Name == "Create");

        // A 404 at 1 and a validation failure at 2: all three run; the 404 is thrown with the details of both (as "two failures with
        // different statuses", whose own shape is checked against bulk.txt below).
        calls.Clear();
        var failed = await FluentActions.Awaiting(() => ElasticBulkMessages.ExecuteAsync(Bulk("CreateMultiple", Row(a, 1), Row(b, 2), Row(c, 3)), (single, i) =>
        {
            calls.Add((single, i));
            return i switch
            {
                1 => throw XrmdFaultException.ObjectDoesNotExist(Sensor, b),
                2 => throw new XrmdValidationException("invalid"),
                _ => Task.FromResult(new Xrmd.Model.Messages.Response { Name = single.Name }),
            };
        }, store, default)).Should().ThrowAsync<XrmdFaultException>();
        calls.Select(x => x.Index).Should().Equal(0, 1, 2);
        var expected = XrmdFaultException.ObjectDoesNotExist(Sensor, b);
        failed.Which.ErrorCode.Should().Be(expected.ErrorCode);
        failed.Which.HttpStatus.Should().Be(404);
        failed.Which.Message.Should().Be(expected.Message);
        failed.Which.ErrorDetails.Should().ContainSingle().Which.Key.Should().Be(BulkDetails);
        JsonNode.Parse((string)failed.Which.ErrorDetails[BulkDetails]!)!.ToJsonString().Should().Be(
            $$"""[{"RequestIndex":1,"Id":"{{b:D}}","StatusCode":404},{"RequestIndex":2,"Id":"{{c:D}}","StatusCode":400}]""");

        // bulk.txt's shape: a 404 first, then a 400.
        var two = await FluentActions.Awaiting(() => ElasticBulkMessages.ExecuteAsync(Bulk("UpdateMultiple", Row(a, 1), Row(b, 2), Row(c, 3)), (single, i) => i switch
        {
            0 => throw XrmdFaultException.ObjectDoesNotExist(Sensor, a),
            1 => throw new XrmdValidationException("invalid"),
            _ => Task.FromResult(new Xrmd.Model.Messages.Response { Name = single.Name }),
        }, store, default)).Should().ThrowAsync<XrmdFaultException>();
        Line("two failures with different statuses", two.Which).Should().Be(GoldenCase("two failures with different statuses"));

        // UpdateMultiple naming one id twice: the second is skipped (a null entry, not in the error details).
        calls.Clear();
        var updated = await ElasticBulkMessages.ExecuteAsync(Bulk("UpdateMultiple", Row(a, 41), Row(a, 42), Row(b, 43)), (single, i) =>
        {
            calls.Add((single, i));
            return Task.FromResult(new Xrmd.Model.Messages.Response { Name = single.Name });
        }, store, default);
        calls.Select(x => x.Index).Should().Equal(0, 2);
        calls.Should().OnlyContain(x => x.Single.Name == "Update");
        updated[1].Should().BeNull();
        updated[0].Should().NotBeNull();
        updated[2].Should().NotBeNull();
        var repeated = await FluentActions.Awaiting(() => ElasticBulkMessages.ExecuteAsync(Bulk("UpdateMultiple", Row(a, 41), Row(a, 42)),
            (_, _) => throw XrmdFaultException.ObjectDoesNotExist(Sensor, a), store, default)).Should().ThrowAsync<XrmdFaultException>();
        Line("UpdateMultiple a repeated id that fails first", repeated.Which).Should().Be(GoldenCase("UpdateMultiple a repeated id that fails first"));

        // Refused before any target runs.
        calls.Clear();
        Task<Xrmd.Model.Messages.Response> Recorded(ModelRequest single, int i)
        {
            calls.Add((single, i));
            return Task.FromResult(new Xrmd.Model.Messages.Response { Name = single.Name });
        }
        var twice = await FluentActions.Awaiting(() => ElasticBulkMessages.ExecuteAsync(Bulk("UpsertMultiple", Row(a, 1), Row(b, 2), Row(b, 3)), Recorded, store, default))
            .Should().ThrowAsync<XrmdFaultException>();
        Line("UpsertMultiple an id twice", twice.Which).Should().Be(GoldenCase("UpsertMultiple an id twice"));
        var unknown = new ModelRequest
        {
            Name = "CreateMultiple",
            Parameters = { ["Targets"] = new Xrmd.Model.Records.RecordCollection { Records = [new ModelRecord("new_ed2nosuch", a) { ["new_name"] = "x" }], EntityName = "new_ed2nosuch" } },
        };
        var unknownFault = await FluentActions.Awaiting(() => ElasticBulkMessages.ExecuteAsync(unknown, Recorded, store, default)).Should().ThrowAsync<XrmdFaultException>();
        Line("Targets of an unknown table", unknownFault.Which).Should().Be(GoldenCase("Targets of an unknown table"));
        var delete = new ModelRequest { Name = "DeleteMultiple", Parameters = { ["Targets"] = new Xrmd.Model.Records.RecordReferenceCollection { new() { LogicalName = "account", Id = a } } } };
        var deleteFault = await FluentActions.Awaiting(() => ElasticBulkMessages.ExecuteAsync(delete, Recorded, store, default)).Should().ThrowAsync<XrmdFaultException>();
        Line("DeleteMultiple on account", deleteFault.Which).Should().Be(GoldenCase("DeleteMultiple on account"));
        var accounts = new ModelRequest
        {
            Name = "CreateMultiple",
            Parameters = { ["Targets"] = new Xrmd.Model.Records.RecordCollection { Records = [new ModelRecord("account", a) { ["name"] = "x" }], EntityName = "account" } },
        };
        // The pipeline answers it on a standard table (the organization service routes it there before this class).
        (await FluentActions.Awaiting(() => ElasticBulkMessages.ExecuteAsync(accounts, Recorded, store, default)).Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Be("CreateMultiple on the standard table 'account' runs through the pipeline.");
        calls.Should().BeEmpty("a refused request runs no target");

        // Cancellation is checked between targets.
        using var cancel = new CancellationTokenSource();
        await FluentActions.Awaiting(() => ElasticBulkMessages.ExecuteAsync(Bulk("CreateMultiple", Row(a, 1), Row(b, 2)), (single, i) =>
        {
            calls.Add((single, i));
            cancel.Cancel();
            return Task.FromResult(new Xrmd.Model.Messages.Response { Name = single.Name });
        }, store, cancel.Token)).Should().ThrowAsync<OperationCanceledException>();
        calls.Select(x => x.Index).Should().Equal(0);
    }

    /// <summary>
    /// Decision 4, Global Constraints: the files of the bulk fan-out on the model (<c>ElasticBulkMessages.cs</c>, <c>ElasticRecords.cs</c>
    /// and <c>BulkTargets.cs</c>) name no SDK type (also not in a fully qualified name, a string or a <c>cref</c>) and call no SDK view or
    /// conversion, as <see cref="Cosmos_files_are_sdk_free"/>.
    /// </summary>
    [Fact]
    public void Bulk_file_is_sdk_free()
    {
        foreach (var file in new[]
                 {
                     "src/Xrmd.Core/Elastic/ElasticBulkMessages.cs", "src/Xrmd.Core/Elastic/ElasticRecords.cs", "src/Xrmd.Pipeline/Bulk/BulkTargets.cs",
                 })
        {
            var text = File.ReadAllText(Path.Combine(ElasticEdgeProbeTests.RepositoryRoot(), file));
            ElasticEdgeProbeTests.SdkNamespace.IsMatch(text).Should().BeFalse($"{file} names no SDK namespace");
            foreach (var name in ElasticEdgeProbeTests.NotOnTheModel.Append("EntityOf("))
                text.Should().NotContain(name, $"{file} is on the model");
        }
    }

    // ---- what reaches the core ----------------------------------------------------------------------------------------------

    /// <summary>
    /// What the <c>CoreOperations.MessageRequest</c> seam saw: per model request its name and each parameter (by name) with its CLR type;
    /// a record with its id, key attributes (with their CLR types) and each attribute in order with its CLR type; a parameter bag with
    /// each value's CLR type (nested bags and records spelled out); <c>not reached</c> when the call was refused before the core.
    /// Every type is written by its SDK name (<see cref="SdkName"/>), and a model value and its SDK twin are spelled out the same way,
    /// so the text is the same whichever form the core gets (ruling I1).
    /// </summary>
    private static string SeamText(Seen seen)
    {
        if (seen.Requests.Count == 0) return "  seam: not reached\n";
        var text = new StringBuilder();
        foreach (var request in seen.Requests)
        {
            text.Append("  seam: ").Append(request.Name).Append('\n');
            foreach (var (key, value) in request.Parameters.OrderBy(p => p.Key, StringComparer.Ordinal))
                Describe(text, 2, key, value);
        }
        return text.ToString();

        static string Keys(IEnumerable<KeyValuePair<string, object?>> keys) => string.Join(", ", keys.Select(k => k.Key + ": " + SdkName(k.Value)));

        // A value held in a parameter bag (QueryParameters) is written by its SDK name only, as today's SDK values there are; a bag in it,
        // and the items of a list, are spelled out.
        static void Describe(StringBuilder text, int depth, string label, object? value, bool inBag = false)
        {
            text.Append(' ', depth * 2).Append(label).Append(": ");
            switch (value)
            {
                case null:
                    text.Append("null\n");
                    return;
                case string s:
                    text.Append("System.String=").Append(CoreDump.Quote(s.Length > 80 ? s[..80] + "…" : s)).Append('\n');
                    return;
                case ModelRecord or Microsoft.Xrm.Sdk.Entity or RecordReference or EntityReference or Xrmd.Model.Records.RecordCollection or EntityCollection when inBag:
                    text.Append(SdkName(value)).Append('\n');
                    return;
                case ModelRecord r:
                    text.Append(SdkName(r)).Append(' ').Append(r.LogicalName).Append(" Id=").Append(r.Id.ToString("D")).Append(" KeyAttributes=[")
                        .Append(Keys(r.KeyAttributes)).Append("]\n");
                    foreach (var (name, attribute) in r.Attributes) Describe(text, depth + 1, name, attribute);
                    return;
                case Entity e:
                    text.Append(SdkName(e)).Append(' ').Append(e.LogicalName).Append(" Id=").Append(e.Id.ToString("D")).Append(" KeyAttributes=[")
                        .Append(Keys(e.KeyAttributes!)).Append("]\n");
                    foreach (var (name, attribute) in e.Attributes) Describe(text, depth + 1, name, attribute);
                    return;
                case RecordReference r:
                    text.Append(SdkName(r)).Append(' ').Append(r.LogicalName).Append(" Id=").Append(r.Id.ToString("D")).Append(" KeyAttributes=[")
                        .Append(Keys(r.KeyAttributes)).Append("]\n");
                    return;
                case EntityReference r:
                    text.Append(SdkName(r)).Append(' ').Append(r.LogicalName).Append(" Id=").Append(r.Id.ToString("D")).Append(" KeyAttributes=[")
                        .Append(Keys(r.KeyAttributes!)).Append("]\n");
                    return;
                case Xrmd.Model.Records.RecordCollection c:
                    text.Append(SdkName(c)).Append(" EntityName=").Append(c.EntityName).Append('\n');
                    for (var i = 0; i < c.Records.Count; i++) Describe(text, depth + 1, $"[{i}]", c.Records[i]);
                    return;
                case EntityCollection c:
                    text.Append(SdkName(c)).Append(" EntityName=").Append(c.EntityName).Append('\n');
                    for (var i = 0; i < c.Entities.Count; i++) Describe(text, depth + 1, $"[{i}]", c.Entities[i]);
                    return;
                case IEnumerable<KeyValuePair<string, object?>> bag:
                    text.Append(SdkName(value)).Append('\n');
                    foreach (var (name, item) in bag) Describe(text, depth + 1, name, item, inBag: true);
                    return;
                case System.Collections.IEnumerable items when value is not byte[]:
                    text.Append(SdkName(value)).Append('\n');
                    var n = 0;
                    foreach (var item in items) Describe(text, depth + 1, $"[{n++}]", item, inBag);
                    return;
                default:
                    text.Append(SdkName(value)).Append('\n');
                    return;
            }
        }
    }

    /// <summary>
    /// A value's CLR type by its SDK name: a model twin is written as the SDK type it stands for (<c>ParameterBag</c> as
    /// <c>Microsoft.Xrm.Sdk.ParameterCollection</c>, <c>Record</c> as <c>Entity</c>, …), anything else by its own name (<see cref="TypeName(object?)"/>).
    /// </summary>
    private static string SdkName(object? value) => value switch
    {
        Xrmd.Model.Messages.ParameterBag => typeof(ParameterCollection).FullName!,
        ModelRecord => typeof(Entity).FullName!,
        RecordReference => typeof(EntityReference).FullName!,
        Xrmd.Model.Records.RecordCollection => typeof(EntityCollection).FullName!,
        Xrmd.Model.Records.RecordReferenceCollection => typeof(EntityReferenceCollection).FullName!,
        Xrmd.Model.Records.ChoiceValue => typeof(OptionSetValue).FullName!,
        Xrmd.Model.Records.ChoiceValues => typeof(OptionSetValueCollection).FullName!,
        Xrmd.Model.Records.MoneyValue => typeof(Money).FullName!,
        Xrmd.Model.Records.AliasedColumnValue => typeof(AliasedValue).FullName!,
        _ => TypeName(value),
    };

    /// <summary>A <c>new_ed2cosmos</c> Target holding a value of every column type, by id in a partition (or by key with <paramref name="byKey"/>).</summary>
    private static Entity EveryType(Guid id, Guid account, bool byKey)
    {
        var target = byKey ? new Entity(Cosmos, Keys(CosmosId, id, "ed2-parameters-1")) : new Entity(Cosmos, id) { [Pid] = "ed2-parameters-1" };
        target["pb_name"] = "ed2-p";
        target["new_text"] = "text";
        target["new_memo"] = "memo";
        target["new_whole"] = 1;
        target["new_big"] = 2L;
        target["new_decimal"] = 3.5m;
        target["new_float"] = 4.5;
        target["new_flag"] = true;
        target["new_local"] = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        target["new_dateonly"] = new DateTime(2001, 2, 3);
        target["new_tzi"] = new DateTime(2001, 2, 3, 4, 5, 6);
        target["new_choice"] = new OptionSetValue(ChoiceA);
        target[AccountLookup] = new EntityReference("account", account);
        target["new_payload"] = """{"a":1}""";
        target["new_secret"] = """{"b":2}""";
        target[Ttl] = 3600;
        return target;
    }

    /// <summary>
    /// Review Focus 2 and 5 (<c>parameters.txt</c>): through the service, the pipeline and the boundary, an Upsert of <c>new_ed2cosmos</c>
    /// whose Target holds every column type (by id and by key, creating and replacing), Upserts of <c>new_ed1sensor</c> by key in each form
    /// and by the parameter, ExecuteCosmosSqlQuery with each <c>QueryParameters</c> value type of <c>cosmos.txt</c> and its other
    /// parameters, and the singles of an UpsertMultiple and a CreateMultiple with the optional parameters of the bulk request. Per call the
    /// outcome, what the <c>MessageRequest</c> seam saw (each request's name and each parameter's CLR type) and <c>RequestText</c> of the
    /// caller's request after the call.
    /// </summary>
    [Fact]
    public async Task Elastic_message_parameters_reach_the_core_as_today()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await EnsureCosmosTableAsync(kit);
        kit.Name(Fixed(499), "parameter reference");
        // Per path p: 400 + 10p + k (k 0-3) the rows; 490 the account a lookup names.
        var account = Fixed(490);
        var mine = Hundred(4);
        await ForgetAsync(kit, mine, "ed2-p");
        var file = new StringBuilder();
        var handlers = new StringBuilder();
        try
        {
            kit.Name(account, "account");
            await kit.Admin.CreateAsync(new Entity("account", account) { ["name"] = "ed2-parameters account" });
            const string P = "ed2-parameters-1";
            var cosmosCases = CosmosCases(Fixed(499)).Where(c => c.Name.StartsWith("QueryParameters", StringComparison.Ordinal) || c.Name.StartsWith("PageSize", StringComparison.Ordinal)
                || c.Name.StartsWith("PartitionId", StringComparison.Ordinal) || c.Name.StartsWith("PagingCookie", StringComparison.Ordinal)
                || c.Name.StartsWith("QueryText an", StringComparison.Ordinal) || c.Name.StartsWith("UnMaskedData", StringComparison.Ordinal)
                || c.Name.Contains("lower case", StringComparison.Ordinal)).ToList();
            var paths = Paths();
            for (var p = 0; p < 3; p++)
            {
                var (path, run) = paths[p];
                Guid Id(int k) => Fixed(400 + 10 * p + k);
                for (var k = 0; k < 4; k++) kit.Name(Id(k), $"row {k} {path}");
                file.Append("=== ").Append(path).Append(" ===\n");
                var calls = new List<(string Name, Func<IEnumerable<(string Table, Guid Id)>> Arrange, Func<OrganizationRequest> Request)>
                {
                    ("Upsert of new_ed2cosmos with every column type, creating by id", () => [], () => new UpsertRequest { Target = EveryType(Id(0), account, byKey: false) }),
                    ("Upsert of new_ed2cosmos with every column type, replacing by key", () => [(Cosmos, Id(0))],
                        () => new UpsertRequest { Target = EveryType(Id(0), account, byKey: true) }),
                    ("Upsert of new_ed1sensor by key (pk and partitionid)", () => [],
                        () => new UpsertRequest { Target = new Entity(Sensor, Keys(SensorId, Id(1), P)) { ["new_name"] = "ed2-p" } }),
                    ("Upsert of new_ed1sensor by key (pk alone)", () => [],
                        () => new UpsertRequest { Target = new Entity(Sensor, Keys(SensorId, Id(1), null)) { ["new_name"] = "ed2-p" } }),
                    ("Upsert of new_ed1sensor by key (pk as a Guid string)", () => [],
                        () => new UpsertRequest { Target = new Entity(Sensor, GuidText(SensorId, Id(1), P)) { ["new_name"] = "ed2-p" } }),
                    ("Upsert of new_ed1sensor by id with the partitionId parameter", () => [(Sensor, Id(1))],
                        () => With(new UpsertRequest { Target = new Entity(Sensor, Id(1)) { ["new_name"] = "ed2-p" } }, (PartitionParameter, P))),
                    ("Upsert of new_ed1sensor with a lookup value by key", () => [],
                        () => new UpsertRequest
                        {
                            Target = new Entity(Sensor, Keys(SensorId, Id(1), P))
                            {
                                ["new_name"] = "ed2-p", [AccountLookup] = new EntityReference("account", new KeyAttributeCollection { { "accountnumber", "ed2" } }),
                            },
                        }),
                    ("lower-case upsert", () => [], () => new OrganizationRequest("upsert") { ["Target"] = new Entity(Sensor, Keys(SensorId, Id(1), P)) { ["new_name"] = "ed2-p" } }),
                    ("UpsertMultiple with partitionId, SuppressDuplicateDetection and SolutionUniqueName", () => [(Sensor, Id(2))],
                        () => With(new UpsertMultipleRequest
                        {
                            Targets = new EntityCollection([new Entity(Sensor, Id(2)) { ["new_name"] = "ed2-p" }, new Entity(Sensor, Id(3)) { ["new_name"] = "ed2-p" }])
                                { EntityName = Sensor },
                        }, (PartitionParameter, P), ("SuppressDuplicateDetection", true), ("SolutionUniqueName", "ed2nosuchsolution"))),
                    ("CreateMultiple of new_ed2cosmos with every column type", () => [],
                        () => With(new CreateMultipleRequest { Targets = new EntityCollection([EveryType(Id(2), account, byKey: false)]) { EntityName = Cosmos } },
                            ("SuppressDuplicateDetection", false))),
                };
                foreach (var c in cosmosCases) calls.Add((c.Name, () => [], c.Request));
                foreach (var (name, arrange, build) in calls)
                {
                    await ForgetAsync(kit, Enumerable.Range(0, 4).Select(Id), "ed2-p");
                    foreach (var (table, id) in arrange())
                        await kit.Admin.CreateAsync(table == Cosmos
                            ? new Entity(Cosmos, id) { ["pb_name"] = "ed2-p-arranged", [Pid] = P }
                            : new Entity(Sensor, id) { ["new_name"] = "ed2-p-arranged", [Pid] = P });
                    var request = build();
                    var ((response, fault), seen) = await SeamAsync(handlers, $"{path} {name}", () => run(kit, request));
                    file.Append(FaultLine(path, name, response, fault)).Append(SeamText(seen))
                        .Append(Indent(CoreDump.RequestText(request, fixedDates: true)));
                }
            }
            CoreDump.AssertGolden("parameters.txt", kit.Normalize(file.ToString()), Golden);
        }
        finally
        {
            CoreOperations.MessageRequest.Value = null;
            CoreHandOff.HandlerRequest.Value = null;
            WriteHandlers(nameof(Elastic_message_parameters_reach_the_core_as_today), handlers);
            await ForgetAsync(kit, mine, "ed2-p");
        }
    }

    // ---- the steps ------------------------------------------------------------------------------------------------------------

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

    /// <summary>The session tokens a dump holds (<c>x-ms-session-token: String:"0:5176"</c>) written <c>0:{version}</c>.</summary>
    private static string DumpedSessionTokens(string text) =>
        Regex.Replace(text, "(x-ms-session-token: String:)\"0:[0-9]+\"", "$1\"0:{version}\"");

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
    /// Review Focus 1 and 5 (<c>steps.txt</c>): the catalog rows of Upsert on <c>new_ed1sensor</c> and <c>new_ed2cosmos</c>, of Create on
    /// <c>new_ed2cosmos</c> and of ExecuteCosmosSqlQuery; synchronous pre-operation (20) and post-operation (40) steps with the context dump
    /// plug-in of <c>PluginContextGoldenTests</c> and a column order step at 40 on Upsert of <c>new_ed1sensor</c>, on ExecuteCosmosSqlQuery
    /// and on Create and Upsert of <c>new_ed2cosmos</c> (where a step at 20, before the dump, changes the shared choice of the row named
    /// <c>ed2-s-row1</c> in place); synchronous pre-operation webhooks on Upsert of <c>new_ed1sensor</c> and on ExecuteCosmosSqlQuery; and
    /// a step on Create of <c>pb_pipe</c> that upserts a <c>new_ed2cosmos</c> row through its own service. Through the service and the
    /// pipeline: Upserts that create by id, replace by key and create by key, a query, the Create whose step upserts, and an elastic
    /// CreateMultiple and UpsertMultiple whose rows share one choice instance. Per call the dumps (<c>InputParameters</c> and
    /// <c>OutputParameters</c> by name with CLR types and identity tokens), the column orders, the deliveries, the caller's objects after
    /// the call and the stored rows.
    /// </summary>
    [Fact]
    public async Task Elastic_message_steps_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await EnsureCosmosTableAsync(kit);
        await kit.EnsurePipeAsync();
        const string P = "ed2-steps-1";
        var endpoint = Fixed(590);
        var mine = Hundred(5);
        await ForgetEndpointAsync(kit, endpoint);
        await ForgetAsync(kit, mine, "ed2-s");
        await kit.ExecAsync($"DELETE FROM data.{TestEntities.Pipe} WHERE pb_name = 'ed2-steps'");
        var pipelineOptions = kit.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<PipelineOptions>>().Value;
        var allowAnyPort = pipelineOptions.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        var file = new StringBuilder();
        var handlers = new StringBuilder();
        try
        {
            kit.Name(endpoint, "endpoint");
            kit.Name(SdkMessageCatalog.FilterId(CosmosMessage, Cosmos), "ExecuteCosmosSqlQuery filter of new_ed2cosmos");
            foreach (var (message, table) in new[] { ("Upsert", Sensor), ("Upsert", Cosmos), ("Create", Cosmos), (CosmosMessage, Cosmos), ("CreateMultiple", Sensor), ("UpsertMultiple", Sensor) })
            {
                var messages = await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.sdkmessage WHERE sdkmessageid = @id",
                    ("@id", SdkMessageCatalog.MessageId(message)));
                var filters = await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.sdkmessagefilter WHERE sdkmessagefilterid = @id",
                    ("@id", SdkMessageCatalog.FilterId(message, table)));
                var all = await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.sdkmessagefilter WHERE sdkmessageid = @id",
                    ("@id", SdkMessageCatalog.MessageId(message)));
                file.Append("catalog ").Append(message).Append(" on ").Append(table).Append(": sdkmessage rows=").Append(messages.ToString(CultureInfo.InvariantCulture))
                    .Append(", sdkmessagefilter rows=").Append(filters.ToString(CultureInfo.InvariantCulture))
                    .Append(", the message's filters ").Append(all > 0 ? "some" : "none")
                    .Append(", IsEventOn=").Append(SdkMessageCatalog.IsEventOn(message, kit.Store.GetTable(table)!) ? "true" : "false").Append('\n');
            }

            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.ContextDumpPlugin");
            var orderType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.AttributeOrderPlugin");
            var inPlaceType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.InPlaceOptionPlugin");
            var upsertType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.UpsertRecordPlugin");
            var tryBulkType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.TryBulkPlugin");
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
            foreach (var (message, table) in new (string, string?)[] { ("Upsert", Sensor), (CosmosMessage, null), (CosmosMessage, Cosmos), ("Create", Cosmos), ("Upsert", Cosmos) })
                foreach (var stage in new[] { 20, 40 })
                    await RegisterAsync($"dump step on {message} of {table ?? "(none)"} at {stage} (rank 2)",
                        () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, table, stage, rank: 2, config: TestEntities.PipeLog2));
            foreach (var (message, table) in new[] { ("Upsert", Sensor), ("Create", Cosmos), ("Upsert", Cosmos) })
                await RegisterAsync($"column order step on {message} of {table} at 40 (rank 3)",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, orderType, message, table, 40, rank: 3, config: TestEntities.PipeLog));
            foreach (var message in new[] { "Create", "Upsert" })
                await RegisterAsync($"in-place choice step on {message} of {Cosmos} at 20 (rank 1)",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, inPlaceType, message, Cosmos, 20, rank: 1, config: $"new_choice={ChoiceB}|pb_name=ed2-s-row1"));
            var nested = Fixed(580);
            kit.Name(nested, "row the step upserts");
            await RegisterAsync($"upserting step on Create of {TestEntities.Pipe} at 20",
                () => PluginTestHelper.RegisterStepAsync(kit.Admin, upsertType, "Create", TestEntities.Pipe, 20, config: $"{Cosmos}|{nested:D}"));
            // M1: a step that issues an elastic CreateMultiple through its own service (outside the transaction, at 10) and writes the outcome
            // into the pb_pipe row's pb_data.
            await RegisterAsync($"bulk-issuing step on Create of {TestEntities.Pipe} at 10",
                () => PluginTestHelper.RegisterStepAsync(kit.Admin, tryBulkType, "Create", TestEntities.Pipe, 10, config: $"CreateMultiple|{Cosmos}|pb_name"));
            foreach (var message in new[] { "CreateMultiple", "UpsertMultiple" })
                await RegisterAsync($"dump step on {message} of {Cosmos} at 20",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, Cosmos, 20, config: TestEntities.PipeLog2));

            pipelineOptions.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, endpoint)
            {
                ["name"] = "ed2-steps hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "k3y",
            });
            await RegisterAsync($"webhook step on Upsert of {Sensor} at 20", () => WebhookDeliveryTests.CreateWebhookStepAsync(kit.Admin, endpoint, "Upsert", Sensor, 20));
            await RegisterAsync($"webhook step on {CosmosMessage} at 20", () => WebhookDeliveryTests.CreateWebhookStepAsync(kit.Admin, endpoint, CosmosMessage, null, 20));
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();

            async Task ReportAsync()
            {
                var dumps = await DumpsAsync(kit);
                file.Append("  dumps: ").Append(dumps.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                foreach (var (name, data) in dumps)
                    file.Append("  --- dump ").Append(name).Append(" ---\n")
                        .Append(Indent(Block(data, "PrimaryEntityName") + Block(data, "InputParameters") + Block(data, "OutputParameters")));
                await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
                foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT pb_name, pb_data FROM data.{TestEntities.PipeLog}"))
                    file.Append("  column order ").Append((string)row[0]!).Append(": ")
                        .Append(((string)row[1]!).Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", " | ", StringComparison.Ordinal)).Append('\n');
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
                // Per path p: 500 + 20p + k: 0 the sensor upserted by id, 1 the sensor replaced by key, 2 the sensor created by key, 3 the queried
                // row, 4 and 5 the CreateMultiple rows, 6 and 7 the UpsertMultiple rows.
                Guid Id(int k) => Fixed(500 + 20 * p + k);
                string[] labels = ["sensor upserted by id", "sensor replaced by key", "sensor created by key", "queried row", "created row 1", "created row 2",
                    "upserted row 1", "upserted row 2"];
                for (var k = 0; k < labels.Length; k++) kit.Name(Id(k), labels[k] + " " + path);
                file.Append("=== ").Append(path).Append(" ===\n");
                var calls = new (string Name, Func<Task> Arrange, Func<OrganizationRequest> Request, Func<Task<string>> Stored)[]
                {
                    ($"Upsert of {Sensor} creating by id in a partition", () => Task.CompletedTask,
                        () => new UpsertRequest { Target = new Entity(Sensor, Id(0)) { ["new_name"] = "ed2-steps", [Pid] = P } },
                        () => SensorRowsAsync(kit, [Id(0)], "ed2-s-none")),
                    ($"Upsert of {Sensor} replacing by key", () => kit.Admin.CreateAsync(new Entity(Sensor, Id(1)) { ["new_name"] = "ed2-steps", ["new_value"] = 1, [Pid] = P }),
                        () => new UpsertRequest { Target = new Entity(Sensor, Keys(SensorId, Id(1), P)) { ["new_name"] = "ed2-steps", ["new_notes"] = "n" } },
                        () => SensorRowsAsync(kit, [Id(1)], "ed2-s-none")),
                    ($"Upsert of {Sensor} creating by key", () => Task.CompletedTask,
                        () => new UpsertRequest { Target = new Entity(Sensor, Keys(SensorId, Id(2), P)) { ["new_name"] = "ed2-steps" } },
                        () => SensorRowsAsync(kit, [Id(2)], "ed2-s-none")),
                    ($"{CosmosMessage} on {Cosmos}", () => kit.Admin.CreateAsync(new Entity(Cosmos, Id(3)) { ["pb_name"] = "ed2-s-q", [Pid] = P }),
                        () => Query("SELECT c.props.pb_name AS n FROM c WHERE c.props.pb_name = @n", ("QueryParameters", new ParameterCollection { ["@n"] = "ed2-s-q" }),
                            ("PartitionId", P)),
                        () => Task.FromResult("")),
                    ($"Create of {TestEntities.Pipe} whose step upserts a {Cosmos} row", () => Task.CompletedTask,
                        () => new CreateRequest { Target = new Entity(TestEntities.Pipe) { ["pb_name"] = "ed2-steps" } },
                        async () => await CosmosRowsAsync(kit, [nested], "from plugin")
                            + await RowsAsync(kit, "stored " + TestEntities.Pipe, $"SELECT pb_name, pb_data FROM data.{TestEntities.Pipe} WHERE pb_name = 'ed2-steps'")),
                    ($"CreateMultiple of {Cosmos} whose rows share one choice", () => Task.CompletedTask,
                        () =>
                        {
                            var choice = new OptionSetValue(ChoiceA);
                            return new CreateMultipleRequest
                            {
                                Targets = new EntityCollection([
                                    new Entity(Cosmos, Id(4)) { ["pb_name"] = "ed2-s-row1", [Pid] = P, ["new_choice"] = choice },
                                    new Entity(Cosmos, Id(5)) { ["pb_name"] = "ed2-s-row2", [Pid] = P, ["new_choice"] = choice },
                                ]) { EntityName = Cosmos },
                            };
                        },
                        () => CosmosRowsAsync(kit, [Id(4), Id(5)], "ed2-s-none")),
                    ($"UpsertMultiple of {Cosmos} whose rows share one choice", () => kit.Admin.CreateAsync(new Entity(Cosmos, Id(6)) { ["pb_name"] = "ed2-s-arranged", [Pid] = P }),
                        () =>
                        {
                            var choice = new OptionSetValue(ChoiceA);
                            return new UpsertMultipleRequest
                            {
                                Targets = new EntityCollection([
                                    new Entity(Cosmos, Id(6)) { ["pb_name"] = "ed2-s-row1", [Pid] = P, ["new_choice"] = choice },
                                    new Entity(Cosmos, Id(7)) { ["pb_name"] = "ed2-s-row2", [Pid] = P, ["new_choice"] = choice },
                                ]) { EntityName = Cosmos },
                            };
                        },
                        () => CosmosRowsAsync(kit, [Id(6), Id(7)], "ed2-s-none")),
                };
                foreach (var (name, arrange, build, stored) in calls)
                {
                    await ForgetAsync(kit, mine, "ed2-s");
                    await kit.ExecAsync($"DELETE FROM data.{TestEntities.Pipe} WHERE pb_name = 'ed2-steps'");
                    await arrange();
                    // The arrangement's own steps (the dumps of its Create) are not the call's.
                    await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
                    await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog}");
                    receiver.Requests.Clear();
                    var request = build();
                    var ((response, fault), seen) = await SeamAsync(handlers, $"{path} {name}", () => run(kit, request));
                    // S.2e4d2 Task 3: the Upserts (and the UpsertMultiple's singles, and a step's own Upsert) are answered on the model,
                    // as the query (Task 2) and the Creates are: no call here reaches an SDK handler.
                    seen.Handled.Should().BeEmpty($"{path} {name}: answered on the model (S.2e4d2 Tasks 2 and 3)");
                    file.Append(FaultLine(path, name, response, fault));
                    await ReportAsync();
                    file.Append(request.Parameters.ContainsKey("Targets") ? TargetsText(request) : request.Parameters.ContainsKey("Target") ? CallerText(request) : "")
                        .Append(await stored());
                }
            }
            CoreDump.AssertGolden("steps.txt", kit.Normalize(Tokens(DumpedSessionTokens(file.ToString()))), Golden);
        }
        finally
        {
            CoreOperations.MessageRequest.Value = null;
            CoreHandOff.HandlerRequest.Value = null;
            WriteHandlers(nameof(Elastic_message_steps_are_todays), handlers);
            await PluginTestHelper.ClearAsync(fx);
            await ForgetEndpointAsync(kit, endpoint);
            pipelineOptions.WebhookAllowAnyPort = allowAnyPort;
            await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
            await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog}");
            await kit.ExecAsync($"DELETE FROM data.{TestEntities.Pipe} WHERE pb_name = 'ed2-steps'");
            await ForgetAsync(kit, mine, "ed2-s");
        }
    }
}

/// <summary>A fluent attribute setter for the probes' targets.</summary>
internal static class ElasticMessageProbeEntities
{
    public static Entity With(this Entity entity, string name, object? value)
    {
        entity[name] = value;
        return entity;
    }
}
