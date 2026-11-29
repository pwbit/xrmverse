using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Query.Model;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2e3c3b2a, Task 1: probes of the edge of <see cref="OrganizationService"/> on today's code, through its public members only. Later
/// tasks of the plan move the service onto the model and keep these green unchanged: what a plug-in sees of the Web API's query, what
/// an SDK caller gets back (the response types, the entity a Retrieve returns, the parameters the default branch shares) and what the
/// service leaves in the caller's objects. Each probe works on rows of its own run (named <c>osb-{run}-…</c>, deleted at the end) or on
/// a call that writes nothing.
/// </summary>
[Collection("xrmd")]
public sealed class OrganizationServiceBoundaryTests(XrmdFixture fx) : IAsyncLifetime
{
    private const string Account = "account";
    private const string Plugins = "Xrmd.TestPlugins.";
    private const string CaptureKey = "xrmd.osb.query";
    private const string Golden = "org-service-golden";

    private readonly string _run = Guid.NewGuid().ToString("N")[..8];
    private readonly Dictionary<string, Guid> _types = new();
    private Guid _assemblyId;

    private OrganizationService Admin => TestServices.NewOrganizationService(fx.App.Services, fx.AdminObjectId);

    public async Task InitializeAsync()
    {
        await fx.App.Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
        await PluginTestHelper.ClearAsync(fx);
        _assemblyId = await PluginTestHelper.EnsureAssemblyAsync(Admin, PluginTestHelper.TestPluginBytes);
    }

