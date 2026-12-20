using System.Globalization;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core;
using Xrmd.Model.Metadata;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using Label = Microsoft.Xrm.Sdk.Label;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;
using Probe = Xrmd.Integration.Tests.WebApiOptionValueProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The model entry <see cref="MetadataOperations.ExecuteAsync(ModelRequest, Caller, DataSession?, CancellationToken)"/> and the SDK member
/// <see cref="MetadataOperationsSdk.ExecuteAsync(MetadataOperations, OrganizationRequest, Caller, DataSession?, CancellationToken)"/> answer, refuse, hand the store
/// and leave the option sets, columns and <c>solutioncomponent</c> rows alike for InsertOptionValue and UpdateOptionValue, on the components
/// of <see cref="WebApiOptionValueProbeTests"/> (its table kept, its choices made per test and set back before each run) (S.2f6c5b2,
/// Decisions 3 to 5). The model entry is given the request the SDK member reads in (<see cref="ShimRequest"/>). The test's own ids are
/// <c>d0d0d0d0-0000-4000-8000-00f6c5b2{n:D4}</c>, 7000 to 7099.
/// </summary>
[Collection("xrmd")]
public sealed class OptionValueTwinTests(XrmdFixture fx)
{
    private const string Table = Probe.Table, Pick = Probe.Pick, Multi = Probe.Multi, Choice = Probe.Choice, Solution = Probe.Solution;

    private const int One = Probe.One, Two = Probe.Two;

    private static Label Lbl(string text, int language = 1033) => Probe.Lbl(text, language);

    /// <summary>
    /// The model request the SDK member hands the model entry: the SDK member's own shim
    /// (<see cref="MetadataOperationsSdk.ModelRequestOf(OrganizationRequest)"/>), so the twins cannot drift from it (S.2f6c5b2, Decision 4).
    /// </summary>
    internal static ModelRequest ShimRequest(OrganizationRequest request) => MetadataOperationsSdk.ModelRequestOf(request);

    /// <summary>
    /// The probe's choice-bearing components set back, before each run, to what they were when arranged: the stored definitions of the
    /// global choice, the Picklist, the MultiSelectPicklist and the kept <c>statuscode</c> written back in SQL (the probe's own way for
    /// <c>statuscode</c>), the metadata cache reloaded, the <c>solutioncomponent</c> rows of the probe's components that were not there when
    /// arranged and their layers removed.
    /// </summary>
    internal sealed class Components(CoreScenarioKit kit, Probe.World world)
    {
        private readonly Dictionary<Guid, string> _attributes = [];
        private string _choice = "";
        private HashSet<Guid> _rows = [];

        public Probe.World World => world;

        /// <summary>Arranges the world (<see cref="Probe.World.ArrangeAsync"/>) and keeps what it set back to.</summary>
        public async Task ArrangeAsync()
        {
            await world.ArrangeAsync();
            foreach (var role in new[] { "column " + Pick, "column " + Multi, "column statuscode" })
            {
                var id = world.Objects[role].Id;
                _attributes[id] = (string)(await TestSql.ScalarAsync(kit.ConnectionString, "SELECT definition FROM meta.attribute WHERE metadata_id = @id", ("@id", id)))!;
            }
            _choice = (string)(await TestSql.ScalarAsync(kit.ConnectionString, "SELECT definition FROM meta.optionset WHERE metadata_id = @id",
                ("@id", world.ChoiceId)))!;
            _rows = (await TestSql.RowsAsync(kit.ConnectionString,
                $"SELECT solutioncomponentid FROM data.solutioncomponent WHERE objectid IN ({InList(world.Objects.Values.Select(o => o.Id))})"))
                .Select(r => (Guid)r[0]!).ToHashSet();
        }

