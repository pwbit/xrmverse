using System.Security.Cryptography;
using System.Text;
using Xrmd.Migration.Packaging;

namespace Xrmd.Migration.Planning;

/// <summary>What a plan records of its package (migration scenarios spec §5.2), so that a plan is never applied to another package.</summary>
public static class PlanPackageInfo
{
    /// <summary>
    /// The package's source, creation time and fingerprint: the SHA-256 (lowercase hex) of its entries' paths and checksums, one
    /// <c>path:sha256</c> line each in ordinal order of the paths. The same package gives the same value however often it is uploaded.
    /// </summary>
    public static PlanPackage Of(PackageManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var lines = string.Concat(manifest.Entries.OrderBy(e => e.Path, StringComparer.Ordinal).Select(e => $"{e.Path}:{e.Sha256}\n"));
        return new PlanPackage(manifest.Source.Url, manifest.CreatedOn, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(lines))));
    }
}
