using System.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Core.EnvironmentVariables;
using Xrmd.Core.Errors;
using Xrmd.Core.Secrets;
using Xrmd.Metadata;
using Xrmd.Model.Security;
using Xrmd.Security;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>
/// Plan X.18, task 4: <c>RetrieveEnvironmentVariableSecretValue</c> (the Web API action and the organization service message of the same
/// name) answers the plain value of a secret environment variable of store 1 to a System Administrator or a holder of
/// <c>prvXrmvReadEnvironmentVariableSecret</c>, and refuses everything else with its own wording.
/// </summary>
public sealed class EnvironmentVariableSecretReadTests(GitKeyedFixture fx) : EnvironmentVariableSecretReadTestsBase(fx), IClassFixture<GitKeyedFixture>;

/// <summary>The same tests on a PostgreSQL host of their own.</summary>
[Trait("Category", "Postgres")]
public sealed class EnvironmentVariableSecretReadPostgresTests(GitKeyedPostgresFixture fx)
    : EnvironmentVariableSecretReadTestsBase(fx), IClassFixture<GitKeyedPostgresFixture>;

public abstract class EnvironmentVariableSecretReadTestsBase(GitKeyedFixture fx)
{
    private const string Plain = "s3cret-EVR-NEVER-LEAK-0123456789";
    private const string Message = "RetrieveEnvironmentVariableSecretValue";
    private const string Forbidden =
        "Reading the value of a secret environment variable requires the System Administrator role or the prvXrmvReadEnvironmentVariableSecret privilege.";

    private readonly string _tag = "evr" + Guid.NewGuid().ToString("N")[..8];
    private int _names;

    private IServiceProvider Services => fx.Keyed.Services;
    private IDbConnectionFactory Factory => Services.GetRequiredService<IDbConnectionFactory>();
    private OrganizationService Admin => TestServices.NewOrganizationService(Services, fx.Inner.AdminObjectId);

    // ---- plumbing ------------------------------------------------------------------------------------------------------------

    private string NewName() => $"{_tag}_{++_names}";

    private async Task<T> InSessionAsync<T>(Func<DataSession, Task<T>> work)
    {
        await using var conn = await Factory.OpenAsync(default);
        return await work(new DataSession(conn, null));
    }

    private Task<Guid> CreateDefinitionAsync(string name, VariableType type = VariableType.Secret, int? store = 1)
    {
        var definition = new Entity(EnvironmentVariableSchema.Definition)
        {
            [EnvironmentVariableSchema.SchemaName] = name, [EnvironmentVariableSchema.DisplayName] = name,
            [EnvironmentVariableSchema.Type] = new OptionSetValue((int)type),
        };
        if (store is not null) definition[EnvironmentVariableSchema.SecretStore] = new OptionSetValue(store.Value);
        return Admin.CreateAsync(definition);
    }

    private Task<Guid> CreateValueAsync(Guid definitionId, string value) =>
        Admin.CreateAsync(new Entity(EnvironmentVariableSchema.Value)
        {
            [EnvironmentVariableSchema.DefinitionLookup] = new EntityReference(EnvironmentVariableSchema.Definition, definitionId),
            [EnvironmentVariableSchema.ValueColumn] = value,
        });

    /// <summary>A secret of store 1 named <paramref name="name"/> holding <paramref name="value"/>; returns the value row id.</summary>
    private async Task<Guid> SecretAsync(string name, string value = Plain) => await CreateValueAsync(await CreateDefinitionAsync(name), value);

