using System.Data;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Core.ActivityRollup;
using Xrmd.Core.Errors;
using Xrmd.Integration.Tests.Postgres;
using Xrmd.Metadata;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>
/// X.19a task 2: <see cref="ActivityRollupProfiles.ResolveAsync"/> reads the environment setting
/// <c>xrmverse_ActivityRollupProfiles</c> and the web resources it names, finds the profile and resolves its edges against the metadata.
/// </summary>
[Collection("xrmd")]
public sealed class ActivityRollupProfilesTests(XrmdFixture fx) : ActivityRollupProfilesTestsBase(fx);

/// <summary>The same tests on a PostgreSQL host of their own.</summary>
[Trait("Category", "Postgres")]
public sealed class ActivityRollupProfilesPostgresTests(PostgresFixture fx) : ActivityRollupProfilesTestsBase(fx), IClassFixture<PostgresFixture>;

public abstract class ActivityRollupProfilesTestsBase(XrmdFixture fx) : IAsyncLifetime
{
    private readonly string _tag = "arp" + Guid.NewGuid().ToString("N")[..8];
    private int _names;

    private IServiceProvider Services => fx.App.Services;
    private IMetadataStore Store => Services.GetRequiredService<IMetadataStore>();
    private OrganizationService Admin => TestServices.NewOrganizationService(Services, fx.AdminObjectId);

    public Task InitializeAsync() => SetSettingAsync(null);

    public Task DisposeAsync() => SetSettingAsync(null);

    // ---- plumbing ------------------------------------------------------------------------------------------------------------

    private async Task<T> InSessionAsync<T>(Func<DataSession, Task<T>> work)
    {
        await using var conn = await Services.GetRequiredService<IDbConnectionFactory>().OpenAsync(default);
        return await work(new DataSession(conn, null));
    }

    /// <summary>Replaces the environment value of the setting (null: no row, so the definition's empty default applies).</summary>
    private async Task SetSettingAsync(string? value)
    {
        await InSessionAsync(async s =>
        {
            await using var cmd = s.Command($"DELETE FROM {s.DataTable(AppModuleSchema.OrganizationSetting)} WHERE settingdefinitionid = @id");
            cmd.AddParameter("@id", DbType.Guid, AppModuleSchema.ActivityRollupProfilesId);
            await cmd.ExecuteNonQueryAsync();
            return 0;
        });
        if (value is null) return;
        await Admin.CreateAsync(new Entity(AppModuleSchema.OrganizationSetting)
        {
            ["uniquename"] = AppModuleSchema.ActivityRollupProfiles, ["displayname"] = AppModuleSchema.ActivityRollupProfiles, ["value"] = value,
            ["settingdefinitionid"] = new EntityReference(AppModuleSchema.SettingDefinition, AppModuleSchema.ActivityRollupProfilesId),
        });
    }

