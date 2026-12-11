using System.Data;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin;
using Xrmd.Core;
using Xrmd.Core.EnvironmentVariables;
using Xrmd.Core.Secrets;
using Xrmd.Metadata;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>Plan X.18, task 6: the <c>envvarSecrets</c> check of <c>server doctor</c> on the run's engine.</summary>
public sealed class EnvironmentVariableDoctorTests(GitKeyedFixture fx) : EnvironmentVariableDoctorTestsBase(fx), IClassFixture<GitKeyedFixture>;

/// <summary>The same tests on a PostgreSQL host of their own.</summary>
[Trait("Category", "Postgres")]
public sealed class EnvironmentVariableDoctorPostgresTests(GitKeyedPostgresFixture fx)
    : EnvironmentVariableDoctorTestsBase(fx), IClassFixture<GitKeyedPostgresFixture>;

public abstract class EnvironmentVariableDoctorTestsBase(GitKeyedFixture fx) : IAsyncLifetime
{
    private const string Plain = "doctor-PLAIN-secret-0123";

    private readonly string _tag = "evd" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<Guid> _values = [];
    private readonly List<Guid> _definitions = [];
    private readonly List<Guid> _rawRows = [];

    private IServiceProvider Keyed => fx.Keyed.Services;
    private IServiceProvider Unkeyed => fx.Inner.App.Services;
    private OrganizationService Admin => TestServices.NewOrganizationService(Keyed, fx.Inner.AdminObjectId);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var id in _values) await Admin.DeleteAsync(EnvironmentVariableSchema.Value, id);
        foreach (var id in _definitions) await Admin.DeleteAsync(EnvironmentVariableSchema.Definition, id);
        foreach (var id in _rawRows)
            await InSessionAsync(Unkeyed, async s => { await EnvironmentVariableSecrets.DeleteAsync(s, id, default); return 0; });
    }

    private static async Task<T> InSessionAsync<T>(IServiceProvider services, Func<DataSession, Task<T>> work)
    {
        await using var conn = await services.GetRequiredService<IDbConnectionFactory>().OpenAsync(default);
        return await work(new DataSession(conn, null));
    }

    /// <summary>A store-1 secret on the keyed host; returns (schema name, value row id).</summary>
    private async Task<(string Name, Guid ValueId)> SecretAsync(string suffix)
    {
        var name = $"{_tag}_{suffix}";
        var definition = await Admin.CreateAsync(new Entity(EnvironmentVariableSchema.Definition)
        {
            [EnvironmentVariableSchema.SchemaName] = name, [EnvironmentVariableSchema.DisplayName] = name,
            [EnvironmentVariableSchema.Type] = new OptionSetValue((int)VariableType.Secret),
            [EnvironmentVariableSchema.SecretStore] = new OptionSetValue(1),
        });
        _definitions.Add(definition);
        var value = await Admin.CreateAsync(new Entity(EnvironmentVariableSchema.Value)
        {
            [EnvironmentVariableSchema.DefinitionLookup] = new EntityReference(EnvironmentVariableSchema.Definition, definition),
            [EnvironmentVariableSchema.ValueColumn] = Plain,
        });
        _values.Add(value);
        return (name, value);
    }

    /// <summary>Overwrites the stored secret with one protected by another key, as a changed XRMD_SECRETS_KEY would leave it.</summary>
    private async Task BreakAsync(Guid valueId)
    {
        var other = new SecretProtector(Enumerable.Range(1, 32).Select(i => (byte)(i * 11)).ToArray());
        await InSessionAsync(Keyed, async s =>
        {
            var organization = await EnvironmentVariableSecrets.OrganizationIdAsync(s, default);
            await EnvironmentVariableSecrets.StoreAsync(s, other, organization, valueId, Plain, default);
            return 0;
        });
    }

    private static Task<IReadOnlyList<DoctorCheck>> ChecksAsync(IServiceProvider services) =>
        services.GetRequiredService<DoctorReport>().EnvironmentVariableSecretsCheckAsync(default);

    [Fact]
    public async Task Without_secrets_there_is_no_check()
    {
        (await ChecksAsync(Keyed)).Should().BeEmpty();
        (await ChecksAsync(Unkeyed)).Should().BeEmpty();
    }

    [Fact]
    public async Task Secrets_that_decrypt_are_ok_and_the_report_has_no_byte_of_them()
    {
        await SecretAsync("ok");

        var check = (await ChecksAsync(Keyed)).Should().ContainSingle().Subject;

        check.Name.Should().Be("envvarSecrets");
        check.Status.Should().Be(DoctorReport.Ok);
        check.Detail.Should().NotContain(Plain);
    }

    [Fact]
    public async Task Doctor_reports_undecryptable_secret_by_name()
    {
        var (good, _) = await SecretAsync("good");
        var (bad, badId) = await SecretAsync("bad");
        await BreakAsync(badId);

        var check = (await ChecksAsync(Keyed)).Should().ContainSingle().Subject;

        check.Name.Should().Be("envvarSecrets");
        check.Status.Should().Be(DoctorReport.Error);
        check.Detail.Should().Contain(bad).And.NotContain(good).And.NotContain(Plain).And.Contain("key changed?");
    }

    [Fact]
    public async Task Doctor_warns_without_key_when_secrets_exist()
    {
        for (var i = 0; i < 2; i++)
        {
            var id = Guid.NewGuid();
            _rawRows.Add(id);
            await InSessionAsync(Unkeyed, async s =>
            {
                var organization = await EnvironmentVariableSecrets.OrganizationIdAsync(s, default);
                await EnvironmentVariableSecrets.StoreAsync(s, new SecretProtector(new byte[32].Select((_, n) => (byte)(n + 3)).ToArray()), organization, id, Plain, default);
                return 0;
            });
        }

        var check = (await ChecksAsync(Unkeyed)).Should().ContainSingle().Subject;

        check.Name.Should().Be("envvarSecrets");
        check.Status.Should().Be(DoctorReport.Warning);
        check.Detail.Should().Contain("XRMD_SECRETS_KEY").And.Contain("2 secret").And.Contain("Restore the key that encrypted them")
            .And.Contain("set again").And.NotContain("xrmd server upgrade").And.NotContain(Plain);
    }

    [Fact]
    public async Task Doctor_warns_about_plain_text_written_before_secrets_were_encrypted()
    {
        const string Legacy = "pre-x18-PLAIN-text-NEVER-PRINT";
        var (legacy, legacyId) = await SecretAsync("legacy");
        var (clean, _) = await SecretAsync("clean");
        // A value row of a store-1 Secret as a version before X.18 left it: its text in the value column (raw SQL, no rule runs).
        await InSessionAsync(Keyed, async s =>
        {
            await using var cmd = s.Command("UPDATE data.environmentvariablevalue SET value = @text WHERE environmentvariablevalueid = @id");
            cmd.AddParameter("@text", DbType.String, Legacy);
            cmd.AddParameter("@id", DbType.Guid, legacyId);
            return await cmd.ExecuteNonQueryAsync(default);
        });

        var checks = await ChecksAsync(Keyed);
        var plain = checks.Should().ContainSingle(c => c.Name == "envvarPlainSecrets").Subject;
        plain.Status.Should().Be(DoctorReport.Warning);
        plain.Detail.Should().Contain(legacy).And.NotContain(clean).And.Contain("xrmd envvar set").And.NotContain(Legacy).And.NotContain(Plain);
        checks.Should().ContainSingle(c => c.Name == "envvarSecrets").Which.Status.Should().Be(DoctorReport.Ok);

        // Setting the secret again (what xrmd envvar set sends: an Update of value) encrypts it and clears the column.
        await Admin.UpdateAsync(new Entity(EnvironmentVariableSchema.Value, legacyId) { [EnvironmentVariableSchema.ValueColumn] = "new-secret-0123" });
        var column = await InSessionAsync(Keyed, async s =>
        {
            await using var cmd = s.Command("SELECT value FROM data.environmentvariablevalue WHERE environmentvariablevalueid = @id");
            cmd.AddParameter("@id", DbType.Guid, legacyId);
            return await cmd.ExecuteScalarAsync(default);
        });
        (column is null or DBNull).Should().BeTrue("the Update with a secret clears the value column");
        (await ChecksAsync(Keyed)).Should().NotContain(c => c.Name == "envvarPlainSecrets");
    }
}
