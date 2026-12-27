using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Solution;
using Xrmd.TestSupport;
using static Xrmd.Integration.Tests.SecurityTestHelper;

namespace Xrmd.Integration.Tests;

/// <summary>The real export tests run on a database of their own: the solutions they import are never removed.</summary>
[CollectionDefinition("real-export")]
public class RealExportCollection : ICollectionFixture<XrmdFixture>;

/// <summary>
/// ImportSolution of unmodified exports of real Dataverse environments (<c>tests/fixtures/solutions/RealExports</c>): what
/// a real file contains that the hand-written fixture does not (sdkmessage ids, archive layout, component shapes).
/// </summary>
[Collection("real-export")]
public sealed partial class RealExportImportTests(XrmdFixture fx) : IAsyncLifetime
{
    // The processes its tests activate run on every matching write of the collection (plan 2.14, Task 5): none is left activated.
    public Task InitializeAsync() => WorkflowTestHelper.ClearAsync(fx);

    public Task DisposeAsync() => WorkflowTestHelper.ClearAsync(fx);

    private static readonly string Directory = Path.Combine(System.AppContext.BaseDirectory, "fixtures", "solutions", "RealExports");

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var conn = await TestProvider.OpenAsync(fx.ConnectionString);
        await using var cmd = TestSql.Command(sql, conn);
        var result = await cmd.ExecuteScalarAsync();
        return result is DBNull ? null : result;
    }

    // ---- xrmdWfTest: the classic processes of the parity export (plan 2.14, Task 3b) ----------------------------------------

    private static byte[] XrmdWfTest() => File.ReadAllBytes(Path.Combine(Directory, "xrmdWfTest_1_0_0_2.zip"));

    /// <summary>The five processes of the export by name: their id and the values the file gives their row.</summary>
    private static readonly (string Name, Guid Id, int Category, int Mode)[] WfTestProcesses =
    [
        ("Child", Guid.Parse("0fe1b782-e5de-f111-84e8-002248872b66"), 0, 1),
        ("OnCreate", Guid.Parse("3e1f0307-d8de-f111-84e8-002248872b66"), 0, 1),
        ("OnUpdate", Guid.Parse("bc9a625b-e4de-f111-84e8-002248872b66"), 0, 0),
        ("New business rule", Guid.Parse("216fa344-e5de-f111-84e8-002248872b66"), 2, 1),
        ("Recalculate", Guid.Parse("9df696a1-e6de-f111-84e8-002248872b66"), 3, 0),
    ];

    private async Task<(Guid JobId, Dictionary<string, Entity> Rows)> ImportXrmdWfTestAsync(bool publishWorkflows)
    {
        await fx.App.Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
        var admin = ServiceFor(fx, fx.AdminObjectId);
        var jobId = Guid.NewGuid();
        await admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = XrmdWfTest(), ImportJobId = jobId, PublishWorkflows = publishWorkflows });
        var rows = new Dictionary<string, Entity>();
        foreach (var (name, id, _, _) in WfTestProcesses)
            rows[name] = await admin.RetrieveAsync(WorkflowSchema.Table, id, new ColumnSet(true));
        return (jobId, rows);
    }

    private async Task<string> ImportLogAsync(Guid jobId) =>
        (string)(await ScalarAsync($"SELECT data FROM data.importjob WHERE importjobid = '{jobId}'"))!;

    [Fact]
    public async Task XrmdWfTest_processes_import_and_round_trip()
    {
        var (jobId, rows) = await ImportXrmdWfTestAsync(publishWorkflows: false);

        fx.App.Services.GetRequiredService<IMetadataStore>().GetEntity("xrmv_order").Should().NotBeNull();
        foreach (var (name, id, category, mode) in WfTestProcesses)
        {
            var row = rows[name];
            (row.GetAttributeValue<string>(WorkflowSchema.Name), row.GetAttributeValue<OptionSetValue>(WorkflowSchema.CategoryColumn).Value,
                row.GetAttributeValue<OptionSetValue>(WorkflowSchema.ModeColumn).Value, row.GetAttributeValue<string>(WorkflowSchema.PrimaryEntity))
                .Should().Be((name, category, mode, "xrmv_order"));
            row.GetAttributeValue<OptionSetValue>(WorkflowSchema.TypeColumn).Value.Should().Be(1);
            row.GetAttributeValue<OptionSetValue>("statecode").Value.Should().Be(WorkflowSchema.DraftState, "the export has every process as Draft");
            row.GetAttributeValue<string>(WorkflowSchema.UnsupportedStepsColumn).Should().BeNull();
        }
        (rows["Child"].GetAttributeValue<bool>(WorkflowSchema.Subprocess), rows["Child"].GetAttributeValue<OptionSetValue>(WorkflowSchema.CreateStage).Value)
            .Should().Be((true, 40));
        (rows["OnCreate"].GetAttributeValue<bool>(WorkflowSchema.TriggerOnCreate), rows["OnCreate"].GetAttributeValue<OptionSetValue>(WorkflowSchema.CreateStage).Value)
            .Should().Be((true, 40));
        (rows["OnUpdate"].GetAttributeValue<string>(WorkflowSchema.TriggerOnUpdateAttributeList), rows["OnUpdate"].GetAttributeValue<bool>(WorkflowSchema.AsyncAutoDelete),
            rows["OnUpdate"].GetAttributeValue<bool>(WorkflowSchema.TriggerOnCreate)).Should().Be(("xrmv_status", true, false));
        rows["New business rule"].GetAttributeValue<OptionSetValue>(WorkflowSchema.ProcessTriggerScope).Value.Should().Be(WorkflowSchema.EntityTriggerScope);
        (await ScalarAsync($"SELECT COUNT(*) FROM data.processtrigger WHERE processid = '{WfTestProcesses[3].Id}'"))
            .Should().Be(0, "the rule has no ProcessTriggers element");
        rows["Recalculate"].GetAttributeValue<string>(WorkflowSchema.UniqueName).Should().Be("Recalculate");
        foreach (var name in new[] { "Child", "OnCreate", "OnUpdate", "Recalculate" })
            rows[name].GetAttributeValue<OptionSetValue>(WorkflowSchema.ProcessTriggerScope).Should().BeNull("{0} has no ProcessTriggerScope", name);
        (await ImportLogAsync(jobId)).Should().NotContain("steps xrmverse cannot run");

        // The export writes each Workflow element as it was imported and each XAML file byte for byte.
        var exported = ((ExportSolutionResponse)await ServiceFor(fx, fx.AdminObjectId).ExecuteAsync(
            new ExportSolutionRequest { SolutionName = "xrmdWfTest", Managed = false })).ExportSolutionFile;
        var (_, customizations, files) = SolutionZip.Read(exported);
        var (_, originalCustomizations, original) = SolutionZip.Read(XrmdWfTest());
        static XElement Normalized(XElement e) => XElement.Parse(e.ToString(SaveOptions.DisableFormatting));
        var written = customizations.Root!.Element("Workflows")!.Elements("Workflow").ToDictionary(w => Guid.Parse((string)w.Attribute("WorkflowId")!));
        written.Should().HaveCount(5);
        foreach (var source in originalCustomizations.Root!.Element("Workflows")!.Elements("Workflow"))
        {
            var element = written[Guid.Parse((string)source.Attribute("WorkflowId")!)];
            element.Elements().Select(e => e.Name.LocalName).Should().Equal(source.Elements().Select(e => e.Name.LocalName));
            XNode.DeepEquals(Normalized(element), Normalized(source)).Should().BeTrue("process {0} is exported as it was imported:\n{1}",
                (string)source.Attribute("Name")!, element);
            var path = source.Element("XamlFileName")!.Value.TrimStart('/');
            files.Should().ContainKey(path).WhoseValue.Should().Equal(original[path], "the XAML {0} is exported byte for byte", path);
        }
    }

    [Fact]
    public async Task XrmdWfTest_processes_activate_with_PublishWorkflows()
    {
        var (jobId, rows) = await ImportXrmdWfTestAsync(publishWorkflows: true);

        var log = await ImportLogAsync(jobId);
        foreach (var (name, _, _, _) in WfTestProcesses)
        {
            rows[name].GetAttributeValue<OptionSetValue>("statecode").Value.Should().Be(WorkflowSchema.ActivatedState, "{0} is published; the log:\n{1}", name, log);
            rows[name].GetAttributeValue<string>(WorkflowSchema.UnsupportedStepsColumn).Should().BeNull("{0} has no unsupported step", name);
            rows[name].GetAttributeValue<EntityReference>(WorkflowSchema.ActiveWorkflowId).Should().NotBeNull();
        }
        log.Should().NotContain("steps xrmverse cannot run").And.NotContain("is imported as Draft");
    }

    private static string Normalized(byte[] xml)
    {
        using var stream = new MemoryStream(xml);
        return XmlNormalizer.Normalize(XDocument.Load(stream));
    }
}
