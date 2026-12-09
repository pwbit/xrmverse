using System.Globalization;
using System.Xml.Linq;

namespace Xrmd.Schema.Apps;

/// <summary>
/// The forms and views of a table of an app definition as solution XML (X.15a): the <c>FormXml</c> and <c>SavedQueries</c> elements
/// of the table's <c>Entity</c> in <c>customizations.xml</c>, in the shape pinned by <c>tests/fixtures/app-definitions/shapes</c>.
/// </summary>
/// <remarks>
/// Ids are <see cref="AppIds.Of"/> of the publisher prefix, written <c>Guid.ToString("B")</c>. Keys (table names lower case):
/// <list type="bullet">
/// <item>form: kind <c>form</c>, <c>{table}|main</c> and <c>{table}|quick</c>;</item>
/// <item>tab, section, cell: kind <c>form</c>, <c>{table}|{main|quick}|tab{n}</c>, <c>{table}|{main|quick}|tab{n}|section{m}</c>,
/// <c>{table}|{main|quick}|tab{n}|section{m}|{field}</c> (n, m counted from 1; a subgrid cell uses the field <c>subgrid</c>);</item>
/// <item>view: kind <c>view</c>, <c>{table}|{view name}</c> (lower-cased by <see cref="AppIds"/>);</item>
/// <item>generated views: kind <c>view-generated</c>, <c>{table}|quickfind</c>, <c>{table}|lookup</c>, <c>{table}|associated</c>.
/// The kind differs from the user views, so a user view can never collide with them, whatever its name (the reader allows any
/// character in a view name, also <c>#</c>).</item>
/// </list>
/// </remarks>
internal static class AppFormXml
{
    private const string Language = "1033";

    // Fixed control-type constants (ledger x15a-shapes.md). The classids of the field controls and of the subgrid are the ones of
    // ui/src/parsers/controlClass.ts (CLASS_ID), the table the form parser of the UI reads: text, memo, choice, lookup, dateTime, money and
    // decimal are confirmed there against fixtures; integer, twoOptions and the subgrid are the entries it lists as from memory or
    // confirmed by an export. Keep the two in step.
    private const string TextControl = "{4273EDBD-AC1D-40d3-9FB2-095C621B552D}";
    private const string ChoiceControl = "{3EF39988-22BB-4f0b-BBBE-64B5A3748AEE}";
    private const string LookupControl = "{270BD3DB-D9AF-4782-9025-509E298DEC0A}";
    private const string WholeNumberControl = "{C6D124CA-7EDA-4a60-AEA9-7FB8D318B68F}";
    private const string DecimalControl = "{C3EFE0C3-0EC6-42be-8349-CBD9079DFD8E}";
    private const string MoneyControl = "{533B9E00-756B-4312-95A0-DC888637AC78}";
    private const string TwoOptionsControl = "{67FAC785-CD58-4f9f-ABB3-4B7DDC6ED5ED}";
    private const string DateTimeControl = "{5B773807-9FB2-42db-97C3-7A91EFF8ADFF}";
    private const string MemoControl = "{E0DECE4B-6FC8-4a8f-A065-082708572369}";
    private const string SubgridControl = "{E7A81278-8635-4d9e-8D4D-59480B391C5B}";

    /// <summary>The <c>FormXml</c> element of <paramref name="t"/>: its main form and its quick create form, those the definition has.</summary>
    internal static XElement Forms(AppDefinition d, SchemaTable t, IReadOnlyDictionary<(string Table, string View), OrgViewUse>? orgViews = null, bool existing = false)
    {
        ArgumentNullException.ThrowIfNull(d);
        ArgumentNullException.ThrowIfNull(t);
        var result = new XElement("FormXml");
        if (!d.Ui.TryGetValue(t.Name, out var ui)) return result;
        if (ui.Main is { } main)
            result.Add(new XElement("forms", new XAttribute("type", "main"), SystemForm(d, t, "main", main.Tabs, main.Id, orgViews, existing)));
        if (ui.QuickCreate is { } quick)
            result.Add(new XElement("forms", new XAttribute("type", "quickCreate"),
                SystemForm(d, t, "quick", [new AppTab(t.Label, [new AppSection(t.Label, 1, quick.Fields, null)])], quick.Id, orgViews, existing)));
        return result;
    }

