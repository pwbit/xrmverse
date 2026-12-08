using System.Text.RegularExpressions;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Schema.Apps;

/// <summary>What <c>describe --sync</c> does with a component (see <see cref="AppSync.Plan"/>).</summary>
public enum AppSyncAction
{
    /// <summary>The organization and the build of app.yaml are equal.</summary>
    InStep,

    /// <summary>Changed only in the organization: the described component replaces the definition's (or, deleted, is removed from it).</summary>
    Pull,

    /// <summary>Changed only in app.yaml: left for <c>build --import</c>.</summary>
    Push,

    /// <summary>Changed on both sides (or without a baseline, or in a way the definition cannot hold): neither side is written.</summary>
    Conflict,
}

/// <summary>One component of a sync plan: its key (see <see cref="AppComponents"/>), the action, and a detail for a push or a conflict.</summary>
public sealed record AppSyncItem(string Component, AppSyncAction Action, string? Detail);

/// <summary>The three-way plan of <c>describe --sync</c>, one item per component key, ordinal order.</summary>
public sealed record AppSyncPlan(IReadOnlyList<AppSyncItem> Items);

/// <summary>
/// The two-way sync of an app definition with an organization (X.15c, <c>xrmd solution describe --sync</c>): a three-way comparison per
/// component of the organization (O), the build of app.yaml (Y) and app.lock (L), and the merge of the components pulled from the
/// organization into the definition.
/// </summary>
/// <remarks>
/// <para>The decision, per key: O = Y, in step; O ≠ L and Y = L, pull; Y ≠ L and O = L, push; otherwise a conflict. Without a lock every
/// O ≠ Y is a conflict. A pull of a component the organization has but the describer cannot hold (kept, a generated view the build
/// rewrites, an app or site map deleted) is a conflict too, and so is a pull whose container or contained part is a push or a conflict (see
/// <see cref="Hold"/>): a pull never writes the side of a component that is not pulled. A component only in the organization that the
/// definition never held (absent from Y and from L) and that the describer keeps is not part of the definition at all: it is left out of
/// the plan, as <c>describe</c> leaves it out of app.yaml, and an import never deletes it.</para>
/// <para>The merge replaces, adds or removes the pulled components by key and leaves every other one as it is, so the canonical YAML of the
/// rest does not change. Ids come from the described component (a view renamed in the web admin keeps its <c>id:</c>, so the next import
/// updates it instead of copying it).</para>
/// </remarks>
public static class AppSync
{
    /// <summary>The detail of a pull the definition cannot hold.</summary>
    public const string CannotHold = "changed in the organization in a way the definition cannot hold";

