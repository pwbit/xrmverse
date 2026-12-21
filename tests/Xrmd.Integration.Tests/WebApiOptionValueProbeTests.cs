using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;
using Xrmd.Security;
using Xrmd.Solution;
using Xrmd.Solution.Layers;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using Label = Microsoft.Xrm.Sdk.Label;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c5b2: the probes of two Web API operations of <see cref="Xrmd.WebApi.ActionController"/> (<c>POST InsertOptionValue</c> and
/// <c>UpdateOptionValue</c>) and of the same messages through the organization service's SDK member and <see cref="MetadataOperations"/>,
/// written on the code before those routes send their requests through the organization service's model door; the later work keeps
/// them green with the goldens unchanged. Each probe writes, per case, the request (method, path, the headers that matter) and the
/// answer (status, the headers the route sets, the body), then what the case reads behind it (the option set and the column as the Web
/// API reads them back, the <c>solutioncomponent</c> rows and the layers of the probe's components, or the calls the store is handed),
/// to its own file under <c>tests/fixtures/webapi-optionvalue-golden/</c> (<see cref="CoreDump.AssertGolden"/>: written once, never
/// rewritten). Every test runs on the shared organization with a table of its own (<c>new_f6c5b2opt</c>, made once if missing and
/// kept); its choice columns and global choice are made per test with fixed names and removed by name; every solution, layer, user and
/// role a probe makes has a fixed id and is removed by that id.
/// </summary>
[Collection("xrmd")]
public sealed class WebApiOptionValueProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "webapi-optionvalue-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Ns = "Microsoft.Dynamics.CRM";
    private const string Json = "application/json";
    private const string Ieee754 = "application/json; IEEE754Compatible=true";

    /// <summary>The two messages, in the order of the plan.</summary>
    internal static readonly string[] Messages = ["InsertOptionValue", "UpdateOptionValue"];

    /// <summary>The probe's table (user-owned, kept) and its String column (kept with it).</summary>
    internal const string Table = "new_f6c5b2opt", Text = "new_f6c5b2text";

    /// <summary>The probe's choice-bearing components, made per test with their baseline options and removed by name.</summary>
    internal const string Pick = "new_f6c5b2pick", Multi = "new_f6c5b2multi", Flag = "new_f6c5b2flag", Choice = "new_f6c5b2choice";

    /// <summary>The probe's unmanaged solution, made per test with a fixed id.</summary>
    internal const string Solution = "f6c5b2solution";

    /// <summary>The first value of an option added without one, and the two baseline options of each choice.</summary>
    internal const int One = 100000000, Two = 100000001;

    /// <summary>A system table's choice: the target only of cases that leave it unchanged, sent as the members.</summary>
    internal const string SystemTable = "systemuser", SystemChoice = "statuscode";

    private static readonly SemaphoreSlim TableLock = new(1, 1);

    // ==== ids =======================================================================================================================

    /// <summary>A fixed id: <c>d0d0d0d0-0000-4000-8000-00f6c5b2{n:D4}</c> (answers, rows and store calls 0 to 999, faults 1000 to 2999).</summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-00f6c5b2{n:D4}"));

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    private static string InList(IEnumerable<Guid> ids)
    {
        var list = ids.Select(i => "'" + i.ToString("D") + "'").ToList();
        return list.Count == 0 ? "NULL" : string.Join(", ", list);
    }

    // ==== the table =================================================================================================================

    /// <summary><see cref="Table"/> (user-owned, primary name <c>new_name</c>) with <see cref="Text"/>; made once if missing and kept.</summary>
    internal static async Task EnsureTableAsync(CoreScenarioKit kit)
    {
        await TableLock.WaitAsync();
        try
        {
            var admin = kit.Admin;
            if (kit.Store.GetTable(Table) is null)
            {
                var entity = TestHelpers.Entity(Table, Table, "F6c5b2 options");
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
            if (kit.Store.GetTable(Table)?.Attributes?.Any(a => a.LogicalName == Text) != true)
                await admin.ExecuteAsync(new CreateAttributeRequest
                {
                    EntityName = Table,
                    Attribute = new StringAttributeMetadata
                    {
                        LogicalName = Text, SchemaName = "new_F6c5b2Text", MaxLength = 100, DisplayName = TestHelpers.Label("Text"),
                        RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                    },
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
        kit.Name(Xrmd.Metadata.SystemSeed.ActiveSolutionId, "Active");
        return kit;
    }

    /// <summary>The privileges of <c>f6c5b2 customizer</c>.</summary>
    internal static (string, DepthMask)[] CustomizerPrivileges =>
    [
        (PrivilegeNames.WriteOptionSet, DepthMask.Global), (PrivilegeNames.WriteAttribute, DepthMask.Global), ("prvReadAttribute", DepthMask.Global),
        ("prvReadOptionSet", DepthMask.Global), ("prvWriteSolution", DepthMask.Global),
    ];

    /// <summary>The privileges of <c>f6c5b2 choices</c>: <c>prvWriteOptionSet</c> with the reads.</summary>
    internal static (string, DepthMask)[] ChoicesPrivileges =>
        [(PrivilegeNames.WriteOptionSet, DepthMask.Global), ("prvReadAttribute", DepthMask.Global), ("prvReadOptionSet", DepthMask.Global)];

    /// <summary>The privileges of <c>f6c5b2 reader</c>: the reads only.</summary>
    internal static (string, DepthMask)[] ReaderPrivileges => [("prvReadAttribute", DepthMask.Global), ("prvReadOptionSet", DepthMask.Global)];

    internal static Label Lbl(string text, int language = 1033) => new(text, language);

    internal static Label Lbl2(string text, string other) => new() { LocalizedLabels = { new LocalizedLabel(text, 1033), new LocalizedLabel(other, 1036) } };

    /// <summary>The two baseline options of each choice: One (1033 and 1036 labels), Two (a description and a colour).</summary>
    private static OptionMetadata[] Baseline() =>
    [
        new(Lbl2("One", "Un"), One),
        new(Lbl("Two"), Two) { Description = Lbl("Second"), Color = "#00FF00" },
    ];

    // ==== the world of a test =======================================================================================================

    /// <summary>
    /// The fixed ids of one test, from <paramref name="first"/> to <paramref name="last"/> (a test that runs past the end of its range
    /// fails), each named by role when it is taken; the probe's components and solution, and the principals the cleanup removes by id.
    /// </summary>
    internal sealed class World(CoreScenarioKit kit, int first, int last)
    {
        private readonly int _first = first;
        private int _next = first;

        public List<Guid> Users { get; } = [];
        public List<Guid> Roles { get; } = [];

        /// <summary>The probe's components by object id, with their role (the order of a rows dump).</summary>
        public SortedDictionary<string, (Guid Id, int Type)> Objects { get; } = new(StringComparer.Ordinal);

        public Guid SolutionId { get; private set; }
        public Guid LayerSolutionId { get; private set; }
        public Guid ChoiceId { get; private set; }

        /// <summary>The stored definition of the kept table's <c>statuscode</c> as the test found it, set back by <see cref="RestoreStatusAsync"/>.</summary>
        private string? _status;

        public Guid Take(string role)
        {
            if (_next > last)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Fixed id {_next} is past the end of the test's range ({last})."));
            var id = Fixed(_next++);
            kit.Name(id, role);
            return id;
        }

        private void Object(Guid id, string role, int type)
        {
            Objects[role] = (id, type);
            kit.Name(id, role);
        }

        /// <summary>
        /// The probe's components: the kept table and its columns (named by role), the per-test columns <see cref="Pick"/>,
        /// <see cref="Multi"/> and <see cref="Flag"/> and the global choice <see cref="Choice"/> with their baseline options, the
        /// solution, and the id of the owner of a laid managed layer.
        /// </summary>
        public async Task ArrangeAsync()
        {
            var admin = kit.Admin;
            await admin.ExecuteAsync(new CreateOptionSetRequest
            {
                OptionSet = new OptionSetMetadata(new OptionMetadataCollection(Baseline()))
                {
                    Name = Choice, DisplayName = TestHelpers.Label("F6c5b2 choice"), IsGlobal = true, OptionSetType = OptionSetType.Picklist,
                },
            });
            await admin.ExecuteAsync(new CreateAttributeRequest
            {
                EntityName = Table,
                Attribute = new PicklistAttributeMetadata
                {
                    LogicalName = Pick, SchemaName = "new_F6c5b2Pick", DisplayName = TestHelpers.Label("Pick"),
                    RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                    OptionSet = new OptionSetMetadata(new OptionMetadataCollection(Baseline())) { IsGlobal = false, OptionSetType = OptionSetType.Picklist },
                },
            });
            await admin.ExecuteAsync(new CreateAttributeRequest
            {
                EntityName = Table,
                Attribute = new MultiSelectPicklistAttributeMetadata
                {
                    LogicalName = Multi, SchemaName = "new_F6c5b2Multi", DisplayName = TestHelpers.Label("Multi"),
                    RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                    OptionSet = new OptionSetMetadata(new OptionMetadataCollection(Baseline())) { IsGlobal = false, OptionSetType = OptionSetType.Picklist },
                },
            });
            await admin.ExecuteAsync(new CreateAttributeRequest
            {
                EntityName = Table,
                Attribute = new BooleanAttributeMetadata
                {
                    LogicalName = Flag, SchemaName = "new_F6c5b2Flag", DisplayName = TestHelpers.Label("Flag"),
                    RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                    OptionSet = new BooleanOptionSetMetadata(new OptionMetadata(Lbl("Yes"), 1), new OptionMetadata(Lbl("No"), 0)),
                },
            });

            var table = kit.Store.GetTable(Table)!;
            Object(table.MetadataId!.Value, "table", ComponentType.Entity);
            foreach (var column in table.Attributes!.Where(a => a.LogicalName is Text or Pick or Multi or Flag or "statuscode" or "statecode"))
                Object(column.MetadataId!.Value, "column " + column.LogicalName, ComponentType.Attribute);
            ChoiceId = kit.Store.GetAllChoiceSets().First(c => c.Name == Choice).MetadataId!.Value;
            Object(ChoiceId, "choice", ComponentType.OptionSet);

            var publisher = (Guid)(await kit.ScalarAsync($"SELECT publisherid FROM data.publisher WHERE uniquename = '{TestPublishers.All[0].UniqueName}'"))!;
            kit.Name(publisher, "publisher");
            SolutionId = Take(Solution);
            await admin.CreateAsync(new Entity("solution", SolutionId)
            {
                ["uniquename"] = Solution, ["friendlyname"] = Solution, ["version"] = "1.0.0.0", ["publisherid"] = new EntityReference("publisher", publisher),
            });
            LayerSolutionId = Take("managed layer owner");

            _status = (string?)await kit.ScalarAsync(
                $"SELECT definition FROM meta.attribute WHERE entity_logical_name = '{Table}' AND logical_name = 'statuscode'");
        }

        /// <summary>A Managed layer of the probe's own on a component (no import): <c>IsCustomizable</c> 0 or 1 in its element.</summary>
        public async Task LayAsync(string role, string element, bool customizable)
        {
            var (id, type) = Objects[role];
            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                xml = $"<ImportExportXml><{element}><IsCustomizable>{(customizable ? 1 : 0)}</IsCustomizable></{element}></ImportExportXml>",
                files = new Dictionary<string, string>(),
            });
            await TestEntities.InSessionAsync(kit.ConnectionString, s => kit.Services.GetRequiredService<ComponentLayerStore>().UpsertAsync(s,
                new ComponentLayer(type, id, LayerSolutionId, ComponentLayerStore.Order(9, 0), LayerKind.Managed, payload), default));
        }

        /// <summary>Removes every layer of the probe's components (a laid managed layer and the Active markers a write left).</summary>
        public Task UnlayAsync() =>
            kit.ExecAsync($"DELETE FROM meta.component_layer WHERE object_id IN ({InList(Objects.Values.Select(o => o.Id))}) OR solution_id = '{LayerSolutionId:D}'");

        /// <summary>A user with a role of its own holding <paramref name="privileges"/>; returns its object id.</summary>
        public async Task<Guid> UserAsync(string name, params (string, DepthMask)[] privileges)
        {
            var id = Take(name);
            var oid = Take(name + " object id");
            Users.Add(id);
            await WebApiRelationProbeTests.UserAsync(kit, id, oid, name);
            var roleId = Take(name + " role");
            Roles.Add(roleId);
            await WebApiRelationProbeTests.RoleAsync(kit, roleId, name + " role", privileges);
            await SecurityTestHelper.AssignRoleAsync(kit.ConnectionString, kit.Cache, id, roleId, false);
            return oid;
        }

        /// <summary>The callers of a test: the administrator, the three members and the non-member.</summary>
        public async Task<(string Who, Guid ObjectId)[]> CallersAsync(XrmdFixture fx) =>
        [
            ("the administrator", fx.AdminObjectId),
            ("f6c5b2 customizer", await UserAsync("f6c5b2 customizer", CustomizerPrivileges)),
            ("f6c5b2 choices", await UserAsync("f6c5b2 choices", ChoicesPrivileges)),
            ("f6c5b2 reader", await UserAsync("f6c5b2 reader", ReaderPrivileges)),
            ("the non-member", NonMember),
        ];

        /// <summary>
        /// Sets the kept table's <c>statuscode</c> back to what the test found, in SQL (an option's description cannot be removed, nor an
        /// absent one restored, through the server), reloads the metadata cache, and removes the <c>Default</c> row a write gave it.
        /// </summary>
        public async Task RestoreStatusAsync()
        {
            if (_status is null) return;
            var statusId = Objects["column statuscode"].Id;
            await TestSql.ExecAsync(kit.ConnectionString, "UPDATE meta.attribute SET definition = @d WHERE metadata_id = @id", ("@d", _status), ("@id", statusId));
            await kit.Store.LoadAsync();
            await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.solutioncomponent WHERE objectid = @id AND solutionid = @default",
                ("@id", statusId), ("@default", Xrmd.Metadata.SystemSeed.DefaultSolutionId));
        }

        /// <summary>Removes what a run that was stopped may have left: the test's fixed-id range, the per-test components by name.</summary>
        public Task ForgetRangeAsync()
        {
            var all = Enumerable.Range(_first, last - _first + 1).Select(Fixed).ToList();
            return ForgetIdsAsync(all, all, all);
        }

        /// <summary>Removes the world's solution, layers, components and principals, each in a step of its own.</summary>
        public Task ForgetAsync()
        {
            var taken = Enumerable.Range(_first, _next - _first).Select(Fixed).ToList();
            return ForgetIdsAsync(taken, Users, Roles);
        }

        private Task ForgetIdsAsync(List<Guid> ids, IReadOnlyCollection<Guid> users, IReadOnlyCollection<Guid> roles)
        {
            var inList = InList(ids);
            var kept = kit.Store.GetTable(Table)?.Attributes?.Where(a => a.LogicalName is Text or "statuscode" or "statecode" or "new_name")
                .Select(a => a.MetadataId!.Value).Append(kit.Store.GetTable(Table)!.MetadataId!.Value).ToList() ?? [];
            return StepsAsync(
                // solutioncomponent is not written through the service (system table): the rows of the probe's solution go in SQL.
                () => kit.ExecAsync($"DELETE FROM data.solutioncomponent WHERE solutionid IN ({inList})"),
                () => kit.ExecAsync($"DELETE FROM data.solution WHERE solutionid IN ({inList})"),
                () => kit.ExecAsync($"DELETE FROM meta.component_layer WHERE solution_id IN ({inList}) OR object_id IN ({InList(kept)})"),
                async () =>
                {
                    foreach (var column in new[] { Pick, Multi, Flag })
                        if (kit.Store.GetTable(Table)?.Attributes?.Any(a => a.LogicalName == column) == true)
                            await kit.Admin.ExecuteAsync(new DeleteAttributeRequest { EntityLogicalName = Table, LogicalName = column });
                },
                async () =>
                {
                    if (kit.Store.GetAllChoiceSets().Any(c => c.Name == Choice)) await kit.Admin.ExecuteAsync(new DeleteOptionSetRequest { Name = Choice });
                },
                () => WebApiRelationProbeTests.ForgetPrincipalsAsync(kit, users, roles, []));
        }

        /// <summary>
        /// The <c>solutioncomponent</c> rows of the probe's components outside <c>Default</c> (solution by role, component,
        /// <c>componenttype</c>, <c>rootcomponentbehavior</c>), then the probe's components <c>Default</c> holds, then the layers of the
        /// probe's components (owner by role, component, <c>component_type</c>, a payload or none), ordered by component role.
        /// </summary>
        public async Task<string> RowsAsync()
        {
            var byId = Objects.ToDictionary(o => o.Value.Id, o => o.Key);
            var inList = InList(byId.Keys);
            string Of(object? id) => id is Guid g && byId.TryGetValue(g, out var role) ? role : "another component";
            string SolutionOf(object? id) => id is Guid g
                ? g == SolutionId ? Solution : g == Xrmd.Metadata.SystemSeed.DefaultSolutionId ? "Default" : g == Xrmd.Metadata.SystemSeed.ActiveSolutionId
                    ? "Active" : g == LayerSolutionId ? "managed layer owner" : "another solution"
                : "null";
            var lines = new List<string>();
            var inDefault = new List<string>();
            foreach (var r in await TestSql.RowsAsync(kit.ConnectionString,
                         $"SELECT solutionid, objectid, componenttype, rootcomponentbehavior FROM data.solutioncomponent WHERE objectid IN ({inList})"))
            {
                var solution = SolutionOf(r[0]);
                if (solution == "Default") inDefault.Add(Of(r[1]) + " (" + Cell(r[2]) + ")");
                else lines.Add($"    {Of(r[1])}: {solution}, componenttype {Cell(r[2])}, rootcomponentbehavior {Cell(r[3])}");
            }
            var layers = new List<string>();
            foreach (var r in await TestSql.RowsAsync(kit.ConnectionString,
                         $"SELECT object_id, solution_id, component_type, payload FROM meta.component_layer WHERE object_id IN ({inList})"))
                layers.Add($"    layer {Of(r[0])}: {SolutionOf(r[1])}, component_type {Cell(r[2])}, {(r[3] is null or DBNull ? "no payload" : "a payload")}");
            lines.Sort(StringComparer.Ordinal);
            inDefault.Sort(StringComparer.Ordinal);
            layers.Sort(StringComparer.Ordinal);
            var text = new StringBuilder("  rows:\n");
            foreach (var line in lines) text.Append(line).Append('\n');
            text.Append("    Default: ").Append(string.Join(", ", inDefault)).Append('\n');
            foreach (var line in layers) text.Append(line).Append('\n');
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

    private static Task StepsAsync(params Func<Task>[] steps) => WebApiRecordProbeTests.StepsAsync(steps);

    // ==== shared pieces =============================================================================================================

    /// <summary>The golden text: the normalisation of <see cref="WebApiFileProbeTests.Normalize"/> (the base URL, dates, etags, versions, ids by role).</summary>
    private string Normalize(CoreScenarioKit kit, string text) => new WebApiFileProbeTests(fx, output).Normalize(kit, text);

    private void Timed(Stopwatch clock, string test) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{test}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));

    /// <summary>A JSON object of <paramref name="members"/> in their order, a name given twice kept twice (a body no serializer writes).</summary>
    private static string Raw(params (string Name, JsonNode? Value)[] members) =>
        "{" + string.Join(",", members.Select(m => JsonValue.Create(m.Name)!.ToJsonString() + ":" + (m.Value?.ToJsonString() ?? "null"))) + "}";

    /// <summary>A <c>Microsoft.Dynamics.CRM.Label</c> body with one localized label per (text, language).</summary>
    private static JsonObject L(params (string Text, int Language)[] labels) =>
        new() { ["LocalizedLabels"] = new JsonArray([.. labels.Select(l => (JsonNode)new JsonObject { ["Label"] = l.Text, ["LanguageCode"] = l.Language })]) };

    private static JsonObject L(string text) => L((text, 1033));

    /// <summary>The outcome of an SDK call on one line: the response's type, its <c>ResponseName</c> and its results; or the fault.</summary>
    private static Task<string> SdkOutcomeAsync(Func<Task<OrganizationResponse>> call) => WebApiUnboundProbeTests.SdkOutcomeAsync(call);

    /// <summary>The Web API read of a component of the probe: the global choice, or a column cast to its type with its option set.</summary>
    private static string ReadPath(string role)
    {
        if (role == "choice") return $"{Api}GlobalOptionSetDefinitions(Name='{Choice}')";
        var name = role["column ".Length..];
        var cast = name switch
        {
            Pick => "PicklistAttributeMetadata", Multi => "MultiSelectPicklistAttributeMetadata", Flag => "BooleanAttributeMetadata",
            "statuscode" => "StatusAttributeMetadata", "statecode" => "StateAttributeMetadata", _ => "StringAttributeMetadata",
        };
        return $"{Api}EntityDefinitions(LogicalName='{Table}')/Attributes(LogicalName='{name}')/{Ns}.{cast}" + (name == Text ? "" : "?$expand=OptionSet");
    }

    /// <summary>What the Web API reads back of the component <paramref name="role"/> (as the administrator), on one line.</summary>
    private async Task<string> ReadAsync(HttpClient client, string role)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ReadPath(role));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        var body = await response.Content.ReadAsStringAsync();
        return $"  read {role}: {I((int)response.StatusCode)} {body}\n";
    }

    /// <summary>The targets of the cases: the global choice, the Picklist, the MultiSelectPicklist and (update only) the kept <c>statuscode</c>.</summary>
    internal static (string Name, string Role, bool InsertToo, (string, JsonNode?)[] Parameters)[] Targets() =>
    [
        ("the global choice", "choice", true, [("OptionSetName", Choice)]),
        ("the Picklist", "column " + Pick, true, [("EntityLogicalName", Table), ("AttributeLogicalName", Pick)]),
        ("the MultiSelectPicklist", "column " + Multi, true, [("EntityLogicalName", Table), ("AttributeLogicalName", Multi)]),
        ("the kept statuscode", "column statuscode", false, [("EntityLogicalName", Table), ("AttributeLogicalName", "statuscode")]),
    ];

    /// <summary>
    /// The cases of Review Focus 1 on one target, each a label and a body: InsertOptionValue (when <paramref name="insertToo"/>) without
    /// <c>Value</c>, with one, again without it, with a value already used, with a <c>Description</c>, a colour in upper and lower case, an
    /// empty colour, with <c>SolutionUniqueName</c>; UpdateOptionValue of <paramref name="value"/>: the label with <c>MergeLabels</c> true
    /// (the second language kept), false (dropped), true again (added back), left out, the description, the colour, the colour cleared
    /// (<c>null</c>), with <c>SolutionUniqueName</c>.
    /// </summary>
    private static IEnumerable<(string Label, string Action, string Body)> WriteCases((string, JsonNode?)[] target, bool insertToo, int value)
    {
        string B(params (string, JsonNode?)[] more) => Raw([.. target, .. more]);
        if (insertToo)
        {
            yield return ("InsertOptionValue without Value", "InsertOptionValue", B(("Label", L("Three"))));
            yield return ("InsertOptionValue with Value 100000050", "InsertOptionValue", B(("Value", 100000050), ("Label", L("Fifty"))));
            yield return ("InsertOptionValue without Value after the highest", "InsertOptionValue", B(("Label", L("Fifty-one"))));
            yield return ("InsertOptionValue with a value already used", "InsertOptionValue", B(("Value", One), ("Label", L("Again"))));
            yield return ("InsertOptionValue with a Description", "InsertOptionValue", B(("Label", L("Described")), ("Description", L(("Said", 1033), ("Dit", 1036)))));
            yield return ("InsertOptionValue with a colour in upper case", "InsertOptionValue", B(("Label", L("Upper")), ("Color", "#AABBCC")));
            yield return ("InsertOptionValue with a colour in lower case", "InsertOptionValue", B(("Label", L("Lower")), ("Color", "#aabbcc")));
            yield return ("InsertOptionValue with an empty colour", "InsertOptionValue", B(("Label", L("Plain")), ("Color", "")));
            yield return ("InsertOptionValue with SolutionUniqueName", "InsertOptionValue", B(("Label", L("Solution")), ("SolutionUniqueName", Solution)));
        }
        yield return ("UpdateOptionValue, the label with MergeLabels true (the second language kept)", "UpdateOptionValue",
            B(("Value", value), ("Label", L("Uno")), ("MergeLabels", true)));
        yield return ("UpdateOptionValue, the label with MergeLabels false (the second language dropped)", "UpdateOptionValue",
            B(("Value", value), ("Label", L("Single")), ("MergeLabels", false)));
        yield return ("UpdateOptionValue, the label with MergeLabels true (a second language added)", "UpdateOptionValue",
            B(("Value", value), ("Label", L(("Seul", 1036))), ("MergeLabels", true)));
        yield return ("UpdateOptionValue, the label without MergeLabels", "UpdateOptionValue", B(("Value", value), ("Label", L("Ein"))));
        yield return ("UpdateOptionValue, the description", "UpdateOptionValue", B(("Value", value), ("Description", L("Told")), ("MergeLabels", true)));
        yield return ("UpdateOptionValue, the colour", "UpdateOptionValue", B(("Value", value), ("Color", "#123456"), ("MergeLabels", true)));
        yield return ("UpdateOptionValue, the colour cleared (Color null)", "UpdateOptionValue", B(("Value", value), ("Color", null), ("MergeLabels", true)));
        yield return ("UpdateOptionValue with SolutionUniqueName", "UpdateOptionValue",
            B(("Value", value), ("Label", L("Kept")), ("MergeLabels", true), ("SolutionUniqueName", Solution)));
    }

    /// <summary>The SDK requests of Review Focus 1 on one target: the cases of <see cref="WriteCases"/> as typed requests, then the colour set and cleared with <c>""</c>.</summary>
    internal static IEnumerable<(string Label, OrganizationRequest Request)> SdkWriteCases(string? optionSetName, string? column, bool insertToo, int value)
    {
        T On<T>(T request) where T : OrganizationRequest
        {
            if (optionSetName is not null) request["OptionSetName"] = optionSetName;
            else
            {
                request["EntityLogicalName"] = Table;
                request["AttributeLogicalName"] = column;
            }
            return request;
        }
        InsertOptionValueRequest Insert(string text, int? given = null, Label? description = null, string? color = null, string? solution = null)
        {
            var request = On(new InsertOptionValueRequest { Label = Lbl(text) });
            if (given is not null) request.Value = given;
            if (description is not null) request.Description = description;
            if (color is not null) request["Color"] = color;
            if (solution is not null) request.SolutionUniqueName = solution;
            return request;
        }
        UpdateOptionValueRequest Update(Label? label = null, bool? merge = true, Label? description = null, object? color = null, string? solution = null, bool clear = false)
        {
            var request = On(new OrganizationRequest("UpdateOptionValue") { ["Value"] = value });
            var typed = new UpdateOptionValueRequest { Parameters = request.Parameters };
            if (label is not null) typed.Label = label;
            if (merge is not null) typed.MergeLabels = merge.Value;
            if (description is not null) typed.Description = description;
            if (color is not null || clear) typed["Color"] = color;
            if (solution is not null) typed.SolutionUniqueName = solution;
            return typed;
        }
        if (insertToo)
        {
            yield return ("InsertOptionValue without Value", Insert("Three"));
            yield return ("InsertOptionValue with Value 100000050", Insert("Fifty", 100000050));
            yield return ("InsertOptionValue without Value after the highest", Insert("Fifty-one"));
            yield return ("InsertOptionValue with a value already used", Insert("Again", One));
            yield return ("InsertOptionValue with a Description", Insert("Described", description: Lbl2("Said", "Dit")));
            yield return ("InsertOptionValue with a colour in upper case", Insert("Upper", color: "#AABBCC"));
            yield return ("InsertOptionValue with a colour in lower case", Insert("Lower", color: "#aabbcc"));
            yield return ("InsertOptionValue with an empty colour", Insert("Plain", color: ""));
            yield return ("InsertOptionValue with SolutionUniqueName", Insert("Solution", solution: Solution));
        }
        yield return ("UpdateOptionValue, the label with MergeLabels true (the second language kept)", Update(Lbl("Uno")));
        yield return ("UpdateOptionValue, the label with MergeLabels false (the second language dropped)", Update(Lbl("Single"), false));
        yield return ("UpdateOptionValue, the label with MergeLabels true (a second language added)", Update(Lbl("Seul", 1036)));
        yield return ("UpdateOptionValue, the label without MergeLabels", Update(Lbl("Ein"), null));
        yield return ("UpdateOptionValue, the description", Update(description: Lbl("Told")));
        yield return ("UpdateOptionValue, the colour", Update(color: "#123456"));
        yield return ("UpdateOptionValue, the colour cleared (Color \"\")", Update(color: ""));
        yield return ("UpdateOptionValue, the colour set again", Update(color: "#654321"));
        yield return ("UpdateOptionValue, the colour cleared (Color null)", Update(clear: true));
        yield return ("UpdateOptionValue with SolutionUniqueName", Update(Lbl("Kept"), solution: Solution));
    }

    // ==== Answers_are_todays ========================================================================================================

    /// <summary>
    /// <c>answers.txt</c>. Section <c>http</c>: the two operations as the administrator and as each member (the global choice, the Picklist,
    /// the MultiSelectPicklist and the kept <c>statuscode</c>; an instance annotation, <c>IEEE754Compatible=true</c>, a <c>Label</c> with
    /// <c>@odata.type</c>, every parameter, the parameters in another order, a colour cleared). Section <c>organization service</c>: the same
    /// messages through
    /// <see cref="OrganizationServiceSdk.ExecuteAsync(OrganizationService, OrganizationRequest, CancellationToken)"/> (typed requests, as
    /// the schema
    /// tools build them, plain requests, names in other casings, as each member) and through <see cref="MetadataOperations"/>' SDK member
    /// (no session, a caller's session rolled back and one committed, <see cref="Caller.Internal"/>, a managed layer of the probe's own laid
    /// on the global choice and the Picklist, as each member), each answer as response type, <c>ResponseName</c> and results.
    /// </summary>
    [Fact]
    public async Task Answers_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 0, 299);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await world.ForgetRangeAsync();
        try
        {
            await world.ArrangeAsync();
            var members = (await world.CallersAsync(fx)).Take(4).ToArray();
            (string, JsonNode?)[] global = [("OptionSetName", Choice)];
            (string, JsonNode?)[] Column(string name) => [("EntityLogicalName", Table), ("AttributeLogicalName", name)];

            dump.Section("http");
            var index = 0;
            foreach (var (who, objectId) in members)
            {
                dump.Text.Append("=== as ").Append(who).Append(" ===\n");
                var as_ = objectId == fx.AdminObjectId ? null : who;
                var given = 100000100 + 10 * index++;
                Task Post(string label, string action, string? body, string contentType = Json) =>
                    dump.CaseAsync(label, HttpMethod.Post, Api + action, body, body is null ? null : contentType, objectId, as_);
                await Post("InsertOptionValue, the global choice", "InsertOptionValue", Raw([.. global, ("Label", L("A"))]));
                await Post("InsertOptionValue, IEEE754Compatible=true", "InsertOptionValue", Raw([.. global, ("Label", L("B"))]), Ieee754);
                await Post("InsertOptionValue, an instance annotation", "InsertOptionValue", Raw([("@odata.context", "f6c5b2"), .. global, ("Label", L("C"))]));
                var typedLabel = L("D");
                typedLabel["@odata.type"] = $"{Ns}.Label";
                await Post("InsertOptionValue, a Label with @odata.type", "InsertOptionValue", Raw([.. global, ("Label", typedLabel)]));
                await Post("InsertOptionValue, every parameter", "InsertOptionValue", Raw(("Color", "#0A0B0C"), ("OptionSetName", Choice), ("ExternalValue", null),
                    ("IsHidden", false), ("Value", given), ("Label", L("E")), ("Description", L("Every")), ("ParentValues", new JsonArray()), ("SolutionUniqueName", Solution)));
                await Post("InsertOptionValue, the parameters in another order", "InsertOptionValue", Raw(("Label", L("F")), ("OptionSetName", Choice)));
                await Post("InsertOptionValue, the Picklist", "InsertOptionValue", Raw([.. Column(Pick), ("Label", L("G"))]));
                await Post("InsertOptionValue, the MultiSelectPicklist", "InsertOptionValue", Raw([.. Column(Multi), ("Label", L("H"))]));
                await Post("UpdateOptionValue, the global choice", "UpdateOptionValue", Raw([.. global, ("Value", One), ("Label", L("One")), ("MergeLabels", true)]));
                await Post("UpdateOptionValue, IEEE754Compatible=true", "UpdateOptionValue",
                    Raw([.. global, ("Value", One), ("Label", L("One")), ("MergeLabels", true)]), Ieee754);
                await Post("UpdateOptionValue, an instance annotation", "UpdateOptionValue",
                    Raw([("@odata.context", "f6c5b2"), .. global, ("Value", One), ("Label", L("One")), ("MergeLabels", true)]));
                await Post("UpdateOptionValue, every parameter", "UpdateOptionValue", Raw(("Color", "#0A0B0C"), ("OptionSetName", Choice), ("ExternalValue", null),
                    ("IsHidden", false), ("Value", Two), ("Label", L("Two")), ("Description", L("Second")), ("MergeLabels", true), ("ParentValues", new JsonArray()),
                    ("SolutionUniqueName", Solution)));
                await Post("UpdateOptionValue, the colour cleared", "UpdateOptionValue", Raw([.. global, ("Value", Two), ("Color", null), ("MergeLabels", true)]));
                await Post("UpdateOptionValue, the Picklist", "UpdateOptionValue", Raw([.. Column(Pick), ("Value", One), ("Label", L("One")), ("MergeLabels", true)]));
                await Post("UpdateOptionValue, the MultiSelectPicklist", "UpdateOptionValue",
                    Raw([.. Column(Multi), ("Value", One), ("Color", "#ABCDEF"), ("MergeLabels", true)]));
                await Post("UpdateOptionValue, the kept statuscode", "UpdateOptionValue",
                    Raw([.. Column("statuscode"), ("Value", 1), ("Label", L("Active")), ("MergeLabels", true)]));
                dump.Text.Append(await world.RowsAsync());
                await world.RestoreStatusAsync();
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
            await SdkAsync("InsertOptionValue, the typed request, the global choice", () => admin.ExecuteAsync(new InsertOptionValueRequest { OptionSetName = Choice, Label = Lbl("I") }));
            await SdkAsync("InsertOptionValue, the typed request, the Picklist", () => admin.ExecuteAsync(new InsertOptionValueRequest
                { EntityLogicalName = Table, AttributeLogicalName = Pick, Label = Lbl("I") }));
            await SdkAsync("InsertOptionValue, the typed request as the schema diff builds it (a global choice, a value)", () => admin.ExecuteAsync(
                new InsertOptionValueRequest { OptionSetName = Choice, Value = 100000200, Label = Lbl("J") }));
            await SdkAsync("InsertOptionValue, the typed request as the schema diff builds it (a column, a value)", () => admin.ExecuteAsync(
                new InsertOptionValueRequest { EntityLogicalName = Table, AttributeLogicalName = Multi, Value = 100000200, Label = Lbl("J") }));
            await SdkAsync("InsertOptionValue, the typed request as the migration import builds it (OptionSetName null, a column)", () => admin.ExecuteAsync(
                new InsertOptionValueRequest { Value = 100000201, Label = Lbl("K"), OptionSetName = null, EntityLogicalName = Table, AttributeLogicalName = Pick }));
            await SdkAsync("UpdateOptionValue, the typed request, the global choice", () => admin.ExecuteAsync(new UpdateOptionValueRequest
                { OptionSetName = Choice, Value = One, Label = Lbl("One"), MergeLabels = true }));
            await SdkAsync("UpdateOptionValue, the typed request, the MultiSelectPicklist", () => admin.ExecuteAsync(new UpdateOptionValueRequest
                { EntityLogicalName = Table, AttributeLogicalName = Multi, Value = One, Label = Lbl("One"), MergeLabels = true }));
            await SdkAsync("UpdateOptionValue, the typed request with no other property set", () => admin.ExecuteAsync(new UpdateOptionValueRequest { OptionSetName = Choice, Value = One }));
            await SdkAsync("InsertOptionValue, a plain request with Color", () => admin.ExecuteAsync(new OrganizationRequest("InsertOptionValue")
                { ["OptionSetName"] = Choice, ["Label"] = Lbl("L"), ["Color"] = "#010203" }));
            await SdkAsync("UpdateOptionValue, a plain request with Color empty", () => admin.ExecuteAsync(new OrganizationRequest("UpdateOptionValue")
                { ["OptionSetName"] = Choice, ["Value"] = Two, ["Color"] = "" }), rows: true);
            foreach (var name in new[] { "insertoptionvalue", "INSERTOPTIONVALUE", "insertOptionValue" })
                await SdkAsync(name + ", the name in another casing", () => admin.ExecuteAsync(new OrganizationRequest(name) { ["OptionSetName"] = Choice, ["Label"] = Lbl("M") }));
            foreach (var name in new[] { "updateoptionvalue", "UPDATEOPTIONVALUE", "updateOptionValue" })
                await SdkAsync(name + ", the name in another casing", () => admin.ExecuteAsync(new OrganizationRequest(name)
                    { ["OptionSetName"] = Choice, ["Value"] = One, ["Label"] = Lbl("One"), ["MergeLabels"] = true }));
            foreach (var (who, objectId) in members.Skip(1))
            {
                var service = TestServices.NewOrganizationService(kit.Services, objectId);
                await SdkAsync("InsertOptionValue, the global choice, " + who, () => service.ExecuteAsync(new InsertOptionValueRequest { OptionSetName = Choice, Label = Lbl("N") }));
                await SdkAsync("InsertOptionValue, the Picklist, " + who, () => service.ExecuteAsync(new InsertOptionValueRequest
                    { EntityLogicalName = Table, AttributeLogicalName = Pick, Label = Lbl("N") }));
                await SdkAsync("UpdateOptionValue, the global choice, " + who, () => service.ExecuteAsync(new UpdateOptionValueRequest
                    { OptionSetName = Choice, Value = One, Label = Lbl("One"), MergeLabels = true }));
                await SdkAsync("UpdateOptionValue, the Picklist, " + who, () => service.ExecuteAsync(new UpdateOptionValueRequest
                    { EntityLogicalName = Table, AttributeLogicalName = Pick, Value = One, Label = Lbl("One"), MergeLabels = true }));
                await SdkAsync("UpdateOptionValue, the kept statuscode, " + who, () => service.ExecuteAsync(new UpdateOptionValueRequest
                    { EntityLogicalName = Table, AttributeLogicalName = "statuscode", Value = 1, Label = Lbl("Active"), MergeLabels = true }), rows: true);
                await world.RestoreStatusAsync();
            }

            dump.Text.Append("=== MetadataOperations.ExecuteAsync(OrganizationRequest, …) ===\n");
            var metadata = kit.Services.GetRequiredService<MetadataOperations>();
            var adminCaller = await TestServices.CallerAsync(kit.Services, fx.AdminObjectId);
            await SdkAsync("InsertOptionValue, no session", () => metadata.ExecuteAsync(new InsertOptionValueRequest { OptionSetName = Choice, Label = Lbl("O") }, adminCaller, null, default));
            await SdkAsync("UpdateOptionValue, no session", () => metadata.ExecuteAsync(new UpdateOptionValueRequest
                { OptionSetName = Choice, Value = One, Label = Lbl("One"), MergeLabels = true }, adminCaller, null, default));
            await SdkAsync("UpdateOptionValue, no session, a value the choice does not have", () => metadata.ExecuteAsync(new UpdateOptionValueRequest
                { OptionSetName = Choice, Value = 7, MergeLabels = true }, adminCaller, null, default));
            await SdkAsync("insertoptionvalue, the name in another casing, no session", () => metadata.ExecuteAsync(new OrganizationRequest("insertoptionvalue")
                { ["EntityLogicalName"] = Table, ["AttributeLogicalName"] = Pick, ["Label"] = Lbl("O") }, adminCaller, null, default));
            await SdkAsync("UPDATEOPTIONVALUE, the name in another casing, no session", () => metadata.ExecuteAsync(new OrganizationRequest("UPDATEOPTIONVALUE")
                { ["EntityLogicalName"] = Table, ["AttributeLogicalName"] = Pick, ["Value"] = One, ["Color"] = "#0F0F0F" }, adminCaller, null, default), rows: true);
            foreach (var (label, commit) in new[] { ("rolled back", false), ("committed", true) })
            {
                await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
                await using var tx = await conn.BeginTransactionAsync();
                var session = new DataSession(conn, tx);
                await SdkAsync($"InsertOptionValue, a caller's session {label}, the global choice", () => metadata.ExecuteAsync(new InsertOptionValueRequest
                    { OptionSetName = Choice, Value = commit ? 100000301 : 100000300, Label = Lbl("Session " + label), SolutionUniqueName = Solution }, adminCaller, session, default));
                await SdkAsync($"InsertOptionValue, a caller's session {label}, the Picklist", () => metadata.ExecuteAsync(new InsertOptionValueRequest
                    { EntityLogicalName = Table, AttributeLogicalName = Pick, Value = commit ? 100000301 : 100000300, Label = Lbl("Session " + label), SolutionUniqueName = Solution },
                    adminCaller, session, default));
                await SdkAsync($"UpdateOptionValue, a caller's session {label}, the MultiSelectPicklist", () => metadata.ExecuteAsync(new UpdateOptionValueRequest
                    { EntityLogicalName = Table, AttributeLogicalName = Multi, Value = Two, Label = Lbl("Two " + label), MergeLabels = true, SolutionUniqueName = Solution },
                    adminCaller, session, default));
                await SdkAsync($"UpdateOptionValue, a caller's session {label}, a value the choice does not have", () => metadata.ExecuteAsync(new UpdateOptionValueRequest
                    { OptionSetName = Choice, Value = 7, MergeLabels = true }, adminCaller, session, default));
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
                foreach (var role in new[] { "choice", "column " + Pick, "column " + Multi }) dump.Text.Append(await ReadAsync(client, role));
                dump.Text.Append(await world.RowsAsync());
            }
            await SdkAsync("InsertOptionValue, Caller.Internal, no session", () => metadata.ExecuteAsync(new InsertOptionValueRequest
                { OptionSetName = Choice, Label = Lbl("Internal") }, Caller.Internal, null, default));
            await SdkAsync("UpdateOptionValue, Caller.Internal, no session", () => metadata.ExecuteAsync(new UpdateOptionValueRequest
                { EntityLogicalName = Table, AttributeLogicalName = Pick, Value = One, Label = Lbl("One"), MergeLabels = true }, Caller.Internal, null, default), rows: true);

            dump.Text.Append("=== a managed layer of the probe's own ===\n");
            foreach (var customizable in new[] { true, false })
            {
                await world.LayAsync("choice", "optionset", customizable);
                await world.LayAsync("column " + Pick, "attribute", customizable);
                dump.Line($"the managed layers laid on the choice and the Picklist, IsCustomizable {(customizable ? 1 : 0)}");
                dump.Text.Append(await world.RowsAsync());
                await SdkAsync("InsertOptionValue, Caller.Internal, the global choice", () => metadata.ExecuteAsync(new InsertOptionValueRequest
                    { OptionSetName = Choice, Label = Lbl("Layered internal") }, Caller.Internal, null, default));
                await SdkAsync("UpdateOptionValue, Caller.Internal, the Picklist", () => metadata.ExecuteAsync(new UpdateOptionValueRequest
                    { EntityLogicalName = Table, AttributeLogicalName = Pick, Value = One, Label = Lbl("One"), MergeLabels = true }, Caller.Internal, null, default), rows: true);
                await SdkAsync("InsertOptionValue, the administrator, the global choice", () => metadata.ExecuteAsync(new InsertOptionValueRequest
                    { OptionSetName = Choice, Label = Lbl("Layered") }, adminCaller, null, default));
                await SdkAsync("UpdateOptionValue, the administrator, the Picklist", () => metadata.ExecuteAsync(new UpdateOptionValueRequest
                    { EntityLogicalName = Table, AttributeLogicalName = Pick, Value = One, Label = Lbl("One"), MergeLabels = true }, adminCaller, null, default), rows: true);
                await dump.CaseAsync("InsertOptionValue over the Web API, the Picklist", HttpMethod.Post, Api + "InsertOptionValue",
                    Raw([.. Column(Pick), ("Label", L("Layered web"))]), Json);
                await dump.CaseAsync("UpdateOptionValue over the Web API, the global choice", HttpMethod.Post, Api + "UpdateOptionValue",
                    Raw([.. global, ("Value", One), ("Color", "#336699"), ("MergeLabels", true)]), Json);
                dump.Text.Append(await world.RowsAsync());
                await world.UnlayAsync();
            }

            foreach (var (who, objectId) in members.Skip(1))
            {
                var caller = await TestServices.CallerAsync(kit.Services, objectId);
                await SdkAsync("InsertOptionValue, no session, the global choice, " + who, () => metadata.ExecuteAsync(new InsertOptionValueRequest
                    { OptionSetName = Choice, Label = Lbl("P") }, caller, null, default));
                await SdkAsync("InsertOptionValue, no session, the Picklist, " + who, () => metadata.ExecuteAsync(new InsertOptionValueRequest
                    { EntityLogicalName = Table, AttributeLogicalName = Pick, Label = Lbl("P") }, caller, null, default));
                await SdkAsync("UpdateOptionValue, no session, the global choice, " + who, () => metadata.ExecuteAsync(new UpdateOptionValueRequest
                    { OptionSetName = Choice, Value = One, Label = Lbl("One"), MergeLabels = true }, caller, null, default));
                await SdkAsync("UpdateOptionValue, no session, the Picklist, " + who, () => metadata.ExecuteAsync(new UpdateOptionValueRequest
                    { EntityLogicalName = Table, AttributeLogicalName = Pick, Value = One, Label = Lbl("One"), MergeLabels = true }, caller, null, default), rows: true);
            }
            dump.Section("after the cases");
            foreach (var role in world.Objects.Keys.Where(r => r != "table")) dump.Text.Append(await ReadAsync(client, role));
        }
        finally
        {
            await StepsAsync(world.RestoreStatusAsync, world.UnlayAsync, world.ForgetAsync);
        }
        CoreDump.AssertGolden("answers.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Answers_are_todays));
    }

    // ==== Faults_are_todays =========================================================================================================

    /// <summary>One parameter of an operation: its valid value, a value of another JSON type and a first value for the "given twice" case.</summary>
    private sealed record Param(string Name, Func<JsonNode?> Valid, Func<JsonNode?> OtherType, Func<JsonNode?> First, string Annotation);

    /// <summary>
    /// The cases of an operation that differ from its valid body by one input: an unknown parameter; each parameter missing, null, of another
    /// JSON type, with an annotation, in another casing (its name in lower case) and given twice.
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

    /// <summary>The <c>Label</c> bodies of Review Focus 2, each with its label.</summary>
    private static IEnumerable<(string Label, JsonNode? Body)> LabelBodies()
    {
        yield return ("a string", "F");
        yield return ("{ LocalizedLabels: 5 }", new JsonObject { ["LocalizedLabels"] = 5 });
        yield return ("an array", new JsonArray());
        yield return ("no localized label", new JsonObject { ["LocalizedLabels"] = new JsonArray() });
        yield return ("LocalizedLabels null", new JsonObject { ["LocalizedLabels"] = null });
        yield return ("an empty object", new JsonObject());
        yield return ("a localized label without text", new JsonObject { ["LocalizedLabels"] = new JsonArray(new JsonObject { ["LanguageCode"] = 1033 }) });
        yield return ("a localized label with its text null", new JsonObject { ["LocalizedLabels"] = new JsonArray(new JsonObject { ["Label"] = null, ["LanguageCode"] = 1033 }) });
        yield return ("a localized label with an empty text", L(("", 1033)));
        yield return ("a localized label with LanguageCode 0", L(("F", 0)));
        yield return ("a localized label without LanguageCode", new JsonObject { ["LocalizedLabels"] = new JsonArray(new JsonObject { ["Label"] = "F" }) });
        yield return ("a localized label with LanguageCode a string", new JsonObject { ["LocalizedLabels"] = new JsonArray(new JsonObject { ["Label"] = "F", ["LanguageCode"] = "1033" }) });
        yield return ("a null localized label", new JsonObject { ["LocalizedLabels"] = new JsonArray((JsonNode?)null) });
        var user = L("F");
        user["UserLocalizedLabel"] = new JsonObject { ["Label"] = "U", ["LanguageCode"] = 1036 };
        yield return ("with a UserLocalizedLabel of another language", user);
        var managed = L("F");
        managed["IsManaged"] = true;
        yield return ("with IsManaged", managed);
        var id = L("F");
        id["MetadataId"] = "d0d0d0d0-0000-4000-8000-00f6c5b20999";
        yield return ("with MetadataId", id);
        var inner = new JsonObject
        {
            ["LocalizedLabels"] = new JsonArray(new JsonObject { ["Label"] = "F", ["LanguageCode"] = 1033, ["IsManaged"] = false, ["MetadataId"] = "d0d0d0d0-0000-4000-8000-00f6c5b20998", ["HasChanged"] = true }),
        };
        yield return ("a localized label with IsManaged, MetadataId and HasChanged", inner);
        var unknown = L("F");
        unknown["Foo"] = 1;
        yield return ("with an unknown property", unknown);
        var typed = L("F");
        typed["@odata.type"] = $"#{Ns}.Label";
        yield return ("with @odata.type", typed);
        yield return ("LocalizedLabels in another casing", new JsonObject { ["localizedlabels"] = new JsonArray(new JsonObject { ["Label"] = "F", ["LanguageCode"] = 1033 }) });
        yield return ("two languages", L(("F", 1033), ("G", 1036)));
        yield return ("a localized label of an unknown language", L(("F", 9999)));
        yield return ("UserLocalizedLabel only", new JsonObject { ["UserLocalizedLabel"] = new JsonObject { ["Label"] = "U", ["LanguageCode"] = 1033 } });
    }

    /// <summary>
    /// <c>faults.txt</c>. Section <c>http</c>: for each operation the valid request and the requests that differ from it by one input
    /// (<see cref="ByOne"/>), then the inputs of Review Focus 2 and 3 (the <c>Label</c> and <c>Description</c> bodies, <c>ParentValues</c>,
    /// <c>ExternalValue</c>, <c>IsHidden</c>, colours, the targets: both, neither, a String, Boolean, <c>statecode</c> and <c>statuscode</c>
    /// column, unknown table, column, choice and value, a system table's choice as the members), an empty object, no
    /// body, a body that is not JSON and the name in another casing, as each of the five callers. Section <c>batch</c>: each operation in a
    /// <c>$batch</c> change set and as a batch request outside one. Section <c>organization service</c>: through the SDK member, the two
    /// messages under the migration lock and in an open change set, the parameters of other CLR types and other cases, the typed requests
    /// as each other caller; through <see cref="MetadataOperations"/>, a session without a transaction. Section
    /// <c>other option value names</c>: DeleteOptionValue, OrderOption, InsertStatusValue and UpdateStateValue over the Web API and through the
    /// SDK member.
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
            var callers = await world.CallersAsync(fx);
            (string, JsonNode?)[] global = [("OptionSetName", Choice)];
            (string, JsonNode?)[] Column(string table, string name) => [("EntityLogicalName", table), ("AttributeLogicalName", name)];
            var next = 100001000;
            Param[] insert =
            [
                new("Color", () => "#112233", () => 5, () => "#445566", "Edm.String"),
                new("OptionSetName", () => Choice, () => 1, () => "new_f6c5b2nosuch", "Edm.String"),
                new("IsHidden", () => false, () => "false", () => true, "Edm.Boolean"),
                new("Value", () => next += 10, () => "100000999", () => 100000999, "Edm.Int32"),
                new("Label", () => L("F"), () => "F", () => L("E"), $"#{Ns}.Label"),
                new("Description", () => L("D"), () => 5, () => L("C"), $"#{Ns}.Label"),
                new("ParentValues", () => new JsonArray(), () => "x", () => new JsonArray(1), "Collection(Edm.Int32)"),
                new("SolutionUniqueName", () => Solution, () => 1, () => "f6c5b2nosuch", "Edm.String"),
            ];
            Param[] update =
            [
                new("Color", () => "#112233", () => 5, () => "#445566", "Edm.String"),
                new("OptionSetName", () => Choice, () => 1, () => "new_f6c5b2nosuch", "Edm.String"),
                new("IsHidden", () => false, () => "false", () => true, "Edm.Boolean"),
                new("Value", () => One, () => "100000000", () => 7, "Edm.Int32"),
                new("Label", () => L("F"), () => "F", () => L("E"), $"#{Ns}.Label"),
                new("Description", () => L("D"), () => 5, () => L("C"), $"#{Ns}.Label"),
                new("MergeLabels", () => true, () => "true", () => false, "Edm.Boolean"),
                new("ParentValues", () => new JsonArray(), () => "x", () => new JsonArray(1), "Collection(Edm.Int32)"),
                new("SolutionUniqueName", () => Solution, () => 1, () => "f6c5b2nosuch", "Edm.String"),
            ];

            dump.Section("http");
            foreach (var (who, objectId) in callers)
            {
                dump.Text.Append("=== as ").Append(who).Append(" ===\n");
                var as_ = objectId == fx.AdminObjectId ? null : who;
                var member = objectId != fx.AdminObjectId && objectId != NonMember;
                Task Post(string label, string action, string? body, string contentType = Json) =>
                    dump.CaseAsync(label, HttpMethod.Post, Api + action, body, body is null ? null : contentType, objectId, as_);
                string InsertBody(params (string, JsonNode?)[] more) => Raw([.. global, ("Label", L("F")), .. more]);
                string UpdateBody(params (string, JsonNode?)[] more) => Raw([.. global, ("Value", One), ("MergeLabels", true), .. more]);

                // ---- InsertOptionValue
                foreach (var (label, body) in ByOne("InsertOptionValue", insert)) await Post(label, "InsertOptionValue", body);
                foreach (var (label, body) in LabelBodies())
                {
                    await Post("InsertOptionValue, Label " + label, "InsertOptionValue", Raw([.. global, ("Label", body)]));
                    await Post("InsertOptionValue, Description " + label, "InsertOptionValue", InsertBody(("Description", body?.DeepClone())));
                }
                await Post("InsertOptionValue, ParentValues [1]", "InsertOptionValue", InsertBody(("ParentValues", new JsonArray(1))));
                await Post("InsertOptionValue, ParentValues [\"a\"]", "InsertOptionValue", InsertBody(("ParentValues", new JsonArray("a"))));
                await Post("InsertOptionValue, ExternalValue null", "InsertOptionValue", InsertBody(("ExternalValue", null)));
                await Post("InsertOptionValue, ExternalValue \"x\"", "InsertOptionValue", InsertBody(("ExternalValue", "x")));
                await Post("InsertOptionValue, IsHidden true", "InsertOptionValue", InsertBody(("IsHidden", true)));
                await Post("InsertOptionValue, a malformed colour", "InsertOptionValue", InsertBody(("Color", "red")));
                await Post("InsertOptionValue, a colour of five digits", "InsertOptionValue", InsertBody(("Color", "#12345")));
                await Post("InsertOptionValue, Value a fraction", "InsertOptionValue", InsertBody(("Value", 1.5)));
                await Post("InsertOptionValue, Value beyond Int32", "InsertOptionValue", InsertBody(("Value", 5000000000L)));
                await Post("InsertOptionValue, Value already used", "InsertOptionValue", InsertBody(("Value", One)));
                await Post("InsertOptionValue, both OptionSetName and the column", "InsertOptionValue", InsertBody([.. Column(Table, Pick)]));
                await Post("InsertOptionValue, neither OptionSetName nor the column", "InsertOptionValue", Raw(("Label", L("F"))));
                await Post("InsertOptionValue, OptionSetName empty and the column", "InsertOptionValue", Raw([("OptionSetName", ""), .. Column(Table, Pick), ("Label", L("F"))]));
                await Post("InsertOptionValue, the column without its table", "InsertOptionValue", Raw(("AttributeLogicalName", Pick), ("Label", L("F"))));
                foreach (var (label, table, column) in new[]
                         {
                             ("the Picklist", Table, Pick), ("a String column", Table, Text), ("a Boolean column", Table, Flag),
                             ("the kept statecode", Table, "statecode"), ("the kept statuscode", Table, "statuscode"),
                             ("an unknown table", "new_f6c5b2nosuch", Pick), ("an unknown column", Table, "new_f6c5b2nosuch"),
                         })
                    await Post("InsertOptionValue, " + label, "InsertOptionValue", Raw([.. Column(table, column), ("Label", L("F"))]));
                if (member)
                    await Post("InsertOptionValue, a system table's choice", "InsertOptionValue", Raw([.. Column(SystemTable, SystemChoice), ("Label", L("F"))]));
                await Post("InsertOptionValue, an unknown choice", "InsertOptionValue", Raw(("OptionSetName", "new_f6c5b2nosuch"), ("Label", L("F"))));
                await Post("InsertOptionValue, an empty object", "InsertOptionValue", "{}");
                await Post("InsertOptionValue, no body", "InsertOptionValue", null);
                await Post("InsertOptionValue, a body that is not JSON", "InsertOptionValue", "f6c5b2");
                await Post("insertoptionvalue, the name in another casing", "insertoptionvalue", InsertBody());

                // ---- UpdateOptionValue
                foreach (var (label, body) in ByOne("UpdateOptionValue", update)) await Post(label, "UpdateOptionValue", body);
                foreach (var (label, body) in LabelBodies())
                {
                    await Post("UpdateOptionValue, Label " + label, "UpdateOptionValue", UpdateBody(("Label", body)));
                    await Post("UpdateOptionValue, Description " + label, "UpdateOptionValue", UpdateBody(("Description", body?.DeepClone())));
                }
                await Post("UpdateOptionValue, ParentValues [1]", "UpdateOptionValue", UpdateBody(("ParentValues", new JsonArray(1))));
                await Post("UpdateOptionValue, ParentValues [\"a\"]", "UpdateOptionValue", UpdateBody(("ParentValues", new JsonArray("a"))));
                await Post("UpdateOptionValue, ExternalValue null", "UpdateOptionValue", UpdateBody(("ExternalValue", null)));
                await Post("UpdateOptionValue, ExternalValue \"x\"", "UpdateOptionValue", UpdateBody(("ExternalValue", "x")));
                await Post("UpdateOptionValue, IsHidden true", "UpdateOptionValue", UpdateBody(("IsHidden", true)));
                await Post("UpdateOptionValue, a malformed colour", "UpdateOptionValue", UpdateBody(("Color", "red")));
                await Post("UpdateOptionValue, a colour in lower case", "UpdateOptionValue", UpdateBody(("Color", "#abcdef")));
                await Post("UpdateOptionValue, Value missing, MergeLabels missing", "UpdateOptionValue", Raw([.. global, ("Label", L("F"))]));
                await Post("UpdateOptionValue, a value the choice does not have", "UpdateOptionValue", Raw([.. global, ("Value", 7), ("MergeLabels", true)]));
                await Post("UpdateOptionValue, both OptionSetName and the column", "UpdateOptionValue", UpdateBody([.. Column(Table, Pick)]));
                await Post("UpdateOptionValue, neither OptionSetName nor the column", "UpdateOptionValue", Raw(("Value", One), ("MergeLabels", true)));
                foreach (var (label, table, column, value) in new[]
                         {
                             ("the Picklist", Table, Pick, One), ("the MultiSelectPicklist", Table, Multi, One), ("a String column", Table, Text, One),
                             ("a Boolean column", Table, Flag, 1), ("the kept statecode", Table, "statecode", 0), ("the kept statuscode", Table, "statuscode", 1),
                             ("an unknown table", "new_f6c5b2nosuch", Pick, One), ("an unknown column", Table, "new_f6c5b2nosuch", One),
                             ("a value the Picklist does not have", Table, Pick, 7),
                         })
                    await Post("UpdateOptionValue, " + label, "UpdateOptionValue", Raw([.. Column(table, column), ("Value", value), ("Label", L("Active")), ("MergeLabels", true)]));
                await Post("UpdateOptionValue, an unknown choice", "UpdateOptionValue", Raw(("OptionSetName", "new_f6c5b2nosuch"), ("Value", One), ("MergeLabels", true)));
                await Post("UpdateOptionValue, an empty object", "UpdateOptionValue", "{}");
                await Post("UpdateOptionValue, no body", "UpdateOptionValue", null);
                await Post("UpdateOptionValue, a body that is not JSON", "UpdateOptionValue", "f6c5b2");
                await Post("UPDATEOPTIONVALUE, the name in another casing", "UPDATEOPTIONVALUE", UpdateBody());
                dump.Text.Append(await world.RowsAsync());
                await world.RestoreStatusAsync();
            }

            // ---- $batch
            dump.Section("batch");
            const string Batch = "batch_f6c5b2", ChangeSet = "changeset_f6c5b2";
            static string Part(string url, string json) =>
                "Content-Type: application/http\r\nContent-Transfer-Encoding: binary\r\nContent-ID: 1\r\n\r\n" + $"POST {url} HTTP/1.1\r\n"
                + $"Content-Type: application/json\r\n\r\n{json}\r\n";
            static string InChangeSet(string part) =>
                $"--{Batch}\r\nContent-Type: multipart/mixed; boundary={ChangeSet}\r\n\r\n--{ChangeSet}\r\n" + part + $"--{ChangeSet}--\r\n--{Batch}--\r\n";
            static string Outside(string part) => $"--{Batch}\r\n" + part + $"--{Batch}--\r\n";
            var batchType = $"multipart/mixed; boundary=\"{Batch}\"";
            foreach (var (label, body) in new[]
                     {
                         ("InsertOptionValue", Raw([.. global, ("Label", L("Batch"))])),
                         ("UpdateOptionValue", Raw([.. global, ("Value", One), ("Label", L("Batch")), ("MergeLabels", true)])),
                     })
            {
                await dump.CaseAsync("a change set: " + label, HttpMethod.Post, Api + "$batch", InChangeSet(Part(Api + label, body)), batchType);
                dump.Text.Append(await ReadAsync(client, "choice")).Append(await world.RowsAsync());
                await dump.CaseAsync("a batch request outside a change set: " + label, HttpMethod.Post, Api + "$batch", Outside(Part(Api + label, body)), batchType);
                dump.Text.Append(await ReadAsync(client, "choice")).Append(await world.RowsAsync());
            }

            // ---- through the organization service's SDK member and MetadataOperations
            dump.Section("organization service");
            IEnumerable<(string Label, Func<OrganizationService, Task<OrganizationResponse>> Call)> Calls() =>
            [
                ("InsertOptionValue, the global choice", s => s.ExecuteAsync(new InsertOptionValueRequest { OptionSetName = Choice, Label = Lbl("Q") })),
                ("InsertOptionValue, the Picklist", s => s.ExecuteAsync(new InsertOptionValueRequest { EntityLogicalName = Table, AttributeLogicalName = Pick, Label = Lbl("Q") })),
                ("UpdateOptionValue, the global choice", s => s.ExecuteAsync(new UpdateOptionValueRequest { OptionSetName = Choice, Value = One, Label = Lbl("One"), MergeLabels = true })),
                ("UpdateOptionValue, the Picklist", s => s.ExecuteAsync(new UpdateOptionValueRequest
                    { EntityLogicalName = Table, AttributeLogicalName = Pick, Value = One, Label = Lbl("One"), MergeLabels = true })),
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
            async Task SdkAsync(string label, string message, params (string Name, object? Value)[] parameters)
            {
                var request = new OrganizationRequest(message);
                foreach (var (name, value) in parameters) request[name] = value;
                dump.Line($"{message}, {label}: " + await SdkOutcomeAsync(() => admin.ExecuteAsync(request)));
            }
            (string, object?) Set = ("OptionSetName", Choice);
            foreach (var (label, value) in new (string, object?)[]
                     {
                         ("an AttributeAuditDetail", new Microsoft.Crm.Sdk.Messages.AttributeAuditDetail()), ("a string", "F"), ("null", null),
                         ("a Label with no localized label", new Label()), ("a LabelSet", new LabelSet { LocalizedLabels = [new LocalizedText { Label = "F", LanguageCode = 1033 }] }),
                     })
            {
                await SdkAsync("Label " + label, "InsertOptionValue", Set, ("Label", value));
                await SdkAsync("Description " + label, "InsertOptionValue", Set, ("Label", Lbl("F")), ("Description", value));
                await SdkAsync("Label " + label, "UpdateOptionValue", Set, ("Value", One), ("Label", value), ("MergeLabels", true));
                await SdkAsync("Description " + label, "UpdateOptionValue", Set, ("Value", One), ("Description", value), ("MergeLabels", true));
            }
            await SdkAsync("Label missing", "InsertOptionValue", Set);
            foreach (var (label, value) in new (string, object?)[] { ("a string", "true"), ("an Int32", 1), ("null", null) })
                await SdkAsync("MergeLabels " + label, "UpdateOptionValue", Set, ("Value", One), ("Label", Lbl("One")), ("MergeLabels", value));
            await SdkAsync("MergeLabels missing", "UpdateOptionValue", Set, ("Value", One), ("Label", Lbl("One")));
            foreach (var message in Messages)
            {
                (string, object?)[] Base(params (string, object?)[] more) =>
                    message == "InsertOptionValue" ? [Set, ("Label", Lbl("F")), .. more] : [Set, ("Value", One), ("MergeLabels", true), .. more];
                foreach (var (label, value) in new (string, object?)[] { ("an Int32", 5), ("a Char", 'c'), ("null", null), ("empty", ""), ("a malformed string", "red") })
                    await SdkAsync("Color " + label, message, Base(("Color", value)));
                foreach (var (label, value) in new (string, object?)[] { ("an Int64", (long)One), ("a string", "100000000"), ("null", null) })
                    await SdkAsync("Value " + label, message, Base(("Value", value)));
                foreach (var (label, value) in new (string, object?)[]
                         {
                             ("a List<int> of one", new List<int> { 1 }), ("an empty List<int>", new List<int>()), ("an empty Int32[]", Array.Empty<int>()), ("an Int32[] of one", new[] { 1 }),
                             ("null", null), ("a string", "x"),
                         })
                    await SdkAsync("ParentValues " + label, message, Base(("ParentValues", value)));
                foreach (var (label, value) in new (string, object?)[] { ("\"x\"", "x"), ("empty", ""), ("null", null) })
                    await SdkAsync("ExternalValue " + label, message, Base(("ExternalValue", value)));
                foreach (var (label, value) in new (string, object?)[] { ("true", true), ("false", false), ("a string \"true\"", "true"), ("a string \"false\"", "false"), ("null", null) })
                    await SdkAsync("IsHidden " + label, message, Base(("IsHidden", value)));
                await SdkAsync("OptionSetName an Int32", message, [.. Base().Where(p => p.Item1 != "OptionSetName"), ("OptionSetName", 1)]);
                await SdkAsync("OptionSetName empty and the column", message,
                    [.. Base().Where(p => p.Item1 != "OptionSetName"), ("OptionSetName", ""), ("EntityLogicalName", Table), ("AttributeLogicalName", Pick)]);
                await SdkAsync("an unknown parameter", message, Base(("Foo", 1)));
                foreach (var name in message == "InsertOptionValue" ? new[] { "label", "optionsetname" } : ["value", "mergelabels", "optionsetname"])
                    await SdkAsync($"a parameter in another casing ({name})", message,
                        [.. Base().Select(p => string.Equals(p.Item1, name, StringComparison.OrdinalIgnoreCase) ? (name, p.Item2) : p)]);
                await SdkAsync("SolutionUniqueName unknown", message, Base(("SolutionUniqueName", "f6c5b2nosuch")));
                await SdkAsync("SolutionUniqueName empty", message, Base(("SolutionUniqueName", "")));
                await SdkAsync("SolutionUniqueName an Int32", message, Base(("SolutionUniqueName", 1)));
                await SdkAsync("no parameter", message);
            }
            await SdkAsync("Value missing", "UpdateOptionValue", Set, ("MergeLabels", true));
            dump.Text.Append(await world.RowsAsync());
            foreach (var (who, objectId) in callers.Skip(1))
            {
                var service = TestServices.NewOrganizationService(kit.Services, objectId);
                foreach (var (label, call) in Calls()) dump.Line($"{label}, {who}: " + await SdkOutcomeAsync(() => call(service)));
                if (objectId != NonMember)
                    dump.Line($"InsertOptionValue, a system table's choice, {who}: " + await SdkOutcomeAsync(() => service.ExecuteAsync(new InsertOptionValueRequest
                        { EntityLogicalName = SystemTable, AttributeLogicalName = SystemChoice, Label = Lbl("F") })));
                dump.Line($"InsertOptionValue, the kept statuscode, {who}: " + await SdkOutcomeAsync(() => service.ExecuteAsync(new InsertOptionValueRequest
                    { EntityLogicalName = Table, AttributeLogicalName = "statuscode", Label = Lbl("F") })));
            }
            dump.Text.Append(await world.RowsAsync());

            dump.Text.Append("=== MetadataOperations ===\n");
            var metadata = kit.Services.GetRequiredService<MetadataOperations>();
            var adminCaller = await TestServices.CallerAsync(kit.Services, fx.AdminObjectId);
            await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
            {
                var session = new DataSession(conn, null);
                dump.Line("InsertOptionValue, a session without a transaction: " + await SdkOutcomeAsync(() => metadata.ExecuteAsync(
                    new InsertOptionValueRequest { OptionSetName = Choice, Label = Lbl("R") }, adminCaller, session, default)));
                dump.Line("UpdateOptionValue, a session without a transaction: " + await SdkOutcomeAsync(() => metadata.ExecuteAsync(
                    new UpdateOptionValueRequest { OptionSetName = Choice, Value = One, MergeLabels = true }, adminCaller, session, default)));
            }
            dump.Text.Append(await world.RowsAsync());

            // ---- the option value messages xrmverse does not have
            dump.Section("other option value names");
            foreach (var (name, body) in new[]
                     {
                         ("DeleteOptionValue", Raw([.. global, ("Value", Two)])),
                         ("OrderOption", Raw([.. global, ("Values", new JsonArray(Two, One))])),
                         ("InsertStatusValue", Raw([.. Column(Table, "statuscode"), ("Label", L("F")), ("StateCode", 0)])),
                         ("UpdateStateValue", Raw([.. Column(Table, "statecode"), ("Value", 0), ("Label", L("F"))])),
                     })
            {
                await dump.CaseAsync(name, HttpMethod.Post, Api + name, body, Json);
                await dump.CaseAsync(name + ", an empty object", HttpMethod.Post, Api + name, "{}", Json);
                dump.Line(name + ", the SDK member: " + await SdkOutcomeAsync(() => admin.ExecuteAsync(new OrganizationRequest(name) { ["OptionSetName"] = Choice, ["Value"] = Two })));
                dump.Line(name + ", the SDK member, no parameter: " + await SdkOutcomeAsync(() => admin.ExecuteAsync(new OrganizationRequest(name))));
            }
            dump.Text.Append(await ReadAsync(client, "choice")).Append(await world.RowsAsync());
        }
        finally
        {
            await StepsAsync(world.RestoreStatusAsync, world.ForgetAsync);
        }
        CoreDump.AssertGolden("faults.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Faults_are_todays));
    }

    // ==== Rows_are_todays ===========================================================================================================

    /// <summary>
    /// <c>rows.txt</c>: the cases of Review Focus 1 over the Web API as the administrator, on the global choice, the Picklist, the
    /// MultiSelectPicklist and (update only) the kept <c>statuscode</c> (<see cref="WriteCases"/>), then the colour set and cleared with
    /// <c>""</c> through the SDK member; after each case the target as the Web API reads it back and the <c>solutioncomponent</c> rows and
    /// layers of the probe's components. Before the cases and after them, every component as the Web API reads it back.
    /// </summary>
    [Fact]
    public async Task Rows_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 300, 599);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await world.ForgetRangeAsync();
        try
        {
            await world.ArrangeAsync();
            async Task AllAsync()
            {
                foreach (var role in world.Objects.Keys.Where(r => r != "table")) dump.Text.Append(await ReadAsync(client, role));
                dump.Text.Append(await world.RowsAsync());
            }
            dump.Section("before the cases");
            await AllAsync();
            foreach (var (name, role, insertToo, target) in Targets())
            {
                dump.Section(name);
                var value = role == "column statuscode" ? 1 : One;
                foreach (var (label, action, body) in WriteCases(target, insertToo, value))
                {
                    await dump.CaseAsync(label, HttpMethod.Post, Api + action, body, Json);
                    dump.Text.Append(await ReadAsync(client, role)).Append(await world.RowsAsync());
                }
                foreach (var (label, request) in SdkWriteCases(role == "choice" ? Choice : null, role == "choice" ? null : role["column ".Length..], false, value)
                             .Where(c => c.Label.Contains("colour", StringComparison.Ordinal)))
                {
                    dump.Line("SDK member, " + label + ": " + await SdkOutcomeAsync(() => kit.Admin.ExecuteAsync(request)));
                    dump.Text.Append(await ReadAsync(client, role)).Append(await world.RowsAsync());
                }
                if (role == "column statuscode")
                {
                    await world.RestoreStatusAsync();
                    dump.Line("the statuscode definition set back in SQL");
                    dump.Text.Append(await ReadAsync(client, role)).Append(await world.RowsAsync());
                }
            }
            dump.Section("after the cases");
            await AllAsync();
        }
        finally
        {
            await StepsAsync(world.RestoreStatusAsync, world.ForgetAsync);
        }
        CoreDump.AssertGolden("rows.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Rows_are_todays));
    }

    // ==== Store_calls_are_todays ====================================================================================================

    /// <summary>
    /// <c>store-calls.txt</c>: the cases of Review Focus 1 (<see cref="SdkWriteCases"/>) through <see cref="MetadataOperations"/>' SDK
    /// member built on a store that records its calls (<see cref="StoreCallRecorder"/>), as the administrator with no session, on the
    /// global choice, the Picklist, the MultiSelectPicklist and (update only) the kept <c>statuscode</c>: per case the outcome, then one
    /// block per <c>UpdateOptionSetAsync</c> or <c>UpdateAttributeAsync</c> call (target, <c>replaceLabels</c>, the model object handed).
    /// </summary>
    [Fact]
    public async Task Store_calls_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 600, 999);
        await world.ForgetRangeAsync();
        var text = new StringBuilder();
        try
        {
            await world.ArrangeAsync();
            var calls = new List<string>();
            var metadata = RecordedOperations(kit, calls);
            var admin = await TestServices.CallerAsync(kit.Services, fx.AdminObjectId);
            foreach (var (name, role, insertToo, _) in Targets())
            {
                text.Append("==== ").Append(name).Append(" ====\n");
                var value = role == "column statuscode" ? 1 : One;
                foreach (var (label, request) in SdkWriteCases(role == "choice" ? Choice : null, role == "choice" ? null : role["column ".Length..], insertToo, value))
                {
                    calls.Clear();
                    text.Append("--- ").Append(label).Append('\n');
                    text.Append("  ").Append(await SdkOutcomeAsync(() => metadata.ExecuteAsync(request, admin, null, default))).Append('\n');
                    foreach (var call in calls) text.Append("  ").Append(call).Append('\n');
                }
                if (role == "column statuscode") await world.RestoreStatusAsync();
            }
        }
        finally
        {
            await StepsAsync(world.RestoreStatusAsync, world.ForgetAsync);
        }
        CoreDump.AssertGolden("store-calls.txt", Normalize(kit, text.ToString()), Golden);
        Timed(clock, nameof(Store_calls_are_todays));
    }

    // ==== Option_routes_send_only_door_messages =====================================================================================

    /// <summary>
    /// The two messages are names of <see cref="Xrmd.WebApi.ActionController"/>'s <c>DoorMessage</c> (so their routes send the model
    /// request) and each passes the filter of the organization service's model door: a request of that name with no parameter is refused
    /// with a fault, never answered with the door's <see cref="NotSupportedException"/>. A solution operation (DeleteAndPromote, for an
    /// unknown solution), now on the door (S.2f6c5c, Decision 8): one POST answers the SDK member's fault (status, code and message) for
    /// the same request (S.2f6c5b2, Decision 7).
    /// </summary>
    [Fact]
    public async Task Option_routes_send_only_door_messages()
    {
        var clock = Stopwatch.StartNew();
        var enumType = typeof(Xrmd.WebApi.ActionController).GetNestedType("DoorMessage", BindingFlags.NonPublic);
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
            fault.Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>("'{0}' with no parameter is refused, never run", name);
        }

        await using var kit = await StartAsync(fx);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        const string action = "DeleteAndPromote";
        Exception? expected = null;
        try
        {
            await kit.Admin.ExecuteAsync(new OrganizationRequest(action) { ["UniqueName"] = "f6c5b2nosuch" });
        }
        catch (Exception ex)
        {
            expected = Unwrap(ex);
        }
        var x = expected.Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>(action).Which;
        var (status, text) = await dump.CaseAsync(action, HttpMethod.Post, Api + action, Raw(("UniqueName", "f6c5b2nosuch")), Json);
        ((int)status).Should().Be(x.HttpStatus, action);
        var error = JsonNode.Parse(text)?["error"];
        (error?["code"]?.GetValue<string>()).Should().Be(Xrmd.WebApi.ODataErrorMiddleware.FormatCode(x.ErrorCode), action);
        (error?["message"]?.GetValue<string>()).Should().Be(x.Message, action);
        output.WriteLine(dump.Text.ToString());
        Timed(clock, nameof(Option_routes_send_only_door_messages));
    }

    /// <summary>The services <see cref="MetadataOperations"/> is built from, with the store wrapped by <see cref="StoreCallRecorder"/>.</summary>
    internal static MetadataOperations RecordedOperations(CoreScenarioKit kit, List<string> calls) => new(
        StoreCallRecorder.Wrap(kit.Store, calls), kit.Services.GetRequiredService<IDbConnectionFactory>(), kit.Services.GetRequiredService<SecurityGuard>(),
        kit.Services.GetRequiredService<SolutionComponentTracker>(), kit.Services.GetRequiredService<PublisherPrefixRule>());
}

