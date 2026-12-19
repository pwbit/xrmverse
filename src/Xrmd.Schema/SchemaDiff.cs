using System.Globalization;
using Xrmd.Metadata;
using Xrmd.Metadata.Computed;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;

namespace Xrmd.Schema;

/// <summary>
/// The additive plan that brings an org to a <see cref="SchemaDocument"/>: it creates what is missing (global choices,
/// tables with their primary name, columns, lookups, many-to-many relationships, options) and updates only labels,
/// descriptions, a larger <c>MaxLength</c>, a new <c>AutoNumberFormat</c>, option labels and <c>hasNotes</c>/<c>hasActivities</c>/<c>isValidForQueue</c>
/// switched on (one-way: switching one off, or changing <c>isActivity</c>, is a rejection). It never deletes: the org's components with the publisher
/// prefix that the document does not mention are <see cref="SchemaPlan.Extras"/>. Every other difference (a type change,
/// a smaller <c>MaxLength</c>, another lookup target, another precision, ownership or primary name, a choice bound
/// differently, a reference to a table or choice that exists nowhere) is a rejection naming the component.
/// </summary>
/// <remarks>
/// The plan reads xrmverse's own model and its requests are model requests (S.2h3a, Decision 6), named as the metadata messages the
/// server's metadata operations take: CreateOptionSet, CreateEntity (with its primary name column), CreateAttribute,
/// CreateCustomerRelationships for a customer column (relationships <c>{table}_{column}_account</c> and <c>_contact</c>),
/// CreateOneToMany for a lookup (relationship <c>{table}_{column}_{target}</c>, the name the server derives for a lookup),
/// CreateManyToMany (intersect table named like the relationship), UpdateOptionSet, UpdateEntity, UpdateAttribute and
/// InsertOptionValue, each with <c>SolutionUniqueName</c> when the document names a solution. Each request holds the parameters of
/// its message in the order the message states them (a definition as its model type, a label as a <see cref="LabelSet"/>). Labels
/// are written and compared in <see cref="SchemaColumnTypes.LanguageCode"/>.
/// </remarks>
public static class SchemaDiff
{
    /// <summary>Server default of a string's MaxLength (and of a decimal's precision) when created without one.</summary>
    private const int DefaultStringLength = 100, DefaultPrecision = 2;

    /// <summary>Longest relationship SchemaName the server takes.</summary>
    private const int MaxRelationshipName = 100;

    /// <summary>The plan of <paramref name="desired"/> against the published <paramref name="tables"/> and global <paramref name="choiceSets"/>.</summary>
    public static SchemaPlan Compute(SchemaDocument desired, IReadOnlyList<TableDefinition> tables,
        IReadOnlyList<ChoiceSetBase> choiceSets)
    {
        ArgumentNullException.ThrowIfNull(desired);
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(choiceSets);
        return new Differ(desired, tables, choiceSets).Run();
    }

    private sealed class Differ(SchemaDocument desired, IReadOnlyList<TableDefinition> tables, IReadOnlyList<ChoiceSetBase> choiceSets)
    {
        private readonly string _prefix = desired.Publisher + "_";
        private readonly List<Request> _choices = [], _tables = [], _columns = [], _lookups = [], _manyToMany = [], _computed = [];
        private readonly List<string> _extras = [], _rejections = [];

        public SchemaPlan Run()
        {
            foreach (var choice in desired.Choices) Choice(choice);
            ExtraChoices();
            foreach (var table in desired.Tables) Table(table);
            ExtraTables();
            return new SchemaPlan
            {
                // The calculated (plan 2.12a) and rollup (plan 2.12b) columns last, in the document's order: their definitions may read
                // any column, lookup or relationship the plan creates, and one another in the order the document gives them.
                Changes = [.. _choices, .. _tables, .. _columns, .. _lookups, .. _manyToMany, .. _computed],
                Extras = _extras,
                Rejections = _rejections,
            };
        }

        // ---- choices ------------------------------------------------------------------------------------------------

