using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Mcp.Tools;
using Xrmd.Metadata;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Model.Security;
using Xrmd.Pipeline;
using Xrmd.Security;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The organization service's model query member, <see cref="OrganizationService.RetrieveRecordsAsync(RecordQuery, CancellationToken)"/>,
/// against the SDK member it twins, <c>RetrieveMultipleAsync(QueryBase)</c> with a query expression: for a corpus of queries (columns, all
/// columns, <c>Equal</c> and <c>In</c> conditions on each value kind, orders, links, <c>TopCount</c>, paging with a cookie, an invalid
/// query, an unknown table, a secured column, a null query, a caller who is no member), each member is run on the same rows and gives the
/// same core calls (<see cref="CoreCallRecorder"/>, queries written member by member), the same <c>ContextDumpPlugin</c> dumps at stages
/// 20 and 40 of <c>RetrieveMultiple</c>, the same rows (each value with its CLR type; the SDK rows read into the model), the same fault and
/// the same query afterwards. A stage 20 step that changes the query is seen page after page by a caller that reads every page with one
/// query object, on both members. Each test runs on a host of its own (its own database); ids, identity tokens and dates are numbered or
/// masked in each text before the two are compared.
/// </summary>
[Collection("xrmd")]
public sealed class RecordQueryDoorTests(XrmdFixture fx)
{
    private const string Table = "new_doorquery";
    private const string DumpLog = TestEntities.PipeLog2;
    private static readonly DateTime FixedDate = new(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);

    /// <summary>The corpus: each query is built anew for each member.</summary>
    private static IEnumerable<(string Title, Func<RecordQuery> Query)> Corpus(Guid account)
    {
        yield return ("columns", () => Query(Columns("new_name", "new_count", "new_kind", "new_flag", "new_price", "new_due", "new_accountid"),
            Order("new_name")));
        yield return ("all columns", () => Query(new ColumnSelection { AllColumns = true }, Order("new_name")));
        yield return ("no column", () => Query(new ColumnSelection(), Order("new_name")));
        foreach (var (column, equal, @in) in new (string, object, object[])[]
                 {
                     ("new_name", "Door B", ["Door A", "Door C"]),
                     ("new_count", 2, [1, 3]),
                     ("new_kind", 2, [1, 3]),
                     ("new_flag", true, [false]),
                     ("new_price", 20.5m, [10.25m, 30.75m]),
                     ("new_due", FixedDate, [FixedDate.AddDays(1), FixedDate.AddDays(2)]),
                     ("new_accountid", account, [account, Guid.Empty]),
                 })
        {
            yield return ("Equal on " + column, () => Condition(Query(Columns("new_name", column), Order("new_name")), column, FilterOperator.Equal, equal));
            yield return ("In on " + column, () => Condition(Query(Columns("new_name", column), Order("new_name")), column, FilterOperator.In, @in));
        }
        yield return ("orders", () => Query(Columns("new_name", "new_kind"), new QueryOrder { AttributeName = "new_kind", Direction = SortDirection.Descending },
            Order("new_name")));
        yield return ("a link with columns and a condition", () =>
        {
            var query = Query(Columns("new_name"), Order("new_name"));
            var link = new QueryLink
            {
                FromEntityName = Table, FromAttributeName = "new_accountid", ToEntityName = "account", ToAttributeName = "accountid",
                Join = JoinKind.Inner, Alias = "acc", Columns = Columns("name"),
            };
            link.Criteria!.Conditions.Add(new QueryCondition { AttributeName = "name", Operator = FilterOperator.Equal, Values = ["Door account"] });
            query.Links.Add(link);
            return query;
        });
        yield return ("an outer link", () =>
        {
            var query = Query(Columns("new_name"), Order("new_name"));
            query.Links.Add(new QueryLink
            {
                FromEntityName = Table, FromAttributeName = "new_accountid", ToEntityName = "account", ToAttributeName = "accountid",
                Join = JoinKind.LeftOuter, Alias = "acc", Columns = Columns("name", "accountid"),
            });
            return query;
        });
        yield return ("a filter of or", () =>
        {
            var query = Query(Columns("new_name"), Order("new_name"));
            var or = new QueryFilter { Logic = FilterLogic.Or };
            or.Conditions.Add(new QueryCondition { AttributeName = "new_count", Operator = FilterOperator.Equal, Values = [1] });
            or.Conditions.Add(new QueryCondition { AttributeName = "new_kind", Operator = FilterOperator.Null });
            query.Criteria!.Filters.Add(or);
            return query;
        });
        yield return ("TopCount", () =>
        {
            var query = Query(Columns("new_name"), Order("new_name"));
            query.TopCount = 2;
            return query;
        });
        yield return ("distinct", () =>
        {
            var query = Query(Columns("new_count"), Order("new_count"));
            query.Distinct = true;
            return query;
        });
        yield return ("refused: distinct, ordered by a choice column", () =>
        {
            var query = Query(Columns("new_kind"), Order("new_kind"));
            query.Distinct = true;
            return query;
        });
        yield return ("the first page", () => Paged(Query(Columns("new_name"), Order("new_name")), 1, 2, null));
        yield return ("refused before any step: a condition comparing columns", () =>
        {
            var query = Query(Columns("new_name"));
            query.Criteria!.Conditions.Add(new QueryCondition
            {
                AttributeName = "new_count", Operator = FilterOperator.Equal, CompareColumns = true, Values = ["new_kind"],
            });
            return query;
        });
        yield return ("refused: an unknown column", () => Query(Columns("new_name", "new_nosuchcolumn"), Order("new_name")));
        yield return ("refused: an unknown condition column", () =>
            Condition(Query(Columns("new_name")), "new_nosuchcolumn", FilterOperator.Equal, "x"));
        yield return ("refused: an unknown table", () => new RecordQuery { EntityName = "new_nosuchtable", Columns = Columns("new_name") });
        yield return ("refused: a query without a table", () => new RecordQuery { Columns = Columns("new_name") });
    }

