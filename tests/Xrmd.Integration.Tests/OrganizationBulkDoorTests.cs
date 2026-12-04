using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Admin.Migration;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Bulk;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using ModelRecordCollection = Xrmd.Model.Records.RecordCollection;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6b2b, Task 3: the organization service's model door (<see cref="OrganizationService.ExecuteAsync(ModelRequest, CancellationToken)"/>)
/// takes CreateMultiple, UpdateMultiple, UpsertMultiple and DeleteMultiple and answers as <c>ExecuteAsync(OrganizationRequest)</c>
/// answers the SDK request the Web API's bulk actions send today. Each case runs twice on fresh rows, once through the SDK member (rows
/// <c>5xx</c>) and once through the door with the model twin of the same request (<see cref="SdkMessages.ToModel(OrganizationRequest)"/>
/// of a fresh copy, the values the SDK request shares between targets shared alike; rows <c>5xx + 50</c>); both runs must write the
/// same text: the answer (the SDK answer read into the model) or the fault with its error details, the request after the call (the SDK
/// caller's request read into the model, the door's model request, and which values targets share), the <c>ContextDumpPlugin</c>
/// dumps, the webhook bodies, the queued jobs and the stored rows. Ids, session tokens, versions and dates are written by role, so the
/// two runs compare equal when they behave alike.
/// </summary>
[Collection("xrmd")]
public sealed class OrganizationBulkDoorTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Plain = "new_f6bplain";
    private const string Sensor = "new_ed1sensor", SensorId = "new_ed1sensorid";
    private const string Cosmos = "new_ed2cosmos";
    private const string Pid = "partitionid", P = "f6b2b-p";
    private const string DumpType = "Xrmd.TestPlugins.ContextDumpPlugin", TargetsEditType = "Xrmd.TestPlugins.TargetsEditPlugin";
    private const string InPlaceType = "Xrmd.TestPlugins.InPlaceOptionPlugin", SetAttributeType = "Xrmd.TestPlugins.SetAttributePlugin";
    private const string SetTypedType = "Xrmd.TestPlugins.SetTypedAttributePlugin";
    private const string NoSuchTable = "new_f6b2bnosuch";
    private const int ChoiceA = 100000000, ChoiceB = 100000001;

    /// <summary>A name <c>new_name</c> (100 characters) refuses: 101 characters.</summary>
    private static readonly string TooLong = "f6b2b-" + new string('x', 95);

    private static readonly string[] BulkNames =
        [BulkTargets.CreateMultiple, BulkTargets.UpdateMultiple, BulkTargets.UpsertMultiple, BulkTargets.DeleteMultiple];

    /// <summary>The fixed id <c>d0d0d0d0-0000-4000-8000-0000f6b2b{n:D3}</c> (this class: 500 to 599).</summary>
    private static Guid Fixed(int n) => WebApiBulkProbeTests.Fixed(n);

    // The shared rows and principals, made once for the test (540 to 549); the runs use 500 to 539 and 550 to 589.
    private static Guid Member => Fixed(540);
    private static Guid MemberOid => Fixed(541);
    private static Guid MemberRole => Fixed(542);
    private static Guid Bare => Fixed(543);
    private static Guid BareOid => Fixed(544);
    private static Guid BareRole => Fixed(545);
    private static Guid Endpoint => Fixed(546);
    private static Guid Account => Fixed(547);

    /// <summary>The number of row slots of four ids each a run side uses (500 to 539, and 550 to 589 for the door).</summary>
    private const int Slots = 10;

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    // ==== the cases ==================================================================================================================

    /// <summary>The state of one run: its rows (four ids), the steps it registered and the rows the answer made.</summary>
    private sealed class Run(Guid[] ids)
    {
        public Guid[] Ids { get; } = ids;

        public Guid A => Ids[0];

        public Guid B => Ids[1];

        public Guid C => Ids[2];

        public Guid D => Ids[3];

        public List<Guid> Steps { get; } = [];

        public List<Guid> Made { get; } = [];
    }

    /// <summary>Who calls: the administrator, a member with the privileges, a member without them, the non-member, the administrator in a change set.</summary>
    private enum Who
    {
        Admin,
        Member,
        Bare,
        NonMember,
        ChangeSet,
    }

    /// <summary>
    /// A case: the SDK request, whether the SDK run faults (a guard that keeps the table meaningful), the arrangement, the caller, and
    /// the columns whose value the targets share (one instance; the model twin is given the same sharing).
    /// </summary>
    private sealed record BulkCase(string Name, Func<Run, OrganizationRequest> Sdk, bool Faults, Func<Run, Task>? Arrange = null,
        Who Who = Who.Admin, string[]? Shared = null);

    private static string PkOf(string table) => table + "id";

    /// <summary>A target of <paramref name="table"/> with its id and values; an elastic one with <c>partitionid</c> when given.</summary>
    private static Entity Row(string table, Guid id, params (string Name, object? Value)[] values)
    {
        var row = new Entity(table, id);
        foreach (var (name, value) in values) row[name] = value;
        return row;
    }

    /// <summary>An elastic target named by its key (the primary key and <c>partitionid</c>), as the route names an UpdateMultiple target with a partition.</summary>
    private static Entity Keyed(string table, Guid id, params (string Name, object? Value)[] values)
    {
        var row = Row(table, id, [(Pid, P), .. values]);
        row.KeyAttributes = new KeyAttributeCollection { { PkOf(table), id }, { Pid, P } };
        return row;
    }

    private static EntityCollection Of(string table, params Entity[] rows) => new(rows.ToList()) { EntityName = table };

    private static OrganizationRequest Bulk(string message, string table, params Entity[] rows) => message switch
    {
        BulkTargets.CreateMultiple => new CreateMultipleRequest { Targets = Of(table, rows) },
        BulkTargets.UpdateMultiple => new UpdateMultipleRequest { Targets = Of(table, rows) },
        BulkTargets.UpsertMultiple => new UpsertMultipleRequest { Targets = Of(table, rows) },
        _ => throw new ArgumentOutOfRangeException(nameof(message), message, "Not a bulk message with record targets."),
    };

    /// <summary>The DeleteMultiple request as the route sends it: an <see cref="EntityReferenceCollection"/> in <c>Targets</c>.</summary>
    private static OrganizationRequest Delete(params EntityReference[] targets) =>
        new(BulkTargets.DeleteMultiple) { [BulkTargets.TargetsParameter] = new EntityReferenceCollection(targets.ToList()) };

    private static EntityReference KeyedReference(string table, Guid id) =>
        new(table, new KeyAttributeCollection { { PkOf(table), id }, { Pid, P } }) { Id = id };

    /// <summary>
    /// The model twin of a case's request: the SDK request read into the model, then each column of <paramref name="shared"/> of every
    /// target set to the instance target 0 holds, as the SDK request shares it.
    /// </summary>
    private static ModelRequest ModelOf(OrganizationRequest request, string[]? shared)
    {
        var model = request.ToModel();
        if (shared is not null && model.Parameters.TryGetValue(BulkTargets.TargetsParameter, out var value) && value is ModelRecordCollection targets)
            foreach (var column in shared)
                for (var i = 1; i < targets.Records.Count; i++)
                    if (targets.Records[i].Attributes.ContainsKey(column))
                        targets.Records[i].Attributes[column] = targets.Records[0].Attributes[column];
        return model;
    }

    // ==== the arrangement ==========================================================================================================

    private static async Task<CoreScenarioKit> StartAsync(XrmdFixture fx)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsurePlainTableAsync(kit);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await ElasticMessageProbeTests.EnsureCosmosTableAsync(kit);
        await kit.EnsurePipeAsync();
        return kit;
    }

    // ==== a run ======================================================================================================================

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A session token as a value: between quotes or as the text of an XML element.</summary>
    private static readonly Regex QuotedToken = new(@"(?<=[""'>])0:(\d+)(?=[""'<])");
    private static readonly Regex IsoDate = new(@"\b(\d{4})-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?Z");
    private static readonly Regex DumpVersion = new(@"(versionnumber: Int64:)\d+");
    private static readonly Regex DumpRowVersion = new(@"(RowVersion: String:"")\d+");
    private static readonly Regex PayloadVersion = new(@"(""key"": ""versionnumber"",\s*""value"": )\d+");
    private static readonly Regex XmlVersion = new(@"(<(\w+:)?key>versionnumber</(\w+:)?key>\s*<(\w+:)?value[^>]*>)\d+");

    /// <summary>
    /// The run's text with later ISO dates <c>{date}</c>, version numbers and row versions by role, a custom table's object type code
    /// <c>OTC={otc}</c> and ids by role (<see cref="GuardKit.Normalize"/>).
    /// </summary>
    private static string Normalize(CoreScenarioKit kit, string text)
    {
        text = IsoDate.Replace(text, m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) < CoreDump.FixedDateYear ? m.Value : "{date}");
        text = DumpVersion.Replace(text, "$1{version}");
        text = DumpRowVersion.Replace(text, "$1{rowversion}");
        text = PayloadVersion.Replace(text, "$1\"{version}\"");
        text = XmlVersion.Replace(text, "$1{version}");
        return GuardKit.Normalize(kit, text);
    }

    /// <summary>A fault: <see cref="FaultText"/>, then every error detail by key, its value as JSON.</summary>
    private static string FaultDetailsText(Exception ex)
    {
        var fault = Unwrap(ex);
        var text = FaultText(fault);
        if (fault is XrmdFaultException { ErrorDetails.Count: > 0 } x)
            text += " details=" + string.Join(" ", x.ErrorDetails.OrderBy(d => d.Key, StringComparer.Ordinal)
                .Select(d => d.Key + ":" + JsonSerializer.Serialize(d.Value, Relaxed)));
        return text;
    }

    /// <summary>
    /// The answer: each result's type, the session token's text, the names of an UpsertMultiple's <c>Results</c>, then the response;
    /// an array of SDK responses (an UpsertMultiple's <c>Results</c>) read into model responses one by one.
    /// </summary>
    private static string AnswerText(ModelResponse response)
    {
        var view = new ModelResponse { Name = response.Name };
        foreach (var (key, value) in response.Results)
            view.Results[key] = value is OrganizationResponse[] sdk ? Array.ConvertAll(sdk, r => r.ToModel()) : value;
        var text = new StringBuilder("answer types:");
        foreach (var (key, value) in view.Results.OrderBy(p => p.Key, StringComparer.Ordinal))
            text.Append(' ').Append(key).Append('=').Append(value?.GetType().Name ?? "null");
        text.Append('\n');
        // The dump writes a session token by name only; its text is written here, then by role (the version of the row it names).
        if (view.Results.TryGetValue("x-ms-session-token", out var token))
            text.Append("answer session token: \"").Append(token).Append("\"\n");
        if (view.Results.TryGetValue("Results", out var results) && results is ModelResponse[] singles)
            text.Append("answer result names: ").Append(string.Join(" ", singles.Select(s => s?.Name ?? "null"))).Append('\n');
        return text.Append(CoreDump.ValueText("answer", view, fixedDates: true)).ToString();
    }

    /// <summary>
    /// Each value of a target that is an instance an earlier slot (of any target, in target then column order) already holds: the
    /// slot that holds it first. A choice or an amount is left out: the model's are immutable values, whose identity a model caller
    /// cannot observe (the values themselves are in the request's text).
    /// </summary>
    private static string SharingText(IReadOnlyList<IEnumerable<KeyValuePair<string, object?>>> targets)
    {
        var text = new StringBuilder();
        var seen = new Dictionary<object, string>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < targets.Count; i++)
            foreach (var (key, value) in targets[i])
            {
                if (value is null or string or ValueType or OptionSetValue or Money or Xrmd.Model.Records.ChoiceValue or Xrmd.Model.Records.MoneyValue)
                    continue;
                var slot = "target " + I(i) + " " + key;
                if (seen.TryGetValue(value, out var first)) text.Append(slot).Append(": the instance of ").Append(first).Append('\n');
                else seen[value] = slot;
            }
        return text.ToString();
    }

    private static string SdkSharingText(OrganizationRequest request) =>
        request.Parameters.TryGetValue(BulkTargets.TargetsParameter, out var value) && value is EntityCollection targets
            ? SharingText([.. targets.Entities.Select(e => e.Attributes.Select(a => new KeyValuePair<string, object?>(a.Key, a.Value)))])
            : "";

    private static string ModelSharingText(ModelRequest request) =>
        request.Parameters.TryGetValue(BulkTargets.TargetsParameter, out var value) && value is ModelRecordCollection targets
            ? SharingText([.. targets.Records.Select(r => (IEnumerable<KeyValuePair<string, object?>>)r.Attributes)])
            : "";

    /// <summary>The ids an answer names: a CreateMultiple's <c>Ids</c>.</summary>
    private static IEnumerable<Guid> IdsOf(ModelResponse response) =>
        response.Results.TryGetValue("Ids", out var ids) && ids is Guid[] list ? list : [];

    private OrganizationService ServiceOf(CoreScenarioKit kit, Who who) => who switch
    {
        Who.Member => TestServices.NewOrganizationService(kit.Services, MemberOid),
        Who.Bare => TestServices.NewOrganizationService(kit.Services, BareOid),
        Who.NonMember => TestServices.NewOrganizationService(kit.Services, NonMember),
        _ => TestServices.NewOrganizationService(kit.Services, fx.AdminObjectId),
    };

    /// <summary>
    /// One run of a case on <paramref name="ids"/>: the answer or the fault, the request after the call, the dumps, the webhook bodies,
    /// the queued jobs and the stored rows of the three probe tables, normalised. What the run made is removed before and after.
    /// </summary>
    private async Task<string> RunAsync(CoreScenarioKit kit, BulkCase c, Guid[] ids, bool door, WebhookDeliveryTests.Receiver? receiver)
    {
        await WebApiBulkProbeTests.ForgetRowsAsync(kit, ids);
        var arranged = await DumpIdsAsync(kit);
        var jobsArranged = await JobIdsAsync(kit);
        var run = new Run(ids);
        try
        {
            if (c.Arrange is not null) await c.Arrange(run);
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            var dumpsBefore = await DumpIdsAsync(kit);
            var jobsBefore = await JobIdsAsync(kit);
            while (receiver is not null && receiver.Requests.TryDequeue(out _)) { }
            var sdkRequest = c.Sdk(run);
            var modelRequest = door ? ModelOf(c.Sdk(run), c.Shared) : null;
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
                    service = ServiceOf(kit, c.Who);
                ModelResponse? answer = null;
                try
                {
                    answer = door ? await service.ExecuteAsync(modelRequest!) : (await service.ExecuteAsync(sdkRequest)).ToModel();
                }
                catch (Exception ex)
                {
                    text.Append("fault: ").Append(FaultDetailsText(ex)).Append('\n');
                }
                // Outside the catch: an error of the harness itself fails the test rather than reading as a fault.
                if (answer is not null)
                {
                    text.Append(AnswerText(answer));
                    run.Made.AddRange(IdsOf(answer).Where(id => !ids.Contains(id)));
                }
            }
            finally
            {
                if (changeSet is not null) await changeSet.DisposeAsync();
            }
            text.Append(CoreDump.ValueText("request after the call", door ? modelRequest : sdkRequest.ToModel(), fixedDates: true));
            text.Append(door ? ModelSharingText(modelRequest!) : SdkSharingText(sdkRequest));
            text.Append(await DumpsAsync(kit, dumpsBefore));
            if (receiver is not null)
            {
                var bodies = receiver.Requests.ToList();
                text.Append("webhook bodies: ").Append(I(bodies.Count)).Append('\n');
                foreach (var received in bodies) text.Append(Payload(received.Text, sortKeyValues: false)).Append('\n');
                receiver.Errors.Should().BeEmpty();
            }
            text.Append(await WebApiBulkProbeTests.OrderedJobsAsync(kit, jobsBefore));
            var rows = ids.Concat(run.Made).ToList();
            foreach (var table in new[] { Plain, Sensor, Cosmos })
                text.Append(await WebApiBulkProbeTests.StoredAsync(kit, table, rows));
            // Session tokens by role: the version an elastic row of the run holds now.
            var versions = await WebApiBulkProbeTests.VersionsAsync(kit, rows);
            var written = QuotedToken.Replace(text.ToString(), m => versions.TryGetValue(long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), out var row)
                ? "0:{version of row " + row.ToString("D") + "}"
                : "0:{version}");
            return Normalize(kit, written);
        }
        finally
        {
            await StepsAsync(
                () => ForgetDumpsAsync(kit, arranged),
                () => ForgetJobsAsync(kit, jobsArranged),
                () => ForgetRegistrationsAsync(kit, run.Steps, []),
                () => WebApiBulkProbeTests.ForgetRowsAsync(kit, ids.Concat(run.Made)));
        }
    }

    /// <summary>The four ids of a run in slot <paramref name="slot"/>: <c>500 + 4 × slot</c> on, plus 50 for the door.</summary>
    private static Guid[] IdsOf(int slot, bool door) => [.. Enumerable.Range(500 + 4 * slot + (door ? 50 : 0), 4).Select(Fixed)];

    /// <summary>Runs every case of a section through the SDK member, then through the door, appending each difference.</summary>
    private async Task CompareAsync(CoreScenarioKit kit, string section, IReadOnlyList<BulkCase> cases, StringBuilder differences, Counter counter,
        WebhookDeliveryTests.Receiver? receiver = null)
    {
        foreach (var c in cases)
        {
            var slot = counter.Next() % Slots;
            var sdk = await RunAsync(kit, c, IdsOf(slot, door: false), door: false, receiver);
            var door = await RunAsync(kit, c, IdsOf(slot, door: true), door: true, receiver);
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

    private void Timed(Stopwatch clock, string test) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{test}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));

    // ==== Door_answers_like_the_sdk_edge_for_bulk ===================================================================================

    /// <summary>
    /// Review Focus 1 to 5. Section <c>contexts</c>: <c>ContextDumpPlugin</c> at 10, 20 and 40, a webhook step at 40 and an asynchronous
    /// step at 40 (each one rank later on a single-record message) on CreateMultiple, UpdateMultiple, Create and Update of
    /// <c>new_f6bplain</c> and on Create, Update, Upsert and Delete of <c>new_ed1sensor</c>; the three record bulk messages on
    /// <c>new_f6bplain</c> and the four on <c>new_ed1sensor</c> (with and without <c>partitionid</c>, an UpdateMultiple and a
    /// DeleteMultiple target by key). Section <c>steps</c>: <c>TargetsEditPlugin</c> at 20 on CreateMultiple and UpdateMultiple of
    /// <c>new_f6bplain</c> (each edit); <c>InPlaceOptionPlugin</c> at 40 and <c>SetAttributePlugin</c> at 20 on Create of
    /// <c>new_ed2cosmos</c> with targets sharing one <c>OptionSetValue</c> and one <c>EntityReference</c>, and on row2, on row3, and on row1
    /// followed by a <c>SetTypedAttributePlugin</c> of the same single, with three targets sharing one <c>OptionSetValue</c>; <c>SetTypedAttributePlugin</c>
    /// at 40 on Create of <c>new_ed2cosmos</c> giving each of two targets sharing one <c>OptionSetValue</c> another; <c>SetAttributePlugin</c> at
    /// 20 on CreateMultiple of <c>new_f6bplain</c>; an elastic target named by its key alone; an UpdateMultiple of <c>new_ed2cosmos</c>
    /// whose second target is refused. Section <c>faults</c>: inputs the request itself carries (no or another <c>Targets</c>, an empty
    /// one, targets of another or an unknown table, an unknown column, repeated ids, a refused value, DeleteMultiple on a standard table)
    /// and the valid requests, each as a member with the privileges, a member without them and the non-member; the messages in a change
    /// set. Section <c>answers</c>: <c>Ids</c> in target order, targets without their key, the session token of the last write, the
    /// optional parameters. Then the migration lock on a database of its own.
    /// </summary>
    [Fact]
    public async Task Door_answers_like_the_sdk_edge_for_bulk()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        var runRows = Enumerable.Range(500, 40).Concat(Enumerable.Range(550, 40)).Select(Fixed).ToList();
        Task CleanAsync() => StepsAsync(
            () => ForgetRegistrationsAsync(kit, steps, types),
            () => ForgetEndpointAsync(kit, Endpoint),
            () => WebApiBulkProbeTests.ForgetRowsAsync(kit, runRows),
            () => WebApiRelationProbeTests.ForgetPrincipalsAsync(kit, [Member, Bare], [MemberRole, BareRole], []),
            () => WebApiBulkProbeTests.ForgetRowsAsync(kit, [Account]));
        await CleanAsync();
        var differences = new StringBuilder();
        var counter = new Counter();
        try
        {
            for (var slot = 0; slot < Slots; slot++)
                foreach (var door in new[] { false, true })
                {
                    var ids = IdsOf(slot, door);
                    for (var k = 0; k < ids.Length; k++) kit.Name(ids[k], "row " + (char)('a' + k));
                }
            kit.Name(Member, "member");
            kit.Name(MemberOid, "member object id");
            kit.Name(MemberRole, "member role");
            kit.Name(Bare, "member without the privileges");
            kit.Name(BareOid, "member without the privileges object id");
            kit.Name(BareRole, "member without the privileges role");
            kit.Name(NonMember, "non-member object id");
            kit.Name(Endpoint, "endpoint");
            kit.Name(Account, "account");
            await kit.Admin.CreateAsync(new Entity("account", Account) { ["name"] = "f6b2b door account" });
            await WebApiRelationProbeTests.UserAsync(kit, Member, MemberOid, "f6b2b door member");
            var privileges = new[] { "Create", "Read", "Write", "Delete", "Append", "AppendTo" }
                .SelectMany(verb => new[] { ("prv" + verb + Plain, DepthMask.Global), ("prv" + verb + Sensor, DepthMask.Global) }).ToArray();
            await WebApiRelationProbeTests.RoleAsync(kit, MemberRole, "f6b2b door member role", privileges);
            await WebApiRelationProbeTests.UserAsync(kit, Bare, BareOid, "f6b2b door member without the privileges");
            await WebApiRelationProbeTests.RoleAsync(kit, BareRole, "f6b2b door member without the privileges role", ("prvReadAccount", DepthMask.Basic));
            foreach (var (user, role) in new[] { (Member, MemberRole), (Bare, BareRole) })
                await TestSql.ExecAsync(kit.ConnectionString,
                    "INSERT INTO data.systemuserroles (systemuserrolesid, systemuserid, roleid, createdon, modifiedon, statecode, statuscode) VALUES (NEWID(), @u, @r, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)",
                    ("@u", user), ("@r", role));
            kit.Cache.Invalidate();
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var registry = kit.Services.GetRequiredService<StepRegistry>();
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, DumpType);
            var editType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, TargetsEditType);
            var inPlaceType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, InPlaceType);
            var setType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, SetAttributeType);
            var setTypedType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, SetTypedType);
            types.AddRange([dumpType, editType, inPlaceType, setType, setTypedType]);

            // ---- the arrangements ------------------------------------------------------------------------------------------------
            Task Create(string table, Guid id, string name, string? partition = null)
            {
                var row = new Entity(table, id) { [table == Cosmos ? "pb_name" : "new_name"] = name };
                if (partition is not null) row[Pid] = partition;
                return kit.Admin.CreateAsync(row);
            }
            Func<Run, Task> Stored(string table, string? partition, params int[] which) => async r =>
            {
                foreach (var i in which) await Create(table, r.Ids[i], "f6b2b door stored " + (char)('a' + i), partition);
            };
            Func<Run, Task> WithStep(Func<Run, Task>? arrange, Guid type, string message, string table, int stage, Func<Run, string> config) => async r =>
            {
                if (arrange is not null) await arrange(r);
                r.Steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, type, message, table, stage, config: config(r)));
            };

            // ---- contexts --------------------------------------------------------------------------------------------------------
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, Endpoint)
            {
                ["name"] = "f6b2b door hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6b2b-d00r",
            });
            var contextSteps = new List<Guid>();
            foreach (var (table, messages) in new[]
                     {
                         (Plain, new[] { "CreateMultiple", "UpdateMultiple", "Create", "Update" }),
                         (Sensor, new[] { "Create", "Update", "Upsert", "Delete" }),
                     })
                foreach (var message in messages)
                {
                    // A bulk message's step and a single message's step never share a rank.
                    var single = message.EndsWith("Multiple", StringComparison.Ordinal) ? 0 : 1;
                    foreach (var stage in new[] { 10, 20, 40 })
                        contextSteps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, table, stage, rank: 1 + single, config: TestEntities.PipeLog2));
                    contextSteps.Add(await WebApiBulkProbeTests.WebhookStepAsync(kit, Endpoint, message, table, 3 + single));
                    contextSteps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, table, 40, mode: 1, rank: 5 + single, config: TestEntities.PipeLog2));
                }
            steps.AddRange(contextSteps);
            registry.Invalidate();
            await CompareAsync(kit, "contexts", [
                new("standard: CreateMultiple", r => Bulk("CreateMultiple", Plain, Row(Plain, r.A, ("new_name", "f6b2b door a"), ("new_count", 1)),
                    Row(Plain, r.B, ("new_name", "f6b2b door b"), ("new_count", 2))), false),
                new("standard: UpdateMultiple", r => Bulk("UpdateMultiple", Plain, Row(Plain, r.A, ("new_text", "t1")),
                    Row(Plain, r.B, ("new_text", "t2"), ("new_count", 4))), false, Stored(Plain, null, 0, 1)),
                new("standard: UpsertMultiple, a new row, then a stored one", r => Bulk("UpsertMultiple", Plain, Row(Plain, r.A, ("new_name", "f6b2b door a")),
                    Row(Plain, r.B, ("new_text", "t6"))), false, Stored(Plain, null, 1)),
                new("elastic: CreateMultiple, a target with partitionid, one without", r => Bulk("CreateMultiple", Sensor,
                    Row(Sensor, r.A, ("new_name", "f6b2b door a"), (Pid, P), ("new_value", 11)), Row(Sensor, r.B, ("new_name", "f6b2b door b"), ("new_value", 12))), false),
                new("elastic: UpdateMultiple, a target by key, one by id", r => Bulk("UpdateMultiple", Sensor,
                    Keyed(Sensor, r.A, ("new_value", 13)), Row(Sensor, r.B, ("new_value", 14))), false, async r =>
                    {
                        await Create(Sensor, r.A, "f6b2b door a", P);
                        await Create(Sensor, r.B, "f6b2b door b");
                    }),
                new("elastic: UpsertMultiple, a new row, then a stored one, with partitionid", r => Bulk("UpsertMultiple", Sensor,
                    Row(Sensor, r.A, ("new_name", "f6b2b door a"), (Pid, P)), Row(Sensor, r.B, ("new_name", "f6b2b door b upserted"), (Pid, P), ("new_value", 16))),
                    false, Stored(Sensor, P, 1)),
                new("elastic: UpsertMultiple without partitionid", r => Bulk("UpsertMultiple", Sensor,
                    Row(Sensor, r.A, ("new_name", "f6b2b door a")), Row(Sensor, r.B, ("new_name", "f6b2b door b upserted"))), false, Stored(Sensor, null, 1)),
                new("elastic: DeleteMultiple, a target by key, one by id", r => Delete(KeyedReference(Sensor, r.A), new EntityReference(Sensor, r.B)), false,
                    async r =>
                    {
                        await Create(Sensor, r.A, "f6b2b door a", P);
                        await Create(Sensor, r.B, "f6b2b door b");
                    }),
            ], differences, counter, receiver);
            await ForgetRegistrationsAsync(kit, contextSteps, []);
            await ForgetEndpointAsync(kit, Endpoint);
            options.WebhookAllowAnyPort = allowAnyPort;

            // ---- steps -----------------------------------------------------------------------------------------------------------
            var dumpSteps = new List<Guid>
            {
                await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, "Create", Plain, 40, config: TestEntities.PipeLog2),
                await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, "Update", Plain, 40, config: TestEntities.PipeLog2),
            };
            steps.AddRange(dumpSteps);
            var stepCases = new List<BulkCase>();
            foreach (var action in new[] { "CreateMultiple", "UpdateMultiple" })
                foreach (var (mode, editFaults) in new (string, bool)[]
                         {
                             ("empty", true), ($"add:{Plain}:new_name=f6b2b door added", action == "UpdateMultiple"),
                             ("repeat:new_name=f6b2b door repeated", action == "CreateMultiple"), ("removesecond", false), ("setid:1:{0}", action == "UpdateMultiple"),
                         })
                {
                    var arrange = action == "UpdateMultiple" ? Stored(Plain, null, 0, 1) : null;
                    stepCases.Add(new($"TargetsEditPlugin at 20 on {action}: {mode.Split(':')[0]}", r => action == "CreateMultiple"
                            ? Bulk(action, Plain, Row(Plain, r.A, ("new_name", "f6b2b door a")), Row(Plain, r.B, ("new_name", "f6b2b door b")))
                            : Bulk(action, Plain, Row(Plain, r.A, ("new_text", "updated a")), Row(Plain, r.B, ("new_text", "updated b"))),
                        editFaults, WithStep(arrange, editType, action, Plain, 20, r => string.Format(CultureInfo.InvariantCulture, mode, r.C))));
                }
            stepCases.AddRange([
                new("InPlaceOptionPlugin at 40 on Create of new_ed2cosmos: two targets sharing one OptionSetValue and one EntityReference", r =>
                    {
                        var choice = new OptionSetValue(ChoiceA);
                        var reference = new EntityReference("account", Account);
                        return Bulk("CreateMultiple", Cosmos,
                            Row(Cosmos, r.A, ("pb_name", "f6b2b door row1"), (Pid, P), ("new_choice", choice), ("new_accountid", reference)),
                            Row(Cosmos, r.B, ("pb_name", "f6b2b door row2"), (Pid, P), ("new_choice", choice), ("new_accountid", reference)));
                    }, false, WithStep(null, inPlaceType, "Create", Cosmos, 40, _ => $"new_choice={I(ChoiceB)}|pb_name=f6b2b door row1"),
                    Shared: ["new_choice", "new_accountid"]),
                .. new[] { 2, 3 }.Select(row => new BulkCase(
                    $"InPlaceOptionPlugin at 40 on Create of new_ed2cosmos, on row{I(row)}: three targets sharing one OptionSetValue", r =>
                    {
                        var choice = new OptionSetValue(ChoiceA);
                        return Bulk("CreateMultiple", Cosmos, Row(Cosmos, r.A, ("pb_name", "f6b2b door row1"), (Pid, P), ("new_choice", choice)),
                            Row(Cosmos, r.B, ("pb_name", "f6b2b door row2"), (Pid, P), ("new_choice", choice)),
                            Row(Cosmos, r.C, ("pb_name", "f6b2b door row3"), (Pid, P), ("new_choice", choice)));
                    }, false, WithStep(null, inPlaceType, "Create", Cosmos, 40, _ => $"new_choice={I(ChoiceB)}|pb_name=f6b2b door row{I(row)}"),
                    Shared: ["new_choice"])),
                new("InPlaceOptionPlugin at 40 (rank 1) on row1, then SetTypedAttributePlugin at 40 (rank 2) on Create of new_ed2cosmos: "
                    + "three targets sharing one OptionSetValue", r =>
                    {
                        var choice = new OptionSetValue(ChoiceA);
                        return Bulk("CreateMultiple", Cosmos, Row(Cosmos, r.A, ("pb_name", "f6b2b door row1"), (Pid, P), ("new_choice", choice)),
                            Row(Cosmos, r.B, ("pb_name", "f6b2b door row2"), (Pid, P), ("new_choice", choice)),
                            Row(Cosmos, r.C, ("pb_name", "f6b2b door row3"), (Pid, P), ("new_choice", choice)));
                    }, false, async r =>
                    {
                        r.Steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, inPlaceType, "Create", Cosmos, 40, rank: 1,
                            config: $"new_choice={I(ChoiceB)}|pb_name=f6b2b door row1"));
                        r.Steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, setTypedType, "Create", Cosmos, 40, rank: 2,
                            config: $"new_choice=option:{I(ChoiceA)}"));
                    }, Shared: ["new_choice"]),
                new("SetTypedAttributePlugin at 40 on Create of new_ed2cosmos: two targets sharing one OptionSetValue, each given another", r =>
                    {
                        var choice = new OptionSetValue(ChoiceA);
                        return Bulk("CreateMultiple", Cosmos, Row(Cosmos, r.A, ("pb_name", "f6b2b door row1"), (Pid, P), ("new_choice", choice)),
                            Row(Cosmos, r.B, ("pb_name", "f6b2b door row2"), (Pid, P), ("new_choice", choice)));
                    }, false, WithStep(null, setTypedType, "Create", Cosmos, 40, _ => $"new_choice=option:{I(ChoiceB)}"), Shared: ["new_choice"]),
                new("SetAttributePlugin at 20 on Create of new_ed2cosmos", r => Bulk("CreateMultiple", Cosmos,
                        Row(Cosmos, r.A, ("pb_name", "f6b2b door row3"), (Pid, P)), Row(Cosmos, r.B, ("pb_name", "f6b2b door row4"), (Pid, P), ("new_text", "given"))),
                    false, WithStep(null, setType, "Create", Cosmos, 20, _ => "new_text=f6b2b set at 20")),
                new("SetAttributePlugin at 20 on CreateMultiple of new_f6bplain", r => Bulk("CreateMultiple", Plain,
                        Row(Plain, r.A, ("new_name", "f6b2b door plain 1")), Row(Plain, r.B, ("new_name", "f6b2b door plain 2"), ("new_text", "given"))),
                    false, WithStep(null, setType, "CreateMultiple", Plain, 20, _ => "new_text=f6b2b set at 20")),
                new("elastic: CreateMultiple, a target named by its key attributes alone", r =>
                    {
                        var keyed = new Entity(Sensor) { ["new_name"] = "f6b2b door keyed", [Pid] = P };
                        keyed.KeyAttributes = new KeyAttributeCollection { { SensorId, r.A }, { Pid, P } };
                        return Bulk("CreateMultiple", Sensor, keyed, Row(Sensor, r.B, ("new_name", "f6b2b door b"), (Pid, P)));
                    }, false),
                new("UpdateMultiple of new_ed2cosmos, the second target refused, the targets sharing one OptionSetValue", r =>
                    {
                        var choice = new OptionSetValue(ChoiceB);
                        return Bulk("UpdateMultiple", Cosmos, Row(Cosmos, r.A, (Pid, P), ("new_text", "u5"), ("new_choice", choice)),
                            Row(Cosmos, r.B, (Pid, P), ("pb_name", TooLong), ("new_choice", choice)), Row(Cosmos, r.C, (Pid, P), ("new_text", "u7"), ("new_choice", choice)));
                    }, true, async r =>
                    {
                        foreach (var (id, name) in new[] { (r.A, "f6b2b door row5"), (r.B, "f6b2b door row6"), (r.C, "f6b2b door row7") })
                            await kit.Admin.CreateAsync(new Entity(Cosmos, id) { ["pb_name"] = name, [Pid] = P, ["new_choice"] = new OptionSetValue(ChoiceA) });
                    }, Shared: ["new_choice"]),
            ]);
            await CompareAsync(kit, "steps", stepCases, differences, counter);
            await ForgetRegistrationsAsync(kit, dumpSteps, []);

            // ---- faults ----------------------------------------------------------------------------------------------------------
            var faults = new List<BulkCase>();
            foreach (var who in new[] { Who.Member, Who.Bare, Who.NonMember })
            {
                var prefix = who switch
                {
                    Who.Member => "a member with the privileges: ",
                    Who.Bare => "a member without the privileges: ",
                    _ => "the non-member: ",
                };
                var granted = who == Who.Member;
                faults.AddRange([
                    new(prefix + "CreateMultiple without Targets", _ => new OrganizationRequest("CreateMultiple"), true, null, who),
                    new(prefix + "UpdateMultiple with Targets of another type", r => new OrganizationRequest("UpdateMultiple")
                    {
                        ["Targets"] = new EntityReferenceCollection { new EntityReference(Plain, r.A) },
                    }, true, Stored(Plain, null, 0), who),
                    new(prefix + "DeleteMultiple with Targets of another type", r => new OrganizationRequest("DeleteMultiple")
                    {
                        ["Targets"] = Of(Sensor, Row(Sensor, r.A, (Pid, P))),
                    }, true, Stored(Sensor, P, 0), who),
                    new(prefix + "CreateMultiple with an empty Targets on a standard table", _ => Bulk("CreateMultiple", Plain), true, null, who),
                    new(prefix + "CreateMultiple with an empty Targets on an elastic table", _ => Bulk("CreateMultiple", Sensor), true, null, who),
                    new(prefix + "DeleteMultiple with an empty Targets", _ => Delete(), true, null, who),
                    new(prefix + "CreateMultiple, the second target of another table", r => Bulk("CreateMultiple", Plain,
                        Row(Plain, r.A, ("new_name", "f6b2b door a")), Row(Sensor, r.B, ("new_name", "f6b2b door b"), (Pid, P))), true, null, who),
                    new(prefix + "CreateMultiple of an unknown table", r => Bulk("CreateMultiple", NoSuchTable, Row(NoSuchTable, r.A, ("new_name", "x"))), true, null, who),
                    new(prefix + "standard: CreateMultiple, a target with an unknown column", r => Bulk("CreateMultiple", Plain,
                        Row(Plain, r.A, ("new_name", "f6b2b door a"), ("new_f6b2bnosuch", "x"))), true, null, who),
                    new(prefix + "elastic: CreateMultiple, a target with an unknown column", r => Bulk("CreateMultiple", Sensor,
                        Row(Sensor, r.A, ("new_name", "f6b2b door a"), (Pid, P), ("new_f6b2bnosuch", "x"))), true, null, who),
                    new(prefix + "standard: UpsertMultiple repeating an id, the second a value too long", r => Bulk("UpsertMultiple", Plain,
                        Row(Plain, r.A, ("new_name", "f6b2b door a")), Row(Plain, r.A, ("new_name", TooLong))), true, null, who),
                    new(prefix + "standard: UpsertMultiple repeating an id", r => Bulk("UpsertMultiple", Plain,
                        Row(Plain, r.A, ("new_name", "f6b2b door a")), Row(Plain, r.A, ("new_name", "f6b2b door a again"))), true, null, who),
                    new(prefix + "standard: UpsertMultiple, a value too long", r => Bulk("UpsertMultiple", Plain,
                        Row(Plain, r.A, ("new_name", "f6b2b door a")), Row(Plain, r.B, ("new_name", TooLong))), true, null, who),
                    new(prefix + "elastic: UpsertMultiple repeating an id, the second a value too long", r => Bulk("UpsertMultiple", Sensor,
                        Row(Sensor, r.A, ("new_name", "f6b2b door a"), (Pid, P)), Row(Sensor, r.A, ("new_name", TooLong), (Pid, P))), true, null, who),
                    new(prefix + "elastic: UpsertMultiple repeating an id", r => Bulk("UpsertMultiple", Sensor,
                        Row(Sensor, r.A, ("new_name", "f6b2b door a"), (Pid, P)), Row(Sensor, r.A, ("new_name", "f6b2b door a again"), (Pid, P))), true, null, who),
                    new(prefix + "elastic: UpsertMultiple, a value too long", r => Bulk("UpsertMultiple", Sensor,
                        Row(Sensor, r.A, ("new_name", "f6b2b door a"), (Pid, P)), Row(Sensor, r.B, ("new_name", TooLong), (Pid, P))), true, null, who),
                    new(prefix + "standard: UpdateMultiple repeating an id", r => Bulk("UpdateMultiple", Plain,
                        Row(Plain, r.A, ("new_text", "first")), Row(Plain, r.A, ("new_text", "second"))), !granted, Stored(Plain, null, 0), who),
                    new(prefix + "elastic: UpdateMultiple repeating an id", r => Bulk("UpdateMultiple", Sensor,
                        Row(Sensor, r.A, (Pid, P), ("new_value", 1)), Row(Sensor, r.A, (Pid, P), ("new_value", 2))), !granted, Stored(Sensor, P, 0), who),
                    new(prefix + "standard: CreateMultiple, the second target refused by the validation", r => Bulk("CreateMultiple", Plain,
                        Row(Plain, r.A, ("new_name", "f6b2b door a")), Row(Plain, r.B, ("new_name", TooLong)), Row(Plain, r.C, ("new_name", "f6b2b door c"))),
                        true, null, who),
                    new(prefix + "elastic: CreateMultiple, the second target refused by the validation", r => Bulk("CreateMultiple", Sensor,
                        Row(Sensor, r.A, ("new_name", "f6b2b door a"), (Pid, P)), Row(Sensor, r.B, ("new_name", TooLong), (Pid, P)),
                        Row(Sensor, r.C, ("new_name", "f6b2b door c"), (Pid, P))), true, null, who),
                    new(prefix + "DeleteMultiple on a standard table", r => Delete(new EntityReference(Plain, r.A)), true, Stored(Plain, null, 0), who),
                ]);
                foreach (var table in new[] { Plain, Sensor })
                {
                    var partition = table == Sensor ? P : null;
                    Entity Target(Guid id, string name) => table == Sensor ? Row(table, id, ("new_name", name), (Pid, P)) : Row(table, id, ("new_name", name));
                    faults.AddRange([
                        new($"{prefix}CreateMultiple on {table}", r => Bulk("CreateMultiple", table, Target(r.A, "f6b2b door a"), Target(r.B, "f6b2b door b")),
                            !granted, null, who),
                        new($"{prefix}UpdateMultiple on {table}", r => Bulk("UpdateMultiple", table, Target(r.A, "f6b2b door a updated"), Target(r.B, "f6b2b door b updated")),
                            !granted, Stored(table, partition, 0, 1), who),
                        new($"{prefix}UpsertMultiple on {table}", r => Bulk("UpsertMultiple", table, Target(r.A, "f6b2b door a"), Target(r.B, "f6b2b door b upserted")),
                            !granted, Stored(table, partition, 1), who),
                    ]);
                }
                faults.Add(new($"{prefix}DeleteMultiple on {Sensor}", r => Delete(KeyedReference(Sensor, r.A), KeyedReference(Sensor, r.B)), !granted,
                    Stored(Sensor, P, 0, 1), who));
            }
            foreach (var table in new[] { Plain, Sensor })
            {
                var partition = table == Sensor ? P : null;
                var elastic = table == Sensor;
                Entity Target(Guid id, string name) => elastic ? Row(table, id, ("new_name", name), (Pid, P)) : Row(table, id, ("new_name", name));
                var other = elastic ? Plain : Sensor;
                faults.AddRange([
                    new($"a change set: CreateMultiple on {table}", r => Bulk("CreateMultiple", table, Target(r.A, "f6b2b door a"), Target(r.B, "f6b2b door b")),
                        elastic, null, Who.ChangeSet),
                    new($"a change set: UpdateMultiple on {table}", r => Bulk("UpdateMultiple", table, Target(r.A, "f6b2b door a updated"), Target(r.B, "f6b2b door b updated")),
                        elastic, Stored(table, partition, 0, 1), Who.ChangeSet),
                    new($"a change set: UpsertMultiple on {table}", r => Bulk("UpsertMultiple", table, Target(r.A, "f6b2b door a"), Target(r.B, "f6b2b door b upserted")),
                        elastic, Stored(table, partition, 1), Who.ChangeSet),
                    new($"a change set: DeleteMultiple on {table}", r => Delete(elastic ? KeyedReference(table, r.A) : new EntityReference(table, r.A),
                        elastic ? KeyedReference(table, r.B) : new EntityReference(table, r.B)), true, Stored(table, partition, 0, 1), Who.ChangeSet),
                    new($"a change set: CreateMultiple on {table}, an empty Targets", _ => Bulk("CreateMultiple", table), true, null, Who.ChangeSet),
                    new($"a change set: UpsertMultiple on {table}, repeating an id", r => Bulk("UpsertMultiple", table, Target(r.A, "f6b2b door a"),
                        Target(r.A, "f6b2b door a again")), true, null, Who.ChangeSet),
                    new($"a change set: CreateMultiple on {table}, the second target of {other}", r => Bulk("CreateMultiple", table, Target(r.A, "f6b2b door a"),
                        other == Sensor ? Row(other, r.B, ("new_name", "f6b2b door b"), (Pid, P)) : Row(other, r.B, ("new_name", "f6b2b door b"))), true, null, Who.ChangeSet),
                ]);
            }
            await CompareAsync(kit, "faults", faults, differences, counter);

            // ---- answers ---------------------------------------------------------------------------------------------------------
            await CompareAsync(kit, "answers", [
                new("standard: CreateMultiple, Ids in target order", r => Bulk("CreateMultiple", Plain, Row(Plain, r.C, ("new_name", "f6b2b door c")),
                    Row(Plain, r.A, ("new_name", "f6b2b door a")), Row(Plain, r.B, ("new_name", "f6b2b door b"))), false),
                new("elastic: CreateMultiple, Ids in target order", r => Bulk("CreateMultiple", Sensor, Row(Sensor, r.C, ("new_name", "f6b2b door c"), (Pid, P)),
                    Row(Sensor, r.A, ("new_name", "f6b2b door a")), Row(Sensor, r.B, ("new_name", "f6b2b door b"), (Pid, P))), false),
                new("standard: CreateMultiple, a target without its key", r => Bulk("CreateMultiple", Plain, Row(Plain, r.A, ("new_name", "f6b2b door a")),
                    new Entity(Plain) { ["new_name"] = "f6b2b door made by the server" }), false),
                new("elastic: CreateMultiple, a target without its key", r => Bulk("CreateMultiple", Sensor, Row(Sensor, r.A, ("new_name", "f6b2b door a"), (Pid, P)),
                    new Entity(Sensor) { ["new_name"] = "f6b2b door made by the server", [Pid] = P }), false),
                new("standard: CreateMultiple with SuppressDuplicateDetection", r =>
                    {
                        var request = Bulk("CreateMultiple", Plain, Row(Plain, r.A, ("new_name", "f6b2b door a")));
                        request["SuppressDuplicateDetection"] = true;
                        return request;
                    }, false),
                new("elastic: CreateMultiple with the partitionId parameter", r =>
                    {
                        var request = Bulk("CreateMultiple", Sensor, Row(Sensor, r.A, ("new_name", "f6b2b door a")), Row(Sensor, r.B, ("new_name", "f6b2b door b")));
                        request["partitionId"] = P;
                        return request;
                    }, false),
                new("standard: UpdateMultiple", r => Bulk("UpdateMultiple", Plain, Row(Plain, r.A, ("new_text", "u1")), Row(Plain, r.B, ("new_text", "u2"))),
                    false, Stored(Plain, null, 0, 1)),
                new("elastic: UpdateMultiple", r => Bulk("UpdateMultiple", Sensor, Row(Sensor, r.A, (Pid, P), ("new_value", 1)), Row(Sensor, r.B, (Pid, P), ("new_value", 2))),
                    false, Stored(Sensor, P, 0, 1)),
                new("elastic: UpdateMultiple, the last target repeats the first's id", r => Bulk("UpdateMultiple", Sensor, Row(Sensor, r.A, (Pid, P), ("new_value", 3)),
                    Row(Sensor, r.B, (Pid, P), ("new_value", 4)), Row(Sensor, r.A, (Pid, P), ("new_value", 5))), false, Stored(Sensor, P, 0, 1)),
                new("standard: UpsertMultiple, creating, then updating", r => Bulk("UpsertMultiple", Plain, Row(Plain, r.A, ("new_name", "f6b2b door a")),
                    Row(Plain, r.B, ("new_name", "f6b2b door b upserted"))), false, Stored(Plain, null, 1)),
                new("elastic: UpsertMultiple, creating, then updating", r => Bulk("UpsertMultiple", Sensor, Row(Sensor, r.A, ("new_name", "f6b2b door a"), (Pid, P)),
                    Row(Sensor, r.B, ("new_name", "f6b2b door b upserted"), (Pid, P))), false, Stored(Sensor, P, 1)),
                new("elastic: UpsertMultiple, updating, then creating", r => Bulk("UpsertMultiple", Sensor, Row(Sensor, r.A, ("new_name", "f6b2b door a upserted"), (Pid, P)),
                    Row(Sensor, r.B, ("new_name", "f6b2b door b"), (Pid, P))), false, Stored(Sensor, P, 0)),
                new("elastic: DeleteMultiple", r => Delete(KeyedReference(Sensor, r.A), new EntityReference(Sensor, r.B)), false, async r =>
                {
                    await Create(Sensor, r.A, "f6b2b door a", P);
                    await Create(Sensor, r.B, "f6b2b door b");
                }),
            ], differences, counter);
        }
        finally
        {
            options.WebhookAllowAnyPort = allowAnyPort;
            await CleanAsync();
        }

        await LockedAsync(differences);
        Timed(clock, nameof(Door_answers_like_the_sdk_edge_for_bulk));
        differences.ToString().Should().BeEmpty("the model door answers as the SDK edge for the four bulk messages");
    }

    /// <summary>
    /// The migration lock as <c>MigrationLockTests</c> arranges it, on a database of its own: a queued run loaded into the host's lock.
    /// Each case runs through the host's own organization service as the administrator, through the SDK member and through the door,
    /// and both must give the same answer or fault and the same request after the call.
    /// </summary>
    private async Task LockedAsync(StringBuilder differences)
    {
        await using var app = fx.WithOwnDatabase(_ => { });
        var accessor = app.Services.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", fx.AdminObjectId.ToString())], "test")),
        };
        try
        {
            var runs = new MigrationRunStore(app.Services.GetRequiredService<IDbConnectionFactory>());
            var run = new MigrationRunRow(Guid.NewGuid(), null, "/data/import/locked.xrmpkg", MigrationRunStates.Queued, 0, "{}", null, null,
                Guid.Empty, DateTime.UtcNow, null, null, null);
            await runs.CreateRunAsync(run, default);
            await app.Services.GetRequiredService<MigrationLock>().LoadAsync(runs, default);
            var (a, b) = (Fixed(548), Fixed(549));
            Entity AccountRow(Guid id, string name) => new("account", id) { ["name"] = name };
            var cases = new (string Name, Func<OrganizationRequest> Sdk)[]
            {
                ("locked: CreateMultiple", () => Bulk("CreateMultiple", "account", AccountRow(a, "a"), AccountRow(b, "b"))),
                ("locked: UpdateMultiple", () => Bulk("UpdateMultiple", "account", AccountRow(a, "a"), AccountRow(b, "b"))),
                ("locked: UpsertMultiple", () => Bulk("UpsertMultiple", "account", AccountRow(a, "a"), AccountRow(b, "b"))),
                ("locked: DeleteMultiple", () => Delete(new EntityReference("account", a), new EntityReference("account", b))),
                ("locked: CreateMultiple without Targets", () => new OrganizationRequest("CreateMultiple")),
                ("locked: CreateMultiple, an empty Targets", () => Bulk("CreateMultiple", "account")),
                ("locked: UpsertMultiple repeating an id", () => Bulk("UpsertMultiple", "account", AccountRow(a, "a"), AccountRow(a, "a again"))),
                ("locked: CreateMultiple, the second target of another table", () => Bulk("CreateMultiple", "account", AccountRow(a, "a"),
                    new Entity("contact", b) { ["lastname"] = "b" })),
                ("locked: CreateMultiple of an unknown table", () => Bulk("CreateMultiple", NoSuchTable, Row(NoSuchTable, a))),
            };
            foreach (var c in cases)
            {
                async Task<string> RunLockedAsync(bool door)
                {
                    using var scope = app.Services.CreateScope();
                    var service = scope.ServiceProvider.GetRequiredService<OrganizationService>();
                    var sdkRequest = c.Sdk();
                    var model = door ? c.Sdk().ToModel() : null;
                    var text = new StringBuilder();
                    ModelResponse? answer = null;
                    try
                    {
                        answer = door ? await service.ExecuteAsync(model!) : (await service.ExecuteAsync(sdkRequest)).ToModel();
                    }
                    catch (Exception ex)
                    {
                        text.Append("fault: ").Append(FaultDetailsText(ex)).Append('\n');
                    }
                    if (answer is not null) text.Append(AnswerText(answer));
                    text.Append(CoreDump.ValueText("request after the call", door ? model : sdkRequest.ToModel(), fixedDates: true));
                    return text.ToString()
                        .Replace(a.ToString("D"), "{a}", StringComparison.Ordinal)
                        .Replace(b.ToString("D"), "{b}", StringComparison.Ordinal)
                        .Replace(run.RunId.ToString(), "{run}", StringComparison.Ordinal);
                }
                var sdk = await RunLockedAsync(door: false);
                var doorText = await RunLockedAsync(door: true);
                output.WriteLine($"=== {c.Name} ===\n{sdk}");
                if (!sdk.StartsWith("fault: ", StringComparison.Ordinal))
                    differences.Append("=== ").Append(c.Name).Append(" ===\nthe SDK run answers, against the case's arrangement:\n").Append(sdk);
                if (sdk != doorText)
                    differences.Append("=== ").Append(c.Name).Append(" ===\n--- SDK member\n").Append(sdk).Append("--- model door\n").Append(doorText);
            }
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    // ==== Bulk_names_pass_the_door_filter ===========================================================================================

    /// <summary>
    /// The door takes the four bulk names (compared ordinal): a request of each name without <c>Targets</c> gets the 400 of the
    /// missing parameter, never the <see cref="NotSupportedException"/> of a name the door does not take.
    /// </summary>
    [Fact]
    public async Task Bulk_names_pass_the_door_filter()
    {
        await using var kit = await StartAsync(fx);
        var service = TestServices.NewOrganizationService(kit.Services, fx.AdminObjectId);
        foreach (var name in BulkNames)
        {
            var call = () => service.ExecuteAsync(new ModelRequest { Name = name });
            var fault = (await call.Should().ThrowExactlyAsync<XrmdFaultException>(name)).Which;
            fault.HttpStatus.Should().Be(400, name);
            fault.Message.Should().Be($"Required parameter 'Targets' of request '{name}' is missing.");
        }
    }

    // ==== Elastic_singles_answer_as_the_bulk_answer_reads_them =====================================================================

    /// <summary>
    /// The model bulk answer (<see cref="BulkTargets.Response(string, IReadOnlyList{ModelResponse})"/>) reads a single Create's
    /// <c>id</c> as a <see cref="Guid"/> and keeps a single named <c>Upsert</c>: the door's elastic singles, run as the door runs them
    /// (the private <c>RunDoorAsync</c> on a request chain of their own), answer so, and the door's UpsertMultiple answer holds one
    /// <c>Upsert</c> response per target.
    /// </summary>
    [Fact]
    public async Task Elastic_singles_answer_as_the_bulk_answer_reads_them()
    {
        await using var kit = await StartAsync(fx);
        var (a, b) = (Fixed(590), Fixed(591));
        kit.Name(a, "row a");
        kit.Name(b, "row b");
        await WebApiBulkProbeTests.ForgetRowsAsync(kit, [a, b]);
        try
        {
            var service = TestServices.NewOrganizationService(kit.Services, fx.AdminObjectId);
            var runDoor = typeof(OrganizationService).GetMethod("RunDoorAsync", BindingFlags.NonPublic | BindingFlags.Instance, null,
                [typeof(ModelRequest), typeof(ModelRequestChain), typeof(CancellationToken)], null);
            runDoor.Should().NotBeNull("the door runs a single on a request chain");
            var chain = new ModelRequestChain();
            async Task<ModelResponse> SingleAsync(string message, Guid id)
            {
                var bulk = Bulk(message, Sensor, Row(Sensor, id, ("new_name", "f6b2b door single"), (Pid, P))).ToModel();
                var single = Xrmd.Core.Elastic.ElasticRecords.CarryParameters(bulk, BulkTargets.Read(bulk).Single(0));
                return await (Task<ModelResponse>)runDoor!.Invoke(service, [single, chain, CancellationToken.None])!;
            }
            var created = await SingleAsync("CreateMultiple", a);
            created.Results["id"].Should().BeOfType<Guid>().Which.Should().Be(a);
            var upserted = await SingleAsync("UpsertMultiple", b);
            upserted.Name.Should().Be("Upsert");

            var answer = await service.ExecuteAsync(Bulk("UpsertMultiple", Sensor, Row(Sensor, a, ("new_name", "f6b2b door a upserted"), (Pid, P)),
                Row(Sensor, b, ("new_name", "f6b2b door b upserted"), (Pid, P))).ToModel());
            answer.Results["Results"].Should().BeOfType<ModelResponse[]>().Which.Select(r => r.Name).Should().Equal("Upsert", "Upsert");
        }
        finally
        {
            await WebApiBulkProbeTests.ForgetRowsAsync(kit, [a, b]);
        }
    }
}
