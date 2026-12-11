using Xrmd.Model.Metadata;

namespace Xrmd.Metadata.Computed;

/// <summary>
/// Turns the <c>FormulaDefinition</c> (XAML) of a rollup column into a <see cref="RollupDefinition"/> and checks its shape and
/// relationships (plan 2.12b, rulings R3, R4). Implemented outside the metadata layer (it needs the XAML reader);
/// <see cref="MetadataStore"/> works without one and then refuses rollup columns.
/// </summary>
public interface IRollupColumns
{
    /// <summary>
    /// Translates and validates the definition of <paramref name="attribute"/> of <paramref name="entity"/>; <paramref name="entities"/>
    /// finds a table by logical name (the table being changed included), <paramref name="relationships"/> a one-to-many relationship
    /// by SchemaName. Implementations cache by (entity, attribute, definition text).
    /// </summary>
    /// <exception cref="Xrmd.Core.Errors.XrmdFaultException">400 with the rollup error code of the refused shape.</exception>
    /// <exception cref="Xrmd.Abstractions.XrmdValidationException">The definition is not valid.</exception>
    /// <remarks>
    /// The tables, columns and relationships are the model objects themselves (S.2h1a, Decision 5): an implementation never changes
    /// them.
    /// </remarks>
    RollupDefinition Translate(TableDefinition entity, ColumnDefinition attribute, Func<string, TableDefinition?> entities,
        Func<string, OneToManyRelationship?> relationships);
}
