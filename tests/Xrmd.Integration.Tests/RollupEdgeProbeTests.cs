using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Audit;
using Xrmd.Core;
using Xrmd.Core.Duplicates;
using Xrmd.Core.Errors;
using Xrmd.Core.Query;
using Xrmd.Core.Rollups;
using Xrmd.Files;
using Xrmd.Metadata;
using Xrmd.Metadata.Computed;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Async;
using Xrmd.Pipeline.Registration;
using Xrmd.Query.Sql;
using Xrmd.Security;
using Xrmd.Solution;
using ModelRecord = Xrmd.Model.Records.Record;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2e4a, Task 1: the probes of the rollups, written on the code before <c>CalculateRollupField</c>, the rollup calculator, the rollup
/// initial values of a Create and the job stamps move onto the model; Tasks 2 to 5 keep them green and unchanged. Each test runs on an
/// organization of its own (<see cref="CoreScenarioKit.RollupAsync"/>: <c>xrmv_calcorder</c> and the decimal rollup
/// <c>xrmv_ordertotal</c>), with the Currency rollup <c>xrmv_ordermoney</c> (SUM of <c>xrmv_calcorder.xrmv_price</c> of status 2) and
/// the hierarchical Currency rollup <c>xrmv_treebudget</c> (SUM of <c>account.xrmv_budget</c> over <c>account_parent_account</c>), as
/// RollupMessageTests and RollupCalculationTests arrange theirs. The goldens are under <c>tests/fixtures/rollup-edge-golden/</c>:
/// written once, never rewritten.
/// </summary>
[Collection("xrmd")]
public sealed class RollupEdgeProbeTests(XrmdFixture fx)
{
    private const string Golden = "rollup-edge-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Account = "account", Order = "xrmv_calcorder";
    private const string Total = "xrmv_ordertotal", MoneyRollup = "xrmv_ordermoney", Tree = "xrmv_treebudget";
    private const string Elastic = "new_crgelastic";

    /// <summary>The key value of the elastic Target by key (no such row).</summary>
    private static readonly Guid ElasticKey = new("e1a571c0-0000-4000-8000-00000000e1a5");

