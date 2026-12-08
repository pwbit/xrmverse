using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Schema.Apps;

/// <summary>
/// The components of an app's solution folder (the X.13 source layout) and their digests, the basis of drift detection and of the
/// three-way sync (X.15c). Keys are lower case: <c>choice:{name}</c>, <c>table:{table}</c> (the table's settings without its
/// attributes), <c>column:{table}.{column}</c>, <c>form:{table}|main</c>, <c>form:{table}|quickcreate</c>, <c>view:{table}|{view name}</c>,
/// <c>generated-view:{table}|quickfind</c>, <c>|lookup</c>, <c>|associated</c> (generated views: <c>querytype</c> 4, 64 and 2 with
/// <c>isdefault</c> 1; the order of a view's own elements and a missing <c>isquickfindquery</c>, read as 0, do not change its digest), <c>role:{name}</c>, <c>app:{name}</c> and <c>sitemap:{name}</c>. A colliding key gets <c>#{id}</c> (see <see cref="Elements"/>). Not components, and ignored: <c>Other/*</c>,
/// the tables' <c>RibbonDiff.xml</c> and any other file. The input is expected to be normalized (<see cref="AppExportNormalizer"/>).
/// </summary>
public static class AppComponents
{
    /// <summary>The digest of each component: <c>sha256:</c> and the lower-case hex of the canonical XML (no layout ids).</summary>
    public static IReadOnlyDictionary<string, string> Digests(SourceFiles normalized)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, element) in Elements(normalized))
            result[key] = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(element.ToString(SaveOptions.DisableFormatting)))).ToLowerInvariant();
        return result;
    }

    /// <summary>
    /// The element of each component (layout ids removed), by the keys of <see cref="Digests"/>. Two components with the same key are
    /// never dropped: the first in id order (<c>formid</c>, <c>savedqueryid</c>, the role id, the file name of a choice or an app)
    /// keeps the key and each other one gets <c>#{id}</c> appended (the id as lower-case <c>D</c> text).
    /// </summary>
    public static IReadOnlyDictionary<string, XElement> Elements(SourceFiles normalized) =>
        new SortedDictionary<string, XElement>(Keyed(normalized).ToDictionary(c => c.Key, c => c.Value.Element, StringComparer.Ordinal), StringComparer.Ordinal);

    /// <summary>The file each component of <see cref="Elements"/> comes from (a table's settings and its columns share the table's <c>Entity.xml</c>), by the same keys.</summary>
    public static IReadOnlyDictionary<string, string> Paths(SourceFiles normalized) =>
        Keyed(normalized).ToDictionary(c => c.Key, c => c.Value.Path, StringComparer.Ordinal);

    private static SortedDictionary<string, (XElement Element, string Path)> Keyed(SourceFiles normalized)
    {
        ArgumentNullException.ThrowIfNull(normalized);
        var found = new List<(string Key, string Id, string Path, XElement Element)>();
        foreach (var path in normalized.Keys.OrderBy(p => p, StringComparer.Ordinal))
        {
            var parts = path.Split('/');
            if (!path.EndsWith(".xml", StringComparison.Ordinal)) continue;
            switch (parts)
            {
                case ["Entities", var table, "Entity.xml"]:
                    AddTable(found, Load(normalized, path), path, table);
                    break;
                case ["Entities", var table, "FormXml", var type, _]:
                {
                    var form = Form(Load(normalized, path));
                    found.Add(($"form:{table.ToLowerInvariant()}|{type.ToLowerInvariant()}", IdText((string?)form.Element("formid"), path), path, form));
                    break;
                }
                case ["Entities", var table, "SavedQueries", _]:
                {
                    var view = View(Load(normalized, path), out var key);
                    found.Add(($"{key.Prefix}:{table.ToLowerInvariant()}|{key.Name}", IdText((string?)view.Element("savedqueryid"), path), path, view));
                    break;
                }
                case ["OptionSets", var file]:
                {
                    var root = Load(normalized, path).Root!;
                    found.Add(("choice:" + Lower(root.Attribute("Name")), file.ToLowerInvariant(), path, root));
                    break;
                }
                case ["Roles", _]:
                {
                    var root = Load(normalized, path).Root!;
                    found.Add(("role:" + Lower(root.Attribute("name")), IdText((string?)root.Attribute("id"), path), path, root));
                    break;
                }
                case ["AppModules", var folder, "AppModule.xml"]:
                {
                    var root = Load(normalized, path).Root!;
                    found.Add(("app:" + Lower(root.Element("UniqueName")), folder.ToLowerInvariant(), path, root));
                    break;
                }
                case ["AppModuleSiteMaps", var folder, "AppModuleSiteMap.xml"]:
                {
                    var root = Load(normalized, path).Root!;
                    found.Add(("sitemap:" + Lower(root.Element("SiteMapUniqueName")), folder.ToLowerInvariant(), path, root));
                    break;
                }
            }
        }
        var result = new SortedDictionary<string, (XElement Element, string Path)>(StringComparer.Ordinal);
        foreach (var group in found.GroupBy(f => f.Key))
        {
            var first = true;
            foreach (var item in group.OrderBy(g => g.Id, StringComparer.Ordinal).ThenBy(g => g.Path, StringComparer.Ordinal))
            {
                var key = first ? item.Key : item.Key + "#" + item.Id;
                var n = 1;
                while (result.ContainsKey(key)) key = $"{item.Key}#{item.Id}~{n++}"; // an id repeated too: still never dropped
                result[key] = (item.Element, item.Path);
                first = false;
            }
        }
        return result;
    }

    private static string IdText(string? id, string fallback) =>
        Guid.TryParse(id, out var guid) ? guid.ToString("D") : (string.IsNullOrWhiteSpace(id) ? fallback : id.Trim().ToLowerInvariant());

    private static void AddTable(List<(string Key, string Id, string Path, XElement Element)> found, XDocument document, string path, string folder)
    {
        var root = document.Root!;
        var entity = root.Element("EntityInfo")?.Element("entity");
        var table = Lower(entity?.Attribute("Name")) is { Length: > 0 } name ? name : folder.ToLowerInvariant();
        var attributes = entity?.Element("attributes");
        if (attributes is not null)
        {
            foreach (var attribute in attributes.Elements("attribute").ToList())
            {
                var column = Lower(attribute.Element("LogicalName")) is { Length: > 0 } logical ? logical : Lower(attribute.Attribute("PhysicalName"));
                attribute.Remove();
                found.Add(($"column:{table}.{column}", path, path, attribute));
            }
        }
        // The empty FormXml and SavedQueries elements only mark that the solution holds forms or views of the table, which are
        // components of their own: they say nothing about the table.
        foreach (var placeholder in root.Elements().Where(e => e.Name.LocalName is "FormXml" or "SavedQueries" && !e.HasElements && !e.HasAttributes).ToList())
            placeholder.Remove();
        found.Add(($"table:{table}", path, path, root));
    }

    private static XElement Form(XDocument document)
    {
        var form = document.Root!.Element("systemform") ?? document.Root!;
        foreach (var layout in form.Descendants().Where(e => e.Name.LocalName is "tab" or "section" or "cell").ToList()) layout.Attribute("id")?.Remove();
        return form;
    }

    private static XElement View(XDocument document, out (string Prefix, string Name) key)
    {
        var view = document.Root!.Element("savedquery") ?? document.Root!;
        // Pure serialization differences, which must not change a digest: the order of the view's own elements (a view made through the
        // Web API is exported with another order than an imported one) and a missing isquickfindquery, which reads as 0 (the Web API has
        // no such property). Nothing below the view's own elements is reordered.
        if (view.Element("isquickfindquery") is null) view.Add(new XElement("isquickfindquery", "0"));
        view.ReplaceNodes(view.Elements().OrderBy(e => e.Name.LocalName, StringComparer.Ordinal).ToList());
        var queryType = (string?)view.Element("querytype");
        var isDefault = (string?)view.Element("isdefault") == "1";
        var generated = isDefault ? queryType switch { "4" => "quickfind", "64" => "lookup", "2" => "associated", _ => null } : null;
        if (generated is not null)
        {
            key = ("generated-view", generated);
            return view;
        }
        var names = view.Element("LocalizedNames")?.Elements("LocalizedName").ToList() ?? [];
        var chosen = names.FirstOrDefault(n => (string?)n.Attribute("languagecode") == "1033") ?? names.FirstOrDefault();
        key = ("view", ((string?)chosen?.Attribute("description") ?? "").ToLowerInvariant());
        return view;
    }

    private static string Lower(XObject? node) => node switch
    {
        XAttribute a => a.Value.ToLowerInvariant(),
        XElement e => e.Value.ToLowerInvariant(),
        _ => "",
    };

    /// <summary>
    /// The file as XML, every element without content written the same way: the export writes <c>&lt;X&gt;&lt;/X&gt;</c> where the build
    /// writes <c>&lt;X /&gt;</c>, the same XML, which must not change a digest.
    /// </summary>
    private static XDocument Load(SourceFiles files, string path)
    {
        using var stream = new MemoryStream(files[path]);
        var document = XDocument.Load(stream);
        foreach (var element in document.Descendants().Where(e => !e.IsEmpty && !e.Nodes().Any()).ToList()) element.RemoveNodes();
        return document;
    }
}
