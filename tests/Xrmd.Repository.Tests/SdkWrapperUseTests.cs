using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace Xrmd.Repository.Tests;

/// <summary>
/// A shrink-only list (S.2i1, Decision 7) of the src/ files that do not count in <see cref="SdkUsageTests"/> but reach the Microsoft
/// SDK through xrmverse's own wrappers: outside comments and string literals they name one of the wrapper types as a whole word, or
/// have a using directive of one of the SDK namespaces of xrmverse's own projects. The list must equal
/// tests/fixtures/sdk-wrapper-baseline.json: a file may only leave it.
/// </summary>
public sealed class SdkWrapperUseTests
{
    private const string BaselinePath = "tests/fixtures/sdk-wrapper-baseline.json";

    // The wrapper types whose use reaches the SDK (S.2i1, Decision 7).
    private static readonly Regex WrapperName = new(
        @"\b(?:SdkMirror|SdkTwin|SdkViewCache|SdkMetadataView|SdkMetadataBridge|MetadataSerializer|SdkRecords|SdkQueries|SdkRemoteContext|SdkMessages|MetadataTwins)\b",
        RegexOptions.CultureInvariant);

    // using X; global using X; using A = X...; using static X...; each optionally with global::.
    private static readonly Regex WrapperUsing = new(
        @"^\s*(?:global\s+)?using\s+(?:static\s+)?(?:@?\w+\s*=\s*)?(?:global::)?Xrmd\.(?:Metadata|Abstractions|Query|Security)\.Sdk\b",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    [Fact]
    public void Sdk_wrapper_use_matches_the_baseline()
    {
        var sources = ArchitectureTests.GitLsFiles("src")
            .Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Select(p => (Path: p, Text: File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, p))))
            .ToList();
        var baseline = ReadBaseline(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, BaselinePath)));

        var problems = WrapperUseProblems(sources, baseline);

        // FluentAssertions lists only the first item: name them all.
        problems.Should().BeEmpty("every file must match; all problems:\n{0}", string.Join("\n", problems));
    }

    [Fact]
    public void The_baseline_is_in_ordinal_order()
    {
        var baseline = ReadBaseline(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, BaselinePath)));

        baseline.Should().Equal(baseline.OrderBy(p => p, StringComparer.Ordinal).Distinct());
    }

    [Fact]
    public void A_new_file_fails()
    {
        var sources = new[]
        {
            ("src/Xrmd.Core/A.cs", "class A { object M(object x) => SdkTwin.Sdk(x); }"),
            ("src/Xrmd.Core/B.cs", "class B { object M(object x) => SdkMirror.Of(x); }"),
        };

        WrapperUseProblems(sources, ["src/Xrmd.Core/A.cs"]).Should().Equal(
            "src/Xrmd.Core/B.cs uses an SDK wrapper and is not in the baseline");
    }

    [Fact]
    public void A_listed_file_that_no_longer_matches_fails()
    {
        var sources = new[] { ("src/Xrmd.Core/A.cs", "class A {}") };

        WrapperUseProblems(sources, ["src/Xrmd.Core/A.cs", "src/Xrmd.Core/Gone.cs"]).Should().Equal(
            "src/Xrmd.Core/A.cs no longer uses an SDK wrapper: lower the baseline in tests/fixtures/sdk-wrapper-baseline.json",
            "src/Xrmd.Core/Gone.cs no longer uses an SDK wrapper: lower the baseline in tests/fixtures/sdk-wrapper-baseline.json");
    }

    [Fact]
    public void A_file_that_counts_as_sdk_use_is_never_listed()
    {
        var sources = new[]
        {
            ("src/Xrmd.Core/A.cs", "using Microsoft.Xrm.Sdk;\nusing Xrmd.Metadata.Sdk;\nclass A { object M(object x) => SdkTwin.Sdk(x); }"),
            ("src/Xrmd.Core/B.cs", "class B { Microsoft.Xrm.Sdk.Entity? E; object M(object x) => SdkMirror.Of(x); }"),
        };

        WrapperUseProblems(sources, []).Should().BeEmpty();
        WrapperUseProblems(sources, ["src/Xrmd.Core/A.cs"]).Should().Equal(
            "src/Xrmd.Core/A.cs no longer uses an SDK wrapper: lower the baseline in tests/fixtures/sdk-wrapper-baseline.json");
    }

    /// <summary>Each wrapper name and each using form counts its file once.</summary>
    [Theory]
    [InlineData("class A { object M(object x) => SdkMirror.Of(x); }")]
    [InlineData("class A { object M(object x) => SdkTwin.Sdk(x); }")]
    [InlineData("class A { SdkViewCache? C; }")]
    [InlineData("class A { object M(object m) => m.GetEntity(\"a\") as SdkMetadataView; }")]
    [InlineData("class A { object M(object x) => SdkMetadataBridge.ToSdk(x); }")]
    [InlineData("class A { object O = MetadataSerializer.Options; }")]
    [InlineData("class A { void M() => SdkRecords.CopyChanges(); }")]
    [InlineData("class A { void M() => SdkQueries.Read(); }")]
    [InlineData("class A { SdkRemoteContext? C; }")]
    [InlineData("class A { object E = SdkMessages.EmptyArguments; }")]
    [InlineData("class A { void M() => MetadataTwins.Of(); }")]
    [InlineData("class A { object M() => Xrmd.Metadata.Sdk.SdkTwin.Model(null); }")]
    [InlineData("using Xrmd.Metadata.Sdk;\nclass A {}")]
    [InlineData("using Xrmd.Abstractions.Sdk;\nclass A {}")]
    [InlineData("using Xrmd.Query.Sdk;\nclass A {}")]
    [InlineData("using Xrmd.Security.Sdk;\nclass A {}")]
    [InlineData("global using global::Xrmd.Metadata.Sdk;\nclass A {}")]
    [InlineData("using Twin = Xrmd.Metadata.Sdk.SdkTwin;\nclass A {}")]
    [InlineData("using static Xrmd.Security.Sdk.SdkSecurityTypes;\nclass A {}")]
    public void Every_form_of_wrapper_use_counts(string text)
    {
        var sources = new[] { ("src/Xrmd.Core/A.cs", text) };

        WrapperUseProblems(sources, []).Should().Equal("src/Xrmd.Core/A.cs uses an SDK wrapper and is not in the baseline");
    }

    /// <summary>Comments, string literals and look-alike identifiers never count, nor do files outside src/ or under obj and bin.</summary>
    [Theory]
    [InlineData("src/Xrmd.Core/A.cs", "// uses SdkTwin.Sdk\nclass A {}")]
    [InlineData("src/Xrmd.Core/A.cs", "/// <summary>Like <see cref=\"SdkMirror\"/>.</summary>\nclass A {}")]
    [InlineData("src/Xrmd.Core/A.cs", "/* using Xrmd.Metadata.Sdk;\n   SdkMetadataView */\nclass A {}")]
    [InlineData("src/Xrmd.Core/A.cs", "class A { const string Name = \"SdkMetadataBridge\"; }")]
    [InlineData("src/Xrmd.Core/A.cs", "class A { string M(int n) => $\"{n} MetadataSerializer\"; }")]
    [InlineData("src/Xrmd.Core/A.cs", "class MySdkMirrorX {}")]
    [InlineData("src/Xrmd.Core/A.cs", "class A { object SdkTwins; object MetadataSerializerOptions; }")]
    [InlineData("src/Xrmd.Core/A.cs", "using Xrmd.Metadata.SdkLike;\nusing Xrmd.Pipeline.Sdk;\nclass A {}")]
    [InlineData("src/Xrmd.Core/obj/A.cs", "using Xrmd.Metadata.Sdk;")]
    [InlineData("src/Xrmd.Core/bin/A.cs", "using Xrmd.Metadata.Sdk;")]
    [InlineData("src/Xrmd.Core/A.txt", "using Xrmd.Metadata.Sdk;")]
    [InlineData("tests/Xrmd.Core.Tests/A.cs", "using Xrmd.Metadata.Sdk;")]
    public void Comments_string_literals_and_look_alikes_do_not_count(string path, string text)
    {
        var sources = new[] { (path, text) };

        WrapperUseProblems(sources, []).Should().BeEmpty();
    }

    private static List<string> ReadBaseline(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("files").EnumerateArray().Select(e => e.GetString()!).ToList();
    }

    /// <summary>
    /// Lists the tracked src/ .cs files that do not count in <see cref="SdkUsageTests"/> but use an SDK wrapper (see the class), and
    /// compares the list with the baseline.
    /// </summary>
    internal static List<string> WrapperUseProblems(IEnumerable<(string Path, string Text)> sources, IReadOnlyList<string> baseline)
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (path, text) in sources)
        {
            var normalized = path.Replace('\\', '/');
            var parts = normalized.Split('/');
            if (parts.Length < 3 || parts[0] != "src" || !normalized.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                || parts.Skip(2).Any(p => p is "obj" or "bin"))
            {
                continue;
            }

            if (!SdkUsageTests.UsesSdk(text) && UsesWrapper(text)) found.Add(normalized);
        }

        var listed = new SortedSet<string>(baseline, StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var path in found.Concat(listed).Distinct().OrderBy(p => p, StringComparer.Ordinal))
        {
            if (!listed.Contains(path))
            {
                problems.Add($"{path} uses an SDK wrapper and is not in the baseline");
            }
            else if (!found.Contains(path))
            {
                problems.Add($"{path} no longer uses an SDK wrapper: lower the baseline in tests/fixtures/sdk-wrapper-baseline.json");
            }
        }

        return problems;
    }

    /// <summary>Whether <paramref name="text"/> names an SDK wrapper or has a using of an SDK namespace of ours, outside comments and string literals.</summary>
    private static bool UsesWrapper(string text)
    {
        var code = SdkUsageTests.WithoutComments(text);
        return WrapperName.IsMatch(code) || WrapperUsing.IsMatch(code);
    }
}
