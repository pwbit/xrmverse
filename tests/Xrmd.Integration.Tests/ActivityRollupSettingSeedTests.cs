using FluentAssertions;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Metadata;

namespace Xrmd.Integration.Tests;

/// <summary>X.19a task 1: the setting definition <c>xrmverse_ActivityRollupProfiles</c> is seeded once, with an empty default.</summary>
[Collection("xrmd")]
public sealed class ActivityRollupSettingSeedTests(XrmdFixture fx) : IAsyncLifetime
{
    private static readonly SeedOptions Options = new(XrmdFixture.OrgName, Guid.NewGuid(), Guid.NewGuid(), "Ada");
    private IDbConnectionFactory _factory = null!;
    private string _database = null!;

    public async Task InitializeAsync()
    {
        _database = "xrmd_rollup_" + Guid.NewGuid().ToString("N");
        await TestProvider.CreateDatabaseAsync(fx.ConnectionString, _database);
        _factory = TestProvider.Factory(TestProvider.WithDatabase(fx.ConnectionString, _database));
        await new SchemaMigrator(_factory).MigrateAsync();
    }

    public async Task DisposeAsync() => await TestProvider.DropDatabaseAsync(fx.ConnectionString, _database);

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
        return result switch { DBNull => null, long count => checked((int)count), _ => result };
    }

    private Task<object?> RowCountAsync() => ScalarAsync(
        $"SELECT COUNT(*) FROM data.{AppModuleSchema.SettingDefinition} " +
        $"WHERE {AppModuleSchema.SettingDefinition}id = '{AppModuleSchema.ActivityRollupProfilesId}' " +
        $"AND uniquename = '{AppModuleSchema.ActivityRollupProfiles}' AND displayname = '{AppModuleSchema.ActivityRollupProfiles}' " +
        "AND COALESCE(defaultvalue, N'') = N''");

    [Fact]
    public async Task Setting_definition_seeded_once()
    {
        AppModuleSchema.ActivityRollupProfiles.Should().Be("xrmverse_ActivityRollupProfiles");
        AppModuleSchema.ActivityRollupProfilesId.Should().Be(new Guid("6f1c2a5e-8d4b-4e37-9a61-3b2f7c0d1e40"));
        AppModuleSchema.ActivityRollupProfilesDefault.Should().BeEmpty();

        await new SystemSeed(await NewStoreAsync(), _factory).EnsureAsync(Options);
        (await RowCountAsync()).Should().Be(1);
        var all = await ScalarAsync($"SELECT COUNT(*) FROM data.{AppModuleSchema.SettingDefinition}");

        // A second start changes nothing.
        await new SystemSeed(await NewStoreAsync(), _factory).EnsureAsync(Options);
        (await RowCountAsync()).Should().Be(1);
        (await ScalarAsync($"SELECT COUNT(*) FROM data.{AppModuleSchema.SettingDefinition}")).Should().Be(all);
    }
}
