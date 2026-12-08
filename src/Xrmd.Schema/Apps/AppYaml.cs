using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using R = Xrmd.Schema.SchemaYaml.DocumentReader;

namespace Xrmd.Schema.Apps;

/// <summary>Reads an app definition (<c>app.yaml</c>, X.15a) into an <see cref="AppDefinition"/>.</summary>
/// <remarks>
/// <code>
/// solution: { name: ProjectTracker, displayName: Project Tracker, version: 1.0.0.0,
///             publisher: { uniqueName: acme, displayName: Acme, prefix: ac, optionValuePrefix: 12000 } }
/// choices: [...]            # as in the schema YAML
/// tables:                   # as in the schema YAML, plus forms and views
///   - name: ac_project
///     columns: [...]
///     forms: { main: { tabs: [{ label: General, sections: [{ label: Details, columns: 2, fields: [ac_name] }] }] },
///              quickCreate: { fields: [ac_name] } }
///     views: [{ name: Active Projects, columns: [ac_name], filter: { statecode: active }, sort: [{ column: ac_name }] }]
/// roles: [{ name: Project Member, privileges: { ac_project: { read: organization } } }]
/// app: { name: ac_ProjectTracker, displayName: Project Tracker, roles: [Project Member],
///        navigation: [{ area: Work, groups: [{ group: Projects, items: [ac_project] }] }] }
/// </code>
/// The tables, columns and choices are read by <see cref="SchemaYaml"/>, restricted to what a built solution carries (string, memo,
/// int, decimal, money, bool, datetime, choice and lookup columns; no many-to-many, activity, elastic, calculated, rollup or formula).
/// Nothing is ignored and every cross-reference is checked, with the line and column of the offending item: a field of a form, a column
/// of a view (also its filter and sort), a subgrid's table, relationship and view, the lookup targets, the choices, the tables of the
/// roles and of the navigation, the roles of the app. A table with <c>existing: true</c> (X.15b) holds only new columns, forms and views;
/// what lives in the organization (the table, its other columns, lookup targets and subgrid relationships outside the definition, roles
/// the definition does not define) is recorded in <see cref="AppDefinition.References"/> for the online resolver instead of failing;
/// a typo in a table the definition creates is still an error. Keys of later formats are refused as not supported yet.
/// Every problem is an <see cref="AppDefinitionException"/>.
/// </remarks>
public static partial class AppYaml
{
    /// <summary>The standard tables a lookup, a role or the navigation can name (X.15a): the definition does not redefine them.</summary>
    private static readonly string[] StandardTables = ["account", "contact", "systemuser", "team", "businessunit"];

    /// <summary>
    /// The standard tables the catalog owns by the business (<c>prvReadSystemUser</c>, <c>prvReadTeam</c>, <c>prvReadBusinessUnit</c>:
    /// no Assign or Share privilege, no Basic depth). <c>account</c> and <c>contact</c> are user owned: every right, every depth.
    /// </summary>
    private static readonly string[] BusinessOwnedStandardTables = ["systemuser", "team", "businessunit"];

    /// <summary>The longest relationship SchemaName the server takes (<see cref="SchemaDiff"/> refuses a longer one).</summary>
    private const int MaxRelationshipName = 100;

    private static readonly string[] ColumnTypes = [SchemaColumnTypes.String, SchemaColumnTypes.Memo, SchemaColumnTypes.Int, SchemaColumnTypes.Decimal,
        SchemaColumnTypes.Money, SchemaColumnTypes.Bool, SchemaColumnTypes.DateTime, SchemaColumnTypes.Choice, SchemaColumnTypes.Lookup];

    private static readonly string[] DocumentKeys = ["solution", "choices", "tables", "roles", "app"];
    private static readonly string[] SolutionKeys = ["name", "displayName", "version", "publisher"];
    private static readonly string[] PublisherKeys = ["uniqueName", "displayName", "prefix", "optionValuePrefix"];
    private static readonly string[] FormsKeys = ["main", "quickCreate"];
    private static readonly string[] MainFormKeys = ["id", "tabs"];
    private static readonly string[] TabKeys = ["label", "sections"];
    private static readonly string[] SectionKeys = ["label", "columns", "fields", "subgrid"];
    private static readonly string[] SubgridKeys = ["table", "relationship", "view"];
    private static readonly string[] QuickCreateKeys = ["id", "fields"];
    private static readonly string[] ViewKeys = ["id", "name", "columns", "filter", "sort"];
    private static readonly string[] SortKeys = ["column", "descending"];
    private static readonly string[] Operators = ["eq", "ne", "in", "null", "not-null", "eq-userid"];
    private static readonly string[] RoleKeys = ["id", "name", "privileges"];
    private static readonly string[] PrivilegeKeys = ["create", "read", "write", "delete", "append", "appendTo", "assign", "share"];
    private static readonly string[] Depths = ["user", "businessUnit", "parentChildBusinessUnit", "organization"];
    private static readonly string[] AppKeys = ["name", "displayName", "roles", "navigation"];
    private static readonly string[] AreaKeys = ["area", "groups"];
    private static readonly string[] GroupKeys = ["group", "items"];

    // Keys of the formats for existing organizations (X.15b): read, then refused.
    private static readonly string[] FutureDocumentKeys = ["existing"];
    private static readonly string[] GeneratedViewIdKeys = ["quickFind", "lookup", "associated"];
    private static readonly string[] FutureTableKeys = ["manyToMany"];

    /// <summary>The keys of a table that are the organization's for an <c>existing: true</c> table (X.15b): the definition cannot redefine them.</summary>
    private static readonly string[] ExistingTableRefusedKeys =
        ["schemaName", "label", "pluralLabel", "description", "ownership", "tableType", "isActivity", "hasNotes", "hasActivities", "isValidForQueue", "primaryName"];