    public async Task DisposeAsync()
    {
        AppDomain.CurrentDomain.SetData(CaptureKey, null);
        await PluginTestHelper.ClearAsync(fx);
        await ExecAsync($"DELETE FROM data.account WHERE name LIKE 'osb-{_run}%'");
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    private async Task<Guid> StepAsync(string plugin, string message, string? entity, int stage, string? config = null)
    {
        if (!_types.TryGetValue(plugin, out var typeId))
            _types[plugin] = typeId = await PluginTestHelper.RegisterTypeAsync(Admin, _assemblyId, Plugins + plugin);
        return await PluginTestHelper.RegisterStepAsync(Admin, typeId, message, entity, stage, config: config);
    }

    private async Task ExecAsync(string sql)
    {
        await using var conn = await TestProvider.OpenAsync(fx.ConnectionString);
        await using var cmd = TestSql.Command(conn, sql);
        await cmd.ExecuteNonQueryAsync();
    }

    private Task<Guid> AccountAsync(string suffix) => Admin.CreateAsync(new Entity(Account) { ["name"] = $"osb-{_run}-{suffix}" });

    /// <summary>The Web API's kind of query: the model of <c>account</c> rows of this run, with <paramref name="columns"/> (none: all columns).</summary>
    private QueryModel RunQuery(params string[] columns)
    {
        var root = new EntityNode { EntityName = Account, AllColumns = columns.Length == 0 };
        foreach (var column in columns) root.Columns.Add(new ColumnNode(column));
        root.Filter.Conditions.Add(new ConditionNode(null, "name", Xrmd.Model.Query.FilterOperator.BeginsWith, [$"osb-{_run}-"]));
        root.Orders.Add(new OrderNode("name", false));
        return new QueryModel { Root = root };
    }

    private static List<string> Names(EntityCollection rows) => [.. rows.Entities.Select(e => e.GetAttributeValue<string>("name"))];

    // ---- the placeholder query ----------------------------------------------------------------------------------------

    /// <summary>
    /// A step at stage 20 on the RetrieveMultiple of a query that came as a model sees a placeholder <c>InputParameters["Query"]</c>.
    /// Its every public property, written with the dumper of the core response goldens, is the golden file (written once on today's code).
    /// </summary>
    [Fact]
    public async Task Web_api_query_placeholder_is_todays()
    {
        await StepAsync("QueryPlugin", "RetrieveMultiple", Account, 20, $"capture|{CaptureKey}");
        await AccountAsync("a");
        var text = new System.Text.StringBuilder();

        foreach (var (label, columns) in new[] { ("columns name", new[] { "name" }), ("all columns", Array.Empty<string>()) })
        {
            AppDomain.CurrentDomain.SetData(CaptureKey, null);
            var rows = await Admin.RetrieveMultipleAsync(RunQuery(columns));
            rows.Entities.Should().HaveCount(1);
            var query = AppDomain.CurrentDomain.GetData(CaptureKey);
            query.Should().NotBeNull("the step saw InputParameters[\"Query\"]");
            text.Append("=== ").Append(label).Append(" ===\n").Append(CoreDump.ValueText("Query", query));
        }

        CoreDump.AssertGolden("webapi-placeholder-query.txt", text.ToString(), Golden);
    }

    /// <summary>A step that puts a new <see cref="FetchExpression"/> into <c>InputParameters["Query"]</c> replaces the Web API's query: only its row comes back.</summary>
    [Fact]
    public async Task Web_api_query_honours_a_replaced_query()
    {
        await AccountAsync("a");
        await AccountAsync("b");
        var fetch = $"<fetch><entity name=\"account\"><attribute name=\"name\"/><filter><condition attribute=\"name\" operator=\"eq\" value=\"osb-{_run}-b\"/></filter></entity></fetch>";
        await StepAsync("QueryPlugin", "RetrieveMultiple", Account, 20, "replace|" + fetch);

        var rows = await Admin.RetrieveMultipleAsync(RunQuery("name"));

        Names(rows).Should().Equal($"osb-{_run}-b");
    }

    /// <summary>A step that edits the placeholder's criteria in place changes nothing: the rows are those of the Web API's filter.</summary>
    [Fact]
    public async Task Web_api_query_ignores_an_edited_placeholder()
    {
        await AccountAsync("a");
        await AccountAsync("b");
        await StepAsync("QueryPlugin", "RetrieveMultiple", Account, 20, "edit|name");

        var rows = await Admin.RetrieveMultipleAsync(RunQuery("name"));

        Names(rows).Should().Equal($"osb-{_run}-a", $"osb-{_run}-b");
    }

    // ---- the responses ------------------------------------------------------------------------------------------------

    private static string Shape(OrganizationResponse response) =>
        $"{response.GetType().FullName}|{response.ResponseName}|{string.Join(",", response.Results.Keys)}";

    /// <summary>The CLR type, <c>ResponseName</c> and result keys (in order) of the response each message returns through <c>ExecuteAsync</c>.</summary>
    [Fact]
    public async Task Responses_are_todays_types()
    {
        var admin = Admin;
        var userId = (await TestServices.CallerAsync(fx.App.Services, fx.AdminObjectId)).UserId;
        var shapes = new List<string>();

        var create = await admin.ExecuteAsync(new CreateRequest { Target = new Entity(Account) { ["name"] = $"osb-{_run}-create" } });
        shapes.Add("Create: " + Shape(create));
        var id = (Guid)create.Results["id"];
        shapes.Add("Retrieve: " + Shape(await admin.ExecuteAsync(new RetrieveRequest { Target = new EntityReference(Account, id), ColumnSet = new ColumnSet("name") })));
        shapes.Add("Update: " + Shape(await admin.ExecuteAsync(new UpdateRequest { Target = new Entity(Account, id) { ["name"] = $"osb-{_run}-update" } })));
        shapes.Add("RetrieveMultiple: " + Shape(await admin.ExecuteAsync(new RetrieveMultipleRequest { Query = new QueryExpression(Account) { ColumnSet = new ColumnSet("name"), TopCount = 1 } })));
        shapes.Add("Upsert: " + Shape(await admin.ExecuteAsync(new UpsertRequest { Target = new Entity(Account) { ["name"] = $"osb-{_run}-upsert" } })));
        shapes.Add("Assign: " + Shape(await admin.ExecuteAsync(new AssignRequest { Target = new EntityReference(Account, id), Assignee = new EntityReference("systemuser", userId) })));
        shapes.Add("SetState: " + Shape(await admin.ExecuteAsync(new SetStateRequest { EntityMoniker = new EntityReference(Account, id), State = new OptionSetValue(1), Status = new OptionSetValue(2) })));
        shapes.Add("Delete: " + Shape(await admin.ExecuteAsync(new DeleteRequest { Target = new EntityReference(Account, id) })));

        shapes.Should().Equal(
            "Create: Microsoft.Xrm.Sdk.Messages.CreateResponse|Create|id",
            "Retrieve: Microsoft.Xrm.Sdk.Messages.RetrieveResponse|Retrieve|Entity",
            "Update: Microsoft.Xrm.Sdk.Messages.UpdateResponse|Update|",
            "RetrieveMultiple: Microsoft.Xrm.Sdk.Messages.RetrieveMultipleResponse|RetrieveMultiple|EntityCollection",
            "Upsert: Microsoft.Xrm.Sdk.Messages.UpsertResponse|Upsert|RecordCreated,Target",
            "Assign: Microsoft.Crm.Sdk.Messages.AssignResponse|Assign|",
            "SetState: Microsoft.Crm.Sdk.Messages.SetStateResponse|SetState|",
            "Delete: Microsoft.Xrm.Sdk.Messages.DeleteResponse|Delete|");
    }

    // ---- what the caller gets back --------------------------------------------------------------------------------------

    /// <summary>A stage-40 step that edits <c>OutputParameters["BusinessEntity"]</c> of a Retrieve: the entity <c>RetrieveAsync</c> returns holds its edit.</summary>
    [Fact]
    public async Task Retrieve_returns_the_pipelines_entity()
    {
        var id = await AccountAsync("a");
        await StepAsync("OutputEditorPlugin", "Retrieve", Account, 40, "name=edited-by-the-step");

        var entity = await Admin.RetrieveAsync(Account, id, new ColumnSet("name"));

        entity.GetAttributeValue<string>("name").Should().Be("edited-by-the-step");
        entity.Id.Should().Be(id);
    }

    /// <summary>A stage-40 step that puts a NEW entity into <c>OutputParameters["BusinessEntity"]</c>: <c>RetrieveAsync</c> returns that replacement, not the row it read.</summary>
    [Fact]
    public async Task Retrieve_returns_the_replaced_entity()
    {
        var id = await AccountAsync("a");
        await StepAsync("OutputEditorPlugin", "Retrieve", Account, 40, "replace:the-pipelines-instance");

        var entity = await Admin.RetrieveAsync(Account, id, new ColumnSet("name"));

        entity.Attributes.Keys.Should().Equal("marker");
        entity["marker"].Should().Be("the-pipelines-instance");
        entity.LogicalName.Should().Be(Account);
        entity.Id.Should().Be(id);
    }

    /// <summary>
    /// A stage-20 step that rewrites an input parameter of a custom action, called through the default branch of <c>ExecuteAsync</c>: the
    /// caller's <c>request.Parameters</c> holds the value it wrote (the request's parameter bag is the one the pipeline runs on).
    /// </summary>
    [Fact]
    public async Task Default_branch_shares_the_callers_parameters()
    {
        var message = $"osb_Echo{_run}";
        await Admin.CreateAsync(new Entity("sdkmessage", SdkMessageCatalog.MessageId(message)) { ["name"] = message, ["categoryname"] = "CustomAction" });
        await StepAsync("CustomApiEchoPlugin", message, null, 20, "input:-by-the-step");
        await StepAsync("EchoActionPlugin", message, null, 40);
        var request = new OrganizationRequest(message) { ["Text"] = "abc" };

        var response = await Admin.ExecuteAsync(request);

        ((string)request.Parameters["Text"]).Should().Be("abc-by-the-step");
        response.Results["Result"].Should().Be("pets-eht-yb-cba");
    }

    /// <summary>
    /// A Create on the calculated table that is refused for an unknown column. The fault is today's. Observed on today's code: the refusal
    /// comes before the calculated value is removed, so the caller's entity keeps <c>new_total</c> (the plan named this probe <c>Failed_create_drops_the_calculated_value</c>;
    /// the sibling probe of the core, <c>Failed_create_still_drops_the_calculated_value</c>, pins the later refusal that does drop it).
    /// </summary>
    [Fact]
    public async Task Create_refused_for_an_unknown_column_keeps_the_calculated_value()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var table = await CoreCrudModelTests.CalculatedTableAsync(kit);
        var entity = new Entity(table) { ["new_name"] = "osb probe", ["new_total"] = new Money(9m), ["new_nosuchcolumn"] = "x" };

        var act = () => Admin.CreateAsync(entity);

        var fault = (await act.Should().ThrowAsync<XrmdFaultException>()).Which;
        $"0x{fault.ErrorCode:X8}|{fault.HttpStatus}|{fault.Message}".Should().Be($"0x80040203|400|Attribute 'new_nosuchcolumn' not found on entity '{table}'.");
        $"{entity.Contains("new_total")}|{string.Join(",", entity.Attributes.Keys)}".Should().Be("True|new_name,new_total,new_nosuchcolumn");
    }

