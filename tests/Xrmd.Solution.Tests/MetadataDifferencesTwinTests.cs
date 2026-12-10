using System.Collections;
using System.Reflection;
using System.Text;
using FluentAssertions;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;

namespace Xrmd.Solution.Tests;

/// <summary>
/// The twin pin of the import's comparisons (S.2g2c): for every case of a corpus built as model objects, the
/// differences the running <see cref="MetadataDifferences"/> answers, one line per case in
/// <c>tests/fixtures/solution-import-twin/metadata-differences.txt</c>. A member whose first parameter takes the model object is
/// called when it exists; otherwise the member of the SDK types, with the SDK form of each object (as the importer saw them). The
/// members are found by reflection, so the test compiles and reads the same whichever of the two exist. The file is written once
/// and never rewritten.
/// </summary>
public sealed class MetadataDifferencesTwinTests
{
    private const string GoldenName = "metadata-differences.txt";

    private sealed record Case(string Name, Func<string> Run);

    /// <summary>A property of a column type: how a column changes for it. The column starts as the kind's base on both sides.</summary>
    private sealed record Spec(string Property, Action<ColumnDefinition>? Other, Action<ColumnDefinition>? Clear, Action<ColumnDefinition>? Both = null);

    private sealed record Kind(string Name, Func<ColumnDefinition> New, IReadOnlyList<Spec> Specs);

    [Fact]
    public void Differences_are_todays()
    {
        var file = new StringBuilder();
        foreach (var testCase in Corpus()) file.Append(testCase.Name).Append(": ").Append(testCase.Run()).Append('\n');
        AssertGolden(file.ToString());
    }

    private static IEnumerable<Case> Corpus() => AttributeCases().Concat(EntityCases()).Concat(RelationshipCases()).Concat(LabelCases());

    // ---- attributes ----

    private static IEnumerable<Case> AttributeCases()
    {
        var kinds = Kinds();
        foreach (var kind in kinds)
        {
            foreach (var system in new[] { false, true })
            {
                yield return Attribute($"{kind.Name} same", kind.New(), MetadataJson.Clone(kind.New()), system);
                foreach (var spec in kind.Specs)
                {
                    if (spec.Other is not null)
                        yield return Attribute($"{kind.Name} {spec.Property} differs", Made(kind, spec, null), Made(kind, spec, spec.Other), system);
                    if (spec.Clear is not null)
                    {
                        yield return Attribute($"{kind.Name} {spec.Property} current none", Made(kind, spec, spec.Clear), Made(kind, spec, null), system);
                        yield return Attribute($"{kind.Name} {spec.Property} file none", Made(kind, spec, null), Made(kind, spec, spec.Clear), system);
                    }
                }
            }
        }

        for (var i = 0; i < kinds.Count; i++)
        {
            var other = kinds[(i + 1) % kinds.Count];
            yield return Attribute($"{kinds[i].Name} type file {other.Name}", kinds[i].New(), other.New(), false);
        }

        (string Current, string File)[] pairs =
        [
            ("Text", "Integer"), ("Integer", "Text"), ("Picklist", "State"), ("State", "Picklist"), ("State", "Status"),
            ("Status", "EntityName"), ("EntityName", "Picklist"), ("Picklist", "MultiPicklist"), ("MultiPicklist", "Picklist"),
            ("Lookup", "Customer"), ("Customer", "Lookup"), ("Owner", "PartyList"), ("PartyList", "Owner"), ("Lookup", "Owner"),
            ("Image", "File"), ("File", "Image"), ("Picklist", "Boolean"), ("BigInt", "Integer"), ("Integer", "BigInt"),
        ];
        foreach (var (current, file) in pairs)
            foreach (var system in new[] { false, true })
                yield return Attribute($"{current} type file {file}", kinds.Single(k => k.Name == current).New(),
                    kinds.Single(k => k.Name == file).New(), system);
    }

    private static ColumnDefinition Made(Kind kind, Spec spec, Action<ColumnDefinition>? change)
    {
        var column = kind.New();
        spec.Both?.Invoke(column);
        change?.Invoke(column);
        return column;
    }

