using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xrmd.Abstractions.Sdk;
using Xrmd.Admin;

namespace Xrmd.Integration.Tests.SdkFree;

/// <summary>
/// The organization's SDK is recorded in its database (<c>meta.organization_setting</c>, row <c>sdk-mode</c>) at the first start of
/// its own process, existing organizations included, and a start with the other SDK is refused with the texts of the host (S.2m2,
/// Decisions 3, 4 and 6). Each test serves databases of its own.
/// </summary>
[Collection("xrmd")]
public sealed class OrganizationSdkRecordTests(XrmdFixture fx)
{
    /// <summary>The <c>sdk-mode</c> row of the database of <paramref name="connectionString"/>, or null when it has none.</summary>
    private static async Task<(string Value, DateTime On)?> ReadRecordAsync(string connectionString)
    {
        var rows = await TestSql.RowsAsync(connectionString,
            "SELECT value, recorded_on FROM meta.organization_setting WHERE name = @name", ("@name", OrganizationSdkRecord.SettingName));
        if (rows.Count == 0) return null;
        var on = (DateTime)rows[0][1]!;
        return ((string)rows[0][0]!, DateTime.SpecifyKind(on, DateTimeKind.Utc));
    }

    /// <summary>A host serving the existing <paramref name="database"/> with <c>Sdk:Mode</c> <paramref name="mode"/>.</summary>
    private WebApplicationFactory<Program> Serve(string database, string mode) => fx.WithOwnDatabase(b =>
    {
        b.UseSetting("ConnectionStrings:Org", fx.ConnectionStringOf(database));
        b.UseSetting("Sdk:Mode", mode);
    });

    /// <summary>A host with <c>Sdk:Mode</c> <paramref name="mode"/> on a new database of its own, kept when it is disposed.</summary>
    private WebApplicationFactory<Program> NewKept(string mode) => fx.WithOwnDatabase(b => b.UseSetting("Sdk:Mode", mode), keepDatabase: true);

    /// <summary>Starts <paramref name="host"/> and stops it; the database it served.</summary>
    private static async Task<string> StartOnceAsync(WebApplicationFactory<Program> host)
    {
        await using (host)
        {
            using var client = host.CreateClient();
            (await client.GetAsync("/healthz")).StatusCode.Should().Be(HttpStatusCode.OK);
            return TestProvider.DatabaseOf(ConnectionStringOf(host));
        }
    }