    /// <summary>
    /// The <c>SavedQueries</c> element of <paramref name="t"/>: its public views (the first is the default) followed by the generated
    /// quick find, lookup and associated views (for a table the organization has, <paramref name="existing"/>: only the definition's views, none of them the default).
    /// </summary>
    internal static XElement Views(AppDefinition d, SchemaTable t, string? primaryId = null, bool existing = false)
    {
        ArgumentNullException.ThrowIfNull(d);
        ArgumentNullException.ThrowIfNull(t);
        var prefix = Prefix(d);
        var table = t.Name.ToLowerInvariant();
        var id = primaryId ?? table + "id";
        var plural = string.IsNullOrEmpty(t.PluralLabel) ? t.Label : t.PluralLabel;
        var primary = t.PrimaryName.Name.ToLowerInvariant();
        var views = d.Ui.TryGetValue(t.Name, out var ui) ? ui.Views : [];
        var generated = ui?.GeneratedViewIds;
        var queries = new List<XElement>();
        for (var i = 0; i < views.Count; i++)
        {
            var v = views[i];
            queries.Add(SavedQuery(table, id, primary, v.Name, AppIds.Resolve(v.Id, prefix, "view", $"{table}|{v.Name}"), 0, false, i == 0 && !existing,
                v.Columns.Select(c => c.ToLowerInvariant()).ToList(), v.Filter, v.Sort, null));
        }
        // A table the organization has keeps its own default, quick find, lookup and associated views (shapes-existing): only the definition's views are added.
        if (existing) return new XElement("SavedQueries", new XElement("savedqueries", queries));
        queries.Add(SavedQuery(table, id, primary, $"Quick Find Active {plural}", AppIds.Resolve(generated?.QuickFind, prefix, "view-generated", $"{table}|quickfind"), 4, true, true,
            [primary], [], [], primary));
        queries.Add(SavedQuery(table, id, primary, $"{plural} Lookup View", AppIds.Resolve(generated?.Lookup, prefix, "view-generated", $"{table}|lookup"), 64, false, true,
            [primary], [], [], null));
        queries.Add(SavedQuery(table, id, primary, $"{plural} Associated View", AppIds.Resolve(generated?.Associated, prefix, "view-generated", $"{table}|associated"), 2, false, true,
            [primary], [], [], null));
        return new XElement("SavedQueries", new XElement("savedqueries", queries));
    }

    // ---------------------------------------------------------------- forms

    private static XElement SystemForm(AppDefinition d, SchemaTable t, string kind, IReadOnlyList<AppTab> tabs, Guid? givenId, IReadOnlyDictionary<(string Table, string View), OrgViewUse>? orgViews, bool existing = false)
    {
        var prefix = Prefix(d);
        var table = t.Name.ToLowerInvariant();
        var key = $"{table}|{kind}";
        return new XElement("systemform",
            new XElement("formid", Braced(AppIds.Resolve(givenId, prefix, "form", key))),
            new XElement("form",
                new XElement("tabs", tabs.Select((tab, n) => Tab(d, t, key, tab, n + 1, orgViews)))),
            // The form of a table the organization has is named after the solution too: the form switcher would otherwise list two forms of the same name.
            Labels("LocalizedNames", "LocalizedName", existing ? $"{t.Label} ({d.Solution.DisplayName})" : t.Label));
    }

    private static XElement Tab(AppDefinition d, SchemaTable t, string formKey, AppTab tab, int n, IReadOnlyDictionary<(string Table, string View), OrgViewUse>? orgViews)
    {
        var tabKey = $"{formKey}|tab{n}";
        return new XElement("tab", new XAttribute("id", Braced(AppIds.Of(Prefix(d), "form", tabKey))), new XAttribute("verticallayout", "true"),
            Labels("labels", "label", tab.Label),
            new XElement("columns", new XElement("column", new XAttribute("width", "100%"),
                new XElement("sections", tab.Sections.Select((s, m) => Section(d, t, tabKey, s, m + 1, orgViews))))));
    }

    private static XElement Section(AppDefinition d, SchemaTable t, string tabKey, AppSection section, int m, IReadOnlyDictionary<(string Table, string View), OrgViewUse>? orgViews)
    {
        var prefix = Prefix(d);
        var sectionKey = $"{tabKey}|section{m}";
        var element = new XElement("section", new XAttribute("id", Braced(AppIds.Of(prefix, "form", sectionKey))),
            new XAttribute("showlabel", "false"), new XAttribute("showbar", "false"));
        // Dataverse writes one digit per column ("11" for two); a single column has no attribute, as in the fixture.
        if (section.Columns > 1) element.Add(new XAttribute("columns", new string('1', section.Columns)));
        element.Add(Labels("labels", "label", section.Label));
        var rows = new XElement("rows");
        if (section.Subgrid is { } subgrid)
            rows.Add(new XElement("row", SubgridCell(d, $"{sectionKey}|subgrid", subgrid, orgViews)));
        else
            for (var i = 0; i < section.Fields.Count; i += Math.Max(1, section.Columns))
                rows.Add(new XElement("row", section.Fields.Skip(i).Take(Math.Max(1, section.Columns)).Select(f => FieldCell(d, t, sectionKey, f))));
        element.Add(rows);
        return element;
    }

