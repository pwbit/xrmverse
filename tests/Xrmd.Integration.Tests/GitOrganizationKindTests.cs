using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin.Git;
using Xrmd.Integration.Tests.Postgres;
using Xrmd.Metadata;
using Xrmd.Security;

namespace Xrmd.Integration.Tests;

/// <summary>Plan X.17a, task 3: <c>prvXrmvGitSession</c> and the organization kind (<c>/admin/organization/profile</c>) on the run's engine.</summary>
[Collection("git-binding")]
public sealed class GitOrganizationKindTests(XrmdFixture fx) : GitOrganizationKindTestsBase(fx);

/// <summary>The same tests on a PostgreSQL host of their own.</summary>
[Trait("Category", "Postgres")]
public sealed class GitOrganizationKindPostgresTests(PostgresFixture fx) : GitOrganizationKindTestsBase(fx), IClassFixture<PostgresFixture>;

public abstract class GitOrganizationKindTestsBase(XrmdFixture fx) : IAsyncLifetime
{
    private readonly GitBindingStore _bindings = new();
    private readonly OrganizationProfileStore _profile = new();
    private readonly string _tag = "t" + Guid.NewGuid().ToString("N")[..8];

    private IDbConnectionFactory Factory => fx.App.Services.GetRequiredService<IDbConnectionFactory>();

    private async Task<T> InSessionAsync<T>(Func<DataSession, Task<T>> work)
    {
        await using var conn = await Factory.OpenAsync(default);
        return await work(new DataSession(conn, null));
    }

