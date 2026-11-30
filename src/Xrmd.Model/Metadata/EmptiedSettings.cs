using System.Runtime.CompilerServices;

namespace Xrmd.Model.Metadata;

/// <summary>
/// The properties a kept empty setting made null on a copy a metadata read hands out (S.2e3c3b2b2, Decision 2), kept beside that
/// copy: the SDK edge reads them to show those properties as null where the SDK type's constructor sets a default (a column's
/// <c>AttributeType</c> and <c>AttributeTypeName</c>, a file column's <c>IsValidForCreate</c> and <c>IsValidForUpdate</c>).
/// </summary>
/// <remarks>
/// A mark belongs to one instance: it is not JSON (<see cref="MetadataJson"/> does not write it), so a clone
/// (<see cref="MetadataJson.Clone{T}(T)"/>, a bridge, a JSON round trip) is a new definition without a mark, and a stored null
/// still comes back as the constructor's default (no general "null means null" rule). The table holds its keys weakly: a mark
/// goes away with its definition.
/// </remarks>
public static class EmptiedSettings
{
    private static readonly ConditionalWeakTable<object, string[]> Marks = new();

    /// <summary>Marks <paramref name="definition"/> with <paramref name="properties"/> (replacing any mark; none removes it).</summary>
    public static void Mark(object definition, IReadOnlyCollection<string> properties)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(properties);
        if (properties.Count == 0) Marks.Remove(definition);
        else Marks.AddOrUpdate(definition, [.. properties]);
    }

    /// <summary>The properties <paramref name="definition"/> is marked with, in their order (empty when it has no mark).</summary>
    public static IReadOnlyCollection<string> Of(object definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return Marks.TryGetValue(definition, out var properties) ? Array.AsReadOnly(properties) : [];
    }
}
