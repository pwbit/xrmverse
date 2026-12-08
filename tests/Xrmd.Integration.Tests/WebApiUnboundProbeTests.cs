using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Files;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c5a: the probes of fourteen Web API operations of <see cref="Xrmd.WebApi.ActionController"/> (the five file block actions
/// <c>POST InitializeFileBlocksUpload</c>, <c>UploadBlock</c>, <c>CommitFileBlocksUpload</c>, <c>InitializeFileBlocksDownload</c>,
/// <c>DownloadBlock</c>; <c>POST DeleteFile</c>, <c>POST GetTrackingTokenEmail</c>, <c>GET RetrieveExchangeRate(…)</c>,
/// <c>GET RetrieveFormattedImportJobResults(…)</c>, <c>POST CloneAsPatch</c>, <c>POST CloneAsSolution</c>, <c>POST SetAutoNumberSeed</c>,
/// <c>GET GetAutoNumberSeed(…)</c>, <c>GET GetNextAutoNumberValue(…)</c>) and of the same messages through the organization service's SDK
/// member, written on the code before those routes send their requests through the organization service's model door; the later tasks
/// keep them green with the goldens unchanged (S.2f6c5a, Decision 10). Each probe writes, per case, the request (method, path, the headers
/// that matter) and the answer (status, the headers the route sets, the body), then what the case reads behind it (the context dumps of a
/// step, the webhook bodies, the queued jobs, the file rows, the stored sequence), to its own file under
/// <c>tests/fixtures/webapi-unbound-golden/</c> (<see cref="CoreDump.AssertGolden"/>: written once, never rewritten). Every test runs on the
/// shared organization with a table of its own (<c>new_f6c5aseed</c>, made once if missing and kept), and every row, file, user, role,
/// currency, import job, queued job, step, plug-in type and service endpoint a probe makes has a fixed id (or is read back by the id the
/// server gave it) and is removed by its id.
/// </summary>
[Collection("xrmd")]
public sealed class WebApiUnboundProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "webapi-unbound-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Ns = "Microsoft.Dynamics.CRM";
    private const string DumpType = WebApiAccessAuditProbeTests.DumpType;
    private const string Json = "application/json";
    private const string Ieee754 = "application/json; IEEE754Compatible=true";

    /// <summary>The probe's table: user-owned, a file, an image, an autonumber text, a plain text, a memo and a whole number column.</summary>
    internal const string Table = "new_f6c5aseed", TableId = Table + "id";

    internal const string Doc = "new_doc", Pic = "new_pic", Code = "new_code", Text = "new_text", Memo = "new_memo", Whole = "new_whole";

    /// <summary>The <c>AutoNumberFormat</c> of <see cref="Code"/>.</summary>
    internal const string CodeFormat = "F6C5A-{SEQNUM:5}";

    /// <summary>The ISO code of the probe's currency (one no other test uses).</summary>
    internal const string CurrencyCode = "QFX";

    /// <summary>The fourteen messages, in the order of the plan.</summary>
    internal static readonly string[] Messages =
    [
        "InitializeFileBlocksUpload", "UploadBlock", "CommitFileBlocksUpload", "InitializeFileBlocksDownload", "DownloadBlock", "DeleteFile",
        "SetAutoNumberSeed", "GetAutoNumberSeed", "GetNextAutoNumberValue", "RetrieveFormattedImportJobResults", "RetrieveExchangeRate",
        "GetTrackingTokenEmail", "CloneAsPatch", "CloneAsSolution",
    ];

    /// <summary>The import log of a job with results (two components, one failed).</summary>
    internal const string Log = "<importexportxml><entities><entity LocalizedName=\"f6c5a table\" id=\"new_f6c5atable\">"
                                + "<result result=\"success\" errorcode=\"0\" errortext=\"\" datetime=\"12:00:00.00\" /></entity></entities>"
                                + "<optionsets><optionset LocalizedName=\"f6c5a choice\" id=\"new_f6c5achoice\">"
                                + "<result result=\"failure\" errorcode=\"0x80040203\" errortext=\"f6c5a &amp; &lt;error&gt;\" datetime=\"12:00:01.50\" />"
                                + "</optionset></optionsets></importexportxml>";

    private static readonly SemaphoreSlim TableLock = new(1, 1);

    // ==== ids =======================================================================================================================

    /// <summary>A fixed id: <c>d0d0d0d0-0000-4000-8000-000f6c5a{n:D4}</c> (contexts 0 to 499, answers 500 to 1499, faults 1500 to 2999).</summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-000f6c5a{n:D4}"));

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    private static string InList(IEnumerable<Guid> ids)
    {
        var list = ids.Select(i => "'" + i.ToString("D") + "'").ToList();
        return list.Count == 0 ? "NULL" : string.Join(", ", list);
    }

    private static string Q(string text) => Uri.EscapeDataString(text);

    /// <summary>The bytes of a file of the cases (600 bytes, under the 1 KB of <see cref="Doc"/>).</summary>
    internal static readonly byte[] Small = [.. Enumerable.Range(0, 600).Select(i => (byte)(i * 7 + 11))];

    /// <summary>The PNG of the image cases (<see cref="RowKit.ImageBytes"/>).</summary>
    internal static byte[] Png => RowKit.ImageBytes;

    /// <summary>The block id of the cases (base64 of <c>f6c5a-block</c>).</summary>
    internal const string BlockId = "ZjZjNWEtYmxvY2s=";

    // ==== the table =================================================================================================================

    /// <summary>
    /// <see cref="Table"/> (user-owned, primary name <c>new_name</c>), with <see cref="Doc"/> (file, 1 KB), <see cref="Pic"/> (image, the
    /// primary image, full image kept), <see cref="Code"/> (text with <see cref="CodeFormat"/>), <see cref="Text"/> (text without a format),
    /// <see cref="Memo"/> (multiline text) and <see cref="Whole"/> (whole number); made once if missing and kept.
    /// </summary>
    internal static async Task EnsureTableAsync(CoreScenarioKit kit)
    {
        await TableLock.WaitAsync();
        try
        {
            var admin = kit.Admin;
            if (kit.Store.GetTable(Table) is null)
            {
                var entity = TestHelpers.Entity(Table, Table, "F6c5a seed");
                entity.OwnershipType = OwnershipTypes.UserOwned;
                await admin.ExecuteAsync(new CreateEntityRequest
                {
                    Entity = entity,
                    PrimaryAttribute = new StringAttributeMetadata
                    {
                        LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = TestHelpers.Label("Name"),
                        RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                    },
                });
            }
            bool Has(string column) => kit.Store.GetTable(Table)?.Attributes?.Any(a => a.LogicalName == column) == true;
            async Task ColumnAsync(AttributeMetadata column)
            {
                if (!Has(column.LogicalName)) await admin.ExecuteAsync(new CreateAttributeRequest { EntityName = Table, Attribute = column });
            }
            await ColumnAsync(new FileAttributeMetadata { LogicalName = Doc, SchemaName = Doc, DisplayName = TestHelpers.Label("Document"), MaxSizeInKB = 1 });
            await ColumnAsync(new ImageAttributeMetadata
            {
                LogicalName = Pic, SchemaName = Pic, DisplayName = TestHelpers.Label("Picture"), IsPrimaryImage = true, CanStoreFullImage = true, MaxSizeInKB = 64,
            });
            await ColumnAsync(new StringAttributeMetadata
            {
                LogicalName = Code, SchemaName = "new_Code", MaxLength = 100, DisplayName = TestHelpers.Label("Code"), AutoNumberFormat = CodeFormat,
                RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
            });
            await ColumnAsync(new StringAttributeMetadata
            {
                LogicalName = Text, SchemaName = "new_Text", MaxLength = 100, DisplayName = TestHelpers.Label("Text"),
                RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
            });
            await ColumnAsync(new MemoAttributeMetadata
            {
                LogicalName = Memo, SchemaName = "new_Memo", MaxLength = 2000, DisplayName = TestHelpers.Label("Memo"),
                RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
            });
            await ColumnAsync(new IntegerAttributeMetadata
            {
                LogicalName = Whole, SchemaName = "new_Whole", DisplayName = TestHelpers.Label("Whole"), MinValue = -100000, MaxValue = 100000,
            });
        }
        finally
        {
            TableLock.Release();
        }
    }

    /// <summary>The kit on the shared organization with the table made, <c>pb_pipe2log</c> made and the kit's ids named.</summary>
    internal static async Task<CoreScenarioKit> StartAsync(XrmdFixture fx)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTableAsync(kit);
        await kit.EnsurePipeAsync();
        if (await kit.ScalarAsync("SELECT basecurrencyid FROM data.organization") is Guid currency) kit.Name(currency, "base currency");
        kit.Name(NonMember, "non-member object id");
        var tenant = fx.App.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Auth:TenantId"];
        if (Guid.TryParse(tenant, out var tenantId)) kit.Name(tenantId, "tenant");
        foreach (var message in Messages.Append("Retrieve")) kit.Name(SdkMessageCatalog.MessageId(message), "sdkmessage " + message);
        kit.Name(SdkMessageCatalog.FilterId("Retrieve", "importjob"), "sdkmessagefilter Retrieve of importjob");
        return kit;
    }

    /// <summary>The privilege name of <paramref name="verb"/> on <paramref name="table"/> (<c>prv{verb}{SchemaName}</c>).</summary>
    internal static string Privilege(CoreScenarioKit kit, string verb, string table) => "prv" + verb + kit.Store.GetTable(table)!.SchemaName;

    /// <summary>The privileges of the member with the privileges: every right on <see cref="Table"/>, read on the job and currency tables.</summary>
    internal static (string, DepthMask)[] MemberPrivileges(CoreScenarioKit kit) =>
    [
        .. new[] { "Create", "Read", "Write", "Delete", "Append", "AppendTo" }.Select(v => (Privilege(kit, v, Table), DepthMask.Global)),
        (Privilege(kit, "Read", "importjob"), DepthMask.Global), (Privilege(kit, "Read", "transactioncurrency"), DepthMask.Global),
        ("prvWriteAttribute", DepthMask.Global),
    ];

    // ==== the world of a test =======================================================================================================

    /// <summary>
    /// The fixed ids of one test, from <paramref name="first"/> to <paramref name="last"/> (a test that runs past the end of its range
    /// fails), each named by role when it is taken, with the rows, principals, currencies and import jobs the test's cleanup removes by id.
    /// </summary>
    internal sealed class World(CoreScenarioKit kit, int first, int last)
    {
        private readonly int _first = first;
        private int _next = first;

        public List<Guid> Users { get; } = [];
        public List<Guid> Roles { get; } = [];
        public List<Guid> Rows { get; } = [];

        public Guid Take(string role)
        {
            if (_next > last)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Fixed id {_next} is past the end of the test's range ({last})."));
            var id = Fixed(_next++);
            kit.Name(id, role);
            return id;
        }

        /// <summary>A row of <see cref="Table"/> owned by the administrator, through the organization service.</summary>
        public async Task<Guid> RowAsync(string role, Action<Entity>? values = null)
        {
            var id = Take(role);
            Rows.Add(id);
            var row = new Entity(Table, id) { ["new_name"] = "f6c5a " + role };
            values?.Invoke(row);
            await kit.Admin.CreateAsync(row);
            return id;
        }

        /// <summary>A row with a file in <see cref="Doc"/> (uploaded through the SDK member), its file id named <c>file of {role}</c>.</summary>
        public async Task<(Guid Row, Guid File)> FileRowAsync(string role)
        {
            var row = await RowAsync(role);
            await UploadAsync(kit, row, Doc, "f6c5a.txt", "text/plain", Small);
            return (row, await FileIdAsync(kit, row, Doc, "file of " + role));
        }

        /// <summary>A row with an image in <see cref="Pic"/>, its file id named <c>image of {role}</c>.</summary>
        public async Task<(Guid Row, Guid File)> ImageRowAsync(string role)
        {
            var row = await RowAsync(role);
            await kit.Admin.UpdateAsync(new Entity(Table, row) { [Pic] = Png });
            return (row, await FileIdAsync(kit, row, Pic, "image of " + role));
        }

        /// <summary>A user with a role of its own holding <paramref name="privileges"/> (none: no role).</summary>
        public async Task<(Guid Id, Guid ObjectId)> UserAsync(string role, string name, params (string, DepthMask)[] privileges)
        {
            var id = Take(role);
            var oid = Take(role + " object id");
            Users.Add(id);
            await WebApiRelationProbeTests.UserAsync(kit, id, oid, name);
            if (privileges.Length > 0)
            {
                var roleId = Take(role + " role");
                Roles.Add(roleId);
                await WebApiRelationProbeTests.RoleAsync(kit, roleId, name + " role", privileges);
                await SecurityTestHelper.AssignRoleAsync(kit.ConnectionString, kit.Cache, id, roleId, false);
            }
            return (id, oid);
        }

        /// <summary>The probe's currency (<see cref="CurrencyCode"/>, rate 1.25, precision 2), with a fixed id.</summary>
        public async Task<Guid> CurrencyAsync(string role)
        {
            var id = Take(role);
            await kit.Admin.CreateAsync(new Entity(CurrencySchema.Table, id)
            {
                ["currencyname"] = "f6c5a currency", [CurrencySchema.IsoCode] = CurrencyCode, [CurrencySchema.Symbol] = "Q$",
                [CurrencySchema.Precision] = 2, [CurrencySchema.CurrencyType] = new OptionSetValue(1), [CurrencySchema.ExchangeRate] = 1.25m,
            });
            return id;
        }

        /// <summary>An <c>importjob</c> with <paramref name="data"/>, written through the core as the solution import writes it (as <see cref="Caller.Internal"/>).</summary>
        public async Task<Guid> ImportJobAsync(string role, string? data)
        {
            var id = Take(role);
            using var scope = kit.Services.CreateScope();
            var core = scope.ServiceProvider.GetRequiredService<CoreOperations>();
            var job = new Entity("importjob", id) { ["name"] = "f6c5a " + role, ["solutionname"] = "f6c5a", ["progress"] = 100d };
            if (data is not null) job["data"] = data;
            await TestEntities.InSessionAsync(kit.ConnectionString, s => core.ExecuteCoreAsync(new CreateRequest { Target = job }, Caller.Internal, s, default));
            return id;
        }

        /// <summary>Removes what a run that was stopped may have left in the test's fixed-id range, each kind in a step of its own.</summary>
        public Task ForgetRangeAsync()
        {
            var all = Enumerable.Range(_first, last - _first + 1).Select(Fixed).ToList();
            return ForgetIdsAsync(all, all, all, all);
        }

        /// <summary>Removes the world's rows (with their files), currencies, import jobs and principals by id, each in a step of its own.</summary>
        public Task ForgetAsync()
        {
            var taken = Enumerable.Range(_first, _next - _first).Select(Fixed).ToList();
            return ForgetIdsAsync(taken, Rows, Users, Roles);
        }

        private Task ForgetIdsAsync(List<Guid> ids, IReadOnlyCollection<Guid> rows, IReadOnlyCollection<Guid> users, IReadOnlyCollection<Guid> roles) =>
            StepsAsync(
                () => ForgetRowsAsync(kit, rows.ToList()),
                () => kit.ExecAsync($"DELETE FROM data.importjob WHERE importjobid IN ({InList(ids)})"),
                () => kit.ExecAsync($"DELETE FROM data.{CurrencySchema.Table} WHERE {CurrencySchema.Table}id IN ({InList(ids)})"),
                () => WebApiRelationProbeTests.ForgetPrincipalsAsync(kit, users, roles, []));
    }

    // ==== the files =================================================================================================================

    private static IFileStore Blobs(CoreScenarioKit kit) => kit.Services.GetRequiredService<IFileStore>();

    private static string Database(CoreScenarioKit kit) => TestProvider.DatabaseOf(kit.ConnectionString);

    private static string BlobKey(CoreScenarioKit kit, Guid file) => $"{Database(kit)}/{file:D}";

    private static string StagingPrefix(CoreScenarioKit kit) => $"{Database(kit)}/_upload/";

    /// <summary>InitializeFileBlocksUpload, one UploadBlock and CommitFileBlocksUpload, through the SDK member, as the administrator.</summary>
    internal static async Task UploadAsync(CoreScenarioKit kit, Guid row, string column, string fileName, string mimeType, byte[] bytes)
    {
        var token = ((InitializeFileBlocksUploadResponse)await kit.Admin.ExecuteAsync(new InitializeFileBlocksUploadRequest
        {
            Target = new EntityReference(Table, row), FileAttributeName = column, FileName = fileName,
        })).FileContinuationToken;
        await kit.Admin.ExecuteAsync(new UploadBlockRequest { FileContinuationToken = token, BlockId = BlockId, BlockData = bytes });
        await kit.Admin.ExecuteAsync(new CommitFileBlocksUploadRequest { FileContinuationToken = token, BlockList = [BlockId], FileName = fileName, MimeType = mimeType });
    }

    /// <summary>The <c>fileattachment</c> id of <paramref name="column"/> of <paramref name="row"/>, named <paramref name="name"/>.</summary>
    internal static async Task<Guid> FileIdAsync(CoreScenarioKit kit, Guid row, string column, string name)
    {
        var rows = await TestSql.RowsAsync(kit.ConnectionString,
            "SELECT fileattachmentid FROM data.fileattachment WHERE objectid = @id AND regardingfieldname = @c", ("@id", row), ("@c", column));
        rows.Should().HaveCount(1, "the row {0} has one file in {1}", row, column);
        var id = (Guid)rows[0][0]!;
        kit.Name(id, name);
        return id;
    }

    /// <summary>
    /// Deletes the rows of <paramref name="ids"/>: their upload and download sessions, the rows through the service, their
    /// <c>fileattachment</c> rows left, the blobs of those files and the staging folders keyed by the rows.
    /// </summary>
    private static async Task ForgetRowsAsync(CoreScenarioKit kit, List<Guid> ids)
    {
        if (ids.Count == 0) return;
        var inList = InList(ids);
        var files = (await TestSql.RowsAsync(kit.ConnectionString,
            $"SELECT fileattachmentid FROM data.fileattachment WHERE objectid IN ({inList})")).Select(r => (Guid)r[0]!).ToList();
        await StepsAsync(
            () => kit.ExecAsync($"DELETE FROM meta.filesession WHERE record_id IN ({inList})"),
            async () =>
            {
                foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {TableId} FROM data.{Table} WHERE {TableId} IN ({inList})"))
                    await kit.Admin.DeleteAsync(Table, (Guid)row[0]!);
            },
            () => kit.ExecAsync($"DELETE FROM data.fileattachment WHERE objectid IN ({inList})"),
            () => kit.Fx.DrainFileDeletionsAsync(),
            async () =>
            {
                foreach (var file in files) await Blobs(kit).DeleteAsync(BlobKey(kit, file), default);
            },
            async () =>
            {
                foreach (var id in ids) await Blobs(kit).DeletePrefixAsync($"{StagingPrefix(kit)}{id:D}/", default);
            });
    }

    /// <summary>The staging folders (one per upload session) the file store holds.</summary>
    internal static async Task<HashSet<string>> StagingAsync(CoreScenarioKit kit)
    {
        var folders = new HashSet<string>(StringComparer.Ordinal);
        var prefix = StagingPrefix(kit);
        await foreach (var key in Blobs(kit).ListAsync(prefix, default)) folders.Add(key[prefix.Length..].Split('/')[0]);
        return folders;
    }

    /// <summary>Deletes the staging folders not in <paramref name="before"/> (the sessions the test opened).</summary>
    internal static async Task ForgetStagingAsync(CoreScenarioKit kit, HashSet<string> before)
    {
        foreach (var folder in await StagingAsync(kit))
            if (!before.Contains(folder)) await Blobs(kit).DeletePrefixAsync($"{StagingPrefix(kit)}{folder}/", default);
    }

    /// <summary>
    /// What a file case reads behind it: the row's file columns (<see cref="Doc"/>, its name, <see cref="Pic"/>'s id), its
    /// <c>fileattachment</c> rows (column, file name, MIME type, size) and its sessions (kind, column, file name, staged blocks).
    /// </summary>
    internal static async Task<string> FilesOfAsync(CoreScenarioKit kit, Guid row)
    {
        var text = new StringBuilder("  stored:\n");
        foreach (var r in await TestSql.RowsAsync(kit.ConnectionString,
                     $"SELECT {Doc}, {Doc}_name, {Pic}id FROM data.{Table} WHERE {TableId} = @id", ("@id", row)))
            text.Append("    ").Append(Doc).Append(": ").Append(Cell(r[0])).Append(", ").Append(Doc).Append("_name: ").Append(Cell(r[1]))
                .Append(", ").Append(Pic).Append("id: ").Append(Cell(r[2])).Append('\n');
        var files = await TestSql.RowsAsync(kit.ConnectionString,
            "SELECT regardingfieldname, filename, mimetype, filesizeinbytes, fileattachmentid FROM data.fileattachment WHERE objectid = @id ORDER BY regardingfieldname, filename",
            ("@id", row));
        text.Append("    fileattachment rows: ").Append(I(files.Count)).Append('\n');
        foreach (var f in files)
            text.Append("      ").Append(Cell(f[0])).Append(", ").Append(Cell(f[1])).Append(", ").Append(Cell(f[2])).Append(", ").Append(Cell(f[3]))
                .Append(", ").Append(Cell(f[4])).Append('\n');
        var sessions = (await TestSql.RowsAsync(kit.ConnectionString,
                "SELECT kind, attribute_logical_name, file_name, block_ids FROM meta.filesession WHERE record_id = @id", ("@id", row)))
            .Select(r =>
            {
                var blocks = r[3] is string json && json.Length > 0 ? JsonNode.Parse(json) is JsonArray array ? array.Count : -1 : 0;
                return $"      session: {Cell(r[0])}, {Cell(r[1])}, file name {Cell(r[2])}, {I(blocks)} block(s)\n";
            }).Order(StringComparer.Ordinal).ToList();
        text.Append("    sessions: ").Append(I(sessions.Count)).Append('\n');
        foreach (var line in sessions) text.Append(line);
        return text.ToString();
    }

    private static string Cell(object? value) => value switch
    {
        null or DBNull => "null",
        string s => CoreDump.Quote(s),
        Guid g => g.ToString("D"),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    // ==== the autonumber sequence ===================================================================================================

    /// <summary>The stored sequence of <see cref="Code"/>: its seed and the value the next Create takes, read in SQL.</summary>
    internal static async Task<string> SequenceAsync(CoreScenarioKit kit)
    {
        var column = kit.Store.GetTable(Table)!.Attributes!.First(a => a.LogicalName == Code);
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        var dialect = SqlDialects.For(conn);
        await using var cmd = TestSql.Command(conn, AutoNumberSequences.ReadSql(column, dialect));
        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? "  sequence: seed " + I(reader.GetInt64(0)) + ", next " + I(reader.GetInt64(1)) + "\n"
            : "  sequence: none\n";
    }

    /// <summary>The sequence of <see cref="Code"/> restarted at <paramref name="seed"/>, through the SDK member as the administrator.</summary>
    private static Task RestartAsync(CoreScenarioKit kit, long seed) =>
        kit.Admin.ExecuteAsync(new SetAutoNumberSeedRequest { EntityName = Table, AttributeName = Code, Value = seed });

    // ==== shared pieces =============================================================================================================

    /// <summary>
    /// The golden text: the normalisation of <see cref="WebApiFileProbeTests.Normalize"/> (the base URL, file continuation tokens, byte
    /// values by length and hash, later dates, etags, versions, ids by role).
    /// </summary>
    private string Normalize(CoreScenarioKit kit, string text) => new WebApiFileProbeTests(fx, output).Normalize(kit, text);

    private void Timed(Stopwatch clock, string test) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{test}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));

    /// <summary>A step registration's outcome, the step's id kept for the cleanup.</summary>
    private static async Task RegisterAsync(CoreScenarioKit kit, StringBuilder text, List<Guid> steps, string label, Func<Task<Guid>> register)
    {
        text.Append(label).Append(": ");
        try
        {
            steps.Add(await register());
            text.Append("registered\n");
        }
        catch (Exception ex)
        {
            text.Append(FaultText(Unwrap(ex))).Append('\n');
        }
        kit.Services.GetRequiredService<StepRegistry>().Invalidate();
    }

    /// <summary>A synchronous webhook step at 40 on <paramref name="message"/>, of <paramref name="table"/> or of no table.</summary>
    internal static Task<Guid> WebhookStepAsync(CoreScenarioKit kit, Guid endpoint, string message, string? table, int rank)
    {
        var step = new Entity("sdkmessageprocessingstep")
        {
            ["name"] = $"f6c5a hook {message} {table}",
            ["sdkmessageid"] = new EntityReference("sdkmessage", SdkMessageCatalog.MessageId(message)),
            ["eventhandler"] = new EntityReference(ServiceEndpointSchema.Table, endpoint),
            ["stage"] = new OptionSetValue(40),
            ["mode"] = new OptionSetValue(0),
            ["rank"] = rank,
        };
        if (table is not null) step["sdkmessagefilterid"] = new EntityReference("sdkmessagefilter", SdkMessageCatalog.FilterId(message, table));
        return kit.Admin.CreateAsync(step);
    }

    /// <summary>The entity reference parameter <c>Target</c> of a row of <see cref="Table"/>.</summary>
    private static JsonObject TargetOf(Guid row) => new() { ["@odata.type"] = $"{Ns}.{Table}", [TableId] = row.ToString("D") };

    private static string Body(params (string Name, JsonNode? Value)[] members)
    {
        var body = new JsonObject();
        foreach (var (name, value) in members) body[name] = value;
        return body.ToJsonString();
    }

    private static string InitUploadBody(Guid row, string column = Doc, string fileName = "f6c5a.txt") =>
        Body(("Target", TargetOf(row)), ("FileName", fileName), ("FileAttributeName", column));

    private static string UploadBlockBody(string token, byte[]? bytes = null) =>
        Body(("BlockId", BlockId), ("BlockData", Convert.ToBase64String(bytes ?? Small)), ("FileContinuationToken", token));

    private static string CommitBody(string token, string fileName = "f6c5a.txt") =>
        Body(("FileName", fileName), ("MimeType", "text/plain"), ("BlockList", new JsonArray(BlockId)), ("FileContinuationToken", token));

    private static string InitDownloadBody(Guid row, string column = Doc) => Body(("Target", TargetOf(row)), ("FileAttributeName", column));

    private static string DownloadBlockBody(string token, long offset = 0, long length = 600) =>
        Body(("Offset", offset), ("BlockLength", length), ("FileContinuationToken", token));

    private static string DeleteFileBody(Guid file) => Body(("FileId", file.ToString("D")));

    private static string SeedBody(string entity, string attribute, JsonNode? value) => Body(("EntityName", entity), ("AttributeName", attribute), ("Value", value));

    private static string Rate(string list, string query = "") => $"{Api}RetrieveExchangeRate({list}){query}";

    private static string Results(string list, string query = "") => $"{Api}RetrieveFormattedImportJobResults({list}){query}";

    private static string Seed(string function, string list, string query = "") => $"{Api}{function}({list}){query}";

    /// <summary>The <c>FileContinuationToken</c> of an answer's body (empty when it has none).</summary>
    private static string TokenOf(string body)
    {
        try
        {
            return JsonNode.Parse(body)?["FileContinuationToken"]?.GetValue<string>() ?? "";
        }
        catch (System.Text.Json.JsonException)
        {
            return "";
        }
    }

    /// <summary>The <c>FileId</c> of a CommitFileBlocksUpload answer, named <paramref name="name"/> (nothing when it has none).</summary>
    private static void NameFileOf(CoreScenarioKit kit, string body, string name)
    {
        try
        {
            if (JsonNode.Parse(body)?["FileId"]?.GetValue<string>() is { } text && Guid.TryParse(text, out var id)) kit.Name(id, name);
        }
        catch (System.Text.Json.JsonException)
        {
        }
    }

    /// <summary>The outcome of an SDK call on one line: the response's type, its <c>ResponseName</c> and its results; or the fault.</summary>
    internal static async Task<string> SdkOutcomeAsync(Func<Task<OrganizationResponse>> call)
    {
        try
        {
            var response = await call();
            return "OK " + response.GetType().Name + " " + (response.ResponseName is null ? "(null)" : CoreDump.Quote(response.ResponseName)) + string.Concat(response.Results
                .OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => " " + r.Key + "=" + SdkValue(r.Value)));
        }
        catch (Exception ex)
        {
            return FaultText(Unwrap(ex));
        }
    }

    private static string SdkValue(object? value) => value switch
    {
        null => "null",
        string s => "String:" + CoreDump.Quote(s),
        byte[] bytes => "Byte[]:" + Convert.ToBase64String(bytes),
        Guid g => "Guid:" + g.ToString("D"),
        bool b => b ? "Boolean:true" : "Boolean:false",
        IFormattable f => value.GetType().Name + ":" + f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.GetType().Name,
    };

    /// <summary>The callers of a test, by role: the administrator, a member with the privileges, a member without them and the non-member.</summary>
    private sealed record Callers((string Who, Guid ObjectId)[] All)
    {
        public (string Who, Guid ObjectId)[] Members => All.Take(3).ToArray();
    }

    // ==== Contexts_are_todays =======================================================================================================

    /// <summary>
    /// <c>contexts.txt</c>: <c>ContextDumpPlugin</c> at stages 10, 20 and 40 (rank 1), a webhook step at 40 (rank 3) and an asynchronous
    /// <c>ContextDumpPlugin</c> step at 40 (rank 5) on each of the five file block messages, DeleteFile, GetTrackingTokenEmail and
    /// RetrieveExchangeRate (no table) and on Retrieve of <c>importjob</c> (section <c>registrations</c>: each registration's outcome).
    /// Then each operation as the administrator with its inputs and as each other caller: per case the request and the answer, the dumps in
    /// sequence order, each webhook body, the queued jobs (S.2f6c5a, Decisions 4 and 5).
    /// </summary>
    [Fact]
    public async Task Contexts_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 0, 499);
        var endpoint = world.Take("endpoint");
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await StepsAsync(world.ForgetRangeAsync, () => ForgetEndpointAsync(kit, endpoint));
        var dumpsAtStart = await DumpIdsAsync(kit);
        var jobsAtStart = await JobIdsAsync(kit);
        var staging = await StagingAsync(kit);
        try
        {
            await RestartAsync(kit, 1000);
            var log = ("prvCreate" + kit.Store.GetTable(TestEntities.PipeLog2)!.SchemaName, DepthMask.Global);
            var (_, memberOid) = await world.UserAsync("member", "f6c5a contexts member", [.. MemberPrivileges(kit), log]);
            var (_, otherOid) = await world.UserAsync("member without the privileges", "f6c5a contexts other", ("prvReadAccount", DepthMask.Basic), log);
            (string Who, Guid ObjectId)[] others =
                [("a member with the privileges", memberOid), ("a member without the privileges", otherOid), ("the non-member", NonMember)];

            var blocksRow = await world.RowAsync("row of the file blocks");
            var (fileRow, file) = await world.FileRowAsync("row with a file");
            var (imageRow, image) = await world.ImageRowAsync("row with an image");
            var callerFiles = new List<Guid>();
            var callerImages = new List<Guid>();
            foreach (var (who, _) in others)
            {
                callerFiles.Add((await world.FileRowAsync("row with a file for " + who)).File);
                callerImages.Add((await world.ImageRowAsync("row with an image for " + who)).File);
            }
            var missingFile = world.Take("file that never existed");
            var currency = await world.CurrencyAsync("currency");
            var unknownCurrency = world.Take("unknown currency");
            var job = await world.ImportJobAsync("import job with a log", Log);

            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, DumpType);
            types.Add(dumpType);
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, endpoint)
            {
                ["name"] = "f6c5a contexts hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6c5a-k3y",
            });
            dump.Section("registrations");
            var registered = Messages.Take(6).Append("GetTrackingTokenEmail").Append("RetrieveExchangeRate").Select(m => (Message: m, Table: (string?)null))
                .Append(("Retrieve", "importjob")).ToList();
            foreach (var (message, table) in registered)
            {
                var on = table is null ? message : $"{message} of {table}";
                foreach (var stage in new[] { 10, 20, 40 })
                    await RegisterAsync(kit, dump.Text, steps, $"ContextDumpPlugin at {I(stage)} on {on}",
                        () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, table, stage, rank: 1, config: TestEntities.PipeLog2));
                await RegisterAsync(kit, dump.Text, steps, $"webhook at 40 on {on}", () => WebhookStepAsync(kit, endpoint, message, table, 3));
                await RegisterAsync(kit, dump.Text, steps, $"asynchronous ContextDumpPlugin at 40 on {on}",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, table, 40, mode: 1, rank: 5, config: TestEntities.PipeLog2));
            }

            async Task<string> CaseAsync(string label, HttpMethod method, string path, string? body = null, Guid? objectId = null, string? caller = null,
                string? contentType = null)
            {
                var arranged = await DumpIdsAsync(kit);
                var jobsBefore = await JobIdsAsync(kit);
                while (receiver.Requests.TryDequeue(out _)) { }
                var (_, answer) = await dump.CaseAsync(label, method, path, body, body is null ? null : contentType ?? Json, objectId, caller);
                dump.Text.Append(await DumpsAsync(kit, arranged));
                var bodies = receiver.Requests.ToList();
                dump.Text.Append("  webhook bodies: ").Append(I(bodies.Count)).Append('\n');
                foreach (var received in bodies)
                    dump.Text.Append(Indent(Payload(WebApiFileProbeTests.ByteArrays(received.Text), sortKeyValues: false), 4));
                receiver.Errors.Should().BeEmpty();
                dump.Text.Append(await WebApiBulkProbeTests.OrderedJobsAsync(kit, jobsBefore));
                await StepsAsync(() => ForgetDumpsAsync(kit, arranged), () => ForgetJobsAsync(kit, jobsBefore));
                return answer;
            }

            dump.Section("file blocks");
            var token = TokenOf(await CaseAsync("InitializeFileBlocksUpload", HttpMethod.Post, Api + "InitializeFileBlocksUpload", InitUploadBody(blocksRow)));
            await CaseAsync("UploadBlock", HttpMethod.Post, Api + "UploadBlock", UploadBlockBody(token));
            NameFileOf(kit, await CaseAsync("CommitFileBlocksUpload", HttpMethod.Post, Api + "CommitFileBlocksUpload", CommitBody(token)),
                "file of the row of the file blocks");
            var download = TokenOf(await CaseAsync("InitializeFileBlocksDownload", HttpMethod.Post, Api + "InitializeFileBlocksDownload",
                InitDownloadBody(blocksRow)));
            await CaseAsync("DownloadBlock", HttpMethod.Post, Api + "DownloadBlock", DownloadBlockBody(download));
            dump.Text.Append(await FilesOfAsync(kit, blocksRow));

            dump.Section("DeleteFile");
            await CaseAsync("DeleteFile, a file of a file column", HttpMethod.Post, Api + "DeleteFile", DeleteFileBody(file));
            await CaseAsync("DeleteFile, a file of an image column", HttpMethod.Post, Api + "DeleteFile", DeleteFileBody(image));
            await CaseAsync("DeleteFile, a file deleted already", HttpMethod.Post, Api + "DeleteFile", DeleteFileBody(file));
            await CaseAsync("DeleteFile, a file that never existed", HttpMethod.Post, Api + "DeleteFile", DeleteFileBody(missingFile));
            dump.Text.Append(await FilesOfAsync(kit, fileRow)).Append(await FilesOfAsync(kit, imageRow));
            for (var i = 0; i < others.Length; i++)
            {
                var (who, objectId) = others[i];
                await CaseAsync("DeleteFile, a file of a file column, " + who, HttpMethod.Post, Api + "DeleteFile", DeleteFileBody(callerFiles[i]), objectId, who);
                await CaseAsync("DeleteFile, a file of an image column, " + who, HttpMethod.Post, Api + "DeleteFile", DeleteFileBody(callerImages[i]), objectId, who);
                await CaseAsync("DeleteFile, a file deleted already, " + who, HttpMethod.Post, Api + "DeleteFile", DeleteFileBody(file), objectId, who);
                await CaseAsync("DeleteFile, a file that never existed, " + who, HttpMethod.Post, Api + "DeleteFile", DeleteFileBody(missingFile), objectId, who);
            }

            dump.Section("GetTrackingTokenEmail");
            await CaseAsync("GetTrackingTokenEmail, Subject absent", HttpMethod.Post, Api + "GetTrackingTokenEmail", "{}");
            await CaseAsync("GetTrackingTokenEmail, Subject null", HttpMethod.Post, Api + "GetTrackingTokenEmail", """{"Subject":null}""");
            await CaseAsync("GetTrackingTokenEmail, Subject a string", HttpMethod.Post, Api + "GetTrackingTokenEmail", """{"Subject":"f6c5a subject"}""");
            await CaseAsync("GetTrackingTokenEmail, Subject a number", HttpMethod.Post, Api + "GetTrackingTokenEmail", """{"Subject":42}""");
            foreach (var (who, objectId) in others)
                await CaseAsync("GetTrackingTokenEmail, " + who, HttpMethod.Post, Api + "GetTrackingTokenEmail", """{"Subject":"f6c5a subject"}""", objectId, who);

            dump.Section("RetrieveExchangeRate");
            var baseCurrency = (Guid)(await kit.ScalarAsync("SELECT basecurrencyid FROM data.organization"))!;
            await CaseAsync("RetrieveExchangeRate, the base currency", HttpMethod.Get, Rate($"TransactionCurrencyId={baseCurrency:D}"));
            await CaseAsync("RetrieveExchangeRate, another currency", HttpMethod.Get, Rate($"TransactionCurrencyId={currency:D}"));
            await CaseAsync("RetrieveExchangeRate, an unknown id", HttpMethod.Get, Rate($"TransactionCurrencyId={unknownCurrency:D}"));
            foreach (var (who, objectId) in others)
                await CaseAsync("RetrieveExchangeRate, " + who, HttpMethod.Get, Rate($"TransactionCurrencyId={currency:D}"), null, objectId, who);

            dump.Section("RetrieveFormattedImportJobResults");
            await CaseAsync("RetrieveFormattedImportJobResults, a job with a log", HttpMethod.Get, Results($"ImportJobId={job:D}"));
            foreach (var (who, objectId) in others)
                await CaseAsync("RetrieveFormattedImportJobResults, " + who, HttpMethod.Get, Results($"ImportJobId={job:D}"), null, objectId, who);
        }
        finally
        {
            options.WebhookAllowAnyPort = allowAnyPort;
            await StepsAsync(
                () => ForgetRegistrationsAsync(kit, steps, types),
                () => ForgetEndpointAsync(kit, endpoint),
                world.ForgetAsync,
                () => ForgetStagingAsync(kit, staging),
                () => ForgetDumpsAsync(kit, dumpsAtStart),
                () => ForgetJobsAsync(kit, jobsAtStart));
        }
        CoreDump.AssertGolden("contexts.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Contexts_are_todays));
    }

    // ==== Answers_are_todays ========================================================================================================

    /// <summary>
    /// <c>answers.txt</c>, as the administrator unless a case names another caller. Section <c>file blocks</c>: a whole upload and download
    /// as the administrator and as the member, the download's <c>Edm.Int64</c> values as strings with <c>IEEE754Compatible=true</c>, an
    /// image uploaded in blocks. Section <c>DeleteFile</c>: a file of a file column and of an image column, a file deleted already, a file
    /// that never existed, as each member. Section <c>GetTrackingTokenEmail</c>: <c>Subject</c> absent, null, a string, a number, as each
    /// member. Section <c>RetrieveExchangeRate</c>: the base currency, another currency, an unknown id, inline and as an alias, as each
    /// member. Section <c>RetrieveFormattedImportJobResults</c>: a job with a log, an empty and a null log, inline and as an alias, as each
    /// member. Section <c>autonumber</c>: the seeds and next values before a seed, after seeds of each accepted form and after a Create took
    /// a number, with the stored sequence after each call, the functions inline and with aliases, names in other casings, as each member.
    /// Section <c>organization service</c>: the autonumber messages through the SDK member for the same inputs (S.2f6c5a, Decisions 3, 6
    /// and 7).
    /// </summary>
    [Fact]
    public async Task Answers_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 500, 1499);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await world.ForgetRangeAsync();
        var staging = await StagingAsync(kit);
        try
        {
            await RestartAsync(kit, 1000);
            var (_, memberOid) = await world.UserAsync("member", "f6c5a answers member", MemberPrivileges(kit));
            var (_, otherOid) = await world.UserAsync("member without the privileges", "f6c5a answers other", ("prvReadAccount", DepthMask.Basic));
            (string Who, Guid ObjectId)[] members =
                [("the administrator", fx.AdminObjectId), ("a member with the privileges", memberOid), ("a member without the privileges", otherOid)];
            Task<(HttpStatusCode, string)> Post(string label, string action, string body, (string Who, Guid ObjectId)? caller = null, string contentType = Json) =>
                dump.CaseAsync(label, HttpMethod.Post, Api + action, body, contentType, caller?.ObjectId, caller is { } c && c.ObjectId != fx.AdminObjectId ? c.Who : null);
            Task<(HttpStatusCode, string)> Get(string label, string path, (string Who, Guid ObjectId)? caller = null) =>
                dump.CaseAsync(label, HttpMethod.Get, path, null, null, caller?.ObjectId, caller is { } c && c.ObjectId != fx.AdminObjectId ? c.Who : null);

            // ---- file blocks
            dump.Section("file blocks");
            foreach (var member in members)
            {
                var row = await world.RowAsync("row of the file blocks of " + member.Who);
                var (_, init) = await Post("InitializeFileBlocksUpload, " + member.Who, "InitializeFileBlocksUpload", InitUploadBody(row), member);
                var token = TokenOf(init);
                await Post("UploadBlock, " + member.Who, "UploadBlock", UploadBlockBody(token), member);
                var (_, commit) = await Post("CommitFileBlocksUpload, " + member.Who, "CommitFileBlocksUpload", CommitBody(token), member);
                NameFileOf(kit, commit, "file of the row of the file blocks of " + member.Who);
                var (_, initDownload) = await Post("InitializeFileBlocksDownload, " + member.Who, "InitializeFileBlocksDownload", InitDownloadBody(row), member);
                await Post("DownloadBlock, " + member.Who, "DownloadBlock", DownloadBlockBody(TokenOf(initDownload)), member);
                dump.Text.Append(await FilesOfAsync(kit, row));
            }
            var blocks = await world.FileRowAsync("row of the partial downloads");
            {
                var (_, initDownload) = await Post("InitializeFileBlocksDownload, a row with a file", "InitializeFileBlocksDownload", InitDownloadBody(blocks.Row));
                var download = TokenOf(initDownload);
                await Post("DownloadBlock, the first 100 bytes", "DownloadBlock", DownloadBlockBody(download, 0, 100));
                await Post("DownloadBlock, from byte 500 past the end", "DownloadBlock", DownloadBlockBody(download, 500, 400));
                await Post("DownloadBlock, Offset and BlockLength as strings with IEEE754Compatible=true", "DownloadBlock",
                    Body(("Offset", "100"), ("BlockLength", "50"), ("FileContinuationToken", download)), null, Ieee754);
                await Post("DownloadBlock, IEEE754Compatible=true with numbers", "DownloadBlock", DownloadBlockBody(download, 0, 10), null, Ieee754);
                await Post("InitializeFileBlocksDownload, an annotation in the body", "InitializeFileBlocksDownload",
                    Body(("@odata.context", "f6c5a"), ("Target", TargetOf(blocks.Row)), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksDownload, the column in another casing", "InitializeFileBlocksDownload", InitDownloadBody(blocks.Row, "NEW_DOC"));
            }
            var imageRow = await world.RowAsync("row of the image blocks");
            {
                var (_, init) = await Post("InitializeFileBlocksUpload, an image column", "InitializeFileBlocksUpload", InitUploadBody(imageRow, Pic, "f6c5a.png"));
                var token = TokenOf(init);
                await Post("UploadBlock, an image", "UploadBlock", UploadBlockBody(token, Png));
                var (_, commit) = await Post("CommitFileBlocksUpload, an image", "CommitFileBlocksUpload",
                    Body(("FileName", "f6c5a.png"), ("MimeType", "image/png"), ("BlockList", new JsonArray(BlockId)), ("FileContinuationToken", token)));
                NameFileOf(kit, commit, "image of the row of the image blocks");
                var (_, initDownload) = await Post("InitializeFileBlocksDownload, an image column", "InitializeFileBlocksDownload", InitDownloadBody(imageRow, Pic));
                await Post("DownloadBlock, an image", "DownloadBlock", DownloadBlockBody(TokenOf(initDownload), 0, Png.Length));
                dump.Text.Append(await FilesOfAsync(kit, imageRow));
            }

            // ---- DeleteFile
            dump.Section("DeleteFile");
            var (fileRow, file) = await world.FileRowAsync("row with a file");
            var (imageFileRow, image) = await world.ImageRowAsync("row with an image");
            await Post("DeleteFile, a file of a file column", "DeleteFile", DeleteFileBody(file));
            dump.Text.Append(await FilesOfAsync(kit, fileRow));
            await Post("DeleteFile, a file of an image column", "DeleteFile", DeleteFileBody(image));
            dump.Text.Append(await FilesOfAsync(kit, imageFileRow));
            await Post("DeleteFile, a file deleted already", "DeleteFile", DeleteFileBody(file));
            await Post("DeleteFile, a file that never existed", "DeleteFile", DeleteFileBody(world.Take("file that never existed")));
            foreach (var member in members.Skip(1))
            {
                var (row, own) = await world.FileRowAsync("row with a file for " + member.Who);
                await Post("DeleteFile, " + member.Who, "DeleteFile", DeleteFileBody(own), member);
                dump.Text.Append(await FilesOfAsync(kit, row));
            }

            // ---- GetTrackingTokenEmail
            dump.Section("GetTrackingTokenEmail");
            foreach (var member in members)
                foreach (var (label, body) in new[]
                         {
                             ("Subject absent", "{}"), ("Subject null", """{"Subject":null}"""), ("Subject a string", """{"Subject":"f6c5a subject"}"""),
                             ("Subject a number", """{"Subject":42}"""),
                         })
                    await Post($"GetTrackingTokenEmail, {label}, {member.Who}", "GetTrackingTokenEmail", body, member);

            // ---- RetrieveExchangeRate
            dump.Section("RetrieveExchangeRate");
            var baseCurrency = (Guid)(await kit.ScalarAsync("SELECT basecurrencyid FROM data.organization"))!;
            var currency = await world.CurrencyAsync("currency");
            var unknownCurrency = world.Take("unknown currency");
            foreach (var member in members)
            {
                await Get("RetrieveExchangeRate, the base currency, " + member.Who, Rate($"TransactionCurrencyId={baseCurrency:D}"), member);
                await Get("RetrieveExchangeRate, another currency, " + member.Who, Rate($"TransactionCurrencyId={currency:D}"), member);
                await Get("RetrieveExchangeRate, an unknown id, " + member.Who, Rate($"TransactionCurrencyId={unknownCurrency:D}"), member);
            }
            await Get("RetrieveExchangeRate, the id as an alias", Rate("TransactionCurrencyId=@p1", $"?@p1={currency:D}"));
            await Get("RetrieveExchangeRate, the id in upper case", Rate($"TransactionCurrencyId={currency.ToString("D").ToUpperInvariant()}"));
            await Get("RetrieveExchangeRate, spaces around the parameter", Rate($" TransactionCurrencyId = {currency:D} "));

            // ---- RetrieveFormattedImportJobResults
            dump.Section("RetrieveFormattedImportJobResults");
            var job = await world.ImportJobAsync("import job with a log", Log);
            var empty = await world.ImportJobAsync("import job with an empty log", "");
            var none = await world.ImportJobAsync("import job without a log", null);
            foreach (var member in members)
                foreach (var (label, id) in new[] { ("a job with a log", job), ("a job with an empty log", empty), ("a job without a log", none) })
                    await Get($"RetrieveFormattedImportJobResults, {label}, {member.Who}", Results($"ImportJobId={id:D}"), member);
            await Get("RetrieveFormattedImportJobResults, the id as an alias", Results("ImportJobId=@p1", $"?@p1={job:D}"));

            // ---- autonumber
            dump.Section("autonumber");
            await RestartAsync(kit, 1000);
            async Task SeedCaseAsync(string label, HttpMethod method, string path, string? body = null, string contentType = Json,
                (string Who, Guid ObjectId)? caller = null)
            {
                await dump.CaseAsync(label, method, path, body, body is null ? null : contentType, caller?.ObjectId,
                    caller is { } c && c.ObjectId != fx.AdminObjectId ? c.Who : null);
                dump.Text.Append(await SequenceAsync(kit));
            }
            string GetSeed(string list, string query = "") => Seed("GetAutoNumberSeed", list, query);
            string GetNext(string list, string query = "") => Seed("GetNextAutoNumberValue", list, query);
            var inline = $"EntityName='{Table}',AttributeName='{Code}'";
            await SeedCaseAsync("GetAutoNumberSeed, the sequence at its default seed", HttpMethod.Get, GetSeed(inline));
            await SeedCaseAsync("GetNextAutoNumberValue, the sequence at its default seed", HttpMethod.Get, GetNext(inline));
            await SeedCaseAsync("GetAutoNumberSeed, aliases with quoted values", HttpMethod.Get, GetSeed("EntityName=@e,AttributeName=@a", $"?@e='{Table}'&@a='{Code}'"));
            await SeedCaseAsync("GetAutoNumberSeed, aliases with unquoted values", HttpMethod.Get, GetSeed("EntityName=@e,AttributeName=@a", $"?@e={Table}&@a={Code}"));
            await SeedCaseAsync("GetNextAutoNumberValue, aliases with quoted values", HttpMethod.Get, GetNext("EntityName=@e,AttributeName=@a", $"?@e='{Table}'&@a='{Code}'"));
            await SeedCaseAsync("GetNextAutoNumberValue, aliases with unquoted values", HttpMethod.Get, GetNext("EntityName=@e,AttributeName=@a", $"?@e={Table}&@a={Code}"));
            await SeedCaseAsync("GetNextAutoNumberValue, the parameters in another order", HttpMethod.Get, GetNext($"AttributeName='{Code}',EntityName='{Table}'"));
            await SeedCaseAsync("SetAutoNumberSeed, Value an Int32", HttpMethod.Post, Api + "SetAutoNumberSeed", SeedBody(Table, Code, 2500));
            await SeedCaseAsync("GetAutoNumberSeed, after a seed", HttpMethod.Get, GetSeed(inline));
            await SeedCaseAsync("GetNextAutoNumberValue, after a seed", HttpMethod.Get, GetNext(inline));
            var created = await world.RowAsync("row that took a number");
            dump.Line("a Create took a number: " + CoreDump.Quote((string?)(await kit.ScalarAsync($"SELECT {Code} FROM data.{Table} WHERE {TableId} = '{created:D}'")) ?? "null"));
            dump.Text.Append(await SequenceAsync(kit));
            await SeedCaseAsync("GetAutoNumberSeed, after a Create took a number", HttpMethod.Get, GetSeed(inline));
            await SeedCaseAsync("GetNextAutoNumberValue, after a Create took a number", HttpMethod.Get, GetNext(inline));
            await SeedCaseAsync("SetAutoNumberSeed, Value an Int64 beyond Int32", HttpMethod.Post, Api + "SetAutoNumberSeed", SeedBody(Table, Code, 5000000000L));
            await SeedCaseAsync("GetNextAutoNumberValue, after a seed beyond Int32", HttpMethod.Get, GetNext(inline));
            await SeedCaseAsync("SetAutoNumberSeed, Value a string with IEEE754Compatible=true", HttpMethod.Post, Api + "SetAutoNumberSeed", SeedBody(Table, Code, "3000"),
                Ieee754);
            await SeedCaseAsync("SetAutoNumberSeed, Value zero", HttpMethod.Post, Api + "SetAutoNumberSeed", SeedBody(Table, Code, 0));
            await SeedCaseAsync("GetAutoNumberSeed, after a seed of zero", HttpMethod.Get, GetSeed(inline));
            await SeedCaseAsync("SetAutoNumberSeed, the table and the column in upper case", HttpMethod.Post, Api + "SetAutoNumberSeed",
                SeedBody(Table.ToUpperInvariant(), Code.ToUpperInvariant(), 4000));
            await SeedCaseAsync("GetAutoNumberSeed, the table and the column in upper case", HttpMethod.Get,
                GetSeed($"EntityName='{Table.ToUpperInvariant()}',AttributeName='{Code.ToUpperInvariant()}'"));
            await SeedCaseAsync("SetAutoNumberSeed, an annotation in the body", HttpMethod.Post, Api + "SetAutoNumberSeed",
                Body(("@odata.context", "f6c5a"), ("EntityName", Table), ("AttributeName", Code), ("Value", 4100)));
            await SeedCaseAsync("setautonumberseed, the action in lower case", HttpMethod.Post, Api + "setautonumberseed", SeedBody(Table, Code, 4200));
            await SeedCaseAsync("getautonumberseed, the function in lower case", HttpMethod.Get, Seed("getautonumberseed", inline));
            await SeedCaseAsync("GETNEXTAUTONUMBERVALUE, the function in upper case", HttpMethod.Get, Seed("GETNEXTAUTONUMBERVALUE", inline));
            foreach (var member in members.Skip(1))
            {
                await SeedCaseAsync("GetAutoNumberSeed, " + member.Who, HttpMethod.Get, GetSeed(inline), caller: member);
                await SeedCaseAsync("GetNextAutoNumberValue, " + member.Who, HttpMethod.Get, GetNext(inline), caller: member);
                await SeedCaseAsync("SetAutoNumberSeed, " + member.Who, HttpMethod.Post, Api + "SetAutoNumberSeed", SeedBody(Table, Code, 6000), caller: member);
            }

            // ---- organization service
            dump.Section("organization service");
            await RestartAsync(kit, 1000);
            var admin = kit.Admin;
            async Task SdkAsync(string label, Func<OrganizationService, Task<OrganizationResponse>> call, OrganizationService? service = null)
            {
                dump.Line(label + ": " + await SdkOutcomeAsync(() => call(service ?? admin)));
                dump.Text.Append(await SequenceAsync(kit));
            }
            await SdkAsync("GetAutoNumberSeed, the typed request", s => s.ExecuteAsync(new GetAutoNumberSeedRequest { EntityName = Table, AttributeName = Code }));
            await SdkAsync("GetNextAutoNumberValue, the typed request", s => s.ExecuteAsync(new GetNextAutoNumberValueRequest { EntityName = Table, AttributeName = Code }));
            await SdkAsync("SetAutoNumberSeed, the typed request", s => s.ExecuteAsync(new SetAutoNumberSeedRequest { EntityName = Table, AttributeName = Code, Value = 2500 }));
            await SdkAsync("SetAutoNumberSeed, Value an Int32", s => s.ExecuteAsync(new OrganizationRequest("SetAutoNumberSeed")
                { ["EntityName"] = Table, ["AttributeName"] = Code, ["Value"] = 2600 }));
            await SdkAsync("SetAutoNumberSeed, Value an Int64 beyond Int32", s => s.ExecuteAsync(new OrganizationRequest("SetAutoNumberSeed")
                { ["EntityName"] = Table, ["AttributeName"] = Code, ["Value"] = 5000000000L }));
            await SdkAsync("SetAutoNumberSeed, Value zero", s => s.ExecuteAsync(new OrganizationRequest("SetAutoNumberSeed")
                { ["EntityName"] = Table, ["AttributeName"] = Code, ["Value"] = 0L }));
            await SdkAsync("GetAutoNumberSeed, a plain request", s => s.ExecuteAsync(new OrganizationRequest("GetAutoNumberSeed") { ["EntityName"] = Table, ["AttributeName"] = Code }));
            await SdkAsync("GetNextAutoNumberValue, a plain request", s => s.ExecuteAsync(new OrganizationRequest("GetNextAutoNumberValue")
                { ["EntityName"] = Table, ["AttributeName"] = Code }));
            await SdkAsync("SetAutoNumberSeed, the table and the column in upper case", s => s.ExecuteAsync(new OrganizationRequest("SetAutoNumberSeed")
                { ["EntityName"] = Table.ToUpperInvariant(), ["AttributeName"] = Code.ToUpperInvariant(), ["Value"] = 2700L }));
            foreach (var name in new[] { "setautonumberseed", "SETAUTONUMBERSEED", "getAutoNumberSeed", "GETNEXTAUTONUMBERVALUE" })
                await SdkAsync(name + ", the name in another casing", s => s.ExecuteAsync(new OrganizationRequest(name)
                    { ["EntityName"] = Table, ["AttributeName"] = Code, ["Value"] = 2800L }));
            await world.RowAsync("row that took a number through the SDK member");
            await SdkAsync("GetNextAutoNumberValue, after a Create took a number", s => s.ExecuteAsync(new GetNextAutoNumberValueRequest { EntityName = Table, AttributeName = Code }));
            foreach (var member in members.Skip(1))
            {
                var service = TestServices.NewOrganizationService(kit.Services, member.ObjectId);
                await SdkAsync("GetAutoNumberSeed, " + member.Who, s => s.ExecuteAsync(new GetAutoNumberSeedRequest { EntityName = Table, AttributeName = Code }), service);
                await SdkAsync("SetAutoNumberSeed, " + member.Who, s => s.ExecuteAsync(new SetAutoNumberSeedRequest { EntityName = Table, AttributeName = Code, Value = 2900 }), service);
            }
        }
        finally
        {
            await StepsAsync(world.ForgetAsync, () => ForgetStagingAsync(kit, staging));
        }
        CoreDump.AssertGolden("answers.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Answers_are_todays));
    }

    // ==== Faults_are_todays =========================================================================================================

    /// <summary>
    /// <c>faults.txt</c>. Section <c>http</c>: for each operation the valid request and the requests that differ from it by one input, as
    /// the administrator, a member with the privileges, a member without them and the non-member. Section <c>batch</c>: each operation in a
    /// <c>$batch</c> change set and as a batch request outside a change set. Section <c>organization service</c>: through the SDK member, the
    /// fourteen messages under the migration lock and in an open change set (not committed), the names in other casings, and the autonumber
    /// messages with each refused input, each outcome on one line (S.2f6c5a, Decisions 2, 3, 6 and 8).
    /// </summary>
    [Fact]
    public async Task Faults_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 1500, 2999);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await world.ForgetRangeAsync();
        var jobsAtStart = await JobIdsAsync(kit);
        var staging = await StagingAsync(kit);
        try
        {
            await RestartAsync(kit, 1000);
            var (_, memberOid) = await world.UserAsync("member", "f6c5a member", MemberPrivileges(kit));
            var (_, otherOid) = await world.UserAsync("member without the privileges", "f6c5a other", ("prvReadAccount", DepthMask.Basic));
            (string Who, Guid ObjectId)[] callers =
            [
                ("the administrator", fx.AdminObjectId), ("a member with the privileges", memberOid),
                ("a member without the privileges", otherOid), ("the non-member", NonMember),
            ];
            var row = await world.RowAsync("row");
            var (fileRow, _) = await world.FileRowAsync("row with a file");
            var currency = await world.CurrencyAsync("currency");
            var job = await world.ImportJobAsync("import job with a log", Log);
            var missing = world.Take("missing record");
            // An upload and a download session opened by the administrator, whose tokens the block cases send.
            var upload = ((InitializeFileBlocksUploadResponse)await kit.Admin.ExecuteAsync(new InitializeFileBlocksUploadRequest
                { Target = new EntityReference(Table, row), FileAttributeName = Doc, FileName = "f6c5a.txt" })).FileContinuationToken;
            var download = ((InitializeFileBlocksDownloadResponse)await kit.Admin.ExecuteAsync(new InitializeFileBlocksDownloadRequest
                { Target = new EntityReference(Table, fileRow), FileAttributeName = Doc })).FileContinuationToken;

            dump.Section("http");
            foreach (var (who, objectId) in callers)
            {
                dump.Text.Append("=== as ").Append(who).Append(" ===\n");
                var as_ = objectId == fx.AdminObjectId ? null : who;
                Task Post(string label, string action, string? body, string contentType = Json) =>
                    dump.CaseAsync(label, HttpMethod.Post, Api + action, body, body is null ? null : contentType, objectId, as_);
                Task Get(string label, string path) => dump.CaseAsync(label, HttpMethod.Get, path, null, null, objectId, as_);
                var (ownRow, ownFile) = await world.FileRowAsync("row with a file for " + who);

                // ---- InitializeFileBlocksUpload
                await Post("InitializeFileBlocksUpload", "InitializeFileBlocksUpload", InitUploadBody(row));
                await Post("InitializeFileBlocksUpload, an unknown parameter", "InitializeFileBlocksUpload",
                    Body(("Target", TargetOf(row)), ("FileName", "f6c5a.txt"), ("FileAttributeName", Doc), ("Foo", 1)));
                await Post("InitializeFileBlocksUpload, Target missing", "InitializeFileBlocksUpload", Body(("FileName", "f6c5a.txt"), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksUpload, FileName missing", "InitializeFileBlocksUpload", Body(("Target", TargetOf(row)), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksUpload, FileAttributeName missing", "InitializeFileBlocksUpload", Body(("Target", TargetOf(row)), ("FileName", "f6c5a.txt")));
                await Post("InitializeFileBlocksUpload, Target null", "InitializeFileBlocksUpload", Body(("Target", null), ("FileName", "f6c5a.txt"), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksUpload, FileName null", "InitializeFileBlocksUpload", Body(("Target", TargetOf(row)), ("FileName", null), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksUpload, FileAttributeName null", "InitializeFileBlocksUpload",
                    Body(("Target", TargetOf(row)), ("FileName", "f6c5a.txt"), ("FileAttributeName", null)));
                await Post("InitializeFileBlocksUpload, Target a string", "InitializeFileBlocksUpload",
                    Body(("Target", $"{Table}({row:D})"), ("FileName", "f6c5a.txt"), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksUpload, FileName a number", "InitializeFileBlocksUpload", Body(("Target", TargetOf(row)), ("FileName", 1), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksUpload, FileAttributeName a number", "InitializeFileBlocksUpload",
                    Body(("Target", TargetOf(row)), ("FileName", "f6c5a.txt"), ("FileAttributeName", 1)));
                await Post("InitializeFileBlocksUpload, FileName with an annotation", "InitializeFileBlocksUpload",
                    Body(("Target", TargetOf(row)), ("FileName", "f6c5a.txt"), ("FileName@odata.type", "Edm.String"), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksUpload, Target with an annotation", "InitializeFileBlocksUpload",
                    Body(("Target", TargetOf(row)), ("Target@odata.type", $"#{Ns}.{Table}"), ("FileName", "f6c5a.txt"), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksUpload, FileAttributeName with an annotation", "InitializeFileBlocksUpload",
                    Body(("Target", TargetOf(row)), ("FileName", "f6c5a.txt"), ("FileAttributeName", Doc), ("FileAttributeName@odata.type", "Edm.String")));
                await Post("InitializeFileBlocksUpload, FileName given twice", "InitializeFileBlocksUpload",
                    $$"""{"Target":{{TargetOf(row).ToJsonString()}},"FileName":"first.txt","FileName":"f6c5a.txt","FileAttributeName":"{{Doc}}"}""");
                await Post("InitializeFileBlocksUpload, Target given twice", "InitializeFileBlocksUpload",
                    $$"""{"Target":{{TargetOf(missing).ToJsonString()}},"Target":{{TargetOf(row).ToJsonString()}},"FileName":"f6c5a.txt","FileAttributeName":"{{Doc}}"}""");
                await Post("InitializeFileBlocksUpload, FileAttributeName given twice", "InitializeFileBlocksUpload",
                    $$"""{"Target":{{TargetOf(row).ToJsonString()}},"FileName":"f6c5a.txt","FileAttributeName":"{{Text}}","FileAttributeName":"{{Doc}}"}""");
                await Post("InitializeFileBlocksUpload, Target of an unknown table", "InitializeFileBlocksUpload",
                    Body(("Target", new JsonObject { ["@odata.type"] = $"{Ns}.new_f6c5anosuch", ["new_f6c5anosuchid"] = row.ToString("D") }),
                        ("FileName", "f6c5a.txt"), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksUpload, Target with another property", "InitializeFileBlocksUpload",
                    Body(("Target", new JsonObject { ["@odata.type"] = $"{Ns}.{Table}", [TableId] = row.ToString("D"), ["new_name"] = "x" }),
                        ("FileName", "f6c5a.txt"), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksUpload, Target without its key", "InitializeFileBlocksUpload",
                    Body(("Target", new JsonObject { ["@odata.type"] = $"{Ns}.{Table}" }), ("FileName", "f6c5a.txt"), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksUpload, Target without @odata.type", "InitializeFileBlocksUpload",
                    Body(("Target", new JsonObject { [TableId] = row.ToString("D") }), ("FileName", "f6c5a.txt"), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksUpload, Target of a row that does not exist", "InitializeFileBlocksUpload", InitUploadBody(missing));
                await Post("InitializeFileBlocksUpload, a column that is not a file column", "InitializeFileBlocksUpload", InitUploadBody(row, Text));
                await Post("InitializeFileBlocksUpload, an unknown column", "InitializeFileBlocksUpload", InitUploadBody(row, "new_nosuch"));
                await Post("InitializeFileBlocksUpload, no body", "InitializeFileBlocksUpload", null);
                await Post("InitializeFileBlocksUpload, the name in another casing", "initializefileblocksupload", InitUploadBody(row));

                // ---- UploadBlock
                await Post("UploadBlock", "UploadBlock", UploadBlockBody(upload));
                await Post("UploadBlock, an unknown parameter", "UploadBlock",
                    Body(("BlockId", BlockId), ("BlockData", Convert.ToBase64String(Small)), ("FileContinuationToken", upload), ("Foo", 1)));
                await Post("UploadBlock, BlockId missing", "UploadBlock", Body(("BlockData", Convert.ToBase64String(Small)), ("FileContinuationToken", upload)));
                await Post("UploadBlock, BlockData missing", "UploadBlock", Body(("BlockId", BlockId), ("FileContinuationToken", upload)));
                await Post("UploadBlock, FileContinuationToken missing", "UploadBlock", Body(("BlockId", BlockId), ("BlockData", Convert.ToBase64String(Small))));
                await Post("UploadBlock, BlockId null", "UploadBlock", Body(("BlockId", null), ("BlockData", Convert.ToBase64String(Small)), ("FileContinuationToken", upload)));
                await Post("UploadBlock, BlockData null", "UploadBlock", Body(("BlockId", BlockId), ("BlockData", null), ("FileContinuationToken", upload)));
                await Post("UploadBlock, FileContinuationToken null", "UploadBlock", Body(("BlockId", BlockId), ("BlockData", Convert.ToBase64String(Small)), ("FileContinuationToken", null)));
                await Post("UploadBlock, BlockId a number", "UploadBlock", Body(("BlockId", 1), ("BlockData", Convert.ToBase64String(Small)), ("FileContinuationToken", upload)));
                await Post("UploadBlock, BlockData not base64", "UploadBlock", Body(("BlockId", BlockId), ("BlockData", "f6c5a!"), ("FileContinuationToken", upload)));
                await Post("UploadBlock, BlockData a number", "UploadBlock", Body(("BlockId", BlockId), ("BlockData", 1), ("FileContinuationToken", upload)));
                await Post("UploadBlock, FileContinuationToken a number", "UploadBlock", Body(("BlockId", BlockId), ("BlockData", Convert.ToBase64String(Small)), ("FileContinuationToken", 1)));
                await Post("UploadBlock, BlockId with an annotation", "UploadBlock",
                    Body(("BlockId", BlockId), ("BlockId@odata.type", "Edm.String"), ("BlockData", Convert.ToBase64String(Small)), ("FileContinuationToken", upload)));
                await Post("UploadBlock, BlockId given twice", "UploadBlock",
                    $$"""{"BlockId":"Zmlyc3Q=","BlockId":"{{BlockId}}","BlockData":"{{Convert.ToBase64String(Small)}}","FileContinuationToken":"{{upload}}"}""");
                await Post("UploadBlock, BlockData given twice", "UploadBlock",
                    $$"""{"BlockId":"{{BlockId}}","BlockData":"AAAA","BlockData":"{{Convert.ToBase64String(Small)}}","FileContinuationToken":"{{upload}}"}""");
                await Post("UploadBlock, FileContinuationToken given twice", "UploadBlock",
                    $$"""{"BlockId":"{{BlockId}}","BlockData":"{{Convert.ToBase64String(Small)}}","FileContinuationToken":"f6c5a","FileContinuationToken":"{{upload}}"}""");
                await Post("UploadBlock, an unknown token", "UploadBlock", UploadBlockBody("f6c5a-token"));
                await Post("UploadBlock, BlockData with an annotation", "UploadBlock",
                    Body(("BlockId", BlockId), ("BlockData", Convert.ToBase64String(Small)), ("BlockData@odata.type", "Edm.Binary"), ("FileContinuationToken", upload)));
                await Post("UploadBlock, FileContinuationToken with an annotation", "UploadBlock",
                    Body(("BlockId", BlockId), ("BlockData", Convert.ToBase64String(Small)), ("FileContinuationToken", upload), ("FileContinuationToken@odata.type", "Edm.String")));
                await Post("UploadBlock, no body", "UploadBlock", null);
                await Post("UploadBlock, the name in another casing", "uploadblock", UploadBlockBody(upload));

                // ---- CommitFileBlocksUpload
                await Post("CommitFileBlocksUpload, an unknown parameter", "CommitFileBlocksUpload",
                    Body(("FileName", "f6c5a.txt"), ("MimeType", "text/plain"), ("BlockList", new JsonArray(BlockId)), ("FileContinuationToken", upload), ("Foo", 1)));
                await Post("CommitFileBlocksUpload, FileName missing", "CommitFileBlocksUpload",
                    Body(("MimeType", "text/plain"), ("BlockList", new JsonArray(BlockId)), ("FileContinuationToken", upload)));
                await Post("CommitFileBlocksUpload, MimeType missing", "CommitFileBlocksUpload",
                    Body(("FileName", "f6c5a.txt"), ("BlockList", new JsonArray(BlockId)), ("FileContinuationToken", upload)));
                await Post("CommitFileBlocksUpload, BlockList missing", "CommitFileBlocksUpload",
                    Body(("FileName", "f6c5a.txt"), ("MimeType", "text/plain"), ("FileContinuationToken", upload)));
                await Post("CommitFileBlocksUpload, FileContinuationToken missing", "CommitFileBlocksUpload",
                    Body(("FileName", "f6c5a.txt"), ("MimeType", "text/plain"), ("BlockList", new JsonArray(BlockId))));
                await Post("CommitFileBlocksUpload, FileName null", "CommitFileBlocksUpload",
                    Body(("FileName", null), ("MimeType", "text/plain"), ("BlockList", new JsonArray(BlockId)), ("FileContinuationToken", upload)));
                await Post("CommitFileBlocksUpload, MimeType null", "CommitFileBlocksUpload",
                    Body(("FileName", "f6c5a.txt"), ("MimeType", null), ("BlockList", new JsonArray(BlockId)), ("FileContinuationToken", upload)));
                await Post("CommitFileBlocksUpload, BlockList null", "CommitFileBlocksUpload",
                    Body(("FileName", "f6c5a.txt"), ("MimeType", "text/plain"), ("BlockList", null), ("FileContinuationToken", upload)));
                await Post("CommitFileBlocksUpload, FileContinuationToken null", "CommitFileBlocksUpload",
                    Body(("FileName", "f6c5a.txt"), ("MimeType", "text/plain"), ("BlockList", new JsonArray(BlockId)), ("FileContinuationToken", null)));
                await Post("CommitFileBlocksUpload, BlockList a string", "CommitFileBlocksUpload",
                    Body(("FileName", "f6c5a.txt"), ("MimeType", "text/plain"), ("BlockList", BlockId), ("FileContinuationToken", upload)));
                await Post("CommitFileBlocksUpload, BlockList with a number", "CommitFileBlocksUpload",
                    Body(("FileName", "f6c5a.txt"), ("MimeType", "text/plain"), ("BlockList", new JsonArray(1)), ("FileContinuationToken", upload)));
                await Post("CommitFileBlocksUpload, MimeType a number", "CommitFileBlocksUpload",
                    Body(("FileName", "f6c5a.txt"), ("MimeType", 1), ("BlockList", new JsonArray(BlockId)), ("FileContinuationToken", upload)));
                await Post("CommitFileBlocksUpload, MimeType with an annotation", "CommitFileBlocksUpload",
                    Body(("FileName", "f6c5a.txt"), ("MimeType", "text/plain"), ("MimeType@odata.type", "Edm.String"), ("BlockList", new JsonArray(BlockId)),
                        ("FileContinuationToken", upload)));
                await Post("CommitFileBlocksUpload, MimeType given twice", "CommitFileBlocksUpload",
                    $$"""{"FileName":"f6c5a.txt","MimeType":"image/png","MimeType":"text/plain","BlockList":["{{BlockId}}"],"FileContinuationToken":"f6c5a-token"}""");
                await Post("CommitFileBlocksUpload, BlockList given twice", "CommitFileBlocksUpload",
                    $$"""{"FileName":"f6c5a.txt","MimeType":"text/plain","BlockList":[],"BlockList":["{{BlockId}}"],"FileContinuationToken":"f6c5a-token"}""");
                await Post("CommitFileBlocksUpload, FileName given twice", "CommitFileBlocksUpload",
                    $$"""{"FileName":"first.txt","FileName":"f6c5a.txt","MimeType":"text/plain","BlockList":["{{BlockId}}"],"FileContinuationToken":"f6c5a-token"}""");
                await Post("CommitFileBlocksUpload, FileContinuationToken given twice", "CommitFileBlocksUpload",
                    $$"""{"FileName":"f6c5a.txt","MimeType":"text/plain","BlockList":["{{BlockId}}"],"FileContinuationToken":"{{upload}}","FileContinuationToken":"f6c5a-token"}""");
                await Post("CommitFileBlocksUpload, an unknown token", "CommitFileBlocksUpload", CommitBody("f6c5a-token"));
                await Post("CommitFileBlocksUpload, FileName a number", "CommitFileBlocksUpload",
                    Body(("FileName", 1), ("MimeType", "text/plain"), ("BlockList", new JsonArray(BlockId)), ("FileContinuationToken", upload)));
                await Post("CommitFileBlocksUpload, FileContinuationToken a number", "CommitFileBlocksUpload",
                    Body(("FileName", "f6c5a.txt"), ("MimeType", "text/plain"), ("BlockList", new JsonArray(BlockId)), ("FileContinuationToken", 1)));
                await Post("CommitFileBlocksUpload, FileName with an annotation", "CommitFileBlocksUpload",
                    Body(("FileName", "f6c5a.txt"), ("FileName@odata.type", "Edm.String"), ("MimeType", "text/plain"), ("BlockList", new JsonArray(BlockId)),
                        ("FileContinuationToken", upload)));
                await Post("CommitFileBlocksUpload, BlockList with an annotation", "CommitFileBlocksUpload",
                    Body(("FileName", "f6c5a.txt"), ("MimeType", "text/plain"), ("BlockList", new JsonArray(BlockId)), ("BlockList@odata.type", "Collection(Edm.String)"),
                        ("FileContinuationToken", upload)));
                await Post("CommitFileBlocksUpload, FileContinuationToken with an annotation", "CommitFileBlocksUpload",
                    Body(("FileName", "f6c5a.txt"), ("MimeType", "text/plain"), ("BlockList", new JsonArray(BlockId)), ("FileContinuationToken", upload),
                        ("FileContinuationToken@odata.type", "Edm.String")));
                await Post("CommitFileBlocksUpload, no body", "CommitFileBlocksUpload", null);
                await Post("CommitFileBlocksUpload, the name in another casing", "commitfileblocksupload", CommitBody("f6c5a-token"));

                // ---- InitializeFileBlocksDownload
                await Post("InitializeFileBlocksDownload", "InitializeFileBlocksDownload", InitDownloadBody(fileRow));
                await Post("InitializeFileBlocksDownload, an unknown parameter", "InitializeFileBlocksDownload",
                    Body(("Target", TargetOf(fileRow)), ("FileAttributeName", Doc), ("Foo", 1)));
                await Post("InitializeFileBlocksDownload, Target missing", "InitializeFileBlocksDownload", Body(("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksDownload, FileAttributeName missing", "InitializeFileBlocksDownload", Body(("Target", TargetOf(fileRow))));
                await Post("InitializeFileBlocksDownload, Target null", "InitializeFileBlocksDownload", Body(("Target", null), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksDownload, FileAttributeName null", "InitializeFileBlocksDownload", Body(("Target", TargetOf(fileRow)), ("FileAttributeName", null)));
                await Post("InitializeFileBlocksDownload, FileAttributeName a number", "InitializeFileBlocksDownload", Body(("Target", TargetOf(fileRow)), ("FileAttributeName", 1)));
                await Post("InitializeFileBlocksDownload, Target with an annotation", "InitializeFileBlocksDownload",
                    Body(("Target", TargetOf(fileRow)), ("Target@odata.type", $"#{Ns}.{Table}"), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksDownload, Target given twice", "InitializeFileBlocksDownload",
                    $$"""{"Target":{{TargetOf(missing).ToJsonString()}},"Target":{{TargetOf(fileRow).ToJsonString()}},"FileAttributeName":"{{Doc}}"}""");
                await Post("InitializeFileBlocksDownload, FileAttributeName given twice", "InitializeFileBlocksDownload",
                    $$"""{"Target":{{TargetOf(fileRow).ToJsonString()}},"FileAttributeName":"{{Pic}}","FileAttributeName":"{{Doc}}"}""");
                await Post("InitializeFileBlocksDownload, a row without a file", "InitializeFileBlocksDownload", InitDownloadBody(row));
                await Post("InitializeFileBlocksDownload, a row that does not exist", "InitializeFileBlocksDownload", InitDownloadBody(missing));
                await Post("InitializeFileBlocksDownload, Target of an unknown table", "InitializeFileBlocksDownload",
                    Body(("Target", new JsonObject { ["@odata.type"] = $"{Ns}.new_f6c5anosuch", ["new_f6c5anosuchid"] = fileRow.ToString("D") }), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksDownload, Target with another property", "InitializeFileBlocksDownload",
                    Body(("Target", new JsonObject { ["@odata.type"] = $"{Ns}.{Table}", [TableId] = fileRow.ToString("D"), ["new_name"] = "x" }), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksDownload, Target without its key", "InitializeFileBlocksDownload",
                    Body(("Target", new JsonObject { ["@odata.type"] = $"{Ns}.{Table}" }), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksDownload, Target without @odata.type", "InitializeFileBlocksDownload",
                    Body(("Target", new JsonObject { [TableId] = fileRow.ToString("D") }), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksDownload, Target a string", "InitializeFileBlocksDownload",
                    Body(("Target", $"{Table}({fileRow:D})"), ("FileAttributeName", Doc)));
                await Post("InitializeFileBlocksDownload, FileAttributeName with an annotation", "InitializeFileBlocksDownload",
                    Body(("Target", TargetOf(fileRow)), ("FileAttributeName", Doc), ("FileAttributeName@odata.type", "Edm.String")));
                await Post("InitializeFileBlocksDownload, no body", "InitializeFileBlocksDownload", null);
                await Post("InitializeFileBlocksDownload, the name in another casing", "initializefileblocksdownload", InitDownloadBody(fileRow));

                // ---- DownloadBlock
                await Post("DownloadBlock", "DownloadBlock", DownloadBlockBody(download));
                await Post("DownloadBlock, an unknown parameter", "DownloadBlock",
                    Body(("Offset", 0), ("BlockLength", 600), ("FileContinuationToken", download), ("Foo", 1)));
                await Post("DownloadBlock, Offset missing", "DownloadBlock", Body(("BlockLength", 600), ("FileContinuationToken", download)));
                await Post("DownloadBlock, BlockLength missing", "DownloadBlock", Body(("Offset", 0), ("FileContinuationToken", download)));
                await Post("DownloadBlock, FileContinuationToken missing", "DownloadBlock", Body(("Offset", 0), ("BlockLength", 600)));
                await Post("DownloadBlock, Offset null", "DownloadBlock", Body(("Offset", null), ("BlockLength", 600), ("FileContinuationToken", download)));
                await Post("DownloadBlock, BlockLength null", "DownloadBlock", Body(("Offset", 0), ("BlockLength", null), ("FileContinuationToken", download)));
                await Post("DownloadBlock, FileContinuationToken null", "DownloadBlock", Body(("Offset", 0), ("BlockLength", 600), ("FileContinuationToken", null)));
                await Post("DownloadBlock, Offset a string", "DownloadBlock", Body(("Offset", "0"), ("BlockLength", 600), ("FileContinuationToken", download)));
                await Post("DownloadBlock, Offset a string with IEEE754Compatible=true", "DownloadBlock",
                    Body(("Offset", "0"), ("BlockLength", 600), ("FileContinuationToken", download)), Ieee754);
                await Post("DownloadBlock, Offset not a number with IEEE754Compatible=true", "DownloadBlock",
                    Body(("Offset", "f6c5a"), ("BlockLength", 600), ("FileContinuationToken", download)), Ieee754);
                await Post("DownloadBlock, Offset a fraction", "DownloadBlock", Body(("Offset", 0.5), ("BlockLength", 600), ("FileContinuationToken", download)));
                await Post("DownloadBlock, Offset negative", "DownloadBlock", DownloadBlockBody(download, -1));
                await Post("DownloadBlock, BlockLength zero", "DownloadBlock", DownloadBlockBody(download, 0, 0));
                await Post("DownloadBlock, BlockLength beyond Int32", "DownloadBlock", DownloadBlockBody(download, 0, 5000000000L));
                await Post("DownloadBlock, Offset past the end", "DownloadBlock", DownloadBlockBody(download, 601, 10));
                await Post("DownloadBlock, BlockLength with an annotation", "DownloadBlock",
                    Body(("Offset", 0), ("BlockLength", 600), ("BlockLength@odata.type", "Edm.Int64"), ("FileContinuationToken", download)));
                await Post("DownloadBlock, Offset given twice", "DownloadBlock",
                    $$"""{"Offset":100,"Offset":0,"BlockLength":600,"FileContinuationToken":"{{download}}"}""");
                await Post("DownloadBlock, BlockLength given twice", "DownloadBlock",
                    $$"""{"Offset":0,"BlockLength":10,"BlockLength":600,"FileContinuationToken":"{{download}}"}""");
                await Post("DownloadBlock, FileContinuationToken given twice", "DownloadBlock",
                    $$"""{"Offset":0,"BlockLength":600,"FileContinuationToken":"f6c5a-token","FileContinuationToken":"{{download}}"}""");
                await Post("DownloadBlock, an unknown token", "DownloadBlock", DownloadBlockBody("f6c5a-token"));
                await Post("DownloadBlock, the upload token", "DownloadBlock", DownloadBlockBody(upload));
                await Post("DownloadBlock, BlockLength a string", "DownloadBlock", Body(("Offset", 0), ("BlockLength", "600"), ("FileContinuationToken", download)));
                await Post("DownloadBlock, FileContinuationToken a number", "DownloadBlock", Body(("Offset", 0), ("BlockLength", 600), ("FileContinuationToken", 1)));
                await Post("DownloadBlock, Offset with an annotation", "DownloadBlock",
                    Body(("Offset", 0), ("Offset@odata.type", "Edm.Int64"), ("BlockLength", 600), ("FileContinuationToken", download)));
                await Post("DownloadBlock, FileContinuationToken with an annotation", "DownloadBlock",
                    Body(("Offset", 0), ("BlockLength", 600), ("FileContinuationToken", download), ("FileContinuationToken@odata.type", "Edm.String")));
                await Post("DownloadBlock, no body", "DownloadBlock", null);
                await Post("DownloadBlock, the name in another casing", "downloadblock", DownloadBlockBody(download));

                // ---- DeleteFile
                await Post("DeleteFile", "DeleteFile", DeleteFileBody(ownFile));
                await Post("DeleteFile, the file deleted already", "DeleteFile", DeleteFileBody(ownFile));
                await Post("DeleteFile, a file that never existed", "DeleteFile", DeleteFileBody(missing));
                await Post("DeleteFile, an unknown parameter", "DeleteFile", Body(("FileId", missing.ToString("D")), ("Foo", 1)));
                await Post("DeleteFile, FileId missing", "DeleteFile", "{}");
                await Post("DeleteFile, FileId null", "DeleteFile", Body(("FileId", null)));
                await Post("DeleteFile, FileId a number", "DeleteFile", Body(("FileId", 1)));
                await Post("DeleteFile, FileId not a GUID", "DeleteFile", Body(("FileId", "f6c5a")));
                await Post("DeleteFile, FileId in braces", "DeleteFile", Body(("FileId", "{" + missing.ToString("D") + "}")));
                await Post("DeleteFile, FileId the empty GUID", "DeleteFile", Body(("FileId", Guid.Empty.ToString("D"))));
                await Post("DeleteFile, FileId with an annotation", "DeleteFile", Body(("FileId", missing.ToString("D")), ("FileId@odata.type", "Edm.Guid")));
                await Post("DeleteFile, an instance annotation", "DeleteFile", Body(("@odata.context", "f6c5a"), ("FileId", missing.ToString("D"))));
                await Post("DeleteFile, FileId given twice", "DeleteFile", $$"""{"FileId":"{{Guid.Empty:D}}","FileId":"{{missing:D}}"}""");
                await Post("DeleteFile, a record id", "DeleteFile", DeleteFileBody(ownRow));
                await Post("DeleteFile, no body", "DeleteFile", null);
                await Post("DeleteFile, the name in another casing", "deletefile", DeleteFileBody(missing));

                // ---- GetTrackingTokenEmail
                await Post("GetTrackingTokenEmail", "GetTrackingTokenEmail", """{"Subject":"f6c5a subject"}""");
                await Post("GetTrackingTokenEmail, an unknown parameter", "GetTrackingTokenEmail", """{"Subject":"f6c5a subject","Foo":1}""");
                await Post("GetTrackingTokenEmail, Subject an object", "GetTrackingTokenEmail", """{"Subject":{"a":1}}""");
                await Post("GetTrackingTokenEmail, Subject a boolean", "GetTrackingTokenEmail", """{"Subject":true}""");
                await Post("GetTrackingTokenEmail, Subject with an annotation", "GetTrackingTokenEmail", """{"Subject":"f6c5a subject","Subject@odata.type":"Edm.String"}""");
                await Post("GetTrackingTokenEmail, Subject given twice", "GetTrackingTokenEmail", """{"Subject":1,"Subject":"f6c5a subject"}""");
                await Post("GetTrackingTokenEmail, no body", "GetTrackingTokenEmail", null);
                await Post("GetTrackingTokenEmail, a body that is not JSON", "GetTrackingTokenEmail", "f6c5a");
                await Post("GetTrackingTokenEmail, the name in another casing", "gettrackingtokenemail", "{}");

                // ---- RetrieveExchangeRate
                await Get("RetrieveExchangeRate", Rate($"TransactionCurrencyId={currency:D}"));
                await Get("RetrieveExchangeRate, a currency that does not exist", Rate($"TransactionCurrencyId={missing:D}"));
                await Get("RetrieveExchangeRate, TransactionCurrencyId missing", Rate(""));
                await Get("RetrieveExchangeRate, no parameter list", Api + "RetrieveExchangeRate");
                await Get("RetrieveExchangeRate, not a GUID", Rate("TransactionCurrencyId=f6c5a"));
                await Get("RetrieveExchangeRate, the empty GUID", Rate($"TransactionCurrencyId={Guid.Empty:D}"));
                await Get("RetrieveExchangeRate, in braces", Rate($"TransactionCurrencyId={{{currency:D}}}"));
                await Get("RetrieveExchangeRate, quoted", Rate($"TransactionCurrencyId='{currency:D}'"));
                await Get("RetrieveExchangeRate, an alias with a quoted value", Rate("TransactionCurrencyId=@p1", $"?@p1='{currency:D}'"));
                await Get("RetrieveExchangeRate, an alias the query lacks", Rate("TransactionCurrencyId=@p1"));
                await Get("RetrieveExchangeRate, an empty alias", Rate("TransactionCurrencyId=@p1", "?@p1="));
                await Get("RetrieveExchangeRate, given twice", Rate($"TransactionCurrencyId={currency:D},TransactionCurrencyId={currency:D}"));
                await Get("RetrieveExchangeRate, an unknown parameter", Rate($"TransactionCurrencyId={currency:D},Foo=1"));
                await Get("RetrieveExchangeRate, the parameter in another casing", Rate($"transactioncurrencyid={currency:D}"));
                await Get("RetrieveExchangeRate, the name in another casing", $"{Api}retrieveexchangerate(TransactionCurrencyId={currency:D})");
                await dump.CaseAsync("RetrieveExchangeRate, called with POST", HttpMethod.Post, Api + "RetrieveExchangeRate", "{}", Json, objectId, as_);

                // ---- RetrieveFormattedImportJobResults
                await Get("RetrieveFormattedImportJobResults", Results($"ImportJobId={job:D}"));
                await Get("RetrieveFormattedImportJobResults, a job that does not exist", Results($"ImportJobId={missing:D}"));
                await Get("RetrieveFormattedImportJobResults, ImportJobId missing", Results(""));
                await Get("RetrieveFormattedImportJobResults, no parameter list", Api + "RetrieveFormattedImportJobResults");
                await Get("RetrieveFormattedImportJobResults, not a GUID", Results("ImportJobId=f6c5a"));
                await Get("RetrieveFormattedImportJobResults, the empty GUID", Results($"ImportJobId={Guid.Empty:D}"));
                await Get("RetrieveFormattedImportJobResults, quoted", Results($"ImportJobId='{job:D}'"));
                await Get("RetrieveFormattedImportJobResults, an alias the query lacks", Results("ImportJobId=@p1"));
                await Get("RetrieveFormattedImportJobResults, an alias with a value that is not a GUID", Results("ImportJobId=@p1", "?@p1=f6c5a"));
                await Get("RetrieveFormattedImportJobResults, given twice", Results($"ImportJobId={job:D},ImportJobId={job:D}"));
                await Get("RetrieveFormattedImportJobResults, an unknown parameter", Results($"ImportJobId={job:D},Foo=1"));
                await Get("RetrieveFormattedImportJobResults, the parameter in another casing", Results($"importjobid={job:D}"));
                await Get("RetrieveFormattedImportJobResults, the id of another table", Results($"ImportJobId={row:D}"));
                await Get("RetrieveFormattedImportJobResults, the name in another casing", $"{Api}retrieveformattedimportjobresults(ImportJobId={job:D})");

                // ---- CloneAsPatch and CloneAsSolution
                foreach (var name in new[] { "CloneAsPatch", "CloneAsSolution" })
                {
                    await Post(name + ", an empty body", name, "");
                    await Post(name + ", no body", name, null);
                    await Post(name + ", an empty object", name, "{}");
                    await Post(name + ", a body with parameters", name, """{"ParentSolutionUniqueName":"f6c5a","DisplayName":"f6c5a","VersionNumber":"1.0.0.1"}""");
                    await Post(name + ", a body that is not JSON", name, "f6c5a");
                    await Post(name + ", the name in another casing", name.ToLowerInvariant(), "{}");
                }

                // ---- SetAutoNumberSeed
                await Post("SetAutoNumberSeed", "SetAutoNumberSeed", SeedBody(Table, Code, 1000));
                await Post("SetAutoNumberSeed, an unknown parameter", "SetAutoNumberSeed",
                    Body(("EntityName", Table), ("AttributeName", Code), ("Value", 1000), ("Foo", 1)));
                await Post("SetAutoNumberSeed, EntityName missing", "SetAutoNumberSeed", Body(("AttributeName", Code), ("Value", 1000)));
                await Post("SetAutoNumberSeed, AttributeName missing", "SetAutoNumberSeed", Body(("EntityName", Table), ("Value", 1000)));
                await Post("SetAutoNumberSeed, Value missing", "SetAutoNumberSeed", Body(("EntityName", Table), ("AttributeName", Code)));
                await Post("SetAutoNumberSeed, EntityName null", "SetAutoNumberSeed", Body(("EntityName", null), ("AttributeName", Code), ("Value", 1000)));
                await Post("SetAutoNumberSeed, AttributeName null", "SetAutoNumberSeed", Body(("EntityName", Table), ("AttributeName", null), ("Value", 1000)));
                await Post("SetAutoNumberSeed, Value null", "SetAutoNumberSeed", SeedBody(Table, Code, null));
                await Post("SetAutoNumberSeed, EntityName a number", "SetAutoNumberSeed", Body(("EntityName", 1), ("AttributeName", Code), ("Value", 1000)));
                await Post("SetAutoNumberSeed, AttributeName a number", "SetAutoNumberSeed", Body(("EntityName", Table), ("AttributeName", 1), ("Value", 1000)));
                await Post("SetAutoNumberSeed, EntityName with an annotation", "SetAutoNumberSeed",
                    Body(("EntityName", Table), ("EntityName@odata.type", "Edm.String"), ("AttributeName", Code), ("Value", 1000)));
                await Post("SetAutoNumberSeed, AttributeName with an annotation", "SetAutoNumberSeed",
                    Body(("EntityName", Table), ("AttributeName", Code), ("AttributeName@odata.type", "Edm.String"), ("Value", 1000)));
                await Post("SetAutoNumberSeed, Value a string", "SetAutoNumberSeed", SeedBody(Table, Code, "1000"));
                await Post("SetAutoNumberSeed, Value not a number with IEEE754Compatible=true", "SetAutoNumberSeed", SeedBody(Table, Code, "f6c5a"), Ieee754);
                await Post("SetAutoNumberSeed, Value a fraction", "SetAutoNumberSeed", SeedBody(Table, Code, 1.5));
                await Post("SetAutoNumberSeed, Value negative", "SetAutoNumberSeed", SeedBody(Table, Code, -1));
                await Post("SetAutoNumberSeed, Value with an annotation", "SetAutoNumberSeed",
                    Body(("EntityName", Table), ("AttributeName", Code), ("Value", 1000), ("Value@odata.type", "Edm.Int64")));
                await Post("SetAutoNumberSeed, EntityName given twice", "SetAutoNumberSeed",
                    $$"""{"EntityName":"account","EntityName":"{{Table}}","AttributeName":"{{Code}}","Value":1000}""");
                await Post("SetAutoNumberSeed, AttributeName given twice", "SetAutoNumberSeed",
                    $$"""{"EntityName":"{{Table}}","AttributeName":"{{Text}}","AttributeName":"{{Code}}","Value":1000}""");
                await Post("SetAutoNumberSeed, Value given twice", "SetAutoNumberSeed",
                    $$"""{"EntityName":"{{Table}}","AttributeName":"{{Code}}","Value":-1,"Value":1000}""");
                await Post("SetAutoNumberSeed, an unknown table", "SetAutoNumberSeed", SeedBody("new_f6c5anosuch", Code, 1000));
                await Post("SetAutoNumberSeed, an unknown column", "SetAutoNumberSeed", SeedBody(Table, "new_nosuch", 1000));
                foreach (var column in new[] { Text, Memo, Whole, Doc, Pic, "new_name", TableId })
                    await Post("SetAutoNumberSeed, the column " + column, "SetAutoNumberSeed", SeedBody(Table, column, 1000));
                await Post("SetAutoNumberSeed, EntityName empty", "SetAutoNumberSeed", SeedBody("", Code, 1000));
                await Post("SetAutoNumberSeed, no body", "SetAutoNumberSeed", null);
                await Post("SETAUTONUMBERSEED, the name in upper case", "SETAUTONUMBERSEED", SeedBody(Table, Code, 1000));

                // ---- GetAutoNumberSeed and GetNextAutoNumberValue
                foreach (var function in new[] { "GetAutoNumberSeed", "GetNextAutoNumberValue" })
                {
                    await Get(function, Seed(function, $"EntityName='{Table}',AttributeName='{Code}'"));
                    await Get(function + ", EntityName missing", Seed(function, $"AttributeName='{Code}'"));
                    await Get(function + ", AttributeName missing", Seed(function, $"EntityName='{Table}'"));
                    await Get(function + ", no parameter", Seed(function, ""));
                    await Get(function + ", no parameter list", Api + function);
                    await Get(function + ", EntityName given twice", Seed(function, $"EntityName='account',EntityName='{Table}',AttributeName='{Code}'"));
                    await Get(function + ", AttributeName given twice", Seed(function, $"EntityName='{Table}',AttributeName='{Text}',AttributeName='{Code}'"));
                    await Get(function + ", an unknown parameter", Seed(function, $"EntityName='{Table}',AttributeName='{Code}',Foo='x'"));
                    await Get(function + ", the parameter in another casing", Seed(function, $"entityname='{Table}',AttributeName='{Code}'"));
                    await Get(function + ", a value unquoted", Seed(function, $"EntityName={Table},AttributeName='{Code}'"));
                    await Get(function + ", a value double-quoted", Seed(function, $"EntityName=\"{Table}\",AttributeName='{Code}'"));
                    await Get(function + ", a parameter without a value", Seed(function, $"EntityName,AttributeName='{Code}'"));
                    await Get(function + ", an alias the query lacks", Seed(function, $"EntityName=@e,AttributeName='{Code}'"));
                    await Get(function + ", an empty alias", Seed(function, $"EntityName=@e,AttributeName='{Code}'", "?@e="));
                    await Get(function + ", an alias of an empty quoted value", Seed(function, $"EntityName=@e,AttributeName='{Code}'", "?@e=''"));
                    await Get(function + ", an empty quoted value", Seed(function, $"EntityName='',AttributeName='{Code}'"));
                    await Get(function + ", an unknown table", Seed(function, $"EntityName='new_f6c5anosuch',AttributeName='{Code}'"));
                    await Get(function + ", an unknown column", Seed(function, $"EntityName='{Table}',AttributeName='new_nosuch'"));
                    foreach (var column in new[] { Text, Memo, Whole, Doc, Pic })
                        await Get(function + ", the column " + column, Seed(function, $"EntityName='{Table}',AttributeName='{column}'"));
                    await Get(function + ", a quote in a value", Seed(function, $"EntityName='new_f6c5a''seed',AttributeName='{Code}'"));
                    await Get(function + ", the name in another casing", Seed(function.ToLowerInvariant(), $"EntityName='{Table}',AttributeName='{Code}'"));
                    await dump.CaseAsync(function + ", called with POST", HttpMethod.Post, Api + function, SeedBody(Table, Code, 1000), Json, objectId, as_);
                }
            }

            // ---- $batch
            dump.Section("batch");
            const string Batch = "batch_f6c5a", ChangeSet = "changeset_f6c5a";
            static string Part(string method, string url, string? json) =>
                "Content-Type: application/http\r\nContent-Transfer-Encoding: binary\r\nContent-ID: 1\r\n\r\n" + $"{method} {url} HTTP/1.1\r\n"
                + (json is null ? "\r\n" : $"Content-Type: application/json\r\n\r\n{json}\r\n");
            static string InChangeSet(string part) =>
                $"--{Batch}\r\nContent-Type: multipart/mixed; boundary={ChangeSet}\r\n\r\n--{ChangeSet}\r\n" + part + $"--{ChangeSet}--\r\n--{Batch}--\r\n";
            static string Outside(string part) => $"--{Batch}\r\n" + part + $"--{Batch}--\r\n";
            var batchType = $"multipart/mixed; boundary=\"{Batch}\"";
            var batchFiles = new List<Guid>();
            for (var i = 0; i < 2; i++) batchFiles.Add((await world.FileRowAsync("row with a file for the batch " + I(i))).File);
            (string Label, string Method, Func<int, string> Url, Func<int, string?> Body)[] forms =
            [
                ("InitializeFileBlocksUpload", "POST", _ => Api + "InitializeFileBlocksUpload", _ => InitUploadBody(row)),
                ("UploadBlock", "POST", _ => Api + "UploadBlock", _ => UploadBlockBody(upload)),
                ("CommitFileBlocksUpload", "POST", _ => Api + "CommitFileBlocksUpload", _ => CommitBody("f6c5a-token")),
                ("InitializeFileBlocksDownload", "POST", _ => Api + "InitializeFileBlocksDownload", _ => InitDownloadBody(fileRow)),
                ("DownloadBlock", "POST", _ => Api + "DownloadBlock", _ => DownloadBlockBody(download)),
                ("DeleteFile", "POST", _ => Api + "DeleteFile", i => DeleteFileBody(batchFiles[i])),
                ("SetAutoNumberSeed", "POST", _ => Api + "SetAutoNumberSeed", _ => SeedBody(Table, Code, 1000)),
                ("GetAutoNumberSeed", "GET", _ => Seed("GetAutoNumberSeed", $"EntityName='{Table}',AttributeName='{Code}'"), _ => null),
                ("GetNextAutoNumberValue", "GET", _ => Seed("GetNextAutoNumberValue", $"EntityName='{Table}',AttributeName='{Code}'"), _ => null),
                ("RetrieveFormattedImportJobResults", "GET", _ => Results($"ImportJobId={job:D}"), _ => null),
                ("RetrieveExchangeRate", "GET", _ => Rate($"TransactionCurrencyId={currency:D}"), _ => null),
                ("GetTrackingTokenEmail", "POST", _ => Api + "GetTrackingTokenEmail", _ => """{"Subject":"f6c5a subject"}"""),
                ("CloneAsPatch", "POST", _ => Api + "CloneAsPatch", _ => "{}"),
                ("CloneAsSolution", "POST", _ => Api + "CloneAsSolution", _ => "{}"),
            ];
            foreach (var (label, method, url, body) in forms)
            {
                await dump.CaseAsync("a change set: " + label, HttpMethod.Post, Api + "$batch", InChangeSet(Part(method, url(0), body(0))), batchType);
                await dump.CaseAsync("a batch request outside a change set: " + label, HttpMethod.Post, Api + "$batch", Outside(Part(method, url(1), body(1))), batchType);
            }
            dump.Text.Append(await SequenceAsync(kit));

            // ---- through the organization service's SDK member
            dump.Section("organization service");
            await RestartAsync(kit, 1000);
            var lockedFiles = new List<Guid>();
            for (var i = 0; i < 2; i++) lockedFiles.Add((await world.FileRowAsync("row with a file for the SDK member " + I(i))).File);
            IEnumerable<(string Label, Func<OrganizationService, Task<OrganizationResponse>> Call)> Calls(int i) =>
            [
                ("InitializeFileBlocksUpload", s => s.ExecuteAsync(new InitializeFileBlocksUploadRequest
                    { Target = new EntityReference(Table, row), FileAttributeName = Doc, FileName = "f6c5a.txt" })),
                ("UploadBlock", s => s.ExecuteAsync(new UploadBlockRequest { FileContinuationToken = upload, BlockId = BlockId, BlockData = Small })),
                ("CommitFileBlocksUpload", s => s.ExecuteAsync(new CommitFileBlocksUploadRequest
                    { FileContinuationToken = "f6c5a-token", BlockList = [BlockId], FileName = "f6c5a.txt", MimeType = "text/plain" })),
                ("InitializeFileBlocksDownload", s => s.ExecuteAsync(new InitializeFileBlocksDownloadRequest
                    { Target = new EntityReference(Table, fileRow), FileAttributeName = Doc })),
                ("DownloadBlock", s => s.ExecuteAsync(new DownloadBlockRequest { FileContinuationToken = download, Offset = 0, BlockLength = 600 })),
                ("DeleteFile", s => s.ExecuteAsync(new DeleteFileRequest { FileId = lockedFiles[i] })),
                ("SetAutoNumberSeed", s => s.ExecuteAsync(new SetAutoNumberSeedRequest { EntityName = Table, AttributeName = Code, Value = 1000 })),
                ("GetAutoNumberSeed", s => s.ExecuteAsync(new GetAutoNumberSeedRequest { EntityName = Table, AttributeName = Code })),
                ("GetNextAutoNumberValue", s => s.ExecuteAsync(new GetNextAutoNumberValueRequest { EntityName = Table, AttributeName = Code })),
                ("RetrieveFormattedImportJobResults", s => s.ExecuteAsync(new OrganizationRequest("RetrieveFormattedImportJobResults") { ["ImportJobId"] = job })),
                ("RetrieveExchangeRate", s => s.ExecuteAsync(new OrganizationRequest("RetrieveExchangeRate") { ["TransactionCurrencyId"] = currency })),
                ("GetTrackingTokenEmail", s => s.ExecuteAsync(new OrganizationRequest("GetTrackingTokenEmail") { ["Subject"] = "f6c5a subject" })),
                ("CloneAsPatch", s => s.ExecuteAsync(new OrganizationRequest("CloneAsPatch"))),
                ("CloneAsSolution", s => s.ExecuteAsync(new OrganizationRequest("CloneAsSolution"))),
            ];
            async Task ServiceAsync(string section, OrganizationService service, int i)
            {
                dump.Text.Append("=== ").Append(section).Append(" ===\n");
                foreach (var (label, call) in Calls(i)) dump.Line(label + ": " + await SdkOutcomeAsync(() => call(service)));
            }
            var migrationLock = new Xrmd.Admin.Migration.MigrationLock();
            migrationLock.Set(world.Take("migration run"));
            await ServiceAsync("under the migration lock", new WebApiFileProbeTests(fx, output).LockedService(kit, migrationLock), 0);
            var (inSet, changeSet) = TestServices.NewOrganizationServiceInChangeSet(kit.Services, fx.AdminObjectId);
            try
            {
                await changeSet.BeginAsync(CancellationToken.None);
                await ServiceAsync("in a change set", inSet, 1);
            }
            finally
            {
                await changeSet.DisposeAsync();
            }
            dump.Text.Append(await SequenceAsync(kit));

            dump.Text.Append("=== the names in other casings ===\n");
            var admin = kit.Admin;
            foreach (var name in new[]
                     {
                         "deleteFile", "DELETEFILE", "retrieveExchangeRate", "gettrackingtokenemail", "retrieveformattedimportjobresults", "cloneAsPatch",
                         "CLONEASSOLUTION", "initializefileblocksupload",
                     })
            {
                var request = new OrganizationRequest(name);
                switch (name.ToLowerInvariant())
                {
                    case "deletefile": request["FileId"] = missing; break;
                    case "retrieveexchangerate": request["TransactionCurrencyId"] = currency; break;
                    case "gettrackingtokenemail": request["Subject"] = "f6c5a subject"; break;
                    case "retrieveformattedimportjobresults": request["ImportJobId"] = job; break;
                    case "initializefileblocksupload":
                        request["Target"] = new EntityReference(Table, row);
                        request["FileAttributeName"] = Doc;
                        request["FileName"] = "f6c5a.txt";
                        break;
                }
                dump.Line(name + ": " + await SdkOutcomeAsync(() => admin.ExecuteAsync(request)));
            }

            dump.Text.Append("=== the autonumber messages ===\n");
            foreach (var name in new[] { "SetAutoNumberSeed", "GetAutoNumberSeed", "GetNextAutoNumberValue" })
            {
                var seeds = name == "SetAutoNumberSeed";
                foreach (var (label, parameters) in new (string, (string, object?)[])[]
                         {
                             ("valid", [("EntityName", Table), ("AttributeName", Code), ("Value", 1000L)]),
                             ("EntityName missing", [("AttributeName", Code), ("Value", 1000L)]),
                             ("AttributeName missing", [("EntityName", Table), ("Value", 1000L)]),
                             ("Value missing", [("EntityName", Table), ("AttributeName", Code)]),
                             ("no parameter", []),
                             ("EntityName null", [("EntityName", null), ("AttributeName", Code), ("Value", 1000L)]),
                             ("AttributeName null", [("EntityName", Table), ("AttributeName", null), ("Value", 1000L)]),
                             ("Value null", [("EntityName", Table), ("AttributeName", Code), ("Value", null)]),
                             ("EntityName empty", [("EntityName", ""), ("AttributeName", Code), ("Value", 1000L)]),
                             ("EntityName an EntityReference", [("EntityName", new EntityReference(Table, row)), ("AttributeName", Code), ("Value", 1000L)]),
                             ("AttributeName a number", [("EntityName", Table), ("AttributeName", 1), ("Value", 1000L)]),
                             ("Value an Int32", [("EntityName", Table), ("AttributeName", Code), ("Value", 1000)]),
                             ("Value a string", [("EntityName", Table), ("AttributeName", Code), ("Value", "1000")]),
                             ("Value a decimal", [("EntityName", Table), ("AttributeName", Code), ("Value", 1000m)]),
                             ("Value a short", [("EntityName", Table), ("AttributeName", Code), ("Value", (short)1000)]),
                             ("Value negative", [("EntityName", Table), ("AttributeName", Code), ("Value", -1L)]),
                             ("Value the largest Int64", [("EntityName", Table), ("AttributeName", Code), ("Value", long.MaxValue)]),
                             ("an unknown parameter", [("EntityName", Table), ("AttributeName", Code), ("Value", 1000L), ("Foo", 1)]),
                             ("an unknown table", [("EntityName", "new_f6c5anosuch"), ("AttributeName", Code), ("Value", 1000L)]),
                             ("an unknown column", [("EntityName", Table), ("AttributeName", "new_nosuch"), ("Value", 1000L)]),
                             ("the column " + Text, [("EntityName", Table), ("AttributeName", Text), ("Value", 1000L)]),
                             ("the column " + Memo, [("EntityName", Table), ("AttributeName", Memo), ("Value", 1000L)]),
                             ("the column " + Whole, [("EntityName", Table), ("AttributeName", Whole), ("Value", 1000L)]),
                             ("the column " + Doc, [("EntityName", Table), ("AttributeName", Doc), ("Value", 1000L)]),
                             ("the column " + Pic, [("EntityName", Table), ("AttributeName", Pic), ("Value", 1000L)]),
                             ("the column new_name", [("EntityName", Table), ("AttributeName", "new_name"), ("Value", 1000L)]),
                             ("the column " + TableId, [("EntityName", Table), ("AttributeName", TableId), ("Value", 1000L)]),
                             ("the table and the column in upper case", [("EntityName", Table.ToUpperInvariant()), ("AttributeName", Code.ToUpperInvariant()), ("Value", 1000L)]),
                         })
                {
                    if (!seeds && label.StartsWith("Value", StringComparison.Ordinal)) continue;
                    var request = new OrganizationRequest(name);
                    foreach (var (key, value) in parameters) if (seeds || key != "Value") request[key] = value;
                    dump.Line($"{name}, {label}: " + await SdkOutcomeAsync(() => admin.ExecuteAsync(request)));
                }
                dump.Text.Append(await SequenceAsync(kit));
            }
            dump.Text.Append(await WebApiBulkProbeTests.OrderedJobsAsync(kit, jobsAtStart));
        }
        finally
        {
            await StepsAsync(world.ForgetAsync, () => ForgetStagingAsync(kit, staging), () => ForgetJobsAsync(kit, jobsAtStart));
        }
        CoreDump.AssertGolden("faults.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Faults_are_todays));
    }

    // ==== the routes on the door ===================================================================================================

    /// <summary>
    /// The door path of <see cref="Xrmd.WebApi.ActionController"/> (<c>DoorRequest</c>, <c>ToDoorRequest</c>, <c>ResponseJson</c>, the
    /// model <c>Respond</c>, the three function handlers, <c>ToStringFunctionParameters</c> and the patch handler) and the types the
    /// compiler made for those members (the async members' state machines, the lambdas' closures) name no SDK type in any member's
    /// signature, field, property, event or local variable, by the walk of <c>WebApiFunctionProbeTests.Function_routes_name_no_sdk_type</c>
    /// (S.2f6c5a, Decision 6).
    /// </summary>
    [Fact]
    public void Unbound_routes_name_no_sdk_type()
    {
        const System.Reflection.BindingFlags Declared = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly;
        static IEnumerable<Type> Named(Type type) =>
            new[] { type }.Concat(type.IsGenericType ? type.GetGenericArguments().SelectMany(Named) : [])
                .Concat(type.HasElementType ? Named(type.GetElementType()!) : []);
        static bool IsSdk(Type type) => type.Namespace is { } ns
            && (ns == "Microsoft.Xrm.Sdk" || ns.StartsWith("Microsoft.Xrm.Sdk.", StringComparison.Ordinal)
                || ns == "Microsoft.Crm.Sdk" || ns.StartsWith("Microsoft.Crm.Sdk.", StringComparison.Ordinal));
        static IEnumerable<Type> Nested(Type type) =>
            new[] { type }.Concat(type.GetNestedTypes(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).SelectMany(Nested));

        var route = typeof(Xrmd.WebApi.ActionController);
        string[] doorPath =
        [
            "DoorRequest", "ToDoorRequest", "ResponseJson", "Respond", "RetrieveFormattedImportJobResultsAsync", "RetrieveExchangeRateAsync",
            "StringFunctionAsync", "ToStringFunctionParameters", "PatchAsync",
        ];
        bool OfDoorPath(string name) => doorPath.Any(d => name.StartsWith("<" + d + ">", StringComparison.Ordinal));
        var walked = new List<(Type Type, System.Reflection.MemberInfo Member)>();
        foreach (var name in doorPath)
        {
            var declared = route.GetMember(name, Declared)
                .Where(m => name != "Respond" || ((System.Reflection.MethodInfo)m).GetParameters().Last().ParameterType == typeof(Xrmd.Model.Messages.Response))
                .ToList();
            declared.Should().NotBeEmpty("ActionController declares {0}", name);
            walked.AddRange(declared.Select(m => (route, m)));
        }
        var compilerTypes = Nested(route).Where(t => t != route && t.Name.StartsWith('<')).ToList();
        foreach (var type in compilerTypes)
        {
            var members = type.GetMembers(Declared);
            if (type.Name == "<>c")
            {
                // The class's shared lambdas: those of a door path member, with their cached delegates (<>9__{n} for <{member}>b__{n}).
                var lambdas = members.OfType<System.Reflection.MethodInfo>().Where(m => OfDoorPath(m.Name)).ToList();
                var suffixes = lambdas.Select(m => m.Name[(m.Name.IndexOf(">b__", StringComparison.Ordinal) + 4)..]).ToHashSet(StringComparer.Ordinal);
                walked.AddRange(lambdas.Select(m => (type, (System.Reflection.MemberInfo)m)));
                walked.AddRange(members.OfType<System.Reflection.FieldInfo>()
                    .Where(f => f.Name.StartsWith("<>9__", StringComparison.Ordinal) && suffixes.Contains(f.Name[5..])).Select(f => (type, (System.Reflection.MemberInfo)f)));
            }
            else if (OfDoorPath(type.Name) || members.Any(m => m is System.Reflection.MethodInfo && OfDoorPath(m.Name)))
                walked.AddRange(members.Select(m => (type, m))); // a state machine or a closure of a door path member
        }
        walked.Should().Contain(w => w.Type.Name.Contains("d__", StringComparison.Ordinal), "the async members' state machines are walked too");

        var found = new List<string>();
        foreach (var (type, member) in walked)
        {
            IEnumerable<Type> named = member switch
            {
                System.Reflection.MethodBase method => method.GetParameters().Select(p => p.ParameterType)
                    .Concat(method is System.Reflection.MethodInfo info ? [info.ReturnType] : [])
                    .Concat(method.GetMethodBody()?.LocalVariables.Select(l => l.LocalType) ?? []),
                System.Reflection.FieldInfo field => [field.FieldType],
                System.Reflection.PropertyInfo property => [property.PropertyType],
                System.Reflection.EventInfo e => [e.EventHandlerType!],
                _ => [],
            };
            found.AddRange(named.SelectMany(Named).Where(IsSdk).Select(t => $"{type.FullName}.{member.Name}: {t.FullName}"));
        }
        output.WriteLine($"members walked: {walked.Count}");
        walked.Count.Should().BeGreaterThanOrEqualTo(UnboundMembersFloor, "every member of the door path is walked");
        found.Distinct().Should().BeEmpty("the routes of the fourteen operations run on the model door and the model values");
    }

    /// <summary>The number of members <see cref="Unbound_routes_name_no_sdk_type"/> walks, as measured when the routes moved to the door.</summary>
    private const int UnboundMembersFloor = 85;

    /// <summary>
    /// The names of <see cref="Xrmd.WebApi.ActionController"/>'s <c>DoorMessage</c>, the only names its <c>DoorRequest</c> gives a model
    /// request (see <c>WebApiUnboundModelTests.Unbound_routes_build_only_door_requests</c>), are the fourteen operations of S.2f6c5a and
    /// the four messages of <see cref="WebApiComponentProbeTests"/> (S.2f6c5b1, Decision 6) and the two of
    /// <see cref="WebApiOptionValueProbeTests"/> (S.2f6c5b2, Decision 8). Each of the fourteen is a name the organization service's model
    /// door takes: a request of that name with no parameter is refused with a fault, never answered with the door's
    /// <see cref="NotSupportedException"/>; the door filter of the other six is checked by those classes. One POST of UpdateOptionValue,
    /// now on the door, answers what the SDK member answers for the same request (S.2f6c5b2, Decision 8); one of a solution operation
    /// (DeleteAndPromote), not on the door yet, still reaches the SDK member and answers its fault (S.2f6c5a, Decision 6).
    /// </summary>
    [Fact]
    public async Task Unbound_routes_send_only_door_messages()
    {
        var enumType = typeof(Xrmd.WebApi.ActionController).GetNestedType("DoorMessage", System.Reflection.BindingFlags.NonPublic);
        enumType.Should().NotBeNull("ActionController names its door messages in one enum");
        enumType!.IsEnum.Should().BeTrue();
        Enum.GetNames(enumType).Should().Equal(Messages.Concat(WebApiComponentProbeTests.Messages).Concat(WebApiOptionValueProbeTests.Messages), "ActionController sends these through ExecuteAsync(Request)");
        var service = TestServices.NewOrganizationService(fx.App.Services, fx.AdminObjectId);
        // PublishXml and PublishAllXml run with no parameter: the four names of WebApiComponentProbeTests are checked there (S.2f6c5b1, Decision 6).
        foreach (var name in Messages)
        {
            Exception? fault = null;
            try
            {
                await service.ExecuteAsync(new Xrmd.Model.Messages.Request { Name = name });
            }
            catch (Exception ex)
            {
                fault = Unwrap(ex);
            }
            (fault is NotSupportedException).Should().BeFalse("the door takes '{0}' (answered {1})", name, fault?.GetType().Name ?? "no fault");
            fault.Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>("'{0}' with no parameter is refused, never run", name);
        }

        await using var kit = await StartAsync(fx);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        foreach (var (action, body, sdk) in new (string, string, OrganizationRequest)[]
                 {
                     ("UpdateOptionValue", Body(("EntityLogicalName", "new_f6c5anosuch"), ("AttributeLogicalName", "new_nosuch"), ("Value", 1)),
                         new OrganizationRequest("UpdateOptionValue") { ["EntityLogicalName"] = "new_f6c5anosuch", ["AttributeLogicalName"] = "new_nosuch", ["Value"] = 1 }),
                     ("DeleteAndPromote", Body(("UniqueName", "f6c5anosuch")),
                         new OrganizationRequest("DeleteAndPromote") { ["UniqueName"] = "f6c5anosuch" }),
                 })
        {
            Exception? expected = null;
            try
            {
                await kit.Admin.ExecuteAsync(sdk);
            }
            catch (Exception ex)
            {
                expected = Unwrap(ex);
            }
            var x = expected.Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>(action).Which;
            var (status, text) = await dump.CaseAsync(action, HttpMethod.Post, Api + action, body, Json);
            ((int)status).Should().Be(x.HttpStatus, action);
            (JsonNode.Parse(text)?["error"]?["message"]?.GetValue<string>()).Should().Be(x.Message, action);
        }
        output.WriteLine(dump.Text.ToString());
    }
}
