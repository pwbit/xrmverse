using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Records;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using Xrmd.Workflows;
using Xrmd.Workflows.Authoring;
using static Xrmd.Integration.Tests.SecurityTestHelper;
using S = Xrmd.Metadata.WorkflowSchema;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pin of the authoring service end to end (S.2h1b, Decision 7): each scenario calls <see cref="WorkflowAuthoring"/> as a
/// client does and writes its answer (or fault), the stored <c>workflow</c> row, the audit actions on it and what the
/// <c>ContextDumpPlugin</c> steps on the <c>workflow</c> table saw (message, stage, primary table and input parameters), with ids and
/// tokens numbered as <see cref="PluginContextGoldenTests"/> numbers them, into <c>tests/fixtures/workflow-authoring-twin/requests.txt</c>.
/// A missing file is written once and the test fails; an existing file is never rewritten. It is a twin pin of authoring, not a golden
/// of a stored or wire format.
/// </summary>
[Collection("real-export")]
public sealed class AuthoringRequestTwinTests(XrmdFixture fx) : IAsyncLifetime
{
    private const string Order = "xrmv_order";
    /// <summary>The table the dumps are written to: as <c>pb_pipe2log</c>, with a longer <c>pb_data</c> (a list's output holds every XAML).</summary>
    private const string DumpLog = "pb_authtwinlog";
    private const string Prefix = "Authoring twin";
    private const string Solution = "xrmv_authoringtwin";
    private const string Dump = "Xrmd.TestPlugins.ContextDumpPlugin";

    private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
    private static readonly Regex TokenPattern = new("@obj[0-9a-f]{8}-[0-9]+");
    private static readonly Regex LongText = new("^(\\s*[^:]+: String:)\"(.{200,})\"$");
    private static readonly Regex DatePattern = new("[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(\\.[0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})?");
    private static readonly Regex LongJsonString = new("\"((?:[^\"\\\\]|\\\\.){200,})\"");
    /// <summary>A long text waiting for its hash: hashed once its ids and dates are normalised (S.2h1b, Decision 7).</summary>
    private static readonly Regex Pending = new("\u0001([^\u0002]*)\u0002");
    private const string ApiName = "new_AuthoringTwinScore";

    /// <summary>The columns of the stored row the pin shows: those an apply writes, then the state, the type, the uniquename and the message.</summary>
    private static readonly string[] RowColumns =
    [
        S.Name, S.Description, S.ModeColumn, S.ScopeColumn, S.Xaml, S.TriggerOnCreate, S.TriggerOnDelete, S.TriggerOnUpdateAttributeList,
        S.CreateStage, S.UpdateStage, S.DeleteStage, S.RunAsColumn, S.ProcessTriggerScope, S.OnDemand, S.Subprocess, S.AsyncAutoDelete,
        S.SyncWorkflowLogOnFailure, S.IsTransacted, "statecode", "statuscode", S.TypeColumn, S.UniqueName, S.SdkMessageId,
    ];

    private readonly StringBuilder _file = new();
    private readonly List<(Guid Id, string Name)> _known = [];
    private readonly HashSet<Guid> _audits = [];
    private readonly List<Guid> _steps = [];
    private Guid _type;
    private Guid _api;
    private bool? _organizationAudit;
    private bool? _workflowAudit;

    private OrganizationService Admin => ServiceFor(fx, fx.AdminObjectId);

    public async Task InitializeAsync()
    {
        await AuthoringTestHelper.EnsureParityAsync(fx);
        await EnsureDumpLogAsync(fx.App.Services.GetRequiredService<IMetadataStore>());
        await fx.App.Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
        await WorkflowTestHelper.ClearAsync(fx);
        await AuthoringTestHelper.ExecAsync(fx, $"DELETE FROM data.{DumpLog};");

        var admin = await AdminAsync();
        _known.Add((admin.UserId, "{user}"));
        _known.Add((await RootBusinessUnitAsync(fx), "{businessunit}"));
        _known.Add(((Guid)(await AuthoringTestHelper.ScalarAsync(fx, "SELECT organizationid FROM data.organization"))!, "{organization}"));
        _known.Add((fx.AdminObjectId, "{useraad}"));

        // Auditing on for this test only (restored in DisposeAsync), so that the audit sections show what is written.
        var store = fx.App.Services.GetRequiredService<IMetadataStore>();
        _workflowAudit = store.GetTable(S.Table)?.IsAuditEnabled?.Value ?? false;
        _organizationAudit = Convert.ToBoolean(await AuthoringTestHelper.ScalarAsync(fx, "SELECT isauditenabled FROM data.organization"),
            CultureInfo.InvariantCulture);
        await SetAuditAsync(organization: true, workflow: true);
    }

