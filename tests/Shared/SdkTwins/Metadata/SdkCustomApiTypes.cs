using Microsoft.Xrm.Sdk;

namespace Xrmd.Metadata;

/// <summary>The test copy of the member of <see cref="CustomApiTypes"/> that named SDK record types (S.2i1, Decision 5).</summary>
internal static class SdkCustomApiTypes
{
    /// <summary>The SDK type a value of <paramref name="type"/> must have, with no conversion.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A value outside 0–12.</exception>
    public static Type SdkType(CustomApiType type) => type switch
    {
        CustomApiType.Boolean => typeof(bool),
        CustomApiType.DateTime => typeof(DateTime),
        CustomApiType.Decimal => typeof(decimal),
        CustomApiType.Entity => typeof(Entity),
        CustomApiType.EntityCollection => typeof(EntityCollection),
        CustomApiType.EntityReference => typeof(EntityReference),
        CustomApiType.Float => typeof(double),
        CustomApiType.Integer => typeof(int),
        CustomApiType.Money => typeof(Money),
        CustomApiType.Picklist => typeof(OptionSetValue),
        CustomApiType.String => typeof(string),
        CustomApiType.StringArray => typeof(string[]),
        CustomApiType.Guid => typeof(Guid),
        // The refusal CustomApiTypes builds (a private member) for a value outside 0–12 (S.2i1, Decision 5).
        _ => throw new ArgumentOutOfRangeException(nameof(type), (int)type, "A custom API type is a value from 0 to 12."),
    };
}
