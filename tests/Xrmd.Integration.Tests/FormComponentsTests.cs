using System.Data.Common;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Pipeline;
using Xrmd.Security;
using Xrmd.Solution;
using Xrmd.TestSupport;
using static Xrmd.Integration.Tests.SecurityTestHelper;

namespace Xrmd.Integration.Tests;

/// <summary>
/// Plan 3.5 UI-1b, task 1: the solution import fills <c>isdefault</c> and <c>formactivationstate</c> of a form, and
/// <c>RetrieveAppComponents</c> and <c>RetrieveUnpublished</c> answer over the SDK and the Web API.
/// </summary>
[Collection("real-export")]
public sealed partial class FormComponentsTests(XrmdFixture fx)
{
    private const string Api = "/api/data/v9.2/";

    /// <summary>
    /// An app module made over the SDK with two table components (written internally, as the import writes them): the
    /// RetrieveAppComponents tests need an app with components, not the import that usually makes them.
    /// </summary>
    private async Task<Guid> AppAsync()
    {
        var run = Guid.NewGuid().ToString("N")[..8];
        var app = await ServiceFor(fx, fx.AdminObjectId).CreateAsync(new Entity("appmodule") { ["name"] = "Components " + run, ["uniquename"] = "new_fc" + run });
        var store = fx.App.Services.GetRequiredService<IMetadataStore>();
        using var scope = fx.App.Services.CreateScope();
        var core = scope.ServiceProvider.GetRequiredService<CoreOperations>();
        foreach (var table in new[] { "account", "contact" })
            await TestEntities.InSessionAsync(fx.ConnectionString, s => core.ExecuteCoreAsync(new Microsoft.Xrm.Sdk.Messages.CreateRequest
            {
                Target = new Entity(AppModuleSchema.Component, Guid.NewGuid())
                {
                    ["appmoduleidunique"] = new EntityReference("appmodule", app),
                    ["componenttype"] = new OptionSetValue(AppModuleSchema.ComponentType.Entity),
                    ["objectid"] = store.GetEntity(table)!.MetadataId!.Value,
                    ["rootcomponentbehavior"] = new OptionSetValue(0),
                    ["ismetadata"] = true,
                    ["exempt"] = false,
                },
            }, Caller.Internal, s, default));
        return app;
    }

    /// <summary>A main form of <c>account</c> made over the SDK.</summary>
    private Task<Guid> NewFormAsync() => ServiceFor(fx, fx.AdminObjectId).CreateAsync(new Entity("systemform")
    {
        ["name"] = "Unpublished " + Guid.NewGuid().ToString("N")[..6], ["objecttypecode"] = "account", ["type"] = new OptionSetValue(2),
        ["formxml"] = "<form><tabs /></form>", ["formactivationstate"] = new OptionSetValue(1),
    });

