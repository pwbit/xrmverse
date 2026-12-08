using System.Globalization;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Xrmd.Schema.Apps;

/// <summary>
/// Writes an <see cref="AppDefinition"/> as <c>app.yaml</c> in one canonical form (X.15c): <see cref="AppYaml.Read"/> of the text
/// gives an equal definition, and the same definition always gives the same text.
/// </summary>
/// <remarks>
/// Key order is the one of <c>skills/xrmd-apps/references/app-yaml.md</c> (solution, choices, tables, roles, app; within a table
/// name, schema keys, columns, forms, views, ids). The solution's publisher, options, columns, filters, privileges and lists of names
/// are in flow style, everything else in block style. Defaults are left out (a section with one column, <c>descending: false</c>, a
/// table without forms or views, an app without roles), <c>id:</c> keys are written only when given (Guid <c>D</c>, lower case), and a
/// string is quoted only where YAML needs it. Comments, positions and the original key order are not kept.
/// </remarks>
public static class AppYamlWriter
{
    /// <summary>Writes <paramref name="d"/> as app.yaml text (LF line ends, a final line end).</summary>
    public static string Write(AppDefinition d)
    {
        ArgumentNullException.ThrowIfNull(d);
        var root = new YamlMappingNode { { "solution", Solution(d.Solution) } };
        if (d.Schema.Choices.Count > 0)
            root.Add("choices", new YamlSequenceNode(d.Schema.Choices.Select(SchemaYaml.ChoiceNode)));
        if (d.Schema.Tables.Count > 0)
            root.Add("tables", new YamlSequenceNode(d.Schema.Tables.Select(t => (YamlNode)Table(d, t))));
        if (d.Roles.Count > 0) root.Add("roles", new YamlSequenceNode(d.Roles.Select(Role)));
        root.Add("app", App(d.App));
        var text = new System.Text.StringBuilder();
        Block(text, root, 0);
        return text.ToString();
    }

    private static YamlMappingNode Solution(AppSolution s)
    {
        var publisher = new YamlMappingNode
        {
            { "uniqueName", Text(s.Publisher.UniqueName) },
            { "displayName", Text(s.Publisher.DisplayName) },
            { "prefix", Text(s.Publisher.Prefix) },
            { "optionValuePrefix", Text(s.Publisher.OptionValuePrefix.ToString(CultureInfo.InvariantCulture)) },
        };
        publisher.Style = MappingStyle.Flow;
        return new YamlMappingNode { { "name", Text(s.Name) }, { "displayName", Text(s.DisplayName) }, { "version", Text(s.Version) }, { "publisher", publisher } };
    }

    // ---------------------------------------------------------------- tables, forms and views

    private static YamlMappingNode Table(AppDefinition d, SchemaTable t)
    {
        YamlMappingNode node;
        if (d.ExistingTables.Contains(t.Name))
        {
            // A table of the organization: only what the definition adds (its name needs no prefix, the rest is the organization's).
            node = new YamlMappingNode { { "name", Text(t.Name) }, { "existing", new YamlScalarNode("true") } };
            if (t.Columns.Count > 0) node.Add("columns", new YamlSequenceNode(t.Columns.Select(c => (YamlNode)SchemaYaml.ColumnNode(c))));
        }
        else
        {
            node = SchemaYaml.TableNode(t);
        }
        if (!d.Ui.TryGetValue(t.Name, out var ui)) return node;
        if (ui.Main is not null || ui.QuickCreate is not null) node.Add("forms", Forms(ui));
        if (ui.Views.Count > 0) node.Add("views", new YamlSequenceNode(ui.Views.Select(View)));
        if (ui.GeneratedViewIds is { } ids) node.Add("ids", GeneratedViewIds(ids));
        return node;
    }

    private static YamlMappingNode Forms(AppTableUi ui)
    {
        var forms = new YamlMappingNode();
        if (ui.Main is { } main)
        {
            var map = new YamlMappingNode();
            AddId(map, main.Id);
            map.Add("tabs", new YamlSequenceNode(main.Tabs.Select(Tab)));
            forms.Add("main", map);
        }
        if (ui.QuickCreate is { } quick)
        {
            var map = new YamlMappingNode();
            AddId(map, quick.Id);
            map.Add("fields", Names(quick.Fields));
            map.Style = MappingStyle.Flow;
            forms.Add("quickCreate", map);
        }
        return forms;
    }

    private static YamlNode Tab(AppTab tab) =>
        new YamlMappingNode { { "label", Text(tab.Label) }, { "sections", new YamlSequenceNode(tab.Sections.Select(Section)) } };