        /// <summary>Sets the components back to what they were when arranged.</summary>
        public async Task ResetAsync()
        {
            foreach (var (id, definition) in _attributes)
                await TestSql.ExecAsync(kit.ConnectionString, "UPDATE meta.attribute SET definition = @d WHERE metadata_id = @id", ("@d", definition), ("@id", id));
            await TestSql.ExecAsync(kit.ConnectionString, "UPDATE meta.optionset SET definition = @d WHERE metadata_id = @id", ("@d", _choice), ("@id", world.ChoiceId));
            await kit.Store.LoadAsync();
            var objects = InList(world.Objects.Values.Select(o => o.Id));
            var kept = _rows.Count == 0 ? "" : $" AND solutioncomponentid NOT IN ({InList(_rows)})";
            await kit.ExecAsync($"DELETE FROM data.solutioncomponent WHERE objectid IN ({objects}){kept}");
            await world.UnlayAsync();
        }

        /// <summary>The global choice and the three choice columns as the store holds them, one line each.</summary>
        public string ReadBack()
        {
            var text = new StringBuilder();
            text.Append("  choice: ").Append(kit.Store.GetChoiceSet(Choice) is { } set ? MetadataJson.SerializeChoiceSet(set) : "none").Append('\n');
            foreach (var column in new[] { Pick, Multi, "statuscode" })
                text.Append("  column ").Append(column).Append(": ").Append(kit.Store.GetTable(Table)?.Attributes?.FirstOrDefault(a => a.LogicalName == column)
                    is { } c ? MetadataJson.SerializeColumn(c) : "none").Append('\n');
            return text.ToString();
        }

        /// <summary>What a run leaves: the read-back components and the <c>solutioncomponent</c> rows and layers of the probe's components.</summary>
        public async Task<string> StateAsync() => ReadBack() + await world.RowsAsync();
    }

    private static string InList(IEnumerable<Guid> ids)
    {
        var list = ids.Select(i => "'" + i.ToString("D") + "'").ToList();
        return list.Count == 0 ? "NULL" : string.Join(", ", list);
    }

    // ==== the inputs =================================================================================================================

    /// <summary>Who calls an input: the administrator, a member with the privileges, or <see cref="Caller.Internal"/>.</summary>
    private enum Who
    {
        Admin,
        Member,
        Internal,
    }

    /// <summary>An input: the request, the caller, and a managed layer laid on the global choice and the Picklist before the call.</summary>
    private sealed record Input(string Label, Func<OrganizationRequest> Request, Who Who = Who.Admin, bool? Customizable = null);

    private static OrganizationRequest Plain(string name, params (string Key, object? Value)[] parameters)
    {
        var request = new OrganizationRequest(name);
        foreach (var (key, value) in parameters) request[key] = value;
        return request;
    }

