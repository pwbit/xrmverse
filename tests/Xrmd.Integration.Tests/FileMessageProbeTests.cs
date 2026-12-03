using System.Globalization;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin.Migration;
using Xrmd.Admin.Migration.Import;
using Xrmd.Admin.Migration.Mapping;
using Xrmd.Core;
using Xrmd.Core.Elastic;
using Xrmd.Files;
using Xrmd.Metadata;
using Xrmd.Migration.Packaging;
using Xrmd.Migration.Records;
using Xrmd.Model.Messages;
using Xrmd.Pipeline;
using Xrmd.Security;
using static Xrmd.Integration.Tests.MigrationTestPackage;
using static Xrmd.Integration.Tests.SecurityTestHelper;
using ModelRecord = Xrmd.Model.Records.Record;
using ModelReference = Xrmd.Model.Records.RecordReference;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f4, Task 1: the probes of the six file messages (InitializeFileBlocksUpload, UploadBlock, CommitFileBlocksUpload, DeleteFile,
/// InitializeFileBlocksDownload, DownloadBlock), written on the code before they leave the SDK message bridge for the model; Tasks 2 and
/// 3 keep them green and unchanged. Each test runs on the shared organization with <c>new_f4files</c> and <c>new_f4elastic</c>, made once
/// (never deleted), and fixed ids for the rows it writes (<see cref="Fixed"/>: doors 2xx, steps 3xx, messages 4xx and 5xx, 6xx for the
/// model tests of Tasks 2 and 3; before each case the rows of its ids, their <c>fileattachment</c> rows, their upload and download
/// sessions and their blobs are deleted). The goldens are under <c>tests/fixtures/file-message-golden/</c>: written once, never
/// rewritten (see its README).
/// </summary>
[Collection("xrmd")]
public sealed class FileMessageProbeTests(XrmdFixture fx)
{
    private const string Golden = "file-message-golden";
    private const string Api = "/api/data/v9.2/";
    private const string SoapPath = "XRMServices/2011/Organization.svc/web";
    private const string Files = "new_f4files", Elastic = "new_f4elastic", Note = "annotation";
    private const string Doc = "new_doc", Pic = "new_pic", Text = "new_text";

    /// <summary>The organization's <c>maxuploadfilesize</c> set at the start of each test (its default).</summary>
    private const int MaxUpload = 5242880;

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = false };

    /// <summary>
    /// A fixed id: <c>d0d0d0d0-0000-4000-8000-0000000f4{n:D3}</c>: the other user 098 and its object id 099, doors 2xx (the
    /// migration run 299), steps 3xx, messages 4xx and 5xx, the members of Task 2 600 to 619, the tests of Task 3 620 to 659
    /// (<see cref="Range"/> keeps each test inside its own).
    /// </summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-0000000f4{n:D3}"));

    /// <summary>The other user of the token cases (made once if missing, never deleted) and its Entra object id.</summary>
    private static readonly Guid OtherUser = Fixed(98), OtherObject = Fixed(99);

    /// <summary>The fixed id <paramref name="n"/> of a test whose range ends at <paramref name="last"/> (it never runs into another's).</summary>
    private static Guid Range(int n, int last) =>
        n <= last ? Fixed(n) : throw new InvalidOperationException($"Fixed id {n} is past the end of its test's range ({last}).");

    private static string InList(IEnumerable<Guid> ids) => string.Join(", ", ids.Select(i => "'" + i.ToString("D") + "'"));

    // ---- the bytes ----------------------------------------------------------------------------------------------------------

    /// <summary>The image of the cases: <see cref="RowKit.ImageBytes"/>, a 300 x 200 PNG of 766 bytes.</summary>
    private static byte[] Image => RowKit.ImageBytes;

    /// <summary>A 600-byte file (under <c>new_doc</c>'s 1 KB).</summary>
    private static readonly byte[] Small = Bytes(600, 1);

    /// <summary>A 1,500-byte file (over <c>new_doc</c>'s 1 KB).</summary>
    private static readonly byte[] Big = Bytes(1500, 2);

    private static byte[] Bytes(int length, byte seed) => [.. Enumerable.Range(0, length).Select(i => (byte)(i * 7 + seed))];

    /// <summary>The block ids of the cases: the base64 of <c>f4-block-NN</c> (12 bytes, so every id of a file has the same length).</summary>
    private static string Block(int n) => Convert.ToBase64String(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"f4-block-{n:D2}")));

    /// <summary><paramref name="bytes"/> in two blocks: the first <paramref name="first"/> bytes, then the rest.</summary>
    private static (byte[] A, byte[] B) Halves(byte[] bytes, int first) => (bytes[..first], bytes[first..]);

    private static string Hash(byte[] bytes) =>
        string.Create(CultureInfo.InvariantCulture, $"length {bytes.Length} sha256 {Convert.ToHexString(SHA256.HashData(bytes))}");

    // ---- the fixture tables -------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>new_f4files</c> (user-owned: <c>new_name</c>, the file column <c>new_doc</c> of 1 KB, the primary image <c>new_pic</c> of 64 KB
    /// whose full image is kept and the text column <c>new_text</c>) and <c>new_f4elastic</c> (elastic: <c>new_name</c> and the file
    /// column <c>new_doc</c>), made once if absent (names fixed, never deleted). The facts of a class run one at a time, so no lock is
    /// needed.
    /// </summary>
    private static async Task EnsureTablesAsync(CoreScenarioKit kit)
    {
        var admin = kit.Admin;
        if (kit.Store.GetTable(Files) is null)
            await admin.ExecuteAsync(new CreateEntityRequest { Entity = TestHelpers.Entity(Files, Files, "F4 files"), PrimaryAttribute = NameColumn() });
        bool Has(string table, string column) => kit.Store.GetTable(table)?.Attributes?.Any(a => a.LogicalName == column) == true;
        if (!Has(Files, Doc))
            await admin.ExecuteAsync(new CreateAttributeRequest
            {
                EntityName = Files,
                Attribute = new FileAttributeMetadata { LogicalName = Doc, SchemaName = Doc, DisplayName = TestHelpers.Label("Document"), MaxSizeInKB = 1 },
            });
        if (!Has(Files, Pic))
            await admin.ExecuteAsync(new CreateAttributeRequest
            {
                EntityName = Files,
                Attribute = new ImageAttributeMetadata
                {
                    LogicalName = Pic, SchemaName = Pic, DisplayName = TestHelpers.Label("Picture"), IsPrimaryImage = true, CanStoreFullImage = true,
                    MaxSizeInKB = 64,
                },
            });
        if (!Has(Files, Text))
            await admin.ExecuteAsync(new CreateAttributeRequest
            {
                EntityName = Files,
                Attribute = new StringAttributeMetadata { LogicalName = Text, SchemaName = Text, DisplayName = TestHelpers.Label("Text"), MaxLength = 100 },
            });
        if (kit.Store.GetTable(Elastic) is null)
        {
            var entity = TestHelpers.Entity(Elastic, Elastic, "F4 elastic");
            entity.TableType = ElasticTables.TableTypeElastic;
            await admin.ExecuteAsync(new CreateEntityRequest { Entity = entity, PrimaryAttribute = NameColumn() });
        }
        if (!Has(Elastic, Doc))
            await admin.ExecuteAsync(new CreateAttributeRequest
            {
                EntityName = Elastic,
                Attribute = new FileAttributeMetadata { LogicalName = Doc, SchemaName = Doc, DisplayName = TestHelpers.Label("Document") },
            });
    }

    private static StringAttributeMetadata NameColumn() => new()
    {
        LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = TestHelpers.Label("Name"),
        RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
    };

    /// <summary>
    /// The other user of the token cases: a systemuser with a fixed id in the root business unit, with Read on <c>new_f4files</c> at
    /// Global depth, made once if missing (never deleted).
    /// </summary>
    private async Task EnsureOtherUserAsync(CoreScenarioKit kit)
    {
        if (await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.systemuser WHERE systemuserid = @id", ("@id", OtherUser)) == 0)
        {
            var root = await RootBusinessUnitAsync(fx);
            await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
            var d = SqlDialects.For(conn);
            await using var cmd = TestSql.Command(conn, $"""
                INSERT INTO data.systemuser (systemuserid, fullname, domainname, azureactivedirectoryobjectid, businessunitid, isdisabled,
                    owningbusinessunit, createdon, createdby, modifiedon, modifiedby, statecode, statuscode)
                VALUES (@id, @name, @name, @oid, @bu, @disabled, @bu, {d.UtcNow}, @id, {d.UtcNow}, @id, 0, 1)
                """, ("@id", OtherUser), ("@name", "f4 other user"), ("@oid", OtherObject), ("@bu", root), ("@disabled", false));
            await cmd.ExecuteNonQueryAsync();
            kit.Cache.Invalidate();
        }
        if (await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.systemuserroles WHERE systemuserid = @id", ("@id", OtherUser)) == 0)
            await GrantAsync(fx, OtherUser, false, ("prvReadnew_f4files", DepthMask.Global));
    }

    /// <summary>The organization's <c>maxuploadfilesize</c> before the test set it (<see cref="StartAsync"/>), set back at its end.</summary>
    private object? _maxUploadBefore;

    private async Task<CoreScenarioKit> StartAsync()
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTablesAsync(kit);
        _maxUploadBefore = (await TestSql.RowsAsync(kit.ConnectionString, "SELECT maxuploadfilesize FROM data.organization")).Single()[0];
        await kit.ExecAsync(string.Create(CultureInfo.InvariantCulture, $"UPDATE data.organization SET maxuploadfilesize = {MaxUpload}"));
        kit.Name(CoreScenarioKit.UnknownId, "unknown");
        return kit;
    }

    /// <summary>The rows of the test's ids forgotten, and <c>maxuploadfilesize</c> set back to its value before the test.</summary>
    private async Task EndAsync(CoreScenarioKit kit, List<Guid> used)
    {
        try
        {
            await ForgetAsync(kit, used);
        }
        finally
        {
            await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.organization SET maxuploadfilesize = @size", ("@size", _maxUploadBefore ?? DBNull.Value));
        }
    }

    // ---- forgetting the rows of a case --------------------------------------------------------------------------------------

    private static IFileStore Blobs(CoreScenarioKit kit) => kit.Services.GetRequiredService<IFileStore>();

    private static string Database(CoreScenarioKit kit) => TestProvider.DatabaseOf(kit.ConnectionString);

    private static string Key(CoreScenarioKit kit, Guid file) => $"{Database(kit)}/{file:D}";

    private static string Staging(CoreScenarioKit kit) => $"{Database(kit)}/_upload/";

    /// <summary>
    /// Deletes the rows of <paramref name="ids"/>: their upload and download sessions, their notes and <c>new_f4files</c> rows through
    /// the service, their <c>new_f4elastic</c> rows in SQL, every <c>fileattachment</c> row of them left, the blobs of those files and
    /// the blobs, staging and orphan records keyed by the ids themselves (the sweep cases).
    /// </summary>
    private async Task ForgetAsync(CoreScenarioKit kit, IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0) return;
        var inList = InList(ids);
        var files = (await TestSql.RowsAsync(kit.ConnectionString,
            $"SELECT fileattachmentid FROM data.fileattachment WHERE objectid IN ({inList}) OR fileattachmentid IN ({inList})")).Select(r => (Guid)r[0]!).ToList();
        await kit.ExecAsync($"DELETE FROM meta.filesession WHERE record_id IN ({inList})");
        foreach (var table in new[] { Note, Files })
        {
            var key = kit.Store.GetTable(table)!.PrimaryIdAttribute!;
            foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {key} FROM data.{table} WHERE {key} IN ({inList})"))
                await kit.Admin.DeleteAsync(table, (Guid)row[0]!);
        }
        await kit.ExecAsync($"DELETE FROM data.{Elastic} WHERE {Elastic}id IN ({inList})");
        await kit.ExecAsync($"DELETE FROM data.fileattachment WHERE objectid IN ({inList}) OR fileattachmentid IN ({inList})");
        await fx.DrainFileDeletionsAsync();
        foreach (var file in files.Concat(ids)) await Blobs(kit).DeleteAsync(Key(kit, file), default);
        foreach (var id in ids) await Blobs(kit).DeletePrefixAsync($"{Staging(kit)}{id:D}/", default);
        var keys = string.Join(", ", ids.SelectMany(id => new[] { Key(kit, id), $"{Staging(kit)}{id:D}/" }).Concat(files.Select(f => Key(kit, f)))
            .Select(k => "'" + k + "'"));
        await kit.ExecAsync($"DELETE FROM meta.fileorphan WHERE blob_key IN ({keys})");
    }

    // ---- dumps --------------------------------------------------------------------------------------------------------------

    /// <summary>A row of a case: its table and id.</summary>
    private sealed record Row(string Table, Guid Id);

    private static readonly Dictionary<string, string[]> Dumped = new(StringComparer.Ordinal)
    {
        [Files] = ["new_name", Doc, Doc + "_name", Pic, Pic + "id", Pic + "_timestamp", Text],
        [Elastic] = ["new_name", ElasticTables.PartitionId, Doc, Doc + "_name"],
        [Note] = ["subject", "filename", "mimetype", "filesize", "isdocument"],
    };

    /// <summary>
    /// The state of <paramref name="rows"/>: each data row (the columns of <see cref="Dumped"/>), its <c>fileattachment</c> rows (every
    /// column, by name; their ids are added to <paramref name="files"/>) and its upload and download sessions (kind, caller, column,
    /// file name, number of staged blocks).
    /// </summary>
    private static async Task StateAsync(CoreScenarioKit kit, StringBuilder text, IEnumerable<Row> rows, List<Guid> files)
    {
        foreach (var row in rows)
        {
            var columns = Dumped[row.Table];
            var key = kit.Store.GetTable(row.Table)!.PrimaryIdAttribute!;
            var found = new List<string>();
            await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
            await using (var cmd = TestSql.Command(conn, $"SELECT * FROM data.{row.Table} WHERE {key} = @id", ("@id", row.Id)))
            await using (var rd = await cmd.ExecuteReaderAsync())
                while (await rd.ReadAsync())
                {
                    var line = new StringBuilder();
                    var ordinals = Enumerable.Range(0, rd.FieldCount).ToDictionary(i => rd.GetName(i).ToLowerInvariant(), i => i, StringComparer.Ordinal);
                    foreach (var column in columns)
                        line.Append("      ").Append(column).Append(": ")
                            .Append(ordinals.TryGetValue(column, out var i) ? Value(column, rd.IsDBNull(i) ? null : rd.GetValue(i)) : "(no column)").Append('\n');
                    found.Add(line.ToString());
                }
            text.Append(CultureInfo.InvariantCulture, $"    data.{row.Table} {row.Id:D}: {found.Count} row(s)\n");
            foreach (var line in found) text.Append(line);
            await AttachmentRowsAsync(kit, text, row.Id, files);
            await SessionsAsync(kit, text, row.Id);
        }
    }

    /// <summary>The <c>fileattachment</c> rows whose <c>objectid</c> is <paramref name="id"/>, every column by name.</summary>
    private static async Task AttachmentRowsAsync(CoreScenarioKit kit, StringBuilder text, Guid id, List<Guid> files)
    {
        var rows = new List<string>();
        await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
        await using (var cmd = TestSql.Command(conn, "SELECT * FROM data.fileattachment WHERE objectid = @id ORDER BY regardingfieldname, filename", ("@id", id)))
        await using (var rd = await cmd.ExecuteReaderAsync())
            while (await rd.ReadAsync())
            {
                var line = new StringBuilder();
                foreach (var (name, i) in Enumerable.Range(0, rd.FieldCount).Select(i => (rd.GetName(i).ToLowerInvariant(), i)).OrderBy(c => c.Item1, StringComparer.Ordinal))
                {
                    var value = rd.IsDBNull(i) ? null : rd.GetValue(i);
                    if (name == "fileattachmentid" && value is Guid file && !files.Contains(file)) files.Add(file);
                    line.Append("        ").Append(name).Append(": ").Append(Value(name, value)).Append('\n');
                }
                rows.Add(line.ToString());
            }
        text.Append(CultureInfo.InvariantCulture, $"      fileattachment rows: {rows.Count}\n");
        for (var n = 0; n < rows.Count; n++) text.Append(CultureInfo.InvariantCulture, $"      [{n}]\n").Append(rows[n]);
    }

    /// <summary>The upload and download sessions of the record <paramref name="id"/>: kind, caller, column, file name and staged blocks.</summary>
    private static async Task SessionsAsync(CoreScenarioKit kit, StringBuilder text, Guid id)
    {
        var rows = await TestSql.RowsAsync(kit.ConnectionString,
            "SELECT kind, caller_id, entity_logical_name, attribute_logical_name, file_name, block_ids FROM meta.filesession WHERE record_id = @id",
            ("@id", id));
        var lines = rows.Select(r =>
        {
            var blocks = r[5] is string json && json.Length > 0 ? JsonNode.Parse(json) is JsonArray array ? array.Count : -1 : 0;
            return string.Create(CultureInfo.InvariantCulture,
                $"      session: {r[0]}, caller {(Guid)r[1]!:D}, {r[2]}.{r[3]}, file name {(r[4] is string n ? CoreDump.Quote(n) : "null")}, {blocks} block(s)\n");
        }).Order(StringComparer.Ordinal).ToList();
        text.Append(CultureInfo.InvariantCulture, $"      sessions: {lines.Count}\n");
        foreach (var line in lines) text.Append(line);
    }

    /// <summary>Whether the file store holds the blob of each of <paramref name="files"/>, with its length and SHA-256.</summary>
    private static async Task BlobsAsync(CoreScenarioKit kit, StringBuilder text, IEnumerable<Guid> files)
    {
        foreach (var file in files)
        {
            var key = Key(kit, file);
            if (await Blobs(kit).GetLengthAsync(key, default) is null)
            {
                text.Append(CultureInfo.InvariantCulture, $"    blob {file:D}: none\n");
                continue;
            }
            await using var stream = await Blobs(kit).OpenReadAsync(key, 0, null, default);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            text.Append(CultureInfo.InvariantCulture, $"    blob {file:D}: {Hash(copy.ToArray())}\n");
        }
    }

    /// <summary>The staging folders (<c>{database}/_upload/{session}/</c>) the store holds, with their blocks.</summary>
    private static async Task<Dictionary<string, int>> StagingAsync(CoreScenarioKit kit)
    {
        var folders = new Dictionary<string, int>(StringComparer.Ordinal);
        await foreach (var key in Blobs(kit).ListAsync(Staging(kit), default))
        {
            var folder = key[Staging(kit).Length..].Split('/')[0];
            folders[folder] = folders.GetValueOrDefault(folder) + 1;
        }
        return folders;
    }

    /// <summary>The file blobs (<c>{database}/{id}</c>) the store holds.</summary>
    private static async Task<HashSet<string>> FileBlobsAsync(CoreScenarioKit kit)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var key in Blobs(kit).ListAsync(Database(kit) + "/", default))
            if (key.Split('/').Length == 2) keys.Add(key);
        return keys;
    }

    /// <summary>A stored value as <c>Type:value</c>, as <c>FileRowProbeTests</c> writes it; an image timestamp is <c>{volatile}</c>.</summary>
    private static string Value(string column, object? v) => v switch
    {
        null => "null",
        _ when column.EndsWith("_timestamp", StringComparison.Ordinal) => "{volatile}",
        _ when column == "versionnumber" => "{rowversion}",
        byte[] bytes when column == Pic => string.Create(CultureInfo.InvariantCulture, $"Thumbnail:[{bytes.Length > 0}]"),
        int code when code >= 10000 && (column.EndsWith("type", StringComparison.Ordinal) || column.EndsWith("typecode", StringComparison.Ordinal)) => "Int32:{otc}",
        string s => "String:" + CoreDump.Quote(s),
        Guid g => "Guid:" + g.ToString("D"),
        DateTime d when d.Year < CoreDump.FixedDateYear => "DateTime:" + d.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture),
        DateTime => "DateTime:{date}",
        DateTimeOffset => "DateTimeOffset:{date}",
        bool b => "Boolean:" + (b ? "True" : "False"),
        byte[] bytes => "Byte[]:" + Hash(bytes),
        IFormattable f => v.GetType().Name + ":" + f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.GetType().Name + ":" + v,
    };

    // ---- outcomes -----------------------------------------------------------------------------------------------------------

    /// <summary>A continuation token, whatever writes it, as <c>{token}</c>.</summary>
    private static string Tokens(string text) => text.Replace("{FileContinuationToken}", "{token}", StringComparison.Ordinal);

    /// <summary>The fault that replaced a response: type, error code, HTTP status and message.</summary>
    private static string FaultText(Exception ex) => CoreDump.Response(null, ex);

    /// <summary>
    /// A response (<see cref="CoreDump.ValueText"/>: its CLR type, <c>ResponseName</c> and every result, a token as <c>{token}</c>) or the
    /// fault that replaced it.
    /// </summary>
    private static string Outcome(object? response, Exception? fault) =>
        fault is not null ? FaultText(fault) : Tokens(CoreDump.ValueText("Response", response, byName: true));

    private static async Task<(T? Response, string Text)> CallAsync<T>(Func<Task<T>> call) where T : class
    {
        try
        {
            var response = await call();
            return (response, Outcome(response, null));
        }
        catch (Exception ex)
        {
            return (null, Outcome(null, ex));
        }
    }

    /// <summary>The token a response holds (an SDK or a model response), or null.</summary>
    private static string? TokenOf(object? response) => response switch
    {
        OrganizationResponse sdk when sdk.Results.TryGetValue("FileContinuationToken", out var t) => t as string,
        Response model when model.Results.TryGetValue("FileContinuationToken", out var t) => t as string,
        _ => null,
    };

    // ---- the doors ----------------------------------------------------------------------------------------------------------

    /// <summary><paramref name="request"/> through the organization service of <paramref name="service"/> (the administrator's by default).</summary>
    private static async Task<(OrganizationResponse? Response, string Text)> ServiceAsync(CoreScenarioKit kit, OrganizationRequest request,
        OrganizationService? service = null)
    {
        var before = CoreDump.RequestText(request);
        var (response, text) = await CallAsync(() => (service ?? kit.Admin).ExecuteAsync(request));
        return (response, text + CallerRequest(before, CoreDump.RequestText(request)));
    }

    /// <summary>The caller's request after the call: <c>unchanged</c>, or its dump.</summary>
    private static string CallerRequest(string before, string after) =>
        before == after ? "caller's request: unchanged\n" : "caller's request after the call:\n" + Indent(after, 1);

    private static string Indent(string text, int depth) =>
        string.Concat(text.TrimEnd('\n').Split('\n').Select(l => new string(' ', depth * 2) + l + "\n"));

    /// <summary>
    /// <paramref name="request"/> through the SOAP endpoint (an <c>Execute</c> envelope): the response deserialized as the client does
    /// it, or the SOAP fault (HTTP status, error code and message).
    /// </summary>
    private async Task<(OrganizationResponse? Response, string Text)> SoapAsync(OrganizationRequest request)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, SoapPath)
        {
            Content = new StringContent(OrganizationSoapEndpointTests.Envelope(OrganizationSoapEndpointTests.Execute(request)), Encoding.UTF8, "text/xml"),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
        using var response = await fx.Client.SendAsync(message);
        if (response.StatusCode == System.Net.HttpStatusCode.OK)
        {
            var typed = await OrganizationSoapEndpointTests.ExecuteResultAsync(response);
            return (typed, Outcome(typed, null));
        }
        XNamespace contracts = "http://schemas.microsoft.com/xrm/2011/Contracts";
        var fault = XDocument.Parse(await response.Content.ReadAsStringAsync()).Descendants(contracts + "OrganizationServiceFault").Single();
        var code = (int)fault.Element(contracts + "ErrorCode")!;
        return (null, string.Create(CultureInfo.InvariantCulture, $"SOAP fault: {(int)response.StatusCode} 0x{code:X8} ")
                      + CoreDump.Quote((string)fault.Element(contracts + "Message")!) + "\n");
    }

    private static readonly Regex JsonToken = new("\"FileContinuationToken\":\"[^\"]*\"");
    private static readonly Regex SessionToken = new("sessiontoken=[^&\\s]*");
    private static readonly Regex JsonData = new("\"Data\":\"([^\"]*)\"");

    /// <summary>An HTTP answer: its status, the file headers it carries, and its body (JSON compact, a binary body by length and hash).</summary>
    private async Task<(int Status, string? Json, string Text, string? Location)> HttpAsync(HttpMethod method, string path, HttpContent? content = null,
        Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
        configure?.Invoke(request);
        using var response = await fx.Client.SendAsync(request);
        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"Status: {(int)response.StatusCode}\n"));
        foreach (var header in new[] { "Content-Type", "Location", "x-ms-file-name", "x-ms-file-size", "mimetype", "x-ms-chunk-size" })
            if (response.Headers.TryGetValues(header, out var values) || response.Content.Headers.TryGetValues(header, out values))
            {
                var value = string.Join(",", values);
                if (header == "Location") value = SessionToken.Replace(value[value.IndexOf(Api, StringComparison.Ordinal)..], "sessiontoken={token}");
                text.Append(header).Append(": ").Append(value).Append('\n');
            }
        var bytes = await response.Content.ReadAsByteArrayAsync();
        string? json = null;
        if (bytes.Length == 0) text.Append("(no body)\n");
        else if (response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.Ordinal) == true)
        {
            json = Encoding.UTF8.GetString(bytes);
            var compact = JsonNode.Parse(json)!.ToJsonString(Relaxed);
            compact = JsonToken.Replace(compact, "\"FileContinuationToken\":\"{token}\"");
            compact = JsonData.Replace(compact, m => "\"Data\":\"base64 of " + Hash(Convert.FromBase64String(m.Groups[1].Value)) + "\"");
            text.Append(compact).Append('\n');
        }
        else text.Append("body: ").Append(Hash(bytes)).Append('\n');
        return ((int)response.StatusCode, json, text.ToString(), response.Headers.Location?.PathAndQuery);
    }

    private Task<(int Status, string? Json, string Text, string? Location)> ActionAsync(string action, JsonObject body) =>
        HttpAsync(HttpMethod.Post, Api + action, new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));

    private static JsonObject Target(string table, Guid id) =>
        new() { ["@odata.type"] = $"Microsoft.Dynamics.CRM.{table}", [table + "id"] = id.ToString() };

    private static ByteArrayContent Octets(byte[] bytes, int offset = 0, int? count = null)
    {
        var content = new ByteArrayContent(bytes, offset, count ?? bytes.Length - offset);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }

    private static string Set(CoreScenarioKit kit, string table) => kit.Store.GetTable(table)!.EntitySetName!;

    /// <summary>
    /// <paramref name="body"/> with the host's <see cref="IPipelineCore"/> in a session of a transaction, committed or rolled back after; the
    /// <c>fileattachment</c> rows of <paramref name="ids"/> the transaction sees before it ends are added to <paramref name="files"/>.
    /// </summary>
    private static async Task<string> InTransactionAsync(CoreScenarioKit kit, bool commit, IReadOnlyCollection<Guid> ids, List<Guid> files,
        Func<IPipelineCore, DataSession, Task<string>> body)
    {
        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<IPipelineCore>();
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var tx = await conn.BeginTransactionAsync();
        var session = new DataSession(conn, tx);
        var ended = false;
        try
        {
            var text = await body(core, session);
            var seen = new List<Guid>();
            await using (var cmd = TestSql.Command(conn, tx,
                             $"SELECT fileattachmentid FROM data.fileattachment WHERE objectid IN ({InList(ids)}) ORDER BY regardingfieldname, filename"))
            await using (var rd = await cmd.ExecuteReaderAsync())
                while (await rd.ReadAsync()) seen.Add(rd.GetGuid(0));
            text += string.Create(CultureInfo.InvariantCulture, $"fileattachment rows of the case in the transaction: {seen.Count}\n");
            foreach (var file in seen)
            {
                text += string.Create(CultureInfo.InvariantCulture, $"  {file:D}\n");
                if (!files.Contains(file)) files.Add(file);
            }
            if (commit)
            {
                await tx.CommitAsync();
                session.Committed();
                ended = true;
                text += "committed\n";
            }
            return text;
        }
        finally
        {
            if (!ended)
            {
                await tx.RollbackAsync();
                session.RolledBack();
            }
        }
    }

    /// <summary>The nested delegate a plug-in's call hands the boundary: the request through the pipeline in the same session.</summary>
    private static SdkNestedRequest SdkNested(CoreScenarioKit kit, DataSession session) => async (request, ct) =>
    {
        using var scope = kit.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PipelineExecutor>().ExecuteAsync(request,
            new InvocationContext(kit.Caller, kit.Caller.UserId, 1, null, session, Guid.NewGuid()), ct);
    };

    /// <summary>The nested delegate of a model caller: the model request through the pipeline's model entry in the same session.</summary>
    private static NestedRequest ModelNested(CoreScenarioKit kit, DataSession session) => async (request, ct) =>
    {
        using var scope = kit.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PipelineExecutor>().ExecuteModelAsync(request,
            new InvocationContext(kit.Caller, kit.Caller.UserId, 1, null, session, Guid.NewGuid()), ct);
    };

    /// <summary><paramref name="request"/> through <c>CoreSdkBoundary.ExecuteCoreAsync</c> (what a plug-in calls), the caller's request after.</summary>
    private static async Task<(OrganizationResponse? Response, string Text)> BoundaryAsync(CoreScenarioKit kit, IPipelineCore core, DataSession session,
        OrganizationRequest request, SdkNestedRequest? nested, IReadOnlyDictionary<string, object?>? serverValues = null)
    {
        var before = CoreDump.RequestText(request);
        var (response, text) = await CallAsync(() => CoreSdkBoundary.ExecuteCoreAsync(core, request, kit.Caller, session, nested, serverValues));
        return (response, text + CallerRequest(before, CoreDump.RequestText(request)));
    }

    /// <summary>The model request <paramref name="request"/> through <see cref="IPipelineCore.ExecuteCoreAsync"/> (a model caller, no mirror).</summary>
    private static async Task<(Response? Response, string Text)> ModelAsync(CoreScenarioKit kit, IPipelineCore core, DataSession session, Request request,
        NestedRequest? nested)
    {
        var before = CoreDump.ValueText("Request", request.Parameters, byName: true);
        var (response, text) = await CallAsync(() => core.ExecuteCoreAsync(request, new CoreCall(kit.Caller, session, nested), default));
        var after = CoreDump.ValueText("Request", request.Parameters, byName: true);
        return (response, text + (before == after ? "caller's request: unchanged\n" : "caller's request after the call:\n" + Indent(after, 1)));
    }

    // ---- a case -------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// One case: the rows of its ids forgotten, <paramref name="arrange"/> run and its state written (when it arranges anything), then
    /// <paramref name="act"/>'s answer, the state after the commit and, once the deletion queue is idle, the blobs of every file seen
    /// (arranged, written or named by <paramref name="act"/>) and the staging folders the case left.
    /// </summary>
    private async Task CaseAsync(CoreScenarioKit kit, StringBuilder text, List<Guid> used, string door, string name, Row[] rows,
        Func<Task>? arrange, Func<List<Guid>, Task<string>> act)
    {
        var ids = rows.Select(r => r.Id).ToList();
        used.AddRange(ids);
        await ForgetAsync(kit, ids);
        var files = new List<Guid>();
        text.Append(door).Append(' ').Append(name).Append(":\n");
        if (arrange is not null)
        {
            await arrange();
            await fx.DrainFileDeletionsAsync();
            text.Append("  arranged:\n");
            await StateAsync(kit, text, rows, files);
        }
        var staging = await StagingAsync(kit);
        var blobs = await FileBlobsAsync(kit);
        var outcome = await act(files);
        text.Append(Indent(outcome, 1));
        text.Append("  after the commit:\n");
        await StateAsync(kit, text, rows, files);
        await fx.DrainFileDeletionsAsync();
        text.Append("  after the deletion queue is idle:\n");
        if (files.Count == 0) text.Append("    no file\n");
        await BlobsAsync(kit, text, files);
        var others = (await FileBlobsAsync(kit)).Where(k => !blobs.Contains(k) && !files.Any(f => k == Key(kit, f))).ToList();
        text.Append(CultureInfo.InvariantCulture, $"    other blobs left: {others.Count}\n");
        foreach (var key in others) await Blobs(kit).DeleteAsync(key, default);
        var left = (await StagingAsync(kit)).Where(f => !staging.ContainsKey(f.Key)).ToList();
        text.Append(CultureInfo.InvariantCulture, $"    staging folders left: {left.Count}, blocks {left.Sum(f => f.Value)}\n");
        foreach (var (folder, _) in left) await Blobs(kit).DeletePrefixAsync($"{Staging(kit)}{folder}/", default);
    }

    // ---- arrangements -------------------------------------------------------------------------------------------------------

    /// <summary>A <c>new_f4files</c> row <paramref name="id"/>, with a file in <c>new_doc</c> and the image in <c>new_pic</c> when asked.</summary>
    private static async Task FilesRowAsync(CoreScenarioKit kit, Guid id, bool doc = false, bool pic = false)
    {
        await kit.Admin.CreateAsync(new Entity(Files, id) { ["new_name"] = "f4 row", [Text] = "f4 text" });
        if (doc) await UploadAsync(kit, new EntityReference(Files, id), Doc, "first.txt", "text/plain", Small);
        if (pic) await kit.Admin.UpdateAsync(new Entity(Files, id) { [Pic] = Image });
    }

    /// <summary>InitializeFileBlocksUpload, two UploadBlocks and CommitFileBlocksUpload of <paramref name="bytes"/> through the service.</summary>
    private static async Task<CommitFileBlocksUploadResponse> UploadAsync(CoreScenarioKit kit, EntityReference record, string column, string fileName,
        string mimeType, byte[] bytes)
    {
        var token = await InitializeUploadAsync(kit, record, column, fileName);
        var (a, b) = Halves(bytes, bytes.Length / 2);
        await kit.Admin.ExecuteAsync(new UploadBlockRequest { FileContinuationToken = token, BlockId = Block(0), BlockData = a });
        await kit.Admin.ExecuteAsync(new UploadBlockRequest { FileContinuationToken = token, BlockId = Block(1), BlockData = b });
        return (CommitFileBlocksUploadResponse)await kit.Admin.ExecuteAsync(new CommitFileBlocksUploadRequest
        {
            FileContinuationToken = token, BlockList = [Block(0), Block(1)], FileName = fileName, MimeType = mimeType,
        });
    }

    private static async Task<string> InitializeUploadAsync(CoreScenarioKit kit, EntityReference record, string column, string fileName) =>
        ((InitializeFileBlocksUploadResponse)await kit.Admin.ExecuteAsync(new InitializeFileBlocksUploadRequest
        {
            Target = record, FileAttributeName = column, FileName = fileName,
        })).FileContinuationToken;

    private static async Task<string> InitializeDownloadAsync(CoreScenarioKit kit, EntityReference record, string column) =>
        ((InitializeFileBlocksDownloadResponse)await kit.Admin.ExecuteAsync(new InitializeFileBlocksDownloadRequest
        {
            Target = record, FileAttributeName = column,
        })).FileContinuationToken;

    private static async Task<Guid> FileOfAsync(CoreScenarioKit kit, Guid id, string column) =>
        (Guid)(await kit.ScalarAsync($"SELECT {column} FROM data.{Files} WHERE {Files}id = '{id:D}'"))!;

    private static OrganizationRequest Raw(string name, params (string Name, object? Value)[] parameters)
    {
        var request = new OrganizationRequest(name);
        foreach (var (key, value) in parameters) request.Parameters[key] = value;
        return request;
    }

    private static Request ModelRequest(string name, params (string Name, object? Value)[] parameters)
    {
        var request = new Request { Name = name };
        foreach (var (key, value) in parameters) request.Parameters[key] = value;
        return request;
    }

    // ---- File_messages_are_todays -------------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 1 → <c>messages.txt</c>: each file message without each parameter and with a wrong type or value, the tokens of
    /// another user, of the other kind and unknown, the names in another case, through the organization service; server values on a
    /// file message and on <c>NoSuchMessage</c>, and CommitFileBlocksUpload and DeleteFile without a nested delegate, through the core
    /// boundary in a transaction rolled back.
    /// </summary>
    [Fact]
    public async Task File_messages_are_todays()
    {
        await using var kit = await StartAsync();
        await EnsureOtherUserAsync(kit);
        kit.Name(OtherUser, "other user");
        var other = ServiceFor(fx, OtherObject);
        var text = new StringBuilder("--- messages ---\n");
        var used = new List<Guid>();
        var next = 400;
        Guid New(string role)
        {
            var id = Range(next, 599);
            kit.Name(id, string.Create(CultureInfo.InvariantCulture, $"{role} {next}"));
            next++;
            return id;
        }
        try
        {
            // A case on a new_f4files row: the arrangement gives the token the request reads, if any.
            async Task RowCase(string name, Func<Guid, Task<string?>> arrange, Func<Guid, string?, OrganizationRequest> request, OrganizationService? service = null)
            {
                var id = New("row");
                string? token = null;
                await CaseAsync(kit, text, used, "service", name, [new(Files, id)], async () => token = await arrange(id),
                    async _ => (await ServiceAsync(kit, request(id, token), service)).Text);
            }
            async Task<string?> Row(Guid id)
            {
                await FilesRowAsync(kit, id);
                return null;
            }
            async Task<string?> WithDoc(Guid id)
            {
                await FilesRowAsync(kit, id, doc: true);
                return null;
            }
            async Task<string?> UploadSession(Guid id)
            {
                await FilesRowAsync(kit, id);
                return await InitializeUploadAsync(kit, new EntityReference(Files, id), Doc, "upload.txt");
            }
            async Task<string?> StagedSession(Guid id)
            {
                var token = await UploadSession(id);
                var (a, b) = Halves(Small, 300);
                await kit.Admin.ExecuteAsync(new UploadBlockRequest { FileContinuationToken = token, BlockId = Block(0), BlockData = a });
                await kit.Admin.ExecuteAsync(new UploadBlockRequest { FileContinuationToken = token, BlockId = Block(1), BlockData = b });
                return token;
            }
            async Task<string?> DownloadSession(Guid id)
            {
                await FilesRowAsync(kit, id, doc: true);
                return await InitializeDownloadAsync(kit, new EntityReference(Files, id), Doc);
            }
            EntityReference Target(Guid id) => new(Files, id);
            var longName = new string('n', FileColumns.FileNameLength - 4) + ".txt!";

            // ---- InitializeFileBlocksUpload ----
            const string IU = "InitializeFileBlocksUpload";
            (string Name, Func<Guid, (string, object?)[]> Parameters)[] uploadInits =
            [
                ("of a file (a session opened)", id => [("Target", Target(id)), ("FileAttributeName", Doc), ("FileName", "upload.txt")]),
                ("of an image (a session opened)", id => [("Target", Target(id)), ("FileAttributeName", Pic), ("FileName", "upload.png")]),
                ("without Target", _ => [("FileAttributeName", Doc), ("FileName", "upload.txt")]),
                ("with Target an Entity", id => [("Target", new Entity(Files, id)), ("FileAttributeName", Doc), ("FileName", "upload.txt")]),
                ("with Target a string", id => [("Target", id.ToString()), ("FileAttributeName", Doc), ("FileName", "upload.txt")]),
                ("with Target without a table", id => [("Target", new EntityReference { Id = id }), ("FileAttributeName", Doc), ("FileName", "upload.txt")]),
                ("with Target of an unknown table", id => [("Target", new EntityReference("new_f4nosuchtable", id)), ("FileAttributeName", Doc), ("FileName", "upload.txt")]),
                ("with Target of an unknown id", _ => [("Target", Target(CoreScenarioKit.UnknownId)), ("FileAttributeName", Doc), ("FileName", "upload.txt")]),
                ("without FileAttributeName", id => [("Target", Target(id)), ("FileName", "upload.txt")]),
                ("with FileAttributeName a number", id => [("Target", Target(id)), ("FileAttributeName", 5), ("FileName", "upload.txt")]),
                ("with FileAttributeName a column that is no file column", id => [("Target", Target(id)), ("FileAttributeName", Text), ("FileName", "upload.txt")]),
                ("with FileAttributeName an unknown column", id => [("Target", Target(id)), ("FileAttributeName", "new_nosuchcolumn"), ("FileName", "upload.txt")]),
                ("without FileName", id => [("Target", Target(id)), ("FileAttributeName", Doc)]),
                ("with FileName empty", id => [("Target", Target(id)), ("FileAttributeName", Doc), ("FileName", "")]),
                ("with FileName over the length", id => [("Target", Target(id)), ("FileAttributeName", Doc), ("FileName", longName)]),
                ("with FileName a number", id => [("Target", Target(id)), ("FileAttributeName", Doc), ("FileName", 5)]),
                ("with Target of an unknown id and FileAttributeName a column that is no file column (which check comes first)",
                    _ => [("Target", Target(CoreScenarioKit.UnknownId)), ("FileAttributeName", Text), ("FileName", "upload.txt")]),
                ("with FileAttributeName a column that is no file column and FileName empty (which check comes first)",
                    id => [("Target", Target(id)), ("FileAttributeName", Text), ("FileName", "")]),
                ("with Target of an unknown id and FileName empty (which check comes first)",
                    _ => [("Target", Target(CoreScenarioKit.UnknownId)), ("FileAttributeName", Doc), ("FileName", "")]),
            ];
            foreach (var (name, parameters) in uploadInits)
                await RowCase($"{IU} {name}", Row, (id, _) => Raw(IU, parameters(id)));
            await RowCase($"{IU} named in another case (initializefileblocksupload)", Row,
                (id, _) => Raw("initializefileblocksupload", ("Target", Target(id)), ("FileAttributeName", Doc), ("FileName", "upload.txt")));

            // ---- UploadBlock ----
            const string UB = "UploadBlock";
            await RowCase($"{UB} of a block (staged)", UploadSession,
                (_, token) => new UploadBlockRequest { FileContinuationToken = token, BlockId = Block(0), BlockData = Small[..300] });
            await RowCase($"{UB} of 1,500 bytes (over new_doc's MaxSizeInKB: the session ended)", UploadSession,
                (_, token) => new UploadBlockRequest { FileContinuationToken = token, BlockId = Block(0), BlockData = Big });
            await RowCase($"{UB} without FileContinuationToken", UploadSession, (_, _) => Raw(UB, ("BlockId", Block(0)), ("BlockData", Small[..300])));
            await RowCase($"{UB} with an unknown token", UploadSession,
                (_, _) => Raw(UB, ("FileContinuationToken", "f4-not-a-token"), ("BlockId", Block(0)), ("BlockData", Small[..300])));
            await RowCase($"{UB} with the token of another user", UploadSession,
                (_, token) => Raw(UB, ("FileContinuationToken", token), ("BlockId", Block(0)), ("BlockData", Small[..300])), other);
            await RowCase($"{UB} with the token of a download", DownloadSession,
                (_, token) => Raw(UB, ("FileContinuationToken", token), ("BlockId", Block(0)), ("BlockData", Small[..300])));
            await RowCase($"{UB} with a token a number", UploadSession,
                (_, _) => Raw(UB, ("FileContinuationToken", 5), ("BlockId", Block(0)), ("BlockData", Small[..300])));
            await RowCase($"{UB} without BlockId", UploadSession, (_, token) => Raw(UB, ("FileContinuationToken", token), ("BlockData", Small[..300])));
            await RowCase($"{UB} with BlockId not base64", UploadSession,
                (_, token) => Raw(UB, ("FileContinuationToken", token), ("BlockId", "f4 not base64"), ("BlockData", Small[..300])));
            await RowCase($"{UB} without BlockData", UploadSession, (_, token) => Raw(UB, ("FileContinuationToken", token), ("BlockId", Block(0))));
            await RowCase($"{UB} with BlockData a string", UploadSession,
                (_, token) => Raw(UB, ("FileContinuationToken", token), ("BlockId", Block(0)), ("BlockData", Convert.ToBase64String(Small[..300]))));
            await RowCase($"{UB} without BlockData and with an unknown token (which check comes first)", UploadSession,
                (_, _) => Raw(UB, ("FileContinuationToken", "f4-not-a-token"), ("BlockId", Block(0))));
            await RowCase($"{UB} without BlockId and without BlockData (which check comes first)", UploadSession,
                (_, token) => Raw(UB, ("FileContinuationToken", token)));
            await RowCase($"{UB} named in another case (uploadblock)", UploadSession,
                (_, token) => Raw("uploadblock", ("FileContinuationToken", token), ("BlockId", Block(0)), ("BlockData", Small[..300])));

            // ---- CommitFileBlocksUpload ----
            const string CB = "CommitFileBlocksUpload";
            (string, object?)[] Commit(string? token, params (string Name, object? Value)[] changes)
            {
                var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["FileContinuationToken"] = token, ["BlockList"] = new[] { Block(0), Block(1) }, ["FileName"] = "upload.txt", ["MimeType"] = "text/plain",
                };
                foreach (var (name, value) in changes)
                    if (value is Missing) parameters.Remove(name);
                    else parameters[name] = value;
                return [.. parameters.Select(p => (p.Key, p.Value))];
            }
            (string Name, Func<string?, (string, object?)[]> Parameters, OrganizationService? Service)[] commits =
            [
                ("of a file (the file written)", t => Commit(t), null),
                ("without FileContinuationToken", t => Commit(t, ("FileContinuationToken", Missing.Value)), null),
                ("with an unknown token", t => Commit(t, ("FileContinuationToken", "f4-not-a-token")), null),
                ("with the token of another user", t => Commit(t), other),
                ("without BlockList", t => Commit(t, ("BlockList", Missing.Value)), null),
                ("with BlockList a string", t => Commit(t, ("BlockList", Block(0))), null),
                ("with BlockList naming an unknown block", t => Commit(t, ("BlockList", new[] { Block(0), Block(7) })), null),
                ("with BlockList naming a block twice", t => Commit(t, ("BlockList", new[] { Block(0), Block(0), Block(1) })), null),
                ("with BlockList leaving a block out", t => Commit(t, ("BlockList", new[] { Block(0) })), null),
                ("without FileName", t => Commit(t, ("FileName", Missing.Value)), null),
                ("with FileName empty", t => Commit(t, ("FileName", "")), null),
                ("with FileName over the length", t => Commit(t, ("FileName", longName)), null),
                ("without MimeType", t => Commit(t, ("MimeType", Missing.Value)), null),
                ("with MimeType a number", t => Commit(t, ("MimeType", 5)), null),
                ("without BlockList and with an unknown token (which check comes first)",
                    _ => Commit("f4-not-a-token", ("BlockList", Missing.Value)), null),
                ("without MimeType and with an unknown token (which check comes first)",
                    _ => Commit("f4-not-a-token", ("MimeType", Missing.Value)), null),
                ("without FileName and without MimeType (which check comes first)", t => Commit(t, ("FileName", Missing.Value), ("MimeType", Missing.Value)), null),
                ("with an unknown token and BlockList naming an unknown block (which check comes first)",
                    _ => Commit("f4-not-a-token", ("BlockList", new[] { Block(7) })), null),
            ];
            foreach (var (name, parameters, service) in commits)
                await RowCase($"{CB} {name}", StagedSession, (_, token) => Raw(CB, parameters(token)), service);
            await RowCase($"{CB} with the token of a download", DownloadSession, (_, token) => Raw(CB, Commit(token)));
            await RowCase($"{CB} named in another case (commitfileblocksupload)", StagedSession, (_, token) => Raw("commitfileblocksupload", Commit(token)));

            // ---- DeleteFile ----
            const string DF = "DeleteFile";
            {
                var id = New("row");
                await CaseAsync(kit, text, used, "service", $"{DF} of the file of a row (the column cleared)", [new(Files, id)], () => FilesRowAsync(kit, id, doc: true),
                    async _ => (await ServiceAsync(kit, new DeleteFileRequest { FileId = await FileOfAsync(kit, id, Doc) })).Text);
            }
            await RowCase($"{DF} without FileId", WithDoc, (_, _) => Raw(DF));
            await RowCase($"{DF} with FileId a string", WithDoc, (_, _) => Raw(DF, ("FileId", CoreScenarioKit.UnknownId.ToString())));
            await RowCase($"{DF} with FileId unknown", WithDoc, (_, _) => Raw(DF, ("FileId", CoreScenarioKit.UnknownId)));
            {
                var id = New("row");
                await CaseAsync(kit, text, used, "service", $"{DF} with FileId a string naming the file of a row", [new(Files, id)],
                    () => FilesRowAsync(kit, id, doc: true),
                    async _ => (await ServiceAsync(kit, Raw(DF, ("FileId", (await FileOfAsync(kit, id, Doc)).ToString())))).Text);
            }
            {
                var note = New("note");
                await CaseAsync(kit, text, used, "service", $"{DF} of a note body's file", [new(Note, note)],
                    () => kit.Admin.CreateAsync(new Entity(Note, note)
                    {
                        ["subject"] = "f4 note", ["filename"] = "plan.txt", ["documentbody"] = Convert.ToBase64String(Bytes(24, 3)),
                    }),
                    async _ =>
                    {
                        var file = (Guid)(await kit.ScalarAsync($"SELECT fileattachmentid FROM data.fileattachment WHERE objectid = '{note:D}'"))!;
                        return (await ServiceAsync(kit, new DeleteFileRequest { FileId = file })).Text;
                    });
            }
            {
                var id = New("row");
                await CaseAsync(kit, text, used, "service", $"{DF} named in another case (deletefile)", [new(Files, id)], () => FilesRowAsync(kit, id, doc: true),
                    async _ => (await ServiceAsync(kit, Raw("deletefile", ("FileId", await FileOfAsync(kit, id, Doc))))).Text);
            }

            // ---- InitializeFileBlocksDownload ----
            const string ID = "InitializeFileBlocksDownload";
            (string Name, Func<Guid, (string, object?)[]> Parameters)[] downloadInits =
            [
                ("of a file (a session opened)", id => [("Target", Target(id)), ("FileAttributeName", Doc)]),
                ("without Target", _ => [("FileAttributeName", Doc)]),
                ("with Target an Entity", id => [("Target", new Entity(Files, id)), ("FileAttributeName", Doc)]),
                ("with Target a string", id => [("Target", id.ToString()), ("FileAttributeName", Doc)]),
                ("with Target without a table", id => [("Target", new EntityReference { Id = id }), ("FileAttributeName", Doc)]),
                ("with Target of an unknown table", id => [("Target", new EntityReference("new_f4nosuchtable", id)), ("FileAttributeName", Doc)]),
                ("with Target of an unknown id", _ => [("Target", Target(CoreScenarioKit.UnknownId)), ("FileAttributeName", Doc)]),
                ("without FileAttributeName", id => [("Target", Target(id))]),
                ("with FileAttributeName a number", id => [("Target", Target(id)), ("FileAttributeName", 5)]),
                ("with FileAttributeName a column that is no file column", id => [("Target", Target(id)), ("FileAttributeName", Text)]),
                ("of an empty image column", id => [("Target", Target(id)), ("FileAttributeName", Pic)]),
                ("with Target of an unknown id and FileAttributeName a column that is no file column (which check comes first)",
                    _ => [("Target", Target(CoreScenarioKit.UnknownId)), ("FileAttributeName", Text)]),
            ];
            foreach (var (name, parameters) in downloadInits)
                await RowCase($"{ID} {name}", WithDoc, (id, _) => Raw(ID, parameters(id)));
            await RowCase($"{ID} of an empty file column", Row, (id, _) => Raw(ID, ("Target", Target(id)), ("FileAttributeName", Doc)));
            await RowCase($"{ID} named in another case (initializefileblocksdownload)", WithDoc,
                (id, _) => Raw("initializefileblocksdownload", ("Target", Target(id)), ("FileAttributeName", Doc)));

            // ---- DownloadBlock ----
            const string DB = "DownloadBlock";
            (string, object?)[] Download(string? token, params (string Name, object? Value)[] changes)
            {
                var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["FileContinuationToken"] = token, ["Offset"] = 0L, ["BlockLength"] = 600L,
                };
                foreach (var (name, value) in changes)
                    if (value is Missing) parameters.Remove(name);
                    else parameters[name] = value;
                return [.. parameters.Select(p => (p.Key, p.Value))];
            }
            (string Name, Func<string?, (string, object?)[]> Parameters, OrganizationService? Service)[] downloads =
            [
                ("of the whole file (Offset and BlockLength longs)", t => Download(t), null),
                ("with Offset an int", t => Download(t, ("Offset", 100)), null),
                ("with Offset a long", t => Download(t, ("Offset", 100L)), null),
                ("with Offset a string", t => Download(t, ("Offset", "100")), null),
                ("with Offset negative", t => Download(t, ("Offset", -1L)), null),
                ("with Offset at the end", t => Download(t, ("Offset", 600L)), null),
                ("with Offset past the end", t => Download(t, ("Offset", 601L)), null),
                ("without Offset", t => Download(t, ("Offset", Missing.Value)), null),
                ("with BlockLength an int", t => Download(t, ("BlockLength", 100)), null),
                ("with BlockLength a string", t => Download(t, ("BlockLength", "100")), null),
                ("with BlockLength 0", t => Download(t, ("BlockLength", 0L)), null),
                ("with BlockLength over 4 MB", t => Download(t, ("BlockLength", 4194305L)), null),
                ("with BlockLength past the end", t => Download(t, ("Offset", 500L), ("BlockLength", 400L)), null),
                ("without BlockLength", t => Download(t, ("BlockLength", Missing.Value)), null),
                ("without FileContinuationToken", t => Download(t, ("FileContinuationToken", Missing.Value)), null),
                ("with an unknown token", t => Download(t, ("FileContinuationToken", "f4-not-a-token")), null),
                ("with the token of another user", t => Download(t), other),
                ("without Offset and without BlockLength (which check comes first)", t => Download(t, ("Offset", Missing.Value), ("BlockLength", Missing.Value)), null),
                ("without Offset and with an unknown token (which check comes first)",
                    _ => Download("f4-not-a-token", ("Offset", Missing.Value)), null),
                ("with Offset negative and BlockLength 0 (which check comes first)", t => Download(t, ("Offset", -1L), ("BlockLength", 0L)), null),
                ("with Offset negative and an unknown token (which check comes first)", _ => Download("f4-not-a-token", ("Offset", -1L)), null),
                ("without BlockLength and with an unknown token (which check comes first)",
                    _ => Download("f4-not-a-token", ("BlockLength", Missing.Value)), null),
            ];
            foreach (var (name, parameters, service) in downloads)
                await RowCase($"{DB} {name}", DownloadSession, (_, token) => Raw(DB, parameters(token)), service);
            await RowCase($"{DB} with the token of an upload", StagedSession, (_, token) => Raw(DB, Download(token)));
            await RowCase($"{DB} named in another case (downloadblock)", DownloadSession, (_, token) => Raw("downloadblock", Download(token)));

            // ---- the core boundary: server values and the nested delegate, in a transaction rolled back ----
            async Task BoundaryCase(string name, Func<Guid, Task<string?>> arrange, Func<Guid, string?, OrganizationRequest> request, bool nested,
                IReadOnlyDictionary<string, object?>? serverValues = null)
            {
                var id = New("row");
                string? token = null;
                await CaseAsync(kit, text, used, "boundary", name + ", in a transaction rolled back", [new(Files, id)], async () => token = await arrange(id),
                    files => InTransactionAsync(kit, false, [id], files, async (core, session) =>
                        (await BoundaryAsync(kit, core, session, request(id, token), nested ? SdkNested(kit, session) : null, serverValues)).Text));
            }
            var serverValues = new Dictionary<string, object?> { [Text] = "server value" };
            await BoundaryCase($"{CB} without a nested delegate", StagedSession, (_, token) => Raw(CB, Commit(token)), nested: false);
            await BoundaryCase($"{CB} without a nested delegate and without BlockList (which check comes first)", StagedSession,
                (_, token) => Raw(CB, Commit(token, ("BlockList", Missing.Value))), nested: false);
            await BoundaryCase($"{CB} without a nested delegate and with an unknown token (which check comes first)", StagedSession,
                (_, _) => Raw(CB, Commit("f4-not-a-token")), nested: false);
            await BoundaryCase($"{CB} without a nested delegate and without MimeType (which check comes first)", StagedSession,
                (_, token) => Raw(CB, Commit(token, ("MimeType", Missing.Value))), nested: false);
            await BoundaryCase($"{CB} without a nested delegate and without FileName (which check comes first)", StagedSession,
                (_, token) => Raw(CB, Commit(token, ("FileName", Missing.Value))), nested: false);
            await BoundaryCase($"{CB} with a nested delegate", StagedSession, (_, token) => Raw(CB, Commit(token)), nested: true);
            await BoundaryCase($"{DF} without a nested delegate", WithDoc, (_, _) => Raw(DF, ("FileId", CoreScenarioKit.UnknownId)), nested: false);
            {
                var id = New("row");
                await CaseAsync(kit, text, used, "boundary", $"{DF} of the file of a row without a nested delegate, in a transaction rolled back", [new(Files, id)],
                    () => FilesRowAsync(kit, id, doc: true),
                    async files =>
                    {
                        var file = await FileOfAsync(kit, id, Doc);
                        return await InTransactionAsync(kit, false, [id], files, async (core, session) =>
                            (await BoundaryAsync(kit, core, session, Raw(DF, ("FileId", file)), null)).Text);
                    });
            }
            await BoundaryCase($"{DF} without a nested delegate and without FileId (which check comes first)", WithDoc, (_, _) => Raw(DF), nested: false);
            await BoundaryCase($"{IU} with server values", Row,
                (id, _) => Raw(IU, ("Target", Target(id)), ("FileAttributeName", Doc), ("FileName", "upload.txt")), nested: true, serverValues);
            await BoundaryCase($"{IU} with server values and without Target (which check comes first)", Row,
                (_, _) => Raw(IU, ("FileAttributeName", Doc), ("FileName", "upload.txt")), nested: true, serverValues);
            await BoundaryCase($"{CB} with server values and without a nested delegate (which check comes first)", StagedSession,
                (_, token) => Raw(CB, Commit(token)), nested: false, serverValues);
            await BoundaryCase($"{DB} with server values", DownloadSession, (_, token) => Raw(DB, Download(token)), nested: true, serverValues);
            await BoundaryCase("NoSuchMessage with server values", Row, (_, _) => Raw("NoSuchMessage"), nested: true, serverValues);
            await BoundaryCase("NoSuchMessage", Row, (_, _) => Raw("NoSuchMessage"), nested: true);
            await BoundaryCase($"{IU} of a file", Row,
                (id, _) => Raw(IU, ("Target", Target(id)), ("FileAttributeName", Doc), ("FileName", "upload.txt")), nested: false);
        }
        finally
        {
            await EndAsync(kit, used);
        }

        CoreDump.AssertGolden("messages.txt", kit.Normalize(text.ToString()), Golden);
    }

    // ---- File_doors_are_todays ----------------------------------------------------------------------------------------------

    /// <summary>One call of a door: the message and its parameters as SDK values; the answer's token (if any) and text.</summary>
    private delegate Task<(string? Token, string Text)> DoorCall(string message, params (string Name, object? Value)[] parameters);

    /// <summary>The SDK request of a file message: its typed class, with <paramref name="parameters"/>.</summary>
    private static OrganizationRequest Typed(string message, (string Name, object? Value)[] parameters)
    {
        OrganizationRequest request = message switch
        {
            "InitializeFileBlocksUpload" => new InitializeFileBlocksUploadRequest(),
            "UploadBlock" => new UploadBlockRequest(),
            "CommitFileBlocksUpload" => new CommitFileBlocksUploadRequest(),
            "DeleteFile" => new DeleteFileRequest(),
            "InitializeFileBlocksDownload" => new InitializeFileBlocksDownloadRequest(),
            "DownloadBlock" => new DownloadBlockRequest(),
            _ => throw new ArgumentException(message, nameof(message)),
        };
        foreach (var (name, value) in parameters) request.Parameters[name] = value;
        return request;
    }

    /// <summary>The JSON body of a Web API action: a reference as its <c>@odata.type</c> and key, bytes as base64, a list as an array.</summary>
    private static JsonObject ActionBody((string Name, object? Value)[] parameters)
    {
        var json = new JsonObject();
        foreach (var (name, value) in parameters)
            json[name] = value switch
            {
                EntityReference r => Target(r.LogicalName, r.Id),
                byte[] bytes => Convert.ToBase64String(bytes),
                string[] list => new JsonArray([.. list.Select(i => (JsonNode)i!)]),
                Guid id => id.ToString(),
                long l => l,
                string text => text,
                _ => throw new ArgumentException(name, nameof(parameters)),
            };
        return json;
    }

    /// <summary>A model value of an SDK one: a reference as a <see cref="ModelReference"/>, any other value as it is.</summary>
    private static object? ModelValue(object? value) =>
        value is EntityReference r ? new ModelReference { LogicalName = r.LogicalName, Id = r.Id } : value;

    /// <summary>The token a Web API answer holds, or null.</summary>
    private static string? JsonTokenOf(string? json) =>
        json is not null && JsonNode.Parse(json) is JsonObject o && o["FileContinuationToken"] is JsonValue v ? v.GetValue<string>() : null;

    /// <summary>
    /// Runs <paramref name="body"/> through <paramref name="door"/>: the organization service, SOAP, the Web API's actions, the core boundary
    /// in a transaction committed or rolled back, or the model entry of the core in a transaction committed.
    /// </summary>
    private async Task<string> ThroughAsync(CoreScenarioKit kit, string door, Guid id, List<Guid> files, Func<DoorCall, Task<string>> body)
    {
        switch (door)
        {
            case "service":
                return await body(async (message, parameters) =>
                {
                    var (response, text) = await ServiceAsync(kit, Typed(message, parameters));
                    return (TokenOf(response), message + ": " + text);
                });
            case "soap":
                return await body(async (message, parameters) =>
                {
                    var (response, text) = await SoapAsync(Typed(message, parameters));
                    return (TokenOf(response), message + ": " + text);
                });
            case "webapi":
                return await body(async (message, parameters) =>
                {
                    var (_, json, text, _) = await ActionAsync(message, ActionBody(parameters));
                    return (JsonTokenOf(json), message + ": " + text);
                });
            case "boundary committed" or "boundary rolled back":
                return await InTransactionAsync(kit, door == "boundary committed", [id], files, (core, session) => body(async (message, parameters) =>
                {
                    var (response, text) = await BoundaryAsync(kit, core, session, Typed(message, parameters), SdkNested(kit, session));
                    return (TokenOf(response), message + ": " + text);
                }));
            case "model":
                return await InTransactionAsync(kit, true, [id], files, (core, session) => body(async (message, parameters) =>
                {
                    var request = ModelRequest(message, [.. parameters.Select(p => (p.Name, ModelValue(p.Value)))]);
                    var (response, text) = await ModelAsync(kit, core, session, request, ModelNested(kit, session));
                    return (TokenOf(response), message + ": " + text);
                }));
            default:
                throw new ArgumentException(door, nameof(door));
        }
    }

    /// <summary>The full upload of <paramref name="bytes"/> into <paramref name="column"/>: Initialize, two UploadBlocks, Commit.</summary>
    private static async Task<string> UploadThroughAsync(DoorCall call, Guid id, string column, string fileName, string mimeType, byte[] bytes, int first)
    {
        var (token, text) = await call("InitializeFileBlocksUpload", ("Target", new EntityReference(Files, id)), ("FileAttributeName", column),
            ("FileName", fileName));
        var (a, b) = Halves(bytes, first);
        text += (await call("UploadBlock", ("FileContinuationToken", token), ("BlockId", Block(0)), ("BlockData", a))).Text;
        text += (await call("UploadBlock", ("FileContinuationToken", token), ("BlockId", Block(1)), ("BlockData", b))).Text;
        text += (await call("CommitFileBlocksUpload", ("FileContinuationToken", token), ("BlockList", new[] { Block(0), Block(1) }),
            ("FileName", fileName), ("MimeType", mimeType))).Text;
        return text;
    }

    /// <summary>The download of <paramref name="column"/>: Initialize, then one DownloadBlock of <paramref name="length"/> bytes.</summary>
    private static async Task<string> DownloadThroughAsync(DoorCall call, Guid id, string column, long length)
    {
        var (token, text) = await call("InitializeFileBlocksDownload", ("Target", new EntityReference(Files, id)), ("FileAttributeName", column));
        text += (await call("DownloadBlock", ("FileContinuationToken", token), ("Offset", 0L), ("BlockLength", length))).Text;
        return text;
    }

    /// <summary>A Web API upload through the file endpoint: a chunked PATCH (its start, then two chunks with their Content-Range).</summary>
    private async Task<string> PatchChunkedAsync(CoreScenarioKit kit, Guid id, string column, string fileName, byte[] bytes, int first)
    {
        var path = $"{Api}{Set(kit, Files)}({id:D})/{column}";
        var start = await HttpAsync(HttpMethod.Patch, $"{path}?x-ms-file-name={Uri.EscapeDataString(fileName)}",
            configure: r => r.Headers.Add("x-ms-transfer-mode", "chunked"));
        var text = "PATCH (start): " + start.Text;
        var location = start.Location;
        if (location is null) return text;
        foreach (var (from, to) in new[] { (0, first - 1), (first, bytes.Length - 1) })
        {
            var chunk = await HttpAsync(HttpMethod.Patch, location, Octets(bytes, from, to - from + 1), r =>
            {
                r.Headers.Add("x-ms-file-name", fileName);
                r.Content!.Headers.ContentRange = new ContentRangeHeaderValue(from, to, bytes.Length);
            });
            text += string.Create(CultureInfo.InvariantCulture, $"PATCH (bytes {from}-{to}): ") + chunk.Text;
        }
        return text;
    }

    /// <summary>
    /// Review Focus 2 and 5 → <c>doors.txt</c>: the upload, download and delete of a file and of an image through each door (the
    /// organization service, SOAP, the Web API's actions and its file endpoints, the core boundary in a transaction committed and rolled
    /// back, the model entry of the core); the Admin files phase and its verification on <c>new_f4files</c>; <c>FindImageRecordAsync</c>
    /// and <c>/Image/download.aspx</c>; the sweep of orphans with and without a <c>fileattachment</c> table.
    /// </summary>
    [Fact]
    public async Task File_doors_are_todays()
    {
        await using var kit = await StartAsync();
        await EnsureOtherUserAsync(kit);
        var text = new StringBuilder("--- doors ---\n");
        var used = new List<Guid>();
        var next = 200;
        Guid New(string role)
        {
            var id = Range(next, 298);
            kit.Name(id, string.Create(CultureInfo.InvariantCulture, $"{role} {next}"));
            next++;
            return id;
        }
        try
        {
            // ---- the messages through each door ----
            foreach (var door in new[] { "service", "soap", "webapi", "boundary committed", "boundary rolled back", "model" })
            {
                async Task DoorCase(string name, Func<Guid, Task> arrange, Func<DoorCall, Guid, Task<string>> body)
                {
                    var id = New("row");
                    await CaseAsync(kit, text, used, door, name, [new(Files, id)], () => arrange(id),
                        files => ThroughAsync(kit, door, id, files, call => body(call, id)));
                }
                await DoorCase("upload of a file", id => FilesRowAsync(kit, id),
                    (call, id) => UploadThroughAsync(call, id, Doc, "door.txt", "text/plain", Small, 300));
                await DoorCase("upload of an image", id => FilesRowAsync(kit, id),
                    (call, id) => UploadThroughAsync(call, id, Pic, "door.png", "image/png", Image, 400));
                await DoorCase("download of a file", id => FilesRowAsync(kit, id, doc: true), (call, id) => DownloadThroughAsync(call, id, Doc, Small.Length));
                await DoorCase("download of a full image", id => FilesRowAsync(kit, id, pic: true), (call, id) => DownloadThroughAsync(call, id, Pic, Image.Length));
                {
                    var id = New("row");
                    await CaseAsync(kit, text, used, door, "DeleteFile of a file", [new(Files, id)], () => FilesRowAsync(kit, id, doc: true),
                        async files =>
                        {
                            var file = await FileOfAsync(kit, id, Doc);
                            return await ThroughAsync(kit, door, id, files, async call => (await call("DeleteFile", ("FileId", file))).Text);
                        });
                }
                {
                    var id = New("row");
                    await CaseAsync(kit, text, used, door, "DeleteFile of a full image", [new(Files, id)], () => FilesRowAsync(kit, id, pic: true),
                        async files =>
                        {
                            var file = await FileOfAsync(kit, id, Pic + "id");
                            return await ThroughAsync(kit, door, id, files, async call => (await call("DeleteFile", ("FileId", file))).Text);
                        });
                }
            }

            // ---- the Web API's file endpoints and /Image/download.aspx ----
            {
                const string door = "webapi files";
                async Task HttpCase(string name, Func<Guid, Task> arrange, Func<Guid, Task<string>> act)
                {
                    var id = New("row");
                    await CaseAsync(kit, text, used, door, name, [new(Files, id)], () => arrange(id), _ => act(id));
                }
                string Path(Guid id, string column) => $"{Api}{Set(kit, Files)}({id:D})/{column}";
                await HttpCase("upload of a file (PATCH in chunks)", id => FilesRowAsync(kit, id), id => PatchChunkedAsync(kit, id, Doc, "door.txt", Small, 300));
                await HttpCase("upload of an image (PATCH in chunks)", id => FilesRowAsync(kit, id), id => PatchChunkedAsync(kit, id, Pic, "door.png", Image, 400));
                await HttpCase("download of a file (GET $value)", id => FilesRowAsync(kit, id, doc: true),
                    async id => (await HttpAsync(HttpMethod.Get, Path(id, Doc) + "/$value")).Text);
                await HttpCase("download of a full image (GET $value?size=full)", id => FilesRowAsync(kit, id, pic: true),
                    async id => (await HttpAsync(HttpMethod.Get, Path(id, Pic) + "/$value?size=full")).Text);
                await HttpCase("delete of a file (DELETE of the column)", id => FilesRowAsync(kit, id, doc: true),
                    async id => (await HttpAsync(HttpMethod.Delete, Path(id, Doc))).Text);
                await HttpCase("delete of an image (DELETE of the column)", id => FilesRowAsync(kit, id, pic: true),
                    async id => (await HttpAsync(HttpMethod.Delete, Path(id, Pic))).Text);
                string Aspx(Guid imageId, string attribute = Pic, string table = Files) =>
                    $"/Image/download.aspx?Entity={table}&Attribute={attribute}&Id={imageId:D}&Timestamp=1";
                await HttpCase("/Image/download.aspx of the current image (thumbnail and full)", id => FilesRowAsync(kit, id, pic: true), async id =>
                {
                    var image = await FileOfAsync(kit, id, Pic + "id");
                    return "thumbnail: " + (await HttpAsync(HttpMethod.Get, Aspx(image))).Text + "full: " + (await HttpAsync(HttpMethod.Get, Aspx(image) + "&Full=true")).Text;
                });
                {
                    var id = New("row");
                    Guid replaced = default;
                    await CaseAsync(kit, text, used, door, "/Image/download.aspx of a replaced image (thumbnail and full)", [new(Files, id)],
                        async () =>
                        {
                            await FilesRowAsync(kit, id, pic: true);
                            replaced = await FileOfAsync(kit, id, Pic + "id");
                            await kit.Admin.UpdateAsync(new Entity(Files, id) { [Pic] = Image });
                        },
                        async _ => "thumbnail: " + (await HttpAsync(HttpMethod.Get, Aspx(replaced))).Text
                                   + "full: " + (await HttpAsync(HttpMethod.Get, Aspx(replaced) + "&Full=true")).Text);
                }
                await HttpCase("/Image/download.aspx of an unknown image id", id => FilesRowAsync(kit, id, pic: true),
                    async _ => (await HttpAsync(HttpMethod.Get, Aspx(CoreScenarioKit.UnknownId))).Text);
                await HttpCase("/Image/download.aspx of a column that is no image column", id => FilesRowAsync(kit, id, doc: true),
                    async id => (await HttpAsync(HttpMethod.Get, Aspx(await FileOfAsync(kit, id, Doc), Doc))).Text);
                await HttpCase("/Image/download.aspx of an unknown table", id => FilesRowAsync(kit, id, pic: true),
                    async id => (await HttpAsync(HttpMethod.Get, Aspx(await FileOfAsync(kit, id, Pic + "id"), Pic, "new_f4nosuchtable"))).Text);
            }

            // ---- FindImageRecordAsync (the host's FileColumnService, outside a transaction) ----
            {
                var service = kit.Services.GetRequiredService<FileColumnService>();
                async Task<string> FindAsync(string table, string column, Guid imageId)
                {
                    await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
                    try
                    {
                        var found = await service.FindImageRecordAsync(table, column, imageId, new DataSession(conn, null), default);
                        return "FindImageRecordAsync: " + (found is { } record ? "Guid:" + record.ToString("D") : "null") + "\n";
                    }
                    catch (Exception ex)
                    {
                        return "FindImageRecordAsync: " + FaultText(ex);
                    }
                }
                async Task FindCase(string name, Func<Guid, Task> arrange, Func<Guid, Task<string>> act)
                {
                    var id = New("row");
                    await CaseAsync(kit, text, used, "member", name, [new(Files, id)], () => arrange(id), _ => act(id));
                }
                await FindCase("FindImageRecordAsync of the current image id", id => FilesRowAsync(kit, id, pic: true),
                    async id => await FindAsync(Files, Pic, await FileOfAsync(kit, id, Pic + "id")));
                {
                    var id = New("row");
                    Guid replaced = default;
                    await CaseAsync(kit, text, used, "member", "FindImageRecordAsync of a replaced image id", [new(Files, id)],
                        async () =>
                        {
                            await FilesRowAsync(kit, id, pic: true);
                            replaced = await FileOfAsync(kit, id, Pic + "id");
                            await kit.Admin.UpdateAsync(new Entity(Files, id) { [Pic] = Image });
                        },
                        _ => FindAsync(Files, Pic, replaced));
                }
                await FindCase("FindImageRecordAsync of an unknown image id", id => FilesRowAsync(kit, id, pic: true),
                    _ => FindAsync(Files, Pic, CoreScenarioKit.UnknownId));
                await FindCase("FindImageRecordAsync of a column that is no image column (a file column)", id => FilesRowAsync(kit, id, doc: true),
                    async id => await FindAsync(Files, Doc, await FileOfAsync(kit, id, Doc)));
                await FindCase("FindImageRecordAsync of a column that is no image column (a text column)", id => FilesRowAsync(kit, id, pic: true),
                    async id => await FindAsync(Files, Text, await FileOfAsync(kit, id, Pic + "id")));
                await FindCase("FindImageRecordAsync of an unknown column", id => FilesRowAsync(kit, id, pic: true),
                    async id => await FindAsync(Files, "new_nosuchcolumn", await FileOfAsync(kit, id, Pic + "id")));
                await FindCase("FindImageRecordAsync of an unknown table", id => FilesRowAsync(kit, id, pic: true),
                    async id => await FindAsync("new_f4nosuchtable", Pic, await FileOfAsync(kit, id, Pic + "id")));
            }

            // ---- the Admin migration phases (direct calls of the members) ----
            {
                var root = Directory.CreateTempSubdirectory("xrmd-f4-").FullName;
                try
                {
                    var run = Fixed(299);
                    kit.Name(run, "migration run");
                    async Task<string> PhasesAsync(string package, params IMigrationPhase[] phases)
                    {
                        await ForgetRunAsync(kit, run);
                        var factory = kit.Services.GetRequiredService<IDbConnectionFactory>();
                        var store = new MigrationRunStore(factory);
                        await store.CreateRunAsync(new MigrationRunRow(run, null, package, MigrationRunStates.Finalized, 0, "{}", null, null, kit.Caller.UserId,
                            DateTime.UtcNow, DateTime.UtcNow, null, null), default);
                        var ledger = new MigrationLedger(factory, run);
                        try
                        {
                            using var scope = kit.Services.CreateScope();
                            using var reader = PackageReader.Open(package, Passphrase);
                            var options = new Dictionary<string, string>();
                            await MigrationMaps.AttachAsync(reader, options, scope.ServiceProvider, default);
                            var outcome = new StringBuilder();
                            foreach (var phase in phases)
                                using (MigrationScope.Enter())
                                {
                                    try
                                    {
                                        await phase.RunAsync(new MigrationPhaseContext(run, reader, kit.Caller, store, options, new Progress<string>(), ledger,
                                            scope.ServiceProvider), default);
                                        outcome.Append(phase.Name).Append(": ran\n");
                                    }
                                    catch (Exception ex)
                                    {
                                        outcome.Append(phase.Name).Append(": ").Append(FaultText(ex));
                                    }
                                }
                            var issues = await ledger.IssuesAsync(1000, default);
                            outcome.Append(CultureInfo.InvariantCulture, $"issues: {issues.Count}\n");
                            foreach (var issue in issues)
                                outcome.Append(CultureInfo.InvariantCulture,
                                    $"  {issue.Phase} {issue.Severity} {issue.Code} {issue.Table} {issue.RecordId:D} {issue.Column}: {CoreDump.Quote(issue.Message)}\n");
                            return outcome.ToString();
                        }
                        finally
                        {
                            await ForgetRunAsync(kit, run);
                        }
                    }
                    // The files phase keeps the row's modifiedon and modifiedby (ImportRecordWriter.KeepModifiedAsync): each admin
                    // case sets them in SQL after its arrangement to a known time and to the other user, and writes whether the
                    // phases kept them.
                    var modifiedOn = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
                    Func<Task> Modified(Guid id, Func<Task> arrange) => async () =>
                    {
                        await arrange();
                        await TestSql.ExecAsync(kit.ConnectionString, $"UPDATE data.{Files} SET modifiedon = @on, modifiedby = @by WHERE {Files}id = @id",
                            ("@on", modifiedOn), ("@by", OtherUser), ("@id", id));
                    };
                    async Task<string> KeptAsync(Guid id, Task<string> phases)
                    {
                        var outcome = await phases;
                        var row = (await TestSql.RowsAsync(kit.ConnectionString, $"SELECT modifiedon, modifiedby FROM data.{Files} WHERE {Files}id = @id",
                            ("@id", id))).Single();
                        var on = row[0] is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : (DateTime?)null;
                        var by = row[1] is Guid g ? g : (Guid?)null;
                        return outcome
                            + "modifiedon: " + (on == modifiedOn ? "kept (the arranged value)" : on is null ? "null" : "changed") + "\n"
                            + "modifiedby: " + (by == OtherUser ? "kept (the other user)" : by == kit.Caller.UserId ? "changed (the caller)"
                                : by is null ? "null" : "changed") + "\n";
                    }
                    string Package(Guid id, byte[] document) => Build(root, p => p
                        .Table(Files, Files + "id", [Record(id, ("new_name", new StringValue("f4 row")),
                            (Doc, new FileValue($"files/{Files}/{Doc}/{id:D}", "migrated.txt", "text/plain", document.Length)),
                            (Pic, new ImageValue($"files/{Files}/{Pic}/{id:D}")))])
                        .File($"files/{Files}/{Doc}/{id:D}", document)
                        .File($"files/{Files}/{Pic}/{id:D}", Image));
                    {
                        var id = New("row");
                        await CaseAsync(kit, text, used, "admin", "files phase: the file and the image of a row", [new(Files, id)], Modified(id, () => FilesRowAsync(kit, id)),
                            _ => KeptAsync(id, PhasesAsync(Package(id, Small), new FilesPhase())));
                    }
                    {
                        var id = New("row");
                        await CaseAsync(kit, text, used, "admin", "files phase: a file over new_doc's MaxSizeInKB", [new(Files, id)], Modified(id, () => FilesRowAsync(kit, id)),
                            _ => KeptAsync(id, PhasesAsync(Package(id, Big), new FilesPhase())));
                    }
                    {
                        var id = New("row");
                        await CaseAsync(kit, text, used, "admin", "files phase over a row that already has a file and an image", [new(Files, id)],
                            Modified(id, () => FilesRowAsync(kit, id, doc: true, pic: true)),
                            _ => KeptAsync(id, PhasesAsync(Package(id, Small), new FilesPhase())));
                    }
                    {
                        var id = New("row");
                        await CaseAsync(kit, text, used, "admin", "files phase, then its verification", [new(Files, id)], Modified(id, () => FilesRowAsync(kit, id)),
                            _ => KeptAsync(id, PhasesAsync(Package(id, Small), new FilesPhase(), new VerificationPhase())));
                    }
                    {
                        var id = New("row");
                        await CaseAsync(kit, text, used, "admin", "verification of a row whose file and image are the package's", [new(Files, id)],
                            Modified(id, () => FilesRowAsync(kit, id, doc: true, pic: true)),
                            _ => KeptAsync(id, PhasesAsync(Package(id, Small), new VerificationPhase())));
                    }
                    {
                        var id = New("row");
                        await CaseAsync(kit, text, used, "admin", "verification of a row whose file differs from the package", [new(Files, id)],
                            Modified(id, async () =>
                            {
                                await FilesRowAsync(kit, id, pic: true);
                                await UploadAsync(kit, new EntityReference(Files, id), Doc, "other.txt", "text/plain", Bytes(500, 7));
                            }),
                            _ => KeptAsync(id, PhasesAsync(Package(id, Small), new VerificationPhase())));
                    }
                    {
                        var id = New("row");
                        await CaseAsync(kit, text, used, "admin", "verification of a row without its file and image", [new(Files, id)], Modified(id, () => FilesRowAsync(kit, id)),
                            _ => KeptAsync(id, PhasesAsync(Package(id, Small), new VerificationPhase())));
                    }
                }
                finally
                {
                    try { Directory.Delete(root, recursive: true); } catch (IOException) { }
                }
            }

            // ---- the sweep of orphans ----
            // The store is seen through CaseFileStore (only the case's keys), but the sweep 25 hours later still deletes every
            // expired meta.filesession of the shared database and every meta.fileorphan row it does not see, as the sweep of
            // FileUploadTests does: the xrmd collection runs its tests one at a time, and no test keeps a session across tests.
            foreach (var withTable in new[] { true, false })
            {
                var id = New("row");
                var orphan = New("orphan blob");
                var staged = New("orphan staging");
                await CaseAsync(kit, text, used, "member", $"SweepAsync {(withTable ? "with" : "without")} a fileattachment table",
                    [new(Files, id), new(Files, orphan), new(Files, staged)],
                    async () =>
                    {
                        await FilesRowAsync(kit, id, doc: true);
                        await Blobs(kit).WriteAsync(Key(kit, orphan), new MemoryStream(Bytes(16, 9)), default);
                        await Blobs(kit).WriteAsync($"{Staging(kit)}{staged:D}/0", new MemoryStream(Bytes(16, 8)), default);
                    },
                    async files =>
                    {
                        var file = await FileOfAsync(kit, id, Doc);
                        if (!files.Contains(file)) files.Add(file);
                        files.Add(orphan);
                        string[] keys = [Key(kit, file), Key(kit, orphan), $"{Staging(kit)}{staged:D}/"];
                        var store = new CaseFileStore(Blobs(kit), key => keys.Any(k => key.StartsWith(k, StringComparison.Ordinal)));
                        var metadata = withTable ? kit.Store : NoAttachmentTable.Over(kit.Store);
                        var sweeper = new FileColumnService(store, metadata, kit.Services.GetRequiredService<IDbConnectionFactory>());
                        var now = new DateTime(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);
                        var outcome = new StringBuilder();
                        foreach (var (label, at) in new[] { ("now", now), ("25 hours later", now.AddHours(25)) })
                        {
                            await sweeper.SweepAsync(at, default);
                            outcome.Append("after the sweep ").Append(label).Append(":\n");
                            foreach (var key in keys)
                            {
                                var seen = await kit.ScalarAsync($"SELECT first_seen FROM meta.fileorphan WHERE blob_key = '{key}'");
                                var held = 0;
                                await foreach (var _ in Blobs(kit).ListAsync(key, default)) held++;
                                outcome.Append("  ").Append(key.Replace(Database(kit), "{database}", StringComparison.Ordinal)).Append(": ")
                                    .Append(seen is DateTime first ? first == now ? "orphan since the first sweep" : "orphan since another time" : "no orphan record")
                                    .Append(CultureInfo.InvariantCulture, $", {held} blob(s)\n");
                            }
                        }
                        return outcome.ToString();
                    });
            }
        }
        finally
        {
            await EndAsync(kit, used);
        }

        CoreDump.AssertGolden("doors.txt", kit.Normalize(text.ToString()), Golden);
    }

    /// <summary>Deletes the migration run <paramref name="run"/> and every row of it.</summary>
    private static async Task ForgetRunAsync(CoreScenarioKit kit, Guid run)
    {
        foreach (var table in new[] { "migration_issue", "migration_idmap", "migration_deferred", "migration_table", "migration_phase", "migration_deactivated",
                     "migration_chunk", "migration_run" })
            await TestSql.ExecAsync(kit.ConnectionString, $"DELETE FROM meta.{table} WHERE runid = @id", ("@id", run));
    }

    /// <summary>An <see cref="IFileStore"/> over another one that lists only the keys of a case (the sweep then sees only them).</summary>
    private sealed class CaseFileStore(IFileStore inner, Func<string, bool> listed) : IFileStore
    {
        public Task WriteAsync(string key, Stream content, CancellationToken ct) => inner.WriteAsync(key, content, ct);

        public Task<Stream> OpenReadAsync(string key, long offset, long? length, CancellationToken ct) => inner.OpenReadAsync(key, offset, length, ct);

        public Task<long?> GetLengthAsync(string key, CancellationToken ct) => inner.GetLengthAsync(key, ct);

        public Task DeleteAsync(string key, CancellationToken ct) => inner.DeleteAsync(key, ct);

        public Task DeletePrefixAsync(string prefix, CancellationToken ct) => inner.DeletePrefixAsync(prefix, ct);

        public async IAsyncEnumerable<string> ListAsync(string prefix, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var key in inner.ListAsync(prefix, ct))
                if (listed(key)) yield return key;
        }

        public Task ConcatAsync(IReadOnlyList<string> sourceKeys, string targetKey, CancellationToken ct) => inner.ConcatAsync(sourceKeys, targetKey, ct);
    }

    /// <summary>
    /// The host's metadata store without the <c>fileattachment</c> table for the by-name lookups only (<c>GetTable</c>, and so
    /// <c>GetEntity</c>, which is what the sweep reads); <c>GetAllTables</c> and the lookups by object type code still return it.
    /// Every other member is forwarded.
    /// </summary>
    public class NoAttachmentTable : DispatchProxy
    {
        private IMetadataStore _inner = null!;

        public static IMetadataStore Over(IMetadataStore inner)
        {
            var proxy = Create<IMetadataStore, NoAttachmentTable>();
            ((NoAttachmentTable)(object)proxy)._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IMetadataStore.GetTable) && args is { Length: > 0 } && args[^1] is FileColumns.AttachmentEntity) return null;
            try
            {
                return targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex.InnerException);
                throw;
            }
        }
    }

    // ---- File_steps_are_todays ----------------------------------------------------------------------------------------------

    private static readonly Regex PluginToken = new("@obj[0-9a-f]{8}-[0-9]+");
    private static readonly Regex DumpedToken = new("(FileContinuationToken: String:)\"[^\"]*\"");
    private static readonly Regex DumpedBytes = new("Byte\\[\\]:([0-9A-F]{2}(-[0-9A-F]{2}){32,})");
    private static readonly Regex DumpedSession = new("(x-ms-session-token: String:)\"0:[0-9]+\"");

    /// <summary>The plug-in's identity tokens numbered <c>@1</c>, <c>@2</c>... in first-seen order (the same instance, the same number).</summary>
    private static string IdentityTokens(string text)
    {
        var tokens = new Dictionary<string, string>();
        return PluginToken.Replace(text, m =>
        {
            if (!tokens.TryGetValue(m.Value, out var n)) tokens[m.Value] = n = "@" + (tokens.Count + 1).ToString(CultureInfo.InvariantCulture);
            return n;
        });
    }

    /// <summary>The dumps <c>ContextDumpPlugin</c> wrote (name and data without the <c>Seq:</c> line), in the order they were written.</summary>
    private static async Task<List<(string Name, string Data)>> DumpsAsync(CoreScenarioKit kit)
    {
        var dumps = new List<(int Seq, string Name, string Data)>();
        foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT pb_name, pb_data FROM data.{TestEntities.PipeLog2}"))
        {
            var data = ((string?)row[1] ?? "").Replace("\r\n", "\n", StringComparison.Ordinal);
            var eol = data.IndexOf('\n', StringComparison.Ordinal);
            dumps.Add((int.Parse(data[..eol].Replace("Seq: ", "", StringComparison.Ordinal), CultureInfo.InvariantCulture), (string)row[0]!, data[(eol + 1)..]));
        }
        return [.. dumps.OrderBy(d => d.Seq).Select(d => (d.Name, d.Data))];
    }

    /// <summary>
    /// The members of a context dump at <paramref name="indent"/> named in <paramref name="names"/>, each with its nested lines (the
    /// lines deeper than it, up to the next member).
    /// </summary>
    private static string Members(IReadOnlyList<string> lines, int indent, params string[] names)
    {
        var text = new StringBuilder();
        var head = new string(' ', indent * 2);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (!line.StartsWith(head, StringComparison.Ordinal) || line.Length <= head.Length || line[head.Length] == ' ') continue;
            var name = line[head.Length..].Split(':')[0];
            if (!names.Contains(name)) continue;
            text.Append(line).Append('\n');
            for (var j = i + 1; j < lines.Count && lines[j].StartsWith(head + " ", StringComparison.Ordinal); j++)
                if (name != "ParentContext") text.Append(lines[j]).Append('\n');
            if (name == "ParentContext")
            {
                var end = i + 1;
                while (end < lines.Count && lines[end].StartsWith(head + " ", StringComparison.Ordinal)) end++;
                text.Append(Members(lines.Skip(i + 1).Take(end - i - 1).ToList(), indent + 1, "Depth", "MessageName", "Stage", "PrimaryEntityName", "InputParameters"));
            }
        }
        return text.ToString();
    }

    /// <summary>A dump's message, depth, stage, primary entity, parameters and its parent's message and parameters.</summary>
    private static string DumpText(string data)
    {
        var text = Members(data.Split('\n'), 1, "Depth", "MessageName", "Stage", "PrimaryEntityName", "PrimaryEntityId", "InputParameters", "OutputParameters",
            "ParentContext");
        text = DumpedToken.Replace(text, "$1{token}");
        text = DumpedSession.Replace(text, "$1\"0:{version}\"");
        return DumpedBytes.Replace(text, m => "Byte[]:" + Hash([.. m.Groups[1].Value.Split('-').Select(h => Convert.ToByte(h, 16))]));
    }

    /// <summary>
    /// Review Focus 3 → <c>steps.txt</c>: <c>ContextDumpPlugin</c> at stages 20 and 40 of CommitFileBlocksUpload, of DeleteFile and of
    /// Update on <c>new_f4files</c> (and on <c>new_f4elastic</c>), through the service: the dumps in the order they ran; a commit and a
    /// DeleteFile on a <c>new_f4elastic</c> row stored with a partition; the inner Update refused by a stage-20 <c>ThrowPlugin</c>.
    /// </summary>
    [Fact]
    public async Task File_steps_are_todays()
    {
        await using var kit = await StartAsync();
        await kit.EnsurePipeAsync();
        var text = new StringBuilder("--- steps ---\n");
        var used = new List<Guid>();
        var next = 300;
        Guid New(string role)
        {
            var id = Range(next, 399);
            kit.Name(id, string.Create(CultureInfo.InvariantCulture, $"{role} {next}"));
            next++;
            return id;
        }
        const string Partition = "f4-partition";
        try
        {
            async Task StepCase(string name, Row row, Func<Task> arrange, string table, bool refuse, Func<Task<string>> act)
            {
                await CaseAsync(kit, text, used, "service", name, [row], arrange, async _ =>
                {
                    try
                    {
                        var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
                        var dump = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.ContextDumpPlugin");
                        foreach (var (message, filter) in new (string, string?)[] { ("CommitFileBlocksUpload", null), ("DeleteFile", null), ("Update", table) })
                            foreach (var stage in new[] { 20, 40 })
                                await PluginTestHelper.RegisterStepAsync(kit.Admin, dump, message, filter, stage, rank: 2, config: TestEntities.PipeLog2);
                        if (refuse)
                        {
                            var thrower = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.ThrowPlugin");
                            await PluginTestHelper.RegisterStepAsync(kit.Admin, thrower, "Update", table, 20, rank: 1, config: "invalid:f4 inner Update refused");
                        }
                        await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
                        var outcome = await act();
                        var dumps = await DumpsAsync(kit);
                        outcome += string.Create(CultureInfo.InvariantCulture, $"dumps: {dumps.Count}\n");
                        foreach (var (dumpName, data) in dumps) outcome += "--- dump " + dumpName + " ---\n" + DumpText(data);
                        return outcome;
                    }
                    finally
                    {
                        await PluginTestHelper.ClearAsync(fx);
                        await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
                    }
                });
            }

            {
                var id = New("row");
                await StepCase("CommitFileBlocksUpload of a file", new(Files, id), () => FilesRowAsync(kit, id), Files, false,
                    () => ThroughAsync(kit, "service", id, [], call => UploadThroughAsync(call, id, Doc, "steps.txt", "text/plain", Small, 300)));
            }
            {
                var id = New("row");
                await StepCase("CommitFileBlocksUpload of an image", new(Files, id), () => FilesRowAsync(kit, id), Files, false,
                    () => ThroughAsync(kit, "service", id, [], call => UploadThroughAsync(call, id, Pic, "steps.png", "image/png", Image, 400)));
            }
            {
                var id = New("row");
                await StepCase("DeleteFile of a file", new(Files, id), () => FilesRowAsync(kit, id, doc: true), Files, false,
                    async () => (await ServiceAsync(kit, new DeleteFileRequest { FileId = await FileOfAsync(kit, id, Doc) })).Text);
            }
            {
                var id = New("row");
                await StepCase("DeleteFile of a full image", new(Files, id), () => FilesRowAsync(kit, id, pic: true), Files, false,
                    async () => (await ServiceAsync(kit, new DeleteFileRequest { FileId = await FileOfAsync(kit, id, Pic + "id") })).Text);
            }
            {
                var id = New("elastic row");
                await StepCase("CommitFileBlocksUpload of a file of a new_f4elastic row stored with a partition", new(Elastic, id),
                    () => kit.Admin.CreateAsync(new Entity(Elastic, id) { ["new_name"] = "f4 elastic", [ElasticTables.PartitionId] = Partition }), Elastic, false,
                    async () =>
                    {
                        var token = await InitializeUploadAsync(kit, new EntityReference(Elastic, id), Doc, "elastic.txt");
                        var answer = (await ServiceAsync(kit, new UploadBlockRequest { FileContinuationToken = token, BlockId = Block(0), BlockData = Small })).Text;
                        return answer + (await ServiceAsync(kit, new CommitFileBlocksUploadRequest
                        {
                            FileContinuationToken = token, BlockList = [Block(0)], FileName = "elastic.txt", MimeType = "text/plain",
                        })).Text;
                    });
            }
            {
                var id = New("elastic row");
                await StepCase("DeleteFile of a file of a new_f4elastic row stored with a partition", new(Elastic, id),
                    async () =>
                    {
                        await kit.Admin.CreateAsync(new Entity(Elastic, id) { ["new_name"] = "f4 elastic", [ElasticTables.PartitionId] = Partition });
                        await UploadAsync(kit, new EntityReference(Elastic, id), Doc, "elastic.txt", "text/plain", Small);
                    }, Elastic, false,
                    async () =>
                    {
                        var file = (Guid)(await kit.ScalarAsync($"SELECT {Doc} FROM data.{Elastic} WHERE {Elastic}id = '{id:D}'"))!;
                        return (await ServiceAsync(kit, new DeleteFileRequest { FileId = file })).Text;
                    });
            }
            {
                var id = New("row");
                await StepCase("CommitFileBlocksUpload of a file whose inner Update a stage-20 step refuses", new(Files, id), () => FilesRowAsync(kit, id, doc: true),
                    Files, true,
                    () => ThroughAsync(kit, "service", id, [], call => UploadThroughAsync(call, id, Doc, "refused.txt", "text/plain", Small, 300)));
            }
            {
                var id = New("row");
                await StepCase("CommitFileBlocksUpload of an image whose inner Update a stage-20 step refuses", new(Files, id), () => FilesRowAsync(kit, id, pic: true),
                    Files, true,
                    () => ThroughAsync(kit, "service", id, [], call => UploadThroughAsync(call, id, Pic, "refused.png", "image/png", Image, 400)));
            }
            {
                var id = New("row");
                await StepCase("DeleteFile of a file whose inner Update a stage-20 step refuses", new(Files, id), () => FilesRowAsync(kit, id, doc: true), Files, true,
                    async () => (await ServiceAsync(kit, new DeleteFileRequest { FileId = await FileOfAsync(kit, id, Doc) })).Text);
            }
        }
        finally
        {
            await EndAsync(kit, used);
        }

        CoreDump.AssertGolden("steps.txt", kit.Normalize(IdentityTokens(text.ToString())), Golden);
    }

    // ---- Task 2: the message members on the model ---------------------------------------------------------------------------

    /// <summary>
    /// Task 2 (Review Focus 5): the members a direct caller runs take a <see cref="ModelReference"/> and hand their
    /// <see cref="RecordUpdate"/> a <see cref="ModelRecord"/>: the same table, id, one column and value (a <see cref="Guid"/> for a file,
    /// the image's <c>byte[]</c>, null for DeleteFile) the inner Update of <c>doors.txt</c> and <c>steps.txt</c> carries. Each case runs
    /// on the host's <see cref="FileColumnService"/> in a transaction rolled back, with an Update that only records what it gets (ids 600
    /// to 619, a range no golden test uses); the goldens of the three tests above pin the doors.
    /// </summary>
    [Fact]
    public async Task Members_run_on_the_model()
    {
        await using var kit = await StartAsync();
        var used = new List<Guid>();
        var next = 600;
        var service = kit.Services.GetRequiredService<FileColumnService>();
        async Task<Guid> RowAsync(bool doc = false)
        {
            var id = Range(next, 619);
            kit.Name(id, string.Create(CultureInfo.InvariantCulture, $"row {next}"));
            next++;
            used.Add(id);
            await ForgetAsync(kit, [id]);
            await FilesRowAsync(kit, id, doc: doc);
            return id;
        }
        ModelReference Reference(Guid id) => new() { LogicalName = Files, Id = id };
        static void OneUpdate(List<ModelRecord> updates, Guid id, string column, Action<object?> value)
        {
            updates.Should().ContainSingle();
            var record = updates[0];
            record.Should().BeOfType<ModelRecord>();
            record.LogicalName.Should().Be(Files);
            record.Id.Should().Be(id);
            record.Attributes.Keys.Should().Equal(column);
            value(record[column]);
        }
        try
        {
            {
                var id = await RowAsync();
                var (fileId, updates) = await RolledBackAsync(kit, async (s, update) =>
                {
                    var token = await service.InitializeUploadAsync(kit.Caller, Reference(id), Doc, "member.txt", s, default);
                    await service.UploadBlockAsync(kit.Caller, token, Block(0), new MemoryStream(Small, writable: false), s, default);
                    var (file, size) = await service.CommitAsync(kit.Caller, token, [Block(0)], "member.txt", "text/plain", s, update, default);
                    size.Should().Be(Small.Length);
                    return file;
                });
                OneUpdate(updates, id, Doc, value => value.Should().BeOfType<Guid>().Which.Should().Be(fileId));
            }
            {
                var id = await RowAsync();
                var (imageId, updates) = await RolledBackAsync(kit, async (s, update) =>
                {
                    var token = await service.InitializeUploadAsync(kit.Caller, Reference(id), Pic, "member.png", s, default);
                    await service.UploadBlockAsync(kit.Caller, token, Block(0), new MemoryStream(Image, writable: false), s, default);
                    var (image, size) = await service.CommitAsync(kit.Caller, token, [Block(0)], "member.png", "image/png", s, update, default);
                    size.Should().Be(Image.Length);
                    return image;
                });
                // The image id the commit answers is a new id, not the row's nor a file's (doors.txt: a numbered {idN}).
                imageId.Should().NotBeEmpty().And.NotBe(id);
                OneUpdate(updates, id, Pic, value => value.Should().BeOfType<byte[]>().Which.Should().Equal(Image));
            }
            {
                var id = await RowAsync(doc: true);
                var file = await FileOfAsync(kit, id, Doc);
                var (_, updates) = await RolledBackAsync(kit, async (s, update) =>
                {
                    await service.DeleteAsync(kit.Caller, file, s, update, default);
                    return 0;
                });
                OneUpdate(updates, id, Doc, value => value.Should().BeNull());
            }
            {
                // doors.txt, "service download of a file": FileName "first.txt", FileSizeInBytes 600 for the same bytes.
                var id = await RowAsync(doc: true);
                var (download, updates) = await RolledBackAsync(kit, (s, _) => service.InitializeDownloadAsync(kit.Caller, Reference(id), Doc, s, default));
                updates.Should().BeEmpty();
                download.Token.Should().NotBeNullOrEmpty();
                download.Size.Should().Be(600).And.Be(Small.Length);
                download.FileName.Should().Be("first.txt");
                download.IsChunkingSupported.Should().BeTrue();
            }
            {
                // doors.txt, "member FindImageRecordAsync of a column that is no image column (a file column)".
                var id = await RowAsync(doc: true);
                var file = await FileOfAsync(kit, id, Doc);
                await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
                var find = () => service.FindImageRecordAsync(Files, Doc, file, new DataSession(conn, null), default);
                var fault = (await find.Should().ThrowAsync<Xrmd.Core.Errors.XrmdFaultException>()).Which;
                fault.Message.Should().Be("Attribute 'new_doc' of entity 'new_f4files' is not an image column.");
                fault.HttpStatus.Should().Be(400);
                fault.ErrorCode.Should().Be(unchecked((int)0x80040203));
            }
        }
        finally
        {
            await EndAsync(kit, used);
        }
    }

    /// <summary>
    /// <paramref name="body"/> in a session of a transaction rolled back after, with a <see cref="RecordUpdate"/> that only records the
    /// records it gets.
    /// </summary>
    private static async Task<(T Result, List<ModelRecord> Updates)> RolledBackAsync<T>(CoreScenarioKit kit,
        Func<DataSession, RecordUpdate, Task<T>> body)
    {
        var updates = new List<ModelRecord>();
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var tx = await conn.BeginTransactionAsync();
        var session = new DataSession(conn, tx);
        try
        {
            return (await body(session, (record, _) =>
            {
                updates.Add(record);
                return Task.CompletedTask;
            }), updates);
        }
        finally
        {
            await tx.RollbackAsync();
            session.RolledBack();
        }
    }

    /// <summary>
    /// Task 2: <c>FileColumnService.cs</c> names no SDK type, view or conversion; no public member of <see cref="FileColumnService"/> and
    /// no parameter of <see cref="RecordUpdate"/> has a type of an SDK assembly; <c>RowTable</c> has its model <c>Of</c> only.
    /// </summary>
    [Fact]
    public void Files_are_sdk_free()
    {
        AuditWriteProbeTests.ShouldBeSdkFree("src/Xrmd.Files/FileColumnService.cs");

        static bool IsSdk(Type type) =>
            type.Assembly.GetName().Name is { } name && (name.StartsWith("Microsoft.Xrm", StringComparison.Ordinal) || name.StartsWith("Microsoft.Crm", StringComparison.Ordinal))
            || (type.HasElementType && IsSdk(type.GetElementType()!))
            || (type.IsGenericType && type.GetGenericArguments().Any(IsSdk));
        var types = new List<(string Member, Type Type)>();
        foreach (var member in typeof(FileColumnService).GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            switch (member)
            {
                case MethodInfo method:
                    types.Add((method.Name, method.ReturnType));
                    types.AddRange(method.GetParameters().Select(p => (method.Name, p.ParameterType)));
                    break;
                case ConstructorInfo constructor:
                    types.AddRange(constructor.GetParameters().Select(p => (".ctor", p.ParameterType)));
                    break;
                case PropertyInfo property:
                    types.Add((property.Name, property.PropertyType));
                    break;
                case FieldInfo field:
                    types.Add((field.Name, field.FieldType));
                    break;
                case EventInfo e:
                    types.Add((e.Name, e.EventHandlerType!));
                    break;
            }
        types.Should().NotBeEmpty();
        types.Where(t => IsSdk(t.Type)).Select(t => $"{t.Member}: {t.Type}").Should().BeEmpty();
        typeof(RecordUpdate).GetMethod("Invoke")!.GetParameters().Select(p => p.ParameterType).Where(IsSdk).Should().BeEmpty();
        typeof(RecordUpdate).GetMethod("Invoke")!.GetParameters()[0].ParameterType.Should().Be(typeof(ModelRecord));

        var rowTable = typeof(FileColumnService).Assembly.GetType("Xrmd.Files.RowTable", throwOnError: true)!;
        rowTable.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Where(m => m.Name == "Of").Should().ContainSingle();
    }

    // ---- Task 3: the file messages on the model; the bridge and the held window go ----------------------------------------------

    /// <summary>The six file messages and their typed responses.</summary>
    private static readonly (string Name, Type Type)[] TypedFileResponses =
    [
        ("InitializeFileBlocksUpload", typeof(InitializeFileBlocksUploadResponse)), ("UploadBlock", typeof(UploadBlockResponse)),
        ("CommitFileBlocksUpload", typeof(CommitFileBlocksUploadResponse)), ("DeleteFile", typeof(DeleteFileResponse)),
        ("InitializeFileBlocksDownload", typeof(InitializeFileBlocksDownloadResponse)), ("DownloadBlock", typeof(DownloadBlockResponse)),
    ];

    /// <summary>
    /// Task 3: a fresh row of the Task 3 range (ids 620 to 659, see the golden README), forgotten first, with a file in <c>new_doc</c>
    /// when asked; <paramref name="next"/> moves on.
    /// </summary>
    private async Task<Guid> Task3RowAsync(CoreScenarioKit kit, List<Guid> used, Func<int> next, bool doc = false, bool elastic = false)
    {
        var n = next();
        var id = Range(n, 659);
        kit.Name(id, string.Create(CultureInfo.InvariantCulture, $"{(elastic ? "elastic row" : "row")} {n}"));
        used.Add(id);
        await ForgetAsync(kit, [id]);
        if (elastic)
            await kit.Admin.CreateAsync(new Entity(Elastic, id) { ["new_name"] = "f4 elastic", [ElasticTables.PartitionId] = "f4-partition" });
        else
            await FilesRowAsync(kit, id, doc: doc);
        return id;
    }

    /// <summary><paramref name="body"/> with the host's <see cref="IPipelineCore"/> in a session of a transaction rolled back after.</summary>
    private static async Task<T> CoreRolledBackAsync<T>(CoreScenarioKit kit, Func<IPipelineCore, DataSession, Task<T>> body)
    {
        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<IPipelineCore>();
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var tx = await conn.BeginTransactionAsync();
        var session = new DataSession(conn, tx);
        try
        {
            return await body(core, session);
        }
        finally
        {
            await tx.RollbackAsync();
            session.RolledBack();
        }
    }

    /// <summary><paramref name="request"/> through <see cref="IPipelineCore.ExecuteCoreAsync"/>: its model response, or the fault.</summary>
    private static async Task<(Response? Response, Exception? Fault)> CoreCallAsync(IPipelineCore core, CoreCall call, Request request)
    {
        try
        {
            return (await core.ExecuteCoreAsync(request, call, default), null);
        }
        catch (Exception ex)
        {
            return (null, ex);
        }
    }

    /// <summary>
    /// Review Focus 2 and 4: the bridge is empty, each file message has its typed response named for it, and through the pipeline (the
    /// organization service) none of the six messages opens a held window (<see cref="CoreHandOff.Held"/>) or reaches an SDK handler
    /// (<see cref="CoreHandOff.HandlerRequest"/>); the core's SDK handler, the bridge's crossing and the held map are gone, and so is the
    /// SDK <c>FileUpdateAsync</c>. <c>doors.txt</c> and <c>steps.txt</c> stay byte-identical (<see cref="File_doors_are_todays"/>,
    /// <see cref="File_steps_are_todays"/>).
    /// </summary>
    [Fact]
    public async Task File_messages_left_the_bridge()
    {
        CoreSdkMessages.Bridged.Should().BeEmpty();
        foreach (var (name, type) in TypedFileResponses)
        {
            var typed = CoreResponses.Typed(name);
            typed.Should().BeOfType(type, name);
            typed.ResponseName.Should().Be(name);
        }
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        typeof(CoreOperations).GetMethods(all).Select(m => m.Name).Should().NotContain("ExecuteCoreSdkAsync");
        typeof(CoreSdkMessages).GetMethods(all).Select(m => m.Name).Should().NotContain("ExecuteAsync");
        typeof(CoreHandOff).GetMethods(all).Select(m => m.Name).Should().NotContain(["TryGetHeld", "Hold", "Release"]);
        var updates = typeof(ElasticRecords).GetMethods(all).Where(m => m.Name == "FileUpdateAsync").ToList();
        updates.Should().ContainSingle();
        updates.Should().NotContain(m => m.GetParameters().Any(p => p.ParameterType == typeof(EntityMetadata)), "the SDK FileUpdateAsync is gone");
        updates[0].GetParameters().Select(p => p.ParameterType).Should().Equal(
            typeof(DataSession), typeof(Xrmd.Model.Metadata.TableDefinition), typeof(ModelRecord), typeof(CancellationToken));
        updates[0].ReturnType.Should().Be(typeof(Task<Request>));

        await using var kit = await StartAsync();
        var used = new List<Guid>();
        var next = 620;
        var held = new List<string?>();
        var handled = new List<string?>();
        try
        {
            var id = await Task3RowAsync(kit, used, () => next++);
            CoreHandOff.Held.Value = r => held.Add(r.Name);
            CoreHandOff.HandlerRequest.Value = r => handled.Add(r.RequestName);
            var commit = await UploadAsync(kit, new EntityReference(Files, id), Doc, "bridge.txt", "text/plain", Small);
            var token = await InitializeDownloadAsync(kit, new EntityReference(Files, id), Doc);
            var block = (DownloadBlockResponse)await kit.Admin.ExecuteAsync(new DownloadBlockRequest
            {
                FileContinuationToken = token, Offset = 0, BlockLength = Small.Length,
            });
            block.Data.Should().Equal(Small);
            await kit.Admin.ExecuteAsync(new DeleteFileRequest { FileId = commit.FileId });
            held.Should().BeEmpty("no file message opens a held window");
            handled.Should().BeEmpty("no file message reaches an SDK handler");
        }
        finally
        {
            CoreHandOff.Held.Value = null;
            CoreHandOff.HandlerRequest.Value = null;
            await EndAsync(kit, used);
        }
    }

    /// <summary>
    /// The <c>ExecuteWorkflow</c> request of <paramref name="kit"/>'s scenario with its <c>WorkflowId</c> naming a saved Draft definition
    /// (deleted at the kit's cleanup): the scenario's own process does not exist, so the guard refuses it (404) before stage 20 and no
    /// window opens; a Draft is let through and the workflows' hook refuses it at stage 30, inside the window (as <c>MergeModelTests</c>
    /// arranges it).
    /// </summary>
    internal static async Task<ExecuteWorkflowRequest> DraftWorkflowAsync(XrmdFixture fx, CoreScenarioKit kit, ExecuteWorkflowRequest request)
    {
        var draft = await WorkflowTestHelper.SaveAsync(fx, WorkflowTestHelper.Realtime("f4 draft " + Guid.NewGuid().ToString("N")[..8],
            WorkflowFixtures.Xaml("realtime-create-update"), TestEntities.Pipe));
        kit.OnCleanup(async () =>
        {
            await kit.ExecAsync($"DELETE FROM data.{WorkflowSchema.Table} WHERE {WorkflowSchema.WorkflowId} = '{draft.Id}'");
            kit.Services.GetRequiredService<Xrmd.Workflows.WorkflowRegistry>().Invalidate();
        });
        request.WorkflowId = draft.Id;
        return request;
    }

    /// <summary>
    /// Review Focus 4 (replaces <c>CoreHandOffTests</c>): the held window is kept only for a stage 30 that is not the core's dispatch.
    /// The <c>ExecuteWorkflow</c> scenario of <see cref="CoreScenarios"/> through the pipeline is refused by the guard before stage 20, as
    /// <c>core-response-golden/ExecuteWorkflow.txt</c> pins, and opens no window; with a Draft process (<see cref="DraftWorkflowAsync"/>) it
    /// opens the window once, with its request, and fails at stage 30. An InitializeFileBlocksUpload opens none.
    /// </summary>
    [Fact]
    public async Task Held_window_is_only_for_custom_stage_30()
    {
        var held = new List<Request>();
        async Task<Exception?> ViaPipelineAsync(CoreScenarioKit kit, OrganizationRequest request)
        {
            held.Clear();
            CoreHandOff.Held.Value = held.Add;
            try
            {
                return (await CoreScenarios.ViaPipelineAsync(kit, request)).Fault;
            }
            finally
            {
                CoreHandOff.Held.Value = null;
            }
        }

        var workflow = CoreScenarios.All.Single(s => s.Message == PipelineExecutor.ExecuteWorkflowMessage);
        await using (var kit = await CoreScenarioKit.StartAsync(fx, workflow.OwnDatabase))
        {
            var request = (ExecuteWorkflowRequest)await workflow.Arrange(kit);
            var refused = (await ViaPipelineAsync(kit, request)).Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>().Subject;
            refused.HttpStatus.Should().Be(404);
            refused.ErrorCode.Should().Be(unchecked((int)0x80040217));
            refused.Message.Should().Be($"workflow With Id = {CoreScenarioKit.UnknownId:D} Does Not Exist");
            held.Should().BeEmpty("the guard refuses an unknown process before the window");

            await DraftWorkflowAsync(fx, kit, request);
            var fault = await ViaPipelineAsync(kit, request);
            fault.Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>("the workflows' hook refuses a Draft process at stage 30")
                .Which.Message.Should().Match("The workflow 'f4 draft *' cannot run on demand: it is not activated.");
            var window = held.Should().ContainSingle("ExecuteWorkflow keeps its window (S.2h)").Subject;
            window.Name.Should().Be(PipelineExecutor.ExecuteWorkflowMessage);
            window.Parameters["WorkflowId"].Should().Be(request.WorkflowId);
            window.Parameters["EntityId"].Should().Be(request.EntityId);
        }

        var file = CoreScenarios.All.Single(s => s.Message == "InitializeFileBlocksUpload");
        await using (var kit = await CoreScenarioKit.StartAsync(fx, file.OwnDatabase))
        {
            var fault = await ViaPipelineAsync(kit, await file.Arrange(kit));
            fault.Should().BeNull();
            held.Should().BeEmpty("InitializeFileBlocksUpload runs on the model request");
        }
    }

    /// <summary>
    /// Review Focus 1: the core reads the file parameters on the model request, with today's texts: a <c>BlockData</c> that is a string,
    /// a <c>BlockList</c> that is a <see cref="List{T}"/>, an <c>Offset</c> that is an <see cref="int"/> (read as today), a commit without a
    /// nested delegate, and a name that is no core message, with and without server values, refused before any crossing (no mirror is
    /// registered for any of these requests). Every other parameter case stays as <c>messages.txt</c> pins it
    /// (<see cref="File_messages_are_todays"/>, byte-identical).
    /// </summary>
    [Fact]
    public async Task File_parameters_are_read_on_the_model()
    {
        await using var kit = await StartAsync();
        var used = new List<Guid>();
        var next = 630;
        try
        {
            var id = await Task3RowAsync(kit, used, () => next++, doc: true);
            await CoreRolledBackAsync(kit, async (core, session) =>
            {
                var call = new CoreCall(kit.Caller, session);
                var withValues = new CoreCall(kit.Caller, session, ServerSetValues: new Dictionary<string, object?> { ["new_name"] = "x" });
                async Task<Exception> FaultAsync(Request request, CoreCall? with = null)
                {
                    var (response, fault) = await CoreCallAsync(core, with ?? call, request);
                    response.Should().BeNull(request.Name);
                    SdkMirror.For(request).Should().BeNull("{0} crosses no mirror", request.Name);
                    return fault!;
                }

                (await FaultAsync(ModelRequest("UploadBlock", ("FileContinuationToken", "t"), ("BlockId", Block(0)), ("BlockData", "AAAA"))))
                    .Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>().Which.Message
                    .Should().Be("Required parameter 'BlockData' of request 'UploadBlock' is missing or not a Byte[].");
                (await FaultAsync(ModelRequest("CommitFileBlocksUpload", ("FileContinuationToken", "t"), ("BlockList", new List<string> { Block(0) }),
                        ("FileName", "a.txt"), ("MimeType", "text/plain"))))
                    .Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>().Which.Message
                    .Should().Be("Required parameter 'BlockList' of request 'CommitFileBlocksUpload' is missing or not a String[].");
                (await FaultAsync(ModelRequest("CommitFileBlocksUpload", ("FileContinuationToken", "t"), ("BlockList", new[] { Block(0) }),
                        ("FileName", "a.txt"), ("MimeType", "text/plain"))))
                    .Should().BeOfType<InvalidOperationException>().Which.Message
                    .Should().Be("'CommitFileBlocksUpload' writes a record through the pipeline: run it through the PipelineExecutor.");
                (await FaultAsync(ModelRequest("NoSuchMessage"), withValues))
                    .Should().BeOfType<InvalidOperationException>().Which.Message
                    .Should().Be("Server values are written on a Create only, not on 'NoSuchMessage'.");
                (await FaultAsync(ModelRequest("NoSuchMessage")))
                    .Should().BeOfType<NotSupportedException>().Which.Message.Should().Be("Request 'NoSuchMessage' is not supported yet.");

                // messages.txt, "Offset an int": read as a long, the same bytes as for a long.
                var initialize = ModelRequest("InitializeFileBlocksDownload", ("Target", new ModelReference { LogicalName = Files, Id = id }),
                    ("FileAttributeName", Doc));
                var (opened, openFault) = await CoreCallAsync(core, call, initialize);
                openFault.Should().BeNull();
                var download = ModelRequest("DownloadBlock", ("FileContinuationToken", opened!.Results["FileContinuationToken"]), ("Offset", 100),
                    ("BlockLength", 500L));
                var (block, blockFault) = await CoreCallAsync(core, call, download);
                blockFault.Should().BeNull();
                block!.Results["Data"].Should().BeOfType<byte[]>().Which.Should().Equal(Small[100..]);
                SdkMirror.For(initialize).Should().BeNull();
                SdkMirror.For(download).Should().BeNull();
                return 0;
            });
        }
        finally
        {
            await EndAsync(kit, used);
        }
    }

    /// <summary>
    /// Review Focus 3: the Update a commit runs is built on the model. Through the organization service, the core's model dispatch
    /// (<see cref="CoreOperations.MessageRequest"/>) sees after the CommitFileBlocksUpload one model request named <c>Update</c> whose
    /// <c>Target</c> is a <see cref="ModelRecord"/> with exactly <c>new_doc</c>, the file id; on a <c>new_f4elastic</c> row stored with a
    /// partition it carries <c>partitionId</c>. <c>steps.txt</c> stays byte-identical (<see cref="File_steps_are_todays"/>).
    /// </summary>
    [Fact]
    public async Task Inner_update_runs_on_the_model()
    {
        await using var kit = await StartAsync();
        var used = new List<Guid>();
        var next = 640;
        var entered = new List<Request>();
        try
        {
            foreach (var elastic in new[] { false, true })
            {
                var id = await Task3RowAsync(kit, used, () => next++, elastic: elastic);
                var table = elastic ? Elastic : Files;
                entered.Clear();
                CoreOperations.MessageRequest.Value = entered.Add;
                CommitFileBlocksUploadResponse commit;
                try
                {
                    commit = await UploadAsync(kit, new EntityReference(table, id), Doc, "inner.txt", "text/plain", Small);
                }
                finally
                {
                    CoreOperations.MessageRequest.Value = null;
                }

                var after = entered.SkipWhile(r => r.Name != "CommitFileBlocksUpload").Skip(1).ToList();
                var update = after.Should().ContainSingle(table).Subject;
                update.Name.Should().Be("Update");
                var target = update.Parameters["Target"].Should().BeOfType<ModelRecord>().Subject;
                target.LogicalName.Should().Be(table);
                target.Id.Should().Be(id);
                target.Attributes.Keys.Should().Equal(Doc);
                target[Doc].Should().Be(commit.FileId);
                if (elastic) update.Parameters[ElasticRecordKey.PartitionIdParameter].Should().Be("f4-partition");
                else update.Parameters.Should().NotContainKey(ElasticRecordKey.PartitionIdParameter);
            }
        }
        finally
        {
            CoreOperations.MessageRequest.Value = null;
            await EndAsync(kit, used);
        }
    }

    /// <summary>
    /// Decision 7: a model caller without a mirror (<see cref="IPipelineCore.ExecuteCoreAsync"/>) gets the core's model response of each
    /// file message, with model values (a <see cref="string"/> token; the download's <see cref="long"/> size, <see cref="string"/> name and
    /// <see cref="bool"/> chunking flag), and no mirror is registered for its request.
    /// </summary>
    [Fact]
    public async Task Model_caller_gets_model_responses()
    {
        await using var kit = await StartAsync();
        var used = new List<Guid>();
        var next = 650;
        try
        {
            var id = await Task3RowAsync(kit, used, () => next++, doc: true);
            await CoreRolledBackAsync(kit, async (core, session) =>
            {
                var call = new CoreCall(kit.Caller, session);
                var upload = ModelRequest("InitializeFileBlocksUpload", ("Target", new ModelReference { LogicalName = Files, Id = id }),
                    ("FileAttributeName", Doc), ("FileName", "model.txt"));
                var (uploaded, uploadFault) = await CoreCallAsync(core, call, upload);
                uploadFault.Should().BeNull();
                uploaded!.GetType().Should().Be(typeof(Response));
                uploaded.Name.Should().Be("InitializeFileBlocksUpload");
                uploaded.Results.Keys.Should().Equal("FileContinuationToken");
                uploaded.Results["FileContinuationToken"].Should().BeOfType<string>().Which.Should().NotBeNullOrEmpty();
                SdkMirror.For(upload).Should().BeNull("the core registers no mirror for a model caller");

                var download = ModelRequest("InitializeFileBlocksDownload", ("Target", new ModelReference { LogicalName = Files, Id = id }),
                    ("FileAttributeName", Doc));
                var (opened, openFault) = await CoreCallAsync(core, call, download);
                openFault.Should().BeNull();
                opened!.GetType().Should().Be(typeof(Response));
                opened.Name.Should().Be("InitializeFileBlocksDownload");
                opened.Results.Keys.Should().Equal("FileContinuationToken", "FileSizeInBytes", "FileName", "IsChunkingSupported");
                opened.Results["FileContinuationToken"].Should().BeOfType<string>().Which.Should().NotBeNullOrEmpty();
                opened.Results["FileSizeInBytes"].Should().BeOfType<long>().Which.Should().Be(Small.Length);
                opened.Results["FileName"].Should().BeOfType<string>().Which.Should().Be("first.txt");
                opened.Results["IsChunkingSupported"].Should().BeOfType<bool>().Which.Should().BeTrue();
                SdkMirror.For(download).Should().BeNull("the core registers no mirror for a model caller");
                return 0;
            });
        }
        finally
        {
            await EndAsync(kit, used);
        }
    }

    /// <summary>Task 3: the files of the model branch, the emptied bridge and the members they call name no SDK type, view or conversion.</summary>
    [Fact]
    public void Message_files_are_sdk_free() =>
        AuditWriteProbeTests.ShouldBeSdkFree("src/Xrmd.Core/CoreOperations.Files.cs", "src/Xrmd.Core/Sdk/CoreSdkMessages.cs",
            "src/Xrmd.Core/CoreOperations.Messages.cs", "src/Xrmd.Core/Elastic/ElasticRecords.cs", "src/Xrmd.Files/FileColumnService.cs");
}
