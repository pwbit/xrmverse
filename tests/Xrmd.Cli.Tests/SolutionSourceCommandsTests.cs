using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xrmd.Migration.Tests.Source;
using PackedZip = Xrmd.Solution.SolutionZip;
using Xrmd.TestSupport;

namespace Xrmd.Cli.Tests;

/// <summary><c>xrmd solution unpack</c> and <c>pack</c> (offline), <c>diff</c> and <c>sync</c> (against a scripted server).</summary>
public sealed partial class SolutionSourceCommandsTests : IDisposable
{
    private readonly TestCli _cli = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "xrmd-source-tests", Guid.NewGuid().ToString("N"));

    public SolutionSourceCommandsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _cli.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public async Task Unpack_managed_exits_2()
    {
        var zip = Path.Combine(_root, "m.zip");
        File.WriteAllBytes(zip, SolutionZip.Build("Managed1", "1.0.0.0", managed: true));
        (await _cli.RunAsync("solution", "unpack", zip, "--folder", Path.Combine(_root, "out"))).Should().Be(ExitCodes.Usage);
        _cli.Err.ToString().Should().Contain("anaged");
    }

    [Fact]
    public async Task Unpack_missing_zip_exits_2_with_the_path()
    {
        var zip = Path.Combine(_root, "nope.zip");
        (await _cli.RunAsync("solution", "unpack", zip, "--folder", Path.Combine(_root, "out"))).Should().Be(ExitCodes.Usage);
        _cli.Err.ToString().Should().Contain(zip);
    }

    [Fact]
    public async Task Pack_folder_without_solution_xml_exits_2()
    {
        var empty = Path.Combine(_root, "empty");
        Directory.CreateDirectory(empty);
        (await _cli.RunAsync("solution", "pack", empty, "--out", Path.Combine(_root, "x.zip"))).Should().Be(ExitCodes.Usage);
        File.Exists(Path.Combine(_root, "x.zip")).Should().BeFalse();
    }
}
