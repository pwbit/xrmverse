using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Metadata.Computed;
using Xrmd.Metadata.Sdk;

namespace Xrmd.Query.Sql;

/// <summary>
/// The test copies of the SDK twins of <see cref="RollupSql"/> (S.2i1, Decision 5): the table and the rollup column become their
/// models (a view is looked up, any other object converted afresh).
/// </summary>
/// <remarks>
/// A table that is not a view of the store is converted to a fresh model, so a calculated column the rollup reads reaches
/// <see cref="IComputedColumns"/> as that fresh model, not as the caller's own object.
/// </remarks>
internal static class SdkRollupSqlTestExtensions
{
    /// <summary>The SDK twin of <see cref="RollupSql.Recalculate(Xrmd.Model.Metadata.TableDefinition, Xrmd.Model.Metadata.ColumnDefinition, RollupDefinition, RollupScope, DateTime)"/>.</summary>
    /// <exception cref="XrmdValidationException">A definition this translation cannot write (refused at definition time otherwise).</exception>
    public static RollupCommand Recalculate(this RollupSql sql, EntityMetadata table, AttributeMetadata rollup, RollupDefinition definition,
        RollupScope scope, DateTime nowUtc) =>
        sql.Recalculate(table?.ToModel()!, rollup?.ToModel()!, definition, scope, nowUtc);

    /// <summary>The SDK twin of <see cref="RollupSql.Measure(Xrmd.Model.Metadata.TableDefinition, Xrmd.Model.Metadata.ColumnDefinition, RollupDefinition, Guid, int)"/>.</summary>
    public static RollupCommand Measure(this RollupSql sql, EntityMetadata table, AttributeMetadata rollup, RollupDefinition definition,
        Guid id, int maxDepth) =>
        sql.Measure(table?.ToModel()!, rollup?.ToModel()!, definition, id, maxDepth);
}
