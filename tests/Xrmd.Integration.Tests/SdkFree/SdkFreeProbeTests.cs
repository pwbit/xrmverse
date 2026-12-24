using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using FluentAssertions;
using Xrmd.Abstractions.Sdk;
using Xrmd.TestSupport;
using Xunit.Abstractions;

namespace Xrmd.Integration.Tests.SdkFree;

/// <summary>
/// The SDK-free probe (S.2a; final state since S.2i4, Decision 2). <see cref="SdkFreeTour"/> runs on a published host in mode
/// <c>standard</c>, the process of an organization on the Microsoft SDK, and in mode <c>none</c> with an empty SDK folder, the
/// process of an organization on the xrmverse SDK (S.2m1, Decision 7): on both, every step of the tour must run and pass, so the
/// probe cannot pass on a broken tour. Among the published <c>Xrmd.*</c> assemblies, only <c>Xrmd.Sdk.Adapters</c> may reference
/// a Microsoft SDK assembly (spec §5.5).
/// </summary>
[Collection("xrmd")]
public sealed class SdkFreeProbeTests(XrmdFixture fx, ITestOutputHelper output) : IAsyncLifetime
{
    // The adapters are the only published assembly that references the SDK (spec §5.3, §5.5; S.2i4, Decision 2).
    private const string AdaptersAssembly = "Xrmd.Sdk.Adapters";

