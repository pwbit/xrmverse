using Xrmd.Metadata;
using Xrmd.Metadata.Computed;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;

namespace Xrmd.Audit;

/// <summary>
/// What is audited (plan 13, rulings A1 and A5): a change is recorded when the organization (<c>isauditenabled</c>), the table
/// and, for a column value, the column all have auditing on. A table or column without the setting is not audited.
/// </summary>
public static class AuditPolicy
{
    /// <summary>True when the table's <c>IsAuditEnabled</c> is on.</summary>
    public static bool IsAudited(TableDefinition table)
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.IsAuditEnabled?.Value == true;
    }

    /// <summary>True when both the organization and the table have auditing on.</summary>
    public static bool IsAudited(OrganizationAuditSettings organization, TableDefinition table)
    {
        ArgumentNullException.ThrowIfNull(organization);
        return organization.IsAuditEnabled && IsAudited(table);
    }

    /// <summary>
    /// The columns whose values are recorded, in the table's order: none when the table is not audited; otherwise those with
    /// <c>IsAuditEnabled</c> on that hold a value of their own and can be read back (never a companion such as a lookup's name, a money
    /// base value, or a file or image column, whose content is not a column value), and never a rollup column (plan 2.12b, ruling R11
    /// candidate: its value is the server's calculation, which no caller writes; its companions and <c>_base</c> are companions already).
    /// </summary>
    public static IReadOnlyList<ColumnDefinition> AuditedAttributes(TableDefinition table)
    {
        if (!IsAudited(table)) return [];
        return (table.Attributes ?? [])
            .Where(c => c.IsAuditEnabled?.Value == true && c.AttributeOf is null && !FileColumns.IsFileOrImage(c)
                        && c is not MoneyColumn { IsBaseCurrency: true } && !RollupColumns.IsRollup(c)
                        && TypeMapping.ToColumns(c).Count > 0)
            .ToList();
    }

    /// <summary>
    /// True when two column values are the same for auditing: references by table and id (not by name), choices and money by
    /// value, multi-select choices as sets, anything else by <see cref="object.Equals(object, object)"/>.
    /// </summary>
    public static bool SameValue(object? a, object? b) => (a, b) switch
    {
        (null, null) => true,
        (null, _) or (_, null) => false,
        (RecordReference x, RecordReference y) => x.Id == y.Id && string.Equals(x.LogicalName, y.LogicalName, StringComparison.Ordinal),
        (ChoiceValues x, ChoiceValues y) => x.Select(o => o.Value).Order().SequenceEqual(y.Select(o => o.Value).Order()),
        (ChoiceValue x, ChoiceValue y) => x.Value == y.Value,
        (MoneyValue x, MoneyValue y) => x.Value == y.Value,
        _ => Equals(a, b),
    };
}
