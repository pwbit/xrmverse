using Xrmd.Migration.Records;
using Xrmd.Model.Metadata;
using ChoiceValue = Xrmd.Model.Records.ChoiceValue;
using ChoiceValues = Xrmd.Model.Records.ChoiceValues;
using ModelMoney = Xrmd.Model.Records.MoneyValue;
using RecordReference = Xrmd.Model.Records.RecordReference;

namespace Xrmd.Admin.Migration.Import;

/// <summary>A package value that cannot be written: it does not fit the target column's type, or (strict lookups) its record is missing.</summary>
public sealed class ImportValueException(string message, string code = "0x80040203") : Exception(message)
{
    /// <summary>The error code of the row in the report (InvalidArgument by default).</summary>
    public string Code { get; } = code;
}

/// <summary>
/// Turns a package value into the model value of the target column (plan M4a): text, numbers, money, yes/no, dates, choices, GUIDs and
/// lookups (through the run's id map). Party lists are mapped by the record writer; file and image columns are written by the files
/// phase and give <see cref="Skip"/>.
/// </summary>
public static class ImportValueMapper
{
    /// <summary>The value is not written by the records phase (file and image columns).</summary>
    public static readonly object Skip = new();

    /// <summary>The id of <paramref name="id"/> in the target: its id-map entry, else itself.</summary>
    public static Guid Map(IReadOnlyDictionary<Guid, Guid> idMap, Guid id) => idMap.TryGetValue(id, out var target) ? target : id;

    /// <remarks>(S.2h2b1, Decision 2) The model column and the model values: the same arms in the same order as on the SDK, each value
    /// the model twin of the SDK value (the one the core's copy of an SDK entity held), the type in the error text the
    /// <see cref="ColumnTypeCode"/> name (the same names as the SDK's).</remarks>
    public static object? Map(ColumnDefinition target, MigrationValue value, IReadOnlyDictionary<Guid, Guid> idMap)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(idMap);
        if (value is NullValue) return null;
        if (value is FileValue or ImageValue) return Skip;
        var type = target.AttributeType;
        return (type, value) switch
        {
            (ColumnTypeCode.String or ColumnTypeCode.Memo or ColumnTypeCode.EntityName, StringValue s) => s.Value,
            (ColumnTypeCode.Integer, IntValue i) => checked((int)i.Value),
            (ColumnTypeCode.BigInt, IntValue i) => i.Value,
            (ColumnTypeCode.Decimal, DecimalValue d) => d.Value,
            (ColumnTypeCode.Decimal, IntValue i) => (decimal)i.Value,
            (ColumnTypeCode.Double, DoubleValue d) => d.Value,
            (ColumnTypeCode.Double, IntValue i) => (double)i.Value,
            (ColumnTypeCode.Double, DecimalValue d) => (double)d.Value,
            (ColumnTypeCode.Money, MoneyValue m) => new ModelMoney(m.Value),
            (ColumnTypeCode.Money, DecimalValue d) => new ModelMoney(d.Value),
            (ColumnTypeCode.Boolean, BoolValue b) => b.Value,
            (ColumnTypeCode.DateTime, DateTimeValue dt) => dt.Utc,
            (ColumnTypeCode.DateTime, DateOnlyValue d) => d.Value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified),
            (ColumnTypeCode.Picklist or ColumnTypeCode.State or ColumnTypeCode.Status, OptionValue o) => new ChoiceValue(o.Value),
            (ColumnTypeCode.Virtual, OptionsValue o) when target is MultiChoiceColumn =>
                Choices(o.Values),
            (ColumnTypeCode.Uniqueidentifier, GuidValue g) => Map(idMap, g.Value),
            (ColumnTypeCode.Lookup or ColumnTypeCode.Customer or ColumnTypeCode.Owner, LookupValue l) =>
                new RecordReference { LogicalName = l.Table, Id = Map(idMap, l.Id) },
            _ => throw new ImportValueException(
                $"The value {value.GetType().Name.Replace("Value", "", StringComparison.Ordinal)} does not fit the column '{target.LogicalName}' of type {type}."),
        };
    }

    private static ChoiceValues Choices(IEnumerable<int> values)
    {
        var choices = new ChoiceValues();
        foreach (var v in values) choices.Add(new ChoiceValue(v));
        return choices;
    }
}
