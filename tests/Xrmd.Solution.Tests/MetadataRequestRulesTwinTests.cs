using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;
using Xrmd.Solution.Layers;

namespace Xrmd.Solution.Tests;

/// <summary>
/// S.2f6d1 (Decision 6): the model members of <see cref="MetadataRequestRules"/> and <see cref="ManagedProperties"/> answer as their
/// SDK twins. Every input is built with the SDK types; its model twin is <see cref="SdkMetadataBridge"/>'s <c>ToModel</c> of it. The
/// definitions are those of the metadata corpus (<c>tests/fixtures/metadata-golden/</c>: the tables of <c>tables/</c> and
/// <c>full/EntityMetadata*</c>, the columns of <c>full/*AttributeMetadata*</c>, the global choices of <c>full/OptionSetMetadata*</c>), as
/// <c>MetadataCorpus</c> reads them, and the create inputs of the metadata write probe (<c>WebApiMetadataWriteProbeTests</c>). A rule's
/// outcome is its list of names, in order, or its fault (exception type, code, status and text).
/// </summary>
public sealed class MetadataRequestRulesTwinTests
{
    private static readonly string Corpus = Path.Combine(RepoRoot(), "tests", "fixtures", "metadata-golden");

    // ==== the corpus ==============================================================================================================

    private static IEnumerable<(string Name, EntityMetadata Entity)> Tables() =>
        Directory.EnumerateFiles(Path.Combine(Corpus, "tables"), "*.json")
            .Concat(Directory.EnumerateFiles(Path.Combine(Corpus, "full"), "EntityMetadata*.json"))
            .Order(StringComparer.Ordinal)
            .Select(f => (Path.GetRelativePath(Corpus, f), ReadTable(File.ReadAllText(f))));

    /// <summary>
    /// A corpus table as the SDK reads it. The SDK reader cannot read <c>Privileges</c> (no usable constructor) nor
    /// <c>Keys[].AsyncJob</c>, so those are left out of the <c>full/</c> instances that carry them, as a request cannot carry them either.
    /// </summary>
    private static EntityMetadata ReadTable(string json)
    {
        var node = JsonNode.Parse(json)!.AsObject();
        node.Remove(nameof(EntityMetadata.Privileges));
        if (node[nameof(EntityMetadata.Keys)] is JsonArray keys)
            foreach (var key in keys.OfType<JsonObject>()) key.Remove(nameof(EntityKeyMetadata.AsyncJob));
        return MetadataSerializer.Deserialize(node.ToJsonString());
    }

    private static IEnumerable<(string Name, AttributeMetadata Attribute)> Columns() =>
        Directory.EnumerateFiles(Path.Combine(Corpus, "full"), "*AttributeMetadata*.json")
            .Order(StringComparer.Ordinal)
            .Select(f => (Path.GetRelativePath(Corpus, f), MetadataSerializer.DeserializeAttribute(File.ReadAllText(f))));

    /// <summary>The columns of the corpus tables (checked unchanged and by the create rule only: their number makes every mutation slow).</summary>
    private static IEnumerable<(string Name, AttributeMetadata Attribute)> TableColumns() =>
        Tables().SelectMany(t => (t.Entity.Attributes ?? []).Select(a => ($"{t.Name}/{a.LogicalName}", a)));

    private static IEnumerable<(string Name, OptionSetMetadata Choice)> Choices() =>
        Directory.EnumerateFiles(Path.Combine(Corpus, "full"), "OptionSetMetadata*.json")
            .Order(StringComparer.Ordinal)
            .Select(f => (Path.GetRelativePath(Corpus, f), (OptionSetMetadata)MetadataSerializer.DeserializeOptionSet(File.ReadAllText(f))));

    // ==== the create inputs of the metadata write probe (WebApiMetadataWriteProbeTests) ========================================
    // Copies of its builders (MadeEntity, Primary, TextColumn, MemoColumn, PickColumn, ImageColumn, SecretColumn, Lookup, CustomerLookup)
    // and of the create variants of its SdkCases (server-owned values, Keys, audit, ownership); keep them in step with the probe.


    private static Label Lbl(string text) => new(text, 1033);

    private static Label Lbl2(string text, string other)
    {
        var label = new Label { LocalizedLabels = { new LocalizedLabel(text, 1033), new LocalizedLabel(other, 1036) } };
        label.UserLocalizedLabel = new LocalizedLabel(text, 1033);
        return label;
    }

    private static AttributeRequiredLevelManagedProperty Level(AttributeRequiredLevel level = AttributeRequiredLevel.None) => new(level);

