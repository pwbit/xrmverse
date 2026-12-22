using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Sandbox;

[assembly: SdkAdaptersEntry(typeof(Xrmd.Sdk.Adapters.SdkAdapterServices))]

namespace Xrmd.Sdk.Adapters;

/// <summary>
/// The entry of the Microsoft SDK adapters (S.2i3c1, Decision 3): the host's services and start-up work of an organization on the
/// Microsoft SDK.
/// </summary>
public sealed class SdkAdapterServices : ISdkAdapters
{
    /// <summary>
    /// Registers the services an organization on the Microsoft SDK runs its SDK plug-ins, custom activities and webhooks with: the
    /// plug-in loader and its inspector, the webhook sender, the plug-in runner, the custom activity host, the step host, the chain's
    /// edge and the SDK organization service (S.2i3c1, Decision 6).
    /// </summary>
    public void AddServices(IServiceCollection services)
    {
        services.AddSingleton<PluginAssemblyLoader>();
        // (S.2g1, Decision 2; S.2i3a, Decision 6) The registration's plug-in type check and the doctor's assembly check: the loader in an
        // organization on the Microsoft SDK, a refusal in one on the xrmverse SDK.
        services.AddSingleton<Xrmd.Pipeline.Registration.IPluginAssemblyInspector>(sp =>
            sp.GetRequiredService<Xrmd.Abstractions.Sdk.SdkModeInfo>().IsSdkFree
                ? new Xrmd.Pipeline.Registration.SdkFreePluginAssemblyInspector()
                : sp.GetRequiredService<PluginAssemblyLoader>());
        // Posts the context to a webhook (plan 3.2), with its own handler: no redirects, connections renewed every 5 minutes.
        services.AddSingleton(sp => new Xrmd.Pipeline.Webhooks.WebhookSender(sp.GetRequiredService<IOptions<PipelineOptions>>().Value,
            sp.GetRequiredService<ILogger<Xrmd.Pipeline.Webhooks.WebhookSender>>()));
        // S.2i3b2a (Decision 4): the model webhook sender the pipeline posts the model context with.
        services.AddSingleton<Xrmd.Pipeline.Webhooks.IWebhookSender>(sp => sp.GetRequiredService<Xrmd.Pipeline.Webhooks.WebhookSender>());
        services.AddSingleton(sp => new PluginRunner(sp.GetRequiredService<IOptions<PipelineOptions>>().Value));
        // Plan 2.14, W17: runs the custom workflow activities; the engine passes it the executor of the run (never resolved here).
        services.AddScoped<Xrmd.Workflows.Engine.ICustomActivityHost, Xrmd.Workflows.Custom.CustomActivityRunner>();
        // S.2i3b1 (Decision 3): the run of a plug-in step; one SDK step host in every organization.
        services.AddScoped<IPluginStepHost, SdkPluginStepHost>();
        // S.2i3b2a (Decision 2): the SDK edge of the execution chains; one edge in every organization, as there is one step host.
        services.AddSingleton<IChainEdge, SdkChainEdge>();
        services.AddScoped<IOrganizationService>(sp => new SdkOrganizationService(sp.GetRequiredService<OrganizationService>()));
    }

    /// <summary>The SDK's start-up work, before any database work: the SDK's known types, before any plug-in assembly loads.</summary>
    public void Start()
    {
        // The SDK's known-types initialization, before any plug-in assembly can load (see PluginAssemblyLoader).
        PluginAssemblyLoader.Initialize();
    }
}