    private async Task<string> ResourceAsync(string json)
    {
        var name = $"{_tag}_{++_names}.json";
        await Admin.CreateAsync(new Entity("webresource")
        {
            ["name"] = name, ["displayname"] = name, ["webresourcetype"] = new OptionSetValue(3),
            ["content"] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json)),
        });
        return name;
    }

    private static string Profile(string name, string rootTable, params string[] paths) =>
        $$"""{"name":"{{name}}","version":1,"rootTable":"{{rootTable}}","paths":[{{string.Join(",", paths)}}]}""";

    private static string Path(params string[] edges) => "[" + string.Join(",", edges) + "]";

    private static string Edge(string relationship, string? direction = null) =>
        direction is null ? $$"""{"relationship":"{{relationship}}"}""" : $$"""{"relationship":"{{relationship}}","direction":"{{direction}}"}""";

    /// <summary>Publishes a single file with <paramref name="profiles"/> and points the setting at it.</summary>
    private async Task UseAsync(params string[] profiles)
    {
        var name = await ResourceAsync($$"""{"profiles":[{{string.Join(",", profiles)}}]}""");
        await SetSettingAsync(JsonSerializer.Serialize(new[] { name }));
    }

    private Task<(ActivityRollupProfile Profile, IReadOnlyList<IReadOnlyList<ResolvedEdge>> Paths)> ResolveAsync(string profile, string root) =>
        InSessionAsync(s => ActivityRollupProfiles.ResolveAsync(s, Store, profile, root, default));

    private async Task<XrmdFaultException> FaultAsync(string profile, string root)
    {
        var e = await Assert.ThrowsAsync<XrmdFaultException>(() => ResolveAsync(profile, root));
        e.HttpStatus.Should().Be(400);
        return e;
    }

    // ---- the relationships the model seeds -------------------------------------------------------------------------------------

    private const string AccountContacts = "contact_customer_accounts", AccountParent = "account_parent_account";

    // ---- tests ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Resolves_account_to_contacts_toMany()
    {
        await UseAsync(Profile("p", "account", Path(Edge(AccountContacts))));
        var (profile, paths) = await ResolveAsync("p", "account");
        profile.Name.Should().Be("p");
        var edge = paths.Should().ContainSingle().Which.Should().ContainSingle().Subject;
        edge.Relationship.Should().Be(AccountContacts);
        (edge.FromTable, edge.ToTable).Should().Be(("account", "contact"));
        (edge.FromColumn, edge.ToColumn).Should().Be(("accountid", "parentcustomerid"));
    }

    [Fact]
    public async Task Resolves_toOne_parent()
    {
        await UseAsync(Profile("p", "contact", Path(Edge(AccountContacts))));
        var edge = (await ResolveAsync("p", "contact")).Paths.Single().Single();
        (edge.FromTable, edge.ToTable).Should().Be(("contact", "account"));
        (edge.FromColumn, edge.ToColumn).Should().Be(("parentcustomerid", "accountid"));
    }

    [Fact]
    public async Task Self_referential_needs_direction()
    {
        await UseAsync(Profile("bare", "account", Path(Edge(AccountParent))),
            Profile("down", "account", Path(Edge(AccountParent, "toMany"))),
            Profile("up", "account", Path(Edge(AccountParent, "toOne"))));

        (await FaultAsync("bare", "account")).Message.Should().Contain("Activity rollup profile 'bare' is invalid:").And.Contain(AccountParent).And.Contain("direction");
        var down = (await ResolveAsync("down", "account")).Paths.Single().Single();
        (down.FromColumn, down.ToColumn).Should().Be(("accountid", "parentaccountid"));
        var up = (await ResolveAsync("up", "account")).Paths.Single().Single();
        (up.FromColumn, up.ToColumn).Should().Be(("parentaccountid", "accountid"));
    }

    [Fact]
    public async Task Contradicting_direction_is_T_BadProfile()
    {
        await UseAsync(Profile("p", "account", Path(Edge(AccountContacts, "toOne"))));
        (await FaultAsync("p", "account")).Message.Should().Contain("Activity rollup profile 'p' is invalid:").And.Contain("contradicts");
    }

    [Fact]
    public async Task Unknown_relationship_is_T_BadProfile()
    {
        await UseAsync(Profile("p", "account", Path(Edge("no_such_relationship"))));
        (await FaultAsync("p", "account")).Message.Should().StartWith("Activity rollup profile 'p' is invalid: ").And.Contain("no_such_relationship");
    }

    [Fact]
    public async Task ManyToMany_is_T_BadProfile()
    {
        var manyToMany = Store.GetManyToManyDefinitions().First(r => r.Entity1LogicalName == "systemuser" || r.Entity2LogicalName == "systemuser").SchemaName!;
        await UseAsync(Profile("p", "systemuser", Path(Edge(manyToMany))));
        (await FaultAsync("p", "systemuser")).Message.Should().StartWith("Activity rollup profile 'p' is invalid: ").And.Contain(manyToMany).And.Contain("many-to-many");
    }

    [Fact]
    public async Task Edge_not_continuing_path_is_T_BadProfile()
    {
        // contact_customer_accounts connects account and contact: it cannot start at a team.
        await UseAsync(Profile("p", "team", Path(Edge(AccountContacts))));
        (await FaultAsync("p", "team")).Message.Should().StartWith("Activity rollup profile 'p' is invalid: ").And.Contain("does not continue the path");
    }

    [Fact]
    public async Task Second_edge_not_continuing_path_is_T_BadProfile()
    {
        // account -> contact, then account_parent_account needs account: contact is not on it.
        await UseAsync(Profile("p", "account", Path(Edge(AccountContacts), Edge(AccountParent, "toMany"))));
        (await FaultAsync("p", "account")).Message.Should().Contain("does not continue the path");
    }

    [Fact]
    public async Task Missing_profile_is_T_NoProfile()
    {
        await UseAsync(Profile("other", "account", Path(Edge(AccountContacts))));
        (await FaultAsync("p", "account")).Message.Should().Be(
            "Profile 'p' is not defined in the web resources of the setting xrmverse_ActivityRollupProfiles.");
    }

    [Fact]
    public async Task Wrong_root_table_is_T_RootTable()
    {
        await UseAsync(Profile("p", "account", Path(Edge(AccountContacts))));
        (await FaultAsync("p", "contact")).Message.Should().Be("Activity rollup profile 'p' is for table 'account', not 'contact'.");
    }

    [Fact]
    public async Task Setting_empty_is_T_NoProfile()
    {
        // No row: the definition's empty default applies.
        (await FaultAsync("p", "account")).Message.Should().Be("Profile 'p' is not defined in the web resources of the setting xrmverse_ActivityRollupProfiles.");
        // An empty row value too.
        await SetSettingAsync("  ");
        (await FaultAsync("p", "account")).Message.Should().StartWith("Profile 'p' is not defined");
    }

    [Fact]
    public async Task Resource_missing_is_T_BadResource()
    {
        await SetSettingAsync($"[\"{_tag}_nowhere.json\"]");
        (await FaultAsync("p", "account")).Message.Should().Be(
            $"Web resource '{_tag}_nowhere.json' of the setting xrmverse_ActivityRollupProfiles is not a valid activity rollup profile file: the web resource does not exist.");
    }

    [Fact]
    public async Task Setting_value_not_a_json_array_of_strings_is_T_BadResource()
    {
        foreach (var value in new[] { "not json", "{\"a\":1}", "[1,2]", "\"one\"" })
        {
            await SetSettingAsync(value);
            (await FaultAsync("p", "account")).Message.Should().StartWith("Web resource '(setting value)' of the setting xrmverse_ActivityRollupProfiles is not a valid activity rollup profile file: ", value);
        }
    }

    [Fact]
    public async Task Invalid_file_is_T_BadResource_naming_the_resource()
    {
        var name = await ResourceAsync("""{"profiles":[{"name":"p"}]}""");
        await SetSettingAsync(JsonSerializer.Serialize(new[] { name }));
        (await FaultAsync("p", "account")).Message.Should().StartWith($"Web resource '{name}' of the setting xrmverse_ActivityRollupProfiles is not a valid activity rollup profile file: ");
    }

    [Fact]
    public async Task Same_profile_in_two_files_is_T_BadResource_on_the_second()
    {
        var first = await ResourceAsync($$"""{"profiles":[{{Profile("p", "account", Path(Edge(AccountContacts)))}}]}""");
        var second = await ResourceAsync($$"""{"profiles":[{{Profile("p", "account", Path(Edge(AccountContacts)))}}]}""");
        await SetSettingAsync(JsonSerializer.Serialize(new[] { first, second }));
        var message = (await FaultAsync("p", "account")).Message;
        message.Should().StartWith($"Web resource '{second}' of the setting xrmverse_ActivityRollupProfiles is not a valid activity rollup profile file: ")
            .And.Contain("'p'").And.Contain(first);
    }

    [Fact]
    public async Task Profile_in_a_second_file_is_found()
    {
        var first = await ResourceAsync($$"""{"profiles":[{{Profile("a", "account", Path(Edge(AccountContacts)))}}]}""");
        var second = await ResourceAsync($$"""{"profiles":[{{Profile("b", "contact", Path(Edge(AccountContacts)))}}]}""");
        await SetSettingAsync(JsonSerializer.Serialize(new[] { first, second }));
        (await ResolveAsync("b", "contact")).Profile.RootTable.Should().Be("contact");
    }
}