    private static T With<T>(T target, string property, object? value)
    {
        typeof(T).GetProperty(property, BindingFlags.Public | BindingFlags.Instance)!.SetValue(target, value);
        return target;
    }

    private static EntityMetadata MadeEntity() => new()
    {
        LogicalName = "new_f6d1made", SchemaName = "new_F6d1Made", DisplayName = Lbl("F6d1 made"), DisplayCollectionName = Lbl("F6d1 mades"),
        OwnershipType = OwnershipTypes.UserOwned,
    };

    private static StringAttributeMetadata Primary() => new()
    {
        LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = Lbl("Name"), RequiredLevel = Level(),
    };

    private static IEnumerable<(string Name, EntityMetadata Entity)> CreateEntities()
    {
        yield return ("made", MadeEntity());
        var full = MadeEntity();
        full.MetadataId = new Guid("d0d0d0d0-0000-4000-8000-0000f6d10001");
        With(full, nameof(EntityMetadata.IsManaged), true);
        With(full, nameof(EntityMetadata.IsCustomEntity), true);
        full.DisplayName = Lbl2("F6d1 made", "F6d1 fait");
        full.Description = Lbl2("Made by the probe", "Fait par la sonde");
        full.IsAuditEnabled = new BooleanManagedProperty(true) { CanBeChanged = true };
        yield return ("server-owned values and labels", full);
        var keys = MadeEntity();
        With(keys, nameof(EntityMetadata.Keys),
            new[] { new EntityKeyMetadata { LogicalName = "new_f6d1key", SchemaName = "new_F6d1Key", KeyAttributes = ["new_name"], DisplayName = Lbl("Key") } });
        yield return ("Keys", keys);
        var audit = MadeEntity();
        audit.IsAuditEnabled = new BooleanManagedProperty(true) { CanBeChanged = false };
        yield return ("IsAuditEnabled with CanBeChanged false", audit);
        var managedName = MadeEntity();
        managedName.IsAuditEnabled = With(new BooleanManagedProperty(true), nameof(BooleanManagedProperty.ManagedPropertyLogicalName), "other");
        yield return ("IsAuditEnabled with another ManagedPropertyLogicalName", managedName);
        foreach (var ownership in new OwnershipTypes?[]
                 {
                     null, OwnershipTypes.None, OwnershipTypes.UserOwned, OwnershipTypes.TeamOwned, OwnershipTypes.BusinessOwned,
                     OwnershipTypes.OrganizationOwned, OwnershipTypes.BusinessParented, OwnershipTypes.BusinessOwned | OwnershipTypes.TeamOwned,
                     (OwnershipTypes)64,
                 })
        {
            var owned = MadeEntity();
            owned.OwnershipType = ownership;
            yield return ($"OwnershipType {ownership?.ToString() ?? "null"}", owned);
        }
        var primaryName = MadeEntity();
        With(primaryName, nameof(EntityMetadata.PrimaryNameAttribute), "new_other");
        yield return ("PrimaryNameAttribute of another column", primaryName);
        var offline = MadeEntity();
        offline.IsActivity = true;
        offline.IsAvailableOffline = false;
        yield return ("an activity not available offline", offline);
        var activity = MadeEntity();
        activity.IsActivity = true;
        activity.IsAvailableOffline = true;
        yield return ("an activity available offline", activity);
        var color = MadeEntity();
        color.EntityColor = "#FF0000";
        yield return ("EntityColor", color);
        var elastic = MadeEntity();
        elastic.TableType = "Elastic";
        yield return ("TableType Elastic", elastic);
        var unknownType = MadeEntity();
        unknownType.TableType = "Virtual";
        yield return ("TableType Virtual", unknownType);
    }

