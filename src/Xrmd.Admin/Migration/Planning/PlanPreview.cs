using System.Data;
using Microsoft.Extensions.DependencyInjection;
using Xrmd.Abstractions;
using Xrmd.Admin.Migration.Import;
using Xrmd.Admin.Migration.Mapping;
using Xrmd.Metadata;
using Xrmd.Migration.Packaging;
using Xrmd.Migration.Planning;

namespace Xrmd.Admin.Migration.Planning;

/// <summary>
/// The dry run of a data-only package (migration scenarios spec §5.2): the plan of what the organization lacks, merged with the decisions
/// of the plan the run was started with (option <see cref="PlanOption"/>), stored with the run (<see cref="PlanOutOption"/>) for its
/// report. One issue per component and per blocking item, so the report lists them as well; nothing else is written.
/// </summary>
public static class PlanPreview
{
    /// <summary>The run option that holds the plan given at the start (its YAML text).</summary>
    public const string PlanOption = "plan";

    /// <summary>The run option that holds the plan a dry run wrote (its YAML text), returned by the report as <c>plan</c>.</summary>
    public const string PlanOutOption = "planOut";

    public const string ComponentCode = "plan-component", BlockingCode = "plan-blocking";

    public static async Task RunAsync(MigrationPhaseContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var plan = await BuildAsync(context, ct);
        if (context.Options.TryGetValue(PlanOption, out var given) && !string.IsNullOrEmpty(given)) plan = plan.WithDecisionsOf(PlanReader.Read(given));
        foreach (var c in plan.Components)
            await context.Ledger.IssueAsync(new MigrationIssue(DryRunPreview.PhaseOrder, MigrationIssue.Info, ComponentCode, c.Table ?? c.Name, null,
                c.Kind is PlanKind.Column or PlanKind.OptionValue ? c.Name : null,
                $"{PlanReader.KindName(c.Kind)} {Describe(c)}: missing in the organization, {c.Rows} row(s); create: {(c.Create switch { true => "yes", false => "no", null => "undecided" })}."), ct);
        foreach (var b in plan.Blocking)
            await context.Ledger.IssueAsync(new MigrationIssue(DryRunPreview.PhaseOrder, MigrationIssue.Error, BlockingCode, b.Table, null, b.Name,
                $"{b.Kind}: the source has {b.SourceShape}, the organization {b.TargetShape} ({b.Rows} row(s)); no solution can fix it by adding a component."), ct);
        await context.Store.SetOptionAsync(context.RunId, PlanOutOption, PlanWriter.Write(plan), ct);
    }

    /// <summary>The plan of the package of <paramref name="context"/> against the organization as it is now.</summary>
    public static async Task<MigrationPlan> BuildAsync(MigrationPhaseContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var services = context.Services;
        var metadata = services.GetRequiredService<IMetadataStore>();
        var package = context.Package;
        var maps = await MigrationMaps.LoadAsync(package, context.Options, ct);
        var schema = await SourceSchema.LoadAsync(package, ct);
        context.Progress.Report("plan: counting the rows of the source schema's components");
        var rows = await PlanRows.CountAsync(package, schema, ct);
        var (organization, publishers) = await TargetAsync(services.GetRequiredService<IDbConnectionFactory>(), ct);
        var mapNames = package.Manifest.Maps.Select(m => Path.GetFileNameWithoutExtension(m)).ToList();
        return PlanBuilder.Build(schema, maps, metadata, publishers, rows, package.RawManifest.ArchiveCandidates, PlanPackageInfo.Of(package.RawManifest),
            new PlanTarget(organization, DateTimeOffset.UtcNow), mapNames);
    }

    /// <summary>The organization's database name (its unique name in xrmverse) and the unique names of its publishers.</summary>
    private static async Task<(string Organization, IReadOnlySet<string> Publishers)> TargetAsync(IDbConnectionFactory factory, CancellationToken ct)
    {
        await using var conn = await factory.OpenAsync(ct);
        var s = new DataSession(conn, null);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = s.Command($"SELECT uniquename FROM {s.DataTable("publisher")}");
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
            if (!rd.IsDBNull(0)) names.Add(rd.GetString(0));
        return (conn.Database, names);
    }

    private static string Describe(PlanComponent c) => c.Kind switch
    {
        PlanKind.Column => $"{c.Table}.{c.Name}",
        PlanKind.OptionValue or PlanKind.StatusReason => $"{c.Table}.{c.Column ?? "statuscode"}={c.Value}",
        PlanKind.Archive => $"{c.Source} → {c.Target}",
        _ => c.Name,
    };
}
