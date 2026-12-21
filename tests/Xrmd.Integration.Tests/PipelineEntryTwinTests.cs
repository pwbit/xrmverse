using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Async;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using Xrmd.Workflows;
using ModelResponse = Xrmd.Model.Messages.Response;
using Record = Xrmd.Model.Records.Record;
using RecordCollection = Xrmd.Model.Records.RecordCollection;
using RecordReference = Xrmd.Model.Records.RecordReference;
using S = Xrmd.Metadata.WorkflowSchema;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pins (S.2i3b2b2, Decision 11) of the entries of the pipeline, written on the code before the run moves onto the model: the
/// answer or the fault of each entry check and of <c>SetState</c>, the first fault when two apply, the parent's view across a nested
/// call, the nested and inner runs, then the stage-40 output edits and the owner of a process definition's activation, into
/// <c>tests/fixtures/pipeline-entry-twin/</c>. Each case runs through the SDK entry
/// (<see cref="OrganizationServiceSdk.ExecuteAsync(OrganizationService, OrganizationRequest, CancellationToken)"/>) and the model entry
/// (<see cref="OrganizationService.ExecuteAsync(Xrmd.Model.Messages.Request, CancellationToken)"/>, with the model twin of a fresh copy
/// of the same request), printed as the lines <c>sdk:</c> and <c>model:</c>, and where named through a plug-in's nested call
/// (<c>nested:</c>, the outer request through the SDK entry). Every value is printed with its kind; every list is ordered by an ordinal
/// key; ids are masked by role, else <c>{idN}</c> in first-seen order, identity tokens of the dumps by first-seen order per case, dates
/// and row versions masked; log lines are printed with the category the logger provider received. A missing file is written once and
/// the test fails; an existing file is never rewritten. These are twin pins of our own members, not goldens of a stored or wire format.
/// </summary>
[Collection("xrmd")]
public sealed class PipelineEntryTwinTests(XrmdFixture fx) : IAsyncLifetime
{
    private const string TwinDirectory = "pipeline-entry-twin";
    private const string Pipe = TestEntities.Pipe;
    private const string PipeLog = TestEntities.PipeLog;
    private const string DumpLog = TestEntities.PipeLog2;
    private const string Plugins = "Xrmd.TestPlugins.";
    private const int PreValidation = 10;
    private const int PreOperation = 20;
    private const int PostOperation = 40;
    private const int Sync = 0;
    private const int Async = 1;

    private const string CustomAction = "new_peAction", EchoApi = "new_peEchoApi", Unknown = "new_peNope", Refused = "Book";

    private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
    private static readonly Regex TokenPattern = new("@obj[0-9a-f]{8}-[0-9]+");
    private static readonly Regex JsonDatePattern = new(@"\\?/Date\(-?[0-9]+([+-][0-9]{4})?\)\\?/");
    private static readonly Regex FormattedDatePattern = new("[0-9]{1,2}/[0-9]{1,2}/[0-9]{4} [0-9]{1,2}:[0-9]{2} [AP]M");
    private static readonly Regex DumpDatePattern = new("DateTime:[^\n]*");
    private static readonly Regex DumpVersionPattern = new("(versionnumber: Int64:)[0-9]+");
    private static readonly Regex RowVersionPattern = new("(RowVersion: String:)\"[0-9]+\"");

