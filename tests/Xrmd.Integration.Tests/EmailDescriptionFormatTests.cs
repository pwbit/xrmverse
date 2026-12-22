using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Admin;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;
using static Xrmd.Integration.Tests.SecurityTestHelper;
using static Xrmd.Integration.Tests.TestHelpers;

namespace Xrmd.Integration.Tests;

/// <summary>
/// <c>email.description</c> is a RichText memo with the Dataverse length, in a new organization and, after the next start, in one
/// made before (the <see cref="SystemSeed.EmailDescriptionRichTextStep"/> upgrade). The other activity tables keep theirs.
/// </summary>
[Collection("xrmd")]
public sealed class EmailDescriptionFormatTests(XrmdFixture fx)
{
    private const int Length = 1073741823;

    [Fact]
    public async Task EmailDescription_IsRichTextWithDataverseLength()
    {
        var response = (RetrieveAttributeResponse)await ServiceFor(fx, fx.AdminObjectId).ExecuteAsync(
            new RetrieveAttributeRequest { EntityLogicalName = "email", LogicalName = "description" });

        var memo = response.AttributeMetadata.Should().BeOfType<MemoAttributeMetadata>().Subject;
        ((int?)memo.Format).Should().Be((int)TextDisplayFormat.RichText);
        memo.FormatName?.Value.Should().Be("RichText");
        memo.MaxLength.Should().Be(Length);
    }

    [Fact]
    public async Task EmailDescription_ExistingOrg_IsUpgradedOnce()
    {
        var database = "xrmd_old_" + Guid.NewGuid().ToString("N");
        await TestProvider.CreateDatabaseAsync(fx.ConnectionString, database);
        var connectionString = TestProvider.WithDatabase(fx.ConnectionString, database);
        var seed = new SeedOptions(XrmdFixture.OrgName, Guid.NewGuid(), Guid.NewGuid(), "Ada");
        try
        {
            await StartAsync(connectionString, seed);
            // The organization as an image without the format made it: the column has a length of 2000 and no step is recorded.
            await ExecuteAsync(connectionString, """
                UPDATE meta.attribute SET definition = REPLACE(REPLACE(REPLACE(definition,
                    '"Format":"RichText",', ''), '"FormatName":{"Value":"RichText"},', ''), '1073741823', '2000')
                WHERE entity_logical_name = 'email' AND logical_name = 'description'
                """);
            await ExecuteAsync(connectionString, $"DELETE FROM meta.upgrade_step WHERE name = '{SystemSeed.EmailDescriptionRichTextStep}'");
            var old = await DescriptionAsync(connectionString, "email");
            (old.Format, old.FormatName, old.MaxLength).Should().Be(((TextDisplayFormat?)null, (MemoFormatId?)null, (int?)2000));

            await StartAsync(connectionString, seed);

            var upgraded = await DescriptionAsync(connectionString, "email");
            (upgraded.Format, upgraded.FormatName?.Value, upgraded.MaxLength).Should().Be(((TextDisplayFormat?)TextDisplayFormat.RichText, "RichText", (int?)Length));
            (await DescriptionAsync(connectionString, "activitypointer")).Format.Should().NotBe(TextDisplayFormat.RichText);
            (await DescriptionAsync(connectionString, "task")).Format.Should().NotBe(TextDisplayFormat.RichText);
            (await ScalarAsync(connectionString,
                $"SELECT COUNT(*) FROM meta.upgrade_step WHERE name = '{SystemSeed.EmailDescriptionRichTextStep}'")).Should().Be(1);

            var stamp = await ScalarAsync(connectionString, "SELECT MAX(version_stamp) FROM meta.attribute");
            await StartAsync(connectionString, seed);
            (await ScalarAsync(connectionString, "SELECT MAX(version_stamp) FROM meta.attribute")).Should().Be(stamp, "no metadata is written");
        }
        finally
        {
            await TestProvider.DropDatabaseAsync(fx.ConnectionString, database);
        }
    }

    private static Task StartAsync(string connectionString, SeedOptions seed) => Task.Run(async () =>
    {
        await using var services = OrganizationDatabase.BuildServices(connectionString, TestProvider.Current);
        await OrganizationDatabase.PopulateAsync(services, seed);
    });

    private static Task<MemoColumn> DescriptionAsync(string connectionString, string table) => Task.Run(async () =>
    {
        await using var services = OrganizationDatabase.BuildServices(connectionString, TestProvider.Current);
        var store = services.GetRequiredService<IMetadataStore>();
        await store.LoadAsync();
        return (MemoColumn)store.GetTable(table)!.Attributes!.Single(a => a.LogicalName == "description");
    });

    private static async Task<object?> ScalarAsync(string connectionString, string sql)
    {
        await using var conn = await TestProvider.Factory(connectionString).OpenAsync();
        await using var cmd = TestSql.Command(conn, sql);
        return await cmd.ExecuteScalarAsync();
    }

    private static async Task ExecuteAsync(string connectionString, string sql) => await ScalarAsync(connectionString, sql);
}
