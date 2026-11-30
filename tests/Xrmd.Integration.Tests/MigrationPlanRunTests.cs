using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk.Messages;
using Xrmd.Abstractions;
using Xrmd.Admin.Migration.Import;
using Xrmd.Admin.Migration.Planning;
using Xrmd.Metadata.Sdk;
using Xrmd.Migration.Mapping;
using Xrmd.Migration.Planning;
using static Xrmd.Integration.Tests.MigrationTestPackage;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The real run of a data-only package (migration scenarios spec §5.4, plan task 6): the plan check replaces the schema phase, a run never
/// creates a component, declined components are left out and counted, and a plan of another package or a target changed since the dry run
/// is caught. Invented names (<see cref="SourceSchemaFixture"/>); each test serves a database of its own with the async worker on.
/// </summary>
[Collection("xrmd")]
public sealed class MigrationPlanRunTests(XrmdFixture fx) : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("xrmd-planrun-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private MigrationPhaseHarness Host() => new(fx.WithOwnDatabase(b => b.UseSetting("Pipeline:AsyncWorkerEnabled", "true")), fx);

    private static async Task<JsonObject> ReadAsync(HttpResponseMessage res, HttpStatusCode expected)
    {
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, text);
        return JsonNode.Parse(text)!.AsObject();
    }

    /// <summary>Runs the real import of <paramref name="package"/> with <paramref name="plan"/>; returns the run's final state and its report.</summary>
    private async Task<(string State, JsonObject Report)> RunAsync(MigrationPhaseHarness h, string package, string? plan)
    {
        var packageId = await UploadAsync(h.App.CreateClient(), DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl), package);
        var body = new JsonObject { ["passphrase"] = Passphrase, ["packageId"] = packageId.ToString(), ["options"] = new JsonObject() };
        if (plan is not null) body["plan"] = plan;
        var started = await ReadAsync(await h.SendAsync(HttpMethod.Post, "admin/migrate/runs", body.ToJsonString()), HttpStatusCode.Accepted);
        var runId = Guid.Parse(started["runId"]!.GetValue<string>());
        var run = await MigrationRunPolling.WaitSettledAsync(async () => await ReadAsync(await h.SendAsync(HttpMethod.Get, $"admin/migrate/runs/{runId}"), HttpStatusCode.OK),
            TimeSpan.FromSeconds(240));
        var report = await ReadAsync(await h.SendAsync(HttpMethod.Get, $"admin/migrate/runs/{runId}/report"), HttpStatusCode.OK);
        return (run["state"]!.GetValue<string>(), report);
    }

    private static IEnumerable<(string Code, string? Table, string? Column, string Message)> Issues(JsonObject report) =>
        report["issues"]!.AsArray().Select(i => (i!["code"]!.GetValue<string>(), i["table"]?.GetValue<string>(), i["column"]?.GetValue<string>(), i["message"]!.GetValue<string>()));

    /// <summary>Dry run, decide every component with <paramref name="decide"/>, build and import the diff solutions; returns the plan text.</summary>
    private async Task<string> PrepareAsync(MigrationPhaseHarness h, string package, Func<PlanComponent, bool?> decide, SourceCatalog? catalog = null)
    {
        var plan = PlanReader.Read((await MigrationPlanTests.DryRunAsync(fx, h, package))["plan"]!.GetValue<string>());
        plan = plan with { Components = [.. plan.Components.Select(c => c with { Create = decide(c) })] };
        SourceSchema schema;
        using (var reader = Xrmd.Migration.Packaging.PackageReader.Open(package, Passphrase)) schema = await SourceSchema.LoadAsync(reader, default);
        var admin = TestServices.NewOrganizationService(h.App.Services, fx.AdminObjectId);
        foreach (var s in DiffSolutionBuilder.Build(schema, plan, MapSet.Combine([]), h.App.Services.GetRequiredService<IMetadataStore>(), catalog))
            await admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = s.Zip, ImportJobId = Guid.NewGuid() });
        return PlanWriter.Write(plan);
    }

    [Fact]
    public async Task Missing_component_without_plan_stops_before_writing()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var (state, report) = await RunAsync(h, SourceSchemaFixture.Package(_root), null);

        state.Should().Be("failed");
        Issues(report).Should().Contain(i => i.Code == "plan-check" && i.Message.Contains("new_project"));
        (await h.ScalarAsync("SELECT COUNT(*) FROM data.account WHERE accountid = @id", ("@id", SourceSchemaFixture.Account1))).Should().Be(0);
    }

    [Fact]
    public async Task Run_after_the_diff_solution_loads_the_data()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var package = SourceSchemaFixture.Package(_root);
        var plan = await PrepareAsync(h, package, _ => true);

        var (state, report) = await RunAsync(h, package, plan);

        state.Should().BeOneOf(["completed", "finalized"], report.ToJsonString());
        (await h.ScalarAsync("SELECT COUNT(*) FROM data.new_project")).Should().Be(3);
        (await h.ScalarAsync("SELECT new_accountid FROM data.new_project WHERE new_projectid = @id", ("@id", SourceSchemaFixture.Project1))).Should().Be(SourceSchemaFixture.Account1);
        (await h.ScalarAsync("SELECT new_tier FROM data.account WHERE accountid = @id", ("@id", SourceSchemaFixture.Account1))).Should().Be(100000003);
        (await h.ScalarAsync("SELECT statuscode FROM data.new_project WHERE new_projectid = @id", ("@id", SourceSchemaFixture.Project2))).Should().Be(100000004);
    }

    [Fact]
    public async Task Declined_column_is_left_out_and_counted()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var package = SourceSchemaFixture.Package(_root);
        var plan = await PrepareAsync(h, package, c => c.Name != "new_segment");

        var (state, report) = await RunAsync(h, package, plan);

        state.Should().BeOneOf(["completed", "finalized"], report.ToJsonString());
        (await h.ScalarAsync("SELECT COUNT(*) FROM data.account WHERE accountid IN (@a, @b)", ("@a", SourceSchemaFixture.Account1), ("@b", SourceSchemaFixture.Account2))).Should().Be(2);
        Issues(report).Should().Contain(i => i.Code == "plan-declined" && i.Table == "account" && i.Column == "new_segment" && i.Message.Contains("2 row(s)"));
    }

    [Fact]
    public async Task Declined_component_the_organization_has_now_keeps_its_data()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var package = SourceSchemaFixture.Package(_root);
        var plan = await PrepareAsync(h, package, c => c.Name != "new_code");
        // After the plan, someone adds account.new_code by hand: its values are no longer left out.
        await TestServices.NewOrganizationService(h.App.Services, fx.AdminObjectId).ExecuteAsync(new CreateAttributeRequest
        {
            EntityName = "account",
            Attribute = new Microsoft.Xrm.Sdk.Metadata.StringAttributeMetadata { SchemaName = "new_code", LogicalName = "new_code", MaxLength = 100,
                DisplayName = new Microsoft.Xrm.Sdk.Label("Code", 1033),
                RequiredLevel = new Microsoft.Xrm.Sdk.Metadata.AttributeRequiredLevelManagedProperty(Microsoft.Xrm.Sdk.Metadata.AttributeRequiredLevel.None) },
        });

        var (state, report) = await RunAsync(h, package, plan);

        state.Should().BeOneOf(["completed", "finalized"], report.ToJsonString());
        (await h.ScalarAsync("SELECT new_code FROM data.account WHERE accountid = @id", ("@id", SourceSchemaFixture.Account1))).Should().Be("F-1");
        Issues(report).Should().NotContain(i => i.Code == "plan-declined" && i.Column == "new_code");
    }

    [Fact]
    public async Task Plan_of_another_package_is_refused()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var package = SourceSchemaFixture.Package(_root);
        var plan = PlanReader.Read(await PrepareAsync(h, package, _ => true));
        var other = plan with { Package = plan.Package with { Sha256 = new string('0', 64) } };

        var (state, report) = await RunAsync(h, package, PlanWriter.Write(other));

        state.Should().Be("failed");
        Issues(report).Should().Contain(i => i.Code == "plan-check" && i.Message.Contains("another package"));
    }

    [Fact]
    public async Task Plan_check_recomputes_from_the_organization()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var package = SourceSchemaFixture.Package(_root);
        var plan = await PrepareAsync(h, package, _ => true);
        // After the diff solution, someone deletes account.new_code by hand.
        await TestServices.NewOrganizationService(h.App.Services, fx.AdminObjectId)
            .ExecuteAsync(new DeleteAttributeRequest { EntityLogicalName = "account", LogicalName = "new_code" });

        var (state, report) = await RunAsync(h, package, plan);

        state.Should().Be("failed");
        Issues(report).Should().Contain(i => i.Code == "plan-check" && i.Message.Contains("account.new_code"));
    }

    [Fact]
    public async Task Archive_decided_yes_gets_its_rows()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var catalog = MigrationArchiveTests.Catalog();
        Guid q1 = Guid.NewGuid(), q2 = Guid.NewGuid();
        var package = SourceSchemaFixture.Package(_root, more: p => p.Candidate("quote", "quoteid",
        [
            Record(q1, ("name", new Xrmd.Migration.Records.StringValue("Offer 1"))), Record(q2, ("name", new Xrmd.Migration.Records.StringValue("Offer 2"))),
        ]), maps: new PackageMapsPart([], catalog));
        var plan = await PrepareAsync(h, package, _ => true, catalog);

        var (state, report) = await RunAsync(h, package, plan);

        state.Should().BeOneOf(["completed", "finalized"], report.ToJsonString());
        (await h.ScalarAsync("SELECT COUNT(*) FROM data.xrmva_quote")).Should().Be(2);
        (await h.ScalarAsync("SELECT xrmva_name FROM data.xrmva_quote WHERE xrmva_quoteid = @id", ("@id", q1))).Should().Be("Offer 1");
    }

    [Fact]
    public async Task A_format_3_run_writes_no_metadata()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var package = SourceSchemaFixture.Package(_root);
        var plan = await PrepareAsync(h, package, _ => true);
        var store = h.App.Services.GetRequiredService<IMetadataStore>();
        List<string> Snapshot() => [.. store.GetAllEntities().SelectMany(e => (e.Attributes ?? []).Select(a => $"{e.LogicalName}.{a.LogicalName}")).Order(StringComparer.Ordinal)];
        var before = Snapshot();
        var solutions = await h.ScalarAsync("SELECT COUNT(*) FROM data.solution");

        var (state, _) = await RunAsync(h, package, plan);

        state.Should().BeOneOf("completed", "finalized");
        Snapshot().Should().Equal(before);
        (await h.ScalarAsync("SELECT COUNT(*) FROM data.solution")).Should().Be(solutions);
    }
}
