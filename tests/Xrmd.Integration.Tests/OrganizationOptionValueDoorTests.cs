using System.Diagnostics;
using System.Globalization;
using System.Text;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions.Sdk;
using Xrmd.Admin.Migration;
using Xrmd.Core;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using ApiProbe = Xrmd.Integration.Tests.WebApiCustomApiProbeTests;
using Label = Microsoft.Xrm.Sdk.Label;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;
using Probe = Xrmd.Integration.Tests.WebApiOptionValueProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c5b2: the organization service's model door (<see cref="OrganizationService.ExecuteAsync(ModelRequest, CancellationToken)"/>) takes
/// InsertOptionValue and UpdateOptionValue, names compared ordinal, and answers as <c>ExecuteAsync(OrganizationRequest)</c> answers the
/// requests the Web API's routes of the two operations send today. Each case runs twice on the probe's components set back before each
/// run (<see cref="OptionValueTwinTests.Components"/>), once through the SDK member with the request as the route builds it and once
/// through the door with <see cref="OptionValueTwinTests.ShimRequest"/> of a fresh copy of the same request; both runs must write the same
/// text: the answer (the SDK answer read into the model) or the fault, the option set and columns read back, and the
/// <c>solutioncomponent</c> rows and layers of the probe's components (S.2f6c5b2, Decisions 4 and 6). The components are those of
/// <see cref="WebApiOptionValueProbeTests"/>; the world's ids are <c>d0d0d0d0-0000-4000-8000-00f6c5b2{n:D4}</c> 3000 to 6999. The service
/// is the host's, taken from a request scope of the caller; under the migration lock it is one of the test's own with a test-owned
/// <see cref="MigrationLock"/>.
/// </summary>
[Collection("xrmd")]
public sealed class OrganizationOptionValueDoorTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Table = Probe.Table, Pick = Probe.Pick, Multi = Probe.Multi, Choice = Probe.Choice, Solution = Probe.Solution;

    private const int One = Probe.One, Two = Probe.Two;

    private static Label Lbl(string text, int language = 1033) => Probe.Lbl(text, language);

    /// <summary>
    /// Who calls: the administrator, the probe's three members, the non-member, the administrator in an open change set, or the
    /// administrator while the organization is locked for a migration.
    /// </summary>
    private enum Who
    {
        Admin,
        Customizer,
        Choices,
        Reader,
        NonMember,
        ChangeSet,
        Locked,
    }

    /// <summary>A case: the SDK request as the route builds it (parameters in body order), whether the SDK run is expected to fault (null when the
    /// two runs are only compared), and the caller.</summary>
    private sealed record Case(string Name, Func<OrganizationRequest> Sdk, bool? Faults, Who Who = Who.Admin);

    /// <summary>The shared world: the components and the callers' object ids by role.</summary>
    private sealed record World(OptionValueTwinTests.Components Components, Dictionary<Who, Guid> ObjectIds, Guid LockRun);

    private static OrganizationRequest Plain(string name, params (string Key, object? Value)[] parameters)
    {
        var request = new OrganizationRequest(name);
        foreach (var (key, value) in parameters) request[key] = value;
        return request;
    }

    private string Normalize(CoreScenarioKit kit, string text) => new WebApiFileProbeTests(fx, output).Normalize(kit, text);

    /// <summary>One run of a case: the components set back, the call and its answer or fault, then what the components hold, normalised.</summary>
    private async Task<string> RunAsync(CoreScenarioKit kit, World w, Case c, bool door)
    {
        await w.Components.ResetAsync();
        var sdkRequest = door ? null : c.Sdk();
        var modelRequest = door ? OptionValueTwinTests.ShimRequest(c.Sdk()) : null;
        var text = new StringBuilder();
        async Task<ModelResponse> CallAsync(OrganizationService service) =>
            door ? await service.ExecuteAsync(modelRequest!) : (await service.ExecuteAsync(sdkRequest!)).ToModel();
        try
        {
            var answer = c.Who switch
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
                _ => await OrganizationCustomApiDoorTests.AsCallerAsync(kit, w.ObjectIds[c.Who], (service, _) => CallAsync(service)),
            };
            text.Append(CoreDump.ValueText("answer", answer, fixedDates: true));
        }
        catch (Exception ex)
        {
            text.Append("fault: ").Append(FaultText(Unwrap(ex))).Append('\n');
        }
        text.Append(await w.Components.StateAsync());
        return Normalize(kit, text.ToString());
    }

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
            var sdk = await RunAsync(kit, w, c, door: false);
            var door = await RunAsync(kit, w, c, door: true);
            output.WriteLine($"=== {section}: {c.Name} ===\n{sdk}");
            if (c.Faults is { } faults && sdk.StartsWith("fault: ", StringComparison.Ordinal) != faults)
                differences.Append("=== ").Append(section).Append(": ").Append(c.Name).Append(" ===\nthe SDK run ")
                    .Append(faults ? "answers" : "faults").Append(", against the case's arrangement:\n").Append(sdk);
            if (sdk != door)
                differences.Append("=== ").Append(section).Append(": ").Append(c.Name).Append(" ===\n--- SDK member\n").Append(sdk)
                    .Append("--- model door\n").Append(door);
        }
    }

    // ==== Door_answers_like_the_sdk_edge_for_option_values ===========================================================================

    /// <summary>
    /// S.2f6c5b2, Decisions 4 and 6. Section <c>answers</c>: InsertOptionValue on the global choice, the Picklist and the MultiSelectPicklist
    /// (without <c>Value</c>, with one, with a <c>Description</c>, a colour, an empty colour, <c>SolutionUniqueName</c>, every parameter, the
    /// parameters in another order) and UpdateOptionValue on those and on the kept <c>statuscode</c> (the label with and without
    /// <c>MergeLabels</c>, a second language, the description, the colour and its clear, <c>SolutionUniqueName</c>); the two messages as every
    /// caller on a global and a column target, a new option on the kept <c>statuscode</c> and on a system table's choice as each member.
    /// Section <c>faults</c>, as the administrator: the inputs the route passes on that the message refuses, then each message in an open
    /// change set and while the organization is locked for a migration.
    /// </summary>
    [Fact]
    public async Task Door_answers_like_the_sdk_edge_for_option_values()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await Probe.StartAsync(fx);
        var probe = new Probe.World(kit, 3000, 3099);
        await new Probe.World(kit, 3000, 6999).ForgetRangeAsync();
        var components = new OptionValueTwinTests.Components(kit, probe);
        var differences = new StringBuilder();
        try
        {
            await components.ArrangeAsync();
            var callers = await probe.CallersAsync(fx);
            var w = new World(components, new Dictionary<Who, Guid>
            {
                [Who.Admin] = callers[0].ObjectId, [Who.Customizer] = callers[1].ObjectId, [Who.Choices] = callers[2].ObjectId,
                [Who.Reader] = callers[3].ObjectId, [Who.NonMember] = callers[4].ObjectId,
            }, probe.Take("migration run"));

            (string, object?)[] global = [("OptionSetName", Choice)];
            (string, object?)[] Column(string name, string table = Table) => [("EntityLogicalName", table), ("AttributeLogicalName", name)];
            (string Name, (string, object?)[] Target, int Value, bool InsertToo)[] targets =
            [
                ("the global choice", global, One, true), ("the Picklist", Column(Pick), One, true), ("the MultiSelectPicklist", Column(Multi), One, true),
                ("the kept statuscode", Column("statuscode"), 1, false),
            ];

            // ---- answers ------------------------------------------------------------------------------------------------------
            var answers = new List<Case>();
            foreach (var (name, target, value, insertToo) in targets)
            {
                OrganizationRequest Insert(params (string, object?)[] more) => Plain("InsertOptionValue", [.. target, .. more]);
                OrganizationRequest Update(params (string, object?)[] more) => Plain("UpdateOptionValue", [.. target, ("Value", value), .. more]);
                if (insertToo)
                    answers.AddRange([
                        new($"InsertOptionValue, {name}, without Value", () => Insert(("Label", Lbl("Three"))), false),
                        new($"InsertOptionValue, {name}, with Value", () => Insert(("Value", 100000050), ("Label", Lbl("Fifty"))), false),
                        new($"InsertOptionValue, {name}, a Description", () => Insert(("Label", Lbl("Described")), ("Description", Probe.Lbl2("Said", "Dit"))), false),
                        new($"InsertOptionValue, {name}, a colour in upper case", () => Insert(("Label", Lbl("Upper")), ("Color", "#AABBCC")), false),
                        new($"InsertOptionValue, {name}, a colour in lower case", () => Insert(("Label", Lbl("Lower")), ("Color", "#aabbcc")), false),
                        new($"InsertOptionValue, {name}, an empty colour", () => Insert(("Label", Lbl("Plain")), ("Color", "")), false),
                        new($"InsertOptionValue, {name}, SolutionUniqueName", () => Insert(("Label", Lbl("Solution")), ("SolutionUniqueName", Solution)), false),
                        new($"InsertOptionValue, {name}, a value already used", () => Insert(("Value", One), ("Label", Lbl("Again"))), true),
                    ]);
                answers.AddRange([
                    new($"UpdateOptionValue, {name}, the label with MergeLabels true", () => Update(("Label", Lbl("Uno")), ("MergeLabels", true)), false),
                    new($"UpdateOptionValue, {name}, the label with MergeLabels false", () => Update(("Label", Lbl("Single")), ("MergeLabels", false)), false),
                    new($"UpdateOptionValue, {name}, a second language with MergeLabels true", () => Update(("Label", Lbl("Seul", 1036)), ("MergeLabels", true)), false),
                    new($"UpdateOptionValue, {name}, the label without MergeLabels", () => Update(("Label", Lbl("Ein"))), false),
                    new($"UpdateOptionValue, {name}, the description", () => Update(("Description", Lbl("Told")), ("MergeLabels", true)), false),
                    new($"UpdateOptionValue, {name}, the colour", () => Update(("Color", "#123456"), ("MergeLabels", true)), false),
                    // The route reads Color null as "" (NullIsEmpty).
                    new($"UpdateOptionValue, {name}, the colour cleared", () => Update(("Color", ""), ("MergeLabels", true)), false),
                    new($"UpdateOptionValue, {name}, SolutionUniqueName", () => Update(("Label", Lbl("Kept")), ("MergeLabels", true), ("SolutionUniqueName", Solution)), false),
                ]);
            }
            answers.AddRange([
                new("InsertOptionValue, every parameter", () => Plain("InsertOptionValue", ("Color", "#0A0B0C"), ("OptionSetName", Choice), ("IsHidden", false),
                    ("Value", 100000110), ("Label", Lbl("E")), ("Description", Lbl("Every")), ("ParentValues", Array.Empty<int>()), ("SolutionUniqueName", Solution)), false),
                new("InsertOptionValue, the parameters in another order", () => Plain("InsertOptionValue", ("Label", Lbl("F")), ("OptionSetName", Choice)), false),
                new("UpdateOptionValue, every parameter", () => Plain("UpdateOptionValue", ("Color", "#0A0B0C"), ("OptionSetName", Choice), ("IsHidden", false),
                    ("Value", Two), ("Label", Lbl("Two")), ("Description", Lbl("Second")), ("MergeLabels", true), ("ParentValues", Array.Empty<int>()),
                    ("SolutionUniqueName", Solution)), false),
            ]);
            foreach (var who in new[] { Who.Customizer, Who.Choices, Who.Reader, Who.NonMember })
            {
                var by = ", " + who;
                answers.AddRange([
                    new("InsertOptionValue, the global choice" + by, () => Plain("InsertOptionValue", [.. global, ("Label", Lbl("N"))]), null, who),
                    new("InsertOptionValue, the Picklist" + by, () => Plain("InsertOptionValue", [.. Column(Pick), ("Label", Lbl("N"))]), null, who),
                    new("UpdateOptionValue, the global choice" + by, () => Plain("UpdateOptionValue", [.. global, ("Value", One), ("Label", Lbl("One")), ("MergeLabels", true)]),
                        null, who),
                    new("UpdateOptionValue, the Picklist" + by, () => Plain("UpdateOptionValue", [.. Column(Pick), ("Value", One), ("Label", Lbl("One")), ("MergeLabels", true)]),
                        null, who),
                    new("UpdateOptionValue, the kept statuscode" + by, () => Plain("UpdateOptionValue",
                        [.. Column("statuscode"), ("Value", 1), ("Label", Lbl("Active")), ("MergeLabels", true)]), null, who),
                    new("InsertOptionValue, the kept statuscode" + by, () => Plain("InsertOptionValue", [.. Column("statuscode"), ("Label", Lbl("F"))]), null, who),
                ]);
                if (who != Who.NonMember)
                    answers.Add(new("InsertOptionValue, a system table's choice" + by, () => Plain("InsertOptionValue",
                        [.. Column(Probe.SystemChoice, Probe.SystemTable), ("Label", Lbl("F"))]), true, who));
            }
            await CompareAsync(kit, w, "answers", answers, differences);

            // ---- faults, as the administrator ----------------------------------------------------------------------------------
            var faults = new List<Case>
            {
                new("InsertOptionValue, no parameter", () => Plain("InsertOptionValue"), true),
                new("InsertOptionValue, Label missing", () => Plain("InsertOptionValue", global), true),
                new("InsertOptionValue, a Label with no localized label", () => Plain("InsertOptionValue", [.. global, ("Label", new Label())]), false),
                new("InsertOptionValue, ParentValues [1]", () => Plain("InsertOptionValue", [.. global, ("Label", Lbl("F")), ("ParentValues", new[] { 1 })]), true),
                new("InsertOptionValue, ExternalValue \"x\"", () => Plain("InsertOptionValue", [.. global, ("Label", Lbl("F")), ("ExternalValue", "x")]), true),
                new("InsertOptionValue, IsHidden true", () => Plain("InsertOptionValue", [.. global, ("Label", Lbl("F")), ("IsHidden", true)]), true),
                new("InsertOptionValue, a malformed colour", () => Plain("InsertOptionValue", [.. global, ("Label", Lbl("F")), ("Color", "red")]), true),
                new("InsertOptionValue, both OptionSetName and the column", () => Plain("InsertOptionValue", [.. global, ("Label", Lbl("F")), .. Column(Pick)]), false),
                new("InsertOptionValue, neither OptionSetName nor the column", () => Plain("InsertOptionValue", ("Label", Lbl("F"))), true),
                new("InsertOptionValue, OptionSetName empty and the column", () => Plain("InsertOptionValue", [("OptionSetName", ""), .. Column(Pick), ("Label", Lbl("F"))]), false),
                new("InsertOptionValue, a String column", () => Plain("InsertOptionValue", [.. Column(Probe.Text), ("Label", Lbl("F"))]), true),
                new("InsertOptionValue, a Boolean column", () => Plain("InsertOptionValue", [.. Column(Probe.Flag), ("Label", Lbl("F"))]), true),
                new("InsertOptionValue, the kept statecode", () => Plain("InsertOptionValue", [.. Column("statecode"), ("Label", Lbl("F"))]), true),
                new("InsertOptionValue, an unknown table", () => Plain("InsertOptionValue", [.. Column(Pick, "new_f6c5b2nosuch"), ("Label", Lbl("F"))]), true),
                new("InsertOptionValue, an unknown column", () => Plain("InsertOptionValue", [.. Column("new_f6c5b2nosuch"), ("Label", Lbl("F"))]), true),
                new("InsertOptionValue, an unknown choice", () => Plain("InsertOptionValue", ("OptionSetName", "new_f6c5b2nosuch"), ("Label", Lbl("F"))), true),
                new("InsertOptionValue, an unknown solution", () => Plain("InsertOptionValue", [.. global, ("Label", Lbl("F")), ("SolutionUniqueName", "f6c5b2nosuch")]), true),
                new("UpdateOptionValue, no parameter", () => Plain("UpdateOptionValue"), true),
                new("UpdateOptionValue, Value missing", () => Plain("UpdateOptionValue", [.. global, ("Label", Lbl("F"))]), true),
                new("UpdateOptionValue, a Label with no localized label", () => Plain("UpdateOptionValue", [.. global, ("Value", One), ("Label", new Label()), ("MergeLabels", true)]), true),
                new("UpdateOptionValue, ParentValues [1]", () => Plain("UpdateOptionValue", [.. global, ("Value", One), ("MergeLabels", true), ("ParentValues", new[] { 1 })]), true),
                new("UpdateOptionValue, ExternalValue \"x\"", () => Plain("UpdateOptionValue", [.. global, ("Value", One), ("MergeLabels", true), ("ExternalValue", "x")]), true),
                new("UpdateOptionValue, IsHidden true", () => Plain("UpdateOptionValue", [.. global, ("Value", One), ("MergeLabels", true), ("IsHidden", true)]), true),
                new("UpdateOptionValue, a malformed colour", () => Plain("UpdateOptionValue", [.. global, ("Value", One), ("MergeLabels", true), ("Color", "red")]), true),
                new("UpdateOptionValue, a value the choice does not have", () => Plain("UpdateOptionValue", [.. global, ("Value", 7), ("MergeLabels", true)]), true),
                new("UpdateOptionValue, a value the Picklist does not have", () => Plain("UpdateOptionValue", [.. Column(Pick), ("Value", 7), ("Label", Lbl("F")), ("MergeLabels", true)]), true),
                new("UpdateOptionValue, neither OptionSetName nor the column", () => Plain("UpdateOptionValue", ("Value", One), ("MergeLabels", true)), true),
                new("UpdateOptionValue, a String column", () => Plain("UpdateOptionValue", [.. Column(Probe.Text), ("Value", One), ("MergeLabels", true)]), true),
                new("UpdateOptionValue, a Boolean column", () => Plain("UpdateOptionValue", [.. Column(Probe.Flag), ("Value", 1), ("MergeLabels", true)]), true),
                new("UpdateOptionValue, the kept statecode", () => Plain("UpdateOptionValue", [.. Column("statecode"), ("Value", 0), ("MergeLabels", true)]), true),
                new("UpdateOptionValue, an unknown table", () => Plain("UpdateOptionValue", [.. Column(Pick, "new_f6c5b2nosuch"), ("Value", One), ("MergeLabels", true)]), true),
                new("UpdateOptionValue, an unknown column", () => Plain("UpdateOptionValue", [.. Column("new_f6c5b2nosuch"), ("Value", One), ("MergeLabels", true)]), true),
                new("UpdateOptionValue, an unknown choice", () => Plain("UpdateOptionValue", ("OptionSetName", "new_f6c5b2nosuch"), ("Value", One), ("MergeLabels", true)), true),
                new("UpdateOptionValue, an unknown solution", () => Plain("UpdateOptionValue",
                    [.. global, ("Value", One), ("MergeLabels", true), ("SolutionUniqueName", "f6c5b2nosuch")]), true),
            };
            foreach (var who in new[] { Who.ChangeSet, Who.Locked })
            {
                var prefix = who == Who.ChangeSet ? "a change set: " : "locked: ";
                faults.AddRange([
                    new(prefix + "InsertOptionValue", () => Plain("InsertOptionValue", [.. global, ("Label", Lbl("F"))]), true, who),
                    new(prefix + "UpdateOptionValue", () => Plain("UpdateOptionValue", [.. global, ("Value", One), ("Label", Lbl("F")), ("MergeLabels", true)]), true, who),
                    new(prefix + "InsertOptionValue, Label missing", () => Plain("InsertOptionValue", global), true, who),
                ]);
            }
            await CompareAsync(kit, w, "faults", faults, differences);
        }
        finally
        {
            await StepsAsync(components.ResetAsync, probe.RestoreStatusAsync, probe.ForgetAsync);
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{nameof(Door_answers_like_the_sdk_edge_for_option_values)}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));
        differences.ToString().Should().BeEmpty("the model door answers as the SDK edge for the option value actions");
    }

    // ==== Option_names_pass_the_door_filter ==========================================================================================

    /// <summary>
    /// Each of the two names, as a request with no parameter, answers through the door what <c>ExecuteAsync(OrganizationRequest)</c>
    /// answers (the same fault type, code, status and text), never the door's <see cref="NotSupportedException"/>. <c>insertOptionValue</c>,
    /// <c>UPDATEOPTIONVALUE</c>, <c>insertoptionvalue</c>, <c>DeleteOptionValue</c> and <c>UpdateStateValue</c> are refused by the door with
    /// that exception, its text unchanged (names compared ordinal); a custom API of the arrangement of
    /// <see cref="OrganizationCustomApiDoorTests"/> still passes (S.2f6c5b2, Decision 6). The API takes the ids 9200 to 9249 of
    /// <see cref="ApiProbe.Fixed"/>.
    /// </summary>
    [Fact]
    public async Task Option_names_pass_the_door_filter()
    {
        await using var kit = await ApiProbe.StartAsync(fx);
        var apis = new ApiProbe.World(fx, kit, 9200, 9249);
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
            foreach (var name in new[] { "insertOptionValue", "UPDATEOPTIONVALUE", "insertoptionvalue", "DeleteOptionValue", "UpdateStateValue" })
                await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) => RefusedAsync(service, name));

            await apis.ApisAsync(ApiProbe.Global);
            var api = await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) => OutcomeAsync(() =>
                service.ExecuteAsync(new ModelRequest { Name = ApiProbe.Global.UniqueName, Parameters = { ["Text"] = "f6c5b2 door" } })));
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