    private async Task<HttpResponseMessage> GetAsync(string path, Guid objectId)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, Api + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(objectId, fx.BaseUrl));
        return await fx.Client.SendAsync(req);
    }

    private static string AppFilter(Guid app) => $"_appmoduleidunique_value eq {app}";

    private async Task<HashSet<Guid>> ComponentIdsAsync(Guid app)
    {
        var res = await GetAsync($"appmodulecomponents?$filter={AppFilter(app)}&$select=appmodulecomponentid", fx.AdminObjectId);
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return JsonNode.Parse(text)!["value"]!.AsArray().Select(r => r!["appmodulecomponentid"]!.GetValue<Guid>()).ToHashSet();
    }

    [Fact]
    public async Task RetrieveAppComponents_returns_app_rows()
    {
        var app = await AppAsync();
        var expected = await ComponentIdsAsync(app);
        expected.Should().NotBeEmpty();

        // SDK.
        var sdk = (RetrieveAppComponentsResponse)await ServiceFor(fx, fx.AdminObjectId).ExecuteAsync(new RetrieveAppComponentsRequest { AppModuleId = app });
        sdk.AppComponents.Entities.Select(e => e.Id).ToHashSet().Should().BeEquivalentTo(expected);
        sdk.AppComponents.Entities.Should().OnlyContain(e => e.LogicalName == "appmodulecomponent");

        // Web API.
        var res = await GetAsync($"RetrieveAppComponents(AppModuleId={app})", fx.AdminObjectId);
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, text);
        var body = JsonNode.Parse(text)!;
        body["@odata.context"]!.GetValue<string>().Should().Contain("crmbaseentity");
        body["value"]!.AsArray().Select(r => r!["appmodulecomponentid"]!.GetValue<Guid>()).ToHashSet().Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task RetrieveAppComponents_needs_read_on_appmodule()
    {
        var app = await AppAsync();
        var oid = Guid.NewGuid();
        await CreateUserAsync(fx, await RootBusinessUnitAsync(fx), oid); // no role

        var res = await GetAsync($"RetrieveAppComponents(AppModuleId={app})", oid);

        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
        var act = async () => await ServiceFor(fx, oid).ExecuteAsync(new RetrieveAppComponentsRequest { AppModuleId = app });
        (await act.Should().ThrowAsync<XrmdFaultException>()).Which.HttpStatus.Should().Be(403);
    }

    [Fact]
    public async Task RetrieveAppComponents_needs_only_read_on_appmodule()
    {
        var app = await AppAsync();
        var expected = await ComponentIdsAsync(app);
        var oid = Guid.NewGuid();
        var user = await CreateUserAsync(fx, await RootBusinessUnitAsync(fx), oid);
        var read = SdkPrivilegeNames.For(AccessRights.ReadAccess, fx.App.Services.GetRequiredService<IMetadataStore>().GetEntity("appmodule")!);
        await GrantAsync(fx, user, team: false, (read, DepthMask.Global)); // nothing on appmodulecomponent

        var denied = await GetAsync($"appmodulecomponents?$select=appmodulecomponentid", oid);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the role gives no read on appmodulecomponent");

        var res = await GetAsync($"RetrieveAppComponents(AppModuleId={app})", oid);
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, text);
        JsonNode.Parse(text)!["value"]!.AsArray().Select(r => r!["appmodulecomponentid"]!.GetValue<Guid>()).ToHashSet().Should().BeEquivalentTo(expected);
        var sdk = (RetrieveAppComponentsResponse)await ServiceFor(fx, oid).ExecuteAsync(new RetrieveAppComponentsRequest { AppModuleId = app });
        sdk.AppComponents.Entities.Select(e => e.Id).ToHashSet().Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task RetrieveUnpublished_returns_published_row()
    {
        var id = await NewFormAsync();

        var sdk = (RetrieveUnpublishedResponse)await ServiceFor(fx, fx.AdminObjectId).ExecuteAsync(
            new RetrieveUnpublishedRequest { Target = new EntityReference("systemform", id), ColumnSet = new ColumnSet("name", "formactivationstate") });
        sdk.Entity.Id.Should().Be(id);
        sdk.Entity["formactivationstate"].Should().BeOfType<OptionSetValue>();
        sdk.Entity.Attributes.Keys.Should().BeSubsetOf(["name", "formactivationstate", "systemformid"], "only the ColumnSet comes back");
        sdk.Entity.Contains("formxml").Should().BeFalse();

        var res = await GetAsync($"systemforms({id})/Microsoft.Dynamics.CRM.RetrieveUnpublished()?$select=name", fx.AdminObjectId);
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, text);
        var body = JsonNode.Parse(text)!;
        body["name"]!.GetValue<string>().Should().Be(sdk.Entity.GetAttributeValue<string>("name"));
        body.AsObject().Select(p => p.Key).Should().NotContain("formxml", "only $select comes back");

        var missing = await GetAsync($"systemforms({Guid.NewGuid()})/Microsoft.Dynamics.CRM.RetrieveUnpublished()", fx.AdminObjectId);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound, await missing.Content.ReadAsStringAsync());
        var absent = async () => await ServiceFor(fx, fx.AdminObjectId).ExecuteAsync(
            new RetrieveUnpublishedRequest { Target = new EntityReference("systemform", Guid.NewGuid()), ColumnSet = new ColumnSet("name") });
        (await absent.Should().ThrowAsync<XrmdFaultException>()).Which.HttpStatus.Should().Be(404);
    }

    [Fact]
    public async Task RetrieveUnpublished_refuses_other_tables()
    {
        var account = await ServiceFor(fx, fx.AdminObjectId).CreateAsync(new Entity("account") { ["name"] = "Unpublished " + Guid.NewGuid().ToString("N")[..6] });

        var act = async () => await ServiceFor(fx, fx.AdminObjectId).ExecuteAsync(
            new RetrieveUnpublishedRequest { Target = new EntityReference("account", account), ColumnSet = new ColumnSet("name") });
        (await act.Should().ThrowAsync<XrmdFaultException>()).Which.HttpStatus.Should().Be(400);

        var res = await GetAsync($"accounts({account})/Microsoft.Dynamics.CRM.RetrieveUnpublished()", fx.AdminObjectId);
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        text.Should().Contain("0x80040203");
    }
}

