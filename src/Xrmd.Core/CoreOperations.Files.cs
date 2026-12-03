using System.Globalization;
using Xrmd.Abstractions;
using Xrmd.Core.Elastic;
using Xrmd.Core.Errors;
using Xrmd.Files;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Pipeline;

namespace Xrmd.Core;

/// <summary>
/// S.2f4 (Decision 3): the six file messages on the model request. InitializeFileBlocksUpload, UploadBlock, CommitFileBlocksUpload,
/// DeleteFile, InitializeFileBlocksDownload and DownloadBlock read their parameters as model values and answer a model
/// <see cref="Response"/> with today's results; the SDK boundary (<c>CoreSdkBoundary</c>) pairs it with today's typed response. The
/// bodies are <see cref="FileColumnService"/>'s message members; a commit and a delete write the record with an Update built on the
/// model (<see cref="ElasticRecords.FileUpdateAsync"/>) and run through the pipeline's nested delegate, so its steps fire and the guard
/// checks it.
/// </summary>
public sealed partial class CoreOperations
{
    /// <summary>The file messages answered by <see cref="ExecuteFilesAsync"/> (canonical case).</summary>
    internal static readonly IReadOnlySet<string> FileMessages = new HashSet<string>(StringComparer.Ordinal)
    {
        "InitializeFileBlocksUpload", "UploadBlock", "CommitFileBlocksUpload", "DeleteFile", "InitializeFileBlocksDownload", "DownloadBlock",
    };

    /// <summary>
    /// Stage 30 of a file message named <paramref name="canonicalName"/>, reading the parameters from <c>request.Parameters</c> (the
    /// plug-ins' <c>InputParameters</c>) as they are after the pre-operation stages. The checks run in the order of the SDK handler before
    /// S.2f4: server values first, then the parameters in the order the member takes them, the nested delegate of a commit or a delete
    /// where its argument comes (after the parameters before it), then the member's own checks, with today's texts.
    /// </summary>
    /// <exception cref="InvalidOperationException">Server values (written on a Create only); a commit or a delete without the nested
    /// delegate.</exception>
    /// <exception cref="XrmdFaultException">400 for a missing parameter or one of another type, plus the faults of the member.</exception>
    private async Task<Response> ExecuteFilesAsync(Request request, string canonicalName, CoreCall call, CancellationToken ct)
    {
        if (call.ServerSetValues is not null)
            throw new InvalidOperationException($"Server values are written on a Create only, not on '{request.Name}'.");
        var (caller, session) = (call.Caller, call.Session);
        switch (canonicalName)
        {
            case "InitializeFileBlocksUpload":
                var token = await files.InitializeUploadAsync(caller, Parameter<RecordReference>(request, "Target", "EntityReference"),
                    OptionalString(request, "FileAttributeName") ?? "", OptionalString(request, "FileName") ?? "", session, ct);
                return new Response { Name = canonicalName, Results = { ["FileContinuationToken"] = token } };
            case "UploadBlock":
                await files.UploadBlockAsync(caller, OptionalString(request, "FileContinuationToken") ?? "", OptionalString(request, "BlockId") ?? "",
                    new MemoryStream(Parameter<byte[]>(request, "BlockData", "Byte[]"), writable: false), session, ct);
                return new Response { Name = canonicalName };
            case "CommitFileBlocksUpload":
                var (fileId, size) = await files.CommitAsync(caller, OptionalString(request, "FileContinuationToken") ?? "",
                    Parameter<string[]>(request, "BlockList", "String[]"), OptionalString(request, "FileName"), OptionalString(request, "MimeType"),
                    session, FileUpdate(call.Nested, request, session), ct);
                return new Response { Name = canonicalName, Results = { ["FileId"] = fileId, ["FileSizeInBytes"] = size } };
            case "DeleteFile":
                await files.DeleteAsync(caller, GuidParameter(request, "FileId"), session, FileUpdate(call.Nested, request, session), ct);
                return new Response { Name = canonicalName };
            case "InitializeFileBlocksDownload":
                var download = await files.InitializeDownloadAsync(caller, Parameter<RecordReference>(request, "Target", "EntityReference"),
                    OptionalString(request, "FileAttributeName") ?? "", session, ct);
                return new Response
                {
                    Name = canonicalName,
                    Results =
                    {
                        ["FileContinuationToken"] = download.Token, ["FileSizeInBytes"] = download.Size, ["FileName"] = download.FileName,
                        ["IsChunkingSupported"] = download.IsChunkingSupported,
                    },
                };
            case "DownloadBlock":
                await using (var block = await files.DownloadBlockAsync(caller, OptionalString(request, "FileContinuationToken") ?? "",
                                 LongParameter(request, "Offset"), LongParameter(request, "BlockLength"), session, ct))
                {
                    using var data = new MemoryStream();
                    await block.CopyToAsync(data, ct);
                    return new Response { Name = canonicalName, Results = { ["Data"] = data.ToArray() } };
                }
            default:
                throw new ArgumentOutOfRangeException(nameof(canonicalName), canonicalName, "Not a file message.");
        }
    }

    /// <summary>
    /// The Update of a record a commit or a delete makes, through the pipeline's nested delegate (its steps fire, the guard checks it); on
    /// an elastic table it names the row's stored partition (plan 3.4, <see cref="ElasticRecords.FileUpdateAsync"/>).
    /// </summary>
    /// <exception cref="InvalidOperationException">No nested delegate: the message runs outside the pipeline.</exception>
    private RecordUpdate FileUpdate(NestedRequest? nested, Request request, DataSession session) =>
        nested is null
            ? throw new InvalidOperationException($"'{request.Name}' writes a record through the pipeline: run it through the PipelineExecutor.")
            : async (target, ct) => await nested(await ElasticRecords.FileUpdateAsync(session, TableOf(target.LogicalName), target, ct), ct);

    /// <summary>A string parameter of the model <paramref name="request"/>; null when missing or of another type.</summary>
    private static string? OptionalString(Request request, string name) =>
        request.Parameters.TryGetValue(name, out var value) ? value as string : null;

    /// <summary>
    /// A required whole-number parameter of the model <paramref name="request"/> (a <see cref="long"/> or an <see cref="int"/>);
    /// InvalidArgument (400) when missing or of another type, with today's text.
    /// </summary>
    private static long LongParameter(Request request, string name) =>
        request.Parameters.TryGetValue(name, out var value) && value is long or int
            ? Convert.ToInt64(value, CultureInfo.InvariantCulture)
            : throw XrmdFaultException.InvalidArgument($"Required parameter '{name}' of request '{request.Name}' is missing or not a number.");
}
