using System.Reflection;
using System.Runtime.ExceptionServices;
using FluentAssertions;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// S.2f6d2, Decision 4: <c>MetadataWireNames</c>, the wire names of the metadata routes on the model, answers as today's SDK reflection
/// (<see cref="MetadataRoutesAsBefore"/>) did: the <c>$select</c> names of <c>EntityDefinitions</c> and the cast check of a column. No
/// database. <c>MetadataWireNames</c> is internal, so it is called by reflection.
/// </summary>
public class MetadataWireNameTests
{
    private const string WireNamesTypeName = "Xrmd.WebApi.MetadataWireNames";
    private const string Ns = "Microsoft.Dynamics.CRM.";

    private static Type WireNamesType =>
        typeof(ODataJson).Assembly.GetType(WireNamesTypeName) ?? throw new InvalidOperationException($"{WireNamesTypeName} not found.");

    private static object? Member(string name) =>
        WireNamesType.GetProperty(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
        ?? WireNamesType.GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
        ?? throw new InvalidOperationException($"MetadataWireNames.{name} not found.");

    private static void EnsureCast(ColumnDefinition column, string cast)
    {
        var method = WireNamesType.GetMethod("EnsureCast", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)
                     ?? throw new InvalidOperationException("MetadataWireNames.EnsureCast not found.");
        try
        {
            method.Invoke(null, [column, cast]);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
        }
    }

    [Fact]
    public void Entity_property_names_are_the_sdk_names()
    {
        var names = (IReadOnlySet<string>)Member("EntityProperties")!;

        names.Should().BeEquivalentTo(MetadataRoutesAsBefore.EntityProperties);
    }

    /// <summary>The cast table names exactly the public SDK classes assignable to <see cref="AttributeMetadata"/>, no more, no fewer.</summary>
    [Fact]
    public void Column_casts_are_the_sdk_column_classes()
    {
        var casts = (IReadOnlyDictionary<string, Type>)Member("ColumnCasts")!;

        casts.Keys.Except(MetadataRoutesAsBefore.ColumnTypeNames, StringComparer.Ordinal).Should().BeEmpty("no cast names a class the SDK lacks");
        MetadataRoutesAsBefore.ColumnTypeNames.Except(casts.Keys, StringComparer.Ordinal).Should().BeEmpty("every SDK column class is a cast");
    }

    /// <summary>
    /// Every column of the metadata corpus (<c>tests/fixtures/metadata-golden/</c>: the column files of <c>full/</c> and the columns of
    /// the tables of <c>tables/</c>) and its SDK twin (<see cref="SdkMetadataBridge"/><c>.ToSdk</c>, the stored SDK view), cast to each
    /// public SDK class assignable to <see cref="AttributeMetadata"/>, to <c>AttributeMetadata</c> and <c>EnumAttributeMetadata</c>, to an
    /// unknown name, to a name in lower case and to a name without the namespace: both checks pass, or both throw the same fault.
    /// </summary>
    [Fact]
    public void Casts_answer_as_the_sdk()
    {
        var columns = CorpusColumns().ToList();
        var concrete = typeof(ColumnDefinition).Assembly.GetExportedTypes()
            .Where(t => t.IsClass && !t.IsAbstract && typeof(ColumnDefinition).IsAssignableFrom(t)).ToList();
        columns.Select(c => c.Column.GetType()).Distinct().Should().BeEquivalentTo(concrete, "the corpus holds every model column class");

        var casts = MetadataRoutesAsBefore.ColumnTypeNames.Select(n => Ns + n)
            .Concat([
                Ns + nameof(AttributeMetadata), Ns + nameof(EnumAttributeMetadata), Ns + "NoSuchAttributeMetadata",
                (Ns + nameof(StringAttributeMetadata)).ToLowerInvariant(), nameof(StringAttributeMetadata),
            ])
            .Distinct(StringComparer.Ordinal).ToList();

        var differences = new List<string>();
        var checks = 0;
        foreach (var (label, column) in columns)
        {
            var twin = SdkMetadataBridge.ToSdk(column);
            foreach (var cast in casts)
            {
                checks++;
                var sdk = Outcome(() => MetadataRoutesAsBefore.EnsureCast(twin, cast));
                var model = Outcome(() => EnsureCast(column, cast));
                if (sdk != model) differences.Add($"{label} cast '{cast}': SDK {sdk} | model {model}");
            }
        }

        differences.Should().BeEmpty();
        checks.Should().BeGreaterThan(0);
    }

    private static string Outcome(Action check)
    {
        try
        {
            check();
            return "passes";
        }
        catch (XrmdFaultException f)
        {
            return $"{nameof(XrmdFaultException)} {f.ErrorCode:X8} {f.HttpStatus} {f.Message}";
        }
        catch (Exception e)
        {
            return $"{e.GetType().FullName} {e.Message}";
        }
    }

    private static IEnumerable<(string Label, ColumnDefinition Column)> CorpusColumns()
    {
        var corpus = Path.Combine(RepoRoot(), "tests", "fixtures", "metadata-golden");
        foreach (var file in Directory.EnumerateFiles(Path.Combine(corpus, "full"), "*AttributeMetadata*.json").Order(StringComparer.Ordinal))
            yield return ("full/" + Path.GetFileName(file), MetadataJson.DeserializeColumn(File.ReadAllText(file)));
        foreach (var file in Directory.EnumerateFiles(Path.Combine(corpus, "tables"), "*.json").Order(StringComparer.Ordinal))
        {
            var table = MetadataJson.DeserializeTable(File.ReadAllText(file));
            foreach (var column in table.Attributes ?? [])
                yield return ($"tables/{Path.GetFileName(file)} {column.LogicalName}", column);
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("xrmverse.sln not found.");
    }
}
