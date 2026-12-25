using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Metadata.Computed;
using Xrmd.Security;
using Xrmd.Solution;
using Xrmd.Workflows.Authoring;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2g1: the probes of the solution removal (the uninstall and the promote of a managed solution, the cascade delete of an unmanaged
/// one), of the plug-in type check of a registration and of the workflow authoring's solution component, written on the code before the
/// removal moves onto the model and the type check goes behind an interface; the later work keeps them green with the goldens unchanged.
/// Each probe writes, per case, the request (method, path, the headers that matter, the body) and the answer (status, the headers the
/// route sets, the body), then, after each case that writes, the rows the case reads behind it (the stored definitions of the probe's
/// tables, columns, relationships and choices, the probe's <c>solutioncomponent</c> rows and layers, its row components and the rows of
/// its tables), to its own file under <c>tests/fixtures/solution-removal-golden/</c> (<see cref="CoreDump.AssertGolden"/>: written once,
/// never rewritten). Every test runs on organization databases of its own, dropped when the test ends: no shared component or solution
/// is touched.
/// </summary>
[Collection("xrmd")]
public sealed class SolutionRemovalProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "solution-removal-golden";
    private const string Api = "/api/data/v9.2/";

    /// <summary>The probe's solutions and a name no solution has.</summary>
    internal const string Managed = "s2g1managed", Base = "s2g1base", Top = "s2g1top", Unmanaged = "s2g1unmanaged", OtherSolution = "s2g1other", Unknown = "s2g1nosuch";

    /// <summary>The probe's tables, choice, columns and relationships.</summary>
    internal const string Item = "new_s2g1item", OtherTable = "new_s2g1other", Choice = "new_s2g1choice", Note = "new_s2g1note",
        ToOther = "new_s2g1other_new_s2g1item", ToItem = "new_s2g1item_new_s2g1other", ItemAccount = "new_s2g1item_account",
        AccountContact = "new_s2g1account_contact", ApiName = "new_s2g1api", Script = "new_/s2g1.js";

    /// <summary>The publisher of the probe's solutions: <c>testpublisherpb</c>.</summary>
    private static (string UniqueName, string Prefix, int OptionValuePrefix) Publisher => TestPublishers.All[0];

    /// <summary>A fixed id: <c>d0d0d0d0-0000-4000-8000-000052c1{n:D4}</c>.</summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-000052c1{n:D4}"));

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    // ==== the world of a test =======================================================================================================

    /// <summary>
    /// The fixed ids of one test, from <paramref name="first"/> to <paramref name="last"/>, each named by role when it is taken; the ids
    /// the cases make, named by role when first seen (a second id of a role is <c>role #2</c>).
    /// </summary>
    internal sealed class World(CoreScenarioKit kit, int first, int last)
    {
        private int _next = first;
        private readonly Dictionary<Guid, string> _roles = [];
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);

        public CoreScenarioKit Kit => kit;

        public Guid Take(string role)
        {
            if (_next > last)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Fixed id {_next} is past the end of the test's range ({last})."));
            var id = Fixed(_next++);
            Name(id, role);
            return id;
        }

        public void Name(Guid id, string role)
        {
            _roles[id] = role;
            kit.Name(id, role);
        }

        public string Role(Guid id, string baseRole)
        {
            if (_roles.TryGetValue(id, out var role)) return role;
            var n = _counts[baseRole] = _counts.GetValueOrDefault(baseRole) + 1;
            role = n == 1 ? baseRole : baseRole + " #" + I(n);
            Name(id, role);
            return role;
        }

        private readonly Dictionary<Guid, string> _definitions = [];

        /// <summary><paramref name="definition"/>, or a mark when the definition of <paramref name="id"/> is as the last rows wrote it.</summary>
        public string Changed(Guid id, string definition)
        {
            if (_definitions.TryGetValue(id, out var last) && last == definition) return "(as in the last rows)";
            _definitions[id] = definition;
            return definition;
        }

        public string RoleOf(object? value, string baseRole) => value is Guid g ? g == Guid.Empty ? "{empty}" : Role(g, baseRole) : "null";

        /// <summary>A user with a role of its own holding <paramref name="privileges"/>; returns its object id.</summary>
        public async Task<Guid> UserAsync(string name, IEnumerable<(string, DepthMask)> privileges)
        {
            var id = Take(name);
            var oid = Take(name + " object id");
            await WebApiRelationProbeTests.UserAsync(kit, id, oid, name);
            var roleId = Take(name + " role");
            await WebApiRelationProbeTests.RoleAsync(kit, roleId, name + " role", [.. privileges]);
            await SecurityTestHelper.AssignRoleAsync(kit.ConnectionString, kit.Cache, id, roleId, false);
            return oid;
        }
    }

    /// <summary>The ids of the probe's components (the same in the organization that builds a file and in the one that imports it).</summary>
    internal sealed class Ids(World w)
    {
        public Guid RoleId { get; } = w.Take("role s2g1 role");
        public Guid ProfileId { get; } = w.Take("profile s2g1 profile");
        public Guid ScriptId { get; } = w.Take("web resource " + Script);
        public Guid ChartId { get; } = w.Take("chart s2g1 chart");
        public Guid AssemblyId { get; } = w.Take("plug-in assembly");
        public Guid TypeId { get; } = w.Take("plug-in type");
        public Guid StepId { get; } = w.Take("step");
        public Guid StepImageId { get; } = w.Take("step image");
        public Guid ApiId { get; } = w.Take("custom api " + ApiName);
        public Guid WorkflowId { get; } = w.Take("workflow s2g1 workflow");

        /// <summary>The row components (the metadata ids are the organization's: named by role when the rows first show them).</summary>
        public List<Guid> Rows => [RoleId, ProfileId, ScriptId, ChartId, AssemblyId, TypeId, StepId, StepImageId, ApiId, WorkflowId];
    }

    // ==== the probe's components ====================================================================================================

    private static Label L(string text) => new(text, 1033);

    private static T Named<T>(T a, string name) where T : AttributeMetadata
    {
        a.LogicalName = name;
        a.SchemaName = name;
        a.DisplayName = L(name);
        return a;
    }

    private static string Fixture(string path) => File.ReadAllText(Path.Combine(System.AppContext.BaseDirectory, "fixtures", path));

    /// <summary>
    /// Makes the probe's components in <paramref name="solution"/> of the organization of <paramref name="kit"/>, as the administrator:
    /// the global choice (unless <paramref name="withChoice"/> is false, when it is only added), the tables <see cref="OtherTable"/> and
    /// <see cref="Item"/> with their columns (a money column, a rollup over <see cref="ToItem"/>, a calculated column reading it, a formula,
    /// a lookup, an image, a multi-choice of the global choice), the two 1:N relationships, the N:N <see cref="ItemAccount"/>, the column
    /// <see cref="Note"/> of <c>account</c>, a role, a field security profile, a web resource and a chart naming it, the plug-in assembly
    /// of <c>Xrmd.TestPlugins</c> with a type, a step and an image, a custom API and a classic workflow.
    /// </summary>
    private async Task ComponentsAsync(CoreScenarioKit kit, Ids ids, string solution, bool withChoice)
    {
        var admin = kit.Admin;
        Task Run(OrganizationRequest request) => admin.ExecuteAsync(request);
        Task Add(int type, Guid id) => Run(new AddSolutionComponentRequest
        {
            ComponentType = type, ComponentId = id, SolutionUniqueName = solution, AddRequiredComponents = false,
        });

        if (withChoice)
            await Run(new CreateOptionSetRequest
            {
                SolutionUniqueName = solution,
                OptionSet = new OptionSetMetadata(new OptionMetadataCollection(
                    [new OptionMetadata(L("One"), 100010000), new OptionMetadata(L("Two"), 100010001)]))
                {
                    Name = Choice, DisplayName = L("S2g1 choice"), IsGlobal = true, OptionSetType = OptionSetType.Picklist,
                },
            });
        else await Add(ComponentType.OptionSet, kit.Store.GetAllChoiceSets().Single(o => o.Name == Choice).MetadataId!.Value);

        foreach (var table in new[] { OtherTable, Item })
            await Run(new CreateEntityRequest
            {
                SolutionUniqueName = solution,
                Entity = new EntityMetadata
                {
                    LogicalName = table, SchemaName = table, DisplayName = L(table), DisplayCollectionName = L(table + "s"),
                    OwnershipType = OwnershipTypes.UserOwned,
                },
                PrimaryAttribute = Named(new StringAttributeMetadata
                {
                    MaxLength = 100, RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                }, "new_name"),
            });
        Task Column(string table, AttributeMetadata a) => Run(new CreateAttributeRequest { EntityName = table, Attribute = a, SolutionUniqueName = solution });
        await Column(OtherTable, Named(new MoneyAttributeMetadata { PrecisionSource = 2 }, "new_s2g1amount"));
        await Column(Item, Named(new MoneyAttributeMetadata { PrecisionSource = 2 }, "new_s2g1price"));
        await Run(new CreateOneToManyRequest
        {
            SolutionUniqueName = solution,
            OneToManyRelationship = new OneToManyRelationshipMetadata
            {
                SchemaName = ToOther, ReferencedEntity = OtherTable, ReferencingEntity = Item, ReferencedAttribute = OtherTable + "id",
            },
            Lookup = Named(new LookupAttributeMetadata(), "new_s2g1lookupid"),
        });
        await Run(new CreateOneToManyRequest
        {
            SolutionUniqueName = solution,
            OneToManyRelationship = new OneToManyRelationshipMetadata
            {
                SchemaName = ToItem, ReferencedEntity = Item, ReferencingEntity = OtherTable, ReferencedAttribute = Item + "id",
            },
            Lookup = Named(new LookupAttributeMetadata(), "new_s2g1itemid"),
        });
        // The rollup: the Sum of new_s2g1other.new_s2g1amount over new_s2g1item_new_s2g1other (the shape of rollup/real/account-xrmv_wonprice.xaml).
        var total = Named(new MoneyAttributeMetadata { PrecisionSource = 2 }, "new_s2g1total");
        total.SourceType = RollupColumns.Rollup;
        ComputedColumnRulesSdk.SetFormula(total, Fixture("rollup/real/account-xrmv_wonprice.xaml")
            .Replace("xrmv_calcorder_AccountId_account", ToItem, StringComparison.Ordinal).Replace("xrmv_accountid", "new_s2g1itemid", StringComparison.Ordinal)
            .Replace("xrmv_calcorder", OtherTable, StringComparison.Ordinal).Replace("xrmv_price", "new_s2g1amount", StringComparison.Ordinal));
        await Column(Item, total);
        // The calculated column: new_s2g1total / 2 (calculated/chained.xaml).
        var calc = Named(new DecimalAttributeMetadata { Precision = 2 }, "new_s2g1calc");
        calc.SourceType = ComputedColumnRules.Calculated;
        ComputedColumnRulesSdk.SetFormula(calc, Fixture("calculated/chained.xaml").Replace("xrmv_calcorder", Item, StringComparison.Ordinal)
            .Replace("xrmv_double", "new_s2g1calc", StringComparison.Ordinal).Replace("\"xrmv_total\"", "\"new_s2g1total\"", StringComparison.Ordinal));
        await Column(Item, calc);
        var formula = Named(new StringAttributeMetadata { MaxLength = 100 }, "new_s2g1formula");
        formula.SourceType = ComputedColumnRules.Formula;
        ComputedColumnRulesSdk.SetFormula(formula, "Upper(new_name)");
        await Column(Item, formula);
        await Column(Item, Named(new ImageAttributeMetadata(), "new_s2g1image"));
        await Column(Item, Named(new MultiSelectPicklistAttributeMetadata { OptionSet = new OptionSetMetadata { IsGlobal = true, Name = Choice } }, "new_s2g1multi"));
        await Run(new CreateManyToManyRequest
        {
            SolutionUniqueName = solution, IntersectEntitySchemaName = ItemAccount,
            ManyToManyRelationship = new ManyToManyRelationshipMetadata
            {
                SchemaName = ItemAccount, Entity1LogicalName = Item, Entity2LogicalName = "account", IntersectEntityName = ItemAccount,
            },
        });
        await Column("account", Named(new StringAttributeMetadata { MaxLength = 100 }, Note));

        var root = await SecurityTestHelper.RootBusinessUnitAsync(kit.ConnectionString);
        async Task Row(int type, Entity row)
        {
            await admin.CreateAsync(row);
            await Add(type, row.Id);
        }
        await Row(ComponentType.Role, new Entity("role", ids.RoleId) { ["name"] = "s2g1 role", ["businessunitid"] = new EntityReference("businessunit", root) });
        await Row(ComponentType.FieldSecurityProfile, new Entity("fieldsecurityprofile", ids.ProfileId) { ["name"] = "s2g1 profile" });
        await Row(ComponentType.WebResource, new Entity("webresource", ids.ScriptId)
        {
            ["name"] = Script, ["displayname"] = "s2g1.js", ["webresourcetype"] = new OptionSetValue(3),
            ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("// s2g1\n")),
        });
        await Row(ComponentType.SavedQueryVisualization, new Entity("savedqueryvisualization", ids.ChartId)
        {
            ["name"] = "s2g1 chart", ["primaryentitytypecode"] = Item, ["webresourceid"] = new EntityReference("webresource", ids.ScriptId),
        });
        await Row(ComponentType.PluginAssembly, new Entity("pluginassembly", ids.AssemblyId)
        {
            ["name"] = "Xrmd.TestPlugins", ["content"] = Convert.ToBase64String(PluginTestHelper.TestPluginBytes),
        });
        await Row(ComponentType.PluginType, new Entity("plugintype", ids.TypeId)
        {
            ["typename"] = ManagedTestSolution.StepPlugin, ["name"] = ManagedTestSolution.StepPlugin,
            ["pluginassemblyid"] = new EntityReference("pluginassembly", ids.AssemblyId),
        });
        await Row(ComponentType.SdkMessageProcessingStep, new Entity("sdkmessageprocessingstep", ids.StepId)
        {
            ["name"] = "s2g1 step", ["sdkmessageid"] = new EntityReference("sdkmessage", SdkMessageCatalog.MessageId("Update")),
            ["sdkmessagefilterid"] = new EntityReference("sdkmessagefilter", SdkMessageCatalog.FilterId("Update", Item)),
            ["eventhandler"] = new EntityReference("plugintype", ids.TypeId), ["plugintypeid"] = new EntityReference("plugintype", ids.TypeId),
            ["stage"] = new OptionSetValue(40), ["mode"] = new OptionSetValue(0), ["rank"] = 1,
        });
        await Row(ComponentType.SdkMessageProcessingStepImage, new Entity("sdkmessageprocessingstepimage", ids.StepImageId)
        {
            ["name"] = "s2g1 image", ["entityalias"] = "pre", ["imagetype"] = new OptionSetValue(0), ["messagepropertyname"] = "Target",
            ["sdkmessageprocessingstepid"] = new EntityReference("sdkmessageprocessingstep", ids.StepId),
        });
        await Row(ComponentType.CustomApi, new Entity("customapi", ids.ApiId)
        {
            ["uniquename"] = ApiName, ["name"] = ApiName, ["displayname"] = ApiName, ["bindingtype"] = new OptionSetValue(0), ["isfunction"] = false,
        });
        await using (var scope = kit.Services.CreateAsyncScope())
        {
            var applied = await scope.ServiceProvider.GetRequiredService<WorkflowAuthoring>().ApplyAsync(
                await TestServices.CallerAsync(kit.Services, fx.AdminObjectId), WorkflowYaml(ids.WorkflowId, "s2g1 workflow", Item, rename: true),
                new ApplyOptions(solution, false, false), default);
            if (applied.Errors.Count > 0) throw new InvalidOperationException("The workflow was refused: " + string.Join("; ", applied.Errors));
        }
        kit.Cache.Invalidate();
    }

    /// <summary>
    /// A real-time workflow on create of <paramref name="entity"/> that creates a task regarding it, or (<paramref name="rename"/>) that
    /// sets the <c>new_name</c> of the record.
    /// </summary>
    private static string WorkflowYaml(Guid id, string name, string entity, bool rename = false) => $$"""
        kind: workflow
        id: {{id:D}}
        name: {{name}}
        entity: {{entity}}
        mode: realtime
        trigger:
          create: true
        steps:
          - {{(rename ? "update: { record: primary, set: { new_name: s2g1 } }" : "create: { entity: task, set: { subject: s2g1, regardingobjectid: { record: primary } } }")}}

        """;

    // ==== the solution files ========================================================================================================

    /// <summary>Creates the unmanaged solution <paramref name="name"/> under <see cref="Publisher"/> (a solution row of a fixed id).</summary>
    private static async Task SolutionAsync(CoreScenarioKit kit, Guid id, string name)
    {
        var publisher = (Guid)(await kit.ScalarAsync($"SELECT publisherid FROM data.publisher WHERE uniquename = '{Publisher.UniqueName}'"))!;
        await kit.Admin.CreateAsync(new Entity("solution", id)
        {
            ["uniquename"] = name, ["friendlyname"] = name, ["version"] = "1.0.0.0", ["publisherid"] = new EntityReference("publisher", publisher),
        });
    }

    /// <summary>
    /// The unmanaged export of <paramref name="solution"/> written as a managed solution file in <paramref name="version"/>: its
    /// <c>solution.xml</c> says managed and that version, its entries stored (no compression) with a fixed date, in ordinal order.
    /// </summary>
    private static async Task<byte[]> ManagedExportAsync(CoreScenarioKit kit, string solution, string version)
    {
        var exported = ((ExportSolutionResponse)await kit.Admin.ExecuteAsync(new ExportSolutionRequest { SolutionName = solution, Managed = false }))
            .ExportSolutionFile;
        return Rezip(exported, (name, bytes) =>
        {
            if (name != "solution.xml") return bytes;
            var doc = XDocument.Parse(Encoding.UTF8.GetString(bytes).TrimStart('﻿'));
            var manifest = doc.Root!.Element("SolutionManifest")!;
            manifest.Element("Managed")!.Value = "1";
            manifest.Element("Version")!.Value = version;
            return Encoding.UTF8.GetBytes(doc.ToString(SaveOptions.DisableFormatting));
        });
    }

    /// <summary>A zip of the entries of <paramref name="file"/> (each passed through <paramref name="edit"/>), stored, with a fixed date.</summary>
    private static byte[] Rezip(byte[] file, Func<string, byte[], byte[]> edit)
    {
        var entries = new List<(string Name, byte[] Content)>();
        using (var read = new ZipArchive(new MemoryStream(file), ZipArchiveMode.Read))
            foreach (var entry in read.Entries.OrderBy(e => e.FullName, StringComparer.Ordinal))
            {
                using var stream = entry.Open();
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                entries.Add((entry.FullName, edit(entry.FullName, copy.ToArray())));
            }
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in entries)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
                entry.LastWriteTime = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var stream = entry.Open();
                stream.Write(content);
            }
        return output.ToArray();
    }

    /// <summary>
    /// The managed files of the uninstall and the promote, built in an organization of their own (dropped after): <see cref="Base"/>
    /// 1.0.0.0 (the global choice, labelled "S2g1 choice (base)"), <see cref="Top"/> 1.0.0.0 (the same choice, labelled "S2g1 choice
    /// (top)"), <see cref="Managed"/> 1.0.0.0 (every probe component, the choice labelled "S2g1 choice") and <see cref="Managed"/>
    /// 2.0.0.0 (without the role, the formula column, <see cref="Note"/> and the global choice).
    /// </summary>
    internal async Task<(byte[] Base, byte[] Top, byte[] V1, byte[] V2)> ManagedFilesAsync(Ids ids, World w)
    {
        await using var source = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await TestPublishers.EnsureAsync(source.ConnectionString);
        await SolutionAsync(source, w.Take("solution " + Base), Base);
        await SolutionAsync(source, w.Take("solution " + Managed), Managed);
        await source.Admin.ExecuteAsync(new CreateOptionSetRequest
        {
            SolutionUniqueName = Base,
            OptionSet = new OptionSetMetadata(new OptionMetadataCollection(
                [new OptionMetadata(L("One"), 100010000), new OptionMetadata(L("Two"), 100010001)]))
            {
                Name = Choice, DisplayName = L("S2g1 choice (base)"), IsGlobal = true, OptionSetType = OptionSetType.Picklist,
            },
        });
        var baseFile = await ManagedExportAsync(source, Base, "1.0.0.0");
        await SolutionAsync(source, w.Take("solution " + Top), Top);
        await source.Admin.ExecuteAsync(new UpdateOptionSetRequest
        {
            OptionSet = new OptionSetMetadata { Name = Choice, DisplayName = L("S2g1 choice (top)"), IsGlobal = true }, MergeLabels = false,
        });
        await source.Admin.ExecuteAsync(new AddSolutionComponentRequest
        {
            ComponentType = ComponentType.OptionSet, ComponentId = source.Store.GetChoiceSet(Choice)!.MetadataId!.Value, SolutionUniqueName = Top,
            AddRequiredComponents = false,
        });
        var topFile = await ManagedExportAsync(source, Top, "1.0.0.0");
        await source.Admin.ExecuteAsync(new UpdateOptionSetRequest
        {
            OptionSet = new OptionSetMetadata { Name = Choice, DisplayName = L("S2g1 choice"), IsGlobal = true }, MergeLabels = false,
        });
        await ComponentsAsync(source, ids, Managed, withChoice: false);
        var v1 = await ManagedExportAsync(source, Managed, "1.0.0.0");
        await source.Admin.ExecuteAsync(new DeleteAttributeRequest { EntityLogicalName = Item, LogicalName = "new_s2g1formula" });
        await source.Admin.ExecuteAsync(new DeleteAttributeRequest { EntityLogicalName = "account", LogicalName = Note });
        await source.Admin.DeleteAsync("role", ids.RoleId);
        await source.Admin.ExecuteAsync(new RemoveSolutionComponentRequest
        {
            ComponentType = ComponentType.OptionSet, ComponentId = source.Store.GetChoiceSet(Choice)!.MetadataId!.Value, SolutionUniqueName = Managed,
        });
        var v2 = await ManagedExportAsync(source, Managed, "2.0.0.0");
        foreach (var (name, file) in new[] { ("base", baseFile), ("top", topFile), ("v1", v1), ("v2", v2) })
            output.WriteLine($"{name}: {Convert.ToHexString(SHA256.HashData(file))}");
        return (baseFile, topFile, v1, v2);
    }

    // ==== the rows ==================================================================================================================

    private static string Cell(object? value) => WebApiSolutionProbeTests.Cell(value);

    /// <summary>The row components of the probe: table, id column, name column.</summary>
    private static readonly (string Table, string Key, string Name)[] RowTables =
    [
        ("role", "roleid", "name"), ("fieldsecurityprofile", "fieldsecurityprofileid", "name"), ("webresource", "webresourceid", "name"),
        ("savedqueryvisualization", "savedqueryvisualizationid", "name"), ("pluginassembly", "pluginassemblyid", "name"),
        ("plugintype", "plugintypeid", "typename"), ("sdkmessageprocessingstep", "sdkmessageprocessingstepid", "name"),
        ("sdkmessageprocessingstepimage", "sdkmessageprocessingstepimageid", "name"), ("customapi", "customapiid", "uniquename"),
        ("workflow", "workflowid", "name"),
    ];

    /// <summary>
    /// The rows of the probe, each block ordered by role: the stored definitions (<c>meta.entity</c>, <c>meta.attribute</c>,
    /// <c>meta.relationship</c>, <c>meta.optionset</c>) of the probe's components (names <c>new_s2g1…</c>), its solutions, their
    /// <c>solutioncomponent</c> rows, the layers of its solutions and components, its row components (name and <c>ismanaged</c>; the
    /// message of its custom API), and the rows of its tables and of <c>account</c> that it wrote.
    /// </summary>
    private static async Task<string> RowsAsync(World w, IReadOnlyCollection<Guid> rowIds)
    {
        var kit = w.Kit;
        var cs = kit.ConnectionString;
        var text = new StringBuilder("  rows:\n");
        void Block(string name, List<string> lines)
        {
            lines.Sort(StringComparer.Ordinal);
            text.Append("  ").Append(name).Append(':').Append(lines.Count == 0 ? " none\n" : "\n");
            foreach (var line in lines) text.Append(line).Append('\n');
        }

        var definitions = new List<string>();
        var componentIds = new List<Guid>();
        foreach (var (table, name, filter, kind) in new[]
                 {
                     ("meta.entity", "logical_name", "logical_name LIKE 'new_s2g1%'", "table"),
                     ("meta.attribute", "entity_logical_name, logical_name",
                         "logical_name LIKE 'new_s2g1%' OR (entity_logical_name LIKE 'new_s2g1%' AND logical_name = 'new_name')", "column"),
                     ("meta.relationship", "schema_name", "schema_name LIKE 'new_s2g1%'", "relationship"),
                     ("meta.optionset", "name", "name LIKE 'new_s2g1%'", "choice"),
                 })
            foreach (var r in await TestSql.RowsAsync(cs, $"SELECT metadata_id, {name}, definition FROM {table} WHERE {filter}"))
            {
                var label = r.Length == 4 ? $"{r[1]}.{r[2]}" : (string)r[1]!;
                var id = (Guid)r[0]!;
                componentIds.Add(id);
                definitions.Add($"    {w.Role(id, kind + " " + label)}: {kind} {label}\n      {w.Changed(id, (string)r[^1]!)}");
            }
        foreach (var r in await TestSql.RowsAsync(cs,
                     "SELECT entity_logical_name, COUNT(*) FROM meta.attribute WHERE entity_logical_name LIKE 'new_s2g1%' GROUP BY entity_logical_name"))
            definitions.Add($"    columns of {(string)r[0]!}: {Cell(r[1])}");
        Block("definitions", definitions);

        var solutions = new List<string>();
        var solutionIds = new List<Guid>();
        foreach (var r in await TestSql.RowsAsync(cs,
                     "SELECT s.solutionid, s.uniquename, s.version, s.ismanaged, p.uniquename FROM data.solution s " +
                     "LEFT JOIN data.publisher p ON p.publisherid = s.publisherid WHERE s.uniquename LIKE 's2g1%'"))
        {
            solutionIds.Add((Guid)r[0]!);
            solutions.Add($"    {w.Role((Guid)r[0]!, "solution " + (string)r[1]!)}: uniquename {Cell(r[1])}, version {Cell(r[2])}, ismanaged {Cell(r[3])}, publisher {Cell(r[4])}");
        }
        Block("solutions", solutions);

        var rows = new List<string>();
        var allRowIds = new List<Guid>(rowIds);
        foreach (var (table, key, name) in RowTables)
            foreach (var r in await TestSql.RowsAsync(cs, $"SELECT {key}, {name}, ismanaged FROM data.{table} WHERE {key} IN ({WebApiSolutionProbeTests.InList(rowIds)})"))
            {
                allRowIds.Add((Guid)r[0]!);
                rows.Add($"    {w.Role((Guid)r[0]!, table)}: {table} {Cell(r[1])}, ismanaged {Cell(r[2])}");
            }
        foreach (var r in await TestSql.RowsAsync(cs, $"SELECT customapiid, uniquename, ismanaged FROM data.customapi WHERE uniquename = '{ApiName}' AND customapiid NOT IN ({WebApiSolutionProbeTests.InList(rowIds)})"))
        {
            allRowIds.Add((Guid)r[0]!);
            rows.Add($"    {w.Role((Guid)r[0]!, "custom api " + ApiName + " (another id)")}: customapi {Cell(r[1])}, ismanaged {Cell(r[2])}");
        }
        foreach (var r in await TestSql.RowsAsync(cs, $"SELECT sdkmessageid, name FROM data.sdkmessage WHERE name = '{ApiName}'"))
        {
            allRowIds.Add((Guid)r[0]!);
            rows.Add($"    {w.Role((Guid)r[0]!, "message " + ApiName)}: sdkmessage {Cell(r[1])}");
            foreach (var f in await TestSql.RowsAsync(cs, $"SELECT sdkmessagefilterid FROM data.sdkmessagefilter WHERE sdkmessageid = '{(Guid)r[0]!:D}'"))
                rows.Add($"    {w.Role((Guid)f[0]!, "filter of " + ApiName)}: sdkmessagefilter of {ApiName}");
        }
        Block("row components", rows);

        var components = new List<string>();
        foreach (var r in await TestSql.RowsAsync(cs,
                     $"SELECT solutionid, objectid, componenttype, rootcomponentbehavior FROM data.solutioncomponent WHERE solutionid IN ({WebApiSolutionProbeTests.InList(solutionIds)})"))
            components.Add($"    {w.RoleOf(r[0], "another solution")}: {ComponentRole(w, r[1], r[2])}, componenttype {Cell(r[2])}, rootcomponentbehavior {Cell(r[3])}");
        Block("solutioncomponent", components);

        var layers = new List<string>();
        foreach (var r in await TestSql.RowsAsync(cs,
                     $"SELECT object_id, solution_id, component_type, layer_order, payload FROM meta.component_layer WHERE solution_id IN ({WebApiSolutionProbeTests.InList(solutionIds)}) " +
                     $"OR object_id IN ({WebApiSolutionProbeTests.InList([.. componentIds, .. allRowIds])})"))
            layers.Add($"    {ComponentRole(w, r[0], r[2])}: {w.RoleOf(r[1], "another solution")}, component_type {Cell(r[2])}, layer_order {Cell(r[3])}, " +
                       $"{(r[4] is null or DBNull ? "no payload" : "a payload")}");
        Block("layers", layers);

        var data = new List<string>();
        if (await TestSql.TableExistsAsync(cs, "data", Item))
        {
            var columns = await ColumnsAsync(cs, Item);
            string Pick(string column) => columns.Contains(column) ? column : "NULL";
            foreach (var r in await TestSql.RowsAsync(cs,
                         $"SELECT new_s2g1itemid, new_name, {Pick("new_s2g1price")}, {Pick("new_s2g1price_base")}, {Pick("new_s2g1lookupid")}, {Pick("new_s2g1multi")} FROM data.{Item}"))
                data.Add($"    {w.RoleOf(r[0], "item row")}: {Item} new_name {Cell(r[1])}, new_s2g1price {Cell(r[2])}, new_s2g1price_base {Cell(r[3])}, " +
                         $"new_s2g1lookupid {w.RoleOf(r[4], "other row")}, new_s2g1multi {Cell(r[5])}");
        }
        else data.Add($"    (no table {Item})");
        if (await TestSql.TableExistsAsync(cs, "data", OtherTable))
            foreach (var r in await TestSql.RowsAsync(cs, $"SELECT new_s2g1otherid, new_name, new_s2g1amount, new_s2g1itemid FROM data.{OtherTable}"))
                data.Add($"    {w.RoleOf(r[0], "other row")}: {OtherTable} new_name {Cell(r[1])}, new_s2g1amount {Cell(r[2])}, new_s2g1itemid {w.RoleOf(r[3], "item row")}");
        else data.Add($"    (no table {OtherTable})");
        if (await TestSql.TableExistsAsync(cs, "data", ItemAccount))
            data.Add($"    {ItemAccount}: {I(await TestSql.CountAsync(cs, $"SELECT COUNT(*) FROM data.{ItemAccount}"))} rows");
        else data.Add($"    (no table {ItemAccount})");
        var accountColumns = await ColumnsAsync(cs, "account");
        foreach (var r in await TestSql.RowsAsync(cs,
                     $"SELECT accountid, name, {(accountColumns.Contains(Note) ? Note : "NULL")} FROM data.account WHERE accountid IN ({WebApiSolutionProbeTests.InList(rowIds)})"))
            data.Add($"    {w.RoleOf(r[0], "account row")}: account name {Cell(r[1])}, {Note} {(accountColumns.Contains(Note) ? Cell(r[2]) : "(no column)")}");
        Block("data", data);
        return text.ToString();
    }

    /// <summary>
    /// The role of a component the rows show: its name when seen, else its kind and name from the published metadata (a table, column,
    /// relationship or choice), else its component type.
    /// </summary>
    private static string ComponentRole(World w, object? id, object? type)
    {
        if (id is not Guid g) return w.RoleOf(id, "component");
        var store = w.Kit.Store;
        string? name = null;
        foreach (var t in store.GetAllTables())
        {
            if (t.MetadataId == g) name = "table " + t.LogicalName;
            else if (t.Attributes?.FirstOrDefault(a => a.MetadataId == g) is { } a) name = "column " + t.LogicalName + "." + a.LogicalName;
            if (name is not null) break;
        }
        name ??= store.GetOneToManyDefinitions().FirstOrDefault(r => r.MetadataId == g)?.SchemaName is { } oneToMany ? "relationship " + oneToMany : null;
        name ??= store.GetManyToManyDefinitions().FirstOrDefault(r => r.MetadataId == g)?.SchemaName is { } manyToMany ? "relationship " + manyToMany : null;
        name ??= store.GetAllChoiceSets().FirstOrDefault(o => o.MetadataId == g)?.Name is { } choice ? "choice " + choice : null;
        return w.Role(g, name ?? "component of type " + Cell(type));
    }

    private static async Task<HashSet<string>> ColumnsAsync(string cs, string table)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in await TestSql.RowsAsync(cs,
                     $"SELECT column_name FROM information_schema.columns WHERE table_schema = 'data' AND table_name = '{table}'"))
            names.Add(((string)r[0]!).ToLowerInvariant());
        return names;
    }

    /// <summary>The data of the probe's tables: two other rows, two item rows (one with a lookup), an account with a note, a link of the N:N.</summary>
    private static async Task<List<Guid>> DataAsync(World w, string tag)
    {
        var admin = w.Kit.Admin;
        var ids = new List<Guid>();
        var other = w.Take("other row " + tag);
        await admin.CreateAsync(new Entity(OtherTable, other) { ["new_name"] = "other " + tag, ["new_s2g1amount"] = new Money(5m) });
        var item = w.Take("item row " + tag);
        await admin.CreateAsync(new Entity(Item, item)
        {
            ["new_name"] = "item " + tag, ["new_s2g1price"] = new Money(10m), ["new_s2g1lookupid"] = new EntityReference(OtherTable, other),
            ["new_s2g1multi"] = new OptionSetValueCollection([new OptionSetValue(100010000)]),
        });
        await admin.UpdateAsync(new Entity(OtherTable, other) { ["new_s2g1itemid"] = new EntityReference(Item, item) });
        var account = w.Take("account row " + tag);
        await admin.CreateAsync(new Entity("account", account) { ["name"] = "s2g1 account " + tag, [Note] = "note " + tag });
        await admin.ExecuteAsync(new AssociateRequest
        {
            Target = new EntityReference(Item, item), Relationship = new Relationship(ItemAccount),
            RelatedEntities = [new EntityReference("account", account)],
        });
        ids.AddRange([other, item, account]);
        return ids;
    }

    // ==== shared pieces =============================================================================================================

    private void Timed(Stopwatch clock, string test) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{test}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));

    private string Normalize(CoreScenarioKit kit, string text) => new WebApiComputeProbeTests(fx, output).Normalize(kit, Lists(Contents(text)));

    /// <summary>The test assemblies sent in base64, written by their name.</summary>
    private static readonly (string Base64, string Name)[] KnownContents =
    [
        (Convert.ToBase64String(PluginTestHelper.TestPluginBytes), "{content Xrmd.TestPlugins}"),
        (Convert.ToBase64String(PluginTestHelper.TestWorkflowActivityBytes), "{content Xrmd.TestWorkflowActivities}"),
        (Convert.ToBase64String(PluginTestHelper.EarlyBoundPluginBytes), "{content Xrmd.TestPlugins.EarlyBound}"),
    ];

    private static string Contents(string text)
    {
        foreach (var (base64, name) in KnownContents)
            text = text.Replace(base64, name, StringComparison.Ordinal).Replace(base64.Replace("+", "\\u002B", StringComparison.Ordinal), name, StringComparison.Ordinal);
        return text;
    }

    /// <summary>
    /// <paramref name="text"/> with the <c>deleted</c> and <c>kept</c> lists of each answer of the Admin API written with each run of
    /// components of one type in ordinal order of their raw text, and its <c>restored</c> list in ordinal order: within a type the removal
    /// lists components in the order of their <c>MetadataId</c>, which an organization gives at random (every other byte of the answer as
    /// it is).
    /// </summary>
    private static string Lists(string text)
    {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("< {\"deleted\":", StringComparison.Ordinal)) continue;
            using var doc = System.Text.Json.JsonDocument.Parse(lines[i][2..]);
            var parts = new List<string>();
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (property.Name == "restored" && property.Value.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    parts.Add("\"restored\":[" + string.Join(",", property.Value.EnumerateArray().Select(e => e.GetRawText()).Order(StringComparer.Ordinal)) + "]");
                    continue;
                }
                if (property.Name is not ("deleted" or "kept") || property.Value.ValueKind != System.Text.Json.JsonValueKind.Array)
                {
                    parts.Add("\"" + property.Name + "\":" + property.Value.GetRawText());
                    continue;
                }
                var items = property.Value.EnumerateArray().Select(e => (Type: e.GetProperty("type").GetInt32(), Raw: e.GetRawText())).ToList();
                var sorted = new List<string>();
                for (var start = 0; start < items.Count;)
                {
                    var end = start;
                    while (end < items.Count && items[end].Type == items[start].Type) end++;
                    sorted.AddRange(items.Skip(start).Take(end - start).Select(x => x.Raw).Order(StringComparer.Ordinal));
                    start = end;
                }
                parts.Add("\"" + property.Name + "\":[" + string.Join(",", sorted) + "]");
            }
            lines[i] = "< {" + string.Join(",", parts) + "}";
        }
        return string.Join('\n', lines);
    }

    /// <summary>The privileges every caller but the non-member holds: the reads of the solution tables.</summary>
    private static (string, DepthMask)[] Reads =>
    [
        ("prvReadSolution", DepthMask.Global), ("prvReadPublisher", DepthMask.Global), ("prvReadImportJob", DepthMask.Global),
        ("prvReadAsyncOperation", DepthMask.Global),
    ];

    /// <summary>
    /// The privileges the uninstall and the cascade demand of the probe's solution: the Delete of each row component's table and of the
    /// solution, and the four metadata privileges.
    /// </summary>
    private static IEnumerable<(string, DepthMask)> RemoverPrivileges(CoreScenarioKit kit) =>
    [
        .. new[] { "solution", "sdkmessage", "sdkmessagefilter" }.Concat(RowTables.Select(t => t.Table))
            .Select(t => ("prvDelete" + kit.Store.GetTable(t)!.SchemaName, DepthMask.Global)),
        .. new[] { PrivilegeNames.DeleteEntity, PrivilegeNames.DeleteAttribute, PrivilegeNames.DeleteRelationship, PrivilegeNames.DeleteOptionSet }
            .Select(p => (p, DepthMask.Global)),
        .. Reads,
    ];

    /// <summary>The callers of a removal test: the administrator, the remover, the reader and the non-member.</summary>
    private async Task<(string Who, Guid ObjectId)[]> CallersAsync(World w) =>
    [
        ("the administrator", fx.AdminObjectId),
        ("s2g1 remover", await w.UserAsync("s2g1 remover", RemoverPrivileges(w.Kit))),
        ("s2g1 reader", await w.UserAsync("s2g1 reader", Reads)),
        ("the non-member", NonMember),
    ];

    private static Task<(HttpStatusCode Status, string Body)> SendAsync(WebApiComputeProbeTests.Dump dump, string label, HttpMethod method, string path,
        string? body, (string Who, Guid ObjectId) caller) =>
        dump.CaseAsync(label, method, path, body, body is null ? null : "application/json", caller.ObjectId, caller.Who);

    // ==== Uninstalls_are_todays =====================================================================================================

    /// <summary>
    /// The uninstall and the promote of the managed <see cref="Managed"/> (over the managed <see cref="Base"/>, which
    /// layers the same global choice): the Admin API's uninstall with <c>dryRun</c>, without <c>dropData</c>, with an
    /// <c>expectedDataLoss</c> that misses one loss (409) and with <c>dropData</c>; the Web API Delete of the managed <c>solution</c> row;
    /// then the Admin API's promote of the holding 2.0.0.0 with <c>dryRun</c>, without <c>dropData</c> and with it. The kept cases: a
    /// layer of <see cref="Top"/> above the global choice and an unmanaged change of <c>account.name</c> in the uninstall, an unmanaged
    /// change of the global choice (which 2.0.0.0 no longer holds) in the promote. Each case as each caller, then the rows.
    /// </summary>
    [Fact]
    public async Task Uninstalls_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await WebApiSolutionProbeTests.StartAsync(fx);
        var w = new World(kit, 0, 999);
        var ids = new Ids(w);
        var (baseFile, topFile, v1, v2) = await ManagedFilesAsync(ids, w);
        var callers = await CallersAsync(w);
        var rowIds = ids.Rows;
        var dump = new WebApiComputeProbeTests.Dump(fx, kit.CreateClient());
        dump.Line($"files: {Base} 1.0.0.0, {Top} 1.0.0.0, {Managed} 1.0.0.0 and {Managed} 2.0.0.0, exported from an organization of their own as managed files");
        async Task Rows() => dump.Text.Append(await RowsAsync(w, rowIds));

        dump.Section("arrange: import " + Base + " 1.0.0.0, " + Managed + " 1.0.0.0 and " + Top + " 1.0.0.0, the data, then an unmanaged " +
                     "change of the label of account.name");
        await kit.Admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = baseFile });
        await kit.Admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = v1 });
        await kit.Admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = topFile });
        kit.Cache.Invalidate();
        rowIds.AddRange(await DataAsync(w, "a"));
        await kit.Admin.ExecuteAsync(new UpdateAttributeRequest
        {
            EntityName = "account", Attribute = new StringAttributeMetadata { LogicalName = "name", DisplayName = L("S2g1 account name") },
            MergeLabels = false,
        });
        kit.Cache.Invalidate();
        await Rows();

        const string Uninstall = "/admin/solutions/" + Managed + "/uninstall";
        dump.Section("uninstall, dryRun");
        foreach (var caller in callers) await SendAsync(dump, "dryRun true", HttpMethod.Post, Uninstall, """{"dryRun":true}""", caller);
        await Rows();

        dump.Section("Web API Delete of the managed solution row");
        var managedId = (Guid)(await kit.ScalarAsync($"SELECT solutionid FROM data.solution WHERE uniquename = '{Managed}'"))!;
        w.Role(managedId, "solution " + Managed);
        foreach (var caller in callers) await SendAsync(dump, "DELETE solutions(" + Managed + ")", HttpMethod.Delete, $"{Api}solutions({managedId:D})", null, caller);
        await Rows();

        dump.Section("uninstall, without dropData");
        foreach (var caller in callers) await SendAsync(dump, "{}", HttpMethod.Post, Uninstall, "{}", caller);
        await Rows();

        dump.Section("uninstall, dropData with an expectedDataLoss that misses one loss");
        foreach (var caller in callers)
            await SendAsync(dump, "dropData true, expectedDataLoss the item table only", HttpMethod.Post, Uninstall,
                $$"""{"dropData":true,"expectedDataLoss":[{"table":"{{Item}}"}]}""", caller);
        await Rows();

        dump.Section("uninstall, dropData");
        foreach (var caller in callers.Skip(1)) await SendAsync(dump, "dropData true", HttpMethod.Post, Uninstall, """{"dropData":true}""", caller);
        await SendAsync(dump, "dropData true", HttpMethod.Post, Uninstall, """{"dropData":true}""", callers[0]);
        kit.Cache.Invalidate();
        await Rows();

        dump.Section("arrange: uninstall " + Top + ", import " + Managed + " 1.0.0.0 again, the data, an unmanaged change of the label of " +
                     Choice + ", then " + Managed + " 2.0.0.0 as a holding solution");
        await SendAsync(dump, "uninstall " + Top, HttpMethod.Post, "/admin/solutions/" + Top + "/uninstall", """{"dropData":true}""", callers[0]);
        await kit.Admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = v1 });
        kit.Cache.Invalidate();
        rowIds.AddRange(await DataAsync(w, "b"));
        await kit.Admin.ExecuteAsync(new UpdateOptionSetRequest
        {
            OptionSet = new OptionSetMetadata { Name = Choice, DisplayName = L("S2g1 choice (changed)"), IsGlobal = true }, MergeLabels = false,
        });
        await kit.Admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = v2, HoldingSolution = true });
        kit.Cache.Invalidate();
        await Rows();

        const string Promote = "/admin/solutions/" + Managed + "/promote";
        dump.Section("promote, dryRun");
        foreach (var caller in callers) await SendAsync(dump, "dryRun true", HttpMethod.Post, Promote, """{"dryRun":true}""", caller);
        await Rows();

        dump.Section("promote, without dropData");
        foreach (var caller in callers) await SendAsync(dump, "{}", HttpMethod.Post, Promote, "{}", caller);
        await Rows();

        dump.Section("promote, dropData");
        foreach (var caller in callers.Skip(1)) await SendAsync(dump, "dropData true", HttpMethod.Post, Promote, """{"dropData":true}""", caller);
        await SendAsync(dump, "dropData true", HttpMethod.Post, Promote, """{"dropData":true}""", callers[0]);
        kit.Cache.Invalidate();
        await Rows();

        CoreDump.AssertGolden("uninstall.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Uninstalls_are_todays));
    }

    // ==== Cascades_are_todays =======================================================================================================

    /// <summary>
    /// The cascade delete of the unmanaged <see cref="Unmanaged"/> (every probe component, with data) with the kept
    /// cases: the web resource and <see cref="Note"/> held by <see cref="OtherSolution"/>, a system column of <c>account</c>, the
    /// intersect table of <see cref="AccountContact"/> (a relationship in no probe solution) and the built-in System Administrator
    /// profile. The cascade as each caller, then the rows (the inputs of <c>DELETE /admin/solutions/{uniquename}</c> are pinned by
    /// <c>AdminSolutionCascadeTests</c>).
    /// </summary>
    [Fact]
    public async Task Cascades_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await WebApiSolutionProbeTests.StartAsync(fx);
        var w = new World(kit, 1000, 1999);
        var ids = new Ids(w);
        var callers = await CallersAsync(w);
        var rowIds = ids.Rows;
        var dump = new WebApiComputeProbeTests.Dump(fx, kit.CreateClient());
        async Task Rows() => dump.Text.Append(await RowsAsync(w, rowIds));

        dump.Section("arrange: " + Unmanaged + " with every probe component, " + OtherSolution + " holding some, then the data");
        var unmanagedId = w.Take("solution " + Unmanaged);
        await SolutionAsync(kit, unmanagedId, Unmanaged);
        await SolutionAsync(kit, w.Take("solution " + OtherSolution), OtherSolution);
        await ComponentsAsync(kit, ids, Unmanaged, withChoice: true);
        var noteId = kit.Store.GetTable("account")!.Attributes!.Single(a => a.LogicalName == Note).MetadataId!.Value;
        foreach (var (type, id) in new[] { (ComponentType.WebResource, ids.ScriptId), (ComponentType.Attribute, noteId) })
            await kit.Admin.ExecuteAsync(new AddSolutionComponentRequest { ComponentType = type, ComponentId = id, SolutionUniqueName = OtherSolution });
        var accountCreatedOn = kit.Store.GetTable("account")!.Attributes!.Single(a => a.LogicalName == "createdon").MetadataId!.Value;
        w.Name(accountCreatedOn, "column account.createdon");
        await kit.Admin.ExecuteAsync(new CreateManyToManyRequest
        {
            IntersectEntitySchemaName = AccountContact,
            ManyToManyRelationship = new ManyToManyRelationshipMetadata
            {
                SchemaName = AccountContact, Entity1LogicalName = "account", Entity2LogicalName = "contact", IntersectEntityName = AccountContact,
            },
        });
        var intersect = kit.Store.GetTable(AccountContact)!.MetadataId!.Value;
        w.Name(intersect, "table " + AccountContact);
        w.Name(FieldSecurityTables.SystemAdministratorProfileId, "profile System Administrator");
        foreach (var (type, id) in new[] { (ComponentType.Attribute, accountCreatedOn), (ComponentType.Entity, intersect) })
            await kit.Admin.ExecuteAsync(new AddSolutionComponentRequest { ComponentType = type, ComponentId = id, SolutionUniqueName = Unmanaged });
        // AddSolutionComponent refuses the built-in profile; a solution file can list it: its row is written as the import writes one.
        var root = await SecurityTestHelper.RootBusinessUnitAsync(kit.ConnectionString);
        await TestSql.ExecAsync(kit.ConnectionString, """
            INSERT INTO data.solutioncomponent (solutioncomponentid, solutionid, componenttype, objectid, rootcomponentbehavior, ismetadata,
                owningbusinessunit, createdon, modifiedon, statecode, statuscode)
            VALUES (@id, @solution, @type, @object, 0, @ismetadata, @bu, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)
            """, ("@id", w.Take("solutioncomponent of the built-in profile")), ("@solution", unmanagedId), ("@type", ComponentType.FieldSecurityProfile),
            ("@object", FieldSecurityTables.SystemAdministratorProfileId), ("@ismetadata", false), ("@bu", root));
        kit.Cache.Invalidate();
        rowIds.AddRange(await DataAsync(w, "a"));
        await Rows();

        dump.Section("cascade");
        foreach (var caller in callers.Skip(1))
            await SendAsync(dump, "cascade true", HttpMethod.Delete, "/admin/solutions/" + Unmanaged + "?cascade=true", null, caller);
        await SendAsync(dump, "cascade true", HttpMethod.Delete, "/admin/solutions/" + Unmanaged + "?cascade=true", null, callers[0]);
        kit.Cache.Invalidate();
        await Rows();

        CoreDump.AssertGolden("cascade.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Cascades_are_todays));
    }

    // ==== Registrations_are_todays ==================================================================================================

    /// <summary>
    /// The registration checks of a plug-in assembly and a plug-in type through the Web API: in an organization on the
    /// Microsoft SDK, the Creates of an assembly (its identity columns filled) and of an unreadable content, the Creates and Updates of
    /// a type naming a plug-in, a class that is no plug-in, a missing type, a custom workflow activity (with and without
    /// <c>isworkflowactivity</c>), a plug-in marked as an activity and a type of the early-bound assembly, and an Update that touches none
    /// of <c>typename</c>, <c>pluginassemblyid</c> and <c>isworkflowactivity</c>; in an organization on the xrmverse SDK, the same Creates
    /// and an Update of a type that touches none of them (the type written in SQL). Each as the administrator and as a caller without the
    /// registration privileges, then the rows.
    /// </summary>
    [Fact]
    public async Task Registrations_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await WebApiSolutionProbeTests.StartAsync(fx);
        var w = new World(kit, 2000, 2999);
        var text = new StringBuilder();

        // The ids of both organizations, named in this kit (the second one's text is normalized by it too).
        var plugins = w.Take("assembly Xrmd.TestPlugins");
        var broken = w.Take("assembly with an unreadable content");
        var activities = w.Take("assembly Xrmd.TestWorkflowActivities");
        var early = w.Take("assembly Xrmd.TestPlugins.EarlyBound");
        var types = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var name in new[]
                 {
                     "plug-in", "not a plug-in", "missing", "activity", "activity flagged", "plug-in flagged as an activity", "early-bound",
                     "sql type",
                 })
            types[name] = w.Take("type " + name);
        // The built test assemblies: their content is checked against the file, their length is masked (S.2i4).
        var built = new Dictionary<Guid, byte[]>
        {
            [plugins] = PluginTestHelper.TestPluginBytes, [activities] = PluginTestHelper.TestWorkflowActivityBytes,
            [early] = PluginTestHelper.EarlyBoundPluginBytes,
        };

        async Task Section(string cs, HttpClient client, SecurityCache cache, string title, bool sdkFree)
        {
            var reader = await UserInAsync(w, cs, cache, "s2g1 registration reader " + (sdkFree ? "b" : "a"),
                [("prvReadPluginAssembly", DepthMask.Global), ("prvReadPluginType", DepthMask.Global)]);
            var callers = new (string Who, Guid ObjectId)[] { ("the administrator", fx.AdminObjectId), ("s2g1 registration reader", reader) };
            var dump = new WebApiComputeProbeTests.Dump(fx, client);
            dump.Section(title);
            string B64(byte[] bytes) => Convert.ToBase64String(bytes);
            async Task Case(string label, HttpMethod method, string path, JsonObject body)
            {
                foreach (var caller in callers) await SendAsync(dump, label, method, Api + path, body.ToJsonString(), caller);
            }
            JsonObject Assembly(Guid id, string? name, string content)
            {
                var o = new JsonObject { ["pluginassemblyid"] = id.ToString("D"), ["content"] = content };
                if (name is not null) o["name"] = name;
                return o;
            }
            JsonObject Type(Guid id, string typeName, Guid assembly, bool? activity = null)
            {
                var o = new JsonObject
                {
                    ["plugintypeid"] = id.ToString("D"), ["typename"] = typeName, ["name"] = typeName,
                    ["pluginassemblyid@odata.bind"] = $"/pluginassemblies({assembly:D})",
                };
                if (activity is { } flag) o["isworkflowactivity"] = flag;
                return o;
            }

            await Case("Create pluginassembly Xrmd.TestPlugins, no name", HttpMethod.Post, "pluginassemblies", Assembly(plugins, null, B64(PluginTestHelper.TestPluginBytes)));
            await Case("Create pluginassembly, an unreadable content", HttpMethod.Post, "pluginassemblies", Assembly(broken, "s2g1 broken", "AQ=="));
            await Case("Create pluginassembly Xrmd.TestWorkflowActivities", HttpMethod.Post, "pluginassemblies",
                Assembly(activities, "Xrmd.TestWorkflowActivities", B64(PluginTestHelper.TestWorkflowActivityBytes)));
            await Case("Create pluginassembly Xrmd.TestPlugins.EarlyBound", HttpMethod.Post, "pluginassemblies",
                Assembly(early, "Xrmd.TestPlugins.EarlyBound", B64(PluginTestHelper.EarlyBoundPluginBytes)));
            if (sdkFree)
            {
                // The assemblies cannot be created here: written in SQL, so that the Creates of their types reach the registration checks.
                foreach (var (id, name, bytes) in new[]
                         {
                             (plugins, "Xrmd.TestPlugins", PluginTestHelper.TestPluginBytes),
                             (activities, "Xrmd.TestWorkflowActivities", PluginTestHelper.TestWorkflowActivityBytes),
                             (early, "Xrmd.TestPlugins.EarlyBound", PluginTestHelper.EarlyBoundPluginBytes),
                         })
                    await TestSql.ExecAsync(cs,
                        "INSERT INTO data.pluginassembly (pluginassemblyid, name, content, createdon, modifiedon, statecode, statuscode) " +
                        "VALUES (@id, @name, @content, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)",
                        ("@id", id), ("@name", name), ("@content", B64(bytes)));
            }
            await Case("Create plugintype, a plug-in", HttpMethod.Post, "plugintypes", Type(types["plug-in"], ManagedTestSolution.StepPlugin, plugins));
            await Case("Create plugintype, a class that is no plug-in", HttpMethod.Post, "plugintypes", Type(types["not a plug-in"], "Xrmd.TestPlugins.NotAPlugin", plugins));
            await Case("Create plugintype, a missing type", HttpMethod.Post, "plugintypes", Type(types["missing"], "Xrmd.TestPlugins.NoSuchType", plugins));
            await Case("Create plugintype, a custom workflow activity", HttpMethod.Post, "plugintypes",
                Type(types["activity"], "Xrmd.TestWorkflowActivities.CreateTaskActivity", activities));
            await Case("Create plugintype, a custom workflow activity with isworkflowactivity", HttpMethod.Post, "plugintypes",
                Type(types["activity flagged"], "Xrmd.TestWorkflowActivities.DerivedActivity", activities, true));
            await Case("Create plugintype, a plug-in with isworkflowactivity", HttpMethod.Post, "plugintypes",
                Type(types["plug-in flagged as an activity"], "Xrmd.TestPlugins.ThrowPlugin", plugins, true));
            await Case("Create plugintype, an early-bound plug-in", HttpMethod.Post, "plugintypes",
                Type(types["early-bound"], "Xrmd.TestPlugins.EarlyBound.EarlyBoundLogPlugin", early));
            if (sdkFree)
            {
                // A plug-in type that cannot be created here, written in SQL (S.2g1, Decision 2).
                await TestSql.ExecAsync(cs,
                    "INSERT INTO data.plugintype (plugintypeid, typename, name, pluginassemblyid, createdon, modifiedon, statecode, statuscode) " +
                    "VALUES (@id, @typename, @typename, @assembly, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)",
                    ("@id", types["sql type"]), ("@typename", ManagedTestSolution.StepPlugin), ("@assembly", plugins));
                await Case("Update plugintype written in SQL, its name only", HttpMethod.Patch, $"plugintypes({types["sql type"]:D})",
                    new JsonObject { ["name"] = "s2g1 renamed" });
            }
            else
            {
                await Case("Update plugintype, a missing type", HttpMethod.Patch, $"plugintypes({types["plug-in"]:D})", new JsonObject { ["typename"] = "Xrmd.TestPlugins.NoSuchType" });
                await Case("Update plugintype, a class that is no plug-in", HttpMethod.Patch, $"plugintypes({types["plug-in"]:D})", new JsonObject { ["typename"] = "Xrmd.TestPlugins.NotAPlugin" });
                await Case("Update plugintype, a custom workflow activity", HttpMethod.Patch, $"plugintypes({types["plug-in"]:D})",
                    new JsonObject { ["typename"] = "Xrmd.TestWorkflowActivities.CreateTaskActivity", ["pluginassemblyid@odata.bind"] = $"/pluginassemblies({activities:D})" });
                await Case("Update plugintype, a custom workflow activity with isworkflowactivity", HttpMethod.Patch, $"plugintypes({types["plug-in"]:D})",
                    new JsonObject
                    {
                        ["typename"] = "Xrmd.TestWorkflowActivities.DerivedActivity", ["isworkflowactivity"] = true,
                        ["pluginassemblyid@odata.bind"] = $"/pluginassemblies({activities:D})",
                    });
                await Case("Update plugintype, an early-bound plug-in", HttpMethod.Patch, $"plugintypes({types["plug-in"]:D})",
                    new JsonObject
                    {
                        ["typename"] = "Xrmd.TestPlugins.EarlyBound.EarlyBoundLogPlugin", ["isworkflowactivity"] = false,
                        ["pluginassemblyid@odata.bind"] = $"/pluginassemblies({early:D})",
                    });
                await Case("Update plugintype, back to a plug-in", HttpMethod.Patch, $"plugintypes({types["plug-in"]:D})",
                    new JsonObject { ["typename"] = "Xrmd.TestPlugins.SetAttributePlugin", ["pluginassemblyid@odata.bind"] = $"/pluginassemblies({plugins:D})" });
                await Case("Update plugintype, isworkflowactivity true on a plug-in", HttpMethod.Patch, $"plugintypes({types["plug-in"]:D})",
                    new JsonObject { ["isworkflowactivity"] = true });
                await Case("Update plugintype, its name only", HttpMethod.Patch, $"plugintypes({types["plug-in"]:D})", new JsonObject { ["name"] = "s2g1 renamed" });
            }

            dump.Line("  rows:");
            var lines = new List<string>();
            foreach (var r in await TestSql.RowsAsync(cs, "SELECT pluginassemblyid, name, version, culture, publickeytoken, content FROM data.pluginassembly"))
                if (r[0] is Guid g && (g == plugins || g == broken || g == activities || g == early))
                {
                    // The content of a built test assembly is checked against the file here; its length is masked in the comparison (S.2i4).
                    if (built.TryGetValue(g, out var bytes))
                        (r[5] as string).Should().Be(B64(bytes), "{0} stores the content it was given ({1})", w.RoleOf(g, "assembly"), title);
                    lines.Add($"    {w.RoleOf(r[0], "assembly")}: name {Cell(r[1])}, version {Cell(r[2])}, culture {Cell(r[3])}, publickeytoken {Cell(r[4])}, content " +
                              (r[5] is string c ? I(c.Length) + " characters" : "null"));
                }
            foreach (var r in await TestSql.RowsAsync(cs, "SELECT plugintypeid, typename, name, isworkflowactivity, pluginassemblyid FROM data.plugintype"))
                if (r[0] is Guid g && types.ContainsValue(g))
                    lines.Add($"    {w.RoleOf(r[0], "type")}: typename {Cell(r[1])}, name {Cell(r[2])}, isworkflowactivity {Cell(r[3])}, assembly {w.RoleOf(r[4], "assembly")}");
            lines.Sort(StringComparer.Ordinal);
            foreach (var line in lines) dump.Line(line);
            text.Append(dump.Text);
        }

        await Section(kit.ConnectionString, kit.CreateClient(), kit.Cache, "an organization on the Microsoft SDK", sdkFree: false);
        var free = fx.WithOwnDatabase(b => b.UseSetting("Sdk:Mode", "none"));
        try
        {
            var freeCs = free.Services.GetRequiredService<IConfiguration>().GetConnectionString("Org")!;
            await Section(freeCs, free.CreateClient(), free.Services.GetRequiredService<SecurityCache>(), "an organization on the xrmverse SDK", sdkFree: true);
        }
        finally
        {
            await free.DisposeAsync();
        }
        AssertGoldenWithoutBuiltLengths("registration.txt", Normalize(kit, text.ToString()), built.Keys.Select(g => w.RoleOf(g, "assembly")).ToList());
        Timed(clock, nameof(Registrations_are_todays));
    }

    /// <summary>
    /// <see cref="CoreDump.AssertGolden"/> of <paramref name="text"/>, with the content length of each built test assembly's row masked
    /// in both texts, so that the probe passes on any build configuration; the content itself is checked against the built file when the
    /// rows are read. Every other byte is compared as written (S.2i4). The rows masked are those of <paramref name="builtRoles"/>, the
    /// roles of the assemblies whose content is checked, and no other (S.3, Decision 8).
    /// </summary>
    private static void AssertGoldenWithoutBuiltLengths(string name, string text, IReadOnlyCollection<string> builtRoles)
    {
        builtRoles.Should().NotBeEmpty("the probe registers built test assemblies");
        // The length of a built assembly differs between the Debug and Release builds.
        var builtContentLength = new Regex(
            "^(    (?:" + string.Join("|", builtRoles.Select(Regex.Escape)) + @"): .*, content )\d+( characters)$",
            RegexOptions.Multiline | RegexOptions.CultureInvariant);

        var path = Path.Combine(CoreDump.RepositoryRoot(), "tests", "fixtures", Golden, name);
        if (!File.Exists(path))
        {
            CoreDump.AssertGolden(name, text, Golden);
            return;
        }

        string Mask(string t) => builtContentLength.Replace(t, "${1}(length of the built file)${2}");
        var golden = File.ReadAllText(path, Encoding.UTF8);
        Mask(golden).Should().Be(Mask(text));
        Encoding.UTF8.GetBytes(Mask(golden)).Should().Equal(Encoding.UTF8.GetBytes(Mask(text)));
    }

    /// <summary>
    /// A user of the organization of <paramref name="cs"/> with a role of its own holding <paramref name="privileges"/> (as
    /// <see cref="WebApiRelationProbeTests.UserAsync"/> and <see cref="WebApiRelationProbeTests.RoleAsync"/> make them); returns its object id.
    /// </summary>
    private static async Task<Guid> UserInAsync(World w, string cs, SecurityCache cache, string name, (string Privilege, DepthMask Depth)[] privileges)
    {
        var id = w.Take(name);
        var oid = w.Take(name + " object id");
        var roleId = w.Take(name + " role");
        var root = await SecurityTestHelper.RootBusinessUnitAsync(cs);
        await TestSql.ExecAsync(cs, """
            INSERT INTO data.systemuser (systemuserid, fullname, domainname, azureactivedirectoryobjectid, businessunitid, isdisabled,
                owningbusinessunit, createdon, createdby, modifiedon, modifiedby, statecode, statuscode)
            VALUES (@id, @name, @name, @oid, @bu, @disabled, @bu, SYSUTCDATETIME(), @id, SYSUTCDATETIME(), @id, 0, 1)
            """, ("@id", id), ("@name", name), ("@oid", oid), ("@bu", root), ("@disabled", false));
        await TestSql.ExecAsync(cs, """
            INSERT INTO data.role (roleid, name, businessunitid, isinherited, owningbusinessunit, createdon, modifiedon, statecode, statuscode)
            VALUES (@id, @name, @bu, 1, @bu, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)
            """, ("@id", roleId), ("@name", name + " role"), ("@bu", root));
        foreach (var (privilege, depth) in privileges)
            await TestSql.ExecAsync(cs, """
                INSERT INTO data.roleprivileges (roleprivilegesid, roleid, privilegeid, privilegedepthmask, createdon, modifiedon, statecode, statuscode)
                VALUES (NEWID(), @role, @privilege, @depth, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)
                """, ("@role", roleId), ("@privilege", PrivilegeNames.IdOf(privilege)), ("@depth", (int)depth));
        await SecurityTestHelper.AssignRoleAsync(cs, cache, id, roleId, false);
        cache.Invalidate();
        return oid;
    }

    // ==== Authoring_is_todays =======================================================================================================

    /// <summary>
    /// The workflow authoring's solution component: an apply of an existing definition, then of new definitions (each its own id), to
    /// the unmanaged <see cref="Unmanaged"/> as <c>s2g1 author</c> and as the administrator, to the managed <see cref="Managed"/> and to
    /// an unknown solution; after each case the workflow <c>solutioncomponent</c> rows and the probe's <c>workflow</c> rows.
    /// </summary>
    [Fact]
    public async Task Authoring_is_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await WebApiSolutionProbeTests.StartAsync(fx);
        var w = new World(kit, 3000, 3499);
        var dump = new WebApiComputeProbeTests.Dump(fx, kit.CreateClient());
        await SolutionAsync(kit, w.Take("solution " + Unmanaged), Unmanaged);
        await kit.Admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = AuthoringManagedFile() });
        var existing = w.Take("workflow s2g1 existing");
        var created = w.Take("workflow s2g1 new");
        var byAuthor = w.Take("workflow s2g1 new by the author");
        var toManaged = w.Take("workflow s2g1 new to the managed solution");
        var toUnknown = w.Take("workflow s2g1 new to an unknown solution");
        Guid[] workflows = [existing, created, byAuthor, toManaged, toUnknown];
        var author = await w.UserAsync("s2g1 author",
        [
            ("prvReadWorkflow", DepthMask.Global), ("prvCreateWorkflow", DepthMask.Global), ("prvWriteWorkflow", DepthMask.Global),
            ("prvAppendWorkflow", DepthMask.Global), ("prvAppendToWorkflow", DepthMask.Global), ("prvReadSolution", DepthMask.Global),
            ("prvReadTask", DepthMask.Global), ("prvCreateTask", DepthMask.Global),
        ]);
        await using (var scope = kit.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<WorkflowAuthoring>().ApplyAsync(await TestServices.CallerAsync(kit.Services, fx.AdminObjectId),
                WorkflowYaml(existing, "s2g1 existing", "account"), new ApplyOptions(null, false, false), default);
        kit.Cache.Invalidate();

        string Apply(string? solution) => "/authoring/workflows/apply?dryRun=false" + (solution is null ? "" : "&solution=" + solution);
        async Task Case(string label, string? solution, Guid id, string name, (string Who, Guid ObjectId) caller) =>
            await dump.CaseAsync(label, HttpMethod.Post, Apply(solution), WorkflowYaml(id, name, "account"), "text/yaml", caller.ObjectId, caller.Who);
        async Task Rows()
        {
            var lines = new List<string>();
            foreach (var r in await TestSql.RowsAsync(kit.ConnectionString,
                         "SELECT s.uniquename, sc.objectid, sc.componenttype, sc.rootcomponentbehavior FROM data.solutioncomponent sc " +
                         "JOIN data.solution s ON s.solutionid = sc.solutionid WHERE s.uniquename LIKE 's2g1%' AND sc.componenttype = 29"))
                lines.Add($"    {Cell(r[0])}: {w.RoleOf(r[1], "component")}, componenttype {Cell(r[2])}, rootcomponentbehavior {Cell(r[3])}");
            lines.Sort(StringComparer.Ordinal);
            dump.Line("  solutioncomponent (workflows):" + (lines.Count == 0 ? " none" : ""));
            foreach (var line in lines) dump.Line(line);
            lines.Clear();
            foreach (var r in await TestSql.RowsAsync(kit.ConnectionString,
                         $"SELECT workflowid, name, statecode, type, ismanaged FROM data.workflow WHERE workflowid IN ({WebApiSolutionProbeTests.InList(workflows)})"))
                lines.Add($"    {w.RoleOf(r[0], "workflow")}: name {Cell(r[1])}, statecode {Cell(r[2])}, type {Cell(r[3])}, ismanaged {Cell(r[4])}");
            lines.Sort(StringComparer.Ordinal);
            dump.Line("  workflow rows:" + (lines.Count == 0 ? " none" : ""));
            foreach (var line in lines) dump.Line(line);
        }

        dump.Section("an existing definition");
        await Case("to " + Unmanaged, Unmanaged, existing, "s2g1 existing", ("s2g1 author", author));
        await Rows();
        await Case("to the managed " + Managed, Managed, existing, "s2g1 existing", ("the administrator", fx.AdminObjectId));
        await Rows();
        await Case("to an unknown solution", Unknown, existing, "s2g1 existing", ("the administrator", fx.AdminObjectId));
        await Rows();
        await Case("to " + Unmanaged, Unmanaged, existing, "s2g1 existing", ("the administrator", fx.AdminObjectId));
        await Rows();
        await Case("to " + Unmanaged + " again", Unmanaged, existing, "s2g1 existing", ("the administrator", fx.AdminObjectId));
        await Rows();
        dump.Section("a new definition");
        await Case("to " + Unmanaged, Unmanaged, byAuthor, "s2g1 new by the author", ("s2g1 author", author));
        await Rows();
        await Case("to the managed " + Managed, Managed, toManaged, "s2g1 new to the managed solution", ("the administrator", fx.AdminObjectId));
        await Rows();
        await Case("to an unknown solution", Unknown, toUnknown, "s2g1 new to an unknown solution", ("the administrator", fx.AdminObjectId));
        await Rows();
        await Case("to " + Unmanaged, Unmanaged, created, "s2g1 new", ("the administrator", fx.AdminObjectId));
        await Rows();

        CoreDump.AssertGolden("authoring.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Authoring_is_todays));
    }

    /// <summary>The managed <see cref="Managed"/> 1.0.0.0 of the authoring test: one global choice, under <see cref="Publisher"/>.</summary>
    private static byte[] AuthoringManagedFile() =>
        Rezip(ManagedTestSolution.Build(new ManagedSpec(Managed, "1.0.0.0", true, [], OptionSets: [new TestOptionSet(Choice, "S2g1 choice", [(100010000, "One")])])),
            (name, bytes) =>
            {
                if (name != "solution.xml") return bytes;
                var doc = XDocument.Parse(Encoding.UTF8.GetString(bytes).TrimStart('﻿'));
                var publisher = doc.Root!.Element("SolutionManifest")!.Element("Publisher")!;
                publisher.Element("UniqueName")!.Value = Publisher.UniqueName;
                publisher.Element("LocalizedNames")!.Element("LocalizedName")!.SetAttributeValue("description", Publisher.UniqueName);
                publisher.Element("CustomizationPrefix")!.Value = Publisher.Prefix;
                publisher.Element("CustomizationOptionValuePrefix")!.Value = I(Publisher.OptionValuePrefix);
                return Encoding.UTF8.GetBytes(doc.ToString(SaveOptions.DisableFormatting));
            });
}
