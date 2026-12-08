using System.Xml.Linq;

namespace Xrmd.Schema.Apps;

/// <summary>
/// The system columns the import creates with a new table (<c>SystemAttributes.Complete</c>) as the export writes them into
/// <c>Entity.xml</c>, and the <c>attribute</c> element shape of a column the import creates (the Dataverse defaults: every flag and
/// setting present). X.15b task 6: the writers emit what the organization exports after the import, so a built folder equals the export
/// and a git diff of a rebuilt folder against an exported one stays clean. Kept in step with the exporter by
/// <c>AppDefinitionImportTests.Reference_example_export_equals_the_build</c>.
/// </summary>
internal static class SystemColumns
{
    internal const string DefaultMask = "ValidForAdvancedFind|ValidForForm|ValidForGrid";

    private const string Language = "1033"; // SchemaColumnTypes.LanguageCode

    /// <summary>The primary key <c>&lt;table&gt;id</c> (no display name).</summary>
    internal static XElement PrimaryId(string table) =>
        Attribute(table + "id", "primarykey", "systemrequired", "ValidForAdvancedFind|RequiredForGrid", imeMode: true, updateApi: false, createApi: true, custom: false, audit: false, [], null);

    /// <summary>
    /// The other system columns of a table in export order (by logical name): the owner columns (<c>ownerid</c> for a user owned table
    /// only), the state, the version and, for a table with money, the currency pair.
    /// </summary>
    internal static IEnumerable<XElement> Standard(string table, SchemaOwnership ownership, bool hasMoney)
    {
        static XElement[] Lookup() => [new XElement("LookupStyle", "single"), new XElement("LookupTypes")];
        static XElement[] DateTime(string format) => [new XElement("Format", format), new XElement("CanChangeDateTimeBehavior", "1"), new XElement("Behavior", "1")];
        XElement System(string physical, string type, string required, string mask, bool update, bool create, bool audit, XElement[] specific, string label) =>
            Attribute(physical, type, required, mask, imeMode: true, update, create, custom: false, audit, specific, label);

        yield return System("CreatedBy", "lookup", "none", DefaultMask, false, false, false, Lookup(), "Created By");
        yield return System("CreatedOn", "datetime", "none", DefaultMask, false, false, false, DateTime("datetime"), "Created On");
        if (hasMoney)
            yield return System("ExchangeRate", "decimal", "none", DefaultMask, false, false, true,
                [new XElement("MinValue", "0.0000000001"), new XElement("MaxValue", "100000000000"), new XElement("Accuracy", "10")], "Exchange Rate");
        yield return System("ModifiedBy", "lookup", "none", DefaultMask, false, false, false, Lookup(), "Modified By");
        yield return System("ModifiedOn", "datetime", "none", DefaultMask, false, false, false, DateTime("datetime"), "Modified On");
        yield return System("OverriddenCreatedOn", "datetime", "none", "ValidForAdvancedFind|ValidForGrid", false, true, true, DateTime("date"), "Record Created On");
        if (ownership != SchemaOwnership.Organization)
            yield return System("OwnerId", "owner", "systemrequired", DefaultMask, true, true, true, Lookup(), "Owner");
        yield return System("OwningBusinessUnit", "lookup", "none", DefaultMask, false, false, false, Lookup(), "Owning Business Unit");
        yield return System("OwningTeam", "lookup", "none", DefaultMask, false, false, false, Lookup(), "Owning Team");
        yield return System("OwningUser", "lookup", "none", DefaultMask, false, false, false, Lookup(), "Owning User");
        yield return System("StateCode", "state", "systemrequired", DefaultMask, true, true, true,
            [new XElement("AppDefaultValue", "-1"), StateSet(table, "statecode", "state", "states", "state",
                ("0", "Active", ("defaultstatus", "1")), ("1", "Inactive", ("defaultstatus", "2")))], "Status");
        yield return System("StatusCode", "status", "none", DefaultMask, true, true, true,
            [new XElement("AppDefaultValue", "-1"), StateSet(table, "statuscode", "status", "statuses", "status",
                ("1", "Active", ("state", "0")), ("2", "Inactive", ("state", "1")))], "Status Reason");
        if (hasMoney)
            yield return System("TransactionCurrencyId", "lookup", "none", DefaultMask, true, true, true, Lookup(), "Currency");
        yield return System("VersionNumber", "bigint", "none", "", false, false, false,
            [new XElement("MinValue", "-9223372036854775808"), new XElement("MaxValue", "9223372036854775807")], "Version Number");
    }

    private static XElement StateSet(string table, string column, string type, string container, string item, params (string Value, string Label, (string Name, string Value) Extra)[] values) =>
        new("optionset", new XAttribute("Name", $"{table}_{column}"),
            new XElement("OptionSetType", type),
            new XElement("IntroducedVersion", "1.0.0.0"),
            new XElement("IsCustomizable", "1"),
            new XElement("displaynames"),
            new XElement("Descriptions"),
            new XElement(container, values.Select(v => new XElement(item, new XAttribute("value", v.Value), new XAttribute(v.Extra.Name, v.Extra.Value),
                new XElement("labels", new XElement("label", new XAttribute("description", v.Label), new XAttribute("languagecode", Language)))))));

    /// <summary>
    /// An <c>attribute</c> of a column the import creates, with every setting the export writes, in the export's order; the name is
    /// <paramref name="physicalName"/> lower case. <paramref name="label"/> null: no display name.
    /// </summary>
    internal static XElement Attribute(string physicalName, string type, string required, string mask, bool imeMode, bool updateApi, bool createApi,
        bool custom, bool audit, IEnumerable<XElement> specific, string? label)
    {
        var name = physicalName.ToLowerInvariant();
        static XElement Bit(string element, bool on) => new(element, on ? "1" : "0");
        return new XElement("attribute", new XAttribute("PhysicalName", physicalName),
            new XElement("Type", type),
            new XElement("Name", name),
            new XElement("LogicalName", name),
            new XElement("RequiredLevel", required),
            new XElement("DisplayMask", mask),
            imeMode ? new XElement("ImeMode", "auto") : null,
            Bit("ValidForUpdateApi", updateApi),
            new XElement("ValidForReadApi", "1"),
            Bit("ValidForCreateApi", createApi),
            Bit("IsCustomField", custom),
            Bit("IsAuditEnabled", audit),
            new XElement("IsSecured", "0"),
            new XElement("IntroducedVersion", "1.0.0.0"),
            new XElement("IsCustomizable", "1"),
            new XElement("IsRenameable", "1"),
            new XElement("CanModifySearchSettings", "1"),
            new XElement("CanModifyRequirementLevelSettings", "1"),
            new XElement("CanModifyAdditionalSettings", "1"),
            new XElement("SourceType", "0"),
            new XElement("IsGlobalFilterEnabled", "0"),
            new XElement("IsSortableEnabled", "0"),
            new XElement("CanModifyGlobalFilterSettings", "1"),
            new XElement("CanModifyIsSortableSettings", "1"),
            new XElement("IsDataSourceSecret", "0"),
            new XElement("AutoNumberFormat"),
            new XElement("IsSearchable", "0"),
            new XElement("IsFilterable", "0"),
            new XElement("IsRetrievable", "0"),
            new XElement("IsLocalizable", "0"),
            specific,
            label is null
                ? new XElement("displaynames")
                : new XElement("displaynames", new XElement("displayname", new XAttribute("description", label), new XAttribute("languagecode", Language))),
            new XElement("Descriptions"));
    }
}
