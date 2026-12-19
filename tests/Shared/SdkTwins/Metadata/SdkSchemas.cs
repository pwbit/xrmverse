using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata;

// The test copies of the SDK twins of the schema helpers (S.2i1, Decision 5): the SDK-typed members of earlier versions, with the same
// signatures, delegating to the model members after ToModel().

/// <summary>The test copies of the SDK twins of <see cref="ChangeTrackingSchema"/> (S.2i1, Decision 5).</summary>
internal static class SdkChangeTrackingSchema
{
    /// <summary>The SDK twin of <see cref="ChangeTrackingSchema.CanBeEnabled(TableDefinition)"/>.</summary>
    public static bool CanBeEnabled(EntityMetadata entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return ChangeTrackingSchema.CanBeEnabled(entity.ToModel());
    }
}

/// <summary>The test copies of the SDK twins of <see cref="CurrencyMath"/> (S.2i1, Decision 5).</summary>
internal static class SdkCurrencyMath
{
    /// <summary>The SDK twin of <see cref="CurrencyMath.EffectivePrecision(MoneyColumn, int, int)"/>.</summary>
    public static int EffectivePrecision(MoneyAttributeMetadata a, int currencyPrecision, int pricingPrecision)
    {
        ArgumentNullException.ThrowIfNull(a);
        return CurrencyMath.EffectivePrecision((MoneyColumn)a.ToModel(), currencyPrecision, pricingPrecision);
    }
}

/// <summary>The test copies of the SDK twins of <see cref="CurrencySchema"/> (S.2i1, Decision 5).</summary>
internal static class SdkCurrencySchema
{
    /// <summary>The SDK twin of <see cref="CurrencySchema.HasCurrencyColumns(TableDefinition)"/>.</summary>
    public static bool HasCurrencyColumns(EntityMetadata entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return CurrencySchema.HasCurrencyColumns(entity.ToModel());
    }

    /// <summary>
    /// The SDK twin of <see cref="CurrencySchema.MoneyAttributes(TableDefinition)"/>: the money attributes of <paramref name="entity"/>
    /// itself (same instances), in their order.
    /// </summary>
    public static IReadOnlyList<MoneyAttributeMetadata> MoneyAttributes(EntityMetadata entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var names = CurrencySchema.MoneyAttributes(entity.ToModel()).Select(m => m.LogicalName).ToHashSet(StringComparer.Ordinal);
        return (entity.Attributes ?? []).OfType<MoneyAttributeMetadata>().Where(m => names.Contains(m.LogicalName)).ToList();
    }
}

/// <summary>The test copies of the SDK twins of <see cref="CustomerColumns"/> (S.2i1, Decision 5).</summary>
internal static class SdkCustomerColumns
{
    /// <summary>The SDK twin of <see cref="CustomerColumns.IsCustomer(ColumnDefinition?)"/>.</summary>
    public static bool IsCustomer(AttributeMetadata? attribute) => attribute is LookupAttributeMetadata { AttributeType: AttributeTypeCode.Customer };
}

/// <summary>The test copies of the SDK twins of <see cref="DuplicateDetectionSchema"/> (S.2i1, Decision 5).</summary>
internal static class SdkDuplicateDetectionSchema
{
    /// <summary>The SDK twin of <see cref="DuplicateDetectionSchema.CanBeEnabled(TableDefinition)"/>.</summary>
    public static bool CanBeEnabled(EntityMetadata entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return DuplicateDetectionSchema.CanBeEnabled(entity.ToModel());
    }

    /// <summary>The SDK twin of <see cref="DuplicateDetectionSchema.IsRecordLookup(ColumnDefinition)"/>.</summary>
    public static bool IsRecordLookup(AttributeMetadata a) =>
        a is LookupAttributeMetadata && a.EntityLogicalName == DuplicateDetectionSchema.Record
        && a.LogicalName is DuplicateDetectionSchema.BaseRecordId or DuplicateDetectionSchema.DuplicateRecordId;
}

/// <summary>The test copies of the SDK twins of <see cref="OptionColor"/> (S.2i1, Decision 5).</summary>
internal static class SdkOptionColor
{
    /// <summary>The SDK twin of <see cref="OptionColor.Demand(string, ChoiceOption)"/>.</summary>
    public static void Demand(string owner, OptionMetadata option)
    {
        ArgumentNullException.ThrowIfNull(option);
        OptionColor.Demand(owner, new ChoiceOption { Value = option.Value, Color = option.Color });
    }
}

/// <summary>The test copies of the SDK twins of <see cref="PostSchema"/> (S.2i1, Decision 5).</summary>
internal static class SdkPostSchema
{
    /// <summary>The SDK twin of <see cref="PostSchema.PostRegardingsRelationship(TableDefinition)"/>.</summary>
    public static OneToManyRelationshipMetadata PostRegardingsRelationship(EntityMetadata target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return (OneToManyRelationshipMetadata)SdkMetadataBridge.ToSdk(PostSchema.PostRegardingsRelationship(target.ToModel()));
    }
}

/// <summary>The test copies of the SDK twins of <see cref="QueueSchema"/> (S.2i1, Decision 5).</summary>
internal static class SdkQueueSchema
{
    /// <summary>The SDK twin of <see cref="QueueSchema.ItemRelationship(TableDefinition)"/>.</summary>
    public static OneToManyRelationshipMetadata ItemRelationship(EntityMetadata target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return (OneToManyRelationshipMetadata)SdkMetadataBridge.ToSdk(QueueSchema.ItemRelationship(target.ToModel()));
    }
}

/// <summary>The test copy of the SDK twin of <see cref="UserDateFormat"/>'s instance <c>Format</c> (S.2i1, Decision 5).</summary>
internal static class SdkUserDateFormatTestExtensions
{
    /// <summary>The SDK twin of <see cref="UserDateFormat.Format(DateTimeColumn, DateTime)"/>.</summary>
    public static string Format(this UserDateFormat format, DateTimeAttributeMetadata a, DateTime value)
    {
        ArgumentNullException.ThrowIfNull(a);
        return format.Format((DateTimeColumn)a.ToModel(), value);
    }
}