    /// <summary>A RetrieveMultiple of a <see cref="QueryExpression"/> leaves the caller's query as it was: the same instances, the same values.</summary>
    [Fact]
    public async Task Retrieve_multiple_leaves_the_callers_query()
    {
        await AccountAsync("a");
        var query = new QueryExpression(Account) { ColumnSet = new ColumnSet("name") };
        query.Criteria.AddCondition("name", ConditionOperator.BeginsWith, $"osb-{_run}-");
        query.Criteria.AddFilter(LogicalOperator.Or).AddCondition("statecode", ConditionOperator.Equal, 0);
        query.AddOrder("name", OrderType.Ascending);
        var link = query.AddLink("contact", "primarycontactid", "contactid", JoinOperator.LeftOuter);
        link.Columns = new ColumnSet("fullname");
        link.EntityAlias = "pc";
        var (criteria, condition, order, linked) = (query.Criteria, query.Criteria.Conditions[0], query.Orders[0], query.LinkEntities[0]);
        var tokens = new CoreDump.Tokens();
        var carrier = new RetrieveMultipleRequest { Query = query }; // one request instance, so its token is the same in both dumps
        var before = CoreDump.Request(carrier, tokens).Render();

        var rows = await Admin.RetrieveMultipleAsync(query);

        rows.Entities.Should().HaveCount(1);
        CoreDump.Request(carrier, tokens).Render().Should().Be(before);
        query.Criteria.Should().BeSameAs(criteria);
        query.Criteria.Conditions.Should().ContainSingle().Which.Should().BeSameAs(condition);
        query.Orders.Should().ContainSingle().Which.Should().BeSameAs(order);
        query.LinkEntities.Should().ContainSingle().Which.Should().BeSameAs(linked);
        (condition.AttributeName, condition.Operator, condition.Values[0]).Should().Be(("name", ConditionOperator.BeginsWith, $"osb-{_run}-"));
        (order.AttributeName, order.OrderType).Should().Be(("name", OrderType.Ascending));
        (linked.LinkToEntityName, linked.LinkFromAttributeName, linked.LinkToAttributeName, linked.JoinOperator, linked.EntityAlias)
            .Should().Be(("contact", "primarycontactid", "contactid", JoinOperator.LeftOuter, "pc"));
    }

