using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using FluentAssertions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Cli.Plugins;
using Xrmd.Schema;
using Xrmd.TestSupport;

namespace Xrmd.Cli.Tests;

/// <summary>
/// Plan 12, B5, and S.2h3b: the published single-file <c>xrmd</c> (no Microsoft SDK in it) runs the commands it covers
/// (among them <c>table</c>, <c>apply</c>, <c>data</c> and <c>dev seed</c>) without the SDK; <c>sdk status</c> reports it missing, and <c>plugin register</c> finds it in the SDK folder once it is installed.
/// </summary>
public sealed class CliWithoutSdkTests : IDisposable
{
    private const string SigningKey = "test-signing-key-0123456789-abcdefghijklmnop";

    private readonly string _root = PublishedApps.NewFolder("cli-run");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public async Task Cli_commands_without_sdk()
    {
        var sdk = Path.Combine(_root, "no-sdk");
        var missing = SdkPackage.MissingMessage(sdk);

        // server init: no SDK needed.
        var init = await RunAsync(sdk, "server", "init", "--accept-sql-server-eula", "--dir", Path.Combine(_root, "install"), "--org", "acme");
        init.Code.Should().Be(0, init.Output);
        init.Output.Should().NotContain(missing);

        // auth login and status: no SDK needed (the profile's server, on the discard port, is unreachable: exit 6).
        var login = await RunAsync(sdk, "auth", "login", "--url", "http://127.0.0.1:9/", "--mode", "dev", "--object-id", Guid.NewGuid().ToString());
        login.Code.Should().Be(0, login.Output);
        var status = await RunAsync(sdk, "auth", "status");
        status.Output.Should().NotContain(missing).And.NotContain("Unexpected error").And.NotContain("   at ");
        status.Code.Should().Be(ExitCodes.Unreachable, status.Output);

        // sdk status: reports the missing SDK by itself.
        var sdkStatus = await RunAsync(sdk, "sdk", "status");
        sdkStatus.Output.Should().Contain(missing).And.NotContain("   at ");
    }

    [Fact]
    public async Task Table_commands_run_without_sdk()
    {
        // The table commands read the column types and write their Web API bodies with xrmverse's own metadata model (S.2h3a,
        // Decision 4): without the Microsoft SDK they work, and every body they send is the one they send with the SDK installed.
        var sdk = Path.Combine(_root, "no-sdk");
        var missing = SdkPackage.MissingMessage(sdk);
        var schema = Path.Combine(_root, "schema.yaml");
        File.WriteAllText(schema, """
            publisher: xv
            tables:
              - name: xv_s
                label: S
                pluralLabel: Ss
                primaryName: { name: xv_name, label: Name }
                columns:
                  - { name: xv_count, type: int, label: Count }
            """);

        using var withoutSdk = new MetadataServer();
        var describe = await TableCommandsAsync(sdk, withoutSdk, schema, (name, run) =>
        {
            run.Code.Should().Be(0, $"{name}: {run.Output}");
            run.Output.Should().NotContain(missing, name);
        });
        describe.Output.Should().Contain("pb_name").And.Contain("string");
        // A state column is no schema type: the describe prints the server's AttributeType for it, with no Microsoft SDK either.
        describe.Output.Should().Contain("statecode").And.Contain("State");

        var installed = await PublishedApps.InstalledSdkAsync();
        using var withSdk = new MetadataServer();
        await TableCommandsAsync(installed, withSdk, schema, (name, run) => run.Code.Should().Be(0, $"{name}: {run.Output}"));

        withoutSdk.Requests.Where(r => r.Method != "GET").Should().NotBeEmpty();
        // Requests records method, path (with the query) and body of each request, no headers. `auth login` sends nothing to the fake
        // server, so the list holds the table commands' requests only. Equal: with the same commands, the run without the SDK sends
        // exactly the requests (the bodies, in the same order) of the run with the SDK installed.
        withoutSdk.Requests.Should().Equal(withSdk.Requests);
    }

