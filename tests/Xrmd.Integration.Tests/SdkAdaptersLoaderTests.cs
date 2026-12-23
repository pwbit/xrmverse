using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xrmd.Host;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The loader of the Microsoft SDK adapters (S.2i3c1, Decisions 4 and 5), without a host or a database: a folder without the adapters,
/// a file that is not an assembly and an assembly that names no entry are refused; the entry is loaded once per folder and registers the
/// SDK services; the published host ships the adapters by path only.
/// </summary>
public sealed class SdkAdaptersLoaderTests : IDisposable
{
    private readonly List<string> _folders = [];

    public void Dispose()
    {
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
    public void Load_refuses_an_assembly_without_an_entry()
    {
        var folder = NewFolder("adapters-no-entry");
        var path = Path.Combine(folder, "Xrmd.Sdk.Adapters.dll");
        var builder = new PersistedAssemblyBuilder(new AssemblyName("Xrmd.Sdk.Adapters.NoEntry"), typeof(object).Assembly);
        builder.DefineDynamicModule("Xrmd.Sdk.Adapters.NoEntry").DefineType("Xrmd.Sdk.Adapters.NoEntry.Empty", TypeAttributes.Public).CreateType();
        builder.Save(path);

        var act = () => SdkAdaptersLoader.Load(folder);

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Be($"{path} names no SDK adapters entry.");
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
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;

        File.Exists(Path.Combine(folder, "Xrmd.Sdk.Adapters.dll")).Should().BeTrue("the published host ships its adapters");
        (await File.ReadAllTextAsync(Path.Combine(folder, "Xrmd.Host.deps.json"))).Should()
            .NotContain("Xrmd.Sdk.Adapters", "the host does not reference the adapters' assembly");
        File.Exists(Path.Combine(PublishedApps.RepositoryRoot, "src", "Xrmd.Host", "bin", configuration, "net10.0", "Xrmd.Sdk.Adapters.dll"))
            .Should().BeTrue("the build output of the host has the adapters beside it");
    }

    private string NewFolder(string name)
    {
        var folder = PublishedApps.NewFolder(name);
        _folders.Add(folder);
        return folder;
    }
}