    private static Case Attribute(string name, ColumnDefinition current, ColumnDefinition file, bool system) =>
        new($"attribute {name} system {(system ? "true" : "false")}", () => Differences("OfAttribute", current, file, system));

    private static Spec S<T>(string property, Action<T>? other, Action<T>? clear, Action<T>? both = null) where T : ColumnDefinition =>
        new(property, other is null ? null : c => other((T)c), clear is null ? null : c => clear((T)c), both is null ? null : c => both((T)c));

    private static LabelSet Lbl(string text, int language = 1033)
    {
        var label = new LocalizedText { Label = text, LanguageCode = language };
        return new LabelSet { LocalizedLabels = [label], UserLocalizedLabel = label };
    }

    private static ChoiceOption Opt(int value, string label) => new() { Value = value, Label = Lbl(label) };

    private static List<Spec> Common() =>
        [S<ColumnDefinition>("SourceType", c => c.SourceType = 2, c => c.SourceType = null)];

    private static ChoiceSet LocalSet() => new() { IsGlobal = false, Name = "pin_choice", Options = [Opt(1, "One"), Opt(2, "Two")] };

    private static List<Spec> ChoiceSpecs() =>
    [
        S<ChoiceColumnBase>("OptionSet.IsGlobal", c => c.OptionSet!.IsGlobal = false, c => c.OptionSet = null, c => c.OptionSet!.IsGlobal = true),
        S<ChoiceColumnBase>("OptionSet.Name", c => c.OptionSet!.Name = "pin_other", c => c.OptionSet!.Name = null,
            c => { c.OptionSet!.IsGlobal = true; c.OptionSet.Name = "pin_global"; }),
        S<ChoiceColumnBase>("OptionSet.Options value", c => c.OptionSet!.Options![0].Value = 9, c => c.OptionSet!.Options = []),
        S<ChoiceColumnBase>("OptionSet.Options label", c => c.OptionSet!.Options![0].Label = Lbl("Uno"), c => c.OptionSet!.Options![0].Label = null),
        S<ChoiceColumnBase>("OptionSet.Options label language", c => c.OptionSet!.Options![0].Label = Lbl("One", 1036), null),
        S<ChoiceColumnBase>("OptionSet.Options extra option", c => c.OptionSet!.Options!.Add(Opt(3, "Three")), null),
        S<ChoiceColumnBase>("OptionSet.Options none of the file", c => c.OptionSet!.Options = [], null),
        S<ChoiceColumnBase>("OptionSet", null, c => c.OptionSet = null),
        S<ChoiceColumnBase>("DefaultFormValue", c => c.DefaultFormValue = 2, c => c.DefaultFormValue = null),
    ];

    private static List<Spec> LookupSpecs() =>
    [
        S<LookupColumn>("Targets", c => c.Targets = [c.Targets![0], "lead"], c => c.Targets = null),
        S<LookupColumn>("Targets order", c => c.Targets!.Reverse(), null),
        S<LookupColumn>("Targets empty", c => c.Targets = [], null),
    ];