    /// <summary>The inputs of the <c>organization service</c> section of <c>webapi-optionvalue-golden/answers.txt</c> (S.2f6c5b2, Decision 3).</summary>
    private static IEnumerable<Input> Inputs()
    {
        yield return new("InsertOptionValue, the typed request, the global choice", () => new InsertOptionValueRequest { OptionSetName = Choice, Label = Lbl("I") });
        yield return new("InsertOptionValue, the typed request, the Picklist", () => new InsertOptionValueRequest
            { EntityLogicalName = Table, AttributeLogicalName = Pick, Label = Lbl("I") });
        yield return new("InsertOptionValue, the typed request as the schema diff builds it (a global choice, a value)", () =>
            new InsertOptionValueRequest { OptionSetName = Choice, Value = 100000200, Label = Lbl("J") });
        yield return new("InsertOptionValue, the typed request as the schema diff builds it (a column, a value)", () =>
            new InsertOptionValueRequest { EntityLogicalName = Table, AttributeLogicalName = Multi, Value = 100000200, Label = Lbl("J") });
        yield return new("InsertOptionValue, the typed request as the migration import builds it (OptionSetName null, a column)", () =>
            new InsertOptionValueRequest { Value = 100000201, Label = Lbl("K"), OptionSetName = null, EntityLogicalName = Table, AttributeLogicalName = Pick });
        yield return new("InsertOptionValue, with a Description, a colour and SolutionUniqueName", () => new InsertOptionValueRequest
            { OptionSetName = Choice, Label = Lbl("D"), Description = Probe.Lbl2("Said", "Dit"), SolutionUniqueName = Solution, ["Color"] = "#aabbcc" });
        yield return new("UpdateOptionValue, the typed request, the global choice", () => new UpdateOptionValueRequest
            { OptionSetName = Choice, Value = One, Label = Lbl("One"), MergeLabels = true });
        yield return new("UpdateOptionValue, the typed request, the MultiSelectPicklist", () => new UpdateOptionValueRequest
            { EntityLogicalName = Table, AttributeLogicalName = Multi, Value = One, Label = Lbl("One"), MergeLabels = true });
        yield return new("UpdateOptionValue, the typed request, the kept statuscode", () => new UpdateOptionValueRequest
            { EntityLogicalName = Table, AttributeLogicalName = "statuscode", Value = 1, Label = Lbl("Active"), MergeLabels = true });
        yield return new("UpdateOptionValue, the typed request with no other property set", () => new UpdateOptionValueRequest { OptionSetName = Choice, Value = One });
        yield return new("UpdateOptionValue, the label without MergeLabels, the Picklist", () => Plain("UpdateOptionValue",
            ("EntityLogicalName", Table), ("AttributeLogicalName", Pick), ("Value", One), ("Label", Lbl("Ein"))));
        yield return new("UpdateOptionValue, a second language with MergeLabels, the global choice", () => new UpdateOptionValueRequest
            { OptionSetName = Choice, Value = One, Label = Lbl("Seul", 1036), MergeLabels = true });
        yield return new("UpdateOptionValue, the description and SolutionUniqueName", () => new UpdateOptionValueRequest
            { OptionSetName = Choice, Value = Two, Description = Lbl("Told"), MergeLabels = true, SolutionUniqueName = Solution });
        yield return new("InsertOptionValue, a plain request with Color", () => Plain("InsertOptionValue", ("OptionSetName", Choice), ("Label", Lbl("L")), ("Color", "#010203")));
        yield return new("UpdateOptionValue, a plain request with Color empty", () => Plain("UpdateOptionValue", ("OptionSetName", Choice), ("Value", Two), ("Color", "")));
        yield return new("UpdateOptionValue, a plain request with Color null", () => Plain("UpdateOptionValue", ("OptionSetName", Choice), ("Value", Two), ("Color", null)));
        foreach (var name in new[] { "insertoptionvalue", "INSERTOPTIONVALUE", "insertOptionValue" })
            yield return new(name + ", the name in another casing", () => Plain(name, ("OptionSetName", Choice), ("Label", Lbl("M"))));
        foreach (var name in new[] { "updateoptionvalue", "UPDATEOPTIONVALUE", "updateOptionValue" })
            yield return new(name + ", the name in another casing", () => Plain(name, ("OptionSetName", Choice), ("Value", One), ("Label", Lbl("One")), ("MergeLabels", true)));
        yield return new("UPDATEOPTIONVALUE, a column's colour", () => Plain("UPDATEOPTIONVALUE",
            ("EntityLogicalName", Table), ("AttributeLogicalName", Pick), ("Value", One), ("Color", "#0F0F0F")));
        yield return new("UpdateOptionValue, a value the choice does not have", () => new UpdateOptionValueRequest { OptionSetName = Choice, Value = 7, MergeLabels = true });
        yield return new("InsertOptionValue, a value already used", () => new InsertOptionValueRequest { OptionSetName = Choice, Value = One, Label = Lbl("Again") });
        yield return new("InsertOptionValue, the global choice, a member with the privileges", () => new InsertOptionValueRequest
            { OptionSetName = Choice, Label = Lbl("N") }, Who.Member);
        yield return new("UpdateOptionValue, the Picklist, a member with the privileges", () => new UpdateOptionValueRequest
            { EntityLogicalName = Table, AttributeLogicalName = Pick, Value = One, Label = Lbl("One"), MergeLabels = true }, Who.Member);
        yield return new("UpdateOptionValue, the kept statuscode, a member with the privileges", () => new UpdateOptionValueRequest
            { EntityLogicalName = Table, AttributeLogicalName = "statuscode", Value = 1, Label = Lbl("Active"), MergeLabels = true }, Who.Member);
        yield return new("InsertOptionValue, Caller.Internal", () => new InsertOptionValueRequest { OptionSetName = Choice, Label = Lbl("Internal") }, Who.Internal);
        yield return new("UpdateOptionValue, Caller.Internal", () => new UpdateOptionValueRequest
            { EntityLogicalName = Table, AttributeLogicalName = Pick, Value = One, Label = Lbl("One"), MergeLabels = true }, Who.Internal);
        foreach (var customizable in new[] { true, false })
        {
            var layer = $", a managed layer with IsCustomizable {(customizable ? 1 : 0)}";
            yield return new("InsertOptionValue, the global choice" + layer, () => new InsertOptionValueRequest { OptionSetName = Choice, Label = Lbl("Layered") },
                Who.Admin, customizable);
            yield return new("UpdateOptionValue, the Picklist" + layer, () => new UpdateOptionValueRequest
                { EntityLogicalName = Table, AttributeLogicalName = Pick, Value = One, Label = Lbl("One"), MergeLabels = true }, Who.Admin, customizable);
            yield return new("InsertOptionValue, the global choice, Caller.Internal" + layer, () => new InsertOptionValueRequest
                { OptionSetName = Choice, Label = Lbl("Layered internal") }, Who.Internal, customizable);
        }
    }

