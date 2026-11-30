using System.Globalization;
using System.Text;

namespace Xrmd.Migration.Planning;

/// <summary>
/// Writes a plan file (scenarios spec §5.2): one flow mapping per line, so the owner edits <c>create</c> where the component is named.
/// <see cref="PlanReader.Read"/> reads back exactly what this writes.
/// </summary>
public static class PlanWriter
{
    public static string Write(MigrationPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var b = new StringBuilder();
        b.Append("# Plan of a data migration: set create to yes or no for each component, then build the diff solution\n");
        b.Append("# (xrmd migrate diff-solution) and run the import with --plan. An entry left null stops the run.\n");
        b.Append("version: 1\n");
        b.Append("package: { source: ").Append(Text(plan.Package.Source)).Append(", createdOn: ").Append(Date(plan.Package.CreatedOn))
            .Append(", sha256: ").Append(Text(plan.Package.Sha256)).Append(" }\n");
        b.Append("target: { organization: ").Append(Text(plan.Target.Organization)).Append(", checkedOn: ").Append(Date(plan.Target.CheckedOn)).Append(" }\n");
        b.Append("maps: [").Append(string.Join(", ", plan.Maps.Select(Text))).Append("]\n");
        b.Append(plan.Publishers.Count == 0 ? "publishers: []\n" : "publishers:\n");
        foreach (var p in plan.Publishers)
            b.Append("  - { uniqueName: ").Append(Text(p.UniqueName)).Append(", prefix: ").Append(Text(p.Prefix))
                .Append(", optionValuePrefix: ").Append(p.OptionValuePrefix.ToString(CultureInfo.InvariantCulture))
                .Append(", exists: ").Append(p.Exists ? "true" : "false").Append(" }\n");
        b.Append(plan.Components.Count == 0 ? "components: []\n" : "components:\n");
        foreach (var c in plan.Components) b.Append("  - { ").Append(string.Join(", ", Fields(c))).Append(" }\n");
        b.Append(plan.Blocking.Count == 0 ? "blocking: []\n" : "blocking:\n");
        foreach (var x in plan.Blocking)
            b.Append("  - { kind: ").Append(Text(x.Kind)).Append(", table: ").Append(Text(x.Table)).Append(", name: ").Append(Text(x.Name))
                .Append(", source: ").Append(Text(x.SourceShape)).Append(", target: ").Append(Text(x.TargetShape))
                .Append(", rows: ").Append(x.Rows.ToString(CultureInfo.InvariantCulture)).Append(" }\n");
        return b.ToString();
    }

    private static IEnumerable<string> Fields(PlanComponent c)
    {
        yield return "kind: " + PlanReader.KindName(c.Kind);
        // The name of a status reason, an option value and an archive is its table, column or source table: not repeated.
        if (c.Kind is not (PlanKind.StatusReason or PlanKind.OptionValue or PlanKind.Archive)) yield return "name: " + Text(c.Name);
        if (c.Table is not null) yield return "table: " + Text(c.Table);
        if (c.Column is not null) yield return "column: " + Text(c.Column);
        if (c.Type is not null) yield return "type: " + Text(c.Type);
        if (c.State is not null) yield return "state: " + c.State.Value.ToString(CultureInfo.InvariantCulture);
        if (c.Value is not null) yield return "value: " + c.Value.Value.ToString(CultureInfo.InvariantCulture);
        if (c.Label is not null) yield return "label: " + Text(c.Label);
        if (c.From is not null) yield return "from: " + Text(c.From);
        if (c.To is not null) yield return "to: " + Text(c.To);
        if (c.Source is not null) yield return "source: " + Text(c.Source);
        if (c.Target is not null) yield return "target: " + Text(c.Target);
        yield return "rows: " + c.Rows.ToString(CultureInfo.InvariantCulture);
        yield return "create: " + (c.Create switch { true => "yes", false => "no", null => "null" });
    }

    private static string Date(DateTimeOffset d) => d.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>A plain scalar when it cannot be read as anything else in a flow mapping; otherwise double-quoted.</summary>
    private static string Text(string value)
    {
        var plain = value.Length > 0 && value.All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' or '/' or ':' or '(' or ')' or '@')
            && !value.Contains(": ", StringComparison.Ordinal) && !value.EndsWith(':')
            && value.ToLowerInvariant() is not ("null" or "yes" or "no" or "true" or "false" or "~");
        return plain ? value : "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }
}