    private static IEnumerable<(string Name, AttributeMetadata Attribute)> CreateColumns()
    {
        yield return ("primary", Primary());
        var primary = Primary();
        primary.MetadataId = new Guid("d0d0d0d0-0000-4000-8000-0000f6d10002");
        primary.RequiredLevel = Level(AttributeRequiredLevel.ApplicationRequired);
        primary.DisplayName = Lbl2("Name", "Nom");
        yield return ("primary, server-owned values and labels", primary);
        yield return ("text", new StringAttributeMetadata { LogicalName = "new_f6d1text", SchemaName = "new_F6d1Text", MaxLength = 100, DisplayName = Lbl("Text"), RequiredLevel = Level() });
        yield return ("memo", new MemoAttributeMetadata { LogicalName = "new_f6d1memo", SchemaName = "new_F6d1Memo", MaxLength = 2000, DisplayName = Lbl("Memo"), RequiredLevel = Level() });
        yield return ("picklist", new PicklistAttributeMetadata
        {
            LogicalName = "new_f6d1pick", SchemaName = "new_F6d1Pick", DisplayName = Lbl("Pick"), RequiredLevel = Level(),
            OptionSet = new OptionSetMetadata(new OptionMetadataCollection([new(Lbl("One"), 1), new(Lbl("Two"), 2)]))
                { IsGlobal = false, OptionSetType = OptionSetType.Picklist },
        });
        yield return ("image", new ImageAttributeMetadata { LogicalName = "new_f6d1image", SchemaName = "new_F6d1Image", DisplayName = Lbl("Image"), RequiredLevel = Level() });
        yield return ("secured", new StringAttributeMetadata
        {
            LogicalName = "new_f6d1secret", SchemaName = "new_F6d1Secret", MaxLength = 100, DisplayName = Lbl("Secret"), RequiredLevel = Level(), IsSecured = true,
        });
        yield return ("lookup", new LookupAttributeMetadata { LogicalName = "new_f6d1lookupid", SchemaName = "new_F6d1LookupId", DisplayName = Lbl("Lookup"), RequiredLevel = Level() });
        yield return ("customer lookup", new LookupAttributeMetadata { LogicalName = "new_f6d1customerid", SchemaName = "new_F6d1CustomerId", DisplayName = Lbl("Customer"), RequiredLevel = Level() });
        var audited = Primary();
        audited.IsAuditEnabled = new BooleanManagedProperty(false) { CanBeChanged = false };
        yield return ("IsAuditEnabled with CanBeChanged false", audited);
        var searchable = Primary();
        searchable.IsValidForAdvancedFind = new BooleanManagedProperty(false);
        yield return ("IsValidForAdvancedFind false", searchable);
        var inherited = Primary();
        With(inherited, nameof(AttributeMetadata.InheritsFrom), "new_other");
        yield return ("InheritsFrom", inherited);
        var sorted = Primary();
        sorted.IsSortableEnabled = new BooleanManagedProperty(true);
        yield return ("IsSortableEnabled true", sorted);
        var unique = new UniqueIdentifierAttributeMetadata { LogicalName = "new_f6d1madeid", SchemaName = "new_F6d1MadeId" };
        unique.IsAuditEnabled = new BooleanManagedProperty(false);
        yield return ("primary key with IsAuditEnabled false", unique);
    }

    /// <summary>
    /// <c>IsAuditEnabled</c> updates of a table: <c>CanBeChanged</c> false sent on a setting that can change, <c>CanBeChanged</c> true sent
    /// explicitly on one that cannot (the same value and another), another <c>ManagedPropertyLogicalName</c>, and the value changed.
    /// </summary>
    private static IEnumerable<(string Name, EntityMetadata Current, EntityMetadata Changes)> AuditUpdates()
    {
        foreach (var (name, current, changes) in AuditPairs())
        {
            var table = MadeEntity();
            table.IsAuditEnabled = current;
            var sent = MetadataSerializer.Clone(table);
            sent.IsAuditEnabled = changes;
            yield return ($"IsAuditEnabled {name}", MetadataSerializer.Clone(table), sent);
        }
    }

    /// <summary>The <see cref="AuditUpdates"/> of a column (the probe's primary column).</summary>
    private static IEnumerable<(string Name, AttributeMetadata Current, AttributeMetadata Changes)> AuditColumnUpdates()
    {
        foreach (var (name, current, changes) in AuditPairs())
        {
            var column = Primary();
            column.IsAuditEnabled = current;
            var sent = MetadataSerializer.Clone<AttributeMetadata>(column);
            sent.IsAuditEnabled = changes;
            yield return ($"IsAuditEnabled {name}", MetadataSerializer.Clone<AttributeMetadata>(column), sent);
        }
    }

    private static IEnumerable<(string Name, BooleanManagedProperty Current, BooleanManagedProperty Changes)> AuditPairs()
    {
        BooleanManagedProperty Flag(bool value, bool canBeChanged, string? managed = "canmodifyauditsettings") =>
            With(new BooleanManagedProperty(value) { CanBeChanged = canBeChanged }, nameof(BooleanManagedProperty.ManagedPropertyLogicalName), managed);
        yield return ("CanBeChanged false sent on a setting that can change", Flag(false, true), Flag(false, false));
        yield return ("CanBeChanged true sent explicitly on a setting that cannot change", Flag(false, false), Flag(false, true));
        yield return ("CanBeChanged true sent explicitly with another value", Flag(false, false), Flag(true, true));
        yield return ("another value on a setting that cannot change", Flag(true, false), Flag(false, false));
        yield return ("another value on a setting that can change", Flag(true, true), Flag(false, true));
        yield return ("another ManagedPropertyLogicalName", Flag(true, true), Flag(true, true, "other"));
        yield return ("no ManagedPropertyLogicalName", Flag(true, true), Flag(true, true, null));
        yield return ("unchanged", Flag(true, true), Flag(true, true));
    }