        private void Choice(SchemaChoice choice)
        {
            var existing = OptionSet(choice.Name);
            if (existing is null)
            {
                var created = new ChoiceSet
                {
                    Options = [.. choice.Options.Select(NewOption)], Name = choice.Name, IsGlobal = true, OptionSetType = ChoiceSetKind.Picklist,
                };
                if (choice.Label is { } label) created.DisplayName = SchemaColumnTypes.LabelOf(label);
                if (choice.Description is { } description) created.Description = SchemaColumnTypes.LabelOf(description);
                _choices.Add(Solution(Message("CreateOptionSet", ("OptionSet", created))));
                return;
            }
            if (existing is not ChoiceSet current)
            {
                // The type the text names is the model type's wire name (S.2h3a, Decision 8): the name of the Web API type.
                _rejections.Add($"Choice '{choice.Name}' is a {SchemaColumnTypes.WireTypeName(existing)} in the org, not a choice.");
                return;
            }

            var update = new ChoiceSet { Name = current.Name };
            var changed = false;
            if (Differs(choice.Label, current.DisplayName))
            {
                update.DisplayName = SchemaColumnTypes.LabelOf(choice.Label!);
                changed = true;
            }
            if (Differs(choice.Description, current.Description))
            {
                update.Description = SchemaColumnTypes.LabelOf(choice.Description!);
                changed = true;
            }
            var (added, relabelled) = CompareOptions(choice.Options, current, $"option {choice.Name}");
            update.Options!.AddRange(relabelled);
            if (changed || relabelled.Count > 0) _choices.Add(Solution(Message("UpdateOptionSet", ("OptionSet", update), ("MergeLabels", false))));
            foreach (var option in added)
                _choices.Add(Solution(Message("InsertOptionValue", ("Label", SchemaColumnTypes.LabelOf(option.Label)),
                    ("OptionSetName", current.Name), ("Value", option.Value))));
        }

        private void ExtraChoices()
        {
            var named = desired.Choices.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var set in choiceSets.Where(o => HasPrefix(o.Name) && !named.Contains(o.Name!)).OrderBy(o => o.Name, StringComparer.Ordinal))
                _extras.Add($"choice {set.Name}");
        }

        // ---- tables -------------------------------------------------------------------------------------------------

        private void Table(SchemaTable table)
        {
            var entity = Entity(table.Name);
            if (entity is null)
            {
                var created = new TableDefinition
                {
                    LogicalName = table.Name,
                    SchemaName = table.SchemaName ?? table.Name,
                    DisplayName = SchemaColumnTypes.LabelOf(table.Label),
                    OwnershipType = Ownership(table.Ownership),
                };
                if (ElasticTables.NormalizeTableType(table.TableType) == ElasticTables.TableTypeElastic) created.TableType = ElasticTables.TableTypeElastic;
                if (table.PluralLabel is { } plural) created.DisplayCollectionName = SchemaColumnTypes.LabelOf(plural);
                if (table.Description is { } description) created.Description = SchemaColumnTypes.LabelOf(description);
                // Plan 2.11: a custom activity, and the two one-way flags (on the entity and as the request's parameters).
                if (table.IsActivity) created.IsActivity = true;
                if (table.HasNotes == true) created.HasNotes = true;
                if (table.HasActivities == true) created.HasActivities = true;
                // Plan 4.1a: stated only when given (an activity is queue-enabled when absent).
                if (table.IsValidForQueue is { } queues) created.IsValidForQueue = new ManagedFlag { Value = queues };
                _tables.Add(Solution(Message("CreateEntity", ("Entity", created), ("HasActivities", table.HasActivities == true),
                    ("HasNotes", table.HasNotes == true), ("HasFeedback", false), ("PrimaryAttribute", SchemaColumnTypes.ToPrimaryDefinition(table)))));
                foreach (var column in table.Columns) NewColumn(table, column);
            }
            else
            {
                ExistingTable(table, entity);
                foreach (var column in table.Columns)
                {
                    var attribute = entity.Attributes?.FirstOrDefault(a => a.LogicalName == column.Name);
                    if (attribute is null) NewColumn(table, column);
                    else ExistingColumn(table.Name, column, attribute, column.Type is SchemaColumnTypes.Lookup or SchemaColumnTypes.Customer ? _lookups : _columns);
                }
                ExtraColumns(table, entity);
            }
            foreach (var relationship in table.ManyToMany) ManyToMany(table, relationship);
        }

