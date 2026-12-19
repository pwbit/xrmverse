using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions.Storage;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata;

/// <summary>The test copies of the SDK twins of <see cref="TypeMapping"/> (S.2i1, Decision 5).</summary>
internal static class SdkTypeMapping
{
    /// <summary>The SDK twin of <see cref="TypeMapping.ToSql(ColumnDefinition, ISqlDialect)"/>.</summary>
    public static string ToSql(AttributeMetadata a, ISqlDialect dialect) => TypeMapping.ToSql(a.ToModel(), dialect);

    /// <summary>The SDK twin of <see cref="TypeMapping.IsPolymorphicLookup(ColumnDefinition)"/>.</summary>
    public static bool IsPolymorphicLookup(AttributeMetadata a) => a is LookupAttributeMetadata && TypeMapping.IsPolymorphicLookup(a.ToModel());

    /// <summary>The SDK twin of <see cref="TypeMapping.IsStoredByOtherAttribute(ColumnDefinition)"/>.</summary>
    public static bool IsStoredByOtherAttribute(AttributeMetadata a) => TypeMapping.IsStoredByOtherAttribute(a.ToModel());

    /// <summary>The SDK twin of <see cref="TypeMapping.IsReadable(ColumnDefinition)"/>.</summary>
    public static bool IsReadable(AttributeMetadata a) => TypeMapping.IsReadable(a.ToModel());

    /// <summary>The SDK twin of <see cref="TypeMapping.EntityNameColumn(Model.Metadata.EntityNameColumn)"/>.</summary>
    public static string EntityNameColumn(EntityNameAttributeMetadata a)
    {
        ArgumentNullException.ThrowIfNull(a);
        return TypeMapping.EntityNameColumn((Model.Metadata.EntityNameColumn)a.ToModel());
    }

    /// <summary>The SDK twin of <see cref="TypeMapping.ToColumns(ColumnDefinition)"/>.</summary>
    public static IReadOnlyList<SqlColumn> ToColumns(AttributeMetadata a) => TypeMapping.ToColumns(a.ToModel());
}