    private static List<Kind> Kinds()
    {
        List<Spec> With(IEnumerable<Spec> specs) => [.. Common(), .. specs];

        ChoiceColumnBase WithSet(ChoiceColumnBase column, bool defaultValue = true)
        {
            column.OptionSet = LocalSet();
            if (defaultValue) column.DefaultFormValue = 1;
            return column;
        }

        LookupColumn Lookup(ColumnTypeCode code, params string[] targets) =>
            new() { AttributeType = code, Targets = [.. targets], SourceType = 1 };

        // The base of each kind has every compared property set, so that a change of one is the only difference.
        return
        [
            new("Text", () => new TextColumn { SourceType = 1, Format = TextDisplayFormat.Text, MaxLength = 100 }, With(
            [
                S<TextColumn>("Format", c => c.Format = TextDisplayFormat.Email, c => c.Format = null),
                S<TextColumn>("MaxLength", c => c.MaxLength = 200, c => c.MaxLength = null),
            ])),
            new("Memo", () => new MemoColumn { SourceType = 1, Format = TextDisplayFormat.TextArea, MaxLength = 2000 }, With(
            [
                S<MemoColumn>("Format", c => c.Format = TextDisplayFormat.RichText, c => c.Format = null),
                S<MemoColumn>("MaxLength", c => c.MaxLength = 4000, c => c.MaxLength = null),
            ])),
            new("Integer", () => new IntegerColumn { SourceType = 1, MinValue = 0, MaxValue = 100, Format = IntegerDisplayFormat.None }, With(
            [
                S<IntegerColumn>("MinValue", c => c.MinValue = 1, c => c.MinValue = null),
                S<IntegerColumn>("MaxValue", c => c.MaxValue = 200, c => c.MaxValue = null),
                S<IntegerColumn>("Format", c => c.Format = IntegerDisplayFormat.Duration, c => c.Format = null),
            ])),
            new("BigInt", () => new BigIntColumn { SourceType = 1, MinValue = 0, MaxValue = 100 }, With(
            [
                S<BigIntColumn>("MaxValue", c => c.MaxValue = 200, c => c.MaxValue = null),
            ])),
            new("Decimal", () => new DecimalColumn { SourceType = 1, MinValue = 0m, MaxValue = 1000m, Precision = 2 }, With(
            [
                S<DecimalColumn>("MinValue", c => c.MinValue = 1m, c => c.MinValue = null),
                S<DecimalColumn>("MaxValue", c => c.MaxValue = 2000m, c => c.MaxValue = null),
                S<DecimalColumn>("Precision", c => c.Precision = 4, c => c.Precision = null),
            ])),
            new("Double", () => new DoubleColumn { SourceType = 1, MinValue = 0.5, MaxValue = 100.5, Precision = 2 }, With(
            [
                S<DoubleColumn>("MinValue", c => c.MinValue = 1.5, c => c.MinValue = null),
                S<DoubleColumn>("MaxValue", c => c.MaxValue = 200.5, c => c.MaxValue = null),
                S<DoubleColumn>("Precision", c => c.Precision = 4, c => c.Precision = null),
            ])),
            new("Money", () => new MoneyColumn { SourceType = 1, MinValue = 0, MaxValue = 1000, Precision = 2, PrecisionSource = 2 }, With(
            [
                S<MoneyColumn>("MinValue", c => c.MinValue = 1, c => c.MinValue = null),
                S<MoneyColumn>("MaxValue", c => c.MaxValue = 2000, c => c.MaxValue = null),
                S<MoneyColumn>("Precision", c => c.Precision = 4, c => c.Precision = null),
                S<MoneyColumn>("PrecisionSource", c => c.PrecisionSource = 1, c => c.PrecisionSource = null),
            ])),
            new("Boolean", () => new BooleanColumn
            {
                SourceType = 1,
                DefaultValue = true,
                OptionSet = new BooleanChoiceSet { TrueOption = Opt(1, "Yes"), FalseOption = Opt(0, "No") },
            }, With(
            [
                S<BooleanColumn>("DefaultValue", c => c.DefaultValue = false, c => c.DefaultValue = null),
                S<BooleanColumn>("OptionSet.TrueOption value", c => c.OptionSet!.TrueOption!.Value = 5, c => c.OptionSet!.TrueOption = null),
                S<BooleanColumn>("OptionSet.TrueOption label", c => c.OptionSet!.TrueOption!.Label = Lbl("Oui"), c => c.OptionSet!.TrueOption!.Label = null),
                S<BooleanColumn>("OptionSet.FalseOption value", c => c.OptionSet!.FalseOption!.Value = 5, c => c.OptionSet!.FalseOption = null),
                S<BooleanColumn>("OptionSet.FalseOption label", c => c.OptionSet!.FalseOption!.Label = Lbl("Non"), c => c.OptionSet!.FalseOption!.Label = null),
                S<BooleanColumn>("OptionSet", null, c => c.OptionSet = null),
            ])),
            new("DateTime", () => new DateTimeColumn
            {
                SourceType = 1,
                Format = DateTimeDisplayFormat.DateOnly,
                DateTimeBehavior = new DateTimeBehaviorName { Value = "DateOnly" },
            }, With(
            [
                S<DateTimeColumn>("Format", c => c.Format = DateTimeDisplayFormat.DateAndTime, c => c.Format = null),
                S<DateTimeColumn>("DateTimeBehavior", c => c.DateTimeBehavior = new DateTimeBehaviorName { Value = "TimeZoneIndependent" },
                    c => c.DateTimeBehavior = null),
                S<DateTimeColumn>("DateTimeBehavior user local", c => c.DateTimeBehavior = new DateTimeBehaviorName { Value = "DateOnly" },
                    c => c.DateTimeBehavior = null, c => c.DateTimeBehavior = new DateTimeBehaviorName { Value = "UserLocal" }),
            ])),
            new("Picklist", () => WithSet(new ChoiceColumn { SourceType = 1 }), With(ChoiceSpecs())),
            new("MultiPicklist", () => WithSet(new MultiChoiceColumn { SourceType = 1 }), With(ChoiceSpecs())),
            new("State", () => WithSet(new StateColumn { SourceType = 1 }), With(ChoiceSpecs())),
            new("Status", () => WithSet(new StatusColumn { SourceType = 1 }), With(ChoiceSpecs())),
            new("EntityName", () => WithSet(new EntityNameColumn { SourceType = 1 }), With(ChoiceSpecs())),
            new("Lookup", () => Lookup(ColumnTypeCode.Lookup, "account", "contact"), With(LookupSpecs())),
            new("Customer", () => Lookup(ColumnTypeCode.Customer, "account", "contact"), With(LookupSpecs())),
            new("Owner", () => Lookup(ColumnTypeCode.Owner, "systemuser", "team"), With(LookupSpecs())),
            new("PartyList", () => Lookup(ColumnTypeCode.PartyList, "account", "contact", "lead", "systemuser"), With(LookupSpecs())),
            new("File", () => new FileColumn { SourceType = 1, MaxSizeInKB = 1024 }, With(
            [
                S<FileColumn>("MaxSizeInKB", c => c.MaxSizeInKB = 2048, c => c.MaxSizeInKB = null),
            ])),
            new("Image", () => new ImageColumn { SourceType = 1, MaxHeight = 100, MaxWidth = 100 }, With(
            [
                S<ImageColumn>("MaxHeight", c => c.MaxHeight = 200, c => c.MaxHeight = null),
            ])),
            new("UniqueIdentifier", () => new UniqueIdentifierColumn { SourceType = 1 }, With([])),
        ];
    }

