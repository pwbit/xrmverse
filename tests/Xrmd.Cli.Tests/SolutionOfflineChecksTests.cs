using System.Text.Json;
using System.Text;
using FluentAssertions;
using Xrmd.Schema.Apps;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Cli.Tests;

/// <summary><c>xrmd solution scan</c> and <c>solution build --verify-folder</c>: the offline checks of a Git-connected solution (X.17c).</summary>
public sealed class SolutionOfflineChecksTests : IDisposable
{
    // Assembled so that this file itself holds no token-shaped literal.
    private const string Token = "ghp_" + "abcdefghijklmnopqrstuvwxyz0123456789";

    private readonly TestCli _cli = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "xrmd-offline-tests", Guid.NewGuid().ToString("N"));

    public SolutionOfflineChecksTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _cli.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private string Definition()
    {
        var path = Path.Combine(_root, "app.yaml");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "app-definitions", "project-tracker.yaml"), path, overwrite: true);
        return path;
    }

    private async Task<string> BuiltFolderAsync(string app)
    {
        var folder = Path.Combine(_root, "src");
        (await _cli.RunAsync("solution", "build", app, "--folder", folder)).Should().Be(0, _cli.Err.ToString());
        _cli.Out.GetStringBuilder().Clear();
        return folder;
    }

    private string Plain(string name, string content)
    {
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(folder, "WebResources"));
        File.WriteAllText(Path.Combine(folder, "WebResources", "x.js"), content);
        return folder;
    }

    [Fact]
    public async Task Scan_clean_folder_exits_0()
    {
        (await _cli.RunAsync("solution", "scan", Plain("clean", "var a = 1;\n"))).Should().Be(0, _cli.Err.ToString());
        _cli.Out.ToString().Should().Contain("No secrets");
    }

    [Fact]
    public async Task Scan_finding_exits_9_without_value()
    {
        var folder = Plain("dirty", $"// x\nvar t = '{Token}';\n");
        (await _cli.RunAsync("solution", "scan", folder)).Should().Be(ExitCodes.Differences);
        var text = _cli.Out.ToString() + _cli.Err;
        text.Should().Contain("WebResources/x.js").And.Contain(":2").And.Contain("githubToken");
        text.Should().NotContain(Token).And.NotContain("abcdefghij");
    }

    [Fact]
    public async Task Scan_json_lists_path_line_rule_without_value()
    {
        var folder = Plain("dirty", $"// x\nvar t = '{Token}';\n");
        (await _cli.RunAsync("-o", "json", "solution", "scan", folder)).Should().Be(ExitCodes.Differences);
        var raw = _cli.Out.ToString();
        raw.Should().NotContain(Token);
        var item = JsonDocument.Parse(raw).RootElement[0];
        item.GetProperty("path").GetString().Should().Be("WebResources/x.js");
        item.GetProperty("line").GetInt32().Should().Be(2);
        item.GetProperty("rule").GetString().Should().Be("githubToken");
    }

    [Fact]
    public async Task Scan_json_clean_is_an_empty_list()
    {
        (await _cli.RunAsync("-o", "json", "solution", "scan", Plain("clean", "ok\n"))).Should().Be(0);
        JsonDocument.Parse(_cli.Out.ToString()).RootElement.GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Scan_missing_folder_exits_2()
    {
        (await _cli.RunAsync("solution", "scan", Path.Combine(_root, "nope"))).Should().Be(ExitCodes.Usage);
    }

    [Fact]
    public async Task Verify_folder_matches_exits_0()
    {
        var app = Definition();
        var folder = await BuiltFolderAsync(app);
        (await _cli.RunAsync("solution", "build", app, "--verify-folder", folder)).Should().Be(0, _cli.Err.ToString());
        _cli.Out.ToString().Should().Contain("matches");
    }

    [Fact]
    public async Task Verify_folder_drift_exits_9_listing_components()
    {
        var app = Definition();
        var folder = await BuiltFolderAsync(app);
        var role = Directory.EnumerateFiles(Path.Combine(folder, "Roles")).First();
        File.Delete(role);
        (await _cli.RunAsync("solution", "build", app, "--verify-folder", folder)).Should().Be(ExitCodes.Differences);
        _cli.Out.ToString().Should().Contain("role:").And.Contain("not in the folder");
    }

    [Fact]
    public async Task Verify_folder_drift_json_lists_components()
    {
        var app = Definition();
        var folder = await BuiltFolderAsync(app);
        File.Delete(Directory.EnumerateFiles(Path.Combine(folder, "Roles")).First());
        (await _cli.RunAsync("-o", "json", "solution", "build", app, "--verify-folder", folder)).Should().Be(ExitCodes.Differences);
        JsonDocument.Parse(_cli.Out.ToString()).RootElement[0].GetString().Should().StartWith("role:");
    }

    [Fact]
    public async Task Verify_folder_cannot_combine_with_writing()
    {
        var app = Definition();
        (await _cli.RunAsync("solution", "build", app, "--verify-folder", _root, "--folder", Path.Combine(_root, "x"))).Should().Be(ExitCodes.Usage);
    }

    private static void WriteFolder(string dir, SourceFiles files)
    {
        foreach (var (path, bytes) in files)
        {
            var full = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
        }
    }

    [Fact]
    public async Task Verify_folder_changed_content_exits_9()
    {
        var app = Definition();
        var folder = await BuiltFolderAsync(app);
        var form = Directory.EnumerateFiles(Path.Combine(folder, "Entities"), "*.xml", SearchOption.AllDirectories).First(f => f.Contains("FormXml") && File.ReadAllText(f).Contains("<form>"));
        File.WriteAllText(form, File.ReadAllText(form).Replace("<form>", "<form><!-- drift -->", StringComparison.Ordinal));
        (await _cli.RunAsync("solution", "build", app, "--verify-folder", folder)).Should().Be(ExitCodes.Differences);
        _cli.Out.ToString().Should().Contain("form:").And.Contain("builds a different component");
    }

    private const string Extension = """
        solution:
          name: AcmeAccountExt
          displayName: Acme Account Extension
          version: 1.0.0.0
          publisher: { uniqueName: acme, displayName: Acme, prefix: ac, optionValuePrefix: 12000 }
        tables:
          - name: account
            existing: true
            columns:
              - { name: ac_segment, type: string, label: Segment }
            forms:
              main:
                tabs:
                  - label: General
                    sections:
                      - { label: Account, columns: 1, fields: [name, ac_segment] }
        app:
          name: ac_AccountExt
          displayName: Account Extension
          roles: [Salesperson]
          navigation:
            - area: Accounts
              groups:
                - group: Customers
                  items: [account]
        """;

    private static OrgSnapshot AccountOrg(SourceFiles? export = null) =>
        new(new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase)
            {
                ["account"] = new("account", "Account", "Account", "Accounts", null, "UserOwned", "accountid", "name", "accounts", false,
                    new Dictionary<string, OrgColumn>(StringComparer.OrdinalIgnoreCase) { ["name"] = new("name", "Name", "String", []) }, [], []),
            },
            [new OrgRole(Guid.Parse("22222222-2222-2222-2222-222222222222"), "Salesperson")], new OrgSolution("AcmeAccountExt", false, export));

    /// <summary>A repository the server generated: the folder, app.yaml and app.lock with the organization facts.</summary>
    private string ServerRepository(out string app, out string folder)
    {
        var definition = AppYaml.Read(Extension);
        var export = AppSolutionBuilder.Folder(AppResolver.Resolve(definition, AccountOrg()));
        app = Path.Combine(_root, "app.yaml");
        File.WriteAllText(app, Extension);
        folder = Path.Combine(_root, "src");
        WriteFolder(folder, export);
        var lockPath = Path.Combine(_root, "app.lock");
        File.WriteAllText(lockPath, AppFolderVerifier.Lock("AcmeAccountExt", "org.example.com", Guid.NewGuid(), definition, AccountOrg(export), [], new Dictionary<string, string>()).Write());
        return lockPath;
    }

    [Fact]
    public async Task Verify_folder_with_existing_table_matches_through_app_lock()
    {
        ServerRepository(out var app, out var folder);
        (await _cli.RunAsync("solution", "build", app, "--verify-folder", folder)).Should().Be(0, _cli.Err.ToString());
    }

    [Fact]
    public async Task Verify_folder_with_existing_table_without_lock_exits_2()
    {
        File.Delete(ServerRepository(out var app, out var folder));
        (await _cli.RunAsync("solution", "build", app, "--verify-folder", folder)).Should().Be(ExitCodes.Usage);
    }

    [Fact]
    public async Task Verify_folder_with_a_hand_edited_snapshot_exits_2_with_a_clear_message()
    {
        var lockPath = ServerRepository(out var app, out var folder);
        // Two tables with one name and a role that is null: a hand edit, not what a server writes.
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(lockPath))!;
        var tables = node["snapshot"]!["tables"]!.AsArray();
        tables.Add(tables[0]!.DeepClone());
        File.WriteAllText(lockPath, node.ToJsonString());

        (await _cli.RunAsync("solution", "build", app, "--verify-folder", folder)).Should().Be(ExitCodes.Usage);
        _cli.Err.ToString().Should().Contain("app.lock").And.Contain("snapshot of the wrong shape").And.Contain("twice");

        node["snapshot"]!["roles"] = new System.Text.Json.Nodes.JsonArray((System.Text.Json.Nodes.JsonNode?)null);
        tables.RemoveAt(1);
        File.WriteAllText(lockPath, node.ToJsonString());
        _cli.Err.GetStringBuilder().Clear();
        (await _cli.RunAsync("solution", "build", app, "--verify-folder", folder)).Should().Be(ExitCodes.Usage);
        _cli.Err.ToString().Should().Contain("a role is incomplete");
    }

    [Fact]
    public async Task Verify_folder_excuses_kept_components_of_app_lock_and_not_without_it()
    {
        // The server kept a main form (an event handler app.yaml cannot hold): the folder has it, the build does not.
        var app = Definition();
        var export = AppSolutionBuilder.Folder(AppYaml.Read(File.ReadAllText(app)));
        var form = export.Keys.Single(p => p.StartsWith("Entities/ac_project/FormXml/main/", StringComparison.Ordinal));
        var edited = new SourceFiles();
        foreach (var (p, bytes) in export)
            edited.Add(p, p == form ? Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("<form>", "<form><events><event name=\"onload\" application=\"false\" active=\"false\"><Handlers><Handler functionName=\"a.b\" libraryName=\"ac_/main.js\" handlerUniqueId=\"{0c3d5e0a-1111-4a2b-9c3d-000000000001}\" enabled=\"true\" parameters=\"\" passExecutionContext=\"true\" /></Handlers></event></events>", StringComparison.Ordinal)) : bytes);
        var org = new OrgSnapshot(new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase), [], new OrgSolution("ProjectTracker", false, edited));
        var description = AppDescriber.Describe(edited, org);
        File.WriteAllText(app, AppYamlWriter.Write(description.Definition));
        var folder = Path.Combine(_root, "src");
        WriteFolder(folder, edited);

        (await _cli.RunAsync("solution", "build", app, "--verify-folder", folder)).Should().Be(ExitCodes.Differences);
        _cli.Out.ToString().Should().Contain("form:ac_project|main: in the folder, not built from app.yaml");

        var lockPath = Path.Combine(_root, "app.lock");
        File.WriteAllText(lockPath, AppFolderVerifier.Lock("ProjectTracker", "org.example.com", Guid.NewGuid(), description.Definition, org,
            description.Kept.Select(k => k.Component).Concat(description.Rewritten), new Dictionary<string, string>()).Write());
        _cli.Out.GetStringBuilder().Clear();
        (await _cli.RunAsync("solution", "build", app, "--verify-folder", folder)).Should().Be(0, _cli.Err.ToString());
    }
}
