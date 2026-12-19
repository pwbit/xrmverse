using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Metadata.Computed;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Query.Sql;

/// <summary>
/// The test copy of the SDK twin of <see cref="FormulaSqlCheck.Check(TableDefinition, ColumnDefinition, Func{string, TableDefinition?}, IComputedColumns, ISqlDialect)"/>
/// (S.2i1, Decision 5): the SDK arguments become their models, each SDK table converted once per call and paired with its model by
/// instance, the column taken at its position.
/// </summary>
internal static class SdkFormulaSqlCheck
{
    /// <param name="entity">The table of the column (with the column, as it is being defined).</param>
    /// <param name="attribute">The formula column.</param>
    /// <param name="entities">Finds a table by logical name (the table being changed included).</param>
    /// <param name="computed">Translates the column and the computed columns it reads.</param>
    /// <param name="dialect">The SQL the column is compiled in.</param>
    /// <exception cref="XrmdValidationException">The SQL of the column is too large, holds too many applies or nests too deeply.</exception>
    public static void Check(EntityMetadata entity, AttributeMetadata attribute, Func<string, EntityMetadata?> entities, IComputedColumns computed, ISqlDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(attribute);
        ArgumentNullException.ThrowIfNull(entities);
        ArgumentNullException.ThrowIfNull(computed);
        var models = new Dictionary<EntityMetadata, TableDefinition>(ReferenceEqualityComparer.Instance);
        TableDefinition Model(EntityMetadata sdk)
        {
            if (models.TryGetValue(sdk, out var model)) return model;
            return models[sdk] = sdk.ToModel();
        }
        var table = Model(entity);
        var index = entity.Attributes is { } attributes ? Array.IndexOf(attributes, attribute) : -1;
        var column = index >= 0 && table.Attributes is { } columns && index < columns.Count ? columns[index] : attribute.ToModel();
        FormulaSqlCheck.Check(table, column, name => entities(name) is { } e ? Model(e) : null, computed, dialect);
    }
}