/// <summary>
/// Plan 3.5 UI-1b, task 1: an organization seeded before the two <c>systemform</c> columns (the plan 3.2 upgrade path of a seeded
/// table) gets them at startup, and its existing forms get the defaults (not default, active).
/// </summary>
[Collection("xrmd")]
public sealed class SystemFormSeedUpgradeTests(XrmdFixture fx) : IAsyncLifetime
{
    private static readonly SeedOptions Options = new(XrmdFixture.OrgName, Guid.NewGuid(), Guid.NewGuid(), "Ada");
    private IDbConnectionFactory _factory = null!;
    private string _database = null!;

    public async Task InitializeAsync()
    {
        _database = "xrmd_form_" + Guid.NewGuid().ToString("N");
        await TestProvider.CreateDatabaseAsync(fx.ConnectionString, _database);
        _factory = TestProvider.Factory(TestProvider.WithDatabase(fx.ConnectionString, _database));
        await new SchemaMigrator(_factory).MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        await TestProvider.DropDatabaseAsync(fx.ConnectionString, _database);
    }

    private async Task<MetadataStore> NewStoreAsync()
    {
        var store = new MetadataStore(_factory);
        await store.LoadAsync();
        return store;
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var conn = await _factory.OpenAsync();
        await using var cmd = TestSql.Command(conn, sql);
        var result = await cmd.ExecuteScalarAsync();
        return result is DBNull ? null : result;
    }

    [Fact]
    public async Task Existing_org_gets_systemform_columns_at_startup()
    {
        await new SystemSeed(await NewStoreAsync(), _factory).EnsureAsync(Options);
        await ScalarAsync("DELETE FROM meta.attribute WHERE entity_logical_name = 'systemform' AND logical_name IN ('isdefault', 'formactivationstate')");
        await ScalarAsync(TestSql.Dialect.DropColumns("data.systemform", ["isdefault", "formactivationstate"]));
        var stale = await NewStoreAsync();
        stale.GetEntity("systemform")!.Attributes.Should().NotContain(a => a.LogicalName == "isdefault");
        // A form made before the columns.
        await ScalarAsync("""
            INSERT INTO data.systemform (systemformid, name, objecttypecode, type, createdon, modifiedon)
            VALUES (NEWID(), N'old form', N'account', 2, SYSUTCDATETIME(), SYSUTCDATETIME())
            """);

        await new SystemSeed(stale, _factory).EnsureAsync(Options);

        foreach (var store in new[] { stale, await NewStoreAsync() })
            foreach (var column in new[] { "isdefault", "formactivationstate" })
                store.GetEntity("systemform")!.Attributes.Should().Contain(a => a.LogicalName == column, column);
        Convert.ToInt32(await ScalarAsync("SELECT COUNT(*) FROM data.systemform WHERE isdefault IS NULL OR formactivationstate IS NULL")).Should().Be(0);
        (await ScalarAsync("SELECT formactivationstate FROM data.systemform WHERE name = N'old form'")).Should().Be(1);
        (await ScalarAsync("SELECT CAST(isdefault AS int) FROM data.systemform WHERE name = N'old form'")).Should().Be(0);
    }
}