    // ==== the tests ===============================================================================================================

    /// <summary>
    /// S.2f6d1 (Decision 6): over every table, column and global choice of the corpus as the current definition, and each change of
    /// <see cref="Changes"/>, the update rules give the same names in the same order; the create rules give no fault on both sides or
    /// the same fault, over the same definitions and the probe's create inputs.
    /// </summary>
    [Fact]
    public void Model_rules_answer_as_the_sdk_rules()
    {
        var differences = new List<string>();
        var skipped = 0;
        // Per rule: the cases compared, those with names, those with a fault.
        var counts = new SortedDictionary<string, (int Cases, int Names, int Faults)>(StringComparer.Ordinal);
        void Same(string what, string sdk, string model)
        {
            var rule = what[..what.IndexOf(' ', StringComparison.Ordinal)];
            var (cases, names, faults) = counts.GetValueOrDefault(rule);
            counts[rule] = (cases + 1,
                names + (sdk.StartsWith("[", StringComparison.Ordinal) && sdk != "[]" ? 1 : 0),
                faults + (sdk.StartsWith(nameof(XrmdFaultException), StringComparison.Ordinal) ? 1 : 0));
            if (sdk != model) differences.Add($"{what}\n    sdk:   {sdk}\n    model: {model}");
        }

        foreach (var (name, entity) in Tables())
        {
            var current = SdkMetadataBridge.ToModel(entity);
            foreach (var (change, json) in Changes(Node(entity, typeof(EntityMetadata)), Node(new EntityMetadata(), typeof(EntityMetadata)), typeof(EntityMetadata)))
            {
                if (Read(json, MetadataSerializer.Deserialize, ref skipped) is not { } sdkChanges) continue;
                var modelChanges = SdkMetadataBridge.ToModel(sdkChanges);
                Same($"UnappliedEntityChanges {name}, {change}",
                    Outcome(() => MetadataRequestRulesSdk.UnappliedEntityChanges(entity, sdkChanges)),
                    Outcome(() => MetadataRequestRules.UnappliedEntityChanges(current, modelChanges)));
                CreateEntityRules($"{name}, {change}", sdkChanges, modelChanges, Same);
            }
        }

        foreach (var (name, entity) in CreateEntities())
            CreateEntityRules(name, entity, SdkMetadataBridge.ToModel(entity), Same);

        foreach (var (name, current, changes) in AuditUpdates())
            Same($"UnappliedEntityChanges {name}",
                Outcome(() => MetadataRequestRulesSdk.UnappliedEntityChanges(current, changes)),
                Outcome(() => MetadataRequestRules.UnappliedEntityChanges(SdkMetadataBridge.ToModel(current), SdkMetadataBridge.ToModel(changes))));

        foreach (var (name, current, changes) in AuditColumnUpdates())
            AttributeRules(name, current, SdkMetadataBridge.ToModel(current), changes, SdkMetadataBridge.ToModel(changes), Same);

        // Every column of full/ and one column of each type per corpus table: each change.
        var mutated = Columns().Concat(Tables().SelectMany(t => (t.Entity.Attributes ?? [])
            .DistinctBy(a => a.GetType()).Select(a => ($"{t.Name}/{a.LogicalName}", a))));
        foreach (var (name, attribute) in mutated)
        {
            var current = SdkMetadataBridge.ToModel(attribute);
            var fresh = Node(Activator.CreateInstance(attribute.GetType())!, typeof(AttributeMetadata));
            foreach (var (change, json) in Changes(Node(attribute, typeof(AttributeMetadata)), fresh, attribute.GetType())
                         .Concat(OptionChanges(Node(attribute, typeof(AttributeMetadata)), "OptionSet")))
            {
                if (Read(json, MetadataSerializer.DeserializeAttribute, ref skipped) is not { } sdkChanges) continue;
                var modelChanges = SdkMetadataBridge.ToModel(sdkChanges);
                AttributeRules($"{name}, {change}", attribute, current, sdkChanges, modelChanges, Same);
            }
        }

        // The other columns of the corpus tables: sent back unchanged.
        foreach (var (name, attribute) in TableColumns())
            AttributeRules(name, attribute, SdkMetadataBridge.ToModel(attribute), MetadataSerializer.Clone(attribute),
                SdkMetadataBridge.ToModel(attribute), Same);

        foreach (var (name, attribute) in CreateColumns())
            AttributeRules(name, attribute, SdkMetadataBridge.ToModel(attribute), MetadataSerializer.Clone(attribute),
                SdkMetadataBridge.ToModel(attribute), Same);

        foreach (var (name, choice) in Choices())
        {
            var current = (ChoiceSet)SdkMetadataBridge.ToModel(choice);
            var node = Node(choice, typeof(OptionSetMetadataBase));
            foreach (var (change, json) in Changes(node, Node(new OptionSetMetadata(), typeof(OptionSetMetadataBase)), typeof(OptionSetMetadata))
                         .Concat(OptionChanges(node, null)))
            {
                if (Read(json, MetadataSerializer.DeserializeOptionSet, ref skipped) is not OptionSetMetadata sdkChanges) continue;
                var modelChanges = (ChoiceSet)SdkMetadataBridge.ToModel(sdkChanges);
                Same($"UnappliedOptionSetChanges {name}, {change}",
                    Outcome(() => MetadataRequestRulesSdk.UnappliedOptionSetChanges(choice, sdkChanges)),
                    Outcome(() => MetadataRequestRules.UnappliedOptionSetChanges(current, modelChanges)));
            }
        }

        var total = counts.Values.Sum(c => c.Cases);
        var summary = $"{total} cases, {skipped} changes the SDK reader does not read; "
                      + string.Join("; ", counts.Select(c => $"{c.Key}: {c.Value.Cases} cases, {c.Value.Names} with names, {c.Value.Faults} faults"));
        differences.Should().BeEmpty($"the model rules answer as the SDK rules ({differences.Count} differ; {summary}):\n"
                                     + string.Join("\n", differences.Take(30)));
        counts.Keys.Should().BeEquivalentTo(
            ["DemandOnlyModelledAttributeSettings", "DemandOnlyModelledSettings", "DemandSupportedEntity", "UnappliedAttributeChanges",
             "UnappliedEntityChanges", "UnappliedOptionSetChanges"], summary);
        foreach (var (rule, (cases, names, faults)) in counts)
        {
            cases.Should().BeGreaterThan(200, $"{rule} is compared over many changes ({summary})");
            (rule.StartsWith("Unapplied", StringComparison.Ordinal) ? names : faults)
                .Should().BeGreaterThan(50, $"{rule} answers more than nothing ({summary})");
        }
        // The changes the SDK reader cannot read have no twin; they stay a small, known share.
        skipped.Should().BeLessThan(total / 20, summary);
    }