    // ==== Option_twins_agree =========================================================================================================

    /// <summary>
    /// For each input, on components set back before each run: the SDK member (given the request) and the model entry (given
    /// <see cref="ShimRequest"/> of a fresh copy) give the same answer (the model entry's name, keys, values and CLR types against
    /// <see cref="SdkMessages.ToModel(OrganizationResponse)"/> of the SDK answer) and leave the same option set, columns and
    /// <c>solutioncomponent</c> rows; without a session, then in a caller's session committed and in one rolled back (S.2f6c5b2,
    /// Decisions 3 and 4).
    /// </summary>
    [Fact]
    public async Task Option_twins_agree()
    {
        await using var kit = await Probe.StartAsync(fx);
        var world = new Probe.World(kit, 7000, 7029);
        await world.ForgetRangeAsync();
        var components = new Components(kit, world);
        var metadata = kit.Services.GetRequiredService<MetadataOperations>();
        var count = 0;
        try
        {
            await components.ArrangeAsync();
            var admin = await TestServices.CallerAsync(kit.Services, fx.AdminObjectId);
            var member = await TestServices.CallerAsync(kit.Services, await world.UserAsync("f6c5b2 twin member", Probe.CustomizerPrivileges));
            var inputs = Inputs().ToList();
            foreach (var mode in new[] { "no session", "a caller's session committed", "a caller's session rolled back" })
                foreach (var input in inputs)
                {
                    var who = input.Who switch { Who.Member => member, Who.Internal => Caller.Internal, _ => admin };
                    var label = input.Label + ", " + mode;
                    var sdk = await RunAsync(kit, components, input, mode, async (request, session) =>
                        Answer((await metadata.ExecuteAsync(request, who, session, CancellationToken.None)).ToModel()));
                    var model = await RunAsync(kit, components, input, mode, async (request, session) =>
                        Answer(await metadata.ExecuteAsync(ShimRequest(request), who, session, CancellationToken.None)));
                    model.Should().Be(sdk, label);
                    count++;
                }
        }
        finally
        {
            await StepsAsync(components.ResetAsync, world.RestoreStatusAsync, world.ForgetAsync);
        }
        count.Should().Be(Inputs().Count() * 3, "every input ran");
    }

    // ==== Option_writes_hand_the_store_todays_changes ================================================================================

