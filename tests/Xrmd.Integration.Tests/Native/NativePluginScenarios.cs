using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Async;
using Xrmd.Pipeline.Native;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Security;
using Xrmd.TestSupport;
using Xunit.Abstractions;

namespace Xrmd.Integration.Tests.Native;

/// <summary>
/// Native plug-ins (<c>Xrmd.TestPlugins.Native</c>) registered through the Web API run on the steps of an organization (S.4a,
/// Decisions 9 and 10): stages 10, 20 and 40, their errors, their context, images and configuration, and their trace. Each kind of
/// organization runs every fact (<see cref="NativePluginMicrosoftSdkTests"/>, <see cref="NativePluginXrmverseSdkTests"/>). Every test
/// starts and ends with no registration and the organization's trace setting all (2), restored at the end.
/// </summary>
public abstract class NativePluginScenarios(XrmdFixture fx, ITestOutputHelper output) : IAsyncLifetime
{
    protected const string Ns = "Xrmd.TestPlugins.Native.";
    private const string Api = "api/data/v9.2/";

    /// <summary>The bound function that answers the kind of a plug-in assembly (S.4c, Decision 5).</summary>
    protected const string KindFunction = "Microsoft.Dynamics.CRM.xrmverse_RetrievePluginAssemblyKind";

    private Guid _organizationId;
    private int? _traceSetting;

    protected XrmdFixture Fx { get; } = fx;

    /// <summary>The output of the running test.</summary>
    protected ITestOutputHelper Output { get; } = output;

    /// <summary>The host of the organization the facts run in.</summary>
    protected abstract Task<WebApplicationFactory<Program>> AppAsync();

    /// <summary>The client of <see cref="AppAsync"/>.</summary>
    protected abstract Task<HttpClient> ClientAsync();

    /// <summary>Deletes the registrations of the organization and invalidates its registries.</summary>
    protected abstract Task ClearAsync();

