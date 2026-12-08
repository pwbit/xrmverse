using System.Globalization;
using System.Xml.Linq;

namespace Xrmd.Schema.Apps;

/// <summary>
/// The tables, columns, choices and relationships of an app definition as solution XML (X.15a): the elements of
/// <c>customizations.xml</c> in the shape pinned by <c>tests/fixtures/app-definitions/shapes</c> (ledger <c>x15a-shapes.md</c>).
/// Every element Dataverse writes for the component is written, also those the importer does not need. Every key of the definition
/// is written (the table's SchemaName, description, hasNotes, hasActivities, isValidForQueue; the column's SchemaName, description) or
/// refused by <see cref="AppYaml"/>: none is dropped silently.
/// </summary>
internal static class AppEntityXml
{
    private const string Language = "1033"; // SchemaColumnTypes.LanguageCode

    private const string DefaultMask = "ValidForAdvancedFind|ValidForForm|ValidForGrid";

    private const string PrimaryNameMask = "PrimaryName|ValidForAdvancedFind|ValidForForm|ValidForGrid|RequiredForForm";

    /// <summary>
    /// The <c>Entity</c> element of <paramref name="t"/> up to its <c>EntityInfo</c> (<c>Name</c>, <c>EntityInfo</c>); the form and
    /// view writers append <c>FormXml</c> and <c>SavedQueries</c>. The system columns are not written: the import creates them.
    /// </summary>
    internal static XElement Entity(AppDefinition d, SchemaTable t)
    {
        ArgumentNullException.ThrowIfNull(d);
        ArgumentNullException.ThrowIfNull(t);
        // The SchemaName as `xrmd apply` gives it (SchemaDiff: SchemaName ?? Name): the importer reads it from entity/@Name (the privilege
        // names and the metadata keep its casing); the logical name is its lower case.
        var schemaName = t.SchemaName ?? t.Name;
        var name = t.Name.ToLowerInvariant();
        var attributes = new List<XElement> { SystemColumns.PrimaryId(name) };
        attributes.AddRange(SystemColumns.Standard(name, t.Ownership, t.Columns.Any(c => c.Type == SchemaColumnTypes.Money)));
        attributes.Add(PrimaryName(t.PrimaryName));
        foreach (var c in t.Columns)
        {
            attributes.Add(Column(t, c));
            if (c.Type == SchemaColumnTypes.Money) attributes.Add(MoneyBase(c));
        }
        // The children in the order of the organization's export of an imported table (X.15b task 6: a built folder equals the export):
        // the table's settings Dataverse writes for a table created through the SDK, then the quick create flag the importer reads,
        // then the notes, activities and queue flags where a real export places them.
        var info = new XElement("entity", new XAttribute("Name", schemaName),
            Labels("LocalizedNames", "LocalizedName", t.Label),
            Labels("LocalizedCollectionNames", "LocalizedCollectionName", string.IsNullOrEmpty(t.PluralLabel) ? t.Label : t.PluralLabel),
            LabelsOrEmpty("Descriptions", "Description", t.Description ?? ""),
            new XElement("attributes", attributes),
            new XElement("EntitySetName", name + "s"), // the default of the metadata store, written so the file says it
            new XElement("IsDuplicateCheckSupported", "0"),
            new XElement("AutoCreateAccessTeams", "0"),
            new XElement("OwnershipTypeMask", t.Ownership == SchemaOwnership.Organization ? "OrgOwned" : "UserOwned"),
            new XElement("IsActivity", "0"),
            new XElement("ActivityTypeMask"),
            new XElement("IsAuditEnabled", "0"),
            new XElement("CanModifyAuditSettings", "1"),
            new XElement("ChangeTrackingEnabled", "0"),
            new XElement("CanChangeTrackingBeEnabled", "1"),
            // Read by the importer (CustomizationsReader.ReadEntities); the quick create flag is kept for the export (unmodelled setting).
            d.Ui.TryGetValue(t.Name, out var ui) && ui.QuickCreate is not null ? new XElement("IsQuickCreateEnabled", "1") : null,
            TrueFalse("HasRelatedNotes", t.HasNotes),
            TrueFalse("HasRelatedActivities", t.HasActivities),
            Flag("IsValidForQueue", t.IsValidForQueue));
        return new XElement("Entity", EntityName(schemaName, t.Label), new XElement("EntityInfo", info));
    }

    /// <summary>The <c>Name</c> of an <c>Entity</c>: the schema name with the display name the export writes as <c>LocalizedName</c> and <c>OriginalName</c>.</summary>
    private static XElement EntityName(string schemaName, string label) =>
        new("Name", new XAttribute("LocalizedName", label), new XAttribute("OriginalName", label), schemaName);

