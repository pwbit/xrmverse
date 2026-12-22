using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Async;
using Xrmd.Pipeline.Registration;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pins (S.2i3b3b, Decision 9) of the stored <c>asyncoperation.data</c> of a step job and of a query job, of what the worker
/// reads back from it, and of the answers of the ExecuteWorkflow message's argument check, written on the code before the job data and
/// the two SDK helpers move to the chain's edge, into <c>tests/fixtures/async-data-twin/</c>. <c>step-data.txt</c> holds, for an
/// asynchronous post-operation step, the stored <c>data</c> of each job, whole, then what the worker made of it: the job's state, status
/// and message, and the CLR types the step saw. <c>job-data.txt</c> holds the stored <c>data</c> of BulkDetectDuplicates jobs and their
/// runs; <c>helpers.txt</c> the answers of ExecuteWorkflow through the model door with empty and non-empty arguments. Every value is
/// printed with its kind and its invariant text; ids are masked by role, else <c>{idN}</c> in first-seen order; dates and row versions
/// are masked. A missing file is written once and the test fails; an existing file is never rewritten. <c>step-data.txt</c> and
/// <c>job-data.txt</c> hold stored bytes: a difference there is a change of the stored format.
/// </summary>
[Collection("xrmd")]
public sealed class AsyncDataTwinTests(XrmdFixture fx) : IAsyncLifetime
{
    private const string TwinDirectory = "async-data-twin";
    private const string Pipe = TestEntities.Pipe, PipeLog = TestEntities.PipeLog, PipeLog2 = TestEntities.PipeLog2;
    private const string Plugins = "Xrmd.TestPlugins.";
    private const string Api = "new_b3bJobApi";
    private const int PostOperation = 40, Sync = 0, Async = 1;

