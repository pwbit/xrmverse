using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;

namespace Xrmd.Solution.Tests;

/// <summary>
/// S.2f6c5c (Decisions 3 and 4): the model readers of the solution messages, <see cref="SolutionImporter.ReadRequest(Request)"/> and
/// <see cref="SolutionExporter.ReadRequest(Request)"/>, read a model request as their SDK twins read the SDK request it is the twin of: the
/// same file and options, the same unique name, or the same fault (type, code, status and text). The model twin of an SDK request is
/// <see cref="SdkMessages.ToModel(OrganizationRequest)"/> with the model values of the parameter kinds that have no model twin of their
/// own (<see cref="ModelValueOf"/>). The SDK requests carry the values the Web API's request builder sends for the bodies of
/// <c>tests/fixtures/webapi-solution-golden/reads.txt</c> (parameters in body order, of the CLR types the builder writes), then that
/// golden's SDK requests (a file over 95 MB, values of other CLR types, the typed requests).
/// </summary>
public sealed class SolutionRequestTwinTests
{
    /// <summary>The four messages that read a solution file.</summary>
    private static readonly string[] FileMessages = ["ImportSolution", "ImportSolutionAsync", "StageAndUpgrade", "StageAndUpgradeAsync"];

    private static readonly Guid Job = new("d0d0d0d0-0000-4000-8000-000f6c5c1400"), Upload = new("d0d0d0d0-0000-4000-8000-000f6c5c1499");

    /// <summary>
    /// The model value the Web API reads for an SDK value of the solution parameter kinds (S.2f6c5c, Decision 6 and the ruling on
    /// <c>StageSolutionUploadId</c>): a <see cref="SolutionParameters"/> is a <see cref="SolutionStagingValue"/> (the empty id read as no
    /// id, since the SDK's id is not nullable; one <see cref="OpaqueValue"/> per component option), a <see cref="LayerDesiredOrder"/> or an
    /// <see cref="ExportComponentsParams"/> an <see cref="OpaqueValue"/> of that name; any other value as <see cref="SdkMessages.ToModel(OrganizationRequest)"/>
    /// gives it.
    /// </summary>
    private static object? ModelValueOf(object? sdkValue, object? converted) => sdkValue switch
    {
        SolutionParameters p => new SolutionStagingValue
        {
            StagedUploadId = p.StageSolutionUploadId == Guid.Empty ? null : p.StageSolutionUploadId,
            ComponentOptions = p.SolutionComponentOptions?.Select(_ => new OpaqueValue("SolutionComponentOption")).ToList(),
        },
        LayerDesiredOrder => new OpaqueValue("LayerDesiredOrder"),
        ExportComponentsParams => new OpaqueValue("ExportComponentsParams"),
        _ => converted,
    };

    /// <summary>The model twin of <paramref name="request"/>: its <see cref="SdkMessages.ToModel(OrganizationRequest)"/>, the values of <see cref="ModelValueOf"/>.</summary>
    internal static Request ModelTwin(OrganizationRequest request)
    {
        var model = request.ToModel();
        foreach (var (name, value) in request.Parameters) model.Parameters[name] = ModelValueOf(value, model.Parameters[name]);
        return model;
    }

    private static OrganizationRequest Plain(string name, params (string Key, object? Value)[] parameters)
    {
        var request = new OrganizationRequest(name);
        foreach (var (key, value) in parameters) request[key] = value;
        return request;
    }

    /// <summary>A solution file as the import reads it: a small zip (the reader does not open it).</summary>
    private static readonly byte[] RealZip = Zip();