        private void ExistingTable(SchemaTable table, TableDefinition entity)
        {
            if (entity.IsIntersect == true)
            {
                _rejections.Add($"Table '{table.Name}' is the intersect table of a many-to-many relationship in the org.");
                return;
            }
            var wanted = ElasticTables.NormalizeTableType(table.TableType);
            var actual = ElasticTables.IsElastic(entity) ? ElasticTables.TableTypeElastic : ElasticTables.TableTypeStandard;
            if (wanted != actual) _rejections.Add($"Table '{table.Name}': the table type cannot change from {actual} to {wanted}.");
            var ownership = Ownership(table.Ownership);
            if ((entity.OwnershipType ?? TableOwnership.UserOwned) != ownership)
                _rejections.Add($"Table '{table.Name}': the ownership cannot change from {Describe(entity.OwnershipType)} to {Describe(ownership)}.");
            if (table.SchemaName is { } schemaName && schemaName != (entity.SchemaName ?? entity.LogicalName))
                _rejections.Add($"Table '{table.Name}': the SchemaName cannot change from '{entity.SchemaName}' to '{schemaName}'.");

            var update = new TableDefinition { LogicalName = entity.LogicalName };
            var changed = false;
            if (Differs(table.Label, entity.DisplayName))
            {
                update.DisplayName = SchemaColumnTypes.LabelOf(table.Label);
                changed = true;
            }
            if (Differs(table.PluralLabel, entity.DisplayCollectionName))
            {
                update.DisplayCollectionName = SchemaColumnTypes.LabelOf(table.PluralLabel!);
                changed = true;
            }
            if (Differs(table.Description, entity.Description))
            {
                update.Description = SchemaColumnTypes.LabelOf(table.Description!);
                changed = true;
            }
            // Plan 2.11: IsActivity is set at creation only (A4); HasNotes and HasActivities switch from false to true only (A5).
            if (table.IsActivity != (entity.IsActivity == true))
                _rejections.Add($"Table '{table.Name}': isActivity cannot change from {Flag(entity.IsActivity == true)} to {Flag(table.IsActivity)} (it is set when the table is created).");
            if (Switch(table, "hasNotes", table.HasNotes, entity.HasNotes == true))
            {
                update.HasNotes = true;
                changed = true;
            }
            if (Switch(table, "hasActivities", table.HasActivities, entity.HasActivities == true))
            {
                update.HasActivities = true;
                changed = true;
            }
            // Plan 4.1a: IsValidForQueue is one-way as well.
            if (Switch(table, "isValidForQueue", table.IsValidForQueue, entity.IsValidForQueue?.Value == true))
            {
                update.IsValidForQueue = new ManagedFlag { Value = true };
                changed = true;
            }
            if (changed) _tables.Add(Solution(Message("UpdateEntity", ("Entity", update), ("MergeLabels", false))));

            var primaryName = table.PrimaryName;
            var primary = entity.Attributes?.FirstOrDefault(a => a.LogicalName == entity.PrimaryNameAttribute);
            if (entity.PrimaryNameAttribute != primaryName.Name || primary is null)
            {
                _rejections.Add($"Table '{table.Name}': the primary name column is '{entity.PrimaryNameAttribute}', it cannot change to '{primaryName.Name}'.");
                return;
            }
            ExistingColumn(table.Name, new SchemaColumn
            {
                Name = primaryName.Name, SchemaName = primaryName.SchemaName, Type = SchemaColumnTypes.String, Label = primaryName.Label,
                Description = primaryName.Description, MaxLength = primaryName.MaxLength, AutoNumberFormat = primaryName.AutoNumberFormat,
            }, primary, _tables);
        }

        /// <summary>
        /// True when the one-way flag <paramref name="key"/> must be switched on; a desired false on a table that has it is a
        /// rejection; null (not stated) changes nothing.
        /// </summary>
        private bool Switch(SchemaTable table, string key, bool? desired, bool current)
        {
            if (desired == false && current)
                _rejections.Add($"Table '{table.Name}': {key} cannot be turned off (it is true in the org; once on, it stays on).");
            return desired == true && !current;
        }

        private static string Flag(bool value) => value ? "true" : "false";

