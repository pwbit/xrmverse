using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Admin.Migration.Import;
using Xrmd.Admin.Migration.Planning;
using Xrmd.Metadata.Sdk;
using Xrmd.Migration.Mapping;
using Xrmd.Migration.Planning;
using static Xrmd.Integration.Tests.MigrationTestPackage;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The diff solution of a plan (migration scenarios spec §5.3, plan task 4): the components decided yes, as an unmanaged solution per
/// publisher, built from the package's source schema, importable with the ordinary solution import, holding only what the organization
/// lacks. Invented names (<see cref="SourceSchemaFixture"/>).
/// </summary>
[Collection("xrmd")]
public sealed class MigrationDiffSolutionTests(XrmdFixture fx) : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("xrmd-diff-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private MigrationPhaseHarness Host() => new(fx.WithOwnDatabase(b => b.UseSetting("Pipeline:AsyncWorkerEnabled", "true")), fx);

    internal static async Task<SourceSchema> SchemaAsync(string package)
    {
        using var reader = Xrmd.Migration.Packaging.PackageReader.Open(package, Passphrase);
        return await SourceSchema.LoadAsync(reader, default);
    }

    internal static MigrationPlan Decide(MigrationPlan plan, Func<PlanComponent, bool?> decide) =>
        plan with { Components = [.. plan.Components.Select(c => c with { Create = decide(c) })] };

    private static async Task ImportAsync(MigrationPhaseHarness h, XrmdFixture fx, byte[] zip) =>
        await TestServices.NewOrganizationService(h.App.Services, fx.AdminObjectId)
            .ExecuteAsync(new ImportSolutionRequest { CustomizationFile = zip, ImportJobId = Guid.NewGuid() });

    internal static IMetadataStore Store(MigrationPhaseHarness h) => h.App.Services.GetRequiredService<IMetadataStore>();

    [Fact]
    public async Task Diff_solution_imports_and_completes_the_target()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var package = SourceSchemaFixture.Package(_root);
        var plan = Decide(PlanReader.Read((await MigrationPlanTests.DryRunAsync(fx, h, package))["plan"]!.GetValue<string>()), _ => true);

        var solutions = DiffSolutionBuilder.Build(await SchemaAsync(package), plan, MapSet.Combine([]), Store(h));

        solutions.Should().ContainSingle().Which.UniqueName.Should().Be("contosoMigrationDiff");
        foreach (var s in solutions) await ImportAsync(h, fx, s.Zip);
        var store = Store(h);
        store.GetEntity("new_project")!.Attributes.Select(a => a.LogicalName).Should().Contain(["new_name", "new_accountid"]);
        var account = store.GetEntity("account")!;
        account.Attributes.Select(a => a.LogicalName).Should().Contain(["new_segment", "new_code"]);
        ((PicklistAttributeMetadata)account.Attributes.Single(a => a.LogicalName == "new_tier")).OptionSet.Options.Select(o => o.Value)
            .Should().BeEquivalentTo(new int?[] { 100000000, 100000003 });
        ((StatusAttributeMetadata)account.Attributes.Single(a => a.LogicalName == "statuscode")).OptionSet.Options.Select(o => o.Value).Should().Contain(100000002);
        ((StatusAttributeMetadata)store.GetEntity("new_project")!.Attributes.Single(a => a.LogicalName == "statuscode")).OptionSet.Options
            .Should().Contain(o => o.Value == 100000004 && ((StatusOptionMetadata)o).State == 1);
        store.GetRelationship("new_project_contact").Should().BeOfType<ManyToManyRelationshipMetadata>();
        store.GetRelationship("new_account_new_project").Should().BeOfType<OneToManyRelationshipMetadata>();

        var again = PlanReader.Read((await MigrationPlanTests.DryRunAsync(fx, h, package))["plan"]!.GetValue<string>());
        again.Components.Should().BeEmpty("the target has every component now");
    }

    [Fact]
    public async Task Diff_solution_holds_only_missing_components_and_imports_twice()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var package = SourceSchemaFixture.Package(_root);
        var plan = Decide(PlanReader.Read((await MigrationPlanTests.DryRunAsync(fx, h, package))["plan"]!.GetValue<string>()), _ => true);
        // After the dry run, someone adds account.new_code by hand.
        await TestServices.NewOrganizationService(h.App.Services, fx.AdminObjectId).ExecuteAsync(new CreateAttributeRequest
        {
            EntityName = "account",
            Attribute = new StringAttributeMetadata { SchemaName = "new_code", LogicalName = "new_code", MaxLength = 100,
                DisplayName = new Microsoft.Xrm.Sdk.Label("Code", 1033), RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None) },
        });

        var zip = DiffSolutionBuilder.Build(await SchemaAsync(package), plan, MapSet.Combine([]), Store(h)).Single().Zip;
        var (_, customizations, _) = Xrmd.Solution.SolutionZip.Read(zip);
        customizations.ToString().Should().NotContain(">new_code<", "the organization has it now");

        await ImportAsync(h, fx, zip);
        var before = Store(h).GetEntity("account")!.Attributes.Select(a => a.LogicalName).Order(StringComparer.Ordinal).ToList();
        await ImportAsync(h, fx, zip);
        Store(h).GetEntity("account")!.Attributes.Select(a => a.LogicalName).Order(StringComparer.Ordinal).Should().Equal(before);
    }

    [Fact]
    public async Task Declined_and_undecided_entries_are_left_out()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var package = SourceSchemaFixture.Package(_root);
        var plan = Decide(PlanReader.Read((await MigrationPlanTests.DryRunAsync(fx, h, package))["plan"]!.GetValue<string>()),
            c => c.Name == "new_segment" ? false : c.Name == "new_code" ? null : true);

        var zip = DiffSolutionBuilder.Build(await SchemaAsync(package), plan, MapSet.Combine([]), Store(h)).Single().Zip;

        var (_, customizations, _) = Xrmd.Solution.SolutionZip.Read(zip);
        var text = customizations.ToString();
        text.Should().NotContain("new_segment").And.NotContain(">new_code<").And.Contain("new_project");
    }

    [Fact]
    public async Task Archive_entry_becomes_a_table_of_the_archive_solution()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var catalog = MigrationArchiveTests.Catalog();
        var package = SourceSchemaFixture.Package(_root,
            more: p => p.Candidate("quote", "quoteid", [Record(Guid.NewGuid(), ("name", new Xrmd.Migration.Records.StringValue("Offer 1")))]),
            maps: new PackageMapsPart([], catalog));
        var plan = Decide(PlanReader.Read((await MigrationPlanTests.DryRunAsync(fx, h, package))["plan"]!.GetValue<string>()), _ => true);
        plan.Components.Should().Contain(c => c.Kind == PlanKind.Archive && c.Source == "quote" && c.Target == "xrmva_quote" && c.Rows == 1);

        var solutions = DiffSolutionBuilder.Build(await SchemaAsync(package), plan, MapSet.Combine([]), Store(h), catalog);

        solutions.Select(s => s.UniqueName).Should().Equal("contosoMigrationDiff", Xrmd.Admin.Migration.Mapping.ArchiveSchema.SolutionName);
        foreach (var s in solutions) await ImportAsync(h, fx, s.Zip);
        var quote = Store(h).GetEntity("xrmva_quote");
        quote.Should().NotBeNull();
        quote!.Attributes.Select(a => a.LogicalName).Should().Contain(["xrmva_name", "xrmva_statecode", "xrmva_statuscode"]);
        PlanReader.Read((await MigrationPlanTests.DryRunAsync(fx, h, package))["plan"]!.GetValue<string>()).Components
            .Should().NotContain(c => c.Kind == PlanKind.Archive, "the archive table exists now");
    }

    [Fact]
    public async Task One_solution_per_publisher()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var schema = SourceSchemaFixture.Schema();
        schema["publishers"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject
            { ["uniqueName"] = "xvpublisher", ["prefix"] = "xv", ["optionValuePrefix"] = 20000, ["friendlyName"] = "Example" });
        var xv = schema["columns"]!.AsArray()[3]!.DeepClone().AsObject();
        xv["column"] = "xv_note";
        xv["metadata"]!["LogicalName"] = "xv_note";
        xv["metadata"]!["SchemaName"] = "xv_note";
        schema["columns"]!.AsArray().Add(xv);
        var package = SourceSchemaFixture.Package(_root, schema, p => { });
        var plan = Decide(PlanReader.Read((await MigrationPlanTests.DryRunAsync(fx, h, package))["plan"]!.GetValue<string>()), _ => true);
        plan = plan with { Components = [.. plan.Components, new PlanComponent(PlanKind.Column, "xv_note", Table: "account", Type: "String", Rows: 1, Create: true)] };

        var solutions = DiffSolutionBuilder.Build(await SchemaAsync(package), plan, MapSet.Combine([]), Store(h));

        solutions.Select(s => s.UniqueName).Should().BeEquivalentTo(["contosoMigrationDiff", "xvpublisherMigrationDiff"]);
        solutions.Should().OnlyContain(s => s.FileName == $"{s.UniqueName}_{s.Version.Replace('.', '_')}.zip");
    }

    // ---- the endpoint (plan task 7) --------------------------------------------------------------------------------------------

    private async Task<HttpResponseMessage> PostDiffAsync(MigrationPhaseHarness h, Guid packageId, string plan, Guid? caller = null) =>
        await h.SendAsync(HttpMethod.Post, $"admin/migrate/packages/{packageId}/diff-solution",
            new System.Text.Json.Nodes.JsonObject { ["passphrase"] = Passphrase, ["plan"] = plan }.ToJsonString());

    [Fact]
    public async Task Endpoint_returns_one_file_per_publisher()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var package = SourceSchemaFixture.Package(_root);
        var plan = Decide(PlanReader.Read((await MigrationPlanTests.DryRunAsync(fx, h, package))["plan"]!.GetValue<string>()), _ => true);
        var packageId = await UploadAsync(h.App.CreateClient(), DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl), package);

        var res = await PostDiffAsync(h, packageId, PlanWriter.Write(plan));

        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(System.Net.HttpStatusCode.OK, text);
        var solution = System.Text.Json.Nodes.JsonNode.Parse(text)!["solutions"]!.AsArray().Should().ContainSingle().Subject!;
        solution["uniqueName"]!.GetValue<string>().Should().Be("contosoMigrationDiff");
        solution["fileName"]!.GetValue<string>().Should().EndWith(".zip");
        var zip = Convert.FromBase64String(solution["content"]!.GetValue<string>());
        await ImportAsync(h, fx, zip);
        Store(h).GetEntity("new_project").Should().NotBeNull();
    }

    [Fact]
    public async Task Endpoint_refuses_an_older_package_and_another_packages_plan()
    {
        await using var h = Host();
        var old = Build(_root, p => p.Table("account", "accountid", [Record(Guid.NewGuid(), ("name", new Xrmd.Migration.Records.StringValue("A")))]));
        var token = DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl);
        var oldId = await UploadAsync(h.App.CreateClient(), token, old);
        var plan = "version: 1\npackage: { source: x, createdOn: 2026-11-28T09:00:00Z, sha256: aa }\ntarget: { organization: o, checkedOn: 2026-11-28T09:00:00Z }\ncomponents: []\n";

        var res = await PostDiffAsync(h, oldId, plan);
        res.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("format 3");

        var packageId = await UploadAsync(h.App.CreateClient(), token, SourceSchemaFixture.Package(_root));
        var other = await PostDiffAsync(h, packageId, plan);
        other.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        (await other.Content.ReadAsStringAsync()).Should().Contain("another package");
    }

    [Fact]
    public async Task Endpoint_refuses_another_organizations_plan()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var package = SourceSchemaFixture.Package(_root);
        var plan = Decide(PlanReader.Read((await MigrationPlanTests.DryRunAsync(fx, h, package))["plan"]!.GetValue<string>()), _ => true);
        var packageId = await UploadAsync(h.App.CreateClient(), DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl), package);

        var res = await PostDiffAsync(h, packageId, PlanWriter.Write(plan with { Target = plan.Target with { Organization = "elsewhere" } }));

        res.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("another organization");
    }

    [Fact]
    public async Task Column_of_another_publisher_on_a_new_table_comes_after_its_table()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var schema = SourceSchemaFixture.Schema();
        schema["publishers"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject
            { ["uniqueName"] = "xvpublisher", ["prefix"] = "xv", ["optionValuePrefix"] = 20000, ["friendlyName"] = "Example" });
        var package = SourceSchemaFixture.Package(_root, schema);
        var plan = Decide(PlanReader.Read((await MigrationPlanTests.DryRunAsync(fx, h, package))["plan"]!.GetValue<string>()), _ => true);
        var name = schema["columns"]!.AsArray()[0]!["metadata"]!.DeepClone().AsObject();
        plan = plan with { Components = [.. plan.Components, new PlanComponent(PlanKind.Column, "xv_flag", Table: "new_project", Type: "String", Rows: 1, Create: true)] };
        var xv = schema["columns"]!.AsArray()[0]!.DeepClone().AsObject();
        xv["column"] = "xv_flag";
        xv["metadata"]!["LogicalName"] = "xv_flag";
        xv["metadata"]!["SchemaName"] = "xv_flag";
        xv["metadata"]!["RequiredLevel"] = new System.Text.Json.Nodes.JsonObject { ["Value"] = "None" };
        var source = await SchemaAsync(package);
        source = source with { Columns = [.. source.Columns, new SourceSchemaColumn("new_project", "xv_flag", "String", (System.Text.Json.Nodes.JsonObject)xv["metadata"]!, null)] };
        _ = name;

        var solutions = DiffSolutionBuilder.Build(source, plan, MapSet.Combine([]), Store(h));

        solutions.Select(s => s.UniqueName).Should().Equal("contosoMigrationDiff", "xvpublisherMigrationDiff");
        foreach (var s in solutions) await ImportAsync(h, fx, s.Zip);
        Store(h).GetEntity("new_project")!.Attributes.Select(a => a.LogicalName).Should().Contain(["new_name", "xv_flag"]);
    }

    [Fact]
    public async Task Column_yes_on_an_undecided_table_is_a_bad_request()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var package = SourceSchemaFixture.Package(_root);
        var plan = Decide(PlanReader.Read((await MigrationPlanTests.DryRunAsync(fx, h, package))["plan"]!.GetValue<string>()),
            c => c.Kind == PlanKind.Table ? null : true);
        var packageId = await UploadAsync(h.App.CreateClient(), DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl), package);

        var res = await PostDiffAsync(h, packageId, PlanWriter.Write(plan));

        res.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("new_project");
    }

    [Fact]
    public async Task New_column_on_a_global_choice_brings_the_choice()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var schema = SourceSchemaFixture.Schema();
        var segment = schema["columns"]!.AsArray()[2]!.AsObject();
        var set = segment["metadata"]!["OptionSet"]!.AsObject();
        set["IsGlobal"] = true;
        set["Name"] = "new_segmentset";
        var package = SourceSchemaFixture.Package(_root, schema);
        var plan = Decide(PlanReader.Read((await MigrationPlanTests.DryRunAsync(fx, h, package))["plan"]!.GetValue<string>()), _ => true);

        var solutions = DiffSolutionBuilder.Build(await SchemaAsync(package), plan, MapSet.Combine([]), Store(h));
        foreach (var s in solutions) await ImportAsync(h, fx, s.Zip);

        var global = Store(h).GetOptionSet("new_segmentset").Should().BeOfType<OptionSetMetadata>().Subject;
        global.Options.Select(o => o.Value).Should().BeEquivalentTo(new int?[] { 100000000, 100000003 });
        ((PicklistAttributeMetadata)Store(h).GetEntity("account")!.Attributes.Single(a => a.LogicalName == "new_segment")).OptionSet.Name.Should().Be("new_segmentset");
    }
}
