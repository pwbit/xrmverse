using System.Xml.Linq;

namespace Xrmd.Schema.Tests.Apps;

/// <summary>
/// Compares what a writer emits with a pinned fixture of <c>tests/fixtures/app-definitions</c>. The fixtures hold the minimal shapes the
/// importer accepted (X.15a task 1); since X.15b task 6 the writers also emit every default the organization's export writes (the system
/// columns, auditing and source type of a column, the roles of a relationship, ...). The writer's element must hold every element,
/// attribute and text of the fixture's, in the fixture's order; it may hold more.
/// </summary>
internal static class ShapeContains
{
    /// <summary>Whether <paramref name="actual"/> holds all of <paramref name="expected"/> (see the class remarks).</summary>
    public static bool Holds(XElement actual, XElement expected)
    {
        if (actual.Name != expected.Name) return false;
        if (expected.Attributes().Any(a => (string?)actual.Attribute(a.Name) != a.Value)) return false;
        var children = expected.Elements().ToList();
        if (children.Count == 0) return actual.Value == expected.Value && (expected.Value.Length > 0 || !actual.HasElements);
        var remaining = actual.Elements().ToList();
        foreach (var child in children)
        {
            var at = remaining.FindIndex(a => Holds(a, child));
            if (at < 0) return false;
            remaining.RemoveRange(0, at + 1);
        }
        return true;
    }
}
