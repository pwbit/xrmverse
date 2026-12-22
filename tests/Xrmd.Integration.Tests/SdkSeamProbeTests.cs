using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Model.Messages;
using Xrmd.Pipeline;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f5a, Task 1: the probes of the core-message predicate (<see cref="IPipelineCore.IsCoreMessage"/>, and until Task 2 its second
/// name <c>AnswersOnModel</c>), of the pipeline's held window (<see cref="CoreHandOff.Held"/>) and of the names the core's SDK boundary
/// (<see cref="SdkCoreSdkBoundary.ExecuteCoreAsync"/>) answers, written on the code before the two names of the predicate merge; Tasks 2
/// to 4 keep them green and the golden unchanged. Each test runs on the shared organization with fixed ids (<see cref="Fixed"/>:
/// boundary cases 1xx, window cases 2xx; the rows of a case's ids are deleted before it). The golden is
/// <c>tests/fixtures/sdk-seam-golden/dispatch.txt</c>, one section per probe (<see cref="AssertSection"/>): each section is written
/// once, never rewritten (see its README); Task 2's <see cref="One_predicate_for_every_name"/> only reads it.
/// </summary>
[Collection("xrmd")]
public sealed class SdkSeamProbeTests(XrmdFixture fx)
{
    private const string Golden = "sdk-seam-golden";
    private const string GoldenFile = "dispatch.txt";
    private const string Account = "account";

    /// <summary>The custom API of the window cases: no plug-in type, no parameters (made once per run, removed in a finally).</summary>
    private const string SeamApi = "xt_f5seamapi";

    private const string NoSuchMessage = "NoSuchMessage";

    /// <summary>The sections of <c>dispatch.txt</c>, in the order the file holds them.</summary>
    private static readonly string[] Sections = ["names", "windows", "boundary"];

    /// <summary>A fixed id: <c>d0d0d0d0-0000-4000-8000-0000000f5{n:D3}</c>: boundary cases 1xx, window cases 2xx.</summary>
    private static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-0000000f5{n:D3}"));

    /// <summary>The random part of the Draft process's name (<see cref="FileMessageProbeTests.DraftWorkflowAsync"/>).</summary>
    private static readonly Regex DraftName = new("f4 draft [0-9a-f]{8}");

    // ---- Review Focus 1 ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 1: every name of <see cref="CoreOperations.CoreMessages"/> and <see cref="CoreOperations.NonPipelineMessages"/>,
    /// three core names in another case, a bulk name, <c>ExecuteWorkflow</c>, <c>Upsert</c>, a custom API name, a name that is no
    /// message and the empty name (<see cref="Names"/>): the host's core and non-pipeline answers (section <c>names</c>).
    /// </summary>
    [Fact]
    public async Task Names_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<IPipelineCore>();
        core.Should().BeOfType<CoreOperations>("the host's core is the only implementation");
        var text = new StringBuilder();
        foreach (var name in Names())
            text.Append(CultureInfo.InvariantCulture, $"{name}: core={core.IsCoreMessage(name)} nonpipeline={core.IsNonPipelineMessage(name)}\n");
        AssertSection("names", text.ToString());
    }

    /// <summary>
    /// Review Focus 1, S.2f5a Task 2 (Decisions 3 and 4): <see cref="IPipelineCore.IsCoreMessage"/> is the one core-message predicate
    /// (<see cref="IPipelineCore"/> has no <c>AnswersOnModel</c>), <c>CoreSdkBoundary.ModelResponse</c> is not public (gone since S.2i2b,
    /// Decision 6), and for every name of <see cref="Names"/> the predicate gives the <c>core=</c> value of section <c>names</c> of
    /// the golden (read, never written).
    /// </summary>
    [Fact]
    public async Task One_predicate_for_every_name()
    {
        typeof(IPipelineCore).GetMethod("AnswersOnModel").Should().BeNull("IsCoreMessage is the one core-message predicate");
        typeof(CoreSdkBoundary).GetMethod("ModelResponse", BindingFlags.Public | BindingFlags.Static).Should().BeNull("ModelResponse is not public");
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<IPipelineCore>();
        var golden = ReadGolden().Should().ContainKey("names").WhoseValue
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => Regex.Match(line, "^(?<name>.*): core=(?<core>True|False) nonpipeline=(?:True|False)$"))
            .ToDictionary(m => m.Success ? m.Groups["name"].Value : throw new InvalidOperationException("unexpected line"),
                m => bool.Parse(m.Groups["core"].Value), StringComparer.Ordinal);
        var names = Names();
        golden.Keys.Should().BeEquivalentTo(names, "the golden holds every name of Review Focus 1");
        foreach (var name in names)
            core.IsCoreMessage(name).Should().Be(golden[name], name);
    }

    /// <summary>
    /// Review Focus 5, S.2f5a Task 3 (Decision 5): the three test seams that saw nothing are gone (the bridged message list, the crossing
    /// count of <c>CoreSdkBridges</c> and the SDK handler seam of <see cref="CoreHandOff"/>), and so are the second name of the
    /// predicate on <see cref="IPipelineCore"/> and the public <c>ModelResponse</c> of <see cref="CoreSdkBoundary"/>: checked by
    /// reflection, and no <c>.cs</c> file under <c>src/</c> (outside <c>bin/</c> and <c>obj/</c>) names any of the four removed names.
    /// </summary>
    [Fact]
    public void Seams_are_gone()
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        typeof(CoreOperations).Assembly.GetType("Xrmd.Core.CoreSdkMessages").Should().BeNull("the bridged list went with S.2f5a");
        // The bridge type is gone: its last member moved to the serializer (S.2i2b, Decision 3).
        var bridges = typeof(Xrmd.Core.CoreOperations).Assembly.GetType("Xrmd.Core.CoreSdkBridges");
        bridges.Should().BeNull("the bridges went with S.2i2b");
        (bridges?.GetMember("CountCrossings", all) ?? []).Should().BeEmpty("the crossing count went with S.2f5a");
        bridges?.GetNestedType("CrossingCount", all).Should().BeNull("the crossing count went with S.2f5a");
        typeof(CoreHandOff).GetMember("HandlerRequest", all).Should().BeEmpty("the SDK handler seam went with S.2f5a");
        typeof(IPipelineCore).GetMember("AnswersOnModel", all).Should().BeEmpty("IsCoreMessage is the one core-message predicate");
        typeof(CoreSdkBoundary).GetMethod("ModelResponse", BindingFlags.Public | BindingFlags.Static).Should().BeNull("ModelResponse is not public");

        string[] removed = ["CountCrossings", "CoreSdkMessages", "HandlerRequest", "AnswersOnModel"];
        var src = Path.Combine(ElasticEdgeProbeTests.RepositoryRoot(), "src");
        var hits = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(src, f).Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj"))
            .SelectMany(f => removed.Where(File.ReadAllText(f).Contains).Select(name => Path.GetRelativePath(src, f) + ": " + name))
            .ToList();
        hits.Should().BeEmpty("no source file names a removed seam");
    }

    /// <summary>
    /// Review Focus 4, S.2f5a Task 4 (Decision 7): the two SDK twins only tests called are gone (the SDK
    /// <c>ElasticRecords.WithSessionTokenAsync</c> on the table's SDK metadata and the SDK
    /// <c>CoreOperations.RetrieveMultipleAsync</c> on a session), checked by reflection; the model
    /// <c>CoreOperations.WithSessionTokenAsync</c> the dispatch runs stays. Nor does <see cref="CoreOperationsSdk"/> hold a
    /// <c>RetrieveMultipleAsync</c> on a session (its receiver aside, a first parameter <see cref="DataSession"/>).
    /// </summary>
    [Fact]
    public void Test_only_twins_are_gone()
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        typeof(Xrmd.Core.Elastic.ElasticRecords).GetMethods(all)
            .Where(m => m.Name == "WithSessionTokenAsync"
                        && m.GetParameters().Any(p => p.ParameterType == typeof(Microsoft.Xrm.Sdk.Metadata.EntityMetadata)))
            .Should().BeEmpty("the SDK WithSessionTokenAsync went with S.2f5a");
        typeof(CoreOperations).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Where(m => m.Name == "RetrieveMultipleAsync" && m.GetParameters() is [{ ParameterType: var first }, ..] && first == typeof(DataSession))
            .Should().BeEmpty("the SDK RetrieveMultipleAsync on a session went with S.2f5a");
        typeof(CoreOperationsSdk).GetMethods(all)
            .Where(m => m.Name == "RetrieveMultipleAsync"
                        && m.GetParameters().SkipWhile(p => p.ParameterType == typeof(CoreOperations)).FirstOrDefault()?.ParameterType == typeof(DataSession))
            .Should().BeEmpty("the SDK RetrieveMultipleAsync on a session is not an extension of the SDK class either");
        typeof(CoreOperations).GetMethod("WithSessionTokenAsync", BindingFlags.NonPublic | BindingFlags.Static, null,
                [typeof(DataSession), typeof(Xrmd.Model.Metadata.TableDefinition), typeof(Guid), typeof(Response), typeof(CancellationToken)], null)
            .Should().NotBeNull("the model WithSessionTokenAsync stays");
    }

    /// <summary>
    /// The names of Review Focus 1, sorted ordinal: every name of <see cref="CoreOperations.CoreMessages"/> and
    /// <see cref="CoreOperations.NonPipelineMessages"/>, three core names in another case, a bulk name, <c>ExecuteWorkflow</c>,
    /// <c>Upsert</c>, a custom API name, a name that is no message and the empty name.
    /// </summary>
    private static List<string> Names()
    {
        string[] extra = ["create", "RETRIEVEMULTIPLE", "initializefileblocksupload", "CreateMultiple", "ExecuteWorkflow", "Upsert",
            SeamApi, NoSuchMessage, ""];
        return CoreOperations.CoreMessages.Concat(CoreOperations.NonPipelineMessages).Concat(extra)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }

    // ---- Review Focus 2 ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 2: through the pipeline as the administrator (<see cref="CoreScenarios.ViaPipelineAsync"/>), which runs open the
    /// held window: the <see cref="CoreHandOff.Held"/> calls of each case, the name of each held request, and the outcome (section
    /// <c>windows</c>). The custom API <see cref="SeamApi"/> is made once and removed in the <c>finally</c>, alone
    /// (<see cref="RemoveSeamApiAsync"/>: the shared organization's views and forms stay); the Draft process and its Default solution
    /// component are removed when the kit is disposed.
    /// </summary>
    [Fact]
    public async Task Windows_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var text = new StringBuilder();
        var accounts = new[] { 201, 202, 203, 204, 205 }.Select(Fixed).ToArray();
        var pipe = Fixed(206);
        foreach (var (id, n) in accounts.Select((id, i) => (id, 201 + i)))
            kit.Name(id, string.Create(CultureInfo.InvariantCulture, $"account {n}"));
        kit.Name(pipe, "pipe 206");
        var publisherExisted = await PublisherIdAsync(kit) is not null;
        try
        {
            await CustomApiTestSolution.CreateAsync(kit.Admin, new TestApi(SeamApi));
            await kit.EnsurePipeAsync();

            await WindowAsync(kit, text, "Create", [accounts[0]], () =>
                new CreateRequest { Target = new Entity(Account, accounts[0]) { ["name"] = "f5 create" } });
            await WindowAsync(kit, text, "create (lower case)", [accounts[1]], () =>
                new OrganizationRequest("create") { Parameters = { ["Target"] = new Entity(Account, accounts[1]) { ["name"] = "f5 create lower" } } });
            await WindowAsync(kit, text, "Upsert (standard table)", [accounts[2]], () =>
                new UpsertRequest { Target = new Entity(Account, accounts[2]) { ["name"] = "f5 upsert" } });
            await WindowAsync(kit, text, "CreateMultiple (standard table)", [accounts[3], accounts[4]], () =>
                new CreateMultipleRequest
                {
                    Targets = new EntityCollection([
                        new Entity(Account, accounts[3]) { ["name"] = "f5 bulk 1" },
                        new Entity(Account, accounts[4]) { ["name"] = "f5 bulk 2" },
                    ]) { EntityName = Account },
                });
            await WindowAsync(kit, text, SeamApi + " (custom API, no plug-in)", [], () => new OrganizationRequest(SeamApi));

            await DeleteRowsAsync(kit, [pipe]);
            await kit.Admin.CreateAsync(new Entity(TestEntities.Pipe, pipe) { ["pb_name"] = "f5 workflow", ["pb_count"] = 3 });
            var workflow = await FileMessageProbeTests.DraftWorkflowAsync(fx, kit,
                new ExecuteWorkflowRequest { EntityId = pipe, WorkflowId = CoreScenarioKit.UnknownId });
            // The Draft's Default solution component (type 29, workflow) goes with it; the kit's cleanup deletes only its row.
            kit.OnCleanup(() => kit.ExecAsync(
                $"DELETE FROM data.solutioncomponent WHERE componenttype = 29 AND objectid = '{workflow.WorkflowId}'"));
            await WindowAsync(kit, text, "ExecuteWorkflow (Draft process)", [], () => workflow);

            await WindowAsync(kit, text, NoSuchMessage, [], () => new OrganizationRequest(NoSuchMessage));
        }
        finally
        {
            try
            {
                await DeleteRowsAsync(kit, [.. accounts, pipe]);
            }
            finally
            {
                await RemoveSeamApiAsync(kit, publisherExisted);
            }
        }
        AssertSection("windows", Normalize(kit, text.ToString()));
    }

    /// <summary>
    /// Removes only what <see cref="CustomApiTestSolution.CreateAsync"/> wrote for <see cref="SeamApi"/>: the <c>customapi</c> row
    /// through the organization service (its Delete also deletes the API's <c>sdkmessage</c> and <c>sdkmessagefilter</c>; it has
    /// no parameter, property or plug-in type), and the publisher <see cref="CustomApiTestSolution.PublisherName"/> when this test
    /// made it; then the custom API registry is invalidated. The shared organization's other rows (views, forms, solutions) stay.
    /// </summary>
    private static async Task RemoveSeamApiAsync(CoreScenarioKit kit, bool publisherExisted)
    {
        var admin = kit.Admin;
        try
        {
            var query = new Microsoft.Xrm.Sdk.Query.QueryExpression("customapi") { ColumnSet = new Microsoft.Xrm.Sdk.Query.ColumnSet(false) };
            query.Criteria.AddCondition("uniquename", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, SeamApi);
            foreach (var api in (await admin.RetrieveMultipleAsync(query)).Entities) await admin.DeleteAsync("customapi", api.Id);
            if (!publisherExisted && await PublisherIdAsync(kit) is { } publisher) await admin.DeleteAsync("publisher", publisher);
        }
        finally
        {
            kit.Services.GetRequiredService<Xrmd.Pipeline.CustomApis.CustomApiRegistry>().Invalidate();
        }
    }

    /// <summary>The id of the publisher <see cref="CustomApiTestSolution.PublisherName"/>, or null when there is none.</summary>
    private static async Task<Guid?> PublisherIdAsync(CoreScenarioKit kit)
    {
        var query = new Microsoft.Xrm.Sdk.Query.QueryExpression("publisher") { ColumnSet = new Microsoft.Xrm.Sdk.Query.ColumnSet(false) };
        query.Criteria.AddCondition("uniquename", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, CustomApiTestSolution.PublisherName);
        return (await kit.Admin.RetrieveMultipleAsync(query)).Entities.Select(e => (Guid?)e.Id).FirstOrDefault();
    }

    /// <summary>
    /// One window case: the rows of <paramref name="ids"/> deleted, then <paramref name="request"/> through the pipeline with
    /// <see cref="CoreHandOff.Held"/> set; the held requests' names and the outcome.
    /// </summary>
    private static async Task WindowAsync(CoreScenarioKit kit, StringBuilder text, string name, Guid[] ids, Func<OrganizationRequest> request)
    {
        await DeleteRowsAsync(kit, ids);
        var held = new List<string?>();
        CoreHandOff.Held.Value = r => held.Add(r.Name);
        (OrganizationResponse? Response, Exception? Fault) outcome;
        try
        {
            outcome = await CoreScenarios.ViaPipelineAsync(kit, request());
        }
        finally
        {
            CoreHandOff.Held.Value = null;
        }
        text.Append(name).Append(": held=[").AppendJoin(", ", held).Append("]\n").Append(Outcome(outcome.Response, outcome.Fault));
    }

    // ---- Review Focus 3 ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 3: what <see cref="SdkCoreSdkBoundary.ExecuteCoreAsync"/> answers for a name, each case in a transaction of its own
    /// rolled back after, with the nested delegate a plug-in's service gets (section <c>boundary</c>). The two <c>NoSuchMessage</c>
    /// cases separate the order of the core's checks: the server-values check first gives an <see cref="InvalidOperationException"/>
    /// for the second, a name check first would give the first's <see cref="NotSupportedException"/> for both.
    /// </summary>
    [Fact]
    public async Task Boundary_names_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var account = Fixed(101);
        kit.Name(account, "account 101");
        var serverValues = new Dictionary<string, object?> { ["createdon"] = new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc) };
        var text = new StringBuilder();
        try
        {
            await BoundaryAsync(kit, text, NoSuchMessage + " (no server values)", [], new OrganizationRequest(NoSuchMessage), null);
            await BoundaryAsync(kit, text, NoSuchMessage + " (server values)", [], new OrganizationRequest(NoSuchMessage), serverValues);
            await BoundaryAsync(kit, text, "create (lower case, account)", [account],
                new OrganizationRequest("create") { Parameters = { ["Target"] = new Entity(Account, account) { ["name"] = "f5 boundary" } } }, null);
            await BoundaryAsync(kit, text, "WhoAmI (answered outside the pipeline)", [], new WhoAmIRequest(), null);
            await BoundaryAsync(kit, text, "ExecuteWorkflow", [],
                new ExecuteWorkflowRequest { EntityId = CoreScenarioKit.UnknownId, WorkflowId = CoreScenarioKit.UnknownId }, null);
        }
        finally
        {
            await DeleteRowsAsync(kit, [account]);
        }
        AssertSection("boundary", Normalize(kit, text.ToString()));
    }

    /// <summary>
    /// One boundary case: the rows of <paramref name="ids"/> deleted, then <paramref name="request"/> through
    /// <see cref="SdkCoreSdkBoundary.ExecuteCoreAsync"/> with the host's <see cref="IPipelineCore"/> in a transaction rolled back after.
    /// </summary>
    private static async Task BoundaryAsync(CoreScenarioKit kit, StringBuilder text, string name, Guid[] ids, OrganizationRequest request,
        IReadOnlyDictionary<string, object?>? serverValues)
    {
        await DeleteRowsAsync(kit, ids);
        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<IPipelineCore>();
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var tx = await conn.BeginTransactionAsync();
        var session = new DataSession(conn, tx);
        OrganizationResponse? response = null;
        Exception? fault = null;
        try
        {
            response = await SdkCoreSdkBoundary.ExecuteCoreAsync(core, request, kit.Caller, session, SdkNested(kit, session), serverValues);
        }
        catch (Exception ex)
        {
            fault = ex;
        }
        finally
        {
            await tx.RollbackAsync();
            session.RolledBack();
            kit.Cache.Invalidate();
        }
        text.Append(name).Append(":\n").Append(Outcome(response, fault));
    }

    /// <summary>The nested delegate a plug-in's call hands the boundary: the request through the pipeline in the same session.</summary>
    private static SdkNestedRequest SdkNested(CoreScenarioKit kit, DataSession session) => async (request, ct) =>
    {
        using var scope = kit.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PipelineExecutor>().ExecuteAsync(request,
            new InvocationContext(kit.Caller, kit.Caller.UserId, 1, null, session, Guid.NewGuid()), ct);
    };

    // ---- shared -----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The outcome of a call, indented: the response's CLR type and <c>ResponseName</c> (<see cref="CoreDump.ValueText"/>), or the
    /// fault's type, error code, HTTP status and message (<see cref="CoreDump.Response"/>).
    /// </summary>
    private static string Outcome(OrganizationResponse? response, Exception? fault)
    {
        var outcome = fault is not null
            ? CoreDump.Response(null, fault)
            : CoreDump.ValueText("Type", response!.GetType().FullName) + CoreDump.ValueText("ResponseName", response.ResponseName);
        return string.Concat(outcome.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => "  " + line + "\n"));
    }

    /// <summary>Ids by role (<see cref="CoreScenarioKit.Normalize"/>) and the Draft process's name without its random part.</summary>
    private static string Normalize(CoreScenarioKit kit, string text) => kit.Normalize(DraftName.Replace(text, "f4 draft {name}"));

    /// <summary>
    /// Deletes the rows of <paramref name="ids"/> (accounts through the service, the <c>pb_pipe</c> row in SQL), so each case starts
    /// from the same state.
    /// </summary>
    private static async Task DeleteRowsAsync(CoreScenarioKit kit, Guid[] ids)
    {
        if (ids.Length == 0) return;
        var list = string.Join(", ", ids.Select(i => "'" + i.ToString("D") + "'"));
        foreach (var id in ids)
            if (await kit.ScalarAsync($"SELECT COUNT(*) FROM data.account WHERE accountid = '{id:D}'") is { } count && Convert.ToInt32(count, CultureInfo.InvariantCulture) > 0)
                await kit.Admin.DeleteAsync(Account, id);
        if (kit.Store.GetTable(TestEntities.Pipe) is not null)
            await kit.ExecAsync($"DELETE FROM data.{TestEntities.Pipe} WHERE {TestEntities.Pipe}id IN ({list})");
        kit.Cache.Invalidate();
    }

    /// <summary>
    /// Compares <paramref name="body"/> with the section <paramref name="section"/> of <c>sdk-seam-golden/dispatch.txt</c> (its header
    /// <c>=== {section} ===</c>, then its lines, a blank line between sections). A missing section is written once, in its place
    /// among <see cref="Sections"/>, and the test fails; an existing section is never rewritten.
    /// </summary>
    private static void AssertSection(string section, string body)
    {
        var path = GoldenPath();
        var existing = File.Exists(path) ? ReadGolden() : [];
        if (existing.TryGetValue(section, out var golden))
        {
            golden.Should().Be(body, "section {0} of {1}", section, GoldenFile);
            return;
        }
        existing[section] = body;
        var text = string.Join("\n", Sections.Where(existing.ContainsKey).Select(s => "=== " + s + " ===\n" + existing[s]));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(text));
        Assert.Fail($"section {section} of golden file {GoldenFile} written, review and commit");
    }

    /// <summary>The path of <c>sdk-seam-golden/dispatch.txt</c>.</summary>
    private static string GoldenPath() => Path.Combine(ElasticEdgeProbeTests.RepositoryRoot(), "tests", "fixtures", Golden, GoldenFile);

    /// <summary>The sections of <c>dispatch.txt</c> by name (read only).</summary>
    private static Dictionary<string, string> ReadGolden() => ReadSections(Encoding.UTF8.GetString(File.ReadAllBytes(GoldenPath())));

    /// <summary>The sections of <paramref name="text"/> by name; the file holds only known sections, in their order.</summary>
    private static Dictionary<string, string> ReadSections(string text)
    {
        var sections = new Dictionary<string, string>(StringComparer.Ordinal);
        var headers = Regex.Matches(text, "^=== (?<name>[a-z]+) ===\n", RegexOptions.Multiline);
        headers.Select(h => h.Groups["name"].Value).Should().Equal(Sections.Where(s => headers.Any(h => h.Groups["name"].Value == s)),
            "the golden holds known sections in their order");
        headers.Should().NotBeEmpty().And.Subject.First().Index.Should().Be(0, "the golden starts with a section header");
        for (var i = 0; i < headers.Count; i++)
        {
            var start = headers[i].Index + headers[i].Length;
            // A blank line separates a section from the next header.
            var end = i + 1 < headers.Count ? headers[i + 1].Index - 1 : text.Length;
            sections[headers[i].Groups["name"].Value] = text[start..end];
        }
        return sections;
    }
}
