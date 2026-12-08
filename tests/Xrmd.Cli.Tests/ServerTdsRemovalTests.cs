using System.Net;
using System.Text.Json;
using FluentAssertions;
using Xrmd.Cli.Commands;
using Xrmd.Cli.Server;

namespace Xrmd.Cli.Tests;

/// <summary>
/// The SQL (TDS) endpoint was removed (S.2r2): new installations have none, the options of an earlier release are refused with
/// the reason, a <c>.env</c> of an earlier release still loads, and <c>up</c> and <c>upgrade</c> remove what it left.
/// </summary>
public sealed class ServerTdsRemovalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "xrmd-server-tds-removal-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private static readonly string[] LocalInternal = ["--auth", "local", "--domain", "xrm.test", "--tls", "internal"];

    private Task<int> InitAsync(TestCli cli, params string[] extra) =>
        cli.RunAsync(["server", "init", "--dir", _dir, .. TestCli.Eula([.. LocalInternal, .. extra])]);

    public static IEnumerable<object[]> RemovedOptions() =>
    [
        ["init", "--tds-port", new[] { "--org", "acme", "--tds-port", "5558" }],
        ["init", "--tds-cert", new[] { "--org", "acme", "--tds-cert", "c", "--tds-key", "k" }],
        ["init", "--tds-key", new[] { "--org", "acme", "--tds-key", "k" }],
        ["org add", "--tds-port", new[] { "zenith", "--tds-port", "5559" }],
    ];

    [Theory]
    [MemberData(nameof(RemovedOptions))]
    public async Task Tds_options_are_refused_with_the_reason(string command, string option, string[] args)
    {
        using var cli = new TestCli();
        string? envBefore = null;
        if (command == "org add")
        {
            (await InitAsync(cli, "--org", "acme")).Should().Be(0, cli.Err.ToString());
            FakeSdk.Install(_dir);
            cli.Process = new FakeProcessRunner();
            envBefore = File.ReadAllText(Path.Combine(_dir, ".env"));
        }

        var exit = command == "org add"
            ? await cli.RunAsync(["server", "org", "add", .. args, "--dir", _dir])
            : await InitAsync(cli, args);

        exit.Should().Be(2, cli.Err.ToString());
        cli.Err.ToString().Should().Contain(ServerCommands.TdsOptionRemoved(option));
        ServerCommands.TdsOptionRemoved(option).Should().Be(
            $"{option}: the SQL (TDS) endpoint was removed, so {option} is no longer accepted. Read data through the Web API; " +
            "see https://xrmverse.com/docs/sql-endpoint.");
        if (command == "org add")
        {
            File.ReadAllText(Path.Combine(_dir, ".env")).Should().Be(envBefore);
            ((FakeProcessRunner)cli.Process!).Calls.Should().BeEmpty();
        }
        else
        {
            File.Exists(Path.Combine(_dir, ".env")).Should().BeFalse();
        }
        Directory.Exists(Path.Combine(_dir, "tds")).Should().BeFalse();
    }

    [Fact]
    public async Task Init_renders_no_sql_endpoint()
    {
        using var cli = new TestCli();

        (await InitAsync(cli, "--org", "acme", "--org", "zenith", "--expose-ports", "-o", "json")).Should().Be(0, cli.Err.ToString());

        using (var json = JsonDocument.Parse(cli.Out.ToString()))
            foreach (var org in json.RootElement.GetProperty("orgs").EnumerateArray())
                org.TryGetProperty("sqlServer", out _).Should().BeFalse();
        var env = ComposeYaml.ReadEnv(_dir);
        File.ReadAllLines(Path.Combine(_dir, ".env")).Should().NotContain(l => l.Contains("TDS", StringComparison.Ordinal));
        var services = ComposeYaml.Resolve(_dir);
        services.Keys.Should().NotContain("tds-certs");
        services.Values.SelectMany(s => s.Volumes).Should().NotContain(v => v.Contains("tds", StringComparison.OrdinalIgnoreCase));
        foreach (var org in new[] { "acme", "zenith" })
        {
            var service = services["xrmd-" + org];
            service.Environment.Keys.Should().NotContain(k => k.StartsWith("Tds__", StringComparison.Ordinal));
            service.Ports.Should().Equal([$"127.0.0.1:{env[$"ORG_{org.ToUpperInvariant()}_PORT"]}:5000"], "only its HTTP port");
        }
        Directory.Exists(Path.Combine(_dir, "tds")).Should().BeFalse();
    }

    [Fact]
    public async Task Status_and_doctor_have_no_sql_endpoint()
    {
        using var cli = new TestCli();
        cli.ResolveHost = (_, _) => Task.FromException<System.Net.IPAddress[]>(
            new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound));
        (await InitAsync(cli, "--org", "acme", "--org", "zenith")).Should().Be(0, cli.Err.ToString());

        cli.Out.GetStringBuilder().Clear();
        (await cli.RunAsync("server", "status", "--dir", _dir, "-o", "json")).Should().Be(1, "no organization has a profile yet");
        using (var json = JsonDocument.Parse(cli.Out.ToString()))
        {
            json.RootElement.GetArrayLength().Should().Be(2, "one row per organization");
            foreach (var row in json.RootElement.EnumerateArray())
            {
                row.TryGetProperty("tdsPort", out _).Should().BeFalse();
                row.TryGetProperty("tdsCertificateExpires", out _).Should().BeFalse();
            }
        }

        cli.Out.GetStringBuilder().Clear();
        await cli.RunAsync("server", "doctor", "--dir", _dir, "-o", "json");
        using (var json = JsonDocument.Parse(cli.Out.ToString()))
        {
            json.RootElement.GetArrayLength().Should().Be(2, "one row per organization");
            foreach (var row in json.RootElement.EnumerateArray())
            {
                row.TryGetProperty("tdsPort", out _).Should().BeFalse();
                row.GetProperty("checks").EnumerateArray().Select(c => c.GetProperty("name").GetString())
                    .Should().NotContain("tds-certificate").And.NotBeEmpty();
            }
        }
    }

    [Fact]
    public async Task A_legacy_env_loads_and_keeps_its_tds_lines()
    {
        using var cli = new TestCli();
        (await InitAsync(cli, "--org", "acme", "--org", "zenith")).Should().Be(0, cli.Err.ToString());
        WriteLegacyTds(_dir, ("acme", "5558"), ("zenith", "5559"));
        File.AppendAllText(Path.Combine(_dir, ".env"), "XRMD_TDS_BIND=127.0.0.1\n");

        var installation = Installation.Load(_dir);

        installation.RemovedTdsSettings.Should().Equal(
            new KeyValuePair<string, string>("ORG_ACME_TDS_PORT", "5558"),
            new KeyValuePair<string, string>("ORG_ZENITH_TDS_PORT", "5559"),
            new KeyValuePair<string, string>("XRMD_TDS_BIND", "127.0.0.1"));
        installation.LegacyTdsPath.Should().Be(Path.Combine(installation.Directory, "tds"));
        installation.Save();
        var lines = File.ReadAllLines(Path.Combine(_dir, ".env"));
        lines.Where(l => l.Contains("TDS", StringComparison.Ordinal))
            .Should().Equal("ORG_ACME_TDS_PORT=5558", "ORG_ZENITH_TDS_PORT=5559", "XRMD_TDS_BIND=127.0.0.1");
        ComposeYaml.Resolve(_dir).Keys.Should().NotContain("tds-certs", "Save renders the compose file without the endpoint");
    }

    [Fact]
    public async Task Write_legacy_tds_writes_what_an_earlier_release_rendered()
    {
        using var cli = new TestCli();
        (await InitAsync(cli, "--org", "acme", "--org", "zenith")).Should().Be(0, cli.Err.ToString());

        WriteLegacyTds(_dir, ("acme", "5558"), ("zenith", "5559"));

        var env = ComposeYaml.ReadEnv(_dir);
        env["ORG_ACME_TDS_PORT"].Should().Be("5558");
        env["ORG_ZENITH_TDS_PORT"].Should().Be("5559");
        var services = ComposeYaml.Resolve(_dir);
        services["tds-certs"].Environment["TDS_ORGS"].Should().Be("acme=acme.xrm.test zenith=zenith.xrm.test");
        services["tds-certs"].Volumes.Should().Equal("caddy-data:/data:ro", "./tds:/out");
        services["xrmd-acme"].Ports.Should().Equal("0.0.0.0:5558:5558");
        services["xrmd-zenith"].Ports.Should().Equal("0.0.0.0:5559:5558");
        services["xrmd-acme"].Volumes.Should().Contain("./tds/acme:/run/xrmd/tds:ro");
        services["xrmd-zenith"].Environment["Tds__CertificatePath"].Should().Be("/run/xrmd/tds/zenith.xrm.test.crt");
        ComposeRenderer.IsGenerated(File.ReadAllText(Path.Combine(_dir, "docker-compose.yml"))).Should().BeTrue();
    }

    // ---- An existing installation loses the endpoint on `up` and `upgrade` (S.2r2, Decision 4) ----

    private string EnvPath => Path.Combine(_dir, ".env");
    private string ComposePath => Path.Combine(_dir, "docker-compose.yml");
    private string TdsPath => Path.Combine(_dir, "tds");

    private static readonly KeyValuePair<string, string>[] LegacySettings =
    [
        new("ORG_ACME_TDS_PORT", "5558"), new("ORG_ZENITH_TDS_PORT", "5559"), new("XRMD_TDS_BIND", "127.0.0.1"),
    ];

    private static TestCli HealthyCli() => new(_ => FakeHandler.Json(HttpStatusCode.OK, """{"status":"Healthy"}"""));

    /// <summary>
    /// An installation of two organizations (local identity provider, the generated proxy with Caddy's internal CA, unless
    /// <paramref name="init"/> says otherwise), its SDK and a dev profile per organization (the health probes of <c>status</c>
    /// and <c>upgrade</c>). Returns its <c>.env</c> as this release wrote it.
    /// </summary>
    private async Task<string> InstalledAsync(TestCli cli, params string[] init)
    {
        var exit = init.Length == 0
            ? await InitAsync(cli, "--org", "acme", "--org", "zenith")
            : await cli.RunAsync(["server", "init", "--dir", _dir, .. TestCli.Eula(["--auth", "local", "--domain", "xrm.test", .. init])]);
        exit.Should().Be(0, cli.Err.ToString());
        FakeSdk.Install(_dir);
        var store = new Xrmd.Cli.Config.ProfileStore(cli.ConfigDir);
        var config = store.Load();
        foreach (var org in Installation.Load(_dir).Orgs)
            config.Profiles[org.Name] = new Xrmd.Cli.Config.Profile
            {
                Url = org.ClientUrl, Mode = Xrmd.Cli.Config.AuthModes.Dev, ObjectId = org.AdminObjectId,
                SigningKeyEnv = Xrmd.Cli.Auth.DevTokenProvider.DefaultSigningKeyEnv,
            };
        store.Save(config);
        return File.ReadAllText(EnvPath);
    }

    /// <summary>
    /// What an earlier release left: <see cref="WriteLegacyTds"/> for both organizations, <c>XRMD_TDS_BIND</c>, and the pair
    /// tds-certs copied into <c>tds/acme/</c>.
    /// </summary>
    private void WriteLegacyInstallation()
    {
        WriteLegacyTds(_dir, ("acme", "5558"), ("zenith", "5559"));
        File.AppendAllText(EnvPath, "XRMD_TDS_BIND=127.0.0.1\n");
        Directory.CreateDirectory(Path.Combine(TdsPath, "acme"));
        File.WriteAllText(Path.Combine(TdsPath, "acme", "acme.xrm.test.crt"), "certificate");
        File.WriteAllText(Path.Combine(TdsPath, "acme", "acme.xrm.test.key"), "private key");
    }

    /// <summary>A runner whose <c>docker compose cp</c> exports Caddy's root (<c>up</c> with the internal CA) and whose other calls succeed.</summary>
    private static FakeProcessRunner Runner(TestCli cli, Func<ProcessSpec, ProcessResult?>? respond = null)
    {
        var root = TestCertificates.CreateRoot(cli.Clock.GetUtcNow());
        return new FakeProcessRunner
        {
            Respond = spec =>
            {
                if (respond?.Invoke(spec) is { } answer) return answer;
                if (!Command(spec).StartsWith("cp ", StringComparison.Ordinal)) return null;
                TestCertificates.WritePem(root, spec.Arguments[^1]);
                return new ProcessResult(0, "", "");
            },
        };
    }

    /// <summary>The <c>docker compose</c> command of <paramref name="spec"/>, without the file arguments.</summary>
    private static string Command(ProcessSpec spec) => string.Join(' ', spec.Arguments.SkipWhile(a => a != "--env-file").Skip(2));

    private static IEnumerable<string> Commands(FakeProcessRunner runner) => runner.Calls.Select(Command);

    private static int Occurrences(string text, string value)
    {
        var count = 0;
        for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private void ShouldHaveNoSqlEndpoint(string envBefore)
    {
        File.ReadAllText(EnvPath).Should().Be(envBefore, "every other line of .env is kept byte for byte");
        File.ReadAllText(ComposePath).Should().NotContain("tds-certs").And.NotContain("Tds__").And.NotContain("5558").And.NotContain("5559");
        Directory.Exists(TdsPath).Should().BeFalse();
    }

    [Fact]
    public async Task Upgrade_removes_the_sql_endpoint_of_an_installation()
    {
        using var cli = HealthyCli();
        var envBefore = await InstalledAsync(cli);
        WriteLegacyInstallation();
        var runner = Runner(cli);
        bool? tdsAtUp = null;
        cli.Process = new UpSpy(runner, () => tdsAtUp ??= Directory.Exists(TdsPath));

        (await cli.RunAsync("server", "upgrade", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

        ShouldHaveNoSqlEndpoint(envBefore);
        Commands(runner).Should().Contain("up -d --remove-orphans");
        tdsAtUp.Should().BeTrue("tds/ is deleted only after up -d --remove-orphans removed the tds-certs container");
        var notice = ServerCommands.TdsRemovedNotice(Installation.Load(_dir), LegacySettings, folderDeleted: true);
        notice.Should().Be(
            "Removed the SQL (TDS) endpoint, which this release no longer has: ORG_ACME_TDS_PORT, ORG_ZENITH_TDS_PORT, XRMD_TDS_BIND " +
            $"from .env, the tds-certs service and {TdsPath}. Close the former ports (5558, 5559) in your firewall. " +
            "See https://xrmverse.com/docs/sql-endpoint.");
        Occurrences(cli.Err.ToString(), notice).Should().Be(1);
        Occurrences(cli.Err.ToString(), "SQL (TDS)").Should().Be(1, "the notice is printed once");
    }

    [Fact]
    public async Task Upgrade_behind_your_own_proxy_keeps_the_tds_pair_and_names_it()
    {
        using var cli = HealthyCli();
        var envBefore = await InstalledAsync(cli, "--org", "acme", "--org", "zenith", "--no-proxy", "--trusted-proxy", "10.0.0.5");
        var certs = Path.Combine(_dir, "certs");
        var (cert, key) = ServerCommandsTests.WriteCertificatePair(Path.Combine(_dir, "pair"));
        Directory.CreateDirectory(certs);
        File.Move(cert, Path.Combine(certs, "tds.crt"));
        File.Move(key, Path.Combine(certs, "tds.key"));
        WriteLegacyInstallation();
        var services = ComposeYaml.Resolve(_dir);
        services["tds-certs"].Environment["TDS_PAIR"].Should().Be("tds", "the legacy render of the customer's own proxy");
        services["xrmd-acme"].Ports.Should().HaveCount(2);
        cli.Process = Runner(cli);

        (await cli.RunAsync("server", "upgrade", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

        ShouldHaveNoSqlEndpoint(envBefore);
        File.Exists(Path.Combine(certs, "tds.crt")).Should().BeTrue("the customer's own files are never deleted");
        File.Exists(Path.Combine(certs, "tds.key")).Should().BeTrue();
        var notice = ServerCommands.TdsRemovedNotice(Installation.Load(_dir), LegacySettings, folderDeleted: true);
        notice.Should().EndWith(
            "See https://xrmverse.com/docs/sql-endpoint. certs/tds.crt and certs/tds.key are no longer used; delete them when you like.");
        Occurrences(cli.Err.ToString(), notice).Should().Be(1);
    }

    [Fact]
    public async Task Up_removes_it_too()
    {
        using var cli = HealthyCli();
        var envBefore = await InstalledAsync(cli);
        WriteLegacyInstallation();
        cli.Process = Runner(cli);

        (await cli.RunAsync("server", "up", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

        ShouldHaveNoSqlEndpoint(envBefore);
    }

    [Fact]
    public async Task A_second_upgrade_says_nothing_more()
    {
        using var cli = HealthyCli();
        await InstalledAsync(cli);
        WriteLegacyInstallation();
        cli.Process = Runner(cli);
        (await cli.RunAsync("server", "upgrade", "--dir", _dir)).Should().Be(0, cli.Err.ToString());
        cli.Err.ToString().Should().Contain("SQL (TDS)");
        cli.Err.GetStringBuilder().Clear();

        (await cli.RunAsync("server", "upgrade", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

        cli.Err.ToString().Should().NotContain("SQL (TDS)");
    }

    [Fact]
    public async Task A_failed_up_leaves_the_folder_for_the_next_up()
    {
        using var cli = HealthyCli();
        await InstalledAsync(cli);
        WriteLegacyInstallation();
        cli.Process = Runner(cli, spec => Command(spec) == "up -d --remove-orphans" ? new ProcessResult(1, "", "compose failed") : null);

        (await cli.RunAsync("server", "up", "--dir", _dir)).Should().Be(1, "the command fails as it does today");

        File.ReadAllLines(EnvPath).Should().NotContain(l => l.Contains("TDS", StringComparison.Ordinal), ".env was saved before up -d");
        Directory.Exists(TdsPath).Should().BeTrue("up -d did not remove the tds-certs container");
        cli.Err.ToString().Should().NotContain("Removed the SQL (TDS) endpoint");

        cli.Err.GetStringBuilder().Clear();
        cli.Process = Runner(cli);
        (await cli.RunAsync("server", "up", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

        Directory.Exists(TdsPath).Should().BeFalse();
        var notice = ServerCommands.TdsRemovedNotice(Installation.Load(_dir), [], folderDeleted: true);
        notice.Should().Be($"Removed the SQL (TDS) endpoint, which this release no longer has: the tds-certs service and {TdsPath}. " +
                           "See https://xrmverse.com/docs/sql-endpoint.");
        Occurrences(cli.Err.ToString(), notice).Should().Be(1);
    }

    [Theory]
    [InlineData("ORG_ACME_TDS_PORT=", "ORG_ACME_TDS_PORT", null)]
    [InlineData("ORG_ACME_TDS_PORT=abc", "ORG_ACME_TDS_PORT", null)]
    [InlineData("ORG_ACME_TDS_PORT=80", "ORG_ACME_TDS_PORT", "80")]
    [InlineData("ORG_GHOST_TDS_PORT=5600", "ORG_GHOST_TDS_PORT", "5600")]
    [InlineData("XRMD_TDS_BIND=0.0.0.0", "XRMD_TDS_BIND", null)]
    public async Task Leftover_tds_settings_of_any_shape_are_removed(string line, string key, string? port)
    {
        using var cli = HealthyCli();
        var envBefore = await InstalledAsync(cli);
        File.AppendAllText(EnvPath, line + "\n");

        Installation.Load(_dir).RemovedTdsSettings.Select(s => s.Key).Should().Equal(key);
        cli.Process = Runner(cli);
        (await cli.RunAsync("server", "upgrade", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

        File.ReadAllText(EnvPath).Should().Be(envBefore);
        var err = cli.Err.ToString();
        err.Should().Contain($"Removed the SQL (TDS) endpoint, which this release no longer has: {key} from .env and the tds-certs service.");
        if (port is null) err.Should().NotContain("Close the former ports");
        else err.Should().Contain($"Close the former ports ({port}) in your firewall.");
    }

    [Fact]
    public async Task Status_and_doctor_name_the_leftover_settings()
    {
        using var cli = HealthyCli();
        cli.ResolveHost = (_, _) => Task.FromException<IPAddress[]>(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound));
        await InstalledAsync(cli);
        WriteLegacyInstallation();
        var envBefore = File.ReadAllText(EnvPath);
        var composeBefore = File.ReadAllText(ComposePath);
        var text = ServerCommands.TdsSettingsLeft(Installation.Load(_dir));
        text.Should().Be(
            $"{EnvPath} still sets ORG_ACME_TDS_PORT, ORG_ZENITH_TDS_PORT, XRMD_TDS_BIND: the SQL (TDS) endpoint was removed and these " +
            $"settings do nothing. `xrmd server upgrade --dir {_dir}` (or `up`) removes them, the tds-certs service and {TdsPath}. " +
            "See https://xrmverse.com/docs/sql-endpoint.");

        (await cli.RunAsync("server", "status", "--dir", _dir)).Should().Be(0, cli.Err.ToString());
        cli.Err.ToString().Should().Contain(text);

        cli.Out.GetStringBuilder().Clear();
        await cli.RunAsync("server", "doctor", "--dir", _dir, "-o", "json");
        using (var json = JsonDocument.Parse(cli.Out.ToString()))
        {
            json.RootElement.GetArrayLength().Should().Be(2, "one row per organization");
            foreach (var row in json.RootElement.EnumerateArray())
                row.GetProperty("checks").EnumerateArray()
                    .Where(c => c.GetProperty("name").GetString() == "sql-endpoint-removed")
                    .Select(c => (c.GetProperty("status").GetString(), c.GetProperty("detail").GetString()))
                    .Should().Equal(("warning", text));
        }

        File.ReadAllText(EnvPath).Should().Be(envBefore, "neither writes .env");
        File.ReadAllText(ComposePath).Should().Be(composeBefore);
        Directory.Exists(TdsPath).Should().BeTrue();
    }

    [Fact]
    public async Task An_undeletable_tds_folder_is_reported_on_every_run()
    {
        using var cli = HealthyCli();
        cli.ResolveHost = (_, _) => Task.FromException<IPAddress[]>(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound));
        await InstalledAsync(cli);
        WriteLegacyInstallation();
        var deletes = new List<string>();
        cli.DeleteLegacyTdsFolder = deletes.Add; // the delete fails quietly, as it does for a folder the user cannot remove
        cli.Process = Runner(cli);
        var text = ServerCommands.TdsFolderNotDeleted(Installation.Load(_dir));
        text.Should().Be($"Could not delete {TdsPath}, which holds copies of the former SQL (TDS) endpoint certificates and their " +
                         "private keys: delete it yourself. See https://xrmverse.com/docs/sql-endpoint.");

        (await cli.RunAsync("server", "up", "--dir", _dir)).Should().Be(0, cli.Err.ToString());
        var err = cli.Err.ToString();
        err.Should().Contain("Removed the SQL (TDS) endpoint, which this release no longer has: ORG_ACME_TDS_PORT, ORG_ZENITH_TDS_PORT, " +
                             "XRMD_TDS_BIND from .env and the tds-certs service.");
        Occurrences(err, text).Should().Be(1);

        (await cli.RunAsync("server", "up", "--dir", _dir)).Should().Be(0, cli.Err.ToString());
        cli.Err.ToString().Should().NotContain("Removed the SQL (TDS) endpoint");
        Occurrences(cli.Err.ToString(), text).Should().Be(1, "said again on every run until the folder is gone");
        deletes.Should().Equal(TdsPath, TdsPath);
        Directory.Exists(TdsPath).Should().BeTrue();

        var left = ServerCommands.TdsFolderLeft(Installation.Load(_dir));
        left.Should().Be($"{TdsPath} is left from the removed SQL (TDS) endpoint and holds copies of certificates and their private keys: " +
                         $"`xrmd server upgrade --dir {_dir}` (or `up`) deletes it; if it cannot, delete it yourself. " +
                         "See https://xrmverse.com/docs/sql-endpoint.");
        (await cli.RunAsync("server", "status", "--dir", _dir)).Should().Be(0, cli.Err.ToString());
        Occurrences(cli.Err.ToString(), left).Should().Be(1);
        await cli.RunAsync("server", "doctor", "--dir", _dir, "-o", "json");
        using var json = JsonDocument.Parse(cli.Out.ToString());
        json.RootElement.GetArrayLength().Should().Be(2);
        foreach (var row in json.RootElement.EnumerateArray())
            row.GetProperty("checks").EnumerateArray()
                .Where(c => c.GetProperty("name").GetString() == "sql-endpoint-removed")
                .Select(c => (c.GetProperty("status").GetString(), c.GetProperty("detail").GetString()))
                .Should().Equal(("warning", left));
    }

    [Fact]
    public async Task Org_add_and_remove_refuse_until_the_upgrade()
    {
        using var cli = HealthyCli();
        await InstalledAsync(cli);
        WriteLegacyInstallation();
        var envBefore = File.ReadAllText(EnvPath);
        var composeBefore = File.ReadAllText(ComposePath);
        var runner = Runner(cli);
        cli.Process = runner;
        var text = ServerCommands.TdsSettingsBlock(Installation.Load(_dir));
        text.Should().Be(
            $"{EnvPath} still sets ORG_ACME_TDS_PORT, ORG_ZENITH_TDS_PORT, XRMD_TDS_BIND of the removed SQL (TDS) endpoint: run " +
            $"`xrmd server upgrade --dir {_dir}` (or `up`) first, which removes them. Nothing was changed.");

        (await cli.RunAsync("server", "org", "add", "zenith2", "--dir", _dir)).Should().Be(5);
        cli.Err.ToString().Should().Contain(text);
        cli.Err.GetStringBuilder().Clear();
        (await cli.RunAsync("server", "org", "remove", "zenith", "--dir", _dir, "--yes")).Should().Be(5);
        cli.Err.ToString().Should().Contain(text);

        File.ReadAllText(EnvPath).Should().Be(envBefore);
        File.ReadAllText(ComposePath).Should().Be(composeBefore);
        runner.Calls.Should().BeEmpty();
    }

    /// <summary>Runs <paramref name="onUp"/> when <c>docker compose up -d --remove-orphans</c> is asked for, then delegates.</summary>
    private sealed class UpSpy(IProcessRunner inner, Action onUp) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken = default)
        {
            if (spec.Arguments.Contains("up") && spec.Arguments.Contains("--remove-orphans")) onUp();
            return inner.RunAsync(spec, cancellationToken);
        }
    }

    /// <summary>
    /// Makes the installation in <paramref name="dir"/> (initialized with <c>--auth local</c> and a domain, behind the generated
    /// proxy or the customer's own) look as an earlier release with the SQL (TDS) endpoint rendered it for <paramref name="ports"/>:
    /// their <c>ORG_&lt;ORG&gt;_TDS_PORT</c> keys appended to <c>.env</c>, and the <c>tds-certs</c> service, each organization's
    /// certificate folder, port and <c>Tds__*</c> settings in its compose file (the text of that release's render).
    /// </summary>
    internal static void WriteLegacyTds(string dir, params (string Org, string Value)[] ports)
    {
        var envPath = Path.Combine(dir, ".env");
        var env = ComposeYaml.ReadEnv(dir);
        var domain = env["XRMD_DOMAIN"];
        // Where tds-certs took the pair from, and how often (that release's TdsPairSource and TdsCopyInterval).
        var (pair, interval, source) = (env.GetValueOrDefault("PROXY_MODE"), env.GetValueOrDefault("TLS_MODE")) switch
        {
            ("external", _) => ("tds", "300", "./certs:/certs:ro"),
            (_, "files") => ("server", "300", "./certs:/certs:ro"),
            (_, "internal") => ("", "3600", "caddy-data:/data:ro"),
            _ => ("", "43200", "caddy-data:/data:ro"),
        };
        File.AppendAllText(envPath, string.Concat(ports.Select(p => $"ORG_{p.Org.ToUpperInvariant()}_TDS_PORT={p.Value}\n")));

        var composePath = Path.Combine(dir, "docker-compose.yml");
        var compose = File.ReadAllText(composePath).Replace("\r\n", "\n");
        var firstOrg = compose.IndexOf("\n  xrmd-", StringComparison.Ordinal);
        firstOrg.Should().BePositive("the compose file has an organization service");
        compose = compose.Insert(firstOrg, LegacyTdsCertsService
            .Replace("@TDS_ORGS@", string.Join(' ', ports.Select(p => $"{p.Org}={p.Org}.{domain}")), StringComparison.Ordinal)
            .Replace("@TDS_PAIR@", pair, StringComparison.Ordinal)
            .Replace("@TDS_INTERVAL@", interval, StringComparison.Ordinal)
            .Replace("@TDS_SOURCE@", source, StringComparison.Ordinal));
        foreach (var (org, _) in ports)
        {
            var key = org.ToUpperInvariant();
            var host = $"{org}.{domain}";
            var start = compose.IndexOf($"\n  xrmd-{org}:\n", StringComparison.Ordinal);
            start.Should().BePositive($"the compose file has the service xrmd-{org}");
            compose = InsertAfter(compose, start, $"      - ./secrets/{org}:/run/xrmd/secrets\n",
                "      # This organization's own SQL endpoint certificate folder (never another's), filled by the tds-certs service.\n" +
                $"      - ./tds/{org}:/run/xrmd/tds:ro\n");
            var tdsPort =
                "      # The SQL (TDS) endpoint, on every address by default (XRMD_TDS_BIND in .env); clients connect to <host>,<port> with TLS.\n" +
                $"      - \"${{XRMD_TDS_BIND:-0.0.0.0}}:${{ORG_{key}_TDS_PORT:?set ORG_{key}_TDS_PORT in .env}}:5558\"\n";
            // A service that publishes its HTTP port (own proxy, --expose-ports) gets the line after it, else its own ports: key.
            var httpPort = $"ORG_{key}_PORT:?set ORG_{key}_PORT in .env}}:5000\"\n";
            compose = compose.IndexOf(httpPort, start, StringComparison.Ordinal) > 0
                ? InsertAfter(compose, start, httpPort, tdsPort)
                : InsertBefore(compose, start, "    networks:\n", "    ports:\n" + tdsPort);
            compose = InsertAfter(compose, start, "      Idp__InitialAdminPasswordFile: /run/xrmd/secrets/admin-password\n",
                "      # The SQL (TDS) endpoint: SQL logins of the local identity provider, over TLS with the public host's certificate\n" +
                "      # (copied by tds-certs; the server reloads it when it changes).\n" +
                "      Tds__Port: 5558\n" +
                $"      Tds__CertificatePath: /run/xrmd/tds/{host}.crt\n" +
                $"      Tds__PrivateKeyPath: /run/xrmd/tds/{host}.key\n");
        }
        File.WriteAllText(composePath, compose);

        static string InsertAfter(string text, int from, string anchor, string insert)
        {
            var at = text.IndexOf(anchor, from, StringComparison.Ordinal);
            at.Should().BePositive($"the service has the line '{anchor.Trim()}'");
            return text.Insert(at + anchor.Length, insert);
        }

        static string InsertBefore(string text, int from, string anchor, string insert)
        {
            var at = text.IndexOf(anchor, from, StringComparison.Ordinal);
            at.Should().BePositive($"the service has the line '{anchor.Trim()}'");
            return text.Insert(at, insert);
        }
    }

    /// <summary>
    /// The <c>tds-certs</c> service as the last release with the SQL (TDS) endpoint rendered it; <c>@TDS_PAIR@</c>,
    /// <c>@TDS_INTERVAL@</c> and <c>@TDS_SOURCE@</c> (its certificate volume) depend on the proxy and TLS mode.
    /// </summary>
    private const string LegacyTdsCertsService = """
          # The SQL (TDS) endpoint certificates (ORG_<ORG>_TDS_PORT). The server runs as uid 1654 and cannot read the certificates where
          # they are kept (Caddy's storage is root's, mode 0600; certs/ is the host user's, mode 0600). This service copies each
          # organization's pair into tds/<org>/<host>.crt|.key with group 1654 and mode 0640 (tds/<org>: group 1654, mode 0750), at
          # start and then every TDS_INTERVAL seconds; only regular, unlinked files are read and no symbolic link is followed.
          # TDS_ORGS: <org>=<host> pairs; TDS_PAIR: empty for Caddy's storage, else the pair certs/<name>.crt|.key.
          tds-certs:
            image: ${XRMD_IMAGE:?set XRMD_IMAGE in .env}
            user: "0:0"
            restart: unless-stopped
            network_mode: none
            environment:
              TDS_ORGS: "@TDS_ORGS@"
              TDS_PAIR: "@TDS_PAIR@"
              TDS_INTERVAL: "@TDS_INTERVAL@"
            entrypoint:
              - bash
              - -c
              - |
                # tds-certs (plan 3.3, ruling T12): copies the TLS pair of each organization's SQL (TDS) endpoint into ./tds/<org>/<host>.crt|.key,
                # readable by the server (uid 1654) through group 1654. TDS_ORGS lists "<org>=<host>" pairs; TDS_PAIR is empty for Caddy's
                # storage (the newest <issuer>/<host>/<host>.crt|.key), otherwise the name of a pair in /certs (<name>.crt|.key). Only regular
                # files with a single link are read, and no symbolic link is ever followed (find -P); ./tds/<org> must be a folder owned by the
                # owner of ./tds (the host user, who keeps owning the copies). Runs at start, then every TDS_INTERVAL seconds, or every 60 s
                # while a pair is missing (an ACME certificate is issued a moment after the proxy starts).
                set -u
                caddy=/data/caddy/certificates
                certs=/certs
                out=/out
                gid=1654

                # Prints $$1 when it is a regular file with a single link (a symbolic link is not followed).
                regular() {
                  find -P "$$1" -maxdepth 0 -type f -links 1 2>/dev/null
                }

                # Prints "<crt> <key>" for the newest certificate of host $$1 in Caddy's storage whose key is there too.
                caddy_pair() {
                  local mtime crt key
                  find -P "$$caddy" -mindepth 3 -maxdepth 3 -type f -links 1 -path "$$caddy/*/$$1/$$1.crt" -printf '%T@ %p\n' 2>/dev/null | sort -rn |
                    while read -r mtime crt; do
                      key=$${crt%.crt}.key
                      if [ -n "$$(regular "$$key")" ]; then
                        printf '%s %s\n' "$$crt" "$$key"
                        break
                      fi
                    done
                }

                # Copies the pair of organization $$1 (host $$2) into $$out/$$1 when it changed; non-zero when it has none yet or cannot copy it.
                sync_org() {
                  local org=$$1 host=$$2 crt key dir owner ext src dest tmp pair
                  if [ -n "$${TDS_PAIR:-}" ]; then
                    crt=$$certs/$$TDS_PAIR.crt
                    key=$$certs/$$TDS_PAIR.key
                    if [ -z "$$(regular "$$crt")" ] || [ -z "$$(regular "$$key")" ]; then
                      echo "tds-certs: $$org: $$crt and $$key must be regular files (not symbolic links); nothing copied"
                      return 1
                    fi
                  else
                    pair=$$(caddy_pair "$$host")
                    if [ -z "$$pair" ]; then
                      echo "tds-certs: $$org: Caddy holds no certificate for $$host yet"
                      return 1
                    fi
                    crt=$${pair% *}
                    key=$${pair#* }
                  fi
                  dir=$$out/$$org
                  owner=$$(stat -c %u "$$out")
                  if [ -L "$$dir" ] || [ ! -d "$$dir" ] || [ "$$(stat -c %u "$$dir")" != "$$owner" ]; then
                    echo "tds-certs: $$org: $$dir is not a folder owned by uid $$owner (xrmd server init|org add creates it); nothing copied"
                    return 1
                  fi
                  # As secrets-init: find -P acts on the folder itself, never on what a symbolic link swapped in after the check points to.
                  find -P "$$dir" -maxdepth 0 -type d -user "$$owner" -exec chgrp "$$gid" {} + -exec chmod 0750 {} + || return 1
                  for ext in crt key; do
                    if [ "$$ext" = crt ]; then src=$$crt; else src=$$key; fi
                    dest=$$dir/$$host.$$ext
                    if [ -n "$$(regular "$$dest")" ] && cmp -s "$$src" "$$dest"; then continue; fi
                    tmp=$$dir/.$$host.$$ext.tmp
                    if ! { rm -f "$$tmp" && install -m 0640 -o "$$owner" -g "$$gid" "$$src" "$$tmp" && mv -fT "$$tmp" "$$dest"; }; then
                      rm -f "$$tmp"
                      echo "tds-certs: $$org: cannot write $$dest"
                      return 1
                    fi
                    echo "tds-certs: $$org: copied $$host.$$ext"
                  done
                }

                while :; do
                  wait=$${TDS_INTERVAL:-43200}
                  for entry in $${TDS_ORGS:-}; do
                    sync_org "$${entry%%=*}" "$${entry#*=}" || wait=60
                  done
                  if [ -n "$${TDS_ONCE:-}" ]; then exit 0; fi
                  sleep "$$wait"
                done
            volumes:
              - @TDS_SOURCE@
              - ./tds:/out


        """;
}
