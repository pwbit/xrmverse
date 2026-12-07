using System.Diagnostics;
using System.Globalization;
using System.Text;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Admin.Migration;
using Xrmd.Core;
using Xrmd.Files;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using ColumnSelection = Xrmd.Model.Records.ColumnSelection;
using ModelReference = Xrmd.Model.Records.RecordReference;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;
using Probe = Xrmd.Integration.Tests.WebApiFileProbeTests;
using Row = Xrmd.Integration.Tests.FileMessageProbeTests.Row;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c2, Task 2: the organization service's model door (<see cref="OrganizationService.ExecuteAsync(ModelRequest, CancellationToken)"/>)
/// takes the five file block messages (InitializeFileBlocksUpload, UploadBlock, CommitFileBlocksUpload, InitializeFileBlocksDownload,
/// DownloadBlock) and answers as <c>ExecuteAsync(OrganizationRequest)</c> answers the typed SDK request the Web API's file routes send
/// today; the thumbnail's Retrieve by id answers as <c>RetrieveAsync(string, Guid, ColumnSet)</c>. Each case runs twice, once through the
/// SDK member and once through the door with the model twin of a fresh copy of the same request
/// (<see cref="SdkMessages.ToModel(OrganizationRequest)"/>); both runs must write the same text: the answer (the SDK answer read into the
/// model) or the fault, the request after the call, the <c>ContextDumpPlugin</c> dumps, the webhook bodies, the queued jobs and the rows
/// read back with their sessions, <c>fileattachment</c> rows and blobs. The world (two members, their roles, the webhook endpoint and the
/// migration run; ids 1000 to 1009) is shared by both runs; every row a case uses is made fresh for each run (the SDK member's run from
/// 1010 to 1499, the door's from 1510 to 1999, the same role names in the same order), and ids and tokens are written by role, so the two
/// runs compare equal when they behave alike.
/// </summary>
[Collection("xrmd")]
public sealed class OrganizationFileDoorTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Files = Probe.Files, Elastic = Probe.Elastic, Doc = Probe.Doc, Pic = Probe.Pic, Text = Probe.Text;
    private const string Unknown = "new_f6c2none";
    private const string FirstBlock = "ZjZjMi1ibG9jaw==", SecondBlock = "ZjZjMi1ibGswMg==";

    private readonly Probe _probe = new(fx, output);

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    private static byte[] Small => Probe.Small;

    /// <summary>A block of <see cref="FileColumnService.MaxBlockSize"/> bytes (the first block of a file of more than one block).</summary>
    private static readonly byte[] FullBlock = [.. Enumerable.Range(0, FileColumnService.MaxBlockSize).Select(i => (byte)(i * 7 + 5))];

    // ==== the cases ==================================================================================================================

    /// <summary>
    /// The fixed ids of one kind of run (the SDK member's or the door's): each id taken is named by its role and its rank in the run, so
    /// the n-th id of the SDK member's run and the n-th of the door's carry the same name.
    /// </summary>
    private sealed class Lane(Probe.Ids ids)
    {
        private int _taken;

        public Guid Take(string role) => ids.Take(role + " " + I(++_taken));

        public Guid Row(string role) => ids.Row(role + " " + I(++_taken));
    }

    /// <summary>
    /// The state of one run of a case: the rows it made (read back after the call), the token its arrangement opened and the steps it
    /// registered (removed by id after the run).
    /// </summary>
    private sealed class Run(CoreScenarioKit kit, Lane lane)
    {
        public List<Row> Read { get; } = [];

        public List<Guid> Steps { get; } = [];

        public Row Row => Read[^1];

        public string Token { get; set; } = "";

        public EntityReference Target => new(Row.Table, Row.Id);

        public Guid Missing(string role) => lane.Take(role);

        public async Task<Row> NewRowAsync(string table)
        {
            var row = new Row(table, lane.Row(table == Elastic ? "elastic row" : "row"));
            await (table == Elastic ? Probe.ElasticRowAsync(kit, row.Id) : Probe.FilesRowAsync(kit, row.Id));
            Read.Add(row);
            return row;
        }
    }

    /// <summary>
    /// Who calls: the administrator, a member with the privileges on the two tables, a member without them, the non-member, the
    /// administrator in an open change set, or the administrator while the organization is locked for a migration.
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
    /// A case: the typed SDK request as the route builds it, whether the SDK run faults (a guard that keeps the table meaningful), the
    /// arrangement and the caller. <paramref name="Thumbnail"/>: the request is the thumbnail's Retrieve, sent through
    /// <c>RetrieveAsync(string, Guid, ColumnSet)</c> on the SDK side and as the door's Retrieve by id (S.2f6c2, Decision 5).
    /// </summary>
    private sealed record FileCase(string Name, Func<Run, OrganizationRequest> Sdk, bool Faults, Func<Run, Task>? Arrange = null,
        Who Who = Who.Admin, bool Thumbnail = false);

    /// <summary>The shared world: the members, the webhook endpoint, the migration run and the two lanes.</summary>
    private sealed class World(Probe.Members members, Guid endpoint, Guid lockRun, Lane sdk, Lane door)
    {
        public Probe.Members Members => members;

        public Guid Endpoint => endpoint;

        public Guid LockRun => lockRun;

        public Lane Sdk => sdk;

        public Lane Door => door;
    }

    // ==== a run ======================================================================================================================

    private OrganizationService ServiceOf(CoreScenarioKit kit, World w, Who who) => who switch
    {
        Who.Member => TestServices.NewOrganizationService(kit.Services, w.Members.MemberOid),
        Who.Other => TestServices.NewOrganizationService(kit.Services, w.Members.OtherOid),
        Who.NonMember => TestServices.NewOrganizationService(kit.Services, NonMember),
        Who.Locked => _probe.LockedService(kit, Locked(w)),
        _ => TestServices.NewOrganizationService(kit.Services, fx.AdminObjectId),
    };

    private static MigrationLock Locked(World w)
    {
        var migrationLock = new MigrationLock();
        migrationLock.Set(w.LockRun);
        return migrationLock;
    }

    /// <summary>The model twin of the thumbnail's Retrieve: <c>Target</c> and <c>ColumnSet</c> (S.2f6c2, Decision 5).</summary>
    private static ModelRequest DoorThumbnail(RetrieveRequest sdk) => new()
    {
        Name = "Retrieve",
        Parameters =
        {
            ["Target"] = new ModelReference { LogicalName = sdk.Target.LogicalName, Id = sdk.Target.Id },
            ["ColumnSet"] = new ColumnSelection { Columns = [.. sdk.ColumnSet.Columns] },
        },
    };

    /// <summary>
    /// The <c>FileContinuationToken</c> of <paramref name="values"/> as it is (<see cref="CoreDump.ValueText"/> writes it
    /// <c>{FileContinuationToken}</c>): a token the server made is then written <c>{token}</c> by the normalisation, and a token a step
    /// or the case wrote shows.
    /// </summary>
    private static string TokenText(string label, IReadOnlyDictionary<string, object?> values) =>
        values.TryGetValue("FileContinuationToken", out var token)
            ? label + ", FileContinuationToken as it is: " + (token is string s ? CoreDump.Quote(s) : token?.GetType().Name ?? "null") + "\n"
            : "";

    /// <summary>
    /// One run of a case: the case's arrangement, then the call and the answer or the fault, the request after the call, the dumps, the
    /// webhook bodies, the queued jobs and the rows read back, normalised. The dumps, jobs and steps the run made are removed after it.
    /// </summary>
    private async Task<string> RunAsync(CoreScenarioKit kit, World w, FileCase c, bool door, WebhookDeliveryTests.Receiver? receiver)
    {
        var arranged = await DumpIdsAsync(kit);
        var jobsArranged = await JobIdsAsync(kit);
        var run = new Run(kit, door ? w.Door : w.Sdk);
        try
        {
            if (c.Arrange is not null) await c.Arrange(run);
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            kit.Cache.Invalidate();
            var dumpsBefore = await DumpIdsAsync(kit);
            var jobsBefore = await JobIdsAsync(kit);
            while (receiver is not null && receiver.Requests.TryDequeue(out _)) { }
            var sdkRequest = door ? null : c.Sdk(run);
            var modelRequest = door ? (c.Thumbnail ? DoorThumbnail((RetrieveRequest)c.Sdk(run)) : c.Sdk(run).ToModel()) : null;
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
                    service = ServiceOf(kit, w, c.Who);
                object? answer = null;
                try
                {
                    if (door)
                    {
                        var response = await service.ExecuteAsync(modelRequest!);
                        answer = c.Thumbnail ? response.Results["Entity"] : response;
                        if (c.Thumbnail) text.Append("results: ").Append(string.Join(", ", response.Results.Keys)).Append('\n');
                    }
                    else if (c.Thumbnail)
                    {
                        var retrieve = (RetrieveRequest)sdkRequest!;
                        answer = (await service.RetrieveAsync(retrieve.Target.LogicalName, retrieve.Target.Id, retrieve.ColumnSet)).ToModel();
                        text.Append("results: Entity\n");
                    }
                    else
                        answer = (await service.ExecuteAsync(sdkRequest!)).ToModel();
                }
                catch (Exception ex)
                {
                    text.Append("fault: ").Append(FaultText(Unwrap(ex))).Append('\n');
                }
                // Outside the catch: an error of the harness itself fails the test rather than reading as a fault.
                if (answer is not null)
                {
                    text.Append(CoreDump.ValueText("answer", answer, fixedDates: true));
                    if (answer is ModelResponse { Results: var results }) text.Append(TokenText("answer", results));
                }
            }
            finally
            {
                if (changeSet is not null) await changeSet.DisposeAsync();
            }
            // The SDK caller's objects after the call, read into the model (the thumbnail: the reference and the ColumnSet it passed).
            var after = door ? modelRequest! : c.Thumbnail
                ? new ModelRequest
                {
                    Name = "Retrieve",
                    Parameters = { ["Target"] = ((RetrieveRequest)sdkRequest!).Target.ToModel(), ["ColumnSet"] = ((RetrieveRequest)sdkRequest!).ColumnSet.ToModel() },
                }
                : sdkRequest!.ToModel();
            text.Append(CoreDump.ValueText("request after the call", after, fixedDates: true)).Append(TokenText("request after the call", after.Parameters));
            text.Append(await DumpsAsync(kit, dumpsBefore));
            if (receiver is not null)
            {
                var bodies = receiver.Requests.ToList();
                text.Append("webhook bodies: ").Append(I(bodies.Count)).Append('\n');
                foreach (var received in bodies) text.Append(Indent(Payload(Probe.ByteArrays(received.Text), sortKeyValues: false), 4));
                receiver.Errors.Should().BeEmpty();
            }
            text.Append(await Probe.JobsAsync(kit, jobsBefore));
            text.Append(await _probe.StoredAsync(kit, [.. run.Read]));
            return _probe.Normalize(kit, text.ToString());
        }
        finally
        {
            await StepsAsync(
                () => ForgetDumpsAsync(kit, arranged),
                () => ForgetJobsAsync(kit, jobsArranged),
                () => ForgetRegistrationsAsync(kit, run.Steps, []));
        }
    }

    /// <summary>Runs every case of a section through the SDK member, then through the door, appending each difference.</summary>
    private async Task CompareAsync(CoreScenarioKit kit, World w, string section, IReadOnlyList<FileCase> cases, StringBuilder differences,
        WebhookDeliveryTests.Receiver? receiver = null)
    {
        foreach (var c in cases)
        {
            var sdk = await RunAsync(kit, w, c, door: false, receiver);
            var door = await RunAsync(kit, w, c, door: true, receiver);
            output.WriteLine($"=== {section}: {c.Name} ===\n{sdk}");
            if (sdk.StartsWith("fault: ", StringComparison.Ordinal) != c.Faults)
                differences.Append("=== ").Append(section).Append(": ").Append(c.Name).Append(" ===\nthe SDK run ")
                    .Append(c.Faults ? "answers" : "faults").Append(", against the case's arrangement:\n").Append(sdk);
            if (sdk != door)
                differences.Append("=== ").Append(section).Append(": ").Append(c.Name).Append(" ===\n--- SDK member\n").Append(sdk)
                    .Append("--- model door\n").Append(door);
        }
    }

    // ==== Door_answers_like_the_sdk_edge_for_files =================================================================================

    /// <summary>
    /// Review Focus 1 to 5. Section <c>contexts</c>: <c>ContextDumpPlugin</c> at 10, 20 and 40 (rank 1), a webhook step at 40 (rank 3)
    /// and an asynchronous step at 40 (rank 5) on each of the five messages and on Retrieve of <c>new_f4files</c>; each message as the
    /// administrator on a file, an image and a <c>new_f4elastic</c> row, an upload of no block, one block and two blocks, downloads of a
    /// whole file and of ranges, the thumbnail of an image and of a row without one. Section <c>faults</c> (the steps of <c>contexts</c>
    /// still registered): each message and the thumbnail as a member with the privileges, one without them and the non-member, on valid
    /// inputs, a row that does not exist, a column that is not a file or does not exist, a table that does not exist, a missing parameter,
    /// a token of another user, a malformed token, a block never uploaded, an empty column, an offset past the end; then each in an open
    /// change set (with InitializeFileBlocksUpload and InitializeFileBlocksDownload of a <c>new_f4elastic</c> row) and while the
    /// organization is locked for a migration, as the administrator. Then, the synchronous dumps on UploadBlock removed (a dump of a 4 MB
    /// block is longer than <c>pb_data</c> takes), an UploadBlock of a full block and the commit of a file of two blocks on
    /// <c>new_f4elastic</c>. Section <c>steps</c>: <c>BridgeProbePlugin</c> at 20 replacing an input (<c>FileName</c>, <c>BlockData</c>,
    /// <c>MimeType</c>, <c>BlockLength</c>) or at 40 replacing an output (<c>FileContinuationToken</c>, <c>FileName</c>,
    /// <c>FileSizeInBytes</c>, <c>Data</c>), and <c>OutputEditorPlugin</c> at 40 on Retrieve of <c>new_f4files</c> (the thumbnail), with a
    /// <c>ContextDumpPlugin</c> at 40 (rank 2) on the same message. Section <c>answers</c>: an empty file, a non-ASCII file name, a JPEG,
    /// an image without a full image.
    /// </summary>
    [Fact]
    public async Task Door_answers_like_the_sdk_edge_for_files()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await Probe.StartAsync(fx);
        var worldIds = new Probe.Ids(kit, 1000, 1009);
        var sdkIds = new Probe.Ids(kit, 1010, 1499);
        var doorIds = new Probe.Ids(kit, 1510, 1999);
        var members = new Probe.Members(worldIds);
        var w = new World(members, worldIds.Take("endpoint"), worldIds.Take("migration run"), new Lane(sdkIds), new Lane(doorIds));
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        var dumpsAtStart = await DumpIdsAsync(kit);
        var jobsAtStart = await JobIdsAsync(kit);
        var staging = await _probe.StagingAsync(kit);
        Task CleanAsync() => StepsAsync(
            () => _probe.CleanAsync(kit, sdkIds, staging),
            () => _probe.CleanAsync(kit, doorIds, staging),
            () => _probe.CleanAsync(kit, worldIds, staging, members, steps, types, w.Endpoint, dumpsAtStart, jobsAtStart));
        await CleanAsync();
        var differences = new StringBuilder();
        try
        {
            kit.Name(NonMember, "non-member object id");
            await members.ArrangeAsync(kit);
            // The dump step writes its log as the caller: both members may create and read pb_pipe2log.
            foreach (var role in members.Roles)
                foreach (var privilege in new[] { "prvCreatepb_Pipe2Log", "prvReadpb_Pipe2Log" })
                    await TestSql.ExecAsync(kit.ConnectionString, """
                        INSERT INTO data.roleprivileges (roleprivilegesid, roleid, privilegeid, privilegedepthmask, createdon, modifiedon, statecode, statuscode)
                        VALUES (NEWID(), @role, @privilege, @depth, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)
                        """, ("@role", role), ("@privilege", PrivilegeNames.IdOf(privilege)), ("@depth", (int)DepthMask.Global));
            kit.Cache.Invalidate();
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var registry = kit.Services.GetRequiredService<StepRegistry>();
            var member = TestServices.NewOrganizationService(kit.Services, members.MemberOid);

            // ---- the requests, as the routes build them ---------------------------------------------------------------------------
            static OrganizationRequest InitUpload(EntityReference target, string column, string? fileName)
            {
                var request = new InitializeFileBlocksUploadRequest { Target = target, FileAttributeName = column };
                if (fileName is not null) request.FileName = fileName;
                return request;
            }
            static OrganizationRequest Upload(string token, byte[] data, string? blockId = FirstBlock)
            {
                var request = new UploadBlockRequest { FileContinuationToken = token, BlockData = data };
                if (blockId is not null) request.BlockId = blockId;
                return request;
            }
            static OrganizationRequest Commit(string token, string[] blocks, string fileName, string mimeType) =>
                new CommitFileBlocksUploadRequest { FileContinuationToken = token, BlockList = blocks, FileName = fileName, MimeType = mimeType };
            static OrganizationRequest InitDownload(EntityReference target, string column) =>
                new InitializeFileBlocksDownloadRequest { Target = target, FileAttributeName = column };
            static OrganizationRequest DownloadBlock(string token, long offset, long length) =>
                new DownloadBlockRequest { FileContinuationToken = token, Offset = offset, BlockLength = length };
            static OrganizationRequest Thumbnail(EntityReference target, string column) =>
                new RetrieveRequest { Target = target, ColumnSet = new ColumnSet(column) };

            // ---- the arrangements (as the administrator, or as the service given) -------------------------------------------------
            Func<Run, Task> NewRow(string table = Files) => r => r.NewRowAsync(table);
            Func<Run, Task> WithFile(string table = Files, string fileName = "file.txt", byte[]? bytes = null) => async r =>
            {
                var row = await r.NewRowAsync(table);
                await Probe.UploadAsync(kit, table, row.Id, Doc, fileName, "text/plain", bytes ?? Small);
            };
            Func<Run, Task> WithImage(byte[] image) => async r =>
            {
                var row = await r.NewRowAsync(Files);
                await Probe.ImageAsync(kit, row.Id, image);
            };
            async Task<string> StartUploadAsync(OrganizationService service, EntityReference target, string column) =>
                (string)(await service.ExecuteAsync(InitUpload(target, column, "arranged.txt"))).Results["FileContinuationToken"];
            Func<Run, Task> UploadStarted(string table = Files, string column = Doc, OrganizationService? service = null) => async r =>
            {
                await r.NewRowAsync(table);
                r.Token = await StartUploadAsync(service ?? kit.Admin, r.Target, column);
            };
            Func<Run, Task> Uploaded(string table = Files, string column = Doc, OrganizationService? service = null, params byte[][] blocks) => async r =>
            {
                await UploadStarted(table, column, service)(r);
                string[] ids = [FirstBlock, SecondBlock];
                for (var i = 0; i < blocks.Length; i++) await (service ?? kit.Admin).ExecuteAsync(Upload(r.Token, blocks[i], ids[i]));
            };
            Func<Run, Task> DownloadStarted(Func<Run, Task> withFile, string column = Doc, OrganizationService? service = null) => async r =>
            {
                await withFile(r);
                r.Token = (string)(await (service ?? kit.Admin).ExecuteAsync(InitDownload(r.Target, column))).Results["FileContinuationToken"];
            };

            // ---- contexts --------------------------------------------------------------------------------------------------------
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, Probe.DumpType);
            types.Add(dumpType);
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, w.Endpoint)
            {
                ["name"] = "f6c2 door hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6c2-d00r",
            });
            var contextSteps = new List<Guid>();
            var uploadBlockDumps = new List<Guid>();
            foreach (var message in Probe.Messages)
            {
                foreach (var stage in new[] { 10, 20, 40 })
                {
                    contextSteps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, stage, rank: 1, config: TestEntities.PipeLog2));
                    if (message == "UploadBlock") uploadBlockDumps.Add(contextSteps[^1]);
                }
                contextSteps.Add(await WebApiActionProbeTests.WebhookStepAsync(kit, w.Endpoint, message, 3));
                contextSteps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, 40, mode: 1, rank: 5, config: TestEntities.PipeLog2));
            }
            foreach (var stage in new[] { 10, 20, 40 })
                contextSteps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, "Retrieve", Files, stage, rank: 1, config: TestEntities.PipeLog2));
            contextSteps.Add(await WebApiBulkProbeTests.WebhookStepAsync(kit, w.Endpoint, "Retrieve", Files, 3));
            contextSteps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, "Retrieve", Files, 40, mode: 1, rank: 5, config: TestEntities.PipeLog2));
            steps.AddRange(contextSteps);
            registry.Invalidate();
            await CompareAsync(kit, w, "contexts", [
                new("InitializeFileBlocksUpload of a file", r => InitUpload(r.Target, Doc, "one.txt"), false, NewRow()),
                new("InitializeFileBlocksUpload of an image", r => InitUpload(r.Target, Pic, "image.png"), false, NewRow()),
                new("InitializeFileBlocksUpload of a file of a new_f4elastic row", r => InitUpload(r.Target, Doc, "elastic.txt"), false, NewRow(Elastic)),
                new("UploadBlock of 600 bytes", r => Upload(r.Token, Small), false, UploadStarted()),
                new("UploadBlock of the first chunk (300 bytes)", r => Upload(r.Token, Small[..300]), false, UploadStarted()),
                new("UploadBlock of a new_f4elastic row", r => Upload(r.Token, Small), false, UploadStarted(Elastic)),
                new("CommitFileBlocksUpload of no block (an empty file)", r => Commit(r.Token, [], "empty.txt", "text/plain"), false, UploadStarted()),
                new("CommitFileBlocksUpload of one block", r => Commit(r.Token, [FirstBlock], "one.txt", "text/plain"), false,
                    Uploaded(blocks: [Small])),
                new("CommitFileBlocksUpload of two blocks, in offset order", r => Commit(r.Token, [FirstBlock, SecondBlock], "chunked.txt", "text/plain"),
                    false, Uploaded(blocks: [Small[..300], Small[300..]])),
                new("CommitFileBlocksUpload of an image", r => Commit(r.Token, [FirstBlock], "image.png", "image/png"), false,
                    Uploaded(Files, Pic, blocks: [Probe.Png])),
                new("CommitFileBlocksUpload of a new_f4elastic row", r => Commit(r.Token, [FirstBlock], "elastic.txt", "text/plain"), false,
                    Uploaded(Elastic, blocks: [Small])),
                new("InitializeFileBlocksDownload of a file", r => InitDownload(r.Target, Doc), false, WithFile()),
                new("InitializeFileBlocksDownload of an image (size=full)", r => InitDownload(r.Target, Pic), false, WithImage(Probe.Png)),
                new("InitializeFileBlocksDownload of a file of a new_f4elastic row", r => InitDownload(r.Target, Doc), false, WithFile(Elastic)),
                new("DownloadBlock of the whole file", r => DownloadBlock(r.Token, 0, 600), false, DownloadStarted(WithFile())),
                new("DownloadBlock, Range: bytes=100-199", r => DownloadBlock(r.Token, 100, 100), false, DownloadStarted(WithFile())),
                new("DownloadBlock, Range: bytes=500-", r => DownloadBlock(r.Token, 500, 100), false, DownloadStarted(WithFile())),
                new("DownloadBlock of an image", r => DownloadBlock(r.Token, 0, Probe.Png.Length), false, DownloadStarted(WithImage(Probe.Png), Pic)),
                new("DownloadBlock of a new_f4elastic row", r => DownloadBlock(r.Token, 0, 600), false, DownloadStarted(WithFile(Elastic))),
                new("Retrieve of the thumbnail (PNG)", r => Thumbnail(r.Target, Pic), false, WithImage(Probe.Png), Thumbnail: true),
                new("Retrieve of the thumbnail of a row without an image", r => Thumbnail(r.Target, Pic), false, NewRow(), Thumbnail: true),
                // No case runs a Retrieve step on a new_f4elastic row: the elastic test table has no image column, so there is no thumbnail to read.
            ], differences, receiver);

            // ---- faults (the steps of contexts stay registered) ------------------------------------------------------------------
            var faults = new List<FileCase>();
            foreach (var who in new[] { Who.Member, Who.Other, Who.NonMember })
            {
                var prefix = who switch
                {
                    Who.Member => "a member with the privileges: ",
                    Who.Other => "a member without the privileges: ",
                    _ => "the non-member: ",
                };
                var refused = who != Who.Member;
                // The caller's own token: the member opens it; the others cannot, so theirs is the administrator's.
                var own = who == Who.Member ? member : null;
                FileCase Case(string name, Func<Run, OrganizationRequest> sdk, bool fails, Func<Run, Task>? arrange = null, bool thumbnail = false) =>
                    new(prefix + name, sdk, fails || refused, arrange, who, thumbnail);
                faults.AddRange([
                    Case("InitializeFileBlocksUpload", r => InitUpload(r.Target, Doc, "member.txt"), false, NewRow()),
                    Case("InitializeFileBlocksUpload, a row that does not exist", r => InitUpload(new EntityReference(Files, r.Missing("missing row")), Doc, "member.txt"), true),
                    Case("InitializeFileBlocksUpload, a column that is not a file", r => InitUpload(r.Target, Text, "member.txt"), true, NewRow()),
                    Case("InitializeFileBlocksUpload, a column that does not exist", r => InitUpload(r.Target, Unknown, "member.txt"), true, NewRow()),
                    Case("InitializeFileBlocksUpload, a table that does not exist", r => InitUpload(new EntityReference(Unknown, r.Missing("missing row")), Doc, "member.txt"), true),
                    Case("InitializeFileBlocksUpload without FileName", r => InitUpload(r.Target, Doc, null), true, NewRow()),
                    Case("UploadBlock", r => Upload(r.Token, Small), false, UploadStarted(service: own)),
                    Case("UploadBlock, a token of another user", r => Upload(r.Token, Small), true, UploadStarted()),
                    Case("UploadBlock, a malformed token", _ => Upload("f6c2", Small), true),
                    Case("UploadBlock without BlockId", r => Upload(r.Token, Small, null), true, UploadStarted(service: own)),
                    Case("CommitFileBlocksUpload", r => Commit(r.Token, [FirstBlock], "member.txt", "text/plain"), false, Uploaded(service: own, blocks: [Small])),
                    Case("CommitFileBlocksUpload, a block never uploaded", r => Commit(r.Token, [FirstBlock, SecondBlock], "member.txt", "text/plain"), true,
                        Uploaded(service: own, blocks: [Small])),
                    Case("InitializeFileBlocksDownload", r => InitDownload(r.Target, Doc), false, WithFile()),
                    Case("InitializeFileBlocksDownload, an empty column", r => InitDownload(r.Target, Doc), true, NewRow()),
                    Case("InitializeFileBlocksDownload, a row that does not exist", r => InitDownload(new EntityReference(Files, r.Missing("missing row")), Doc), true),
                    Case("InitializeFileBlocksDownload, a column that is not a file", r => InitDownload(r.Target, Text), true, WithFile()),
                    Case("DownloadBlock", r => DownloadBlock(r.Token, 0, 600), false, DownloadStarted(WithFile(), service: own)),
                    Case("DownloadBlock, an offset past the end", r => DownloadBlock(r.Token, 700, 100), true, DownloadStarted(WithFile(), service: own)),
                    Case("DownloadBlock, a malformed token", _ => DownloadBlock("f6c2", 0, 600), true),
                    Case("Retrieve of the thumbnail", r => Thumbnail(r.Target, Pic), false, WithImage(Probe.Png), true),
                    Case("Retrieve of the thumbnail, a row that does not exist", r => Thumbnail(new EntityReference(Files, r.Missing("missing row")), Pic), true, null, true),
                    Case("Retrieve of the thumbnail, a column that does not exist", r => Thumbnail(r.Target, Unknown), true, WithImage(Probe.Png), true),
                ]);
            }
            // Each in an open change set (rolled back), then while the organization is locked for a migration, as the administrator; the
            // tokens are opened before, outside the change set.
            foreach (var who in new[] { Who.ChangeSet, Who.Locked })
            {
                var prefix = who == Who.ChangeSet ? "a change set: " : "locked: ";
                var locked = who == Who.Locked;
                faults.AddRange([
                    new(prefix + "InitializeFileBlocksUpload", r => InitUpload(r.Target, Doc, "service.txt"), locked, NewRow(), who),
                    new(prefix + "UploadBlock", r => Upload(r.Token, Small), locked, UploadStarted(), who),
                    new(prefix + "CommitFileBlocksUpload", r => Commit(r.Token, [FirstBlock], "service.txt", "text/plain"), locked, Uploaded(blocks: [Small]), who),
                    new(prefix + "InitializeFileBlocksDownload", r => InitDownload(r.Target, Doc), locked, WithFile(), who),
                    new(prefix + "DownloadBlock", r => DownloadBlock(r.Token, 0, 600), locked, DownloadStarted(WithFile()), who),
                    new(prefix + "Retrieve of the thumbnail", r => Thumbnail(r.Target, Pic), false, WithImage(Probe.Png), who, true),
                ]);
            }
            faults.AddRange([
                new("a change set: InitializeFileBlocksUpload of a new_f4elastic row", r => InitUpload(r.Target, Doc, "service.txt"), true, NewRow(Elastic), Who.ChangeSet),
                new("a change set: InitializeFileBlocksDownload of a new_f4elastic row", r => InitDownload(r.Target, Doc), true, WithFile(Elastic), Who.ChangeSet),
            ]);
            await CompareAsync(kit, w, "faults", faults, differences, receiver);

            // A dump of a 4 MB block is longer than the 100,000 characters pb_data takes: the synchronous ContextDumpPlugin steps on
            // UploadBlock are removed for these cases; the webhook and asynchronous steps stay.
            await ForgetRegistrationsAsync(kit, uploadBlockDumps, []);
            steps.RemoveAll(uploadBlockDumps.Contains);
            contextSteps.RemoveAll(uploadBlockDumps.Contains);
            await CompareAsync(kit, w, "contexts", [
                new("UploadBlock of a full block (4,194,304 bytes) of a new_f4elastic row", r => Upload(r.Token, FullBlock), false, UploadStarted(Elastic)),
                new("CommitFileBlocksUpload of two blocks (4,194,305 bytes) of a new_f4elastic row",
                    r => Commit(r.Token, [FirstBlock, SecondBlock], "two.bin", "application/octet-stream"), false, Uploaded(Elastic, blocks: [FullBlock, [5]])),
            ], differences, receiver);
            await ForgetRegistrationsAsync(kit, contextSteps, []);
            steps.RemoveAll(contextSteps.Contains);

            // ---- steps -----------------------------------------------------------------------------------------------------------
            var bridgeType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, Probe.BridgeType);
            var editorType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, Probe.EditorType);
            types.AddRange([bridgeType, editorType]);
            Func<Run, Task> WithStep(Func<Run, Task> arrange, Guid type, string message, string? table, int stage, string config) => async r =>
            {
                await arrange(r);
                r.Steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, type, message, table, stage, rank: 1, config: config));
                r.Steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, table, 40, rank: 2, config: TestEntities.PipeLog2));
            };
            var replaced = Convert.ToBase64String(Encoding.ASCII.GetBytes("f6c2 replaced data"));
            await CompareAsync(kit, w, "steps", [
                new("input|FileName at 20: InitializeFileBlocksUpload", r => InitUpload(r.Target, Doc, "sent.txt"), false,
                    WithStep(NewRow(), bridgeType, "InitializeFileBlocksUpload", null, 20, "input|FileName=string:f6c2 replaced.txt")),
                new("input|BlockData at 20: UploadBlock", r => Upload(r.Token, Small), false,
                    WithStep(UploadStarted(), bridgeType, "UploadBlock", null, 20, "input|BlockData=bytes:" + replaced)),
                new("input|MimeType at 20: CommitFileBlocksUpload", r => Commit(r.Token, [FirstBlock], "sent.txt", "text/plain"), false,
                    WithStep(Uploaded(blocks: [Small]), bridgeType, "CommitFileBlocksUpload", null, 20, "input|MimeType=string:application/x-f6c2-replaced")),
                new("input|BlockLength=long:100 at 20: DownloadBlock", r => DownloadBlock(r.Token, 0, 600), false,
                    WithStep(DownloadStarted(WithFile()), bridgeType, "DownloadBlock", null, 20, "input|BlockLength=long:100")),
                new("output|FileContinuationToken at 40: InitializeFileBlocksUpload", r => InitUpload(r.Target, Doc, "sent.txt"), false,
                    WithStep(NewRow(), bridgeType, "InitializeFileBlocksUpload", null, 40, "output|FileContinuationToken=string:f6c2-replaced-token")),
                new("output|FileSizeInBytes at 40: CommitFileBlocksUpload", r => Commit(r.Token, [FirstBlock], "sent.txt", "text/plain"), false,
                    WithStep(Uploaded(blocks: [Small]), bridgeType, "CommitFileBlocksUpload", null, 40, "output|FileSizeInBytes=long:100")),
                new("output|FileName at 40: InitializeFileBlocksDownload", r => InitDownload(r.Target, Doc), false,
                    WithStep(WithFile(), bridgeType, "InitializeFileBlocksDownload", null, 40, "output|FileName=string:f6c2 replaced é.txt")),
                new("output|FileName=null at 40: InitializeFileBlocksDownload", r => InitDownload(r.Target, Doc), false,
                    WithStep(WithFile(), bridgeType, "InitializeFileBlocksDownload", null, 40, "output|FileName=null:")),
                new("output|FileSizeInBytes at 40: InitializeFileBlocksDownload", r => InitDownload(r.Target, Doc), false,
                    WithStep(WithFile(), bridgeType, "InitializeFileBlocksDownload", null, 40, "output|FileSizeInBytes=long:100")),
                new("output|Data at 40: DownloadBlock", r => DownloadBlock(r.Token, 0, 600), false,
                    WithStep(DownloadStarted(WithFile()), bridgeType, "DownloadBlock", null, 40, "output|Data=bytes:" + replaced)),
                new("OutputEditorPlugin new_pic at 40: Retrieve of the thumbnail", r => Thumbnail(r.Target, Pic), false,
                    WithStep(WithImage(Probe.Png), editorType, "Retrieve", Files, 40, $"{Pic}=f6c2 replaced value"), Thumbnail: true),
                new("OutputEditorPlugin replace at 40: Retrieve of the thumbnail", r => Thumbnail(r.Target, Pic), false,
                    WithStep(WithImage(Probe.Png), editorType, "Retrieve", Files, 40, "replace:f6c2marker"), Thumbnail: true),
            ], differences);

            // ---- answers ---------------------------------------------------------------------------------------------------------
            Func<Run, Task> WithoutFullImage(byte[] image) => async r =>
            {
                var row = await r.NewRowAsync(Files);
                await Probe.ImageWithoutFullAsync(kit, row.Id, image);
            };
            await CompareAsync(kit, w, "answers", [
                new("InitializeFileBlocksDownload of an empty file", r => InitDownload(r.Target, Doc), false, WithFile(fileName: "empty.txt", bytes: [])),
                new("InitializeFileBlocksDownload of a file with a non-ASCII name", r => InitDownload(r.Target, Doc), false, WithFile(fileName: "fichier é.txt")),
                new("InitializeFileBlocksDownload of a JPEG", r => InitDownload(r.Target, Pic), false, WithImage(Probe.Jpeg)),
                new("DownloadBlock of a JPEG", r => DownloadBlock(r.Token, 0, Probe.Jpeg.Length), false, DownloadStarted(WithImage(Probe.Jpeg), Pic)),
                new("InitializeFileBlocksDownload of an image without a full image", r => InitDownload(r.Target, Pic), true, WithoutFullImage(Probe.Png)),
                new("Retrieve of the thumbnail (JPEG)", r => Thumbnail(r.Target, Pic), false, WithImage(Probe.Jpeg), Thumbnail: true),
                new("Retrieve of the thumbnail of an image without a full image", r => Thumbnail(r.Target, Pic), false, WithoutFullImage(Probe.Png), Thumbnail: true),
            ], differences);
        }
        finally
        {
            options.WebhookAllowAnyPort = allowAnyPort;
            await CleanAsync();
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{nameof(Door_answers_like_the_sdk_edge_for_files)}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));
        differences.ToString().Should().BeEmpty("the model door answers as the SDK edge for the five file block messages and the thumbnail's Retrieve");
    }

    // ==== File_names_pass_the_door_filter ===========================================================================================

    /// <summary>
    /// Each of the five names, as a request with no parameter, answers through the door what <c>ExecuteAsync(OrganizationRequest)</c>
    /// answers (the same fault type, code, status and text), never the door's <see cref="NotSupportedException"/>; each name with its
    /// first letter lowercased, and <c>deleteFile</c>, are refused by the door with that exception, its text unchanged (names compared
    /// ordinal). The door takes DeleteFile since S.2f6c5a, so its other casing is the name pinned as refused (S.2f6c5a, Decision 8).
    /// </summary>
    [Fact]
    public async Task File_names_pass_the_door_filter()
    {
        await using var kit = await Probe.StartAsync(fx);
        var service = TestServices.NewOrganizationService(kit.Services, fx.AdminObjectId);
        foreach (var name in Probe.Messages)
        {
            var sdk = await OutcomeAsync(async () => (await service.ExecuteAsync(new OrganizationRequest(name))).ToModel());
            var door = await OutcomeAsync(() => service.ExecuteAsync(new ModelRequest { Name = name }));
            door.Should().NotStartWith(nameof(NotSupportedException), name);
            door.Should().Be(sdk, name);
        }
        foreach (var name in Probe.Messages.Select(n => char.ToLowerInvariant(n[0]) + n[1..]).Append("deleteFile"))
        {
            var call = () => service.ExecuteAsync(new ModelRequest { Name = name });
            (await call.Should().ThrowExactlyAsync<NotSupportedException>(name)).Which.Message.Should()
                .Be($"The model door of the organization service does not take '{name}' yet: use the SDK member.");
        }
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