    /// <summary>
    /// Runs, against <paramref name="server"/>, <c>table describe</c>, <c>table create</c>, <c>table column add</c> of one column
    /// of each type, a many-to-many <c>table relationship add</c>, <c>table choice add</c> and <c>apply</c>; checks each with
    /// <paramref name="check"/> and returns the describe run.
    /// </summary>
    private async Task<(int Code, string Output)> TableCommandsAsync(string sdkFolder, MetadataServer server, string schema,
        Action<string, (int Code, string Output)> check)
    {
        var login = await RunAsync(sdkFolder, "auth", "login", "--url", server.Url, "--mode", "dev", "--object-id", Guid.NewGuid().ToString());
        login.Code.Should().Be(0, login.Output);

        var describe = await RunAsync(sdkFolder, "table", "describe", "pb_pipe");
        check("table describe", describe);
        var commands = new List<string[]> { new[] { "table", "create", "xv_t", "--label", "T", "--plural-label", "Ts" } };
        foreach (var type in SchemaColumnTypes.Names)
        {
            string[] extra = type switch
            {
                SchemaColumnTypes.Choice or SchemaColumnTypes.Choices => ["--choice", "xv_level"],
                SchemaColumnTypes.Lookup => ["--target", "pb_pipe"],
                SchemaColumnTypes.String or SchemaColumnTypes.Memo => ["--max-length", "200"],
                SchemaColumnTypes.Image => ["--max-size-in-kb", "100", "--can-store-full-image", "--primary"],
                _ => [],
            };
            commands.Add(["table", "column", "add", "xv_t", "xv_" + type, "--type", type, "--label", "C " + type, .. extra]);
        }
        commands.Add(["table", "relationship", "add", "xv_t", "--to", "pb_pipe", "--many-to-many"]);
        commands.Add(["table", "choice", "add", "xv_level", "--label", "Level", "--options", "Low=100000000,High=100000001"]);
        commands.Add(["apply", schema]);
        foreach (var args in commands)
            check(string.Join(' ', args), await RunAsync(sdkFolder, args));
        return describe;
    }

    [Fact]
    public async Task Data_commands_run_without_sdk()
    {
        // The data and dev commands read the column types with xrmverse's own metadata model (S.2h3b, Decision 6): without the
        // Microsoft SDK they work, and they send exactly the requests and write exactly the files they do with the SDK installed.
        var sdk = Path.Combine(_root, "no-sdk");
        var missing = SdkPackage.MissingMessage(sdk);

        using var withoutSdk = new MetadataServer();
        var filesWithoutSdk = await DataCommandsAsync(sdk, withoutSdk, "no-sdk", (name, run) =>
        {
            run.Code.Should().Be(0, $"{name}: {run.Output}");
            run.Output.Should().NotContain(missing, name);
        });

        var installed = await PublishedApps.InstalledSdkAsync();
        using var withSdk = new MetadataServer();
        var filesWithSdk = await DataCommandsAsync(installed, withSdk, "sdk", (name, run) =>
        {
            run.Code.Should().Be(0, $"{name}: {run.Output}");
            run.Output.Should().NotContain(missing, name);
        });

        filesWithoutSdk.Should().Equal(filesWithSdk);
        filesWithoutSdk[0].Should().Contain("pb_name");
        var (readsWithout, createsWithout) = Split(withoutSdk);
        var (readsWith, createsWith) = Split(withSdk);
        createsWithout.Should().NotBeEmpty();
        // Creates are sent in parallel: compared as a sorted list; every other request in the order received.
        readsWithout.Should().Equal(readsWith);
        createsWithout.Should().Equal(createsWith);

        static (List<(string Method, string Path, string Body)> Reads, List<(string Method, string Path, string Body)> Creates) Split(MetadataServer server)
        {
            var requests = server.Requests.ToList();
            return (requests.Where(r => r.Method == "GET").ToList(),
                requests.Where(r => r.Method != "GET")
                    .OrderBy(r => r.Path, StringComparer.Ordinal).ThenBy(r => r.Body, StringComparer.Ordinal).ToList());
        }
    }

