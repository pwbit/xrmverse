using Xunit.Abstractions;

namespace Xrmd.Integration.Tests.SdkFree;

/// <summary>
/// The published host of <see cref="SdkFreeExtensionTests"/> (S.3, Decision 2): one organization on the xrmverse SDK (<c>Sdk:Mode</c>
/// <c>none</c>, an empty SDK folder) on a database of its own, with the async worker on, a short poll interval, one retry after a
/// second and webhooks allowed on any port. Started on first use and shared by the class; a start that failed fails every caller.
/// </summary>
public sealed class SdkFreeExtensionHost : IAsyncLifetime
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<string> _folders = [];
    private XrmdFixture? _fx;
    private string? _database;
    private RunningProcess? _process;
    private TourContext? _context;
    private Exception? _failure;
    private ITestOutputHelper? _output;

    /// <summary>The started host's tour context; the first call starts the host and waits for it to answer <c>/healthz</c>.</summary>
    public async Task<TourContext> StartedAsync(XrmdFixture fx, ITestOutputHelper output)
    {
        await _gate.WaitAsync();
        try
        {
            if (_failure is not null) throw new InvalidOperationException("The published host of the class did not start.", _failure);
            if (_context is not null) return _context;
            try
            {
                return _context = await StartAsync(fx, output);
            }
            catch (Exception ex)
            {
                _failure = ex;
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<TourContext> StartAsync(XrmdFixture fx, ITestOutputHelper output)
    {
        _fx = fx;
        _output = output;
        _database = "sdkext_" + Guid.NewGuid().ToString("N")[..10];
        var sdk = Folder("sdk-free-empty");
        var work = Folder("sdk-extension");
        var url = $"http://127.0.0.1:{SdkFreeTour.FreePort()}/";

        var psi = await PublishedOrgHost.StartInfoAsync(fx, sdk, "none", url, _database, Folder("files"));
        // The asynchronous facts need the worker, a short poll and one quick retry (S.3, Decision 2).
        psi.Environment["Pipeline__AsyncWorkerEnabled"] = "true";
        psi.Environment["Pipeline__AsyncPollInterval"] = "00:00:00.250";
        psi.Environment["Pipeline__AsyncRetryDelay"] = "00:00:01";
        psi.Environment["Pipeline__AsyncMaxRetries"] = "1";
        psi.Environment["Pipeline__WebhookTimeout"] = "00:00:10";

        _process = new RunningProcess(psi, Echo);
        var context = new TourContext(_process, url, fx.AdminObjectId, await PublishedApps.SingleFileCliAsync(), Path.Combine(work, "no-sdk"), work);
        try
        {
            await SdkFreeTour.Steps.Single(s => s.Name == SdkFreeTour.HostStart).Run(context);
        }
        catch (Exception ex)
        {
            context.Dispose();
            throw new InvalidOperationException("The published host did not start; its output:\n" + _process.Output, ex);
        }
        return context;
    }

    private string Folder(string name)
    {
        var folder = PublishedApps.NewFolder(name);
        _folders.Add(folder);
        return folder;
    }

    private void Echo(string line)
    {
        try { _output?.WriteLine(line); } catch (InvalidOperationException) { }
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        _context?.Dispose();
        _process?.Dispose();
        if (_fx is not null && _database is not null)
        {
            // A failed drop must not fail the class; the database is a test's own.
            try { await TestProvider.DropDatabaseAsync(_fx.ConnectionString, _database); }
            catch (Exception ex) { Echo($"Could not drop the database {_database}: {ex.Message}"); }
        }
        foreach (var folder in _folders) PublishedApps.DeleteFolder(folder);
    }
}