    /// <summary>
    /// S.2f6d1 (Decision 6): after <c>RemoveUnchangedOptions</c> on both sides the model options, written by <see cref="MetadataJson"/>, are
    /// the SDK options written by <see cref="MetadataSerializer"/>: over every choice column of the corpus (and of its tables) as the current
    /// column, sent back unchanged, with one option changed in each property, with a new option, and over the probe's picklist.
    /// </summary>
    [Fact]
    public void Removing_unchanged_options_leaves_the_same_options()
    {
        var differences = new List<string>();
        int cases = 0, removed = 0, kept = 0, skipped = 0;
        void Compare(string what, AttributeMetadata sdkCurrent, AttributeMetadata sdkChanges)
        {
            var current = SdkMetadataBridge.ToModel(sdkCurrent);
            var modelChanges = SdkMetadataBridge.ToModel(sdkChanges);
            var before = ((EnumAttributeMetadata)sdkChanges).OptionSet?.Options.Count ?? 0;
            MetadataRequestRulesSdk.RemoveUnchangedOptions(sdkCurrent, sdkChanges);
            MetadataRequestRules.RemoveUnchangedOptions(current, modelChanges);
            cases++;
            var after = ((EnumAttributeMetadata)sdkChanges).OptionSet?.Options.Count ?? 0;
            if (after < before) removed++;
            if (after > 0) kept++;
            var sdk = Node(sdkChanges, typeof(AttributeMetadata))["OptionSet"]?["Options"]?.ToJsonString();
            var model = JsonNode.Parse(MetadataJson.SerializeColumn(modelChanges))!["OptionSet"]?["Options"]?.ToJsonString();
            if (sdk != model) differences.Add($"{what}\n    sdk:   {sdk}\n    model: {model}");
        }

        // The current column as the store hands it out (read from JSON), changes read from JSON.
        var columns = Columns().Concat(TableColumns()).Concat(CreateColumns())
            .Where(c => c.Attribute is EnumAttributeMetadata { OptionSet.Options.Count: > 0 });
        foreach (var (name, attribute) in columns)
        {
            var node = Node(attribute, typeof(AttributeMetadata));
            foreach (var (change, json) in new[] { ("unchanged", node.DeepClone().AsObject()) }.Concat(OptionChanges(node, "OptionSet")))
                if (Read(json, MetadataSerializer.DeserializeAttribute, ref skipped) is { } sdkChanges)
                    Compare($"{name}, {change}", MetadataSerializer.Clone(attribute), sdkChanges);
        }

        // The changes as an SDK caller builds them (options of the constructor OptionMetadata(label, value)), cloned as UpdateAttribute
        // clones its parameter before the rules; the current column as the store hands it out.
        foreach (var (name, attribute) in CreateColumns().Where(c => c.Attribute is EnumAttributeMetadata))
        {
            Compare($"{name}, built by the caller, sent back unchanged", MetadataSerializer.Clone(attribute), MetadataSerializer.Clone(attribute));
            var relabelled = CreateColumns().First(c => c.Name == name).Attribute;
            ((EnumAttributeMetadata)relabelled).OptionSet.Options[0].Label = Lbl("One (changed)");
            Compare($"{name}, built by the caller, one option relabelled", MetadataSerializer.Clone(attribute), MetadataSerializer.Clone(relabelled));
        }

        var summary = $"{cases} cases, {removed} with options removed, {kept} with options kept, {skipped} changes not read";
        differences.Should().BeEmpty($"the model removes the options the SDK removes ({differences.Count} differ; {summary}):\n"
                                     + string.Join("\n", differences.Take(20)));
        cases.Should().BeGreaterThan(1_000, summary);
        removed.Should().BeGreaterThan(100, summary);
        kept.Should().BeGreaterThan(100, summary);
        skipped.Should().BeLessThan(cases / 20, summary);
    }