    /// <summary>The type of a column of an existing table that only the organization knows (<c>telephone1</c>): no offline check applies.</summary>
    private const string UnresolvedType = "unresolved";
    private static readonly string[] FutureColumnKeys = ["calculated", "rollup", "formula"];
    private static readonly string[] FutureAppKeys = ["lock", "dashboards"];

    /// <summary>The Microsoft publisher prefixes (the values of <c>Xrmd.Solution.MicrosoftPublisher</c>, copied: this project does not reference it).</summary>
    private static readonly string[] MicrosoftPrefixes = ["msdyn", "msdynce", "msdynmkt", "mspp", "adx"];

    /// <summary>
    /// The SchemaName of the one-to-many relationship a lookup column makes: <c>{table}_{column}_{target}</c>, the name <c>xrmd apply</c>
    /// gives it (<see cref="SchemaDiff"/>). The one place that states the rule: subgrid validation and the solution XML both use it.
    /// </summary>
    internal static string RelationshipName(string table, string column, string target) => $"{table}_{column}_{target}";

    /// <summary>Reads an app definition.</summary>
    /// <exception cref="AppDefinitionException">The text is not valid YAML or not a valid app definition (line and column of the problem).</exception>
    public static AppDefinition Read(string yaml)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(yaml));
        }
        catch (YamlException ex)
        {
            var inner = ex.InnerException is YamlException deeper ? deeper : ex;
            throw new AppDefinitionException(inner.Message, ex.Start.Line, ex.Start.Column, ex);
        }
        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is YamlScalarNode { Value: null or "" })
            throw new AppDefinitionException("The app definition is empty.", 1, 1);
        if (stream.Documents.Count > 1)
            throw Fail(stream.Documents[1].RootNode, "The app definition must be a single YAML document.");
        try
        {
            return new Reader().Read(stream.Documents[0].RootNode);
        }
        catch (SchemaFormatException ex) when (ex is not AppDefinitionException)
        {
            // The schema reader's refusals, with the same position.
            throw new AppDefinitionException(ex.Detail, ex.Line, ex.Column, ex);
        }
    }

    /// <summary>
    /// What is wrong with <paramref name="text"/> as the value of a filter on a column of <paramref name="type"/> (a schema column type, or
    /// <c>state</c> and <c>status</c>), or null: the one place that states the rules, for the reader and the resolver (the organization's columns).
    /// </summary>
    internal static string? FilterValueProblem(string type, string column, string text)
    {
        if (type is SchemaColumnTypes.Int or SchemaColumnTypes.Choice or "state" or "status"
            && !int.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out _))
            return $"the filter on '{column}' compares with a number, not '{text}'.";
        if (type == "bigint" && !long.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out _))
            return $"the filter on '{column}' compares with a number, not '{text}'.";
        if (type == "double" && !(double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)))
            return $"the filter on '{column}' compares with a number, not '{text}'.";
        if (type is SchemaColumnTypes.Decimal or SchemaColumnTypes.Money
            && !decimal.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign | System.Globalization.NumberStyles.AllowDecimalPoint | System.Globalization.NumberStyles.AllowExponent, System.Globalization.CultureInfo.InvariantCulture, out _))
            return $"the filter on '{column}' compares with a number, not '{text}'.";
        if (type == SchemaColumnTypes.Lookup && !Guid.TryParse(text, out _))
            return $"the filter on the lookup '{column}' compares with an id (a GUID), not '{text}'.";
        if (type == SchemaColumnTypes.Bool && text is not ("true" or "false"))
            return $"the filter on the yes/no column '{column}' compares with true or false, not '{text}'.";
        if (type == SchemaColumnTypes.DateTime && !IsoDate().IsMatch(text))
            return $"the filter on the date column '{column}' compares with an ISO date (2026-12-31 or 2026-12-31T08:00:00Z), not '{text}'.";
        return null;
    }

    private static AppDefinitionException Fail(YamlNode node, string message) => new(message, node.Start.Line, node.Start.Column);

    private static AppDefinitionException NotSupported(YamlNode node, string what) =>
        Fail(node, $"{what} is not supported in app definitions yet.");

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex UniqueNamePattern();

    [GeneratedRegex(@"\A[0-9]{4}-(0[1-9]|1[0-2])-(0[1-9]|[12][0-9]|3[01])(T([01][0-9]|2[0-3]):[0-5][0-9](:[0-5][0-9](\.[0-9]{1,7})?)?(Z|[+-]([01][0-9]|2[0-3]):[0-5][0-9])?)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex IsoDate();

    [GeneratedRegex(@"\A[0-9]{1,5}(\.[0-9]{1,5}){1,3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    /// <summary>A column a form or a view can use: its type (system columns: state, status, datetime, lookup) and its lookup target.</summary>
    private sealed record Col(string Type, string? Target);

    private sealed class Reader
    {
        private string _prefix = "";
        private readonly Dictionary<string, SchemaTable> _tables = new(StringComparer.Ordinal);
        private readonly Dictionary<string, YamlMappingNode> _tableNodes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, Col>> _columns = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<AppView>> _views = new(StringComparer.Ordinal);
        private readonly List<Action> _afterUi = [];
        private readonly HashSet<string> _existing = new(StringComparer.Ordinal);
        private readonly List<AppReference> _references = [];
        private readonly Dictionary<string, (int Line, int Column)> _positions = new(StringComparer.Ordinal);

        /// <summary>Who uses each given id (<c>id:</c>), by the id: a second use is an error at the second.</summary>
        private readonly Dictionary<Guid, string> _givenIds = [];

        /// <summary>The id an <c>id:</c> key gives <paramref name="component"/> (any <see cref="Guid.Parse(string)"/> form), or null without the key; each id is used once.</summary>
        private Guid? GivenId(YamlMappingNode map, string key, string component)
        {
            if (!map.Children.TryGetValue(new YamlScalarNode(key), out var node)) return null;
            var text = R.Text(node, key);
            if (text is null || !Guid.TryParse(text, out var id) || id == Guid.Empty)
                throw Fail(node, $"The {key} '{text}' of {component} is not a valid id (a GUID, not the empty one).");
            if (_givenIds.TryGetValue(id, out var user)) throw Fail(node, $"id '{id:D}' is already used by {user}");
            _givenIds[id] = component;
            return id;
        }

        private void Position(string key, YamlNode at) => _positions.TryAdd(key, ((int)at.Start.Line, (int)at.Start.Column));

        /// <summary>Records something the organization must resolve (<c>--profile</c>), once, at its first position.</summary>
        private void Reference(AppReferenceKind kind, string table, string name, YamlNode at)
        {
            if (_references.Any(r => r.Kind == kind && r.Table == table && r.Name == name)) return;
            _references.Add(new AppReference(kind, table, name, (int)at.Start.Line, (int)at.Start.Column));
        }

        public AppDefinition Read(YamlNode root)
        {
            var map = R.Mapping(root, "The app definition");
            foreach (var future in FutureDocumentKeys)
                if (KeyNode(map, future) is { } futureKey) throw NotSupported(futureKey, $"'{future}'");
            R.Keys(map, DocumentKeys, "the app definition");
            var solution = Solution(R.Required(map, "solution", "The app definition"));
            Position(AppPositions.Solution, R.Mapping(R.Required(map, "solution", "The app definition"), "The solution").Children[new YamlScalarNode("name")]);
            _prefix = solution.Publisher.Prefix;

            var hooks = new SchemaYaml.ReaderHooks
            {
                ExtraTableKeys = ["forms", "views", "existing", "ids"],
                AllowExistingTables = true,
                BeforeTable = RefuseTableFeatures,
                BeforeColumn = RefuseColumnFeatures,
                AfterTable = (table, node) =>
                {
                    _tables[table.Name] = table;
                    _tableNodes[table.Name] = (YamlMappingNode)node;
                    Position(AppPositions.Table(table.Name), ((YamlMappingNode)node).Children[new YamlScalarNode("name")]);
                    if (!IsExisting((YamlMappingNode)node)) return;
                    _existing.Add(table.Name);
                    // An existing table is an unresolved reference by itself: the organization says whether it is there.
                    Reference(AppReferenceKind.Table, table.Name, table.Name, ((YamlMappingNode)node).Children[new YamlScalarNode("name")]);
                },
            };
            var schema = new R(hooks).ReadBody(map, _prefix, solution.Name);
            Catalog();
            CheckReferences(schema);

            var ui = new Dictionary<string, AppTableUi>(StringComparer.Ordinal);
            foreach (var table in schema.Tables) ui[table.Name] = TableUi(table.Name, _tableNodes[table.Name]);
            foreach (var check in _afterUi) check();

            var roles = Roles(map);
            var app = App(R.Required(map, "app", "The app definition"), roles);
            return new AppDefinition(solution, schema, ui, roles, app, _existing, _references, _positions);
        }

        // ---------------------------------------------------------------- solution

        private static AppSolution Solution(YamlNode node)
        {
            var map = R.Mapping(node, "The solution");
            R.Keys(map, SolutionKeys, "the solution");
            var nameNode = R.Required(map, "name", "The solution");
            var name = R.Text(nameNode, "name")!;
            if (!UniqueNamePattern().IsMatch(name))
                throw Fail(nameNode, $"The solution name '{name}' is not valid: letters, digits and '_', starting with a letter, at most 64.");
            var displayName = R.Text(R.Required(map, "displayName", "The solution"), "displayName")!;
            var versionNode = R.Required(map, "version", "The solution");
            var version = R.Text(versionNode, "version")!;
            if (!VersionPattern().IsMatch(version))
                throw Fail(versionNode, $"The version '{version}' is not valid: 2 to 4 numbers separated by '.', such as 1.0.0.0.");
            return new AppSolution(name, displayName, version, Publisher(R.Required(map, "publisher", "The solution")));
        }

        private static AppPublisher Publisher(YamlNode node)
        {
            var map = R.Mapping(node, "The publisher");
            R.Keys(map, PublisherKeys, "the publisher");
            var uniqueNode = R.Required(map, "uniqueName", "The publisher");
            var unique = R.Text(uniqueNode, "uniqueName")!;
            var displayName = R.Text(R.Required(map, "displayName", "The publisher"), "displayName")!;
            var prefixNode = R.Required(map, "prefix", "The publisher");
            var prefix = R.Text(prefixNode, "prefix")!;
            var valueNode = R.Required(map, "optionValuePrefix", "The publisher");
            var value = R.Int(valueNode, "optionValuePrefix");
            // Microsoft's own publishers (Xrmd.Solution.MicrosoftPublisher): their solutions are not supported.
            if (MicrosoftPrefixes.Contains(prefix, StringComparer.OrdinalIgnoreCase))
                throw Fail(prefixNode, $"The publisher prefix '{prefix}' is one of Microsoft's own publishers, which xrmverse does not support.");
            if (unique.StartsWith("microsoft", StringComparison.OrdinalIgnoreCase) || string.Equals(unique, "dynamics365", StringComparison.OrdinalIgnoreCase))
                throw Fail(uniqueNode, $"The publisher '{unique}' is one of Microsoft's own publishers, which xrmverse does not support.");
            if (!UniqueNamePattern().IsMatch(unique))
                throw Fail(uniqueNode, $"The publisher name '{unique}' is not valid: letters, digits and '_', starting with a letter, at most 64.");
            if (!SchemaYaml.PrefixPattern().IsMatch(prefix))
                throw Fail(prefixNode, $"The publisher prefix '{prefix}' is not valid: 2 to 8 lowercase letters or digits, starting with a letter.");
            if (value is < 10000 or > 99999)
                throw Fail(valueNode, $"The optionValuePrefix {value} is not valid: 10000 to 99999.");
            return new AppPublisher(unique, displayName, prefix, value);
        }

        // ---------------------------------------------------------------- tables (the schema reader's hooks)

        private static bool IsExisting(YamlMappingNode map) => R.OptionalBool(map, "existing") == true;

        private static void RefuseTableFeatures(YamlMappingNode map, string name)
        {
            if (IsExisting(map))
                foreach (var key in ExistingTableRefusedKeys)
                    if (KeyNode(map, key) is { } redefined) throw Fail(redefined, $"An existing table cannot redefine '{key}' (table '{name}'): it is the organization's.");
            foreach (var key in FutureTableKeys)
                if (KeyNode(map, key) is { } node) throw NotSupported(node, $"'{key}' (table '{name}')");
            if (KeyNode(map, "isActivity") is { } activity && map.Children[activity] is YamlScalarNode { Value: "true" })
                throw NotSupported(activity, $"An activity table (table '{name}')");
            if (KeyNode(map, "tableType") is { } type && map.Children[type] is YamlScalarNode { Value: { } text }
                && string.Equals(text, "elastic", StringComparison.OrdinalIgnoreCase))
                throw NotSupported(map.Children[type], $"An elastic table (table '{name}')");
        }

        private static void RefuseColumnFeatures(YamlMappingNode map, string table, string name)
        {
            foreach (var key in FutureColumnKeys.Concat(["maxSizeInKB", "canStoreFullImage", "primary"]))
                if (KeyNode(map, key) is { } node) throw NotSupported(node, $"'{key}' (column '{table}.{name}')");
            if (map.Children.TryGetValue(new YamlScalarNode("type"), out var typeNode) && typeNode is YamlScalarNode { Value: { } type }
                && SchemaColumnTypes.IsKnown(type) && !ColumnTypes.Contains(type, StringComparer.Ordinal))
                throw NotSupported(typeNode, $"The column type '{type}' (column '{table}.{name}')");
        }

        private static YamlScalarNode? KeyNode(YamlMappingNode map, string key) =>
            map.Children.Keys.OfType<YamlScalarNode>().FirstOrDefault(k => k.Value == key);

        /// <summary>The columns a form or a view of each table can use: its own, its primary name and the system columns.</summary>
        private void Catalog()
        {
            foreach (var table in _tables.Values)
            {
                if (_existing.Contains(table.Name))
                {
                    // Only the columns the definition adds are known offline; any other column of the table is a reference.
                    _columns[table.Name] = table.Columns.ToDictionary(c => c.Name, c => new Col(c.Type, c.Target), StringComparer.Ordinal);
                    continue;
                }
                var columns = new Dictionary<string, Col>(StringComparer.Ordinal)
                {
                    [table.PrimaryName.Name] = new(SchemaColumnTypes.String, null),
                    ["statecode"] = new("state", null),
                    ["statuscode"] = new("status", null),
                    ["createdon"] = new(SchemaColumnTypes.DateTime, null),
                    ["modifiedon"] = new(SchemaColumnTypes.DateTime, null),
                    ["createdby"] = new(SchemaColumnTypes.Lookup, "systemuser"),
                    ["modifiedby"] = new(SchemaColumnTypes.Lookup, "systemuser"),
                };
                if (table.Ownership == SchemaOwnership.User) columns["ownerid"] = new(SchemaColumnTypes.Lookup, "systemuser");
                foreach (var column in table.Columns) columns[column.Name] = new(column.Type, column.Target);
                _columns[table.Name] = columns;
            }
        }

        private bool IsKnownTable(string name) => _tables.ContainsKey(name) || StandardTables.Contains(name, StringComparer.Ordinal);

        /// <summary>Lookup targets and choices of the columns, at their line.</summary>
        private void CheckReferences(SchemaDocument schema)
        {
            var choices = schema.Choices.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var table in schema.Tables)
            {
                foreach (var node in R.Sequence(_tableNodes[table.Name], "columns"))
                {
                    var map = (YamlMappingNode)node;
                    var name = R.Text(R.Required(map, "name", "A column"), "name")!;
                    Position(AppPositions.Column(table.Name, name), map.Children[new YamlScalarNode("name")]);
                    // A target outside the definition and the standard tables is a table of the organization (resolved with --profile).
                    if (KeyNode(map, "target") is { } targetKey && map.Children[targetKey] is YamlScalarNode { Value: { } target } targetNode && !IsKnownTable(target))
                        Reference(AppReferenceKind.LookupTarget, table.Name, target, targetNode);
                    if (KeyNode(map, "target") is { } lookupKey && map.Children[lookupKey] is YamlScalarNode { Value: { } lookupTarget }
                        && table.Columns.FirstOrDefault(c => c.Name == name)?.Type == SchemaColumnTypes.Lookup
                        && RelationshipName(table.Name, name, lookupTarget) is { Length: > MaxRelationshipName } tooLong)
                        throw Fail(map.Children[lookupKey], $"Column '{table.Name}.{name}': the relationship name '{tooLong}' is longer than {MaxRelationshipName} characters.");
                    if (KeyNode(map, "choice") is { } choiceKey && map.Children[choiceKey] is YamlScalarNode { Value: { } choice } choiceNode && !choices.Contains(choice))
                        throw Fail(choiceNode, $"The column '{table.Name}.{name}' uses the choice '{choice}', which is not defined in 'choices'.");
                }
            }
        }

        // ---------------------------------------------------------------- forms and views

        private AppTableUi TableUi(string table, YamlMappingNode map)
        {
            var views = new List<AppView>();
            _views[table] = views;
            AppForm? main = null;
            AppQuickCreate? quick = null;
            if (map.Children.TryGetValue(new YamlScalarNode("forms"), out var formsNode) && !R.IsNull(formsNode))
            {
                var forms = R.Mapping(formsNode, $"The forms of table '{table}'");
                R.Keys(forms, FormsKeys, $"the forms of table '{table}'");
                if (forms.Children.TryGetValue(new YamlScalarNode("main"), out var mainNode)) main = MainForm(mainNode, table);
                if (forms.Children.TryGetValue(new YamlScalarNode("quickCreate"), out var quickNode)) quick = QuickCreate(quickNode, table);
            }
            var viewNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in R.Sequence(map, "views"))
            {
                var view = View(node, table);
                if (!viewNames.Add(view.Name)) throw Fail(node, $"The view '{view.Name}' of table '{table}' is defined more than once.");
                views.Add(view);
            }

            return new AppTableUi(main, quick, views, GeneratedViewIds(map, table));
        }

        private AppGeneratedViewIds? GeneratedViewIds(YamlMappingNode map, string table)
        {
            if (!map.Children.TryGetValue(new YamlScalarNode("ids"), out var idsNode) || R.IsNull(idsNode)) return null;
            if (_existing.Contains(table)) throw Fail(idsNode, $"The table '{table}' exists in the organization and keeps its own quick find, lookup and associated views: it has no 'ids'.");
            var ids = R.Mapping(idsNode, $"The ids of table '{table}'");
            R.Keys(ids, GeneratedViewIdKeys, $"the ids of table '{table}'");
            return new AppGeneratedViewIds(
                GivenId(ids, "quickFind", $"view:{table}|quickfind"), GivenId(ids, "lookup", $"view:{table}|lookup"), GivenId(ids, "associated", $"view:{table}|associated"));
        }

        private AppForm MainForm(YamlNode node, string table)
        {
            var map = R.Mapping(node, $"The main form of table '{table}'");
            R.Keys(map, MainFormKeys, $"the main form of table '{table}'");
            var id = GivenId(map, "id", $"form:{table}|main");
            R.Required(map, "tabs", $"The main form of table '{table}'");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var tabs = new List<AppTab>();
            foreach (var tabNode in R.Sequence(map, "tabs"))
            {
                var tabMap = R.Mapping(tabNode, $"A tab of the main form of table '{table}'");
                R.Keys(tabMap, TabKeys, "a tab");
                var label = R.Text(R.Required(tabMap, "label", "A tab"), "label")!;
                R.Required(tabMap, "sections", $"The tab '{label}'");
                var sections = new List<AppSection>();
                foreach (var sectionNode in R.Sequence(tabMap, "sections")) sections.Add(Section(sectionNode, table, seen));
                if (sections.Count == 0) throw Fail(tabMap, $"The tab '{label}' of table '{table}' has no section.");
                tabs.Add(new AppTab(label, sections));
            }
            if (tabs.Count == 0) throw Fail(map, $"The main form of table '{table}' has no tab.");
            return new AppForm(tabs, id);
        }

        private AppSection Section(YamlNode node, string table, HashSet<string> seen)
        {
            var map = R.Mapping(node, "A section");
            R.Keys(map, SectionKeys, "a section");
            var label = R.Text(R.Required(map, "label", "A section"), "label")!;
            var columns = 1;
            if (map.Children.TryGetValue(new YamlScalarNode("columns"), out var columnsNode) && !R.IsNull(columnsNode))
            {
                columns = R.Int(columnsNode, "columns");
                if (columns is < 1 or > 4) throw Fail(columnsNode, $"The section '{label}': columns is 1 to 4 (it is {columns}).");
            }
            var hasFields = map.Children.ContainsKey(new YamlScalarNode("fields"));
            var hasSubgrid = map.Children.ContainsKey(new YamlScalarNode("subgrid"));
            if (hasFields && hasSubgrid) throw Fail(KeyNode(map, "subgrid")!, $"The section '{label}' has fields or a subgrid, not both.");
            if (!hasFields && !hasSubgrid) throw Fail(map, $"The section '{label}' needs fields or a subgrid.");
            if (hasSubgrid) return new AppSection(label, columns, [], Subgrid(map.Children[new YamlScalarNode("subgrid")], table));
            var fields = Fields(map.Children[new YamlScalarNode("fields")], table, $"The section '{label}'", seen);
            if (fields.Count == 0) throw Fail(map.Children[new YamlScalarNode("fields")], $"The section '{label}' has no field.");
            return new AppSection(label, columns, fields, null);
        }

        private AppSubgrid Subgrid(YamlNode node, string table)
        {
            var map = R.Mapping(node, "A subgrid");
            R.Keys(map, SubgridKeys, "a subgrid");
            var tableNode = R.Required(map, "table", "A subgrid");
            var relationshipNode = R.Required(map, "relationship", "A subgrid");
            var viewNode = R.Required(map, "view", "A subgrid");
            var subgrid = new AppSubgrid(R.Text(tableNode, "table")!, R.Text(relationshipNode, "relationship")!, R.Text(viewNode, "view")!);
            // The other tables and their views are known once every table is read.
            _afterUi.Add(() =>
            {
                if (!_tables.ContainsKey(subgrid.Table))
                {
                    // A table of the organization: its relationship to this table is the organization's too.
                    if (!StandardTables.Contains(subgrid.Table, StringComparer.Ordinal)) Reference(AppReferenceKind.Table, subgrid.Table, subgrid.Table, tableNode);
                    Reference(AppReferenceKind.Relationship, table, subgrid.Relationship, relationshipNode);
                    Reference(AppReferenceKind.View, subgrid.Table, subgrid.View, viewNode);
                    return;
                }
                var expected = Relationships(table, subgrid.Table);
                if (!expected.Contains(subgrid.Relationship, StringComparer.Ordinal))
                {
                    // Between two existing or new tables of the definition only a lookup of the definition makes a relationship (a typo is an
                    // error); when either table exists in the organization the relationship may be the organization's.
                    if (_existing.Contains(table) || _existing.Contains(subgrid.Table))
                        Reference(AppReferenceKind.Relationship, table, subgrid.Relationship, relationshipNode);
                    else if (expected.Count == 0)
                        throw Fail(relationshipNode, $"The table '{subgrid.Table}' has no lookup to '{table}', so the subgrid of table '{table}' has no relationship to use.");
                    else
                        throw Fail(relationshipNode, $"The relationship '{subgrid.Relationship}' does not relate '{subgrid.Table}' to '{table}' (a lookup of '{subgrid.Table}' to '{table}' makes {string.Join(" or ", expected.Select(e => $"'{e}'"))}).");
                }
                // An existing table may define new views and has the organization's too: a name the definition does not define is the
                // organization's to settle. A new table has only the definition's views.
                var defined = _views.TryGetValue(subgrid.Table, out var tableViews) && tableViews.Any(v => string.Equals(v.Name, subgrid.View, StringComparison.OrdinalIgnoreCase));
                if (defined) return;
                if (_existing.Contains(subgrid.Table)) Reference(AppReferenceKind.View, subgrid.Table, subgrid.View, viewNode);
                else throw Fail(viewNode, $"The subgrid of table '{table}' shows the view '{subgrid.View}', which is not a view of table '{subgrid.Table}'.");
            });
            return subgrid;
        }

        /// <summary>The names of the relationships the lookups of <paramref name="many"/> to <paramref name="one"/> make: <c>{many}_{column}_{one}</c> (as <c>xrmd apply</c>).</summary>
        private List<string> Relationships(string one, string many) =>
            _tables[many].Columns.Where(c => c.Type == SchemaColumnTypes.Lookup && c.Target == one).Select(c => RelationshipName(many, c.Name, one)).ToList();

        private AppQuickCreate QuickCreate(YamlNode node, string table)
        {
            var map = R.Mapping(node, $"The quick create form of table '{table}'");
            R.Keys(map, QuickCreateKeys, $"the quick create form of table '{table}'");
            var id = GivenId(map, "id", $"form:{table}|quickcreate");
            var fieldsNode = R.Required(map, "fields", $"The quick create form of table '{table}'");
            var fields = Fields(fieldsNode, table, $"The quick create form of table '{table}'", new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            if (fields.Count == 0) throw Fail(fieldsNode, $"The quick create form of table '{table}' has no field.");
            return new AppQuickCreate(fields, id);
        }

        private List<string> Fields(YamlNode node, string table, string where, HashSet<string> seen)
        {
            var fields = new List<string>();
            foreach (var item in Items(node, "fields"))
            {
                var name = ItemName(item, "field");
                Column(table, name, item, where);
                if (!seen.Add(name)) throw Fail(item, $"{where}: the field '{name}' is on the form more than once.");
                fields.Add(name);
            }
            return fields;
        }

        /// <summary>The name a list item (or a list-valued label) carries; an empty, <c>~</c> or <c>null</c> item is an error at the node.</summary>
        private static string ItemName(YamlNode node, string what) =>
            R.Text(node, what) is { } text && !string.IsNullOrWhiteSpace(text) ? text : throw Fail(node, $"A {what} item needs a name.");

        private static IEnumerable<YamlNode> Items(YamlNode node, string key) =>
            node as YamlSequenceNode ?? throw Fail(node, $"'{key}' must be a list.");

        private Col Column(string table, string name, YamlNode at, string where)
        {
            if (_columns[table].TryGetValue(name, out var column)) return column;
            if (!_existing.Contains(table)) throw Fail(at, $"{where}: '{name}' is not a column of table '{table}'.");
            // A column of an existing table the definition does not add: the organization has it or not (--profile).
            Reference(AppReferenceKind.Column, table, name, at);
            return new Col(UnresolvedType, null);
        }

        private AppView View(YamlNode node, string table)
        {
            var map = R.Mapping(node, $"A view of table '{table}'");
            R.Keys(map, ViewKeys, "a view");
            var name = R.Text(R.Required(map, "name", $"A view of table '{table}'"), "name")!;
            var where = $"The view '{name}' of table '{table}'";
            var id = GivenId(map, "id", $"view:{table}|{name}".ToLowerInvariant());
            var columnsNode = R.Required(map, "columns", where);
            var columns = new List<string>();
            foreach (var item in Items(columnsNode, "columns"))
            {
                var column = ItemName(item, "column");
                Column(table, column, item, where);
                if (columns.Contains(column, StringComparer.OrdinalIgnoreCase)) throw Fail(item, $"{where}: the column '{column}' is listed more than once.");
                columns.Add(column);
            }
            if (columns.Count == 0) throw Fail(columnsNode, $"{where} has no column.");

            var filter = new List<AppViewFilter>();
            if (map.Children.TryGetValue(new YamlScalarNode("filter"), out var filterNode) && !R.IsNull(filterNode))
                foreach (var (key, value) in R.Mapping(filterNode, "A filter").Children)
                    filter.Add(Filter(key, value, table, name, where));

            var sort = new List<AppSort>();
            if (map.Children.TryGetValue(new YamlScalarNode("sort"), out var sortNode) && !R.IsNull(sortNode))
                foreach (var item in Items(sortNode, "sort"))
                {
                    var sortMap = R.Mapping(item, "A sort");
                    R.Keys(sortMap, SortKeys, "a sort");
                    var columnNode = R.Required(sortMap, "column", "A sort");
                    var column = ItemName(columnNode, "column");
                    Column(table, column, columnNode, where);
                    sort.Add(new AppSort(column, R.OptionalBool(sortMap, "descending") ?? false));
                }
            return new AppView(name, columns, filter, sort, id);
        }

        private AppViewFilter Filter(YamlNode key, YamlNode value, string table, string view, string where)
        {
            var name = (key as YamlScalarNode)?.Value ?? throw Fail(key, "A filter column must be a name.");
            Position(AppPositions.Filter(table, view, name), key);
            var column = Column(table, name, key, where);
            string Value(YamlNode node)
            {
                var text = R.Text(node, name) ?? throw Fail(node, $"{where}: the filter on '{name}' needs a value.");
                if (FilterValueProblem(column.Type, name, text) is { } problem) throw Fail(node, $"{where}: {problem}");
                return text;
            }

            if (value is YamlScalarNode && !R.IsNull(value))
            {
                if (name != "statecode") return new AppViewFilter(name, "eq", [Value(value)]);
                return ((YamlScalarNode)value).Value switch
                {
                    "active" => new AppViewFilter(name, "eq", ["0"]),
                    "inactive" => new AppViewFilter(name, "eq", ["1"]),
                    var other => throw Fail(value, $"{where}: statecode is active or inactive (or a condition such as {{ eq: 0 }}), not '{other}'."),
                };
            }
            var map = R.Mapping(value, $"The filter on '{name}'");
            if (map.Children.Count != 1) throw Fail(map, $"{where}: the filter on '{name}' has exactly one operator ({string.Join(", ", Operators)}).");
            var (operatorKey, operand) = map.Children.Single();
            var op = (operatorKey as YamlScalarNode)?.Value;
            if (op is null || !Operators.Contains(op, StringComparer.Ordinal))
                throw Fail(operatorKey, $"{where}: unknown operator '{(operatorKey as YamlScalarNode)?.Value}' on '{name}' (allowed: {string.Join(", ", Operators)}).");
            switch (op)
            {
                case "eq" or "ne":
                    return new AppViewFilter(name, op, [Value(operand)]);
                case "in":
                    var values = Items(operand, "in").Select(Value).ToList();
                    return values.Count > 0 ? new AppViewFilter(name, op, values) : throw Fail(operand, $"{where}: 'in' on '{name}' needs at least one value.");
                default:
                    if (operand is not YamlScalarNode { Value: "true" }) throw Fail(operand, $"{where}: '{op}' on '{name}' takes true.");
                    if (op == "eq-userid" && column.Type != UnresolvedType && !(column.Type == SchemaColumnTypes.Lookup && column.Target == "systemuser"))
                        throw Fail(operatorKey, $"{where}: eq-userid applies to a lookup to systemuser (such as ownerid), not to '{name}'.");
                    return new AppViewFilter(name, op, []);
            }
        }

        // ---------------------------------------------------------------- roles and app

        private List<AppRole> Roles(YamlMappingNode root)
        {
            var roles = new List<AppRole>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in R.Sequence(root, "roles"))
            {
                var map = R.Mapping(node, "A role");
                R.Keys(map, RoleKeys, "a role");
                var name = R.Text(R.Required(map, "name", "A role"), "name")!;
                if (!names.Add(name)) throw Fail(node, $"The role '{name}' is defined more than once.");
                var id = GivenId(map, "id", $"role:{name}".ToLowerInvariant());
                var privileges = new Dictionary<string, AppPrivilege>(StringComparer.Ordinal);
                var privilegesNode = R.Required(map, "privileges", $"The role '{name}'");
                foreach (var (key, value) in R.Mapping(privilegesNode, $"The privileges of role '{name}'").Children)
                {
                    var table = (key as YamlScalarNode)?.Value ?? throw Fail(key, "A table name is expected.");
                    if (!IsKnownTable(table))
                        throw Fail(key, $"The role '{name}' has privileges on '{table}', which is neither a table of this definition nor one of the standard tables ({string.Join(", ", StandardTables)}).");
                    Position(AppPositions.Privilege(name, table), key);
                    privileges[table] = Privilege(value, name, table);
                }
                roles.Add(new AppRole(name, privileges, id));
            }
            return roles;
        }

        private AppPrivilege Privilege(YamlNode node, string role, string table)
        {
            var map = R.Mapping(node, $"The privileges of role '{role}' on '{table}'");
            R.Keys(map, [.. PrivilegeKeys, "all"], $"the privileges of role '{role}' on '{table}'");
            if (map.Children.Count == 0) throw Fail(map, $"The role '{role}' has no privilege on '{table}'.");
            // The resolver validates existing non-standard tables (rights and depths against the organization's ownership).
            // An existing table other than the five standard ones: its ownership (so the rights it has and the depths it allows) is the
            // organization's and unknown offline; the table is already a reference, and the resolver checks rights and depths against it.
            var organizationOwned = _tables.TryGetValue(table, out var definition) && !_existing.Contains(table) && definition.Ownership == SchemaOwnership.Organization;
            var businessOwned = BusinessOwnedStandardTables.Contains(table, StringComparer.Ordinal);
            // The catalog (PrivilegeCatalog.RowsOf): a table owned by the organization or the business has no Assign and Share privilege;
            // the organization-owned has the Global depth only, the business-owned every depth but Basic (user).
            var noAssignShare = organizationOwned || businessOwned;
            string Depth(YamlNode value, string privilege)
            {
                var depth = R.Text(value, privilege) ?? throw Fail(value, $"The privilege '{privilege}' needs a depth.");
                if (!Depths.Contains(depth, StringComparer.Ordinal))
                    throw Fail(value, $"The depth '{depth}' of '{privilege}' is not valid (allowed: {string.Join(", ", Depths)}).");
                if (organizationOwned && depth != "organization")
                    throw Fail(value, $"The table '{table}' is owned by the organization: its privileges have the depth organization, not '{depth}'.");
                if (businessOwned && depth == "user")
                    throw Fail(value, $"The table '{table}' is owned by the business: its privileges have the depth businessUnit, parentChildBusinessUnit or organization, not 'user'.");
                return depth;
            }

            if (KeyNode(map, "all") is { } all)
            {
                if (map.Children.Count > 1) throw Fail(all, $"The role '{role}' on '{table}': 'all' sets every privilege, so it stands alone.");
                var depth = Depth(map.Children[all], "all");
                return new AppPrivilege
                {
                    Create = depth, Read = depth, Write = depth, Delete = depth, Append = depth, AppendTo = depth,
                    Assign = noAssignShare ? null : depth, Share = noAssignShare ? null : depth, All = true,
                };
            }
            string? Get(string key)
            {
                if (!map.Children.TryGetValue(new YamlScalarNode(key), out var value)) return null;
                if (noAssignShare && key is "assign" or "share")
                    throw Fail(KeyNode(map, key)!, $"The table '{table}' is owned by the {(organizationOwned ? "organization" : "business")}: it has no '{key}' privilege (use 'all' for every privilege it has).");
                return Depth(value, key);
            }
            return new AppPrivilege
            {
                Create = Get("create"), Read = Get("read"), Write = Get("write"), Delete = Get("delete"),
                Append = Get("append"), AppendTo = Get("appendTo"), Assign = Get("assign"), Share = Get("share"),
            };
        }

        private AppModule App(YamlNode node, List<AppRole> roles)
        {
            var map = R.Mapping(node, "The app");
            foreach (var future in FutureAppKeys)
                if (KeyNode(map, future) is { } futureKey) throw NotSupported(futureKey, $"'{future}'");
            R.Keys(map, AppKeys, "the app");
            var nameNode = R.Required(map, "name", "The app");
            var name = R.Text(nameNode, "name")!;
            if (!UniqueNamePattern().IsMatch(name) || !name.StartsWith(_prefix + "_", StringComparison.OrdinalIgnoreCase) || name.Length == _prefix.Length + 1)
                throw Fail(nameNode, $"The app name '{name}' is not valid: letters, digits and '_', starting with the publisher prefix '{_prefix}_'.");
            var displayName = R.Text(R.Required(map, "displayName", "The app"), "displayName")!;

            var appRoles = new List<string>();
            if (map.Children.TryGetValue(new YamlScalarNode("roles"), out var rolesNode) && !R.IsNull(rolesNode))
                foreach (var item in Items(rolesNode, "roles"))
                {
                    var role = ItemName(item, "role");
                    if (appRoles.Contains(role, StringComparer.OrdinalIgnoreCase)) throw Fail(item, $"The app lists the role '{role}' more than once.");
                    // A role the definition does not define is a role of the organization (resolved with --profile).
                    if (!roles.Any(r => string.Equals(r.Name, role, StringComparison.OrdinalIgnoreCase))) Reference(AppReferenceKind.Role, "", role, item);
                    appRoles.Add(role);
                }

            var navigationNode = R.Required(map, "navigation", "The app");
            var areas = new List<AppArea>();
            foreach (var areaNode in Items(navigationNode, "navigation"))
            {
                var areaMap = R.Mapping(areaNode, "An area");
                R.Keys(areaMap, AreaKeys, "an area");
                var label = ItemName(R.Required(areaMap, "area", "An area"), "area");
                if (areas.Any(a => string.Equals(a.Label, label, StringComparison.OrdinalIgnoreCase))) throw Fail(areaNode, $"The area '{label}' is defined more than once.");
                var groups = new List<AppGroup>();
                foreach (var groupNode in Items(R.Required(areaMap, "groups", $"The area '{label}'"), "groups"))
                {
                    var groupMap = R.Mapping(groupNode, "A group");
                    R.Keys(groupMap, GroupKeys, "a group");
                    var groupLabel = ItemName(R.Required(groupMap, "group", "A group"), "group");
                    if (groups.Any(g => string.Equals(g.Label, groupLabel, StringComparison.OrdinalIgnoreCase))) throw Fail(groupNode, $"The group '{groupLabel}' of area '{label}' is defined more than once.");
                    var tables = new List<string>();
                    foreach (var item in Items(R.Required(groupMap, "items", $"The group '{groupLabel}'"), "items"))
                    {
                        if (item is not YamlScalarNode) throw NotSupported(item, "A navigation item other than a table");
                        var table = ItemName(item, "navigation table");
                        if (!IsKnownTable(table))
                            throw Fail(item, $"The navigation item '{table}' is neither a table of this definition nor one of the standard tables ({string.Join(", ", StandardTables)}).");
                        if (tables.Contains(table, StringComparer.OrdinalIgnoreCase)) throw Fail(item, $"The table '{table}' is in the group '{groupLabel}' more than once.");
                        tables.Add(table);
                    }
                    if (tables.Count == 0) throw Fail(groupMap, $"The group '{groupLabel}' has no item.");
                    groups.Add(new AppGroup(groupLabel, tables));
                }
                if (groups.Count == 0) throw Fail(areaMap, $"The area '{label}' has no group.");
                areas.Add(new AppArea(label, groups));
            }
            if (areas.Count == 0) throw Fail(navigationNode, "The app has no navigation area.");
            return new AppModule(name, displayName, appRoles, areas);
        }
    }
}