    /// <summary>
    /// The cases of <see cref="WebApiOptionValueProbeTests.Store_calls_are_todays"/> through the model entry of a
    /// <see cref="MetadataOperations"/> built on a store that records its calls (<see cref="StoreCallRecorder"/>), each given
    /// <see cref="ShimRequest"/> of the SDK request, write <c>webapi-optionvalue-golden/store-calls.txt</c> line for line: the outcome (the
    /// model answer written as the SDK member's typed answer) and the model objects the store is handed (S.2f6c5b2, Decision 5). The golden is
    /// read, never written.
    /// </summary>
    [Fact]
    public async Task Option_writes_hand_the_store_todays_changes()
    {
        await using var kit = await Probe.StartAsync(fx);
        var world = new Probe.World(kit, 7030, 7049);
        await world.ForgetRangeAsync();
        var text = new StringBuilder();
        try
        {
            await world.ArrangeAsync();
            var calls = new List<string>();
            var metadata = Probe.RecordedOperations(kit, calls);
            var admin = await TestServices.CallerAsync(kit.Services, fx.AdminObjectId);
            foreach (var (name, role, insertToo, _) in Probe.Targets())
            {
                text.Append("==== ").Append(name).Append(" ====\n");
                var value = role == "column statuscode" ? 1 : One;
                foreach (var (label, request) in Probe.SdkWriteCases(role == "choice" ? Choice : null, role == "choice" ? null : role["column ".Length..], insertToo, value))
                {
                    calls.Clear();
                    text.Append("--- ").Append(label).Append('\n');
                    text.Append("  ").Append(await WebApiUnboundProbeTests.SdkOutcomeAsync(async () =>
                        Typed(await metadata.ExecuteAsync(ShimRequest(request), admin, null, default)))).Append('\n');
                    foreach (var call in calls) text.Append("  ").Append(call).Append('\n');
                }
                if (role == "column statuscode") await world.RestoreStatusAsync();
            }
        }
        finally
        {
            await StepsAsync(world.RestoreStatusAsync, world.ForgetAsync);
        }
        var path = Path.Combine(CoreDump.RepositoryRoot(), "tests", "fixtures", "webapi-optionvalue-golden", "store-calls.txt");
        File.Exists(path).Should().BeTrue("store-calls.txt is the probes' capture, never written here");
        new WebApiFileProbeTests(fx, null!).Normalize(kit, text.ToString()).Should().Be(Encoding.UTF8.GetString(File.ReadAllBytes(path)));
    }

    /// <summary>The model answer of an option value message as the SDK member's typed answer.</summary>
    private static OrganizationResponse Typed(ModelResponse response) => response.Name switch
    {
        "InsertOptionValue" => new InsertOptionValueResponse { ResponseName = response.Name, Results = { ["NewOptionValue"] = response.Results["NewOptionValue"] } },
        "UpdateOptionValue" => new UpdateOptionValueResponse { ResponseName = response.Name },
        _ => throw new InvalidOperationException($"Not an option value answer: {response.Name}."),
    };

    // ==== Option_twins_refuse_alike ==================================================================================================

