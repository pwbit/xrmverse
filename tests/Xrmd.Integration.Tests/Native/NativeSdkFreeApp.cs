using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xrmd.Pipeline.Registration;
using Xrmd.Pipeline.CustomApis;

namespace Xrmd.Integration.Tests.Native;

/// <summary>
/// One organization on the xrmverse SDK for a test class (S.4a): a host of its own database with <c>Sdk:Mode</c> <c>none</c> and a
/// plug-in timeout of three seconds, started on first use and disposed with the class. Its log lines are collected in <see cref="Log"/>.
/// </summary>
public sealed class NativeSdkFreeApp : IAsyncLifetime
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WebApplicationFactory<Program>? _app;
    private HttpClient? _client;

    /// <summary>The log lines of the host.</summary>
    public RequestLogCollector Log { get; } = new();

    /// <summary>The host, started on the first call.</summary>
    public async Task<WebApplicationFactory<Program>> AppAsync(XrmdFixture fx)
    {
        await _gate.WaitAsync();
        try
        {
            if (_app is null)
            {
                var app = fx.WithOwnDatabase(b =>
                {
                    b.UseSetting("Sdk:Mode", "none");
                    b.UseSetting("Pipeline:PluginTimeout", "00:00:03");
                    b.ConfigureLogging(l => l.AddProvider(Log));
                });
                _client = app.CreateClient();
                _app = app;
            }

            return _app;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The client of the host, started on the first call.</summary>
    public async Task<HttpClient> ClientAsync(XrmdFixture fx)
    {
        await AppAsync(fx);
        return _client!;
    }

    /// <summary>Deletes the registrations of the host's database and invalidates its step and custom API registries.</summary>
    public async Task ClearAsync(XrmdFixture fx)
    {
        var app = await AppAsync(fx);
        await PluginTestHelper.ClearAsync(app.Services.GetRequiredService<IConfiguration>().GetConnectionString("Org")!);
        app.Services.GetRequiredService<StepRegistry>().Invalidate();
        app.Services.GetRequiredService<CustomApiRegistry>().Invalidate();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null) await _app.DisposeAsync();
        _gate.Dispose();
    }
}
