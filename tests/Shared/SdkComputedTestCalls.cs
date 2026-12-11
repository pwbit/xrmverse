using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata;
using Xrmd.Metadata.Computed;
using Xrmd.Model.Metadata;

namespace Xrmd.Tests.Shared;

/// <summary>
/// The calls of tests that build SDK metadata, to the translators that take the model (S.2h1a, Decision 9): each SDK table is
/// converted once per call with <see cref="SdkMetadataBridge.ToModel(EntityMetadata)"/>, the column taken at the same position of the
/// converted table (else converted alone), each relationship converted once per call, and a model table or column handed back to a
/// test callback is mapped to the test's own SDK instance. The members that call internal translators are in
/// <c>SdkComputedTestCalls.Formula.cs</c>, linked only where those are visible.
/// </summary>
internal static partial class SdkComputedTestCalls
{
    /// <summary><see cref="IComputedColumns.Translate"/> with SDK metadata (S.2h1a, Decision 9).</summary>
    public static ComputedDefinition Translate(this IComputedColumns computed, EntityMetadata entity, AttributeMetadata attribute,
        Func<string, EntityMetadata?> entities)
    {
        ArgumentNullException.ThrowIfNull(computed);
        var models = Arguments(entity, attribute, entities);
        return computed.Translate(models.Entity, models.Attribute, models.Find);
    }

    /// <summary><see cref="IComputedColumns.Check"/> with SDK metadata (S.2h1a, Decision 9).</summary>
    public static ComputedDefinition Check(this IComputedColumns computed, EntityMetadata entity, AttributeMetadata attribute,
        Func<string, EntityMetadata?> entities)
    {
        ArgumentNullException.ThrowIfNull(computed);
        var models = Arguments(entity, attribute, entities);
        return computed.Check(models.Entity, models.Attribute, models.Find);
    }

    /// <summary><see cref="IRollupColumns.Translate"/> with SDK metadata (S.2h1a, Decision 9).</summary>
    public static RollupDefinition Translate(this IRollupColumns rollups, EntityMetadata entity, AttributeMetadata attribute,
        Func<string, EntityMetadata?> entities, Func<string, OneToManyRelationshipMetadata?> relationships)
    {
        ArgumentNullException.ThrowIfNull(rollups);
        var models = Arguments(entity, attribute, entities);
        ArgumentNullException.ThrowIfNull(relationships);
        var converted = new Dictionary<OneToManyRelationshipMetadata, OneToManyRelationship>(ReferenceEqualityComparer.Instance);
        return rollups.Translate(models.Entity, models.Attribute, models.Find, name => relationships(name) is { } sdk
            ? converted.TryGetValue(sdk, out var model) ? model : converted[sdk] = (OneToManyRelationship)SdkMetadataBridge.ToModel(sdk)
            : null);
    }

    private static Models Arguments(EntityMetadata entity, AttributeMetadata attribute, Func<string, EntityMetadata?> entities)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(attribute);
        ArgumentNullException.ThrowIfNull(entities);
        return new Models(entity, attribute, entities);
    }

    /// <summary>The model form of the SDK metadata of one call, and the way back to the SDK instances.</summary>
    private sealed class Models
    {
        private readonly Func<string, EntityMetadata?> _entities;
        private readonly AttributeMetadata _attribute;
        private readonly Dictionary<EntityMetadata, TableDefinition> _models = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<TableDefinition, EntityMetadata> _sdk = new(ReferenceEqualityComparer.Instance);

        public Models(EntityMetadata entity, AttributeMetadata attribute, Func<string, EntityMetadata?> entities)
        {
            _entities = entities;
            _attribute = attribute;
            Entity = Model(entity);
            var index = entity.Attributes is { } sdkColumns ? Array.IndexOf(sdkColumns, attribute) : -1;
            Attribute = index >= 0 && Entity.Attributes is { } columns && index < columns.Count
                ? columns[index]
                : SdkMetadataBridge.ToModel(attribute);
        }

        public TableDefinition Entity { get; }

        public ColumnDefinition Attribute { get; }

        public TableDefinition? Find(string name) => _entities(name) is { } sdk ? Model(sdk) : null;

        public EntityMetadata SdkTable(TableDefinition table) =>
            _sdk.TryGetValue(table, out var sdk) ? sdk : SdkMetadataBridge.ToSdk(table);

        public AttributeMetadata SdkColumn(TableDefinition table, ColumnDefinition column)
        {
            if (ReferenceEquals(column, Attribute)) return _attribute;
            var index = table.Attributes?.IndexOf(column) ?? -1;
            return index >= 0 && _sdk.TryGetValue(table, out var sdk) && sdk.Attributes is { } columns && index < columns.Length
                ? columns[index]
                : SdkMetadataBridge.ToSdk(column);
        }

        private TableDefinition Model(EntityMetadata entity)
        {
            if (_models.TryGetValue(entity, out var model)) return model;
            model = SdkMetadataBridge.ToModel(entity);
            _models[entity] = model;
            _sdk[model] = entity;
            return model;
        }
    }
}
