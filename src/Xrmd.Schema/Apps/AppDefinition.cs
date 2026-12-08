namespace Xrmd.Schema.Apps;

/// <summary>
/// An app definition (<c>app.yaml</c>, X.15a): one solution with its tables (the schema model), the forms and views of each table,
/// the security roles and the model-driven app. Read by <see cref="AppYaml"/>, which has checked every cross-reference.
/// </summary>
/// <param name="Solution">The solution and its publisher.</param>
/// <param name="Schema">Choices and tables (the schema YAML model); <see cref="SchemaDocument.Publisher"/> is the publisher prefix.</param>
/// <param name="Ui">The forms and views of every table of <paramref name="Schema"/>, by table logical name.</param>
/// <param name="Roles">The security roles.</param>
/// <param name="App">The model-driven app.</param>
/// <param name="ExistingTables">The tables declared <c>existing: true</c> (X.15b): <paramref name="Schema"/> holds only their new columns.</param>
/// <param name="References">What the definition names and the reader cannot resolve offline, once each at its first line; empty for an offline definition.</param>
/// <param name="Positions">Where the reader found tables, columns, filters and privileges (see <see cref="AppPositions"/>), for the resolver's errors; null when the definition was not read from text.</param>
public sealed record AppDefinition(
    AppSolution Solution,
    SchemaDocument Schema,
    IReadOnlyDictionary<string, AppTableUi> Ui,
    IReadOnlyList<AppRole> Roles,
    AppModule App,
    IReadOnlySet<string> ExistingTables,
    IReadOnlyList<AppReference> References,
    IReadOnlyDictionary<string, (int Line, int Column)>? Positions = null)
{
    /// <summary>A definition without existing tables or references (everything resolved offline, as in X.15a).</summary>
    public AppDefinition(AppSolution solution, SchemaDocument schema, IReadOnlyDictionary<string, AppTableUi> ui, IReadOnlyList<AppRole> roles, AppModule app)
        : this(solution, schema, ui, roles, app, new HashSet<string>(StringComparer.Ordinal), [], null)
    {
    }
}

/// <summary>The keys of <see cref="AppDefinition.Positions"/>: one per thing the resolver can refuse that is not an <see cref="AppReference"/>.</summary>
internal static class AppPositions
{
    public const string Solution = "solution";

    public static string Table(string table) => $"table:{table}";

    public static string Column(string table, string column) => $"column:{table}.{column}";

    public static string Filter(string table, string view, string column) => $"filter:{table}|{view}|{column}";

    public static string Privilege(string role, string table) => $"privilege:{role}|{table}";
}

/// <summary>The solution (<c>solution:</c>).</summary>
public sealed record AppSolution(string Name, string DisplayName, string Version, AppPublisher Publisher);

/// <summary>The publisher of the solution; <see cref="Prefix"/> starts every table and column name.</summary>
public sealed record AppPublisher(string UniqueName, string DisplayName, string Prefix, int OptionValuePrefix);

/// <summary>The forms and views of one table (<c>forms:</c>, <c>views:</c>); the first view is the default.</summary>
/// <param name="GeneratedViewIds">The given ids of the generated quick find, lookup and associated views (<c>ids:</c>); null when the table has no <c>ids:</c>.</param>
public sealed record AppTableUi(AppForm? Main, AppQuickCreate? QuickCreate, IReadOnlyList<AppView> Views, AppGeneratedViewIds? GeneratedViewIds = null);

/// <summary>The given ids of the three generated views of a table (<c>ids: { quickFind, lookup, associated }</c>); null: the name-based id (<see cref="AppIds.Of"/>).</summary>
public sealed record AppGeneratedViewIds(Guid? QuickFind, Guid? Lookup, Guid? Associated);

/// <summary>A main form; <paramref name="Id"/> is the given form id (<c>id:</c>), null for the name-based one.</summary>
public sealed record AppForm(IReadOnlyList<AppTab> Tabs, Guid? Id = null);

public sealed record AppTab(string Label, IReadOnlyList<AppSection> Sections);

/// <summary>A section: columns of fields, or a subgrid (never both).</summary>
public sealed record AppSection(string Label, int Columns, IReadOnlyList<string> Fields, AppSubgrid? Subgrid);

/// <summary>A subgrid of the rows of <see cref="Table"/> related by <see cref="Relationship"/>, shown with the view <see cref="View"/>.</summary>
public sealed record AppSubgrid(string Table, string Relationship, string View);

/// <summary>The quick create form; <paramref name="Id"/> is the given form id (<c>id:</c>), null for the name-based one.</summary>
public sealed record AppQuickCreate(IReadOnlyList<string> Fields, Guid? Id = null);

/// <summary>A public view; <paramref name="Id"/> is the given view id (<c>id:</c>), null for the name-based one.</summary>
public sealed record AppView(string Name, IReadOnlyList<string> Columns, IReadOnlyList<AppViewFilter> Filter, IReadOnlyList<AppSort> Sort, Guid? Id = null);

/// <summary>
/// One condition of a view; the conditions of a view are all required. <see cref="Operator"/> is <c>eq</c>, <c>ne</c>, <c>in</c>,
/// <c>null</c>, <c>not-null</c> or <c>eq-userid</c>; <c>statecode: active|inactive</c> is read as <c>eq 0|1</c>.
/// </summary>
public sealed record AppViewFilter(string Column, string Operator, IReadOnlyList<string> Values);

public sealed record AppSort(string Column, bool Descending);

/// <summary>A security role: the privileges by table logical name; <paramref name="Id"/> is the given role id (<c>id:</c>), null for the name-based one.</summary>
public sealed record AppRole(string Name, IReadOnlyDictionary<string, AppPrivilege> Privileges, Guid? Id = null);

/// <summary>
/// The depth of each privilege on a table: <c>user</c>, <c>businessUnit</c>, <c>parentChildBusinessUnit</c> or <c>organization</c>;
/// null: the role does not have it.
/// </summary>
public sealed record AppPrivilege
{
    public string? Create { get; init; }

    public string? Read { get; init; }

    public string? Write { get; init; }

    public string? Delete { get; init; }

    public string? Append { get; init; }

    public string? AppendTo { get; init; }

    public string? Assign { get; init; }

    public string? Share { get; init; }

    /// <summary>Written as <c>all: depth</c> (every privilege the table has); the resolver drops Assign and Share only for these.</summary>
    public bool All { get; init; }
}

/// <summary>The model-driven app: its unique name (the identity of the app module and its site map, as in the solution), the roles that see it and its navigation.</summary>
public sealed record AppModule(string Name, string DisplayName, IReadOnlyList<string> Roles, IReadOnlyList<AppArea> Navigation);

public sealed record AppArea(string Label, IReadOnlyList<AppGroup> Groups);

public sealed record AppGroup(string Label, IReadOnlyList<string> Tables);
