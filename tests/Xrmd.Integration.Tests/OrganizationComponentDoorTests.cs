using System.Diagnostics;
using System.Globalization;
using System.Text;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions.Sdk;
using Xrmd.Admin.Migration;
using Xrmd.Core;
using Xrmd.Solution;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using ApiProbe = Xrmd.Integration.Tests.WebApiCustomApiProbeTests;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;
using Probe = Xrmd.Integration.Tests.WebApiComponentProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c5b1: the organization service's model door (<see cref="OrganizationService.ExecuteAsync(ModelRequest, CancellationToken)"/>) takes
/// PublishXml, PublishAllXml, AddSolutionComponent and RemoveSolutionComponent, names compared ordinal, and answers as
/// <c>ExecuteAsync(OrganizationRequest)</c> answers the requests the Web API's routes of the four operations send today. Each case runs
/// twice on fresh solutions, once through the SDK member and once through the door with the model twin of a fresh copy of the same request
/// (<see cref="SdkMessages.ToModel(OrganizationRequest)"/>); both runs must write the same text: the answer (the SDK answer read into the
/// model) or the fault, the request after the call and the <c>solutioncomponent</c> rows of the probe's components. The components are
/// those of <see cref="WebApiComponentProbeTests"/> (its table kept, its choice, web resource and process made by this test); the world
/// (the components and the members; ids <c>d0d0d0d0-0000-4000-8000-000f6c5b{n:D4}</c> 3000 to 3049) is shared by both runs, and each run
/// makes its own three solutions (case n of the SDK member's run takes its ids from 3050 + 3 n, of the door's from 5050 + 3 n), so the
/// two runs compare equal when they behave alike (S.2f6c5b1, Decisions 2 to 5). The service is the host's, taken from a request scope of
/// the caller; under the migration lock it is one of the test's own with a test-owned <see cref="MigrationLock"/>.
/// </summary>
[Collection("xrmd")]
public sealed class OrganizationComponentDoorTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    /// <summary>The ids of a run of one case: <c>Span</c> ids from the lane's start plus <c>Span</c> times the case's rank.</summary>
    private const int Span = 3, SdkLane = 3050, DoorLane = 5050, Cases = (4999 - SdkLane + 1) / Span;

    private const string Solution = Probe.Solution, Other = Probe.Other, Managed = Probe.Managed;

    private const int TableType = ComponentType.Entity, ColumnType = ComponentType.Attribute, ChoiceType = ComponentType.OptionSet,
        WebResource = ComponentType.WebResource, ProcessType = ComponentType.Workflow, Relationship = ComponentType.Relationship,
        EntityRelationship = ComponentType.EntityRelationship, Unsupported = 300;

    private const string ParameterXml = "<importexportxml><entities><entity>" + Probe.Table + "</entity></entities></importexportxml>";

    // ==== the probe's components and fresh solutions (shared with MetadataWriteTwinTests) ============================================

    private static string InList(IEnumerable<Guid> ids)
    {
        var list = ids.Select(i => "'" + i.ToString("D") + "'").ToList();
        return list.Count == 0 ? "NULL" : string.Join(", ", list);
    }

    /// <summary>
    /// The probe's components (<see cref="Probe.World.ArrangeAsync"/>) with the world's own three solutions removed again (each run makes
    /// its own); returns the ids of the <c>solutioncomponent</c> rows of the components at that point, which the runs leave in place.
    /// </summary>
    internal static async Task<HashSet<Guid>> ArrangeComponentsAsync(CoreScenarioKit kit, Probe.World world)
    {
        await world.ArrangeAsync();
        var solutions = InList(world.Solutions.Keys);
        await kit.ExecAsync($"DELETE FROM data.solutioncomponent WHERE solutionid IN ({solutions})");
        await kit.ExecAsync($"DELETE FROM data.solution WHERE solutionid IN ({solutions})");
        world.Solutions.Clear();
        var rows = await TestSql.RowsAsync(kit.ConnectionString,
            $"SELECT solutioncomponentid FROM data.solutioncomponent WHERE objectid IN ({InList(world.Objects.Keys)})");
        return rows.Select(r => (Guid)r[0]!).ToHashSet();
    }

    /// <summary>
    /// The solutions <see cref="Probe.Solution"/>, <see cref="Probe.Other"/> and <see cref="Probe.Managed"/> (marked managed in SQL) made
    /// with the ids <paramref name="ids"/>, under the probe's publisher, and named in the world's rows.
    /// </summary>
    internal static async Task SolutionsAsync(CoreScenarioKit kit, Probe.World world, IReadOnlyList<Guid> ids)
    {
        var publisher = (Guid)(await kit.ScalarAsync($"SELECT publisherid FROM data.publisher WHERE uniquename = '{TestPublishers.All[0].UniqueName}'"))!;
        string[] names = [Solution, Other, Managed];
        for (var i = 0; i < names.Length; i++)
        {
            await kit.Admin.CreateAsync(new Entity("solution", ids[i])
            {
                ["uniquename"] = names[i], ["friendlyname"] = names[i], ["version"] = "1.0.0.0", ["publisherid"] = new EntityReference("publisher", publisher),
            });
            world.Solutions[ids[i]] = names[i];
        }
        await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.solution SET ismanaged = @m WHERE solutionid = @id", ("@m", true), ("@id", ids[2]));
    }

    /// <summary>
    /// Removes the solutions <paramref name="ids"/> and every <c>solutioncomponent</c> row a run left: the rows of those solutions and the
    /// rows of the probe's components that are not in <paramref name="baseline"/> (their <c>Default</c> membership as arranged).
    /// </summary>
    internal static Task DropSolutionsAsync(CoreScenarioKit kit, Probe.World world, IReadOnlyList<Guid> ids, HashSet<Guid> baseline)
    {
        var solutions = InList(ids);
        var kept = baseline.Count == 0 ? "" : $" AND solutioncomponentid NOT IN ({InList(baseline)})";
        return StepsAsync(
            () => kit.ExecAsync($"DELETE FROM data.solutioncomponent WHERE solutionid IN ({solutions})"),
            () => kit.ExecAsync($"DELETE FROM data.solutioncomponent WHERE objectid IN ({InList(world.Objects.Keys)}){kept}"),
            () => kit.ExecAsync($"DELETE FROM data.solution WHERE solutionid IN ({solutions})"),
            () =>
            {
                foreach (var id in ids) world.Solutions.Remove(id);
                return Task.CompletedTask;
            });
    }

    // ==== the cases ==================================================================================================================

    /// <summary>
    /// Who calls: the administrator, a member with the privileges, a member without them, the non-member, the administrator in an open
    /// change set, or the administrator while the organization is locked for a migration.
    /// </summary>
    private enum Who
    {
        Admin,
        Member,
        Other,
        NonMember,
        ChangeSet,
        Locked,
    }

    /// <summary>
    /// A case: the SDK request as the route builds it, whether the SDK run is expected to fault (null when the two runs are only compared),
    /// what the solutions hold before the call (added through the SDK member as the administrator) and the caller.
    /// </summary>
    private sealed record Case(string Name, Func<Probe.World, OrganizationRequest> Sdk, bool? Faults,
        Func<Probe.World, OrganizationRequest[]>? Before = null, Who Who = Who.Admin);

    /// <summary>The shared world: the components, their rows as arranged, the members and the migration run.</summary>
    private sealed class World(Probe.World components, HashSet<Guid> baseline, Guid memberOid, Guid otherOid, Guid lockRun)
    {
        private int _cases;

        public Probe.World Components => components;

        public HashSet<Guid> Baseline => baseline;

        public Guid MemberOid => memberOid;

        public Guid OtherOid => otherOid;

        public Guid LockRun => lockRun;

        /// <summary>The rank of the next case: both of its runs take the ids of that rank in their lane.</summary>
        public int NextCase()
        {
            if (_cases >= Cases)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Case {_cases} is past the end of the lanes."));
            return _cases++;
        }
    }

    private string Normalize(CoreScenarioKit kit, string text) => new WebApiFileProbeTests(fx, output).Normalize(kit, text);

    /// <summary>
    /// One run of a case: the run's three solutions made in its own range of ids, what they hold before the call added, then the call and
    /// the answer or the fault, the request after the call and the <c>solutioncomponent</c> rows of the probe's components, normalised. The
    /// solutions and every row the run left are removed after it.
    /// </summary>
    private async Task<string> RunAsync(CoreScenarioKit kit, World w, int rank, Case c, bool door)
    {
        var first = (door ? DoorLane : SdkLane) + rank * Span;
        var ids = new Probe.World(kit, first, first + Span - 1);
        Guid[] solutions = [ids.Take(Solution), ids.Take(Other), ids.Take(Managed)];
        try
        {
            await SolutionsAsync(kit, w.Components, solutions);
            foreach (var before in c.Before?.Invoke(w.Components) ?? [])
                await kit.Admin.ExecuteAsync(before);
            var sdkRequest = door ? null : c.Sdk(w.Components);
            var modelRequest = door ? c.Sdk(w.Components).ToModel() : null;
            var text = new StringBuilder();
            async Task<ModelResponse> CallAsync(OrganizationService service) =>
                door ? await service.ExecuteAsync(modelRequest!) : (await service.ExecuteAsync(sdkRequest!)).ToModel();
            ModelResponse? answer = null;
            try
            {
                answer = c.Who switch
                {
                    Who.Locked => await CallAsync(new WebApiFileProbeTests(fx, output).LockedService(kit, Locked(w))),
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
                    _ => await OrganizationCustomApiDoorTests.AsCallerAsync(kit, ObjectId(w, c.Who), (service, _) => CallAsync(service)),
                };
            }
            catch (Exception ex)
            {
                text.Append("fault: ").Append(FaultText(Unwrap(ex))).Append('\n');
            }
            if (answer is not null) text.Append(CoreDump.ValueText("answer", answer, fixedDates: true));
            // The SDK caller's request after the call, read into the model as the door's is built; the door's model request.
            text.Append(CoreDump.ValueText("request after the call", door ? modelRequest! : sdkRequest!.ToModel(), fixedDates: true));
            text.Append(await w.Components.RowsAsync());
            return Normalize(kit, text.ToString());
        }
        finally
        {
            await DropSolutionsAsync(kit, w.Components, solutions, w.Baseline);
        }
    }

    private Guid ObjectId(World w, Who who) => who switch
    {
        Who.Member => w.MemberOid,
        Who.Other => w.OtherOid,
        Who.NonMember => NonMember,
        _ => fx.AdminObjectId,
    };

    private static MigrationLock Locked(World w)
    {
        var migrationLock = new MigrationLock();
        migrationLock.Set(w.LockRun);
        return migrationLock;
    }

    /// <summary>Runs every case of a section through the SDK member, then through the door, appending each difference.</summary>
    private async Task CompareAsync(CoreScenarioKit kit, World w, string section, IReadOnlyList<Case> cases, StringBuilder differences)
    {
        foreach (var c in cases)
        {
            var rank = w.NextCase();
            var sdk = await RunAsync(kit, w, rank, c, door: false);
            var door = await RunAsync(kit, w, rank, c, door: true);
            output.WriteLine($"=== {section}: {c.Name} ===\n{sdk}");
            if (c.Faults is { } faults && sdk.StartsWith("fault: ", StringComparison.Ordinal) != faults)
                differences.Append("=== ").Append(section).Append(": ").Append(c.Name).Append(" ===\nthe SDK run ")
                    .Append(faults ? "answers" : "faults").Append(", against the case's arrangement:\n").Append(sdk);
            if (sdk != door)
                differences.Append("=== ").Append(section).Append(": ").Append(c.Name).Append(" ===\n--- SDK member\n").Append(sdk)
                    .Append("--- model door\n").Append(door);
        }
    }

    // ==== the requests, as the routes build them ======================================================================================

    /// <summary>A plain request of <paramref name="name"/> with <paramref name="parameters"/> in order (the order the route reads them).</summary>
    private static OrganizationRequest Plain(string name, params (string Key, object? Value)[] parameters)
    {
        var request = new OrganizationRequest(name);
        foreach (var (key, value) in parameters) request[key] = value;
        return request;
    }

    private static OrganizationRequest Publish(string? xml = ParameterXml) => xml is null ? Plain("PublishXml") : Plain("PublishXml", ("ParameterXml", xml));

    private static OrganizationRequest Add(Guid id, int type, string solution = Solution, params (string Key, object? Value)[] more) =>
        Plain("AddSolutionComponent", [("ComponentId", id), ("ComponentType", type), ("SolutionUniqueName", solution), .. more]);

    /// <summary>RemoveSolutionComponent as the route builds it: <c>SolutionComponent</c> read as <c>ComponentId</c>, in body order.</summary>
    private static OrganizationRequest Remove(Guid id, int type, string solution = Solution) =>
        Plain("RemoveSolutionComponent", ("ComponentId", id), ("ComponentType", type), ("SolutionUniqueName", solution));

    // ==== Door_answers_like_the_sdk_edge_for_component_actions ========================================================================

    /// <summary>
    /// S.2f6c5b1, Decisions 2 to 5. Section <c>answers</c>: PublishXml (with <c>ParameterXml</c>, empty, without it) and PublishAllXml;
    /// AddSolutionComponent of each kind of the probe's components (the table with and without <c>AddRequiredComponents</c> and
    /// <c>DoNotIncludeSubcomponents</c>, a column, the global choice, the web resource, the process definition, a relationship as type 3 and
    /// 10), with every parameter, an empty <c>IncludedComponentSettingsValues</c>, the parameters in another order, a component the solution
    /// holds already; RemoveSolutionComponent of a component the solution holds (the web resource, the table added with its columns, a column
    /// the table brought, the process, a relationship); the four messages as every caller. Section <c>faults</c>, as the administrator: the
    /// inputs the route passes on that the message refuses (a required parameter missing, an empty, unknown or managed solution, an unknown
    /// component, an unsupported type, an activation, <c>AddRequiredComponents</c> that cannot be honoured, a non-empty
    /// <c>IncludedComponentSettingsValues</c>, a removal from <c>Default</c>, a component the solution does not hold), then each of the four
    /// messages in an open change set and while the organization is locked for a migration.
    /// </summary>
    [Fact]
    public async Task Door_answers_like_the_sdk_edge_for_component_actions()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await Probe.StartAsync(fx);
        var components = new Probe.World(kit, 3000, 3049);
        await new Probe.World(kit, 3000, 6999).ForgetRangeAsync();
        var differences = new StringBuilder();
        try
        {
            var baseline = await ArrangeComponentsAsync(kit, components);
            var memberOid = await components.UserAsync("member", "f6c5b door member", Probe.MemberPrivileges);
            var otherOid = await components.UserAsync("member without the privileges", "f6c5b door other", Probe.ReaderPrivileges);
            var w = new World(components, baseline, memberOid, otherOid, components.Take("migration run"));
            Who[] everyone = [Who.Admin, Who.Member, Who.Other, Who.NonMember];

            static OrganizationRequest[] HeldWebResource(Probe.World c) => [Add(c.WebResourceId, WebResource)];

            // ---- answers ------------------------------------------------------------------------------------------------------
            var answers = new List<Case>
            {
                new("PublishXml", _ => Publish(), false),
                new("PublishXml, ParameterXml empty", _ => Publish(""), false),
                new("PublishXml, without ParameterXml", _ => Publish(null), false),
                new("PublishAllXml", _ => Plain("PublishAllXml"), false),
                new("AddSolutionComponent, the web resource", c => Add(c.WebResourceId, WebResource), false),
                new("AddSolutionComponent, the web resource again", c => Add(c.WebResourceId, WebResource), false, HeldWebResource),
                new("AddSolutionComponent, every parameter", c => Add(c.WebResourceId, WebResource, Solution, ("AddRequiredComponents", false),
                    ("DoNotIncludeSubcomponents", false), ("IncludedComponentSettingsValues", Array.Empty<string>())), false),
                new("AddSolutionComponent, IncludedComponentSettingsValues empty", c => Add(c.WebResourceId, WebResource, Solution,
                    ("IncludedComponentSettingsValues", Array.Empty<string>())), false),
                new("AddSolutionComponent, the parameters in another order", c => Plain("AddSolutionComponent", ("SolutionUniqueName", Solution),
                    ("ComponentType", WebResource), ("ComponentId", c.WebResourceId)), false),
                new("AddSolutionComponent, the web resource into the other solution", c => Add(c.WebResourceId, WebResource, Other), false, HeldWebResource),
                new("AddSolutionComponent, the table", c => Add(c.TableId, TableType), false),
                new("AddSolutionComponent, the table with AddRequiredComponents", c => Add(c.TableId, TableType, Solution, ("AddRequiredComponents", true)), false),
                new("AddSolutionComponent, the table with DoNotIncludeSubcomponents", c => Add(c.TableId, TableType, Solution, ("DoNotIncludeSubcomponents", true)), false),
                new("AddSolutionComponent, the table with both", c => Add(c.TableId, TableType, Solution, ("AddRequiredComponents", true),
                    ("DoNotIncludeSubcomponents", true)), false),
                new("AddSolutionComponent, the table again without DoNotIncludeSubcomponents", c => Add(c.TableId, TableType), false,
                    c => [Add(c.TableId, TableType, Solution, ("DoNotIncludeSubcomponents", true))]),
                new("AddSolutionComponent, a column", c => Add(c.TextId, ColumnType), false),
                new("AddSolutionComponent, a column with DoNotIncludeSubcomponents", c => Add(c.TextId, ColumnType, Solution, ("DoNotIncludeSubcomponents", true)), false),
                new("AddSolutionComponent, the choice", c => Add(c.ChoiceId, ChoiceType), false),
                new("AddSolutionComponent, the choice with AddRequiredComponents", c => Add(c.ChoiceId, ChoiceType, Solution, ("AddRequiredComponents", true)), false),
                new("AddSolutionComponent, the web resource with AddRequiredComponents", c => Add(c.WebResourceId, WebResource, Solution,
                    ("AddRequiredComponents", true)), false),
                new("AddSolutionComponent, the process definition", c => Add(c.ProcessId, ProcessType), false),
                new("AddSolutionComponent, a relationship as type 3", c => Add(c.RelationshipId, Relationship), false),
                new("AddSolutionComponent, a relationship as type 10", c => Add(c.RelationshipId, EntityRelationship), false),
                new("RemoveSolutionComponent, the web resource", c => Remove(c.WebResourceId, WebResource), false, HeldWebResource),
                new("RemoveSolutionComponent, the parameters in another order", c => Plain("RemoveSolutionComponent", ("SolutionUniqueName", Solution),
                    ("ComponentType", WebResource), ("ComponentId", c.WebResourceId)), false, HeldWebResource),
                new("RemoveSolutionComponent, the table added with its columns", c => Remove(c.TableId, TableType), false,
                    c => [Add(c.TableId, TableType, Solution, ("AddRequiredComponents", true))]),
                new("RemoveSolutionComponent, a column the table brought", c => Remove(c.TextId, ColumnType), false,
                    c => [Add(c.TableId, TableType, Solution, ("AddRequiredComponents", true), ("DoNotIncludeSubcomponents", true))]),
                new("RemoveSolutionComponent, the process definition", c => Remove(c.ProcessId, ProcessType), false, c => [Add(c.ProcessId, ProcessType)]),
                new("RemoveSolutionComponent, a relationship as type 3", c => Remove(c.RelationshipId, Relationship), false,
                    c => [Add(c.RelationshipId, EntityRelationship)]),
                new("RemoveSolutionComponent, from the other solution", c => Remove(c.WebResourceId, WebResource, Other), false,
                    c => [Add(c.WebResourceId, WebResource), Add(c.WebResourceId, WebResource, Other)]),
            };
            foreach (var who in everyone.Skip(1))
            {
                var by = ", " + who;
                answers.AddRange([
                    new("PublishXml" + by, _ => Publish(), who == Who.Member ? false : null, null, who),
                    new("PublishAllXml" + by, _ => Plain("PublishAllXml"), who == Who.Member ? false : null, null, who),
                    new("AddSolutionComponent" + by, c => Add(c.WebResourceId, WebResource), who == Who.Member ? false : null, null, who),
                    new("AddSolutionComponent, the table with AddRequiredComponents" + by, c => Add(c.TableId, TableType, Solution, ("AddRequiredComponents", true)),
                        who == Who.Member ? false : null, null, who),
                    new("RemoveSolutionComponent" + by, c => Remove(c.WebResourceId, WebResource), who == Who.Member ? false : null, HeldWebResource, who),
                    new("RemoveSolutionComponent, a component the solution does not hold" + by, c => Remove(c.ChoiceId, ChoiceType), null, null, who),
                ]);
            }
            await CompareAsync(kit, w, "answers", answers, differences);

            // ---- faults, as the administrator ----------------------------------------------------------------------------------
            var faults = new List<Case>();
            foreach (var message in new[] { "AddSolutionComponent", "RemoveSolutionComponent" })
            {
                faults.AddRange([
                    new(message + ", no parameter", _ => Plain(message), true),
                    new(message + ", ComponentId missing", _ => Plain(message, ("ComponentType", WebResource), ("SolutionUniqueName", Solution)), true),
                    new(message + ", ComponentType missing", c => Plain(message, ("ComponentId", c.WebResourceId), ("SolutionUniqueName", Solution)), true),
                    new(message + ", SolutionUniqueName missing", c => Plain(message, ("ComponentId", c.WebResourceId), ("ComponentType", WebResource)), true),
                    new(message + ", SolutionUniqueName empty", c => Plain(message, ("ComponentId", c.WebResourceId), ("ComponentType", WebResource),
                        ("SolutionUniqueName", "")), true),
                    new(message + ", an unknown solution", c => Plain(message, ("ComponentId", c.WebResourceId), ("ComponentType", WebResource),
                        ("SolutionUniqueName", "f6c5bnosuch")), true),
                    new(message + ", the managed solution", c => Plain(message, ("ComponentId", c.WebResourceId), ("ComponentType", WebResource),
                        ("SolutionUniqueName", Managed)), true),
                    new(message + ", an unknown id", c => Plain(message, ("ComponentId", c.UnknownId), ("ComponentType", WebResource),
                        ("SolutionUniqueName", Solution)), true),
                    new(message + ", an unsupported type", c => Plain(message, ("ComponentId", c.WebResourceId), ("ComponentType", Unsupported),
                        ("SolutionUniqueName", Solution)), true),
                    new(message + ", ComponentId the empty GUID", _ => Plain(message, ("ComponentId", Guid.Empty), ("ComponentType", WebResource),
                        ("SolutionUniqueName", Solution)), true),
                ]);
            }
            faults.AddRange([
                new("AddSolutionComponent, IncludedComponentSettingsValues not empty", c => Add(c.WebResourceId, WebResource, Solution,
                    ("IncludedComponentSettingsValues", new[] { "x" })), true),
                new("AddSolutionComponent, IncludedComponentSettingsValues not empty on an unknown solution", c => Add(c.WebResourceId, WebResource, "f6c5bnosuch",
                    ("IncludedComponentSettingsValues", new[] { "x" })), true),
                new("AddSolutionComponent, an unknown id of a table", c => Add(c.UnknownId, TableType), true),
                new("AddSolutionComponent, the web resource as a table", c => Add(c.WebResourceId, TableType), true),
                new("AddSolutionComponent, the process activation", c => Add(c.ActivationId, ProcessType), true),
                new("AddSolutionComponent, a column with AddRequiredComponents", c => Add(c.TextId, ColumnType, Solution, ("AddRequiredComponents", true)), true),
                new("AddSolutionComponent, the process definition with AddRequiredComponents", c => Add(c.ProcessId, ProcessType, Solution,
                    ("AddRequiredComponents", true)), true),
                new("RemoveSolutionComponent, Default", c => Remove(c.WebResourceId, WebResource, "Default"), true),
                new("RemoveSolutionComponent, a component the solution does not hold", c => Remove(c.ChoiceId, ChoiceType), true),
                new("RemoveSolutionComponent, the web resource twice in a row (second call)", c => Remove(c.WebResourceId, WebResource), true,
                    c => [Add(c.WebResourceId, WebResource), Remove(c.WebResourceId, WebResource)]),
            ]);
            await CompareAsync(kit, w, "faults", faults, differences);
            // Each of the four messages in an open change set (rolled back), then while the organization is locked for a migration.
            foreach (var who in new[] { Who.ChangeSet, Who.Locked })
            {
                var prefix = who == Who.ChangeSet ? "a change set: " : "locked: ";
                await CompareAsync(kit, w, "faults", [
                    new(prefix + "PublishXml", _ => Publish(), true, null, who),
                    new(prefix + "PublishAllXml", _ => Plain("PublishAllXml"), true, null, who),
                    new(prefix + "AddSolutionComponent", c => Add(c.WebResourceId, WebResource), true, null, who),
                    new(prefix + "RemoveSolutionComponent", c => Remove(c.WebResourceId, WebResource), true, HeldWebResource, who),
                    new(prefix + "AddSolutionComponent, an unknown solution", c => Add(c.WebResourceId, WebResource, "f6c5bnosuch"), true, null, who),
                ], differences);
            }
        }
        finally
        {
            await components.ForgetAsync();
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{nameof(Door_answers_like_the_sdk_edge_for_component_actions)}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));
        differences.ToString().Should().BeEmpty("the model door answers as the SDK edge for the publish and solution component actions");
    }

    // ==== Component_names_pass_the_door_filter =======================================================================================

    /// <summary>
    /// Each of the four names, as a request with no parameter, answers through the door what <c>ExecuteAsync(OrganizationRequest)</c>
    /// answers (the same answer, or the same fault type, code, status and text), never the door's <see cref="NotSupportedException"/>.
    /// <c>publishXml</c>, <c>PUBLISHALLXML</c>, <c>addSolutionComponent</c> and <c>removesolutioncomponent</c> are refused by the door with
    /// that exception, its text unchanged (names compared ordinal); a custom API of the arrangement of
    /// <see cref="OrganizationCustomApiDoorTests"/> still passes (S.2f6c5b1, Decision 4). InsertOptionValue and UpdateOptionValue pass the
    /// door since S.2f6c5b2 (<see cref="OrganizationOptionValueDoorTests"/> checks them and their casings). The API takes the ids 9150 to 9199
    /// of <see cref="ApiProbe.Fixed"/>.
    /// </summary>
    [Fact]
    public async Task Component_names_pass_the_door_filter()
    {
        await using var kit = await ApiProbe.StartAsync(fx);
        var apis = new ApiProbe.World(fx, kit, 9150, 9199);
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
            foreach (var name in new[] { "publishXml", "PUBLISHALLXML", "addSolutionComponent", "removesolutioncomponent" })
                await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) => RefusedAsync(service, name));

            await apis.ApisAsync(ApiProbe.Global);
            var api = await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) => OutcomeAsync(() =>
                service.ExecuteAsync(new ModelRequest { Name = ApiProbe.Global.UniqueName, Parameters = { ["Text"] = "f6c5b door" } })));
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
        var call = () => service.ExecuteAsync(new ModelRequest { Name = name });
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
