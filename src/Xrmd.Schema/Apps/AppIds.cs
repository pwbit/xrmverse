using System.Security.Cryptography;
using System.Text;

namespace Xrmd.Schema.Apps;

/// <summary>
/// Name-based ids of the metadata an app definition creates (X.15a): the same app.yaml always gives the same ids, so a re-import
/// finds what the first import created.
/// </summary>
/// <remarks>
/// RFC 9562 version 5 UUID (section 5.5): SHA-1 over the namespace (network byte order) followed by the UTF-8 name. The name is
/// <c>"{prefix}|{kind}|{key}"</c> in lower case (invariant), for example <c>ac|form|ac_project|main</c>. Kinds are <c>form</c>,
/// <c>view</c>, <c>role</c>, <c>app</c>, <c>sitemap</c> and <c>solution</c>; other kinds are allowed (a form's tab, section and cell
/// ids use kind <c>form</c> with keys such as <c>{table}|main|tab1</c>).
/// SHA-1 is used only to derive stable identifiers from names; it is not used for security.
/// </remarks>
public static class AppIds
{
    /// <summary>The namespace of every app id (a fixed random UUID of the platform).</summary>
    private static readonly Guid Namespace = new("6f3b2a1e-4c8d-5e9f-a0b1-c2d3e4f5a6b7");

    /// <summary>The id a component carries: the one the definition gave (<c>id:</c>), else <see cref="Of"/> (X.15c).</summary>
    internal static Guid Resolve(Guid? given, string prefix, string kind, string key) => given ?? Of(prefix, kind, key);

    /// <summary>The id of the metadata <paramref name="kind"/> named <paramref name="key"/> of the app with <paramref name="prefix"/>.</summary>
    public static Guid Of(string prefix, string kind, string key)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(key);

        var name = $"{prefix}|{kind}|{key}".ToLowerInvariant();

        // The namespace bytes in network order: the hex text of the Guid, read byte by byte.
        var namespaceBytes = Convert.FromHexString(Namespace.ToString("N"));
        var hash = SHA1.HashData([.. namespaceBytes, .. Encoding.UTF8.GetBytes(name)]);

        var bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50); // version 5
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // variant 10xx

        // .NET reads the first three fields of a Guid in little-endian order; the RFC bytes are in network order.
        Array.Reverse(bytes, 0, 4);
        Array.Reverse(bytes, 4, 2);
        Array.Reverse(bytes, 6, 2);
        return new Guid(bytes);
    }
}
