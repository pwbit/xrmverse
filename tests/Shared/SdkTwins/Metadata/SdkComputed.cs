using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata.Computed;

// The test copies of the SDK twins of the computed column rules with test callers only (S.2i1, Decision 5): the SDK-typed members of
// earlier versions, with the same signatures, delegating to the model members after ToModel(). The plain reads keep their SDK bodies.

/// <summary>The test copies of the SDK twins of <see cref="ComputedColumnRules"/> (S.2i1, Decision 5).</summary>
internal static class SdkComputedColumnRules
{
    // The source kinds of SourceTypeMask (the rules' own constants are private).
    private const int OwnColumn = 1, ParentColumn = 2, ChainedColumn = 8, RollupColumn = 16;

    /// <summary>The SDK twin of <see cref="ComputedColumnRules.SourceTypeMask(TableDefinition, ComputedDefinition, Func{string, TableDefinition?})"/>.</summary>
    public static int SourceTypeMask(EntityMetadata entity, ComputedDefinition definition, Func<string, EntityMetadata?> entities)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(definition);
        var mask = 0;
        foreach (var source in definition.Sources)
        {
            var owner = source.Lookup is null ? entity : ParentOf(entity, source.Lookup, entities);
            var column = owner?.Attributes?.FirstOrDefault(x => x.LogicalName == source.Attribute);
            mask |= column is not null && (column.SourceType == RollupColumns.Rollup || SdkRollupColumns.IsCompanion(column)) ? RollupColumn
                : column?.SourceType is ComputedColumnRules.Calculated or ComputedColumnRules.Formula ? ChainedColumn
                : source.Lookup is null ? OwnColumn : ParentColumn;
        }
        return mask;
    }

    private static EntityMetadata? ParentOf(EntityMetadata entity, string lookup, Func<string, EntityMetadata?> entities) =>
        entity.Attributes?.FirstOrDefault(x => x.LogicalName == lookup) is LookupAttributeMetadata { Targets: [var target] }
            ? entities(target)
            : null;

    /// <summary>The SDK twin of <see cref="ComputedColumnRules.Dependents(string, string, IEnumerable{TableDefinition}, IComputedColumns, string?)"/>.</summary>
    public static IReadOnlyList<string> Dependents(string entity, string attribute, IEnumerable<EntityMetadata> all, IComputedColumns computed,
        string? replaced = null)
    {
        ArgumentNullException.ThrowIfNull(all);
        return ComputedColumnRules.Dependents(entity, attribute, all.Select(e => e.ToModel()).ToList(), computed, replaced);
    }

    /// <summary>The SDK twin of <see cref="ComputedColumnRules.DeleteRefusal(IReadOnlyList{string}, IEnumerable{TableDefinition})"/>.</summary>
    public static string? DeleteRefusal(IReadOnlyList<string> dependents, IEnumerable<EntityMetadata> all)
    {
        ArgumentNullException.ThrowIfNull(all);
        return ComputedColumnRules.DeleteRefusal(dependents, all.Select(e => e.ToModel()).ToList());
    }

    /// <summary>The SDK twin of <see cref="ComputedColumnRules.DependentsOfTable(TableDefinition, IEnumerable{TableDefinition}, IComputedColumns)"/>.</summary>
    public static IReadOnlyList<string> DependentsOfTable(EntityMetadata entity, IEnumerable<EntityMetadata> all, IComputedColumns computed)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(all);
        return ComputedColumnRules.DependentsOfTable(entity.ToModel(), all.Select(e => e.ToModel()).ToList(), computed);
    }

    /// <summary>The SDK twin of <see cref="ComputedColumnRules.FormulaOf(ColumnDefinition)"/>.</summary>
    public static string? FormulaOf(AttributeMetadata a) =>
        a.GetType().GetProperty("FormulaDefinition")?.GetValue(a) as string;
}

/// <summary>
/// The test copies of the SDK twins of <see cref="RollupColumnRules"/> (S.2i1, Decision 5): the relationships converted with
/// <see cref="SdkMetadataBridge.ToModel(RelationshipMetadataBase)"/>.
/// </summary>
internal static class SdkRollupColumnRules
{
    /// <summary>The SDK twin of <see cref="RollupColumnRules.Dependents(string, string, IEnumerable{TableDefinition}, IRollupColumns, Func{string, OneToManyRelationship?}, string?)"/>.</summary>
    public static IReadOnlyList<string> Dependents(string entity, string attribute, IEnumerable<EntityMetadata> all, IRollupColumns rollups,
        Func<string, OneToManyRelationshipMetadata?> relationships, string? replaced = null)
    {
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(relationships);
        return RollupColumnRules.Dependents(entity, attribute, all.Select(e => e.ToModel()).ToList(), rollups, Models(relationships), replaced);
    }