    /// <summary>
    /// The SDK-member cases of the <c>the parameters</c> part of <c>webapi-optionvalue-golden/faults.txt</c> (a <c>Label</c> or
    /// <c>Description</c> of another CLR type, <c>MergeLabels</c>, <c>Color</c>, <c>Value</c>, <c>ParentValues</c>, <c>ExternalValue</c>,
    /// <c>IsHidden</c>, <c>OptionSetName</c> and <c>SolutionUniqueName</c> of each kind, an unknown parameter, a parameter in another casing,
    /// no parameter), a session without a transaction and members without the privileges: the SDK member and the model entry (given
    /// <see cref="ShimRequest"/>) throw the same exception type, code, status and text, or answer alike; a model <see cref="LabelSet"/> given
    /// to the SDK member is among them, refused as <c>faults.txt</c> pins, and an SDK <see cref="Label"/> given as <c>Color</c> or
    /// <c>MergeLabels</c> is refused naming <c>Label</c>, as before the model entry. <see cref="MetadataOperations.IsModelMessage"/> takes the two names in any casing; the model entry
    /// refuses a name it does not take with its own <see cref="NotSupportedException"/> (S.2f6c5b2, Decisions 3 and 4).
    /// </summary>
    [Fact]
    public async Task Option_twins_refuse_alike()
    {
        foreach (var name in new[] { "InsertOptionValue", "insertoptionvalue", "UPDATEOPTIONVALUE", "UpdateOptionValue" })
            MetadataOperations.IsModelMessage(name).Should().BeTrue(name);
        foreach (var name in new[] { "RetrieveOptionSet", "DeleteOptionValue", "UpdateStateValue" })
            MetadataOperations.IsModelMessage(name).Should().BeFalse(name);

        await using var kit = await Probe.StartAsync(fx);
        var world = new Probe.World(kit, 7050, 7099);
        await world.ForgetRangeAsync();
        var components = new Components(kit, world);
        var metadata = kit.Services.GetRequiredService<MetadataOperations>();
        try
        {
            foreach (var name in new[] { "RetrieveOptionSet", "DeleteOptionValue", "UpdateStateValue" })
            {
                var call = () => metadata.ExecuteAsync(new ModelRequest { Name = name }, Caller.Internal, null, CancellationToken.None);
                (await call.Should().ThrowExactlyAsync<NotSupportedException>(name)).Which.Message.Should().Be(
                    $"Request '{name}' is not a metadata message the model entry takes yet: use the SDK member (S.2f6c5b1, Decision 3).");
            }

            await components.ArrangeAsync();
            var admin = await TestServices.CallerAsync(kit.Services, fx.AdminObjectId);
            var choices = await TestServices.CallerAsync(kit.Services, await world.UserAsync("f6c5b2 twin choices", Probe.ChoicesPrivileges));
            var reader = await TestServices.CallerAsync(kit.Services, await world.UserAsync("f6c5b2 twin reader", Probe.ReaderPrivileges));

            var cases = new List<(string Label, Func<OrganizationRequest> Request, Caller Who)>();
            void Case(string label, string message, params (string Name, object? Value)[] parameters) =>
                cases.Add(($"{message}, {label}", () => Plain(message, parameters), admin));
            (string, object?) set = ("OptionSetName", Choice);
            foreach (var (label, value) in new (string, object?)[]
                     {
                         ("an AttributeAuditDetail", new Microsoft.Crm.Sdk.Messages.AttributeAuditDetail()), ("a string", "F"), ("null", null),
                         ("a Label with no localized label", new Label()),
                         ("a LabelSet", new LabelSet { LocalizedLabels = [new LocalizedText { Label = "F", LanguageCode = 1033 }] }),
                     })
            {
                Case("Label " + label, "InsertOptionValue", set, ("Label", value));
                Case("Description " + label, "InsertOptionValue", set, ("Label", Lbl("F")), ("Description", value));
                Case("Label " + label, "UpdateOptionValue", set, ("Value", One), ("Label", value), ("MergeLabels", true));
                Case("Description " + label, "UpdateOptionValue", set, ("Value", One), ("Description", value), ("MergeLabels", true));
            }
            Case("Label missing", "InsertOptionValue", set);
            foreach (var (label, value) in new (string, object?)[] { ("a string", "true"), ("an Int32", 1), ("null", null) })
                Case("MergeLabels " + label, "UpdateOptionValue", set, ("Value", One), ("Label", Lbl("One")), ("MergeLabels", value));
            Case("MergeLabels missing", "UpdateOptionValue", set, ("Value", One), ("Label", Lbl("One")));
            // An SDK Label where the body takes no label is named as the SDK object the caller gave, as before the model entry.
            var namedLabel = new HashSet<string>(StringComparer.Ordinal);
            Case("MergeLabels a Label", "UpdateOptionValue", set, ("Value", One), ("Label", Lbl("One")), ("MergeLabels", Lbl("M")));
            namedLabel.Add("UpdateOptionValue, MergeLabels a Label");
            foreach (var message in Probe.Messages)
            {
                (string, object?)[] Base(params (string, object?)[] more) =>
                    message == "InsertOptionValue" ? [set, ("Label", Lbl("F")), .. more] : [set, ("Value", One), ("MergeLabels", true), .. more];
                Case("Color a Label", message, Base(("Color", Lbl("C"))));
                namedLabel.Add($"{message}, Color a Label");
                foreach (var (label, value) in new (string, object?)[] { ("an Int32", 5), ("a Char", 'c'), ("null", null), ("empty", ""), ("a malformed string", "red") })
                    Case("Color " + label, message, Base(("Color", value)));
                foreach (var (label, value) in new (string, object?)[] { ("an Int64", (long)One), ("a string", "100000000"), ("null", null) })
                    Case("Value " + label, message, Base(("Value", value)));
                foreach (var (label, value) in new (string, object?)[]
                         {
                             ("a List<int> of one", new List<int> { 1 }), ("an empty List<int>", new List<int>()), ("an empty Int32[]", Array.Empty<int>()),
                             ("an Int32[] of one", new[] { 1 }), ("null", null), ("a string", "x"),
                         })
                    Case("ParentValues " + label, message, Base(("ParentValues", value)));
                foreach (var (label, value) in new (string, object?)[] { ("\"x\"", "x"), ("empty", ""), ("null", null) })
                    Case("ExternalValue " + label, message, Base(("ExternalValue", value)));
                foreach (var (label, value) in new (string, object?)[] { ("true", true), ("false", false), ("a string \"true\"", "true"), ("a string \"false\"", "false"), ("null", null) })
                    Case("IsHidden " + label, message, Base(("IsHidden", value)));
                Case("OptionSetName an Int32", message, [.. Base().Where(p => p.Item1 != "OptionSetName"), ("OptionSetName", 1)]);
                Case("OptionSetName empty and the column", message,
                    [.. Base().Where(p => p.Item1 != "OptionSetName"), ("OptionSetName", ""), ("EntityLogicalName", Table), ("AttributeLogicalName", Pick)]);
                Case("an unknown parameter", message, Base(("Foo", 1)));
                foreach (var name in message == "InsertOptionValue" ? new[] { "label", "optionsetname" } : ["value", "mergelabels", "optionsetname"])
                    Case($"a parameter in another casing ({name})", message,
                        [.. Base().Select(p => string.Equals(p.Item1, name, StringComparison.OrdinalIgnoreCase) ? (name, p.Item2) : p)]);
                Case("SolutionUniqueName unknown", message, Base(("SolutionUniqueName", "f6c5b2nosuch")));
                Case("SolutionUniqueName empty", message, Base(("SolutionUniqueName", "")));
                Case("SolutionUniqueName an Int32", message, Base(("SolutionUniqueName", 1)));
                Case("no parameter", message);
                foreach (var (label, who) in new[] { ("a member holding prvWriteOptionSet only", choices), ("a member with read only", reader) })
                {
                    cases.Add(($"{message}, the global choice, {label}", () => Plain(message, Base()), who));
                    cases.Add(($"{message}, the Picklist, {label}", () => Plain(message,
                        [.. Base().Where(p => p.Item1 != "OptionSetName"), ("EntityLogicalName", Table), ("AttributeLogicalName", Pick)]), who));
                }
            }
            Case("Value missing", "UpdateOptionValue", set, ("MergeLabels", true));
            cases.Add(("InsertOptionValue, a system table's choice, a member holding prvWriteOptionSet only", () => new InsertOptionValueRequest
                { EntityLogicalName = Probe.SystemTable, AttributeLogicalName = Probe.SystemChoice, Label = Lbl("F") }, choices));

            var faults = 0;
            foreach (var (label, request, who) in cases)
            {
                var input = new Input(label, request);
                var sdk = await RunAsync(kit, components, input, "no session", async (r, s) =>
                    Answer((await metadata.ExecuteAsync(r, who, s, CancellationToken.None)).ToModel()));
                var model = await RunAsync(kit, components, input, "no session", async (r, s) =>
                    Answer(await metadata.ExecuteAsync(ShimRequest(r), who, s, CancellationToken.None)));
                model.Should().Be(sdk, label);
                if (namedLabel.Contains(label)) sdk.Should().StartWith("fault").And.Contain(", not a Label.", label);
                if (sdk.StartsWith("fault", StringComparison.Ordinal)) faults++;
            }
            namedLabel.Should().OnlyContain(l => cases.Any(c => c.Label == l));
            faults.Should().BeGreaterThan(cases.Count / 2, "most of the cases are refused");

            foreach (var message in Probe.Messages)
            {
                var input = new Input(message + ", a session without a transaction", () => message == "InsertOptionValue"
                    ? new InsertOptionValueRequest { OptionSetName = Choice, Label = Lbl("R") }
                    : new UpdateOptionValueRequest { OptionSetName = Choice, Value = One, MergeLabels = true });
                var sdk = await RunAsync(kit, components, input, "a session without a transaction", async (r, s) =>
                    Answer((await metadata.ExecuteAsync(r, admin, s, CancellationToken.None)).ToModel()));
                var model = await RunAsync(kit, components, input, "a session without a transaction", async (r, s) =>
                    Answer(await metadata.ExecuteAsync(ShimRequest(r), admin, s, CancellationToken.None)));
                sdk.Should().StartWith("fault: InvalidOperationException", input.Label);
                model.Should().Be(sdk, input.Label);
            }
        }
        finally
        {
            await StepsAsync(components.ResetAsync, world.RestoreStatusAsync, world.ForgetAsync);
        }
    }