/// <summary>
/// A <see cref="IMetadataStore"/> that forwards every member to an inner store and appends one line per
/// <c>UpdateOptionSetAsync</c> and <c>UpdateAttributeAsync</c> call: the method, its target (the choice set's name or the table), its
/// <c>replaceLabels</c> (absent for the overload without it) and the model object it is handed as <see cref="MetadataJson"/> writes it.
/// </summary>
// Not sealed: DispatchProxy.Create<T, TProxy> refuses a sealed TProxy.
internal class StoreCallRecorder : DispatchProxy
{
    private IMetadataStore _inner = null!;
    private List<string> _calls = null!;

    /// <summary><paramref name="inner"/> with its option set and column updates recorded into <paramref name="calls"/>.</summary>
    public static IMetadataStore Wrap(IMetadataStore inner, List<string> calls)
    {
        var proxy = Create<IMetadataStore, StoreCallRecorder>();
        var recorder = (StoreCallRecorder)(object)proxy;
        recorder._inner = inner;
        recorder._calls = calls;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (targetMethod.Name is "UpdateOptionSetAsync" or "UpdateAttributeAsync") lock (_calls) _calls.Add(Describe(targetMethod, args ?? []));
        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static string Describe(MethodInfo method, object?[] args)
    {
        var text = new StringBuilder(method.Name);
        string? json = null;
        foreach (var arg in args)
            switch (arg)
            {
                case string target: text.Append(" target=").Append(target); break;
                case bool replace: text.Append(" replaceLabels=").Append(replace ? "true" : "false"); break;
                case ChoiceSetBase set:
                    text.Append(" target=").Append(set.Name ?? "(null)");
                    json = MetadataJson.SerializeChoiceSet(set);
                    break;
                case ColumnDefinition column: json = MetadataJson.SerializeColumn(column); break;
            }
        if (json is not null) text.Append("\n    ").Append(json);
        return text.ToString();
    }
}
