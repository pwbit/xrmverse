using System.Text.Json.Nodes;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;

namespace Xrmd.Schema;

/// <summary>
/// The Web API request bodies (<c>EntityDefinitions</c>, <c>Attributes</c>, <c>RelationshipDefinitions</c>,
/// <c>GlobalOptionSetDefinitions</c>) for the same tables, columns and choices the schema YAML describes. They are the
/// model definitions of <see cref="SchemaColumnTypes"/> written with <see cref="MetadataJson"/> in the Web API shape, so the CLI
/// keeps no second type mapping (S.2h3a, Decision 3).
/// </summary>
public static class SchemaWebApiBodies
{
    /// <summary>A new table with its primary name column (<c>POST EntityDefinitions</c>), with <c>IsActivity</c>, <c>HasNotes</c>, <c>HasActivities</c> and <c>IsValidForQueue</c> when true.</summary>
    public static JsonObject Entity(SchemaTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        var primary = SchemaColumnTypes.ToPrimaryDefinition(table);
        var entity = new TableDefinition
        {
            LogicalName = table.Name,
            SchemaName = table.SchemaName ?? table.Name,
            DisplayName = SchemaColumnTypes.LabelOf(table.Label),
            OwnershipType = table.Ownership == SchemaOwnership.Organization ? TableOwnership.OrganizationOwned : TableOwnership.UserOwned,
        };
        if (ElasticTables.NormalizeTableType(table.TableType) == ElasticTables.TableTypeElastic) entity.TableType = ElasticTables.TableTypeElastic;
        if (table.PluralLabel is { } plural) entity.DisplayCollectionName = SchemaColumnTypes.LabelOf(plural);
        if (table.Description is { } description) entity.Description = SchemaColumnTypes.LabelOf(description);
        // Plan 2.11: only true is stated (false is the default of a new table).
        if (table.IsActivity) entity.IsActivity = true;
        if (table.HasNotes == true) entity.HasNotes = true;
        if (table.HasActivities == true) entity.HasActivities = true;
        if (table.IsValidForQueue == true) entity.IsValidForQueue = new ManagedFlag { Value = true };
        // The table type is not polymorphic, so the writer writes no @odata.type: state it, as the Web API bodies do.
        var json = new JsonObject { [MetadataJson.ODataTypeProperty] = MetadataJson.ODataTypePrefix + "EntityMetadata" };
        foreach (var (name, value) in Parse(MetadataJson.Serialize(entity))) json[name] = value?.DeepClone();
        // The Web API body states IsPrimaryName after the column's own settings, as it always has (S.2h3a, Decision 3).
        var primaryJson = Parse(MetadataJson.SerializeColumn(primary));
        primaryJson["IsPrimaryName"] = true;
        json["Attributes"] = new JsonArray(primaryJson);
        return json;
    }