    private static readonly Regex IdSuffix = new("#(?<id>[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})(~[0-9]+)?$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The digests of both sides as <c>build --diff</c> and <c>build --import</c> compute them: the organization's export normalized against the
    /// build of <paramref name="resolved"/> (<see cref="AppExportNormalizer.Export"/>), and the build itself (<see cref="AppExportNormalizer.Built"/>).
    /// </summary>
    public static (IReadOnlyDictionary<string, string> Organization, IReadOnlyDictionary<string, string> Definition) Sides(SourceFiles export, ResolvedApp resolved)
    {
        ArgumentNullException.ThrowIfNull(export);
        ArgumentNullException.ThrowIfNull(resolved);
        var built = AppSolutionBuilder.Folder(resolved);
        return (AppComponents.Digests(AppExportNormalizer.Export(export, built, resolved)), AppComponents.Digests(AppExportNormalizer.Built(built)));
    }

    /// <summary>The plan for every key of <paramref name="org"/>, <paramref name="yaml"/> and the lock (see the class remarks).</summary>
    public static AppSyncPlan Plan(IReadOnlyDictionary<string, string> org, IReadOnlyDictionary<string, string> yaml, AppLock? lockFile, AppDescription described)
    {
        ArgumentNullException.ThrowIfNull(org);
        ArgumentNullException.ThrowIfNull(yaml);
        ArgumentNullException.ThrowIfNull(described);
        var keys = new SortedSet<string>(org.Keys, StringComparer.Ordinal);
        keys.UnionWith(yaml.Keys);
        if (lockFile is not null) keys.UnionWith(lockFile.Components.Keys);
        var kept = described.Kept.GroupBy(k => k.Component, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Reason, StringComparer.Ordinal);
        var rewritten = described.Rewritten.ToHashSet(StringComparer.Ordinal);
        var items = new List<AppSyncItem>();
        foreach (var key in keys)
        {
            var o = org.GetValueOrDefault(key);
            var y = yaml.GetValueOrDefault(key);
            var l = lockFile?.Components.GetValueOrDefault(key);
            if (o == y)
            {
                items.Add(new AppSyncItem(key, AppSyncAction.InStep, null));
                continue;
            }
            var holds = o is not null && !kept.ContainsKey(key) && !rewritten.Contains(key) && Find(described.Definition, key) is not null;
            // Only in the organization, never in the definition: what describe leaves out of app.yaml.
            if (o is not null && y is null && l is null && !holds) continue;
            if (lockFile is null)
            {
                items.Add(new AppSyncItem(key, AppSyncAction.Conflict,
                    $"no app.lock: nothing tells which side changed (organization: {Has(o)}, app.yaml: {Has(y)}); run `solution build --import` or resolve it by hand"));
                continue;
            }
            if (o != l && y == l)
            {
                if (o is not null && !holds)
                    items.Add(new AppSyncItem(key, AppSyncAction.Conflict, CannotHold + (kept.TryGetValue(key, out var reason) ? $" ({reason})"
                        : rewritten.Contains(key) ? " (the build writes this generated view differently)" : "")));
                else if (o is null && (key.StartsWith("app:", StringComparison.Ordinal) || key.StartsWith("sitemap:", StringComparison.Ordinal)))
                    items.Add(new AppSyncItem(key, AppSyncAction.Conflict, CannotHold + " (deleted in the organization: a definition has one app)"));
                else
                    items.Add(new AppSyncItem(key, AppSyncAction.Pull, o is null ? "deleted in the organization" : l is null ? "added in the organization" : "changed in the organization"));
            }
            else if (y != l && o == l)
                items.Add(new AppSyncItem(key, AppSyncAction.Push, y is null
                    ? "deleted in app.yaml: an import never deletes, so it stays in the organization until it is deleted there"
                    : $"{Side(l, y)} in app.yaml: left for build --import"));
            else
                items.Add(new AppSyncItem(key, AppSyncAction.Conflict, $"{Side(l, o)} in the organization and {Side(l, y)} in app.yaml since the last import"));
        }
        return new AppSyncPlan(Hold(items));
    }

    /// <summary>
    /// The pulls that would write the definition's side of a push or a conflict, turned into conflicts: a pull whose container (the table
    /// of a column, form or view; the app of a site map, and the other app keys of a definition that has one app) or a part it contains is
    /// a push or a conflict. A merge applies pulls by key, so a pulled table deletion would remove a conflicting column with it, a pulled
    /// column would add back a table deleted in app.yaml, a pulled app rename would replace the conflicting old app. Repeated to a fixed
    /// point, as a pull turned into a conflict holds the pulls that depend on it.
    /// </summary>
    private static List<AppSyncItem> Hold(List<AppSyncItem> items)
    {
        var keys = items.Select(i => Parse(i.Component)).ToList();
        bool changed;
        do
        {
            changed = false;
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i].Action != AppSyncAction.Pull) continue;
                for (var j = 0; j < items.Count; j++)
                {
                    if (i == j || items[j].Action is not (AppSyncAction.Push or AppSyncAction.Conflict) || !Related(keys[i], keys[j])) continue;
                    items[i] = items[i] with
                    {
                        Action = AppSyncAction.Conflict,
                        Detail = $"depends on {items[j].Component}, which is a {(items[j].Action == AppSyncAction.Push ? "push" : "conflict")}",
                    };
                    changed = true;
                    break;
                }
            }
        }
        while (changed);
        return items;
    }

    private static bool IsTablePart(string kind) => kind is "column" or "form" or "view" or "generated-view";

    private static bool IsAppPart(string kind) => kind is "app" or "sitemap";

    /// <summary>Whether <paramref name="a"/> and <paramref name="b"/> are a container and a part of it (a table and its parts, the app and its site map).</summary>
    private static bool Related(Key a, Key b) =>
        (a.Kind == "table" && IsTablePart(b.Kind) || IsTablePart(a.Kind) && b.Kind == "table") && a.Table.Length > 0 && a.Table == b.Table
        || IsAppPart(a.Kind) && IsAppPart(b.Kind);

    private static string Has(string? digest) => digest is null ? "absent" : "present";

    private static string Side(string? before, string? after) => before is null ? "added" : after is null ? "deleted" : "changed";

    /// <summary>
    /// <paramref name="current"/> with the pulled components of <paramref name="plan"/> taken from <paramref name="described"/> (replaced, added
    /// or, absent from it, removed), by key; every other component as it is. Pulls are applied before removals, so a view renamed in the
    /// organization (its old key removed, its new key added, the same id) replaces the definition's view in place.
    /// </summary>
    public static AppDefinition Merge(AppDefinition current, AppDescription described, AppSyncPlan plan)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(described);
        ArgumentNullException.ThrowIfNull(plan);
        var pulled = plan.Items.Where(i => i.Action == AppSyncAction.Pull).Select(i => Parse(i.Component)).ToList();
        if (pulled.Count == 0) return current;
        var merge = new Merger(current, described.Definition);
        foreach (var key in pulled.Where(k => Find(described.Definition, k) is not null).OrderBy(k => Rank(k.Kind)).ThenBy(k => k.Text, StringComparer.Ordinal))
            merge.Put(key);
        foreach (var key in pulled.Where(k => Find(described.Definition, k) is null).OrderByDescending(k => Rank(k.Kind)).ThenBy(k => k.Text, StringComparer.Ordinal))
            merge.Remove(key);
        return merge.Result();
    }

    private static int Rank(string kind) => kind switch
    {
        "choice" => 0,
        "table" => 1,
        "column" => 2,
        "form" => 3,
        "generated-view" => 4,
        "view" => 5,
        "role" => 6,
        "app" => 7,
        "sitemap" => 8,
        _ => 9,
    };

    // ---------------------------------------------------------------- keys

    /// <summary>A component key taken apart: its kind, its table (for table parts), its name and the id of a colliding key (<c>#{id}</c>).</summary>
    private sealed record Key(string Text, string Kind, string Table, string Name, Guid? Id, bool Unknown);

    private static Key Parse(string text)
    {
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0) return new Key(text, "", "", "", null, true);
        var kind = text[..colon];
        var rest = text[(colon + 1)..];
        Guid? id = null;
        if (IdSuffix.Match(rest) is { Success: true } match)
        {
            id = Guid.Parse(match.Groups["id"].Value);
            rest = rest[..match.Index];
        }
        switch (kind)
        {
            case "column":
            {
                var dot = rest.IndexOf('.', StringComparison.Ordinal);
                return dot < 0 ? new Key(text, kind, rest, "", id, true) : new Key(text, kind, rest[..dot], rest[(dot + 1)..], id, false);
            }
            case "form" or "view" or "generated-view":
            {
                var bar = rest.IndexOf('|', StringComparison.Ordinal);
                return bar < 0 ? new Key(text, kind, rest, "", id, true) : new Key(text, kind, rest[..bar], rest[(bar + 1)..], id, false);
            }
            case "choice" or "table" or "app" or "sitemap":
                // Their colliding keys carry a file name, not an id: the definition cannot hold a second one.
                return new Key(text, kind, kind == "table" ? rest : "", rest, id, id is not null || rest.Contains('#', StringComparison.Ordinal));
            case "role":
                return new Key(text, kind, "", rest, id, false);
            default:
                return new Key(text, kind, "", rest, id, true);
        }
    }

    private static object? Find(AppDefinition d, string key) => Find(d, Parse(key));

    /// <summary>The part of <paramref name="d"/> that the component <paramref name="k"/> is built from, or null when it has none.</summary>
    private static object? Find(AppDefinition d, Key k)
    {
        if (k.Unknown) return null;
        var prefix = d.Solution.Publisher.Prefix;
        var table = TableOf(d.Schema.Tables, k.Table);
        switch (k.Kind)
        {
            case "choice":
                return d.Schema.Choices.FirstOrDefault(c => Lower(c.Name) == k.Name);
            case "table":
                return table;
            case "column":
                if (table is null) return null;
                return (object?)table.Columns.FirstOrDefault(c => Lower(c.Name) == k.Name)
                       ?? (!d.ExistingTables.Contains(table.Name) && Lower(table.PrimaryName.Name) == k.Name ? table.PrimaryName : null);
            case "form":
            {
                if (k.Id is not null || table is null) return null;
                var ui = UiOf(d.Ui, table.Name);
                return k.Name switch { "main" => ui?.Main, "quickcreate" => ui?.QuickCreate, _ => null };
            }
            case "generated-view":
                return k.Id is null && table is not null && !d.ExistingTables.Contains(table.Name) && k.Name is "quickfind" or "lookup" or "associated" ? table : null;
            case "view":
                return table is null ? null : Pick(UiOf(d.Ui, table.Name)?.Views ?? [], v => v.Name, v => ViewId(prefix, table.Name, v), k);
            case "role":
                return Pick(d.Roles, r => r.Name, r => AppIds.Resolve(r.Id, prefix, "role", r.Name), k);
            case "app" or "sitemap":
                return Lower(d.App.Name) == k.Name ? d.App : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// The item a key names: by id for a colliding key, otherwise by lower-case name, the first in id order when several share it (as
    /// <see cref="AppComponents"/> gives the plain key to the first).
    /// </summary>
    private static T? Pick<T>(IEnumerable<T> items, Func<T, string> name, Func<T, Guid> id, Key k) where T : class =>
        k.Id is { } wanted
            ? items.FirstOrDefault(i => id(i) == wanted)
            : items.Where(i => Lower(name(i)) == k.Name).OrderBy(i => id(i).ToString("D"), StringComparer.Ordinal).FirstOrDefault();

    private static Guid ViewId(string prefix, string table, AppView v) => AppIds.Resolve(v.Id, prefix, "view", $"{table}|{v.Name}");

    private static SchemaTable? TableOf(IEnumerable<SchemaTable> tables, string name) => tables.FirstOrDefault(t => Lower(t.Name) == name);

    private static AppTableUi? UiOf(IReadOnlyDictionary<string, AppTableUi> ui, string table) =>
        ui.TryGetValue(table, out var found) ? found : ui.FirstOrDefault(p => string.Equals(p.Key, table, StringComparison.OrdinalIgnoreCase)).Value;

    private static string Lower(string? text) => (text ?? "").ToLowerInvariant();

    // ---------------------------------------------------------------- the merge

    /// <summary>A working copy of a definition that the pulled components are put into and removed from.</summary>
    private sealed class Merger
    {
        private readonly AppDefinition _current;
        private readonly AppDefinition _described;
        private readonly string _prefix;
        private readonly List<SchemaChoice> _choices;
        private readonly List<SchemaTable> _tables;
        private readonly HashSet<string> _existing;
        private readonly Dictionary<string, AppTableUi> _ui;
        private readonly List<AppRole> _roles;
        private AppModule _app;
        private readonly HashSet<Guid> _placed = [];
        private readonly HashSet<string> _viewTables = new(StringComparer.Ordinal);

        public Merger(AppDefinition current, AppDefinition described)
        {
            _current = current;
            _described = described;
            _prefix = current.Solution.Publisher.Prefix;
            _choices = [.. current.Schema.Choices];
            _tables = current.Schema.Tables.Select(Clone).ToList();
            _existing = new HashSet<string>(current.ExistingTables, StringComparer.Ordinal);
            _ui = new Dictionary<string, AppTableUi>(current.Ui, StringComparer.Ordinal);
            _roles = [.. current.Roles];
            _app = current.App;
        }

        private AppDefinition Working => _current with
        {
            Schema = new SchemaDocument { Publisher = _current.Schema.Publisher, Solution = _current.Schema.Solution, Choices = _choices, Tables = _tables },
            Ui = _ui,
            Roles = _roles,
            App = _app,
            ExistingTables = _existing,
        };

        public void Put(Key k)
        {
            var source = Find(_described, k)!;
            switch (k.Kind)
            {
                case "choice":
                    Replace(_choices, (SchemaChoice)source, c => Lower(c.Name) == k.Name);
                    break;
                case "table":
                {
                    var wanted = (SchemaTable)source;
                    var index = _tables.FindIndex(t => Lower(t.Name) == k.Name);
                    if (index < 0) _tables.Add(Shell(wanted));
                    else
                    {
                        var table = Clone(wanted);
                        table.Columns = [.. _tables[index].Columns];
                        table.ManyToMany = [.. _tables[index].ManyToMany];
                        if (!_described.ExistingTables.Contains(wanted.Name) && !_existing.Contains(_tables[index].Name)) table.PrimaryName = _tables[index].PrimaryName;
                        _tables[index] = table;
                    }
                    if (_described.ExistingTables.Contains(wanted.Name)) _existing.Add(wanted.Name);
                    else _existing.Remove(wanted.Name);
                    break;
                }
                case "column":
                {
                    var table = Ensure(k.Table);
                    if (source is SchemaPrimaryName primary) table.PrimaryName = primary;
                    else Replace(table.Columns, (SchemaColumn)source, c => Lower(c.Name) == k.Name);
                    break;
                }
                case "form":
                {
                    var table = Ensure(k.Table);
                    var ui = Ui(table.Name);
                    _ui[table.Name] = k.Name == "main" ? ui with { Main = (AppForm)source } : ui with { QuickCreate = (AppQuickCreate)source };
                    break;
                }
                case "generated-view":
                {
                    var table = Ensure(k.Table);
                    var ui = Ui(table.Name);
                    var given = UiOf(_described.Ui, table.Name)?.GeneratedViewIds;
                    var ids = ui.GeneratedViewIds ?? new AppGeneratedViewIds(null, null, null);
                    ids = k.Name switch
                    {
                        "quickfind" => ids with { QuickFind = given?.QuickFind },
                        "lookup" => ids with { Lookup = given?.Lookup },
                        _ => ids with { Associated = given?.Associated },
                    };
                    _ui[table.Name] = ui with { GeneratedViewIds = ids is { QuickFind: null, Lookup: null, Associated: null } ? null : ids };
                    break;
                }
                case "view":
                {
                    var table = Ensure(k.Table);
                    var view = (AppView)source;
                    var id = ViewId(_described.Solution.Publisher.Prefix, table.Name, view);
                    var ui = Ui(table.Name);
                    var views = ui.Views.ToList();
                    var index = views.FindIndex(v => ViewId(_prefix, table.Name, v) == id);
                    if (index < 0 && Pick(views, v => v.Name, v => ViewId(_prefix, table.Name, v), k) is { } same) index = views.IndexOf(same);
                    if (index < 0) views.Add(view);
                    else views[index] = view;
                    _ui[table.Name] = ui with { Views = views };
                    _placed.Add(id);
                    _viewTables.Add(table.Name);
                    break;
                }
                case "role":
                {
                    var role = (AppRole)source;
                    var id = AppIds.Resolve(role.Id, _described.Solution.Publisher.Prefix, "role", role.Name);
                    var index = _roles.FindIndex(r => AppIds.Resolve(r.Id, _prefix, "role", r.Name) == id);
                    if (index < 0 && Pick(_roles, r => r.Name, r => AppIds.Resolve(r.Id, _prefix, "role", r.Name), k) is { } same) index = _roles.IndexOf(same);
                    if (index < 0) _roles.Add(role);
                    else _roles[index] = role;
                    _placed.Add(id);
                    break;
                }
                case "app":
                {
                    var app = (AppModule)source;
                    _app = _app with { Name = app.Name, DisplayName = app.DisplayName, Roles = app.Roles };
                    break;
                }
                case "sitemap":
                    _app = _app with { Navigation = ((AppModule)source).Navigation };
                    break;
            }
        }

        public void Remove(Key k)
        {
            var working = Working;
            var found = Find(working, k);
            if (found is null) return;
            switch (k.Kind)
            {
                case "choice":
                    _choices.Remove((SchemaChoice)found);
                    break;
                case "table":
                {
                    var table = (SchemaTable)found;
                    _tables.Remove(table);
                    _existing.Remove(table.Name);
                    _ui.Remove(table.Name);
                    break;
                }
                case "column":
                    if (found is SchemaColumn column) TableOf(_tables, k.Table)!.Columns.Remove(column);
                    break; // a primary name column cannot be removed from a table that stays
                case "form":
                {
                    var table = TableOf(_tables, k.Table)!;
                    var ui = Ui(table.Name);
                    _ui[table.Name] = k.Name == "main" ? ui with { Main = null } : ui with { QuickCreate = null };
                    break;
                }
                case "generated-view":
                {
                    var table = TableOf(_tables, k.Table)!;
                    var ui = Ui(table.Name);
                    if (ui.GeneratedViewIds is not { } ids) break;
                    ids = k.Name switch
                    {
                        "quickfind" => ids with { QuickFind = null },
                        "lookup" => ids with { Lookup = null },
                        _ => ids with { Associated = null },
                    };
                    _ui[table.Name] = ui with { GeneratedViewIds = ids is { QuickFind: null, Lookup: null, Associated: null } ? null : ids };
                    break;
                }
                case "view":
                {
                    var table = TableOf(_tables, k.Table)!;
                    var view = (AppView)found;
                    if (_placed.Contains(ViewId(_prefix, table.Name, view))) break; // the same view, pulled under its new name
                    var ui = Ui(table.Name);
                    _ui[table.Name] = ui with { Views = ui.Views.Where(v => !ReferenceEquals(v, view)).ToList() };
                    break;
                }
                case "role":
                {
                    var role = (AppRole)found;
                    if (!_placed.Contains(AppIds.Resolve(role.Id, _prefix, "role", role.Name))) _roles.Remove(role);
                    break;
                }
            }
        }

        public AppDefinition Result()
        {
            // The first view is the default: when the organization's default view was pulled, it comes first again.
            foreach (var table in _viewTables)
            {
                if (UiOf(_described.Ui, table)?.Views.FirstOrDefault() is not { } first) continue;
                var id = ViewId(_described.Solution.Publisher.Prefix, table, first);
                if (!_placed.Contains(id) || !_ui.TryGetValue(table, out var ui)) continue;
                var index = ui.Views.ToList().FindIndex(v => ViewId(_prefix, table, v) == id);
                if (index <= 0) continue;
                _ui[table] = ui with { Views = [ui.Views[index], .. ui.Views.Where((_, i) => i != index)] };
            }
            return Working;
        }

        private AppTableUi Ui(string table) => _ui.TryGetValue(table, out var ui) ? ui : new AppTableUi(null, null, []);

        /// <summary>The table of the working copy, added from the described definition (without its columns) when the definition has none.</summary>
        private SchemaTable Ensure(string name)
        {
            if (TableOf(_tables, name) is { } table) return table;
            var wanted = TableOf(_described.Schema.Tables, name)!;
            var shell = Shell(wanted);
            _tables.Add(shell);
            if (_described.ExistingTables.Contains(wanted.Name)) _existing.Add(wanted.Name);
            return shell;
        }

        private static SchemaTable Shell(SchemaTable wanted)
        {
            var table = Clone(wanted);
            table.Columns = [];
            return table;
        }

        private static void Replace<T>(List<T> items, T item, Predicate<T> same)
        {
            var index = items.FindIndex(same);
            if (index < 0) items.Add(item);
            else items[index] = item;
        }
    }

    private static SchemaTable Clone(SchemaTable t) => new()
    {
        Name = t.Name,
        SchemaName = t.SchemaName,
        Label = t.Label,
        PluralLabel = t.PluralLabel,
        Description = t.Description,
        Ownership = t.Ownership,
        IsActivity = t.IsActivity,
        HasNotes = t.HasNotes,
        HasActivities = t.HasActivities,
        IsValidForQueue = t.IsValidForQueue,
        TableType = t.TableType,
        PrimaryName = t.PrimaryName,
        Columns = [.. t.Columns],
        ManyToMany = [.. t.ManyToMany],
    };
}