    /// <summary>S.2f6d1 (Decision 6): <c>ManagedProperties.Renamed</c> reads model labels as it reads their SDK twins.</summary>
    [Fact]
    public void Renamed_reads_labels_as_the_sdk_member()
    {
        Label User(Label label, string text, int language)
        {
            label.UserLocalizedLabel = new LocalizedLabel(text, language);
            return label;
        }
        var labels = new (string Name, Label? Label)[]
        {
            ("null", null),
            ("empty", new Label()),
            ("en Name", Lbl("Name")),
            ("en Name with its user label", User(Lbl("Name"), "Name", 1033)),
            ("en Other", Lbl("Other")),
            ("user label only, en Other", User(new Label(), "Other", 1033)),
            ("user label only, en Name", User(new Label(), "Name", 1033)),
            ("user label only, fr Nom", User(new Label(), "Nom", 1036)),
            ("en Name, fr Nom", Lbl2("Name", "Nom")),
            ("en Name, fr Autre", Lbl2("Name", "Autre")),
            ("en Name, user label en Other", User(Lbl("Name"), "Other", 1033)),
            ("en empty text", Lbl("")),
            ("a label of null text", new Label { LocalizedLabels = { new LocalizedLabel { LanguageCode = 1033 } } }),
            ("de Name", new Label("Name", 1031)),
        };

        var differences = new List<string>();
        foreach (var (givenName, given) in labels)
        foreach (var (currentName, current) in labels)
        {
            var sdk = SdkManagedProperties.Renamed(given, current);
            var model = ManagedProperties.Renamed(ModelLabel(given), ModelLabel(current));
            if (sdk != model) differences.Add($"given {givenName}, current {currentName}: sdk {sdk}, model {model}");
        }

        differences.Should().BeEmpty();
    }

    /// <summary>S.2f6d1 (Decisions 6 and 10): the model part names no SDK type, also not in a fully qualified name or a <c>cref</c>.</summary>
    [Fact]
    public void Model_part_is_sdk_free()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Xrmd.Solution", "MetadataRequestRules.Model.cs"));

