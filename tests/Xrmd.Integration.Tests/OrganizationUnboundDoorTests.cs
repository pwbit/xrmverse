using System.Diagnostics;
using System.Globalization;
using System.Text;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions.Sdk;
using Xrmd.Admin.Migration;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using ApiProbe = Xrmd.Integration.Tests.WebApiCustomApiProbeTests;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;
using Probe = Xrmd.Integration.Tests.WebApiUnboundProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c5a: the organization service's model door (<see cref="OrganizationService.ExecuteAsync(ModelRequest, CancellationToken)"/>) takes
/// DeleteFile, GetTrackingTokenEmail, RetrieveExchangeRate, RetrieveFormattedImportJobResults, CloneAsPatch, CloneAsSolution,
/// SetAutoNumberSeed, GetAutoNumberSeed and GetNextAutoNumberValue, names compared ordinal, and answers as
/// <c>ExecuteAsync(OrganizationRequest)</c> answers the requests the Web API's routes of the fourteen operations send today (the five
/// file block messages, door names since S.2f6c2, run once more). Each case runs twice, once through the SDK member and once through the
/// door with the model twin of a fresh copy of the same request (<see cref="SdkMessages.ToModel(OrganizationRequest)"/>); both runs must
/// write the same text: the answer (the SDK answer read into the model) or the fault, the request after the call, the
/// <c>ContextDumpPlugin</c> dumps, the webhook bodies, the queued jobs, the file rows of the run's rows and the stored sequence of the
/// autonumber column. The service is the host's, taken from a request scope of the caller; under the migration lock it is one of the
/// test's own with a test-owned <see cref="MigrationLock"/>. The world (the members, the webhook endpoint and the migration run; ids
/// <c>d0d0d0d0-0000-4000-8000-000f6c5a{n:D4}</c> 3000 to 3049) is shared by both runs. Every row, file, currency and import job a case
/// uses is made fresh for each run and removed after it (case n of the SDK member's run takes its ids from 3050 + 6 n, of the door's from
/// 5050 + 6 n), each id named by its role, and the autonumber sequence is recreated at 1000 before each run, so the two runs compare
/// equal when they behave alike (S.2f6c5a, Decisions 2 to 5).
/// </summary>
[Collection("xrmd")]
public sealed class OrganizationUnboundDoorTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Table = Probe.Table, Doc = Probe.Doc, Pic = Probe.Pic, Code = Probe.Code;

    /// <summary>The ids of a run of one case: <c>Span</c> ids from the lane's start plus <c>Span</c> times the case's rank.</summary>
    private const int Span = 6, SdkLane = 3050, DoorLane = 5050, Cases = (4999 - SdkLane + 1) / Span;

    /// <summary>The nine names the door takes since S.2f6c5a.</summary>
    internal static readonly string[] DoorNames =
    [
        "DeleteFile", "GetTrackingTokenEmail", "RetrieveExchangeRate", "RetrieveFormattedImportJobResults", "CloneAsPatch", "CloneAsSolution",
        "SetAutoNumberSeed", "GetAutoNumberSeed", "GetNextAutoNumberValue",
    ];

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    private string Normalize(CoreScenarioKit kit, string text) => new WebApiFileProbeTests(fx, output).Normalize(kit, text);

    // ==== the cases ==================================================================================================================

    /// <summary>The state of one run of a case: its own range of fixed ids (<see cref="Probe.World"/>, removed after the run).</summary>
    private sealed class Run(CoreScenarioKit kit, Probe.World world)
    {
        private Guid? _row, _file, _currency, _job, _missing;
        private string? _token;

        public Probe.World World => world;

        public Guid Row => _row ?? throw new InvalidOperationException("The case did not arrange its row.");

        public Guid File => _file ?? throw new InvalidOperationException("The case did not arrange its file.");

        public Guid Currency => _currency ?? throw new InvalidOperationException("The case did not arrange its currency.");

        public Guid Job => _job ?? throw new InvalidOperationException("The case did not arrange its import job.");

        public string Token => _token ?? throw new InvalidOperationException("The case did not arrange its file continuation token.");

        /// <summary>An id of no row.</summary>
        public Guid Missing => _missing ??= world.Take("missing row");

        public EntityReference Target => new(Table, Row);

        public async Task RowAsync() => _row = await world.RowAsync("row");

        public async Task FileRowAsync() => (_row, _file) = await world.FileRowAsync("row with a file");

        public async Task ImageRowAsync() => (_row, _file) = await world.ImageRowAsync("row with an image");

        /// <summary>A row with a file, the file deleted through the SDK member as the administrator.</summary>
        public async Task DeletedFileAsync()
        {
            await FileRowAsync();
            await kit.Admin.ExecuteAsync(new DeleteFileRequest { FileId = File });
        }

        /// <summary>A row and an upload session of <paramref name="column"/> opened through the SDK member as the administrator.</summary>
        public async Task UploadAsync(string column = Doc, string fileName = "f6c5a.txt")
        {
            await RowAsync();
            _token = ((InitializeFileBlocksUploadResponse)await kit.Admin.ExecuteAsync(new InitializeFileBlocksUploadRequest
                { Target = Target, FileAttributeName = column, FileName = fileName })).FileContinuationToken;
        }

        /// <summary><see cref="UploadAsync"/> and one block staged.</summary>
        public async Task StagedAsync(string column = Doc, byte[]? bytes = null, string fileName = "f6c5a.txt")
        {
            await UploadAsync(column, fileName);
            await kit.Admin.ExecuteAsync(new UploadBlockRequest { FileContinuationToken = Token, BlockId = Probe.BlockId, BlockData = bytes ?? Probe.Small });
        }

        /// <summary>A row with a file and a download session opened through the SDK member as the administrator.</summary>
        public async Task DownloadAsync()
        {
            await FileRowAsync();
            _token = ((InitializeFileBlocksDownloadResponse)await kit.Admin.ExecuteAsync(new InitializeFileBlocksDownloadRequest
                { Target = Target, FileAttributeName = Doc })).FileContinuationToken;
        }

        public async Task CurrencyAsync() => _currency = await world.CurrencyAsync("currency");

        public async Task JobAsync(string? data) => _job = await world.ImportJobAsync("import job", data);

        /// <summary>A row of <see cref="Table"/>, made through the SDK member: its Create takes a number of the sequence.</summary>
        public async Task TookANumberAsync() => _row = await world.RowAsync("row that took a number");
    }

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
    /// the arrangement and the caller.
    /// </summary>
    private sealed record Case(string Name, Func<Run, OrganizationRequest> Sdk, bool? Faults, Func<Run, Task>? Arrange = null, Who Who = Who.Admin);

    /// <summary>The shared world: the fixed ids, the members, the endpoint and the migration run.</summary>
    private sealed class World(Probe.World ids, Guid memberOid, Guid otherOid, Guid lockRun)
    {
        private int _cases;

        public Probe.World Ids => ids;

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

    // ==== a run ======================================================================================================================

    /// <summary>
    /// One run of a case: the sequence recreated at 1000, the case's arrangement in the run's own range of ids, then the call and the answer
    /// or the fault, the request after the call, the dumps, the webhook bodies, the queued jobs, the file rows of the run's rows and the
    /// stored sequence, normalised. The dumps, jobs, staged blocks, rows, files, currencies and import jobs the run made are removed after it.
    /// </summary>
    private async Task<string> RunAsync(CoreScenarioKit kit, World w, int rank, Case c, bool door, WebhookDeliveryTests.Receiver? receiver)
    {
        var arranged = await DumpIdsAsync(kit);
        var jobsArranged = await JobIdsAsync(kit);
        var staging = await Probe.StagingAsync(kit);
        var first = (door ? DoorLane : SdkLane) + rank * Span;
        var run = new Run(kit, new Probe.World(kit, first, first + Span - 1));
        try
        {
            await AutoNumberTwinTests.FreshAsync(kit, false);
            if (c.Arrange is not null) await c.Arrange(run);
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            kit.Cache.Invalidate();
            var dumpsBefore = await DumpIdsAsync(kit);
            var jobsBefore = await JobIdsAsync(kit);
            while (receiver is not null && receiver.Requests.TryDequeue(out _)) { }
            var sdkRequest = door ? null : c.Sdk(run);
            var modelRequest = door ? c.Sdk(run).ToModel() : null;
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
            text.Append(await DumpsAsync(kit, dumpsBefore));
            if (receiver is not null)
            {
                var bodies = receiver.Requests.ToList();
                text.Append("webhook bodies: ").Append(I(bodies.Count)).Append('\n');
                foreach (var received in bodies) text.Append(Indent(Payload(WebApiFileProbeTests.ByteArrays(received.Text), sortKeyValues: false), 4));
                receiver.Errors.Should().BeEmpty();
            }
            text.Append(await WebApiBulkProbeTests.OrderedJobsAsync(kit, jobsBefore));
            foreach (var row in run.World.Rows) text.Append(await Probe.FilesOfAsync(kit, row));
            text.Append(await Probe.SequenceAsync(kit));
            return Normalize(kit, text.ToString());
        }
        finally
        {
            await StepsAsync(
                () => ForgetDumpsAsync(kit, arranged),
                () => ForgetJobsAsync(kit, jobsArranged),
                run.World.ForgetAsync,
                () => Probe.ForgetStagingAsync(kit, staging));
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
    private async Task CompareAsync(CoreScenarioKit kit, World w, string section, IReadOnlyList<Case> cases, StringBuilder differences,
        WebhookDeliveryTests.Receiver? receiver = null)
    {
        foreach (var c in cases)
        {
            var rank = w.NextCase();
            var sdk = await RunAsync(kit, w, rank, c, door: false, receiver);
            var door = await RunAsync(kit, w, rank, c, door: true, receiver);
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

    private static OrganizationRequest InitUpload(Run r, string column = Doc, string fileName = "f6c5a.txt") =>
        Plain("InitializeFileBlocksUpload", ("Target", r.Target), ("FileName", fileName), ("FileAttributeName", column));

    private static OrganizationRequest UploadBlock(Run r, byte[]? bytes = null) =>
        Plain("UploadBlock", ("BlockId", Probe.BlockId), ("BlockData", bytes ?? Probe.Small), ("FileContinuationToken", r.Token));

    private static OrganizationRequest Commit(Run r, string fileName = "f6c5a.txt", string mimeType = "text/plain") =>
        Plain("CommitFileBlocksUpload", ("FileName", fileName), ("MimeType", mimeType), ("BlockList", new[] { Probe.BlockId }), ("FileContinuationToken", r.Token));

    private static OrganizationRequest InitDownload(Run r, string column = Doc) =>
        Plain("InitializeFileBlocksDownload", ("Target", r.Target), ("FileAttributeName", column));

    private static OrganizationRequest DownloadBlock(Run r, long offset = 0, long length = 600) =>
        Plain("DownloadBlock", ("Offset", offset), ("BlockLength", length), ("FileContinuationToken", r.Token));

    private static OrganizationRequest DeleteFile(Guid file) => Plain("DeleteFile", ("FileId", file));

    private static OrganizationRequest Rate(Guid id) => Plain("RetrieveExchangeRate", ("TransactionCurrencyId", id));

    private static OrganizationRequest Results(Guid id) => Plain("RetrieveFormattedImportJobResults", ("ImportJobId", id));

    private static OrganizationRequest Seed(object? value, string table = Table, string column = Code) =>
        Plain("SetAutoNumberSeed", ("EntityName", table), ("AttributeName", column), ("Value", value));

    private static OrganizationRequest SeedRead(string name, string table = Table, string column = Code) =>
        Plain(name, ("EntityName", table), ("AttributeName", column));

    // ==== Door_answers_like_the_sdk_edge_for_unbound_actions ==========================================================================

    /// <summary>
    /// S.2f6c5a, Decisions 2 to 5. Section <c>contexts</c>: <c>ContextDumpPlugin</c> at 10, 20 and 40 (rank 1), a webhook step at 40 (rank 3)
    /// and an asynchronous step at 40 (rank 5) on DeleteFile, GetTrackingTokenEmail and RetrieveExchangeRate and on Retrieve of
    /// <c>importjob</c>, with the registrations the arrangement accepts; DeleteFile of a file of a file column, of an image column, of a file
    /// deleted already and of one that never existed, GetTrackingTokenEmail with <c>Subject</c> absent and a string, RetrieveExchangeRate of
    /// the base currency, another currency and an unknown id, RetrieveFormattedImportJobResults of a job with a log, each as every caller of
    /// the arrangement. Section <c>faults</c> (the steps of <c>contexts</c> still registered), as the administrator: each message and the
    /// calls that differ from it by one (a parameter missing, null or of another type, a row, file, currency or job that does not exist, an
    /// unknown table or column, a column without a format, a negative seed), then each of the fourteen messages in an open change set and
    /// while the organization is locked for a migration. Section <c>answers</c>: a whole upload and download of a file and of an image, the
    /// partial downloads; RetrieveFormattedImportJobResults of a job with a log, an empty and a null log; CloneAsPatch and CloneAsSolution;
    /// the autonumber messages with each accepted value, before and after a Create took a number, the table and the column in upper case;
    /// each read as every member.
    /// </summary>
    [Fact]
    public async Task Door_answers_like_the_sdk_edge_for_unbound_actions()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await Probe.StartAsync(fx);
        var ids = new Probe.World(kit, 3000, 3049);
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        var endpoint = ids.Take("endpoint");
        await StepsAsync(new Probe.World(kit, 3000, 6999).ForgetRangeAsync, () => ForgetEndpointAsync(kit, endpoint));
        var dumpsAtStart = await DumpIdsAsync(kit);
        var jobsAtStart = await JobIdsAsync(kit);
        var staging = await Probe.StagingAsync(kit);
        var differences = new StringBuilder();
        try
        {
            var log = ("prvCreate" + kit.Store.GetTable(TestEntities.PipeLog2)!.SchemaName, DepthMask.Global);
            var (_, memberOid) = await ids.UserAsync("member", "f6c5a door member", [.. Probe.MemberPrivileges(kit), log]);
            var (_, otherOid) = await ids.UserAsync("member without the privileges", "f6c5a door other", ("prvReadAccount", DepthMask.Basic), log);
            var w = new World(ids, memberOid, otherOid, ids.Take("migration run"));
            var baseCurrency = (Guid)(await kit.ScalarAsync("SELECT basecurrencyid FROM data.organization"))!;
            Who[] everyone = [Who.Admin, Who.Member, Who.Other, Who.NonMember];
            Who[] members = [Who.Admin, Who.Member, Who.Other];

            // ---- the arrangements ------------------------------------------------------------------------------------------------
            static Task WithFile(Run r) => r.FileRowAsync();
            static Task WithImage(Run r) => r.ImageRowAsync();
            static Task WithDeleted(Run r) => r.DeletedFileAsync();
            static Task WithRow(Run r) => r.RowAsync();
            static Task WithUpload(Run r) => r.UploadAsync();
            static Task WithStaged(Run r) => r.StagedAsync();
            static Task WithDownload(Run r) => r.DownloadAsync();
            static Task WithCurrency(Run r) => r.CurrencyAsync();
            static Task WithJob(Run r) => r.JobAsync(Probe.Log);

            // ---- contexts ----------------------------------------------------------------------------------------------------
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, WebApiAccessAuditProbeTests.DumpType);
            types.Add(dumpType);
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, endpoint)
            {
                ["name"] = "f6c5a door hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6c5a-d00r",
            });
            var registered = new List<string>();
            foreach (var (message, table) in new (string, string?)[]
                     { ("DeleteFile", null), ("GetTrackingTokenEmail", null), ("RetrieveExchangeRate", null), ("Retrieve", "importjob") })
            {
                async Task TryAsync(string label, Func<Task<Guid>> register)
                {
                    try
                    {
                        steps.Add(await register());
                        registered.Add(label);
                    }
                    catch (Exception ex)
                    {
                        registered.Add(label + ": " + FaultText(Unwrap(ex)));
                    }
                }
                foreach (var stage in new[] { 10, 20, 40 })
                    await TryAsync($"{message} {table} {I(stage)}",
                        () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, table, stage, rank: 1, config: TestEntities.PipeLog2));
                await TryAsync($"{message} {table} webhook", () => Probe.WebhookStepAsync(kit, endpoint, message, table, 3));
                await TryAsync($"{message} {table} asynchronous",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, table, 40, mode: 1, rank: 5, config: TestEntities.PipeLog2));
            }
            output.WriteLine("registrations:\n" + string.Join("\n", registered));
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            var contexts = new List<Case>();
            foreach (var who in everyone)
            {
                var by = ", " + who;
                contexts.AddRange([
                    new("DeleteFile, a file of a file column" + by, r => DeleteFile(r.File), who == Who.Admin ? false : null, WithFile, who),
                    new("DeleteFile, a file of an image column" + by, r => DeleteFile(r.File), null, WithImage, who),
                    new("DeleteFile, a file deleted already" + by, r => DeleteFile(r.File), null, WithDeleted, who),
                    new("DeleteFile, a file that never existed" + by, r => DeleteFile(r.Missing), true, null, who),
                    new("GetTrackingTokenEmail, Subject absent" + by, _ => Plain("GetTrackingTokenEmail"), null, null, who),
                    new("GetTrackingTokenEmail, Subject a string" + by, _ => Plain("GetTrackingTokenEmail", ("Subject", "f6c5a subject")), null, null, who),
                    new("RetrieveExchangeRate, the base currency" + by, _ => Rate(baseCurrency), who == Who.Admin ? false : null, null, who),
                    new("RetrieveExchangeRate, another currency" + by, r => Rate(r.Currency), who == Who.Admin ? false : null, WithCurrency, who),
                    new("RetrieveExchangeRate, an unknown id" + by, r => Rate(r.Missing), true, null, who),
                    new("RetrieveFormattedImportJobResults, a job with a log" + by, r => Results(r.Job), who == Who.Admin ? false : null, WithJob, who),
                ]);
            }
            await CompareAsync(kit, w, "contexts", contexts, differences, receiver);

            // ---- faults (the steps of contexts stay registered), as the administrator ---------------------------------------------
            await CompareAsync(kit, w, "faults", [
                new("InitializeFileBlocksUpload without Target", _ => Plain("InitializeFileBlocksUpload", ("FileName", "f6c5a.txt"), ("FileAttributeName", Doc)), true),
                new("InitializeFileBlocksUpload of a row that does not exist", r => Plain("InitializeFileBlocksUpload",
                    ("Target", new EntityReference(Table, r.Missing)), ("FileName", "f6c5a.txt"), ("FileAttributeName", Doc)), true),
                new("InitializeFileBlocksUpload of an unknown column", r => InitUpload(r, "new_f6c5anosuch"), true, WithRow),
                new("InitializeFileBlocksUpload of a column that is not a file column", r => InitUpload(r, Probe.Text), null, WithRow),
                new("UploadBlock, a token that is not valid", _ => Plain("UploadBlock", ("BlockId", Probe.BlockId), ("BlockData", Probe.Small),
                    ("FileContinuationToken", "f6c5a")), true),
                new("UploadBlock without BlockData", r => Plain("UploadBlock", ("BlockId", Probe.BlockId), ("FileContinuationToken", r.Token)), null, WithUpload),
                new("CommitFileBlocksUpload, a block that was not staged", r => Commit(r), null, WithUpload),
                new("CommitFileBlocksUpload without BlockList", r => Plain("CommitFileBlocksUpload", ("FileName", "f6c5a.txt"), ("FileContinuationToken", r.Token)),
                    null, WithStaged),
                new("InitializeFileBlocksDownload of a row without a file", r => InitDownload(r), true, WithRow),
                new("DownloadBlock, a token that is not valid", _ => Plain("DownloadBlock", ("Offset", 0L), ("BlockLength", 600L), ("FileContinuationToken", "f6c5a")), true),
                new("DownloadBlock, Offset an Int32", r => Plain("DownloadBlock", ("Offset", 0), ("BlockLength", 600L), ("FileContinuationToken", r.Token)), null, WithDownload),
                new("DeleteFile without FileId", _ => Plain("DeleteFile"), true),
                new("DeleteFile, FileId a string", r => Plain("DeleteFile", ("FileId", r.File.ToString("D"))), null, WithFile),
                new("DeleteFile, FileId null", _ => Plain("DeleteFile", ("FileId", null)), true),
                new("DeleteFile, the empty GUID", _ => DeleteFile(Guid.Empty), true),
                new("GetTrackingTokenEmail, Subject null", _ => Plain("GetTrackingTokenEmail", ("Subject", null)), null),
                new("GetTrackingTokenEmail, Subject an Int32", _ => Plain("GetTrackingTokenEmail", ("Subject", 42)), true),
                new("GetTrackingTokenEmail, an unknown parameter", _ => Plain("GetTrackingTokenEmail", ("Foo", 1)), null),
                new("RetrieveExchangeRate without TransactionCurrencyId", _ => Plain("RetrieveExchangeRate"), true),
                new("RetrieveExchangeRate, TransactionCurrencyId a string", _ => Plain("RetrieveExchangeRate", ("TransactionCurrencyId", baseCurrency.ToString("D"))), null),
                new("RetrieveExchangeRate, the empty GUID", _ => Rate(Guid.Empty), true),
                new("RetrieveFormattedImportJobResults without ImportJobId", _ => Plain("RetrieveFormattedImportJobResults"), true),
                new("RetrieveFormattedImportJobResults, ImportJobId a string", r => Plain("RetrieveFormattedImportJobResults", ("ImportJobId", r.Job.ToString("D"))),
                    true, WithJob),
                new("RetrieveFormattedImportJobResults, the empty GUID", _ => Results(Guid.Empty), true),
                new("RetrieveFormattedImportJobResults of a job that does not exist", r => Results(r.Missing), true),
                new("CloneAsPatch with a parameter", _ => Plain("CloneAsPatch", ("ParentSolutionUniqueName", "f6c5a")), true),
                new("SetAutoNumberSeed without Value", _ => Plain("SetAutoNumberSeed", ("EntityName", Table), ("AttributeName", Code)), true),
                new("SetAutoNumberSeed without EntityName", _ => Plain("SetAutoNumberSeed", ("AttributeName", Code), ("Value", 1L)), true),
                new("SetAutoNumberSeed without AttributeName", _ => Plain("SetAutoNumberSeed", ("EntityName", Table), ("Value", 1L)), true),
                new("SetAutoNumberSeed, Value a string", _ => Seed("3000"), true),
                new("SetAutoNumberSeed, Value a decimal", _ => Seed(3000m), true),
                new("SetAutoNumberSeed, Value negative", _ => Seed(-1L), true),
                new("SetAutoNumberSeed, an unknown table", _ => Seed(1L, "new_f6c5anosuch"), true),
                new("SetAutoNumberSeed, an unknown column", _ => Seed(1L, Table, "new_f6c5anosuch"), true),
                new("SetAutoNumberSeed, a text column without a format", _ => Seed(1L, Table, Probe.Text), true),
                new("SetAutoNumberSeed, a memo column", _ => Seed(1L, Table, Probe.Memo), true),
                new("SetAutoNumberSeed, a whole number column", _ => Seed(1L, Table, Probe.Whole), true),
                new("SetAutoNumberSeed, a file column", _ => Seed(1L, Table, Doc), true),
                new("SetAutoNumberSeed, an image column", _ => Seed(1L, Table, Pic), true),
                new("SetAutoNumberSeed, an unknown parameter", _ => Plain("SetAutoNumberSeed", ("EntityName", Table), ("AttributeName", Code), ("Value", 1L), ("Foo", 1)), false),
                new("GetAutoNumberSeed without AttributeName", _ => Plain("GetAutoNumberSeed", ("EntityName", Table)), true),
                new("GetAutoNumberSeed, an unknown table", _ => SeedRead("GetAutoNumberSeed", "new_f6c5anosuch"), true),
                new("GetNextAutoNumberValue, a text column without a format", _ => SeedRead("GetNextAutoNumberValue", Table, Probe.Text), true),
                new("GetNextAutoNumberValue, an unknown column", _ => SeedRead("GetNextAutoNumberValue", Table, "new_f6c5anosuch"), true),
            ], differences, receiver);
            // Each of the fourteen messages in an open change set (rolled back), then while the organization is locked for a migration,
            // as the administrator.
            foreach (var who in new[] { Who.ChangeSet, Who.Locked })
            {
                var prefix = who == Who.ChangeSet ? "a change set: " : "locked: ";
                await CompareAsync(kit, w, "faults", [
                    new(prefix + "InitializeFileBlocksUpload", r => InitUpload(r), null, WithRow, who),
                    new(prefix + "UploadBlock", r => UploadBlock(r), null, WithUpload, who),
                    new(prefix + "CommitFileBlocksUpload", r => Commit(r), null, WithStaged, who),
                    new(prefix + "InitializeFileBlocksDownload", r => InitDownload(r), null, WithFile, who),
                    new(prefix + "DownloadBlock", r => DownloadBlock(r), null, WithDownload, who),
                    new(prefix + "DeleteFile", r => DeleteFile(r.File), null, WithFile, who),
                    new(prefix + "SetAutoNumberSeed", _ => Seed(2500L), null, null, who),
                    new(prefix + "GetAutoNumberSeed", _ => SeedRead("GetAutoNumberSeed"), null, null, who),
                    new(prefix + "GetNextAutoNumberValue", _ => SeedRead("GetNextAutoNumberValue"), null, null, who),
                    new(prefix + "RetrieveFormattedImportJobResults", r => Results(r.Job), null, WithJob, who),
                    new(prefix + "RetrieveExchangeRate", _ => Rate(baseCurrency), null, null, who),
                    new(prefix + "GetTrackingTokenEmail", _ => Plain("GetTrackingTokenEmail", ("Subject", "f6c5a subject")), null, null, who),
                    new(prefix + "CloneAsPatch", _ => Plain("CloneAsPatch"), true, null, who),
                    new(prefix + "CloneAsSolution", _ => Plain("CloneAsSolution"), true, null, who),
                ], differences, receiver);
            }
            await ForgetRegistrationsAsync(kit, steps, []);
            steps.Clear();
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();

            // ---- answers -----------------------------------------------------------------------------------------------------
            var answers = new List<Case>
            {
                new("InitializeFileBlocksUpload, a file column", r => InitUpload(r), false, WithRow),
                new("InitializeFileBlocksUpload, an image column", r => InitUpload(r, Pic, "f6c5a.png"), false, WithRow),
                new("UploadBlock", r => UploadBlock(r), false, WithUpload),
                new("UploadBlock, an image", r => UploadBlock(r, Probe.Png), false, r => r.UploadAsync(Pic, "f6c5a.png")),
                new("CommitFileBlocksUpload", r => Commit(r), false, WithStaged),
                new("CommitFileBlocksUpload, an image", r => Commit(r, "f6c5a.png", "image/png"), false, r => r.StagedAsync(Pic, Probe.Png, "f6c5a.png")),
                new("CommitFileBlocksUpload without MimeType", r => Plain("CommitFileBlocksUpload", ("FileName", "f6c5a.txt"), ("BlockList", new[] { Probe.BlockId }),
                    ("FileContinuationToken", r.Token)), null, WithStaged),
                new("InitializeFileBlocksDownload", r => InitDownload(r), false, WithFile),
                new("InitializeFileBlocksDownload, an image column", r => InitDownload(r, Pic), null, WithImage),
                new("InitializeFileBlocksDownload, the column in another casing", r => InitDownload(r, "NEW_DOC"), null, WithFile),
                new("DownloadBlock", r => DownloadBlock(r), false, WithDownload),
                new("DownloadBlock, the first 100 bytes", r => DownloadBlock(r, 0, 100), false, WithDownload),
                new("DownloadBlock, from byte 500 past the end", r => DownloadBlock(r, 500, 400), null, WithDownload),
                new("RetrieveFormattedImportJobResults, a job with an empty log", r => Results(r.Job), null, r => r.JobAsync("")),
                new("RetrieveFormattedImportJobResults, a job without a log", r => Results(r.Job), null, r => r.JobAsync(null)),
                new("SetAutoNumberSeed, Value an Int64", _ => Seed(2500L), false),
                new("SetAutoNumberSeed, Value an Int32", _ => Seed(2600), false),
                new("SetAutoNumberSeed, Value an Int64 beyond Int32", _ => Seed(5000000000L), false),
                new("SetAutoNumberSeed, Value zero", _ => Seed(0L), false),
                new("SetAutoNumberSeed, the table and the column in upper case", _ => Seed(4000L, Table.ToUpperInvariant(), Code.ToUpperInvariant()), false),
                new("GetAutoNumberSeed, the table and the column in upper case", _ => SeedRead("GetAutoNumberSeed", Table.ToUpperInvariant(), Code.ToUpperInvariant()), false),
                new("GetNextAutoNumberValue, the parameters in another order", _ => Plain("GetNextAutoNumberValue", ("AttributeName", Code), ("EntityName", Table)), false),
                new("GetAutoNumberSeed, after a Create took a number", _ => SeedRead("GetAutoNumberSeed"), false, r => r.TookANumberAsync()),
                new("GetNextAutoNumberValue, after a Create took a number", _ => SeedRead("GetNextAutoNumberValue"), false, r => r.TookANumberAsync()),
            };
            foreach (var who in members)
            {
                var by = ", " + who;
                answers.AddRange([
                    new("InitializeFileBlocksUpload" + by, r => InitUpload(r), null, WithRow, who),
                    new("InitializeFileBlocksDownload" + by, r => InitDownload(r), null, WithFile, who),
                    new("DeleteFile" + by, r => DeleteFile(r.File), null, WithFile, who),
                    new("GetTrackingTokenEmail" + by, _ => Plain("GetTrackingTokenEmail", ("Subject", "f6c5a subject")), null, null, who),
                    new("RetrieveExchangeRate, another currency" + by, r => Rate(r.Currency), null, WithCurrency, who),
                    new("RetrieveFormattedImportJobResults, a job with a log" + by, r => Results(r.Job), null, WithJob, who),
                    new("CloneAsPatch" + by, _ => Plain("CloneAsPatch"), true, null, who),
                    new("CloneAsSolution" + by, _ => Plain("CloneAsSolution"), true, null, who),
                    new("SetAutoNumberSeed" + by, _ => Seed(6000L), null, null, who),
                    new("GetAutoNumberSeed" + by, _ => SeedRead("GetAutoNumberSeed"), who == Who.Admin ? false : null, null, who),
                    new("GetNextAutoNumberValue" + by, _ => SeedRead("GetNextAutoNumberValue"), who == Who.Admin ? false : null, null, who),
                ]);
            }
            answers.AddRange([
                new("CloneAsPatch, the non-member", _ => Plain("CloneAsPatch"), true, null, Who.NonMember),
                new("SetAutoNumberSeed, the non-member", _ => Seed(6000L), true, null, Who.NonMember),
                new("GetAutoNumberSeed, the non-member", _ => SeedRead("GetAutoNumberSeed"), true, null, Who.NonMember),
            ]);
            await CompareAsync(kit, w, "answers", answers, differences);
        }
        finally
        {
            options.WebhookAllowAnyPort = allowAnyPort;
            await StepsAsync(
                () => ForgetRegistrationsAsync(kit, steps, types),
                () => ForgetEndpointAsync(kit, endpoint),
                ids.ForgetAsync,
                () => Probe.ForgetStagingAsync(kit, staging),
                () => ForgetDumpsAsync(kit, dumpsAtStart),
                () => ForgetJobsAsync(kit, jobsAtStart),
                () => AutoNumberTwinTests.FreshAsync(kit, false));
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{nameof(Door_answers_like_the_sdk_edge_for_unbound_actions)}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));
        differences.ToString().Should().BeEmpty("the model door answers as the SDK edge for the file, seed and read actions");
    }

    // ==== Unbound_names_pass_the_door_filter =======================================================================================

    /// <summary>
    /// Each of the nine names, as a request with no parameter, answers through the door what <c>ExecuteAsync(OrganizationRequest)</c>
    /// answers (the same answer, or the same fault type, code, status and text), never the door's <see cref="NotSupportedException"/>.
    /// Each name with its first letter's case flipped, <c>SETAUTONUMBERSEED</c> and <c>UtcTimeFromLocalTime</c> are refused by the door
    /// with that exception, its text unchanged (names compared ordinal); a custom API of the arrangement of
    /// <see cref="OrganizationCustomApiDoorTests"/> still passes (S.2f6c5a, Decision 4). The API takes the ids 9100 to 9149 of
    /// <see cref="ApiProbe.Fixed"/>.
    /// </summary>
    [Fact]
    public async Task Unbound_names_pass_the_door_filter()
    {
        await using var kit = await ApiProbe.StartAsync(fx);
        var apis = new ApiProbe.World(fx, kit, 9100, 9149);
        await apis.ForgetRangeAsync();
        var jobsAtStart = await JobIdsAsync(kit);
        try
        {
            foreach (var name in DoorNames)
            {
                var sdk = await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) =>
                    OutcomeAsync(async () => (await service.ExecuteAsync(new OrganizationRequest(name))).ToModel()));
                var door = await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) =>
                    OutcomeAsync(() => service.ExecuteAsync(new ModelRequest { Name = name })));
                door.Should().NotStartWith(nameof(NotSupportedException), name);
                door.Should().Be(sdk, name);
            }
            var flipped = DoorNames.Select(n => (char.IsUpper(n[0]) ? char.ToLowerInvariant(n[0]) : char.ToUpperInvariant(n[0])) + n[1..]);
            foreach (var name in flipped.Append("SETAUTONUMBERSEED").Append(TimeZoneMessages.UtcTimeFromLocalTime))
                await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) => RefusedAsync(service, name));

            await apis.ApisAsync(ApiProbe.Global);
            var api = await OrganizationCustomApiDoorTests.AsCallerAsync(kit, fx.AdminObjectId, (service, _) => OutcomeAsync(() =>
                service.ExecuteAsync(new ModelRequest { Name = ApiProbe.Global.UniqueName, Parameters = { ["Text"] = "f6c5a door" } })));
            api.Should().NotStartWith(nameof(NotSupportedException));
        }
        finally
        {
            await StepsAsync(apis.ForgetAsync, () => ForgetJobsAsync(kit, jobsAtStart));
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
