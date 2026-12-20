using System.Data;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using MimeKit;
using SkiaSharp;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Core.Mail;
using Xrmd.Files;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Async;
using Xrmd.Security;
using static Xrmd.Integration.Tests.SecurityTestHelper;
using ModelRecord = Xrmd.Model.Records.Record;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f3, Task 1: the probes of the file rows (the image and file values a Create or an Update writes, the files a Delete, a dropped
/// column and a dropped table take), of the note and attachment bodies and of the file messages that share their helpers, written on
/// the code before <c>FileColumnService</c>'s row members, <c>AnnotationBodies</c> and <c>AttachmentBodies</c> move from the SDK types
/// onto the model; Tasks 2 and 3 keep them green and unchanged. Each test runs on the shared organization with <c>new_f3files</c> and
/// <c>new_f3plain</c>, made once (never deleted), and fixed ids for the rows it writes (<see cref="Fixed"/>: rows 1xx, bodies 2xx,
/// messages 3xx; before each case the rows of its ids, their <c>fileattachment</c> rows and their blobs are deleted). The goldens are
/// under <c>tests/fixtures/file-row-golden/</c>: written once, never rewritten (see its README).
/// </summary>
[Collection("xrmd")]
public sealed class FileRowProbeTests(XrmdFixture fx)
{
    private const string Golden = "file-row-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Files = "new_f3files", Plain = "new_f3plain", Drop = "new_f3drop", Thumb = "new_f3thumb";

    /// <summary>The <c>MaxSizeInKB</c> of <c>new_icon</c>: under the 70 KB bytes of the non-primary case, so that case orders the checks.</summary>
    private const int IconMaxSizeInKB = 32;
    private const string Doc = "new_doc", Pic = "new_pic", Icon = "new_icon";
    private const string Note = "annotation", NoteBody = "documentbody";
    private const string MimeAttachment = "activitymimeattachment", AttachmentBody = "body";

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = false };

    /// <summary>The columns of a <c>new_f3files</c> row a dump writes: the name, the file and image columns and their companions.</summary>
    private static readonly string[] FileColumnsDumped =
        ["new_name", Doc, Doc + "_name", Pic, Pic + "id", Pic + "_timestamp", Icon, Icon + "id", Icon + "_timestamp"];

    private static readonly Dictionary<string, string[]> Dumped = new(StringComparer.Ordinal)
    {
        [Files] = FileColumnsDumped,
        [Plain] = ["new_name"],
        [Drop] = ["new_name", Doc, Doc + "_name"],
        [Thumb] = ["new_name", Pic, Pic + "id", Pic + "_timestamp"],
        ["account"] = ["name"],
        [Note] = ["subject", "objectid", "filename", "mimetype", "filesize", "isdocument"],
        [MimeAttachment] = ["subject", "objectid", "filename", "mimetype", "filesize", "attachmentnumber"],
        ["email"] = ["subject", "attachmentcount", "statecode", "statuscode"],
    };

    /// <summary>The image columns: their stored value is a thumbnail the server made (see <see cref="Thumbnail"/>).</summary>
    private static readonly HashSet<string> ThumbnailColumns = new(StringComparer.Ordinal) { Pic, Icon };

    /// <summary>A fixed id: <c>d0d0d0d0-0000-4000-8000-0000000f3{n:D3}</c> (rows 1xx, bodies 2xx, messages 3xx).</summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-0000000f3{n:D3}"));

    private static string InList(IEnumerable<Guid> ids) => string.Join(", ", ids.Select(i => "'" + i.ToString("D") + "'"));

    // ---- the bytes ----------------------------------------------------------------------------------------------------------

    /// <summary>The image of the cases: <see cref="RowKit.ImageBytes"/>, a 300 x 200 PNG of 766 bytes.</summary>
    private static byte[] Image => RowKit.ImageBytes;

    /// <summary>
    /// A PNG of 70 KB (71,680 bytes), over <c>new_pic</c>'s 64 KB: <see cref="Image"/> with a <c>tEXt</c> chunk of padding after its
    /// header, built byte by byte (no encoder), so its length and bytes are the same on every run.
    /// </summary>
    private static readonly byte[] BigImage = Padded(Image, 70 * 1024);

    /// <summary>16 bytes that are no image.</summary>
    private static readonly byte[] NotImage = Bytes(16, 5);

    /// <summary>70 KB of zeros: over <c>new_pic</c>'s limit and no image.</summary>
    private static readonly byte[] BigNotImage = new byte[70 * 1024];

    private static byte[] Bytes(int length, byte seed) => [.. Enumerable.Range(0, length).Select(i => (byte)(i * 7 + seed))];

    private static byte[] Padded(byte[] png, int length)
    {
        const int afterHeader = 8 + 25; // the signature, then the IHDR chunk (length, type, 13 bytes, CRC)
        var keyword = "Comment\0"u8.ToArray();
        var data = new byte[length - png.Length - 12];
        keyword.CopyTo(data, 0);
        for (var i = keyword.Length; i < data.Length; i++) data[i] = (byte)('a' + i % 26);
        var chunk = new byte[data.Length + 12];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
        "tEXt"u8.CopyTo(chunk.AsSpan(4));
        data.CopyTo(chunk, 8);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), Crc32(chunk.AsSpan(4, 4 + data.Length)));
        return [.. png.AsSpan(0, afterHeader), .. chunk, .. png.AsSpan(afterHeader)];
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }

    // ---- the fixture tables -------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>new_f3files</c> (user-owned, with notes: <c>new_name</c>, the file column <c>new_doc</c> of 1 KB, the primary image
    /// <c>new_pic</c> of 64 KB whose full image is kept, the image <c>new_icon</c> of 32 KB whose full image is not),
    /// <c>new_f3plain</c> (no file or image column) and <c>new_f3thumb</c> (a primary image <c>new_pic</c> whose full image is not kept),
    /// made once if absent (names fixed, never deleted). <c>new_doc</c> is made again when a run dropped it, <c>new_icon</c> when a
    /// table made before had it with another <c>MaxSizeInKB</c>. The facts of a class run one at a time, so no lock is needed.
    /// </summary>
    private static async Task EnsureTablesAsync(CoreScenarioKit kit)
    {
        var admin = kit.Admin;
        if (kit.Store.GetTable(Files) is null)
        {
            var entity = TestHelpers.Entity(Files, Files, "F3 files");
            entity.HasNotes = true;
            await admin.ExecuteAsync(new CreateEntityRequest { Entity = entity, PrimaryAttribute = NameColumn() });
        }
        bool Has(string column) => kit.Store.GetTable(Files)?.Attributes?.Any(a => a.LogicalName == column) == true;
        if (!Has(Pic))
            await admin.ExecuteAsync(new CreateAttributeRequest
            {
                EntityName = Files,
                Attribute = new ImageAttributeMetadata
                {
                    LogicalName = Pic, SchemaName = Pic, DisplayName = TestHelpers.Label("Picture"), IsPrimaryImage = true, CanStoreFullImage = true,
                    MaxSizeInKB = 64,
                },
            });
        if (kit.Store.GetTable(Files)?.Attributes?.OfType<Xrmd.Model.Metadata.ImageColumn>().FirstOrDefault(a => a.LogicalName == Icon) is { } icon
            && icon.MaxSizeInKB != IconMaxSizeInKB)
            await admin.ExecuteAsync(new DeleteAttributeRequest { EntityLogicalName = Files, LogicalName = Icon });
        if (!Has(Icon))
            await admin.ExecuteAsync(new CreateAttributeRequest
            {
                EntityName = Files,
                Attribute = new ImageAttributeMetadata
                {
                    LogicalName = Icon, SchemaName = Icon, DisplayName = TestHelpers.Label("Icon"), IsPrimaryImage = false, CanStoreFullImage = false,
                    MaxSizeInKB = IconMaxSizeInKB,
                },
            });
        if (!Has(Doc))
            await admin.ExecuteAsync(new CreateAttributeRequest
            {
                EntityName = Files,
                Attribute = new FileAttributeMetadata { LogicalName = Doc, SchemaName = Doc, DisplayName = TestHelpers.Label("Document"), MaxSizeInKB = 1 },
            });
        if (kit.Store.GetTable(Plain) is null)
            await admin.ExecuteAsync(new CreateEntityRequest { Entity = TestHelpers.Entity(Plain, Plain, "F3 plain"), PrimaryAttribute = NameColumn() });
        if (kit.Store.GetTable(Thumb) is null)
        {
            await admin.ExecuteAsync(new CreateEntityRequest { Entity = TestHelpers.Entity(Thumb, Thumb, "F3 thumbnails"), PrimaryAttribute = NameColumn() });
            await admin.ExecuteAsync(new CreateAttributeRequest
            {
                EntityName = Thumb,
                Attribute = new ImageAttributeMetadata
                {
                    LogicalName = Pic, SchemaName = Pic, DisplayName = TestHelpers.Label("Picture"), IsPrimaryImage = true, CanStoreFullImage = false,
                },
            });
        }
    }

    private static StringAttributeMetadata NameColumn() => new()
    {
        LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = TestHelpers.Label("Name"),
        RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
    };

    private async Task<CoreScenarioKit> StartAsync()
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTablesAsync(kit);
        return kit;
    }

    // ---- forgetting the rows of a case --------------------------------------------------------------------------------------

    /// <summary>The tables a case writes, in the order their rows are deleted (children first).</summary>
    private static readonly string[] Tables = [MimeAttachment, Note, "email", Files, Plain, Drop, Thumb, "account", "contact"];

    /// <summary>
    /// Deletes the rows of <paramref name="ids"/> through the service (so their cascades run as for any caller), then, in SQL, every
    /// <c>fileattachment</c> row of them left and the send jobs of them, and deletes the blobs of those files from the store.
    /// </summary>
    private async Task ForgetAsync(CoreScenarioKit kit, IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0) return;
        var inList = InList(ids);
        var files = (await TestSql.RowsAsync(kit.ConnectionString,
            $"SELECT fileattachmentid FROM data.fileattachment WHERE objectid IN ({inList}) OR fileattachmentid IN ({inList})")).Select(r => (Guid)r[0]!).ToList();
        await kit.ExecAsync($"DELETE FROM data.asyncoperation WHERE regardingobjectid IN ({inList})");
        await kit.ExecAsync($"DELETE FROM meta.filesession WHERE record_id IN ({inList})");
        foreach (var table in Tables)
        {
            if (kit.Store.GetTable(table) is not { } definition) continue;
            var key = definition.PrimaryIdAttribute!;
            foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {key} FROM data.{table} WHERE {key} IN ({inList})"))
                await kit.Admin.DeleteAsync(table, (Guid)row[0]!);
        }
        await kit.ExecAsync($"DELETE FROM data.fileattachment WHERE objectid IN ({inList}) OR fileattachmentid IN ({inList})");
        await fx.DrainFileDeletionsAsync();
        foreach (var file in files) await Blobs(kit).DeleteAsync(Key(kit, file), default);
    }

    private static IFileStore Blobs(CoreScenarioKit kit) => kit.Services.GetRequiredService<IFileStore>();

    private static string Key(CoreScenarioKit kit, Guid file) => $"{TestProvider.DatabaseOf(kit.ConnectionString)}/{file:D}";

    // ---- dumps --------------------------------------------------------------------------------------------------------------

    /// <summary>A row of a case: its table and id.</summary>
    private sealed record Row(string Table, Guid Id);

    /// <summary>
    /// The state of <paramref name="rows"/>: each data row (the columns of <see cref="Dumped"/>; a column the table no longer has is
    /// written <c>(no column)</c>), then the <c>fileattachment</c> rows of each id (every column, by name), whose ids are added to
    /// <paramref name="files"/>.
    /// </summary>
    private static async Task StateAsync(CoreScenarioKit kit, StringBuilder text, IEnumerable<Row> rows, List<Guid> files, string indent = "    ")
    {
        foreach (var row in rows)
        {
            var columns = Dumped[row.Table];
            var key = kit.Store.GetTable(row.Table)?.PrimaryIdAttribute ?? row.Table + "id";
            var found = new List<string>();
            if (await TestSql.TableExistsAsync(kit.ConnectionString, "data", row.Table))
            {
                await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
                await using var cmd = TestSql.Command(conn, $"SELECT * FROM data.{row.Table} WHERE {key} = @id", ("@id", row.Id));
                await using var rd = await cmd.ExecuteReaderAsync();
                while (await rd.ReadAsync())
                {
                    var line = new StringBuilder();
                    var ordinals = Enumerable.Range(0, rd.FieldCount).ToDictionary(i => rd.GetName(i).ToLowerInvariant(), i => i, StringComparer.Ordinal);
                    foreach (var column in columns)
                        line.Append(indent).Append("  ").Append(column).Append(": ")
                            .Append(ordinals.TryGetValue(column, out var i) ? Value(column, rd.IsDBNull(i) ? null : rd.GetValue(i)) : "(no column)").Append('\n');
                    found.Add(line.ToString());
                }
            }
            else
            {
                text.Append(indent).Append(CultureInfo.InvariantCulture, $"data.{row.Table}: no table\n");
            }
            text.Append(indent).Append(CultureInfo.InvariantCulture, $"data.{row.Table} {row.Id:D}: {found.Count} row(s)\n");
            foreach (var line in found) text.Append(line);
            await AttachmentRowsAsync(kit, text, row.Id, files, indent);
        }
    }

    /// <summary>The <c>fileattachment</c> rows whose <c>objectid</c> is <paramref name="id"/>, every column by name.</summary>
    private static async Task AttachmentRowsAsync(CoreScenarioKit kit, StringBuilder text, Guid id, List<Guid> files, string indent)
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
                    line.Append(indent).Append("    ").Append(name).Append(": ").Append(Value(name, value)).Append('\n');
                }
                rows.Add(line.ToString());
            }
        text.Append(indent).Append(CultureInfo.InvariantCulture, $"  fileattachment rows: {rows.Count}\n");
        for (var n = 0; n < rows.Count; n++) text.Append(indent).Append(CultureInfo.InvariantCulture, $"  [{n}]\n").Append(rows[n]);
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

    private static string Hash(byte[] bytes) =>
        string.Create(CultureInfo.InvariantCulture, $"length {bytes.Length} sha256 {Convert.ToHexString(SHA256.HashData(bytes))}");

    /// <summary>
    /// A stored thumbnail as its format, size and the colours of four pixels well inside its quarters (as <c>RowKit</c> writes it): the
    /// resampling near the colour edge differs with the CPU's raster path, so its bytes are not pinned.
    /// </summary>
    private static string Thumbnail(byte[] bytes)
    {
        using var codec = SKCodec.Create(new MemoryStream(bytes));
        if (codec is null) return string.Create(CultureInfo.InvariantCulture, $"Thumbnail:not an image ({bytes.Length} bytes)");
        using var bitmap = SKBitmap.Decode(bytes);
        var pixels = new[] { (20, 20), (124, 20), (20, 124), (124, 124) }
            .Select(p => p.Item1 < bitmap.Width && p.Item2 < bitmap.Height ? $"({p.Item1},{p.Item2})={bitmap.GetPixel(p.Item1, p.Item2)}" : $"({p.Item1},{p.Item2})=outside");
        return string.Create(CultureInfo.InvariantCulture, $"Thumbnail:{codec.EncodedFormat} {bitmap.Width}x{bitmap.Height} {string.Join(" ", pixels)}");
    }

    /// <summary>A stored value as <c>Type:value</c>, as <c>RowKit</c> writes it; an image timestamp is <c>{volatile}</c>.</summary>
    private static string Value(string column, object? v) => v switch
    {
        null => "null",
        _ when column.EndsWith("_timestamp", StringComparison.Ordinal) => "{volatile}",
        _ when column == "versionnumber" => "{rowversion}",
        byte[] bytes when ThumbnailColumns.Contains(column) => Thumbnail(bytes),
        // The object type code of a custom table depends on how many tables the run created before.
        int code when code >= 10000 && (column.EndsWith("type", StringComparison.Ordinal) || column.EndsWith("typecode", StringComparison.Ordinal)) => "Int32:{otc}",
        string s => "String:" + CoreDump.Quote(s),
        Guid g => "Guid:" + g.ToString("D"),
        DateTime d when d.Year < CoreDump.FixedDateYear => "DateTime:" + d.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture),
        DateTime => "DateTime:{date}",
        DateTimeOffset => "DateTimeOffset:{date}",
        bool b => "Boolean:" + (b ? "True" : "False"),
        byte[] bytes when bytes.Length <= 64 => "Byte[]:" + Convert.ToHexString(bytes),
        byte[] bytes => string.Create(CultureInfo.InvariantCulture, $"Byte[]:[{bytes.Length}] sha256:{Convert.ToHexString(SHA256.HashData(bytes))}"),
        IFormattable f => v.GetType().Name + ":" + f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.GetType().Name + ":" + v,
    };

    /// <summary>
    /// A response (its CLR type, <c>ResponseName</c> and results with every public member, attributes by name) or the fault that
    /// replaced it (type, error code, status, message); a base64 body in a response is written as its length and hash.
    /// </summary>
    private static string ResponseText(OrganizationResponse? response, Exception? fault)
    {
        if (response?.Results.Values.OfType<Entity>().FirstOrDefault() is { } entity)
            foreach (var name in new[] { NoteBody, AttachmentBody })
                if (entity.Attributes.TryGetValue(name, out var body) && body is string text)
                    entity[name] = "base64 of " + Hash(Convert.FromBase64String(text));
        return CoreDump.Response(response, fault, byName: true);
    }

    private static async Task<string> CallAsync(Func<Task<OrganizationResponse>> call)
    {
        try
        {
            return ResponseText(await call(), null);
        }
        catch (Exception ex)
        {
            return ResponseText(null, ex);
        }
    }

    // ---- the Web API --------------------------------------------------------------------------------------------------------

    private async Task<string> WebAsync(HttpMethod method, string path, JsonObject? body = null)
    {
        using var request = new HttpRequestMessage(method, Api + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await fx.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        string json;
        try
        {
            json = text.Length == 0 ? "(no body)" : JsonNode.Parse(text)!.ToJsonString(Relaxed);
        }
        catch (JsonException)
        {
            json = text;
        }
        return string.Create(CultureInfo.InvariantCulture, $"Status: {(int)response.StatusCode}\n") + json + "\n";
    }

    /// <summary>The JSON of <paramref name="values"/>: a byte[] as base64, an id as its text.</summary>
    private static JsonObject Json(IEnumerable<KeyValuePair<string, object?>> values)
    {
        var json = new JsonObject();
        foreach (var (name, value) in values)
            json[name] = value switch
            {
                null => null,
                byte[] bytes => Convert.ToBase64String(bytes),
                Guid id => id.ToString("D"),
                string s => s,
                _ => throw new ArgumentException($"No JSON for {value.GetType().Name}.", nameof(values)),
            };
        return json;
    }

    private static string Set(CoreScenarioKit kit, string table) => kit.Store.GetTable(table)!.EntitySetName!;

    // ---- the doors ----------------------------------------------------------------------------------------------------------

    /// <summary>A Create of <paramref name="values"/> with the id <paramref name="id"/> through <paramref name="door"/>.</summary>
    private Task<string> CreateAsync(CoreScenarioKit kit, string door, string table, Guid id, Dictionary<string, object?> values)
    {
        if (door == "webapi")
            return WebAsync(HttpMethod.Post, Set(kit, table),
                Json(values.Append(new KeyValuePair<string, object?>(kit.Store.GetTable(table)!.PrimaryIdAttribute!, id))));
        var entity = new Entity(table, id);
        foreach (var (name, value) in values) entity[name] = value;
        return CallAsync(() => kit.Admin.ExecuteAsync(new CreateRequest { Target = entity }));
    }

    /// <summary>An Update of <paramref name="values"/> through <paramref name="door"/>.</summary>
    private Task<string> UpdateAsync(CoreScenarioKit kit, string door, string table, Guid id, Dictionary<string, object?> values)
    {
        if (door == "webapi") return WebAsync(HttpMethod.Patch, $"{Set(kit, table)}({id:D})", Json(values));
        var entity = new Entity(table, id);
        foreach (var (name, value) in values) entity[name] = value;
        return CallAsync(() => kit.Admin.ExecuteAsync(new UpdateRequest { Target = entity }));
    }

    /// <summary>A Delete through <paramref name="door"/>.</summary>
    private Task<string> DeleteAsync(CoreScenarioKit kit, string door, string table, Guid id) =>
        door == "webapi"
            ? WebAsync(HttpMethod.Delete, $"{Set(kit, table)}({id:D})")
            : CallAsync(() => kit.Admin.ExecuteAsync(new DeleteRequest { Target = new EntityReference(table, id) }));

    private static readonly string[] Doors = ["service", "webapi"];

    // ---- a case -------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// One case: the rows of its ids forgotten, <paramref name="arrange"/> run and its state written (when it arranged anything), then
    /// <paramref name="act"/>'s response or fault, the state after the commit and, once the deletion queue is idle, the blobs of every
    /// file seen (arranged, written or named by <paramref name="act"/>).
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
        var outcome = await act(files);
        text.Append("  ").Append(outcome.TrimEnd('\n').Replace("\n", "\n  ", StringComparison.Ordinal)).Append('\n');
        text.Append("  after the commit:\n");
        await StateAsync(kit, text, rows, files);
        await fx.DrainFileDeletionsAsync();
        text.Append("  after the deletion queue is idle:\n");
        if (files.Count == 0) text.Append("    no file\n");
        await BlobsAsync(kit, text, files);
    }

    // ---- arrangements -------------------------------------------------------------------------------------------------------

    /// <summary>A <c>new_f3files</c> row <paramref name="id"/>, with the image in <c>new_pic</c>, <c>new_icon</c> and a file in <c>new_doc</c> when asked.</summary>
    private static async Task FilesRowAsync(CoreScenarioKit kit, Guid id, bool pic = false, bool icon = false, bool doc = false)
    {
        var row = new Entity(Files, id) { ["new_name"] = "f3 row" };
        if (pic) row[Pic] = Image;
        await kit.Admin.CreateAsync(row);
        if (icon) await kit.Admin.UpdateAsync(new Entity(Files, id) { [Icon] = Image });
        if (doc) await UploadAsync(kit, new EntityReference(Files, id), Doc, "first.txt", "text/plain", Bytes(40, 1));
    }

    /// <summary>InitializeFileBlocksUpload, one UploadBlock and CommitFileBlocksUpload of <paramref name="bytes"/> through the service.</summary>
    private static async Task<CommitFileBlocksUploadResponse> UploadAsync(CoreScenarioKit kit, EntityReference record, string column, string fileName,
        string mimeType, byte[] bytes)
    {
        var token = ((InitializeFileBlocksUploadResponse)await kit.Admin.ExecuteAsync(new InitializeFileBlocksUploadRequest
        {
            Target = record, FileAttributeName = column, FileName = fileName,
        })).FileContinuationToken;
        await kit.Admin.ExecuteAsync(new UploadBlockRequest { FileContinuationToken = token, BlockId = CoreScenarioKit.BlockId, BlockData = bytes });
        return (CommitFileBlocksUploadResponse)await kit.Admin.ExecuteAsync(new CommitFileBlocksUploadRequest
        {
            FileContinuationToken = token, BlockList = [CoreScenarioKit.BlockId], FileName = fileName, MimeType = mimeType,
        });
    }

    private static Task NoteAsync(CoreScenarioKit kit, Guid id, EntityReference regarding, byte[]? body, string? fileName = "plan.txt", string? mimeType = null)
    {
        var note = new Entity(Note, id) { ["subject"] = "f3 note", ["objectid"] = regarding };
        if (fileName is not null) note["filename"] = fileName;
        if (mimeType is not null) note["mimetype"] = mimeType;
        if (body is not null) note[NoteBody] = Convert.ToBase64String(body);
        return kit.Admin.CreateAsync(note);
    }

    private static Task AttachmentAsync(OrganizationService service, Guid id, Guid email, byte[]? body, string? fileName = "report.txt", string? mimeType = null)
    {
        var attachment = new Entity(MimeAttachment, id) { ["subject"] = "f3 attachment", ["objectid"] = new EntityReference("email", email) };
        if (fileName is not null) attachment["filename"] = fileName;
        if (mimeType is not null) attachment["mimetype"] = mimeType;
        if (body is not null) attachment[AttachmentBody] = Convert.ToBase64String(body);
        return service.CreateAsync(attachment);
    }

    /// <summary>
    /// <paramref name="body"/> with the host's <see cref="IPipelineCore"/> in a session of a transaction rolled back after; the
    /// <c>fileattachment</c> rows of <paramref name="ids"/> the transaction sees before its rollback are added to <paramref name="files"/>.
    /// </summary>
    private static async Task<string> RolledBackAsync(CoreScenarioKit kit, IReadOnlyCollection<Guid> ids, List<Guid> files,
        Func<IPipelineCore, DataSession, Task<string>> body)
    {
        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<IPipelineCore>();
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var tx = await conn.BeginTransactionAsync();
        var session = new DataSession(conn, tx);
        try
        {
            var text = await body(core, session);
            await using (var cmd = TestSql.Command(conn, tx,
                             $"SELECT fileattachmentid FROM data.fileattachment WHERE objectid IN ({InList(ids)}) ORDER BY regardingfieldname, filename"))
            await using (var rd = await cmd.ExecuteReaderAsync())
            {
                var seen = new List<Guid>();
                while (await rd.ReadAsync()) seen.Add(rd.GetGuid(0));
                text += string.Create(CultureInfo.InvariantCulture, $"fileattachment rows of the case in the transaction: {seen.Count}\n");
                foreach (var file in seen)
                {
                    text += string.Create(CultureInfo.InvariantCulture, $"  {file:D}\n");
                    if (!files.Contains(file)) files.Add(file);
                }
            }
            return text;
        }
        finally
        {
            await tx.RollbackAsync();
            session.RolledBack();
        }
    }

    private static async Task<string> BoundaryAsync(IPipelineCore core, DataSession session, CoreScenarioKit kit, OrganizationRequest request)
    {
        try
        {
            return ResponseText(await SdkCoreSdkBoundary.ExecuteCoreAsync(core, request, kit.Caller, session), null);
        }
        catch (Exception ex)
        {
            return ResponseText(null, ex);
        }
    }

    // ---- File_rows_are_todays -----------------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 1, 2 and 3 → <c>rows.txt</c>: the image and file values of a Create and an Update and the files a Delete takes,
    /// through the organization service and the Web API; a Create, an Update and a Delete through the core boundary in a transaction
    /// rolled back; the drop of <c>new_doc</c> and of the table <c>new_f3drop</c>.
    /// </summary>
    [Fact]
    public async Task File_rows_are_todays()
    {
        await using var kit = await StartAsync();
        var text = new StringBuilder("--- rows ---\n");
        var used = new List<Guid>();
        var next = 100;
        Guid New(string role)
        {
            var id = Fixed(next);
            kit.Name(id, string.Create(CultureInfo.InvariantCulture, $"{role} {next}"));
            next++;
            return id;
        }
        kit.Name(CoreScenarioKit.UnknownId, "unknown");
        try
        {
            // ---- Review Focus 1: image values ----
            async Task CreateCase(string name, Dictionary<string, object?> values)
            {
                foreach (var door in Doors)
                {
                    var id = New("row");
                    await CaseAsync(kit, text, used, door, name, [new(Files, id)], null,
                        _ => CreateAsync(kit, door, Files, id, new(values) { ["new_name"] = "f3 row" }));
                }
            }
            async Task UpdateCase(string name, Func<CoreScenarioKit, Guid, Task> arrange, Dictionary<string, object?> values)
            {
                foreach (var door in Doors)
                {
                    var id = New("row");
                    await CaseAsync(kit, text, used, door, name, [new(Files, id)], () => arrange(kit, id), _ => UpdateAsync(kit, door, Files, id, values));
                }
            }

            await CreateCase("Create with the primary image (full image kept)", new() { [Pic] = Image });
            await CreateCase("Create with a non-primary image", new() { [Icon] = Image });
            await CreateCase("Create with a non-primary image over its MaxSizeInKB that is no image", new() { [Icon] = BigNotImage });
            await CreateCase("Create with an image over MaxSizeInKB", new() { [Pic] = BigImage });
            await CreateCase("Create with bytes over MaxSizeInKB that are no image", new() { [Pic] = BigNotImage });
            foreach (var door in Doors)
            {
                var id = New("thumb row");
                await CaseAsync(kit, text, used, door, "Create with the primary image of new_f3thumb (full image not kept)", [new(Thumb, id)], null,
                    _ => CreateAsync(kit, door, Thumb, id, new() { ["new_name"] = "f3 thumb", [Pic] = Image }));
            }
            await CreateCase("Create with bytes that are no image", new() { [Pic] = NotImage });
            await CreateCase("Create with an image column sent a string", new() { [Pic] = "not an image" });
            await CreateCase("Create with the image null", new() { [Pic] = null });
            await UpdateCase("Update setting the non-primary image (full image not kept)", (k, id) => FilesRowAsync(k, id), new() { [Icon] = Image });
            await UpdateCase("Update setting the primary image", (k, id) => FilesRowAsync(k, id), new() { [Pic] = Image });
            await UpdateCase("Update replacing the image (the previous full image released)", (k, id) => FilesRowAsync(k, id, pic: true),
                new() { [Pic] = Image });
            await UpdateCase("Update clearing the image", (k, id) => FilesRowAsync(k, id, pic: true), new() { [Pic] = null });
            await UpdateCase("Update clearing the non-primary image", (k, id) => FilesRowAsync(k, id, icon: true), new() { [Icon] = null });
            await UpdateCase("Update setting the non-primary image to bytes over its MaxSizeInKB that are no image", (k, id) => FilesRowAsync(k, id),
                new() { [Icon] = BigNotImage });
            await UpdateCase("Update with an image over MaxSizeInKB on a row with an image", (k, id) => FilesRowAsync(k, id, pic: true),
                new() { [Pic] = BigImage });
            await UpdateCase("Update with bytes that are no image on a row with an image", (k, id) => FilesRowAsync(k, id, pic: true),
                new() { [Pic] = NotImage });
            await UpdateCase("Update with an image column sent a string", (k, id) => FilesRowAsync(k, id, pic: true), new() { [Pic] = "not an image" });

            // ---- Review Focus 2: file columns on Update ----
            await UpdateCase("Update clearing the file", (k, id) => FilesRowAsync(k, id, doc: true), new() { [Doc] = null });
            await UpdateCase("Update clearing the file of a row without one", (k, id) => FilesRowAsync(k, id), new() { [Doc] = null });
            await UpdateCase("Update clearing the file and the image", (k, id) => FilesRowAsync(k, id, pic: true, doc: true),
                new() { [Doc] = null, [Pic] = null });
            await UpdateCase("Update with a file id in the file column", (k, id) => FilesRowAsync(k, id, doc: true),
                new() { [Doc] = CoreScenarioKit.UnknownId });
            await UpdateCase("Update with a file id in the file column and the image cleared", (k, id) => FilesRowAsync(k, id, pic: true, doc: true),
                new() { [Doc] = CoreScenarioKit.UnknownId, [Pic] = null });
            await CreateCase("Create with a file id in the file column", new() { [Doc] = CoreScenarioKit.UnknownId });
            {
                var id = New("row");
                await CaseAsync(kit, text, used, "service", "CommitFileBlocksUpload over a previous file", [new(Files, id)],
                    () => FilesRowAsync(kit, id, doc: true),
                    _ => CallAsync(async () => await UploadAsync(kit, new EntityReference(Files, id), Doc, "second.txt", "text/plain", Bytes(50, 2))));
            }

            // ---- Review Focus 3: deletes that take files ----
            foreach (var door in Doors)
            {
                var id = New("row");
                var note = New("note");
                await CaseAsync(kit, text, used, door, "Delete of a row with a file, a full image and a note with a body",
                    [new(Files, id), new(Note, note)],
                    async () =>
                    {
                        await FilesRowAsync(kit, id, pic: true, icon: true, doc: true);
                        await NoteAsync(kit, note, new EntityReference(Files, id), Bytes(24, 3));
                    },
                    _ => DeleteAsync(kit, door, Files, id));
            }
            foreach (var door in Doors)
            {
                var account = New("account");
                var note = New("note");
                await CaseAsync(kit, text, used, door, "Delete of an account whose note has a body", [new("account", account), new(Note, note)],
                    async () =>
                    {
                        await kit.Admin.CreateAsync(new Entity("account", account) { ["name"] = "f3 account" });
                        await NoteAsync(kit, note, new EntityReference("account", account), Bytes(24, 4));
                    },
                    _ => DeleteAsync(kit, door, "account", account));
            }
            foreach (var door in Doors)
            {
                var id = New("plain");
                await CaseAsync(kit, text, used, door, "Delete of a row of a table without file or image columns", [new(Plain, id)],
                    () => kit.Admin.CreateAsync(new Entity(Plain, id) { ["new_name"] = "f3 plain" }),
                    _ => DeleteAsync(kit, door, Plain, id));
            }

            // ---- the core boundary (what a plug-in calls) in a transaction rolled back ----
            {
                var created = New("row");
                var cleared = New("row");
                await CaseAsync(kit, text, used, "boundary", "Create with an image and Update clearing the file and replacing the image, in a transaction rolled back",
                    [new(Files, created), new(Files, cleared)],
                    () => FilesRowAsync(kit, cleared, pic: true, doc: true),
                    files => RolledBackAsync(kit, [created, cleared], files, async (core, session) =>
                        "Create: " + await BoundaryAsync(core, session, kit, new CreateRequest { Target = new Entity(Files, created) { ["new_name"] = "f3 row", [Pic] = Image } }) +
                        "Update: " + await BoundaryAsync(core, session, kit, new UpdateRequest { Target = new Entity(Files, cleared) { [Doc] = null, [Pic] = Image } })));
            }
            {
                var id = New("row");
                var note = New("note");
                await CaseAsync(kit, text, used, "boundary", "Delete of a row with a file, a full image and a note with a body, in a transaction rolled back",
                    [new(Files, id), new(Note, note)],
                    async () =>
                    {
                        await FilesRowAsync(kit, id, pic: true, doc: true);
                        await NoteAsync(kit, note, new EntityReference(Files, id), Bytes(24, 6));
                    },
                    files => RolledBackAsync(kit, [id, note], files, async (core, session) =>
                        "Delete: " + await BoundaryAsync(core, session, kit, new DeleteRequest { Target = new EntityReference(Files, id) })));
            }

            // ---- the model handlers: a dropped column, a dropped table ----
            {
                var id = New("row");
                await CaseAsync(kit, text, used, "service", "DeleteAttribute of new_doc", [new(Files, id)],
                    () => FilesRowAsync(kit, id, pic: true, doc: true),
                    _ => CallAsync(() => kit.Admin.ExecuteAsync(new DeleteAttributeRequest { EntityLogicalName = Files, LogicalName = Doc })));
            }
            {
                var id = New("dropped row");
                await CaseAsync(kit, text, used, "service", "DeleteEntity of new_f3drop", [new(Drop, id)],
                    async () =>
                    {
                        if (kit.Store.GetTable(Drop) is not null) await kit.Admin.ExecuteAsync(new DeleteEntityRequest { LogicalName = Drop });
                        await kit.Admin.ExecuteAsync(new CreateEntityRequest { Entity = TestHelpers.Entity(Drop, Drop, "F3 drop"), PrimaryAttribute = NameColumn() });
                        await kit.Admin.ExecuteAsync(new CreateAttributeRequest
                        {
                            EntityName = Drop,
                            Attribute = new FileAttributeMetadata { LogicalName = Doc, SchemaName = Doc, DisplayName = TestHelpers.Label("Document") },
                        });
                        await kit.Admin.CreateAsync(new Entity(Drop, id) { ["new_name"] = "f3 dropped" });
                        await UploadAsync(kit, new EntityReference(Drop, id), Doc, "dropped.txt", "text/plain", Bytes(40, 7));
                    },
                    _ => CallAsync(() => kit.Admin.ExecuteAsync(new DeleteEntityRequest { LogicalName = Drop })));
            }
        }
        finally
        {
            await ForgetAsync(kit, used);
        }

        CoreDump.AssertGolden("rows.txt", kit.Normalize(text.ToString()), Golden);
    }

    // ---- File_bodies_are_todays ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 4 → <c>bodies.txt</c>: the write, replace, rename, clear and read of a note body and of an email attachment body,
    /// invalid base64, a body over <c>maxuploadfilesize</c>, a read over <c>Files:MaxNoteBodyBytesPerRead</c> as the host configures
    /// it, and the send of an email with three attachments, through the organization service.
    /// </summary>
    [Fact]
    public async Task File_bodies_are_todays()
    {
        await using var kit = await StartAsync();
        var text = new StringBuilder("--- bodies ---\n");
        var used = new List<Guid>();
        var next = 200;
        Guid New(string role)
        {
            var id = Fixed(next);
            kit.Name(id, string.Create(CultureInfo.InvariantCulture, $"{role} {next}"));
            next++;
            return id;
        }
        var cap = kit.Services.GetRequiredService<FileStoreOptions>().MaxNoteBodyBytesPerRead;
        // The organization's default (as AnnotationTests and EmailAttachmentTests set it back): a run that stopped while a case had it
        // at 10 bytes leaves no trace.
        const int maxUpload = 5242880;
        await kit.ExecAsync(string.Create(CultureInfo.InvariantCulture, $"UPDATE data.organization SET maxuploadfilesize = {maxUpload}"));
        try
        {
            // ---- the note bodies, on an account ----
            async Task NoteCase(string name, Func<Guid, Guid, Task>? arrange, Func<Guid, Guid, Task<string>> act, Func<Task>? before = null, Func<Task>? after = null)
            {
                var account = New("account");
                var note = New("note");
                await CaseAsync(kit, text, used, "service", name, [new("account", account), new(Note, note)],
                    async () =>
                    {
                        await kit.Admin.CreateAsync(new Entity("account", account) { ["name"] = "f3 account" });
                        if (arrange is not null) await arrange(account, note);
                    },
                    async _ =>
                    {
                        if (before is not null) await before();
                        try
                        {
                            return await act(account, note);
                        }
                        finally
                        {
                            if (after is not null) await after();
                        }
                    });
            }
            static EntityReference Account(Guid id) => new("account", id);
            Task Arranged(Guid account, Guid note) => NoteAsync(kit, note, Account(account), Bytes(24, 1));

            await NoteCase("Create of a note with a body", null, (account, note) => CallAsync(() => kit.Admin.ExecuteAsync(new CreateRequest
            {
                Target = new Entity(Note, note)
                {
                    ["subject"] = "f3 note", ["objectid"] = Account(account), ["filename"] = "plan.txt",
                    [NoteBody] = Convert.ToBase64String(Bytes(24, 1)),
                },
            })));
            await NoteCase("Create of a note with a body, a MIME type and no file name", null, (account, note) => CallAsync(() => kit.Admin.ExecuteAsync(new CreateRequest
            {
                Target = new Entity(Note, note)
                {
                    ["subject"] = "f3 note", ["objectid"] = Account(account), ["mimetype"] = "application/x-f3",
                    [NoteBody] = Convert.ToBase64String(Bytes(24, 2)),
                },
            })));
            await NoteCase("Create of a note with a body and no file name or MIME type", null, (account, note) => CallAsync(() => kit.Admin.ExecuteAsync(new CreateRequest
            {
                Target = new Entity(Note, note)
                {
                    ["subject"] = "f3 note", ["objectid"] = Account(account), [NoteBody] = Convert.ToBase64String(Bytes(24, 3)),
                },
            })));
            await NoteCase("Update replacing the body of a note", Arranged,
                (account, note) => CallAsync(() => kit.Admin.ExecuteAsync(new UpdateRequest { Target = new Entity(Note, note) { [NoteBody] = Convert.ToBase64String(Bytes(30, 2)) } })));
            await NoteCase("Update renaming a note (its file name only)", Arranged,
                (account, note) => CallAsync(() => kit.Admin.ExecuteAsync(new UpdateRequest { Target = new Entity(Note, note) { ["filename"] = "renamed.csv" } })));
            await NoteCase("Update renaming a note (its file name and MIME type)", Arranged,
                (account, note) => CallAsync(() => kit.Admin.ExecuteAsync(new UpdateRequest
                {
                    Target = new Entity(Note, note) { ["filename"] = "renamed.csv", ["mimetype"] = "text/csv" },
                })));
            await NoteCase("Update clearing the body of a note", Arranged,
                (account, note) => CallAsync(() => kit.Admin.ExecuteAsync(new UpdateRequest { Target = new Entity(Note, note) { [NoteBody] = null } })));
            await NoteCase("Retrieve of the body of a note", Arranged,
                (account, note) => CallAsync(() => kit.Admin.ExecuteAsync(new RetrieveRequest
                {
                    Target = new EntityReference(Note, note), ColumnSet = new ColumnSet(NoteBody, "filename", "mimetype", "filesize", "isdocument"),
                })));
            await NoteCase("Create of a note with a body that is not base64", null, (account, note) => CallAsync(() => kit.Admin.ExecuteAsync(new CreateRequest
            {
                Target = new Entity(Note, note) { ["subject"] = "f3 note", ["objectid"] = Account(account), [NoteBody] = "not base64!" },
            })));
            await NoteCase("Create of a note with a body over maxuploadfilesize (10 bytes for the case)", null,
                (account, note) => CallAsync(() => kit.Admin.ExecuteAsync(new CreateRequest
                {
                    Target = new Entity(Note, note)
                    {
                        ["subject"] = "f3 note", ["objectid"] = Account(account), [NoteBody] = Convert.ToBase64String(Bytes(11, 1)),
                    },
                })),
                () => kit.ExecAsync("UPDATE data.organization SET maxuploadfilesize = 10"),
                () => kit.ExecAsync(string.Create(CultureInfo.InvariantCulture, $"UPDATE data.organization SET maxuploadfilesize = {maxUpload}")));
            await NoteCase("Update of a note with a body over maxuploadfilesize (10 bytes for the case)", Arranged,
                (account, note) => CallAsync(() => kit.Admin.ExecuteAsync(new UpdateRequest { Target = new Entity(Note, note) { [NoteBody] = Convert.ToBase64String(Bytes(11, 1)) } })),
                () => kit.ExecAsync("UPDATE data.organization SET maxuploadfilesize = 10"),
                () => kit.ExecAsync(string.Create(CultureInfo.InvariantCulture, $"UPDATE data.organization SET maxuploadfilesize = {maxUpload}")));
            await NoteCase("Retrieve of a note whose body is over Files:MaxNoteBodyBytesPerRead (its size set in SQL)",
                async (account, note) =>
                {
                    await Arranged(account, note);
                    await kit.ExecAsync(string.Create(CultureInfo.InvariantCulture,
                        $"UPDATE data.fileattachment SET filesizeinbytes = {cap + 1} WHERE objectid = '{note:D}'"));
                },
                (account, note) => CallAsync(() => kit.Admin.ExecuteAsync(new RetrieveRequest { Target = new EntityReference(Note, note), ColumnSet = new ColumnSet(NoteBody) })));
            await NoteCase("RetrieveMultiple of the notes of an account, one body over Files:MaxNoteBodyBytesPerRead (its size set in SQL)",
                async (account, note) =>
                {
                    await Arranged(account, note);
                    await kit.ExecAsync(string.Create(CultureInfo.InvariantCulture,
                        $"UPDATE data.fileattachment SET filesizeinbytes = {cap + 1} WHERE objectid = '{note:D}'"));
                },
                (account, note) =>
                {
                    var query = new QueryExpression(Note) { ColumnSet = new ColumnSet("subject", NoteBody) };
                    query.Criteria.AddCondition("objectid", ConditionOperator.Equal, account);
                    return CallAsync(() => kit.Admin.ExecuteAsync(new RetrieveMultipleRequest { Query = query }));
                });

            // ---- the email attachment bodies ----
            async Task AttachmentCase(string name, Func<Guid, Guid, Task>? arrange, Func<Guid, Guid, Task<string>> act, Func<Task>? before = null, Func<Task>? after = null)
            {
                var email = New("email");
                var attachment = New("attachment");
                await CaseAsync(kit, text, used, "service", name, [new("email", email), new(MimeAttachment, attachment)],
                    async () =>
                    {
                        await kit.Admin.CreateAsync(new Entity("email", email) { ["subject"] = "f3 email" });
                        if (arrange is not null) await arrange(email, attachment);
                    },
                    async _ =>
                    {
                        if (before is not null) await before();
                        try
                        {
                            return await act(email, attachment);
                        }
                        finally
                        {
                            if (after is not null) await after();
                        }
                    });
            }
            Task ArrangedAttachment(Guid email, Guid attachment) => AttachmentAsync(kit.Admin, attachment, email, Bytes(24, 1));
            static Entity NewAttachment(Guid email, Guid attachment) => new(MimeAttachment, attachment)
            {
                ["subject"] = "f3 attachment", ["objectid"] = new EntityReference("email", email),
            };

            await AttachmentCase("Create of an attachment with a body", null, (email, attachment) =>
            {
                var target = NewAttachment(email, attachment);
                target["filename"] = "report.txt";
                target[AttachmentBody] = Convert.ToBase64String(Bytes(24, 1));
                return CallAsync(() => kit.Admin.ExecuteAsync(new CreateRequest { Target = target }));
            });
            await AttachmentCase("Create of an attachment with a body, a MIME type and a file name", null, (email, attachment) =>
            {
                var target = NewAttachment(email, attachment);
                target["filename"] = "data.bin";
                target["mimetype"] = "application/x-f3";
                target[AttachmentBody] = Convert.ToBase64String(Bytes(24, 2));
                return CallAsync(() => kit.Admin.ExecuteAsync(new CreateRequest { Target = target }));
            });
            await AttachmentCase("Update replacing the body of an attachment", ArrangedAttachment,
                (email, attachment) => CallAsync(() => kit.Admin.ExecuteAsync(new UpdateRequest
                {
                    Target = new Entity(MimeAttachment, attachment) { [AttachmentBody] = Convert.ToBase64String(Bytes(30, 2)) },
                })));
            await AttachmentCase("Update renaming an attachment (its file name only)", ArrangedAttachment,
                (email, attachment) => CallAsync(() => kit.Admin.ExecuteAsync(new UpdateRequest { Target = new Entity(MimeAttachment, attachment) { ["filename"] = "renamed.csv" } })));
            await AttachmentCase("Update renaming an attachment (its file name and MIME type)", ArrangedAttachment,
                (email, attachment) => CallAsync(() => kit.Admin.ExecuteAsync(new UpdateRequest
                {
                    Target = new Entity(MimeAttachment, attachment) { ["filename"] = "renamed.csv", ["mimetype"] = "text/csv" },
                })));
            await AttachmentCase("Update clearing the body of an attachment", ArrangedAttachment,
                (email, attachment) => CallAsync(() => kit.Admin.ExecuteAsync(new UpdateRequest { Target = new Entity(MimeAttachment, attachment) { [AttachmentBody] = null } })));
            await AttachmentCase("Retrieve of the body of an attachment", ArrangedAttachment,
                (email, attachment) => CallAsync(() => kit.Admin.ExecuteAsync(new RetrieveRequest
                {
                    Target = new EntityReference(MimeAttachment, attachment), ColumnSet = new ColumnSet(AttachmentBody, "filename", "mimetype", "filesize"),
                })));
            await AttachmentCase("Create of an attachment with a body that is not base64", null, (email, attachment) =>
            {
                var target = NewAttachment(email, attachment);
                target["filename"] = "report.txt";
                target[AttachmentBody] = "not base64!";
                return CallAsync(() => kit.Admin.ExecuteAsync(new CreateRequest { Target = target }));
            });
            await AttachmentCase("Create of an attachment with a body over maxuploadfilesize (10 bytes for the case)", null, (email, attachment) =>
                {
                    var target = NewAttachment(email, attachment);
                    target["filename"] = "report.txt";
                    target[AttachmentBody] = Convert.ToBase64String(Bytes(11, 1));
                    return CallAsync(() => kit.Admin.ExecuteAsync(new CreateRequest { Target = target }));
                },
                () => kit.ExecAsync("UPDATE data.organization SET maxuploadfilesize = 10"),
                () => kit.ExecAsync(string.Create(CultureInfo.InvariantCulture, $"UPDATE data.organization SET maxuploadfilesize = {maxUpload}")));
            await AttachmentCase("Retrieve of an attachment whose body is over Files:MaxNoteBodyBytesPerRead (its size set in SQL)",
                async (email, attachment) =>
                {
                    await ArrangedAttachment(email, attachment);
                    await kit.ExecAsync(string.Create(CultureInfo.InvariantCulture,
                        $"UPDATE data.fileattachment SET filesizeinbytes = {cap + 1} WHERE objectid = '{attachment:D}'"));
                },
                (email, attachment) => CallAsync(() => kit.Admin.ExecuteAsync(new RetrieveRequest
                {
                    Target = new EntityReference(MimeAttachment, attachment), ColumnSet = new ColumnSet(AttachmentBody),
                })));

            // ---- the send of an email with three attachments ----
            await SendCaseAsync(kit, text, used, New);
        }
        finally
        {
            try
            {
                await kit.ExecAsync(string.Create(CultureInfo.InvariantCulture, $"UPDATE data.organization SET maxuploadfilesize = {maxUpload}"));
            }
            finally
            {
                await ForgetAsync(kit, used);
            }
        }

        CoreDump.AssertGolden("bodies.txt", kit.Normalize(text.ToString()), Golden);
    }

    // ---- the send ----

    private sealed record SentMail(string Subject, IReadOnlyList<(string Name, string MimeType, byte[] Content)> Attachments);

    /// <summary>A recording mail provider (as <c>EmailSendTests</c>'s): the attachments of each message it is given.</summary>
    private sealed class FakeProvider : IMailProvider
    {
        public List<SentMail> Calls { get; } = [];

        public async Task SendAsync(MimeMessage message, MailProfile profile, MailCredentials credentials, CancellationToken ct)
        {
            var attachments = new List<(string, string, byte[])>();
            foreach (var part in message.Attachments.OfType<MimePart>())
            {
                using var ms = new MemoryStream();
                await part.Content!.DecodeToAsync(ms, ct);
                attachments.Add((part.FileName ?? "", part.ContentType.MimeType, ms.ToArray()));
            }
            Calls.Add(new SentMail(message.Subject ?? "", attachments));
        }

        public Task TestAsync(string address, MailProfile profile, MailCredentials credentials, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>
    /// SendEmail with <c>IssueSend</c> of an email of the sender <c>f3 sender</c> (made once, with its mailbox approved and ready on an
    /// SMTP profile) to a contact, with three attachments (the first one created without a MIME type, the third one's cleared in SQL), then its send job run as the
    /// worker runs it: the attachments of the message sent, in their order, with their MIME types and bodies.
    /// </summary>
    private async Task SendCaseAsync(CoreScenarioKit kit, StringBuilder text, List<Guid> used, Func<string, Guid> @new)
    {
        var sender = Fixed(290);
        var senderObject = Fixed(291);
        var profile = Fixed(292);
        var contact = Fixed(293);
        kit.Name(sender, "sender");
        kit.Name(senderObject, "sender aad");
        kit.Name(profile, "profile");
        kit.Name(contact, "contact");
        if (await kit.ScalarAsync($"SELECT systemuserid FROM data.systemuser WHERE systemuserid = '{sender:D}'") is null)
        {
            await kit.Admin.CreateAsync(new Entity("systemuser", sender)
            {
                ["fullname"] = "f3 sender", ["domainname"] = "f3.sender@example.com", ["azureactivedirectoryobjectid"] = senderObject,
                ["internalemailaddress"] = "f3.sender@example.com",
                ["businessunitid"] = new EntityReference("businessunit", await RootBusinessUnitAsync(fx)),
            });
            await AssignRoleAsync(fx, sender, StandardRoles.BasicUser);
            await GrantAsync(fx, sender, team: false, ("prvCreateActivity", DepthMask.Basic), ("prvReadActivity", DepthMask.Basic),
                ("prvWriteActivity", DepthMask.Basic), ("prvReadContact", DepthMask.Global));
        }
        if (await kit.ScalarAsync($"SELECT emailserverprofileid FROM data.emailserverprofile WHERE emailserverprofileid = '{profile:D}'") is null)
            await kit.Admin.CreateAsync(new Entity("emailserverprofile", profile)
            {
                ["name"] = "f3 relay", ["servertype"] = new OptionSetValue(4), ["outgoingserverlocation"] = "smtp.example.com",
                ["outgoingportnumber"] = 587, ["outgoingusessl"] = false, ["outgoingauthenticationprotocol"] = new OptionSetValue(3),
                ["outgoingcredentialretrieval"] = new OptionSetValue(1), ["outgoingusername"] = "relay@example.com", ["outgoingpassword"] = "f3-relay",
            });
        if (await kit.ScalarAsync($"SELECT contactid FROM data.contact WHERE contactid = '{contact:D}'") is null)
            await kit.Admin.CreateAsync(new Entity("contact", contact) { ["firstname"] = "Grace", ["lastname"] = "F3", ["emailaddress1"] = "grace.f3@example.com" });
        await kit.Admin.UpdateAsync(new Entity("systemuser", sender) { ["emailrouteraccessapproval"] = new OptionSetValue(1) });
        var mailbox = (await kit.Admin.RetrieveAsync("systemuser", sender, new ColumnSet("defaultmailbox"))).GetAttributeValue<EntityReference>("defaultmailbox").Id;
        await kit.Admin.UpdateAsync(new Entity("mailbox", mailbox)
        {
            ["emailserverprofile"] = new EntityReference("emailserverprofile", profile), ["outgoingemaildeliverymethod"] = new OptionSetValue(2),
            ["enabledforoutgoingemail"] = true,
        });
        await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.mailbox SET outgoingemailstatus = 1 WHERE mailboxid = @id", ("@id", mailbox));
        var service = ServiceFor(fx, senderObject);

        var email = @new("email");
        var first = @new("attachment");
        var second = @new("attachment");
        var third = @new("attachment");
        await CaseAsync(kit, text, used, "service", "SendEmail of an email with three attachments (the third one's MIME type cleared in SQL), its send job run",
            [new("email", email), new(MimeAttachment, first), new(MimeAttachment, second), new(MimeAttachment, third)],
            async () =>
            {
                await service.CreateAsync(new Entity("email", email)
                {
                    ["subject"] = "f3 send", ["description"] = "<p>Hi</p>",
                    ["to"] = new EntityCollection([new Entity("activityparty") { ["partyid"] = new EntityReference("contact", contact) }]),
                });
                await AttachmentAsync(service, first, email, Encoding.UTF8.GetBytes("zeta body"), "zeta.txt");
                await AttachmentAsync(service, second, email, Encoding.UTF8.GetBytes("alpha body"), "alpha.bin", "application/x-f3");
                await AttachmentAsync(service, third, email, Encoding.UTF8.GetBytes("gamma,body"), "gamma.csv", "text/plain");
                await kit.ExecAsync($"UPDATE data.{MimeAttachment} SET mimetype = NULL WHERE {kit.Store.GetTable(MimeAttachment)!.PrimaryIdAttribute} = '{third:D}'");
            },
            async _ =>
            {
                var response = await CallAsync(() => service.ExecuteAsync(new SendEmailRequest { EmailId = email, IssueSend = true }));
                var job = (await TestSql.RowsAsync(kit.ConnectionString,
                    "SELECT asyncoperationid, ownerid, owningbusinessunit, data FROM data.asyncoperation WHERE regardingobjectid = @id " +
                    $"AND operationtype = {AsyncOperationQueue.EmailSend} ORDER BY createdon", ("@id", email))).Last();
                var fake = new FakeProvider();
                using (var scope = kit.Services.CreateScope())
                {
                    var run = new AsyncOperationRun((Guid)job[0]!, new Caller((Guid)job[1]!, (Guid)job[2]!), (Guid)job[1]!, job[3] as string);
                    await new EmailSendJob(kit.Services.GetRequiredService<IDbConnectionFactory>(), scope.ServiceProvider.GetRequiredService<CoreOperations>(),
                            new MailProviders(fake, fake), kit.Services.GetRequiredService<FileColumnService>(), kit.Services.GetRequiredService<SecurityGuard>())
                        .RunAsync(run, default);
                    response += string.Create(CultureInfo.InvariantCulture, $"send job suspended: {run.Suspension is not null}\n");
                }
                response += string.Create(CultureInfo.InvariantCulture, $"messages sent: {fake.Calls.Count}\n");
                foreach (var call in fake.Calls)
                {
                    response += string.Create(CultureInfo.InvariantCulture, $"  subject {CoreDump.Quote(call.Subject)}, attachments: {call.Attachments.Count}\n");
                    foreach (var (name, mimeType, content) in call.Attachments)
                        response += string.Create(CultureInfo.InvariantCulture, $"    {CoreDump.Quote(name)} {mimeType} {Hash(content)}\n");
                }
                return response;
            });
    }

    // ---- File_messages_are_todays -------------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 5 → <c>messages.txt</c>: CommitFileBlocksUpload of a file and of an image (full image kept and not kept), DeleteFile of
    /// a file, of a full image, of a note body and of an unknown id, InitializeFileBlocksDownload of an empty image and of an image without
    /// its full image, through the organization service.
    /// </summary>
    [Fact]
    public async Task File_messages_are_todays()
    {
        await using var kit = await StartAsync();
        var text = new StringBuilder("--- messages ---\n");
        var used = new List<Guid>();
        var next = 300;
        Guid New(string role)
        {
            var id = Fixed(next);
            kit.Name(id, string.Create(CultureInfo.InvariantCulture, $"{role} {next}"));
            next++;
            return id;
        }
        kit.Name(CoreScenarioKit.UnknownId, "unknown");
        try
        {
            async Task RowCase(string name, Func<Guid, Task> arrange, Func<Guid, Task<string>> act)
            {
                var id = New("row");
                await CaseAsync(kit, text, used, "service", name, [new(Files, id)], () => arrange(id), _ => act(id));
            }
            Task<string> Commit(Guid id, string column, string fileName, string mimeType, byte[] bytes) =>
                CallAsync(async () => await UploadAsync(kit, new EntityReference(Files, id), column, fileName, mimeType, bytes));
            async Task<Guid> FileOf(Guid id, string column) =>
                (Guid)(await kit.ScalarAsync($"SELECT {column} FROM data.{Files} WHERE {Files}id = '{id:D}'"))!;

            await RowCase("CommitFileBlocksUpload of a file", id => FilesRowAsync(kit, id),
                id => Commit(id, Doc, "report.pdf", "application/pdf", CoreScenarioKit.FileBytes));
            await RowCase("UploadBlock of a file over MaxSizeInKB (the session ended)", id => FilesRowAsync(kit, id),
                id => CallAsync(async () =>
                {
                    var token = ((InitializeFileBlocksUploadResponse)await kit.Admin.ExecuteAsync(new InitializeFileBlocksUploadRequest
                    {
                        Target = new EntityReference(Files, id), FileAttributeName = Doc, FileName = "big.bin",
                    })).FileContinuationToken;
                    return await kit.Admin.ExecuteAsync(new UploadBlockRequest { FileContinuationToken = token, BlockId = CoreScenarioKit.BlockId, BlockData = Bytes(1025, 1) });
                }));
            await RowCase("CommitFileBlocksUpload of an image (full image kept)", id => FilesRowAsync(kit, id),
                id => Commit(id, Pic, "photo.png", "image/png", Image));
            await RowCase("CommitFileBlocksUpload of an image over a previous image", id => FilesRowAsync(kit, id, pic: true),
                id => Commit(id, Pic, "photo.png", "image/png", Image));
            await RowCase("CommitFileBlocksUpload of an image (full image not kept)", id => FilesRowAsync(kit, id),
                id => Commit(id, Icon, "icon.png", "image/png", Image));
            await RowCase("CommitFileBlocksUpload of bytes that are no image in an image column", id => FilesRowAsync(kit, id),
                id => Commit(id, Pic, "photo.png", "image/png", NotImage));
            await RowCase("DeleteFile of a file", id => FilesRowAsync(kit, id, doc: true),
                async id =>
                {
                    var file = await FileOf(id, Doc);
                    return await CallAsync(() => kit.Admin.ExecuteAsync(new DeleteFileRequest { FileId = file }));
                });
            await RowCase("DeleteFile of a full image", id => FilesRowAsync(kit, id, pic: true),
                async id =>
                {
                    var file = await FileOf(id, Pic + "id");
                    return await CallAsync(() => kit.Admin.ExecuteAsync(new DeleteFileRequest { FileId = file }));
                });
            await RowCase("DeleteFile of the id of an image without its full image", id => FilesRowAsync(kit, id, icon: true),
                async id =>
                {
                    var file = await FileOf(id, Icon + "id");
                    return await CallAsync(() => kit.Admin.ExecuteAsync(new DeleteFileRequest { FileId = file }));
                });
            {
                var account = New("account");
                var note = New("note");
                await CaseAsync(kit, text, used, "service", "DeleteFile of a note body", [new("account", account), new(Note, note)],
                    async () =>
                    {
                        await kit.Admin.CreateAsync(new Entity("account", account) { ["name"] = "f3 account" });
                        await NoteAsync(kit, note, new EntityReference("account", account), Bytes(24, 1));
                    },
                    async _ =>
                    {
                        var file = (Guid)(await kit.ScalarAsync($"SELECT fileattachmentid FROM data.fileattachment WHERE objectid = '{note:D}'"))!;
                        return await CallAsync(() => kit.Admin.ExecuteAsync(new DeleteFileRequest { FileId = file }));
                    });
            }
            {
                var email = New("email");
                var attachment = New("attachment");
                await CaseAsync(kit, text, used, "service", "DeleteFile of an attachment body", [new("email", email), new(MimeAttachment, attachment)],
                    async () =>
                    {
                        await kit.Admin.CreateAsync(new Entity("email", email) { ["subject"] = "f3 email" });
                        await AttachmentAsync(kit.Admin, attachment, email, Bytes(24, 1));
                    },
                    async _ =>
                    {
                        var file = (Guid)(await kit.ScalarAsync($"SELECT fileattachmentid FROM data.fileattachment WHERE objectid = '{attachment:D}'"))!;
                        return await CallAsync(() => kit.Admin.ExecuteAsync(new DeleteFileRequest { FileId = file }));
                    });
            }
            await RowCase("DeleteFile of an unknown id", id => FilesRowAsync(kit, id, doc: true),
                _ => CallAsync(() => kit.Admin.ExecuteAsync(new DeleteFileRequest { FileId = CoreScenarioKit.UnknownId })));
            await RowCase("InitializeFileBlocksDownload of an empty image", id => FilesRowAsync(kit, id),
                id => CallAsync(() => kit.Admin.ExecuteAsync(new InitializeFileBlocksDownloadRequest { Target = new EntityReference(Files, id), FileAttributeName = Pic })));
            await RowCase("InitializeFileBlocksDownload of an image without its full image", id => FilesRowAsync(kit, id, icon: true),
                id => CallAsync(() => kit.Admin.ExecuteAsync(new InitializeFileBlocksDownloadRequest { Target = new EntityReference(Files, id), FileAttributeName = Icon })));
            await RowCase("InitializeFileBlocksDownload of a full image", id => FilesRowAsync(kit, id, pic: true),
                async id =>
                {
                    var answer = await CallAsync(() => kit.Admin.ExecuteAsync(new InitializeFileBlocksDownloadRequest
                    {
                        Target = new EntityReference(Files, id), FileAttributeName = Pic,
                    }));
                    // The continuation token changes with every call.
                    return string.Join('\n', answer.Split('\n').Where(l => !l.Contains("FileContinuationToken", StringComparison.Ordinal)));
                });
        }
        finally
        {
            await ForgetAsync(kit, used);
        }

        CoreDump.AssertGolden("messages.txt", kit.Normalize(text.ToString()), Golden);
    }

    // ---- S.2f3, Task 2: the bodies on the model -----------------------------------------------------------------------------

    /// <summary>The note and attachment bodies read the model (S.2f3 Task 2, Decision 2): no SDK type, view or conversion left.</summary>
    [Fact]
    public void Bodies_are_sdk_free() =>
        AuditWriteProbeTests.ShouldBeSdkFree("src/Xrmd.Files/AnnotationBodies.cs", "src/Xrmd.Files/AttachmentBodies.cs");

    /// <summary>
    /// Review Focus 4, S.2f3 Task 2: a note body and an attachment body written, read, renamed and cleared through the body classes of
    /// the host's <see cref="FileColumnService"/>, in a transaction rolled back after, give the <c>fileattachment</c> rows
    /// <c>bodies.txt</c> pins for the same cases (the expected values are literals from it, and each is checked to be there). The
    /// ids 294 (the note) and 295 (the attachment) have no parent note or attachment row: the body classes write and read the
    /// <c>fileattachment</c> rows of an id only.
    /// </summary>
    [Fact]
    public async Task Bodies_read_the_model()
    {
        await using var kit = await StartAsync();
        var golden = await File.ReadAllTextAsync(Path.Combine(ElasticEdgeProbeTests.RepositoryRoot(), "tests", "fixtures", Golden, "bodies.txt"));
        var files = kit.Services.GetRequiredService<FileColumnService>();
        var cap = kit.Services.GetRequiredService<FileStoreOptions>().MaxNoteBodyBytesPerRead;
        var note = Fixed(294);
        var attachment = Fixed(295);
        var body = Bytes(24, 1);
        var written = new List<Guid>();
        cap.Should().BeGreaterThan(24, "the reads below are under the host's cap");

        await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var s = new DataSession(conn, tx);
            try
            {
                // The note body: written, read, renamed (file name and MIME type), cleared.
                var noteBody = await files.Annotations.WriteAsync(s, note, Convert.ToBase64String(body), "plan.txt", null, 5242880, default);
                written.Add(noteBody.FileAttachmentId);
                (noteBody.Size, noteBody.MimeType).Should().Be((24L, "text/plain"));
                await RowShouldBe(s, note, golden, """
                    filename: String:"plan.txt"
                    filesizeinbytes: Int64:24
                    mimetype: String:"text/plain"
                    objectidtype: Int32:5
                    objecttypecode: String:"annotation"
                    regardingfieldname: String:"documentbody"
                    statecode: Int32:0
                    statuscode: Int32:1
                    """);
                (await files.Annotations.ReadAsync(s, note, default)).Should().Be(Convert.ToBase64String(body));
                await files.Annotations.DescribeAsync(s, note, "renamed.csv", "text/csv", default);
                await RowShouldBe(s, note, golden, """
                    filename: String:"renamed.csv"
                    filesizeinbytes: Int64:24
                    mimetype: String:"text/csv"
                    objectidtype: Int32:5
                    objecttypecode: String:"annotation"
                    regardingfieldname: String:"documentbody"
                    statecode: Int32:0
                    statuscode: Int32:1
                    """);
                await files.Annotations.ClearAsync(s, note, default);
                await RowShouldBe(s, note, golden, "");
                (await files.Annotations.ReadAsync(s, note, default)).Should().BeNull();

                // The attachment body: written, read, renamed (file name and MIME type), cleared.
                var attachmentBody = await files.Attachments.WriteAsync(s, attachment, Convert.ToBase64String(body), "report.txt", null, 5242880, default);
                written.Add(attachmentBody.FileAttachmentId);
                (attachmentBody.Size, attachmentBody.MimeType).Should().Be((24L, "text/plain"));
                await RowShouldBe(s, attachment, golden, """
                    filename: String:"report.txt"
                    filesizeinbytes: Int64:24
                    mimetype: String:"text/plain"
                    objectidtype: Int32:1001
                    objecttypecode: String:"activitymimeattachment"
                    regardingfieldname: String:"body"
                    statecode: Int32:0
                    statuscode: Int32:1
                    """);
                (await files.Attachments.ReadAsync(s, [attachment], default)).Should().Equal(
                    new Dictionary<Guid, string> { [attachment] = Convert.ToBase64String(body) });
                await files.Attachments.DescribeAsync(s, attachment, "renamed.csv", "text/csv", default);
                await RowShouldBe(s, attachment, golden, """
                    filename: String:"renamed.csv"
                    filesizeinbytes: Int64:24
                    mimetype: String:"text/csv"
                    objectidtype: Int32:1001
                    objecttypecode: String:"activitymimeattachment"
                    regardingfieldname: String:"body"
                    statecode: Int32:0
                    statuscode: Int32:1
                    """);
                await files.Attachments.ClearAsync(s, attachment, default);
                await RowShouldBe(s, attachment, golden, "");
                (await files.Attachments.ReadAsync(s, [attachment], default)).Should().BeEmpty();
            }
            finally
            {
                await tx.RollbackAsync();
                s.RolledBack();
            }
        }

        // The rollback took the rows; the blobs written go with it (deleted by the background queue).
        await fx.DrainFileDeletionsAsync();
        foreach (var file in written) (await Blobs(kit).GetLengthAsync(Key(kit, file), default)).Should().BeNull();
        Convert.ToInt32(await kit.ScalarAsync($"SELECT COUNT(*) FROM data.fileattachment WHERE objectid IN ({InList([note, attachment])})"), CultureInfo.InvariantCulture)
            .Should().Be(0);
    }

    // ---- S.2f3, Task 3: the file rows on the model --------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 1, S.2f3 Task 3 (replaces the two <c>ApplyImages</c> bridge facts of <see cref="CoreSdkBridgeTests"/>):
    /// <see cref="FileColumnService.ApplyImagesAsync"/> on the model leaves a row that writes no image column as it is, clears a
    /// cleared image's id in place, and refuses a non-primary image on Create with the text <c>rows.txt</c> pins.
    /// </summary>
    [Fact]
    public async Task Image_helper_runs_on_the_model()
    {
        await using var kit = await StartAsync();
        await new RowKit(kit).EnsureTablesAsync();
        var files = kit.Services.GetRequiredService<FileColumnService>();
        var image = kit.Store.GetTable(RowKit.ImageTable)!;

        var plain = new ModelRecord(RowKit.ImageTable) { ["new_name"] = "f3" };
        await files.ApplyImagesAsync(null!, image, CoreScenarioKit.UnknownId, plain, true, default);
        plain.Attributes.Keys.Should().Equal("new_name");

        var cleared = new ModelRecord(RowKit.ImageTable) { ["new_pic"] = null };
        await files.ApplyImagesAsync(null!, image, CoreScenarioKit.UnknownId, cleared, true, default);
        cleared.Contains("new_pic" + Xrmd.Metadata.FileColumns.ImageIdSuffix).Should().BeTrue("a cleared image clears its id");
        cleared["new_pic" + Xrmd.Metadata.FileColumns.ImageIdSuffix].Should().BeNull();

        const string nonPrimary = "Only the primary image column can be set on create; set new_icon of new_f3files with an update.";
        (await GoldenAsync("rows.txt")).Should().Contain($"0x80090487 400 \"{nonPrimary}\"");
        var icon = new ModelRecord(Files) { [Icon] = Image };
        var act = () => files.ApplyImagesAsync(null!, kit.Store.GetTable(Files)!, CoreScenarioKit.UnknownId, icon, true, default);
        (await act.Should().ThrowAsync<Xrmd.Core.Errors.XrmdFaultException>()).Which.Message.Should().Be(nonPrimary);
    }

    /// <summary>
    /// Review Focus 2, S.2f3 Task 3 (replaces the two <c>ApplyFilesOnUpdate</c> bridge facts of <see cref="CoreSdkBridgeTests"/>):
    /// <see cref="FileColumnService.ApplyOnUpdateAsync"/> on the model leaves a row with no commit and no cleared file as it is, and
    /// writes a commit's file id and name into the row; <see cref="FileColumnService.PendingCommit"/> finds no commit outside one.
    /// </summary>
    [Fact]
    public async Task File_helper_runs_on_the_model()
    {
        await using var kit = await StartAsync();
        var files = kit.Services.GetRequiredService<FileColumnService>();
        var table = kit.Store.GetTable(Files)!;
        var id = CoreScenarioKit.UnknownId;

        var untouched = new ModelRecord(Files) { ["new_name"] = "f3" };
        await files.ApplyOnUpdateAsync(null!, table, id, untouched, null, default);
        untouched.Attributes.Keys.Should().Equal("new_name");

        await using var session = await CoreSdkBridgeTests.Session.OpenAsync(kit.ConnectionString);
        var fileId = Guid.NewGuid();
        var committed = new ModelRecord(Files) { ["new_name"] = "f3" };
        await files.ApplyOnUpdateAsync(session.S, table, id, committed, new FileCommitGrant(Files, id, Doc, fileId, "f3.txt"), default);
        committed[Doc].Should().Be(fileId, "the commit's column gets its file id");
        committed[Doc + "_name"].Should().Be("f3.txt", "and its _name the commit's file name");
        files.PendingCommit(session.S, Files, id).Should().BeNull("no commit is running in the session");
    }

    /// <summary>
    /// Review Focus 3, S.2f3 Task 3 (Decision 5): no row of the core crosses a bridge any more. <c>CoreSdkBridges</c> keeps no
    /// file member and no crossing machinery; the row members of <see cref="FileColumnService"/> (one overload each) take no SDK
    /// type; the three goldens are the bytes Task 1 wrote.
    /// </summary>
    [Fact]
    public async Task File_rows_cross_no_bridge()
    {
        const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance;
        // The bridge type is gone: its last member moved to the serializer (S.2i2b, Decision 3).
        var bridges = typeof(Xrmd.Core.CoreOperations).Assembly.GetType("Xrmd.Core.CoreSdkBridges");
        bridges.Should().BeNull("the bridges went with S.2i2b");
        (bridges?.GetMembers(all) ?? []).Select(m => m.Name).Should().NotContain(
            ["ApplyImagesAsync", "ApplyFilesOnUpdateAsync", "DeleteRecordFilesAsync", "PendingFileCommit", "CrossAsync", "Crossings", "Count",
             "_crossings"]);
        foreach (var name in new[] { "PendingCommit", "ApplyOnUpdateAsync", "ApplyImagesAsync", "DeleteRecordFilesAsync", "OnAttributeDeletingAsync" })
        {
            var overloads = typeof(FileColumnService).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                .Where(m => m.Name == name).ToList();
            overloads.Should().ContainSingle($"{name} has one overload");
            overloads[0].GetParameters().Select(p => p.ParameterType.Assembly.GetName().Name!)
                .Should().NotContain(a => a.StartsWith("Microsoft.Xrm", StringComparison.Ordinal), $"{name} takes no SDK type");
        }
        // The SHA-256 of each golden as Task 1 wrote it (c0faf90d, fixed in 0c3c365e), not rewritten by this plan.
        // They change only when a later plan rules a golden change, in the same commit; the golden tests show the diff.
        foreach (var (file, sha) in new[]
                 {
                     ("rows.txt", "57b0b03d642209e2e0184503557020262459b50f2b404851ed950c571c966078"),
                     ("bodies.txt", "0a1277584b7ba322193c6bdcb5c981407db7b4da249b2de79a4421d9a14be954"),
                     ("messages.txt", "a05f1640701be758533fdfcf78fb7c3b6a9f41597decd415cfffe1f51ba469f8"),
                 })
            Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(GoldenPath(file)))).Should().Be(sha, $"{file} is unchanged");
    }

    /// <summary>The core's Create, Update and Delete call the file row members directly, on the model (S.2f3 Task 3, Decision 3).</summary>
    [Fact]
    public void Row_call_sites_are_sdk_free()
    {
        string[] core = ["src/Xrmd.Core/CoreOperations.Create.cs", "src/Xrmd.Core/CoreOperations.Update.cs", "src/Xrmd.Core/CoreOperations.Delete.cs"];
        AuditWriteProbeTests.ShouldBeSdkFree([.. core, "src/Xrmd.Files/AnnotationBodies.cs", "src/Xrmd.Files/AttachmentBodies.cs"]);
        foreach (var file in core)
            File.ReadAllText(Path.Combine(ElasticEdgeProbeTests.RepositoryRoot(), file)).Should().NotContain("CoreSdkBridges.", $"{file} calls no bridge");
    }

    private static string GoldenPath(string file) => Path.Combine(ElasticEdgeProbeTests.RepositoryRoot(), "tests", "fixtures", Golden, file);

    private static Task<string> GoldenAsync(string file) => File.ReadAllTextAsync(GoldenPath(file));

    /// <summary>
    /// The <c>fileattachment</c> row of <paramref name="id"/> in <paramref name="s"/>'s transaction (the columns a body sets, in a
    /// <c>bodies.txt</c> dump's format) is <paramref name="expected"/> (empty for no row), and each of its lines is in <paramref name="golden"/>.
    /// </summary>
    private static async Task RowShouldBe(DataSession s, Guid id, string golden, string expected)
    {
        string[] columns = ["filename", "filesizeinbytes", "mimetype", "objectidtype", "objecttypecode", "regardingfieldname", "statecode", "statuscode"];
        var lines = new List<string>();
        await using (var cmd = s.Command($"SELECT {string.Join(", ", columns)} FROM data.fileattachment WHERE objectid = @id"))
        {
            cmd.AddParameter("@id", DbType.Guid, id);
            await using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                for (var i = 0; i < columns.Length; i++)
                    lines.Add(columns[i] + ": " + Value(columns[i], rd.IsDBNull(i) ? null : rd.GetValue(i)));
        }
        string.Join('\n', lines).Should().Be(expected.ReplaceLineEndings("\n"));
        foreach (var line in lines) golden.Should().Contain("        " + line + "\n", "the value is the one bodies.txt pins");
    }
}
