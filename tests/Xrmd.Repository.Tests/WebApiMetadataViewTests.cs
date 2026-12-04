using System.Text.RegularExpressions;
using FluentAssertions;

namespace Xrmd.Repository.Tests;

/// <summary>
/// S.2f6a: the Web API reads table, column and relationship definitions on the model (<c>Xrmd.Model.Metadata</c>), not through the SDK
/// view of the metadata store. The code of each file but the two metadata endpoints (outside comments and string literals) names no
/// SDK metadata class, calls no SDK view read and has no <c>using Xrmd.Metadata.Sdk;</c>; the OData layer files use no SDK namespace
/// at all.
/// </summary>
public sealed class WebApiMetadataViewTests
{
    /// <summary>
    /// The files that keep the SDK view: <c>MetadataController.cs</c> (the metadata definitions as JSON, S.2f6d) and
    /// <c>OrganizationSoapEndpoint.cs</c> (the SOAP endpoint, S.2i). Every other file reads metadata on the model (S.2f6a Tasks 2
    /// and 3: the OData layer, the entity-set routes, the actions and the functions).
    /// </summary>
    private static readonly string[] ViewFiles =
    [
        "src/Xrmd.WebApi/MetadataController.cs", "src/Xrmd.WebApi/OrganizationSoapEndpoint.cs",
    ];

    private static readonly Regex ViewUsing = new(@"\bXrmd\.Metadata\.Sdk\b", RegexOptions.CultureInvariant);

    /// <summary>The OData layer files, which use no SDK namespace.</summary>
    private static readonly string[] SdkFreeFiles =
    [
        "src/Xrmd.WebApi/ODataEdmModelBuilder.cs", "src/Xrmd.WebApi/ODataExpand.cs", "src/Xrmd.WebApi/ODataQueryParser.cs",
        "src/Xrmd.WebApi/WebApiHiddenAttributes.cs",
    ];

    private static readonly Regex SdkMetadataName = new(
        @"\b(?:EntityMetadata|\w*AttributeMetadata|\w*RelationshipMetadata\w*|OptionSetMetadata\w*)\b", RegexOptions.CultureInvariant);

    private static readonly Regex SdkViewRead = new(
        @"\b(?:GetEntity|GetEntityBySetName|GetEntityByObjectTypeCode|GetAllEntities|GetOneToManyRelationships|GetManyToManyRelationships"
        + @"|GetRelationship|GetOptionSet|GetAllOptionSets|GetHierarchicalRelationship)\(", RegexOptions.CultureInvariant);

    private static readonly Lazy<IReadOnlyList<string>> Tracked = new(() => ArchitectureTests.GitLsFiles("src/Xrmd.WebApi").ToList());

    [Fact]
    public void Web_api_reads_metadata_on_the_model()
    {
        Tracked.Value.Should().Contain(ViewFiles);
        var problems = new List<string>();
        foreach (var path in ModelFiles())
        {
            var code = SdkUsageTests.WithoutComments(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, path)));
            problems.AddRange(SdkMetadataName.Matches(code).Select(m => $"{path}: names {m.Value}"));
            problems.AddRange(SdkViewRead.Matches(code).Select(m => $"{path}: calls {m.Value}"));
        }
        foreach (var path in SdkFreeFiles)
            if (SdkUsageTests.UsesSdk(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, path))))
                problems.Add($"{path}: uses an SDK namespace");

        problems.Should().BeEmpty("all problems:\n{0}", string.Join("\n", problems));
    }

    [Fact]
    public void Only_the_metadata_endpoints_use_the_view()
    {
        // Xrmd.Metadata.Sdk holds only SdkMetadataView, SdkTwin and SdkViewCache, so a file that does not name the namespace (a
        // using, a global using, a using static, an alias or a qualified name) reads no SDK view and calls no ToModel() on one.
        var problems = ModelFiles()
            .Where(path => ViewUsing.IsMatch(SdkUsageTests.WithoutComments(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, path)))))
            .Select(path => $"{path}: uses Xrmd.Metadata.Sdk")
            .ToList();

        problems.Should().BeEmpty("all problems:\n{0}", string.Join("\n", problems));
    }

    /// <summary>Every tracked <c>.cs</c> file under <c>src/Xrmd.WebApi</c> but <see cref="ViewFiles"/>.</summary>
    private static List<string> ModelFiles()
    {
        var files = Tracked.Value
            .Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !ViewFiles.Contains(p, StringComparer.Ordinal))
            .ToList();
        files.Should().NotBeEmpty();
        return files;
    }
}
