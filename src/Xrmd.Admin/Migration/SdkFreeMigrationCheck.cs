using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xrmd.Abstractions.Sdk;
using Xrmd.Admin.Migration.Import;
using Xrmd.Admin.Migration.Mapping;
using Xrmd.Core.Errors;
using Xrmd.Migration.Packaging;
using Xrmd.Migration.Records;
using Xrmd.Solution;

namespace Xrmd.Admin.Migration;

/// <summary>
/// The only branches of the migration on the SDK of the organization (S.2h2b2, Decision 7). An organization on the xrmverse SDK takes
/// its structure from the diff solutions of a format 3 package only: a package of format 1 or 2 is refused, and so is a package or a
/// diff solution that would bring Microsoft SDK plug-in assemblies or custom workflow activities, named in the text. In an
/// organization on the Microsoft SDK every check here is a no-op (S.2h2b2, Decision 8).
/// </summary>
internal static class SdkFreeMigrationCheck
{
    /// <summary>The code of the error issue of a run the job stops on these checks.</summary>
    public const string ContentCode = "sdk-content";

    /// <summary>The source tables of plug-in registrations a package can hold, in the order they are named.</summary>
    private static readonly string[] PluginTables = ["pluginassembly", "pluginpackage", "plugintype"];

    /// <summary>True in an organization on the xrmverse SDK.</summary>
    public static bool Applies(IServiceProvider services) => services.GetService<SdkModeInfo>()?.IsSdkFree == true;

    /// <summary>400 <c>FeatureNotAvailable</c> for a package of format 1 or 2 in an organization on the xrmverse SDK.</summary>
    public static void DemandFormat(IServiceProvider services, int formatVersion)
    {
        if (Applies(services) && formatVersion < PackageHeader.StructuredVersion)
            throw Refusal(SdkFreeMessages.MigrationFormat(formatVersion));
    }

    /// <summary>
    /// 400 <c>FeatureNotAvailable</c>, naming them, when the package holds records of plug-in assemblies, plug-in packages or plug-in
    /// types, in an organization on the xrmverse SDK.
    /// </summary>
    public static async Task DemandContentAsync(IServiceProvider services, PackageReader package, CancellationToken ct)
    {
        if (!Applies(services)) return;
        var names = await PackageContentAsync(package, ct);
        if (names.Count > 0) throw Refusal(SdkFreeMessages.MigrationContent(names));
    }

    /// <summary>
    /// 400 <c>FeatureNotAvailable</c>, naming them, when a diff solution would bring plug-in assemblies, plug-in types or steps of
    /// plug-in types, in an organization on the xrmverse SDK.
    /// </summary>
    public static void DemandSolutions(IServiceProvider services, IEnumerable<byte[]> solutions)
    {
        ArgumentNullException.ThrowIfNull(solutions);
        if (!Applies(services)) return;
        var names = solutions.SelectMany(SolutionContent).ToList();
        if (names.Count > 0) throw Refusal(SdkFreeMessages.MigrationContent(names));
    }

    /// <summary>
    /// The job's repeat of both checks on the package it opened, before any phase of a real run (a server-path file can be replaced
    /// between a start and a resume): a refusal is an error issue <see cref="ContentCode"/> of the schema phase with the same text, and
    /// stops the run before any phase runs.
    /// </summary>
    public static async Task DemandRunAsync(MigrationPhaseContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!Applies(context.Services)) return;
        try
        {
            DemandFormat(context.Services, context.Package.RawManifest.FormatVersion);
            await DemandContentAsync(context.Services, context.Package, ct);
        }
        catch (XrmdFaultException ex) when (ex.ErrorCode == ErrorCodes.FeatureNotAvailable)
        {
            await context.Ledger.IssueAsync(new MigrationIssue(SchemaPhase.PhaseOrder, MigrationIssue.Error, ContentCode, null, null, null, ex.Message), ct);
            throw new MigrationPhaseException(ex.Message);
        }
    }

    /// <summary>
    /// The plug-in registrations the package's records would bring, as exported (no map applies): each plug-in assembly and plug-in
    /// package by <c>name</c>, each plug-in type by <c>typename</c>, called a custom workflow activity when <c>isworkflowactivity</c>.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> PackageContentAsync(PackageReader package, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(package);
        var names = new List<string>();
        foreach (var name in PluginTables)
            foreach (var table in package.RawManifest.Tables.Where(t => string.Equals(t.LogicalName, name, StringComparison.Ordinal)))
                await foreach (var record in DerivedIndex.ReadAsync(package, table.Chunks, ct))
                    names.Add(RecordName(name, record));
        return names;
    }

    /// <summary>
    /// The plug-in registrations a solution file would bring, read with the reader of the solution import: each plug-in assembly by
    /// name, each of its plug-in types (a custom workflow activity when it has an activity group), and the plug-in type of each step
    /// whose type is not one of those. The diff solutions the builder makes hold no processes, so no process step is checked
    /// here (S.2h2b2, Decision 7).
    /// </summary>
    internal static IReadOnlyList<string> SolutionContent(byte[] zip)
    {
        ArgumentNullException.ThrowIfNull(zip);
        var (solution, customizations, files) = SolutionZip.Read(zip);
        var package = CustomizationsReader.Read(solution, customizations, files);
        var names = new List<string>();
        var types = new HashSet<Guid>();
        foreach (var assembly in package.Assemblies)
        {
            names.Add($"plug-in assembly '{assembly.Name}'");
            foreach (var type in assembly.Types)
            {
                types.Add(type.Id);
                names.Add(type.WorkflowActivityGroupName is null ? $"plug-in type '{type.TypeName}'" : $"custom workflow activity '{type.TypeName}'");
            }
        }
        foreach (var step in package.Steps.Where(s => !types.Contains(s.PluginTypeId)).DistinctBy(s => s.PluginTypeId))
            names.Add($"plug-in type '{(string.IsNullOrEmpty(step.PluginTypeName) ? step.PluginTypeId.ToString() : step.PluginTypeName)}'");
        return names;
    }

    private static string RecordName(string table, MigrationRecord record)
    {
        string? Text(string column) => record.Values.TryGetValue(column, out var v) && v is StringValue s && s.Value.Length > 0 ? s.Value : null;
        return table switch
        {
            "pluginassembly" => $"plug-in assembly '{Text("name") ?? record.Id.ToString()}'",
            "pluginpackage" => $"plug-in package '{Text("name") ?? record.Id.ToString()}'",
            _ => record.Values.TryGetValue("isworkflowactivity", out var w) && w is BoolValue { Value: true }
                ? $"custom workflow activity '{Text("typename") ?? record.Id.ToString()}'"
                : $"plug-in type '{Text("typename") ?? record.Id.ToString()}'",
        };
    }

    private static XrmdFaultException Refusal(string message) => new(ErrorCodes.FeatureNotAvailable, message, StatusCodes.Status400BadRequest);
}