    /// <summary>The <c>True</c>/<c>False</c> text of a table setting as the export writes it (<c>HasRelatedNotes</c>, <c>HasRelatedActivities</c>).</summary>
    private static XElement? TrueFalse(string name, bool? value) => value is { } flag ? new XElement(name, flag ? "True" : "False") : null;

    /// <summary>
    /// The <c>Entity</c> element of <paramref name="t"/> for a definition resolved against an organization (X.15b): a table the
    /// organization already has is written as a shell, see <see cref="ExistingEntity"/>; any other as <see cref="Entity(AppDefinition, SchemaTable)"/>.
    /// </summary>
    internal static XElement Entity(ResolvedApp r, SchemaTable t)
    {
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(t);
        return r.ExistingTables.TryGetValue(t.Name, out var org) ? ExistingEntity(t, org) : Entity(r.Definition, t);
    }

    /// <summary>
    /// A table the organization has, in the shape pinned by <c>tests/fixtures/app-definitions/shapes-existing</c>: always the same five
    /// children of <c>EntityInfo</c> (the three label containers empty, so the organization's labels are never touched; the new
    /// <c>attributes</c> only; the organization's <c>OwnershipTypeMask</c>), none of the table's flags or primary name.
    /// </summary>
    private static XElement ExistingEntity(SchemaTable t, OrgTable org)
    {
        var info = new XElement("entity", new XAttribute("Name", org.SchemaName),
            new XElement("LocalizedNames"),
            new XElement("LocalizedCollectionNames"),
            new XElement("Descriptions"),
            new XElement("attributes", t.Columns.SelectMany(c => c.Type == SchemaColumnTypes.Money ? new[] { Column(t, c), MoneyBase(c) } : new[] { Column(t, c) })),
            new XElement("OwnershipTypeMask", OwnershipMask(org)));
        return new XElement("Entity", new XElement("Name", org.SchemaName), new XElement("EntityInfo", info));
    }

    /// <summary>Whether the ownership (as the Web API returns it) is one the writer can express; the resolver reports the others at the table.</summary>
    internal static bool OwnershipSupported(string ownershipType) => ownershipType is "UserOwned" or "TeamOwned" or "OrganizationOwned" or "BusinessOwned" or "BusinessParented";

    // Defensive: the resolver refuses an unsupported ownership before any writer runs.
    private static string OwnershipMask(OrgTable org) => org.OwnershipType switch
    {
        "UserOwned" => "UserOwned",
        "TeamOwned" => "TeamOwned",
        "OrganizationOwned" => "OrgOwned",
        "BusinessOwned" => "BusinessOwned",
        "BusinessParented" => "BusinessParented",
        var other => throw new NotSupportedException($"The table '{org.LogicalName}' has the ownership '{other}', which app definitions do not support."),
    };

    private static XElement? Flag(string name, bool? value) => value is { } flag ? new XElement(name, flag ? "1" : "0") : null;

    /// <summary>The <c>EntityRelationships</c> element: one one-to-many relationship per lookup column of the definition.</summary>
    internal static XElement Relationships(AppDefinition d) => Relationships(AppResolver.Offline(d));

