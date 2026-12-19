using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Admin.Migration;
using Xrmd.Admin.Migration.Import;
using Xrmd.Admin.Migration.Mapping;
using Xrmd.Admin.Migration.Planning;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Migration.Mapping;
using Xrmd.Migration.Planning;
using Xrmd.Migration.Records;
using Xrmd.Migration.Source;
using Xrmd.Solution;
using Xrmd.TestSupport;
using static Xrmd.Integration.Tests.MigrationTestPackage;
using Defs = Xrmd.Model.Metadata;
using SdkLabel = Microsoft.Xrm.Sdk.Label;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pins (S.2h2b2, Decision 12) of the schema half of the migration import, written on the code before it moves from the Microsoft SDK types onto
/// xrmverse's model types, into <c>tests/fixtures/migration-schema-twin/</c>: <c>source-metadata.txt</c> (what the source metadata
/// converter gives for each source metadata shape), <c>diff-solutions.txt</c> (the diff solutions of each component kind and each
/// refusal of the builder), <c>archive-schema.txt</c> (the archive tables the schema phase creates for a package with archive maps, and
/// a build that rolls back) and <c>delta.txt</c> (the schema delta of a package, item by item, with a resume and the option
/// <c>strict</c>). Each test that needs an organization runs on a database of its own through <see cref="MigrationPhaseHarness"/>; the
/// created metadata is written as its model JSON (<see cref="Defs.MetadataJson"/>) with its model CLR type, rows by their columns, the
/// ledger by its issues and chunk marks. Ids are written <c>{new}</c>, dates from 2020 to 2099 <c>{date}</c>, the object type codes of
/// custom tables <c>{otc}</c>, a diff solution's build version <c>1.{date}.{time}.0</c>. A missing file is written once and the test
/// fails; an existing file is never rewritten. These are twin pins of the import, not goldens of a stored or wire format.
/// </summary>
[Collection("xrmd")]
public sealed class MigrationSchemaTwinTests(XrmdFixture fx) : IDisposable
{
    private const string TwinDirectory = "migration-schema-twin";

