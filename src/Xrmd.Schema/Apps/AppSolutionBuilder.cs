using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Schema.Apps;

/// <summary>
/// Builds the unmanaged solution of an app definition (X.15a): <c>solution.xml</c> and <c>customizations.xml</c> in the shape pinned
/// by <c>tests/fixtures/app-definitions/shapes</c>, as a zip the importer accepts or as the unpacked source folder.
/// The same definition always gives the same bytes.
/// </summary>
public static class AppSolutionBuilder
{
    private const string Language = "1033";

    private static readonly DateTimeOffset Timestamp = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private const string ContentTypes =
        """<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="xml" ContentType="application/octet-stream" /></Types>""";

    /// <summary>
    /// The solution zip: <c>[Content_Types].xml</c>, <c>solution.xml</c>, <c>customizations.xml</c>, in this order. For a definition with
    /// existing tables or references (X.15b) use <see cref="Zip(ResolvedApp)"/>.
    /// </summary>
    /// <exception cref="AppDefinitionException">The definition needs the organization (<c>--profile</c>).</exception>
    public static byte[] Zip(AppDefinition d)
    {
        ArgumentNullException.ThrowIfNull(d);
        return Zip(AppResolver.Offline(d));
    }

    /// <summary>The solution zip of a definition resolved against an organization (X.15b); the same definition and organization always give the same bytes.</summary>
    public static byte[] Zip(ResolvedApp r)
    {
        ArgumentNullException.ThrowIfNull(r);
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(archive, "[Content_Types].xml", XDocument.Parse(ContentTypes));
            Add(archive, "solution.xml", Solution(r));
            Add(archive, "customizations.xml", Customizations(r));
        }
        return buffer.ToArray();
    }

    /// <summary>The files of the unpacked source folder of the solution (<see cref="SolutionUnpacker.Unpack"/> of <see cref="Zip(AppDefinition)"/>).</summary>
    public static SourceFiles Folder(AppDefinition d) => SolutionUnpacker.Unpack(Zip(d));

    /// <summary>The files of the unpacked source folder of a resolved definition.</summary>
    public static SourceFiles Folder(ResolvedApp r) => SolutionUnpacker.Unpack(Zip(r));

    private static void Add(ZipArchive archive, string name, XDocument document)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        entry.LastWriteTime = Timestamp;
        using var stream = entry.Open();
        using var writer = XmlWriter.Create(stream, new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = true,
            IndentChars = "  ",
            NewLineChars = "\n",
            NewLineHandling = NewLineHandling.Replace,
        });
        document.Save(writer);
    }

    private static XDocument Solution(ResolvedApp r)
    {
        var d = r.Definition;
        var s = d.Solution;
        var roots = new List<XElement>();
        // An existing table the solution holds whole keeps behavior 0 (X.15c: an import never turns the solution's own table into a shell);
        // any other (behavior 1, or a table the solution does not hold yet) is written as 2 (shell): the solution adds to a
        // table it did not create and never owns the table's other columns (ledger x15a-shapes.md, "Existing tables").
        roots.AddRange(d.Schema.Tables.Select(t => r.ExistingTables.ContainsKey(t.Name)
            ? new XElement("RootComponent", new XAttribute("type", "1"), new XAttribute("schemaName", t.Name.ToLowerInvariant()),
                new XAttribute("behavior", r.ExistingBehavior(t.Name).ToString(System.Globalization.CultureInfo.InvariantCulture)))
            : Root("1", "schemaName", t.Name.ToLowerInvariant())));
        roots.AddRange(d.Schema.Choices.Select(c => Root("9", "schemaName", c.Name.ToLowerInvariant())));
        roots.AddRange(d.Roles.Select(r => Root("20", "id", AppSecurityXml.RoleId(d, r.Name).ToString("B"))));
        // The site map of the app is a component of the solution too (the import creates it with the app module).
        roots.Add(Root("62", "schemaName", d.App.Name));
        roots.Add(Root("80", "schemaName", d.App.Name));
        // In the order of an export: by type, then by key (the schema name, or the id).
        static string Key(XElement root) => ((string?)root.Attribute("schemaName") ?? ((string?)root.Attribute("id"))!.Trim('{', '}'));
        roots = roots.OrderBy(x => int.Parse((string)x.Attribute("type")!, System.Globalization.CultureInfo.InvariantCulture))
            .ThenBy(Key, StringComparer.OrdinalIgnoreCase).ToList();
        return new XDocument(new XElement("ImportExportXml", new XAttribute("languagecode", Language),
            new XElement("SolutionManifest",
                new XElement("UniqueName", s.Name),
                Names(s.DisplayName),
                new XElement("Descriptions"),
                new XElement("Version", s.Version),
                new XElement("Managed", "0"),
                new XElement("Publisher",
                    new XElement("UniqueName", s.Publisher.UniqueName),
                    Names(s.Publisher.DisplayName),
                    new XElement("CustomizationPrefix", s.Publisher.Prefix),
                    new XElement("CustomizationOptionValuePrefix", s.Publisher.OptionValuePrefix.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                new XElement("RootComponents", roots),
                // Nothing is missing in a solution that holds all it needs; what the organization lacks is the organization's own (see BuildApp).
                new XElement("MissingDependencies"))));
    }

    private static XDocument Customizations(ResolvedApp r)
    {
        var d = r.Definition;
        var effective = Effective(r);
        var entities = d.Schema.Tables.Select((t, i) =>
        {
            var entity = AppEntityXml.Entity(r, t);
            // Forms and views read the organization's names and columns of an existing table (labels, primary name, the types of its columns).
            var existing = r.ExistingTables.TryGetValue(t.Name, out var org);
            // A table without forms has no FormXml node (as in the export). The forms of a table the solution holds whole (behavior 0) are
            // the solution's own and named after the table; those of a table another solution holds are named after this solution too.
            var forms = AppFormXml.Forms(effective, effective.Schema.Tables[i], r.OrganizationViews, existing && r.ExistingBehavior(t.Name) != 0);
            if (forms.HasElements) entity.Add(forms);
            entity.Add(AppFormXml.Views(effective, effective.Schema.Tables[i], org?.PrimaryIdAttribute, existing));
            // The ribbon the export writes for a table without customizations; a table the organization has keeps its own (never written).
            if (!existing) entity.Add(EmptyRibbon());
            return entity;
        });
        // The root nodes in the order of an export, the ones the definition has nothing for empty (as the export writes them).
        var root = new XElement("ImportExportXml",
            new XElement("Entities", entities),
            AppSecurityXml.Roles(r),
            new XElement("Workflows"),
            new XElement("FieldSecurityProfiles"),
            new XElement("Templates"),
            new XElement("EntityMaps"),
            AppEntityXml.Relationships(r),
            new XElement("OrganizationSettings"),
            AppEntityXml.OptionSets(d),
            new XElement("CustomControls"),
            new XElement("SolutionPluginAssemblies"),
            new XElement("SdkMessageProcessingSteps"),
            new XElement("WebResources"),
            AppModuleXml.SiteMaps(r),
            AppModuleXml.Modules(r));
        // The languages of the file: its base language and every language of a label written.
        var languages = root.Descendants().Attributes("languagecode").Select(a => a.Value).Append(Language)
            .Select(v => int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var code) ? code : (int?)null)
            .OfType<int>().Distinct().Order();
        root.Add(new XElement("Languages", languages.Select(code => new XElement("Language", code.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
        return new XDocument(root);
    }

    /// <summary>The ribbon of a table without ribbon customizations, as the export writes it.</summary>
    private static XElement EmptyRibbon() => new("RibbonDiffXml",
        new XElement("CustomActions"),
        new XElement("Templates", new XElement("RibbonTemplates", new XAttribute("Id", "Mscrm.Templates"))),
        new XElement("CommandDefinitions"),
        new XElement("RuleDefinitions", new XElement("TabDisplayRules"), new XElement("DisplayRules"), new XElement("EnableRules")),
        new XElement("LocLabels"));

    /// <summary>
    /// The definition with each existing table described as the organization has it (display and collection name, primary name, the types of
    /// its columns next to the new ones), for the form and view writers, which know nothing else about the table.
    /// </summary>
    private static AppDefinition Effective(ResolvedApp r)
    {
        var d = r.Definition;
        if (r.ExistingTables.Count == 0) return d;
        var tables = new SchemaDocument { Publisher = d.Schema.Publisher, Solution = d.Schema.Solution };
        foreach (var c in d.Schema.Choices) tables.Choices.Add(c);
        foreach (var t in d.Schema.Tables)
        {
            if (!r.ExistingTables.TryGetValue(t.Name, out var org)) { tables.Tables.Add(t); continue; }
            var effective = new SchemaTable
            {
                Name = t.Name,
                Label = org.DisplayName,
                PluralLabel = org.CollectionName ?? org.DisplayName,
                // The organization's display name of a column labels its form cells, as a definition column's label does (its logical name without one).
                PrimaryName = new SchemaPrimaryName
                {
                    Name = org.PrimaryNameAttribute,
                    Label = org.Columns.TryGetValue(org.PrimaryNameAttribute, out var primary) && primary.DisplayName is { } primaryLabel ? primaryLabel : org.PrimaryNameAttribute,
                },
            };
            foreach (var c in t.Columns) effective.Columns.Add(c);
            foreach (var c in org.Columns.Values)
                if (AppAttributeTypes.Control(c.Type) is { } type && !effective.Columns.Any(x => x.Name.Equals(c.LogicalName, StringComparison.OrdinalIgnoreCase)))
                    effective.Columns.Add(new SchemaColumn { Name = c.LogicalName, Type = type, Label = c.DisplayName ?? AppFormXml.SystemLabel(c.LogicalName) ?? c.LogicalName });
            tables.Tables.Add(effective);
        }
        return d with { Schema = tables };
    }

    private static XElement Root(string type, string key, string value) =>
        new("RootComponent", new XAttribute("type", type), new XAttribute(key, value), new XAttribute("behavior", "0"));

    private static XElement Names(string name) =>
        new("LocalizedNames", new XElement("LocalizedName", new XAttribute("description", name), new XAttribute("languagecode", Language)));
}
