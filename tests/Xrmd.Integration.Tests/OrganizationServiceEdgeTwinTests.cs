using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Admin.Migration;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Pipeline.Bulk;
using Xrmd.Query.Model;
using Xrmd.Security;
using ChoiceValue = Xrmd.Model.Records.ChoiceValue;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;
using Record = Xrmd.Model.Records.Record;
using RecordCollection = Xrmd.Model.Records.RecordCollection;
using RecordQuery = Xrmd.Model.Query.RecordQuery;
using RecordReference = Xrmd.Model.Records.RecordReference;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pins (S.2i3b3a, Decision 10) of the organization service's SDK members and of the model door's bulk and Upsert answers,
/// written on the code before the SDK members become a class of their own, into <c>tests/fixtures/org-service-edge-twin/</c>.
/// <c>sdk-members.txt</c> holds, through <see cref="OrganizationService"/> (<c>async:</c>) and the request scope's
/// <see cref="IOrganizationService"/> (<c>sync:</c>), the answer or the fault of each SDK member, of one request per dispatch branch and
/// of requests to which several faults apply; <c>door.txt</c> holds the door's Upsert, its elastic bulk fan-out with a value several targets
/// share, its DeleteMultiple and two runs of one <see cref="RecordQuery"/>. Every value is printed with its kind and its invariant text;
/// every list is ordered by an ordinal key; ids are masked by role, else <c>{idN}</c> in first-seen order; dates, versions and session
/// tokens are masked. A missing file is written once and the test fails; an existing file is never rewritten. These are twin pins of our
/// own members, not goldens of a stored or wire format.
/// </summary>
[Collection("xrmd")]
public sealed class OrganizationServiceEdgeTwinTests(XrmdFixture fx) : IAsyncLifetime
{
    private const string TwinDirectory = "org-service-edge-twin";
    private const string Pipe = TestEntities.Pipe;
    private const string PipeParent = TestEntities.PipeParent;
    private const string Cosmos = "new_ed2cosmos", CosmosId = "new_ed2cosmosid";
    private const string Pid = "partitionid", P = "e3b-p";
    private const string SessionToken = "x-ms-session-token";
    private const string InPlaceType = "Xrmd.TestPlugins.InPlaceOptionPlugin";
    private const int PostOperation = 40;
    private const int ChoiceA = 100000000, ChoiceB = 100000001;

    private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");

