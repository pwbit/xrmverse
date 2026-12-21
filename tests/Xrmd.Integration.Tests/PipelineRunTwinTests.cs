using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Registration;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Security;
using Xrmd.Workflows;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;
using Record = Xrmd.Model.Records.Record;
using RecordCollection = Xrmd.Model.Records.RecordCollection;
using RecordReference = Xrmd.Model.Records.RecordReference;
using S = Xrmd.Metadata.WorkflowSchema;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pins (S.2i3b2b1, Decision 10) of stage 30 and of the response of the pipeline, written on the code before they move: the
/// answer of every kind of stage 30, with and without a step after it, and the owner of a process definition's activation after the
/// writes of its owner, into <c>tests/fixtures/pipeline-run-twin/</c>. Each case runs through the SDK entry
/// (<see cref="OrganizationService.ExecuteAsync(OrganizationRequest, CancellationToken)"/>) and the model entry
/// (<see cref="OrganizationService.ExecuteAsync(ModelRequest, CancellationToken)"/>, with the model twin of a fresh copy of the same
/// request), printed as the lines <c>sdk:</c> and <c>model:</c>. Every value is printed with its kind; every list is ordered by an
/// ordinal key; ids are masked by role, else <c>{idN}</c> in first-seen order, identity tokens of the dumps by first-seen order per
/// case, dates and row versions masked; log lines are printed with the category the logger provider received. A missing file is written
/// once and the test fails; an existing file is never rewritten. These are twin pins of our own members, not goldens of a stored or
/// wire format.
/// </summary>
[Collection("xrmd")]
public sealed class PipelineRunTwinTests(XrmdFixture fx) : IAsyncLifetime
{
    private const string TwinDirectory = "pipeline-run-twin";
    private const string Pipe = TestEntities.Pipe;
    private const string PipeLog = TestEntities.PipeLog;
    private const string DumpLog = TestEntities.PipeLog2;
    private const string Plugins = "Xrmd.TestPlugins.";
    private const string Echo = Plugins + "CustomApiEchoPlugin";
    private const string WrongType = Plugins + "CustomApiWrongTypePlugin";
    private const int PostOperation = 40;

    private const string CustomAction = "new_prAction", EchoApi = "new_prEchoApi", WrongApi = "new_prWrongApi";

    private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
    private static readonly Regex TokenPattern = new("@obj[0-9a-f]{8}-[0-9]+");
    private static readonly Regex JsonDatePattern = new(@"\\?/Date\(-?[0-9]+([+-][0-9]{4})?\)\\?/");
    private static readonly Regex FormattedDatePattern = new("[0-9]{1,2}/[0-9]{1,2}/[0-9]{4} [0-9]{1,2}:[0-9]{2} [AP]M");
    private static readonly Regex DumpDatePattern = new("DateTime:[^\n]*");
    private static readonly Regex DumpVersionPattern = new("(versionnumber: Int64:)[0-9]+");

