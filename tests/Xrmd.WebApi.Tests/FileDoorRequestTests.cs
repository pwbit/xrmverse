using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions.Sdk;
using Xrmd.Files;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// S.2f6c2, Decision 5: the model request each builder of <c>FileEndpoints</c> and <c>FileDownloads</c> sends through the organization
/// service's model door is the model twin of the SDK request the routes built before (<see cref="SdkMessages.ToModel(OrganizationRequest)"/>
/// of that typed request, built with the same initializers and, for the property read and the delete, the same <c>partitionId</c>):
/// the same name, the same parameters in the same order, equal values. The builders are internal, so they are called by reflection.
/// </summary>
public class FileDoorRequestTests
{
    private const string Table = "new_f4files";
    private const string FileColumn = "new_doc";
    private const string ImageColumn = "new_pic";
    private const string Partition = "f6c2-partition";
    private static readonly Guid Row = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c22001");

    private static MethodInfo Builder(string type, string name, params Type[] signature) =>
        (typeof(ODataJson).Assembly.GetType("Xrmd.WebApi." + type) ?? throw new InvalidOperationException($"Xrmd.WebApi.{type} not found"))
        .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static, null, signature, null)
        ?? throw new InvalidOperationException($"{type}.{name} not found");

    private static readonly MethodInfo InitializeUpload =
        Builder("FileEndpoints", "ToInitializeUpload", typeof(RecordReference), typeof(string), typeof(string));
    private static readonly MethodInfo UploadBlock = Builder("FileEndpoints", "ToUploadBlock", typeof(string), typeof(string), typeof(byte[]));
    private static readonly MethodInfo Commit =
        Builder("FileEndpoints", "ToCommit", typeof(string), typeof(string[]), typeof(string), typeof(string));
    private static readonly MethodInfo RetrieveColumn =
        Builder("FileEndpoints", "ToRetrieveColumn", typeof(RecordReference), typeof(string), typeof(string));
    private static readonly MethodInfo ClearColumn =
        Builder("FileEndpoints", "ToClearColumn", typeof(RecordReference), typeof(string), typeof(string));
    private static readonly MethodInfo InitializeDownload =
        Builder("FileDownloads", "ToInitializeDownload", typeof(RecordReference), typeof(string));
    private static readonly MethodInfo DownloadBlock = Builder("FileDownloads", "ToDownloadBlock", typeof(string), typeof(long), typeof(long));
    private static readonly MethodInfo RetrieveThumbnail =
        Builder("FileDownloads", "ToRetrieveThumbnail", typeof(RecordReference), typeof(string));

    private static Request Invoke(MethodInfo method, params object?[] arguments)
    {
        try
        {
            return (Request)method.Invoke(null, arguments)!;
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    private static RecordReference Target(string table = Table) => new() { LogicalName = table, Id = Row };

    /// <summary>One input of one builder: the builder call, and today's typed request built as the route built it.</summary>
    private sealed record Case(string Label, Func<Request> Build, OrganizationRequest Today);

    private static byte[] Bytes(int length) => [.. Enumerable.Range(0, length).Select(i => (byte)(i * 11 + 1))];

    /// <summary>Today's request with <c>partitionId</c> set when the row is stored with a partition (the parameter the route's request carries then).</summary>
    private static OrganizationRequest InPartition(OrganizationRequest request, string? partition)
    {
        if (partition is not null) request["partitionId"] = partition;
        return request;
    }

    private static IEnumerable<Case> Cases()
    {
        var columns = new[] { FileColumn, ImageColumn };
        var names = new[] { "notes.txt", "photo.png", "résumé-東京.pdf", "" };
        const string Token = "f6c2-token";

        foreach (var column in columns)
            foreach (var name in names)
                yield return new($"InitializeFileBlocksUpload {column} '{name}'", () => Invoke(InitializeUpload, Target(), column, name),
                    new InitializeFileBlocksUploadRequest { Target = new EntityReference(Table, Row), FileAttributeName = column, FileName = name });

        foreach (var length in new[] { 0, 1, FileColumnService.MaxBlockSize })
            foreach (var id in new[] { Convert.ToBase64String(BitConverter.GetBytes(0L)), "AAAAAAAAAAA=-chunk" })
            {
                var data = Bytes(length);
                yield return new($"UploadBlock {length} bytes, block '{id}'", () => Invoke(UploadBlock, Token, id, data.ToArray()),
                    new UploadBlockRequest { FileContinuationToken = Token, BlockId = id, BlockData = data.ToArray() });
            }

        var one = new[] { Convert.ToBase64String(BitConverter.GetBytes(0L)) };
        var three = Enumerable.Range(0, 3).Select(i => Convert.ToBase64String(BitConverter.GetBytes((long)i))).ToArray();
        foreach (var blocks in new[] { one, three, [] })
            foreach (var name in names)
                foreach (var mimeType in new[] { "text/plain", "application/octet-stream" })
                    yield return new($"CommitFileBlocksUpload {blocks.Length} blocks '{name}' {mimeType}",
                        () => Invoke(Commit, Token, blocks.ToArray(), name, mimeType),
                        new CommitFileBlocksUploadRequest { FileContinuationToken = Token, BlockList = [.. blocks], FileName = name, MimeType = mimeType });

        foreach (var column in columns)
            foreach (var partition in new[] { null, Partition })
            {
                yield return new($"Retrieve {column} partition {partition ?? "none"}", () => Invoke(RetrieveColumn, Target(), column, partition),
                    InPartition(new RetrieveRequest { Target = new EntityReference(Table, Row), ColumnSet = new ColumnSet(column) }, partition));
                yield return new($"Update {column} partition {partition ?? "none"}", () => Invoke(ClearColumn, Target(), column, partition),
                    InPartition(new UpdateRequest { Target = new Entity(Table, Row) { [column] = null } }, partition));
            }

        foreach (var column in columns)
        {
            yield return new($"InitializeFileBlocksDownload {column}", () => Invoke(InitializeDownload, Target(), column),
                new InitializeFileBlocksDownloadRequest { Target = new EntityReference(Table, Row), FileAttributeName = column });
            yield return new($"Retrieve (thumbnail) {column}", () => Invoke(RetrieveThumbnail, Target(), column),
                new RetrieveRequest { Target = new EntityReference(Table, Row), ColumnSet = new ColumnSet(column) });
        }

        foreach (var offset in new long[] { 0, 1, FileColumnService.MaxBlockSize, 5_000_000_000 })
            foreach (var length in new long[] { 0, 1, FileColumnService.MaxBlockSize, FileColumnService.MaxBlockSize + 1L })
                yield return new($"DownloadBlock {offset} {length}", () => Invoke(DownloadBlock, Token, offset, length),
                    new DownloadBlockRequest { FileContinuationToken = Token, Offset = offset, BlockLength = length });
    }

    /// <summary>
    /// For each builder and each input (a file and an image column; block data of 0, 1 and 4 MB; one and three block ids; a non-ASCII
    /// file name; an offset and a length of 0 and past 4 MB; a partition and none), the builder's request has the name of today's typed
    /// request, the keys of its model twin in the same order and equal values (<see cref="RecordReference"/> by logical name and id,
    /// <see cref="Record"/> by logical name, id and columns, <see cref="ColumnSelection"/> by its columns, arrays by their items).
    /// </summary>
    [Fact]
    public void Requests_are_the_model_twins_of_todays()
    {
        var cases = Cases().ToList();
        cases.Select(c => c.Today.RequestName).Distinct().Should().BeEquivalentTo(
        [
            "InitializeFileBlocksUpload", "UploadBlock", "CommitFileBlocksUpload", "Retrieve", "Update", "InitializeFileBlocksDownload",
            "DownloadBlock",
        ]);
        cases.Should().HaveCountGreaterThan(60);

        using var scope = new AssertionScope();
        foreach (var c in cases)
        {
            var expected = c.Today.ToModel();
            var actual = c.Build();
            actual.Name.Should().Be(c.Today.RequestName, c.Label).And.Be(expected.Name, c.Label);
            actual.Parameters.Keys.Should().Equal(expected.Parameters.Keys, c.Label);
            foreach (var (key, value) in expected.Parameters)
                if (actual.Parameters.TryGetValue(key, out var given))
                    Text(given).Should().Be(Text(value), $"{c.Label}: {key}");
        }
    }

    /// <summary>The thumbnail's request names a reference of its own, never the caller's (as the SDK member's request did).</summary>
    [Fact]
    public void Thumbnail_request_names_a_reference_of_its_own()
    {
        var target = Target();
        var request = Invoke(RetrieveThumbnail, target, ImageColumn);
        request.Parameters["Target"].Should().NotBeSameAs(target);
    }

    /// <summary>A value as compared: its type, then the members Decision 5 names.</summary>
    private static string Text(object? value) => value switch
    {
        null => "null",
        RecordReference r => $"RecordReference {r.LogicalName} {r.Id}",
        Record r => $"Record {r.LogicalName} {r.Id} {{" + string.Join("; ", r.Attributes.Select(a => $"{a.Key}={Text(a.Value)}")) + "}",
        ColumnSelection s => $"ColumnSelection {s.AllColumns} [{string.Join(", ", s.Columns)}] {s.Expressions.Count}",
        byte[] b => $"Byte[] {b.Length} {Convert.ToHexString(SHA256.HashData(b))}",
        string[] a => "String[] [" + string.Join(", ", a.Select(s => $"'{s}'")) + "]",
        long l => $"Int64 {l}",
        string s => $"String '{s}'",
        _ => $"{value.GetType().FullName} {value}",
    };
}
