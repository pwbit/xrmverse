using System.Text.Json.Nodes;
using FluentAssertions;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The seeded columns of <c>account</c>, <c>contact</c> and the other business tables carry a display name, so a view shows
/// "Account Name" rather than <c>name</c> as the column header. An organization seeded before the labels gets them at the next
/// start; a label an administrator gave is kept.
/// </summary>
[Collection("xrmd")]
public sealed class ColumnLabelSeedUpgradeTests(XrmdFixture fx) : IAsyncLifetime
{
    private static readonly SeedOptions Options = new(XrmdFixture.OrgName, Guid.NewGuid(), Guid.NewGuid(), "Ada");
    private IDbConnectionFactory _factory = null!;
    private string _database = null!;

    public async Task InitializeAsync()
    {
        _database = "xrmd_lbl_" + Guid.NewGuid().ToString("N");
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

    private static string? Label(IMetadataStore store, string table, string column) =>
        store.GetEntity(table)!.Attributes.Single(a => a.LogicalName == column).DisplayName?.UserLocalizedLabel?.Label;

    /// <summary>Rewrites the stored definition of a column: no display name (<paramref name="label"/> null) or the given one.</summary>
    private async Task SetStoredLabelAsync(string table, string column, string? label)
    {
        await using var conn = await _factory.OpenAsync();
        string json;
        await using (var read = TestSql.Command(conn,
                         "SELECT definition FROM meta.attribute WHERE entity_logical_name = @e AND logical_name = @c", ("@e", table), ("@c", column)))
            json = (string)(await read.ExecuteScalarAsync())!;
        var node = JsonNode.Parse(json)!.AsObject();
        node.Remove("DisplayName");
        if (label is not null)
            node["DisplayName"] = new JsonObject
            {
                ["LocalizedLabels"] = new JsonArray(new JsonObject { ["Label"] = label, ["LanguageCode"] = 1033 }),
                ["UserLocalizedLabel"] = new JsonObject { ["Label"] = label, ["LanguageCode"] = 1033 },
            };
        await using var write = TestSql.Command(conn,
            "UPDATE meta.attribute SET definition = @d WHERE entity_logical_name = @e AND logical_name = @c",
            ("@d", node.ToJsonString()), ("@e", table), ("@c", column));
        (await write.ExecuteNonQueryAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_new_organization_has_the_labels_of_the_business_columns()
    {
        await new SystemSeed(await NewStoreAsync(), _factory).EnsureAsync(Options);

        var store = await NewStoreAsync();
        Label(store, "account", "name").Should().Be("Account Name");
        Label(store, "account", "telephone1").Should().Be("Main Phone");
        Label(store, "account", "emailaddress1").Should().Be("Email");
        Label(store, "account", "address1_city").Should().Be("Address 1: City");
        Label(store, "contact", "fullname").Should().Be("Full Name");
        Label(store, "systemuser", "fullname").Should().Be("Full Name");
        Label(store, "team", "name").Should().Be("Team Name");
        Label(store, "email", "regardingobjecttypecode").Should().Be("Regarding Object Type");
    }

    [Fact]
    public async Task An_existing_organization_gets_the_missing_labels_and_keeps_its_own()
    {
        await new SystemSeed(await NewStoreAsync(), _factory).EnsureAsync(Options);
        // An organization seeded before the labels, where an administrator renamed one column.
        await SetStoredLabelAsync("account", "name", null);
        await SetStoredLabelAsync("account", "telephone1", null);
        await SetStoredLabelAsync("contact", "fullname", null);
        await SetStoredLabelAsync("account", "address1_city", "Town");
        var stale = await NewStoreAsync();
        Label(stale, "account", "name").Should().BeNull();

        await new SystemSeed(stale, _factory).EnsureAsync(Options);

        foreach (var store in new[] { stale, await NewStoreAsync() })
        {
            Label(store, "account", "name").Should().Be("Account Name");
            Label(store, "account", "telephone1").Should().Be("Main Phone");
            Label(store, "contact", "fullname").Should().Be("Full Name");
            Label(store, "account", "address1_city").Should().Be("Town", "a stored label is never changed");
        }
    }
}