    /// <summary>
    /// Runs, against <paramref name="server"/>, <c>data query --odata</c>, <c>data export</c> as CSV and as JSON, <c>data import</c>
    /// of the exported CSV and of <see cref="Rows"/>, and <c>dev seed</c>; checks each with <paramref name="check"/> and returns the
    /// contents of the two exported files.
    /// </summary>
    private async Task<string[]> DataCommandsAsync(string sdkFolder, MetadataServer server, string run,
        Action<string, (int Code, string Output)> check)
    {
        var login = await RunAsync(sdkFolder, "auth", "login", "--url", server.Url, "--mode", "dev", "--object-id", Guid.NewGuid().ToString());
        login.Code.Should().Be(0, login.Output);

        var csv = Path.Combine(_root, run + "-out.csv");
        var json = Path.Combine(_root, run + "-out.json");
        var commands = new List<string[]>
        {
            new[] { "data", "query", "--odata", "pb_pipes" },
            new[] { "data", "export", "pb_pipe", "--format", "csv", "--out", csv },
            new[] { "data", "export", "pb_pipe", "--format", "json", "--out", json },
            new[] { "data", "import", "pb_pipe", "--file", csv, "--format", "csv" },
            new[] { "data", "import", "pb_pipe", "--file", Rows(), "--format", "csv" },
            new[] { "dev", "seed", "pb_pipe", "--count", "3", "--seed", "7" },
        };
        foreach (var args in commands)
            check(string.Join(' ', args), await RunAsync(sdkFolder, args));
        return [File.ReadAllText(csv), File.ReadAllText(json)];
    }

    [Fact]
    public async Task Plugin_register_finds_the_sdk_in_the_sdk_folder()
    {
        var sdk = await PublishedApps.InstalledSdkAsync();
        var app = PublishedApps.NewFolder("cli-app"); // a CLI folder without the SDK, as published
        var plugin = Path.Combine(AppContext.BaseDirectory, "Xrmd.TestPlugins.dll");

        AssemblyInspector.SdkCandidates(app, sdk).Should().Equal(Path.Combine(sdk, "Microsoft.Xrm.Sdk.dll"));
        AssemblyInspector.SdkCandidates(app, Path.Combine(_root, "no-sdk")).Should().BeEmpty();

        var info = AssemblyInspector.Inspect(plugin, withSdk: true, app, sdk);
        info.PluginTypes.Should().Contain(["Xrmd.TestPlugins.DerivedPlugin", "Xrmd.TestPlugins.SetAttributePlugin"]);
        info.PluginTypes.Should().NotContain(["Xrmd.TestPlugins.PluginBase", "Xrmd.TestPlugins.NotAPlugin"]);
    }

    [Fact]
    public void Cli_references_no_sdk_assembly()
    {
        // No CLI command loads a Microsoft SDK assembly (S.2h3b, Decision 6): xrmd.dll references none of them.
        using var stream = File.OpenRead(typeof(CliApp).Assembly.Location);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        var references = reader.AssemblyReferences.Select(h => reader.GetString(reader.GetAssemblyReference(h).Name)).ToList();

        references.Should().Contain("Xrmd.Model");
        references.Should().NotContain(SdkModes.AssemblyNames);
    }

