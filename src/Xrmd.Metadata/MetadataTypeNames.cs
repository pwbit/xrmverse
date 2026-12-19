using System.Reflection;
using Xrmd.Model;

namespace Xrmd.Metadata;

/// <summary>
/// The type names the store's refusal texts print (S.2i1, Decision 6): the <see cref="WireTypeAttribute"/> name of a model
/// object's runtime type, else its CLR name. The wire name is the name of the type's SDK twin, so the texts read as they did when
/// the store converted the object to the SDK for its type name.
/// </summary>
internal static class MetadataTypeNames
{
    /// <summary>The wire name of <paramref name="value"/>'s own runtime type (not inherited), else its CLR name.</summary>
    public static string WireName(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var type = value.GetType();
        return type.GetCustomAttribute<WireTypeAttribute>(inherit: false)?.Name ?? type.Name;
    }
}
