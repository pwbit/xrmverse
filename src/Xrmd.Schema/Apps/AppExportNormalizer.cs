using System.Text;
using System.Xml.Linq;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Schema.Apps;

/// <summary>
/// What <c>xrmd solution build --diff</c> removes from an organization's export of the app's solution (and what the tests of the
/// writers remove) before it compares the export with the built files. The writers emit everything an export of an imported
/// definition holds (X.15b task 6), so what is left here is only what cannot be known offline or what the export orders by the
/// database. Each normalization is applied to the organization's export only, unless it says both:
/// <list type="number">
/// <item>The order of the <c>RolePrivilege</c> elements of a role (both sides): the export lists them in the database's collation
/// order of the privilege name, which differs between SQL Server and PostgreSQL; the order of a role's privileges means nothing.</item>
/// <item>The <c>MissingDependencies</c> of <c>Other/Solution.xml</c>: the components of other solutions the solution refers to (a table
/// another solution holds, a table the organization has); they depend on the organization's solutions.</item>
/// <item>A table the organization already has (X.15b): the build writes a shell of it (<see cref="AppEntityXml"/>: empty label
/// containers, the columns the definition adds, the ownership), the export writes the table's own labels, description, settings, primary
/// key and name, and every column of the solution. Only the shell's parts are compared: the labels and description are emptied, the columns
/// are kept only where the build has them or are custom columns with the definition's prefix (so a column removed from the definition shows as not defined), every other table setting is dropped, and so is the table's ribbon (<c>RibbonDiff.xml</c>, the
/// organization's, never written by the build).</item>
/// </list>
/// </summary>
public static class AppExportNormalizer
{
    /// <summary>The organization's export of the solution, normalized to compare with <paramref name="built"/> (see the class remarks).</summary>
    public static SourceFiles Export(SourceFiles export, SourceFiles built, ResolvedApp resolved)
    {
        ArgumentNullException.ThrowIfNull(export);
        ArgumentNullException.ThrowIfNull(built);
        ArgumentNullException.ThrowIfNull(resolved);
        var existing = resolved.ExistingTables.Values.Select(t => t.SchemaName).ToHashSet(StringComparer.Ordinal);
        var result = new SourceFiles();
        foreach (var (path, bytes) in export)
        {
            var parts = path.Split('/');
            if (parts is ["Entities", var table, "RibbonDiff.xml"] && existing.Contains(table)) continue;
            result.Add(path, Convert(path, bytes, parts, existing, built, resolved));
        }
        return result;
    }

    /// <summary>The built files, normalized the same way as the export where a normalization applies to both sides.</summary>
    public static SourceFiles Built(SourceFiles built)
    {
        ArgumentNullException.ThrowIfNull(built);
        var result = new SourceFiles();
        foreach (var (path, bytes) in built)
            result.Add(path, IsRole(path.Split('/')) ? Write(SortPrivileges(Load(bytes))) : bytes);
        return result;
    }

    private static byte[] Convert(string path, byte[] bytes, string[] parts, HashSet<string> existing, SourceFiles built, ResolvedApp resolved)
    {
        if (IsRole(parts)) return Write(SortPrivileges(Load(bytes)));
        if (path == "Other/Solution.xml")
        {
            var document = Load(bytes);
            foreach (var dependencies in document.Descendants("MissingDependencies")) dependencies.RemoveNodes();
            return Write(document);
        }
        if (parts is ["Entities", var table, "Entity.xml"] && existing.Contains(table))
            return Write(Shell(Load(bytes), built.TryGetValue(path, out var wanted) ? Load(wanted) : null, resolved.Definition.Solution.Publisher.Prefix + "_"));
        return bytes;
    }

    private static bool IsRole(string[] parts) => parts is ["Roles", var file] && file.EndsWith(".xml", StringComparison.Ordinal);

    private static XDocument SortPrivileges(XDocument document)
    {
        foreach (var privileges in document.Descendants("RolePrivileges"))
        {
            var sorted = privileges.Elements("RolePrivilege").OrderBy(p => (string?)p.Attribute("name"), StringComparer.Ordinal).ToList();
            privileges.RemoveNodes();
            privileges.Add(sorted);
        }
        return document;
    }

    /// <summary>The table the organization has, reduced to what the build's shell of it holds.</summary>
    private static XDocument Shell(XDocument organization, XDocument? built, string prefix)
    {
        var entity = organization.Root?.Element("EntityInfo")?.Element("entity");
        if (entity is null) return organization;
        organization.Root!.Element("Name")?.Attributes().Remove();
        organization.Root.Element("RibbonDiffXml")?.Remove(); // the placeholder the unpacker leaves where it moved the ribbon to RibbonDiff.xml
        var defined = built?.Root?.Element("EntityInfo")?.Element("entity")?.Element("attributes")?.Elements("attribute")
            .Select(a => (string?)a.Attribute("PhysicalName")).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        var kept = built?.Root?.Element("EntityInfo")?.Element("entity")?.Elements().Select(e => e.Name.LocalName).ToHashSet(StringComparer.Ordinal) ?? [];
        foreach (var child in entity.Elements().ToList())
        {
            var name = child.Name.LocalName;
            if (!kept.Contains(name)) child.Remove();
            else if (name is "LocalizedNames" or "LocalizedCollectionNames" or "Descriptions") child.RemoveNodes();
            else if (name == "attributes")
                foreach (var attribute in child.Elements("attribute").Where(a => !defined.Contains((string?)a.Attribute("PhysicalName") ?? "") && !IsOwnColumn(a, prefix)).ToList())
                    attribute.Remove();
        }
        return organization;
    }

    /// <summary>A custom column with the definition's prefix: kept, so a column removed from the definition shows as not defined.</summary>
    private static bool IsOwnColumn(XElement attribute, string prefix) =>
        ((string?)attribute.Attribute("PhysicalName") ?? "").StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && (string?)attribute.Element("IsCustomField") == "1";

    private static XDocument Load(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        return XDocument.Load(stream);
    }

    private static byte[] Write(XDocument document) => new UTF8Encoding(false).GetBytes(document.ToString(SaveOptions.DisableFormatting));
}