    [Fact]
    public void A_missing_sdk_assembly_is_recognised_through_wrappers()
    {
        var notFound = new FileNotFoundException("Could not load file or assembly.",
            "Microsoft.Xrm.Sdk, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35");

        SdkAssemblyResolver.MissingAssembly(notFound).Should().Be("Microsoft.Xrm.Sdk");
        SdkAssemblyResolver.MissingAssembly(new TypeInitializationException("X", notFound)).Should().Be("Microsoft.Xrm.Sdk");
        SdkAssemblyResolver.MissingAssembly(new System.Reflection.TargetInvocationException(new AggregateException(notFound)))
            .Should().Be("Microsoft.Xrm.Sdk");
        SdkAssemblyResolver.MissingAssembly(new FileLoadException("x", "Microsoft.Crm.Sdk.Proxy, Version=9.0.0.0")).Should().Be("Microsoft.Crm.Sdk.Proxy");
        SdkAssemblyResolver.MissingAssembly(new FileNotFoundException("x", "/opt/sdk/Microsoft.PowerPlatform.Dataverse.Client.dll"))
            .Should().Be("Microsoft.PowerPlatform.Dataverse.Client");
        SdkAssemblyResolver.MissingAssembly(new FileNotFoundException("x", "Newtonsoft.Json, Version=13.0.0.0")).Should().BeNull();
        SdkAssemblyResolver.MissingAssembly(new FileNotFoundException("x", "/data/rows.csv")).Should().BeNull();
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// A Web API that knows one table, <c>pb_pipe</c>, with one text column and a page of two records, and no relationship; any
    /// other GET is an empty collection. A Web API write is answered 204 with an <c>OData-EntityId</c>, the schema apply of the
    /// Admin API with one applied change; every request is recorded.
    /// </summary>
    private sealed class MetadataServer : IDisposable
    {
        private readonly System.Net.HttpListener _listener = new();
        private readonly Task _loop;

        public MetadataServer()
        {
            var port = FreePort();
            Url = $"http://127.0.0.1:{port}/";
            _listener.Prefixes.Add(Url);
            _listener.Start();
            _loop = Task.Run(LoopAsync);
        }

        public string Url { get; }

        /// <summary>Every request: its method, path (with the query) and body, in the order received.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<(string Method, string Path, string Body)> Requests { get; } = new();

        private async Task LoopAsync()
        {
            while (_listener.IsListening)
            {
                System.Net.HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception ex) when (ex is System.Net.HttpListenerException or ObjectDisposedException) { return; }
                var path = Uri.UnescapeDataString(context.Request.Url!.AbsolutePath);
                using (var reader = new StreamReader(context.Request.InputStream, System.Text.Encoding.UTF8))
                    Requests.Enqueue((context.Request.HttpMethod, Uri.UnescapeDataString(context.Request.Url.PathAndQuery), await reader.ReadToEndAsync()));
                if (context.Request.HttpMethod != "GET" && !path.StartsWith("/admin/", StringComparison.Ordinal))
                {
                    // A Web API create or update: 204 with the new definition's id.
                    context.Response.StatusCode = 204;
                    context.Response.Headers["OData-EntityId"] = $"{Url}api/data/v9.2/EntityDefinitions(00000000-0000-0000-0000-000000000001)";
                    context.Response.Close();
                    continue;
                }
                var body = path.StartsWith("/admin/", StringComparison.Ordinal)
                    ? """{"changes":["create table 'xv_s'"],"extras":[],"rejections":[],"applied":true}"""
                    : path.EndsWith("/Attributes", StringComparison.Ordinal)
                    ? """{"value":[{"@odata.type":"#Microsoft.Dynamics.CRM.StringAttributeMetadata","LogicalName":"pb_name","AttributeType":"String","MaxLength":100,"IsValidForCreate":true},{"@odata.type":"#Microsoft.Dynamics.CRM.StateAttributeMetadata","LogicalName":"statecode","AttributeType":"State","IsValidForCreate":true}]}"""
                    : path.EndsWith("/pb_pipes", StringComparison.Ordinal)
                    ? """{"value":[{"pb_pipeid":"00000000-0000-0000-0000-00000000000a","pb_name":"first"},{"pb_pipeid":"00000000-0000-0000-0000-00000000000b","pb_name":"second, with a comma"}]}"""
                    : path.EndsWith("/RelationshipDefinitions", StringComparison.Ordinal)
                    ? """{"value":[]}"""
                    : path.Contains("EntityDefinitions(", StringComparison.Ordinal)
                        ? """{"LogicalName":"pb_pipe","EntitySetName":"pb_pipes","PrimaryIdAttribute":"pb_pipeid","PrimaryNameAttribute":"pb_name","OwnershipType":"UserOwned"}"""
                        : """{"value":[]}""";
                var bytes = System.Text.Encoding.UTF8.GetBytes(body);
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
        }

        private static int FreePort()
        {
            var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            l.Start();
            var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        public void Dispose()
        {
            _listener.Stop();
            _listener.Close();
            try { _loop.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        }
    }

    private string Rows()
    {
        var path = Path.Combine(_root, "rows.csv");
        File.WriteAllText(path, "pb_name\nx\n");
        return path;
    }

    /// <summary>Runs the published single-file <c>xrmd</c> with its own config dir and home, no terminal, and the given SDK folder.</summary>
    private async Task<(int Code, string Output)> RunAsync(string sdkFolder, params string[] args)
    {
        var psi = new ProcessStartInfo(await PublishedApps.SingleFileCliAsync())
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = _root,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        psi.Environment["HOME"] = _root;
        psi.Environment["USERPROFILE"] = _root;
        psi.Environment["XRMD_CONFIG_DIR"] = Path.Combine(_root, "config");
        psi.Environment[SdkFolder.DirectoryVariable] = sdkFolder;
        psi.Environment["XRMD_DEV_SIGNING_KEY"] = SigningKey;

        using var process = Process.Start(psi)!;
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await process.WaitForExitAsync(cts.Token);
        return (process.ExitCode, await stdout + await stderr);
    }
}