    /// <summary>A fixed id of this class: <c>00000000-0000-4000-8000-00000e2e{n:D4}</c>.</summary>
    private static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"00000000-0000-4000-8000-00000e2e{n:D4}"));

    private static readonly Guid TargetId = Fixed(1), SecondId = Fixed(2), AccountId = Fixed(3), DeliveryId = Fixed(4);
    private static readonly Guid DefinitionId = Fixed(7), OtherUserId = Fixed(30);
    private static readonly Guid EarlyBoundLoadId = new("6d726700-0000-4000-8000-0000000eb2e1");

    private OrganizationService Admin => SecurityTestHelper.ServiceFor(fx, fx.AdminObjectId);

    private Guid _assemblyId;
    private readonly Dictionary<string, Guid> _types = new(StringComparer.Ordinal);
    private readonly List<Guid> _users = [];

    public async Task InitializeAsync()
    {
        await TestEntities.EnsurePipeAsync(fx.App.Services.GetRequiredService<IMetadataStore>());
        await fx.App.Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
        await CleanAsync();
        _assemblyId = await PluginTestHelper.EnsureAssemblyAsync(Admin, PluginTestHelper.TestPluginBytes);
    }

    public async Task DisposeAsync()
    {
        await CleanAsync();
        foreach (var user in _users)
            await TestSql.ExecAsync(fx.ConnectionString, "DELETE FROM data.systemuser WHERE systemuserid = @id", ("@id", user));
        SecurityTestHelper.Cache(fx).Invalidate();
    }

    /// <summary>Removes what this class registers and writes: steps, types, APIs, messages, processes, jobs and its rows.</summary>
    private async Task CleanAsync()
    {
        await WorkflowTestHelper.ClearAsync(fx);
        await PluginTestHelper.ClearAsync(fx);
        await TestSql.ExecAsync(fx.ConnectionString, $"""
            DELETE FROM data.{Pipe}; DELETE FROM data.{PipeLog}; DELETE FROM data.{DumpLog}; DELETE FROM data.asyncoperation;
            DELETE FROM data.{S.Table} WHERE {S.ParentWorkflowId} = @d; DELETE FROM data.{S.Table} WHERE {S.WorkflowId} = @d;
            """, ("@d", DefinitionId));
        fx.App.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
        _types.Clear();
    }

    private static void AssertTwin(string name, string text) => CoreDump.AssertGolden(name, text, TwinDirectory);

    private static string I(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Text(string? value) => value is null ? "null" : "String " + CoreDump.Quote(value);

    /// <summary>A value with its CLR type name and its invariant text; records, references and collections with their parts.</summary>
    private static string Value(object? value) => value switch
    {
        null => "null",
        string s => Text(s),
        Guid g => "Guid " + g.ToString("D"),
        int i => "Int32 " + I(i),
        long l => "Int64 " + I(l),
        bool b => "Boolean " + (b ? "True" : "False"),
        DateTime => "DateTime {date}",
        Guid[] list => "Guid[] [" + string.Join(", ", list.Select(g => g.ToString("D"))) + "]",
        EntityReference r => $"{r.GetType().Name}({r.LogicalName}) {r.Id:D}",
        Entity e => $"{e.GetType().Name}({e.LogicalName}) {e.Id:D} {{{Attributes(e.Attributes.Select(a => (a.Key, (object?)a.Value)))}}}",
        EntityCollection c => $"{c.GetType().Name}({c.EntityName ?? "null"})[{I(c.Entities.Count)}] [{string.Join(", ", c.Entities.Select(Value))}]",
        OptionSetValue o => $"{o.GetType().Name} {I(o.Value)}",
        Money m => $"{m.GetType().Name} {m.Value.ToString(CultureInfo.InvariantCulture)}",
        RecordReference r => $"{r.GetType().Name}({r.LogicalName}) {r.Id:D}",
        Record r => $"{r.GetType().Name}({r.LogicalName}) {r.Id:D} {{{Attributes(r.Attributes.Select(a => (a.Key, a.Value)))}}}",
        RecordCollection c => $"{c.GetType().Name}({c.EntityName ?? "null"})[{I(c.Records.Count)}] [{string.Join(", ", c.Records.Select(Value))}]",
        Array a => $"{a.GetType().Name}[{I(a.Length)}] [{string.Join(", ", a.Cast<object?>().Select(Value))}]",
        _ => value.GetType().Name + " " + CoreDump.Quote(Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""),
    };

    private static string Attributes(IEnumerable<(string Key, object? Value)> attributes) => string.Join(", ", attributes
        .OrderBy(a => a.Key, StringComparer.Ordinal)
        .Select(a => a.Key + ": " + (a.Key == "versionnumber" ? "{rowversion}" : Value(a.Value))));

    /// <summary>The outcome of a failed call: a fault (status, code, message) or another exception (type, message).</summary>
    private static string Failure(Exception ex) => ex switch
    {
        XrmdFaultException fault => string.Create(CultureInfo.InvariantCulture,
            $"fault {fault.HttpStatus} 0x{fault.ErrorCode:X8} {Text(fault.Message)}"),
        _ => $"exception {ex.GetType().FullName} {Text(ex.Message)}",
    };

    /// <summary>
    /// The ids of one pin, by role; any other id is numbered in first-seen order over the pin. The identity tokens of the dumps are
    /// numbered per case (<see cref="NewCase"/>). Dates are masked.
    /// </summary>
    private sealed class Ids
    {
        private readonly Dictionary<Guid, string> _roles = new();
        private readonly Dictionary<string, string> _tokens = new(StringComparer.Ordinal);
        private int _next;

        public void Name(Guid id, string role) => _roles[id] = role;

        public void NewCase() => _tokens.Clear();

        public string Mask(string text)
        {
            text = TokenPattern.Replace(text, m =>
            {
                if (!_tokens.TryGetValue(m.Value, out var n)) _tokens[m.Value] = n = "@" + I(_tokens.Count + 1);
                return n;
            });
            text = JsonDatePattern.Replace(text, "{date}");
            text = FormattedDatePattern.Replace(text, "{date}");
            return GuidPattern.Replace(text, m =>
            {
                var id = Guid.Parse(m.Value);
                if (id == Guid.Empty) return "{empty}";
                if (!_roles.TryGetValue(id, out var role)) _roles[id] = role = "{id" + I(++_next) + "}";
                return role;
            });
        }
    }

    private async Task<Guid> TypeAsync(string plugin)
    {
        if (!_types.TryGetValue(plugin, out var id))
            _types[plugin] = id = await PluginTestHelper.RegisterTypeAsync(Admin, _assemblyId, Plugins + plugin);
        return id;
    }

    /// <summary>
    /// A step of <paramref name="plugin"/> on the message row of <paramref name="message"/> (by name: a custom API's or a custom
    /// action's row is its own) and, with <paramref name="entity"/>, on its filter for that table; the cached registrations are dropped.
    /// </summary>
    private async Task StepAsync(string plugin, string message, string? entity, int stage, string? config, int mode = Sync, int rank = 1)
    {
        var messageId = (Guid)(await TestSql.ScalarAsync(fx.ConnectionString, "SELECT sdkmessageid FROM data.sdkmessage WHERE name = @name",
            ("@name", message)))!;
        var type = await TypeAsync(plugin);
        var step = new Entity("sdkmessageprocessingstep")
        {
            ["name"] = $"{message}:{entity}:{stage}:{rank}",
            ["sdkmessageid"] = new EntityReference("sdkmessage", messageId),
            ["eventhandler"] = new EntityReference("plugintype", type),
            ["plugintypeid"] = new EntityReference("plugintype", type),
            ["stage"] = new OptionSetValue(stage),
            ["mode"] = new OptionSetValue(mode),
            ["rank"] = rank,
        };
        if (entity is not null) step["sdkmessagefilterid"] = new EntityReference("sdkmessagefilter", SdkMessageCatalog.FilterId(message, entity));
        if (config is not null) step["configuration"] = config;
        await Admin.CreateAsync(step);
        fx.App.Services.GetRequiredService<StepRegistry>().Invalidate();
    }

    /// <summary>A <c>ContextDumpPlugin</c> step writing into <c>pb_pipe2log</c>.</summary>
    private Task DumpAsync(string message, string? entity, int stage, int rank = 1) =>
        StepAsync("ContextDumpPlugin", message, entity, stage, DumpLog, rank: rank);

    /// <summary>Removes every step and image with SQL and drops the cached registrations (a Delete would run the steps of Delete).</summary>
    private async Task UnregisterAsync()
    {
        await TestSql.ExecAsync(fx.ConnectionString,
            "DELETE FROM data.sdkmessageprocessingstepimage; DELETE FROM data.sdkmessageprocessingstep;");
        fx.App.Services.GetRequiredService<StepRegistry>().Invalidate();
    }

    private async Task<Guid> AdminUserAsync() =>
        (Guid)(await TestSql.ScalarAsync(fx.ConnectionString, "SELECT systemuserid FROM data.systemuser WHERE azureactivedirectoryobjectid = @oid",
            ("@oid", fx.AdminObjectId)))!;

    /// <summary>Another user of the root business unit, with a fixed id and name.</summary>
    private async Task<Guid> OtherUserAsync(params string[] tables)
    {
        var id = await SecurityTestHelper.CreateUserAsync(fx.ConnectionString, SecurityTestHelper.Cache(fx),
            await SecurityTestHelper.RootBusinessUnitAsync(fx), OtherUserId, userName: "pe other");
        _users.Add(id);
        await SecurityTestHelper.GrantAsync(fx, id, false, [.. tables.Select(t => ("prvRead" + t, DepthMask.Global))]);
        return id;
    }

    private async Task SetOrganizationAuditAsync(bool enabled)
    {
        var organization = (Guid)(await TestSql.ScalarAsync(fx.ConnectionString, "SELECT organizationid FROM data.organization"))!;
        await Admin.UpdateAsync(new Entity("organization", organization) { ["isauditenabled"] = enabled });
    }

    private AsyncOperationWorker NewWorker() =>
        new(fx.App.Services, fx.App.Services.GetRequiredService<AsyncOperationQueue>(),
            Options.Create(new PipelineOptions
            {
                AsyncPollInterval = TimeSpan.FromMilliseconds(100),
                AsyncRetryDelay = TimeSpan.FromMilliseconds(100),
                AsyncMaxRetries = 1,
            }));

    /// <summary>The results of an answer, one line each, by key.</summary>
    private static void Results(StringBuilder text, Ids ids, IEnumerable<KeyValuePair<string, object?>> results)
    {
        var lines = results.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => "result " + r.Key + ": " + Value(r.Value)).ToList();
        if (lines.Count == 0) text.Append("    results: none\n");
        foreach (var line in lines) text.Append("    ").Append(ids.Mask(line)).Append('\n');
    }

    /// <summary>The keys of a dump this pin keeps (with, for <c>InputParameters</c> and <c>SharedVariables</c>, what is under them).</summary>
    private static readonly HashSet<string> DumpKeys = new(StringComparer.Ordinal)
    {
        "Context", "Depth", "InputParameters", "MessageName", "ParentContext", "PrimaryEntityName", "SharedVariables", "Stage",
    };

    private static readonly HashSet<string> DumpBlocks = new(StringComparer.Ordinal) { "InputParameters", "SharedVariables" };

    /// <summary>
    /// The parts of a dump this pin reads, at every level of its <c>ParentContext</c> chain: the message, stage, depth, primary entity,
    /// <c>InputParameters</c> and <c>SharedVariables</c>; dates and versions masked.
    /// </summary>
    private static string Seen(string dump)
    {
        var kept = new StringBuilder();
        var blockIndent = -1;
        foreach (var line in dump.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.Length == 0 || line.StartsWith("Seq:", StringComparison.Ordinal)) continue;
            var indent = line.Length - line.TrimStart(' ').Length;
            if (blockIndent >= 0 && indent > blockIndent)
            {
                kept.Append(line).Append('\n');
                continue;
            }
            blockIndent = -1;
            var key = line.TrimStart(' ').Split(':')[0];
            if (!DumpKeys.Contains(key)) continue;
            kept.Append(line).Append('\n');
            if (DumpBlocks.Contains(key)) blockIndent = indent;
        }
        var text = DumpDatePattern.Replace(kept.ToString(), "DateTime:{date}");
        return RowVersionPattern.Replace(DumpVersionPattern.Replace(text, "$1{rowversion}"), "$1{rowversion}");
    }

    /// <summary>Every dump written so far, ordered by name, then by its text with ids and tokens blanked; the dumps are removed.</summary>
    private async Task DumpsAsync(StringBuilder text, Ids ids)
    {
        var rows = new List<(string Name, string Data, string Key)>();
        foreach (var row in await TestSql.RowsAsync(fx.ConnectionString, $"SELECT pb_name, pb_data FROM data.{DumpLog}"))
        {
            var name = (string)row[0]!;
            var data = Seen(row[1] as string ?? "");
            rows.Add((name, data, name + "\n" + TokenPattern.Replace(GuidPattern.Replace(data, "{g}"), "@o")));
        }
        await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{DumpLog}");
        rows.Sort((x, y) => StringComparer.Ordinal.Compare(x.Key, y.Key));
        if (rows.Count == 0) text.Append("    dumps: none\n");
        foreach (var (name, data, _) in rows)
        {
            text.Append("    --- dump ").Append(name).Append(" ---\n");
            foreach (var line in ids.Mask(data).TrimEnd('\n').Split('\n')) text.Append("    ").Append(line).Append('\n');
        }
    }

    /// <summary>The <c>pb_pipe</c> rows (name, count, data, state and status) and the <c>pb_pipelog</c> rows, ordered by their text.</summary>
    private async Task StoredAsync(StringBuilder text, Ids ids)
    {
        // Ordered by their text with the ids blanked before any id is numbered, so the numbering does not follow the database's order.
        var raw = new List<string>();
        foreach (var r in await TestSql.RowsAsync(fx.ConnectionString,
                     $"SELECT {Pipe}id, pb_name, pb_count, pb_data, statecode, statuscode FROM data.{Pipe}"))
            raw.Add($"row {Pipe}: pb_name {Value(r[1] as string)}, pb_count {Number(r[2])}, pb_data {Value(r[3] as string)}, " +
                    $"statecode {Number(r[4])}, statuscode {Number(r[5])}, id {Value(r[0])}");
        foreach (var r in await TestSql.RowsAsync(fx.ConnectionString, $"SELECT pb_name, pb_data FROM data.{PipeLog}"))
            raw.Add($"row {PipeLog}: pb_name {Value(r[0] as string)}, pb_data {Value(r[1] as string)}");
        var lines = raw.OrderBy(line => GuidPattern.Replace(line, "{g}"), StringComparer.Ordinal).Select(ids.Mask).ToList();
        if (lines.Count == 0) text.Append("    rows: none\n");
        foreach (var line in lines) text.Append("    ").Append(line).Append('\n');
    }

    private static string Number(object? value) => value is null or DBNull ? "null" : "Int32 " + I(Convert.ToInt64(value, CultureInfo.InvariantCulture));

    /// <summary>The actions of the audit rows of <paramref name="id"/>, in their order.</summary>
    private async Task AuditAsync(StringBuilder text, Guid id, string role)
    {
        var rows = await TestSql.RowsAsync(fx.ConnectionString, "SELECT action FROM data.audit WHERE objectid = @id ORDER BY createdon", ("@id", id));
        text.Append("    audit ").Append(role).Append(": ")
            .Append(rows.Count == 0 ? "none" : string.Join(", ", rows.Select(r => Number(r[0])))).Append('\n');
    }

    /// <summary>Runs every queued job, then prints each job (its state, status and message, ordered by its masked text) and removes them.</summary>
    private async Task JobsAsync(StringBuilder text, Ids ids)
    {
        var worker = NewWorker();
        while (await worker.RunOnceAsync(default)) { }
        var rows = await TestSql.RowsAsync(fx.ConnectionString, "SELECT name, statecode, statuscode, message FROM data.asyncoperation");
        var lines = rows.Select(r => ids.Mask($"job: name {Text(r[0] as string)}, statecode {Number(r[1])}, statuscode {Number(r[2])}, " +
                $"message {Text(r[3] as string)}"))
            .Order(StringComparer.Ordinal).ToList();
        if (lines.Count == 0) text.Append("    jobs: none\n");
        foreach (var line in lines) text.Append("    ").Append(line).Append('\n');
        await TestSql.ExecAsync(fx.ConnectionString, "DELETE FROM data.asyncoperation");
    }

    /// <summary>A case: its label, its rows and steps, its request, whether the model entry can send it, what it shows after the call, and
    /// the steps and outer request of its nested variant (a plug-in issues the request).</summary>
    private sealed record EntryCase(string Label, Func<Task> Arrange, Func<OrganizationRequest>? Request, bool ModelSends = true,
        Func<StringBuilder, Ids, Task>? Show = null, Func<Task>? Nested = null, Func<OrganizationRequest>? NestedRequest = null);

    /// <summary>
    /// Runs <paramref name="c"/> through the SDK entry, the model entry and its nested variant, each after its rows and steps were
    /// written: the answer (the SDK response's type, name and results; the model answer's name, unread state and results) or the fault,
    /// then what the case shows, the dumps and the executor's log lines. The rows and steps are removed after each.
    /// </summary>
    private async Task CaseAsync(StringBuilder text, Ids ids, EntryCase c)
    {
        text.Append(c.Label).Append('\n');
        foreach (var entry in new[] { "sdk", "model", "nested" })
        {
            ids.NewCase();
            if (entry == "nested" && c.Nested is null) continue;
            if (entry != "nested" && c.Request is null) continue;
            if (entry == "model" && !c.ModelSends)
            {
                text.Append("  model: n/a\n");
                continue;
            }
            await (entry == "nested" ? c.Nested! : c.Arrange)();
            await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{DumpLog}; DELETE FROM data.asyncoperation");
            var provider = new TwinHarness.LogProvider();
            var service = TwinHarness.LoggedService(fx, provider);
            try
            {
                if (entry == "model")
                {
                    var request = c.Request!().ToModel();
                    ModelResponse answer = await service.ExecuteAsync(request);
                    var unread = SdkMirror.For(request) is { } mirror ? (mirror.IsUnread(answer) ? "true" : "false") : "n/a";
                    text.Append("  model: ok name ").Append(Text(answer.Name)).Append(", unread: ").Append(unread).Append('\n');
                    Results(text, ids, answer.Results);
                }
                else
                {
                    var response = await service.ExecuteAsync(entry == "nested" ? c.NestedRequest!() : c.Request!());
                    text.Append("  ").Append(entry).Append(": ok ").Append(response.GetType().Name).Append(" name ")
                        .Append(Text(response.ResponseName)).Append('\n');
                    Results(text, ids, response.Results.Select(r => new KeyValuePair<string, object?>(r.Key, r.Value)));
                }
            }
            catch (Exception ex)
            {
                text.Append("  ").Append(entry).Append(": ").Append(ids.Mask(Failure(ex))).Append('\n');
            }
            if (c.Show is not null) await c.Show(text, ids);
            await DumpsAsync(text, ids);
            List<(string Category, LogLevel Level, string Text)> entries;
            lock (provider.Entries) entries = [.. provider.Entries.Where(e => e.Category == typeof(PipelineExecutor).FullName)];
            if (entries.Count == 0) text.Append("    log: none\n");
            foreach (var (category, level, line) in entries)
                text.Append("    log: ").Append(category).Append(' ').Append(level.ToString()).Append(' ').Append(ids.Mask(Text(line))).Append('\n');
            await UnregisterAsync();
            await TestSql.ExecAsync(fx.ConnectionString,
                $"DELETE FROM data.{Pipe}; DELETE FROM data.{PipeLog}; DELETE FROM data.{DumpLog}; DELETE FROM data.asyncoperation");
        }
    }

    private Task RowAsync(Guid id, string name) => Admin.CreateAsync(new Entity(Pipe, id) { ["pb_name"] = name, ["pb_count"] = 1 });

    /// <summary>An outer Create of a <c>pb_pipe</c> row, whose stage-20 steps issue the nested request.</summary>
    private static Func<OrganizationRequest> OuterCreate(string name) =>
        () => new CreateRequest { Target = new Entity(Pipe, TargetId) { ["pb_name"] = name } };

    private static SetStateRequest SetState(string table, Guid id, int state, int status) => new()
    {
        EntityMoniker = new EntityReference(table, id), State = new OptionSetValue(state), Status = new OptionSetValue(status),
    };

    // ==== (a) the entries ============================================================================================================

    [Fact]
    public async Task Entries_are_todays()
    {
        var ids = new Ids();
        var user = await AdminUserAsync();
        ids.Name(user, "{user}");
        ids.Name(TargetId, "{target}");
        ids.Name(SecondId, "{second}");
        ids.Name(AccountId, "{account}");
        ids.Name(DeliveryId, "{delivery}");
        var admin = Admin;
        // A custom action (a custom sdkmessage with no API and no process): the nested request of the parent's-view cases.
        await admin.CreateAsync(new Entity("sdkmessage", SdkMessageCatalog.MessageId(CustomAction))
            { ["name"] = CustomAction, ["categoryname"] = "CustomAction" });

        Func<StringBuilder, Ids, Task> stored = StoredAsync;
        EntryCase[] cases =
        [
            new("SetState of a pb_pipe row with Status 2 (a stage-20 ContextDumpPlugin step on Update)",
                async () => { await RowAsync(TargetId, "pe state"); await DumpAsync("Update", Pipe, PreOperation); },
                () => SetState(Pipe, TargetId, 1, 2),
                Show: async (text, i) => { await StoredAsync(text, i); await AuditAsync(text, TargetId, "{target}"); }),
            new("SetState of a pb_pipe row with Status -1 (a stage-20 ContextDumpPlugin step on Update)",
                async () => { await RowAsync(TargetId, "pe state"); await DumpAsync("Update", Pipe, PreOperation); },
                () => SetState(Pipe, TargetId, 1, -1),
                Show: async (text, i) => { await StoredAsync(text, i); await AuditAsync(text, TargetId, "{target}"); }),
            new("SetState of an account (audited) with Status 2",
                async () =>
                {
                    await TestSql.ExecAsync(fx.ConnectionString, "DELETE FROM data.audit WHERE objectid = @id", ("@id", AccountId));
                    await Admin.CreateAsync(new Entity("account", AccountId) { ["name"] = "pe account" });
                },
                () => SetState("account", AccountId, 1, 2),
                Show: async (text, i) =>
                {
                    var row = await TestSql.RowsAsync(fx.ConnectionString, "SELECT statecode, statuscode FROM data.account WHERE accountid = @id",
                        ("@id", AccountId));
                    text.Append("    account: statecode ").Append(Number(row[0][0])).Append(", statuscode ").Append(Number(row[0][1])).Append('\n');
                    await AuditAsync(text, AccountId, "{account}");
                    await Admin.DeleteAsync("account", AccountId);
                    await TestSql.ExecAsync(fx.ConnectionString, "DELETE FROM data.audit WHERE objectid = @id", ("@id", AccountId));
                }),
            new("SetState without EntityMoniker", () => RowAsync(TargetId, "pe state"),
                () => new OrganizationRequest("SetState") { ["State"] = new OptionSetValue(1), ["Status"] = new OptionSetValue(2) },
                Show: stored,
                Nested: async () => await StepAsync("TryExecutePlugin", "Create", Pipe, PreValidation, "SetState"),
                NestedRequest: OuterCreate("pe nested set state")),
            new("SetState with a State of another type (Int32)", () => RowAsync(TargetId, "pe state"),
                () => new OrganizationRequest("SetState")
                {
                    ["EntityMoniker"] = new EntityReference(Pipe, TargetId), ["State"] = 1, ["Status"] = new OptionSetValue(2),
                },
                Show: stored),
            new($"The refused activity message {Refused}", () => Task.CompletedTask, () => new OrganizationRequest(Refused), Show: stored,
                Nested: () => StepAsync("TryExecutePlugin", "Create", Pipe, PreValidation, Refused),
                NestedRequest: OuterCreate("pe nested refused")),
            new($"The unknown message {Unknown}", () => Task.CompletedTask, () => new OrganizationRequest(Unknown), Show: stored,
                Nested: () => StepAsync("TryExecutePlugin", "Create", Pipe, PreValidation, Unknown),
                NestedRequest: OuterCreate("pe nested unknown")),
            new("A CreateMultiple issued by a stage-10 TryBulkPlugin step on Create", () => Task.CompletedTask, null, Show: stored,
                Nested: () => StepAsync("TryBulkPlugin", "Create", Pipe, PreValidation, $"CreateMultiple|{Pipe}|pb_name"),
                NestedRequest: OuterCreate("pe nested bulk")),
            new("An Update with a stage-40 UpdateSelfPlugin step on Update (past the depth limit)",
                async () => { await RowAsync(TargetId, "pe self"); await StepAsync("UpdateSelfPlugin", "Update", Pipe, PostOperation, null); },
                () => new UpdateRequest { Target = new Entity(Pipe, TargetId) { ["pb_name"] = "pe self updated" } }, Show: stored),
            new("A Create whose stage-20 SharedVariablePlugin step sets the reserved shared variable, then creates a pb_pipelog row",
                () => StepAsync("SharedVariablePlugin", "Create", Pipe, PreOperation,
                    $"setandcreate|{MailSchema.MailboxDeliveryVariable}|{DeliveryId:D}|{PipeLog}"),
                OuterCreate("pe reserved"), Show: stored),
            new("Two faults at once: a CreateMultiple issued past the depth limit (stage-10 TryBulkPlugin, asynchronous stage-40 UpdateSelfPlugin on Update)",
                async () =>
                {
                    await RowAsync(TargetId, "pe deep");
                    await StepAsync("TryBulkPlugin", "Update", Pipe, PreValidation, $"CreateMultiple|{Pipe}|pb_name");
                    await StepAsync("UpdateSelfPlugin", "Update", Pipe, PostOperation, null, Async);
                },
                () => new UpdateRequest { Target = new Entity(Pipe, TargetId) { ["pb_name"] = "pe deep updated" } },
                Show: async (text, i) => { await JobsAsync(text, i); await StoredAsync(text, i); }),
            new("Two faults at once: a SetState without parameters issued past the depth limit (stage-10 TryExecutePlugin, asynchronous stage-40 UpdateSelfPlugin on Update)",
                async () =>
                {
                    await RowAsync(TargetId, "pe deep");
                    await StepAsync("TryExecutePlugin", "Update", Pipe, PreValidation, "SetState");
                    await StepAsync("UpdateSelfPlugin", "Update", Pipe, PostOperation, null, Async);
                },
                () => new UpdateRequest { Target = new Entity(Pipe, TargetId) { ["pb_name"] = "pe deep updated" } },
                Show: async (text, i) => { await JobsAsync(text, i); await StoredAsync(text, i); }),
            new("The parent's view across a nested call: stage-20 steps on Create set pb_name, call the custom action (whose stage-20 step sets a ParentContext shared variable), then dump",
                async () =>
                {
                    await StepAsync("ContextDumpPlugin", "Create", Pipe, PreOperation, "-|pb_name=pe set by the step", rank: 1);
                    await StepAsync("TryExecutePlugin", "Create", Pipe, PreOperation, CustomAction, rank: 2);
                    await DumpAsync("Create", Pipe, PreOperation, rank: 3);
                    await StepAsync("SharedVariablePlugin", CustomAction, null, PreOperation, "setparent|pe_nested|from the nested call", rank: 1);
                    await DumpAsync(CustomAction, null, PreOperation, rank: 2);
                },
                OuterCreate("pe created"), Show: stored),
            new("The parent's view across a failing nested call: as above at stage 10, the custom action's stage-20 ThrowPlugin step fails after it",
                async () =>
                {
                    await StepAsync("ContextDumpPlugin", "Create", Pipe, PreValidation, "-|pb_name=pe set by the step", rank: 1);
                    await StepAsync("TryExecutePlugin", "Create", Pipe, PreValidation, CustomAction, rank: 2);
                    await DumpAsync("Create", Pipe, PreValidation, rank: 3);
                    await StepAsync("SharedVariablePlugin", CustomAction, null, PreOperation, "setparent|pe_nested|from the nested call", rank: 1);
                    await StepAsync("ThrowPlugin", CustomAction, null, PreOperation, "invalid:pe nested call failed", rank: 2);
                },
                OuterCreate("pe created"), Show: stored),
            new("A request on the plug-in's own InputParameters (ForwardInputsPlugin at stages 20 and 40 of Create)",
                async () =>
                {
                    await StepAsync("ForwardInputsPlugin", "Create", Pipe, PreOperation, PipeLog);
                    await StepAsync("ForwardInputsPlugin", "Create", Pipe, PostOperation, PipeLog);
                },
                () => new CreateRequest { Target = new Entity(Pipe) { ["pb_name"] = "pe forwarded" } }, Show: stored),
            new("The inner runs of an Upsert that creates (stage-20 ContextDumpPlugin steps on Create and Update)",
                async () => { await DumpAsync("Create", Pipe, PreOperation); await DumpAsync("Update", Pipe, PreOperation); },
                () => new UpsertRequest { Target = new Entity(Pipe, TargetId) { ["pb_name"] = "pe upserted" } }, Show: stored),
            new("The inner runs of an Upsert that updates (stage-20 ContextDumpPlugin steps on Create and Update)",
                async () => { await RowAsync(TargetId, "pe row"); await DumpAsync("Create", Pipe, PreOperation); await DumpAsync("Update", Pipe, PreOperation); },
                () => new UpsertRequest { Target = new Entity(Pipe, TargetId) { ["pb_name"] = "pe upserted" } }, Show: stored),
            new("The inner runs of a CreateMultiple of two rows (a stage-20 ContextDumpPlugin step on Create)",
                () => DumpAsync("Create", Pipe, PreOperation),
                () => new CreateMultipleRequest
                {
                    Targets = new EntityCollection(
                    [
                        new Entity(Pipe, TargetId) { ["pb_name"] = "pe bulk 0" },
                        new Entity(Pipe, SecondId) { ["pb_name"] = "pe bulk 1", ["pb_count"] = 2 },
                    ]) { EntityName = Pipe },
                }, Show: stored),
            new("The Delete of an email with an attachment: the core's cascade Delete (a stage-20 ContextDumpPlugin step on its Delete)",
                async () =>
                {
                    var email = await Admin.CreateAsync(new Entity("email") { ["subject"] = "pe email" });
                    ids.Name(email, "{email}");
                    var attachment = await Admin.CreateAsync(new Entity("activitymimeattachment")
                    {
                        ["objectid"] = new EntityReference("email", email), ["filename"] = "pe.txt", ["mimetype"] = "text/plain",
                        ["body"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("pe attachment")),
                    });
                    ids.Name(attachment, "{attachment}");
                    _email = email;
                    await DumpAsync("Delete", "activitymimeattachment", PreOperation);
                },
                () => new DeleteRequest { Target = new EntityReference("email", _email) },
                Show: async (text, i) =>
                {
                    var left = await TestSql.ScalarAsync(fx.ConnectionString, "SELECT COUNT(*) FROM data.activitymimeattachment WHERE objectid = @id",
                        ("@id", _email));
                    text.Append("    attachments left: ").Append(Number(left)).Append('\n');
                }),
        ];

        var text = new StringBuilder();
        await SetOrganizationAuditAsync(true);
        try
        {
            foreach (var c in cases) await CaseAsync(text, ids, c);
        }
        finally
        {
            await SetOrganizationAuditAsync(false);
        }

        AssertTwin("entries.txt", text.ToString());
    }

    private Guid _email;

    // ==== (b) the stage-40 outputs and the owner negatives ===========================================================================

    /// <summary>The provisional create step of <c>realtime-create-update.xaml</c> alone, made to create a <c>pb_pipelog</c> row named <paramref name="marker"/>.</summary>
    private static string LogRow(string marker)
    {
        var xaml = WorkflowTestHelper.Without(WorkflowFixtures.Xaml("realtime-create-update"), "UpdateStep2");
        xaml = WorkflowTestHelper.Remove(xaml, "<mxswa:GetEntityProperty [^>]*/>");
        xaml = WorkflowTestHelper.Remove(xaml, "<mxswa:SetEntityProperty Attribute=\"(description|regardingobjectid)\"[^>]*/>");
        xaml = WorkflowTestHelper.Replace(xaml, "New Entity(&quot;task&quot;)", $"New Entity(&quot;{PipeLog}&quot;)");
        xaml = WorkflowTestHelper.Replace(xaml, "EntityName=\"task\"", $"EntityName=\"{PipeLog}\"");
        xaml = WorkflowTestHelper.Replace(xaml, "Attribute=\"subject\"", "Attribute=\"pb_name\"");
        return WorkflowTestHelper.Replace(xaml, "\"Call the new customer\"", $"\"{marker}\"");
    }

    /// <summary>The owner of the definition and of its activation (<c>none</c> when it has none), by role.</summary>
    private async Task<string> OwnersAsync(Ids ids)
    {
        var definition = await TestSql.ScalarAsync(fx.ConnectionString,
            $"SELECT ownerid FROM data.{S.Table} WHERE {S.WorkflowId} = @id", ("@id", DefinitionId));
        var activations = await TestSql.RowsAsync(fx.ConnectionString,
            $"SELECT ownerid FROM data.{S.Table} WHERE {S.ParentWorkflowId} = @id AND {S.TypeColumn} = {(int)S.Type.Activation}", ("@id", DefinitionId));
        var activation = activations.Count == 0 ? "none" : string.Join(", ", activations.Select(r => Value(r[0])).Order(StringComparer.Ordinal));
        return ids.Mask($"definition owner {Value(definition)}, activation owner {activation}");
    }

    /// <summary>One write through one entry: its answer, then the owners.</summary>
    private async Task WriteAsync(StringBuilder text, Ids ids, string label, bool model, Func<OrganizationRequest> request)
    {
        var admin = Admin;
        string answer;
        try
        {
            if (model)
            {
                var response = await admin.ExecuteAsync(request().ToModel());
                answer = "ok name " + Text(response.Name);
            }
            else
            {
                var response = await admin.ExecuteAsync(request());
                answer = "ok " + response.GetType().Name + " name " + Text(response.ResponseName);
            }
        }
        catch (Exception ex)
        {
            answer = Failure(ex);
        }
        text.Append("    ").Append(label).Append(": ").Append(ids.Mask(answer)).Append('\n');
        text.Append("      ").Append(await OwnersAsync(ids)).Append('\n');
    }

    /// <summary>A real-time on-demand definition on <c>pb_pipe</c> with the fixed id, owned by <paramref name="owner"/>, activated.</summary>
    private async Task ActivatedDefinitionAsync(Guid owner)
    {
        await WorkflowTestHelper.ClearAsync(fx);
        await TestSql.ExecAsync(fx.ConnectionString,
            $"DELETE FROM data.{S.Table} WHERE {S.ParentWorkflowId} = @id; DELETE FROM data.{S.Table} WHERE {S.WorkflowId} = @id",
            ("@id", DefinitionId));
        await WorkflowTestHelper.ActivateAsync(fx, Admin, WorkflowTestHelper.Realtime("pe definition", LogRow("pe definition"), Pipe) with
        {
            Id = DefinitionId, OnDemand = true, OwnerId = new RecordReference { LogicalName = "systemuser", Id = owner },
        });
        fx.App.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
    }

    [Fact]
    public async Task Stage_40_outputs_and_owner_negatives_are_todays()
    {
        var ids = new Ids();
        var user = await AdminUserAsync();
        ids.Name(user, "{user}");
        ids.Name(TargetId, "{target}");
        ids.Name(DefinitionId, "{definition}");
        var admin = Admin;

        // A custom API whose plug-in echoes Text into TextOut and Record into RecordOut, leaves Count unset and adds the undeclared
        // Context.
        var apiIds = await CustomApiTestSolution.CreateAsync(admin,
            new TestApi(EchoApi, AllowedStepType: 2, PluginTypeName: Plugins + "CustomApiEchoPlugin",
                Requests: [("Text", 10, false, null), ("Record", 3, true, Pipe)],
                Responses: [("TextOut", 10), ("RecordOut", 3), ("Count", 7)]));
        ids.Name(apiIds[0], "{api}");
        fx.App.Services.GetRequiredService<CustomApiRegistry>().Invalidate();
        // A custom action, whose answer nobody reads after stage 30.
        await admin.CreateAsync(new Entity("sdkmessage", SdkMessageCatalog.MessageId(CustomAction))
            { ["name"] = CustomAction, ["categoryname"] = "CustomAction" });

        Func<Task> outputSteps = async () =>
        {
            await StepAsync("CustomApiEchoPlugin", EchoApi, null, PostOperation, "output:!", rank: 1);
            await StepAsync("BridgeProbePlugin", EchoApi, null, PostOperation, "output|pe_extra=string:added", rank: 2);
        };
        EntryCase[] cases =
        [
            new("The custom API with stage-40 steps: CustomApiEchoPlugin appends to TextOut and rewrites Context, BridgeProbePlugin adds pe_extra",
                outputSteps, () => new OrganizationRequest(EchoApi) { ["Text"] = "pe echo" }),
            new("The same with Record an early-bound entity, echoed into RecordOut",
                outputSteps, () => new OrganizationRequest(EchoApi)
                {
                    ["Text"] = "pe early", ["Record"] = TwinHarness.EarlyBoundPipe(fx, EarlyBoundLoadId, "pe early bound"),
                }, ModelSends: false),
            new("A Retrieve with stage-40 steps: OutputEditorPlugin sets pb_name on BusinessEntity, BridgeProbePlugin adds pe_extra",
                async () =>
                {
                    await RowAsync(TargetId, "pe row");
                    await StepAsync("OutputEditorPlugin", "Retrieve", Pipe, PostOperation, "pb_name=pe edited", rank: 1);
                    await StepAsync("BridgeProbePlugin", "Retrieve", Pipe, PostOperation, "output|pe_extra=string:added", rank: 2);
                },
                () => new RetrieveRequest { Target = new EntityReference(Pipe, TargetId), ColumnSet = new ColumnSet("pb_name", "pb_count") }),
            new("A custom action with no step after stage 30 (an answer nobody reads)", () => Task.CompletedTask,
                () => new OrganizationRequest(CustomAction) { ["pe_text"] = "pe action" }),
        ];

        var text = new StringBuilder();
        foreach (var c in cases) await CaseAsync(text, ids, c);

        var other = await OtherUserAsync("Workflow", "pb_Pipe");
        ids.Name(other, "{other}");
        text.Append("A real-time on-demand process definition on pb_pipe, owned by {user}\n");
        try
        {
            foreach (var model in new[] { false, true })
            {
                text.Append("  ").Append(model ? "model" : "sdk").Append(":\n");
                await ActivatedDefinitionAsync(user);
                text.Append("    activated: ").Append(await OwnersAsync(ids)).Append('\n');
                await WriteAsync(text, ids, "Update of description while Activated", model,
                    () => new UpdateRequest { Target = new Entity(S.Table, DefinitionId) { ["description"] = "pe described" } });
                await WriteAsync(text, ids, "Update of ownerid to its current owner {user} while Activated", model,
                    () => new UpdateRequest { Target = new Entity(S.Table, DefinitionId) { ["ownerid"] = new EntityReference("systemuser", user) } });

                await WorkflowTestHelper.DeactivateAsync(admin, DefinitionId);
                fx.App.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
                text.Append("    deactivated: ").Append(await OwnersAsync(ids)).Append('\n');
                await WriteAsync(text, ids, "Update of ownerid to {other} while Draft", model,
                    () => new UpdateRequest { Target = new Entity(S.Table, DefinitionId) { ["ownerid"] = new EntityReference("systemuser", other) } });
                await WriteAsync(text, ids, "SetState to Activated", model,
                    () => SetState(S.Table, DefinitionId, S.ActivatedState, S.ActivatedStatus));
                fx.App.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
                if (!model) continue;
                // The model door does not take SetState: the Draft definition is activated through the SDK entry.
                await WorkflowTestHelper.SetStateAsync(admin, DefinitionId, S.ActivatedState, S.ActivatedStatus);
                fx.App.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
                text.Append("    activated through the SDK entry: ").Append(await OwnersAsync(ids)).Append('\n');
            }
        }
        finally
        {
            await WorkflowTestHelper.ClearAsync(fx);
            await TestSql.ExecAsync(fx.ConnectionString,
                $"DELETE FROM data.{S.Table} WHERE {S.ParentWorkflowId} = @id; DELETE FROM data.{S.Table} WHERE {S.WorkflowId} = @id",
                ("@id", DefinitionId));
        }

        AssertTwin("outputs-and-owners.txt", text.ToString());
    }
}
