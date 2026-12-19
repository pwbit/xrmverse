using Microsoft.Xrm.Sdk;

namespace Xrmd.Query.Sdk;

/// <summary>
/// The test copy of the SDK value types a condition may carry, unwrapped to the raw value the value coercer converts (S.2i1,
/// Decision 5): <see cref="Money"/> → decimal, <see cref="OptionSetValue"/> → int, <see cref="EntityReference"/> → its id.
/// </summary>
internal static class SdkConditionValues
{
    /// <summary>The raw value of an SDK value type; any other value (null included) is returned unchanged.</summary>
    internal static object? Unwrap(object? value) => value switch
    {
        Money m => m.Value,
        OptionSetValue o => o.Value,
        EntityReference r => r.Id,
        _ => value,
    };
}
