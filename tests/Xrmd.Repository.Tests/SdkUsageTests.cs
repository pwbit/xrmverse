using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace Xrmd.Repository.Tests;

/// <summary>
/// A fixed rule: a tracked src/ file that uses the Microsoft SDK namespaces must be under src/Xrmd.Sdk.Adapters/ (spec §5.5).
/// Since S.2i4 it replaces the shrink-only per-project counter of S.2b1 and its baseline file (S.2i4, Decision 3).
/// </summary>
/// <remarks>
/// A file counts when, outside comments, it has a using directive for an SDK namespace (plain, <c>global</c>, alias or
/// <c>static</c>), or names a member of one fully qualified (<c>Microsoft.Xrm.Sdk.Entity</c>, also behind <c>global::</c>).
/// String literals do not count: they hold wire-format names that stay when the SDK is gone (the NuGet package id,
/// workflow XAML <c>clr-namespace</c>s, the plugin interface name looked up in a user assembly), so counting them would
/// make the rule fail on files that hold no SDK code. Code inside an interpolated string hole is blanked with its string.
/// </remarks>
public sealed class SdkUsageTests
{
    private const string SdkNamespace = @"(?:Microsoft\.(?:Xrm|Crm)\.Sdk|Microsoft\.PowerPlatform\.Dataverse)";

