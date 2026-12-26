using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xrmd.Abstractions.Sdk;
using Xrmd.Cli;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Async;
using Xrmd.TestSupport;
using Xunit.Abstractions;

namespace Xrmd.Integration.Tests.Native;

/// <summary>
/// Solutions that carry a native plug-in assembly (<c>Xrmd.TestPlugins.Native</c>) export from and import into both kinds of
/// organization (S.4b, Decision 7): the solution is built through the Web API in the organization on the Microsoft SDK of the
/// fixture or in an organization on the xrmverse SDK, and imported into an organization of its own of either kind
/// (<see cref="NativeSolutionApps"/>). Every test starts and ends with no registration, no solution <c>xmnativesol</c> and no
/// publisher of its own in any of them.
/// </summary>
[Collection("xrmd")]
public sealed class NativeSolutionTests(XrmdFixture fx, NativeSolutionApps apps, ITestOutputHelper output)
    : IClassFixture<NativeSolutionApps>, IAsyncLifetime
{
    private const string Api = "api/data/v9.2/";
    private const string Solution = "xmnativesol";
    private const string Publisher = "xmnativeplugins";
    private const string NativeName = "Xrmd.TestPlugins.Native";
    private const string StampType = "Xrmd.TestPlugins.Native.StampDescription";

    /// <summary>An organization: its kind (<c>standard</c> or <c>none</c>), its host and its client.</summary>
    private sealed record Org(string Kind, WebApplicationFactory<Program> App, HttpClient Client, bool Shared)
    {
        public string ConnectionString => App.Services.GetRequiredService<IConfiguration>().GetConnectionString("Org")!;
    }

    /// <summary>The publishers this class created in the organization of the fixture, deleted at the end.</summary>
    private readonly List<Guid> _sharedPublishers = [];

    private Org SharedOrg => new("standard", fx.App, fx.Client, Shared: true);

    /// <summary>The organization a solution is built in: the fixture's on the Microsoft SDK, or the one of its own on the xrmverse SDK.</summary>
    private async Task<Org> SourceAsync(string kind) => kind == "standard" ? SharedOrg : await TargetAsync("none");

    /// <summary>The organization of its own of <paramref name="kind"/> a solution is imported into.</summary>
    private async Task<Org> TargetAsync(string kind)
    {
        var (app, client) = kind == "standard" ? await apps.StandardAsync(fx) : await apps.XrmverseAsync(fx);
        return new Org(kind, app, client, Shared: false);
    }

    public async Task InitializeAsync()
    {
        await fx.App.Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
        foreach (var org in await OrgsAsync()) await CleanAsync(org);
    }

    public async Task DisposeAsync()
    {
        foreach (var org in await OrgsAsync()) await CleanAsync(org);
    }

    private async Task<Org[]> OrgsAsync() => [SharedOrg, await TargetAsync("standard"), await TargetAsync("none")];

    [Theory]
    [InlineData("standard", "none")]
    [InlineData("none", "standard")]
    [InlineData("none", "none")]
    [InlineData("standard", "standard")]
    public async Task Native_solution_moves_between_the_kinds(string source, string target)
    {
        var from = await SourceAsync(source);
        var built = await BuildAsync(from);

        var zip = await ExportAsync(from);

        var entries = Entries(zip);
        entries.Should().ContainKey(AssemblyEntry(built.Assembly));
        entries[AssemblyEntry(built.Assembly)].Should().Equal(PluginTestHelper.NativePluginBytes);
        var customizations = XDocument.Load(new MemoryStream(entries["customizations.xml"]));
        var assembly = customizations.Descendants("PluginAssembly").Should().ContainSingle().Subject;
        ((string?)assembly.Attribute("FullName")).Should().StartWith(NativeName + ",");
        ((string?)assembly.Attribute("PluginAssemblyId")).Should().NotBeNull();
        Guid.Parse((string)assembly.Attribute("PluginAssemblyId")!).Should().Be(built.Assembly);
        assembly.Descendants("PluginType").Select(t => (string?)t.Attribute("AssemblyQualifiedName"))
            .Should().ContainSingle(name => name != null && name.StartsWith(StampType + ",", StringComparison.Ordinal));

        var to = await TargetAsync(target);
        if (to.App == from.App) await CleanAsync(from);
        await ImportAsync(to, zip);

        await ExpectAsync(to, HttpStatusCode.OK, HttpMethod.Get, $"pluginassemblies({built.Assembly})?$select=name");
        await ExpectAsync(to, HttpStatusCode.OK, HttpMethod.Get, $"plugintypes({built.Type})?$select=typename");
        await ExpectAsync(to, HttpStatusCode.OK, HttpMethod.Get, $"sdkmessageprocessingsteps({built.Step})?$select=name");
        (await StampOfNewAccountAsync(to)).Should().Be("native sol");
    }

    [Fact]
    public async Task Managed_native_solution_uninstalls()
    {
        var from = SharedOrg;
        var built = await BuildAsync(from);
        // xrmverse exports unmanaged solutions only: the managed solution is its export marked managed, as one built elsewhere.
        var zip = Managed(await ExportAsync(from));
        var to = await TargetAsync("none");

        await ImportAsync(to, zip);
        (await StampOfNewAccountAsync(to)).Should().Be("native sol");

        var solution = await SolutionIdAsync(to);
        solution.Should().NotBeNull();
        await ExpectAsync(to, HttpStatusCode.NoContent, HttpMethod.Delete, $"solutions({solution})");

        await ExpectAsync(to, HttpStatusCode.NotFound, HttpMethod.Get, $"pluginassemblies({built.Assembly})?$select=name");
        await ExpectAsync(to, HttpStatusCode.NotFound, HttpMethod.Get, $"plugintypes({built.Type})?$select=typename");
        await ExpectAsync(to, HttpStatusCode.NotFound, HttpMethod.Get, $"sdkmessageprocessingsteps({built.Step})?$select=name");
        (await StampOfNewAccountAsync(to)).Should().BeNull("no step runs once the solution is uninstalled");
    }

    [Fact]
    public async Task Mixed_solution_is_refused_in_an_xrmverse_sdk_organization()
    {
        var from = SharedOrg;
        var built = await BuildAsync(from);
        var sdk = await CreateAsync(from, "pluginassemblies", new JsonObject
        {
            ["name"] = "Xrmd.TestPlugins", ["content"] = Convert.ToBase64String(PluginTestHelper.TestPluginBytes), ["sourcetype"] = 0,
            ["isolationmode"] = 2,
        });
        await CreateAsync(from, "plugintypes", new JsonObject
        {
            ["typename"] = "Xrmd.TestPlugins.SetAttributePlugin", ["name"] = "Xrmd.TestPlugins.SetAttributePlugin",
            ["pluginassemblyid@odata.bind"] = $"/pluginassemblies({sdk})",
        });
        await AddComponentAsync(from, sdk, 91);
        var zip = await ExportAsync(from);
        var to = await TargetAsync("none");

        var (status, body, _) = await SendAsync(to, HttpMethod.Post, "ImportSolution", new JsonObject
        {
            ["CustomizationFile"] = Convert.ToBase64String(zip), ["ImportJobId"] = Guid.NewGuid().ToString(),
            ["OverwriteUnmanagedCustomizations"] = false, ["PublishWorkflows"] = false,
        });

        status.Should().Be(HttpStatusCode.BadRequest, body);
        var error = JsonNode.Parse(body)!["error"]!;
        error["code"]!.GetValue<string>().Should().Be("0x80090900");
        error["message"]!.GetValue<string>().Should().Be(SdkFreeMessages.PluginAssembly);
        await NoAssemblyOfTheSolutionAsync(to, built.Assembly, sdk);

        var queued = await JsonAsync(to, HttpMethod.Post, "ImportSolutionAsync", new JsonObject
        {
            ["CustomizationFile"] = Convert.ToBase64String(zip), ["OverwriteUnmanagedCustomizations"] = false, ["PublishWorkflows"] = false,
        });
        var job = await RunJobAsync(to, Guid.Parse(queued["AsyncOperationId"]!.GetValue<string>()));
        ((int)job["statuscode"]!).Should().Be(31, job.ToJsonString());
        job["message"]!.GetValue<string>().Should().Contain(SdkFreeMessages.PluginAssembly);
        await NoAssemblyOfTheSolutionAsync(to, built.Assembly, sdk);
    }

    [Fact]
    public async Task Reimported_native_content_runs_without_a_restart()
    {
        var from = SharedOrg;
        var built = await BuildAsync(from);
        var zip = await ExportAsync(from);
        var to = await TargetAsync("none");
        await ImportAsync(to, zip);
        (await StampOfNewAccountAsync(to)).Should().Be("native sol");
        var (content, mvid) = WithNewModuleVersionId(PluginTestHelper.NativePluginBytes);
        LoadedWith(mvid).Should().BeFalse();

        await ImportAsync(to, WithEntry(zip, AssemblyEntry(built.Assembly), content), overwrite: true);

        var row = await JsonAsync(to, HttpMethod.Get, $"pluginassemblies({built.Assembly})?$select=content");
        Convert.FromBase64String(row["content"]!.GetValue<string>()).Should().Equal(content);
        (await StampOfNewAccountAsync(to)).Should().Be("native sol");
        LoadedWith(mvid).Should().BeTrue("the step ran the new content");
    }

    [Fact]
    public async Task Unpacked_native_solution_packs_and_imports()
    {
        var from = SharedOrg;
        await BuildAsync(from);
        var zip = await ExportAsync(from);
        var root = Directory.CreateTempSubdirectory("xrmd-native-solution-").FullName;
        try
        {
            var file = Path.Combine(root, Solution + ".zip");
            await File.WriteAllBytesAsync(file, zip);
            var folder = Path.Combine(root, "src");

            (await RunCliAsync(root, "solution", "unpack", file, "--folder", folder)).Should().Be(0);

            var dll = Directory.EnumerateFiles(Path.Combine(folder, "PluginAssemblies"), "*.dll", SearchOption.AllDirectories).ToList();
            dll.Should().ContainSingle();
            (await File.ReadAllBytesAsync(dll[0])).Should().Equal(PluginTestHelper.NativePluginBytes);
            var packed = Path.Combine(root, "packed.zip");
            (await RunCliAsync(root, "solution", "pack", folder, "--out", packed)).Should().Be(0);
            var to = await TargetAsync("none");
            await ImportAsync(to, await File.ReadAllBytesAsync(packed));
            (await StampOfNewAccountAsync(to)).Should().Be("native sol");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ---- the solution ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Builds <c>xmnativesol</c> in <paramref name="org"/>: the native assembly, its type <c>StampDescription</c> and a step of it
    /// on Create of <c>account</c> at stage 20 with the configuration <c>sol</c>, in a solution of a publisher with the prefix
    /// <c>xm</c>.
    /// </summary>
    private async Task<(Guid Assembly, Guid Type, Guid Step)> BuildAsync(Org org)
    {
        var assembly = await CreateAsync(org, "pluginassemblies", new JsonObject
        {
            ["name"] = NativeName, ["content"] = Convert.ToBase64String(PluginTestHelper.NativePluginBytes), ["sourcetype"] = 0,
            ["isolationmode"] = 2,
        });
        var type = await CreateAsync(org, "plugintypes", new JsonObject
        {
            ["typename"] = StampType, ["name"] = StampType, ["pluginassemblyid@odata.bind"] = $"/pluginassemblies({assembly})",
        });
        var step = await CreateAsync(org, "sdkmessageprocessingsteps", new JsonObject
        {
            ["name"] = "Create:account:20:sol", ["stage"] = 20, ["mode"] = 0, ["rank"] = 1, ["configuration"] = "sol",
            ["sdkmessageid@odata.bind"] = $"/sdkmessages({SdkMessageCatalog.MessageId("Create")})",
            ["sdkmessagefilterid@odata.bind"] = $"/sdkmessagefilters({SdkMessageCatalog.FilterId("Create", "account")})",
            ["plugintypeid@odata.bind"] = $"/plugintypes({type})",
            ["eventhandler_plugintype@odata.bind"] = $"/plugintypes({type})",
        });
        await CreateAsync(org, "solutions", new JsonObject
        {
            ["uniquename"] = Solution, ["friendlyname"] = Solution, ["version"] = "1.0.0.0",
            ["publisherid@odata.bind"] = $"/publishers({await PublisherAsync(org)})",
        });
        await AddComponentAsync(org, assembly, 91);
        await AddComponentAsync(org, step, 92);
        return (assembly, type, step);
    }

    /// <summary>The publisher with the prefix <c>xm</c>: the organization's, or one this class creates (and deletes after).</summary>
    private async Task<Guid> PublisherAsync(Org org)
    {
        var existing = (await JsonAsync(org, HttpMethod.Get, "publishers?$select=publisherid&$filter=customizationprefix eq 'xm'"))["value"]!
            .AsArray();
        if (existing.Count > 0) return Guid.Parse(existing[0]!["publisherid"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        var id = await CreateAsync(org, "publishers", new JsonObject
        {
            ["uniquename"] = Publisher, ["friendlyname"] = Publisher, ["customizationprefix"] = "xm", ["customizationoptionvalueprefix"] = 10181,
        });
        if (org.Shared) _sharedPublishers.Add(id);
        return id;
    }

    private Task AddComponentAsync(Org org, Guid id, int componentType) =>
        ExpectAsync(org, HttpStatusCode.OK, HttpMethod.Post, "AddSolutionComponent", new JsonObject
        {
            ["ComponentId"] = id.ToString("D"), ["ComponentType"] = componentType, ["SolutionUniqueName"] = Solution,
            ["AddRequiredComponents"] = false,
        });

    private async Task<byte[]> ExportAsync(Org org)
    {
        var json = await JsonAsync(org, HttpMethod.Post, "ExportSolution", new JsonObject { ["SolutionName"] = Solution, ["Managed"] = false });
        return Convert.FromBase64String(json["ExportSolutionFile"]!.GetValue<string>());
    }

    private async Task ImportAsync(Org org, byte[] zip, bool overwrite = false)
    {
        await ExpectAsync(org, HttpStatusCode.NoContent, HttpMethod.Post, "ImportSolution", new JsonObject
        {
            ["CustomizationFile"] = Convert.ToBase64String(zip), ["ImportJobId"] = Guid.NewGuid().ToString(),
            ["OverwriteUnmanagedCustomizations"] = overwrite, ["PublishWorkflows"] = false,
        });
    }

    private static string AssemblyEntry(Guid assembly) =>
        $"PluginAssemblies/XrmdTestPluginsNative-{assembly.ToString("D").ToUpperInvariant()}/XrmdTestPluginsNative.dll";

    private async Task<Guid?> SolutionIdAsync(Org org)
    {
        var rows = (await JsonAsync(org, HttpMethod.Get, $"solutions?$select=solutionid&$filter=uniquename eq '{Solution}'"))["value"]!.AsArray();
        return rows.Count == 0 ? null : Guid.Parse(rows[0]!["solutionid"]!.GetValue<string>(), CultureInfo.InvariantCulture);
    }

    /// <summary>Neither assembly of the refused solution, nor the solution, is in <paramref name="org"/>.</summary>
    private async Task NoAssemblyOfTheSolutionAsync(Org org, Guid native, Guid sdk)
    {
        await ExpectAsync(org, HttpStatusCode.NotFound, HttpMethod.Get, $"pluginassemblies({native})?$select=name");
        await ExpectAsync(org, HttpStatusCode.NotFound, HttpMethod.Get, $"pluginassemblies({sdk})?$select=name");
        (await JsonAsync(org, HttpMethod.Get, "pluginassemblies?$select=name"))["value"]!.AsArray().Should().BeEmpty();
        (await SolutionIdAsync(org)).Should().BeNull();
    }

    /// <summary>
    /// Deletes, in <paramref name="org"/>, the solution <c>xmnativesol</c>, every registration, and the publisher this class
    /// created (in an organization of its own, every publisher with the prefix <c>xm</c>).
    /// </summary>
    private async Task CleanAsync(Org org)
    {
        if (await SolutionIdAsync(org) is { } solution)
            await ExpectAsync(org, HttpStatusCode.NoContent, HttpMethod.Delete, $"solutions({solution})");
        if (org.Shared) await PluginTestHelper.ClearAsync(fx);
        else await NativeSolutionApps.ClearAsync(org.App);
        IEnumerable<Guid> publishers = org.Shared
            ? _sharedPublishers.ToList()
            : (await JsonAsync(org, HttpMethod.Get, "publishers?$select=publisherid&$filter=customizationprefix eq 'xm'"))["value"]!.AsArray()
                .Select(p => Guid.Parse(p!["publisherid"]!.GetValue<string>(), CultureInfo.InvariantCulture));
        foreach (var publisher in publishers)
            await ExpectAsync(org, HttpStatusCode.NoContent, HttpMethod.Delete, $"publishers({publisher})");
        if (org.Shared) _sharedPublishers.Clear();
    }

    // ---- the run --------------------------------------------------------------------------------------------------------

    /// <summary>Creates an account in <paramref name="org"/>; its <c>accountnumber</c> (the column <c>StampDescription</c> stamps).</summary>
    private async Task<string?> StampOfNewAccountAsync(Org org)
    {
        var id = await CreateAsync(org, "accounts", new JsonObject { ["name"] = "Native solution " + Guid.NewGuid().ToString("N") });
        return (await JsonAsync(org, HttpMethod.Get, $"accounts({id})?$select=accountnumber"))["accountnumber"]?.GetValue<string>();
    }

    /// <summary>Whether an assembly of module version id <paramref name="mvid"/> is loaded in the process.</summary>
    private static bool LoadedWith(Guid mvid) =>
        AssemblyLoadContext.All.SelectMany(c => c.Assemblies).Any(a => a.ManifestModule.ModuleVersionId == mvid);

    /// <summary>
    /// <paramref name="bytes"/> with another module version id: a different content with the same assembly identity, as a rebuild
    /// of the same project gives; and that id.
    /// </summary>
    private static (byte[] Content, Guid Mvid) WithNewModuleVersionId(byte[] bytes)
    {
        using var pe = new PEReader(new MemoryStream(bytes, writable: false));
        var reader = pe.GetMetadataReader();
        var old = reader.GetGuid(reader.GetModuleDefinition().Mvid).ToByteArray();
        var copy = (byte[])bytes.Clone();
        var at = copy.AsSpan().IndexOf(old);
        at.Should().BeGreaterThanOrEqualTo(0, "the module version id is in the bytes");
        var mvid = Guid.NewGuid();
        mvid.ToByteArray().CopyTo(copy, at);
        return (copy, mvid);
    }

    private static Dictionary<string, byte[]> Entries(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        return archive.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var stream = e.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        });
    }

    /// <summary><paramref name="zip"/> with <c>solution.xml</c> saying managed.</summary>
    private static byte[] Managed(byte[] zip)
    {
        var solution = XDocument.Load(new MemoryStream(Entries(zip)["solution.xml"]));
        var managed = solution.Descendants("Managed").Should().ContainSingle().Subject;
        managed.Value.Should().Be("0");
        managed.Value = "1";
        using var written = new MemoryStream();
        solution.Save(written);
        return WithEntry(zip, "solution.xml", written.ToArray());
    }

    /// <summary><paramref name="zip"/> with the entry <paramref name="name"/> replaced by <paramref name="content"/>.</summary>
    private static byte[] WithEntry(byte[] zip, string name, byte[] content)
    {
        var entries = Entries(zip);
        entries.Should().ContainKey(name);
        entries[name] = content;
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, bytes) in entries)
            {
                using var stream = archive.CreateEntry(path).Open();
                stream.Write(bytes);
            }
        }

        return output.ToArray();
    }

    /// <summary>
    /// Runs the queued job <paramref name="id"/> of <paramref name="org"/> with a worker of its own (the hosts of the tests run
    /// none) until it ends (statecode 3); fails after 30 s. The job's row.
    /// </summary>
    private async Task<JsonNode> RunJobAsync(Org org, Guid id)
    {
        var worker = new AsyncOperationWorker(org.App.Services, org.App.Services.GetRequiredService<AsyncOperationQueue>(),
            Options.Create(new PipelineOptions
            {
                AsyncPollInterval = TimeSpan.FromMilliseconds(100), AsyncRetryDelay = TimeSpan.FromMilliseconds(100), AsyncMaxRetries = 1,
            }));
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var job = await JsonAsync(org, HttpMethod.Get, $"asyncoperations({id})?$select=statecode,statuscode,message");
            if ((int)job["statecode"]! == 3) return job;
            DateTime.UtcNow.Should().BeBefore(deadline, $"the job {id} ends: {job.ToJsonString()}");
            if (!await worker.RunOnceAsync(default)) await Task.Delay(50);
        }
    }

    /// <summary>Runs the command line in process, offline, with a configuration folder under <paramref name="root"/>; its exit code.</summary>
    private async Task<int> RunCliAsync(string root, params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var env = new CliEnvironment(stdout, stderr, new StringReader(""), false, fx.App.Server.CreateHandler(), Path.Combine(root, "config"),
            new NoProcess(), TimeProvider.System);
        var code = await CliApp.RunAsync(args, env);
        output.WriteLine($"xrmd {string.Join(' ', args)} → {code}\n{stdout}{stderr}");
        return code;
    }

    private sealed class NoProcess : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No process may run.");
    }

    // ---- requests -------------------------------------------------------------------------------------------------------

    /// <summary>A POST that must answer 204; the id of the created row.</summary>
    private async Task<Guid> CreateAsync(Org org, string set, JsonObject body)
    {
        var (status, text, location) = await SendAsync(org, HttpMethod.Post, set, body);
        status.Should().Be(HttpStatusCode.NoContent, text);
        location.Should().NotBeNull(text);
        return Guid.Parse(location![(location!.LastIndexOf('(') + 1)..^1], CultureInfo.InvariantCulture);
    }

    /// <summary>A request that must answer 200; its body.</summary>
    private async Task<JsonNode> JsonAsync(Org org, HttpMethod method, string path, JsonObject? body = null)
    {
        var (status, text, _) = await SendAsync(org, method, path, body);
        status.Should().Be(HttpStatusCode.OK, text);
        return JsonNode.Parse(text)!;
    }

    /// <summary>A request that must answer <paramref name="expected"/>.</summary>
    private async Task ExpectAsync(Org org, HttpStatusCode expected, HttpMethod method, string path, JsonObject? body = null)
    {
        var (status, text, _) = await SendAsync(org, method, path, body);
        status.Should().Be(expected, text);
    }

    /// <summary>A Web API request to <paramref name="org"/> as the administrator: the status, the body and the <c>OData-EntityId</c>.</summary>
    private async Task<(HttpStatusCode Status, string Body, string? Location)> SendAsync(Org org, HttpMethod method, string path, JsonObject? body)
    {
        using var request = new HttpRequestMessage(method, Api + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            DevTokenFactory.Create(fx.AdminObjectId, org.Client.BaseAddress!.ToString()));
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await org.Client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(),
            response.Headers.TryGetValues("OData-EntityId", out var location) ? location.Single() : null);
    }
}
