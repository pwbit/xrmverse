using System.Diagnostics;

namespace Xrmd.Pipeline.Tests;

/// <summary>
/// Runs <c>Xrmd.Pipeline.CheckProbe</c> in a process of its own: the SDK-side plug-in type checks on an assembly content, or the
/// mapping of typed queries of given shapes.
/// </summary>
internal static class CheckProbe
{
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The exit code (-1 when the probe did not end within a minute) and the output of the probe, one line per type name:
    /// <c>&lt;type name&gt; &lt;IsPluginType&gt; &lt;IsWorkflowActivityType&gt;</c>.
    /// </summary>
    public static async Task<(int ExitCode, string Output)> RunAsync(byte[] content, IReadOnlyList<string> typeNames)
    {
        var file = Path.Combine(Path.GetTempPath(), "xrmd-check-probe-" + Guid.NewGuid().ToString("N") + ".dll");
        await File.WriteAllBytesAsync(file, content);
        try
        {
            return await RunProbeAsync([file, .. typeNames]);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>
    /// The exit code (-1 when the probe did not end within a minute) and the output of the probe mapping the typed query of each
    /// shape (<c>QueryShapes</c> in the probe), one line per shape: <c>&lt;shape&gt; mapped</c> or
    /// <c>&lt;shape&gt; refused 0x&lt;code&gt; &lt;message&gt;</c>.
    /// </summary>
    public static Task<(int ExitCode, string Output)> RunQueryAsync(params string[] shapes) => RunProbeAsync(["--query", .. shapes]);

    private static async Task<(int ExitCode, string Output)> RunProbeAsync(IEnumerable<string> arguments)
    {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet";
        var info = new ProcessStartInfo(dotnet)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        info.ArgumentList.Add(ProbePath());
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(ProcessTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            return (-1, "timed out: " + await stderr);
        }

        return (process.ExitCode, await stdout + await stderr);
    }

    /// <summary>The probe in its own output directory (same configuration and framework as this test assembly).</summary>
    private static string ProbePath()
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var framework = output.Name;
        var configuration = output.Parent!.Name;
        var tests = output.Parent.Parent!.Parent!.Parent!.FullName;
        var probe = Path.Combine(tests, "Xrmd.Pipeline.CheckProbe", "bin", configuration, framework, "Xrmd.Pipeline.CheckProbe.dll");
        if (!File.Exists(probe)) throw new FileNotFoundException("The check probe is not built.", probe);
        return probe;
    }
}
