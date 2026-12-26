using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xrmd.Pipeline.Registration;
using Xrmd.Pipeline.CustomApis;

namespace Xrmd.Integration.Tests.Native;

/// <summary>
/// The two organizations of their own that <see cref="NativeSolutionTests"/> imports into (S.4b, Decision 7): one on the Microsoft
/// SDK (<c>Sdk:Mode</c> <c>standard</c>) and one on the xrmverse SDK (<c>none</c>), each with its own database, built on first use
/// and once per class.
/// </summary>
public sealed class NativeSolutionApps : IAsyncLifetime
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, (WebApplicationFactory<Program> App, HttpClient Client)> _apps = new(StringComparer.Ordinal);

    /// <summary>The organization of its own on the Microsoft SDK.</summary>
    public Task<(WebApplicationFactory<Program> App, HttpClient Client)> StandardAsync(XrmdFixture fx) => AppAsync(fx, "standard");

    /// <summary>The organization of its own on the xrmverse SDK.</summary>
    public Task<(WebApplicationFactory<Program> App, HttpClient Client)> XrmverseAsync(XrmdFixture fx) => AppAsync(fx, "none");

    private async Task<(WebApplicationFactory<Program> App, HttpClient Client)> AppAsync(XrmdFixture fx, string mode)
    {
        await _gate.WaitAsync();
        try
        {
            if (!_apps.TryGetValue(mode, out var app))
            {
                var factory = fx.WithOwnDatabase(b => b.UseSetting("Sdk:Mode", mode));
                app = (factory, factory.CreateClient());
                _apps[mode] = app;
            }

            return app;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Deletes the registrations of <paramref name="app"/>'s database and invalidates its step and custom API registries.</summary>
    public static async Task ClearAsync(WebApplicationFactory<Program> app)
    {
        await PluginTestHelper.ClearAsync(app.Services.GetRequiredService<IConfiguration>().GetConnectionString("Org")!);
        app.Services.GetRequiredService<StepRegistry>().Invalidate();
        app.Services.GetRequiredService<CustomApiRegistry>().Invalidate();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var (app, client) in _apps.Values)
        {
            client.Dispose();
            await app.DisposeAsync();
        }

        _gate.Dispose();
    }
}
