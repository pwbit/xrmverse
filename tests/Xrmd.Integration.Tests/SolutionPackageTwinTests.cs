using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Admin.Migration.Import;
using Xrmd.Admin.Migration.Planning;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Migration.Mapping;
using Xrmd.Model.Metadata;
using Xrmd.Migration.Planning;
using Xrmd.Solution;
using Xrmd.Solution.Layers;
using static Xrmd.Integration.Tests.MigrationTestPackage;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pin of the solution package between the reader and the importer (S.2g2b, Decision 4): what the package holds of each
/// input the solution goldens import (<c>package-lists.txt</c>, <c>package-lists-openproject365.txt</c>), and the diff solutions of the
/// migration (<c>diff-solutions.txt</c>). It is not an import or export golden: it records no answer, row or file of the server.
/// Every item and label of the package is read as <see cref="object"/> and converted by its runtime type, so that the test reads the
/// same whatever types the package's lists hold. Written once, never rewritten (<see cref="CoreDump.AssertGolden"/>).
/// </summary>
[Collection("xrmd")]
public sealed class SolutionPackageTwinTests(XrmdFixture fx) : IDisposable
{
    private const string PinDirectory = "solution-package-twin";

    private readonly string _root = System.IO.Directory.CreateTempSubdirectory("xrmd-twin-").FullName;

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string Root(int n) => System.IO.Directory.CreateDirectory(Path.Combine(_root, n.ToString(CultureInfo.InvariantCulture))).FullName;

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    private static string Sha(string text) => Sha(Encoding.UTF8.GetBytes(text));

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    // ---- the inputs --------------------------------------------------------------------------------------------------------

    /// <summary>The unmanaged file with the display name of <c>new_s2g2item</c> in 1036 only and the description of <c>new_s2g2choice</c> in 1033 and 1036.</summary>
    private static byte[] LabelsFile() => SolutionImportProbeTests.Rezip(SolutionImportProbeTests.UnmanagedFile(), (name, bytes) =>
    {
        if (name != "customizations.xml") return bytes;
        var doc = XDocument.Parse(Encoding.UTF8.GetString(bytes).TrimStart('﻿'));
        var table = doc.Descendants("EntityInfo").Elements("entity").Single(e => (string?)e.Attribute("Name") == "new_s2g2item");
        table.Element("LocalizedNames")!.ReplaceNodes(new XElement("LocalizedName", new XAttribute("description", "Element"), new XAttribute("languagecode", "1036")));
        var choice = doc.Descendants("optionset").Single(e => (string?)e.Attribute("Name") == "new_s2g2choice");
        choice.Element("Descriptions")!.ReplaceNodes(
            new XElement("Description", new XAttribute("description", "Choice"), new XAttribute("languagecode", "1033")),
            new XElement("Description", new XAttribute("description", "Choix"), new XAttribute("languagecode", "1036")));
        return Encoding.UTF8.GetBytes(doc.ToString(SaveOptions.DisableFormatting));
    });

    private static SolutionPackage Read(byte[] file)
    {
        var (solution, customizations, files) = SolutionZip.Read(file);
        return CustomizationsReader.Read(solution, customizations, files);
    }

    // ---- an item or a label, in both forms ------------------------------------------------------------------------------------

    /// <summary>The two JSON forms of a value of the package: the SDK form (<see cref="MetadataSerializer"/>) and the model form (<see cref="MetadataJson"/>).</summary>
    private readonly record struct Forms(string Sdk, string Model);

    /// <summary>
    /// An option the reader builds with <c>new OptionMetadata(label, value)</c> has no <c>ExternalValue</c>; it comes back from the model
    /// with the empty one the parameterless constructor sets (S.2g2b, Decision 4). That is the one difference a crossing makes.
    /// </summary>
    /// <remarks>Only the form with a following property is stripped; an option that ends with the empty value would fail the comparison, not pass it.</remarks>
    private static string WithoutEmptyExternalValue(string json) => json.Replace("\"ExternalValue\":\"\",", "", StringComparison.Ordinal);

