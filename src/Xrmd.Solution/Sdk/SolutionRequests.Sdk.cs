using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Security;

namespace Xrmd.Solution;

// The readers of an SDK request moved verbatim out of the two classes (S.2g2a, Decision 5); their SDK-free helpers stay in the
// classes' own files, shared with the model twins.

public sealed partial class SolutionImporter
{
    /// <summary>
    /// The file and options of an <c>ImportSolution</c> request: <c>CustomizationFile</c> (required), <c>ImportJobId</c>,
    /// <c>OverwriteUnmanagedCustomizations</c>, <c>PublishWorkflows</c>, <c>HoldingSolution</c> (what the import does with it
    /// is decided once the file is read, <see cref="Layers.ManagedImport.ClassifyAsync"/>). <c>ConvertToManaged</c> set to true
    /// is refused (400: deprecated, Learn); so are a non-empty <c>ComponentParameters</c> or <c>SolutionParameters</c> (400
    /// naming the parameter), which xrmverse cannot apply. The internal template and layering options (<c>IsTemplateMode</c>
    /// true, a non-empty <c>TemplateSuffix</c> or <c>TemplateDisplayNamePrefix</c>, any <c>LayerDesiredOrder</c>) are refused
    /// too (400 naming the option): xrmverse has no solution templates and places layers by install order only. <c>SkipProductUpdateDependencies</c>, <c>SkipQueueRibbonJob</c> and
    /// <c>AsyncRibbonProcessing</c> are accepted whatever their value: xrmverse has no product-update dependencies and queues
    /// no ribbon job, so skipping either changes nothing. Kept for the SDK edge, a copy of its model twin
    /// <see cref="ReadRequest(Xrmd.Model.Messages.Request)"/> (S.2f6c5c, Decision 4): a change to one twin goes to both.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 for a missing file or a refused option; 400
    /// <see cref="ErrorCodes.ImportFileTooLargeToUpload"/> for a file over <see cref="MaxCustomizationFileBytes"/>.</exception>
    public static (byte[] File, ImportOptions Options) ReadRequest(OrganizationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        bool Flag(string name) => request.Parameters.TryGetValue(name, out var value) && value is true;
        var file = request.Parameters.TryGetValue("CustomizationFile", out var f) && f is byte[] { Length: > 0 } bytes
            ? bytes
            : throw XrmdFaultException.InvalidArgument(
                $"Required parameter 'CustomizationFile' of request '{request.RequestName}' is missing or empty.");
        if (file.Length > MaxCustomizationFileBytes)
            throw new XrmdFaultException(ErrorCodes.ImportFileTooLargeToUpload, "The import file is too large to upload.", 400);
        if (Flag("ConvertToManaged"))
            throw XrmdFaultException.InvalidArgument(
                "ConvertToManaged is not supported: the option is deprecated, and xrmverse does not convert unmanaged components to managed.");
        if (request.Parameters.TryGetValue("ComponentParameters", out var components) && components is EntityCollection { Entities.Count: > 0 })
            throw XrmdFaultException.InvalidArgument(
                "ComponentParameters is not supported: xrmverse does not override component values (connection references, environment variables) on import.");
        if (request.Parameters.TryGetValue("SolutionParameters", out var solution) && HasValues(solution))
            throw XrmdFaultException.InvalidArgument(SolutionParametersNotSupported);
        if (Flag("IsTemplateMode"))
            throw XrmdFaultException.InvalidArgument("IsTemplateMode is not supported: xrmverse has no solution templates.");
        foreach (var template in new[] { "TemplateSuffix", "TemplateDisplayNamePrefix" })
            if (request.Parameters.TryGetValue(template, out var text) && text is string { Length: > 0 })
                throw XrmdFaultException.InvalidArgument($"{template} is not supported: xrmverse has no solution templates.");
        if (request.Parameters.TryGetValue("LayerDesiredOrder", out var layer) && layer is not null)
            throw XrmdFaultException.InvalidArgument("LayerDesiredOrder is not supported: xrmverse places a managed solution's layers by install order only.");
        Guid? jobId = request.Parameters.TryGetValue("ImportJobId", out var j) && j is Guid id && id != Guid.Empty ? id : null;
        return (file, new ImportOptions(jobId, Flag("OverwriteUnmanagedCustomizations"), Flag("PublishWorkflows"), Flag("HoldingSolution")));
    }
}

public sealed partial class SolutionExporter
{
    /// <summary>
    /// The solution's unique name of an <c>ExportSolution</c> request, after checking every option: <c>SolutionName</c>
    /// (required), <c>Managed</c> (false only), each <c>Export*</c> setting (false only), <c>TargetVersion</c> (none),
    /// <c>ExportComponentsParams</c> (none); any other parameter is refused too.
    /// </summary>
    /// <remarks>Kept for the SDK edge, a copy of its model twin <see cref="ReadRequest(Xrmd.Model.Messages.Request)"/> (S.2f6c5c,
    /// Decision 4): a change to one twin goes to both.</remarks>
    /// <exception cref="XrmdFaultException">400 naming the option xrmverse cannot honor or the missing name.</exception>
    public static string ReadRequest(OrganizationRequest request)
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
    /// ExportSolution for <paramref name="caller"/>: the checks and the run of an ExportSolution request, the request read by
    /// <see cref="ReadRequest(OrganizationRequest)"/> and the solution exported on a connection of its own with no transaction (a plain
    /// data read). Kept for the SDK edge, a copy of its model twin
    /// <see cref="ExportAsync(Caller, Xrmd.Model.Messages.Request, CancellationToken)"/> (S.2f6c5c, Decision 4): a change to one twin goes
    /// to both.
    /// </summary>
    /// <exception cref="XrmdFaultException">The faults of the SDK edge's checks for an ExportSolution request (those of
    /// <see cref="ReadRequest(OrganizationRequest)"/> among them) and of <see cref="ExportAsync(DataSession, string, CancellationToken)"/>;
    /// the list states no order.</exception>
    public async Task<byte[]> ExportAsync(Caller caller, OrganizationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var uniqueName = ReadRequest(request);
        await guard.DemandPrivilegeAsync(caller, PrivilegeNames.ExportCustomization, "solution", ct);
        await using var conn = await factory.OpenAsync(ct);
        return await ExportAsync(new DataSession(conn, null), uniqueName, ct);
    }
}