    private readonly string _root = Directory.CreateTempSubdirectory("xrmd-schematwin-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string Root(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private static JsonObject Label(string text, int language = 1033) =>
        new() { ["LocalizedLabels"] = new JsonArray(new JsonObject { ["Label"] = text, ["LanguageCode"] = language }) };

    private static JsonObject Labels(params (string Text, int Language)[] labels) => new()
    {
        ["LocalizedLabels"] = new JsonArray([.. labels.Select(l => (JsonNode)new JsonObject { ["Label"] = l.Text, ["LanguageCode"] = l.Language })]),
        ["UserLocalizedLabel"] = new JsonObject { ["Label"] = labels[0].Text, ["LanguageCode"] = labels[0].Language },
    };

    private static JsonObject Option(int value, string label, int? state = null)
    {
        var o = new JsonObject { ["Value"] = value, ["Label"] = Label(label) };
        if (state is not null) o["State"] = state;
        return o;
    }

    private static JsonObject OptionSet(params JsonObject[] options) => new()
    {
        ["MetadataId"] = "00000000-0000-4000-8000-0000000000a1", ["IsGlobal"] = false, ["OptionSetType"] = "Picklist",
        ["Options"] = new JsonArray([.. options]),
    };

    /// <summary>A column item of a delta or source schema, in the shape the exporter writes it.</summary>
    private static JsonObject ColumnItem(string table, string column, string? type, JsonObject metadata, JsonObject? relationship = null)
    {
        metadata["LogicalName"] ??= column;
        metadata["SchemaName"] ??= column;
        if (type is not null) metadata["AttributeType"] ??= type == "MultiSelectPicklist" ? "Virtual" : type;
        metadata["DisplayName"] ??= Label(column);
        var item = new JsonObject { ["table"] = table, ["column"] = column, ["metadata"] = metadata };
        if (type is not null) item["type"] = type;
        if (relationship is not null) item["relationship"] = relationship;
        return item;
    }

    private static JsonObject Typed(string type, JsonObject? more = null)
    {
        var o = new JsonObject { ["@odata.type"] = "#Microsoft.Dynamics.CRM." + type };
        foreach (var (key, value) in more ?? []) o[key] = value?.DeepClone();
        return o;
    }

    private static JsonObject OneToManyItem(string name, string referenced, string referencedKey, string referencing, string lookup) => new()
    {
        ["SchemaName"] = name, ["ReferencedEntity"] = referenced, ["ReferencedAttribute"] = referencedKey, ["ReferencingEntity"] = referencing,
        ["ReferencingAttribute"] = lookup, ["RelationshipType"] = "OneToManyRelationship",
    };

    private static JsonObject ManyToManyMetadata(string name, string first, string second) => new()
    {
        ["SchemaName"] = name, ["Entity1LogicalName"] = first, ["Entity2LogicalName"] = second, ["IntersectEntityName"] = name,
        ["Entity1IntersectAttribute"] = first + "id", ["Entity2IntersectAttribute"] = second + "id", ["RelationshipType"] = "ManyToManyRelationship",
    };

    // ==== Source_metadata_is_todays =================================================================================================

    /// <summary>A kind of source item the converter reads: its model and SDK answer types and the parameters of its member.</summary>
    private sealed record ConverterKind(string Name, Type Model, Type Sdk, Type[] Parameters, Type Root);

    private static readonly ConverterKind ColumnKind = new("column", typeof(Defs.ColumnDefinition), typeof(AttributeMetadata),
        [typeof(JsonObject), typeof(string)], typeof(Defs.ColumnDefinition));
    private static readonly ConverterKind TableKind = new("table", typeof(Defs.TableDefinition), typeof(EntityMetadata), [typeof(JsonNode)],
        typeof(Defs.TableDefinition));
    private static readonly ConverterKind OneToManyKind = new("one-to-many", typeof(Defs.OneToManyRelationship), typeof(OneToManyRelationshipMetadata),
        [typeof(JsonNode)], typeof(Defs.RelationshipDefinition));
    private static readonly ConverterKind ManyToManyKind = new("many-to-many", typeof(Defs.ManyToManyRelationship), typeof(ManyToManyRelationshipMetadata),
        [typeof(JsonNode)], typeof(Defs.RelationshipDefinition));
    private static readonly ConverterKind LabelKind = new("label", typeof(Defs.LabelSet), typeof(SdkLabel), [typeof(JsonObject), typeof(string)],
        typeof(Defs.LabelSet));

    /// <summary>A source item of the corpus: its title, kind, the converter's arguments and the default type its JSON is cleaned with.</summary>
    private sealed record SourceItem(string Title, ConverterKind Kind, object?[] Arguments, JsonNode? Metadata, string? DefaultType);

    private static SourceItem Column(string title, JsonObject item, string? table = null) =>
        new(title, ColumnKind, [item, table], item["metadata"],
            (string?)item["type"] is { } type ? SourceMetadataConverter.AttributeTypes.GetValueOrDefault(type) : null);

    private static SourceItem Table(string title, JsonNode metadata) => new(title, TableKind, [metadata], metadata, null);

    private static SourceItem OneToMany(string title, JsonNode metadata) => new(title, OneToManyKind, [metadata], metadata, "OneToManyRelationshipMetadata");

    private static SourceItem ManyToMany(string title, JsonNode metadata) => new(title, ManyToManyKind, [metadata], metadata, "ManyToManyRelationshipMetadata");

    private static SourceItem LabelOf(string title, JsonObject? option, string fallback) => new(title, LabelKind, [option, fallback], option?["Label"], null);

    /// <summary>
    /// The corpus of <c>source-metadata.txt</c>: every item of <see cref="SourceSchemaFixture.Schema"/>; a column of every type the
    /// converter names (<see cref="SourceMetadataConverter.AttributeTypes"/>); <c>@odata.type</c> given in each spelling, given against
    /// the item's type, left out with and without an item type, unknown; nested option sets and labels, with their own
    /// <c>@odata.type</c> and the source server's properties at every depth; labels in several languages; a mapped table's column with
    /// and without <c>EntityLogicalName</c>; tables, both relationship kinds and option labels; properties of the wrong JSON kind.
    /// </summary>
    private static IEnumerable<SourceItem> SourceItems()
    {
        var fixture = SourceSchemaFixture.Schema();
        foreach (var t in fixture["tables"]!.AsArray().OfType<JsonObject>()) yield return Table($"fixture table {t["table"]}", t["metadata"]!);
        foreach (var c in fixture["columns"]!.AsArray().OfType<JsonObject>())
        {
            yield return Column($"fixture column {c["table"]}.{c["column"]}", c);
            if (c["relationship"] is JsonObject r) yield return OneToMany($"fixture relationship of {c["table"]}.{c["column"]}", r);
        }
        foreach (var r in fixture["relationships"]!.AsArray().OfType<JsonObject>()) yield return ManyToMany($"fixture relationship {r["schemaName"]}", r["metadata"]!);
        foreach (var o in fixture["optionValues"]!.AsArray().Concat(fixture["statusValues"]!.AsArray()).OfType<JsonObject>())
            yield return LabelOf($"fixture label of {o["table"]}.{o["column"]}:{o["value"]}", o["metadata"] as JsonObject, "fallback");

        // Every type the converter names, each with the properties of its kind.
        yield return Column("String", ColumnItem("new_sdx", "new_text", "String", Typed("StringAttributeMetadata", new()
        {
            ["MaxLength"] = 120, ["Format"] = "Email", ["FormatName"] = new JsonObject { ["Value"] = "Email" }, ["ImeMode"] = "Auto",
            ["RequiredLevel"] = new JsonObject { ["Value"] = "ApplicationRequired", ["CanBeChanged"] = true, ["ManagedPropertyLogicalName"] = "canmodifyrequirementlevelsettings" },
            ["IsAuditEnabled"] = new JsonObject { ["Value"] = true, ["CanBeChanged"] = true }, ["Description"] = Labels(("A text", 1033), ("Un testo", 1040)),
        })));
        yield return Column("Memo", ColumnItem("new_sdx", "new_memo", "Memo", Typed("MemoAttributeMetadata", new() { ["MaxLength"] = 4000, ["Format"] = "TextArea" })));
        yield return Column("Integer", ColumnItem("new_sdx", "new_count", "Integer", Typed("IntegerAttributeMetadata", new()
            { ["MinValue"] = -5, ["MaxValue"] = 500, ["Format"] = "Duration" })));
        yield return Column("BigInt", ColumnItem("new_sdx", "new_big", "BigInt", Typed("BigIntAttributeMetadata", new()
            { ["MinValue"] = -9007199254740991, ["MaxValue"] = 9007199254740991 })));
        yield return Column("Decimal", ColumnItem("new_sdx", "new_amount", "Decimal", Typed("DecimalAttributeMetadata", new()
            { ["Precision"] = 4, ["MinValue"] = -1000.5, ["MaxValue"] = 1000.25 })));
        yield return Column("Double", ColumnItem("new_sdx", "new_ratio", "Double", Typed("DoubleAttributeMetadata", new()
            { ["Precision"] = 3, ["MinValue"] = -1.5, ["MaxValue"] = 2.75 })));
        yield return Column("Money", ColumnItem("new_sdx", "new_price", "Money", Typed("MoneyAttributeMetadata", new()
            { ["Precision"] = 2, ["PrecisionSource"] = 0, ["MinValue"] = 0, ["MaxValue"] = 1000000, ["IsBaseCurrency"] = false })));
        yield return Column("Boolean", ColumnItem("new_sdx", "new_flag", "Boolean", Typed("BooleanAttributeMetadata", new()
        {
            ["DefaultValue"] = true,
            ["OptionSet"] = new JsonObject
            {
                ["@odata.type"] = "#Microsoft.Dynamics.CRM.BooleanOptionSetMetadata", ["MetadataId"] = "00000000-0000-4000-8000-0000000000b1",
                ["IsGlobal"] = false, ["OptionSetType"] = "Boolean",
                ["TrueOption"] = new JsonObject { ["Value"] = 1, ["Label"] = Labels(("Yes", 1033), ("Sì", 1040)), ["MetadataId"] = "00000000-0000-4000-8000-0000000000b2" },
                ["FalseOption"] = new JsonObject { ["Value"] = 0, ["Label"] = Label("No"), ["IsManaged"] = false },
            },
        })));
        yield return Column("DateTime", ColumnItem("new_sdx", "new_due", "DateTime", Typed("DateTimeAttributeMetadata", new()
        {
            ["Format"] = "DateOnly", ["DateTimeBehavior"] = new JsonObject { ["Value"] = "DateOnly" },
            ["CanChangeDateTimeBehavior"] = new JsonObject { ["Value"] = false, ["CanBeChanged"] = false },
        })));
        yield return Column("Picklist", ColumnItem("new_sdx", "new_kind", "Picklist", Typed("PicklistAttributeMetadata", new()
        {
            ["DefaultFormValue"] = 100000001,
            ["OptionSet"] = OptionSet(Option(100000000, "One"), new JsonObject
            {
                ["Value"] = 100000001, ["Color"] = "#ff0000", ["Label"] = Labels(("Two", 1033), ("Due", 1040)), ["Description"] = Label("The second"),
                ["IsManaged"] = false, ["MetadataId"] = "00000000-0000-4000-8000-0000000000c1", ["ExternalValue"] = "",
            }),
        })));
        yield return Column("MultiSelectPicklist", ColumnItem("new_sdx", "new_tags", "MultiSelectPicklist", Typed("MultiSelectPicklistAttributeMetadata", new()
            { ["OptionSet"] = OptionSet(Option(1, "Red"), Option(2, "Green")) })));
        yield return Column("Lookup", ColumnItem("new_sdx", "new_accountid", "Lookup", Typed("LookupAttributeMetadata", new()
            { ["Targets"] = new JsonArray("account") })));
        yield return Column("Customer", ColumnItem("new_sdx", "new_customerid", "Customer", Typed("LookupAttributeMetadata", new()
            { ["Targets"] = new JsonArray("account", "contact"), ["AttributeType"] = "Customer" })));
        yield return Column("Status", ColumnItem("new_sdx", "statuscode", "Status", Typed("StatusAttributeMetadata", new()
        {
            ["OptionSet"] = new JsonObject
            {
                ["IsGlobal"] = false, ["OptionSetType"] = "Status",
                ["Options"] = new JsonArray(Typed("StatusOptionMetadata", Option(1, "Active", 0)), Typed("StatusOptionMetadata", Option(2, "Inactive", 1))),
            },
        })));
        yield return Column("State", ColumnItem("new_sdx", "statecode", "State", Typed("StateAttributeMetadata", new()
        {
            ["OptionSet"] = new JsonObject
            {
                ["IsGlobal"] = false, ["OptionSetType"] = "State",
                ["Options"] = new JsonArray(
                    Typed("StateOptionMetadata", new() { ["Value"] = 0, ["Label"] = Label("Active"), ["DefaultStatus"] = 1, ["InvariantName"] = "Active" }),
                    Typed("StateOptionMetadata", new() { ["Value"] = 1, ["Label"] = Label("Inactive"), ["DefaultStatus"] = 2, ["InvariantName"] = "Inactive" })),
            },
        })));
        yield return Column("Uniqueidentifier", ColumnItem("new_sdx", "new_sdxid", "Uniqueidentifier", Typed("UniqueIdentifierAttributeMetadata", new()
            { ["IsPrimaryId"] = true })));

        // @odata.type: each spelling, against the item's type, left out (with and without an item type), unknown.
        yield return Column("@odata.type with the Microsoft.Dynamics.CRM prefix and no #", ColumnItem("new_sdx", "new_memo2", "Memo",
            new JsonObject { ["@odata.type"] = "Microsoft.Dynamics.CRM.MemoAttributeMetadata", ["MaxLength"] = 100 }));
        yield return Column("@odata.type without a prefix", ColumnItem("new_sdx", "new_memo3", "Memo",
            new JsonObject { ["@odata.type"] = "MemoAttributeMetadata", ["MaxLength"] = 100 }));
        yield return Column("@odata.type against the item's type (String given, item says Integer)", ColumnItem("new_sdx", "new_mixed", "Integer",
            Typed("StringAttributeMetadata", new() { ["MaxLength"] = 50 })));
        yield return Column("@odata.type left out: the item's type", ColumnItem("new_sdx", "new_cast", "Picklist", new JsonObject
        {
            ["@odata.context"] = "https://contoso.example.com/api/data/v9.2/$metadata#EntityDefinitions('account')/Attributes/Microsoft.Dynamics.CRM.PicklistAttributeMetadata/$entity",
            ["OptionSet"] = OptionSet(Option(100000000, "Low")),
        }));
        yield return Column("@odata.type left out and no item type", ColumnItem("new_sdx", "new_untyped", null, new JsonObject { ["AttributeType"] = "String", ["MaxLength"] = 10 }));
        yield return Column("@odata.type left out, an item type the converter does not name", ColumnItem("new_sdx", "new_file", "File", new JsonObject { ["MaxSizeInKB"] = 10 }));
        yield return Column("@odata.type unknown", ColumnItem("new_sdx", "new_odd", "String", Typed("NoSuchAttributeMetadata", new() { ["MaxLength"] = 10 })));

        // Nested option sets and labels with their own @odata.type and server-owned properties at every depth; annotations.
        yield return Column("nested @odata.type, server-owned properties and annotations at every depth", ColumnItem("new_sdx", "new_deep", "Picklist", new JsonObject
        {
            ["@odata.type"] = "#Microsoft.Dynamics.CRM.PicklistAttributeMetadata", ["@odata.etag"] = "W/\"1\"", ["MetadataId"] = "00000000-0000-4000-8000-0000000000d1",
            ["IsManaged"] = false, ["HasChanged"] = null, ["ColumnNumber"] = 42, ["CreatedOn"] = "2025-01-02T03:04:05Z", ["ModifiedOn"] = "2025-01-02T03:04:05Z",
            ["IntroducedVersion"] = "1.0", ["IsCustomAttribute"] = true, ["AttributeOf"] = null, ["LinkedAttributeId"] = null, ["InheritsFrom"] = null,
            ["OptionSet@odata.associationLink"] = "x", ["Description@OData.Community.Display.V1.FormattedValue"] = "kept", ["@Microsoft.Dynamics.CRM.totalrecordcount"] = 1,
            ["OptionSet"] = new JsonObject
            {
                ["@odata.type"] = "#Microsoft.Dynamics.CRM.OptionSetMetadata", ["MetadataId"] = "00000000-0000-4000-8000-0000000000d2", ["IsManaged"] = false,
                ["IntroducedVersion"] = "1.0", ["IsGlobal"] = false, ["OptionSetType"] = "Picklist", ["Name"] = "new_sdx_new_deep",
                ["DisplayName"] = new JsonObject
                {
                    ["@odata.type"] = "#Microsoft.Dynamics.CRM.Label",
                    ["LocalizedLabels"] = new JsonArray(new JsonObject
                    {
                        ["@odata.type"] = "#Microsoft.Dynamics.CRM.LocalizedLabel", ["Label"] = "Deep", ["LanguageCode"] = 1033, ["IsManaged"] = false,
                        ["MetadataId"] = "00000000-0000-4000-8000-0000000000d3", ["HasChanged"] = null,
                    }),
                },
                ["Options"] = new JsonArray(new JsonObject
                {
                    ["Value"] = 100000000, ["MetadataId"] = "00000000-0000-4000-8000-0000000000d4", ["IsManaged"] = false, ["HasChanged"] = null,
                    ["Label@odata.type"] = "x", ["Label@OData.Community.Display.V1.FormattedValue"] = "kept too",
                    ["Label"] = new JsonObject
                    {
                        ["LocalizedLabels"] = new JsonArray(new JsonObject { ["Label"] = "Shallow", ["LanguageCode"] = 1033, ["IsManaged"] = true, ["MetadataId"] = "00000000-0000-4000-8000-0000000000d5" }),
                        ["UserLocalizedLabel"] = new JsonObject { ["Label"] = "Shallow", ["LanguageCode"] = 1033, ["MetadataId"] = "00000000-0000-4000-8000-0000000000d6" },
                    },
                }),
            },
        }));
        yield return Column("a global choice the column is bound to", ColumnItem("new_sdx", "new_level", "Picklist", Typed("PicklistAttributeMetadata", new()
        {
            ["OptionSet"] = new JsonObject
            {
                ["IsGlobal"] = true, ["OptionSetType"] = "Picklist", ["Name"] = "new_levels", ["DisplayName"] = Labels(("Levels", 1033), ("Livelli", 1040)),
                ["Options"] = new JsonArray(Option(100000000, "Low"), Option(100000001, "High")),
            },
            ["GlobalOptionSet@odata.associationLink"] = "x",
        })));

        // A mapped table's column: EntityLogicalName replaced when present, not added when absent.
        var mapped = ColumnItem("lead", "new_rating", "Picklist", new JsonObject { ["EntityLogicalName"] = "lead", ["OptionSet"] = OptionSet(Option(100000000, "Cold")) });
        yield return Column("a mapped table's column with EntityLogicalName, on its target", mapped, "xv_lead");
        yield return Column("the same column read without a target table", (JsonObject)mapped.DeepClone());
        yield return Column("a mapped table's column without EntityLogicalName, on its target", ColumnItem("lead", "new_score", "Integer",
            Typed("IntegerAttributeMetadata", new() { ["MinValue"] = 0, ["MaxValue"] = 100 })), "xv_lead");

        // Properties of the wrong JSON kind.
        yield return Column("a number property given as text", ColumnItem("new_sdx", "new_bad1", "String", new JsonObject { ["MaxLength"] = "not a number" }));
        yield return Column("a managed property given as text", ColumnItem("new_sdx", "new_bad2", "String", new JsonObject { ["RequiredLevel"] = "None" }));
        yield return Column("an enum property with an unknown name", ColumnItem("new_sdx", "new_bad3", "String", new JsonObject { ["Format"] = "Bogus" }));
        yield return Column("an option set given as an array", ColumnItem("new_sdx", "new_bad4", "Picklist", new JsonObject { ["OptionSet"] = new JsonArray() }));
        yield return Column("a label given as text", ColumnItem("new_sdx", "new_bad5", "String", new JsonObject { ["DisplayName"] = "Name" }));
        yield return Column("a lookup's targets given as text", ColumnItem("new_sdx", "new_bad6", "Lookup", new JsonObject { ["Targets"] = "account" }));
        yield return Column("no metadata", new JsonObject { ["table"] = "new_sdx", ["column"] = "new_none", ["type"] = "String" });

        // Tables.
        yield return Table("a table with the source server's properties at depth", new JsonObject
        {
            ["@odata.context"] = "x", ["MetadataId"] = "00000000-0000-4000-8000-0000000000e1", ["ObjectTypeCode"] = 10042, ["IsCustomEntity"] = true,
            ["IsManaged"] = false, ["IntroducedVersion"] = "1.0", ["CreatedOn"] = "2025-01-02T03:04:05Z", ["LogicalName"] = "new_sdx", ["SchemaName"] = "new_Sdx",
            ["EntitySetName"] = "new_sdxs", ["PrimaryIdAttribute"] = "new_sdxid", ["PrimaryNameAttribute"] = "new_name",
            ["DisplayName"] = Labels(("Example", 1033), ("Esempio", 1040)), ["DisplayCollectionName"] = Label("Examples"), ["Description"] = Label("An example"),
            ["OwnershipType"] = "OrganizationOwned", ["IsActivity"] = false, ["TableType"] = "Standard", ["HasNotes"] = false, ["HasActivities"] = true,
            ["IsValidForQueue"] = new JsonObject { ["Value"] = true, ["CanBeChanged"] = true, ["ManagedPropertyLogicalName"] = "canmodifyqueuesettings" },
            ["IsAuditEnabled"] = new JsonObject { ["Value"] = true, ["CanBeChanged"] = true, ["ManagedPropertyLogicalName"] = "canmodifyauditsettings" },
            ["ChangeTrackingEnabled"] = true, ["IsDuplicateDetectionEnabled"] = new JsonObject { ["Value"] = false, ["CanBeChanged"] = true },
        });
        yield return Table("an activity table", new JsonObject
        {
            ["@odata.type"] = "#Microsoft.Dynamics.CRM.EntityMetadata", ["LogicalName"] = "new_sdvisit", ["SchemaName"] = "new_SdVisit",
            ["PrimaryIdAttribute"] = "activityid", ["PrimaryNameAttribute"] = "subject", ["DisplayName"] = Label("Visit"), ["OwnershipType"] = "UserOwned",
            ["IsActivity"] = true, ["ActivityTypeMask"] = 1, ["IsAvailableOffline"] = true,
        });
        yield return Table("a table with an ownership of the wrong kind", new JsonObject { ["LogicalName"] = "new_sdbad", ["OwnershipType"] = 1 });

        // Relationships.
        yield return OneToMany("a 1:N relationship with its cascade and menu", new JsonObject
        {
            ["@odata.type"] = "#Microsoft.Dynamics.CRM.OneToManyRelationshipMetadata", ["MetadataId"] = "00000000-0000-4000-8000-0000000000f1", ["IsManaged"] = false,
            ["IsCustomRelationship"] = true, ["SchemaName"] = "new_account_new_sdx", ["ReferencedEntity"] = "account", ["ReferencedAttribute"] = "accountid",
            ["ReferencingEntity"] = "new_sdx", ["ReferencingAttribute"] = "new_accountid", ["IsHierarchical"] = false, ["RelationshipType"] = "OneToManyRelationship",
            ["CascadeConfiguration"] = new JsonObject
            {
                ["Assign"] = "NoCascade", ["Delete"] = "RemoveLink", ["Merge"] = "NoCascade", ["Reparent"] = "NoCascade", ["Share"] = "NoCascade",
                ["Unshare"] = "NoCascade", ["RollupView"] = "NoCascade",
            },
            ["AssociatedMenuConfiguration"] = new JsonObject
            {
                ["Behavior"] = "UseLabel", ["Group"] = "Details", ["Order"] = 10000, ["Label"] = Labels(("Examples", 1033), ("Esempi", 1040)),
                ["MetadataId"] = "00000000-0000-4000-8000-0000000000f2",
            },
        });
        yield return OneToMany("a 1:N relationship whose @odata.type is N:N", new JsonObject
        {
            ["@odata.type"] = "#Microsoft.Dynamics.CRM.ManyToManyRelationshipMetadata", ["SchemaName"] = "new_sdwrong", ["Entity1LogicalName"] = "account",
            ["Entity2LogicalName"] = "contact",
        });
        yield return ManyToMany("an N:N relationship with @odata.type and menus", new JsonObject
        {
            ["@odata.type"] = "#Microsoft.Dynamics.CRM.ManyToManyRelationshipMetadata", ["MetadataId"] = "00000000-0000-4000-8000-0000000000f3",
            ["SchemaName"] = "new_sdx_contact", ["Entity1LogicalName"] = "new_sdx", ["Entity2LogicalName"] = "contact", ["IntersectEntityName"] = "new_sdx_contact",
            ["Entity1IntersectAttribute"] = "new_sdxid", ["Entity2IntersectAttribute"] = "contactid", ["RelationshipType"] = "ManyToManyRelationship",
            ["Entity1AssociatedMenuConfiguration"] = new JsonObject { ["Behavior"] = "UseCollectionName", ["Group"] = "Details", ["Order"] = 10000 },
            ["Entity2AssociatedMenuConfiguration"] = new JsonObject { ["Behavior"] = "UseLabel", ["Group"] = "Details", ["Label"] = Label("Contacts") },
        });
        yield return ManyToMany("an N:N relationship whose @odata.type is 1:N", OneToManyItem("new_sdwrong2", "account", "accountid", "new_sdx", "new_accountid")
            .Let(o => o["@odata.type"] = "#Microsoft.Dynamics.CRM.OneToManyRelationshipMetadata"));

        // Option labels.
        yield return LabelOf("an option with labels in two languages", new JsonObject { ["Value"] = 1, ["Label"] = Labels(("One", 1033), ("Uno", 1040)) }, "1");
        yield return LabelOf("an option label with the source server's properties", new JsonObject
        {
            ["Value"] = 2,
            ["Label"] = new JsonObject
            {
                ["@odata.type"] = "#Microsoft.Dynamics.CRM.Label",
                ["LocalizedLabels"] = new JsonArray(new JsonObject { ["Label"] = "Two", ["LanguageCode"] = 1033, ["IsManaged"] = false, ["MetadataId"] = "00000000-0000-4000-8000-0000000000a2" }),
            },
        }, "2");
        yield return LabelOf("an option without a label", new JsonObject { ["Value"] = 3 }, "Three");
        yield return LabelOf("no option", null, "Four");
        yield return LabelOf("an option whose label is empty", new JsonObject { ["Value"] = 5, ["Label"] = new JsonObject() }, "Five");
        yield return LabelOf("an option whose label is text", new JsonObject { ["Value"] = 6, ["Label"] = "Six" }, "Six");
        yield return LabelOf("an option whose label's language is text", new JsonObject
        {
            ["Value"] = 7, ["Label"] = new JsonObject { ["LocalizedLabels"] = new JsonArray(new JsonObject { ["Label"] = "Seven", ["LanguageCode"] = "en" }) },
        }, "Seven");
    }

    /// <summary>
    /// (S.2h2b2, Decision 12(a)) <c>source-metadata.txt</c>: for each source item of <see cref="SourceItems"/>, the converter's answer as its model JSON with its
    /// model CLR type, or the exception's type and text; then the item's cleaned JSON (<see cref="SourceMetadataConverter.Clean"/>).
    /// The converter's member is found by reflection by its parameters and answer type (the model type when it has one, else the SDK
    /// type, whose answer is written as its model twin), so the test compiles and reads the same whichever types it answers with.
    /// </summary>
    [Fact]
    public void Source_metadata_is_todays()
    {
        var text = new StringBuilder();
        foreach (var item in SourceItems())
        {
            text.Append("=== ").Append(item.Title).Append(" (").Append(item.Kind.Name).Append(") ===\n");
            text.Append("converted: ").Append(Converted(item)).Append('\n');
            string clean;
            try
            {
                clean = SourceMetadataConverter.Clean(item.Metadata, item.DefaultType) ?? "null";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                clean = "throws " + ex.GetType().Name + ": " + ex.Message;
            }
            text.Append("clean: ").Append(clean).Append('\n');
        }
        AssertTwin("source-metadata.txt", text.ToString());
    }

    /// <summary>The converter's member of <paramref name="kind"/>: the one answering the model type, else the one answering the SDK type.</summary>
    private static MethodInfo ConverterMember(ConverterKind kind)
    {
        var members = typeof(SourceMetadataConverter).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.GetParameters().Select(p => p.ParameterType).SequenceEqual(kind.Parameters)).ToList();
        return members.SingleOrDefault(m => kind.Model.IsAssignableFrom(m.ReturnType))
               ?? members.Single(m => m.ReturnType == kind.Sdk);
    }