    /// <summary>Fails with the first difference and its context when the crossing changed the JSON in any way but the empty <c>ExternalValue</c> of an option.</summary>
    private static void Same(string actual, string expected, string what)
    {
        if (WithoutEmptyExternalValue(actual) == WithoutEmptyExternalValue(expected)) return;
        var at = 0;
        while (at < actual.Length && at < expected.Length && actual[at] == expected[at]) at++;
        var from = Math.Max(0, at - 80);
        throw new Xunit.Sdk.XunitException($"{what}: the crossing changed the JSON at {at}.\n  before: …{expected[from..Math.Min(expected.Length, at + 160)]}\n  after:  …{actual[from..Math.Min(actual.Length, at + 160)]}");
    }

    private static string SdkJson(object sdk) => JsonSerializer.Serialize(sdk, sdk.GetType(), MetadataSerializer.Options);

    private static string ModelJson(object model) => JsonSerializer.Serialize(model, model.GetType(), MetadataJson.Options);

    /// <summary>
    /// The two forms of <paramref name="item"/>, a list item of the package (an SDK object or its model twin), after proving that it
    /// crosses SDK, model, SDK and model, SDK, model with the same JSON.
    /// </summary>
    private static Forms ItemForms(object item, string what)
    {
        string sdk, model;
        switch (item)
        {
            case EntityMetadata e:
                sdk = MetadataSerializer.Serialize(e);
                model = MetadataJson.Serialize(SdkTwin.Model(e));
                Same(MetadataSerializer.Serialize(SdkTwin.Sdk(SdkTwin.Model(e))), sdk, what);
                Same(MetadataJson.Serialize(SdkTwin.Model(SdkTwin.Sdk(SdkTwin.Model(e)))), model, what);
                break;
            case TableDefinition t:
                model = MetadataJson.Serialize(t);
                sdk = MetadataSerializer.Serialize(SdkTwin.Sdk(t));
                Same(MetadataJson.Serialize(SdkTwin.Model(SdkTwin.Sdk(t))), model, what);
                Same(MetadataSerializer.Serialize(SdkTwin.Sdk(SdkTwin.Model(SdkTwin.Sdk(t)))), sdk, what);
                break;
            case AttributeMetadata a:
                sdk = MetadataSerializer.SerializeAttribute(a);
                model = MetadataJson.SerializeColumn(SdkTwin.Model(a));
                Same(MetadataSerializer.SerializeAttribute(SdkTwin.Sdk(SdkTwin.Model(a))), sdk, what);
                Same(MetadataJson.SerializeColumn(SdkTwin.Model(SdkTwin.Sdk(SdkTwin.Model(a)))), model, what);
                break;
            case ColumnDefinition c:
                model = MetadataJson.SerializeColumn(c);
                sdk = MetadataSerializer.SerializeAttribute(SdkTwin.Sdk(c));
                Same(MetadataJson.SerializeColumn(SdkTwin.Model(SdkTwin.Sdk(c))), model, what);
                Same(MetadataSerializer.SerializeAttribute(SdkTwin.Sdk(SdkTwin.Model(SdkTwin.Sdk(c)))), sdk, what);
                break;
            case RelationshipMetadataBase r:
                sdk = MetadataSerializer.SerializeRelationship(r);
                model = MetadataJson.SerializeRelationship(SdkTwin.Model(r));
                Same(MetadataSerializer.SerializeRelationship(SdkTwin.Sdk(SdkTwin.Model(r))), sdk, what);
                Same(MetadataJson.SerializeRelationship(SdkTwin.Model(SdkTwin.Sdk(SdkTwin.Model(r)))), model, what);
                break;
            case RelationshipDefinition d:
                model = MetadataJson.SerializeRelationship(d);
                sdk = MetadataSerializer.SerializeRelationship(SdkTwin.Sdk(d));
                Same(MetadataJson.SerializeRelationship(SdkTwin.Model(SdkTwin.Sdk(d))), model, what);
                Same(MetadataSerializer.SerializeRelationship(SdkTwin.Sdk(SdkTwin.Model(SdkTwin.Sdk(d)))), sdk, what);
                break;
            case OptionSetMetadataBase o:
                sdk = MetadataSerializer.SerializeOptionSet(o);
                model = MetadataJson.SerializeChoiceSet(SdkTwin.Model(o));
                Same(MetadataSerializer.SerializeOptionSet(SdkTwin.Sdk(SdkTwin.Model(o))), sdk, what);
                Same(MetadataJson.SerializeChoiceSet(SdkTwin.Model(SdkTwin.Sdk(SdkTwin.Model(o)))), model, what);
                break;
            case ChoiceSetBase s:
                model = MetadataJson.SerializeChoiceSet(s);
                sdk = MetadataSerializer.SerializeOptionSet(SdkTwin.Sdk(s));
                Same(MetadataJson.SerializeChoiceSet(SdkTwin.Model(SdkTwin.Sdk(s))), model, what);
                Same(MetadataSerializer.SerializeOptionSet(SdkTwin.Sdk(SdkTwin.Model(SdkTwin.Sdk(s)))), sdk, what);
                break;
            default:
                throw new InvalidOperationException($"{what}: an item of type {item.GetType().FullName}.");
        }
        return new Forms(Sha(PrintedSdk(sdk)), Sha(model));
    }

