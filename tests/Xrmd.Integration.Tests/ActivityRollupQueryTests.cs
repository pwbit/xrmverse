using System.Data;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Core.ActivityRollup;
using Xrmd.Core.Errors;
using Xrmd.Integration.Tests.Postgres;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Security;
using static Xrmd.Integration.Tests.SecurityTestHelper;
using ModelRequest = Xrmd.Model.Messages.Request;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.Integration.Tests;

/// <summary>
/// X.19a task 4: the core message <c>xrmverse_RetrieveActivityRollup</c> through the model door of the organization service: the root's
/// own activities (Direct) and those of the records a profile reaches, as the caller reads them, ordered by <c>modifiedon</c> then
/// <c>activityid</c> descending in keyset pages, with a cursor bound to the request and the caller, and the coverage block.
/// </summary>
[Collection("xrmd")]
public sealed class ActivityRollupQueryTests(XrmdFixture fx) : ActivityRollupQueryTestsBase(fx);

/// <summary>The same tests on a PostgreSQL host of their own.</summary>
[Trait("Category", "Postgres")]
public sealed class ActivityRollupQueryPostgresTests(PostgresFixture fx) : ActivityRollupQueryTestsBase(fx), IClassFixture<PostgresFixture>;

public abstract class ActivityRollupQueryTestsBase(XrmdFixture fx) : IAsyncLifetime
{
    private const string TCursor =
        "The cursor is not valid for this request (expired, changed request or another user); start again without a cursor.";

    private readonly string _tag = "arq" + Guid.NewGuid().ToString("N")[..8];
    private int _names;

    private IServiceProvider Services => fx.App.Services;
    private OrganizationService Admin => ServiceFor(fx, fx.AdminObjectId);

    public Task InitializeAsync() => SetSettingAsync(null);

    public Task DisposeAsync() => SetSettingAsync(null);

    /// <summary>A clock the test moves.</summary>
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // ---- plumbing ------------------------------------------------------------------------------------------------------------

    private async Task InSessionAsync(Func<DataSession, Task> work)
    {
        await using var conn = await Services.GetRequiredService<IDbConnectionFactory>().OpenAsync(default);
        await work(new DataSession(conn, null));
    }

    private async Task SetSettingAsync(string? value)
    {
        await InSessionAsync(async s =>
        {
            await using var cmd = s.Command($"DELETE FROM {s.DataTable(AppModuleSchema.OrganizationSetting)} WHERE settingdefinitionid = @id");
            cmd.AddParameter("@id", DbType.Guid, AppModuleSchema.ActivityRollupProfilesId);
            await cmd.ExecuteNonQueryAsync();
        });
        if (value is null) return;
        await Admin.CreateAsync(new Entity(AppModuleSchema.OrganizationSetting)
        {
            ["uniquename"] = AppModuleSchema.ActivityRollupProfiles, ["displayname"] = AppModuleSchema.ActivityRollupProfiles, ["value"] = value,
            ["settingdefinitionid"] = new EntityReference(AppModuleSchema.SettingDefinition, AppModuleSchema.ActivityRollupProfilesId),
        });
    }

