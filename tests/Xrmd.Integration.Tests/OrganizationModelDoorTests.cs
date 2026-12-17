using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Admin.Migration;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.WebApi;
using ColumnNode = Xrmd.Query.Model.ColumnNode;
using ConditionNode = Xrmd.Query.Model.ConditionNode;
using EntityNode = Xrmd.Query.Model.EntityNode;
using FilterOperator = Xrmd.Model.Query.FilterOperator;
using ModelRecord = Xrmd.Model.Records.Record;
using ModelReference = Xrmd.Model.Records.RecordReference;
using ModelRequest = Xrmd.Model.Messages.Request;
using QueryModel = Xrmd.Query.Model.QueryModel;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6b1, Task 2: the organization service's model door (<see cref="OrganizationService.ExecuteAsync(ModelRequest, CancellationToken)"/>,
/// <see cref="OrganizationService.UpsertAsync(ModelRecord, bool, bool?, CancellationToken)"/>, <see cref="OrganizationService.RetrieveRecordsAsync(Xrmd.Query.Model.QueryModel, CancellationToken)"/>,
/// <see cref="OrganizationService.DeleteRecordAsync"/>) answers as the SDK members the Web API calls today. Each case runs twice on fresh
/// rows, once through the SDK member (row id <c>5xx</c>) and once through the door with the model twins of the same inputs (row id
/// <c>5xx + 50</c>); both runs must write the same text: the answer (the SDK answer read into the model) or the fault, the Target after
/// the call (the SDK caller's object read into the model, the door's model object), the <c>ContextDumpPlugin</c> dumps of the run and
/// the stored row. Ids are written by role, so the two runs compare equal when they behave alike.
/// </summary>
[Collection("xrmd")]
public sealed class OrganizationModelDoorTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Plain = "new_f6bplain", PlainId = "new_f6bplainid";
    private const string Cosmos = "new_ed2cosmos", CosmosId = "new_ed2cosmosid";
    private const string Pid = "partitionid", Partition = "f6b-p";
    private const string NoSuch = "new_f6bnosuch";
    private const string DumpType = "Xrmd.TestPlugins.ContextDumpPlugin";
    private const string SetAttributeType = "Xrmd.TestPlugins.SetAttributePlugin";
    private const string OutputEditorType = "Xrmd.TestPlugins.OutputEditorPlugin";

    /// <summary>The fixed id <c>d0d0d0d0-0000-4000-8000-000000f6b{n:D3}</c> (this class: 500 to 599).</summary>
    private static Guid Fixed(int n) => WebApiRecordProbeTests.Fixed(n);

    /// <summary>The account the rows of every case look up (the same row for both runs).</summary>
    private static Guid Account => Fixed(549);

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    // ==== the cases ==================================================================================================================

    /// <summary>One run of a case: the Target the caller keeps (SDK or model object, or null) and the call.</summary>
    private sealed record Side(object? Target, Func<OrganizationService, Task<object?>> Run);

    /// <summary>Who calls: an organization member, a caller who is no member, or a member inside an open change set.</summary>
    private enum Who
    {
        Member,
        NonMember,
        ChangeSet,
    }

    /// <summary>
    /// A case: its SDK run and its door run on the row id given, the table whose row is read back, the arrangement of the row id
    /// before the run, the caller, and whether the SDK run faults (a guard that keeps the table meaningful).
    /// </summary>
    private sealed record DoorCase(string Name, Func<Guid, Side> Sdk, Func<Guid, Side> Door, bool Faults, string Table = Plain,
        Func<Guid, Task>? Arrange = null, Who Who = Who.Member);

    /// <summary>The SDK run of <paramref name="request"/> through <c>ExecuteAsync(OrganizationRequest)</c>.</summary>
    private static Side SdkSide(OrganizationRequest request) =>
        new(request.Parameters.TryGetValue("Target", out var target) ? target : null, async s => await s.ExecuteAsync(request));

    /// <summary>The door run of the model twin of <paramref name="request"/> through <c>ExecuteAsync(Request)</c>.</summary>
    private static Side DoorSide(OrganizationRequest request)
    {
        var model = request.ToModel();
        return new(model.Parameters.TryGetValue("Target", out var target) ? target : null, async s => await s.ExecuteAsync(model));
    }

    /// <summary>A case on a request: the SDK runs it, the door runs its model twin.</summary>
    private static DoorCase Execute(string name, Func<Guid, OrganizationRequest> request, bool faults, string table = Plain,
        Func<Guid, Task>? arrange = null, Who who = Who.Member) =>
        new(name, id => SdkSide(request(id)), id => DoorSide(request(id)), faults, table, arrange, who);

    /// <summary>A case on <c>UpsertAsync(Entity, …)</c> and its door twin <c>UpsertAsync(Record, …)</c>.</summary>
    private static DoorCase Upsert(string name, Func<Guid, Entity?> target, bool createOnly, bool? suppress, bool faults, string table = Plain,
        Func<Guid, Task>? arrange = null, Who who = Who.Member) =>
        new(name,
            id =>
            {
                var entity = target(id);
                return new Side(entity, async s => await s.UpsertAsync(entity!, createOnly, suppress));
            },
            id =>
            {
                var record = target(id)?.ToModel();
                return new Side(record, async s => await s.UpsertAsync(record!, createOnly, suppress));
            },
            faults, table, arrange, who);

    /// <summary>A case on <c>RetrieveAsync(string, Guid, ColumnSet)</c> and its door twin, a model Retrieve by id (its <c>Entity</c>).</summary>
    private static DoorCase RetrieveById(string name, string table, Func<ColumnSet> columns, bool faults, Func<Guid, Task>? arrange = null,
        Who who = Who.Member) =>
        new(name,
            id => new Side(null, async s => await s.RetrieveAsync(table, id, columns())),
            id =>
            {
                var model = new RetrieveRequest { Target = new EntityReference(table, id), ColumnSet = columns() }.ToModel();
                return new Side(null, async s => (await s.ExecuteAsync(model)).Results["Entity"]);
            },
            faults, table == Cosmos ? Cosmos : Plain, arrange, who);

    /// <summary>
    /// A case on <c>DeleteAsync(string, Guid)</c> and its door twin <c>DeleteRecordAsync</c>. Since this task the SDK member forwards to
    /// <c>DeleteRecordAsync</c>, so these cases run one body twice; the proof that the SDK Delete by id kept its behaviour is the
    /// unchanged goldens of the probes that call it (<c>CoreResponseGoldenTests</c>, <c>WebApiRecordProbeTests</c>) and
    /// <c>SolutionDeleteTests</c>, and the <c>contexts</c> case on <c>ExecuteAsync(DeleteRequest)</c> by id, whose two paths differ.
    /// </summary>
    private static DoorCase DeleteById(string name, string table, bool faults, Func<Guid, Task>? arrange = null, Who who = Who.Member) =>
        new(name,
            id => new Side(null, async s =>
            {
                await s.DeleteAsync(table, id);
                return null;
            }),
            id => new Side(null, async s =>
            {
                await s.DeleteRecordAsync(table, id);
                return null;
            }),
            faults, table == Cosmos ? Cosmos : Plain, arrange, who);

    /// <summary>A case on <c>RetrieveMultipleAsync(QueryModel)</c> and its door twin <c>RetrieveRecordsAsync</c>, each on a query of its own.</summary>
    private static DoorCase Query(string name, Func<Guid, QueryModel> query, bool faults, string table = Plain, Func<Guid, Task>? arrange = null,
        Who who = Who.Member) =>
        new(name,
            id =>
            {
                var model = query(id);
                return new Side(null, async s => await s.RetrieveMultipleAsync(model));
            },
            id =>
            {
                var model = query(id);
                return new Side(null, async s => await s.RetrieveRecordsAsync(model));
            },
            faults, table, arrange, who);

    private static KeyAttributeCollection CosmosKey(Guid id) => new() { { CosmosId, id }, { Pid, Partition } };

    private static QueryModel ById(string table, string idColumn, Guid id, bool allColumns, params string[] columns)
    {
        var root = new EntityNode { EntityName = table, AllColumns = allColumns };
        foreach (var column in columns) root.Columns.Add(new ColumnNode(column));
        root.Filter.Conditions.Add(new ConditionNode(null, idColumn, FilterOperator.Equal, [id]));
        return new QueryModel { Root = root };
    }

    // ==== the arrangement ==========================================================================================================

    private static async Task<CoreScenarioKit> StartAsync(XrmdFixture fx)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await WebApiRecordProbeTests.EnsurePlainTableAsync(kit);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await ElasticMessageProbeTests.EnsureCosmosTableAsync(kit);
        await kit.EnsurePipeAsync();
        return kit;
    }

    /// <summary>Runs every step, each in a <c>try</c>/<c>finally</c> of its own; the first failure is thrown at the end.</summary>
    private static async Task StepsAsync(params Func<Task>[] steps)
    {
        Exception? first = null;
        foreach (var step in steps)
        {
            try
            {
                await step();
            }
            catch (Exception ex)
            {
                first ??= ex;
            }
        }
        if (first is not null) throw first;
    }

    private static string InList(IEnumerable<Guid> ids) => string.Join(", ", ids.Select(i => "'" + i.ToString("D") + "'"));

    /// <summary>Removes the rows of <paramref name="ids"/> by id from <c>new_f6bplain</c>, <c>new_ed2cosmos</c> and <c>account</c>.</summary>
    private static Task ForgetRowsAsync(CoreScenarioKit kit, IReadOnlyCollection<Guid> ids) => StepsAsync(
        () => kit.ExecAsync($"DELETE FROM data.{Plain} WHERE {PlainId} IN ({InList(ids)})"),
        () => kit.ExecAsync($"DELETE FROM data.{Cosmos} WHERE {CosmosId} IN ({InList(ids)})"),
        () => kit.ExecAsync($"DELETE FROM data.account WHERE accountid IN ({InList(ids)})"));

    /// <summary>Deletes the steps and plug-in types by id, then invalidates the step registry.</summary>
    private static Task ForgetRegistrationsAsync(CoreScenarioKit kit, IEnumerable<Guid> steps, IEnumerable<Guid> types) => StepsAsync(
    [
        .. steps.ToList().Select<Guid, Func<Task>>(step => () =>
            TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.sdkmessageprocessingstep WHERE sdkmessageprocessingstepid = @id", ("@id", step))),
        .. types.ToList().Select<Guid, Func<Task>>(type => () =>
            TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.plugintype WHERE plugintypeid = @id", ("@id", type))),
        () =>
        {
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            return Task.CompletedTask;
        },
    ]);

    /// <summary>Deletes the service endpoint <paramref name="endpoint"/>, its steps and its secret, by id.</summary>
    private static Task ForgetEndpointAsync(CoreScenarioKit kit, Guid endpoint) => StepsAsync(
        () => TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.sdkmessageprocessingstep WHERE eventhandler = @id", ("@id", endpoint)),
        async () =>
        {
            if (await TestSql.CountAsync(kit.ConnectionString, $"SELECT COUNT(*) FROM data.{ServiceEndpointSchema.Table} WHERE serviceendpointid = @id",
                    ("@id", endpoint)) > 0)
                await kit.Admin.DeleteAsync(ServiceEndpointSchema.Table, endpoint);
        },
        () => TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM meta.serviceendpoint_secret WHERE serviceendpointid = @id", ("@id", endpoint)),
        () =>
        {
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            return Task.CompletedTask;
        });

    private static async Task<HashSet<Guid>> DumpIdsAsync(CoreScenarioKit kit) =>
        [.. (await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {TestEntities.PipeLog2}id FROM data.{TestEntities.PipeLog2}")).Select(r => (Guid)r[0]!)];

    private static async Task ForgetDumpsAsync(CoreScenarioKit kit, HashSet<Guid> before)
    {
        foreach (var id in await DumpIdsAsync(kit))
            if (!before.Contains(id))
                await TestSql.ExecAsync(kit.ConnectionString, $"DELETE FROM data.{TestEntities.PipeLog2} WHERE {TestEntities.PipeLog2}id = @id", ("@id", id));
    }

    private static readonly Regex PluginToken = new("@obj[0-9a-f]{8}-[0-9]+");

    /// <summary>The dumps the run's steps wrote, in their sequence order, each whole (without its <c>Seq:</c> line), plug-in tokens numbered.</summary>
    private static async Task<string> DumpsAsync(CoreScenarioKit kit, HashSet<Guid> before)
    {
        var dumps = new List<(int Seq, string Name, string Data)>();
        foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {TestEntities.PipeLog2}id, pb_name, pb_data FROM data.{TestEntities.PipeLog2}"))
        {
            if (before.Contains((Guid)row[0]!)) continue;
            var data = ((string?)row[2] ?? "").Replace("\r\n", "\n", StringComparison.Ordinal);
            var eol = data.IndexOf('\n', StringComparison.Ordinal);
            dumps.Add((int.Parse(data[..eol].Replace("Seq: ", "", StringComparison.Ordinal), CultureInfo.InvariantCulture), (string)row[1]!, data[(eol + 1)..]));
        }
        var text = new StringBuilder("dumps: ").Append(I(dumps.Count)).Append('\n');
        foreach (var (_, name, data) in dumps.OrderBy(d => d.Seq)) text.Append("--- dump ").Append(name).Append(" ---\n").Append(data.TrimEnd('\n')).Append('\n');
        var tokens = new Dictionary<string, string>();
        return PluginToken.Replace(text.ToString(), m =>
        {
            if (!tokens.TryGetValue(m.Value, out var n)) tokens[m.Value] = n = "@" + I(tokens.Count + 1);
            return n;
        });
    }

    private static Exception Unwrap(Exception ex) => ex is AggregateException { InnerException: { } inner } ? inner : ex;

    /// <summary><c>{type}|0x{code:X8}|{status}|{message}</c> of a fault.</summary>
    private static string FaultText(Exception fault) => fault switch
    {
        XrmdFaultException x => string.Create(CultureInfo.InvariantCulture, $"{x.GetType().Name}|0x{x.ErrorCode:X8}|{x.HttpStatus}|{x.Message}"),
        _ => fault.GetType().Name + "|-|-|" + fault.Message,
    };

    /// <summary>An SDK value read into the model (the door's values stay as they are).</summary>
    private static object? Model(object? value) => value switch
    {
        OrganizationResponse response => response.ToModel(),
        Entity entity => entity.ToModel(),
        EntityReference reference => reference.ToModel(),
        EntityCollection collection => collection.ToModel(),
        _ => value,
    };

    /// <summary>
    /// The stored row read back by SQL (no step runs on the read), its columns by name, or <c>stored: none</c>; an unknown table reads
    /// <c>new_f6bplain</c>.
    /// </summary>
    private static async Task<string> StoredAsync(CoreScenarioKit kit, string table, Guid id)
    {
        var (columns, idColumn) = table == Cosmos
            ? (new[] { "pb_name", "new_whole", Pid }, CosmosId)
            : (new[] { "new_name", "new_text", "new_count", "new_accountid", "statecode" }, PlainId);
        var rows = await TestSql.RowsAsync(kit.ConnectionString,
            $"SELECT {string.Join(", ", columns)} FROM data.{(table == Cosmos ? Cosmos : Plain)} WHERE {idColumn} = @id", ("@id", id));
        if (rows.Count == 0) return "stored: none\n";
        return CoreDump.ValueText("stored", columns.Select((c, i) => (c, rows[0][i])).ToDictionary(p => p.c, p => p.Item2 is DBNull ? null : p.Item2),
            fixedDates: true);
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly Regex PayloadDate =
        new(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?|\\?/Date\(-?\d+([+-]\d{4})?\)\\?/");
    private static readonly Regex PayloadRowVersion = new(@"(""RowVersion"": "")[^""]*");

    /// <summary>A webhook body, indented with its members in the order received; dates and row versions by role (ids by the kit).</summary>
    private static string Payload(string body)
    {
        var text = JsonNode.Parse(body)!.ToJsonString(Indented).Replace("\r\n", "\n", StringComparison.Ordinal);
        text = PayloadDate.Replace(text, "{date}");
        return PayloadRowVersion.Replace(text, m => m.Groups[1].Value + "{rowversion}");
    }

    private static readonly Regex IsoDate = new(@"\b(\d{4})-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?Z");
    private static readonly Regex DumpVersion = new(@"(versionnumber: Int64:)\d+");
    private static readonly Regex RowVersion = new(@"(RowVersion: String:"")\d+");
    private static readonly Regex SessionToken = new(@"(?<![\w.])0:\d+\b");

    private static string Normalize(CoreScenarioKit kit, string text)
    {
        text = IsoDate.Replace(text, m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) < CoreDump.FixedDateYear ? m.Value : "{date}");
        text = DumpVersion.Replace(text, "$1{version}");
        text = RowVersion.Replace(text, "$1{rowversion}");
        text = SessionToken.Replace(text, "0:{version}");
        return kit.Normalize(text, keepFixedDates: true);
    }

    /// <summary>
    /// One run of a case on row <paramref name="id"/>: the answer or the fault, the Target after the call, the dumps and the stored
    /// row, normalised. The row is removed before and after; the dumps of the arrangement and of the run are removed after.
    /// </summary>
    private static async Task<string> RunAsync(CoreScenarioKit kit, XrmdFixture fx, DoorCase c, Guid id, bool door,
        WebhookDeliveryTests.Receiver? receiver)
    {
        await ForgetRowsAsync(kit, [id]);
        var arranged = await DumpIdsAsync(kit);
        try
        {
            if (c.Arrange is not null) await c.Arrange(id);
            var dumpsBefore = await DumpIdsAsync(kit);
            while (receiver is not null && receiver.Requests.TryDequeue(out _)) { }
            var side = door ? c.Door(id) : c.Sdk(id);
            var text = new StringBuilder();
            ChangeSet? changeSet = null;
            try
            {
                OrganizationService service;
                if (c.Who == Who.ChangeSet)
                {
                    (service, changeSet) = TestServices.NewOrganizationServiceInChangeSet(kit.Services, fx.AdminObjectId);
                    await changeSet.BeginAsync(CancellationToken.None);
                }
                else
                    service = TestServices.NewOrganizationService(kit.Services, c.Who == Who.NonMember ? WebApiRecordProbeTests.NonMember : fx.AdminObjectId);
                try
                {
                    text.Append(CoreDump.ValueText("answer", Model(await side.Run(service)), fixedDates: true));
                }
                catch (Exception ex)
                {
                    text.Append("fault: ").Append(FaultText(Unwrap(ex))).Append('\n');
                }
            }
            finally
            {
                if (changeSet is not null) await changeSet.DisposeAsync();
            }
            text.Append(CoreDump.ValueText("target after the call", Model(side.Target), fixedDates: true));
            text.Append(await DumpsAsync(kit, dumpsBefore));
            if (receiver is not null)
            {
                var bodies = receiver.Requests.ToList();
                text.Append("webhook bodies: ").Append(I(bodies.Count)).Append('\n');
                foreach (var received in bodies) text.Append(Payload(received.Text)).Append('\n');
                receiver.Errors.Should().BeEmpty();
            }
            text.Append(await StoredAsync(kit, c.Table, id));
            return Normalize(kit, text.ToString());
        }
        finally
        {
            await StepsAsync(() => ForgetDumpsAsync(kit, arranged), () => ForgetRowsAsync(kit, [id]));
        }
    }

    /// <summary>Runs every case of a section through both doors on row ids <c>5xx</c> and <c>5xx + 50</c>, appending each difference.</summary>
    private async Task CompareAsync(CoreScenarioKit kit, string section, IReadOnlyList<DoorCase> cases, StringBuilder differences, Counter counter,
        WebhookDeliveryTests.Receiver? receiver = null)
    {
        foreach (var c in cases)
        {
            var n = 500 + counter.Next() % 49;
            var (sdkId, doorId) = (Fixed(n), Fixed(n + 50));
            var sdk = await RunAsync(kit, fx, c, sdkId, door: false, receiver);
            var door = await RunAsync(kit, fx, c, doorId, door: true, receiver);
            output.WriteLine($"=== {section}: {c.Name} ===\n{sdk}");
            if (sdk.StartsWith("fault: ", StringComparison.Ordinal) != c.Faults)
                differences.Append("=== ").Append(section).Append(": ").Append(c.Name).Append(" ===\nthe SDK run ")
                    .Append(c.Faults ? "answers" : "faults").Append(", against the case's arrangement:\n").Append(sdk);
            if (sdk != door)
                differences.Append("=== ").Append(section).Append(": ").Append(c.Name).Append(" ===\n--- SDK member\n").Append(sdk)
                    .Append("--- model door\n").Append(door);
        }
    }

    private sealed class Counter
    {
        private int _next;

        public int Next() => _next++;
    }

    // ==== Door_answers_like_the_sdk_edge ===========================================================================================

    /// <summary>
    /// Review Focus 1 to 3: the cases <c>contexts</c> (each message of the door on <c>new_f6bplain</c> and <c>new_ed2cosmos</c>, with
    /// <c>ContextDumpPlugin</c> at 10, 20 and 40 on Create, Update, Retrieve, RetrieveMultiple and Delete), <c>steps</c> (a pre-operation
    /// step that sets a column on Create and Update, a post-operation step that sets a column on Retrieve and RetrieveMultiple, with
    /// columns, a link and FetchXML, then one that replaces the record) and <c>faults</c> (with the dump steps of <c>contexts</c>), then
    /// the migration lock on a database of its own.
    /// </summary>
    [Fact]
    public async Task Door_answers_like_the_sdk_edge()
    {
        await using var kit = await StartAsync(fx);
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var all = Enumerable.Range(500, 99).Select(Fixed).ToList();
        var endpoint = Fixed(599);
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        Task CleanAsync() => StepsAsync(() => ForgetRegistrationsAsync(kit, steps, types), () => ForgetEndpointAsync(kit, endpoint),
            () => ForgetRowsAsync(kit, all));
        await CleanAsync();
        var differences = new StringBuilder();
        var counter = new Counter();
        try
        {
            kit.Name(endpoint, "endpoint");
            for (var n = 500; n < 549; n++)
            {
                kit.Name(Fixed(n), "row");
                kit.Name(Fixed(n + 50), "row");
            }
            kit.Name(Account, "account");
            await kit.Admin.CreateAsync(new Entity("account", Account) { ["name"] = "f6b door account" });
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var registry = kit.Services.GetRequiredService<StepRegistry>();
            var store = kit.Store;
            var parser = new ODataQueryParser(kit.Services.GetRequiredService<ODataEdmModelBuilder>(), store);
            Task PlainRowAsync(Guid id) => kit.Admin.CreateAsync(new Entity(Plain, id)
            {
                ["new_name"] = "f6b door stored", ["new_text"] = "t0", ["new_count"] = 1, ["new_accountid"] = new EntityReference("account", Account),
            });
            Task CosmosRowAsync(Guid id) => kit.Admin.CreateAsync(new Entity(Cosmos, id) { ["pb_name"] = "f6b door cosmos", [Pid] = Partition, ["new_whole"] = 1 });
            Entity PlainTarget(Guid id) => new(Plain, id) { ["new_name"] = "f6b door upserted", ["new_count"] = 2 };
            QueryModel Parse(string table, params (string Name, string Value)[] options) => parser.Parse(store.GetTable(table)!,
                new QueryCollection(options.ToDictionary(o => o.Name, o => new StringValues(o.Value))), null, null);

            // ---- contexts --------------------------------------------------------------------------------------------------------
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, DumpType);
            types.Add(dumpType);
            var dumpSteps = new List<Guid>();
            foreach (var table in new[] { Plain, Cosmos })
                // Upsert on the elastic table only: it runs as the Upsert message itself there; the standard table has no Upsert filter.
                foreach (var message in table == Cosmos ? ["Create", "Update", "Retrieve", "RetrieveMultiple", "Delete", "Upsert"]
                             : new[] { "Create", "Update", "Retrieve", "RetrieveMultiple", "Delete" })
                    foreach (var stage in new[] { 10, 20, 40 })
                        dumpSteps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, table, stage, config: TestEntities.PipeLog2));
            steps.AddRange(dumpSteps);
            // A synchronous webhook step at 40 on Create of both tables: its body is the execution context the endpoint receives.
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, endpoint)
            {
                ["name"] = "f6b door hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6b-d00r",
            });
            foreach (var table in new[] { Plain, Cosmos })
                await kit.Admin.CreateAsync(new Entity("sdkmessageprocessingstep")
                {
                    ["name"] = $"f6b door hook Create {table}",
                    ["sdkmessageid"] = new EntityReference("sdkmessage", SdkMessageCatalog.MessageId("Create")),
                    ["sdkmessagefilterid"] = new EntityReference("sdkmessagefilter", SdkMessageCatalog.FilterId("Create", table)),
                    ["eventhandler"] = new EntityReference(ServiceEndpointSchema.Table, endpoint),
                    ["stage"] = new OptionSetValue(40), ["mode"] = new OptionSetValue(0), ["rank"] = 2,
                });
            registry.Invalidate();
            await CompareAsync(kit, "contexts", [
                Execute("Create with SolutionUniqueName and SuppressDuplicateDetection", id => new CreateRequest
                {
                    Target = new Entity(Plain)
                    {
                        [PlainId] = id, ["new_name"] = "f6b door posted", ["new_text"] = "t0", ["new_count"] = 1,
                        ["new_accountid"] = new EntityReference("account", Account),
                    },
                    ["SolutionUniqueName"] = "f6bsolution", ["SuppressDuplicateDetection"] = true,
                }, faults: false),
                Execute("Create with an empty SolutionUniqueName", id => new CreateRequest
                {
                    Target = new Entity(Plain, id) { ["new_name"] = "f6b door created" }, ["SolutionUniqueName"] = "",
                }, faults: false),
                RetrieveById("Retrieve by id, all columns", Plain, () => new ColumnSet(true), faults: false, arrange: PlainRowAsync),
                RetrieveById("Retrieve by id with columns and versionnumber", Plain, () => new ColumnSet("new_name", "new_count", "versionnumber"),
                    faults: false, arrange: PlainRowAsync),
                Execute("Update with SuppressDuplicateDetection", id => new UpdateRequest
                {
                    Target = new Entity(Plain, id) { ["new_text"] = "t1" }, ["SuppressDuplicateDetection"] = true,
                }, faults: false, arrange: PlainRowAsync),
                Upsert("Upsert, creating", PlainTarget, createOnly: false, suppress: null, faults: false),
                Upsert("Upsert, updating, with SuppressDuplicateDetection", id => new Entity(Plain, id) { ["new_text"] = "t2" }, createOnly: false,
                    suppress: true, faults: false, arrange: PlainRowAsync),
                Upsert("create-only Upsert, creating", PlainTarget, createOnly: true, suppress: false, faults: false),
                DeleteById("Delete by id", Plain, faults: false, arrange: PlainRowAsync),
                Query("query with columns", id => ById(Plain, PlainId, id, false, "new_name", "new_count"), faults: false, arrange: PlainRowAsync),
                Query("query of all columns", id => ById(Plain, PlainId, id, true), faults: false, arrange: PlainRowAsync),
                Execute("Create on the elastic table", id => new CreateRequest
                {
                    Target = new Entity(Cosmos) { [CosmosId] = id, ["pb_name"] = "f6b door cosmos", [Pid] = Partition, ["new_whole"] = 1 },
                }, faults: false, table: Cosmos),
                Execute("Create on the elastic table with partitionId", id => new CreateRequest
                {
                    Target = new Entity(Cosmos, id) { ["pb_name"] = "f6b door cosmos", [Pid] = Partition }, ["PartitionId"] = Partition,
                }, faults: false, table: Cosmos),
                Execute("Update by key and partition", id => new UpdateRequest
                {
                    Target = new Entity(Cosmos, CosmosKey(id)) { Id = id, ["new_whole"] = 2 },
                }, faults: false, table: Cosmos, arrange: CosmosRowAsync),
                Execute("Retrieve by key and partition", id => new RetrieveRequest
                {
                    Target = new EntityReference(Cosmos, CosmosKey(id)) { Id = id }, ColumnSet = new ColumnSet("pb_name", "new_whole", Pid),
                }, faults: false, table: Cosmos, arrange: CosmosRowAsync),
                Execute("Retrieve by id with partitionId", id => new RetrieveRequest
                {
                    Target = new EntityReference(Cosmos, id), ColumnSet = new ColumnSet("pb_name"), ["partitionId"] = Partition,
                }, faults: false, table: Cosmos, arrange: CosmosRowAsync),
                Execute("Delete by key and partition", id => new DeleteRequest
                {
                    Target = new EntityReference(Cosmos, CosmosKey(id)) { Id = id },
                }, faults: false, table: Cosmos, arrange: CosmosRowAsync),
                Upsert("Upsert on the elastic table, with SuppressDuplicateDetection", id => new Entity(Cosmos, id) { ["pb_name"] = "f6b door upserted", [Pid] = Partition },
                    createOnly: false, suppress: true, faults: false, table: Cosmos),
                Execute("Upsert by request on the elastic table, with partitionId and SuppressDuplicateDetection", id => new UpsertRequest
                {
                    Target = new Entity(Cosmos, id) { ["pb_name"] = "f6b door upserted", [Pid] = Partition },
                    ["SuppressDuplicateDetection"] = true, ["partitionId"] = Partition,
                }, faults: false, table: Cosmos),
                Execute("Delete by request, by id", id => new DeleteRequest { Target = new EntityReference(Plain, id) }, faults: false,
                    arrange: PlainRowAsync),
                Query("query of the elastic table", id => ById(Cosmos, CosmosId, id, false, "pb_name", "new_whole"), faults: false, table: Cosmos,
                    arrange: CosmosRowAsync),
            ], differences, counter, receiver);

            // ---- faults (the dump steps stay registered: a step that ran before a check shows) ------------------------------------
            await CompareAsync(kit, "faults", [
                Execute("Create without Target", _ => new CreateRequest(), faults: true),
                Execute("Retrieve without Target", _ => new RetrieveRequest { ColumnSet = new ColumnSet("new_name") }, faults: true),
                Execute("Retrieve without ColumnSet", id => new RetrieveRequest { Target = new EntityReference(Plain, id) }, faults: true, arrange: PlainRowAsync),
                Execute("Update without Target", _ => new UpdateRequest(), faults: true),
                Execute("Delete without Target", _ => new DeleteRequest(), faults: true),
                Execute("Upsert without Target", _ => new UpsertRequest(), faults: true),
                Upsert("UpsertAsync of no Target", _ => null, createOnly: false, suppress: null, faults: true),
                Execute("Create with a Target of another type", id => new CreateRequest { ["Target"] = new EntityReference(Plain, id) }, faults: true),
                Execute("Retrieve with a Target of another type", id => new RetrieveRequest
                {
                    ["Target"] = new Entity(Plain, id), ColumnSet = new ColumnSet("new_name"),
                }, faults: true, arrange: PlainRowAsync),
                Execute("Update with a Target of another type", id => new UpdateRequest { ["Target"] = new EntityReference(Plain, id) }, faults: true),
                Execute("Delete with a Target of another type", id => new DeleteRequest { ["Target"] = new Entity(Plain, id) }, faults: true),
                Execute("Create of an unknown table", id => new CreateRequest { Target = new Entity(NoSuch, id) { ["new_name"] = "f6b" } }, faults: true),
                RetrieveById("Retrieve of an unknown table", NoSuch, () => new ColumnSet("new_name"), faults: true),
                Execute("Retrieve of an unknown table with UnMaskedData", id => new RetrieveRequest
                {
                    Target = new EntityReference(NoSuch, id), ColumnSet = new ColumnSet("new_name"), [UnmaskedData.Parameter] = true,
                }, faults: true),
                Execute("Retrieve with UnMaskedData without Target", _ => new RetrieveRequest
                {
                    ColumnSet = new ColumnSet("new_name"), [UnmaskedData.Parameter] = true,
                }, faults: true),
                Execute("Retrieve of an unknown table without ColumnSet", id => new RetrieveRequest { Target = new EntityReference(NoSuch, id) }, faults: true),
                Execute("Retrieve of a standard row by alternate key", _ => new RetrieveRequest
                {
                    Target = new EntityReference(Plain, "new_name", "f6b door stored"), ColumnSet = new ColumnSet("new_name"),
                }, faults: true),
                Execute("Delete of a standard row by alternate key", _ => new DeleteRequest { Target = new EntityReference(Plain, "new_name", "f6b door stored") },
                    faults: true),
                Execute("Update of an unknown table", id => new UpdateRequest { Target = new Entity(NoSuch, id) { ["new_name"] = "f6b" } }, faults: true),
                DeleteById("Delete of an unknown table", NoSuch, faults: true),
                Upsert("Upsert of an unknown table", id => new Entity(NoSuch, id) { ["new_name"] = "f6b" }, createOnly: false, suppress: null, faults: true),
                Execute("Create with an invalid column value", id => new CreateRequest
                {
                    Target = new Entity(Plain, id) { ["new_name"] = "f6b door invalid", ["new_count"] = "x" },
                }, faults: true),
                Execute("Update with an invalid column value", id => new UpdateRequest { Target = new Entity(Plain, id) { ["new_count"] = "x" } }, faults: true,
                    arrange: PlainRowAsync),
                Upsert("Upsert with an invalid column value", id => new Entity(Plain, id) { ["new_count"] = "x" }, createOnly: false, suppress: null,
                    faults: true),
                Upsert("Upsert on the elastic table with an invalid column value", id => new Entity(Cosmos, id) { ["new_whole"] = "x", [Pid] = Partition },
                    createOnly: false, suppress: null, faults: true, table: Cosmos),
                RetrieveById("Retrieve of a missing row", Plain, () => new ColumnSet("new_name"), faults: true),
                Execute("Retrieve of a missing elastic row by key", id => new RetrieveRequest
                {
                    Target = new EntityReference(Cosmos, CosmosKey(id)), ColumnSet = new ColumnSet("pb_name"),
                }, faults: true, table: Cosmos),
                Execute("Update of a missing row", id => new UpdateRequest { Target = new Entity(Plain, id) { ["new_name"] = "f6b" } }, faults: true),
                DeleteById("Delete of a missing row", Plain, faults: true),
                Execute("Delete of a missing elastic row by key", id => new DeleteRequest { Target = new EntityReference(Cosmos, CosmosKey(id)) },
                    faults: true, table: Cosmos),
                Upsert("create-only Upsert on the elastic table", id => new Entity(Cosmos, id) { ["pb_name"] = "f6b door", [Pid] = Partition },
                    createOnly: true, suppress: null, faults: true, table: Cosmos),
                Upsert("create-only Upsert on the elastic table with an invalid column value", id => new Entity(Cosmos, id) { ["new_whole"] = "x" },
                    createOnly: true, suppress: null, faults: true, table: Cosmos),
                Upsert("create-only Upsert of a stored standard row", id => new Entity(Plain, id) { ["new_name"] = "f6b door" }, createOnly: true,
                    suppress: null, faults: true, arrange: PlainRowAsync),
                Execute("Retrieve with UnMaskedData", id => new RetrieveRequest
                {
                    Target = new EntityReference(Plain, id), ColumnSet = new ColumnSet("new_name"), [UnmaskedData.Parameter] = true,
                }, faults: true, arrange: PlainRowAsync),
                Execute("Retrieve with UnMaskedData false", id => new RetrieveRequest
                {
                    Target = new EntityReference(Plain, id), ColumnSet = new ColumnSet("new_name"), [UnmaskedData.Parameter] = false,
                }, faults: false, arrange: PlainRowAsync),
                Execute("Retrieve with partitionId on a standard table", id => new RetrieveRequest
                {
                    Target = new EntityReference(Plain, id), ColumnSet = new ColumnSet("new_name"), ["partitionId"] = "p",
                }, faults: false, arrange: PlainRowAsync),
                Query("query of an unknown table", _ => new QueryModel { Root = new EntityNode { EntityName = NoSuch, AllColumns = true } }, faults: true),

                Execute("non-member: Create", id => new CreateRequest { Target = new Entity(Plain, id) { ["new_name"] = "f6b door" } }, faults: true,
                    who: Who.NonMember),
                RetrieveById("non-member: Retrieve", Plain, () => new ColumnSet("new_name"), faults: true, arrange: PlainRowAsync, who: Who.NonMember),
                Execute("non-member: Update", id => new UpdateRequest { Target = new Entity(Plain, id) { ["new_count"] = 3 } }, faults: true,
                    arrange: PlainRowAsync, who: Who.NonMember),
                Upsert("non-member: Upsert", PlainTarget, createOnly: false, suppress: null, faults: true, who: Who.NonMember),
                DeleteById("non-member: Delete", Plain, faults: true, arrange: PlainRowAsync, who: Who.NonMember),
                Execute("non-member: Retrieve by key", id => new RetrieveRequest
                {
                    Target = new EntityReference(Cosmos, CosmosKey(id)) { Id = id }, ColumnSet = new ColumnSet("pb_name"),
                }, faults: true, table: Cosmos, arrange: CosmosRowAsync, who: Who.NonMember),
                Execute("non-member: Update by key", id => new UpdateRequest
                {
                    Target = new Entity(Cosmos, CosmosKey(id)) { Id = id, ["new_whole"] = 2 },
                }, faults: true, table: Cosmos, arrange: CosmosRowAsync, who: Who.NonMember),
                Execute("non-member: Delete by key", id => new DeleteRequest { Target = new EntityReference(Cosmos, CosmosKey(id)) }, faults: true,
                    table: Cosmos, arrange: CosmosRowAsync, who: Who.NonMember),
                Query("non-member: query", id => ById(Plain, PlainId, id, false, "new_name"), faults: true, arrange: PlainRowAsync, who: Who.NonMember),
                Execute("non-member: Create with an invalid column value", id => new CreateRequest
                {
                    Target = new Entity(Plain, id) { ["new_count"] = "x" },
                }, faults: true, who: Who.NonMember),
                Execute("non-member: Create of an unknown table", id => new CreateRequest { Target = new Entity(NoSuch, id) }, faults: true,
                    who: Who.NonMember),
                RetrieveById("non-member: Retrieve of an unknown table", NoSuch, () => new ColumnSet("new_name"), faults: true, who: Who.NonMember),
                Execute("non-member: Retrieve with UnMaskedData", id => new RetrieveRequest
                {
                    Target = new EntityReference(Plain, id), ColumnSet = new ColumnSet("new_name"), [UnmaskedData.Parameter] = true,
                }, faults: true, arrange: PlainRowAsync, who: Who.NonMember),
                Execute("non-member: Update without Target", _ => new UpdateRequest(), faults: true, who: Who.NonMember),
                DeleteById("non-member: Delete of an unknown table", NoSuch, faults: true, who: Who.NonMember),
                Upsert("non-member: create-only Upsert on the elastic table", id => new Entity(Cosmos, id) { ["pb_name"] = "f6b door", [Pid] = Partition },
                    createOnly: true, suppress: null, faults: true, table: Cosmos, who: Who.NonMember),
                Upsert("non-member: Upsert with an invalid column value", id => new Entity(Plain, id) { ["new_count"] = "x" }, createOnly: false,
                    suppress: null, faults: true, who: Who.NonMember),
                Query("non-member: query of an unknown table", _ => new QueryModel { Root = new EntityNode { EntityName = NoSuch, AllColumns = true } },
                    faults: true, who: Who.NonMember),

                Execute("change set: Create on the elastic table", id => new CreateRequest
                {
                    Target = new Entity(Cosmos, id) { ["pb_name"] = "f6b door cosmos", [Pid] = Partition },
                }, faults: true, table: Cosmos, who: Who.ChangeSet),
                Execute("change set: Update by key on the elastic table", id => new UpdateRequest
                {
                    Target = new Entity(Cosmos, CosmosKey(id)) { Id = id, ["new_whole"] = 2 },
                }, faults: true, table: Cosmos, arrange: CosmosRowAsync, who: Who.ChangeSet),
                Execute("change set: Delete by key on the elastic table", id => new DeleteRequest
                {
                    Target = new EntityReference(Cosmos, CosmosKey(id)) { Id = id },
                }, faults: true, table: Cosmos, arrange: CosmosRowAsync, who: Who.ChangeSet),
                Upsert("change set: Upsert on the elastic table", id => new Entity(Cosmos, id) { ["pb_name"] = "f6b door", [Pid] = Partition },
                    createOnly: false, suppress: null, faults: true, table: Cosmos, who: Who.ChangeSet),
                Execute("change set: Create on the elastic table with an invalid column value", id => new CreateRequest
                {
                    Target = new Entity(Cosmos, id) { ["new_whole"] = "x", [Pid] = Partition },
                }, faults: true, table: Cosmos, who: Who.ChangeSet),
                Execute("change set: Create on a standard table, rolled back", id => new CreateRequest
                {
                    Target = new Entity(Plain, id) { ["new_name"] = "f6b door change set" },
                }, faults: false, who: Who.ChangeSet),
                DeleteById("change set: Delete of a solution row that does not exist", "solution", faults: true, who: Who.ChangeSet),
            ], differences, counter, receiver);
            await ForgetRegistrationsAsync(kit, dumpSteps, []);

            // ---- steps -----------------------------------------------------------------------------------------------------------
            var setType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, SetAttributeType);
            types.Add(setType);
            var editorType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, OutputEditorType);
            types.Add(editorType);
            var stepSteps = new List<Guid>
            {
                await PluginTestHelper.RegisterStepAsync(kit.Admin, setType, "Create", Plain, 20, config: "new_text=f6b set at 20 on Create"),
                await PluginTestHelper.RegisterStepAsync(kit.Admin, setType, "Update", Plain, 20, config: "new_text=f6b set at 20 on Update"),
                await PluginTestHelper.RegisterStepAsync(kit.Admin, editorType, "Retrieve", Plain, 40, config: "new_text=f6b set at 40"),
                await PluginTestHelper.RegisterStepAsync(kit.Admin, editorType, "RetrieveMultiple", Plain, 40, config: "new_text=f6b set at 40"),
            };
            steps.AddRange(stepSteps);
            registry.Invalidate();
            var fetch = $"<fetch><entity name='{Plain}'><attribute name='new_name'/><attribute name='new_count'/>"
                        + "<link-entity name='account' from='accountid' to='new_accountid' alias='acc' link-type='outer'><attribute name='name'/></link-entity>"
                        + "<filter><condition attribute='" + PlainId + "' operator='eq' value='{0}'/></filter></entity></fetch>";
            await CompareAsync(kit, "steps", [
                Execute("Create", id => new CreateRequest
                {
                    Target = new Entity(Plain) { [PlainId] = id, ["new_name"] = "f6b door step", ["new_accountid"] = new EntityReference("account", Account) },
                }, faults: false),
                Upsert("Upsert, creating", PlainTarget, createOnly: false, suppress: null, faults: false),
                Upsert("Upsert, updating", id => new Entity(Plain, id) { ["new_count"] = 3 }, createOnly: false, suppress: null, faults: false,
                    arrange: PlainRowAsync),
                Upsert("create-only Upsert, creating", PlainTarget, createOnly: true, suppress: null, faults: false),
                Execute("Update", id => new UpdateRequest { Target = new Entity(Plain, id) { ["new_count"] = 4 } }, faults: false, arrange: PlainRowAsync),
                RetrieveById("Retrieve by id with columns", Plain, () => new ColumnSet("new_name", "new_count", "versionnumber"), faults: false,
                    arrange: PlainRowAsync),
                Query("query with columns", id => ById(Plain, PlainId, id, false, "new_name", "new_count"), faults: false, arrange: PlainRowAsync),
                Query("query by id with $select and $expand", id => parser.ParseSingle(store.GetTable(Plain)!,
                    new QueryCollection(new Dictionary<string, StringValues>
                    {
                        ["$select"] = "new_name,new_count", ["$expand"] = "new_accountid($select=name)",
                    }), id), faults: false, arrange: PlainRowAsync),
                Query("query with $select, $filter and $expand", id => Parse(Plain, ("$select", "new_name,new_count"),
                    ("$filter", $"{PlainId} eq {id}"), ("$expand", "new_accountid($select=name)")), faults: false, arrange: PlainRowAsync),
                Query("FetchXML with a link", id => parser.ParseFetchXml(store.GetTable(Plain)!,
                    new QueryCollection(new Dictionary<string, StringValues> { ["fetchXml"] = string.Format(CultureInfo.InvariantCulture, fetch, id) })),
                    faults: false, arrange: PlainRowAsync),
            ], differences, counter);
            await ForgetRegistrationsAsync(kit, stepSteps, []);
            var replace = await PluginTestHelper.RegisterStepAsync(kit.Admin, editorType, "Retrieve", Plain, 40, config: "replace:marker");
            steps.Add(replace);
            registry.Invalidate();
            await CompareAsync(kit, "steps", [
                RetrieveById("Retrieve by id, the step replaces the record", Plain, () => new ColumnSet("new_name", "new_count"), faults: false,
                    arrange: PlainRowAsync),
                Execute("Retrieve by request, the step replaces the record", id => new RetrieveRequest
                {
                    Target = new EntityReference(Plain, id), ColumnSet = new ColumnSet("new_name"),
                }, faults: false, arrange: PlainRowAsync),
            ], differences, counter);
        }
        finally
        {
            options.WebhookAllowAnyPort = allowAnyPort;
            await CleanAsync();
        }

        await LockedAsync(differences);
        differences.ToString().Should().BeEmpty("the model door answers as the SDK members");
    }

    /// <summary>
    /// The migration lock as <c>MigrationLockTests</c> arranges it, on a database of its own: a queued run loaded into the host's lock.
    /// Each case runs through the host's own organization service (with the lock) as the administrator, through the SDK member and
    /// through the door, and both must give the same answer or fault and the same Target after the call.
    /// </summary>
    private async Task LockedAsync(StringBuilder differences)
    {
        await using var app = fx.WithOwnDatabase(_ => { });
        var runs = new MigrationRunStore(app.Services.GetRequiredService<IDbConnectionFactory>());
        var run = new MigrationRunRow(Guid.NewGuid(), null, "/data/import/locked.xrmpkg", MigrationRunStates.Queued, 0, "{}", null, null,
            Guid.Empty, DateTime.UtcNow, null, null, null);
        await runs.CreateRunAsync(run, default);
        await app.Services.GetRequiredService<MigrationLock>().LoadAsync(runs, default);
        var accessor = app.Services.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", fx.AdminObjectId.ToString())], "test")),
        };
        try
        {
            var cases = new[]
            {
                Execute("locked: Create", id => new CreateRequest { Target = new Entity("account", id) { ["name"] = "f6b locked" } }, faults: true),
                Execute("locked: Create with an invalid column value", id => new CreateRequest { Target = new Entity("account", id) { ["name"] = 5 } }, faults: true),
                Execute("locked: Create without Target", _ => new CreateRequest(), faults: true),
                Execute("locked: Update", id => new UpdateRequest { Target = new Entity("account", id) { ["name"] = "f6b locked" } }, faults: true),
                Upsert("locked: Upsert", id => new Entity("account", id) { ["name"] = "f6b locked" }, createOnly: false, suppress: null, faults: true),
                Upsert("locked: create-only Upsert", id => new Entity("account", id) { ["name"] = "f6b locked" }, createOnly: true, suppress: null, faults: true),
                DeleteById("locked: Delete by id", "account", faults: true),
                Execute("locked: Delete by request", id => new DeleteRequest { Target = new EntityReference("account", id) }, faults: true),
                RetrieveById("locked: Retrieve of a missing row", "account", () => new ColumnSet("name"), faults: true),
                Execute("locked: Retrieve by request of a missing row", id => new RetrieveRequest
                {
                    Target = new EntityReference("account", id), ColumnSet = new ColumnSet("name"),
                }, faults: true),
                Query("locked: query", id => ById("account", "accountid", id, false, "name"), faults: false),
            };
            foreach (var c in cases)
            {
                var id = Fixed(548);
                async Task<string> RunLockedAsync(bool door)
                {
                    using var scope = app.Services.CreateScope();
                    var service = scope.ServiceProvider.GetRequiredService<OrganizationService>();
                    var side = door ? c.Door(id) : c.Sdk(id);
                    var text = new StringBuilder();
                    try
                    {
                        text.Append(CoreDump.ValueText("answer", Model(await side.Run(service)), fixedDates: true));
                    }
                    catch (Exception ex)
                    {
                        text.Append("fault: ").Append(FaultText(Unwrap(ex))).Append('\n');
                    }
                    text.Append(CoreDump.ValueText("target after the call", Model(side.Target), fixedDates: true));
                    return text.ToString().Replace(id.ToString("D"), "{row}", StringComparison.Ordinal).Replace(run.RunId.ToString(), "{run}", StringComparison.Ordinal);
                }
                var sdk = await RunLockedAsync(door: false);
                var doorText = await RunLockedAsync(door: true);
                output.WriteLine($"=== locked: {c.Name} ===\n{sdk}");
                if (sdk.StartsWith("fault: ", StringComparison.Ordinal) != c.Faults)
                    differences.Append("=== ").Append(c.Name).Append(" ===\nthe SDK run ").Append(c.Faults ? "answers" : "faults")
                        .Append(", against the case's arrangement:\n").Append(sdk);
                if (sdk != doorText)
                    differences.Append("=== ").Append(c.Name).Append(" ===\n--- SDK member\n").Append(sdk).Append("--- model door\n").Append(doorText);
            }
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    // ==== Door_takes_only_its_messages =============================================================================================

    /// <summary>
    /// The door takes Create, Retrieve, Update, Upsert, Delete, Associate, Disassociate, RetrieveEntityChanges, CreateMultiple,
    /// UpdateMultiple, UpsertMultiple, DeleteMultiple, AddUserToRecordTeam, RemoveUserFromRecordTeam, AddPrivilegesRole,
    /// RemovePrivilegeRole, AddToQueue, RemoveFromQueue, RouteTo, AddPrincipalToQueue, PickFromQueue, ReleaseToQueue, RetrieveUserQueues,
    /// SendEmail, ExecuteWorkflow, InitializeFileBlocksUpload, UploadBlock, CommitFileBlocksUpload, InitializeFileBlocksDownload,
    /// DownloadBlock, CalculateRollupField, ExecuteCosmosSqlQuery, PublishDuplicateRule, UnpublishDuplicateRule, RetrieveDuplicates,
    /// BulkDetectDuplicates, RetrieveAuditDetails, RetrieveRecordChangeHistory, RetrieveAttributeChangeHistory, DeleteRecordChangeHistory,
    /// DeleteAuditData, RetrievePrincipalAccess, RetrieveSharedPrincipalsAndAccess, GrantAccess, ModifyAccess and RevokeAccess (S.2f6c4a,
    /// Decision 3), WhoAmI, RetrieveUserPrivileges, RetrieveAppComponents, InitializeFrom and LocalTimeFromUtcTime (S.2f6c4b, Decision 3),
    /// and the names of the custom API catalog (names compared ordinal); any other name, <c>whoAmI</c> among them, is refused with a
    /// <see cref="NotSupportedException"/>, and nothing is written (S.2f6c4b, Decision 8).
    /// </summary>
    [Fact]
    public async Task Door_takes_only_its_messages()
    {
        await using var kit = await StartAsync(fx);
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var id = Fixed(590);
        Task CleanAsync() => StepsAsync(() => ForgetRegistrationsAsync(kit, steps, types), () => ForgetRowsAsync(kit, [id]));
        await CleanAsync();
        try
        {
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, DumpType);
            types.Add(dumpType);
            foreach (var message in new[] { "Create", "RetrieveMultiple" })
                steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, Plain, 10, config: TestEntities.PipeLog2));
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            var service = TestServices.NewOrganizationService(kit.Services, fx.AdminObjectId);
            var dumpsBefore = await DumpIdsAsync(kit);
            foreach (var name in new[] { "Assign", "whoAmI", "RetrieveMultiple", "create", "createMultiple" })
            {
                var request = new ModelRequest { Name = name, Parameters = { ["Target"] = new ModelRecord(Plain, id) { ["new_name"] = "f6b door refused" } } };
                var call = () => service.ExecuteAsync(request);
                (await call.Should().ThrowExactlyAsync<NotSupportedException>(name)).Which.Message.Should()
                    .Be($"The model door of the organization service does not take '{name}' yet: use the SDK member.");
            }
            (await DumpIdsAsync(kit)).Should().BeEquivalentTo(dumpsBefore, "no step ran");
            (await TestSql.CountAsync(kit.ConnectionString, $"SELECT COUNT(*) FROM data.{Plain} WHERE {PlainId} = @id", ("@id", id)))
                .Should().Be(0, "nothing is written");
        }
        finally
        {
            await CleanAsync();
        }
    }

    // ==== Door_names_no_sdk_type ===================================================================================================

    // The rules of SdkUsageTests.UsesSdk (tests/Xrmd.Repository.Tests, internal to that project, so copied): a using directive of an SDK
    // namespace, or a member of one named fully qualified, outside comments and string and character literals.
    private const string SdkNamespace = @"(?:Microsoft\.(?:Xrm|Crm)\.Sdk|Microsoft\.PowerPlatform\.Dataverse)";
    private static readonly Regex SdkUsing = new(
        @"^\s*(?:global\s+)?using\s+(?:static\s+)?(?:@?\w+\s*=\s*)?(?:global::)?" + SdkNamespace + @"\b", RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private static readonly Regex SdkQualifiedName = new(@"\b" + SdkNamespace + @"\.[A-Z]", RegexOptions.CultureInvariant);

    /// <summary>
    /// <paramref name="text"/> with every comment and every string and character literal blanked out (line breaks kept); a <c>//</c>
    /// inside a literal is not a comment. A copy of <c>SdkUsageTests.WithoutComments</c>.
    /// </summary>
    private static string WithoutComments(string text)
    {
        var result = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
            }
            else if (c == '/' && next == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? text.Length : end + 2;
                Blank(result, text, i, end);
                i = end;
            }
            else if (c == '"')
            {
                var start = i;
                var quotes = 0;
                while (i + quotes < text.Length && text[i + quotes] == '"') quotes++;
                if (quotes >= 3)
                {
                    var end = text.IndexOf(new string('"', quotes), i + quotes, StringComparison.Ordinal);
                    i = end < 0 ? text.Length : end + quotes;
                }
                else
                {
                    var verbatim = false;
                    for (var k = i - 1; k >= 0 && text[k] is '$' or '@'; k--) verbatim |= text[k] == '@';
                    i++;
                    while (i < text.Length)
                    {
                        if (verbatim && text[i] == '"' && i + 1 < text.Length && text[i + 1] == '"') { i += 2; continue; }
                        if (!verbatim && text[i] == '\\') { i += 2; continue; }
                        if (text[i] == '"' || !verbatim && text[i] == '\n') { i++; break; }
                        i++;
                    }
                    i = Math.Min(i, text.Length);
                }
                Blank(result, text, start, i);
            }
            else if (c == '\'')
            {
                var start = i++;
                while (i < text.Length && text[i] != '\'' && text[i] != '\n') i += text[i] == '\\' ? 2 : 1;
                i = Math.Min(i + 1, text.Length);
                Blank(result, text, start, i);
            }
            else
            {
                result.Append(c);
                i++;
            }
        }
        return result.ToString();
    }

    private static void Blank(StringBuilder result, string text, int start, int end)
    {
        result.Append(' ');
        foreach (var ch in text.AsSpan(start, end - start)) if (ch == '\n') result.Append('\n');
    }

    /// <summary>The four door members name no SDK type (parameters and return types, generic arguments included), and their file uses no SDK namespace.</summary>
    [Fact]
    public void Door_names_no_sdk_type()
    {
        var members = new[]
        {
            typeof(OrganizationService).GetMethod(nameof(OrganizationService.ExecuteAsync), [typeof(ModelRequest), typeof(CancellationToken)]),
            typeof(OrganizationService).GetMethod(nameof(OrganizationService.UpsertAsync), [typeof(ModelRecord), typeof(bool), typeof(bool?), typeof(CancellationToken)]),
            typeof(OrganizationService).GetMethod(nameof(OrganizationService.RetrieveRecordsAsync), [typeof(QueryModel), typeof(CancellationToken)]),
            typeof(OrganizationService).GetMethod(nameof(OrganizationService.DeleteRecordAsync), [typeof(string), typeof(Guid), typeof(CancellationToken)]),
        };
        members.Should().NotContainNulls("the door has its four members");
        static IEnumerable<Type> Named(Type type) =>
            new[] { type }.Concat(type.IsGenericType ? type.GetGenericArguments().SelectMany(Named) : [])
                .Concat(type.HasElementType ? Named(type.GetElementType()!) : []);
        foreach (var member in members)
            foreach (var type in member!.GetParameters().Select(p => p.ParameterType).Append(member.ReturnType).SelectMany(Named))
                (type.Namespace ?? "").Should().NotStartWith("Microsoft.", $"{member.Name} names {type.FullName}");

        var text = File.ReadAllText(Path.Combine(ElasticEdgeProbeTests.RepositoryRoot(), "src/Xrmd.Core/OrganizationService.cs"));
        var code = WithoutComments(text);
        (SdkUsing.IsMatch(code) || SdkQualifiedName.IsMatch(code)).Should().BeFalse("the door's file uses no SDK namespace");
    }
}