    /// <summary>The corpus as the administrator: the same calls, dumps, rows, fault and query afterwards on both members.</summary>
    [Fact]
    public async Task Model_member_answers_as_the_sdk_member()
    {
        await using var door = await Door.StartAsync(fx);
        var account = door.Account;
        await door.DumpsAsync();
        foreach (var (title, query) in Corpus(account))
        {
            var text = await door.CompareAsync(title, fx.AdminObjectId, query);
            if (title.StartsWith("refused before any step", StringComparison.Ordinal))
                text.Should().StartWith("fault: XrmdFaultException|80040203|400|", title);
            else if (title.StartsWith("refused", StringComparison.Ordinal))
                text.Should().MatchRegex("(^|\n)fault: ", title);
            else
                text.Should().Contain("--- dump RetrieveMultiple|20|").And.Contain("--- dump RetrieveMultiple|40|").And.Contain("\nrow ", title);
        }
    }

    /// <summary>
    /// Paging with a cookie: the second page read with the first page's cookie (the caller's query object changed between the two reads,
    /// as a caller that reads page after page changes it), on both members.
    /// </summary>
    [Fact]
    public async Task Paging_with_a_cookie_answers_as_the_sdk_member()
    {
        await using var door = await Door.StartAsync(fx);
        await door.DumpsAsync();
        var (sdk, model) = await door.BothAsync(fx.AdminObjectId, () => Paged(Query(Columns("new_name"), Order("new_name")), 1, 2, null),
            async (service, query) =>
            {
                var first = await service.RetrieveMultipleAsync(query);
                query.PageInfo.PageNumber = 2;
                query.PageInfo.PagingCookie = first.PagingCookie;
                return RowsText(first.ToModel()) + RowsText((await service.RetrieveMultipleAsync(query)).ToModel());
            },
            async (service, query) =>
            {
                var first = await service.RetrieveRecordsAsync(query);
                query.Paging!.PageNumber = 2;
                query.Paging.PagingCookie = first.PagingCookie;
                return RowsText(first) + RowsText(await service.RetrieveRecordsAsync(query));
            });
        model.Should().Be(sdk);
        model.Should().Contain("more records True").And.Contain("Door C");
    }