    /// <summary>
    /// A user of the root business unit holding the standard roles <paramref name="standardRoles"/> and, with
    /// <paramref name="privilege"/>, a role of its own with that privilege (Global); returns its Entra object id.
    /// </summary>
    private async Task<Guid> UserAsync(string? privilege, params Guid[] standardRoles)
    {
        var (userId, oid) = (Guid.NewGuid(), Guid.NewGuid());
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
            var roles = standardRoles.ToList();
            if (privilege is not null)
            {
                var roleId = Guid.NewGuid();
                await Exec($"""
                    INSERT INTO data.role (roleid, name, businessunitid, isinherited, owningbusinessunit, createdon, modifiedon, statecode, statuscode)
                    VALUES (@id, @name, @bu, @inh, @bu, {now}, {now}, 0, 1)
                    """, ("@id", roleId), ("@name", "r" + roleId.ToString("N")[..8]), ("@bu", bu), ("@inh", 1));
                await Exec($"""
                    INSERT INTO data.roleprivileges (roleprivilegesid, roleid, privilegeid, privilegedepthmask, createdon, modifiedon, statecode, statuscode)
                    VALUES (@id, @role, @priv, @depth, {now}, {now}, 0, 1)
                    """, ("@id", Guid.NewGuid()), ("@role", roleId), ("@priv", PrivilegeNames.IdOf(privilege)), ("@depth", (int)DepthMask.Global));
                roles.Add(roleId);
            }
            foreach (var role in roles)
                await Exec($"""
                    INSERT INTO data.systemuserroles (systemuserrolesid, systemuserid, roleid, createdon, modifiedon, statecode, statuscode)
                    VALUES (@id, @user, @role, {now}, {now}, 0, 1)
                    """, ("@id", Guid.NewGuid()), ("@user", userId), ("@role", role));
            return 0;
        });
        Services.GetRequiredService<SecurityCache>().Invalidate();
        return oid;
    }

    /// <summary>The Web API action as the user of <paramref name="oid"/> (the administrator by default).</summary>
    private async Task<(HttpStatusCode Status, JsonNode? Body, string Text)> PostAsync(string? name, Guid? oid = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/data/v9.2/" + Message);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(oid ?? fx.Inner.AdminObjectId, fx.Inner.BaseUrl));
        request.Content = JsonContent.Create(name is null ? new Dictionary<string, object?>() : new Dictionary<string, object?> { ["EnvironmentVariableName"] = name });
        var response = await fx.KeyedClient.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text), text);
    }

    private static string? ErrorMessage(JsonNode? body) => body?["error"]?["message"]?.GetValue<string>();

    /// <summary>The value the Web API answers; fails unless the answer is 200.</summary>
    private async Task<string?> ReadAsync(string name, Guid? oid = null)
    {
        var (status, body, text) = await PostAsync(name, oid);
        status.Should().Be(HttpStatusCode.OK, text);
        body!["@odata.context"]!.GetValue<string>().Should().EndWith("$metadata#Microsoft.Dynamics.CRM.RetrieveEnvironmentVariableSecretValueResponse");
        return body["EnvironmentVariableSecretValue"]?.GetValue<string>();
    }

    private async Task RefusedAsync(string? name, HttpStatusCode status, string message, Guid? oid = null)
    {
        var (actual, body, text) = await PostAsync(name, oid);
        actual.Should().Be(status, text);
        ErrorMessage(body).Should().Be(message);
    }

    private static OrganizationRequest SdkRequest(string name) => new(Message) { ["EnvironmentVariableName"] = name };

    private static Xrmd.Model.Messages.Request ModelRequest(string name) =>
        new() { Name = Message, Parameters = { ["EnvironmentVariableName"] = name } };

    // ---- reads ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Admin_reads_secret()
    {
        var name = NewName();
        await SecretAsync(name);
        (await ReadAsync(name)).Should().Be(Plain);
        // Schema names are compared without regard to case, as the rules compare them.
        (await ReadAsync(name.ToUpperInvariant())).Should().Be(Plain);
    }

    [Fact]
    public async Task Holder_of_privilege_reads_secret()
    {
        var name = NewName();
        await SecretAsync(name);
        var holder = await UserAsync(PrivilegeNames.ReadEnvironmentVariableSecret, StandardRoles.BasicUser);
        (await ReadAsync(name, holder)).Should().Be(Plain);
        (await TestServices.NewOrganizationService(Services, holder).ExecuteAsync(SdkRequest(name)))
            .Results["EnvironmentVariableSecretValue"].Should().Be(Plain);
    }

    [Fact]
    public async Task Basic_user_is_T_Forbidden_403()
    {
        var name = NewName();
        await SecretAsync(name);
        var basic = await UserAsync(null, StandardRoles.BasicUser);
        await RefusedAsync(name, HttpStatusCode.Forbidden, Forbidden, basic);
        // The privilege comes before the lookup: an unknown name is refused the same way.
        await RefusedAsync(NewName(), HttpStatusCode.Forbidden, Forbidden, basic);
        var act = () => TestServices.NewOrganizationService(Services, basic).ExecuteAsync(SdkRequest(name));
        var fault = (await act.Should().ThrowAsync<XrmdFaultException>()).Which;
        fault.HttpStatus.Should().Be(403);
        fault.Message.Should().Be(Forbidden);
    }

    [Fact]
    public async Task System_customizer_is_T_Forbidden_403()
    {
        var name = NewName();
        await SecretAsync(name);
        var customizer = await UserAsync(null, StandardRoles.SystemCustomizer, StandardRoles.BasicUser);
        await RefusedAsync(name, HttpStatusCode.Forbidden, Forbidden, customizer);
    }

    [Fact]
    public async Task Missing_name_is_required_parameter_400()
    {
        await RefusedAsync(null, HttpStatusCode.BadRequest,
            "Required parameter 'EnvironmentVariableName' of request 'RetrieveEnvironmentVariableSecretValue' is missing.");
        // The parameter check comes first, before the privilege.
        await RefusedAsync(null, HttpStatusCode.BadRequest,
            "Required parameter 'EnvironmentVariableName' of request 'RetrieveEnvironmentVariableSecretValue' is missing.",
            await UserAsync(null, StandardRoles.BasicUser));
    }

    [Fact]
    public async Task Unknown_name_is_T_NotFound_404()
    {
        var name = NewName();
        await RefusedAsync(name, HttpStatusCode.NotFound, $"Environment variable '{name}' was not found.");
    }

    [Fact]
    public async Task Name_over_100_characters_is_T_NotFound()
    {
        // A name whose first 100 characters are those of an existing secret must not match it (no truncation to the stored width).
        var name = NewName();
        await SecretAsync(name);
        var longName = name + new string('x', 101 - name.Length);
        longName.Length.Should().Be(101);
        await RefusedAsync(longName, HttpStatusCode.NotFound, $"Environment variable '{longName}' was not found.");
    }

    [Fact]
    public async Task Plain_variable_is_T_NotSecret()
    {
        var name = NewName();
        await CreateValueAsync(await CreateDefinitionAsync(name, VariableType.String, null), "plain");
        await RefusedAsync(name, HttpStatusCode.BadRequest, $"Environment variable '{name}' is not a secret: read its value row instead.");
    }

    [Fact]
    public async Task Store0_secret_is_T_KeyVault()
    {
        var keyVault = NewName();
        await CreateValueAsync(await CreateDefinitionAsync(keyVault, VariableType.Secret, 0), "/subscriptions/x/vaults/z/secrets/s");
        await RefusedAsync(keyVault, HttpStatusCode.BadRequest,
            $"Environment variable '{keyVault}' keeps its secret in Azure Key Vault, which xrmverse does not support.");
        var unset = NewName();
        await CreateDefinitionAsync(unset, VariableType.Secret, null);
        await RefusedAsync(unset, HttpStatusCode.BadRequest,
            $"Environment variable '{unset}' keeps its secret in Azure Key Vault, which xrmverse does not support.");
    }

    [Fact]
    public async Task Unset_secret_returns_null()
    {
        var name = NewName();
        await CreateDefinitionAsync(name);
        var (status, body, text) = await PostAsync(name);
        status.Should().Be(HttpStatusCode.OK, text);
        body!.AsObject().ContainsKey("EnvironmentVariableSecretValue").Should().BeTrue(text);
        body["EnvironmentVariableSecretValue"].Should().BeNull();
        (await Admin.ExecuteAsync(SdkRequest(name))).Results["EnvironmentVariableSecretValue"].Should().BeNull();
    }

    [Fact]
    public async Task Changed_key_is_T_Decrypt_500_without_key_material()
    {
        var name = NewName();
        var valueId = await SecretAsync(name);
        // The stored value protected with another key, as after a change of XRMD_SECRETS_KEY.
        var other = SecretProtector.FromEnvironment(Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray()))!;
        await InSessionAsync(async s =>
        {
            var organization = await EnvironmentVariableSecrets.OrganizationIdAsync(s, default);
            await EnvironmentVariableSecrets.StoreAsync(s, other, organization, valueId, Plain, default);
            return 0;
        });

        var (status, body, text) = await PostAsync(name);
        status.Should().Be(HttpStatusCode.InternalServerError, text);
        ErrorMessage(body).Should().Be($"The secret of environment variable '{name}' cannot be decrypted (key changed?): set it again.");
        text.Should().NotContain("v1:").And.NotContain("NEVER-LEAK").And.NotContain(GitKeyedFixture.Key);

        var act = () => Admin.ExecuteAsync(SdkRequest(name));
        var fault = (await act.Should().ThrowAsync<XrmdFaultException>()).Which;
        fault.HttpStatus.Should().Be(500);
        fault.Message.Should().NotContain("v1:");
    }

    [Fact]
    public async Task Sdk_message_answers_like_web_api()
    {
        var name = NewName();
        await SecretAsync(name);
        var web = await ReadAsync(name);

        // The SDK member (an organization on the Microsoft SDK) and the model door (an organization on the xrmverse SDK).
        var sdk = await Admin.ExecuteAsync(SdkRequest(name));
        sdk.ResponseName.Should().Be(Message);
        sdk.Results["EnvironmentVariableSecretValue"].Should().Be(web).And.Be(Plain);
        var model = await Admin.ExecuteAsync(ModelRequest(name));
        model.Name.Should().Be(Message);
        model.Results["EnvironmentVariableSecretValue"].Should().Be(Plain);

        // The same refusal on every door.
        var unknown = NewName();
        var (status, body, _) = await PostAsync(unknown);
        foreach (var act in new Func<Task>[] { () => Admin.ExecuteAsync(SdkRequest(unknown)), () => Admin.ExecuteAsync(ModelRequest(unknown)) })
        {
            var fault = (await act.Should().ThrowAsync<XrmdFaultException>()).Which;
            fault.HttpStatus.Should().Be((int)status);
            fault.Message.Should().Be(ErrorMessage(body));
        }
    }

    [Fact]
    public async Task Privilege_exists_in_existing_organization_after_start()
    {
        PrivilegeNames.ReadEnvironmentVariableSecret.Should().Be("prvXrmvReadEnvironmentVariableSecret");
        PrivilegeNames.NonEntity.Should().Contain(PrivilegeNames.ReadEnvironmentVariableSecret);
        var id = PrivilegeNames.IdOf(PrivilegeNames.ReadEnvironmentVariableSecret);
        async Task<long> CountAsync(string sql) => await InSessionAsync(async s =>
        {
            await using var cmd = s.Command(sql);
            cmd.AddParameter("@id", DbType.Guid, id);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(default));
        });
        (await CountAsync("SELECT COUNT(*) FROM data.privilege WHERE privilegeid = @id")).Should().Be(1);
        // No standard role is granted it (another test of the class gives it to a role of its own).
        var standard = string.Join(", ", new[] { StandardRoles.SystemAdministrator, StandardRoles.SystemCustomizer, StandardRoles.BasicUser, StandardRoles.Delegate }
            .Select(r => $"'{r}'"));
        (await CountAsync($"SELECT COUNT(*) FROM data.roleprivileges WHERE privilegeid = @id AND roleid IN ({standard})")).Should().Be(0);

        // An organization seeded before X.18 has no such row: the start of the host adds it.
        await InSessionAsync(async s =>
        {
            await using var cmd = s.Command("DELETE FROM data.privilege WHERE privilegeid = @id");
            cmd.AddParameter("@id", DbType.Guid, id);
            return await cmd.ExecuteNonQueryAsync(default);
        });
        (await CountAsync("SELECT COUNT(*) FROM data.privilege WHERE privilegeid = @id")).Should().Be(0);
        await Services.GetRequiredService<PrivilegeCatalog>().EnsureAsync(default);
        (await CountAsync("SELECT COUNT(*) FROM data.privilege WHERE privilegeid = @id")).Should().Be(1);
    }
}
