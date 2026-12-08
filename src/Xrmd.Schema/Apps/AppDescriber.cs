using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Schema.Apps;

/// <summary>What <see cref="AppDescriber.Describe"/> gives: the definition, what it kept out of it, and the generated views a build rewrites.</summary>
/// <param name="Definition">The definition as <see cref="AppYaml.Read"/> reads its canonical text (<see cref="AppYamlWriter.Write"/>), with the real ids.</param>
/// <param name="Kept">The components (their keys, see <see cref="AppComponents"/>) and files (their paths) the definition does not hold, ordinal order.</param>
/// <param name="Rewritten">The generated views (their keys) whose content differs from what the build writes: the next import rewrites them.</param>
public sealed record AppDescription(AppDefinition Definition, IReadOnlyList<AppKept> Kept, IReadOnlyList<string> Rewritten);

/// <summary>A component (its key, see <see cref="AppComponents"/>, or a file path) that the definition does not hold, and why.</summary>
public sealed record AppKept(string Component, string Reason);

/// <summary>A solution that cannot be described: managed, without an app, or with an app the definition cannot hold.</summary>
public sealed class AppDescribeException(string message) : Exception(message);

/// <summary>
/// Describes an organization's unmanaged export of a solution (X.15c) as an <see cref="AppDefinition"/> with the real ids (<c>id:</c>
/// keys), so that the next build updates those components instead of copying them.
/// </summary>
/// <remarks>
/// <para>What is read: the solution and its publisher (<c>Other/Solution.xml</c>), its global choices, each table (a custom table with the
/// publisher's prefix that the solution holds whole, root component behavior 0, as a table the definition creates; any other table as
/// <c>existing: true</c> with the solution's custom columns of the prefix, also a table the solution holds whole that does not come back
/// as a full table, such as one made with the web admin: the build keeps its behavior 0 and leaves its settings as they are), one main and one quick create form per table, the public views
/// (<c>querytype</c> 0, the default view first, then by name), the ids of the generated views, the roles and the solution's one app with
/// its navigation.</para>
/// <para>Round trip, never approximate: the definition is written (<see cref="AppYamlWriter"/>), read back, resolved against the
/// organization, built, and each built component is compared with the organization's (<see cref="AppComponents.Digests"/> after
/// <see cref="AppExportNormalizer"/>), as are the relationships of the lookups and the ribbon of each table the definition creates. A
/// component that does not come back equal is taken out and listed as kept with a reason (a table the solution holds whole is described as
/// <c>existing: true</c> instead, with what does come back of it), and so is everything that depends on it (a
/// form that shows a kept column, a role with privileges on a kept table), until nothing changes. A generated view that differs is not
/// taken out: the build always writes it, so it is listed as rewritten and keeps its id. The app cannot be kept (a definition has one):
/// when it does not come back equal, nothing is described (<see cref="AppDescribeException"/>).</para>
/// </remarks>
public static class AppDescriber
{
    private const string Language = "1033";

    private const string SubgridControl = "{E7A81278-8635-4d9e-8D4D-59480B391C5B}";

    private const string RoundTrip = "the round trip changes it: building the definition does not give the organization's component back";

    private static readonly string[] StandardTables = ["account", "contact", "systemuser", "team", "businessunit"];

    private static readonly string[] BusinessOwnedStandardTables = ["systemuser", "team", "businessunit"];

