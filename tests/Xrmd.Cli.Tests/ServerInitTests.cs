using System.Text.RegularExpressions;
using FluentAssertions;
using Xrmd.Cli.Server;

namespace Xrmd.Cli.Tests;

/// <summary><c>xrmd server init --auth local</c> (plan 2.8, Task 5): Local mode, the generated administrator and the one-shot password file.</summary>
public sealed partial class ServerInitTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "xrmd-server-init-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private static Dictionary<string, string> ReadEnv(string dir) =>
        File.ReadAllLines(Path.Combine(dir, ".env")).Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Select(l => l.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);

    private Task<int> InitAsync(TestCli cli, params string[] extra) =>
        cli.RunAsync(["server", "init", "--dir", _dir, .. TestCli.Eula(extra), "--auth", "local"]);

    [GeneratedRegex(@"Initial admin password for (\w+) \(shown once\): (\S+)")]
    private static partial Regex PasswordLine();

    [Fact]
    public async Task Init_local_writes_the_mode_the_admin_and_a_one_shot_password_file()
    {
        using var cli = new TestCli();

        (await InitAsync(cli, "--org", "acme", "--domain", "xrm.test", "--tls", "internal")).Should().Be(0, cli.Err.ToString());

        var env = ReadEnv(_dir);
        env["AUTH_MODE"].Should().Be("Local");
        env["AUTH_TENANT_ID"].Should().BeEmpty();
        env["AUTH_DEV_SIGNING_KEY"].Should().BeEmpty();
        Guid.TryParse(env["ORG_ACME_ADMIN_OBJECT_ID"], out var oid).Should().BeTrue();
        oid.Should().NotBe(Guid.Empty);

        var shown = PasswordLine().Match(cli.Out.ToString());
        shown.Success.Should().BeTrue(cli.Out.ToString());
        shown.Groups[1].Value.Should().Be("acme");
        var password = shown.Groups[2].Value;
        password.Should().HaveLength(20).And.MatchRegex("^[A-Za-z0-9]+$");

        var file = Path.Combine(_dir, "secrets", "acme", "admin-password");
        File.ReadAllText(file).TrimEnd('\n').Should().Be(password);
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(file).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.ReadAllText(Path.Combine(_dir, ".env")).Should().NotContain(password, "the password never reaches .env");
        File.ReadAllText(Path.Combine(_dir, "docker-compose.yml")).Should().NotContain(password);
    }

    [Fact]
    public async Task Init_local_compose_mounts_the_secrets_and_names_the_file_per_org()
    {
        using var cli = new TestCli();

        (await InitAsync(cli, "--org", "acme", "--org", "zenith", "--domain", "xrm.test", "--tls", "internal")).Should().Be(0, cli.Err.ToString());

        var compose = File.ReadAllText(Path.Combine(_dir, "docker-compose.yml"));
        compose.Should().Contain("Auth__Mode: ${AUTH_MODE:-Development}");
        Regex.Matches(compose, Regex.Escape("Idp__InitialAdminPasswordFile: /run/xrmd/secrets/admin-password")).Should().HaveCount(2);
        compose.Should().Contain("- ./secrets/acme:/run/xrmd/secrets").And.Contain("- ./secrets/zenith:/run/xrmd/secrets");
        compose.Should().Contain("- ./secrets:/run/xrmd/secrets", "only the secrets-init service sees every organization's folder");
        Regex.Matches(compose, Regex.Escape("- ./secrets:/run/xrmd/secrets")).Should().HaveCount(1);
        compose.Should().Contain("secrets-init:");
        File.Exists(Path.Combine(_dir, "secrets", "zenith", "admin-password")).Should().BeTrue();
        PasswordLine().Matches(cli.Out.ToString()).Select(m => m.Groups[2].Value).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task Other_auth_modes_have_no_secrets_in_their_compose()
    {
        using var cli = new TestCli();

        (await cli.RunAsync(TestCli.Eula(["server", "init", "--dir", _dir]))).Should().Be(0, cli.Err.ToString());

        File.ReadAllText(Path.Combine(_dir, "docker-compose.yml")).Should().NotContain("secrets").And.NotContain("Idp__");
        Directory.Exists(Path.Combine(_dir, "secrets")).Should().BeFalse();
    }

    [Fact]
    public async Task Init_local_needs_an_https_url_and_writes_nothing_without_one()
    {
        using var cli = new TestCli();

        (await InitAsync(cli, "--org", "acme")).Should().Be(2);

        cli.Err.ToString().Should().Contain("https").And.Contain("--domain");
        File.Exists(Path.Combine(_dir, ".env")).Should().BeFalse();
        Directory.Exists(Path.Combine(_dir, "secrets")).Should().BeFalse();
    }

    [Fact]
    public async Task Init_local_refuses_a_tenant_id()
    {
        using var cli = new TestCli();

        (await InitAsync(cli, "--domain", "xrm.test", "--tls", "internal", "--tenant-id", Guid.NewGuid().ToString())).Should().Be(2);
        cli.Err.ToString().Should().Contain("--tenant-id");
    }

    [Fact]
    public async Task Org_add_in_local_mode_generates_the_admin_and_a_new_password_file()
    {
        using var cli = new TestCli();
        (await InitAsync(cli, "--org", "acme", "--domain", "xrm.test", "--tls", "internal")).Should().Be(0, cli.Err.ToString());
        FakeSdk.Install(_dir);

        await cli.RunAsync("server", "org", "add", "zenith", "--dir", _dir);

        // docker is not available to the test: the organization is saved before its service starts
        Installation.Load(_dir).Orgs.Should().Contain(o => o.Name == "zenith");
        File.Exists(Path.Combine(_dir, "secrets", "zenith", "admin-password")).Should().BeTrue();
        File.ReadAllText(Path.Combine(_dir, "docker-compose.yml")).Should().Contain("/run/xrmd/secrets/admin-password");
    }

    [Fact]
    public async Task Init_local_with_an_unwritable_secrets_folder_fails_and_changes_nothing()
    {
        using var cli = new TestCli();
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "secrets"), "in the way"); // a folder cannot be created (also works as root)

        var code = await InitAsync(cli, "--org", "acme", "--domain", "xrm.test", "--tls", "internal");

        code.Should().NotBe(0);
        File.Exists(Path.Combine(_dir, ".env")).Should().BeFalse();
        File.Exists(Path.Combine(_dir, "docker-compose.yml")).Should().BeFalse();
        cli.Out.ToString().Should().NotContain("Initial admin password");
    }

    [Fact]
    public async Task Org_add_with_an_unwritable_secrets_folder_fails_before_saving()
    {
        using var cli = new TestCli();
        (await InitAsync(cli, "--org", "acme", "--domain", "xrm.test", "--tls", "internal")).Should().Be(0, cli.Err.ToString());
        FakeSdk.Install(_dir);
        var envBefore = File.ReadAllText(Path.Combine(_dir, ".env"));
        var composeBefore = File.ReadAllText(Path.Combine(_dir, "docker-compose.yml"));
        Directory.Delete(Path.Combine(_dir, "secrets"), recursive: true);
        File.WriteAllText(Path.Combine(_dir, "secrets"), "in the way");

        (await cli.RunAsync("server", "org", "add", "zenith", "--dir", _dir)).Should().NotBe(0);

        File.ReadAllText(Path.Combine(_dir, ".env")).Should().Be(envBefore);
        File.ReadAllText(Path.Combine(_dir, "docker-compose.yml")).Should().Be(composeBefore);
        cli.Out.ToString().Should().NotContain("Initial admin password");
    }

    [Fact]
    public async Task The_secrets_folders_are_private_and_secrets_init_hands_each_org_folder_to_group_1654_only()
    {
        using var cli = new TestCli();

        (await InitAsync(cli, "--org", "acme", "--domain", "xrm.test", "--tls", "internal")).Should().Be(0, cli.Err.ToString());

        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(Path.Combine(_dir, "secrets")).Should()
                .Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, "no one else may plant a file");
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(Path.Combine(_dir, "secrets", "acme")).Should()
                .Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var compose = File.ReadAllText(Path.Combine(_dir, "docker-compose.yml"));
        compose.Should().Contain("find -P /run/xrmd/secrets -mindepth 1 -maxdepth 1 -type d -user")
            .And.Contain("chgrp 1654").And.Contain("chmod 2770")
            .And.Contain("find -P /run/xrmd/secrets -mindepth 2 -maxdepth 2 -type f -links 1 -user")
            .And.NotContain("1777");
    }

    [Fact]
    public async Task A_failed_init_removes_the_secrets_folder_it_created()
    {
        using var cli = new TestCli();
        Directory.CreateDirectory(_dir);
        // the compose file is foreign and --force is absent: the save fails after the password was written
        File.WriteAllText(Path.Combine(_dir, "docker-compose.yml"), "services: {}\n");

        (await InitAsync(cli, "--org", "acme", "--domain", "xrm.test", "--tls", "internal")).Should().NotBe(0);

        Directory.Exists(Path.Combine(_dir, "secrets")).Should().BeFalse();
    }

    [Fact]
    public async Task Init_local_over_a_development_env_gives_every_org_a_new_admin_and_password()
    {
        using var cli = new TestCli();
        (await cli.RunAsync(TestCli.Eula(["server", "init", "--dir", _dir, "--org", "acme", "--domain", "xrm.test", "--tls", "internal"])))
            .Should().Be(0, cli.Err.ToString());
        var oldOid = ReadEnv(_dir)["ORG_ACME_ADMIN_OBJECT_ID"];

        (await InitAsync(cli, "--org", "acme", "--domain", "xrm.test", "--tls", "internal", "--force")).Should().Be(0, cli.Err.ToString());

        ReadEnv(_dir)["AUTH_MODE"].Should().Be("Local");
        ReadEnv(_dir)["ORG_ACME_ADMIN_OBJECT_ID"].Should().NotBe(oldOid);
        PasswordLine().Matches(cli.Out.ToString()).Select(m => m.Groups[1].Value).Should().Equal("acme");
        File.Exists(Path.Combine(_dir, "secrets", "acme", "admin-password")).Should().BeTrue();
    }

    [Fact]
    public async Task Reinit_with_a_different_admin_object_id_is_a_new_admin_with_a_password()
    {
        using var cli = new TestCli();
        (await InitAsync(cli, "--org", "acme", "--domain", "xrm.test", "--tls", "internal")).Should().Be(0, cli.Err.ToString());
        File.Delete(Path.Combine(_dir, "secrets", "acme", "admin-password"));
        var oldOid = ReadEnv(_dir)["ORG_ACME_ADMIN_OBJECT_ID"];

        // the same object id: nothing new
        (await InitAsync(cli, "--org", "acme", "--domain", "xrm.test", "--tls", "internal", "--force", "--admin-object-id", oldOid)).Should().Be(0, cli.Err.ToString());
        PasswordLine().IsMatch(cli.Out.ToString()).Should().BeFalse();
        cli.Out.ToString().Should().Contain("acme keeps its administrator");

        var other = Guid.NewGuid().ToString();
        (await InitAsync(cli, "--org", "acme", "--domain", "xrm.test", "--tls", "internal", "--force", "--admin-object-id", other)).Should().Be(0, cli.Err.ToString());

        ReadEnv(_dir)["ORG_ACME_ADMIN_OBJECT_ID"].Should().Be(other);
        PasswordLine().Matches(cli.Out.ToString()).Select(m => m.Groups[1].Value).Should().Equal("acme");
        cli.Out.ToString().Should().NotContain("keeps its administrator");
        File.Exists(Path.Combine(_dir, "secrets", "acme", "admin-password")).Should().BeTrue();
    }

    [Fact]
    public async Task Reinit_keeps_the_administrator_and_prints_no_password_for_existing_orgs()
    {
        using var cli = new TestCli();
        (await InitAsync(cli, "--org", "acme", "--domain", "xrm.test", "--tls", "internal")).Should().Be(0, cli.Err.ToString());
        var oid = ReadEnv(_dir)["ORG_ACME_ADMIN_OBJECT_ID"];
        File.Delete(Path.Combine(_dir, "secrets", "acme", "admin-password")); // the server used and deleted it

        (await InitAsync(cli, "--org", "acme", "--org", "zenith", "--domain", "xrm.test", "--tls", "internal", "--force")).Should().Be(0, cli.Err.ToString());

        ReadEnv(_dir)["ORG_ACME_ADMIN_OBJECT_ID"].Should().Be(oid, "a new object id would seed a second administrator");
        var shown = PasswordLine().Matches(cli.Out.ToString()).Select(m => m.Groups[1].Value).ToList();
        shown.Should().Equal("zenith");
        File.Exists(Path.Combine(_dir, "secrets", "acme", "admin-password")).Should().BeFalse();
        File.Exists(Path.Combine(_dir, "secrets", "zenith", "admin-password")).Should().BeTrue();
        cli.Out.ToString().Should().Contain("acme keeps its administrator").And.Contain("xrmd idp user set-password");
    }

    [Fact]
    public async Task Org_remove_deletes_that_orgs_secrets_folder_only()
    {
        using var cli = new TestCli();
        (await InitAsync(cli, "--org", "acme", "--org", "zenith", "--domain", "xrm.test", "--tls", "internal")).Should().Be(0, cli.Err.ToString());
        FakeSdk.Install(_dir);
        cli.Process = new FakeProcessRunner();

        (await cli.RunAsync("server", "org", "remove", "zenith", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

        Installation.Load(_dir).Orgs.Should().NotContain(o => o.Name == "zenith");
        Directory.Exists(Path.Combine(_dir, "secrets", "zenith")).Should().BeFalse();
        File.Exists(Path.Combine(_dir, "secrets", "acme", "admin-password")).Should().BeTrue();
    }

    /// <summary>A certificate for <paramref name="hosts"/> valid until <paramref name="notAfter"/>, and its private key, as PEM files in <paramref name="dir"/>.</summary>
    internal static (string Cert, string Key) WriteCertificatePair(string dir, DateTimeOffset notAfter, params string[] hosts)
    {
        Directory.CreateDirectory(dir);
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest($"CN={hosts[0]}", key, System.Security.Cryptography.HashAlgorithmName.SHA256);
        var san = new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder();
        foreach (var host in hosts) san.AddDnsName(host);
        request.CertificateExtensions.Add(san.Build());
        using var certificate = request.CreateSelfSigned(notAfter.AddDays(-90), notAfter);
        var cert = Path.Combine(dir, hosts[0] + ".crt");
        var keyPath = Path.Combine(dir, hosts[0] + ".key");
        File.WriteAllText(cert, certificate.ExportCertificatePem());
        File.WriteAllText(keyPath, key.ExportPkcs8PrivateKeyPem());
        return (cert, keyPath);
    }

    [Fact]
    public async Task Tls_files_mode_uses_given_files()
    {
        var (cert, key) = WriteCertificatePair(Path.Combine(_dir + "-pair"), DateTimeOffset.UtcNow.AddDays(90), "*.xrm.test");
        try
        {
            using var cli = new TestCli();
            (await InitAsync(cli, "--org", "acme", "--domain", "xrm.test", "--tls", "files", "--tls-cert", cert, "--tls-key", key))
                .Should().Be(0, cli.Err.ToString());

            // The given pair, copied to certs/server.crt and server.key (0600 for the host user), is what the proxy serves.
            File.ReadAllText(Path.Combine(_dir, "certs", "server.crt")).Should().Be(File.ReadAllText(cert));
            File.ReadAllText(Path.Combine(_dir, "certs", "server.key")).Should().Be(File.ReadAllText(key));
            if (!OperatingSystem.IsWindows())
                File.GetUnixFileMode(Path.Combine(_dir, "certs", "server.key")).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var services = ComposeYaml.Resolve(_dir);
            services["proxy"].Volumes.Should().Equal("./Caddyfile:/etc/caddy/Caddyfile:ro", "caddy-data:/data", "./certs:/certs:ro");
            services["xrmd-acme"].Volumes.Should().NotContain(v => v.StartsWith("./certs", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(_dir + "-pair", recursive: true);
        }
    }
}