    public async Task InitializeAsync()
    {
        await ClearAsync();
        var org = (await GetAsync("organizations?$select=organizationid,plugintracelogsetting"))["value"]![0]!;
        _organizationId = Guid.Parse(org["organizationid"]!.GetValue<string>());
        _traceSetting = org["plugintracelogsetting"]?.GetValue<int>();
        await ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Patch, $"organizations({_organizationId})",
            new JsonObject { ["plugintracelogsetting"] = 2 });
    }

    public async Task DisposeAsync()
    {
        await ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Patch, $"organizations({_organizationId})",
            new JsonObject { ["plugintracelogsetting"] = _traceSetting ?? 0 });
        await ClearAsync();
    }

    [Fact]
    public async Task Pre_operation_change_reaches_the_row()
    {
        await StepAsync("StampDescription", "Create", "account", 20, config: "pre");

        var id = await CreateAccountAsync("Pre operation");

        (await StampAsync(id)).Should().Be("native pre");
    }

    [Fact]
    public async Task Pre_validation_change_reaches_the_row()
    {
        await StepAsync("StampDescription", "Create", "account", 10, config: "val");

        var id = await CreateAccountAsync("Pre validation");

        (await StampAsync(id)).Should().Be("native val");
    }

    [Fact]
    public async Task Plugin_exception_is_400_with_its_message()
    {
        await StepAsync("Refuses", "Create", "account", 20, config: "no");
        var name = "Refused " + Guid.NewGuid().ToString("N");

        var (status, body, _) = await SendAsync(HttpMethod.Post, "accounts", new JsonObject { ["name"] = name });

        status.Should().Be(HttpStatusCode.BadRequest, body);
        var error = JsonNode.Parse(body)!["error"]!;
        error["code"]!.GetValue<string>().Should().Be("0x80040265");
        error["message"]!.GetValue<string>().Should().Be("refused: no");
        (await AccountsNamedAsync(name)).Should().BeEmpty();
    }

    [Fact]
    public async Task Other_exception_is_500_and_rolls_back()
    {
        var step = await StepAsync("Crashes", "Create", "account", 40);
        var name = "Crashes " + Guid.NewGuid().ToString("N");

        var (status, body, _) = await SendAsync(HttpMethod.Post, "accounts", new JsonObject { ["name"] = name });

        status.Should().Be(HttpStatusCode.InternalServerError, body);
        var error = JsonNode.Parse(body)!["error"]!;
        error["code"]!.GetValue<string>().Should().Be("0x80040224");
        error["message"]!.GetValue<string>().Should().StartWith(
            "Unexpected exception from plug-in (ExecuteAsync): Xrmd.TestPlugins.Native.Crashes: System.InvalidOperationException: native crash");
        (await AccountsNamedAsync(name)).Should().BeEmpty();
        var traces = await TracesAsync(step);
        traces.Should().ContainSingle();
        traces[0].TypeName.Should().Be(Ns + "Crashes");
        traces[0].Exception.Should().Contain("System.InvalidOperationException: native crash");
    }

    [Fact]
    public async Task Context_images_and_configuration_reach_the_plugin()
    {
        var step = await StepAsync("LogsContext", "Update", "account", 40, config: "u", filteringAttributes: "name");
        await ImageAsync(step, 0, "pre", "name");
        await ImageAsync(step, 1, "post", "name");
        var id = await CreateAccountAsync("old");
        var user = await WhoAmIAsync();

        await ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Patch, $"accounts({id})", new JsonObject { ["name"] = "new" });

        var traces = await TracesAsync(step);
        traces.Should().ContainSingle();
        traces[0].Message!.Split('\n').Should().Equal(
            "message:Update", "stage:40", "async:False", "depth:1", "user:" + user, "config:u|", "pre:old", "post:new");

        await ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Patch, $"accounts({id})", new JsonObject { ["telephone1"] = "other" });
        (await TracesAsync(step)).Should().ContainSingle("a change of another column runs no step");
    }

    [Fact]
    public async Task Inherited_plugin_type_runs()
    {
        var step = await StepAsync("Derived", "Create", "account", 40);

        await CreateAccountAsync("Derived");

        var traces = await TracesAsync(step);
        traces.Should().ContainSingle();
        traces[0].Message.Should().Be("derived");
    }

    [Fact]
    public async Task Native_assembly_that_cannot_be_loaded_fails_the_same_way_on_every_run()
    {
        // A reference assembly: its metadata reads as a native plug-in assembly, but the runtime refuses to load it for execution.
        var crafted = new Xrmd.Pipeline.Tests.Native.CraftedAssembly();
        crafted.AddClass("Plugin", implements: true, constructor: true);
        crafted.MarkAsReferenceAssembly();
        var assembly = await AssemblyAsync("Crafted", crafted.ToBytes());
        await StepOfAsync(assembly, "Crafted.Plugin", "Create", "account", 20);

        foreach (var run in new[] { "first", "second" })
        {
            var name = "Unloadable " + Guid.NewGuid().ToString("N");

            var (status, body, _) = await SendAsync(HttpMethod.Post, "accounts", new JsonObject { ["name"] = name });

            status.Should().Be(HttpStatusCode.InternalServerError, $"the {run} run: {body}");
            var error = JsonNode.Parse(body)!["error"]!;
            error["code"]!.GetValue<string>().Should().Be("0x80040224", $"the {run} run");
            error["message"]!.GetValue<string>().Should().Be(
                "The plug-in type 'Crafted.Plugin' could not be loaded: Could not load file or assembly 'Crafted, Version=1.0.0.0, " +
                "Culture=neutral, PublicKeyToken=null'. Reference assemblies cannot be loaded for execution. (0x80131058)", $"the {run} run");
            (await AccountsNamedAsync(name)).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Constructor_that_throws_is_a_load_failure()
    {
        await StepAsync("ThrowsInConstructor", "Create", "account", 20);
        var name = "Throwing constructor " + Guid.NewGuid().ToString("N");

        var (status, body, _) = await SendAsync(HttpMethod.Post, "accounts", new JsonObject { ["name"] = name });

        status.Should().Be(HttpStatusCode.InternalServerError, body);
        var error = JsonNode.Parse(body)!["error"]!;
        error["code"]!.GetValue<string>().Should().Be("0x80040224");
        error["message"]!.GetValue<string>().Should().Be(
            "The plug-in type 'Xrmd.TestPlugins.Native.ThrowsInConstructor' could not be loaded: native constructor failed");
        (await AccountsNamedAsync(name)).Should().BeEmpty();
    }

    [Fact]
    public async Task Foreign_value_at_return_is_400_naming_its_column()
    {
        await StepAsync("PassesAForeignValue", "Create", "account", 20);
        var name = "Foreign value " + Guid.NewGuid().ToString("N");

        var (status, body, _) = await SendAsync(HttpMethod.Post, "accounts", new JsonObject { ["name"] = name });

        status.Should().Be(HttpStatusCode.BadRequest, body);
        var error = JsonNode.Parse(body)!["error"]!;
        error["code"]!.GetValue<string>().Should().Be("0x80040265");
        error["message"]!.GetValue<string>().Should().Be(
            "The value of 'accountnumber' has type System.DateTimeOffset, which a native plug-in cannot pass; use one of the types of Xrmd.Plugins.");
        (await AccountsNamedAsync(name)).Should().BeEmpty();
    }

    [Fact]
    public async Task Post_operation_creates_through_the_record_service_in_the_same_transaction()
    {
        await StepAsync("CreatesContact", "Create", "account", 40, rank: 1);
        var name = "Creates contact " + Guid.NewGuid().ToString("N");

        var id = await CreateAccountAsync(name);

        var contacts = await ContactsNamedAsync(name, "_parentcustomerid_value");
        contacts.Should().ContainSingle();
        contacts[0]!["_parentcustomerid_value"]!.GetValue<Guid>().Should().Be(id);

        await StepAsync("Refuses", "Create", "account", 40, rank: 2, config: "after");
        var refused = "Refused contact " + Guid.NewGuid().ToString("N")[..8];

        var (status, body, _) = await SendAsync(HttpMethod.Post, "accounts", new JsonObject { ["name"] = refused });

        status.Should().Be(HttpStatusCode.BadRequest, body);
        JsonNode.Parse(body)!["error"]!["message"]!.GetValue<string>().Should().Be("refused: after");
        (await AccountsNamedAsync(refused)).Should().BeEmpty();
        (await ContactsNamedAsync(refused)).Should().BeEmpty("the contact was created in the transaction that rolled back");
    }

    [Fact]
    public async Task Failed_record_call_that_the_plugin_catches_still_fails_the_request()
    {
        var step = await StepAsync("SwallowsAFailedCall", "Create", "account", 40);
        var name = "Swallows " + Guid.NewGuid().ToString("N");

        var (status, body, _) = await SendAsync(HttpMethod.Post, "accounts", new JsonObject { ["name"] = name });

        status.Should().Be(HttpStatusCode.InternalServerError, body);
        var error = JsonNode.Parse(body)!["error"]!;
        error["code"]!.GetValue<string>().Should().Be("0x80040224");
        error["message"]!.GetValue<string>().Should().Be(PipelineExecutor.NoActiveTransactionMessage);
        (await AccountsNamedAsync(name)).Should().BeEmpty("a failed call of the plug-in leaves a transaction that can only roll back");
        var traces = await TracesAsync(step);
        traces.Should().ContainSingle();
        traces[0].Message.Should().StartWith("caught:", "the plug-in caught the refusal and returned normally");
    }

    [Fact]
    public async Task Plugin_that_returns_no_task_is_500_saying_so()
    {
        await StepAsync("ReturnsNoTask", "Create", "account", 20);
        var name = "No task " + Guid.NewGuid().ToString("N");

        var (status, body, _) = await SendAsync(HttpMethod.Post, "accounts", new JsonObject { ["name"] = name });

        status.Should().Be(HttpStatusCode.InternalServerError, body);
        var error = JsonNode.Parse(body)!["error"]!;
        error["code"]!.GetValue<string>().Should().Be("0x80040224");
        error["message"]!.GetValue<string>().Should().Be(
            "Unexpected exception from plug-in (ExecuteAsync): Xrmd.TestPlugins.Native.ReturnsNoTask: System.InvalidOperationException: "
            + "ExecuteAsync returned null instead of a task; return Task.CompletedTask when there is nothing to wait for.");
        (await AccountsNamedAsync(name)).Should().BeEmpty();
    }

    [Fact]
    public async Task Record_call_cancelled_by_its_own_token_before_it_runs_touches_nothing()
    {
        var step = await StepAsync("CancelsItsOwnCall", "Create", "account", 40, config: "before");
        var name = "Cancelled before " + Guid.NewGuid().ToString("N");

        var (status, body, _) = await SendAsync(HttpMethod.Post, "accounts", new JsonObject { ["name"] = name });

        status.Should().Be(HttpStatusCode.NoContent, body);
        (await AccountsNamedAsync(name)).Should().ContainSingle("a call that never ran leaves the transaction as it was");
        (await ContactsNamedAsync(name)).Should().BeEmpty();
        (await TracesAsync(step)).Should().ContainSingle().Which.Message.Should().Be("cancelled");
    }

    [Fact]
    public async Task Record_call_cancelled_by_its_own_token_while_it_runs_fails_the_request()
    {
        var step = await StepAsync("CancelsItsOwnCall", "Create", "account", 40, config: "during");
        await StepAsync("WaitsOnItsToken", "Create", "contact", 20);
        var name = "Cancelled during " + Guid.NewGuid().ToString("N");

        var (status, body, _) = await SendAsync(HttpMethod.Post, "accounts", new JsonObject { ["name"] = name });

        status.Should().Be(HttpStatusCode.InternalServerError, body);
        var error = JsonNode.Parse(body)!["error"]!;
        error["code"]!.GetValue<string>().Should().Be("0x80040224");
        error["message"]!.GetValue<string>().Should().Be(PipelineExecutor.NoActiveTransactionMessage);
        (await AccountsNamedAsync(name)).Should().BeEmpty("a call cancelled while it ran leaves a transaction that can only roll back");
        (await ContactsNamedAsync(name)).Should().BeEmpty();
        (await TracesAsync(step)).Should().ContainSingle().Which.Message.Should().Be("cancelled",
            "the nested step stopped on the call's token and the plug-in saw the cancellation");
    }

    [Fact]
    public async Task Nested_write_fires_the_native_steps_of_its_message()
    {
        await StepAsync("CreatesContact", "Create", "account", 40);
        await StepAsync("StampDescription", "Create", "contact", 20, config: "nested");
        var name = "Nested " + Guid.NewGuid().ToString("N");

        await CreateAccountAsync(name);

        var contacts = await ContactsNamedAsync(name, "jobtitle");
        contacts.Should().ContainSingle();
        contacts[0]!["jobtitle"]!.GetValue<string>().Should().Be("native nested");
    }

    [Fact]
    public async Task Depth_limit_stops_a_recursive_plugin()
    {
        await StepAsync("TouchesItself", "Update", "account", 40, filteringAttributes: "accountnumber");
        var id = await CreateAccountAsync("Recursive " + Guid.NewGuid().ToString("N"));

        var (status, body, _) = await SendAsync(HttpMethod.Patch, $"accounts({id})", new JsonObject { ["accountnumber"] = "start" });

        status.Should().Be(HttpStatusCode.BadRequest, body);
        var error = JsonNode.Parse(body)!["error"]!;
        error["code"]!.GetValue<string>().Should().Be("0x80044182");
        error["message"]!.GetValue<string>().Should().Be(
            "This workflow job was canceled because the workflow that started it included an infinite loop. Correct the workflow logic and try again.");
        (await StampAsync(id)).Should().BeNull("the update rolled back");
    }

    [Fact]
    public async Task Parallel_record_calls_run_one_at_a_time()
    {
        var run = "par-" + Guid.NewGuid().ToString("N")[..8];
        await StepAsync("CreatesInParallel", "Create", "account", 40, config: run);

        var (status, body, _) = await SendAsync(HttpMethod.Post, "accounts", new JsonObject { ["name"] = "Parallel " + run });

        status.Should().Be(HttpStatusCode.NoContent, body);
        var contacts = await GetAsync($"contacts?$select=lastname&$filter=startswith(lastname,'{run} ')");
        contacts["value"]!.AsArray().Select(c => c!["lastname"]!.GetValue<string>())
            .Should().BeEquivalentTo(Enumerable.Range(0, 5).Select(i => $"{run} {i}"));
    }

    [Fact]
    public async Task Execute_runs_messages_as_the_user_and_as_system()
    {
        var step = await StepAsync("WhoAmI", "Create", "account", 40);
        var user = await WhoAmIAsync();

        await CreateAccountAsync("Who am I " + Guid.NewGuid().ToString("N"));

        var traces = await TracesAsync(step);
        traces.Should().ContainSingle();
        traces[0].Message!.Split('\n').Should().Equal("user:" + user, "system:" + await SystemUserIdAsync());
    }

    [Fact]
    public async Task Records_runs_as_the_step_user_and_RecordsAsSystem_as_system()
    {
        // A user with no security role. The step runs as that user; RecordsAsSystem runs as SYSTEM. Stage 10 runs before the
        // operation's transaction, so a failed call the plug-in catches does not fail the request.
        var app = await AppAsync();
        var connectionString = app.Services.GetRequiredService<IConfiguration>().GetConnectionString("Org")!;
        var user = await SecurityTestHelper.CreateUserAsync(connectionString, app.Services.GetRequiredService<SecurityCache>(),
            await SecurityTestHelper.RootBusinessUnitAsync(connectionString));
        var run = "both-" + Guid.NewGuid().ToString("N")[..8];
        var step = await StepAsync("CreatesContactBoth", "Create", "account", 10, config: run);
        await ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Patch, $"sdkmessageprocessingsteps({step})",
            new JsonObject { ["impersonatinguserid@odata.bind"] = $"/systemusers({user})" });

        await CreateAccountAsync("Both " + run);

        var traces = await TracesAsync(step);
        traces.Should().ContainSingle();
        // The code is the one the organization service of an SDK plug-in answers for the same call.
        traces[0].Message!.Split('\n').Should().Equal("user:refused 0x80040220", "system:created");
        (await ContactsNamedAsync("user " + run)).Should().BeEmpty();
        (await ContactsNamedAsync("system " + run)).Should().ContainSingle();
    }

    [Fact]
    public async Task Async_step_runs_after_commit()
    {
        var step = await StepAsync("UpdatesAfterCommit", "Create", "account", 40, mode: 1);

        var id = await CreateAccountAsync("Async " + Guid.NewGuid().ToString("N"));

        (await StampAsync(id)).Should().BeNull("the step runs after the create has committed");
        var job = await RunJobAsync(step);
        ((int)job["statecode"]!).Should().Be(3, job.ToJsonString());
        ((int)job["statuscode"]!).Should().Be(30, job.ToJsonString());
        (await StampAsync(id)).Should().Be("async native");
    }

    [Fact]
    public async Task Custom_api_main_operation_is_native()
    {
        var type = await TypeAsync("EchoApi");
        await WithCustomApiAsync("xm_nativeecho", type, async () =>
        {
            var (status, body, _) = await SendAsync(HttpMethod.Post, "xm_nativeecho", new JsonObject { ["Text"] = "hi" });

            status.Should().Be(HttpStatusCode.OK, body);
            JsonNode.Parse(body)!["Echo"]!.GetValue<string>().Should().Be("hi");
        });
    }

    [Fact]
    public async Task Native_main_operation_input_change_reaches_stage_40()
    {
        var traces = await InputApiAsync("hi", nested: false);

        traces.Should().ContainSingle().Which.Message!.Split('\n').Should().Contain("input:Text=changed:hi");
    }

    [Fact]
    public async Task Native_main_operation_input_change_survives_a_nested_call()
    {
        var text = "nested " + Guid.NewGuid().ToString("N")[..8];

        var traces = await InputApiAsync(text, nested: true);

        traces.Should().ContainSingle().Which.Message!.Split('\n').Should().Contain("input:Text=changed:" + text);
        var contacts = await ContactsNamedAsync(text, "jobtitle");
        contacts.Should().ContainSingle();
        contacts[0]!["jobtitle"]!.GetValue<string>().Should().Be("native nested");
    }

    [Fact]
    public async Task Typed_query_returns_filtered_sorted_rows_with_joined_columns()
    {
        var prefix = await QueryRowsAsync();
        var step = await StepAsync("QueriesTyped", "Create", "account", 40, config: prefix);

        await CreateAccountAsync("Query run " + prefix);

        var traces = await TracesAsync(step);
        traces.Should().ContainSingle();
        traces[0].Message!.Split('\n').Should().Equal($"{prefix} 3|Q {prefix}", $"{prefix} 2|Q {prefix}");
    }

    [Fact]
    public async Task Typed_query_pages_with_a_cookie()
    {
        var prefix = await QueryRowsAsync();
        var step = await StepAsync("QueriesTyped", "Create", "account", 40, config: "page|" + prefix);

        await CreateAccountAsync("Query pages " + prefix);

        var traces = await TracesAsync(step);
        traces.Should().ContainSingle();
        traces[0].Message!.Split('\n').Should().Equal("p1:2:True", "p2:1:False");
    }

    [Fact]
    public async Task Typed_query_refuses_what_it_cannot_compare()
    {
        var step = await StepAsync("QueriesTyped", "Create", "account", 40, config: "bad");
        var name = "Query bad " + Guid.NewGuid().ToString("N");

        var id = await CreateAccountAsync(name);

        var traces = await TracesAsync(step);
        traces.Should().ContainSingle();
        traces[0].Message.Should().Be(
            "bad:0x80040203:The condition on 'lastname' has a value of type Xrmd.Plugins.Record, which a query cannot compare.");
        (await ColumnsAsync(id, "name"))["name"]!.GetValue<string>().Should().Be(name, "the request succeeds: a refused value dooms nothing");
    }

    [Fact]
    public async Task Typed_query_with_a_wrong_value_count_is_the_core_answer()
    {
        var step = await StepAsync("QueriesTyped", "Create", "account", 40, config: "between");
        var name = "Query between " + Guid.NewGuid().ToString("N");

        var (status, body, _) = await SendAsync(HttpMethod.Post, "accounts", new JsonObject { ["name"] = name });

        // The code and text are the ones the core gives the same query through the organization service of an SDK plug-in. The
        // query ran and failed, so the request fails as after any failed call the plug-in catches.
        status.Should().Be(HttpStatusCode.InternalServerError, body);
        JsonNode.Parse(body)!["error"]!["message"]!.GetValue<string>().Should().Be(PipelineExecutor.NoActiveTransactionMessage);
        (await AccountsNamedAsync(name)).Should().BeEmpty();
        var traces = await TracesAsync(step);
        traces.Should().ContainSingle();
        traces[0].Message.Should().Be(
            "between:0x80040203:Operator Between on attribute 'lastname' requires exactly two values, got 1.");
    }

    [Fact]
    public async Task Typed_query_with_a_null_value_is_the_core_answer()
    {
        var step = await StepAsync("QueriesTyped", "Create", "account", 40, config: "null");
        var name = "Query null " + Guid.NewGuid().ToString("N");

        var (status, body, _) = await SendAsync(HttpMethod.Post, "accounts", new JsonObject { ["name"] = name });

        // The core refuses the null value explicitly; the query ran and failed, so the request fails as after any failed call the
        // plug-in catches.
        status.Should().Be(HttpStatusCode.InternalServerError, body);
        JsonNode.Parse(body)!["error"]!["message"]!.GetValue<string>().Should().Be(PipelineExecutor.NoActiveTransactionMessage);
        (await AccountsNamedAsync(name)).Should().BeEmpty();
        var traces = await TracesAsync(step);
        traces.Should().ContainSingle();
        traces[0].Message.Should().Be("null:0x80040203:Invalid value 'null' for attribute 'lastname' of type String.");
    }

    [Fact]
    public async Task Typed_query_join_with_no_columns_returns_none_of_the_joined_table()
    {
        var prefix = await QueryRowsAsync();
        var step = await StepAsync("QueriesTyped", "Create", "account", 40, config: "nocolumns|" + prefix);

        await CreateAccountAsync("Query no columns " + prefix);

        var traces = await TracesAsync(step);
        traces.Should().ContainSingle();
        traces[0].Message!.Split('\n').Should().Equal($"{prefix} 3|joined columns:0", $"{prefix} 2|joined columns:0", "no account|rows:0");
    }

    [Fact]
    public async Task Kind_function_answers_native_for_a_native_assembly()
    {
        var assembly = await NativeAssemblyAsync();

        var answer = await GetAsync($"pluginassemblies({assembly})/{KindFunction}()");

        answer["Kind"]!.GetValue<string>().Should().Be("Native");
        answer["@odata.context"]!.GetValue<string>().Should()
            .Be($"{(await ClientAsync()).BaseAddress}{Api}$metadata#Microsoft.Dynamics.CRM.xrmverse_RetrievePluginAssemblyKindResponse");
        (await GetAsync($"pluginassemblies({assembly})/{KindFunction}"))["Kind"]!.GetValue<string>().Should().Be("Native",
            "the function may be written without its parentheses");
    }

    [Fact]
    public async Task Kind_function_of_a_missing_assembly_answers_as_retrieve()
    {
        var missing = Guid.NewGuid();

        var (status, body, _) = await SendAsync(HttpMethod.Get, $"pluginassemblies({missing})/{KindFunction}()", null);

        status.Should().Be(HttpStatusCode.NotFound, body);
        var error = JsonNode.Parse(body)!["error"]!;
        error["code"]!.GetValue<string>().Should().Be("0x80040217");
        error["message"]!.GetValue<string>().Should().Be($"pluginassembly With Id = {missing} Does Not Exist");
    }

    [Fact]
    public async Task Kind_function_needs_a_plugin_assembly_segment()
    {
        var (status, body, _) = await SendAsync(HttpMethod.Get, $"accounts({Guid.NewGuid()})/{KindFunction}()", null);

        status.Should().Be(HttpStatusCode.BadRequest, body);
        var error = JsonNode.Parse(body)!["error"]!;
        error["code"]!.GetValue<string>().Should().Be("0x80040203");
        error["message"]!.GetValue<string>().Should()
            .Be("The bound function xrmverse_RetrievePluginAssemblyKind requires a plug-in assembly: 'pluginassemblies(<id>)'.");
    }

    [Fact]
    public async Task Metadata_declares_the_kind_function()
    {
        var client = await ClientAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, Api + "$metadata");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            DevTokenFactory.Create(Fx.AdminObjectId, client.BaseAddress!.ToString()));
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        XNamespace edm = "http://docs.oasis-open.org/odata/ns/edm";
        var schema = XDocument.Parse(text).Descendants(edm + "Schema").Single(e => (string?)e.Attribute("Namespace") == "Microsoft.Dynamics.CRM");

        var function = schema.Elements(edm + "Function")
            .Should().ContainSingle(f => (string?)f.Attribute("Name") == "xrmverse_RetrievePluginAssemblyKind").Which;
        ((string?)function.Attribute("IsBound")).Should().Be("true");
        function.Elements(edm + "Parameter").Select(p => ((string?)p.Attribute("Name"), (string?)p.Attribute("Type")))
            .Should().Equal(("entity", "Microsoft.Dynamics.CRM.pluginassembly"));
        function.Element(edm + "ReturnType")!.Attribute("Type")!.Value
            .Should().Be("Microsoft.Dynamics.CRM.xrmverse_RetrievePluginAssemblyKindResponse");
        schema.Elements(edm + "ComplexType")
            .Should().ContainSingle(t => (string?)t.Attribute("Name") == "xrmverse_RetrievePluginAssemblyKindResponse").Which
            .Elements(edm + "Property").Select(p => ((string?)p.Attribute("Name"), (string?)p.Attribute("Type")))
            .Should().Equal(("Kind", "Edm.String"));
    }

    /// <summary>
    /// Creates an account <c>Q &lt;prefix&gt;</c> and three contacts under it, last names <c>&lt;prefix&gt; 1</c> to <c>3</c>; the
    /// prefix, new for each call.
    /// </summary>
    private async Task<string> QueryRowsAsync()
    {
        var prefix = "Typed" + Guid.NewGuid().ToString("N")[..8];
        var account = await CreateAccountAsync("Q " + prefix);
        foreach (var n in new[] { 2, 1, 3 })
            await CreateAsync("contacts", new JsonObject
            {
                ["lastname"] = $"{prefix} {n}", ["parentcustomerid_account@odata.bind"] = $"/accounts({account})",
            });
        return prefix;
    }

    /// <summary>
    /// Creates the custom API <c>xm_nativeinput</c> (request <c>Text</c>, response <c>Echo</c>) whose main operation is
    /// <c>ChangesApiInput</c>, a stage-40 step of <c>LogsContext</c> (configuration <c>input</c>) on its message and, with
    /// <paramref name="nested"/>, a stage-20 step of <c>StampDescription</c> on contact; posts <paramref name="text"/>, expects 200
    /// with <c>Echo</c> <c>changed:</c> and the text; the traces of the stage-40 step. Everything it creates is deleted after.
    /// </summary>
    private async Task<IReadOnlyList<(string TypeName, string? Message, string? Exception)>> InputApiAsync(string text, bool nested)
    {
        var type = await TypeAsync("ChangesApiInput");
        IReadOnlyList<(string TypeName, string? Message, string? Exception)> traces = [];
        await WithCustomApiAsync("xm_nativeinput", type, async () =>
        {
            var step = await UnboundStepAsync("LogsContext", "xm_nativeinput", 40, "input");
            if (nested) await StepAsync("StampDescription", "Create", "contact", 20, config: "nested");

            var (status, body, _) = await SendAsync(HttpMethod.Post, "xm_nativeinput", new JsonObject { ["Text"] = text });

            status.Should().Be(HttpStatusCode.OK, body);
            JsonNode.Parse(body)!["Echo"]!.GetValue<string>().Should().Be("changed:" + text);
            traces = await TracesAsync(step);
            await ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Delete, $"sdkmessageprocessingsteps({step})", null);
        });
        return traces;
    }

    /// <summary>
    /// Creates the publisher of prefix <c>xm</c> when the organization has none, the custom API <paramref name="uniqueName"/>
    /// (unbound, an action, any kind of step allowed) whose main operation is the plug-in type <paramref name="pluginTypeId"/>, its
    /// request parameter <c>Text</c> and its response property <c>Echo</c> (both strings), and runs <paramref name="body"/>. What it
    /// created is deleted after, the last created first; when the body failed, a failed delete is written to the test output and
    /// the body's own failure is the one reported. A step the body registers on the custom API's message is deleted by the body:
    /// the custom API cannot be deleted while it has one.
    /// </summary>
    protected async Task WithCustomApiAsync(string uniqueName, Guid pluginTypeId, Func<Task> body)
    {
        var publishers = (await GetAsync("publishers?$select=publisherid&$filter=customizationprefix eq 'xm'"))["value"]!.AsArray();
        Guid? publisher = publishers.Count == 0
            ? await CreateAsync("publishers", new JsonObject
            {
                ["uniquename"] = "xmnativeplugins", ["friendlyname"] = "xmnativeplugins", ["customizationprefix"] = "xm",
                ["customizationoptionvalueprefix"] = 10181,
            })
            : null;
        // The rows to delete after the body, the last created first; the publisher last.
        var created = new List<string>();
        var passed = false;
        try
        {
            var api = await CreateAsync("customapis", new JsonObject
            {
                ["uniquename"] = uniqueName, ["name"] = uniqueName, ["displayname"] = uniqueName, ["bindingtype"] = 0,
                ["isfunction"] = false, ["allowedcustomprocessingsteptype"] = 2, ["plugintypeid@odata.bind"] = $"/plugintypes({pluginTypeId})",
            });
            created.Add($"customapis({api})");
            var request = await CreateAsync("customapirequestparameters", new JsonObject
            {
                ["uniquename"] = "Text", ["name"] = "Text", ["displayname"] = "Text", ["type"] = 10, ["isoptional"] = false,
                ["CustomAPIId@odata.bind"] = $"/customapis({api})",
            });
            created.Add($"customapirequestparameters({request})");
            var response = await CreateAsync("customapiresponseproperties", new JsonObject
            {
                ["uniquename"] = "Echo", ["name"] = "Echo", ["displayname"] = "Echo", ["type"] = 10,
                ["CustomAPIId@odata.bind"] = $"/customapis({api})",
            });
            created.Add($"customapiresponseproperties({response})");

            await body();
            passed = true;
        }
        finally
        {
            created.Reverse();
            if (publisher is { } id) created.Add($"publishers({id})");
            await DeleteAllAsync(created, passed);
        }
    }

    /// <summary>Registers a step of the native type <paramref name="type"/> on a message that is bound to no table.</summary>
    protected async Task<Guid> UnboundStepAsync(string type, string message, int stage, string? config)
    {
        var typeId = await TypeAsync(type);
        var step = new JsonObject
        {
            ["name"] = $"{message}:{stage}", ["stage"] = stage, ["mode"] = 0, ["rank"] = 1,
            ["sdkmessageid@odata.bind"] = $"/sdkmessages({SdkMessageCatalog.MessageId(message)})",
            ["plugintypeid@odata.bind"] = $"/plugintypes({typeId})",
            ["eventhandler_plugintype@odata.bind"] = $"/plugintypes({typeId})",
        };
        if (config is not null) step["configuration"] = config;
        return await CreateAsync("sdkmessageprocessingsteps", step);
    }

    /// <summary>
    /// Deletes <paramref name="paths"/> in order. When the fact <paramref name="passed"/>, the first failed delete fails it (after the
    /// others were tried); otherwise a failed delete is written to the test output, so the fact's own failure is the one reported.
    /// </summary>
    private async Task DeleteAllAsync(IEnumerable<string> paths, bool passed)
    {
        Exception? first = null;
        foreach (var path in paths)
        {
            try
            {
                await ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Delete, path, null);
            }
            catch (Exception ex)
            {
                if (passed) first ??= ex;
                else Output.WriteLine($"The cleanup could not delete {path}: {ex.Message}");
            }
        }

        if (first is not null) throw first;
    }

    /// <summary>The assembly <c>Xrmd.TestPlugins.Native</c>, registered on first use in a test.</summary>
    protected async Task<Guid> NativeAssemblyAsync() => _nativeAssembly ??= await AssemblyAsync("Xrmd.TestPlugins.Native",
        PluginTestHelper.NativePluginBytes);

    private Guid? _nativeAssembly;

    /// <summary>Registers an assembly row and returns its id.</summary>
    protected async Task<Guid> AssemblyAsync(string name, byte[] content) => await CreateAsync("pluginassemblies", new JsonObject
    {
        ["name"] = name, ["content"] = Convert.ToBase64String(content), ["sourcetype"] = 0, ["isolationmode"] = 2,
    });

    /// <summary>Registers a step of the native type <paramref name="type"/> (its name without the namespace).</summary>
    protected async Task<Guid> StepAsync(string type, string message, string table, int stage, int mode = 0, int rank = 1,
        string? config = null, string? filteringAttributes = null) =>
        await StepOfAsync(await NativeAssemblyAsync(), Ns + type, message, table, stage, mode, rank, config, filteringAttributes);

    /// <summary>Registers the native type <paramref name="type"/> (its name without the namespace) and returns its id.</summary>
    protected async Task<Guid> TypeAsync(string type) => await CreateAsync("plugintypes", new JsonObject
    {
        ["typename"] = Ns + type, ["name"] = Ns + type + " " + Guid.NewGuid().ToString("N")[..8],
        ["pluginassemblyid@odata.bind"] = $"/pluginassemblies({await NativeAssemblyAsync()})",
    });

    /// <summary>Registers the type <paramref name="typeName"/> of <paramref name="assemblyId"/> and a step of it.</summary>
    protected async Task<Guid> StepOfAsync(Guid assemblyId, string typeName, string message, string table, int stage, int mode = 0,
        int rank = 1, string? config = null, string? filteringAttributes = null)
    {
        var type = await CreateAsync("plugintypes", new JsonObject
        {
            ["typename"] = typeName, ["name"] = typeName + " " + Guid.NewGuid().ToString("N")[..8],
            ["pluginassemblyid@odata.bind"] = $"/pluginassemblies({assemblyId})",
        });
        var step = new JsonObject
        {
            ["name"] = $"{message}:{table}:{stage}:{rank}", ["stage"] = stage, ["mode"] = mode, ["rank"] = rank,
            ["sdkmessageid@odata.bind"] = $"/sdkmessages({SdkMessageCatalog.MessageId(message)})",
            ["sdkmessagefilterid@odata.bind"] = $"/sdkmessagefilters({SdkMessageCatalog.FilterId(message, table)})",
            ["plugintypeid@odata.bind"] = $"/plugintypes({type})",
            ["eventhandler_plugintype@odata.bind"] = $"/plugintypes({type})",
        };
        if (config is not null) step["configuration"] = config;
        if (filteringAttributes is not null) step["filteringattributes"] = filteringAttributes;
        return await CreateAsync("sdkmessageprocessingsteps", step);
    }

    /// <summary>Registers an image of <paramref name="attributes"/> of the step's Target (0 pre, 1 post).</summary>
    protected Task<Guid> ImageAsync(Guid step, int imageType, string alias, string attributes) =>
        CreateAsync("sdkmessageprocessingstepimages", new JsonObject
        {
            ["name"] = alias, ["entityalias"] = alias, ["imagetype"] = imageType, ["messagepropertyname"] = "Target",
            ["attributes"] = attributes, ["sdkmessageprocessingstepid@odata.bind"] = $"/sdkmessageprocessingsteps({step})",
        });

    /// <summary>Creates an account named <paramref name="name"/>.</summary>
    protected Task<Guid> CreateAccountAsync(string name) => CreateAsync("accounts", new JsonObject { ["name"] = name });

    /// <summary>The <c>accountnumber</c> of the account (the column the native test plug-ins stamp).</summary>
    protected async Task<string?> StampAsync(Guid id) => (await ColumnsAsync(id, "accountnumber"))["accountnumber"]?.GetValue<string>();

    /// <summary>The <paramref name="columns"/> of the account.</summary>
    protected Task<JsonNode> ColumnsAsync(Guid id, string columns) => GetAsync($"accounts({id})?$select={columns}");

    private async Task<JsonArray> AccountsNamedAsync(string name) =>
        (await GetAsync($"accounts?$select=accountid&$filter=name eq '{name}'"))["value"]!.AsArray();

    private async Task<string> WhoAmIAsync() => (await GetAsync("WhoAmI"))["UserId"]!.GetValue<string>();

    /// <summary>The contacts whose <c>lastname</c> is <paramref name="lastName"/>, with <paramref name="columns"/>.</summary>
    protected async Task<JsonArray> ContactsNamedAsync(string lastName, string columns = "contactid") =>
        (await GetAsync($"contacts?$select={columns}&$filter=lastname eq '{lastName}'"))["value"]!.AsArray();

    /// <summary>The id of the organization's built-in SYSTEM user.</summary>
    private async Task<Guid> SystemUserIdAsync()
    {
        var app = await AppAsync();
        await using var conn = await TestProvider.OpenAsync(app.Services.GetRequiredService<IConfiguration>().GetConnectionString("Org")!);
        using var scope = app.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<CoreOperations>().SystemUserIdAsync(new DataSession(conn, null), default);
    }

    /// <summary>
    /// Runs the asynchronous jobs of the organization with a worker of its own (the hosts of the tests run none) until the job of
    /// <paramref name="step"/> is completed (statecode 3); fails after 30 s. The job's row.
    /// </summary>
    protected async Task<JsonNode> RunJobAsync(Guid step)
    {
        var app = await AppAsync();
        var worker = new AsyncOperationWorker(app.Services, app.Services.GetRequiredService<AsyncOperationQueue>(),
            Options.Create(new PipelineOptions
            {
                AsyncPollInterval = TimeSpan.FromMilliseconds(100), AsyncRetryDelay = TimeSpan.FromMilliseconds(100), AsyncMaxRetries = 1,
            }));
        var deadline = DateTime.UtcNow.AddSeconds(30);
        var query = $"asyncoperations?$select=statecode,statuscode,message&$filter=_owningextensionid_value eq {step}";
        while (true)
        {
            var jobs = (await GetAsync(query))["value"]!.AsArray();
            if (jobs.Count > 0 && (int)jobs[0]!["statecode"]! == 3)
            {
                jobs.Should().ContainSingle("the step queued one job");
                return jobs[0]!;
            }
            DateTime.UtcNow.Should().BeBefore(deadline, $"the job of step {step} completes: {jobs.ToJsonString()}");
            if (!await worker.RunOnceAsync(default)) await Task.Delay(50);
        }
    }

    /// <summary>The <c>plugintracelog</c> rows of <paramref name="step"/>, oldest first.</summary>
    protected async Task<IReadOnlyList<(string TypeName, string? Message, string? Exception)>> TracesAsync(Guid step)
    {
        var app = await AppAsync();
        await using var conn = await TestProvider.OpenAsync(app.Services.GetRequiredService<IConfiguration>().GetConnectionString("Org")!);
        await using var cmd = TestSql.Command(conn,
            "SELECT typename, messageblock, exceptiondetails FROM data.plugintracelog WHERE pluginstepid = @step ORDER BY createdon",
            ("@step", step));
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<(string, string?, string?)>();
        while (await reader.ReadAsync())
            rows.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        return rows;
    }

    /// <summary>The organization's step host is the router over the host of its kind, <paramref name="sdkSide"/>.</summary>
    protected async Task StepHostShouldBe(string sdkSide)
    {
        using var scope = (await AppAsync()).Services.CreateScope();
        var host = scope.ServiceProvider.GetRequiredService<IPluginStepHost>();
        host.Should().BeOfType<PluginStepRouter>();
        ((PluginStepRouter)host).SdkSide.GetType().FullName.Should().Be(sdkSide);
    }

    /// <summary>A POST that must answer 204; the id of the created row.</summary>
    protected async Task<Guid> CreateAsync(string set, JsonObject body)
    {
        var (status, text, location) = await SendAsync(HttpMethod.Post, set, body);
        status.Should().Be(HttpStatusCode.NoContent, text);
        location.Should().NotBeNull(text);
        var id = location![(location!.LastIndexOf('(') + 1)..^1];
        return Guid.Parse(id, CultureInfo.InvariantCulture);
    }

    /// <summary>A GET that must answer 200; its body.</summary>
    protected async Task<JsonNode> GetAsync(string path)
    {
        var (status, text, _) = await SendAsync(HttpMethod.Get, path, null);
        status.Should().Be(HttpStatusCode.OK, text);
        return JsonNode.Parse(text)!;
    }

    /// <summary>A request that must answer <paramref name="expected"/>.</summary>
    protected async Task ExpectAsync(HttpStatusCode expected, HttpMethod method, string path, JsonObject? body)
    {
        var (status, text, _) = await SendAsync(method, path, body);
        status.Should().Be(expected, text);
    }

    /// <summary>A Web API request as the administrator: the status, the body and the <c>OData-EntityId</c>.</summary>
    protected async Task<(HttpStatusCode Status, string Body, string? Location)> SendAsync(HttpMethod method, string path, JsonObject? body)
    {
        var client = await ClientAsync();
        using var request = new HttpRequestMessage(method, Api + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            DevTokenFactory.Create(Fx.AdminObjectId, client.BaseAddress!.ToString()));
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(),
            response.Headers.TryGetValues("OData-EntityId", out var location) ? location.Single() : null);
    }
}