    private static readonly Dictionary<string, string> StandardSchemaNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Account"] = "account", ["Contact"] = "contact", ["SystemUser"] = "systemuser", ["Team"] = "team", ["BusinessUnit"] = "businessunit",
    };

    private static readonly string[] Verbs = ["Create", "Read", "Write", "Delete", "AppendTo", "Append", "Assign", "Share"];

    /// <summary>Describes <paramref name="export"/> (the unpacked unmanaged export of the solution) against <paramref name="org"/>.</summary>
    /// <exception cref="AppDescribeException">The solution is managed, has no app, or its app cannot be described.</exception>
    public static AppDescription Describe(SourceFiles export, OrgSnapshot org)
    {
        ArgumentNullException.ThrowIfNull(export);
        ArgumentNullException.ThrowIfNull(org);
        var manifest = Manifest.Read(export);
        if (manifest.Managed || org.Solution is { IsManaged: true })
            throw new AppDescribeException($"'{manifest.Solution.Name}' is managed: describe the unmanaged solution that layers on it");

        var draft = new Reader(export, org, manifest).Read();
        while (true)
        {
            Prune(draft, org);
            if (draft.AppProblem is not null) throw draft.AppFailure();
            var (read, built, resolved) = Build(draft, org);
            var organization = AppComponents.Digests(AppExportNormalizer.Export(export, built, resolved));
            var ours = AppComponents.Digests(AppExportNormalizer.Built(built));
            var changed = false;
            draft.Rewritten.Clear();
            var differing = ours.Where(p => !(organization.TryGetValue(p.Key, out var theirs) && theirs == p.Value)).Select(p => p.Key).ToList();
            string Reason(string key) => organization.ContainsKey(key) ? RoundTrip : "the organization has no such component: the build would add it";
            // Tables and columns first: a table the solution holds whole that does not come back is described as existing, which changes how
            // its forms and views are built, so they are compared again with the next build rather than taken out now.
            static bool IsTablePart(string key) => key.StartsWith("table:", StringComparison.Ordinal) || key.StartsWith("column:", StringComparison.Ordinal);
            // Once a table is described as existing in this pass, its other differing keys (a table: key sorts after its column: keys) are left
            // to the next build: the shell is built differently, and taking it out now would drop the whole table.
            foreach (var key in differing.Where(IsTablePart))
                if (!draft.ConvertedThisPass(TableOf(key))) changed |= draft.RemoveOwnerOf(key, Reason(key));
            changed |= CheckRibbons(draft, export, built);
            if (draft.TakeConverted()) continue;
            foreach (var key in differing.Where(k => !IsTablePart(k)))
            {
                if (key.StartsWith("generated-view:", StringComparison.Ordinal))
                {
                    draft.Rewritten.Add(key);
                    continue;
                }
                changed |= draft.RemoveOwnerOf(key, Reason(key));
            }
            changed |= CheckRelationships(draft, export, built);
            if (draft.AppProblem is not null) throw draft.AppFailure();
            if (changed) continue;
            // The last build must give back every component it holds, but the generated views it rewrites: a difference left here is a key
            // no removal handles (a gap of the describer), never written as if it round tripped. Not reachable through the export today
            // (every kind AppComponents.Digests gives is handled above), so this guards future kinds.
            if (differing.FirstOrDefault(k => !draft.Rewritten.Contains(k)) is { } left)
                throw new AppDescribeException($"The described definition of '{draft.Solution.Name}' does not round trip: building it changes the component '{left}' and nothing handles it; nothing was written.");
            return new AppDescription(read, draft.KeptList(organization.Keys, ours.Keys, export), draft.Rewritten.ToList());
        }
    }

    /// <summary>The logical name of the table of a <c>table:</c> or <c>column:</c> key.</summary>
    private static string TableOf(string key) => key.StartsWith("table:", StringComparison.Ordinal)
        ? key[6..]
        : key[7..key.IndexOf('.', StringComparison.Ordinal)];

    // ---------------------------------------------------------------- the round trip

    private static (AppDefinition Read, SourceFiles Built, ResolvedApp Resolved) Build(Draft draft, OrgSnapshot org)
    {
        var text = AppYamlWriter.Write(draft.ToDefinition());
        AppDefinition read;
        ResolvedApp resolved;
        try
        {
            read = AppYaml.Read(text);
            resolved = AppResolver.Resolve(read, org);
        }
        catch (AppDefinitionException ex)
        {
            // Every rule of the reader and the resolver is checked before (Prune): a definition they refuse is a gap of the describer, never written.
            throw new AppDescribeException($"The described definition of '{draft.Solution.Name}' is not valid (line {ex.Line}, column {ex.Column}: {ex.Detail}); nothing was written.");
        }
        return (read, AppSolutionBuilder.Folder(resolved), resolved);
    }

    /// <summary>The relationship of each lookup of the definition: the export's must be the one the build writes (name and content).</summary>
    private static bool CheckRelationships(Draft draft, SourceFiles export, SourceFiles built)
    {
        var theirs = Relationships(export);
        var ours = Relationships(built);
        var changed = false;
        foreach (var table in draft.Tables.ToList())
            foreach (var column in table.Table.Columns.Where(c => c.Type == SchemaColumnTypes.Lookup).ToList())
            {
                var key = (table.Name, column.Name.ToLowerInvariant());
                var name = AppYaml.RelationshipName(table.Name, column.Name, column.Target!).ToLowerInvariant();
                if (!theirs.TryGetValue(key, out var exported)) changed |= draft.RemoveColumn(table, column, "the solution does not hold its relationship");
                else if (!string.Equals(exported.Name, name, StringComparison.OrdinalIgnoreCase))
                    changed |= draft.RemoveColumn(table, column, $"its relationship is named '{exported.Name}', the build names it '{name}'");
                else if (!ours.TryGetValue(key, out var wanted) || Canonical(wanted.Element) != Canonical(exported.Element))
                    changed |= draft.RemoveColumn(table, column, $"the round trip changes its relationship '{exported.Name}'");
            }
        return changed;
    }

    /// <summary>The ribbon of each table the definition creates: the build writes the empty one, so a table with ribbon customizations is kept.</summary>
    private static bool CheckRibbons(Draft draft, SourceFiles export, SourceFiles built)
    {
        var changed = false;
        foreach (var table in draft.Tables.Where(t => !t.Existing).ToList())
        {
            var folder = $"Entities/{table.Folder}/RibbonDiff.xml";
            if (!export.TryGetValue(folder, out var theirs)) continue;
            var ours = built.Keys.FirstOrDefault(p => p.StartsWith("Entities/", StringComparison.Ordinal) && p.EndsWith("/RibbonDiff.xml", StringComparison.Ordinal)
                && string.Equals(p.Split('/')[1], table.Table.SchemaName ?? table.Name, StringComparison.OrdinalIgnoreCase));
            if (ours is not null && Canonical(Load(theirs).Root!) == Canonical(Load(built[ours]).Root!)) continue;
            changed |= draft.RemoveTable(table, "its ribbon has customizations: the build writes the table without them");
        }
        return changed;
    }

    private static Dictionary<(string Table, string Column), (string Name, XElement Element)> Relationships(SourceFiles files)
    {
        var result = new Dictionary<(string, string), (string, XElement)>();
        foreach (var path in files.Keys.Where(p => p.StartsWith("Other/Relationships/", StringComparison.Ordinal) && p.EndsWith(".xml", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            foreach (var relationship in Load(files[path]).Descendants("EntityRelationship"))
            {
                if ((string?)relationship.Element("EntityRelationshipType") != "OneToMany") continue;
                var referencing = ((string?)relationship.Element("ReferencingEntityName") ?? "").ToLowerInvariant();
                var attribute = ((string?)relationship.Element("ReferencingAttributeName") ?? "").ToLowerInvariant();
                result.TryAdd((referencing, attribute), ((string?)relationship.Attribute("Name") ?? "", relationship));
            }
        return result;
    }

    // ---------------------------------------------------------------- what the reader and the resolver require

    /// <summary>Takes out what a kept component leaves invalid (a column on a kept choice, a form that shows a kept column, ...), until nothing changes.</summary>
    private static void Prune(Draft draft, OrgSnapshot org)
    {
        bool changed;
        do
        {
            changed = false;
            var choices = draft.Choices.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var table in draft.Tables.ToList())
                foreach (var column in table.Table.Columns.Where(c => c.Choice is not null && !choices.Contains(c.Choice)).ToList())
                    changed |= draft.RemoveColumn(table, column, $"it uses the choice '{column.Choice}', which is kept");

            foreach (var role in draft.Roles.ToList())
                if (role.Privileges.Keys.FirstOrDefault(t => !draft.Knows(t)) is { } gone)
                    changed |= draft.RemoveRole(role, $"it has privileges on the table '{gone}', which is kept");
            if (draft.App is { } app && app.Navigation.SelectMany(a => a.Groups).SelectMany(g => g.Tables).FirstOrDefault(t => !draft.Knows(t)) is { } missing)
                draft.AppProblem ??= $"its navigation shows the table '{missing}', which is kept"
                    + (draft.Kept.TryGetValue($"table:{missing}", out var why) ? $" ({why})" : "");

            foreach (var table in draft.Tables.ToList())
            {
                var columns = Catalog(table, org);
                if (table.Main is { } main && FormProblem(draft, table, main.Tabs.SelectMany(t => t.Sections), columns) is { } formProblem)
                    changed |= draft.RemoveForm(table, "main", formProblem);
                if (table.Quick is { } quick && quick.Fields.FirstOrDefault(f => !columns.ContainsKey(f)) is { } field)
                    changed |= draft.RemoveForm(table, "quick", Unknown(table, field));
                foreach (var view in table.Views.ToList())
                    if (ViewProblem(table, view, columns) is { } viewProblem) changed |= draft.RemoveView(table, view, viewProblem);
            }
        }
        while (changed);
    }

    private static string Unknown(TableDraft table, string column) =>
        table.KeptColumns.Contains(column) ? $"it uses the column '{column}', which is kept" : $"it uses the column '{column}', which an app definition cannot name";

    /// <summary>The columns a form or a view of the table can name, with their schema type (null: the organization's, not checked here).</summary>
    private static Dictionary<string, (string? Type, string? Target)> Catalog(TableDraft table, OrgSnapshot org)
    {
        var result = new Dictionary<string, (string?, string?)>(StringComparer.Ordinal);
        if (table.Existing)
        {
            if (org.Tables.TryGetValue(table.Name, out var orgTable))
                foreach (var column in orgTable.Columns.Values)
                    result[column.LogicalName] = (AppAttributeTypes.Schema(column.Type), column.Targets.Contains("systemuser", StringComparer.OrdinalIgnoreCase) ? "systemuser" : column.Target);
        }
        else
        {
            result[table.Table.PrimaryName.Name] = (SchemaColumnTypes.String, null);
            result["statecode"] = ("state", null);
            result["statuscode"] = ("status", null);
            result["createdon"] = (SchemaColumnTypes.DateTime, null);
            result["modifiedon"] = (SchemaColumnTypes.DateTime, null);
            result["createdby"] = (SchemaColumnTypes.Lookup, "systemuser");
            result["modifiedby"] = (SchemaColumnTypes.Lookup, "systemuser");
            if (table.Table.Ownership == SchemaOwnership.User) result["ownerid"] = (SchemaColumnTypes.Lookup, "systemuser");
        }
        foreach (var column in table.Table.Columns) result[column.Name] = (column.Type, column.Target);
        return result;
    }

    private static string? FormProblem(Draft draft, TableDraft table, IEnumerable<AppSection> sections, Dictionary<string, (string? Type, string? Target)> columns)
    {
        foreach (var section in sections)
        {
            if (section.Subgrid is not { } subgrid)
            {
                if (section.Fields.FirstOrDefault(f => !columns.ContainsKey(f)) is { } field) return Unknown(table, field);
                continue;
            }
            var target = draft.Tables.FirstOrDefault(t => t.Name == subgrid.Table);
            if (target is null)
            {
                // A table the definition does not hold is the organization's: the resolver checks its relationship and view there.
                if (draft.WasDescribed(subgrid.Table)) return $"its subgrid shows the table '{subgrid.Table}', which is kept";
                continue;
            }
            if (!table.Existing && !target.Existing
                && !target.Table.Columns.Any(c => c.Type == SchemaColumnTypes.Lookup && c.Target == table.Name
                    && AppYaml.RelationshipName(target.Name, c.Name, table.Name) == subgrid.Relationship))
                return $"its subgrid uses the relationship '{subgrid.Relationship}', which no lookup of the definition makes";
            if (!target.Existing && !target.Views.Any(v => string.Equals(v.Name, subgrid.View, StringComparison.OrdinalIgnoreCase)))
                return $"its subgrid shows the view '{subgrid.View}' of '{subgrid.Table}', which is kept";
        }
        return null;
    }

    private static string? ViewProblem(TableDraft table, AppView view, Dictionary<string, (string? Type, string? Target)> columns)
    {
        foreach (var column in view.Columns.Concat(view.Sort.Select(s => s.Column)).Concat(view.Filter.Select(f => f.Column)))
            if (!columns.ContainsKey(column)) return Unknown(table, column);
        foreach (var group in view.Filter.GroupBy(f => f.Column))
            if (group.Count() > 1) return $"it has more than one condition on '{group.Key}', which an app definition cannot hold";
        foreach (var filter in view.Filter)
        {
            var (type, target) = columns[filter.Column];
            if (filter.Operator == "eq-userid")
            {
                if (type is not null && !(type == SchemaColumnTypes.Lookup && target == "systemuser"))
                    return $"its condition eq-userid is on '{filter.Column}', which is not a lookup to systemuser";
                continue;
            }
            if (filter.Column == "statecode" && filter.Operator == "eq" && filter.Values is not ["0" or "1"])
                return $"its condition on statecode is not active or inactive";
            if (type is null) continue;
            foreach (var value in filter.Values)
                if (AppYaml.FilterValueProblem(type, filter.Column, value) is { } problem) return problem;
        }
        return null;
    }

    // ---------------------------------------------------------------- the draft

    private sealed class TableDraft(SchemaTable table, bool existing, string folder)
    {
        public SchemaTable Table { get; } = table;

        public bool Existing { get; } = existing;

        /// <summary>The folder of the table in the export (<c>Entities/{folder}</c>).</summary>
        public string Folder { get; } = folder;

        public string Name => Table.Name;

        public AppForm? Main { get; set; }

        public AppQuickCreate? Quick { get; set; }

        public List<AppView> Views { get; } = [];

        public Guid? QuickFind { get; set; }

        public Guid? Lookup { get; set; }

        public Guid? Associated { get; set; }

        /// <summary>The columns of the solution on this table that were kept (for the reasons of what uses them).</summary>
        public HashSet<string> KeptColumns { get; } = new(StringComparer.Ordinal);
    }

    private sealed class Draft(AppSolution solution, OrgSnapshot org)
    {
        public AppSolution Solution { get; } = solution;

        public string Prefix => Solution.Publisher.Prefix;

        public List<SchemaChoice> Choices { get; } = [];

        public List<TableDraft> Tables { get; } = [];

        public List<AppRole> Roles { get; } = [];

        public AppModule? App { get; set; }

        /// <summary>Why the app cannot be described (the definition needs it): set once, reported as <see cref="AppDescribeException"/>.</summary>
        public string? AppProblem { get; set; }

        public string AppName { get; set; } = "";

        public Dictionary<string, string> Kept { get; } = new(StringComparer.Ordinal);

        public SortedSet<string> Rewritten { get; } = new(StringComparer.Ordinal);

        /// <summary>The tables described at first (also those kept since), by logical name.</summary>
        public HashSet<string> Described { get; } = new(StringComparer.Ordinal);

        /// <summary>The tables kept whole: their columns are not listed one by one.</summary>
        public HashSet<string> KeptTables { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The tables the solution holds whole (root component behavior 0) that are described as <c>existing: true</c> because they do not
        /// come back as a full table, with why: the build keeps their behavior and leaves their settings and other columns as they are.
        /// </summary>
        public Dictionary<string, string> Shells { get; } = new(StringComparer.Ordinal);

        private readonly HashSet<string> _converted = new(StringComparer.Ordinal);

        /// <summary>Whether a table was described as existing since the last call (the build changes: compare again before taking anything else out).</summary>
        public bool TakeConverted()
        {
            var converted = _converted.Count > 0;
            _converted.Clear();
            return converted;
        }

        /// <summary>Whether <paramref name="table"/> was described as existing since the last <see cref="TakeConverted"/> (in this pass).</summary>
        public bool ConvertedThisPass(string table) => _converted.Contains(table);

        /// <summary>Whether <paramref name="table"/> can be described as <c>existing: true</c>: the organization has it with an ownership the writer can express.</summary>
        public bool CanBeExisting(string table) => org.Tables.TryGetValue(table, out var t) && AppEntityXml.OwnershipSupported(t.OwnershipType);

        /// <summary>The reason listed for a table described as <c>existing: true</c> because it does not round trip as a full table.</summary>
        public static string ShellReason(string why) =>
            $"described as `existing: true` ({why}): the import keeps the table's root component behavior and leaves its settings and the columns the definition does not hold as they are";

        /// <summary>The key of each form, view and role in the organization's export, by its id.</summary>
        public Dictionary<Guid, string> Keys { get; } = [];

        public bool WasDescribed(string table) => Described.Contains(table);

        /// <summary>A table the definition can name: one of its own, or a standard table.</summary>
        public bool Knows(string table) => Tables.Any(t => t.Name == table) || StandardTables.Contains(table, StringComparer.Ordinal);

        public void Keep(string key, string reason) => Kept.TryAdd(key, reason);

        public AppDescribeException AppFailure() =>
            new($"The app '{AppName}' of '{Solution.Name}' cannot be described: {AppProblem}. An app definition holds its app, so nothing was written.");

        public AppDefinition ToDefinition()
        {
            var schema = new SchemaDocument { Publisher = Prefix, Solution = Solution.Name };
            schema.Choices.AddRange(Choices);
            schema.Tables.AddRange(Tables.Select(t => t.Table));
            var ui = new Dictionary<string, AppTableUi>(StringComparer.Ordinal);
            foreach (var t in Tables)
            {
                var ids = t.Existing || (t.QuickFind is null && t.Lookup is null && t.Associated is null) ? null : new AppGeneratedViewIds(t.QuickFind, t.Lookup, t.Associated);
                ui[t.Name] = new AppTableUi(t.Main, t.Quick, t.Views.ToList(), ids);
            }
            var existing = Tables.Where(t => t.Existing).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            return new AppDefinition(Solution, schema, ui, Roles.ToList(), App!, existing, [], null);
        }

        // ---- removals: each records the component as kept and reports whether something changed

        public bool RemoveOwnerOf(string key, string reason)
        {
            var (kind, rest) = Split(key);
            switch (kind)
            {
                case "choice":
                    return Choices.FirstOrDefault(c => c.Name.Equals(rest, StringComparison.OrdinalIgnoreCase)) is { } choice && RemoveChoice(choice, reason);
                case "table":
                    return Table(rest) is { } whole && RemoveTable(whole, reason);
                case "column":
                {
                    var dot = rest.IndexOf('.', StringComparison.Ordinal);
                    if (Table(rest[..dot]) is not { } table) return false;
                    var name = rest[(dot + 1)..];
                    if (table.Table.Columns.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } column) return RemoveColumn(table, column, reason);
                    if (name.EndsWith("_base", StringComparison.Ordinal)
                        && table.Table.Columns.FirstOrDefault(c => c.Type == SchemaColumnTypes.Money && c.Name.Equals(name[..^5], StringComparison.OrdinalIgnoreCase)) is { } money)
                        return RemoveColumn(table, money, $"its base column '{name}': {reason}");
                    return RemoveTable(table, $"its column '{name}': {reason}");
                }
                case "form":
                {
                    var bar = rest.IndexOf('|', StringComparison.Ordinal);
                    if (Table(rest[..bar]) is not { } table) return false;
                    return RemoveForm(table, rest[(bar + 1)..] == "main" ? "main" : "quick", reason);
                }
                case "view":
                {
                    var bar = rest.IndexOf('|', StringComparison.Ordinal);
                    if (Table(rest[..bar]) is not { } table) return false;
                    var name = rest[(bar + 1)..];
                    return table.Views.FirstOrDefault(v => v.Name.ToLowerInvariant() == name) is { } view && RemoveView(table, view, reason);
                }
                case "role":
                    return Roles.FirstOrDefault(r => r.Name.ToLowerInvariant() == rest) is { } role && RemoveRole(role, reason);
                case "app" or "sitemap":
                    AppProblem ??= $"its {(kind == "app" ? "app module" : "site map")}: {reason}";
                    return false;
                default:
                    return false;
            }
        }

        private static (string Kind, string Remainder) Split(string key)
        {
            var colon = key.IndexOf(':', StringComparison.Ordinal);
            return (key[..colon], key[(colon + 1)..]);
        }

        private TableDraft? Table(string name) => Tables.FirstOrDefault(t => t.Name == name);

        public bool RemoveChoice(SchemaChoice choice, string reason)
        {
            if (!Choices.Remove(choice)) return false;
            Keep("choice:" + choice.Name.ToLowerInvariant(), reason);
            return true;
        }

        public bool RemoveTable(TableDraft table, string reason)
        {
            // A table the solution holds whole that does not come back as a full table is described as existing: its forms, views and the
            // columns that do come back stay in the definition (X.15c).
            if (!table.Existing && CanBeExisting(table.Name)) return ToExisting(table, reason);
            if (!Tables.Remove(table)) return false;
            Keep($"table:{table.Name}", reason);
            KeptTables.Add(table.Name);
            var because = $"its table '{table.Name}' is kept";
            if (table.Main is { Id: { } main }) Keep(KeyOf(main, $"form:{table.Name}|main"), because);
            if (table.Quick is { Id: { } quick }) Keep(KeyOf(quick, $"form:{table.Name}|quickcreate"), because);
            foreach (var view in table.Views) Keep(KeyOf(view.Id!.Value, $"view:{table.Name}|{view.Name.ToLowerInvariant()}"), because);
            foreach (var (kind, id) in new[] { ("quickfind", table.QuickFind), ("lookup", table.Lookup), ("associated", table.Associated) })
                if (id is not null) Keep($"generated-view:{table.Name}|{kind}", because);
            foreach (var column in table.Table.Columns.Where(c => table.Existing || !c.Name.StartsWith(Prefix + "_", StringComparison.Ordinal)))
                Keep($"column:{table.Name}.{column.Name}", because);
            return true;
        }

        /// <summary>Replaces the full table <paramref name="table"/> with an existing-table draft that keeps its columns, forms and views.</summary>
        private bool ToExisting(TableDraft table, string reason)
        {
            var index = Tables.IndexOf(table);
            if (index < 0) return false;
            var shell = new TableDraft(new SchemaTable { Name = table.Name }, true, table.Folder) { Main = table.Main, Quick = table.Quick };
            foreach (var column in table.Table.Columns) shell.Table.Columns.Add(column);
            shell.Views.AddRange(table.Views);
            shell.KeptColumns.UnionWith(table.KeptColumns);
            Tables[index] = shell;
            Shells[table.Name] = ShellReason(reason);
            KeepGeneratedViews(table);
            _converted.Add(table.Name);
            return true;
        }

        /// <summary>The generated views of a table described as existing: the build never writes them (the organization's stay).</summary>
        public void KeepGeneratedViews(TableDraft table)
        {
            foreach (var (kind, id) in new[] { ("quickfind", table.QuickFind), ("lookup", table.Lookup), ("associated", table.Associated) })
                if (id is not null)
                    Keep($"generated-view:{table.Name}|{kind}", $"a generated view of '{table.Name}', which is described as `existing: true`: the build does not write it and the import leaves it as it is");
        }

        public bool RemoveColumn(TableDraft table, SchemaColumn column, string reason)
        {
            if (!table.Table.Columns.Remove(column)) return false;
            Keep($"column:{table.Name}.{column.Name}", reason);
            if (column.Type == SchemaColumnTypes.Money) Keep($"column:{table.Name}.{column.Name}_base", $"the base column of '{column.Name}', which is kept");
            table.KeptColumns.Add(column.Name);
            return true;
        }

        public bool RemoveForm(TableDraft table, string kind, string reason)
        {
            if (kind == "main")
            {
                if (table.Main is not { } main) return false;
                table.Main = null;
                Keep(KeyOf(main.Id!.Value, $"form:{table.Name}|main"), reason);
                return true;
            }
            if (table.Quick is not { } quick) return false;
            table.Quick = null;
            Keep(KeyOf(quick.Id!.Value, $"form:{table.Name}|quickcreate"), reason);
            return true;
        }

        public bool RemoveView(TableDraft table, AppView view, string reason)
        {
            if (!table.Views.Remove(view)) return false;
            Keep(KeyOf(view.Id!.Value, $"view:{table.Name}|{view.Name.ToLowerInvariant()}"), reason);
            return true;
        }

        public bool RemoveRole(AppRole role, string reason)
        {
            if (!Roles.Remove(role)) return false;
            Keep(KeyOf(role.Id!.Value, $"role:{role.Name.ToLowerInvariant()}"), reason);
            return true;
        }

        private string KeyOf(Guid id, string fallback) => Keys.TryGetValue(id, out var key) ? key : fallback;

        /// <summary>
        /// Every component of the organization's (normalized) export that the build does not hold, with the reason recorded when it was taken
        /// out or found, and every file that is not a component. The columns of a table kept whole are not listed one by one.
        /// </summary>
        public List<AppKept> KeptList(IEnumerable<string> organization, IEnumerable<string> built, SourceFiles export)
        {
            var ours = built.ToHashSet(StringComparer.Ordinal);
            var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in organization)
            {
                if (ours.Contains(key)) continue;
                if (key.StartsWith("column:", StringComparison.Ordinal) && !Kept.ContainsKey(key)
                    && KeptTables.Contains(key[7..key.IndexOf('.', StringComparison.Ordinal)])) continue;
                result[key] = Kept.TryGetValue(key, out var reason) ? reason
                    : key.StartsWith("column:", StringComparison.Ordinal) && Shells.ContainsKey(key[7..key.IndexOf('.', StringComparison.Ordinal)])
                        ? "a column of a table described as `existing: true` that the definition does not hold: the import leaves it as it is (forms and views name it as the organization's)"
                        : "not in the definition";
            }
            foreach (var (key, reason) in Kept)
                if (!ours.Contains(key) && !key.StartsWith("generated-view:", StringComparison.Ordinal)) result.TryAdd(key, reason);
            // The settings of a table described as existing are the organization's: listed, though the build writes the table's shell.
            foreach (var (table, reason) in Shells)
                if (Tables.Any(t => t.Name == table && t.Existing)) result[$"table:{table}"] = reason;
            // A column of such a table left out of the definition stays the organization's, and forms and views still name it.
            foreach (var key in result.Keys.Where(k => k.StartsWith("column:", StringComparison.Ordinal) && Shells.ContainsKey(k[7..k.IndexOf('.', StringComparison.Ordinal)])).ToList())
                if (!result[key].StartsWith("a column of a table described as", StringComparison.Ordinal))
                    result[key] += "; left out of the definition of a table described as `existing: true`, so the import leaves it as it is (forms and views name it as the organization's)";
            foreach (var path in export.Keys.Where(p => !IsComponentFile(p)))
                result[path] = "not a component an app definition holds";
            return result.Select(p => new AppKept(p.Key, p.Value)).ToList();
        }
    }

    /// <summary>A file of a component (<see cref="AppComponents"/>) or one the round trip reads (<c>Other/*</c>, a table's ribbon).</summary>
    private static bool IsComponentFile(string path) => path.Split('/') switch
    {
        ["Other", ..] => true,
        ["Entities", _, "Entity.xml" or "RibbonDiff.xml"] => true,
        ["Entities", _, "FormXml", _, var file] => file.EndsWith(".xml", StringComparison.Ordinal),
        ["Entities", _, "SavedQueries", var file] => file.EndsWith(".xml", StringComparison.Ordinal),
        ["OptionSets", var file] => file.EndsWith(".xml", StringComparison.Ordinal),
        ["Roles", var file] => file.EndsWith(".xml", StringComparison.Ordinal),
        ["AppModules", _, "AppModule.xml"] => true,
        ["AppModuleSiteMaps", _, "AppModuleSiteMap.xml"] => true,
        _ => false,
    };

    // ---------------------------------------------------------------- the manifest

    private sealed record Manifest(AppSolution Solution, bool Managed, IReadOnlyDictionary<string, string> TableBehaviors)
    {
        public static Manifest Read(SourceFiles export)
        {
            if (!export.TryGetValue("Other/Solution.xml", out var bytes))
                throw new AppDescribeException("The export has no Other/Solution.xml: it is not a solution.");
            var manifest = Load(bytes).Root?.Element("SolutionManifest") ?? throw new AppDescribeException("Other/Solution.xml has no SolutionManifest.");
            var name = (string?)manifest.Element("UniqueName") ?? "";
            var publisher = manifest.Element("Publisher");
            var prefix = (string?)publisher?.Element("CustomizationPrefix") ?? "";
            _ = int.TryParse((string?)publisher?.Element("CustomizationOptionValuePrefix"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var optionValuePrefix);
            var publisherName = (string?)publisher?.Element("UniqueName") ?? "";
            var solution = new AppSolution(name, Label(manifest.Element("LocalizedNames")) ?? name, (string?)manifest.Element("Version") ?? "1.0.0.0",
                new AppPublisher(publisherName, Label(publisher?.Element("LocalizedNames")) ?? publisherName, prefix, optionValuePrefix));
            var behaviors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in manifest.Descendants("RootComponent").Where(r => (string?)r.Attribute("type") == "1"))
                if ((string?)root.Attribute("schemaName") is { } table) behaviors[table] = (string?)root.Attribute("behavior") ?? "0";
            return new Manifest(solution, (string?)manifest.Element("Managed") == "1", behaviors);
        }
    }

    // ---------------------------------------------------------------- reading the export

    private sealed class Reader(SourceFiles export, OrgSnapshot org, Manifest manifest)
    {
        private readonly Draft _draft = new(manifest.Solution, org);
        private readonly IReadOnlyDictionary<string, XElement> _elements = AppComponents.Elements(export);
        private readonly Dictionary<(string Table, string Column), (string Name, XElement Element)> _relationships = Relationships(export);
        private string Prefix => manifest.Solution.Publisher.Prefix;

        public Draft Read()
        {
            if (manifest.Solution.Publisher.OptionValuePrefix is < 10000 or > 99999 || !Regex.IsMatch(Prefix, "^[a-z][a-z0-9]{1,7}$"))
                throw new AppDescribeException($"The publisher of '{manifest.Solution.Name}' has a prefix or an option value prefix an app definition cannot hold.");
            IndexIds();
            Choices();
            var folders = Folders();
            foreach (var (key, element) in _elements.Where(e => e.Key.StartsWith("table:", StringComparison.Ordinal)))
                Table(key[6..], element, folders);
            foreach (var (key, element) in _elements)
            {
                var (kind, rest) = (key[..key.IndexOf(':', StringComparison.Ordinal)], key[(key.IndexOf(':', StringComparison.Ordinal) + 1)..]);
                switch (kind)
                {
                    case "form": Form(key, rest, element); break;
                    case "view": View(key, rest, element); break;
                    case "generated-view": GeneratedView(key, rest, element); break;
                }
            }
            foreach (var table in _draft.Tables) OrderViews(table);
            foreach (var (key, element) in _elements.Where(e => e.Key.StartsWith("role:", StringComparison.Ordinal))) Role(key, element);
            App();
            if (_draft.AppProblem is not null) throw _draft.AppFailure();
            return _draft;
        }

        private void IndexIds()
        {
            foreach (var (key, element) in _elements)
            {
                var id = key.StartsWith("form:", StringComparison.Ordinal) ? (string?)element.Element("formid")
                    : key.StartsWith("view:", StringComparison.Ordinal) || key.StartsWith("generated-view:", StringComparison.Ordinal) ? (string?)element.Element("savedqueryid")
                    : key.StartsWith("role:", StringComparison.Ordinal) ? (string?)element.Attribute("id") : null;
                if (Guid.TryParse(id, out var guid)) _draft.Keys.TryAdd(guid, key);
            }
        }

        /// <summary>The folder of each table in the export, by logical name.</summary>
        private Dictionary<string, string> Folders()
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var path in export.Keys.Where(p => p.Split('/') is ["Entities", _, "Entity.xml"]))
            {
                var root = Load(export[path]).Root;
                var name = (string?)root?.Element("EntityInfo")?.Element("entity")?.Attribute("Name") ?? (string?)root?.Element("Name") ?? path.Split('/')[1];
                result.TryAdd(name.ToLowerInvariant(), path.Split('/')[1]);
            }
            return result;
        }

        // ---- choices

        private void Choices()
        {
            foreach (var (key, root) in _elements.Where(e => e.Key.StartsWith("choice:", StringComparison.Ordinal)))
            {
                var name = (string?)root.Attribute("Name") ?? "";
                var problem = !IsOwnName(name) ? $"its name does not start with the publisher prefix '{Prefix}_'"
                    : (string?)root.Element("IsGlobal") == "0" ? "a local choice of a column"
                    : null;
                var options = problem is null ? Options(root, out problem) : null;
                if (problem is not null || key.Contains('#', StringComparison.Ordinal))
                {
                    _draft.Keep(key, problem ?? "a second choice of that name");
                    continue;
                }
                _draft.Choices.Add(new SchemaChoice
                {
                    Name = name, Label = Label(root.Element("displaynames")), Description = Label(root.Element("Descriptions")), Options = options!,
                });
            }
        }

        private static List<SchemaOption>? Options(XElement optionSet, out string? problem)
        {
            problem = null;
            var result = new List<SchemaOption>();
            foreach (var option in optionSet.Element("options")?.Elements("option") ?? [])
            {
                if (!int.TryParse((string?)option.Attribute("value"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                {
                    problem = "an option without a whole number value";
                    return null;
                }
                result.Add(new SchemaOption { Value = value, Label = Label(option.Element("labels")) ?? "" });
            }
            if (result.Count == 0) problem = "a choice without options";
            return problem is null ? result : null;
        }

        // ---- tables and columns

        private bool IsOwnName(string name) => name.StartsWith(Prefix + "_", StringComparison.OrdinalIgnoreCase) && name.Length > Prefix.Length + 1;

        private void Table(string name, XElement root, Dictionary<string, string> folders)
        {
            if (name.Contains('#', StringComparison.Ordinal))
            {
                _draft.Keep("table:" + name, "a second table of that name");
                return;
            }
            var entity = root.Element("EntityInfo")?.Element("entity");
            var schemaName = (string?)entity?.Attribute("Name") ?? (string?)root.Element("Name") ?? name;
            var behavior = manifest.TableBehaviors.TryGetValue(schemaName, out var b) || manifest.TableBehaviors.TryGetValue(name, out b) ? b : null;
            var folder = folders.TryGetValue(name, out var f) ? f : schemaName;
            // In the order of the export's Entity.xml (the sorted keys lose it): the order of the columns in the definition.
            var order = DocumentOrder(folder);
            var columns = _elements.Where(e => e.Key.StartsWith($"column:{name}.", StringComparison.Ordinal))
                .OrderBy(e => order.TryGetValue(LogicalName(e.Value), out var n) ? n : int.MaxValue).ThenBy(e => e.Key, StringComparer.Ordinal).ToList();
            if (behavior == "0")
            {
                if (!IsOwnName(name))
                {
                    var why = $"the solution holds the whole table, which an app definition creates only with a name starting with '{Prefix}_'";
                    if (_draft.CanBeExisting(name)) ExistingTable(name, columns, folder, why);
                    else KeepTable(name, columns, $"{why}, and the organization has no such table an app definition can name");
                    return;
                }
                FullTable(name, schemaName, entity, columns, folder);
                return;
            }
            if (!org.Tables.ContainsKey(name))
            {
                KeepTable(name, columns, "the organization has no such table");
                return;
            }
            ExistingTable(name, columns, folder, null);
        }

        /// <summary>
        /// The table as <c>existing: true</c> with the solution's custom columns of the prefix; <paramref name="shellReason"/> says why a table
        /// the solution holds whole (behavior 0) is described so, null for a table it does not hold whole.
        /// </summary>
        private void ExistingTable(string name, List<KeyValuePair<string, XElement>> columns, string folder, string? shellReason)
        {
            var table = new SchemaTable { Name = name };
            var draft = new TableDraft(table, true, folder);
            foreach (var (key, attribute) in columns)
            {
                var column = key[(key.IndexOf('.', StringComparison.Ordinal) + 1)..];
                if ((string?)attribute.Element("IsCustomField") != "1" || !IsOwnName(column) || IsMoneyBase(attribute, columns)) continue;
                // The primary name column of a table the solution holds whole is the organization's, as its other settings.
                if (shellReason is not null && ((string?)attribute.Element("DisplayMask") ?? "").Split('|').Contains("PrimaryName")) continue;
                AddColumn(draft, key, attribute);
            }
            _draft.Tables.Add(draft);
            _draft.Described.Add(name);
            if (shellReason is not null) _draft.Shells[name] = Draft.ShellReason(shellReason);
        }

        private Dictionary<string, int> DocumentOrder(string folder)
        {
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            if (!export.TryGetValue($"Entities/{folder}/Entity.xml", out var bytes)) return result;
            var n = 0;
            foreach (var attribute in Load(bytes).Descendants("attribute")) result.TryAdd(LogicalName(attribute), n++);
            return result;
        }

        private void KeepTable(string name, List<KeyValuePair<string, XElement>> columns, string reason)
        {
            _draft.Keep("table:" + name, reason);
            _draft.KeptTables.Add(name);
            foreach (var (key, attribute) in columns)
                if ((string?)attribute.Element("IsCustomField") == "1" && IsOwnName(key[(key.IndexOf('.', StringComparison.Ordinal) + 1)..]))
                    _draft.Keep(key, $"its table '{name}' is kept");
        }

        private void FullTable(string name, string schemaName, XElement? entity, List<KeyValuePair<string, XElement>> columns, string folder)
        {
            string? problem = null;
            if (entity is null) problem = "the export has no settings of the table";
            var label = Label(entity?.Element("LocalizedNames"));
            if (problem is null && string.IsNullOrEmpty(label)) problem = "the table has no display name";
            var ownership = (string?)entity?.Element("OwnershipTypeMask") switch
            {
                "UserOwned" => SchemaOwnership.User,
                "OrgOwned" => SchemaOwnership.Organization,
                var other => (SchemaOwnership?)null,
            };
            if (problem is null && ownership is null) problem = $"its ownership '{(string?)entity?.Element("OwnershipTypeMask")}' is not user or organization";
            if (problem is null && (string?)entity?.Element("IsActivity") == "1") problem = "an activity table";
            if (problem is null && !string.Equals(schemaName, name, StringComparison.OrdinalIgnoreCase)) problem = $"its schema name '{schemaName}' is not its logical name";
            var primary = columns.FirstOrDefault(c => ((string?)c.Value.Element("DisplayMask") ?? "").Split('|').Contains("PrimaryName"));
            if (problem is null && primary.Value is null) problem = "it has no primary name column";
            if (problem is not null)
            {
                if (_draft.CanBeExisting(name)) ExistingTable(name, columns, folder, problem);
                else KeepTable(name, columns, problem);
                return;
            }
            var plural = Label(entity!.Element("LocalizedCollectionNames"));
            var table = new SchemaTable
            {
                Name = name,
                SchemaName = schemaName == name ? null : schemaName,
                Label = label!,
                PluralLabel = string.IsNullOrEmpty(plural) || plural == label ? null : plural,
                Description = Label(entity.Element("Descriptions")),
                Ownership = ownership!.Value,
                HasNotes = TrueFalse(entity.Element("HasRelatedNotes")),
                HasActivities = TrueFalse(entity.Element("HasRelatedActivities")),
                IsValidForQueue = TrueFalse(entity.Element("IsValidForQueue")),
                PrimaryName = PrimaryName(primary.Value!),
            };
            var draft = new TableDraft(table, false, folder);
            foreach (var (key, attribute) in columns)
            {
                if (key == primary.Key || (string?)attribute.Element("IsCustomField") != "1" || IsMoneyBase(attribute, columns)) continue;
                var column = key[(key.IndexOf('.', StringComparison.Ordinal) + 1)..];
                if (!IsOwnName(column))
                {
                    _draft.Keep(key, $"its name does not start with the publisher prefix '{Prefix}_'");
                    draft.KeptColumns.Add(column);
                    continue;
                }
                AddColumn(draft, key, attribute);
            }
            _draft.Tables.Add(draft);
            _draft.Described.Add(name);
        }

        private static bool? TrueFalse(XElement? element) => ((string?)element)?.ToLowerInvariant() switch
        {
            "true" or "1" => true,
            "false" or "0" => false,
            _ => null,
        };

        private static bool IsMoneyBase(XElement attribute, List<KeyValuePair<string, XElement>> columns)
        {
            var name = LogicalName(attribute);
            return (string?)attribute.Element("Type") == "money" && name.EndsWith("_base", StringComparison.Ordinal)
                && columns.Any(c => LogicalName(c.Value) == name[..^5] && (string?)c.Value.Element("Type") == "money");
        }

        private static string LogicalName(XElement attribute) =>
            ((string?)attribute.Element("LogicalName") ?? (string?)attribute.Element("Name") ?? (string?)attribute.Attribute("PhysicalName") ?? "").ToLowerInvariant();

        private static SchemaPrimaryName PrimaryName(XElement attribute)
        {
            var name = LogicalName(attribute);
            var physical = (string?)attribute.Attribute("PhysicalName") ?? name;
            var maxLength = Int(attribute.Element("MaxLength"));
            return new SchemaPrimaryName
            {
                Name = name,
                SchemaName = physical == name ? null : physical,
                Label = Label(attribute.Element("displaynames")),
                Description = Label(attribute.Element("Descriptions")),
                MaxLength = maxLength == 100 ? null : maxLength,
                AutoNumberFormat = NullIfEmpty((string?)attribute.Element("AutoNumberFormat")),
            };
        }

        private void AddColumn(TableDraft table, string key, XElement attribute)
        {
            var name = LogicalName(attribute);
            var physical = (string?)attribute.Attribute("PhysicalName") ?? name;
            var type = (string?)attribute.Element("Type") ?? "";
            string? problem = null;
            var column = new SchemaColumn
            {
                Name = name,
                SchemaName = physical == name ? null : physical,
                Label = Label(attribute.Element("displaynames")),
                Description = Label(attribute.Element("Descriptions")),
            };
            if (!string.Equals(physical, name, StringComparison.OrdinalIgnoreCase)) problem = $"its schema name '{physical}' is not its logical name";
            switch (type)
            {
                case "nvarchar":
                    column.Type = SchemaColumnTypes.String;
                    column.MaxLength = Int(attribute.Element("MaxLength")) is var length && length != 100 ? length : null;
                    column.AutoNumberFormat = NullIfEmpty((string?)attribute.Element("AutoNumberFormat"));
                    break;
                case "ntext":
                    column.Type = SchemaColumnTypes.Memo;
                    column.MaxLength = Int(attribute.Element("MaxLength")) is var memo && memo != 2000 ? memo : null;
                    break;
                case "int":
                    column.Type = SchemaColumnTypes.Int;
                    break;
                case "decimal":
                    column.Type = SchemaColumnTypes.Decimal;
                    column.Precision = Int(attribute.Element("Accuracy")) is var precision && precision != 2 ? precision : null;
                    break;
                case "money":
                    column.Type = SchemaColumnTypes.Money;
                    break;
                case "bit":
                    column.Type = SchemaColumnTypes.Bool;
                    break;
                case "datetime":
                    column.Type = SchemaColumnTypes.DateTime;
                    break;
                case "picklist":
                    column.Type = SchemaColumnTypes.Choice;
                    if ((string?)attribute.Element("OptionSetName") is { Length: > 0 } global) column.Choice = global;
                    else if (attribute.Element("optionset") is { } local) column.Options = Options(local, out problem);
                    else problem ??= "a choice column without options";
                    break;
                case "lookup":
                    column.Type = SchemaColumnTypes.Lookup;
                    if (_relationships.TryGetValue((table.Name, name), out var relationship)
                        && relationship.Element.Element("ReferencedEntityName") is { } target && target.Value.Length > 0)
                        column.Target = target.Value.ToLowerInvariant();
                    else problem ??= "the solution does not hold its relationship, which gives its target";
                    break;
                default:
                    problem ??= $"its type '{type}' is not one an app definition holds";
                    break;
            }
            if (problem is not null)
            {
                _draft.Keep(key, problem);
                table.KeptColumns.Add(name);
                return;
            }
            table.Table.Columns.Add(column);
        }

        // ---- forms

        private TableDraft? DescribedTable(string name) => _draft.Tables.FirstOrDefault(t => t.Name == name);

        private void Form(string key, string rest, XElement form)
        {
            var bar = rest.IndexOf('|', StringComparison.Ordinal);
            var tableName = rest[..bar];
            var kind = rest[(bar + 1)..];
            var table = DescribedTable(tableName);
            if (table is null)
            {
                _draft.Keep(key, $"its table '{tableName}' is kept");
                return;
            }
            if (kind.Contains('#', StringComparison.Ordinal))
            {
                _draft.Keep(key, kind.StartsWith("main", StringComparison.Ordinal) ? "a second main form: the definition holds one main form per table"
                    : kind.StartsWith("quickcreate", StringComparison.Ordinal) ? "a second quick create form: the definition holds one per table"
                    : $"a {kind[..kind.IndexOf('#', StringComparison.Ordinal)]} form: app definitions hold main and quick create forms");
                return;
            }
            if (kind is not ("main" or "quickcreate"))
            {
                _draft.Keep(key, $"a {kind} form: app definitions hold main and quick create forms");
                return;
            }
            if (!Guid.TryParse((string?)form.Element("formid"), out var id))
            {
                _draft.Keep(key, "the form has no id");
                return;
            }
            var tabs = Tabs(form, out var problem);
            if (problem is not null)
            {
                _draft.Keep(key, problem);
                return;
            }
            if (kind == "main") table.Main = new AppForm(tabs!, id);
            else table.Quick = new AppQuickCreate(tabs!.SelectMany(t => t.Sections).SelectMany(s => s.Fields).ToList(), id);
        }

        private List<AppTab>? Tabs(XElement form, out string? problem)
        {
            problem = null;
            var tabs = new List<AppTab>();
            foreach (var tab in form.Element("form")?.Element("tabs")?.Elements("tab") ?? [])
            {
                var sections = new List<AppSection>();
                foreach (var section in tab.Descendants("section"))
                {
                    var columns = ((string?)section.Attribute("columns"))?.Length ?? 1;
                    var fields = new List<string>();
                    AppSubgrid? subgrid = null;
                    foreach (var control in section.Element("rows")?.Elements("row").Elements("cell").Select(c => c.Element("control")) ?? [])
                    {
                        if (control is null) continue; // an empty cell: the round trip decides
                        if (string.Equals((string?)control.Attribute("classid"), SubgridControl, StringComparison.OrdinalIgnoreCase))
                        {
                            subgrid = Subgrid(control, out problem);
                            if (problem is not null) return null;
                            continue;
                        }
                        if ((string?)control.Attribute("datafieldname") is not { Length: > 0 } field)
                        {
                            problem = $"a control without a column ('{(string?)control.Attribute("id")}'), which an app definition cannot hold";
                            return null;
                        }
                        fields.Add(field.ToLowerInvariant());
                    }
                    if (subgrid is not null && fields.Count > 0)
                    {
                        problem = "a section with both fields and a subgrid";
                        return null;
                    }
                    if (subgrid is null && fields.Count == 0)
                    {
                        problem = "a section without fields";
                        return null;
                    }
                    if (fields.Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Count)
                    {
                        problem = "a column shown more than once";
                        return null;
                    }
                    if (Label(section.Element("labels"), "label") is not { } sectionLabel)
                    {
                        problem = "a section without a label";
                        return null;
                    }
                    sections.Add(new AppSection(sectionLabel, columns, fields, subgrid));
                }
                if (sections.Count == 0)
                {
                    problem = "a tab without sections";
                    return null;
                }
                if (Label(tab.Element("labels"), "label") is not { } tabLabel)
                {
                    problem = "a tab without a label";
                    return null;
                }
                tabs.Add(new AppTab(tabLabel, sections));
            }
            if (tabs.Count == 0) problem = "a form without tabs";
            var all = tabs.SelectMany(t => t.Sections).SelectMany(s => s.Fields).ToList();
            if (problem is null && all.Distinct(StringComparer.OrdinalIgnoreCase).Count() != all.Count) problem = "a column shown more than once";
            return problem is null ? tabs : null;
        }

        private AppSubgrid? Subgrid(XElement control, out string? problem)
        {
            problem = null;
            var parameters = control.Element("parameters");
            var target = ((string?)parameters?.Element("TargetEntityType") ?? "").ToLowerInvariant();
            var relationship = (string?)parameters?.Element("RelationshipName") ?? "";
            if (target.Length == 0 || relationship.Length == 0 || !Guid.TryParse((string?)parameters?.Element("ViewId"), out var viewId))
            {
                problem = "a subgrid without a table, a relationship or a view";
                return null;
            }
            var view = _elements.Where(e => e.Key.StartsWith($"view:{target}|", StringComparison.Ordinal))
                .Select(e => e.Value).FirstOrDefault(v => Guid.TryParse((string?)v.Element("savedqueryid"), out var id) && id == viewId) is { } exported
                ? Label(exported.Element("LocalizedNames"))
                : org.Tables.TryGetValue(target, out var orgTable) ? orgTable.Views.FirstOrDefault(v => v.Id == viewId)?.Name : null;
            if (view is null)
            {
                problem = $"its subgrid shows the view {viewId:B} of '{target}', which is neither in the solution nor a public view of the organization";
                return null;
            }
            return new AppSubgrid(target, relationship, view);
        }

        // ---- views

        private void View(string key, string rest, XElement view)
        {
            var bar = rest.IndexOf('|', StringComparison.Ordinal);
            var tableName = rest[..bar];
            var table = DescribedTable(tableName);
            if (table is null)
            {
                _draft.Keep(key, $"its table '{tableName}' is kept");
                return;
            }
            if (key.Contains('#', StringComparison.Ordinal))
            {
                _draft.Keep(key, "a second view of that name (names are compared ignoring case)");
                return;
            }
            var queryType = (string?)view.Element("querytype");
            if (queryType != "0")
            {
                _draft.Keep(key, $"a view of query type {queryType}: app definitions hold public views (query type 0)");
                return;
            }
            if (!Guid.TryParse((string?)view.Element("savedqueryid"), out var id) || Label(view.Element("LocalizedNames")) is not { Length: > 0 } name)
            {
                _draft.Keep(key, "the view has no id or no name");
                return;
            }
            var described = Fetch(view, out var problem);
            if (described is null)
            {
                _draft.Keep(key, problem!);
                return;
            }
            var (columns, filter, sort) = described.Value;
            table.Views.Add(new AppView(name, columns, filter, sort, id));
            if ((string?)view.Element("isdefault") == "1") _defaults.Add(id);
        }

        private readonly HashSet<Guid> _defaults = [];

        /// <summary>The default view first (the build makes the first view the default), then by name.</summary>
        private void OrderViews(TableDraft table)
        {
            var ordered = table.Views.OrderBy(v => _defaults.Contains(v.Id!.Value) ? 0 : 1).ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToList();
            table.Views.Clear();
            table.Views.AddRange(ordered);
        }

        private static (List<string> Columns, List<AppViewFilter> Filter, List<AppSort> Sort)? Fetch(XElement view, out string? problem)
        {
            problem = null;
            var columns = view.Element("layoutxml")?.Element("grid")?.Element("row")?.Elements("cell")
                .Select(c => ((string?)c.Attribute("name") ?? "").ToLowerInvariant()).ToList() ?? [];
            if (columns.Count == 0 || columns.Any(c => c.Length == 0 || c.Contains('.', StringComparison.Ordinal)))
            {
                problem = "its columns are not columns of its table";
                return null;
            }
            var entity = view.Element("fetchxml")?.Element("fetch")?.Element("entity");
            if (entity is null)
            {
                problem = "the view has no query";
                return null;
            }
            var sort = new List<AppSort>();
            foreach (var order in entity.Elements("order"))
            {
                if ((string?)order.Attribute("attribute") is not { Length: > 0 } column)
                {
                    problem = "an order that is not on a column";
                    return null;
                }
                sort.Add(new AppSort(column.ToLowerInvariant(), (string?)order.Attribute("descending") == "true"));
            }
            var filter = new List<AppViewFilter>();
            foreach (var group in entity.Elements("filter"))
            {
                if ((string?)group.Attribute("type") is not (null or "and") || group.Elements().Any(e => e.Name.LocalName != "condition"))
                {
                    problem = "a filter other than conditions that are all required";
                    return null;
                }
                foreach (var condition in group.Elements("condition"))
                {
                    var column = ((string?)condition.Attribute("attribute") ?? "").ToLowerInvariant();
                    var op = (string?)condition.Attribute("operator") ?? "";
                    switch (op)
                    {
                        case "eq" or "ne" when (string?)condition.Attribute("value") is { } value:
                            filter.Add(new AppViewFilter(column, op, [value]));
                            break;
                        case "in":
                            filter.Add(new AppViewFilter(column, op, condition.Elements("value").Select(v => v.Value).ToList()));
                            break;
                        case "null" or "not-null" or "eq-userid":
                            filter.Add(new AppViewFilter(column, op, []));
                            break;
                        default:
                            problem = $"a condition '{op}' on '{column}', which an app definition cannot hold";
                            return null;
                    }
                }
            }
            if (filter.Any(f => f.Column.Length == 0 || (f.Operator == "in" && f.Values.Count == 0)))
            {
                problem = "a condition that is not on a column";
                return null;
            }
            return (columns, filter, sort);
        }

        private void GeneratedView(string key, string rest, XElement view)
        {
            var bar = rest.IndexOf('|', StringComparison.Ordinal);
            var tableName = rest[..bar];
            var kind = rest[(bar + 1)..];
            var table = DescribedTable(tableName);
            if (table is null)
            {
                _draft.Keep(key, $"its table '{tableName}' is kept");
                return;
            }
            if (table.Existing || kind.Contains('#', StringComparison.Ordinal))
            {
                _draft.Keep(key, table.Existing ? "a view of the organization's table: the build never writes it" : "a second default view of that kind");
                return;
            }
            if (!Guid.TryParse((string?)view.Element("savedqueryid"), out var id)) return;
            switch (kind)
            {
                case "quickfind": table.QuickFind = id; break;
                case "lookup": table.Lookup = id; break;
                case "associated": table.Associated = id; break;
            }
        }

        // ---- roles

        private void Role(string key, XElement role)
        {
            if (key.Contains('#', StringComparison.Ordinal))
            {
                _draft.Keep(key, "a second role of that name");
                return;
            }
            if (!Guid.TryParse((string?)role.Attribute("id"), out var id) || (string?)role.Attribute("name") is not { Length: > 0 } name)
            {
                _draft.Keep(key, "the role has no id or no name");
                return;
            }
            var grants = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            foreach (var privilege in role.Element("RolePrivileges")?.Elements("RolePrivilege") ?? [])
            {
                var text = (string?)privilege.Attribute("name") ?? "";
                var level = (string?)privilege.Attribute("level") ?? "";
                var verb = Verbs.FirstOrDefault(v => text.StartsWith("prv" + v, StringComparison.Ordinal));
                var table = verb is null ? null : TableOfSchemaName(text[(3 + verb.Length)..]);
                if (verb is null || table is null || level is not ("Basic" or "Local" or "Deep" or "Global"))
                {
                    _draft.Keep(key, $"it has the privilege '{text}', which an app definition cannot hold");
                    return;
                }
                if (!grants.TryGetValue(table, out var verbs)) grants[table] = verbs = new Dictionary<string, string>(StringComparer.Ordinal);
                verbs[verb] = level;
            }
            // Every role the build writes reads apps and users (organization depth): those two grants alone are implied.
            foreach (var implied in new[] { "appmodule", "systemuser" })
                if (grants.TryGetValue(implied, out var verbs) && verbs.Count == 1 && verbs.TryGetValue("Read", out var read) && read == "Global") grants.Remove(implied);
            if (grants.ContainsKey("appmodule"))
            {
                _draft.Keep(key, "it has privileges on apps other than read (organization), which an app definition cannot hold");
                return;
            }
            // The tables in the order of the definition, then the standard tables by name.
            var privileges = new Dictionary<string, AppPrivilege>(StringComparer.Ordinal);
            foreach (var (table, verbs) in grants.OrderBy(g => _draft.Tables.FindIndex(t => t.Name == g.Key) is var i and >= 0 ? i : int.MaxValue).ThenBy(g => g.Key, StringComparer.Ordinal))
                privileges[table] = Privilege(table, verbs);
            _draft.Roles.Add(new AppRole(name, privileges, id));
        }

        /// <summary>The table a privilege names by its schema name: one the solution describes, a standard table, or <c>appmodule</c>.</summary>
        private string? TableOfSchemaName(string schemaName)
        {
            if (string.Equals(schemaName, "AppModule", StringComparison.OrdinalIgnoreCase)) return "appmodule";
            foreach (var table in _draft.Tables)
            {
                var name = table.Existing && org.Tables.TryGetValue(table.Name, out var orgTable) ? orgTable.SchemaName : table.Table.SchemaName ?? table.Name;
                if (string.Equals(name, schemaName, StringComparison.OrdinalIgnoreCase)) return table.Name;
            }
            return StandardSchemaNames.TryGetValue(schemaName, out var standard) ? standard : null;
        }

        private AppPrivilege Privilege(string table, Dictionary<string, string> verbs)
        {
            static string Depth(string level) => level switch
            {
                "Basic" => "user",
                "Local" => "businessUnit",
                "Deep" => "parentChildBusinessUnit",
                _ => "organization",
            };
            string? Get(string verb) => verbs.TryGetValue(verb, out var level) ? Depth(level) : null;
            var privilege = new AppPrivilege
            {
                Create = Get("Create"), Read = Get("Read"), Write = Get("Write"), Delete = Get("Delete"),
                Append = Get("Append"), AppendTo = Get("AppendTo"), Assign = Get("Assign"), Share = Get("Share"),
            };
            // 'all' where the role has every privilege the table has, at one depth (the reader's shorthand).
            var described = DescribedTable(table);
            var noAssignShare = BusinessOwnedStandardTables.Contains(table, StringComparer.Ordinal)
                || (described is { Existing: false } && described.Table.Ownership == SchemaOwnership.Organization)
                || (described is { Existing: true } && org.Tables.TryGetValue(table, out var orgTable) && orgTable.OwnershipType is "OrganizationOwned" or "BusinessOwned" or "BusinessParented");
            var expected = noAssignShare ? 6 : 8;
            if (verbs.Count == expected && verbs.Values.Distinct(StringComparer.Ordinal).Count() == 1 && (!noAssignShare || !verbs.ContainsKey("Assign") && !verbs.ContainsKey("Share")))
                return privilege with { All = true };
            return privilege;
        }

        // ---- the app

        private void App()
        {
            var apps = _elements.Where(e => e.Key.StartsWith("app:", StringComparison.Ordinal)).ToList();
            if (apps.Count == 0)
                throw new AppDescribeException($"The solution '{manifest.Solution.Name}' has no app: an app definition describes the solution's one app, so nothing was written.");
            foreach (var (key, _) in apps.Skip(1)) _draft.Keep(key, "a second app: an app definition holds one app");
            var (appKey, module) = apps[0];
            var name = (string?)module.Element("UniqueName") ?? "";
            _draft.AppName = name;
            if (!IsOwnName(name) || !Regex.IsMatch(name, "^[A-Za-z][A-Za-z0-9_]{0,63}$"))
            {
                _draft.AppProblem = $"its name does not start with the publisher prefix '{Prefix}_'";
                return;
            }
            var roles = new List<string>();
            foreach (var role in module.Element("AppModuleRoleMaps")?.Elements("Role") ?? [])
            {
                if (!Guid.TryParse((string?)role.Attribute("id"), out var id))
                {
                    _draft.AppProblem = "its role map holds a role without an id";
                    return;
                }
                var roleName = _draft.Roles.FirstOrDefault(r => r.Id == id)?.Name ?? org.Roles.FirstOrDefault(r => r.Id == id)?.Name;
                if (roleName is null)
                {
                    _draft.AppProblem = $"its role map holds the role {id:B}, which is not a role of the organization";
                    return;
                }
                if (!roles.Contains(roleName, StringComparer.OrdinalIgnoreCase)) roles.Add(roleName);
            }
            var siteMapKey = "sitemap:" + appKey[4..];
            if (!_elements.TryGetValue(siteMapKey, out var siteMap))
            {
                _draft.AppProblem = "the solution does not hold its site map";
                return;
            }
            foreach (var (key, _) in _elements.Where(e => e.Key.StartsWith("sitemap:", StringComparison.Ordinal) && e.Key != siteMapKey))
                _draft.Keep(key, "the site map of another app");
            var areas = new List<AppArea>();
            foreach (var area in siteMap.Element("SiteMap")?.Elements("Area") ?? [])
            {
                var groups = new List<AppGroup>();
                foreach (var group in area.Elements("Group"))
                {
                    var tables = new List<string>();
                    foreach (var sub in group.Elements("SubArea"))
                    {
                        if ((string?)sub.Attribute("Entity") is not { Length: > 0 } entity)
                        {
                            _draft.AppProblem = "its navigation has an item that is not a table";
                            return;
                        }
                        tables.Add(entity.ToLowerInvariant());
                    }
                    groups.Add(new AppGroup(Title(group) ?? "", tables));
                }
                areas.Add(new AppArea(Title(area) ?? "", groups));
            }
            var labels = areas.Select(a => a.Label).Concat(areas.SelectMany(a => a.Groups).Select(g => g.Label));
            if (areas.Count == 0 || areas.Any(a => a.Groups.Count == 0) || areas.SelectMany(a => a.Groups).Any(g => g.Tables.Count == 0 || g.Tables.Distinct().Count() != g.Tables.Count)
                || labels.Any(string.IsNullOrEmpty)
                || areas.Select(a => a.Label.ToLowerInvariant()).Distinct().Count() != areas.Count
                || areas.Any(a => a.Groups.Select(g => g.Label.ToLowerInvariant()).Distinct().Count() != a.Groups.Count))
            {
                _draft.AppProblem = "its navigation has an empty or unnamed area or group, or names something twice";
                return;
            }
            _draft.App = new AppModule(name, Label(module.Element("LocalizedNames")) ?? name, roles, areas);
        }

        private static string? Title(XElement element)
        {
            var titles = element.Element("Titles")?.Elements("Title").ToList() ?? [];
            return (string?)(titles.FirstOrDefault(t => (string?)t.Attribute("LCID") == Language) ?? titles.FirstOrDefault())?.Attribute("Title");
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>The 1033 label of a label container (any of its items), else its first; null when it has none.</summary>
    private static string? Label(XElement? container, string? item = null)
    {
        var items = (item is null ? container?.Elements() : container?.Elements(item))?.ToList() ?? [];
        var chosen = items.FirstOrDefault(l => (string?)l.Attribute("languagecode") == Language) ?? items.FirstOrDefault();
        return NullIfEmpty((string?)chosen?.Attribute("description"));
    }

    private static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    private static int? Int(XElement? element) =>
        int.TryParse((string?)element, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static string Canonical(XElement element) => element.ToString(SaveOptions.DisableFormatting);

    private static XDocument Load(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        return XDocument.Load(stream);
    }
}