    // ---- entities ----

    private static IEnumerable<Case> EntityCases()
    {
        static TableDefinition Table() => new()
        {
            LogicalName = "new_pin",
            OwnershipType = TableOwnership.UserOwned,
            PrimaryIdAttribute = "new_pinid",
            PrimaryNameAttribute = "new_name",
            EntitySetName = "new_pins",
            IsActivity = false,
        };

        Case Entity(string name, Action<TableDefinition> current, Action<TableDefinition> file)
        {
            var c = Table();
            current(c);
            var f = Table();
            file(f);
            return new($"entity {name}", () => Differences("OfEntity", c, f));
        }

        yield return Entity("same", _ => { }, _ => { });

        TableOwnership?[] ownerships = [TableOwnership.UserOwned, TableOwnership.OrganizationOwned, TableOwnership.TeamOwned, TableOwnership.None, null];
        foreach (var current in ownerships)
            foreach (var file in ownerships)
                yield return Entity($"OwnershipType file {file?.ToString() ?? "null"} current {current?.ToString() ?? "null"}",
                    t => t.OwnershipType = current, t => t.OwnershipType = file);

        foreach (var (property, set) in new (string, Action<TableDefinition, string?>)[]
                 {
                     ("PrimaryIdAttribute", (t, v) => t.PrimaryIdAttribute = v),
                     ("PrimaryNameAttribute", (t, v) => t.PrimaryNameAttribute = v),
                     ("EntitySetName", (t, v) => t.EntitySetName = v),
                 })
        {
            var same = property switch { "PrimaryIdAttribute" => "new_pinid", "PrimaryNameAttribute" => "new_name", _ => "new_pins" };
            yield return Entity($"{property} other case", _ => { }, t => set(t, same.ToUpperInvariant()));
            yield return Entity($"{property} other name", _ => { }, t => set(t, "new_other"));
            yield return Entity($"{property} current none", t => set(t, null), _ => { });
            yield return Entity($"{property} file none", _ => { }, t => set(t, null));
        }

        bool?[] flags = [null, false, true];
        foreach (var current in flags)
            foreach (var file in flags)
                yield return Entity($"IsActivity file {Text(file)} current {Text(current)}", t => t.IsActivity = current, t => t.IsActivity = file);

        yield return Entity("ActivityTypeMask differs both activities", t => { t.IsActivity = true; t.ActivityTypeMask = 4200; },
            t => { t.IsActivity = true; t.ActivityTypeMask = 4201; });
        yield return Entity("ActivityTypeMask same both activities", t => { t.IsActivity = true; t.ActivityTypeMask = 4200; },
            t => { t.IsActivity = true; t.ActivityTypeMask = 4200; });
        yield return Entity("ActivityTypeMask file none both activities", t => { t.IsActivity = true; t.ActivityTypeMask = 4200; },
            t => t.IsActivity = true);
        yield return Entity("ActivityTypeMask current none both activities", t => t.IsActivity = true,
            t => { t.IsActivity = true; t.ActivityTypeMask = 4201; });
        yield return Entity("ActivityTypeMask differs file activity only", t => t.ActivityTypeMask = 4200,
            t => { t.IsActivity = true; t.ActivityTypeMask = 4201; });
        yield return Entity("ActivityTypeMask differs current activity only", t => { t.IsActivity = true; t.ActivityTypeMask = 4200; },
            t => t.ActivityTypeMask = 4201);
        yield return Entity("ActivityTypeMask differs neither activity", t => t.ActivityTypeMask = 4200, t => t.ActivityTypeMask = 4201);
    }

