using System.Text;
using FluentAssertions;
using Xrmd.Admin.Git;
using Xrmd.Admin.Git.Hosts;

namespace Xrmd.Integration.Tests;

/// <summary>Plan X.17b task 4: blob hashes, the diff against a remote tree (no database; the secret scanner tests moved to Xrmd.Solution.Tests).</summary>
public sealed class GitSnapshotUnitTests
{
    private static byte[] B(string text) => Encoding.UTF8.GetBytes(text);

    private static GitSnapshot Snapshot(params (string Path, string Text)[] files) =>
        new(files.ToDictionary(f => f.Path, f => B(f.Text)), [], "src/Acme");

    private static Dictionary<string, string> TreeOf(GitSnapshot s) => s.Files.ToDictionary(f => f.Key, f => GitBlob.Sha1(f.Value));

    [Fact]
    public void Blob_hash_matches_git()
    {
        GitBlob.Sha1([]).Should().Be("e69de29bb2d1d6434b8b29ae775ad8c2e48c5391");
        GitBlob.Sha1(B("hello\n")).Should().Be("ce013625030ba8dba906f756967f9e9ca394464a");
    }

    [Fact]
    public void Unchanged_snapshot_gives_no_changes()
    {
        var snapshot = Snapshot(("src/Acme/a.xml", "a"), ("src/Acme/b/c.xml", "c"), ("apps/Acme/app.yaml", "y"));
        snapshot.Changes(TreeOf(snapshot)).Should().BeEmpty();
    }

    [Fact]
    public void Add_update_and_delete_come_from_the_remote_tree()
    {
        var snapshot = Snapshot(("src/Acme/new.xml", "n"), ("src/Acme/same.xml", "s"), ("src/Acme/changed.xml", "after"));
        var remote = new Dictionary<string, string>
        {
            ["src/Acme/same.xml"] = GitBlob.Sha1(B("s")),
            ["src/Acme/changed.xml"] = GitBlob.Sha1(B("before")),
            ["src/Acme/gone.xml"] = GitBlob.Sha1(B("g")),
        };
        var changes = snapshot.Changes(remote);
        changes.Select(c => (c.Kind, c.Path)).Should().Equal(
            (GitChangeKind.Update, "src/Acme/changed.xml"), (GitChangeKind.Delete, "src/Acme/gone.xml"), (GitChangeKind.Add, "src/Acme/new.xml"));
        changes.Where(c => c.Kind == GitChangeKind.Delete).Should().OnlyContain(c => c.Content == null);
    }

    [Fact]
    public void Files_outside_folder_never_changed()
    {
        var snapshot = Snapshot(("src/Acme/a.xml", "a"));
        var remote = TreeOf(snapshot);
        remote["README.md"] = GitBlob.Sha1(B("readme"));
        remote["src/Other/x.xml"] = GitBlob.Sha1(B("x"));
        remote["src/AcmeExtra/y.xml"] = GitBlob.Sha1(B("y"));
        remote["apps/Acme/app.yaml"] = GitBlob.Sha1(B("an app file the snapshot does not hold"));
        snapshot.Changes(remote).Should().BeEmpty();
        snapshot.Changes(new Dictionary<string, string>()).Select(c => c.Path).Should().Equal("src/Acme/a.xml");
    }

    [Fact]
    public void Removed_component_deletes_its_files()
    {
        var before = Snapshot(("src/Acme/Entities/t/Entity.xml", "e"), ("src/Acme/Entities/t/FormXml/main/f.xml", "f"), ("src/Acme/Other/Solution.xml", "s"));
        var after = Snapshot(("src/Acme/Other/Solution.xml", "s"));
        after.Changes(TreeOf(before)).Select(c => (c.Kind, c.Path)).Should().Equal(
            (GitChangeKind.Delete, "src/Acme/Entities/t/Entity.xml"), (GitChangeKind.Delete, "src/Acme/Entities/t/FormXml/main/f.xml"));
    }

    [Fact]
    public void R6_mismatch_listed()
    {
        var folder = new Dictionary<string, string> { ["table:a"] = "1", ["form:a|main"] = "2", ["view:a|v"] = "3", ["role:r"] = "4", ["app:x"] = "5" };
        var yaml = new Dictionary<string, string> { ["table:a"] = "1", ["form:a|main"] = "different", ["role:r"] = "4", ["sitemap:x"] = "6" };
        var found = GitSnapshotBuilder.CompareComponents(folder, yaml, new HashSet<string> { "app:x" });
        found.Should().HaveCount(3);
        found.Should().Contain(m => m.StartsWith("form:a|main:", StringComparison.Ordinal));
        found.Should().Contain(m => m.StartsWith("view:a|v:", StringComparison.Ordinal));
        found.Should().Contain(m => m.StartsWith("sitemap:x:", StringComparison.Ordinal));
        GitSnapshotBuilder.CompareComponents(folder, folder, new HashSet<string>()).Should().BeEmpty();
    }
}