    /// <summary>A secured column, selected and filtered on, and all columns, as a caller with a narrower role than the administrator.</summary>
    [Fact]
    public async Task Secured_column_answers_as_the_sdk_member()
    {
        await using var door = await Door.StartAsync(fx);
        var reader = await door.ReaderAsync();
        await door.DumpsAsync();
        await door.CompareAsync("a secured column selected", reader, () => Query(Columns("new_name", "new_secret"), Order("new_name")));
        await door.CompareAsync("a secured column filtered on", reader, () =>
            Condition(Query(Columns("new_name"), Order("new_name")), "new_secret", FilterOperator.Equal, "secret of A"));
        await door.CompareAsync("all columns", reader, () => Query(new ColumnSelection { AllColumns = true }, Order("new_name")));
    }

    /// <summary>A caller who is not a member of the organization, with an invalid query; a null query: the caller is resolved first, then the query is read, as the SDK member does.</summary>
    [Fact]
    public async Task Refusals_answer_as_the_sdk_member()
    {
        await using var door = await Door.StartAsync(fx);
        await door.DumpsAsync();
        var stranger = Guid.NewGuid();
        await door.CompareAsync("no member, a valid query", stranger, () => Query(Columns("new_name")));
        await door.CompareAsync("no member, an invalid query", stranger, () => Query(Columns("new_nosuchcolumn")));
        await door.CompareAsync("no member, an unknown table", stranger, () => new RecordQuery { EntityName = "new_nosuchtable" });

        var service = door.Service(fx.AdminObjectId);
        var sdk = await FaultAsync(() => service.RetrieveMultipleAsync((QueryBase)null!));
        var model = await FaultAsync(() => service.RetrieveRecordsAsync((RecordQuery)null!));
        model.Should().Be(sdk).And.StartWith("fault: ArgumentNullException");
    }

    /// <summary>
    /// A stage 20 step that adds a condition to the query, while a caller reads every page with one query object (one row per page): on
    /// both members the step's change stays in the caller's query, so each page has one condition more, and the core calls, the dumps, the
    /// rows and the query afterwards are the same. The model member is read through <see cref="MetadataTools"/>' own page reader.
    /// </summary>
    [Fact]
    public async Task Step_change_to_the_query_stays_across_pages()
    {
        await McpTests.MetadataPageSize.WaitAsync();
        var pageSize = MetadataTools.PageSize;
        try
        {
            MetadataTools.PageSize = 1;
            await using var door = await Door.StartAsync(fx);
            await door.PluginStepAsync("Xrmd.TestPlugins.QueryPlugin", 20, "edit|new_code", rank: 1);
            await door.DumpsAsync(rank: 2);
            RecordQuery Paging() =>
                Condition(Query(Columns("new_name"), Order("new_name")), "new_name", FilterOperator.Like, "Door %");
            RecordQuery? modelQuery = null;
            QueryExpression? sdkQuery = null;
            var (sdk, model) = await door.BothAsync(fx.AdminObjectId, Paging,
                async (service, query) =>
                {
                    sdkQuery = query;
                    return RowsText(await SdkAllAsync(service, query));
                },
                async (service, query) =>
                {
                    modelQuery = query;
                    return RowsText(await MetadataTools.AllAsync(service, query, default));
                });
            model.Should().Be(sdk);
            modelQuery!.Criteria!.Conditions.Should().HaveCount(4, "the step added one condition on each of the three pages");
            sdkQuery!.Criteria.Conditions.Should().HaveCount(4);
            model.Should().Contain("Door A").And.Contain("Door B").And.Contain("Door C");
        }
        finally
        {
            MetadataTools.PageSize = pageSize;
            McpTests.MetadataPageSize.Release();
        }
    }

    /// <summary>The page reader <see cref="MetadataTools"/> had on the SDK member: every page, the paging cookie sent back.</summary>
    private static async Task<IReadOnlyList<Record>> SdkAllAsync(OrganizationService service, QueryExpression query)
    {
        query.PageInfo = new PagingInfo { PageNumber = 1, Count = MetadataTools.PageSize };
        var rows = new List<Record>();
        while (true)
        {
            var page = await service.RetrieveMultipleAsync(query);
            rows.AddRange(page.Entities.Select(e => e.ToModel()));
            if (!page.MoreRecords) return rows;
            query.PageInfo.PageNumber++;
            query.PageInfo.PagingCookie = page.PagingCookie;
        }
    }

    // ==== queries ===================================================================================================================

    private static RecordQuery Query(ColumnSelection columns, params QueryOrder[] orders) =>
        new() { EntityName = Table, Columns = columns, Orders = [.. orders] };

