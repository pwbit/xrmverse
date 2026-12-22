using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xrmd.Abstractions.Storage;
using Xrmd.Host;
using Xrmd.Pipeline;
using Xrmd.TestSupport;
using Xunit.Abstractions;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pins (S.2i3c1, Decision 10) of the host's service registrations, of the refusal of an out-of-range webhook timeout, of
/// the start of an organization on the xrmverse SDK and of the <c>Xrmd.*</c> files of the published host, written on the code before
/// the host's SDK registrations move into the SDK adapters, into <c>tests/fixtures/sdk-adapters-twin/</c>. Every value is printed
/// with its kind and its invariant text; a type is printed as its namespace and name, its generic arguments in <c>&lt;…&gt;</c>,
/// never with an assembly name. A missing file is written once and the test fails; an existing file is never rewritten.
/// </summary>
[Collection("xrmd")]
public sealed class HostRegistrationTwinTests(XrmdFixture fx, ITestOutputHelper output) : IAsyncLifetime
{
    private const string TwinDirectory = "sdk-adapters-twin";
    private const string AdaptersPrefix = "Xrmd.Sdk.Adapters.";

    private readonly List<RunningProcess> _hosts = [];
    private readonly List<string> _databases = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts) host.Dispose();
        foreach (var database in _databases) await fx.DropDatabaseAsync(database);
    }

    /// <summary>
    /// <c>registrations.txt</c>: every descriptor of the host's services after <see cref="XrmdHost.AddXrmd"/>, on SQL Server then on
    /// PostgreSQL, stable-sorted by service type text (ordinal), so the order of the descriptors of one service type is kept.
    /// </summary>
    [Fact]
    public void Registrations_are_todays()
    {
        var text = new StringBuilder();
        foreach (var provider in new[] { "SqlServer", "PostgreSql" })
        {
            var builder = Builder(provider);
            builder.AddXrmd();
            text.Append("## ").Append(provider).Append('\n');
            var lines = builder.Services.Select(d => (Service: TypeText(d.ServiceType), Line: Line(d)))
                .OrderBy(e => e.Service, StringComparer.Ordinal).ToList();
            foreach (var (_, line) in lines) text.Append(line).Append('\n');
            text.Append("count ").Append(lines.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        CoreDump.AssertGolden("registrations.txt", text.ToString(), TwinDirectory);
    }

    /// <summary>
    /// <c>webhook-timeout.txt</c>: the host built with each <c>Pipeline:WebhookTimeout</c> (zero, too large, valid), then the pipeline
    /// options read: the exception's type and message, or the value read.
    /// </summary>
    [Fact]
    public async Task Webhook_timeout_refusal_is_todays()
    {
        var text = new StringBuilder();
        foreach (var setting in new[] { "00:00:00", "25.00:00:00", "00:01:00" })
        {
            var builder = Builder("SqlServer");
            builder.Configuration["Pipeline:WebhookTimeout"] = setting;
            builder.AddXrmd();
            await using var app = builder.Build();
            text.Append("Pipeline:WebhookTimeout string ").Append(setting).Append(" -> ");
            try
            {
                var timeout = app.Services.GetRequiredService<IOptions<PipelineOptions>>().Value.WebhookTimeout;
                text.Append("ok TimeSpan ").Append(timeout.ToString("c", CultureInfo.InvariantCulture));
            }
            catch (Exception ex)
            {
                text.Append("exception ").Append(TypeText(ex.GetType())).Append(": ").Append(ex.Message);
            }
            text.Append('\n');
        }

        CoreDump.AssertGolden("webhook-timeout.txt", text.ToString(), TwinDirectory);
    }

    /// <summary>
    /// <c>sdk-free-start.txt</c>: the published host with <c>Sdk:Mode</c> <c>none</c> and an empty SDK folder, on a new database: its
    /// exit code, its <c>sdk-free:</c> and <c>This build cannot run</c> lines in order (the database name masked), and whether it printed
    /// a stack trace.
    /// </summary>
    [Fact]
    public async Task Sdk_free_start_is_todays()
    {
        var database = "sdkfree_" + Guid.NewGuid().ToString("N")[..10];
        _databases.Add(database);
        var host = await StartHostAsync(PublishedApps.NewFolder("sdk-free"), "none", database);

        (await host.WaitForExitAsync(TimeSpan.FromMinutes(4))).Should().BeTrue("the host stops at startup\n" + host.Output);

        var all = host.Output.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var text = new StringBuilder();
        text.Append("exit ").Append(host.Process.ExitCode.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (var line in all.Where(l => l.StartsWith("sdk-free:", StringComparison.Ordinal)
                                            || l.StartsWith("This build cannot run", StringComparison.Ordinal)))
            text.Append(line.Replace(database, "{database}", StringComparison.Ordinal)).Append('\n');
        text.Append("stack trace: ").Append(all.Any(l => l.Contains("   at ", StringComparison.Ordinal)) ? "yes" : "no").Append('\n');

        CoreDump.AssertGolden("sdk-free-start.txt", text.ToString(), TwinDirectory);
    }

    /// <summary>
    /// <c>published-files.txt</c>: the names of the top-level files of the published host that match <c>Xrmd.*</c>, the adapters' own
    /// files aside, sorted ordinal.
    /// </summary>
    [Fact]
    public async Task Published_files_are_todays()
    {
        var folder = await PublishedApps.HostAsync();
        var names = Directory.GetFiles(folder, "Xrmd.*").Select(Path.GetFileName).Select(n => n!)
            .Where(n => !n.StartsWith(AdaptersPrefix, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);

        CoreDump.AssertGolden("published-files.txt", string.Concat(names.Select(n => n + "\n")), TwinDirectory);
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    /// <summary>The host's builder on <paramref name="provider"/>, <c>Auth:Mode</c> <c>Development</c>, no <c>Sdk:Mode</c>.</summary>
    private static WebApplicationBuilder Builder(string provider)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration[StorageSettings.ProviderKey] = provider;
        builder.Configuration["Auth:Mode"] = "Development";
        return builder;
    }

    /// <summary>One descriptor: its service, lifetime, implementation type, factory or instance type, and key when keyed.</summary>
    private static string Line(ServiceDescriptor d)
    {
        var line = new StringBuilder(TypeText(d.ServiceType)).Append(" | ").Append(d.Lifetime);
        var (type, factory, instance) = d.IsKeyedService
            ? (d.KeyedImplementationType, d.KeyedImplementationFactory is not null, d.KeyedImplementationInstance)
            : (d.ImplementationType, d.ImplementationFactory is not null, d.ImplementationInstance);
        if (type is not null) line.Append(" | type ").Append(TypeText(type));
        else if (factory) line.Append(" | factory");
        else if (instance is not null) line.Append(" | instance ").Append(TypeText(instance.GetType()));
        else line.Append(" | none");
        if (d.IsKeyedService)
            line.Append(" | key ").Append(d.ServiceKey is null ? "null" : TypeText(d.ServiceKey.GetType()) + " "
                + Convert.ToString(d.ServiceKey, CultureInfo.InvariantCulture));
        return line.ToString();
    }

    /// <summary>A type's namespace and name (a nested type after its declaring type and <c>+</c>), generic arguments in <c>&lt;…&gt;</c>.</summary>
    private static string TypeText(Type type)
    {
        if (type.IsGenericParameter) return type.Name;
        if (type.IsArray) return TypeText(type.GetElementType()!) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
        var name = type.Name;
        var tick = name.IndexOf('`', StringComparison.Ordinal);
        if (tick >= 0) name = name[..tick];
        var owner = type.IsNested ? TypeText(type.DeclaringType!) + "+"
            : string.IsNullOrEmpty(type.Namespace) ? "" : type.Namespace + ".";
        if (!type.IsGenericType) return owner + name;
        var arguments = type.GetGenericArguments();
        // A nested type's arguments include its declaring type's: only its own are printed after its name.
        var own = type.IsNested ? arguments.Skip(type.DeclaringType!.GetGenericArguments().Length).ToArray() : arguments;
        return own.Length == 0 ? owner + name : owner + name + "<" + string.Join(", ", own.Select(TypeText)) + ">";
    }

    /// <summary>
    /// Starts the published host as <c>SdkFreeHostTests</c> does: the SDK folder <paramref name="sdk"/>, <c>Sdk:Mode</c>
    /// <paramref name="mode"/>, on <paramref name="database"/> (the caller drops it).
    /// </summary>
    private async Task<RunningProcess> StartHostAsync(string sdk, string mode, string database)
    {
        var psi = await PublishedApps.HostStartInfoAsync(sdk);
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
        psi.Environment["Files__FileSystem__Root"] = PublishedApps.NewFolder("files");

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