    private static XElement FieldCell(AppDefinition d, SchemaTable t, string sectionKey, string field)
    {
        var name = field.ToLowerInvariant();
        return new XElement("cell", new XAttribute("id", Braced(AppIds.Of(Prefix(d), "form", $"{sectionKey}|{name}"))),
            Labels("labels", "label", FieldLabel(t, field)),
            new XElement("control", new XAttribute("id", name), new XAttribute("classid", ClassId(t, field)), new XAttribute("datafieldname", name)));
    }

    private static XElement SubgridCell(AppDefinition d, string key, AppSubgrid subgrid, IReadOnlyDictionary<(string Table, string View), OrgViewUse>? orgViews)
    {
        var target = subgrid.Table.ToLowerInvariant();
        var targetTable = d.Schema.Tables.FirstOrDefault(x => string.Equals(x.Name, subgrid.Table, StringComparison.OrdinalIgnoreCase));
        // A view the definition defines has the id built from its name as written there; any other is a view of the organization, whose id the resolver read.
        var defined = targetTable is not null
            ? (d.Ui.TryGetValue(targetTable.Name, out var targetUi) ? targetUi.Views : []).FirstOrDefault(v => string.Equals(v.Name, subgrid.View, StringComparison.OrdinalIgnoreCase))
            : null;
        string viewId, plural;
        if (defined is not null)
        {
            viewId = Braced(AppIds.Resolve(defined.Id, Prefix(d), "view", $"{target}|{defined.Name}"));
            plural = string.IsNullOrEmpty(targetTable!.PluralLabel) ? targetTable.Label : targetTable.PluralLabel;
        }
        else
        {
            var org = orgViews is not null && orgViews.TryGetValue((subgrid.Table, subgrid.View), out var use) ? use
                : throw new NotSupportedException($"The subgrid shows the view '{subgrid.View}' of '{subgrid.Table}', which neither the definition nor the resolved organization holds.");
            viewId = Braced(org.Id);
            plural = targetTable is null ? org.TableLabel : string.IsNullOrEmpty(targetTable.PluralLabel) ? targetTable.Label : targetTable.PluralLabel;
        }
        return new XElement("cell", new XAttribute("id", Braced(AppIds.Of(Prefix(d), "form", key))),
            Labels("labels", "label", plural),
            new XElement("control", new XAttribute("id", $"subgrid_{subgrid.Relationship.ToLowerInvariant()}"), new XAttribute("classid", SubgridControl),
                new XElement("parameters",
                    new XElement("ViewId", viewId),
                    new XElement("IsUserView", "false"),
                    new XElement("RelationshipName", subgrid.Relationship.ToLowerInvariant()),
                    new XElement("TargetEntityType", target),
                    new XElement("ViewIds", viewId),
                    new XElement("EnableViewPicker", "false"),
                    new XElement("RecordsPerPage", "4"),
                    new XElement("AutoExpand", "Fixed"),
                    new XElement("EnableQuickFind", "false"),
                    new XElement("EnableJumpBar", "false"),
                    new XElement("ChartGridMode", "Grid"))));
    }

    private static string FieldLabel(SchemaTable t, string field)
    {
        if (string.Equals(field, t.PrimaryName.Name, StringComparison.OrdinalIgnoreCase)) return t.PrimaryName.Label ?? t.PrimaryName.Name;
        var column = t.Columns.FirstOrDefault(c => string.Equals(c.Name, field, StringComparison.OrdinalIgnoreCase));
        if (column?.Label is { } label) return label;
        // A system column (not in the definition, or an organization's column without a label): its display name, never its logical name.
        return SystemLabels.TryGetValue(field, out var system) ? system : column?.Name ?? field;
    }

    /// <summary>The display name of a system column (<c>ownerid</c>: Owner), or null for any other column.</summary>
    internal static string? SystemLabel(string column) => SystemLabels.TryGetValue(column, out var label) ? label : null;

