using System.Data;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Metadata.Sdk;

namespace Xrmd.Query.Sql;

/// <summary>
/// The test copies of the SDK twins of <see cref="ValueCoercer"/> (S.2i1, Decision 5): the model of the attribute is looked up when
/// it is a view of the store (<see cref="SdkMetadataView.ToModel(AttributeMetadata)"/>), converted afresh otherwise.
/// </summary>
/// <remarks>
/// The coercer no longer unwraps SDK values (S.2i1, Decision 6): an SDK caller's <see cref="Money"/>, <see cref="OptionSetValue"/>
/// and <see cref="EntityReference"/> reach it as the model values the mirror converts them to
/// (<see cref="SdkRecords.ValueToModel(object?)"/>), which it unwraps the same way. This copy converts those three as the mirror does,
/// and passes any other value unchanged, as the coercer's SDK arm did.
/// </remarks>
internal static class SdkValueCoercer
{
    /// <summary>The SDK twin of <see cref="ValueCoercer.Coerce(Xrmd.Model.Metadata.ColumnDefinition, object?)"/>.</summary>
    /// <exception cref="XrmdValidationException">See the model member.</exception>
    public static object Coerce(AttributeMetadata a, object? value) =>
        ValueCoercer.Coerce(a.ToModel(), value is Money or OptionSetValue or EntityReference ? SdkRecords.ValueToModel(value) : value);

    /// <summary>The SDK twin of <see cref="ValueCoercer.DbTypeOf(Xrmd.Model.Metadata.ColumnDefinition)"/>.</summary>
    public static DbType DbTypeOf(AttributeMetadata a) => ValueCoercer.DbTypeOf(a.ToModel());
}
