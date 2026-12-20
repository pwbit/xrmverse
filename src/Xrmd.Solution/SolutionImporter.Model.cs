using Xrmd.Core.Errors;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;

namespace Xrmd.Solution;

/// <summary>The model readers of the solution import (S.2f6c5c, Decision 4): this part names no SDK type.</summary>
public sealed partial class SolutionImporter
{
    /// <summary>
    /// The file and options of an <c>ImportSolution</c>, <c>ImportSolutionAsync</c>, <c>StageAndUpgrade</c> or
    /// <c>StageAndUpgradeAsync</c> model request: the body the SDK reader <c>ReadRequest(OrganizationRequest)</c> had until S.2i2a,
    /// on the model request, every check in the same order with the same text (S.2f6c5c, Decision 4). The request's
    /// <see cref="Request.Name"/> stands for the SDK's <c>RequestName</c>; a non-empty <c>ComponentParameters</c> is a
    /// <see cref="RecordCollection"/> holding a record; a <c>SolutionParameters</c> (a <see cref="SolutionStagingValue"/>) is read by the
    /// same rule as the SDK value (a value whose public properties all hold their default or an empty collection is not set);
    /// <c>LayerDesiredOrder</c> is refused when it holds any value (an <see cref="OpaqueValue"/>). The SDK edge reads an SDK request in with
    /// a mirror and calls this reader (S.2i2a, Decision 4).
    /// </summary>
    /// <exception cref="XrmdFaultException">400 for a missing file or a refused option; 400
    /// <see cref="ErrorCodes.ImportFileTooLargeToUpload"/> for a file over <see cref="MaxCustomizationFileBytes"/>.</exception>
    public static (byte[] File, ImportOptions Options) ReadRequest(Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        bool Flag(string name) => request.Parameters.TryGetValue(name, out var value) && value is true;
        var file = request.Parameters.TryGetValue("CustomizationFile", out var f) && f is byte[] { Length: > 0 } bytes
            ? bytes
            : throw XrmdFaultException.InvalidArgument(
                $"Required parameter 'CustomizationFile' of request '{request.Name}' is missing or empty.");
        if (file.Length > MaxCustomizationFileBytes)
            throw new XrmdFaultException(ErrorCodes.ImportFileTooLargeToUpload, "The import file is too large to upload.", 400);
        if (Flag("ConvertToManaged"))
            throw XrmdFaultException.InvalidArgument(
                "ConvertToManaged is not supported: the option is deprecated, and xrmverse does not convert unmanaged components to managed.");
        if (request.Parameters.TryGetValue("ComponentParameters", out var components) && components is RecordCollection { Records.Count: > 0 })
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