        private void ExtraTables()
        {
            var named = desired.Tables.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var entity in tables.Where(e => HasPrefix(e.LogicalName) && e.IsIntersect != true && !named.Contains(e.LogicalName!))
                         .OrderBy(e => e.LogicalName, StringComparer.Ordinal))
                _extras.Add($"table {entity.LogicalName}");
        }

        // ---- columns ------------------------------------------------------------------------------------------------

        private void NewColumn(SchemaTable table, SchemaColumn column)
        {
            var where = $"{table.Name}.{column.Name}";
            if (column.Type == SchemaColumnTypes.Customer)
            {
                var names = CustomerColumns.Targets.Select(t => SchemaWebApiBodies.CustomerRelationshipName(table.Name, column.Name, t)).ToList();
                if (names.FirstOrDefault(n => n.Length > MaxRelationshipName) is { } tooLong)
                {
                    _rejections.Add($"Column '{where}': the relationship name '{tooLong}' is longer than {MaxRelationshipName} characters.");
                    return;
                }
                _lookups.Add(Solution(Message("CreateCustomerRelationships", ("Lookup", (LookupColumn)SchemaColumnTypes.ToDefinition(column)),
                    ("OneToManyRelationships", CustomerColumns.Targets.Select((target, i) => new OneToManyRelationship
                    {
                        SchemaName = names[i], ReferencingEntity = table.Name, ReferencedEntity = target,
                        ReferencedAttribute = Entity(target)?.PrimaryIdAttribute ?? target + "id",
                    }).ToArray()))));
                return;
            }
            if (column.Type == SchemaColumnTypes.Lookup)
            {
                var target = column.Target!;
                if (!TableExists(target))
                {
                    _rejections.Add($"Column '{where}': the lookup target '{target}' is not a table of the schema or of the org.");
                    return;
                }
                var name = $"{table.Name}_{column.Name}_{target}";
                if (name.Length > MaxRelationshipName)
                {
                    _rejections.Add($"Column '{where}': the relationship name '{name}' is longer than {MaxRelationshipName} characters.");
                    return;
                }
                _lookups.Add(Solution(Message("CreateOneToMany", ("Lookup", (LookupColumn)SchemaColumnTypes.ToDefinition(column)),
                    ("OneToManyRelationship", new OneToManyRelationship
                    {
                        SchemaName = name, ReferencingEntity = table.Name, ReferencedEntity = target,
                        ReferencedAttribute = Entity(target)?.PrimaryIdAttribute ?? target + "id",
                    }))));
                return;
            }
            if (column.Choice is { } choice && !ChoiceExists(choice))
            {
                _rejections.Add($"Column '{where}': the choice '{choice}' is not a choice of the schema or of the org.");
                return;
            }
            var attribute = SchemaColumnTypes.ToDefinition(column);
            if (column.Calculated is not null || column.Rollup is not null || column.Formula is not null)
            {
                _computed.Add(Solution(CreateAttribute(table.Name, attribute)));
                return;
            }
            if (attribute is ImageColumn { IsPrimaryImage: true } image)
            {
                // IsPrimaryImage true is ignored on create when the table has another image column (Learn, "Update image
                // columns"): the column is made primary by an update right after its create.
                image.IsPrimaryImage = null;
                _columns.Add(Solution(CreateAttribute(table.Name, attribute)));
                _columns.Add(Solution(UpdateAttribute(table.Name, new ImageColumn { LogicalName = column.Name, IsPrimaryImage = true })));
                return;
            }
            _columns.Add(Solution(CreateAttribute(table.Name, attribute)));
        }

        /// <summary>Compares an existing column with its schema column: updates go to <paramref name="phase"/>, the rest are rejections.</summary>
        private void ExistingColumn(string table, SchemaColumn column, ColumnDefinition attribute, List<Request> phase)
        {
            var where = $"{table}.{column.Name}";
            var type = SchemaColumnTypes.TypeNameOf(attribute);
            if (type != column.Type)
            {
                // Read on the column as the read gave it (an emptied setting stays null); the type named last is the model type's wire
                // name, the name of the Web API type (S.2h3a, Decision 8).
                var actual = type ?? attribute.AttributeTypeName?.Value ?? attribute.AttributeType?.ToString() ?? SchemaColumnTypes.WireTypeName(attribute);
                _rejections.Add($"Column '{where}' is a {actual} column: its type cannot change to {column.Type}.");
                return;
            }
            if (column.SchemaName is { } schemaName && schemaName != (attribute.SchemaName ?? attribute.LogicalName))
                _rejections.Add($"Column '{where}': the SchemaName cannot change from '{attribute.SchemaName}' to '{schemaName}'.");
            // A column is simple, calculated, rollup or formula from its creation (plan 2.12a ruling K4, plan 2.12b ruling R13, plan
            // 2.12c); a computed one's updates come last.
            var kind = KindOf(attribute);
            var wanted = column.Calculated is not null ? "calculated" : column.Rollup is not null ? "rollup"
                : column.Formula is not null ? "formula" : "simple";
            if (kind != wanted)
            {
                _rejections.Add($"Column '{where}' is a {kind} column: it cannot become a {wanted} column (the SourceType of a column cannot change).");
                return;
            }
            if (kind != "simple") phase = _computed;

            // A fresh column of the existing column's model type (S.2h3a, Decision 6), set only where a change is stated.
            var update = (ColumnDefinition)Activator.CreateInstance(attribute.GetType())!;
            update.LogicalName = attribute.LogicalName;
            var changed = false;
            if (Differs(column.Label, attribute.DisplayName))
            {
                update.DisplayName = SchemaColumnTypes.LabelOf(column.Label!);
                changed = true;
            }
            if (Differs(column.Description, attribute.Description))
            {
                update.Description = SchemaColumnTypes.LabelOf(column.Description!);
                changed = true;
            }

            // A formula is compared as the server stores it, without a leading '=' (plan 2.12c, ruling F2).
            if ((column.Calculated ?? column.Rollup ?? column.Formula) is { } written
                && (column.Formula is null ? written : FormulaColumnRules.Normalize(written)) is var formula
                && formula != ComputedColumnRules.FormulaOf(attribute))
            {
                update.SourceType = attribute.SourceType;
                ComputedColumnRules.SetFormula(update, formula);
                changed = true;
            }

            List<SchemaOption> added = [];
            switch (attribute)
            {
                case TextColumn s:
                    if (column.MaxLength is { } stringLength && MaxLength(where, s.MaxLength ?? DefaultStringLength, stringLength))
                        (((TextColumn)update).MaxLength, changed) = (stringLength, true);
                    if (column.AutoNumberFormat is { } format && format != s.AutoNumberFormat)
                        (((TextColumn)update).AutoNumberFormat, changed) = (format, true);
                    break;
                case MemoColumn m when column.MaxLength is { } length:
                    if (m.MaxLength is not { } current || MaxLength(where, current, length)) (((MemoColumn)update).MaxLength, changed) = (length, true);
                    break;
                case DecimalColumn d when column.Precision is { } precision && precision != (d.Precision ?? DefaultPrecision):
                    _rejections.Add($"Column '{where}': the precision cannot change from {d.Precision ?? DefaultPrecision} to {precision}.");
                    break;
                case FileColumn f when column.MaxSizeInKB is { } size && size != (f.MaxSizeInKB ?? FileColumns.DefaultFileMaxSizeInKB):
                    (((FileColumn)update).MaxSizeInKB, changed) = (size, true);
                    break;
                case ImageColumn i:
                    var image = (ImageColumn)update;
                    if (column.MaxSizeInKB is { } imageSize && imageSize != (i.MaxSizeInKB ?? FileColumns.DefaultImageMaxSizeInKB))
                        (image.MaxSizeInKB, changed) = (imageSize, true);
                    if (column.CanStoreFullImage is { } full && full != (i.CanStoreFullImage ?? false)) (image.CanStoreFullImage, changed) = (full, true);
                    // Only true moves the flag; a column without primary keeps it until another image column takes it.
                    if (column.Primary == true && i.IsPrimaryImage != true) (image.IsPrimaryImage, changed) = (true, true);
                    break;
                case LookupColumn l when column.Type == SchemaColumnTypes.Lookup && l.Targets?.FirstOrDefault() != column.Target:
                    _rejections.Add($"Column '{where}': the lookup target cannot change from '{l.Targets?.FirstOrDefault() ?? "(none)"}' to '{column.Target}'.");
                    break;
                case ChoiceColumnBase e:
                    var global = e.OptionSet is { IsGlobal: true } bound ? bound.Name : null;
                    if (!string.Equals(global, column.Choice, StringComparison.OrdinalIgnoreCase))
                    {
                        _rejections.Add($"Column '{where}' uses {(global is null ? "its own options" : $"the choice '{global}'")}: "
                                        + $"it cannot change to {(column.Choice is null ? "its own options" : $"the choice '{column.Choice}'")}.");
                        break;
                    }
                    if (column.Options is null) break; // a global choice's options are the choice's
                    var (newOptions, relabelled) = CompareOptions(column.Options, e.OptionSet, $"option {where}");
                    added = newOptions;
                    if (relabelled.Count > 0)
                    {
                        ((ChoiceColumnBase)update).OptionSet = new ChoiceSet { Options = relabelled };
                        changed = true;
                    }
                    break;
            }
            if (changed) phase.Add(Solution(UpdateAttribute(table, update)));
            foreach (var option in added)
            {
                phase.Add(Solution(Message("InsertOptionValue", ("Label", SchemaColumnTypes.LabelOf(option.Label)),
                    ("EntityLogicalName", table), ("AttributeLogicalName", attribute.LogicalName), ("Value", option.Value))));
            }
        }

        /// <summary>True when <paramref name="requested"/> is larger; a smaller one is a rejection.</summary>
        private bool MaxLength(string where, int current, int requested)
        {
            if (requested < current)
                _rejections.Add($"Column '{where}': MaxLength cannot decrease (it is {current}, {requested} was requested).");
            return requested > current;
        }

        private void ExtraColumns(SchemaTable table, TableDefinition entity)
        {
            var named = table.Columns.Select(c => c.Name).Append(table.PrimaryName.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var attribute in CustomColumns(entity, _prefix).Where(a => !named.Contains(a.LogicalName!)))
                _extras.Add($"column {table.Name}.{attribute.LogicalName}");
            var relationships = desired.Tables.SelectMany(t => t.ManyToMany).Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var relationship in (entity.ManyToManyRelationships ?? [])
                         .Where(r => r.Entity1LogicalName == entity.LogicalName && HasPrefix(r.SchemaName) && !relationships.Contains(r.SchemaName!))
                         .OrderBy(r => r.SchemaName, StringComparer.Ordinal))
                _extras.Add($"relationship {relationship.SchemaName}");
        }

        // ---- many-to-many -------------------------------------------------------------------------------------------

        private void ManyToMany(SchemaTable table, SchemaManyToMany relationship)
        {
            var where = $"Relationship '{relationship.Name}' of table '{table.Name}'";
            var existing = tables.SelectMany(e => e.ManyToManyRelationships ?? [])
                .FirstOrDefault(r => string.Equals(r.SchemaName, relationship.Name, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (existing.Entity1LogicalName != table.Name || existing.Entity2LogicalName != relationship.With)
                    _rejections.Add($"{where}: it relates '{existing.Entity1LogicalName}' and '{existing.Entity2LogicalName}' in the org, "
                                    + $"it cannot change to '{table.Name}' and '{relationship.With}'.");
                return;
            }
            if (Entity(relationship.Name.ToLowerInvariant()) is { } taken)
            {
                if (taken.IsIntersect != true) _rejections.Add($"{where}: the table '{taken.LogicalName}' already exists in the org.");
                return; // the intersect table of a relationship the org lists elsewhere
            }
            if (!TableExists(relationship.With))
            {
                _rejections.Add($"{where}: '{relationship.With}' is not a table of the schema or of the org.");
                return;
            }
            _manyToMany.Add(Solution(Message("CreateManyToMany", ("IntersectEntitySchemaName", relationship.Name),
                ("ManyToManyRelationship", new ManyToManyRelationship
                {
                    SchemaName = relationship.Name, Entity1LogicalName = table.Name, Entity2LogicalName = relationship.With,
                }))));
        }

        // ---- helpers ------------------------------------------------------------------------------------------------

        /// <summary>The options of <paramref name="desiredOptions"/> that <paramref name="current"/> lacks and those it labels otherwise; the current ones not desired are extras.</summary>
        private (List<SchemaOption> Added, List<ChoiceOption> Relabelled) CompareOptions(IReadOnlyList<SchemaOption> desiredOptions,
            ChoiceSet? current, string extra)
        {
            var existing = current?.Options ?? [];
            var added = new List<SchemaOption>();
            var relabelled = new List<ChoiceOption>();
            foreach (var option in desiredOptions)
            {
                var match = existing.FirstOrDefault(o => o.Value == option.Value);
                if (match is null) added.Add(option);
                else if (Differs(option.Label, match.Label)) relabelled.Add(NewOption(option));
            }
            foreach (var option in existing.Where(o => o.Value is { } v && desiredOptions.All(d => d.Value != v)).OrderBy(o => o.Value))
                _extras.Add($"{extra}.{option.Value!.Value.ToString(CultureInfo.InvariantCulture)}");
            return (added, relabelled);
        }

        private static ChoiceOption NewOption(SchemaOption option) => new() { Label = SchemaColumnTypes.LabelOf(option.Label), Value = option.Value };

        /// <summary>
        /// "calculated" (<c>SourceType</c> 1), "rollup" (2), "formula" (3) or "simple", for the comparison and the texts of the
        /// rejections.
        /// </summary>
        private static string KindOf(ColumnDefinition attribute) =>
            attribute.SourceType == ComputedColumnRules.Calculated ? "calculated" : RollupColumns.IsRollup(attribute) ? "rollup"
            : attribute.SourceType == ComputedColumnRules.Formula ? "formula" : "simple";

        /// <summary>A desired label that differs from the current one in <see cref="SchemaColumnTypes.LanguageCode"/> (null: not compared).</summary>
        private static bool Differs(string? desiredText, LabelSet? current) =>
            desiredText is not null && !string.Equals(desiredText, SchemaColumnTypes.Text(current), StringComparison.Ordinal);

        /// <summary>
        /// The model request of the metadata message <paramref name="name"/> with <paramref name="parameters"/> in their order
        /// (S.2h3a, Decision 6).
        /// </summary>
        /// <remarks>
        /// The parameter order of the callers (<c>MergeLabels</c> false and <c>HasFeedback</c> false before the optional
        /// <c>SolutionUniqueName</c>, which <see cref="Solution"/> adds last) is today's pinned order (S.2h3a, Decision 6).
        /// </remarks>
        private static Request Message(string name, params (string Key, object? Value)[] parameters)
        {
            var request = new Request { Name = name };
            foreach (var (key, value) in parameters) request.Parameters[key] = value;
            return request;
        }

        private static Request CreateAttribute(string table, ColumnDefinition column) =>
            Message("CreateAttribute", ("Attribute", column), ("EntityName", table));

        private static Request UpdateAttribute(string table, ColumnDefinition column) =>
            Message("UpdateAttribute", ("Attribute", column), ("EntityName", table), ("MergeLabels", false));

        private Request Solution(Request request)
        {
            if (desired.Solution is { Length: > 0 } solution) request.Parameters["SolutionUniqueName"] = solution;
            return request;
        }

        private TableDefinition? Entity(string name) => tables.FirstOrDefault(e => e.LogicalName == name);

        private ChoiceSetBase? OptionSet(string name) =>
            choiceSets.FirstOrDefault(o => string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase));

        private bool TableExists(string name) => desired.Tables.Any(t => t.Name == name) || Entity(name) is not null;

        private bool ChoiceExists(string name) =>
            desired.Choices.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) || OptionSet(name) is ChoiceSet;

        private bool HasPrefix(string? name) => name is not null && name.StartsWith(_prefix, StringComparison.OrdinalIgnoreCase);

        private static TableOwnership Ownership(SchemaOwnership ownership) =>
            ownership == SchemaOwnership.Organization ? TableOwnership.OrganizationOwned : TableOwnership.UserOwned;

        private static string Describe(TableOwnership? ownership) => ownership switch
        {
            null or TableOwnership.UserOwned => "user",
            TableOwnership.OrganizationOwned => "organization",
            var other => other.Value.ToString(),
        };
    }

    /// <summary>
    /// The columns of <paramref name="table"/> a schema describes, on the model (S.2h3a, Decision 5):
    /// named with <paramref name="prefix"/>, other than the primary key and name and the columns the
    /// server generates (<see cref="SchemaColumnTypes.IsGenerated(TableDefinition, ColumnDefinition)"/>), by name.
    /// </summary>
    internal static IEnumerable<ColumnDefinition> CustomColumns(TableDefinition table, string prefix)
    {
        var primaryId = table.PrimaryIdAttribute ?? table.LogicalName + "id";
        return (table.Attributes ?? [])
            .Where(c => c.LogicalName is { } name && name.StartsWith(prefix, StringComparison.Ordinal)
                        && name != primaryId && name != table.PrimaryNameAttribute
                        && !SchemaColumnTypes.IsGenerated(table, c))
            .OrderBy(c => c.LogicalName, StringComparer.Ordinal);
    }
}