    /// <summary>Publishes one profile file holding <paramref name="profiles"/> and names it in the setting.</summary>
    private async Task UseProfilesAsync(params string[] profiles)
    {
        var name = $"{_tag}_{++_names}.json";
        await Admin.CreateAsync(new Entity("webresource")
        {
            ["name"] = name, ["displayname"] = name, ["webresourcetype"] = new OptionSetValue(3),
            ["content"] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($$"""{"profiles":[{{string.Join(",", profiles)}}]}""")),
        });
        await SetSettingAsync($"[\"{name}\"]");
    }

    private const string AccountContacts = """[{"relationship":"contact_customer_accounts"}]""";
    private const string AccountContactsContacts =
        """[{"relationship":"contact_customer_accounts"},{"relationship":"contact_customer_contacts","direction":"toMany"}]""";

    private static string Profile(string name, string modes = "\"Direct\",\"Related\",\"Extended\"", string extra = "", params string[] paths) =>
        $$"""{"name":"{{name}}","version":1,"rootTable":"account","allowedModes":[{{modes}}],"paths":[{{string.Join(",", paths)}}]{{extra}}}""";

    private Task<Guid> AccountAsync(Guid? owner = null)
    {
        var account = new Entity("account") { ["name"] = $"{_tag} account" };
        if (owner is { } o) account["ownerid"] = new EntityReference("systemuser", o);
        return Admin.CreateAsync(account);
    }

    private Task<Guid> ContactAsync(Microsoft.Xrm.Sdk.EntityReference parent) =>
        Admin.CreateAsync(new Entity("contact") { ["firstname"] = "Rollup", ["lastname"] = _tag, ["parentcustomerid"] = parent });

    private Task<Guid> ActivityAsync(string table, Microsoft.Xrm.Sdk.EntityReference? regarding, string subject = "a", Guid? owner = null)
    {
        var activity = new Entity(table) { ["subject"] = $"{_tag} {subject}" };
        if (regarding is not null) activity["regardingobjectid"] = regarding;
        if (owner is { } o) activity["ownerid"] = new Microsoft.Xrm.Sdk.EntityReference("systemuser", o);
        return Admin.CreateAsync(activity);
    }

    private static Microsoft.Xrm.Sdk.EntityReference Account(Guid id) => new("account", id);

    private static Microsoft.Xrm.Sdk.EntityReference Contact(Guid id) => new("contact", id);

    /// <summary>Sets <c>modifiedon</c> of the pointer rows (what the rollup reads and orders by).</summary>
    private Task SetModifiedOnAsync(DateTime utc, params Guid[] activities) => InSessionAsync(async s =>
    {
        foreach (var id in activities)
        {
            await using var cmd = s.Command($"UPDATE {s.DataTable("activitypointer")} SET modifiedon = @m WHERE activityid = @id");
            cmd.AddParameter("@m", DbType.DateTime2, utc);
            cmd.AddParameter("@id", DbType.Guid, id);
            await cmd.ExecuteNonQueryAsync();
        }
    });

    private static ModelRequest Rollup(Guid root, string? profile = null, string? mode = null, string[]? types = null,
        DateTimeOffset? from = null, DateTimeOffset? to = null, int? pageSize = null, string? cursor = null, string table = "account")
    {
        var request = new ModelRequest
        {
            Name = CoreOperations.RetrieveActivityRollup,
            Parameters = { ["Target"] = new Xrmd.Model.Records.RecordReference { LogicalName = table, Id = root } },
        };
        if (profile is not null) request.Parameters["Profile"] = profile;
        if (mode is not null) request.Parameters["Mode"] = mode;
        if (types is not null) request.Parameters["ActivityTypes"] = types;
        if (from is not null) request.Parameters["ModifiedFrom"] = from;
        if (to is not null) request.Parameters["ModifiedTo"] = to;
        if (pageSize is not null) request.Parameters["PageSize"] = pageSize;
        if (cursor is not null) request.Parameters["Cursor"] = cursor;
        return request;
    }

    private static IList<Record> Activities(Response response) => ((RecordCollection)response.Results["Activities"]!).Records;

    private static List<Guid> Ids(Response response) => [.. Activities(response).Select(r => r.Id)];

    private static ParameterBag Coverage(Response response) => (ParameterBag)response.Results["Coverage"]!;

    private static string? NextCursor(Response response) => (string?)response.Results["NextCursor"];

    /// <summary>Walks every page of <paramref name="request"/> (at most <paramref name="maxPages"/>), as <paramref name="service"/>.</summary>
    private static async Task<(List<Guid> Ids, int Pages)> AllPagesAsync(OrganizationService service, ModelRequest request, int maxPages = 200)
    {
        var ids = new List<Guid>();
        for (var page = 1; page <= maxPages; page++)
        {
            var response = await service.ExecuteAsync(request);
            ids.AddRange(Ids(response));
            var next = NextCursor(response);
            ((bool)Coverage(response)["HasMore"]!).Should().Be(next is not null);
            if (next is null) return (ids, page);
            request.Parameters["Cursor"] = next;
        }
        throw new InvalidOperationException("Too many pages.");
    }

    private static async Task<XrmdFaultException> FaultAsync(Func<Task> act, int status = 400)
    {
        var e = await Assert.ThrowsAsync<XrmdFaultException>(act);
        e.HttpStatus.Should().Be(status);
        return e;
    }

    private async Task<(Guid Id, OrganizationService Service)> UserAsync(params (string Privilege, DepthMask Depth)[] privileges)
    {
        var unit = await RootBusinessUnitAsync(fx);
        var oid = Guid.NewGuid();
        var id = await CreateUserAsync(fx, unit, oid);
        if (privileges.Length > 0) await GrantAsync(fx, id, team: false, privileges);
        return (id, ServiceFor(fx, oid));
    }

    // ---- Direct --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Direct_without_profile_returns_root_activities()
    {
        var root = await AccountAsync();
        var other = await AccountAsync();
        var task = await ActivityAsync("task", Account(root), "task");
        var email = await Admin.CreateAsync(new Entity("email")
        {
            ["subject"] = $"{_tag} email", ["description"] = "Body", ["regardingobjectid"] = Account(root),
        });
        await ActivityAsync("task", Account(other));
        await ActivityAsync("task", null);
        await SetModifiedOnAsync(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), task);
        await SetModifiedOnAsync(new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), email);

        var response = await Admin.ExecuteAsync(Rollup(root));

        response.Name.Should().Be(CoreOperations.RetrieveActivityRollup);
        Ids(response).Should().Equal(email, task);
        var first = Activities(response)[0];
        first.LogicalName.Should().Be("activitypointer");
        first.Attributes["activityid"].Should().Be(email);
        first.Attributes["activitytypecode"].Should().Be("email");
        first.Attributes["subject"].Should().Be($"{_tag} email");
        first.Attributes["modifiedon"].Should().Be(new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        first.Attributes["description"].Should().Be("Body");
        first.Attributes.Should().ContainKeys("statecode", "statuscode", "ownerid");
        var regarding = (Xrmd.Model.Records.RecordReference)first.Attributes["regardingobjectid"]!;
        (regarding.LogicalName, regarding.Id).Should().Be(("account", root));
        NextCursor(response).Should().BeNull();
        var coverage = Coverage(response);
        coverage.Keys.Should().BeEquivalentTo(["Mode", "Profile", "ProfileHash", "RelatedRecords", "LimitReached", "HasMore"]);
        coverage["Mode"].Should().Be("Direct");
        coverage["Profile"].Should().BeNull();
        coverage["ProfileHash"].Should().BeNull();
        coverage["RelatedRecords"].Should().Be(0);
        coverage["LimitReached"].Should().Be(false);
        coverage["HasMore"].Should().Be(false);
    }

    [Fact]
    public async Task Direct_matches_today_timeline_query()
    {
        var root = await AccountAsync();
        var ids = new List<Guid>();
        foreach (var table in new[] { "task", "email", "phonecall", "task", "appointment" })
            ids.Add(await ActivityAsync(table, Account(root)));
        // Two share a time, so the second key decides between them.
        await SetModifiedOnAsync(new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc), ids[1], ids[3]);

        var query = new QueryExpression("activitypointer") { ColumnSet = new ColumnSet("activityid") };
        query.Criteria.AddCondition("regardingobjectid", ConditionOperator.Equal, root);
        query.AddOrder("modifiedon", OrderType.Descending);
        query.AddOrder("activityid", OrderType.Descending);
        var timeline = (await Admin.RetrieveMultipleAsync(query)).Entities.Select(e => e.Id).ToList();
        timeline.Should().HaveCount(5);

        Ids(await Admin.ExecuteAsync(Rollup(root))).Should().Equal(timeline);
        (await AllPagesAsync(Admin, Rollup(root, pageSize: 2))).Ids.Should().Equal(timeline);
    }

    [Fact]
    public async Task Custom_activity_included()
    {
        var sms = $"new_sms{_tag}";
        var entity = TestHelpers.Entity(sms, sms, "SMS " + _tag);
        entity.IsActivity = true;
        await Admin.ExecuteAsync(new CreateEntityRequest
        {
            Entity = entity,
            PrimaryAttribute = new Microsoft.Xrm.Sdk.Metadata.StringAttributeMetadata
            {
                LogicalName = "subject", SchemaName = "Subject", MaxLength = 200, DisplayName = TestHelpers.Label("Subject"),
            },
        });
        try
        {
            var root = await AccountAsync();
            var task = await ActivityAsync("task", Account(root));
            var text = await ActivityAsync(sms, Account(root));

            var response = await Admin.ExecuteAsync(Rollup(root));
            Ids(response).Should().BeEquivalentTo([task, text]);
            Activities(response).Single(r => r.Id == text).Attributes["activitytypecode"].Should().Be(sms);
            Ids(await Admin.ExecuteAsync(Rollup(root, types: [sms]))).Should().Equal(text);
        }
        finally
        {
            await Admin.ExecuteAsync(new DeleteEntityRequest { LogicalName = sms });
        }
    }

    [Fact]
    public async Task ActivityTypes_and_dates_filter()
    {
        var root = await AccountAsync();
        var email = await ActivityAsync("email", Account(root));
        var task = await ActivityAsync("task", Account(root));
        var call = await ActivityAsync("phonecall", Account(root));
        var lateTask = await ActivityAsync("task", Account(root));
        await SetModifiedOnAsync(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), email);
        await SetModifiedOnAsync(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc), task, call);
        await SetModifiedOnAsync(new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), lateTask);

        Ids(await Admin.ExecuteAsync(Rollup(root, types: ["task", "email"]))).Should().BeEquivalentTo([email, task, lateTask]);
        // From is inclusive, To is exclusive.
        var from = new DateTimeOffset(2026, 2, 1, 1, 0, 0, TimeSpan.FromHours(1)); // 2026-02-01T00:00Z
        var to = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        Ids(await Admin.ExecuteAsync(Rollup(root, from: from, to: to))).Should().BeEquivalentTo([task, call]);
        Ids(await Admin.ExecuteAsync(Rollup(root, types: ["task"], from: from, to: to))).Should().Equal(task);
        Ids(await Admin.ExecuteAsync(Rollup(root, to: from))).Should().Equal(email);
    }

    [Fact]
    public async Task Unknown_activity_type_is_T_ActivityType()
    {
        var root = await AccountAsync();
        (await FaultAsync(() => Admin.ExecuteAsync(Rollup(root, types: ["task", "account"])))).Message
            .Should().Be("'account' is not an activity table.");
        (await FaultAsync(() => Admin.ExecuteAsync(Rollup(root, types: ["nosuchtable"])))).Message
            .Should().Be("'nosuchtable' is not an activity table.");
        (await FaultAsync(() => Admin.ExecuteAsync(Rollup(root, types: ["activitypointer"])))).Message
            .Should().Be("'activitypointer' is not an activity table.");
    }

    // ---- request checks ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Mode_not_allowed_is_T_Mode()
    {
        await UseProfilesAsync(Profile("p", "\"Direct\",\"Related\"", "", AccountContacts), Profile("r", "\"Related\"", "", AccountContacts));
        var root = await AccountAsync();

        (await FaultAsync(() => Admin.ExecuteAsync(Rollup(root, "p", "Extended")))).Message
            .Should().Be("Activity rollup profile 'p' does not allow mode 'Extended'.");
        (await FaultAsync(() => Admin.ExecuteAsync(Rollup(root, "r")))).Message
            .Should().Be("Activity rollup profile 'r' does not allow mode 'Direct'.");
        // A mode that is not one of the three names (case-sensitive) is a 400 that names them.
        (await FaultAsync(() => Admin.ExecuteAsync(Rollup(root, "p", "related")))).Message
            .Should().Contain("'Direct'").And.Contain("'Related'").And.Contain("'Extended'");
    }

    [Fact]
    public async Task Related_without_profile_is_T_ProfileRequired()
    {
        var root = await AccountAsync();
        (await FaultAsync(() => Admin.ExecuteAsync(Rollup(root, mode: "Related")))).Message.Should().Be("Mode 'Related' needs a profile.");
        (await FaultAsync(() => Admin.ExecuteAsync(Rollup(root, mode: "Extended")))).Message.Should().Be("Mode 'Extended' needs a profile.");
        // With a profile named, the requirement is met and the profile is looked up: none is defined here (T-NoProfile).
        (await FaultAsync(() => Admin.ExecuteAsync(Rollup(root, "missing", "Related")))).Message
            .Should().Be("Profile 'missing' is not defined in the web resources of the setting xrmverse_ActivityRollupProfiles.");
        (await FaultAsync(() => Admin.ExecuteAsync(new ModelRequest { Name = CoreOperations.RetrieveActivityRollup }))).Message
            .Should().Contain("Target");
    }

    [Fact]
    public async Task PageSize_over_profile_max_is_T_PageSize()
    {
        await UseProfilesAsync(Profile("p", extra: ",\"maxPageSize\":10", paths: AccountContacts));
        var root = await AccountAsync();

        (await FaultAsync(() => Admin.ExecuteAsync(Rollup(root, "p", "Related", pageSize: 11)))).Message
            .Should().Be("PageSize must be between 1 and 10.");
        (await FaultAsync(() => Admin.ExecuteAsync(Rollup(root, "p", pageSize: 0)))).Message.Should().Be("PageSize must be between 1 and 10.");
        (await Admin.ExecuteAsync(Rollup(root, "p", "Related", pageSize: 10))).Results.Should().ContainKey("Activities");
        // Without a profile the most is 100.
        (await FaultAsync(() => Admin.ExecuteAsync(Rollup(root, pageSize: 101)))).Message.Should().Be("PageSize must be between 1 and 100.");
        (await Admin.ExecuteAsync(Rollup(root, pageSize: 100))).Results.Should().ContainKey("Activities");
    }

    /// <summary>X.19a final review I2: without PageSize, the page is 50 or the profile's maxPageSize when that is smaller.</summary>
    [Fact]
    public async Task Default_page_size_fits_the_profile()
    {
        await UseProfilesAsync(Profile("p", extra: ",\"maxPageSize\":10", paths: AccountContacts));
        var root = await AccountAsync();
        var targets = new EntityCollection { EntityName = "task" };
        for (var i = 0; i < 12; i++)
            targets.Entities.Add(new Entity("task") { ["subject"] = $"{_tag} {i}", ["regardingobjectid"] = Account(root) });
        await Admin.ExecuteAsync(new CreateMultipleRequest { Targets = targets });

        var withProfile = await Admin.ExecuteAsync(Rollup(root, "p", "Direct"));
        Ids(withProfile).Should().HaveCount(10);
        Coverage(withProfile)["HasMore"].Should().Be(true);
        NextCursor(withProfile).Should().NotBeNull();

        // Without a profile the default stays 50.
        var withoutProfile = await Admin.ExecuteAsync(Rollup(root));
        Ids(withoutProfile).Should().HaveCount(12);
        Coverage(withoutProfile)["HasMore"].Should().Be(false);
    }

    // ---- where the message runs (final review I1) -------------------------------------------------------------------------------

    /// <summary>X.19a final review I1 (ruling R8): the SDK edge of the organization service refuses the message; the model door serves it.</summary>
    [Fact]
    public async Task Sdk_edge_refuses_the_message()
    {
        var root = await AccountAsync();
        var request = new OrganizationRequest(CoreOperations.RetrieveActivityRollup) { ["Target"] = Account(root) };

        (await FaultAsync(() => Admin.ExecuteAsync(request))).Message.Should().Be(
            "xrmverse_RetrieveActivityRollup is a Web API action: call POST /api/data/v9.2/xrmverse_RetrieveActivityRollup.");
        (await FaultAsync(() => Admin.ExecuteAsync(new OrganizationRequest("XRMVERSE_RETRIEVEACTIVITYROLLUP")))).Message.Should().Be(
            "xrmverse_RetrieveActivityRollup is a Web API action: call POST /api/data/v9.2/xrmverse_RetrieveActivityRollup.");
        (await Admin.ExecuteAsync(Rollup(root))).Results.Should().ContainKey("Activities");
    }

    /// <summary>X.19a final review I1: a plug-in that executes the message gets the dedicated 400 (the core's non-pipeline entry).</summary>
    [Fact]
    public async Task Plugin_cannot_call_the_message()
    {
        await TestEntities.EnsurePipeAsync(Services.GetRequiredService<IMetadataStore>());
        await Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
        await PluginTestHelper.ClearAsync(fx);
        try
        {
            var assembly = await PluginTestHelper.RegisterAssemblyAsync(Admin, PluginTestHelper.TestPluginBytes);
            var type = await PluginTestHelper.RegisterTypeAsync(Admin, assembly, "Xrmd.TestPlugins.TryExecutePlugin");
            await PluginTestHelper.RegisterStepAsync(Admin, type, "Create", TestEntities.PipeLog, 20, config: CoreOperations.RetrieveActivityRollup);

            var id = await Admin.CreateAsync(new Entity(TestEntities.PipeLog) { ["pb_name"] = _tag });

            string? data = null;
            await InSessionAsync(async s =>
            {
                await using var cmd = s.Command($"SELECT pb_data FROM {s.DataTable(TestEntities.PipeLog)} WHERE {TestEntities.PipeLog}id = @id");
                cmd.AddParameter("@id", DbType.Guid, id);
                data = await cmd.ExecuteScalarAsync() as string;
            });
            data.Should().Be($"caught {ErrorCodes.InvalidArgument}|" +
                "xrmverse_RetrieveActivityRollup is a Web API action: plug-ins and workflows cannot call it.");
        }
        finally
        {
            await PluginTestHelper.ClearAsync(fx);
        }
    }

    // ---- paging --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Equal_timestamps_cross_pages_without_gap()
    {
        // RF2: seven activities share one modifiedon; pages of three cut through them twice.
        var root = await AccountAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 7; i++) ids.Add(await ActivityAsync("task", Account(root), $"t{i}"));
        await SetModifiedOnAsync(new DateTime(2026, 4, 1, 9, 30, 0, DateTimeKind.Utc), [.. ids]);

        var first = await Admin.ExecuteAsync(Rollup(root, pageSize: 3));
        Ids(first).Should().HaveCount(3);
        Coverage(first)["HasMore"].Should().Be(true);

        var (all, pages) = await AllPagesAsync(Admin, Rollup(root, pageSize: 3));
        pages.Should().Be(3);
        all.Should().OnlyHaveUniqueItems().And.BeEquivalentTo(ids);
        all.Should().Equal(Ids(await Admin.ExecuteAsync(Rollup(root, pageSize: 7))));
    }

    [Fact]
    public async Task Hundred_pages_bounded()
    {
        var root = await AccountAsync();
        var targets = new EntityCollection { EntityName = "task" };
        for (var i = 0; i < 500; i++)
            targets.Entities.Add(new Entity("task") { ["subject"] = $"{_tag} {i}", ["regardingobjectid"] = Account(root) });
        await Admin.ExecuteAsync(new CreateMultipleRequest { Targets = targets });

        var (all, pages) = await AllPagesAsync(Admin, Rollup(root, pageSize: 5), maxPages: 101);

        pages.Should().Be(100);
        all.Should().HaveCount(500).And.OnlyHaveUniqueItems();
    }

    // ---- cursor --------------------------------------------------------------------------------------------------------------

    private async Task<(Guid Root, string Cursor)> FirstPageAsync()
    {
        var root = await AccountAsync();
        for (var i = 0; i < 3; i++) await ActivityAsync("task", Account(root));
        var cursor = NextCursor(await Admin.ExecuteAsync(Rollup(root, pageSize: 2)));
        cursor.Should().NotBeNull();
        return (root, cursor!);
    }

    [Fact]
    public async Task Cursor_of_other_user_is_T_Cursor()
    {
        var (root, cursor) = await FirstPageAsync();
        var (_, user) = await UserAsync(("prvReadAccount", DepthMask.Global), ("prvReadActivity", DepthMask.Global));

        (await user.ExecuteAsync(Rollup(root, pageSize: 2))).Results.Should().ContainKey("Activities");
        (await FaultAsync(() => user.ExecuteAsync(Rollup(root, pageSize: 2, cursor: cursor)))).Message.Should().Be(TCursor);
    }

    [Fact]
    public async Task Cursor_with_changed_filter_is_T_Cursor()
    {
        var (root, cursor) = await FirstPageAsync();
        Ids(await Admin.ExecuteAsync(Rollup(root, pageSize: 2, cursor: cursor))).Should().ContainSingle();

        (await FaultAsync(() => Admin.ExecuteAsync(Rollup(root, pageSize: 2, cursor: cursor, types: ["task"])))).Message.Should().Be(TCursor);
        (await FaultAsync(() => Admin.ExecuteAsync(Rollup(root, pageSize: 3, cursor: cursor)))).Message.Should().Be(TCursor);
        (await FaultAsync(() => Admin.ExecuteAsync(Rollup(root, pageSize: 2, cursor: cursor,
            from: new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero))))).Message.Should().Be(TCursor);
        var other = await AccountAsync();
        (await FaultAsync(() => Admin.ExecuteAsync(Rollup(other, pageSize: 2, cursor: cursor)))).Message.Should().Be(TCursor);
    }

    [Fact]
    public async Task Expired_cursor_is_T_Cursor()
    {
        var root = await AccountAsync();
        for (var i = 0; i < 3; i++) await ActivityAsync("task", Account(root));
        var caller = await TestServices.CallerAsync(Services, fx.AdminObjectId);
        var clock = new Clock(DateTimeOffset.UtcNow);
        await using var scope = Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<CoreOperations>();
        core.RollupClock = clock;
        await using var conn = await Services.GetRequiredService<IDbConnectionFactory>().OpenAsync(default);
        var s = new DataSession(conn, null);

        var cursor = NextCursor(await core.RetrieveActivityRollupAsync(Rollup(root, pageSize: 2), caller, s, default))!;
        clock.Now = clock.Now.AddMinutes(59);
        Ids(await core.RetrieveActivityRollupAsync(Rollup(root, pageSize: 2, cursor: cursor), caller, s, default)).Should().ContainSingle();
        clock.Now = clock.Now.AddMinutes(2);
        (await FaultAsync(() => core.RetrieveActivityRollupAsync(Rollup(root, pageSize: 2, cursor: cursor), caller, s, default))).Message
            .Should().Be(TCursor);
    }

    [Fact]
    public async Task Tampered_cursor_is_T_Cursor()
    {
        var (root, cursor) = await FirstPageAsync();
        var flipped = cursor[..10] + (cursor[10] == 'A' ? 'B' : 'A') + cursor[11..];
        foreach (var bad in new[] { flipped, cursor + "x", "garbage", cursor[..^4] })
            (await FaultAsync(() => Admin.ExecuteAsync(Rollup(root, pageSize: 2, cursor: bad)))).Message.Should().Be(TCursor);
    }

    // ---- security ------------------------------------------------------------------------------------------------------------

    /// <summary>X.19a final review m5: a caller who may read the root but holds no read privilege on activities gets the page query's 403.</summary>
    [Fact]
    public async Task No_activity_read_privilege_is_403()
    {
        var (userId, user) = await UserAsync(("prvReadAccount", DepthMask.Basic));
        var root = await AccountAsync(owner: userId);
        await ActivityAsync("task", Account(root));

        await FaultAsync(() => user.ExecuteAsync(Rollup(root)), 403);
    }

    [Fact]
    public async Task Revoked_access_applies_on_next_page()
    {
        // The cursor carries only a position: each page reads as the caller again, so a share removed between pages is gone.
        var (userId, user) = await UserAsync(("prvReadAccount", DepthMask.Basic), ("prvReadActivity", DepthMask.Basic));
        var root = await AccountAsync(owner: userId);
        var tasks = new List<Guid>();
        for (var i = 0; i < 4; i++) tasks.Add(await ActivityAsync("task", Account(root), $"t{i}"));
        for (var i = 0; i < 4; i++) await SetModifiedOnAsync(new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(-i), tasks[i]);
        foreach (var task in tasks)
            await Admin.ExecuteAsync(new GrantAccessRequest
            {
                Target = new Microsoft.Xrm.Sdk.EntityReference("task", task),
                PrincipalAccess = new PrincipalAccess { Principal = new Microsoft.Xrm.Sdk.EntityReference("systemuser", userId), AccessMask = AccessRights.ReadAccess },
            });
        Cache(fx).Invalidate();

        var first = await user.ExecuteAsync(Rollup(root, pageSize: 2));
        Ids(first).Should().Equal(tasks[0], tasks[1]);

        await Admin.ExecuteAsync(new RevokeAccessRequest
        {
            Target = new Microsoft.Xrm.Sdk.EntityReference("task", tasks[2]), Revokee = new Microsoft.Xrm.Sdk.EntityReference("systemuser", userId),
        });
        Cache(fx).Invalidate();

        var second = await user.ExecuteAsync(Rollup(root, pageSize: 2, cursor: NextCursor(first)));
        Ids(second).Should().Equal(tasks[3]);
        NextCursor(second).Should().BeNull();
    }

    [Fact]
    public async Task Unreadable_root_answers_as_Retrieve()
    {
        var (_, user) = await UserAsync(("prvReadAccount", DepthMask.Basic), ("prvReadActivity", DepthMask.Global));
        var hidden = await AccountAsync();
        await ActivityAsync("task", Account(hidden));

        var expected = await Assert.ThrowsAsync<XrmdFaultException>(() => user.RetrieveAsync("account", hidden, new ColumnSet("accountid")));
        var actual = await FaultAsync(() => user.ExecuteAsync(Rollup(hidden)), expected.HttpStatus);
        (actual.ErrorCode, actual.Message).Should().Be((expected.ErrorCode, expected.Message));

        var missing = Guid.NewGuid();
        var notFound = await Assert.ThrowsAsync<XrmdFaultException>(() => Admin.RetrieveAsync("account", missing, new ColumnSet("accountid")));
        var rollup = await FaultAsync(() => Admin.ExecuteAsync(Rollup(missing)), notFound.HttpStatus);
        (rollup.ErrorCode, rollup.Message).Should().Be((notFound.ErrorCode, notFound.Message));
        rollup.ErrorCode.Should().Be(ErrorCodes.ObjectDoesNotExist);
    }

    // ---- coverage ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Coverage_reports_counts_and_flags()
    {
        await UseProfilesAsync(
            Profile("p", paths: [AccountContacts, AccountContactsContacts]),
            Profile("small", extra: ",\"maxRelatedRecords\":1", paths: AccountContacts));
        var root = await AccountAsync();
        var c1 = await ContactAsync(Account(root));
        var c2 = await ContactAsync(Account(root));
        var grandchild = await ContactAsync(Contact(c1));
        var onRoot = await ActivityAsync("task", Account(root));
        var onC1 = await ActivityAsync("email", Contact(c1));
        var onC2 = await ActivityAsync("task", Contact(c2));
        var onGrandchild = await ActivityAsync("phonecall", Contact(grandchild));

        var direct = await Admin.ExecuteAsync(Rollup(root, "p"));
        Ids(direct).Should().Equal(onRoot);
        Coverage(direct)["Profile"].Should().Be("p");
        var hash = (string)Coverage(direct)["ProfileHash"]!;
        hash.Should().MatchRegex("^[0-9a-f]{64}$");
        Coverage(direct)["RelatedRecords"].Should().Be(0);

        var related = await Admin.ExecuteAsync(Rollup(root, "p", "Related"));
        Ids(related).Should().BeEquivalentTo([onRoot, onC1, onC2]);
        var coverage = Coverage(related);
        (coverage["Mode"], coverage["Profile"], coverage["ProfileHash"]).Should().Be(("Related", "p", hash));
        coverage["RelatedRecords"].Should().Be(2);
        coverage["LimitReached"].Should().Be(false);
        coverage["HasMore"].Should().Be(false);

        var extended = await Admin.ExecuteAsync(Rollup(root, "p", "Extended", pageSize: 3));
        Coverage(extended)["RelatedRecords"].Should().Be(3);
        Coverage(extended)["HasMore"].Should().Be(true);
        (await AllPagesAsync(Admin, Rollup(root, "p", "Extended", pageSize: 3))).Ids
            .Should().BeEquivalentTo([onRoot, onC1, onC2, onGrandchild]);

        var limited = await Admin.ExecuteAsync(Rollup(root, "small", "Related"));
        Coverage(limited)["LimitReached"].Should().Be(true);
        Coverage(limited)["RelatedRecords"].Should().Be(1);
        Ids(limited).Should().HaveCount(2).And.Contain(onRoot);
    }
}
