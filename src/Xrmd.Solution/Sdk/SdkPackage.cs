using System.Xml.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Solution;

/// <summary>
/// The SDK view of a <see cref="SolutionPackage"/> for the importer's metadata half (S.2g2b, Decision 3): the package's metadata
/// lists and relationship descriptions as SDK objects, converted once (<see cref="Of"/>), and every other member of the package
/// forwarded by the same name. Transitional: removed with the importer's last SDK read (S.2g2c).
/// </summary>
/// <remarks>
/// The SDK objects are converted afresh and belong to the holder, which may change them (the importer sets a column's
/// <c>MetadataId</c> and a lookup's <c>Targets</c>); <see cref="Model"/> does not follow those changes.
/// </remarks>
internal sealed class SdkPackage
{
    private SdkPackage(SolutionPackage model)
    {
        Model = model;
        Entities = [.. model.Entities.Select(SdkTwin.Sdk)];
        Lookups = [.. model.Lookups.Select(l => SdkTwin.Sdk<LookupAttributeMetadata>(l))];
        Relationships = [.. model.Relationships.Select(SdkTwin.Sdk)];
        OptionSets = [.. model.OptionSets.Select(SdkTwin.Sdk)];
        RelationshipDescriptions = model.RelationshipDescriptions is { } descriptions
            ? descriptions.ToDictionary(d => d.Key, d => SdkTwin.Sdk(d.Value), Comparer(descriptions))
            : null;
    }

    /// <summary>The SDK view of <paramref name="package"/>: its lists converted item by item, in list order.</summary>
    public static SdkPackage Of(SolutionPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        return new SdkPackage(package);
    }

    /// <summary>The comparer of <paramref name="descriptions"/> (the reader's is case-insensitive).</summary>
    /// <exception cref="InvalidOperationException">A dictionary whose comparer cannot be read.</exception>
    private static IEqualityComparer<string> Comparer(IReadOnlyDictionary<string, LabelSet> descriptions) => descriptions switch
    {
        Dictionary<string, LabelSet> d => d.Comparer,
        System.Collections.Frozen.FrozenDictionary<string, LabelSet> f => f.Comparer,
        _ => throw new InvalidOperationException($"The comparer of a {descriptions.GetType().Name} of relationship descriptions cannot be read."),
    };

    /// <summary>The package this view was made of.</summary>
    public SolutionPackage Model { get; }

    /// <inheritdoc cref="SolutionPackage.Entities"/>
    public IReadOnlyList<EntityMetadata> Entities { get; }

    /// <inheritdoc cref="SolutionPackage.Lookups"/>
    public IReadOnlyList<LookupAttributeMetadata> Lookups { get; }

    /// <inheritdoc cref="SolutionPackage.Relationships"/>
    public IReadOnlyList<RelationshipMetadataBase> Relationships { get; }

    /// <inheritdoc cref="SolutionPackage.OptionSets"/>
    public IReadOnlyList<OptionSetMetadataBase> OptionSets { get; }

    /// <inheritdoc cref="SolutionPackage.RelationshipDescriptions"/>
    public IReadOnlyDictionary<string, Label>? RelationshipDescriptions { get; }

    public PackagePublisher Publisher => Model.Publisher;
    public PackageSolution Solution => Model.Solution;
    public IReadOnlyList<PackageRole> Roles => Model.Roles;
    public IReadOnlyList<OpaqueComponent> Opaque => Model.Opaque;
    public IReadOnlyList<PackageWebResource> WebResources => Model.WebResources;
    public IReadOnlyList<PackageAssembly> Assemblies => Model.Assemblies;
    public IReadOnlyList<PackageStep> Steps => Model.Steps;
    public IReadOnlyList<XElement> Unsupported => Model.Unsupported;
    public IReadOnlyList<(string EntityLogicalName, XElement Xml)> EntityUnsupported => Model.EntityUnsupported;
    public IReadOnlyList<(string EntityLogicalName, string LogicalName, string Type)> SkippedAttributes => Model.SkippedAttributes;
    public IReadOnlyList<(int Type, string SchemaNameOrId, int Behavior)> RootComponents => Model.RootComponents;
    public IReadOnlyDictionary<string, XElement> RelationshipMenus => Model.RelationshipMenus;
    public IReadOnlyDictionary<(int Type, string Key), XElement>? Unmodelled => Model.Unmodelled;
    public IReadOnlyList<PackageMissingDependency>? MissingDependencies => Model.MissingDependencies;
    public IReadOnlyDictionary<string, byte[]>? KeptFiles => Model.KeptFiles;
    public int DeclaredMissingDependencies => Model.DeclaredMissingDependencies;
    public IReadOnlyList<PackageFieldSecurityProfile>? FieldSecurityProfiles => Model.FieldSecurityProfiles;
    public IReadOnlyList<PackageCustomApi>? CustomApis => Model.CustomApis;
    public IReadOnlyDictionary<(int Type, string Key), PackageComponentSource>? Sources => Model.Sources;
    public IReadOnlyList<PackageWorkflow> Workflows => Model.Workflows;
    public IReadOnlyList<PackageEntityMap> EntityMaps => Model.EntityMaps;
    public IReadOnlyList<PackageEnvironmentVariable> EnvironmentVariables => Model.EnvironmentVariables;
    public IReadOnlyList<PackageCustomControl> CustomControls => Model.CustomControls;
}
