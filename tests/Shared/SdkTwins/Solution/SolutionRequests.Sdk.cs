using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;

namespace Xrmd.Solution;

// The test copies of the SDK readers of the solution requests (S.2i2a, Decision 4). Each reads the request in with a mirror of the
// call and runs the model twin, as the SDK edge does.

/// <summary>The test copy of the SDK twin of <see cref="SolutionImporter.ReadRequest(Request)"/> (S.2i2a, Decision 4).</summary>
internal static class SdkSolutionImporter
{
    /// <summary>
    /// The file and options of an <c>ImportSolution</c>, <c>ImportSolutionAsync</c>, <c>StageAndUpgrade</c> or
    /// <c>StageAndUpgradeAsync</c> SDK request: the request read in with a mirror of the call, then read by the model twin.
    /// </summary>
    /// <exception cref="XrmdFaultException">As the model member.</exception>
    public static (byte[] File, ImportOptions Options) ReadRequest(OrganizationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SolutionImporter.ReadRequest(new SdkMirror().In(request)!);
    }
}

/// <summary>
/// The test copies of the SDK twins of <see cref="SolutionExporter.ReadRequest(Request)"/> and
/// <see cref="SolutionExporter.ExportAsync(Caller, Request, CancellationToken)"/> (S.2i2a, Decision 4).
/// </summary>
internal static class SdkSolutionExporter
{
    /// <summary>
    /// The solution's unique name of an <c>ExportSolution</c> SDK request: its options checked on the values as sent
    /// (<see cref="AsSent"/>), then the request read in with a mirror of the call and read by the model twin.
    /// </summary>
    /// <exception cref="XrmdFaultException">As the model member; a boolean option of another type names the type of the value as
    /// sent.</exception>
    public static string ReadRequest(OrganizationRequest request)
    {
        SolutionExporter.ReadRequest(AsSent(request));
        return SolutionExporter.ReadRequest(new SdkMirror().In(request)!);
    }

    /// <summary>
    /// ExportSolution of an SDK request for <paramref name="caller"/>: its options checked on the values as sent (<see cref="AsSent"/>),
    /// then the request read in with a mirror of the call and run by the model twin.
    /// </summary>
    /// <exception cref="XrmdFaultException">As the model member; a boolean option of another type names the type of the value as
    /// sent.</exception>
    public static Task<byte[]> ExportAsync(this SolutionExporter exporter, Caller caller, OrganizationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(exporter);
        ArgumentNullException.ThrowIfNull(caller);
        SolutionExporter.ReadRequest(AsSent(request));
        return exporter.ExportAsync(caller, new SdkMirror().In(request)!, ct);
    }

    /// <summary>
    /// A model request that holds the parameters of <paramref name="request"/> as sent, in their order, unread: the model reader's
    /// 400 for a boolean option of another type names the CLR type of the value, and the mirror reads some SDK values in as model
    /// values (an <see cref="EntityCollection"/> as a <c>RecordCollection</c>), so the options are checked on the values as sent
    /// first, and the text names the SDK type (S.2i2a, Decision 4).
    /// </summary>
    private static Request AsSent(OrganizationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sent = new Request { Name = request.RequestName };
        foreach (var (name, value) in request.Parameters) sent.Parameters[name] = value;
        return sent;
    }
}
