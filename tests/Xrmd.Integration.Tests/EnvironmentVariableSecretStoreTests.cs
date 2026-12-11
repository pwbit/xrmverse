using System.Data;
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
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>Plan X.18, task 1: the encrypted store of secret environment variable values, on the run's engine.</summary>
public sealed class EnvironmentVariableSecretStoreTests(GitKeyedFixture fx) : EnvironmentVariableSecretStoreTestsBase(fx), IClassFixture<GitKeyedFixture>;

/// <summary>The same tests on a PostgreSQL host of their own.</summary>
[Trait("Category", "Postgres")]
public sealed class EnvironmentVariableSecretStorePostgresTests(GitKeyedPostgresFixture fx)
    : EnvironmentVariableSecretStoreTestsBase(fx), IClassFixture<GitKeyedPostgresFixture>;

public abstract class EnvironmentVariableSecretStoreTestsBase(GitKeyedFixture fx) : IAsyncLifetime
{
    private const string Plain = "s3cret-VALUE-0123456789";

    private readonly string _tag = "evs" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<Guid> _valueIds = [];

    private IServiceProvider Services => fx.Keyed.Services;
    private IDbConnectionFactory Factory => Services.GetRequiredService<IDbConnectionFactory>();
    private SecretProtector Protector => SecretProtector.FromEnvironment(GitKeyedFixture.Key)!;
    private OrganizationService Admin => TestServices.NewOrganizationService(Services, fx.Inner.AdminObjectId);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var id in _valueIds)
            await InSessionAsync(async s => { await EnvironmentVariableSecrets.DeleteAsync(s, id, default); return 0; });
    }

    private async Task<T> InSessionAsync<T>(Func<DataSession, Task<T>> work)
    {
        await using var conn = await Factory.OpenAsync(default);
        return await work(new DataSession(conn, null));
    }

    private Task<Guid> OrganizationIdAsync() =>
        InSessionAsync(async s => Guid.Parse(await Xrmd.Admin.Git.GitEndpoints.OrganizationIdAsync(s, default)));

    private async Task StoreAsync(Guid valueId, string plaintext, SecretProtector? protector = null)
    {
        var organization = await OrganizationIdAsync();
        _valueIds.Add(valueId);
        await InSessionAsync(async s =>
        {
            await EnvironmentVariableSecrets.StoreAsync(s, protector ?? Protector, organization, valueId, plaintext, default);
            return 0;
        });
    }

    private async Task<string?> ReadAsync(Guid valueId, SecretProtector? protector) =>
        await InSessionAsync(async s => await EnvironmentVariableSecrets.ReadAsync(s, protector, await OrganizationIdAsync(), valueId, _tag + "_x", default));

    private Task<long> CountAsync(Guid valueId) => InSessionAsync(async s =>
    {
        await using var cmd = s.Command("SELECT COUNT(*) FROM meta.environmentvariable_secret WHERE environmentvariablevalueid = @id");
        cmd.AddParameter("@id", DbType.Guid, valueId);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(default));
    });

    private Task<string> RawAsync(Guid valueId) => InSessionAsync(async s =>
    {
        await using var cmd = s.Command("SELECT protectedvalue FROM meta.environmentvariable_secret WHERE environmentvariablevalueid = @id");
        cmd.AddParameter("@id", DbType.Guid, valueId);
        return (string)(await cmd.ExecuteScalarAsync(default))!;
    });

    private async Task<(Guid DefinitionId, Guid ValueId)> CreateVariableAsync()
    {
        var definition = await Admin.CreateAsync(new Entity("environmentvariabledefinition")
        {
            ["schemaname"] = _tag + "_x", ["displayname"] = _tag, ["type"] = new OptionSetValue((int)VariableType.Secret),
        });
        var value = await Admin.CreateAsync(new Entity("environmentvariablevalue")
        {
            ["schemaname"] = _tag + "_v", ["value"] = "placeholder",
            ["environmentvariabledefinitionid"] = new EntityReference("environmentvariabledefinition", definition),
        });
        return (definition, value);
    }

    [Fact]
    public async Task Store_then_read_round_trips()
    {
        var id = Guid.NewGuid();
        await StoreAsync(id, Plain);
        (await ReadAsync(id, Protector)).Should().Be(Plain);

        await StoreAsync(id, "second");
        (await ReadAsync(id, Protector)).Should().Be("second", "a second store replaces the first");
        (await CountAsync(id)).Should().Be(1);
        (await ReadAsync(Guid.NewGuid(), Protector)).Should().BeNull();
    }

    [Fact]
    public async Task Stored_text_is_not_the_plaintext()
    {
        var id = Guid.NewGuid();
        await StoreAsync(id, Plain);
        var raw = await RawAsync(id);
        raw.Should().StartWith("v1:").And.NotContain(Plain);
    }

    [Fact]
    public async Task Read_with_other_key_is_T_Decrypt_500()
    {
        var id = Guid.NewGuid();
        await StoreAsync(id, Plain);
        var other = new SecretProtector(Enumerable.Range(1, 32).Select(i => (byte)(i * 11)).ToArray());

        foreach (var protector in new SecretProtector?[] { other, null })
        {
            var act = () => ReadAsync(id, protector);
            var fault = (await act.Should().ThrowAsync<XrmdFaultException>()).Which;
            fault.HttpStatus.Should().Be(500);
            fault.Message.Should().Be($"The secret of environment variable '{_tag}_x' cannot be decrypted (key changed?): set it again.");
            fault.Message.Should().NotContain(Protector.KeyId).And.NotContain(other.KeyId).And.NotContain("v1:");
        }
    }

    [Fact]
    public async Task Undecryptable_lists_the_values_the_key_cannot_open()
    {
        var good = Guid.NewGuid();
        var bad = Guid.NewGuid();
        await StoreAsync(good, Plain);
        var other = new SecretProtector(Enumerable.Range(1, 32).Select(i => (byte)(i * 13)).ToArray());
        await StoreAsync(bad, Plain, other);
        var organization = await OrganizationIdAsync();

        var ids = await InSessionAsync(s => EnvironmentVariableSecrets.UndecryptableAsync(s, Protector, organization, default));
        ids.Should().Contain(bad).And.NotContain(good);
    }

    [Fact]
    public async Task Deleting_value_row_deletes_secret()
    {
        var (_, valueId) = await CreateVariableAsync();
        await StoreAsync(valueId, Plain);
        (await CountAsync(valueId)).Should().Be(1);

        await Admin.DeleteAsync("environmentvariablevalue", valueId);
        (await CountAsync(valueId)).Should().Be(0);
    }

    [Fact]
    public async Task Deleting_definition_cascades_to_secret()
    {
        var (definitionId, valueId) = await CreateVariableAsync();
        await StoreAsync(valueId, Plain);

        await Admin.DeleteAsync("environmentvariabledefinition", definitionId);
        (await CountAsync(valueId)).Should().Be(0);
    }
}
