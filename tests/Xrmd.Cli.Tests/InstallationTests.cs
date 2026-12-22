using System.Text.RegularExpressions;
using FluentAssertions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Cli.Server;

namespace Xrmd.Cli.Tests;

/// <summary>Public hosts in the installation model (rulings H1, H2, H6, I8); the SDK of each organization (S.2m1).</summary>
public class InstallationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "xrmd-installation-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private string EnvPath => Path.Combine(_dir, ".env");

    private async Task InitAsync(params string[] extra)
    {
        using var cli = new TestCli();
        (await cli.RunAsync(["server", "init", "--dir", _dir, .. TestCli.Eula(extra)])).Should().Be(0, cli.Err.ToString());
    }

    private void EditEnv(Func<string, string> edit) => File.WriteAllText(EnvPath, edit(File.ReadAllText(EnvPath)));

    [Fact]
    public async Task Domain_gives_each_org_its_host()
    {
        await InitAsync("--org", "acme", "--org", "zenith", "--domain", "xrm.test", "--tls", "internal");

        var installation = Installation.Load(_dir);
        installation.Domain.Should().Be("xrm.test");
        installation.Orgs.Select(o => o.Host).Should().Equal("acme.xrm.test", "zenith.xrm.test");
        installation.Orgs.Select(o => o.PublicUrl).Should().Equal("https://acme.xrm.test/", "https://zenith.xrm.test/");
        installation.Orgs.Select(o => o.ClientUrl).Should().Equal("https://acme.xrm.test/", "https://zenith.xrm.test/");
        installation.Orgs.Select(o => o.Url).Should().Equal("http://localhost:5001/", "http://localhost:5002/");
        installation.Proxy.Should().Be(ProxyMode.Caddy, "caddy is the default proxy mode when an organization has a host (H2)");
        installation.ProxyAddress.Should().Be("172.31.250.10");

        var env = ComposeYaml.ReadEnv(_dir);
        env["XRMD_DOMAIN"].Should().Be("xrm.test");
        env["PROXY_MODE"].Should().Be("caddy");
        env["TLS_MODE"].Should().Be("internal");
        env.Keys.Should().NotContain(["ORG_ACME_HOST", "ORG_ZENITH_HOST"], "a host derived from XRMD_DOMAIN is not repeated per organization");
    }

    [Fact]
    public async Task Public_host_overrides_the_domain()
    {
        await InitAsync("--org", "acme", "--org", "zenith", "--domain", "xrm.test", "--public-host", "zenith=crm.example.com", "--tls", "internal");

        var installation = Installation.Load(_dir);
        installation.Orgs.Select(o => o.Host).Should().Equal("acme.xrm.test", "crm.example.com");
        var env = ComposeYaml.ReadEnv(_dir);
        env["ORG_ZENITH_HOST"].Should().Be("crm.example.com");

        // By hand, too: ORG_<ORG>_HOST wins over XRMD_DOMAIN (H1), and survives a save.
        EditEnv(text => text.Replace("ORG_ACME_AUDIENCE=\n", "ORG_ACME_AUDIENCE=\nORG_ACME_HOST=sales.example.com\n"));
        installation = Installation.Load(_dir);
        installation.Orgs.Select(o => o.Host).Should().Equal("sales.example.com", "crm.example.com");
        installation.Save();
        ComposeYaml.ReadEnv(_dir)["ORG_ACME_HOST"].Should().Be("sales.example.com");
    }

    [Fact]
    public async Task Public_host_without_a_domain_applies_to_that_organization_only()
    {
        await InitAsync("--org", "acme", "--org", "zenith", "--public-host", "acme=acme.example.com", "--tls", "internal");

        var installation = Installation.Load(_dir);
        installation.Domain.Should().BeNull();
        installation.Orgs.Select(o => o.Host).Should().Equal("acme.example.com", null);
        installation.Orgs[1].ClientUrl.Should().Be("http://localhost:5002/");
    }

    [Fact]
    public async Task Org_audience_defaults_to_the_https_host()
    {
        await InitAsync("--org", "acme", "--org", "zenith", "--domain", "xrm.test", "--tls", "internal");

        Installation.Load(_dir).Orgs.Select(o => o.EffectiveAudience).Should().Equal("https://acme.xrm.test/", "https://zenith.xrm.test/");
        var services = ComposeYaml.Resolve(_dir);
        services["xrmd-acme"].Environment["Auth__Audience"].Should().Be("https://acme.xrm.test/");
        services["xrmd-zenith"].Environment["Auth__Audience"].Should().Be("https://zenith.xrm.test/");
    }

    [Fact]
    public async Task Explicit_audience_wins()
    {
        await InitAsync("--org", "acme", "--org", "zenith", "--domain", "xrm.test", "--tls", "internal",
            "--auth", "entra", "--tenant-id", Guid.NewGuid().ToString(),
            "--admin-object-id", Guid.NewGuid().ToString(), "--admin-object-id", Guid.NewGuid().ToString());
        EditEnv(text => text.Replace("ORG_ZENITH_AUDIENCE=", "ORG_ZENITH_AUDIENCE=api://zenith-api"));

        Installation.Load(_dir).Orgs.Select(o => o.EffectiveAudience).Should().Equal("https://acme.xrm.test/", "api://zenith-api");
        Installation.Load(_dir).Save();
        var services = ComposeYaml.Resolve(_dir);
        services["xrmd-acme"].Environment["Auth__Audience"].Should().Be("https://acme.xrm.test/");
        services["xrmd-zenith"].Environment["Auth__Audience"].Should().Be("api://zenith-api");
    }

    [Theory]
    [InlineData("http://localhost:5001/;http://xrmd-acme:5000/")]
    [InlineData("http://xrmd-acme:5000, http://localhost:5001")]
    public async Task Development_audience_list_with_the_profile_url_is_accepted_and_passed_through(string list)
    {
        await InitAsync("--org", "acme");
        EditEnv(text => text.Replace("ORG_ACME_AUDIENCE=\n", $"ORG_ACME_AUDIENCE={list}\n"));

        Installation.Load(_dir).Orgs.Single().Audience.Should().Be(list);
        Installation.Load(_dir).Save();
        ComposeYaml.ReadEnv(_dir)["ORG_ACME_AUDIENCE"].Should().Be(list);
        ComposeYaml.Resolve(_dir)["xrmd-acme"].Environment["Auth__Audience"].Should().Be(list, "compose passes the value through unchanged");
    }

    [Theory]
    [InlineData("http://xrmd-acme:5000/", "http://localhost:5001/")]
    [InlineData("http://xrmd-acme:5000/;http://other:5000/", "http://localhost:5001/")]
    [InlineData("http://localhost:5001/;not a uri", "not a uri")]
    [InlineData("http://localhost:5001/;relative/path", "relative/path")]
    public async Task Audience_list_without_the_profile_url_or_with_a_bad_value_is_rejected(string list, string expected)
    {
        await InitAsync("--org", "acme");
        EditEnv(text => text.Replace("ORG_ACME_AUDIENCE=\n", $"ORG_ACME_AUDIENCE={list}\n"));

        var error = FluentActions.Invoking(() => Installation.Load(_dir)).Should().Throw<CliException>().Which;
        error.ExitCode.Should().Be(ExitCodes.Rejected);
        error.Message.Should().Contain("ORG_ACME_AUDIENCE").And.Contain(expected);
    }

    [Fact]
    public async Task Entra_audience_list_is_accepted()
    {
        await InitAsync("--org", "acme", "--auth", "entra", "--tenant-id", Guid.NewGuid().ToString(), "--admin-object-id", Guid.NewGuid().ToString());
        EditEnv(text => text.Replace("ORG_ACME_AUDIENCE=\n", "ORG_ACME_AUDIENCE=api://acme-api;http://xrmd-acme:5000/\n"));

        Installation.Load(_dir).Orgs.Single().Audience.Should().Be("api://acme-api;http://xrmd-acme:5000/");
    }

    [Fact]
    public async Task Entra_audience_list_accepts_the_application_client_id()
    {
        // #356: Entra v2.0 access tokens carry the API's application (client) id, a GUID, as their aud.
        var clientId = Guid.NewGuid().ToString("D");
        await InitAsync("--org", "acme", "--auth", "entra", "--tenant-id", Guid.NewGuid().ToString(), "--admin-object-id", Guid.NewGuid().ToString());
        EditEnv(text => text.Replace("ORG_ACME_AUDIENCE=\n", $"ORG_ACME_AUDIENCE=api://{clientId};{clientId}\n"));

        Installation.Load(_dir).Orgs.Single().Audience.Should().Be($"api://{clientId};{clientId}");
        Installation.Load(_dir).Save();
        ComposeYaml.Resolve(_dir)["xrmd-acme"].Environment["Auth__Audience"].Should().Be($"api://{clientId};{clientId}");
    }

    [Theory]
    [InlineData("{6f1b2c3d-1111-2222-3333-444455556666}")]
    [InlineData("6f1b2c3d111122223333444455556666")]
    [InlineData("not-a-guid")]
    public async Task Entra_audience_that_is_neither_a_uri_nor_a_client_id_is_rejected(string value)
    {
        await InitAsync("--org", "acme", "--auth", "entra", "--tenant-id", Guid.NewGuid().ToString(), "--admin-object-id", Guid.NewGuid().ToString());
        EditEnv(text => text.Replace("ORG_ACME_AUDIENCE=\n", $"ORG_ACME_AUDIENCE={value}\n"));

        var error = FluentActions.Invoking(() => Installation.Load(_dir)).Should().Throw<CliException>().Which;
        error.ExitCode.Should().Be(ExitCodes.Rejected);
        error.Message.Should().Contain("ORG_ACME_AUDIENCE").And.Contain("application (client) ids").And.Contain(value);
    }

    [Fact]
    public async Task Client_id_audience_is_rejected_outside_Entra()
    {
        var clientId = Guid.NewGuid().ToString("D");
        await InitAsync("--org", "acme");
        EditEnv(text => text.Replace("ORG_ACME_AUDIENCE=\n", $"ORG_ACME_AUDIENCE=http://localhost:5001/;{clientId}\n"));

        var error = FluentActions.Invoking(() => Installation.Load(_dir)).Should().Throw<CliException>().Which;
        error.ExitCode.Should().Be(ExitCodes.Rejected);
        error.Message.Should().Contain("ORG_ACME_AUDIENCE").And.Contain(clientId).And.NotContain("client) ids");
    }

    public static IEnumerable<object[]> InconsistentHostEdits() =>
    [
        ["XRMD_DOMAIN=xrm.test", "XRMD_DOMAIN=XRM_test", "XRMD_DOMAIN"],
        ["ORG_ZENITH_AUDIENCE=\n", "ORG_ZENITH_AUDIENCE=\nORG_ZENITH_HOST=Not A Host\n", "ORG_ZENITH_HOST"],
        ["ORG_ZENITH_AUDIENCE=\n", "ORG_ZENITH_AUDIENCE=\nORG_ZENITH_HOST=acme.xrm.test\n", "ORG_ZENITH_HOST"],
        ["XRMD_ORGS=acme,zenith", "XRMD_ORGS=acme,zenith\nORG_ORBIT_HOST=orbit.example.com", "ORG_ORBIT_HOST"],
        ["PROXY_MODE=caddy", "PROXY_MODE=nginx", "PROXY_MODE"],
        ["TLS_MODE=internal", "TLS_MODE=", "TLS_MODE"],
        ["TLS_MODE=internal", "TLS_MODE=acme", "TLS_ACME_EMAIL"],
        ["EDGE_SUBNET=", "EDGE_SUBNET=172.31.250.5/24", "EDGE_SUBNET"],
        ["EDGE_SUBNET=", "EDGE_SUBNET=172.31.250.0/30", "EDGE_SUBNET"],
        ["EDGE_SUBNET=", "EDGE_SUBNET=172.31.250.0/28", "EDGE_SUBNET"], // too small to keep .10 out of the dynamic range
        ["EXPOSE_PORTS=", "EXPOSE_PORTS=yes", "EXPOSE_PORTS"],
        ["TRUSTED_PROXIES=", "TRUSTED_PROXIES=10.0.0.1", "TRUSTED_PROXIES"],
        ["PROXY_MODE=caddy", "PROXY_MODE=external", "TRUSTED_PROXIES"],
    ];

    [Theory]
    [MemberData(nameof(InconsistentHostEdits))]
    public async Task Inconsistent_host_settings_are_rejected_naming_the_key(string find, string replace, string key)
    {
        await InitAsync("--org", "acme", "--org", "zenith", "--domain", "xrm.test", "--tls", "internal");
        File.ReadAllText(EnvPath).Should().Contain(find);
        EditEnv(text => text.Replace(find, replace));

        var error = FluentActions.Invoking(() => Installation.Load(_dir)).Should().Throw<CliException>().Which;
        error.ExitCode.Should().Be(ExitCodes.Rejected);
        error.Message.Should().Contain(key);
    }

    /// <summary>The comment that S.2a to S.2r2 wrote right above <c>XRMD_SDK_MODE</c>.</summary>
    private const string LegacySdkModeComment =
        "# standard: the server loads the Microsoft SDK (xrmd sdk install). none: an SDK-free server (`xrmd server init --sdk-free`, experimental), which never loads it.";

    /// <summary>Adds the server-wide key of S.2a to S.2r2, with its comment, after <c>XRMD_IMAGE</c>, where those releases wrote it.</summary>
    private void AddServerWideSdkMode(string value) =>
        EditEnv(text => Regex.Replace(text, "^(XRMD_IMAGE=.*)$", m => m.Value + "\n" + LegacySdkModeComment + "\nXRMD_SDK_MODE=" + value, RegexOptions.Multiline));

    [Fact]
    public async Task Sdk_mode_is_read_per_organization()
    {
        await InitAsync("--org", "acme", "--org", "zenith");
        EditEnv(text => text.Replace("ORG_ZENITH_AUDIENCE=\n", "ORG_ZENITH_AUDIENCE=\nORG_ZENITH_SDK_MODE=none\n"));

        var installation = Installation.Load(_dir);
        installation.Orgs.Select(o => o.SdkMode).Should().Equal(SdkMode.Standard, SdkMode.None);
        installation.LegacySdkMode.Should().BeNull();
        installation.UsesMicrosoftSdk.Should().BeTrue();
    }

    [Theory]
    [InlineData("none")]
    [InlineData("standard")]
    [InlineData("")]
    public async Task Server_wide_key_applies_to_every_organization(string value)
    {
        await InitAsync("--org", "acme", "--org", "zenith");
        AddServerWideSdkMode(value);

        var installation = Installation.Load(_dir);
        var expected = value == "none" ? SdkMode.None : SdkMode.Standard;
        installation.Orgs.Select(o => o.SdkMode).Should().Equal(expected, expected);
        installation.LegacySdkMode.Should().Be(value);
        installation.UsesMicrosoftSdk.Should().Be(value != "none");
    }

    [Theory]
    [InlineData("none")]
    [InlineData("standard")]
    public async Task Save_writes_the_mode_per_organization_and_drops_the_server_wide_key(string value)
    {
        await InitAsync("--org", "acme", "--org", "zenith");
        AddServerWideSdkMode(value);
        var before = File.ReadAllLines(EnvPath);

        var installation = Installation.Load(_dir);
        installation.Save();

        installation.LegacySdkMode.Should().BeNull();
        var after = File.ReadAllLines(EnvPath);
        after.Should().NotContain(l => l.StartsWith("XRMD_SDK_MODE=")).And.NotContain(LegacySdkModeComment);
        if (value == "none")
        {
            foreach (var org in new[] { "ACME", "ZENITH" })
                Array.IndexOf(after, $"ORG_{org}_SDK_MODE=none").Should().Be(Array.IndexOf(after, $"ORG_{org}_AUDIENCE=") + 1, org);
        }
        else
        {
            after.Should().NotContain(l => !l.StartsWith('#') && l.Contains("_SDK_MODE="));
        }
        after.Where(l => !Regex.IsMatch(l, "^ORG_[A-Z0-9]+_SDK_MODE="))
            .Should().Equal(before.Where(l => !l.StartsWith("XRMD_SDK_MODE=") && l != LegacySdkModeComment), "every other line is kept, in order");
        Installation.Load(_dir).LegacySdkMode.Should().BeNull();
    }

    [Fact]
    public async Task Organization_key_wins_over_the_server_wide_key()
    {
        await InitAsync("--org", "acme", "--org", "zenith");
        AddServerWideSdkMode("none");
        EditEnv(text => text.Replace("ORG_ACME_AUDIENCE=\n", "ORG_ACME_AUDIENCE=\nORG_ACME_SDK_MODE=standard\n"));

        Installation.Load(_dir).Orgs.Select(o => o.SdkMode).Should().Equal(SdkMode.Standard, SdkMode.None);
    }

    [Theory]
    [InlineData("ORG_ACME_SDK_MODE=None", SdkMode.None, "ORG_ACME_SDK_MODE=none", null)]
    [InlineData("ORG_ACME_SDK_MODE=standard", SdkMode.Standard, null, null)]
    [InlineData("ORG_ACME_SDK_MODE=", SdkMode.Standard, null, null)]
    [InlineData("ORG_ACME_SDK_MODE=off", null, null, "ORG_ACME_SDK_MODE must be standard or none: 'off'")]
    [InlineData("XRMD_SDK_MODE=off", null, null, "XRMD_SDK_MODE must be standard or none: 'off'")]
    [InlineData("ORG_GHOST_SDK_MODE=none", null, null, "ORG_GHOST_SDK_MODE")]
    public async Task Hand_written_sdk_modes(string line, SdkMode? mode, string? saved, string? error)
    {
        await InitAsync("--org", "acme", "--org", "zenith");
        EditEnv(text => text.Replace("ORG_ACME_AUDIENCE=\n", "ORG_ACME_AUDIENCE=\n" + line + "\n"));

        if (error is not null)
        {
            var exception = FluentActions.Invoking(() => Installation.Load(_dir)).Should().Throw<CliException>().Which;
            exception.ExitCode.Should().Be(ExitCodes.Rejected);
            exception.Message.Should().Contain(error);
            return;
        }
        var installation = Installation.Load(_dir);
        installation.Orgs[0].SdkMode.Should().Be(mode);
        installation.Orgs[1].SdkMode.Should().Be(SdkMode.Standard);
        installation.Save();
        var lines = File.ReadAllLines(EnvPath).Where(l => !l.StartsWith('#') && l.Contains("_SDK_MODE=")).ToList();
        if (saved is null) lines.Should().BeEmpty();
        else lines.Should().Equal(saved);
    }

    [Theory]
    [InlineData("acme.example.com", true)]
    [InlineData("a.b.example.com", true)]
    [InlineData("xrm.test", true)]
    [InlineData("localhost", false)]
    [InlineData("Acme.example.com", false)]
    [InlineData("acme_1.example.com", false)]
    [InlineData("-acme.example.com", false)]
    [InlineData("acme.example.com.", false)]
    [InlineData("acme.example.c0m", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("acme.example.com\n", false)]
    public void ValidateHost_applies_the_host_rule(string host, bool valid)
    {
        var problem = Installation.ValidateHost(host);
        if (valid) problem.Should().BeNull();
        else problem.Should().Contain(Installation.HostRule);
    }
}
