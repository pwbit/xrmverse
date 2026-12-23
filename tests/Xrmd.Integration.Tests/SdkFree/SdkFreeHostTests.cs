using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xrmd.Abstractions.Sdk;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin;
using Xrmd.Host;
using Xrmd.TestSupport;
using Xunit.Abstractions;

namespace Xrmd.Integration.Tests.SdkFree;

/// <summary>
/// Plan S.2a, Task 2: the published host with <c>Sdk:Mode</c> <c>none</c> loads no SDK assembly; it starts without the SDK adapters,
/// which it never loads (S.2i3c2, Decision 2). Mode <c>standard</c> is unchanged. A process whose
/// organization records the other SDK is refused before the SDK is loaded (S.2m2, Decision 5).
/// </summary>
[Collection("xrmd")]
public sealed class SdkFreeHostTests(XrmdFixture fx, ITestOutputHelper output) : IAsyncLifetime
{
    private readonly List<RunningProcess> _hosts = [];
    private readonly List<string> _databases = [];
    private readonly List<string> _folders = [];
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts) host.Dispose();
        _http.Dispose();
        foreach (var database in _databases) await fx.DropDatabaseAsync(database);
        foreach (var folder in _folders) PublishedApps.DeleteFolder(folder);
    }

    [Fact]
    public async Task Host_in_sdk_free_mode_starts_without_the_adapters()
    {
        var published = await PublishedApps.HostAsync();
        var copy = PublishedApps.NewFolder("host-no-adapters");
        _folders.Add(copy);
        PublishedApps.CopyFolder(published, copy);
        var adapters = Path.Combine(copy, "Xrmd.Sdk.Adapters.dll");
        File.Delete(adapters);
        var database = "sdkfree_" + Guid.NewGuid().ToString("N")[..10];
        _databases.Add(database);

        var (host, url) = await StartHostAsync(PublishedApps.NewFolder("sdk-free"), "none", database, copy);

        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(4);
        while (true)
        {
            if (host.Process.HasExited) throw new Xunit.Sdk.XunitException($"The host exited with {host.Process.ExitCode}:\n{host.Output}");
            try
            {
                if ((await _http.GetAsync(url + "healthz")).StatusCode == HttpStatusCode.OK) break;
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException("The host did not answer /healthz:\n" + host.Output);
            await Task.Delay(500);
        }

        host.Output.Should().NotContain("sdk-free:")
            .And.NotContain("This build cannot run")
            .And.NotContain("Unable to resolve service")
            .And.NotContain(SdkAdaptersLoader.MissingMessage(adapters))
            .And.NotContain("   at ", "no stack trace is printed");
        var record = await TestSql.RowsAsync(fx.ConnectionStringOf(database),
            "SELECT value FROM meta.organization_setting WHERE name = @name", ("@name", OrganizationSdkRecord.SettingName));
        record.Select(r => r[0]).Should().Equal(["none"], "the organization records the xrmverse SDK");
    }

    [Fact]
    public async Task Host_refuses_an_invalid_sdk_mode()
    {
        var (host, _) = await StartHostAsync(PublishedApps.NewFolder("sdk-mode-off"), "off");

        (await host.WaitForExitAsync(TimeSpan.FromMinutes(4))).Should().BeTrue("the host refuses to start\n" + host.Output);

        host.Process.ExitCode.Should().Be(3, host.Output);
        host.Output.Should().Contain("Sdk:Mode 'off' is not valid: use 'standard' or 'none'.");
        host.Output.Should().NotContain("   at ", "no stack trace is printed");
    }

    [Fact]
    public async Task Standard_mode_is_unchanged()
    {
        var sdk = await PublishedApps.InstalledSdkAsync();
        var (host, url) = await StartHostAsync(sdk, "standard");

        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(4);
        while (true)
        {
            if (host.Process.HasExited) throw new Xunit.Sdk.XunitException($"The host exited with {host.Process.ExitCode}:\n{host.Output}");
            try
            {
                if ((await _http.GetAsync(url + "healthz")).StatusCode == HttpStatusCode.OK) break;
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException("The host did not answer /healthz:\n" + host.Output);
            await Task.Delay(500);
        }

        host.Output.Should().NotContain("sdk-free:").And.NotContain("   at ");
    }

    [Fact]
    public async Task A_process_on_the_xrmverse_sdk_is_refused_for_an_organization_on_the_microsoft_sdk()
    {
        var database = await RecordedDatabaseAsync("standard");
        var (host, _) = await StartHostAsync(PublishedApps.NewFolder("sdk-free"), "none", database);

        (await host.WaitForExitAsync(TimeSpan.FromMinutes(4))).Should().BeTrue("the host refuses to start\n" + host.Output);

        host.Process.ExitCode.Should().Be(3, host.Output);
        host.Output.Should().Contain(OrganizationSdkRecord.MismatchMessage(database, SdkMode.Standard, SdkMode.None));
        host.Output.Should().NotContain("sdk-free: refused", "the guard runs before the resolver is installed")
            .And.NotContain("This build cannot run", "the guard runs before the host is built")
            .And.NotContain("   at ", "no stack trace is printed");
    }

    [Fact]
    public async Task A_process_on_the_microsoft_sdk_is_refused_for_an_organization_on_the_xrmverse_sdk()
    {
        var database = await RecordedDatabaseAsync("none");
        var empty = PublishedApps.NewFolder("no-sdk");
        var (host, _) = await StartHostAsync(empty, "standard", database);

        (await host.WaitForExitAsync(TimeSpan.FromMinutes(4))).Should().BeTrue("the host refuses to start\n" + host.Output);

        host.Process.ExitCode.Should().Be(3, host.Output);
        host.Output.Should().Contain(OrganizationSdkRecord.MismatchMessage(database, SdkMode.None, SdkMode.Standard));
        host.Output.Should().NotContain(SdkPackage.MissingMessage(empty), "the guard runs before the SDK is loaded")
            .And.NotContain("   at ", "no SDK type is loaded and no stack trace is printed");
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// A database of its own, served once by an in-process host with <c>Sdk:Mode</c> <paramref name="mode"/>, so that it records that
    /// SDK (S.2m2, Decision 3), and kept: dropped when the test is done.
    /// </summary>
    private async Task<string> RecordedDatabaseAsync(string mode)
    {
        string database;
        await using (var host = fx.WithOwnDatabase(b => b.UseSetting("Sdk:Mode", mode), keepDatabase: true))
        {
            database = TestProvider.DatabaseOf(host.Services.GetRequiredService<IConfiguration>().GetConnectionString("Org")!);
            _databases.Add(database);
            using var client = host.CreateClient();
            (await client.GetAsync("/healthz")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        return database;
    }

    /// <summary>
    /// Starts the published host, or the copy of it in <paramref name="folder"/> when given, with the SDK folder <paramref name="sdk"/>
    /// and <c>Sdk:Mode</c> <paramref name="mode"/>, on <paramref name="database"/> when given (the caller drops it), else on a new
    /// database.
    /// </summary>
    private async Task<(RunningProcess Host, string Url)> StartHostAsync(string sdk, string mode, string? database = null,
        string? folder = null)
    {
        if (database is null)
        {
            database = "sdkfree_" + Guid.NewGuid().ToString("N")[..10];
            _databases.Add(database);
        }
        var url = $"http://127.0.0.1:{FreePort()}/";
        var psi = await PublishedApps.HostStartInfoAsync(sdk);
        if (folder is not null)
        {
            var published = Path.Combine(await PublishedApps.HostAsync(), "Xrmd.Host.dll");
            var index = psi.ArgumentList.IndexOf(published);
            index.Should().BeGreaterThanOrEqualTo(0, "the start of the published host names its Xrmd.Host.dll");
            psi.WorkingDirectory = folder;
            psi.ArgumentList[index] = Path.Combine(folder, "Xrmd.Host.dll");
        }
        psi.Environment.Remove("XRMD_SDK_MODE");
        psi.Environment["Sdk__Mode"] = mode;
        psi.Environment["ASPNETCORE_URLS"] = url;
        psi.Environment["ConnectionStrings__Org"] = TestProvider.WithDatabase(fx.ConnectionString, database);
        psi.Environment["Storage__Provider"] = TestProvider.Setting(fx.Provider);
        psi.Environment["Auth__Mode"] = "Development";
        psi.Environment["Auth__Audience"] = fx.BaseUrl;
        psi.Environment["Auth__DevSigningKey"] = DevTokenFactory.SigningKey;
        psi.Environment["Seed__OrgName"] = XrmdFixture.OrgName;
        psi.Environment["Seed__AdminObjectId"] = fx.AdminObjectId.ToString();
        psi.Environment["Seed__AdminName"] = XrmdFixture.AdminName;
        psi.Environment["Pipeline__AsyncWorkerEnabled"] = "false";
        psi.Environment["Files__FileSystem__Root"] = PublishedApps.NewFolder("files");

        var host = new RunningProcess(psi, line =>
        {
            try { output.WriteLine(line); } catch (InvalidOperationException) { }
        });
        _hosts.Add(host);
        return (host, url);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
