using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Xrmd.Abstractions;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;
using Xrmd.Solution;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin tests of the solution import and export that moved onto the model (S.2g2a): the reads of the code that runs equal the
/// frozen reads of the code it replaced.
/// </summary>
[Collection("xrmd")]
public sealed class SolutionTransferTwinTests(XrmdFixture fx)
{
    private static string SolutionSource(params string[] path)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        var root = dir?.FullName ?? throw new InvalidOperationException("xrmverse.sln not found above " + AppContext.BaseDirectory);
        return File.ReadAllText(Path.Combine([root, "src", "Xrmd.Solution", .. path]));
    }

    [Fact]
    public void Workflow_definition_check_is_todays()
    {
        ComponentType.IsWorkflowDefinition(null).Should().BeTrue();
        ComponentType.IsWorkflowDefinition(DBNull.Value).Should().BeTrue();
        for (var value = -1; value <= 3; value++)
            ComponentType.IsWorkflowDefinition(value).Should().Be(value == 1, value.ToString());
        ComponentType.IsWorkflowDefinition("1").Should().BeFalse();
        SolutionSource("ComponentType.cs").Should().NotContain("Microsoft.Xrm").And.NotContain("OptionSetValue");
    }

    [Fact]
    public void Sdk_readers_are_in_their_file()
    {
        var sdk = SolutionSource("Sdk", "SolutionRequests.Sdk.cs");
        sdk.Should().Contain("public static (byte[] File, ImportOptions Options) ReadRequest(OrganizationRequest request)")
            .And.Contain("public static string ReadRequest(OrganizationRequest request)")
            .And.Contain("public async Task<byte[]> ExportAsync(Caller caller, OrganizationRequest request, CancellationToken ct)");
        SolutionSource("SolutionImporter.cs").Should().NotContain("ReadRequest(OrganizationRequest request");
        var exporter = SolutionSource("SolutionExporter.cs");
        exporter.Should().NotContain("ReadRequest(OrganizationRequest request").And.NotContain("Caller caller, OrganizationRequest");
    }

    /// <summary>
    /// The importer's row half on the model (S.2g2a, Decision 6): the fields of <c>RowWrite</c> and the parameters and return types of
    /// the members that plan, check and write the rows name no SDK type, and the importer no longer crosses the core's SDK boundary.
    /// Process triggers and the owner of a workflow row (<c>WorkflowRow.OwnerId</c>) stay SDK types until S.2h1: they are types of
    /// <c>Xrmd.Workflows</c>.
    /// <c>Import_calls_are_todays</c> (<see cref="SolutionImportProbeTests"/>) is the behaviour check.
    /// </summary>
    [Fact]
    public void Import_rows_name_no_sdk_type()
    {
        static bool IsSdk(Type type) =>
            type.Assembly.GetName().Name is { } name && (name.StartsWith("Microsoft.Xrm", StringComparison.Ordinal) || name.StartsWith("Microsoft.Crm", StringComparison.Ordinal))
            || (type.HasElementType && IsSdk(type.GetElementType()!))
            || (type.IsGenericType && type.GetGenericArguments().Any(IsSdk));
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var importer = typeof(SolutionImporter);
        var rowWrite = importer.GetNestedType("RowWrite", BindingFlags.NonPublic);
        rowWrite.Should().NotBeNull();
        var types = new List<(string Member, Type Type)>();
        types.AddRange(rowWrite!.GetProperties(all).Select(p => ("RowWrite." + p.Name, p.PropertyType)));
        types.AddRange(rowWrite.GetFields(all).Select(f => ("RowWrite." + f.Name, f.FieldType)));
        types.AddRange(rowWrite.GetConstructors(all).SelectMany(c => c.GetParameters().Select(p => ("RowWrite(" + p.Name + ")", p.ParameterType))));
        string[] members =
        [
            "Request", "WithoutImportOnlyColumns", "WriteRowAsync", "WriteImportOnlyColumnsAsync", "RowSource", "RequestedRows", "KeptRows",
            "EnforceSystemTableRulesAsync", "ApplyFieldPermissionsAsync", "PlanRowsAsync", "OpaqueRowAsync", "PlanCustomControlsAsync",
            "PlanCustomApisAsync", "CustomApiRowsAsync", "LogCustomApiAsync", "PlanEnvironmentVariablesAsync", "WriteWorkflowAsync",
            "ApplyEntityMapsAsync", "ApplyAppModuleLinksAsync", "ApplyPublisherAndSolutionAsync", "ImportJob", "WriteFailedJobAsync",
        ];
        foreach (var name in members)
        {
            var methods = importer.GetMethods(all).Where(m => m.Name == name).ToList();
            methods.Should().NotBeEmpty(name);
            foreach (var method in methods)
            {
                types.Add((name, method.ReturnType));
                types.AddRange(method.GetParameters().Select(p => (name + "(" + p.Name + ")", p.ParameterType)));
            }
        }
        types.Where(t => IsSdk(t.Type)).Select(t => $"{t.Member}: {t.Type}").Should().BeEmpty();
        SolutionSource("SolutionImporter.cs").Should().NotContain("CoreSdkBoundary");
    }

    /// <summary>
    /// The package on the model (S.2g2b, Decision 2): the properties, primary-constructor parameters and other members of
    /// <see cref="SolutionPackage"/> and of every <c>Package*</c> record of <c>SolutionPackage.cs</c>, and the members of
    /// <see cref="Xrmd.Solution.Layers.LayerPayload"/>, name no SDK type. <c>Package_is_todays</c> (<see cref="SolutionPackageTwinTests"/>)
    /// is the behaviour check.
    /// </summary>
    [Fact]
    public void Package_types_name_no_sdk_type()
    {
        var records = typeof(SolutionPackage).Assembly.GetTypes()
            .Where(t => t.Namespace == typeof(SolutionPackage).Namespace && t.IsPublic
                        && (t == typeof(SolutionPackage) || t.Name.StartsWith("Package", StringComparison.Ordinal)))
            .Where(t => SolutionSource("SolutionPackage.cs").Contains($"public sealed record {t.Name}(", StringComparison.Ordinal))
            .ToList();
        records.Select(t => t.Name).Should().Contain(["SolutionPackage", "PackagePublisher", "PackageSolution", "PackageCustomApi",
            "PackageCustomApiField", "PackageStep", "PackageComponentSource"]);
        var found = records.SelectMany(t => NoSdkType(t)).ToList();
        found.AddRange(NoSdkType(typeof(Xrmd.Solution.Layers.LayerPayload)));
        found.Should().BeEmpty();
    }

    /// <summary>
    /// The reader on the model (S.2g2b, Decision 5): the members of <see cref="CustomizationsReader"/>, its nested state types
    /// included, and of <c>CustomApiReader</c> name no SDK type. <c>Package_is_todays</c> (<see cref="SolutionPackageTwinTests"/>) is
    /// the behaviour check.
    /// </summary>
    [Fact]
    public void Reader_names_no_sdk_type()
    {
        var customApiReader = typeof(CustomizationsReader).Assembly.GetType("Xrmd.Solution.CustomApiReader");
        customApiReader.Should().NotBeNull();
        var found = NoSdkType(typeof(CustomizationsReader));
        found.AddRange(NoSdkType(customApiReader!));
        found.Should().BeEmpty();
    }

    /// <summary>
    /// The writer on the model (S.2g2b, Decision 6): the members of <see cref="CustomizationsWriter"/> and of <see cref="KeptXml"/>
    /// name no SDK type. <c>Package_is_todays</c> (<see cref="SolutionPackageTwinTests"/>) and the export goldens are the behaviour
    /// check.
    /// </summary>
    [Fact]
    public void Writer_names_no_sdk_type()
    {
        var found = NoSdkType(typeof(CustomizationsWriter));
        found.AddRange(NoSdkType(typeof(KeptXml)));
        found.Should().BeEmpty();
    }

    /// <summary>
    /// The exporter on the model (S.2g2b, Decision 7): the members of <see cref="SolutionExporter"/>, its nested types included, name no
    /// SDK type but the request reader and the request export of <c>Sdk/SolutionRequests.Sdk.cs</c> (<c>ReadRequest(OrganizationRequest)</c>,
    /// <c>ExportAsync(Caller, OrganizationRequest, CancellationToken)</c>). <c>Exports_are_todays</c> (<see cref="SolutionExportProbeTests"/>)
    /// is the behaviour check.
    /// </summary>
    [Fact]
    public void Exporter_names_no_sdk_type()
    {
        NoSdkType(typeof(SolutionExporter), "ReadRequest", "ExportAsync").Should().BeEmpty();
    }

    /// <summary>
    /// An export leaves the store as it was (S.2g2b, Decision 7): on an organization database of its own with <c>s2g2unmanaged</c>
    /// imported, the model JSON of every table, relationship and choice set of the store the export reads is the same before an export
    /// and after two; the two files hold the same entries, in the same order, with the same bytes (a solution file carries the time it
    /// was written in its entry headers, so the files themselves are compared entry by entry). The two exports compare in the
    /// database's row order, which the export's queries do not sort (<c>ComponentsAsync</c> has no ORDER BY).
    /// </summary>
    [Fact]
    public async Task Export_leaves_the_store_as_it_was()
    {
        const string api = "/api/data/v9.2/";
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        using var client = kit.CreateClient();
        var org = new SolutionImportProbeTests.Org(fx, kit.Services, kit.ConnectionString, client, 1000, 1999);
        await org.StartAsync();
        async Task<string> PostAsync(string message, JsonObject body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, api + message)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.NoContent], text);
            return text;
        }
        var job = new Guid(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-000052c3{1000:D4}"));
        await PostAsync("ImportSolution", new JsonObject
        {
            ["CustomizationFile"] = Convert.ToBase64String(SolutionImportProbeTests.UnmanagedFile()), ["ImportJobId"] = job.ToString("D"),
        });
        org.Cache.Invalidate();

        List<string> Store()
        {
            var store = kit.Store;
            return
            [
                .. store.GetAllTables().Select(MetadataJson.Serialize),
                .. store.GetOneToManyDefinitions().Select(MetadataJson.SerializeRelationship),
                .. store.GetManyToManyDefinitions().Select(MetadataJson.SerializeRelationship),
                .. store.GetAllChoiceSets().Select(MetadataJson.SerializeChoiceSet),
            ];
        }
        async Task<List<(string Name, byte[] Content)>> ExportAsync()
        {
            var answer = await PostAsync("ExportSolution", new JsonObject { ["SolutionName"] = SolutionImportProbeTests.Unmanaged, ["Managed"] = false });
            var file = Convert.FromBase64String(JsonNode.Parse(answer)!["ExportSolutionFile"]!.GetValue<string>());
            using var zip = new ZipArchive(new MemoryStream(file));
            var entries = new List<(string Name, byte[] Content)>();
            foreach (var entry in zip.Entries)
            {
                using var content = new MemoryStream();
                await using (var stream = entry.Open()) await stream.CopyToAsync(content);
                entries.Add((entry.FullName, content.ToArray()));
            }
            return entries;
        }

        var before = Store();
        before.Should().Contain(json => json.Contains("\"new_s2g2item\"", StringComparison.Ordinal), "s2g2unmanaged is imported");
        var first = await ExportAsync();
        var second = await ExportAsync();
        Store().Should().Equal(before, "an export changes no definition of the store");
        first.Should().NotBeEmpty();
        second.Select(e => e.Name).Should().Equal(first.Select(e => e.Name));
        for (var i = 0; i < first.Count; i++)
            second[i].Content.Should().Equal(first[i].Content, first[i].Name);
    }

    /// <summary>
    /// The members of <paramref name="type"/> that name a type of an SDK namespace (<c>Microsoft.Xrm.Sdk*</c>, <c>Microsoft.Crm.Sdk*</c>),
    /// generic arguments and element types included, as <c>Type.Member: type</c>: its fields, properties, constructor and method
    /// parameters and return types, and those of its nested types (compiler-generated types skipped). A member, nested type or
    /// constructor parameter named in <paramref name="excluded"/> is not read.
    /// </summary>
    private static List<string> NoSdkType(Type type, params string[] excluded)
    {
        static bool IsSdk(Type t) =>
            (t.Namespace is { } ns && (ns.StartsWith("Microsoft.Xrm.Sdk", StringComparison.Ordinal) || ns.StartsWith("Microsoft.Crm.Sdk", StringComparison.Ordinal)))
            || (t.HasElementType && IsSdk(t.GetElementType()!))
            || (t.IsGenericType && !t.IsGenericTypeDefinition && t.GetGenericArguments().Any(IsSdk));
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var types = new List<(string Member, Type Type)>();
        void Read(Type t)
        {
            if (t.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)) return;
            var name = t.Name;
            types.AddRange(t.GetFields(all).Where(f => !excluded.Contains(f.Name)).Select(f => ($"{name}.{f.Name}", f.FieldType)));
            types.AddRange(t.GetProperties(all).Where(p => !excluded.Contains(p.Name)).Select(p => ($"{name}.{p.Name}", p.PropertyType)));
            types.AddRange(t.GetConstructors(all).SelectMany(c => c.GetParameters().Where(p => !excluded.Contains(p.Name))
                .Select(p => ($"{name}({p.Name})", p.ParameterType))));
            foreach (var method in t.GetMethods(all).Where(m => !excluded.Contains(m.Name)))
            {
                types.Add(($"{name}.{method.Name}", method.ReturnType));
                types.AddRange(method.GetParameters().Select(p => ($"{name}.{method.Name}({p.Name})", p.ParameterType)));
            }
            foreach (var nested in t.GetNestedTypes(all).Where(n => !excluded.Contains(n.Name))) Read(nested);
        }
        Read(type);
        return [.. types.Where(t => IsSdk(t.Type)).Select(t => $"{t.Member}: {t.Type}")];
    }

    private static string Flag(bool value) => value ? "true" : "false";

    /// <summary>The <c>Candidates</c> member of an upgrade, which its <c>EnsureAsync</c> itself reads its selection with.</summary>
    private static object Candidates(Type upgrade, IMetadataStore store)
    {
        var member = upgrade.GetMethod("Candidates", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        member.Should().NotBeNull($"{upgrade.Name} reads its selection through one Candidates member");
        return member!.Invoke(null, [store])!;
    }

    /// <summary>
    /// For each of the seven settings upgrades, on an organization database of its own arranged as the upgrade probe arranges it
    /// (S.2g2a, Decision 3): the selection and the values of <see cref="SettingsUpgradesAsBefore"/> (the SDK reads the upgrades made
    /// before they moved onto the model) equal those of the member of the upgrade that the running code reads, for every table and
    /// column of the seeded metadata and of the arranged tables, in the same order.
    /// </summary>
    [Fact]
    public async Task Upgrades_read_as_the_sdk()
    {
        var probe = new SettingsUpgradeProbeTests(fx, null!);
        var upgrades = probe.Upgrades();
        upgrades.Select(u => u.Name).Should().Equal("AuditSettingsUpgrade", "AccessTeamSettingsUpgrade", "ChangeTrackingSettingsUpgrade",
            "DuplicateDetectionSettingsUpgrade", "CurrencyColumnsUpgrade", "ActivitySettingsUpgrade", "QueueSettingsUpgrade");
        for (var i = 0; i < upgrades.Length; i++)
        {
            var upgrade = upgrades[i];
            await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
            using var client = kit.CreateClient();
            var first = 3500 + 200 * i;
            var org = new SolutionImportProbeTests.Org(fx, kit.Services, kit.ConnectionString, client, first, first + 199);
            await org.StartAsync();
            await upgrade.Arrange(kit, org);
            var store = await SettingsUpgradeProbeTests.LoadedAsync(kit.ConnectionString);

            switch (upgrade.Name)
            {
                case "AuditSettingsUpgrade":
                    var audit = ((IEnumerable<(TableDefinition Table, ColumnDefinition? Column, ManagedFlag Rule)>)Candidates(typeof(AuditSettingsUpgrade), store)).ToList();
                    audit.Select(c => (c.Table.LogicalName!, c.Column?.LogicalName, c.Column is null && c.Table.IsIntersect == true ? "no setting, intersect" : "no setting"))
                        .Should().Equal(SettingsUpgradesAsBefore.Audit(store), upgrade.Name);
                    audit.Select(c => (c.Table.LogicalName!, c.Column?.LogicalName, c.Rule.Value, c.Rule.CanBeChanged))
                        .Should().Equal(SettingsUpgradesAsBefore.AuditSettings(store), upgrade.Name);
                    break;
                case "AccessTeamSettingsUpgrade":
                    Same(((IEnumerable<(TableDefinition Table, bool On, bool Allowed)>)Candidates(typeof(AccessTeamSettingsUpgrade), store)).ToList(),
                        SettingsUpgradesAsBefore.AccessTeamsState(store), upgrade.Name);
                    break;
                case "ChangeTrackingSettingsUpgrade":
                    Same(((IEnumerable<(TableDefinition Table, bool On, bool Allowed)>)Candidates(typeof(ChangeTrackingSettingsUpgrade), store)).ToList(),
                        SettingsUpgradesAsBefore.ChangeTrackingState(store), upgrade.Name);
                    break;
                case "DuplicateDetectionSettingsUpgrade":
                    Same(((IEnumerable<(TableDefinition Table, bool On, bool Allowed)>)Candidates(typeof(DuplicateDetectionSettingsUpgrade), store)).ToList(),
                        SettingsUpgradesAsBefore.DuplicateDetectionState(store), upgrade.Name);
                    break;
                case "CurrencyColumnsUpgrade":
                    var (tables, navigations) = ((List<string> Tables, Func<List<string>> LegacyNavigations))Candidates(typeof(CurrencyColumnsUpgrade), store);
                    tables.Should().NotBeEmpty().And.Equal(SettingsUpgradesAsBefore.CurrencyTables(store), upgrade.Name);
                    navigations().Should().Equal(SettingsUpgradesAsBefore.LegacyCurrencyNavigations(store), upgrade.Name);
                    break;
                case "ActivitySettingsUpgrade":
                    ((IEnumerable<(TableDefinition Table, string? Mask, Func<bool, bool, string?> Refusal)>)Candidates(typeof(ActivitySettingsUpgrade), store))
                        .Select(c => (c.Table.LogicalName!, (string?)null,
                            $"activities {Flag(c.Table.HasActivities == true)}, notes {Flag(c.Table.HasNotes == true)}, type mask {c.Mask ?? "none"}, " +
                            $"activities refused: {c.Refusal(true, false) ?? "no"}, notes refused: {c.Refusal(false, true) ?? "no"}"))
                        .ToList().Should().Equal(SettingsUpgradesAsBefore.Activities(store), upgrade.Name);
                    break;
                case "QueueSettingsUpgrade":
                    ((IEnumerable<(TableDefinition Table, bool On, bool IsActivity, Func<string?> Refusal)>)Candidates(typeof(QueueSettingsUpgrade), store))
                        .Select(c => (c.Table.LogicalName!, (string?)null,
                            $"on {Flag(c.On)}, value {(c.Table.IsValidForQueue is null ? "none" : "set")}, activity table {Flag(c.IsActivity)}, " +
                            $"refused: {c.Refusal() ?? "no"}"))
                        .ToList().Should().Equal(SettingsUpgradesAsBefore.Queues(store), upgrade.Name);
                    break;
                default:
                    throw new InvalidOperationException(upgrade.Name);
            }
        }
    }

    /// <summary>The tables of a settings upgrade with whether each is on and allowed equal the frozen (on, allowed) pairs, in the same order.</summary>
    private static void Same(List<(TableDefinition Table, bool On, bool Allowed)> model, List<(string Table, bool On, bool Allowed)> before, string name)
    {
        model.Should().NotBeEmpty(name);
        model.Select(c => (c.Table.LogicalName!, c.On, c.Allowed)).Should().Equal(before, name);
    }
}