    private static ColumnSelection Columns(params string[] columns) => new() { Columns = [.. columns] };

    private static QueryOrder Order(string column) => new() { AttributeName = column, Direction = SortDirection.Ascending };

    private static RecordQuery Condition(RecordQuery query, string column, FilterOperator op, params object[] values)
    {
        query.Criteria!.Conditions.Add(new QueryCondition { AttributeName = column, Operator = op, Values = [.. values] });
        return query;
    }

    private static RecordQuery Paged(RecordQuery query, int page, int count, string? cookie)
    {
        query.Paging = new QueryPaging { PageNumber = page, Count = count, PagingCookie = cookie };
        return query;
    }

    // ==== texts =====================================================================================================================

    /// <summary>The rows of a page, each value with its CLR type, and the page's paging.</summary>
    private static string RowsText(RecordCollection page)
    {
        var text = new StringBuilder("page: entity ").Append(page.EntityName ?? "null").Append(", more records ").Append(page.MoreRecords)
            .Append(", cookie ").Append(page.PagingCookie ?? "null").Append(", total ").Append(page.TotalRecordCount.ToString(CultureInfo.InvariantCulture))
            .Append(", limit exceeded ").Append(page.TotalRecordCountLimitExceeded).Append('\n');
        return text.Append(RowsText(page.Records)).ToString();
    }

    private static string RowsText(IEnumerable<Record> rows)
    {
        var text = new StringBuilder();
        foreach (var row in rows)
        {
            text.Append("row ").Append(row.LogicalName).Append(' ').Append(row.Id.ToString("D")).Append('\n');
            foreach (var (name, value) in row.Attributes) text.Append("  ").Append(name).Append(": ").Append(CoreCallRecorder.Value(value)).Append('\n');
            foreach (var (name, value) in row.FormattedValues) text.Append("  formatted ").Append(name).Append(": ").Append(value).Append('\n');
        }
        return text.ToString();
    }

