using Xrmd.Admin.Migration.Import;
using Xrmd.Migration.Planning;

namespace Xrmd.Admin.Migration.Planning;

/// <summary>
/// The schema phase of a data-only package (migration scenarios spec §5.4): nothing is installed or created. The plan is computed again
/// from the organization as it is now and checked against the plan the run was started with: the run stops (issue <c>plan-check</c>,
/// before any row is written) on a plan of another package or organization, an undecided component, a component decided yes that the
/// organization still lacks (its diff solution was not imported) or a difference no solution can fix. Each declined component is a warning
/// <c>plan-declined</c> with its rows: the package's translator leaves it out of the run.
/// </summary>
public static class PlanCheckPhase
{
    public const string CheckCode = "plan-check", DeclinedCode = "plan-declined";

    public static async Task RunAsync(MigrationPhaseContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var phase = SchemaPhase.PhaseOrder;
        var given = context.Options.TryGetValue(PlanPreview.PlanOption, out var text) && !string.IsNullOrEmpty(text) ? PlanReader.Read(text) : null;
        var built = await PlanPreview.BuildAsync(context, ct);
        var problems = new List<string>();
        if (given is not null)
        {
            if (!string.Equals(given.Package.Sha256, built.Package.Sha256, StringComparison.OrdinalIgnoreCase))
                problems.Add("the plan was written for another package (its fingerprint differs): run the dry run of this package again");
            if (!string.Equals(given.Target.Organization, built.Target.Organization, StringComparison.OrdinalIgnoreCase))
                problems.Add($"the plan was written for another organization ({given.Target.Organization}, this one is {built.Target.Organization})");
        }
        var plan = (given is null ? built : built.WithDecisionsOf(given)).Effective();
        foreach (var c in plan.Components.Where(c => c.Create is null))
            problems.Add($"{Describe(c)} is missing in the organization and the plan does not decide it (create: yes or no)");
        foreach (var c in plan.Components.Where(c => c.Create == true))
            problems.Add($"{Describe(c)} is decided yes but the organization still lacks it: import the diff solution first");
        foreach (var b in plan.Blocking)
            problems.Add($"{b.Table}.{b.Name}: the source has {b.SourceShape}, the organization {b.TargetShape}");
        if (problems.Count > 0)
        {
            var message = "The organization does not match the plan: " + string.Join("; ", problems) + ".";
            if (message.Length > 2000) message = message[..1997] + "...";
            await context.Ledger.IssueAsync(new MigrationIssue(phase, MigrationIssue.Error, CheckCode, null, null, null, message), ct);
            throw new MigrationPhaseException(message);
        }
        foreach (var c in plan.Components.Where(c => c.Create == false))
            await context.Ledger.IssueAsync(new MigrationIssue(phase, MigrationIssue.Warning, DeclinedCode, c.Table ?? c.Source ?? c.Name, null,
                c.Kind is PlanKind.Column ? c.Name : c.Kind is PlanKind.OptionValue ? c.Column : null,
                $"{Describe(c)} declined in the plan: {c.Rows} row(s) left out."), ct);
    }

    private static string Describe(PlanComponent c) => c.Kind switch
    {
        PlanKind.Column => $"column {c.Table}.{c.Name}",
        PlanKind.OptionValue => $"option {c.Table}.{c.Column}={c.Value}",
        PlanKind.StatusReason => $"status reason {c.Table}.statuscode={c.Value}",
        PlanKind.Relationship => $"relationship {c.Name}",
        PlanKind.Archive => $"archive table {c.Target} (of {c.Source})",
        _ => $"table {c.Name}",
    };
}