    private static string ConnectionStringOf(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<IConfiguration>().GetConnectionString("Org")!;

    /// <summary>
    /// The lines <paramref name="host"/>'s refused start writes to stderr. The entry point catches the refusal and returns its text
    /// (the published process writes it and exits 3, S.2m2, Decision 6), so an in-process host is left unstarted and its client
    /// fails; the text is read where the process writes it.
    /// </summary>
    private static async Task<string[]> RefusalAsync(WebApplicationFactory<Program> host)
    {
        await using (host)
        {
            // Console.SetError is process-wide: any other test of this assembly that captures stderr must join the collection
            // "xrmd" too, so that two captures never overlap and one never restores the other's writer.
            var original = Console.Error;
            await using var captured = new StringWriter();
            Console.SetError(TextWriter.Synchronized(captured));
            try
            {
                var act = () => Task.Run(() => host.CreateClient());
                await act.Should().ThrowAsync<InvalidOperationException>();
            }
            finally
            {
                Console.SetError(original);
            }
            return captured.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        }
    }

    /// <summary>The state of a database migrated before this release: no settings table, no 0024 version row.</summary>
    private async Task ToPreUpgradeStateAsync(string database)
    {
        var connection = fx.ConnectionStringOf(database);
        await TestSql.ExecAsync(connection, "DROP TABLE meta.organization_setting");
        await TestSql.ExecAsync(connection, "DELETE FROM meta.schema_version WHERE version = 24");
    }

    private static SdkMode Mode(string setting) => SdkModes.TryParse(setting, out var mode) ? mode : throw new ArgumentException(setting);

    [Theory]
    [InlineData("standard")]
    [InlineData("none")]
    public async Task A_new_organization_records_its_sdk(string mode)
    {
        await using var host = fx.WithOwnDatabase(b => b.UseSetting("Sdk:Mode", mode));
        using var client = host.CreateClient();

        var record = await ReadRecordAsync(ConnectionStringOf(host));
        record.Should().NotBeNull();
        record!.Value.Value.Should().Be(mode);
        record.Value.On.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task A_second_start_with_the_same_sdk_changes_nothing()
    {
        var database = await StartOnceAsync(NewKept("standard"));
        try
        {
            var first = await ReadRecordAsync(fx.ConnectionStringOf(database));
            await StartOnceAsync(Serve(database, "standard"));

            (await ReadRecordAsync(fx.ConnectionStringOf(database))).Should().Be(first);
        }
        finally
        {
            await fx.DropDatabaseAsync(database);
        }
    }

    [Theory]
    [InlineData("standard", "none")]
    [InlineData("none", "standard")]
    public async Task A_start_with_the_other_sdk_is_refused(string first, string second)
    {
        var database = await StartOnceAsync(NewKept(first));
        try
        {
            var recorded = await ReadRecordAsync(fx.ConnectionStringOf(database));

            var refusal = await RefusalAsync(Serve(database, second));

            refusal.Should().Contain(OrganizationSdkRecord.MismatchMessage(database, Mode(first), Mode(second)));
            (await ReadRecordAsync(fx.ConnectionStringOf(database))).Should().Be(recorded);
        }
        finally
        {
            await fx.DropDatabaseAsync(database);
        }
    }

    /// <summary>
    /// The startup's own check (S.2m2, Decision 3), which writes the record: a host started in process meets the early guard first
    /// (S.2m2, Decision 5), which gives the same text, so this check is called here on its own.
    /// </summary>
    [Theory]
    [InlineData("standard", "none")]
    [InlineData("none", "standard")]
    public async Task The_check_at_the_start_refuses_the_other_sdk(string first, string second)
    {
        var database = await StartOnceAsync(NewKept(first));
        try
        {
            var recorded = await ReadRecordAsync(fx.ConnectionStringOf(database));

            var act = () => OrganizationSdkRecord.EnsureAsync(TestProvider.Factory(fx.ConnectionStringOf(database)), database, Mode(second),
                CancellationToken.None);

            (await act.Should().ThrowAsync<SdkModeMismatchException>())
                .Which.Message.Should().Be(OrganizationSdkRecord.MismatchMessage(database, Mode(first), Mode(second)));
            (await ReadRecordAsync(fx.ConnectionStringOf(database))).Should().Be(recorded);
        }
        finally
        {
            await fx.DropDatabaseAsync(database);
        }
    }

    [Fact]
    public async Task An_unknown_record_is_refused()
    {
        var database = await StartOnceAsync(NewKept("standard"));
        try
        {
            await TestSql.ExecAsync(fx.ConnectionStringOf(database), "UPDATE meta.organization_setting SET value = 'off'");

            (await RefusalAsync(Serve(database, "standard"))).Should().Contain(OrganizationSdkRecord.UnknownMessage(database, "off"));
        }
        finally
        {
            await fx.DropDatabaseAsync(database);
        }
    }

    [Fact]
    public async Task An_existing_organization_is_recorded_at_its_first_start()
    {
        var database = await StartOnceAsync(NewKept("standard"));
        try
        {
            await ToPreUpgradeStateAsync(database);

            await StartOnceAsync(Serve(database, "standard"));
            (await TestSql.CountAsync(fx.ConnectionStringOf(database), "SELECT COUNT(*) FROM meta.schema_version WHERE version = 24")).Should().Be(1);
            (await ReadRecordAsync(fx.ConnectionStringOf(database)))!.Value.Value.Should().Be("standard");

            (await RefusalAsync(Serve(database, "none")))
                .Should().Contain(OrganizationSdkRecord.MismatchMessage(database, SdkMode.Standard, SdkMode.None));
        }
        finally
        {
            await fx.DropDatabaseAsync(database);
        }
    }

    [Fact]
    public async Task A_first_record_of_the_xrmverse_sdk_is_refused_over_plug_in_assemblies()
    {
        string database;
        await using (var host = NewKept("standard"))
        {
            using var client = host.CreateClient();
            database = TestProvider.DatabaseOf(ConnectionStringOf(host));
            await PluginTestHelper.RegisterAssemblyAsync(TestServices.NewOrganizationService(host.Services, fx.AdminObjectId),
                PluginTestHelper.EarlyBoundPluginBytes);
        }
        try
        {
            await ToPreUpgradeStateAsync(database);

            (await RefusalAsync(Serve(database, "none"))).Should().Contain(OrganizationSdkRecord.PluginAssembliesMessage(database));
            (await ReadRecordAsync(fx.ConnectionStringOf(database))).Should().BeNull("no row is written");

            await StartOnceAsync(Serve(database, "standard"));
            (await ReadRecordAsync(fx.ConnectionStringOf(database)))!.Value.Value.Should().Be("standard");
        }
        finally
        {
            await fx.DropDatabaseAsync(database);
        }
    }

    [Fact]
    public async Task A_database_created_through_the_admin_api_is_recorded_by_its_own_process()
    {
        var database = "org_" + Guid.NewGuid().ToString("N")[..10];
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/admin/orgs")
            {
                Content = JsonContent.Create(new { name = database, adminObjectId = Guid.NewGuid(), adminName = "New Admin" }),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
            var res = await fx.Client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());

            (await TestSql.TableExistsAsync(fx.ConnectionStringOf(database), "meta", "organization_setting")).Should().BeTrue();
            (await ReadRecordAsync(fx.ConnectionStringOf(database))).Should().BeNull("the creating process records nothing");

            await StartOnceAsync(Serve(database, "none"));
            (await ReadRecordAsync(fx.ConnectionStringOf(database)))!.Value.Value.Should().Be("none");
        }
        finally
        {
            await fx.DropDatabaseAsync(database);
        }
    }

    [Fact]
    public async Task The_fixture_organization_records_the_microsoft_sdk() =>
        (await ReadRecordAsync(fx.ConnectionString))!.Value.Value.Should().Be("standard");
}
