using Xrmd.Plugins;

namespace Xrmd.TestPlugins.NativeSdk;

/// <summary>A native plug-in whose assembly also references the Microsoft SDK, through the type it names.</summary>
public sealed class NamesAnSdkType : IXrmPlugin
{
    public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        context.Log.Write(typeof(Microsoft.Xrm.Sdk.Entity).FullName!);
        return Task.CompletedTask;
    }
}
