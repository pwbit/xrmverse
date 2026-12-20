using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace Xrmd.Repository.Tests;

/// <summary>
/// A shrink-only list (S.2i3a, Decision 8) of the types split through <c>partial</c> between a src/ file that counts in
/// <see cref="SdkUsageTests"/> and one that does not. A partial type cannot span two assemblies, so each listed type keeps its SDK
/// half from moving into a project of its own. The list must equal tests/fixtures/sdk-partial-baseline.json: a type may only leave it.
/// </summary>
/// <remarks>
/// A type is a top-level type of a file-scoped or block namespace, declared with <c>partial</c> outside comments and string
/// literals, and named <c>Namespace.Type</c>. Nested types are not listed: they go with the type that holds them.
/// </remarks>
public sealed class SdkPartialTypeTests
{
    private const string BaselinePath = "tests/fixtures/sdk-partial-baseline.json";

    // A namespace declaration (file-scoped or block), a partial type declaration, or a brace.
    private static readonly Regex Token = new(
        @"\bnamespace\s+(?<ns>[\w.]+)\s*(?<end>[;{])|\bpartial\s+(?:class|struct|interface|record(?:\s+class|\s+struct)?)\s+@?(?<type>\w+)|[{}]",
        RegexOptions.CultureInvariant);

