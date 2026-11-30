using System.Globalization;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Xrmd.Migration.Planning;

/// <summary>
/// Reads a plan file (scenarios spec §5.2) with the YAML representation model, so that an unknown key, a bad decision or a duplicated
/// entry is reported with its line: a typo never turns into an undecided or declined component.
/// </summary>
public static class PlanReader
{
    private static readonly string[] RootKeys = ["version", "package", "target", "maps", "publishers", "components", "blocking"];
    private static readonly string[] ComponentKeys = ["kind", "name", "table", "column", "type", "value", "state", "label", "from", "to", "source", "target", "rows", "create"];

    private static readonly Dictionary<string, PlanKind> Kinds = new(StringComparer.Ordinal)
    {
        ["table"] = PlanKind.Table, ["column"] = PlanKind.Column, ["optionvalue"] = PlanKind.OptionValue,
        ["relationship"] = PlanKind.Relationship, ["statusreason"] = PlanKind.StatusReason, ["archive"] = PlanKind.Archive,
    };

    /// <summary>The YAML name of <paramref name="kind"/>.</summary>
    public static string KindName(PlanKind kind) => Kinds.First(k => k.Value == kind).Key;

    public static MigrationPlan Read(string yaml)
    {
        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(yaml));
        }
        catch (YamlException e)
        {
            throw new PlanFileException($"line {e.Start.Line}: not valid YAML: {e.Message}");
        }
        if (stream.Documents.Count == 0) throw new PlanFileException("the plan is empty.");
        var root = Map(stream.Documents[0].RootNode, "the plan");

        int? version = null;
        PlanPackage? package = null;
        PlanTarget? target = null;
        var maps = new List<string>();
        var publishers = new List<PlanPublisher>();
        var components = new List<PlanComponent>();
        var blocking = new List<PlanBlocking>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, value) in Entries(root, RootKeys))
        {
            switch (key)
            {
                case "version":
                    version = Int(value, "version");
                    if (version != 1) throw Error(value, $"version must be 1, not {version}.");
                    break;
                case "package":
                    var p = Fields(value, "package", ["source", "createdOn", "sha256"]);
                    package = new PlanPackage(Req(p, "source", value), Date(p, "createdOn", value), Req(p, "sha256", value));
                    break;
                case "target":
                    var t = Fields(value, "target", ["organization", "checkedOn"]);
                    target = new PlanTarget(Req(t, "organization", value), Date(t, "checkedOn", value));
                    break;
                case "maps":
                    maps.AddRange(Seq(value, "maps").Select(n => Str(n, "a map name")));
                    break;
                case "publishers":
                    foreach (var n in Seq(value, "publishers"))
                    {
                        var f = Fields(n, "a publisher", ["uniqueName", "prefix", "optionValuePrefix", "exists"]);
                        publishers.Add(new PlanPublisher(Req(f, "uniqueName", n), Req(f, "prefix", n), Int(Need(f, "optionValuePrefix", n), "optionValuePrefix"),
                            f.TryGetValue("exists", out var e) && Bool(e, "exists")));
                    }
                    break;
                case "components":
                    foreach (var n in Seq(value, "components"))
                    {
                        var component = Component(n);
                        if (!keys.Add(component.Key))
                            throw Error(n, $"duplicated entry: {KindName(component.Kind)} {component.Table}{(component.Table is null ? "" : ".")}{component.Name} is listed twice.");
                        components.Add(component);
                    }
                    break;
                case "blocking":
                    foreach (var n in Seq(value, "blocking"))
                    {
                        var f = Fields(n, "a blocking entry", ["kind", "table", "name", "source", "target", "rows"]);
                        blocking.Add(new PlanBlocking(Req(f, "kind", n), Req(f, "table", n), Req(f, "name", n), Req(f, "source", n), Req(f, "target", n),
                            f.TryGetValue("rows", out var r) ? Long(r, "rows") : 0));
                    }
                    break;
            }
        }
        if (version is null) throw Error(root, "version is missing (it must be 1).");
        if (package is null) throw Error(root, "package is missing.");
        if (target is null) throw Error(root, "target is missing.");
        return new MigrationPlan(package, target, maps, publishers, components, blocking);
    }

    private static PlanComponent Component(YamlNode node)
    {
        var f = Fields(node, "a component", ComponentKeys);
        var kindText = Req(f, "kind", node);
        if (!Kinds.TryGetValue(kindText, out var kind))
            throw Error(f["kind"], $"unknown kind '{kindText}' (allowed: {string.Join(", ", Kinds.Keys)}).");
        string? Opt(string key) => f.TryGetValue(key, out var v) && !IsNull(v) ? Str(v, key) : null;
        int? OptInt(string key) => f.TryGetValue(key, out var v) && !IsNull(v) ? Int(v, key) : null;
        var name = kind switch
        {
            PlanKind.StatusReason => Opt("name") ?? Req(f, "table", node),
            PlanKind.OptionValue => Opt("name") ?? Req(f, "column", node),
            PlanKind.Archive => Opt("name") ?? Req(f, "source", node),
            _ => Req(f, "name", node),
        };
        return new PlanComponent(kind, name, Opt("table"), Opt("column") ?? (kind == PlanKind.OptionValue ? name : null), Opt("type"), OptInt("value"),
            OptInt("state"), Opt("label"), Opt("from"), Opt("to"), Opt("source") ?? (kind == PlanKind.Archive ? name : null), Opt("target"),
            f.TryGetValue("rows", out var rows) ? Long(rows, "rows") : 0, Decision(f, node));
    }

    /// <summary><c>create</c>: <c>yes</c>/<c>true</c>, <c>no</c>/<c>false</c>, or <c>null</c>/<c>~</c>/absent (undecided); anything else is refused.</summary>
    private static bool? Decision(Dictionary<string, YamlNode> fields, YamlNode entry)
    {
        if (!fields.TryGetValue("create", out var node) || IsNull(node)) return null;
        var text = node is YamlScalarNode { Value: { } v } ? v : throw Error(node, "create must be yes, no or null.");
        return text.ToLowerInvariant() switch
        {
            "yes" or "true" => true,
            "no" or "false" => false,
            _ => throw Error(node, $"create must be yes, no or null, not '{text}'."),
        };
    }

    private static Dictionary<string, YamlNode> Fields(YamlNode node, string what, string[] allowed) =>
        Entries(Map(node, what), allowed).ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);

    private static IEnumerable<(string Key, YamlNode Value)> Entries(YamlMappingNode map, string[] allowed)
    {
        foreach (var (k, v) in map.Children)
        {
            if (k is not YamlScalarNode { Value: { } key }) throw Error(k, "a key must be a plain name.");
            if (Array.IndexOf(allowed, key) < 0) throw Error(k, $"unknown key '{key}' (allowed: {string.Join(", ", allowed)}).");
            yield return (key, v);
        }
    }

    private static YamlNode Need(Dictionary<string, YamlNode> fields, string key, YamlNode entry) =>
        fields.TryGetValue(key, out var v) ? v : throw Error(entry, $"'{key}' is missing.");

    private static string Req(Dictionary<string, YamlNode> fields, string key, YamlNode entry) => Str(Need(fields, key, entry), key);

    private static DateTimeOffset Date(Dictionary<string, YamlNode> fields, string key, YamlNode entry)
    {
        var node = Need(fields, key, entry);
        var text = Str(node, key);
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
            ? d
            : throw Error(node, $"{key} must be a date and time, not '{text}'.");
    }

    private static bool IsNull(YamlNode node) => node is YamlScalarNode { Value: null or "" or "null" or "~", Style: not ScalarStyle.SingleQuoted and not ScalarStyle.DoubleQuoted };

    private static bool Bool(YamlNode node, string what) => Str(node, what).ToLowerInvariant() switch
    {
        "true" or "yes" => true,
        "false" or "no" => false,
        var other => throw Error(node, $"{what} must be true or false, not '{other}'."),
    };

    private static YamlMappingNode Map(YamlNode node, string what) => node as YamlMappingNode ?? throw Error(node, $"{what} must be a mapping.");

    private static IList<YamlNode> Seq(YamlNode node, string what) => node is YamlSequenceNode s ? s.Children : throw Error(node, $"{what} must be a list.");

    private static string Str(YamlNode node, string what) =>
        node is YamlScalarNode { Value: { Length: > 0 } v } ? v : throw Error(node, $"{what} must be a non-empty text.");

    private static int Int(YamlNode node, string what) =>
        int.TryParse(Str(node, what), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : throw Error(node, $"{what} must be a whole number.");

    private static long Long(YamlNode node, string what) =>
        long.TryParse(Str(node, what), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : throw Error(node, $"{what} must be a whole number.");

    private static PlanFileException Error(YamlNode node, string message) => new($"line {node.Start.Line}: {message}");
}
