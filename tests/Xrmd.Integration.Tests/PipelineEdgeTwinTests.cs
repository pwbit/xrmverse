using System.Globalization;
using FluentAssertions;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Async;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Registration;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Security;
using Xrmd.Workflows;
using ModelResponse = Xrmd.Model.Messages.Response;
using RecordReference = Xrmd.Model.Records.RecordReference;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pins (S.2i3b2a, Decision 10) of three paths of the pipeline engine, written on the code before they move: the images every
/// kind of step sees, the held window of a custom API seen from the steps, queued steps and webhooks of a nested request, and the record
/// owner a real-time workflow of scope User is matched on, into <c>tests/fixtures/pipeline-edge-twin/</c>. Each case runs through the SDK
/// entry (<see cref="OrganizationService.ExecuteAsync(OrganizationRequest, CancellationToken)"/>) and the model entry
/// (<see cref="OrganizationService.ExecuteAsync(Xrmd.Model.Messages.Request, CancellationToken)"/>, with the model twin of a fresh copy of
/// the same request), printed as the lines <c>sdk:</c> and <c>model:</c>. Every value is printed with its kind; every list is ordered by
/// an ordinal key; ids are masked by role (<c>{target}</c>, <c>{user}</c>, <c>{other}</c>, <c>{api}</c>, <c>{job}</c>, else
/// <c>{idN}</c> in first-seen order), identity tokens of the dumps by first-seen order per case, dates and row versions masked; log lines
/// are printed with the category the logger provider received. A missing file is written once and the test fails; an existing file is
/// never rewritten. These are twin pins of our own members, not goldens of a stored or wire format.
/// </summary>
[Collection("xrmd")]
public sealed class PipelineEdgeTwinTests(XrmdFixture fx) : IAsyncLifetime
{
    private const string TwinDirectory = "pipeline-edge-twin";
    private const string Pipe = TestEntities.Pipe;
    private const string PipeLog = TestEntities.PipeLog;
    private const string DumpLog = TestEntities.PipeLog2;
    private const string Plugins = "Xrmd.TestPlugins.";
    private const string Echo = Plugins + "CustomApiEchoPlugin";
    private const int PreOperation = 20;
    private const int PostOperation = 40;
    private const int Sync = 0;
    private const int Async = 1;
    private const int PreImage = 0, PostImage = 1, BothImages = 2;

    private const string WindowApi = "new_peWindowApi", InnerApi = "new_peInnerApi";

    private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
    private static readonly Regex TokenPattern = new("@obj[0-9a-f]{8}-[0-9]+");
    private static readonly Regex JsonDatePattern = new(@"\\?/Date\(-?[0-9]+([+-][0-9]{4})?\)\\?/");
    private static readonly Regex RowVersionPattern = new("\"RowVersion\":\"[0-9]+\"");
    private static readonly Regex FormattedDatePattern = new("[0-9]{1,2}/[0-9]{1,2}/[0-9]{4} [0-9]{1,2}:[0-9]{2} [AP]M");
    private static readonly Regex VersionNumberPattern = new("\\{\"key\":\"versionnumber\",\"value\":[0-9]+\\}");