    /// <summary>
    /// The SDK JSON whose digest is printed: an option's <c>ExternalValue</c> that is null or empty is left out, so that an absent and
    /// an empty one read alike (S.2g2b, Decision 4: the one difference a crossing makes, which <see cref="Same"/> also accepts).
    /// </summary>
    private static string PrintedSdk(string json) =>
        System.Text.RegularExpressions.Regex.Replace(
            System.Text.RegularExpressions.Regex.Replace(json, "\"ExternalValue\":(?:null|\"\"),", ""),
            ",\"ExternalValue\":(?:null|\"\")(?=})", "");

    /// <summary>The two forms of <paramref name="label"/> (an SDK <see cref="Label"/> or a model <see cref="LabelSet"/>; null reads as none), proved lossless.</summary>
    private static string LabelForms(object? label, string what)
    {
        string sdk, model;
        switch (label)
        {
            case null:
                return "none";
            case Label l:
                sdk = SdkJson(l);
                model = ModelJson(SdkTwin.Model(l)!);
                Same(SdkJson(SdkTwin.Sdk(SdkTwin.Model(l)!)), sdk, what);
                Same(ModelJson(SdkTwin.Model(SdkTwin.Sdk(SdkTwin.Model(l)!))!), model, what);
                break;
            case LabelSet set:
                model = ModelJson(set);
                sdk = SdkJson(SdkTwin.Sdk(set));
                Same(ModelJson(SdkTwin.Model(SdkTwin.Sdk(set))!), model, what);
                Same(SdkJson(SdkTwin.Sdk(SdkTwin.Model(SdkTwin.Sdk(set))!)), sdk, what);
                break;
            default:
                throw new InvalidOperationException($"{what}: a label of type {label.GetType().FullName}.");
        }
        return $"sdk {Sha(sdk)} model {Sha(model)}";
    }

    private static string Name(object item) => item switch
    {
        EntityMetadata e => e.LogicalName,
        TableDefinition t => t.LogicalName!,
        LookupAttributeMetadata l => l.EntityLogicalName + "." + l.LogicalName,
        LookupColumn l => l.EntityLogicalName + "." + l.LogicalName,
        RelationshipMetadataBase r => r.SchemaName,
        RelationshipDefinition d => d.SchemaName!,
        OptionSetMetadataBase o => o.Name,
        ChoiceSetBase s => s.Name!,
        _ => throw new InvalidOperationException(item.GetType().FullName),
    };

