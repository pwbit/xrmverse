using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xrmd.Abstractions.Sdk;
using Xrmd.Admin.Migration;
using Xrmd.Admin.Migration.Import;
using Xrmd.Admin.Migration.Planning;
using Xrmd.Core.Errors;
using Xrmd.Migration.Mapping;
using Xrmd.Migration.Planning;
using Xrmd.Migration.Records;
using static Xrmd.Integration.Tests.MigrationTestPackage;

namespace Xrmd.Integration.Tests.SdkFree;

/// <summary>
/// Migration in both kinds of organization (S.2h2b2, Decisions 7 and 8): an organization on the xrmverse SDK takes format 3 packages,
/// whose structure comes from the diff solutions, and refuses packages of format 1 and 2 and packages that would bring Microsoft SDK
/// plug-in assemblies or custom workflow activities, naming them; an organization on the Microsoft SDK accepts all of them as before.
/// The organization on the xrmverse SDK runs in process (<c>Sdk:Mode none</c>), each test on a database of its own.
/// </summary>
[Collection("xrmd")]
public sealed class SdkFreeMigrationTests(XrmdFixture fx) : IDisposable
{
    private const string FeatureNotAvailableHex = "0x80090900";
    private const string PluginTypeName = "Xrmd.TestPlugins.SetAttributePlugin", ActivityTypeName = "Xrmd.TestPlugins.ContextRecorderPlugin";