/// <summary>The native plug-in scenarios in the organization on the Microsoft SDK of the fixture (S.4a, Decision 16).</summary>
[Collection("xrmd")]
public sealed partial class NativePluginMicrosoftSdkTests(XrmdFixture fx, ITestOutputHelper output) : NativePluginScenarios(fx, output)
{
    protected override Task<WebApplicationFactory<Program>> AppAsync() => Task.FromResult(Fx.App);

    protected override Task<HttpClient> ClientAsync() => Task.FromResult(Fx.Client);

    protected override Task ClearAsync() => PluginTestHelper.ClearAsync(Fx);

    [Fact]
    public Task Step_host_is_the_router_over_the_sdk_plugin_host() => StepHostShouldBe("Xrmd.Pipeline.Sandbox.SdkPluginStepHost");

    [Fact]
    public async Task Sdk_and_native_steps_of_one_message_both_run()
    {
        var sdk = await AssemblyAsync("Xrmd.TestPlugins", PluginTestHelper.TestPluginBytes);
        await StepOfAsync(sdk, "Xrmd.TestPlugins.SetAttributePlugin", "Create", "account", 20, rank: 1, config: "telephone1=sdk");
        await StepAsync("StampDescription", "Create", "account", 20, rank: 2, config: "mixed");

        var id = await CreateAccountAsync("Mixed");

        var row = await ColumnsAsync(id, "telephone1,accountnumber");
        row["telephone1"]!.GetValue<string>().Should().Be("sdk");
        row["accountnumber"]!.GetValue<string>().Should().Be("native mixed");
    }
}

