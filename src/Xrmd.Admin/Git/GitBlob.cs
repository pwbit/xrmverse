using System.Security.Cryptography;
using System.Text;

namespace Xrmd.Admin.Git;

/// <summary>The Git object id of file content: how a snapshot is compared with a remote tree without downloading it.</summary>
public static class GitBlob
{
    /// <summary>The lower-case hex SHA-1 of <c>"blob {length}\0"</c> followed by <paramref name="content"/>, the id Git gives a blob.</summary>
    public static string Sha1(byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var header = Encoding.ASCII.GetBytes($"blob {content.Length}\0");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(header);
        hash.AppendData(content);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