    // ==== a run ======================================================================================================================

    /// <summary>
    /// One run of <paramref name="input"/>: the components set back, the managed layer laid when the input has one, then the call (with no
    /// session, in a caller's session committed or rolled back, or in a session without a transaction), then the answer or the fault and
    /// what the components hold after it, normalised.
    /// </summary>
    private static async Task<string> RunAsync(CoreScenarioKit kit, Components components, Input input, string mode,
        Func<OrganizationRequest, DataSession?, Task<string>> call)
    {
        await components.ResetAsync();
        if (input.Customizable is { } customizable)
        {
            await components.World.LayAsync("choice", "optionset", customizable);
            await components.World.LayAsync("column " + Pick, "attribute", customizable);
        }
        var request = input.Request();
        string answer;
        if (mode == "no session")
            answer = await OutcomeAsync(() => call(request, null));
        else
        {
            await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
            if (mode == "a session without a transaction")
                answer = await OutcomeAsync(() => call(request, new DataSession(conn, null)));
            else
            {
                await using var tx = await conn.BeginTransactionAsync();
                var session = new DataSession(conn, tx);
                answer = await OutcomeAsync(() => call(request, session));
                if (mode == "a caller's session committed" && !answer.StartsWith("fault", StringComparison.Ordinal))
                {
                    await tx.CommitAsync();
                    session.Committed();
                }
                else
                {
                    await tx.RollbackAsync();
                    session.RolledBack();
                }
            }
        }
        return kit.Normalize(answer + "\n" + await components.StateAsync());
    }

    /// <summary>The model answer: its name, then each result in order with its CLR type and value.</summary>
    private static string Answer(ModelResponse response) =>
        "answer " + (response.Name ?? "(null)") + string.Concat(response.Results.Select(r =>
            "; " + r.Key + "=" + (r.Value is null ? "null" : r.Value.GetType().Name + ":" + Convert.ToString(r.Value, CultureInfo.InvariantCulture))));

    private static async Task<string> OutcomeAsync(Func<Task<string>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception ex)
        {
            return "fault: " + FaultText(Unwrap(ex));
        }
    }
}
