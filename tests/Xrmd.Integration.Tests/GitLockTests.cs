using System.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin.Git;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Security;
using Xrmd.Solution;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>Plan X.17c, task 2: the edit session lock is enforced on every component change, and can be asked about, on the run's engine.</summary>
public sealed class GitLockTests(GitSessionFixture fx) : GitLockTestsBase(fx), IClassFixture<GitSessionFixture>;

/// <summary>The same tests on PostgreSQL.</summary>
[Trait("Category", "Postgres")]
public sealed class GitLockPostgresTests(GitSessionPostgresFixture fx) : GitLockTestsBase(fx), IClassFixture<GitSessionPostgresFixture>;

public abstract class GitLockTestsBase(GitSessionFixture fx) : IAsyncLifetime
{
    private const string Token = "ghp_SECRET_token_value_0123456789";
    private const string Api = "/api/data/v9.2/";

    private readonly string _tag = "gl" + Guid.NewGuid().ToString("N")[..8];
    private long _eventBaseline;
    private readonly List<string> _tables = [];

    private Guid AdminOid => fx.Inner.AdminObjectId;
    private IServiceProvider Services => fx.Keyed.Services;
    private IDbConnectionFactory Factory => Services.GetRequiredService<IDbConnectionFactory>();

    // ---- plumbing ------------------------------------------------------------------------------------------------------------

    private async Task<T> InSessionAsync<T>(Func<DataSession, Task<T>> work)
    {
        await using var conn = await Factory.OpenAsync(default);
        return await work(new DataSession(conn, null));
    }

    private async Task<object?> ScalarAsync(string sql, params (string Name, object Value)[] parameters) =>
        await InSessionAsync(async s =>
        {
            await using var cmd = s.Command(sql);
            foreach (var (name, value) in parameters) cmd.AddParameter(name, value is Guid ? DbType.Guid : DbType.String, value);
            var result = await cmd.ExecuteScalarAsync(default);
            return result is DBNull ? null : result;
        });

    private async Task ExecAsync(string sql, params (string Name, object Value)[] parameters) =>
        await InSessionAsync(async s =>
        {
            await using var cmd = s.Command(sql);
            foreach (var (name, value) in parameters) cmd.AddParameter(name, value is Guid ? DbType.Guid : value is long ? DbType.Int64 : DbType.String, value);
            await cmd.ExecuteNonQueryAsync(default);
            return 0;
        });

    public async Task InitializeAsync()
    {
        _eventBaseline = Convert.ToInt64(await ScalarAsync("SELECT COALESCE(MAX(eventid), 0) FROM meta.git_event"));
        await ExecAsync("UPDATE meta.organization_profile SET kind = NULL");
        fx.Host.ProtectedFlag = true;
        fx.Host.Down = false;
        fx.Host.AuthRefused = false;
    }

