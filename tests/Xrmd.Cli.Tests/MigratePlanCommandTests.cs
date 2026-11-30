using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Xrmd.Migration.Tests;

namespace Xrmd.Cli.Tests;

/// <summary>
/// <c>xrmd migrate import --dry-run --plan-out p.yaml [--plan p.yaml]</c> (migration scenarios spec §5.2): the plan a dry run of a data-only
/// package wrote is saved to a file, and a plan file is sent with the start of a run.
/// </summary>
[Collection("migrate-import")]
public sealed class MigratePlanCommandTests : IDisposable
{
    private const string Url = "http://xrmd.test:5000";
    private static readonly Guid PackageId = Guid.Parse("33333333-3333-3333-3333-333333333334");
    private static readonly Guid RunId = Guid.Parse("44444444-4444-4444-4444-444444444445");
    private const string PlanText = "version: 1\npackage: { source: x, createdOn: 2026-11-28T09:00:00Z, sha256: aa }\ntarget: { organization: o, checkedOn: 2026-11-28T09:00:00Z }\ncomponents: []\n";

    private readonly string _root = Directory.CreateTempSubdirectory("xrmd-plan-cli-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static Func<HttpRequestMessage, HttpResponseMessage> Server(Action<JsonNode?> started) => req =>
    {
        var path = req.RequestUri!.AbsolutePath;
        var method = req.Method.Method;
        if (path == "/admin/migrate/packages" && method == "POST") return FakeHandler.Json(HttpStatusCode.Created, $$"""{"packageId":"{{PackageId}}"}""");
        if (path.StartsWith($"/admin/migrate/packages/{PackageId}/chunks/", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NoContent);
        if (path == $"/admin/migrate/packages/{PackageId}/complete") return FakeHandler.Json(HttpStatusCode.OK, $$"""{"packageId":"{{PackageId}}","state":"complete"}""");
        if (path == "/admin/migrate/runs" && method == "POST")
        {
            started(JsonNode.Parse(req.Content!.ReadAsStringAsync().Result));
            return FakeHandler.Json(HttpStatusCode.Accepted, $$"""{"runId":"{{RunId}}","asyncOperationId":"{{Guid.NewGuid()}}","dryRun":true}""");
        }
        if (path == $"/admin/migrate/packages/{PackageId}/diff-solution" && method == "POST")
        {
            started(JsonNode.Parse(req.Content!.ReadAsStringAsync().Result));
            return FakeHandler.Json(HttpStatusCode.OK, new JsonObject
            {
                ["solutions"] = new JsonArray(
                    new JsonObject { ["uniqueName"] = "contosoMigrationDiff", ["version"] = "1.20261128.900.0", ["fileName"] = "contosoMigrationDiff_1_20261128_900_0.zip", ["content"] = Convert.ToBase64String("zip-1"u8.ToArray()) },
                    new JsonObject { ["uniqueName"] = "XrmverseMigrationArchive", ["version"] = "1.20261128.900.0", ["fileName"] = "XrmverseMigrationArchive_1_20261128_900_0.zip", ["content"] = Convert.ToBase64String("zip-2"u8.ToArray()) }),
            }.ToJsonString());
        }
        if (path == $"/admin/migrate/runs/{RunId}" && method == "GET")
            return FakeHandler.Json(HttpStatusCode.OK, $$"""{"runId":"{{RunId}}","state":"completed","phase":1,"phases":["verify","dry-run"]}""");
        if (path == $"/admin/migrate/runs/{RunId}/report")
            return FakeHandler.Json(HttpStatusCode.OK, new JsonObject
            {
                ["runId"] = RunId.ToString(), ["state"] = "completed", ["dryRun"] = true, ["hasErrors"] = false, ["tables"] = new JsonArray(),
                ["issues"] = new JsonArray(), ["issuesTruncated"] = false, ["lookupsNulled"] = new JsonArray(), ["users"] = new JsonObject(),
                ["mappedTables"] = new JsonArray(), ["archiveCandidates"] = new JsonArray(), ["maps"] = new JsonArray(), ["phases"] = new JsonArray(),
                ["plan"] = PlanText,
            }.ToJsonString());
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    };

    private static async Task<TestCli> CliAsync(Action<JsonNode?> started)
    {
        var cli = new TestCli(Server(started)) { IsInputTty = false };
        cli.Vars["XRMD_MIGRATE_PASSPHRASE"] = SyntheticPackage.Passphrase;
        (await cli.LoginDevAsync(Url)).Should().Be(0, cli.Err.ToString());
        return cli;
    }

    [Fact]
    public async Task Dry_run_writes_the_plan_to_plan_out()
    {
        var file = SyntheticPackage.BuildFile(_root);
        var output = Path.Combine(_root, "plan.yaml");
        using var cli = await CliAsync(_ => { });

        (await cli.RunAsync("migrate", "import", file, "--dry-run", "--plan-out", output)).Should().Be(0, cli.Err.ToString());

        (await File.ReadAllTextAsync(output)).Should().Be(PlanText);
        cli.Err.ToString().Should().Contain(output);
    }

    [Fact]
    public async Task Plan_file_is_sent_with_the_start()
    {
        var file = SyntheticPackage.BuildFile(_root);
        var plan = Path.Combine(_root, "decided.yaml");
        await File.WriteAllTextAsync(plan, PlanText);
        JsonNode? body = null;
        using var cli = await CliAsync(b => body = b);

        (await cli.RunAsync("migrate", "import", file, "--dry-run", "--plan", plan)).Should().Be(0, cli.Err.ToString());

        body!["plan"]!.GetValue<string>().Should().Be(PlanText);
    }

    [Fact]
    public async Task Invalid_plan_file_exits_2_before_anything_is_sent()
    {
        var file = SyntheticPackage.BuildFile(_root);
        var plan = Path.Combine(_root, "bad.yaml");
        await File.WriteAllTextAsync(plan, "version: 1\ncomponents:\n  - { kind: table, name: x, create: maybe }\n");
        var sent = false;
        using var cli = await CliAsync(_ => sent = true);

        (await cli.RunAsync("migrate", "import", file, "--dry-run", "--plan", plan)).Should().Be(2);

        sent.Should().BeFalse();
        cli.Err.ToString().Should().Contain("maybe");
    }

    [Fact]
    public async Task Plan_out_needs_a_dry_run()
    {
        var file = SyntheticPackage.BuildFile(_root);
        using var cli = await CliAsync(_ => { });
        (await cli.RunAsync("migrate", "import", file, "--plan-out", Path.Combine(_root, "p.yaml"))).Should().Be(2);
    }

    [Fact]
    public async Task Diff_solution_writes_the_files_and_prints_the_imports_in_order()
    {
        var file = SyntheticPackage.BuildFile(_root);
        var plan = Path.Combine(_root, "decided.yaml");
        await File.WriteAllTextAsync(plan, PlanText);
        var output = Path.Combine(_root, "diff");
        JsonNode? body = null;
        using var cli = await CliAsync(b => body = b);

        (await cli.RunAsync("migrate", "diff-solution", file, "--plan", plan, "--out", output)).Should().Be(0, cli.Err.ToString());

        body!["plan"]!.GetValue<string>().Should().Be(PlanText);
        (await File.ReadAllBytesAsync(Path.Combine(output, "contosoMigrationDiff_1_20261128_900_0.zip"))).Should().Equal("zip-1"u8.ToArray());
        File.Exists(Path.Combine(output, "XrmverseMigrationArchive_1_20261128_900_0.zip")).Should().BeTrue();
        var err = cli.Err.ToString();
        err.IndexOf("xrmd solution import " + Path.Combine(output, "contosoMigrationDiff"), StringComparison.Ordinal)
            .Should().BeLessThan(err.IndexOf("XrmverseMigrationArchive_1", StringComparison.Ordinal)).And.BeGreaterThan(-1);
    }

    [Fact]
    public async Task Diff_solution_needs_a_plan()
    {
        var file = SyntheticPackage.BuildFile(_root);
        using var cli = await CliAsync(_ => { });
        (await cli.RunAsync("migrate", "diff-solution", file, "--out", Path.Combine(_root, "d"))).Should().Be(2);
    }
}