    /// <summary>The <c>EntityRelationships</c> element: the lookups the definition adds, also those of an existing table and those to an organization's table.</summary>
    internal static XElement Relationships(ResolvedApp resolved)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        var d = resolved.Definition;
        return new XElement("EntityRelationships",
            d.Schema.Tables.SelectMany(t => t.Columns.Where(c => c.Type == SchemaColumnTypes.Lookup).Select(c => Relationship(t, c))));
    }

    /// <summary>The <c>optionsets</c> element: the global choices of the definition.</summary>
    internal static XElement OptionSets(AppDefinition d)
    {
        ArgumentNullException.ThrowIfNull(d);
        return new XElement("optionsets", d.Schema.Choices.Select(c =>
            new XElement("optionset", new XAttribute("Name", c.Name.ToLowerInvariant()),
                new XAttribute("localizedName", c.Label ?? c.Name), new XAttribute("description", c.Description ?? ""),
                new XElement("OptionSetType", "picklist"),
                new XElement("IsGlobal", "1"),
                Labels("displaynames", "displayname", c.Label ?? c.Name),
                LabelsOrEmpty("Descriptions", "Description", c.Description ?? ""),
                Options(c.Options))));
    }

    private static XElement Relationship(SchemaTable table, SchemaColumn column)
    {
        var target = column.Target!.ToLowerInvariant();
        var name = AppYaml.RelationshipName(table.Name, column.Name, column.Target!).ToLowerInvariant();
        return new XElement("EntityRelationship",
            new XAttribute("Name", name),
            new XElement("EntityRelationshipType", "OneToMany"),
            new XElement("IsHierarchical", "0"),
            new XElement("ReferencingEntityName", table.Name.ToLowerInvariant()),
            new XElement("ReferencedEntityName", target),
            new XElement("ReferencingAttributeName", column.Name.ToLowerInvariant()),
            new XElement("CascadeAssign", "NoCascade"),
            new XElement("CascadeDelete", "RemoveLink"),
            new XElement("CascadeArchive", "NoCascade"),
            new XElement("CascadeReparent", "NoCascade"),
            new XElement("CascadeShare", "NoCascade"),
            new XElement("CascadeUnshare", "NoCascade"),
            new XElement("CascadeRollupView", "NoCascade"),
            new XElement("RelationshipDescription", LabelsOrEmpty("Descriptions", "Description", "")),
            // The navigation property names the metadata gives the relationship (the lookup column, the relationship), written so the file says them.
            new XElement("EntityRelationshipRoles",
                new XElement("EntityRelationshipRole", new XElement("NavigationPropertyName", column.Name.ToLowerInvariant()), new XElement("RelationshipRoleType", "1")),
                new XElement("EntityRelationshipRole", new XElement("NavigationPropertyName", name), new XElement("RelationshipRoleType", "0"))));
    }

    private static XElement PrimaryName(SchemaPrimaryName p)
    {
        var maxLength = p.MaxLength ?? 100;
        var attribute = Attribute(p.SchemaName ?? p.Name, p.Name, "nvarchar", "required", PrimaryNameMask, p.AutoNumberFormat,
            new XElement("Format", "text"),
            new XElement("MaxLength", Text(maxLength)),
            new XElement("Length", Text(maxLength * 2)));
        return AddLabels(attribute, p.Label ?? p.Name, p.Description);
    }

    private static XElement Column(SchemaTable table, SchemaColumn c)
    {
        if (c.Calculated is not null || c.Rollup is not null || c.Formula is not null || c.Primary is not null
            || c.MaxSizeInKB is not null || c.CanStoreFullImage is not null)
            throw new NotSupportedException(
                $"The column '{table.Name}.{c.Name}' uses calculated, rollup, formula, primary, maxSizeInKB or canStoreFullImage, which is not supported in app definitions yet.");
        var label = c.Label ?? c.Name;
        object?[] specific = c.Type switch
        {
            SchemaColumnTypes.String => [new XElement("Format", "text"), new XElement("MaxLength", Text(c.MaxLength ?? 100)),
                new XElement("Length", Text((c.MaxLength ?? 100) * 2))],
            SchemaColumnTypes.Memo => [new XElement("Format", "textarea"), new XElement("MaxLength", Text(c.MaxLength ?? 2000))],
            SchemaColumnTypes.Int => [new XElement("Format", "none"), new XElement("MinValue", "-2147483648"), new XElement("MaxValue", "2147483647")],
            SchemaColumnTypes.Decimal => [new XElement("MinValue", "-100000000000"), new XElement("MaxValue", "100000000000"),
                new XElement("Accuracy", Text(c.Precision ?? 2))],
            SchemaColumnTypes.Money => [new XElement("MinValue", "-922337203685477"), new XElement("MaxValue", "922337203685477"),
                new XElement("Accuracy", "2"), new XElement("AccuracySource", "2")],
            SchemaColumnTypes.Bool => [new XElement("AppDefaultValue", "0"), BooleanOptionSet(table, c, label)],
            SchemaColumnTypes.DateTime => [new XElement("Format", "datetime"), new XElement("Behavior", "1")],
            SchemaColumnTypes.Choice => [new XElement("AppDefaultValue", "-1"), ChoiceSet(table, c, label)],
            SchemaColumnTypes.Lookup => [new XElement("LookupTypes")],
            _ => throw new NotSupportedException($"The column '{table.Name}.{c.Name}' has the type '{c.Type}', which app definitions do not support yet."),
        };
        var attribute = Attribute(c.SchemaName ?? c.Name, c.Name, TypeName(c.Type), "none", DefaultMask, c.Type == SchemaColumnTypes.String ? c.AutoNumberFormat : null, specific);
        return AddLabels(attribute, label, c.Description);
    }

    private static string TypeName(string type) => type switch
    {
        SchemaColumnTypes.String => "nvarchar",
        SchemaColumnTypes.Memo => "ntext",
        SchemaColumnTypes.Int => "int",
        SchemaColumnTypes.Decimal => "decimal",
        SchemaColumnTypes.Money => "money",
        SchemaColumnTypes.Bool => "bit",
        SchemaColumnTypes.DateTime => "datetime",
        SchemaColumnTypes.Choice => "picklist",
        _ => "lookup",
    };

    /// <summary>
    /// The common head of an <c>attribute</c> (up to <c>AutoNumberFormat</c>) followed by the type specific elements. The elements after
    /// <c>IsCustomField</c> are the ones the export writes for every column (auditing, secured, source type, auto number format).
    /// </summary>
    private static XElement Attribute(string schemaName, string logicalName, string type, string requiredLevel, string mask, string? autoNumber, params object?[] specific) =>
        new("attribute", new XAttribute("PhysicalName", schemaName),
            new XElement("Type", type),
            new XElement("Name", schemaName.ToLowerInvariant()),
            new XElement("LogicalName", logicalName.ToLowerInvariant()),
            new XElement("RequiredLevel", requiredLevel),
            new XElement("DisplayMask", mask),
            new XElement("ValidForUpdateApi", "1"),
            new XElement("ValidForReadApi", "1"),
            new XElement("ValidForCreateApi", "1"),
            new XElement("IsCustomField", "1"),
            new XElement("IsAuditEnabled", "1"),
            new XElement("IsSecured", "0"),
            new XElement("SourceType", "0"),
            new XElement("AutoNumberFormat", autoNumber ?? ""),
            specific);

    /// <summary>Adds the <c>displaynames</c> and <c>Descriptions</c> (empty when there is none) at the end of an attribute.</summary>
    private static XElement AddLabels(XElement attribute, string label, string? description)
    {
        attribute.Add(Labels("displaynames", "displayname", label), LabelsOrEmpty("Descriptions", "Description", description ?? ""));
        return attribute;
    }

    /// <summary>The <c>_base</c> companion of a money column: what the import creates with it, as the export writes it.</summary>
    private static XElement MoneyBase(SchemaColumn money)
    {
        var schemaName = (money.SchemaName ?? money.Name) + "_Base";
        var label = (money.Label ?? money.Name) + " (Base)";
        return SystemColumns.Attribute(schemaName, "money", "none", SystemColumns.DefaultMask, imeMode: true, updateApi: false, createApi: false, custom: true, audit: false,
            [new XElement("MinValue", "-922337203685477"), new XElement("MaxValue", "922337203685477"), new XElement("Accuracy", "4"), new XElement("AccuracySource", "2")],
            label);
    }

    private static XElement ChoiceSet(SchemaTable table, SchemaColumn c, string label)
    {
        if (c.Choice is { } global) return new XElement("OptionSetName", global.ToLowerInvariant());
        return new XElement("optionset", new XAttribute("Name", $"{table.Name}_{c.Name}".ToLowerInvariant()),
            new XElement("OptionSetType", "picklist"),
            new XElement("IsGlobal", "0"),
            Labels("displaynames", "displayname", label),
            LabelsOrEmpty("Descriptions", "Description", ""),
            Options(c.Options ?? []));
    }

    private static XElement BooleanOptionSet(SchemaTable table, SchemaColumn c, string label) =>
        new("optionset", new XAttribute("Name", $"{table.Name}_{c.Name}".ToLowerInvariant()),
            new XElement("OptionSetType", "bit"),
            Labels("displaynames", "displayname", label),
            LabelsOrEmpty("Descriptions", "Description", ""),
            new XElement("options",
                new XElement("option", new XAttribute("value", "1"), new XAttribute("ExternalValue", ""), Labels("labels", "label", "Yes")),
                new XElement("option", new XAttribute("value", "0"), new XAttribute("ExternalValue", ""), Labels("labels", "label", "No"))));

    private static XElement Options(IEnumerable<SchemaOption> options) =>
        new("options", options.Select(o => new XElement("option", new XAttribute("value", Text(o.Value)), new XAttribute("ExternalValue", ""),
            Labels("labels", "label", o.Label))));

    /// <summary>The labels, or the empty container when there is no text (the export writes <c>&lt;Descriptions/&gt;</c> for no description).</summary>
    private static XElement LabelsOrEmpty(string container, string item, string? text) =>
        string.IsNullOrEmpty(text) ? new XElement(container) : Labels(container, item, text);

    private static XElement Labels(string container, string item, string? text) =>
        new(container, new XElement(item, new XAttribute("description", text ?? ""), new XAttribute("languagecode", Language)));

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
}
