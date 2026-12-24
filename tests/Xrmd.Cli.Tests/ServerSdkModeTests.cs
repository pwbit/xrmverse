using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Cli.Commands;
using Xrmd.Cli.Server;
using YamlDotNet.Serialization;

namespace Xrmd.Cli.Tests;

/// <summary>The SDK of each organization (S.2m1): <c>server init --sdk-free</c>, the <c>ORG_&lt;ORG&gt;_SDK_MODE</c> key and the SDK check.</summary>
public sealed partial class ServerSdkModeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "xrmd-server-sdk-mode-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private string EnvPath => Path.Combine(_dir, ".env");
    private string ComposePath => Path.Combine(_dir, "docker-compose.yml");

    private static Dictionary<string, string> ReadEnv(string dir) =>
        File.ReadAllLines(Path.Combine(dir, ".env"))
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Select(l => l.Split('=', 2))
            .ToDictionary(p => p[0], p => p[1]);

    /// <summary>Init, then a stand-in SDK record in the installation (as after `xrmd sdk install --dir`), which `server up` requires.</summary>
    private async Task InitAsync(TestCli cli, params string[] extra)
    {
        await InitWithoutSdkAsync(cli, extra);
        FakeSdk.Install(_dir);
    }

    private async Task InitWithoutSdkAsync(TestCli cli, params string[] extra)
    {
        (await cli.RunAsync(["server", "init", "--dir", _dir, .. TestCli.Eula(extra)])).Should().Be(0, cli.Err.ToString());
    }

    /// <summary>Drops every SDK mode key of <c>.env</c>, as in a <c>.env</c> written before S.2a.</summary>
    private void DropSdkModeKeys() => File.WriteAllLines(EnvPath, File.ReadAllLines(EnvPath).Where(l => !SdkModeLine().IsMatch(l)));

    /// <summary>
    /// The <c>Sdk__Mode</c> value of the service <c>xrmd-&lt;service&gt;</c> of <paramref name="compose"/>, with every
    /// <c>${KEY:-default}</c> substituted from <paramref name="env"/> as Compose does (an absent or empty key takes the default).
    /// </summary>
    internal static string Resolve(string compose, string service, IReadOnlyDictionary<string, string> env)
    {
        var root = new DeserializerBuilder().Build().Deserialize<Dictionary<string, object>>(compose);
        var services = (Dictionary<object, object>)root["services"];
        var environment = (Dictionary<object, object>)((Dictionary<object, object>)services["xrmd-" + service])["environment"];
        return DefaultedVariable().Replace((string)environment["Sdk__Mode"],
            m => env.TryGetValue(m.Groups[1].Value, out var value) && value.Length > 0 ? value : m.Groups[2].Value);
    }

    [GeneratedRegex(@"\$\{([A-Za-z0-9_]+):-([^}]*)\}")]
    private static partial Regex DefaultedVariable();

    [GeneratedRegex(@"^(XRMD|ORG_[A-Z0-9]+)_SDK_MODE=")]
    private static partial Regex SdkModeLine();

    /// <summary>The comment that <c>xrmd server init</c> of S.2a to S.2r2 wrote right above <c>XRMD_SDK_MODE</c>.</summary>
    private const string LegacySdkModeComment =
        "# standard: the server loads the Microsoft SDK (xrmd sdk install). none: an SDK-free server (`xrmd server init --sdk-free`, experimental), which never loads it.";

    private const string MigrationMarker = "the SDK is now chosen per organization";

    /// <summary>
    /// Rewrites the installation to what S.2a to S.2r2 wrote: <c>XRMD_SDK_MODE=&lt;value&gt;</c> with its comment after
    /// <c>XRMD_IMAGE</c>, no organization key, and each service reading <c>${XRMD_SDK_MODE:-standard}</c>.
    /// </summary>
    private void MakeLegacy(string value)
    {
        var lines = new List<string>();
        foreach (var line in File.ReadAllLines(EnvPath))
        {
            if (Regex.IsMatch(line, "^ORG_[A-Z0-9]+_SDK_MODE=")) continue;
            lines.Add(line);
            if (line.StartsWith("XRMD_IMAGE=", StringComparison.Ordinal)) lines.AddRange([LegacySdkModeComment, "XRMD_SDK_MODE=" + value]);
        }
        File.WriteAllLines(EnvPath, lines);
        File.WriteAllText(ComposePath, Regex.Replace(File.ReadAllText(ComposePath), @"\$\{ORG_[A-Z0-9]+_SDK_MODE:-standard\}", "${XRMD_SDK_MODE:-standard}"));
    }

    private static int Count(string text, string part) => Regex.Matches(text, Regex.Escape(part)).Count;

    private Task<int> RunInitAsync(TestCli cli, params string[] extra) => cli.RunAsync(["server", "init", "--dir", _dir, .. TestCli.Eula(extra)]);

    /// <summary>True when the service <c>xrmd-&lt;org&gt;</c> of the rendered compose file mounts <c>./sdk</c>.</summary>
    private bool MountsSdk(string org) =>
        ComposeYaml.Resolve(_dir)["xrmd-" + org].Volumes.Any(v => v.Contains("/var/lib/xrmd/sdk", StringComparison.Ordinal));

    [Fact]
    public async Task Init_sdk_free_writes_mode_none_and_no_sdk_mount()
    {
        using var cli = new TestCli();
        await InitWithoutSdkAsync(cli, "--sdk-free");

        ReadEnv(_dir)["ORG_XRMD_SDK_MODE"].Should().Be("none");
        var compose = File.ReadAllText(ComposePath);
        compose.Should().Contain("Sdk__Mode").And.NotContain("/var/lib/xrmd/sdk");
        (cli.Out.ToString() + cli.Err).Should().NotContain("xrmd sdk install").And.NotContain("Microsoft SDK");
        Directory.Exists(Path.Combine(_dir, "sdk")).Should().BeFalse();
    }

    [Fact]
    public async Task Init_default_writes_mode_standard_and_the_sdk_mount()
    {
        using var cli = new TestCli();
        await InitWithoutSdkAsync(cli);

        ReadEnv(_dir).Keys.Should().NotContain(k => k.EndsWith("_SDK_MODE"));
        var compose = File.ReadAllText(ComposePath);
        compose.Should().Contain("Sdk__Mode: ${ORG_XRMD_SDK_MODE:-standard}").And.Contain("./sdk:/var/lib/xrmd/sdk:ro");
    }

    /// <summary>The <c>--sdk-free</c> help of <c>server init</c> (S.2i4, Decision 5).</summary>
    private const string InitSdkFreeHelp =
        "The organizations this command creates use the xrmverse SDK and never load the Microsoft SDK (no Microsoft SDK plug-ins or " +
        "custom workflow activities; migration from Dataverse takes format 3 packages without them). Fixed at creation. " +
        "See docs/manuals/administrator/microsoft-sdk.md.";

    /// <summary>The <c>--sdk-free</c> help of <c>server org add</c> (S.2i4, Decision 5).</summary>
    private const string OrgAddSdkFreeHelp =
        "The organization uses the xrmverse SDK and never loads the Microsoft SDK (no Microsoft SDK plug-ins or custom workflow " +
        "activities; migration from Dataverse takes format 3 packages without them). Fixed at creation; without it the organization " +
        "uses the Microsoft SDK. See docs/manuals/administrator/microsoft-sdk.md.";

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [Fact]
    public async Task Sdk_free_help_is_not_experimental()
    {
        foreach (var (command, expected) in new[] { (new[] { "init" }, InitSdkFreeHelp), (new[] { "org", "add" }, OrgAddSdkFreeHelp) })
        {
            using var cli = new TestCli();

            (await cli.RunAsync(["server", .. command, "--help"])).Should().Be(0, cli.Err.ToString());

            var output = cli.Out.ToString() + cli.Err;
            Whitespace().Replace(output, " ").Should().Contain(expected, $"server {string.Join(' ', command)} --help");
            output.Should().NotContain("xperimental", $"server {string.Join(' ', command)} --help");
        }
    }

    [Fact]
    public void Env_template_sdk_mode_comment_has_no_label()
    {
        ComposeRenderer.ReadTemplate("env.template").Replace("\r\n", "\n").Split('\n').Should().Contain(
            "# and ORG_<ORG>_SDK_MODE=none when it uses the xrmverse SDK (`--sdk-free`); without it, the organization uses the Microsoft SDK.");
    }

    [Fact]
    public async Task Init_sdk_free_with_accept_microsoft_license_is_a_usage_error()
    {
        using var cli = new TestCli();

        (await RunInitAsync(cli, "--sdk-free", "--accept-microsoft-license")).Should().Be(2);

        cli.Err.ToString().Should().Contain(ServerCommands.SdkFreeExcludesLicense);
        File.Exists(EnvPath).Should().BeFalse();
        File.Exists(ComposePath).Should().BeFalse();
    }

    [Fact]
    public async Task Up_skips_the_sdk_check_on_an_sdk_free_server()
    {
        using var cli = new TestCli();
        await InitWithoutSdkAsync(cli, "--sdk-free");
        var runner = new FakeProcessRunner();
        cli.Process = runner;

        (await cli.RunAsync("server", "up", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

        runner.Calls.Should().ContainSingle();
    }

    [Fact]
    public async Task Init_force_keeps_the_sdk_free_mode()
    {
        using var cli = new TestCli();
        await InitWithoutSdkAsync(cli, "--sdk-free");

        await InitWithoutSdkAsync(cli, "--force");
        ReadEnv(_dir)["ORG_XRMD_SDK_MODE"].Should().Be("none");
        File.ReadAllText(ComposePath).Should().NotContain("/var/lib/xrmd/sdk");

        // Re-running with the flag over organizations on the xrmverse SDK is allowed.
        await InitWithoutSdkAsync(cli, "--force", "--sdk-free");
        ReadEnv(_dir)["ORG_XRMD_SDK_MODE"].Should().Be("none");
    }

    [Fact]
    public async Task Init_force_sdk_free_over_a_standard_server_is_a_usage_error()
    {
        using var cli = new TestCli();
        await InitWithoutSdkAsync(cli);
        var envBefore = File.ReadAllText(EnvPath);
        var composeBefore = File.ReadAllText(ComposePath);

        (await RunInitAsync(cli, "--force", "--sdk-free")).Should().Be(2);
        cli.Err.ToString().Should().Contain(ServerCommands.SdkOfExistingOrganization("xrmd"));
        File.ReadAllText(EnvPath).Should().Be(envBefore);
        File.ReadAllText(ComposePath).Should().Be(composeBefore);

        // A key-less (older) .env is standard too.
        DropSdkModeKeys();
        (await RunInitAsync(cli, "--force", "--sdk-free")).Should().Be(2);
    }

    [Fact]
    public async Task Init_force_accept_microsoft_license_over_an_sdk_free_server_is_a_usage_error()
    {
        using var cli = new TestCli();
        await InitWithoutSdkAsync(cli, "--sdk-free");
        var envBefore = File.ReadAllText(EnvPath);
        var composeBefore = File.ReadAllText(ComposePath);

        (await RunInitAsync(cli, "--force", "--accept-microsoft-license")).Should().Be(2);

        cli.Err.ToString().Should().Contain(ServerCommands.LicenseNotNeeded);
        File.ReadAllText(EnvPath).Should().Be(envBefore);
        File.ReadAllText(ComposePath).Should().Be(composeBefore);
    }

    [Fact]
    public async Task Old_env_without_sdk_mode_is_standard()
    {
        using var cli = new TestCli();
        await InitWithoutSdkAsync(cli);
        DropSdkModeKeys();
        var runner = new FakeProcessRunner();
        cli.Process = runner;

        (await cli.RunAsync("server", "up", "--dir", _dir)).Should().Be(1);

        runner.Calls.Should().BeEmpty();
        cli.Err.ToString().Should().Contain(SdkPackage.MissingMessage(Path.Combine(_dir, "sdk")))
            .And.Contain($"xrmd sdk install --dir {_dir}");
    }

    [Fact]
    public async Task Org_add_skips_the_sdk_check_on_an_sdk_free_server()
    {
        using var cli = new TestCli();
        await InitWithoutSdkAsync(cli, "--org", "acme", "--sdk-free");
        var runner = new FakeProcessRunner();
        cli.Process = runner;

        (await cli.RunAsync("server", "org", "add", "orbit", "--sdk-free", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

        runner.Calls.Should().NotBeEmpty();
        File.ReadAllText(ComposePath).Should().NotContain("/var/lib/xrmd/sdk");
    }

    [Fact]
    public async Task Org_add_on_an_env_without_sdk_mode_renders_the_standard_compose()
    {
        using var cli = new TestCli();
        await InitAsync(cli, "--org", "acme");
        DropSdkModeKeys();
        cli.Process = new FakeProcessRunner();

        (await cli.RunAsync("server", "org", "add", "orbit", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

        File.ReadAllText(ComposePath).Should().Contain("./sdk:/var/lib/xrmd/sdk:ro");
    }

    [Fact]
    public async Task Org_add_sdk_free_writes_the_organization_key()
    {
        using var cli = new TestCli();
        await InitAsync(cli, "--org", "acme");
        var runner = new FakeProcessRunner();
        cli.Process = runner;

        (await cli.RunAsync("server", "org", "add", "zenith", "--sdk-free", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

        var env = ReadEnv(_dir);
        env["ORG_ZENITH_SDK_MODE"].Should().Be("none");
        env.Keys.Should().NotContain("ORG_ACME_SDK_MODE");
        MountsSdk("acme").Should().BeTrue();
        MountsSdk("zenith").Should().BeFalse();
        ComposeYaml.Resolve(_dir)["xrmd-zenith"].Environment["Sdk__Mode"].Should().Be("none");
        runner.Calls.Should().ContainSingle().Which.Arguments.Skip(5).Should().Equal("up", "-d", "xrmd-zenith");
    }

    [Fact]
    public async Task Org_add_without_the_flag_uses_the_microsoft_sdk()
    {
        using var cli = new TestCli();
        await InitWithoutSdkAsync(cli, "--org", "acme", "--sdk-free");
        FakeSdk.Install(_dir);
        cli.Process = new FakeProcessRunner();

        (await cli.RunAsync("server", "org", "add", "zenith", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

        ReadEnv(_dir).Keys.Should().NotContain("ORG_ZENITH_SDK_MODE");
        ReadEnv(_dir)["ORG_ACME_SDK_MODE"].Should().Be("none");
        MountsSdk("zenith").Should().BeTrue();
        MountsSdk("acme").Should().BeFalse();
    }

    [Fact]
    public async Task Sdk_folder_is_required_only_by_the_organizations_that_use_it()
    {
        // (a) Organizations on the xrmverse SDK only, no ./sdk: a new one on the Microsoft SDK is saved, then needs the folder.
        using (var cli = new TestCli())
        {
            await InitWithoutSdkAsync(cli, "--org", "acme", "--sdk-free");
            var runner = new FakeProcessRunner();
            cli.Process = runner;

            (await cli.RunAsync("server", "org", "add", "orbit", "--dir", _dir)).Should().Be(1);

            runner.Calls.Should().BeEmpty();
            cli.Err.ToString().Should().Contain(SdkPackage.MissingMessage(Path.Combine(_dir, "sdk")))
                .And.Contain("Needed by the organizations that use the Microsoft SDK: orbit.");
            ReadEnv(_dir)["XRMD_ORGS"].Should().Be("acme,orbit");
        }
        Directory.Delete(_dir, recursive: true);

        // (b) Organizations on the Microsoft SDK, no ./sdk: a new one on the xrmverse SDK starts without the check.
        using (var cli = new TestCli())
        {
            await InitWithoutSdkAsync(cli, "--org", "acme");
            var runner = new FakeProcessRunner();
            cli.Process = runner;

            (await cli.RunAsync("server", "org", "add", "nova", "--sdk-free", "--dir", _dir)).Should().Be(0, cli.Err.ToString());
            runner.Calls.Should().ContainSingle().Which.Arguments.Skip(5).Should().Equal("up", "-d", "xrmd-nova");

            // (c) up starts every organization: it needs the folder, for acme only.
            runner.Calls.Clear();
            (await cli.RunAsync("server", "up", "--dir", _dir)).Should().Be(1);
            runner.Calls.Should().BeEmpty();
            cli.Err.ToString().Should().Contain("Needed by the organizations that use the Microsoft SDK: acme.");
        }
    }

    [Fact]
    public async Task Init_force_keeps_each_organizations_sdk()
    {
        using var cli = new TestCli();
        await InitAsync(cli, "--org", "acme");
        cli.Process = new FakeProcessRunner();
        (await cli.RunAsync("server", "org", "add", "zenith", "--sdk-free", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

        cli.Out.GetStringBuilder().Clear();
        (await cli.RunAsync(["server", "init", "--dir", _dir, "-o", "json", .. TestCli.Eula(["--force", "--org", "acme", "--org", "zenith", "--org", "nova"])]))
            .Should().Be(0, cli.Err.ToString());

        var env = ReadEnv(_dir);
        env["ORG_ZENITH_SDK_MODE"].Should().Be("none");
        env.Keys.Where(k => k.EndsWith("_SDK_MODE", StringComparison.Ordinal)).Should().Equal("ORG_ZENITH_SDK_MODE");
        using (var json = System.Text.Json.JsonDocument.Parse(cli.Out.ToString()))
            json.RootElement.GetProperty("kept").EnumerateArray().Select(k => k.GetString()).Should().Contain("ORG_ZENITH_SDK_MODE");

        // On another installation, the flag gives a new organization the xrmverse SDK and an existing one keeps it.
        Directory.Delete(_dir, recursive: true);
        await InitWithoutSdkAsync(cli, "--org", "zenith", "--sdk-free");
        await InitWithoutSdkAsync(cli, "--force", "--org", "zenith", "--org", "nova2", "--sdk-free");
        env = ReadEnv(_dir);
        env["ORG_ZENITH_SDK_MODE"].Should().Be("none");
        env["ORG_NOVA2_SDK_MODE"].Should().Be("none");
    }

    [Fact]
    public async Task Init_force_reads_an_empty_organization_key_as_the_microsoft_sdk()
    {
        using var cli = new TestCli();
        await InitWithoutSdkAsync(cli, "--org", "acme", "--org", "zenith", "--sdk-free");
        MakeLegacy("none");
        // An empty organization key is the Microsoft SDK and wins over the server-wide key, as Installation.Load reads it.
        File.WriteAllText(EnvPath, File.ReadAllText(EnvPath).Replace("ORG_ACME_AUDIENCE=\n", "ORG_ACME_AUDIENCE=\nORG_ACME_SDK_MODE=\n"));
        Installation.Load(_dir).Orgs.Select(o => o.SdkMode).Should().Equal(SdkMode.Standard, SdkMode.None);
        FakeSdk.Install(_dir);
        cli.Out.GetStringBuilder().Clear();

        (await cli.RunAsync(["server", "init", "--dir", _dir, "-o", "json", .. TestCli.Eula(["--force", "--org", "acme", "--org", "zenith"])]))
            .Should().Be(0, cli.Err.ToString());

        var env = ReadEnv(_dir);
        env.Keys.Should().NotContain("ORG_ACME_SDK_MODE");
        env["ORG_ZENITH_SDK_MODE"].Should().Be("none");
        // Only keys that were in the existing .env are kept; zenith's came from the server-wide key (the notice says so).
        using (var json = System.Text.Json.JsonDocument.Parse(cli.Out.ToString()))
            json.RootElement.GetProperty("kept").EnumerateArray().Select(k => k.GetString()).Should().NotContain(k => k!.EndsWith("_SDK_MODE"));
        Count(cli.Err.ToString(), ServerCommands.SdkModeMigrated(Installation.Load(_dir), "none")).Should().Be(1);
    }

    [Fact]
    public async Task Init_force_sdk_free_over_a_microsoft_sdk_organization_is_refused()
    {
        using var cli = new TestCli();
        await InitAsync(cli, "--org", "acme");
        cli.Process = new FakeProcessRunner();
        (await cli.RunAsync("server", "org", "add", "zenith", "--sdk-free", "--dir", _dir)).Should().Be(0, cli.Err.ToString());
        var envBefore = File.ReadAllText(EnvPath);
        var composeBefore = File.ReadAllText(ComposePath);

        (await RunInitAsync(cli, "--force", "--org", "acme", "--org", "zenith", "--org", "nova", "--sdk-free")).Should().Be(2);

        cli.Err.ToString().Should().Contain(ServerCommands.SdkOfExistingOrganization("acme"));
        File.ReadAllText(EnvPath).Should().Be(envBefore);
        File.ReadAllText(ComposePath).Should().Be(composeBefore);

        // A .env with no SDK key at all (before S.2a): its organizations use the Microsoft SDK.
        DropSdkModeKeys();
        envBefore = File.ReadAllText(EnvPath);
        cli.Err.GetStringBuilder().Clear();
        (await RunInitAsync(cli, "--force", "--org", "acme", "--org", "zenith", "--sdk-free")).Should().Be(2);
        cli.Err.ToString().Should().Contain(ServerCommands.SdkOfExistingOrganization("acme"));
        File.ReadAllText(EnvPath).Should().Be(envBefore);
        File.ReadAllText(ComposePath).Should().Be(composeBefore);
    }

    [Fact]
    public async Task Accept_license_where_nothing_uses_the_sdk_is_refused()
    {
        using var cli = new TestCli();
        (await RunInitAsync(cli, "--sdk-free", "--accept-microsoft-license")).Should().Be(2);
        cli.Err.ToString().Should().Contain(ServerCommands.SdkFreeExcludesLicense);
        File.Exists(EnvPath).Should().BeFalse();

        await InitWithoutSdkAsync(cli, "--org", "acme", "--sdk-free");
        var envBefore = File.ReadAllText(EnvPath);
        var composeBefore = File.ReadAllText(ComposePath);
        cli.Err.GetStringBuilder().Clear();
        (await RunInitAsync(cli, "--force", "--org", "acme", "--accept-microsoft-license")).Should().Be(2);
        cli.Err.ToString().Should().Contain(ServerCommands.LicenseNotNeeded);
        File.ReadAllText(EnvPath).Should().Be(envBefore);
        File.ReadAllText(ComposePath).Should().Be(composeBefore);

        // With one organization on the Microsoft SDK kept, the flag applies (its SDK is installed already).
        FakeSdk.Install(_dir);
        cli.Process = new FakeProcessRunner();
        (await cli.RunAsync("server", "org", "add", "zenith", "--dir", _dir)).Should().Be(0, cli.Err.ToString());
        (await RunInitAsync(cli, "--force", "--org", "acme", "--org", "zenith", "--accept-microsoft-license")).Should().Be(0, cli.Err.ToString());
        ReadEnv(_dir)["ORG_ACME_SDK_MODE"].Should().Be("none");
        ReadEnv(_dir).Keys.Should().NotContain("ORG_ZENITH_SDK_MODE");
    }

    [Fact]
    public async Task Upgrade_moves_a_server_wide_sdk_free_mode_to_each_organization()
    {
        using var cli = new TestCli(_ => FakeHandler.Json(HttpStatusCode.OK, """{"status":"Healthy"}"""));
        await InitWithoutSdkAsync(cli, "--org", "acme", "--org", "zenith", "--sdk-free");
        MakeLegacy("none");
        var legacyEnv = File.ReadAllText(EnvPath);

        // status reports the resolved modes and writes nothing.
        (await cli.RunAsync("server", "status", "--dir", _dir, "-o", "json")).Should().Be(0, cli.Err.ToString());
        using (var doc = System.Text.Json.JsonDocument.Parse(cli.Out.ToString()))
            doc.RootElement.EnumerateArray().Select(r => r.GetProperty("sdkMode").GetString()).Should().Equal("none", "none");
        File.ReadAllText(EnvPath).Should().Be(legacyEnv);
        cli.Err.ToString().Should().NotContain(MigrationMarker);

        var runner = new FakeProcessRunner();
        cli.Process = runner;
        (await cli.RunAsync("server", "upgrade", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

        var after = File.ReadAllLines(EnvPath);
        after.Should().NotContain(l => l.StartsWith("XRMD_SDK_MODE=")).And.NotContain(LegacySdkModeComment);
        foreach (var org in new[] { "ACME", "ZENITH" })
            Array.IndexOf(after, $"ORG_{org}_SDK_MODE=none").Should().Be(Array.IndexOf(after, $"ORG_{org}_AUDIENCE=") + 1, org);
        after.Where(l => !Regex.IsMatch(l, "^ORG_[A-Z0-9]+_SDK_MODE="))
            .Should().Equal(legacyEnv.TrimEnd('\n').Split('\n').Where(l => !l.StartsWith("XRMD_SDK_MODE=") && l != LegacySdkModeComment),
                "every other line is kept, in order");
        File.ReadAllText(ComposePath).Should().NotContain("/var/lib/xrmd/sdk").And.NotContain("XRMD_SDK_MODE");
        foreach (var org in new[] { "acme", "zenith" })
            ComposeYaml.Resolve(_dir)["xrmd-" + org].Environment["Sdk__Mode"].Should().Be("none", org);
        var notice = ServerCommands.SdkModeMigrated(Installation.Load(_dir), "none");
        notice.Should().Contain("ORG_ACME_SDK_MODE=none, ORG_ZENITH_SDK_MODE=none");
        Count(cli.Err.ToString(), notice).Should().Be(1);
        Count(cli.Err.ToString(), MigrationMarker).Should().Be(1);
        runner.Calls.Select(c => c.Arguments[5]).Should().Equal("pull", "up");
    }

    [Fact]
    public async Task Up_moves_a_server_wide_sdk_free_mode_to_each_organization()
    {
        using var cli = new TestCli();
        await InitWithoutSdkAsync(cli, "--org", "acme", "--org", "zenith", "--sdk-free");
        MakeLegacy("none");
        cli.Process = new FakeProcessRunner();

        (await cli.RunAsync("server", "up", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

        var env = ReadEnv(_dir);
        env.Keys.Should().NotContain("XRMD_SDK_MODE");
        env["ORG_ACME_SDK_MODE"].Should().Be("none");
        env["ORG_ZENITH_SDK_MODE"].Should().Be("none");
        File.ReadAllText(EnvPath).Should().NotContain(LegacySdkModeComment);
        foreach (var org in new[] { "acme", "zenith" })
        {
            MountsSdk(org).Should().BeFalse(org);
            ComposeYaml.Resolve(_dir)["xrmd-" + org].Environment["Sdk__Mode"].Should().Be("none", org);
        }
        Count(cli.Err.ToString(), ServerCommands.SdkModeMigrated(Installation.Load(_dir), "none")).Should().Be(1);
    }

    [Fact]
    public async Task Up_drops_a_server_wide_standard_mode()
    {
        using var cli = new TestCli();
        await InitAsync(cli, "--org", "acme", "--org", "zenith");
        MakeLegacy("standard");
        cli.Process = new FakeProcessRunner();

        (await cli.RunAsync("server", "up", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

        var text = File.ReadAllText(EnvPath);
        text.Should().NotContain("XRMD_SDK_MODE").And.NotContain(LegacySdkModeComment);
        ReadEnv(_dir).Keys.Should().NotContain(k => k.EndsWith("_SDK_MODE", StringComparison.Ordinal));
        foreach (var org in new[] { "acme", "zenith" })
        {
            MountsSdk(org).Should().BeTrue(org);
            ComposeYaml.Resolve(_dir)["xrmd-" + org].Environment["Sdk__Mode"].Should().Be("standard", org);
        }
        var notice = ServerCommands.SdkModeMigrated(Installation.Load(_dir), "standard");
        notice.Should().Contain("XRMD_SDK_MODE=standard was removed: every organization keeps the Microsoft SDK, the default.");
        Count(cli.Err.ToString(), notice).Should().Be(1);
    }

    [Fact]
    public async Task A_second_upgrade_says_nothing_more()
    {
        using var cli = new TestCli(_ => FakeHandler.Json(HttpStatusCode.OK, """{"status":"Healthy"}"""));
        await InitWithoutSdkAsync(cli, "--org", "acme", "--org", "zenith", "--sdk-free");
        MakeLegacy("none");
        cli.Process = new FakeProcessRunner();
        (await cli.RunAsync("server", "upgrade", "--dir", _dir)).Should().Be(0, cli.Err.ToString());
        var envAfterFirst = File.ReadAllText(EnvPath);
        cli.Err.GetStringBuilder().Clear();

        (await cli.RunAsync("server", "upgrade", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

        cli.Err.ToString().Should().NotContain(MigrationMarker);
        File.ReadAllText(EnvPath).Should().Be(envAfterFirst);
    }

    [Fact]
    public async Task Org_add_and_remove_migrate_too()
    {
        using (var cli = new TestCli())
        {
            await InitWithoutSdkAsync(cli, "--org", "acme", "--org", "zenith", "--sdk-free");
            MakeLegacy("none");
            cli.Process = new FakeProcessRunner();

            (await cli.RunAsync("server", "org", "add", "zenith2", "--sdk-free", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

            var env = ReadEnv(_dir);
            env.Keys.Should().NotContain("XRMD_SDK_MODE");
            foreach (var org in new[] { "ACME", "ZENITH", "ZENITH2" }) env[$"ORG_{org}_SDK_MODE"].Should().Be("none", org);
            File.ReadAllText(EnvPath).Should().NotContain(LegacySdkModeComment);
            Count(cli.Err.ToString(), MigrationMarker).Should().Be(1);
            Count(cli.Err.ToString(), ServerCommands.SdkModeMigrated(Installation.Load(_dir), "none")).Should().Be(1);
        }
        Directory.Delete(_dir, recursive: true);

        using (var cli = new TestCli())
        {
            await InitWithoutSdkAsync(cli, "--org", "acme", "--org", "zenith", "--sdk-free");
            MakeLegacy("none");
            cli.Process = new FakeProcessRunner();

            (await cli.RunAsync("server", "org", "remove", "zenith", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

            var env = ReadEnv(_dir);
            env.Keys.Should().NotContain("XRMD_SDK_MODE");
            env["ORG_ACME_SDK_MODE"].Should().Be("none");
            env.Keys.Should().NotContain("ORG_ZENITH_SDK_MODE");
            var notice = ServerCommands.SdkModeMigrated(Installation.Load(_dir), "none");
            notice.Should().Contain("XRMD_SDK_MODE=none was replaced by ORG_ACME_SDK_MODE=none:");
            Count(cli.Err.ToString(), MigrationMarker).Should().Be(1);
            Count(cli.Err.ToString(), notice).Should().Be(1);
        }
    }

    [Fact]
    public async Task Init_force_over_a_server_wide_sdk_free_mode_migrates_with_the_notice()
    {
        using var cli = new TestCli();
        await InitWithoutSdkAsync(cli, "--org", "acme", "--sdk-free");
        MakeLegacy("none");

        await InitWithoutSdkAsync(cli, "--force", "--org", "acme", "--org", "nova");

        var env = ReadEnv(_dir);
        env["ORG_ACME_SDK_MODE"].Should().Be("none");
        env.Keys.Should().NotContain("ORG_NOVA_SDK_MODE").And.NotContain("XRMD_SDK_MODE");
        Count(cli.Err.ToString(), ServerCommands.SdkModeMigrated(Installation.Load(_dir), "none")).Should().Be(1);
    }

    [Fact]
    public async Task Init_force_over_a_legacy_single_service_sdk_free_env_keeps_the_xrmverse_sdk()
    {
        // A .env of the single-service layout (no XRMD_ORGS) with the server-wide key of S.2a to S.2r2 (S.2m1, Decision 4).
        Directory.CreateDirectory(_dir);
        File.WriteAllText(EnvPath, "SA_PASSWORD=x\nXRMD_PORT=5000\nSEED_ORG_NAME=xrmd\nXRMD_SDK_MODE=none\n");
        File.WriteAllText(ComposePath, "# Generated by `xrmd server init`. Start with: xrmd server up\nservices:\n  xrmd:\n    image: x\n");
        using var cli = new TestCli();

        await InitWithoutSdkAsync(cli, "--force", "--org", "xrmd");

        var env = ReadEnv(_dir);
        env["ORG_XRMD_SDK_MODE"].Should().Be("none");
        env.Keys.Should().NotContain("XRMD_SDK_MODE");
        MountsSdk("xrmd").Should().BeFalse();
        var notice = ServerCommands.SdkModeMigrated(Installation.Load(_dir), "none");
        notice.Should().Contain("XRMD_SDK_MODE=none was replaced by ORG_XRMD_SDK_MODE=none:");
        Count(cli.Err.ToString(), notice).Should().Be(1);
    }

    [Fact]
    public async Task Init_force_over_a_legacy_single_service_env_with_another_sdk_mode_exits_5()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(EnvPath, "SA_PASSWORD=x\nXRMD_PORT=5000\nSEED_ORG_NAME=xrmd\nXRMD_SDK_MODE=off\n");
        var envBefore = File.ReadAllText(EnvPath);
        using var cli = new TestCli();

        (await RunInitAsync(cli, "--force", "--org", "xrmd")).Should().Be(5, cli.Err.ToString());

        cli.Err.ToString().Should().Contain("XRMD_SDK_MODE");
        File.ReadAllText(EnvPath).Should().Be(envBefore);
    }

    [Fact]
    public async Task Status_shows_the_sdk_of_each_organization()
    {
        using var cli = new TestCli(_ => FakeHandler.Json(HttpStatusCode.OK, """{"status":"Healthy"}"""));
        await InitAsync(cli, "--org", "acme");
        cli.Process = new FakeProcessRunner();
        (await cli.RunAsync("server", "org", "add", "zenith", "--sdk-free", "--dir", _dir)).Should().Be(0, cli.Err.ToString());
        cli.Out.GetStringBuilder().Clear();

        (await cli.RunAsync("server", "status", "--dir", _dir)).Should().Be(0, cli.Err.ToString());
        var lines = cli.Out.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();
        lines.Should().HaveCount(3);
        lines[0].Should().MatchRegex(@"^org\s+url\s+sdk\s+status$");
        lines[1].Should().MatchRegex(@"^acme\s+http://localhost:5001/\s+Microsoft\s+Healthy$");
        lines[2].Should().MatchRegex(@"^zenith\s+http://localhost:5002/\s+xrmverse\s+Healthy$");
        cli.Out.ToString().Should().NotContain("SDK:");

        cli.Out.GetStringBuilder().Clear();
        (await cli.RunAsync("server", "status", "--dir", _dir, "-o", "json")).Should().Be(0, cli.Err.ToString());
        using (var doc = System.Text.Json.JsonDocument.Parse(cli.Out.ToString()))
            doc.RootElement.EnumerateArray().Select(r => r.GetProperty("sdkMode").GetString()).Should().Equal("standard", "none");

        // Organizations on the Microsoft SDK only: no sdk column, the table of before.
        Directory.Delete(_dir, recursive: true);
        await InitAsync(cli, "--org", "acme", "--org", "zenith");
        cli.Out.GetStringBuilder().Clear();
        (await cli.RunAsync("server", "status", "--dir", _dir)).Should().Be(0, cli.Err.ToString());
        lines = cli.Out.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();
        lines.Should().HaveCount(3);
        lines[0].Should().MatchRegex(@"^org\s+url\s+status$");
        lines[1].Should().MatchRegex(@"^acme\s+http://localhost:5001/\s+Healthy$");
        lines[2].Should().MatchRegex(@"^zenith\s+http://localhost:5002/\s+Healthy$");
    }
}
