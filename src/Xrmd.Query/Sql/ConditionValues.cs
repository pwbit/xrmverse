using Xrmd.Model.Records;

namespace Xrmd.Query.Sql;

/// <summary>
/// The value types a condition may carry, unwrapped to the raw value <see cref="ValueCoercer"/> converts:
/// <see cref="MoneyValue"/> → decimal, <see cref="ChoiceValue"/> → int, <see cref="RecordReference"/> → its id. Any other value is
/// returned unchanged: an SDK caller's condition values reach the compiler converted to these by the mirror (S.2i1, Decision 6).
/// </summary>
internal static class ConditionValues
{
    /// <summary>The raw value of a value type; any other value (null included) is returned unchanged.</summary>
    internal static object? Unwrap(object? value) => value switch
    {
        MoneyValue m => m.Value,
        ChoiceValue c => c.Value,
        RecordReference r => r.Id,
        _ => value,
    };

    /// <summary>
    /// The SDK type name (its default text) of a model value type, so a fault message prints what it printed for the SDK value;
    /// null for any other value.
    /// </summary>
    internal static string? SdkTypeName(object? value) => value switch
    {
        MoneyValue => "Microsoft.Xrm.Sdk.Money",
        ChoiceValue => "Microsoft.Xrm.Sdk.OptionSetValue",
        RecordReference => "Microsoft.Xrm.Sdk.EntityReference",
        // S.2f2 Task 2 (ruling F1): the audit answers, which the SDK mirror reads in as their twins.
        AttributeAuditEntry => "Microsoft.Crm.Sdk.Messages.AttributeAuditDetail",
        RelationshipAuditEntry => "Microsoft.Crm.Sdk.Messages.RelationshipAuditDetail",
        ShareAuditEntry => "Microsoft.Crm.Sdk.Messages.ShareAuditDetail",
        RolePrivilegeAuditEntry => "Microsoft.Crm.Sdk.Messages.RolePrivilegeAuditDetail",
        AuditEntryCollection => "Microsoft.Crm.Sdk.Messages.AuditDetailCollection",
        _ => null,
    };

    /// <summary>The text a fault message shows for a condition value: the invariant text, "null" for null.</summary>
    internal static string Display(object? value) =>
        SdkTypeName(value) ?? (value is null ? "null" : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!);
}
