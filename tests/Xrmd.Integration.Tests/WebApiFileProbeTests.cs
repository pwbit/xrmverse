using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin.Migration;
using Xrmd.Core;
using Xrmd.Files;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using Row = Xrmd.Integration.Tests.FileMessageProbeTests.Row;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c2, Task 1: the probes of the Web API's file and image column routes (<see cref="Xrmd.WebApi.FileEndpoints"/>: <c>PATCH</c>
/// single and chunked, <c>GET</c> of the property and of <c>$value</c>, <c>DELETE</c>), of their downloads
/// (<see cref="Xrmd.WebApi.FileDownloads"/>) and of <c>/Image/download.aspx</c>, written on the code before those routes send their
/// requests through the organization service's model door; the later tasks keep them green with the goldens unchanged. Each probe
/// writes, per case, the request (method, path, the headers that matter, the body as text or as length and hash) and the answer
/// (status, the headers the route sets, the body as text or as length and hash), then what the case reads behind it (the context
/// dumps of a step, the webhook bodies, the queued contexts, the rows with their sessions, <c>fileattachment</c> rows and blobs), to
/// its own file under <c>tests/fixtures/webapi-file-golden/</c> (<see cref="CoreDump.AssertGolden"/>: written once, never rewritten).
/// Every test runs on the shared organization, on the tables <c>new_f4files</c> and <c>new_f4elastic</c> of
/// <see cref="FileMessageProbeTests"/> (made if missing, kept); every row a probe makes has a fixed id and is removed by its id with its
/// sessions, <c>fileattachment</c> rows and blobs, as is every step, plug-in type, service endpoint, user and role.
/// </summary>
[Collection("xrmd")]
public sealed class WebApiFileProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "webapi-file-golden";
    private const string Api = "/api/data/v9.2/";
    internal const string Files = "new_f4files", Elastic = "new_f4elastic";
    internal const string Doc = "new_doc", Pic = "new_pic", Text = "new_text";
    private const string Partition = "f6c2-partition";
    internal const string DumpType = "Xrmd.TestPlugins.ContextDumpPlugin", BridgeType = "Xrmd.TestPlugins.BridgeProbePlugin",
        EditorType = "Xrmd.TestPlugins.OutputEditorPlugin";
    private const string Octets = "application/octet-stream";

    /// <summary>The five file block messages the routes send, in the order of the plan.</summary>
    internal static readonly string[] Messages =
        ["InitializeFileBlocksUpload", "UploadBlock", "CommitFileBlocksUpload", "InitializeFileBlocksDownload", "DownloadBlock"];

    /// <summary>
    /// A fixed id: <c>d0d0d0d0-0000-4000-8000-0000f6c2{n:D4}</c> (contexts 0100 to 0199, steps 0200 to 0299, faults 0300 to 0599,
    /// answers 0600 to 0699; the tests of Task 2 1000 to 1999, of Task 3 2000 to 2099).
    /// </summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-0000f6c2{n:D4}"));

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    // ==== the bytes ================================================================================================================

    private static byte[] Bytes(int length, byte seed) => [.. Enumerable.Range(0, length).Select(i => (byte)(i * 7 + seed))];

    /// <summary>A 600-byte file (under <c>new_doc</c>'s 1 KB on <c>new_f4files</c>).</summary>
    internal static readonly byte[] Small = Bytes(600, 3);

    /// <summary>A file of one block and one byte (<see cref="FileColumnService.MaxBlockSize"/> + 1 bytes), for <c>new_f4elastic</c>.</summary>
    private static readonly byte[] Large = Bytes(FileColumnService.MaxBlockSize + 1, 5);

    /// <summary>The PNG of the cases: <see cref="RowKit.ImageBytes"/>, a 300 x 200 PNG of 766 bytes.</summary>
    internal static byte[] Png => RowKit.ImageBytes;

    /// <summary>A 60 x 40 JPEG of 537 bytes (fixed bytes, so its hash never depends on an encoder).</summary>
    internal static readonly byte[] Jpeg = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAMCAgMCAgMDAwMEAwMEBQgFBQQEBQoHBwYIDAoMDAsKCwsNDhIQDQ4RDgsLEBYQERMUFRUVDA8XGBYUGBIUFRT/2wBDAQMEBAUEBQkF"
        + "BQkUDQsNFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBT/wAARCAAoADwDASIAAhEBAxEB/8QAGQABAAMBAQAAAAAAAAAAAAAAAAQFBgcI"
        + "/8QAKBABAAABCwMFAAAAAAAAAAAAABcBAgQFBhESE2Wk4jaDswMVIjFR/8QAGAEBAAMBAAAAAAAAAAAAAAAAAAQHCQb/xAAoEQABAgQEBQUAAAAAAAAAAAABAAIDBAYRBRej0xI2"
        + "VFWzMUFRc3T/2gAMAwEAAhEDEQA/APOgCjFqmigt50pTu35Jq/UFvOlKd2/JNdzQnNmE/pgeVq42s+WMT+iN43LkIDY1ZTIAIu+gMOVsWiBX1Ve91T69CzcnNw/PDiuunSS/V8n4"
        + "nidIT0xhk3BnpR3DFhOa9psDZzSC02IINiAbEEH3ChTsnAxCViycy3ihxGlrhci7XAgi4sRcH1BB+FgYVapt+RCrVNvyb4XJnbX/AHHSgbaqnKCiOg1I24sDCrVNvyIVapt+TfBn"
        + "bX/cdKBtplBRHQakbcQBRquNABEAEQARf//Z");

    private static string Hash(byte[] bytes) =>
        string.Create(CultureInfo.InvariantCulture, $"length {bytes.Length} sha256 {Convert.ToHexString(SHA256.HashData(bytes))}");

    // ==== the arrangement ==========================================================================================================

    /// <summary>
    /// The fixed ids of one test, from <paramref name="first"/> to <paramref name="last"/> (a test that runs past the end of its range
    /// fails), each named by role when it is taken.
    /// </summary>
    internal sealed class Ids(CoreScenarioKit kit, int first, int last)
    {
        private int _next = first;

        public List<Guid> Rows { get; } = [];

        public Guid Take(string role)
        {
            if (_next > last)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Fixed id {_next} is past the end of the test's range ({last})."));
            var id = Fixed(_next++);
            kit.Name(id, role);
            return id;
        }

        /// <summary>A row id (removed with its sessions, files and blobs by the test's cleanup).</summary>
        public Guid Row(string role)
        {
            var id = Take(role);
            Rows.Add(id);
            return id;
        }
    }

    /// <summary>The members of a test: one with the privileges on the two tables (Global), one without them, and their roles.</summary>
    internal sealed class Members(Ids ids)
    {
        public Guid Member { get; } = ids.Take("member");
        public Guid MemberOid { get; } = ids.Take("member object id");
        public Guid MemberRole { get; } = ids.Take("member role");
        public Guid Other { get; } = ids.Take("member without the privileges");
        public Guid OtherOid { get; } = ids.Take("member without the privileges object id");
        public Guid OtherRole { get; } = ids.Take("member without the privileges role");

        public Guid[] Users => [Member, Other];
        public Guid[] Roles => [MemberRole, OtherRole];

        public async Task ArrangeAsync(CoreScenarioKit kit)
        {
            async Task UserWithRoleAsync(Guid user, Guid oid, Guid role, string name, params (string, DepthMask)[] privileges)
            {
                await WebApiRelationProbeTests.UserAsync(kit, user, oid, name);
                await WebApiRelationProbeTests.RoleAsync(kit, role, name + " role", privileges);
                await TestSql.ExecAsync(kit.ConnectionString,
                    "INSERT INTO data.systemuserroles (systemuserrolesid, systemuserid, roleid, createdon, modifiedon, statecode, statuscode) VALUES (NEWID(), @u, @r, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)",
                    ("@u", user), ("@r", role));
            }
            await UserWithRoleAsync(Member, MemberOid, MemberRole, "f6c2 member",
                [.. new[] { Files, Elastic }.SelectMany(t => new[] { "Create", "Read", "Write", "Delete", "Append", "AppendTo" }.Select(p => ("prv" + p + t, DepthMask.Global)))]);
            await UserWithRoleAsync(Other, OtherOid, OtherRole, "f6c2 other", ("prvReadAccount", DepthMask.Basic));
            kit.Cache.Invalidate();
        }

        public Task ForgetAsync(CoreScenarioKit kit) => WebApiRelationProbeTests.ForgetPrincipalsAsync(kit, Users, Roles, []);
    }

    /// <summary>The kit on the shared organization with <c>pb_pipe2log</c> and the two file tables made.</summary>
    internal static async Task<CoreScenarioKit> StartAsync(XrmdFixture fx)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await kit.EnsurePipeAsync();
        await FileMessageProbeTests.EnsureTablesAsync(kit);
        foreach (var message in Messages.Append("Retrieve").Append("Update")) kit.Name(SdkMessageCatalog.MessageId(message), "sdkmessage " + message);
        return kit;
    }

    private IFileStore Blobs(CoreScenarioKit kit) => kit.Services.GetRequiredService<IFileStore>();

    private static string StagingPrefix(CoreScenarioKit kit) => $"{TestProvider.DatabaseOf(kit.ConnectionString)}/_upload/";

    /// <summary>The staging folders (one per upload session) the file store holds.</summary>
    internal async Task<HashSet<string>> StagingAsync(CoreScenarioKit kit)
    {
        var folders = new HashSet<string>(StringComparer.Ordinal);
        var prefix = StagingPrefix(kit);
        await foreach (var key in Blobs(kit).ListAsync(prefix, default)) folders.Add(key[prefix.Length..].Split('/')[0]);
        return folders;
    }

    /// <summary>Deletes the staging folders not in <paramref name="before"/> (the sessions the test opened), each by its session id.</summary>
    private async Task ForgetStagingAsync(CoreScenarioKit kit, HashSet<string> before)
    {
        foreach (var folder in await StagingAsync(kit))
            if (!before.Contains(folder)) await Blobs(kit).DeletePrefixAsync($"{StagingPrefix(kit)}{folder}/", default);
    }

    /// <summary>
    /// The cleanup of a test, each step in a <c>try</c>/<c>finally</c> of its own: the rows of <paramref name="ids"/> with their sessions,
    /// <c>fileattachment</c> rows and blobs (<see cref="FileMessageProbeTests.ForgetAsync"/>), the staging folders the test left, the
    /// members, the steps and types, the endpoint, the dumps and the queued jobs.
    /// </summary>
    internal Task CleanAsync(CoreScenarioKit kit, Ids ids, HashSet<string> staging, Members? members = null, List<Guid>? steps = null,
        List<Guid>? types = null, Guid? endpoint = null, HashSet<Guid>? dumps = null, HashSet<Guid>? jobs = null) => StepsAsync(
        () => ForgetRegistrationsAsync(kit, steps ?? [], types ?? []),
        () => endpoint is { } e ? ForgetEndpointAsync(kit, e) : Task.CompletedTask,
        () => new FileMessageProbeTests(fx).ForgetAsync(kit, ids.Rows),
        () => ForgetStagingAsync(kit, staging),
        () => members?.ForgetAsync(kit) ?? Task.CompletedTask,
        () => dumps is null ? Task.CompletedTask : ForgetDumpsAsync(kit, dumps),
        () => jobs is null ? Task.CompletedTask : ForgetJobsAsync(kit, jobs));

    internal static Task FilesRowAsync(CoreScenarioKit kit, Guid id) =>
        kit.Admin.CreateAsync(new Entity(Files, id) { ["new_name"] = "f6c2 row", [Text] = "f6c2 text" });

    internal static Task ElasticRowAsync(CoreScenarioKit kit, Guid id) =>
        kit.Admin.CreateAsync(new Entity(Elastic, id) { ["new_name"] = "f6c2 elastic row", [ElasticTables.PartitionId] = Partition });

    /// <summary>InitializeFileBlocksUpload, one UploadBlock (none for an empty file) and CommitFileBlocksUpload, through the SDK member.</summary>
    internal static async Task UploadAsync(CoreScenarioKit kit, string table, Guid id, string column, string fileName, string mimeType, byte[] bytes)
    {
        var token = ((InitializeFileBlocksUploadResponse)await kit.Admin.ExecuteAsync(new InitializeFileBlocksUploadRequest
        {
            Target = new EntityReference(table, id), FileAttributeName = column, FileName = fileName,
        })).FileContinuationToken;
        var blocks = new List<string>();
        if (bytes.Length > 0)
        {
            await kit.Admin.ExecuteAsync(new UploadBlockRequest { FileContinuationToken = token, BlockId = "ZjZjMi1ibG9jaw==", BlockData = bytes });
            blocks.Add("ZjZjMi1ibG9jaw==");
        }
        await kit.Admin.ExecuteAsync(new CommitFileBlocksUploadRequest
        {
            FileContinuationToken = token, BlockList = [.. blocks], FileName = fileName, MimeType = mimeType,
        });
    }

    internal static Task ImageAsync(CoreScenarioKit kit, Guid id, byte[] image) => kit.Admin.UpdateAsync(new Entity(Files, id) { [Pic] = image });

    /// <summary>The image id (<c>new_picid</c>) of the row, named <paramref name="name"/>.</summary>
    private static async Task<Guid> ImageIdAsync(CoreScenarioKit kit, Guid id, string name)
    {
        var image = (Guid)(await kit.ScalarAsync($"SELECT {Pic}id FROM data.{Files} WHERE {Files}id = '{id:D}'"))!;
        kit.Name(image, name);
        return image;
    }

    /// <summary>
    /// Arranges a row whose image keeps no full image: the image is set while <c>CanStoreFullImage</c> is false in the metadata store
    /// (in memory, for the call only, restored in a <c>finally</c>).
    /// </summary>
    internal static async Task ImageWithoutFullAsync(CoreScenarioKit kit, Guid id, byte[] image)
    {
        bool? before = null;
        InMemoryMetadata.ChangeColumn(kit.Store, Files, Pic, c =>
        {
            before = ((ImageColumn)c).CanStoreFullImage;
            ((ImageColumn)c).CanStoreFullImage = false;
        });
        try
        {
            await ImageAsync(kit, id, image);
        }
        finally
        {
            InMemoryMetadata.ChangeColumn(kit.Store, Files, Pic, c => ((ImageColumn)c).CanStoreFullImage = before);
        }
    }

    private static string Set(CoreScenarioKit kit, string table) => kit.Store.GetTable(table)!.EntitySetName!;

    /// <summary>The path of the column <paramref name="column"/> of the row <paramref name="id"/>.</summary>
    private static string PathOf(CoreScenarioKit kit, string table, Guid id, string column) => $"{Api}{Set(kit, table)}({id:D})/{column}";

    private static string ImagePath(string entity, Guid image, string? more = null) =>
        $"{FileColumns.DownloadPath}?Entity={entity}&Attribute={Pic}&Id={image:D}&Timestamp=638000000000000000{more}";

    // ==== the Web API dump =========================================================================================================

    /// <summary>The answer of a case: its status, its <c>Location</c> and its body.</summary>
    private sealed record Answer(HttpStatusCode Status, string? Location, byte[] Body);

    /// <summary>The headers a file route, a download or a batch sets, in the order they are written.</summary>
    private static readonly string[] AnswerHeaders =
    [
        "OData-Version", "Content-Type", "Content-Length", "Content-Range", "Location", "Accept-Ranges", "x-ms-chunk-size", "x-ms-file-size",
        "x-ms-file-name", "mimetype", "Access-Control-Expose-Headers", "X-Content-Type-Options", "Cache-Control",
    ];

    /// <summary>
    /// The Web API cases of one golden file: each request as sent (method, path, the headers that matter, the body as text or as length
    /// and hash) and the answer as received (status, the headers of <see cref="AnswerHeaders"/> when set, the body as text when it is
    /// JSON, text or multipart, else as length and hash). A line break of a multipart body (<c>\r\n</c>) is written <c>\n</c>.
    /// </summary>
    private sealed class Dump(XrmdFixture fx, HttpClient client)
    {
        public StringBuilder Text { get; } = new();

        public void Section(string name) => Text.Append("==== ").Append(name).Append(" ====\n");

        public void Line(string line) => Text.Append(line).Append('\n');

        /// <summary>One case; <paramref name="body"/> is sent as <paramref name="contentType"/> (or with none when null).</summary>
        public async Task<Answer> CaseAsync(string label, HttpMethod method, string path, byte[]? body = null, string? contentType = Octets,
            (string Name, string Value)[]? headers = null, Guid? objectId = null, string? caller = null, string? text = null, long? contentLength = null)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(objectId ?? fx.AdminObjectId, fx.BaseUrl));
            Text.Append("--- ").Append(label).Append('\n');
            if (caller is not null) Text.Append("> (as ").Append(caller).Append(")\n");
            Text.Append("> ").Append(method.Method).Append(' ').Append(path).Append('\n');
            if (text is not null) body = Encoding.UTF8.GetBytes(text);
            if (body is not null)
            {
                request.Content = new ByteArrayContent(body);
                if (contentType is not null) request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
                if (contentLength is { } length) request.Content.Headers.ContentLength = length;
            }
            foreach (var (name, value) in headers ?? [])
            {
                if (!request.Headers.TryAddWithoutValidation(name, value))
                {
                    request.Content ??= new ByteArrayContent([]);
                    request.Content.Headers.TryAddWithoutValidation(name, value);
                }
                Text.Append("> ").Append(name).Append(": ").Append(value).Append('\n');
            }
            if (body is not null)
            {
                if (contentType is not null) Text.Append("> Content-Type: ").Append(contentType).Append('\n');
                if (contentLength is { } announced) Text.Append("> Content-Length: ").Append(I(announced)).Append('\n');
                Text.Append("> ").Append(text is not null ? text.Replace("\r\n", "\n", StringComparison.Ordinal) : "body: " + Hash(body)).Append('\n');
            }
            HttpResponseMessage response;
            try
            {
                // The headers first, so that an answer whose body is shorter than its Content-Length still shows its status and headers.
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            }
            catch (Exception ex)
            {
                Text.Append("< (no answer: ").Append(Unwrap(ex).GetType().Name).Append(")\n");
                return new Answer((HttpStatusCode)0, null, []);
            }
            using (response)
            {
                Text.Append("< ").Append(I((int)response.StatusCode)).Append(' ').Append(response.StatusCode).Append('\n');
                foreach (var name in AnswerHeaders)
                    if (response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values))
                        Text.Append("< ").Append(name).Append(": ").Append(string.Join(", ", values)).Append('\n');
                byte[] bytes;
                try
                {
                    bytes = await response.Content.ReadAsByteArrayAsync();
                }
                catch (Exception ex)
                {
                    Text.Append("< (the body could not be read: ").Append(Unwrap(ex).GetType().Name).Append(")\n");
                    return new Answer(response.StatusCode, response.Headers.Location?.ToString(), []);
                }
                if (bytes.Length > 0)
                {
                    var media = response.Content.Headers.ContentType?.MediaType ?? "";
                    Text.Append("< ").Append(media.StartsWith("multipart/", StringComparison.Ordinal) ? Parts(bytes)
                        : media.Contains("json", StringComparison.Ordinal) || media.StartsWith("text/", StringComparison.Ordinal)
                            ? Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal)
                            : "body: " + Hash(bytes)).Append('\n');
                }
                return new Answer(response.StatusCode, response.Headers.Location?.ToString(), bytes);
            }
        }
    }

    /// <summary>
    /// A multipart body as text, where the body of each part that answers with a content type that is not JSON or text is written by
    /// length and hash.
    /// </summary>
    private static string Parts(byte[] bytes)
    {
        // Latin-1 keeps one character per byte, so that the positions found in the text are positions in the bytes.
        var raw = Encoding.Latin1.GetString(bytes);
        var text = new StringBuilder();
        var at = 0;
        foreach (Match part in BinaryPart.Matches(raw))
        {
            var start = part.Groups["body"].Index;
            var end = raw.IndexOf("\r\n--", start, StringComparison.Ordinal);
            if (end < 0) continue;
            text.Append(Encoding.UTF8.GetString(bytes, at, start - at)).Append("body: ").Append(Hash(bytes[start..end]));
            at = end;
        }
        text.Append(Encoding.UTF8.GetString(bytes, at, bytes.Length - at));
        return text.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>An inner answer of a multipart body whose content type is not JSON or text: its headers, then its body.</summary>
    private static readonly Regex BinaryPart = new(
        @"\r\nContent-Type: (?!application/json|application/http|text/|multipart/)[^\r]*\r\n(?:[^\r]+\r\n)*\r\n(?<body>)(?!\r\n--|--)");

    // ==== normalisation ============================================================================================================

    private static readonly Regex IsoDate = new(@"\b(\d{4})-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?Z");
    private static readonly Regex ETag = new(@"W/(\\u0022|\\""|"")\d+(\\u0022|\\""|"")");
    private static readonly Regex VersionNumber = new(@"""versionnumber"":\d+");
    private static readonly Regex DumpVersion = new(@"(versionnumber: Int64:)\d+");
    private static readonly Regex DumpRowVersion = new(@"(RowVersion: String:"")\d+");
    private static readonly Regex PayloadVersion = new(@"(""key"": ""versionnumber"",\s*""value"": )\d+");
    private static readonly Regex XmlVersion = new(@"(<(\w+:)?key>versionnumber</(\w+:)?key>\s*<(\w+:)?value[^>]*>)\d+");
    private static readonly Regex CustomObjectTypeCode = new(@"OTC=\d{5,}");

    /// <summary>A file continuation token: 64 characters of base64url (48 bytes), one of them a lower-case letter, <c>-</c> or <c>_</c>.</summary>
    private static readonly Regex Token = new(@"(?<![A-Za-z0-9_\-+/])(?=[A-Za-z0-9_\-]*[a-z_\-])[A-Za-z0-9_\-]{64}(?![A-Za-z0-9_\-+/=])");

    /// <summary>A base64 value of more than 32 bytes, as JSON or XML writes it (between quotes, or between <c>&gt;</c> and <c>&lt;</c>).</summary>
    private static readonly Regex Base64Value = new(@"(?<=[""'>])[A-Za-z0-9+/]{44,}={0,2}(?=[""'<])");

    /// <summary>A byte array of more than 32 bytes as <c>ContextDumpPlugin</c> writes it (<see cref="BitConverter.ToString(byte[])"/>).</summary>
    private static readonly Regex DumpedBytes = new(@"Byte\[\]:([0-9A-F]{2}(-[0-9A-F]{2}){32,})");

    /// <summary>A session token of an elastic write in a dump (<c>x-ms-session-token</c>).</summary>
    private static readonly Regex DumpedSession = new(@"(x-ms-session-token: String:)""0:[0-9]+""");
    private static readonly Regex PayloadSession = new(@"(""key"": ""x-ms-session-token"",\s*""value"": )""0:[0-9]+""");
    private static readonly Regex XmlSession = new(@"(<(\w+:)?key>x-ms-session-token</(\w+:)?key>\s*<(\w+:)?value[^>]*>)0:[0-9]+");

    /// <summary>
    /// The byte values of <paramref name="text"/> by length and hash and its tokens as <c>{token}</c> (before the ids are named, so that a
    /// sort key built from it is the same on every run).
    /// </summary>
    private static string Values(string text)
    {
        text = Token.Replace(text, "{token}");
        text = Base64Value.Replace(text, m =>
        {
            try
            {
                return "base64 of " + Hash(Convert.FromBase64String(m.Value));
            }
            catch (FormatException)
            {
                return m.Value;
            }
        });
        text = DumpedBytes.Replace(text, m => "Byte[]:" + Hash([.. m.Groups[1].Value.Split('-').Select(h => Convert.ToByte(h, 16))]));
        text = PayloadSession.Replace(text, "$1\"0:{version}\"");
        text = XmlSession.Replace(text, "${1}0:{version}");
        return DumpedSession.Replace(text, "$1\"0:{version}\"");
    }

    /// <summary>
    /// The golden text: the base URL as <c>{base}</c>, tokens <c>{token}</c>, byte values by length and hash, a later ISO date
    /// <c>{date}</c>, an etag <c>W/"{etag}"</c>, a <c>versionnumber</c> <c>{version}</c>, a row version <c>{rowversion}</c>, a custom table's
    /// object type code <c>OTC={otc}</c>, ids by role (<see cref="GuardKit.Normalize"/>, dates before <see cref="CoreDump.FixedDateYear"/>
    /// kept).
    /// </summary>
    internal string Normalize(CoreScenarioKit kit, string text)
    {
        text = text.Replace(fx.BaseUrl.TrimEnd('/'), "{base}", StringComparison.Ordinal);
        text = Values(text);
        text = IsoDate.Replace(text, m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) < CoreDump.FixedDateYear ? m.Value : "{date}");
        text = ETag.Replace(text, "W/$1{etag}$2");
        text = VersionNumber.Replace(text, "\"versionnumber\":\"{version}\"");
        text = DumpVersion.Replace(text, "$1{version}");
        text = DumpRowVersion.Replace(text, "$1{rowversion}");
        text = PayloadVersion.Replace(text, "$1\"{version}\"");
        text = XmlVersion.Replace(text, "$1{version}");
        text = CustomObjectTypeCode.Replace(text, "OTC={otc}");
        return GuardKit.Normalize(kit, text);
    }

    private void Timed(Stopwatch clock, string test) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{test}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));

    // ==== what a case reads behind it ==============================================================================================

    /// <summary>
    /// A webhook body with each array of more than 32 numbers from 0 to 255 (a byte array, as the body writes it) replaced by the text
    /// <c>Byte[]:length N sha256 H</c>.
    /// </summary>
    internal static string ByteArrays(string body)
    {
        static JsonNode? Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonArray array when array.Count > 32 && array.All(i => i is JsonValue v && v.TryGetValue<int>(out var b) && b is >= 0 and <= 255):
                    return JsonValue.Create("Byte[]:" + Hash([.. array.Select(i => (byte)i!.GetValue<int>())]));
                case JsonArray array:
                    for (var i = 0; i < array.Count; i++)
                    {
                        var child = Walk(array[i]);
                        if (!ReferenceEquals(child, array[i])) array[i] = child;
                    }
                    return array;
                case JsonObject o:
                    foreach (var (key, child) in o.ToList())
                    {
                        var walked = Walk(child);
                        if (!ReferenceEquals(walked, child)) o[key] = walked;
                    }
                    return o;
                default:
                    return node;
            }
        }
        return Walk(JsonNode.Parse(body))!.ToJsonString();
    }

    /// <summary>
    /// The queued jobs not in <paramref name="before"/>, each as <see cref="WebApiBulkProbeTests.OrderedJobsAsync"/> writes it, ordered by
    /// their text with the ids the test named by role and every other id masked (two jobs of one message on one row, such as two
    /// UploadBlocks, are then ordered by their parameters).
    /// </summary>
    internal static async Task<string> JobsAsync(CoreScenarioKit kit, HashSet<Guid> before)
    {
        var all = await JobIdsAsync(kit);
        var blocks = new List<string>();
        foreach (var job in all.Where(j => !before.Contains(j)))
        {
            var text = await WebApiBulkProbeTests.OrderedJobsAsync(kit, [.. all.Where(j => j != job)]);
            blocks.Add(text[(text.IndexOf('\n', StringComparison.Ordinal) + 1)..]);
        }
        return "  queued jobs: " + I(blocks.Count) + "\n" + string.Concat(blocks.OrderBy(b => kit.Mask(Values(b)), StringComparer.Ordinal));
    }

    /// <summary>The rows <paramref name="rows"/> (each with its <c>fileattachment</c> rows and sessions), then, once the deletion queue is idle, the blobs of their files.</summary>
    internal async Task<string> StoredAsync(CoreScenarioKit kit, params Row[] rows)
    {
        var text = new StringBuilder("  stored:\n");
        var files = new List<Guid>();
        await FileMessageProbeTests.StateAsync(kit, text, rows, files);
        await fx.DrainFileDeletionsAsync();
        await FileMessageProbeTests.BlobsAsync(kit, text, files);
        return SortSessions(kit, text.ToString());
    }

    /// <summary>Sorts each run of session lines: sessions opened in the same instant come back in no stable order.</summary>
    private static string SortSessions(CoreScenarioKit kit, string text)
    {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length;)
        {
            if (!lines[i].TrimStart().StartsWith("session: ", StringComparison.Ordinal)) { i++; continue; }
            var end = i;
            while (end < lines.Length && lines[end].TrimStart().StartsWith("session: ", StringComparison.Ordinal)) end++;
            var sorted = lines[i..end].OrderBy(l => kit.Mask(Values(l)), StringComparer.Ordinal).ToArray();
            sorted.CopyTo(lines, i);
            i = end;
        }
        return string.Join('\n', lines);
    }

    /// <summary>The outcome of an SDK call on one line: the response's type and results, or the fault.</summary>
    internal static async Task<string> OutcomeAsync(Func<Task<object>> call)
    {
        try
        {
            return await call() switch
            {
                OrganizationResponse response => "OK " + response.GetType().Name + string.Concat(response.Results.OrderBy(r => r.Key, StringComparer.Ordinal)
                    .Select(r => " " + r.Key + "=" + ValueText(r.Value))),
                Entity entity => "OK Entity " + entity.LogicalName + string.Concat(entity.Attributes.OrderBy(a => a.Key, StringComparer.Ordinal)
                    .Select(a => " " + a.Key + "=" + ValueText(a.Value))),
                var other => "OK " + other.GetType().Name,
            };
        }
        catch (Exception ex)
        {
            return FaultText(Unwrap(ex));
        }
    }

    private static string ValueText(object? value) => value switch
    {
        null => "null",
        string s => CoreDump.Quote(s),
        byte[] bytes => "Byte[]:" + Hash(bytes),
        Guid g => g.ToString("D"),
        bool b => b ? "true" : "false",
        IFormattable f => value.GetType().Name + ":" + f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.GetType().Name,
    };

    /// <summary>
    /// An organization service of the administrator on the host's services, as <see cref="TestServices.NewOrganizationService"/> makes
    /// one, holding <paramref name="migrationLock"/> (set on an instance of its own, so the shared organization is never locked).
    /// </summary>
    internal OrganizationService LockedService(CoreScenarioKit kit, MigrationLock migrationLock)
    {
        var sp = kit.Services;
        var (ops, executor) = TestServices.NewCore(sp);
        var factory = sp.GetRequiredService<IDbConnectionFactory>();
        var importer = TestServices.NewImporter(sp, ops, executor);
        return new OrganizationService(factory,
            new CallerResolver(factory, new TestServices.StubUser(fx.AdminObjectId), sp.GetRequiredService<SecurityCache>()), ops, executor,
            sp.GetRequiredService<MetadataOperations>(), importer, TestServices.NewExporter(sp),
            sp.GetRequiredService<AuditMessages>(), sp.GetRequiredService<FieldSecurity>(), sp.GetRequiredService<AutoNumberMessages>(),
            TestServices.NewUninstaller(sp, ops, importer), TestServices.NewPromoter(sp, ops, importer), sp.GetRequiredService<AccessMessages>(),
            migrationLock: migrationLock);
    }

    // ==== Contexts_are_todays ======================================================================================================

    /// <summary>
    /// <c>contexts.txt</c>: <c>ContextDumpPlugin</c> at stages 10, 20 and 40 (rank 1), a webhook step at 40 (rank 3) and an asynchronous
    /// <c>ContextDumpPlugin</c> step at 40 (rank 5) on each of the five file block messages (no table), and on Retrieve and Update of
    /// <c>new_f4files</c> and of <c>new_f4elastic</c>; a step of each of the five registered with the table <c>new_f4files</c> (section
    /// <c>registrations</c>: each registration's outcome). Then each route as the administrator: per case the requests and answers, the
    /// dumps in sequence order, each webhook body, the queued jobs, then the rows read back.
    /// </summary>
    [Fact]
    public async Task Contexts_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var ids = new Ids(kit, 100, 199);
        var endpoint = ids.Take("endpoint");
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        var dumpsAtStart = await DumpIdsAsync(kit);
        var jobsAtStart = await JobIdsAsync(kit);
        var staging = await StagingAsync(kit);
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        var rows = new List<(string Role, string Table)>
        {
            ("empty row", Files), ("row of one block", Files), ("elastic row of two blocks", Elastic), ("image row", Files), ("chunked row", Files),
            ("file row", Files), ("full image row", Files), ("elastic file row", Elastic), ("deleted file row", Files), ("deleted elastic file row", Elastic),
            ("deleted image row", Files),
        };
        var row = rows.ToDictionary(r => r.Role, r => new Row(r.Table, ids.Row(r.Role)));
        await CleanAsync(kit, ids, staging, endpoint: endpoint);
        try
        {
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, DumpType);
            types.Add(dumpType);
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, endpoint)
            {
                ["name"] = "f6c2 contexts hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6c2-k3y",
            });
            dump.Section("registrations");
            async Task RegisterAsync(string label, Func<Task<Guid>> register)
            {
                dump.Text.Append(label).Append(": ");
                try
                {
                    steps.Add(await register());
                    dump.Text.Append("registered\n");
                }
                catch (Exception ex)
                {
                    dump.Text.Append(FaultText(Unwrap(ex))).Append('\n');
                }
            }
            var uploadBlockDumps = new List<Guid>();
            foreach (var message in Messages)
            {
                foreach (var stage in new[] { 10, 20, 40 })
                {
                    await RegisterAsync($"ContextDumpPlugin at {I(stage)} on {message}",
                        () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, stage, rank: 1, config: TestEntities.PipeLog2));
                    if (message == "UploadBlock") uploadBlockDumps.Add(steps[^1]);
                }
                await RegisterAsync($"webhook at 40 on {message}", () => WebApiActionProbeTests.WebhookStepAsync(kit, endpoint, message, 3));
                await RegisterAsync($"asynchronous ContextDumpPlugin at 40 on {message}",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, 40, mode: 1, rank: 5, config: TestEntities.PipeLog2));
            }
            foreach (var message in Messages)
            {
                await RegisterAsync($"ContextDumpPlugin at 40 on {message} of {Files}",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, Files, 40, rank: 2, config: TestEntities.PipeLog2));
                await RegisterAsync($"webhook at 40 on {message} of {Files}", () => WebApiBulkProbeTests.WebhookStepAsync(kit, endpoint, message, Files, 4));
            }
            foreach (var message in new[] { "Retrieve", "Update" })
                foreach (var table in new[] { Files, Elastic })
                {
                    foreach (var stage in new[] { 10, 20, 40 })
                        await RegisterAsync($"ContextDumpPlugin at {I(stage)} on {message} of {table}",
                            () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, table, stage, rank: 1, config: TestEntities.PipeLog2));
                    await RegisterAsync($"webhook at 40 on {message} of {table}", () => WebApiBulkProbeTests.WebhookStepAsync(kit, endpoint, message, table, 3));
                    await RegisterAsync($"asynchronous ContextDumpPlugin at 40 on {message} of {table}",
                        () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, table, 40, mode: 1, rank: 5, config: TestEntities.PipeLog2));
                }
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();

            async Task CaseAsync(string label, Row[] read, Func<Task>? arrange, Func<Task> act)
            {
                var arranged = await DumpIdsAsync(kit);
                var jobsArranged = await JobIdsAsync(kit);
                if (arrange is not null) await arrange();
                var dumpsBefore = await DumpIdsAsync(kit);
                var jobsBefore = await JobIdsAsync(kit);
                while (receiver.Requests.TryDequeue(out _)) { }
                dump.Text.Append("=== ").Append(label).Append('\n');
                await act();
                dump.Text.Append(await DumpsAsync(kit, dumpsBefore));
                var bodies = receiver.Requests.ToList();
                dump.Text.Append("  webhook bodies: ").Append(I(bodies.Count)).Append('\n');
                foreach (var received in bodies) dump.Text.Append(Indent(Payload(ByteArrays(received.Text), sortKeyValues: false), 4));
                receiver.Errors.Should().BeEmpty();
                dump.Text.Append(await JobsAsync(kit, jobsBefore));
                dump.Text.Append(await StoredAsync(kit, read));
                await StepsAsync(() => ForgetDumpsAsync(kit, arranged), () => ForgetJobsAsync(kit, jobsArranged));
            }
            Task<Answer> Http(string label, HttpMethod method, string path, byte[]? body = null, params (string, string)[] headers) =>
                dump.CaseAsync(label, method, path, body, headers: headers);
            string P(string role, string column) => PathOf(kit, row[role].Table, row[role].Id, column);

            dump.Section("single-request upload");
            await CaseAsync("a file of 0 bytes", [row["empty row"]], () => FilesRowAsync(kit, row["empty row"].Id),
                () => Http("PATCH", HttpMethod.Patch, P("empty row", Doc), [], ("x-ms-file-name", "empty.txt")));
            await CaseAsync("a file of one block (600 bytes)", [row["row of one block"]], () => FilesRowAsync(kit, row["row of one block"].Id),
                () => Http("PATCH", HttpMethod.Patch, P("row of one block", Doc), Small, ("x-ms-file-name", "one.txt")));
            await CaseAsync("an image", [row["image row"]], () => FilesRowAsync(kit, row["image row"].Id),
                () => Http("PATCH", HttpMethod.Patch, P("image row", Pic), Png, ("x-ms-file-name", "image.png")));

            dump.Section("chunked upload");
            await CaseAsync("a file in two chunks", [row["chunked row"]], () => FilesRowAsync(kit, row["chunked row"].Id), async () =>
            {
                var start = await Http("PATCH (start)", HttpMethod.Patch, P("chunked row", Doc), null, ("x-ms-transfer-mode", "chunked"), ("x-ms-file-name", "chunked.txt"));
                var location = new Uri(start.Location!).PathAndQuery;
                await Http("PATCH (bytes 0-299)", HttpMethod.Patch, location, Small[..300], ("Content-Range", "bytes 0-299/600"));
                await Http("PATCH (bytes 300-599)", HttpMethod.Patch, location, Small[300..], ("Content-Range", "bytes 300-599/600"));
            });

            dump.Section("download");
            await FilesRowAsync(kit, row["file row"].Id);
            await UploadAsync(kit, Files, row["file row"].Id, Doc, "file.txt", "text/plain", Small);
            await FilesRowAsync(kit, row["full image row"].Id);
            await ImageAsync(kit, row["full image row"].Id, Png);
            var image = await ImageIdAsync(kit, row["full image row"].Id, "image id of the full image row");
            await CaseAsync("$value of a file", [row["file row"]], null, () => Http("GET", HttpMethod.Get, P("file row", Doc) + "/$value"));
            await CaseAsync("$value of a file, Range: bytes=100-199", [row["file row"]], null,
                () => Http("GET", HttpMethod.Get, P("file row", Doc) + "/$value", null, ("Range", "bytes=100-199")));
            await CaseAsync("$value of a file, Range: bytes=500-", [row["file row"]], null,
                () => Http("GET", HttpMethod.Get, P("file row", Doc) + "/$value", null, ("Range", "bytes=500-")));
            await CaseAsync("$value of an image, size=full", [row["full image row"]], null,
                () => Http("GET", HttpMethod.Get, P("full image row", Pic) + "/$value?size=full"));
            await CaseAsync("$value of an image (the thumbnail)", [row["full image row"]], null,
                () => Http("GET", HttpMethod.Get, P("full image row", Pic) + "/$value"));
            await CaseAsync("/Image/download.aspx (the thumbnail)", [row["full image row"]], null,
                () => Http("GET", HttpMethod.Get, ImagePath(Files, image)));
            await CaseAsync("/Image/download.aspx, Full=true", [row["full image row"]], null,
                () => Http("GET", HttpMethod.Get, ImagePath(Files, image, "&Full=true")));

            dump.Section("property and delete");
            await ElasticRowAsync(kit, row["elastic file row"].Id);
            await UploadAsync(kit, Elastic, row["elastic file row"].Id, Doc, "elastic.txt", "text/plain", Small);
            await CaseAsync("the property of a file", [row["file row"]], null, () => Http("GET", HttpMethod.Get, P("file row", Doc)));
            await CaseAsync("the property of an image", [row["full image row"]], null, () => Http("GET", HttpMethod.Get, P("full image row", Pic)));
            await CaseAsync("the property of a file of a new_f4elastic row stored with a partition", [row["elastic file row"]], null,
                () => Http("GET", HttpMethod.Get, P("elastic file row", Doc)));
            await CaseAsync("DELETE of a file", [row["deleted file row"]], async () =>
            {
                await FilesRowAsync(kit, row["deleted file row"].Id);
                await UploadAsync(kit, Files, row["deleted file row"].Id, Doc, "deleted.txt", "text/plain", Small);
            }, () => Http("DELETE", HttpMethod.Delete, P("deleted file row", Doc)));
            await CaseAsync("DELETE of a file of a new_f4elastic row stored with a partition", [row["deleted elastic file row"]], async () =>
            {
                await ElasticRowAsync(kit, row["deleted elastic file row"].Id);
                await UploadAsync(kit, Elastic, row["deleted elastic file row"].Id, Doc, "deleted.txt", "text/plain", Small);
            }, () => Http("DELETE", HttpMethod.Delete, P("deleted elastic file row", Doc)));
            await CaseAsync("DELETE of an image", [row["deleted image row"]], async () =>
            {
                await FilesRowAsync(kit, row["deleted image row"].Id);
                await ImageAsync(kit, row["deleted image row"].Id, Png);
            }, () => Http("DELETE", HttpMethod.Delete, P("deleted image row", Pic)));

            // A dump of a 4 MB block is longer than the 100,000 characters pb_data takes (the dump's Create is refused, and the upload with
            // it): the three synchronous ContextDumpPlugin steps on UploadBlock are removed for this case; its webhook and asynchronous
            // steps stay.
            dump.Section("single-request upload of more than one block");
            await ForgetRegistrationsAsync(kit, uploadBlockDumps, []);
            steps.RemoveAll(uploadBlockDumps.Contains);
            dump.Line("(the ContextDumpPlugin steps at 10, 20 and 40 on UploadBlock removed)");
            await CaseAsync("a file of two blocks (4,194,305 bytes) on new_f4elastic", [row["elastic row of two blocks"]],
                () => ElasticRowAsync(kit, row["elastic row of two blocks"].Id),
                () => Http("PATCH", HttpMethod.Patch, P("elastic row of two blocks", Doc), Large, ("x-ms-file-name", "two.bin")));
        }
        finally
        {
            options.WebhookAllowAnyPort = allowAnyPort;
            await CleanAsync(kit, ids, staging, steps: steps, types: types, endpoint: endpoint, dumps: dumpsAtStart, jobs: jobsAtStart);
        }
        CoreDump.AssertGolden("contexts.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Contexts_are_todays));
    }

    // ==== Steps_are_todays =========================================================================================================

    /// <summary>
    /// <c>steps.txt</c>: a <c>BridgeProbePlugin</c> step at 20 that replaces an input (<c>FileName</c> of InitializeFileBlocksUpload,
    /// <c>BlockData</c> of UploadBlock, <c>MimeType</c> of CommitFileBlocksUpload, <c>BlockLength</c> of DownloadBlock) or at 40 that
    /// replaces an output (<c>FileContinuationToken</c> of InitializeFileBlocksUpload, <c>FileName</c> and <c>FileSizeInBytes</c> of
    /// InitializeFileBlocksDownload, <c>Data</c> of DownloadBlock), and an <c>OutputEditorPlugin</c> step at 40 on Retrieve of
    /// <c>new_f4files</c> that sets the column read to a text or replaces the entity read; per case the step's registration (or its fault),
    /// the requests and answers, the queued jobs and the row read back.
    /// </summary>
    [Fact]
    public async Task Steps_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var ids = new Ids(kit, 200, 299);
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var jobsAtStart = await JobIdsAsync(kit);
        var staging = await StagingAsync(kit);
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        var next = 0;
        Row NewRow(string table = Files) => new(table, ids.Row("row " + I(++next)));
        var all = Enumerable.Range(0, 24).Select(_ => NewRow()).ToList();
        var queue = new Queue<Row>(all);
        await CleanAsync(kit, ids, staging);
        try
        {
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var bridgeType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, BridgeType);
            var editorType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, EditorType);
            types.AddRange([bridgeType, editorType]);

            async Task CaseAsync(Guid type, string message, string? table, int stage, string config, Func<Row, Task> arrange, Func<Row, Task> act)
            {
                var row = queue.Dequeue();
                await FilesRowAsync(kit, row.Id);
                await arrange(row);
                dump.Text.Append("step at ").Append(I(stage)).Append(" on ").Append(message).Append(table is null ? "" : " of " + table).Append(": ")
                    .Append(type == editorType ? "OutputEditorPlugin " : "BridgeProbePlugin ").Append(config).Append(" -> ");
                Guid? step = null;
                try
                {
                    step = await PluginTestHelper.RegisterStepAsync(kit.Admin, type, message, table, stage, config: config);
                    steps.Add(step.Value);
                    dump.Text.Append("registered\n");
                }
                catch (Exception ex)
                {
                    dump.Text.Append(FaultText(Unwrap(ex))).Append('\n');
                }
                kit.Services.GetRequiredService<StepRegistry>().Invalidate();
                var jobsBefore = await JobIdsAsync(kit);
                try
                {
                    await act(row);
                    dump.Text.Append(await JobsAsync(kit, jobsBefore));
                    dump.Text.Append(await StoredAsync(kit, row));
                }
                finally
                {
                    await StepsAsync(
                        () => step is { } id ? ForgetRegistrationsAsync(kit, [id], []) : Task.CompletedTask,
                        () => ForgetJobsAsync(kit, jobsBefore));
                }
            }
            Task<Answer> Http(string label, HttpMethod method, string path, byte[]? body = null, params (string, string)[] headers) =>
                dump.CaseAsync(label, method, path, body, headers: headers);
            string P(Row row, string column) => PathOf(kit, row.Table, row.Id, column);
            Task NoArrange(Row row) => Task.CompletedTask;
            Task WithFile(Row row) => UploadAsync(kit, Files, row.Id, Doc, "file.txt", "text/plain", Small);
            Task WithImage(Row row) => ImageAsync(kit, row.Id, Png);
            async Task Chunked(Row row, string name)
            {
                var start = await Http("PATCH (start)", HttpMethod.Patch, P(row, Doc), null, ("x-ms-transfer-mode", "chunked"), ("x-ms-file-name", name));
                if (start.Location is null) return;
                var location = new Uri(start.Location).PathAndQuery;
                await Http("PATCH (bytes 0-299)", HttpMethod.Patch, location, Small[..300], ("Content-Range", "bytes 0-299/600"));
                await Http("PATCH (bytes 300-599)", HttpMethod.Patch, location, Small[300..], ("Content-Range", "bytes 300-599/600"));
            }
            var replacedData = Encoding.ASCII.GetBytes("f6c2 replaced data");
            var images = 0;

            dump.Section("inputs at 20");
            await CaseAsync(bridgeType, "InitializeFileBlocksUpload", null, 20, "input|FileName=string:f6c2 replaced.txt", NoArrange,
                row => Http("PATCH of a file", HttpMethod.Patch, P(row, Doc), Small, ("x-ms-file-name", "sent.txt")));
            await CaseAsync(bridgeType, "InitializeFileBlocksUpload", null, 20, "input|FileName=string:f6c2 replaced.txt", NoArrange,
                row => Chunked(row, "sent.txt"));
            await CaseAsync(bridgeType, "UploadBlock", null, 20, "input|BlockData=bytes:" + Convert.ToBase64String(replacedData), NoArrange,
                async row =>
                {
                    await Http("PATCH of a file", HttpMethod.Patch, P(row, Doc), Small, ("x-ms-file-name", "sent.txt"));
                    await Http("GET $value", HttpMethod.Get, P(row, Doc) + "/$value");
                });
            await CaseAsync(bridgeType, "CommitFileBlocksUpload", null, 20, "input|MimeType=string:application/x-f6c2-replaced", NoArrange,
                async row =>
                {
                    await Http("PATCH of a file", HttpMethod.Patch, P(row, Doc), Small, ("x-ms-file-name", "sent.txt"), ("mimetype", "text/plain"));
                    await Http("GET $value", HttpMethod.Get, P(row, Doc) + "/$value");
                });
            await CaseAsync(bridgeType, "CommitFileBlocksUpload", null, 20, "input|MimeType=string:application/x-f6c2-replaced", NoArrange,
                row => Chunked(row, "sent.txt"));
            await CaseAsync(bridgeType, "DownloadBlock", null, 20, "input|BlockLength=long:100", WithFile,
                row => Http("GET $value", HttpMethod.Get, P(row, Doc) + "/$value"));
            await CaseAsync(bridgeType, "DownloadBlock", null, 20, "input|BlockLength=long:100", WithFile,
                row => Http("GET $value, Range: bytes=50-249", HttpMethod.Get, P(row, Doc) + "/$value", null, ("Range", "bytes=50-249")));
            await CaseAsync(bridgeType, "DownloadBlock", null, 20, "input|BlockLength=long:100", WithImage,
                row => Http("GET $value, size=full", HttpMethod.Get, P(row, Pic) + "/$value?size=full"));

            dump.Section("outputs at 40");
            await CaseAsync(bridgeType, "InitializeFileBlocksUpload", null, 40, "output|FileContinuationToken=string:f6c2-replaced-token", NoArrange,
                row => Chunked(row, "sent.txt"));
            await CaseAsync(bridgeType, "InitializeFileBlocksUpload", null, 40, "output|FileContinuationToken=string:f6c2-replaced-token", NoArrange,
                row => Http("PATCH of a file", HttpMethod.Patch, P(row, Doc), Small, ("x-ms-file-name", "sent.txt")));
            await CaseAsync(bridgeType, "InitializeFileBlocksDownload", null, 40, "output|FileName=string:f6c2 replaced é.txt", WithFile,
                row => Http("GET $value", HttpMethod.Get, P(row, Doc) + "/$value"));
            await CaseAsync(bridgeType, "InitializeFileBlocksDownload", null, 40, "output|FileName=null:", WithFile,
                row => Http("GET $value", HttpMethod.Get, P(row, Doc) + "/$value"));
            await CaseAsync(bridgeType, "InitializeFileBlocksDownload", null, 40, "output|FileSizeInBytes=long:100", WithFile,
                async row =>
                {
                    await Http("GET $value", HttpMethod.Get, P(row, Doc) + "/$value");
                    await Http("GET $value, Range: bytes=150-", HttpMethod.Get, P(row, Doc) + "/$value", null, ("Range", "bytes=150-"));
                });
            await CaseAsync(bridgeType, "InitializeFileBlocksDownload", null, 40, "output|FileSizeInBytes=long:800", WithFile,
                row => Http("GET $value", HttpMethod.Get, P(row, Doc) + "/$value"));
            await CaseAsync(bridgeType, "InitializeFileBlocksDownload", null, 40, "output|FileName=string:f6c2 replaced.png", WithImage,
                row => Http("GET $value, size=full", HttpMethod.Get, P(row, Pic) + "/$value?size=full"));
            await CaseAsync(bridgeType, "DownloadBlock", null, 40, "output|Data=bytes:" + Convert.ToBase64String(replacedData), WithFile,
                async row =>
                {
                    await Http("GET $value", HttpMethod.Get, P(row, Doc) + "/$value");
                    await Http("GET $value, Range: bytes=0-17", HttpMethod.Get, P(row, Doc) + "/$value", null, ("Range", "bytes=0-17"));
                });
            await CaseAsync(bridgeType, "DownloadBlock", null, 40, "output|Data=bytes:" + Convert.ToBase64String(replacedData), WithImage,
                async row =>
                {
                    var image = await ImageIdAsync(kit, row.Id, "image id " + I(++images));
                    await Http("/Image/download.aspx, Full=true", HttpMethod.Get, ImagePath(Files, image, "&Full=true"));
                });
            await CaseAsync(editorType, "Retrieve", Files, 40, $"{Doc}=f6c2 replaced value", WithFile,
                async row =>
                {
                    await Http("GET the property", HttpMethod.Get, P(row, Doc));
                    await Http("GET $value", HttpMethod.Get, P(row, Doc) + "/$value");
                });
            await CaseAsync(editorType, "Retrieve", Files, 40, $"{Pic}=f6c2 replaced value", WithImage,
                async row =>
                {
                    await Http("GET the property", HttpMethod.Get, P(row, Pic));
                    await Http("GET $value (the thumbnail)", HttpMethod.Get, P(row, Pic) + "/$value");
                    var image = await ImageIdAsync(kit, row.Id, "image id " + I(++images));
                    await Http("/Image/download.aspx (the thumbnail)", HttpMethod.Get, ImagePath(Files, image));
                });
            await CaseAsync(editorType, "Retrieve", Files, 40, "replace:f6c2marker", WithImage,
                async row =>
                {
                    await Http("GET the property", HttpMethod.Get, P(row, Pic));
                    await Http("GET $value (the thumbnail)", HttpMethod.Get, P(row, Pic) + "/$value");
                    await Http("GET $value, size=full", HttpMethod.Get, P(row, Pic) + "/$value?size=full");
                });
            await CaseAsync(editorType, "Retrieve", Files, 40, "replace:f6c2marker", WithFile,
                row => Http("GET the property", HttpMethod.Get, P(row, Doc)));
        }
        finally
        {
            await CleanAsync(kit, ids, staging, steps: steps, types: types, jobs: jobsAtStart);
        }
        CoreDump.AssertGolden("steps.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Steps_are_todays));
    }

    // ==== Faults_are_todays ========================================================================================================

    /// <summary>
    /// <c>faults.txt</c>. Section <c>http</c>: for each route the valid request and the requests that differ from it by one input, as the
    /// administrator, a member with the privileges on the two tables, a member without them and the non-member (the rows arranged again
    /// for each caller and read back after it). Section <c>batch</c>: each route in a <c>$batch</c> change set alone, a write followed by a
    /// POST that fails, and each route as a batch request outside a change set, with the rows read back. Section
    /// <c>organization service</c>: through the SDK members, the five messages and the thumbnail's Retrieve under the migration lock and
    /// in an open change set (with InitializeFileBlocksUpload and InitializeFileBlocksDownload of a <c>new_f4elastic</c> row), each
    /// outcome on one line, then the rows read back (the change set is not committed).
    /// </summary>
    [Fact]
    public async Task Faults_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var ids = new Ids(kit, 300, 599);
        var members = new Members(ids);
        var run = ids.Take("migration run");
        var missing = ids.Take("missing row");
        var missingImage = ids.Take("missing image");
        var jobsAtStart = await JobIdsAsync(kit);
        var staging = await StagingAsync(kit);
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        await CleanAsync(kit, ids, staging, members);
        try
        {
            kit.Name(NonMember, "non-member object id");
            await members.ArrangeAsync(kit);
            const string Malformed = "f6c2";

            dump.Section("http");
            foreach (var (who, objectId, tag) in new[]
                     {
                         ("the administrator", fx.AdminObjectId, "administrator"),
                         ("a member with the privileges", members.MemberOid, "member"),
                         ("a member without the privileges", members.OtherOid, "member without the privileges"),
                         ("the non-member", NonMember, "non-member"),
                     })
            {
                var file = new Row(Files, ids.Row("file row, " + tag));
                var other = new Row(Files, ids.Row("other row, " + tag));
                var empty = new Row(Files, ids.Row("empty file row, " + tag));
                var noFull = new Row(Files, ids.Row("image row without a full image, " + tag));
                var elastic = new Row(Elastic, ids.Row("elastic row, " + tag));
                await FilesRowAsync(kit, file.Id);
                await UploadAsync(kit, Files, file.Id, Doc, "first.txt", "text/plain", Small);
                await ImageAsync(kit, file.Id, Png);
                await FilesRowAsync(kit, other.Id);
                await FilesRowAsync(kit, empty.Id);
                await UploadAsync(kit, Files, empty.Id, Doc, "empty.txt", "text/plain", []);
                await FilesRowAsync(kit, noFull.Id);
                await ImageWithoutFullAsync(kit, noFull.Id, Png);
                await ElasticRowAsync(kit, elastic.Id);
                var image = await ImageIdAsync(kit, file.Id, "image id of the file row, " + tag);
                var noFullImage = await ImageIdAsync(kit, noFull.Id, "image id of the image row without a full image, " + tag);
                dump.Text.Append("=== as ").Append(who).Append(" ===\n");
                Task<Answer> Http(string label, HttpMethod method, string path, byte[]? body = null, string? contentType = Octets, long? contentLength = null,
                    params (string, string)[] headers) =>
                    dump.CaseAsync(label, method, path, body, contentType, headers, objectId, who, contentLength: contentLength);
                Task<Answer> Patch(string label, string path, byte[]? body, params (string, string)[] headers) =>
                    Http(label, HttpMethod.Patch, path, body, Octets, null, headers);
                Task<Answer> Get(string label, string path, params (string, string)[] headers) => Http(label, HttpMethod.Get, path, null, null, null, headers);
                var doc = PathOf(kit, Files, file.Id, Doc);
                var pic = PathOf(kit, Files, file.Id, Pic);
                var set = Set(kit, Files);
                var keyed = $"{Api}{Set(kit, Elastic)}({Elastic}id={elastic.Id:D},partitionid='{Partition}')/{Doc}";
                (string, string) Name(string name) => ("x-ms-file-name", name);

                // ---- the single-request upload, and the segment and column checks every route shares
                await Patch("PATCH of a file", doc, Small, Name("f6c2.txt"));
                await Patch("PATCH, an unknown entity set", $"{Api}new_f6c2nosuches({file.Id:D})/{Doc}", Small, Name("f6c2.txt"));
                await Patch("PATCH, an entity set without a key", $"{Api}{set}/{Doc}", Small, Name("f6c2.txt"));
                await Patch("PATCH, a malformed key", $"{Api}{set}({Malformed})/{Doc}", Small, Name("f6c2.txt"));
                await Patch("PATCH, a key with partitionid", keyed, Small, Name("f6c2.txt"));
                await Patch("PATCH, a navigation property", PathOf(kit, Files, file.Id, "owninguser"), Small, Name("f6c2.txt"));
                await Patch("PATCH, a column that is not a file or image column", PathOf(kit, Files, file.Id, Text), Small, Name("f6c2.txt"));
                await Patch("PATCH, an unknown column", PathOf(kit, Files, file.Id, "new_f6c2nosuch"), Small, Name("f6c2.txt"));
                await Patch("PATCH, a $-segment", PathOf(kit, Files, file.Id, "$f6c2"), Small, Name("f6c2.txt"));
                await Patch("PATCH, a record that does not exist", PathOf(kit, Files, missing, Doc), Small, Name("f6c2.txt"));
                await Patch("PATCH of a file of a new_f4elastic row", PathOf(kit, Elastic, elastic.Id, Doc), Small, Name("f6c2.txt"));
                await Patch("PATCH, no file name", doc, Small);
                await Patch("PATCH, the file name in the query", doc + "?x-ms-file-name=f6c2.txt", Small);
                await Patch("PATCH, a non-ASCII file name in the query", doc + "?x-ms-file-name=" + Uri.EscapeDataString("f6c2 é.txt"), Small);
                await Patch("PATCH, a non-ASCII x-ms-file-name header, the name in the query", doc + "?x-ms-file-name=f6c2.txt", Small, Name("f6c2 é.txt"));
                await Http("PATCH, a JSON body", HttpMethod.Patch, doc, [], "application/json", null, Name("f6c2.txt"));
                await dump.CaseAsync("PATCH, a JSON body with a value", HttpMethod.Patch, doc, null, "application/json", [Name("f6c2.txt")], objectId, who,
                    text: """{"value":"f6c2"}""");
                await Http("PATCH, a body over 128 MB announced by Content-Length", HttpMethod.Patch, doc, Small, Octets, SolutionFileSizeLimitMax + 1, Name("f6c2.txt"));
                await Patch("PATCH of a file over the column's maximum size", doc, Bytes(1025, 9), Name("f6c2.txt"));
                await Patch("PATCH, a transfer mode that is not chunked", doc, null, Name("f6c2.txt"), ("x-ms-transfer-mode", "streamed"));
                await Patch("PATCH of an image that is not an image", pic, Small, Name("f6c2.png"));

                // ---- the chunked upload
                var startAnswer = await Patch("PATCH (start), x-ms-transfer-mode: chunked", doc, null, Name("chunked.txt"), ("x-ms-transfer-mode", "chunked"));
                await Patch("PATCH (start), x-ms-transfer-mode: CHUNKED", doc, null, Name("chunked.txt"), ("x-ms-transfer-mode", "CHUNKED"));
                await Patch("PATCH (start), no file name", doc, null, ("x-ms-transfer-mode", "chunked"));
                await Patch("PATCH (start) with a body", doc, Small, Name("chunked.txt"), ("x-ms-transfer-mode", "chunked"));
                // The sessions of the chunk cases: the caller's own when it could open one, else the administrator's.
                async Task<string> SessionAsync(Guid? as_ = null)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Patch, doc);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(as_ ?? objectId, fx.BaseUrl));
                    request.Headers.Add("x-ms-transfer-mode", "chunked");
                    request.Headers.Add("x-ms-file-name", "chunked.txt");
                    using var response = await client.SendAsync(request);
                    if (response.Headers.Location is { } location) return location.Query;
                    request.Dispose();
                    using var admin = new HttpRequestMessage(HttpMethod.Patch, doc);
                    admin.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
                    admin.Headers.Add("x-ms-transfer-mode", "chunked");
                    admin.Headers.Add("x-ms-file-name", "chunked.txt");
                    using var adminResponse = await client.SendAsync(admin);
                    return adminResponse.Headers.Location!.Query;
                }
                var own = startAnswer.Location is not null ? "the caller's session" : "the administrator's session";
                dump.Line($"(the chunk cases below use {own})");
                (string, string) Range(string value) => ("Content-Range", value);
                var session = await SessionAsync();
                await Patch("PATCH (chunk), bytes 0-299/600", doc + session, Small[..300], Range("bytes 0-299/600"));
                await Patch("PATCH (chunk), no Content-Range", doc + session, Small[300..]);
                await Patch("PATCH (chunk), a malformed Content-Range", doc + session, Small[300..], Range("bytes 300-599"));
                await Patch("PATCH (chunk), Content-Range past its total", doc + session, Small[300..], Range("bytes 300-599/599"));
                await Patch("PATCH (chunk), a chunk over 4 MB", doc + session, Small[300..],
                    Range(string.Create(CultureInfo.InvariantCulture, $"bytes 0-{FileColumnService.MaxBlockSize}/{FileColumnService.MaxBlockSize + 100}")));
                await Patch("PATCH (chunk), a body shorter than announced", doc + session, Small[300..500], Range("bytes 300-599/600"));
                await Patch("PATCH (chunk), a body longer than announced", doc + session, Small, Range("bytes 300-599/600"));
                await Patch("PATCH (chunk), the session of another record", PathOf(kit, Files, other.Id, Doc) + session, Small[300..], Range("bytes 300-599/600"));
                await Patch("PATCH (chunk), the session of another column", pic + session, Small[300..], Range("bytes 300-599/600"));
                await Patch("PATCH (chunk), a session token that does not exist", doc + "?sessiontoken=f6c2", Small[300..], Range("bytes 300-599/600"));
                var foreign = await SessionAsync(objectId == fx.AdminObjectId ? members.MemberOid : fx.AdminObjectId);
                await Patch("PATCH (chunk), the session of another user", doc + foreign, Small[..300], Range("bytes 0-299/600"));
                await Patch("PATCH (chunk), a gap", doc + session, Small[400..], Range("bytes 400-599/600"));
                await Patch("PATCH (chunk), an overlap", doc + session, Small[200..500], Range("bytes 200-499/600"));
                await Patch("PATCH (chunk), another total", doc + session, Small[300..], Range("bytes 300-599/700"));
                await Patch("PATCH (chunk), bytes 300-599/600", doc + session, Small[300..], Range("bytes 300-599/600"));
                var gap = await SessionAsync();
                await Patch("PATCH (chunk), a first chunk that does not start at 0", doc + gap, Small[100..200], Range("bytes 100-199/600"));

                // ---- $value
                await Get("GET $value of a file", doc + "/$value");
                await Get("GET $value, an unknown entity set", $"{Api}new_f6c2nosuches({file.Id:D})/{Doc}/$value");
                await Get("GET $value, an entity set without a key", $"{Api}{set}/{Doc}/$value");
                await Get("GET $value, a malformed key", $"{Api}{set}({Malformed})/{Doc}/$value");
                await Get("GET $value, a key with partitionid", keyed + "/$value");
                await Get("GET $value, a navigation property", PathOf(kit, Files, file.Id, "owninguser") + "/$value");
                await Get("GET $value, an unknown column", PathOf(kit, Files, file.Id, "new_f6c2nosuch") + "/$value");
                await Get("GET $value, a $-segment", PathOf(kit, Files, file.Id, "$f6c2") + "/$value");
                await Get("GET $value, a column that is not a file or image column", PathOf(kit, Files, file.Id, Text) + "/$value");
                await Get("GET $value, a record that does not exist", PathOf(kit, Files, missing, Doc) + "/$value");
                await Get("GET $value, an empty column", PathOf(kit, Files, other.Id, Doc) + "/$value");
                await Get("GET $value, a query option", doc + "/$value?$select=new_name");
                await Get("GET $value of a file, size=full", doc + "/$value?size=full");
                await Get("GET $value of an image, size=full", pic + "/$value?size=full");
                await Get("GET $value of an image, size=FULL", pic + "/$value?size=FULL");
                await Get("GET $value of an image, size=small", pic + "/$value?size=small");
                await Get("GET $value of an image without a full image, size=full", PathOf(kit, Files, noFull.Id, Pic) + "/$value?size=full");
                await Get("GET $value of an empty image column, size=full", PathOf(kit, Files, other.Id, Pic) + "/$value?size=full");
                await Get("GET $value of an empty image column", PathOf(kit, Files, other.Id, Pic) + "/$value");
                await Get("GET $value of a file, Range: bytes=0-99", doc + "/$value", ("Range", "bytes=0-99"));
                await Get("GET $value of a file, Range: bytes=99-0", doc + "/$value", ("Range", "bytes=99-0"));
                await Get("GET $value of a file, Range: items=0-99", doc + "/$value", ("Range", "items=0-99"));
                await Get("GET $value of a file, Range: bytes=-100", doc + "/$value", ("Range", "bytes=-100"));
                await Get("GET $value of a file, Range: bytes=0-9,20-29", doc + "/$value", ("Range", "bytes=0-9,20-29"));
                await Get("GET $value of a file, Range: bytes=599-", doc + "/$value", ("Range", "bytes=599-"));
                await Get("GET $value of a file, Range: bytes=600-", doc + "/$value", ("Range", "bytes=600-"));
                await Get("GET $value of a file, Range: bytes=500-900", doc + "/$value", ("Range", "bytes=500-900"));
                await Get("GET $value of an empty file, Range: bytes=0-", PathOf(kit, Files, empty.Id, Doc) + "/$value", ("Range", "bytes=0-"));
                await Get("GET $value of an empty file, Range: bytes=1-", PathOf(kit, Files, empty.Id, Doc) + "/$value", ("Range", "bytes=1-"));
                await Get("GET $value of an image, Range: bytes=0-99", pic + "/$value", ("Range", "bytes=0-99"));
                await Get("GET $value of an image, Range: bytes=5000-", pic + "/$value", ("Range", "bytes=5000-"));
                await Get("GET $value of a file of a new_f4elastic row", PathOf(kit, Elastic, elastic.Id, Doc) + "/$value");

                // ---- the property
                await Get("GET the property of a file", doc);
                await Get("GET the property, an unknown entity set", $"{Api}new_f6c2nosuches({file.Id:D})/{Doc}");
                await Get("GET the property, an entity set without a key", $"{Api}{set}/{Doc}");
                await Get("GET the property, a malformed key", $"{Api}{set}({Malformed})/{Doc}");
                await Get("GET the property, an unknown column", PathOf(kit, Files, file.Id, "new_f6c2nosuch"));
                await Get("GET the property, a navigation property", PathOf(kit, Files, file.Id, "owninguser"));
                await Get("GET the property, a column that is not a file or image column", PathOf(kit, Files, file.Id, Text));
                await Get("GET the property, a key with partitionid", keyed);
                await Get("GET the property, a $-segment", PathOf(kit, Files, file.Id, "$f6c2"));
                await Get("GET the property, a record that does not exist", PathOf(kit, Files, missing, Doc));
                await Get("GET the property, a query option", doc + "?$select=new_name");
                await Get("GET the property of an image", pic);
                await Get("GET the property of an empty column", PathOf(kit, Files, other.Id, Doc));
                await Get("GET the property of a file of a new_f4elastic row", PathOf(kit, Elastic, elastic.Id, Doc));

                // ---- /Image/download.aspx
                await Get("/Image/download.aspx", ImagePath(Files, image));
                await Get("/Image/download.aspx, Full=true", ImagePath(Files, image, "&Full=true"));
                await Get("/Image/download.aspx, Full=True", ImagePath(Files, image, "&Full=True"));
                await Get("/Image/download.aspx, Full=yes", ImagePath(Files, image, "&Full=yes"));
                await Get("/Image/download.aspx, Entity in upper case", ImagePath(Files.ToUpperInvariant(), image));
                await Get("/Image/download.aspx, an unknown entity", ImagePath("new_f6c2nosuch", image));
                await Get("/Image/download.aspx, a column that is not an image column",
                    $"{FileColumns.DownloadPath}?Entity={Files}&Attribute={Doc}&Id={image:D}");
                await Get("/Image/download.aspx, an image id no record holds", ImagePath(Files, missingImage));
                await Get("/Image/download.aspx, a malformed image id", $"{FileColumns.DownloadPath}?Entity={Files}&Attribute={Pic}&Id={Malformed}");
                await Get("/Image/download.aspx, no Id", $"{FileColumns.DownloadPath}?Entity={Files}&Attribute={Pic}");
                await Get("/Image/download.aspx, no Entity", $"{FileColumns.DownloadPath}?Attribute={Pic}&Id={image:D}");
                await Get("/Image/download.aspx of an image without a full image, Full=true", ImagePath(Files, noFullImage, "&Full=true"));

                // ---- the delete
                await Http("DELETE, an unknown entity set", HttpMethod.Delete, $"{Api}new_f6c2nosuches({file.Id:D})/{Doc}", null, null);
                await Http("DELETE, a malformed key", HttpMethod.Delete, $"{Api}{set}({Malformed})/{Doc}", null, null);
                await Http("DELETE, a navigation property", HttpMethod.Delete, PathOf(kit, Files, file.Id, "owninguser"), null, null);
                await Http("DELETE, a column that is not a file or image column", HttpMethod.Delete, PathOf(kit, Files, file.Id, Text), null, null);
                await Http("DELETE, an unknown column", HttpMethod.Delete, PathOf(kit, Files, file.Id, "new_f6c2nosuch"), null, null);
                await Http("DELETE, a $-segment", HttpMethod.Delete, PathOf(kit, Files, file.Id, "$f6c2"), null, null);
                await Http("DELETE, a record that does not exist", HttpMethod.Delete, PathOf(kit, Files, missing, Doc), null, null);
                await Http("DELETE, a key with partitionid", HttpMethod.Delete, keyed, null, null);
                await Http("DELETE, an entity set without a key", HttpMethod.Delete, $"{Api}{set}/{Doc}", null, null);
                await Http("DELETE of an empty column", HttpMethod.Delete, PathOf(kit, Files, other.Id, Doc), null, null);
                await Http("DELETE of a file of a new_f4elastic row", HttpMethod.Delete, PathOf(kit, Elastic, elastic.Id, Doc), null, null);
                await Http("DELETE of an image", HttpMethod.Delete, pic, null, null);
                await Http("DELETE of a file", HttpMethod.Delete, doc, null, null);
                dump.Text.Append(await StoredAsync(kit, file, other, empty, noFull, elastic));
            }

            dump.Section("batch");
            const string Batch = "batch_f6c2", ChangeSet = "changeset_f6c2";
            static string Part(string method, string url, string? body, string? contentType, string contentId, params string[] headers) =>
                "Content-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n" + $"Content-ID: {contentId}\r\n\r\n"
                + $"{method} {url} HTTP/1.1\r\n" + string.Concat(headers.Select(h => h + "\r\n"))
                + (body is null ? "\r\n" : $"Content-Type: {contentType}\r\n\r\n{body}\r\n");
            static string InChangeSet(params string[] parts) =>
                $"--{Batch}\r\nContent-Type: multipart/mixed; boundary={ChangeSet}\r\n\r\n"
                + string.Concat(parts.Select(p => $"--{ChangeSet}\r\n" + p)) + $"--{ChangeSet}--\r\n--{Batch}--\r\n";
            static string Outside(string part) => $"--{Batch}\r\n" + part + $"--{Batch}--\r\n";
            var batchType = $"multipart/mixed; boundary=\"{Batch}\"";
            var failing = Part("POST", Api + Set(kit, "account"), $"{{\"accountid\":\"{missing:D}\",\"numberofemployees\":\"x\"}}", "application/json; type=entry", "2");
            var batchRows = new List<Row>();
            async Task<List<(string Label, Func<string, string> Part, Row Row)>> BatchCasesAsync()
            {
                var file = new Row(Files, ids.Row("batch row " + I(batchRows.Count + 1)));
                batchRows.Add(file);
                await FilesRowAsync(kit, file.Id);
                await UploadAsync(kit, Files, file.Id, Doc, "first.txt", "text/plain", Small);
                await ImageAsync(kit, file.Id, Png);
                var doc = PathOf(kit, Files, file.Id, Doc);
                return
                [
                    ("PATCH of a file", id => Part("PATCH", doc, "f6c2 batch file", Octets, id, "x-ms-file-name: batch.txt"), file),
                    ("PATCH (start) of a chunked upload", id => Part("PATCH", doc, null, null, id, "x-ms-transfer-mode: chunked", "x-ms-file-name: batch.txt"), file),
                    ("GET $value of a file", id => Part("GET", doc + "/$value", null, null, id), file),
                    ("GET the property of a file", id => Part("GET", doc, null, null, id), file),
                    ("DELETE of a file", id => Part("DELETE", doc, null, null, id), file),
                ];
            }
            for (var index = 0; index < 5; index++)
            {
                var (label, part, row) = (await BatchCasesAsync())[index];
                await dump.CaseAsync($"a change set: {label} alone", HttpMethod.Post, Api + "$batch", null, batchType, text: InChangeSet(part("1")));
                dump.Text.Append(await StoredAsync(kit, row));
                if (label is "PATCH of a file" or "DELETE of a file")
                {
                    (label, part, row) = (await BatchCasesAsync())[index];
                    await dump.CaseAsync($"a change set: {label}, then a POST with an invalid value", HttpMethod.Post, Api + "$batch", null, batchType,
                        text: InChangeSet(part("1"), failing));
                    dump.Text.Append(await StoredAsync(kit, row));
                }
                (label, part, row) = (await BatchCasesAsync())[index];
                await dump.CaseAsync($"a batch request outside a change set: {label}", HttpMethod.Post, Api + "$batch", null, batchType, text: Outside(part("1")));
                dump.Text.Append(await StoredAsync(kit, row));
            }

            dump.Section("organization service");
            var serviceRow = new Row(Files, ids.Row("service row"));
            var serviceElastic = new Row(Elastic, ids.Row("service elastic row"));
            await FilesRowAsync(kit, serviceRow.Id);
            await UploadAsync(kit, Files, serviceRow.Id, Doc, "first.txt", "text/plain", Small);
            await ImageAsync(kit, serviceRow.Id, Png);
            await ElasticRowAsync(kit, serviceElastic.Id);
            await UploadAsync(kit, Elastic, serviceElastic.Id, Doc, "elastic.txt", "text/plain", Small);
            var target = new EntityReference(Files, serviceRow.Id);
            var uploadToken = ((InitializeFileBlocksUploadResponse)await kit.Admin.ExecuteAsync(new InitializeFileBlocksUploadRequest
            {
                Target = target, FileAttributeName = Doc, FileName = "locked.txt",
            })).FileContinuationToken;
            var downloadToken = ((InitializeFileBlocksDownloadResponse)await kit.Admin.ExecuteAsync(new InitializeFileBlocksDownloadRequest
            {
                Target = target, FileAttributeName = Doc,
            })).FileContinuationToken;
            dump.Text.Append("=== under the migration lock ===\n");
            var migrationLock = new MigrationLock();
            migrationLock.Set(run);
            var locked = LockedService(kit, migrationLock);
            IEnumerable<(string Label, Func<OrganizationService, Task<object>> Call)> Calls(string upload, string download, EntityReference record) =>
            [
                ("InitializeFileBlocksUpload", async s => await s.ExecuteAsync(new InitializeFileBlocksUploadRequest
                    { Target = record, FileAttributeName = Doc, FileName = "service.txt" })),
                ("UploadBlock", async s => await s.ExecuteAsync(new UploadBlockRequest { FileContinuationToken = upload, BlockId = "ZjZjMi1ibG9jaw==", BlockData = Small })),
                ("CommitFileBlocksUpload", async s => await s.ExecuteAsync(new CommitFileBlocksUploadRequest
                    { FileContinuationToken = upload, BlockList = ["ZjZjMi1ibG9jaw=="], FileName = "service.txt", MimeType = "text/plain" })),
                ("InitializeFileBlocksDownload", async s => await s.ExecuteAsync(new InitializeFileBlocksDownloadRequest { Target = record, FileAttributeName = Doc })),
                ("DownloadBlock", async s => await s.ExecuteAsync(new DownloadBlockRequest { FileContinuationToken = download, Offset = 0, BlockLength = 600 })),
                ("Retrieve of the thumbnail (RetrieveAsync)", async s => await s.RetrieveAsync(record.LogicalName, record.Id, new ColumnSet(Pic))),
            ];
            foreach (var (label, call) in Calls(uploadToken, downloadToken, target))
                dump.Text.Append(label).Append(": ").Append(await OutcomeAsync(() => call(locked))).Append('\n');
            dump.Text.Append(await StoredAsync(kit, serviceRow));
            dump.Text.Append("=== in a change set ===\n");
            var (inSet, changeSet) = TestServices.NewOrganizationServiceInChangeSet(kit.Services, fx.AdminObjectId);
            try
            {
                await changeSet.BeginAsync(CancellationToken.None);
                var upload = (await inSet.ExecuteAsync(new InitializeFileBlocksUploadRequest { Target = target, FileAttributeName = Doc, FileName = "service.txt" }))
                    .Results["FileContinuationToken"] as string ?? "";
                var download = (await inSet.ExecuteAsync(new InitializeFileBlocksDownloadRequest { Target = target, FileAttributeName = Doc }))
                    .Results["FileContinuationToken"] as string ?? "";
                foreach (var (label, call) in Calls(upload, download, target))
                    dump.Text.Append(label).Append(": ").Append(await OutcomeAsync(() => call(inSet))).Append('\n');
                var elasticTarget = new EntityReference(Elastic, serviceElastic.Id);
                dump.Text.Append("InitializeFileBlocksUpload of a new_f4elastic row: ").Append(await OutcomeAsync(async () =>
                    await inSet.ExecuteAsync(new InitializeFileBlocksUploadRequest { Target = elasticTarget, FileAttributeName = Doc, FileName = "service.txt" }))).Append('\n');
                dump.Text.Append("InitializeFileBlocksDownload of a new_f4elastic row: ").Append(await OutcomeAsync(async () =>
                    await inSet.ExecuteAsync(new InitializeFileBlocksDownloadRequest { Target = elasticTarget, FileAttributeName = Doc }))).Append('\n');
            }
            finally
            {
                await changeSet.DisposeAsync();
            }
            dump.Text.Append("after the change set, not committed:\n").Append(await StoredAsync(kit, serviceRow, serviceElastic));
        }
        finally
        {
            await CleanAsync(kit, ids, staging, members, jobs: jobsAtStart);
        }
        CoreDump.AssertGolden("faults.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Faults_are_todays));
    }

    /// <summary>The most a single-request upload carries (128 MB, <c>SolutionFileSizeLimit.MaxBytes</c>).</summary>
    private const long SolutionFileSizeLimitMax = 128L * 1024 * 1024;

    // ==== Answers_are_todays =======================================================================================================

    /// <summary>
    /// <c>answers.txt</c>: what each route answers, with the row read back: the single-request upload of a file and of an image (204), the
    /// chunked upload (200 with its headers, 206 for a middle chunk, 204 for the last), <c>$value</c> (200 and 206 with every header: a
    /// non-ASCII file name, a MIME type from the header, from the extension and the default; an empty file with a range), the thumbnail of
    /// a PNG and of a JPEG, the full image and its 204, the property (a file id, an image as base64, 204 when empty), with the image column
    /// secured (in memory) as a member with the privileges and as the administrator, <c>/Image/download.aspx</c> (200 with
    /// <c>Cache-Control</c>, the full image, 204) and the delete of a file and of an image.
    /// </summary>
    [Fact]
    public async Task Answers_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var ids = new Ids(kit, 600, 699);
        var members = new Members(ids);
        var jobsAtStart = await JobIdsAsync(kit);
        var staging = await StagingAsync(kit);
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        await CleanAsync(kit, ids, staging, members);
        try
        {
            await members.ArrangeAsync(kit);
            async Task CaseAsync(Row[] rows, Func<Task> act)
            {
                await act();
                dump.Text.Append(await StoredAsync(kit, rows));
            }
            Task<Answer> Http(string label, HttpMethod method, string path, byte[]? body = null, params (string, string)[] headers) =>
                dump.CaseAsync(label, method, path, body, headers: headers);
            Row NewRow(string role, string table = Files) => new(table, ids.Row(role));
            string P(Row row, string column) => PathOf(kit, row.Table, row.Id, column);

            dump.Section("upload");
            var single = NewRow("single upload row");
            await FilesRowAsync(kit, single.Id);
            await CaseAsync([single], () => Http("PATCH of a file", HttpMethod.Patch, P(single, Doc), Small, ("x-ms-file-name", "f6c2.txt")));
            await CaseAsync([single], () => Http("PATCH of an image", HttpMethod.Patch, P(single, Pic), Png, ("x-ms-file-name", "f6c2.png")));
            var chunked = NewRow("chunked upload row");
            await FilesRowAsync(kit, chunked.Id);
            await CaseAsync([chunked], async () =>
            {
                var start = await Http("PATCH (start)", HttpMethod.Patch, P(chunked, Doc), null, ("x-ms-transfer-mode", "chunked"), ("x-ms-file-name", "chunked.txt"));
                var location = new Uri(start.Location!).PathAndQuery;
                await Http("PATCH (bytes 0-199)", HttpMethod.Patch, location, Small[..200], ("Content-Range", "bytes 0-199/600"));
                await Http("PATCH (bytes 200-399)", HttpMethod.Patch, location, Small[200..400], ("Content-Range", "bytes 200-399/600"));
                await Http("PATCH (bytes 400-599), with mimetype", HttpMethod.Patch, location, Small[400..], ("Content-Range", "bytes 400-599/600"),
                    ("mimetype", "application/x-f6c2"));
            });

            dump.Section("$value");
            var named = NewRow("row of a non-ASCII file name");
            await FilesRowAsync(kit, named.Id);
            await CaseAsync([named], async () =>
            {
                await Http("PATCH, a non-ASCII name in the query, mimetype sent", HttpMethod.Patch,
                    P(named, Doc) + "?x-ms-file-name=" + Uri.EscapeDataString("f6c2 é%.txt"), Small, ("mimetype", "application/x-f6c2"));
                await Http("GET $value", HttpMethod.Get, P(named, Doc) + "/$value");
                await Http("GET $value, Range: bytes=0-99", HttpMethod.Get, P(named, Doc) + "/$value", null, ("Range", "bytes=0-99"));
                await Http("GET $value, Range: bytes=550-", HttpMethod.Get, P(named, Doc) + "/$value", null, ("Range", "bytes=550-"));
            });
            foreach (var (label, name) in new[] { ("an extension the server knows", "f6c2.txt"), ("an unknown extension", "f6c2.f6c2"), ("no extension", "f6c2") })
            {
                var row = NewRow("row of " + label);
                await FilesRowAsync(kit, row.Id);
                await CaseAsync([row], async () =>
                {
                    await Http($"PATCH, {label}, no mimetype", HttpMethod.Patch, P(row, Doc), Small, ("x-ms-file-name", name));
                    await Http("GET $value", HttpMethod.Get, P(row, Doc) + "/$value");
                });
            }
            var empty = NewRow("row of an empty file");
            await FilesRowAsync(kit, empty.Id);
            await CaseAsync([empty], async () =>
            {
                await Http("PATCH of an empty file", HttpMethod.Patch, P(empty, Doc), [], ("x-ms-file-name", "empty.txt"));
                await Http("GET $value", HttpMethod.Get, P(empty, Doc) + "/$value");
                await Http("GET $value, Range: bytes=0-", HttpMethod.Get, P(empty, Doc) + "/$value", null, ("Range", "bytes=0-"));
                await Http("GET $value, Range: bytes=0-10", HttpMethod.Get, P(empty, Doc) + "/$value", null, ("Range", "bytes=0-10"));
            });
            var png = NewRow("row of a PNG");
            await FilesRowAsync(kit, png.Id);
            await ImageAsync(kit, png.Id, Png);
            await CaseAsync([png], async () =>
            {
                await Http("GET $value (the thumbnail of a PNG)", HttpMethod.Get, P(png, Pic) + "/$value");
                await Http("GET $value (the thumbnail), Range: bytes=10-19", HttpMethod.Get, P(png, Pic) + "/$value", null, ("Range", "bytes=10-19"));
                await Http("GET $value, size=full", HttpMethod.Get, P(png, Pic) + "/$value?size=full");
                await Http("GET $value, size=full, Range: bytes=0-99", HttpMethod.Get, P(png, Pic) + "/$value?size=full", null, ("Range", "bytes=0-99"));
            });
            var jpeg = NewRow("row of a JPEG");
            await FilesRowAsync(kit, jpeg.Id);
            await ImageAsync(kit, jpeg.Id, Jpeg);
            await CaseAsync([jpeg], async () =>
            {
                await Http("GET $value (the thumbnail of a JPEG)", HttpMethod.Get, P(jpeg, Pic) + "/$value");
                await Http("GET $value, size=full", HttpMethod.Get, P(jpeg, Pic) + "/$value?size=full");
            });
            var noFull = NewRow("row of an image without a full image");
            await FilesRowAsync(kit, noFull.Id);
            await ImageWithoutFullAsync(kit, noFull.Id, Png);
            await CaseAsync([noFull], () => Http("GET $value, size=full (no full image)", HttpMethod.Get, P(noFull, Pic) + "/$value?size=full"));

            dump.Section("property");
            await CaseAsync([named], () => Http("GET the property of a file", HttpMethod.Get, P(named, Doc)));
            await CaseAsync([png], () => Http("GET the property of an image", HttpMethod.Get, P(png, Pic)));
            await CaseAsync([jpeg], () => Http("GET the property of an image (a JPEG)", HttpMethod.Get, P(jpeg, Pic)));
            var none = NewRow("row without a file or image");
            await FilesRowAsync(kit, none.Id);
            await CaseAsync([none], async () =>
            {
                await Http("GET the property of an empty file column", HttpMethod.Get, P(none, Doc));
                await Http("GET the property of an empty image column", HttpMethod.Get, P(none, Pic));
            });

            dump.Section("a secured image column");
            var pngImage = await ImageIdAsync(kit, png.Id, "image id of the row of a PNG");
            bool? securedBefore = null;
            InMemoryMetadata.ChangeColumn(kit.Store, Files, Pic, c =>
            {
                securedBefore = c.IsSecured;
                c.IsSecured = true;
            });
            kit.Cache.Invalidate();
            try
            {
                foreach (var (who, oid) in new[] { ("a member with the privileges", members.MemberOid), ("the administrator", fx.AdminObjectId) })
                    await CaseAsync([png], async () =>
                    {
                        await dump.CaseAsync("GET $value (the thumbnail)", HttpMethod.Get, P(png, Pic) + "/$value", objectId: oid, caller: who);
                        await dump.CaseAsync("GET $value, size=full", HttpMethod.Get, P(png, Pic) + "/$value?size=full", objectId: oid, caller: who);
                        await dump.CaseAsync("GET the property", HttpMethod.Get, P(png, Pic), objectId: oid, caller: who);
                        await dump.CaseAsync("/Image/download.aspx", HttpMethod.Get, ImagePath(Files, pngImage), objectId: oid, caller: who);
                        await dump.CaseAsync("/Image/download.aspx, Full=true", HttpMethod.Get, ImagePath(Files, pngImage, "&Full=true"), objectId: oid, caller: who);
                    });
            }
            finally
            {
                InMemoryMetadata.ChangeColumn(kit.Store, Files, Pic, c => c.IsSecured = securedBefore);
                kit.Cache.Invalidate();
            }

            dump.Section("/Image/download.aspx");
            var jpegImage = await ImageIdAsync(kit, jpeg.Id, "image id of the row of a JPEG");
            var noFullImage = await ImageIdAsync(kit, noFull.Id, "image id of the row of an image without a full image");
            await CaseAsync([png], async () =>
            {
                await Http("the thumbnail of a PNG", HttpMethod.Get, ImagePath(Files, pngImage));
                await Http("the full image of a PNG, Full=true", HttpMethod.Get, ImagePath(Files, pngImage, "&Full=true"));
                await Http("Full=false", HttpMethod.Get, ImagePath(Files, pngImage, "&Full=false"));
            });
            await CaseAsync([jpeg], async () =>
            {
                await Http("the thumbnail of a JPEG", HttpMethod.Get, ImagePath(Files, jpegImage));
                await Http("the full image of a JPEG, Full=true", HttpMethod.Get, ImagePath(Files, jpegImage, "&Full=true"));
            });
            await CaseAsync([noFull], () => Http("Full=true, no full image", HttpMethod.Get, ImagePath(Files, noFullImage, "&Full=true")));

            dump.Section("delete");
            await CaseAsync([single], async () =>
            {
                await Http("DELETE of a file", HttpMethod.Delete, P(single, Doc));
                await Http("DELETE of an image", HttpMethod.Delete, P(single, Pic));
                await Http("DELETE of a file, again", HttpMethod.Delete, P(single, Doc));
            });
        }
        finally
        {
            await CleanAsync(kit, ids, staging, members, jobs: jobsAtStart);
        }
        CoreDump.AssertGolden("answers.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Answers_are_todays));
    }

    // ==== S.2f6c2, Task 3: the routes on the model door ============================================================================

    /// <summary>The classes of the file routes, each with the names of its <c>DoorMessage</c> (S.2f6c2, Decision 6).</summary>
    private static readonly (Type Route, string[] Messages)[] DoorRoutes =
    [
        (typeof(Xrmd.WebApi.FileEndpoints), ["InitializeFileBlocksUpload", "UploadBlock", "CommitFileBlocksUpload", "Retrieve", "Update"]),
        (typeof(Xrmd.WebApi.FileDownloads), ["InitializeFileBlocksDownload", "DownloadBlock", "Retrieve"]),
    ];

    /// <summary>
    /// The file route classes (<see cref="Xrmd.WebApi.FileEndpoints"/>, <see cref="Xrmd.WebApi.FileDownloads"/> and
    /// <see cref="Xrmd.WebApi.BlockDownload"/>), their nested types and the types the compiler made for them (the async members' state
    /// machines, the lambdas' closures) name no SDK type in any member's signature, field, property, event or local variable, by the
    /// walk of <c>WebApiActionProbeTests.Action_routes_name_no_sdk_type</c>.
    /// </summary>
    [Fact]
    public void File_routes_name_no_sdk_type()
    {
        const System.Reflection.BindingFlags Declared = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly;
        static IEnumerable<Type> Nested(Type type) =>
            new[] { type }.Concat(type.GetNestedTypes(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).SelectMany(Nested));
        static IEnumerable<Type> Named(Type type) =>
            new[] { type }.Concat(type.IsGenericType ? type.GetGenericArguments().SelectMany(Named) : [])
                .Concat(type.HasElementType ? Named(type.GetElementType()!) : []);
        static bool IsSdk(Type type) => type.Namespace is { } ns
            && (ns == "Microsoft.Xrm.Sdk" || ns.StartsWith("Microsoft.Xrm.Sdk.", StringComparison.Ordinal)
                || ns == "Microsoft.Crm.Sdk" || ns.StartsWith("Microsoft.Crm.Sdk.", StringComparison.Ordinal));

        var found = new List<string>();
        var members = 0;
        foreach (var route in DoorRoutes.Select(r => r.Route).Append(typeof(Xrmd.WebApi.BlockDownload)))
        {
            var types = Nested(route).ToList();
            types.Should().Contain(t => t.Name.Contains("d__", StringComparison.Ordinal), "the async members' state machines of {0} are walked too", route.Name);
            foreach (var type in types)
                foreach (var member in type.GetMembers(Declared))
                {
                    members++;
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
        }
        output.WriteLine($"members walked: {members}");
        members.Should().BeGreaterThanOrEqualTo(FileMembersFloor, "every member of the file routes is walked");
        found.Distinct().Should().BeEmpty("the file routes run on the model door and the model values");
    }

    /// <summary>The number of members <see cref="File_routes_name_no_sdk_type"/> walks, as measured when the routes moved to the door.</summary>
    private const int FileMembersFloor = 510;

    /// <summary>
    /// The names of each file route class's <c>DoorMessage</c>, the only names its <c>DoorRequest</c> gives a model request (see
    /// <c>WebApiFileModelTests.File_routes_build_only_door_requests</c>), are the class's messages, each one a name the organization
    /// service's model door takes: a request of that name with no parameter is taken past the door's name filter, so it is never
    /// answered with the door's <see cref="NotSupportedException"/>.
    /// </summary>
    [Fact]
    public async Task File_routes_send_only_door_messages()
    {
        var service = TestServices.NewOrganizationService(fx.App.Services, fx.AdminObjectId);
        foreach (var (route, messages) in DoorRoutes)
        {
            var enumType = route.GetNestedType("DoorMessage", System.Reflection.BindingFlags.NonPublic);
            enumType.Should().NotBeNull("{0} names its door messages in one enum", route.Name);
            enumType!.IsEnum.Should().BeTrue();
            var names = Enum.GetNames(enumType);
            names.Should().BeEquivalentTo(messages, "{0} sends these through ExecuteAsync(Request)", route.Name);
            foreach (var name in names)
            {
                Exception? fault = null;
                try
                {
                    await service.ExecuteAsync(new Xrmd.Model.Messages.Request { Name = name });
                }
                catch (Exception ex)
                {
                    fault = ex;
                }
                (fault is NotSupportedException).Should().BeFalse("the door takes '{0}' (answered {1})", name, fault?.GetType().Name ?? "no fault");
                fault.Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>("'{0}' with no parameter is refused, never run", name);
            }
        }
    }
}
