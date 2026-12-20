using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Workflows;
using Xrmd.Security;
using Xrmd.TestSupport;
using Xrmd.Workflows;
using Xrmd.Workflows.Authoring;
using Record = Xrmd.Model.Records.Record;
using S = Xrmd.Metadata.WorkflowSchema;

namespace Xrmd.Integration.Tests;

/// <summary>
/// (S.2h1d, Decision 4): the pipeline's model entry takes a parent context with the chain's mirror. A spy around the host's workflow hook
/// makes, while the view of a real-time workflow runs (its model context as parent, the chain's mirror, the stage's session, one level
/// deeper), a Create, a Retrieve, a XAML action call, a custom API call and an Upsert whose response no step observes, once through the
/// model entry and once through the SDK entry:
/// the core calls, the <c>ContextDumpPlugin</c> dumps of the nested steps (their <c>ParentContext</c>, which holds what the view did
/// before each call), the answers (read, with the action's and the API's outputs) and the parent's view after each call are the same. A parent without a mirror is refused by both
/// entries with the same text.
/// </summary>
[Collection("xrmd")]
public sealed class NestedModelEntryTests(XrmdFixture fx)
{
    private const string Pipe = TestEntities.Pipe;
    private const string Log = TestEntities.PipeLog;
    private const string DumpLog = TestEntities.PipeLog2;
    private const string DumpConfig = DumpLog + "#order";
    private const string Workflow = "Nested model entry trigger";
    private const string Action = "new_NestGlobal";
    private const string Api = "xt_NestEcho";

    private const string ParentWithoutMirror =
        "A call with a parent context needs the mirror of its execution chain (InvocationContext.Mirror).";

    private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
    private static readonly Regex TokenPattern = new("@obj[0-9a-f]{8}-[0-9]+");
    private static readonly Regex DatePattern = new("[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(\\.[0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})?");
    private static readonly Regex SequencePattern = new("Seq: [0-9]+");
    private static readonly Regex VersionPattern = new("(versionnumber: Int64 |versionnumber: )[0-9]+");

    /// <summary>The entry the spy calls while the view runs.</summary>
    private enum Entry { None, Model, Sdk }

