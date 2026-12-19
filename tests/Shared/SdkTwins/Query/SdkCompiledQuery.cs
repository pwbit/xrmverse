using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Metadata.Sdk;

namespace Xrmd.Query.Sql;

// Test copies of the SDK views of the compiled query, which the compiler no longer builds (S.2i1, Decision 5).

/// <summary>The SDK view of a result column's <see cref="ResultColumn.Column"/> (S.2i1, Decision 5).</summary>
internal static class SdkResultColumnTestExtensions
{
    /// <summary>
    /// The SDK view of <see cref="ResultColumn.Column"/>: the column of the cached view of its table (the instance
    /// <c>store.GetEntity(name)</c> returns); null with <see cref="ResultColumn.Column"/>.
    /// </summary>
    public static AttributeMetadata? SdkAttribute(this ResultColumn column, IMetadataStore store)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(store);
        return column.Column is null ? null : store.GetTable(column.EntityName)!.SdkView(column.Column);
    }
}

/// <summary>The SDK view of a compiled query's <see cref="CompiledQuery.Table"/> (S.2i1, Decision 5).</summary>
internal static class SdkCompiledQueryTestExtensions
{
    /// <summary>The SDK view of <see cref="CompiledQuery.Table"/>: the instance <c>store.GetEntity(name)</c> returns for it.</summary>
    public static EntityMetadata SdkRoot(this CompiledQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.Table.SdkView();
    }
}
