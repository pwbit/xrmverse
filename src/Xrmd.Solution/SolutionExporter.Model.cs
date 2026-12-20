using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;
using Xrmd.Security;

namespace Xrmd.Solution;

/// <summary>The model readers of ExportSolution (S.2f6c5c, Decision 4): this part names no SDK type.</summary>
public sealed partial class SolutionExporter
{
    /// <summary>
    /// The solution's unique name of an <c>ExportSolution</c> model request, after checking every option: the body the SDK reader
    /// <c>ReadRequest(OrganizationRequest)</c> had until S.2i2a, on the model request, every check in the same
    /// order with the same text (S.2f6c5c, Decision 4). <c>ExportComponentsParams</c> is refused when it holds any value (an
    /// <see cref="OpaqueValue"/>); a boolean option of another type is refused naming the value's CLR type, as the SDK reader named it. The
    /// SDK edge reads an SDK request's options on the values as sent, then the request in with a mirror (S.2i2a, Decision 4).
    /// </summary>
    /// <exception cref="XrmdFaultException">400 naming the option xrmverse cannot honor or the missing name.</exception>
    public static string ReadRequest(Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        foreach (var (name, value) in request.Parameters)
        {
            switch (name)
            {
                case "SolutionName":
                    break;
                case "Managed":
                    if (Flag(name, value))
                        throw XrmdFaultException.InvalidArgument("Managed is not supported: xrmverse exports unmanaged solutions only.");
                    break;
                case var setting when Settings.Contains(setting, StringComparer.Ordinal):
                    if (Flag(setting, value))
                        throw XrmdFaultException.InvalidArgument(
                            $"{setting} is not supported: xrmverse has no such organization settings to export.");
                    break;
                case "TargetVersion":
                    if (value is string { Length: > 0 } version)
                        throw XrmdFaultException.InvalidArgument(
                            $"TargetVersion is not supported: xrmverse writes one solution format, not one for version '{version}'.");
                    break;
                case "ExportComponentsParams":
                    if (value is not null)
                        throw XrmdFaultException.InvalidArgument(
                            "ExportComponentsParams is not supported: xrmverse exports every component of the solution.");
                    break;
                default:
                    throw XrmdFaultException.InvalidArgument($"The parameter '{name}' of ExportSolution is not supported by xrmverse.");
            }
        }
        return request.Parameters.TryGetValue("SolutionName", out var solution) && solution is string { Length: > 0 } uniqueName
            ? uniqueName
            : throw XrmdFaultException.InvalidArgument("Required parameter 'SolutionName' of request 'ExportSolution' is missing or empty.");
    }

    /// <summary>
    /// ExportSolution of a model request for <paramref name="caller"/>: the body the SDK reader
    /// <c>ExportAsync(Caller, OrganizationRequest, CancellationToken)</c> had until S.2i2a (S.2f6c5c, Decision 4): the same checks and the
    /// same run, on the model request (its options read by <see cref="ReadRequest(Request)"/>); the export runs on a connection of its own
    /// with no transaction (a plain data read). The SDK edge calls it on an SDK request read in with a mirror (S.2i2a, Decision 4).
    /// </summary>
    /// <exception cref="XrmdFaultException">The faults of the checks for an ExportSolution request (those of
    /// <see cref="ReadRequest(Request)"/> among them) and of <see cref="ExportAsync(DataSession, string, CancellationToken)"/>; the list
    /// states no order.</exception>
    public async Task<byte[]> ExportAsync(Caller caller, Request request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var uniqueName = ReadRequest(request);
        await guard.DemandPrivilegeAsync(caller, PrivilegeNames.ExportCustomization, "solution", ct);
        await using var conn = await factory.OpenAsync(ct);
        return await ExportAsync(new DataSession(conn, null), uniqueName, ct);
    }
}