    private static string Text(bool? value) => value is null ? "null" : value.Value ? "true" : "false";

    // ---- relationships ----

    private static IEnumerable<Case> RelationshipCases()
    {
        static OneToManyRelationship OneToMany() => new()
        {
            SchemaName = "new_a_b",
            ReferencedEntity = "new_a",
            ReferencingEntity = "new_b",
            ReferencedAttribute = "new_aid",
            ReferencingAttribute = "new_aid",
        };

        static ManyToManyRelationship ManyToMany() => new()
        {
            SchemaName = "new_a_b",
            Entity1LogicalName = "new_a",
            Entity2LogicalName = "new_b",
            IntersectEntityName = "new_a_b",
        };

        Case OneToManyCase(string name, Action<OneToManyRelationship> current, Action<OneToManyRelationship> file)
        {
            var c = OneToMany();
            current(c);
            var f = OneToMany();
            file(f);
            return new($"relationship {name}", () => Differences("OfRelationship", c, f));
        }

        Case ManyToManyCase(string name, Action<ManyToManyRelationship> current, Action<ManyToManyRelationship> file)
        {
            var c = ManyToMany();
            current(c);
            var f = ManyToMany();
            file(f);
            return new($"relationship {name}", () => Differences("OfRelationship", c, f));
        }

        yield return OneToManyCase("one-to-many same", _ => { }, _ => { });
        foreach (var (property, set, same) in new (string, Action<OneToManyRelationship, string?>, string)[]
                 {
                     ("ReferencedEntity", (r, v) => r.ReferencedEntity = v, "new_a"),
                     ("ReferencingEntity", (r, v) => r.ReferencingEntity = v, "new_b"),
                     ("ReferencingAttribute", (r, v) => r.ReferencingAttribute = v, "new_aid"),
                 })
        {
            yield return OneToManyCase($"one-to-many {property} other case", _ => { }, r => set(r, same.ToUpperInvariant()));
            yield return OneToManyCase($"one-to-many {property} other name", _ => { }, r => set(r, "new_other"));
            yield return OneToManyCase($"one-to-many {property} current none", r => set(r, null), _ => { });
            yield return OneToManyCase($"one-to-many {property} file none", _ => { }, r => set(r, null));
        }

        foreach (var current in new bool?[] { null, false, true })
            foreach (var file in new bool?[] { null, false, true })
                yield return OneToManyCase($"one-to-many IsHierarchical file {Text(file)} current {Text(current)}",
                    r => r.IsHierarchical = current, r => r.IsHierarchical = file);

        var actions = new (string Name, Action<CascadeSettings, CascadeAction?> Set)[]
        {
            ("Assign", (s, v) => s.Assign = v), ("Delete", (s, v) => s.Delete = v), ("Merge", (s, v) => s.Merge = v),
            ("Reparent", (s, v) => s.Reparent = v), ("Share", (s, v) => s.Share = v), ("Unshare", (s, v) => s.Unshare = v),
            ("RollupView", (s, v) => s.RollupView = v),
        };
        foreach (var (name, set) in actions)
        {
            yield return OneToManyCase($"one-to-many cascade {name} differs",
                r => { r.CascadeConfiguration = new(); set(r.CascadeConfiguration, CascadeAction.Cascade); },
                r => { r.CascadeConfiguration = new(); set(r.CascadeConfiguration, CascadeAction.Restrict); });
            yield return OneToManyCase($"one-to-many cascade {name} current configuration none", _ => { },
                r => { r.CascadeConfiguration = new(); set(r.CascadeConfiguration, CascadeAction.Cascade); });
            yield return OneToManyCase($"one-to-many cascade {name} current action none", r => r.CascadeConfiguration = new(),
                r => { r.CascadeConfiguration = new(); set(r.CascadeConfiguration, CascadeAction.Cascade); });
            yield return OneToManyCase($"one-to-many cascade {name} file no cascade current configuration none", _ => { },
                r => { r.CascadeConfiguration = new(); set(r.CascadeConfiguration, CascadeAction.NoCascade); });
            yield return OneToManyCase($"one-to-many cascade {name} file action none",
                r => { r.CascadeConfiguration = new(); set(r.CascadeConfiguration, CascadeAction.Cascade); }, r => r.CascadeConfiguration = new());
        }

        yield return OneToManyCase("one-to-many cascade every action differs, current configuration none", _ => { },
            r => r.CascadeConfiguration = new()
            {
                Assign = CascadeAction.Cascade, Delete = CascadeAction.Restrict, Merge = CascadeAction.Cascade, Reparent = CascadeAction.Active,
                Share = CascadeAction.UserOwned, Unshare = CascadeAction.RemoveLink, RollupView = CascadeAction.Cascade,
            });
        yield return OneToManyCase("one-to-many cascade file configuration none", r => r.CascadeConfiguration = new() { Delete = CascadeAction.Cascade }, _ => { });

        yield return ManyToManyCase("many-to-many same", _ => { }, _ => { });
        foreach (var (property, set, same) in new (string, Action<ManyToManyRelationship, string?>, string)[]
                 {
                     ("Entity1LogicalName", (r, v) => r.Entity1LogicalName = v, "new_a"),
                     ("Entity2LogicalName", (r, v) => r.Entity2LogicalName = v, "new_b"),
                     ("IntersectEntityName", (r, v) => r.IntersectEntityName = v, "new_a_b"),
                 })
        {
            yield return ManyToManyCase($"many-to-many {property} other case", _ => { }, r => set(r, same.ToUpperInvariant()));
            yield return ManyToManyCase($"many-to-many {property} other name", _ => { }, r => set(r, "new_other"));
            yield return ManyToManyCase($"many-to-many {property} current none", r => set(r, null), _ => { });
            yield return ManyToManyCase($"many-to-many {property} file none", _ => { }, r => set(r, null));
        }

        yield return new("relationship kind file many-to-many current one-to-many",
            () => Differences("OfRelationship", OneToMany(), ManyToMany()));
        yield return new("relationship kind file one-to-many current many-to-many",
            () => Differences("OfRelationship", ManyToMany(), OneToMany()));
    }

