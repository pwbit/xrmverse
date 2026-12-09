using System.Data;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin;
using Xrmd.Admin.Git;
using Xrmd.Core;
using Xrmd.Core.Secrets;
using Xrmd.Integration.Tests.Postgres;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Security;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>
/// Two hosts on the run's engine for the Git endpoint tests: <see cref="Keyed"/> has <c>XRMD_SECRETS_KEY</c> set, in a database of its
/// own, and <see cref="Inner"/> (the fixture's own host) has none.
/// </summary>
public class GitKeyedFixture : IAsyncLifetime
{
    /// <summary>The installation key of <see cref="Keyed"/>.</summary>
    public static readonly string Key = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)(i * 7)).ToArray());

    protected virtual XrmdFixture CreateInner() => new();

    /// <summary>Further settings or services of <see cref="Keyed"/> (the Git session tests replace the host client provider).</summary>
    protected virtual void ConfigureKeyed(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder) { }

    public XrmdFixture Inner { get; private set; } = null!;
    public WebApplicationFactory<Program> Keyed { get; private set; } = null!;
    public HttpClient KeyedClient { get; private set; } = null!;
    public HttpClient UnkeyedClient => Inner.Client;

    public async Task InitializeAsync()
    {
        Inner = CreateInner();
        await Inner.InitializeAsync();
        Keyed = Inner.WithOwnDatabase(b =>
        {
            b.UseSetting(SecretProtector.KeySetting, Key)
                .UseSetting("Logging:LogLevel:Xrmd.Host.RequestLoggingMiddleware", "Debug"); // the request log is Debug: the no-leak check needs it
            ConfigureKeyed(b);
        });
        KeyedClient = Keyed.CreateClient();
    }

    public async Task DisposeAsync()
    {
        KeyedClient?.Dispose();
        if (Keyed is not null) await Keyed.DisposeAsync();
        if (Inner is not null) await Inner.DisposeAsync();
    }
}

public sealed class GitKeyedPostgresFixture : GitKeyedFixture
{
    protected override XrmdFixture CreateInner() => new PostgresFixture();
}

/// <summary>Plan X.17a, task 4: the <c>/authoring/git</c> endpoints on the run's engine.</summary>
public sealed class GitBindingEndpointsTests(GitKeyedFixture fx) : GitBindingEndpointsTestsBase(fx), IClassFixture<GitKeyedFixture>;

/// <summary>The same tests on a PostgreSQL host of their own.</summary>
[Trait("Category", "Postgres")]
public sealed class GitBindingEndpointsPostgresTests(GitKeyedPostgresFixture fx) : GitBindingEndpointsTestsBase(fx), IClassFixture<GitKeyedPostgresFixture>;

public abstract class GitBindingEndpointsTestsBase(GitKeyedFixture fx) : IAsyncLifetime
{
    private const string Token = "ghp_SECRET_token_value_0123456789";
    private const string Pem = "-----BEGIN RSA PRIVATE KEY-----\nSECRETPEMBODYSECRETPEMBODY\n-----END RSA PRIVATE KEY-----";

    private readonly string _tag = "gt" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<string> _solutions = [];
    private long _eventBaseline;

    private Guid AdminOid => fx.Inner.AdminObjectId;
    private IServiceProvider Services => fx.Keyed.Services;
    private IDbConnectionFactory Factory => Services.GetRequiredService<IDbConnectionFactory>();

    // ---- plumbing ------------------------------------------------------------------------------------------------------------

    private async Task<T> InSessionAsync<T>(IDbConnectionFactory factory, Func<DataSession, Task<T>> work)
    {
        await using var conn = await factory.OpenAsync(default);
        return await work(new DataSession(conn, null));
    }

    private Task<T> InSessionAsync<T>(Func<DataSession, Task<T>> work) => InSessionAsync(Factory, work);

