using Microsoft.Extensions.DependencyInjection;
using Xrmd.Pipeline.Native;
using Xrmd.Pipeline.Registration;
using Xrmd.Pipeline.Sandbox;

namespace Xrmd.Host;

/// <summary>
/// The host's services of native plug-ins (S.4a, Decision 9), added in both kinds of organization over the services of the kind
/// (<see cref="SdkFreeServices"/> or the SDK adapters'). Names no SDK type.
/// </summary>
internal static class NativePluginServices
{
    /// <summary>
    /// Adds the <see cref="NativePluginLoader"/> and the <see cref="PluginAssemblyKinds"/> over it (singletons, S.4c, Decision 5) and the
    /// <see cref="NativePluginStepHost"/> (scoped), and replaces the kind's
    /// single <see cref="IPluginAssemblyInspector"/> by a <see cref="NativeAwareInspector"/> over it and its single
    /// <see cref="IPluginStepHost"/> by a <see cref="PluginStepRouter"/> over it, each with the replaced one's lifetime: native
    /// assemblies are inspected from their metadata and their steps run in process, every other one as before.
    /// </summary>
    public static void AddServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<NativePluginLoader>();
        services.AddSingleton<PluginAssemblyKinds>();
        services.AddScoped<NativePluginStepHost>();
        Decorate<IPluginAssemblyInspector>(services, (_, inner) => new NativeAwareInspector(inner));
        Decorate<IPluginStepHost>(services, (sp, inner) => new PluginStepRouter(inner, sp.GetRequiredService<NativePluginStepHost>(),
            sp.GetRequiredService<NativePluginLoader>(), sp.GetRequiredService<StepRegistry>()));
    }

    /// <summary>
    /// Replaces the single descriptor of <typeparamref name="TService"/> by one of the same lifetime whose instance is
    /// <paramref name="wrap"/> of the instance the replaced descriptor gives (a type, a factory or an instance), with the provider.
    /// </summary>
    internal static void Decorate<TService>(IServiceCollection services, Func<IServiceProvider, TService, TService> wrap)
        where TService : class
    {
        var descriptors = services.Where(d => d.ServiceType == typeof(TService) && !d.IsKeyedService).ToList();
        if (descriptors.Count != 1)
            throw new InvalidOperationException($"Expected one registration of {typeof(TService).FullName}, found {descriptors.Count}.");
        var replaced = descriptors[0];
        Func<IServiceProvider, TService> inner = replaced switch
        {
            { ImplementationInstance: TService instance } => _ => instance,
            { ImplementationFactory: { } factory } => sp => (TService)factory(sp),
            { ImplementationType: { } type } => sp => (TService)ActivatorUtilities.CreateInstance(sp, type),
            _ => throw new InvalidOperationException($"The registration of {typeof(TService).FullName} gives no instance."),
        };
        services.Remove(replaced);
        services.Add(new ServiceDescriptor(typeof(TService), sp => wrap(sp, inner(sp)), replaced.Lifetime));
    }
}
