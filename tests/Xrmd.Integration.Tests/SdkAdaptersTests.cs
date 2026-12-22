using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xrmd.Host;
using Xrmd.TestSupport;
using Xunit.Abstractions;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The Microsoft SDK adapters (S.2i3c1, Decisions 4 and 5): shipped beside the host, never referenced by it, loaded by path once per
/// folder; a host whose adapters are missing or unreadable refuses to start with exit code 3 and a text naming them.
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
    public void Load_refuses_a_folder_without_the_adapters()
    {
        var folder = NewFolder("adapters-none");
        var path = Path.Combine(folder, "Xrmd.Sdk.Adapters.dll");

        var act = () => SdkAdaptersLoader.Load(folder);

        act.Should().Throw<SdkAdaptersMissingException>().Which.Message.Should().Be(SdkAdaptersLoader.MissingMessage(path))
            .And.Be($"This host cannot start: its SDK adapters ({path}) are missing or cannot be loaded. Reinstall xrmverse: the server image ships them next to Xrmd.Host.dll.");
    }

    [Fact]
    public void Load_refuses_a_file_that_is_not_an_assembly()
    {
        var folder = NewFolder("adapters-bad");
        var path = Path.Combine(folder, "Xrmd.Sdk.Adapters.dll");
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes("not an assembly"));

        var act = () => SdkAdaptersLoader.Load(folder);

        act.Should().Throw<SdkAdaptersMissingException>().Which.Message.Should().Be(SdkAdaptersLoader.MissingMessage(path));
    }

    [Fact]
    public void Load_returns_one_entry_per_folder()
    {
        var first = SdkAdaptersLoader.Load(AppContext.BaseDirectory);
        var second = SdkAdaptersLoader.Load(AppContext.BaseDirectory);

        second.Should().BeSameAs(first);
        first.GetType().FullName.Should().Be("Xrmd.Sdk.Adapters.SdkAdapterServices");
        first.GetType().Assembly.GetName().Name.Should().Be("Xrmd.Sdk.Adapters");
        AppDomain.CurrentDomain.GetAssemblies().Count(a => a.GetName().Name == "Xrmd.Sdk.Adapters").Should().Be(1);
    }

    [Fact]
    public void The_adapters_register_the_sdk_services()
    {
        var services = new ServiceCollection();

        SdkAdaptersLoader.Load(AppContext.BaseDirectory).AddServices(services);

        services.Select(d => (d.ServiceType, d.Lifetime)).Should().BeEquivalentTo(new (Type, ServiceLifetime)[]
        {
            (typeof(Xrmd.Pipeline.Sandbox.PluginAssemblyLoader), ServiceLifetime.Singleton),
            (typeof(Xrmd.Pipeline.Registration.IPluginAssemblyInspector), ServiceLifetime.Singleton),
            (typeof(Xrmd.Pipeline.Webhooks.WebhookSender), ServiceLifetime.Singleton),
            (typeof(Xrmd.Pipeline.Webhooks.IWebhookSender), ServiceLifetime.Singleton),
            (typeof(Xrmd.Pipeline.Sandbox.PluginRunner), ServiceLifetime.Singleton),
            (typeof(Xrmd.Workflows.Engine.ICustomActivityHost), ServiceLifetime.Scoped),
            (typeof(Xrmd.Pipeline.Sandbox.IPluginStepHost), ServiceLifetime.Scoped),
            (typeof(Xrmd.Pipeline.Sandbox.IChainEdge), ServiceLifetime.Singleton),
            (typeof(Microsoft.Xrm.Sdk.IOrganizationService), ServiceLifetime.Scoped),
        });
    }

    [Fact]
    public async Task The_host_ships_the_adapters_by_path_only()
    {
        var folder = await PublishedApps.HostAsync();

        File.Exists(Path.Combine(folder, "Xrmd.Sdk.Adapters.dll")).Should().BeTrue("the published host ships its adapters");
        (await File.ReadAllTextAsync(Path.Combine(folder, "Xrmd.Host.deps.json"))).Should()
            .NotContain("Xrmd.Sdk.Adapters", "the host does not reference the adapters' assembly");
        File.Exists(Path.Combine(PublishedApps.RepositoryRoot, "src", "Xrmd.Host", "bin", "Debug", "net10.0", "Xrmd.Sdk.Adapters.dll"))
            .Should().BeTrue("the build output of the host has the adapters beside it");
    }

    [Theory]
    [InlineData("standard")]
    [InlineData("none")]
    public async Task A_host_without_the_adapters_refuses_to_start(string mode)
    {
        var published = await PublishedApps.HostAsync();
        var copy = NewFolder("host-no-adapters");
        CopyFolder(published, copy);
        File.Delete(Path.Combine(copy, "Xrmd.Sdk.Adapters.dll"));
        var sdk = mode == "standard" ? await PublishedApps.InstalledSdkAsync(withWorkflow: false) : NewFolder("no-sdk");
        var database = "adapters_" + Guid.NewGuid().ToString("N")[..10];
        _databases.Add(database);

        var host = await StartAsync(copy, sdk, mode, database);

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

    private static void CopyFolder(string source, string target)
    {
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)));
    }

    /// <summary>
    /// Starts the host of <paramref name="folder"/> (a copy of the published host) with the set-up of
    /// <see cref="PublishedApps.HostStartInfoAsync"/>, as <c>SdkFreeHostTests</c> starts the published one, with the SDK folder
    /// <paramref name="sdk"/> and <c>Sdk:Mode</c> <paramref name="mode"/>, on <paramref name="database"/>.
    /// </summary>
    private async Task<RunningProcess> StartAsync(string folder, string sdk, string mode, string database)
    {
        var psi = await PublishedApps.HostStartInfoAsync(sdk);
        psi.WorkingDirectory = folder;
        psi.ArgumentList[0] = Path.Combine(folder, "Xrmd.Host.dll");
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