    private async Task SetAuditAsync(bool organization, bool workflow)
    {
        await Admin.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.UpdateEntityRequest
        {
            Entity = new Microsoft.Xrm.Sdk.Metadata.EntityMetadata
            {
                LogicalName = S.Table, IsAuditEnabled = new Microsoft.Xrm.Sdk.BooleanManagedProperty(workflow),
            },
        });
        var id = (Guid)(await AuthoringTestHelper.ScalarAsync(fx, "SELECT organizationid FROM data.organization"))!;
        await Admin.UpdateAsync(new Entity("organization", id) { ["isauditenabled"] = organization });
    }

    public async Task DisposeAsync()
    {
        foreach (var step in _steps) await Admin.DeleteAsync("sdkmessageprocessingstep", step);
        // The type goes too: RealExportImportTests counts the plug-in types of this collection's database.
        if (_type != Guid.Empty) await Admin.DeleteAsync("plugintype", _type);
        fx.App.Services.GetRequiredService<StepRegistry>().Invalidate();
        await WorkflowTestHelper.ClearAsync(fx);

        // The processes of this test (deactivated above), then the custom API.
        var processes = new List<Guid>();
        await using (var conn = await TestProvider.OpenAsync(fx.ConnectionString))
        {
            await using var cmd = TestSql.Command(conn,
                $"SELECT [{S.WorkflowId}] FROM data.[{S.Table}] WHERE [{S.TypeColumn}] = {(int)S.Type.Definition} AND [{S.Name}] LIKE @p");
            cmd.Parameters.AddWithValue("@p", Prefix + "%");
            await using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync()) processes.Add(rd.GetGuid(0));
        }
        foreach (var id in processes) await Admin.DeleteAsync(S.Table, id);
        fx.App.Services.GetRequiredService<WorkflowRegistry>().Invalidate();
        if (_api != Guid.Empty)
        {
            await Admin.DeleteAsync(CustomApiTables.Api, _api);
            fx.App.Services.GetRequiredService<Xrmd.Pipeline.CustomApis.CustomApiRegistry>().Invalidate();
        }
        await AuthoringTestHelper.ExecAsync(fx, $"DELETE FROM data.{DumpLog};");
        if (_organizationAudit is { } organization && _workflowAudit is { } workflow) await SetAuditAsync(organization, workflow);
    }

    // ---- the pin ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Authoring_is_todays()
    {
        var admin = await AdminAsync();
        var assembly = await PluginTestHelper.EnsureAssemblyAsync(Admin, PluginTestHelper.TestPluginBytes);
        _type = await AuthoringTestHelper.EnsureTypeAsync(fx, Admin, assembly, Dump);
        foreach (var (message, stage) in new[] { ("Create", 20), ("Update", 20), ("SetState", 20), ("Retrieve", 40), ("RetrieveMultiple", 40) })
            _steps.Add(await PluginTestHelper.RegisterStepAsync(Admin, _type, message, S.Table, stage, config: DumpLog));
        fx.App.Services.GetRequiredService<StepRegistry>().Invalidate();
        if (Convert.ToInt64(await AuthoringTestHelper.ScalarAsync(fx, "SELECT COUNT(*) FROM data.solution WHERE uniquename = @s", ("@s", Solution)),
                CultureInfo.InvariantCulture) == 0)
            await AuthoringTestHelper.SolutionAsync(fx, Solution);
        await AuthoringTestHelper.ExecAsync(fx, $"DELETE FROM data.{DumpLog};");

        var workflow = Workflow("Hi");
        var workflowId = WorkflowIdentity.IdOf(Xrmd.Schema.WorkflowKind.Workflow, Order, $"{Prefix} workflow");
        var ruleId = WorkflowIdentity.IdOf(Xrmd.Schema.WorkflowKind.BusinessRule, Order, $"{Prefix} rule");
        var actionId = WorkflowIdentity.IdOf(Xrmd.Schema.WorkflowKind.Action, Order, $"{Prefix} action");

        // Apply: new (dry run, then real), unchanged, a change to the Draft, activated, a change to the Activated one.
        await SectionAsync("apply a new workflow with a solution, dry run", workflowId, () => ApplyAsync(admin, workflow, Solution, dryRun: true));
        await SectionAsync("apply a new workflow with a solution", workflowId, () => ApplyAsync(admin, workflow, Solution));
        await SectionAsync("apply it unchanged", workflowId, () => ApplyAsync(admin, workflow));
        await SectionAsync("apply a change to the Draft", workflowId, () => ApplyAsync(admin, Workflow("Changed")));
        await SectionAsync("apply a description and an update trigger", workflowId,
            () => ApplyAsync(admin, Workflow("Changed", description: "Described", updateColumns: "xrmv_name")));
        await SectionAsync("apply without the description and the update trigger", workflowId, () => ApplyAsync(admin, Workflow("Changed")));
        await SectionAsync("apply a change of mode to background", workflowId, () => ApplyAsync(admin, Workflow("Changed", mode: "background")));
        await SectionAsync("apply a change of mode back to realtime", workflowId, () => ApplyAsync(admin, Workflow("Changed")));
        await SectionAsync("activate it", workflowId, () => ApplyAsync(admin, Workflow("Changed"), activate: true));
        await SectionAsync("apply a change to the Activated one", workflowId, () => ApplyAsync(admin, Workflow("Changed again")));

        // A business rule and an action (its message).
        await SectionAsync("apply a business rule", ruleId, () => ApplyAsync(admin, Rule($"{Prefix} rule")));
        await SectionAsync("apply an action with a solution", actionId, () => ApplyAsync(admin, Action(), Solution));

        // The reads of the real environment: a lookup literal's primary name, the arguments of a core message and of a custom API,
        // and a child workflow's definition.
        _api = await CustomApiAsync();
        var childId = WorkflowIdentity.IdOf(Xrmd.Schema.WorkflowKind.Workflow, Order, $"{Prefix} child");
        var readerId = WorkflowIdentity.IdOf(Xrmd.Schema.WorkflowKind.Workflow, Order, $"{Prefix} reader");
        await SectionAsync("apply a child workflow", childId, () => ApplyAsync(admin, Child()));
        await SectionAsync("apply a workflow that reads a record, two messages and the child", readerId,
            async () => await ApplyAsync(admin, Reader($"{Prefix} reader", admin.UserId)) + await NamesAsync(readerId, XrmdFixture.AdminName));
        await SectionAsync("apply it unchanged, with what it reads", readerId, () => ApplyAsync(admin, Reader($"{Prefix} reader", admin.UserId)));
        await SectionAsync("export the reading workflow as yaml", readerId, () => ExportAsync(admin, $"{Prefix} reader", "yaml"));

        // Set state.
        await SectionAsync("set state by name", workflowId, () => SetStateAsync(admin, $"{Prefix} workflow", activate: false));
        await SectionAsync("set state by id", workflowId, () => SetStateAsync(admin, workflowId.ToString(), activate: true));
        await SectionAsync("set state to the state it has", workflowId, () => SetStateAsync(admin, workflowId.ToString(), activate: true));

        // List (the processes of this test: the database of the collection holds others).
        await SectionAsync("list all", workflowId, () => ListAsync(admin, null, null));
        await SectionAsync("list by kind", workflowId, () => ListAsync(admin, "businessRule", null));
        await SectionAsync("list by table", workflowId, () => ListAsync(admin, null, Order));

        // Export.
        await SectionAsync("export as yaml by name", workflowId, () => ExportAsync(admin, $"{Prefix} workflow", "yaml"));
        await SectionAsync("export as yaml by id", workflowId, () => ExportAsync(admin, workflowId.ToString(), "yaml"));
        await SectionAsync("export as xaml by name", workflowId, () => ExportAsync(admin, $"{Prefix} workflow", "xaml"));
        await SectionAsync("export as xaml by id", workflowId, () => ExportAsync(admin, workflowId.ToString(), "xaml"));

        // A second user, of a role with user-depth process privileges, on the process of the first.
        var objectId = Guid.NewGuid();
        var user = await CreateUserAsync(fx, await RootBusinessUnitAsync(fx), objectId);
        await GrantAsync(fx, user, team: false, ("prvReadWorkflow", DepthMask.Basic), ("prvCreatepb_AuthTwinLog", DepthMask.Basic));
        _known.Add((user, "{seconduser}"));
        _known.Add((objectId, "{seconduseraad}"));
        var second = await TestServices.CallerAsync(fx.App.Services, objectId);
        await SectionAsync("second user: apply", workflowId, () => ApplyAsync(second, Workflow("Changed again")));
        await SectionAsync("second user: export by name", workflowId, () => ExportAsync(second, $"{Prefix} workflow", "yaml"));
        await SectionAsync("second user: export by id", workflowId, () => ExportAsync(second, workflowId.ToString(), "yaml"));
        await SectionAsync("second user: list", workflowId, () => ListAsync(second, null, null));
        await SectionAsync("second user: set state by name", workflowId, () => SetStateAsync(second, $"{Prefix} workflow", activate: false));
        await SectionAsync("second user: set state by id", workflowId, () => SetStateAsync(second, workflowId.ToString(), activate: false));

        // A third user, of a role with organization-depth process privileges, applies the reading workflow under a name of its own.
        var authorObjectId = Guid.NewGuid();
        var author = await CreateUserAsync(fx, await RootBusinessUnitAsync(fx), authorObjectId);
        await GrantAsync(fx, author, team: false, ("prvCreateWorkflow", DepthMask.Global), ("prvReadWorkflow", DepthMask.Global),
            ("prvWriteWorkflow", DepthMask.Global), ("prvCreatepb_AuthTwinLog", DepthMask.Basic));
        _known.Add((author, "{thirduser}"));
        _known.Add((authorObjectId, "{thirduseraad}"));
        var third = await TestServices.CallerAsync(fx.App.Services, authorObjectId);
        var authorReaderId = WorkflowIdentity.IdOf(Xrmd.Schema.WorkflowKind.Workflow, Order, $"{Prefix} reader of the third user");
        await SectionAsync("third user: apply the reading workflow under its own name", authorReaderId,
            async () => await ApplyAsync(third, Reader($"{Prefix} reader of the third user", admin.UserId))
                + await NamesAsync(authorReaderId, XrmdFixture.AdminName));

        // Names and formats that name nothing, or several processes.
        await SectionAsync("export of an unknown name", workflowId, () => ExportAsync(admin, $"{Prefix} nothing", "yaml"));
        // On task: its id sorts after the workflow's on every provider, so the refusal lists the two ids in the same order.
        var twinRuleId = WorkflowIdentity.IdOf(Xrmd.Schema.WorkflowKind.BusinessRule, "task", $"{Prefix} workflow");
        await SectionAsync("apply a business rule of the workflow's name", twinRuleId,
            () => ApplyAsync(admin, Rule($"{Prefix} workflow", "task", "subject", "description")));
        await SectionAsync("export of an ambiguous name", workflowId, () => ExportAsync(admin, $"{Prefix} workflow", "yaml"));
        await SectionAsync("set state of an ambiguous name", workflowId, () => SetStateAsync(admin, $"{Prefix} workflow", activate: false));
        await SectionAsync("export in an unknown format", workflowId, () => ExportAsync(admin, workflowId.ToString(), "json"));

        AssertTwin("requests.txt", Normalized());
    }

    private static readonly SemaphoreSlim LogLock = new(1, 1);

    private static async Task EnsureDumpLogAsync(IMetadataStore store)
    {
        await LogLock.WaitAsync();
        try
        {
            if (store.GetTable(DumpLog) is not null) return;
            var log = new Microsoft.Xrm.Sdk.Metadata.EntityMetadata
            {
                LogicalName = DumpLog, SchemaName = "pb_AuthTwinLog", OwnershipType = Microsoft.Xrm.Sdk.Metadata.OwnershipTypes.UserOwned,
            };
            log.SetAttributes([new Microsoft.Xrm.Sdk.Metadata.MemoAttributeMetadata { LogicalName = "pb_data", SchemaName = "pb_Data", MaxLength = 1048576 }]);
            await store.CreateEntityAsync(log,
                new Microsoft.Xrm.Sdk.Metadata.StringAttributeMetadata { LogicalName = "pb_name", SchemaName = "pb_Name", MaxLength = 200 });
        }
        finally
        {
            LogLock.Release();
        }
    }

    // ---- the answers of the model entry ----------------------------------------------------------------------------------------

    /// <summary>
    /// The authoring service reads the answers of the pipeline's model entry (S.2h1b, Decision 5): for a definition applied as the
    /// admin, the export as XAML is the stored XAML, the list of the kind on its table holds it once with its state, and its activation
    /// answers <c>activated</c>. Only the public answers of <see cref="WorkflowAuthoring"/> are read.
    /// </summary>
    [Fact]
    public async Task Authoring_reads_the_model_answers()
    {
        var admin = await AdminAsync();
        var name = $"{Prefix} model answers";
        var yaml = $$"""
            kind: workflow
            name: {{name}}
            entity: {{Order}}
            mode: realtime
            trigger:
              create: true
            steps:
              - create: { entity: task, set: { subject: Model, regardingobjectid: { record: primary } } }

            """;
        var applied = await AuthoringAsync(a => a.ApplyAsync(admin, yaml, new ApplyOptions(null, false, false), default));
        applied.Errors.Should().BeEmpty();
        applied.Action.Should().Be(ApplyAction.Created);
        var id = applied.Id;

        var stored = await AuthoringTestHelper.ScalarAsync(fx, $"SELECT [{S.Xaml}] FROM data.[{S.Table}] WHERE [{S.WorkflowId}] = @id", ("@id", id));
        var xaml = await AuthoringAsync(a => a.ExportAsync(admin, id.ToString(), "xaml", default));
        xaml.Should().NotBeNullOrEmpty();
        xaml.Should().Be(stored as string);

        var listed = (await AuthoringAsync(a => a.ListAsync(admin, "workflow", Order, default))).Where(s => s.Id == id).ToList();
        listed.Should().ContainSingle();
        listed[0].Should().Be(new WorkflowSummary(id, name, "workflow", Order, "realtime", WorkflowAuthoring.DraftState, 0));

        var activated = await AuthoringAsync(a => a.SetStateAsync(admin, id.ToString(), true, default));
        activated.State.Should().Be(WorkflowAuthoring.ActivatedState);
        activated.Id.Should().Be(id);
    }

    // ---- the core message table ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Every message of the core a perform action step may call has its arguments in xrmverse's table (S.2h1b, Decision 9(e)): each name
    /// of the core's messages (<c>CoreOperations.CoreMessages</c>, read by reflection) that it does not answer outside the pipeline
    /// (<c>CoreOperations.NonPipelineMessages</c>), and SetState, is in <see cref="CoreMessageArguments.Known"/>. A message added to the
    /// core later fails here until its entry is written.
    /// </summary>
    [Fact]
    public void Every_pipeline_core_message_is_known()
    {
        static IReadOnlySet<string> Names(string field) =>
            (IReadOnlySet<string>)typeof(CoreOperations).GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        var outside = Names("NonPipelineMessages");
        var missing = Names("CoreMessages").Where(m => !outside.Contains(m)).Append("SetState")
            .Where(m => !CoreMessageArguments.Known.Contains(m)).Order(StringComparer.Ordinal).ToList();
        missing.Should().BeEmpty("every core message a perform action step may call needs its entry in CoreMessageArguments; missing: {0}",
            string.Join(", ", missing));
    }

    // ---- the documents ---------------------------------------------------------------------------------------------------------

    private static string Workflow(string subject, string mode = "realtime", string? description = null, string? updateColumns = null) => $$"""
        kind: workflow
        name: {{Prefix}} workflow
        entity: {{Order}}
        {{(description is null ? "" : $"description: {description}\n")}}mode: {{mode}}
        trigger:
          create: true
        {{(updateColumns is null ? "" : $"  update: {{ columns: [{updateColumns}] }}\n")}}steps:
          - create: { entity: task, set: { subject: {{subject}}, regardingobjectid: { record: primary }, prioritycode: 2 } }

        """;

    private static string Child() => $$"""
        kind: workflow
        name: {{Prefix}} child
        entity: {{Order}}
        mode: realtime
        childProcess: true
        steps:
          - stop: { status: canceled }

        """;

    /// <summary>A workflow whose compile reads the real environment: a user's primary name, Assign's and a custom API's arguments, a child.</summary>
    private static string Reader(string name, Guid user) => $$"""
        kind: workflow
        name: {{name}}
        entity: {{Order}}
        mode: realtime
        trigger:
          create: true
        steps:
          - performAction: { message: Assign, target: primary, inputs: { Assignee: { lookup: systemuser, id: {{user:D}} } } }
          - performAction: { message: {{ApiName}}, inputs: { Factor: 2.5 } }
          - startChild: { workflow: {{Prefix}} child }

        """;

    /// <summary>The custom API the reading workflow calls: a decimal <c>Factor</c> in, a decimal <c>Score</c> out.</summary>
    private async Task<Guid> CustomApiAsync()
    {
        var api = await Admin.CreateAsync(new Entity(CustomApiTables.Api)
        {
            ["uniquename"] = ApiName, ["name"] = ApiName, ["bindingtype"] = new OptionSetValue(0), ["isfunction"] = false,
            ["allowedcustomprocessingsteptype"] = new OptionSetValue(0),
        });
        await Admin.CreateAsync(new Entity(CustomApiTables.RequestParameter)
        {
            ["uniquename"] = "Factor", ["name"] = "Factor", ["type"] = new OptionSetValue((int)CustomApiType.Decimal), ["isoptional"] = false,
            ["customapiid"] = new EntityReference(CustomApiTables.Api, api),
        });
        await Admin.CreateAsync(new Entity(CustomApiTables.ResponseProperty)
        {
            ["uniquename"] = "Score", ["name"] = "Score", ["type"] = new OptionSetValue((int)CustomApiType.Decimal),
            ["customapiid"] = new EntityReference(CustomApiTables.Api, api),
        });
        fx.App.Services.GetRequiredService<Xrmd.Pipeline.CustomApis.CustomApiRegistry>().Invalidate();
        return api;
    }

    private static string Rule(string name, string entity = Order, string field = "xrmv_amount", string errorField = "xrmv_status") => $$"""
        kind: businessRule
        name: {{name}}
        entity: {{entity}}
        steps:
          - if:
              when: { field: {{field}}, op: null }
              then:
                - showError: { field: {{errorField}}, message: A value is missing }

        """;

    private static string Action() => $$"""
        kind: action
        name: {{Prefix}} action
        entity: {{Order}}
        message: xrmv_AuthoringTwin
        steps:
          - update: { record: primary, set: { xrmv_name: acted } }

        """;

    // ---- the calls -------------------------------------------------------------------------------------------------------------

    private Task<Caller> AdminAsync() => TestServices.CallerAsync(fx.App.Services, fx.AdminObjectId);

    private async Task<T> AuthoringAsync<T>(Func<WorkflowAuthoring, Task<T>> call)
    {
        await using var scope = fx.App.Services.CreateAsyncScope();
        return await call(scope.ServiceProvider.GetRequiredService<WorkflowAuthoring>());
    }

    private async Task<string> ApplyAsync(Caller caller, string yaml, string? solution = null, bool activate = false, bool dryRun = false)
    {
        var r = await AuthoringAsync(a => a.ApplyAsync(caller, yaml, new ApplyOptions(solution, activate, dryRun), default));
        var text = new StringBuilder("apply:\n");
        text.Append("  Id: ").Append(r.Id.ToString("D")).Append('\n')
            .Append("  Name: ").Append(r.Name).Append('\n')
            .Append("  Action: ").Append(r.Action).Append('\n')
            .Append("  State: ").Append(r.State).Append('\n')
            .Append("  StateChanged: ").Append(r.StateChanged).Append('\n')
            .Append("  AssumedShapes: [").Append(string.Join(", ", r.AssumedShapes)).Append("]\n")
            .Append("  Errors:");
        foreach (var e in r.Errors)
            text.Append("\n    ").Append(e.At is { } at ? $"{at.Line}:{at.Column}" : "-:-").Append(": ").Append(OneLine(e.Message));
        return text.ToString();
    }

    private async Task<string> SetStateAsync(Caller caller, string nameOrId, bool activate) =>
        "set state:\n  " + Summary(await AuthoringAsync(a => a.SetStateAsync(caller, nameOrId, activate, default)));

    private async Task<string> ListAsync(Caller caller, string? kind, string? entity)
    {
        var all = await AuthoringAsync(a => a.ListAsync(caller, kind, entity, default));
        var text = new StringBuilder("list (the processes of this test):");
        foreach (var summary in all.Where(s => s.Name.StartsWith(Prefix, StringComparison.Ordinal))) text.Append("\n  ").Append(Summary(summary));
        return text.ToString();
    }

    private async Task<string> ExportAsync(Caller caller, string nameOrId, string format)
    {
        var text = await AuthoringAsync(a => a.ExportAsync(caller, nameOrId, format, default));
        return format == "xaml"
            ? "export:\n  " + Later(text)
            : "export:\n" + string.Join("\n", text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').Select(l => "  " + l));
    }

    /// <summary>Whether the stored XAML of <paramref name="id"/> holds <paramref name="name"/> (a lookup literal's primary name).</summary>
    private async Task<string> NamesAsync(Guid id, string name)
    {
        var xaml = await AuthoringTestHelper.ScalarAsync(fx, $"SELECT [{S.Xaml}] FROM data.[{S.Table}] WHERE [{S.WorkflowId}] = @id", ("@id", id));
        return $"\nstored xaml holds \"{name}\": " + (xaml is string text ? text.Contains(name, StringComparison.Ordinal).ToString() : "no row");
    }

    private static string Summary(WorkflowSummary s) =>
        $"{s.Id:D} | {s.Name} | {s.Kind} | {s.Entity} | {s.Mode ?? "null"} | {s.State} | {s.UnsupportedSteps}";

    // ---- a section -------------------------------------------------------------------------------------------------------------

    /// <summary>Runs <paramref name="call"/> and writes its answer or fault, the row <paramref name="subject"/>, its new audit rows and the dumps.</summary>
    private async Task SectionAsync(string title, Guid subject, Func<Task<string>> call)
    {
        string answer;
        try
        {
            answer = await call();
        }
        catch (XrmdFaultException ex)
        {
            answer = $"fault: {ex.GetType().Name} code=0x{ex.ErrorCode:X8} status={ex.HttpStatus} message={OneLine(ex.Message)}";
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException)
        {
            answer = $"exception: {ex.GetType().Name} message={OneLine(ex.Message)}";
        }
        _file.Append("=== ").Append(title).Append(" ===\n").Append(answer).Append('\n');
        await RowAsync(subject);
        await AuditAsync(subject);
        await StepsAsync();
    }

    private async Task RowAsync(Guid id)
    {
        await using var scope = fx.App.Services.CreateAsyncScope();
        await using var conn = await TestProvider.OpenAsync(fx.ConnectionString);
        var core = scope.ServiceProvider.GetRequiredService<IPipelineCore>();
        var row = (await core.RetrieveImageAsync(new RecordReference { LogicalName = S.Table, Id = id }, null, new DataSession(conn, null), default))?.ToSdk();
        if (row is null)
        {
            _file.Append("row: none\n");
            return;
        }
        _file.Append("row: ").Append(id.ToString("D")).Append('\n');
        foreach (var column in RowColumns)
            _file.Append("  ").Append(column).Append(": ")
                .Append(row.Attributes.TryGetValue(column, out var value) ? column == S.Xaml && value is string xaml ? Later(xaml) : Value(value) : "absent")
                .Append('\n');
    }

    /// <summary>
    /// The audit rows on <paramref name="id"/> not shown yet, by creation time (then action and operation): action, operation, table,
    /// users, time, the changed columns and the change data (its long strings hashed).
    /// </summary>
    private async Task AuditAsync(Guid id)
    {
        _file.Append("audit:\n");
        await using var conn = await TestProvider.OpenAsync(fx.ConnectionString);
        await using var cmd = TestSql.Command(conn,
            "SELECT auditid, action, operation, objecttypecode, userid, callinguserid, createdon, attributemask, changedata FROM data.audit " +
            "WHERE objectid = @id ORDER BY createdon, action, operation");
        cmd.Parameters.AddWithValue("@id", id);
        await using var rd = await cmd.ExecuteReaderAsync();
        string Int(int i) => rd.IsDBNull(i) ? "null" : Convert.ToInt32(rd.GetValue(i), CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        string Text(int i) => rd.IsDBNull(i) ? "null" : Convert.ToString(rd.GetValue(i), CultureInfo.InvariantCulture)!;
        while (await rd.ReadAsync())
        {
            if (!_audits.Add(rd.GetGuid(0))) continue;
            _file.Append("  action ").Append(Int(1)).Append(" operation ").Append(Int(2)).Append(" objecttypecode ").Append(Text(3))
                .Append(" userid ").Append(Text(4)).Append(" callinguserid ").Append(Text(5)).Append(" createdon ")
                .Append(rd.IsDBNull(6) ? "null" : "{date}").Append('\n')
                .Append("    attributemask: ").Append(Text(7)).Append('\n')
                .Append("    changedata: ").Append(rd.IsDBNull(8) ? "null" : LongJsonString.Replace(OneLine(rd.GetString(8)), m => "\"" + Later(m.Groups[1].Value) + "\""))
                .Append('\n');
        }
    }

    /// <summary>Takes the dumps written so far (and removes them), by creation order: the message, stage, primary table and input parameters of each.</summary>
    private async Task StepsAsync()
    {
        var dumps = new List<(int Seq, string Data)>();
        await using (var conn = await TestProvider.OpenAsync(fx.ConnectionString))
        {
            await using var cmd = TestSql.Command(conn, $"SELECT pb_data FROM data.{DumpLog}");
            await using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
            {
                var data = (rd.IsDBNull(0) ? "" : rd.GetString(0)).Replace("\r\n", "\n");
                var eol = data.IndexOf('\n');
                dumps.Add((int.Parse(data[..eol].Replace("Seq: ", ""), CultureInfo.InvariantCulture), data[(eol + 1)..]));
            }
        }
        await AuthoringTestHelper.ExecAsync(fx, $"DELETE FROM data.{DumpLog};");
        _file.Append("steps:\n");
        foreach (var (_, data) in dumps.OrderBy(d => d.Seq))
        {
            var lines = data.Split('\n');
            string Part(string name) => lines.FirstOrDefault(l => l.StartsWith("  " + name + ": ", StringComparison.Ordinal))?[(name.Length + 4)..] ?? "absent";
            _file.Append("  --- ").Append(Part("MessageName")).Append(" | ").Append(Part("Stage")).Append(" | ").Append(Part("PrimaryEntityName")).Append(" ---\n");
            var start = Array.FindIndex(lines, l => l.StartsWith("  InputParameters:", StringComparison.Ordinal));
            if (start < 0) continue;
            _file.Append("  ").Append(lines[start]).Append('\n');
            for (var i = start + 1; i < lines.Length && lines[i].StartsWith("    ", StringComparison.Ordinal); i++)
            {
                var m = LongText.Match(lines[i]);
                _file.Append("  ").Append(m.Success ? m.Groups[1].Value + Later(m.Groups[2].Value) : lines[i]).Append('\n');
            }
        }
    }

    // ---- text ------------------------------------------------------------------------------------------------------------------

    /// <summary>A value of the stored row with its CLR type name (S.2h1b, Decision 7).</summary>
    private static string Value(object? value) => value switch
    {
        null => "null",
        string s => "String:\"" + OneLine(s) + "\"",
        Guid g => "Guid:" + g.ToString("D"),
        OptionSetValue o => "OptionSetValue:" + o.Value.ToString(CultureInfo.InvariantCulture),
        EntityReference r => $"EntityReference:{r.LogicalName}:{r.Id:D}",
        IFormattable f => value.GetType().Name + ":" + f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.GetType().Name + ":" + value,
    };

    /// <summary>A long text, hashed by <see cref="Normalized"/> once its ids and dates are normalised.</summary>
    private static string Later(string text) => "\u0001" + text.Replace("\u0001", "").Replace("\u0002", "") + "\u0002";

    /// <summary>A long text (a XAML) by its SHA-256 and length.</summary>
    private static string Hashed(string text) =>
        $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))} ({text.Length} chars)";

    private static string OneLine(string text) => text.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n");

    /// <summary>The file with the known ids named, the others numbered {id1}... and the identity tokens @1... in first-seen order.</summary>
    private string Normalized()
    {
        var ids = new Dictionary<Guid, string>();
        foreach (var (id, name) in _known) ids.TryAdd(id, name);
        var tokens = new Dictionary<string, string>();
        var text = TokenPattern.Replace(_file.ToString(), m =>
        {
            if (!tokens.TryGetValue(m.Value, out var n)) tokens[m.Value] = n = "@" + (tokens.Count + 1);
            return n;
        });
        text = GuidPattern.Replace(text, m =>
        {
            var id = Guid.Parse(m.Value);
            if (id == Guid.Empty) return "{empty}";
            if (!ids.TryGetValue(id, out var n)) ids[id] = n = "{id" + (ids.Count(i => i.Value.StartsWith("{id", StringComparison.Ordinal)) + 1) + "}";
            return n;
        });
        // Then the dates, then the long texts by their hash (S.2h1b, Decision 7).
        text = DatePattern.Replace(text, "{date}");
        return Pending.Replace(text, m => Hashed(m.Groups[1].Value));
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }

    private static void AssertTwin(string name, string text)
    {
        var path = Path.Combine(RepositoryRoot(), "tests", "fixtures", "workflow-authoring-twin", name);
        var actual = Encoding.UTF8.GetBytes(text);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) stream.Write(actual);
            Assert.Fail($"twin file {name} written, review and commit");
        }

        // Compare as text first: a difference is readable; then the bytes.
        Encoding.UTF8.GetString(File.ReadAllBytes(path)).Should().Be(text);
        File.ReadAllBytes(path).Should().Equal(actual);
    }
}