    private readonly List<RunningProcess> _hosts = [];
    private readonly List<string> _databases = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts) host.Dispose();
        foreach (var database in _databases)
        {
            // One failed drop must not leave the other databases behind.
            try { await TestProvider.DropDatabaseAsync(fx.ConnectionString, database); }
            catch (Exception ex) { Echo($"Could not drop the database {database}: {ex.Message}"); }
        }
    }

    [Fact]
    public async Task Tour_passes_on_a_standard_server()
    {
        using var ctx = await StartAsync(await PublishedApps.InstalledSdkAsync(withWorkflow: true), "standard");

        var results = await RunTourAsync(ctx);

        var failed = results.Where(r => r.Error is not null).ToList();
        if (failed.Count > 0)
            throw new Xunit.Sdk.XunitException("The tour must pass on a standard server; failed steps:\n"
                + string.Join("\n\n", failed.Select(f => $"{f.Name}: {f.Error}")) + "\n\nHost output (tail):\n" + Tail(ctx.Host.Output));
        ctx.Host.Output.Should().NotContain("sdk-free:");
    }

    [Fact]
    public async Task Tour_passes_in_an_organization_on_the_xrmverse_sdk()
    {
        using var ctx = await StartAsync(PublishedApps.NewFolder("sdk-free-empty"), "none");

        var results = await RunTourAsync(ctx);

        results.Should().HaveCount(SdkFreeTour.Steps.Count, "every step of the tour runs");
        var failed = results.Where(r => r.Error is not null).ToList();
        if (failed.Count > 0)
        {
            var resolver = ctx.Host.Output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Contains("sdk-free:", StringComparison.Ordinal));
            throw new Xunit.Sdk.XunitException("The tour must pass in an organization on the xrmverse SDK; failed steps:\n"
                + string.Join("\n\n", failed.Select(f => $"{f.Name}: {f.Error}"))
                + "\n\nSdkFreeResolver lines of the host:\n" + string.Join("\n", resolver)
                + "\n\nHost output (tail):\n" + Tail(ctx.Host.Output));
        }
        ctx.Host.Output.Should().NotContain("sdk-free:").And.NotContain("Unable to resolve service");
    }

    [Fact]
    public async Task Only_the_adapters_reference_the_sdk()
    {
        var folder = await PublishedApps.HostAsync();
        var scanned = 0;
        var referencing = new List<string>();
        foreach (var path in Directory.GetFiles(folder, "Xrmd.*.dll").Order(StringComparer.Ordinal))
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata) continue;
            var reader = pe.GetMetadataReader();
            if (!reader.IsAssembly) continue;
            scanned++;
            var references = reader.AssemblyReferences.Select(h => reader.GetString(reader.GetAssemblyReference(h).Name));
            if (references.Any(r => SdkModes.AssemblyNames.Contains(r, StringComparer.Ordinal)))
                referencing.Add(reader.GetString(reader.GetAssemblyDefinition().Name));
        }

        scanned.Should().BeGreaterThan(10, "the published host's own assemblies are read");
        referencing.Should().Equal(new[] { AdaptersAssembly }, "only Xrmd.Sdk.Adapters may reference the Microsoft SDK (spec §5.5)");
    }

    // ---- the tour ---------------------------------------------------------------------------------------------------------

    private sealed record StepResult(string Name, string? Error, TimeSpan Elapsed);

    /// <summary>
    /// Runs every step in order and records each outcome. When <see cref="SdkFreeTour.HostStart"/> fails, the later steps are recorded
    /// as failed without running.
    /// </summary>
    private async Task<List<StepResult>> RunTourAsync(TourContext ctx)
    {
        var results = new List<StepResult>();
        var hostStarted = true;
        foreach (var step in SdkFreeTour.Steps)
        {
            if (!hostStarted)
            {
                results.Add(new StepResult(step.Name, "not run: the host did not start", TimeSpan.Zero));
                continue;
            }
            var started = DateTime.UtcNow;
            string? error = null;
            try
            {
                await step.Run(ctx);
            }
            catch (Exception ex)
            {
                error = ex.ToString();
                if (step.Name == SdkFreeTour.HostStart) hostStarted = false;
            }
            var result = new StepResult(step.Name, error, DateTime.UtcNow - started);
            results.Add(result);
            Echo($"probe step {result.Name}: {(error is null ? "pass" : "FAIL")} ({result.Elapsed.TotalSeconds:0.0} s)"
                 + (error is null ? "" : "\n" + error));
        }
        return results;
    }

    /// <summary>
    /// Starts the published host on a new database with the SDK folder <paramref name="sdk"/>, <c>Sdk:Mode</c> <paramref name="mode"/>
    /// and webhooks allowed on any port; does not wait for it (the tour's first step does).
    /// </summary>
    private async Task<TourContext> StartAsync(string sdk, string mode)
    {
        var database = "sdkprobe_" + Guid.NewGuid().ToString("N")[..10];
        _databases.Add(database);
        var url = $"http://127.0.0.1:{SdkFreeTour.FreePort()}/";
        var work = PublishedApps.NewFolder("sdk-probe");

        var psi = await PublishedApps.HostStartInfoAsync(sdk);
        psi.Environment.Remove("XRMD_SDK_MODE");
        psi.Environment["Sdk__Mode"] = mode;
        psi.Environment["ASPNETCORE_URLS"] = url;
        psi.Environment["ConnectionStrings__Org"] = TestProvider.WithDatabase(fx.ConnectionString, database);
        psi.Environment["Storage__Provider"] = TestProvider.Setting(fx.Provider);
        psi.Environment["Auth__Mode"] = "Development";
        psi.Environment["Auth__Audience"] = url;
        psi.Environment["Auth__DevSigningKey"] = DevTokenFactory.SigningKey;
        psi.Environment["Seed__OrgName"] = XrmdFixture.OrgName;
        psi.Environment["Seed__AdminObjectId"] = fx.AdminObjectId.ToString();
        psi.Environment["Seed__AdminName"] = XrmdFixture.AdminName;
        psi.Environment["Pipeline__AsyncWorkerEnabled"] = "false";
        psi.Environment["Pipeline__WebhookAllowAnyPort"] = "true";
        psi.Environment["Files__FileSystem__Root"] = PublishedApps.NewFolder("files");

        var host = new RunningProcess(psi, Echo);
        _hosts.Add(host);
        var cliSdk = Path.Combine(work, "no-sdk");
        return new TourContext(host, url, fx.AdminObjectId, await PublishedApps.SingleFileCliAsync(), cliSdk, work);
    }

    private void Echo(string line)
    {
        try { output.WriteLine(line); } catch (InvalidOperationException) { }
    }

    private static string Tail(string text, int lines = 80)
    {
        var all = text.Split('\n');
        return string.Join('\n', all.Skip(Math.Max(0, all.Length - lines)));
    }
}
