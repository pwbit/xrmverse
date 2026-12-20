using Microsoft.Extensions.Logging;
using Xrmd.Metadata;

namespace Xrmd.Pipeline.CustomApis;

/// <summary>
/// The texts of a custom API call's checks that name no SDK type: the type of a parameter as the faults name it and the warning
/// about undeclared response keys (S.2i3a, Decision 5). <see cref="CustomApiValidator"/>, the pipeline and the workflow hooks
/// share them.
/// </summary>
public static class CustomApiTexts
{
    /// <summary>The type of <paramref name="type"/> as the validator's messages name it, e.g. <c>Decimal (Decimal)</c>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A value outside 0–12.</exception>
    public static string Describe(CustomApiType type) => $"{type} ({ClrNameOf(type)})";

    /// <summary>One warning naming the API and every response key its plug-ins set without the API declaring it.</summary>
    internal static void LogDropped(ILogger logger, CustomApiDefinition api, IEnumerable<string> keys) =>
        logger.LogWarning("Custom API {CustomApi} does not declare the response key(s) {Keys} that its plug-ins set; they are left out of the response.",
            api.UniqueName, string.Join(", ", keys));

    /// <summary>
    /// The CLR type name of a value of <paramref name="type"/> on the SDK, as the faults print it (the <c>Type.Name</c> of the
    /// validator's SDK type table). A value outside 0–12 throws what <see cref="CustomApiTypes.ModelType"/> throws.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A value outside 0–12.</exception>
    private static string ClrNameOf(CustomApiType type)
    {
        // The model table refuses a value outside 0–12 first, with the same exception (S.2i1, Decision 4).
        _ = CustomApiTypes.ModelType(type);
        return type switch
        {
            CustomApiType.Boolean => "Boolean",
            CustomApiType.DateTime => "DateTime",
            CustomApiType.Decimal => "Decimal",
            CustomApiType.Entity => "Entity",
            CustomApiType.EntityCollection => "EntityCollection",
            CustomApiType.EntityReference => "EntityReference",
            CustomApiType.Float => "Double",
            CustomApiType.Integer => "Int32",
            CustomApiType.Money => "Money",
            CustomApiType.Picklist => "OptionSetValue",
            CustomApiType.String => "String",
            CustomApiType.StringArray => "String[]",
            CustomApiType.Guid => "Guid",
            // Reached only when CustomApiTypes.ModelType accepts a value this table lacks: the arms above must list every value
            // that CustomApiTypes.ModelType lists (S.2i2a, Decision 7).
            _ => throw new System.Diagnostics.UnreachableException($"The custom API type {type} has no CLR type name."),
        };
    }
}