    private async Task<long> ScalarAsync(IDbConnectionFactory factory, string sql, params (string Name, object Value)[] parameters) =>
        await InSessionAsync(factory, async s =>
        {
            await using var cmd = s.Command(sql);
            foreach (var (name, value) in parameters) cmd.AddParameter(name, value is Guid ? DbType.Guid : DbType.String, value);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(default));
        });

    private async Task ExecAsync(IDbConnectionFactory factory, string sql, params (string Name, object Value)[] parameters) =>
        await InSessionAsync(factory, async s =>
        {
            await using var cmd = s.Command(sql);
            foreach (var (name, value) in parameters)
                cmd.AddParameter(name, value switch { Guid => DbType.Guid, bool => DbType.Boolean, int => DbType.Int32, long => DbType.Int64, _ => DbType.String }, value);
            await cmd.ExecuteNonQueryAsync(default);
            return 0;
        });

    public async Task InitializeAsync()
    {
        _eventBaseline = await ScalarAsync(Factory, "SELECT COALESCE(MAX(eventid), 0) FROM meta.git_event");
        await ExecAsync(Factory, "UPDATE meta.organization_profile SET kind = NULL");
    }

    public async Task DisposeAsync()
    {
        foreach (var factory in new[] { Factory, fx.Inner.App.Services.GetRequiredService<IDbConnectionFactory>() })
        {
            await ExecAsync(factory, "DELETE FROM meta.git_binding WHERE solution LIKE @p", ("@p", _tag + "%"));
            await ExecAsync(factory, "DELETE FROM meta.git_event WHERE eventid > @b", ("@b", _eventBaseline));
            await ExecAsync(factory, "UPDATE meta.organization_profile SET kind = NULL");
        }
    }

    private async Task<string> CreateSolutionAsync(string suffix, bool managed = false, IServiceProvider? services = null)
    {
        services ??= Services;
        var name = _tag + "_" + suffix;
        _solutions.Add(name);
        var factory = services.GetRequiredService<IDbConnectionFactory>();
        var service = TestServices.NewOrganizationService(services, AdminOid);
        await service.CreateAsync(new Entity("solution")
        {
            ["uniquename"] = name, ["friendlyname"] = name, ["version"] = "1.0.0.0",
            ["publisherid"] = new EntityReference("publisher", SystemSeed.DefaultPublisherId),
        });
        if (managed) await ExecAsync(factory, "UPDATE data.solution SET ismanaged = @m WHERE uniquename = @n", ("@m", true), ("@n", name));
        return name;
    }

    private HttpRequestMessage Request(HttpMethod method, string path, Guid? oid, object? body = null)
    {
        var req = new HttpRequestMessage(method, "/authoring/git" + path);
        if (oid is { } o) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(o, fx.Inner.BaseUrl));
        if (body is not null) req.Content = JsonContent.Create(body);
        return req;
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Guid? oid, object? body = null, HttpClient? client = null) =>
        (client ?? fx.KeyedClient).SendAsync(Request(method, path, oid, body));

    private Task<HttpResponseMessage> AsAdminAsync(HttpMethod method, string path, object? body = null, HttpClient? client = null) =>
        SendAsync(method, path, AdminOid, body, client);

    private static object BindBody(string remote = "https://github.com/acme/app.git", string? host = null, object? credential = null,
        string? branch = null, string? folder = null, string? appFile = null) => new
    {
        remote, host, branch, folder, appFile, credential = credential ?? new { kind = "token", token = Token },
    };

    private static async Task<JsonNode> JsonAsync(HttpResponseMessage res, HttpStatusCode expected)
    {
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, text);
        return JsonNode.Parse(text)!;
    }

    private async Task BindOkAsync(string solution, object? body = null) =>
        await JsonAsync(await AsAdminAsync(HttpMethod.Put, "/bindings/" + solution, body ?? BindBody()), HttpStatusCode.Created);

    private async Task<string> ErrorMessageAsync(HttpResponseMessage res, HttpStatusCode expected) =>
        (await JsonAsync(res, expected))["error"]!["message"]!.GetValue<string>();

    private async Task<Guid> AdminUserIdAsync() =>
        await InSessionAsync(async s =>
        {
            await using var cmd = s.Command("SELECT systemuserid FROM data.systemuser WHERE azureactivedirectoryobjectid = @oid");
            cmd.AddParameter("@oid", DbType.Guid, AdminOid);
            return (Guid)(await cmd.ExecuteScalarAsync(default))!;
        });

    private Task<IReadOnlyList<GitEvent>> MyEventsAsync() =>
        InSessionAsync(async s => (IReadOnlyList<GitEvent>)(await new GitEventLog().ListAsync(s, null, 1000, default))
            .Where(e => e.EventId > _eventBaseline).ToList());

    private async Task<long> BindingRowsAsync(IDbConnectionFactory factory, string solution) =>
        await ScalarAsync(factory, "SELECT COUNT(*) FROM meta.git_binding WHERE solution = @s", ("@s", solution));

    /// <summary>A user holding only the roles <paramref name="privilege"/> (null: a role with no privilege); returns its Entra object id.</summary>
    private async Task<Guid> UserWithAsync(string? privilege)
    {
        var (userId, roleId, oid) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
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
            await Exec($"""
                INSERT INTO data.systemuser (systemuserid, fullname, domainname, azureactivedirectoryobjectid, businessunitid, isdisabled,
                    owningbusinessunit, createdon, createdby, modifiedon, modifiedby, statecode, statuscode)
                VALUES (@id, @name, @name, @oid, @bu, @disabled, @bu, {now}, @id, {now}, @id, 0, 1)
                """, ("@id", userId), ("@name", "u" + userId.ToString("N")[..8]), ("@oid", oid), ("@bu", bu), ("@disabled", false));
            await Exec($"""
                INSERT INTO data.role (roleid, name, businessunitid, isinherited, owningbusinessunit, createdon, modifiedon, statecode, statuscode)
                VALUES (@id, @name, @bu, @inh, @bu, {now}, {now}, 0, 1)
                """, ("@id", roleId), ("@name", "r" + roleId.ToString("N")[..8]), ("@bu", bu), ("@inh", 1));
            if (privilege is not null)
                await Exec($"""
                    INSERT INTO data.roleprivileges (roleprivilegesid, roleid, privilegeid, privilegedepthmask, createdon, modifiedon, statecode, statuscode)
                    VALUES (@id, @role, @priv, @depth, {now}, {now}, 0, 1)
                    """, ("@id", Guid.NewGuid()), ("@role", roleId), ("@priv", PrivilegeNames.IdOf(privilege)), ("@depth", (int)DepthMask.Global));
            await Exec($"""
                INSERT INTO data.systemuserroles (systemuserrolesid, systemuserid, roleid, createdon, modifiedon, statecode, statuscode)
                VALUES (@id, @user, @role, {now}, {now}, 0, 1)
                """, ("@id", Guid.NewGuid()), ("@user", userId), ("@role", roleId));
            return 0;
        });
        Services.GetRequiredService<SecurityCache>().Invalidate();
        return oid;
    }

    // ---- authorization -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Every_endpoint_needs_a_token()
    {
        foreach (var (method, path) in new[]
                 {
                     (HttpMethod.Get, "/bindings"), (HttpMethod.Get, "/bindings/x"), (HttpMethod.Put, "/bindings/x"),
                     (HttpMethod.Delete, "/bindings/x"), (HttpMethod.Put, "/bindings/x/credential"), (HttpMethod.Get, "/events"),
                 })
            (await SendAsync(method, path, null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, method + " " + path);
    }

    [Fact]
    public async Task Only_a_system_administrator_binds_unbinds_changes_the_credential_and_reads_the_events()
    {
        var solution = await CreateSolutionAsync("auth");
        await BindOkAsync(solution);
        var holder = await UserWithAsync(PrivilegeNames.GitSession);
        var plain = await UserWithAsync(null);
        var stranger = Guid.NewGuid();

        foreach (var oid in new[] { holder, plain, stranger })
        {
            (await SendAsync(HttpMethod.Put, "/bindings/" + solution + "x", oid, BindBody())).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await SendAsync(HttpMethod.Put, "/bindings/" + solution + "/credential", oid, new { credential = new { kind = "token", token = Token } }))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await SendAsync(HttpMethod.Delete, "/bindings/" + solution, oid)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await SendAsync(HttpMethod.Get, "/events", oid)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        (await BindingRowsAsync(Factory, solution)).Should().Be(1, "no refused call changed anything");
    }

    [Fact]
    public async Task Status_is_for_an_administrator_or_a_holder_of_prvXrmvGitSession()
    {
        var solution = await CreateSolutionAsync("status");
        await BindOkAsync(solution);
        var holder = await UserWithAsync(PrivilegeNames.GitSession);
        var plain = await UserWithAsync(null);

        foreach (var oid in new Guid?[] { AdminOid, holder })
        {
            (await SendAsync(HttpMethod.Get, "/bindings", oid)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await SendAsync(HttpMethod.Get, "/bindings/" + solution, oid)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        foreach (var oid in new[] { plain, Guid.NewGuid() })
        {
            (await SendAsync(HttpMethod.Get, "/bindings", oid)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await SendAsync(HttpMethod.Get, "/bindings/" + solution, oid)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    // ---- bind ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Bind_returns_the_status_with_defaults_and_stores_the_credential_protected()
    {
        var solution = await CreateSolutionAsync("ok");
        var created = await JsonAsync(await AsAdminAsync(HttpMethod.Put, "/bindings/" + solution, BindBody()), HttpStatusCode.Created);

        created["solution"]!.GetValue<string>().Should().Be(solution);
        created["remote"]!.GetValue<string>().Should().Be("https://github.com/acme/app.git");
        created["host"]!.GetValue<string>().Should().Be("github");
        created["branch"]!.GetValue<string>().Should().Be("main");
        created["folder"]!.GetValue<string>().Should().Be("src/" + solution);
        var protector = Services.GetRequiredService<SecretProtectorHolder>().Protector!;
        created["credential"]!["kind"]!.GetValue<string>().Should().Be("token");
        created["credential"]!["set"]!.GetValue<bool>().Should().BeTrue();
        created["credential"]!["keyId"]!.GetValue<string>().Should().Be(protector.KeyId);
        created.AsObject().ContainsKey("session").Should().BeTrue();
        created["session"].Should().BeNull();
        created["createdBy"]!.GetValue<Guid>().Should().Be(await AdminUserIdAsync());
        created["createdOn"]!.GetValue<DateTime>().Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(2));

        var stored = await InSessionAsync(async s =>
        {
            var binding = (await new GitBindingStore().GetAsync(s, solution, default))!;
            return (await new GitBindingStore().GetCredentialAsync(s, binding.SolutionId, default))!;
        });
        stored.ProtectedValue.Should().StartWith("v1:" + protector.KeyId + ":").And.NotContain(Token);
        var organization = (await InSessionAsync(s => GitEndpoints.OrganizationIdAsync(s, default)));
        organization.Should().MatchRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$");
        protector.Unprotect(GitEndpoints.CredentialPurpose, organization, stored.ProtectedValue).Should().Be(Token);

        var read = await JsonAsync(await AsAdminAsync(HttpMethod.Get, "/bindings/" + solution), HttpStatusCode.OK);
        read.ToJsonString().Should().Be(created.ToJsonString());
        var list = (await JsonAsync(await AsAdminAsync(HttpMethod.Get, "/bindings"), HttpStatusCode.OK)).AsArray();
        list.Select(n => n!["solution"]!.GetValue<string>()).Should().Contain(solution);
    }

    [Fact]
    public async Task Bind_accepts_branch_folder_and_a_github_app_credential()
    {
        var solution = await CreateSolutionAsync("app");
        var created = await JsonAsync(await AsAdminAsync(HttpMethod.Put, "/bindings/" + solution, BindBody(
            branch: "release/1.0", folder: "solutions/app/",
            credential: new { kind = "githubApp", appId = 12345, installationId = "6789", privateKey = Pem })), HttpStatusCode.Created);
        created["branch"]!.GetValue<string>().Should().Be("release/1.0");
        created["folder"]!.GetValue<string>().Should().Be("solutions/app");
        created["credential"]!["kind"]!.GetValue<string>().Should().Be("githubApp");
        created.ToJsonString().Should().NotContain("SECRETPEMBODY");
    }

    [Fact]
    public async Task Bind_accepts_an_app_file_and_shows_it_in_the_status()
    {
        var solution = await CreateSolutionAsync("appfile");
        var created = await JsonAsync(await AsAdminAsync(HttpMethod.Put, "/bindings/" + solution, BindBody(appFile: "apps/Tracker/app.yaml")), HttpStatusCode.Created);
        created["appFile"]!.GetValue<string>().Should().Be("apps/Tracker/app.yaml");
        var status = await JsonAsync(await AsAdminAsync(HttpMethod.Get, "/bindings/" + solution), HttpStatusCode.OK);
        status["appFile"]!.GetValue<string>().Should().Be("apps/Tracker/app.yaml");
    }

    [Theory]
    [InlineData("/abs/app.yaml")]
    [InlineData("a/../app.yaml")]
    [InlineData("a\\app.yaml")]
    [InlineData("apps/app.txt")]
    [InlineData("apps/a\tb/app.yaml")]
    [InlineData("apps/\u0001/app.yaml")]
    [InlineData("apps/ /app.yaml")]
    [InlineData("apps/.git/app.yaml")]
    [InlineData(".GIT/app.yaml")]
    public async Task An_app_file_that_breaks_the_rules_is_a_400(string appFile)
    {
        var solution = await CreateSolutionAsync("badappfile");
        await JsonAsync(await AsAdminAsync(HttpMethod.Put, "/bindings/" + solution, BindBody(appFile: appFile)), HttpStatusCode.BadRequest);
        (await BindingRowsAsync(Factory, solution)).Should().Be(0);
    }

    [Fact]
    public async Task Bind_writes_a_bind_event()
    {
        var solution = await CreateSolutionAsync("event");
        await BindOkAsync(solution);

        var events = (await MyEventsAsync()).Where(e => e.Solution == solution).ToList();
        var bind = events.Should().ContainSingle().Subject;
        bind.Kind.Should().Be(GitEventKinds.Bind);
        bind.UserId.Should().Be(await AdminUserIdAsync());
        bind.CorrelationId.Should().NotBeNullOrEmpty();
        bind.Detail.Should().Contain("github.com/acme/app.git").And.NotContain(Token);
    }

    [Theory]
    [InlineData("http://github.com/acme/app.git", null)]
    [InlineData("https://user:pw@github.com/acme/app.git", null)]
    [InlineData("https://git.example.com/acme/app.git", null)]
    [InlineData("https://git.example.com/acme/app.git", "bitbucket")]
    [InlineData("https://github.com/acme/app.git", "gitlab")]
    [InlineData("", null)]
    public async Task A_remote_or_host_that_breaks_the_rules_is_a_400_and_stores_nothing(string remote, string? host)
    {
        var solution = await CreateSolutionAsync("remote");
        await JsonAsync(await AsAdminAsync(HttpMethod.Put, "/bindings/" + solution, BindBody(remote, host)), HttpStatusCode.BadRequest);
        (await BindingRowsAsync(Factory, solution)).Should().Be(0);
    }

    [Fact]
    public async Task A_server_that_is_not_known_needs_the_host()
    {
        var solution = await CreateSolutionAsync("host");
        var created = await JsonAsync(await AsAdminAsync(HttpMethod.Put, "/bindings/" + solution,
            BindBody("https://git.example.com/acme/app.git", "gitlab")), HttpStatusCode.Created);
        created["host"]!.GetValue<string>().Should().Be("gitlab");
    }

    [Theory]
    [InlineData("kind-missing")]
    [InlineData("kind-other")]
    [InlineData("token-missing")]
    [InlineData("token-blank")]
    [InlineData("app-on-gitlab")]
    [InlineData("app-no-key")]
    [InlineData("app-bad-key")]
    [InlineData("app-no-ids")]
    [InlineData("credential-missing")]
    public async Task A_credential_that_breaks_the_rules_is_a_400_that_does_not_echo_it(string problem)
    {
        var solution = await CreateSolutionAsync("cred");
        var (remote, credential) = problem switch
        {
            "kind-missing" => ("https://github.com/a/b.git", (object?)new { token = Token }),
            "kind-other" => ("https://github.com/a/b.git", new { kind = "password", token = Token }),
            "token-missing" => ("https://github.com/a/b.git", new { kind = "token" }),
            "token-blank" => ("https://github.com/a/b.git", new { kind = "token", token = "   " }),
            "app-on-gitlab" => ("https://gitlab.com/a/b.git", new { kind = "githubApp", appId = "1", installationId = "2", privateKey = Pem }),
            "app-no-key" => ("https://github.com/a/b.git", new { kind = "githubApp", appId = "1", installationId = "2", privateKey = "" }),
            "app-bad-key" => ("https://github.com/a/b.git", new { kind = "githubApp", appId = "1", installationId = "2", privateKey = "SECRETNOTPEM" }),
            "app-no-ids" => ("https://github.com/a/b.git", new { kind = "githubApp", privateKey = Pem }),
            _ => ("https://github.com/a/b.git", null),
        };
        var body = new { remote, credential };
        var res = await AsAdminAsync(HttpMethod.Put, "/bindings/" + solution, body);
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        text.Should().NotContain("SECRET").And.NotContain(Token);
        (await BindingRowsAsync(Factory, solution)).Should().Be(0);
    }

    [Theory]
    [InlineData("branch", "bad branch")]
    [InlineData("branch", "a..b")]
    [InlineData("branch", "-x")]
    [InlineData("folder", "../outside")]
    [InlineData("folder", "/abs")]
    [InlineData("folder", "a\\b")]
    [InlineData("folder", "a/./b")]
    public async Task A_branch_or_folder_that_breaks_the_rules_is_a_400(string field, string value)
    {
        var solution = await CreateSolutionAsync("shape");
        var body = field == "branch" ? BindBody(branch: value) : BindBody(folder: value);
        await JsonAsync(await AsAdminAsync(HttpMethod.Put, "/bindings/" + solution, body), HttpStatusCode.BadRequest);
        (await BindingRowsAsync(Factory, solution)).Should().Be(0);
    }

    [Theory]
    [InlineData("remote", 1025)]
    [InlineData("branch", 256)]
    [InlineData("folder", 513)]
    public async Task An_over_long_value_is_a_400_not_a_server_error(string field, int length)
    {
        var solution = await CreateSolutionAsync("long");
        var body = field switch
        {
            "remote" => BindBody("https://github.com/acme/" + new string('a', length)),
            "branch" => BindBody(branch: new string('b', length)),
            _ => BindBody(folder: new string('f', length)),
        };
        await JsonAsync(await AsAdminAsync(HttpMethod.Put, "/bindings/" + solution, body), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_managed_unknown_or_system_solution_cannot_be_bound()
    {
        var managed = await CreateSolutionAsync("managed", managed: true);
        (await ErrorMessageAsync(await AsAdminAsync(HttpMethod.Put, "/bindings/" + managed, BindBody()), HttpStatusCode.Conflict))
            .Should().Contain("managed");
        (await ErrorMessageAsync(await AsAdminAsync(HttpMethod.Put, "/bindings/" + _tag + "_nosuch", BindBody()), HttpStatusCode.Conflict))
            .Should().Contain("does not exist");
        await JsonAsync(await AsAdminAsync(HttpMethod.Put, "/bindings/" + SystemSeed.DefaultSolutionName, BindBody()), HttpStatusCode.Conflict);
        (await BindingRowsAsync(Factory, managed)).Should().Be(0);
    }

    [Fact]
    public async Task A_solution_has_one_binding()
    {
        var solution = await CreateSolutionAsync("twice");
        await BindOkAsync(solution);
        (await ErrorMessageAsync(await AsAdminAsync(HttpMethod.Put, "/bindings/" + solution.ToUpperInvariant(), BindBody("https://github.com/other/repo.git")),
            HttpStatusCode.Conflict)).Should().Contain("bound");
        (await BindingRowsAsync(Factory, solution)).Should().Be(1);
        (await JsonAsync(await AsAdminAsync(HttpMethod.Get, "/bindings/" + solution), HttpStatusCode.OK))["remote"]!.GetValue<string>()
            .Should().Be("https://github.com/acme/app.git");
    }

    private async Task<HttpResponseMessage> SetKindAsync(string? kind)
    {
        var req = new HttpRequestMessage(HttpMethod.Put, "/admin/organization/profile") { Content = JsonContent.Create(new { kind }) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(AdminOid, fx.Inner.BaseUrl));
        return await fx.KeyedClient.SendAsync(req);
    }

    [Fact]
    public async Task A_production_organization_cannot_be_bound_other_kinds_can()
    {
        var blocked = await CreateSolutionAsync("prod");
        await JsonAsync(await SetKindAsync("production"), HttpStatusCode.OK);
        (await ErrorMessageAsync(await AsAdminAsync(HttpMethod.Put, "/bindings/" + blocked, BindBody()), HttpStatusCode.Conflict))
            .Should().Contain("production organization cannot be bound");
        (await BindingRowsAsync(Factory, blocked)).Should().Be(0);

        foreach (var kind in new string?[] { null, "development", "test" })
        {
            await JsonAsync(await SetKindAsync(kind), HttpStatusCode.OK);
            var solution = await CreateSolutionAsync("kind" + (kind ?? "none"));
            await BindOkAsync(solution);
        }
    }

    // ---- missing secrets key -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Missing_secrets_key_refuses_and_stores_nothing()
    {
        var unkeyed = fx.Inner.App.Services;
        unkeyed.GetRequiredService<SecretProtectorHolder>().Protector.Should().BeNull();
        var solution = await CreateSolutionAsync("nokey", services: unkeyed);

        var message = await ErrorMessageAsync(await AsAdminAsync(HttpMethod.Put, "/bindings/" + solution, BindBody(), fx.UnkeyedClient), HttpStatusCode.Conflict);
        message.Should().Contain("XRMD_SECRETS_KEY is not set").And.Contain("xrmd server upgrade");

        var unkeyedFactory = unkeyed.GetRequiredService<IDbConnectionFactory>();
        (await BindingRowsAsync(unkeyedFactory, solution)).Should().Be(0);
        (await ScalarAsync(unkeyedFactory, "SELECT COUNT(*) FROM meta.git_credential")).Should().Be(0);
        (await ScalarAsync(unkeyedFactory, "SELECT COUNT(*) FROM meta.git_event WHERE solution = @s", ("@s", solution))).Should().Be(0);
    }

    [Fact]
    public async Task Missing_secrets_key_also_refuses_a_credential_change()
    {
        var unkeyed = fx.Inner.App.Services;
        var solution = await CreateSolutionAsync("nokeycred", services: unkeyed);
        var binding = new GitBinding(Guid.NewGuid(), solution, new Uri("https://github.com/acme/app.git"), "github", "main", "src/" + solution, DateTime.UtcNow, Guid.NewGuid());
        await InSessionAsync(unkeyed.GetRequiredService<IDbConnectionFactory>(), async s =>
        {
            await new GitBindingStore().InsertAsync(s, binding, new GitCredential("token", "v1:k:old"), default);
            return 0;
        });

        (await ErrorMessageAsync(await AsAdminAsync(HttpMethod.Put, $"/bindings/{solution}/credential", new { credential = new { kind = "token", token = Token } }, fx.UnkeyedClient),
            HttpStatusCode.Conflict)).Should().Contain("XRMD_SECRETS_KEY is not set");
        var stored = await InSessionAsync(unkeyed.GetRequiredService<IDbConnectionFactory>(), s => new GitBindingStore().GetCredentialAsync(s, binding.SolutionId, default));
        stored!.ProtectedValue.Should().Be("v1:k:old");
    }

    [Theory]
    [InlineData("not base64 at all!")]
    [InlineData("AAAA")] // base64, but 3 bytes
    public async Task An_invalid_secrets_key_fails_host_startup_without_echoing_it(string key)
    {
        await using var app = fx.Inner.WithOwnDatabase(b => b.UseSetting(SecretProtector.KeySetting, key));
        var start = () => { using var client = app.CreateClient(); };
        var thrown = start.Should().Throw<Exception>().Which;
        var all = new List<string>();
        for (Exception? e = thrown; e is not null; e = e.InnerException) all.Add(e.GetType().Name + ": " + e.Message);
        string.Join("\n", all).Should().Contain("XRMD_SECRETS_KEY").And.NotContain(key);
        for (Exception? e = thrown; e is not null; e = e.InnerException) if (e is SecretProtectionException) return;
        throw new Xunit.Sdk.XunitException("The startup failure is not a SecretProtectionException: " + string.Join(" / ", all));
    }

    // ---- unbind --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Unbind_removes_binding_and_credential()
    {
        var solution = await CreateSolutionAsync("unbind");
        await BindOkAsync(solution);
        var id = (await InSessionAsync(s => new GitBindingStore().GetAsync(s, solution, default)))!.SolutionId;

        (await AsAdminAsync(HttpMethod.Delete, "/bindings/" + solution)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await BindingRowsAsync(Factory, solution)).Should().Be(0);
        (await ScalarAsync(Factory, "SELECT COUNT(*) FROM meta.git_credential WHERE solutionid = @id", ("@id", id))).Should().Be(0);
        (await AsAdminAsync(HttpMethod.Get, "/bindings/" + solution)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await AsAdminAsync(HttpMethod.Delete, "/bindings/" + solution)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var kinds = (await MyEventsAsync()).Where(e => e.Solution == solution).OrderBy(e => e.EventId).Select(e => e.Kind);
        kinds.Should().Equal(GitEventKinds.Bind, GitEventKinds.Unbind);

        // The solution can be bound again.
        await BindOkAsync(solution);
    }

    // ---- credential ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Credential_change_replaces_the_credential_and_writes_an_event()
    {
        var solution = await CreateSolutionAsync("rotate");
        await BindOkAsync(solution);
        var before = await InSessionAsync(async s =>
            (await new GitBindingStore().GetCredentialAsync(s, (await new GitBindingStore().GetAsync(s, solution, default))!.SolutionId, default))!);

        var status = await JsonAsync(await AsAdminAsync(HttpMethod.Put, $"/bindings/{solution}/credential",
            new { credential = new { kind = "githubApp", appId = "1", installationId = "2", privateKey = Pem } }), HttpStatusCode.OK);
        status["credential"]!["kind"]!.GetValue<string>().Should().Be("githubApp");
        status.ToJsonString().Should().NotContain("SECRETPEMBODY");

        var after = await InSessionAsync(async s =>
            (await new GitBindingStore().GetCredentialAsync(s, (await new GitBindingStore().GetAsync(s, solution, default))!.SolutionId, default))!);
        after.Kind.Should().Be("githubApp");
        after.ProtectedValue.Should().NotBe(before.ProtectedValue).And.NotContain("SECRETPEMBODY");

        // The bare credential object is accepted too.
        await JsonAsync(await AsAdminAsync(HttpMethod.Put, $"/bindings/{solution}/credential", new { kind = "token", token = Token + "2" }), HttpStatusCode.OK);

        var events = (await MyEventsAsync()).Where(e => e.Solution == solution && e.Kind == GitEventKinds.Credential).OrderBy(e => e.EventId).ToList();
        events.Should().HaveCount(2);
        events[0].Detail.Should().Contain("token").And.Contain("githubApp").And.NotContain("SECRETPEMBODY");
        var adminUserId = await AdminUserIdAsync();
        events.Should().OnlyContain(e => e.UserId == adminUserId && e.CorrelationId.Length > 0);
    }

    [Fact]
    public async Task Credential_change_of_an_unbound_solution_is_a_404_and_a_bad_credential_a_400()
    {
        var solution = await CreateSolutionAsync("rotate404");
        (await AsAdminAsync(HttpMethod.Put, $"/bindings/{solution}/credential", new { credential = new { kind = "token", token = Token } }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        await BindOkAsync(solution, BindBody("https://gitlab.com/a/b.git"));
        await JsonAsync(await AsAdminAsync(HttpMethod.Put, $"/bindings/{solution}/credential",
            new { credential = new { kind = "githubApp", appId = "1", installationId = "2", privateKey = Pem } }), HttpStatusCode.BadRequest);
    }

    // ---- events --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Events_are_listed_newest_first_filtered_by_solution_and_limited_by_top()
    {
        var a = await CreateSolutionAsync("eva");
        var b = await CreateSolutionAsync("evb");
        await BindOkAsync(a);
        await BindOkAsync(b);
        (await AsAdminAsync(HttpMethod.Delete, "/bindings/" + a)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var ofA = (await JsonAsync(await AsAdminAsync(HttpMethod.Get, "/events?solution=" + a), HttpStatusCode.OK)).AsArray();
        ofA.Select(e => e!["kind"]!.GetValue<string>()).Should().Equal("unbind", "bind");
        ofA.Should().OnlyContain(e => e!["solution"]!.GetValue<string>() == a);
        var first = ofA[0]!.AsObject();
        first.Select(p => p.Key).Should().BeEquivalentTo("eventId", "occurredOn", "userId", "kind", "solution", "detail", "correlationId");

        (await JsonAsync(await AsAdminAsync(HttpMethod.Get, "/events?top=1"), HttpStatusCode.OK)).AsArray().Should().HaveCount(1);
        await JsonAsync(await AsAdminAsync(HttpMethod.Get, "/events?top=0"), HttpStatusCode.BadRequest);
        await JsonAsync(await AsAdminAsync(HttpMethod.Get, "/events?top=abc"), HttpStatusCode.BadRequest);
    }

    // ---- the credential never leaves the server ------------------------------------------------------------------------------

    [Fact]
    public async Task Credential_is_in_no_response_log_or_export()
    {
        const string secretToken = "ghp_NEVER_LEAK_THIS_TOKEN_9f8e7d";
        const string secretPem = "-----BEGIN PRIVATE KEY-----\nNEVERLEAKPEMBODY\n-----END PRIVATE KEY-----";
        var solution = await CreateSolutionAsync("leak");
        var responses = new List<string>();
        async Task<string> Text(HttpResponseMessage r, HttpStatusCode expected)
        {
            var t = await r.Content.ReadAsStringAsync();
            r.StatusCode.Should().Be(expected, "a call that fails for another reason must not pass the no-leak checks");
            responses.Add(t);
            return t;
        }

        await Text(await AsAdminAsync(HttpMethod.Put, "/bindings/" + solution, BindBody(credential: new { kind = "token", token = secretToken })), HttpStatusCode.Created);
        await Text(await AsAdminAsync(HttpMethod.Get, "/bindings"), HttpStatusCode.OK);
        await Text(await AsAdminAsync(HttpMethod.Get, "/bindings/" + solution), HttpStatusCode.OK);
        await Text(await AsAdminAsync(HttpMethod.Put, $"/bindings/{solution}/credential",
            new { credential = new { kind = "githubApp", appId = "1", installationId = "2", privateKey = secretPem } }), HttpStatusCode.OK);
        await Text(await AsAdminAsync(HttpMethod.Get, "/events?top=1000"), HttpStatusCode.OK);
        // Refusals do not echo it either: a bad host, a bad credential kind, a body that is not an object.
        await Text(await AsAdminAsync(HttpMethod.Put, "/bindings/" + solution, BindBody("http://github.com/a/b.git", credential: new { kind = "token", token = secretToken })), HttpStatusCode.BadRequest);
        await Text(await AsAdminAsync(HttpMethod.Put, "/bindings/" + solution + "y", BindBody(credential: new { kind = "nope", token = secretToken })), HttpStatusCode.BadRequest);
        responses.Should().OnlyContain(t => !t.Contains("NEVER_LEAK") && !t.Contains("NEVERLEAK"));

        var log = Services.GetRequiredService<LogRingBuffer>().Query(LogLevel.Trace, null, 5000);
        log.Should().Contain(e => e.Message.Contains("/authoring/git/bindings"), "the request log must hold the calls, or the check below is vacuous");
        log.Should().OnlyContain(e => !(e.Message + e.Exception).Contains("NEVER_LEAK") && !(e.Message + e.Exception).Contains("NEVERLEAK"));

        (await InSessionAsync(async s =>
        {
            await using var cmd = s.Command("SELECT detail FROM meta.git_event");
            await using var rd = await cmd.ExecuteReaderAsync(CancellationToken.None);
            var all = new List<string>();
            while (await rd.ReadAsync(default)) all.Add(rd.GetString(0));
            return all;
        })).Should().OnlyContain(d => !d.Contains("NEVER_LEAK") && !d.Contains("NEVERLEAK"));

        await Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
        var admin = TestServices.NewOrganizationService(Services, AdminOid);
        var zip = ((ExportSolutionResponse)await admin.ExecuteAsync(new ExportSolutionRequest { SolutionName = solution })).ExportSolutionFile;
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            using var ms = new MemoryStream();
            await using (var stream = entry.Open()) await stream.CopyToAsync(ms);
            var text = System.Text.Encoding.UTF8.GetString(ms.ToArray());
            text.Should().NotContain("NEVER_LEAK", entry.FullName).And.NotContain("NEVERLEAK", entry.FullName).And.NotContain("github.com/acme", entry.FullName);
        }
    }

    // ---- concurrency ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Binding_and_setting_production_never_both_succeed()
    {
        for (var round = 0; round < 6; round++)
        {
            await ExecAsync(Factory, "UPDATE meta.organization_profile SET kind = NULL");
            var solution = await CreateSolutionAsync("race" + round);
            var bind = AsAdminAsync(HttpMethod.Put, "/bindings/" + solution, BindBody());
            var production = SetKindAsync("production");
            var (bindResult, kindResult) = (await bind, await production);

            var bound = bindResult.StatusCode == HttpStatusCode.Created;
            var isProduction = kindResult.StatusCode == HttpStatusCode.OK;
            (bound ^ isProduction).Should().BeTrue($"round {round}: bind {bindResult.StatusCode}, production {kindResult.StatusCode}: exactly one wins");
            bindResult.StatusCode.Should().BeOneOf(HttpStatusCode.Created, HttpStatusCode.Conflict);
            kindResult.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Conflict);
            var production1 = await ScalarAsync(Factory, "SELECT COUNT(*) FROM meta.organization_profile WHERE kind = 'production'");
            var bindings = await ScalarAsync(Factory, "SELECT COUNT(*) FROM meta.git_binding");
            (production1 > 0 && bindings > 0).Should().BeFalse($"round {round}: a production organization has no binding");
            await ExecAsync(Factory, "DELETE FROM meta.git_binding WHERE solution LIKE @p", ("@p", _tag + "%"));
        }
    }

    [Fact]
    public async Task Concurrent_first_writes_of_the_profile_are_no_server_error()
    {
        await ExecAsync(Factory, "DELETE FROM meta.organization_profile");
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => SetKindAsync(i % 2 == 0 ? "test" : "development")));
        results.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK);
        (await ScalarAsync(Factory, "SELECT COUNT(*) FROM meta.organization_profile")).Should().Be(1);

        // The bind endpoint creates the row too when it is missing.
        await ExecAsync(Factory, "DELETE FROM meta.organization_profile");
        await BindOkAsync(await CreateSolutionAsync("norow"));
        (await ScalarAsync(Factory, "SELECT COUNT(*) FROM meta.organization_profile")).Should().Be(1);
    }
}