    private async Task<long> CountAsync(string sql, params (string Name, object Value)[] parameters) =>
        await InSessionAsync(async s =>
        {
            await using var cmd = s.Command(sql);
            foreach (var (name, value) in parameters)
                cmd.AddParameter(name, value switch { Guid => System.Data.DbType.Guid, long => System.Data.DbType.Int64, _ => System.Data.DbType.String }, value);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(default));
        });

    private long _eventBaseline;

    public async Task InitializeAsync() =>
        _eventBaseline = await CountAsync("SELECT COALESCE(MAX(eventid), 0) FROM meta.git_event");

    public async Task DisposeAsync()
    {
        await InSessionAsync(async s =>
        {
            foreach (var b in (await _bindings.ListAsync(s, default)).Where(b => b.Solution.StartsWith(_tag, StringComparison.Ordinal)))
                await _bindings.DeleteAsync(s, b.Solution, default);
            await _profile.SetKindAsync(s, null, default);
            // Only the events this test created: those after the newest one at its start.
            await using var cmd = s.Command("DELETE FROM meta.git_event WHERE kind = 'organizationKind' AND eventid > @baseline");
            cmd.AddParameter("@baseline", System.Data.DbType.Int64, _eventBaseline);
            await cmd.ExecuteNonQueryAsync();
            return 0;
        });
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, Guid? oid, JsonObject? body = null)
    {
        var req = new HttpRequestMessage(method, "/admin/organization/profile");
        if (oid is { } o) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(o, fx.BaseUrl));
        if (body is not null) req.Content = JsonContent.Create(body);
        return fx.Client.SendAsync(req);
    }

    private static async Task<JsonObject> JsonAsync(HttpResponseMessage res, HttpStatusCode expected)
    {
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, text);
        return JsonNode.Parse(text)!.AsObject();
    }

    private async Task<Guid> AdminUserIdAsync() =>
        await InSessionAsync(async s =>
        {
            await using var cmd = s.Command("SELECT systemuserid FROM data.systemuser WHERE azureactivedirectoryobjectid = @oid");
            cmd.AddParameter("@oid", System.Data.DbType.Guid, fx.AdminObjectId);
            return (Guid)(await cmd.ExecuteScalarAsync(default))!;
        });

    [Fact]
    public async Task prvXrmvGitSession_is_seeded_and_in_no_standard_role()
    {
        PrivilegeNames.NonEntity.Should().Contain(PrivilegeNames.GitSession);
        PrivilegeNames.GitSession.Should().Be("prvXrmvGitSession");
        var id = PrivilegeNames.IdOf(PrivilegeNames.GitSession);
        (await CountAsync("SELECT COUNT(*) FROM data.privilege WHERE privilegeid = @id", ("@id", id))).Should().Be(1);
        (await CountAsync("SELECT COUNT(*) FROM data.roleprivileges WHERE privilegeid = @id", ("@id", id))).Should().Be(0);

        // System Administrator holds it as every privilege, by its template.
        var guard = fx.App.Services.GetRequiredService<SecurityGuard>();
        var root = await InSessionAsync(async s => (await s.RootBusinessUnitAsync(default))!.Value.Item1);
        (await guard.HoldsPrivilegeAsync(new Caller(await AdminUserIdAsync(), root), PrivilegeNames.GitSession, default)).Should().BeTrue();
    }

    [Fact]
    public async Task Existing_organizations_get_the_privilege_at_startup()
    {
        var id = PrivilegeNames.IdOf(PrivilegeNames.GitSession);
        await InSessionAsync(async s =>
        {
            await using var cmd = s.Command("DELETE FROM data.privilege WHERE privilegeid = @id");
            cmd.AddParameter("@id", System.Data.DbType.Guid, id);
            await cmd.ExecuteNonQueryAsync();
            return 0;
        });
        (await CountAsync("SELECT COUNT(*) FROM data.privilege WHERE privilegeid = @id", ("@id", id))).Should().Be(0);

        await fx.App.Services.GetRequiredService<PrivilegeCatalog>().EnsureAsync(default);

        (await CountAsync("SELECT COUNT(*) FROM data.privilege WHERE privilegeid = @id", ("@id", id))).Should().Be(1);
    }

    [Fact]
    public async Task Profile_is_admin_only()
    {
        (await SendAsync(HttpMethod.Get, null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await SendAsync(HttpMethod.Get, Guid.NewGuid())).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await SendAsync(HttpMethod.Put, Guid.NewGuid(), new JsonObject { ["kind"] = "test" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Profile_get_and_put_round_trip_and_log_an_event()
    {
        (await JsonAsync(await SendAsync(HttpMethod.Get, fx.AdminObjectId), HttpStatusCode.OK))["kind"].Should().BeNull();

        foreach (var kind in new[] { "development", "test", "production" })
        {
            var put = await JsonAsync(await SendAsync(HttpMethod.Put, fx.AdminObjectId, new JsonObject { ["kind"] = kind }), HttpStatusCode.OK);
            put["kind"]!.GetValue<string>().Should().Be(kind);
            (await JsonAsync(await SendAsync(HttpMethod.Get, fx.AdminObjectId), HttpStatusCode.OK))["kind"]!.GetValue<string>().Should().Be(kind);
        }

        var admin = await AdminUserIdAsync();
        var events = await InSessionAsync(s => new GitEventLog().ListAsync(s, null, 1000, default));
        var mine = events.Where(e => e.Kind == GitEventKinds.OrganizationKind && e.EventId > _eventBaseline).OrderBy(e => e.EventId).ToList();
        mine.Should().HaveCount(3);
        mine.Select(e => e.Detail).Should().OnlyContain(d => d.Contains("kind"));
        mine.Should().OnlyContain(e => e.UserId == admin && e.CorrelationId.Length > 0);
    }

    [Theory]
    [InlineData("staging")]
    [InlineData("")]
    [InlineData("Production ")]
    public async Task An_invalid_kind_is_a_400_and_changes_nothing(string kind)
    {
        await JsonAsync(await SendAsync(HttpMethod.Put, fx.AdminObjectId, new JsonObject { ["kind"] = "test" }), HttpStatusCode.OK);
        await JsonAsync(await SendAsync(HttpMethod.Put, fx.AdminObjectId, new JsonObject { ["kind"] = kind }), HttpStatusCode.BadRequest);
        (await JsonAsync(await SendAsync(HttpMethod.Get, fx.AdminObjectId), HttpStatusCode.OK))["kind"]!.GetValue<string>().Should().Be("test");
    }

    [Fact]
    public async Task Production_refused_while_a_binding_exists()
    {
        var solution = _tag + "_prod";
        var binding = new GitBinding(Guid.NewGuid(), solution, new Uri("https://github.com/acme/app.git"), "github", "main", $"src/{solution}",
            DateTime.UtcNow, Guid.NewGuid());
        await InSessionAsync(async s => { await _bindings.InsertAsync(s, binding, new GitCredential("token", "v1:k:x"), default); return 0; });
        await JsonAsync(await SendAsync(HttpMethod.Put, fx.AdminObjectId, new JsonObject { ["kind"] = "development" }), HttpStatusCode.OK);

        var refused = await JsonAsync(await SendAsync(HttpMethod.Put, fx.AdminObjectId, new JsonObject { ["kind"] = "production" }), HttpStatusCode.Conflict);
        var message = refused["error"]!["message"]!.GetValue<string>();
        message.Should().Contain("unbind first").And.Contain(solution);
        (await JsonAsync(await SendAsync(HttpMethod.Get, fx.AdminObjectId), HttpStatusCode.OK))["kind"]!.GetValue<string>().Should().Be("development");
        (await CountAsync("SELECT COUNT(*) FROM meta.git_event WHERE kind = 'organizationKind' AND detail LIKE '%production%'")).Should().Be(0);

        // Test is allowed with a binding; production is allowed once the binding is gone.
        await JsonAsync(await SendAsync(HttpMethod.Put, fx.AdminObjectId, new JsonObject { ["kind"] = "test" }), HttpStatusCode.OK);
        await InSessionAsync(async s => { await _bindings.DeleteAsync(s, solution, default); return 0; });
        await JsonAsync(await SendAsync(HttpMethod.Put, fx.AdminObjectId, new JsonObject { ["kind"] = "production" }), HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_put_that_does_not_change_the_kind_writes_no_event()
    {
        await JsonAsync(await SendAsync(HttpMethod.Put, fx.AdminObjectId, new JsonObject { ["kind"] = "test" }), HttpStatusCode.OK);
        var count = await CountAsync("SELECT COUNT(*) FROM meta.git_event WHERE kind = 'organizationKind' AND eventid > @b", ("@b", _eventBaseline));
        count.Should().Be(1);

        await JsonAsync(await SendAsync(HttpMethod.Put, fx.AdminObjectId, new JsonObject { ["kind"] = "test" }), HttpStatusCode.OK);
        (await CountAsync("SELECT COUNT(*) FROM meta.git_event WHERE kind = 'organizationKind' AND eventid > @b", ("@b", _eventBaseline))).Should().Be(1);

        // Clearing is a change (and a null that is already null is none).
        await JsonAsync(await SendAsync(HttpMethod.Put, fx.AdminObjectId, new JsonObject { ["kind"] = null }), HttpStatusCode.OK);
        await JsonAsync(await SendAsync(HttpMethod.Put, fx.AdminObjectId, new JsonObject { ["kind"] = null }), HttpStatusCode.OK);
        (await CountAsync("SELECT COUNT(*) FROM meta.git_event WHERE kind = 'organizationKind' AND eventid > @b", ("@b", _eventBaseline))).Should().Be(2);
    }
}
