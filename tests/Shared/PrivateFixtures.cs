using Xunit;

namespace Xrmd.TestSupport;

/// <summary>
/// Fixtures that stay in the private repository (eng/public-export/manifest.txt). In the public copy (eng/public-export/export.sh
/// writes <c>.public-mirror</c> at its root) the tests that read them are skipped or absent; here a missing fixture fails them.
/// </summary>
public static partial class PrivateFixtures
{
    /// <summary>True in the public copy of the repository.</summary>
    public static bool PublicMirror { get; } = FindUp(".public-mirror");

    private static bool FindUp(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "xrmverse.sln")))
                return File.Exists(Path.Combine(dir.FullName, name));
        return false;
    }
}
