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
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Async;
using Xrmd.Security;
using Xrmd.Solution;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The probes of the solution import, written on the code before the import's row writes move onto the model (S.2g2a, Decision 6):
/// what an import answers and leaves in an organization on the Microsoft SDK (<c>import.txt</c>) and in one on the xrmverse SDK
/// (<c>import-sdk-free.txt</c>), and what the importer hands the core and the metadata store (<c>core-calls.txt</c>,
/// <c>store-calls.txt</c>); the OpenProject365 export, which is not public, has a file of its own (<c>import-openproject365.txt</c>).
/// Each probe writes its own files under <c>tests/fixtures/solution-transfer-golden/</c> (<see cref="CoreDump.AssertGolden"/>: written
/// once, never rewritten). Every test runs on organization databases of its own, dropped when the test ends.
/// </summary>
[Collection("xrmd")]
public sealed class SolutionImportProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "solution-transfer-golden";
    private const string Api = "/api/data/v9.2/";

    /// <summary>The probe's solutions.</summary>
    internal const string Unmanaged = "s2g2unmanaged", Managed = "s2g2managed", Plugin = "s2g2plugin";

    /// <summary>A fixed id: <c>d0d0d0d0-0000-4000-8000-000052c2{n:D4}</c>.</summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-000052c2{n:D4}"));

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    // ==== the solution files ========================================================================================================

    private static readonly DateTimeOffset EntryDate = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>A zip of <paramref name="entries"/> in ordinal order, stored (no compression), each with a fixed date.</summary>
    internal static byte[] Stored(IEnumerable<(string Name, byte[] Content)> entries)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in entries.OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
                entry.LastWriteTime = EntryDate;
                using var stream = entry.Open();
                stream.Write(content);
            }
        return output.ToArray();
    }

    /// <summary>The entries of <paramref name="file"/>, each passed through <paramref name="edit"/>, written again with <see cref="Stored"/>.</summary>
    internal static byte[] Rezip(byte[] file, Func<string, byte[], byte[]>? edit = null)
    {
        var entries = new List<(string Name, byte[] Content)>();
        using (var read = new ZipArchive(new MemoryStream(file), ZipArchiveMode.Read))
            foreach (var entry in read.Entries)
            {
                using var stream = entry.Open();
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                entries.Add((entry.FullName, edit is null ? copy.ToArray() : edit(entry.FullName, copy.ToArray())));
            }
        return Stored(entries);
    }

    private static string SourceDirectory(string name) => Path.Combine(System.AppContext.BaseDirectory, "fixtures", "solutions", "S2g2Probe", name);

    /// <summary>The files of the source folder <c>tests/fixtures/solutions/S2g2Probe/{name}</c>, by their path in the zip.</summary>
    private static IEnumerable<(string Name, byte[] Content)> Source(string name)
    {
        var root = SourceDirectory(name);
        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => (Path.GetRelativePath(root, path).Replace('\\', '/'), File.ReadAllBytes(path)));
    }

    /// <summary>
    /// The unmanaged <c>s2g2unmanaged</c> 1.0.0.0: every component kind of the probe (tables with money, rollup, calculated, formula,
    /// image, multi-choice and lookup columns, a column of <c>account</c>, 1:N and N:N relationships, a global choice, a role with
    /// privileges, a field security profile with a permission, a web resource, a chart and a view naming it, a site map and an app module,
    /// a classic workflow and an action, a custom API with a request parameter and a response property, an environment variable
    /// definition with a value, an entity map, a custom control).
    /// </summary>
    internal static byte[] UnmanagedFile() => Stored(Source(Unmanaged));

    /// <summary><c>s2g2unmanaged</c> 1.0.0.0 whose field security profile gives no permission: a re-import deletes the one it had.</summary>
    internal static byte[] UnmanagedWithoutFieldPermission() => Rezip(UnmanagedFile(), (name, bytes) => name != "customizations.xml" ? bytes
        : Encoding.UTF8.GetBytes(Regex.Replace(Encoding.UTF8.GetString(bytes), "<FieldPermissions>.*?</FieldPermissions>", "<FieldPermissions />",
            RegexOptions.Singleline)));

    /// <summary>The managed <c>s2g2plugin</c> 1.0.0.0: a table, the assemblies <c>Xrmd.TestPlugins</c> (a type, a step with an image) and
    /// <c>Xrmd.TestWorkflowActivities</c> (a custom workflow activity).</summary>
    internal static byte[] PluginFile() => Stored(Source(Plugin).Concat(
    [
        ("PluginAssemblies/XrmdTestPlugins-D0D0D0D0-0000-4000-8000-000052C20930/XrmdTestPlugins.dll", PluginTestHelper.TestPluginBytes),
        ("PluginAssemblies/XrmdTestWorkflowActivities-D0D0D0D0-0000-4000-8000-000052C20934/XrmdTestWorkflowActivities.dll", PluginTestHelper.TestWorkflowActivityBytes),
    ]));

    private const string ManagedTable = "new_s2g2mitem";

    /// <summary>
    /// The managed <c>s2g2managed</c> in <paramref name="version"/> (<see cref="ManagedTestSolution.Build"/>): 1.0.0.0 holds the table
    /// <c>new_s2g2mitem</c> (<c>new_name</c>, <c>new_s2g2code</c>, <c>new_s2g2legacy</c>), the global choice <c>new_s2g2mchoice</c>,
    /// a view, a role and a web resource; 2.0.0.0 renames <c>new_name</c>, drops <c>new_s2g2legacy</c> and the role, adds
    /// <c>new_s2g2extra</c> and an option.
    /// </summary>
    internal static byte[] ManagedFile(string version)
    {
        var v1 = version == "1.0.0.0";
        var spec = new ManagedSpec(Managed, version, true,
            [new TestTable(ManagedTable, "S2g2 managed item", v1
                ? [new TestColumn("new_name", "Name", PrimaryName: true), new TestColumn("new_s2g2code", "Code"), new TestColumn("new_s2g2legacy", "Legacy")]
                : [new TestColumn("new_name", "Title", PrimaryName: true), new TestColumn("new_s2g2code", "Code"), new TestColumn("new_s2g2extra", "Extra")])],
            OptionSets: [new TestOptionSet("new_s2g2mchoice", "S2g2 managed choice", v1 ? [(100010000, "One")] : [(100010000, "One"), (100010001, "Two")])],
            Views: [new TestView("s2g2 managed view", ManagedTable, ["new_name", "new_s2g2code"])],
            Roles: v1 ? [new TestRole("s2g2 managed role", [("prvReadnew_S2g2mitem", "Global")])] : [],
            WebResources: [new TestWebResource("new_/s2g2managed.js", "// s2g2 managed\n")]);
        return Rezip(ManagedTestSolution.Build(spec), (name, bytes) => name == "solution.xml" ? WithPublisher(bytes) : bytes);
    }

    /// <summary><c>solution.xml</c> with the publisher replaced by <c>testpublisherpb</c> (prefix <c>pb</c>).</summary>
    private static byte[] WithPublisher(byte[] solutionXml)
    {
        var (uniqueName, prefix, optionValuePrefix) = TestPublishers.All[0];
        var doc = XDocument.Parse(Encoding.UTF8.GetString(solutionXml).TrimStart('﻿'));
        var publisher = doc.Root!.Element("SolutionManifest")!.Element("Publisher")!;
        publisher.Element("UniqueName")!.Value = uniqueName;
        publisher.Element("LocalizedNames")!.Element("LocalizedName")!.SetAttributeValue("description", uniqueName);
        publisher.Element("CustomizationPrefix")!.Value = prefix;
        publisher.Element("CustomizationOptionValuePrefix")!.Value = I(optionValuePrefix);
        return Encoding.UTF8.GetBytes(doc.ToString(SaveOptions.DisableFormatting));
    }

    internal static byte[] RealExport(string file) => File.ReadAllBytes(Path.Combine(System.AppContext.BaseDirectory, "fixtures", "solutions", "RealExports", file));

    /// <summary>The files the probes import, each with the name the golden gives it.</summary>
    internal static readonly Lazy<(string Name, byte[] File)[]> KnownFiles = new(() =>
    [
        ("s2g2unmanaged 1.0.0.0", UnmanagedFile()),
        ("s2g2unmanaged 1.0.0.0 without the field permission", UnmanagedWithoutFieldPermission()),
        ("s2g2plugin 1.0.0.0", PluginFile()),
        ("s2g2managed 1.0.0.0", ManagedFile("1.0.0.0")),
        ("s2g2managed 2.0.0.0", ManagedFile("2.0.0.0")),
        ("XrmverseFixture", Rezip(SolutionFixtureZip.Build())),
        ("XrmverseFixture with the RealExportShapes overlay", Rezip(SolutionFixtureZip.BuildWithRealShapes())),
        ("xrmCalcTest_1_0_0_4.zip", RealExport("xrmCalcTest_1_0_0_4.zip")),
        ("xrmdWfTest_1_0_0_2.zip", RealExport("xrmdWfTest_1_0_0_2.zip")),
    ]);

    private static byte[] FileNamed(string name) => KnownFiles.Value.Single(f => f.Name == name).File;

    private static string Digest(byte[] bytes) =>
        string.Create(CultureInfo.InvariantCulture, $"{bytes.Length} bytes, sha256 {Convert.ToHexString(SHA256.HashData(bytes))[..16]}");

    /// <summary>
    /// A file as the golden writes it: <c>{file name: N bytes, sha256 X}</c>; a file that holds an assembly built with the tests
    /// (<see cref="HoldsBuiltAssembly"/>), whose bytes change from one build to the next, as <c>{file name: built at test time}</c>.
    /// </summary>
    internal static string FileText(string name, byte[] file) => "{file " + name + ": " + (HoldsBuiltAssembly(file) ? "built at test time" : Digest(file)) + "}";

    /// <summary>The assemblies built with the tests (<c>Xrmd.TestPlugins</c>, <c>Xrmd.TestWorkflowActivities</c>), by their golden name.</summary>
    internal static readonly Lazy<(byte[] Bytes, string Name)[]> BuiltAssemblies = new(() =>
    [
        (PluginTestHelper.TestPluginBytes, "{content Xrmd.TestPlugins}"),
        (PluginTestHelper.TestWorkflowActivityBytes, "{content Xrmd.TestWorkflowActivities}"),
    ]);

    /// <summary>The golden name of <paramref name="bytes"/> when they are an assembly built with the tests; else null.</summary>
    internal static string? BuiltAssemblyName(byte[] bytes) =>
        BuiltAssemblies.Value.FirstOrDefault(a => a.Bytes.AsSpan().SequenceEqual(bytes)).Name;

    /// <summary>True when <paramref name="file"/> is a zip with an entry that is an assembly built with the tests.</summary>
    internal static bool HoldsBuiltAssembly(byte[] file)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(file), ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                using var stream = entry.Open();
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                if (BuiltAssemblyName(copy.ToArray()) is not null) return true;
            }
            return false;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary><paramref name="text"/> with each assembly built with the tests in base64 written by its name (also JSON-escaped).</summary>
    internal static string WithoutBuiltContent(string text)
    {
        foreach (var (base64, name) in KnownContents.Value)
            text = text.Replace(base64, name, StringComparison.Ordinal).Replace(base64.Replace("+", "\\u002B", StringComparison.Ordinal), name, StringComparison.Ordinal);
        return text;
    }

    /// <summary>The test assemblies in base64, written by their name.</summary>
    private static readonly Lazy<(string Base64, string Name)[]> KnownContents = new(() =>
        [.. BuiltAssemblies.Value.Select(a => (Convert.ToBase64String(a.Bytes), a.Name))]);

    /// <summary><paramref name="text"/> with each known file and assembly in base64 written by its name (also JSON-escaped).</summary>
    private static string Files(string text, IEnumerable<(string Name, byte[] File)> extra)
    {
        foreach (var (name, file) in KnownFiles.Value.Concat(extra))
        {
            var base64 = Convert.ToBase64String(file);
            text = text.Replace(base64, FileText(name, file), StringComparison.Ordinal)
                .Replace(base64.Replace("+", "\\u002B", StringComparison.Ordinal), FileText(name, file), StringComparison.Ordinal);
        }
        return WithoutBuiltContent(text);
    }

    // ==== ids by role and the normalisation =========================================================================================

    /// <summary>
    /// The ids of one organization's cases by role, and the normalisation of the golden text with the rules of
    /// <see cref="GuardKit.Normalize"/> and <see cref="WebApiComputeProbeTests.Normalize"/>: the base URL <c>{base}</c>, a later ISO or
    /// formatted date <c>{date}</c> (dates before <see cref="CoreDump.FixedDateYear"/> kept), etags, version numbers, a custom table's
    /// object type code <c>OTC={otc}</c>, the times and ticks of an import job's log, ids by role (<c>{role}</c>), the empty id
    /// <c>{empty}</c>, every other id <c>{idN}</c> in first-seen order.
    /// </summary>
    internal sealed class Names(XrmdFixture fx)
    {
        private readonly Dictionary<Guid, string> _roles = [];
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);

        public bool Knows(Guid id) => _roles.ContainsKey(id);

        /// <summary>Names <paramref name="id"/> <paramref name="role"/> (an id named once keeps its first name).</summary>
        public void Name(Guid id, string role)
        {
            if (id != Guid.Empty) _roles.TryAdd(id, role);
        }

        /// <summary>
        /// The role of <paramref name="id"/>: its name when named, else a new name from <paramref name="baseRole"/> (its ids by their
        /// roles, <see cref="Mask"/>; <c>#2</c>…).
        /// </summary>
        public string Role(Guid id, string baseRole)
        {
            if (id == Guid.Empty) return "{empty}";
            if (_roles.TryGetValue(id, out var role)) return "{" + role + "}";
            baseRole = Mask(baseRole);
            var n = _counts[baseRole] = _counts.GetValueOrDefault(baseRole) + 1;
            role = n == 1 ? baseRole : baseRole + " #" + I(n);
            while (_roles.ContainsValue(role)) role += "'";
            _roles[id] = role;
            return "{" + role + "}";
        }

        private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        private static readonly Regex IsoDate = new(@"\b(\d{4})-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?Z?");
        private static readonly Regex FormattedDate = new(@"\b\d{1,2}/\d{1,2}/(\d{4})( \d{1,2}:\d{2}(:\d{2})?( [AP]M)?)?");
        private static readonly Regex ETag = new(@"W/(\\u0022|\\""|"")\d+(\\u0022|\\""|"")");
        private static readonly Regex VersionNumber = new(@"""versionnumber"":\d+");
        private static readonly Regex CustomObjectTypeCode = new(@"OTC=\d{5,}");
        private static readonly Regex LogTime = new(@"(datetime="")\d{2}:\d{2}:\d{2}\.\d{2}("")");
        private static readonly Regex LogTicks = new(@"\b(start|stop|datetimeticks)=""\d+""");

        private static string Dates(string text)
        {
            text = IsoDate.Replace(text, m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) < CoreDump.FixedDateYear ? m.Value : "{date}");
            return FormattedDate.Replace(text, m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) < CoreDump.FixedDateYear ? m.Value : "{date}");
        }

        /// <summary><paramref name="text"/> with each named id by its role and every other id as <c>?</c>, dates as <c>{date}</c>: a stable key.</summary>
        public string Mask(string text) =>
            GuidPattern.Replace(Dates(text), m => _roles.TryGetValue(Guid.Parse(m.Value), out var n) ? "{" + n + "}" : Guid.Parse(m.Value) == Guid.Empty ? "{empty}" : "?");

        /// <summary>The golden text of <paramref name="text"/>.</summary>
        public string Normalize(string text)
        {
            text = text.Replace(fx.BaseUrl.TrimEnd('/'), "{base}", StringComparison.Ordinal);
            text = LogTicks.Replace(LogTime.Replace(text, "$1{time}$2"), "$1=\"{ticks}\"");
            text = Dates(text);
            text = ETag.Replace(text, "W/$1{etag}$2");
            text = VersionNumber.Replace(text, "\"versionnumber\":\"{version}\"");
            text = CustomObjectTypeCode.Replace(text, "OTC={otc}");
            var numbered = new Dictionary<Guid, string>();
            return GuidPattern.Replace(text, m =>
            {
                var id = Guid.Parse(m.Value);
                if (id == Guid.Empty) return "{empty}";
                if (_roles.TryGetValue(id, out var role)) return "{" + role + "}";
                if (!numbered.TryGetValue(id, out var n)) numbered[id] = n = "{id" + I(numbered.Count + 1) + "}";
                return n;
            });
        }
    }

    // ==== one organization ==========================================================================================================

    /// <summary>
    /// One organization of a test: its services, database, Web API client and ids by role; the fixed ids of the test's range; the
    /// rows an import writes, written or changed since the last dump.
    /// </summary>
    internal sealed class Org(XrmdFixture fx, IServiceProvider services, string connectionString, HttpClient client, int first, int last)
    {
        private int _next = first;

        public IServiceProvider Services { get; } = services;

        public string ConnectionString { get; } = connectionString;

        public HttpClient Client { get; } = client;

        public Names Names { get; } = new(fx);

        public IMetadataStore Store => Services.GetRequiredService<IMetadataStore>();

        public SecurityCache Cache => Services.GetRequiredService<SecurityCache>();

        public Guid Take(string role)
        {
            if (_next > last)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Fixed id {_next} is past the end of the test's range ({last})."));
            var id = Fixed(_next++);
            Names.Name(id, role);
            return id;
        }

        /// <summary>
        /// Readies the organization: the message catalog and the test publishers; names the administrator, its business unit, the
        /// organization, the standard solutions and the test publishers, and the ids the probe's files carry.
        /// </summary>
        public async Task StartAsync()
        {
            await Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
            await TestPublishers.EnsureAsync(ConnectionString);
            var admin = await TestServices.CallerAsync(Services, fx.AdminObjectId);
            Names.Name(admin.UserId, "user");
            Names.Name(admin.BusinessUnitId, "businessunit");
            Names.Name((Guid)(await TestSql.ScalarAsync(ConnectionString, "SELECT organizationid FROM data.organization"))!, "organization");
            Names.Name(fx.AdminObjectId, "useraad");
            Names.Name(SystemSeed.DefaultSolutionId, "solution Default");
            Names.Name(SystemSeed.ActiveSolutionId, "solution Active");
            var tenant = Services.GetRequiredService<IConfiguration>()["Auth:TenantId"];
            if (Guid.TryParse(tenant, out var tenantId)) Names.Name(tenantId, "tenant");
            foreach (var r in await TestSql.RowsAsync(ConnectionString, "SELECT publisherid, uniquename FROM data.publisher"))
                Names.Name((Guid)r[0]!, "publisher " + (string)r[1]!);
            foreach (var (n, role) in FileIds) Names.Name(Fixed(n), role);
        }

        /// <summary>A user with a role of its own holding <paramref name="privileges"/>, made in SQL with fixed ids; returns its object id.</summary>
        public async Task<Guid> UserAsync(CoreScenarioKit kit, string name, IEnumerable<(string, DepthMask)> privileges)
        {
            var id = Take(name);
            var oid = Take(name + " object id");
            await WebApiRelationProbeTests.UserAsync(kit, id, oid, name);
            var roleId = Take(name + " role");
            await WebApiRelationProbeTests.RoleAsync(kit, roleId, name + " role", [.. privileges]);
            await SecurityTestHelper.AssignRoleAsync(ConnectionString, Cache, id, roleId, false);
            return oid;
        }

        /// <summary>Runs the queued jobs with an <see cref="AsyncOperationWorker"/> of the organization's host; returns how many ran.</summary>
        public async Task<int> RunJobsAsync()
        {
            var worker = new AsyncOperationWorker(Services, Services.GetRequiredService<AsyncOperationQueue>(), Options.Create(new PipelineOptions()));
            var ran = 0;
            // A job's commit queues the rollup jobs of what it imported off the call path: wait for them before each claim.
            await WhenRollupJobsQueuedAsync(Store);
            while (ran < 10 && await worker.RunOnceAsync(default))
            {
                ran++;
                await WhenRollupJobsQueuedAsync(Store);
            }
            Cache.Invalidate();
            return ran;
        }

        // ---- the rows ----

        private readonly Dictionary<string, HashSet<object>> _baseline = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> _columns = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _last = new(StringComparer.Ordinal);
        private readonly HashSet<int> _payloadTypes = [];
        private long _stamp;

        /// <summary>Notes the rows already there (the seed's): the dumps write only the rows written or changed since.</summary>
        public async Task<string> NoteAsync()
        {
            var text = new StringBuilder("  before the cases:\n");
            foreach (var table in RowTables)
            {
                var columns = (await TestSql.RowsAsync(ConnectionString,
                        $"SELECT column_name FROM information_schema.columns WHERE table_schema = 'data' AND table_name = '{table}'"))
                    .Select(r => ((string)r[0]!).ToLowerInvariant()).Where(c => !VolatileColumns.Contains(c)).Order(StringComparer.Ordinal).ToList();
                if (columns.Count == 0)
                {
                    text.Append("    data.").Append(table).Append(": no table\n");
                    continue;
                }
                _columns[table] = columns;
                var rows = (await TestSql.RowsAsync(ConnectionString, $"SELECT {string.Join(", ", KeyOf(table, columns))} FROM data.{table}"))
                    .Select(r => (object)KeyText(r)).ToHashSet();
                if (table is not ("solution" or "publisher")) _baseline[table] = rows;
                text.Append("    data.").Append(table).Append(": ").Append(I(rows.Count)).Append(" rows\n");
            }
            foreach (var meta in MetaTables)
                _stamp = Math.Max(_stamp, Convert.ToInt64(await TestSql.ScalarAsync(ConnectionString, $"SELECT COALESCE(MAX(version_stamp), 0) FROM meta.{meta.Table}"),
                    CultureInfo.InvariantCulture));
            _baseline["layer"] = (await TestSql.RowsAsync(ConnectionString, "SELECT component_type, object_id, solution_id FROM meta.component_layer"))
                .Select(r => (object)LayerKey(r[0], r[1], r[2])).ToHashSet();
            text.Append("    meta.component_layer: ").Append(I(_baseline["layer"].Count)).Append(" rows\n");
            return text.ToString();
        }

        private static string LayerKey(object? type, object? id, object? solution) => Cell(type) + "|" + Cell(id) + "|" + Cell(solution);

        /// <summary>
        /// The key of <paramref name="table"/>: its id column <c>{table}id</c>, or (an intersect table) every id column of
        /// <paramref name="columns"/>.
        /// </summary>
        private static List<string> KeyOf(string table, List<string> columns) =>
            columns.Contains(table + "id") ? [table + "id"]
            : table.EndsWith('s') && columns.Contains(table[..^1] + "id") ? [table[..^1] + "id"]
            : [.. columns.Where(c => c.EndsWith("id", StringComparison.Ordinal))];

        private static string KeyText(object?[] values) => string.Join("|", values.Select(Cell));

        /// <summary>
        /// The rows written or changed since the last dump, each block ordered by role: the stored definitions and kept XML of the
        /// metadata (<c>meta.entity</c>, <c>meta.attribute</c>, <c>meta.relationship</c>, <c>meta.optionset</c>, by
        /// <c>version_stamp</c>), the files of the custom controls, the rows of each row kind (<see cref="RowTables"/>, every column but
        /// the row version), and the layers (<c>meta.component_layer</c>: a payload by its digest, and the payload of the first layer
        /// of each component type in full). A row the last dump wrote that is gone is written <c>gone</c>.
        /// </summary>
        public async Task<string> RowsAsync()
        {
            // The Mass Calculate Rollup Field jobs of the imported rollups are queued after the commit, off the call path.
            await WhenRollupJobsQueuedAsync(Store);
            var text = new StringBuilder("  rows:\n");
            var any = false;
            void Block(string name, List<(string Key, string Line)> lines)
            {
                if (lines.Count == 0) return;
                any = true;
                text.Append("  ").Append(name).Append(":\n");
                foreach (var (_, line) in lines.OrderBy(l => Names.Mask(l.Line), StringComparer.Ordinal).ThenBy(l => l.Line, StringComparer.Ordinal))
                    text.Append(line).Append('\n');
            }
            Cache.Invalidate();

            // The metadata, by version stamp: new and changed definitions.
            var stamp = _stamp;
            foreach (var meta in MetaTables)
            {
                var lines = new List<(string, string)>();
                var rows = await TestSql.RowsAsync(ConnectionString,
                    $"SELECT metadata_id, {meta.Name}, definition, unmodelled_xml{(meta.Table == "relationship" ? ", associated_menu_xml" : "")}, version_stamp FROM meta.{meta.Table} WHERE version_stamp > {_stamp}");
                foreach (var r in rows.OrderBy(r => Cell(r[1]), StringComparer.Ordinal))
                {
                    stamp = Math.Max(stamp, Convert.ToInt64(r[^1], CultureInfo.InvariantCulture));
                    var label = meta.Table == "attribute" ? $"{r[1]}.{r[2]}" : (string)r[1]!;
                    var role = Names.Role((Guid)r[0]!, meta.Kind + " " + label);
                    var line = $"    {role}: {meta.Kind} {label}\n      definition {Definition(r[meta.Table == "attribute" ? 3 : 2])}\n      unmodelled_xml {Cell(r[meta.Table == "attribute" ? 4 : 3])}"
                               + (meta.Table == "relationship" ? $"\n      associated_menu_xml {Cell(r[4])}" : "");
                    if (Changed("meta." + meta.Table + "|" + Cell(r[0]), line)) lines.Add((role, line));
                }
                foreach (var gone in await GoneAsync("meta." + meta.Table, $"SELECT metadata_id FROM meta.{meta.Table}"))
                    lines.Add(gone);
                Block("meta." + meta.Table, lines);
            }
            _stamp = stamp;

            // The files of the custom controls, each control by its name.
            foreach (var r in await TestSql.RowsAsync(ConnectionString, "SELECT customcontrolid, name FROM data.customcontrol"))
                Names.Name((Guid)r[0]!, "custom control " + r[1]);
            {
                var lines = new List<(string, string)>();
                foreach (var r in await TestSql.RowsAsync(ConnectionString, "SELECT customcontrolid, path, content, sha256 FROM meta.customcontrol_file"))
                {
                    var line = $"    {Names.Role((Guid)r[0]!, "custom control")} {Cell(r[1])}: {Cell(r[2])}, sha256 {Cell(r[3])}";
                    if (Changed("meta.customcontrol_file|" + Cell(r[0]) + "|" + Cell(r[1]), line)) lines.Add((line, line));
                }
                Block("meta.customcontrol_file", lines);
            }

            // The rows of each row kind.
            var privileges = new Dictionary<Guid, string>();
            foreach (var r in await TestSql.RowsAsync(ConnectionString, "SELECT privilegeid, name FROM data.privilege")) privileges[(Guid)r[0]!] = (string)r[1]!;
            foreach (var r in await TestSql.RowsAsync(ConnectionString, "SELECT sdkmessageid, name FROM data.sdkmessage")) Names.Name((Guid)r[0]!, "message " + r[1]);
            foreach (var table in RowTables)
            {
                if (!_columns.TryGetValue(table, out var columns)) continue;
                var key = KeyOf(table, columns);
                var keyIndexes = key.Select(c => columns.IndexOf(c)).ToList();
                var rows = await TestSql.RowsAsync(ConnectionString, $"SELECT {string.Join(", ", columns)} FROM data.{table}");
                var baseline = _baseline.GetValueOrDefault(table);
                var pending = new List<(object Key, string KeyText, string Base, string Body)>();
                foreach (var r in rows)
                {
                    var rowKey = KeyText([.. keyIndexes.Select(i => r[i])]);
                    if (baseline is not null && baseline.Contains(rowKey)) continue;
                    var values = columns.Select((c, i) => (Column: c, Value: r[i])).Where(v => key.Count > 1 || v.Column != key[0]).ToList();
                    if (table == "roleprivileges" && values.FirstOrDefault(v => v.Column == "privilegeid").Value is Guid privilege
                        && privileges.TryGetValue(privilege, out var privilegeName))
                        Names.Name(privilege, "privilege " + privilegeName);
                    var body = string.Join(", ", values.Select(v => v.Column + " " + Value(table, v.Column, v.Value)));
                    pending.Add((key.Count == 1 ? r[keyIndexes[0]]! : rowKey, rowKey, table + " " + RoleBase(table, values), body));
                }
                var lines = new List<(string, string)>();
                foreach (var (id, keyText, baseRole, body) in pending.OrderBy(p => Names.Mask(p.Base + "|" + p.Body), StringComparer.Ordinal)
                             .ThenBy(p => p.Base + "|" + p.Body, StringComparer.Ordinal))
                {
                    var role = id is Guid g ? Names.Role(g, baseRole) : table;
                    var line = $"    {role}: {body}";
                    if (Changed("data." + table + "|" + keyText, line)) lines.Add((role, line));
                }
                foreach (var gone in await GoneAsync("data." + table, $"SELECT {string.Join(", ", key)} FROM data.{table}", KeyText)) lines.Add(gone);
                Block("data." + table, lines);
            }

            // The layers.
            {
                var lines = new List<(string, string)>();
                var rows = await TestSql.RowsAsync(ConnectionString, "SELECT component_type, object_id, solution_id, layer_order, payload FROM meta.component_layer");
                foreach (var r in rows.Where(r => !_baseline["layer"].Contains(LayerKey(r[0], r[1], r[2])))
                             .OrderBy(r => Names.Mask(Cell(r[0]) + "|" + Cell(r[1]) + "|" + Cell(r[2])), StringComparer.Ordinal)
                             .ThenBy(r => Cell(r[0]) + "|" + Cell(r[1]) + "|" + Cell(r[2]), StringComparer.Ordinal))
                {
                    var type = Convert.ToInt32(r[0], CultureInfo.InvariantCulture);
                    // An assembly built with the tests changes from one build to the next: the payload is measured with it by its name.
                    var payload = r[4] is string stored ? WithoutBuiltContent(stored) : null;
                    var line = $"    {Names.Role((Guid)r[1]!, "component of type " + I(type))} in {Names.Role((Guid)r[2]!, "solution")}: component_type {I(type)}, " +
                               $"layer_order {Cell(r[3])}, payload {(payload is null ? "none" : I(payload.Length) + " chars, sha256 " + Hash(Names.Mask(payload)))}";
                    if (!Changed("layer|" + LayerKey(r[0], r[1], r[2]), line)) continue;
                    if (payload is not null && _payloadTypes.Add(type)) line += "\n      payload " + payload;
                    lines.Add((line, line));
                }
                foreach (var gone in await GoneAsync("layer", "SELECT component_type, object_id, solution_id FROM meta.component_layer", r => LayerKey(r[0], r[1], r[2])))
                    lines.Add(gone);
                Block("meta.component_layer", lines);
            }
            if (!any) text.Append("  (no change)\n");
            return text.ToString();
        }

        /// <summary>A stored definition, each JSON string longer than 1024 characters (a kept formula, a kept XAML) as its length and digest.</summary>
        private string Definition(object? value) => value is not string json ? Cell(value)
            : Regex.Replace(json, "\"((?:[^\"\\\\]|\\\\.){1025,})\"", m => "\"{text of " + I(m.Groups[1].Length) + " chars, sha256 " + Hash(Names.Mask(m.Groups[1].Value)) + "}\"");

        private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

        private bool Changed(string key, string line)
        {
            if (_last.TryGetValue(key, out var previous) && previous == line) return false;
            _last[key] = line;
            return true;
        }

        /// <summary>The rows of <paramref name="prefix"/> the last dumps wrote that <paramref name="sql"/> no longer reads, each <c>gone</c>.</summary>
        private async Task<List<(string, string)>> GoneAsync(string prefix, string sql, Func<object?[], string>? keyOf = null)
        {
            var present = (await TestSql.RowsAsync(ConnectionString, sql)).Select(r => prefix + "|" + (keyOf is null ? Cell(r[0]) : keyOf(r))).ToHashSet(StringComparer.Ordinal);
            var lines = new List<(string, string)>();
            foreach (var key in _last.Keys.Where(k => k.StartsWith(prefix + "|", StringComparison.Ordinal) && !present.Contains(k)).ToList())
            {
                var first = _last[key].Split(':')[0];
                _last.Remove(key);
                lines.Add((first, first + ": gone"));
            }
            return lines;
        }

        /// <summary>What a row's role is made of: its name columns (and the roles of the rows it belongs to), never its own id.</summary>
        private static string RoleBase(string table, List<(string Column, object? Value)> values)
        {
            string V(string column) => values.FirstOrDefault(v => v.Column == column).Value is { } value ? Cell(value) : "";
            return table switch
            {
                "fieldpermission" => V("entityname") + "." + V("attributelogicalname"),
                "entitymap" => V("sourceentityname") + " to " + V("targetentityname"),
                "attributemap" => V("sourceattributename") + " to " + V("targetattributename"),
                "roleprivileges" => "of " + V("roleid") + " " + V("privilegeid"),
                "solutioncomponent" => V("componenttype") + " " + V("objectid") + " in " + V("solutionid"),
                "appmodulecomponent" => V("componenttype") + " " + V("objectid"),
                "appmoduleroles" => V("appmoduleid") + " " + V("roleid"),
                "sdkmessagefilter" => V("sdkmessageid") + " " + V("primaryobjecttypecode"),
                _ => new[] { "uniquename", "sitemapnameunique", "name", "typename", "schemaname", "solutionname" }.Select(V).FirstOrDefault(v => v.Length > 0) ?? "",
            };
        }

        /// <summary>A column value: <see cref="Cell"/>; an import job's log with its times; a job's data by its prefixes and file.</summary>
        private static string Value(string table, string column, object? value) => (table, column) switch
        {
            ("importjob", "data") => CoreDump.Quote(value as string ?? "null"),
            ("asyncoperation", "data") => JobData(value),
            _ => Cell(value),
        };
    }

    /// <summary>The roles of the ids the probe's files carry (the range 0900 to 0999, shared by the tests).</summary>
    private static readonly (int N, string Role)[] FileIds =
    [
        (900, "solution s2g2unmanaged (source)"), (901, "solution s2g2plugin (source)"), (909, "root column account.new_s2g2note"),
        (910, "role s2g2 role"), (911, "profile s2g2 profile"), (912, "field permission"), (913, "web resource new_/s2g2.js"), (914, "chart s2g2 chart"),
        (915, "view s2g2 view"), (916, "custom api new_s2g2api"), (917, "parameter Text"), (918, "property TextOut"), (919, "workflow s2g2 process"),
        (920, "workflow s2g2 action"), (930, "assembly Xrmd.TestPlugins"), (931, "plug-in type"), (932, "step s2g2 step"), (933, "step image s2g2 image"),
        (934, "assembly Xrmd.TestWorkflowActivities"), (935, "workflow activity type"),
    ];

    /// <summary>
    /// The row kinds the import writes (data tables), in the order the dumps read them: a row before the rows that name it, so that
    /// the links (role privileges, app module components and roles, solution components) come last, with the roles of what they link.
    /// </summary>
    private static readonly string[] RowTables =
    [
        "publisher", "solution", "importjob", "asyncoperation", "role", "fieldsecurityprofile", "fieldpermission",
        "webresource", "savedquery", "savedqueryvisualization", "systemform", "sitemap", "appmodule",
        "sdkmessage", "sdkmessagefilter", "workflow", "processtrigger", "customapi", "customapirequestparameter", "customapiresponseproperty",
        "environmentvariabledefinition", "environmentvariablevalue", "entitymap", "attributemap", "customcontrol", "pluginassembly", "plugintype",
        "sdkmessageprocessingstep", "sdkmessageprocessingstepimage", "roleprivileges", "appmodulecomponent", "appmoduleroles", "solutioncomponent",
    ];

    /// <summary>The columns no dump writes: the row version, which every write changes.</summary>
    private static readonly HashSet<string> VolatileColumns = new(StringComparer.Ordinal) { "versionnumber", "executiontimespan", "hostid" };

    private static readonly (string Table, string Name, string Kind)[] MetaTables =
    [
        ("entity", "logical_name", "table"), ("attribute", "entity_logical_name, logical_name", "column"), ("relationship", "schema_name", "relationship"),
        ("optionset", "name", "choice"),
    ];

    /// <summary>A cell: <c>null</c>, a quoted string (a long base64 text as its length and digest), an id, a date, a number, bytes.</summary>
    internal static string Cell(object? value) => value switch
    {
        null or DBNull => "null",
        string s when KnownContents.Value.FirstOrDefault(c => c.Base64 == s).Name is { } built => built,
        string s when s.Length > 4096 && !s.Contains('<') && !s.Contains(' ') && !s.Contains('\n') => "base64 of " + I(s.Length) + " chars, sha256 " +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16],
        string s => CoreDump.Quote(s),
        Guid g => g.ToString("D"),
        bool b => b ? "true" : "false",
        DateTime d => d.Year < CoreDump.FixedDateYear ? d.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) : "{date}",
        DateTimeOffset d => d.Year < CoreDump.FixedDateYear ? d.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) : "{date}",
        decimal m => (m / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture),
        double d => d.ToString("0.###", CultureInfo.InvariantCulture),
        float d => d.ToString("0.###", CultureInfo.InvariantCulture),
        byte[] bytes => Digest(bytes),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    private static readonly Regex DataPrefixes = new(@"^((?:[a-z]+:)*)(.*)$", RegexOptions.Singleline);

    /// <summary>The <c>data</c> of a job: its prefixes as they are, then a base64 file (named in the final text); any other text as it is.</summary>
    private static string JobData(object? value)
    {
        if (value is not string data) return Cell(value);
        var m = DataPrefixes.Match(data);
        return CoreDump.Quote(m.Groups[1].Value) + " + " + m.Groups[2].Value;
    }

    // ==== the cases =================================================================================================================

    /// <summary>
    /// One import over the Web API: the request (the file by name, length and SHA-256 in the final text; the options) and the answer,
    /// then the rows.
    /// </summary>
    private static async Task ImportAsync(Org org, WebApiComputeProbeTests.Dump dump, string label, string action, string file, Guid? jobId,
        (string Name, JsonNode? Value)[] options, (string Who, Guid ObjectId)? caller = null)
    {
        var body = new JsonObject { ["CustomizationFile"] = Convert.ToBase64String(FileNamed(file)) };
        if (jobId is { } id) body["ImportJobId"] = id.ToString("D");
        foreach (var (name, value) in options) body[name] = value?.DeepClone();
        await dump.CaseAsync(label, HttpMethod.Post, Api + action, body.ToJsonString(), "application/json", caller?.ObjectId, caller?.Who);
        org.Cache.Invalidate();
        dump.Text.Append(await org.RowsAsync());
    }

    private static async Task PostAsync(Org org, WebApiComputeProbeTests.Dump dump, string label, string action, JsonObject body)
    {
        await dump.CaseAsync(label, HttpMethod.Post, Api + action, body.ToJsonString(), "application/json");
        org.Cache.Invalidate();
        dump.Text.Append(await org.RowsAsync());
    }

    private void Timed(Stopwatch clock, string test) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{test}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));

    private static string GoldenText(Org org, StringBuilder text, params (string Name, byte[] File)[] extra) => org.Names.Normalize(Files(text.ToString(), extra));

    /// <summary>The privileges every member holds: the reads of the solution tables.</summary>
    private static (string, DepthMask)[] Reads =>
    [
        ("prvReadSolution", DepthMask.Global), ("prvReadPublisher", DepthMask.Global), ("prvReadImportJob", DepthMask.Global),
        ("prvReadAsyncOperation", DepthMask.Global),
    ];

    /// <summary>Compares (or writes) each file, then fails with the first failure: every file is written on the first run.</summary>
    private static void AssertGoldens(params (string Name, string Text)[] files)
    {
        var failures = new List<Exception>();
        foreach (var (name, text) in files)
        {
            try
            {
                CoreDump.AssertGolden(name, text, Golden);
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
        }
        if (failures.Count > 0) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failures[0]);
    }

    /// <summary>The golden text with each line longer than 400 characters as its first 200, its length and its digest.</summary>
    private static string Compact(string text) => string.Join('\n', text.Split('\n').Select(line => line.Length <= 400 ? line
        : line[..200] + " ... {" + I(line.Length) + " chars, sha256 " + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(line)))[..16] + "}"));

    /// <summary>Waits for the rollup job notifications the last commits queued (they run after the commit, off the call path).</summary>
    private static Task WhenRollupJobsQueuedAsync(IMetadataStore store) =>
        (store as Xrmd.Metadata.MetadataStore)?.RollupJobNotifications
        ?? throw new InvalidOperationException($"The metadata store is a {store.GetType().Name}, not a MetadataStore: its rollup job notifications cannot be waited for.");

    /// <summary>The privileges of <c>s2g2 importer</c>.</summary>
    private static IEnumerable<(string, DepthMask)> ImporterPrivileges(IMetadataStore store) =>
    [
        (PrivilegeNames.ImportCustomization, DepthMask.Global),
        .. new[] { FieldSecurityTables.Profile, FieldSecurityTables.Permission }.SelectMany(t => new[] { "prvCreate", "prvWrite" }
            .Select(verb => (verb + store.GetTable(t)!.SchemaName, DepthMask.Global))),
        .. Reads,
    ];

    // ==== Imports_are_todays ========================================================================================================

    /// <summary>
    /// <c>import.txt</c>, an organization on the Microsoft SDK: <c>s2g2unmanaged</c> and <c>s2g2plugin</c> as <c>s2g2 reader</c>, as
    /// <c>s2g2 importer</c> and as the administrator, then <c>s2g2unmanaged</c> without its field permission; <c>XrmverseFixture</c>,
    /// refused after <c>s2g2plugin</c>; <c>s2g2managed</c> 1.0.0.0, <c>StageAndUpgrade</c> to 2.0.0.0, the uninstall (its
    /// job run), 1.0.0.0 again, 2.0.0.0 as a holding solution, <c>DeleteAndPromote</c>, an unmanaged change, 2.0.0.0 again with
    /// <c>OverwriteUnmanagedCustomizations</c>; <c>ImportSolutionAsync</c> of <c>s2g2unmanaged</c> (its job run). Then, in a second
    /// organization on the Microsoft SDK (the fixture carries the test plug-in assembly under an id of its own, which the first one
    /// already has under the probe's id): <c>XrmverseFixture</c>, then with the <c>RealExportShapes</c> overlay; <c>xrmCalcTest</c>;
    /// <c>xrmdWfTest</c> with <c>PublishWorkflows</c>. Each case followed by the rows.
    /// </summary>
    [Fact]
    public async Task Imports_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        using var client = kit.CreateClient();
        var org = new Org(fx, kit.Services, kit.ConnectionString, client, 0, 599);
        await org.StartAsync();
        var reader = ("s2g2 reader", await org.UserAsync(kit, "s2g2 reader", Reads));
        var importer = ("s2g2 importer", await org.UserAsync(kit, "s2g2 importer", ImporterPrivileges(kit.Store)));
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        dump.Section("before the cases");
        dump.Text.Append(await org.NoteAsync());
        dump.Text.Append(await org.RowsAsync());
        await Cases(org, dump, reader, importer, () => UnmanagedChangeAsync(kit));

        await using var second = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        using var secondClient = second.CreateClient();
        var fixtures = new Org(fx, second.Services, second.ConnectionString, secondClient, 600, 799);
        await fixtures.StartAsync();
        var fixtureDump = new WebApiComputeProbeTests.Dump(fx, secondClient);
        fixtureDump.Section("the fixture and the real exports, in a second organization: before the cases");
        fixtureDump.Text.Append(await fixtures.NoteAsync());
        fixtureDump.Text.Append(await fixtures.RowsAsync());
        await FixtureCases(fixtures, fixtureDump);
        CoreDump.AssertGolden("import.txt", GoldenText(org, dump.Text) + GoldenText(fixtures, fixtureDump.Text), Golden);
        Timed(clock, nameof(Imports_are_todays));
    }

    /// <summary>The cases of <see cref="Imports_are_todays"/>.</summary>
    private static async Task Cases(Org org, WebApiComputeProbeTests.Dump dump, (string Who, Guid ObjectId) reader, (string Who, Guid ObjectId) importer,
        Func<Task> unmanagedChange)
    {
        var n = 0;
        Guid Job() => org.Take("import job " + I(++n));
        foreach (var (solution, file) in new[] { (Unmanaged, "s2g2unmanaged 1.0.0.0"), (Plugin, "s2g2plugin 1.0.0.0") })
        {
            dump.Section(solution);
            foreach (var caller in new[] { reader, importer })
                await ImportAsync(org, dump, $"ImportSolution {file}, as {caller.Who}", "ImportSolution", file, Job(), [], caller);
            await ImportAsync(org, dump, $"ImportSolution {file}, as the administrator", "ImportSolution", file, Job(), []);
            if (solution == Unmanaged)
                await ImportAsync(org, dump, "ImportSolution s2g2unmanaged 1.0.0.0 without the field permission", "ImportSolution",
                    "s2g2unmanaged 1.0.0.0 without the field permission", Job(), []);
        }
        // The fixture carries the test plug-in assembly under an id of its own: here, after s2g2plugin, it is refused.
        await ImportAsync(org, dump, "ImportSolution XrmverseFixture, after s2g2plugin", "ImportSolution", "XrmverseFixture", Job(), []);

        dump.Section(Managed);
        await ImportAsync(org, dump, "ImportSolution s2g2managed 1.0.0.0", "ImportSolution", "s2g2managed 1.0.0.0", Job(), []);
        await ImportAsync(org, dump, "StageAndUpgrade s2g2managed 2.0.0.0", "StageAndUpgrade", "s2g2managed 2.0.0.0", Job(), []);
        await PostAsync(org, dump, "UninstallSolutionAsync s2g2managed (queued)", "UninstallSolutionAsync", new JsonObject { ["SolutionUniqueName"] = Managed });
        dump.Line("  jobs run: " + I(await org.RunJobsAsync()));
        dump.Text.Append(await org.RowsAsync());
        await ImportAsync(org, dump, "ImportSolution s2g2managed 1.0.0.0, again", "ImportSolution", "s2g2managed 1.0.0.0", Job(), []);
        await ImportAsync(org, dump, "ImportSolution s2g2managed 2.0.0.0 as a holding solution", "ImportSolution", "s2g2managed 2.0.0.0", Job(),
            [("HoldingSolution", true)]);
        await PostAsync(org, dump, "DeleteAndPromote s2g2managed", "DeleteAndPromote", new JsonObject { ["UniqueName"] = Managed });
        dump.Line("--- an unmanaged change: the label of new_s2g2mitem.new_s2g2code (UpdateAttribute as the administrator)");
        await unmanagedChange();
        org.Cache.Invalidate();
        dump.Text.Append(await org.RowsAsync());
        await ImportAsync(org, dump, "ImportSolution s2g2managed 2.0.0.0 with OverwriteUnmanagedCustomizations", "ImportSolution", "s2g2managed 2.0.0.0", Job(),
            [("OverwriteUnmanagedCustomizations", true)]);

        dump.Section("ImportSolutionAsync");
        await ImportAsync(org, dump, "ImportSolutionAsync s2g2unmanaged 1.0.0.0 (queued)", "ImportSolutionAsync", "s2g2unmanaged 1.0.0.0", Job(), []);
        dump.Line("  jobs run: " + I(await org.RunJobsAsync()));
        dump.Text.Append(await org.RowsAsync());
    }

    /// <summary>The cases of <see cref="Imports_are_todays"/> in its second organization: the fixture and the real exports.</summary>
    private static async Task FixtureCases(Org org, WebApiComputeProbeTests.Dump dump)
    {
        var n = 0;
        Guid Job() => org.Take("import job " + I(++n));
        dump.Section("the fixture and the real exports");
        await ImportAsync(org, dump, "ImportSolution XrmverseFixture", "ImportSolution", "XrmverseFixture", Job(), []);
        await ImportAsync(org, dump, "ImportSolution XrmverseFixture with the RealExportShapes overlay", "ImportSolution",
            "XrmverseFixture with the RealExportShapes overlay", Job(), []);
        await ImportAsync(org, dump, "ImportSolution xrmCalcTest_1_0_0_4.zip", "ImportSolution", "xrmCalcTest_1_0_0_4.zip", Job(), []);
        await ImportAsync(org, dump, "ImportSolution xrmdWfTest_1_0_0_2.zip with PublishWorkflows", "ImportSolution", "xrmdWfTest_1_0_0_2.zip", Job(),
            [("PublishWorkflows", true)]);
    }

    /// <summary>An unmanaged change of <c>s2g2managed</c>'s table: the label of <c>new_s2g2mitem.new_s2g2code</c>, as the administrator.</summary>
    private static Task UnmanagedChangeAsync(CoreScenarioKit kit) => kit.Admin.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.UpdateAttributeRequest
    {
        EntityName = ManagedTable, MergeLabels = false,
        Attribute = new StringAttributeMetadata { LogicalName = "new_s2g2code", DisplayName = new Microsoft.Xrm.Sdk.Label("Code (changed)", 1033) },
    });

    // ==== Imports_without_the_sdk_are_todays ========================================================================================

    /// <summary>
    /// <c>import-sdk-free.txt</c>, an organization on the xrmverse SDK (<c>Sdk:Mode</c> <c>none</c>): <c>s2g2unmanaged</c>,
    /// <c>XrmverseFixture</c>, <c>xrmCalcTest</c> and <c>s2g2plugin</c> as the administrator, each followed by the rows.
    /// </summary>
    [Fact]
    public async Task Imports_without_the_sdk_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var host = fx.WithOwnDatabase(b => b.UseSetting("Sdk:Mode", "none"));
        using var client = host.CreateClient();
        var org = new Org(fx, host.Services, host.Services.GetRequiredService<IConfiguration>().GetConnectionString("Org")!, client, 1000, 1499);
        await org.StartAsync();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        dump.Section("before the cases");
        dump.Text.Append(await org.NoteAsync());
        dump.Text.Append(await org.RowsAsync());
        var n = 0;
        Guid Job() => org.Take("import job " + I(++n));
        dump.Section("the imports");
        foreach (var file in new[] { "s2g2unmanaged 1.0.0.0", "XrmverseFixture", "xrmCalcTest_1_0_0_4.zip", "s2g2plugin 1.0.0.0" })
            await ImportAsync(org, dump, "ImportSolution " + file, "ImportSolution", file, Job(), []);
        CoreDump.AssertGolden("import-sdk-free.txt", GoldenText(org, dump.Text), Golden);
        Timed(clock, nameof(Imports_without_the_sdk_are_todays));
    }

    // ==== Import_calls_are_todays ===================================================================================================

    /// <summary>
    /// <c>core-calls.txt</c> and <c>store-calls.txt</c>, an organization on the Microsoft SDK: the import cases run through
    /// <see cref="SolutionImporter.ImportInOwnTransactionAsync"/> as the administrator, on an importer built on a scope of the host with a
    /// <see cref="CoreCallRecorder"/> and a <see cref="MetadataWriteRecorder"/>: each core call and image read, each write of the
    /// metadata store, then the answer (the import job, the solution and the warnings, or the fault). The cases: <c>s2g2unmanaged</c>
    /// (followed in <c>store-calls.txt</c> by the rows it wrote), again, then without its field permission; <c>s2g2plugin</c>;
    /// <c>XrmverseFixture</c>, refused after it; the <c>s2g2managed</c> cases; then the fixture and the real exports in a second
    /// organization.
    /// </summary>
    [Fact]
    public async Task Import_calls_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        using var client = kit.CreateClient();
        var org = new Org(fx, kit.Services, kit.ConnectionString, client, 1500, 1799);
        await org.StartAsync();
        var core = new StringBuilder();
        var stored = new StringBuilder();
        var n = 0;
        Task Case(string label, string file, bool overwrite = false, bool publish = false, bool holding = false) =>
            CaseIn(kit, org, label, file, overwrite, publish, holding);
        async Task CaseIn(CoreScenarioKit kit, Org org, string label, string file, bool overwrite, bool publish, bool holding)
        {
            var calls = new List<string>();
            var storeCalls = new List<string>();
            var jobId = org.Take("import job " + I(++n));
            string answer;
            await using (var scope = kit.Services.CreateAsyncScope())
            {
                var importer = ActivatorUtilities.CreateInstance<SolutionImporter>(scope.ServiceProvider,
                    MetadataWriteRecorder.Wrap(kit.Store, storeCalls), new CoreCallRecorder(scope.ServiceProvider.GetRequiredService<IPipelineCore>(), calls));
                try
                {
                    var result = await importer.ImportInOwnTransactionAsync(kit.Caller, FileNamed(file), new ImportOptions(jobId, overwrite, publish, holding), default);
                    answer = $"OK: import job {result.ImportJobId:D}, solution {org.Names.Role(result.SolutionId, "solution " + file.Split(' ')[0])}, warnings {I(result.Warnings.Count)}";
                }
                catch (Exception ex)
                {
                    answer = "fault: " + WebApiRecordProbeTests.FaultText(ex);
                }
            }
            await WhenRollupJobsQueuedAsync(kit.Store);
            org.Cache.Invalidate();
            var options = $"OverwriteUnmanagedCustomizations {overwrite}, PublishWorkflows {publish}, HoldingSolution {holding}".ToLowerInvariant();
            foreach (var (text, lines) in new[] { (core, calls), (stored, storeCalls) })
            {
                text.Append("--- ").Append(label).Append('\n').Append("> ").Append(FileText(file, FileNamed(file))).Append(", ").Append(options).Append('\n');
                foreach (var line in lines) text.Append(line).Append('\n');
                text.Append("< ").Append(answer).Append('\n');
            }
        }

        await org.NoteAsync();
        await org.RowsAsync();
        await Case("s2g2unmanaged 1.0.0.0", "s2g2unmanaged 1.0.0.0");
        // The rows of the recorded import, to compare with the import of the same file over the Web API (import.txt).
        stored.Append(await org.RowsAsync());
        await Case("s2g2unmanaged 1.0.0.0, again", "s2g2unmanaged 1.0.0.0");
        await Case("s2g2unmanaged 1.0.0.0 without the field permission", "s2g2unmanaged 1.0.0.0 without the field permission");
        await Case("s2g2plugin 1.0.0.0", "s2g2plugin 1.0.0.0");
        await Case("XrmverseFixture, after s2g2plugin", "XrmverseFixture");
        await Case("s2g2managed 1.0.0.0", "s2g2managed 1.0.0.0");
        await Case("s2g2managed 2.0.0.0 as a holding solution", "s2g2managed 2.0.0.0", holding: true);
        await kit.Admin.ExecuteAsync(new DeleteAndPromoteRequest { UniqueName = Managed });
        await UnmanagedChangeAsync(kit);
        org.Cache.Invalidate();
        foreach (var text in new[] { core, stored })
            text.Append("--- (arranged: DeleteAndPromote s2g2managed, then an unmanaged change of the label of new_s2g2mitem.new_s2g2code)\n");
        await Case("s2g2managed 2.0.0.0 with OverwriteUnmanagedCustomizations", "s2g2managed 2.0.0.0", overwrite: true);
        // One normalisation for both files: the ids get the same roles and numbers in each.
        var golden = GoldenText(org, new StringBuilder(core.ToString()).Append("\u0001").Append(stored)).Split('\u0001');

        // The fixture and the real exports, in a second organization (the fixture carries the test plug-in assembly under an id of its
        // own, which the first one already has under the probe's id).
        await using var second = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        using var secondClient = second.CreateClient();
        var fixtures = new Org(fx, second.Services, second.ConnectionString, secondClient, 1800, 1999);
        await fixtures.StartAsync();
        core.Clear();
        stored.Clear();
        foreach (var text in new[] { core, stored }) text.Append("==== the fixture and the real exports, in a second organization ====\n");
        await CaseIn(second, fixtures, "XrmverseFixture", "XrmverseFixture", false, false, false);
        await CaseIn(second, fixtures, "XrmverseFixture with the RealExportShapes overlay", "XrmverseFixture with the RealExportShapes overlay", false, false, false);
        await CaseIn(second, fixtures, "xrmCalcTest_1_0_0_4.zip", "xrmCalcTest_1_0_0_4.zip", false, false, false);
        await CaseIn(second, fixtures, "xrmdWfTest_1_0_0_2.zip with PublishWorkflows", "xrmdWfTest_1_0_0_2.zip", false, true, false);
        var secondGolden = GoldenText(fixtures, new StringBuilder(core.ToString()).Append("\u0001").Append(stored)).Split('\u0001');
        AssertGoldens(("core-calls.txt", golden[0] + secondGolden[0]), ("store-calls.txt", golden[1] + secondGolden[1]));
        Timed(clock, nameof(Import_calls_are_todays));
    }

    // ==== Imports_of_openproject365_are_todays ======================================================================================

    /// <summary>
    /// <c>import-openproject365.txt</c> (the export is not public: this test is skipped where it is missing): the import of
    /// <c>OpenProject365_1_0_1_1.zip</c> over the Web API in an organization on the Microsoft SDK, then the rows; the same import through
    /// <see cref="SolutionImporter.ImportInOwnTransactionAsync"/> on a recorded importer in a second organization (the core calls and the
    /// store calls); the import in an organization on the xrmverse SDK, then the rows. A line longer than 400 characters is written
    /// as its start, its length and its digest (<see cref="Compact"/>), so that the file stays small.
    /// </summary>
    [OpenProject365Fact]
    public async Task Imports_of_openproject365_are_todays()
    {
        var clock = Stopwatch.StartNew();
        var file = ("OpenProject365_1_0_1_1.zip", RealExport("OpenProject365_1_0_1_1.zip"));
        var body = new JsonObject { ["CustomizationFile"] = Convert.ToBase64String(file.Item2) };
        var text = new StringBuilder();
        Org org;
        await using (var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true))
        {
            using var client = kit.CreateClient();
            org = new Org(fx, kit.Services, kit.ConnectionString, client, 800, 899);
            await org.StartAsync();
            var dump = new WebApiComputeProbeTests.Dump(fx, client);
            dump.Section("an organization on the Microsoft SDK");
            dump.Text.Append(await org.NoteAsync());
            dump.Text.Append(await org.RowsAsync());
            var job = org.Take("import job 1");
            body["ImportJobId"] = job.ToString("D");
            await PostAsync(org, dump, "ImportSolution OpenProject365_1_0_1_1.zip", "ImportSolution", body);
            text.Append(dump.Text);
        }
        await using (var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true))
        {
            var calls = new List<string>();
            var storeCalls = new List<string>();
            await using var scope = kit.Services.CreateAsyncScope();
            var importer = ActivatorUtilities.CreateInstance<SolutionImporter>(scope.ServiceProvider,
                MetadataWriteRecorder.Wrap(kit.Store, storeCalls), new CoreCallRecorder(scope.ServiceProvider.GetRequiredService<IPipelineCore>(), calls));
            string answer;
            try
            {
                var result = await importer.ImportInOwnTransactionAsync(kit.Caller, file.Item2, new ImportOptions(org.Take("import job 2"), false, false), default);
                answer = $"OK: import job {result.ImportJobId:D}, solution {org.Names.Role(result.SolutionId, "solution OpenProject365")}, warnings {I(result.Warnings.Count)}";
            }
            catch (Exception ex)
            {
                answer = "fault: " + WebApiRecordProbeTests.FaultText(ex);
            }
            org.Names.Name(kit.Caller.UserId, "user (second organization)");
            text.Append("==== the core calls (a second organization on the Microsoft SDK) ====\n");
            foreach (var line in calls) text.Append(line).Append('\n');
            text.Append("< ").Append(answer).Append('\n');
            text.Append("==== the store calls ====\n");
            foreach (var line in storeCalls) text.Append(line).Append('\n');
        }
        await using (var host = fx.WithOwnDatabase(b => b.UseSetting("Sdk:Mode", "none")))
        {
            using var client = host.CreateClient();
            var sdkFree = new Org(fx, host.Services, host.Services.GetRequiredService<IConfiguration>().GetConnectionString("Org")!, client, 0, -1);
            await sdkFree.StartAsync();
            var dump = new WebApiComputeProbeTests.Dump(fx, client);
            dump.Section("an organization on the xrmverse SDK");
            dump.Text.Append(await sdkFree.NoteAsync());
            body["ImportJobId"] = org.Take("import job 3").ToString("D");
            sdkFree.Names.Name(Fixed(802), "import job 3");
            await PostAsync(sdkFree, dump, "ImportSolution OpenProject365_1_0_1_1.zip", "ImportSolution", body);
            text.Append(sdkFree.Names.Normalize(Files(dump.Text.ToString(), [file])));
        }
        CoreDump.AssertGolden("import-openproject365.txt", Compact(GoldenText(org, text, file)), Golden);
        Timed(clock, nameof(Imports_of_openproject365_are_todays));
    }
}
