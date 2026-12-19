using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions.Storage;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata;

/// <summary>The test copies of the SDK twins of <see cref="AutoNumberFormat"/> (S.2i1, Decision 5).</summary>
internal static class SdkAutoNumberFormat
{
    /// <summary>The SDK twin of <see cref="AutoNumberFormat.OfColumn(string, ColumnDefinition)"/>.</summary>
    public static string? OfColumn(string entityLogicalName, AttributeMetadata attribute)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        return AutoNumberFormat.OfColumn(entityLogicalName, attribute.ToModel());
    }
}

/// <summary>The test copies of the SDK twins of <see cref="AutoNumberSequences"/> (S.2i1, Decision 5).</summary>
internal static class SdkAutoNumberSequences
{
    /// <summary>The SDK twin of <see cref="AutoNumberSequences.EnsureSql(ColumnDefinition, ISqlDialect)"/>.</summary>
    public static string EnsureSql(AttributeMetadata attribute, ISqlDialect d) => AutoNumberSequences.EnsureSql(ModelOf(attribute), d);

    /// <summary>The SDK twin of <see cref="AutoNumberSequences.DropSql(ColumnDefinition, ISqlDialect)"/>.</summary>
    public static string DropSql(AttributeMetadata attribute, ISqlDialect d) => AutoNumberSequences.DropSql(ModelOf(attribute), d);

    /// <summary>The SDK twin of <see cref="AutoNumberSequences.ResetSql(ColumnDefinition, long, ISqlDialect)"/>.</summary>
    public static string ResetSql(AttributeMetadata attribute, long seed, ISqlDialect d) => AutoNumberSequences.ResetSql(ModelOf(attribute), seed, d);

    /// <summary>The SDK twin of <see cref="AutoNumberSequences.NextValueSql(ColumnDefinition, ISqlDialect)"/>.</summary>
    public static string NextValueSql(AttributeMetadata attribute, ISqlDialect dialect) => AutoNumberSequences.NextValueSql(ModelOf(attribute), dialect);

    /// <summary>The SDK twin of <see cref="AutoNumberSequences.ReadSql(ColumnDefinition, ISqlDialect)"/>.</summary>
    public static string ReadSql(AttributeMetadata attribute, ISqlDialect d) => AutoNumberSequences.ReadSql(ModelOf(attribute), d);

    private static ColumnDefinition ModelOf(AttributeMetadata attribute)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        return attribute.ToModel();
    }
}