    private static async Task<string> RowsTextAsync(Func<Task<RecordCollection>> read)
    {
        try
        {
            return RowsText(await read());
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
        {
            return FaultText(ex.GetBaseException()) + "\n";
        }
    }

    private static async Task<string> FaultAsync(Func<Task> call)
    {
        try
        {
            await call();
            return "no fault";
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
        {
            return FaultText(ex);
        }
    }

    private static string FaultText(Exception ex) => "fault: " + ex.GetType().Name + (ex is XrmdFaultException f
        ? "|" + f.ErrorCode.ToString("X8", CultureInfo.InvariantCulture) + "|" + f.HttpStatus.ToString(CultureInfo.InvariantCulture)
        : "") + "|" + ex.Message;

    // ==== the organization of one test ==============================================================================================

    /// <summary>
    /// A host of its own (its own database) whose <see cref="IPipelineCore"/> is a <see cref="CoreCallRecorder"/> of the host's core, the
    /// test's table and rows, the plug-in steps (removed on dispose), and the recorded calls.
    /// </summary>
    private sealed class Door : IAsyncDisposable
    {
        private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        private static readonly Regex DatePattern = new("[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(\\.[0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})?");
        private static readonly Regex FormattedDatePattern = new("\\b[0-9]{1,2}/[0-9]{1,2}/20[2-9][0-9]( [0-9]{1,2}:[0-9]{2}( [AP]M)?)?");
        private static readonly Regex TokenPattern = new("@obj[0-9a-f]{8}-[0-9]+");

        private readonly List<string> _calls;
        private readonly List<AsyncServiceScope> _scopes = [];
        private readonly Dictionary<string, Guid> _types = [];
        private readonly List<Guid> _steps = [];
        private Guid _assembly;

        private Door(WebApplicationFactory<Program> app, List<string> calls, XrmdFixture fx)
        {
            App = app;
            _calls = calls;
            Fx = fx;
        }

        public WebApplicationFactory<Program> App { get; }

        public XrmdFixture Fx { get; }

        public Guid Account { get; private set; }

        private IServiceProvider Services => App.Services;

        private string ConnectionString => Services.GetRequiredService<IConfiguration>().GetConnectionString("Org")!;

        private IMetadataStore Store => Services.GetRequiredService<IMetadataStore>();

        private OrganizationService Admin => Service(Fx.AdminObjectId);

        /// <summary>The host, the table <see cref="Table"/> with its rows, and an account they link to.</summary>
        public static async Task<Door> StartAsync(XrmdFixture fx)
        {
            var calls = new List<string>();
            var app = fx.WithOwnDatabase(b => b.ConfigureTestServices(s =>
                s.AddScoped<IPipelineCore>(sp => new McpAdminTwinTests.ParametersShown(
                    new CoreCallRecorder(sp.GetRequiredService<CoreOperations>(), calls), calls))));
            _ = app.Server;
            var door = new Door(app, calls, fx);
            await app.Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
            await TestEntities.EnsurePipeAsync(door.Store);
            door._assembly = await PluginTestHelper.EnsureAssemblyAsync(door.Admin, PluginTestHelper.TestPluginBytes);
            await door.TableAsync();
            lock (calls) calls.Clear();
            return door;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                foreach (var step in _steps) await Admin.DeleteAsync("sdkmessageprocessingstep", step);
            }
            finally
            {
                foreach (var scope in _scopes) await scope.DisposeAsync();
                await App.DisposeAsync();
            }
        }

        /// <summary>An organization service of <paramref name="objectId"/> on a new scope of the host, whose executor runs on the recorded core.</summary>
        public OrganizationService Service(Guid objectId)
        {
            GitCallerScope.BeginRequest();
            var scope = Services.CreateAsyncScope();
            _scopes.Add(scope);
            var sp = scope.ServiceProvider;
            var callers = new CallerResolver(sp.GetRequiredService<IDbConnectionFactory>(), new TestServices.StubUser(objectId),
                sp.GetRequiredService<SecurityCache>());
            return ActivatorUtilities.CreateInstance<OrganizationService>(sp, callers);
        }

        /// <summary>
        /// <see cref="Table"/>, user-owned: a text primary name, a memo, a text, a whole number, a choice, two options, a currency, a date and time, a
        /// secured text and a lookup to <c>account</c>; an account and rows A, B and C with values of each kind.
        /// </summary>
        private async Task TableAsync()
        {
            var admin = Admin;
            await admin.ExecuteAsync(new CreateEntityRequest
            {
                Entity = TestHelpers.Entity(Table, "new_DoorQuery", "Door query"),
                PrimaryAttribute = new StringAttributeMetadata
                {
                    LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = TestHelpers.Label("Name"),
                    RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                },
            });
            Task Column(AttributeMetadata column) => admin.ExecuteAsync(new CreateAttributeRequest { EntityName = Table, Attribute = column });
            await Column(new MemoAttributeMetadata { LogicalName = "new_memo", SchemaName = "new_Memo", MaxLength = 2000 });
            await Column(new StringAttributeMetadata { LogicalName = "new_code", SchemaName = "new_Code", MaxLength = 50 });
            await Column(new IntegerAttributeMetadata { LogicalName = "new_count", SchemaName = "new_Count" });
            await Column(new PicklistAttributeMetadata
            {
                LogicalName = "new_kind", SchemaName = "new_Kind", DisplayName = TestHelpers.Label("Kind"),
                OptionSet = new OptionSetMetadata([new OptionMetadata(TestHelpers.Label("One"), 1), new OptionMetadata(TestHelpers.Label("Two"), 2),
                    new OptionMetadata(TestHelpers.Label("Three"), 3)]) { IsGlobal = false, OptionSetType = OptionSetType.Picklist },
            });
            await Column(new BooleanAttributeMetadata
            {
                LogicalName = "new_flag", SchemaName = "new_Flag",
                OptionSet = new BooleanOptionSetMetadata(new OptionMetadata(TestHelpers.Label("Yes"), 1), new OptionMetadata(TestHelpers.Label("No"), 0)),
            });
            await Column(new MoneyAttributeMetadata { LogicalName = "new_price", SchemaName = "new_Price", PrecisionSource = 2 });
            await Column(new DateTimeAttributeMetadata
            {
                LogicalName = "new_due", SchemaName = "new_Due", Format = DateTimeFormat.DateAndTime, DateTimeBehavior = DateTimeBehavior.UserLocal,
            });
            await Column(new StringAttributeMetadata { LogicalName = "new_secret", SchemaName = "new_Secret", MaxLength = 50, IsSecured = true });
            await admin.ExecuteAsync(new CreateOneToManyRequest
            {
                OneToManyRelationship = new OneToManyRelationshipMetadata
                {
                    SchemaName = "new_account_new_doorquery", ReferencedEntity = "account", ReferencingEntity = Table,
                    CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                },
                Lookup = new LookupAttributeMetadata { LogicalName = "new_accountid", SchemaName = "new_accountid" },
            });

            Account = await admin.CreateAsync(new Entity("account", NextId()) { ["name"] = "Door account" });
            await admin.CreateAsync(new Entity(Table, NextId())
            {
                ["new_name"] = "Door A", ["new_memo"] = "memo of A", ["new_code"] = "no-such-value", ["new_count"] = 1, ["new_kind"] = new OptionSetValue(1), ["new_flag"] = false,
                ["new_price"] = new Money(10.25m), ["new_due"] = FixedDate.AddDays(1), ["new_secret"] = "secret of A",
                ["new_accountid"] = new EntityReference("account", Account),
            });
            await admin.CreateAsync(new Entity(Table, NextId())
            {
                ["new_name"] = "Door B", ["new_code"] = "no-such-value", ["new_count"] = 2, ["new_kind"] = new OptionSetValue(2), ["new_flag"] = true,
                ["new_price"] = new Money(20.5m), ["new_due"] = FixedDate,
            });
            await admin.CreateAsync(new Entity(Table, NextId())
            {
                ["new_name"] = "Door C", ["new_code"] = "no-such-value", ["new_count"] = 3, ["new_price"] = new Money(30.75m),
                ["new_due"] = FixedDate.AddDays(2), ["new_accountid"] = new EntityReference("account", Account),
            });
        }

        private int _ordered;

        /// <summary>The next fixed id of a row, growing with the order of creation (the same order on every provider).</summary>
        private Guid NextId() => new($"d0012e5e-0000-4000-8000-{++_ordered:x12}");

        /// <summary>A user with a role of its own on <see cref="Table"/>, <c>account</c> and the dump table; its object id.</summary>
        public async Task<Guid> ReaderAsync()
        {
            var cache = Services.GetRequiredService<SecurityCache>();
            var objectId = Guid.NewGuid();
            var user = await SecurityTestHelper.CreateUserAsync(ConnectionString, cache, await SecurityTestHelper.RootBusinessUnitAsync(ConnectionString), objectId);
            var privileges = new[] { (Table, AccessMask.ReadAccess), ("account", AccessMask.ReadAccess), (DumpLog, AccessMask.CreateAccess) }
                .Select(r => (PrivilegeNames.For(r.Item2, Store.GetTable(r.Item1)!), DepthMask.Global)).ToArray();
            var role = await SecurityTestHelper.CreateRoleAsync(ConnectionString, cache, "door reader", privileges);
            await SecurityTestHelper.AssignRoleAsync(ConnectionString, cache, user, role);
            return objectId;
        }

        /// <summary><c>ContextDumpPlugin</c> steps at stages 20 and 40 of <c>RetrieveMultiple</c> on <see cref="Table"/>.</summary>
        public async Task DumpsAsync(int rank = 1)
        {
            foreach (var stage in new[] { 20, 40 })
                await PluginStepAsync("Xrmd.TestPlugins.ContextDumpPlugin", stage, DumpLog + "#order", rank);
        }

        /// <summary>A synchronous step of the test plug-in <paramref name="type"/> on <c>RetrieveMultiple</c> of <see cref="Table"/>.</summary>
        public async Task PluginStepAsync(string type, int stage, string config, int rank)
        {
            if (!_types.TryGetValue(type, out var typeId))
                _types[type] = typeId = await PluginTestHelper.RegisterTypeAsync(Admin, _assembly, type);
            _steps.Add(await PluginTestHelper.RegisterStepAsync(Admin, typeId, "RetrieveMultiple", Table, stage, mode: 0, rank: rank, config: config));
        }

        /// <summary>
        /// One query of the corpus through both members as <paramref name="objectId"/>: the rows (or the fault), then the query object
        /// afterwards; the two texts must be the same.
        /// </summary>
        public async Task<string> CompareAsync(string title, Guid objectId, Func<RecordQuery> query)
        {
            var (sdk, model) = await BothAsync(objectId, query,
                async (service, q) =>
                {
                    var text = await RowsTextAsync(async () => (await service.RetrieveMultipleAsync(q)).ToModel());
                    return text + "query after: " + McpAdminTwinTests.ParametersShown.Members(new SdkMirror().In(q), 0) + "\n";
                },
                async (service, q) =>
                {
                    var text = await RowsTextAsync(() => service.RetrieveRecordsAsync(q));
                    return text + "query after: " + McpAdminTwinTests.ParametersShown.Members(q, 0) + "\n";
                });
            model.Should().Be(sdk, title);
            return model;
        }

        /// <summary>
        /// <paramref name="query"/> run by <paramref name="sdk"/> (as a query expression, the model query written out) and by
        /// <paramref name="model"/>, each on a new service of <paramref name="objectId"/>: for each, the core calls (without the dumps' own
        /// writes), the dumps in the order they were written, then the text the body gives, normalised.
        /// </summary>
        public async Task<(string Sdk, string Model)> BothAsync(Guid objectId, Func<RecordQuery> query,
            Func<OrganizationService, QueryExpression, Task<string>> sdk, Func<OrganizationService, RecordQuery, Task<string>> model)
        {
            var sdkText = await RunAsync(() => sdk(Service(objectId), (QueryExpression)new SdkMirror().Out(query())!));
            var modelText = await RunAsync(() => model(Service(objectId), query()));
            return (sdkText, modelText);
        }

        private async Task<string> RunAsync(Func<Task<string>> body)
        {
            await TakeDumpsAsync();
            lock (_calls) _calls.Clear();
            var answer = await body();
            List<string> calls;
            lock (_calls)
            {
                calls = [.. _calls.Where(c => !string.Join("\n", c.Split('\n').Take(2)).Contains(DumpLog, StringComparison.Ordinal))];
                _calls.Clear();
            }
            var text = new StringBuilder();
            foreach (var c in calls) text.Append("call ").Append(c).Append('\n');
            foreach (var (name, data) in await TakeDumpsAsync()) text.Append("--- dump ").Append(name).Append(" ---\n").Append(data).Append('\n');
            text.Append(answer);
            return Normalized(text.ToString());
        }

        /// <summary>The dumps written since the last call, in the order they were written, removed.</summary>
        private async Task<List<(string Name, string Data)>> TakeDumpsAsync()
        {
            var rows = new List<(string Name, string Data, int Seq)>();
            await using var conn = await TestProvider.OpenAsync(ConnectionString);
            await using (var cmd = TestSql.Command(conn, $"SELECT pb_name, pb_data FROM data.{DumpLog}"))
            await using (var rd = await cmd.ExecuteReaderAsync())
                while (await rd.ReadAsync())
                {
                    var data = (rd.IsDBNull(1) ? "" : rd.GetString(1)).Replace("\r\n", "\n");
                    var eol = data.IndexOf('\n');
                    rows.Add((rd.GetString(0), data[(eol + 1)..], int.Parse(data[..eol].Replace("Seq: ", ""), CultureInfo.InvariantCulture)));
                }
            await using (var cmd = TestSql.Command(conn, $"DELETE FROM data.{DumpLog}")) await cmd.ExecuteNonQueryAsync();
            return [.. rows.OrderBy(r => r.Seq).Select(r => (r.Name, r.Data))];
        }

        /// <summary>Ids and identity tokens numbered in first-seen order, dates from 2020 to 2099 masked.</summary>
        private static string Normalized(string text)
        {
            var tokens = new Dictionary<string, string>();
            text = TokenPattern.Replace(text, m =>
            {
                if (!tokens.TryGetValue(m.Value, out var n)) tokens[m.Value] = n = "@" + (tokens.Count + 1).ToString(CultureInfo.InvariantCulture);
                return n;
            });
            var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            text = GuidPattern.Replace(text, m =>
            {
                if (!ids.TryGetValue(m.Value, out var n)) ids[m.Value] = n = "{id" + (ids.Count + 1).ToString(CultureInfo.InvariantCulture) + "}";
                return n;
            });
            text = DatePattern.Replace(text, m => m.Value.StartsWith("20", StringComparison.Ordinal) && m.Value[2] is >= '2' and <= '9' ? "{date}" : m.Value);
            return FormattedDatePattern.Replace(text, "{date}");
        }
    }
}