        text.Should().NotContain("Microsoft.Xrm").And.NotContain("Microsoft.Crm").And.NotContain("Microsoft.PowerPlatform");
    }

    // ==== the rules on both sides =================================================================================================

    private static void CreateEntityRules(string what, EntityMetadata sdk, TableDefinition model, Action<string, string, string> same)
    {
        foreach (var isNew in new[] { true, false })
        foreach (var required in new[] { false, true })
            same($"DemandSupportedEntity {what}, isNew {isNew}, ownershipRequired {required}",
                Outcome(() => MetadataRequestRulesSdk.DemandSupportedEntity(sdk, isNew, required)),
                Outcome(() => MetadataRequestRules.DemandSupportedEntity(model, isNew, required)));
        foreach (var primaryName in new[] { sdk.PrimaryNameAttribute, "new_name", null }.Distinct())
            same($"DemandOnlyModelledSettings {what}, primary name {primaryName ?? "null"}",
                Outcome(() => MetadataRequestRulesSdk.DemandOnlyModelledSettings(sdk, primaryName)),
                Outcome(() => MetadataRequestRules.DemandOnlyModelledSettings(model, primaryName)));
    }

    private static void AttributeRules(string what, AttributeMetadata sdkCurrent, ColumnDefinition modelCurrent, AttributeMetadata sdk,
        ColumnDefinition model, Action<string, string, string> same)
    {
        foreach (var labelsOnly in new[] { false, true })
            same($"UnappliedAttributeChanges {what}, labelsOnly {labelsOnly}",
                Outcome(() => MetadataRequestRulesSdk.UnappliedAttributeChanges(sdkCurrent, sdk, labelsOnly)),
                Outcome(() => MetadataRequestRules.UnappliedAttributeChanges(modelCurrent, model, labelsOnly)));
        same($"DemandOnlyModelledAttributeSettings {what}",
            Outcome(() => MetadataRequestRulesSdk.DemandOnlyModelledAttributeSettings(sdk, "new_f6d1base")),
            Outcome(() => MetadataRequestRules.DemandOnlyModelledAttributeSettings(model, "new_f6d1base")));
    }

    // ==== the changes =============================================================================================================

    /// <summary>
    /// The changes of a definition: unchanged, then for each top-level property (but <c>@odata.type</c>) the property set to another
    /// value of its type, removed, and set to the value a new object of the type has (removed when the new object has none).
    /// </summary>
    private static IEnumerable<(string Change, JsonObject Json)> Changes(JsonObject current, JsonObject fresh, Type type)
    {
        yield return ("unchanged", current.DeepClone().AsObject());
        foreach (var (property, value) in current.ToList())
        {
            if (property == MetadataSerializer.ODataTypeProperty) continue;
            foreach (var (path, other) in Others(value, PropertyType(type, property), Depth))
                yield return ($"{property}{path} changed", Set(current, property, other));
            yield return ($"{property} removed", Set(current, property, null, remove: true));
            yield return ($"{property} as new", fresh.TryGetPropertyValue(property, out var initial)
                ? Set(current, property, initial?.DeepClone())
                : Set(current, property, null, remove: true));
        }
    }

    /// <summary>
    /// The option changes of a definition whose options are at <paramref name="optionSet"/> (null: the definition is the option set):
    /// each option with each property changed, removed and set to a new option's value, a new option, and the options emptied.
    /// </summary>
    private static IEnumerable<(string Change, JsonObject Json)> OptionChanges(JsonObject definition, string? optionSet)
    {
        JsonArray? Options(JsonObject json) => (optionSet is null ? json : json[optionSet] as JsonObject)?["Options"] as JsonArray;
        if (Options(definition) is not { Count: > 0 } options) yield break;
        for (var i = 0; i < options.Count; i++)
        {
            if (options[i] is not JsonObject option) continue;
            var type = OptionType(option);
            var fresh = Node(Activator.CreateInstance(type)!, type);
            foreach (var (change, changed) in Changes(option, fresh, type).Skip(1))
            {
                var copy = definition.DeepClone().AsObject();
                Options(copy)![i] = changed;
                yield return ($"option {i} {change}", copy);
            }
        }
        var added = definition.DeepClone().AsObject();
        var addedOption = options[0]!.DeepClone().AsObject();
        addedOption["Value"] = options.Max(o => o?["Value"]?.GetValue<int?>() ?? 0) + 1000;
        Options(added)!.Add(addedOption);
        yield return ("a new option", added);
        var emptied = definition.DeepClone().AsObject();
        Options(emptied)!.Clear();
        yield return ("no option", emptied);
    }

    private static Type OptionType(JsonObject option) =>
        option.ContainsKey(nameof(StateOptionMetadata.DefaultStatus)) || option.ContainsKey(nameof(StateOptionMetadata.InvariantName))
            ? typeof(StateOptionMetadata)
            : option.ContainsKey(nameof(StatusOptionMetadata.State)) || option.ContainsKey(nameof(StatusOptionMetadata.TransitionData))
                ? typeof(StatusOptionMetadata)
                : typeof(OptionMetadata);

    private static JsonObject Set(JsonObject json, string property, JsonNode? value, bool remove = false)
    {
        var copy = json.DeepClone().AsObject();
        if (remove) copy.Remove(property);
        else copy[property] = value;
        return copy;
    }

    private static Type? PropertyType(Type? type, string property)
    {
        var found = type?.GetProperty(property, BindingFlags.Public | BindingFlags.Instance)?.PropertyType;
        return found is null ? null : Nullable.GetUnderlyingType(found) ?? found;
    }

    /// <summary>How deep <see cref="Others"/> walks into nested objects and arrays.</summary>
    private const int Depth = 4;

    /// <summary>
    /// Other values of the type of <paramref name="value"/>, each with the path of what changed: a flag flipped, a number plus one,
    /// another member of an enum, another Guid or date, a text changed and, when it differs, the text in upper case (a setting in another
    /// casing); in an object, one value per changeable leaf (so a managed property gets its <c>Value</c>, <c>CanBeChanged</c> and
    /// <c>ManagedPropertyLogicalName</c> changed one at a time); in an array, the array one shorter and each leaf of its first item.
    /// </summary>
    private static IEnumerable<(string Path, JsonNode Value)> Others(JsonNode? value, Type? type, int depth)
    {
        switch (value)
        {
            case JsonValue v when v.TryGetValue<bool>(out var flag):
                yield return ("", JsonValue.Create(!flag));
                break;
            case JsonValue v when v.TryGetValue<int>(out var number):
                yield return ("", JsonValue.Create(number + 1));
                break;
            case JsonValue v when v.TryGetValue<long>(out var big):
                yield return ("", JsonValue.Create(big + 1));
                break;
            case JsonValue v when v.TryGetValue<double>(out var real):
                yield return ("", JsonValue.Create(real + 1));
                break;
            case JsonValue v when v.TryGetValue<string>(out var text):
                if (type is { IsEnum: true })
                {
                    if (Enum.GetNames(type).FirstOrDefault(n => n != text) is { } name) yield return ("", JsonValue.Create(name));
                }
                else if (type == typeof(Guid) || Guid.TryParse(text, out _)) yield return ("", JsonValue.Create(Guid.NewGuid().ToString()));
                else if (type == typeof(DateTime) || DateTime.TryParse(text, CultureInfo.InvariantCulture, out _))
                    yield return ("", JsonValue.Create("2001-02-03T04:05:06Z"));
                else yield return ("", JsonValue.Create(text + " (changed)"));
                if (type is not { IsEnum: true } && text.ToUpperInvariant() is var upper && upper != text)
                    yield return (" in upper case", JsonValue.Create(upper));
                break;
            case JsonObject o when depth > 0:
                foreach (var (property, inner) in o.ToList())
                {
                    if (property == MetadataSerializer.ODataTypeProperty) continue;
                    foreach (var (path, changed) in Others(inner, PropertyType(type, property), depth - 1))
                        yield return ($".{property}{path}", Set(o, property, changed));
                }
                break;
            case JsonArray { Count: > 0 } a when depth > 0:
                var shorter = a.DeepClone().AsArray();
                shorter.RemoveAt(shorter.Count - 1);
                yield return (" one shorter", shorter);
                var itemType = type is null ? null : type.IsArray ? type.GetElementType() : type.IsGenericType ? type.GetGenericArguments()[0] : null;
                foreach (var (path, changed) in Others(a[0], itemType, depth - 1))
                {
                    var copy = a.DeepClone().AsArray();
                    copy[0] = changed;
                    yield return ($"[0]{path}", copy);
                }
                break;
        }
    }

    // ==== helpers =================================================================================================================

    private static JsonObject Node(object value, Type type) => JsonSerializer.SerializeToNode(value, type, MetadataSerializer.Options)!.AsObject();

    /// <summary>The SDK definition of a change (null when the SDK reader does not read it: no twin to compare).</summary>
    private static T? Read<T>(JsonObject json, Func<string, T> read, ref int skipped) where T : class
    {
        try
        {
            return read(json.ToJsonString());
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or NotSupportedException or ArgumentException
                                      or InvalidCastException or FormatException or TargetInvocationException)
        {
            skipped++;
            return null;
        }
    }

    private static string Outcome(Func<IReadOnlyList<string>> rule)
    {
        try
        {
            return "[" + string.Join(", ", rule()) + "]";
        }
        catch (Exception e)
        {
            return Fault(e);
        }
    }

    private static string Outcome(Action rule)
    {
        try
        {
            rule();
            return "no fault";
        }
        catch (Exception e)
        {
            return Fault(e);
        }
    }

    private static string Fault(Exception e) => e is XrmdFaultException f
        ? $"{e.GetType().Name} 0x{f.ErrorCode:X8} {f.HttpStatus} {e.Message}"
        : $"{e.GetType().Name} {e.Message}";

    private static LabelSet? ModelLabel(Label? label) =>
        label is null ? null : JsonSerializer.Deserialize<LabelSet>(JsonSerializer.Serialize(label, MetadataSerializer.Options), MetadataJson.Options);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("xrmverse.sln not found.");
    }
}
