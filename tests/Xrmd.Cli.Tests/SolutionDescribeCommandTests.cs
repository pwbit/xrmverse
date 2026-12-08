using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xrmd.Cli.Apps;
using Xrmd.Schema.Apps;
using Xrmd.TestSupport;

namespace Xrmd.Cli.Tests;

/// <summary><c>xrmd solution describe</c> (X.15c) against a scripted organization that holds the built project tracker.</summary>
public sealed class SolutionDescribeCommandTests : IDisposable
{
    private const string OrgUrl = "http://xrmd.test:5000";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "xrmd-describe-tests", Guid.NewGuid().ToString("N"));

    public SolutionDescribeCommandTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private static AppDefinition Tracker() =>
        AppYaml.Read(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "app-definitions", "project-tracker.yaml")));

    /// <summary>The tracker's zip with its project main form given an event handler and its task quick find given one more column.</summary>
    private static byte[] Exported()
    {
        var zip = AppSolutionBuilder.Zip(Tracker());
        using var input = new MemoryStream(zip);
        using var output = new MemoryStream();
        using (var source = new System.IO.Compression.ZipArchive(input))
        using (var target = new System.IO.Compression.ZipArchive(output, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            foreach (var entry in source.Entries)
            {
                using var reader = new StreamReader(entry.Open());
                var text = reader.ReadToEnd();
                if (entry.FullName == "customizations.xml")
                {
                    var form = AppIds.Of("ac", "form", "ac_project|main").ToString("B");
                    text = Regex.Replace(text, $@"(<formid>{Regex.Escape(form)}</formid>\s*<form>)",
                        "$1<events><event name=\"onload\" application=\"false\" active=\"false\" /></events>");
                    var quickFind = AppIds.Of("ac", "view-generated", "ac_task|quickfind").ToString("B");
                    var start = text.IndexOf(quickFind, StringComparison.Ordinal);
                    var cell = text.IndexOf("<cell name=\"ac_name\" width=\"300\" />", start, StringComparison.Ordinal);
                    text = text[..cell] + "<cell name=\"ac_name\" width=\"300\" /><cell name=\"ac_duedate\" width=\"100\" />" + text[(cell + "<cell name=\"ac_name\" width=\"300\" />".Length)..];
                }
                using var writer = new StreamWriter(target.CreateEntry(entry.FullName).Open(), new UTF8Encoding(false));
                writer.Write(text);
            }
        return output.ToArray();
    }

    private static async Task<TestCli> OrgCliAsync(bool present = true, bool managed = false)
    {
        var exported = Convert.ToBase64String(Exported());
        var cli = new TestCli(request =>
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
            if (url.Contains("RelationshipDefinitions?")) return FakeHandler.Json(HttpStatusCode.OK, """{"value":[]}""");
            if (url.Contains("businessunits")) return FakeHandler.Json(HttpStatusCode.OK, """{"value":[{"businessunitid":"11111111-1111-1111-1111-111111111111"}]}""");
            if (url.Contains("roles?")) return FakeHandler.Json(HttpStatusCode.OK, """{"value":[{"roleid":"22222222-2222-2222-2222-222222222222","name":"Salesperson"}]}""");
            if (url.Contains("solutions?"))
                return FakeHandler.Json(HttpStatusCode.OK, present
                    ? $$"""{"value":[{"uniquename":"ProjectTracker","ismanaged":{{(managed ? "true" : "false")}}}]}"""
                    : """{"value":[]}""");
            if (url.EndsWith("/ExportSolution", StringComparison.Ordinal))
                return FakeHandler.Json(HttpStatusCode.OK, $$"""{"ExportSolutionFile":"{{exported}}"}""");
            // The tables of the solution are its own: their metadata is not needed to describe them (absent here).
            return FakeHandler.Json(HttpStatusCode.NotFound, """{"error":{"code":"0x80060888","message":"not found"}}""");
        });
        (await cli.RunAsync("auth", "login", "--url", OrgUrl, "--profile", "org", "--mode", "dev")).Should().Be(0, cli.Err.ToString());
        return cli;
    }

    [Fact]
    public async Task Describe_without_profile_exits_3()
    {
        using var cli = await OrgCliAsync();
        (await cli.RunAsync("solution", "describe", "ProjectTracker")).Should().Be(ExitCodes.Auth);
        cli.Err.ToString().Should().Contain("--profile");
        cli.Handler.Requests.Should().NotContain(r => r.RequestUri!.AbsolutePath.Contains("/api/data/"));
    }

    [Fact]
    public async Task Describe_writes_yaml_and_lists_kept_on_stderr()
    {
        using var cli = await OrgCliAsync();
        var file = Path.Combine(_root, "app.yaml");
        (await cli.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker", "--out", file)).Should().Be(0, cli.Err.ToString());

        var described = AppYaml.Read(File.ReadAllText(file));
        described.Ui["ac_project"].Main.Should().BeNull("the form with an event handler is kept");
        described.Ui["ac_project"].QuickCreate!.Id.Should().Be(AppIds.Of("ac", "form", "ac_project|quick"));
        described.Ui["ac_task"].GeneratedViewIds!.QuickFind.Should().Be(AppIds.Of("ac", "view-generated", "ac_task|quickfind"));
        cli.Out.ToString().Should().BeEmpty();
        cli.Err.ToString().Should().Contain("kept       form:ac_project|main: the round trip changes it")
            .And.Contain("rewritten  generated-view:ac_task|quickfind")
            .And.Contain("1 kept").And.Contain("1 rewritten");
        // The organization is only read: GETs and the export of the solution.
        cli.Handler.Requests.Where(r => r.RequestUri!.AbsolutePath.Contains("/api/data/")).Should()
            .OnlyContain(r => r.Method == HttpMethod.Get || r.RequestUri!.AbsolutePath.EndsWith("/ExportSolution", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Describe_without_out_writes_the_yaml_to_stdout()
    {
        using var cli = await OrgCliAsync();
        (await cli.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker")).Should().Be(0, cli.Err.ToString());
        AppYaml.Read(cli.Out.ToString()).Solution.Name.Should().Be("ProjectTracker");
    }

    [Fact]
    public async Task Describe_json_lists_kept_and_rewritten()
    {
        using var cli = await OrgCliAsync();
        (await cli.RunAsync("-o", "json", "--profile", "org", "solution", "describe", "ProjectTracker")).Should().Be(0, cli.Err.ToString());

        var result = JsonDocument.Parse(cli.Out.ToString()).RootElement;
        var kept = result.GetProperty("kept").EnumerateArray().ToList();
        kept.Should().ContainSingle();
        kept[0].GetProperty("component").GetString().Should().Be("form:ac_project|main");
        kept[0].GetProperty("reason").GetString().Should().NotBeNullOrWhiteSpace();
        result.GetProperty("rewritten").EnumerateArray().Select(e => e.GetString()).Should().Equal("generated-view:ac_task|quickfind");
        AppYaml.Read(result.GetProperty("yaml").GetString()!).App.Name.Should().Be("ac_ProjectTracker");
    }

    [Fact]
    public async Task Out_existing_file_needs_force()
    {
        using var cli = await OrgCliAsync();
        var file = Path.Combine(_root, "app.yaml");
        File.WriteAllText(file, "# mine\n");

        (await cli.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker", "--out", file)).Should().Be(ExitCodes.Usage);
        cli.Err.ToString().Should().Contain("--force");
        File.ReadAllText(file).Should().Be("# mine\n");

        (await cli.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker", "--out", file, "--force")).Should().Be(0, cli.Err.ToString());
        AppYaml.Read(File.ReadAllText(file)).Solution.Name.Should().Be("ProjectTracker");
    }

    [Fact]
    public async Task Out_that_cannot_be_written_exits_2_and_leaves_no_temporary_file()
    {
        using var cli = await OrgCliAsync();
        var file = Path.Combine(_root, "missing-folder", "app.yaml");
        (await cli.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker", "--out", file)).Should().Be(ExitCodes.Usage);
        cli.Err.ToString().Should().Contain("Cannot access").And.Contain("app.yaml");

        var written = Path.Combine(_root, "app.yaml");
        (await cli.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker", "--out", written)).Should().Be(0, cli.Err.ToString());
        Directory.GetFiles(_root).Select(Path.GetFileName).Should().Equal(["app.yaml"], "the file is written through a temporary file moved into place");
    }

    [Fact]
    public async Task Missing_or_managed_solution_exits_2()
    {
        using (var missing = await OrgCliAsync(present: false))
        {
            (await missing.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker")).Should().Be(ExitCodes.Usage);
            missing.Err.ToString().Should().Contain("not in the organization");
        }
        using var managed = await OrgCliAsync(managed: true);
        (await managed.RunAsync("--profile", "org", "solution", "describe", "ProjectTracker")).Should().Be(ExitCodes.Usage);
        managed.Err.ToString().Should().Contain("'ProjectTracker' is managed: describe the unmanaged solution that layers on it");
    }

    [Fact]
    public void Tables_of_an_export_are_its_entities_and_what_it_names()
    {
        var export = AppSolutionBuilder.Folder(Tracker());
        OrgSnapshotLoader.TablesOf(export).Should().Equal("ac_project", "ac_task", "contact");
    }
}
