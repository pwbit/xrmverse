using System.Xml.Linq;

namespace Xrmd.Schema.Apps;

/// <summary>
/// The model-driven app of an app definition as the <c>AppModuleSiteMaps</c> and <c>AppModules</c> elements of
/// <c>customizations.xml</c> (X.15a), in the shape pinned by <c>tests/fixtures/app-definitions/shapes</c>. The app module and its site
/// map are identified by the unique name of the app, as written in the solution.
/// </summary>
internal static class AppModuleXml
{
    private const string Language = "1033";

    /// <summary>The tables of the navigation, each once, in order of first appearance.</summary>
    internal static IReadOnlyList<string> Tables(AppDefinition d) =>
        d.App.Navigation.SelectMany(a => a.Groups).SelectMany(g => g.Tables).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The distinct defined roles of the app, in order of first mention.</summary>
    internal static IReadOnlyList<AppRole> Roles(AppDefinition d) =>
        d.App.Roles.Select(r => AppSecurityXml.Resolve(d, r)).DistinctBy(r => r.Name).ToList();

    /// <summary>The <c>AppModuleSiteMaps</c> element.</summary>
    internal static XElement SiteMaps(AppDefinition d) => SiteMaps(AppResolver.Offline(d));

    /// <summary>The <c>AppModuleSiteMaps</c> element of a resolved definition (an existing table is titled with the organization's collection name).</summary>
    internal static XElement SiteMaps(ResolvedApp resolved)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        var d = resolved.Definition;
        var prefix = d.Solution.Publisher.Prefix.ToLowerInvariant();
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string Unique(string id)
        {
            var candidate = id;
            for (var n = 2; !usedIds.Add(candidate); n++) candidate = id + n;
            return candidate;
        }

        var areas = d.App.Navigation.Select(area => new XElement("Area", new XAttribute("Id", Unique($"{prefix}_area")),
            Titles(area.Label),
            area.Groups.Select(group => new XElement("Group", new XAttribute("Id", Unique($"{prefix}_group")),
                Titles(group.Label),
                group.Tables.Select(table => new XElement("SubArea", new XAttribute("Id", Unique(table.ToLowerInvariant())),
                    new XAttribute("Entity", table.ToLowerInvariant()),
                    Titles(SubAreaTitle(resolved, table))))))));
        return new XElement("AppModuleSiteMaps", new XElement("AppModuleSiteMap",
            new XElement("SiteMapUniqueName", d.App.Name), new XElement("SiteMap", areas),
            // The name the import gives the site map (its unique name), written as the export does.
            new XElement("LocalizedNames", new XElement("LocalizedName", new XAttribute("description", d.App.Name), new XAttribute("languagecode", Language)))));
    }

    /// <summary>The <c>AppModules</c> element.</summary>
    internal static XElement Modules(AppDefinition d) => Modules(AppResolver.Offline(d));

    /// <summary>The <c>AppModules</c> element of a resolved definition: the role map holds the ids of defined roles and of the organization's roles.</summary>
    internal static XElement Modules(ResolvedApp resolved)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        var d = resolved.Definition;
        return new XElement("AppModules", new XElement("AppModule",
            new XElement("UniqueName", d.App.Name),
            new XElement("statecode", "0"),
            new XElement("statuscode", "1"),
            new XElement("FormFactor", "1"),
            new XElement("ClientType", "4"),
            new XElement("NavigationType", "0"),
            new XElement("AppModuleComponents",
                Tables(d).Select(t => new XElement("AppModuleComponent", new XAttribute("type", "1"), new XAttribute("schemaName", t.ToLowerInvariant()))),
                new XElement("AppModuleComponent", new XAttribute("type", "62"), new XAttribute("schemaName", d.App.Name))),
            new XElement("AppModuleRoleMaps",
                d.App.Roles.Select(r => AppSecurityXml.MapId(resolved, r)).Distinct()
                    .Select(id => new XElement("Role", new XAttribute("id", id.ToString("B"))))),
            new XElement("LocalizedNames", new XElement("LocalizedName",
                new XAttribute("description", d.App.DisplayName), new XAttribute("languagecode", Language)))));
    }

    private static string SubAreaTitle(ResolvedApp resolved, string table)
    {
        var d = resolved.Definition;
        if (resolved.ExistingTables.TryGetValue(table, out var org)) return org.CollectionName ?? org.DisplayName;
        var t = d.Schema.Tables.FirstOrDefault(x => x.Name.Equals(table, StringComparison.OrdinalIgnoreCase));
        if (t is null) return table;
        return string.IsNullOrEmpty(t.PluralLabel) ? t.Label : t.PluralLabel;
    }

    private static XElement Titles(string title) =>
        new("Titles", new XElement("Title", new XAttribute("LCID", Language), new XAttribute("Title", title)));
}
