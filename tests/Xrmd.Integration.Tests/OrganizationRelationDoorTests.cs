using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Admin.Migration;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using Xrmd.WebApi;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using ChangedRecord = Xrmd.Model.Records.ChangedRecord;
using ColumnSelection = Xrmd.Model.Records.ColumnSelection;
using ModelReference = Xrmd.Model.Records.RecordReference;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;
using QueryPaging = Xrmd.Model.Query.QueryPaging;
using RecordChanges = Xrmd.Model.Records.RecordChanges;
using RecordReferenceCollection = Xrmd.Model.Records.RecordReferenceCollection;
using RelationshipName = Xrmd.Model.Records.RelationshipName;
using RemovedRecord = Xrmd.Model.Records.RemovedRecord;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6b2a, Task 2: the organization service's model door (<see cref="OrganizationService.ExecuteAsync(ModelRequest, CancellationToken)"/>)
/// takes Associate, Disassociate and RetrieveEntityChanges and answers as <c>ExecuteAsync(OrganizationRequest)</c> answers the SDK
/// request the Web API's <c>$ref</c> routes and delta queries send today. Each case runs twice on fresh rows and links, once through
/// the SDK member (rows <c>a</c> and <c>b</c> with ids <c>5xx</c>) and once through the door with the model twin of the same request
/// (ids <c>5xx + 50</c>); both runs must write the same text: the answer (the SDK answer read into the model; a change page with no
/// model twin by the members the Web API reads of it) or the fault, the request after the call (the SDK caller's request read into the
/// model, the door's model request), the <c>ContextDumpPlugin</c> dumps, the webhook bodies, the queued jobs and the stored links or
/// rows. Ids, change tracking tokens and paging cookies are written by role, so the two runs compare equal when they behave alike.
/// </summary>
[Collection("xrmd")]
public sealed class OrganizationRelationDoorTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Track = "new_f6b2track", TrackId = "new_f6b2trackid";
    private const string Sensor = "new_ed1sensor", SensorId = "new_ed1sensorid", AccountToSensor = "new_account_new_ed1sensor";
    private const string DumpType = "Xrmd.TestPlugins.ContextDumpPlugin", ProbeType = "Xrmd.TestPlugins.BridgeProbePlugin";
    private const string Changes = "RetrieveEntityChanges";
    private const string NoSuchRelationship = "new_f6b2nosuch";

    /// <summary>The fixed id <c>d0d0d0d0-0000-4000-8000-00000f6b2{n:D3}</c> (this class: 500 to 599).</summary>
    private static Guid Fixed(int n) => WebApiRelationProbeTests.Fixed(n);

    /// <summary>The Entra object id of a user made with the row id <paramref name="user"/>: the same digits under another prefix.</summary>
    private static Guid ObjectIdOf(Guid user) => new("d0d0d0d1" + user.ToString("D")[8..]);

    // The shared rows and principals, made once for the test (ids 542 to 548); the runs use 500 to 541 and 550 to 591.
    private static Guid Tag2 => Fixed(542);
    private static Guid Pipe2 => Fixed(543);
    private static Guid Member => Fixed(544);
    private static Guid MemberRole => Fixed(545);
    private static Guid Bare => Fixed(546);
    private static Guid BareRole => Fixed(547);
    private static Guid Endpoint => Fixed(548);

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    // ==== the cases ==================================================================================================================

    /// <summary>
    /// The state of one run: its rows <see cref="A"/> and <see cref="B"/>, the token and cookie its arrangement took, and the steps it
    /// registered (removed by id after the run).
    /// </summary>
    private sealed class Run(Guid a, Guid b)
    {
        public Guid A { get; } = a;

        public Guid B { get; } = b;

        public string? Token { get; set; }

        public string? Cookie { get; set; }

        public List<Guid> Steps { get; } = [];
    }

    /// <summary>Who calls: the administrator, a member with the privileges, a member without them, or the administrator in a change set.</summary>
    private enum Who
    {
        Admin,
        Member,
        Bare,
        ChangeSet,
    }

    /// <summary>
    /// A case: the SDK request, its model twin (null: the SDK request read into the model), whether the SDK run faults (a guard that
    /// keeps the table meaningful), the arrangement, the caller and what is read back after the run.
    /// </summary>
    private sealed record RelationCase(string Name, Func<Run, OrganizationRequest> Sdk, Func<Run, ModelRequest>? Door, bool Faults,
        Func<Run, Task>? Arrange = null, Who Who = Who.Admin, Func<Run, Task<string>>? Stored = null);

    private static AssociateRequest SdkAssociate(EntityReference target, string relationship, params EntityReference[] related) => new()
    {
        Target = target, Relationship = new Relationship(relationship), RelatedEntities = new EntityReferenceCollection(related),
    };

    private static DisassociateRequest SdkDisassociate(EntityReference target, string relationship, params EntityReference[] related) => new()
    {
        Target = target, Relationship = new Relationship(relationship), RelatedEntities = new EntityReferenceCollection(related),
    };

    /// <summary>The model twin of a <c>$ref</c> request, as the route builds it (Decision 4): <c>Target</c>, <c>Relationship</c>, <c>RelatedEntities</c>.</summary>
    private static ModelRequest DoorRelation(string message, ModelReference target, string relationship, params ModelReference[] related)
    {
        var references = new RecordReferenceCollection();
        references.AddRange(related);
        return new ModelRequest
        {
            Name = message,
            Parameters = { ["Target"] = target, ["Relationship"] = new RelationshipName(relationship, null), ["RelatedEntities"] = references },
        };
    }

    private static ModelReference Ref(string table, Guid id) => new() { LogicalName = table, Id = id };

    /// <summary>The SDK RetrieveEntityChanges request as the delta query builds it today.</summary>
    private static RetrieveEntityChangesRequest SdkChanges(string table, ColumnSet columns, string? token, int count, int page, string? cookie) => new()
    {
        EntityName = table,
        Columns = columns,
        DataVersion = token,
        PageInfo = new PagingInfo { Count = count, PageNumber = page, PagingCookie = cookie },
    };

    /// <summary>
    /// The model twin of a RetrieveEntityChanges request (Decision 5), its parameters in the order a step sees them today:
    /// <c>EntityName</c>, <c>DataVersion</c>, <c>PageInfo</c>, <c>Columns</c>, each present whatever its value.
    /// </summary>
    private static ModelRequest DoorChanges(string table, ColumnSelection columns, string? token, int count, int page, string? cookie) => new()
    {
        Name = Changes,
        Parameters =
        {
            ["EntityName"] = table,
            ["DataVersion"] = token,
            ["PageInfo"] = new QueryPaging { Count = count, PageNumber = page, PagingCookie = cookie },
            ["Columns"] = columns,
        },
    };

    /// <summary>A case on Associate or Disassociate: the SDK request and its model twin built from the same parts.</summary>
    private static RelationCase Relation(string name, bool associate, string targetTable, string relationship, string relatedTable, bool faults,
        Func<Run, Task>? arrange = null, Who who = Who.Admin, Func<Run, Task<string>>? stored = null) =>
        new(name,
            r => associate
                ? SdkAssociate(new EntityReference(targetTable, r.A), relationship, new EntityReference(relatedTable, r.B))
                : SdkDisassociate(new EntityReference(targetTable, r.A), relationship, new EntityReference(relatedTable, r.B)),
            r => DoorRelation(associate ? "Associate" : "Disassociate", Ref(targetTable, r.A), relationship, Ref(relatedTable, r.B)),
            faults, arrange, who, stored);

    /// <summary>A case on RetrieveEntityChanges of <c>new_f6b2track</c> from the run's token and cookie.</summary>
    private static RelationCase ChangesCase(string name, string[]? columns, int count, int page, bool faults, Func<Run, Task>? arrange = null,
        Who who = Who.Admin, string table = Track) =>
        new(name,
            r => SdkChanges(table, columns is null ? new ColumnSet(true) : new ColumnSet(columns), r.Token, count, page, r.Cookie),
            r => DoorChanges(table, columns is null ? new ColumnSelection { AllColumns = true } : new ColumnSelection { Columns = [.. columns] }, r.Token,
                count, page, r.Cookie),
            faults, arrange, who);

    /// <summary>A case whose door runs the SDK request read into the model (for a parameter missing or of another type).</summary>
    private static RelationCase AsRead(string name, Func<Run, OrganizationRequest> request, bool faults, Func<Run, Task>? arrange = null,
        Who who = Who.Admin, Func<Run, Task<string>>? stored = null) => new(name, request, null, faults, arrange, who, stored);

    // ==== the arrangement ==========================================================================================================

    private static async Task<CoreScenarioKit> StartAsync(XrmdFixture fx)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await WebApiRelationProbeTests.EnsureTrackTableAsync(kit);
        await TestEntities.EnsureProjectTagAsync(kit.Store, kit.ConnectionString);
        await TestEntities.EnsurePipeParentAsync(kit.Store);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await kit.EnsurePipeAsync();
        return kit;
    }

    /// <summary>
    /// Removes what a run on <paramref name="a"/> and <paramref name="b"/> made: its links (by pair), the shared pipe's lookup when it
    /// names <paramref name="a"/>, its users, roles and teams, and its rows (each by id).
    /// </summary>
    private static Task ForgetRunAsync(CoreScenarioKit kit, Guid a, Guid b) => StepsAsync(
        () => WebApiRelationProbeTests.ForgetTagLinkAsync(kit, a, b),
        () => WebApiRelationProbeTests.ForgetTagLinkAsync(kit, a, Tag2),
        () => TestSql.ExecAsync(kit.ConnectionString, $"UPDATE data.{TestEntities.Pipe} SET pb_parentid = NULL WHERE {TestEntities.Pipe}id = @id AND pb_parentid = @a",
            ("@id", Pipe2), ("@a", a)),
        () => WebApiRelationProbeTests.ForgetPrincipalsAsync(kit, [a, b], [a, b], [a, b]),
        () => WebApiRelationProbeTests.ForgetRowsAsync(kit, [a, b]));

    /// <summary>Gives <paramref name="user"/> the role <paramref name="role"/> by SQL (no step runs), then invalidates the security cache.</summary>
    private static async Task AssignRoleAsync(CoreScenarioKit kit, Guid user, Guid role)
    {
        await TestSql.ExecAsync(kit.ConnectionString,
            "INSERT INTO data.systemuserroles (systemuserrolesid, systemuserid, roleid, createdon, modifiedon, statecode, statuscode) VALUES (NEWID(), @u, @r, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)",
            ("@u", user), ("@r", role));
        kit.Cache.Invalidate();
    }

    private static Task<Guid> ProjectAsync(CoreScenarioKit kit, Guid id) =>
        kit.Admin.CreateAsync(new Entity(TestEntities.Project, id) { ["pb_name"] = "f6b2 door project" });

    private static Task<Guid> TagAsync(CoreScenarioKit kit, Guid id) => kit.Admin.CreateAsync(new Entity(TestEntities.Tag, id) { ["new_name"] = "f6b2 door tag" });

    private static async Task<string> PairsAsync(CoreScenarioKit kit, string table, string first, Guid left, string second, Guid right) =>
        $"stored {table} rows of {left:D} and {right:D}: " + I(await TestSql.CountAsync(kit.ConnectionString,
            $"SELECT COUNT(*) FROM data.{table} WHERE {first} = @a AND {second} = @b", ("@a", left), ("@b", right))) + "\n";

    /// <summary>The lookup <c>pb_parentid</c> of the stored <c>pb_pipe</c> rows, by SQL (no step runs on the read).</summary>
    private static async Task<string> ParentsAsync(CoreScenarioKit kit, params Guid[] pipes)
    {
        var text = new StringBuilder();
        foreach (var pipe in pipes)
        {
            var rows = await TestSql.RowsAsync(kit.ConnectionString, $"SELECT pb_parentid FROM data.{TestEntities.Pipe} WHERE {TestEntities.Pipe}id = @id", ("@id", pipe));
            text.Append("stored pb_parentid of ").Append(pipe.ToString("D")).Append(": ")
                .Append(rows.Count == 0 ? "no row" : rows[0][0] is Guid parent ? parent.ToString("D") : "null").Append('\n');
        }
        return text.ToString();
    }

    private static async Task<string> SensorLookupAsync(CoreScenarioKit kit, Guid sensor)
    {
        var rows = await TestSql.RowsAsync(kit.ConnectionString, $"SELECT new_accountid FROM data.{Sensor} WHERE {SensorId} = @id", ("@id", sensor));
        return "stored new_accountid of " + sensor.ToString("D") + ": " + (rows.Count == 0 ? "no row" : rows[0][0] is Guid account ? account.ToString("D") : "null") + "\n";
    }

    /// <summary>A token of <c>new_f6b2track</c> now: the <c>DataToken</c> of a first sync through the administrator's SDK member.</summary>
    private static async Task<string> TokenAsync(CoreScenarioKit kit)
    {
        var response = (RetrieveEntityChangesResponse)await kit.Admin.ExecuteAsync(SdkChanges(Track, new ColumnSet("new_name"), null, 5000, 1, null));
        return response.EntityChanges.DataToken;
    }

    /// <summary>
    /// The delta arrangement: rows <c>a</c> and <c>b</c> made, a token taken, then <c>a</c> updated and <c>b</c> deleted; the run's
    /// token is set.
    /// </summary>
    private static async Task DeltaAsync(CoreScenarioKit kit, Run r)
    {
        await kit.Admin.CreateAsync(new Entity(Track, r.A) { ["new_name"] = "f6b2 door a", ["new_text"] = "t0", ["new_secret"] = "s0" });
        await kit.Admin.CreateAsync(new Entity(Track, r.B) { ["new_name"] = "f6b2 door b", ["new_text"] = "t0" });
        r.Token = await TokenAsync(kit);
        await kit.Admin.UpdateAsync(new Entity(Track, r.A) { ["new_text"] = "t1" });
        await kit.Admin.DeleteAsync(Track, r.B);
    }

    // ==== a run ======================================================================================================================

    private static readonly Regex IsoDate = new(@"\b(\d{4})-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?Z");
    private static readonly Regex DumpVersion = new(@"(versionnumber: Int64:)\d+");
    private static readonly Regex DumpRowVersion = new(@"(RowVersion: String:"")\d+");
    private static readonly Regex PayloadVersion = new(@"(""key"": ""versionnumber"",\s*""value"": )\d+");

    /// <summary>
    /// The run's text with change tracking tokens and paging cookies by role (the run's own token <c>{start token}</c>), later ISO
    /// dates <c>{date}</c>, version numbers and row versions by role, and ids by the kit.
    /// </summary>
    private static string Normalize(CoreScenarioKit kit, string text, string? start)
    {
        text = WebApiRelationProbeTests.TokenText(text, start);
        text = IsoDate.Replace(text, m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) < CoreDump.FixedDateYear ? m.Value : "{date}");
        text = DumpVersion.Replace(text, "$1{version}");
        text = DumpRowVersion.Replace(text, "$1{rowversion}");
        text = PayloadVersion.Replace(text, "$1\"{version}\"");
        return kit.Normalize(text, keepFixedDates: true);
    }

    /// <summary>
    /// A page as the Web API reads it: a model page as it is; an SDK page (one with no model twin) copied into a model page item by item
    /// with the members the delta writes or may write; an SDK page with no item collection by those members alone.
    /// </summary>
    private static object? PageView(object? value) => value switch
    {
        BusinessEntityChanges { Changes: null } page => new NoItemsPage(page.DataToken, page.MoreRecords, page.PagingCookie, page.GlobalMetadataVersion),
        BusinessEntityChanges page => Copy(page),
        _ => value,
    };

    private static RecordChanges Copy(BusinessEntityChanges page)
    {
        var copy = new RecordChanges
        {
            DataToken = page.DataToken, MoreRecords = page.MoreRecords, PagingCookie = page.PagingCookie, GlobalMetadataVersion = page.GlobalMetadataVersion,
        };
        foreach (var item in page.Changes)
            copy.Changes.Add(item switch
            {
                NewOrUpdatedItem updated => new ChangedRecord { NewOrUpdatedEntity = updated.NewOrUpdatedEntity?.ToModel() },
                RemovedOrDeletedItem removed => new RemovedRecord { RemovedItem = removed.RemovedItem?.ToModel() },
                _ => throw new InvalidOperationException("An item of another kind: " + item.GetType().Name),
            });
        return copy;
    }

    /// <summary>The members of a page whose item collection is null.</summary>
    private sealed record NoItemsPage(string? DataToken, bool MoreRecords, string? PagingCookie, string? GlobalMetadataVersion);

    /// <summary>The answer: each result's type, then the response with each page as the Web API reads it.</summary>
    private static string AnswerText(ModelResponse response)
    {
        var text = new StringBuilder("answer types:");
        foreach (var (key, value) in response.Results.OrderBy(p => p.Key, StringComparer.Ordinal))
            text.Append(' ').Append(key).Append('=').Append(value?.GetType().Name ?? "null");
        text.Append('\n');
        var view = new ModelResponse { Name = response.Name };
        foreach (var (key, value) in response.Results) view.Results[key] = PageView(value);
        // The dump writes a DataToken by role only; the text of each token is written here (by role after the run's normalisation).
        foreach (var (key, value) in view.Results.OrderBy(p => p.Key, StringComparer.Ordinal))
            if (value is RecordChanges or NoItemsPage)
                text.Append(key).Append(" DataToken text: ")
                    .Append((value as RecordChanges)?.DataToken ?? (value as NoItemsPage)?.DataToken ?? "null").Append('\n');
        return text.Append(CoreDump.ValueText("answer", view, fixedDates: true)).ToString();
    }

    private OrganizationService ServiceOf(CoreScenarioKit kit, Who who) => who switch
    {
        Who.Member => TestServices.NewOrganizationService(kit.Services, ObjectIdOf(Member)),
        Who.Bare => TestServices.NewOrganizationService(kit.Services, ObjectIdOf(Bare)),
        _ => TestServices.NewOrganizationService(kit.Services, fx.AdminObjectId),
    };

    /// <summary>
    /// One run of a case on rows <paramref name="a"/> and <paramref name="b"/>: the answer or the fault, the request after the call, the
    /// dumps, the webhook bodies, the queued jobs and what the case reads back, normalised. What the run made is removed before and after.
    /// </summary>
    private async Task<string> RunAsync(CoreScenarioKit kit, RelationCase c, Guid a, Guid b, bool door, WebhookDeliveryTests.Receiver? receiver)
    {
        await ForgetRunAsync(kit, a, b);
        var arranged = await DumpIdsAsync(kit);
        var jobsArranged = await JobIdsAsync(kit);
        var run = new Run(a, b);
        try
        {
            if (c.Arrange is not null) await c.Arrange(run);
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            var dumpsBefore = await DumpIdsAsync(kit);
            var jobsBefore = await JobIdsAsync(kit);
            while (receiver is not null && receiver.Requests.TryDequeue(out _)) { }
            var sdkRequest = c.Sdk(run);
            var modelRequest = door ? c.Door?.Invoke(run) ?? sdkRequest.ToModel() : null;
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
                    text.Append("fault: ").Append(FaultText(Unwrap(ex))).Append('\n');
                }
                // Outside the catch: an error of the harness itself fails the test rather than reading as a fault.
                if (answer is not null) text.Append(AnswerText(answer));
            }
            finally
            {
                if (changeSet is not null) await changeSet.DisposeAsync();
            }
            text.Append(CoreDump.ValueText("request after the call", door ? modelRequest : sdkRequest.ToModel(), fixedDates: true));
            text.Append(await DumpsAsync(kit, dumpsBefore));
            if (receiver is not null)
            {
                var bodies = receiver.Requests.ToList();
                text.Append("webhook bodies: ").Append(I(bodies.Count)).Append('\n');
                foreach (var received in bodies) text.Append(Payload(received.Text, sortKeyValues: false)).Append('\n');
                receiver.Errors.Should().BeEmpty();
            }
            text.Append(await JobsAsync(kit, jobsBefore));
            if (c.Stored is not null) text.Append(await c.Stored(run));
            return Normalize(kit, text.ToString(), run.Token);
        }
        finally
        {
            await StepsAsync(
                () => ForgetDumpsAsync(kit, arranged),
                () => ForgetJobsAsync(kit, jobsArranged),
                () => ForgetRegistrationsAsync(kit, run.Steps, []),
                () => ForgetRunAsync(kit, a, b));
        }
    }

    /// <summary>
    /// Runs every case of a section through the SDK member on rows <c>5xx</c> and <c>5xx + 21</c>, then through the door on the same ids
    /// plus 50, appending each difference.
    /// </summary>
    private async Task CompareAsync(CoreScenarioKit kit, string section, IReadOnlyList<RelationCase> cases, StringBuilder differences, Counter counter,
        WebhookDeliveryTests.Receiver? receiver = null)
    {
        foreach (var c in cases)
        {
            var n = 500 + counter.Next() % 21;
            var sdk = await RunAsync(kit, c, Fixed(n), Fixed(n + 21), door: false, receiver);
            var door = await RunAsync(kit, c, Fixed(n + 50), Fixed(n + 71), door: true, receiver);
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

    // ==== Door_answers_like_the_sdk_edge_for_relations_and_changes ================================================================

    /// <summary>
    /// Review Focus 1 to 3 and 5. Section <c>contexts</c>: <c>ContextDumpPlugin</c> at 10, 20 and 40, a webhook step at 40 and an
    /// asynchronous step at 40 on Associate, Disassociate and RetrieveEntityChanges (and <c>ContextDumpPlugin</c> on Update of
    /// <c>pb_pipe</c>); Associate and Disassociate on <c>new_project_new_tag</c>, <c>pb_pipe_pb_parentid_pb_pipeparent</c>,
    /// <c>systemuserroles_association</c> and <c>teammembership_association</c>; a first sync, a delta with an update and a deletion, the
    /// second page of a delta of page size 1 and the read of <c>/$count</c>. Section <c>faults</c> (the steps of <c>contexts</c> still
    /// registered): a parameter missing or of another type, an unknown relationship, a related record of another table or missing, an
    /// untracked table, no <c>Columns</c>, an invalid token or cookie, a page size of 0 and 5001, an expired token, each as a member with
    /// the privileges and as one without; the messages in a change set. Section <c>steps</c>: <c>BridgeProbePlugin</c> at 20 on
    /// Associate (<c>related|add</c>, <c>relationship|replace</c>) and at 40 on RetrieveEntityChanges (each <c>changes|…</c> mode, with
    /// and without <c>$select</c> and as <c>/$count</c> reads). Then the migration lock on a database of its own.
    /// </summary>
    [Fact]
    public async Task Door_answers_like_the_sdk_edge_for_relations_and_changes()
    {
        await using var kit = await StartAsync(fx);
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var shared = new[] { Tag2, Pipe2 };
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        Task CleanAsync() => StepsAsync(
            () => ForgetRegistrationsAsync(kit, steps, types),
            () => ForgetEndpointAsync(kit, Endpoint),
            () => StepsAsync([.. Enumerable.Range(500, 21).Select<int, Func<Task>>(n => () => ForgetRunAsync(kit, Fixed(n), Fixed(n + 21)))]),
            () => StepsAsync([.. Enumerable.Range(550, 21).Select<int, Func<Task>>(n => () => ForgetRunAsync(kit, Fixed(n), Fixed(n + 21)))]),
            () => WebApiRelationProbeTests.ForgetPrincipalsAsync(kit, [Member, Bare], [MemberRole, BareRole], []),
            () => WebApiRelationProbeTests.ForgetRowsAsync(kit, shared));
        await CleanAsync();
        var differences = new StringBuilder();
        var counter = new Counter();
        try
        {
            for (var n = 500; n < 521; n++)
            {
                kit.Name(Fixed(n), "a");
                kit.Name(Fixed(n + 50), "a");
                kit.Name(ObjectIdOf(Fixed(n)), "a object id");
                kit.Name(ObjectIdOf(Fixed(n + 50)), "a object id");
                kit.Name(Fixed(n + 21), "b");
                kit.Name(Fixed(n + 71), "b");
                kit.Name(ObjectIdOf(Fixed(n + 21)), "b object id");
                kit.Name(ObjectIdOf(Fixed(n + 71)), "b object id");
            }
            kit.Name(Tag2, "tag 2");
            kit.Name(Pipe2, "pipe 2");
            kit.Name(Member, "member");
            kit.Name(ObjectIdOf(Member), "member object id");
            kit.Name(MemberRole, "member role");
            kit.Name(Bare, "member without the privileges");
            kit.Name(ObjectIdOf(Bare), "member without the privileges object id");
            kit.Name(BareRole, "member without the privileges role");
            kit.Name(Endpoint, "endpoint");
            await TagAsync(kit, Tag2);
            await kit.Admin.CreateAsync(new Entity(TestEntities.Pipe, Pipe2) { ["pb_name"] = "f6b2 door pipe 2" });
            await WebApiRelationProbeTests.UserAsync(kit, Member, ObjectIdOf(Member), "f6b2 door member");
            await WebApiRelationProbeTests.RoleAsync(kit, MemberRole, "f6b2 door member role",
                ("prvReadpb_Project", DepthMask.Global), ("prvWritepb_Project", DepthMask.Global), ("prvAppendpb_Project", DepthMask.Global),
                ("prvAppendTopb_Project", DepthMask.Global), ("prvReadnew_tag", DepthMask.Global), ("prvWritenew_tag", DepthMask.Global),
                ("prvAppendnew_tag", DepthMask.Global), ("prvAppendTonew_tag", DepthMask.Global), ("prvRead" + Track, DepthMask.Global),
                ("prvCreatepb_Pipe2Log", DepthMask.Global), ("prvReadpb_Pipe2Log", DepthMask.Global));
            await WebApiRelationProbeTests.UserAsync(kit, Bare, ObjectIdOf(Bare), "f6b2 door member without the privileges");
            await WebApiRelationProbeTests.RoleAsync(kit, BareRole, "f6b2 door member without the privileges role", ("prvReadAccount", DepthMask.Basic),
                ("prvCreatepb_Pipe2Log", DepthMask.Global), ("prvReadpb_Pipe2Log", DepthMask.Global));
            foreach (var (user, role) in new[] { (Member, MemberRole), (Bare, BareRole) })
                await AssignRoleAsync(kit, user, role);
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var registry = kit.Services.GetRequiredService<StepRegistry>();

            // ---- the arrangements ------------------------------------------------------------------------------------------------
            async Task ProjectTag(Run r)
            {
                await ProjectAsync(kit, r.A);
                await TagAsync(kit, r.B);
            }
            async Task ProjectTagLinked(Run r)
            {
                await ProjectTag(r);
                await kit.Admin.ExecuteAsync(SdkAssociate(new EntityReference(TestEntities.Project, r.A), TestEntities.ProjectTag,
                    new EntityReference(TestEntities.Tag, r.B)));
            }
            async Task ParentPipe(Run r)
            {
                await kit.Admin.CreateAsync(new Entity(TestEntities.PipeParent, r.A) { ["pb_name"] = "f6b2 door parent" });
                await kit.Admin.CreateAsync(new Entity(TestEntities.Pipe, r.B) { ["pb_name"] = "f6b2 door pipe" });
            }
            async Task ParentPipeLinked(Run r)
            {
                await ParentPipe(r);
                await kit.ExecAsync($"UPDATE data.{TestEntities.Pipe} SET pb_parentid = '{r.A:D}' WHERE {TestEntities.Pipe}id = '{r.B:D}'");
            }
            async Task UserRole(Run r)
            {
                await WebApiRelationProbeTests.UserAsync(kit, r.A, ObjectIdOf(r.A), "f6b2 door user a");
                await WebApiRelationProbeTests.RoleAsync(kit, r.B, "f6b2 door role b");
            }
            async Task UserRoleLinked(Run r)
            {
                await UserRole(r);
                await AssignRoleAsync(kit, r.A, r.B);
            }
            async Task TeamUser(Run r)
            {
                await WebApiRelationProbeTests.TeamAsync(kit, r.A, "f6b2 door team a");
                await WebApiRelationProbeTests.UserAsync(kit, r.B, ObjectIdOf(r.B), "f6b2 door user b");
            }
            async Task TeamUserLinked(Run r)
            {
                await TeamUser(r);
                await TestSql.ExecAsync(kit.ConnectionString,
                    "INSERT INTO data.teammembership (teammembershipid, teamid, systemuserid, createdon, modifiedon, statecode, statuscode) VALUES (NEWID(), @t, @u, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)", ("@t", r.A), ("@u", r.B));
                kit.Cache.Invalidate();
            }
            Task<string> TagLinks(Run r) => WebApiRelationProbeTests.TagLinksAsync(kit, r.A, r.B);
            async Task<string> BothTagLinks(Run r) => await TagLinks(r) + await WebApiRelationProbeTests.TagLinksAsync(kit, r.A, Tag2);
            Task<string> Parent(Run r) => ParentsAsync(kit, r.B);
            Task<string> BothParents(Run r) => ParentsAsync(kit, r.B, Pipe2);
            Task<string> UserRoles(Run r) => PairsAsync(kit, "systemuserroles", "systemuserid", r.A, "roleid", r.B);
            Task<string> Members(Run r) => PairsAsync(kit, "teammembership", "teamid", r.A, "systemuserid", r.B);
            Task Delta(Run r) => DeltaAsync(kit, r);
            async Task FirstSync(Run r)
            {
                await kit.Admin.CreateAsync(new Entity(Track, r.A) { ["new_name"] = "f6b2 door sync a", ["new_text"] = "t0" });
                await kit.Admin.CreateAsync(new Entity(Track, r.B) { ["new_name"] = "f6b2 door sync b", ["new_text"] = "t0" });
            }
            async Task SecondPage(Run r)
            {
                await DeltaAsync(kit, r);
                var first = (RetrieveEntityChangesResponse)await kit.Admin.ExecuteAsync(SdkChanges(Track, new ColumnSet("new_name", "new_text"), r.Token, 1, 1, null));
                first.EntityChanges.MoreRecords.Should().BeTrue("the delta of an update and a deletion has two pages of one");
                r.Cookie = first.EntityChanges.PagingCookie;
            }
            async Task ProjectOnly(Run r) => await ProjectAsync(kit, r.A);
            Task Expired(Run r)
            {
                r.Token = WebApiRelationProbeTests.ExpiredToken;
                return Task.CompletedTask;
            }
            Task Garbage(Run r)
            {
                r.Token = "garbage";
                return Task.CompletedTask;
            }
            async Task GarbageCookie(Run r)
            {
                await Delta(r);
                r.Cookie = "garbage";
            }
            var selected = new[] { "new_name", "new_text" };
            var primary = new[] { TrackId };

            // ---- contexts --------------------------------------------------------------------------------------------------------
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, DumpType);
            types.Add(dumpType);
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, Endpoint)
            {
                ["name"] = "f6b2 door hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6b2-d00r",
            });
            var contextSteps = new List<Guid>();
            foreach (var message in new[] { "Associate", "Disassociate", Changes })
            {
                foreach (var stage in new[] { 10, 20, 40 })
                    contextSteps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, stage, config: TestEntities.PipeLog2));
                contextSteps.Add(await WebApiRelationProbeTests.WebhookStepAsync(kit, Endpoint, message));
                contextSteps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, 40, mode: 1, rank: 3, config: TestEntities.PipeLog2));
            }
            foreach (var stage in new[] { 10, 20, 40 })
                contextSteps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, "Update", TestEntities.Pipe, stage, config: TestEntities.PipeLog2));
            steps.AddRange(contextSteps);
            registry.Invalidate();
            await CompareAsync(kit, "contexts", [
                Relation("Associate on new_project_new_tag", true, TestEntities.Project, TestEntities.ProjectTag, TestEntities.Tag, false, ProjectTag, stored: TagLinks),
                Relation("Disassociate on new_project_new_tag", false, TestEntities.Project, TestEntities.ProjectTag, TestEntities.Tag, false, ProjectTagLinked,
                    stored: TagLinks),
                Relation("Associate on the 1:N", true, TestEntities.PipeParent, TestEntities.PipeParentRelationship, TestEntities.Pipe, false, ParentPipe,
                    stored: Parent),
                Relation("Disassociate on the 1:N", false, TestEntities.PipeParent, TestEntities.PipeParentRelationship, TestEntities.Pipe, false,
                    ParentPipeLinked, stored: Parent),
                Relation("Associate on systemuserroles_association", true, "systemuser", SecurityAdministration.SystemUserRoles, "role", false, UserRole,
                    stored: UserRoles),
                Relation("Disassociate on systemuserroles_association", false, "systemuser", SecurityAdministration.SystemUserRoles, "role", false,
                    UserRoleLinked, stored: UserRoles),
                Relation("Associate on teammembership_association", true, "team", SecurityAdministration.TeamMembership, "systemuser", false, TeamUser,
                    stored: Members),
                Relation("Disassociate on teammembership_association", false, "team", SecurityAdministration.TeamMembership, "systemuser", false,
                    TeamUserLinked, stored: Members),
                ChangesCase("a first sync", selected, 5000, 1, false, FirstSync),
                ChangesCase("a delta: an update and a deletion", selected, 5000, 1, false, Delta),
                ChangesCase("a delta of page size 1, the second page", selected, 1, 2, false, SecondPage),
                ChangesCase("the read of /$count", primary, ChangeTracker.MaxPageSize, 1, false, Delta),
            ], differences, counter, receiver);

            // ---- faults (the steps of contexts stay registered) ------------------------------------------------------------------
            var faults = new List<RelationCase>();
            foreach (var who in new[] { Who.Member, Who.Bare })
            {
                var prefix = who == Who.Member ? "a member with the privileges: " : "a member without the privileges: ";
                EntityReference Project(Run r) => new(TestEntities.Project, r.A);
                EntityReference Tag(Run r) => new(TestEntities.Tag, r.B);
                faults.AddRange([
                    AsRead(prefix + "Associate without Target", r => new AssociateRequest
                    {
                        Relationship = new Relationship(TestEntities.ProjectTag), RelatedEntities = [Tag(r)],
                    }, true, ProjectTag, who, TagLinks),
                    AsRead(prefix + "Associate without Relationship", r => new AssociateRequest { Target = Project(r), RelatedEntities = [Tag(r)] }, true,
                        ProjectTag, who, TagLinks),
                    AsRead(prefix + "Associate without RelatedEntities", r => new AssociateRequest
                    {
                        Target = Project(r), Relationship = new Relationship(TestEntities.ProjectTag),
                    }, true, ProjectTag, who, TagLinks),
                    AsRead(prefix + "Disassociate without RelatedEntities", r => new DisassociateRequest
                    {
                        Target = Project(r), Relationship = new Relationship(TestEntities.ProjectTag),
                    }, true, ProjectTagLinked, who, TagLinks),
                    AsRead(prefix + "Associate with a Target of another type", r => new AssociateRequest
                    {
                        ["Target"] = new Entity(TestEntities.Project, r.A), Relationship = new Relationship(TestEntities.ProjectTag), RelatedEntities = [Tag(r)],
                    }, true, ProjectTag, who, TagLinks),
                    AsRead(prefix + "Associate with a Relationship of another type", r => new AssociateRequest
                    {
                        Target = Project(r), ["Relationship"] = TestEntities.ProjectTag, RelatedEntities = [Tag(r)],
                    }, true, ProjectTag, who, TagLinks),
                    AsRead(prefix + "Associate with RelatedEntities of another type", r => new AssociateRequest
                    {
                        Target = Project(r), Relationship = new Relationship(TestEntities.ProjectTag), ["RelatedEntities"] = Tag(r),
                    }, true, ProjectTag, who, TagLinks),
                    Relation(prefix + "Associate on an unknown relationship", true, TestEntities.Project, NoSuchRelationship, TestEntities.Tag, true, ProjectTag,
                        who, TagLinks),
                    Relation(prefix + "Associate with a related record of another table", true, TestEntities.Project, TestEntities.ProjectTag,
                        TestEntities.Project, true, async r =>
                        {
                            await ProjectAsync(kit, r.A);
                            await ProjectAsync(kit, r.B);
                        }, who),
                    Relation(prefix + "Associate with a related record that does not exist", true, TestEntities.Project, TestEntities.ProjectTag,
                        TestEntities.Tag, true, ProjectOnly, who, TagLinks),
                    Relation(prefix + "Associate of a pair already linked", true, TestEntities.Project, TestEntities.ProjectTag, TestEntities.Tag,
                        true, ProjectTagLinked, who, TagLinks),
                    Relation(prefix + "Disassociate of a pair not linked", false, TestEntities.Project, TestEntities.ProjectTag, TestEntities.Tag,
                        who == Who.Bare, ProjectTag, who, TagLinks),
                    ChangesCase(prefix + "RetrieveEntityChanges of an untracked table", ["pb_name"], 5000, 1, true, ProjectOnly, who, TestEntities.Project),
                    AsRead(prefix + "RetrieveEntityChanges without Columns", _ => new RetrieveEntityChangesRequest
                    {
                        EntityName = Track, PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 },
                    }, true, null, who),
                    ChangesCase(prefix + "RetrieveEntityChanges of an invalid token", selected, 5000, 1, true, Garbage, who),
                    ChangesCase(prefix + "RetrieveEntityChanges of an invalid cookie", selected, 1, 2, true, GarbageCookie, who),
                    ChangesCase(prefix + "RetrieveEntityChanges of page size 0", selected, 0, 1, who == Who.Bare, null, who),
                    ChangesCase(prefix + "RetrieveEntityChanges of page size 5001", selected, 5001, 1, true, null, who),
                    ChangesCase(prefix + "RetrieveEntityChanges of an expired token", selected, 5000, 1, true, Expired, who),
                ]);
            }
            faults.AddRange([
                Relation("a change set: Associate on new_project_new_tag", true, TestEntities.Project, TestEntities.ProjectTag, TestEntities.Tag, false,
                    ProjectTag, Who.ChangeSet, TagLinks),
                Relation("a change set: Disassociate on new_project_new_tag", false, TestEntities.Project, TestEntities.ProjectTag, TestEntities.Tag, false,
                    ProjectTagLinked, Who.ChangeSet, TagLinks),
                Relation($"a change set: Associate on {AccountToSensor}", true, "account", AccountToSensor, Sensor, false, async r =>
                {
                    await kit.Admin.CreateAsync(new Entity("account", r.A) { ["name"] = "f6b2 door account" });
                    await kit.Admin.CreateAsync(new Entity(Sensor, r.B) { ["new_name"] = "f6b2 door sensor", ["partitionid"] = "f6b2-p" });
                }, Who.ChangeSet, r => SensorLookupAsync(kit, r.B)),
                ChangesCase("a change set: RetrieveEntityChanges", selected, 5000, 1, false, Delta, Who.ChangeSet),
            ]);
            await CompareAsync(kit, "faults", faults, differences, counter, receiver);
            await ForgetRegistrationsAsync(kit, contextSteps, []);

            // ---- steps -----------------------------------------------------------------------------------------------------------
            var probeType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, ProbeType);
            types.Add(probeType);
            var dumpAt40 = await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, "Associate", null, 40, rank: 2, config: TestEntities.PipeLog2);
            steps.Add(dumpAt40);
            Func<Run, Task> WithStep(Func<Run, Task>? arrange, string message, int stage, string config) => async r =>
            {
                if (arrange is not null) await arrange(r);
                r.Steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, probeType, message, null, stage, config: config));
            };
            var stepCases = new List<RelationCase>
            {
                Relation($"related|add on {TestEntities.ProjectTag}", true, TestEntities.Project, TestEntities.ProjectTag, TestEntities.Tag, false,
                    WithStep(ProjectTag, "Associate", 20, $"related|add={TestEntities.Tag}:{Tag2}"), stored: BothTagLinks),
                Relation($"related|add on {TestEntities.PipeParentRelationship}", true, TestEntities.PipeParent, TestEntities.PipeParentRelationship,
                    TestEntities.Pipe, false, WithStep(ParentPipe, "Associate", 20, $"related|add={TestEntities.Pipe}:{Pipe2}"), stored: BothParents),
                Relation($"relationship|replace with the same schema name on {TestEntities.ProjectTag}", true, TestEntities.Project, TestEntities.ProjectTag,
                    TestEntities.Tag, false, WithStep(ProjectTag, "Associate", 20, $"relationship|replace={TestEntities.ProjectTag}"), stored: TagLinks),
                Relation($"relationship|replace with an unknown schema name on {TestEntities.ProjectTag}", true, TestEntities.Project,
                    TestEntities.ProjectTag, TestEntities.Tag, true, WithStep(ProjectTag, "Associate", 20, $"relationship|replace={NoSuchRelationship}"),
                    stored: TagLinks),
            };
            foreach (var mode in new[] { "changes|set=new_name=f6b2 set at 40", "changes|dropfirst", "changes|token=f6b2-token", "changes|replace", "changes|nullitem" })
            {
                var arrange = WithStep(Delta, Changes, 40, mode);
                stepCases.Add(ChangesCase($"{mode}: the delta with $select", selected, 5000, 1, false, arrange));
                stepCases.Add(ChangesCase($"{mode}: the delta without $select", VisibleColumns(kit), 5000, 1, false, arrange));
                stepCases.Add(ChangesCase($"{mode}: the read of /$count", primary, ChangeTracker.MaxPageSize, 1, false, arrange));
            }
            await CompareAsync(kit, "steps", stepCases, differences, counter);
        }
        finally
        {
            options.WebhookAllowAnyPort = allowAnyPort;
            await CleanAsync();
        }

        await LockedAsync(differences);
        differences.ToString().Should().BeEmpty("the model door answers as the SDK edge for Associate, Disassociate and RetrieveEntityChanges");
    }

    /// <summary>The columns the delta reads without <c>$select</c>: the table's visible columns (null: every column).</summary>
    private static string[]? VisibleColumns(CoreScenarioKit kit)
    {
        var method = typeof(WebApiHiddenAttributes).GetMethod("VisibleColumns", BindingFlags.NonPublic | BindingFlags.Static)!;
        return method.Invoke(null, [kit.Store.GetTable(Track)!]) is IReadOnlyList<string> visible ? [.. visible] : null;
    }

    /// <summary>
    /// The migration lock as <c>MigrationLockTests</c> arranges it, on a database of its own: change tracking turned on for
    /// <c>account</c>, then a queued run loaded into the host's lock. Each case runs through the host's own organization service as the
    /// administrator, through the SDK member and through the door, and both must give the same answer or fault and the same request
    /// after the call.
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
            using (var scope = app.Services.CreateScope())
                await scope.ServiceProvider.GetRequiredService<OrganizationService>().ExecuteAsync(
                    new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = "account", ChangeTrackingEnabled = true } });
            var runs = new MigrationRunStore(app.Services.GetRequiredService<IDbConnectionFactory>());
            var run = new MigrationRunRow(Guid.NewGuid(), null, "/data/import/locked.xrmpkg", MigrationRunStates.Queued, 0, "{}", null, null,
                Guid.Empty, DateTime.UtcNow, null, null, null);
            await runs.CreateRunAsync(run, default);
            await app.Services.GetRequiredService<MigrationLock>().LoadAsync(runs, default);
            var (account, contact) = (Fixed(549), Fixed(599));
            var cases = new (string Name, OrganizationRequest Sdk, Func<ModelRequest> Door, bool Faults)[]
            {
                ("locked: Associate", SdkAssociate(new EntityReference("account", account), "contact_customer_accounts", new EntityReference("contact", contact)),
                    () => DoorRelation("Associate", Ref("account", account), "contact_customer_accounts", Ref("contact", contact)), true),
                ("locked: Disassociate", SdkDisassociate(new EntityReference("account", account), "contact_customer_accounts", new EntityReference("contact", contact)),
                    () => DoorRelation("Disassociate", Ref("account", account), "contact_customer_accounts", Ref("contact", contact)), true),
                ("locked: Associate without Target", new AssociateRequest { Relationship = new Relationship("contact_customer_accounts") },
                    () => new AssociateRequest { Relationship = new Relationship("contact_customer_accounts") }.ToModel(), true),
                ("locked: RetrieveEntityChanges", SdkChanges("account", new ColumnSet("name"), null, 5000, 1, null),
                    () => DoorChanges("account", new ColumnSelection { Columns = ["name"] }, null, 5000, 1, null), false),
                ("locked: RetrieveEntityChanges of page size 0", SdkChanges("account", new ColumnSet("name"), null, 0, 1, null),
                    () => DoorChanges("account", new ColumnSelection { Columns = ["name"] }, null, 0, 1, null), false),
            };
            foreach (var c in cases)
            {
                async Task<string> RunLockedAsync(bool door)
                {
                    using var scope = app.Services.CreateScope();
                    var service = scope.ServiceProvider.GetRequiredService<OrganizationService>();
                    var model = door ? c.Door() : null;
                    var text = new StringBuilder();
                    ModelResponse? answer = null;
                    try
                    {
                        answer = door ? await service.ExecuteAsync(model!) : (await service.ExecuteAsync(c.Sdk)).ToModel();
                    }
                    catch (Exception ex)
                    {
                        text.Append("fault: ").Append(FaultText(Unwrap(ex))).Append('\n');
                    }
                    if (answer is not null) text.Append(AnswerText(answer));
                    text.Append(CoreDump.ValueText("request after the call", door ? model : c.Sdk.ToModel(), fixedDates: true));
                    return WebApiRelationProbeTests.TokenText(text.ToString(), null)
                        .Replace(account.ToString("D"), "{account}", StringComparison.Ordinal)
                        .Replace(contact.ToString("D"), "{contact}", StringComparison.Ordinal)
                        .Replace(run.RunId.ToString(), "{run}", StringComparison.Ordinal);
                }
                var sdk = await RunLockedAsync(door: false);
                var doorText = await RunLockedAsync(door: true);
                output.WriteLine($"=== {c.Name} ===\n{sdk}");
                if (sdk.StartsWith("fault: ", StringComparison.Ordinal) != c.Faults)
                    differences.Append("=== ").Append(c.Name).Append(" ===\nthe SDK run ").Append(c.Faults ? "answers" : "faults")
                        .Append(", against the case's arrangement:\n").Append(sdk);
                if (sdk != doorText)
                    differences.Append("=== ").Append(c.Name).Append(" ===\n--- SDK member\n").Append(sdk).Append("--- model door\n").Append(doorText);
            }
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }
}
