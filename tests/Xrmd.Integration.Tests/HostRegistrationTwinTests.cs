using System.Globalization;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xrmd.Abstractions.Storage;
using Xrmd.Host;
using Xrmd.Pipeline;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pins (S.2i3c1, Decision 10) of the host's service registrations, of the refusal of an out-of-range webhook timeout and of
/// the <c>Xrmd.*</c> files of the published host, written on the code before the host's SDK registrations move into the SDK adapters,
/// into <c>tests/fixtures/sdk-adapters-twin/</c> (the pin of the start of an organization on the xrmverse SDK retired in S.2i3c2,
/// Decision 8: the host now starts). Every value is printed with its kind and its invariant text; a type is printed as its namespace
/// and name, its generic arguments in <c>&lt;…&gt;</c>, never with an assembly name. A missing file is written once and the test
/// fails; an existing file is never rewritten.
/// </summary>
[Collection("xrmd")]
public sealed class HostRegistrationTwinTests
{
    private const string TwinDirectory = "sdk-adapters-twin";
    private const string AdaptersPrefix = "Xrmd.Sdk.Adapters.";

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
    /// The descriptors after <see cref="XrmdHost.AddXrmd"/> with <c>Sdk:Mode</c> <c>none</c>, on SQL Server then on PostgreSQL, in the
    /// line format of <c>registrations.txt</c>: that pin's lines of the provider without the nine of the host's SDK registration
    /// (S.2i3c1, Decision 6) and with the five services of an organization on the xrmverse SDK (S.2i3c2, Decision 2).
    /// </summary>
    [Fact]
    public void Sdk_free_registrations_are_the_model_services()
    {
        var pinned = File.ReadAllText(Path.Combine(CoreDump.RepositoryRoot(), "tests", "fixtures", TwinDirectory, "registrations.txt"))
            .Split('\n');
        foreach (var provider in new[] { "SqlServer", "PostgreSql" })
        {
            var start = Array.IndexOf(pinned, "## " + provider);
            start.Should().BeGreaterThanOrEqualTo(0, "the pin has a ## " + provider + " part");
            var expected = pinned.Skip(start + 1).TakeWhile(l => !l.StartsWith("count ", StringComparison.Ordinal))
                .Where(l => !SdkServiceTypes.Contains(l[..l.IndexOf(" | ", StringComparison.Ordinal)]))
                .Concat(ModelServiceLines)
                .OrderBy(l => l[..l.IndexOf(" | ", StringComparison.Ordinal)], StringComparer.Ordinal).ToList();

            var builder = Builder(provider);
            builder.Configuration["Sdk:Mode"] = "none";
            builder.AddXrmd();
            var actual = builder.Services.Select(d => (Service: TypeText(d.ServiceType), Line: Line(d)))
                .OrderBy(e => e.Service, StringComparer.Ordinal).Select(e => e.Line).ToList();

            string.Join("\n", actual).Should().Be(string.Join("\n", expected), provider);
        }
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

    /// <summary>The service types of the host's SDK registration (S.2i3c1, Decision 6).</summary>
    private static readonly HashSet<string> SdkServiceTypes = new(StringComparer.Ordinal)
    {
        "Xrmd.Pipeline.Sandbox.PluginAssemblyLoader", "Xrmd.Pipeline.Registration.IPluginAssemblyInspector",
        "Xrmd.Pipeline.Webhooks.WebhookSender", "Xrmd.Pipeline.Webhooks.IWebhookSender", "Xrmd.Pipeline.Sandbox.PluginRunner",
        "Xrmd.Workflows.Engine.ICustomActivityHost", "Xrmd.Pipeline.Sandbox.IPluginStepHost", "Xrmd.Pipeline.Sandbox.IChainEdge",
        "Microsoft.Xrm.Sdk.IOrganizationService",
    };

    /// <summary>
    /// The lines of the services of an organization on the xrmverse SDK (S.2i3c2, Decision 2); the inspector is the native-aware one
    /// over the refusing inspector and the step host the router over the refusing host, both factories (S.4a, Decision 9).
    /// </summary>
    private static readonly string[] ModelServiceLines =
    [
        "Xrmd.Pipeline.Registration.IPluginAssemblyInspector | Singleton | factory",
        "Xrmd.Pipeline.Webhooks.IWebhookSender | Singleton | factory",
        "Xrmd.Workflows.Engine.ICustomActivityHost | Scoped | type Xrmd.Workflows.Engine.SdkFreeCustomActivityHost",
        "Xrmd.Pipeline.Sandbox.IPluginStepHost | Scoped | factory",
        "Xrmd.Pipeline.Sandbox.IChainEdge | Singleton | type Xrmd.Pipeline.Sandbox.ModelChainEdge",
    ];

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
}
