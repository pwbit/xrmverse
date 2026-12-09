using System.Xml.Linq;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Schema.Apps;

/// <summary>The tables an unpacked export holds or names: what a snapshot of the organization has to describe (shared by the CLI and the server).</summary>
public static class AppExportTables
{
    /// <summary>The tables an export holds (its entities) or names (lookup targets and sources, subgrid tables, navigation items), lower case, sorted.</summary>
    public static IReadOnlyList<string> Of(SourceFiles export)
    {
        ArgumentNullException.ThrowIfNull(export);
        var names = new SortedSet<string>(StringComparer.Ordinal);
        void Add(string? name)
        {
            if (!string.IsNullOrWhiteSpace(name)) names.Add(name.Trim().ToLowerInvariant());
        }
        foreach (var (path, bytes) in export)
        {
            var parts = path.Split('/');
            if (!path.EndsWith(".xml", StringComparison.Ordinal)) continue;
            switch (parts)
            {
                case ["Entities", _, "Entity.xml"]:
                {
                    var root = Load(bytes).Root;
                    Add((string?)root?.Element("EntityInfo")?.Element("entity")?.Attribute("Name") ?? (string?)root?.Element("Name") ?? parts[1]);
                    break;
                }
                case ["Entities", _, "FormXml", _, _]:
                    foreach (var target in Load(bytes).Descendants("TargetEntityType")) Add(target.Value);
                    break;
                case ["Other", "Relationships", _]:
                    foreach (var relationship in Load(bytes).Descendants("EntityRelationship"))
                    {
                        Add((string?)relationship.Element("ReferencedEntityName"));
                        Add((string?)relationship.Element("ReferencingEntityName"));
                    }
                    break;
                case ["AppModuleSiteMaps", _, _]:
                    foreach (var sub in Load(bytes).Descendants("SubArea")) Add((string?)sub.Attribute("Entity"));
                    break;
            }
        }
        return names.ToList();
    }

    private static XDocument Load(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        return XDocument.Load(stream);
    }
}