    [Fact]
    public async Task Nested_model_calls_run_as_the_sdk_entry_runs_them()
    {
        var calls = new List<string>();
        var spy = new SpyState();
        await using var app = fx.WithOwnDatabase(b => b.ConfigureTestServices(s =>
        {
            s.AddScoped<IPipelineCore>(sp => new CoreCallRecorder(sp.GetRequiredService<CoreOperations>(), calls));
            s.AddScoped<IWorkflowPipelineHook>(sp => new SpyHook(ActivatorUtilities.CreateInstance<WorkflowPipelineHook>(sp), spy));
        }));
        _ = app.Server;
        var scopes = new List<AsyncServiceScope>();
        try
        {
            var sp = app.Services;
            await sp.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
            await TestEntities.EnsurePipeAsync(sp.GetRequiredService<IMetadataStore>());
            var caller = await TestServices.CallerAsync(sp, fx.AdminObjectId);
            OrganizationService Admin()
            {
                GitCallerScope.BeginRequest();
                var scope = sp.CreateAsyncScope();
                scopes.Add(scope);
                var services = scope.ServiceProvider;
                return ActivatorUtilities.CreateInstance<OrganizationService>(services, new CallerResolver(
                    services.GetRequiredService<IDbConnectionFactory>(), new TestServices.StubUser(fx.AdminObjectId), services.GetRequiredService<SecurityCache>()));
            }
            var admin = Admin();

            // The custom API (its echo plug-in answers TextOut and Context), the XAML action and the real-time workflow the spy runs in.
            await CustomApiTestSolution.CreateAsync(admin, new TestApi(Api, AllowedStepType: 2, PluginTypeName: "Xrmd.TestPlugins.CustomApiEchoPlugin",
                Requests: [("Text", 10, true, null)], Responses: [("TextOut", 10), ("Context", 10)]));
            await ActivateAsync(sp, caller, admin, $$"""
                kind: action
                name: Nested model entry action
                entity: none
                message: {{Action}}
                arguments:
                  - { name: Text, direction: input, type: string, required: false }
                  - { name: Reply, direction: output, type: string }
                steps:
                  - setOutput: { argument: Reply, value: { concat: ["Reply to ", { arg: Text }] } }

                """);
            await ActivateAsync(sp, caller, admin, $$"""
                kind: workflow
                name: {{Workflow}}
                entity: {{Pipe}}
                mode: realtime
                scope: organization
                trigger:
                  create: { stage: post }
                steps:
                  - update: { record: primary, set: { pb_data: set by the workflow } }

                """);

            // ContextDumpPlugin steps at stages 20 and 40 of each nested message.
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(admin, PluginTestHelper.TestPluginBytes);
            var dump = await PluginTestHelper.RegisterTypeAsync(admin, assembly, "Xrmd.TestPlugins.ContextDumpPlugin");
            foreach (var (message, table) in new[] { ("Create", Log), ("Retrieve", Log), (Action, null), (Api, null) })
                foreach (var stage in new[] { 20, 40 })
                    await PluginTestHelper.RegisterStepAsync(admin, dump, message, table, stage, mode: 0, rank: 1, config: DumpConfig);
            var connectionString = sp.GetRequiredService<IConfiguration>().GetConnectionString("Org")!;
            await DumpsAsync(connectionString);

            async Task<string> ScenarioAsync(Entry entry)
            {
                lock (calls) calls.Clear();
                spy.Arm(entry);
                var trigger = await Admin().CreateAsync(new Entity(Pipe) { ["pb_name"] = "nested trigger" });
                spy.Entry.Should().Be(Entry.None, "the spy ran in the real-time workflow");
                var text = new StringBuilder("trigger ").Append(trigger.ToString("D")).Append('\n');
                text.Append(spy.Text);
                lock (calls) foreach (var call in calls) text.Append("-- core call\n").Append(call).Append('\n');
                foreach (var (name, data) in await DumpsAsync(connectionString)) text.Append("-- dump ").Append(name).Append('\n').Append(data).Append('\n');
                return Normalized(text.ToString());
            }

            var throughModel = await ScenarioAsync(Entry.Model);
            spy.Answers.Should().HaveCount(5);
            spy.Answers.Should().AllSatisfy(a => spy.Mirror!.IsUnread(a).Should().BeFalse("the answer of a nested model call is read"));
            spy.Answers[0].Results.Should().ContainKey("id");
            spy.Answers[1].Results["Entity"].Should().BeOfType<Record>().Which.Attributes["pb_name"].Should().Be("nested model entry");
            spy.Answers[2].Results.Should().ContainKey("Reply").WhoseValue.Should().Be("Reply to nested model entry");
            spy.Answers[3].Results.Should().ContainKey("TextOut").WhoseValue.Should().Be("nested model entry");
            spy.Answers[3].Results.Should().ContainKey("Context");
            spy.Answers[4].Results.Should().ContainKey("RecordCreated").WhoseValue.Should().Be(true);
            spy.Answers[4].Results.Should().ContainKey("Target").WhoseValue.Should().BeOfType<RecordReference>();
            var throughSdk = await ScenarioAsync(Entry.Sdk);

            throughModel.Should().Contain("-- dump Create|20|0|2").And.Contain("-- dump " + Api + "|40|0|2").And.Contain("  ParentContext:")
                .And.Contain("pb_data: String:\"set by the spy before " + Api + "\"", "the parent's view is read back before the call");
            throughModel.Should().Be(throughSdk);
        }
        finally
        {
            foreach (var scope in scopes) await scope.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_parent_without_a_mirror_is_refused_by_both_entries()
    {
        var caller = await TestServices.CallerAsync(fx.App.Services, fx.AdminObjectId);
        await using var scope = fx.App.Services.CreateAsyncScope();
        var executor = scope.ServiceProvider.GetRequiredService<PipelineExecutor>();
        var invocation = new InvocationContext(caller, caller.UserId, 1, new StepContext(), null, Guid.NewGuid());

        var model = () => executor.ExecuteModelAsync(
            new Request { Name = "Create", Parameters = { ["Target"] = new Record(Log) { ["pb_name"] = "refused" } } }, invocation, default);
        var sdk = () => executor.ExecuteAsync(new CreateRequest { Target = new Entity(Log) { ["pb_name"] = "refused" } }, invocation, default);

        (await model.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should().Be(ParentWithoutMirror);
        (await sdk.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should().Be(ParentWithoutMirror);
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------------------

    /// <summary>Applies <paramref name="yaml"/> as the administrator and activates the definition with a public SetState.</summary>
    private static async Task ActivateAsync(IServiceProvider sp, Caller caller, OrganizationService admin, string yaml)
    {
        ApplyResult result;
        await using (var scope = sp.CreateAsyncScope())
            result = await scope.ServiceProvider.GetRequiredService<WorkflowAuthoring>().ApplyAsync(caller, yaml, new ApplyOptions(null, false, false), default);
        result.Errors.Should().BeEmpty("the definition compiles: " + string.Join("; ", result.Errors.Select(e => e.Message)));
        await WorkflowTestHelper.SetStateAsync(admin, result.Id, S.ActivatedState, S.ActivatedStatus);
    }

    /// <summary>The dumps written since the last call, in their order (name and text, the sequence line kept), then deleted.</summary>
    private static async Task<List<(string Name, string Data)>> DumpsAsync(string connectionString)
    {
        var rows = new List<(string Name, string Data, int Seq)>();
        await using var conn = await TestProvider.OpenAsync(connectionString);
        await using (var cmd = TestSql.Command(conn, $"SELECT pb_name, pb_data FROM data.{DumpLog}"))
        await using (var rd = await cmd.ExecuteReaderAsync())
            while (await rd.ReadAsync())
            {
                var data = (rd.IsDBNull(1) ? "" : rd.GetString(1)).Replace("\r\n", "\n");
                var eol = data.IndexOf('\n');
                rows.Add((rd.GetString(0), data, int.Parse(data[..eol].Replace("Seq: ", ""), CultureInfo.InvariantCulture)));
            }
        await using (var cmd = TestSql.Command(conn, $"DELETE FROM data.{DumpLog}")) await cmd.ExecuteNonQueryAsync();
        return [.. rows.OrderBy(r => r.Seq).Select(r => (r.Name, r.Data))];
    }

    /// <summary>
    /// <paramref name="text"/> with ids numbered <c>{id1}</c>... and identity tokens <c>@1</c>... in first-seen order, the dumps' sequence
    /// numbers, dates and row versions masked.
    /// </summary>
    private static string Normalized(string text)
    {
        var tokens = new Dictionary<string, string>();
        text = TokenPattern.Replace(text, m =>
        {
            if (!tokens.TryGetValue(m.Value, out var n)) tokens[m.Value] = n = "@" + (tokens.Count + 1).ToString(CultureInfo.InvariantCulture);
            return n;
        });
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        text = GuidPattern.Replace(text, m =>
        {
            if (Guid.Parse(m.Value) == Guid.Empty) return "{empty}";
            if (!ids.TryGetValue(m.Value, out var n)) ids[m.Value] = n = "{id" + (ids.Count + 1).ToString(CultureInfo.InvariantCulture) + "}";
            return n;
        });
        text = SequencePattern.Replace(text, "Seq: {n}");
        text = DatePattern.Replace(text, "{date}");
        return VersionPattern.Replace(text, m => m.Groups[1].Value + "{version}");
    }

    /// <summary>A value of the parent's SDK view, with its CLR type; an entity with its attributes in order.</summary>
    private static string ViewValue(object? value) => value switch
    {
        null => "null",
        Entity e => "Entity " + e.LogicalName + " " + e.Id.ToString("D") + " {"
                    + string.Join(", ", e.Attributes.Select(a => a.Key + ": " + ViewValue(a.Value))) + "}",
        EntityReference r => "EntityReference " + r.LogicalName + " " + r.Id.ToString("D"),
        OptionSetValue o => "OptionSetValue " + o.Value.ToString(CultureInfo.InvariantCulture),
        Money m => "Money " + m.Value.ToString(CultureInfo.InvariantCulture),
        string s => "String \"" + s + "\"",
        IFormattable f => value.GetType().Name + " " + f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.GetType().Name + " " + value,
    };

    /// <summary>The bags of the parent's view: each key in order with its value, and whether the Target is the instance it was.</summary>
    private static string ViewText(XrmdPluginExecutionContext view, object? targetBefore)
    {
        var text = new StringBuilder();
        foreach (var (name, bag) in new[] { ("InputParameters", (DataCollection<string, object>)view.InputParameters),
                     ("OutputParameters", view.OutputParameters), ("SharedVariables", view.SharedVariables) })
        {
            text.Append("  ").Append(name).Append('\n');
            foreach (var (key, value) in bag) text.Append("    ").Append(key).Append(": ").Append(ViewValue(value)).Append('\n');
        }
        text.Append("  Target is the instance it was: ")
            .Append(view.InputParameters.TryGetValue("Target", out var target) && ReferenceEquals(target, targetBefore)).Append('\n');
        return text.ToString();
    }

    /// <summary>The model answer's results, each with its CLR type.</summary>
    private static string AnswerText(Response answer) =>
        "  answer " + answer.Name + "\n" + string.Concat(answer.Results.Select(r => "    " + r.Key + ": " + CoreCallRecorder.Value(r.Value) + "\n"));

    /// <summary>What the spy is armed with and what it saw.</summary>
    private sealed class SpyState
    {
        public Entry Entry { get; private set; }

        public StringBuilder Text { get; private set; } = new();

        public List<Response> Answers { get; } = [];

        public SdkMirror? Mirror { get; set; }

        public void Arm(Entry entry)
        {
            Entry = entry;
            Text = new StringBuilder();
            Answers.Clear();
            Mirror = null;
        }

        public Entry Take()
        {
            var entry = Entry;
            Entry = Entry.None;
            return entry;
        }
    }

    /// <summary>
    /// The host's Workflows hook; when armed, the real-time workflow <see cref="Workflow"/> first makes the five nested calls through the
    /// entry it is armed with, as a call from its running view (its model context as parent).
    /// </summary>
    private sealed class SpyHook(IWorkflowPipelineHook inner, SpyState state) : IWorkflowPipelineHook
    {
        public async Task RunRealtimeAsync(PipelineExecutor executor, RealtimeWorkflow w, StepContext model, InvocationContext invocation,
            DataSession s, CancellationToken ct)
        {
            if (w.Name == Workflow && state.Take() is var entry and not Entry.None)
            {
                invocation.Mirror.Should().NotBeNull("the stage's invocation carries the chain's mirror");
                state.Mirror = (SdkMirror?)invocation.Mirror;
                // The hook gets the model context (S.2h1d, Decision 5): the spy lends itself the running view the calls come from.
                await PipelineExecutor.LendViewAsync(model, (SdkMirror)invocation.Mirror!, context => CallsAsync(executor, entry, context, model, invocation, s, ct));
            }
            await inner.RunRealtimeAsync(executor, w, model, invocation, s, ct);
        }

        private async Task<bool> CallsAsync(PipelineExecutor executor, Entry entry, XrmdPluginExecutionContext context, StepContext parent,
            InvocationContext invocation, DataSession s, CancellationToken ct)
        {
            var nested = invocation with { Session = s, Parent = parent, Mirror = invocation.Mirror, Depth = invocation.Depth + 1 };
            var target = context.InputParameters["Target"];
            var text = state.Text;
            text.Append("parent before the calls\n").Append(ViewText(context, target));

            async Task<Response> CallAsync(Request model, OrganizationRequest sdk)
            {
                // What the view did before the call is what the nested steps see as their parent.
                context.SharedVariables["spy"] = "before " + model.Name;
                ((Entity)target)["pb_data"] = "set by the spy before " + model.Name;
                Response answer;
                if (entry == Entry.Model)
                {
                    answer = await executor.ExecuteModelAsync(model, nested, ct);
                    state.Answers.Add(answer);
                }
                else
                {
                    answer = new SdkMirror().In(await executor.ExecuteAsync(sdk, nested, ct))!;
                }
                text.Append("call ").Append(model.Name).Append('\n').Append(AnswerText(answer));
                text.Append("parent after the call\n").Append(ViewText(context, target));
                return answer;
            }

            var created = (Guid)(await CallAsync(
                new Request { Name = "Create", Parameters = { ["Target"] = new Record(Log) { ["pb_name"] = "nested model entry" } } },
                new CreateRequest { Target = new Entity(Log) { ["pb_name"] = "nested model entry" } })).Results["id"]!;
            await CallAsync(
                new Request
                {
                    Name = "Retrieve",
                    Parameters =
                    {
                        ["Target"] = new RecordReference { LogicalName = Log, Id = created },
                        ["ColumnSet"] = new ColumnSelection { Columns = { "pb_name" } },
                    },
                },
                new RetrieveRequest { Target = new EntityReference(Log, created), ColumnSet = new ColumnSet("pb_name") });
            await CallAsync(new Request { Name = Action, Parameters = { ["Text"] = "nested model entry" } },
                new OrganizationRequest(Action) { ["Text"] = "nested model entry" });
            await CallAsync(new Request { Name = Api, Parameters = { ["Text"] = "nested model entry" } },
                new OrganizationRequest(Api) { ["Text"] = "nested model entry" });
            // No step observes the Upsert's response: through the model entry its answer is a shell, read once.
            var upserted = Guid.NewGuid();
            await CallAsync(
                new Request { Name = "Upsert", Parameters = { ["Target"] = new Record(Log, upserted) { ["pb_name"] = "nested upsert" } } },
                new UpsertRequest { Target = new Entity(Log, upserted) { ["pb_name"] = "nested upsert" } });
            return true;
        }

        public Task ValidateWriteAsync(DataSession s, Caller caller, string message, Record target, CancellationToken ct) =>
            inner.ValidateWriteAsync(s, caller, message, target, ct);
        public void Invalidate() => inner.Invalidate();
        public Task OnSetStateAsync(DataSession s, Caller caller, Guid workflowId, int state, CancellationToken ct) => inner.OnSetStateAsync(s, caller, workflowId, state, ct);
        public Task OnAssignedAsync(DataSession s, Guid workflowId, CancellationToken ct) => inner.OnAssignedAsync(s, workflowId, ct);
        public Task<bool> HasRealtimeAsync(string entity, CancellationToken ct) => inner.HasRealtimeAsync(entity, ct);
        public Task<IReadOnlyList<RealtimeWorkflow>> GetRealtimeAsync(string message, string? entity, int stage, IReadOnlyCollection<string> sentColumns,
            RecordOwner? recordOwner, CancellationToken ct) => inner.GetRealtimeAsync(message, entity, stage, sentColumns, recordOwner, ct);
        public Task<bool> HasBackgroundAsync(string entity, CancellationToken ct) => inner.HasBackgroundAsync(entity, ct);
        public Task QueueBackgroundAsync(string message, string? entity, IReadOnlyCollection<string> sentColumns, RecordOwner? recordOwner,
            StepContext context, InvocationContext invocation, DataSession s, CancellationToken ct) =>
            inner.QueueBackgroundAsync(message, entity, sentColumns, recordOwner, context, invocation, s, ct);
        public Task<ActionDefinition?> FindActionAsync(string message, CancellationToken ct) => inner.FindActionAsync(message, ct);
        public Task RunActionAsync(PipelineExecutor executor, ActionDefinition action, StepContext context, InvocationContext invocation,
            DataSession s, CancellationToken ct) => inner.RunActionAsync(executor, action, context, invocation, s, ct);
        public Task<Guid> ExecuteWorkflowAsync(PipelineExecutor executor, Request request, StepContext context,
            InvocationContext invocation, DataSession s, CancellationToken ct) => inner.ExecuteWorkflowAsync(executor, request, context, invocation, s, ct);
    }
}
