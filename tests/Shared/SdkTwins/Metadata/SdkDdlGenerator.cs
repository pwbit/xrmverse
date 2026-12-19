using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions.Storage;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata;

/// <summary>The test copies of the SDK twins of <see cref="DdlGenerator"/> (S.2i1, Decision 5).</summary>
internal static class SdkDdlGenerator
{
    /// <summary>The SDK twin of <see cref="DdlGenerator.CreateTable(TableDefinition, IEnumerable{ColumnDefinition}, ISqlDialect)"/>.</summary>
    public static string CreateTable(EntityMetadata e, IEnumerable<AttributeMetadata> attrs, ISqlDialect d) =>
        DdlGenerator.CreateTable(e.ToModel(), attrs.Select(a => a.ToModel()), d);

    /// <summary>The SDK twin of <see cref="DdlGenerator.CreateIntersectTable(TableDefinition, IEnumerable{ColumnDefinition}, string, string, ISqlDialect)"/>.</summary>
    public static string CreateIntersectTable(EntityMetadata e, IEnumerable<AttributeMetadata> attrs, string first, string second, ISqlDialect d) =>
        DdlGenerator.CreateIntersectTable(e.ToModel(), attrs.Select(a => a.ToModel()), first, second, d);

    /// <summary>The SDK twin of <see cref="DdlGenerator.AddColumn(string, ColumnDefinition, ISqlDialect)"/>.</summary>
    public static string AddColumn(string entityLogicalName, AttributeMetadata a, ISqlDialect d) => DdlGenerator.AddColumn(entityLogicalName, a.ToModel(), d);

    /// <summary>The SDK twin of <see cref="DdlGenerator.DropColumn(string, ColumnDefinition, ISqlDialect)"/>.</summary>
    public static string DropColumn(string entityLogicalName, AttributeMetadata a, ISqlDialect d) => DdlGenerator.DropColumn(entityLogicalName, a.ToModel(), d);

    /// <summary>The SDK twin of <see cref="DdlGenerator.AlterColumn(string, ColumnDefinition, ISqlDialect)"/>.</summary>
    public static string AlterColumn(string entityLogicalName, AttributeMetadata a, ISqlDialect d) => DdlGenerator.AlterColumn(entityLogicalName, a.ToModel(), d);
}