    /// <summary>A new column that is not a lookup (<c>POST EntityDefinitions(...)/Attributes</c>).</summary>
    /// <exception cref="ArgumentException">The column is not valid, or is a lookup (<see cref="Lookup"/>) or a customer (<see cref="Customer"/>).</exception>
    public static JsonObject Attribute(SchemaColumn column)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (column.Type == SchemaColumnTypes.Lookup)
            throw new ArgumentException("A lookup is created with its relationship (see Lookup).", nameof(column));
        if (column.Type == SchemaColumnTypes.Customer)
            throw new ArgumentException("A customer column is created with its two relationships (see Customer).", nameof(column));
        return Column(SchemaColumnTypes.ToDefinition(column));
    }

    /// <summary>
    /// Makes an image column the table's primary image (<c>PUT EntityDefinitions(...)/Attributes(...)</c>): a create
    /// ignores IsPrimaryImage = true when the table already has an image column, an update moves the flag.
    /// </summary>
    public static JsonObject PrimaryImage(string columnName) =>
        Column(new ImageColumn { LogicalName = columnName, IsPrimaryImage = true });

    /// <summary>A lookup column with its one-to-many relationship (<c>POST RelationshipDefinitions</c>).</summary>
    public static JsonObject Lookup(SchemaColumn column, string referencingTable, string relationshipName, string referencedAttribute)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (column.Type != SchemaColumnTypes.Lookup) throw new ArgumentException("The column is not a lookup.", nameof(column));
        var relationship = new OneToManyRelationship
        {
            SchemaName = relationshipName,
            ReferencingEntity = referencingTable,
            ReferencedEntity = column.Target,
            ReferencedAttribute = referencedAttribute,
        };
        var json = Parse(MetadataJson.SerializeRelationship(relationship));
        json["Lookup"] = Column(SchemaColumnTypes.ToDefinition(column));
        return json;
    }

    /// <summary>The SchemaName of the relationship of a Customer column to <paramref name="target"/> (<c>{table}_{column}_{target}</c>, as a lookup's).</summary>
    public static string CustomerRelationshipName(string table, string column, string target) => $"{table}_{column}_{target}";

    /// <summary>
    /// A Customer column with its two one-to-many relationships, one to account and one to contact
    /// (<c>POST CreateCustomerRelationships</c>, the only way to create one): <c>{ Lookup, OneToManyRelationships }</c>.
    /// </summary>
    public static JsonObject Customer(SchemaColumn column, string referencingTable)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (column.Type != SchemaColumnTypes.Customer) throw new ArgumentException("The column is not a customer column.", nameof(column));
        var relationships = new JsonArray();
        foreach (var target in CustomerColumns.Targets)
        {
            relationships.Add(Parse(MetadataJson.SerializeRelationship(new OneToManyRelationship
            {
                SchemaName = CustomerRelationshipName(referencingTable, column.Name, target),
                ReferencingEntity = referencingTable,
                ReferencedEntity = target,
                ReferencedAttribute = target + "id",
            })));
        }
        return new JsonObject
        {
            ["Lookup"] = Column(SchemaColumnTypes.ToDefinition(column)),
            ["OneToManyRelationships"] = relationships,
        };
    }

    /// <summary>A many-to-many relationship; its intersect table is named like the relationship.</summary>
    public static JsonObject ManyToMany(string relationshipName, string table, string with) =>
        Parse(MetadataJson.SerializeRelationship(new ManyToManyRelationship
        {
            SchemaName = relationshipName,
            Entity1LogicalName = table,
            Entity2LogicalName = with,
            IntersectEntityName = relationshipName,
        }));

    /// <summary>A global choice (<c>POST GlobalOptionSetDefinitions</c>).</summary>
    public static JsonObject Choice(string name, string label, IEnumerable<SchemaOption> options)
    {
        var set = new ChoiceSet
        {
            Options = options.Select(o => new ChoiceOption { Label = SchemaColumnTypes.LabelOf(o.Label), Value = o.Value }).ToList(),
            Name = name,
            IsGlobal = true,
            OptionSetType = ChoiceSetKind.Picklist,
            DisplayName = SchemaColumnTypes.LabelOf(label),
        };
        WithoutEmptyExternalValues(set.Options);
        return Parse(MetadataJson.SerializeChoiceSet(set));
    }

    /// <summary>
    /// The body of a column definition, without the empty external values of its options.
    /// </summary>
    /// <remarks>
    /// <see cref="Column"/> and <see cref="Choice"/> change the options of the definition passed in (the empty external values are
    /// removed): callers pass a fresh definition.
    /// </remarks>
    private static JsonObject Column(ColumnDefinition column)
    {
        switch (column)
        {
            case ChoiceColumnBase { OptionSet: { } set }: WithoutEmptyExternalValues(set.Options); break;
            case BooleanColumn { OptionSet: { } set }: WithoutEmptyExternalValues([set.TrueOption, set.FalseOption]); break;
        }
        return Parse(MetadataJson.SerializeColumn(column));
    }

    /// <summary>
    /// An option of the model has the external value "" by default, where a body has never stated one: the body leaves out an
    /// external value that is null or empty (S.2h3a, Decision 3).
    /// </summary>
    private static void WithoutEmptyExternalValues(IEnumerable<ChoiceOption?>? options)
    {
        foreach (var option in options ?? [])
            if (option is { ExternalValue: "" }) option.ExternalValue = null;
    }

    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();
}