    private static byte[] Zip()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = new StreamWriter(zip.CreateEntry("solution.xml").Open());
            entry.Write("<ImportExportXml />");
        }
        return stream.ToArray();
    }

    /// <summary>The cases of the four file messages: the bodies of <c>reads.txt</c> as SDK requests, then its SDK requests.</summary>
    private static IEnumerable<(string Label, OrganizationRequest Request)> FileCases(string action)
    {
        var upgrade = action.StartsWith("StageAndUpgrade", StringComparison.Ordinal);
        OrganizationRequest B(params (string, object?)[] more) => Plain(action, [("CustomizationFile", new byte[] { 1 }), .. more]);
        yield return ("CustomizationFile missing", Plain(action));
        yield return ("CustomizationFile null", Plain(action, ("CustomizationFile", null)));
        yield return ("CustomizationFile empty", Plain(action, ("CustomizationFile", Array.Empty<byte>())));
        yield return ("CustomizationFile one byte", B());
        yield return ("CustomizationFile a real zip", Plain(action, ("CustomizationFile", RealZip)));
        string[] flags = upgrade
            ? ["OverwriteUnmanagedCustomizations", "PublishWorkflows", "ConvertToManaged", "SkipProductUpdateDependencies", "SkipQueueRibbonJob", "AsyncRibbonProcessing"]
            : ["OverwriteUnmanagedCustomizations", "PublishWorkflows", "ConvertToManaged", "SkipProductUpdateDependencies", "HoldingSolution", "SkipQueueRibbonJob",
               "AsyncRibbonProcessing", "IsTemplateMode"];
        foreach (var flag in flags)
            foreach (var value in new object?[] { true, false, null, "true", 1 })
                yield return ($"{flag} {value ?? "null"} ({value?.GetType().Name ?? "null"})", B((flag, value)));
        foreach (var template in new[] { "TemplateSuffix", "TemplateDisplayNamePrefix" })
            foreach (var value in new object?[] { "", "x", null, 5 })
                yield return ($"{template} {value ?? "null"}", B((template, value)));
        foreach (var (label, value) in new (string, object?)[] { ("a LayerDesiredOrder", new LayerDesiredOrder()), ("null", null), ("a string", "x") })
            yield return ("LayerDesiredOrder " + label, B(("LayerDesiredOrder", value)));
        foreach (var (label, value) in new (string, object?)[]
                 {
                     ("[]", new EntityCollection()), ("[{}]", new EntityCollection([new Entity()])),
                     ("[connectionreference]", new EntityCollection([new Entity("connectionreference")])), ("a string", "x"), ("null", null),
                 })
            yield return ("ComponentParameters " + label, B(("ComponentParameters", value)));
        // DeployMissingPackagesBeforeSolutionImport and PackageHistoryReference have no model value: the Web API's reader refuses a value
        // of either before the request is read (reads.txt), and an SDK caller keeps the SDK reader.
        foreach (var (label, value) in new (string, object?)[]
                 {
                     ("an empty SolutionParameters", new SolutionParameters()),
                     ("the empty upload id", new SolutionParameters { StageSolutionUploadId = Guid.Empty }),
                     ("an upload id", new SolutionParameters { StageSolutionUploadId = Upload }),
                     ("no option", new SolutionParameters { SolutionComponentOptions = [] }),
                     ("an option", new SolutionParameters { SolutionComponentOptions = [new SolutionComponentOption()] }),
                     ("an upload id and an option", new SolutionParameters { StageSolutionUploadId = Upload, SolutionComponentOptions = [new SolutionComponentOption()] }),
                     ("DeployMissingPackagesBeforeSolutionImport false", new SolutionParameters { DeployMissingPackagesBeforeSolutionImport = false }),
                     ("a string", "x"), ("an empty string", ""), ("an Int32 0", 0), ("null", null),
                 })
            yield return ("SolutionParameters " + label, B(("SolutionParameters", value)));
        yield return ("ImportJobId the empty guid", B(("ImportJobId", Guid.Empty)));
        yield return ("ImportJobId set", B(("ImportJobId", Job)));
        yield return ("ImportJobId a string", B(("ImportJobId", Job.ToString("D"))));
        yield return ("ConvertToManaged true, then ComponentParameters [{}]", B(("ConvertToManaged", true), ("ComponentParameters", new EntityCollection([new Entity()]))));
        yield return ("ComponentParameters [{}], then ConvertToManaged true", B(("ComponentParameters", new EntityCollection([new Entity()])), ("ConvertToManaged", true)));
        yield return ("SolutionParameters an upload id, then LayerDesiredOrder", B(("SolutionParameters", new SolutionParameters { StageSolutionUploadId = Upload }),
            ("LayerDesiredOrder", new LayerDesiredOrder())));
        yield return ("LayerDesiredOrder, then SolutionParameters an upload id", B(("LayerDesiredOrder", new LayerDesiredOrder()),
            ("SolutionParameters", new SolutionParameters { StageSolutionUploadId = Upload })));
        yield return ("CustomizationFile empty and ConvertToManaged true", Plain(action, ("ConvertToManaged", true), ("CustomizationFile", Array.Empty<byte>())));
        yield return ("CustomizationFile a string", Plain(action, ("CustomizationFile", "AQ==")));
        yield return ("IsTemplateMode true, then TemplateSuffix x", B(("IsTemplateMode", true), ("TemplateSuffix", "x")));
        yield return ("TemplateSuffix x, then IsTemplateMode true", B(("TemplateSuffix", "x"), ("IsTemplateMode", true)));
        yield return ("every accepted option", Plain(action, ("OverwriteUnmanagedCustomizations", true), ("PublishWorkflows", true), ("CustomizationFile", RealZip),
            ("ImportJobId", Job), ("ConvertToManaged", false), ("SkipProductUpdateDependencies", true), ("HoldingSolution", true), ("SkipQueueRibbonJob", true),
            ("LayerDesiredOrder", null), ("AsyncRibbonProcessing", true), ("ComponentParameters", new EntityCollection()), ("IsTemplateMode", false),
            ("TemplateSuffix", ""), ("SolutionParameters", new SolutionParameters { SolutionComponentOptions = [] }), ("TemplateDisplayNamePrefix", "")));
    }

    /// <summary>The ExportSolution cases: the bodies of <c>reads.txt</c> as SDK requests, then its SDK requests.</summary>
    private static IEnumerable<(string Label, OrganizationRequest Request)> ExportCases()
    {
        const string Action = "ExportSolution";
        OrganizationRequest B(params (string, object?)[] more) => Plain(Action, [("SolutionName", "f6c5cunmanaged"), .. more]);
        yield return ("SolutionName set", B());
        yield return ("SolutionName missing", Plain(Action));
        yield return ("SolutionName empty", Plain(Action, ("SolutionName", "")));
        yield return ("SolutionName null", Plain(Action, ("SolutionName", null)));
        yield return ("SolutionName an Int32", Plain(Action, ("SolutionName", 5)));
        string[] settings =
        [
            "Managed", "ExportAutoNumberingSettings", "ExportCalendarSettings", "ExportCustomizationSettings", "ExportEmailTrackingSettings", "ExportGeneralSettings",
            "ExportMarketingSettings", "ExportOutlookSynchronizationSettings", "ExportRelationshipRoles", "ExportIsvConfig", "ExportSales", "ExportExternalApplications",
        ];
        foreach (var setting in settings)
            foreach (var value in new object?[] { true, false, null, "true", 1 })
                yield return ($"{setting} {value ?? "null"} ({value?.GetType().Name ?? "null"})", B((setting, value)));
        foreach (var (label, value) in new (string, object?)[] { ("\"\"", ""), ("\"9.2\"", "9.2"), ("an Int32", 5), ("null", null) })
            yield return ("TargetVersion " + label, B(("TargetVersion", value)));
        foreach (var (label, value) in new (string, object?)[] { ("an ExportComponentsParams", new ExportComponentsParams()), ("null", null), ("a string", "x"), ("an Int32", 5) })
            yield return ("ExportComponentsParams " + label, B(("ExportComponentsParams", value)));
        yield return ("Managed true, then TargetVersion \"9.2\"", B(("Managed", true), ("TargetVersion", "9.2")));
        yield return ("TargetVersion \"9.2\", then Managed true", B(("TargetVersion", "9.2"), ("Managed", true)));
        yield return ("ExportSales true, then ExportComponentsParams", B(("ExportSales", true), ("ExportComponentsParams", new ExportComponentsParams())));
        yield return ("ExportComponentsParams, then ExportSales true", B(("ExportComponentsParams", new ExportComponentsParams()), ("ExportSales", true)));
        yield return ("SolutionName missing and Managed true", Plain(Action, ("Managed", true)));
        yield return ("an unknown parameter", B(("Foo", 1)));
        yield return ("solutionname in another casing", Plain(Action, ("solutionname", "f6c5cunmanaged")));
        yield return ("the typed ExportSolutionRequest", new ExportSolutionRequest { SolutionName = "f6c5cunmanaged", Managed = false });
        yield return ("the typed ExportSolutionRequest with every setting false", new ExportSolutionRequest
        {
            SolutionName = "f6c5cunmanaged", Managed = false, ExportAutoNumberingSettings = false, ExportCalendarSettings = false, ExportCustomizationSettings = false,
            ExportEmailTrackingSettings = false, ExportGeneralSettings = false, ExportMarketingSettings = false, ExportOutlookSynchronizationSettings = false,
            ExportRelationshipRoles = false, ExportIsvConfig = false, ExportSales = false, ExportExternalApplications = false,
        });
    }

    /// <summary>The typed requests of the four file messages.</summary>
    private static IEnumerable<(string Label, string Action, OrganizationRequest Request)> TypedFileCases() =>
    [
        ("the typed ImportSolutionRequest", "ImportSolution", new ImportSolutionRequest
            { CustomizationFile = RealZip, ImportJobId = Job, OverwriteUnmanagedCustomizations = true, PublishWorkflows = true }),
        ("the typed ImportSolutionRequest with HoldingSolution", "ImportSolution", new ImportSolutionRequest
            { CustomizationFile = RealZip, HoldingSolution = true, SkipProductUpdateDependencies = true }),
        ("the typed ImportSolutionAsyncRequest", "ImportSolutionAsync", new ImportSolutionAsyncRequest { CustomizationFile = RealZip, ImportJobId = Job }),
        ("the typed StageAndUpgradeRequest", "StageAndUpgrade", new StageAndUpgradeRequest
            { CustomizationFile = RealZip, ImportJobId = Job, PublishWorkflows = false, OverwriteUnmanagedCustomizations = false }),
        ("the typed StageAndUpgradeAsyncRequest", "StageAndUpgradeAsync", new StageAndUpgradeAsyncRequest { CustomizationFile = RealZip }),
    ];

    /// <summary>What a reader hands over or its fault, on one line.</summary>
    private static string Outcome(Func<string> read)
    {
        try
        {
            return read();
        }
        catch (XrmdFaultException fault)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{nameof(XrmdFaultException)} {fault.ErrorCode} {fault.HttpStatus} {fault.Message}");
        }
        catch (Exception ex)
        {
            return ex.GetType().Name + " " + ex.Message;
        }
    }

    private static string FileRead((byte[] File, ImportOptions Options) read) =>
        string.Create(CultureInfo.InvariantCulture, $"file {read.File.Length} bytes, sha256 {Convert.ToHexString(SHA256.HashData(read.File))}; {read.Options}");

    /// <summary>
    /// Review Focus 1 (S.2f6c5c, Decision 4): for each case, the SDK reader on the SDK request and the model reader on its model twin give
    /// the same file (the same bytes) and options (record equality), the same unique name, or the same fault.
    /// </summary>
    [Fact]
    public void Model_readers_read_as_today()
    {
        var differences = new StringBuilder();
        var count = 0;
        void Compare(string label, string sdk, string model)
        {
            count++;
            if (sdk != model) differences.Append(label).Append("\n  SDK:   ").Append(sdk).Append("\n  model: ").Append(model).Append('\n');
        }
        foreach (var action in FileMessages)
            foreach (var (label, request) in FileCases(action).Append(($"{action}, a file over 95 MB",
                         Plain(action, ("CustomizationFile", new byte[SolutionImporter.MaxCustomizationFileBytes + 1])))))
            {
                var twin = ModelTwin(request);
                Compare($"{action}, {label}", Outcome(() => FileRead(SdkSolutionImporter.ReadRequest(request))), Outcome(() => FileRead(SolutionImporter.ReadRequest(twin))));
                if (Outcome(() => FileRead(SdkSolutionImporter.ReadRequest(request))).StartsWith("file ", StringComparison.Ordinal))
                {
                    var (sdkFile, sdkOptions) = SdkSolutionImporter.ReadRequest(request);
                    var (modelFile, modelOptions) = SolutionImporter.ReadRequest(twin);
                    modelFile.Should().Equal(sdkFile, $"{action}, {label}");
                    modelOptions.Should().Be(sdkOptions, $"{action}, {label}");
                }
            }
        foreach (var (label, action, request) in TypedFileCases())
        {
            var twin = ModelTwin(request);
            twin.Name.Should().Be(action, label);
            Compare(label, Outcome(() => FileRead(SdkSolutionImporter.ReadRequest(request))), Outcome(() => FileRead(SolutionImporter.ReadRequest(twin))));
        }
        foreach (var (label, request) in ExportCases())
        {
            var twin = ModelTwin(request);
            Compare("ExportSolution, " + label, Outcome(() => "solution " + SdkSolutionExporter.ReadRequest(request)),
                Outcome(() => "solution " + SolutionExporter.ReadRequest(twin)));
        }
        differences.ToString().Should().BeEmpty();
        count.Should().BeGreaterThan(250, "every case ran");
    }

    /// <summary>
    /// A <see cref="SolutionStagingValue"/> is read by the rule of the SDK value (S.2f6c5c, Decision 3): nothing set, the empty upload id
    /// or no component option is accepted; an upload id or one option is <see cref="SolutionImporter.SolutionParametersNotSupported"/>;
    /// each as the SDK reader reads the <see cref="SolutionParameters"/> with the same values.
    /// </summary>
    [Fact]
    public void Has_values_reads_the_staging_value_as_the_sdk_value()
    {
        (string Label, SolutionStagingValue Model, SolutionParameters Sdk, bool Refused)[] cases =
        [
            ("nothing set", new SolutionStagingValue(), new SolutionParameters(), false),
            ("the empty upload id", new SolutionStagingValue { StagedUploadId = Guid.Empty }, new SolutionParameters { StageSolutionUploadId = Guid.Empty }, false),
            ("no component option", new SolutionStagingValue { ComponentOptions = [] }, new SolutionParameters { SolutionComponentOptions = [] }, false),
            ("an upload id", new SolutionStagingValue { StagedUploadId = Upload }, new SolutionParameters { StageSolutionUploadId = Upload }, true),
            ("one option", new SolutionStagingValue { ComponentOptions = [new OpaqueValue("SolutionComponentOption")] },
                new SolutionParameters { SolutionComponentOptions = [new SolutionComponentOption()] }, true),
        ];
        foreach (var (label, model, sdk, refused) in cases)
        {
            var modelRead = Outcome(() => FileRead(SolutionImporter.ReadRequest(new Request
                { Name = "ImportSolution", Parameters = { ["CustomizationFile"] = new byte[] { 1 }, ["SolutionParameters"] = model } })));
            var sdkRead = Outcome(() => FileRead(SdkSolutionImporter.ReadRequest(Plain("ImportSolution", ("CustomizationFile", new byte[] { 1 }), ("SolutionParameters", sdk)))));
            modelRead.Should().Be(sdkRead, label);
            if (refused) modelRead.Should().EndWith(SolutionImporter.SolutionParametersNotSupported, label);
            else modelRead.Should().StartWith("file ", label);
        }
    }
}
