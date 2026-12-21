using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Security;
using Xrmd.Solution;
using Xrmd.Workflows;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c5b1: the probes of four Web API operations of <see cref="Xrmd.WebApi.ActionController"/> (<c>POST PublishXml</c>,
/// <c>PublishAllXml</c>, <c>AddSolutionComponent</c>, <c>RemoveSolutionComponent</c>) and of the same messages through the organization
/// service's SDK member and <see cref="MetadataOperations"/>, written on the code before those routes send their requests through the
/// organization service's model door; the later work keeps them green with the goldens unchanged (S.2f6c5b1, Decision 8). Each probe
/// writes, per case, the request (method, path, the headers that matter) and the answer (status, the headers the route sets, the body),
/// then what the case reads behind it (the <c>solutioncomponent</c> rows of the probe's components), to its own file under
/// <c>tests/fixtures/webapi-component-golden/</c> (<see cref="CoreDump.AssertGolden"/>: written once, never rewritten). Every test runs on
/// the shared organization with a table of its own (<c>new_f6c5bcomp</c>, made once if missing and kept); every solution, web resource,
/// process, user and role a probe makes has a fixed id, its global choice a fixed name, and each is removed by that id or name.
/// </summary>
[Collection("xrmd")]
public sealed class WebApiComponentProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "webapi-component-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Ns = "Microsoft.Dynamics.CRM";
    private const string Json = "application/json";
    private const string Ieee754 = "application/json; IEEE754Compatible=true";

    /// <summary>The four messages, in the order of the plan.</summary>
    internal static readonly string[] Messages = ["PublishXml", "PublishAllXml", "AddSolutionComponent", "RemoveSolutionComponent"];

    /// <summary>
    /// The probe's table (user-owned): <c>new_name</c> (primary name), a text column, a whole number column and a lookup to itself (the
    /// relationship <see cref="Parent"/>, the probe's own relationship: the table's system relationships have no <c>MetadataId</c>).
    /// </summary>
    internal const string Table = "new_f6c5bcomp", Text = "new_text", Whole = "new_whole", ParentId = "new_parentid", Parent = "new_f6c5bcomp_parent";

    /// <summary>The probe's global choice, made per test and removed by name.</summary>
    internal const string Choice = "new_f6c5bchoice";

    /// <summary>The probe's web resource, made per test with a fixed id.</summary>
    internal const string WebResourceName = "new_f6c5b.js";

    /// <summary>The probe's solutions: two unmanaged ones and one marked managed in SQL (no import).</summary>
    internal const string Solution = "f6c5bsolution", Other = "f6c5bother", Managed = "f6c5bmanaged";

    /// <summary>The component types of the cases (<see cref="ComponentType"/>; 3 is the alias that <c>Normalize</c> maps to 10).</summary>
    private const int TableType = ComponentType.Entity, ColumnType = ComponentType.Attribute, ChoiceType = ComponentType.OptionSet,
        WebResource = ComponentType.WebResource, ProcessType = ComponentType.Workflow, Relationship = ComponentType.Relationship,
        EntityRelationship = ComponentType.EntityRelationship, Unsupported = 300;

    private static readonly SemaphoreSlim TableLock = new(1, 1);

    // ==== ids =======================================================================================================================

    /// <summary>A fixed id: <c>d0d0d0d0-0000-4000-8000-000f6c5b{n:D4}</c> (answers and rows 0 to 999, faults 1000 to 2999).</summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-000f6c5b{n:D4}"));

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    private static string InList(IEnumerable<Guid> ids)
    {
        var list = ids.Select(i => "'" + i.ToString("D") + "'").ToList();
        return list.Count == 0 ? "NULL" : string.Join(", ", list);
    }

    // ==== the table =================================================================================================================

    /// <summary><see cref="Table"/> (user-owned, primary name <c>new_name</c>) with <see cref="Text"/> and <see cref="Whole"/>; made once if missing and kept.</summary>
    internal static async Task EnsureTableAsync(CoreScenarioKit kit)
    {
        await TableLock.WaitAsync();
        try
        {
            var admin = kit.Admin;
            if (kit.Store.GetTable(Table) is null)
            {
                var entity = TestHelpers.Entity(Table, Table, "F6c5b component");
                entity.OwnershipType = OwnershipTypes.UserOwned;
                await admin.ExecuteAsync(new CreateEntityRequest
                {
                    Entity = entity,
                    PrimaryAttribute = new StringAttributeMetadata
                    {
                        LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = TestHelpers.Label("Name"),
                        RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                    },
                });
            }
            bool Has(string column) => kit.Store.GetTable(Table)?.Attributes?.Any(a => a.LogicalName == column) == true;
            if (!Has(Text))
                await admin.ExecuteAsync(new CreateAttributeRequest
                {
                    EntityName = Table,
                    Attribute = new StringAttributeMetadata
                    {
                        LogicalName = Text, SchemaName = "new_Text", MaxLength = 100, DisplayName = TestHelpers.Label("Text"),
                        RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                    },
                });
            if (!Has(Whole))
                await admin.ExecuteAsync(new CreateAttributeRequest
                {
                    EntityName = Table,
                    Attribute = new IntegerAttributeMetadata
                    {
                        LogicalName = Whole, SchemaName = "new_Whole", DisplayName = TestHelpers.Label("Whole"), MinValue = -100000, MaxValue = 100000,
                    },
                });
            if (!Has(ParentId))
                await admin.ExecuteAsync(new CreateOneToManyRequest
                {
                    OneToManyRelationship = new OneToManyRelationshipMetadata { SchemaName = Parent, ReferencedEntity = Table, ReferencingEntity = Table },
                    Lookup = new LookupAttributeMetadata { LogicalName = ParentId, SchemaName = "new_ParentId", DisplayName = TestHelpers.Label("Parent") },
                });
        }
        finally
        {
            TableLock.Release();
        }
    }

    /// <summary>The kit on the shared organization with the table made and the kit's ids named.</summary>
    internal static async Task<CoreScenarioKit> StartAsync(XrmdFixture fx)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTableAsync(kit);
        kit.Name(NonMember, "non-member object id");
        var tenant = fx.App.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Auth:TenantId"];
        if (Guid.TryParse(tenant, out var tenantId)) kit.Name(tenantId, "tenant");
        kit.Name(Xrmd.Metadata.SystemSeed.DefaultSolutionId, "Default");
        return kit;
    }

    /// <summary>The privileges of the member with the privileges: write on <c>solution</c> and publish.</summary>
    internal static (string, DepthMask)[] MemberPrivileges => [("prvWriteSolution", DepthMask.Global), (PrivilegeNames.PublishCustomization, DepthMask.Global)];

    /// <summary>The privilege of the member without them: read on <c>solution</c> only.</summary>
    internal static (string, DepthMask)[] ReaderPrivileges => [("prvReadSolution", DepthMask.Global)];

    // ==== the world of a test =======================================================================================================

    /// <summary>
    /// The fixed ids of one test, from <paramref name="first"/> to <paramref name="last"/> (a test that runs past the end of its range
    /// fails), each named by role when it is taken; the probe's components and solutions, and the principals the cleanup removes by id.
    /// </summary>
    internal sealed class World(CoreScenarioKit kit, int first, int last)
    {
        private readonly int _first = first;
        private int _next = first;

        public List<Guid> Users { get; } = [];
        public List<Guid> Roles { get; } = [];

        /// <summary>The probe's components by object id, with their role (the order of a rows dump).</summary>
        public Dictionary<Guid, string> Objects { get; } = [];

        /// <summary>The probe's solutions by id, with their unique name.</summary>
        public Dictionary<Guid, string> Solutions { get; } = [];

        public Guid TableId { get; private set; }
        public Guid TextId { get; private set; }
        public Guid ChoiceId { get; private set; }
        public Guid WebResourceId { get; private set; }
        public Guid ProcessId { get; private set; }
        public Guid ActivationId { get; private set; }
        public Guid RelationshipId { get; private set; }
        public Guid UnknownId { get; private set; }

        public Guid Take(string role)
        {
            if (_next > last)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Fixed id {_next} is past the end of the test's range ({last})."));
            var id = Fixed(_next++);
            kit.Name(id, role);
            return id;
        }

        private void Object(Guid id, string role)
        {
            Objects[id] = role;
            kit.Name(id, role);
        }

        /// <summary>
        /// The probe's components: the table, its columns and one of its relationships (named by role), the global choice, the web resource,
        /// a process definition and an activation of it; and the three solutions (the third marked managed in SQL).
        /// </summary>
        public async Task ArrangeAsync()
        {
            var table = kit.Store.GetTable(Table)!;
            TableId = table.MetadataId!.Value;
            Object(TableId, "table");
            foreach (var column in table.Attributes!.OrderBy(a => a.LogicalName, StringComparer.Ordinal))
                Object(column.MetadataId!.Value, "column " + column.LogicalName);
            TextId = table.Attributes!.First(a => a.LogicalName == Text).MetadataId!.Value;
            RelationshipId = kit.Store.GetOneToManyDefinitions().First(r => r.SchemaName == Parent).MetadataId!.Value;
            Object(RelationshipId, "relationship " + Parent);

            var publisher = (Guid)(await kit.ScalarAsync($"SELECT publisherid FROM data.publisher WHERE uniquename = '{TestPublishers.All[0].UniqueName}'"))!;
            kit.Name(publisher, "publisher");
            foreach (var name in new[] { Solution, Other, Managed })
            {
                var id = Take(name);
                Solutions[id] = name;
                await kit.Admin.CreateAsync(new Entity("solution", id)
                {
                    ["uniquename"] = name, ["friendlyname"] = name, ["version"] = "1.0.0.0", ["publisherid"] = new EntityReference("publisher", publisher),
                });
            }
            // A solution row of the probe's own marked managed (the server refuses ismanaged on a create; no import is run).
            await TestSql.ExecAsync(kit.ConnectionString, "UPDATE data.solution SET ismanaged = @m WHERE solutionid = @id",
                ("@m", true), ("@id", Solutions.First(s => s.Value == Managed).Key));

            await kit.Admin.ExecuteAsync(new CreateOptionSetRequest
            {
                OptionSet = new OptionSetMetadata
                {
                    Name = Choice, DisplayName = TestHelpers.Label("F6c5b choice"), IsGlobal = true, OptionSetType = OptionSetType.Picklist,
                    Options = { new OptionMetadata(TestHelpers.Label("One"), 100000000) },
                },
            });
            ChoiceId = kit.Store.GetAllChoiceSets().First(c => c.Name == Choice).MetadataId!.Value;
            Object(ChoiceId, "choice");

            WebResourceId = Take("web resource");
            Objects[WebResourceId] = "web resource";
            await kit.Admin.CreateAsync(new Entity("webresource", WebResourceId)
            {
                ["name"] = WebResourceName, ["displayname"] = "f6c5b script", ["webresourcetype"] = new OptionSetValue(3),
                ["content"] = Convert.ToBase64String("/* f6c5b */"u8.ToArray()),
            });

            ProcessId = Take("process definition");
            Objects[ProcessId] = "process definition";
            ActivationId = Take("process activation");
            Objects[ActivationId] = "process activation";
            await using (var scope = kit.Services.CreateAsyncScope())
            await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
            {
                // Written through the WorkflowStore as the solution import writes them; never activated (no run, no registry entry).
                var workflows = scope.ServiceProvider.GetRequiredService<WorkflowStore>();
                await workflows.SaveAsync(new DataSession(conn, null), new WorkflowRow
                {
                    Id = ProcessId, Name = "f6c5b process", Category = 0, Mode = 0, Type = 1, Scope = 4, PrimaryEntity = Table,
                }, [], default);
                await workflows.SaveAsync(new DataSession(conn, null), new WorkflowRow
                {
                    Id = ActivationId, Name = "f6c5b process", Category = 0, Mode = 0, Type = 2, Scope = 4, PrimaryEntity = Table, ParentWorkflowId = ProcessId,
                }, [], default);
            }
            UnknownId = Take("unknown component");
        }

        /// <summary>A user with a role of its own holding <paramref name="privileges"/>.</summary>
        public async Task<Guid> UserAsync(string role, string name, params (string, DepthMask)[] privileges)
        {
            var id = Take(role);
            var oid = Take(role + " object id");
            Users.Add(id);
            await WebApiRelationProbeTests.UserAsync(kit, id, oid, name);
            var roleId = Take(role + " role");
            Roles.Add(roleId);
            await WebApiRelationProbeTests.RoleAsync(kit, roleId, name + " role", privileges);
            await SecurityTestHelper.AssignRoleAsync(kit.ConnectionString, kit.Cache, id, roleId, false);
            return oid;
        }

        /// <summary>Removes what a run that was stopped may have left in the test's fixed-id range, and the global choice.</summary>
        public Task ForgetRangeAsync()
        {
            var all = Enumerable.Range(_first, last - _first + 1).Select(Fixed).ToList();
            return ForgetIdsAsync(all, all, all);
        }

        /// <summary>Removes the world's solutions, components and principals by id (the choice by name), each in a step of its own.</summary>
        public Task ForgetAsync()
        {
            var taken = Enumerable.Range(_first, _next - _first).Select(Fixed).ToList();
            return ForgetIdsAsync(taken, Users, Roles);
        }

        private Task ForgetIdsAsync(List<Guid> ids, IReadOnlyCollection<Guid> users, IReadOnlyCollection<Guid> roles)
        {
            var inList = InList(ids);
            return StepsAsync(
                // solutioncomponent is not written through the service (system table): the rows of the probe's solutions go in SQL.
                () => kit.ExecAsync($"DELETE FROM data.solutioncomponent WHERE solutionid IN ({inList})"),
                () => kit.ExecAsync($"DELETE FROM data.solution WHERE solutionid IN ({inList})"),
                async () =>
                {
                    foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT webresourceid FROM data.webresource WHERE webresourceid IN ({inList})"))
                        await kit.Admin.DeleteAsync("webresource", (Guid)row[0]!);
                },
                async () =>
                {
                    foreach (var type in new[] { 2, 1 })
                        foreach (var row in await TestSql.RowsAsync(kit.ConnectionString,
                                     $"SELECT workflowid FROM data.workflow WHERE workflowid IN ({inList}) AND type = {I(type)}"))
                            await kit.Admin.DeleteAsync("workflow", (Guid)row[0]!);
                },
                async () =>
                {
                    if (kit.Store.GetAllChoiceSets().Any(c => c.Name == Choice)) await kit.Admin.ExecuteAsync(new DeleteOptionSetRequest { Name = Choice });
                },
                // What a deletion above leaves (none, as measured): the rows of the removed components, by object id.
                () => kit.ExecAsync($"DELETE FROM data.solutioncomponent WHERE objectid IN ({inList})"),
                () => WebApiRelationProbeTests.ForgetPrincipalsAsync(kit, users, roles, []));
        }

        /// <summary>
        /// The <c>solutioncomponent</c> rows whose <c>objectid</c> is one of the probe's components, outside <c>Default</c>, one line each
        /// (solution, component, <c>componenttype</c>, <c>rootcomponentbehavior</c>, root component) ordered by solution then component;
        /// then one line with the probe's components <c>Default</c> holds.
        /// </summary>
        public async Task<string> RowsAsync()
        {
            var rows = await TestSql.RowsAsync(kit.ConnectionString,
                $"SELECT c.solutionid, c.objectid, c.componenttype, c.rootcomponentbehavior, r.objectid, r.componenttype FROM data.solutioncomponent c " +
                $"LEFT JOIN data.solutioncomponent r ON r.solutioncomponentid = c.rootsolutioncomponentid WHERE c.objectid IN ({InList(Objects.Keys)})");
            string SolutionOf(object? id) => id is Guid g && Solutions.TryGetValue(g, out var name) ? name
                : id is Guid d && d == Xrmd.Metadata.SystemSeed.DefaultSolutionId ? "Default" : "another solution";
            string Of(object? id) => id is Guid g && Objects.TryGetValue(g, out var role) ? role : "another component";
            var lines = new List<(string Solution, string Object, string Line)>();
            var inDefault = new List<string>();
            foreach (var r in rows)
            {
                var solution = SolutionOf(r[0]);
                var role = Of(r[1]);
                if (solution == "Default")
                {
                    inDefault.Add(role + " (" + Cell(r[2]) + ", behavior " + Cell(r[3]) + (r[4] is null or DBNull ? "" : ", root " + Of(r[4])) + ")");
                    continue;
                }
                lines.Add((solution, role, $"    {solution}: {role}, componenttype {Cell(r[2])}, rootcomponentbehavior {Cell(r[3])}, root "
                                           + (r[4] is null or DBNull ? "none" : Of(r[4]) + " (" + Cell(r[5]) + ")")));
            }
            var text = new StringBuilder("  rows:\n");
            foreach (var line in lines.OrderBy(l => l.Solution, StringComparer.Ordinal).ThenBy(l => l.Object, StringComparer.Ordinal).ThenBy(l => l.Line, StringComparer.Ordinal))
                text.Append(line.Line).Append('\n');
            inDefault.Sort(StringComparer.Ordinal);
            text.Append("    Default: ").Append(string.Join(", ", inDefault)).Append('\n');
            return text.ToString();
        }
    }

    private static string Cell(object? value) => value switch
    {
        null or DBNull => "null",
        string s => CoreDump.Quote(s),
        Guid g => g.ToString("D"),
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    // ==== shared pieces =============================================================================================================

    /// <summary>The golden text: the normalisation of <see cref="WebApiFileProbeTests.Normalize"/> (the base URL, dates, etags, versions, ids by role).</summary>
    private string Normalize(CoreScenarioKit kit, string text) => new WebApiFileProbeTests(fx, output).Normalize(kit, text);

    private void Timed(Stopwatch clock, string test) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{test}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));

    /// <summary>A JSON object of <paramref name="members"/> in their order, a name given twice kept twice (a body no serializer writes).</summary>
    private static string Raw(params (string Name, JsonNode? Value)[] members) =>
        "{" + string.Join(",", members.Select(m => JsonValue.Create(m.Name)!.ToJsonString() + ":" + (m.Value?.ToJsonString() ?? "null"))) + "}";

    /// <summary>The <c>SolutionComponent</c> of RemoveSolutionComponent for <paramref name="id"/>.</summary>
    private static JsonObject Component(Guid id) => new() { ["@odata.type"] = $"{Ns}.solutioncomponent", ["solutioncomponentid"] = id.ToString("D") };

    private static string AddBody(Guid id, int type, string solution, params (string Name, JsonNode? Value)[] more) =>
        Raw([("ComponentId", id.ToString("D")), ("ComponentType", type), ("SolutionUniqueName", solution), .. more]);

    private static string RemoveBody(Guid id, int type, string solution) =>
        Raw(("SolutionComponent", Component(id)), ("ComponentType", type), ("SolutionUniqueName", solution));

    /// <summary>A <c>ParameterXml</c> naming the probe's table.</summary>
    private const string ParameterXml = "<importexportxml><entities><entity>" + Table + "</entity></entities></importexportxml>";

    private static string PublishBody(string xml = ParameterXml) => Raw(("ParameterXml", xml));

    /// <summary>The outcome of an SDK call on one line: the response's type, its <c>ResponseName</c> and its results; or the fault.</summary>
    private static Task<string> SdkOutcomeAsync(Func<Task<OrganizationResponse>> call) => WebApiUnboundProbeTests.SdkOutcomeAsync(call);

    /// <summary>One parameter of an operation: its valid value, a value of another JSON type and a first value for the "given twice" case.</summary>
    private sealed record Param(string Name, Func<JsonNode?> Valid, Func<JsonNode?> OtherType, Func<JsonNode?> First, string Annotation);

    /// <summary>
    /// The cases of an operation that differ from its valid body by one input: an unknown parameter; each parameter missing, null, of another
    /// JSON type, with an annotation and given twice.
    /// </summary>
    private static IEnumerable<(string Label, string Body)> ByOne(string operation, Param[] parameters)
    {
        (string, JsonNode?)[] Valid() => [.. parameters.Select(p => (p.Name, p.Valid()))];
        yield return (operation, Raw(Valid()));
        yield return (operation + ", an unknown parameter", Raw([.. Valid(), ("Foo", 1)]));
        foreach (var p in parameters)
        {
            yield return ($"{operation}, {p.Name} missing", Raw([.. parameters.Where(q => q != p).Select(q => (q.Name, q.Valid()))]));
            yield return ($"{operation}, {p.Name} null", Raw([.. parameters.Select(q => (q.Name, q == p ? null : q.Valid()))]));
            yield return ($"{operation}, {p.Name} of another JSON type", Raw([.. parameters.Select(q => (q.Name, q == p ? p.OtherType() : q.Valid()))]));
            yield return ($"{operation}, {p.Name} with an annotation", Raw([.. parameters.SelectMany(q => q == p
                ? new (string, JsonNode?)[] { (q.Name, q.Valid()), (q.Name + "@odata.type", p.Annotation) }
                : new (string, JsonNode?)[] { (q.Name, q.Valid()) })]));
            yield return ($"{operation}, {p.Name} in another casing ({p.Name.ToLowerInvariant()})",
                Raw([.. parameters.Select(q => (q == p ? q.Name.ToLowerInvariant() : q.Name, q.Valid()))]));
            yield return ($"{operation}, {p.Name} given twice", Raw([.. parameters.SelectMany(q => q == p
                ? new (string, JsonNode?)[] { (q.Name, p.First()), (q.Name, q.Valid()) }
                : new (string, JsonNode?)[] { (q.Name, q.Valid()) })]));
        }
    }

    // ==== Answers_are_todays ========================================================================================================

    /// <summary>
    /// <c>answers.txt</c>. Section <c>http</c>: the four operations as the administrator and as each member (valid bodies, an instance
    /// annotation, <c>IEEE754Compatible=true</c>, no body, the nullable and the collection parameters, a component added twice and removed
    /// twice). Section <c>organization service</c>: the same messages through
    /// <see cref="OrganizationServiceSdk.ExecuteAsync(OrganizationService, OrganizationRequest, CancellationToken)"/>
    /// (typed and plain requests, names in other casings, as each member) and through <see cref="MetadataOperations.ExecuteAsync"/> (no
    /// session, a caller's session committed and one rolled back), each answer as response type, <c>ResponseName</c> and results
    /// (S.2f6c5b1, Decisions 3, 5 and 8).
    /// </summary>
    [Fact]
    public async Task Answers_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 0, 499);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await world.ForgetRangeAsync();
        try
        {
            await world.ArrangeAsync();
            var memberOid = await world.UserAsync("member", "f6c5b answers member", MemberPrivileges);
            var readerOid = await world.UserAsync("member without the privileges", "f6c5b answers reader", ReaderPrivileges);
            (string Who, Guid ObjectId)[] members =
                [("the administrator", fx.AdminObjectId), ("a member with the privileges", memberOid), ("a member without the privileges", readerOid)];
            var wr = world.WebResourceId;

            dump.Section("http");
            foreach (var (who, objectId) in members)
            {
                dump.Text.Append("=== as ").Append(who).Append(" ===\n");
                var as_ = objectId == fx.AdminObjectId ? null : who;
                Task Post(string label, string action, string? body, string contentType = Json) =>
                    dump.CaseAsync(label, HttpMethod.Post, Api + action, body, body is null ? null : contentType, objectId, as_);
                await Post("PublishXml", "PublishXml", PublishBody());
                await Post("PublishXml, IEEE754Compatible=true", "PublishXml", PublishBody(), Ieee754);
                await Post("PublishXml, an instance annotation", "PublishXml", Raw(("@odata.context", "f6c5b"), ("ParameterXml", ParameterXml)));
                await Post("PublishXml, ParameterXml empty", "PublishXml", PublishBody(""));
                await Post("PublishAllXml", "PublishAllXml", "{}");
                await Post("PublishAllXml, no body", "PublishAllXml", null);
                await Post("PublishAllXml, IEEE754Compatible=true", "PublishAllXml", "{}", Ieee754);
                await Post("PublishAllXml, an instance annotation", "PublishAllXml", Raw(("@odata.context", "f6c5b")));
                await Post("AddSolutionComponent, the web resource", "AddSolutionComponent", AddBody(wr, WebResource, Solution));
                await Post("AddSolutionComponent, the web resource again", "AddSolutionComponent", AddBody(wr, WebResource, Solution));
                await Post("AddSolutionComponent, an instance annotation", "AddSolutionComponent",
                    Raw(("@odata.context", "f6c5b"), ("ComponentId", wr.ToString("D")), ("ComponentType", WebResource), ("SolutionUniqueName", Solution)));
                await Post("AddSolutionComponent, IEEE754Compatible=true", "AddSolutionComponent", AddBody(wr, WebResource, Solution), Ieee754);
                await Post("AddSolutionComponent, every parameter", "AddSolutionComponent", AddBody(wr, WebResource, Solution,
                    ("AddRequiredComponents", false), ("DoNotIncludeSubcomponents", false), ("IncludedComponentSettingsValues", new JsonArray())));
                await Post("AddSolutionComponent, IncludedComponentSettingsValues empty", "AddSolutionComponent",
                    AddBody(wr, WebResource, Solution, ("IncludedComponentSettingsValues", new JsonArray())));
                await Post("AddSolutionComponent, DoNotIncludeSubcomponents null", "AddSolutionComponent",
                    AddBody(wr, WebResource, Solution, ("DoNotIncludeSubcomponents", null)));
                await Post("AddSolutionComponent, the parameters in another order", "AddSolutionComponent",
                    Raw(("SolutionUniqueName", Solution), ("ComponentType", WebResource), ("ComponentId", wr.ToString("D"))));
                await Post("AddSolutionComponent, the choice with AddRequiredComponents", "AddSolutionComponent",
                    AddBody(world.ChoiceId, ChoiceType, Solution, ("AddRequiredComponents", true)));
                dump.Text.Append(await world.RowsAsync());
                await Post("RemoveSolutionComponent, the web resource", "RemoveSolutionComponent", RemoveBody(wr, WebResource, Solution));
                await Post("RemoveSolutionComponent, the web resource again", "RemoveSolutionComponent", RemoveBody(wr, WebResource, Solution));
                await Post("RemoveSolutionComponent, an instance annotation", "RemoveSolutionComponent",
                    Raw(("@odata.context", "f6c5b"), ("SolutionComponent", Component(world.ChoiceId)), ("ComponentType", ChoiceType), ("SolutionUniqueName", Solution)));
                await Post("AddSolutionComponent, the web resource back", "AddSolutionComponent", AddBody(wr, WebResource, Solution));
                await Post("RemoveSolutionComponent, IEEE754Compatible=true", "RemoveSolutionComponent", RemoveBody(wr, WebResource, Solution), Ieee754);
                await Post("AddSolutionComponent, the web resource back", "AddSolutionComponent", AddBody(wr, WebResource, Solution));
                await Post("RemoveSolutionComponent, the parameters in another order", "RemoveSolutionComponent",
                    Raw(("SolutionUniqueName", Solution), ("ComponentType", WebResource), ("SolutionComponent", Component(wr))));
                dump.Text.Append(await world.RowsAsync());
            }

            // ---- through the organization service's SDK member and MetadataOperations
            dump.Section("organization service");
            async Task SdkAsync(string label, Func<Task<OrganizationResponse>> call, bool rows = false)
            {
                dump.Line(label + ": " + await SdkOutcomeAsync(call));
                if (rows) dump.Text.Append(await world.RowsAsync());
            }
            var admin = kit.Admin;
            dump.Text.Append("=== ExecuteAsync(OrganizationRequest) ===\n");
            await SdkAsync("PublishXml, the typed request", () => admin.ExecuteAsync(new PublishXmlRequest { ParameterXml = ParameterXml }));
            await SdkAsync("PublishAllXml, the typed request", () => admin.ExecuteAsync(new PublishAllXmlRequest()));
            await SdkAsync("PublishXml, a plain request", () => admin.ExecuteAsync(new OrganizationRequest("PublishXml") { ["ParameterXml"] = ParameterXml }));
            await SdkAsync("PublishXml, a plain request without ParameterXml", () => admin.ExecuteAsync(new OrganizationRequest("PublishXml")));
            await SdkAsync("PublishAllXml, a plain request", () => admin.ExecuteAsync(new OrganizationRequest("PublishAllXml")));
            await SdkAsync("AddSolutionComponent, the typed request", () => admin.ExecuteAsync(new AddSolutionComponentRequest
                { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Solution }), rows: true);
            await SdkAsync("AddSolutionComponent, the typed request again", () => admin.ExecuteAsync(new AddSolutionComponentRequest
                { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Solution }));
            await SdkAsync("RemoveSolutionComponent, the typed request", () => admin.ExecuteAsync(new RemoveSolutionComponentRequest
                { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Solution }), rows: true);
            await SdkAsync("AddSolutionComponent, the typed request of the process authoring (a process definition)", () => admin.ExecuteAsync(new AddSolutionComponentRequest
                { ComponentType = ProcessType, ComponentId = world.ProcessId, SolutionUniqueName = Solution, AddRequiredComponents = false }), rows: true);
            await SdkAsync("RemoveSolutionComponent, a plain request", () => admin.ExecuteAsync(new OrganizationRequest("RemoveSolutionComponent")
                { ["ComponentId"] = world.ProcessId, ["ComponentType"] = ProcessType, ["SolutionUniqueName"] = Solution }), rows: true);
            await SdkAsync("AddSolutionComponent, a plain request with every parameter", () => admin.ExecuteAsync(new OrganizationRequest("AddSolutionComponent")
            {
                ["ComponentId"] = wr, ["ComponentType"] = WebResource, ["SolutionUniqueName"] = Solution, ["AddRequiredComponents"] = true,
                ["DoNotIncludeSubcomponents"] = true, ["IncludedComponentSettingsValues"] = Array.Empty<string>(),
            }), rows: true);
            await SdkAsync("AddSolutionComponent, IncludedComponentSettingsValues null", () => admin.ExecuteAsync(new OrganizationRequest("AddSolutionComponent")
                { ["ComponentId"] = wr, ["ComponentType"] = WebResource, ["SolutionUniqueName"] = Solution, ["IncludedComponentSettingsValues"] = null }));
            await SdkAsync("AddSolutionComponent, ComponentType 3 (a relationship)", () => admin.ExecuteAsync(new AddSolutionComponentRequest
                { ComponentId = world.RelationshipId, ComponentType = Relationship, SolutionUniqueName = Solution }), rows: true);
            await SdkAsync("RemoveSolutionComponent, ComponentType 3 (a relationship)", () => admin.ExecuteAsync(new RemoveSolutionComponentRequest
                { ComponentId = world.RelationshipId, ComponentType = Relationship, SolutionUniqueName = Solution }), rows: true);
            foreach (var name in new[] { "publishxml", "PUBLISHALLXML", "addSolutionComponent", "removesolutioncomponent" })
            {
                var request = new OrganizationRequest(name);
                if (name.Contains("component", StringComparison.OrdinalIgnoreCase))
                {
                    request["ComponentId"] = wr;
                    request["ComponentType"] = WebResource;
                    request["SolutionUniqueName"] = Solution;
                }
                else if (name == "publishxml") request["ParameterXml"] = ParameterXml;
                await SdkAsync(name + ", the name in another casing", () => admin.ExecuteAsync(request), rows: name.Contains("component", StringComparison.OrdinalIgnoreCase));
            }
            foreach (var (who, objectId) in members.Skip(1))
            {
                var service = TestServices.NewOrganizationService(kit.Services, objectId);
                await SdkAsync("PublishXml, " + who, () => service.ExecuteAsync(new PublishXmlRequest { ParameterXml = ParameterXml }));
                await SdkAsync("PublishAllXml, " + who, () => service.ExecuteAsync(new PublishAllXmlRequest()));
                await SdkAsync("AddSolutionComponent, " + who, () => service.ExecuteAsync(new AddSolutionComponentRequest
                    { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Solution }));
                await SdkAsync("RemoveSolutionComponent, " + who, () => service.ExecuteAsync(new RemoveSolutionComponentRequest
                    { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Solution }), rows: true);
            }

            dump.Text.Append("=== MetadataOperations.ExecuteAsync(OrganizationRequest, …) ===\n");
            var metadata = kit.Services.GetRequiredService<MetadataOperations>();
            var adminCaller = await TestServices.CallerAsync(kit.Services, fx.AdminObjectId);
            await SdkAsync("PublishXml, no session", () => metadata.ExecuteAsync(new PublishXmlRequest { ParameterXml = ParameterXml }, adminCaller, null, default));
            await SdkAsync("PublishAllXml, no session", () => metadata.ExecuteAsync(new PublishAllXmlRequest(), adminCaller, null, default));
            await SdkAsync("AddSolutionComponent, no session", () => metadata.ExecuteAsync(new AddSolutionComponentRequest
                { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Solution }, adminCaller, null, default), rows: true);
            await SdkAsync("RemoveSolutionComponent, no session", () => metadata.ExecuteAsync(new RemoveSolutionComponentRequest
                { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Solution }, adminCaller, null, default), rows: true);
            await SdkAsync("addsolutioncomponent, the name in another casing, no session", () => metadata.ExecuteAsync(new OrganizationRequest("addsolutioncomponent")
                { ["ComponentId"] = wr, ["ComponentType"] = WebResource, ["SolutionUniqueName"] = Solution }, adminCaller, null, default), rows: true);
            await SdkAsync("REMOVESOLUTIONCOMPONENT, the name in another casing, no session", () => metadata.ExecuteAsync(new OrganizationRequest("REMOVESOLUTIONCOMPONENT")
                { ["ComponentId"] = wr, ["ComponentType"] = WebResource, ["SolutionUniqueName"] = Solution }, adminCaller, null, default), rows: true);
            await SdkAsync("publishallxml, the name in another casing, no session", () => metadata.ExecuteAsync(new OrganizationRequest("publishallxml"), adminCaller, null, default));
            foreach (var (label, commit) in new[] { ("rolled back", false), ("committed", true) })
            {
                await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
                await using var tx = await conn.BeginTransactionAsync();
                var session = new DataSession(conn, tx);
                await SdkAsync($"AddSolutionComponent, a caller's session {label}, the typed request of the process authoring", () => metadata.ExecuteAsync(new AddSolutionComponentRequest
                    { ComponentType = ProcessType, ComponentId = world.ProcessId, SolutionUniqueName = Solution, AddRequiredComponents = false }, adminCaller, session, default));
                await SdkAsync($"AddSolutionComponent, a caller's session {label}, the web resource", () => metadata.ExecuteAsync(new AddSolutionComponentRequest
                    { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Other }, adminCaller, session, default));
                await SdkAsync($"PublishAllXml, a caller's session {label}", () => metadata.ExecuteAsync(new PublishAllXmlRequest(), adminCaller, session, default));
                await SdkAsync($"PublishXml, a caller's session {label}", () => metadata.ExecuteAsync(new PublishXmlRequest { ParameterXml = ParameterXml }, adminCaller, session, default));
                if (commit)
                {
                    await tx.CommitAsync();
                    session.Committed();
                }
                else
                {
                    await tx.RollbackAsync();
                    session.RolledBack();
                }
                dump.Line($"the session {label}");
                dump.Text.Append(await world.RowsAsync());
            }
            {
                await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
                await using var tx = await conn.BeginTransactionAsync();
                var session = new DataSession(conn, tx);
                await SdkAsync("RemoveSolutionComponent, a caller's session committed, the process definition", () => metadata.ExecuteAsync(new RemoveSolutionComponentRequest
                    { ComponentId = world.ProcessId, ComponentType = ProcessType, SolutionUniqueName = Solution }, adminCaller, session, default));
                await SdkAsync("RemoveSolutionComponent, a caller's session committed, the web resource", () => metadata.ExecuteAsync(new RemoveSolutionComponentRequest
                    { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Other }, adminCaller, session, default));
                await tx.CommitAsync();
                session.Committed();
                dump.Line("the session committed");
                dump.Text.Append(await world.RowsAsync());
            }
            foreach (var (who, objectId) in members.Skip(1))
            {
                var caller = await TestServices.CallerAsync(kit.Services, objectId);
                await SdkAsync("PublishAllXml, no session, " + who, () => metadata.ExecuteAsync(new PublishAllXmlRequest(), caller, null, default));
                await SdkAsync("AddSolutionComponent, no session, " + who, () => metadata.ExecuteAsync(new AddSolutionComponentRequest
                    { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Solution }, caller, null, default));
                await SdkAsync("RemoveSolutionComponent, no session, " + who, () => metadata.ExecuteAsync(new RemoveSolutionComponentRequest
                    { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Solution }, caller, null, default), rows: true);
            }
        }
        finally
        {
            await world.ForgetAsync();
        }
        CoreDump.AssertGolden("answers.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Answers_are_todays));
    }

    // ==== Rows_are_todays ===========================================================================================================

    /// <summary>
    /// <c>rows.txt</c>: as each of the four callers, AddSolutionComponent of each kind of the probe's components (the table with and without
    /// <c>AddRequiredComponents</c> and <c>DoNotIncludeSubcomponents</c>, a column, the global choice, the web resource, the process
    /// definition and its activation, a relationship as type 3 and as type 10, an unknown id, an unsupported type) into the probe's solution,
    /// twice in a row, then RemoveSolutionComponent of each (one the solution holds, one it does not, from <c>Default</c>); after each case
    /// the <c>solutioncomponent</c> rows of the probe's components (S.2f6c5b1, Decisions 7 and 8).
    /// </summary>
    [Fact]
    public async Task Rows_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 500, 999);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await world.ForgetRangeAsync();
        try
        {
            await world.ArrangeAsync();
            var memberOid = await world.UserAsync("member", "f6c5b rows member", MemberPrivileges);
            var readerOid = await world.UserAsync("member without the privileges", "f6c5b rows reader", ReaderPrivileges);
            (string Who, Guid ObjectId)[] callers =
            [
                ("the administrator", fx.AdminObjectId), ("a member with the privileges", memberOid),
                ("a member without the privileges", readerOid), ("the non-member", NonMember),
            ];
            dump.Section("before the cases");
            dump.Text.Append(await world.RowsAsync());
            foreach (var (who, objectId) in callers)
            {
                dump.Section("as " + who);
                var as_ = objectId == fx.AdminObjectId ? null : who;
                async Task CaseAsync(string label, string action, string body)
                {
                    await dump.CaseAsync(label, HttpMethod.Post, Api + action, body, Json, objectId, as_);
                    dump.Text.Append(await world.RowsAsync());
                }
                Task Add(string label, Guid id, int type, params (string Name, JsonNode? Value)[] more) =>
                    CaseAsync("AddSolutionComponent, " + label, "AddSolutionComponent", AddBody(id, type, Solution, more));
                Task Remove(string label, Guid id, int type, string solution = Solution) =>
                    CaseAsync("RemoveSolutionComponent, " + label, "RemoveSolutionComponent", RemoveBody(id, type, solution));

                await Add("the table", world.TableId, TableType);
                await Add("the table again", world.TableId, TableType);
                await Remove("the table", world.TableId, TableType);
                await Add("the table with AddRequiredComponents", world.TableId, TableType, ("AddRequiredComponents", true));
                await Add("the table with AddRequiredComponents again", world.TableId, TableType, ("AddRequiredComponents", true));
                await Add("the table again without AddRequiredComponents", world.TableId, TableType);
                await Remove("the table added with its columns", world.TableId, TableType);
                await Add("the table with DoNotIncludeSubcomponents", world.TableId, TableType, ("DoNotIncludeSubcomponents", true));
                await Add("the table with DoNotIncludeSubcomponents again", world.TableId, TableType, ("DoNotIncludeSubcomponents", true));
                await Add("the table again without DoNotIncludeSubcomponents", world.TableId, TableType);
                await Remove("the table added with DoNotIncludeSubcomponents", world.TableId, TableType);
                await Add("the table with both", world.TableId, TableType, ("AddRequiredComponents", true), ("DoNotIncludeSubcomponents", true));
                await Remove("a column the table brought", world.TextId, ColumnType);
                await Remove("the table added with both", world.TableId, TableType);
                await Add("a column", world.TextId, ColumnType);
                await Add("a column again", world.TextId, ColumnType);
                await Add("a column with DoNotIncludeSubcomponents", world.TextId, ColumnType, ("DoNotIncludeSubcomponents", true));
                await Add("a column with AddRequiredComponents", world.TextId, ColumnType, ("AddRequiredComponents", true));
                await Remove("a column", world.TextId, ColumnType);
                await Add("the choice", world.ChoiceId, ChoiceType);
                await Add("the choice again", world.ChoiceId, ChoiceType);
                await Add("the choice with AddRequiredComponents", world.ChoiceId, ChoiceType, ("AddRequiredComponents", true));
                await Remove("the choice", world.ChoiceId, ChoiceType);
                await Add("the web resource", world.WebResourceId, WebResource);
                await Add("the web resource again", world.WebResourceId, WebResource);
                await Add("the web resource with AddRequiredComponents", world.WebResourceId, WebResource, ("AddRequiredComponents", true));
                await CaseAsync("AddSolutionComponent, the web resource into the other solution", "AddSolutionComponent", AddBody(world.WebResourceId, WebResource, Other));
                await Remove("the web resource", world.WebResourceId, WebResource);
                await Remove("the web resource from the other solution", world.WebResourceId, WebResource, Other);
                await Add("the process definition", world.ProcessId, ProcessType);
                await Add("the process definition again", world.ProcessId, ProcessType);
                await Add("the process definition with AddRequiredComponents", world.ProcessId, ProcessType, ("AddRequiredComponents", true));
                await Remove("the process definition", world.ProcessId, ProcessType);
                await Add("the process activation", world.ActivationId, ProcessType);
                await Add("the process activation again", world.ActivationId, ProcessType);
                await Remove("the process activation", world.ActivationId, ProcessType);
                await Add("a relationship as type 3", world.RelationshipId, Relationship);
                await Add("a relationship as type 10", world.RelationshipId, EntityRelationship);
                await Remove("a relationship as type 3", world.RelationshipId, Relationship);
                await Add("a relationship as type 10 after its removal", world.RelationshipId, EntityRelationship);
                await Remove("a relationship as type 10", world.RelationshipId, EntityRelationship);
                await Add("an unknown id", world.UnknownId, WebResource);
                await Add("an unknown id again", world.UnknownId, WebResource);
                await Remove("an unknown id", world.UnknownId, WebResource);
                await Add("an unknown id of a table", world.UnknownId, TableType);
                await Add("an unsupported type", world.WebResourceId, Unsupported);
                await Add("an unsupported type again", world.WebResourceId, Unsupported);
                await Add("the web resource as a table", world.WebResourceId, TableType);
                await CaseAsync("AddSolutionComponent, the web resource into the managed solution", "AddSolutionComponent", AddBody(world.WebResourceId, WebResource, Managed));
                await Remove("a component the solution does not hold", world.ChoiceId, ChoiceType);
                await Remove("the table from Default", world.TableId, TableType, "Default");
                await Remove("the web resource from the managed solution", world.WebResourceId, WebResource, Managed);
                await Remove("an unsupported type", world.WebResourceId, Unsupported);
            }
        }
        finally
        {
            await world.ForgetAsync();
        }
        CoreDump.AssertGolden("rows.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Rows_are_todays));
    }

    // ==== Faults_are_todays =========================================================================================================

    /// <summary>
    /// <c>faults.txt</c>. Section <c>http</c>: for each operation the valid request and the requests that differ from it by one input, as
    /// the administrator, a member with the privileges, a member without them and the non-member. Section <c>batch</c>: each operation in a
    /// <c>$batch</c> change set and as a batch request outside a change set. Section <c>organization service</c>: through the SDK member,
    /// the four messages under the migration lock and in an open change set (not committed) and with each refused parameter; through
    /// <see cref="MetadataOperations"/>, a session without a transaction and a name that is not a metadata message (S.2f6c5b1, Decisions 2,
    /// 3 and 8).
    /// </summary>
    [Fact]
    public async Task Faults_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 1000, 2999);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await world.ForgetRangeAsync();
        try
        {
            await world.ArrangeAsync();
            var memberOid = await world.UserAsync("member", "f6c5b member", MemberPrivileges);
            var readerOid = await world.UserAsync("member without the privileges", "f6c5b reader", ReaderPrivileges);
            (string Who, Guid ObjectId)[] callers =
            [
                ("the administrator", fx.AdminObjectId), ("a member with the privileges", memberOid),
                ("a member without the privileges", readerOid), ("the non-member", NonMember),
            ];
            var wr = world.WebResourceId;
            var wrText = wr.ToString("D");
            Param[] publish = [new("ParameterXml", () => ParameterXml, () => 1, () => "<importexportxml/>", "Edm.String")];
            Param[] add =
            [
                new("ComponentId", () => wrText, () => 1, () => world.UnknownId.ToString("D"), "Edm.Guid"),
                new("ComponentType", () => WebResource, () => "61", () => Unsupported, "Edm.Int32"),
                new("SolutionUniqueName", () => Solution, () => 1, () => Other, "Edm.String"),
                new("AddRequiredComponents", () => false, () => "false", () => true, "Edm.Boolean"),
                new("DoNotIncludeSubcomponents", () => false, () => 0, () => true, "Edm.Boolean"),
                new("IncludedComponentSettingsValues", () => new JsonArray(), () => "x", () => new JsonArray("x"), "Collection(Edm.String)"),
            ];
            Param[] remove =
            [
                new("SolutionComponent", () => Component(wr), () => wrText, () => Component(world.UnknownId), $"#{Ns}.solutioncomponent"),
                new("ComponentType", () => WebResource, () => "61", () => Unsupported, "Edm.Int32"),
                new("SolutionUniqueName", () => Solution, () => 1, () => Other, "Edm.String"),
            ];

            dump.Section("http");
            foreach (var (who, objectId) in callers)
            {
                dump.Text.Append("=== as ").Append(who).Append(" ===\n");
                var as_ = objectId == fx.AdminObjectId ? null : who;
                Task Post(string label, string action, string? body, string contentType = Json) =>
                    dump.CaseAsync(label, HttpMethod.Post, Api + action, body, body is null ? null : contentType, objectId, as_);

                // ---- PublishXml
                foreach (var (label, body) in ByOne("PublishXml", publish)) await Post(label, "PublishXml", body);
                await Post("PublishXml, ParameterXml empty", "PublishXml", PublishBody(""));
                await Post("PublishXml, ParameterXml not XML", "PublishXml", PublishBody("<importexportxml"));
                await Post("PublishXml, ParameterXml naming an unknown table", "PublishXml",
                    PublishBody("<importexportxml><entities><entity>new_f6c5bnosuch</entity></entities></importexportxml>"));
                await Post("PublishXml, an empty object", "PublishXml", "{}");
                await Post("PublishXml, no body", "PublishXml", null);
                await Post("PublishXml, a body that is not JSON", "PublishXml", "f6c5b");
                await Post("publishxml, the name in another casing", "publishxml", PublishBody());

                // ---- PublishAllXml
                await Post("PublishAllXml", "PublishAllXml", "{}");
                await Post("PublishAllXml, an unknown parameter", "PublishAllXml", Raw(("Foo", 1)));
                await Post("PublishAllXml, ParameterXml", "PublishAllXml", PublishBody());
                await Post("PublishAllXml, an unknown parameter given twice", "PublishAllXml", Raw(("Foo", 1), ("Foo", 2)));
                await Post("PublishAllXml, no body", "PublishAllXml", null);
                await Post("PublishAllXml, a body that is not JSON", "PublishAllXml", "f6c5b");
                await Post("PUBLISHALLXML, the name in another casing", "PUBLISHALLXML", "{}");

                // ---- AddSolutionComponent
                foreach (var (label, body) in ByOne("AddSolutionComponent", add)) await Post(label, "AddSolutionComponent", body);
                await Post("AddSolutionComponent, IncludedComponentSettingsValues not empty", "AddSolutionComponent",
                    AddBody(wr, WebResource, Solution, ("IncludedComponentSettingsValues", new JsonArray("x"))));
                await Post("AddSolutionComponent, IncludedComponentSettingsValues of numbers", "AddSolutionComponent",
                    AddBody(wr, WebResource, Solution, ("IncludedComponentSettingsValues", new JsonArray(1))));
                await Post("AddSolutionComponent, IncludedComponentSettingsValues with a null", "AddSolutionComponent",
                    AddBody(wr, WebResource, Solution, ("IncludedComponentSettingsValues", new JsonArray((JsonNode?)null))));
                await Post("AddSolutionComponent, ComponentId not a GUID", "AddSolutionComponent",
                    Raw(("ComponentId", "f6c5b"), ("ComponentType", WebResource), ("SolutionUniqueName", Solution)));
                await Post("AddSolutionComponent, ComponentId in braces", "AddSolutionComponent",
                    Raw(("ComponentId", "{" + wrText + "}"), ("ComponentType", WebResource), ("SolutionUniqueName", Solution)));
                await Post("AddSolutionComponent, ComponentId the empty GUID", "AddSolutionComponent", AddBody(Guid.Empty, WebResource, Solution));
                await Post("AddSolutionComponent, ComponentType a fraction", "AddSolutionComponent",
                    Raw(("ComponentId", wrText), ("ComponentType", 61.5), ("SolutionUniqueName", Solution)));
                await Post("AddSolutionComponent, SolutionUniqueName empty", "AddSolutionComponent", AddBody(wr, WebResource, ""));
                await Post("AddSolutionComponent, SolutionUniqueName unknown", "AddSolutionComponent", AddBody(wr, WebResource, "f6c5bnosuch"));
                await Post("AddSolutionComponent, SolutionUniqueName the managed solution", "AddSolutionComponent", AddBody(wr, WebResource, Managed));
                await Post("AddSolutionComponent, an unknown id", "AddSolutionComponent", AddBody(world.UnknownId, WebResource, Solution));
                await Post("AddSolutionComponent, an unsupported type", "AddSolutionComponent", AddBody(wr, Unsupported, Solution));
                await Post("AddSolutionComponent, the process activation", "AddSolutionComponent", AddBody(world.ActivationId, ProcessType, Solution));
                await Post("AddSolutionComponent, a column with AddRequiredComponents", "AddSolutionComponent",
                    AddBody(world.TextId, ColumnType, Solution, ("AddRequiredComponents", true)));
                await Post("AddSolutionComponent, an empty object", "AddSolutionComponent", "{}");
                await Post("AddSolutionComponent, no body", "AddSolutionComponent", null);
                await Post("AddSolutionComponent, a body that is not JSON", "AddSolutionComponent", "f6c5b");
                await Post("addsolutioncomponent, the name in another casing", "addsolutioncomponent", AddBody(wr, WebResource, Solution));

                // ---- RemoveSolutionComponent
                foreach (var (label, body) in ByOne("RemoveSolutionComponent", remove)) await Post(label, "RemoveSolutionComponent", body);
                await Post("RemoveSolutionComponent, ComponentId instead of SolutionComponent", "RemoveSolutionComponent",
                    Raw(("ComponentId", wrText), ("ComponentType", WebResource), ("SolutionUniqueName", Solution)));
                await Post("RemoveSolutionComponent, SolutionComponent without its key", "RemoveSolutionComponent",
                    Raw(("SolutionComponent", new JsonObject { ["@odata.type"] = $"{Ns}.solutioncomponent" }), ("ComponentType", WebResource), ("SolutionUniqueName", Solution)));
                await Post("RemoveSolutionComponent, SolutionComponent with another property", "RemoveSolutionComponent",
                    Raw(("SolutionComponent", new JsonObject { ["@odata.type"] = $"{Ns}.solutioncomponent", ["solutioncomponentid"] = wrText, ["componenttype"] = WebResource }),
                        ("ComponentType", WebResource), ("SolutionUniqueName", Solution)));
                await Post("RemoveSolutionComponent, SolutionComponent of another @odata.type", "RemoveSolutionComponent",
                    Raw(("SolutionComponent", new JsonObject { ["@odata.type"] = $"{Ns}.account", ["solutioncomponentid"] = wrText }),
                        ("ComponentType", WebResource), ("SolutionUniqueName", Solution)));
                await Post("AddSolutionComponent, the web resource back", "AddSolutionComponent", AddBody(wr, WebResource, Solution));
                await Post("RemoveSolutionComponent, SolutionComponent without @odata.type", "RemoveSolutionComponent",
                    Raw(("SolutionComponent", new JsonObject { ["solutioncomponentid"] = wrText }), ("ComponentType", WebResource), ("SolutionUniqueName", Solution)));
                await Post("RemoveSolutionComponent, SolutionComponent with its key not a GUID", "RemoveSolutionComponent",
                    Raw(("SolutionComponent", new JsonObject { ["@odata.type"] = $"{Ns}.solutioncomponent", ["solutioncomponentid"] = "f6c5b" }),
                        ("ComponentType", WebResource), ("SolutionUniqueName", Solution)));
                await Post("RemoveSolutionComponent, SolutionComponent with its key null", "RemoveSolutionComponent",
                    Raw(("SolutionComponent", new JsonObject { ["@odata.type"] = $"{Ns}.solutioncomponent", ["solutioncomponentid"] = null }),
                        ("ComponentType", WebResource), ("SolutionUniqueName", Solution)));
                await Post("RemoveSolutionComponent, SolutionComponent an array", "RemoveSolutionComponent",
                    Raw(("SolutionComponent", new JsonArray(wrText)), ("ComponentType", WebResource), ("SolutionUniqueName", Solution)));
                await Post("RemoveSolutionComponent, SolutionUniqueName empty", "RemoveSolutionComponent", RemoveBody(wr, WebResource, ""));
                await Post("RemoveSolutionComponent, SolutionUniqueName unknown", "RemoveSolutionComponent", RemoveBody(wr, WebResource, "f6c5bnosuch"));
                await Post("RemoveSolutionComponent, SolutionUniqueName the managed solution", "RemoveSolutionComponent", RemoveBody(wr, WebResource, Managed));
                await Post("RemoveSolutionComponent, SolutionUniqueName Default", "RemoveSolutionComponent", RemoveBody(wr, WebResource, "Default"));
                await Post("RemoveSolutionComponent, a component the solution does not hold", "RemoveSolutionComponent", RemoveBody(world.ChoiceId, ChoiceType, Solution));
                await Post("RemoveSolutionComponent, an unknown id", "RemoveSolutionComponent", RemoveBody(world.UnknownId, WebResource, Solution));
                await Post("RemoveSolutionComponent, an unsupported type", "RemoveSolutionComponent", RemoveBody(wr, Unsupported, Solution));
                await Post("RemoveSolutionComponent, an empty object", "RemoveSolutionComponent", "{}");
                await Post("RemoveSolutionComponent, no body", "RemoveSolutionComponent", null);
                await Post("RemoveSolutionComponent, a body that is not JSON", "RemoveSolutionComponent", "f6c5b");
                await Post("AddSolutionComponent, the web resource back", "AddSolutionComponent", AddBody(wr, WebResource, Solution));
                await Post("removesolutioncomponent, the name in another casing", "removesolutioncomponent", RemoveBody(wr, WebResource, Solution));
                dump.Text.Append(await world.RowsAsync());
            }

            // ---- $batch
            dump.Section("batch");
            const string Batch = "batch_f6c5b", ChangeSet = "changeset_f6c5b";
            static string Part(string url, string json) =>
                "Content-Type: application/http\r\nContent-Transfer-Encoding: binary\r\nContent-ID: 1\r\n\r\n" + $"POST {url} HTTP/1.1\r\n"
                + $"Content-Type: application/json\r\n\r\n{json}\r\n";
            static string InChangeSet(string part) =>
                $"--{Batch}\r\nContent-Type: multipart/mixed; boundary={ChangeSet}\r\n\r\n--{ChangeSet}\r\n" + part + $"--{ChangeSet}--\r\n--{Batch}--\r\n";
            static string Outside(string part) => $"--{Batch}\r\n" + part + $"--{Batch}--\r\n";
            var batchType = $"multipart/mixed; boundary=\"{Batch}\"";
            foreach (var (label, body) in new[]
                     {
                         ("PublishXml", PublishBody()), ("PublishAllXml", "{}"), ("AddSolutionComponent", AddBody(wr, WebResource, Solution)),
                         ("RemoveSolutionComponent", RemoveBody(wr, WebResource, Solution)),
                     })
            {
                await dump.CaseAsync("a change set: " + label, HttpMethod.Post, Api + "$batch", InChangeSet(Part(Api + label, body)), batchType);
                dump.Text.Append(await world.RowsAsync());
                await dump.CaseAsync("a batch request outside a change set: " + label, HttpMethod.Post, Api + "$batch", Outside(Part(Api + label, body)), batchType);
                dump.Text.Append(await world.RowsAsync());
            }

            // ---- through the organization service's SDK member and MetadataOperations
            dump.Section("organization service");
            IEnumerable<(string Label, Func<OrganizationService, Task<OrganizationResponse>> Call)> Calls() =>
            [
                ("PublishXml", s => s.ExecuteAsync(new PublishXmlRequest { ParameterXml = ParameterXml })),
                ("PublishAllXml", s => s.ExecuteAsync(new PublishAllXmlRequest())),
                ("AddSolutionComponent", s => s.ExecuteAsync(new AddSolutionComponentRequest { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Solution })),
                ("RemoveSolutionComponent", s => s.ExecuteAsync(new RemoveSolutionComponentRequest { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Solution })),
            ];
            async Task ServiceAsync(string section, OrganizationService service)
            {
                dump.Text.Append("=== ").Append(section).Append(" ===\n");
                foreach (var (label, call) in Calls()) dump.Line(label + ": " + await SdkOutcomeAsync(() => call(service)));
                dump.Text.Append(await world.RowsAsync());
            }
            var migrationLock = new Xrmd.Admin.Migration.MigrationLock();
            migrationLock.Set(world.Take("migration run"));
            await ServiceAsync("under the migration lock", new WebApiFileProbeTests(fx, output).LockedService(kit, migrationLock));
            var (inSet, changeSet) = TestServices.NewOrganizationServiceInChangeSet(kit.Services, fx.AdminObjectId);
            try
            {
                await changeSet.BeginAsync(CancellationToken.None);
                await ServiceAsync("in a change set", inSet);
            }
            finally
            {
                await changeSet.DisposeAsync();
            }

            dump.Text.Append("=== the parameters ===\n");
            var admin = kit.Admin;
            (string Name, object? Valid, object? Other, string OtherText)[] addParameters =
            [
                ("ComponentId", wr, wrText, "a string"), ("ComponentType", WebResource, (long)WebResource, "an Int64"), ("SolutionUniqueName", Solution, 1, "an Int32"),
                ("AddRequiredComponents", false, "false", "a string"), ("DoNotIncludeSubcomponents", false, 0, "an Int32"),
                ("IncludedComponentSettingsValues", Array.Empty<string>(), new List<string>(), "a List<string>"),
            ];
            (string Name, object? Valid, object? Other, string OtherText)[] removeParameters =
                [("ComponentId", wr, wrText, "a string"), ("ComponentType", WebResource, (long)WebResource, "an Int64"), ("SolutionUniqueName", Solution, 1, "an Int32")];
            async Task ParametersAsync(string message, (string Name, object? Valid, object? Other, string OtherText)[] parameters)
            {
                OrganizationRequest Request(Func<(string Name, object? Valid, object? Other, string OtherText), (bool Set, object? Value)> value)
                {
                    var request = new OrganizationRequest(message);
                    foreach (var p in parameters)
                        if (value(p) is (true, var v)) request[p.Name] = v;
                    return request;
                }
                foreach (var p in parameters)
                {
                    dump.Line($"{message}, {p.Name} missing: " + await SdkOutcomeAsync(() => admin.ExecuteAsync(Request(q => (q != p, q.Valid)))));
                    dump.Line($"{message}, {p.Name} null: " + await SdkOutcomeAsync(() => admin.ExecuteAsync(Request(q => (true, q == p ? null : q.Valid)))));
                    dump.Line($"{message}, {p.Name} in another casing ({p.Name.ToLowerInvariant()}): " + await SdkOutcomeAsync(() =>
                    {
                        var request = Request(q => (q != p, q.Valid));
                        request[p.Name.ToLowerInvariant()] = p.Valid;
                        return admin.ExecuteAsync(request);
                    }));
                    dump.Line($"{message}, {p.Name} {p.OtherText}: " + await SdkOutcomeAsync(() => admin.ExecuteAsync(Request(q => (true, q == p ? q.Other : q.Valid)))));
                }
                dump.Line($"{message}, no parameter: " + await SdkOutcomeAsync(() => admin.ExecuteAsync(new OrganizationRequest(message))));
                dump.Line($"{message}, an unknown parameter: " + await SdkOutcomeAsync(() =>
                {
                    var request = Request(q => (true, q.Valid));
                    request["Foo"] = 1;
                    return admin.ExecuteAsync(request);
                }));
                dump.Text.Append(await world.RowsAsync());
            }
            await ParametersAsync("AddSolutionComponent", addParameters);
            await ParametersAsync("RemoveSolutionComponent", removeParameters);
            dump.Line("AddSolutionComponent, IncludedComponentSettingsValues not empty: " + await SdkOutcomeAsync(() => admin.ExecuteAsync(new AddSolutionComponentRequest
                { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Solution, IncludedComponentSettingsValues = ["x"] })));
            dump.Line("AddSolutionComponent, SolutionUniqueName empty: " + await SdkOutcomeAsync(() => admin.ExecuteAsync(new AddSolutionComponentRequest
                { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = "" })));
            dump.Line("AddSolutionComponent, the managed solution: " + await SdkOutcomeAsync(() => admin.ExecuteAsync(new AddSolutionComponentRequest
                { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Managed })));
            dump.Line("RemoveSolutionComponent, Default: " + await SdkOutcomeAsync(() => admin.ExecuteAsync(new RemoveSolutionComponentRequest
                { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = "Default" })));
            dump.Line("RemoveSolutionComponent, the managed solution: " + await SdkOutcomeAsync(() => admin.ExecuteAsync(new RemoveSolutionComponentRequest
                { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Managed })));
            dump.Line("RemoveSolutionComponent: " + await SdkOutcomeAsync(() => admin.ExecuteAsync(new RemoveSolutionComponentRequest
                { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Solution })));
            foreach (var p in new object?[] { null, 1, "" })
                dump.Line($"PublishXml, ParameterXml {(p is null ? "null" : p.GetType().Name + " " + CoreDump.Quote(p.ToString()!))}: "
                          + await SdkOutcomeAsync(() => admin.ExecuteAsync(new OrganizationRequest("PublishXml") { ["ParameterXml"] = p })));
            dump.Line("PublishXml, ParameterXml in another casing (parameterxml): " + await SdkOutcomeAsync(() =>
                admin.ExecuteAsync(new OrganizationRequest("PublishXml") { ["parameterxml"] = ParameterXml })));
            dump.Line("PublishAllXml, an unknown parameter: " + await SdkOutcomeAsync(() => admin.ExecuteAsync(new OrganizationRequest("PublishAllXml") { ["Foo"] = 1 })));
            dump.Text.Append(await world.RowsAsync());
            foreach (var (who, objectId) in callers.Skip(1))
            {
                var service = TestServices.NewOrganizationService(kit.Services, objectId);
                foreach (var (label, call) in Calls()) dump.Line($"{label}, {who}: " + await SdkOutcomeAsync(() => call(service)));
            }
            dump.Text.Append(await world.RowsAsync());

            dump.Text.Append("=== MetadataOperations ===\n");
            var metadata = kit.Services.GetRequiredService<MetadataOperations>();
            var adminCaller = await TestServices.CallerAsync(kit.Services, fx.AdminObjectId);
            await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
            {
                var session = new DataSession(conn, null);
                foreach (var (label, request) in new (string, OrganizationRequest)[]
                         {
                             ("PublishXml", new PublishXmlRequest { ParameterXml = ParameterXml }), ("PublishAllXml", new PublishAllXmlRequest()),
                             ("AddSolutionComponent", new AddSolutionComponentRequest { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Solution }),
                             ("RemoveSolutionComponent", new RemoveSolutionComponentRequest { ComponentId = wr, ComponentType = WebResource, SolutionUniqueName = Solution }),
                         })
                    dump.Line(label + ", a session without a transaction: " + await SdkOutcomeAsync(() => metadata.ExecuteAsync(request, adminCaller, session, default)));
            }
            dump.Line("WhoAmI, not a metadata message: " + await SdkOutcomeAsync(() => metadata.ExecuteAsync(new OrganizationRequest("WhoAmI"), adminCaller, null, default)));
            dump.Line("a request without a name: " + await SdkOutcomeAsync(() => metadata.ExecuteAsync(new OrganizationRequest(), adminCaller, null, default)));
            dump.Line("PublishAllXml, a null caller: " + await SdkOutcomeAsync(() => metadata.ExecuteAsync(new PublishAllXmlRequest(), null!, null, default)));
            dump.Line("a null request: " + await SdkOutcomeAsync(() => metadata.ExecuteAsync((OrganizationRequest)null!, adminCaller, null, default)));
            dump.Text.Append(await world.RowsAsync());
        }
        finally
        {
            await world.ForgetAsync();
        }
        CoreDump.AssertGolden("faults.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Faults_are_todays));
    }

    // ==== Component_routes_send_only_door_messages ==================================================================================

    /// <summary>
    /// The four messages are names of <see cref="Xrmd.WebApi.ActionController"/>'s <c>DoorMessage</c> (so their routes send the model
    /// request) and each passes the filter of the organization service's model door: a request of that name with no parameter is never
    /// answered with the door's <see cref="NotSupportedException"/>. One POST of an option value operation (InsertOptionValue, for an
    /// unknown global choice), now on the door, answers what the SDK member answers for the same request (S.2f6c5b2, Decision 8); one of a
    /// solution operation (ImportSolution with <c>{}</c>, refused before any import), on the door too (S.2f6c5c, Decision 8): each
    /// answers the SDK member's fault (status, code and message) for the same request (S.2f6c5b1, Decision 5).
    /// </summary>
    [Fact]
    public async Task Component_routes_send_only_door_messages()
    {
        var clock = Stopwatch.StartNew();
        var enumType = typeof(Xrmd.WebApi.ActionController).GetNestedType("DoorMessage", System.Reflection.BindingFlags.NonPublic);
        enumType.Should().NotBeNull("ActionController names its door messages in one enum");
        Enum.GetNames(enumType!).Should().Contain(Messages, "ActionController sends these through ExecuteAsync(Request)");
        var service = TestServices.NewOrganizationService(fx.App.Services, fx.AdminObjectId);
        foreach (var name in Messages)
        {
            Exception? fault = null;
            try
            {
                await service.ExecuteAsync(new Xrmd.Model.Messages.Request { Name = name });
            }
            catch (Exception ex)
            {
                fault = Unwrap(ex);
            }
            (fault is NotSupportedException).Should().BeFalse("the door takes '{0}' (answered {1}: {2})", name, fault?.GetType().Name ?? "no fault", fault?.Message);
        }

        await using var kit = await StartAsync(fx);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        foreach (var (action, body, sdk) in new (string, string, OrganizationRequest)[]
                 {
                     ("InsertOptionValue", Raw(("OptionSetName", "new_f6c5bnosuch"), ("Label", JsonNode.Parse("""{ "LocalizedLabels": [{ "Label": "f6c5b", "LanguageCode": 1033 }] }"""))),
                         new OrganizationRequest("InsertOptionValue") { ["OptionSetName"] = "new_f6c5bnosuch", ["Label"] = TestHelpers.Label("f6c5b") }),
                     ("ImportSolution", "{}", new OrganizationRequest("ImportSolution")),
                 })
        {
            Exception? expected = null;
            try
            {
                await kit.Admin.ExecuteAsync(sdk);
            }
            catch (Exception ex)
            {
                expected = Unwrap(ex);
            }
            var x = expected.Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>(action).Which;
            var (status, text) = await dump.CaseAsync(action, HttpMethod.Post, Api + action, body, Json);
            ((int)status).Should().Be(x.HttpStatus, action);
            var error = JsonNode.Parse(text)?["error"];
            (error?["code"]?.GetValue<string>()).Should().Be(Xrmd.WebApi.ODataErrorMiddleware.FormatCode(x.ErrorCode), action);
            (error?["message"]?.GetValue<string>()).Should().Be(x.Message, action);
        }
        output.WriteLine(dump.Text.ToString());
        Timed(clock, nameof(Component_routes_send_only_door_messages));
    }
}