    private readonly string _root = Directory.CreateTempSubdirectory("xrmd-sdkfree-migration-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private MigrationPhaseHarness Host(bool sdkFree) => new(fx.WithOwnDatabase(b =>
    {
        if (sdkFree) b.UseSetting("Sdk:Mode", "none");
        b.UseSetting("Pipeline:AsyncWorkerEnabled", "true");
        b.UseSetting(MigrationPackages.ImportRootSetting, _root);
    }), fx);

    private static async Task<JsonObject> ReadAsync(HttpResponseMessage res, HttpStatusCode expected)
    {
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, text);
        return JsonNode.Parse(text)!.AsObject();
    }

    private static async Task ShouldBeRefusedAsync(HttpResponseMessage res, string message)
    {
        var error = (await ReadAsync(res, HttpStatusCode.BadRequest))["error"]!;
        error["code"]!.GetValue<string>().Should().Be(FeatureNotAvailableHex);
        error["message"]!.GetValue<string>().Should().Be(message);
    }

    private Task<Guid> UploadAsync(MigrationPhaseHarness h, string package) =>
        MigrationTestPackage.UploadAsync(h.App.CreateClient(), DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl), package);

    private static Task<HttpResponseMessage> StartAsync(MigrationPhaseHarness h, Guid? packageId, string? serverPath, bool dryRun, string? plan = null)
    {
        var body = new JsonObject { ["passphrase"] = Passphrase, ["options"] = new JsonObject() };
        if (packageId is { } id) body["packageId"] = id.ToString();
        if (serverPath is not null) body["serverPath"] = serverPath;
        if (dryRun) body["options"]!["dryRun"] = true;
        if (plan is not null) body["plan"] = plan;
        return h.SendAsync(HttpMethod.Post, "admin/migrate/runs", body.ToJsonString());
    }

    private static async Task<JsonObject> WaitAsync(MigrationPhaseHarness h, Guid runId) =>
        await MigrationRunPolling.WaitSettledAsync(async () => await ReadAsync(await h.SendAsync(HttpMethod.Get, $"admin/migrate/runs/{runId}"), HttpStatusCode.OK),
            TimeSpan.FromSeconds(240));

    private static async Task<JsonObject> ReportAsync(MigrationPhaseHarness h, Guid runId) =>
        await ReadAsync(await h.SendAsync(HttpMethod.Get, $"admin/migrate/runs/{runId}/report"), HttpStatusCode.OK);

    /// <summary>Nothing of a migration run is left: no run, no lock, no ledger row.</summary>
    private static async Task ShouldHaveNoRunAsync(MigrationPhaseHarness h)
    {
        (await ReadAsync(await h.SendAsync(HttpMethod.Get, "admin/migrate/runs"), HttpStatusCode.OK))["value"]!.AsArray().Should().BeEmpty();
        h.App.Services.GetRequiredService<MigrationLock>().ActiveRunId.Should().BeNull();
        foreach (var table in new[] { "meta.migration_run", "meta.migration_issue", "meta.migration_chunk", "meta.migration_table", "meta.migration_phase" })
            Convert.ToInt32(await h.ScalarAsync($"SELECT COUNT(*) FROM {table}")).Should().Be(0, table);
    }

    /// <summary>A format 2 package (maps and a source catalog) with one account.</summary>
    private string Format2Package() => Build(_root, p => p.Table("account", "accountid",
        [Record(SourceSchemaFixture.Account1, ("name", new StringValue("Fabrikam")))]), new PackageMapsPart([], MigrationArchiveTests.Catalog()));

    /// <summary>A format 3 package that also holds a plug-in assembly, a plug-in type and a custom workflow activity (names only).</summary>
    private string PluginPackage() => SourceSchemaFixture.Package(_root, more: p => p
        .Table("pluginassembly", "pluginassemblyid", [Record(Guid.Parse("7e000000-0000-0000-0000-000000000001"), ("name", new StringValue("Xrmd.TestPlugins")))])
        .Table("plugintype", "plugintypeid",
        [
            Record(Guid.Parse("7e000000-0000-0000-0000-000000000002"), ("typename", new StringValue(PluginTypeName)), ("isworkflowactivity", new BoolValue(false))),
            Record(Guid.Parse("7e000000-0000-0000-0000-000000000003"), ("typename", new StringValue(ActivityTypeName)), ("isworkflowactivity", new BoolValue(true))),
        ]));

    private static readonly string PluginContent = SdkFreeMessages.MigrationContent(
        ["plug-in assembly 'Xrmd.TestPlugins'", $"plug-in type '{PluginTypeName}'", $"custom workflow activity '{ActivityTypeName}'"]);

    /// <summary>
    /// The whole migration of the format 3 package of <see cref="SourceSchemaFixture"/>: upload, dry run, diff solutions (through the Admin
    /// API), their import (ImportSolution), the run with the plan, its report and the activation; returns what the organization holds.
    /// </summary>
    private async Task<List<string>> MigrateAsync(MigrationPhaseHarness h)
    {
        var package = SourceSchemaFixture.Package(_root);
        var packageId = await UploadAsync(h, package);
        var dry = Guid.Parse((await ReadAsync(await StartAsync(h, packageId, null, dryRun: true), HttpStatusCode.Accepted))["runId"]!.GetValue<string>());
        (await WaitAsync(h, dry))["state"]!.GetValue<string>().Should().Be(MigrationRunStates.Completed);
        var plan = PlanReader.Read((await ReportAsync(h, dry))["plan"]!.GetValue<string>());
        var planText = PlanWriter.Write(plan with { Components = [.. plan.Components.Select(c => c with { Create = true })] });

        var diff = await ReadAsync(await h.SendAsync(HttpMethod.Post, $"admin/migrate/packages/{packageId}/diff-solution",
            new JsonObject { ["passphrase"] = Passphrase, ["plan"] = planText }.ToJsonString()), HttpStatusCode.OK);
        var solutions = diff["solutions"]!.AsArray();
        solutions.Should().NotBeEmpty();
        var facts = new List<string>();
        foreach (var solution in solutions)
        {
            var zip = Convert.FromBase64String(solution!["content"]!.GetValue<string>());
            SdkFreeMigrationCheck.SolutionContent(zip).Should().BeEmpty();
            // The version is the build date and time: the unique name only.
            facts.Add($"solution {solution["uniqueName"]}");
            var imported = await h.SendAsync(HttpMethod.Post, "api/data/v9.2/ImportSolution", new JsonObject
            {
                ["CustomizationFile"] = Convert.ToBase64String(zip), ["ImportJobId"] = Guid.NewGuid().ToString(),
            }.ToJsonString());
            imported.StatusCode.Should().Be(HttpStatusCode.NoContent, await imported.Content.ReadAsStringAsync());
        }

        var run = Guid.Parse((await ReadAsync(await StartAsync(h, packageId, null, dryRun: false, planText), HttpStatusCode.Accepted))["runId"]!.GetValue<string>());
        var status = await WaitAsync(h, run);
        var report = await ReportAsync(h, run);
        status["state"]!.GetValue<string>().Should().Be(MigrationRunStates.Finalized, report.ToJsonString());
        facts.AddRange(report["tables"]!.AsArray().Select(t => $"table {t!["table"]} {t["exported"]} {t["imported"]} {t["failed"]}").Order(StringComparer.Ordinal));
        facts.AddRange(report["issues"]!.AsArray().Select(i => $"issue {i!["phase"]} {i["severity"]} {i["code"]} {i["table"]} {i["recordId"]} {i["column"]} {i["message"]}")
            .Order(StringComparer.Ordinal));
        var activated = await ReadAsync(await h.SendAsync(HttpMethod.Post, $"admin/migrate/runs/{run}/activate", new JsonObject { ["all"] = true }.ToJsonString()),
            HttpStatusCode.OK);
        facts.AddRange(activated["items"]!.AsArray().Select(i => $"activated {i!["table"]} {i["name"]} {i["action"]}").Order(StringComparer.Ordinal));

        foreach (var (sql, id) in new (string, Guid)[]
        {
            ("SELECT name FROM data.account WHERE accountid = @id", SourceSchemaFixture.Account1),
            ("SELECT new_segment FROM data.account WHERE accountid = @id", SourceSchemaFixture.Account1),
            ("SELECT new_code FROM data.account WHERE accountid = @id", SourceSchemaFixture.Account2),
            ("SELECT new_tier FROM data.account WHERE accountid = @id", SourceSchemaFixture.Account1),
            ("SELECT statuscode FROM data.account WHERE accountid = @id", SourceSchemaFixture.Account1),
            ("SELECT new_name FROM data.new_project WHERE new_projectid = @id", SourceSchemaFixture.Project1),
            ("SELECT new_accountid FROM data.new_project WHERE new_projectid = @id", SourceSchemaFixture.Project1),
            ("SELECT statecode FROM data.new_project WHERE new_projectid = @id", SourceSchemaFixture.Project2),
            ("SELECT statuscode FROM data.new_project WHERE new_projectid = @id", SourceSchemaFixture.Project2),
            ("SELECT lastname FROM data.contact WHERE contactid = @id", SourceSchemaFixture.Contact1),
        })
            facts.Add($"{sql} [{id}] = {await h.ScalarAsync(sql, ("@id", id))}");
        facts.Add($"projects = {await h.ScalarAsync("SELECT COUNT(*) FROM data.new_project")}");
        return facts;
    }

    [Fact]
    public async Task A_package_of_format_3_migrates()
    {
        List<string> sdkFree, microsoft;
        await using (var h = Host(sdkFree: true)) sdkFree = await MigrateAsync(h);
        await using (var h = Host(sdkFree: false)) microsoft = await MigrateAsync(h);

        sdkFree.Should().Contain("projects = 3");
        sdkFree.Should().Contain(f => f.StartsWith("SELECT new_accountid FROM data.new_project", StringComparison.Ordinal)
            && f.EndsWith($"= {SourceSchemaFixture.Account1}", StringComparison.Ordinal));
        sdkFree.Should().Equal(microsoft);
    }

    [Fact]
    public async Task Packages_of_format_1_and_2_are_refused_and_write_nothing()
    {
        await using var h = Host(sdkFree: true);
        await using var mcp = await McpTests.ConnectAsync(h.App, fx.BaseUrl, fx.AdminObjectId);
        foreach (var (version, file) in new[] { (1, Build(_root)), (2, Format2Package()) })
        {
            var message = SdkFreeMessages.MigrationFormat(version);
            var packageId = await UploadAsync(h, file);
            foreach (var dryRun in new[] { false, true })
            {
                await ShouldBeRefusedAsync(await StartAsync(h, packageId, null, dryRun), message);
                await ShouldBeRefusedAsync(await StartAsync(h, null, file, dryRun), message);
                foreach (var source in new Dictionary<string, object?>[] { new() { ["packageId"] = packageId.ToString() }, new() { ["serverPath"] = file } })
                {
                    source["passphrase"] = Passphrase;
                    source["dryRun"] = dryRun;
                    var answer = await mcp.CallToolAsync("migrate_start_import", source);
                    answer.IsError.Should().BeTrue(McpTests.Text(answer));
                    McpTests.Text(answer).Should().Contain(message);
                }
            }
        }
        await ShouldHaveNoRunAsync(h);
    }

    [Fact]
    public async Task A_package_with_plugin_assemblies_or_custom_activities_is_refused_naming_them()
    {
        await using var h = Host(sdkFree: true);
        var file = PluginPackage();
        var packageId = await UploadAsync(h, file);

        foreach (var dryRun in new[] { false, true })
        {
            await ShouldBeRefusedAsync(await StartAsync(h, packageId, null, dryRun), PluginContent);
            await ShouldBeRefusedAsync(await StartAsync(h, null, file, dryRun), PluginContent);
        }
        await ShouldHaveNoRunAsync(h);
    }

    [Fact]
    public async Task The_diff_solution_check_names_what_a_solution_would_bring()
    {
        await using var h = Host(sdkFree: true);
        var withAssembly = ManagedTestSolution.Build(ManagedTestSolution.V1);

        var names = SdkFreeMigrationCheck.SolutionContent(withAssembly);
        names.Should().Equal("plug-in assembly 'Xrmd.TestPlugins'", $"plug-in type '{ManagedTestSolution.StepPlugin}'");
        var refused = FluentActions.Invoking(() => SdkFreeMigrationCheck.DemandSolutions(h.App.Services, [withAssembly]))
            .Should().Throw<XrmdFaultException>().Which;
        refused.ErrorCode.Should().Be(ErrorCodes.FeatureNotAvailable);
        refused.HttpStatus.Should().Be(400);
        refused.Message.Should().Be(SdkFreeMessages.MigrationContent(names));
        // In an organization on the Microsoft SDK the check is a no-op.
        FluentActions.Invoking(() => SdkFreeMigrationCheck.DemandSolutions(fx.App.Services, [withAssembly])).Should().NotThrow();

        // A diff solution of the builder brings none.
        var package = SourceSchemaFixture.Package(_root);
        SourceSchema schema;
        using (var reader = Xrmd.Migration.Packaging.PackageReader.Open(package, Passphrase)) schema = await SourceSchema.LoadAsync(reader, default);
        var plan = PlanReader.Read((await MigrationPlanTests.DryRunAsync(fx, h, package))["plan"]!.GetValue<string>());
        plan = plan with { Components = [.. plan.Components.Select(c => c with { Create = true })] };
        var built = DiffSolutionBuilder.Build(schema, plan, MapSet.Combine([]), h.App.Services.GetRequiredService<Xrmd.Abstractions.IMetadataStore>(), null);
        built.Should().NotBeEmpty();
        foreach (var solution in built) SdkFreeMigrationCheck.SolutionContent(solution.Zip).Should().BeEmpty(solution.UniqueName);
        FluentActions.Invoking(() => SdkFreeMigrationCheck.DemandSolutions(h.App.Services, built.Select(s => s.Zip))).Should().NotThrow();
    }

    [Fact]
    public async Task A_resumed_run_whose_package_became_format_2_fails_at_the_schema_phase()
    {
        await using var h = Host(sdkFree: true);
        var file = SourceSchemaFixture.Package(_root);
        // Started with no plan: the plan check stops the run at the schema phase, before any row.
        var runId = Guid.Parse((await ReadAsync(await StartAsync(h, null, file, dryRun: false), HttpStatusCode.Accepted))["runId"]!.GetValue<string>());
        (await WaitAsync(h, runId))["state"]!.GetValue<string>().Should().Be(MigrationRunStates.Failed);
        (await ReportAsync(h, runId))["issues"]!.AsArray().Should().Contain(i => i!["code"]!.GetValue<string>() == PlanCheckPhase.CheckCode);

        File.Copy(Format2Package(), file, overwrite: true);
        await ReadAsync(await h.SendAsync(HttpMethod.Post, $"admin/migrate/runs/{runId}/resume",
            new JsonObject { ["passphrase"] = Passphrase }.ToJsonString()), HttpStatusCode.Accepted);
        var status = await WaitAsync(h, runId);

        var message = SdkFreeMessages.MigrationFormat(2);
        status["state"]!.GetValue<string>().Should().Be(MigrationRunStates.Failed);
        status["message"]!.GetValue<string>().Should().Be(message);
        var issues = await new MigrationLedger(h.App.Services.GetRequiredService<Xrmd.Abstractions.IDbConnectionFactory>(), runId).IssuesAsync(1000, default);
        issues.Where(i => i.Code == SdkFreeMigrationCheck.ContentCode).Should().Equal(
            new MigrationIssue(SchemaPhase.PhaseOrder, MigrationIssue.Error, SdkFreeMigrationCheck.ContentCode, null, null, null, message));
        Convert.ToInt32(await h.ScalarAsync("SELECT COUNT(*) FROM data.account WHERE accountid = @id", ("@id", SourceSchemaFixture.Account1))).Should().Be(0);
    }

    [Fact]
    public async Task A_run_resumed_after_the_schema_phase_checks_its_replaced_package_before_any_phase()
    {
        await using var h = Host(sdkFree: true);
        var file = SourceSchemaFixture.Package(_root);
        var runId = Guid.Parse((await ReadAsync(await StartAsync(h, null, file, dryRun: false), HttpStatusCode.Accepted))["runId"]!.GetValue<string>());
        (await WaitAsync(h, runId))["state"]!.GetValue<string>().Should().Be(MigrationRunStates.Failed);
        // The run stopped after the schema phase: a resume starts at phase 3, past the schema phase.
        await h.ScalarAsync("UPDATE meta.migration_run SET phase = @phase WHERE runid = @run", ("@phase", SchemaPhase.PhaseOrder), ("@run", runId));
        var ledger = new MigrationLedger(h.App.Services.GetRequiredService<Xrmd.Abstractions.IDbConnectionFactory>(), runId);
        var phasesBefore = Convert.ToInt32(await h.ScalarAsync("SELECT COUNT(*) FROM meta.migration_phase WHERE runid = @run", ("@run", runId)));

        foreach (var (replacement, message) in new[] { (Build(_root), SdkFreeMessages.MigrationFormat(1)), (PluginPackage(), PluginContent) })
        {
            File.Copy(replacement, file, overwrite: true);
            await ReadAsync(await h.SendAsync(HttpMethod.Post, $"admin/migrate/runs/{runId}/resume",
                new JsonObject { ["passphrase"] = Passphrase }.ToJsonString()), HttpStatusCode.Accepted);
            var status = await WaitAsync(h, runId);

            status["state"]!.GetValue<string>().Should().Be(MigrationRunStates.Failed);
            status["message"]!.GetValue<string>().Should().Be(message);
            (await ledger.IssuesAsync(1000, default)).Where(i => i.Code == SdkFreeMigrationCheck.ContentCode && i.Message == message).Should().Equal(
                new MigrationIssue(SchemaPhase.PhaseOrder, MigrationIssue.Error, SdkFreeMigrationCheck.ContentCode, null, null, null, message));
            // No later phase ran: no phase row was added, and the run's phase is unchanged.
            Convert.ToInt32(await h.ScalarAsync("SELECT COUNT(*) FROM meta.migration_phase WHERE runid = @run", ("@run", runId))).Should().Be(phasesBefore);
            Convert.ToInt32(await h.ScalarAsync("SELECT phase FROM meta.migration_run WHERE runid = @run", ("@run", runId))).Should().Be(SchemaPhase.PhaseOrder);
        }
        Convert.ToInt32(await h.ScalarAsync("SELECT COUNT(*) FROM data.account WHERE accountid = @id", ("@id", SourceSchemaFixture.Account1))).Should().Be(0);
    }

    [Fact]
    public async Task On_the_Microsoft_SDK_formats_1_2_and_plugin_records_are_accepted()
    {
        await using var h = Host(sdkFree: false);
        foreach (var file in new[] { Build(_root), Format2Package(), PluginPackage() })
        {
            var packageId = await UploadAsync(h, file);
            foreach (var (id, path) in new[] { ((Guid?)packageId, (string?)null), (null, file) })
            {
                var started = await ReadAsync(await StartAsync(h, id, path, dryRun: true), HttpStatusCode.Accepted);
                var dryRunId = Guid.Parse(started["runId"]!.GetValue<string>());
                var status = await WaitAsync(h, dryRunId);
                status["state"]!.GetValue<string>().Should().BeOneOf(MigrationRunStates.Completed, MigrationRunStates.Failed);
                (await ReportAsync(h, dryRunId))["issues"]!.AsArray()
                    .Should().NotContain(i => i!["code"]!.GetValue<string>() == SdkFreeMigrationCheck.ContentCode);
            }
        }
        // The real run of the package with plug-in records starts too (the plan check then stops it, as without them).
        var real = await ReadAsync(await StartAsync(h, null, PluginPackage(), dryRun: false), HttpStatusCode.Accepted);
        (await WaitAsync(h, Guid.Parse(real["runId"]!.GetValue<string>())))["state"]!.GetValue<string>().Should().Be(MigrationRunStates.Failed);
        (await ReportAsync(h, Guid.Parse(real["runId"]!.GetValue<string>())))["issues"]!.AsArray()
            .Should().NotContain(i => i!["code"]!.GetValue<string>() == SdkFreeMigrationCheck.ContentCode);
    }
}