    private static YamlNode Section(AppSection s)
    {
        var map = new YamlMappingNode { { "label", Text(s.Label) } };
        if (s.Columns != 1) map.Add("columns", Text(s.Columns.ToString(CultureInfo.InvariantCulture)));
        if (s.Subgrid is { } subgrid)
            map.Add("subgrid", new YamlMappingNode
            {
                { "table", Text(subgrid.Table) }, { "relationship", Text(subgrid.Relationship) }, { "view", Text(subgrid.View) },
            }.Flow());
        else
            map.Add("fields", Names(s.Fields));
        return map;
    }

    private static YamlNode View(AppView v)
    {
        var map = new YamlMappingNode();
        AddId(map, v.Id);
        map.Add("name", Text(v.Name));
        map.Add("columns", Names(v.Columns));
        if (v.Filter.Count > 0)
        {
            var filter = new YamlMappingNode();
            foreach (var condition in v.Filter) filter.Add(Text(condition.Column), Condition(condition));
            map.Add("filter", filter.Flow());
        }
        if (v.Sort.Count > 0)
            map.Add("sort", new YamlSequenceNode(v.Sort.Select(s =>
            {
                var sort = new YamlMappingNode { { "column", Text(s.Column) } };
                if (s.Descending) sort.Add("descending", new YamlScalarNode("true"));
                return (YamlNode)sort.Flow();
            })) { Style = SequenceStyle.Flow });
        return map;
    }

    /// <summary>The value of a filter: a plain value for <c>eq</c>, <c>active</c> and <c>inactive</c> for <c>statecode</c>, else an operator map.</summary>
    private static YamlNode Condition(AppViewFilter f)
    {
        if (f.Operator == "eq" && f.Values.Count == 1)
        {
            if (f.Column == "statecode" && f.Values[0] is ("0" or "1")) return new YamlScalarNode(f.Values[0] == "0" ? "active" : "inactive");
            if (f.Column != "statecode") return Text(f.Values[0]);
        }
        YamlNode operand = f.Operator switch
        {
            "in" => Names(f.Values),
            "null" or "not-null" or "eq-userid" => new YamlScalarNode("true"),
            _ => Text(f.Values[0]),
        };
        return new YamlMappingNode { { f.Operator, operand } }.Flow();
    }

    private static YamlNode GeneratedViewIds(AppGeneratedViewIds ids)
    {
        var map = new YamlMappingNode();
        AddId(map, "quickFind", ids.QuickFind);
        AddId(map, "lookup", ids.Lookup);
        AddId(map, "associated", ids.Associated);
        return map.Flow();
    }

    // ---------------------------------------------------------------- roles and app

    private static YamlNode Role(AppRole role)
    {
        var map = new YamlMappingNode();
        AddId(map, role.Id);
        map.Add("name", Text(role.Name));
        var privileges = new YamlMappingNode();
        foreach (var (table, privilege) in role.Privileges) privileges.Add(Text(table), Privilege(privilege));
        map.Add("privileges", privileges);
        return map;
    }

    private static YamlNode Privilege(AppPrivilege p)
    {
        var map = new YamlMappingNode();
        if (p.All && p.Create is { } depth)
        {
            map.Add("all", Text(depth));
            return map.Flow();
        }
        Add(map, "create", p.Create);
        Add(map, "read", p.Read);
        Add(map, "write", p.Write);
        Add(map, "delete", p.Delete);
        Add(map, "append", p.Append);
        Add(map, "appendTo", p.AppendTo);
        Add(map, "assign", p.Assign);
        Add(map, "share", p.Share);
        return map.Flow();

        static void Add(YamlMappingNode node, string key, string? value)
        {
            if (value is not null) node.Add(key, Text(value));
        }
    }

    private static YamlNode App(AppModule app)
    {
        var map = new YamlMappingNode { { "name", Text(app.Name) }, { "displayName", Text(app.DisplayName) } };
        if (app.Roles.Count > 0) map.Add("roles", Names(app.Roles));
        map.Add("navigation", new YamlSequenceNode(app.Navigation.Select(area => (YamlNode)new YamlMappingNode
        {
            { "area", Text(area.Label) },
            {
                "groups", new YamlSequenceNode(area.Groups.Select(group => (YamlNode)new YamlMappingNode
                {
                    { "group", Text(group.Label) }, { "items", Names(group.Tables) },
                }))
            },
        })));
        return map;
    }

    // ---------------------------------------------------------------- helpers

    private static void AddId(YamlMappingNode map, Guid? id) => AddId(map, "id", id);

    private static void AddId(YamlMappingNode map, string key, Guid? id)
    {
        if (id is { } value) map.Add(key, new YamlScalarNode(value.ToString("D", CultureInfo.InvariantCulture)));
    }

