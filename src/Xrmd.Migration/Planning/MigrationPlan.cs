namespace Xrmd.Migration.Planning;

/// <summary>
/// The plan of a data migration (scenarios spec §5.2): what the target organization lacks for the package's data, with the owner's
/// decision for each component. A dry run writes it; the diff solution and the real run read it.
/// </summary>
/// <param name="Maps">The names of the maps the dry run used.</param>
/// <param name="Blocking">Differences no solution can fix by adding a component: the real run refuses the package while one is left.</param>
public sealed record MigrationPlan(PlanPackage Package, PlanTarget Target, IReadOnlyList<string> Maps, IReadOnlyList<PlanPublisher> Publishers,
    IReadOnlyList<PlanComponent> Components, IReadOnlyList<PlanBlocking> Blocking)
{
    /// <summary>The components with no decision after <see cref="Effective"/>: the real run stops while one is left.</summary>
    public IReadOnlyList<PlanComponent> Undecided => [.. Effective().Components.Where(c => c.Create is null)];

    /// <summary>
    /// The decisions as the run applies them: a component of a declined table (a column, an option value or a status reason of it, a
    /// relationship with it at either end) and an option value of a declined column are declined too.
    /// </summary>
    public MigrationPlan Effective()
    {
        var tables = Components.Where(c => c.Kind == PlanKind.Table && c.Create == false).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var columns = Components.Where(c => c.Kind == PlanKind.Column && (c.Create == false || tables.Contains(c.Table ?? "")))
            .Select(c => (c.Table ?? "", c.Name)).ToHashSet();
        bool Declined(PlanComponent c) => c.Kind switch
        {
            // A lookup (To: its target tables) to a declined table cannot be created either.
            PlanKind.Column => tables.Contains(c.Table ?? "") || (c.To ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Any(tables.Contains),
            PlanKind.StatusReason => tables.Contains(c.Table ?? ""),
            PlanKind.OptionValue => tables.Contains(c.Table ?? "") || columns.Contains((c.Table ?? "", c.Column ?? "")),
            PlanKind.Relationship => tables.Contains(c.From ?? "") || tables.Contains(c.To ?? ""),
            _ => false,
        };
        return this with { Components = [.. Components.Select(c => Declined(c) ? c with { Create = false } : c)] };
    }

    /// <summary>
    /// This plan with the decisions of <paramref name="previous"/> for the components both have (matched by <see cref="PlanComponent.Key"/>);
    /// new components stay undecided, and those only <paramref name="previous"/> has are gone (the target has them now).
    /// </summary>
    public MigrationPlan WithDecisionsOf(MigrationPlan previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        var decided = previous.Components.GroupBy(c => c.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Create, StringComparer.Ordinal);
        return this with { Components = [.. Components.Select(c => decided.TryGetValue(c.Key, out var create) ? c with { Create = create } : c)] };
    }
}

/// <param name="Sha256">The SHA-256 (lowercase hex) of the package's manifest, which names every entry and its checksum.</param>
public sealed record PlanPackage(string Source, DateTimeOffset CreatedOn, string Sha256);

/// <param name="Organization">The unique name of the organization the dry run checked.</param>
public sealed record PlanTarget(string Organization, DateTimeOffset CheckedOn);

/// <param name="Exists">Whether the target organization has the publisher already.</param>
public sealed record PlanPublisher(string UniqueName, string Prefix, int OptionValuePrefix, bool Exists);

public enum PlanKind
{
    Table,
    Column,
    OptionValue,
    Relationship,
    StatusReason,
    Archive,
}

/// <summary>
/// A component the target lacks. <paramref name="Name"/> is the table (table, status reason), the column (column, option value), the
/// relationship's schema name, or the archive's source table.
/// </summary>
/// <param name="Type">The column's attribute type, or <c>OneToMany</c> / <c>ManyToMany</c> for a relationship.</param>
/// <param name="To">For a relationship, its second table; for a lookup column, its target tables (comma-separated).</param>
/// <param name="Rows">The rows of the package that need it (that hold a value of the column or option, that are in the table).</param>
/// <param name="Create">The owner's decision: true creates it with the diff solution, false leaves it and its data out, null is undecided.</param>
public sealed record PlanComponent(PlanKind Kind, string Name, string? Table = null, string? Column = null, string? Type = null, int? Value = null,
    int? State = null, string? Label = null, string? From = null, string? To = null, string? Source = null, string? Target = null, long Rows = 0,
    bool? Create = null)
{
    /// <summary>What identifies the component in a plan: two entries with the same key are refused.</summary>
    public string Key => $"{Kind}|{Table}|{Name}|{Column}|{Value}";
}

/// <param name="Kind">What differs, e.g. <c>column-type</c>, <c>lookup-target</c>, <c>ownership</c>, <c>option-label</c>.</param>
public sealed record PlanBlocking(string Kind, string Table, string Name, string SourceShape, string TargetShape, long Rows);

public sealed class PlanFileException(string message) : Exception(message);