    private static string Converted(SourceItem item)
    {
        try
        {
            var answer = ConverterMember(item.Kind).Invoke(null, item.Arguments);
            var model = answer is null || item.Kind.Model.IsInstanceOfType(answer) ? answer : ModelOf(answer);
            return model is null ? "null" : model.GetType().Name + " " + JsonSerializer.Serialize(model, item.Kind.Root, Defs.MetadataJson.Options);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var inner = ex is TargetInvocationException { InnerException: { } e } ? e : ex;
            return "throws " + inner.GetType().Name + ": " + inner.Message;
        }
    }

    /// <summary>
    /// The model twin of an SDK answer: a label through its JSON (as the SDK twins convert a label), any other definition through the
    /// bridge's <c>ToModel</c> of its type, found by reflection.
    /// </summary>
    private static object ModelOf(object sdk)
    {
        if (sdk is SdkLabel label)
            return JsonSerializer.Deserialize<Defs.LabelSet>(JsonSerializer.Serialize(label, MetadataSerializer.Options), Defs.MetadataJson.Options)!;
        var toModel = typeof(SdkMetadataBridge).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == "ToModel" && m.GetParameters() is [var p] && p.ParameterType.IsInstanceOfType(sdk));
        try
        {
            return toModel.Invoke(null, [sdk])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is { } inner)
        {
            throw new InvalidOperationException("the model twin could not be made: " + inner.GetType().Name + ": " + inner.Message);
        }
    }

    // ==== Diff_solutions_are_todays =================================================================================================

    /// <summary>The map of the diff solutions: the source table <c>xs_firm</c> is <c>account</c>, the N:N <c>new_dsold_contact</c> is <c>new_dsproj_contact</c>.</summary>
    private const string DiffMap = """
        version: 1
        tables:
          - source: xs_firm
            target: account
        relationships:
          - { source: new_dsold_contact, target: new_dsproj_contact }
        """;

    private static readonly DateTimeOffset CheckedOn = new(2026, 12, 1, 10, 20, 0, TimeSpan.Zero);

    private static MigrationPlan Plan(IReadOnlyList<PlanPublisher> publishers, params PlanComponent[] components) =>
        new(new PlanPackage("https://contoso.example.com", new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero), "aa"),
            new PlanTarget("twin", CheckedOn), [], publishers, components, []);

    private static readonly PlanPublisher Contoso = new("contoso", "new", 10000, false);

    private static SourceSchemaValue Value(string table, string column, int value, int? state, string label, string? optionSet = null) =>
        new(table, column, value, state, optionSet, state is null ? Option(value, label) : Option(value, label, state));

    /// <summary>
    /// The source schema of the diff solutions: the new table <c>new_dsproj</c> (a primary name, a lookup to <c>xs_firm</c>, which the
    /// map sends to <c>account</c>, a money column), the account columns <c>new_dsshade</c> (bound to the global choice
    /// <c>new_dsshades</c>, which the organization lacks) and <c>new_dshue</c> (bound to <c>new_dscolors</c>, which it has), the N:N
    /// <c>new_dsold_contact</c> (renamed by the map), option values of the account's local choice <c>new_tier</c>, of its column
    /// <c>new_dscolor</c> (bound to <c>new_dscolors</c>) and of the task's <c>prioritycode</c> (no custom prefix), status reasons of
    /// <c>account</c> and <c>new_dsproj</c>; the publishers <c>contoso</c> (<c>new</c>), <c>aapub</c> (<c>aa</c>) and <c>zzpub</c> (<c>zz</c>).
    /// </summary>
    private static SourceSchema DiffSchema() => new(
        [
            new SourceSchemaTable("new_dsproj", new JsonObject
            {
                ["@odata.context"] = "x", ["MetadataId"] = "00000000-0000-4000-8000-000000000101", ["LogicalName"] = "new_dsproj", ["SchemaName"] = "new_DsProj",
                ["EntitySetName"] = "new_dsprojs", ["PrimaryIdAttribute"] = "new_dsprojid", ["PrimaryNameAttribute"] = "new_name",
                ["DisplayName"] = Labels(("Project", 1033), ("Progetto", 1040)), ["DisplayCollectionName"] = Label("Projects"), ["OwnershipType"] = "UserOwned",
                ["IsActivity"] = false, ["TableType"] = "Standard", ["HasNotes"] = true, ["HasActivities"] = false,
            }),
            new SourceSchemaTable("aa_other", new JsonObject
            {
                ["LogicalName"] = "aa_other", ["SchemaName"] = "aa_Other", ["PrimaryIdAttribute"] = "aa_otherid", ["PrimaryNameAttribute"] = "aa_name",
                ["DisplayName"] = Label("Other"), ["OwnershipType"] = "OrganizationOwned",
            }),
        ],
        [
            Col("new_dsproj", "new_name", "String", Typed("StringAttributeMetadata", new() { ["MaxLength"] = 200, ["RequiredLevel"] = new JsonObject { ["Value"] = "ApplicationRequired" } })),
            Col("new_dsproj", "new_firmid", "Lookup", Typed("LookupAttributeMetadata", new() { ["Targets"] = new JsonArray("xs_firm") }),
                OneToManyItem("new_xs_firm_new_dsproj", "xs_firm", "xs_firmid", "new_dsproj", "new_firmid")),
            Col("new_dsproj", "new_budget", "Money", Typed("MoneyAttributeMetadata", new() { ["Precision"] = 2, ["MinValue"] = 0, ["MaxValue"] = 1000000 })),
            Col("account", "new_dsshade", "Picklist", new JsonObject
            {
                ["OptionSet"] = new JsonObject
                {
                    ["MetadataId"] = "00000000-0000-4000-8000-000000000102", ["IsGlobal"] = true, ["OptionSetType"] = "Picklist", ["Name"] = "new_dsshades",
                    ["DisplayName"] = Label("Shades"), ["Options"] = new JsonArray(Option(100000000, "Light"), Option(100000001, "Dark")),
                },
            }),
            Col("account", "new_dshue", "Picklist", new JsonObject
            {
                ["OptionSet"] = new JsonObject
                {
                    ["IsGlobal"] = true, ["OptionSetType"] = "Picklist", ["Name"] = "new_dscolors", ["Options"] = new JsonArray(Option(100000000, "Red")),
                },
            }),
            Col("zz_t", "aa_note", "String", Typed("StringAttributeMetadata", new() { ["MaxLength"] = 100 })),
            Col("aa_other", "aa_name", "String", Typed("StringAttributeMetadata", new() { ["MaxLength"] = 100 })),
        ],
        [new SourceSchemaRelationship("new_dsold_contact", ManyToManyMetadata("new_dsold_contact", "new_dsproj", "contact"))],
        [
            Value("account", "new_tier", 100000003, null, "Platinum"), Value("account", "new_dscolor", 100000004, null, "Blue", "new_dscolors"),
            Value("task", "prioritycode", 100000005, null, "Urgent"),
        ],
        [Value("account", "statuscode", 100000002, 0, "Waiting"), Value("new_dsproj", "statuscode", 100000004, 1, "Merged")],
        [new SourcePublisher("contoso", "new", 10000, "Contoso"), new SourcePublisher("aapub", "aa", 20000, "First"), new SourcePublisher("zzpub", "zz", 30000, "")]);

    private static SourceSchemaColumn Col(string table, string column, string type, JsonObject metadata, JsonObject? relationship = null)
    {
        var item = ColumnItem(table, column, type, metadata, relationship);
        return new SourceSchemaColumn(table, column, type, (JsonObject)item["metadata"]!, relationship);
    }

    /// <summary>The source catalog of the archive entry of the diff solutions: <c>quote</c> with a lookup of each kind.</summary>
    private static SourceCatalog DiffCatalog() => new(
    [
        new SourceCatalogTable("quote", "quoteid", 1084, "user", false,
        [
            new("quoteid", "Uniqueidentifier", [], false), new("name", "String", [], false, "Offer name", MaxLength: 300),
            new("accountid", "Lookup", ["account"], false, "Account"), new("firmid", "Lookup", ["xs_firm"], false, "Firm"),
            new("projectid", "Lookup", ["new_dsproj"], false, "Project"), new("opportunityid", "Lookup", ["opportunity"], false, "Deal"),
            new("customerid", "Customer", ["account", "contact"], false, "Customer"), new("statecode", "State", [], false, "State"),
            new("statuscode", "Status", [], false, "Status reason"),
        ], "Offer"),
    ],
    [
        new("quote", "statecode", 0, null, "Draft"), new("quote", "statecode", 1, null, "Active"),
        new("quote", "statuscode", 1, 0, "In progress"), new("quote", "statuscode", 3, 1, "Open"),
    ]);

    /// <summary>
    /// (S.2h2b2, Decision 12(b)) <c>diff-solutions.txt</c>: the diff solutions (<c>solution.xml</c> and <c>customizations.xml</c>) the builder writes for an
    /// organization with the global choice <c>new_dscolors</c>, the account choices <c>new_tier</c> (local) and <c>new_dscolor</c> (bound
    /// to <c>new_dscolors</c>): a plan with a new table (its primary name, a lookup to a mapped table), a column bound to a global choice
    /// the organization lacks and one bound to a global choice it has, a global and two local choices (one without a custom prefix)
    /// gaining values, status reasons on an existing and on a new table, an N:N renamed by the map; the same new table with an archive
    /// entry whose lookups are kept (to a table the organization has, a mapped table and a planned table), kept as text and a customer
    /// lookup; then each refusal of the builder.
    /// </summary>
    [Fact]
    public async Task Diff_solutions_are_todays()
    {
        await using var pin = await Pin.StartAsync(fx);
        var admin = pin.Admin;
        await MigrationPlanTests.AddTierAsync(pin.H, fx);
        await admin.ExecuteAsync(new CreateOptionSetRequest
        {
            OptionSet = new OptionSetMetadata
            {
                Name = "new_dscolors", IsGlobal = true, OptionSetType = OptionSetType.Picklist, DisplayName = TestHelpers.Label("Colors"),
                Options = { new OptionMetadata(TestHelpers.Label("Red"), 100000000) },
            },
        });
        await admin.ExecuteAsync(new CreateAttributeRequest
        {
            EntityName = "account",
            Attribute = new PicklistAttributeMetadata
            {
                LogicalName = "new_dscolor", SchemaName = "new_dscolor", DisplayName = TestHelpers.Label("Color"),
                RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                OptionSet = new OptionSetMetadata { IsGlobal = true, Name = "new_dscolors" },
            },
        });
        var store = pin.Store;
        var schema = DiffSchema();
        var maps = MigrationMaps.Parse([DiffMap]);
        var text = new StringBuilder();

        PlanComponent Table(string name) => new(PlanKind.Table, name, Rows: 1, Create: true);
        PlanComponent Column(string table, string name, string type, string? to = null) => new(PlanKind.Column, name, Table: table, Type: type, To: to, Rows: 1, Create: true);
        PlanComponent OptionValue(string table, string column, int value, string label) =>
            new(PlanKind.OptionValue, column, Table: table, Column: column, Value: value, Label: label, Rows: 1, Create: true);
        var project = Table("new_dsproj");

        void Case(string title, MigrationPlan plan, SourceCatalog? catalog = null)
        {
            text.Append("## ").Append(title).Append('\n');
            try
            {
                foreach (var s in DiffSolutionBuilder.Build(schema, plan, maps, store, catalog))
                {
                    var (solution, customizations, _) = SolutionZip.Read(s.Zip);
                    text.Append("solution ").Append(s.UniqueName).Append(' ').Append(s.Version).Append(" file ").Append(s.FileName).Append('\n');
                    text.Append("solution.xml\n").Append(solution).Append('\n');
                    text.Append("customizations.xml\n").Append(customizations).Append('\n');
                }
            }
            catch (Exception ex) when (ex is DiffSolutionException or InvalidOperationException)
            {
                text.Append("throws ").Append(ex.GetType().Name).Append(": ").Append(ex.Message).Append('\n');
            }
        }

        Case("a new table, columns on global choices, choices and status reasons gaining values, an N:N renamed by a map", Plan([Contoso],
            project, Column("new_dsproj", "new_name", "String"), Column("new_dsproj", "new_firmid", "Lookup", "account"), Column("new_dsproj", "new_budget", "Money"),
            Column("account", "new_dsshade", "Picklist"), Column("account", "new_dshue", "Picklist"),
            OptionValue("account", "new_tier", 100000003, "Platinum"), OptionValue("account", "new_dscolor", 100000004, "Blue"),
            OptionValue("task", "prioritycode", 100000005, "Urgent"),
            new PlanComponent(PlanKind.StatusReason, "account", Table: "account", Value: 100000002, State: 0, Label: "Waiting", Rows: 1, Create: true),
            new PlanComponent(PlanKind.StatusReason, "new_dsproj", Table: "new_dsproj", Value: 100000004, State: 1, Label: "Merged", Rows: 1, Create: true),
            new PlanComponent(PlanKind.Relationship, "new_dsproj_contact", Type: "ManyToMany", From: "new_dsproj", To: "contact", Rows: 1, Create: true)));
        Case("a new table and an archive entry with each kind of lookup", Plan([Contoso], project, Column("new_dsproj", "new_name", "String"),
            new PlanComponent(PlanKind.Archive, "quote", Source: "quote", Target: "xrmva_quote", Rows: 1, Create: true)), DiffCatalog());

        // The refusals.
        Case("a column whose table is neither in the organization nor decided yes", Plan([Contoso], Column("new_dsnone", "new_code", "String")));
        Case("a column of a table the organization does not have and the source schema does not describe", Plan([Contoso],
            Table("aa_other"), Column("zz_t", "aa_note", "String"), Table("zz_t")));
        Case("a column the source schema does not have", Plan([Contoso], Column("account", "new_dsghost", "String")));
        Case("option values of a choice column the organization does not have", Plan([Contoso], OptionValue("account", "new_dsnochoice", 100000001, "One")));
        Case("a column of a prefix no publisher has", Plan([Contoso], Column("account", "qq_code", "String")));
        Case("archive tables without a source catalog", Plan([Contoso],
            new PlanComponent(PlanKind.Archive, "quote", Source: "quote", Target: "xrmva_quote", Rows: 1, Create: true)));

        AssertTwin("diff-solutions.txt", pin.Normalize(text.ToString()));
    }

    // ==== Archive_schema_is_todays ==================================================================================================

    private static SourceCatalogColumn C(string name, string type, string? label = null, params string[] targets) => new(name, type, targets, false, label);

    /// <summary>
    /// The source of the archive tables: <c>quote</c> with a column of every source type (texts of each format, memos, whole numbers of
    /// each format and with bounds past an <c>int</c>, a big integer, a decimal, a double and a money with precision and bounds, yes/no
    /// with and without labels, dates of each behaviour, a choice with an empty label and repeated values, state, status, a multi-select,
    /// a choice-less virtual column, lookups kept, to a later table, to tables the delta brings and fails to bring, kept as text, a
    /// customer lookup, an owner, an image and a unique identifier); <c>invoice</c> (organization-owned, a lookup to <c>quote</c>); the
    /// activity <c>letter</c>; <c>pricelist</c> (no text column).
    /// </summary>
    private static SourceCatalog ArchiveCatalog() => new(
    [
        new SourceCatalogTable("quote", "quoteid", 1084, "user", false,
        [
            C("quoteid", "Uniqueidentifier"), C("name", "String", "Offer name") with { MaxLength = 300 },
            C("emailaddress", "String", "Email") with { Format = "Email", MaxLength = 120 }, C("websiteurl", "String", "Website") with { Format = "Url" },
            C("telephone1", "String", "Phone") with { Format = "Phone", MaxLength = 50 }, C("tickersymbol", "String", "Ticker") with { Format = "TickerSymbol", MaxLength = 10 },
            C("summary", "String", "Summary") with { Format = "TextArea", MaxLength = 5000 }, C("versioncode", "String", "Version") with { Format = "VersionNumber" },
            C("shortcode", "String"), C("description", "Memo", "Notes") with { MaxLength = 2000 }, C("remarks", "Memo", "Remarks"),
            C("transcript", "Memo", "Transcript") with { MaxLength = 2_000_000 },
            C("quantity", "Integer", "Quantity") with { Format = "None", MinValue = 0, MaxValue = 100 }, C("duration", "Integer", "Duration") with { Format = "Duration" },
            C("timezone", "Integer", "Time zone") with { Format = "TimeZone" }, C("language", "Integer", "Language") with { Format = "Language" },
            C("locale", "Integer", "Locale") with { Format = "Locale" }, C("bignumber", "Integer", "Big number") with { MinValue = -1e12, MaxValue = 1e12 },
            C("sequence", "BigInt", "Sequence"), C("discount", "Decimal", "Discount") with { Precision = 2, MinValue = 0, MaxValue = 100 },
            C("ratio", "Double", "Ratio") with { Precision = 4, MinValue = -1, MaxValue = 1 },
            C("totalamount", "Money", "Total") with { Precision = 2, MinValue = 0, MaxValue = 1_000_000_000 }, C("totalamount_base", "Money", "Total (base)"),
            C("isapproved", "Boolean", "Approved"), C("islocked", "Boolean", "Locked"),
            C("effectivefrom", "DateTime", "Valid from") with { DateBehavior = "DateOnly", Format = "DateOnly" },
            C("closedon", "DateTime", "Closed on") with { DateBehavior = "TimeZoneIndependent" }, C("reviewedon", "DateTime", "Reviewed on") with { DateBehavior = "UserLocal" },
            C("shippedon", "DateTime", "Shipped on") with { Format = "DateOnly", DateBehavior = "UserLocal" }, C("notedon", "DateTime", "Noted on"),
            C("paymenttermscode", "Picklist", "Terms"), C("statecode", "State", "State"), C("statuscode", "Status", "Status reason"),
            C("tagcodes", "Virtual", "Tags"), C("computed", "Virtual", "Computed"),
            C("accountid", "Lookup", "Account", "account"), C("invoiceid", "Lookup", "Invoice", "invoice"),
            C("new_sdprojectid", "Lookup", "Project", "new_sdproject"), C("new_sdmissingid", "Lookup", "Missing", "new_sdmissing"),
            C("opportunityid", "Lookup", "Deal", "opportunity"), C("customerid", "Customer", "Customer", "account", "contact"),
            C("ownerid", "Owner", "Owner", "systemuser", "team"), C("createdon", "DateTime", "Created on"),
            C("entityimage", "Image", "Image"), C("externalid", "Uniqueidentifier", "External id"),
        ], "Offer"),
        new SourceCatalogTable("invoice", "invoiceid", 1090, "organization", false,
            [C("invoiceid", "Uniqueidentifier"), C("title", "String", "Title"), C("subtitle", "String", "Subtitle"), C("quoteid", "Lookup", "Offer", "quote")], "Bill"),
        new SourceCatalogTable("letter", "activityid", 4207, "user", true,
        [
            C("activityid", "Uniqueidentifier"), C("subject", "String", "Subject") with { MaxLength = 200 }, C("address", "String", "Address"),
            C("regardingobjectid", "Lookup", "Regarding", "account"), C("to", "PartyList", "To"), C("statecode", "State", "State"),
            C("statuscode", "Status", "Status reason"), C("activitytypecode", "EntityName"), C("scheduledend", "DateTime", "Due"),
        ], "Paper mail"),
        new SourceCatalogTable("pricelist", "pricelistid", 1022, "organization", false, [C("pricelistid", "Uniqueidentifier"), C("amount", "Money", "Amount")]),
    ],
    [
        new("quote", "statecode", 0, null, "Draft"), new("quote", "statecode", 1, null, "Active"), new("quote", "statecode", 2, null, "Won"),
        new("quote", "statuscode", 1, 0, "In progress"), new("quote", "statuscode", 3, 1, "Open"), new("quote", "statuscode", 4, 2, "Won"),
        new("quote", "paymenttermscode", 2, null, "Net 60"), new("quote", "paymenttermscode", 1, null, "Net 30"), new("quote", "paymenttermscode", 2, null, "Again"),
        new("quote", "paymenttermscode", 3, null, ""), new("quote", "isapproved", 0, null, "Rejected"), new("quote", "isapproved", 1, null, "Approved"),
        new("quote", "tagcodes", 1, null, "Red"), new("quote", "tagcodes", 2, null, "Green"),
        new("letter", "statecode", 0, null, "Open"), new("letter", "statecode", 1, null, "Done"),
        new("letter", "statuscode", 1, 0, "Open"), new("letter", "statuscode", 4, 1, "Posted"),
    ]);

    private const string ArchiveMap = """
        version: 1
        tables:
          - { source: quote, archive: true }
          - { source: invoice, archive: true }
          - { source: letter, archive: true }
          - { source: pricelist, archive: true }
        """;

    /// <summary>The second entry lists a column under the name of the table's primary name column: its build fails.</summary>
    private const string RollbackMap = """
        version: 1
        tables:
          - { source: pricelist, archive: true }
          - source: invoice
            archive: true
            columns: { subtitle: xrmva_title }
        """;

    private static readonly Guid QuoteRow = new("00000001-0000-4000-8000-000000000001"), InvoiceRow = new("00000002-0000-4000-8000-000000000002");
    private static readonly Guid LetterRow = new("00000003-0000-4000-8000-000000000003"), PriceRow = new("00000004-0000-4000-8000-000000000004");

    private string ArchivePackage(string name, JsonObject? delta = null) => Build(Root(name), p =>
    {
        if (delta is not null) p.File("schema/delta.json", Encoding.UTF8.GetBytes(delta.ToJsonString()));
        p.Security("businessunit", "businessunitid")
            .Candidate("quote", "quoteid", [Record(QuoteRow, ("name", new StringValue("Offer 1")))])
            .Candidate("invoice", "invoiceid", [Record(InvoiceRow, ("title", new StringValue("Bill 1")))])
            .Candidate("letter", "activityid", [Record(LetterRow, ("subject", new StringValue("Letter 1")))])
            .Candidate("pricelist", "pricelistid", [Record(PriceRow, ("amount", new MoneyValue(1m)))]);
    }, new PackageMapsPart([], ArchiveCatalog()));

    private static Dictionary<string, string> MapOption(string map) => new() { [MigrationMaps.OptionName] = MigrationMaps.ToOption([map]) };

    /// <summary>The delta of the archive package: the table <c>new_sdproject</c>, and <c>new_sdmissing</c>, which cannot be created.</summary>
    private static JsonObject ArchiveDelta() => new()
    {
        ["tables"] = new JsonArray(
            new JsonObject
            {
                ["table"] = "new_sdproject",
                ["metadata"] = new JsonObject
                {
                    ["LogicalName"] = "new_sdproject", ["SchemaName"] = "new_SdProject", ["EntitySetName"] = "new_sdprojects", ["PrimaryIdAttribute"] = "new_sdprojectid",
                    ["PrimaryNameAttribute"] = "new_name", ["DisplayName"] = Label("Project"), ["DisplayCollectionName"] = Label("Projects"), ["OwnershipType"] = "UserOwned",
                },
            },
            new JsonObject { ["table"] = "new_sdmissing" }),
    };

    /// <summary>
    /// (S.2h2b2, Decision 12(c)) <c>archive-schema.txt</c>: a package with archive maps (<see cref="ArchiveCatalog"/>, <see cref="ArchiveMap"/>) through the
    /// package check and the schema phase, which creates the archive tables before the delta and their lookups to the delta's tables
    /// after it: the phase's outcome, the ledger, the archive tables, their columns and relationships as model JSON, the publisher,
    /// solution, solution component, form and view rows. Then, on a database of its own, a build whose second table fails
    /// (<see cref="RollbackMap"/>): nothing of either table is left, the publisher and solution committed before them are.
    /// </summary>
    [Fact]
    public async Task Archive_schema_is_todays()
    {
        await using (var pin = await Pin.StartAsync(fx))
        {
            var package = ArchivePackage("archive", ArchiveDelta());
            var options = MapOption(ArchiveMap);
            await pin.RunQuietAsync(package, options, new VerifyPackagePhase());
            await pin.PhaseAsync(package, options, new SchemaPhase());
            await pin.ArchiveAsync(["xrmva_quote", "xrmva_invoice", "xrmva_letter", "xrmva_pricelist"]);
            pin.Line("=== the schema phase again (a resume) ===");
            await pin.PhaseAsync(package, options, new SchemaPhase());
            pin.Line(pin.Store.GetAllTables().Count(t => t.LogicalName!.StartsWith("xrmva_", StringComparison.Ordinal)).ToString(CultureInfo.InvariantCulture) + " archive tables");
            AssertTwin("archive-schema.txt", pin.Normalized() + await RollbackAsync());
        }
    }

    private async Task<string> RollbackAsync()
    {
        await using var pin = await Pin.StartAsync(fx);
        pin.Line("##### a build whose second table fails #####");
        await pin.PhaseAsync(ArchivePackage("rollback"), MapOption(RollbackMap), new SchemaPhase());
        await pin.ArchiveAsync(["xrmva_pricelist", "xrmva_invoice"]);
        return pin.Normalized();
    }

    // ==== Delta_is_todays ===========================================================================================================

    private static readonly JsonObject Relationship = OneToManyItem("new_account_new_sdone", "account", "accountid", "new_sdone", "new_accountid");

    /// <summary>
    /// The delta of the first package: the tables <c>new_sdone</c> (its primary name among the columns) and <c>new_sdtwo</c> (not), one
    /// without metadata and <c>account</c> (exists); a column of every type the converter names on <c>new_sdone</c>, a lookup with its
    /// relationship and one without, a column that exists, one item of each failure kind; two N:N (one whose metadata is 1:N); option
    /// values of a local choice, of a global choice and of a local choice named by its option set, one that exists; a status value.
    /// </summary>
    private static JsonObject FirstDelta() => new()
    {
        ["tables"] = new JsonArray(
            new JsonObject
            {
                ["table"] = "new_sdone",
                ["metadata"] = new JsonObject
                {
                    ["@odata.context"] = "x", ["MetadataId"] = "00000000-0000-4000-8000-000000000201", ["LogicalName"] = "new_sdone", ["SchemaName"] = "new_SdOne",
                    ["EntitySetName"] = "new_sdones", ["PrimaryIdAttribute"] = "new_sdoneid", ["PrimaryNameAttribute"] = "new_name",
                    ["DisplayName"] = Labels(("One", 1033), ("Uno", 1040)), ["DisplayCollectionName"] = Label("Ones"), ["OwnershipType"] = "UserOwned",
                    ["IsActivity"] = false, ["TableType"] = "Standard", ["HasNotes"] = true, ["HasActivities"] = true,
                    ["IsValidForQueue"] = new JsonObject { ["Value"] = true, ["CanBeChanged"] = true, ["ManagedPropertyLogicalName"] = "canmodifyqueuesettings" },
                },
            },
            new JsonObject
            {
                ["table"] = "new_sdtwo",
                ["metadata"] = new JsonObject
                {
                    ["LogicalName"] = "new_sdtwo", ["SchemaName"] = "new_SdTwo", ["EntitySetName"] = "new_sdtwos", ["PrimaryIdAttribute"] = "new_sdtwoid",
                    ["PrimaryNameAttribute"] = "new_title", ["DisplayName"] = Label("Two"), ["OwnershipType"] = "OrganizationOwned", ["HasNotes"] = false,
                },
            },
            new JsonObject { ["table"] = "new_sdnometa" },
            new JsonObject
            {
                ["table"] = "account",
                ["metadata"] = new JsonObject { ["LogicalName"] = "account", ["SchemaName"] = "Account", ["PrimaryNameAttribute"] = "name", ["OwnershipType"] = "UserOwned" },
            }),
        ["columns"] = new JsonArray(
            ColumnItem("new_sdone", "new_name", "String", Typed("StringAttributeMetadata", new()
                { ["MaxLength"] = 200, ["RequiredLevel"] = new JsonObject { ["Value"] = "ApplicationRequired" } })),
            ColumnItem("new_sdone", "new_text", "String", Typed("StringAttributeMetadata", new() { ["MaxLength"] = 120, ["Format"] = "Email" })),
            ColumnItem("new_sdone", "new_memo", "Memo", new JsonObject { ["MaxLength"] = 4000 }),
            ColumnItem("new_sdone", "new_count", "Integer", Typed("IntegerAttributeMetadata", new() { ["MinValue"] = 0, ["MaxValue"] = 100 })),
            ColumnItem("new_sdone", "new_big", "BigInt", Typed("BigIntAttributeMetadata")),
            ColumnItem("new_sdone", "new_amount", "Decimal", Typed("DecimalAttributeMetadata", new() { ["Precision"] = 2, ["MinValue"] = 0, ["MaxValue"] = 1000 })),
            ColumnItem("new_sdone", "new_ratio", "Double", Typed("DoubleAttributeMetadata", new() { ["Precision"] = 3 })),
            ColumnItem("new_sdone", "new_price", "Money", Typed("MoneyAttributeMetadata", new() { ["Precision"] = 2, ["PrecisionSource"] = 0 })),
            ColumnItem("new_sdone", "new_flag", "Boolean", Typed("BooleanAttributeMetadata", new()
            {
                ["OptionSet"] = new JsonObject
                {
                    ["IsGlobal"] = false, ["OptionSetType"] = "Boolean",
                    ["TrueOption"] = new JsonObject { ["Value"] = 1, ["Label"] = Label("Yes") }, ["FalseOption"] = new JsonObject { ["Value"] = 0, ["Label"] = Label("No") },
                },
            })),
            ColumnItem("new_sdone", "new_due", "DateTime", Typed("DateTimeAttributeMetadata", new()
                { ["Format"] = "DateOnly", ["DateTimeBehavior"] = new JsonObject { ["Value"] = "DateOnly" } })),
            ColumnItem("new_sdone", "new_kind", "Picklist", new JsonObject { ["OptionSet"] = OptionSet(Option(100000000, "Low"), Option(100000001, "High")) }),
            ColumnItem("new_sdone", "new_tags", "MultiSelectPicklist", Typed("MultiSelectPicklistAttributeMetadata", new()
                { ["OptionSet"] = OptionSet(Option(1, "Red"), Option(2, "Green")) })),
            ColumnItem("new_sdone", "new_accountid", "Lookup", Typed("LookupAttributeMetadata", new() { ["Targets"] = new JsonArray("account") }), Relationship),
            ColumnItem("new_sdone", "new_customerid", "Customer", Typed("LookupAttributeMetadata", new() { ["Targets"] = new JsonArray("account", "contact") })),
            ColumnItem("new_sdone", "new_status", "Status", Typed("StatusAttributeMetadata", new()
            {
                ["OptionSet"] = new JsonObject { ["IsGlobal"] = false, ["OptionSetType"] = "Status", ["Options"] = new JsonArray(Typed("StatusOptionMetadata", Option(1, "Active", 0))) },
            })),
            ColumnItem("new_sdone", "new_state", "State", Typed("StateAttributeMetadata", new()
            {
                ["OptionSet"] = new JsonObject
                {
                    ["IsGlobal"] = false, ["OptionSetType"] = "State",
                    ["Options"] = new JsonArray(Typed("StateOptionMetadata", new() { ["Value"] = 0, ["Label"] = Label("Active"), ["DefaultStatus"] = 1 })),
                },
            })),
            ColumnItem("new_sdone", "new_extid", "Uniqueidentifier", Typed("UniqueIdentifierAttributeMetadata")),
            ColumnItem("new_sdone", "new_contactid", "Lookup", Typed("LookupAttributeMetadata", new() { ["Targets"] = new JsonArray("contact") })),
            ColumnItem("account", "name", "String", Typed("StringAttributeMetadata", new() { ["MaxLength"] = 160 })),
            // One item of each failure kind.
            ColumnItem("account", "new_sdbadlength", "String", new JsonObject { ["MaxLength"] = "not a number" }),
            ColumnItem("account", "new_sdbadlevel", "String", new JsonObject { ["RequiredLevel"] = "None" }),
            ColumnItem("account", "new_sdbadformat", "String", new JsonObject { ["Format"] = "Bogus" }),
            ColumnItem("account", "new_sdbadtype", "String", Typed("NoSuchAttributeMetadata")),
            ColumnItem("new_sdone", "new_sdcastid", "Lookup", Typed("StringAttributeMetadata", new() { ["MaxLength"] = 100 }),
                OneToManyItem("new_account_new_sdone_cast", "account", "accountid", "new_sdone", "new_sdcastid")),
            ColumnItem("new_sdone", "new_sdkindid", "Lookup", Typed("LookupAttributeMetadata", new() { ["Targets"] = new JsonArray("account") }),
                ManyToManyMetadata("new_sdone_kind", "new_sdone", "account").Let(o => o["@odata.type"] = "#Microsoft.Dynamics.CRM.ManyToManyRelationshipMetadata")),
            ColumnItem("account", "sdnoprefix", "String", Typed("StringAttributeMetadata", new() { ["MaxLength"] = 100 })),
            ColumnItem("new_sdmissingtable", "new_code", "String", Typed("StringAttributeMetadata", new() { ["MaxLength"] = 100 }))),
        ["relationships"] = new JsonArray(
            new JsonObject { ["schemaName"] = "new_sdone_contact", ["metadata"] = ManyToManyMetadata("new_sdone_contact", "new_sdone", "contact") },
            new JsonObject
            {
                ["schemaName"] = "new_sdone_cast",
                ["metadata"] = OneToManyItem("new_sdone_cast", "account", "accountid", "new_sdone", "new_x").Let(o => o["@odata.type"] = "#Microsoft.Dynamics.CRM.OneToManyRelationshipMetadata"),
            }),
        ["optionValues"] = new JsonArray(
            new JsonObject { ["table"] = "new_sdone", ["column"] = "new_kind", ["value"] = 100000007, ["metadata"] = Option(100000007, "Urgent") },
            new JsonObject { ["table"] = "new_sdone", ["column"] = "new_kind", ["value"] = 100000000, ["metadata"] = Option(100000000, "Low") },
            new JsonObject { ["optionSet"] = "new_sdlevels", ["value"] = 100000005, ["metadata"] = Option(100000005, "Five") },
            new JsonObject { ["table"] = "new_sdone", ["column"] = "new_kind", ["optionSet"] = "new_sdone_new_kind", ["value"] = 100000008 }),
        ["statusValues"] = new JsonArray(new JsonObject
        {
            ["table"] = "new_sdone", ["column"] = "statuscode", ["value"] = 100000001, ["state"] = 0, ["metadata"] = Option(100000001, "Waiting", 0),
        }),
    };

    private static readonly JsonArray FirstUnsupported = [new JsonObject { ["kind"] = "column", ["name"] = "account.new_sdtotal", ["reason"] = "rollup column outside the exported solutions" }];

    private const string LeadMap = """
        version: 1
        tables:
          - source: lead
            target: xv_lead
            columns: { subject: xv_name, new_listed: xv_source }
          - source: xs_rival
            target: xv_rival
          - source: xs_deal
            target: xv_dealclose
            customColumns: drop
          - source: xs_ghost
            target: xv_ghost
        relationships:
          - { source: leadcompetitors, target: xv_lead_xv_rival }
        """;

    private static readonly SourceCatalog LeadCatalog = new(
    [
        new SourceCatalogTable("lead", "leadid", 4, "user", false,
        [
            new("subject", "String", [], false), new("new_rating", "Picklist", [], true), new("new_grade", "Picklist", [], true),
            new("new_listed", "String", [], true), new("new_rivalid", "Lookup", ["xs_rival"], true),
        ]),
        new SourceCatalogTable("xs_rival", "xs_rivalid", 10002, "organization", false, [new("xs_name", "String", [], true)]),
        new SourceCatalogTable("xs_deal", "activityid", 10003, "user", true, [new("new_score", "Integer", [], true)]),
        new SourceCatalogTable("xs_ghost", "xs_ghostid", 10004, "user", false, [new("xs_name", "String", [], true)]),
    ], []);

    /// <summary>
    /// The delta of the mapped package: columns of <c>lead</c> (mapped to <c>xv_lead</c>) carried, listed, a choice carried onto the
    /// target's own choice; a lookup to a mapped table and one from <c>account</c> to a mapped table; a column of a table that drops its
    /// custom columns; an N:N with a mapped end and one the map names; option values of a mapped table, one of them on a carried column;
    /// a status value of a mapped table.
    /// </summary>
    private static JsonObject MappedDelta() => new()
    {
        ["tables"] = new JsonArray(new JsonObject { ["table"] = "lead", ["metadata"] = new JsonObject { ["LogicalName"] = "lead", ["SchemaName"] = "Lead" } }),
        ["columns"] = new JsonArray(
            ColumnItem("lead", "new_rating", "Picklist", new JsonObject
                { ["EntityLogicalName"] = "lead", ["OptionSet"] = OptionSet(Option(100000000, "Cold"), Option(100000001, "Hot")) }),
            ColumnItem("lead", "new_grade", "Picklist", new JsonObject
                { ["EntityLogicalName"] = "lead", ["OptionSet"] = OptionSet(Option(100000000, "Low"), Option(100000001, "High"), Option(100000002, "Top")) }),
            ColumnItem("lead", "new_listed", "String", Typed("StringAttributeMetadata", new() { ["MaxLength"] = 100 })),
            ColumnItem("lead", "new_rivalid", "Lookup", Typed("LookupAttributeMetadata", new() { ["EntityLogicalName"] = "lead", ["Targets"] = new JsonArray("xs_rival") }),
                OneToManyItem("new_xs_rival_lead_rivalid", "xs_rival", "xs_rivalid", "lead", "new_rivalid")),
            ColumnItem("account", "new_sdleadid", "Lookup", Typed("LookupAttributeMetadata", new() { ["Targets"] = new JsonArray("lead") }),
                OneToManyItem("new_lead_account_sdleadid", "lead", "leadid", "account", "new_sdleadid")),
            ColumnItem("xs_deal", "new_score", "Integer", Typed("IntegerAttributeMetadata")),
            ColumnItem("account", "new_sdghostid", "Lookup", Typed("LookupAttributeMetadata", new() { ["Targets"] = new JsonArray("xs_ghost") }),
                OneToManyItem("new_xs_ghost_account", "xs_ghost", "xs_ghostid", "account", "new_sdghostid"))),
        ["relationships"] = new JsonArray(
            new JsonObject { ["schemaName"] = "new_sdlead_contact", ["metadata"] = ManyToManyMetadata("new_sdlead_contact", "lead", "contact") },
            new JsonObject { ["schemaName"] = "leadcompetitors", ["metadata"] = ManyToManyMetadata("leadcompetitors", "lead", "xs_rival") }),
        ["optionValues"] = new JsonArray(
            new JsonObject { ["table"] = "lead", ["column"] = "leadsourcecode", ["value"] = 100000005, ["metadata"] = Option(100000005, "Fair") },
            new JsonObject { ["table"] = "lead", ["column"] = "new_rating", ["value"] = 100000009, ["metadata"] = Option(100000009, "Frozen") }),
        ["statusValues"] = new JsonArray(new JsonObject
            { ["table"] = "lead", ["column"] = "statuscode", ["value"] = 100000002, ["state"] = 2, ["metadata"] = Option(100000002, "Canceled", 2) }),
    };

    private static readonly JsonArray MappedUnsupported = [new JsonObject { ["kind"] = "column", ["name"] = "lead.new_total", ["reason"] = "rollup column of a mapped table" }];

    private string DeltaPackage(string name, JsonObject delta, JsonArray unsupported, string? map = null, SourceCatalog? catalog = null) => Build(Root(name), p => p
        .File("schema/delta.json", Encoding.UTF8.GetBytes(delta.ToJsonString()))
        .File("schema/unsupported.json", Encoding.UTF8.GetBytes(unsupported.ToJsonString())),
        map is null ? null : new PackageMapsPart([("sales", map)], catalog!));

    /// <summary>
    /// (S.2h2b2, Decision 12(d)) <c>delta.txt</c>: an organization with the map target solution (<see cref="MappingTargetSolution"/>), the choice
    /// <c>xv_lead.new_grade</c> (one option) and the global choice <c>new_sdlevels</c>; the first package
    /// (<see cref="FirstDelta"/>) through the schema phase, its created metadata and ledger; the same package again (a resume); the
    /// mapped package (<see cref="MappedDelta"/>, <see cref="LeadMap"/>); then three runs with <c>strict</c>: with an unsupported item,
    /// with an item that fails after one that is created, with a status value.
    /// </summary>
    [Fact]
    public async Task Delta_is_todays()
    {
        await using var pin = await Pin.StartAsync(fx);
        var admin = pin.Admin;
        await admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = MappingTargetSolution.Build(), ImportJobId = Guid.NewGuid() });
        await admin.ExecuteAsync(new CreateAttributeRequest
        {
            EntityName = MappingTargetSolution.Lead,
            Attribute = new PicklistAttributeMetadata
            {
                LogicalName = "new_grade", SchemaName = "new_grade", DisplayName = TestHelpers.Label("Grade"),
                RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                OptionSet = new OptionSetMetadata
                    { IsGlobal = false, OptionSetType = OptionSetType.Picklist, Options = { new OptionMetadata(TestHelpers.Label("Low"), 100000000) } },
            },
        });
        await admin.ExecuteAsync(new CreateOptionSetRequest
        {
            OptionSet = new OptionSetMetadata
            {
                Name = "new_sdlevels", IsGlobal = true, OptionSetType = OptionSetType.Picklist, DisplayName = TestHelpers.Label("Levels"),
                Options = { new OptionMetadata(TestHelpers.Label("One"), 100000000) },
            },
        });

        var first = DeltaPackage("first", FirstDelta(), FirstUnsupported);
        await pin.PhaseAsync(first, null, new SchemaPhase());
        await pin.DeltaMetadataAsync(
            tables: ["new_sdone", "new_sdtwo", "new_sdnometa", "new_sdmissingtable"],
            columns: [
                ("new_sdone", "new_name"), ("new_sdone", "new_text"), ("new_sdone", "new_memo"), ("new_sdone", "new_count"), ("new_sdone", "new_big"),
                ("new_sdone", "new_amount"), ("new_sdone", "new_ratio"), ("new_sdone", "new_price"), ("new_sdone", "new_flag"), ("new_sdone", "new_due"),
                ("new_sdone", "new_kind"), ("new_sdone", "new_tags"), ("new_sdone", "new_accountid"), ("new_sdone", "new_customerid"),
                ("new_sdone", "new_status"), ("new_sdone", "new_state"), ("new_sdone", "new_extid"), ("new_sdone", "new_contactid"),
                ("new_sdone", "new_sdcastid"), ("new_sdone", "new_sdkindid"), ("new_sdtwo", "new_title"), ("account", "name"),
                ("account", "new_sdbadlength"), ("account", "new_sdbadlevel"), ("account", "new_sdbadformat"), ("account", "new_sdbadtype"),
                ("account", "sdnoprefix"), ("new_sdmissingtable", "new_code"),
            ],
            relationships: ["new_account_new_sdone", "new_account_new_sdone_cast", "new_sdone_kind", "new_sdone_contact", "new_sdone_cast"],
            choiceSets: ["new_sdlevels", "new_sdone_new_kind"]);

        pin.Line("##### the first package again (a resume) #####");
        await pin.PhaseAsync(first, null, new SchemaPhase());

        pin.Line("##### the mapped package #####");
        var mapped = DeltaPackage("mapped", MappedDelta(), MappedUnsupported, LeadMap, LeadCatalog);
        await pin.PhaseAsync(mapped, null, new SchemaPhase());
        await pin.DeltaMetadataAsync(
            tables: ["lead", "xs_rival", "xs_deal"],
            columns: [
                (MappingTargetSolution.Lead, "new_rating"), (MappingTargetSolution.Lead, "new_grade"), (MappingTargetSolution.Lead, "new_listed"),
                (MappingTargetSolution.Lead, "xv_source"), (MappingTargetSolution.Lead, "new_rivalid"), ("account", "new_sdleadid"),
                (MappingTargetSolution.DealClose, "new_score"), (MappingTargetSolution.Lead, "leadsourcecode"), ("account", "new_sdghostid"),
            ],
            relationships: ["new_xs_rival_lead_rivalid", "new_lead_account_sdleadid", "new_xs_ghost_account", "new_sdlead_contact", "leadcompetitors", MappingTargetSolution.LeadRival],
            choiceSets: []);

        pin.Line("##### the mapped package again (a resume) #####");
        await pin.PhaseAsync(mapped, null, new SchemaPhase());

        var strict = new Dictionary<string, string> { ["strict"] = "true" };
        pin.Line("##### strict, with an unsupported item #####");
        await pin.OtherRunAsync(DeltaPackage("strict1", new JsonObject { ["tables"] = new JsonArray(new JsonObject
        {
            ["table"] = "new_sdthree", ["metadata"] = new JsonObject { ["LogicalName"] = "new_sdthree", ["SchemaName"] = "new_SdThree", ["PrimaryNameAttribute"] = "new_name" },
        }) }, FirstUnsupported), strict);
        await pin.DeltaMetadataAsync(tables: ["new_sdthree"], columns: [], relationships: [], choiceSets: []);

        pin.Line("##### strict, with an item that fails after one that is created #####");
        await pin.OtherRunAsync(DeltaPackage("strict2", new JsonObject
        {
            ["tables"] = new JsonArray(new JsonObject
            {
                ["table"] = "new_sdfour",
                ["metadata"] = new JsonObject
                {
                    ["LogicalName"] = "new_sdfour", ["SchemaName"] = "new_SdFour", ["EntitySetName"] = "new_sdfours", ["PrimaryIdAttribute"] = "new_sdfourid",
                    ["PrimaryNameAttribute"] = "new_name", ["DisplayName"] = Label("Four"), ["OwnershipType"] = "UserOwned",
                },
            }),
            ["columns"] = new JsonArray(ColumnItem("new_sdfour", "new_bad", "String", new JsonObject { ["MaxLength"] = "not a number" }),
                ColumnItem("new_sdfour", "new_after", "String", Typed("StringAttributeMetadata", new() { ["MaxLength"] = 10 }))),
            ["relationships"] = new JsonArray(new JsonObject { ["schemaName"] = "new_sdfour_contact", ["metadata"] = ManyToManyMetadata("new_sdfour_contact", "new_sdfour", "contact") }),
        }, []), strict);
        await pin.DeltaMetadataAsync(tables: ["new_sdfour"], columns: [("new_sdfour", "new_bad"), ("new_sdfour", "new_after")],
            relationships: ["new_sdfour_contact"], choiceSets: []);

        pin.Line("##### strict, with a status value #####");
        await pin.OtherRunAsync(DeltaPackage("strict3", new JsonObject
        {
            ["statusValues"] = new JsonArray(new JsonObject { ["table"] = "account", ["column"] = "statuscode", ["value"] = 100000003, ["state"] = 1 }),
        }, []), strict);

        AssertTwin("delta.txt", pin.Normalized());
    }

    // ==== Schema_names_no_sdk_type ==================================================================================================

    /// <summary>The types of the schema half of the import that are on the model (S.2h2b2, Decisions 2 to 5 and 7).</summary>
    private static readonly Type[] ModelSchemaTypes =
    [
        typeof(DiffSolutionBuilder), typeof(DiffSolution), typeof(DiffSolutionException), typeof(ArchiveSchemaRequests), typeof(ArchiveDiff),
        typeof(ArchiveSchema), typeof(SourceMetadataConverter), typeof(SchemaDeltaApplier), typeof(MigrationPreconditions),
    ];

    /// <summary>The source files of the schema half of the import that are on the model, under <c>src/Xrmd.Admin/Migration</c> (S.2h2b2, Decisions 4, 5 and 7).</summary>
    private static readonly string[] ModelSchemaFiles =
        [Path.Combine("Mapping", "ArchiveSchema.cs"), Path.Combine("Import", "SchemaDeltaApplier.cs"), "MigrationPreconditions.cs"];

    // The SDK boundary of the core, by name.
    private static readonly Regex CoreSdkBoundaryName = new(@"\bCoreSdkBoundary\b", RegexOptions.CultureInvariant);

    /// <summary>The members of <see cref="SourceMetadataConverter"/> that are on the model, by name (S.2h2b2, Decision 2).</summary>
    private static readonly string[] ModelConverterMembers = ["Column", "Table", "OneToManyOf", "ManyToManyOf", "LabelOf"];

    /// <summary>
    /// The schema half of the import on the model: the members of each type of <see cref="ModelSchemaTypes"/> and of its nested types
    /// (compiler-generated ones, closures and state machines included; base types, interfaces, fields, properties, constructor
    /// parameters, method returns and parameters, generic arguments included) name no type of an SDK namespace, and neither do the
    /// members of <see cref="SourceMetadataConverter"/> named in <see cref="ModelConverterMembers"/>, each of which exists. Each file of
    /// <see cref="ModelSchemaFiles"/> uses no SDK namespace, no <c>Xrmd.Metadata.Sdk</c> and no <c>CoreSdkBoundary</c>, outside comments
    /// and string literals (the rule of <c>SdkUsageTests</c>), and no source file under <c>src/Xrmd.Admin/Migration</c> uses an SDK
    /// namespace or <c>Xrmd.Metadata.Sdk</c> (S.2h2b2, Decision 10).
    /// </summary>
    [Fact]
    public void Schema_names_no_sdk_type()
    {
        var found = ModelSchemaTypes.SelectMany(SdkTypesNamedBy).ToList();
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var converter = typeof(SourceMetadataConverter).GetMethods(all);
        foreach (var name in ModelConverterMembers)
        {
            var members = converter.Where(m => m.Name == name).ToList();
            if (members.Count == 0) found.Add($"SourceMetadataConverter.{name}: missing");
            foreach (var member in members)
            {
                if (IsSdk(member.ReturnType)) found.Add($"SourceMetadataConverter.{name}: {member.ReturnType}");
                found.AddRange(member.GetParameters().Where(p => IsSdk(p.ParameterType)).Select(p => $"SourceMetadataConverter.{name}({p.Name}): {p.ParameterType}"));
            }
        }
        var root = Path.Combine(CoreDump.RepositoryRoot(), "src", "Xrmd.Admin", "Migration");
        foreach (var file in ModelSchemaFiles)
        {
            var code = MigrationImportTwinTests.WithoutComments(File.ReadAllText(Path.Combine(root, file)));
            if (MigrationImportTwinTests.SdkUsing.IsMatch(code) || MigrationImportTwinTests.SdkQualifiedName.IsMatch(code)) found.Add($"{file}: uses an SDK namespace");
            if (MigrationImportTwinTests.MetadataSdk.IsMatch(code)) found.Add($"{file}: uses Xrmd.Metadata.Sdk");
            if (CoreSdkBoundaryName.IsMatch(code)) found.Add($"{file}: uses CoreSdkBoundary");
        }
        foreach (var file in Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var code = MigrationImportTwinTests.WithoutComments(File.ReadAllText(file));
            if (MigrationImportTwinTests.SdkUsing.IsMatch(code) || MigrationImportTwinTests.SdkQualifiedName.IsMatch(code) || MigrationImportTwinTests.MetadataSdk.IsMatch(code))
                found.Add($"{Path.GetRelativePath(root, file)}: counted");
        }
        Assert.Empty(found);
    }

    /// <summary>The members of <paramref name="type"/> and of its nested types (compiler-generated included) that name an SDK type.</summary>
    private static List<string> SdkTypesNamedBy(Type type)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var types = new List<(string Member, Type Type)>();
        void Read(Type t)
        {
            var name = t.Name;
            if (t.BaseType is { } baseType) types.Add(($"{name}: base", baseType));
            types.AddRange(t.GetInterfaces().Select(i => ($"{name}: interface", i)));
            types.AddRange(t.GetFields(all).Select(f => ($"{name}.{f.Name}", f.FieldType)));
            types.AddRange(t.GetProperties(all).Select(p => ($"{name}.{p.Name}", p.PropertyType)));
            types.AddRange(t.GetConstructors(all).SelectMany(c => c.GetParameters().Select(p => ($"{name}({p.Name})", p.ParameterType))));
            foreach (var method in t.GetMethods(all))
            {
                types.Add(($"{name}.{method.Name}", method.ReturnType));
                types.AddRange(method.GetParameters().Select(p => ($"{name}.{method.Name}({p.Name})", p.ParameterType)));
                if (method.IsGenericMethodDefinition)
                    types.AddRange(method.GetGenericArguments().SelectMany(g => g.GetGenericParameterConstraints()).Select(c => ($"{name}.{method.Name}<>", c)));
            }
            foreach (var nested in t.GetNestedTypes(all)) Read(nested);
        }
        Read(type);
        return [.. types.Where(t => IsSdk(t.Type)).Select(t => $"{t.Member}: {t.Type}")];
    }

    private static bool IsSdk(Type t) =>
        (t.Namespace is { } ns && (ns.StartsWith("Microsoft.Xrm.Sdk", StringComparison.Ordinal) || ns.StartsWith("Microsoft.Crm.Sdk", StringComparison.Ordinal)))
        || (t.HasElementType && IsSdk(t.GetElementType()!))
        || (t.IsGenericType && !t.IsGenericTypeDefinition && t.GetGenericArguments().Any(IsSdk));

    // ==== the pin ===================================================================================================================

    private static void AssertTwin(string name, string text) => CoreDump.AssertGolden(name, text, TwinDirectory);

    /// <summary>
    /// A harness on a database of its own and the file a test writes: the phases' outcomes, the ledger rows they add, the metadata and
    /// rows they create, normalised.
    /// </summary>
    private sealed class Pin : IAsyncDisposable
    {
        private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        private static readonly Regex DatePattern = new("([0-9]{4})-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(\\.[0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})?");
        private static readonly Regex CustomObjectTypeCode = new("(\"ObjectTypeCode\":|object=\\\"|objecttypecode )[0-9]{5,}");
        private static readonly Regex BuildVersion = new(@"(?<=\b1\.)\d{8}\.\d{4}(?=\.0\b)");
        private static readonly Regex BuildFile = new(@"(?<=_1_)\d{8}_\d{4}(?=_0\.zip)");

        private readonly StringBuilder _file = new();
        private readonly List<(Guid Id, string Name)> _names = [];
        private readonly HashSet<string> _chunks = new(StringComparer.Ordinal);
        private readonly List<MigrationPhaseHarness> _others = [];
        private int _issues;

        private Pin(MigrationPhaseHarness h, XrmdFixture fx)
        {
            H = h;
            Fx = fx;
        }

        public MigrationPhaseHarness H { get; }

        public XrmdFixture Fx { get; }

        public IServiceProvider Services => H.App.Services;

        public IMetadataStore Store => Services.GetRequiredService<IMetadataStore>();

        public OrganizationService Admin => TestServices.NewOrganizationService(Services, Fx.AdminObjectId);

        /// <summary>The run the ledger is read from: the harness's, or the last one of <see cref="OtherRunAsync"/>.</summary>
        private MigrationPhaseHarness Run => _others.Count > 0 ? _others[^1] : H;

        public static async Task<Pin> StartAsync(XrmdFixture fx)
        {
            var pin = new Pin(MigrationPhaseHarness.Start(fx), fx);
            pin._names.Add((await pin.H.AdminIdAsync(), "{admin}"));
            pin._names.Add((pin.H.RunId, "{run}"));
            return pin;
        }

        public ValueTask DisposeAsync() => H.DisposeAsync();

        public void Line(string text) => _file.Append(text).Append('\n');

        // ---- phases -----------------------------------------------------------------------------------------------------------------

        /// <summary>Runs <paramref name="phases"/> and writes nothing of them (their ledger rows are skipped).</summary>
        public async Task RunQuietAsync(string package, IReadOnlyDictionary<string, string>? options, params IMigrationPhase[] phases)
        {
            await H.RunAsync(package, options, phases);
            await LedgerAsync(write: false);
        }

        /// <summary>Runs <paramref name="phase"/> on the current run and writes its outcome and the ledger rows it adds.</summary>
        public async Task PhaseAsync(string package, IReadOnlyDictionary<string, string>? options, IMigrationPhase phase)
        {
            Line($"=== phase {phase.Order} {phase.Name} ===");
            await OutcomeAsync(() => Run.RunAsync(package, options, phase));
            await LedgerAsync(write: true);
        }

        /// <summary>Runs the schema phase as a run of its own on the same organization and writes its outcome and ledger rows.</summary>
        public async Task OtherRunAsync(string package, IReadOnlyDictionary<string, string>? options)
        {
            // The run before is closed, as an administrator closes a run before starting another one.
            await TestSql.ExecAsync(H.ConnectionString, "UPDATE meta.migration_run SET state = @state WHERE runid = @run",
                ("@state", MigrationRunStates.Finalized), ("@run", Run.RunId));
            var other = new MigrationPhaseHarness(H.App, Fx);
            _others.Add(other);
            _names.Add((other.RunId, "{run" + (_others.Count + 1).ToString(CultureInfo.InvariantCulture) + "}"));
            _issues = 0;
            _chunks.Clear();
            await PhaseAsync(package, options, new SchemaPhase());
        }

        private async Task OutcomeAsync(Func<Task> run)
        {
            try
            {
                await run();
                Line("completed");
            }
            catch (System.Data.Common.DbException)
            {
                // The database's own exception type and text differ between SQL Server and PostgreSQL.
                Line("throws a database error (DbException)");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Line("throws " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        // ---- the ledger -------------------------------------------------------------------------------------------------------------

        /// <summary>The issues recorded since the last call, in their order, and the new chunk marks, by entry.</summary>
        private async Task LedgerAsync(bool write)
        {
            var issues = await Run.IssuesAsync();
            var chunks = new List<string>();
            foreach (var row in await TestSql.RowsAsync(H.ConnectionString, "SELECT entry, phase, rows, failedrows FROM meta.migration_chunk WHERE runid = @run",
                ("@run", Run.RunId)))
                if (_chunks.Add((string)row[0]!))
                    chunks.Add($"  chunk {row[0]} phase {Int(row[1])} rows {Int(row[2])} failed {Int(row[3])}");
            if (write)
            {
                var added = issues.Skip(_issues).ToList();
                Line("issues:" + (added.Count == 0 ? " none" : ""));
                foreach (var i in added)
                    Line($"  [{i.Phase}] {i.Severity} {i.Code} {i.Table ?? "null"} {i.RecordId?.ToString("D") ?? "null"} {i.Column ?? "null"}: {i.Message.Replace("\n", "\\n", StringComparison.Ordinal)}");
                Sorted("chunks:", chunks);
            }
            _issues = issues.Count;
        }

        private void Sorted(string title, List<string> lines)
        {
            Line(title + (lines.Count == 0 ? " none" : ""));
            foreach (var line in lines.Select(Normalize).Order(StringComparer.Ordinal)) Line(line);
        }

        // ---- metadata ---------------------------------------------------------------------------------------------------------------

        /// <summary>A table as its model JSON without its columns and relationships (written on their own) and without its privileges, or none.</summary>
        public void TableJson(string table)
        {
            var t = Store.GetTable(table);
            if (t is null)
            {
                Line($"table {table}: none");
                return;
            }
            var json = JsonNode.Parse(JsonSerializer.Serialize(t, Defs.MetadataJson.Options))!.AsObject();
            foreach (var key in new[] { "Attributes", "ManyToManyRelationships", "ManyToOneRelationships", "OneToManyRelationships", "Privileges" }) json.Remove(key);
            Line($"table {table}: {t.GetType().Name} {json.ToJsonString()}");
        }

        public void ColumnJson(string table, string column)
        {
            var c = Store.GetTable(table)?.Attributes?.FirstOrDefault(a => a.LogicalName == column);
            Line(c is null ? $"column {table}.{column}: none"
                : $"column {table}.{column}: {c.GetType().Name} {JsonSerializer.Serialize(c, typeof(Defs.ColumnDefinition), Defs.MetadataJson.Options)}");
        }

        public void RelationshipJson(string name)
        {
            var r = Store.GetRelationshipDefinition(name);
            Line(r is null ? $"relationship {name}: none"
                : $"relationship {name}: {r.GetType().Name} {JsonSerializer.Serialize(r, typeof(Defs.RelationshipDefinition), Defs.MetadataJson.Options)}");
        }

        public void ChoiceSetJson(string name)
        {
            var c = Store.GetChoiceSet(name);
            Line(c is null ? $"choice {name}: none"
                : $"choice {name}: {c.GetType().Name} {JsonSerializer.Serialize(c, typeof(Defs.ChoiceSetBase), Defs.MetadataJson.Options)}");
        }

        /// <summary>The metadata a delta run created, or the proof that it did not.</summary>
        public Task DeltaMetadataAsync(string[] tables, (string Table, string Column)[] columns, string[] relationships, string[] choiceSets)
        {
            Line("metadata:");
            foreach (var t in tables) TableJson(t);
            foreach (var (t, c) in columns) ColumnJson(t, c);
            foreach (var r in relationships) RelationshipJson(r);
            foreach (var c in choiceSets) ChoiceSetJson(c);
            return Task.CompletedTask;
        }

        /// <summary>
        /// The archive tables of <paramref name="tables"/> (each as its model JSON, then its <c>xrmva_</c> columns and its primary name
        /// column, then its custom relationships), the archive publisher and solution, the solution's components, the forms and views.
        /// </summary>
        public async Task ArchiveAsync(string[] tables)
        {
            Line("archive tables:");
            var ids = new Dictionary<Guid, string>();
            foreach (var table in tables)
            {
                TableJson(table);
                if (Store.GetTable(table) is not { } t) continue;
                if (t.MetadataId is { } id) ids[id] = "table " + table;
                foreach (var c in (t.Attributes ?? []).Where(a => a.LogicalName!.StartsWith("xrmva_", StringComparison.Ordinal) || a.LogicalName == t.PrimaryNameAttribute)
                             .OrderBy(a => a.LogicalName, StringComparer.Ordinal))
                {
                    ColumnJson(table, c.LogicalName!);
                    if (c.MetadataId is { } cid) ids[cid] = $"column {table}.{c.LogicalName}";
                }
                foreach (var r in Store.GetOneToManyDefinitions().Where(r => r.ReferencingEntity == table && r.IsCustomRelationship == true)
                             .OrderBy(r => r.SchemaName, StringComparer.Ordinal))
                {
                    RelationshipJson(r.SchemaName!);
                    if (r.MetadataId is { } rid) ids[rid] = "relationship " + r.SchemaName;
                }
            }
            foreach (var table in tables)
            {
                foreach (var f in await TestSql.RowsAsync(H.ConnectionString, "SELECT systemformid FROM data.systemform WHERE objecttypecode = @table", ("@table", table)))
                    ids[(Guid)f[0]!] = "form " + table;
                foreach (var v in await TestSql.RowsAsync(H.ConnectionString, "SELECT savedqueryid FROM data.savedquery WHERE returnedtypecode = @table", ("@table", table)))
                    ids[(Guid)v[0]!] = "view " + table;
            }
            var publisher = await TestSql.RowsAsync(H.ConnectionString,
                "SELECT publisherid, uniquename, friendlyname, customizationprefix, customizationoptionvalueprefix FROM data.publisher WHERE uniquename = @name",
                ("@name", ArchiveSchema.PublisherUniqueName));
            foreach (var row in publisher)
            {
                _names.Add(((Guid)row[0]!, "{archivepublisher}"));
                Line($"publisher {Text(row[1])} friendlyname {Text(row[2])} prefix {Text(row[3])} optionvalueprefix {Int(row[4])}");
            }
            if (publisher.Count == 0) Line("publisher: none");
            var solution = await TestSql.RowsAsync(H.ConnectionString,
                "SELECT solutionid, uniquename, friendlyname, version, publisherid, description, ismanaged FROM data.solution WHERE uniquename = @name",
                ("@name", ArchiveSchema.SolutionName));
            foreach (var row in solution)
            {
                _names.Add(((Guid)row[0]!, "{archivesolution}"));
                Line($"solution {Text(row[1])} friendlyname {Text(row[2])} version {Text(row[3])} publisher {Text(row[4])} ismanaged {Bool(row[6])} description {Text(row[5])}");
                var components = new List<string>();
                foreach (var c in await TestSql.RowsAsync(H.ConnectionString,
                    "SELECT componenttype, objectid, rootcomponentbehavior FROM data.solutioncomponent WHERE solutionid = @id", ("@id", row[0])))
                    components.Add($"  component type {Int(c[0])} {(c[1] is Guid g && ids.TryGetValue(g, out var name) ? name : Text(c[1]))} behavior {Int(c[2])}");
                Sorted("components:", components);
            }
            if (solution.Count == 0) Line("solution: none");
            var layouts = new List<string>();
            foreach (var table in tables)
            {
                foreach (var f in await TestSql.RowsAsync(H.ConnectionString,
                    "SELECT name, objecttypecode, type, isdefault, formactivationstate, formxml FROM data.systemform WHERE objecttypecode = @table", ("@table", table)))
                    layouts.Add($"  form {Text(f[1])} name {Text(f[0])} type {Int(f[2])} isdefault {Bool(f[3])} formactivationstate {Int(f[4])}\n    formxml {Text(f[5])}");
                foreach (var v in await TestSql.RowsAsync(H.ConnectionString,
                    "SELECT name, returnedtypecode, querytype, isdefault, fetchxml, layoutxml FROM data.savedquery WHERE returnedtypecode = @table", ("@table", table)))
                    layouts.Add($"  view {Text(v[1])} name {Text(v[0])} querytype {Int(v[2])} isdefault {Bool(v[3])}\n    fetchxml {Text(v[4])}\n    layoutxml {Text(v[5])}");
            }
            Sorted("forms and views:", layouts);
        }

        private static string Int(object? value) => value is null ? "null" : Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);

        private static string Bool(object? value) => value is null ? "null" : Convert.ToBoolean(value, CultureInfo.InvariantCulture) ? "true" : "false";

        private static string Text(object? value) => value is null ? "null" : Convert.ToString(value, CultureInfo.InvariantCulture)!;

        // ---- normalisation ----------------------------------------------------------------------------------------------------------

        /// <summary>
        /// <paramref name="text"/> with the named ids named, every other id <c>{new}</c>, dates from 2020 to 2099 <c>{date}</c>, the
        /// object type codes of custom tables <c>{otc}</c> and a diff solution's build version and file name <c>{date}.{time}</c>.
        /// </summary>
        public string Normalize(string text)
        {
            var names = new Dictionary<Guid, string>();
            foreach (var (id, name) in _names) names.TryAdd(id, name);
            text = GuidPattern.Replace(text, m =>
            {
                var id = Guid.Parse(m.Value);
                return id == Guid.Empty ? "{empty}" : names.TryGetValue(id, out var name) ? name : "{new}";
            });
            text = CustomObjectTypeCode.Replace(text, m => m.Groups[1].Value + "{otc}");
            text = BuildVersion.Replace(text, "{date}.{time}");
            text = BuildFile.Replace(text, "{date}_{time}");
            return DatePattern.Replace(text, m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) is >= 2020 and < 2100 ? "{date}" : m.Value);
        }

        public string Normalized() => Normalize(_file.ToString());
    }
}

file static class JsonObjectExtensions
{
    /// <summary><paramref name="o"/> after <paramref name="change"/>.</summary>
    public static JsonObject Let(this JsonObject o, Action<JsonObject> change)
    {
        change(o);
        return o;
    }
}