    private static YamlScalarNode Text(string value) => SchemaYaml.TextNode(value);

    private static YamlSequenceNode Names(IEnumerable<string> names) => new(names.Select(Text)) { Style = SequenceStyle.Flow };

    // ---------------------------------------------------------------- emitter

    // The style of the reference examples: block mappings and sequences indented by two (a sequence under its key too), flow
    // collections as "{ a: b, c: d }" and "[a, b]". A scalar is plain when its text is made of letters, digits and a few signs, else
    // quoted: nothing that could end a plain scalar early (a colon, a hash, a comma, a bracket) is ever left plain.

    // A plain scalar is written for anything made of letters, digits and a few signs, including text YAML 1.2 would read as another type
    // (`yes`, `true`, `123`, `1e3`): that is safe only because AppYaml.Read keeps every scalar a string (it never resolves booleans or
    // numbers), so what is written is what is read back. A reader that resolved types would need those quoted.
    private static void Block(System.Text.StringBuilder text, YamlMappingNode map, int indent)
    {
        var pad = new string(' ', indent);
        foreach (var (key, value) in map.Children)
        {
            text.Append(pad).Append(Inline(key)).Append(':');
            Value(text, value, indent + 2);
        }
    }

    /// <summary>The value after <c>key:</c>: on the same line when it is a scalar or a flow collection, else below, indented.</summary>
    private static void Value(System.Text.StringBuilder text, YamlNode value, int indent)
    {
        if (IsInline(value))
        {
            text.Append(' ').Append(Inline(value)).Append('\n');
            return;
        }
        text.Append('\n');
        if (value is YamlMappingNode map) Block(text, map, indent);
        else Items(text, (YamlSequenceNode)value, indent);
    }

    private static void Items(System.Text.StringBuilder text, YamlSequenceNode sequence, int indent)
    {
        var pad = new string(' ', indent);
        foreach (var item in sequence.Children)
        {
            if (IsInline(item))
            {
                text.Append(pad).Append("- ").Append(Inline(item)).Append('\n');
                continue;
            }
            if (item is not YamlMappingNode map) throw new InvalidOperationException("A block sequence inside a block sequence is not part of the app definition format.");
            // The first key of the item follows the dash; the others align with it.
            var nested = new System.Text.StringBuilder();
            Block(nested, map, indent + 2);
            text.Append(pad).Append("- ").Append(nested.ToString(), indent + 2, nested.Length - indent - 2);
        }
    }

    private static bool IsInline(YamlNode node) => node is YamlScalarNode
        || node is YamlMappingNode { Style: MappingStyle.Flow } || node is YamlMappingNode { Children.Count: 0 }
        || node is YamlSequenceNode { Style: SequenceStyle.Flow } || node is YamlSequenceNode { Children.Count: 0 };

    private static string Inline(YamlNode node) => node switch
    {
        YamlScalarNode scalar => Scalar(scalar),
        YamlMappingNode { Children.Count: 0 } => "{}",
        YamlMappingNode map => "{ " + string.Join(", ", map.Children.Select(p => Inline(p.Key) + ": " + Inline(p.Value))) + " }",
        YamlSequenceNode { Children.Count: 0 } => "[]",
        YamlSequenceNode sequence => "[" + string.Join(", ", sequence.Children.Select(Inline)) + "]",
        _ => throw new InvalidOperationException("Unexpected node."),
    };

    private static string Scalar(YamlScalarNode node)
    {
        var value = node.Value ?? "";
        return node.Style switch
        {
            ScalarStyle.Plain => value,
            ScalarStyle.Any when IsPlain(value) => value,
            ScalarStyle.Any when !value.Any(char.IsControl) && !value.Contains('\uFEFF') => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'",
            _ => DoubleQuoted(value),
        };
    }

    private static bool IsPlain(string value)
    {
        if (value.Length == 0 || value is "null" or "Null" or "NULL" || !(char.IsLetterOrDigit(value[0]) || value[0] == '_')) return false;
        if (value[^1] == ' ') return false;
        return value.All(c => char.IsLetterOrDigit(c) || c is ' ' or '_' or '.' or '-' or '/' or '(' or ')' or '&' or '+' or '@' or '!' or '?' or '%' or '$' or ';' or '=' or '*');
    }

    private static string DoubleQuoted(string value)
    {
        var quoted = new System.Text.StringBuilder("\"");
        foreach (var c in value)
            quoted.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when char.IsControl(c) || c == '\uFEFF' => $"\\u{(int)c:X4}",
                _ => c.ToString(),
            });
        return quoted.Append('"').ToString();
    }

    private static YamlMappingNode Flow(this YamlMappingNode node)
    {
        node.Style = MappingStyle.Flow;
        return node;
    }
}
