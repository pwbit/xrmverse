using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Security;

namespace Xrmd.Integration.Tests;

/// <summary>
/// What the twin pins of the pipeline share (<see cref="PipelineEdgeTwinTests"/>, <see cref="PipelineRunTwinTests"/>,
/// <see cref="PipelineEntryTwinTests"/>): the executor's log lines, the administrator's organization service logging through them, and
/// an early-bound entity of the test assembly.
/// </summary>
internal static class TwinHarness
{
    /// <summary>The executor's log lines, each with the category the provider received.</summary>
    internal sealed class LogProvider : ILoggerProvider
    {
        public List<(string Category, LogLevel Level, string Text)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose() { }

        private sealed class Logger(LogProvider provider, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (provider.Entries) provider.Entries.Add((category, logLevel, formatter(state, exception)));
            }
        }
    }

    /// <summary>
    /// The administrator's organization service as <see cref="TestServices.NewOrganizationService"/> builds it, with the host's custom
    /// API catalog (so that the model entry takes a custom API), its executor logging through <paramref name="provider"/> (every level).
    /// </summary>
    internal static OrganizationService LoggedService(XrmdFixture fx, LogProvider provider)
    {
        var factory = LoggerFactory.Create(b => b.AddProvider(provider).SetMinimumLevel(LogLevel.Trace));
        var sp = fx.App.Services;
        GitCallerScope.BeginRequest();
        var (ops, executor) = TestServices.NewCore(sp, logger: factory.CreateLogger<PipelineExecutor>());
        var connections = sp.GetRequiredService<IDbConnectionFactory>();
        var importer = TestServices.NewImporter(sp, ops, executor);
        return new OrganizationService(connections,
            new CallerResolver(connections, new TestServices.StubUser(fx.AdminObjectId), sp.GetRequiredService<SecurityCache>()), ops, executor,
            sp.GetRequiredService<MetadataOperations>(), importer, TestServices.NewExporter(sp),
            sp.GetRequiredService<AuditMessages>(), sp.GetRequiredService<FieldSecurity>(), sp.GetRequiredService<AutoNumberMessages>(),
            TestServices.NewUninstaller(sp, ops, importer), TestServices.NewPromoter(sp, ops, importer), sp.GetRequiredService<AccessMessages>(),
            customApis: sp.GetRequiredService<CustomApiRegistry>());
    }

    /// <summary>
    /// A new early-bound <c>Xrmd.TestPlugins.EarlyBound.Pipe</c> named <paramref name="name"/>, of the process's one copy of that assembly
    /// (<see cref="PluginAssemblyLoader"/> keys its copies by content), loaded under <paramref name="loadId"/>.
    /// </summary>
    internal static Entity EarlyBoundPipe(XrmdFixture fx, Guid loadId, string name)
    {
        var assembly = fx.App.Services.GetRequiredService<PluginAssemblyLoader>().Load(loadId, 0, () => PluginTestHelper.EarlyBoundPluginBytes);
        var pipe = (Entity)Activator.CreateInstance(assembly.GetType("Xrmd.TestPlugins.EarlyBound.Pipe", throwOnError: true)!)!;
        pipe["pb_name"] = name;
        return pipe;
    }
}
