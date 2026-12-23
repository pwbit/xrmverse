using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Xrmd.Host;
using Xrmd.TestSupport;
using Xunit.Abstractions;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The Microsoft SDK adapters (S.2i3c1, Decisions 4 and 5): a host of an organization on the Microsoft SDK whose adapters are missing
/// or unreadable refuses to start with exit code 3 and a text naming them (an organization on the xrmverse SDK never loads them,
/// S.2i3c2, Decision 2). The loader's own facts are in <see cref="SdkAdaptersLoaderTests"/>.
/// </summary>
[Collection("xrmd")]
public sealed class SdkAdaptersTests(XrmdFixture fx, ITestOutputHelper output) : IAsyncLifetime
{
    private readonly List<RunningProcess> _hosts = [];
    private readonly List<string> _databases = [];
    private readonly List<string> _folders = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts) host.Dispose();
        foreach (var database in _databases) await fx.DropDatabaseAsync(database);
        foreach (var folder in _folders) PublishedApps.DeleteFolder(folder);
    }

    [Fact]
    public async Task A_host_without_the_adapters_refuses_to_start()
    {
        var published = await PublishedApps.HostAsync();
        var copy = NewFolder("host-no-adapters");
        PublishedApps.CopyFolder(published, copy);
        File.Delete(Path.Combine(copy, "Xrmd.Sdk.Adapters.dll"));
        var sdk = await PublishedApps.InstalledSdkAsync(withWorkflow: false);
        var database = "adapters_" + Guid.NewGuid().ToString("N")[..10];
        _databases.Add(database);

        var host = await StartAsync(copy, sdk, "standard", database);

        (await host.WaitForExitAsync(TimeSpan.FromMinutes(4))).Should().BeTrue("the host refuses to start\n" + host.Output);
        host.Process.ExitCode.Should().Be(3, host.Output);
        host.Output.Should().Contain(SdkAdaptersLoader.MissingMessage(Path.Combine(copy, "Xrmd.Sdk.Adapters.dll")))
            .And.NotContain("   at ", "no stack trace is printed");
        (await TestProvider.DatabaseExistsAsync(fx.ConnectionString, database)).Should()
            .BeFalse("the host refuses before any database work");
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    private string NewFolder(string name)
    {
        var folder = PublishedApps.NewFolder(name);
        _folders.Add(folder);
        return folder;
    }

    /// <summary>
    /// Starts the host of <paramref name="folder"/> (a copy of the published host) with the set-up of
    /// <see cref="PublishedApps.HostStartInfoAsync"/>, as <c>SdkFreeHostTests</c> starts the published one, with the SDK folder
    /// <paramref name="sdk"/> and <c>Sdk:Mode</c> <paramref name="mode"/>, on <paramref name="database"/>.
    /// </summary>
    private async Task<RunningProcess> StartAsync(string folder, string sdk, string mode, string database)
    {
        var psi = await PublishedApps.HostStartInfoAsync(sdk);
        var published = Path.Combine(await PublishedApps.HostAsync(), "Xrmd.Host.dll");
        var index = psi.ArgumentList.IndexOf(published);
        index.Should().BeGreaterThanOrEqualTo(0, "the start of the published host names its Xrmd.Host.dll");
        psi.WorkingDirectory = folder;
        psi.ArgumentList[index] = Path.Combine(folder, "Xrmd.Host.dll");
        psi.Environment.Remove("XRMD_SDK_MODE");
        psi.Environment["Sdk__Mode"] = mode;
        psi.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{FreePort()}/";
        psi.Environment["ConnectionStrings__Org"] = TestProvider.WithDatabase(fx.ConnectionString, database);
        psi.Environment["Storage__Provider"] = TestProvider.Setting(fx.Provider);
        psi.Environment["Auth__Mode"] = "Development";
        psi.Environment["Auth__Audience"] = fx.BaseUrl;
        psi.Environment["Auth__DevSigningKey"] = DevTokenFactory.SigningKey;
        psi.Environment["Seed__OrgName"] = XrmdFixture.OrgName;
        psi.Environment["Seed__AdminObjectId"] = fx.AdminObjectId.ToString();
        psi.Environment["Seed__AdminName"] = XrmdFixture.AdminName;
        psi.Environment["Pipeline__AsyncWorkerEnabled"] = "false";
        psi.Environment["Files__FileSystem__Root"] = NewFolder("files");

        var host = new RunningProcess(psi, line =>
        {
            try { output.WriteLine(line); } catch (InvalidOperationException) { }
        });
        _hosts.Add(host);
        return host;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