    /// <summary>A fixed id of this class: <c>00000000-0000-4000-8000-00000e3b{n:D4}</c>.</summary>
    private static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"00000000-0000-4000-8000-00000e3b{n:D4}"));

    /// <summary>The <c>pb_pipe</c> rows (1 to 19), the <c>pb_pipeparent</c> row (20), the elastic rows (30 to 49).</summary>
    private static readonly Guid[] PipeRows = [.. Enumerable.Range(1, 19).Select(Fixed)];

    private static readonly Guid ParentRow = Fixed(20);
    private static readonly Guid[] CosmosRows = [.. Enumerable.Range(30, 20).Select(Fixed)];
    private static readonly Guid UnknownObjectId = Fixed(90), LockRun = Fixed(91);

    private OrganizationService Admin => TestServices.NewOrganizationService(fx.App.Services, fx.AdminObjectId);

    public async Task InitializeAsync()
    {
        await using (var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false))
        {
            await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
            await ElasticMessageProbeTests.EnsureCosmosTableAsync(kit);
        }
        var store = fx.App.Services.GetRequiredService<IMetadataStore>();
        await TestEntities.EnsurePipeAsync(store);
        await TestEntities.EnsurePipeParentAsync(store);
        await CleanAsync();
    }

    public async Task DisposeAsync() => await CleanAsync();

    /// <summary>Removes the steps and the rows of this class's fixed ids.</summary>
    private async Task CleanAsync()
    {
        await PluginTestHelper.ClearAsync(fx);
        await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{Pipe} WHERE pb_name LIKE 'e3b %'");
        await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{PipeParent} WHERE {PipeParent}id = @id", ("@id", ParentRow));
        await TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{Cosmos} WHERE pb_name LIKE 'e3b %'");
        await TestSql.ExecAsync(fx.ConnectionString, "DELETE FROM data.webresource WHERE name = 'e3b_/component.js'");
    }

    private static void AssertTwin(string name, string text) => CoreDump.AssertGolden(name, text, TwinDirectory);

    private static string I(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Text(string? value) => value is null ? "null" : "String " + CoreDump.Quote(value);

    /// <summary>A value with its CLR type name and its invariant text; records, references and collections with their parts.</summary>
    private static string Value(object? value) => value switch
    {
        null => "null",
        string s => Text(s),
        Guid g => "Guid " + g.ToString("D"),
        int i => "Int32 " + I(i),
        long l => "Int64 " + I(l),
        bool b => "Boolean " + (b ? "True" : "False"),
        DateTime => "DateTime {date}",
        Guid[] list => "Guid[] [" + string.Join(", ", list.Select(g => g.ToString("D"))) + "]",
        EntityReference r => $"{r.GetType().Name}({r.LogicalName}) {r.Id:D}",
        Entity e => $"{e.GetType().Name}({e.LogicalName}) {e.Id:D} {{{Attributes(e.Attributes.Select(a => (a.Key, (object?)a.Value)))}}}",
        EntityCollection c =>
            $"{c.GetType().Name}({c.EntityName ?? "null"})[{I(c.Entities.Count)}] [{string.Join(", ", c.Entities.Select(Value))}]",
        OptionSetValue o => $"{o.GetType().Name} {I(o.Value)}",
        Money m => $"{m.GetType().Name} {m.Value.ToString(CultureInfo.InvariantCulture)}",
        ChoiceValue o => $"{o.GetType().Name} {I(o.Value)}",
        RecordReference r => $"{r.GetType().Name}({r.LogicalName}) {r.Id:D}",
        Record r => $"{r.GetType().Name}({r.LogicalName}) {r.Id:D} {{{Attributes(r.Attributes.Select(a => (a.Key, a.Value)))}}}",
        RecordCollection c =>
            $"{c.GetType().Name}({c.EntityName ?? "null"})[{I(c.Records.Count)}] [{string.Join(", ", c.Records.Select(Value))}]",
        _ => value.GetType().Name + " " + CoreDump.Quote(Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""),
    };

    private static string Attributes(IEnumerable<(string Key, object? Value)> attributes) => string.Join(", ", attributes
        .OrderBy(a => a.Key, StringComparer.Ordinal)
        .Select(a => a.Key + ": " + (a.Key == "versionnumber" ? "{rowversion}" : Value(a.Value))));

    /// <summary>The outcome of a failed call: a fault (status, code, message) or another exception (type, message).</summary>
    private static string Failure(Exception ex) => ex switch
    {
        XrmdFaultException fault => string.Create(CultureInfo.InvariantCulture,
            $"fault {fault.HttpStatus} 0x{fault.ErrorCode:X8} {Text(fault.Message)}"),
        _ => $"exception {ex.GetType().FullName} {Text(ex.Message)}",
    };

    /// <summary>The ids of one pin, by role; any other id is numbered in first-seen order over the pin.</summary>
    private sealed class Ids
    {
        private readonly Dictionary<Guid, string> _roles = new();
        private int _next;

        public void Name(Guid id, string role) => _roles[id] = role;

        public string Mask(string text) => GuidPattern.Replace(text, m =>
        {
            var id = Guid.Parse(m.Value);
            if (id == Guid.Empty) return "{empty}";
            if (!_roles.TryGetValue(id, out var role)) _roles[id] = role = "{id" + I(++_next) + "}";
            return role;
        });
    }

    /// <summary>The results of an answer, one line each, by key; a session token masked.</summary>
    private static void Results(StringBuilder text, Ids ids, IEnumerable<KeyValuePair<string, object?>> results)
    {
        var lines = results.OrderBy(r => r.Key, StringComparer.Ordinal)
            .Select(r => "result " + r.Key + ": " + (r.Key == SessionToken ? "{token}" : Value(r.Value))).ToList();
        if (lines.Count == 0) text.Append("    results: none\n");
        foreach (var line in lines) text.Append("    ").Append(ids.Mask(line)).Append('\n');
    }

    /// <summary>
    /// An SDK answer: its CLR type, its <c>ResponseName</c> and its results; for an <see cref="Entity"/> or an
    /// <see cref="EntityCollection"/> result, whether it is an instance the caller passed (<paramref name="passed"/>).
    /// </summary>
    private static void Answer(StringBuilder text, Ids ids, string via, object? answer, params object?[] passed)
    {
        switch (answer)
        {
            case OrganizationResponse response:
                text.Append("  ").Append(via).Append(": ok ").Append(response.GetType().FullName).Append(' ')
                    .Append(Text(response.ResponseName)).Append('\n');
                Results(text, ids, response.Results.Select(r => new KeyValuePair<string, object?>(r.Key, r.Value)));
                foreach (var result in response.Results.OrderBy(r => r.Key, StringComparer.Ordinal))
                    if (result.Value is Entity or EntityCollection)
                        text.Append("    instance ").Append(result.Key).Append(": ").Append(Instance(result.Value, passed)).Append('\n');
                break;
            case Entity or EntityCollection:
                text.Append("  ").Append(via).Append(": ok ").Append(ids.Mask(Value(answer))).Append('\n');
                text.Append("    instance: ").Append(Instance(answer, passed)).Append('\n');
                break;
            case null:
                text.Append("  ").Append(via).Append(": ok void\n");
                break;
            default:
                text.Append("  ").Append(via).Append(": ok ").Append(ids.Mask(Value(answer))).Append('\n');
                break;
        }
    }

    private static string Instance(object answer, object?[] passed) =>
        passed.Any(p => ReferenceEquals(p, answer)) ? "the caller's" : "new";

    /// <summary>Runs <paramref name="call"/> and prints its answer or its failure.</summary>
    private static async Task CaseAsync(StringBuilder text, Ids ids, string via, Func<Task<object?>> call, params object?[] passed)
    {
        try
        {
            Answer(text, ids, via, await call(), passed);
        }
        catch (Exception ex)
        {
            text.Append("  ").Append(via).Append(": ").Append(ids.Mask(Failure(ex))).Append('\n');
        }
    }

    /// <summary>The caller's entity after the call: its id and its attributes.</summary>
    private static void After(StringBuilder text, Ids ids, string name, Entity entity) =>
        text.Append("    caller's ").Append(name).Append(" after: ").Append(ids.Mask(Value(entity))).Append('\n');

    /// <summary>The stored <c>pb_pipe</c> rows of this class (name, count, parent), ordered by their masked text.</summary>
    private async Task StoredPipesAsync(StringBuilder text, Ids ids)
    {
        var lines = new List<string>();
        foreach (var r in await TestSql.RowsAsync(fx.ConnectionString,
                     $"SELECT {Pipe}id, pb_name, pb_count, pb_parentid FROM data.{Pipe} WHERE pb_name LIKE 'e3b %'"))
            lines.Add(ids.Mask($"stored {Pipe}: id {Value(r[0])}, pb_name {Value(r[1] as string)}, pb_count {Number(r[2])}, " +
                               $"pb_parentid {(r[3] is null or DBNull ? "null" : Value(r[3]))}"));
        lines.Sort(StringComparer.Ordinal);
        if (lines.Count == 0) text.Append("  stored: none\n");
        foreach (var line in lines) text.Append("  ").Append(line).Append('\n');
    }

    /// <summary>The stored elastic rows of this class (name, choice), ordered by their masked text.</summary>
    private async Task StoredCosmosAsync(StringBuilder text, Ids ids)
    {
        var lines = new List<string>();
        foreach (var r in await TestSql.RowsAsync(fx.ConnectionString,
                     $"SELECT {CosmosId}, pb_name, new_choice FROM data.{Cosmos} WHERE pb_name LIKE 'e3b %'"))
            lines.Add(ids.Mask($"stored {Cosmos}: id {Value(r[0])}, pb_name {Value(r[1] as string)}, new_choice {Number(r[2])}"));
        lines.Sort(StringComparer.Ordinal);
        if (lines.Count == 0) text.Append("  stored: none\n");
        foreach (var line in lines) text.Append("  ").Append(line).Append('\n');
    }

    private static string Number(object? value) =>
        value is null or DBNull ? "null" : "Int32 " + I(Convert.ToInt64(value, CultureInfo.InvariantCulture));

    /// <summary>
    /// Runs <paramref name="call"/> on the host's <see cref="IOrganizationService"/> of a request scope whose caller is the
    /// administrator (the HTTP context of the scope carries its <c>oid</c> claim).
    /// </summary>
    private async Task SyncAsync(Func<IOrganizationService, Task> call)
    {
        var accessor = fx.App.Services.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", fx.AdminObjectId.ToString())], "test")),
        };
        try
        {
            await using var scope = fx.App.Services.CreateAsyncScope();
            await call(scope.ServiceProvider.GetRequiredService<IOrganizationService>());
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    /// <summary>
    /// The administrator's organization service in a change set, with <paramref name="migrationLock"/> when given (set on an instance
    /// of its own, so the shared organization is never locked).
    /// </summary>
    private (OrganizationService Service, ChangeSet ChangeSet) InChangeSet(IMigrationLock? migrationLock)
    {
        if (migrationLock is null) return TestServices.NewOrganizationServiceInChangeSet(fx.App.Services, fx.AdminObjectId);
        var sp = fx.App.Services;
        var (ops, executor) = TestServices.NewCore(sp);
        var factory = sp.GetRequiredService<IDbConnectionFactory>();
        var importer = TestServices.NewImporter(sp, ops, executor);
        var changeSet = new ChangeSet(factory, executor);
        return (new OrganizationService(factory,
            new CallerResolver(factory, new TestServices.StubUser(fx.AdminObjectId), sp.GetRequiredService<SecurityCache>()), ops, executor,
            sp.GetRequiredService<MetadataOperations>(), importer, TestServices.NewExporter(sp),
            sp.GetRequiredService<AuditMessages>(), sp.GetRequiredService<FieldSecurity>(), sp.GetRequiredService<AutoNumberMessages>(),
            TestServices.NewUninstaller(sp, ops, importer), TestServices.NewPromoter(sp, ops, importer),
            sp.GetRequiredService<AccessMessages>(), changeSet, migrationLock), changeSet);
    }

    private Ids NewIds()
    {
        var ids = new Ids();
        for (var i = 0; i < PipeRows.Length; i++) ids.Name(PipeRows[i], "{pipe" + I(i + 1) + "}");
        for (var i = 0; i < CosmosRows.Length; i++) ids.Name(CosmosRows[i], "{elastic" + I(i + 1) + "}");
        ids.Name(ParentRow, "{parent}");
        ids.Name(LockRun, "{lockrun}");
        ids.Name(UnknownObjectId, "{unknownuser}");
        ids.Name(Fixed(80), "{component}");
        return ids;
    }

    private static QueryExpression PipeQuery()
    {
        var query = new QueryExpression(Pipe) { ColumnSet = new ColumnSet("pb_name", "pb_count") };
        query.Criteria.AddCondition("pb_name", ConditionOperator.Like, "e3b %");
        query.AddOrder("pb_name", OrderType.Ascending);
        return query;
    }

    // ==== (a) the SDK members =========================================================================================================

    [Fact]
    public async Task Sdk_members_are_todays()
    {
        var ids = NewIds();
        var text = new StringBuilder();
        var admin = Admin;
        var adminUser = (await TestServices.CallerAsync(fx.App.Services, fx.AdminObjectId)).UserId;
        ids.Name(adminUser, "{admin}");
        Guid Row(int n) => PipeRows[n - 1];

        // ---- each async member once ----
        text.Append("=== CreateAsync(Entity)\n");
        var created = new Entity(Pipe, Row(1)) { ["pb_name"] = "e3b one", ["pb_count"] = 1 };
        await CaseAsync(text, ids, "async", async () => await admin.CreateAsync(created));
        After(text, ids, "entity", created);

        text.Append("=== CreateAsync(Entity, null)\n");
        var createdBare = new Entity(Pipe, Row(2)) { ["pb_name"] = "e3b two" };
        await CaseAsync(text, ids, "async", async () => await admin.CreateAsync(createdBare, null));
        After(text, ids, "entity", createdBare);

        text.Append("=== CreateAsync(Entity, an unknown SolutionUniqueName)\n");
        var createdInUnknown = new Entity(Pipe, Row(3)) { ["pb_name"] = "e3b three" };
        await CaseAsync(text, ids, "async", async () => await admin.CreateAsync(createdInUnknown, "e3bnosuchsolution"));
        After(text, ids, "entity", createdInUnknown);

        text.Append("=== CreateAsync(Entity, an unknown SolutionUniqueName), a web resource\n");
        var component = new Entity("webresource", Fixed(80))
        {
            ["name"] = "e3b_/component.js", ["displayname"] = "e3b component", ["webresourcetype"] = new OptionSetValue(3),
            ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("// e3b")),
        };
        await CaseAsync(text, ids, "async", async () => await admin.CreateAsync(component, "e3bnosuchsolution"));
        text.Append("  stored webresource: ").Append(I(Convert.ToInt64(await TestSql.ScalarAsync(fx.ConnectionString,
            "SELECT COUNT(*) FROM data.webresource WHERE name = 'e3b_/component.js'"), CultureInfo.InvariantCulture))).Append('\n');

        text.Append("=== RetrieveAsync\n");
        var columns = new ColumnSet("pb_name", "pb_count");
        await CaseAsync(text, ids, "async", async () => await admin.RetrieveAsync(Pipe, Row(1), columns), created, columns);

        text.Append("=== UpdateAsync\n");
        var updated = new Entity(Pipe, Row(1)) { ["pb_count"] = 5 };
        await CaseAsync(text, ids, "async", async () => { await admin.UpdateAsync(updated); return null; });
        After(text, ids, "entity", updated);

        text.Append("=== RetrieveMultipleAsync(QueryBase)\n");
        var query = PipeQuery();
        await CaseAsync(text, ids, "async", async () => await admin.RetrieveMultipleAsync(query));

        text.Append("=== RetrieveMultipleAsync(QueryModel)\n");
        await CaseAsync(text, ids, "async", async () =>
        {
            var root = new EntityNode { EntityName = Pipe };
            root.Columns.Add(new ColumnNode("pb_name"));
            root.Filter.Conditions.Add(new ConditionNode(null, Pipe + "id", Xrmd.Model.Query.FilterOperator.Equal, [Row(1)]));
            return await admin.RetrieveMultipleAsync(new QueryModel { Root = root });
        });

        text.Append("=== UpsertAsync(Entity, false), a new row\n");
        var upsertNew = new Entity(Pipe, Row(4)) { ["pb_name"] = "e3b four" };
        await CaseAsync(text, ids, "async", async () => await admin.UpsertAsync(upsertNew, false));
        After(text, ids, "entity", upsertNew);

        text.Append("=== UpsertAsync(Entity, false, true), an existing row\n");
        var upsertExisting = new Entity(Pipe, Row(4)) { ["pb_name"] = "e3b four upserted" };
        await CaseAsync(text, ids, "async", async () => await admin.UpsertAsync(upsertExisting, false, true));
        After(text, ids, "entity", upsertExisting);

        text.Append("=== DeleteAsync\n");
        await CaseAsync(text, ids, "async", async () => { await admin.DeleteAsync(Pipe, Row(4)); return null; });
        await StoredPipesAsync(text, ids);

        // ---- ExecuteAsync, one request per dispatch branch ----
        text.Append("=== ExecuteAsync Create with SuppressDuplicateDetection\n");
        var createTarget = new Entity(Pipe, Row(5)) { ["pb_name"] = "e3b five" };
        await CaseAsync(text, ids, "async", async () => await admin.ExecuteAsync(new CreateRequest
        {
            Target = createTarget, ["SuppressDuplicateDetection"] = true,
        }));
        After(text, ids, "Target", createTarget);

        text.Append("=== ExecuteAsync Retrieve\n");
        var retrieveColumns = new ColumnSet("pb_name");
        await CaseAsync(text, ids, "async", async () => await admin.ExecuteAsync(new RetrieveRequest
        {
            Target = new EntityReference(Pipe, Row(5)), ColumnSet = retrieveColumns,
        }), createTarget, retrieveColumns);

        text.Append("=== ExecuteAsync Update\n");
        var updateTarget = new Entity(Pipe, Row(5)) { ["pb_count"] = 7 };
        await CaseAsync(text, ids, "async", async () => await admin.ExecuteAsync(new UpdateRequest { Target = updateTarget }));
        After(text, ids, "Target", updateTarget);

        text.Append("=== ExecuteAsync Upsert, a new row\n");
        var upsertTarget = new Entity(Pipe, Row(6)) { ["pb_name"] = "e3b six" };
        await CaseAsync(text, ids, "async", async () => await admin.ExecuteAsync(new UpsertRequest { Target = upsertTarget }));
        After(text, ids, "Target", upsertTarget);

        text.Append("=== ExecuteAsync Upsert, an existing row\n");
        var upsertAgain = new Entity(Pipe, Row(6)) { ["pb_name"] = "e3b six upserted" };
        await CaseAsync(text, ids, "async", async () => await admin.ExecuteAsync(new UpsertRequest { Target = upsertAgain }));
        After(text, ids, "Target", upsertAgain);

        text.Append("=== ExecuteAsync CreateMultiple on pb_pipe\n");
        var targets = new EntityCollection([
            new Entity(Pipe, Row(7)) { ["pb_name"] = "e3b seven" }, new Entity(Pipe, Row(8)) { ["pb_name"] = "e3b eight" },
        ]) { EntityName = Pipe };
        await CaseAsync(text, ids, "async", async () => await admin.ExecuteAsync(new CreateMultipleRequest { Targets = targets }));

        text.Append("=== ExecuteAsync RetrieveMultiple\n");
        var multipleQuery = PipeQuery();
        await CaseAsync(text, ids, "async", async () => await admin.ExecuteAsync(new RetrieveMultipleRequest { Query = multipleQuery }));

        text.Append("=== ExecuteAsync CloneAsPatch\n");
        await CaseAsync(text, ids, "async", async () => await admin.ExecuteAsync(new OrganizationRequest("CloneAsPatch")
        {
            ["ParentSolutionUniqueName"] = "e3bnosuchsolution", ["DisplayName"] = "e3b patch", ["VersionNumber"] = "1.0.0.1",
        }));

        text.Append("=== ExecuteAsync xrmverse_RetrieveActivityRollup\n");
        await CaseAsync(text, ids, "async", async () => await admin.ExecuteAsync(new OrganizationRequest("xrmverse_RetrieveActivityRollup")
        {
            ["Target"] = new EntityReference("account", Fixed(99)),
        }));

        text.Append("=== ExecuteAsync Assign\n");
        await CaseAsync(text, ids, "async", async () => await admin.ExecuteAsync(new AssignRequest
        {
            Target = new EntityReference(Pipe, Row(5)), Assignee = new EntityReference("systemuser", adminUser),
        }));

        text.Append("=== ExecuteAsync Delete\n");
        await CaseAsync(text, ids, "async", async () =>
            await admin.ExecuteAsync(new DeleteRequest { Target = new EntityReference(Pipe, Row(6)) }));
        await StoredPipesAsync(text, ids);

        // ---- the faults of a null or malformed request, and of a caller with no systemuser ----
        text.Append("=== ExecuteAsync(null)\n");
        await CaseAsync(text, ids, "async", async () => await admin.ExecuteAsync((OrganizationRequest)null!));

        text.Append("=== CreateAsync(null)\n");
        await CaseAsync(text, ids, "async", async () => await admin.CreateAsync(null!));

        text.Append("=== ExecuteAsync Create without Target\n");
        await CaseAsync(text, ids, "async", async () => await admin.ExecuteAsync(new OrganizationRequest("Create")));

        text.Append("=== ExecuteAsync Retrieve with a Target of another type\n");
        await CaseAsync(text, ids, "async", async () => await admin.ExecuteAsync(new OrganizationRequest("Retrieve")
        {
            ["Target"] = new Entity(Pipe, Row(1)), ["ColumnSet"] = new ColumnSet("pb_name"),
        }));

        var unknown = TestServices.NewOrganizationService(fx.App.Services, UnknownObjectId);
        text.Append("=== ExecuteAsync WhoAmI of a caller with no systemuser\n");
        await CaseAsync(text, ids, "async", async () => await unknown.ExecuteAsync(new WhoAmIRequest()));

        text.Append("=== ExecuteAsync Create of a caller with no systemuser\n");
        await CaseAsync(text, ids, "async", async () => await unknown.ExecuteAsync(new CreateRequest
        {
            Target = new Entity(Pipe, Row(9)) { ["pb_name"] = "e3b nine" },
        }));

        // ---- requests to which several faults apply ----
        foreach (var locked in new[] { false, true })
        {
            MigrationLock? migrationLock = null;
            if (locked)
            {
                migrationLock = new MigrationLock();
                migrationLock.Set(LockRun);
            }
            var (service, changeSet) = InChangeSet(migrationLock);
            await using (changeSet)
            {
                await changeSet.BeginAsync(default);
                var where = locked ? "in a change set, under the migration lock" : "in a change set";
                text.Append("=== ").Append(where).Append(": Create of the elastic table\n");
                await CaseAsync(text, ids, "async", async () => await service.ExecuteAsync(new CreateRequest
                {
                    Target = new Entity(Cosmos, CosmosRows[0]) { ["pb_name"] = "e3b change set", [Pid] = P },
                }));
                text.Append("=== ").Append(where).Append(": Create without Target\n");
                await CaseAsync(text, ids, "async", async () => await service.ExecuteAsync(new OrganizationRequest("Create")));
                text.Append("=== ").Append(where).Append(": CreateMultiple without Targets\n");
                await CaseAsync(text, ids, "async", async () => await service.ExecuteAsync(new OrganizationRequest("CreateMultiple")));
                text.Append("=== ").Append(where).Append(": ImportSolution without parameters\n");
                await CaseAsync(text, ids, "async", async () => await service.ExecuteAsync(new OrganizationRequest("ImportSolution")));
                text.Append("=== ").Append(where).Append(": Retrieve with a Target of another type\n");
                await CaseAsync(text, ids, "async", async () => await service.ExecuteAsync(new OrganizationRequest("Retrieve")
                {
                    ["Target"] = new Entity(Pipe, Row(1)), ["ColumnSet"] = new ColumnSet("pb_name"),
                }));
                text.Append("=== ").Append(where).Append(": CreateAsync(null)\n");
                await CaseAsync(text, ids, "async", async () => await service.CreateAsync(null!));
            }
        }
        await StoredCosmosAsync(text, ids);

        // ---- the sync members of the request scope's service ----
        await admin.CreateAsync(new Entity(PipeParent, ParentRow) { ["pb_name"] = "e3b parent" });
        await SyncAsync(async sync =>
        {
            text.Append("=== sync Create\n");
            var syncCreated = new Entity(Pipe, Row(10)) { ["pb_name"] = "e3b ten" };
            await CaseAsync(text, ids, "sync", () => Task.FromResult<object?>(sync.Create(syncCreated)));
            After(text, ids, "entity", syncCreated);

            text.Append("=== sync Retrieve\n");
            var syncColumns = new ColumnSet("pb_name");
            await CaseAsync(text, ids, "sync", () => Task.FromResult<object?>(sync.Retrieve(Pipe, Row(10), syncColumns)), syncCreated,
                syncColumns);

            text.Append("=== sync Update\n");
            var syncUpdated = new Entity(Pipe, Row(10)) { ["pb_count"] = 10 };
            await CaseAsync(text, ids, "sync", () => { sync.Update(syncUpdated); return Task.FromResult<object?>(null); });
            After(text, ids, "entity", syncUpdated);

            text.Append("=== sync RetrieveMultiple\n");
            await CaseAsync(text, ids, "sync", () => Task.FromResult<object?>(sync.RetrieveMultiple(PipeQuery())));

            text.Append("=== sync Execute\n");
            await CaseAsync(text, ids, "sync", () => Task.FromResult<object?>(sync.Execute(new UpdateRequest
            {
                Target = new Entity(Pipe, Row(10)) { ["pb_name"] = "e3b ten executed" },
            })));

            text.Append("=== sync Associate\n");
            await CaseAsync(text, ids, "sync", () =>
            {
                sync.Associate(PipeParent, ParentRow, new Relationship(TestEntities.PipeParentRelationship),
                    [new EntityReference(Pipe, Row(10))]);
                return Task.FromResult<object?>(null);
            });
            await StoredPipesAsync(text, ids);

            text.Append("=== sync Disassociate\n");
            await CaseAsync(text, ids, "sync", () =>
            {
                sync.Disassociate(PipeParent, ParentRow, new Relationship(TestEntities.PipeParentRelationship),
                    [new EntityReference(Pipe, Row(10))]);
                return Task.FromResult<object?>(null);
            });
            await StoredPipesAsync(text, ids);

            text.Append("=== sync Associate with an unknown relationship\n");
            await CaseAsync(text, ids, "sync", () =>
            {
                sync.Associate(PipeParent, ParentRow, new Relationship("e3b_nosuch"), [new EntityReference(Pipe, Row(10))]);
                return Task.FromResult<object?>(null);
            });

            text.Append("=== sync Delete\n");
            await CaseAsync(text, ids, "sync", () => { sync.Delete(Pipe, Row(10)); return Task.FromResult<object?>(null); });
        });
        await StoredPipesAsync(text, ids);

        AssertTwin("sdk-members.txt", text.ToString());
    }

    // ==== (b) the door's answers ======================================================================================================

    /// <summary>A model answer: its name, whether the request's mirror holds it unread (<c>n/a</c> without a mirror), its results.</summary>
    private static void DoorAnswer(StringBuilder text, Ids ids, ModelRequest request, ModelResponse response)
    {
        var mirror = SdkMirror.For(request);
        text.Append("  door: ok ").Append(Text(response.Name)).Append(" unread: ")
            .Append(mirror is null ? "n/a" : mirror.IsUnread(response) ? "true" : "false").Append('\n');
        Results(text, ids, response.Results);
    }

    private static async Task DoorCaseAsync(StringBuilder text, Ids ids, OrganizationService door, ModelRequest request)
    {
        try
        {
            DoorAnswer(text, ids, request, await door.ExecuteAsync(request));
        }
        catch (Exception ex)
        {
            text.Append("  door: ").Append(ids.Mask(Failure(ex))).Append('\n');
        }
    }

    /// <summary>Each target's <c>new_choice</c> after the call, and whether targets 1 and 2 still hold one instance.</summary>
    private static void Targets(StringBuilder text, Ids ids, RecordCollection targets)
    {
        for (var i = 0; i < targets.Records.Count; i++)
            text.Append("    target ").Append(I(i + 1)).Append(": ")
                .Append(ids.Mask(Value(targets.Records[i].Attributes.TryGetValue("new_choice", out var choice) ? choice : "absent")))
                .Append('\n');
        text.Append("    targets 1 and 2 share one new_choice: ")
            .Append(ReferenceEquals(targets.Records[0]["new_choice"], targets.Records[1]["new_choice"]) ? "True" : "False").Append('\n');
    }

    /// <summary>A bulk request on the elastic table whose first two targets hold one <see cref="ChoiceValue"/> instance.</summary>
    private static (ModelRequest Request, RecordCollection Targets) SharedBulk(string message, params (Guid Id, string? Name)[] rows)
    {
        var shared = new ChoiceValue(ChoiceA);
        var targets = new RecordCollection { EntityName = Cosmos };
        foreach (var (id, name) in rows)
        {
            var choice = targets.Records.Count < 2 ? shared : new ChoiceValue(ChoiceA);
            var target = new Record(Cosmos, id) { [Pid] = P, ["new_choice"] = choice };
            if (name is not null) target["pb_name"] = name;
            targets.Records.Add(target);
        }
        return (new ModelRequest { Name = message, Parameters = { [BulkTargets.TargetsParameter] = targets } }, targets);
    }

    [Fact]
    public async Task Door_answers_are_todays()
    {
        var ids = NewIds();
        var text = new StringBuilder();
        var door = Admin;
        Guid Row(int n) => PipeRows[n - 1];
        Guid Elastic(int n) => CosmosRows[n - 1];

        text.Append("=== Upsert of a new row\n");
        var created = new Record(Pipe, Row(11)) { ["pb_name"] = "e3b eleven" };
        var upsertNew = new ModelRequest { Name = "Upsert", Parameters = { ["Target"] = created } };
        await DoorCaseAsync(text, ids, door, upsertNew);
        text.Append("    caller's Target after: ").Append(ids.Mask(Value(created))).Append('\n');

        text.Append("=== Upsert of an existing row\n");
        var existing = new Record(Pipe, Row(11)) { ["pb_name"] = "e3b eleven upserted" };
        var upsertExisting = new ModelRequest { Name = "Upsert", Parameters = { ["Target"] = existing } };
        await DoorCaseAsync(text, ids, door, upsertExisting);
        text.Append("    caller's Target after: ").Append(ids.Mask(Value(existing))).Append('\n');
        await StoredPipesAsync(text, ids);

        var assembly = await PluginTestHelper.EnsureAssemblyAsync(door, PluginTestHelper.TestPluginBytes);
        var inPlace = await PluginTestHelper.RegisterTypeAsync(door, assembly, InPlaceType);
        await PluginTestHelper.RegisterStepAsync(door, inPlace, "Create", Cosmos, PostOperation,
            config: $"new_choice={I(ChoiceB)}|pb_name=e3b elastic 1");
        await PluginTestHelper.RegisterStepAsync(door, inPlace, "Update", Cosmos, PostOperation,
            config: $"new_choice={I(ChoiceB)}|pb_name=e3b elastic 4 updated");

        text.Append("=== CreateMultiple on the elastic table, targets 1 and 2 sharing one value, InPlaceOptionPlugin at 40 on target 1\n");
        var (createMultiple, createTargets) = SharedBulk(BulkTargets.CreateMultiple,
            (Elastic(1), "e3b elastic 1"), (Elastic(2), "e3b elastic 2"), (Elastic(3), "e3b elastic 3"));
        await DoorCaseAsync(text, ids, door, createMultiple);
        Targets(text, ids, createTargets);
        await StoredCosmosAsync(text, ids);

        foreach (var n in new[] { 4, 5, 6 })
            await Admin.CreateAsync(new Entity(Cosmos, Elastic(n))
            {
                ["pb_name"] = "e3b elastic " + I(n), [Pid] = P, ["new_choice"] = new OptionSetValue(ChoiceA),
            });

        text.Append("=== UpdateMultiple on the elastic table, targets 1 and 2 sharing one value, InPlaceOptionPlugin at 40 on target 1\n");
        var (updateMultiple, updateTargets) = SharedBulk(BulkTargets.UpdateMultiple,
            (Elastic(4), "e3b elastic 4 updated"), (Elastic(5), "e3b elastic 5 updated"), (Elastic(6), "e3b elastic 6 updated"));
        await DoorCaseAsync(text, ids, door, updateMultiple);
        Targets(text, ids, updateTargets);
        await StoredCosmosAsync(text, ids);

        text.Append("=== UpdateMultiple on the elastic table, the third target a missing row\n");
        var (failing, failingTargets) = SharedBulk(BulkTargets.UpdateMultiple,
            (Elastic(4), "e3b elastic 4 updated"), (Elastic(5), "e3b elastic 5 again"), (Elastic(7), "e3b elastic 7 missing"));
        await DoorCaseAsync(text, ids, door, failing);
        Targets(text, ids, failingTargets);
        await StoredCosmosAsync(text, ids);

        text.Append("=== DeleteMultiple on the elastic table\n");
        var deleteMultiple = new OrganizationRequest(BulkTargets.DeleteMultiple)
        {
            [BulkTargets.TargetsParameter] = new EntityReferenceCollection([
                new EntityReference(Cosmos, new KeyAttributeCollection { { CosmosId, Elastic(5) }, { Pid, P } }) { Id = Elastic(5) },
                new EntityReference(Cosmos, new KeyAttributeCollection { { CosmosId, Elastic(6) }, { Pid, P } }) { Id = Elastic(6) },
            ]),
        }.ToModel();
        await DoorCaseAsync(text, ids, door, deleteMultiple);
        await StoredCosmosAsync(text, ids);

        text.Append("=== RetrieveRecordsAsync twice with one RecordQuery\n");
        var recordQuery = new RecordQuery
        {
            EntityName = Pipe, Columns = new Xrmd.Model.Records.ColumnSelection { Columns = ["pb_name"] },
        };
        recordQuery.Orders.Add(new Xrmd.Model.Query.QueryOrder { AttributeName = "pb_name" });
        recordQuery.Criteria!.Conditions.Add(new Xrmd.Model.Query.QueryCondition
        {
            AttributeName = "pb_name", Operator = Xrmd.Model.Query.FilterOperator.Like, Values = ["e3b %"],
        });
        for (var run = 1; run <= 2; run++)
            try
            {
                var page = await door.RetrieveRecordsAsync(recordQuery);
                text.Append("  door run ").Append(I(run)).Append(": ok ").Append(ids.Mask(Value(page))).Append('\n');
            }
            catch (Exception ex)
            {
                text.Append("  door run ").Append(I(run)).Append(": ").Append(ids.Mask(Failure(ex))).Append('\n');
            }

        AssertTwin("door.txt", text.ToString());
    }
}