    /// <summary>The SDK twin of <see cref="RollupColumnRules.DependentsOfRelationship(string, IEnumerable{TableDefinition}, IRollupColumns, Func{string, OneToManyRelationship?})"/>.</summary>
    public static IReadOnlyList<string> DependentsOfRelationship(string schemaName, IEnumerable<EntityMetadata> all, IRollupColumns rollups,
        Func<string, OneToManyRelationshipMetadata?> relationships)
    {
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(relationships);
        return RollupColumnRules.DependentsOfRelationship(schemaName, all.Select(e => e.ToModel()).ToList(), rollups, Models(relationships));
    }

    /// <summary>The SDK twin of <see cref="RollupColumnRules.DependentsOfTable(string, IEnumerable{TableDefinition}, IRollupColumns, Func{string, OneToManyRelationship?})"/>.</summary>
    public static IReadOnlyList<string> DependentsOfTable(string entity, IEnumerable<EntityMetadata> all, IRollupColumns rollups,
        Func<string, OneToManyRelationshipMetadata?> relationships)
    {
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(relationships);
        return RollupColumnRules.DependentsOfTable(entity, all.Select(e => e.ToModel()).ToList(), rollups, Models(relationships));
    }

    internal static Func<string, OneToManyRelationship?> Models(Func<string, OneToManyRelationshipMetadata?> relationships) =>
        name => relationships(name) is { } r ? (OneToManyRelationship)SdkMetadataBridge.ToModel(r) : null;
}

/// <summary>The test copies of the SDK twins of <see cref="RollupColumns"/> (S.2i1, Decision 5).</summary>
internal static class SdkRollupColumns
{
    /// <summary>The SDK twin of <see cref="RollupColumns.Companions(ColumnDefinition)"/>: fresh SDK companions the caller owns.</summary>
    public static IReadOnlyList<AttributeMetadata> Companions(AttributeMetadata rollup)
    {
        ArgumentNullException.ThrowIfNull(rollup);
        return RollupColumns.Companions(rollup.ToModel()).Select(SdkMetadataBridge.ToSdk).ToList();
    }

    /// <summary>
    /// The SDK twin of <see cref="RollupColumns.EmptySetValue(ColumnDefinition, RollupDefinition)"/>: a <see cref="Microsoft.Xrm.Sdk.Money"/>
    /// for a Currency rollup.
    /// </summary>
    public static object? EmptySetValue(AttributeMetadata rollup, RollupDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(rollup);
        var value = RollupColumns.EmptySetValue(rollup.ToModel(), definition);
        return value is Xrmd.Model.Records.MoneyValue m ? new Microsoft.Xrm.Sdk.Money(m.Value) : value;
    }

    /// <summary>The SDK twin of <see cref="RollupColumns.IsRollup(ColumnDefinition)"/>.</summary>
    public static bool IsRollup(AttributeMetadata a) =>
        a is not null && a.SourceType == RollupColumns.Rollup && a is not MoneyAttributeMetadata { IsBaseCurrency: true };

    /// <summary>The SDK twin of <see cref="RollupColumns.IsCompanion(ColumnDefinition)"/>.</summary>
    public static bool IsCompanion(AttributeMetadata a) =>
        a is not null && a.AttributeOf is { } main && a.LinkedAttributeId is not null
        && ((a is DateTimeAttributeMetadata && a.LogicalName == main + RollupColumns.DateSuffix)
            || (a is IntegerAttributeMetadata && a.LogicalName == main + RollupColumns.StateSuffix));
}

/// <summary>The test copies of the SDK twins of <see cref="ComputedOrder"/> (S.2i1, Decision 5).</summary>
internal static class SdkComputedOrder
{
    /// <summary>The SDK twin of <see cref="ComputedOrder.IsComputed(ColumnDefinition)"/>.</summary>
    public static bool IsComputed(AttributeMetadata a) =>
        a is not null && (ComputedColumnRulesSdk.IsComputed(a) || SdkRollupColumns.IsRollup(a));

    /// <summary>The SDK twin of <see cref="ComputedOrder.Order(IReadOnlyList{ValueTuple{string, string}}, Func{string, TableDefinition?}, Func{string, OneToManyRelationship?}, IComputedColumns?, IRollupColumns?, bool)"/>.</summary>
    /// <remarks>Each SDK table <paramref name="entities"/> finds is read in once for the life of the call, as the twin did.</remarks>
    public static IReadOnlyList<(string Entity, string Attribute)> Order(IReadOnlyList<(string Entity, string Attribute)> columns,
        Func<string, EntityMetadata?> entities, Func<string, OneToManyRelationshipMetadata?> relationships, IComputedColumns? computed,
        IRollupColumns? rollups, bool readersLast)
    {
        ArgumentNullException.ThrowIfNull(entities);
        ArgumentNullException.ThrowIfNull(relationships);
        var converted = new Dictionary<EntityMetadata, TableDefinition>(ReferenceEqualityComparer.Instance);
        return ComputedOrder.Order(columns,
            name => entities(name) is { } e ? converted.TryGetValue(e, out var m) ? m : converted[e] = e.ToModel() : null,
            SdkRollupColumnRules.Models(relationships), computed, rollups, readersLast);
    }
}