    public async Task DisposeAsync()
    {
        await ExecAsync("DELETE FROM meta.git_binding WHERE solution LIKE @p", ("@p", _tag + "%"));
        foreach (var table in _tables)
            await TestServices.NewOrganizationService(Services, AdminOid).ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.DeleteEntityRequest { LogicalName = table });
        await ExecAsync("DELETE FROM meta.git_event WHERE eventid > @b", ("@b", _eventBaseline));
    }

    private Xrmd.Core.OrganizationService Admin => TestServices.NewOrganizationService(Services, AdminOid);

    private async Task<string> CreateSolutionAsync(string suffix)
    {
        var name = _tag + "_" + suffix;
        await Admin.CreateAsync(new Entity("solution")
        {
            ["uniquename"] = name, ["friendlyname"] = name, ["version"] = "1.0.0.0",
            ["publisherid"] = new EntityReference("publisher", SystemSeed.DefaultPublisherId),
        });
        return name;
    }

    private async Task BindAsync(string solution)
    {
        var res = await SendAsync(HttpMethod.Put, "/authoring/git/bindings/" + solution, AdminOid, new
        {
            remote = "https://github.com/acme/app.git", credential = new { kind = "token", token = Token },
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Guid oid, object? body = null)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(oid, fx.Inner.BaseUrl));
        if (body is string json) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        else if (body is not null) req.Content = JsonContent.Create(body);
        return fx.KeyedClient.SendAsync(req);
    }

    private static async Task<JsonNode> JsonAsync(HttpResponseMessage res, HttpStatusCode expected)
    {
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, text);
        return JsonNode.Parse(text)!;
    }

    private static async Task<string> ErrorAsync(HttpResponseMessage res, HttpStatusCode expected) =>
        (await JsonAsync(res, expected))["error"]!["message"]!.GetValue<string>();

    private async Task StartAsync(string solution, Guid oid) =>
        await JsonAsync(await SendAsync(HttpMethod.Post, "/authoring/git/sessions/" + solution, oid), HttpStatusCode.Created);

    /// <summary>
    /// A user (named <c>U{8 hex}@example.com</c>) with the standard roles <paramref name="roles"/> and, with <paramref name="gitSession"/>, a role
    /// of its own holding <c>prvXrmvGitSession</c>: its user id, Entra object id and name.
    /// </summary>
    private async Task<(Guid UserId, Guid Oid, string Name)> UserAsync(bool gitSession, params Guid[] roles)
    {
        var (userId, oid) = (Guid.NewGuid(), Guid.NewGuid());
        var name = "U" + userId.ToString("N")[..8] + "@example.com";
        await InSessionAsync(async s =>
        {
            var (bu, _) = (await s.RootBusinessUnitAsync(default))!.Value;
            var now = s.Dialect.UtcNow;
            async Task Exec(string sql, params (string, object)[] ps)
            {
                await using var cmd = s.Command(sql);
                foreach (var (n, v) in ps) cmd.AddParameter(n, v is bool ? DbType.Boolean : v is int ? DbType.Int32 : v is Guid ? DbType.Guid : DbType.String, v);
                await cmd.ExecuteNonQueryAsync();
            }
            async Task Assign(Guid role) => await Exec($"""
                INSERT INTO data.systemuserroles (systemuserrolesid, systemuserid, roleid, createdon, modifiedon, statecode, statuscode)
                VALUES (@id, @user, @role, {now}, {now}, 0, 1)
                """, ("@id", Guid.NewGuid()), ("@user", userId), ("@role", role));
            await Exec($"""
                INSERT INTO data.systemuser (systemuserid, fullname, domainname, azureactivedirectoryobjectid, businessunitid, isdisabled,
                    owningbusinessunit, createdon, createdby, modifiedon, modifiedby, statecode, statuscode)
                VALUES (@id, @name, @name, @oid, @bu, @disabled, @bu, {now}, @id, {now}, @id, 0, 1)
                """, ("@id", userId), ("@name", name), ("@oid", oid), ("@bu", bu), ("@disabled", false));
            var own = Guid.NewGuid();
            await Exec($"""
                INSERT INTO data.role (roleid, name, businessunitid, isinherited, owningbusinessunit, createdon, modifiedon, statecode, statuscode)
                VALUES (@id, @name, @bu, @inh, @bu, {now}, {now}, 0, 1)
                """, ("@id", own), ("@name", "r" + own.ToString("N")[..8]), ("@bu", bu), ("@inh", 1));
            if (gitSession)
                await Exec($"""
                    INSERT INTO data.roleprivileges (roleprivilegesid, roleid, privilegeid, privilegedepthmask, createdon, modifiedon, statecode, statuscode)
                    VALUES (@id, @role, @priv, @depth, {now}, {now}, 0, 1)
                    """, ("@id", Guid.NewGuid()), ("@role", own), ("@priv", PrivilegeNames.IdOf(PrivilegeNames.GitSession)), ("@depth", (int)DepthMask.Global));
            await Assign(own);
            foreach (var role in roles) await Assign(role);
            return 0;
        });
        Services.GetRequiredService<SecurityCache>().Invalidate();
        return (userId, oid, name);
    }

    private Task<(Guid UserId, Guid Oid, string Name)> CustomizerAsync(bool gitSession = false) => UserAsync(gitSession, StandardRoles.SystemCustomizer);

    /// <summary>The components of a solution: a main form and a view of account, a web resource, and a table of its own with one column.</summary>
    private sealed record Components(string Solution, Guid Form, Guid View, Guid WebResource, string Table, string Column, Guid TableForm);

    private async Task<Guid> CreateInAsync(string solution, Entity target)
    {
        var create = new Microsoft.Xrm.Sdk.Messages.CreateRequest { Target = target };
        create["SolutionUniqueName"] = solution;
        return (Guid)(await Admin.ExecuteAsync(create)).Results["id"];
    }

    private async Task<Components> SolutionWithComponentsAsync(string suffix, bool bind = true)
    {
        var solution = await CreateSolutionAsync(suffix);
        if (bind) await BindAsync(solution);
        var form = await CreateInAsync(solution, new Entity("systemform")
        {
            ["name"] = "Form " + _tag, ["objecttypecode"] = "account", ["type"] = new OptionSetValue(2), ["formxml"] = "<form><tabs /></form>",
        });
        var view = await CreateInAsync(solution, new Entity("savedquery")
        {
            ["name"] = "View " + _tag, ["returnedtypecode"] = "account", ["querytype"] = 0, ["isdefault"] = false,
            ["fetchxml"] = "<fetch><entity name=\"account\"><attribute name=\"name\" /></entity></fetch>",
            ["layoutxml"] = "<grid name=\"resultset\" object=\"1\" jump=\"name\" select=\"1\" icon=\"1\" preview=\"1\"><row name=\"result\" id=\"accountid\"><cell name=\"name\" width=\"300\" /></row></grid>",
        });
        var webResource = await CreateInAsync(solution, new Entity("webresource")
        {
            ["name"] = "gl_/" + _tag + "/" + suffix + ".js", ["displayname"] = "script", ["webresourcetype"] = new OptionSetValue(3),
            ["content"] = Convert.ToBase64String("/* one */"u8.ToArray()),
        });
        var table = ("new_" + _tag + Guid.NewGuid().ToString("N")[..4]).ToLowerInvariant();
        await Admin.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.CreateEntityRequest
        {
            Entity = TestHelpers.Entity(table, table, "Table " + table),
            PrimaryAttribute = new Microsoft.Xrm.Sdk.Metadata.StringAttributeMetadata
            {
                LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = TestHelpers.Label("Name"),
            },
            SolutionUniqueName = solution,
        });
        _tables.Add(table);
        const string column = "new_note";
        await Admin.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.CreateAttributeRequest
        {
            EntityName = table,
            Attribute = new Microsoft.Xrm.Sdk.Metadata.StringAttributeMetadata
            {
                LogicalName = column, SchemaName = "new_Note", MaxLength = 100, DisplayName = TestHelpers.Label("Note"),
            },
        });
        // A form of the table that is a component of Default only: it is locked with its table.
        var tableForm = await Admin.CreateAsync(new Entity("systemform")
        {
            ["name"] = "Table form " + _tag, ["objecttypecode"] = table, ["type"] = new OptionSetValue(2), ["formxml"] = "<form><tabs /></form>",
        });
        return new Components(solution, form, view, webResource, table, column, tableForm);
    }

    private Task<object?> FormXmlAsync(Guid form) => ScalarAsync("SELECT formxml FROM data.systemform WHERE systemformid = @id", ("@id", form));

    private Task<object?> ViewNameAsync(Guid view) => ScalarAsync("SELECT name FROM data.savedquery WHERE savedqueryid = @id", ("@id", view));

    private Task<object?> WebResourceContentAsync(Guid id) => ScalarAsync("SELECT content FROM data.webresource WHERE webresourceid = @id", ("@id", id));

    private Task<HttpResponseMessage> PatchFormAsync(Components c, Guid oid, string tab, Guid? form = null) =>
        SendAsync(HttpMethod.Patch, $"{Api}systemforms({form ?? c.Form})", oid, new { formxml = $"<form><tabs><tab name=\"{tab}\" /></tabs></form>" });

    private Task<HttpResponseMessage> PatchViewAsync(Components c, Guid oid, string name) =>
        SendAsync(HttpMethod.Patch, $"{Api}savedqueries({c.View})", oid, new { name });

    private Task<HttpResponseMessage> PatchWebResourceAsync(Components c, Guid oid, string content) =>
        SendAsync(HttpMethod.Patch, $"{Api}webresourceset({c.WebResource})", oid, new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)) });

    private Task<HttpResponseMessage> RelabelColumnAsync(Components c, Guid oid, string label) =>
        SendAsync(HttpMethod.Put, $"{Api}EntityDefinitions(LogicalName='{c.Table}')/Attributes(LogicalName='{c.Column}')", oid, $$"""
            { "@odata.type": "Microsoft.Dynamics.CRM.StringAttributeMetadata", "LogicalName": "{{c.Column}}",
              "DisplayName": { "LocalizedLabels": [ { "Label": "{{label}}", "LanguageCode": 1033 } ] } }
            """);

    private async Task<object?> ColumnLabelAsync(Components c) =>
        ((Microsoft.Xrm.Sdk.Messages.RetrieveAttributeResponse)await Admin.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.RetrieveAttributeRequest
        {
            EntityLogicalName = c.Table, LogicalName = c.Column,
        })).AttributeMetadata.DisplayName.UserLocalizedLabel?.Label;

    private async Task<IReadOnlyList<GitCommitQueueRow>> QueueAsync(string solution) =>
        await InSessionAsync(async s =>
        {
            var binding = (await new GitBindingStore().GetAsync(s, solution, default))!;
            var active = await new GitSessionStore().GetActiveAsync(s, binding.SolutionId, default);
            return active is null ? [] : await new GitCommitQueueStore().ListAsync(s, active.SessionId, default);
        });

    private Task<IReadOnlyList<GitEvent>> MyEventsAsync() =>
        InSessionAsync(async s => (IReadOnlyList<GitEvent>)(await new GitEventLog().ListAsync(s, null, 1000, default))
            .Where(e => e.EventId > _eventBaseline).ToList());

    private static void ShouldBeTheLockRefusal(string message, string solution, string owner) =>
        message.Should().Be($"the solution {solution} is in an edit session of {owner}");

    // ---- enforcement ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Owner_change_is_accepted()
    {
        var c = await SolutionWithComponentsAsync("owner");
        var owner = await CustomizerAsync(gitSession: true);
        await StartAsync(c.Solution, owner.Oid);

        (await PatchFormAsync(c, owner.Oid, "mine")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await PatchViewAsync(c, owner.Oid, "Mine")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await PatchWebResourceAsync(c, owner.Oid, "/* mine */")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var relabel = await RelabelColumnAsync(c, owner.Oid, "Mine");
        relabel.StatusCode.Should().Be(HttpStatusCode.NoContent, await relabel.Content.ReadAsStringAsync());
        (await PatchFormAsync(c, owner.Oid, "mine", c.TableForm)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        ((string)(await FormXmlAsync(c.Form))!).Should().Contain("mine");
        (await ViewNameAsync(c.View)).Should().Be("Mine");
        (await QueueAsync(c.Solution)).Should().ContainSingle().Which.State.Should().Be(GitQueueStates.Pending);
        (await MyEventsAsync()).Should().NotContain(e => e.Kind == GitEventKinds.LockRefused);
    }

    [Fact]
    public async Task Other_user_web_api_write_is_refused()
    {
        var c = await SolutionWithComponentsAsync("other");
        var owner = await CustomizerAsync(gitSession: true);
        var other = await CustomizerAsync();
        await StartAsync(c.Solution, owner.Oid);
        var (formXml, viewName, content, label) = (await FormXmlAsync(c.Form), await ViewNameAsync(c.View), await WebResourceContentAsync(c.WebResource), await ColumnLabelAsync(c));
        var tableFormXml = await FormXmlAsync(c.TableForm);

        ShouldBeTheLockRefusal(await ErrorAsync(await PatchFormAsync(c, other.Oid, "theirs"), HttpStatusCode.Conflict), c.Solution, owner.Name);
        ShouldBeTheLockRefusal(await ErrorAsync(await PatchViewAsync(c, other.Oid, "Theirs"), HttpStatusCode.Conflict), c.Solution, owner.Name);
        ShouldBeTheLockRefusal(await ErrorAsync(await PatchWebResourceAsync(c, other.Oid, "/* theirs */"), HttpStatusCode.Conflict), c.Solution, owner.Name);
        ShouldBeTheLockRefusal(await ErrorAsync(await RelabelColumnAsync(c, other.Oid, "Theirs"), HttpStatusCode.Conflict), c.Solution, owner.Name);
        ShouldBeTheLockRefusal(await ErrorAsync(await PatchFormAsync(c, other.Oid, "theirs", c.TableForm), HttpStatusCode.Conflict), c.Solution, owner.Name);

        // Nothing was written, and nothing was queued.
        (await FormXmlAsync(c.Form)).Should().Be(formXml);
        (await FormXmlAsync(c.TableForm)).Should().Be(tableFormXml);
        (await ViewNameAsync(c.View)).Should().Be(viewName);
        (await WebResourceContentAsync(c.WebResource)).Should().Be(content);
        (await ColumnLabelAsync(c)).Should().Be(label);
        (await QueueAsync(c.Solution)).Should().BeEmpty();
    }

    [Fact]
    public async Task Admin_is_refused_and_can_break()
    {
        var c = await SolutionWithComponentsAsync("admin");
        var owner = await CustomizerAsync(gitSession: true);
        await StartAsync(c.Solution, owner.Oid);
        var formXml = await FormXmlAsync(c.Form);

        ShouldBeTheLockRefusal(await ErrorAsync(await PatchFormAsync(c, AdminOid, "admin"), HttpStatusCode.Conflict), c.Solution, owner.Name);
        (await FormXmlAsync(c.Form)).Should().Be(formXml);

        (await SendAsync(HttpMethod.Post, "/authoring/git/sessions/" + c.Solution + "/break", AdminOid)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PatchFormAsync(c, AdminOid, "admin")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        ((string)(await FormXmlAsync(c.Form))!).Should().Contain("admin");
    }

    [Fact]
    public async Task Change_outside_locked_solutions_unaffected()
    {
        var locked = await SolutionWithComponentsAsync("locked");
        var free = await SolutionWithComponentsAsync("free", bind: false);
        var owner = await CustomizerAsync(gitSession: true);
        var other = await CustomizerAsync();
        await StartAsync(locked.Solution, owner.Oid);

        (await PatchFormAsync(free, other.Oid, "free")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await PatchViewAsync(free, other.Oid, "Free")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await PatchWebResourceAsync(free, other.Oid, "/* free */")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RelabelColumnAsync(free, other.Oid, "Free")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await PatchFormAsync(free, other.Oid, "free", free.TableForm)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await QueueAsync(locked.Solution)).Should().BeEmpty();
    }

    [Fact]
    public async Task Change_without_a_caller_is_refused_only_for_locked_components()
    {
        var locked = await SolutionWithComponentsAsync("nocaller");
        var free = await SolutionWithComponentsAsync("nocallerfree", bind: false);
        var owner = await CustomizerAsync(gitSession: true);
        await StartAsync(locked.Solution, owner.Oid);
        var tracker = Services.GetRequiredService<SolutionComponentTracker>();

        async Task MarkAsync(Guid form)
        {
            await using var conn = await Factory.OpenAsync(default);
            await using var tx = await conn.BeginTransactionAsync(default);
            await tracker.MarkChangedAsync(new DataSession(conn, tx), ComponentType.SystemForm, form, default);
            await tx.CommitAsync(default);
        }

        // A system job (no scope): refused for the locked solution, free elsewhere.
        var refused = async () => await MarkAsync(locked.Form);
        (await refused.Should().ThrowAsync<XrmdFaultException>()).Which.HttpStatus.Should().Be(409);
        await MarkAsync(free.Form);

        // The commit worker and the cancel of that session are never refused; the owner neither. The cancel of another session is.
        var sessionId = await InSessionAsync(async s =>
            (await new GitSessionStore().GetActiveAsync(s, (await new GitBindingStore().GetAsync(s, locked.Solution, default))!.SolutionId, default))!.SessionId);
        using (GitCallerScope.Begin(null, GitCallerKind.Worker)) await MarkAsync(locked.Form);
        using (GitCallerScope.Begin(null, GitCallerKind.Cancel, sessionId)) await MarkAsync(locked.Form);
        using (GitCallerScope.Begin(null, GitCallerKind.Cancel, Guid.NewGuid()))
            (await refused.Should().ThrowAsync<XrmdFaultException>()).Which.HttpStatus.Should().Be(409);
        using (GitCallerScope.Begin(null, GitCallerKind.Cancel))
            (await refused.Should().ThrowAsync<XrmdFaultException>()).Which.HttpStatus.Should().Be(409);
        using (GitCallerScope.Begin(owner.UserId, GitCallerKind.User)) await MarkAsync(locked.Form);
        using (GitCallerScope.Begin(Guid.NewGuid(), GitCallerKind.User))
            (await refused.Should().ThrowAsync<XrmdFaultException>()).Which.HttpStatus.Should().Be(409);
    }

    [Fact]
    public async Task Worker_snapshot_not_refused()
    {
        var c = await SolutionWithComponentsAsync("worker");
        var owner = await CustomizerAsync(gitSession: true);
        await StartAsync(c.Solution, owner.Oid);
        (await PatchFormAsync(c, owner.Oid, "worker")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var session = await InSessionAsync(async s =>
            (await new GitSessionStore().GetActiveAsync(s, (await new GitBindingStore().GetAsync(s, c.Solution, default))!.SolutionId, default))!);

        var worker = ActivatorUtilities.CreateInstance<GitCommitProcessor>(Services, TimeProvider.System, new NoFinisher());
        (await worker.RunOnceAsync(default)).Should().BeGreaterThan(0);

        var rows = await InSessionAsync(s => new GitCommitQueueStore().ListAsync(s, session.SessionId, default));
        rows.Should().ContainSingle().Which.State.Should().Be(GitQueueStates.Done);
        fx.Host.Head(session.Branch).Should().NotBe(session.BaseCommit, "the worker committed the owner's change");
        (await MyEventsAsync()).Should().NotContain(e => e.Kind == GitEventKinds.LockRefused);
    }

    private sealed class NoFinisher : IGitSessionFinisher
    {
        public Task CompleteAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task Import_touching_locked_component_refused_before_write()
    {
        var c = await SolutionWithComponentsAsync("imported");
        // Another solution holding the locked web resource and a web resource of its own, exported, then removed from the organization.
        var carrier = await CreateSolutionAsync("carrier");
        await Admin.ExecuteAsync(new AddSolutionComponentRequest
        {
            ComponentId = c.WebResource, ComponentType = ComponentType.WebResource, SolutionUniqueName = carrier, AddRequiredComponents = false,
        });
        var ownResource = await CreateInAsync(carrier, new Entity("webresource")
        {
            ["name"] = "gl_/" + _tag + "/carrier.js", ["displayname"] = "carrier", ["webresourcetype"] = new OptionSetValue(3),
            ["content"] = Convert.ToBase64String("/* carrier */"u8.ToArray()),
        });
        var zip = ((ExportSolutionResponse)await Admin.ExecuteAsync(new ExportSolutionRequest { SolutionName = carrier, Managed = false })).ExportSolutionFile;
        await Admin.DeleteAsync("webresource", ownResource);
        var carrierId = (Guid)(await ScalarAsync("SELECT solutionid FROM data.solution WHERE uniquename = @n", ("@n", carrier)))!;
        await Admin.DeleteAsync("solution", carrierId);

        var owner = await CustomizerAsync(gitSession: true);
        await StartAsync(c.Solution, owner.Oid);
        var content = await WebResourceContentAsync(c.WebResource);

        var body = $$"""{ "CustomizationFile": "{{Convert.ToBase64String(zip)}}", "OverwriteUnmanagedCustomizations": true, "PublishWorkflows": false }""";
        ShouldBeTheLockRefusal(await ErrorAsync(await SendAsync(HttpMethod.Post, Api + "ImportSolution", AdminOid, body), HttpStatusCode.Conflict), c.Solution, owner.Name);

        (await ScalarAsync("SELECT COUNT(*) FROM data.solution WHERE uniquename = @n", ("@n", carrier))).Should().Be(0, "the import wrote nothing");
        (await ScalarAsync("SELECT COUNT(*) FROM data.webresource WHERE webresourceid = @id", ("@id", ownResource))).Should().Be(0);
        (await WebResourceContentAsync(c.WebResource)).Should().Be(content);
        (await MyEventsAsync()).Should().Contain(e => e.Kind == GitEventKinds.LockRefused && e.Solution == c.Solution && e.Detail.Contains("solution import"),
            "the import was refused by its check before the apply, not by the change hook during it");

        // The cancel's own import (Task 3) runs under the cancel scope of the session: the same file is not refused.
        var (ops, executor) = TestServices.NewCore(Services);
        var importer = TestServices.NewImporter(Services, ops, executor);
        var caller = await TestServices.CallerAsync(Services, AdminOid);
        var sessionId = await InSessionAsync(async s =>
            (await new GitSessionStore().GetActiveAsync(s, (await new GitBindingStore().GetAsync(s, c.Solution, default))!.SolutionId, default))!.SessionId);
        using (GitCallerScope.Begin(caller.UserId, GitCallerKind.Cancel, Guid.NewGuid()))
        {
            var other = () => importer.ImportInOwnTransactionAsync(caller, zip, new ImportOptions(null, OverwriteUnmanagedCustomizations: true, PublishWorkflows: false), default);
            (await other.Should().ThrowAsync<XrmdFaultException>("the cancel of another session passes that session's lock only")).Which.HttpStatus.Should().Be(409);
        }
        using (GitCallerScope.Begin(caller.UserId, GitCallerKind.Cancel, sessionId))
            await importer.ImportInOwnTransactionAsync(caller, zip, new ImportOptions(null, OverwriteUnmanagedCustomizations: true, PublishWorkflows: false), default);
        (await ScalarAsync("SELECT COUNT(*) FROM data.solution WHERE uniquename = @n", ("@n", carrier))).Should().Be(1);
    }

    [Fact]
    public async Task Import_of_the_locked_solution_itself_is_refused_for_others()
    {
        var c = await SolutionWithComponentsAsync("self");
        var zip = ((ExportSolutionResponse)await Admin.ExecuteAsync(new ExportSolutionRequest { SolutionName = c.Solution, Managed = false })).ExportSolutionFile;
        var owner = await CustomizerAsync(gitSession: true);
        await StartAsync(c.Solution, owner.Oid);

        var body = $$"""{ "CustomizationFile": "{{Convert.ToBase64String(zip)}}", "OverwriteUnmanagedCustomizations": true, "PublishWorkflows": false }""";
        ShouldBeTheLockRefusal(await ErrorAsync(await SendAsync(HttpMethod.Post, Api + "ImportSolution", AdminOid, body), HttpStatusCode.Conflict), c.Solution, owner.Name);
    }

    /// <summary>A file updating the web resource of <paramref name="c"/> (a solution carrying it, exported then removed); made before the session starts.</summary>
    private async Task<byte[]> CarrierFileAsync(Components c)
    {
        var carrier = await CreateSolutionAsync("carrier" + Guid.NewGuid().ToString("N")[..4]);
        await Admin.ExecuteAsync(new AddSolutionComponentRequest
        {
            ComponentId = c.WebResource, ComponentType = ComponentType.WebResource, SolutionUniqueName = carrier, AddRequiredComponents = false,
        });
        var zip = ((ExportSolutionResponse)await Admin.ExecuteAsync(new ExportSolutionRequest { SolutionName = carrier, Managed = false })).ExportSolutionFile;
        await Admin.DeleteAsync("solution", (Guid)(await ScalarAsync("SELECT solutionid FROM data.solution WHERE uniquename = @n", ("@n", carrier)))!);
        return zip;
    }

    /// <summary>Queues <c>ImportSolutionAsync</c> of <paramref name="zip"/> as <paramref name="oid"/>, runs the worker, returns the job's state, status and message.</summary>
    private async Task<(int State, int Status, string? Message)> QueuedImportAsync(byte[] zip, Guid oid)
    {
        var user = TestServices.NewOrganizationService(Services, oid);
        var queued = (ImportSolutionAsyncResponse)await user.ExecuteAsync(new ImportSolutionAsyncRequest { CustomizationFile = zip });
        var worker = new Xrmd.Pipeline.Async.AsyncOperationWorker(Services, Services.GetRequiredService<Xrmd.Pipeline.Async.AsyncOperationQueue>(),
            Microsoft.Extensions.Options.Options.Create(new Xrmd.Pipeline.PipelineOptions { AsyncPollInterval = TimeSpan.FromMilliseconds(100) }), null, TimeProvider.System);
        // A host's worker loop has no request around it: no caller until the job names its owner (the test's own flow carries a request scope).
        using (GitCallerScope.Begin(null, GitCallerKind.User))
            for (var i = 0; i < 5 && await worker.RunOnceAsync(default); i++) { }
        var row = await InSessionAsync(async s =>
        {
            await using var cmd = s.Command("SELECT statecode, statuscode, message FROM data.asyncoperation WHERE asyncoperationid = @id");
            cmd.AddParameter("@id", DbType.Guid, queued.AsyncOperationId);
            await using var rd = await cmd.ExecuteReaderAsync(CancellationToken.None);
            (await rd.ReadAsync()).Should().BeTrue("the job is still there");
            return (rd.GetInt32(0), rd.GetInt32(1), rd.IsDBNull(2) ? null : rd.GetString(2));
        });
        return row;
    }

    [Fact]
    public async Task Owner_queued_import_runs_as_the_owner_and_other_users_import_is_refused()
    {
        var c = await SolutionWithComponentsAsync("job");
        var owner = await CustomizerAsync(gitSession: true);
        var other = await CustomizerAsync();
        var zip = await CarrierFileAsync(c);
        await StartAsync(c.Solution, owner.Oid);

        var refused = await QueuedImportAsync(zip, other.Oid);
        refused.Status.Should().Be(31, "the job of another user fails");
        refused.Message.Should().Contain($"the solution {c.Solution} is in an edit session of {owner.Name}");

        var accepted = await QueuedImportAsync(zip, owner.Oid);
        accepted.Message.Should().NotContain("edit session");
        accepted.Status.Should().Be(30, "the session owner's own queued import is not locked out: " + accepted.Message);
    }

    [Fact]
    public async Task Web_api_delete_of_a_locked_component_by_another_user_is_refused()
    {
        var c = await SolutionWithComponentsAsync("delete");
        var owner = await CustomizerAsync(gitSession: true);
        var other = await CustomizerAsync();
        await StartAsync(c.Solution, owner.Oid);

        var res = await SendAsync(HttpMethod.Delete, $"{Api}savedqueries({c.View})", other.Oid);
        ShouldBeTheLockRefusal(await ErrorAsync(res, HttpStatusCode.Conflict), c.Solution, owner.Name);
        (await ViewNameAsync(c.View)).Should().NotBeNull("nothing was deleted");
        (await QueueAsync(c.Solution)).Should().BeEmpty();
        (await MyEventsAsync()).Should().Contain(e => e.Kind == GitEventKinds.LockRefused && e.Solution == c.Solution);

        (await SendAsync(HttpMethod.Delete, $"{Api}savedqueries({c.View})", owner.Oid)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ViewNameAsync(c.View)).Should().BeNull("the owner can delete it");
    }

    [Fact]
    public async Task Refusal_logs_lockRefused_event()
    {
        var c = await SolutionWithComponentsAsync("event");
        var owner = await CustomizerAsync(gitSession: true);
        var other = await CustomizerAsync();
        await StartAsync(c.Solution, owner.Oid);

        (await PatchFormAsync(c, other.Oid, "secretmarker")).StatusCode.Should().Be(HttpStatusCode.Conflict);

        var refused = (await MyEventsAsync()).Where(e => e.Kind == GitEventKinds.LockRefused).ToList();
        var e = refused.Should().ContainSingle(x => x.Solution == c.Solution).Which;
        e.UserId.Should().Be(other.UserId);
        e.Detail.Should().Contain(other.UserId.ToString("D")).And.Contain("componentType: " + ComponentType.SystemForm).And.NotContain("secretmarker");
    }

    // ---- queries -------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Lock_query_mine_and_other()
    {
        var c = await SolutionWithComponentsAsync("query");
        var free = await SolutionWithComponentsAsync("queryfree", bind: false);
        var owner = await CustomizerAsync(gitSession: true);
        var other = await CustomizerAsync();
        await StartAsync(c.Solution, owner.Oid);

        async Task<JsonNode> LockAsync(int type, Guid id, Guid oid) =>
            await JsonAsync(await SendAsync(HttpMethod.Get, $"/authoring/git/locks/{type}/{id}", oid), HttpStatusCode.OK);

        var mine = await LockAsync(ComponentType.SystemForm, c.Form, owner.Oid);
        mine["locked"]!.GetValue<bool>().Should().BeTrue();
        mine["solution"]!.GetValue<string>().Should().Be(c.Solution);
        mine["owner"]!.GetValue<string>().Should().Be(owner.Name);
        mine["mine"]!.GetValue<bool>().Should().BeTrue();

        var theirs = await LockAsync(ComponentType.SystemForm, c.Form, other.Oid);
        theirs["locked"]!.GetValue<bool>().Should().BeTrue();
        theirs["mine"]!.GetValue<bool>().Should().BeFalse();
        theirs["owner"]!.GetValue<string>().Should().Be(owner.Name);

        // Through the table: a form of a table the solution holds.
        (await LockAsync(ComponentType.SystemForm, c.TableForm, other.Oid))["locked"]!.GetValue<bool>().Should().BeTrue();
        (await LockAsync(ComponentType.WebResource, c.WebResource, AdminOid))["mine"]!.GetValue<bool>().Should().BeFalse();

        var unlocked = await LockAsync(ComponentType.SystemForm, free.Form, other.Oid);
        unlocked["locked"]!.GetValue<bool>().Should().BeFalse();
        unlocked["solution"].Should().BeNull();
        unlocked["owner"].Should().BeNull();
        unlocked["mine"]!.GetValue<bool>().Should().BeFalse();

        mine["state"]!.GetValue<string>().Should().Be("active");

        // While the session is cancelling, its owner is refused too: the lock is not theirs to use (final review M1).
        await ExecAsync("UPDATE meta.git_session SET state = 'cancelling' WHERE solutionid = (SELECT solutionid FROM meta.git_binding WHERE solution = @s) AND state = 'active'",
            ("@s", c.Solution));
        var cancelling = await LockAsync(ComponentType.SystemForm, c.Form, owner.Oid);
        cancelling["locked"]!.GetValue<bool>().Should().BeTrue();
        cancelling["mine"]!.GetValue<bool>().Should().BeFalse();
        cancelling["state"]!.GetValue<string>().Should().Be("cancelling");
        await ExecAsync("UPDATE meta.git_session SET state = 'active' WHERE solutionid = (SELECT solutionid FROM meta.git_binding WHERE solution = @s) AND state = 'cancelling'",
            ("@s", c.Solution));

        (await SendAsync(HttpMethod.Get, $"/authoring/git/locks/{ComponentType.SystemForm}/{c.Form}", (await UserAsync(false)).Oid)).StatusCode
            .Should().Be(HttpStatusCode.Forbidden, "the lock query is for customizers (prvReadSolution)");
        (await SendAsync(HttpMethod.Get, $"/authoring/git/locks/x/{c.Form}", other.Oid)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await SendAsync(HttpMethod.Get, $"/authoring/git/locks/{ComponentType.SystemForm}/not-a-guid", other.Oid)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Open_sessions_list()
    {
        var a = await CreateSolutionAsync("lista");
        var b = await CreateSolutionAsync("listb");
        await BindAsync(a);
        await BindAsync(b);
        var owner = await CustomizerAsync(gitSession: true);
        var other = await CustomizerAsync();
        await StartAsync(a, owner.Oid);
        await StartAsync(b, AdminOid);

        var list = (await JsonAsync(await SendAsync(HttpMethod.Get, "/authoring/git/sessions", other.Oid), HttpStatusCode.OK)).AsArray()
            .Where(n => n!["solution"]!.GetValue<string>().StartsWith(_tag, StringComparison.Ordinal)).ToList();
        list.Select(n => n!["solution"]!.GetValue<string>()).Should().BeEquivalentTo([a, b]);
        var first = list.Single(n => n!["solution"]!.GetValue<string>() == a)!;
        first["owner"]!.GetValue<string>().Should().Be(owner.Name);
        first["state"]!.GetValue<string>().Should().Be("active");
        first["startedOn"]!.GetValue<DateTime>().Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(2));

        (await SendAsync(HttpMethod.Post, "/authoring/git/sessions/" + b + "/break", AdminOid)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonAsync(await SendAsync(HttpMethod.Get, "/authoring/git/sessions", other.Oid), HttpStatusCode.OK)).AsArray()
            .Select(n => n!["solution"]!.GetValue<string>()).Should().Contain(a).And.NotContain(b);

        (await SendAsync(HttpMethod.Get, "/authoring/git/sessions", (await UserAsync(false)).Oid)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await fx.KeyedClient.GetAsync("/authoring/git/sessions")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ---- states (migration 0026) ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Cancelling_holds_the_lock_and_cancelled_releases_it()
    {
        var solution = await CreateSolutionAsync("states");
        await BindAsync(solution);
        var solutionId = (Guid)(await ScalarAsync("SELECT solutionid FROM meta.git_binding WHERE solution = @s", ("@s", solution)))!;
        var store = new GitSessionStore();
        GitSession Row(string state) => new(Guid.NewGuid(), solutionId, Guid.NewGuid(), DateTime.UtcNow, "session/x-" + Guid.NewGuid().ToString("N")[..8], new string('a', 40), state);

        var cancelling = Row(GitSessionStates.Cancelling);
        (await InSessionAsync(s => store.TryStartAsync(s, cancelling, default))).Should().BeTrue();
        (await InSessionAsync(s => store.TryStartAsync(s, Row(GitSessionStates.Active), default))).Should().BeFalse("a cancelling session holds the lock");
        (await InSessionAsync(s => store.GetActiveAsync(s, solutionId, default)))!.SessionId.Should().Be(cancelling.SessionId);

        await ExecAsync("UPDATE meta.git_session SET state = 'cancelled' WHERE sessionid = @id", ("@id", cancelling.SessionId));
        (await InSessionAsync(s => store.TryStartAsync(s, Row(GitSessionStates.Active), default))).Should().BeTrue("a cancelled session released the lock");

        var bad = async () => await ExecAsync("UPDATE meta.git_session SET state = 'paused' WHERE sessionid = @id", ("@id", cancelling.SessionId));
        await bad.Should().ThrowAsync<Exception>("the state check knows the states only");
    }
}