    [Fact]
    public void Split_partial_types_match_the_baseline()
    {
        var sources = ArchitectureTests.GitLsFiles("src")
            .Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Select(p => (Path: p, Text: File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, p))))
            .ToList();
        var baseline = ReadBaseline(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, BaselinePath)));

        var problems = SdkPartialTypeProblems(sources, baseline);

        // FluentAssertions lists only the first item: name them all.
        problems.Should().BeEmpty("every type must match; all problems:\n{0}", string.Join("\n", problems));
    }

    [Fact]
    public void The_baseline_is_in_ordinal_order()
    {
        var baseline = ReadBaseline(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, BaselinePath)));

        baseline.Should().Equal(baseline.OrderBy(t => t, StringComparer.Ordinal).Distinct());
    }

    [Fact]
    public void An_added_split_fails()
    {
        var sources = new[]
        {
            ("src/Xrmd.Core/A.Sdk.cs", "using Microsoft.Xrm.Sdk;\nnamespace Xrmd.Core;\npublic static partial class A { }"),
            ("src/Xrmd.Core/A.cs", "namespace Xrmd.Core;\npublic static partial class A { }"),
            ("src/Xrmd.Core/B.Sdk.cs", "using Microsoft.Xrm.Sdk;\nnamespace Xrmd.Core;\ninternal sealed partial class B { }"),
            ("src/Xrmd.Core/B.cs", "namespace Xrmd.Core;\ninternal sealed partial class B { }"),
        };

        SdkPartialTypeProblems(sources, ["Xrmd.Core.A"]).Should().Equal(
            "Xrmd.Core.B is split between an SDK file and a model file and is not in the baseline");
    }

    [Fact]
    public void A_listed_type_no_longer_split_fails()
    {
        var sources = new[]
        {
            ("src/Xrmd.Core/A.Sdk.cs", "using Microsoft.Xrm.Sdk;\nnamespace Xrmd.Core;\npublic static class ASdk { }"),
            ("src/Xrmd.Core/A.cs", "namespace Xrmd.Core;\npublic static partial class A { }"),
        };

        SdkPartialTypeProblems(sources, ["Xrmd.Core.A", "Xrmd.Core.Gone"]).Should().Equal(
            "Xrmd.Core.A is no longer split: remove it from tests/fixtures/sdk-partial-baseline.json",
            "Xrmd.Core.Gone is no longer split: remove it from tests/fixtures/sdk-partial-baseline.json");
    }

    [Fact]
    public void A_partial_type_whose_halves_are_all_counted_is_not_listed()
    {
        var sources = new[]
        {
            ("src/Xrmd.Core/A.Sdk.cs", "using Microsoft.Xrm.Sdk;\nnamespace Xrmd.Core;\npublic partial class A { }"),
            ("src/Xrmd.Core/A.Other.cs", "namespace Xrmd.Core;\npublic partial class A { Microsoft.Xrm.Sdk.Entity? E; }"),
            ("src/Xrmd.Core/B.cs", "namespace Xrmd.Core;\npublic partial class B { }"),
            ("src/Xrmd.Core/B.Other.cs", "namespace Xrmd.Core;\npublic partial class B { }"),
        };

        SdkPartialTypeProblems(sources, []).Should().BeEmpty();
    }

    [Fact]
    public void A_type_in_two_namespaces_is_two_types()
    {
        var sources = new[]
        {
            ("src/Xrmd.Core/A.Sdk.cs", "using Microsoft.Xrm.Sdk;\nnamespace Xrmd.Core;\npublic partial class A { }"),
            ("src/Xrmd.Core/A.cs", "namespace Xrmd.Core.Other;\npublic partial class A { }"),
        };

        SdkPartialTypeProblems(sources, []).Should().BeEmpty();
    }

    /// <summary>Comments and string literals never declare a type, nor does a partial method or a nested partial type.</summary>
    [Theory]
    [InlineData("namespace Xrmd.Core;\n// public partial class A { }\nclass B { }")]
    [InlineData("namespace Xrmd.Core;\n/// <summary>Like <c>partial class A</c>.</summary>\nclass B { }")]
    [InlineData("namespace Xrmd.Core;\n/* partial class A { } */\nclass B { }")]
    [InlineData("namespace Xrmd.Core;\nclass B { const string S = \"partial class A\"; }")]
    [InlineData("namespace Xrmd.Core;\nclass B { string M(int n) => $\"{n} partial class A\"; }")]
    [InlineData("namespace Xrmd.Core;\nclass B { const string S = \"\"\"\n  partial class A { }\n  \"\"\"; }")]
    [InlineData("namespace Xrmd.Core;\npartial class B { partial void A(); }")]
    [InlineData("namespace Xrmd.Core;\nclass B { partial class A { } }")]
    [InlineData("namespace Xrmd.Core;\npartial class C { }")]
    public void Comments_strings_and_nested_types_never_declare(string text)
    {
        var sources = new[]
        {
            ("src/Xrmd.Core/A.Sdk.cs", "using Microsoft.Xrm.Sdk;\nnamespace Xrmd.Core;\npublic partial class A { }\nclass D { partial class C { } }"),
            ("src/Xrmd.Core/A.cs", text),
        };

        SdkPartialTypeProblems(sources, []).Should().BeEmpty();
    }

    /// <summary>A block namespace qualifies the type, also nested in another block namespace; braces in literals open no block.</summary>
    [Theory]
    [InlineData("namespace Xrmd.Core\n{\n    public partial class A { }\n}", "Xrmd.Core.A")]
    [InlineData("namespace Xrmd\n{\n    namespace Core\n    {\n        partial class A { }\n    }\n}", "Xrmd.Core.A")]
    [InlineData("using System;\nnamespace Xrmd.Core { internal static partial class A { } }", "Xrmd.Core.A")]
    [InlineData("namespace Xrmd.Core;\npublic sealed partial record A(int X);", "Xrmd.Core.A")]
    [InlineData("namespace Xrmd.Core;\npublic readonly partial struct A { }", "Xrmd.Core.A")]
    [InlineData("namespace Xrmd.Core;\npublic partial class A<T> where T : class { }", "Xrmd.Core.A")]
    [InlineData("namespace Xrmd.Core;\nclass B { const char C = '{'; const string S = $\"{{{1}\"; }\npartial class A { }", "Xrmd.Core.A")]
    public void A_block_namespace_qualifies(string model, string expected)
    {
        var sources = new[]
        {
            ("src/Xrmd.Core/A.Sdk.cs",
                "using Microsoft.Xrm.Sdk;\nnamespace Xrmd.Core\n{\n    partial class A { }\n    partial record A { }\n    partial struct A { }\n}"),
            ("src/Xrmd.Core/A.cs", model),
        };

        SdkPartialTypeProblems(sources, []).Should().Equal(
            $"{expected} is split between an SDK file and a model file and is not in the baseline");
    }

    [Theory]
    [InlineData("src/Xrmd.Core/obj/A.cs")]
    [InlineData("src/Xrmd.Core/bin/A.cs")]
    [InlineData("src/Xrmd.Core/A.txt")]
    [InlineData("tests/Xrmd.Core.Tests/A.cs")]
    public void Files_outside_src_or_under_obj_and_bin_are_ignored(string path)
    {
        var sources = new[]
        {
            ("src/Xrmd.Core/A.Sdk.cs", "using Microsoft.Xrm.Sdk;\nnamespace Xrmd.Core;\npublic partial class A { }"),
            (path, "namespace Xrmd.Core;\npublic partial class A { }"),
        };

        SdkPartialTypeProblems(sources, []).Should().BeEmpty();
    }

    private static List<string> ReadBaseline(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("types").EnumerateArray().Select(e => e.GetString()!).ToList();
    }

    /// <summary>
    /// Lists, distinct and in ordinal order, the types declared with <c>partial</c> both in a tracked src/ .cs file that counts in
    /// <see cref="SdkUsageTests"/> and in one that does not (see the class), and compares the list with the baseline.
    /// </summary>
    internal static List<string> SdkPartialTypeProblems(IEnumerable<(string Path, string Text)> sources, IReadOnlyCollection<string> baseline)
    {
        var inSdkFiles = new HashSet<string>(StringComparer.Ordinal);
        var inModelFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, text) in sources)
        {
            var normalized = path.Replace('\\', '/');
            var parts = normalized.Split('/');
            if (parts.Length < 3 || parts[0] != "src" || !normalized.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                || parts.Skip(2).Any(p => p is "obj" or "bin"))
            {
                continue;
            }

            (SdkUsageTests.UsesSdk(text) ? inSdkFiles : inModelFiles).UnionWith(PartialTypes(text));
        }

        var found = new SortedSet<string>(inSdkFiles.Where(inModelFiles.Contains), StringComparer.Ordinal);
        var listed = new SortedSet<string>(baseline, StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var type in found.Concat(listed).Distinct().OrderBy(t => t, StringComparer.Ordinal))
        {
            if (!listed.Contains(type))
            {
                problems.Add($"{type} is split between an SDK file and a model file and is not in the baseline");
            }
            else if (!found.Contains(type))
            {
                problems.Add($"{type} is no longer split: remove it from tests/fixtures/sdk-partial-baseline.json");
            }
        }

        return problems;
    }

    /// <summary>The top-level types of <paramref name="text"/> declared with <c>partial</c>, named <c>Namespace.Type</c> (see the remarks).</summary>
    private static IEnumerable<string> PartialTypes(string text)
    {
        string? fileNamespace = null;
        // One entry per open brace: the namespace it opens, or null for any other block.
        var blocks = new List<string?>();
        foreach (Match match in Token.Matches(SdkUsageTests.WithoutComments(text)))
        {
            if (match.Groups["ns"].Success)
            {
                if (match.Groups["end"].Value == ";") fileNamespace = match.Groups["ns"].Value;
                else blocks.Add(match.Groups["ns"].Value);
            }
            else if (match.Groups["type"].Success)
            {
                if (blocks.All(b => b is not null))
                {
                    var names = (fileNamespace is null ? blocks : blocks.Prepend(fileNamespace)).Append(match.Groups["type"].Value);
                    yield return string.Join('.', names);
                }
            }
            else if (match.Value == "{")
            {
                blocks.Add(null);
            }
            else if (blocks.Count > 0)
            {
                blocks.RemoveAt(blocks.Count - 1);
            }
        }
    }
}