    /// <summary>A fixed id of this class: <c>00000000-0000-4000-8000-00000e2c{n:D4}</c>.</summary>
    private static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"00000000-0000-4000-8000-00000e2c{n:D4}"));

    private static readonly Guid TargetId = Fixed(1), SecondId = Fixed(2), CreatedId = Fixed(3), CreatedSecondId = Fixed(4);
    private static readonly Guid EarlyBoundLoadId = new("6d726700-0000-4000-8000-0000000eb2c1");

    private OrganizationService Admin => SecurityTestHelper.ServiceFor(fx, fx.AdminObjectId);
    private PipelineOptions HostOptions => fx.App.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;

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
        HostOptions.WebhookAllowAnyPort = false;
        await CleanAsync();
        foreach (var user in _users)
            await TestSql.ExecAsync(fx.ConnectionString, "DELETE FROM data.systemuser WHERE systemuserid = @id", ("@id", user));
        SecurityTestHelper.Cache(fx).Invalidate();
    }

    /// <summary>Removes what this class registers and writes: steps, types, APIs, endpoints, processes, jobs and its rows.</summary>
    private async Task CleanAsync()
    {
        await WorkflowTestHelper.ClearAsync(fx);
        await PluginTestHelper.ClearAsync(fx);
        await TestSql.ExecAsync(fx.ConnectionString, $"""
            DELETE FROM data.{Pipe}; DELETE FROM data.{PipeLog}; DELETE FROM data.{DumpLog}; DELETE FROM data.asyncoperation;
            DELETE FROM data.serviceendpoint; DELETE FROM meta.serviceendpoint_secret;
            DELETE FROM data.account WHERE name LIKE 'pe %';
            """);
        _types.Clear();
    }

    private static void AssertTwin(string name, string text) => CoreDump.AssertGolden(name, text, TwinDirectory);

    private static string I(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Text(string? value) => value is null ? "null" : "String " + CoreDump.Quote(value);

    /// <summary>A value with its kind and its invariant text.</summary>
    private static string Value(object? value) => value switch
    {
        null => "null",
        string s => Text(s),
        Guid g => "Guid " + g.ToString("D"),
        int i => "Int32 " + I(i),
        bool b => "Boolean " + (b ? "True" : "False"),
        _ => value.GetType().Name + " " + CoreDump.Quote(Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""),
    };

    /// <summary>The outcome of a failed call: a fault (status, code, message) or another exception (type, message).</summary>
    private static string Failure(Exception ex) => ex switch
    {
        XrmdFaultException fault => string.Create(CultureInfo.InvariantCulture,
            $"fault {fault.HttpStatus} 0x{fault.ErrorCode:X8} {Text(fault.Message)}"),
        _ => $"exception {ex.GetType().FullName} {Text(ex.Message)}",
    };

    /// <summary>Runs <paramref name="call"/>: <c>ok</c> and what <paramref name="call"/> returns, or the failure.</summary>
    private static async Task<string> RunAsync(Func<Task<string>> call)
    {
        try
        {
            var answer = await call();
            return answer.Length == 0 ? "ok" : "ok " + answer;
        }
        catch (Exception ex)
        {
            return Failure(ex);
        }
    }

    /// <summary>
    /// The ids of one pin, by role; any other id is numbered in first-seen order over the pin. The identity tokens of the dumps are
    /// numbered per case (<see cref="NewCase"/>). Dates and row versions of a webhook body are masked.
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
            text = RowVersionPattern.Replace(text, "\"RowVersion\":\"{rowversion}\"");
            text = VersionNumberPattern.Replace(text, "{\"key\":\"versionnumber\",\"value\":\"{rowversion}\"}");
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

    /// <summary>A step of <paramref name="plugin"/>; the cached registrations are dropped.</summary>
    private async Task<Guid> StepAsync(string plugin, string message, string? entity, int stage, string? config, int mode = Sync, int rank = 1)
    {
        var step = await PluginTestHelper.RegisterStepAsync(Admin, await TypeAsync(plugin), message, entity, stage, mode, rank, config);
        fx.App.Services.GetRequiredService<StepRegistry>().Invalidate();
        return step;
    }

    /// <summary>A <c>ContextDumpPlugin</c> step writing into <c>pb_pipe2log</c>.</summary>
    private Task<Guid> DumpAsync(string message, string? entity, int stage, int mode = Sync, int rank = 1) =>
        StepAsync("ContextDumpPlugin", message, entity, stage, DumpLog, mode, rank);

    private async Task ImageAsync(Guid step, int type, string alias, string? attributes)
    {
        await PluginTestHelper.RegisterImageAsync(Admin, step, type, alias, attributes);
        fx.App.Services.GetRequiredService<StepRegistry>().Invalidate();
    }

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

    /// <summary>Another user of the root business unit, with a fixed name: an owner and an assignee of the rows of <paramref name="tables"/>.</summary>
    private async Task<Guid> OtherUserAsync(params string[] tables)
    {
        var id = await SecurityTestHelper.CreateUserAsync(fx.ConnectionString, SecurityTestHelper.Cache(fx),
            await SecurityTestHelper.RootBusinessUnitAsync(fx), Fixed(30), userName: "pe other");
        _users.Add(id);
        await SecurityTestHelper.GrantAsync(fx, id, false, [.. tables.Select(t => ("prvRead" + t, DepthMask.Global))]);
        return id;
    }

    private AsyncOperationWorker NewWorker() =>
        new(fx.App.Services, fx.App.Services.GetRequiredService<AsyncOperationQueue>(),
            Options.Create(new PipelineOptions
            {
                AsyncPollInterval = TimeSpan.FromMilliseconds(100),
                AsyncRetryDelay = TimeSpan.FromMilliseconds(100),
                AsyncMaxRetries = 1,
            }));

    /// <summary>Runs every queued job, then prints each job (its state and status, ordered by its masked text) and removes them.</summary>
    private async Task JobsAsync(StringBuilder text, Ids ids)
    {
        var worker = NewWorker();
        while (await worker.RunOnceAsync(default)) { }
        var rows = await TestSql.RowsAsync(fx.ConnectionString, "SELECT asyncoperationid, name, statecode, statuscode, message FROM data.asyncoperation");
        foreach (var row in rows) ids.Name((Guid)row[0]!, "{job}");
        var lines = rows.Select(r => ids.Mask($"job: {{job}} name {Text(r[1] as string)}, statecode Int32 {I(Convert.ToInt32(r[2], CultureInfo.InvariantCulture))}, " +
                $"statuscode Int32 {I(Convert.ToInt32(r[3], CultureInfo.InvariantCulture))}, message {Text(r[4] as string)}"))
            .Order(StringComparer.Ordinal).ToList();
        if (lines.Count == 0) text.Append("    jobs: none\n");
        foreach (var line in lines) text.Append("    ").Append(line).Append('\n');
        await TestSql.ExecAsync(fx.ConnectionString, "DELETE FROM data.asyncoperation");
    }

    /// <summary>
    /// Prints every dump written so far (ordered by name, then by its text with ids and tokens blanked, then by creation order; the
    /// <c>Seq:</c> line removed) and removes them.
    /// </summary>
    private async Task DumpsAsync(StringBuilder text, Ids ids)
    {
        var rows = new List<(string Name, string Data, int Seq, string Key)>();
        foreach (var row in await TestSql.RowsAsync(fx.ConnectionString, $"SELECT pb_name, pb_data FROM data.{DumpLog}"))
        {
            var name = (string)row[0]!;
            var data = (row[1] as string ?? "").Replace("\r\n", "\n");
            var eol = data.IndexOf('\n');
            var seq = int.Parse(data[..eol].Replace("Seq: ", ""), CultureInfo.InvariantCulture);
            data = data[(eol + 1)..];
            rows.Add((name, data, seq, name + "\n" + TokenPattern.Replace(GuidPattern.Replace(data, "{g}"), "@o")));
        }
        await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{DumpLog}");
        rows.Sort((x, y) =>
        {
            var c = StringComparer.Ordinal.Compare(x.Key, y.Key);
            return c != 0 ? c : x.Seq.CompareTo(y.Seq);
        });
        if (rows.Count == 0) text.Append("    dumps: none\n");
        foreach (var (name, data, _, _) in rows)
        {
            text.Append("    --- dump ").Append(name).Append(" ---\n");
            foreach (var line in ids.Mask(data).TrimEnd('\n').Split('\n')) text.Append("    ").Append(line).Append('\n');
        }
    }

    // ==== (a) the step images ========================================================================================================

    /// <summary>
    /// Runs <paramref name="request"/> through both entries, each after <paramref name="arrange"/> wrote its rows, printing the answer,
    /// the dumps of every step and the queued jobs (run by a worker first); the <c>pb_pipe</c> rows are removed after each entry.
    /// </summary>
    private async Task ImagesCaseAsync(StringBuilder text, Ids ids, string label, Func<Task> arrange, Func<OrganizationRequest> request)
    {
        text.Append(label).Append('\n');
        foreach (var model in new[] { false, true })
        {
            ids.NewCase();
            await arrange();
            await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{DumpLog}; DELETE FROM data.asyncoperation");
            var admin = Admin;
            var answer = await RunAsync(async () =>
            {
                if (model)
                {
                    var response = await admin.ExecuteAsync(request().ToModel());
                    return Results(response.Results.ToDictionary(r => r.Key, r => r.Value));
                }
                var sdk = await admin.ExecuteAsync(request());
                return Results(sdk.Results.ToDictionary(r => r.Key, r => (object?)r.Value));
            });
            text.Append("  ").Append(model ? "model" : "sdk").Append(": ").Append(ids.Mask(answer)).Append('\n');
            await JobsAsync(text, ids);
            await DumpsAsync(text, ids);
            await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{Pipe}");
        }
    }

    /// <summary>The scalar results of an answer (an id or a list of ids), by key; other values by their kind only.</summary>
    private static string Results(IDictionary<string, object?> results) => string.Join(", ", results
        .OrderBy(r => r.Key, StringComparer.Ordinal)
        .Select(r => r.Key + " " + r.Value switch
        {
            Guid or string or int or bool or null => Value(r.Value),
            Guid[] list => "Guid[] [" + string.Join(", ", list.Select(g => g.ToString("D"))) + "]",
            var other => other.GetType().Name,
        }));

    private Func<Task> Rows(params Guid[] ids) => async () =>
    {
        var admin = Admin;
        foreach (var (id, n) in ids.Select((id, n) => (id, n)))
            await admin.CreateAsync(new Entity(Pipe, id) { ["pb_name"] = "pe row " + I(n), ["pb_count"] = n + 1, ["pb_data"] = "pe data " + I(n) });
    };

    [Fact]
    public async Task Step_images_are_todays()
    {
        var ids = new Ids();
        var user = await AdminUserAsync();
        ids.Name(user, "{user}");
        ids.Name(TargetId, "{target}");
        var other = await OtherUserAsync("pb_Pipe");
        ids.Name(other, "{other}");
        var text = new StringBuilder();
        static Func<Task> None() => () => Task.CompletedTask;

        // Update: a stage-20 pre image of all columns; a stage-40 pre image of two columns and a post image of all; a second stage-40
        // step with an image of type 2 (pre and post) of one column.
        var pre20 = await DumpAsync("Update", Pipe, PreOperation);
        await ImageAsync(pre20, PreImage, "pre", null);
        var post40 = await DumpAsync("Update", Pipe, PostOperation);
        await ImageAsync(post40, PreImage, "pre", "pb_name,pb_count");
        await ImageAsync(post40, PostImage, "post", null);
        var both40 = await DumpAsync("Update", Pipe, PostOperation, rank: 2);
        await ImageAsync(both40, BothImages, "both", "pb_data");
        await ImagesCaseAsync(text, ids, "Update of a row: pre images at 20 and 40, a post image at 40, an image of type 2 at 40", Rows(TargetId),
            () => new UpdateRequest { Target = new Entity(Pipe, TargetId) { ["pb_name"] = "pe updated", ["pb_count"] = 7 } });
        await UnregisterAsync();

        var create40 = await DumpAsync("Create", Pipe, PostOperation);
        await ImageAsync(create40, PostImage, "post", null);
        await ImagesCaseAsync(text, ids, "Create: a post image at 40", None(),
            () => new CreateRequest { Target = new Entity(Pipe, TargetId) { ["pb_name"] = "pe created", ["pb_count"] = 3 } });
        await UnregisterAsync();

        var delete20 = await DumpAsync("Delete", Pipe, PreOperation);
        await ImageAsync(delete20, PreImage, "pre", null);
        await ImagesCaseAsync(text, ids, "Delete: a pre image at 20", Rows(TargetId),
            () => new DeleteRequest { Target = new EntityReference(Pipe, TargetId) });
        await UnregisterAsync();

        var assign40 = await DumpAsync("Assign", Pipe, PostOperation);
        await ImageAsync(assign40, PreImage, "pre", "ownerid,pb_name");
        await ImageAsync(assign40, PostImage, "post", "ownerid,pb_name");
        await ImagesCaseAsync(text, ids, "Assign: pre and post images at 40", Rows(TargetId),
            () => new AssignRequest { Target = new EntityReference(Pipe, TargetId), Assignee = new EntityReference("systemuser", other) });
        await UnregisterAsync();

        // UpdateMultiple: an UpdateMultiple step with image collections and an Update step merged into it.
        var multi20 = await DumpAsync("UpdateMultiple", Pipe, PreOperation);
        await ImageAsync(multi20, PreImage, "pre", "pb_name");
        var multi40 = await DumpAsync("UpdateMultiple", Pipe, PostOperation);
        await ImageAsync(multi40, PostImage, "post", "pb_name,pb_count");
        var single20 = await DumpAsync("Update", Pipe, PreOperation, rank: 2);
        await ImageAsync(single20, PreImage, "pre", "pb_count");
        await ImagesCaseAsync(text, ids, "UpdateMultiple of two rows: image collections, an Update step merged into it", Rows(TargetId, SecondId),
            () => new UpdateMultipleRequest
            {
                Targets = new EntityCollection(
                [
                    new Entity(Pipe, TargetId) { ["pb_name"] = "pe multi 0" },
                    new Entity(Pipe, SecondId) { ["pb_name"] = "pe multi 1", ["pb_count"] = 9 },
                ]) { EntityName = Pipe },
            });
        await UnregisterAsync();

        var createMulti40 = await DumpAsync("CreateMultiple", Pipe, PostOperation);
        await ImageAsync(createMulti40, PostImage, "post", null);
        await ImagesCaseAsync(text, ids, "CreateMultiple of two rows: a post image at 40", None(),
            () => new CreateMultipleRequest
            {
                Targets = new EntityCollection(
                [
                    new Entity(Pipe, CreatedId) { ["pb_name"] = "pe bulk 0" },
                    new Entity(Pipe, CreatedSecondId) { ["pb_name"] = "pe bulk 1", ["pb_count"] = 2 },
                ]) { EntityName = Pipe },
            });
        await UnregisterAsync();

        var async40 = await DumpAsync("Update", Pipe, PostOperation, mode: Async);
        await ImageAsync(async40, PreImage, "pre", null);
        await ImageAsync(async40, PostImage, "post", "pb_name,pb_count");
        await ImagesCaseAsync(text, ids, "Update with an asynchronous step at 40: pre and post images, dumped when the worker ran it", Rows(TargetId),
            () => new UpdateRequest { Target = new Entity(Pipe, TargetId) { ["pb_name"] = "pe queued" } });
        await UnregisterAsync();

        AssertTwin("step-images.txt", text.ToString());
    }

    // ==== (b) the held window ========================================================================================================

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

    /// <summary>A value of a type that cannot be a data contract (no parameterless constructor).</summary>
    private sealed class Opaque(string value)
    {
        public string Value { get; } = value;

        public override string ToString() => Value;
    }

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

    private Task<Guid> EndpointAsync(WebhookDeliveryTests.Receiver receiver) =>
        Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table)
        {
            ["name"] = "pe hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
            ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url,
            [ServiceEndpointSchema.AuthValue] = "pe-k3y",
        });

    [Fact]
    public async Task Held_windows_are_todays()
    {
        var ids = new Ids();
        ids.Name(await AdminUserAsync(), "{user}");
        var admin = Admin;
        HostOptions.WebhookAllowAnyPort = true;
        using var receiver = new WebhookDeliveryTests.Receiver();

        // The API whose stage 30 runs a plug-in (the echo plug-in: with the input Call it calls the inner API, inside the window the
        // outer level holds); the inner API's stage-40 step creates a pb_pipe row, whose stage-20 step sees both levels as parents.
        var apiIds = await CustomApiTestSolution.CreateAsync(admin,
            new TestApi(WindowApi, AllowedStepType: 2, PluginTypeName: Echo,
                Requests: [("pe_text", 10, false, null), ("pe_record", 3, true, Pipe), ("Call", 10, true, null)],
                Responses: [("pe_textOut", 10)]),
            new TestApi(InnerApi, AllowedStepType: 2, PluginTypeName: Echo, Requests: [("Text", 10, false, null)], Responses: [("TextOut", 10)]));
        ids.Name(apiIds[0], "{api}");
        fx.App.Services.GetRequiredService<CustomApiRegistry>().Invalidate();
        var endpoint = await EndpointAsync(receiver);

        await StepAsync("SetInputPlugin", WindowApi, null, PreOperation, "pe_text=changed");
        // Each webhook step has rank 1 (its helper's); the synchronous dumps of its stage come after it.
        await DumpAsync(WindowApi, null, PostOperation, rank: 2);
        await DumpAsync(WindowApi, null, PostOperation, mode: Async);
        await WebhookDeliveryTests.CreateWebhookStepAsync(admin, endpoint, WindowApi, null, PostOperation);
        await DumpAsync(InnerApi, null, PreOperation, rank: 2);
        await WebhookDeliveryTests.CreateWebhookStepAsync(admin, endpoint, InnerApi, null, PreOperation);
        await DumpAsync(InnerApi, null, PostOperation, mode: Async);
        await StepAsync("CreateRecordPlugin", InnerApi, null, PostOperation, Pipe, rank: 2);
        await DumpAsync("Create", Pipe, PreOperation);
        fx.App.Services.GetRequiredService<StepRegistry>().Invalidate();

        var text = new StringBuilder();
        await WindowCaseAsync(text, ids, receiver, "plain values", () => new OrganizationRequest(WindowApi) { ["pe_text"] = "pe plain", ["Call"] = InnerApi },
            modelSends: true);
        await WindowCaseAsync(text, ids, receiver, "pe_record an early-bound entity",
            () => new OrganizationRequest(WindowApi) { ["pe_text"] = "pe early", ["pe_record"] = EarlyBoundPipe("pe early bound"), ["Call"] = InnerApi },
            modelSends: false);
        await WindowCaseAsync(text, ids, receiver, "pe_record holding an Int32[] (outside the model set)",
            () => new OrganizationRequest(WindowApi)
            {
                ["pe_text"] = "pe array", ["pe_record"] = new Entity(Pipe) { ["pb_data"] = new[] { 1, 2 } }, ["Call"] = InnerApi,
            },
            modelSends: true);
        await WindowCaseAsync(text, ids, receiver, "pe_record holding a value that cannot be serialized",
            () => new OrganizationRequest(WindowApi)
            {
                ["pe_text"] = "pe opaque", ["pe_record"] = new Entity(Pipe) { ["pb_data"] = new Opaque("0paque-v4lue") }, ["Call"] = InnerApi,
            },
            modelSends: true);
        // Without Call the echo plug-in calls no inner API: the outer API's stage-40 webhook is the first to fail, and its fault is the
        // answer as the webhook step builds it, not one mapped again by a nested call.
        await WindowCaseAsync(text, ids, receiver, "pe_record an early-bound entity, no inner call",
            () => new OrganizationRequest(WindowApi) { ["pe_text"] = "pe early direct", ["pe_record"] = EarlyBoundPipe("pe early bound direct") },
            modelSends: false);
        await WindowCaseAsync(text, ids, receiver, "pe_record holding a value that cannot be serialized, no inner call",
            () => new OrganizationRequest(WindowApi)
            {
                ["pe_text"] = "pe opaque direct", ["pe_record"] = new Entity(Pipe) { ["pb_data"] = new Opaque("0paque-d1rect") },
            },
            modelSends: true);

        receiver.Errors.Should().BeEmpty("the receiver handled every request");
        AssertTwin("held-window.txt", text.ToString());
    }

    /// <summary>
    /// One request of pin (b) through both entries (the model entry only when <paramref name="modelSends"/>): the answer (with
    /// <c>pe_textOut</c>), the queued jobs (run by a worker), every dump, every webhook body and every log line of the executor.
    /// </summary>
    private async Task WindowCaseAsync(StringBuilder text, Ids ids, WebhookDeliveryTests.Receiver receiver, string label,
        Func<OrganizationRequest> request, bool modelSends)
    {
        text.Append(label).Append('\n');
        foreach (var model in new[] { false, true })
        {
            ids.NewCase();
            if (model && !modelSends)
            {
                text.Append("  model: n/a\n");
                continue;
            }
            await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{DumpLog}; DELETE FROM data.asyncoperation");
            while (receiver.Requests.TryDequeue(out _)) { }
            var provider = new LogProvider();
            using var factory = LoggerFactory.Create(b => b.AddProvider(provider).SetMinimumLevel(LogLevel.Trace));
            var service = LoggedService(factory);
            var answer = await RunAsync(async () =>
            {
                object? output;
                if (model)
                {
                    ModelResponse response = await service.ExecuteAsync(request().ToModel());
                    output = response.Results.TryGetValue("pe_textOut", out var o) ? o : "absent";
                }
                else
                {
                    var response = await service.ExecuteAsync(request());
                    output = response.Results.TryGetValue("pe_textOut", out var o) ? o : "absent";
                }
                return "pe_textOut " + Value(output);
            });
            text.Append("  ").Append(model ? "model" : "sdk").Append(": ").Append(ids.Mask(answer)).Append('\n');
            var bodies = receiver.Requests.ToList();
            while (receiver.Requests.TryDequeue(out _)) { }
            await JobsAsync(text, ids);
            await DumpsAsync(text, ids);
            text.Append("    webhook bodies: ").Append(I(bodies.Count)).Append('\n');
            foreach (var body in bodies) text.Append("    body ").Append(ids.Mask(body.Text)).Append('\n');
            List<(string Category, LogLevel Level, string Text)> entries;
            lock (provider.Entries) entries = [.. provider.Entries.Where(e => e.Category == typeof(PipelineExecutor).FullName)];
            if (entries.Count == 0) text.Append("    log: none\n");
            foreach (var (category, level, line) in entries)
                text.Append("    log: ").Append(category).Append(' ').Append(level.ToString()).Append(' ').Append(ids.Mask(Text(line))).Append('\n');
            await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{Pipe}");
        }
    }

    // ==== (c) the record owners of a real-time workflow ==============================================================================

    /// <summary>
    /// The provisional create step of <c>realtime-create-update.xaml</c> alone, made to create a <c>pb_pipelog</c> row named
    /// <paramref name="marker"/>: the column the workflow sets, read back to tell whether it ran.
    /// </summary>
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

    /// <summary>A table of pin (c): its name, the column a case sets, and how a new row of it is written.</summary>
    private sealed record OwnerTable(string Name, string Column, Func<string, Entity> Row, Func<Entity, Task> Arrange);

    /// <summary>
    /// Runs <paramref name="request"/> through both entries, each after <paramref name="arrange"/>, printing the answer and the number of
    /// rows the workflow created; the rows the case wrote are removed after each entry.
    /// </summary>
    private async Task OwnerCaseAsync(StringBuilder text, Ids ids, string label, string marker, Func<Task> arrange, Func<OrganizationRequest> request,
        Func<Task> clean)
    {
        text.Append("  ").Append(label).Append('\n');
        foreach (var model in new[] { false, true })
        {
            await arrange();
            await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{PipeLog}");
            var admin = Admin;
            var answer = await RunAsync(async () =>
            {
                if (model)
                {
                    var response = await admin.ExecuteAsync(request().ToModel());
                    return Results(response.Results.ToDictionary(r => r.Key, r => r.Value));
                }
                var sdk = await admin.ExecuteAsync(request());
                return Results(sdk.Results.ToDictionary(r => r.Key, r => (object?)r.Value));
            });
            var ran = Convert.ToInt32(await TestSql.ScalarAsync(fx.ConnectionString, $"SELECT COUNT(*) FROM data.{PipeLog} WHERE pb_name = @marker",
                ("@marker", marker)), CultureInfo.InvariantCulture);
            text.Append("    ").Append(model ? "model" : "sdk").Append(": ").Append(ids.Mask(answer)).Append(" | workflow rows Int32 ").Append(I(ran))
                .Append('\n');
            await clean();
            await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{PipeLog}");
        }
    }

    [Fact]
    public async Task Record_owners_are_todays()
    {
        var ids = new Ids();
        var user = await AdminUserAsync();
        ids.Name(user, "{user}");
        ids.Name(TargetId, "{target}");
        var unit = await SecurityTestHelper.RootBusinessUnitAsync(fx);
        ids.Name(unit, "{businessunit}");
        var other = await OtherUserAsync("Account");
        ids.Name(other, "{other}");
        var admin = Admin;

        // The queue item's queue and the email it holds (a queue item is a table without an owner).
        var queue = Fixed(20);
        var email = Fixed(21);
        ids.Name(queue, "{queue}");
        ids.Name(email, "{email}");
        await admin.CreateAsync(new Entity("queue", queue)
            { ["name"] = "pe queue", ["queueviewtype"] = new OptionSetValue(0), ["queuetypecode"] = new OptionSetValue(1) });
        await admin.CreateAsync(new Entity("email", email) { ["subject"] = "pe email" });
        // The account the post is about (a post needs one).
        var about = Fixed(22);
        ids.Name(about, "{about}");
        await admin.CreateAsync(new Entity("account", about) { ["name"] = "pe about" });

        var tables = new[]
        {
            // A user-owned table.
            new OwnerTable("account", "name", name => new Entity("account", TargetId) { ["name"] = name }, e => admin.CreateAsync(e)),
            // An organization-owned table.
            new OwnerTable("post", "text", name => new Entity("post", TargetId) { ["text"] = name, ["regardingobjectid"] = new EntityReference("account", about) }, e => admin.CreateAsync(e)),
            // A table without an owner.
            new OwnerTable("queueitem", "title", name => new Entity("queueitem", TargetId)
            {
                ["title"] = name, ["queueid"] = new EntityReference("queue", queue), ["objectid"] = new EntityReference("email", email),
            }, e => admin.CreateAsync(e)),
        };

        var text = new StringBuilder();
        try
        {
            foreach (var table in tables)
            {
                var marker = "pe owner " + table.Name;
                var workflow = WorkflowTestHelper.Realtime("pe owner " + table.Name, LogRow(marker), table.Name) with
                {
                    Scope = 1,
                    OwnerId = new RecordReference { LogicalName = "systemuser", Id = user },
                    TriggerOnCreate = true, CreateStage = PostOperation,
                    TriggerOnUpdateAttributes = table.Column, UpdateStage = PostOperation,
                    TriggerOnDelete = true, DeleteStage = PreOperation,
                };
                text.Append(table.Name).Append(" (a real-time workflow of scope User owned by {user}, on Create and Update at 40, Delete at 20)\n");
                var activated = await RunAsync(async () =>
                {
                    await WorkflowTestHelper.ActivateAsync(fx, admin, workflow);
                    return "";
                });
                text.Append("  activation: ").Append(ids.Mask(activated)).Append('\n');
                fx.App.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
                Task None() => Task.CompletedTask;
                Task Clean() => TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{table.Name} WHERE {table.Name}id = @id", ("@id", TargetId));
                Task Arrange() => table.Arrange(table.Row("pe arranged"));
                Task ArrangeOwned() => table.Name == "account"
                    ? admin.CreateAsync(new Entity("account", TargetId) { ["name"] = "pe arranged", ["ownerid"] = new EntityReference("systemuser", other) })
                    : Arrange();

                await OwnerCaseAsync(text, ids, "Create as the administrator", marker, None, () => new CreateRequest { Target = table.Row("pe created") }, Clean);
                await OwnerCaseAsync(text, ids, "Create with ownerid another user", marker, None, () =>
                {
                    var row = table.Row("pe created");
                    row["ownerid"] = new EntityReference("systemuser", other);
                    return new CreateRequest { Target = row };
                }, Clean);
                await OwnerCaseAsync(text, ids, "Create with owningbusinessunit set", marker, None, () =>
                {
                    var row = table.Row("pe created");
                    row["owningbusinessunit"] = new EntityReference("businessunit", unit);
                    return new CreateRequest { Target = row };
                }, Clean);
                await OwnerCaseAsync(text, ids, "Create with ownerid of the wrong type (a String)", marker, None, () =>
                {
                    var row = table.Row("pe created");
                    row["ownerid"] = "pe not a reference";
                    return new CreateRequest { Target = row };
                }, Clean);
                await OwnerCaseAsync(text, ids, "Update of a row another user owns (account) or of a row (the others)", marker, ArrangeOwned,
                    () => new UpdateRequest { Target = new Entity(table.Name, TargetId) { [table.Column] = "pe updated" } }, Clean);
                await OwnerCaseAsync(text, ids, "Update of a row the administrator owns (account) or of a row (the others)", marker, Arrange,
                    () => new UpdateRequest { Target = new Entity(table.Name, TargetId) { [table.Column] = "pe updated" } }, Clean);
                await OwnerCaseAsync(text, ids, "Update of a missing row", marker, None,
                    () => new UpdateRequest { Target = new Entity(table.Name, TargetId) { [table.Column] = "pe updated" } }, Clean);
                await OwnerCaseAsync(text, ids, "Delete", marker, Arrange,
                    () => new DeleteRequest { Target = new EntityReference(table.Name, TargetId) }, Clean);
                await WorkflowTestHelper.ClearAsync(fx);
            }
        }
        finally
        {
            await WorkflowTestHelper.ClearAsync(fx);
            await TestSql.ExecAsync(fx.ConnectionString, """
                DELETE FROM data.queueitem WHERE queueid = @queue; DELETE FROM data.queue WHERE queueid = @queue;
                DELETE FROM data.email WHERE activityid = @email; DELETE FROM data.post WHERE postid = @id;
                DELETE FROM data.account WHERE accountid IN (@id, @about); DELETE FROM data.queueitem WHERE queueitemid = @id;
                """, ("@queue", queue), ("@email", email), ("@id", TargetId), ("@about", about));
        }

        AssertTwin("record-owners.txt", text.ToString());
    }
}
