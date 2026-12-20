using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Workflows.Authoring;
using Xunit.Abstractions;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pins (S.2i3a, Decision 11) of the workflow authoring view of the registered custom workflow activities and of the doctor's
/// plug-in assembly checks, written on the code before those paths reach the plug-in assembly loader through interfaces, into
/// <c>tests/fixtures/sdk-halves-twin/</c>. Every value is printed with its kind; every list is ordered by an ordinal key; ids are
/// masked. A missing file is written once and the test fails; an existing file is never rewritten. These are twin pins of our own
/// members, not goldens of a stored or wire format.
/// </summary>
[Collection("xrmd")]
public sealed class SdkHalvesTwinTests(XrmdFixture fx, CustomActivityHosts hosts, ITestOutputHelper output)
    : IClassFixture<CustomActivityHosts>, IAsyncLifetime
{
    private const string TwinDirectory = "sdk-halves-twin";
    private const string Activities = "Xrmd.TestWorkflowActivities";
    private const string ActivityAssembly = "Xrmd.TestWorkflowActivities, Version=1.0.0.0, Culture=neutral, PublicKeyToken=a15f04ad73430aaf";

    // Fixed ids that sort in the same order on SQL Server (last group first) and on PostgreSQL (byte order).
    private static readonly Guid SecondBuild = Guid.Parse("00000000-0000-4000-8000-00000000a001");
    private static readonly Guid SharedFirst = Guid.Parse("00000000-0000-4000-8000-00000000b001");
    private static readonly Guid SharedSecond = Guid.Parse("00000000-0000-4000-8000-00000000b002");
    private static readonly Guid NotAssembly = Guid.Parse("00000000-0000-4000-8000-00000000b003");

    /// <summary>The probes of pin (a): an activity type and the assembly name a workflow step gives for it.</summary>
    private static readonly (string Type, string Assembly)[] Probes =
    [
        ($"{Activities}.ActivityBase", Activities),
        ($"{Activities}.CreateTaskActivity", Activities),
        ($"{Activities}.CreateTaskActivity", ActivityAssembly),
        ($"{Activities}.CreateTaskActivity", "shOther"),
        ($"{Activities}.DerivedActivity", Activities),
        ($"{Activities}.DescribeContextActivity", Activities),
        ($"{Activities}.EchoTypesActivity", Activities),
        ($"{Activities}.NotAnActivity", Activities),
        ($"{Activities}.ShMissingActivity", Activities),
        ($"{Activities}.ShUnknownActivity", Activities),
        ($"{Activities}.SleepActivity", Activities),
        ($"{Activities}.ThrowActivity", Activities),
    ];

    public Task InitializeAsync() => PluginTestHelper.ClearAsync(fx);

    public Task DisposeAsync() => PluginTestHelper.ClearAsync(fx);

    private static void AssertTwin(string name, string text) => CoreDump.AssertGolden(name, text, TwinDirectory);

    private static string Text(string? value) => value is null ? "null" : $"String \"{value}\"";

    private static string Flag(bool value) => $"Boolean {(value ? "True" : "False")}";

    /// <summary>Adds a <c>plugintype</c> row flagged as a workflow activity with SQL: registration refuses a type the assembly lacks.</summary>
    private static Task FlaggedTypeAsync(string connectionString, Guid assemblyId, string typeName) =>
        TestSql.ExecAsync(connectionString,
            "INSERT INTO data.plugintype (plugintypeid, typename, name, pluginassemblyid, isworkflowactivity) VALUES (@id, @type, @type, @assembly, @flag)",
            ("@id", Guid.NewGuid()), ("@type", typeName), ("@assembly", assemblyId), ("@flag", true));

    /// <summary>Adds a <c>pluginassembly</c> row with SQL (a duplicate name or a content that is no assembly, which registration refuses).</summary>
    private static Task AssemblyRowAsync(string connectionString, Guid id, string name, byte[] content) =>
        TestSql.ExecAsync(connectionString,
            "INSERT INTO data.pluginassembly (pluginassemblyid, name, content) VALUES (@id, @name, @content)",
            ("@id", id), ("@name", name), ("@content", Convert.ToBase64String(content)));

    [Fact]
    public async Task Activity_arguments_are_todays()
    {
        var text = new StringBuilder();

        // (1) This host: the workflow SDK is not installed. The assembly and two of its activities registered through the organization
        // service (the server flags them), a flagged type the assembly lacks added with SQL; the authoring environment of the
        // authoring service, read through IAuthoringEnvironment.
        var svc = TestServices.NewOrganizationService(fx.App.Services, fx.AdminObjectId);
        var assemblyId = await PluginTestHelper.RegisterAssemblyAsync(svc, PluginTestHelper.TestWorkflowActivityBytes, Activities);
        await PluginTestHelper.RegisterTypeAsync(svc, assemblyId, $"{Activities}.CreateTaskActivity");
        await PluginTestHelper.RegisterTypeAsync(svc, assemblyId, $"{Activities}.EchoTypesActivity");
        await FlaggedTypeAsync(fx.ConnectionString, assemblyId, $"{Activities}.ShMissingActivity");

        text.Append("# In-process host, workflow SDK not installed: IAuthoringEnvironment\n");
        await using (var scope = fx.App.Services.CreateAsyncScope())
        await using (var conn = await TestProvider.OpenAsync(fx.ConnectionString))
        {
            var env = await scope.ServiceProvider.GetRequiredService<WorkflowAuthoring>().EnvironmentAsync(
                new DataSession(conn, null), await TestServices.CallerAsync(fx.App.Services, fx.AdminObjectId), default);
            text.Append("WorkflowSdkAvailable: ").Append(Flag(env.WorkflowSdkAvailable)).Append('\n');
            foreach (var (type, assembly) in Probes)
            {
                text.Append($"{type} | {assembly}\n");
                text.Append("  IsWorkflowActivity: ").Append(Flag(env.IsWorkflowActivity(type, assembly))).Append('\n');
                var arguments = env.WorkflowActivityArguments(type, assembly);
                if (arguments is null)
                {
                    text.Append("  arguments: null\n");
                    continue;
                }
                foreach (var argument in arguments.OrderBy(a => a.Name, StringComparer.Ordinal))
                    text.Append($"  {(argument.IsInput ? "input" : "output")} {Text(argument.Name)} {Text(argument.ClrType)}\n");
            }
        }

        // (2) A published host with the workflow SDK, on a database of its own: the test activity assembly imported with its five
        // activity types (CustomActivityHost), then, with SQL, flagged types the loader refuses or the assembly lacks, and a second
        // registration under the same name whose content is the test plug-in assembly, sorting before the first. Each probe is a dry run
        // of a workflow with one custom activity step through POST /authoring/workflows/apply: an unknown input and output make the
        // compiler list the arguments it read; a second dry run gives each listed input the text "shx", so its type decides the errors.
        var host = await hosts.WithSdkAsync(fx, output);
        await FlaggedTypeAsync(host.ConnectionString, CustomActivityHost.AssemblyId, $"{Activities}.ActivityBase");
        await FlaggedTypeAsync(host.ConnectionString, CustomActivityHost.AssemblyId, $"{Activities}.DerivedActivity");
        await FlaggedTypeAsync(host.ConnectionString, CustomActivityHost.AssemblyId, $"{Activities}.NotAnActivity");
        await FlaggedTypeAsync(host.ConnectionString, CustomActivityHost.AssemblyId, $"{Activities}.ShMissingActivity");
        await AssemblyRowAsync(host.ConnectionString, SecondBuild, Activities, PluginTestHelper.TestPluginBytes);
        await FlaggedTypeAsync(host.ConnectionString, SecondBuild, $"{Activities}.DescribeContextActivity");

        text.Append("\n# Published host with the workflow SDK: POST /authoring/workflows/apply?dryRun=true\n");
        using var http = new HttpClient { BaseAddress = new Uri(host.Url), Timeout = TimeSpan.FromMinutes(3) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
        var probe = 0;
        foreach (var (type, assembly) in Probes)
        {
            probe++;
            text.Append($"{type} | {assembly}\n");
            var listed = await ApplyAsync(http, text, "unknown argument", probe, type, assembly, "inputs: { shNoInput: shx }, outputs: { shNoOutput: shOut }");
            if (listed is not { Count: > 0 } inputs) continue;
            await ApplyAsync(http, text, "each input \"shx\"", probe, type, assembly,
                "inputs: { " + string.Join(", ", inputs.Select(i => $"{i}: shx")) + " }");
        }

        AssertTwin("activity-arguments.txt", text.ToString());
    }

    /// <summary>
    /// A dry run of a workflow with one custom activity step through the authoring endpoint, written as its status and errors; returns
    /// the inputs a "has no input" error lists, or null.
    /// </summary>
    private static async Task<List<string>?> ApplyAsync(HttpClient http, StringBuilder text, string what, int probe, string type,
        string assembly, string arguments)
    {
        var yaml = $$"""
            kind: workflow
            name: sh probe {{probe}}
            entity: account
            mode: background
            trigger:
              create: true
            steps:
              - customActivity: { type: "{{type}}", assembly: "{{assembly}}", {{arguments}} }

            """;
        using var response = await http.PostAsync("authoring/workflows/apply?dryRun=true", new StringContent(yaml, Encoding.UTF8, "text/yaml"));
        var body = await response.Content.ReadAsStringAsync();
        text.Append($"  {what}: HTTP {(int)response.StatusCode}\n");
        var json = JsonNode.Parse(body)!.AsObject();
        if (json["errors"] is not JsonArray errors)
        {
            text.Append("    body: ").Append(body).Append('\n');
            return null;
        }
        List<string>? inputs = null;
        foreach (var error in errors)
        {
            var message = error!["message"]!.GetValue<string>();
            var at = error["at"] is JsonObject span ? $"({span["line"]}, {span["column"]})" : "(none)";
            text.Append($"    error {at} {Text(message)}\n");
            if (Regex.Match(message, @"has no input 'shNoInput' \(inputs: (?<names>[^)]*)\)") is { Success: true } match
                && match.Groups["names"].Value != "none")
                inputs = match.Groups["names"].Value.Split(", ").ToList();
        }
        return inputs;
    }

    [Fact]
    public async Task Doctor_assembly_checks_are_todays()
    {
        // The early-bound test plug-in assembly (its references all resolve), the test plug-in assembly (deployed without the
        // dependency it references), the test activity assembly, registered through the organization service; with SQL, a row whose
        // content is not a .NET assembly and two rows sharing a name (written before names were unique, issue #70).
        var svc = TestServices.NewOrganizationService(fx.App.Services, fx.AdminObjectId);
        var ids = new Dictionary<Guid, string>
        {
            [await PluginTestHelper.RegisterAssemblyAsync(svc, PluginTestHelper.EarlyBoundPluginBytes, "shEarlyBound")] = "{shEarlyBound}",
            [await PluginTestHelper.RegisterAssemblyAsync(svc, PluginTestHelper.TestPluginBytes, "shTestPlugins")] = "{shTestPlugins}",
            [await PluginTestHelper.RegisterAssemblyAsync(svc, PluginTestHelper.TestWorkflowActivityBytes, "shActivities")] = "{shActivities}",
            [NotAssembly] = "{shNotAssembly}",
            [SharedFirst] = "{shShared:1}",
            [SharedSecond] = "{shShared:2}",
        };
        await AssemblyRowAsync(fx.ConnectionString, NotAssembly, "shNotAssembly", Encoding.UTF8.GetBytes("sh not an assembly"));
        await AssemblyRowAsync(fx.ConnectionString, SharedFirst, "shShared", PluginTestHelper.EarlyBoundPluginBytes);
        await AssemblyRowAsync(fx.ConnectionString, SharedSecond, "shShared", PluginTestHelper.EarlyBoundPluginBytes);

        var req = new HttpRequestMessage(HttpMethod.Get, "/admin/doctor");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
        using var res = await fx.Client.SendAsync(req);
        var body = await res.Content.ReadAsStringAsync();
        var checks = JsonNode.Parse(body)!["checks"]!.AsArray()
            .Select(c => (Name: c!["name"]!.GetValue<string>(), Status: c["status"]!.GetValue<string>(), Detail: c["detail"]!.GetValue<string>()))
            .Where(c => c.Name == "pluginAssemblies" || c.Name.StartsWith("pluginAssembly:", StringComparison.Ordinal))
            .Select(c => (c.Name, c.Status, Detail: ids.Aggregate(c.Detail, (d, id) => d.Replace(id.Key.ToString(), id.Value, StringComparison.OrdinalIgnoreCase))))
            .OrderBy(c => c.Name, StringComparer.Ordinal).ThenBy(c => c.Status, StringComparer.Ordinal).ThenBy(c => c.Detail, StringComparer.Ordinal)
            .ToList();

        var text = new StringBuilder($"GET /admin/doctor: HTTP {(int)res.StatusCode}\n");
        foreach (var (name, status, detail) in checks)
            text.Append($"{Text(name)} | {Text(status)} | {Text(detail)}\n");
        AssertTwin("doctor-assemblies.txt", text.ToString());
    }
}