    /// <summary>A fixed id of this class: <c>00000000-0000-4000-8000-00000e2d{n:D4}</c>.</summary>
    private static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"00000000-0000-4000-8000-00000e2d{n:D4}"));

    private static readonly Guid TargetId = Fixed(1), SecondId = Fixed(2);
    private static readonly Guid XamlActionId = Fixed(5), OnDemandId = Fixed(6), DefinitionId = Fixed(7), OtherUserId = Fixed(30);
    private static readonly Guid EarlyBoundLoadId = new("6d726700-0000-4000-8000-0000000eb2d1");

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
            DELETE FROM data.{S.Table} WHERE {S.ParentWorkflowId} IN (@a, @b, @c); DELETE FROM data.{S.Table} WHERE {S.WorkflowId} IN (@a, @b, @c);
            """, ("@a", XamlActionId), ("@b", OnDemandId), ("@c", DefinitionId));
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
        OrganizationResponse r => $"{r.GetType().Name} {Text(r.ResponseName)} {{{Attributes(r.Results.Select(x => (x.Key, (object?)x.Value)))}}}",
        ModelResponse r => $"{r.GetType().Name} {Text(r.Name)} {{{Attributes(r.Results.Select(x => (x.Key, x.Value)))}}}",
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
    /// A synchronous stage-40 <c>ContextDumpPlugin</c> step writing into <c>pb_pipe2log</c>, on the message's row and on its filter for
    /// <paramref name="entity"/>; the cached registrations are dropped. Null when it is registered, else why it cannot be (no message
    /// row of that name, or no filter of that message for that table).
    /// </summary>
    private async Task<string?> DumpStepAsync(string message, string? entity)
    {
        // The message's row, by name: a XAML action's message is the row its process made.
        if (await TestSql.ScalarAsync(fx.ConnectionString, "SELECT sdkmessageid FROM data.sdkmessage WHERE name = @name", ("@name", message))
            is not Guid messageId)
            return "no sdkmessage row of its name";
        var filterId = entity is null ? (Guid?)null : SdkMessageCatalog.FilterId(message, entity);
        if (filterId is { } f && Convert.ToInt32(await TestSql.ScalarAsync(fx.ConnectionString,
                "SELECT COUNT(*) FROM data.sdkmessagefilter WHERE sdkmessagefilterid = @id", ("@id", f)), CultureInfo.InvariantCulture) == 0)
            return $"no sdkmessagefilter of {message} for {entity}";
        var type = await TypeAsync("ContextDumpPlugin");
        var step = new Entity("sdkmessageprocessingstep")
        {
            ["name"] = $"{message}:{entity}:{PostOperation}:1",
            ["sdkmessageid"] = new EntityReference("sdkmessage", messageId),
            ["eventhandler"] = new EntityReference("plugintype", type),
            ["plugintypeid"] = new EntityReference("plugintype", type),
            ["stage"] = new OptionSetValue(PostOperation),
            ["mode"] = new OptionSetValue(0),
            ["rank"] = 1,
            ["configuration"] = DumpLog,
        };
        if (filterId is { } filter) step["sdkmessagefilterid"] = new EntityReference("sdkmessagefilter", filter);
        await Admin.CreateAsync(step);
        fx.App.Services.GetRequiredService<StepRegistry>().Invalidate();
        return null;
    }

    /// <summary>Removes every step and image with SQL and drops the cached registrations.</summary>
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
            await SecurityTestHelper.RootBusinessUnitAsync(fx), OtherUserId, userName: "pr other");
        _users.Add(id);
        await SecurityTestHelper.GrantAsync(fx, id, false, [.. tables.Select(t => ("prvRead" + t, DepthMask.Global))]);
        return id;
    }

    /// <summary>The executor's log lines, each with the category the provider received.</summary>
    private sealed class LogProvider : ILoggerProvider
    {
        public List<(string Category, LogLevel Level, string Text)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose() { }

        private sealed class Logger(LogProvider provider, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (provider.Entries) provider.Entries.Add((category, logLevel, formatter(state, exception)));
            }
        }
    }

    /// <summary>
    /// The administrator's organization service as <see cref="TestServices.NewOrganizationService"/> builds it, with the host's custom
    /// API catalog (so that the model entry takes a custom API), its executor logging through <paramref name="factory"/>.
    /// </summary>
    private OrganizationService LoggedService(ILoggerFactory factory)
    {
        var sp = fx.App.Services;
        GitCallerScope.BeginRequest();
        var (ops, executor) = TestServices.NewCore(sp, logger: factory.CreateLogger<PipelineExecutor>());
        var connections = sp.GetRequiredService<IDbConnectionFactory>();
        var importer = TestServices.NewImporter(sp, ops, executor);
        return new OrganizationService(connections,
            new CallerResolver(connections, new TestServices.StubUser(fx.AdminObjectId), sp.GetRequiredService<SecurityCache>()), ops, executor,
            sp.GetRequiredService<MetadataOperations>(), importer, TestServices.NewExporter(sp),
            sp.GetRequiredService<AuditMessages>(), sp.GetRequiredService<FieldSecurity>(), sp.GetRequiredService<AutoNumberMessages>(),
            TestServices.NewUninstaller(sp, ops, importer), TestServices.NewPromoter(sp, ops, importer), sp.GetRequiredService<AccessMessages>(),
            customApis: sp.GetRequiredService<CustomApiRegistry>());
    }

    /// <summary>The results of an answer, one line each, by key.</summary>
    private static void Results(StringBuilder text, Ids ids, IEnumerable<KeyValuePair<string, object?>> results)
    {
        var lines = results.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => "result " + r.Key + ": " + Value(r.Value)).ToList();
        if (lines.Count == 0) text.Append("    results: none\n");
        foreach (var line in lines) text.Append("    ").Append(ids.Mask(line)).Append('\n');
    }

    /// <summary>
    /// The parts of every dump written so far that a step after stage 30 sees of the answer (its <c>PrimaryEntityId</c> and its
    /// <c>OutputParameters</c>), ordered by name, then by those parts with ids and tokens blanked; the dumps are removed.
    /// </summary>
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

    /// <summary>The <c>PrimaryEntityId</c> line and the <c>OutputParameters</c> block of the top level of a dump, dates and versions masked.</summary>
    private static string Seen(string dump)
    {
        var lines = dump.Replace("\r\n", "\n").Split('\n');
        var kept = new StringBuilder();
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("  PrimaryEntityId:", StringComparison.Ordinal)) kept.Append(lines[i]).Append('\n');
            if (!lines[i].StartsWith("  OutputParameters:", StringComparison.Ordinal)) continue;
            kept.Append(lines[i]).Append('\n');
            for (var j = i + 1; j < lines.Length && lines[j].StartsWith("   ", StringComparison.Ordinal); j++) kept.Append(lines[j]).Append('\n');
        }
        return DumpVersionPattern.Replace(DumpDatePattern.Replace(kept.ToString(), "DateTime:{date}"), "$1{rowversion}");
    }

    // ==== (a) the answers of stage 30 ================================================================================================

    /// <summary>A case of pin (a): its label, its rows, its request, and whether the model entry can send it.</summary>
    /// <remarks>
    /// <c>InnerSteps</c>: the messages of its inner executions on <c>pb_pipe</c>, whose stage-40 steps a case gets when no step
    /// can be registered on its own message.
    /// </remarks>
    private sealed record AnswerCase(string Label, Func<Task> Arrange, Func<OrganizationRequest> Request, string StepMessage,
        bool ModelSends = true, string? StepEntity = null, string[]? InnerSteps = null);

    /// <summary>
    /// Runs <paramref name="c"/> through both entries, each after its rows were written: the answer (the SDK response's type, name and
    /// results; the model answer's name, unread state and results), or the fault, then the dumps and the executor's log lines. The rows
    /// the case wrote are removed after each entry.
    /// </summary>
    private async Task AnswerCaseAsync(StringBuilder text, Ids ids, AnswerCase c, string steps)
    {
        text.Append(c.Label).Append(" (").Append(steps).Append(")\n");
        foreach (var model in new[] { false, true })
        {
            ids.NewCase();
            if (model && !c.ModelSends)
            {
                text.Append("  model: n/a\n");
                continue;
            }
            await c.Arrange();
            await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{DumpLog}; DELETE FROM data.asyncoperation");
            var provider = new LogProvider();
            using var factory = LoggerFactory.Create(b => b.AddProvider(provider).SetMinimumLevel(LogLevel.Trace));
            var service = LoggedService(factory);
            try
            {
                if (model)
                {
                    var request = c.Request().ToModel();
                    ModelResponse answer = await service.ExecuteAsync(request);
                    var unread = SdkMirror.For(request) is { } mirror ? (mirror.IsUnread(answer) ? "true" : "false") : "n/a";
                    text.Append("  model: ok name ").Append(Text(answer.Name)).Append(", unread: ").Append(unread).Append('\n');
                    Results(text, ids, answer.Results);
                }
                else
                {
                    var response = await service.ExecuteAsync(c.Request());
                    text.Append("  sdk: ok ").Append(response.GetType().Name).Append(" name ").Append(Text(response.ResponseName)).Append('\n');
                    Results(text, ids, response.Results.Select(r => new KeyValuePair<string, object?>(r.Key, r.Value)));
                }
            }
            catch (Exception ex)
            {
                text.Append("  ").Append(model ? "model" : "sdk").Append(": ").Append(ids.Mask(Failure(ex))).Append('\n');
            }
            await DumpsAsync(text, ids);
            List<(string Category, LogLevel Level, string Text)> entries;
            lock (provider.Entries) entries = [.. provider.Entries.Where(e => e.Category == typeof(PipelineExecutor).FullName)];
            if (entries.Count == 0) text.Append("    log: none\n");
            foreach (var (category, level, line) in entries)
                text.Append("    log: ").Append(category).Append(' ').Append(level.ToString()).Append(' ').Append(ids.Mask(Text(line))).Append('\n');
            await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{Pipe}; DELETE FROM data.{PipeLog}; DELETE FROM data.asyncoperation");
        }
    }

    private Func<Task> Rows(params Guid[] ids) => async () =>
    {
        var admin = Admin;
        foreach (var (id, n) in ids.Select((id, n) => (id, n)))
            await admin.CreateAsync(new Entity(Pipe, id) { ["pb_name"] = "pr row " + I(n), ["pb_count"] = n + 1 });
    };

    private static Func<Task> None() => () => Task.CompletedTask;

    /// <summary>
    /// A new early-bound <c>Xrmd.TestPlugins.EarlyBound.Pipe</c> named <paramref name="name"/>, of the process's one copy of that assembly
    /// (<see cref="PluginAssemblyLoader"/> keys its copies by content).
    /// </summary>
    private Entity EarlyBoundPipe(string name)
    {
        var assembly = fx.App.Services.GetRequiredService<PluginAssemblyLoader>().Load(EarlyBoundLoadId, 0, () => PluginTestHelper.EarlyBoundPluginBytes);
        var pipe = (Entity)Activator.CreateInstance(assembly.GetType("Xrmd.TestPlugins.EarlyBound.Pipe", throwOnError: true)!)!;
        pipe["pb_name"] = name;
        return pipe;
    }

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

    /// <summary>
    /// The provisional action-echo without its own action call and its task: a global XAML action whose output argument
    /// <c>OutText</c> is its input <c>InText</c>, saved and activated with the fixed id; returns its message.
    /// </summary>
    private async Task<string> XamlActionAsync()
    {
        var xaml = WorkflowTestHelper.Without(WorkflowTestHelper.Without(WorkflowFixtures.Xaml("action-echo"), "ActionStep2"), "CreateStep3");
        var row = ActionWebApiTests.Action("pr xaml action", "new_prXamlAction", xaml, S.NoPrimaryEntity) with { Id = XamlActionId };
        await WorkflowTestHelper.ActivateAsync(fx, Admin, row);
        fx.App.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
        return (string)(await TestSql.ScalarAsync(fx.ConnectionString,
            $"SELECT m.name FROM data.{S.Table} w JOIN data.sdkmessage m ON m.sdkmessageid = w.sdkmessageid WHERE w.{S.WorkflowId} = @id",
            ("@id", XamlActionId)))!;
    }

    [Fact]
    public async Task Stage_30_answers_are_todays()
    {
        var ids = new Ids();
        var user = await AdminUserAsync();
        ids.Name(user, "{user}");
        ids.Name(TargetId, "{target}");
        ids.Name(SecondId, "{second}");
        ids.Name(XamlActionId, "{action}");
        ids.Name(OnDemandId, "{process}");
        var admin = Admin;

        // A custom action: a custom sdkmessage with no API and no process.
        await admin.CreateAsync(new Entity("sdkmessage", SdkMessageCatalog.MessageId(CustomAction))
            { ["name"] = CustomAction, ["categoryname"] = "CustomAction" });
        // A custom API whose plug-in echoes each input into the output of the same name plus Out and adds the undeclared Context
        // (with Call, it also calls that message); one whose plug-in sets its declared Integer output Count to a String.
        var apiIds = await CustomApiTestSolution.CreateAsync(admin,
            new TestApi(EchoApi, AllowedStepType: 2, PluginTypeName: Echo,
                Requests: [("pr_text", 10, false, null), ("pr_record", 3, true, Pipe), ("Call", 10, true, null)],
                Responses: [("pr_textOut", 10), ("pr_recordOut", 3), ("pr_countOut", 7)]),
            new TestApi(WrongApi, AllowedStepType: 2, PluginTypeName: WrongType, Requests: [("Text", 10, true, null)], Responses: [("Count", 7)]));
        ids.Name(apiIds[0], "{api}");
        ids.Name(apiIds[1], "{wrongapi}");
        fx.App.Services.GetRequiredService<CustomApiRegistry>().Invalidate();
        var xamlAction = await XamlActionAsync();
        // An on-demand real-time process on pb_pipe that creates a pb_pipelog row.
        await WorkflowTestHelper.ActivateAsync(fx, admin, WorkflowTestHelper.Realtime("pr on demand", LogRow("pr on demand"), Pipe) with
        {
            Id = OnDemandId, OnDemand = true, OwnerId = new RecordReference { LogicalName = "systemuser", Id = user },
        });
        fx.App.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
        fx.App.Services.GetRequiredService<StepRegistry>().Invalidate();

        AnswerCase[] cases =
        [
            new("Create of a pb_pipe row (the core)", None(),
                () => new CreateRequest { Target = new Entity(Pipe, TargetId) { ["pb_name"] = "pr created", ["pb_count"] = 3 } }, StepMessage: "Create", StepEntity: Pipe),
            new("Retrieve of a pb_pipe row (the core)", Rows(TargetId),
                () => new RetrieveRequest { Target = new EntityReference(Pipe, TargetId), ColumnSet = new ColumnSet("pb_name", "pb_count") },
                StepMessage: "Retrieve", StepEntity: Pipe),
            new("A custom action (a custom sdkmessage with no API)", None(),
                () => new OrganizationRequest(CustomAction) { ["pr_text"] = "pr action" }, StepMessage: CustomAction),
            new("A custom API with declared outputs (pr_textOut set, pr_recordOut and pr_countOut unset, Context undeclared)", None(),
                () => new OrganizationRequest(EchoApi) { ["pr_text"] = "pr echo" }, StepMessage: EchoApi),
            new("The custom API with pr_record an early-bound entity, echoed into pr_recordOut", None(),
                () => new OrganizationRequest(EchoApi) { ["pr_text"] = "pr early", ["pr_record"] = EarlyBoundPipe("pr early bound") },
                ModelSends: false, StepMessage: EchoApi),
            new("A custom API whose plug-in sets a wrong-typed output, called directly", None(),
                () => new OrganizationRequest(WrongApi), StepMessage: WrongApi),
            new("The wrong-typed output through a plug-in's nested call (the echo API calls it)", None(),
                () => new OrganizationRequest(EchoApi) { ["pr_text"] = "pr nested", ["Call"] = WrongApi }, StepMessage: EchoApi),
            new("A XAML action with an output argument", None(),
                () => new OrganizationRequest(xamlAction) { ["InText"] = "pr xaml" }, StepMessage: xamlAction),
            new("ExecuteWorkflow of an on-demand real-time process", Rows(TargetId),
                () => new ExecuteWorkflowRequest { WorkflowId = OnDemandId, EntityId = TargetId }, StepMessage: "ExecuteWorkflow"),
            new("Upsert of a standard-table row that creates it", None(),
                () => new UpsertRequest { Target = new Entity(Pipe, TargetId) { ["pb_name"] = "pr upserted" } }, StepMessage: "Upsert", StepEntity: Pipe, InnerSteps: ["Create", "Update"]),
            new("Upsert of a standard-table row that updates it", Rows(TargetId),
                () => new UpsertRequest { Target = new Entity(Pipe, TargetId) { ["pb_name"] = "pr upserted" } }, StepMessage: "Upsert", StepEntity: Pipe, InnerSteps: ["Create", "Update"]),
            new("CreateMultiple of two pb_pipe rows", None(),
                () => new CreateMultipleRequest
                {
                    Targets = new EntityCollection(
                    [
                        new Entity(Pipe, TargetId) { ["pb_name"] = "pr bulk 0" },
                        new Entity(Pipe, SecondId) { ["pb_name"] = "pr bulk 1", ["pb_count"] = 2 },
                    ]) { EntityName = Pipe },
                }, StepMessage: "CreateMultiple", StepEntity: Pipe),
            new("UpsertMultiple of two pb_pipe rows (the first exists)", Rows(TargetId),
                () => new UpsertMultipleRequest
                {
                    Targets = new EntityCollection(
                    [
                        new Entity(Pipe, TargetId) { ["pb_name"] = "pr upsert 0" },
                        new Entity(Pipe, SecondId) { ["pb_name"] = "pr upsert 1", ["pb_count"] = 2 },
                    ]) { EntityName = Pipe },
                }, StepMessage: "UpsertMultiple", StepEntity: Pipe, InnerSteps: ["Create", "Update"]),
        ];

        var text = new StringBuilder();
        foreach (var c in cases)
        {
            await AnswerCaseAsync(text, ids, c, "no step after stage 30");
            if (await DumpStepAsync(c.StepMessage, c.StepEntity) is { } none)
            {
                text.Append(c.Label).Append(" (a stage-40 ContextDumpPlugin step): n/a, ").Append(none).Append('\n');
                if (c.InnerSteps is null) continue;
                foreach (var inner in c.InnerSteps)
                    if (await DumpStepAsync(inner, Pipe) is { } refused)
                        throw new InvalidOperationException($"No step on the inner {inner}: {refused}.");
                await AnswerCaseAsync(text, ids, c, "stage-40 ContextDumpPlugin steps on its inner " + string.Join(" and ", c.InnerSteps));
                await UnregisterAsync();
                continue;
            }
            await AnswerCaseAsync(text, ids, c, "a stage-40 ContextDumpPlugin step");
            await UnregisterAsync();
        }

        AssertTwin("stage-30-answers.txt", text.ToString());
    }

    // ==== (b) the owner writes of a process definition ===============================================================================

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

    /// <summary>One write of pin (b) through one entry: its answer, then the owners.</summary>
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

    [Fact]
    public async Task Definition_owner_writes_are_todays()
    {
        var ids = new Ids();
        var user = await AdminUserAsync();
        ids.Name(user, "{user}");
        ids.Name(DefinitionId, "{definition}");
        var other = await OtherUserAsync("Workflow", "pb_Pipe");
        ids.Name(other, "{other}");
        var admin = Admin;

        var text = new StringBuilder();
        text.Append("A real-time on-demand process definition on pb_pipe, owned by {user}\n");
        try
        {
            foreach (var model in new[] { false, true })
            {
                text.Append("  ").Append(model ? "model" : "sdk").Append(":\n");
                await WorkflowTestHelper.ClearAsync(fx);
                await TestSql.ExecAsync(fx.ConnectionString,
                    $"DELETE FROM data.{S.Table} WHERE {S.ParentWorkflowId} = @id; DELETE FROM data.{S.Table} WHERE {S.WorkflowId} = @id",
                    ("@id", DefinitionId));
                await WorkflowTestHelper.ActivateAsync(fx, admin, WorkflowTestHelper.Realtime("pr definition", LogRow("pr definition"), Pipe) with
                {
                    Id = DefinitionId, OnDemand = true, OwnerId = new RecordReference { LogicalName = "systemuser", Id = user },
                });
                fx.App.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
                text.Append("    activated: ").Append(await OwnersAsync(ids)).Append('\n');

                await WriteAsync(text, ids, "Update of ownerid to {other} while Activated", model,
                    () => new UpdateRequest { Target = new Entity(S.Table, DefinitionId) { ["ownerid"] = new EntityReference("systemuser", other) } });

                await WorkflowTestHelper.DeactivateAsync(admin, DefinitionId);
                fx.App.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
                text.Append("    deactivated: ").Append(await OwnersAsync(ids)).Append('\n');
                await WriteAsync(text, ids, "Update of name while Draft", model,
                    () => new UpdateRequest { Target = new Entity(S.Table, DefinitionId) { [S.Name] = "pr definition renamed" } });

                await WorkflowTestHelper.SetStateAsync(admin, DefinitionId, S.ActivatedState, S.ActivatedStatus);
                fx.App.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
                text.Append("    activated again: ").Append(await OwnersAsync(ids)).Append('\n');
                await WriteAsync(text, ids, "Assign to {user}", model,
                    () => new AssignRequest { Target = new EntityReference(S.Table, DefinitionId), Assignee = new EntityReference("systemuser", user) });
            }
        }
        finally
        {
            await WorkflowTestHelper.ClearAsync(fx);
            await TestSql.ExecAsync(fx.ConnectionString,
                $"DELETE FROM data.{S.Table} WHERE {S.ParentWorkflowId} = @id; DELETE FROM data.{S.Table} WHERE {S.WorkflowId} = @id",
                ("@id", DefinitionId));
        }

        AssertTwin("definition-owners.txt", text.ToString());
    }
}