    // ---- labels ----

    private static IEnumerable<Case> LabelCases()
    {
        static Case Labels(string name, LabelSet? file, LabelSet? current) =>
            new($"labels {name}", () => LabelsMatch(file, current));

        var two = new LabelSet
        {
            LocalizedLabels =
            [
                new LocalizedText { Label = "One", LanguageCode = 1033 },
                new LocalizedText { Label = "Un", LanguageCode = 1036 },
            ],
        };

        yield return Labels("both null", null, null);
        yield return Labels("file null", null, Lbl("One"));
        yield return Labels("current null", Lbl("One"), null);
        yield return Labels("same", Lbl("One"), Lbl("One"));
        yield return Labels("both empty", new LabelSet(), new LabelSet());
        yield return Labels("subset", Lbl("One"), two);
        yield return Labels("superset", two, Lbl("One"));
        yield return Labels("another text", Lbl("One"), Lbl("Uno"));
        yield return Labels("another language", Lbl("One", 1036), Lbl("One"));
        yield return Labels("another case", Lbl("ONE"), Lbl("One"));
        yield return Labels("file empty", new LabelSet(), Lbl("One"));
        yield return Labels("current empty", Lbl("One"), new LabelSet());
        yield return Labels("file user localized label only",
            new LabelSet { UserLocalizedLabel = new LocalizedText { Label = "One", LanguageCode = 1033 } }, Lbl("Uno"));
        yield return Labels("current user localized label only",
            Lbl("One"), new LabelSet { UserLocalizedLabel = new LocalizedText { Label = "One", LanguageCode = 1033 } });
        yield return Labels("file text none", new LabelSet { LocalizedLabels = [new LocalizedText { Label = null, LanguageCode = 1033 }] },
            new LabelSet { LocalizedLabels = [new LocalizedText { Label = null, LanguageCode = 1033 }] });
    }