    private static void Items(StringBuilder text, string indent, SolutionPackage package)
    {
        void Section(string kind, IEnumerable<object> items)
        {
            foreach (var item in items)
            {
                var forms = ItemForms(item, kind + " " + Name(item));
                text.Append(indent).Append(kind).Append(' ').Append(Name(item)).Append(": sdk ").Append(forms.Sdk).Append(" model ").Append(forms.Model).Append('\n');
            }
        }
        Section("entity", package.Entities);
        Section("lookup", package.Lookups);
        Section("relationship", package.Relationships);
        Section("choice", package.OptionSets);
    }

    /// <summary>The key/value pairs of a dictionary of labels, by key in ordinal order, and whether it finds each key upper-cased.</summary>
    private static List<(string Key, object? Value)> Descriptions(object? dictionary)
    {
        var pairs = new List<(string Key, object? Value)>();
        if (dictionary is null) return pairs;
        var contains = dictionary.GetType().GetMethod("ContainsKey")!;
        foreach (var pair in (System.Collections.IEnumerable)dictionary)
        {
            var type = pair.GetType();
            var key = (string)type.GetProperty("Key")!.GetValue(pair)!;
            pairs.Add((key, type.GetProperty("Value")!.GetValue(pair)));
            ((bool)contains.Invoke(dictionary, [key.ToUpperInvariant()])!).Should().BeTrue($"the descriptions find '{key}' upper-cased");
        }
        return [.. pairs.OrderBy(p => p.Key, StringComparer.Ordinal)];
    }

    // ---- Package_is_todays --------------------------------------------------------------------------------------------------

    private static string Section(string input, byte[] file)
    {
        var package = Read(file);
        var text = new StringBuilder();
        text.Append("## ").Append(input).Append('\n');
        Items(text, "", package);

        text.Append("label publisher ").Append(LabelForms(package.Publisher.FriendlyName, "publisher")).Append('\n');
        text.Append("label solution ").Append(LabelForms(package.Solution.FriendlyName, "solution")).Append('\n');
        text.Append("label solution description ").Append(LabelForms(package.Solution.Description, "solution description")).Append('\n');
        foreach (var (key, value) in Descriptions(package.RelationshipDescriptions))
            text.Append("label relationship ").Append(key).Append(' ').Append(LabelForms(value, "relationship " + key)).Append('\n');
        foreach (var api in package.CustomApis ?? [])
        {
            text.Append("label customapi ").Append(api.UniqueName).Append(" displayname ").Append(LabelForms(api.DisplayName, api.UniqueName)).Append('\n');
            text.Append("label customapi ").Append(api.UniqueName).Append(" description ").Append(LabelForms(api.Description, api.UniqueName)).Append('\n');
            foreach (var field in api.RequestParameters.Concat(api.ResponseProperties))
            {
                text.Append("label customapi ").Append(api.UniqueName).Append('.').Append(field.UniqueName).Append(" displayname ")
                    .Append(LabelForms(field.DisplayName, field.UniqueName)).Append('\n');
                text.Append("label customapi ").Append(api.UniqueName).Append('.').Append(field.UniqueName).Append(" description ")
                    .Append(LabelForms(field.Description, field.UniqueName)).Append('\n');
            }
        }

        var (solutionXml, customizationsXml) = CustomizationsWriter.Write(package);
        text.Append("writer solution.xml ").Append(Sha(solutionXml.ToString(SaveOptions.DisableFormatting))).Append('\n');
        text.Append("writer customizations.xml ").Append(Sha(customizationsXml.ToString(SaveOptions.DisableFormatting))).Append('\n');
        foreach (var (path, content) in CustomizationsWriter.Files(package).OrderBy(f => f.Key, StringComparer.Ordinal))
            text.Append("writer file ").Append(path).Append(' ')
                .Append(SolutionImportProbeTests.BuiltAssemblyName(content) is null ? Sha(content) : "built at test time").Append('\n');

        foreach (var ((type, key), source) in (package.Sources ?? new Dictionary<(int Type, string Key), PackageComponentSource>())
                     .OrderBy(s => s.Key.Type).ThenBy(s => s.Key.Key, StringComparer.Ordinal))
        {
            var payload = LayerPayload.From(package, type, key);
            text.Append("payload ").Append(I(type)).Append(' ').Append(key).Append(' ')
                .Append(source.Files.Values.Any(f => SolutionImportProbeTests.BuiltAssemblyName(f) is not null) ? "built at test time" : Sha(payload)).Append('\n');
            SolutionPackage restore;
            try { restore = LayerPayload.ToPackage([(type, new Guid("d0d0d0d0-0000-4000-8000-000052c30000"), payload)]); }
            catch (Xrmd.Core.Errors.XrmdFaultException e)
            {
                text.Append("  restore refused: ").Append(e.Message).Append('\n');
                continue;
            }
            Items(text, "  ", restore);
        }
        return text.ToString();
    }