    /// <summary>The display names of the system columns a form can show, as <see cref="SystemColumns"/> creates them.</summary>
    private static readonly Dictionary<string, string> SystemLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["createdby"] = "Created By",
        ["createdon"] = "Created On",
        ["exchangerate"] = "Exchange Rate",
        ["modifiedby"] = "Modified By",
        ["modifiedon"] = "Modified On",
        ["overriddencreatedon"] = "Record Created On",
        ["ownerid"] = "Owner",
        ["owningbusinessunit"] = "Owning Business Unit",
        ["owningteam"] = "Owning Team",
        ["owninguser"] = "Owning User",
        ["statecode"] = "Status",
        ["statuscode"] = "Status Reason",
        ["transactioncurrencyid"] = "Currency",
    };

    private static string ClassId(SchemaTable t, string field)
    {
        var column = t.Columns.FirstOrDefault(c => string.Equals(c.Name, field, StringComparison.OrdinalIgnoreCase));
        if (column is null)
            return field.ToLowerInvariant() switch
            {
                "statecode" or "statuscode" => ChoiceControl,
                "createdon" or "modifiedon" => DateTimeControl,
                "createdby" or "modifiedby" or "ownerid" => LookupControl,
                _ => TextControl, // the primary name
            };
        return column.Type switch
        {
            SchemaColumnTypes.Memo => MemoControl,
            SchemaColumnTypes.Int => WholeNumberControl,
            SchemaColumnTypes.Decimal => DecimalControl,
            SchemaColumnTypes.Money => MoneyControl,
            SchemaColumnTypes.Bool => TwoOptionsControl,
            SchemaColumnTypes.DateTime => DateTimeControl,
            SchemaColumnTypes.Choice => ChoiceControl,
            SchemaColumnTypes.Lookup => LookupControl,
            _ => TextControl,
        };
    }

    // ---------------------------------------------------------------- views

    private static XElement SavedQuery(string table, string idColumn, string primary, string name, Guid id, int queryType, bool quickFind, bool isDefault,
        IReadOnlyList<string> columns, IReadOnlyList<AppViewFilter> filters, IReadOnlyList<AppSort> sort, string? searchColumn)
    {
        var entity = new XElement("entity", new XAttribute("name", table),
            new XElement("attribute", new XAttribute("name", idColumn)),
            columns.Select(c => new XElement("attribute", new XAttribute("name", c))),
            sort.Select(s => new XElement("order", new XAttribute("attribute", s.Column.ToLowerInvariant()),
                new XAttribute("descending", s.Descending ? "true" : "false"))));
        if (filters.Count > 0)
            entity.Add(new XElement("filter", new XAttribute("type", "and"), filters.Select(Condition)));
        if (searchColumn is not null)
            entity.Add(new XElement("filter", new XAttribute("type", "and"),
                new XElement("filter", new XAttribute("type", "or"),
                    new XElement("condition", new XAttribute("attribute", searchColumn), new XAttribute("operator", "like"), new XAttribute("value", "{0}")))));
        if (columns.Count == 0) columns = [primary];
        return new XElement("savedquery",
            new XElement("isquickfindquery", quickFind ? "1" : "0"),
            new XElement("isdefault", isDefault ? "1" : "0"),
            new XElement("savedqueryid", Braced(id)),
            new XElement("layoutxml",
                new XElement("grid", new XAttribute("name", "resultset"), new XAttribute("jump", columns[0]), new XAttribute("select", "1"),
                    new XAttribute("icon", "1"), new XAttribute("preview", "1"),
                    new XElement("row", new XAttribute("name", "result"), new XAttribute("id", idColumn),
                        columns.Select((c, i) => new XElement("cell", new XAttribute("name", c), new XAttribute("width", i == 0 ? "300" : "100")))))),
            new XElement("querytype", queryType.ToString(CultureInfo.InvariantCulture)),
            new XElement("fetchxml", new XElement("fetch", new XAttribute("version", "1.0"), new XAttribute("mapping", "logical"), entity)),
            Labels("LocalizedNames", "LocalizedName", name));
    }

    private static XElement Condition(AppViewFilter f)
    {
        var condition = new XElement("condition", new XAttribute("attribute", f.Column.ToLowerInvariant()), new XAttribute("operator", f.Operator));
        switch (f.Operator)
        {
            case "in":
                condition.Add(f.Values.Select(v => new XElement("value", v)));
                break;
            case "null" or "not-null" or "eq-userid":
                break;
            default:
                condition.Add(new XAttribute("value", f.Values[0]));
                break;
        }
        return condition;
    }

    // ---------------------------------------------------------------- helpers

    private static string Prefix(AppDefinition d) => d.Solution.Publisher.Prefix;

    private static string Braced(Guid id) => id.ToString("B");

    private static XElement Labels(string container, string item, string text) =>
        new(container, new XElement(item, new XAttribute("description", text), new XAttribute("languagecode", Language)));
}
