using System.Net;
using System.Text.Json;
using FluentAssertions;
using Xrmd.Schema.Apps;

namespace Xrmd.Cli.Tests;

/// <summary><c>xrmd solution build</c> (offline): an app definition into a solution zip and a source folder (X.15a).</summary>
public sealed class SolutionBuildCommandTests : IDisposable
{
    private readonly TestCli _cli = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "xrmd-build-tests", Guid.NewGuid().ToString("N"));

    public SolutionBuildCommandTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _cli.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private string Valid()
    {
        var path = Path.Combine(_root, "app.yaml");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "app-definitions", "project-tracker.yaml"), path, overwrite: true);
        return path;
    }

    private string Invalid()
    {
        var path = Path.Combine(_root, "bad.yaml");
        File.WriteAllText(path, "solution:\n  name: [unclosed\n");
        return path;
    }

    [Fact]
    public async Task Check_valid_definition_exits_0_and_writes_nothing()
    {
        (await _cli.RunAsync("solution", "build", Valid(), "--check")).Should().Be(0, _cli.Err.ToString());
        _cli.Out.ToString().Should().Contain("ProjectTracker");
        Directory.EnumerateFileSystemEntries(_root).Should().ContainSingle("only the definition itself");
    }

    [Fact]
    public async Task Check_invalid_definition_exits_2_with_line_and_column()
    {
        var file = Invalid();
        (await _cli.RunAsync("solution", "build", file, "--check")).Should().Be(ExitCodes.Usage);
        _cli.Err.ToString().Should().MatchRegex(@"bad\.yaml line \d+, column \d+: ");
    }

    [Fact]
    public async Task Json_errors_list()
    {
        (await _cli.RunAsync("-o", "json", "solution", "build", Invalid(), "--check")).Should().Be(ExitCodes.Usage);
        var error = JsonDocument.Parse(_cli.Out.ToString()).RootElement.GetProperty("errors")[0];
        error.GetProperty("line").GetInt64().Should().BeGreaterThan(0);
        error.GetProperty("column").GetInt64().Should().BeGreaterThan(0);
        error.GetProperty("message").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Folder_and_out_are_written()
    {
        var folder = Path.Combine(_root, "src");
        var zip = Path.Combine(_root, "app.zip");
        (await _cli.RunAsync("-o", "json", "solution", "build", Valid(), "--folder", folder, "--out", zip)).Should().Be(0, _cli.Err.ToString());
        File.Exists(Path.Combine(folder, "Other", "Solution.xml")).Should().BeTrue();
        File.ReadAllBytes(zip).Length.Should().BeGreaterThan(0);
        var result = JsonDocument.Parse(_cli.Out.ToString()).RootElement;
        result.GetProperty("solution").GetString().Should().Be("ProjectTracker");
        result.GetProperty("version").GetString().Should().Be("1.0.0.0");
        result.GetProperty("bytes").GetInt64().Should().Be(new FileInfo(zip).Length);
        var components = result.GetProperty("components");
        components.GetProperty("tables").GetInt32().Should().BeGreaterThan(0);
        components.GetProperty("apps").GetInt32().Should().Be(1);
        components.GetProperty("roles").GetInt32().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Nothing_to_write_exits_2()
    {
        (await _cli.RunAsync("solution", "build", Valid())).Should().Be(ExitCodes.Usage);
        _cli.Err.ToString().Should().Contain("nothing to write");
    }

    [Fact]
    public async Task Non_empty_folder_follows_unpack_rules()
    {
        var other = Path.Combine(_root, "other");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "notes.txt"), "mine");
        (await _cli.RunAsync("solution", "build", Valid(), "--folder", other)).Should().Be(ExitCodes.Usage);
        File.Exists(Path.Combine(other, "Other", "Solution.xml")).Should().BeFalse();

        var own = Path.Combine(_root, "own");
        (await _cli.RunAsync("solution", "build", Valid(), "--folder", own)).Should().Be(0, _cli.Err.ToString());
        File.WriteAllText(Path.Combine(own, "README.md"), "kept");
        (await _cli.RunAsync("solution", "build", Valid(), "--folder", own)).Should().Be(0, _cli.Err.ToString());
        File.ReadAllText(Path.Combine(own, "README.md")).Should().Be("kept");
    }

    [Fact]
    public async Task Out_alone_writes_the_zip_only()
    {
        var zip = Path.Combine(_root, "only.zip");
        (await _cli.RunAsync("solution", "build", Valid(), "--out", zip)).Should().Be(0, _cli.Err.ToString());
        File.ReadAllBytes(zip).Length.Should().BeGreaterThan(0);
        Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName).Should().BeEquivalentTo(["app.yaml", "only.zip"], "no folder is written");
    }

    [Fact]
    public async Task Missing_input_file_exits_2()
    {
        (await _cli.RunAsync("solution", "build", Path.Combine(_root, "missing.yaml"), "--check")).Should().Be(ExitCodes.Usage);
        _cli.Err.ToString().Should().Contain("missing.yaml");
    }

    [Fact]
    public async Task Check_with_out_or_folder_exits_2_and_writes_nothing()
    {
        var zip = Path.Combine(_root, "never.zip");
        var folder = Path.Combine(_root, "never");
        (await _cli.RunAsync("solution", "build", Valid(), "--check", "--out", zip)).Should().Be(ExitCodes.Usage);
        _cli.Err.ToString().Should().Contain("--check");
        (await _cli.RunAsync("solution", "build", Valid(), "--check", "--folder", folder)).Should().Be(ExitCodes.Usage);
        File.Exists(zip).Should().BeFalse();
        Directory.Exists(folder).Should().BeFalse();
    }

    // ---- X.15b: --profile, --check against the organization, --diff --------------------------------------------------

    private const string OrgUrl = "http://xrmd.test:5000";

    private const string Account = """
        {"LogicalName":"account","SchemaName":"Account","EntitySetName":"accounts","OwnershipType":"UserOwned","PrimaryIdAttribute":"accountid",
         "PrimaryNameAttribute":"name","IsActivity":false,"DisplayName":{"UserLocalizedLabel":{"Label":"Account"}},
         "DisplayCollectionName":{"UserLocalizedLabel":{"Label":"Accounts"}}}
        """;

    private const string Attributes = """
        {"value":[{"LogicalName":"name","SchemaName":"Name","AttributeType":"String"},{"LogicalName":"telephone1","SchemaName":"Telephone1","AttributeType":"String"}]}
        """;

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
            views:
              - { name: Acme Accounts, columns: [name, ac_segment], sort: [{ column: name }] }
        roles:
          - name: Acme Account Reader
            privileges:
              account: { read: organization }
        app:
          name: ac_AccountExt
          displayName: Account Extension
          roles: [Acme Account Reader, Salesperson]
          navigation:
            - area: Accounts
              groups:
                - group: Customers
                  items: [account]
        """;

    private string ExtensionFile(string? yaml = null)
    {
        var path = Path.Combine(_root, "ext.yaml");
        File.WriteAllText(path, yaml ?? Extension);
        return path;
    }

    /// <summary>The organization's export of AcmeAccountExt: the zip an import of <paramref name="yaml"/> would have left (null: the solution is not there).</summary>
    private static string? ExportOf(string? yaml)
    {
        if (yaml is null) return null;
        var org = new OrgSnapshot(
            new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase)
            {
                ["account"] = new("account", "Account", "Account", "Accounts", null, "UserOwned", "accountid", "name", "accounts", false,
                    new Dictionary<string, OrgColumn>(StringComparer.OrdinalIgnoreCase) { ["name"] = new("name", "Name", "String", []), ["telephone1"] = new("telephone1", "Telephone1", "String", []) },
                    [], []),
            },
            [new OrgRole(Guid.Parse("22222222-2222-2222-2222-222222222222"), "Salesperson")], null);
        return Convert.ToBase64String(AppSolutionBuilder.Zip(AppResolver.Resolve(AppYaml.Read(yaml), org)));
    }

    private async Task<TestCli> OrgCliAsync(string? solutionInOrganization = null, bool managed = false, string ownership = "UserOwned", bool contact = false,
        Func<string, HttpResponseMessage?>? intercept = null)
    {
        var exported = ExportOf(solutionInOrganization);
        var cli = new TestCli(request =>
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
            if (intercept?.Invoke(url) is { } answer) return answer;
            if (url.EndsWith("/WhoAmI", StringComparison.Ordinal))
                return FakeHandler.Json(HttpStatusCode.OK, $$"""{"UserId":"33333333-3333-3333-3333-333333333333","BusinessUnitId":"11111111-1111-1111-1111-111111111111","OrganizationId":"{{OrganizationId}}"}""");
            if (url.EndsWith("/ImportSolution", StringComparison.Ordinal) || url.EndsWith("/PublishAllXml", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (url.Contains("EntityDefinitions(LogicalName='account')/Attributes")) return FakeHandler.Json(HttpStatusCode.OK, Attributes);
            if (url.Contains("RelationshipDefinitions?"))
                return FakeHandler.Json(HttpStatusCode.OK, contact
                    ? """{"value":[{"SchemaName":"contact_customer_accounts","ReferencedEntity":"account","ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}"""
                    : """{"value":[]}""");
            if (url.Contains("EntityDefinitions(LogicalName='account')")) return FakeHandler.Json(HttpStatusCode.OK, Account.Replace("\"UserOwned\"", $"\"{ownership}\""));
            if (contact && url.Contains("EntityDefinitions(LogicalName='contact')/Attributes")) return FakeHandler.Json(HttpStatusCode.OK, Attributes);
            if (contact && url.Contains("EntityDefinitions(LogicalName='contact')"))
                return FakeHandler.Json(HttpStatusCode.OK, Account.Replace("\"account\"", "\"contact\"").Replace("\"Account\"", "\"Contact\"").Replace("accounts", "contacts").Replace("accountid", "contactid"));
            if (contact && url.Contains("savedqueries"))
                return FakeHandler.Json(HttpStatusCode.OK, """{"value":[{"name":"Active Contacts","savedqueryid":"0f0f0f0f-1111-2222-3333-444444444444"}]}""");
            if (url.Contains("businessunits")) return FakeHandler.Json(HttpStatusCode.OK, """{"value":[{"businessunitid":"11111111-1111-1111-1111-111111111111"}]}""");
            if (url.Contains("roles?")) return FakeHandler.Json(HttpStatusCode.OK, """{"value":[{"roleid":"22222222-2222-2222-2222-222222222222","name":"Salesperson"}]}""");
            if (url.Contains("solutions?"))
                return FakeHandler.Json(HttpStatusCode.OK, exported is null && !managed
                    ? """{"value":[]}"""
                    : $$"""{"value":[{"uniquename":"AcmeAccountExt","ismanaged":{{(managed ? "true" : "false")}}}]}""");
            if (url.EndsWith("/ExportSolution", StringComparison.Ordinal))
                return FakeHandler.Json(HttpStatusCode.OK, $$"""{"ExportSolutionFile":"{{exported}}"}""");
            return FakeHandler.Json(HttpStatusCode.NotFound, """{"error":{"code":"0x80060888","message":"not found"}}""");
        });
        (await cli.RunAsync("auth", "login", "--url", OrgUrl, "--profile", "org", "--mode", "dev")).Should().Be(0, cli.Err.ToString());
        return cli;
    }

    [Fact]
    public async Task Unresolved_without_profile_exits_2_with_line()
    {
        (await _cli.RunAsync("solution", "build", ExtensionFile(), "--check")).Should().Be(ExitCodes.Usage);
        _cli.Err.ToString().Should().MatchRegex(@"ext\.yaml line \d+, column \d+: 'account' is not in the definition; build with --profile <org>");
        (await _cli.RunAsync("solution", "build", ExtensionFile(), "--out", Path.Combine(_root, "x.zip"))).Should().Be(ExitCodes.Usage);
        File.Exists(Path.Combine(_root, "x.zip")).Should().BeFalse();
    }

    [Fact]
    public async Task Check_with_profile_exits_0_when_everything_resolves()
    {
        using var cli = await OrgCliAsync();
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--check")).Should().Be(0, cli.Err.ToString());
        cli.Out.ToString().Should().Contain("is valid").And.Contain("against the organization");
        // The organization is only read: GETs and the export of the solution.
        cli.Handler.Requests.Where(r => r.RequestUri!.AbsolutePath.Contains("/api/data/")).Should()
            .OnlyContain(r => r.Method == HttpMethod.Get || r.RequestUri!.AbsolutePath.EndsWith("/ExportSolution", StringComparison.Ordinal));
    }

    private string ExtensionWithContactSubgrid() => ExtensionFile(Extension.Replace(
        "              - { label: Account, columns: 1, fields: [name, ac_segment] }",
        "              - { label: Account, columns: 1, fields: [name, ac_segment] }\n" +
        "              - { label: Contacts, subgrid: { table: contact, relationship: contact_customer_accounts, view: Active Contacts } }"));

    [Fact]
    public async Task A_subgrid_of_an_organization_view_checks_and_builds_with_its_id()
    {
        using var cli = await OrgCliAsync(contact: true);
        var file = ExtensionWithContactSubgrid();
        (await cli.RunAsync("--profile", "org", "solution", "build", file, "--check")).Should().Be(0, cli.Err.ToString());
        var zip = Path.Combine(_root, "sub.zip");
        (await cli.RunAsync("--profile", "org", "solution", "build", file, "--out", zip)).Should().Be(0, cli.Err.ToString());
        using var archive = System.IO.Compression.ZipFile.OpenRead(zip);
        using var reader = new StreamReader(archive.GetEntry("customizations.xml")!.Open());
        reader.ReadToEnd().Should().Contain("{0f0f0f0f-1111-2222-3333-444444444444}");
    }

    [Fact]
    public async Task An_unsupported_ownership_fails_check_and_build_alike()
    {
        using var cli = await OrgCliAsync(ownership: "None");
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--check")).Should().Be(ExitCodes.Usage);
        cli.Err.ToString().Should().Contain("ext.yaml line").And.Contain("ownership 'None'");
        var zip = Path.Combine(_root, "none.zip");
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--out", zip)).Should().Be(ExitCodes.Usage);
        File.Exists(zip).Should().BeFalse();
    }

    [Fact]
    public async Task Check_with_profile_exits_2_when_the_organization_lacks_a_column()
    {
        using var cli = await OrgCliAsync();
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(Extension.Replace("fields: [name, ac_segment]", "fields: [name, nothing_here, ac_segment]")), "--check"))
            .Should().Be(ExitCodes.Usage);
        cli.Err.ToString().Should().Contain("account.nothing_here").And.Contain("does not exist in the organization");
    }

    [Fact]
    public async Task Build_with_profile_writes_the_existing_table_as_a_shell()
    {
        using var cli = await OrgCliAsync();
        var zip = Path.Combine(_root, "ext.zip");
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--out", zip)).Should().Be(0, cli.Err.ToString());
        using var archive = System.IO.Compression.ZipFile.OpenRead(zip);
        using var reader = new StreamReader(archive.GetEntry("solution.xml")!.Open());
        reader.ReadToEnd().Should().Contain("schemaName=\"account\" behavior=\"2\"");
    }

    [Fact]
    public async Task Diff_of_a_new_solution_lists_everything_as_added()
    {
        using var cli = await OrgCliAsync(solutionInOrganization: null);
        (await cli.RunAsync("-o", "json", "--profile", "org", "solution", "build", ExtensionFile(), "--diff")).Should().Be(ExitCodes.Differences, cli.Err.ToString());
        var items = JsonDocument.Parse(cli.Out.ToString()).RootElement.EnumerateArray().ToList();
        items.Should().NotBeEmpty();
        items.Select(i => i.GetProperty("status").GetString()).Should().OnlyContain(s => s == "added");
        items.Select(i => i.GetProperty("type").GetString()).Should().Contain(["table", "view", "role"]);
        items[0].EnumerateObject().Select(p => p.Name).Should().Equal("status", "type", "name", "path");

        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--diff")).Should().Be(ExitCodes.Differences);
        cli.Out.ToString().Should().Contain("+  ").And.Contain("added (+)");
    }

    [Fact]
    public async Task Diff_marks_changed_and_not_defined()
    {
        // The organization holds an older version: another view column (changed) and one more role (only in the organization).
        var older = Extension.Replace("columns: [name, ac_segment], sort", "columns: [name], sort")
            .Replace("roles:\n  - name: Acme Account Reader", "roles:\n  - name: Acme Old Role\n    privileges:\n      account: { read: user }\n  - name: Acme Account Reader")
            .Replace("[Acme Account Reader, Salesperson]", "[Acme Account Reader, Acme Old Role, Salesperson]");
        using var cli = await OrgCliAsync(older);

        (await cli.RunAsync("-o", "json", "--profile", "org", "solution", "build", ExtensionFile(), "--diff")).Should().Be(ExitCodes.Differences, cli.Err.ToString());

        var items = JsonDocument.Parse(cli.Out.ToString()).RootElement.EnumerateArray().Select(i => (Status: i.GetProperty("status").GetString(), Type: i.GetProperty("type").GetString(), Name: i.GetProperty("name").GetString())).ToList();
        items.Should().Contain(i => i.Status == "changed" && i.Type == "view");
        items.Should().Contain(i => i.Status == "notDefined" && i.Type == "role" && i.Name!.Contains("Old Role"));
        items.Select(i => i.Status).Should().NotContain("added");

        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--diff")).Should().Be(ExitCodes.Differences);
        var lines = cli.Out.ToString().Split('\n');
        lines.Should().Contain(l => l.StartsWith("~  ", StringComparison.Ordinal) && l.Contains("view"));
        lines.Should().Contain(l => l.StartsWith("-  ", StringComparison.Ordinal) && l.Contains("role"));
    }

    [Fact]
    public async Task Diff_exits_9_on_differences_and_0_when_equal()
    {
        using var same = await OrgCliAsync(Extension);
        (await same.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--diff")).Should().Be(0, same.Err.ToString());
        same.Out.ToString().Should().Contain("No differences");
        (await same.RunAsync("-o", "json", "--profile", "org", "solution", "build", ExtensionFile(), "--diff")).Should().Be(0);
        JsonDocument.Parse(same.Out.ToString()).RootElement.GetArrayLength().Should().Be(0);

        using var other = await OrgCliAsync(Extension.Replace("displayName: Account Extension", "displayName: Another name"));
        (await other.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--diff")).Should().Be(ExitCodes.Differences, other.Err.ToString());
    }

    [Fact]
    public async Task Diff_can_write_the_folder_too()
    {
        using var cli = await OrgCliAsync();
        var folder = Path.Combine(_root, "src");
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--diff", "--folder", folder)).Should().Be(ExitCodes.Differences, cli.Err.ToString());
        File.Exists(Path.Combine(folder, "Other", "Solution.xml")).Should().BeTrue();
    }

    [Fact]
    public async Task Diff_without_profile_exits_3()
    {
        (await _cli.RunAsync("solution", "build", ExtensionFile(), "--diff")).Should().Be(ExitCodes.Auth);
        _cli.Err.ToString().Should().Contain("profile");
    }

    [Fact]
    public async Task Diff_with_only_a_current_profile_exits_3()
    {
        // `auth login --profile org` made org the current profile; --diff still needs it named, so the read is never against an implicit organization.
        using var cli = await OrgCliAsync();
        (await cli.RunAsync("solution", "build", ExtensionFile(), "--diff")).Should().Be(ExitCodes.Auth);
        cli.Err.ToString().Should().Contain("--profile");
        cli.Handler.Requests.Where(r => r.RequestUri!.AbsolutePath.Contains("/api/data/")).Should().BeEmpty();
    }

    [Fact]
    public async Task Diff_and_check_together_exit_2()
    {
        using var cli = await OrgCliAsync();
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--diff", "--check")).Should().Be(ExitCodes.Usage);
        cli.Err.ToString().Should().Contain("--check").And.Contain("--diff");
    }

    [Fact]
    public async Task A_managed_solution_in_the_organization_is_refused()
    {
        using var cli = await OrgCliAsync(managed: true);
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--check")).Should().Be(ExitCodes.Usage);
        cli.Err.ToString().Should().Contain("is managed in the organization");
    }

    // ---- X.15c: build --import, app.lock and drift --------------------------------------------------------------------

    private string LockPath => Path.Combine(_root, "app.lock");

    /// <summary>The organization's id, as the scripted <c>WhoAmI</c> answers it.</summary>
    private static readonly Guid OrganizationId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private static IReadOnlyDictionary<string, string> DigestsOf(string yaml)
    {
        var org = new OrgSnapshot(
            new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase)
            {
                ["account"] = new("account", "Account", "Account", "Accounts", null, "UserOwned", "accountid", "name", "accounts", false,
                    new Dictionary<string, OrgColumn>(StringComparer.OrdinalIgnoreCase) { ["name"] = new("name", "Name", "String", []), ["telephone1"] = new("telephone1", "Telephone1", "String", []) },
                    [], []),
            },
            [new OrgRole(Guid.Parse("22222222-2222-2222-2222-222222222222"), "Salesperson")], null);
        var files = Xrmd.Solution.SourceLayout.SolutionUnpacker.Unpack(AppSolutionBuilder.Zip(AppResolver.Resolve(AppYaml.Read(yaml), org)));
        return AppComponents.Digests(AppExportNormalizer.Built(files));
    }

    private static string ViewKey(IReadOnlyDictionary<string, string> digests) => digests.Keys.Single(k => k.StartsWith("view:account|acme accounts", StringComparison.Ordinal));

    private const string OlderExtension = "columns: [name], sort";

    private string Older => Extension.Replace("columns: [name, ac_segment], sort", OlderExtension);

    private void WriteLock(IReadOnlyDictionary<string, string> components, string host = "xrmd.test:5000", string solution = "AcmeAccountExt", Guid? organizationId = null)
    {
        ExtensionFile();
        File.WriteAllText(LockPath, new AppLock(solution, host, organizationId ?? OrganizationId, components).Write());
    }

    /// <summary>A lock whose view digest is neither the organization's (the older view) nor the build's: a person changed the view since the import.</summary>
    private void WriteStaleLock()
    {
        var digests = DigestsOf(Extension).ToDictionary(c => c.Key, c => c.Value);
        digests[ViewKey(digests)] = "sha256:imported-long-ago";
        WriteLock(digests);
    }

    private static bool Hit(TestCli cli, string suffix) => cli.Handler.Requests.Any(r => r.RequestUri!.AbsolutePath.EndsWith(suffix, StringComparison.Ordinal));

    [Fact]
    public async Task Import_writes_the_lock_after_success()
    {
        using var cli = await OrgCliAsync();
        var file = ExtensionFile();
        (await cli.RunAsync("--profile", "org", "solution", "build", file, "--import")).Should().Be(0, cli.Err.ToString());
        var paths = cli.Handler.Requests.Select(r => r.RequestUri!.AbsolutePath).ToList();
        paths.FindIndex(p => p.EndsWith("/ImportSolution", StringComparison.Ordinal)).Should().BePositive();
        paths.FindIndex(p => p.EndsWith("/PublishAllXml", StringComparison.Ordinal)).Should().BeGreaterThan(paths.FindIndex(p => p.EndsWith("/ImportSolution", StringComparison.Ordinal)));
        File.ReadAllBytes(LockPath).Take(3).Should().NotEqual(new byte[] { 0xEF, 0xBB, 0xBF }, "no byte order mark");
        var lockFile = AppLock.Read(File.ReadAllText(LockPath));
        lockFile.Solution.Should().Be("AcmeAccountExt");
        lockFile.Organization.Should().Be("xrmd.test:5000", "the host and port name the organization in messages");
        lockFile.OrganizationId.Should().Be(OrganizationId, "WhoAmI's OrganizationId is the identity");
        lockFile.Components.Should().BeEquivalentTo(DigestsOf(Extension));
    }

    [Fact]
    public async Task Failed_import_writes_no_lock()
    {
        using var cli = await OrgCliAsync(intercept: url => url.EndsWith("/ImportSolution", StringComparison.Ordinal)
            ? FakeHandler.Json(HttpStatusCode.BadRequest, """{"error":{"code":"0x80048d19","message":"the import failed"}}""") : null);
        var file = ExtensionFile();
        (await cli.RunAsync("--profile", "org", "solution", "build", file, "--import")).Should().NotBe(0);
        File.Exists(LockPath).Should().BeFalse();
        Hit(cli, "/PublishAllXml").Should().BeFalse();
    }

    [Fact]
    public async Task Import_without_profile_exits_3()
    {
        (await _cli.RunAsync("solution", "build", ExtensionFile(), "--import")).Should().Be(ExitCodes.Auth);
        _cli.Err.ToString().Should().Contain("--import").And.Contain("--profile");
        File.Exists(LockPath).Should().BeFalse();
    }

    [Theory]
    [InlineData("--check")]
    [InlineData("--diff")]
    public async Task Import_with_check_or_diff_exits_2(string other)
    {
        using var cli = await OrgCliAsync();
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--import", other)).Should().Be(ExitCodes.Usage);
        cli.Err.ToString().Should().Contain("--import");
        Hit(cli, "/ImportSolution").Should().BeFalse();
    }

    [Fact]
    public async Task Import_over_a_drifted_view_is_refused_with_exit_9_and_nothing_imported()
    {
        using var cli = await OrgCliAsync(Older);
        WriteStaleLock();
        var before = File.ReadAllText(LockPath);
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--import")).Should().Be(ExitCodes.Differences, cli.Err.ToString());
        cli.Err.ToString().Should().Contain("view").And.Contain("acme accounts").And.Contain("--overwrite");
        Hit(cli, "/ImportSolution").Should().BeFalse();
        Hit(cli, "/PublishAllXml").Should().BeFalse();
        File.ReadAllText(LockPath).Should().Be(before);
    }

    [Fact]
    public async Task Overwrite_imports_and_refreshes_the_lock()
    {
        using var cli = await OrgCliAsync(Older);
        WriteStaleLock();
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--import", "--overwrite")).Should().Be(0, cli.Err.ToString());
        Hit(cli, "/ImportSolution").Should().BeTrue();
        AppLock.Read(File.ReadAllText(LockPath)).Components.Should().BeEquivalentTo(DigestsOf(Extension));
    }

    [Fact]
    public async Task Diff_marks_drifted_components_with_bang()
    {
        using var cli = await OrgCliAsync(Older);
        WriteStaleLock();
        (await cli.RunAsync("-o", "json", "--profile", "org", "solution", "build", ExtensionFile(), "--diff")).Should().Be(ExitCodes.Differences, cli.Err.ToString());
        var items = JsonDocument.Parse(cli.Out.ToString()).RootElement.EnumerateArray().ToList();
        items.Should().Contain(i => i.GetProperty("status").GetString() == "drift" && i.GetProperty("type").GetString() == "view"
            && i.GetProperty("name").GetString() == "account|acme accounts");
        items.Count(i => i.GetProperty("type").GetString() == "view").Should().Be(1, "the drifted view is listed once");
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--diff")).Should().Be(ExitCodes.Differences);
        cli.Out.ToString().Split('\n').Should().Contain(l => l.StartsWith("!  ", StringComparison.Ordinal) && l.Contains("view") && l.Contains("account|acme accounts"));
        cli.Out.ToString().Should().Contain("drifted");
    }

    [Fact]
    public async Task Diff_without_a_lock_has_no_drift()
    {
        using var cli = await OrgCliAsync(Older);
        (await cli.RunAsync("-o", "json", "--profile", "org", "solution", "build", ExtensionFile(), "--diff")).Should().Be(ExitCodes.Differences);
        JsonDocument.Parse(cli.Out.ToString()).RootElement.EnumerateArray().Select(i => i.GetProperty("status").GetString()).Should().NotContain("drift");
    }

    [Theory]
    [InlineData("--import")]
    [InlineData("--diff")]
    public async Task Lock_for_another_organization_is_refused(string mode)
    {
        using var cli = await OrgCliAsync(Older);
        var other = Guid.Parse("55555555-5555-5555-5555-555555555555");
        WriteLock(DigestsOf(Extension), host: "other.example.com", organizationId: other);
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), mode)).Should().Be(ExitCodes.Usage);
        cli.Err.ToString().Should().Contain($"app.lock is for other.example.com (organization {other})").And.Contain($"not xrmd.test:5000 (organization {OrganizationId})");
        Hit(cli, "/ImportSolution").Should().BeFalse();
    }

    [Fact]
    public async Task First_import_without_lock_notices_on_stderr()
    {
        using var cli = await OrgCliAsync();
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--import")).Should().Be(0, cli.Err.ToString());
        cli.Err.ToString().Should().Contain("No app.lock").And.Contain("first import");
    }

    [Fact]
    public async Task Lock_of_another_organization_on_the_same_host_is_refused()
    {
        // Another organization behind the same host and port (the server was reinstalled, or another organization took the name): the id tells.
        using var cli = await OrgCliAsync(Older);
        var other = Guid.Parse("55555555-5555-5555-5555-555555555555");
        WriteLock(DigestsOf(Extension), organizationId: other);
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--import")).Should().Be(ExitCodes.Usage);
        cli.Err.ToString().Should().Contain($"app.lock is for xrmd.test:5000 (organization {other})");
        Hit(cli, "/ImportSolution").Should().BeFalse();
    }

    [Fact]
    public async Task Lock_of_the_same_organization_reached_at_another_host_is_its_baseline()
    {
        using var cli = await OrgCliAsync(Extension);
        WriteLock(DigestsOf(Extension), host: "xrmd.internal:5001");
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--import")).Should().Be(0, cli.Err.ToString());
        var lockFile = AppLock.Read(File.ReadAllText(LockPath));
        (lockFile.Organization, lockFile.OrganizationId).Should().Be(("xrmd.test:5000", OrganizationId), "the lock records the host the import went to");
        Directory.GetFiles(_root).Select(Path.GetFileName).Should().NotContain(n => n!.EndsWith(".tmp", StringComparison.Ordinal), "the lock is written through a temporary file");
    }

    [Fact]
    public async Task Lock_for_another_solution_is_refused()
    {
        using var cli = await OrgCliAsync(Older);
        WriteLock(DigestsOf(Extension), solution: "OtherSolution");
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--import")).Should().Be(ExitCodes.Usage);
        cli.Err.ToString().Should().Contain("app.lock is for the solution 'OtherSolution'");
        Hit(cli, "/ImportSolution").Should().BeFalse();
    }

    [Fact]
    public async Task Malformed_lock_is_refused_with_line_and_column()
    {
        using var cli = await OrgCliAsync(Older);
        ExtensionFile();
        File.WriteAllText(LockPath, "{\n  \"solution\": ");
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--import")).Should().Be(ExitCodes.Usage);
        cli.Err.ToString().Should().Contain("app.lock line").And.Contain("column");
        Hit(cli, "/ImportSolution").Should().BeFalse();
    }

    [Fact]
    public async Task Failed_publish_keeps_the_lock_of_the_import()
    {
        using var cli = await OrgCliAsync(intercept: url => url.EndsWith("/PublishAllXml", StringComparison.Ordinal)
            ? FakeHandler.Json(HttpStatusCode.InternalServerError, """{"error":{"code":"0x80040216","message":"the publish failed"}}""") : null);
        var file = ExtensionFile();
        (await cli.RunAsync("--profile", "org", "solution", "build", file, "--import")).Should().NotBe(0);
        Hit(cli, "/ImportSolution").Should().BeTrue();
        cli.Err.ToString().Should().Contain("the publish failed");
        AppLock.Read(File.ReadAllText(LockPath)).Components.Should().BeEquivalentTo(DigestsOf(Extension));
    }

    // ---- X.15c final review: the lock keeps yaml-only deletions; --diff decides from the component digests -------------------

    private const string AcmeAccountsView = "    views:\n      - { name: Acme Accounts, columns: [name, ac_segment], sort: [{ column: name }] }\n";

    [Fact]
    public async Task Import_keeps_the_lock_entry_of_a_component_deleted_only_in_the_definition()
    {
        // The organization has the view (the last import); app.yaml no longer has it. An import never deletes it, so the lock keeps its entry:
        // `describe --sync` then reads it as a push (deleted in app.yaml), not as a pull that would put it back.
        using var cli = await OrgCliAsync(Extension);
        var imported = DigestsOf(Extension);
        WriteLock(imported);
        Extension.Should().Contain(AcmeAccountsView);
        var withoutView = Extension.Replace(AcmeAccountsView, "");
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(withoutView), "--import")).Should().Be(0, cli.Err.ToString());

        var components = AppLock.Read(File.ReadAllText(LockPath)).Components;
        var view = ViewKey(imported);
        components.Should().ContainKey(view).WhoseValue.Should().Be(imported[view]);
        components.Where(c => c.Key != view).Should().BeEquivalentTo(DigestsOf(withoutView), "every other entry is the build's");
    }

    [Fact]
    public async Task Import_does_not_record_components_the_definition_never_held()
    {
        // No previous lock: the organization's view is not the definition's (describe would keep such a component out), so it is not recorded.
        using var cli = await OrgCliAsync(Extension);
        var withoutView = Extension.Replace(AcmeAccountsView, "");
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(withoutView), "--import")).Should().Be(0, cli.Err.ToString());
        AppLock.Read(File.ReadAllText(LockPath)).Components.Should().BeEquivalentTo(DigestsOf(withoutView));
    }

    /// <summary>The organization's export of <see cref="Extension"/>, its form and view written as another tool writes them: other tab, section and cell ids, the view's elements in another order.</summary>
    private static string ExportWrittenElsewhere(string yaml)
    {
        var files = Xrmd.Solution.SourceLayout.SolutionUnpacker.Unpack(Convert.FromBase64String(ExportOf(yaml)!));
        var changed = new Xrmd.Solution.SourceLayout.SourceFiles();
        var forms = 0;
        var views = 0;
        foreach (var path in files.Keys)
        {
            var bytes = files[path];
            if (path.Contains("/FormXml/", StringComparison.Ordinal))
            {
                var document = System.Xml.Linq.XDocument.Load(new MemoryStream(bytes));
                foreach (var layout in document.Descendants().Where(e => e.Name.LocalName is "tab" or "section" or "cell" && e.Attribute("id") is not null))
                    layout.SetAttributeValue("id", "{" + Guid.NewGuid() + "}");
                bytes = System.Text.Encoding.UTF8.GetBytes(document.ToString());
                forms++;
            }
            else if (path.Contains("/SavedQueries/", StringComparison.Ordinal))
            {
                var document = System.Xml.Linq.XDocument.Load(new MemoryStream(bytes));
                var view = document.Root!.Element("savedquery")!;
                view.ReplaceNodes(view.Elements().Reverse().ToList());
                view.Element("isquickfindquery")?.Remove();
                bytes = System.Text.Encoding.UTF8.GetBytes(document.ToString());
                views++;
            }
            changed.Add(path, bytes);
        }
        (forms, views).Should().Be((1, 1), "the extension has one form and one view of account");
        return Convert.ToBase64String(Xrmd.Solution.SourceLayout.SolutionPacker.Pack(changed));
    }

    [Fact]
    public async Task Diff_ignores_what_the_digests_ignore_and_shows_a_real_change()
    {
        var elsewhere = ExportWrittenElsewhere(Extension);
        HttpResponseMessage? Export(string url) => url.EndsWith("/ExportSolution", StringComparison.Ordinal)
            ? FakeHandler.Json(HttpStatusCode.OK, $$"""{"ExportSolutionFile":"{{elsewhere}}"}""") : null;
        using var cli = await OrgCliAsync(Extension, intercept: Export);
        (await cli.RunAsync("-o", "json", "--profile", "org", "solution", "build", ExtensionFile(), "--diff")).Should().Be(0, cli.Out.ToString() + cli.Err);
        JsonDocument.Parse(cli.Out.ToString()).RootElement.GetArrayLength().Should().Be(0, "layout ids, the order of a view's elements and a missing isquickfindquery are no difference");

        // A real change: the organization's tab has another label.
        elsewhere = ExportWrittenElsewhere(Extension.Replace("- label: General", "- label: Overview"));
        (await cli.RunAsync("-o", "json", "--profile", "org", "solution", "build", ExtensionFile(), "--diff")).Should().Be(ExitCodes.Differences, cli.Err.ToString());
        var items = JsonDocument.Parse(cli.Out.ToString()).RootElement.EnumerateArray().ToList();
        items.Should().ContainSingle();
        items[0].EnumerateObject().Select(p => p.Name).Should().Equal("status", "type", "name", "path");
        (items[0].GetProperty("status").GetString(), items[0].GetProperty("type").GetString()).Should().Be(("changed", "form"));
        items[0].GetProperty("path").GetString().Should().StartWith("Entities/Account/FormXml/main/");
        (await cli.RunAsync("--profile", "org", "solution", "build", ExtensionFile(), "--diff")).Should().Be(ExitCodes.Differences);
        cli.Out.ToString().Split('\n').Should().Contain(l => l.StartsWith("~  form", StringComparison.Ordinal));
    }
}
