using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Pipeline.Webhooks;
using Xrmd.Workflows.Engine;

namespace Xrmd.Host;

/// <summary>
/// The host's services of an organization on the xrmverse SDK, where an organization on the Microsoft SDK gets those of the SDK
/// adapters (S.2i3c2, Decision 2). Names no SDK type: the adapters are never loaded in such an organization.
/// </summary>
internal static class SdkFreeServices
{
    /// <summary>
    /// Registers, in the adapters' relative order, the inspector's refusal, the model webhook sender, the refusing custom activity
    /// host and step host, and the model chain edge (S.2i3c2, Decision 2).
    /// </summary>
    public static void AddServices(IServiceCollection services)
    {
        // The registration's plug-in type check and the doctor's assembly check: a refusal (S.2g1, Decision 2; S.2i3a, Decision 6).
        services.AddSingleton<IPluginAssemblyInspector, SdkFreePluginAssemblyInspector>();
        // Posts the model context to a webhook, with the delivery and log lines of the SDK one (S.2i3c2, Decision 4).
        services.AddSingleton<IWebhookSender>(sp => new ModelWebhookSender(sp.GetRequiredService<IOptions<PipelineOptions>>().Value,
            sp.GetRequiredService<ILoggerFactory>()));
        // No custom activity and no plug-in step can exist here: a host reached anyway refuses (S.2i3c2, Decision 5).
        services.AddScoped<ICustomActivityHost, SdkFreeCustomActivityHost>();
        services.AddScoped<IPluginStepHost, SdkFreePluginStepHost>();
        // The model edge of the execution chains (S.2i3c2, Decision 3).
        services.AddSingleton<IChainEdge, ModelChainEdge>();
    }
}