    // using X; global using X; using A = X...; using static X...; each optionally with global::.
    private static readonly Regex SdkUsing = new(
        @"^\s*(?:global\s+)?using\s+(?:static\s+)?(?:@?\w+\s*=\s*)?(?:global::)?" + SdkNamespace + @"\b",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    // A fully qualified member of an SDK namespace anywhere in the code: Microsoft.Xrm.Sdk.Entity, Microsoft.Crm.Sdk.Messages.
    private static readonly Regex SdkQualifiedName = new(@"\b" + SdkNamespace + @"\.[A-Z]", RegexOptions.CultureInvariant);

    private const string AdaptersFolder = "src/Xrmd.Sdk.Adapters/";

    [Fact]
    public void Sdk_is_used_only_in_the_adapters()
    {
        var problems = SdkUsageProblems(TrackedSources());

        // FluentAssertions lists only the first item: name them all.
        problems.Should().BeEmpty("only src/Xrmd.Sdk.Adapters may use the Microsoft SDK; all problems:\n{0}", string.Join("\n", problems));
    }

    [Fact]
    public void The_adapters_use_the_sdk()
    {
        // Without this, a pattern that matched nothing would let the rule above pass on any tree.
        TrackedSources().Where(s => s.Path.StartsWith(AdaptersFolder, StringComparison.Ordinal) && UsesSdk(s.Text))
            .Should().NotBeEmpty("the adapters compile against the Microsoft SDK, so the rule must see some of their files use it");
    }

    [Fact]
    public void A_file_outside_the_adapters_fails()
    {
        var sources = new[]
        {
            ("src/Xrmd.Core/B.cs", "using Microsoft.Crm.Sdk.Messages;\nclass B {}"),
            ("src/Xrmd.Core/A.cs", "using Microsoft.Xrm.Sdk;\nclass A {}"),
            ("src/Xrmd.Sdk.Adapters/C.cs", "using Microsoft.Xrm.Sdk;\nclass C {}"),
        };

        SdkUsageProblems(sources).Should().Equal(
            "src/Xrmd.Core/A.cs uses the Microsoft SDK: only src/Xrmd.Sdk.Adapters may (spec §5.5)",
            "src/Xrmd.Core/B.cs uses the Microsoft SDK: only src/Xrmd.Sdk.Adapters may (spec §5.5)");
    }

    [Fact]
    public void Files_of_the_adapters_pass()
    {
        var sources = new[]
        {
            ("src/Xrmd.Sdk.Adapters/A.cs", "using Microsoft.Xrm.Sdk;\nusing Microsoft.Xrm.Sdk.Query;"),
            ("src/Xrmd.Sdk.Adapters/Abstractions/Sdk/B.cs", "class B { Microsoft.PowerPlatform.Dataverse.Client.ServiceClient? C; }"),
        };

        SdkUsageProblems(sources).Should().BeEmpty();
    }

    [Fact]
    public void Unrelated_files_are_ignored()
    {
        var sources = new[]
        {
            ("src/Xrmd.Sdk.Adapters/A.cs", "using Microsoft.Xrm.Sdk;\nusing Microsoft.Xrm.Sdk.Query;"),
            ("src/Xrmd.Core/obj/B.cs", "using Microsoft.Xrm.Sdk;"),
            ("src/Xrmd.Core/bin/C.cs", "using Microsoft.Xrm.Sdk;"),
            ("src/Xrmd.Model/D.cs", "// using Microsoft.Xrm.Sdk;\nclass D {}"),
            ("src/Xrmd.Core/E.txt", "using Microsoft.Xrm.Sdk;"),
        };

        SdkUsageProblems(sources).Should().BeEmpty();
    }

    /// <summary>Each form of SDK use counts its file once: every using form and fully qualified names in code.</summary>
    [Theory]
    [InlineData("global using Microsoft.Xrm.Sdk;\nclass A {}")]
    [InlineData("global using global::Microsoft.Xrm.Sdk.Metadata;\nclass A {}")]
    [InlineData("using Sdk = Microsoft.Xrm.Sdk;\nclass A {}")]
    [InlineData("global using EntityMetadata = Microsoft.Xrm.Sdk.Metadata.EntityMetadata;\nclass A {}")]
    [InlineData("using static Microsoft.Crm.Sdk.Messages.SomeType;\nclass A {}")]
    [InlineData("class A { void M(Microsoft.Xrm.Sdk.Metadata.EntityMetadata e) {} }")]
    [InlineData("class A { static readonly object T = typeof(global::Microsoft.Xrm.Sdk.Entity); }")]
    [InlineData("class A { Microsoft.PowerPlatform.Dataverse.Client.ServiceClient? C; }")]
    [InlineData("class A { const string Url = \"https://x\"; object T = typeof(Microsoft.Crm.Sdk.Messages.WhoAmIRequest); }")]
    [InlineData("class A { /* note */ Microsoft.Xrm.Sdk.Entity? E; }")]
    public void Every_form_of_sdk_use_counts(string text)
    {
        var sources = new[] { ("src/Xrmd.Core/A.cs", text) };

        SdkUsageProblems(sources).Should().Equal(
            "src/Xrmd.Core/A.cs uses the Microsoft SDK: only src/Xrmd.Sdk.Adapters may (spec §5.5)");
    }

    /// <summary>Comments and string literals never count (see the remarks); nor does a look-alike identifier.</summary>
    [Theory]
    [InlineData("// uses Microsoft.Xrm.Sdk.Entity\nclass A {}")]
    [InlineData("/// <summary>Like <see cref=\"Microsoft.Xrm.Sdk.Metadata.EntityMetadata\"/>.</summary>\nclass A {}")]
    [InlineData("/* Microsoft.Xrm.Sdk.Entity\n   Microsoft.Crm.Sdk.Messages.X */\nclass A {}")]
    [InlineData("class A {} // global using Microsoft.Xrm.Sdk;")]
    [InlineData("class Microsoft_Xrm_Sdk_Entity {}")]
    [InlineData("class A { const string Name = \"Microsoft.Xrm.Sdk.Entity\"; }")]
    [InlineData("class A { const string Ns = @\"clr-namespace:Microsoft.Xrm.Sdk.Query;\"\" // \"; }")]
    [InlineData("class A { const string Xaml = \"\"\"\n  Microsoft.Xrm.Sdk.Workflow.Activities\n  \"\"\"; }")]
    [InlineData("class A { const char C = '\"'; const string S = \"Microsoft.Crm.Sdk.Proxy\"; }")]
    public void Comments_and_string_literals_do_not_count(string text)
    {
        var sources = new[] { ("src/Xrmd.Core/A.cs", text) };

        SdkUsageProblems(sources).Should().BeEmpty();
    }

    private static List<(string Path, string Text)> TrackedSources() =>
        ArchitectureTests.GitLsFiles("src")
            .Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Select(p => (Path: p, Text: File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, p))))
            .ToList();

    /// <summary>
    /// Names, in ordinal path order, each tracked .cs file under src/ that uses the SDK (see the remarks) and is not under
    /// src/Xrmd.Sdk.Adapters/. Files under a project's obj or bin folder are skipped.
    /// </summary>
    internal static List<string> SdkUsageProblems(IEnumerable<(string Path, string Text)> sources)
    {
        var problems = new List<string>();
        foreach (var (path, text) in sources.OrderBy(s => s.Path.Replace('\\', '/'), StringComparer.Ordinal))
        {
            var normalized = path.Replace('\\', '/');
            var parts = normalized.Split('/');
            if (parts.Length < 3 || parts[0] != "src" || !normalized.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                || parts.Skip(2).Any(p => p is "obj" or "bin"))
            {
                continue;
            }

            if (!normalized.StartsWith(AdaptersFolder, StringComparison.Ordinal) && UsesSdk(text))
            {
                problems.Add($"{normalized} uses the Microsoft SDK: only src/Xrmd.Sdk.Adapters may (spec §5.5)");
            }
        }

        return problems;
    }

    /// <summary>Whether <paramref name="text"/> uses an SDK namespace outside comments and string literals.</summary>
    internal static bool UsesSdk(string text)
    {
        var code = WithoutComments(text);
        return SdkUsing.IsMatch(code) || SdkQualifiedName.IsMatch(code);
    }

    /// <summary>
    /// <paramref name="text"/> with every <c>//</c> (also <c>///</c>) and <c>/* */</c> comment and every string and character
    /// literal blanked out (line breaks kept). A <c>//</c> inside a literal is not a comment.
    /// </summary>
    internal static string WithoutComments(string text)
    {
        var result = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
            }
            else if (c == '/' && next == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? text.Length : end + 2;
                Blank(result, text, i, end);
                i = end;
            }
            else if (c == '"')
            {
                var start = i;
                var quotes = 0;
                while (i + quotes < text.Length && text[i + quotes] == '"') quotes++;
                if (quotes >= 3)
                {
                    // Raw string literal: ends at the same number of quotes.
                    var end = text.IndexOf(new string('"', quotes), i + quotes, StringComparison.Ordinal);
                    i = end < 0 ? text.Length : end + quotes;
                }
                else
                {
                    var verbatim = false;
                    for (var k = i - 1; k >= 0 && text[k] is '$' or '@'; k--) verbatim |= text[k] == '@';
                    i++;
                    while (i < text.Length)
                    {
                        if (verbatim && text[i] == '"' && i + 1 < text.Length && text[i + 1] == '"') { i += 2; continue; }
                        if (!verbatim && text[i] == '\\') { i += 2; continue; }
                        if (text[i] == '"' || !verbatim && text[i] == '\n') { i++; break; }
                        i++;
                    }
                    i = Math.Min(i, text.Length);
                }
                Blank(result, text, start, i);
            }
            else if (c == '\'')
            {
                var start = i++;
                while (i < text.Length && text[i] != '\'' && text[i] != '\n') i += text[i] == '\\' ? 2 : 1;
                i = Math.Min(i + 1, text.Length);
                Blank(result, text, start, i);
            }
            else
            {
                result.Append(c);
                i++;
            }
        }
        return result.ToString();
    }

    /// <summary>Appends a space for <c>text[start..end]</c>, keeping its line breaks.</summary>
    private static void Blank(StringBuilder result, string text, int start, int end)
    {
        result.Append(' ');
        foreach (var ch in text.AsSpan(start, end - start)) if (ch == '\n') result.Append('\n');
    }
}
