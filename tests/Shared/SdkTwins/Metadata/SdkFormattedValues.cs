using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions.Sdk;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata;

/// <summary>
/// The test copies of the SDK twins of <see cref="FormattedValues"/> (S.2i1, Decision 5): <c>Format</c> reads the column in with
/// <c>ToModel()</c> (a view of the store is looked up, not converted) and the SDK value with <see cref="SdkRecords.ValueToModel"/>, then
/// runs the model body; the label reads keep their SDK bodies.
/// </summary>
internal static class SdkFormattedValues
{
    /// <summary>
    /// The SDK twin of <see cref="FormattedValues.Format(ColumnDefinition, object, MoneyFormat?, Func{string, TableDefinition?}?, int)"/>.
    /// </summary>
    public static string? Format(AttributeMetadata a, object sdkValue, MoneyFormat? money = null, Func<string, EntityMetadata?>? tables = null,
        int languageCode = FormattedValues.English)
    {
        ArgumentNullException.ThrowIfNull(a);
        return FormattedValues.Format(a.ToModel(), SdkRecords.ValueToModel(sdkValue)!, money,
            tables is null ? null : name => tables(name) is { } e ? e.ToModel() : null, languageCode);
    }

    /// <summary>The SDK twin of <see cref="FormattedValues.ActivityStatus(int, string?, Func{string, TableDefinition?}, int)"/>.</summary>
    public static string? ActivityStatus(int status, string? activityTable, Func<string, EntityMetadata?> tables, int languageCode = FormattedValues.English)
    {
        ArgumentNullException.ThrowIfNull(tables);
        if (activityTable is null || tables(activityTable)?.Attributes?.OfType<StatusAttributeMetadata>().FirstOrDefault() is not { } statusCode)
            return null;
        return OptionLabel(statusCode.OptionSet, status, languageCode);
    }

    /// <summary>The SDK twin of <see cref="FormattedValues.LabelText(LabelSet?, int)"/>.</summary>
    public static string? LabelText(Label? label, int languageCode = FormattedValues.English) =>
        label is null ? null
        : (languageCode != FormattedValues.English ? label.LocalizedLabels?.FirstOrDefault(l => l.LanguageCode == languageCode)?.Label : null)
          ?? label.UserLocalizedLabel?.Label
          ?? label.LocalizedLabels?.FirstOrDefault(l => l.LanguageCode == FormattedValues.English)?.Label
          ?? label.LocalizedLabels?.FirstOrDefault()?.Label;

    private static string? OptionLabel(OptionSetMetadata? optionSet, int value, int languageCode) =>
        LabelText(optionSet?.Options?.FirstOrDefault(o => o.Value == value)?.Label, languageCode);
}
