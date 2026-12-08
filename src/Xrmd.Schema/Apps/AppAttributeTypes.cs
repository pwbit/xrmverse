namespace Xrmd.Schema.Apps;

/// <summary>
/// The one map from the server's <c>AttributeType</c> to the schema vocabulary the app definition writers use, shared by the resolver
/// (filter values) and the solution builder (the control of a column of an existing table).
/// </summary>
internal static class AppAttributeTypes
{
    /// <summary>The schema vocabulary of <see cref="AppYaml.FilterValueProblem"/> for an <c>AttributeType</c>; null: no value check.</summary>
    internal static string? Schema(string attributeType) => attributeType switch
    {
        "Integer" => SchemaColumnTypes.Int,
        "BigInt" => "bigint",
        "Picklist" => SchemaColumnTypes.Choice,
        "State" => "state",
        "Status" => "status",
        "Lookup" or "Customer" or "Owner" => SchemaColumnTypes.Lookup,
        "Boolean" => SchemaColumnTypes.Bool,
        "DateTime" => SchemaColumnTypes.DateTime,
        "Decimal" => SchemaColumnTypes.Decimal,
        "Double" => "double",
        "Money" => SchemaColumnTypes.Money,
        "Memo" => SchemaColumnTypes.Memo,
        _ => null,
    };

    /// <summary>
    /// The schema type the form writer picks the control by; null: the writer's default (a text control). A big integer gets the whole
    /// number control and a floating point number the decimal one (the writers have no control of their own for them).
    /// </summary>
    internal static string? Control(string attributeType) => Schema(attributeType) switch
    {
        "bigint" => SchemaColumnTypes.Int,
        "double" => SchemaColumnTypes.Decimal,
        "state" or "status" => null,
        var other => other,
    };
}