    private static string Lists(IEnumerable<(string Name, byte[] File)> inputs)
    {
        var text = new StringBuilder();
        foreach (var (name, file) in inputs) text.Append(Section(name, file));
        return text.ToString();
    }

    [Fact]
    public void Package_is_todays()
    {
        var inputs = SolutionImportProbeTests.KnownFiles.Value.Append(("s2g2t labels", LabelsFile()));
        CoreDump.AssertGolden("package-lists.txt", Lists(inputs), PinDirectory);
    }

    [OpenProject365Fact]
    public void Package_of_openproject365_is_todays()
    {
        CoreDump.AssertGolden("package-lists-openproject365.txt",
            Lists([("OpenProject365_1_0_1_1.zip", SolutionImportProbeTests.RealExport("OpenProject365_1_0_1_1.zip"))]), PinDirectory);
    }

    // ---- Diff_solutions_are_todays --------------------------------------------------------------------------------------------

    private MigrationPhaseHarness Host() => new(fx.WithOwnDatabase(b => b.UseSetting("Pipeline:AsyncWorkerEnabled", "true")), fx);

    private static System.Text.Json.Nodes.JsonObject Publisher(string name, string prefix) =>
        new() { ["uniqueName"] = name, ["prefix"] = prefix, ["optionValuePrefix"] = 20000, ["friendlyName"] = "Example" };

    /// <summary>A diff solution's version carries the date and time of the build (<c>1.20261209.1746.0</c>): written as <c>1.{date}.{time}.0</c>.</summary>
    private static readonly System.Text.RegularExpressions.Regex BuildVersion = new(@"(?<=\b1\.)\d{8}\.\d{4}(?=\.0\b)");

    private static void Print(StringBuilder text, string scenario, IEnumerable<DiffSolution> solutions, Func<string, string> kitNormalize)
    {
        string normalize(string t) => BuildVersion.Replace(kitNormalize(t), "{date}.{time}");
        text.Append("## ").Append(scenario).Append('\n');
        foreach (var s in solutions)
        {
            var (solution, customizations, _) = SolutionZip.Read(s.Zip);
            text.Append("solution ").Append(s.UniqueName).Append(' ').Append(normalize(s.Version)).Append('\n');
            text.Append("solution.xml\n").Append(normalize(solution.ToString())).Append('\n');
            text.Append("customizations.xml\n").Append(normalize(customizations.ToString())).Append('\n');
        }
    }

    [Fact]
    public async Task Diff_solutions_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        string Normalize(string text) => GuardKit.Normalize(kit, text);
        var text = new StringBuilder();

        // One publisher.
        await using (var h = Host())
        {
            await MigrationPlanTests.AddTierAsync(h, fx);
            var package = SourceSchemaFixture.Package(Root(1));
            var plan = MigrationDiffSolutionTests.Decide(PlanReader.Read((await MigrationPlanTests.DryRunAsync(fx, h, package))["plan"]!.GetValue<string>()), _ => true);
            Print(text, "one publisher",
                DiffSolutionBuilder.Build(await MigrationDiffSolutionTests.SchemaAsync(package), plan, MapSet.Combine([]), MigrationDiffSolutionTests.Store(h)), Normalize);
        }

