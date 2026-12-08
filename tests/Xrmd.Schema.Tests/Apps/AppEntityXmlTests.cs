using System.Xml.Linq;
using FluentAssertions;
using Xrmd.Schema.Apps;

namespace Xrmd.Schema.Tests.Apps;

public class AppEntityXmlTests
{
    private static string FixturePath(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "tests", "fixtures", "app-definitions")))
            dir = dir.Parent;
        return Path.Combine(dir!.FullName, "tests", "fixtures", "app-definitions", "shapes", name);
    }

    private static AppDefinition Definition(params SchemaTable[] tables) => Definition(tables, []);

    private static AppDefinition Definition(SchemaTable[] tables, SchemaChoice[] choices) => new(
        new AppSolution("AcmeShapes", "Acme Shapes", "1.0.0.0", new AppPublisher("acme", "Acme", "ac", 12000)),
        new SchemaDocument { Publisher = "ac", Solution = "AcmeShapes", Choices = [.. choices], Tables = [.. tables] },
        new Dictionary<string, AppTableUi>(),
        [],
        new AppModule("ac_AcmeShapes", "Acme Shapes", [], []));

    private static SchemaTable Table(string name, params SchemaColumn[] columns) => new()
    {
        Name = name,
        Label = "Thing",
        PluralLabel = "Things",
        PrimaryName = new SchemaPrimaryName { Name = "ac_name", Label = "Name" },
        Columns = [.. columns],
    };

    private static XElement Attribute(SchemaColumn column, SchemaChoice[]? choices = null)
    {
        var table = Table("ac_thing", column);
        var entity = AppEntityXml.Entity(Definition([table], choices ?? []), table);
        return entity.Descendants("attribute").Single(a => (string?)a.Element("LogicalName") == column.Name);
    }

    private static string? Value(XElement element, string child) => (string?)element.Element(child);

    [Fact]
    public void Entity_matches_the_pinned_shape()
    {
        // The fixture's ids are hand-picked, but the Entity element of ac_project (before FormXml and SavedQueries, which the form and
        // view writers add) holds none. The writer's element holds all the fixture's, in its order, and the defaults of the export on top.
        var fixture = XDocument.Load(FixturePath("customizations.xml")).Descendants("Entity").Single();
        fixture.Element("FormXml")!.Remove();
        fixture.Element("SavedQueries")!.Remove();

        var project = new SchemaTable
        {
            Name = "ac_project",
            Label = "Project",
            PluralLabel = "Projects",
            Ownership = SchemaOwnership.User,
            PrimaryName = new SchemaPrimaryName { Name = "ac_name", Label = "Name", MaxLength = 200 },
            Columns =
            [
                new SchemaColumn { Name = "ac_budget", Type = "money", Label = "Budget" },
                new SchemaColumn
                {
                    Name = "ac_status", Type = "choice", Label = "Status",
                    Options = [new SchemaOption { Value = 12000000, Label = "Open" }, new SchemaOption { Value = 12000001, Label = "Closed" }],
                },
                new SchemaColumn { Name = "ac_contactid", Type = "lookup", Target = "contact", Label = "Contact" },
            ],
        };

        var actual = AppEntityXml.Entity(Definition(project), project);

        ShapeContains.Holds(actual, fixture).Should().BeTrue($"actual:\n{actual}\nexpected:\n{fixture}");
    }

    private static XElement EntityInfo(SchemaTable table, AppTableUi? ui = null)
    {
        var d = Definition(table);
        if (ui is not null) d = d with { Ui = new Dictionary<string, AppTableUi> { [table.Name] = ui } };
        return AppEntityXml.Entity(d, table).Element("EntityInfo")!.Element("entity")!;
    }

    [Fact]
    public void Table_schema_name_description_and_flags_are_written_as_the_importer_reads_them()
    {
        var table = Table("ac_thing");
        table.SchemaName = "ac_Thing";
        table.Description = "A thing & more";
        table.HasNotes = true;
        table.HasActivities = true;
        table.IsValidForQueue = true;
        var entity = AppEntityXml.Entity(Definition(table), table);
        var info = entity.Element("EntityInfo")!.Element("entity")!;

        info.Attribute("Name")!.Value.Should().Be("ac_Thing", "the importer takes the SchemaName from entity/@Name");
        Value(entity, "Name").Should().Be("ac_Thing");
        info.Element("Descriptions")!.Element("Description")!.Attribute("description")!.Value.Should().Be("A thing & more");
        info.Element("Descriptions")!.NextNode.Should().BeSameAs(info.Element("attributes"));
        Value(info, "HasRelatedNotes").Should().Be("True", "as the export writes it");
        Value(info, "HasRelatedActivities").Should().Be("True");
        Value(info, "IsValidForQueue").Should().Be("1");
    }

    [Fact]
    public void Table_without_these_keys_writes_none_of_their_elements()
    {
        var info = EntityInfo(Table("ac_thing"));
        info.Attribute("Name")!.Value.Should().Be("ac_thing");
        foreach (var name in new[] { "HasRelatedNotes", "HasRelatedActivities", "IsValidForQueue", "IsQuickCreateEnabled" })
            info.Element(name).Should().BeNull(name);
        info.Element("Descriptions")!.IsEmpty.Should().BeTrue("the export writes an empty Descriptions");
    }

    [Fact]
    public void Explicit_false_flags_are_written_as_zero()
    {
        var table = Table("ac_thing");
        table.HasNotes = false;
        table.IsValidForQueue = false;
        var info = EntityInfo(table);
        Value(info, "HasRelatedNotes").Should().Be("False");
        Value(info, "IsValidForQueue").Should().Be("0");
        info.Element("HasRelatedActivities").Should().BeNull();
    }

    [Fact]
    public void Quick_create_form_enables_quick_create()
    {
        var table = Table("ac_thing");
        Value(EntityInfo(table, new AppTableUi(null, new AppQuickCreate(["ac_name"]), [])), "IsQuickCreateEnabled").Should().Be("1");
        EntityInfo(table, new AppTableUi(null, null, [])).Element("IsQuickCreateEnabled").Should().BeNull();
    }

    [Fact]
    public void Column_and_primary_name_keep_the_casing_of_their_schema_name()
    {
        var table = Table("ac_thing", new SchemaColumn { Name = "ac_size", SchemaName = "ac_Size", Type = "int", Description = "How big" });
        table.PrimaryName = new SchemaPrimaryName { Name = "ac_name", SchemaName = "ac_Name", Label = "Name", Description = "The name" };
        var attributes = EntityInfo(table).Element("attributes")!.Elements("attribute").Where(a => Value(a, "IsCustomField") == "1").ToList();

        attributes.Select(a => (string?)a.Attribute("PhysicalName")).Should().Equal("ac_Name", "ac_Size");
        attributes.Select(a => Value(a, "Name")).Should().Equal("ac_name", "ac_size");
        attributes.Select(a => Value(a, "LogicalName")).Should().Equal("ac_name", "ac_size");
        attributes.Select(a => a.Element("Descriptions")!.Element("Description")!.Attribute("description")!.Value).Should().Equal("The name", "How big");
    }

    [Fact]
    public void String_column_has_format_and_length()
    {
        var a = Attribute(new SchemaColumn { Name = "ac_code", Type = "string", Label = "Code", MaxLength = 50 });
        Value(a, "Type").Should().Be("nvarchar");
        Value(a, "Format").Should().Be("text");
        Value(a, "MaxLength").Should().Be("50");
        Value(a, "RequiredLevel").Should().Be("none");
        Value(a, "DisplayMask").Should().NotContain("PrimaryName");
    }

    [Fact]
    public void String_column_without_length_states_the_default()
    {
        Value(Attribute(new SchemaColumn { Name = "ac_code", Type = "string" }), "MaxLength").Should().Be("100");
    }

    [Fact]
    public void Primary_name_is_required_and_marked()
    {
        var table = Table("ac_thing");
        var name = AppEntityXml.Entity(Definition(table), table).Descendants("attribute").Single(a => (string?)a.Attribute("PhysicalName") == "ac_name");
        Value(name, "DisplayMask").Should().StartWith("PrimaryName|");
        Value(name, "RequiredLevel").Should().Be("required");
        Value(name, "Type").Should().Be("nvarchar");
    }

    [Fact]
    public void Memo_column_has_textarea_format_and_length()
    {
        var a = Attribute(new SchemaColumn { Name = "ac_notes", Type = "memo", MaxLength = 4000 });
        Value(a, "Type").Should().Be("ntext");
        Value(a, "Format").Should().Be("textarea");
        Value(a, "MaxLength").Should().Be("4000");
    }

    [Fact]
    public void Int_column_has_range()
    {
        var a = Attribute(new SchemaColumn { Name = "ac_count", Type = "int" });
        Value(a, "Type").Should().Be("int");
        Value(a, "Format").Should().Be("none");
        Value(a, "MinValue").Should().Be("-2147483648");
        Value(a, "MaxValue").Should().Be("2147483647");
    }

    [Fact]
    public void Decimal_column_has_precision()
    {
        var a = Attribute(new SchemaColumn { Name = "ac_rate", Type = "decimal", Precision = 4 });
        Value(a, "Type").Should().Be("decimal");
        Value(a, "Accuracy").Should().Be("4");
        Value(Attribute(new SchemaColumn { Name = "ac_rate", Type = "decimal" }), "Accuracy").Should().Be("2");
    }

    [Fact]
    public void Money_column_has_bounds_and_precision()
    {
        var a = Attribute(new SchemaColumn { Name = "ac_budget", Type = "money" });
        Value(a, "Type").Should().Be("money");
        Value(a, "MinValue").Should().Be("-922337203685477", "the server default of `xrmd apply`: a negative amount is valid");
        Value(a, "MaxValue").Should().Be("922337203685477");
        Value(a, "Accuracy").Should().Be("2");
        Value(a, "AccuracySource").Should().Be("2");
    }

    [Fact]
    public void Bool_column_has_a_yes_no_option_set()
    {
        var a = Attribute(new SchemaColumn { Name = "ac_done", Type = "bool", Label = "Done" });
        Value(a, "Type").Should().Be("bit");
        var set = a.Element("optionset")!;
        set.Attribute("Name")!.Value.Should().Be("ac_thing_ac_done");
        Value(set, "OptionSetType").Should().Be("bit");
        set.Descendants("option").Select(o => (o.Attribute("value")!.Value, o.Descendants("label").Single().Attribute("description")!.Value))
            .Should().Equal(("1", "Yes"), ("0", "No"));
    }

    [Fact]
    public void Datetime_column_has_format_and_behavior()
    {
        var a = Attribute(new SchemaColumn { Name = "ac_start", Type = "datetime" });
        Value(a, "Type").Should().Be("datetime");
        Value(a, "Format").Should().Be("datetime");
        Value(a, "Behavior").Should().Be("1");
    }

    [Fact]
    public void Choice_column_with_own_options_has_a_local_option_set()
    {
        var a = Attribute(new SchemaColumn
        {
            Name = "ac_level", Type = "choice", Label = "Level",
            Options = [new SchemaOption { Value = 12000000, Label = "Low" }, new SchemaOption { Value = 12000001, Label = "High" }],
        });
        Value(a, "Type").Should().Be("picklist");
        Value(a, "OptionSetName").Should().BeNull();
        var set = a.Element("optionset")!;
        set.Attribute("Name")!.Value.Should().Be("ac_thing_ac_level");
        set.Descendants("option").Select(o => o.Attribute("value")!.Value).Should().Equal("12000000", "12000001");
    }

    [Fact]
    public void Choice_column_with_a_global_choice_names_it()
    {
        var choice = new SchemaChoice { Name = "ac_priority", Label = "Priority", Options = [new SchemaOption { Value = 12000000, Label = "Low" }] };
        var a = Attribute(new SchemaColumn { Name = "ac_prio", Type = "choice", Choice = "ac_priority" }, [choice]);
        Value(a, "OptionSetName").Should().Be("ac_priority");
        a.Element("optionset").Should().BeNull();
    }

    [Fact]
    public void Global_choices_are_written_as_optionsets()
    {
        var choice = new SchemaChoice
        {
            Name = "ac_priority", Label = "Priority",
            Options = [new SchemaOption { Value = 12000000, Label = "Low" }, new SchemaOption { Value = 12000001, Label = "High" }],
        };
        var sets = AppEntityXml.OptionSets(Definition([], [choice]));
        sets.Name.LocalName.Should().Be("optionsets");
        var set = sets.Elements("optionset").Single();
        set.Attribute("Name")!.Value.Should().Be("ac_priority");
        Value(set, "IsGlobal").Should().Be("1");
        Value(set, "OptionSetType").Should().Be("picklist");
        set.Descendants("option").Select(o => o.Descendants("label").Single().Attribute("description")!.Value).Should().Equal("Low", "High");
    }

    [Fact]
    public void Global_choice_description_is_written_as_a_descriptions_element_and_names_are_lower_case()
    {
        var choice = new SchemaChoice
        {
            Name = "ac_Priority", Label = "Priority", Description = "How urgent",
            Options = [new SchemaOption { Value = 12000000, Label = "Low" }],
        };
        var set = AppEntityXml.OptionSets(Definition([], [choice])).Elements("optionset").Single();
        set.Attribute("Name")!.Value.Should().Be("ac_priority");
        var description = set.Element("Descriptions")!.Element("Description")!;
        description.Attribute("description")!.Value.Should().Be("How urgent");
        description.Attribute("languagecode")!.Value.Should().Be("1033");
        var plain = new SchemaChoice { Name = "ac_plain", Options = [new SchemaOption { Value = 12000000, Label = "Low" }] };
        AppEntityXml.OptionSets(Definition([], [plain])).Descendants("Descriptions").Should().OnlyContain(e => e.IsEmpty, "the export writes an empty Descriptions");
        Value(Attribute(new SchemaColumn { Name = "ac_prio", Type = "choice", Choice = "ac_Priority" }, [choice]), "OptionSetName").Should().Be("ac_priority");
    }

    [Theory]
    [InlineData("calculated")]
    [InlineData("rollup")]
    [InlineData("formula")]
    [InlineData("primary")]
    [InlineData("maxSizeInKB")]
    [InlineData("canStoreFullImage")]
    public void Column_features_the_solution_cannot_carry_yet_are_refused(string feature)
    {
        var column = new SchemaColumn { Name = "ac_x", Type = "string" };
        switch (feature)
        {
            case "calculated": column.Calculated = "x"; break;
            case "rollup": column.Rollup = "x"; break;
            case "formula": column.Formula = "x"; break;
            case "primary": column.Primary = true; break;
            case "maxSizeInKB": column.MaxSizeInKB = 10; break;
            default: column.CanStoreFullImage = true; break;
        }
        FluentActions.Invoking(() => Attribute(column)).Should().Throw<NotSupportedException>().WithMessage("*not supported in app definitions yet*");
    }

    [Fact]
    public void Lookup_column_has_the_lookup_type()
    {
        var a = Attribute(new SchemaColumn { Name = "ac_contactid", Type = "lookup", Target = "contact" });
        Value(a, "Type").Should().Be("lookup");
    }

    [Fact]
    public void Lookup_writes_a_one_to_many_relationship()
    {
        var project = Table("ac_project");
        var task = Table("ac_task", new SchemaColumn { Name = "ac_projectid", Type = "lookup", Target = "ac_project", Label = "Project" });
        var relationships = AppEntityXml.Relationships(Definition(project, task));

        relationships.Name.LocalName.Should().Be("EntityRelationships");
        var r = relationships.Elements("EntityRelationship").Single();
        r.Attribute("Name")!.Value.Should().Be("ac_task_ac_projectid_ac_project");
        Value(r, "EntityRelationshipType").Should().Be("OneToMany");
        Value(r, "ReferencingEntityName").Should().Be("ac_task");
        Value(r, "ReferencedEntityName").Should().Be("ac_project");
        Value(r, "ReferencingAttributeName").Should().Be("ac_projectid");
        Value(r, "CascadeDelete").Should().Be("RemoveLink");
    }

    [Fact]
    public void Relationship_matches_the_pinned_shape_except_its_name()
    {
        // The fixture's relationship name (ac_contact_ac_project) is hand-picked; the rule is {table}_{column}_{target}.
        var project = Table("ac_project", new SchemaColumn { Name = "ac_contactid", Type = "lookup", Target = "contact" });
        var actual = AppEntityXml.Relationships(Definition(project)).Element("EntityRelationship")!;
        var fixture = XDocument.Load(FixturePath("customizations.xml")).Descendants("EntityRelationship").Single();
        actual.Attribute("Name")!.Value.Should().Be("ac_project_ac_contactid_contact");
        actual.SetAttributeValue("Name", fixture.Attribute("Name")!.Value);
        ShapeContains.Holds(actual, fixture).Should().BeTrue(actual.ToString());
    }

    [Fact]
    public void Tables_without_lookups_have_no_relationships()
    {
        AppEntityXml.Relationships(Definition(Table("ac_project"))).HasElements.Should().BeFalse();
    }

    [Fact]
    public void Labels_with_xml_special_characters_round_trip()
    {
        const string label = "Tom & Jerry <\"è\">";
        var choice = new SchemaChoice { Name = "ac_pair", Label = label, Options = [new SchemaOption { Value = 12000000, Label = label }] };
        var table = new SchemaTable
        {
            Name = "ac_thing", Label = label, PluralLabel = label,
            PrimaryName = new SchemaPrimaryName { Name = "ac_name", Label = label },
            Columns = [new SchemaColumn { Name = "ac_x", Type = "string", Label = label, Description = label }],
        };
        var d = Definition([table], [choice]);
        var root = new XElement("root", AppEntityXml.Entity(d, table), AppEntityXml.OptionSets(d));

        var parsed = XElement.Parse(root.ToString(SaveOptions.DisableFormatting));
        parsed.Descendants("attribute").Where(a => (string?)a.Element("IsCustomField") == "0").ToList().ForEach(a => a.Remove()); // the system columns have their own labels

        var labels = parsed.Descendants().Where(e => e.Attribute("description") is not null).Select(e => e.Attribute("description")!.Value).Where(v => v.Length > 0).ToList();
        labels.Should().NotBeEmpty().And.OnlyContain(l => l == label);
        parsed.ToString().Should().NotContain("<\"").And.Contain("&amp;");
    }

    [Fact]
    public void New_table_has_the_system_columns_the_import_creates_in_export_order()
    {
        var user = AppEntityXml.Entity(Definition(Table("ac_thing")), Table("ac_thing")).Descendants("attribute").Select(a => (string?)a.Attribute("PhysicalName")).ToList();
        user.Should().Equal("ac_thingid", "CreatedBy", "CreatedOn", "ModifiedBy", "ModifiedOn", "OverriddenCreatedOn", "OwnerId", "OwningBusinessUnit",
            "OwningTeam", "OwningUser", "StateCode", "StatusCode", "VersionNumber", "ac_name");

        var org = Table("ac_setting");
        org.Ownership = SchemaOwnership.Organization;
        AppEntityXml.Entity(Definition(org), org).Descendants("attribute").Select(a => (string?)a.Attribute("PhysicalName")).Should().NotContain("OwnerId");
    }

    [Fact]
    public void Money_column_adds_its_base_column_and_the_currency_pair()
    {
        var table = Table("ac_thing", new SchemaColumn { Name = "ac_price", SchemaName = "ac_Price", Type = "money", Label = "Price" });
        var names = AppEntityXml.Entity(Definition(table), table).Descendants("attribute").Select(a => (string?)a.Attribute("PhysicalName")).ToList();
        names.Should().Contain(["ExchangeRate", "TransactionCurrencyId", "ac_Price", "ac_Price_Base"]);
        names.IndexOf("ac_Price_Base").Should().Be(names.IndexOf("ac_Price") + 1);
    }

    [Fact]
    public void Custom_column_carries_the_settings_the_export_writes()
    {
        var a = Attribute(new SchemaColumn { Name = "ac_code", Type = "string", Label = "Code", MaxLength = 50 });
        a.Elements().Select(e => e.Name.LocalName).Should().Equal("Type", "Name", "LogicalName", "RequiredLevel", "DisplayMask", "ValidForUpdateApi",
            "ValidForReadApi", "ValidForCreateApi", "IsCustomField", "IsAuditEnabled", "IsSecured", "SourceType", "AutoNumberFormat", "Format", "MaxLength",
            "Length", "displaynames", "Descriptions");
        Value(a, "Length").Should().Be("100", "the size in bytes");
    }

    [Fact]
    public void Options_carry_an_empty_external_value()
    {
        var choice = new SchemaChoice { Name = "ac_level", Options = [new SchemaOption { Value = 12000000, Label = "Low" }] };
        AppEntityXml.OptionSets(Definition([], [choice])).Descendants("option").Should().OnlyContain(o => (string?)o.Attribute("ExternalValue") == "");
    }
}
