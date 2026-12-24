using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
    private static string SolutionSource(params string[] path) => File.ReadAllText(SolutionPath(path));

    private static string SolutionPath(params string[] path)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        var root = dir?.FullName ?? throw new InvalidOperationException("xrmverse.sln not found above " + AppContext.BaseDirectory);
        return Path.Combine([root, "src", "Xrmd.Solution", .. path]);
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

    /// <summary>
    /// The SDK readers of the solution requests are in no source file of <c>Xrmd.Solution</c> (S.2i2a, Decision 4): the SDK edge reads
    /// a request in with a mirror and calls the model readers, and their test copies are under <c>tests/Shared/SdkTwins/Solution</c>.
    /// </summary>
    [Fact]
    public void Sdk_readers_are_in_their_file()
    {
        File.Exists(SolutionPath("Sdk", "SolutionRequests.Sdk.cs")).Should().BeFalse();
        var root = SolutionPath();
        var declaring = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(f => !f.StartsWith("bin/", StringComparison.Ordinal) && !f.StartsWith("obj/", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(Path.Combine(root, f)) is var text
                        && (text.Contains("ReadRequest(OrganizationRequest request", StringComparison.Ordinal)
                            || text.Contains("Caller caller, OrganizationRequest", StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal)
            .ToList();
        declaring.Should().BeEmpty();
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
    /// The importer's reads and checks on the model (S.2g2c): the parameters and return types of every overload of the methods that
    /// read the package's and the store's metadata to check and plan an import name no SDK type, generic arguments included, nor the
    /// package's SDK view; the SDK members that only tests still call are no longer in the main files. The helpers these methods
    /// share with the metadata writes are not listed. <c>Import_calls_are_todays</c> (<see cref="SolutionImportProbeTests"/>) and
    /// <c>Differences_are_todays</c> (<c>MetadataDifferencesTwinTests</c>) are the behaviour checks.
    /// </summary>
    [Fact]
    public void Import_checks_name_no_sdk_type()
    {
        string[] methods =
        [
            "PrepareAsync", "PrepareRestoreAsync", "RestoreTargetsOf", "CheckRestoreDifferences", "CheckDependencies",
            "CheckHierarchicalRelationships", "CheckPublisherPrefixes", "CheckReimportDifferences", "MaxLengthOf", "LogNotApplied",
            "PlanFieldPermissions", "DemandFieldSecurityImportAsync", "SecuredAfterImport", "ResultingAttributes", "PlanRowsAsync",
            "ResolveFilterAsync", "CheckFilteringAttributes", "PlanCustomApisAsync", "ManagedComponents", "DemandManagedPropertiesAsync",
            "DemandNewRelationshipAllowedAsync", "ValidateEntityMap", "ApplyAppModuleLinksAsync", "ExistsAsync", "UnsupportedXml",
            "CustomApiRowsAsync", "PlanActionMessagesAsync", "PlanCustomControlsAsync", "PlanEnvironmentVariablesAsync",
        ];
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var found = new List<string>();
        foreach (var name in methods)
        {
            var overloads = typeof(SolutionImporter).GetMethods(all).Where(m => m.Name == name).ToList();
            overloads.Should().NotBeEmpty(name);
            foreach (var method in overloads)
            {
                if (IsSdk(method.ReturnType)) found.Add($"{name}: {method.ReturnType}");
                found.AddRange(method.GetParameters().Where(p => IsSdk(p.ParameterType)).Select(p => $"{name}({p.Name}): {p.ParameterType}"));
            }
        }
        found.Should().BeEmpty();
        File.Exists(SolutionPath("MetadataRequestRules.cs")).Should().BeFalse();
        SolutionSource("Layers", "ManagedProperties.cs").Should().NotContain("Microsoft.Xrm").And.NotContain("Microsoft.Crm");
    }

    /// <summary>
    /// The importer's metadata writes on the model (S.2g2c): the members of <see cref="SolutionImporter"/>, its nested types included,
    /// name no SDK type but the SDK request reader (<c>ReadRequest(OrganizationRequest)</c>); <see cref="MetadataDifferences"/> names
    /// none; the package's SDK view is gone. <c>Import_calls_are_todays</c>
    /// (<see cref="SolutionImportProbeTests"/>) and <c>Differences_are_todays</c> (<c>MetadataDifferencesTwinTests</c>) are the
    /// behaviour checks.
    /// </summary>
    [Fact]
    public void Importer_names_no_sdk_type()
    {
        NoSdkType(typeof(SolutionImporter), "ReadRequest").Should().BeEmpty();
        NoSdkType(typeof(MetadataDifferences)).Should().BeEmpty();
        typeof(SolutionImporter).Assembly.GetType("Xrmd.Solution.SdkPackage").Should().BeNull();
    }

    /// <summary>
    /// The SDK use of <c>Xrmd.Solution</c> is under <c>Sdk/</c> (S.2g2c): no other source file of the project (bin and obj skipped) has,
    /// outside comments and string literals, a using directive of an SDK namespace (<c>Microsoft.Xrm.Sdk</c>, <c>Microsoft.Crm.Sdk</c>,
    /// <c>Microsoft.PowerPlatform.Dataverse</c>, <c>Xrmd.Metadata.Sdk</c>, whose extension methods return SDK views without naming a
    /// type) or a name qualified by one (the rule of <c>SdkUsageTests</c>); and <c>Sdk/</c> holds no file: the one kept until S.2i3
    /// (S.2i2a, Decision 4) is in the SDK adapters (S.2i3c5, Decision 2).
    /// </summary>
    [Fact]
    public void Solution_sdk_use_is_under_sdk()
    {
        const string sdkNamespace = @"(?:Microsoft\.(?:Xrm|Crm)\.Sdk|Microsoft\.PowerPlatform\.Dataverse|Xrmd\.Metadata\.Sdk)";
        var sdkUsing = new Regex(@"^\s*(?:global\s+)?using\s+(?:static\s+)?(?:@?\w+\s*=\s*)?(?:global::)?" + sdkNamespace + @"\b",
            RegexOptions.Multiline | RegexOptions.CultureInvariant);
        var sdkQualifiedName = new Regex(@"\b" + sdkNamespace + @"\.[A-Z]", RegexOptions.CultureInvariant);
        var root = SolutionPath();
        var files = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(f => !f.StartsWith("bin/", StringComparison.Ordinal) && !f.StartsWith("obj/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();
        var outside = files.Where(f => !f.StartsWith("Sdk/", StringComparison.Ordinal))
            .Where(f =>
            {
                var code = WithoutComments(File.ReadAllText(Path.Combine(root, f)));
                return sdkUsing.IsMatch(code) || sdkQualifiedName.IsMatch(code);
            })
            .ToList();
        outside.Should().BeEmpty();
        files.Where(f => f.StartsWith("Sdk/", StringComparison.Ordinal)).Should().BeEmpty();
    }

    /// <summary>
    /// The exporter on the model (S.2g2b, Decision 7): the members of <see cref="SolutionExporter"/>, its nested types included, name no
    /// SDK type. The members named <c>ReadRequest</c> and <c>ExportAsync</c> are not read: their SDK forms left the product
    /// (S.2i2a, Decision 4) and only their model forms remain. <c>Exports_are_todays</c> (<see cref="SolutionExportProbeTests"/>) is the
    /// behaviour check.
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
    /// An import leaves the definitions the store had published as they were (S.2g2c): on an organization database of
    /// its own, every table (and each of its columns), one-to-many and many-to-many relationship and choice set of the store is held
    /// with its model JSON; <c>s2g2unmanaged</c> is imported and the objects the store publishes after it are held the same way; it
    /// is imported again; then each held object, serialized again, has the JSON it was held with (an object held twice keeps the
    /// first JSON). The store's objects are the ones its reads hand out, so a definition object changed in place shows.
    /// </summary>
    [Fact]
    public async Task Import_leaves_the_published_definitions_as_they_were()
    {
        const string api = "/api/data/v9.2/";
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        using var client = kit.CreateClient();
        var org = new SolutionImportProbeTests.Org(fx, kit.Services, kit.ConnectionString, client, 0, 999);
        await org.StartAsync();
        async Task ImportAsync(int n)
        {
            var job = new Guid(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-000052c4{n:D4}"));
            using var request = new HttpRequestMessage(HttpMethod.Post, api + "ImportSolution")
            {
                Content = new StringContent(new JsonObject
                {
                    ["CustomizationFile"] = Convert.ToBase64String(SolutionImportProbeTests.UnmanagedFile()), ["ImportJobId"] = job.ToString("D"),
                }.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.NoContent], text);
            org.Cache.Invalidate();
        }

        var held = new HeldDefinitions(kit);

        held.HoldAll();
        var seeded = held.Count;
        seeded.Should().BeGreaterThan(0, "the organization starts with its seeded metadata");
        await ImportAsync(0);
        held.HoldAll();
        held.Count.Should().BeGreaterThan(seeded, "s2g2unmanaged publishes definitions the store did not hold");
        held.Names.Should().Contain("table new_s2g2item");
        await ImportAsync(1);

        held.Changed().Should().BeEmpty("an import never changes a definition object the store had published");
    }

    /// <summary>
    /// A managed solution's upgrade and uninstall leave the definitions the store had published as they were (S.2i2a, Decision 7): on
    /// an organization database of its own, the store's objects are held as <see cref="Import_leaves_the_published_definitions_as_they_were"/>
    /// holds them; <c>s2g2managed</c> 1.0.0.0 is imported, <c>StageAndUpgrade</c> runs with 2.0.0.0, then the solution is uninstalled
    /// (its job run); after each step the objects the store publishes are held too, and each held object, serialized again, has the
    /// JSON it was held with.
    /// </summary>
    [Fact]
    public async Task Published_definitions_hold_across_a_managed_upgrade_and_uninstall()
    {
        const string api = "/api/data/v9.2/";
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        using var client = kit.CreateClient();
        var org = new SolutionImportProbeTests.Org(fx, kit.Services, kit.ConnectionString, client, 2000, 2999);
        await org.StartAsync();
        async Task PostAsync(string action, JsonObject body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, api + action)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.NoContent], text);
            org.Cache.Invalidate();
        }
        Task ImportAsync(string action, string version, int n) => PostAsync(action, new JsonObject
        {
            ["CustomizationFile"] = Convert.ToBase64String(SolutionImportProbeTests.ManagedFile(version)),
            ["ImportJobId"] = new Guid(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-000052c5{n:D4}")).ToString("D"),
        });

        var held = new HeldDefinitions(kit);
        void Unchanged(string step) =>
            held.Changed().Should().BeEmpty($"{step} never changes a definition object the store had published");

        held.HoldAll();
        var seeded = held.Count;
        seeded.Should().BeGreaterThan(0, "the organization starts with its seeded metadata");
        await ImportAsync("ImportSolution", "1.0.0.0", 0);
        held.HoldAll();
        held.Count.Should().BeGreaterThan(seeded, "s2g2managed publishes definitions the store did not hold");
        held.Names.Should().Contain("table new_s2g2mitem");
        Unchanged("an import of s2g2managed 1.0.0.0");
        await ImportAsync("StageAndUpgrade", "2.0.0.0", 1);
        held.HoldAll();
        Unchanged("StageAndUpgrade to s2g2managed 2.0.0.0");
        (await VersionAsync()).Should().Be("2.0.0.0", "StageAndUpgrade installs s2g2managed 2.0.0.0");
        await PostAsync("UninstallSolutionAsync", new JsonObject { ["SolutionUniqueName"] = SolutionImportProbeTests.Managed });
        (await org.RunJobsAsync()).Should().BeGreaterThan(0, "the uninstall runs as a job");
        held.HoldAll();
        Unchanged("the uninstall of s2g2managed");
        var published = new HeldDefinitions(kit);
        published.HoldAll();
        published.Names.Should().NotContain("table new_s2g2mitem", "the uninstall removes the table of s2g2managed");
        kit.Store.GetTable("new_s2g2mitem").Should().BeNull("the uninstall removes the table of s2g2managed");

        async Task<string?> VersionAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                api + $"solutions?$select=version&$filter=uniquename eq '{SolutionImportProbeTests.Managed}'");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, text);
            return JsonNode.Parse(text)!["value"]!.AsArray().Single()!["version"]!.GetValue<string>();
        }
    }

    /// <summary>
    /// The definition objects a store has published, each held with its name and its model JSON at the time it was first held: every
    /// table (and each of its columns), one-to-many and many-to-many relationship and choice set. An object held twice keeps the first
    /// JSON; the objects are compared by reference, so a definition object changed in place shows in <see cref="Changed"/>.
    /// </summary>
    private sealed class HeldDefinitions(CoreScenarioKit kit)
    {
        private readonly Dictionary<object, (string Name, Func<object, string> Serialize, string Json)> held =
            new(ReferenceEqualityComparer.Instance);

        /// <summary>The number of objects held.</summary>
        public int Count => held.Count;

        /// <summary>The names of the objects held, as <c>kind name</c>.</summary>
        public IEnumerable<string> Names => held.Values.Select(h => h.Name);

        /// <summary>Holds every definition object the store publishes now that is not held yet.</summary>
        public void HoldAll()
        {
            var store = kit.Store;
            foreach (var table in store.GetAllTables())
            {
                Hold("table", table, t => t.LogicalName!, MetadataJson.Serialize);
                foreach (var column in table.Attributes ?? [])
                    Hold("column", column, c => $"{table.LogicalName}.{c.LogicalName}", MetadataJson.SerializeColumn);
            }
            foreach (var relationship in store.GetOneToManyDefinitions())
                Hold("one-to-many", relationship, r => r.SchemaName!, MetadataJson.SerializeRelationship);
            foreach (var relationship in store.GetManyToManyDefinitions())
                Hold("many-to-many", relationship, r => r.SchemaName!, MetadataJson.SerializeRelationship);
            foreach (var choiceSet in store.GetAllChoiceSets())
                Hold("choice set", choiceSet, c => c.Name!, MetadataJson.SerializeChoiceSet);
        }

        /// <summary>The names of the held objects whose model JSON, serialized again, is not the JSON they were held with.</summary>
        public IEnumerable<string> Changed() =>
            held.Where(h => h.Value.Serialize(h.Key) != h.Value.Json).Select(h => h.Value.Name);

        private void Hold<T>(string kind, T item, Func<T, string> name, Func<T, string> serialize) where T : class
        {
            if (held.ContainsKey(item)) return;
            held[item] = ($"{kind} {name(item)}", o => serialize((T)o), serialize(item));
        }
    }

    /// <summary>
    /// The members of <paramref name="type"/> that name a type of an SDK namespace (<c>Microsoft.Xrm.Sdk*</c>, <c>Microsoft.Crm.Sdk*</c>),
    /// generic arguments and element types included, as <c>Type.Member: type</c>: its fields, properties, constructor and method
    /// parameters and return types, and those of its nested types (compiler-generated types skipped). A member, nested type or
    /// constructor parameter named in <paramref name="excluded"/> is not read, nor is a compiler-generated method named
    /// <c>&lt;X&gt;…</c> (a local function of <c>X</c>) when <c>X</c> is.
    /// </summary>
    private static List<string> NoSdkType(Type type, params string[] excluded)
    {
        bool Excluded(string name) => excluded.Contains(name)
                                      || (name.StartsWith('<') && name.IndexOf('>') is > 1 and var end && excluded.Contains(name[1..end]));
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
            foreach (var method in t.GetMethods(all).Where(m => !Excluded(m.Name)))
            {
                types.Add(($"{name}.{method.Name}", method.ReturnType));
                types.AddRange(method.GetParameters().Select(p => ($"{name}.{method.Name}({p.Name})", p.ParameterType)));
            }
            foreach (var nested in t.GetNestedTypes(all).Where(n => !excluded.Contains(n.Name))) Read(nested);
        }
        Read(type);
        return [.. types.Where(t => IsSdk(t.Type)).Select(t => $"{t.Member}: {t.Type}")];
    }

    /// <summary>
    /// <paramref name="text"/> (the rule of <c>SdkUsageTests</c>, copied) with every <c>//</c> (also <c>///</c>) and <c>/* */</c> comment and every string and character
    /// literal blanked out (line breaks kept). A <c>//</c> inside a literal is not a comment.
    /// </summary>
    private static string WithoutComments(string text)
    {
        var result = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
            }
            else if (c == '/' && next == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? text.Length : end + 2;
                Blank(result, text, i, end);
                i = end;
            }
            else if (c == '"')
            {
                var start = i;
                var quotes = 0;
                while (i + quotes < text.Length && text[i + quotes] == '"') quotes++;
                if (quotes >= 3)
                {
                    // Raw string literal: ends at the same number of quotes.
                    var end = text.IndexOf(new string('"', quotes), i + quotes, StringComparison.Ordinal);
                    i = end < 0 ? text.Length : end + quotes;
                }
                else
                {
                    var verbatim = false;
                    for (var k = i - 1; k >= 0 && text[k] is '$' or '@'; k--) verbatim |= text[k] == '@';
                    i++;
                    while (i < text.Length)
                    {
                        if (verbatim && text[i] == '"' && i + 1 < text.Length && text[i + 1] == '"') { i += 2; continue; }
                        if (!verbatim && text[i] == '\\') { i += 2; continue; }
                        if (text[i] == '"' || !verbatim && text[i] == '\n') { i++; break; }
                        i++;
                    }
                    i = Math.Min(i, text.Length);
                }
                Blank(result, text, start, i);
            }
            else if (c == '\'')
            {
                var start = i++;
                while (i < text.Length && text[i] != '\'' && text[i] != '\n') i += text[i] == '\\' ? 2 : 1;
                i = Math.Min(i + 1, text.Length);
                Blank(result, text, start, i);
            }
            else
            {
                result.Append(c);
                i++;
            }
        }
        return result.ToString();
    }

    /// <summary>Appends a space for <c>text[start..end]</c>, keeping its line breaks.</summary>
    private static void Blank(StringBuilder result, string text, int start, int end)
    {
        result.Append(' ');
        foreach (var ch in text.AsSpan(start, end - start)) if (ch == '\n') result.Append('\n');
    }

    /// <summary>True for a type of an SDK namespace (<c>Microsoft.Xrm.Sdk*</c>, <c>Microsoft.Crm.Sdk*</c>), its element type and generic arguments included.</summary>
    private static bool IsSdk(Type t) =>
        (t.Namespace is { } ns && (ns.StartsWith("Microsoft.Xrm.Sdk", StringComparison.Ordinal) || ns.StartsWith("Microsoft.Crm.Sdk", StringComparison.Ordinal)))
        || (t.HasElementType && IsSdk(t.GetElementType()!))
        || (t.IsGenericType && !t.IsGenericTypeDefinition && t.GetGenericArguments().Any(IsSdk));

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