        // Two publishers.
        await using (var h = Host())
        {
            await MigrationPlanTests.AddTierAsync(h, fx);
            var schema = SourceSchemaFixture.Schema();
            schema["publishers"]!.AsArray().Add(Publisher("xvpublisher", "xv"));
            var xv = schema["columns"]!.AsArray()[3]!.DeepClone().AsObject();
            xv["column"] = "xv_note";
            xv["metadata"]!["LogicalName"] = "xv_note";
            xv["metadata"]!["SchemaName"] = "xv_note";
            schema["columns"]!.AsArray().Add(xv);
            var package = SourceSchemaFixture.Package(Root(2), schema, p => { });
            var plan = MigrationDiffSolutionTests.Decide(PlanReader.Read((await MigrationPlanTests.DryRunAsync(fx, h, package))["plan"]!.GetValue<string>()), _ => true);
            plan = plan with { Components = [.. plan.Components, new PlanComponent(PlanKind.Column, "xv_note", Table: "account", Type: "String", Rows: 1, Create: true)] };
            Print(text, "two publishers",
                DiffSolutionBuilder.Build(await MigrationDiffSolutionTests.SchemaAsync(package), plan, MapSet.Combine([]), MigrationDiffSolutionTests.Store(h)), Normalize);
        }

        // An archive entry.
        await using (var h = Host())
        {
            await MigrationPlanTests.AddTierAsync(h, fx);
            var catalog = MigrationArchiveTests.Catalog();
            var package = SourceSchemaFixture.Package(Root(3),
                more: p => p.Candidate("quote", "quoteid", [Record(Guid.NewGuid(), ("name", new Xrmd.Migration.Records.StringValue("Offer 1")))]),
                maps: new PackageMapsPart([], catalog));
            var plan = MigrationDiffSolutionTests.Decide(PlanReader.Read((await MigrationPlanTests.DryRunAsync(fx, h, package))["plan"]!.GetValue<string>()), _ => true);
            Print(text, "an archive entry",
                DiffSolutionBuilder.Build(await MigrationDiffSolutionTests.SchemaAsync(package), plan, MapSet.Combine([]), MigrationDiffSolutionTests.Store(h), catalog), Normalize);
        }

        // A column of another publisher on a new table.
        await using (var h = Host())
        {
            await MigrationPlanTests.AddTierAsync(h, fx);
            var schema = SourceSchemaFixture.Schema();
            schema["publishers"]!.AsArray().Add(Publisher("xvpublisher", "xv"));
            var package = SourceSchemaFixture.Package(Root(4), schema);
            var plan = MigrationDiffSolutionTests.Decide(PlanReader.Read((await MigrationPlanTests.DryRunAsync(fx, h, package))["plan"]!.GetValue<string>()), _ => true);
            plan = plan with { Components = [.. plan.Components, new PlanComponent(PlanKind.Column, "xv_flag", Table: "new_project", Type: "String", Rows: 1, Create: true)] };
            var xv = schema["columns"]!.AsArray()[0]!.DeepClone().AsObject();
            xv["column"] = "xv_flag";
            xv["metadata"]!["LogicalName"] = "xv_flag";
            xv["metadata"]!["SchemaName"] = "xv_flag";
            xv["metadata"]!["RequiredLevel"] = new System.Text.Json.Nodes.JsonObject { ["Value"] = "None" };
            var source = await MigrationDiffSolutionTests.SchemaAsync(package);
            source = source with { Columns = [.. source.Columns, new SourceSchemaColumn("new_project", "xv_flag", "String", (System.Text.Json.Nodes.JsonObject)xv["metadata"]!, null)] };
            Print(text, "a column of another publisher on a new table",
                DiffSolutionBuilder.Build(source, plan, MapSet.Combine([]), MigrationDiffSolutionTests.Store(h)), Normalize);
        }

        CoreDump.AssertGolden("diff-solutions.txt", text.ToString(), PinDirectory);
    }
}