    // ---- Task 3: the edge and the model --------------------------------------------------------------------------------

    /// <summary>
    /// S.2e3c3b2a, Decision 5: the create-only mark of an Upsert exists on the model request only (no member of
    /// <see cref="Xrmd.Pipeline.Merge.StandardUpsert"/> takes an <see cref="OrganizationRequest"/>), and the SDK-free part of the
    /// organization service (Decision 2) names no SDK namespace.
    /// </summary>
    [Fact]
    public void No_sdk_create_only_mark()
    {
        typeof(Xrmd.Pipeline.Merge.StandardUpsert)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .Where(m => m.GetParameters().Any(p => typeof(OrganizationRequest).IsAssignableFrom(p.ParameterType)))
            .Select(m => m.Name)
            .Should().BeEmpty();

        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Xrmd.Core", "OrganizationService.cs"));
        source.Should().NotContain("Microsoft.Xrm").And.NotContain("Microsoft.Crm");
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }

    /// <summary>
    /// Review Focus 3: in a change set, a Create and a CreateMultiple of an elastic table are refused with today's 400 and text (Learn:
    /// elastic tables do not support multi-record transactions), now by the check on the model request. An elastic
    /// CreateMultiple is fanned out at the edge before the model check, so its 400 comes from the per-row Create's Target branch; the
    /// Targets branch of the check is not reachable through the service's bulk entries.
    /// </summary>
    [Fact]
    public async Task Change_set_refuses_an_elastic_write_on_the_model()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await kit.EnsureElasticTableAsync();
        const string table = "new_crgelastic";
        var (service, changeSet) = TestServices.NewOrganizationServiceInChangeSet(fx.App.Services, fx.AdminObjectId);
        await using (changeSet)
        {
            await changeSet.BeginAsync(default);
            var expected = $"0x80040203|400|The elastic table '{table}' does not support transactions: it cannot be written in a change set.";

            var create = () => service.CreateAsync(new Entity(table) { ["new_name"] = $"osb-{_run}-cs" });
            var createFault = (await create.Should().ThrowAsync<XrmdFaultException>()).Which;
            $"0x{createFault.ErrorCode:X8}|{createFault.HttpStatus}|{createFault.Message}".Should().Be(expected);

            var bulk = () => service.ExecuteAsync(new CreateMultipleRequest
            {
                Targets = new EntityCollection([new Entity(table) { ["new_name"] = $"osb-{_run}-cs" }]) { EntityName = table },
            });
            var bulkFault = (await bulk.Should().ThrowAsync<XrmdFaultException>()).Which;
            $"0x{bulkFault.ErrorCode:X8}|{bulkFault.HttpStatus}|{bulkFault.Message}".Should().Be(expected);
        }
    }

    /// <summary>
    /// A caller that is not a member gets the 403 although the request carries a <c>RolePrivilege</c> with an undefined depth: the
    /// request crosses at the edge before the caller is resolved, and the mirror's read casts the depth by value without a range check
    /// (the core refuses it later, with its own 400), so the read raises no fault that could come before the 403.
    /// </summary>
    [Fact]
    public async Task Non_member_caller_is_refused_whatever_the_request_carries()
    {
        var outsider = TestServices.NewOrganizationService(fx.App.Services, Guid.Parse("0282da32-a96b-41b8-9c5c-4f0df33119e0"));
        var request = new AddPrivilegesRoleRequest
        {
            RoleId = Guid.NewGuid(),
            Privileges = [new RolePrivilege { PrivilegeName = "prvReadAccount", Depth = (PrivilegeDepth)99 }, null!],
        };

        var act = () => outsider.ExecuteAsync(request);

        var fault = (await act.Should().ThrowAsync<XrmdFaultException>()).Which;
        $"0x{fault.ErrorCode:X8}|{fault.HttpStatus}|{fault.Message}".Should().Be(
            "0x80072560|403|The user with ObjectId = 0282da32-a96b-41b8-9c5c-4f0df33119e0 is not a member of the organization (no systemuser found).");
    }
}
