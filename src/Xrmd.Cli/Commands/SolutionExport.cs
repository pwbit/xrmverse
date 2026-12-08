using System.Text.Json;
using Xrmd.Cli.Http;
using Xrmd.Core.Errors;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Cli.Commands;

/// <summary>The unmanaged export of a solution of the organization, shared by <c>xrmd solution</c> and the app definition reader.</summary>
internal static class SolutionExport
{
    /// <summary>
    /// The organization's solution as source files: exported unmanaged, unpacked in memory. A component unpack cannot place
    /// exits 5 as for a zip; any other fault in the export is the server's, not the caller's, and exits 1.
    /// </summary>
    public static async Task<SourceFiles> OrganizationSourceAsync(XrmdClient client, string uniqueName, CancellationToken ct)
    {
        var zip = await ExportUnmanagedAsync(client, uniqueName, ct);
        try { return SolutionUnpacker.Unpack(zip); }
        catch (XrmdFaultException ex) when (ex.ErrorCode == ErrorCodes.UnsupportedComponent) { throw new CliException(ExitCodes.Rejected, ex.Message, ex); }
        catch (XrmdFaultException ex)
        {
            throw new CliException(ExitCodes.Unexpected, $"The export of '{uniqueName}' from the organization cannot be read: {ex.Message}", ex);
        }
    }

    /// <summary>The unmanaged zip of <paramref name="uniqueName"/> through <c>ExportSolution</c>; an unknown solution is exit 4.</summary>
    public static async Task<byte[]> ExportUnmanagedAsync(XrmdClient client, string uniqueName, CancellationToken ct)
    {
        XrmdResponse response;
        try
        {
            response = await client.SendJsonAsync(HttpMethod.Post, "ExportSolution",
                new Dictionary<string, object?> { ["SolutionName"] = uniqueName, ["Managed"] = false }, cancellationToken: ct);
        }
        catch (CliException ex) when (ex.ExitCode == ExitCodes.NotFound)
        {
            throw new CliException(ExitCodes.NotFound, $"Solution '{uniqueName}' not found: {ex.Message}", ex) { HttpStatus = ex.HttpStatus, ResponseBody = ex.ResponseBody };
        }
        return response.Json is { } json && UserRoleLookup.Str(json, "ExportSolutionFile") is { } base64
            ? Convert.FromBase64String(base64)
            : throw new CliException(ExitCodes.Unexpected, "The server returned no ExportSolutionFile.");
    }
}
