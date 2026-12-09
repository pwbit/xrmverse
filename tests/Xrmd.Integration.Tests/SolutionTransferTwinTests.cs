using System.Reflection;
using FluentAssertions;
using Xrmd.Abstractions;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;
using Xrmd.Solution;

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
                        SettingsUpgradesAsBefore.AccessTeams(store), upgrade.Name);
                    break;
                case "ChangeTrackingSettingsUpgrade":
                    Same(((IEnumerable<(TableDefinition Table, bool On, bool Allowed)>)Candidates(typeof(ChangeTrackingSettingsUpgrade), store)).ToList(),
                        SettingsUpgradesAsBefore.ChangeTracking(store), upgrade.Name);
                    break;
                case "DuplicateDetectionSettingsUpgrade":
                    Same(((IEnumerable<(TableDefinition Table, bool On, bool Allowed)>)Candidates(typeof(DuplicateDetectionSettingsUpgrade), store)).ToList(),
                        SettingsUpgradesAsBefore.DuplicateDetection(store), upgrade.Name);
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

    /// <summary>The tables of a settings upgrade with whether each is on and allowed equal the frozen reasons, in the same order.</summary>
    private static void Same(List<(TableDefinition Table, bool On, bool Allowed)> model, List<(string Table, string? Column, string Reason)> before, string name)
    {
        model.Should().NotBeEmpty(name);
        model.Select(c => (c.Table.LogicalName!, (string?)null, c.On ? "on" : c.Allowed ? "allowed" : "not allowed"))
            .Should().Equal(before, name);
    }
}
