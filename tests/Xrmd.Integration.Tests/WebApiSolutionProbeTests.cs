using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Reflection;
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
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Async;
using Xrmd.Security;
using Xrmd.Solution;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c5c: the probes of the eight solution operations of <see cref="Xrmd.WebApi.ActionController"/> that still send an SDK request
/// (<c>POST ImportSolution</c>, <c>ImportSolutionAsync</c>, <c>ExportSolution</c>, <c>UninstallSolutionAsync</c>, <c>StageAndUpgrade</c>,
/// <c>StageAndUpgradeAsync</c>, <c>DeleteAndPromote</c>, <c>DeleteAndPromoteAsync</c>) and of the same messages through the organization
/// service's SDK member, written on the code before those routes send their requests through the organization service's model door;
/// the later work keeps them green with the goldens unchanged. Each probe writes, per case, the request (method, path, the headers that
/// matter) and the answer (status, the headers the route sets, the body; an exported file as its entries), then what the case reads
/// behind it (what the importer, the exporter or the promoter is handed; the probe's solutions, their <c>solutioncomponent</c> rows and
/// layers, the <c>importjob</c> and <c>asyncoperation</c> rows), to its own file under <c>tests/fixtures/webapi-solution-golden/</c>
/// (<see cref="CoreDump.AssertGolden"/>: written once, never rewritten). Every test that writes runs on an organization database of its
/// own (<see cref="CoreScenarioKit.StartAsync"/> with <c>ownDatabase</c>), dropped when the test ends: no shared component or solution
/// is touched. The probe's solutions are built by the test under the publisher <c>testpublisherpb</c>: the unmanaged
/// <c>f6c5cunmanaged</c> (the global choice <c>new_f6c5cchoice</c>) and the managed <c>f6c5cmanaged</c> in versions 1.0.0.0 and 2.0.0.0
/// (the global choice <c>new_f6c5cmchoice</c>).
/// </summary>
[Collection("xrmd")]
public sealed class WebApiSolutionProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "webapi-solution-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Ns = "Microsoft.Dynamics.CRM";
    private const string Json = "application/json";
    private const string Ieee754 = "application/json; IEEE754Compatible=true";

    /// <summary>The eight messages, in the order of the plan (the <c>DoorMessage</c> order of S.2f6c5c, Decision 6).</summary>
    internal static readonly string[] Messages =
    [
        "ImportSolution", "ImportSolutionAsync", "ExportSolution", "UninstallSolutionAsync", "StageAndUpgrade", "StageAndUpgradeAsync",
        "DeleteAndPromote", "DeleteAndPromoteAsync",
    ];

    /// <summary>The four messages that read a solution file (<see cref="SdkSolutionImporter.ReadRequest(OrganizationRequest)"/>).</summary>
    private static readonly string[] FileMessages = ["ImportSolution", "ImportSolutionAsync", "StageAndUpgrade", "StageAndUpgradeAsync"];

    /// <summary>The probe's solutions, their global choices, and a name no solution has.</summary>
    internal const string Unmanaged = "f6c5cunmanaged", Managed = "f6c5cmanaged", Plugin = "f6c5cplugin", Unknown = "f6c5cnosuch";

    internal const string Choice = "new_f6c5cchoice", ManagedChoice = "new_f6c5cmchoice";

    /// <summary>The publisher of the probe's solutions: <c>testpublisherpb</c> (prefix <c>pb</c>).</summary>
    private static (string UniqueName, string Prefix, int OptionValuePrefix) Publisher => TestPublishers.All[0];

    /// <summary>One byte (base64 <c>AQ==</c>): a file the read takes and the import cannot open.</summary>
    private const string OneByte = "AQ==";

    // ==== ids =======================================================================================================================

    /// <summary>
    /// A fixed id: <c>d0d0d0d0-0000-4000-8000-000f6c5c{n:D4}</c> (answers and rows 0 to 999, reads 1000 to 1499, faults 1500 to 2999).
    /// </summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-000f6c5c{n:D4}"));

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    // ==== the solution files ========================================================================================================

    /// <summary>The unmanaged <c>f6c5cunmanaged</c> 1.0.0.0: the global choice <see cref="Choice"/> with two options.</summary>
    internal static byte[] UnmanagedFile() =>
        File(new ManagedSpec(Unmanaged, "1.0.0.0", false, [], OptionSets: [new TestOptionSet(Choice, "F6c5c choice", [(100010000, "One"), (100010001, "Two")])]));

    /// <summary>The managed <c>f6c5cmanaged</c> in <paramref name="version"/>: the global choice <see cref="ManagedChoice"/> (2.0.0.0 adds an option).</summary>
    internal static byte[] ManagedFile(string version) =>
        File(new ManagedSpec(Managed, version, true, [], OptionSets:
        [
            new TestOptionSet(ManagedChoice, "F6c5c managed choice",
                version == "1.0.0.0" ? [(100010000, "One")] : [(100010000, "One"), (100010001, "Two")]),
        ]));

    /// <summary>The managed <c>f6c5cplugin</c> 1.0.0.0: a table and a step of an SDK plug-in, with its assembly.</summary>
    internal static byte[] PluginFile() =>
        File(new ManagedSpec(Plugin, "1.0.0.0", true, [new TestTable("pb_f6c5citem", "F6c5c item", [new TestColumn("pb_name", "Name", PrimaryName: true)])],
            Steps: [new TestStep("pb_f6c5citem", "Update", ManagedTestSolution.StepPlugin, 40)]));

    /// <summary>
    /// The file of <paramref name="spec"/> as <see cref="ManagedTestSolution.Build"/> writes it, under <see cref="Publisher"/>, its entries
    /// stored (no compression) with a fixed date, so that the same spec gives the same bytes on every run.
    /// </summary>
    private static byte[] File(ManagedSpec spec)
    {
        var entries = new List<(string Name, byte[] Content)>();
        using (var built = new ZipArchive(new MemoryStream(ManagedTestSolution.Build(spec)), ZipArchiveMode.Read))
            foreach (var entry in built.Entries.OrderBy(e => e.FullName, StringComparer.Ordinal))
            {
                using var stream = entry.Open();
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                entries.Add((entry.FullName, entry.FullName == "solution.xml" ? WithPublisher(copy.ToArray()) : copy.ToArray()));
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

    /// <summary><c>solution.xml</c> with the publisher of the file replaced by <see cref="Publisher"/>.</summary>
    private static byte[] WithPublisher(byte[] solutionXml)
    {
        var doc = XDocument.Parse(Encoding.UTF8.GetString(solutionXml).TrimStart('﻿'));
        var publisher = doc.Root!.Element("SolutionManifest")!.Element("Publisher")!;
        publisher.Element("UniqueName")!.Value = Publisher.UniqueName;
        publisher.Element("LocalizedNames")!.Element("LocalizedName")!.SetAttributeValue("description", Publisher.UniqueName);
        publisher.Element("CustomizationPrefix")!.Value = Publisher.Prefix;
        publisher.Element("CustomizationOptionValuePrefix")!.Value = I(Publisher.OptionValuePrefix);
        return Encoding.UTF8.GetBytes(doc.ToString(SaveOptions.DisableFormatting));
    }

    /// <summary>The probe's files by their base64, for the golden text (<see cref="Normalize"/>).</summary>
    private static readonly Lazy<(string Base64, string Name)[]> KnownFiles = new(() =>
    [
        (Convert.ToBase64String(UnmanagedFile()), "{file f6c5cunmanaged 1.0.0.0}"),
        (Convert.ToBase64String(ManagedFile("1.0.0.0")), "{file f6c5cmanaged 1.0.0.0}"),
        (Convert.ToBase64String(ManagedFile("2.0.0.0")), "{file f6c5cmanaged 2.0.0.0}"),
        (Convert.ToBase64String(PluginFile()), "{file f6c5cplugin 1.0.0.0}"),
    ]);

    private static string B64(byte[] file) => Convert.ToBase64String(file);

    /// <summary>
    /// <paramref name="text"/> with each of the probe's files in base64 written by its name (also as a JSON string writes it, a <c>+</c>
    /// escaped <c>\u002B</c>).
    /// </summary>
    private static string Files(string text)
    {
        foreach (var (base64, name) in KnownFiles.Value)
            text = text.Replace(base64, name, StringComparison.Ordinal).Replace(base64.Replace("+", "\\u002B", StringComparison.Ordinal), name, StringComparison.Ordinal);
        return text;
    }

    /// <summary>A file as its length and SHA-256 (the first 16 hex digits).</summary>
    private static string Digest(byte[] file) =>
        string.Create(CultureInfo.InvariantCulture, $"{file.Length} bytes, sha256 {Convert.ToHexString(SHA256.HashData(file))[..16]}");

    /// <summary>
    /// A solution file as the golden writes it: each entry (ordinal order) with its length, and the text of an XML entry (an entry that is
    /// not XML as its digest). Not a zip: its digest.
    /// </summary>
    internal static string FileText(byte[] file)
    {
        var text = new StringBuilder();
        try
        {
            using var zip = new ZipArchive(new MemoryStream(file), ZipArchiveMode.Read);
            foreach (var entry in zip.Entries.OrderBy(e => e.FullName, StringComparer.Ordinal))
            {
                using var stream = entry.Open();
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                var bytes = copy.ToArray();
                text.Append("    entry ").Append(entry.FullName).Append(": ");
                if (entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                    text.Append(I(bytes.Length)).Append(" bytes\n      ")
                        .Append(Encoding.UTF8.GetString(bytes).TrimStart('﻿').ReplaceLineEndings("\n").Replace("\n", "\n      ", StringComparison.Ordinal)).Append('\n');
                else text.Append(Digest(bytes)).Append('\n');
            }
        }
        catch (InvalidDataException)
        {
            text.Append("    not a zip: ").Append(Digest(file)).Append('\n');
        }
        return text.ToString();
    }

    // ==== what the importer, the exporter and the promoter are handed ===============================================================

    /// <summary>
    /// What the SDK edge reads of <paramref name="request"/> for <paramref name="action"/>, on one line: the file and the options
    /// <see cref="SdkSolutionImporter.ReadRequest(OrganizationRequest)"/> hands the importer or the promoter, the unique name
    /// <see cref="SdkSolutionExporter.ReadRequest(OrganizationRequest)"/> hands the exporter, the <c>SolutionUniqueName</c> the SDK edge reads
    /// for UninstallSolutionAsync (its inline read, written out here), the <c>UniqueName</c> the SDK edge's <c>PromoteName</c> reads for the
    /// two promote messages; or the fault.
    /// </summary>
    internal static string ReadsText(string action, OrganizationRequest request)
    {
        try
        {
            switch (action)
            {
                case "ImportSolution" or "ImportSolutionAsync" or "StageAndUpgrade" or "StageAndUpgradeAsync":
                    var (file, options) = SdkSolutionImporter.ReadRequest(request);
                    // Each field written by name, so that a field added to ImportOptions does not change the golden (S.2f6c5c).
                    return "file " + Digest(file) + "; ImportOptions ImportJobId " + (options.ImportJobId is { } jobId ? jobId.ToString("D") : "null")
                        + ", OverwriteUnmanagedCustomizations " + Bool(options.OverwriteUnmanagedCustomizations) + ", PublishWorkflows "
                        + Bool(options.PublishWorkflows) + ", HoldingSolution " + Bool(options.HoldingSolution) + ", Upgrade " + Bool(options.Upgrade);
                case "ExportSolution":
                    return "solution " + CoreDump.Quote(SdkSolutionExporter.ReadRequest(request));
                case "UninstallSolutionAsync":
                    // The SDK edge's inline read of the name (Sdk/OrganizationService.Sdk.cs), written out.
                    var name = request.Parameters.TryGetValue("SolutionUniqueName", out var uninstallName) && uninstallName is string { Length: > 0 } text
                        ? text
                        : throw Xrmd.Core.Errors.XrmdFaultException.InvalidArgument(
                            "Required parameter 'SolutionUniqueName' of request 'UninstallSolutionAsync' is missing.");
                    return "solution " + CoreDump.Quote(name);
                case "DeleteAndPromote" or "DeleteAndPromoteAsync":
                    return "solution " + CoreDump.Quote((string)Call(PromoteName, request)!);
                default:
                    throw new ArgumentException($"'{action}' is not one of the eight messages.", nameof(action));
            }
        }
        catch (Exception ex) when (ex is not ArgumentException { ParamName: "action" })
        {
            return FaultText(ex);
        }
    }

    /// <summary>
    /// The model twin of <see cref="ReadsText(string, OrganizationRequest)"/> (S.2f6c5c, Decision 4): what the model door reads of the model
    /// <paramref name="request"/> for <paramref name="action"/>, on the same line: the file and the options
    /// <see cref="SolutionImporter.ReadRequest(Xrmd.Model.Messages.Request)"/> hands the importer or the promoter, the unique name
    /// <see cref="SolutionExporter.ReadRequest(Xrmd.Model.Messages.Request)"/> hands the exporter, the <c>SolutionUniqueName</c> the door
    /// reads for UninstallSolutionAsync (its inline read, written out here), the <c>UniqueName</c> the door's <c>PromoteName</c> reads for
    /// the two promote messages; or the fault.
    /// </summary>
    internal static string ReadsText(string action, Xrmd.Model.Messages.Request request)
    {
        try
        {
            switch (action)
            {
                case "ImportSolution" or "ImportSolutionAsync" or "StageAndUpgrade" or "StageAndUpgradeAsync":
                    var (file, options) = SolutionImporter.ReadRequest(request);
                    return "file " + Digest(file) + "; ImportOptions ImportJobId " + (options.ImportJobId is { } jobId ? jobId.ToString("D") : "null")
                        + ", OverwriteUnmanagedCustomizations " + Bool(options.OverwriteUnmanagedCustomizations) + ", PublishWorkflows "
                        + Bool(options.PublishWorkflows) + ", HoldingSolution " + Bool(options.HoldingSolution) + ", Upgrade " + Bool(options.Upgrade);
                case "ExportSolution":
                    return "solution " + CoreDump.Quote(SolutionExporter.ReadRequest(request));
                case "UninstallSolutionAsync":
                    // The door's inline read of the name (OrganizationService.cs), written out.
                    var name = request.Parameters.TryGetValue("SolutionUniqueName", out var uninstallName) && uninstallName is string { Length: > 0 } text
                        ? text
                        : throw Xrmd.Core.Errors.XrmdFaultException.InvalidArgument(
                            "Required parameter 'SolutionUniqueName' of request 'UninstallSolutionAsync' is missing.");
                    return "solution " + CoreDump.Quote(name);
                case "DeleteAndPromote" or "DeleteAndPromoteAsync":
                    return "solution " + CoreDump.Quote((string)Call(ModelPromoteName, request)!);
                default:
                    throw new ArgumentException($"'{action}' is not one of the eight messages.", nameof(action));
            }
        }
        catch (Exception ex) when (ex is not ArgumentException { ParamName: "action" })
        {
            return FaultText(ex);
        }
    }

    /// <summary>The model door's <c>PromoteName(Request)</c> (private, called by reflection).</summary>
    private static readonly MethodInfo ModelPromoteName = typeof(OrganizationService).GetMethod("PromoteName", BindingFlags.NonPublic | BindingFlags.Static,
        [typeof(Xrmd.Model.Messages.Request)]) ?? throw new InvalidOperationException("OrganizationService.PromoteName(Request) not found");

    private static string Bool(bool value) => value ? "true" : "false";

    /// <summary>The SDK edge's <c>PromoteName(OrganizationRequest)</c> (private, called by reflection).</summary>
    private static readonly MethodInfo PromoteName = typeof(OrganizationServiceSdk).GetMethod("PromoteName",
        BindingFlags.NonPublic | BindingFlags.Static, [typeof(OrganizationRequest)])
        ?? throw new InvalidOperationException("OrganizationServiceSdk.PromoteName(OrganizationRequest) not found");

    private static object? Call(MethodInfo method, params object?[] arguments)
    {
        try
        {
            return method.Invoke(null, arguments);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    // ==== the kit and the world of a test ===========================================================================================

    /// <summary>The kit on an organization database of its own, with the test publishers made and the kit's ids named.</summary>
    internal static async Task<CoreScenarioKit> StartAsync(XrmdFixture fx)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await TestPublishers.EnsureAsync(kit.ConnectionString);
        kit.Name(NonMember, "non-member object id");
        var tenant = kit.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Auth:TenantId"];
        if (Guid.TryParse(tenant, out var tenantId)) kit.Name(tenantId, "tenant");
        kit.Name(Xrmd.Metadata.SystemSeed.DefaultSolutionId, "Default");
        kit.Name(Xrmd.Metadata.SystemSeed.ActiveSolutionId, "Active");
        foreach (var (uniqueName, _, _) in TestPublishers.All)
            if (await kit.ScalarAsync($"SELECT publisherid FROM data.publisher WHERE uniquename = '{uniqueName}'") is Guid id) kit.Name(id, uniqueName);
        return kit;
    }

    /// <summary>The privileges every member holds: the reads of the solution tables.</summary>
    internal static (string, DepthMask)[] ReadPrivileges =>
    [
        ("prvReadSolution", DepthMask.Global), ("prvReadPublisher", DepthMask.Global), ("prvReadImportJob", DepthMask.Global),
        ("prvReadAsyncOperation", DepthMask.Global),
    ];

    /// <summary>
    /// The fixed ids of one test, from <paramref name="first"/> to <paramref name="last"/> (a test that runs past the end of its range
    /// fails), each named by role when it is taken; the ids the cases make (solutions, components, jobs), named by role when first seen.
    /// </summary>
    internal sealed class World(CoreScenarioKit kit, int first, int last)
    {
        private int _next = first;

        /// <summary>The role of each id seen, and the number of ids seen per base role (a second id of a role is <c>role #2</c>).</summary>
        private readonly Dictionary<Guid, string> _roles = [];
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);

        /// <summary>The <c>asyncoperation</c> rows that were there before the cases (not the probe's).</summary>
        private HashSet<Guid> _before = [];

        public Guid Take(string role)
        {
            if (_next > last)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Fixed id {_next} is past the end of the test's range ({last})."));
            var id = Fixed(_next++);
            Name(id, role);
            return id;
        }

        private void Name(Guid id, string role)
        {
            _roles[id] = role;
            kit.Name(id, role);
        }

        /// <summary>The role of <paramref name="id"/>: its name when seen, else a new name from <paramref name="baseRole"/>.</summary>
        public string Role(Guid id, string baseRole)
        {
            if (_roles.TryGetValue(id, out var role)) return role;
            var n = _counts[baseRole] = _counts.GetValueOrDefault(baseRole) + 1;
            role = n == 1 ? baseRole : baseRole + " #" + I(n);
            Name(id, role);
            return role;
        }

        /// <summary>The <c>importjob</c> and <c>asyncoperation</c> rows as last written, by id.</summary>
        private readonly Dictionary<Guid, string> _seen = [];

        /// <summary>Adds <paramref name="line"/> to <paramref name="lines"/> when the row <paramref name="id"/> is new or changed since the last rows.</summary>
        private void Changed(List<string> lines, Guid id, string line)
        {
            if (_seen.TryGetValue(id, out var last) && last == line) return;
            _seen[id] = line;
            lines.Add(line);
        }

        private string RoleOf(object? value, string baseRole) => value is Guid g ? g == Guid.Empty ? "{empty}" : Role(g, baseRole) : "null";

        /// <summary>Notes the <c>asyncoperation</c> rows already there (the cases' rows are the others); returns their count.</summary>
        public async Task<int> NoteJobsAsync()
        {
            _before = [.. (await TestSql.RowsAsync(kit.ConnectionString, "SELECT asyncoperationid FROM data.asyncoperation")).Select(r => (Guid)r[0]!)];
            return _before.Count;
        }

        /// <summary>A user with a role of its own holding <paramref name="privileges"/>; returns its object id.</summary>
        public async Task<Guid> UserAsync(string name, params (string, DepthMask)[] privileges)
        {
            var id = Take(name);
            var oid = Take(name + " object id");
            await WebApiRelationProbeTests.UserAsync(kit, id, oid, name);
            var roleId = Take(name + " role");
            await WebApiRelationProbeTests.RoleAsync(kit, roleId, name + " role", privileges);
            await SecurityTestHelper.AssignRoleAsync(kit.ConnectionString, kit.Cache, id, roleId, false);
            return oid;
        }

        /// <summary>The callers of a test: the administrator, the three members and the non-member.</summary>
        public async Task<(string Who, Guid ObjectId)[]> CallersAsync(XrmdFixture fx) =>
        [
            ("the administrator", fx.AdminObjectId),
            ("f6c5c importer", await UserAsync("f6c5c importer", [(PrivilegeNames.ImportCustomization, DepthMask.Global), .. ReadPrivileges])),
            ("f6c5c exporter", await UserAsync("f6c5c exporter", [(PrivilegeNames.ExportCustomization, DepthMask.Global), .. ReadPrivileges])),
            ("f6c5c reader", await UserAsync("f6c5c reader", ReadPrivileges)),
            ("the non-member", NonMember),
        ];

        /// <summary>
        /// The probe's solutions (<c>f6c5c…</c>: version, managed, publisher, rank), their <c>solutioncomponent</c> rows (component by
        /// role, <c>componenttype</c>, <c>rootcomponentbehavior</c>), the layers of the probe's choices and of the probe's solutions (owner
        /// and component by role, <c>component_type</c>, order, a payload or none), the <c>importjob</c> rows and the <c>asyncoperation</c>
        /// rows the cases wrote (ids by role), each block ordered by role.
        /// </summary>
        public async Task<string> RowsAsync()
        {
            var cs = kit.ConnectionString;
            var solutions = new List<string>();
            var solutionIds = new List<Guid>();
            foreach (var r in await TestSql.RowsAsync(cs,
                         "SELECT s.solutionid, s.uniquename, s.version, s.ismanaged, p.uniquename, r.segment, r.sub FROM data.solution s " +
                         "LEFT JOIN data.publisher p ON p.publisherid = s.publisherid LEFT JOIN meta.solution_rank r ON r.solution_id = s.solutionid " +
                         "WHERE s.uniquename LIKE 'f6c5c%' ORDER BY s.uniquename"))
            {
                var id = (Guid)r[0]!;
                solutionIds.Add(id);
                var role = Role(id, "solution " + (string)r[1]!);
                solutions.Add($"    {role}: uniquename {Cell(r[1])}, version {Cell(r[2])}, ismanaged {Cell(r[3])}, publisher {Cell(r[4])}, rank {Cell(r[5])}/{Cell(r[6])}");
            }
            var choices = new List<Guid>();
            foreach (var r in await TestSql.RowsAsync(cs, "SELECT metadata_id, name FROM meta.optionset WHERE name LIKE 'new_f6c5c%' ORDER BY name"))
                if (r[0] is Guid g)
                {
                    choices.Add(g);
                    Role(g, "choice " + (string)r[1]!);
                }
            var inSolutions = InList(solutionIds);
            var components = new List<string>();
            foreach (var r in await TestSql.RowsAsync(cs,
                         $"SELECT solutionid, objectid, componenttype, rootcomponentbehavior FROM data.solutioncomponent WHERE solutionid IN ({inSolutions}) ORDER BY componenttype, objectid"))
                components.Add($"    {RoleOf(r[0], "another solution")}: {RoleOf(r[1], "component")}, componenttype {Cell(r[2])}, rootcomponentbehavior {Cell(r[3])}");
            var layers = new List<string>();
            foreach (var r in await TestSql.RowsAsync(cs,
                         $"SELECT object_id, solution_id, component_type, layer_order, payload FROM meta.component_layer WHERE solution_id IN ({inSolutions}) OR object_id IN ({InList(choices)})"))
                layers.Add($"    {RoleOf(r[0], "component")}: {RoleOf(r[1], "another solution")}, component_type {Cell(r[2])}, layer_order {Cell(r[3])}, {(r[4] is null or DBNull ? "no payload" : "a payload")}");
            var importJobs = new List<string>();
            foreach (var r in await TestSql.RowsAsync(cs, "SELECT importjobid, name, solutionname, solutionid, progress, startedon, completedon, data FROM data.importjob ORDER BY startedon, solutionname, name, importjobid"))
                Changed(importJobs, (Guid)r[0]!, $"    {RoleOf(r[0], "import job")}: name {Cell(r[1])}, solutionname {Cell(r[2])}, solutionid {RoleOf(r[3], "solution")}, progress {Cell(r[4])}, " +
                               $"startedon {Set(r[5])}, completedon {Set(r[6])}\n      data {Log(r[7])}");
            var jobs = new List<string>();
            foreach (var r in await TestSql.RowsAsync(cs,
                         "SELECT asyncoperationid, operationtype, name, messagename, statecode, statuscode, data, message, errorcode, ownerid, " +
                         "xrmverse_importjobid, completedon FROM data.asyncoperation ORDER BY createdon, operationtype, name, asyncoperationid"))
            {
                if (_before.Contains((Guid)r[0]!)) continue;
                Changed(jobs, (Guid)r[0]!, $"    {RoleOf(r[0], "job " + Cell(r[1]))}: name {Cell(r[2])}, messagename {Cell(r[3])}, statecode {Cell(r[4])}, statuscode {Cell(r[5])}, " +
                         $"owner {Cell(r[9])}, importjob {RoleOf(r[10], "import job")}, completedon {Set(r[11])}, errorcode {Cell(r[8])}\n      data {JobData(r[6])}\n      message {Cell(r[7])}");
            }
            static void Block(StringBuilder text, string name, List<string> lines)
            {
                lines.Sort(StringComparer.Ordinal);
                text.Append("  ").Append(name).Append(':').Append(lines.Count == 0 ? " none\n" : "\n");
                foreach (var line in lines) text.Append(line).Append('\n');
            }
            var text = new StringBuilder("  rows:\n");
            Block(text, "solutions", solutions);
            Block(text, "solutioncomponent", components);
            Block(text, "layers", layers);
            Block(text, "importjob (written or changed since the last rows)", importJobs);
            Block(text, "asyncoperation (written or changed since the last rows)", jobs);
            return text.ToString();
        }

        /// <summary>
        /// Runs the queued jobs with <see cref="AsyncOperationWorker.RunOnceAsync"/> (a worker of the kit's host), when the database held no
        /// job before the cases (<see cref="NoteJobsAsync"/>); returns how many ran.
        /// </summary>
        public async Task<string> RunJobsAsync()
        {
            if (_before.Count > 0) return "  jobs not run: the database held jobs before the cases\n";
            var worker = new AsyncOperationWorker(kit.Services, kit.Services.GetRequiredService<AsyncOperationQueue>(), Options.Create(new PipelineOptions()));
            var ran = 0;
            while (ran < 10 && await worker.RunOnceAsync(default)) ran++;
            kit.Cache.Invalidate();
            return "  jobs run: " + I(ran) + "\n";
        }

        /// <summary>
        /// Brings <c>f6c5cmanaged</c> to the state a case needs, as the administrator through the SDK member: 1.0.0.0 installed with no
        /// holding solution, or (<paramref name="holding"/>) 1.0.0.0 with the holding 2.0.0.0. Runs the queued jobs first; a holding
        /// solution left by a case is promoted, a solution in another version uninstalled (and the job run), then 1.0.0.0 imported, then
        /// the holding 2.0.0.0. Returns one line naming the steps it took; a step that fails throws.
        /// </summary>
        public async Task<string> EnsureAsync(bool holding)
        {
            var steps = new List<string>();
            var ran = await RunAsync();
            if (ran > 0) steps.Add("jobs run " + I(ran));
            var admin = kit.Admin;
            async Task<(string? Version, bool Holding)> StateAsync()
            {
                string? version = null;
                var upgrade = false;
                foreach (var r in await TestSql.RowsAsync(kit.ConnectionString,
                             $"SELECT uniquename, version FROM data.solution WHERE uniquename IN ('{Managed}', '{Managed}_Upgrade')"))
                    if ((string)r[0]! == Managed) version = (string?)r[1];
                    else upgrade = true;
                return (version, upgrade);
            }
            var state = await StateAsync();
            if (state.Holding && !(holding && state.Version == "1.0.0.0"))
            {
                await admin.ExecuteAsync(new DeleteAndPromoteRequest { UniqueName = Managed });
                steps.Add("promoted");
                state = await StateAsync();
            }
            if (state.Version is not null and not "1.0.0.0")
            {
                await admin.ExecuteAsync(new UninstallSolutionAsyncRequest { SolutionUniqueName = Managed });
                steps.Add("uninstalled (jobs run " + I(await RunAsync()) + ")");
                state = await StateAsync();
            }
            if (state.Version is null)
            {
                await admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = ManagedFile("1.0.0.0") });
                steps.Add("imported 1.0.0.0");
            }
            if (holding && !state.Holding)
            {
                await admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = ManagedFile("2.0.0.0"), HoldingSolution = true });
                steps.Add("imported 2.0.0.0 as a holding solution");
            }
            kit.Cache.Invalidate();
            state = await StateAsync();
            if (state.Version != "1.0.0.0" || state.Holding != holding)
                throw new InvalidOperationException($"f6c5cmanaged is {state.Version ?? "not installed"} (holding {state.Holding}) after the arrangement.");
            return "  arranged: " + Managed + " 1.0.0.0" + (holding ? " with the holding 2.0.0.0" : "") + " ("
                   + (steps.Count == 0 ? "already" : string.Join(", ", steps)) + ")\n";
        }

        /// <summary>Runs the queued jobs (when the database held none before the cases); returns how many ran.</summary>
        private async Task<int> RunAsync()
        {
            if (_before.Count > 0) throw new InvalidOperationException("The database held jobs before the cases: the arrangement cannot run jobs.");
            var worker = new AsyncOperationWorker(kit.Services, kit.Services.GetRequiredService<AsyncOperationQueue>(), Options.Create(new PipelineOptions()));
            var ran = 0;
            while (ran < 10 && await worker.RunOnceAsync(default)) ran++;
            kit.Cache.Invalidate();
            return ran;
        }
    }

    internal static string InList(IEnumerable<Guid> ids)
    {
        var list = ids.Select(i => "'" + i.ToString("D") + "'").ToList();
        return list.Count == 0 ? "NULL" : string.Join(", ", list);
    }

    internal static string Cell(object? value) => value switch
    {
        null or DBNull => "null",
        string s => CoreDump.Quote(s),
        Guid g => g.ToString("D"),
        bool b => b ? "true" : "false",
        DateTime => "{date}",
        double d => d.ToString("0.###", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    internal static string Set(object? value) => value is null or DBNull ? "null" : "set";

    private static readonly Regex LogTime = new(@"(datetime="")\d{2}:\d{2}:\d{2}\.\d{2}("")");
    private static readonly Regex LogTicks = new(@"\b(start|stop|datetimeticks)=""\d+""");
    private static readonly Regex LogDate = new(@"\b\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?Z?");
    private static readonly Regex LogDateUs = new(@"\b\d{1,2}/\d{1,2}/\d{4} \d{1,2}:\d{2}:\d{2}( [AP]M)?");

    /// <summary>The log of an <c>importjob</c>, its times, ticks and dates written <c>{time}</c>, <c>{ticks}</c> and <c>{date}</c>.</summary>
    internal static string Log(object? value) => value is string log
        ? CoreDump.Quote(LogDateUs.Replace(LogDate.Replace(LogTicks.Replace(LogTime.Replace(log, "$1{time}$2"), "$1=\"{ticks}\""), "{date}"), "{date}"))
        : Cell(value);

    private static readonly Regex DataPrefixes = new(@"^((?:[a-z]+:)*)(.*)$", RegexOptions.Singleline);

    /// <summary>
    /// The <c>data</c> of a job: its prefixes (<c>overwrite:</c>, <c>holding:</c>, <c>publishworkflows:</c>) as they are, then a base64
    /// file as its name (a probe's file) or its digest; any other text as it is.
    /// </summary>
    internal static string JobData(object? value)
    {
        if (value is not string data) return Cell(value);
        var m = DataPrefixes.Match(data);
        var rest = m.Groups[2].Value;
        if (rest.Length >= 4)
        {
            var known = KnownFiles.Value.FirstOrDefault(f => f.Base64 == rest).Name;
            if (known is not null) return CoreDump.Quote(m.Groups[1].Value) + " + " + known;
            try
            {
                var bytes = Convert.FromBase64String(rest);
                return CoreDump.Quote(m.Groups[1].Value) + " + base64 of " + Digest(bytes);
            }
            catch (FormatException)
            {
            }
        }
        return CoreDump.Quote(data);
    }

    private static Task StepsAsync(params Func<Task>[] steps) => WebApiRecordProbeTests.StepsAsync(steps);

    // ==== shared pieces =============================================================================================================

    private static readonly Regex ExportedFile = new(@"(""ExportSolutionFile"":"")([^""]{8,})("")");
    private static readonly Regex SdkFile = new(@"(ExportSolutionFile=Byte\[\]:)([A-Za-z0-9+/=]{8,})");

    /// <summary>
    /// The golden text: the normalisation of <see cref="WebApiComputeProbeTests.Normalize"/> (the base URL, dates, etags, versions, ids by
    /// role), each of the probe's files sent in base64 written by its name, and an exported file (whose zip bytes are not stable) written
    /// <c>{exported file}</c> (its entries follow the case when the case shows them).
    /// </summary>
    private string Normalize(CoreScenarioKit kit, string text)
    {
        text = Files(text);
        text = ExportedFile.Replace(text, "$1{exported file}$3");
        text = SdkFile.Replace(text, "$1{exported file}");
        return new WebApiComputeProbeTests(fx, output).Normalize(kit, text);
    }

    private void Timed(Stopwatch clock, string test) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{test}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));

    /// <summary>A JSON object of <paramref name="members"/> in their order, a name given twice kept twice (a body no serializer writes).</summary>
    private static string Raw(params (string Name, JsonNode? Value)[] members) =>
        "{" + string.Join(",", members.Select(m => JsonValue.Create(m.Name)!.ToJsonString() + ":" + (m.Value?.ToJsonString() ?? "null"))) + "}";

    /// <summary>
    /// One HTTP case (<see cref="WebApiComputeProbeTests.Dump.CaseAsync"/>); an exported file in the answer is followed by its entries
    /// (<see cref="FileText"/>).
    /// </summary>
    private static async Task<(HttpStatusCode Status, string Body)> PostAsync(WebApiComputeProbeTests.Dump dump, string label, string action, string? body,
        string contentType = Json, Guid? objectId = null, string? caller = null)
    {
        var result = await dump.CaseAsync(label, HttpMethod.Post, Api + action, body, body is null ? null : contentType, objectId, caller);
        if (result.Status == HttpStatusCode.OK && result.Body.Length > 0 && JsonNode.Parse(result.Body) is JsonObject answer
            && answer["ExportSolutionFile"] is JsonValue file && file.TryGetValue<string>(out var base64))
            dump.Text.Append("  exported file:\n").Append(FileText(Convert.FromBase64String(base64)));
        return result;
    }

    /// <summary>The outcome of an SDK call on one line (<see cref="WebApiUnboundProbeTests.SdkOutcomeAsync"/>); an exported file then its entries.</summary>
    private static async Task<string> OutcomeAsync(Func<Task<OrganizationResponse>> call)
    {
        OrganizationResponse? response = null;
        var line = await WebApiUnboundProbeTests.SdkOutcomeAsync(async () => response = await call());
        return response?.Results.TryGetValue("ExportSolutionFile", out var file) == true && file is byte[] bytes
            ? line + "\n  exported file:\n" + FileText(bytes).TrimEnd('\n')
            : line;
    }

    // ==== Reads_are_todays ==========================================================================================================

    /// <summary>One parameter of an operation: its valid value, a value of another JSON type, a first value for the "given twice" case.</summary>
    private sealed record Param(string Name, Func<JsonNode?> Valid, Func<JsonNode?> OtherType, Func<JsonNode?> First, string Annotation, bool InBase = true);

    /// <summary>
    /// The solution parameter bodies of Review Focus 1, each with its label; <paramref name="upload"/> gives each upload id a body
    /// carries (fixed values in <c>reads.txt</c>, an id of the faults range in <c>faults.txt</c>).
    /// </summary>
    private static IEnumerable<(string Label, JsonNode? Body)> SolutionParametersBodies(Func<Guid> upload) =>
    [
        ("{}", new JsonObject()),
        ("StageSolutionUploadId the empty guid", new JsonObject { ["StageSolutionUploadId"] = Guid.Empty.ToString("D") }),
        ("StageSolutionUploadId a guid", new JsonObject { ["StageSolutionUploadId"] = upload().ToString("D") }),
        ("StageSolutionUploadId null", new JsonObject { ["StageSolutionUploadId"] = null }),
        ("StageSolutionUploadId not a guid", new JsonObject { ["StageSolutionUploadId"] = "x" }),
        ("SolutionComponentOptions []", new JsonObject { ["SolutionComponentOptions"] = new JsonArray() }),
        ("SolutionComponentOptions [{}]", new JsonObject { ["SolutionComponentOptions"] = new JsonArray(new JsonObject()) }),
        ("SolutionComponentOptions 5", new JsonObject { ["SolutionComponentOptions"] = 5 }),
        ("SolutionComponentOptions null", new JsonObject { ["SolutionComponentOptions"] = null }),
        ("DeployMissingPackagesBeforeSolutionImport false", new JsonObject { ["DeployMissingPackagesBeforeSolutionImport"] = false }),
        ("DeployMissingPackagesBeforeSolutionImport true", new JsonObject { ["DeployMissingPackagesBeforeSolutionImport"] = true }),
        ("DeployMissingPackagesBeforeSolutionImport \"x\"", new JsonObject { ["DeployMissingPackagesBeforeSolutionImport"] = "x" }),
        ("PackageHistoryReference null", new JsonObject { ["PackageHistoryReference"] = null }),
        ("PackageHistoryReference {}", new JsonObject { ["PackageHistoryReference"] = new JsonObject() }),
        ("an unknown property", new JsonObject { ["Foo"] = 1 }),
        ("an @odata.type", new JsonObject { ["@odata.type"] = $"#{Ns}.SolutionParameters" }),
        ("every accepted property", new JsonObject
        {
            ["@odata.type"] = $"#{Ns}.SolutionParameters", ["StageSolutionUploadId"] = Guid.Empty.ToString("D"), ["SolutionComponentOptions"] = new JsonArray(),
            ["DeployMissingPackagesBeforeSolutionImport"] = false, ["PackageHistoryReference"] = null,
        }),
        ("a guid and options together", new JsonObject { ["SolutionComponentOptions"] = new JsonArray(new JsonObject()), ["StageSolutionUploadId"] = upload().ToString("D") }),
        ("an array", new JsonArray(new JsonObject())),
        ("5", 5),
    ];

    /// <summary>The <c>ComponentParameters</c> bodies of Review Focus 1, each with its label.</summary>
    private static IEnumerable<(string Label, JsonNode? Body)> ComponentParametersBodies() =>
    [
        ("[]", new JsonArray()),
        ("[{}]", new JsonArray(new JsonObject())),
        ("[{\"@odata.type\":\"Microsoft.Dynamics.CRM.connectionreference\"}]", new JsonArray(new JsonObject { ["@odata.type"] = $"{Ns}.connectionreference" })),
        ("[1]", new JsonArray(1)),
        ("{}", new JsonObject()),
    ];

    /// <summary>
    /// The bodies of Review Focus 1 for one file message: <c>CustomizationFile</c> missing, <c>null</c>, <c>""</c>, not base64, one byte, a
    /// real zip; each Boolean option <c>true</c>, <c>false</c>, <c>null</c>; the template options <c>""</c> and <c>"x"</c>;
    /// <c>LayerDesiredOrder</c> <c>{}</c> and <c>null</c>; the <c>ComponentParameters</c> and <c>SolutionParameters</c> bodies;
    /// <c>ImportJobId</c> empty and set; two refused options together, in both orders. <paramref name="job"/> and
    /// <paramref name="upload"/> give each import job id and upload id a body carries, one per call.
    /// </summary>
    private static IEnumerable<(string Label, string Body)> FileBodies(string action, bool upgrade, Func<Guid> job, Func<Guid> upload)
    {
        var real = B64(action.StartsWith("StageAndUpgrade", StringComparison.Ordinal) ? ManagedFile("2.0.0.0") : UnmanagedFile());
        string B(params (string, JsonNode?)[] more) => Raw([("CustomizationFile", OneByte), .. more]);
        yield return ("CustomizationFile missing", Raw());
        yield return ("CustomizationFile null", Raw(("CustomizationFile", null)));
        yield return ("CustomizationFile \"\"", Raw(("CustomizationFile", "")));
        yield return ("CustomizationFile not base64", Raw(("CustomizationFile", "@@")));
        yield return ("CustomizationFile one byte", B());
        yield return ("CustomizationFile a real zip", Raw(("CustomizationFile", real)));
        string[] flags = upgrade
            ? ["OverwriteUnmanagedCustomizations", "PublishWorkflows", "ConvertToManaged", "SkipProductUpdateDependencies", "SkipQueueRibbonJob", "AsyncRibbonProcessing"]
            : ["OverwriteUnmanagedCustomizations", "PublishWorkflows", "ConvertToManaged", "SkipProductUpdateDependencies", "HoldingSolution", "SkipQueueRibbonJob",
               "AsyncRibbonProcessing", "IsTemplateMode", "StageAndUpgrade", "SchemaUpdatesOnly"];
        foreach (var flag in flags)
            foreach (var value in new JsonNode?[] { true, false, null })
                yield return ($"{flag} {value?.ToJsonString() ?? "null"}", B((flag, value)));
        if (!upgrade)
            foreach (var template in new[] { "TemplateSuffix", "TemplateDisplayNamePrefix" })
                foreach (var value in new[] { "", "x" })
                    yield return ($"{template} \"{value}\"", B((template, value)));
        yield return ("LayerDesiredOrder {}", B(("LayerDesiredOrder", new JsonObject())));
        yield return ("LayerDesiredOrder null", B(("LayerDesiredOrder", null)));
        foreach (var (label, body) in ComponentParametersBodies()) yield return ("ComponentParameters " + label, B(("ComponentParameters", body)));
        foreach (var (label, body) in SolutionParametersBodies(upload)) yield return ("SolutionParameters " + label, B(("SolutionParameters", body)));
        yield return ("ImportJobId the empty guid", B(("ImportJobId", Guid.Empty.ToString("D"))));
        yield return ("ImportJobId set", B(("ImportJobId", job().ToString("D"))));
        yield return ("ConvertToManaged true, then ComponentParameters [{}]", B(("ConvertToManaged", true), ("ComponentParameters", new JsonArray(new JsonObject()))));
        yield return ("ComponentParameters [{}], then ConvertToManaged true", B(("ComponentParameters", new JsonArray(new JsonObject())), ("ConvertToManaged", true)));
        yield return ("SolutionParameters a guid, then LayerDesiredOrder {}", B(("SolutionParameters", new JsonObject { ["StageSolutionUploadId"] = upload().ToString("D") }),
            ("LayerDesiredOrder", new JsonObject())));
        yield return ("LayerDesiredOrder {}, then SolutionParameters a guid", B(("LayerDesiredOrder", new JsonObject()),
            ("SolutionParameters", new JsonObject { ["StageSolutionUploadId"] = upload().ToString("D") })));
        yield return ("CustomizationFile \"\" and ConvertToManaged true", Raw(("ConvertToManaged", true), ("CustomizationFile", "")));
        if (!upgrade)
        {
            yield return ("IsTemplateMode true, then TemplateSuffix \"x\"", B(("IsTemplateMode", true), ("TemplateSuffix", "x")));
            yield return ("TemplateSuffix \"x\", then IsTemplateMode true", B(("TemplateSuffix", "x"), ("IsTemplateMode", true)));
            yield return ("StageAndUpgrade true, then ConvertToManaged true", B(("StageAndUpgrade", true), ("ConvertToManaged", true)));
            yield return ("ConvertToManaged true, then StageAndUpgrade true", B(("ConvertToManaged", true), ("StageAndUpgrade", true)));
        }
    }

    private static readonly string[] ExportSettings =
    [
        "ExportAutoNumberingSettings", "ExportCalendarSettings", "ExportCustomizationSettings", "ExportEmailTrackingSettings", "ExportGeneralSettings",
        "ExportMarketingSettings", "ExportOutlookSynchronizationSettings", "ExportRelationshipRoles", "ExportIsvConfig", "ExportSales",
        "ExportExternalApplications",
    ];

    /// <summary>
    /// The ExportSolution bodies of Review Focus 1: each <c>Export*</c> setting <c>true</c>, <c>false</c>, <c>null</c>; <c>Managed</c>;
    /// <c>TargetVersion</c> <c>""</c> and <c>"9.2"</c>; <c>ExportComponentsParams</c> <c>{}</c> and <c>null</c>; <c>SolutionName</c> missing
    /// and <c>""</c>; two refused options together, in both orders.
    /// </summary>
    private static IEnumerable<(string Label, string Body)> ExportBodies(string solution)
    {
        string B(params (string, JsonNode?)[] more) => Raw([("SolutionName", solution), .. more]);
        yield return ("SolutionName set", B());
        yield return ("SolutionName missing", Raw());
        yield return ("SolutionName \"\"", Raw(("SolutionName", "")));
        yield return ("SolutionName null", Raw(("SolutionName", null)));
        foreach (var setting in ExportSettings.Prepend("Managed"))
            foreach (var value in new JsonNode?[] { true, false, null })
                yield return ($"{setting} {value?.ToJsonString() ?? "null"}", B((setting, value)));
        yield return ("TargetVersion \"\"", B(("TargetVersion", "")));
        yield return ("TargetVersion \"9.2\"", B(("TargetVersion", "9.2")));
        yield return ("ExportComponentsParams {}", B(("ExportComponentsParams", new JsonObject())));
        yield return ("ExportComponentsParams null", B(("ExportComponentsParams", null)));
        yield return ("Managed true, then TargetVersion \"9.2\"", B(("Managed", true), ("TargetVersion", "9.2")));
        yield return ("TargetVersion \"9.2\", then Managed true", B(("TargetVersion", "9.2"), ("Managed", true)));
        yield return ("ExportSales true, then ExportComponentsParams {}", B(("ExportSales", true), ("ExportComponentsParams", new JsonObject())));
        yield return ("ExportComponentsParams {}, then ExportSales true", B(("ExportComponentsParams", new JsonObject()), ("ExportSales", true)));
        yield return ("SolutionName missing and Managed true", Raw(("Managed", true)));
    }

    /// <summary>The bodies of the name messages: the name missing, <c>null</c>, <c>""</c>, set.</summary>
    private static IEnumerable<(string Label, string Body)> NameBodies(string parameter, string name) =>
    [
        (parameter + " missing", Raw()),
        (parameter + " null", Raw((parameter, null))),
        (parameter + " \"\"", Raw((parameter, ""))),
        (parameter + " set", Raw((parameter, name))),
    ];

    /// <summary>The bodies of Review Focus 1 for <paramref name="action"/>, with <paramref name="solution"/> as the name of an export or a promote.</summary>
    private static IEnumerable<(string Label, string Body)> ReadBodies(string action, string solution, Func<Guid> job, Func<Guid> upload) => action switch
    {
        "ImportSolution" or "ImportSolutionAsync" => FileBodies(action, upgrade: false, job, upload),
        "StageAndUpgrade" or "StageAndUpgradeAsync" => FileBodies(action, upgrade: true, job, upload),
        "ExportSolution" => ExportBodies(solution),
        "UninstallSolutionAsync" => NameBodies("SolutionUniqueName", solution),
        _ => NameBodies("UniqueName", solution),
    };

    /// <summary>
    /// <c>reads.txt</c> (no database): for each of the eight messages and each body of Review Focus 1, the request the Web API builds (or
    /// its fault) and what is read of it, with <c>IEEE754Compatible</c> off and on: captured as the SDK request of
    /// <c>ActionController.ToRequest</c> and what the SDK edge read of it, now the model request of
    /// <see cref="Xrmd.WebApi.ActionController.ToDoorRequest"/> and what the model door reads of it
    /// (<see cref="ReadsText(string, Xrmd.Model.Messages.Request)"/>; the SDK request builder removed, S.2f6c5c, Decision 7), the same
    /// lines; then, as SDK requests read by the SDK edge (<see cref="ReadsText(string, OrganizationRequest)"/>), a file over 95 MB
    /// and one of 95 MB, the typed <c>ImportSolutionRequest</c>, <c>ExportSolutionRequest</c> and <c>StageAndUpgradeRequest</c>, and the
    /// parameters of another CLR type.
    /// </summary>
    [Fact]
    public void Reads_are_todays()
    {
        var clock = Stopwatch.StartNew();
        var store = fx.App.Services.GetRequiredService<IMetadataStore>();
        var text = new StringBuilder();
        foreach (var action in Messages)
        {
            text.Append("==== ").Append(action).Append(" ====\n");
            foreach (var (label, body) in ReadBodies(action, Unknown, () => Fixed(1400), () => Fixed(1499)))
            {
                text.Append("--- ").Append(label).Append('\n').Append("> ").Append(body).Append('\n');
                foreach (var ieee in new[] { false, true })
                {
                    string line;
                    try
                    {
                        line = ReadsText(action, Xrmd.WebApi.ActionController.ToDoorRequest(action, (JsonObject)JsonNode.Parse(body)!, store, ieee));
                    }
                    catch (Exception ex)
                    {
                        line = "request: " + FaultText(Unwrap(ex));
                    }
                    text.Append(ieee ? "  IEEE754Compatible: " : "  ").Append(line).Append('\n');
                }
            }
        }

        text.Append("==== SDK requests ====\n");
        void Sdk(string label, string action, OrganizationRequest request) =>
            text.Append("--- ").Append(label).Append('\n').Append("  ").Append(ReadsText(action, request)).Append('\n');
        var over = new byte[SolutionImporter.MaxCustomizationFileBytes + 1];
        var max = new byte[SolutionImporter.MaxCustomizationFileBytes];
        foreach (var action in FileMessages)
        {
            Sdk($"{action}, a file over 95 MB", action, new OrganizationRequest(action) { ["CustomizationFile"] = over });
            Sdk($"{action}, a file of 95 MB", action, new OrganizationRequest(action) { ["CustomizationFile"] = max });
            Sdk($"{action}, CustomizationFile a string", action, new OrganizationRequest(action) { ["CustomizationFile"] = OneByte });
            Sdk($"{action}, CustomizationFile empty", action, new OrganizationRequest(action) { ["CustomizationFile"] = Array.Empty<byte>() });
            Sdk($"{action}, ImportJobId a string", action, new OrganizationRequest(action) { ["CustomizationFile"] = new byte[] { 1 }, ["ImportJobId"] = Fixed(1401).ToString("D") });
            foreach (var flag in new[] { "OverwriteUnmanagedCustomizations", "PublishWorkflows", "HoldingSolution", "ConvertToManaged", "IsTemplateMode" })
            {
                Sdk($"{action}, {flag} a string \"true\"", action, new OrganizationRequest(action) { ["CustomizationFile"] = new byte[] { 1 }, [flag] = "true" });
                Sdk($"{action}, {flag} an Int32 1", action, new OrganizationRequest(action) { ["CustomizationFile"] = new byte[] { 1 }, [flag] = 1 });
                Sdk($"{action}, {flag} true", action, new OrganizationRequest(action) { ["CustomizationFile"] = new byte[] { 1 }, [flag] = true });
            }
            foreach (var (label, value) in new (string, object?)[]
                     {
                         ("an empty EntityCollection", new EntityCollection()), ("an EntityCollection of one", new EntityCollection([new Entity("connectionreference")])),
                         ("a string", "x"), ("null", null),
                     })
                Sdk($"{action}, ComponentParameters {label}", action, new OrganizationRequest(action) { ["CustomizationFile"] = new byte[] { 1 }, ["ComponentParameters"] = value });
            foreach (var (label, value) in new (string, object?)[]
                     {
                         ("an empty SolutionParameters", new SolutionParameters()),
                         ("a SolutionParameters with an upload id", new SolutionParameters { StageSolutionUploadId = Fixed(1402) }),
                         ("a SolutionParameters with no option", new SolutionParameters { SolutionComponentOptions = [] }),
                         ("a SolutionParameters with an option", new SolutionParameters { SolutionComponentOptions = [new SolutionComponentOption()] }),
                         ("a SolutionParameters with DeployMissingPackagesBeforeSolutionImport", new SolutionParameters { DeployMissingPackagesBeforeSolutionImport = true }),
                         ("a string", "x"), ("an empty string", ""), ("an Int32 0", 0), ("null", null),
                     })
                Sdk($"{action}, SolutionParameters {label}", action, new OrganizationRequest(action) { ["CustomizationFile"] = new byte[] { 1 }, ["SolutionParameters"] = value });
            foreach (var (label, value) in new (string, object?)[] { ("a LayerDesiredOrder", new LayerDesiredOrder()), ("a string", "x"), ("null", null) })
                Sdk($"{action}, LayerDesiredOrder {label}", action, new OrganizationRequest(action) { ["CustomizationFile"] = new byte[] { 1 }, ["LayerDesiredOrder"] = value });
            foreach (var (label, value) in new (string, object?)[] { ("an Int32", 5), ("an empty string", "") })
                Sdk($"{action}, TemplateSuffix {label}", action, new OrganizationRequest(action) { ["CustomizationFile"] = new byte[] { 1 }, ["TemplateSuffix"] = value });
        }
        Sdk("ImportSolution, the typed ImportSolutionRequest", "ImportSolution", new ImportSolutionRequest
        {
            CustomizationFile = UnmanagedFile(), ImportJobId = Fixed(1403), OverwriteUnmanagedCustomizations = true, PublishWorkflows = true,
        });
        Sdk("ImportSolution, the typed ImportSolutionRequest with HoldingSolution", "ImportSolution", new ImportSolutionRequest
        {
            CustomizationFile = ManagedFile("2.0.0.0"), HoldingSolution = true, SkipProductUpdateDependencies = true,
        });
        Sdk("ImportSolutionAsync, the typed ImportSolutionAsyncRequest", "ImportSolutionAsync", new ImportSolutionAsyncRequest
        {
            CustomizationFile = UnmanagedFile(), ImportJobId = Fixed(1404),
        });
        Sdk("StageAndUpgrade, the typed StageAndUpgradeRequest", "StageAndUpgrade", new StageAndUpgradeRequest
        {
            CustomizationFile = ManagedFile("2.0.0.0"), ImportJobId = Fixed(1405), PublishWorkflows = false, OverwriteUnmanagedCustomizations = false,
        });
        Sdk("StageAndUpgradeAsync, the typed StageAndUpgradeAsyncRequest", "StageAndUpgradeAsync", new StageAndUpgradeAsyncRequest
        {
            CustomizationFile = ManagedFile("2.0.0.0"),
        });
        Sdk("ExportSolution, the typed ExportSolutionRequest", "ExportSolution", new ExportSolutionRequest { SolutionName = Unmanaged, Managed = false });
        Sdk("ExportSolution, the typed ExportSolutionRequest with every setting false", "ExportSolution", new ExportSolutionRequest
        {
            SolutionName = Unmanaged, Managed = false, ExportAutoNumberingSettings = false, ExportCalendarSettings = false, ExportCustomizationSettings = false,
            ExportEmailTrackingSettings = false, ExportGeneralSettings = false, ExportMarketingSettings = false, ExportOutlookSynchronizationSettings = false,
            ExportRelationshipRoles = false, ExportIsvConfig = false, ExportSales = false, ExportExternalApplications = false,
        });
        foreach (var (label, value) in new (string, object?)[]
                 {
                     ("a string \"true\"", "true"), ("an Int32 1", 1), ("an AttributeAuditDetail", new AttributeAuditDetail()), ("null", null), ("true", true),
                 })
        {
            Sdk($"ExportSolution, Managed {label}", "ExportSolution", new OrganizationRequest("ExportSolution") { ["SolutionName"] = Unmanaged, ["Managed"] = value });
            Sdk($"ExportSolution, ExportCalendarSettings {label}", "ExportSolution", new OrganizationRequest("ExportSolution") { ["SolutionName"] = Unmanaged, ["ExportCalendarSettings"] = value });
        }
        foreach (var (label, value) in new (string, object?)[] { ("an Int32", 5), ("an ExportComponentsParams", new ExportComponentsParams()), ("a string", "x"), ("null", null) })
        {
            Sdk($"ExportSolution, TargetVersion {label}", "ExportSolution", new OrganizationRequest("ExportSolution") { ["SolutionName"] = Unmanaged, ["TargetVersion"] = value });
            Sdk($"ExportSolution, ExportComponentsParams {label}", "ExportSolution", new OrganizationRequest("ExportSolution") { ["SolutionName"] = Unmanaged, ["ExportComponentsParams"] = value });
        }
        foreach (var (label, value) in new (string, object?)[] { ("an Int32", 5), ("null", null), ("empty", "") })
        {
            Sdk($"ExportSolution, SolutionName {label}", "ExportSolution", new OrganizationRequest("ExportSolution") { ["SolutionName"] = value });
            Sdk($"UninstallSolutionAsync, SolutionUniqueName {label}", "UninstallSolutionAsync", new OrganizationRequest("UninstallSolutionAsync") { ["SolutionUniqueName"] = value });
            foreach (var promote in new[] { "DeleteAndPromote", "DeleteAndPromoteAsync" })
                Sdk($"{promote}, UniqueName {label}", promote, new OrganizationRequest(promote) { ["UniqueName"] = value });
        }
        Sdk("ExportSolution, an unknown parameter", "ExportSolution", new OrganizationRequest("ExportSolution") { ["SolutionName"] = Unmanaged, ["Foo"] = 1 });
        Sdk("ExportSolution, solutionname in another casing", "ExportSolution", new OrganizationRequest("ExportSolution") { ["solutionname"] = Unmanaged });
        Sdk("UninstallSolutionAsync, the typed UninstallSolutionAsyncRequest", "UninstallSolutionAsync", new UninstallSolutionAsyncRequest { SolutionUniqueName = Managed });
        Sdk("DeleteAndPromote, the typed DeleteAndPromoteRequest", "DeleteAndPromote", new DeleteAndPromoteRequest { UniqueName = Managed });
        Sdk("DeleteAndPromoteAsync, the typed DeleteAndPromoteAsyncRequest", "DeleteAndPromoteAsync", new DeleteAndPromoteAsyncRequest { UniqueName = Managed });
        Sdk("UninstallSolutionAsync, solutionuniquename in another casing", "UninstallSolutionAsync", new OrganizationRequest("UninstallSolutionAsync") { ["solutionuniquename"] = Managed });
        Sdk("DeleteAndPromote, uniquename in another casing", "DeleteAndPromote", new OrganizationRequest("DeleteAndPromote") { ["uniquename"] = Managed });
        CoreDump.AssertGolden("reads.txt", Files(text.ToString()), Golden);
        Timed(clock, nameof(Reads_are_todays));
    }

    // ==== the routes on the door (S.2f6c5c, Decision 6) =============================================================================

    /// <summary>
    /// What the model door reads of the request the route now builds: for each of the eight messages and each HTTP body of
    /// <see cref="Reads_are_todays"/>, with <c>IEEE754Compatible</c> off and on, <see cref="ReadsText(string, Xrmd.Model.Messages.Request)"/>
    /// of <see cref="Xrmd.WebApi.ActionController.ToDoorRequest"/> (or the request's fault) gives the lines of <c>reads.txt</c> for that
    /// body, line for line (the golden is read here, never written).
    /// </summary>
    [Fact]
    public void Door_reads_are_todays()
    {
        var store = fx.App.Services.GetRequiredService<IMetadataStore>();
        var text = new StringBuilder();
        var lines = 0;
        foreach (var action in Messages)
        {
            text.Append("==== ").Append(action).Append(" ====\n");
            foreach (var (label, body) in ReadBodies(action, Unknown, () => Fixed(1400), () => Fixed(1499)))
            {
                text.Append("--- ").Append(label).Append('\n').Append("> ").Append(body).Append('\n');
                foreach (var ieee in new[] { false, true })
                {
                    string line;
                    try
                    {
                        line = ReadsText(action, Xrmd.WebApi.ActionController.ToDoorRequest(action, (JsonObject)JsonNode.Parse(body)!, store, ieee));
                    }
                    catch (Exception ex)
                    {
                        line = "request: " + FaultText(Unwrap(ex));
                    }
                    text.Append(ieee ? "  IEEE754Compatible: " : "  ").Append(line).Append('\n');
                    lines++;
                }
            }
        }
        var golden = System.IO.File.ReadAllText(Path.Combine(CoreDump.RepositoryRoot(), "tests", "fixtures", Golden, "reads.txt"), Encoding.UTF8);
        var end = golden.IndexOf("==== SDK requests ====\n", StringComparison.Ordinal);
        end.Should().BePositive("reads.txt holds the HTTP bodies, then the SDK requests");
        Files(text.ToString()).Split('\n').Should().Equal(golden[..end].Split('\n'), "the door reads what the SDK edge read of today's request");
        lines.Should().BeGreaterThan(400);
    }

    /// <summary>
    /// The eight messages are names of <see cref="Xrmd.WebApi.ActionController"/>'s <c>DoorMessage</c> (so their routes send the model
    /// request) and each passes the filter of the organization service's model door: a request of that name with no parameter is refused
    /// with a fault, never answered with the door's <see cref="NotSupportedException"/>. One POST of DeleteAndPromote, for an unknown
    /// solution, answers the SDK member's fault (status, code and message) for the same request, unchanged (S.2f6c5c, Decision 6).
    /// </summary>
    [Fact]
    public async Task Solution_routes_send_only_door_messages()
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
            await kit.Admin.ExecuteAsync(new OrganizationRequest(action) { ["UniqueName"] = Unknown });
        }
        catch (Exception ex)
        {
            expected = Unwrap(ex);
        }
        var x = expected.Should().BeOfType<Xrmd.Core.Errors.XrmdFaultException>(action).Which;
        var (status, text) = await dump.CaseAsync(action, HttpMethod.Post, Api + action, Raw(("UniqueName", Unknown)), Json);
        ((int)status).Should().Be(x.HttpStatus, action);
        var error = JsonNode.Parse(text)?["error"];
        (error?["code"]?.GetValue<string>()).Should().Be(Xrmd.WebApi.ODataErrorMiddleware.FormatCode(x.ErrorCode), action);
        (error?["message"]?.GetValue<string>()).Should().Be(x.Message, action);
        output.WriteLine(dump.Text.ToString());
        Timed(clock, nameof(Solution_routes_send_only_door_messages));
    }

    // ==== Rows_are_todays ===========================================================================================================

    /// <summary>
    /// <c>rows.txt</c>: the cases of Review Focus 3 over the Web API as the administrator, each followed by the rows behind it
    /// (<see cref="World.RowsAsync"/>): the import of the unmanaged solution (new, then again with and without
    /// <c>OverwriteUnmanagedCustomizations</c> and <c>PublishWorkflows</c>), its async form (the queued rows, then the run); the managed
    /// 1.0, the holding 2.0 then DeleteAndPromote, the uninstall (queued, run); the managed 1.0 again, then StageAndUpgrade to 2.0, the
    /// uninstall; the managed 1.0 again, the holding 2.0 queued (ImportSolutionAsync) and run, then DeleteAndPromoteAsync (queued, run);
    /// StageAndUpgradeAsync of 2.0 over 1.0 and of a solution not installed (queued, run), StageAndUpgrade of a solution not installed;
    /// the uninstall of an unmanaged and of an unknown solution; DeleteAndPromote and DeleteAndPromoteAsync with no holding solution; the
    /// export of the unmanaged, of the managed, of <c>Default</c> and of an unknown solution.
    /// </summary>
    [Fact]
    public async Task Rows_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"own-database kit started in {clock.Elapsed.TotalSeconds:F1} s"));
        var world = new World(kit, 0, 499);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        dump.Section("before the cases");
        dump.Line("asyncoperation rows before the cases: " + I(await world.NoteJobsAsync()));
        dump.Text.Append(await world.RowsAsync());
        async Task Case(string label, string action, string body)
        {
            await PostAsync(dump, label, action, body);
            dump.Text.Append(await world.RowsAsync());
        }
        async Task Run()
        {
            dump.Text.Append(await world.RunJobsAsync());
            dump.Text.Append(await world.RowsAsync());
        }
        var unmanaged = B64(UnmanagedFile());
        var v1 = B64(ManagedFile("1.0.0.0"));
        var v2 = B64(ManagedFile("2.0.0.0"));

        dump.Section("the unmanaged solution");
        await Case("ImportSolution, new", "ImportSolution", Raw(("CustomizationFile", unmanaged), ("ImportJobId", world.Take("import job 1").ToString("D"))));
        await Case("ImportSolution, again", "ImportSolution", Raw(("CustomizationFile", unmanaged)));
        await Case("ImportSolution, again with OverwriteUnmanagedCustomizations and PublishWorkflows", "ImportSolution",
            Raw(("OverwriteUnmanagedCustomizations", true), ("PublishWorkflows", true), ("CustomizationFile", unmanaged)));
        await Case("ImportSolutionAsync, again with OverwriteUnmanagedCustomizations and PublishWorkflows (queued)", "ImportSolutionAsync",
            Raw(("OverwriteUnmanagedCustomizations", true), ("PublishWorkflows", true), ("CustomizationFile", unmanaged), ("ImportJobId", world.Take("import job 2").ToString("D"))));
        await Run();
        await Case("ExportSolution, the unmanaged solution", "ExportSolution", Raw(("SolutionName", Unmanaged)));

        dump.Section("the managed solution: holding solution and DeleteAndPromote");
        await Case("ImportSolution, the managed 1.0", "ImportSolution", Raw(("CustomizationFile", v1)));
        await Case("ImportSolution, the managed 2.0 as a holding solution", "ImportSolution", Raw(("CustomizationFile", v2), ("HoldingSolution", true)));
        await Case("DeleteAndPromote", "DeleteAndPromote", Raw(("UniqueName", Managed)));
        await Case("DeleteAndPromote, no holding solution", "DeleteAndPromote", Raw(("UniqueName", Managed)));
        await Case("DeleteAndPromoteAsync, no holding solution", "DeleteAndPromoteAsync", Raw(("UniqueName", Managed)));
        await Run();
        await Case("ExportSolution, the managed solution", "ExportSolution", Raw(("SolutionName", Managed)));
        await Case("UninstallSolutionAsync, the managed solution (queued)", "UninstallSolutionAsync", Raw(("SolutionUniqueName", Managed)));
        await Run();

        dump.Section("the managed solution: StageAndUpgrade");
        await Case("ImportSolution, the managed 1.0 again", "ImportSolution", Raw(("CustomizationFile", v1)));
        await Case("StageAndUpgrade, from 1.0 to 2.0", "StageAndUpgrade", Raw(("CustomizationFile", v2), ("ImportJobId", world.Take("import job 3").ToString("D"))));
        await Case("UninstallSolutionAsync, the managed solution (queued)", "UninstallSolutionAsync", Raw(("SolutionUniqueName", Managed)));
        await Run();
        await Case("StageAndUpgrade, a solution not installed", "StageAndUpgrade", Raw(("CustomizationFile", v1)));
        await Case("UninstallSolutionAsync, the managed solution (queued)", "UninstallSolutionAsync", Raw(("SolutionUniqueName", Managed)));
        await Run();

        dump.Section("the managed solution: the async forms");
        await Case("ImportSolution, the managed 1.0 again", "ImportSolution", Raw(("CustomizationFile", v1)));
        await Case("ImportSolutionAsync, the managed 2.0 as a holding solution (queued)", "ImportSolutionAsync", Raw(("CustomizationFile", v2), ("HoldingSolution", true)));
        await Run();
        await Case("DeleteAndPromoteAsync (queued)", "DeleteAndPromoteAsync", Raw(("UniqueName", Managed)));
        await Run();
        await Case("UninstallSolutionAsync, the managed solution (queued)", "UninstallSolutionAsync", Raw(("SolutionUniqueName", Managed)));
        await Run();
        await Case("ImportSolution, the managed 1.0 again", "ImportSolution", Raw(("CustomizationFile", v1)));
        await Case("StageAndUpgradeAsync, from 1.0 to 2.0 (queued)", "StageAndUpgradeAsync", Raw(("CustomizationFile", v2), ("ImportJobId", world.Take("import job 4").ToString("D"))));
        await Run();
        await Case("UninstallSolutionAsync, the managed solution (queued)", "UninstallSolutionAsync", Raw(("SolutionUniqueName", Managed)));
        await Run();
        await Case("StageAndUpgradeAsync, a solution not installed (queued)", "StageAndUpgradeAsync", Raw(("CustomizationFile", v2)));
        await Run();

        dump.Section("the other cases");
        await Case("UninstallSolutionAsync, the unmanaged solution", "UninstallSolutionAsync", Raw(("SolutionUniqueName", Unmanaged)));
        await Run();
        await Case("UninstallSolutionAsync, an unknown solution", "UninstallSolutionAsync", Raw(("SolutionUniqueName", Unknown)));
        await Run();
        await Case("DeleteAndPromote, an unknown solution", "DeleteAndPromote", Raw(("UniqueName", Unknown)));
        await Case("DeleteAndPromoteAsync, an unknown solution", "DeleteAndPromoteAsync", Raw(("UniqueName", Unknown)));
        await Run();
        await Case("ExportSolution, Default", "ExportSolution", Raw(("SolutionName", "Default")));
        await Case("ExportSolution, an unknown solution", "ExportSolution", Raw(("SolutionName", Unknown)));
        await Case("ExportSolution, the unmanaged solution after the cases", "ExportSolution", Raw(("SolutionName", Unmanaged)));
        CoreDump.AssertGolden("rows.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Rows_are_todays));
    }

    // ==== Answers_are_todays ========================================================================================================

    /// <summary>
    /// <c>answers.txt</c>. Section <c>http</c>: the eight operations as the administrator, with the inputs accepted today (an instance
    /// annotation, <c>IEEE754Compatible=true</c>, every accepted option, an empty and an accepted <c>SolutionParameters</c>, <c>false</c>
    /// options, the parameters in another order), then each operation once as each member. Section <c>organization service</c>: the same
    /// messages through
    /// <see cref="OrganizationServiceSdk.ExecuteAsync(OrganizationService, OrganizationRequest, CancellationToken)"/> (typed and plain
    /// requests,
    /// as the administrator and as each member), each answer as response type, <c>ResponseName</c> and results (an exported file then its
    /// entries). Each StageAndUpgrade, StageAndUpgradeAsync, DeleteAndPromote and DeleteAndPromoteAsync case meant to succeed is preceded
    /// by <see cref="World.EnsureAsync"/> (the managed 1.0.0.0, with the holding 2.0.0.0 for the promote messages). The rows after each
    /// block.
    /// </summary>
    [Fact]
    public async Task Answers_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 500, 999);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await world.NoteJobsAsync();
        var callers = await world.CallersAsync(fx);
        var unmanaged = B64(UnmanagedFile());
        var v1 = B64(ManagedFile("1.0.0.0"));
        var v2 = B64(ManagedFile("2.0.0.0"));
        Task Post(string label, string action, string? body, string contentType = Json, Guid? objectId = null, string? caller = null) =>
            PostAsync(dump, label, action, body, contentType, objectId, caller);

        dump.Section("http");
        dump.Text.Append("=== as the administrator ===\n");
        await Post("ImportSolution, the unmanaged solution", "ImportSolution", Raw(("CustomizationFile", unmanaged)));
        await Post("ImportSolution, IEEE754Compatible=true and an instance annotation", "ImportSolution",
            Raw(("@odata.context", "f6c5c"), ("CustomizationFile", unmanaged), ("OverwriteUnmanagedCustomizations", false)), Ieee754);
        await Post("ImportSolution, every accepted option", "ImportSolution", Raw(
            ("OverwriteUnmanagedCustomizations", false), ("PublishWorkflows", false), ("CustomizationFile", unmanaged), ("ImportJobId", world.Take("import job 1").ToString("D")),
            ("ConvertToManaged", false), ("SkipProductUpdateDependencies", true), ("HoldingSolution", false), ("SkipQueueRibbonJob", true), ("LayerDesiredOrder", null),
            ("AsyncRibbonProcessing", true), ("ComponentParameters", new JsonArray()), ("IsTemplateMode", false), ("TemplateSuffix", ""),
            ("SolutionParameters", new JsonObject()), ("TemplateDisplayNamePrefix", ""), ("StageAndUpgrade", false), ("SchemaUpdatesOnly", false)));
        await Post("ImportSolution, the parameters in another order, a SolutionParameters with every accepted property", "ImportSolution", Raw(
            ("SolutionParameters", new JsonObject
            {
                ["@odata.type"] = $"#{Ns}.SolutionParameters", ["StageSolutionUploadId"] = Guid.Empty.ToString("D"), ["SolutionComponentOptions"] = new JsonArray(),
                ["DeployMissingPackagesBeforeSolutionImport"] = false, ["PackageHistoryReference"] = null,
            }),
            ("PublishWorkflows", true), ("CustomizationFile", unmanaged), ("OverwriteUnmanagedCustomizations", true)));
        await Post("ImportSolutionAsync, the unmanaged solution (queued)", "ImportSolutionAsync", Raw(("CustomizationFile", unmanaged), ("ImportJobId", world.Take("import job 2").ToString("D"))));
        await Post("ImportSolutionAsync, IEEE754Compatible=true, ImportJobId not given (queued)", "ImportSolutionAsync", Raw(("CustomizationFile", unmanaged)), Ieee754);
        await Post("ExportSolution, the unmanaged solution", "ExportSolution", Raw(("SolutionName", Unmanaged)));
        await Post("ExportSolution, every setting false, TargetVersion empty, ExportComponentsParams null, IEEE754Compatible=true", "ExportSolution", Raw(
            [("SolutionName", Unmanaged), ("Managed", false), ("TargetVersion", ""), .. ExportSettings.Select(s => (s, (JsonNode?)false)), ("ExportComponentsParams", null)]), Ieee754);
        await Post("ExportSolution, every setting null, an instance annotation", "ExportSolution", Raw(
            [("@odata.context", "f6c5c"), .. ExportSettings.Select(s => (s, (JsonNode?)null)), ("Managed", null), ("SolutionName", Unmanaged)]));
        await Post("StageAndUpgrade, a solution not installed (the managed 1.0)", "StageAndUpgrade", Raw(("CustomizationFile", v1)));
        await Post("StageAndUpgradeAsync, from 1.0 to 2.0, IEEE754Compatible=true (queued)", "StageAndUpgradeAsync", Raw(("CustomizationFile", v2),
            ("ImportJobId", world.Take("import job 3").ToString("D")), ("ComponentParameters", new JsonArray()), ("SolutionParameters", new JsonObject())), Ieee754);
        await Post("ImportSolution, the managed 2.0 as a holding solution", "ImportSolution", Raw(("CustomizationFile", v2), ("HoldingSolution", true)));
        await Post("DeleteAndPromoteAsync (queued)", "DeleteAndPromoteAsync", Raw(("UniqueName", Managed)));
        await Post("DeleteAndPromote, IEEE754Compatible=true and an instance annotation", "DeleteAndPromote", Raw(("@odata.context", "f6c5c"), ("UniqueName", Managed)), Ieee754);
        await Post("UninstallSolutionAsync, the managed solution, an instance annotation (queued)", "UninstallSolutionAsync", Raw(("@odata.context", "f6c5c"), ("SolutionUniqueName", Managed)));
        await Post("UninstallSolutionAsync, an unknown solution", "UninstallSolutionAsync", Raw(("SolutionUniqueName", Unknown)));
        dump.Text.Append(await world.RowsAsync());

        foreach (var (who, objectId) in callers.Skip(1))
        {
            dump.Text.Append("=== as ").Append(who).Append(" ===\n");
            Task As(string label, string action, string body) => Post(label, action, body, Json, objectId, who);
            await As("ImportSolution, the unmanaged solution", "ImportSolution", Raw(("CustomizationFile", unmanaged)));
            await As("ImportSolutionAsync, the unmanaged solution", "ImportSolutionAsync", Raw(("CustomizationFile", unmanaged)));
            await As("ExportSolution, the unmanaged solution", "ExportSolution", Raw(("SolutionName", Unmanaged)));
            dump.Text.Append(await world.EnsureAsync(holding: false));
            await As("StageAndUpgrade, from 1.0 to 2.0", "StageAndUpgrade", Raw(("CustomizationFile", v2)));
            dump.Text.Append(await world.EnsureAsync(holding: false));
            await As("StageAndUpgradeAsync, from 1.0 to 2.0", "StageAndUpgradeAsync", Raw(("CustomizationFile", v2)));
            dump.Text.Append(await world.EnsureAsync(holding: true));
            await As("DeleteAndPromote, the managed solution", "DeleteAndPromote", Raw(("UniqueName", Managed)));
            dump.Text.Append(await world.EnsureAsync(holding: true));
            await As("DeleteAndPromoteAsync, the managed solution", "DeleteAndPromoteAsync", Raw(("UniqueName", Managed)));
            await As("UninstallSolutionAsync, an unknown solution", "UninstallSolutionAsync", Raw(("SolutionUniqueName", Unknown)));
            dump.Text.Append(await world.RowsAsync());
        }

        // ---- through the organization service's SDK member
        dump.Section("organization service");
        var admin = kit.Admin;
        async Task Sdk(string label, Func<Task<OrganizationResponse>> call) => dump.Line(label + ": " + await OutcomeAsync(call));
        dump.Text.Append("=== ExecuteAsync(OrganizationRequest), the administrator ===\n");
        await Sdk("ImportSolution, the typed request", () => admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = UnmanagedFile(), ImportJobId = world.Take("import job 4") }));
        await Sdk("ImportSolution, a plain request", () => admin.ExecuteAsync(new OrganizationRequest("ImportSolution") { ["CustomizationFile"] = UnmanagedFile() }));
        await Sdk("ImportSolutionAsync, the typed request", () => admin.ExecuteAsync(new ImportSolutionAsyncRequest { CustomizationFile = UnmanagedFile(), ImportJobId = world.Take("import job 5") }));
        await Sdk("ImportSolutionAsync, a plain request", () => admin.ExecuteAsync(new OrganizationRequest("ImportSolutionAsync") { ["CustomizationFile"] = UnmanagedFile() }));
        await Sdk("ExportSolution, the typed request", () => admin.ExecuteAsync(new ExportSolutionRequest { SolutionName = Unmanaged, Managed = false }));
        await Sdk("ExportSolution, a plain request", () => admin.ExecuteAsync(new OrganizationRequest("ExportSolution") { ["SolutionName"] = Unmanaged }));
        async Task Arrange(bool holding) => dump.Text.Append(await world.EnsureAsync(holding));
        await Arrange(holding: false);
        await Sdk("StageAndUpgrade, the typed request (2.0 over 1.0)", () => admin.ExecuteAsync(new StageAndUpgradeRequest { CustomizationFile = ManagedFile("2.0.0.0") }));
        await Sdk("StageAndUpgrade, the typed request (2.0 over 2.0)", () => admin.ExecuteAsync(new StageAndUpgradeRequest { CustomizationFile = ManagedFile("2.0.0.0") }));
        await Sdk("ImportSolution, the typed request, the managed 2.0 as a holding solution (2.0 installed)", () => admin.ExecuteAsync(new ImportSolutionRequest
            { CustomizationFile = ManagedFile("2.0.0.0"), HoldingSolution = true }));
        await Sdk("DeleteAndPromote, a plain request, no holding solution", () => admin.ExecuteAsync(new OrganizationRequest("DeleteAndPromote") { ["UniqueName"] = Managed }));
        await Arrange(holding: false);
        await Sdk("StageAndUpgrade, a plain request (2.0 over 1.0)", () => admin.ExecuteAsync(new OrganizationRequest("StageAndUpgrade") { ["CustomizationFile"] = ManagedFile("2.0.0.0") }));
        await Arrange(holding: false);
        await Sdk("StageAndUpgradeAsync, the typed request (2.0 over 1.0)", () => admin.ExecuteAsync(new StageAndUpgradeAsyncRequest { CustomizationFile = ManagedFile("2.0.0.0") }));
        await Arrange(holding: false);
        await Sdk("StageAndUpgradeAsync, a plain request (2.0 over 1.0)", () => admin.ExecuteAsync(new OrganizationRequest("StageAndUpgradeAsync") { ["CustomizationFile"] = ManagedFile("2.0.0.0") }));
        dump.Text.Append(await world.RunJobsAsync());
        await Sdk("StageAndUpgradeAsync, the typed request (2.0 over 2.0)", () => admin.ExecuteAsync(new StageAndUpgradeAsyncRequest { CustomizationFile = ManagedFile("2.0.0.0") }));
        await Arrange(holding: true);
        await Sdk("DeleteAndPromote, the typed request", () => admin.ExecuteAsync(new DeleteAndPromoteRequest { UniqueName = Managed }));
        await Arrange(holding: true);
        await Sdk("DeleteAndPromote, a plain request", () => admin.ExecuteAsync(new OrganizationRequest("DeleteAndPromote") { ["UniqueName"] = Managed }));
        await Arrange(holding: true);
        await Sdk("DeleteAndPromoteAsync, the typed request", () => admin.ExecuteAsync(new DeleteAndPromoteAsyncRequest { UniqueName = Managed }));
        await Arrange(holding: true);
        await Sdk("DeleteAndPromoteAsync, a plain request", () => admin.ExecuteAsync(new OrganizationRequest("DeleteAndPromoteAsync") { ["UniqueName"] = Managed }));
        dump.Text.Append(await world.RunJobsAsync());
        await Sdk("UninstallSolutionAsync, the typed request", () => admin.ExecuteAsync(new UninstallSolutionAsyncRequest { SolutionUniqueName = Managed }));
        await Sdk("UninstallSolutionAsync, a plain request", () => admin.ExecuteAsync(new OrganizationRequest("UninstallSolutionAsync") { ["SolutionUniqueName"] = Managed }));
        dump.Text.Append(await world.RowsAsync());
        foreach (var (who, objectId) in callers.Skip(1))
        {
            dump.Text.Append("=== ExecuteAsync(OrganizationRequest), ").Append(who).Append(" ===\n");
            var service = TestServices.NewOrganizationService(kit.Services, objectId);
            await Sdk("ImportSolution, the typed request", () => service.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = UnmanagedFile() }));
            await Sdk("ImportSolutionAsync, the typed request", () => service.ExecuteAsync(new ImportSolutionAsyncRequest { CustomizationFile = UnmanagedFile() }));
            await Sdk("ExportSolution, the typed request", () => service.ExecuteAsync(new ExportSolutionRequest { SolutionName = Unmanaged, Managed = false }));
            await Arrange(holding: false);
            await Sdk("StageAndUpgrade, the typed request (2.0 over 1.0)", () => service.ExecuteAsync(new StageAndUpgradeRequest { CustomizationFile = ManagedFile("2.0.0.0") }));
            await Arrange(holding: false);
            await Sdk("StageAndUpgradeAsync, the typed request (2.0 over 1.0)", () => service.ExecuteAsync(new StageAndUpgradeAsyncRequest { CustomizationFile = ManagedFile("2.0.0.0") }));
            await Arrange(holding: true);
            await Sdk("DeleteAndPromote, the typed request", () => service.ExecuteAsync(new DeleteAndPromoteRequest { UniqueName = Managed }));
            await Arrange(holding: true);
            await Sdk("DeleteAndPromoteAsync, the typed request", () => service.ExecuteAsync(new DeleteAndPromoteAsyncRequest { UniqueName = Managed }));
            dump.Text.Append(await world.RunJobsAsync());
            await Sdk("UninstallSolutionAsync, the typed request", () => service.ExecuteAsync(new UninstallSolutionAsyncRequest { SolutionUniqueName = Unknown }));
            dump.Text.Append(await world.RowsAsync());
        }
        CoreDump.AssertGolden("answers.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Answers_are_todays));
    }

    // ==== Faults_are_todays =========================================================================================================

    /// <summary>
    /// The cases of an operation that differ from its valid body by one input: an unknown parameter; each parameter missing (a parameter
    /// of the valid body), null, of another JSON type, with an annotation, in another casing (its name in lower case) and given twice.
    /// </summary>
    private static IEnumerable<(string Label, string Body)> ByOne(string operation, Param[] parameters)
    {
        var inBase = parameters.Where(p => p.InBase).ToArray();
        (string, JsonNode?)[] Valid() => [.. inBase.Select(p => (p.Name, p.Valid()))];
        (string, JsonNode?)[] With(Param p, JsonNode? value) => p.InBase
            ? [.. inBase.Select(q => (q.Name, q == p ? value : q.Valid()))]
            : [.. Valid(), (p.Name, value)];
        yield return (operation, Raw(Valid()));
        yield return (operation + ", an unknown parameter", Raw([.. Valid(), ("Foo", 1)]));
        foreach (var p in parameters)
        {
            if (p.InBase) yield return ($"{operation}, {p.Name} missing", Raw([.. inBase.Where(q => q != p).Select(q => (q.Name, q.Valid()))]));
            else yield return ($"{operation}, {p.Name} set", Raw(With(p, p.Valid())));
            yield return ($"{operation}, {p.Name} null", Raw(With(p, null)));
            yield return ($"{operation}, {p.Name} of another JSON type", Raw(With(p, p.OtherType())));
            yield return ($"{operation}, {p.Name} with an annotation", Raw([.. With(p, p.Valid()), (p.Name + "@odata.type", p.Annotation)]));
            yield return ($"{operation}, {p.Name} in another casing ({p.Name.ToLowerInvariant()})",
                Raw([.. With(p, null).Where(m => m.Item1 != p.Name), (p.Name.ToLowerInvariant(), p.Valid())]));
            yield return ($"{operation}, {p.Name} given twice", Raw([.. With(p, p.First()), (p.Name, p.Valid())]));
        }
    }

    /// <summary>The parameters of <paramref name="action"/> as <see cref="ByOne"/> varies them.</summary>
    private static Param[] Parameters(string action, Func<Guid> take, Func<Guid> upload)
    {
        Param Flag(string name) => new(name, () => false, () => "false", () => true, "Edm.Boolean");
        Param File() => new("CustomizationFile", () => OneByte, () => 5, () => "AQID", "Edm.Binary");
        Param JobId() => new("ImportJobId", () => take().ToString("D"), () => 5, () => take().ToString("D"), "Edm.Guid", InBase: false);
        Param Layer() => new("LayerDesiredOrder", () => new JsonObject(), () => 5, () => new JsonObject(), $"#{Ns}.LayerDesiredOrder", InBase: false);
        Param Components() => new("ComponentParameters", () => new JsonArray(), () => new JsonObject(), () => new JsonArray(new JsonObject()), $"Collection({Ns}.crmbaseentity)");
        Param Staging() => new("SolutionParameters", () => new JsonObject(), () => 5, () => new JsonObject { ["StageSolutionUploadId"] = upload().ToString("D") },
            $"#{Ns}.SolutionParameters");
        Param Text(string name, string valid, string first) => new(name, () => valid, () => 5, () => first, "Edm.String");
        return action switch
        {
            "ImportSolution" or "ImportSolutionAsync" =>
            [
                Flag("OverwriteUnmanagedCustomizations"), Flag("PublishWorkflows"), File(), JobId(), Flag("ConvertToManaged"), Flag("SkipProductUpdateDependencies"),
                Flag("HoldingSolution"), Flag("SkipQueueRibbonJob"), Layer(), Flag("AsyncRibbonProcessing"), Components(), Flag("IsTemplateMode"),
                Text("TemplateSuffix", "", "x"), Staging(), Text("TemplateDisplayNamePrefix", "", "x"), Flag("StageAndUpgrade"), Flag("SchemaUpdatesOnly"),
            ],
            "StageAndUpgrade" or "StageAndUpgradeAsync" =>
            [
                Flag("OverwriteUnmanagedCustomizations"), Flag("PublishWorkflows"), File(), JobId(), Flag("ConvertToManaged"), Flag("SkipProductUpdateDependencies"),
                Flag("SkipQueueRibbonJob"), Flag("AsyncRibbonProcessing"), Components(), Staging(), Layer(),
            ],
            "ExportSolution" =>
            [
                Text("SolutionName", Unknown, "x"), Flag("Managed"), Text("TargetVersion", "", "9.2"), .. ExportSettings.Select(Flag),
                new("ExportComponentsParams", () => new JsonObject(), () => 5, () => new JsonObject(), $"#{Ns}.ExportComponentsParams", InBase: false),
            ],
            "UninstallSolutionAsync" => [Text("SolutionUniqueName", Unknown, "x")],
            _ => [Text("UniqueName", Unknown, "x")],
        };
    }

    /// <summary>
    /// <c>faults.txt</c>. Section <c>http</c>: for each operation the valid request (a file of one byte, an unknown solution) and the
    /// requests that differ from it by one input (<see cref="ByOne"/>), the inputs of Review Focus 1 and 2 (<see cref="ReadBodies"/> but a
    /// real zip), an empty object, no body, a body that is not JSON, <c>IEEE754Compatible=true</c> and the name in another casing, as each
    /// of the five callers; after each caller, the jobs its cases queued (then removed). Section <c>batch</c>: each operation in a
    /// <c>$batch</c> change set and as a batch request outside one. Section <c>organization service</c>: through the SDK member, the eight
    /// messages under the migration lock and in an open change set, a file over 95 MB, the CLR-type cases. Section <c>names</c>: the
    /// names in other casings, <c>ExecuteAsync</c> and the patch actions over the Web API, through the SDK member and the model door; the
    /// eight messages with no parameter through the SDK member. Section <c>an organization on the xrmverse SDK</c>: the four file messages
    /// of a solution with an SDK plug-in assembly, the rows, the queued jobs run (the database held none before), the rows again. Each
    /// import job id and upload id a body carries is an id of the test's range, one per case.
    /// </summary>
    [Fact]
    public async Task Faults_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 1500, 2999);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await world.NoteJobsAsync();
        var callers = await world.CallersAsync(fx);
        var n = 0;
        Guid Take() => world.Take("import job id " + I(++n));
        var u = 0;
        Guid Upload() => world.Take("upload id " + I(++u));

        dump.Section("http");
        foreach (var (who, objectId) in callers)
        {
            dump.Text.Append("=== as ").Append(who).Append(" ===\n");
            var as_ = objectId == fx.AdminObjectId ? null : who;
            Task Post(string label, string action, string? body, string contentType = Json) =>
                PostAsync(dump, label, action, body, contentType, objectId, as_);
            foreach (var action in Messages)
            {
                foreach (var (label, body) in ByOne(action, Parameters(action, Take, Upload))) await Post(label, action, body);
                foreach (var (label, body) in ReadBodies(action, Unknown, Take, Upload).Where(b => b.Label != "CustomizationFile a real zip"))
                    await Post($"{action}, {label}", action, body);
                var valid = Raw([.. Parameters(action, Take, Upload).Where(p => p.InBase).Select(p => (p.Name, p.Valid()))]);
                await Post($"{action}, IEEE754Compatible=true", action, valid, Ieee754);
                await Post($"{action}, an empty object", action, "{}");
                await Post($"{action}, no body", action, null);
                await Post($"{action}, a body that is not JSON", action, "f6c5c");
                await Post($"{action.ToLowerInvariant()}, the name in another casing", action.ToLowerInvariant(), valid);
            }
            dump.Text.Append(await JobsQueuedAsync(kit));
        }

        // ---- $batch
        dump.Section("batch");
        const string Batch = "batch_f6c5c", ChangeSet = "changeset_f6c5c";
        static string Part(string url, string json) =>
            "Content-Type: application/http\r\nContent-Transfer-Encoding: binary\r\nContent-ID: 1\r\n\r\n" + $"POST {url} HTTP/1.1\r\n"
            + $"Content-Type: application/json\r\n\r\n{json}\r\n";
        static string InChangeSet(string part) =>
            $"--{Batch}\r\nContent-Type: multipart/mixed; boundary={ChangeSet}\r\n\r\n--{ChangeSet}\r\n" + part + $"--{ChangeSet}--\r\n--{Batch}--\r\n";
        static string Outside(string part) => $"--{Batch}\r\n" + part + $"--{Batch}--\r\n";
        var batchType = $"multipart/mixed; boundary=\"{Batch}\"";
        foreach (var action in Messages)
        {
            var body = Raw([.. Parameters(action, Take, Upload).Where(p => p.InBase).Select(p => (p.Name, p.Valid()))]);
            await dump.CaseAsync("a change set: " + action, HttpMethod.Post, Api + "$batch", InChangeSet(Part(Api + action, body)), batchType);
            await dump.CaseAsync("a batch request outside a change set: " + action, HttpMethod.Post, Api + "$batch", Outside(Part(Api + action, body)), batchType);
        }
        dump.Text.Append(await JobsQueuedAsync(kit));

        // ---- through the organization service's SDK member
        dump.Section("organization service");
        var admin = kit.Admin;
        IEnumerable<(string Label, OrganizationRequest Request)> Requests() =>
        [
            ("ImportSolution, a file of one byte", new ImportSolutionRequest { CustomizationFile = [1] }),
            ("ImportSolutionAsync, a file of one byte", new ImportSolutionAsyncRequest { CustomizationFile = [1] }),
            ("ExportSolution, an unknown solution", new ExportSolutionRequest { SolutionName = Unknown }),
            ("UninstallSolutionAsync, an unknown solution", new UninstallSolutionAsyncRequest { SolutionUniqueName = Unknown }),
            ("StageAndUpgrade, a file of one byte", new StageAndUpgradeRequest { CustomizationFile = [1] }),
            ("StageAndUpgradeAsync, a file of one byte", new StageAndUpgradeAsyncRequest { CustomizationFile = [1] }),
            ("DeleteAndPromote, an unknown solution", new DeleteAndPromoteRequest { UniqueName = Unknown }),
            ("DeleteAndPromoteAsync, an unknown solution", new DeleteAndPromoteAsyncRequest { UniqueName = Unknown }),
        ];
        async Task ServiceAsync(string section, OrganizationService service)
        {
            dump.Text.Append("=== ").Append(section).Append(" ===\n");
            foreach (var (label, request) in Requests()) dump.Line(label + ": " + await OutcomeAsync(() => service.ExecuteAsync(request)));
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
        await ServiceAsync("the administrator", admin);
        foreach (var (who, objectId) in callers.Skip(1)) await ServiceAsync(who, TestServices.NewOrganizationService(kit.Services, objectId));
        dump.Text.Append(await JobsQueuedAsync(kit));

        dump.Text.Append("=== the parameters ===\n");
        async Task SdkAsync(string label, string message, params (string Name, object? Value)[] parameters)
        {
            var request = new OrganizationRequest(message);
            foreach (var (name, value) in parameters) request[name] = value;
            dump.Line($"{message}, {label}: " + await OutcomeAsync(() => admin.ExecuteAsync(request)));
        }
        var over = new byte[SolutionImporter.MaxCustomizationFileBytes + 1];
        foreach (var action in FileMessages)
        {
            await SdkAsync("a file over 95 MB", action, ("CustomizationFile", over));
            await SdkAsync("CustomizationFile a string", action, ("CustomizationFile", OneByte));
            await SdkAsync("CustomizationFile empty", action, ("CustomizationFile", Array.Empty<byte>()));
            await SdkAsync("ImportJobId a string", action, ("CustomizationFile", new byte[] { 1 }), ("ImportJobId", Take().ToString("D")));
            await SdkAsync("ConvertToManaged a string \"true\"", action, ("CustomizationFile", new byte[] { 1 }), ("ConvertToManaged", "true"));
            await SdkAsync("ComponentParameters an EntityCollection of one", action, ("CustomizationFile", new byte[] { 1 }),
                ("ComponentParameters", new EntityCollection([new Entity("connectionreference")])));
            await SdkAsync("SolutionParameters a string", action, ("CustomizationFile", new byte[] { 1 }), ("SolutionParameters", "x"));
            await SdkAsync("SolutionParameters an empty SolutionParameters", action, ("CustomizationFile", new byte[] { 1 }), ("SolutionParameters", new SolutionParameters()));
            await SdkAsync("LayerDesiredOrder a LayerDesiredOrder", action, ("CustomizationFile", new byte[] { 1 }), ("LayerDesiredOrder", new LayerDesiredOrder()));
            await SdkAsync("no parameter", action);
        }
        foreach (var (label, value) in new (string, object?)[]
                 {
                     ("a string \"true\"", "true"), ("an Int32 1", 1), ("an AttributeAuditDetail", new AttributeAuditDetail()),
                 })
        {
            await SdkAsync("Managed " + label, "ExportSolution", ("SolutionName", Unknown), ("Managed", value));
            await SdkAsync("ExportSales " + label, "ExportSolution", ("SolutionName", Unknown), ("ExportSales", value));
        }
        await SdkAsync("TargetVersion an Int32", "ExportSolution", ("SolutionName", Unknown), ("TargetVersion", 5));
        await SdkAsync("ExportComponentsParams an ExportComponentsParams", "ExportSolution", ("SolutionName", Unknown), ("ExportComponentsParams", new ExportComponentsParams()));
        await SdkAsync("SolutionName an Int32", "ExportSolution", ("SolutionName", 5));
        await SdkAsync("an unknown parameter", "ExportSolution", ("SolutionName", Unknown), ("Foo", 1));
        await SdkAsync("SolutionUniqueName an Int32", "UninstallSolutionAsync", ("SolutionUniqueName", 5));
        await SdkAsync("SolutionUniqueName empty", "UninstallSolutionAsync", ("SolutionUniqueName", ""));
        foreach (var promote in new[] { "DeleteAndPromote", "DeleteAndPromoteAsync" })
        {
            await SdkAsync("UniqueName an Int32", promote, ("UniqueName", 5));
            await SdkAsync("UniqueName empty", promote, ("UniqueName", ""));
        }
        dump.Text.Append(await JobsQueuedAsync(kit));

        // ---- the names the door takes and keeps refusing
        dump.Section("names");
        var door = TestServices.NewOrganizationService(kit.Services, fx.AdminObjectId);
        foreach (var name in Messages)
            dump.Line($"{name}, no parameter, the SDK member: " + await OutcomeAsync(() => admin.ExecuteAsync(new OrganizationRequest(name))));
        foreach (var name in new[] { "importSolution", "EXPORTSOLUTION", "deleteandpromote", "ExecuteAsync", "CloneAsPatch", "CloneAsSolution" })
        {
            dump.Line($"{name}, the SDK member: " + await OutcomeAsync(() => admin.ExecuteAsync(new OrganizationRequest(name) { ["UniqueName"] = Unknown })));
            if (name is not ("CloneAsPatch" or "CloneAsSolution"))
            {
                string answer;
                try
                {
                    var response = await door.ExecuteAsync(new Xrmd.Model.Messages.Request { Name = name, Parameters = { ["UniqueName"] = Unknown } });
                    answer = "OK " + CoreDump.Quote(response.Name ?? "(null)");
                }
                catch (Exception ex)
                {
                    answer = FaultText(Unwrap(ex));
                }
                dump.Line($"{name}, the model door: " + answer);
            }
        }
        foreach (var name in new[] { "CloneAsPatch", "CloneAsSolution", "ExecuteAsync" })
            await PostAsync(dump, name + " over the Web API", name, Raw(("UniqueName", Unknown)));
        dump.Text.Append(await JobsQueuedAsync(kit));

        // ---- an organization on the xrmverse SDK
        dump.Section("an organization on the xrmverse SDK");
        await using (var sdkFree = fx.WithOwnDatabase(b => b.UseSetting("Sdk:Mode", "none")))
        {
            using var sdkFreeClient = sdkFree.CreateClient();
            var sdkFreeDb = sdkFree.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>().GetConnectionString("Org")!;
            await TestPublishers.EnsureAsync(sdkFreeDb);
            var other = new WebApiComputeProbeTests.Dump(fx, sdkFreeClient);
            var before = (await TestSql.RowsAsync(sdkFreeDb, "SELECT COUNT(*) FROM data.asyncoperation"))[0][0];
            other.Line("asyncoperation rows before the cases: " + Cell(before));
            var plugin = B64(PluginFile());
            await PostAsync(other, "ImportSolution, a solution with an SDK plug-in assembly", "ImportSolution", Raw(("CustomizationFile", plugin)));
            await PostAsync(other, "StageAndUpgrade, a solution with an SDK plug-in assembly", "StageAndUpgrade", Raw(("CustomizationFile", plugin)));
            await PostAsync(other, "ImportSolutionAsync, a solution with an SDK plug-in assembly", "ImportSolutionAsync", Raw(("CustomizationFile", plugin)));
            await PostAsync(other, "StageAndUpgradeAsync, a solution with an SDK plug-in assembly", "StageAndUpgradeAsync", Raw(("CustomizationFile", plugin)));
            other.Text.Append(await SdkFreeRowsAsync(sdkFreeDb));
            if (Convert.ToInt64(before, CultureInfo.InvariantCulture) == 0)
            {
                var worker = new AsyncOperationWorker(sdkFree.Services, sdkFree.Services.GetRequiredService<AsyncOperationQueue>(), Options.Create(new PipelineOptions()));
                var ran = 0;
                while (ran < 10 && await worker.RunOnceAsync(default)) ran++;
                other.Line("jobs run: " + I(ran));
            }
            else other.Line("jobs not run: the database held jobs before the cases");
            other.Text.Append(await SdkFreeRowsAsync(sdkFreeDb));
            dump.Text.Append(other.Text);
        }
        CoreDump.AssertGolden("faults.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Faults_are_todays));
    }

    /// <summary>
    /// The rows of the organization on the xrmverse SDK after its cases: the probe's solutions (version, managed), their
    /// <c>solutioncomponent</c> rows by <c>componenttype</c> (a count), the <c>importjob</c> rows (solution, progress, the log) and the
    /// <c>asyncoperation</c> rows (type, name, state, error code, message), each in a stable order; ids are left to the normalisation.
    /// </summary>
    private static async Task<string> SdkFreeRowsAsync(string cs)
    {
        var text = new StringBuilder("  rows:\n  solutions:\n");
        foreach (var r in await TestSql.RowsAsync(cs, "SELECT uniquename, version, ismanaged FROM data.solution WHERE uniquename LIKE 'f6c5c%' ORDER BY uniquename"))
            text.Append($"    {Cell(r[0])}: version {Cell(r[1])}, ismanaged {Cell(r[2])}\n");
        text.Append("  solutioncomponent:\n");
        foreach (var r in await TestSql.RowsAsync(cs,
                     "SELECT sc.componenttype, COUNT(*) FROM data.solutioncomponent sc JOIN data.solution s ON s.solutionid = sc.solutionid " +
                     "WHERE s.uniquename LIKE 'f6c5c%' GROUP BY sc.componenttype ORDER BY sc.componenttype"))
            text.Append($"    componenttype {Cell(r[0])}: {Cell(r[1])}\n");
        text.Append("  importjob:\n");
        foreach (var r in await TestSql.RowsAsync(cs, "SELECT importjobid, solutionname, progress, completedon, data FROM data.importjob ORDER BY startedon, solutionname, importjobid"))
            text.Append($"    {Cell(r[0])}: solutionname {Cell(r[1])}, progress {Cell(r[2])}, completedon {Set(r[3])}\n      data {Log(r[4])}\n");
        text.Append("  asyncoperation:\n");
        foreach (var r in await TestSql.RowsAsync(cs,
                     "SELECT asyncoperationid, operationtype, name, statecode, statuscode, errorcode, message, xrmverse_importjobid, completedon FROM data.asyncoperation " +
                     "ORDER BY createdon, operationtype, name, asyncoperationid"))
            text.Append($"    {Cell(r[0])}: operationtype {Cell(r[1])}, name {Cell(r[2])}, statecode {Cell(r[3])}, statuscode {Cell(r[4])}, errorcode {Cell(r[5])}, " +
                        $"importjob {Cell(r[7])}, completedon {Set(r[8])}\n      message {Cell(r[6])}\n");
        return text.ToString();
    }

    /// <summary>The jobs the cases queued since the last call, by operation type, message name and state; then removed.</summary>
    private static async Task<string> JobsQueuedAsync(CoreScenarioKit kit)
    {
        var lines = new List<string>();
        foreach (var r in await TestSql.RowsAsync(kit.ConnectionString,
                     "SELECT operationtype, messagename, statecode, statuscode, COUNT(*) FROM data.asyncoperation WHERE operationtype IN (203, 207, 208, 211) " +
                     "GROUP BY operationtype, messagename, statecode, statuscode"))
            lines.Add($"    operationtype {Cell(r[0])}, messagename {Cell(r[1])}, statecode {Cell(r[2])}, statuscode {Cell(r[3])}: {Cell(r[4])}");
        lines.Sort(StringComparer.Ordinal);
        await kit.ExecAsync("DELETE FROM data.asyncoperation WHERE operationtype IN (203, 207, 208, 211)");
        return "  queued jobs:" + (lines.Count == 0 ? " none\n" : "\n" + string.Join("\n", lines) + "\n");
    }
}
