using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata.Sdk;

namespace Xrmd.Metadata;

/// <summary>
/// The test copies of the SDK twins of <see cref="FileColumns"/> (S.2i1, Decision 5). The predicates keep their SDK bodies, as the
/// twins did.
/// </summary>
internal static class SdkFileColumns
{
    /// <summary>The SDK twin of <see cref="FileColumns.IsAttachmentObjectId(Xrmd.Model.Metadata.ColumnDefinition)"/>.</summary>
    public static bool IsAttachmentObjectId(AttributeMetadata a) =>
        a is LookupAttributeMetadata && a.LogicalName == FileColumns.AttachmentLookup && a.EntityLogicalName == FileColumns.AttachmentEntity;

    /// <summary>The SDK twin of <see cref="FileColumns.IsFileOrImage(Xrmd.Model.Metadata.ColumnDefinition)"/>.</summary>
    public static bool IsFileOrImage(AttributeMetadata a) => a is FileAttributeMetadata or ImageAttributeMetadata;

    /// <summary>The SDK twin of <see cref="FileColumns.IsStoredCompanion(Xrmd.Model.Metadata.ColumnDefinition)"/>.</summary>
    public static bool IsStoredCompanion(AttributeMetadata a) =>
        a.AttributeOf is { } main && a.LinkedAttributeId is not null
        && ((a is StringAttributeMetadata && a.LogicalName == main + "_name")
            || (a is UniqueIdentifierAttributeMetadata && a.LogicalName == main + "id")
            || (a is BigIntAttributeMetadata && a.LogicalName == main + "_timestamp"));

    /// <summary>The SDK twin of <see cref="FileColumns.IsUrlCompanion(Xrmd.Model.Metadata.ColumnDefinition)"/>.</summary>
    public static bool IsUrlCompanion(AttributeMetadata a) =>
        a is StringAttributeMetadata && a.AttributeOf is { } main && a.LinkedAttributeId is not null && a.LogicalName == main + FileColumns.UrlSuffix;

    /// <summary>The SDK twin of <see cref="FileColumns.IsStoredCompanion(Xrmd.Model.Metadata.ColumnDefinition, IEnumerable{Xrmd.Model.Metadata.ColumnDefinition})"/>.</summary>
    public static bool IsStoredCompanion(AttributeMetadata a, IEnumerable<AttributeMetadata> siblings) =>
        IsStoredCompanion(a)
        && siblings.FirstOrDefault(x => x.LogicalName == a.AttributeOf) is { } main
        && IsFileOrImage(main) && main.MetadataId == a.LinkedAttributeId;

    /// <summary>The SDK twin of <see cref="FileColumns.Companions(Xrmd.Model.Metadata.ColumnDefinition)"/>: fresh SDK companions the caller owns.</summary>
    public static IReadOnlyList<AttributeMetadata> Companions(AttributeMetadata main)
    {
        ArgumentNullException.ThrowIfNull(main);
        return FileColumns.Companions(main.ToModel()).Select(SdkMetadataBridge.ToSdk).ToList();
    }
}