    private static readonly Regex IsoDate = new(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?");
    private static readonly Regex ETag = new("W/\\\\\"\\d+\\\\\"");
    private static readonly Regex PluginToken = new("@obj[0-9a-f]{8}-[0-9]+");

    // ---- arrangement --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <see cref="CoreScenarioKit.RollupAsync"/> (its account <c>{account}</c> with the orders 100/2, 25.5/2 and 7/1), then the Currency
    /// columns <c>account.xrmv_budget</c> and <c>xrmv_calcorder.xrmv_price</c>, the rollups <c>xrmv_ordermoney</c> and
    /// <c>xrmv_treebudget</c>, the prices 40, 2.5 and 1000 of the three orders, a budget of 20 on the account and a child account
    /// <c>{child}</c> with a budget of 50. Returns the account.
    /// </summary>
    private static async Task<Guid> ArrangeAsync(CoreScenarioKit kit)
    {
        var account = ((EntityReference)(await kit.RollupAsync())["Target"]).Id;
        kit.Name(account, "account");
        var store = (MetadataStore)kit.Store;
        await store.AddAttributeAsync(Account, Named(new MoneyAttributeMetadata { PrecisionSource = 2 }, "xrmv_budget"));
        await store.AddAttributeAsync(Order, Named(new MoneyAttributeMetadata { PrecisionSource = 2 }, "xrmv_price"));
        await store.AddAttributeAsync(Account, Rollup(new MoneyAttributeMetadata { PrecisionSource = 2 }, MoneyRollup,
            Real(Total).Replace("Attribute=\"xrmv_amount\"", "Attribute=\"xrmv_price\"", StringComparison.Ordinal)));
        await store.AddAttributeAsync(Account, Rollup(new MoneyAttributeMetadata { PrecisionSource = 2 }, Tree, Real(Tree)));
        await store.RollupJobNotifications;

        var orders = await kit.Admin.RetrieveMultipleAsync(new QueryExpression(Order)
        {
            ColumnSet = new ColumnSet("xrmv_amount"),
            Criteria = { Conditions = { new ConditionExpression("xrmv_accountid", ConditionOperator.Equal, account) } },
        });
        orders.Entities.Should().HaveCount(3);
        var prices = new Dictionary<decimal, decimal> { [100m] = 40m, [25.5m] = 2.5m, [7m] = 1000m };
        foreach (var order in orders.Entities)
            await kit.Admin.UpdateAsync(new Entity(Order, order.Id) { ["xrmv_price"] = new Money(prices[order.GetAttributeValue<decimal>("xrmv_amount")]) });
        await kit.Admin.UpdateAsync(new Entity(Account, account) { ["xrmv_budget"] = new Money(20m) });
        kit.Name(await kit.Admin.CreateAsync(new Entity(Account)
        {
            ["name"] = "crg child", ["parentaccountid"] = new EntityReference(Account, account), ["xrmv_budget"] = new Money(50m),
        }), "child");
        return account;
    }

    private static string Real(string column) =>
        File.ReadAllText(Path.Combine(System.AppContext.BaseDirectory, "fixtures", "rollup", "real", $"account-{column}.xaml"));

    private static T Named<T>(T a, string name) where T : AttributeMetadata
    {
        a.LogicalName = name;
        a.SchemaName = name;
        a.DisplayName = SystemAttributes.CreateLabel(name, 1033);
        return a;
    }

    private static T Rollup<T>(T a, string name, string xaml) where T : AttributeMetadata
    {
        Named(a, name);
        a.SourceType = RollupColumns.Rollup;
        ComputedColumnRules.SetFormula(a, xaml);
        return a;
    }

    private static CalculateRollupFieldRequest Calculate(Guid account, string field) =>
        new() { Target = new EntityReference(Account, account), FieldName = field };

    // ---- paths --------------------------------------------------------------------------------------------------------------

    private static async Task<(OrganizationResponse? Response, Exception? Fault)> ViaServiceAsync(CoreScenarioKit kit, OrganizationRequest request)
    {
        try
        {
            return (await kit.Admin.ExecuteAsync(request), null);
        }
        catch (Exception ex)
        {
            return (null, Unwrap(ex));
        }
    }

    private static async Task<(OrganizationResponse? Response, Exception? Fault)> ViaPipelineAsync(CoreScenarioKit kit, OrganizationRequest request)
    {
        var (response, fault) = await CoreScenarios.ViaPipelineAsync(kit, request);
        return (response, fault is null ? null : Unwrap(fault));
    }

    /// <summary>
    /// The request through the core's SDK boundary (the plug-in path, <see cref="CoreSdkBoundary.ExecuteCoreAsync"/>, as
    /// <see cref="PipelineCoreSdk"/> calls it) as the administrator, with <paramref name="serverSetValues"/> when given, in a transaction
    /// rolled back after (as <c>MetadataReadProbeTests.ViaBoundaryAsync</c>, whose <c>ExecuteNonPipelineAsync</c> does not answer a core
    /// message such as <c>CalculateRollupField</c>).
    /// </summary>
    private static async Task<(OrganizationResponse? Response, Exception? Fault)> ViaBoundaryAsync(CoreScenarioKit kit, OrganizationRequest request,
        IReadOnlyDictionary<string, object?>? serverSetValues = null)
    {
        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<IPipelineCore>();
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var tx = await conn.BeginTransactionAsync();
        var session = new DataSession(conn, tx);
        try
        {
            return (await core.ExecuteCoreAsync(request, kit.Caller, session, null, serverSetValues, default), null);
        }
        catch (Exception ex)
        {
            return (null, Unwrap(ex));
        }
        finally
        {
            await tx.RollbackAsync();
            session.RolledBack();
            kit.Cache.Invalidate();
        }
    }

    private static Exception Unwrap(Exception ex) => ex is AggregateException { InnerException: { } inner } ? inner : ex;

    private static IEnumerable<(string Name, Func<CoreScenarioKit, OrganizationRequest, Task<(OrganizationResponse? Response, Exception? Fault)>> Run)> Paths() =>
    [
        ("service", ViaServiceAsync),
        ("pipeline", ViaPipelineAsync),
        ("boundary", (kit, request) => ViaBoundaryAsync(kit, request)),
    ];

    // ---- CalculateRollupField: answers --------------------------------------------------------------------------------------

    /// <summary>
    /// <c>xrmv_ordertotal</c> (decimal) and <c>xrmv_ordermoney</c> (Currency) through the organization service, the pipeline, the SDK
    /// boundary and the Web API function: per path, the response's CLR type, its <c>ResponseName</c>, the <c>Entity</c> (columns in
    /// order with their CLR types) and the request after the call; the Web API's status and body. (Review Focus 3: <c>Money</c> for
    /// the Currency value and its <c>_base</c>.)
    /// </summary>
    [Fact]
    public async Task CalculateRollupField_edges_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        var account = await ArrangeAsync(kit);
        var file = new StringBuilder();

        foreach (var field in new[] { Total, MoneyRollup })
        {
            foreach (var (path, run) in Paths())
            {
                var request = Calculate(account, field);
                var (response, fault) = await run(kit, request);
                file.Append("=== ").Append(path).Append(' ').Append(field).Append(" ===\n");
                if (fault is not null) file.Append(CoreDump.Response(null, fault));
                else
                {
                    file.Append("Type: ").Append(response!.GetType().FullName).Append('\n');
                    file.Append("ResponseName: ").Append(response.ResponseName).Append('\n');
                    file.Append("Results: ").Append(string.Join(", ", response.Results.Keys.OrderBy(k => k, StringComparer.Ordinal))).Append('\n');
                    file.Append(CoreDump.ValueText("Entity", response.Results["Entity"]));
                }
                file.Append("--- request after ---\n").Append(CoreDump.RequestText(request));
            }

            using var client = kit.CreateClient();
            var get = new HttpRequestMessage(HttpMethod.Get,
                Api + $"CalculateRollupField(Target=@t,FieldName=@f)?@t={{'@odata.id':'accounts({account})'}}&@f='{field}'");
            get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, client.BaseAddress!.ToString()));
            using var answer = await client.SendAsync(get);
            var body = await answer.Content.ReadAsStringAsync();
            file.Append("=== webapi ").Append(field).Append(" ===\n");
            file.Append("Status: ").Append(((int)answer.StatusCode).ToString(CultureInfo.InvariantCulture)).Append('\n');
            file.Append(WebText(body)).Append('\n');
        }

        CoreDump.AssertGolden("edges.txt", kit.Normalize(file.ToString()), Golden);
    }

    /// <summary>A Web API body with its dates <c>{date}</c> and its etag <c>{etag}</c>.</summary>
    private static string WebText(string body) => ETag.Replace(IsoDate.Replace(body, "{date}"), "{etag}");

    // ---- CalculateRollupField: faults ---------------------------------------------------------------------------------------

    /// <summary>
    /// The faults of <c>CalculateRollupField</c> through the organization service, the pipeline and the SDK boundary, in one line each
    /// with the id of the caller's own <c>Target</c> after the call (Review Focus 2: on an elastic table the id of a Target by key is
    /// filled in place before the "not a rollup" fault; on a standard table the key is refused first); then server values on the
    /// boundary path.
    /// </summary>
    [Fact]
    public async Task CalculateRollupField_faults_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        var account = await ArrangeAsync(kit);
        await kit.EnsureElasticTableAsync();

        var cases = new (string Name, Func<OrganizationRequest> Request)[]
        {
            ("no Target", () => new OrganizationRequest("CalculateRollupField") { ["FieldName"] = Total }),
            ("Target a string", () => new OrganizationRequest("CalculateRollupField") { ["Target"] = "account", ["FieldName"] = Total }),
            ("no FieldName", () => new OrganizationRequest("CalculateRollupField") { ["Target"] = new EntityReference(Account, account) }),
            ("FieldName empty", () => Calculate(account, "")),
            ("table nosuch", () => new CalculateRollupFieldRequest { Target = new EntityReference("nosuch", account), FieldName = Total }),
            ("account by key accountnumber", () => new CalculateRollupFieldRequest
            {
                Target = new EntityReference(Account) { KeyAttributes = { ["accountnumber"] = "crg-1" } }, FieldName = Total,
            }),
            ("elastic by primary-id key", () => new CalculateRollupFieldRequest
            {
                Target = new EntityReference(Elastic) { Id = Guid.Empty, KeyAttributes = { [Elastic + "id"] = ElasticKey } }, FieldName = "name",
            }),
            ("account.name", () => Calculate(account, "name")),
            ("missing row", () => Calculate(CoreScenarioKit.UnknownId, Total)),
        };

        var file = new StringBuilder();
        foreach (var (path, run) in Paths())
            foreach (var (name, build) in cases)
            {
                var request = build();
                var (response, fault) = await run(kit, request);
                file.Append(FaultLine(path, name, request, response, fault));
            }

        var withServerValues = Calculate(account, Total);
        var (serverResponse, serverFault) = await ViaBoundaryAsync(kit, withServerValues, new Dictionary<string, object?> { ["name"] = "crg server" });
        file.Append(FaultLine("boundary", "server values", withServerValues, serverResponse, serverFault));

        CoreDump.AssertGolden("faults.txt", kit.Normalize(file.ToString()), Golden);
    }

    /// <summary><c>{path} {case}: {type}|0x{code:X8}|{status}|{message}|Target.Id={id after}</c> (<c>-</c> where there is none).</summary>
    private static string FaultLine(string path, string name, OrganizationRequest request, OrganizationResponse? response, Exception? fault)
    {
        var target = request.Parameters.TryGetValue("Target", out var t) && t is EntityReference reference ? reference.Id.ToString("D") : "-";
        var outcome = fault switch
        {
            null => "OK " + response!.GetType().Name + "|" + response.ResponseName,
            XrmdFaultException x => string.Create(CultureInfo.InvariantCulture, $"{x.GetType().Name}|0x{x.ErrorCode:X8}|{x.HttpStatus}|{OneLine(x.Message)}"),
            _ => fault.GetType().Name + "|-|-|" + OneLine(fault.Message),
        };
        return $"{path} {name}: {outcome}|Target.Id={target}\n";
    }

    private static string OneLine(string text) => text.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

    // ---- CalculateRollupField: masking and steps ----------------------------------------------------------------------------

    /// <summary>
    /// A writer without a field security profile on the secured <c>xrmv_ordertotal</c> gets the response with the rollup and its
    /// companions present and null (Review Focus 3) → <c>masked.txt</c>; a synchronous post-operation step on
    /// <c>CalculateRollupField</c> with the context dump plug-in sees these <c>InputParameters</c> and <c>OutputParameters</c> →
    /// <c>steps.txt</c>.
    /// </summary>
    [Fact]
    public async Task CalculateRollupField_masking_and_steps_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        var account = await ArrangeAsync(kit);
        await kit.Admin.ExecuteAsync(new UpdateAttributeRequest
        {
            EntityName = Account, Attribute = new DecimalAttributeMetadata { LogicalName = Total, IsSecured = true }, MergeLabels = true,
        });
        var oid = Guid.NewGuid();
        var user = await SecurityTestHelper.CreateUserAsync(kit.ConnectionString, kit.Cache, await SecurityTestHelper.RootBusinessUnitAsync(kit.ConnectionString),
            oid, userName: "crg writer");
        await SecurityTestHelper.AssignRoleAsync(kit.ConnectionString, kit.Cache, user, await SecurityTestHelper.CreateRoleAsync(kit.ConnectionString, kit.Cache,
            "crg writer", ("prvReadAccount", DepthMask.Global), ("prvWriteAccount", DepthMask.Global)));
        kit.Name(user, "writer");

        OrganizationResponse? masked = null;
        Exception? maskedFault = null;
        try
        {
            masked = await TestServices.NewOrganizationService(kit.Services, oid).ExecuteAsync(Calculate(account, Total));
        }
        catch (Exception ex)
        {
            maskedFault = Unwrap(ex);
        }
        CoreDump.AssertGolden("masked.txt", kit.Normalize(CoreDump.Response(masked, maskedFault)), Golden);

        await kit.EnsurePipeAsync();
        var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
        var type = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.ContextDumpPlugin");
        await PluginTestHelper.RegisterStepAsync(kit.Admin, type, "CalculateRollupField", null, 40, config: TestEntities.PipeLog2);
        kit.Services.GetRequiredService<StepRegistry>().Invalidate();

        await kit.Admin.ExecuteAsync(Calculate(account, Total));
        var dump = (await DumpsAsync(kit)).Should().ContainSingle("one post-operation step ran").Which;
        var file = new StringBuilder();
        file.Append("--- dump ").Append(dump.Name).Append(" ---\n");
        file.Append(Block(dump.Data, "InputParameters")).Append(Block(dump.Data, "OutputParameters"));
        CoreDump.AssertGolden("steps.txt", kit.Normalize(Tokens(file.ToString())), Golden);
    }

    /// <summary>The dumps <c>ContextDumpPlugin</c> wrote (name and data without the <c>Seq:</c> line), in the order they were written.</summary>
    private static async Task<List<(string Name, string Data)>> DumpsAsync(CoreScenarioKit kit)
    {
        var dumps = new List<(int Seq, string Name, string Data)>();
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var cmd = TestSql.Command(conn, $"SELECT pb_name, pb_data FROM data.{TestEntities.PipeLog2}");
        await using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync())
        {
            var data = (rd.IsDBNull(1) ? "" : rd.GetString(1)).Replace("\r\n", "\n", StringComparison.Ordinal);
            var eol = data.IndexOf('\n', StringComparison.Ordinal);
            dumps.Add((int.Parse(data[..eol].Replace("Seq: ", "", StringComparison.Ordinal), CultureInfo.InvariantCulture), rd.GetString(0), data[(eol + 1)..]));
        }
        return [.. dumps.OrderBy(d => d.Seq).Select(d => (d.Name, d.Data))];
    }

    /// <summary>The context property <paramref name="name"/> of a dump with its nested lines (the lines up to the next property).</summary>
    private static string Block(string dump, string name)
    {
        var lines = dump.Split('\n');
        var start = Array.FindIndex(lines, l => l.StartsWith("  " + name + ":", StringComparison.Ordinal));
        start.Should().BeGreaterThan(0, $"the dump has {name}");
        var text = new StringBuilder(lines[start]).Append('\n');
        for (var i = start + 1; i < lines.Length && lines[i].StartsWith("    ", StringComparison.Ordinal); i++) text.Append(lines[i]).Append('\n');
        return text.ToString();
    }

    /// <summary>The plug-in's identity tokens numbered <c>@1</c>, <c>@2</c>... in first-seen order (the same instance, the same number).</summary>
    private static string Tokens(string text)
    {
        var tokens = new Dictionary<string, string>();
        return PluginToken.Replace(text, m =>
        {
            if (!tokens.TryGetValue(m.Value, out var n)) tokens[m.Value] = n = "@" + (tokens.Count + 1).ToString(CultureInfo.InvariantCulture);
            return n;
        });
    }

    // ---- Create: the rollup initial values ----------------------------------------------------------------------------------

    /// <summary>
    /// A Create of <c>account</c> that gives values for <c>xrmv_ordertotal</c>, <c>xrmv_ordermoney</c>, <c>xrmv_ordermoney_base</c> and
    /// <c>xrmv_treebudget</c>, in no alphabetical order and between ordinary columns: the caller's <c>Entity</c> after the call
    /// (columns in order), the Target and the post-image a synchronous post-operation step sees (the context dump plug-in writes its
    /// bags by key; a second step, <c>AttributeOrderPlugin</c>, records their columns in enumeration order), and the stored rollup
    /// columns with their <c>_base</c>, <c>_state</c> and <c>_date</c> (Review Focus 1 and 3).
    /// </summary>
    [Fact]
    public async Task Create_with_rollups_is_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        var account = await ArrangeAsync(kit);
        await kit.EnsurePipeAsync();
        var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
        var type = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.ContextDumpPlugin");
        var step = await PluginTestHelper.RegisterStepAsync(kit.Admin, type, "Create", Account, 40, config: TestEntities.PipeLog2);
        await PluginTestHelper.RegisterImageAsync(kit.Admin, step, 1, "post");
        // The context dump writes its bags by key: a second step records the Target's and the post-image's columns in their order.
        var orderType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.AttributeOrderPlugin");
        var orderStep = await PluginTestHelper.RegisterStepAsync(kit.Admin, orderType, "Create", Account, 40, rank: 2, config: TestEntities.PipeLog);
        await PluginTestHelper.RegisterImageAsync(kit.Admin, orderStep, 1, "post");
        kit.Services.GetRequiredService<StepRegistry>().Invalidate();

        var entity = new Entity(Account)
        {
            // Not in alphabetical order, the rollup values between ordinary columns: the order of what is kept shows (Review Focus 1).
            ["telephone1"] = "555-0100", [Tree] = new Money(7m), ["parentaccountid"] = new EntityReference(Account, account),
            [MoneyRollup + "_base"] = new Money(6m), ["name"] = "crg created", [Total] = 999m, ["xrmv_budget"] = new Money(8m),
            [MoneyRollup] = new Money(5m),
        };
        var id = await kit.Admin.CreateAsync(entity);
        kit.Name(id, "created");

        var file = new StringBuilder();
        file.Append("=== caller's Entity after the Create ===\n").Append(CoreDump.ValueText("Entity", entity));
        var dump = (await DumpsAsync(kit)).Should().ContainSingle("one post-operation step ran").Which;
        file.Append("=== post-operation step ").Append(dump.Name).Append(" ===\n");
        file.Append(Tokens(Block(dump.Data, "InputParameters") + Block(dump.Data, "PostEntityImages")));
        file.Append("=== column order the post-operation step sees ===\n");
        await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
        await using (var cmd = TestSql.Command(conn, $"SELECT pb_name, pb_data FROM data.{TestEntities.PipeLog}"))
        await using (var rd = await cmd.ExecuteReaderAsync())
        {
            (await rd.ReadAsync()).Should().BeTrue("the order step ran");
            file.Append("--- ").Append(rd.GetString(0)).Append(" ---\n").Append(rd.GetString(1).Replace("\r\n", "\n", StringComparison.Ordinal)).Append('\n');
            (await rd.ReadAsync()).Should().BeFalse("the order step ran once");
        }
        file.Append("=== stored row ===\n");
        var columns = new[]
        {
            Total, Total + "_state", Total + "_date",
            MoneyRollup, MoneyRollup + "_base", MoneyRollup + "_state", MoneyRollup + "_date",
            Tree, Tree + "_base", Tree + "_state", Tree + "_date",
        };
        await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
        await using (var cmd = TestSql.Command(conn, $"SELECT {string.Join(", ", columns.Select(c => $"[{c}]"))} FROM [data].[account] WHERE accountid = @id"))
        {
            cmd.Parameters.AddWithValue("@id", id);
            await using var rd = await cmd.ExecuteReaderAsync();
            (await rd.ReadAsync()).Should().BeTrue();
            for (var i = 0; i < columns.Length; i++)
            {
                var value = rd.IsDBNull(i) ? null : rd.GetValue(i);
                file.Append(columns[i]).Append(": ").Append(value switch
                {
                    null => "null",
                    DateTime => "DateTime:{date:Utc}",
                    IFormattable f => value.GetType().Name + ":" + f.ToString(null, CultureInfo.InvariantCulture),
                    _ => value.GetType().Name + ":" + value,
                }).Append('\n');
            }
        }

        CoreDump.AssertGolden("create.txt", kit.Normalize(file.ToString()), Golden);
    }

    // ---- the job stamps -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The stamp of every rollup column the store holds (<see cref="RollupJobData.Stamp"/>), then the stored <c>data</c> of every
    /// Calculate Rollup Field (57) and Mass Calculate Rollup Field (58) job (Review Focus 5).
    /// </summary>
    [Fact]
    public async Task Rollup_job_stamps_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await ArrangeAsync(kit);

        var file = new StringBuilder();
        foreach (var table in kit.Store.GetAllEntities())
            foreach (var view in (table.Attributes ?? []).Where(RollupColumns.IsRollup))
                file.Append(table.LogicalName).Append('.').Append(view.LogicalName).Append(": ").Append(RollupJobData.Stamp(view.ToModel())).Append('\n');

        file.Append("--- asyncoperation ---\n");
        await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
        await using (var cmd = TestSql.Command(conn,
                         "SELECT operationtype, name, data FROM data.asyncoperation WHERE operationtype IN (57, 58) ORDER BY operationtype, name"))
        await using (var rd = await cmd.ExecuteReaderAsync())
            while (await rd.ReadAsync())
                file.Append(rd.GetInt32(0).ToString(CultureInfo.InvariantCulture)).Append(' ').Append(rd.IsDBNull(1) ? "null" : rd.GetString(1))
                    .Append(": ").Append(rd.IsDBNull(2) ? "null" : rd.GetString(2)).Append('\n');

        CoreDump.AssertGolden("stamps.txt", kit.Normalize(file.ToString()), Golden);
    }

    // ---- S.2e4a, Task 2: the model entries -------------------------------------------------------------------------------------

    /// <summary>The stamps of <see cref="RollupJobData.Stamp(Xrmd.Model.Metadata.ColumnDefinition)"/> over the model tables are those of <c>stamps.txt</c>.</summary>
    [Fact]
    public async Task Model_stamps_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await ArrangeAsync(kit);

        var file = new StringBuilder();
        foreach (var table in kit.Store.GetAllTables())
            foreach (var column in (table.Attributes ?? []).Where(RollupColumns.IsRollup))
                file.Append(table.LogicalName).Append('.').Append(column.LogicalName).Append(": ").Append(RollupJobData.Stamp(column)).Append('\n');

        var golden = File.ReadAllText(Path.Combine(RepositoryRoot(), "tests", "fixtures", Golden, "stamps.txt"));
        var head = golden[..golden.IndexOf("--- asyncoperation ---\n", StringComparison.Ordinal)];
        file.ToString().Should().Be(head);
    }

    /// <summary>
    /// <see cref="RollupColumnRules.Definition"/> hands the translator the store's cached views (Review Focus 4): the table, its column,
    /// the tables it finds and the one-to-many relationships it finds by SchemaName, in any case.
    /// </summary>
    [Fact]
    public async Task Definition_passes_the_published_views()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await kit.RollupAsync();
        var table = kit.Store.GetTable(Account)!;
        var column = table.Attributes!.Single(a => a.LogicalName == Total);
        var fake = new RecordingRollups();

        var definition = RollupColumnRules.Definition(fake, kit.Store, table, column);

        definition.Should().BeSameAs(RecordingRollups.Answer);
        var entity = kit.Store.GetEntity(Account)!;
        fake.Entity.Should().BeSameAs(entity);
        fake.Attribute.Should().BeSameAs(entity.Attributes.Single(a => a.LogicalName == Total));
        fake.Entities!(Order).Should().BeSameAs(kit.Store.GetEntity(Order));
        fake.Entities!("xrmv_nosuchtable").Should().BeNull();
        var relationship = kit.Store.GetOneToManyRelationships()
            .Single(r => r.ReferencingEntity == Order && r.ReferencedEntity == Account && r.ReferencingAttribute == "xrmv_accountid");
        var name = relationship.SchemaName;
        kit.Store.GetRelationship(name).Should().BeSameAs(relationship);
        fake.Relationships!(name).Should().BeSameAs(relationship);
        fake.Relationships!(name.ToUpperInvariant()).Should().BeSameAs(relationship);
        fake.Relationships!("xrmv_nosuchrelationship").Should().BeNull();
    }

    /// <summary>The rollup jobs, the scheduler and the rollup rules name no SDK type, no SDK view and no <c>GetEntity</c> (Decision 4).</summary>
    [Fact]
    public void Rollup_job_files_are_sdk_free()
    {
        string[] files =
        [
            "src/Xrmd.Core/Rollups/CalculateRollupJob.cs", "src/Xrmd.Core/Rollups/MassCalculateRollupJob.cs",
            "src/Xrmd.Pipeline/Async/RollupJobScheduler.cs", "src/Xrmd.Metadata/Computed/RollupColumns.cs",
            "src/Xrmd.Metadata/Computed/RollupColumnRules.cs",
        ];
        var sdk = new Regex(@"Microsoft\.(Xrm|Crm|PowerPlatform)\b");
        foreach (var file in files)
        {
            var text = File.ReadAllText(Path.Combine(RepositoryRoot(), file));
            sdk.IsMatch(text).Should().BeFalse($"{file} names no SDK namespace");
            text.Should().NotContain("Xrmd.Metadata.Sdk", $"{file} uses no SDK view");
            text.Should().NotContain("GetEntity(", $"{file} reads the model tables");
        }
    }

    // ---- S.2e4a, Task 3: the calculator on the model ----------------------------------------------------------------------------

    /// <summary>
    /// <see cref="RollupCalculator.CalculateOneAsync(RecordReference, string, CancellationToken)"/> answers a <see cref="Record"/> with the
    /// columns of <c>edges.txt</c> in its order: the Currency value and its <c>_base</c> as <see cref="MoneyValue"/>, <c>_date</c> a UTC
    /// <see cref="DateTime"/>, <c>_state</c> an <see cref="int"/> (Review Focus 3).
    /// </summary>
    [Fact]
    public async Task Calculator_answers_records()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        var account = await ArrangeAsync(kit);
        var calculator = kit.Services.GetRequiredService<RollupCalculator>();

        var record = await calculator.CalculateOneAsync(new RecordReference { LogicalName = Account, Id = account }, MoneyRollup, CancellationToken.None);

        record.LogicalName.Should().Be(Account);
        record.Id.Should().Be(account);
        record.Attributes.Keys.Should().Equal(MoneyRollup, MoneyRollup + "_base", MoneyRollup + "_date", MoneyRollup + "_state");
        record[MoneyRollup].Should().BeOfType<MoneyValue>().Which.Value.Should().Be(42.5m);
        record[MoneyRollup + "_base"].Should().BeOfType<MoneyValue>().Which.Value.Should().Be(42.5m);
        record[MoneyRollup + "_date"].Should().BeOfType<DateTime>().Which.Kind.Should().Be(DateTimeKind.Utc);
        record[MoneyRollup + "_state"].Should().BeOfType<int>().Which.Should().Be(1);
    }

    /// <summary>The arrangement of <c>create.txt</c>'s Create, as the model values the core sees.</summary>
    private static ModelRecord CreateRow(Guid account) => new(Account)
    {
        ["telephone1"] = "555-0100", [Tree] = new MoneyValue(7m), ["parentaccountid"] = new RecordReference { LogicalName = Account, Id = account },
        [MoneyRollup + "_base"] = new MoneyValue(6m), ["name"] = "crg created", [Total] = 999m, ["xrmv_budget"] = new MoneyValue(8m),
        [MoneyRollup] = new MoneyValue(5m),
    };

    /// <summary>
    /// <see cref="RollupCalculator.ApplyInitialValues"/> on the model, on the arrangement of <c>create.txt</c>, crosses to the SDK no more
    /// and leaves the row's columns in today's order (Review Focus 1: each removed key's slot taken by the next new one, as the bridge's
    /// SDK row did) with <c>create.txt</c>'s values: the two rollups over related rows at the value of an empty set with state 1 (the
    /// Currency one a <see cref="MoneyValue"/>, its given <c>_base</c> dropped), the hierarchical one removed with state 0; <c>_date</c> now.
    /// </summary>
    [Fact]
    public async Task Initial_values_apply_on_the_model_without_a_crossing()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        var account = await ArrangeAsync(kit);
        var calculator = kit.Services.GetRequiredService<RollupCalculator>();
        var now = new DateTime(2015, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var row = CreateRow(account);

        using (var count = CoreSdkBridges.CountCrossings())
        {
            calculator.ApplyInitialValues(kit.Store.GetTable(Account)!, row, now);
            count.Value.Should().Be(0);
        }

        row.Attributes.Keys.Should().Equal(
            "telephone1", Tree + "_state", "parentaccountid", MoneyRollup + "_state", "name", Total, "xrmv_budget", MoneyRollup,
            Total + "_state", Total + "_date", MoneyRollup + "_date", Tree + "_date");
        row[Total].Should().BeOfType<decimal>().Which.Should().Be(0m);
        row[Total + "_state"].Should().Be(1);
        row[MoneyRollup].Should().Be(new MoneyValue(0m));
        row[MoneyRollup + "_state"].Should().Be(1);
        row[Tree + "_state"].Should().Be(0);
        foreach (var rollup in new[] { Total, MoneyRollup, Tree }) row[rollup + "_date"].Should().Be(now);
        row["xrmv_budget"].Should().Be(new MoneyValue(8m));
    }

    /// <summary>
    /// The initial values skip what has no rollup, without a crossing: the model member on a table without a rollup column leaves the
    /// row as it is; a Create on a table without rollup columns crosses nothing for them; a Create of an account (with rollups) by a core
    /// without a calculator stores no initial value.
    /// </summary>
    [Fact]
    public async Task Initial_values_skip_a_table_without_rollups()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        var account = await ArrangeAsync(kit);
        var calculator = kit.Services.GetRequiredService<RollupCalculator>();

        var table = new TableDefinition
        {
            LogicalName = "new_crbrollup",
            Attributes = [new UniqueIdentifierColumn { LogicalName = "new_crbrollupid" }, new IntegerColumn { LogicalName = "new_total" }],
        };
        var row = new ModelRecord("new_crbrollup") { ["new_total"] = 1 };
        using (var count = CoreSdkBridges.CountCrossings())
        {
            calculator.ApplyInitialValues(table, row, DateTime.UtcNow);
            count.Value.Should().Be(0);
        }
        row.Attributes.Keys.Should().Equal("new_total");
        row["new_total"].Should().Be(1);

        await using var session = await CoreSdkBridgeTests.Session.OpenAsync(kit.ConnectionString);
        await using (var scope = kit.Services.CreateAsyncScope())
        {
            var core = scope.ServiceProvider.GetRequiredService<CoreOperations>();
            using var count = CoreSdkBridges.CountCrossings();
            await core.CreateRecordAsync(session.S, kit.Caller, new ModelRecord(Order) { ["xrmv_amount"] = 3m }, CancellationToken.None);
            count.Value.Should().Be(0);
        }

        var services = kit.Services;
        var withoutCalculator = new CoreOperations(kit.Store,
            new QueryExecutor(new SqlQueryCompiler(kit.Store, TestSql.Dialect), services.GetRequiredService<IDbConnectionFactory>(), kit.Store,
                TimeProvider.System, kit.Cache, services.GetRequiredService<FieldSecurity>(), services.GetRequiredService<ICurrencyCatalog>(),
                services.GetRequiredService<FileColumnService>()),
            new SecurityAdministration(kit.Store, kit.Cache), new SolutionComponentTracker(), services.GetRequiredService<FileColumnService>(),
            services.GetRequiredService<AuditWriter>(), services.GetRequiredService<AuditMessages>(),
            services.GetRequiredService<DuplicateRulePublisher>(), services.GetRequiredService<ICurrencyCatalog>(),
            services.GetRequiredService<AccessMessages>());
        Guid id;
        using (var count = CoreSdkBridges.CountCrossings())
        {
            id = await withoutCalculator.CreateRecordAsync(session.S, kit.Caller, CreateRow(account), CancellationToken.None);
            count.Value.Should().Be(0);
        }
        await using var cmd = TestSql.Command(session.S.Connection, session.S.Transaction,
            $"SELECT [{Total}_state], [{MoneyRollup}_state], [{Tree}_date] FROM [data].[account] WHERE accountid = @id", ("@id", id));
        await using var rd = await cmd.ExecuteReaderAsync();
        (await rd.ReadAsync()).Should().BeTrue();
        rd.IsDBNull(0).Should().BeTrue("no calculator, no initial state");
        rd.IsDBNull(1).Should().BeTrue();
        rd.IsDBNull(2).Should().BeTrue();
    }
    /// <summary>
    /// The initial values of a rollup whose definition cannot be read (a never-stored <c>new_crbrollup</c> whose rollup column has no
    /// formula): the definition faults, <see cref="RollupCalculator.ApplyInitialValues"/> catches it, so the row is still created (ruling
    /// R7) with the value removed, <c>_state</c> 0 (NotCalculated) and <c>_date</c> now, without a crossing (the arrangement of the
    /// removed <c>Bridge_runs_ApplyRollupInitialValues_when_it_applies</c>, S.2e4a final review).
    /// </summary>
    [Fact]
    public async Task Initial_values_of_an_unreadable_definition_leave_the_value_out()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var calculator = kit.Services.GetRequiredService<RollupCalculator>();
        var total = new IntegerColumn { LogicalName = "new_total", SourceType = RollupColumns.Rollup };
        var table = new TableDefinition
        {
            LogicalName = "new_crbrollup",
            Attributes = [new UniqueIdentifierColumn { LogicalName = "new_crbrollupid" }, total],
        };
        var now = new DateTime(2015, 3, 4, 5, 6, 7, DateTimeKind.Utc);

        var read = () => RollupColumnRules.Definition(kit.Services.GetRequiredService<IRollupColumns>(), kit.Store, table, total);
        read.Should().ThrowExactly<XrmdValidationException>()
            .WithMessage("The rollup column 'new_crbrollup.new_total' has no FormulaDefinition."); // the branch catches this one

        var row = new ModelRecord("new_crbrollup") { ["new_total"] = 1 };
        using (var count = CoreSdkBridges.CountCrossings())
        {
            calculator.ApplyInitialValues(table, row, now);
            count.Value.Should().Be(0);
        }
        row.Attributes.Keys.Should().Equal("new_total" + RollupColumns.StateSuffix, "new_total" + RollupColumns.DateSuffix);
        row["new_total" + RollupColumns.StateSuffix].Should().Be(0); // not calculated
        row["new_total" + RollupColumns.DateSuffix].Should().Be(now);
    }


    /// <summary>The rollup calculator names no SDK type and no SDK view (Decision 5).</summary>
    [Fact]
    public void Calculator_file_is_sdk_free()
    {
        var text = File.ReadAllText(Path.Combine(RepositoryRoot(), "src/Xrmd.Core/Rollups/RollupCalculator.cs"));
        new Regex(@"Microsoft\.(Xrm|Crm|PowerPlatform)\b").IsMatch(text).Should().BeFalse("the calculator names no SDK namespace");
        text.Should().NotContain("Xrmd.Metadata.Sdk", "the calculator uses no SDK view");
        text.Should().NotContain("GetEntity(", "the calculator reads the model tables");
        text.Should().NotContain("SdkView", "the calculator uses no SDK view");
    }

    // ---- S.2e4a, Task 4: CalculateRollupField leaves the bridge ----------------------------------------------------------------

    /// <summary>
    /// Decision 6: <c>CalculateRollupField</c> is no longer bridged (the bridge kept 19 names; 15 since S.2e4b moved the four duplicate
    /// messages, 13 since S.2e4c2 moved the two mail messages, 12 since S.2e4d2 moved ExecuteCosmosSqlQuery and 11 since it moved
    /// the elastic Upsert, then 6 since S.2f2 moved the five audit messages; 0 since S.2f4), the core's SDK boundary pairs its model
    /// response with today's <see cref="CalculateRollupFieldResponse"/>, and through the pipeline it reaches the core as a model request
    /// whose <c>Target</c> is a <see cref="RecordReference"/>, answered there: the SDK handler seam (<see cref="CoreHandOff.HandlerRequest"/>)
    /// never fires.
    /// </summary>
    [Fact]
    public async Task CalculateRollupField_left_the_bridge()
    {
        CoreSdkMessages.Bridged.Should().BeEmpty();
        CoreSdkMessages.Bridged.Should().NotContain("CalculateRollupField");
        var typed = CoreResponses.Typed("CalculateRollupField");
        typed.Should().BeOfType<CalculateRollupFieldResponse>();
        typed.ResponseName.Should().Be("CalculateRollupField");

        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        var account = await ArrangeAsync(kit);
        var entered = new List<Xrmd.Model.Messages.Request>();
        var handled = new List<string?>();
        CoreOperations.MessageRequest.Value = entered.Add;
        CoreHandOff.HandlerRequest.Value = r => handled.Add(r.RequestName);
        try
        {
            var (response, fault) = await ViaPipelineAsync(kit, Calculate(account, Total));
            fault.Should().BeNull();
            response.Should().BeOfType<CalculateRollupFieldResponse>().Which.ResponseName.Should().Be("CalculateRollupField");
            var request = entered.Where(r => r.Name == "CalculateRollupField").Should().ContainSingle().Subject;
            var target = request.Parameters["Target"].Should().BeOfType<RecordReference>().Subject;
            target.LogicalName.Should().Be(Account);
            target.Id.Should().Be(account);
            handled.Should().BeEmpty("CalculateRollupField never reaches an SDK handler");
        }
        finally
        {
            CoreOperations.MessageRequest.Value = null;
            CoreHandOff.HandlerRequest.Value = null;
        }
    }

    /// <summary>
    /// Review Focus 2 after the move: the elastic Target by key of <c>faults.txt</c> ("elastic by primary-id key") gives, on each path,
    /// exactly its <c>faults.txt</c> line, the id of the caller's own <see cref="EntityReference"/> included: the organization service
    /// fills it before the security check (404); the pipeline's security check refuses the row by its empty id before the core (404,
    /// not filled, as today); the SDK boundary fills it in place (the core's model Target, kept in step by <c>KeepCallerTarget</c>)
    /// before the "not a rollup" fault, with no bridge crossing (S.2e4d1: the elastic reference is normalised on the model). On
    /// <c>account</c> without keys nothing crosses.
    /// </summary>
    [Fact]
    public async Task Target_by_key_is_filled_in_place_after_the_move()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        var account = await ArrangeAsync(kit);
        await kit.EnsureElasticTableAsync();
        var golden = File.ReadAllText(Path.Combine(RepositoryRoot(), "tests", "fixtures", Golden, "faults.txt")).Split('\n');
        const string Case = "elastic by primary-id key";
        string Expected(string path) =>
            golden.Single(l => l.StartsWith($"{path} {Case}: ", StringComparison.Ordinal))
                .Replace("{id1}", ElasticKey.ToString("D"), StringComparison.Ordinal)
                .Replace("{empty}", Guid.Empty.ToString("D"), StringComparison.Ordinal) + "\n";
        CalculateRollupFieldRequest ByKey() => new()
        {
            Target = new EntityReference(Elastic) { Id = Guid.Empty, KeyAttributes = { [Elastic + "id"] = ElasticKey } }, FieldName = "name",
        };

        foreach (var (path, run) in Paths())
        {
            var request = ByKey();
            using var count = CoreSdkBridges.CountCrossings();
            var (response, fault) = await run(kit, request);
            FaultLine(path, Case, request, response, fault).Should().Be(Expected(path), path);
            if (path == "boundary")
            {
                request.Target.Id.Should().Be(ElasticKey, "the boundary fills the caller's Target in place");
                count.Value.Should().Be(0, "the elastic reference is normalised on the model");
            }
        }

        using (var count = CoreSdkBridges.CountCrossings())
        {
            var (response, fault) = await ViaBoundaryAsync(kit, Calculate(account, Total));
            fault.Should().BeNull();
            response.Should().BeOfType<CalculateRollupFieldResponse>();
            count.Value.Should().Be(0, "a standard table without key attributes converts nothing");
        }
    }

    /// <summary>
    /// A core without the rollup calculator (as <see cref="TestServices"/> builds one, <c>rollups: null</c>) answers today's 500
    /// <see cref="ErrorCodes.Unexpected"/>, after the <c>Target</c>, <c>FieldName</c> and table checks, which still come first.
    /// </summary>
    [Fact]
    public async Task Calculator_absent_is_todays_500()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        var account = await ArrangeAsync(kit);
        var services = kit.Services;
        var core = new CoreOperations(kit.Store,
            new QueryExecutor(new SqlQueryCompiler(kit.Store, TestSql.Dialect), services.GetRequiredService<IDbConnectionFactory>(), kit.Store,
                TimeProvider.System, kit.Cache, services.GetRequiredService<FieldSecurity>(), services.GetRequiredService<ICurrencyCatalog>(),
                services.GetRequiredService<FileColumnService>()),
            new SecurityAdministration(kit.Store, kit.Cache), new SolutionComponentTracker(), services.GetRequiredService<FileColumnService>(),
            services.GetRequiredService<AuditWriter>(), services.GetRequiredService<AuditMessages>(),
            services.GetRequiredService<DuplicateRulePublisher>(), services.GetRequiredService<ICurrencyCatalog>(),
            services.GetRequiredService<AccessMessages>(), logger: null, writes: null, rollups: null);
        await using var session = await CoreSdkBridgeTests.Session.OpenAsync(kit.ConnectionString);

        async Task<XrmdFaultException> FaultAsync(string table, string? field)
        {
            var request = new Xrmd.Model.Messages.Request
            {
                Name = "CalculateRollupField", Parameters = { ["Target"] = new RecordReference { LogicalName = table, Id = account } },
            };
            if (field is not null) request.Parameters["FieldName"] = field;
            var act = () => core.ExecuteCoreAsync(request, new CoreCall(kit.Caller, session.S), CancellationToken.None);
            return (await act.Should().ThrowAsync<XrmdFaultException>()).Which;
        }

        var noField = await FaultAsync(Account, null);
        (noField.HttpStatus, noField.Message).Should().Be((400, "Required parameter 'FieldName' of request 'CalculateRollupField' is missing."));
        var noTable = await FaultAsync("nosuch", Total);
        (noTable.HttpStatus, noTable.Message).Should().Be(
            (400, "The entity with a name = 'nosuch' with namemapping = 'Logical' was not found in the MetadataCache."));
        var absent = await FaultAsync(Account, Total);
        (absent.ErrorCode, absent.HttpStatus, absent.Message).Should().Be(
            (ErrorCodes.Unexpected, 500, "CalculateRollupField is not available: the rollup calculator is not configured."));
    }

    /// <summary>The model body of <c>CalculateRollupField</c> names no SDK type and no SDK view (Decision 6).</summary>
    [Fact]
    public void Rollup_message_file_is_sdk_free()
    {
        var text = File.ReadAllText(Path.Combine(RepositoryRoot(), "src/Xrmd.Core/CoreOperations.Rollups.cs"));
        new Regex(@"Microsoft\.(Xrm|Crm|PowerPlatform)\b").IsMatch(text).Should().BeFalse("the rollup message names no SDK namespace");
        text.Should().NotContain("Xrmd.Metadata.Sdk", "the rollup message uses no SDK view");
        text.Should().NotContain("SdkView", "the rollup message uses no SDK view");
        text.Should().NotContain("GetEntity(", "the rollup message reads the model tables");
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }

    /// <summary>A translator that records what it is given and answers a fixed definition.</summary>
    private sealed class RecordingRollups : IRollupColumns
    {
        public static readonly RollupDefinition Answer = new(RollupAggregate.Count, "xrmv_amount", null, null, null, []);

        public EntityMetadata? Entity { get; private set; }
        public AttributeMetadata? Attribute { get; private set; }
        public Func<string, EntityMetadata?>? Entities { get; private set; }
        public Func<string, OneToManyRelationshipMetadata?>? Relationships { get; private set; }

        public RollupDefinition Translate(EntityMetadata entity, AttributeMetadata attribute, Func<string, EntityMetadata?> entities,
            Func<string, OneToManyRelationshipMetadata?> relationships)
        {
            (Entity, Attribute, Entities, Relationships) = (entity, attribute, entities, relationships);
            return Answer;
        }
    }
}