    private static readonly Regex DatePattern = new(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?");

    /// <summary>A fixed id of this class: <c>00000000-0000-4000-8000-0000b3b0{n:D4}</c>.</summary>
    private static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"00000000-0000-4000-8000-0000b3b0{n:D4}"));

    private static readonly Guid EarlyBoundLoadId = Fixed(90);

    public async Task InitializeAsync()
    {
        await TestEntities.EnsurePipeAsync(fx.App.Services.GetRequiredService<Xrmd.Abstractions.IMetadataStore>());
        await CleanAsync();
    }

    public async Task DisposeAsync() => await CleanAsync();

    private async Task CleanAsync()
    {
        await PluginTestHelper.ClearAsync(fx);
        await TestSql.ExecAsync(fx.ConnectionString, "DELETE FROM data.asyncoperation");
        await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{Pipe} WHERE pb_name LIKE 'b3b %'");
        await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{PipeLog}");
        await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{PipeLog2}");
    }

    private static void AssertTwin(string name, string text) => CoreDump.AssertGolden(name, text, TwinDirectory);

    private static string I(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Text(string? value) => value is null ? "null" : "String " + CoreDump.Quote(value);

    /// <summary>The outcome of a failed call: a fault (status, code, message) or another exception (type, message).</summary>
    private static string Failure(Exception ex) => ex switch
    {
        XrmdFaultException fault => string.Create(CultureInfo.InvariantCulture,
            $"fault {fault.GetType().FullName} {fault.HttpStatus} 0x{fault.ErrorCode:X8} {Text(fault.Message)}"),
        _ => $"exception {ex.GetType().FullName} {Text(ex.Message)}",
    };

    /// <summary>A worker of the test's own (the fixture host's is disabled), failing a job at its first error.</summary>
    private AsyncOperationWorker NewWorker() =>
        new(fx.App.Services, fx.App.Services.GetRequiredService<AsyncOperationQueue>(),
            Options.Create(new PipelineOptions { AsyncPollInterval = TimeSpan.FromMilliseconds(100), AsyncMaxRetries = 0 }));

    /// <summary>Runs every ready job, one at a time, until none is left.</summary>
    private async Task RunJobsAsync()
    {
        var worker = NewWorker();
        while (await worker.RunOnceAsync(default)) { }
    }

    /// <summary>Removes every step, so that the next case registers its own.</summary>
    private async Task ClearStepsAsync()
    {
        await TestSql.ExecAsync(fx.ConnectionString, "DELETE FROM data.sdkmessageprocessingstepimage; DELETE FROM data.sdkmessageprocessingstep");
        fx.App.Services.GetRequiredService<StepRegistry>().Invalidate();
    }

    /// <summary><paramref name="text"/> with its ids masked (<see cref="CoreScenarioKit.Normalize"/>), its dates and row versions masked.</summary>
    private static string Masked(CoreScenarioKit kit, string text)
    {
        text = DatePattern.Replace(text, "{date}");
        return kit.Normalize(text);
    }

    // ==== step-data.txt ===========================================================================================================

    private sealed record StepCase(string Title, Func<OrganizationRequest> Request, params (string Type, string Message, string Entity, int Mode, string Config)[] Steps);

    [Fact]
    public async Task Step_data_is_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        kit.Section = "s";
        var admin = kit.Admin;
        var assembly = await PluginTestHelper.RegisterAssemblyAsync(admin, PluginTestHelper.TestPluginBytes);
        var types = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var type in new[] { "ContextDumpPlugin", "NullElementPlugin", "SharedVariablePlugin", "CreateRecordPlugin" })
            types[type] = await PluginTestHelper.RegisterTypeAsync(admin, assembly, Plugins + type);
        for (var n = 1; n <= 9; n++) kit.Name(Fixed(n), "row" + I(n));
        kit.Name((await CustomApiTestSolution.CreateAsync(admin, new TestApi(Api, AllowedStepType: 2, PluginTypeName: Plugins + "CustomApiEchoPlugin",
            Requests: [("b3b_text", 10, false, null), ("b3b_record", 3, true, Pipe)], Responses: [("b3b_textOut", 10)])))[0], "api");
        fx.App.Services.GetRequiredService<Xrmd.Pipeline.CustomApis.CustomApiRegistry>().Invalidate();
        await admin.CreateAsync(new Entity(Pipe, Fixed(2)) { ["pb_name"] = "b3b early before" });

        StepCase[] cases =
        [
            new("a Create with plain values",
                () => new CreateRequest { Target = new Entity(Pipe, Fixed(1)) { ["pb_name"] = "b3b plain", ["pb_count"] = 7 } },
                ("ContextDumpPlugin", "Create", Pipe, Async, PipeLog2)),
            new("an Update whose Target is an early-bound entity",
                () =>
                {
                    var early = TwinHarness.EarlyBoundPipe(fx, EarlyBoundLoadId, "b3b early");
                    early.Id = Fixed(2);
                    return new UpdateRequest { Target = early };
                },
                ("ContextDumpPlugin", "Update", Pipe, Async, PipeLog2)),
            new("a Create whose Target a synchronous step gave a value outside the model set",
                () => new CreateRequest { Target = new Entity(Pipe, Fixed(3)) { ["pb_name"] = "b3b outside" } },
                ("NullElementPlugin", "Create", Pipe, Sync, "pb_data"), ("ContextDumpPlugin", "Create", Pipe, Async, PipeLog2)),
            new("a Create with a shared variable a synchronous step set",
                () => new CreateRequest { Target = new Entity(Pipe, Fixed(4)) { ["pb_name"] = "b3b shared" } },
                ("SharedVariablePlugin", "Create", Pipe, Sync, "set|b3bkey|b3b value"), ("ContextDumpPlugin", "Create", Pipe, Async, PipeLog2)),
            new("a nested Create (a parent chain)",
                () => new CreateRequest { Target = new Entity(Pipe, Fixed(5)) { ["pb_name"] = "b3b nested" } },
                ("CreateRecordPlugin", "Create", Pipe, Sync, PipeLog), ("ContextDumpPlugin", "Create", PipeLog, Async, PipeLog2)),
            new("a custom API input holding a record with an Int32[] value (outside the model set)",
                () => new OrganizationRequest(Api) { ["b3b_text"] = "b3b array", ["b3b_record"] = new Entity(Pipe) { ["pb_data"] = new[] { 1, 2 } } },
                ("ContextDumpPlugin", Api, "", Async, PipeLog2)),
            new("a custom API input holding a record with a value outside the type allowlist",
                () => new OrganizationRequest(Api) { ["b3b_text"] = "b3b opaque", ["b3b_record"] = new Entity(Pipe) { ["pb_data"] = new Opaque("0paque-b3b") } },
                ("ContextDumpPlugin", Api, "", Async, PipeLog2)),
        ];

        var text = new StringBuilder();
        foreach (var c in cases)
        {
            await ClearStepsAsync();
            await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.asyncoperation; DELETE FROM data.{PipeLog}; DELETE FROM data.{PipeLog2}");
            var rank = 1;
            foreach (var (type, message, entity, mode, config) in c.Steps)
            {
                var step = await PluginTestHelper.RegisterStepAsync(admin, types[type], message, entity.Length == 0 ? null : entity, PostOperation,
                    mode: mode, rank: rank++, config: config);
                kit.Name(step, "step " + type);
            }
            text.Append("=== ").Append(c.Title).Append(" ===\n");
            try
            {
                var answer = await admin.ExecuteAsync(c.Request());
                text.Append("answer: ok ").Append(answer.GetType().FullName).Append('\n');
            }
            catch (Exception ex)
            {
                text.Append("answer: ").Append(Failure(ex)).Append('\n');
            }
            await JobsAsync(kit, text);
        }

        AssertTwin("step-data.txt", Masked(kit, text.ToString()));
    }

    /// <summary>The jobs queued, their stored data, then each run and what its step saw.</summary>
    private async Task JobsAsync(CoreScenarioKit kit, StringBuilder text)
    {
        var jobs = new List<(Guid Id, string Line, string? Data)>();
        await using (var conn = await TestProvider.OpenAsync(fx.ConnectionString))
        await using (var cmd = TestSql.Command(conn,
            "SELECT asyncoperationid, name, operationtype, messagename, primaryentitytype, depth, data FROM data.asyncoperation ORDER BY depth, messagename, primaryentitytype"))
        await using (var rd = await cmd.ExecuteReaderAsync())
            while (await rd.ReadAsync())
                jobs.Add((rd.GetGuid(0), string.Create(CultureInfo.InvariantCulture,
                    $"job {Text(rd.GetString(1))} operationtype {rd.GetInt32(2)} {Text(rd.GetString(3))} {Text(rd.GetString(4))} depth {rd.GetInt32(5)}"),
                    rd.IsDBNull(6) ? null : rd.GetString(6)));
        if (jobs.Count == 0) text.Append("jobs: none\n");
        for (var i = 0; i < jobs.Count; i++)
        {
            kit.Name(jobs[i].Id, "job" + I(i + 1));
            text.Append(jobs[i].Line).Append('\n');
            text.Append("  data: ").Append(jobs[i].Data is null ? "null" : Text(jobs[i].Data)).Append('\n');
        }
        await RunJobsAsync();
        foreach (var job in jobs)
        {
            await using var conn = await TestProvider.OpenAsync(fx.ConnectionString);
            await using var cmd = TestSql.Command(conn, "SELECT statecode, statuscode, message FROM data.asyncoperation WHERE asyncoperationid = @id", ("@id", job.Id));
            await using var rd = await cmd.ExecuteReaderAsync();
            await rd.ReadAsync();
            text.Append(string.Create(CultureInfo.InvariantCulture, $"run {job.Id:D}: {rd.GetInt32(0)}/{rd.GetInt32(1)} message "))
                .Append(rd.IsDBNull(2) ? "null" : Text(rd.GetString(2))).Append('\n');
        }
        await using (var conn = await TestProvider.OpenAsync(fx.ConnectionString))
        await using (var cmd = TestSql.Command(conn, $"SELECT pb_name, pb_data FROM data.{PipeLog2} ORDER BY pb_name"))
        await using (var rd = await cmd.ExecuteReaderAsync())
            while (await rd.ReadAsync())
            {
                text.Append("seen by the step ").Append(Text(rd.GetString(0))).Append(":\n");
                foreach (var line in Seen(rd.GetString(1))) text.Append("  ").Append(line).Append('\n');
            }
    }

    private static readonly Regex Token = new(@" @obj[0-9a-f]+-\d+");

    /// <summary>
    /// The lines of a context dump that say what the step saw: each entry of <c>InputParameters</c> and <c>SharedVariables</c> (with
    /// the attributes of an entity), and the same of the parent context, identity tokens removed.
    /// </summary>
    private static IEnumerable<string> Seen(string dump)
    {
        var path = new List<string>();
        foreach (var raw in dump.Split('\n'))
        {
            var indent = (raw.Length - raw.TrimStart(' ').Length) / 2;
            var line = Token.Replace(raw.Trim(), "");
            var name = line.Split(':')[0];
            while (path.Count > indent) path.RemoveAt(path.Count - 1);
            while (path.Count < indent) path.Add("?");
            path.Add(name);
            var at = string.Join("/", path);
            if (Regex.IsMatch(at, @"^Context/(ParentContext/)*(InputParameters|SharedVariables)/[^/]+(/Attributes/[^/]+)?$")
                || Regex.IsMatch(at, @"^Context/(ParentContext/)*ParentContext$"))
                yield return string.Join("/", path.Skip(1).SkipLast(1).Append(line));
        }
    }

    // ==== job-data.txt ============================================================================================================

    private static BulkDetectDuplicatesRequest BulkRequest(QueryBase query, string jobName) => new()
    {
        Query = query, JobName = jobName, SendEmailNotification = false, ToRecipients = [], CCRecipients = [], TemplateId = Guid.Empty,
    };

    [Fact]
    public async Task Job_data_is_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        kit.Section = "j";
        var dup = await kit.DuplicatesAsync();
        const string Contact = DuplicateDetectionTestKit.Contact;
        var mail = dup.Mail("b3b-jobs");
        var lastName = "b3b-jobs " + dup.Run;
        for (var i = 0; i < 3; i++)
            kit.Name(await kit.Admin.CreateAsync(new Entity(Contact) { ["lastname"] = lastName, [DuplicateDetectionTestKit.Email] = mail }), "dup");
        var rule = await dup.RuleAsync();
        kit.Name(rule, "rule");
        await dup.PublishAndRunAsync(rule);

        QueryExpression ByLastName()
        {
            var query = new QueryExpression(Contact) { ColumnSet = new ColumnSet("lastname") };
            query.Criteria.AddCondition("lastname", ConditionOperator.Equal, lastName);
            return query;
        }
        var managed = new QueryExpression(Contact);
        managed.Criteria.AddCondition("lastname", ConditionOperator.Equal, new BooleanManagedProperty(true));
        var fetch = $"<fetch><entity name='{Contact}'><attribute name='contactid' /><filter><condition attribute='lastname' operator='eq' value='{lastName}' /></filter></entity></fetch>";
        (string Title, bool Door, Func<QueryBase> Query, string? Stored)[] cases =
        [
            ("SDK entry: a QueryExpression with a managed property condition value (the model writer does not carry it)", false, () => managed, null),
            ("model door: the model twin of a QueryExpression", true, ByLastName, null),
            ("model door: the model twin of a QueryByAttribute", true,
                () => new QueryByAttribute(Contact) { ColumnSet = new ColumnSet("lastname"), Attributes = { "lastname" }, Values = { lastName } }, null),
            ("model door: the model twin of a FetchExpression", true, () => new FetchExpression(fetch), null),
            ("SDK entry: a QueryExpression, its stored data then replaced by a payload no reader reads", false, ByLastName, "<QueryBase"),
            ("SDK entry: a QueryExpression, its stored data then replaced by XML that is not a query", false, ByLastName,
                "<RemoteExecutionContext xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns=\"http://schemas.microsoft.com/xrm/2011/Contracts\" />"),
        ];

        var text = new StringBuilder();
        var n = 0;
        foreach (var (title, door, query, stored) in cases)
        {
            text.Append("=== ").Append(title).Append(" ===\n");
            var sdk = BulkRequest(query(), "b3b-jobs " + I(++n));
            Guid job;
            try
            {
                if (door)
                {
                    var answer = await kit.Admin.ExecuteAsync(sdk.ToModel());
                    text.Append("answer: ok ").Append(answer.GetType().FullName).Append(' ').Append(Text(answer.Name)).Append('\n');
                    job = (Guid)answer.Results["JobId"]!;
                }
                else
                {
                    var answer = await kit.Admin.ExecuteAsync(sdk);
                    text.Append("answer: ok ").Append(answer.GetType().FullName).Append(' ').Append(Text(answer.ResponseName)).Append('\n');
                    job = (Guid)answer.Results["JobId"];
                }
            }
            catch (Exception ex)
            {
                text.Append("answer: ").Append(Failure(ex)).Append('\n');
                continue;
            }
            kit.Name(job, "job" + I(n));
            await using (var conn = await TestProvider.OpenAsync(fx.ConnectionString))
            await using (var cmd = TestSql.Command(conn,
                "SELECT name, operationtype, messagename, primaryentitytype, data FROM data.asyncoperation WHERE asyncoperationid = @id", ("@id", job)))
            await using (var rd = await cmd.ExecuteReaderAsync())
            {
                await rd.ReadAsync();
                text.Append(string.Create(CultureInfo.InvariantCulture,
                    $"job {Text(rd.GetString(0))} operationtype {rd.GetInt32(1)} {Text(rd.GetString(2))} {Text(rd.GetString(3))}\n"));
                text.Append("  data: ").Append(rd.IsDBNull(4) ? "null" : Text(rd.GetString(4))).Append('\n');
            }
            if (stored is not null)
            {
                await TestSql.ExecAsync(fx.ConnectionString, "UPDATE data.asyncoperation SET data = @data WHERE asyncoperationid = @id",
                    ("@data", stored), ("@id", job));
                text.Append("  stored instead: ").Append(Text(stored)).Append('\n');
            }
            var worker = NewWorker();
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while ((await dup.JobAsync(job)).State != 3)
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("the job did not complete");
                if (!await worker.RunOnceAsync(default)) await Task.Delay(20);
            }
            var (state, status, message) = await dup.JobAsync(job);
            text.Append(string.Create(CultureInfo.InvariantCulture, $"run: {state}/{status} message ")).Append(message is null ? "null" : Text(message)).Append('\n');
            var written = Convert.ToInt64(await TestSql.ScalarAsync(fx.ConnectionString,
                "SELECT COUNT(*) FROM data.duplicaterecord WHERE asyncoperationid = @id", ("@id", job)), CultureInfo.InvariantCulture);
            text.Append("duplicate records written: ").Append(I(written)).Append('\n');
        }

        AssertTwin("job-data.txt", Masked(kit, text.ToString()).Replace(dup.Run, "{run}", StringComparison.Ordinal));
    }

    // ==== helpers.txt =============================================================================================================

    [Fact]
    public async Task Helpers_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        kit.Section = "h";
        var admin = kit.Admin;
        var name = "b3b on demand";
        var xaml = WorkflowTestHelper.Remove(WorkflowTestHelper.Replace(
            WorkflowTestHelper.Without(WorkflowFixtures.Xaml("realtime-create-update"), "UpdateStep2"),
            "\"Call the new customer\"", "\"b3b task\""), "<mxswa:SetEntityProperty Attribute=\"regardingobjectid\"[^>]*/>");
        var workflow = WorkflowTestHelper.Realtime(name, xaml, "account") with
        {
            Id = Fixed(20), OnDemand = true,
            OwnerId = new Xrmd.Model.Records.RecordReference { LogicalName = "systemuser", Id = kit.Caller.UserId },
        };
        kit.Name(workflow.Id, "workflow");
        var account = Fixed(21);
        kit.Name(account, "account");
        try
        {
            await WorkflowTestHelper.ActivateAsync(fx, admin, workflow);
            await admin.CreateAsync(new Entity("account", account) { ["name"] = "b3b account" });

            (string Title, object? Arguments)[] cases =
            [
                ("an empty InputArgumentCollection, carried as it is in the model request", new InputArgumentCollection()),
                ("a non-empty InputArgumentCollection, carried as it is in the model request", new InputArgumentCollection { ["Text"] = "x" }),
                ("an empty list", new List<object?>()),
                ("a list of one value", new List<object?> { "x" }),
            ];
            var text = new StringBuilder();
            foreach (var (title, arguments) in cases)
            {
                text.Append("=== ExecuteWorkflow through the model door, InputArguments ").Append(title).Append(" ===\n");
                var request = new Xrmd.Model.Messages.Request
                {
                    Name = "ExecuteWorkflow", Parameters = { ["WorkflowId"] = workflow.Id, ["EntityId"] = account, ["InputArguments"] = arguments },
                };
                try
                {
                    var answer = await admin.ExecuteAsync(request);
                    text.Append("answer: ok ").Append(answer.GetType().FullName).Append(' ').Append(Text(answer.Name)).Append('\n');
                    foreach (var (key, value) in answer.Results.OrderBy(r => r.Key, StringComparer.Ordinal))
                        text.Append("  result ").Append(key).Append(": ").Append(value is null ? "null" : value.GetType().Name + " " + value).Append('\n');
                }
                catch (Exception ex)
                {
                    text.Append("answer: ").Append(Failure(ex)).Append('\n');
                }
                text.Append("tasks of the workflow: ").Append(I(Convert.ToInt64(await TestSql.ScalarAsync(fx.ConnectionString,
                    "SELECT COUNT(*) FROM data.task WHERE subject = @s", ("@s", "b3b task")), CultureInfo.InvariantCulture))).Append('\n');
            }

            AssertTwin("helpers.txt", Masked(kit, text.ToString()));
        }
        finally
        {
            await WorkflowTestHelper.ClearAsync(fx);
            await TestSql.ExecAsync(fx.ConnectionString, "DELETE FROM data.task WHERE subject = @s", ("@s", "b3b task"));
            await TestSql.ExecAsync(fx.ConnectionString, "DELETE FROM data.account WHERE accountid = @id", ("@id", account));
        }
    }

    /// <summary>A value that is no data contract (outside the SDK type allowlist).</summary>
    private sealed class Opaque(string value)
    {
        public string Value { get; } = value;

        public override string ToString() => Value;
    }
}
