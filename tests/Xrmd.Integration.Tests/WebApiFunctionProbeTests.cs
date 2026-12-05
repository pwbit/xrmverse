using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c4b: the probes of the Web API's functions (<see cref="Xrmd.WebApi.FunctionController"/>: <c>GET WhoAmI</c>,
/// <c>GET RetrieveCurrentOrganization(…)</c>, <c>GET systemusers({id})/Microsoft.Dynamics.CRM.RetrieveUserPrivileges</c> with and without
/// <c>()</c>, <c>GET RetrieveAppComponents(…)</c>, <c>GET InitializeFrom(…)</c>, <c>GET LocalTimeFromUtcTime(…)</c>) and of the time zone
/// messages through the organization service's SDK member, written on the code before those routes send their requests through the
/// organization service's model door; the later tasks keep them green with the goldens unchanged (S.2f6c4b, Decision 10). Each probe
/// writes, per case, the request (method, path, the headers that matter) and the answer (status, the headers the route sets, the body),
/// then what the case reads behind it (the context dumps of a step, the webhook bodies, the queued jobs), to its own file under
/// <c>tests/fixtures/webapi-function-golden/</c> (<see cref="CoreDump.AssertGolden"/>: written once, never rewritten). Every test runs on
/// the shared organization with tables of its own (<c>new_f6c4bsource</c> and <c>new_f6c4btarget</c> with the maps between them, made
/// once if missing and kept), and every row, user, team, role, app module, component, job, step, plug-in type and service endpoint a
/// probe makes has a fixed id (or is read back by the id the server gave it) and is removed by its id.
/// </summary>
[Collection("xrmd")]
public sealed class WebApiFunctionProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "webapi-function-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Ns = "Microsoft.Dynamics.CRM";
    private const string DumpType = WebApiAccessAuditProbeTests.DumpType;

    /// <summary>The source table of InitializeFrom: user-owned, one column of each kind the maps carry.</summary>
    internal const string Source = "new_f6c4bsource", SourceId = Source + "id";

    /// <summary>The target table of InitializeFrom: the columns of <see cref="Source"/>, the lookup <see cref="Parent"/> to it.</summary>
    internal const string Target = "new_f6c4btarget", TargetId = Target + "id";

    /// <summary>The lookup of <see cref="Target"/> to <see cref="Source"/> (the one-to-many relationship <see cref="Relationship"/>).</summary>
    internal const string Parent = "new_sourceid";

    /// <summary>The one-to-many relationship from <see cref="Source"/> to <see cref="Target"/>.</summary>
    internal const string Relationship = "new_f6c4bsource_new_f6c4btarget";

    /// <summary>The lookup of both tables to <c>account</c> (mapped one to the other).</summary>
    internal const string AccountLookup = "new_accountid";

    /// <summary>The lookup of <see cref="Source"/> to <c>contact</c>, mapped to <see cref="OtherLookup"/> of <see cref="Target"/>.</summary>
    internal const string ContactLookup = "new_contactid";

    /// <summary>The lookup of <see cref="Target"/> to <c>account</c> that the map fills with the source's <c>contact</c> reference.</summary>
    internal const string OtherLookup = "new_otherid";

    /// <summary>The lookup of <see cref="Source"/> to <c>team</c>, mapped to <see cref="CustomerLookup"/> of <see cref="Target"/>.</summary>
    internal const string TeamLookup = "new_teamid";

    /// <summary>The Customer column of <see cref="Target"/> (<c>account</c> or <c>contact</c>) that the map fills with the source's <c>team</c> reference.</summary>
    internal const string CustomerLookup = "new_customerid";

    internal const int ChoiceA = 100000000, ChoiceB = 100000001, ChoiceC = 100000002;

    /// <summary>The columns of each kind the maps carry, mapped by the same name from <see cref="Source"/> to <see cref="Target"/>.</summary>
    internal static readonly string[] Kinds =
        ["new_name", "new_text", "new_whole", "new_decimal", "new_float", "new_money", "new_choice", "new_choices", "new_flag", "new_when", AccountLookup];

    /// <summary>The five names the routes send (the organization row read aside), as the SDK edge spells them.</summary>
    internal static readonly string[] FunctionMessages =
        ["WhoAmI", "RetrieveUserPrivileges", "RetrieveAppComponents", "InitializeFrom", "LocalTimeFromUtcTime"];

    private static readonly SemaphoreSlim TableLock = new(1, 1);

    // ==== ids =======================================================================================================================

    /// <summary>A fixed id: <c>d0d0d0d0-0000-4000-8000-000f6c4b{n:D4}</c> (contexts 0 to 499, answers 500 to 1499, faults 1500 to 2999).</summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-000f6c4b{n:D4}"));

    /// <summary>The fixed ids of the kept maps (made once with the tables, never removed): 9000 to 9099.</summary>
    private static Guid MapId(int n) => Fixed(9000 + n);

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    private static string InList(IEnumerable<Guid> ids)
    {
        var list = ids.Select(i => "'" + i.ToString("D") + "'").ToList();
        return list.Count == 0 ? "NULL" : string.Join(", ", list);
    }

    private static string Q(string text) => Uri.EscapeDataString(text);

    private static string Set(CoreScenarioKit kit, string table) => kit.Store.GetTable(table)!.EntitySetName!;

    // ==== the tables ================================================================================================================

    /// <summary>
    /// <see cref="Source"/> and <see cref="Target"/> (user-owned, primary name <c>new_name</c>, each with <c>new_text</c>, <c>new_whole</c>,
    /// <c>new_decimal</c>, <c>new_float</c>, <c>new_money</c>, <c>new_choice</c>, <c>new_choices</c>, <c>new_flag</c>, <c>new_when</c> and
    /// the lookup <see cref="AccountLookup"/>; the source also <see cref="ContactLookup"/> and <see cref="TeamLookup"/>, the target also
    /// <see cref="OtherLookup"/>, the Customer column <see cref="CustomerLookup"/> and <see cref="Parent"/>), the one-to-many relationship <see cref="Relationship"/>, and the map of each column of <see cref="Kinds"/> to
    /// its namesake, <see cref="ContactLookup"/> to <see cref="OtherLookup"/> and <see cref="TeamLookup"/> to <see cref="CustomerLookup"/>; each made once
    /// if missing and kept.
    /// </summary>
    internal static async Task EnsureTablesAsync(CoreScenarioKit kit)
    {
        await TableLock.WaitAsync();
        try
        {
            var admin = kit.Admin;
            foreach (var (table, label) in new[] { (Source, "F6c4b source"), (Target, "F6c4b target") })
            {
                if (kit.Store.GetTable(table) is null)
                {
                    var entity = TestHelpers.Entity(table, table, label);
                    entity.OwnershipType = OwnershipTypes.UserOwned;
                    await admin.ExecuteAsync(new CreateEntityRequest { Entity = entity, PrimaryAttribute = Text("new_name", "new_Name", "Name") });
                }
                bool Has(string column) => kit.Store.GetTable(table)?.Attributes?.Any(a => a.LogicalName == column) == true;
                async Task ColumnAsync(AttributeMetadata column)
                {
                    if (!Has(column.LogicalName)) await admin.ExecuteAsync(new CreateAttributeRequest { EntityName = table, Attribute = column });
                }
                await ColumnAsync(Text("new_text", "new_Text", "Text"));
                await ColumnAsync(new IntegerAttributeMetadata
                {
                    LogicalName = "new_whole", SchemaName = "new_Whole", DisplayName = TestHelpers.Label("Whole"), MinValue = -100000, MaxValue = 100000,
                });
                await ColumnAsync(new DecimalAttributeMetadata
                {
                    LogicalName = "new_decimal", SchemaName = "new_Decimal", DisplayName = TestHelpers.Label("Decimal"), Precision = 4, MinValue = -1000000, MaxValue = 1000000,
                });
                await ColumnAsync(new DoubleAttributeMetadata
                {
                    LogicalName = "new_float", SchemaName = "new_Float", DisplayName = TestHelpers.Label("Float"), Precision = 3, MinValue = -1000000, MaxValue = 1000000,
                });
                await ColumnAsync(new MoneyAttributeMetadata
                {
                    LogicalName = "new_money", SchemaName = "new_Money", DisplayName = TestHelpers.Label("Money"), Precision = 2, PrecisionSource = 0,
                });
                await ColumnAsync(new PicklistAttributeMetadata
                {
                    LogicalName = "new_choice", SchemaName = "new_Choice", DisplayName = TestHelpers.Label("Choice"),
                    OptionSet = new OptionSetMetadata([new OptionMetadata(TestHelpers.Label("One"), ChoiceA), new OptionMetadata(TestHelpers.Label("Two"), ChoiceB)])
                    {
                        IsGlobal = false, OptionSetType = OptionSetType.Picklist,
                    },
                });
                await ColumnAsync(new MultiSelectPicklistAttributeMetadata
                {
                    LogicalName = "new_choices", SchemaName = "new_Choices", DisplayName = TestHelpers.Label("Choices"),
                    OptionSet = new OptionSetMetadata([new OptionMetadata(TestHelpers.Label("Alpha"), ChoiceA), new OptionMetadata(TestHelpers.Label("Beta"), ChoiceB),
                        new OptionMetadata(TestHelpers.Label("Gamma"), ChoiceC)])
                    {
                        IsGlobal = false, OptionSetType = OptionSetType.Picklist,
                    },
                });
                await ColumnAsync(new BooleanAttributeMetadata
                {
                    LogicalName = "new_flag", SchemaName = "new_Flag", DisplayName = TestHelpers.Label("Flag"),
                    OptionSet = new BooleanOptionSetMetadata(new OptionMetadata(TestHelpers.Label("Yes"), 1), new OptionMetadata(TestHelpers.Label("No"), 0)),
                });
                await ColumnAsync(new DateTimeAttributeMetadata
                {
                    LogicalName = "new_when", SchemaName = "new_When", DisplayName = TestHelpers.Label("When"), Format = DateTimeFormat.DateAndTime,
                    DateTimeBehavior = DateTimeBehavior.UserLocal,
                });
                await LookupAsync(kit, "account", table, AccountLookup, $"new_account_{table}");
                if (table == Source)
                {
                    await LookupAsync(kit, "contact", table, ContactLookup, $"new_contact_{table}");
                    await LookupAsync(kit, "team", table, TeamLookup, $"new_team_{table}");
                }
                else
                {
                    await LookupAsync(kit, "account", table, OtherLookup, $"new_account_{table}_other");
                    if (!Has(CustomerLookup))
                        await admin.ExecuteAsync(new CreateCustomerRelationshipsRequest
                        {
                            Lookup = new LookupAttributeMetadata
                            {
                                LogicalName = CustomerLookup, SchemaName = CustomerLookup, DisplayName = TestHelpers.Label("Customer"),
                                RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                            },
                            OneToManyRelationships =
                            [
                                new OneToManyRelationshipMetadata
                                {
                                    SchemaName = $"{table}_customer_account", ReferencingEntity = table, ReferencedEntity = "account",
                                    CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                                },
                                new OneToManyRelationshipMetadata
                                {
                                    SchemaName = $"{table}_customer_contact", ReferencingEntity = table, ReferencedEntity = "contact",
                                    CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                                },
                            ],
                        });
                }
            }
            if (kit.Store.GetTable(Target)?.Attributes?.Any(a => a.LogicalName == Parent) != true)
                await LookupAsync(kit, Source, Target, Parent, Relationship);
            await EnsureMapsAsync(kit);
        }
        finally
        {
            TableLock.Release();
        }

        static StringAttributeMetadata Text(string name, string schema, string label) => new()
        {
            LogicalName = name, SchemaName = schema, MaxLength = 100, DisplayName = TestHelpers.Label(label),
            RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
        };
    }

    /// <summary>The lookup <paramref name="lookup"/> of <paramref name="referencing"/> to <paramref name="referenced"/>, made if missing.</summary>
    private static async Task LookupAsync(CoreScenarioKit kit, string referenced, string referencing, string lookup, string schema)
    {
        if (kit.Store.GetTable(referencing)?.Attributes?.Any(a => a.LogicalName == lookup) == true) return;
        await kit.Admin.ExecuteAsync(new CreateOneToManyRequest
        {
            OneToManyRelationship = new OneToManyRelationshipMetadata
            {
                SchemaName = schema, ReferencedEntity = referenced, ReferencingEntity = referencing,
                CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
            },
            Lookup = new LookupAttributeMetadata { LogicalName = lookup, SchemaName = lookup, DisplayName = TestHelpers.Label(lookup) },
        });
    }

    /// <summary>
    /// The entity map from <see cref="Source"/> to <see cref="Target"/> and its attribute maps (each column of <see cref="Kinds"/> to its
    /// namesake, <see cref="ContactLookup"/> to <see cref="OtherLookup"/>, <see cref="TeamLookup"/> to <see cref="CustomerLookup"/>), written as the import writes them (as <see cref="Caller.Internal"/>,
    /// <c>AttributeMapTestKit.WriteMapsAsync</c>), with the fixed ids 9000 to 9099; made once if missing and kept.
    /// </summary>
    private static async Task EnsureMapsAsync(CoreScenarioKit kit)
    {
        if (await TestSql.CountAsync(kit.ConnectionString, $"SELECT COUNT(*) FROM data.{AttributeMapSchema.EntityMap} WHERE {AttributeMapSchema.EntityMap}id = @id",
                ("@id", MapId(0))) > 0)
            return;
        var pairs = Kinds.Select(k => (k, k)).Append((ContactLookup, OtherLookup)).Append((TeamLookup, CustomerLookup)).ToList();
        using var scope = kit.Services.CreateScope();
        var core = scope.ServiceProvider.GetRequiredService<CoreOperations>();
        await TestEntities.InSessionAsync(kit.ConnectionString, async s =>
        {
            await core.ExecuteCoreAsync(new CreateRequest
            {
                Target = new Entity(AttributeMapSchema.EntityMap, MapId(0))
                {
                    [AttributeMapSchema.SourceEntity] = Source, [AttributeMapSchema.TargetEntity] = Target,
                },
            }, Caller.Internal, s, default);
            for (var i = 0; i < pairs.Count; i++)
                await core.ExecuteCoreAsync(new CreateRequest
                {
                    Target = new Entity(AttributeMapSchema.AttributeMap, MapId(i + 1))
                    {
                        [AttributeMapSchema.EntityMapLookup] = new EntityReference(AttributeMapSchema.EntityMap, MapId(0)),
                        [AttributeMapSchema.SourceAttribute] = pairs[i].Item1, [AttributeMapSchema.TargetAttribute] = pairs[i].Item2,
                        [AttributeMapSchema.IsSystem] = false,
                    },
                }, Caller.Internal, s, default);
        });
    }

    /// <summary>The kit on the shared organization with the tables and maps made, <c>pb_pipe2log</c> made and the kit's ids named.</summary>
    internal static async Task<CoreScenarioKit> StartAsync(XrmdFixture fx)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTablesAsync(kit);
        await kit.EnsurePipeAsync();
        if (await kit.ScalarAsync("SELECT basecurrencyid FROM data.organization") is Guid currency) kit.Name(currency, "base currency");
        kit.Name(NonMember, "non-member object id");
        var tenant = fx.App.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Auth:TenantId"];
        if (Guid.TryParse(tenant, out var tenantId)) kit.Name(tenantId, "tenant");
        return kit;
    }

    // ==== the world of a test =======================================================================================================

    /// <summary>
    /// The fixed ids of one test, from <paramref name="first"/> to <paramref name="last"/> (a test that runs past the end of its range
    /// fails), each named by role when it is taken, with the rows, principals and app modules the test's cleanup removes by id.
    /// </summary>
    internal sealed class World(CoreScenarioKit kit, int first, int last)
    {
        private readonly int _first = first;
        private int _next = first;

        public List<Guid> Users { get; } = [];
        public List<Guid> Roles { get; } = [];
        public List<Guid> Teams { get; } = [];
        public List<Guid> Apps { get; } = [];

        public Guid Take(string role)
        {
            if (_next > last)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Fixed id {_next} is past the end of the test's range ({last})."));
            var id = Fixed(_next++);
            kit.Name(id, role);
            return id;
        }

        /// <summary>A row of <paramref name="table"/> owned by the administrator, through the organization service.</summary>
        public async Task<Guid> RowAsync(string table, string role, Action<Entity>? values = null)
        {
            var id = Take(role);
            var row = new Entity(table, id) { ["new_name"] = "f6c4b " + role };
            values?.Invoke(row);
            await kit.Admin.CreateAsync(row);
            return id;
        }

        /// <summary>A user with a role of its own holding <paramref name="privileges"/> (none: no role).</summary>
        public async Task<(Guid Id, Guid ObjectId)> UserAsync(string role, string name, params (string, DepthMask)[] privileges)
        {
            var id = Take(role);
            var oid = Take(role + " object id");
            Users.Add(id);
            await WebApiRelationProbeTests.UserAsync(kit, id, oid, name);
            if (privileges.Length > 0) await RoleOfAsync(id, role + " role", name + " role", false, privileges);
            return (id, oid);
        }

        /// <summary>A role of its own holding <paramref name="privileges"/>, assigned to the user or team <paramref name="principal"/>.</summary>
        public async Task<Guid> RoleOfAsync(Guid principal, string role, string name, bool team, params (string, DepthMask)[] privileges)
        {
            var roleId = Take(role);
            Roles.Add(roleId);
            await WebApiRelationProbeTests.RoleAsync(kit, roleId, name, privileges);
            await SecurityTestHelper.AssignRoleAsync(kit.ConnectionString, kit.Cache, principal, roleId, team);
            return roleId;
        }

        /// <summary>An owner team with <paramref name="members"/> and a role of its own holding <paramref name="privileges"/>.</summary>
        public async Task<Guid> TeamAsync(string role, string name, Guid[] members, params (string, DepthMask)[] privileges)
        {
            var id = Take(role);
            Teams.Add(id);
            await WebApiRelationProbeTests.TeamAsync(kit, id, name);
            foreach (var member in members)
                await TestSql.ExecAsync(kit.ConnectionString,
                    "INSERT INTO data.teammembership (teammembershipid, teamid, systemuserid, createdon, modifiedon, statecode, statuscode) VALUES (@id, @t, @u, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)",
                    ("@id", Take(role + " membership")), ("@t", id), ("@u", member));
            if (privileges.Length > 0) await RoleOfAsync(id, role + " role", name + " role", true, privileges);
            kit.Cache.Invalidate();
            return id;
        }

        /// <summary>
        /// An app module <c>f6c4b app</c> (a unique name of the test's own) with a component of each kind of <paramref name="kinds"/>, written as
        /// the import writes them (as <see cref="Caller.Internal"/>, <c>FormComponentsTests</c>), each with a fixed id.
        /// </summary>
        public async Task<Guid> AppAsync(string role, string uniqueName, params (int Kind, Guid ObjectId)[] kinds)
        {
            var app = Take(role);
            Apps.Add(app);
            await kit.Admin.CreateAsync(new Entity("appmodule", app) { ["name"] = "f6c4b app", ["uniquename"] = uniqueName });
            using var scope = kit.Services.CreateScope();
            var core = scope.ServiceProvider.GetRequiredService<CoreOperations>();
            foreach (var (kind, objectId) in kinds)
            {
                var component = Take($"{role} component of type {I(kind)}");
                await TestEntities.InSessionAsync(kit.ConnectionString, s => core.ExecuteCoreAsync(new CreateRequest
                {
                    Target = new Entity(AppModuleSchema.Component, component)
                    {
                        ["appmoduleidunique"] = new EntityReference("appmodule", app),
                        ["componenttype"] = new OptionSetValue(kind),
                        ["objectid"] = objectId,
                        ["rootcomponentbehavior"] = new OptionSetValue(0),
                        ["ismetadata"] = kind == AppModuleSchema.ComponentType.Entity,
                        ["exempt"] = false,
                    },
                }, Caller.Internal, s, default));
            }
            return app;
        }

        /// <summary>Removes what a run that was stopped may have left in the test's fixed-id range, each kind in a step of its own.</summary>
        public Task ForgetRangeAsync()
        {
            var all = Enumerable.Range(_first, last - _first + 1).Select(Fixed).ToList();
            return ForgetIdsAsync(all, all, all, all, all);
        }

        /// <summary>Removes the world's rows, app modules and principals by id, each in a step of its own.</summary>
        public Task ForgetAsync()
        {
            var taken = Enumerable.Range(_first, _next - _first).Select(Fixed).ToList();
            return ForgetIdsAsync(taken, Users, Roles, Teams, Apps);
        }

        private Task ForgetIdsAsync(List<Guid> ids, IReadOnlyCollection<Guid> users, IReadOnlyCollection<Guid> roles, IReadOnlyCollection<Guid> teams,
            IReadOnlyCollection<Guid> apps) =>
            StepsAsync([
                .. Chunks(ids).Select<string, Func<Task>>(list => () => kit.ExecAsync($"DELETE FROM data.{Target} WHERE {TargetId} IN ({list})")),
                .. Chunks(ids).Select<string, Func<Task>>(list => () => kit.ExecAsync($"DELETE FROM data.{Source} WHERE {SourceId} IN ({list})")),
                .. Chunks(ids).Select<string, Func<Task>>(list => () => kit.ExecAsync($"DELETE FROM data.{AppModuleSchema.Component} WHERE {AppModuleSchema.Component}id IN ({list})")),
                .. Chunks(apps.ToList()).Select<string, Func<Task>>(list => () => kit.ExecAsync($"DELETE FROM data.{AppModuleSchema.Component} WHERE appmoduleidunique IN ({list})")),
                .. apps.ToList().Select<Guid, Func<Task>>(app => async () =>
                {
                    if (await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.appmodule WHERE appmoduleid = @id", ("@id", app)) > 0)
                        await kit.Admin.DeleteAsync("appmodule", app);
                }),
                .. Chunks(ids).Select<string, Func<Task>>(list => () => kit.ExecAsync($"DELETE FROM data.teammembership WHERE teammembershipid IN ({list})")),
                .. Chunks(teams.ToList()).Select<string, Func<Task>>(list => () => kit.ExecAsync($"DELETE FROM data.teamroles WHERE teamid IN ({list})")),
                .. Chunks(roles.ToList()).Select<string, Func<Task>>(list => () => kit.ExecAsync($"DELETE FROM data.teamroles WHERE roleid IN ({list})")),
                () => WebApiRelationProbeTests.ForgetPrincipalsAsync(kit, users, roles, teams),
            ]);

        private static IEnumerable<string> Chunks(List<Guid> ids)
        {
            for (var i = 0; i < ids.Count; i += 200) yield return InList(ids.Skip(i).Take(200));
        }
    }

    // ==== shared pieces =============================================================================================================

    /// <summary>The golden text: the normalisation of <see cref="WebApiComputeProbeTests.Normalize"/> (the base URL, later dates, etags, versions, ids by role).</summary>
    private string Normalize(CoreScenarioKit kit, string text) => new WebApiComputeProbeTests(fx, output).Normalize(kit, text);

    private void Timed(Stopwatch clock, string test) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{test}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));

    /// <summary>A step registration's outcome, the step's id kept for the cleanup.</summary>
    private static async Task RegisterAsync(CoreScenarioKit kit, StringBuilder text, List<Guid> steps, string label, Func<Task<Guid>> register)
    {
        text.Append(label).Append(": ");
        try
        {
            steps.Add(await register());
            text.Append("registered\n");
        }
        catch (Exception ex)
        {
            text.Append(FaultText(Unwrap(ex))).Append('\n');
        }
        kit.Services.GetRequiredService<StepRegistry>().Invalidate();
    }

    /// <summary>The <c>@odata.id</c> reference of a row, single-quoted as Learn writes it.</summary>
    private static string OdataId(string set, Guid id) => $"{{'@odata.id':'{set}({id:D})'}}";

    /// <summary><c>InitializeFrom(EntityMoniker=@m,TargetEntityName=@t,TargetFieldType=@f[,SkipParentalRelationshipMapping=…])</c> with the aliases.</summary>
    private static string InitializePath(string moniker, string target, string type, string? skip = null) =>
        $"{Api}InitializeFrom(EntityMoniker=@m,TargetEntityName=@t,TargetFieldType=@f{(skip is null ? "" : ",SkipParentalRelationshipMapping=" + skip)})"
        + $"?@m={Q(moniker)}&@t={Q(target)}&@f={Q(type)}";

    private static string FieldType(string member) => $"{Ns}.TargetFieldType'{member}'";

    private static string Organization(string list, string query = "") => $"{Api}RetrieveCurrentOrganization({list}){query}";

    private static string LocalTime(string list, string query = "") => $"{Api}LocalTimeFromUtcTime({list}){query}";

    private static string Privileges(string segment, bool parentheses = true) => $"{Api}{segment}/{Ns}.RetrieveUserPrivileges{(parentheses ? "()" : "")}";

    private static string Components(string list, string query = "") => $"{Api}RetrieveAppComponents({list}){query}";

    /// <summary>The values of a full source row: one of each kind the maps carry.</summary>
    internal static void FullValues(Entity row, (Guid Account, Guid Contact, Guid Team) lookups)
    {
        row["new_text"] = "f6c4b text";
        row["new_whole"] = -42;
        row["new_decimal"] = 1234.5678m;
        row["new_float"] = 3.125d;
        row["new_money"] = new Money(99.5m);
        row["new_choice"] = new OptionSetValue(ChoiceB);
        row["new_choices"] = new OptionSetValueCollection([new OptionSetValue(ChoiceC), new OptionSetValue(ChoiceA)]);
        row["new_flag"] = true;
        row["new_when"] = new DateTime(2020, 2, 29, 13, 45, 30, DateTimeKind.Utc);
        row[AccountLookup] = new EntityReference("account", lookups.Account);
        row[ContactLookup] = new EntityReference("contact", lookups.Contact);
        row[TeamLookup] = new EntityReference("team", lookups.Team);
    }

    /// <summary>The account, the contact and the team the full source rows point at, each with a fixed id.</summary>
    internal static async Task<(Guid Account, Guid Contact, Guid Team)> LookupRowsAsync(CoreScenarioKit kit, World world, List<(string Table, Guid Id)> rows)
    {
        var account = world.Take("account");
        await kit.Admin.CreateAsync(new Entity("account", account) { ["name"] = "f6c4b account" });
        rows.Add(("account", account));
        var contact = world.Take("contact");
        await kit.Admin.CreateAsync(new Entity("contact", contact) { ["lastname"] = "f6c4b contact" });
        rows.Add(("contact", contact));
        var team = await world.TeamAsync("team of the source", "f6c4b source team", []);
        return (account, contact, team);
    }

    /// <summary>Deletes, by id, the accounts and contacts a test made.</summary>
    internal static Task ForgetLookupRowsAsync(CoreScenarioKit kit, List<(string Table, Guid Id)> rows) => StepsAsync(
        [.. rows.Select<(string Table, Guid Id), Func<Task>>(r => () => kit.ExecAsync($"DELETE FROM data.{r.Table} WHERE {r.Table}id = '{r.Id:D}'"))]);

    /// <summary>Removes, by id, the accounts and contacts of a test's range that a stopped run may have left.</summary>
    internal static Task ForgetLookupRangeAsync(CoreScenarioKit kit, int first, int last)
    {
        var all = InList(Enumerable.Range(first, last - first + 1).Select(Fixed));
        return StepsAsync(() => kit.ExecAsync($"DELETE FROM data.account WHERE accountid IN ({all})"),
            () => kit.ExecAsync($"DELETE FROM data.contact WHERE contactid IN ({all})"));
    }

    // ==== Contexts_are_todays =======================================================================================================

    /// <summary>
    /// <c>contexts.txt</c>: <c>ContextDumpPlugin</c> at stages 10, 20 and 40 (rank 1), a webhook step at 40 (rank 3) and an asynchronous
    /// <c>ContextDumpPlugin</c> step at 40 (rank 5) on Retrieve of <c>organization</c>, then section <c>registrations</c>, the
    /// arrangement's outcome for each of the five function messages. Then RetrieveCurrentOrganization with each
    /// <c>AccessType</c> form as the administrator and with the default form as each caller, and each other route once as the
    /// administrator: per case the request and the answer, the dumps in sequence order, each webhook body, the queued jobs (S.2f6c4b,
    /// Decisions 4 and 5).
    /// </summary>
    [Fact]
    public async Task Contexts_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 0, 499);
        var endpoint = world.Take("endpoint");
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await StepsAsync(world.ForgetRangeAsync, () => ForgetEndpointAsync(kit, endpoint));
        var dumpsAtStart = await DumpIdsAsync(kit);
        var jobsAtStart = await JobIdsAsync(kit);
        try
        {
            var log = ("prvCreate" + kit.Store.GetTable(TestEntities.PipeLog2)!.SchemaName, DepthMask.Global);
            var (member, memberOid) = await world.UserAsync("member", "f6c4b contexts member", ("prvReadOrganization", DepthMask.Global), log);
            var (_, otherOid) = await world.UserAsync("member without the privileges", "f6c4b contexts other", (Privilege(kit, "Read", Source), DepthMask.Basic), log);
            var (_, noRoleOid) = await world.UserAsync("member without a role", "f6c4b contexts no role");
            var app = await world.AppAsync("app", "new_f6c4bcontexts");
            var source = await world.RowAsync(Source, "source row");

            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var dumpType = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, DumpType);
            types.Add(dumpType);
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, endpoint)
            {
                ["name"] = "f6c4b contexts hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f6c4b-k3y",
            });
            dump.Section("registrations");
            kit.Name(SdkMessageCatalog.FilterId("Retrieve", "organization"), "sdkmessagefilter Retrieve of organization");
            foreach (var stage in new[] { 10, 20, 40 })
                await RegisterAsync(kit, dump.Text, steps, $"ContextDumpPlugin at {I(stage)} on Retrieve of organization",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, "Retrieve", "organization", stage, rank: 1, config: TestEntities.PipeLog2));
            await RegisterAsync(kit, dump.Text, steps, "webhook at 40 on Retrieve of organization",
                () => WebApiBulkProbeTests.WebhookStepAsync(kit, endpoint, "Retrieve", "organization", 3));
            await RegisterAsync(kit, dump.Text, steps, "asynchronous ContextDumpPlugin at 40 on Retrieve of organization",
                () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, "Retrieve", "organization", 40, mode: 1, rank: 5, config: TestEntities.PipeLog2));
            foreach (var message in FunctionMessages)
                await RegisterAsync(kit, dump.Text, steps, $"ContextDumpPlugin at 40 on {message}",
                    () => PluginTestHelper.RegisterStepAsync(kit.Admin, dumpType, message, null, 40, rank: 2, config: TestEntities.PipeLog2));

            async Task CaseAsync(string label, string path, Guid? objectId = null, string? caller = null)
            {
                var arranged = await DumpIdsAsync(kit);
                var jobsBefore = await JobIdsAsync(kit);
                while (receiver.Requests.TryDequeue(out _)) { }
                await dump.CaseAsync(label, HttpMethod.Get, path, null, null, objectId, caller);
                dump.Text.Append(await DumpsAsync(kit, arranged));
                var bodies = receiver.Requests.ToList();
                dump.Text.Append("  webhook bodies: ").Append(I(bodies.Count)).Append('\n');
                foreach (var received in bodies) dump.Text.Append(Indent(Payload(received.Text, sortKeyValues: false), 4));
                receiver.Errors.Should().BeEmpty();
                dump.Text.Append(await WebApiBulkProbeTests.OrderedJobsAsync(kit, jobsBefore));
                await StepsAsync(() => ForgetDumpsAsync(kit, arranged), () => ForgetJobsAsync(kit, jobsBefore));
            }

            dump.Section("RetrieveCurrentOrganization");
            foreach (var (label, list, query) in new[]
                     {
                         ("AccessType inline, the qualified literal", $"AccessType={Ns}.EndpointAccessType'Default'", ""),
                         ("AccessType as an alias", "AccessType=@p", "?@p=" + Q($"{Ns}.EndpointAccessType'Internet'")),
                         ("AccessType a quoted name", "AccessType='Intranet'", ""),
                         ("AccessType a bare name", "AccessType=Default", ""),
                         ("AccessType a number", "AccessType=1", ""),
                         ("AccessType a number as an alias", "AccessType=@p", "?@p=2"),
                     })
                await CaseAsync("RetrieveCurrentOrganization, " + label, Organization(list, query));
            var defaultForm = Organization("AccessType=@p", "?@p=" + Q($"{Ns}.EndpointAccessType'Default'"));
            foreach (var (who, objectId) in new[]
                     {
                         ("a member with the privileges", memberOid), ("a member without the privileges", otherOid),
                         ("a member without a role", noRoleOid), ("the non-member", NonMember),
                     })
                await CaseAsync("RetrieveCurrentOrganization, " + who, defaultForm, objectId, who);

            dump.Section("the other routes");
            await CaseAsync("WhoAmI", Api + "WhoAmI");
            await CaseAsync("RetrieveUserPrivileges", Privileges($"{Set(kit, "systemuser")}({member:D})"));
            await CaseAsync("RetrieveAppComponents", Components($"AppModuleId={app:D}"));
            await CaseAsync("InitializeFrom", InitializePath(OdataId(Set(kit, Source), source), $"'{Target}'", FieldType("ValidForCreate")));
            await CaseAsync("LocalTimeFromUtcTime", LocalTime("TimeZoneCode=110,UtcTime=2023-03-26T00:30:00Z"));
        }
        finally
        {
            options.WebhookAllowAnyPort = allowAnyPort;
            await StepsAsync(
                () => ForgetRegistrationsAsync(kit, steps, types),
                () => ForgetEndpointAsync(kit, endpoint),
                world.ForgetAsync,
                () => ForgetDumpsAsync(kit, dumpsAtStart),
                () => ForgetJobsAsync(kit, jobsAtStart));
        }
        CoreDump.AssertGolden("contexts.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Contexts_are_todays));
    }

    // ==== Answers_are_todays ========================================================================================================

    /// <summary>
    /// <c>answers.txt</c>, as the administrator unless a case names another caller. Section <c>WhoAmI</c>: as each member. Section
    /// <c>RetrieveCurrentOrganization</c>: as each member. Section <c>RetrieveUserPrivileges</c>: users with roles at each depth the reader
    /// produces, with no role, through a team role only, an own role and a team role on one privilege, two own roles on one privilege; bound
    /// with and without <c>()</c>. Section <c>RetrieveAppComponents</c>: an app with no component and one with components of several kinds,
    /// the id inline, quoted and as an alias. Section <c>InitializeFrom</c>: a full, a partial and an empty source row, each
    /// <c>TargetFieldType</c> member, <c>SkipParentalRelationshipMapping</c> true, false and absent, each accepted form of each parameter.
    /// Section <c>LocalTimeFromUtcTime</c>: codes on both sides of the date line, the hours around a daylight-saving change in each
    /// direction, <c>UtcTime</c> with <c>Z</c>, with an offset and as an alias. Section <c>organization service</c>: LocalTimeFromUtcTime and
    /// UtcTimeFromLocalTime through the SDK member for the same inputs, each <see cref="DateTimeKind"/> (S.2f6c4b, Decisions 6 and 7).
    /// </summary>
    [Fact]
    public async Task Answers_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 500, 1499);
        var lookups = new List<(string Table, Guid Id)>();
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await StepsAsync(world.ForgetRangeAsync, () => ForgetLookupRangeAsync(kit, 500, 1499));
        string[] privileges = ["prvReadAccount", "prvWriteAccount", "prvCreateAccount", "prvDeleteAccount", "prvReadContact", "prvWriteContact"];
        foreach (var privilege in privileges) kit.Name(PrivilegeNames.IdOf(privilege), privilege);
        try
        {
            var (member, memberOid) = await world.UserAsync("member", "f6c4b answers member", ("prvReadOrganization", DepthMask.Global));
            var (_, otherOid) = await world.UserAsync("member without the privileges", "f6c4b answers other", (Privilege(kit, "Read", Source), DepthMask.Basic));
            (string Who, Guid ObjectId)[] members =
                [("the administrator", fx.AdminObjectId), ("a member with the privileges", memberOid), ("a member without the privileges", otherOid)];

            dump.Section("WhoAmI");
            foreach (var (who, objectId) in members) await dump.CaseAsync("WhoAmI, " + who, HttpMethod.Get, Api + "WhoAmI", null, null, objectId, who);

            dump.Section("RetrieveCurrentOrganization");
            foreach (var (who, objectId) in members)
                await dump.CaseAsync("RetrieveCurrentOrganization, " + who, HttpMethod.Get, Organization("AccessType=@p", "?@p=" + Q($"{Ns}.EndpointAccessType'Default'")),
                    null, null, objectId, who);

            dump.Section("RetrieveUserPrivileges");
            var users = Set(kit, "systemuser");
            var (eachDepth, _) = await world.UserAsync("user with a role at each depth", "f6c4b each depth",
                ("prvReadAccount", DepthMask.Basic), ("prvWriteAccount", DepthMask.Local), ("prvCreateAccount", DepthMask.Deep), ("prvDeleteAccount", DepthMask.Global));
            var (noRole, _) = await world.UserAsync("user without a role", "f6c4b no role");
            var (teamOnly, _) = await world.UserAsync("user with a team role only", "f6c4b team only");
            await world.TeamAsync("team of the user with a team role only", "f6c4b team only team", [teamOnly], ("prvReadContact", DepthMask.Global));
            var (both, _) = await world.UserAsync("user with an own role and a team role", "f6c4b both", ("prvReadContact", DepthMask.Local));
            await world.TeamAsync("team of the user with an own role and a team role", "f6c4b both team", [both],
                ("prvReadContact", DepthMask.Global), ("prvWriteContact", DepthMask.Deep));
            var (two, _) = await world.UserAsync("user with two own roles", "f6c4b two roles", ("prvReadAccount", DepthMask.Basic));
            await world.RoleOfAsync(two, "second role of the user with two own roles", "f6c4b two roles second", false,
                ("prvReadAccount", DepthMask.Deep), ("prvWriteAccount", DepthMask.Basic));
            foreach (var (label, user) in new[]
                     {
                         ("a role at each depth", eachDepth), ("no role", noRole), ("a team role only", teamOnly),
                         ("an own role and a team role", both), ("two own roles", two), ("a member with the privileges", member),
                     })
                await dump.CaseAsync("RetrieveUserPrivileges, " + label, HttpMethod.Get, Privileges($"{users}({user:D})"));
            await dump.CaseAsync("RetrieveUserPrivileges, a role at each depth, without ()", HttpMethod.Get, Privileges($"{users}({eachDepth:D})", parentheses: false));
            await dump.CaseAsync("RetrieveUserPrivileges, no role, without ()", HttpMethod.Get, Privileges($"{users}({noRole:D})", parentheses: false));

            dump.Section("RetrieveAppComponents");
            var sourceMetadata = kit.Store.GetTable(Source)!.MetadataId!.Value;
            kit.Name(sourceMetadata, "metadata id of the source table");
            var empty = await world.AppAsync("app without a component", "new_f6c4bempty");
            var full = await world.AppAsync("app with components", "new_f6c4bfull",
                (AppModuleSchema.ComponentType.Entity, sourceMetadata),
                (AppModuleSchema.ComponentType.View, world.Take("view")),
                (AppModuleSchema.ComponentType.BusinessProcessFlow, world.Take("process")),
                (AppModuleSchema.ComponentType.Chart, world.Take("chart")),
                (AppModuleSchema.ComponentType.Form, world.Take("form")),
                (AppModuleSchema.ComponentType.SiteMap, world.Take("site map")));
            await dump.CaseAsync("RetrieveAppComponents, an app without a component", HttpMethod.Get, Components($"AppModuleId={empty:D}"));
            await dump.CaseAsync("RetrieveAppComponents, an app with components", HttpMethod.Get, Components($"AppModuleId={full:D}"));
            await dump.CaseAsync("RetrieveAppComponents, AppModuleId quoted", HttpMethod.Get, Components($"AppModuleId='{full:D}'"));
            await dump.CaseAsync("RetrieveAppComponents, AppModuleId as an alias", HttpMethod.Get, Components("AppModuleId=@p", $"?@p={full:D}"));
            await dump.CaseAsync("RetrieveAppComponents, AppModuleId as an alias, quoted", HttpMethod.Get, Components("AppModuleId=@p", $"?@p='{empty:D}'"));

            dump.Section("InitializeFrom");
            var related = await LookupRowsAsync(kit, world, lookups);
            var fullRow = await world.RowAsync(Source, "full source row", r => FullValues(r, related));
            var partialRow = await world.RowAsync(Source, "partial source row", r =>
            {
                r["new_text"] = "f6c4b partial";
                r["new_whole"] = 0;
                r["new_flag"] = false;
                r["new_decimal"] = null;
                r[AccountLookup] = null;
            });
            var emptyRow = await world.RowAsync(Source, "empty source row");
            var sourceSet = Set(kit, Source);
            var target = $"'{Target}'";
            foreach (var fieldType in new[] { "All", "ValidForCreate", "ValidForUpdate", "ValidForRead" })
                await dump.CaseAsync("InitializeFrom, the full row, " + fieldType, HttpMethod.Get, InitializePath(OdataId(sourceSet, fullRow), target, FieldType(fieldType)));
            foreach (var skip in new[] { "true", "false" })
                await dump.CaseAsync("InitializeFrom, the full row, SkipParentalRelationshipMapping " + skip, HttpMethod.Get,
                    InitializePath(OdataId(sourceSet, fullRow), target, FieldType("ValidForCreate"), skip));
            await dump.CaseAsync("InitializeFrom, the partial row", HttpMethod.Get, InitializePath(OdataId(sourceSet, partialRow), target, FieldType("All")));
            await dump.CaseAsync("InitializeFrom, the empty row", HttpMethod.Get, InitializePath(OdataId(sourceSet, emptyRow), target, FieldType("All")));
            await dump.CaseAsync("InitializeFrom, the empty row, SkipParentalRelationshipMapping true", HttpMethod.Get,
                InitializePath(OdataId(sourceSet, emptyRow), target, FieldType("All"), "true"));
            await dump.CaseAsync("InitializeFrom, EntityMoniker with a full URL", HttpMethod.Get,
                InitializePath($"{{'@odata.id':'{fx.BaseUrl.TrimEnd('/')}{Api}{sourceSet}({fullRow:D})'}}", target, FieldType("All")));
            await dump.CaseAsync("InitializeFrom, EntityMoniker double-quoted", HttpMethod.Get,
                InitializePath($"{{\"@odata.id\":\"{sourceSet}({fullRow:D})\"}}", target, FieldType("All")));
            await dump.CaseAsync("InitializeFrom, TargetFieldType a quoted name", HttpMethod.Get, InitializePath(OdataId(sourceSet, fullRow), target, "'ValidForRead'"));
            await dump.CaseAsync("InitializeFrom, the parameters inline", HttpMethod.Get,
                $"{Api}InitializeFrom(EntityMoniker={OdataId(sourceSet, emptyRow)},TargetEntityName={target},TargetFieldType={FieldType("All")})");
            await dump.CaseAsync("InitializeFrom, the parameters in another order", HttpMethod.Get,
                $"{Api}InitializeFrom(TargetFieldType=@f,SkipParentalRelationshipMapping=false,TargetEntityName=@t,EntityMoniker=@m)"
                + $"?@m={Q(OdataId(sourceSet, emptyRow))}&@t={Q(target)}&@f={Q(FieldType("All"))}");
            await dump.CaseAsync("InitializeFrom, TargetEntityName in another casing", HttpMethod.Get,
                InitializePath(OdataId(sourceSet, emptyRow), "'NEW_F6C4BTARGET'", FieldType("All")));

            dump.Section("LocalTimeFromUtcTime");
            foreach (var (label, code, utc) in TimeCases)
                await dump.CaseAsync($"LocalTimeFromUtcTime, {label}", HttpMethod.Get, LocalTime($"TimeZoneCode={I(code)},UtcTime={utc}"));
            await dump.CaseAsync("LocalTimeFromUtcTime, UtcTime with an offset", HttpMethod.Get, LocalTime("TimeZoneCode=110,UtcTime=2023-03-26T03:30:00+02:00"));
            await dump.CaseAsync("LocalTimeFromUtcTime, UtcTime with a negative offset", HttpMethod.Get, LocalTime("TimeZoneCode=35,UtcTime=2023-11-05T01:30:00-04:00"));
            await dump.CaseAsync("LocalTimeFromUtcTime, UtcTime with fractions", HttpMethod.Get, LocalTime("TimeZoneCode=110,UtcTime=2023-03-26T00:59:59.999Z"));
            await dump.CaseAsync("LocalTimeFromUtcTime, UtcTime without a zone", HttpMethod.Get, LocalTime("TimeZoneCode=110,UtcTime=2023-03-26T01:30:00"));
            await dump.CaseAsync("LocalTimeFromUtcTime, the parameters as aliases", HttpMethod.Get,
                LocalTime("TimeZoneCode=@c,UtcTime=@u", "?@c=255&@u=" + Q("2023-04-01T15:30:00Z")));
            await dump.CaseAsync("LocalTimeFromUtcTime, the parameters in another order", HttpMethod.Get, LocalTime("UtcTime=2023-04-01T16:30:00Z,TimeZoneCode=255"));
            await dump.CaseAsync("LocalTimeFromUtcTime, the values quoted", HttpMethod.Get, LocalTime("TimeZoneCode='4',UtcTime='2023-06-15T12:00:00Z'"));

            dump.Section("organization service");
            var service = kit.Admin;
            foreach (var (label, code, utc) in TimeCases)
            {
                var instant = DateTime.Parse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                foreach (var kind in new[] { DateTimeKind.Utc, DateTimeKind.Unspecified, DateTimeKind.Local })
                {
                    // A Local value holds the same instant (LocalTimeFromUtcTime) or the same wall clock (UtcTimeFromLocalTime) whatever the
                    // host's zone, so the line does not depend on it.
                    var time = kind == DateTimeKind.Local ? instant.ToLocalTime() : DateTime.SpecifyKind(instant, kind);
                    dump.Line($"LocalTimeFromUtcTime, {label}, UtcTime {utc} as {kind}: "
                              + await TimeOutcomeAsync(() => service.ExecuteAsync(new LocalTimeFromUtcTimeRequest { TimeZoneCode = code, UtcTime = time })));
                    var wall = DateTime.SpecifyKind(instant, kind);
                    dump.Line($"UtcTimeFromLocalTime, {label}, LocalTime {utc.TrimEnd('Z')} as {kind}: "
                              + await TimeOutcomeAsync(() => service.ExecuteAsync(new UtcTimeFromLocalTimeRequest { TimeZoneCode = code, LocalTime = wall })));
                }
            }
        }
        finally
        {
            await StepsAsync(world.ForgetAsync, () => ForgetLookupRowsAsync(kit, lookups));
        }
        CoreDump.AssertGolden("answers.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Answers_are_todays));
    }

    /// <summary>
    /// The time zone cases (dates before 2024, which the normalisation keeps): codes on both sides of the date line, and the seconds before
    /// and at a daylight-saving change in each direction in Berlin (110), New York (35) and Sydney (255).
    /// </summary>
    internal static readonly (string Label, int Code, string Utc)[] TimeCases =
    [
        ("Dateline Standard Time (0)", 0, "2023-06-15T12:00:00Z"),
        ("Samoa Standard Time (1)", 1, "2023-06-15T12:00:00Z"),
        ("Tonga Standard Time (300)", 300, "2023-06-15T12:00:00Z"),
        ("Berlin, before the spring change", 110, "2023-03-26T00:59:59Z"),
        ("Berlin, at the spring change", 110, "2023-03-26T01:00:00Z"),
        ("Berlin, before the autumn change", 110, "2023-10-29T00:59:59Z"),
        ("Berlin, at the autumn change", 110, "2023-10-29T01:00:00Z"),
        ("New York, at the spring change", 35, "2023-03-12T07:00:00Z"),
        ("New York, at the autumn change", 35, "2023-11-05T06:00:00Z"),
        ("Sydney, before the autumn change", 255, "2023-04-01T15:59:59Z"),
        ("Sydney, at the autumn change", 255, "2023-04-01T16:00:00Z"),
        ("Sydney, at the spring change", 255, "2023-09-30T16:00:00Z"),
    ];

    private static string TimeText(DateTime time) =>
        time.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + " (" + time.Kind.ToString() + ")";

    /// <summary>The answer of a time zone message: its type, name and each result as <see cref="TimeText"/>; or the fault.</summary>
    private static async Task<string> TimeOutcomeAsync(Func<Task<OrganizationResponse>> call)
    {
        try
        {
            var response = await call();
            return "OK " + response.GetType().Name + " " + response.ResponseName + string.Concat(response.Results.Select(r =>
                " " + r.Key + "=" + (r.Value is DateTime d ? TimeText(d) : r.Value?.GetType().Name ?? "null")));
        }
        catch (Exception ex)
        {
            return FaultText(Unwrap(ex));
        }
    }

    // ==== Faults_are_todays =========================================================================================================

    /// <summary>
    /// <c>faults.txt</c>. Section <c>http</c>: for each route the valid request and the requests that differ from it by one input, as the
    /// administrator, a member with the privileges, a member without them and the non-member. Section <c>batch</c>: each route in a
    /// <c>$batch</c> change set and as a batch request outside a change set. Section <c>organization service</c>: through the SDK member,
    /// the five messages and the organization row read under the migration lock and in an open change set (not committed), and the time
    /// zone messages with a parameter missing, of another CLR type or with an unknown code, each outcome on one line (S.2f6c4b, Decisions
    /// 2, 6 and 8).
    /// </summary>
    [Fact]
    public async Task Faults_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 1500, 2999);
        var lookups = new List<(string Table, Guid Id)>();
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await StepsAsync(world.ForgetRangeAsync, () => ForgetLookupRangeAsync(kit, 1500, 2999));
        var jobsAtStart = await JobIdsAsync(kit);
        try
        {
            var (member, memberOid) = await world.UserAsync("member", "f6c4b member",
                ("prvReadOrganization", DepthMask.Global), (Privilege(kit, "Read", "systemuser"), DepthMask.Global), (Privilege(kit, "Read", "appmodule"), DepthMask.Global),
                (Privilege(kit, "Read", Source), DepthMask.Global), (Privilege(kit, "Read", Target), DepthMask.Global));
            var (_, otherOid) = await world.UserAsync("member without the privileges", "f6c4b other", (Privilege(kit, "Read", Source), DepthMask.Basic));
            (string Who, Guid ObjectId)[] callers =
            [
                ("the administrator", fx.AdminObjectId), ("a member with the privileges", memberOid),
                ("a member without the privileges", otherOid), ("the non-member", NonMember),
            ];
            var app = await world.AppAsync("app", "new_f6c4bfaults", (AppModuleSchema.ComponentType.Entity, kit.Store.GetTable(Source)!.MetadataId!.Value));
            var related = await LookupRowsAsync(kit, world, lookups);
            var row = await world.RowAsync(Source, "source row", r => FullValues(r, related));
            var targetRow = await world.RowAsync(Target, "target row");
            var missing = world.Take("missing record");
            var users = Set(kit, "systemuser");
            var sourceSet = Set(kit, Source);
            var moniker = OdataId(sourceSet, row);
            var target = $"'{Target}'";
            var all = FieldType("All");

            dump.Section("http");
            foreach (var (who, objectId) in callers)
            {
                dump.Text.Append("=== as ").Append(who).Append(" ===\n");
                Task Get(string label, string path) => dump.CaseAsync(label, HttpMethod.Get, path, null, null, objectId, who);

                // ---- WhoAmI
                await Get("WhoAmI", Api + "WhoAmI");
                await Get("WhoAmI, with ()", Api + "WhoAmI()");
                await Get("WhoAmI, the name in another casing", Api + "whoami");
                await Get("WhoAmI, with the namespace", $"{Api}{Ns}.WhoAmI");
                await Get("WhoAmI, with a query", Api + "WhoAmI?$select=UserId");
                await dump.CaseAsync("WhoAmI, called with POST", HttpMethod.Post, Api + "WhoAmI", "{}", null, objectId, who);

                // ---- RetrieveCurrentOrganization
                var access = "?@p=" + Q($"{Ns}.EndpointAccessType'Default'");
                await Get("RetrieveCurrentOrganization", Organization("AccessType=@p", access));
                await Get("RetrieveCurrentOrganization, AccessType missing", Organization(""));
                await Get("RetrieveCurrentOrganization, no parameter list", Api + "RetrieveCurrentOrganization");
                await Get("RetrieveCurrentOrganization, an unknown parameter", Organization("AccessType=@p,Foo=1", access));
                await Get("RetrieveCurrentOrganization, AccessType given twice", Organization("AccessType=@p,AccessType=@p", access));
                await Get("RetrieveCurrentOrganization, the parameter in another casing", Organization("accesstype=@p", access));
                await Get("RetrieveCurrentOrganization, an unknown member", Organization("AccessType='Foo'"));
                await Get("RetrieveCurrentOrganization, a member in another casing", Organization("AccessType='default'"));
                await Get("RetrieveCurrentOrganization, the number 3", Organization("AccessType=3"));
                await Get("RetrieveCurrentOrganization, the number -1", Organization("AccessType=-1"));
                await Get("RetrieveCurrentOrganization, another enumeration", Organization($"AccessType={Ns}.Other'Default'"));
                await Get("RetrieveCurrentOrganization, an alias the query lacks", Organization("AccessType=@p"));
                await Get("RetrieveCurrentOrganization, an empty alias", Organization("AccessType=@p", "?@p="));
                await Get("RetrieveCurrentOrganization, the name in another casing", $"{Api}retrievecurrentorganization(AccessType=@p){access}");

                // ---- RetrieveUserPrivileges
                await Get("RetrieveUserPrivileges", Privileges($"{users}({member:D})"));
                await Get("RetrieveUserPrivileges, without ()", Privileges($"{users}({member:D})", parentheses: false));
                await Get("RetrieveUserPrivileges of a user that does not exist", Privileges($"{users}({missing:D})"));
                await Get("RetrieveUserPrivileges of a user that does not exist, without ()", Privileges($"{users}({missing:D})", parentheses: false));
                await Get("RetrieveUserPrivileges, a key that is not a GUID", Privileges($"{users}(f6c4b)"));
                await Get("RetrieveUserPrivileges, a key in braces", Privileges($"{users}({{{member:D}}})"));
                await Get("RetrieveUserPrivileges, no key", Privileges(users));
                await Get("RetrieveUserPrivileges, bound to another set", Privileges($"{sourceSet}({row:D})"));
                await Get("RetrieveUserPrivileges, bound to an unknown set", Privileges($"new_f6c4bnosuches({member:D})"));
                await Get("RetrieveUserPrivileges, the name in another casing", $"{Api}{users}({member:D})/{Ns}.retrieveuserprivileges()");
                await Get("RetrieveUserPrivileges, without the namespace", $"{Api}{users}({member:D})/RetrieveUserPrivileges()");
                await Get("RetrieveUserPrivileges, with a parameter", $"{Api}{users}({member:D})/{Ns}.RetrieveUserPrivileges(UserId={member:D})");
                await Get("RetrieveUserPrivileges, unbound", $"{Api}RetrieveUserPrivileges(UserId={member:D})");

                // ---- RetrieveAppComponents
                await Get("RetrieveAppComponents", Components($"AppModuleId={app:D}"));
                await Get("RetrieveAppComponents of an app that does not exist", Components($"AppModuleId={missing:D}"));
                await Get("RetrieveAppComponents, AppModuleId missing", Components(""));
                await Get("RetrieveAppComponents, no parameter list", Api + "RetrieveAppComponents");
                await Get("RetrieveAppComponents, AppModuleId not a GUID", Components("AppModuleId=f6c4b"));
                await Get("RetrieveAppComponents, AppModuleId the empty GUID", Components($"AppModuleId={Guid.Empty:D}"));
                await Get("RetrieveAppComponents, AppModuleId in braces", Components($"AppModuleId={{{app:D}}}"));
                await Get("RetrieveAppComponents, AppModuleId double-quoted", Components($"AppModuleId=\"{app:D}\""));
                await Get("RetrieveAppComponents, an alias the query lacks", Components("AppModuleId=@p"));
                await Get("RetrieveAppComponents, AppModuleId given twice", Components($"AppModuleId={app:D},AppModuleId={app:D}"));
                await Get("RetrieveAppComponents, an unknown parameter", Components($"AppModuleId={app:D},Foo=1"));
                await Get("RetrieveAppComponents, the parameter in another casing", Components($"appmoduleid={app:D}"));
                await Get("RetrieveAppComponents, the name in another casing", $"{Api}retrieveappcomponents(AppModuleId={app:D})");

                // ---- InitializeFrom
                string Init(string list, string query) => $"{Api}InitializeFrom({list}){query}";
                var aliases = $"?@m={Q(moniker)}&@t={Q(target)}&@f={Q(all)}";
                await Get("InitializeFrom", InitializePath(moniker, target, all));
                await Get("InitializeFrom, EntityMoniker missing", Init("TargetEntityName=@t,TargetFieldType=@f", aliases));
                await Get("InitializeFrom, TargetEntityName missing", Init("EntityMoniker=@m,TargetFieldType=@f", aliases));
                await Get("InitializeFrom, TargetFieldType missing", Init("EntityMoniker=@m,TargetEntityName=@t", aliases));
                await Get("InitializeFrom, no parameter", Init("", ""));
                await Get("InitializeFrom, an unknown parameter", Init("EntityMoniker=@m,TargetEntityName=@t,TargetFieldType=@f,Foo=1", aliases));
                await Get("InitializeFrom, the parameter in another casing", Init("entitymoniker=@m,TargetEntityName=@t,TargetFieldType=@f", aliases));
                await Get("InitializeFrom, TargetEntityName given twice", Init($"EntityMoniker=@m,TargetEntityName='{Source}',TargetEntityName=@t,TargetFieldType=@f", aliases));
                await Get("InitializeFrom, EntityMoniker given twice",
                    Init($"EntityMoniker={OdataId(sourceSet, missing)},EntityMoniker=@m,TargetEntityName=@t,TargetFieldType=@f", aliases));
                await Get("InitializeFrom, TargetFieldType given twice",
                    Init($"EntityMoniker=@m,TargetEntityName=@t,TargetFieldType={FieldType("ValidForRead")},TargetFieldType=@f", aliases));
                await Get("InitializeFrom, SkipParentalRelationshipMapping given twice",
                    Init("EntityMoniker=@m,TargetEntityName=@t,TargetFieldType=@f,SkipParentalRelationshipMapping=true,SkipParentalRelationshipMapping=false", aliases));
                await Get("InitializeFrom, an alias the query lacks", Init("EntityMoniker=@m,TargetEntityName=@t,TargetFieldType=@x", aliases));
                await Get("InitializeFrom, EntityMoniker of an unknown set", InitializePath(OdataId("new_f6c4bnosuches", row), target, all));
                await Get("InitializeFrom, EntityMoniker with a key that is not a GUID", InitializePath($"{{'@odata.id':'{sourceSet}(f6c4b)'}}", target, all));
                await Get("InitializeFrom, EntityMoniker without @odata.id", InitializePath($"{{'id':'{sourceSet}({row:D})'}}", target, all));
                await Get("InitializeFrom, EntityMoniker a string", InitializePath($"'{sourceSet}({row:D})'", target, all));
                await Get("InitializeFrom, EntityMoniker of a row that does not exist", InitializePath(OdataId(sourceSet, missing), target, all));
                await Get("InitializeFrom, TargetEntityName unquoted", InitializePath(moniker, Target, all));
                await Get("InitializeFrom, TargetEntityName double-quoted", InitializePath(moniker, $"\"{Target}\"", all));
                await Get("InitializeFrom, TargetEntityName an unknown table", InitializePath(moniker, "'new_f6c4bnosuch'", all));
                await Get("InitializeFrom, TargetEntityName a table without a map", InitializePath(moniker, "'account'", all));
                await Get("InitializeFrom, from the target to the source", InitializePath(OdataId(Set(kit, Target), targetRow), $"'{Source}'", all));
                await Get("InitializeFrom, TargetFieldType a number", InitializePath(moniker, target, "1"));
                await Get("InitializeFrom, TargetFieldType a bare name", InitializePath(moniker, target, "All"));
                await Get("InitializeFrom, TargetFieldType an unknown member", InitializePath(moniker, target, FieldType("Everything")));
                await Get("InitializeFrom, TargetFieldType a member in another casing", InitializePath(moniker, target, FieldType("all")));
                await Get("InitializeFrom, TargetFieldType of another enumeration", InitializePath(moniker, target, $"{Ns}.Other'All'"));
                await Get("InitializeFrom, SkipParentalRelationshipMapping TRUE", InitializePath(moniker, target, all, "TRUE"));
                await Get("InitializeFrom, SkipParentalRelationshipMapping False", InitializePath(moniker, target, all, "False"));
                await Get("InitializeFrom, SkipParentalRelationshipMapping 1", InitializePath(moniker, target, all, "1"));
                await Get("InitializeFrom, SkipParentalRelationshipMapping empty", InitializePath(moniker, target, all, "''"));
                await Get("InitializeFrom, the name in another casing", $"{Api}initializefrom(EntityMoniker=@m,TargetEntityName=@t,TargetFieldType=@f){aliases}");

                // ---- LocalTimeFromUtcTime
                await Get("LocalTimeFromUtcTime", LocalTime("TimeZoneCode=110,UtcTime=2023-03-26T01:30:00Z"));
                await Get("LocalTimeFromUtcTime, an unknown code", LocalTime("TimeZoneCode=9999,UtcTime=2023-03-26T01:30:00Z"));
                await Get("LocalTimeFromUtcTime, a negative code", LocalTime("TimeZoneCode=-1,UtcTime=2023-03-26T01:30:00Z"));
                await Get("LocalTimeFromUtcTime, TimeZoneCode missing", LocalTime("UtcTime=2023-03-26T01:30:00Z"));
                await Get("LocalTimeFromUtcTime, UtcTime missing", LocalTime("TimeZoneCode=110"));
                await Get("LocalTimeFromUtcTime, no parameter", LocalTime(""));
                await Get("LocalTimeFromUtcTime, TimeZoneCode without a value", LocalTime("TimeZoneCode=,UtcTime=2023-03-26T01:30:00Z"));
                await Get("LocalTimeFromUtcTime, an unknown parameter", LocalTime("TimeZoneCode=110,UtcTime=2023-03-26T01:30:00Z,Foo=1"));
                await Get("LocalTimeFromUtcTime, TimeZoneCode given twice", LocalTime("TimeZoneCode=110,TimeZoneCode=35,UtcTime=2023-03-26T01:30:00Z"));
                await Get("LocalTimeFromUtcTime, UtcTime given twice", LocalTime("TimeZoneCode=110,UtcTime=2023-03-26T00:30:00Z,UtcTime=2023-03-26T01:30:00Z"));
                await Get("LocalTimeFromUtcTime, the parameter in another casing", LocalTime("timezonecode=110,UtcTime=2023-03-26T01:30:00Z"));
                await Get("LocalTimeFromUtcTime, TimeZoneCode not an integer", LocalTime("TimeZoneCode=1.5,UtcTime=2023-03-26T01:30:00Z"));
                await Get("LocalTimeFromUtcTime, UtcTime a date without time", LocalTime("TimeZoneCode=110,UtcTime=2023-03-26"));
                await Get("LocalTimeFromUtcTime, UtcTime not a date", LocalTime("TimeZoneCode=110,UtcTime=f6c4b"));
                await Get("LocalTimeFromUtcTime, an alias the query lacks", LocalTime("TimeZoneCode=@c,UtcTime=2023-03-26T01:30:00Z"));
                await Get("LocalTimeFromUtcTime, the name in another casing", $"{Api}localtimefromutctime(TimeZoneCode=110,UtcTime=2023-03-26T01:30:00Z)");
                await Get("UtcTimeFromLocalTime", $"{Api}UtcTimeFromLocalTime(TimeZoneCode=110,LocalTime=2023-03-26T01:30:00Z)");
            }

            // ---- $batch
            dump.Section("batch");
            const string Batch = "batch_f6c4b", ChangeSet = "changeset_f6c4b";
            static string Part(string url, string contentId) =>
                "Content-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n" + $"Content-ID: {contentId}\r\n\r\n" + $"GET {url} HTTP/1.1\r\n\r\n";
            static string InChangeSet(string part) =>
                $"--{Batch}\r\nContent-Type: multipart/mixed; boundary={ChangeSet}\r\n\r\n--{ChangeSet}\r\n" + part + $"--{ChangeSet}--\r\n--{Batch}--\r\n";
            static string Outside(string part) => $"--{Batch}\r\n" + part + $"--{Batch}--\r\n";
            var batchType = $"multipart/mixed; boundary=\"{Batch}\"";
            (string Label, string Url)[] forms =
            [
                ("WhoAmI", Api + "WhoAmI"),
                ("RetrieveCurrentOrganization", Organization("AccessType=@p", "?@p=" + Q($"{Ns}.EndpointAccessType'Default'"))),
                ("RetrieveUserPrivileges", Privileges($"{users}({member:D})")),
                ("RetrieveUserPrivileges, without ()", Privileges($"{users}({member:D})", parentheses: false)),
                ("RetrieveAppComponents", Components($"AppModuleId={app:D}")),
                ("InitializeFrom", InitializePath(moniker, target, all)),
                ("LocalTimeFromUtcTime", LocalTime("TimeZoneCode=110,UtcTime=2023-03-26T01:30:00Z")),
            ];
            foreach (var (label, url) in forms)
            {
                await dump.CaseAsync("a change set: " + label, HttpMethod.Post, Api + "$batch", InChangeSet(Part(url, "1")), batchType);
                await dump.CaseAsync("a batch request outside a change set: " + label, HttpMethod.Post, Api + "$batch", Outside(Part(url, "1")), batchType);
            }

            // ---- through the organization service's SDK member
            dump.Section("organization service");
            var organization = (Guid)(await kit.ScalarAsync("SELECT organizationid FROM data.organization"))!;
            IEnumerable<(string Label, Func<OrganizationService, Task<object>> Call)> Calls() =>
            [
                ("WhoAmI", async s => await s.ExecuteAsync(new WhoAmIRequest())),
                ("the organization row (RetrieveAsync)", async s => await s.RetrieveAsync("organization", organization, new ColumnSet("name"))),
                ("RetrieveUserPrivileges", async s => await s.ExecuteAsync(new RetrieveUserPrivilegesRequest { UserId = member })),
                ("RetrieveAppComponents", async s => await s.ExecuteAsync(new RetrieveAppComponentsRequest { AppModuleId = app })),
                ("InitializeFrom", async s => await s.ExecuteAsync(new InitializeFromRequest
                    { EntityMoniker = new EntityReference(Source, row), TargetEntityName = Target, TargetFieldType = TargetFieldType.All })),
                ("LocalTimeFromUtcTime", async s => await s.ExecuteAsync(new LocalTimeFromUtcTimeRequest
                    { TimeZoneCode = 110, UtcTime = new DateTime(2023, 3, 26, 1, 30, 0, DateTimeKind.Utc) })),
            ];
            async Task ServiceAsync(string section, OrganizationService service)
            {
                dump.Text.Append("=== ").Append(section).Append(" ===\n");
                foreach (var (label, call) in Calls())
                    dump.Text.Append(label).Append(": ").Append(await WebApiFileProbeTests.OutcomeAsync(() => call(service))).Append('\n');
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

            dump.Text.Append("=== the time zone messages ===\n");
            var admin = kit.Admin;
            var utc = new DateTime(2023, 3, 26, 1, 30, 0, DateTimeKind.Utc);
            foreach (var (name, time) in new[] { (TimeZoneMessages.LocalTimeFromUtcTime, "UtcTime"), (TimeZoneMessages.UtcTimeFromLocalTime, "LocalTime") })
            {
                foreach (var (label, parameters) in new (string, (string, object?)[])[]
                         {
                             ("valid", [("TimeZoneCode", 110), (time, utc)]),
                             ("an unknown code", [("TimeZoneCode", 9999), (time, utc)]),
                             ("TimeZoneCode missing", [(time, utc)]),
                             (time + " missing", [("TimeZoneCode", 110)]),
                             ("no parameter", []),
                             ("TimeZoneCode null", [("TimeZoneCode", null), (time, utc)]),
                             (time + " null", [("TimeZoneCode", 110), (time, null)]),
                             ("TimeZoneCode a long", [("TimeZoneCode", 110L), (time, utc)]),
                             ("TimeZoneCode a string", [("TimeZoneCode", "110"), (time, utc)]),
                             (time + " a DateTimeOffset", [("TimeZoneCode", 110), (time, new DateTimeOffset(utc))]),
                             (time + " a string", [("TimeZoneCode", 110), (time, "2023-03-26T01:30:00Z")]),
                             (time + " a long", [("TimeZoneCode", 110), (time, utc.Ticks)]),
                             ("an unknown parameter", [("TimeZoneCode", 110), (time, utc), ("Foo", 1)]),
                         })
                {
                    var request = new OrganizationRequest(name);
                    foreach (var (key, value) in parameters) request[key] = value;
                    dump.Line($"{name}, {label}: " + await TimeOutcomeAsync(() => admin.ExecuteAsync(request)));
                }
                dump.Line($"{name} in another casing: " + await TimeOutcomeAsync(() => admin.ExecuteAsync(
                    new OrganizationRequest(name.ToLowerInvariant()) { ["TimeZoneCode"] = 110, [time] = utc })));
            }
            dump.Text.Append(await WebApiBulkProbeTests.OrderedJobsAsync(kit, jobsAtStart));
        }
        finally
        {
            await StepsAsync(world.ForgetAsync, () => ForgetLookupRowsAsync(kit, lookups), () => ForgetJobsAsync(kit, jobsAtStart));
        }
        CoreDump.AssertGolden("faults.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Faults_are_todays));
    }

    // ==== S.2f6c4b, Decisions 6 and 7: the function routes on the model door ===================================================

    /// <summary>The names of <see cref="Xrmd.WebApi.FunctionController"/>'s <c>DoorMessage</c> (S.2f6c4b, Decision 6).</summary>
    private static readonly string[] DoorMessages =
        ["WhoAmI", "Retrieve", "RetrieveUserPrivileges", "RetrieveAppComponents", "InitializeFrom", "LocalTimeFromUtcTime"];

    /// <summary>
    /// <see cref="Xrmd.WebApi.FunctionController"/>, its nested types and the types the compiler made for it (the async members' state
    /// machines, the lambdas' closures) name no SDK type in any member's signature, field, property, event or local variable, by the
    /// walk of <c>WebApiAccessAuditProbeTests.Access_and_audit_routes_name_no_sdk_type</c>.
    /// </summary>
    [Fact]
    public void Function_routes_name_no_sdk_type()
    {
        const System.Reflection.BindingFlags Declared = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly;
        static IEnumerable<Type> Nested(Type type) =>
            new[] { type }.Concat(type.GetNestedTypes(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).SelectMany(Nested));
        static IEnumerable<Type> Named(Type type) =>
            new[] { type }.Concat(type.IsGenericType ? type.GetGenericArguments().SelectMany(Named) : [])
                .Concat(type.HasElementType ? Named(type.GetElementType()!) : []);
        static bool IsSdk(Type type) => type.Namespace is { } ns
            && (ns == "Microsoft.Xrm.Sdk" || ns.StartsWith("Microsoft.Xrm.Sdk.", StringComparison.Ordinal)
                || ns == "Microsoft.Crm.Sdk" || ns.StartsWith("Microsoft.Crm.Sdk.", StringComparison.Ordinal));

        var found = new List<string>();
        var members = 0;
        var route = typeof(Xrmd.WebApi.FunctionController);
        var types = Nested(route).ToList();
        types.Should().Contain(t => t.Name.Contains("d__", StringComparison.Ordinal), "the async members' state machines of {0} are walked too", route.Name);
        foreach (var type in types)
            foreach (var member in type.GetMembers(Declared))
            {
                members++;
                IEnumerable<Type> named = member switch
                {
                    System.Reflection.MethodBase method => method.GetParameters().Select(p => p.ParameterType)
                        .Concat(method is System.Reflection.MethodInfo info ? [info.ReturnType] : [])
                        .Concat(method.GetMethodBody()?.LocalVariables.Select(l => l.LocalType) ?? []),
                    System.Reflection.FieldInfo field => [field.FieldType],
                    System.Reflection.PropertyInfo property => [property.PropertyType],
                    System.Reflection.EventInfo e => [e.EventHandlerType!],
                    _ => [],
                };
                found.AddRange(named.SelectMany(Named).Where(IsSdk).Select(t => $"{type.FullName}.{member.Name}: {t.FullName}"));
            }
        output.WriteLine($"members walked: {members}");
        members.Should().BeGreaterThanOrEqualTo(FunctionMembersFloor, "every member of the function routes is walked");
        found.Distinct().Should().BeEmpty("the function routes run on the model door and the model values");
    }

    /// <summary>The number of members <see cref="Function_routes_name_no_sdk_type"/> walks, as measured when the routes moved to the door.</summary>
    private const int FunctionMembersFloor = 181;

    /// <summary>
    /// The names of <see cref="Xrmd.WebApi.FunctionController"/>'s <c>DoorMessage</c>, the only names its <c>DoorRequest</c> gives a model
    /// request (see <c>WebApiFunctionModelTests.Function_routes_build_only_door_requests</c>), are the routes' messages, each one a name
    /// the organization service's model door takes: a request of that name with no parameter is taken past the door's name filter, so it
    /// is never answered with the door's <see cref="NotSupportedException"/>.
    /// </summary>
    [Fact]
    public async Task Function_routes_send_only_door_messages()
    {
        var service = TestServices.NewOrganizationService(fx.App.Services, fx.AdminObjectId);
        var enumType = typeof(Xrmd.WebApi.FunctionController).GetNestedType("DoorMessage", System.Reflection.BindingFlags.NonPublic);
        enumType.Should().NotBeNull("FunctionController names its door messages in one enum");
        enumType!.IsEnum.Should().BeTrue();
        var names = Enum.GetNames(enumType);
        names.Should().BeEquivalentTo(DoorMessages, "FunctionController sends these through ExecuteAsync(Request)");
        foreach (var name in names)
        {
            Exception? fault = null;
            try
            {
                await service.ExecuteAsync(new Xrmd.Model.Messages.Request { Name = name });
            }
            catch (Exception ex)
            {
                fault = ex;
            }
            (fault is NotSupportedException).Should().BeFalse("the door takes '{0}' (answered {1})", name, fault?.GetType().Name ?? "no fault");
            if (fault is not null)
                fault.Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>("'{0}' with no parameter is refused, never run", name);
        }
    }

    internal static string Privilege(CoreScenarioKit kit, string verb, string table) => "prv" + verb + kit.Store.GetTable(table)!.SchemaName;
}