/// <summary>The native plug-in scenarios in an organization on the xrmverse SDK of its own (S.4a, Decision 16).</summary>
[Collection("xrmd")]
public sealed class NativePluginXrmverseSdkTests(XrmdFixture fx, NativeSdkFreeApp app, ITestOutputHelper output)
    : NativePluginScenarios(fx, output), IClassFixture<NativeSdkFreeApp>
{
    protected override Task<WebApplicationFactory<Program>> AppAsync() => app.AppAsync(Fx);

    protected override Task<HttpClient> ClientAsync() => app.ClientAsync(Fx);

    protected override Task ClearAsync() => app.ClearAsync(Fx);

    [Fact]
    public Task Step_host_is_the_router_over_the_refusing_host() => StepHostShouldBe(typeof(SdkFreePluginStepHost).FullName!);

    [Fact]
    public async Task Timeout_ignoring_the_token_fails_and_the_late_write_is_refused()
    {
        var unobserved = new List<Exception>();
        void Collect(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            lock (unobserved) unobserved.Add(e.Exception);
        }

        var run = "t-" + Guid.NewGuid().ToString("N")[..8];
        await StepAsync("WaitsPastTheTimeout", "Create", "account", 20, config: run);
        var name = "Timeout " + run;
        app.Log.Drain();
        TaskScheduler.UnobservedTaskException += Collect;
        try
        {
            var (status, body, _) = await SendAsync(HttpMethod.Post, "accounts", new JsonObject { ["name"] = name });

            status.Should().Be(HttpStatusCode.InternalServerError, body);
            var error = JsonNode.Parse(body)!["error"]!;
            error["code"]!.GetValue<string>().Should().Be("0x80040224");
            error["message"]!.GetValue<string>().Should().Be("The plug-in execution failed because the operation has timed-out at the Sandbox Host.");
            (await GetAsync($"accounts?$select=accountid&$filter=name eq '{name}'"))["value"]!.AsArray().Should().BeEmpty();

            // The plug-in wakes up after ten seconds and tries to write: its record service has been revoked.
            await Task.Delay(TimeSpan.FromSeconds(12));
            GC.Collect();
            GC.WaitForPendingFinalizers();

            (await ContactsNamedAsync("late " + run)).Should().BeEmpty("the late write is refused");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Collect;
        }

        lock (unobserved)
            unobserved.Where(e => e.ToString().Contains("Xrmd.TestPlugins.Native", StringComparison.Ordinal)
                                  || e.ToString().Contains("RecordServiceException", StringComparison.Ordinal))
                .Should().BeEmpty("the late failure of the plug-in is observed");
        app.Log.Drain().Should().NotContain(l => l.Contains("nobserved", StringComparison.Ordinal));
    }
}