    // ---- the members ----

    private static MethodInfo? Member(string name, Type first) =>
        typeof(MetadataDifferences).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m => m.Name == name && m.GetParameters().Length > 0 && m.GetParameters()[0].ParameterType.IsAssignableFrom(first));

    /// <summary>The SDK form of a model object, as the importer's package items and store views were made.</summary>
    private static object ToSdk(object model) => model switch
    {
        ColumnDefinition column => SdkMetadataBridge.ToSdk(column),
        TableDefinition table => SdkMetadataBridge.ToSdk(table),
        RelationshipDefinition relationship => SdkMetadataBridge.ToSdk(relationship),
        _ => throw new InvalidOperationException(model.GetType().Name),
    };

    private static string Differences(string member, object current, object file, params object[] extra)
    {
        var method = Member(member, current.GetType());
        object[] arguments = [current, file, .. extra];
        if (method is null)
        {
            arguments[0] = ToSdk(current);
            arguments[1] = ToSdk(file);
            method = Member(member, arguments[0].GetType())
                ?? throw new InvalidOperationException($"MetadataDifferences has no member {member} for {current.GetType().Name}.");
        }

        try
        {
            var differences = ((IEnumerable)method.Invoke(null, arguments)!).Cast<object>().Select(d => d.ToString()).ToList();
            return differences.Count == 0 ? "none" : string.Join(" | ", differences);
        }
        catch (TargetInvocationException e)
        {
            return $"throws {e.InnerException!.GetType().Name}: {e.InnerException.Message}";
        }
    }

    private static string LabelsMatch(LabelSet? file, LabelSet? current)
    {
        var method = typeof(MetadataDifferences).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m => m.Name == "LabelsMatch" && m.GetParameters() is [var first, ..] && first.ParameterType == typeof(LabelSet));
        object?[] arguments = [file, current];
        if (method is null)
        {
            var fileColumn = SdkMetadataBridge.ToSdk(new TextColumn { DisplayName = file });
            var currentColumn = SdkMetadataBridge.ToSdk(new TextColumn { DisplayName = current });
            arguments = [fileColumn.DisplayName, currentColumn.DisplayName];
            method = typeof(MetadataDifferences).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(m => m.Name == "LabelsMatch");
        }

        return (bool)method.Invoke(null, arguments)! ? "true" : "false";
    }

    // ---- the pin ----

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }

    private static void AssertGolden(string text)
    {
        var path = Path.Combine(RepoRoot(), "tests", "fixtures", "solution-import-twin", GoldenName);
        var actual = Encoding.UTF8.GetBytes(text);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) stream.Write(actual);
            Assert.Fail($"twin pin {GoldenName} written, review and commit");
        }

        Encoding.UTF8.GetString(File.ReadAllBytes(path)).Should().Be(text);
        File.ReadAllBytes(path).Should().Equal(actual);
    }
}
