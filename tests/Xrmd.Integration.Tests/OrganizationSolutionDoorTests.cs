using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions.Sdk;
using Xrmd.Admin.Migration;
using Xrmd.Core;
using Xrmd.Model.Messages;
using Xrmd.Solution;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using ApiProbe = Xrmd.Integration.Tests.WebApiCustomApiProbeTests;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;
using Probe = Xrmd.Integration.Tests.WebApiSolutionProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c5c: the organization service's model door (<see cref="OrganizationService.ExecuteAsync(ModelRequest, CancellationToken)"/>) takes
/// ImportSolution, ImportSolutionAsync, ExportSolution, UninstallSolutionAsync, StageAndUpgrade, StageAndUpgradeAsync, DeleteAndPromote
/// and DeleteAndPromoteAsync, names compared ordinal, and answers as <c>ExecuteAsync(OrganizationRequest)</c> answers the same requests.
/// Each case runs twice on the same arrangement, once through the SDK member with the SDK request and once through the door with its model
/// twin (<see cref="ModelTwin"/>); both runs must write the same text: the answer (the SDK answer read into the model; an exported file as
/// its entries) or the fault, then the probe's solutions, their <c>solutioncomponent</c> rows and layers, and the <c>importjob</c> and
/// <c>asyncoperation</c> rows the run wrote, after the call and after the queued jobs ran; ids by role (S.2f6c5c, Decisions 2 and 5). The
/// solutions are those of <see cref="WebApiSolutionProbeTests"/>, on an organization database of the test's own; the world's ids are
/// <c>d0d0d0d0-0000-4000-8000-000f6c5c{n:D4}</c> 3000 to 6999. The service is the host's, taken from a request scope of the caller; under
/// the migration lock it is one of the test's own with a test-owned <see cref="MigrationLock"/>.
/// </summary>
[Collection("xrmd")]
public sealed class OrganizationSolutionDoorTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Unmanaged = Probe.Unmanaged, Managed = Probe.Managed, Unknown = Probe.Unknown;

    /// <summary>Who calls: the administrator, the administrator in an open change set, or the administrator while the organization is locked for a migration.</summary>
    private enum Who
    {
        Admin,
        ChangeSet,
        Locked,
    }

    /// <summary>The state a case starts from; <see cref="State.Any"/> leaves the state of the case before.</summary>
    private enum State
    {
        Any,
        Unmanaged,
        Managed,
        Holding,
        ManagedTwo,
        NotInstalled,
    }

    /// <summary>One run's fixed ids, taken from the run's own range (<paramref name="ids"/>), each named by role when taken.</summary>
    private sealed class Lane(Probe.World ids)
    {
        public Dictionary<Guid, string> Roles { get; } = [];

        public Guid Take(string role)
        {
            var id = ids.Take(role);
            Roles[id] = role;
            return id;
        }
    }

    /// <summary>A case: the SDK request (made once per run), the state it starts from, and the caller.</summary>
    private sealed record Case(string Name, Func<Lane, OrganizationRequest> Sdk, State From = State.Any, Who Who = Who.Admin);

    /// <summary>
    /// The model value the Web API reads for an SDK value of the solution parameter kinds (S.2f6c5c, Decision 6 and the ruling on
    /// <c>StageSolutionUploadId</c>): a <see cref="SolutionParameters"/> is a <see cref="SolutionStagingValue"/> (the empty id read as no
    /// id), a <see cref="LayerDesiredOrder"/> or an <see cref="ExportComponentsParams"/> an <see cref="OpaqueValue"/> of that name; any
    /// other value as <see cref="SdkMessages.ToModel(OrganizationRequest)"/> gives it.
    /// </summary>
    private static object? ModelValueOf(object? sdkValue, object? converted) => sdkValue switch
    {
        SolutionParameters p => new SolutionStagingValue
        {
            StagedUploadId = p.StageSolutionUploadId == Guid.Empty ? null : p.StageSolutionUploadId,
            ComponentOptions = p.SolutionComponentOptions?.Select(_ => new OpaqueValue("SolutionComponentOption")).ToList(),
        },
        LayerDesiredOrder => new OpaqueValue("LayerDesiredOrder"),
        ExportComponentsParams => new OpaqueValue("ExportComponentsParams"),
        _ => converted,
    };

    /// <summary>The model twin of <paramref name="request"/>: its <see cref="SdkMessages.ToModel(OrganizationRequest)"/>, the values of <see cref="ModelValueOf"/>.</summary>
    private static ModelRequest ModelTwin(OrganizationRequest request)
    {
        var model = request.ToModel();
        foreach (var (name, value) in request.Parameters) model.Parameters[name] = ModelValueOf(value, model.Parameters[name]);
        return model;
    }

    private static OrganizationRequest Plain(string name, params (string Key, object? Value)[] parameters)
    {
        var request = new OrganizationRequest(name);
        foreach (var (key, value) in parameters) request[key] = value;
        return request;
    }

    // ==== arrangement and rows ======================================================================================================

    /// <summary>Brings the probe's solutions to <paramref name="state"/>, as the administrator through the SDK member.</summary>
    private static async Task ArrangeAsync(CoreScenarioKit kit, Probe.World world, State state)
    {
        switch (state)
        {
            case State.Unmanaged:
                if (await kit.ScalarAsync($"SELECT solutionid FROM data.solution WHERE uniquename = '{Unmanaged}'") is not Guid)
                    await kit.Admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = Probe.UnmanagedFile() });
                break;
            case State.Managed or State.Holding:
                await world.EnsureAsync(holding: state == State.Holding);
                break;
            case State.ManagedTwo:
                await world.EnsureAsync(holding: false);
                await kit.Admin.ExecuteAsync(new StageAndUpgradeRequest { CustomizationFile = Probe.ManagedFile("2.0.0.0") });
                break;
            case State.NotInstalled:
                await world.EnsureAsync(holding: false);
                await kit.Admin.ExecuteAsync(new UninstallSolutionAsyncRequest { SolutionUniqueName = Managed });
                await world.RunJobsAsync();
                break;
        }
        await world.RunJobsAsync();
        kit.Cache.Invalidate();
    }

    private static async Task<HashSet<Guid>> IdsAsync(CoreScenarioKit kit, string sql) =>
        [.. (await TestSql.RowsAsync(kit.ConnectionString, sql)).Select(r => (Guid)r[0]!)];

    /// <summary>
    /// The probe's solutions (version, managed, publisher, rank, id), their <c>solutioncomponent</c> rows and the layers of the probe's
    /// solutions and choices (components by choice name), the <c>importjob</c> and <c>asyncoperation</c> rows not in
    /// <paramref name="importJobsBefore"/> and <paramref name="jobsBefore"/>; each block in a stable order.
    /// </summary>
    private static async Task<string> RowsAsync(CoreScenarioKit kit, HashSet<Guid> importJobsBefore, HashSet<Guid> jobsBefore)
    {
        var cs = kit.ConnectionString;
        var text = new StringBuilder("  rows:\n");
        void Block(string name, List<string> lines)
        {
            lines.Sort(StringComparer.Ordinal);
            text.Append("  ").Append(name).Append(':').Append(lines.Count == 0 ? " none\n" : "\n");
            foreach (var line in lines) text.Append(line).Append('\n');
        }
        var solutions = new List<string>();
        foreach (var r in await TestSql.RowsAsync(cs,
                     "SELECT s.uniquename, s.version, s.ismanaged, p.uniquename, r.segment, r.sub, s.solutionid FROM data.solution s " +
                     "LEFT JOIN data.publisher p ON p.publisherid = s.publisherid LEFT JOIN meta.solution_rank r ON r.solution_id = s.solutionid " +
                     "WHERE s.uniquename LIKE 'f6c5c%'"))
            solutions.Add($"    {Probe.Cell(r[0])}: version {Probe.Cell(r[1])}, ismanaged {Probe.Cell(r[2])}, publisher {Probe.Cell(r[3])}, rank {Probe.Cell(r[4])}/{Probe.Cell(r[5])}, " +
                          $"solutionid {Probe.Cell(r[6])}");
        Block("solutions", solutions);
        var names = new Dictionary<Guid, string>();
        foreach (var r in await TestSql.RowsAsync(cs, "SELECT metadata_id, name FROM meta.optionset WHERE name LIKE 'new_f6c5c%'"))
            if (r[0] is Guid g) names[g] = "choice " + (string)r[1]!;
        string Component(object? id) => id is Guid g ? names.GetValueOrDefault(g, "another component") : Probe.Cell(id);
        var components = new List<string>();
        foreach (var r in await TestSql.RowsAsync(cs,
                     "SELECT s.uniquename, sc.objectid, sc.componenttype, sc.rootcomponentbehavior FROM data.solutioncomponent sc " +
                     "JOIN data.solution s ON s.solutionid = sc.solutionid WHERE s.uniquename LIKE 'f6c5c%'"))
            components.Add($"    {Probe.Cell(r[0])}: {Component(r[1])}, componenttype {Probe.Cell(r[2])}, rootcomponentbehavior {Probe.Cell(r[3])}");
        Block("solutioncomponent", components);
        var layers = new List<string>();
        foreach (var r in await TestSql.RowsAsync(cs,
                     "SELECT l.object_id, s.uniquename, l.component_type, l.layer_order, l.payload FROM meta.component_layer l " +
                     $"LEFT JOIN data.solution s ON s.solutionid = l.solution_id WHERE s.uniquename LIKE 'f6c5c%' OR l.object_id IN ({Probe.InList(names.Keys)})"))
            layers.Add($"    {Component(r[0])}: {Probe.Cell(r[1])}, component_type {Probe.Cell(r[2])}, layer_order {Probe.Cell(r[3])}, " +
                       (r[4] is null or DBNull ? "no payload" : "a payload"));
        Block("layers", layers);
        var importJobs = new List<string>();
        foreach (var r in await TestSql.RowsAsync(cs,
                     "SELECT importjobid, name, solutionname, solutionid, progress, startedon, completedon, data FROM data.importjob " +
                     "ORDER BY startedon, solutionname, name, importjobid"))
            if (!importJobsBefore.Contains((Guid)r[0]!))
                importJobs.Add($"    {Probe.Cell(r[0])}: name {Probe.Cell(r[1])}, solutionname {Probe.Cell(r[2])}, solutionid {Probe.Cell(r[3])}, progress {Probe.Cell(r[4])}, " +
                               $"startedon {Probe.Set(r[5])}, completedon {Probe.Set(r[6])}\n      data {Probe.Log(r[7])}");
        text.Append("  importjob:").Append(importJobs.Count == 0 ? " none\n" : "\n");
        foreach (var line in importJobs) text.Append(line).Append('\n');
        var jobs = new List<string>();
        foreach (var r in await TestSql.RowsAsync(cs,
                     "SELECT asyncoperationid, operationtype, name, messagename, statecode, statuscode, data, message, errorcode, ownerid, " +
                     "xrmverse_importjobid, completedon FROM data.asyncoperation ORDER BY createdon, operationtype, name, asyncoperationid"))
            if (!jobsBefore.Contains((Guid)r[0]!))
                jobs.Add($"    {Probe.Cell(r[0])}: operationtype {Probe.Cell(r[1])}, name {Probe.Cell(r[2])}, messagename {Probe.Cell(r[3])}, statecode {Probe.Cell(r[4])}, " +
                         $"statuscode {Probe.Cell(r[5])}, owner {Probe.Cell(r[9])}, importjob {Probe.Cell(r[10])}, completedon {Probe.Set(r[11])}, errorcode {Probe.Cell(r[8])}\n" +
                         $"      data {Probe.JobData(r[6])}\n      message {Probe.Cell(r[7])}");
        text.Append("  asyncoperation:").Append(jobs.Count == 0 ? " none\n" : "\n");
        foreach (var line in jobs) text.Append(line).Append('\n');
        return text.ToString();
    }

    private static readonly Regex AnyGuid = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.CultureInvariant);

    /// <summary>Each id of <paramref name="text"/> by role: the run's fixed ids by their role, any other by the order it first appears.</summary>
    private static string ByRole(string text, Lane lane)
    {
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, role) in lane.Roles) seen[id.ToString("D")] = "{" + role + "}";
        return AnyGuid.Replace(text, m =>
        {
            if (!seen.TryGetValue(m.Value, out var name)) seen[m.Value] = name = "{id " + (seen.Count - lane.Roles.Count + 1).ToString(CultureInfo.InvariantCulture) + "}";
            return name;
        });
    }

    /// <summary>The answer as <see cref="CoreDump.ValueText"/> writes it, an exported file written <c>{exported file}</c> then its entries.</summary>
    private static string AnswerText(ModelResponse answer)
    {
        byte[]? exported = null;
        if (answer.Results.TryGetValue("ExportSolutionFile", out var file) && file is byte[] bytes)
        {
            exported = bytes;
            answer.Results["ExportSolutionFile"] = "{exported file}";
        }
        var text = CoreDump.ValueText("answer", answer, fixedDates: true);
        return exported is null ? text : text + "  exported file:\n" + Probe.FileText(exported);
    }

    /// <summary>One run of a case: the arrangement, the call and its answer or fault, the rows, the queued jobs run, the rows again; ids by role.</summary>
    private async Task<string> RunAsync(CoreScenarioKit kit, Probe.World world, Probe.World laneIds, Guid lockRun, Case c, bool door)
    {
        await ArrangeAsync(kit, world, c.From);
        var importJobsBefore = await IdsAsync(kit, "SELECT importjobid FROM data.importjob");
        var jobsBefore = await IdsAsync(kit, "SELECT asyncoperationid FROM data.asyncoperation");
        var lane = new Lane(laneIds);
        var sdkRequest = c.Sdk(lane);
        var modelRequest = door ? ModelTwin(sdkRequest) : null;
        var text = new StringBuilder();
        async Task<ModelResponse> CallAsync(OrganizationService service) =>
            door ? await service.ExecuteAsync(modelRequest!) : (await service.ExecuteAsync(sdkRequest)).ToModel();
        try
        {
            var answer = c.Who switch
            {
                Who.Locked => await CallAsync(new WebApiFileProbeTests(fx, output).LockedService(kit, Locked(lockRun))),
                Who.ChangeSet => await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, async (service, changeSet) =>
                {
                    await changeSet.BeginAsync(CancellationToken.None);
                    try
                    {
                        return await CallAsync(service);
                    }
                    finally
                    {
                        await changeSet.DisposeAsync();
                    }
                }),
                _ => await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) => CallAsync(service)),
            };
            text.Append(AnswerText(answer));
        }
        catch (Exception ex)
        {
            text.Append("fault: ").Append(FaultText(Unwrap(ex))).Append('\n');
        }
        kit.Cache.Invalidate();
        text.Append(await RowsAsync(kit, importJobsBefore, jobsBefore));
        text.Append(await world.RunJobsAsync());
        text.Append(await RowsAsync(kit, importJobsBefore, jobsBefore));
        return ByRole(text.ToString(), lane);
    }

    private static MigrationLock Locked(Guid run)
    {
        var migrationLock = new MigrationLock();
        migrationLock.Set(run);
        return migrationLock;
    }

    /// <summary>Runs every case of a section through the SDK member, then through the door, appending each difference.</summary>
    private async Task CompareAsync(CoreScenarioKit kit, Probe.World world, (Probe.World Sdk, Probe.World Door) laneIds, Guid lockRun, string section,
        IReadOnlyList<Case> cases, StringBuilder differences)
    {
        foreach (var c in cases)
        {
            var sdk = await RunAsync(kit, world, laneIds.Sdk, lockRun, c, door: false);
            var door = await RunAsync(kit, world, laneIds.Door, lockRun, c, door: true);
            output.WriteLine($"=== {section}: {c.Name} ===\n{sdk}");
            if (sdk != door)
                differences.Append("=== ").Append(section).Append(": ").Append(c.Name).Append(" ===\n--- SDK member\n").Append(sdk)
                    .Append("--- model door\n").Append(door);
        }
    }

    // ==== Door_answers_like_the_sdk_edge_for_solutions ===============================================================================

    /// <summary>
    /// S.2f6c5c, Decisions 2 and 5. Section <c>answers</c>: one success of each operation as the administrator (the import of the
    /// unmanaged solution over itself with its options, typed and plain; its async form with an import job id; the export, plain and
    /// typed; the uninstall of the managed solution; StageAndUpgrade from 1.0 to 2.0 and of a solution not installed and its async form;
    /// the holding 2.0; DeleteAndPromote and its async form). Section <c>faults</c>, as the administrator: each message with no parameter,
    /// the edge inputs the readers refuse or accept (a file over 95 MB, refused options, two refused options in both orders, values of
    /// another CLR type, empty names), the importer's, exporter's and promoter's own refusals (a file that is not a solution, an unknown,
    /// managed or system solution, no holding solution, 2.0 over 2.0, the uninstall of an unmanaged solution), then each message in an
    /// open change set and while the organization is locked for a migration.
    /// </summary>
    [Fact]
    public async Task Door_answers_like_the_sdk_edge_for_solutions()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await Probe.StartAsync(fx);
        // The world 3000 to 3049, the SDK runs' ids 3050 to 4999, the door runs' ids 5050 to 6999.
        var world = new Probe.World(kit, 3000, 3049);
        var laneIds = (Sdk: new Probe.World(kit, 3050, 4999), Door: new Probe.World(kit, 5050, 6999));
        (await world.NoteJobsAsync()).Should().Be(0, "the probe's own database holds no job, so the test runs the queued jobs");
        var lockRun = world.Take("migration run");
        var differences = new StringBuilder();
        var one = new byte[] { 1 };
        var v2 = Probe.ManagedFile("2.0.0.0");

        // ---- answers -------------------------------------------------------------------------------------------------------------
        var answers = new List<Case>
        {
            new("ImportSolution, the unmanaged solution again with OverwriteUnmanagedCustomizations and PublishWorkflows", _ => Plain("ImportSolution",
                ("OverwriteUnmanagedCustomizations", true), ("PublishWorkflows", true), ("CustomizationFile", Probe.UnmanagedFile())), State.Unmanaged),
            new("ImportSolution, the typed request with an import job id", l => new ImportSolutionRequest
                { CustomizationFile = Probe.UnmanagedFile(), ImportJobId = l.Take("import job id") }, State.Unmanaged),
            new("ImportSolution, every accepted option", l => Plain("ImportSolution", ("OverwriteUnmanagedCustomizations", false), ("PublishWorkflows", false),
                ("CustomizationFile", Probe.UnmanagedFile()), ("ImportJobId", l.Take("import job id")), ("ConvertToManaged", false), ("SkipProductUpdateDependencies", true),
                ("HoldingSolution", false), ("SkipQueueRibbonJob", true), ("LayerDesiredOrder", null), ("AsyncRibbonProcessing", true),
                ("ComponentParameters", new EntityCollection()), ("IsTemplateMode", false), ("TemplateSuffix", ""),
                ("SolutionParameters", new SolutionParameters { SolutionComponentOptions = [] }), ("TemplateDisplayNamePrefix", "")), State.Unmanaged),
            new("ImportSolutionAsync, the unmanaged solution with an import job id", l => Plain("ImportSolutionAsync",
                ("CustomizationFile", Probe.UnmanagedFile()), ("ImportJobId", l.Take("import job id"))), State.Unmanaged),
            new("ImportSolutionAsync, the typed request", _ => new ImportSolutionAsyncRequest { CustomizationFile = Probe.UnmanagedFile() }, State.Unmanaged),
            new("ExportSolution, the unmanaged solution", _ => Plain("ExportSolution", ("SolutionName", Unmanaged)), State.Unmanaged),
            new("ExportSolution, the typed request with every setting false", _ => new ExportSolutionRequest
            {
                SolutionName = Unmanaged, Managed = false, ExportAutoNumberingSettings = false, ExportCalendarSettings = false, ExportCustomizationSettings = false,
                ExportEmailTrackingSettings = false, ExportGeneralSettings = false, ExportMarketingSettings = false, ExportOutlookSynchronizationSettings = false,
                ExportRelationshipRoles = false, ExportIsvConfig = false, ExportSales = false, ExportExternalApplications = false,
            }, State.Unmanaged),
            new("ExportSolution, every setting null, TargetVersion empty, ExportComponentsParams null", _ => Plain("ExportSolution", ("SolutionName", Unmanaged),
                ("Managed", null), ("ExportSales", null), ("TargetVersion", ""), ("ExportComponentsParams", null)), State.Unmanaged),
            new("UninstallSolutionAsync, the managed solution", _ => Plain("UninstallSolutionAsync", ("SolutionUniqueName", Managed)), State.Managed),
            new("StageAndUpgrade, from 1.0 to 2.0", _ => Plain("StageAndUpgrade", ("CustomizationFile", v2)), State.Managed),
            new("StageAndUpgrade, the typed request with an import job id, a solution not installed", l => new StageAndUpgradeRequest
                { CustomizationFile = v2, ImportJobId = l.Take("import job id") }, State.NotInstalled),
            new("StageAndUpgradeAsync, from 1.0 to 2.0 with an import job id", l => Plain("StageAndUpgradeAsync",
                ("CustomizationFile", v2), ("ImportJobId", l.Take("import job id")), ("SolutionParameters", new SolutionParameters())), State.Managed),
            new("ImportSolution, the managed 2.0 as a holding solution", _ => Plain("ImportSolution", ("CustomizationFile", v2), ("HoldingSolution", true)), State.Managed),
            new("ImportSolutionAsync, the managed 2.0 as a holding solution", _ => Plain("ImportSolutionAsync", ("CustomizationFile", v2), ("HoldingSolution", true)),
                State.Managed),
            new("DeleteAndPromote", _ => Plain("DeleteAndPromote", ("UniqueName", Managed)), State.Holding),
            new("DeleteAndPromote, the typed request", _ => new DeleteAndPromoteRequest { UniqueName = Managed }, State.Holding),
            new("DeleteAndPromoteAsync", _ => Plain("DeleteAndPromoteAsync", ("UniqueName", Managed)), State.Holding),
        };
        await CompareAsync(kit, world, laneIds, lockRun, "answers", answers, differences);

        // ---- faults, as the administrator ------------------------------------------------------------------------------------------
        var faults = new List<Case>();
        foreach (var name in Probe.Messages) faults.Add(new($"{name}, no parameter", _ => Plain(name)));
        foreach (var action in new[] { "ImportSolution", "ImportSolutionAsync", "StageAndUpgrade", "StageAndUpgradeAsync" })
        {
            OrganizationRequest B(params (string, object?)[] more) => Plain(action, [("CustomizationFile", one), .. more]);
            faults.AddRange([
                new($"{action}, CustomizationFile empty", _ => Plain(action, ("CustomizationFile", Array.Empty<byte>()))),
                new($"{action}, CustomizationFile a string", _ => Plain(action, ("CustomizationFile", "AQ=="))),
                new($"{action}, a file over 95 MB", _ => Plain(action, ("CustomizationFile", new byte[SolutionImporter.MaxCustomizationFileBytes + 1]))),
                new($"{action}, a file of one byte", _ => B()),
                new($"{action}, ConvertToManaged true", _ => B(("ConvertToManaged", true))),
                new($"{action}, ConvertToManaged \"true\"", _ => B(("ConvertToManaged", "true"))),
                new($"{action}, ComponentParameters of one", _ => B(("ComponentParameters", new EntityCollection([new Entity("connectionreference")])))),
                new($"{action}, ComponentParameters of one untyped record", _ => B(("ComponentParameters", new EntityCollection([new Entity()])))),
                new($"{action}, SolutionParameters an upload id", l => B(("SolutionParameters", new SolutionParameters { StageSolutionUploadId = l.Take("upload id") }))),
                new($"{action}, SolutionParameters the empty upload id", _ => B(("SolutionParameters", new SolutionParameters { StageSolutionUploadId = Guid.Empty }))),
                new($"{action}, SolutionParameters an option", _ => B(("SolutionParameters", new SolutionParameters { SolutionComponentOptions = [new SolutionComponentOption()] }))),
                new($"{action}, IsTemplateMode true", _ => B(("IsTemplateMode", true))),
                new($"{action}, TemplateSuffix \"x\"", _ => B(("TemplateSuffix", "x"))),
                new($"{action}, TemplateDisplayNamePrefix \"x\"", _ => B(("TemplateDisplayNamePrefix", "x"))),
                new($"{action}, LayerDesiredOrder", _ => B(("LayerDesiredOrder", new LayerDesiredOrder()))),
                new($"{action}, ImportJobId the empty guid", _ => B(("ImportJobId", Guid.Empty))),
                new($"{action}, ConvertToManaged true, then ComponentParameters of one", _ => B(("ConvertToManaged", true),
                    ("ComponentParameters", new EntityCollection([new Entity()])))),
                new($"{action}, LayerDesiredOrder, then SolutionParameters an upload id", l => B(("LayerDesiredOrder", new LayerDesiredOrder()),
                    ("SolutionParameters", new SolutionParameters { StageSolutionUploadId = l.Take("upload id") }))),
                new($"{action}, CustomizationFile empty and ConvertToManaged true", _ => Plain(action, ("ConvertToManaged", true), ("CustomizationFile", Array.Empty<byte>()))),
            ]);
        }
        faults.AddRange([
            new("StageAndUpgrade, 2.0 over 2.0", _ => Plain("StageAndUpgrade", ("CustomizationFile", v2)), State.ManagedTwo),
            new("StageAndUpgradeAsync, 2.0 over 2.0", _ => Plain("StageAndUpgradeAsync", ("CustomizationFile", v2)), State.ManagedTwo),
            new("ExportSolution, Managed true", _ => Plain("ExportSolution", ("SolutionName", Unmanaged), ("Managed", true))),
            new("ExportSolution, ExportSales \"true\"", _ => Plain("ExportSolution", ("SolutionName", Unmanaged), ("ExportSales", "true"))),
            new("ExportSolution, Managed an Int32 1", _ => Plain("ExportSolution", ("SolutionName", Unmanaged), ("Managed", 1))),
            new("ExportSolution, TargetVersion \"9.2\"", _ => Plain("ExportSolution", ("SolutionName", Unmanaged), ("TargetVersion", "9.2"))),
            new("ExportSolution, ExportComponentsParams", _ => Plain("ExportSolution", ("SolutionName", Unmanaged), ("ExportComponentsParams", new ExportComponentsParams()))),
            new("ExportSolution, an unknown parameter", _ => Plain("ExportSolution", ("SolutionName", Unmanaged), ("Foo", 1))),
            new("ExportSolution, Managed true, then TargetVersion \"9.2\"", _ => Plain("ExportSolution", ("SolutionName", Unmanaged), ("Managed", true), ("TargetVersion", "9.2"))),
            new("ExportSolution, TargetVersion \"9.2\", then Managed true", _ => Plain("ExportSolution", ("SolutionName", Unmanaged), ("TargetVersion", "9.2"), ("Managed", true))),
            new("ExportSolution, SolutionName empty", _ => Plain("ExportSolution", ("SolutionName", ""))),
            new("ExportSolution, SolutionName an Int32", _ => Plain("ExportSolution", ("SolutionName", 5))),
            new("ExportSolution, an unknown solution", _ => Plain("ExportSolution", ("SolutionName", Unknown))),
            new("ExportSolution, Default", _ => Plain("ExportSolution", ("SolutionName", "Default"))),
            new("ExportSolution, the managed solution", _ => Plain("ExportSolution", ("SolutionName", Managed)), State.Managed),
            new("UninstallSolutionAsync, SolutionUniqueName empty", _ => Plain("UninstallSolutionAsync", ("SolutionUniqueName", ""))),
            new("UninstallSolutionAsync, SolutionUniqueName an Int32", _ => Plain("UninstallSolutionAsync", ("SolutionUniqueName", 5))),
            new("UninstallSolutionAsync, an unknown solution", _ => Plain("UninstallSolutionAsync", ("SolutionUniqueName", Unknown))),
            new("UninstallSolutionAsync, the unmanaged solution", _ => Plain("UninstallSolutionAsync", ("SolutionUniqueName", Unmanaged)), State.Unmanaged),
            new("UninstallSolutionAsync, solutionuniquename in another casing", _ => Plain("UninstallSolutionAsync", ("solutionuniquename", Managed)), State.Managed),
        ]);
        foreach (var promote in new[] { "DeleteAndPromote", "DeleteAndPromoteAsync" })
            faults.AddRange([
                new($"{promote}, UniqueName empty", _ => Plain(promote, ("UniqueName", ""))),
                new($"{promote}, UniqueName an Int32", _ => Plain(promote, ("UniqueName", 5))),
                new($"{promote}, an unknown solution", _ => Plain(promote, ("UniqueName", Unknown))),
                new($"{promote}, no holding solution", _ => Plain(promote, ("UniqueName", Managed)), State.Managed),
            ]);
        foreach (var who in new[] { Who.ChangeSet, Who.Locked })
        {
            var prefix = who == Who.ChangeSet ? "a change set: " : "locked: ";
            faults.AddRange([
                new(prefix + "ImportSolution", _ => Plain("ImportSolution", ("CustomizationFile", Probe.UnmanagedFile())), State.Unmanaged, who),
                new(prefix + "ImportSolutionAsync", _ => Plain("ImportSolutionAsync", ("CustomizationFile", Probe.UnmanagedFile())), State.Unmanaged, who),
                new(prefix + "ExportSolution", _ => Plain("ExportSolution", ("SolutionName", Unmanaged)), State.Unmanaged, who),
                new(prefix + "UninstallSolutionAsync", _ => Plain("UninstallSolutionAsync", ("SolutionUniqueName", Managed)), State.Managed, who),
                new(prefix + "StageAndUpgrade", _ => Plain("StageAndUpgrade", ("CustomizationFile", v2)), State.Managed, who),
                new(prefix + "StageAndUpgradeAsync", _ => Plain("StageAndUpgradeAsync", ("CustomizationFile", v2)), State.Managed, who),
                new(prefix + "DeleteAndPromote", _ => Plain("DeleteAndPromote", ("UniqueName", Managed)), State.Holding, who),
                new(prefix + "DeleteAndPromoteAsync", _ => Plain("DeleteAndPromoteAsync", ("UniqueName", Managed)), State.Holding, who),
                new(prefix + "ImportSolution, no parameter", _ => Plain("ImportSolution"), State.Any, who),
                new(prefix + "ExportSolution, Managed true", _ => Plain("ExportSolution", ("SolutionName", Unmanaged), ("Managed", true)), State.Any, who),
            ]);
        }
        await CompareAsync(kit, world, laneIds, lockRun, "faults", faults, differences);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{nameof(Door_answers_like_the_sdk_edge_for_solutions)}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));
        differences.ToString().Should().BeEmpty("the model door answers as the SDK edge for the solution actions");
    }

    // ==== Solution_names_pass_the_door_filter ========================================================================================

    /// <summary>
    /// Each of the eight names, as a request with no parameter, answers through the door what <c>ExecuteAsync(OrganizationRequest)</c>
    /// answers (the same fault type, code, status and text), never the door's <see cref="NotSupportedException"/>. <c>importSolution</c>,
    /// <c>EXPORTSOLUTION</c>, <c>deleteandpromote</c> and <c>ExecuteAsync</c> are refused by the door with that exception, its text
    /// unchanged (names compared ordinal); a custom API of the arrangement of <see cref="OrganizationCustomApiDoorTests"/> still passes
    /// (S.2f6c5c, Decision 5). The API takes the ids 9250 to 9299 of <see cref="ApiProbe.Fixed"/>.
    /// </summary>
    [Fact]
    public async Task Solution_names_pass_the_door_filter()
    {
        await using var kit = await ApiProbe.StartAsync(fx);
        var apis = new ApiProbe.World(fx, kit, 9250, 9299);
        await apis.ForgetRangeAsync();
        try
        {
            foreach (var name in Probe.Messages)
            {
                var sdk = await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) =>
                    OutcomeAsync(async () => (await service.ExecuteAsync(new OrganizationRequest(name))).ToModel()));
                var door = await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) =>
                    OutcomeAsync(() => service.ExecuteAsync(new ModelRequest { Name = name })));
                door.Should().NotStartWith(nameof(NotSupportedException), name);
                door.Should().Be(sdk, name);
            }
            foreach (var name in new[] { "importSolution", "EXPORTSOLUTION", "deleteandpromote", "ExecuteAsync" })
                await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) => RefusedAsync(service, name));

            await apis.ApisAsync(ApiProbe.Global);
            var api = await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) => OutcomeAsync(() =>
                service.ExecuteAsync(new ModelRequest { Name = ApiProbe.Global.UniqueName, Parameters = { ["Text"] = "f6c5c door" } })));
            api.Should().NotStartWith(nameof(NotSupportedException));
        }
        finally
        {
            await apis.ForgetAsync();
        }
    }

    /// <summary>Checks that the door refuses <paramref name="name"/> with its <see cref="NotSupportedException"/>, the text unchanged.</summary>
    private static async Task<bool> RefusedAsync(OrganizationService service, string name)
    {
        var call = () => service.ExecuteAsync(new ModelRequest { Name = name, Parameters = { ["UniqueName"] = Unknown } });
        (await call.Should().ThrowExactlyAsync<NotSupportedException>(name)).Which.Message.Should()
            .Be($"The model door of the organization service does not take '{name}' yet: use the SDK member.");
        return true;
    }

    /// <summary>The answer of <paramref name="call"/> (its results by <see cref="CoreDump.ValueText"/>) or its fault, on one text.</summary>
    private static async Task<string> OutcomeAsync(Func<Task<ModelResponse>> call)
    {
        try
        {
            return CoreDump.ValueText("answer", await call(), fixedDates: true);
        }
        catch (Exception ex)
        {
            return FaultText(Unwrap(ex));
        }
    }
}
